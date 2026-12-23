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
using Jellyfin.Plugin.SubScribe.Registry;
using Jellyfin.Plugin.SubScribe.Sources;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Api.Endpoints;

/// <summary>
/// F-M507 (stage 2a): the movie's number at moviesubtitles.org — determined, stored,
/// reused. The pattern is that of <see cref="TvstShowLookup"/>, because the question is the same:
/// which number does THIS medium have at the other side.
/// <para>
/// THE ORDER IS FIXED AND SHORT:
/// <list type="number">
/// <item><description>
/// If <see cref="Data.FileEntity.MsubMovieId"/> is set on the medium, IT is used — no network access
/// for a search, no comparison. The number was proven when it was written.
/// </description></item>
/// <item><description>
/// Otherwise the TMDb title is searched for with the TMDb year in the site's search and compared
/// narrowly (<see cref="MovieSubtitlesClient.FindMovieAsync"/> → <see cref="MovieSubtitlesClient.ResolveMovie"/>:
/// title AND year, nothing when ambiguous). A hit is written into the medium and used.
/// </description></item>
/// <item><description>
/// No year, no title or no unambiguous hit: ONE log line, no throw — the source drops out for this
/// medium, the others keep running. Nothing is ever created here: creation is a field of the
/// send request (F-M734, <see cref="MsubMovieLookup"/>), and the run keeps reading and writing the
/// store itself.
/// </description></item>
/// </list>
/// </para>
/// <para>
/// F-M513 — THE CREATION RULE STAYS, ITS PLACE IS ANOTHER ONE: a search round answers resolution AND
/// duplicate-entry protection (<see cref="MovieSubtitlesClient.CheckForAddAsync"/>), and only an
/// empty, readable finding allows creation. Since F-M734 it lives in the send request
/// (<see cref="MsubMovieLookup.FindOrCreateAsync"/>); every new number goes into the same column as
/// the resolution (<see cref="Data.FileEntity.MsubMovieId"/>).
/// </para>
/// </summary>
public sealed class MsubMovieResolver
{
    private readonly MovieSubtitlesClient _client;
    private readonly ILogger? _logger;

    /// <summary>
    /// F-M507: the numbers THIS run has already determined. The call comes per language, and a movie
    /// with four missing languages must not search the site four times — in a dry run least of all,
    /// because nothing is stored there and the second language would find the store empty.
    /// The key is the medium (media hash), not the title: two movies with the same title stay two
    /// media.
    /// </summary>
    private readonly Dictionary<string, MsubMovieResolution> _resolvedThisRun = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="MsubMovieResolver"/> class.
    /// </summary>
    /// <param name="client">The moviesubtitles.org client (search and movie page).</param>
    /// <param name="logger">Optional logger — it names the reason when nothing was written.</param>
    public MsubMovieResolver(MovieSubtitlesClient client, ILogger? logger = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _logger = logger;
    }

    /// <summary>F-M507: starts a run — the memory list applies per run, not per process.</summary>
    public void BeginRun() => _resolvedThisRun.Clear();

    /// <summary>
    /// F-M507: the movie number for this medium — stored, otherwise searched (TMDb title and TMDb year).
    /// <para>
    /// F-M513: THIS VERSION NEVER CREATES. It is the path of the DOWNLOAD route and the only one a
    /// caller who wants to write nothing may take.
    /// </para>
    /// </summary>
    /// <param name="registry">The store the stored number comes from and the new one goes into.</param>
    /// <param name="mediaHash">Medium (OSHash); null means "no medium known" — then the path leads.</param>
    /// <param name="movie">The TMDb record of the movie; its title and its year lead.</param>
    /// <param name="dryRun">True: write nothing (the dry run leaves no trace, F-M22).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="mediaPath">F-M517: the path of the media file — the second address of the media row,
    /// when no hash is known.</param>
    /// <returns>The result; <see cref="MsubMovieResolution.Resolved"/> false means "skip the source".</returns>
    public Task<MsubMovieResolution> ResolveForMediaAsync(
        ContentHashRegistry registry,
        string? mediaHash,
        TmdbMovieInfo movie,
        bool dryRun,
        CancellationToken ct,
        string? mediaPath = null)
        => ResolveCoreAsync(registry, mediaHash, movie, dryRun, ct, mediaPath);
    /// <summary>
    /// F-M507/F-M513: the ladder in one version — stored, remembered, searched, and (only with
    /// <paramref name="allowCreate"/>) created.
    /// </summary>
    /// <param name="registry">The store.</param>
    /// <param name="mediaHash">Medium (OSHash).</param>
    /// <param name="movie">The TMDb record.</param>
    /// <param name="dryRun">True: write nothing, create nothing.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="mediaPath">F-M517: the path of the media file — the second address of the media row.</param>
    /// <returns>The result of the ladder.</returns>
    private async Task<MsubMovieResolution> ResolveCoreAsync(
        ContentHashRegistry registry,
        string? mediaHash,
        TmdbMovieInfo movie,
        bool dryRun,
        CancellationToken ct,
        string? mediaPath = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(movie);

        // (a) The stored number leads. No network access for a search: it was checked when it
        // was written, and a new search could only replace it with a worse answer.
        // F-M517: without a media hash the same row is read via its PATH — otherwise a number stored
        // via the path would be there, but invisible to every following run.
        var cachedKey = !string.IsNullOrEmpty(mediaHash)
            ? mediaHash!
            : !string.IsNullOrWhiteSpace(mediaPath) ? "path:" + mediaPath : "title:" + movie.Name;
        var stored = !string.IsNullOrEmpty(mediaHash)
            ? registry.GetMedia(mediaHash!)?.MsubMovieId
            : registry.MsubMovieIdAtPath(mediaPath);
        if (int.TryParse(stored, NumberStyles.Integer, CultureInfo.InvariantCulture, out var known) && known > 0)
        {
            return new MsubMovieResolution(known, MsubMovieStatus.Stored);
        }

        // (a2) What THIS run has already determined is not searched a second time — the store is
        // empty then, because the dry run writes nothing (F-M22) or because no medium is known. A
        // failure stands in the memory list as well: a site that does not carry the movie does not
        // carry it one language later either.
        lock (_resolvedThisRun)
        {
            if (_resolvedThisRun.TryGetValue(cachedKey, out var schonGefragt))
            {
                return schonGefragt;
            }
        }

        var title = (movie.Name ?? string.Empty).Trim();
        if (title.Length < 2)
        {
            Log("[moviesubtitles] {Media}: der TMDb-Datensatz nennt keinen brauchbaren Titel — die Quelle wird übersprungen.",
                mediaHash ?? "?");
            return new MsubMovieResolution(null, MsubMovieStatus.NoTitle);
        }

        if (movie.ReleaseYear is not > 0)
        {
            // Without a year the site's name comparison is not narrow enough (`filter=dune` answers
            // five movies), and a guessed hit would be a number that stands in the store and means
            // another movie.
            Log("[moviesubtitles] {Media}: TMDb nennt kein Jahr für '{Title}' — die Quelle wird übersprungen.",
                mediaHash ?? "?", title);
            return new MsubMovieResolution(null, MsubMovieStatus.NoYear);
        }

        // F-M1142 (operator order 23.12.2026: "Laesst sich das cachen?"): the number the site named
        // for THIS title once. The store above hangs on the media hash, so a second file of the same
        // film pays the site's search again; this fact hangs on title and year. Measured 23.12.2026:
        // search.php answers in 5.3 s, the film page itself in 0.36 s.
        int? movieId;
        if (SiteNumberCache.TryGet("msub", title, movie.ReleaseYear, out int gemerkt))
        {
            movieId = gemerkt;
        }
        else if (SiteNumberCache.IsKnownMissing("msub", title, movie.ReleaseYear))
        {
            // F-M1146: the same film is not searched again within the short miss lifetime.
            movieId = null;
        }
        else
        {
            movieId = await _client.FindMovieAsync(title, movie.ReleaseYear, ct).ConfigureAwait(false);
            SiteNumberCache.Put("msub", title, movie.ReleaseYear, movieId);
        }

        if (movieId is not > 0)
        {
            Log("[moviesubtitles] {Media}: '{Title}' ({Year}) steht nicht (oder nicht eindeutig) in der Suche der Seite — die Quelle wird übersprungen.",
                mediaHash ?? "?", title, movie.ReleaseYear.Value);
            return Remember(cachedKey, new MsubMovieResolution(null, MsubMovieStatus.NotFound));
        }

        if (dryRun)
        {
            // F-M22: the dry run leaves no trace — it uses the number but does not write it.
            return Remember(cachedKey, new MsubMovieResolution(movieId.Value, MsubMovieStatus.WouldStore));
        }

        var wie = Persist(registry, mediaHash, mediaPath, movieId.Value);
        Log("[moviesubtitles] {Media}: '{Title}' ({Year}) ist Film {Id} — {Note}",
            mediaHash ?? "?", title, movie.ReleaseYear.Value, movieId.Value,
            Note(wie));
        return Remember(cachedKey, new MsubMovieResolution(movieId.Value, MsubMovieStatus.Found));

    }


    /// <summary>
    /// F-M507: remembers the result of this run — a failure too. Otherwise every further missing
    /// language would ask the same question again, and the site is a side office, not a cache.
    /// </summary>
    /// <param name="key">Medium or title.</param>
    /// <param name="resolution">The result.</param>
    /// <returns>The result, unchanged.</returns>
    private MsubMovieResolution Remember(string key, MsubMovieResolution resolution)
    {
        lock (_resolvedThisRun)
        {
            _resolvedThisRun[key] = resolution;
        }

        return resolution;
    }

    /// <summary>
    /// F-M507/F-M517: writes the number into the medium — only there, and only when the site has
    /// named it.
    /// <para>
    /// F-M517: THE WRITE PATH IS THE SAME, THE FINDING IS ANOTHER. Without a media hash
    /// <see cref="ContentHashRegistry.SetMsubMovieId"/> looks the row up via its PATH
    /// (<c>FileEntity.Path</c>) and writes the same column <c>MsubMovieId</c>. Before, this method
    /// returned silently when the hash was missing, although the row existed — measured on 16.11.2026
    /// 04:13 on jf-test: `[moviesubtitles] ?: 'Sample Film' (2015) ist Film 13392 — nicht
    /// gespeichert: kein Medien-Hash bekannt`. The upload went through, the number was gone.
    /// </para>
    /// </summary>
    /// <param name="registry">The store.</param>
    /// <param name="mediaHash">Medium; null means "no medium known" — then the path leads.</param>
    /// <param name="mediaPath">F-M517: the path of the media file (second address of the row).</param>
    /// <param name="movieId">The number that was seen.</param>
    /// <returns>How it was written; <see cref="MediaNumberWrite.None"/> means "not stored".</returns>
    private static MediaNumberWrite Persist(
        ContentHashRegistry registry, string? mediaHash, string? mediaPath, int movieId)
        => registry.SetMsubMovieId(mediaHash, mediaPath, movieId);

    /// <summary>
    /// F-M514/F-M517: what the log line may say about storing — and what it may not.
    /// <para>
    /// Measured 16.11.2026 (jf-test 02:51): `[moviesubtitles] ?: 'Sample Film' (2015) ist
    /// Film 13392 — gespeichert.` The `?` is the placeholder for "no media hash known"
    /// (<c>Registry.GetMediaHash</c> does not know the file just written yet, there is no
    /// OSHash row or the file is not readable) — and in that case the old path wrote
    /// nothing. The line claimed "stored" anyway.
    /// </para>
    /// <para>
    /// F-M517: the note now comes from the actual write outcome
    /// (<see cref="MediaNumberNote"/>): via the media hash, via the path — or honestly "not
    /// stored" with the reason. One text that both addresses (movie and series) use.
    /// </para>
    /// <param name="write">How it was written.</param>
    /// <returns>The note for the log line.</returns>
    private static string Note(MediaNumberWrite write) => MediaNumberNote.Of(write);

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
/// F-M507: the outcomes of the movie resolution — each one a decision of the caller.
/// </summary>
public static class MsubMovieStatus
{
    /// <summary>The number was set on the medium.</summary>
    public const string Stored = "stored";

    /// <summary>The TMDb title stood unambiguously in the search; the number was stored.</summary>
    public const string Found = "found";

    /// <summary>The dry run would have stored — it did not.</summary>
    public const string WouldStore = "would-store";

    /// <summary>No unambiguous hit in the site's search.</summary>
    public const string NotFound = "not-found";

    /// <summary>
    /// F-M513: the title is on the site, but not with the searched year (or with an unknown year,
    /// or in more than one row). NOTHING was created — that would be the duplicate-entry risk.
    /// </summary>
    public const string ExistsOtherYear = "exists-other-year";







    /// <summary>F-M513: the search did not answer readably — "does not exist" is not proven, so nothing was created.</summary>
    public const string Unclear = "unclear";

    /// <summary>The TMDb record carried no usable title.</summary>
    public const string NoTitle = "no-title";

    /// <summary>TMDb names no year — without a year nothing is guessed.</summary>
    public const string NoYear = "no-year";
}

/// <summary>
/// F-M507: what the movie resolution produced.
/// </summary>
/// <param name="MovieId">The number of the movie, or null.</param>
/// <param name="Status">One of the values from <see cref="MsubMovieStatus"/>.</param>
/// <param name="FoundYear">F-M513: the year under which the title already stands (0 = the site names
/// none) — set only for <see cref="MsubMovieStatus.ExistsOtherYear"/>.</param>
/// <param name="AddMovieBytes">F-M513: the size of the create payload that was built in the dry run
/// (0 when nothing was built) — it is the one of the real case.</param>
/// <param name="Answer">F-M513: the site's text, when one is present (refusal on creation,
/// unreadable answer) — passed through, not interpreted.</param>
public sealed record MsubMovieResolution(
    int? MovieId, string Status, int FoundYear = 0, string? Answer = null)
{
    /// <summary>Gets a value indicating whether there is a number the fetch can work with.</summary>
    public bool Resolved => MovieId is > 0;
}
