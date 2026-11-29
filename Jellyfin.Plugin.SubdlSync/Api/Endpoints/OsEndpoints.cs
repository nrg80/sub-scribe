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
/// Die vierte Quelle als DOWNLOAD-Endpunkt: opensubtitles.com. Der Endpunkt ist ein DÜNNER Adapter auf
/// die Engine derselben Quelle — er hat keine eigene Suche und keinen eigenen Client.
/// <para>
/// WARUM ES IHN TROTZDEM GIBT. Der Lauf führt zwei Dinge getrennt: die FRAGE-Reihenfolge und den
/// Katalog der Endpunkte. <c>DownloadQueryOrder</c> nimmt eine Quelle nur auf, wenn ihr Endpunkt
/// verdrahtet ist (<see cref="IDownloadEndpoint.Wired"/>) — das ist die eine Auskunft „diese Quelle
/// ist Teil dieses Builds und darf angetreten werden". Ohne diesen Eintrag wäre die Engine gebaut,
/// aber nie gefragt worden. Suche und Abruf selbst gehen unverändert über die vier Aufträge der
/// Engine (<see cref="ISourceEngine.SearchAsync"/>, <see cref="ISourceEngine.FetchAsync"/>) — dieser
/// Adapter wird vom Lauf nur als Tor und als Reihenfolge-Eintrag benutzt.
/// </para>
/// <para>
/// Der Griff der Suche (<see cref="SourceCandidate.Handle"/>) geht unverändert als
/// <see cref="SubtitleHit.Id"/> zurück in den Abruf; die Sprache eines Kandidaten ist bereits die
/// ISO-Form der Grenze. Es wird nichts neu berechnet — zwei Rechnungen für dieselbe Sache wären zwei
/// Wahrheiten.
/// </para>
/// </summary>
public sealed class OsDownloadEndpoint : IDownloadEndpoint
{
    private readonly ISourceEngine? _engine;

    /// <summary>
    /// Initializes a new instance of the <see cref="OsDownloadEndpoint"/> class.
    /// </summary>
    /// <param name="engine">
    /// Die Engine der vierten Quelle aus der Registry dieses Laufs. Null heißt: dieser Build baut sie
    /// nicht — dann ist der Endpunkt nicht verdrahtet und der Lauf fragt ihn nicht.
    /// </param>
    /// <param name="provider">
    /// F-M769: der Aufzählungswert, den der Katalog für diesen Endpunkt führt — er kommt aus dem Schlüssel
    /// der Engine und nicht mehr aus einer Konstante dieser Klasse. Die Klasse selbst ist ein Alt-Adapter;
    /// ihr Name fällt in Schritt B.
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

        // Die Anfrage der Grenze trägt alles, was der Lauf über den Titel weiß. Die Sprache kommt in
        // unserer ISO-Form hinein (der Lauf führt Zweisteller, die Quelle rechnet selbst um).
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
