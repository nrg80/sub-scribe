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
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Sources;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Api.Endpoints;

/// <summary>
/// SR-14: the SITE side of this question — "does the movie exist, and may I create it?" — without our library.
/// <para>
/// Up to here exactly this logic sat in <see cref="MsubMovieResolver"/>, together with reading and
/// writing the stored number. That tied it to two worlds. Here stands only the site: ask,
/// avoid duplicates, create, look up — and what comes back is a neutral state plus identifier
/// (<see cref="SourceTitleAnswer"/>). Writing the number into the library stays the flow's business
/// (boundary rule a: the engine does not know our store).
/// </para>
/// <para>
/// The rules are those of TM-16/TM-16, unchanged: one search round answers resolution AND
/// duplicate protection; "the site carries the title with a different year" is a substantive no
/// (create nothing); "not readable" is no no (create nothing, decide nothing); and a 2xx without
/// a documented marker is no creation.
/// </para>
/// </summary>
public sealed class MsubMovieLookup
{
    private readonly MovieSubtitlesClient _client;
    private readonly ILogger? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MsubMovieLookup"/> class.
    /// </summary>
    /// <param name="client">The movie site's client.</param>
    /// <param name="logger">Optional logger.</param>
    public MsubMovieLookup(MovieSubtitlesClient client, ILogger? logger = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _logger = logger;
    }

    /// <summary>
    /// SR-14: searches for the movie and creates it when it is missing.
    /// </summary>
    /// <param name="title">The title from the TMDb record.</param>
    /// <param name="year">The year from the TMDb record.</param>
    /// <param name="dryRun">True: create nothing — then there is no verdict either.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What happened, together with the identifier when the site names one.</returns>
    public async Task<SourceTitleAnswer> FindOrCreateAsync(
        string? title, int? year, bool dryRun, CancellationToken ct)
    {
        string name = (title ?? string.Empty).Trim();
        if (name.Length < 2)
        {
            return new SourceTitleAnswer(SourceTitleState.NotAskable, Reason: "the record names no usable title");
        }

        // Without a year the site's name comparison is not tight enough (`filter=dune` answers five
        // movies), and a guessed hit would be a number that means a different movie (TM-14).
        // SR-46-Nachtrag 2: a year <= 0 (or null) is unknown — no creation is allowed either.
        if (year is not > 0)
        {
            return new SourceTitleAnswer(SourceTitleState.NotAskable, Reason: "the record names no year");
        }

        // SR-46 (Betreiber 23.12.2026: "Mst Upload-Pruefung einfuehren"): the download side has
        // already answered this question — a film it found stands in the shelf with its number
        // (14 days). Reading it saves the 5,3 s search (measured). Only a HIT is taken here: a miss
        // must still run through the duplicate protection below before anything is created.
        if (SiteNumberCache.TryGet("msub", name, year.Value, out int rememberedValue))
        {
            return new SourceTitleAnswer(SourceTitleState.Ready, Id(rememberedValue));
        }

        MovieSubtitlesAddCheck check;
        try
        {
            // ONE round: resolution and duplicate protection (TM-16).
            check = await _client.CheckForAddAsync(name, year.Value, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug("[moviesubtitles] title check for '{Title}' failed: {Msg}", name, ex.Message);
            return new SourceTitleAnswer(SourceTitleState.Unclear, Reason: ex.Message);
        }

        if (check.Status == MovieSubtitlesAddStatus.Take)
        {
            return new SourceTitleAnswer(SourceTitleState.Ready, Id(check.MovieId));
        }

        if (check.Status == MovieSubtitlesAddStatus.Refuse)
        {
            // SR-46: only the SAME year twice refuses. A namesake with another year falls through
            // to the creation below — the site keeps such pairs itself.
            return new SourceTitleAnswer(
                SourceTitleState.NotFound,
                $"the page carries the title with this year more than once ({check.Hits} hit(s))");
        }

        if (check.Status == MovieSubtitlesAddStatus.Unclear)
        {
            // No readable answer: "does not exist" is therefore NOT proven — so do not create.
            return new SourceTitleAnswer(SourceTitleState.Unclear, Reason: "the search answered nothing readable");
        }

        // ---- no hit, and the search was readable: create ------------------------------------------
        MovieSubtitlesAddMovie nutzlast;
        try
        {
            nutzlast = MovieSubtitlesClient.BuildAddMovie(name, year.Value);
        }
        catch (ArgumentException ex)
        {
            return new SourceTitleAnswer(SourceTitleState.NotAskable, Reason: ex.Message);
        }

        if (dryRun)
        {
            // UP-25: the dry run leaves no trace — and it decides nothing either.
            return new SourceTitleAnswer(
                SourceTitleState.NotAskable,
                Reason: $"dry run: the form body for '{name}' ({year.Value}) was built, nothing sent");
        }

        MovieSubtitlesAddMovieResult angelegt;
        try
        {
            angelegt = await _client.AddMovieAsync(nutzlast, dryRun: false, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug("[moviesubtitles] creating '{Title}' failed: {Msg}", name, ex.Message);
            return new SourceTitleAnswer(SourceTitleState.Unclear, Reason: ex.Message);
        }

        // TM-16: "already exists" and the follow-up search names the movie → take this number.
        if (angelegt.Outcome == MovieSubtitlesAddOutcome.Exists)
        {
            return new SourceTitleAnswer(
                SourceTitleState.Ready,
                Id(angelegt.MovieId),
                "the page said it exists already — the id comes from the follow-up search");
        }

        // TM-16 (measured live): "already exists", but the search names no id.
        if (angelegt.Outcome == MovieSubtitlesAddOutcome.ExistsUnknownId)
        {
            return new SourceTitleAnswer(SourceTitleState.ExistsWithoutId, Reason: angelegt.Response ?? angelegt.Reason);
        }

        if (angelegt.Outcome == MovieSubtitlesAddOutcome.Created)
        {
            return new SourceTitleAnswer(SourceTitleState.Created, Id(angelegt.MovieId));
        }

        // CREATED, ID NOT READABLE: the POST was accepted, the follow-up search does not name the movie.
        if (angelegt.Outcome == MovieSubtitlesAddOutcome.CreatedIdUnknown)
        {
            return new SourceTitleAnswer(SourceTitleState.CreatedWithoutId, Reason: angelegt.Response ?? angelegt.Reason);
        }

        // 2xx without a marker is NO creation (TM-16); no 2xx is a rejection. Both are a no
        // from this address for this medium.
        return new SourceTitleAnswer(
            SourceTitleState.NotFound,
            Reason: angelegt.Response ?? angelegt.Reason ?? angelegt.Outcome);
    }

    /// <summary>SR-14: the identifier as a string — the boundary carries no foreign identifier shape.</summary>
    /// <param name="id">The site's number.</param>
    /// <returns>The identifier, or null.</returns>
    private static string? Id(int? id) => id is > 0 ? id.Value.ToString(CultureInfo.InvariantCulture) : null;
}
