// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version. Sub Scribe is distributed WITHOUT ANY WARRANTY;
// without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
// PARTICULAR PURPOSE. See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Os;

/// <summary>
/// Die vierte Quelle hinter der Grenze: OpenSubtitles.com über seine REST-Schnittstelle. Dünner Adapter
/// auf <see cref="OpenSubtitlesClient"/> — dieselben vier Aufträge wie die drei anderen Engines, dieselbe
/// Grenze, kein eigener HttpClient (er kommt aus dem <see cref="SourceEngineContext"/>).
/// <para>
/// WAS DIESE QUELLE ANDERS MACHT ALS DIE DREI ANDEREN. Sie wird über KENNUNGEN gefunden und nicht über
/// einen Namen: <c>imdb_id</c> (ohne <c>tt</c>), <c>tmdb_id</c>, <c>parent_imdb_id</c> für Serien und
/// <c>moviehash</c> für eine konkrete Videodatei — alle vier am 29.11.2026 gemessen. Die Namenssuche
/// (<c>query</c> + <c>year</c>) geht auch, ist aber der letzte Weg, weil sie rät. Sie führt Filme UND
/// Serien, sie führt kein Staffelpack (die Schnittstelle kennt keins), sie hat keinen Meldeweg (die
/// Probe auf <c>/subtitles/{id}/report</c> und <c>/rate</c> antwortete 404), und sie führt ein
/// Tageskontingent (20 Abrufe, VIP 1000, Zurücksetzen 00:00 UTC).
/// </para>
/// <para>
/// DER GRIFF IST ZWEITEILIG, weil die Quelle zwei Kennungen führt: die Satz-Kennung
/// (<c>data[].id</c>, die Herkunft im Bestand) und die Datei-Kennung
/// (<c>data[].attributes.files[0].file_id</c>, die einzige, die <c>POST /download</c> einlöst). Der
/// Griff trägt beide — <c>f:&lt;file_id&gt;:&lt;satz_id&gt;</c> —, damit der Abruf nicht raten muss und
/// die Antwort trotzdem die Satz-Kennung als <c>reference</c> meldet.
/// </para>
/// </summary>
public sealed class OsEngine : ISourceEngine
{
    /// <summary>Der Schlüssel dieser Quelle — derselbe Wert, den der Bestand führt.</summary>
    public const string SourceKey = "os";

    /// <summary>Der Griff trägt seine Herkunft: <c>f:</c> + Datei-Kennung + <c>:</c> + Satz-Kennung.</summary>
    private const string HandlePrefix = "f:";

    /// <summary>F-M691: der Upload-Schalter in der eigenen Datei dieser Quelle.</summary>
    public const string FieldUploadEnabled = SourceSwitches.UploadField;

    /// <summary>F-M691: der Download-Schalter in der eigenen Datei dieser Quelle.</summary>
    public const string FieldDownloadEnabled = SourceSwitches.DownloadField;

    /// <summary>F-M683: der Schlüssel des Verbraucher-Schlüssels (<c>Api-Key</c>) in der eigenen Datei.</summary>
    public const string FieldApiKey = "apiKey";

    /// <summary>F-M694: der Schlüssel des Kontonamens in der eigenen Datei.</summary>
    public const string FieldAccount = "account";

    /// <summary>F-M694: der Schlüssel des Kontopassworts in der eigenen Datei.</summary>
    public const string FieldPassword = "password";

    /// <summary>
    /// Der Schlüssel des Schalters „maschinenübersetzte Untertitel zulassen" in der eigenen Datei.
    /// Er bildet die dokumentierte Suche-Einstellung <c>ai_translated</c> ab (Vorgabe der Seite:
    /// <c>include</c>) — hier mit Vorgabe AUS, weil die Plugin-Einstellung dieselbe Frage für SubDL
    /// schon mit AUS beantwortet: was der Betreiber dort ausschaltet, soll nicht über eine zweite
    /// Quelle hereinkommen.
    /// </summary>
    public const string FieldAllowAiTranslatedSubs = "allowAiTranslatedSubs";

    /// <summary>
    /// Die Felder, die DIESE Quelle erklärt. Der Verbraucher-Schlüssel ist Pflicht — ohne ihn antwortet
    /// die Schnittstelle auf keine Anfrage —, Konto und Passwort sind der Zugang, der das Kontingent von
    /// 5 auf 20 Abrufe am Tag hebt und die Abgabe erst möglich macht. Die Adresse ist KEIN Feld: sie
    /// steht als Konstante im Client dieses Builds (dieselbe Entscheidung wie bei den beiden anderen
    /// Seiten ohne Adressfeld).
    /// </summary>
    public static IReadOnlyList<SourceField> Declared { get; } = new SourceField[]
    {
        new(FieldUploadEnabled, "Upload", SourceFieldKind.Switch, Default: "false", Group: SourceField.Badges,
            Help: null),
        new(FieldDownloadEnabled, "Download", SourceFieldKind.Switch, Default: "true", Group: SourceField.Badges,
            Help: null),
        new(FieldApiKey, "API key", SourceFieldKind.Secret, Default: string.Empty, Required: true,
            Help: "Key from opensubtitles.com; it must be cleared for upload first.",
            HelpUrl: "https://www.opensubtitles.com/en/consumers", HelpLink: "opensubtitles.com"),
        new(FieldAccount, "Username", SourceFieldKind.Text,
            Help: "Login of the opensubtitles.com account.",
            VisibleWhen: new SourceFieldVisibility(FieldApiKey, "set")),
        new(FieldPassword, "Password", SourceFieldKind.Secret,
            Help: null,
            VisibleWhen: new SourceFieldVisibility(FieldApiKey, "set")),

        // Die dokumentierte Suche-Einstellung `ai_translated` als Schalter dieser Quelle. Vorgabe AUS
        // (die Seite selbst hat `include`) — dieselbe Antwort, die die Plugin-Einstellung für SubDL gibt.
        new(FieldAllowAiTranslatedSubs, "Allow AI translated subs", SourceFieldKind.Switch,
            Default: "false", Group: SourceField.Badges, Help: null),
    };

    private readonly OpenSubtitlesClient _client;
    private readonly SourceEngineContext _context;

    /// <summary>
    /// Initializes a new instance of the <see cref="OsEngine"/> class.
    /// </summary>
    /// <param name="context">Was das Plugin reicht (HttpClient, Logger, Zeitgeber, Datenordner).</param>
    /// <param name="settings">F-M683: die Einstellungen aus der eigenen Datei dieser Quelle.</param>
    public OsEngine(SourceEngineContext context, SourceSettings? settings = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        Settings = settings ?? SourceSettings.Empty(SourceKey, Declared);

        // Der Client wird mit dem GERECHTEN HttpClient gebaut (Grenzregel b) und trägt den Zugang aus der
        // eigenen Datei — an genau einer Stelle gesetzt, damit Suche, Abruf, Abgabe und Selbstauskunft
        // nicht drei Wahrheiten über denselben Zugang bekommen.
        _client = new OpenSubtitlesClient(context.Http, context.Clock)
        {
            ApiKey = Settings.Secret(FieldApiKey),
            Username = Settings.Text(FieldAccount),
            Password = Settings.Secret(FieldPassword),
        };

        // F-M814: der Lauf reicht seinen Debug-Kanal in den Kontext, die Engine hängt ihn an den Client —
        // dieselbe Stelle, an der die drei anderen Clients ihr `DebugTrace += OnApiTrace` bekommen. Fehlt
        // der Kanal (Statusabfrage, Testgerüst), bleibt das Abonnement aus und es kostet keine Zeile.
        if (context.Trace is not null)
        {
            _client.DebugTrace += context.Trace;
        }

        // F-M866: die eigene Selbstauskunft — der Status der letzten Suchantwort, damit eine leere
        // Antwort als Antwort gilt und nicht als Systemstörung.
        Capabilities = Seat with { Diagnostics = new OsDiagnostics(_client) };
    }

    /// <summary>
    /// F-M866: die Selbstauskunft dieser Quelle über ihren eigenen Weg; der Lauf sieht nur die
    /// Schnittstelle. Was die Quelle nicht führt, bleibt leer (0 bzw. null).
    /// </summary>
    private sealed class OsDiagnostics : ISourceDiagnostics
    {
        private readonly OpenSubtitlesClient _client;

        public OsDiagnostics(OpenSubtitlesClient client) => _client = client;

        public int LastStatus => _client.LastStatus;

        public int FormatRejected => 0;

        public string? ContainerError => null;

        public string? ResolvedMediaNumber => null;

        public string MediaNumberField => SourceKey;
    }

    /// <summary>
    /// F-M768: was opensubtitles.com IST — ein eigener Sitz (keine Familie), für Filme UND Serien, mit
    /// Kontingent, ohne Nachlauf, ohne Meldeweg, ohne Staffelbehälter.
    /// F-M769: <see cref="SourceCapabilities.SendsMediaHash"/> ist ihre Eigenheit — sie ordnet eine Abgabe
    /// über den Hash der Videodatei und ihre Größe einer Datei zu.
    /// </summary>
    public static SourceCapabilities Seat { get; } = new SourceCapabilities
    {
        Key = SourceKey,
        DisplayName = "OpenSubtitles.com",
        TabName = "opensubtitles",   // Betreiberansage 30.11.2026: im Reiter ausgeschrieben
        ShortName = "os",

        // DIE ABGABE IST EIN BETA-WAGNIS, und zwar ausdrücklich: die offizielle Dokumentation der
        // Quelle führt KEINEN Upload-Endpunkt (weder in der API-Referenz noch in der OpenAPI-Datei,
        // gelesen 29.11.2026) — die Route ist gemessen (201), aber nicht zugesagt.
        //
        // F-M810 (gemessen 29.11.2026, korrigiert eine frühere Lesart): der Eintrag KOMMT an — eine am
        // 16.08.2026 abgegebene Datei war über ihren moviehash und über parent_imdb_id+Staffel+Folge
        // wiederzufinden (Eintrag 11822640, feature_id 1048273, Episode „Into the Abyss"). Was fehlt,
        // ist die ZUORDNUNG: uploader = „Anonymous", uploader_id = null — also keine eigene Liste, keine
        // Gutschrift, kein Rang. Die Fähigkeit steht, weil der Betreiber Parität mit den Upload-Skripten
        // will; der Schalter in sources/os.json ist mit Vorgabe AUS. Wer sie einschaltet, gibt ab, ohne
        // etwas zurückzubekommen.
        CanUpload = true,

        // Kein Nachlauf: die Quelle nennt zu einer Abgabe keine Einsendungs-Kennung, die man später
        // nachsehen könnte. Was nicht nachschaubar ist, ist kein Nachlauf.
        CanPostprocess = false,

        // Kein Meldeweg: /subtitles/{id}/report und /subtitles/{id}/rate antworten 404 (gemessen).
        CanReport = false,

        // hearing_impaired ist ein Feld der Suche UND ein Feld der Abgabe (gemessen).
        CanHearingImpaired = true,

        // F-M996: die Suche nennt kein HI-Merkmal, sie liefert beide Seiten und markiert jeden Treffer
        // (gemessen: `hearing_impaired` steht im Attribut des Eintrags, nicht in der Abfrage).
        SearchSweepsBothHiSides = true,

        // F-M809: /download nimmt in_fps und out_fps entgegen und rechnet auf dem Server um
        // (dokumentiert in der OpenAPI-Datei; die Felder stehen dort seit dem ersten Abzug). Damit ist
        // ein Kandidat mit 25 fps fuer eine Datei mit 23,976 fps kein Ausschluss mehr, sondern ein
        // Auftrag — die drei Altquellen koennen das nicht und verwerfen weiter.
        CanConvertFramerate = true,

        // Die Schnittstelle kennt keine Staffel-Behälter: die Suche liefert je Folge, die Abgabe
        // nimmt eine Datei. Also weder Fähigkeit noch Slot.
        CanOfferSeasonPacks = false,
        CanSeasonPacks = false,
        TakesPrebuiltPack = false,

        // Titel werden über Kennungen gefunden; die Schnittstelle hat keinen Weg, einen anzulegen.
        CanCreateTitle = false,

        // F-M625: 20 Abrufe am Tag (VIP 1000), Zurücksetzen 00:00 UTC — gemessen an /infos/user.
        CanQuota = true,

        ServesSeries = true,
        ServesMovies = true,

        SendsMediaHash = true,   // F-M769: moviehash + moviebytesize bei der Abgabe

        // F-M769: die vierte Quelle hat KEINEN Alt-Client dieses Builds — sie hängt im Endpunkt-Katalog
        // am allgemeinen Engine-Endpunkt. Bis Schritt B die Alt-Endpunkte verschmilzt, ist das die eine
        // Zeile, an der dieser Unterschied steht (und nicht ein Namensvergleich im Ablauf).
        UsesEngineEndpoint = true,

        // Gemessen am 29.11.2026: imdb_id 7 Treffer (Hook DE), tmdb_id 4, query+year 9,
        // moviehash 1 (echte Datei), parent_imdb_id+season+episode 1.
        SearchesByImdb = true,
        SearchesByTmdb = true,
        SearchesByName = true,
        SearchesByHash = true,

        // Die Quelle nennt in ihrer Dokumentation keine Taktgrenze für Anfragen; erfunden wird keine.
        Pace = new SourcePace(),

        Language = SourceLanguages.Voice(SourceKey),
    };

    /// <inheritdoc />
    public SourceCapabilities Capabilities { get; }

    /// <inheritdoc />
    public IReadOnlyList<SourceField> Fields => Declared;

    /// <summary>Gets F-M683: die Einstellungen, die diese Engine aus ihrer Datei gelesen hat.</summary>
    public SourceSettings Settings { get; }

    /// <summary>Gets der Client dieser Quelle — für Prüfungen und die Selbstauskunft.</summary>
    public OpenSubtitlesClient Client => _client;

    /// <inheritdoc />
    public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!Settings.IsConfigured)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(Settings.Problem));
        }

        if (_client.ApiKey.Length == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "opensubtitles.com needs an API key — the source carries none"));
        }

        if (request.WantsPack)
        {
            // Die Quelle führt keine Behälter; ein Pack-Auftrag ist hier keine Frage, sondern ein Nein.
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "opensubtitles.com keeps no season containers"));
        }

        // Die Sprachen der Anfrage in der Schreibweise der Seite. Führt sie eine Sprache nicht, fällt sie
        // weg — das ist ein Ergebnis und kein Fehler (wie bei den anderen Engines).
        IReadOnlyList<string> sprachen = SourceNeutral.MapLanguages(request.Languages, OsLanguages.ToSite);
        if (request.Languages.Count > 0 && sprachen.Count == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "opensubtitles.com knows none of the requested languages"));
        }

        string imdb = DigitsOf(request.ImdbId);
        string tmdb = DigitsOf(request.TmdbId);
        string? hash = LooksLikeMovieHash(request.OsHash) ? request.OsHash!.Trim().ToLowerInvariant() : null;

        var fragen = new List<OsQuery>();
        if (request.IsSeries)
        {
            // F-M826 (Betreiber-Frage 30.11.2026: „Wieso haben wir keine hash suche für Serien bei os?
            // Ladder: hash, imdb, tmdb, name?"): der Datei-Hash wurde bei JEDER Anfrage mitgegeben
            // (`osHash: mediaHash` im Ablauf), aber nur im Film-Zweig gefragt — bei einer Folge
            // identifiziert derselbe Hash die Folgen-Datei genauso. Er steht jetzt bei beiden Medienarten
            // an erster Stelle. Gemessen ist, dass die Quelle `moviehash` annimmt und ohne `type` fragt;
            // ein echter Folgen-Hash lag hier nicht vor (die Testbibliothek führt nur synthetische
            // Dateien), der Treffer für Serien ist also NICHT gemessen.
            if (hash is not null)
            {
                fragen.Add(new OsQuery(OsSearchBy.MovieHash, hash, Languages: sprachen));
            }

            // Gemessen: die IMDb-Kennung der FOLGE allein liefert ihre Einträge (1 für DE, 5 für EN),
            // MIT season_number/episode_number daneben liefert sie 0. Also erst die Folge ohne Filter ...
            if (imdb.Length > 0)
            {
                fragen.Add(new OsQuery(OsSearchBy.Imdb, imdb, Series: true, Languages: sprachen));
            }
            else if (tmdb.Length > 0)
            {
                // F-M825 (Betreiber-Anweisung 30.11.2026: „Dann Rueckfall einbauen"): der Serienweg kannte
                // NUR die IMDb-Kennung und fiel ohne sie auf den Namen zurueck. Gemessen am 30.11.2026 an
                // Breaking Bad (TMDb 1396): `tmdb_id` mit `type=episode` und Staffel/Folge liefert die
                // Eintraege der Serie (37 fuer DE) — die Kennung der SERIE ist ein gueltiger Suchschluessel,
                // genau wie parent_imdb_id. Die Quelle filtert Staffel und Folge dabei NICHT mit (dieselben
                // 37 Treffer fuer S01E01 wie fuer die Serie allein); der Weg wirft unten weg, was eine
                // andere Folge nennt.
                fragen.Add(new OsQuery(
                    OsSearchBy.Tmdb, tmdb, Series: true,
                    Season: request.Season, Episode: request.Episode, Languages: sprachen));
            }
            else if (!string.IsNullOrWhiteSpace(request.Name))
            {
                // Ohne Kennung bleibt der Name mit Staffel und Folge (gemessen: 3 Treffer für S01E01).
                fragen.Add(new OsQuery(
                    OsSearchBy.Name, request.Name, Series: true,
                    Season: request.Season, Episode: request.Episode, Languages: sprachen));
            }
        }
        else
        {
            // Ein Datei-Hash ist die genaueste Frage, die diese Quelle kennt — er identifiziert die
            // Videodatei und nicht nur den Film.
            if (hash is not null)
            {
                fragen.Add(new OsQuery(OsSearchBy.MovieHash, hash, Languages: sprachen));
            }

            if (imdb.Length > 0)
            {
                fragen.Add(new OsQuery(OsSearchBy.Imdb, imdb, Languages: sprachen));
            }
            else if (tmdb.Length > 0)
            {
                fragen.Add(new OsQuery(OsSearchBy.Tmdb, tmdb, Languages: sprachen));
            }
            else if (!string.IsNullOrWhiteSpace(request.Name))
            {
                fragen.Add(new OsQuery(
                    OsSearchBy.Name, request.Name, Year: request.Year, Languages: sprachen));
            }
        }

        if (fragen.Count == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "opensubtitles.com is searched by id, hash or name — the request carries none"));
        }

        // Die dokumentierte Suche-Einstellung `ai_translated` (Vorgabe der Seite: include). Was der
        // Betreiber für SubDL ausschaltet, kommt auch hier nicht herein: der Schalter dieser Quelle
        // steht mit Vorgabe AUS, dann geht `exclude` hinaus. Er gilt für JEDE Frage dieser Anfrage.
        string aiFilter = Settings.Switch(FieldAllowAiTranslatedSubs) ? "include" : "exclude";
        fragen = fragen.Select(frage => frage with { AiTranslated = aiFilter }).ToList();

        Ask erste = await AskAsync(fragen, ct).ConfigureAwait(false);
        if (erste.Fatal)
        {
            return SourceSearchAnswer.Because(erste.Fault!);
        }

        var treffer = new List<OsHit>(erste.Hits);
        SourceFaultInfo? fehler = erste.Fault;

        // DER SERIENWEG ZWEISTUFIG, weil die Anfrage nur EINE IMDb-Kennung trägt und niemand sagt, ob es
        // die der Folge oder die der Serie ist:
        //   1. die Folge-Kennung liefert Einträge, und deren feature_details nennen parent_imdb_id — die
        //      Kennung der Serie. Damit ist der zweite Weg zu stellen (gemessen: 6 statt 5 Treffer, weil
        //      parent_imdb_id + Staffel + Folge mehr Einträge findet als die Folge-Kennung allein).
        //   2. Liefert die Folge-Kennung NICHTS, kann die eingegangene Kennung die der Serie sein — dann
        //      wird sie direkt als parent_imdb_id versucht.
        if (request.IsSeries && (imdb.Length > 0 || tmdb.Length > 0) && request.Season is > 0 && request.Episode is > 0)
        {
            string? eltern = treffer
                .Select(t => t.ParentImdbId)
                .FirstOrDefault(kennung => kennung.Length > 0);
            eltern ??= treffer.Count == 0 && imdb.Length > 0 ? imdb : null;

            if (eltern is not null)
            {
                Ask zweite = await AskAsync(
                    new[]
                    {
                        new OsQuery(
                            OsSearchBy.ParentImdb, eltern, Series: true,
                            Season: request.Season, Episode: request.Episode, Languages: sprachen),
                    },
                    ct).ConfigureAwait(false);

                if (zweite.Fatal)
                {
                    return SourceSearchAnswer.Because(zweite.Fault!);
                }

                treffer.AddRange(zweite.Hits);
                fehler ??= zweite.Fault;
            }
        }

        // F-M825: der TMDb-Weg fragt die SERIE, und die Quelle filtert Staffel und Folge nicht mit
        // (gemessen: 37 Treffer fuer S01E01, erster Treffer S01E07). Ein Eintrag, der eine ANDERE Folge
        // nennt, ist nicht diese Folge — er faellt hier heraus. Weiss ein Eintrag nichts, bleibt er:
        // gefiltert wird nur, was sich widerspricht.
        if (request.IsSeries && request.Season is > 0 && request.Episode is > 0)
        {
            int vorher = treffer.Count;
            treffer = treffer
                .Where(t => t.Season is not > 0 || t.Episode is not > 0
                    || (t.Season == request.Season && t.Episode == request.Episode))
                .ToList();
            if (treffer.Count != vorher)
            {
                _context.Trace?.Invoke(
                    "opensubtitles.com: "
                    + request.Name
                    + " — " + (vorher - treffer.Count).ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + " Eintrag/Eintraege einer anderen Folge aussortiert (S"
                    + request.Season?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + "E" + request.Episode?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + " bleibt)");
            }
        }

        var kandidaten = new List<SourceCandidate>();
        var gesehen = new HashSet<string>(StringComparer.Ordinal);
        foreach (OsHit t in treffer)
        {
            // Der Eintrag kann in zwei Abrufen auftauchen (Folgen- und Serienweg) — die Satz-Kennung ist
            // seine Identität.
            if (t.SrtId.Length > 0 && !gesehen.Add(t.SrtId))
            {
                continue;
            }

            string release = t.Release.Length > 0 ? t.Release : t.FileName;
            kandidaten.Add(new SourceCandidate(
                HandlePrefix + t.FileId + ":" + t.SrtId,
                SourceNeutral.CandidateLanguage(t.Language, OsLanguages.FromSite),
                t.HearingImpaired,
                release,
                false)
            {
                Season = t.Season,
                Episode = t.Episode,
                Fps = t.Fps,
                Downloads = t.Downloads,
                Author = t.Uploader,
                OriginalName = t.FileName.Length > 0 ? t.FileName : null,
                EntryId = t.SrtId,

                // F-M808: die ADRESSE ist die Seite des Eintrags, nicht seine Kennung. Hier stand die
                // Satz-Kennung, und weil der Ablauf die Adresse als Griff benutzte, holte er damit eine
                // fremde Datei (gemessen: 8077308 → „Sanford and Son", 647 Cues, kroatisch, statt
                // „dir com" mit 1861 Cues, deutsch). Eine falsche Adresse scheitert jetzt laut (406),
                // statt still einen anderen Film zu liefern.
                Address = t.SrtId.Length > 0
                    ? "https://www.opensubtitles.com/en/subtitles/" + t.SrtId
                    : null,
                ReportId = null,
            });
        }

        if (kandidaten.Count == 0)
        {
            // Ohne Treffer ist die Aussage: die Quelle hat für diese Frage nichts. Der letzte Fehler, wenn
            // es einen gab, ist die bessere Auskunft als ein leeres „nichts".
            return fehler is null
                ? new SourceSearchAnswer(Array.Empty<SourceCandidate>())
                : SourceSearchAnswer.Because(fehler);
        }

        return new SourceSearchAnswer(kandidaten);
    }

    /// <summary>
    /// Stellt eine Reihe von Fragen und sammelt die Treffer. Ein Fehler, der die ganze Anfrage erledigt
    /// (Anmeldung, Kontingent, Drosselung), wird als <see cref="Ask.Fatal"/> gemeldet — dann sind weitere
    /// Abrufe derselben Anfrage sinnlos.
    /// </summary>
    /// <param name="fragen">Die Fragen, in der Reihenfolge, in der sie gestellt werden.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die Treffer aller Fragen, der letzte Fehler und ob er die Anfrage beendet.</returns>
    private async Task<Ask> AskAsync(IReadOnlyList<OsQuery> fragen, CancellationToken ct)
    {
        var treffer = new List<OsHit>();
        SourceFaultInfo? fehler = null;

        foreach (OsQuery frage in fragen)
        {
            OsSearchPage seite;
            try
            {
                seite = await _client.SearchAsync(frage, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                fehler = SourceFaultInfo.Transient(ex.Message);
                continue;
            }

            if (!seite.Ok)
            {
                SourceFaultInfo grund = Fault(seite.Status, seite.ResetUtc, seite.Reason);
                fehler = grund;
                if (grund.Kind is SourceFault.AuthFailed or SourceFault.RateLimited)
                {
                    // Anmeldung, Kontingent oder Drosselung: die nächste Frage scheitert genauso.
                    return new Ask(treffer, grund, Fatal: true);
                }

                continue;
            }

            treffer.AddRange(seite.Hits);
        }

        return new Ask(treffer, fehler, Fatal: false);
    }

    /// <inheritdoc />
    public async Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        (string dateiId, string satzId) = ParseHandle(request.Handle);
        if (dateiId.Length == 0)
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("no usable handle of this source"));
        }

        if (_client.ApiKey.Length == 0)
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.AuthFailed(
                "opensubtitles.com needs an API key — the source carries none"));
        }

        // F-M980 (Betreiber-Anweisung 12.12.2026: „wir cachen alles … alles was wir runterladen"):
        // erst die Ablage fragen. Ein Treffer kostet KEINEN Abruf — und damit auch keine Einheit des
        // Tageskontingents. Der Schluessel nennt die Datei selbst (file_id), nicht die Seite: die
        // Quelle liefert je Datei einen Koerper, und zwei Dateien duerfen sich nicht eine Zeile teilen.
        string cacheKey = "os-" + dateiId;
        if (_context.ArchiveCache is { } ablage
            && ablage.TryGetBody(cacheKey, out byte[]? ausAblage, out int subsInAblage)
            && ausAblage is { Length: > 0 })
        {
            _context.Trace?.Invoke(
                $"[Sub Scribe-Cache] hit \"{cacheKey}\" — {ausAblage.Length} B, {subsInAblage} subtitle(s), no request spent (F-M980)");
            return new SourceFetchAnswer(
                ausAblage,
                "os-" + dateiId + ".srt",
                satzId.Length > 0 ? satzId : dateiId,
                SourceNeutral.ContentHash(ausAblage))
            {
                Status = 200,
                ServedFromCache = true,
            };
        }

        try
        {
            // GEMESSEN: hier MUSS die Datei-Kennung stehen. Mit der Satz-Kennung antwortet die Quelle
            // ebenfalls 200 mit gültigem SRT, zieht das Kontingent ab und liefert einen völlig fremden
            // Untertitel — der Fehler sieht wie ein Erfolg aus.
            // F-M809: die Umrechnung steht im Auftrag (nur Quellen mit dieser Faehigkeit bekommen sie
            // gefuellt). Ohne sie geht der Abruf unveraendert raus.
            OsTicket ticket = await _client
                .DownloadAsync(dateiId, request.InFps, request.OutFps, ct)
                .ConfigureAwait(false);
            if (!ticket.Ok)
            {
                return SourceFetchAnswer.Because(Fault(ticket.Status, ticket.ResetUtc, ticket.Reason))
                    with { Status = ticket.Status };
            }

            byte[] bytes = await _client.FetchAsync(ticket.Link, ct).ConfigureAwait(false);
            if (bytes.Length == 0)
            {
                return SourceFetchAnswer.Because(Fault(_client.LastStatus, ticket.ResetUtc, null))
                    with { Status = _client.LastStatus };
            }

            string name = ticket.FileName.Length > 0
                ? ticket.FileName
                : "os-" + dateiId + ".srt";

            // F-M980: der Koerper wandert in die Ablage — auch ein einzelnes SRT, das dafuer in
            // einen Ein-Eintrag-Behälter gepackt wird. Beim naechsten Mal kostet dieselbe Datei
            // weder Abruf noch Kontingent.
            _context.ArchiveCache?.PutBody(cacheKey, bytes, name, request.Language);

            return new SourceFetchAnswer(bytes, name, satzId.Length > 0 ? satzId : dateiId,
                SourceNeutral.ContentHash(bytes))
            {
                Status = _client.LastStatus,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.Transient(ex.Message));
        }
    }

    /// <inheritdoc />
    public async Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        SourceTitleAnswer titel = request.EnsureTitle
            ? new SourceTitleAnswer(
                SourceTitleState.NotAskable, null,
                "opensubtitles.com files a subtitle under an id — there is no title to create")
            : SourceTitleAnswer.NotAsked;

        if (request.AsPack)
        {
            return SourceSendAnswer.Rejected("opensubtitles.com takes no season containers") with { Title = titel };
        }

        if (request.Bytes.Length == 0)
        {
            return SourceSendAnswer.Rejected("no bytes to send") with { Title = titel };
        }

        string? sprache = OsLanguages.UploadCode(request.Language);
        if (sprache is null)
        {
            return SourceSendAnswer.Rejected("language unknown to opensubtitles.com: " + request.Language)
                with { Title = titel };
        }

        string imdb = DigitsOf(request.Target.ImdbId);
        if (imdb.Length == 0)
        {
            return SourceSendAnswer.Rejected(
                "opensubtitles.com files a subtitle under an IMDb id — the target names none")
                with { Title = titel };
        }

        // WAS DIE GRENZE TRÄGT: der Abruf verlangt den Hash und die Größe der VIDEODATEI
        // (moviehash, moviebytesize). Beide stehen im Auftrag (MediaHash/MediaBytes) und
        // werden hier nur noch weitergereicht. Fehlt einer, geht er NICHT geraten hinaus (der Hash nur,
        // wenn er die Form eines OpenSubtitles-Hashs hat): dann ordnet die Quelle den Eintrag keinem
        // Film zu — wie bisher.
        OsUpload abgabe = BuildUpload(request, sprache, imdb);

        if (request.DryRun)
        {
            // Ein Trockenlauf baut, was er senden würde, und sendet nichts. Er ist KEIN Urteil über
            // die Sache — deshalb scheitert er hier, statt „angenommen" zu melden.
            return SourceSendAnswer.Failed("dry run — the payload was built and not sent") with { Title = titel };
        }

        try
        {
            OsUploadResult ergebnis = await _client.UploadAsync(abgabe, ct).ConfigureAwait(false);
            return Translate(ergebnis) with { Title = titel };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return SourceSendAnswer.Failed(ex.Message) with { Title = titel };
        }
    }

    /// <summary>
    /// Baut die Abgabe aus dem Auftrag — die EINE Stelle, an der die Felder der Grenze auf die
    /// Felder der Seite abgebildet werden. Sie ist öffentlich, weil genau hier die zwei Felder
    /// ankommen, die nur DIESE Quelle liest (<see cref="SourceSendRequest.MediaHash"/>,
    /// <see cref="SourceSendRequest.MediaBytes"/>), und weil eine Prüfung das Ergebnis sehen muss, ohne
    /// eine Abgabe zu senden.
    /// <para>
    /// Der Hash geht nur hinaus, wenn er die Form eines OpenSubtitles-Hashs hat (16 Hex-Zeichen) —
    /// unser eigener Bestands-Hash ist kein solcher Hash. Die Größe geht mit, wenn sie bekannt ist
    /// (&gt; 0). Was fehlt, bleibt <c>null</c>: die Route nimmt das an und ordnet den Eintrag keinem
    /// Film zu. Geraten wird nichts.
    /// </para>
    /// </summary>
    /// <param name="request">Der Auftrag des Laufs.</param>
    /// <param name="subLanguageId">Das dreistellige Sprachkennzeichen der Seite.</param>
    /// <param name="imdb">Die IMDb-Nummer ohne <c>tt</c>.</param>
    /// <returns>Die Abgabe, wie sie hinausgehen würde.</returns>
    public static OsUpload BuildUpload(SourceSendRequest request, string subLanguageId, string imdb)
    {
        ArgumentNullException.ThrowIfNull(request);

        return new OsUpload(
            request.Bytes,
            request.FileName.Length > 0 ? request.FileName : "subtitle.srt",
            subLanguageId,
            request.ReleaseName.Length > 0 ? request.ReleaseName : request.FileName,
            imdb,
            MovieHash: LooksLikeMovieHash(request.MediaHash) ? request.MediaHash.Trim().ToLowerInvariant() : null,
            MovieSize: request.MediaBytes > 0 ? request.MediaBytes : null,
            request.HearingImpaired,
            ForeignPartsOnly: false,
            HighDefinition: LooksHighDefinition(request.Quality));
    }

    /// <inheritdoc />
    public async Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);

        // Kein Meldeweg: /subtitles/{id}/report und /subtitles/{id}/rate antworten 404 (gemessen
        // 29.11.2026). Es gibt also keine Antwort, die ein Urteil wäre.
        return SourceReportAnswer.Failed("opensubtitles.com has no reporting channel");
    }

    /// <summary>
    /// F-M685: das Urteil der Quelle in den EINEN Ausgang der Grenze. Am gemessenen Verhalten:
    /// 200/201 ist angenommen, 409 „already in database" ist ebenfalls angenommen (die Datei liegt schon
    /// dort — mehr wollte der Lauf nicht), 401 ist fehlgeschlagen (Anmeldung), 406/429 ist beschäftigt
    /// (Kontingent bzw. Drosselung), 400 ist eine Absage mit dem Klartext der Quelle.
    /// </summary>
    /// <param name="ergebnis">Die Antwort der Quelle.</param>
    /// <returns>Die Antwort der Grenze.</returns>
    public static SourceSendAnswer Translate(OsUploadResult ergebnis)
    {
        ArgumentNullException.ThrowIfNull(ergebnis);

        if (!ergebnis.Sent)
        {
            return SourceSendAnswer.Failed("nothing was sent");
        }

        if (ergebnis.Status is 200 or 201)
        {
            return SourceSendAnswer.Accepted(
                reason: "the entry carries no feature id and earns no credit (beta route)");
        }

        if (ergebnis.Status == 409)
        {
            // „already in database" ist ein Ja: der Untertitel liegt dort, nur eben schon.
            return SourceSendAnswer.Accepted(reason: "already in database");
        }

        // F-M815 (gemessen 29.11.2026, 21:34): Ein 403 ist hier KEIN vorübergehender Fehler, sondern ein
        // Nein mit Namen. Der Klartext der Quelle lautete
        // {"error_code":"uploads_not_enabled","message":"Uploads are not enabled for this API consumer.
        // Please contact us to request upload access."} — dieser Verbraucherschlüssel darf gar nicht
        // abgeben. Als „fehlgeschlagen" verbucht, sieht das im Lauf wie ein Netzfehler aus und wird beim
        // nächsten Mal wieder versucht; als Absage mit dem Satz der Quelle steht die Wahrheit im Bericht,
        // und der Lauf lässt es bleiben.
        if (ergebnis.Status == 403
            && ergebnis.Response is { } ruhig
            && ruhig.Contains("uploads_not_enabled", StringComparison.OrdinalIgnoreCase))
        {
            return SourceSendAnswer.Rejected(
                "uploads are not enabled for this API consumer — opensubtitles.com must grant upload access");
        }

        if (ergebnis.Status is 401 or 403)
        {
            return SourceSendAnswer.Failed("HTTP " + ergebnis.Status.ToString(CultureInfo.InvariantCulture));
        }

        if (ergebnis.Status is 406 or 429)
        {
            return SourceSendAnswer.Busy(null, "HTTP " + ergebnis.Status.ToString(CultureInfo.InvariantCulture));
        }

        if (ergebnis.Status is 0 or >= 500)
        {
            return SourceSendAnswer.Failed("HTTP " + ergebnis.Status.ToString(CultureInfo.InvariantCulture));
        }

        return SourceSendAnswer.Rejected(ergebnis.Response ?? "HTTP " + ergebnis.Status.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Der normalisierte Fehler zu einem Status der Quelle.
    /// <para>
    /// 406 ist bei dieser Quelle ZWEIERLEI (beides gemessen): „Kontingent/Drosselung" — dann nennt die
    /// Antwort eine Frist oder spricht von <c>rate limit</c> — und „die Anfrage war falsch"
    /// (<c>406 Invalid file_id</c>, als eine Datei-Kennung übergeben wurde, die es nicht gibt). Nur das
    /// Erste ist eine Bremse; das Zweite ist eine Absage und darf den Lauf nicht warten lassen.
    /// </para>
    /// </summary>
    /// <param name="status">Der HTTP-Status.</param>
    /// <param name="resetUtc">Die Frist der Quelle, wenn sie eine genannt hat.</param>
    /// <param name="reason">Der Klartext der Quelle, wenn sie einen mitgibt.</param>
    /// <returns>Der Fehler.</returns>
    private SourceFaultInfo Fault(int status, DateTime? resetUtc, string? reason)
    {
        if (status == 406)
        {
            bool bremse = resetUtc is not null
                || Mentions(reason, "rate limit", "rate-limit", "quota", "limit", "allowed");
            return bremse
                ? SourceFaultInfo.RateLimited(SourceNeutral.SecondsUntil(resetUtc, _context.Clock), reason ?? "HTTP 406")
                : SourceFaultInfo.Rejected(reason ?? "HTTP 406");
        }

        return SourceNeutral.FaultForStatus(status, resetUtc, _context.Clock)
               ?? SourceFaultInfo.Rejected(reason);
    }

    /// <summary>Steht einer der Sätze im Klartext der Quelle?</summary>
    /// <param name="reason">Der Klartext.</param>
    /// <param name="worte">Die Sätze, nach denen gesucht wird.</param>
    /// <returns>Wahr, wenn einer vorkommt.</returns>
    private static bool Mentions(string? reason, params string[] worte)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return false;
        }

        return worte.Any(wort => reason.Contains(wort, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Zerlegt den Griff <c>f:&lt;file_id&gt;:&lt;satz_id&gt;</c>. Ein Griff ohne Präfix (nur Ziffern) wird
    /// weiter gelesen: die Datei-Kennung allein nennt dieselbe Datei.
    /// </summary>
    /// <param name="handle">Der Griff der Suche.</param>
    /// <returns>Datei-Kennung und Satz-Kennung.</returns>
    private static (string FileId, string SrtId) ParseHandle(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            return (string.Empty, string.Empty);
        }

        string rest = handle.StartsWith(HandlePrefix, StringComparison.Ordinal)
            ? handle[HandlePrefix.Length..]
            : handle;
        string[] teile = rest.Split(':');
        string datei = DigitsOf(teile[0]);
        string satz = teile.Length > 1 ? DigitsOf(teile[1]) : string.Empty;
        return (datei, satz);
    }

    /// <summary>Nur die Ziffern einer Kennung — die Quelle will IMDb-Nummern ohne <c>tt</c>.</summary>
    /// <param name="value">Die Kennung.</param>
    /// <returns>Die Ziffern, oder leer.</returns>
    private static string DigitsOf(string? value)
        => value is null ? string.Empty : new string(value.Where(char.IsDigit).ToArray());

    /// <summary>
    /// Sieht der Wert wie ein OpenSubtitles-Hash aus? Er ist sechzehn Hex-Zeichen lang (gemessen an einer
    /// echten Datei: <c>8d2dd2be936615f3</c>). Unser eigener Bestands-Hash ist KEIN solcher Hash — er
    /// wird deshalb nicht als <c>moviehash</c> verschickt, sondern nur, wenn er die Form hat.
    /// </summary>
    /// <param name="value">Der Hash aus der Anfrage.</param>
    /// <returns>Wahr, wenn er als <c>moviehash</c> taugt.</returns>
    private static bool LooksLikeMovieHash(string? value)
        => value is { Length: 16 } && value.All(zeichen => Uri.IsHexDigit(zeichen));

    /// <summary>Das Ergebnis einer Reihe von Fragen: Treffer, letzter Fehler und ob er alles beendet.</summary>
    /// <param name="Hits">Die Treffer aller gestellten Fragen.</param>
    /// <param name="Fault">Der letzte Fehler, oder null.</param>
    /// <param name="Fatal">Wahr, wenn der Fehler weitere Fragen sinnlos macht.</param>
    private sealed record Ask(IReadOnlyList<OsHit> Hits, SourceFaultInfo? Fault, bool Fatal);

    /// <summary>
    /// Trägt der Qualitätsname eine HD-Angabe? Die Route kennt dafür ein eigenes Feld
    /// (<c>high_definition</c>); welcher unserer Werte hineingeht, entscheidet die Quelle nicht — hier
    /// steht die schmale Zuordnung, die der Lauf schon berechnet hat.
    /// </summary>
    /// <param name="quality">Der Qualitäts-/Release-Name.</param>
    /// <returns>Wahr für 720p und darüber.</returns>
    private static bool LooksHighDefinition(string? quality)
    {
        string q = (quality ?? string.Empty).ToUpperInvariant();
        return q.Contains("720", StringComparison.Ordinal)
            || q.Contains("1080", StringComparison.Ordinal)
            || q.Contains("2160", StringComparison.Ordinal)
            || q.Contains("4K", StringComparison.Ordinal)
            || q.Contains("UHD", StringComparison.Ordinal);
    }
}
