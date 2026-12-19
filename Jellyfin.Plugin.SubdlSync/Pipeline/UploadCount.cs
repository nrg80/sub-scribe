// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version.
//
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.
using System;
using Jellyfin.Plugin.SubScribe.Api;

namespace Jellyfin.Plugin.SubScribe.Pipeline;

/// <summary>
/// F-M1002 (operator order 13.12.2026: "one overall probe instead of a number hunt"): the upload side
/// counts by the same rule as the download side — files and subtitles are two numbers.
/// <para>
/// F-M1030 (operator, 14.12.2026: "take the zip file and count the contents"): what is counted is what
/// was ACTUALLY handed over — an archive is opened and its subtitles are counted, no
/// value is inferred from the member count of the plan.
/// </para>
/// <para>
/// The rule lives here ONCE. The run books through this function, and the test bench
/// (<see cref="Api.StatsProbe"/>) calls the same one — otherwise the test would prove a copy.
/// </para>
/// </summary>
public static class UploadCount
{
    /// <summary>
    /// F-M1030: the subtitles in ONE handed-over body — an SRT is one, an archive as
    /// many as its entries yield. The same count as on the download side
    /// (F-M1029), so that both directions mean the same thing by a subtitle.
    /// </summary>
    /// <param name="body">The body as it goes out.</param>
    /// <returns>The number of subtitles in it, at least 1.</returns>
    public static int SubtitlesIn(byte[]? body)
    {
        return Math.Max(1, ArchiveDiskCache.CountSubtitleEntries(body));
    }

    /// <summary>
    /// A single submission: one file per accepting source. The subtitles come from the
    /// body that goes to this source — an SRT is one, an archive with two versions
    /// (HI and plain text) are two. If the same submission is accepted by two sources, that is
    /// two files.
    /// </summary>
    /// <param name="acceptedSources">Number of sources that accepted the submission.</param>
    /// <param name="body">The submitted body; without it a submission counts as one subtitle.</param>
    /// <returns>Files and subtitles.</returns>
    public static (int Files, int Subs) ForSingle(int acceptedSources, byte[]? body = null)
    {
        int n = Math.Max(1, acceptedSources);
        return (n, n * SubtitlesIn(body));
    }

    /// <summary>
    /// F-M1030: an accepted season pack is ONE file — the container. How many subtitles
    /// lie in it, the container says itself: a finished archive is opened and counted.
    /// If the order carries no body (SubDL builds its container from the member files),
    /// the members that received content count — those are exactly its entries.
    /// The pack does not additionally count as a single submission.
    /// </summary>
    /// <param name="container">The container as it goes out (empty when the source builds it itself).</param>
    /// <param name="membersWithContent">Members that received content.</param>
    /// <returns>Files (always 1) and subtitles.</returns>
    public static (int Files, int Subs) ForDeliveredContainer(byte[]? container, int membersWithContent)
    {
        int imKoerper = ArchiveDiskCache.CountSubtitleEntries(container);
        if (imKoerper > 0)
        {
            return (1, imKoerper);
        }

        return (1, Math.Max(1, membersWithContent));
    }

    /// <summary>
    /// An accepted season pack without a body: ONE file (the container) with as many
    /// subtitles as it has members. Stays for callers that know only the number; the run
    /// itself counts via <see cref="ForDeliveredContainer"/>.
    /// </summary>
    /// <param name="members">Number of members in the accepted container.</param>
    /// <returns>Files (always 1) and subtitles.</returns>
    public static (int Files, int Subs) ForPack(int members)
    {
        return (1, Math.Max(1, members));
    }
}
