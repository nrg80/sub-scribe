using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Data;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.SubScribe.Registry;

/// <summary>
/// F-M604 (Operator-Anweisung 18.11.2026: „Gespeicherte fassung mit Signatur. Bei neuer Signatur versuch
/// einer neuen packbildung." und die Frage davor: „was ist wenn die Packmitglieder sich geändert haben?
/// … eine Prüfsumme über die filegroßen und file speicherdaten … oder gibt es einfachere/effizientere
/// wege? Speicherdatum des letzten packmitglieds z.b?"): das Urteil „für diese Staffel lässt sich kein
/// Pack bilden" liegt im Store — mit einer **Signatur** der Mitglieder, damit es nur so lange gilt, wie
/// die Lage dieselbe ist.
/// <para>
/// Warum eine Signatur und keine Prüfsumme über die Daten: die Frage „haben sich die Packmitglieder
/// geändert" beantworten Größe und Speicherdatum der Datei (ein <c>stat</c>, kein Lesen). Wird eine
/// Folge neu gerippt, ändert sich die Größe oder der Zeitstempel; kommt eine Folge dazu, ändert sich die
/// Liste. Beides steht in der Signatur, beides kostet keinen Lesevorgang. Der OSHash im Store wäre die
/// exakte Identität, verlangt aber die Datei zu lesen — für ein „hat sich was geändert" ist das zu teuer.
/// </para>
/// <para>
/// Was in die Signatur eingeht: die gelaufenen Folgennummern (die Staffel wächst) und je Folgendatei
/// Folgennummer, Größe und Speicherdatum (UTC-Ticks). Was NICHT eingeht: Spuren, Hashes, Untertitel —
/// die ändern sich mit einer neuen Datei, und dann ändert sich auch die Signatur.
/// </para>
/// <para>
/// Urteile: <c>no-pack</c> (nichts zu bilden, Grund gespeichert) und <c>pack</c> (ein Pack war möglich;
/// die Zeile hält nur fest, dass für diese Signatur schon geprüft wurde). Nur <c>no-pack</c> überspringt
/// die Arbeit — bei <c>pack</c> läuft die Planung normal weiter, weil das Pack selbst noch fehlen kann.
/// </para>
/// </summary>
public static class PackSeasonStore
{
    /// <summary>Season-level verdict (no language): the release groups do not cover the season.</summary>
    public const string SeasonTag = "";

    /// <summary>No pack can be formed for this season and signature.</summary>
    public const string NoPack = "no-pack";

    /// <summary>A pack was possible for this season and signature.</summary>
    public const string PackPossible = "pack";

    /// <summary>
    /// F-M657: Namensraum des FUELLENS. Der Sammler schreibt sein Urteil („kein Pack, weil Folge N nicht
    /// beitreten kann") unter diesem Zusatz, weil er nur die Staffel-Signatur kennt; der Plan fragte
    /// bisher ausschliesslich seinen eigenen Namensraum und sah das Urteil nie. Beide Seiten fragen
    /// jetzt ueber <see cref="StillImpossibleAny"/>.
    /// </summary>
    public const string FillTagSuffix = "|fill";

    /// <summary>
    /// F-M658: Fassung der Fuell-Urteile. Ein Urteil, das auf einer falsch gebildeten Spurenposition
    /// beruht („extraction failed", weil ffmpeg 234 lieferte), darf nicht stehen bleiben, wenn der
    /// Fehler behoben ist — die Dateien haben sich nicht geaendert, also waere die Signatur dieselbe.
    /// Mit dieser Fassung im Schluessel werden alte Urteile einmal neu geprueft.
    /// </summary>
    public const string FillSignatureVersion = "|fill=2";

    private static readonly object Gate = new();

    private static ScribeSqliteContext? _db;

    /// <summary>F-M1023: die Protokollausgabe fuer die Ruecklese-Zeile; wird beim Anhaengen gesetzt.</summary>
    public static Microsoft.Extensions.Logging.ILogger? Logger { get; set; }

    /// <summary>
    /// Attaches the store. Called once when the plugin builds its data context; without it the pack
    /// planning judges every season on every run, exactly as before.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    public static void Attach(ScribeSqliteContext? db)
    {
        lock (Gate)
        {
            _db = db;
        }
    }

    /// <summary>
    /// Builds the key of one verdict.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="langTag">Language tag, or <see cref="SeasonTag"/> for a season-level verdict.</param>
    /// <returns>The key, e.g. <c>tt1234567|3|de</c>.</returns>
    public static string KeyOf(string imdbId, int season, string langTag)
        => imdbId.Trim().ToLowerInvariant() + "|" + season.ToString(CultureInfo.InvariantCulture)
           + "|" + KanonischerTag(langTag);

    /// <summary>
    /// F-M1058: der Sprachteil eines Schluessels steht im Kanon und in Grossbuchstaben.
    /// <para>
    /// Vorher senkte <see cref="KeyOf"/> nur die Schreibweise: "GER non-HI" wurde zu "ger non-hi", die
    /// Sprachwanderung beim Start hob es nach "DEU non-HI" — und der naechste Lauf senkte es wieder. Jetzt
    /// bildet schon das Schreiben den einen Code, damit die Wanderung nie etwas zu tun findet.
    /// </para>
    /// </summary>
    /// <param name="langTag">Der Tag, z. B. "GER non-HI" oder "de".</param>
    /// <returns>Der Tag mit kanonischem Sprachcode in Grossbuchstaben.</returns>
    private static string KanonischerTag(string? langTag)
    {
        string tag = (langTag ?? string.Empty).Trim();
        if (tag.Length == 0)
        {
            return string.Empty;
        }

        int leer = tag.IndexOf(' ', StringComparison.Ordinal);
        string sprache = leer < 0 ? tag : tag[..leer];
        string rest = leer < 0 ? string.Empty : tag[leer..];
        string? iso = Language.LanguageMapper.Canonical(sprache);
        return (iso ?? sprache).ToUpperInvariant() + rest;
    }

    /// <summary>
    /// Builds the signature of the pack members.
    /// </summary>
    /// <param name="aired">The episode numbers that aired.</param>
    /// <param name="files">The episode files on disk: episode number, size in bytes, storage date.</param>
    /// <returns>A compact, stable signature — same members, same string.</returns>
    public static string SignatureOf(IEnumerable<int> aired, IEnumerable<(int Episode, long Size, DateTime Written)> files)
    {
        string gelaufen = string.Join(
            ",",
            (aired ?? Array.Empty<int>()).Distinct().OrderBy(n => n).Select(n => n.ToString(CultureInfo.InvariantCulture)));

        string mitglieder = string.Join(
            ";",
            (files ?? Array.Empty<(int Episode, long Size, DateTime Written)>())
                .GroupBy(f => f.Episode)
                .Select(g => g.OrderByDescending(f => f.Written).First())
                .OrderBy(f => f.Episode)
                .Select(f => string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}:{1}:{2}",
                    f.Episode,
                    f.Size,
                    f.Written.ToUniversalTime().Ticks)));

        return "aired=" + gelaufen + "|files=" + mitglieder;
    }

    /// <summary>
    /// Reads the stored verdict of one key.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="langTag">Language tag, or <see cref="SeasonTag"/>.</param>
    /// <param name="signature">The signature the verdict was made for.</param>
    /// <param name="verdict">The verdict itself.</param>
    /// <param name="reason">Why the verdict was reached.</param>
    /// <returns>True when a verdict exists.</returns>
    public static bool TryGet(
        string imdbId, int season, string langTag, out string signature, out string verdict, out string reason)
    {
        signature = string.Empty;
        verdict = string.Empty;
        reason = string.Empty;
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(imdbId) || season < 1)
        {
            return false;
        }

        string id = KeyOf(imdbId, season, langTag);
        try
        {
            lock (Gate)
            {
                var row = db.PackSeasonRows.AsNoTracking().FirstOrDefault(r => r.Id == id);
                if (row == null)
                {
                    return false;
                }

                signature = row.Signature ?? string.Empty;
                verdict = row.Verdict ?? string.Empty;
                reason = row.Reason ?? string.Empty;
                return true;
            }
        }
        catch (Exception)
        {
            // Ein Store, der nicht antwortet, darf die Planung nicht anhalten — dann wird eben geprüft.
            return false;
        }
    }

    /// <summary>
    /// Answers the one question the planning asks: „darf diese Staffel (bzw. dieses Paar) übersprungen
    /// werden, weil sich seit dem letzten Urteil nichts geändert hat?"
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="langTag">Language tag, or <see cref="SeasonTag"/>.</param>
    /// <param name="currentSignature">The signature of the members right now.</param>
    /// <param name="reason">Why it was judged impossible back then.</param>
    /// <returns>True when the stored verdict still applies.</returns>
    public static bool StillImpossible(string imdbId, int season, string langTag, string currentSignature, out string reason)
    {
        reason = string.Empty;
        if (!TryGet(imdbId, season, langTag, out string signature, out string verdict, out string gespeichert))
        {
            return false;
        }

        if (!string.Equals(verdict, NoPack, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(signature, currentSignature, StringComparison.Ordinal))
        {
            // F-M1026: DIE Zeile, die seit Wochen fehlt. Das Urteil ist da, aber seine Signatur trifft
            // nicht mehr — hier stehen beide Fassungen nebeneinander, damit der Unterschied benannt
            // werden kann statt geraten.
            Pipeline.LogUtil.Detail(
                Logger,
                "[Sub Scribe] verdict lookup \"{Key}\": row found, signature differs — stored \"{Stored}\" / now \"{Now}\" (F-M1026)",
                KeyOf(imdbId, season, langTag), signature, currentSignature);
            return false;
        }

        reason = gespeichert;
        return true;
    }

    /// <summary>
    /// F-M657: fragt BEIDE Namensraeume — den des Plans (Sprachtag, Signatur mit Store-Anzahl) und den
    /// des Fuellens (Sprachtag + <see cref="FillTagSuffix"/>, reine Staffel-Signatur). Ein Urteil, das
    /// beim Sammeln entstanden ist, galt bisher nur fuer den Sammler; der Plan prüfte dasselbe Paar im
    /// naechsten Lauf wieder an den Dateien.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="langTag">Language tag of the pair.</param>
    /// <param name="seasonSignature">Signature of the season's files right now.</param>
    /// <param name="storedTracks">How many episodes the store knows with this language.</param>
    /// <param name="reason">Why it was judged impossible back then.</param>
    /// <param name="fromFill">True when the verdict came from the filling step.</param>
    /// <returns>True when a stored verdict still applies.</returns>
    public static bool StillImpossibleAny(
        string imdbId, int season, string langTag, string seasonSignature, int storedTracks,
        out string reason, out bool fromFill)
    {
        fromFill = false;
        string planSignatur = seasonSignature + "|store="
            + storedTracks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (StillImpossible(imdbId, season, langTag, planSignatur, out reason))
        {
            return true;
        }

        if (StillImpossible(imdbId, season, langTag + FillTagSuffix, seasonSignature + FillSignatureVersion, out reason))
        {
            fromFill = true;
            return true;
        }

        return false;
    }

    /// <summary>
    /// F-M972 (Betreiber-Freigabe 11.12.2026: „Ok"): warum ein gespeichertes Urteil NICHT mehr gilt.
    /// <para>
    /// Gemessen am Upload-Lauf vom 11.12.2026: 502 Urteile geschrieben, 8 wiederverwendet, 614
    /// Fuellversuche in 403 s. Die Urteile waren also alle da — nur ihre Signatur traf nicht mehr.
    /// Ohne diese Zeile laesst sich nicht sagen, ob die Folgenliste waechst, die Dateien wandern oder
    /// nur ein Teil der Staffel im Lauf liegt. Darum: je Urteil ein kurzer Fingerabdruck und der Teil,
    /// der sich unterscheidet.
    /// </para>
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="langTag">Language tag of the pair.</param>
    /// <param name="seasonSignature">Signature of the season's files right now.</param>
    /// <param name="storedTracks">How many episodes the store knows with this language.</param>
    /// <returns>One line naming the drift, or null when no verdict is stored at all.</returns>
    public static string? DiagnoseAny(
        string imdbId, int season, string langTag, string seasonSignature, int storedTracks)
    {
        string planSignatur = seasonSignature + "|store="
            + storedTracks.ToString(CultureInfo.InvariantCulture);
        string? plan = Diagnose(imdbId, season, langTag, planSignatur);
        string? fill = Diagnose(imdbId, season, langTag + FillTagSuffix, seasonSignature + FillSignatureVersion);
        if (plan == null && fill == null)
        {
            return null;
        }

        return string.Join("; ", new[] { plan, fill }.Where(x => x != null));
    }

    /// <summary>
    /// F-M972: der Fingerabdruck einer Signatur — acht Stellen, genug zum Vergleichen, zu wenig zum
    /// Fuellen einer Protokollzeile.
    /// </summary>
    /// <param name="signature">The signature.</param>
    /// <returns>Eight lower-case hex characters.</returns>
    public static string Fingerprint(string signature)
    {
        byte[] hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(signature ?? string.Empty));
        return Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }

    /// <summary>
    /// F-M972: vergleicht ein gespeichertes Urteil mit der heutigen Signatur und nennt den Unterschied.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="langTag">Language tag, with or without the fill suffix.</param>
    /// <param name="currentSignature">The signature right now.</param>
    /// <returns>One clause, or null when nothing is stored under this key.</returns>
    private static string? Diagnose(string imdbId, int season, string langTag, string currentSignature)
    {
        if (!TryGet(imdbId, season, langTag, out string stored, out string verdict, out _))
        {
            return null;
        }

        if (string.Equals(stored, currentSignature, StringComparison.Ordinal))
        {
            return $"{langTag}: stored {Fingerprint(stored)} matches but verdict \"{verdict}\" was not applied";
        }

        string teil = DescribeDifference(stored, currentSignature);
        return $"{langTag}: stored {Fingerprint(stored)} vs now {Fingerprint(currentSignature)}, {teil}";
    }

    /// <summary>
    /// F-M972: welcher Teil der Signatur sich unterscheidet — die Folgenliste oder die Dateien.
    /// </summary>
    private static string DescribeDifference(string stored, string current)
    {
        string[] a = stored.Split("|files=", 2, StringSplitOptions.None);
        string[] b = current.Split("|files=", 2, StringSplitOptions.None);
        bool aired = a.Length == 2 && b.Length == 2
            && !string.Equals(a[0], b[0], StringComparison.Ordinal);
        bool files = a.Length == 2 && b.Length == 2
            && !string.Equals(a[1], b[1], StringComparison.Ordinal);
        return (aired, files) switch
        {
            (true, true) => "aired list and files differ",
            (true, false) => "aired list differs",
            (false, true) => "files differ",
            _ => "signature differs",
        };
    }

    /// <summary>
    /// Stores a verdict together with the signature it belongs to.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="langTag">Language tag, or <see cref="SeasonTag"/>.</param>
    /// <param name="signature">The signature of the members.</param>
    /// <param name="verdict"><see cref="NoPack"/> or <see cref="PackPossible"/>.</param>
    /// <param name="reason">Why — written into the log line when a season is skipped.</param>
    public static void Put(string imdbId, int season, string langTag, string signature, string verdict, string reason)
    {
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(imdbId) || season < 1 || string.IsNullOrEmpty(signature))
        {
            return;
        }

        string id = KeyOf(imdbId, season, langTag);
        try
        {
            lock (Gate)
            {
                var row = db.PackSeasonRows.FirstOrDefault(r => r.Id == id);
                if (row == null)
                {
                    db.PackSeasonRows.Add(new PackSeasonEntity
                    {
                        Id = id,
                        Signature = signature,
                        Verdict = verdict ?? string.Empty,
                        Reason = Trunc(reason, 300),
                        Written = DateTime.UtcNow,
                    });
                }
                else
                {
                    row.Signature = signature;
                    row.Verdict = verdict ?? string.Empty;
                    row.Reason = Trunc(reason, 300);
                    row.Written = DateTime.UtcNow;
                }

                db.SaveChanges();

                // F-M1023: das Urteil wird zurueckgelesen. Bis heute stand im Log keine einzige Zeile,
                // ob ein "kein Pack" ueberhaupt angekommen ist — und ohne diese Zeile ist ein
                // Zustandsspeicher von einem stillen Fehlschlag nicht zu unterscheiden.
                var zurueck = db.PackSeasonRows.AsNoTracking().FirstOrDefault(r => r.Id == id);
                bool angekommen = zurueck != null
                    && string.Equals(zurueck.Signature, signature, StringComparison.Ordinal)
                    && string.Equals(zurueck.Verdict, verdict ?? string.Empty, StringComparison.Ordinal);
                Pipeline.LogUtil.Detail(
                    Logger,
                    "[Sub Scribe] verdict {Id}: {Ergebnis} ({Sig})",
                    id,
                    angekommen ? "stored" : "NOT stored — the read-back found another value",
                    signature);
            }
        }
        catch (Exception ex)
        {
            // Ein Urteil, das nicht gespeichert werden kann, kostet nur den nächsten Lauf — nie den Lauf.
            Pipeline.LogUtil.Detail(Logger, "[Sub Scribe] verdict {Id}: write failed — {Msg}", id, ex.Message);
        }
    }

    /// <summary>
    /// F-M660 (Bediener 20.11.2026: „Die spursperre bitte per gui aufheben" und dann „Ja, aber
    /// selectable im drop down menu"): nimmt ALLE Staffel-Urteile einer Serie/Staffel zurueck — den
    /// Plan-Namensraum (<see cref="SeasonTag"/>) und jeden Fuell-Namensraum (<c>tag|fill</c>).
    /// <para>
    /// Der Datei-Reset (F-M620/F-M644) raeumt Stempel, Spur-Urteile und die Absage in der
    /// <c>packs</c>-Zeile; die Urteile der Pack-Phase liegen aber HIER, mit der Signatur der Dateien
    /// als Schluessel. Solange die Dateien unveraendert sind, passt die Signatur weiter — ein
    /// aufgehobener Spursperre zum Trotz bliebe die Staffel gesperrt (gemessen am 20.11.2026 an
    /// Sample Show S02: Spur frei, Plan uebersprungen). Deshalb gibt es diesen Weg, und er ist im
    /// Dropdown der Einstellungsseite waehlbar.
    /// </para>
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <returns>Number of verdicts removed.</returns>
    /// <summary>
    /// F-M739: vergisst ALLE gespeicherten Staffelurteile. Nötig, wenn eine Serie unter falscher
    /// Kennung geurteilt wurde und der Betreiber neu urteilen lassen will — die alten Zeilen sind
    /// über ihren Schlüssel nicht mehr erreichbar, kosten aber Platz und machen die Tabelle
    /// unlesbar.
    /// </summary>
    /// <returns>Zahl der vergessenen Urteile.</returns>
    public static int ClearAll()
    {
        ScribeSqliteContext? db = Store();
        if (db == null)
        {
            return 0;
        }

        try
        {
            lock (Gate)
            {
                var rows = db.PackSeasonRows.ToList();
                if (rows.Count == 0)
                {
                    return 0;
                }

                db.PackSeasonRows.RemoveRange(rows);
                db.SaveChanges();
                return rows.Count;
            }
        }
        catch (Exception)
        {
            return 0;
        }
    }

    public static int ClearSeason(string imdbId, int season)
    {
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(imdbId) || season < 1)
        {
            return 0;
        }

        string prefix = imdbId.Trim().ToLowerInvariant() + "|"
                        + season.ToString(CultureInfo.InvariantCulture) + "|";
        try
        {
            lock (Gate)
            {
                // In memory filtern: die Tabelle haelt einige hundert Zeilen, und ein LIKE ueber den
                // zusammengesetzten Schluessel waere die schlechtere Uebersetzung.
                var rows = db.PackSeasonRows.ToList()
                    .Where(r => r.Id.StartsWith(prefix, StringComparison.Ordinal))
                    .ToList();
                if (rows.Count == 0)
                {
                    return 0;
                }

                db.PackSeasonRows.RemoveRange(rows);
                db.SaveChanges();
                return rows.Count;
            }
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static string Trunc(string? text, int max)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Length <= max ? text : text[..max];
    }

    /// <summary>
    /// F-M617: holt sich einen fehlenden Kontext SELBST, statt still im Speicher zu arbeiten — dieselbe
    /// Selbsthilfe, die der TMDb-Store seit F-M545 hat. Der Anhang über
    /// <c>Plugin.AttachStores</c> bleibt der regulaere Weg; das hier ist das Netz darunter.
    /// </summary>
    /// <returns>Der Datenkontext, oder null, wenn es keinen gibt.</returns>
    private static ScribeSqliteContext? Store()
    {
        lock (Gate)
        {
            if (_db == null)
            {
                try
                {
                    _db = Plugin.Instance?.SharedDbContext?.Context;
                }
                catch (Exception)
                {
                    // Kein Plugin-Kontext erreichbar: dann bleibt es beim Speicher.
                }
            }

            return _db;
        }
    }
}

/// <summary>
/// F-M604: one stored pack verdict — season (or one language of it), the signature it was made for, and
/// why. The signature is what keeps an old verdict from suppressing a new attempt.
/// </summary>
public class PackSeasonEntity
{
    /// <summary>Primary key: <c>imdbId|season|langTag</c> (empty language = season-level verdict).</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>The signature of the members this verdict was made for.</summary>
    public string Signature { get; set; } = string.Empty;

    /// <summary><c>no-pack</c> or <c>pack</c>.</summary>
    public string Verdict { get; set; } = string.Empty;

    /// <summary>The reason, short enough for one log line.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>When the verdict was written (UTC).</summary>
    public DateTime Written { get; set; } = DateTime.UtcNow;
}
