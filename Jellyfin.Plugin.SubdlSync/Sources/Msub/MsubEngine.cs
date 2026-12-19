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
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Language;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Msub;

/// <summary>
/// F-M682: die Film-Adresse der zweiten Quelle hinter der Grenze. Dünner Adapter auf
/// <see cref="MovieSubtitlesClient"/>.
/// <para>
/// Diese Quelle kennt nur Filme: sie sucht über den Namen (und vergleicht Titel UND Jahr eng), sie
/// kennt keine Staffel-Behälter, und sie hat keinen Meldeweg — <see cref="SourceCapabilities.CanReport"/>
/// ist deshalb falsch, und <see cref="ReportAsync"/> antwortet nur, es gehe nicht.
/// </para>
/// </summary>
public sealed class MsubEngine : ISourceEngine
{
    /// <summary>Der Schlüssel dieser Quelle — derselbe Wert, den der Bestand führt.</summary>
    public const string SourceKey = "moviesubtitles";

    /// <summary>
    /// F-M871 (Betreiberanweisung 01.12.2026: „Wie reagiert mst denn generell auf not found, error, not
    /// available. Dementsprechend den Status anpassen"): was diese Quelle zuletzt geantwortet hat, in einem
    /// Satz fuer die Statuszeile. Drei Faelle, drei Bedeutungen: „films only" (die Quelle wurde gar nicht
    /// gefragt — Serien fuehrt sie nicht), ein Fehler der Seite („HTTP 500"), und sonst nichts — „nichts
    /// gefunden" ist eine Antwort und braucht keinen Vermerk.
    /// </summary>
    public static string? LetzteAntwort => _letzteAntwort;

    private static volatile string? _letzteAntwort;

    /// <summary>Der Griff trägt seine Herkunft: <c>m:</c> + Filmnummer + <c>:</c> + Eintrags-Kennung.</summary>
    private const string HandlePrefix = "m:";

    /// <summary>
    /// F-M712 (Betreiberbefund 22.11.2026: „Wir haben schon auf mst hochgeladen"): der Upload dieser
    /// Quelle ist belegt — der Weg steht seit F-M508 (Etappe 2b) im Code
    /// (<see cref="Api.Endpoints.MovieSubtitlesUploadEndpoint"/>), und es wurde bereits dorthin
    /// abgegeben. Die Vorgabe ist AUS: hochgeladen wird nur, wer den Schalter setzt.
    /// </summary>
    public const string FieldUploadEnabled = SourceSwitches.UploadField;

    /// <summary>F-M691: der Download-Schalter in der eigenen Datei dieser Quelle.</summary>
    public const string FieldDownloadEnabled = SourceSwitches.DownloadField;

    /// <summary>F-M683: der Schlüssel der Adresse in der eigenen Datei dieser Quelle.</summary>
    public const string FieldBaseUrl = "baseUrl";

    /// <summary>F-M683: der Schlüssel des Zugangs in der eigenen Datei dieser Quelle.</summary>
    public const string FieldAccess = "access";

    /// <summary>
    /// F-M683: die Felder, die DIESE Quelle erklärt — in dieser Reihenfolge. Die Adresse mit der
    /// Vorgabe, die der Client dieses Builds wirklich benutzt (<see cref="MovieSubtitlesClient.BaseUrl"/>),
    /// und ein Geheimfeld „Zugang", das HEUTE LEER IST: die Seite verlangt keinen (gemessen 15.11.2026 —
    /// <c>/login.php</c>, <c>/panel.php</c> und <c>/upload.php</c> antworten mit 302 auf <c>/</c>).
    /// </summary>
    public static IReadOnlyList<SourceField> Declared { get; } = new SourceField[]
    {
        // F-M712: Upload und Download als Badges wie bei den anderen Quellen — der Upload ist echt (schon
        // benutzt), steht aber auf AUS, bis der Betreiber ihn einschaltet.
        new(FieldUploadEnabled, "Upload", SourceFieldKind.Switch, Default: "false",
            Group: SourceField.Badges, Help: null),
        new(FieldDownloadEnabled, "Download", SourceFieldKind.Switch, Default: "true", Group: SourceField.Badges,
            Help: null),
        // F-M692: die Adresse ist kein Feld mehr — sie steht fest im Client dieses Builds.
        // F-M695 (Betreiberbefund 22.11.2026: „Not sure what access means for mst."): auch das Feld
        // "Access" ist weg. Es war von Anfang an leer und sein Hilfetext sagte selbst, dass die Seite
        // keinen Zugang verlangt (gemessen 15.11.2026: /login.php, /panel.php und /upload.php antworten
        // mit 302 auf /). Ein Feld, das nichts abfragt und nichts bewirkt, ist eine Frage ohne Antwort.
    };

    private readonly MovieSubtitlesClient _client;
    private readonly SourceEngineContext _context;

    /// <summary>
    /// F-M686: der Such- und Holweg dieser Quelle — SIE hält ihn, nicht mehr der Ablauf. Die Instanz
    /// lebt so lange wie die Engine, damit ihr Seitenmerker (15 Minuten, F-M507) für den ganzen Lauf
    /// gilt und eine Seite je Film EINMAL geholt wird, auch wenn sechs Sprachen fehlen.
    /// </summary>
    private readonly Api.Endpoints.MovieSubtitlesDownloadEndpoint _weg;

    /// <summary>
    /// Initializes a new instance of the <see cref="MsubEngine"/> class.
    /// </summary>
    /// <param name="client">Der Film-Client des Laufs, oder null — dann baut ihn die Engine über den
    /// gereichten HttpClient.</param>
    /// <param name="context">Was das Plugin reicht (HttpClient, Logger, Zeitgeber).</param>
    /// <param name="settings">F-M683: die Einstellungen aus der eigenen Datei dieser Quelle.</param>
    public MsubEngine(MovieSubtitlesClient? client, SourceEngineContext context, SourceSettings? settings = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _client = client ?? new MovieSubtitlesClient(context.Http);
        _weg = new Api.Endpoints.MovieSubtitlesDownloadEndpoint(_client, context.Logger);
        Settings = settings ?? SourceSettings.Empty(SourceKey, Declared);
        // F-M695: die Seite verlangt keinen Zugang — es gibt nichts zu lesen.
        HasAccess = false;

        // F-M692: kein Adressvergleich mehr — die Adresse ist kein Feld. `Settings.Url` läse sonst den
        // Vorgabewert eines nicht erklärten Feldes ("") und meldete bei jedem Aufruf eine leere Adresse.

        Capabilities = Seat with
        {
            // F-M769: die Selbstauskunft dieser Quelle — der Ablauf liest den Status ihres Weges,
            // ohne den Film-Client zu kennen.
            Diagnostics = new MsubDiagnostics(_client),
        };
    }

    /// <summary>F-M769: die Selbstauskunft der Film-Adresse — sie liest nur den Status ihres Weges.</summary>
    private sealed class MsubDiagnostics : ISourceDiagnostics
    {
        private readonly MovieSubtitlesClient _client;

        public MsubDiagnostics(MovieSubtitlesClient client) => _client = client;

        public int LastStatus => _client.LastStatus;

        public int FormatRejected => 0;

        public string? ContainerError => null;

        public string? ResolvedMediaNumber => null;

        public string MediaNumberField => string.Empty;
    }

    /// <summary>
    /// F-M768: was moviesubtitles.org IST. Der SITZ ist <c>tvst</c> — gemeinsam mit der Serien-Adresse,
    /// und die Medienart entscheidet, welche von beiden ihn einnimmt.
    /// F-M769: <see cref="SourceCapabilities.NeedsFilmRecord"/> ist ihre Eigenheit: sie sucht über Titel
    /// und Jahr eines TMDb-Films und braucht vorher die Nummer, unter der die Seite den Film führt.
    /// </summary>
    public static SourceCapabilities Seat { get; } = new SourceCapabilities
    {
        Key = SourceKey,
        DisplayName = "moviesubtitles.org",
        TabName = "mst",   // F-M746: Beschriftung des Reiters
        Family = "tvst",   // F-M768: ein Sitz, zwei Adressen

        // F-M712: Upload ist eine Fähigkeit DIESER Quelle. Der Betreiber hat sie eingefordert
        // („Wir haben schon auf mst hochgeladen"); die Sperre ist nicht die Fähigkeit, sondern der
        // Schalter in der eigenen Datei — seine Vorgabe ist AUS (F-M508: „Bevor wir falsche Sprachen
        // hochladen, laden wir nix hoch.").
        CanUpload = true,
        // F-M696: moviesubtitles.org fuehrt ausschliesslich Filme.
        ServesSeries = false,
        ServesMovies = true,
        CanReport = false,
        CanHearingImpaired = false,
        CanOfferSeasonPacks = false,
        CanSeasonPacks = false,
        CanCreateTitle = true,
        NeedsFilmRecord = true,   // F-M769: Titel/Jahr aus TMDb + Filmnummer aus dem Bestand
        SearchesByImdb = false,
        SearchesByTmdb = false,
        SearchesByName = true,
        SearchesByHash = false,
        Pace = new SourcePace(),
        Language = SourceLanguages.Voice(SourceKey),
    };

    /// <inheritdoc />
    public SourceCapabilities Capabilities { get; }

    /// <inheritdoc />
    public IReadOnlyList<SourceField> Fields => Declared;

    /// <summary>Gets F-M683: die Einstellungen, die diese Engine aus ihrer Datei gelesen hat (Vorgaben, wo nichts steht).</summary>
    public SourceSettings Settings { get; }

    /// <summary>Gets F-M683: die Adresse aus der eigenen Datei.</summary>
    public string BaseUrl { get; }

    /// <summary>Gets F-M683: ist ein Zugang abgelegt? (Die Seite verlangt heute keinen — der Wert wird nur geführt.)</summary>
    public bool HasAccess { get; }

    /// <inheritdoc />
    public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!Settings.IsConfigured)
        {
            // F-M683: die eigene Datei gilt nicht — diese Quelle ist nicht eingerichtet.
            _letzteAntwort = "not configured";
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(Settings.Problem));
        }

        if (request.IsSeries)
        {
            _letzteAntwort = "films only";
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "moviesubtitles.org holds films only"));
        }

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "moviesubtitles.org is searched by name — the request carries none"));
        }

        // F-M686: EIN Auftrag, je gewünschter Sprache EIN Abruf über den Weg dieser Quelle. Die Nummer
        // des Films, wenn der Bestand sie schon kennt (<see cref="SourceSearchRequest.MediaNumber"/>),
        // führt — dann wird nicht gesucht; sonst löst der Weg sie über Titel und Jahr auf.
        var kandidaten = new List<SourceCandidate>();
        foreach (string sprache in request.Languages.Count > 0 ? request.Languages : new[] { string.Empty })
        {
            string? code = MovieSubtitlesClient.SiteLanguage(sprache);
            if (code is null)
            {
                // Führt die Seite die Sprache nicht, hat sie nichts anzubieten — ein Ergebnis, kein Fehler.
                continue;
            }

            IReadOnlyList<Api.Endpoints.SubtitleHit> treffer;
            try
            {
                treffer = await _weg.SearchAsync(
                    new Api.Endpoints.SubtitleQuery(
                        request.Name,
                        null,
                        request.TmdbId,
                        Season: 0,
                        Episode: 0,
                        sprache,
                        Year: request.Year ?? 0,
                        MovieId: request.MediaNumber),
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // F-M871: ein Fehler der Seite ist eine Antwort — die Zeile nennt ihn, und im Lauf kostet er
                // einen Streich, nicht den ganzen Lauf.
                _letzteAntwort = Kurz(ex.Message);
                return SourceSearchAnswer.Because(SourceFaultInfo.Transient(ex.Message));
            }

            foreach (Api.Endpoints.SubtitleHit h in treffer)
            {
                kandidaten.Add(new SourceCandidate(
                    h.Id,
                    // F-M908: die Bruecke der Seite gehoert an diesen Aufruf — ohne sie wurde aus dem
                    // Kuerzel "br" (Brasilianisch) ueber die amtliche Tafel "BRE", also Bretonisch.
                    // Dieselbe Grenze wie tvst/os/subsource benutzen.
                    SourceNeutral.CandidateLanguage(h.Language, MsubLanguages.FromSite),
                    false,
                    h.Release,
                    false)
                {
                    EntryId = h.Id,
                    Address = h.Id,
                    ReportId = h.Id,
                });
            }
        }

        _letzteAntwort = null;   // F-M871: „nichts gefunden" ist eine Antwort, kein Zustand

        if (kandidaten.Count == 0 && request.MediaNumber is null)
        {
            // Ohne Nummer und ohne Treffer: die Quelle kennt den Film nicht. Der Grund ist eine Aussage
            // über die Quelle, keine über die Anfrage.
            return SourceSearchAnswer.Because(SourceFaultInfo.NotFound(
                "no film record for '" + request.Name + "' at moviesubtitles.org"));
        }

        return new SourceSearchAnswer(kandidaten);
    }

    /// <summary>
    /// F-M871: eine Meldung der Seite auf Zeilenlänge bringen — die Statuszeile ist kein Fehlerbericht.
    /// </summary>
    /// <param name="text">Was die Quelle oder der Client gesagt hat.</param>
    /// <returns>Der erste Satz, höchstens 48 Zeichen.</returns>
    private static string Kurz(string? text)
    {
        string satz = (text ?? string.Empty).Split('\n')[0].Trim();
        foreach (char ende in new[] { '.', ';' })
        {
            int stelle = satz.IndexOf(ende, StringComparison.Ordinal);
            if (stelle > 0)
            {
                satz = satz[..stelle];
            }
        }

        return satz.Length <= 48 ? satz : satz[..48].TrimEnd() + "…";
    }

    /// <inheritdoc />
    public async Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Handle))
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("no handle of this source"));
        }

        // F-M686: der Griff ist die Kennung, die die Suche ausgegeben hat (die Eintragsnummer der
        // Seite). Die alte Schreibweise <c>m:film:eintrag</c> wird weiter gelesen — sie nennt dieselbe
        // Nummer, und ein Griff von vorher soll nicht plötzlich unlesbar sein.
        string kennung = request.Handle;
        if (request.Handle.StartsWith(HandlePrefix, StringComparison.Ordinal))
        {
            string[] teile = request.Handle[HandlePrefix.Length..].Split(':');
            kennung = teile.Length == 2 ? teile[1] : string.Empty;
        }

        if (!int.TryParse(kennung, NumberStyles.Integer, CultureInfo.InvariantCulture, out int eintrag)
            || eintrag <= 0)
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("unreadable handle"));
        }

        try
        {
            // F-M980: erst die Ablage fragen — ein Treffer kostet keinen Abruf. Schluessel nennt die
            // Eintragsnummer der Filmseite, also genau diese eine Datei.
            string cacheKey = "msub-" + kennung;
            if (_context.ArchiveCache is { } ablage
                && ablage.TryGetBody(cacheKey, out byte[]? ausAblage, out _)
                && ausAblage is { Length: > 0 })
            {
                _context.Trace?.Invoke(
                    $"[Sub Scribe-Cache] hit \"{cacheKey}\" — {ausAblage.Length} B, no request spent (F-M980)");
                return new SourceFetchAnswer(
                    ausAblage,
                    "msub-" + kennung + ".srt",
                    kennung,
                    SourceNeutral.ContentHash(ausAblage))
                {
                    Status = 200,
                    ServedFromCache = true,
                };
            }

            // F-M686: derselbe Holweg wie bisher — die Filmseite braucht die Eintragsnummer, nicht die
            // Filmnummer.
            Api.Endpoints.SubtitlePayload? payload = await _weg.FetchAsync(
                new Api.Endpoints.SubtitleHit(
                    Configuration.SubtitleProvider.MovieSubtitles,
                    kennung,

                    // F-M686: die Sprache der Frage reist mit — bei einer geschnittenen Datei wählt die
                    // Quelle danach ihren Teil (F-M507).
                    request.Language,
                    string.Empty,
                    string.Empty,
                    false),
                ct).ConfigureAwait(false);

            if (payload is null || payload.Content.Length == 0)
            {
                return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("the download delivered nothing"));
            }

            // F-M980: der Koerper wandert in die Ablage (einzelnes SRT wird dafuer gepackt).
            _context.ArchiveCache?.PutBody(cacheKey, payload.Content, payload.FileName, request.Language);

            return new SourceFetchAnswer(
                payload.Content,
                payload.FileName,
                kennung,
                SourceNeutral.ContentHash(payload.Content))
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
            return SourceFetchAnswer.Because(
                SourceNeutral.FaultForStatus(_client.LastStatus, null, _context.Clock)
                ?? SourceFaultInfo.Transient(ex.Message));
        }
    }

    /// <inheritdoc />
    public async Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.AsPack)
        {
            return SourceSendAnswer.Rejected("moviesubtitles.org takes no season containers");
        }

        string? sprache = MovieSubtitlesClient.SiteLanguage(request.Language);
        if (sprache is null)
        {
            return SourceSendAnswer.Rejected("language unknown to the page: " + request.Language);
        }

        if (request.Bytes.Length == 0)
        {
            return SourceSendAnswer.Rejected("no bytes to send");
        }

        try
        {
            // F-M687: die Filmnummer, die der Lauf schon aufgelöst hat (F-M508), führt — der Versand
            // sucht nicht ein zweites Mal und legt hier nichts an. Nur ohne Nummer (direkter Aufruf)
            // wird über Titel und Jahr gesucht, genau wie im Endpunkt zuvor.
            int film = int.TryParse(
                request.Target.MediaId,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int vorhandene)
                && vorhandene > 0
                ? vorhandene
                : 0;

            // F-M734: steht „leg den Titel an" im Auftrag, ist das die Titel-Frage der Seite — suchen,
            // Doppeleintrag vermeiden, anlegen, nachsehen. Der Ablauf schreibt die Kennung in den Bestand;
            // hier wird sie nur benutzt und zurückgemeldet.
            SourceTitleAnswer titel = SourceTitleAnswer.NotAsked;
            if (request.EnsureTitle)
            {
                if (film > 0)
                {
                    titel = new SourceTitleAnswer(
                        SourceTitleState.Ready, film.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    titel = await new Api.Endpoints.MsubMovieLookup(_client, _context.Logger)
                        .FindOrCreateAsync(request.Target.Title, request.Target.Year, request.DryRun, ct)
                        .ConfigureAwait(false);

                    film = int.TryParse(titel.TitleId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int neu)
                           && neu > 0
                        ? neu
                        : 0;

                    if (!titel.Resolved)
                    {
                        return SourceSendAnswer
                            .Rejected(titel.Reason ?? "no film entry for '" + request.Target.Title + "'")
                            with { Title = titel };
                    }
                }
            }
            else if (film <= 0)
            {
                film = await _client
                    .FindMovieAsync(request.Target.Title, request.Target.Year, ct)
                    .ConfigureAwait(false)
                    ?? 0;
            }

            if (film <= 0)
            {
                return SourceSendAnswer
                    .Rejected("no film entry for '" + request.Target.Title + "'")
                    with { Title = titel };
            }

            // F-M1112: die Filmnummer wird VOR dem Senden geprueft, und zwar am Formular selbst
            // (add.php?tvid=…, nicht ?let=). Ist sie nicht bespielbar, bekommt der Titel EINE zweite
            // Chance ueber die Seitensuche: mit Eintrag wird die Nummer nur geprueft, ohne Eintrag wird
            // gesucht und — wenn der Auftrag es erlaubt — angelegt (F-M734). Danach wird erneut geprueft.
            // Ein Trockenlauf fragt nicht, er sendet ohnehin nichts.
            if (!request.DryRun && !await _client.FilmUsableForUploadAsync(film, ct).ConfigureAwait(false))
            {
                if (!request.EnsureTitle)
                {
                    return SourceSendAnswer
                        .Rejected("the film id is not usable for an upload (no form on add.php?tvid=…)")
                        with { Title = titel };
                }

                titel = await new Api.Endpoints.MsubMovieLookup(_client, _context.Logger)
                    .FindOrCreateAsync(request.Target.Title, request.Target.Year, dryRun: false, ct)
                    .ConfigureAwait(false);

                int zweite = int.TryParse(titel.TitleId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int gefunden)
                              && gefunden > 0
                    ? gefunden
                    : 0;

                if (zweite <= 0
                    || !await _client.FilmUsableForUploadAsync(zweite, ct).ConfigureAwait(false))
                {
                    return SourceSendAnswer
                        .Rejected(titel.Reason ?? "no usable film entry for '" + request.Target.Title + "'")
                        with { Title = titel };
                }

                // Die Suche hat eine andere, bespielbare Nummer gefunden — die fuehrt jetzt.
                film = zweite;
            }

            long? tmdb = long.TryParse(request.Target.TmdbId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long zahl)
                ? zahl
                : null;

            MovieSubtitlesUpload payload = MovieSubtitlesClient.BuildUpload(
                film,
                sprache,
                request.ReleaseName,
                request.FileName,
                request.Bytes,

                // F-M511: die Seite kennt ihre neun Rip-Werte und sonst nichts — die Abbildung von
                // unserem Qualitätsnamen auf ihr Auswahlfeld ist ihre eigene Tabelle (F-M506) und steht
                // deshalb HIER, nicht im Ablauf.
                rip: MovieSubtitlesClient.RipFromQuality(request.Quality),
                author: null,
                tmdbId: tmdb,
                imdbId: request.Target.ImdbId,

                // Der Kommentar ist der TEXT DES PLUGINS — die Kennungszeile baut der Client.
                commentExtra: request.Comment,
                movieTitle: request.Target.Title,
                year: request.Target.Year ?? 0);

            MovieSubtitlesUploadResult ergebnis = await _client
                .UploadAsync(payload, dryRun: false, ct)
                .ConfigureAwait(false);

            return Verdict(ergebnis) with { Title = titel };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ArgumentException ex)
        {
            return SourceSendAnswer.Rejected(ex.Message);
        }
        catch (Exception ex)
        {
            return SourceSendAnswer.Failed(ex.Message);
        }
    }

    /// <inheritdoc />
    public async Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);

        // Diese Seite hat keinen Meldeweg: es gibt keine Antwort, also kein Urteil — Failed.
        return SourceReportAnswer.Failed("moviesubtitles.org has no reporting channel");
    }

    /// <summary>
    /// F-M685: das Urteil der Seite in den EINEN Ausgang der Grenze. Am echten Verhalten der Seite:
    /// „Film nicht hochladbar" heißt abgelehnt (im Wortlaut der Seite), ein 429 heißt beschäftigt, ein
    /// Anmeldefehler oder Serverfehler heißt fehlgeschlagen.
    /// </summary>
    /// <param name="ergebnis">Die Antwort der Seite.</param>
    /// <returns>Die Antwort der Grenze.</returns>
    private static SourceSendAnswer Verdict(MovieSubtitlesUploadResult ergebnis)
        => Translate(ergebnis);

    /// <summary>
    /// F-M685: die Übersetzung selbst — als reine Funktion, damit sie ohne Netz prüfbar ist.
    /// </summary>
    /// <param name="ergebnis">Die Antwort der Seite.</param>
    /// <returns>Die Antwort der Grenze.</returns>
    public static SourceSendAnswer Translate(MovieSubtitlesUploadResult ergebnis)
    {
        ArgumentNullException.ThrowIfNull(ergebnis);

        if (!ergebnis.Sent)
        {
            // Nichts ging hinaus: keine Antwort der Seite, also kein Ausgang.
            return SourceSendAnswer.Failed("nothing was sent");
        }

        if (ergebnis.Status is 429)
        {
            return SourceSendAnswer.Busy(null, "HTTP 429");
        }

        if (ergebnis.Status is 401 or 403)
        {
            return SourceSendAnswer.Failed("HTTP " + ergebnis.Status?.ToString(CultureInfo.InvariantCulture));
        }

        if (ergebnis.Status is null or 0 or >= 500)
        {
            return SourceSendAnswer.Failed("HTTP " + (ergebnis.Status?.ToString(CultureInfo.InvariantCulture) ?? "0"));
        }

        if (Refusal(ergebnis.Response) is { } absage)
        {
            return SourceSendAnswer.Rejected(absage);
        }

        if (ergebnis.Status is >= 200 and < 300)
        {
            return SourceSendAnswer.Accepted();
        }

        return SourceSendAnswer.Rejected(Text(ergebnis.Response, ergebnis.Status));
    }

    /// <summary>
    /// F-M685: die Sätze, mit denen die Seite eine Abgabe ABLEHNT („Film nicht hochladbar" und seine
    /// englischen Fassungen). Steht einer davon in der Antwort, ist es eine Absage, kein Netzfehler.
    /// </summary>
    private static readonly string[] Refusals =
    {
        "nicht hochladbar",
        "could not be uploaded",
        "not uploaded",
        "already exist",
        "duplicate",
        "refused",
        "denied",
    };

    /// <summary>Der Ablehnungssatz der Seite, wenn einer in der Antwort steht.</summary>
    /// <param name="response">Der Text der Antwort.</param>
    /// <returns>Der Satz der Seite, oder null.</returns>
    private static string? Refusal(string? response)
    {
        if (string.IsNullOrWhiteSpace(response))
        {
            return null;
        }

        foreach (string satz in Refusals)
        {
            if (response.Contains(satz, StringComparison.OrdinalIgnoreCase))
            {
                return response.Trim();
            }
        }

        return null;
    }

    /// <summary>Der Grund einer Absage: der Text der Seite, sonst der Status.</summary>
    /// <param name="response">Der Text der Antwort.</param>
    /// <param name="status">Der HTTP-Status.</param>
    /// <returns>Der Grund.</returns>
    private static string Text(string? response, int? status)
        => string.IsNullOrWhiteSpace(response)
            ? "HTTP " + status?.ToString(CultureInfo.InvariantCulture)
            : response.Trim();
}
