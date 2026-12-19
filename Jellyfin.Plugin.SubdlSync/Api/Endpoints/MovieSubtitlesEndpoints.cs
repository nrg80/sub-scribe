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
using Jellyfin.Plugin.SubScribe.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Api.Endpoints;

/// <summary>
/// F-M507 (stage 2a, user order 15.11.2026: "Only the series should go to tv show and movies to
/// moviesubtitles."): the DOWNLOAD endpoint of moviesubtitles.org — the third source, and the
/// one that serves films only.
/// <para>
/// The division of labour is the house's: the RESOLUTION ("which number does this film have on the site")
/// belongs in the store and stands in <see cref="MsubMovieResolver"/> — it writes
/// <c>FileEntity.MsubMovieId</c> and reads it the next time. This endpoint is the TRANSPORT:
/// it takes the number from <see cref="SubtitleQuery.MovieId"/> (or resolves itself when a caller without
/// a store asks), fetches the SINGLE film page and returns the entries of the wanted language.
/// </para>
/// <para>
/// NO SEASON, NO EPISODE: a film has neither. If the request still carries a season
/// or an episode, it is a series — then this source has no business there and answers empty
/// instead of treating the episode as a film.
/// </para>
/// <para>
/// NO WRITING ACCESS: what is read is <c>search.php</c>, <c>movie-&lt;id&gt;.html</c>,
/// <c>subtitle-&lt;id&gt;.html</c> and <c>files/…</c>. The upload form <c>add.php</c> is not
/// entered — not even read-only with a filter.
/// </para>
/// </summary>
public sealed class MovieSubtitlesDownloadEndpoint : IDownloadEndpoint
{
    /// <summary>
    /// How long a fetched film page is valid. A film run asks the page once per missing language; the
    /// page itself does not change within minutes, and the source is a foreign, sideline-operated
    /// site — it is not asked six times for the same answer.
    /// </summary>
    private static readonly TimeSpan PageLifetime = TimeSpan.FromMinutes(15);

    /// <summary>Ceiling of the page cache — a long run must not grow it without bound.</summary>
    private const int MaxCachedPages = 64;

    private readonly MovieSubtitlesClient _client;
    private readonly ILogger? _logger;
    private readonly Dictionary<int, (MovieSubtitlesMoviePage Page, DateTime FetchedAt)> _pages = new();
    private readonly object _pagesLock = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="MovieSubtitlesDownloadEndpoint"/> class.
    /// </summary>
    /// <param name="client">The moviesubtitles.org client.</param>
    /// <param name="logger">Optional logger — it names the reason when a film is not resolved.</param>
    public MovieSubtitlesDownloadEndpoint(MovieSubtitlesClient client, ILogger? logger = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _logger = logger;
    }

    /// <inheritdoc />
    public SubtitleProvider Provider => SubtitleProvider.MovieSubtitles;

    /// <inheritdoc />
    /// <remarks>
    /// F-M507/F-M508: the download of this source IS wired, and since stage 2b its upload
    /// endpoint exists as well (<see cref="MovieSubtitlesUploadEndpoint"/>, blocked by default) —
    /// <see cref="SubtitleEndpointCatalog.HasUploadPath"/> says both.
    /// </remarks>
    public bool Wired => true;

    /// <summary>
    /// F-M507: the site's language code for a language code, or null. Only passed through to
    /// <see cref="MovieSubtitlesClient.SiteLanguage"/> — the table of this site stands there and nowhere
    /// else (F-M502 rule: no shared language mapping between the sources).
    /// </summary>
    /// <param name="language">The language code, in any spelling.</param>
    /// <returns>The code of the site, or null when it does not carry the language.</returns>
    public static string? SiteLanguage(string? language) => MovieSubtitlesClient.SiteLanguage(language);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SubtitleHit>> SearchAsync(
        SubtitleQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        // A film has no season and no episode. If one stands there, it is a series — then this
        // source is not responsible (and says it through an empty answer, not through a throw).
        if (query.Season > 0 || query.Episode > 0)
        {
            return Array.Empty<SubtitleHit>();
        }

        // If the site does not carry the language (HI, ZH, NL, SV …), it has nothing to offer. That is a
        // result, not an error: the language is not broken, this source does not have it.
        var code = MovieSubtitlesClient.SiteLanguage(query.Language);
        if (code is null)
        {
            Log("[moviesubtitles] no language '{Lang}' on this source — nothing asked", query.Language);
            return Array.Empty<SubtitleHit>();
        }

        int? movieId = int.TryParse(query.MovieId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var known)
            && known > 0
            ? known
            : await ResolveAsync(query, cancellationToken).ConfigureAwait(false);
        if (movieId is null)
        {
            return Array.Empty<SubtitleHit>();
        }

        var page = await PageAsync(movieId.Value, cancellationToken).ConfigureAwait(false);
        if (page is null)
        {
            return Array.Empty<SubtitleHit>();
        }

        // The language of an entry comes from ITS flag (F-M506), not from the section heading
        // — an entry without a flag does not appear in the list at all.
        return page.Entries
            .Where(e => string.Equals(e.Language, code, StringComparison.Ordinal))
            .Select(e => new SubtitleHit(
                SubtitleProvider.MovieSubtitles,
                e.SubtitleId,
                e.Language,
                e.Rip,

                // The release name is the basis of the text comparison (score). If the entry names none,
                // the name carries the rip and the source — an empty name would make every comparison against
                // every other entry look the same.
                e.Release.Length > 0 ? e.Release : "moviesubtitles " + e.Rip,
                FullSeason: false))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<SubtitlePayload?> FetchAsync(
        SubtitleHit hit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hit);

        if (!int.TryParse(hit.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var subtitleId)
            || subtitleId <= 0)
        {
            return null;
        }

        var download = await _client
            .DownloadAsync(subtitleId, hit.Language, cancellationToken)
            .ConfigureAwait(false);

        if (download.Data.Length == 0)
        {
            return null;
        }

        if (download.IsMultiPart)
        {
            // `parts: 3` is a SPLIT film, not a season pack: the parts are not interchangeable.
            // The client takes the part with the language code (otherwise the first) and marks that —
            // here it only states that it happened.
            Log(
                "[moviesubtitles] entry {Id} is a cut film ({N} parts) — took {Member}",
                subtitleId,
                download.Members.Count,
                download.Name);
        }

        return new SubtitlePayload(download.Name, download.Data, hit.Language);
    }

    /// <summary>
    /// F-M507: the film number, when the caller did not bring it — via title and year
    /// (<see cref="MovieSubtitlesClient.FindMovieAsync"/>), that is via the spellings that the site
    /// understands. Without a title or without a year there is no hit here and no guess.
    /// </summary>
    /// <param name="query">The request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number, or null.</returns>
    private async Task<int?> ResolveAsync(SubtitleQuery query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query.ShowName) || query.Year <= 0)
        {
            // Without a year the site's name comparison is not narrow enough: `filter=dune` answers five
            // films. The caller (the resolver) logs that; nothing is guessed here.
            Log("[moviesubtitles] no title or no year for '{Title}' — nothing resolved", query.ShowName ?? "?");
            return null;
        }

        return await _client.FindMovieAsync(query.ShowName, query.Year, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// F-M507: the film page — from the cache while it is fresh, otherwise fetched fresh.
    /// </summary>
    /// <param name="movieId">The film number.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The page, or null when it was not readable.</returns>
    private async Task<MovieSubtitlesMoviePage?> PageAsync(int movieId, CancellationToken ct)
    {
        lock (_pagesLock)
        {
            if (_pages.TryGetValue(movieId, out var cached)
                && DateTime.UtcNow - cached.FetchedAt < PageLifetime)
            {
                return cached.Page;
            }
        }

        MovieSubtitlesMoviePage page;
        try
        {
            page = await _client.MovieAsync(movieId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A foreign site that does not answer is no error of the run: this source has nothing
            // for this medium, the others keep running.
            _logger?.LogWarning("[moviesubtitles] film page {Id} not readable: {Error}", movieId, ex.Message);
            return null;
        }

        lock (_pagesLock)
        {
            if (_pages.Count >= MaxCachedPages)
            {
                _pages.Clear();
            }

            _pages[movieId] = (page, DateTime.UtcNow);
        }

        return page;
    }

    private void Log(string template, params object?[] args)
    {
        if (_logger is null)
        {
            return;
        }

        _logger.LogInformation(template, args);
    }
}

/// <summary>
/// F-M508 (stage 2b, user order 15.11.2026: "Only the series should go to tv show and movies to
/// moviesubtitels. As upload and download"): the UPLOAD endpoint of moviesubtitles.org — the
/// film address of the tvst family.
/// <para>
/// ONE FILM, NO SEASON: the ticket carries title, year and (when the store knows it) the film number;
/// season and episode are not statements here but a contradiction — if one stands there, the medium
/// is a series, and this address then has nothing to send.
/// </para>
/// <para>
/// THE PAYLOAD comes from <see cref="MovieSubtitlesClient.BuildUpload"/>: <c>tvid lang rip release</c>,
/// then <c>author</c> ONLY when set (a missing part does not overwrite a prefill of the site),
/// then <c>UFile</c> (and <c>UFile2</c>/<c>UFile3</c> when there are several parts), finally
/// <c>comments</c> and <c>go</c>. <c>release</c> is the RELEASE GROUP from the release name, never the
/// file name (F-M505) — the field order and the refusals stand in the client, not here.
/// </para>
/// <para>
/// F-M511: <c>rip</c> is pulled on the way into the form via <see cref="MovieSubtitlesClient.RipFromQuality"/>
/// and NEVER passed through raw — the ticket carries the quality of the release name ("web",
/// "1080p BluRay x264"), the form only its nine values. The mapping sits here because this
/// endpoint is the one seam of every film upload and the payload is built before the dry-run branch:
/// what the dry run shows is the body that goes out for real.
/// </para>
/// <para>
/// WHAT THE SITE SAYS ON ACCEPTANCE IS NOT PROVEN. The endpoint therefore invents neither an id nor
/// a moderation: it passes the text of the answer through, reports success only on HTTP 2xx and returns
/// <see cref="EndpointAnswer.Id"/> as <c>null</c>. The identifier is assigned by the chain
/// (<c>own:moviesubtitles:&lt;time&gt;:&lt;hex&gt;</c>, F-M488) — "uploaded, id unknown" is a
/// provable statement, "id 12345" would be an assertion.
/// </para>
/// <para>
/// F-M513: THIS ENDPOINT CREATES NOTHING — it is transport. If the film number is missing, it looks it up
/// (title and year) and refuses when it does not find it. Creating a missing film stands
/// in the upload path of the chain, in <see cref="MsubMovieResolver.ResolveOrCreateForMediaAsync"/>: there
/// stand the store, the one search round (resolution <b>and</b> duplicate-entry protection) and the column
/// <c>MsubMovieId</c>. A second creation place here would be a second way to a number that nobody
/// has checked.
/// </para>
/// <para>
/// LOCKED: this endpoint is reached via the switch of the source, and that is off by default.
/// In this stage it is checked exclusively against fixtures — the payload is built, nothing
/// is sent (the dry run is the default value of <c>dryRun</c>).
/// </para>
/// </summary>
public sealed class MovieSubtitlesUploadEndpoint : IUploadEndpoint
{
    private readonly MovieSubtitlesClient _client;
    private readonly bool _dryRun;
    private readonly ILogger? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MovieSubtitlesUploadEndpoint"/> class.
    /// </summary>
    /// <param name="client">The moviesubtitles.org client.</param>
    /// <param name="dryRun">True (default) builds the body and sends nothing. The switch of the plugin is
    /// passed in and not read here, so that the endpoint stays testable.</param>
    /// <param name="logger">Optional logger — it names the reason when nothing was sent.</param>
    public MovieSubtitlesUploadEndpoint(MovieSubtitlesClient client, bool dryRun = true, ILogger? logger = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _dryRun = dryRun;
        _logger = logger;
    }

    /// <inheritdoc />
    public SubtitleProvider Provider => SubtitleProvider.MovieSubtitles;

    /// <inheritdoc />
    public bool Wired => true;

    /// <inheritdoc />
    public async Task<EndpointAnswer> SendAsync(
        UploadTicket ticket, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ticket);

        // A film has neither season nor episode. If one of them stands in the ticket, the medium is a series —
        // then the film address of the family is not responsible, and it says so instead of submitting the episode as a film
        // under a wrong number.
        if (ticket.Season > 0 || ticket.Episode > 0)
        {
            return Refuse("a film has no season and no episode — this is a series, not this source's medium");
        }

        if (ticket.SeasonPack)
        {
            return Refuse("this source has no season packs — a film is one file");
        }

        var language = MovieSubtitlesDownloadEndpoint.SiteLanguage(ticket.Language);
        if (language is null)
        {
            return Refuse("moviesubtitles.org has no language '" + ticket.Language + "'");
        }

        // F-M508: the number from the store leads. If it stands in the ticket, the site's search is neither
        // asked nor evaluated — the resolution (<see cref="MsubMovieResolver"/>) has already checked
        // and written it. Only without a number (direct call, older row) is the search over title and
        // year used, and only when BOTH are there: without a year the site's search answers five films.
        int? movieId = ticket.MsubMovieId is > 0 ? ticket.MsubMovieId : null;
        if (movieId is null)
        {
            var title = (ticket.ShowName ?? string.Empty).Trim();
            if (title.Length == 0 || ticket.MovieYear <= 0)
            {
                return Refuse("a film title AND its year are needed — this source has no id index");
            }

            movieId = await _client.FindMovieAsync(title, ticket.MovieYear, cancellationToken)
                .ConfigureAwait(false);
            if (movieId is not > 0)
            {
                // F-M513: nothing is created here — that is the business of the resolver in the upload path
                // (MsubMovieResolver.ResolveOrCreateForMediaAsync), which brings the duplicate-entry check
                // along. The reason therefore only names what was checked here.
                return Refuse("film not resolvable on moviesubtitles.org by title and year: "
                    + title + " (" + ticket.MovieYear + ")");
            }
        }

        MovieSubtitlesUpload upload;
        try
        {
            var tmdb = long.TryParse(ticket.TmdbId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t)
                ? t
                : (long?)null;

            // ticket.Release here is the RELEASE NAME of the media file (not the group): BuildUpload
            // cuts the group out (F-M505). author stays null — the plugin keeps no
            // author name, and an empty part is better than a guessed one.
            //
            // F-M511: the QUALITY does NOT go into the form raw. ticket.Rip is the statement from the
            // release name ("web", "1080p BluRay x264", "x265"), the select field of the site knows nine
            // values and nothing else — BuildUpload rejects everything else. Measured 15.11.2026 on
            // jf-test: the chain passed "web" through, BuildUpload answered "rip must be empty or one
            // of: DVDRip, BluRay, BrRip, BDRip, HDRip, WEB, WEBRip, WEB-DL", and the endpoint made
            // Ok=false out of it. Only the empty statement got through — so EVERY film upload failed.
            //
            // The mapping stands HERE and not in the ticket at the call sites: the endpoint is the
            // one seam through which every film upload goes (chain as well as direct call), and the payload
            // is built ONCE BEFORE the dry-run branch — dry run and real run therefore show
            // the same body, so they cannot drift apart. The series path does the same with
            // TvSubtitlesClient.RipFromQuality; the TABLES stay separate (F-M506): there
            // "WEB-DL" becomes "WEB", here it stays "WEB-DL".
            upload = MovieSubtitlesClient.BuildUpload(
                movieId.Value,
                language,
                ticket.Release,
                ticket.FileName,
                ticket.Data,
                MovieSubtitlesClient.RipFromQuality(ticket.Rip),
                author: null,
                tmdb,
                ticket.ImdbId,
                commentExtra: null,
                movieTitle: ticket.ShowName,
                year: ticket.MovieYear);
        }
        catch (ArgumentException ex)
        {
            return new EndpointAnswer(Provider, false, ex.Message, ticket.Data.Length, null, _dryRun);
        }

        var result = await _client.UploadAsync(upload, _dryRun, cancellationToken).ConfigureAwait(false);
        var ok = !_dryRun && result.Status is >= 200 and < 300;

        if (_dryRun)
        {
            return new EndpointAnswer(Provider, true, null, result.BodyBytes, null, DryRun: true);
        }

        if (!ok)
        {
            // No interpretation of the answer: the status is the only fact that the site reliably
            // delivers, and its text goes along unchanged. A refusal that we invent would be as
            // wrong as an acceptance that we invent.
            return new EndpointAnswer(
                Provider, false, "HTTP " + result.Status, result.BodyBytes, result.Response, false,
                Id: null, Status: result.Status);
        }

        // ACCEPTED, ID UNKNOWN: 2xx means the site accepted the body. Whether it later
        // moderates or rejects it, it does not say here — and what it says on acceptance is not proven.
        // No id, no moderation, only its text.
        _logger?.LogInformation(
            "[moviesubtitles] upload answered HTTP {Status} — accepted, id unknown; the answer text is passed through unchanged",
            result.Status);
        return new EndpointAnswer(Provider, true, null, result.BodyBytes, result.Response, false);
    }

    private EndpointAnswer Refuse(string reason) =>
        new(Provider, false, reason, 0, null, _dryRun);
}
