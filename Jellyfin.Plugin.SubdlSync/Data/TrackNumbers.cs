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
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.SubScribe.Data;

/// <summary>
/// F-M671: the track-number space of ONE file and the derivation of the ffmpeg index from it.
/// <para>
/// WHAT THE NUMBER SPACE IS: every track of a file — embedded or sidecar — gets the next
/// free number on first sight. A number is never issued again and never reused: a
/// vanished track leaves a gap, and the next track gets the next number above it. That keeps
/// embedded track and sidecar of the same file collision-free, and the origin of a number
/// never changes.
/// </para>
/// <para>
/// WHY THE NUMBER IS NOT THE INDEX: ffmpeg counts only what currently sits IN the container (0:s:0, 0:s:1 …).
/// A sidecar is not a container track but occupies a number in the shared space. The index of an
/// embedded track is therefore the number of embedded tracks with a SMALLER number — sidecars
/// do not count there (F-M658: one ffmpeg run per file, tracks only via container tracks). The
/// mapping is computed at runtime, never stored: it depends on the current container.
/// </para>
/// </summary>
public static class TrackNumbers
{
    /// <summary>
    /// The next free track number of a file — across BOTH kinds (embedded and sidecar) and across
    /// the whole store, not only the tracks currently visible.
    /// </summary>
    /// <param name="tracks">The embedded tracks of the file.</param>
    /// <param name="sidecars">The sidecars of the file.</param>
    /// <returns>The next free number (0 when the file has no track yet).</returns>
    public static int NextFree(IEnumerable<TrackEntity> tracks, IEnumerable<SidecarEntity> sidecars)
    {
        int hoechste = -1;
        foreach (var t in tracks)
        {
            if (t.TrackNumber > hoechste)
            {
                hoechste = t.TrackNumber;
            }
        }

        foreach (var s in sidecars)
        {
            if (s.TrackNumber > hoechste)
            {
                hoechste = s.TrackNumber;
            }
        }

        return hoechste + 1;
    }

    /// <summary>True when the number is already taken in this file's space.</summary>
    /// <param name="tracks">The embedded tracks of the file.</param>
    /// <param name="sidecars">The sidecars of the file.</param>
    /// <param name="number">The number to check.</param>
    /// <returns>True when the number is taken.</returns>
    public static bool IsTaken(IEnumerable<TrackEntity> tracks, IEnumerable<SidecarEntity> sidecars, int number)
        => tracks.Any(t => t.TrackNumber == number) || sidecars.Any(s => s.TrackNumber == number);

    /// <summary>
    /// The CURRENT ffmpeg index of an embedded track: the number of embedded tracks of the same
    /// file with a lower track number. Sidecars sit in the shared number space but do not count
    /// here — they are not in the container.
    /// </summary>
    /// <param name="tracks">The embedded tracks of the file.</param>
    /// <param name="trackNumber">The track number of the track being looked for.</param>
    /// <returns>The ffmpeg subtitle-stream index, or -1 when the number is not an embedded track.</returns>
    public static int FfmpegIndex(IEnumerable<TrackEntity> tracks, int trackNumber)
    {
        var liste = tracks.ToList();
        if (!liste.Any(t => t.TrackNumber == trackNumber))
        {
            return -1;
        }

        return liste.Count(t => t.TrackNumber < trackNumber);
    }

    /// <summary>
    /// The ffmpeg index of a track addressed by its identifier.
    /// </summary>
    /// <param name="tracks">The embedded tracks of the file.</param>
    /// <param name="trackId">The track identifier.</param>
    /// <returns>The index, or -1 when the track is not embedded.</returns>
    public static int FfmpegIndex(IEnumerable<TrackEntity> tracks, string trackId)
    {
        var liste = tracks.ToList();
        var treffer = liste.FirstOrDefault(t => string.Equals(t.TrackId, trackId, StringComparison.Ordinal));
        return treffer == null ? -1 : liste.Count(t => t.TrackNumber < treffer.TrackNumber);
    }

    /// <summary>
    /// The track that sits at this ffmpeg position today — the way back from index to row.
    /// </summary>
    /// <param name="tracks">The embedded tracks of the file.</param>
    /// <param name="ffmpegIndex">The observed container index.</param>
    /// <returns>The track at that index, or null.</returns>
    public static TrackEntity? AtFfmpegIndex(IEnumerable<TrackEntity> tracks, int ffmpegIndex)
        => tracks.OrderBy(t => t.TrackNumber).Skip(ffmpegIndex).FirstOrDefault();
}
