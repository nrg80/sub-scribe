using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Data;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.SubScribe.Registry;

/// <summary>
/// F-M605 (operator approval 18.11.2026: "Ok", after the question "Yes but do we not also create
/// at tvst?"): the **no of a source** is remembered together with the signature of the track, so that the same track is not
/// asked again in every run.
/// <para>
/// Cause: F-M603 closed only the case "created, identifier not readable". Every other state of an
/// address — for tvsubtitles <c>would-create</c>, <c>create-already-tried</c>, <c>refused</c>,
/// <c>unclear</c>, <c>no-title</c>, <c>no-year</c>, for moviesubtitles the corresponding movie states —
/// still ended as a SKIP without a mark. That left the pair open, the file returned in every run,
/// was extracted every time and ended with 0 uploads (measured on "The End Of Oak Street":
/// 209 open rows, 176 SKIPs, 0 uploads, ~20 s per run).
/// </para>
/// <para>
/// Only a **substantive** no is remembered (<see cref="ShouldRemember"/>): "the source does not know the movie",
/// "the site rejected the show", "no TMDb entry". A temporary no — rate
/// limit, timeout, HTTP 5xx, abort of the run — is NOT remembered, that has to be
/// asked again in the next run.
/// </para>
/// <para>
/// Key: <c>mediaHash|subPos|langTag|source</c>. Signature: the content hash of the subtitle. A
/// new text (different file, corrected version) carries a different signature, then the question is asked again;
/// likewise for a newly ripped medium, because then the <c>mediaHash</c> is a different one.
/// </para>
/// </summary>
public static class SourceRefusalStore
{
    private static readonly object Gate = new();

    private static ScribeSqliteContext? _db;

    /// <summary>F-M1184: alle Absagen eines Scans, einmal gelesen — nach <c>hash|pos|</c> gruppiert.</summary>
    private static Dictionary<string, List<SourceRefusalEntity>>? _scanRows;

    /// <summary>
    /// T786: dateiweite Titel-Absagen, einmal je Scan — nach <c>hash|source|</c> gruppiert.
    /// Enthält nur Absagen, die den Titel für die ganze Datei schließen
    /// (<c>film-source-title-closed</c>, <c>second-source-title-closed</c>,
    /// <c>film-source-no-tmdb-id</c>, <c>film-source-no-film-record</c>,
    /// <c>film-source-films-only</c>, <c>second-source-no-tmdb-id</c>,
    /// <c>second-source-no-series-record</c>).
    /// </summary>
    private static Dictionary<string, List<SourceRefusalEntity>>? _titleLevelRows;

    private static readonly string[] TitleLevelReasons = new[]
    {
        "film-source-title-closed",
        "second-source-title-closed",
        "film-source-no-tmdb-id",
        "film-source-no-film-record",
        "film-source-films-only",
        "second-source-no-tmdb-id",
        "second-source-no-series-record",
    };

    /// <summary>
    /// F-M1184 (27.12.2026): liest die Absage-Tabelle EINMAL je Scan.
    /// <para>
    /// Grund: <see cref="RefusedAtPosition"/> fragte je Spur und Quelle mit
    /// <c>StartsWith</c> UND <c>EndsWith</c> in die Tabelle — gemessen am 26.12.2026 kostete die
    /// Quellenprüfung im Upload-Scan 110 s bei 1.881 Dateien, der Marken-Index allein (F-M1183)
    /// brachte davon nichts. Ein Präfix-Scan je Frage ist der teuerste Weg, eine Zeile zu finden.
    /// </para>
    /// </summary>
    /// <param name="db">The plugin's database context.</param>
    /// <returns>How many refusals were loaded.</returns>
    public static int BeginScanRefusals(ScribeSqliteContext? db)
    {
        EndScanRefusals();
        if (db == null)
        {
            return 0;
        }

        var zeilen = db.SourceRefusalRows.AsNoTracking().ToList();
        var lager = new Dictionary<string, List<SourceRefusalEntity>>(StringComparer.Ordinal);
        var titelLager = new Dictionary<string, List<SourceRefusalEntity>>(StringComparer.Ordinal);
        foreach (var r in zeilen)
        {
            var teile = r.Id.Split('|');
            if (teile.Length < 2)
            {
                continue;
            }

            string schluessel = teile[0] + "|" + teile[1] + "|";
            if (!lager.TryGetValue(schluessel, out var liste))
            {
                liste = new List<SourceRefusalEntity>();
                lager[schluessel] = liste;
            }

            liste.Add(r);

            // T786: ein Titel-Absage-Grund gilt für die ganze Datei, unabhängig von Position/Sprache.
            if (teile.Length >= 4 && IsTitleLevelReason(r.Reason))
            {
                string titelSchluessel = teile[0] + "|" + teile[3] + "|";
                if (!titelLager.TryGetValue(titelSchluessel, out var titelListe))
                {
                    titelListe = new List<SourceRefusalEntity>();
                    titelLager[titelSchluessel] = titelListe;
                }

                titelListe.Add(r);
            }
        }

        _scanRows = lager;
        _titleLevelRows = titelLager;
        return zeilen.Count;
    }

    /// <summary>F-M1184: schließt den scan-weiten Absage-Index.</summary>
    public static void EndScanRefusals()
    {
        _scanRows = null;
        _titleLevelRows = null;
    }

    private static bool IsTitleLevelReason(string? reason)
        => !string.IsNullOrEmpty(reason)
           && Array.Exists(TitleLevelReasons, r => string.Equals(r, reason, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// F-M609 (operator instruction 18.11.2026): the whitelist is GONE. Everything is remembered
    /// <see cref="UploadVerdict.Refused"/> — that is, every decision, no matter whether the site made it
    /// or one of our pre-checks. The earlier prefixes (`film-source-*`, `second-source-show-*`,
    /// "no TMDb entry") were only an approximation of the same statement: back then every new
    /// reason had to be entered by hand, and "season must be 1..22" slipped through — the season therefore cost
    /// four failed attempts including ffmpeg extraction in EVERY run (measured 18.11.2026, Grey's Anatomy S23).
    /// Only the disturbances remain excluded, and they are now recognisable from the verdict
    /// (<see cref="UploadVerdict.NoVerdict"/>), not from the wording.
    /// </summary>
    private static readonly string[] Unused_prefixes_removed_F_M609 =
    {
        "film-source-",
        "second-source-show-",
        "second-source-no-tmdb-id",
        "second-source-no-series-record",
        "second-source-title-closed",
    };

    /// <summary>
    /// Attaches the store. Called once when the plugin builds its data context; without it every source
    /// is asked again on every run, exactly as before.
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
    /// Answers whether a reason is a substantive refusal (worth remembering) or a transient one.
    /// </summary>
    /// <param name="reason">The reason a source gave.</param>
    /// <returns>True when the refusal should be remembered.</returns>
    public static bool ShouldRemember(string? reason, Api.UploadVerdict verdict)
    {
        // F-M609: the verdict decides, not the wording. A "no" without justification is always
        // still a no; a disturbance is never remembered, even if it sounds like a refusal.
        _ = reason;
        return verdict == Api.UploadVerdict.Refused;
    }

    /// <summary>
    /// Builds the key of one refusal.
    /// </summary>
    /// <param name="mediaHash">Hash of the media file.</param>
    /// <param name="subPos">Stream position of the track on an embedded subtitle, -1 for a loose file.</param>
    /// <param name="langTag">Language tag (with the HI marker, as the plugin writes it).</param>
    /// <param name="source">The source that said no.</param>
    /// <returns>The key.</returns>
    public static string KeyOf(string mediaHash, int subPos, string langTag, string source)
        => (mediaHash ?? string.Empty).Trim().ToLowerInvariant()
           + "|" + subPos.ToString(CultureInfo.InvariantCulture)
           + "|" + (langTag ?? string.Empty).Trim().ToLowerInvariant()
           + "|" + (source ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>
    /// Reads a remembered refusal, but only when it belongs to exactly this content.
    /// </summary>
    /// <param name="mediaHash">Hash of the media file.</param>
    /// <param name="subPos">Stream position, -1 for a loose file.</param>
    /// <param name="langTag">Language tag.</param>
    /// <param name="source">The source.</param>
    /// <param name="signature">Content hash of the subtitle right now.</param>
    /// <param name="reason">The remembered reason.</param>
    /// <returns>True when this exact content was already refused.</returns>
    public static bool StillRefused(
        string mediaHash, int subPos, string langTag, string source, string signature, out string reason)
    {
        reason = string.Empty;
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(mediaHash) || string.IsNullOrEmpty(signature))
        {
            return false;
        }

        string id = KeyOf(mediaHash, subPos, langTag, source);
        try
        {
            lock (Gate)
            {
                var row = db.SourceRefusalRows.AsNoTracking().FirstOrDefault(r => r.Id == id);
                if (row == null || !string.Equals(row.Signature, signature, StringComparison.Ordinal))
                {
                    return false;
                }

                reason = row.Reason ?? string.Empty;
                return true;
            }
        }
        catch (Exception)
        {
            // A store that does not answer must not stop sending — then the question is simply asked.
            return false;
        }
    }

    /// <summary>
    /// Remembers a refusal.
    /// </summary>
    /// <param name="mediaHash">Hash of the media file.</param>
    /// <param name="subPos">Stream position, -1 for a loose file.</param>
    /// <param name="langTag">Language tag.</param>
    /// <param name="source">The source that said no.</param>
    /// <param name="signature">Content hash of the subtitle.</param>
    /// <param name="reason">Why it said no.</param>
    public static void Put(
        string mediaHash, int subPos, string langTag, string source, string signature, string reason,
        Api.UploadVerdict verdict = Api.UploadVerdict.Refused)
    {
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(mediaHash) || string.IsNullOrEmpty(signature)
            || !ShouldRemember(reason, verdict))
        {
            return;
        }

        string id = KeyOf(mediaHash, subPos, langTag, source);
        try
        {
            lock (Gate)
            {
                var row = db.SourceRefusalRows.FirstOrDefault(r => r.Id == id);
                if (row == null)
                {
                    db.SourceRefusalRows.Add(new SourceRefusalEntity
                    {
                        Id = id,
                        Signature = signature,
                        Reason = Trunc(reason, 200),
                        Written = DateTime.UtcNow,
                    });
                }
                else
                {
                    row.Signature = signature;
                    row.Reason = Trunc(reason, 200);
                    row.Written = DateTime.UtcNow;
                }

                db.SaveChanges();
            }
        }
        catch (Exception)
        {
            // A no that was not saved costs only one question in the next run — never this run.
        }
    }

    /// <summary>
    /// Forgets a refusal — called when the source finally took the subtitle, so a later, changed file
    /// does not inherit an old judgement.
    /// </summary>
    /// <param name="mediaHash">Hash of the media file.</param>
    /// <param name="subPos">Stream position, -1 for a loose file.</param>
    /// <param name="langTag">Language tag.</param>
    /// <param name="source">The source that took it.</param>
    public static void Forget(string mediaHash, int subPos, string langTag, string source)
    {
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(mediaHash))
        {
            return;
        }

        string id = KeyOf(mediaHash, subPos, langTag, source);
        try
        {
            lock (Gate)
            {
                var row = db.SourceRefusalRows.FirstOrDefault(r => r.Id == id);
                if (row != null)
                {
                    db.SourceRefusalRows.Remove(row);
                    db.SaveChanges();
                }
            }
        }
        catch (Exception)
        {
            // Forgetting is hygiene, not a must.
        }
    }

    /// <summary>
    /// F-M728: does the remembered NO of this source stand on THIS TRACK? The question is asked via the position
    /// — the key is <c>mediaHash|subPos|langTag|source</c> — and not via the language tag:
    /// the store keeps ISO (ENG, F-M557), the refusal stands under the code of the source (EN), and
    /// both mean the same track, because the track IS the position (F-M669). Valid only for the same
    /// signature: a new text (different version) carries a different hash and is asked again.
    /// </summary>
    /// <param name="mediaHash">Hash of the media file.</param>
    /// <param name="subPos">Stream position, -1 for a loose file.</param>
    /// <param name="provider">The source in question.</param>
    /// <param name="signature">Content hash of the subtitle right now.</param>
    /// <param name="reason">The remembered reason.</param>
    /// <returns>True when this source already said no to exactly this content on this track.</returns>
    public static bool RefusedAtPosition(
        string? mediaHash,
        int subPos,
        Configuration.SubtitleProvider provider,
        string? signature,
        out string reason)
    {
        reason = string.Empty;
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(mediaHash) || string.IsNullOrEmpty(signature))
        {
            return false;
        }

        string prefix = (mediaHash ?? string.Empty).Trim().ToLowerInvariant()
                        + "|" + subPos.ToString(CultureInfo.InvariantCulture) + "|";
        string suffix = "|" + provider.ToString().Trim().ToLowerInvariant();

        // F-M1184: steht der scan-weite Index, wird im Speicher entschieden — gleiche Bedingung
        // (Präfix, Suffix, Signatur), nur ohne Tabellensuche.
        var weit = _scanRows;
        if (weit != null)
        {
            if (weit.TryGetValue(prefix, out var kandidaten))
            {
                foreach (var k in kandidaten)
                {
                    if (k.Id.EndsWith(suffix, StringComparison.Ordinal)
                        && string.Equals(k.Signature, signature, StringComparison.Ordinal))
                    {
                        reason = k.Reason ?? string.Empty;
                        return true;
                    }
                }
            }

            return false;
        }
        try
        {
            lock (Gate)
            {
                var row = db.SourceRefusalRows.AsNoTracking()
                    .Where(r => r.Id.StartsWith(prefix) && r.Id.EndsWith(suffix) && r.Signature == signature)
                    .FirstOrDefault();
                if (row == null)
                {
                    return false;
                }

                reason = row.Reason ?? string.Empty;
                return true;
            }
        }
        catch (Exception)
        {
            // A store that does not answer must close nothing — then the question is simply asked.
            return false;
        }
    }

    /// <summary>
    /// T786 / F-M1215: wurde für dieses Medium bei dieser Quelle eine dateiweite Absage
    /// (<see cref="TitleLevelReasons"/>) gemerkt? Wenn ja, ist jede Position der Datei für diese
    /// Quelle terminal — unabhängig von <c>subPos</c> und Sprach-Etikett. Andere Quellen bleiben offen.
    /// <para>
    /// Der Titel-Lock (<see cref="TitleFailureStore"/>, F-M608/F-M771) und der Titel-Ladder
    /// (F-M1192) schließen den Titel ebenfalls dateiweit, werden aber dort geführt. Hier geht es
    /// um die aus dem Quellen-Weigerungs-Grund entstehende dateiweite Wirkung.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Hash of the media file.</param>
    /// <param name="provider">The source in question.</param>
    /// <returns>True when a title-level refusal was remembered for this file and source.</returns>
    public static bool TitleLevelRefused(string? mediaHash, Configuration.SubtitleProvider provider)
    {
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(mediaHash))
        {
            return false;
        }

        string hashPrefix = (mediaHash ?? string.Empty).Trim().ToLowerInvariant() + "|";
        string sourceSuffix = "|" + provider.ToString().Trim().ToLowerInvariant();

        // F-M1184 / T786: steht der scan-weite Index, wird im Speicher entschieden.
        var titleRows = _titleLevelRows;
        if (titleRows != null)
        {
            return titleRows.TryGetValue(hashPrefix + provider.ToString().Trim().ToLowerInvariant() + "|", out var candidates) && candidates.Count > 0;
        }

        try
        {
            lock (Gate)
            {
                // F-M1184: Der heisse Pfad laeuft ueber _titleLevelRows. Der Fallback hier ist
                // selten; die gesamte Tabelle ist klein (nur Absagen). Wir lesen alle Zeilen und
                // filtern im Speicher, weil die kombinierte StartsWith/EndsWith-Abfrage in diesem
                // EF-Core-SQLite-Stack nicht korrekt zurueckluefert, obwohl die gleiche Bedingung
                // in .NET true ergibt.
                return db.SourceRefusalRows.AsNoTracking().ToList()
                    .Any(r => r.Id.StartsWith(hashPrefix, StringComparison.Ordinal)
                              && r.Id.EndsWith(sourceSuffix, StringComparison.Ordinal)
                              && IsTitleLevelReason(r.Reason));
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string Trunc(string? text, int max)
        => string.IsNullOrEmpty(text) ? string.Empty : (text.Length <= max ? text : text[..max]);

    /// <summary>
    /// F-M617: fetches a missing context ITSELF instead of silently working in memory — the same
    /// self-help that the TMDb store has had since F-M545. Attaching via
    /// <c>Plugin.AttachStores</c> remains the regular path; this here is the net underneath.
    /// </summary>
    /// <returns>The data context, or null when there is none.</returns>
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
                    // No plugin context reachable: then it stays with memory.
                }
            }

            return _db;
        }
    }
}

/// <summary>
/// F-M605: one remembered source refusal — which track, which source, which content it was refused for.
/// </summary>
public class SourceRefusalEntity
{
    /// <summary>Primary key: <c>mediaHash|subPos|langTag|source</c>.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Content hash of the subtitle the refusal belongs to.</summary>
    public string Signature { get; set; } = string.Empty;

    /// <summary>The reason the source gave.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>When it was written (UTC).</summary>
    public DateTime Written { get; set; } = DateTime.UtcNow;
}
