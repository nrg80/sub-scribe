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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Sources;

namespace Jellyfin.Plugin.SubScribe.Api.Endpoints;

/// <summary>
/// The fourth source as a DOWNLOAD endpoint: opensubtitles.com. The endpoint is a THIN adapter onto
/// that source's engine — it has no search of its own and no client of its own.
/// <para>
/// WHY IT EXISTS ANYWAY. The run keeps two things apart: the QUERY order and the
/// catalog of endpoints. <c>DownloadQueryOrder</c> only includes a source if its endpoint
/// is wired (<see cref="IDownloadEndpoint.Wired"/>) — that is the single statement "this source
/// is part of this build and may be entered". Without this entry the engine would have been built
/// but never asked. Search and fetch themselves still go unchanged through the engine's four
/// jobs (<see cref="ISourceEngine.SearchAsync"/>, <see cref="ISourceEngine.FetchAsync"/>) — this
/// adapter is used by the run only as a gate and as an ordering entry.
/// </para>
/// <para>
/// The search's handle (<see cref="SourceCandidate.Handle"/>) goes back into the fetch unchanged as
/// <see cref="SubtitleHit.Id"/>; a candidate's language already is the
/// ISO form of the boundary. Nothing is recomputed — two computations of the same thing would be two
/// truths.
/// </para>
/// </summary>
public sealed class OsDownloadEndpoint : IDownloadEndpoint
{
    private readonly ISourceEngine? _engine;

    /// <summary>
    /// Initializes a new instance of the <see cref="OsDownloadEndpoint"/> class.
    /// </summary>
    /// <param name="engine">
    /// The fourth source's engine from this run's registry. Null means: this build does not build it
    /// — then the endpoint is not wired and the run does not ask it.
    /// </param>
    /// <param name="provider">
    /// F-M769: the enum value that the catalog keeps for this endpoint — it comes from the engine's
    /// key and no longer from a constant of this class. The class itself is a legacy adapter;
    /// its name falls in step B.
    /// </param>
    public OsDownloadEndpoint(ISourceEngine? engine, SubtitleProvider provider = SubtitleProvider.OpenSubtitles)
    {
        _engine = engine;
        _provider = provider;
    }

    private readonly SubtitleProvider _provider;

    /// <inheritdoc />
    public SubtitleProvider Provider => _provider;

    /// <inheritdoc />
    public bool Wired => _engine is not null;

    /// <inheritdoc />
    public async Task<IReadOnlyList<SubtitleHit>> SearchAsync(
        SubtitleQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (_engine is null)
        {
            return Array.Empty<SubtitleHit>();
        }

        // The boundary request carries everything the run knows about the title. The language comes in
        // in our ISO form (the run keeps two-letter codes, the source converts them itself).
        var request = new SourceSearchRequest
        {
            ImdbId = query.ImdbId,
            TmdbId = query.TmdbId,
            Name = query.ShowName ?? string.Empty,
            Year = query.Year > 0 ? query.Year : null,
            IsSeries = query.Season > 0 || query.Episode > 0,
            Season = query.Season > 0 ? query.Season : null,
            Episode = query.Episode > 0 ? query.Episode : null,
            Languages = string.IsNullOrWhiteSpace(query.Language)
                ? Array.Empty<string>()
                : new[] { SourceNeutral.IsoLanguage(query.Language) },
        };

        SourceSearchAnswer answer = await _engine.SearchAsync(request, cancellationToken).ConfigureAwait(false);

        return answer.Candidates
            .Select(candidate => new SubtitleHit(
                SubtitleProvider.OpenSubtitles,
                candidate.Handle,
                candidate.Language,
                string.Empty,
                candidate.ReleaseName,
                candidate.IsPack)
            {
                HearingImpaired = candidate.HearingImpaired,
                ContainerFileCount = 0,
            })
            .ToList();
    }

    /// <inheritdoc />
    public async Task<SubtitlePayload?> FetchAsync(
        SubtitleHit hit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hit);

        if (_engine is null || string.IsNullOrWhiteSpace(hit.Id))
        {
            return null;
        }

        SourceFetchAnswer answer = await _engine
            .FetchAsync(new SourceFetchRequest(hit.Id) { Language = hit.Language }, cancellationToken)
            .ConfigureAwait(false);

        if (!answer.HasBytes)
        {
            return null;
        }

        return new SubtitlePayload(
            answer.FileName.Length > 0 ? answer.FileName : "subtitle.srt",
            answer.Bytes,
            hit.Language);
    }
}
