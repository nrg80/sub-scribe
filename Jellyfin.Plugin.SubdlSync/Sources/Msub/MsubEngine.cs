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
/// ST-26: the movie address of the second source behind the boundary. Thin adapter on
/// <see cref="MovieSubtitlesClient"/>.
/// <para>
/// This source knows movies only: it searches by name (and compares title AND year strictly) and it
/// knows no season containers. Since SR-32 it also reports: the entry page carries a "Report bad"
/// form at <c>report_bad.php</c>, so <see cref="SourceCapabilities.CanReport"/> is true and
/// <see cref="ReportAsync"/> sends through it.
/// <para>
/// ONE FETCH PER LANGUAGE, because the route of this source carries the language in the address. A
/// search with two languages therefore makes two fetches — measured 27.12.2026 (UP-50).
/// </para>
/// </summary>
public sealed class MsubEngine : ISourceEngine
{
    /// <summary>The key of this source — the same value the inventory carries.</summary>
    public const string SourceKey = "moviesubtitles";

    /// <summary>
    /// SR-23 (operator instruction 01.12.2026: "How does mst react in general to not found, error, not
    /// available. Adjust the status accordingly"): what this source answered last, in one
    /// sentence for the status line. Three cases, three meanings: "films only" (the source was not
    /// asked at all — it does not carry series), an error of the site ("HTTP 500"), and otherwise nothing —
    /// "nothing found" is an answer and needs no note.
    /// </summary>
    public static string? LastAnswer => _lastAnswer;

    private static volatile string? _lastAnswer;

    /// <summary>The handle carries its origin: <c>m:</c> + movie number + <c>:</c> + entry id.</summary>
    private const string HandlePrefix = "m:";

    /// <summary>
    /// ST-29 (operator finding 22.11.2026: "We have already uploaded to mst"): the upload of this
    /// source is proven — the route has been in the code since TM-14 (stage 2b)
    /// (<see cref="Api.Endpoints.MovieSubtitlesUploadEndpoint"/>), and files have already been
    /// handed over there. The default is OFF: only whoever sets the switch uploads.
    /// </summary>
    public const string FieldUploadEnabled = SourceSwitches.UploadField;

    /// <summary>ST-28: the download switch in the own file of this source.</summary>
    public const string FieldDownloadEnabled = SourceSwitches.DownloadField;

    /// <summary>
    /// SR-32: the report switch in the own file of this source. The site takes reports since
    /// SR-32 (<c>POST report_bad.php</c>); every source that can report carries its own switch
    /// (ST-29), as tvsubtitles does — without the field the decision hung on the global legacy switch.
    /// </summary>
    public const string FieldReportEnabled = SourceSwitches.ReportField;

    /// <summary>ST-27: the key of the address in the own file of this source.</summary>
    public const string FieldBaseUrl = "baseUrl";

    /// <summary>ST-27: the key of the access in the own file of this source.</summary>
    public const string FieldAccess = "access";

    /// <summary>
    /// ST-27: the fields THIS source declares — in this order. The address with the
    /// default the client of this build really uses (<see cref="MovieSubtitlesClient.BaseUrl"/>),
    /// and a secret field "access" that is EMPTY TODAY: the site requires none (measured 15.11.2026 —
    /// <c>/login.php</c>, <c>/panel.php</c> and <c>/upload.php</c> answer with 302 to <c>/</c>).
    /// </summary>
    public static IReadOnlyList<SourceField> Declared { get; } = new SourceField[]
    {
        // ST-29: upload and download as badges like the other sources — the upload is real (already
        // used) but stands at OFF until the operator switches it on.
        new(FieldUploadEnabled, "Upload", SourceFieldKind.Switch, Default: "false",
            Group: SourceField.Badges, Help: null),
        new(FieldDownloadEnabled, "Download", SourceFieldKind.Switch, Default: "true", Group: SourceField.Badges,
            Help: null),
        // SR-32: the report switch — on by default, the site takes the report without a login.
        new(FieldReportEnabled, "Report", SourceFieldKind.Switch, Default: "true", Group: SourceField.Badges,
            Help: null),
        // ST-30: the address is no longer a field — it is fixed in the client of this build.
        // ST-30 (operator finding 22.11.2026: "Not sure what access means for mst."): the field
        // "Access" is gone as well. It was empty from the start and its help text itself said that the site
        // requires no access (measured 15.11.2026: /login.php, /panel.php and /upload.php answer
        // with 302 to /). A field that asks nothing and achieves nothing is a question without an answer.
    };

    private readonly MovieSubtitlesClient _client;
    private readonly SourceEngineContext _context;

    /// <summary>
    /// ST-26: the search and fetch route of this source — IT holds it now, no longer the run. The instance
    /// lives as long as the engine, so that its page memo (15 minutes, TM-14) applies to the whole run
    /// and a page is fetched ONCE per movie, even when six languages are missing.
    /// </summary>
    private readonly Api.Endpoints.MovieSubtitlesDownloadEndpoint _weg;

    /// <summary>
    /// Initializes a new instance of the <see cref="MsubEngine"/> class.
    /// </summary>
    /// <param name="client">The run's movie client, or null — then the engine builds it via the
    /// supplied HttpClient.</param>
    /// <param name="context">What the plugin supplies (HttpClient, logger, timer).</param>
    /// <param name="settings">ST-27: the settings from the own file of this source.</param>
    public MsubEngine(MovieSubtitlesClient? client, SourceEngineContext context, SourceSettings? settings = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _client = client ?? new MovieSubtitlesClient(context.Http, context.Logger);
        _weg = new Api.Endpoints.MovieSubtitlesDownloadEndpoint(_client, context.Logger);
        Settings = settings ?? SourceSettings.Empty(SourceKey, Declared);
        // ST-30: the site requires no access — there is nothing to read.
        HasAccess = false;

        // ST-30: no address comparison any more — the address is not a field. `Settings.Url` would
        // otherwise read the default of an undeclared field ("") and report an empty address on every call.

        Capabilities = Seat with
        {
            // CF-23: the self-report of this source — the run reads the status of its route
            // without knowing the movie client.
            Diagnostics = new MsubDiagnostics(_client),
        };
    }

    /// <summary>CF-23: the self-report of the movie address — it reads only the status of its route.</summary>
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
    /// SR-05: what moviesubtitles.org IS. The SEAT is <c>tvst</c> — shared with the series address,
    /// and the media kind decides which of the two occupies it.
    /// CF-23: <see cref="SourceCapabilities.NeedsFilmRecord"/> is its peculiarity: it searches by title
    /// and year of a TMDb movie and needs the number under which the site carries the movie beforehand.
    /// </summary>
    public static SourceCapabilities Seat { get; } = new SourceCapabilities
    {
        Key = SourceKey,
        DisplayName = "moviesubtitles.org",
        TabName = "mst",   // CF-14: label of the tab
        Family = "tvst",   // SR-05: one seat, two addresses

        // ST-29: upload is a capability of THIS source. The operator demanded it
        // ("We have already uploaded to mst"); the block is not the capability but the
        // switch in the own file — its default is OFF (TM-14: "Before we upload wrong languages,
        // we upload nothing.").
        CanUpload = true,
        // ST-29: moviesubtitles.org carries movies exclusively.
        ServesSeries = false,
        ServesMovies = true,
        CanReport = true,   // SR-32: report_bad.php?sid=<entry> exists and answers
        CanHearingImpaired = false,
        CanOfferSeasonPacks = false,
        CanSeasonPacks = false,
        CanCreateTitle = true,
        NeedsFilmRecord = true,   // CF-23: title/year from TMDb + movie number from the inventory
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

    /// <summary>Gets ST-27: the settings this engine read from its file (defaults where nothing is set).</summary>
    public SourceSettings Settings { get; }

    /// <summary>Gets ST-27: the address from the own file.</summary>
    public string BaseUrl { get; }

    /// <summary>Gets ST-27: is an access stored? (The site requires none today — the value is only carried.)</summary>
    public bool HasAccess { get; }

    /// <inheritdoc />
    public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!Settings.IsConfigured)
        {
            // ST-27: the own file does not apply — this source is not configured.
            _lastAnswer = "not configured";
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(Settings.Problem));
        }

        if (request.IsSeries)
        {
            _lastAnswer = "films only";
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "moviesubtitles.org holds films only"));
        }

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "moviesubtitles.org is searched by name — the request carries none"));
        }

        // ST-26: ONE task, one fetch per wanted language via the route of this source. The number
        // of the movie, if the inventory already knows it (<see cref="SourceSearchRequest.MediaNumber"/>),
        // leads — then nothing is searched; otherwise the route resolves it via title and year.
        var candidates = new List<SourceCandidate>();
        foreach (string language in request.Languages.Count > 0 ? request.Languages : new[] { string.Empty })
        {
            string? code = MovieSubtitlesClient.SiteLanguage(language);
            if (code is null)
            {
                // If the site does not carry the language, it has nothing to offer — a result, not an error.
                continue;
            }

            IReadOnlyList<Api.Endpoints.SubtitleHit> hit;
            try
            {
                hit = await _weg.SearchAsync(
                    new Api.Endpoints.SubtitleQuery(
                        request.Name,
                        null,
                        request.TmdbId,
                        Season: 0,
                        Episode: 0,
                        language,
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
                // SR-23: an error of the site is an answer — the line names it, and in the run it costs
                // one strike, not the whole run.
                _lastAnswer = Short(ex.Message);
                return SourceSearchAnswer.Because(SourceFaultInfo.Transient(ex.Message));
            }

            foreach (Api.Endpoints.SubtitleHit h in hit)
            {
                candidates.Add(new SourceCandidate(
                    h.Id,
                    // SR-15: the bridge of the site belongs on this call — without it the code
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

        _lastAnswer = null;   // SR-23: "nothing found" is an answer, not a state

        if (candidates.Count == 0 && request.MediaNumber is null)
        {
            // Without a number and without a hit: the source does not know the movie. The reason is a statement
            // about the source, not about the request.
            return SourceSearchAnswer.Because(SourceFaultInfo.NotFound(
                "no film record for '" + request.Name + "' at moviesubtitles.org"));
        }

        return new SourceSearchAnswer(candidates);
    }

    /// <summary>
    /// SR-23: bring a message of the site down to line length — the status line is no error report.
    /// </summary>
    /// <param name="text">What the source or the client said.</param>
    /// <returns>The first sentence, at most 48 characters.</returns>
    private static string Short(string? text)
    {
        string sentence = (text ?? string.Empty).Split('\n')[0].Trim();
        foreach (char ende in new[] { '.', ';' })
        {
            int stelle = sentence.IndexOf(ende, StringComparison.Ordinal);
            if (stelle > 0)
            {
                sentence = sentence[..stelle];
            }
        }

        return sentence.Length <= 48 ? sentence : sentence[..48].TrimEnd() + "…";
    }

    /// <inheritdoc />
    public async Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Handle))
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("no handle of this source"));
        }

        // ST-26: the handle is the id the search emitted (the entry number of the
        // site). The old spelling <c>m:film:entry</c> is still read — it names the same
        // number, and a handle from before must not suddenly become unreadable.
        string identifier = request.Handle;
        if (request.Handle.StartsWith(HandlePrefix, StringComparison.Ordinal))
        {
            string[] parts = request.Handle[HandlePrefix.Length..].Split(':');
            identifier = parts.Length == 2 ? parts[1] : string.Empty;
        }

        if (!int.TryParse(identifier, NumberStyles.Integer, CultureInfo.InvariantCulture, out int entry)
            || entry <= 0)
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("unreadable handle"));
        }

        try
        {
            // SR-34: ask the store first — a hit costs no fetch. The key names the
            // entry number of the movie page, i.e. exactly this one file.
            string cacheKey = "msub-" + identifier;
            if (_context.ArchiveCache is { } ablage
                && ablage.TryGetBody(cacheKey, out byte[]? fromStorage, out _)
                && fromStorage is { Length: > 0 })
            {
                _context.Trace?.Invoke(
                    $"[Sub Scribe-Cache] hit \"{cacheKey}\" — {fromStorage.Length} B, no request spent (SR-34)");
                return new SourceFetchAnswer(
                    fromStorage,
                    "msub-" + identifier + ".srt",
                    identifier,
                    SourceNeutral.ContentHash(fromStorage))
                {
                    Status = 200,
                    ServedFromCache = true,
                };
            }

            // ST-26: the same fetch route as before — the movie page needs the entry number, not the
            // movie number.
            Api.Endpoints.SubtitlePayload? payload = await _weg.FetchAsync(
                new Api.Endpoints.SubtitleHit(
                    Configuration.SubtitleProvider.MovieSubtitles,
                    identifier,

                    // ST-26: the language of the request travels along — for a cut file the
                    // source then chooses its part (TM-14).
                    request.Language,
                    string.Empty,
                    string.Empty,
                    false),
                ct).ConfigureAwait(false);

            if (payload is null || payload.Content.Length == 0)
            {
                return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("the download delivered nothing"));
            }

            // SR-34: the body goes into the store (a single SRT is packed for that).
            _context.ArchiveCache?.PutBody(cacheKey, payload.Content, payload.FileName, request.Language);

            return new SourceFetchAnswer(
                payload.Content,
                payload.FileName,
                identifier,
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

        string? language = MovieSubtitlesClient.SiteLanguage(request.Language);
        if (language is null)
        {
            return SourceSendAnswer.Rejected("language unknown to the page: " + request.Language);
        }

        if (request.Bytes.Length == 0)
        {
            return SourceSendAnswer.Rejected("no bytes to send");
        }

        try
        {
            // ST-26: the movie number the run has already resolved (TM-14) leads — the sending
            // does not search a second time and creates nothing here. Only without a number (direct call)
            // is the search done via title and year, exactly as in the endpoint before.
            int film = int.TryParse(
                request.Target.MediaId,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int presentItems)
                && presentItems > 0
                ? presentItems
                : 0;

            // SR-14: if "create the title" is in the request, that is the title question of the site — search,
            // avoid a duplicate entry, create, look up. The run writes the id into the inventory;
            // here it is only used and reported back.
            SourceTitleAnswer title = SourceTitleAnswer.NotAsked;
            if (request.EnsureTitle)
            {
                if (film > 0)
                {
                    title = new SourceTitleAnswer(
                        SourceTitleState.Ready, film.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    title = await new Api.Endpoints.MsubMovieLookup(_client, _context.Logger)
                        .FindOrCreateAsync(request.Target.Title, request.Target.Year, request.DryRun, ct)
                        .ConfigureAwait(false);

                    film = int.TryParse(title.TitleId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fresh)
                           && fresh > 0
                        ? fresh
                        : 0;

                    if (!title.Resolved)
                    {
                        return SourceSendAnswer
                            .Rejected(title.Reason ?? "no film entry for '" + request.Target.Title + "'")
                            with { Title = title };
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
                    with { Title = title };
            }

            // TM-17: the movie number is checked BEFORE sending, namely on the form itself
            // (add.php?tvid=…, not ?let=). If it cannot be filled in, the title gets ONE second
            // chance via the site search: with an entry the number is only checked, without an entry it is
            // searched for and — if the request allows it — created (SR-14). Then it is checked again.
            // A dry run does not ask, it sends nothing anyway.
            if (!request.DryRun && !await _client.FilmUsableForUploadAsync(film, ct).ConfigureAwait(false))
            {
                if (!request.EnsureTitle)
                {
                    return SourceSendAnswer
                        .Rejected("the film id is not usable for an upload (no form on add.php?tvid=…)")
                        with { Title = title };
                }

                title = await new Api.Endpoints.MsubMovieLookup(_client, _context.Logger)
                    .FindOrCreateAsync(request.Target.Title, request.Target.Year, dryRun: false, ct)
                    .ConfigureAwait(false);

                int second = int.TryParse(title.TitleId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int found)
                              && found > 0
                    ? found
                    : 0;

                if (second <= 0
                    || !await _client.FilmUsableForUploadAsync(second, ct).ConfigureAwait(false))
                {
                    return SourceSendAnswer
                        .Rejected(title.Reason ?? "no usable film entry for '" + request.Target.Title + "'")
                        with { Title = title };
                }

                // The search found another, fillable number — that one leads now.
                film = second;
            }

            long? tmdb = long.TryParse(request.Target.TmdbId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long number)
                ? number
                : null;

            MovieSubtitlesUpload payload = MovieSubtitlesClient.BuildUpload(
                film,
                language,
                request.ReleaseName,
                request.FileName,
                request.Bytes,

                // TM-16: the site knows its nine rip values and nothing else — the mapping from
                // our quality name to its selection field is its own table (TM-14) and therefore sits
                // HERE, not in the run.
                rip: MovieSubtitlesClient.RipFromQuality(request.Quality),
                author: null,
                tmdbId: tmdb,
                imdbId: request.Target.ImdbId,

                // The comment is the TEXT OF THE PLUGIN — the client builds the id line.
                commentExtra: request.Comment,
                movieTitle: request.Target.Title,
                year: request.Target.Year ?? 0);

            MovieSubtitlesUploadResult result = await _client
                .UploadAsync(payload, dryRun: false, ct)
                .ConfigureAwait(false);

            return Verdict(result) with { Title = title };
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
            ScribeReportResult result = await _client
                .ReportBadAsync(request.RemoteId, request.Text, ct)
                .ConfigureAwait(false);

            // SR-32: the reason comes from the attempt itself — accepted, busy, failed.
            return result.Outcome switch
            {
                ScribeReportOutcome.Accepted => SourceReportAnswer.Accepted(),
                ScribeReportOutcome.Busy => SourceReportAnswer.Busy(null, result.Detail ?? "HTTP 429"),
                _ => SourceReportAnswer.Failed(result.Detail ?? "the page did not confirm the report"),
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
    /// ST-35: the verdict of the site into the ONE outcome of the boundary. Based on the real behaviour of the site:
    /// "movie cannot be uploaded" means rejected (in the wording of the site), a 429 means busy, a
    /// login error or server error means failed.
    /// </summary>
    /// <param name="result">The answer of the site.</param>
    /// <returns>The answer of the boundary.</returns>
    private static SourceSendAnswer Verdict(MovieSubtitlesUploadResult result)
        => Translate(result);

    /// <summary>
    /// ST-35: the translation itself — as a pure function, so that it can be checked without a network.
    /// </summary>
    /// <param name="result">The answer of the site.</param>
    /// <returns>The answer of the boundary.</returns>
    public static SourceSendAnswer Translate(MovieSubtitlesUploadResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (!result.Sent)
        {
            // Nothing went out: no answer of the site, so no outcome.
            return SourceSendAnswer.Failed("nothing was sent");
        }

        if (result.Status is 429)
        {
            return SourceSendAnswer.Busy(null, "HTTP 429");
        }

        if (result.Status is 401 or 403)
        {
            return SourceSendAnswer.Failed("HTTP " + result.Status?.ToString(CultureInfo.InvariantCulture));
        }

        if (result.Status is null or 0 or >= 500)
        {
            return SourceSendAnswer.Failed("HTTP " + (result.Status?.ToString(CultureInfo.InvariantCulture) ?? "0"));
        }

        if (Refusal(result.Response) is { } absage)
        {
            return SourceSendAnswer.Rejected(absage);
        }

        if (result.Status is >= 200 and < 300)
        {
            return SourceSendAnswer.Accepted();
        }

        return SourceSendAnswer.Rejected(Text(result.Response, result.Status));
    }

    /// <summary>
    /// ST-35: the sentences with which the site REJECTS a submission ("movie cannot be uploaded" and its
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

        foreach (string sentence in Refusals)
        {
            if (response.Contains(sentence, StringComparison.OrdinalIgnoreCase))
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
