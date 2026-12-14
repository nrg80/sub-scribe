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
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Language;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Subdl;

/// <summary>
/// F-M682: die Quelle SubDL hinter der Grenze. Dünner Adapter auf <see cref="ScribeApiClient"/> —
/// er übersetzt die neutralen Aufträge in die Aufrufe, die es schon gibt, und deren Antworten zurück.
/// Kein eigener Netzaufruf, kein eigener HttpClient, keine eigene Kennungsform nach außen.
/// <para>
/// Diese Quelle sucht über Kennungen (IMDb, TMDb), nicht über einen Namen: <c>SearchesByName</c> ist
/// deshalb falsch, und eine Anfrage ohne Kennung endet als
/// <see cref="SourceFault.NoSearchBase"/> statt in einer geratenen Suche.
/// </para>
/// </summary>
public sealed class SubdlEngine : ISourceEngine
{
    /// <summary>Der Schlüssel dieser Quelle — derselbe Wert, den der Bestand führt.</summary>
    public const string SourceKey = "subdl";

    /// <summary>
    /// F-M729/F-M730: setzt den Zugang aus der EIGENEN Datei dieser Quelle (<c>sources/subdl.json</c>) auf
    /// den Client — an genau EINER Stelle, damit die vier Aufträge, die Konto-Pflege und die
    /// Selbstauskunft nicht drei Wahrheiten über denselben Zugang bekommen. Steht in der Datei nichts,
    /// bleibt stehen, was der Client schon trägt.
    /// </summary>
    /// <param name="client">Der gereichte Client.</param>
    /// <param name="settings">Die Einstellungen dieser Quelle.</param>
    public static void ApplyCredentials(Api.ScribeApiClient client, SourceSettings settings)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.Secret(FieldApiKey) is { Length: > 0 } key)
        {
            client.ApiKey = key;
        }

        if (settings.Text(FieldAccount) is { Length: > 0 } account)
        {
            client.Username = account;
        }

        if (settings.Secret(FieldPassword) is { Length: > 0 } password)
        {
            client.Password = password;
        }
    }

    /// <summary>Der Griff trägt seine Herkunft: <c>n:</c> + Eintrags-Kennung.</summary>
    private const string HandlePrefix = "n:";

    /// <summary>F-M686: der zweite Griff — <c>u:</c> + Adresse des Eintrags (Archiv-Weg, F-M471).</summary>
    private const string AddressPrefix = "u:";

    /// <summary>F-M450: die Seitenzahl-Obergrenze der Suche (Sicherheit, nicht Takt).</summary>
    private const int MaxSearchPages = 20;

    /// <summary>F-M691: der Upload-Schalter in der eigenen Datei dieser Quelle.</summary>
    public const string FieldUploadEnabled = SourceSwitches.UploadField;

    /// <summary>F-M691: der Download-Schalter in der eigenen Datei dieser Quelle.</summary>
    public const string FieldDownloadEnabled = SourceSwitches.DownloadField;

    /// <summary>F-M693: der Staffelpack-Schalter in der eigenen Datei dieser Quelle.</summary>
    public const string FieldPacksEnabled = SourceSwitches.PacksField;

    /// <summary>F-M693: der Melde-Schalter in der eigenen Datei dieser Quelle.</summary>
    public const string FieldReportEnabled = SourceSwitches.ReportField;

    /// <summary>
    /// F-M711 (Betreiberansage 22.11.2026: „Die 2 verbleibenden subdl only Einstellungen können dann auch
    /// in den endpoint kasten und das badge subdl only kann entfallen"): die drei Einstellungen, die in
    /// der Oberfläche den Merker „SubDL only" trugen, gehören in die Karte DIESER Quelle.
    /// </summary>
    public const string FieldUploadContinueAfterLimit = "uploadContinueAfterLimit";

    /// <summary>F-M711: Fortsetzen nach der Tagesgrenze — Download-Richtung.</summary>
    public const string FieldDownloadContinueAfterLimit = "downloadContinueAfterLimit";

    /// <summary>F-M711: maschinell übersetzte Einreichungen (SUBDL AI) zulassen.</summary>
    public const string FieldAllowAiTranslatedSubs = "allowAiTranslatedSubs";

    /// <summary>F-M683: der Schlüssel des API-Schlüssels in der eigenen Datei dieser Quelle.</summary>
    public const string FieldApiKey = "apiKey";

    /// <summary>F-M683: der Schlüssel des Kontonamens in der eigenen Datei dieser Quelle.</summary>
    public const string FieldAccount = "account";

    /// <summary>F-M694: der Schlüssel des Kontopassworts in der eigenen Datei dieser Quelle.</summary>
    public const string FieldPassword = "password";

    /// <summary>F-M683: der Schlüssel der Adresse in der eigenen Datei dieser Quelle.</summary>
    public const string FieldBaseUrl = "baseUrl";

    /// <summary>F-M683: der Schlüssel des Staffel-ZIP-Schalters in der eigenen Datei dieser Quelle.</summary>
    public const string FieldPreferSeasonZip = "preferSeasonZip";

    /// <summary>
    /// F-M683: die Felder, die DIESE Quelle erklärt — in der Reihenfolge, in der sie erscheinen.
    /// <para>
    /// Vier Felder, und jedes hat einen Grund: der Schlüssel ist Pflicht, weil ohne ihn weder Suche noch
    /// Abruf geht; der Kontoname gehört zur Anmeldung; die Adresse ist die, die dieser Build wirklich
    /// benutzt (<see cref="ScribeApiClient.ApiBase"/>, nicht eine abgetippte zweite Fassung); der
    /// Schalter ist die Betreiberansage vom 22.11.2026 („Staffel zips bevorzugen ist ebenfalls eine
    /// eigenschaft von subdl\") und steht auf AN, weil ein Staffelpack eine Folge je Lauf bedient und
    /// damit weniger Abrufe kostet als die Einzeldateien derselben Staffel.
    /// </para>
    /// <para>
    /// <c>account</c> ist nur sichtbar, solange ein Schlüssel abgelegt ist — ohne Schlüssel gibt es
    /// keine Anmeldung, zu der ein Konto gehören könnte (<see cref="SourceFieldVisibility"/>).
    /// </para>
    /// </summary>
    public static IReadOnlyList<SourceField> Declared { get; } = new SourceField[]
    {
        // F-M693: die vier Möglichkeiten dieser Quelle stehen als Reihe oben auf der Karte, jede mit
        // ihrem eigenen Schalter (Betreiberansage 22.11.2026: „Badges upload /download /packs / report.
        // Each with it's own toogle"). F-M691 hatte die beiden Richtungen schon hierher geholt; jetzt
        // kommen Packs und Meldung dazu, weil auch sie Eigenschaften DIESER Quelle sind.
        new(FieldUploadEnabled, "Upload", SourceFieldKind.Switch, Default: "false", Group: SourceField.Badges,
            Help: null),
        new(FieldDownloadEnabled, "Download", SourceFieldKind.Switch, Default: "true", Group: SourceField.Badges,
            Help: null),
        new(FieldPacksEnabled, "Packs", SourceFieldKind.Switch, Default: "true", Group: SourceField.Badges,
            Help: null),
        new(FieldReportEnabled, "Report", SourceFieldKind.Switch, Default: "true", Group: SourceField.Badges,
            Help: "Sends a report for a broken subtitle of this source. Default: on."),
        new(FieldApiKey, "API key", SourceFieldKind.Secret, Default: string.Empty, Required: true,
            Help: "Free API key after registration at subdl.com.",
            HelpUrl: "https://subdl.com", HelpLink: "subdl.com"),
        // F-M694 (Betreiberansage 22.11.2026: „Subdl... Api key, email, password."): die drei Zugänge,
        // die ein Mensch bei SubDL einträgt. Bis hierher stand hier „Account"; die Seite sagte damit
        // nicht, was hineingehört (nämlich die E-Mail-Adresse des Kontos). Der Schlüssel in der Datei
        // bleibt `account` — er ist der stabile Name, an dem der Bestand hängt.
        // F-M748 (Betreiberbefund 25.11.2026: "2 api keys ein pw zur zeit"): Geheimnisse sind die zwei
        // Schluessel und das Passwort — die Adresse bleibt gewoehnlicher Text und traegt kein Auge.
        new(FieldAccount, "Email", SourceFieldKind.Text,
            Help: "Login credentials at subdl.com.",
            HelpUrl: "https://subdl.com", HelpLink: "subdl.com",
            VisibleWhen: new SourceFieldVisibility(FieldApiKey, "set")),
        new(FieldPassword, "Password", SourceFieldKind.Secret,
            Help: null,
            VisibleWhen: new SourceFieldVisibility(FieldApiKey, "set")),
        // F-M692: die Adresse ist KEIN Feld mehr (Betreiberansage 22.11.2026: „Well address is not
        // needed … Url is fixed, no gui need"). Sie steht als Konstante im Client dieses Builds; eine
        // Einstellung dafür wäre eine Frage, die niemand beantworten muss.
        // Betreiberanweisung 25.11.2026: "Und wording in beiden zu prefer season pack aendern" — der
        // Schalter heisst ueberall gleich; der Schluessel in der Datei bleibt preferSeasonZip.
        new(FieldPreferSeasonZip, "Prefer season pack", SourceFieldKind.Switch, Default: "true",
            Help: "Takes the season pack instead of single episodes."),
        // F-M711: die drei frueheren "SubDL only"-Einstellungen der Weboberflaeche. Die Vorgaben sind
        // genau die Alt-Werte der Konfiguration (on/on/off) — der Nachtrag aendert kein Verhalten.
        new(FieldUploadContinueAfterLimit, "Continue after limit (upload)", SourceFieldKind.Switch,
            Default: "true", Help: "Waits for the daily quota reset, then carries on."),
        new(FieldDownloadContinueAfterLimit, "Continue after limit (download)", SourceFieldKind.Switch,
            Default: "true", Help: "Waits for the daily quota reset, then carries on."),
        new(FieldAllowAiTranslatedSubs, "Allow AI translated subs", SourceFieldKind.Switch,
            Default: "false",
            Help: "Accepts machine-translated subs of the SubDL AI account."),
    };

    private readonly ScribeApiClient _client;
    private readonly SourceEngineContext _context;

    /// <summary>
    /// Initializes a new instance of the <see cref="SubdlEngine"/> class.
    /// </summary>
    /// <param name="client">Der SubDL-Client des Laufs — er trägt seinen Zugang bereits.</param>
    /// <param name="context">Was das Plugin reicht (Logger, Zeitgeber, Archiv-Cache).</param>
    /// <param name="seasonPacks">Steht diese Quelle in diesem Lauf im Pack-Slot?</param>
    /// <param name="settings">
    /// F-M683: die Einstellungen aus der EIGENEN Datei dieser Quelle. Fehlt der Parameter, gelten die
    /// Vorgaben (kein Datenordner bekannt) — dann bleibt der Zugang des gereichten Clients maßgeblich.
    /// </param>
    public SubdlEngine(
        ScribeApiClient client, SourceEngineContext context, bool seasonPacks, SourceSettings? settings = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _context = context ?? throw new ArgumentNullException(nameof(context));
        Settings = settings ?? SourceSettings.Empty(SourceKey, Declared);

        // F-M683: die Datei ist die Quelle der Wahrheit, sobald sie einen Schlüssel trägt. Die
        // Konfiguration hat ihn beim ersten Start EINMAL hineingeschrieben (SourceSettingsSeed); danach
        // liest die Engine hier. Ist die Datei kaputt, wird NICHTS übernommen — die Quelle gilt dann als
        // nicht eingerichtet und sagt das (SearchAsync), statt mit einem halben Zugang zu laufen.
        if (Settings.IsConfigured && Settings.Secret(FieldApiKey) is { Length: > 0 } schluessel)
        {
            _client.ApiKey = schluessel;
        }

        Account = Settings.Text(FieldAccount);
        // F-M719: der Schalter "Packs" gilt fuer beide Richtungen — steht er aus, wird auch beim
        // Holen kein Staffel-Archiv verlangt (die Vorliebe bleibt zusaetzlich ihr eigener Schalter).
        PreferSeasonZip = (SourceSwitches.Flag(SourceKey, FieldPacksEnabled) ?? seasonPacks)
            && Settings.Switch(FieldPreferSeasonZip);

        // F-M694: E-Mail und Passwort aus der Datei an DENSELBEN Client, den der Lauf benutzt (die
        // Registry reicht eine Instanz an alle Etagen). Die Datei antwortet zuerst; steht dort nichts,
        // bleibt der Zugang stehen, den der Client schon trägt (Alt-Wert aus der Plugin-Konfiguration).
        if (Account.Length > 0)
        {
            _client.Username = Account;
        }

        if (Settings.Secret(FieldPassword) is { Length: > 0 } passwort)
        {
            _client.Password = passwort;
        }

        // F-M692: kein Adressvergleich mehr. Seit die Adresse kein Feld ist, liest `Settings.Url` den
        // Vorgabewert eines nicht erklärten Feldes — also "" — und meldete bei JEDEM Aufruf, die Datei
        // nenne eine leere Adresse. Eine Meldung über ein Feld, das es nicht gibt, ist keine Warnung,
        // sondern Rauschen (so auf prod gesehen, 22.11.2026).

        Capabilities = Seat with
        {
            // F-M693: Meldung und Staffelpack sind Schalter DIESER Quelle. Die Datei antwortet zuerst,
            // der Alt-Wert (bzw. der Slot des Laufs) nur, solange sie nichts sagt.
            CanReport = SourceSwitches.Flag(SourceKey, FieldReportEnabled) ?? Seat.CanReport,
            CanSeasonPacks = SourceSwitches.Flag(SourceKey, FieldPacksEnabled) ?? seasonPacks,

            // F-M866: die Selbstauskunft der Hauptsuche — Status der letzten Suchantwort und die
            // Treffer, die sie wegen einer falschen Feldangabe verworfen hat.
            Diagnostics = new SubdlDiagnostics(_client),
        };
    }

    /// <summary>
    /// F-M866: die Selbstauskunft der Hauptsuche. Sie liest den Client, den sie ohnehin hält; der Lauf
    /// sieht nur die Schnittstelle.
    /// </summary>
    private sealed class SubdlDiagnostics : ISourceDiagnostics
    {
        private readonly ScribeApiClient _client;

        public SubdlDiagnostics(ScribeApiClient client) => _client = client;

        public int LastStatus => _client.LastStatus;

        public int FormatRejected => _client.LastRejectedByFormat;

        public string? ContainerError => null;

        public string? ResolvedMediaNumber => null;

        public string MediaNumberField => SourceKey;
    }

    /// <summary>
    /// F-M768: was SubDL IST — der Sitz in der Frage-Reihenfolge und alles, was nicht vom Lauf abhängt.
    /// Die Registry führt diese Zeile (eine je Quelle); die Instanz übernimmt sie unverändert.
    /// </summary>
    public static SourceCapabilities Seat { get; } = new SourceCapabilities
    {
        Key = SourceKey,
        DisplayName = "SubDL.com",
        TabName = "SubDL",   // F-M746: Beschriftung des Reiters

        // F-M769: SubDL fuehrt die Hauptsuche (Id-Pruefung, Backfill, HI-Pool, Quota) und holt ihre
        // Bytes als ganzes Archiv. Beides waren Namensvergleiche im Ablauf.
        IsMainSearch = true,
        OwnsArchiveFetch = true,

        CanUpload = true,
        // F-M762: SubDL haengt an jeden Upload einen Nachlauf — erst der holt die endgueltige
        // Eintrags-Nummer zur Griff-Nummer. Deshalb mahnt ein Lauf MIT SubDL den Termin an.
        CanPostprocess = true,
        // F-M696: SubDL fuehrt Serien UND Filme.
        ServesSeries = true,
        ServesMovies = true,
        CanReport = true,
        CanHearingImpaired = true,
        // F-M997: die API nimmt `season_number` ohne `episode_number` — eine Frage je Staffel.
        SearchTakesSeasonAlone = true,
        CanOfferSeasonPacks = true,
        CanCreateTitle = false,
        CanQuota = true,
        SearchesByImdb = true,
        SearchesByTmdb = true,
        SearchesByName = false,
        SearchesByHash = false,

        // F-M72/F-M649: die Seite nennt ihre Grenze selbst — 500 Untertitel je Stunde. Einen
        // Mindestabstand nennt sie nicht; den hält der Takt des Laufs (GlobalRateLimiter).
        Pace = new SourcePace(UploadsPerHour: 500, MinCallPauseSeconds: 0),

        // F-M10/F-M557: die Sprachbrücke dieser Quelle steht in LanguageMapper, nicht hier.
        Language = SourceLanguages.Voice(SourceKey),
    };

    /// <inheritdoc />
    public SourceCapabilities Capabilities { get; }

    /// <inheritdoc />
    public IReadOnlyList<SourceField> Fields => Declared;

    /// <summary>Gets F-M683: die Einstellungen, die diese Engine aus ihrer Datei gelesen hat (Vorgaben, wo nichts steht).</summary>
    public SourceSettings Settings { get; }

    /// <summary>Gets F-M683: der Kontoname aus der eigenen Datei (leer, wenn keiner eingetragen ist).</summary>
    public string Account { get; }

    /// <summary>Gets F-M683: die Adresse aus der eigenen Datei.</summary>
    public string BaseUrl { get; }

    /// <summary>Gets F-M683: Staffel-ZIPs bevorzugen (Vorgabe an).</summary>
    public bool PreferSeasonZip { get; }

    /// <inheritdoc />
    public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!Settings.IsConfigured)
        {
            // F-M683: die eigene Datei gilt nicht — diese Quelle ist nicht eingerichtet. Der Grund
            // steht im Klartext, ohne jeden Wert aus der Datei.
            return SourceSearchAnswer.Because(SourceFaultInfo.AuthFailed(Settings.Problem));
        }

        if (string.IsNullOrWhiteSpace(request.ImdbId) && string.IsNullOrWhiteSpace(request.TmdbId))
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "SubDL is searched by id — the request names neither an IMDb id nor a TMDb number"));
        }

        if (string.IsNullOrWhiteSpace(_client.ApiKey))
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.AuthFailed("no SubDL API key configured"));
        }

        var sprachen = SourceNeutral.MapLanguages(request.Languages, LanguageMapper.MapToSubdl);
        // F-M996 (Betreiberregel 12.12.2026): die HI-Seite wird NUR geholt, wenn die Anfrage sie
        // ausdruecklich nennt. Ohne Merkmal bleibt es bei einem Abruf mit der Mischung, wie die Quelle
        // sie anbietet; `hi=1` und `hi=0` gehen je einzeln hinaus. Deshalb fuehrt subdl das Merkmal
        // weiter im Schluessel — `SearchSweepsBothHiSides` bleibt hier aus.
        List<SubtitleCandidate>? gefunden;
        try
        {
            gefunden = await _client.SearchSubtitlesAsync(
                request.ImdbId,
                request.TmdbId,
                request.Season ?? 0,
                request.Episode ?? 0,
                sprachen.Count == 0 ? null : string.Join(",", sprachen),
                MaxSearchPages,
                ct,

                // F-M686: die Suchbreite kommt aus der Anfrage (F-M95) — sie ist der eine Einstellwert,
                // der Suche UND Auswahl begrenzt.
                request.EarlyStop,
                request.HearingImpaired).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidOperationException ex)
        {
            // Der Client wirft, wenn die Kennung fehlt — das ist ein Zugangsfehler, kein Netzfehler.
            return SourceSearchAnswer.Because(SourceFaultInfo.AuthFailed(ex.Message));
        }
        catch (Exception ex)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.Transient(ex.Message));
        }

        if (gefunden is null)
        {
            // F-M906 (Betreiberbefund 05.12.2026, „SubDL lief gestern auch ins api Limit"): ein 429
            // mit {"error":"daily_limit"} traegt keine Zahlen mit — kein x-ratelimit-*, kein
            // retry-after. Bis hierher wurde daraus „the search answered nothing usable", also ein
            // Netzfehler mit Strikes; die Quelle verschwand ohne Quittung, das Recovery-Feuer kannte
            // „subdl" nicht, und der naechste Nachlauf fragte sie gar nicht erst.
            //
            // Der Name im Rumpf sagt: das Kontingent ist gemeint. Einmal /api/v2/me fragen (ein
            // einziger zusaetzlicher Aufruf, nur in diesem Ausnahmefall) — steht dort ein Topf auf 0,
            // ist die Quelle bis zu dessen Reset GANZ aus (Suchen ohne Holen waere sinnlos), und der
            // Grund nennt den Topf. Ist alles frei, war es eine Rand-Ueberlast: Strikes wie bisher.
            if (_client.BodyDailyLimit)
            {
                var gelesen = await _client.ReadQuotaAsync(forDownload: true, ct).ConfigureAwait(false);
                var zahlen = _client.Quota;

                // F-M909: `ReadQuotaAsync(forDownload: true)` antwortet `Spent` nur, wenn der
                // DOWNLOAD-Topf leer ist. Der Betreiber hat aber entschieden, dass einer von beiden
                // reicht, um die Quelle ganz abzuschalten („Suche ohne Download macht keinen Sinn").
                // Deshalb entscheidet hier der gelesene Stand, nicht das Etikett der Abfrage: ist
                // irgendein Topf leer, ist es eine Quittung — sonst war es Rand-Ueberlast und bleibt
                // ein Streich. Vorher war der Zweig „search allowance spent" unerreichbar, und ein
                // `daily_limit` bei leerem Suchtopf lief wieder als Netzfehler in die Strikes.
                if (gelesen != Api.QuotaRead.Unreadable && zahlen != null
                    && (zahlen.SearchExhausted || zahlen.DownloadsExhausted))
                {
                    string topf = zahlen.SearchExhausted
                        ? $"search allowance spent ({zahlen.SearchUsed}/{zahlen.SearchLimit})"
                        : $"download limit spent ({zahlen.DownloadsUsed}/{zahlen.DownloadsLimit})";
                    int? sekunden = SourceNeutral.SecondsUntil(zahlen.ResetAtUtc, _context.Clock);
                    return SourceSearchAnswer.Because(SourceFaultInfo.RateLimited(sekunden, topf));
                }
            }

            return SourceSearchAnswer.Because(SourceFaultInfo.Transient("the search answered nothing usable"));
        }

        var kandidaten = new List<SourceCandidate>(gefunden.Count);
        foreach (SubtitleCandidate c in gefunden)
        {
            // F-M686: kein Kandidat fällt hier weg. Zwei Griffe gibt es: der Eintrags-Griff
            // (<c>n:</c> + Kennung, der v2-Weg) und der Adress-Griff (<c>u:</c> + Adresse, der
            // Archiv-Weg über die alte Adresse). Ein Eintrag ohne Kennung ist NICHT verschwunden —
            // er wird angeboten und beim Holen an seiner Adresse geholt, genau wie vorher.
            string griff = !string.IsNullOrWhiteSpace(c.NId)
                ? HandlePrefix + c.NId
                : AddressPrefix + c.Url;

            kandidaten.Add(new SourceCandidate(
                griff,

                // F-M907 (Messung 05.12.2026 auf jf-test): die Grenze gibt die Sprache in ISO 639-2
                // weiter — wie jede andere Quelle (Subsource, OS, TVST, MST rufen alle
                // SourceNeutral.CandidateLanguage). Hier stand der kurze Code der API („DE", „EN"),
                // und der Lauf vergleicht Kandidaten mit der gefragten ISO-Sprache („DEU", „ENG"):
                // 17 Treffer wurden zu 0 Kandidaten, jede Sprache galt als „not available", und die
                // Suche wurde für 7 Tage zurückgestellt. Sichtbar wurde es erst, als SubDL als
                // einzige Quelle lief; vorher verdeckte „0 hit(s)" den Fehler.
                SourceNeutral.CandidateLanguage(c.Language),
                c.HearingImpaired,
                c.ReleaseName,
                c.FullSeason || c.UnpackFiles.Count > 0)
            {
                // F-M686: was der Ablauf zum Ranken, Melden und Buchen braucht — gefüllt von der
                // Quelle, neutral benannt. EntryId ist die Marke des Bestands, Address die Adresse
                // des Eintrags, ReportId die Kennung des Meldewegs.
                Season = c.Season,
                Episode = c.Episode,
                EpisodeFrom = c.EpisodeFrom,
                EpisodeEnd = c.EpisodeEnd,
                Fps = c.Fps,
                Downloads = c.DownloadCount,
                Author = c.Author,
                OriginalName = c.OriginalName,
                EntryId = c.SubdlId,
                Address = c.Url,
                ReportId = c.NId,
                ContainerFileCount = c.UnpackFiles.Count, // F-M760: die Zahl steht im Behälter selbst
                Members = c.UnpackFiles
                    .Select(m => new SourceMember(m.Name, m.Season, m.Episode, m.HearingImpaired))
                    .ToList(),
            });
        }

        // F-M683: „Staffel zips bevorzugen" ist eine Eigenschaft DIESER Quelle. Gefragt ist ein
        // Behälter, der Schalter steht an und die Quelle hat Staffel-ZIPs angeboten: sie stehen vorn,
        // die Reihenfolge der übrigen bleibt die Reihenfolge der Quelle (stabile Sortierung).
        if (PreferSeasonZip && request.WantsPack && kandidaten.Any(k => k.IsPack))
        {
            kandidaten = kandidaten.OrderByDescending(k => k.IsPack).ToList();
        }

        return new SourceSearchAnswer(kandidaten);
    }

    /// <inheritdoc />
    public async Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Handle))
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("no handle"));
        }

        // F-M686: der Adress-Griff holt aus dem Archiv, das hinter SEINER Adresse liegt (F-M386/F-M471)
        // — derselbe Cache, derselbe Weg wie der Eintrags-Griff.
        if (request.Handle.StartsWith(AddressPrefix, StringComparison.Ordinal))
        {
            string adresse = request.Handle[AddressPrefix.Length..];
            try
            {
                byte[]? mitglied = await _client
                    .ExtractArchiveMemberAsync(adresse, request.MemberName, ct).ConfigureAwait(false);
                return mitglied is { Length: > 0 } mitgliedInhalt
                    ? new SourceFetchAnswer(
                        mitgliedInhalt,
                        request.MemberName ?? string.Empty,
                        adresse,
                        SourceNeutral.ContentHash(mitgliedInhalt))
                    : SourceFetchAnswer.Because(SourceFaultInfo.NotFound("the archive delivered no such member"));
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

        string nId = request.Handle.StartsWith(HandlePrefix, StringComparison.Ordinal)
            ? request.Handle[HandlePrefix.Length..]
            : request.Handle;

        if (string.IsNullOrWhiteSpace(nId))
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("no entry id"));
        }

        DownloadOutcome outcome;
        try
        {
            outcome = await _client.DownloadV2FileAsync(
                nId, ct, request.Season, request.Episode ?? 0, request.MemberName)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.Transient(ex.Message));
        }

        if (!outcome.HasContent || outcome.Content is not { Length: > 0 } inhalt)
        {
            // F-M686: der Status der Quelle reist mit — ein echtes 200 ohne Inhalt (GenuineEmpty) ist
            // etwas anderes als eine Absage, und der Ablauf wiederholt genau diesen Fall (F-M455).
            return SourceFetchAnswer.Because(
                SourceNeutral.FaultForStatus(outcome.Status, _client.RateLimitResetUtc, _context.Clock)
                ?? SourceFaultInfo.NotFound(outcome.Label)) with { Status = outcome.Status };
        }

        // F-M686: der Name, den die Quelle nennt — und KEIN erfundener, wenn sie keinen nennt. Ein
        // „<kennung>.srt" aus unserer Hand landete sonst als Dateiname in einem Bericht an die Quelle.
        string name = outcome.Member ?? string.Empty;

        return new SourceFetchAnswer(inhalt, name, nId, SourceNeutral.ContentHash(inhalt))
        {
            Status = outcome.Status,
            // F-M998: lag das Archiv schon auf der Platte („v2-…", written 0.0 h ago), war das kein
            // Abruf. Das Kennzeichen entsteht im Client und ging hier verloren — ein und dasselbe
            // Staffelpack stand danach fünfmal als Download in der Statistik.
            ServedFromCache = outcome.ServedFromCache,
        };
    }

    /// <inheritdoc />
    public async Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // F-M734: diese Quelle findet ihren Titel über IMDb/TMDb (F-M501/F-M508) — es gibt nichts
        // anzulegen. Die Titel-Frage wird beantwortet, ohne den Versand aufzuhalten: `CanCreateTitle`
        // steht bei ihr auf false, wer sie also mit EnsureTitle fragt, bekommt ein ehrliches Nein.
        SourceTitleAnswer titel = request.EnsureTitle
            ? new SourceTitleAnswer(
                SourceTitleState.NotAskable,
                Reason: "SubDL finds titles by their ids — there is nothing to create")
            : SourceTitleAnswer.NotAsked;

        string sprache = LanguageMapper.MapToSubdl(request.Language) ?? string.Empty;
        if (sprache.Length == 0)
        {
            return SourceSendAnswer.Rejected("language unknown to SubDL: " + request.Language) with { Title = titel };
        }

        if (!request.AsPack && request.Bytes.Length == 0)
        {
            return SourceSendAnswer.Rejected("no bytes to send") with { Title = titel };
        }

        if (request.AsPack && request.Members.Count == 0)
        {
            return SourceSendAnswer.Rejected("no files to send") with { Title = titel };
        }



        try
        {
            UploadResult ergebnis = request.AsPack
                ? await SendPackAsync(request, sprache, ct).ConfigureAwait(false)
                : await _client.UploadSubtitleAsync(
                    Encoding.UTF8.GetString(request.Bytes),
                    request.FileName,
                    sprache,
                    request.ReleaseName,

                    // F-M687: die Qualität und die Bildrate sind Angaben des LAUFS — er hat sie aus dem
                    // Release-Namen gelesen (F-M344/F-M350) und reicht sie mit dem Auftrag herüber. Eine
                    // hier geratene wäre schlechter als keine.
                    request.Quality,
                    request.Target.ImdbId,
                    request.Target.TmdbId,
                    request.Target.IsSeries,
                    request.Target.Season ?? 0,
                    request.Target.Episode,
                    ct,
                    request.HearingImpaired,
                    Framerate(request)).ConfigureAwait(false);

            return Verdict(ergebnis) with { Title = titel };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Netz: kein Urteil der Quelle, aber auch kein „beschäftigt" — Failed (F-M685).
            return SourceSendAnswer.Failed(ex.Message);
        }
    }

    /// <inheritdoc />
    public async Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.RemoteId))
        {
            return SourceReportAnswer.Failed("no remote id");
        }

        try
        {
            ScribeReportResult ergebnis = await _client
                .ReportBrokenSubtitleAsync(request.RemoteId, Category(request.Kind), request.Text, ct)
                .ConfigureAwait(false);

            return ReportVerdict(ergebnis);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return SourceReportAnswer.Failed(ex.Message);
        }
    }

    /// <summary>
    /// F-M450: die vier Kategorien der Seite, aus der neutralen Art des Defekts. Die Seite kennt die
    /// Worte <c>not_a_subtitle</c>, <c>wrong_release_info</c>, <c>other</c> (und <c>stolen</c>, das
    /// dieser Lauf nie benutzt).
    /// </summary>
    /// <param name="kind">Die neutrale Art.</param>
    /// <returns>Die Kategorie der Seite.</returns>
    private static string Category(SourceReportKind kind) => kind switch
    {
        SourceReportKind.Missing => "not_a_subtitle",
        SourceReportKind.Unplayable => "not_a_subtitle",
        SourceReportKind.WrongContent => "wrong_release_info",
        SourceReportKind.WrongLanguage => "wrong_release_info",
        _ => "other",
    };

    /// <summary>Der Behälter: ein Aufruf, die Mitglieder als Dateien.</summary>
    /// <param name="request">Die Abgabe.</param>
    /// <param name="sprache">Der Sprachcode der Seite.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Das Urteil des Clients.</returns>
    private Task<UploadResult> SendPackAsync(SourceSendRequest request, string sprache, CancellationToken ct)
    {
        var dateien = request.Members
            .Select(m => (m.FileName, Encoding.UTF8.GetString(m.Bytes)))
            .ToList();

        int von = request.Members.Count == 0 ? request.Target.Episode ?? 0 : request.Members.Min(m => m.Episode);
        int bis = request.Members.Count == 0 ? request.Target.Episode ?? 0 : request.Members.Max(m => m.Episode);

        // F-M687: die Release-Namen ALLER Folgen reisen mit (das Feld ist eine Liste) — der Lauf hat sie
        // aus seinen Mitgliedern zusammengestellt. Fehlt die Liste, gilt der eine Name des Behälters.
        IReadOnlyList<string> releases = request.Releases.Count > 0
            ? request.Releases
            : new[] { request.ReleaseName };

        return _client.UploadSeasonPackAsync(
            dateien,
            request.ReleaseName,
            sprache,
            releases,
            request.Quality,
            request.Target.ImdbId,
            request.Target.TmdbId,
            request.Target.Season ?? 0,
            von,
            bis,
            ct,
            request.HearingImpaired,
            Framerate(request));
    }

    /// <summary>
    /// F-M687: der Bildraten-Code des Auftrags, oder SubDLs dokumentierter Vorgabewert <c>0</c>
    /// („unbekannt", F-M350), wenn der Lauf keinen kennt — derselbe Wert, den der Lauf vorher selbst
    /// hineingereicht hat.
    /// </summary>
    /// <param name="request">Die Abgabe.</param>
    /// <returns>Der Code.</returns>
    private static string Framerate(SourceSendRequest request)
        => string.IsNullOrEmpty(request.Framerate) ? "0" : request.Framerate;

    /// <summary>
    /// F-M685: das Urteil des Clients in den EINEN Ausgang der Grenze — am echten Verhalten der Quelle
    /// gemessen: <c>{"success": true}</c> heißt angenommen, <c>already-uploaded</c> und
    /// „duplicate upload: identical file already published" heißen abgelehnt (im Wortlaut der Quelle),
    /// ein 429 bzw. der Stundendeckel heißt beschäftigt (mit der Reset-Zeit, wenn der Client sie kennt),
    /// und alles Unbeantwortete — Timeout, Netz, Abbruch — heißt fehlgeschlagen.
    /// </summary>
    /// <param name="ergebnis">Das Ergebnis des Uploads.</param>
    /// <returns>Die Antwort der Grenze.</returns>
    private SourceSendAnswer Verdict(UploadResult ergebnis)
        => Translate(ergebnis, _client.RateLimitResetUtc, _context.Clock);

    /// <summary>
    /// F-M685: die Übersetzung selbst — als reine Funktion, damit sie ohne Netz prüfbar ist. Sie ist
    /// die EINZIGE Stelle, an der die Antwort des SubDL-Clients zu einem Ausgang der Grenze wird.
    /// </summary>
    /// <param name="ergebnis">Das Ergebnis des Uploads.</param>
    /// <param name="resetUtc">Die Reset-Zeit der Quelle, wenn sie eine genannt hat.</param>
    /// <param name="clock">Der Zeitgeber des Laufs.</param>
    /// <returns>Die Antwort der Grenze.</returns>
    public static SourceSendAnswer Translate(UploadResult ergebnis, DateTime? resetUtc, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(ergebnis);

        if (ergebnis.Ok || ergebnis.SourceAccepted)
        {
            return SourceSendAnswer.Accepted(ergebnis.SourceId, ergebnis.Reason);
        }

        // „vorübergehend nicht möglich" ist ein Ausgang, kein Nebenfeld: 429 und der Stundendeckel
        // kommen hier an, und die Wartezeit steht AM AUSGANG.
        if (ergebnis.TemporarilyBusy)
        {
            return SourceSendAnswer.Busy(SourceNeutral.SecondsUntil(resetUtc, clock), ergebnis.Reason);
        }

        // Niemand hat geantwortet (Timeout, Netz, Abbruch): kein Urteil über den Untertitel.
        if (ergebnis.Unanswered)
        {
            return SourceSendAnswer.Failed(ergebnis.Reason);
        }

        // Es gibt eine Entscheidung. Der Klartext der Quelle gewinnt gegen unseren kurzen Grund.
        return SourceSendAnswer.Rejected(ergebnis.SourceText ?? ergebnis.Reason ?? "refused");
    }

    /// <summary>
    /// F-M685: dasselbe für die Meldung — der Client kennt drei Ausgänge, die Grenze vier, und
    /// „beschäftigt" heißt hier wie dort dasselbe.
    /// </summary>
    /// <param name="ergebnis">Das Ergebnis der Meldung samt Grund (F-M878).</param>
    /// <returns>Die Antwort der Grenze.</returns>
    private SourceReportAnswer ReportVerdict(ScribeReportResult ergebnis)
        => TranslateReport(ergebnis, _client.RateLimitResetUtc, _context.Clock);

    /// <summary>
    /// F-M685: die Übersetzung einer Meldung, als reine Funktion (ohne Netz prüfbar).
    /// </summary>
    /// <param name="ergebnis">Das Ergebnis der Meldung.</param>
    /// <param name="resetUtc">Die Reset-Zeit der Quelle, wenn sie eine genannt hat.</param>
    /// <param name="clock">Der Zeitgeber des Laufs.</param>
    /// <returns>Die Antwort der Grenze.</returns>
    public static SourceReportAnswer TranslateReport(ScribeReportResult ergebnis, DateTime? resetUtc, TimeProvider clock)
        => ergebnis.Outcome switch
        {
            ScribeReportOutcome.Accepted => SourceReportAnswer.Accepted(),
            ScribeReportOutcome.Busy => SourceReportAnswer.Busy(
                SourceNeutral.SecondsUntil(resetUtc, clock), ergebnis.Detail ?? "HTTP 429"),

            // F-M878: der Grund kommt aus dem Versuch selbst — Status, Rumpf oder der Hinweis, dass
            // gar nichts gesendet wurde. Der Pauschsatz „die Quelle hat nicht bestätigt" behauptete
            // eine Ablehnung, auch wenn der Aufruf nie rausging.
            _ => SourceReportAnswer.Failed(ergebnis.Detail ?? "the source did not confirm the report"),
        };
}
