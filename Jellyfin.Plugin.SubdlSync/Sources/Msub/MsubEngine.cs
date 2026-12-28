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
/// F-M682: the movie address of the second source behind the boundary. Thin adapter on
/// <see cref="MovieSubtitlesClient"/>.
/// <para>
/// This source knows movies only: it searches by name (and compares title AND year strictly) and it
/// knows no season containers. Since F-M1114 it also reports: the entry page carries a "Report bad"
/// form at <c>report_bad.php</c>, so <see cref="SourceCapabilities.CanReport"/> is true and
/// <see cref="ReportAsync"/> sends through it.
/// <para>
/// ONE FETCH PER LANGUAGE, because the route of this source carries the language in the address. A
/// search with two languages therefore makes two fetches — measured 27.12.2026 (F-M1188).
/// </para>
/// </summary>
public sealed class MsubEngine : ISourceEngine
{
    /// <summary>The key of this source — the same value the inventory carries.</summary>
    public const string SourceKey = "moviesubtitles";

    /// <summary>
    /// F-M871 (operator instruction 01.12.2026: "How does mst react in general to not found, error, not
    /// available. Adjust the status accordingly"): what this source answered last, in one
    /// sentence for the status line. Three cases, three meanings: "films only" (the source was not
    /// asked at all — it does not carry series), an error of the site ("HTTP 500"), and otherwise nothing —
    /// "nothing found" is an answer and needs no note.
    /// </summary>
    public static string? LetzteAntwort => _letzteAntwort;

    private static volatile string? _letzteAntwort;

    /// <summary>The handle carries its origin: <c>m:</c> + movie number + <c>:</c> + entry id.</summary>
    private const string HandlePrefix = "m:";

    /// <summary>
    /// F-M712 (operator finding 22.11.2026: "We have already uploaded to mst"): the upload of this
    /// source is proven — the route has been in the code since F-M508 (stage 2b)
    /// (<see cref="Api.Endpoints.MovieSubtitlesUploadEndpoint"/>), and files have already been
    /// handed over there. The default is OFF: only whoever sets the switch uploads.
    /// </summary>
    public const string FieldUploadEnabled = SourceSwitches.UploadField;

    /// <summary>F-M691: the download switch in the own file of this source.</summary>
    public const string FieldDownloadEnabled = SourceSwitches.DownloadField;

    /// <summary>
    /// F-M1117: the report switch in the own file of this source. The site takes reports since
    /// F-M1114 (<c>POST report_bad.php</c>); every source that can report carries its own switch
    /// (F-M693), as tvsubtitles does — without the field the decision hung on the global legacy switch.
    /// </summary>
    public const string FieldReportEnabled = SourceSwitches.ReportField;

    /// <summary>F-M683: the key of the address in the own file of this source.</summary>
    public const string FieldBaseUrl = "baseUrl";

    /// <summary>F-M683: the key of the access in the own file of this source.</summary>
    public const string FieldAccess = "access";

    /// <summary>
    /// F-M683: the fields THIS source declares — in this order. The address with the
    /// default the client of this build really uses (<see cref="MovieSubtitlesClient.BaseUrl"/>),
    /// and a secret field "access" that is EMPTY TODAY: the site requires none (measured 15.11.2026 —
    /// <c>/login.php</c>, <c>/panel.php</c> and <c>/upload.php</c> answer with 302 to <c>/</c>).
    /// </summary>
    public static IReadOnlyList<SourceField> Declared { get; } = new SourceField[]
    {
        // F-M712: upload and download as badges like the other sources — the upload is real (already
        // used) but stands at OFF until the operator switches it on.
        new(FieldUploadEnabled, "Upload", SourceFieldKind.Switch, Default: "false",
            Group: SourceField.Badges, Help: null),
        new(FieldDownloadEnabled, "Download", SourceFieldKind.Switch, Default: "true", Group: SourceField.Badges,
            Help: null),
        // F-M1117: the report switch — on by default, the site takes the report without a login.
        new(FieldReportEnabled, "Report", SourceFieldKind.Switch, Default: "true", Group: SourceField.Badges,
            Help: null),
        // F-M692: the address is no longer a field — it is fixed in the client of this build.
        // F-M695 (operator finding 22.11.2026: "Not sure what access means for mst."): the field
        // "Access" is gone as well. It was empty from the start and its help text itself said that the site
        // requires no access (measured 15.11.2026: /login.php, /panel.php and /upload.php answer
        // with 302 to /). A field that asks nothing and achieves nothing is a question without an answer.
    };

    private readonly MovieSubtitlesClient _client;
    private readonly SourceEngineContext _context;

    /// <summary>
    /// F-M686: the search and fetch route of this source — IT holds it now, no longer the run. The instance
    /// lives as long as the engine, so that its page memo (15 minutes, F-M507) applies to the whole run
    /// and a page is fetched ONCE per movie, even when six languages are missing.
    /// </summary>
    private readonly Api.Endpoints.MovieSubtitlesDownloadEndpoint _weg;

    /// <summary>
    /// Initializes a new instance of the <see cref="MsubEngine"/> class.
    /// </summary>
    /// <param name="client">The run's movie client, or null — then the engine builds it via the
    /// supplied HttpClient.</param>
    /// <param name="context">What the plugin supplies (HttpClient, logger, timer).</param>
    /// <param name="settings">F-M683: the settings from the own file of this source.</param>
    public MsubEngine(MovieSubtitlesClient? client, SourceEngineContext context, SourceSettings? settings = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _client = client ?? new MovieSubtitlesClient(context.Http, context.Logger);
        _weg = new Api.Endpoints.MovieSubtitlesDownloadEndpoint(_client, context.Logger);
        Settings = settings ?? SourceSettings.Empty(SourceKey, Declared);
        // F-M695: the site requires no access — there is nothing to read.
        HasAccess = false;

        // F-M692: no address comparison any more — the address is not a field. `Settings.Url` would
        // otherwise read the default of an undeclared field ("") and report an empty address on every call.

        Capabilities = Seat with
        {
            // F-M769: the self-report of this source — the run reads the status of its route
            // without knowing the movie client.
            Diagnostics = new MsubDiagnostics(_client),
        };
    }

    /// <summary>F-M769: the self-report of the movie address — it reads only the status of its route.</summary>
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
    /// F-M768: what moviesubtitles.org IS. The SEAT is <c>tvst</c> — shared with the series address,
    /// and the media kind decides which of the two occupies it.
    /// F-M769: <see cref="SourceCapabilities.NeedsFilmRecord"/> is its peculiarity: it searches by title
    /// and year of a TMDb movie and needs the number under which the site carries the movie beforehand.
    /// </summary>
    public static SourceCapabilities Seat { get; } = new SourceCapabilities
    {
        Key = SourceKey,
        DisplayName = "moviesubtitles.org",
        TabName = "mst",   // F-M746: label of the tab
        Family = "tvst",   // F-M768: one seat, two addresses

        // F-M712: upload is a capability of THIS source. The operator demanded it
        // ("We have already uploaded to mst"); the block is not the capability but the
        // switch in the own file — its default is OFF (F-M508: "Before we upload wrong languages,
        // we upload nothing.").
        CanUpload = true,
        // F-M696: moviesubtitles.org carries movies exclusively.
        ServesSeries = false,
        ServesMovies = true,
        CanReport = true,   // F-M1114: report_bad.php?sid=<entry> exists and answers
        CanHearingImpaired = false,
        CanOfferSeasonPacks = false,
        CanSeasonPacks = false,
        CanCreateTitle = true,
        NeedsFilmRecord = true,   // F-M769: title/year from TMDb + movie number from the inventory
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

    /// <summary>Gets F-M683: the settings this engine read from its file (defaults where nothing is set).</summary>
    public SourceSettings Settings { get; }

    /// <summary>Gets F-M683: the address from the own file.</summary>
    public string BaseUrl { get; }

    /// <summary>Gets F-M683: is an access stored? (The site requires none today — the value is only carried.)</summary>
    public bool HasAccess { get; }

    /// <inheritdoc />
    public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!Settings.IsConfigured)
        {
            // F-M683: the own file does not apply — this source is not configured.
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

        // F-M686: ONE task, one fetch per wanted language via the route of this source. The number
        // of the movie, if the inventory already knows it (<see cref="SourceSearchRequest.MediaNumber"/>),
        // leads — then nothing is searched; otherwise the route resolves it via title and year.
        var kandidaten = new List<SourceCandidate>();
        foreach (string sprache in request.Languages.Count > 0 ? request.Languages : new[] { string.Empty })
        {
            string? code = MovieSubtitlesClient.SiteLanguage(sprache);
            if (code is null)
            {
                // If the site does not carry the language, it has nothing to offer — a result, not an error.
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
                // F-M871: an error of the site is an answer — the line names it, and in the run it costs
                // one strike, not the whole run.
                _letzteAntwort = Kurz(ex.Message);
                return SourceSearchAnswer.Because(SourceFaultInfo.Transient(ex.Message));
            }

            foreach (Api.Endpoints.SubtitleHit h in treffer)
            {
                kandidaten.Add(new SourceCandidate(
                    h.Id,
                    // F-M908: the bridge of the site belongs on this call — without it the code
                    // "br" (Brazilian) became "BRE", i.e. Breton, via the official table.
                    // Use the same boundary as tvst/os/subsource.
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

        _letzteAntwort = null;   // F-M871: "nothing found" is an answer, not a state

        if (kandidaten.Count == 0 && request.MediaNumber is null)
        {
            // Without a number and without a hit: the source does not know the movie. The reason is a statement
            // about the source, not about the request.
            return SourceSearchAnswer.Because(SourceFaultInfo.NotFound(
                "no film record for '" + request.Name + "' at moviesubtitles.org"));
        }

        return new SourceSearchAnswer(kandidaten);
    }

    /// <summary>
    /// F-M871: bring a message of the site down to line length — the status line is no error report.
    /// </summary>
    /// <param name="text">What the source or the client said.</param>
    /// <returns>The first sentence, at most 48 characters.</returns>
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

        // F-M686: the handle is the id the search emitted (the entry number of the
        // site). The old spelling <c>m:film:entry</c> is still read — it names the same
        // number, and a handle from before must not suddenly become unreadable.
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
            // F-M980: ask the store first — a hit costs no fetch. The key names the
            // entry number of the movie page, i.e. exactly this one file.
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

            // F-M686: the same fetch route as before — the movie page needs the entry number, not the
            // movie number.
            Api.Endpoints.SubtitlePayload? payload = await _weg.FetchAsync(
                new Api.Endpoints.SubtitleHit(
                    Configuration.SubtitleProvider.MovieSubtitles,
                    kennung,

                    // F-M686: the language of the request travels along — for a cut file the
                    // source then chooses its part (F-M507).
                    request.Language,
                    string.Empty,
                    string.Empty,
                    false),
                ct).ConfigureAwait(false);

            if (payload is null || payload.Content.Length == 0)
            {
                return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("the download delivered nothing"));
            }

            // F-M980: the body goes into the store (a single SRT is packed for that).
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
            // F-M687: the movie number the run has already resolved (F-M508) leads — the sending
            // does not search a second time and creates nothing here. Only without a number (direct call)
            // is the search done via title and year, exactly as in the endpoint before.
            int film = int.TryParse(
                request.Target.MediaId,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int vorhandene)
                && vorhandene > 0
                ? vorhandene
                : 0;

            // F-M734: if "create the title" is in the request, that is the title question of the site — search,
            // avoid a duplicate entry, create, look up. The run writes the id into the inventory;
            // here it is only used and reported back.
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

            // F-M1112: the movie number is checked BEFORE sending, namely on the form itself
            // (add.php?tvid=…, not ?let=). If it cannot be filled in, the title gets ONE second
            // chance via the site search: with an entry the number is only checked, without an entry it is
            // searched for and — if the request allows it — created (F-M734). Then it is checked again.
            // A dry run does not ask, it sends nothing anyway.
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

                // The search found another, fillable number — that one leads now.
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

                // F-M511: the site knows its nine rip values and nothing else — the mapping from
                // our quality name to its selection field is its own table (F-M506) and therefore sits
                // HERE, not in the run.
                rip: MovieSubtitlesClient.RipFromQuality(request.Quality),
                author: null,
                tmdbId: tmdb,
                imdbId: request.Target.ImdbId,

                // The comment is the TEXT OF THE PLUGIN — the client builds the id line.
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
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.RemoteId))
        {
            return SourceReportAnswer.Failed("no remote id");
        }

        try
        {
            ScribeReportResult ergebnis = await _client
                .ReportBadAsync(request.RemoteId, request.Text, ct)
                .ConfigureAwait(false);

            // F-M1114: the reason comes from the attempt itself — accepted, busy, failed.
            return ergebnis.Outcome switch
            {
                ScribeReportOutcome.Accepted => SourceReportAnswer.Accepted(),
                ScribeReportOutcome.Busy => SourceReportAnswer.Busy(null, ergebnis.Detail ?? "HTTP 429"),
                _ => SourceReportAnswer.Failed(ergebnis.Detail ?? "the page did not confirm the report"),
            };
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
    /// F-M685: the verdict of the site into the ONE outcome of the boundary. Based on the real behaviour of the site:
    /// "movie cannot be uploaded" means rejected (in the wording of the site), a 429 means busy, a
    /// login error or server error means failed.
    /// </summary>
    /// <param name="ergebnis">The answer of the site.</param>
    /// <returns>The answer of the boundary.</returns>
    private static SourceSendAnswer Verdict(MovieSubtitlesUploadResult ergebnis)
        => Translate(ergebnis);

    /// <summary>
    /// F-M685: the translation itself — as a pure function, so that it can be checked without a network.
    /// </summary>
    /// <param name="ergebnis">The answer of the site.</param>
    /// <returns>The answer of the boundary.</returns>
    public static SourceSendAnswer Translate(MovieSubtitlesUploadResult ergebnis)
    {
        ArgumentNullException.ThrowIfNull(ergebnis);

        if (!ergebnis.Sent)
        {
            // Nothing went out: no answer of the site, so no outcome.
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
    /// F-M685: the sentences with which the site REJECTS a submission ("movie cannot be uploaded" and its
    /// English versions). If one of them is in the answer, it is a refusal, not a network error.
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

    /// <summary>The refusal sentence of the site, when one is in the answer.</summary>
    /// <param name="response">The text of the answer.</param>
    /// <returns>The sentence of the site, or null.</returns>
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

    /// <summary>The reason of a refusal: the text of the site, otherwise the status.</summary>
    /// <param name="response">The text of the answer.</param>
    /// <param name="status">The HTTP status.</param>
    /// <returns>The reason.</returns>
    private static string Text(string? response, int? status)
        => string.IsNullOrWhiteSpace(response)
            ? "HTTP " + status?.ToString(CultureInfo.InvariantCulture)
            : response.Trim();
}
