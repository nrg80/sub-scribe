// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or (at
// your option) any later version.
//
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.SubScribe.Qa;

/// <summary>
/// DL-19: the first reference for the fit is the FIRST EMBEDDED SUBTITLE of the file — but only when
/// that first track is not forced. A forced first track is skipped immediately and the audio is used
/// directly; no second text track is tried. Only when the first track is non-forced but carries
/// nothing does the audio become the reference.
/// </summary>
/// <remarks>
/// Operator instruction 05.12.2026, verbatim: "I thought we first do the first subtitle external
/// subtitle fit without non speech cues with significance rating again as a segment model. Only when
/// that is nothing does it become an audiofit."
/// <para>
/// WHY THAT IS THE BETTER QUESTION: the audio is a detour. A subtitle and a subtitle are the same
/// kind of witness — both carry time stamps for spoken lines. A subtitle that matches the embedded
/// subtitle of the same file matches the file; that needs no audio track, no
/// decode run and no speaker recognition. On 05.12.2026 the audio comparison cost a median of 22 s per
/// candidate; this comparison reads two text files.
/// </para>
/// <para>
/// THE REFERENCE IS THE FIRST NON-FORCED EMBEDDED SUBTITLE TRACK (<c>0:s:0</c> when that track is not
/// forced). A forced first track carries only foreign-language scenes (ST-07) and is not a dialogue
/// reference; it is skipped immediately and the audio reference is used. Lines that only describe
/// sounds (musical notes, <c>[door slams]</c>, <c>GUNSHOT</c>) do NOT count as spoken time here — they
/// describe the audio, not the dialogue, and must not shift the mapping. The same
/// weighting is already used by the segment fit (<c>DriftGate.ParseCuesWeighted</c>).
/// </para>
/// <para>
/// THE BRIDGE TO THE EXISTING MODEL: the fit computes against an envelope. From the reference's
/// spoken lines an artificial envelope is therefore built — loud inside a spoken line, quiet
/// outside. That way the same segment fit, the same significance check and the same application
/// run as in the audio comparison; there is no second computation path that could decide differently.
/// </para>
/// </remarks>
public static class EmbeddedSubtitleReference
{
    /// <summary>Level inside a spoken line (dB).</summary>
    private const double LoudDb = 90.0;

    /// <summary>Level outside every spoken line (dB).</summary>
    private const double QuietDb = -90.0;

    /// <summary>
    /// Reads the file's first embedded subtitle track as text.
    /// </summary>
    /// <param name="ffmpegPath">ffmpeg, or <c>null</c>.</param>
    /// <param name="mediaPath">The media file.</param>
    /// <param name="logger">Logger for the reason of a failure.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The subtitle text, or <c>null</c> when the file has no text track.</returns>
    /// <summary>
    /// Fetches ALL subtitle tracks of the container in ONE ffmpeg call and puts each into the cache.
    /// </summary>
    /// <remarks>
    /// Operator instruction 06.12.2026, verbatim: "Just put all tracks into the cache in one go."
    /// One call per track cost 15–30 s (measured); several outputs in one call
    /// decode the container only once and fill the cache for all tracks.
    /// </remarks>
    /// <param name="ffmpegPath">Path to ffmpeg.</param>
    /// <param name="mediaPath">The container.</param>
    /// <param name="logger">Log.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="itemId">Item identifier for the cache key.</param>
    /// <param name="trackCache">The shared extraction cache.</param>
    /// <returns>The text per track; empty entries where a track yielded nothing.</returns>
    public static async Task<string?[]> ReadAllSubtitlesAsync(
        string? ffmpegPath,
        string mediaPath,
        Microsoft.Extensions.Logging.ILogger? logger,
        CancellationToken ct,
        string? itemId = null,
        Api.ArchiveDiskCache? trackCache = null)
    {
        if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
        {
            return [];
        }

        int trackList = await CountSubtitleStreamsAsync(ffmpegPath, mediaPath, ct).ConfigureAwait(false);
        if (trackList <= 0)
        {
            return [];
        }

        var targets = new string[trackList];
        for (int i = 0; i < trackList; i++)
        {
            targets[i] = Path.Combine(Path.GetTempPath(), "sub-scribe-ref-" + Guid.NewGuid().ToString("N") + ".srt");
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false
            };

            psi.ArgumentList.Add("-v");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(mediaPath);
            for (int i = 0; i < trackList; i++)
            {
                // One output per track — ffmpeg still decodes the file only once.
                psi.ArgumentList.Add("-map");
                psi.ArgumentList.Add("0:s:" + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("srt");
                psi.ArgumentList.Add(targets[i]);
            }

            using Process? proc = Process.Start(psi);
            if (proc is not null)
            {
                await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
                await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            }

            var texts = new string?[trackList];
            for (int i = 0; i < trackList; i++)
            {
                if (!File.Exists(targets[i]))
                {
                    continue;
                }

                string content = await File.ReadAllTextAsync(targets[i], ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(content))
                {
                    continue;
                }

                texts[i] = content;
                Api.ExtractedTrackStore.Put(trackCache, itemId, mediaPath, i, content);
            }

            Pipeline.LogUtil.Detail(
                Configuration.LogLevelMode.Debug,
                logger,
                "[Sub Scribe-Cache] {Count} subtitle track(s) read and cached in one pass {File} (DL-19)",
                trackList,
                Path.GetFileName(mediaPath));

            return texts;
        }
        finally
        {
            foreach (string target in targets)
            {
                try
                {
                    File.Delete(target);
                }
                catch (Exception)
                {
                    // A leftover remnant is no reason to let the fit fail.
                }
            }
        }
    }

    /// <summary>
    /// Counts the container's subtitle tracks without extracting anything.
    /// </summary>
    /// <param name="ffmpegPath">Path to ffmpeg.</param>
    /// <param name="mediaPath">The container.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Number of subtitle tracks.</returns>
    private static async Task<int> CountSubtitleStreamsAsync(string ffmpegPath, string mediaPath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };

        // Without an output file ffmpeg stops after the description — that is intended here.
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(mediaPath);

        try
        {
            using Process? proc = Process.Start(psi);
            if (proc is null)
            {
                return 0;
            }

            string reportText = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            int number = 0;
            foreach (string row in reportText.Split('\n'))
            {
                if (row.Contains(": Subtitle: ", StringComparison.Ordinal))
                {
                    number++;
                }
            }

            return number;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    public static async Task<string?> ReadFirstSubtitleAsync(
        string? ffmpegPath,
        string mediaPath,
        Microsoft.Extensions.Logging.ILogger? logger,
        CancellationToken ct,
        string? itemId = null,
        Api.ArchiveDiskCache? trackCache = null)
    {
        if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
        {
            return null;
        }

        // DL-19: the house's extraction cache is used here as well. The same task — fetching
        // a subtitle track from a container — is already cached by the upload path
        // (ExtractedTrackStore, CF-22). Measured on 06.12.2026, one extraction cost 14.9 / 30.2 /
        // 28.2 s per run; without the cache it was repeated for EVERY candidate of the same episode.
        if (Api.ExtractedTrackStore.TryGet(trackCache, itemId, mediaPath, 0, out string? fromCache)
            && !string.IsNullOrWhiteSpace(fromCache))
        {
            Pipeline.LogUtil.Detail(
                Configuration.LogLevelMode.Debug,
                logger,
                "[Sub Scribe-Cache] reference track hit {File} (DL-19)",
                Path.GetFileName(mediaPath));
            return fromCache;
        }

        // No hit: fetch ALL tracks in one go and fill the cache on the way. The first track
        // is the reference; the others are then ready without decoding again.
        string?[] allItems = await ReadAllSubtitlesAsync(ffmpegPath, mediaPath, logger, ct, itemId, trackCache)
            .ConfigureAwait(false);
        return allItems.Length > 0 ? allItems[0] : null;
    }

    /// <summary>
    /// The beginnings of the reference's SPOKEN LINES — the anchors for <see cref="AnchorFit"/>.
    /// </summary>
    /// <param name="referenceSrt">The reference's subtitle text.</param>
    /// <returns>Beginnings in seconds, ascending; empty when no spoken line remains.</returns>
    public static double[] BuildAnchors(string referenceSrt)
    {
        (double[] starts, _, double[] weights) = DriftGate.ParseCuesWeighted(referenceSrt);
        var anchorTicks = new List<double>(starts.Length);
        for (int i = 0; i < starts.Length; i++)
        {
            // Weight 0: music or sound description — no anchor for spoken time.
            if (weights[i] > 0.0)
            {
                anchorTicks.Add(starts[i]);
            }
        }

        anchorTicks.Sort();
        return anchorTicks.ToArray();
    }

    /// <summary>
    /// Builds from the SPOKEN LINES of a reference subtitle an envelope against which the
    /// segment fit runs: loud inside a spoken line, quiet outside.
    /// </summary>
    /// <param name="referenceSrt">The reference's subtitle text.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="fileName">File name for the line.</param>
    /// <returns>The envelope, one value per 20 ms window; empty when no spoken line remains.</returns>
    public static double[] BuildLevels(string referenceSrt, Microsoft.Extensions.Logging.ILogger? logger, string fileName)
    {
        (double[] starts, double[] ends, double[] weights) = DriftGate.ParseCuesWeighted(referenceSrt);

        var sprech = new List<(double Start, double End)>();
        int silent = 0;
        for (int i = 0; i < starts.Length; i++)
        {
            // Weight 0 means: music or sound description. That is no spoken time.
            if (weights[i] <= 0.0)
            {
                silent++;
                continue;
            }

            if (ends[i] > starts[i])
            {
                sprech.Add((starts[i], ends[i]));
            }
        }

        if (sprech.Count == 0)
        {
            Pipeline.LogUtil.Detail(
                Configuration.LogLevelMode.Debug,
                logger,
                "[Sub Scribe-Cache] subtitle reference: {File} carries no spoken cue ({Silent} non-speech only)",
                fileName,
                silent);
            return [];
        }

        double duration = sprech.Max(c => c.End);
        int frames = (int)Math.Ceiling(duration / DriftGate.FrameSec) + 1;
        var levels = new double[frames];
        for (int i = 0; i < levels.Length; i++)
        {
            levels[i] = QuietDb;
        }

        foreach ((double start, double end) in sprech)
        {
            int startingAt = Math.Clamp((int)Math.Floor(start / DriftGate.FrameSec), 0, frames - 1);
            int bis = Math.Clamp((int)Math.Ceiling(end / DriftGate.FrameSec), 0, frames - 1);
            for (int i = startingAt; i <= bis; i++)
            {
                levels[i] = LoudDb;
            }
        }

        Pipeline.LogUtil.Detail(
            Configuration.LogLevelMode.Debug,
            logger,
            "[Sub Scribe-Cache] subtitle reference: {File} — {Spoken} spoken cue(s), {Silent} non-speech cue(s) ignored, {Seconds} s",
            fileName,
            sprech.Count,
            silent,
            duration.ToString("0.0", CultureInfo.InvariantCulture));

        return levels;
    }
}
