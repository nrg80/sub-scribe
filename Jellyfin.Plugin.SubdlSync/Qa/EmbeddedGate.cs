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
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Data;
using Jellyfin.Plugin.SubScribe.Pipeline;
using Jellyfin.Plugin.SubScribe.Registry;

using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Qa;

/// <summary>
/// DL-26: the cached result of running the download-gate chain on ONE embedded text track.
/// A missing/bitmap track is reported as untestable; a failing gate reports the same short reason
/// the candidate path uses.
/// </summary>
public sealed record GateVerdict(
    bool Passes,
    string? Reason,
    bool Untestable,
    int? CueCount,
    int? CharCount);

/// <summary>
/// DL-26 (operator order 02.01.2027): apply the shared download-gate chain to embedded text tracks.
/// The verdict is cached per file hash + ffmpeg stream index + language: extraction and language
/// detection happen once per media file version, and every later pass reuses the stored result.
/// Forced tracks are deliberately NOT measured here — ST-07 says they do not count as dialog
/// subtitles and the gate only speaks about text tracks that can carry dialogue.
/// </summary>
public static class EmbeddedGate
{
    /// <summary>Cache-hit marker: the verdict column stores "ok" on success.</summary>
    public const string OkVerdict = "ok";

    /// <summary>Cache-hit marker: the verdict column stores "untestable" for bitmap/missing text.</summary>
    public const string UntestableVerdict = "untestable";

    /// <summary>
    /// Returns the cached verdict when one exists for this file version, stream and expected language.
    /// On a miss the text track is extracted, measured, and the result stored in the track row.
    /// </summary>
    /// <param name="mediaPath">Path to the media container.</param>
    /// <param name="subPos">ffmpeg subtitle stream index.</param>
    /// <param name="expectedLanguage">Expected language tag, or null to skip the language check.</param>
    /// <param name="runtimeTicks">Optional media runtime; zero/null skips the runtime check.</param>
    /// <param name="isEpisode">True for episodes, false for films; drives the runtime floor.</param>
    /// <param name="config">Configuration that carries the gate switches and tolerance.</param>
    /// <param name="registry">Registry that owns the cached track rows and media hashing.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="itemId">Item identifier for the extraction cache; null disables the cache.</param>
    /// <param name="trackCache">Shared extraction cache (CF-22).</param>
    /// <returns>The gate verdict.</returns>
    public static async Task<GateVerdict> GetVerdictAsync(
        string mediaPath,
        int subPos,
        string? expectedLanguage,
        long? runtimeTicks,
        bool isEpisode,
        PluginConfiguration config,
        ContentHashRegistry registry,
        ILogger? logger,
        CancellationToken ct,
        string? itemId = null,
        ArchiveDiskCache? trackCache = null)
    {
        string? mediaHash = registry.GetMediaHash(mediaPath);
        if (string.IsNullOrEmpty(mediaHash))
        {
            return new GateVerdict(false, "no-hash", true, null, null);
        }

        var tracks = registry.Db.Tracks;
        TrackEntity? row = tracks.FindById(BusinessKey(mediaHash, subPos));

        GateVerdict? cached = ReadCached(row, expectedLanguage);
        if (cached != null)
        {
            return cached;
        }

        // Cache miss: extract the single track and measure it.
        string? srtText = await ExtractSingleAsync(
                mediaPath,
                subPos,
                config.FfmpegPath,
                logger,
                ct,
                itemId,
                trackCache)
            .ConfigureAwait(false);

        return await ApplyGateAndStoreAsync(
                tracks,
                row,
                mediaHash,
                subPos,
                expectedLanguage,
                srtText,
                runtimeTicks,
                isEpisode,
                config,
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// DL-26 (user decision 02.01.2027): measure every non-forced text track of ONE file in a single
    /// ffmpeg pass. All tracks that already carry a cached verdict are skipped, so a file whose tracks
    /// have all been measured costs no ffmpeg call at all. Missing verdicts are fetched together,
    /// the download-gate chain is applied per track, and the extracted texts are stored in the
    /// shared extraction cache.
    /// </summary>
    /// <param name="mediaPath">Path to the media container.</param>
    /// <param name="tracks">The file's embedded tracks as (subPos, language, HI, forced) tuples.
    /// Only non-forced text tracks are measured; forced tracks are ignored (ST-07).</param>
    /// <param name="runtimeTicks">Optional media runtime; zero/null skips the runtime check.</param>
    /// <param name="isEpisode">True for episodes, false for films; drives the runtime floor.</param>
    /// <param name="config">Configuration that carries the gate switches and tolerance.</param>
    /// <param name="registry">Registry that owns the cached track rows and media hashing.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="itemId">Item identifier for the extraction cache; null disables the cache.</param>
    /// <param name="trackCache">Shared extraction cache (CF-22).</param>
    /// <returns>Number of tracks whose verdict was written (cached + freshly measured).</returns>
    public static async Task<int> MeasureFileAsync(
        string mediaPath,
        IReadOnlyList<(int SubPos, string Language, bool HearingImpaired, bool Forced)> tracks,
        long? runtimeTicks,
        bool isEpisode,
        PluginConfiguration config,
        ContentHashRegistry registry,
        ILogger? logger,
        CancellationToken ct,
        string? itemId = null,
        ArchiveDiskCache? trackCache = null)
    {
        string? mediaHash = registry.GetMediaHash(mediaPath);
        if (string.IsNullOrEmpty(mediaHash))
        {
            return 0;
        }

        ScribeSet<TrackEntity> dbTracks = registry.Db.Tracks;

        // Only the non-forced text tracks that still lack a verdict need work.
        var toMeasure = new List<(int SubPos, string Language)>();
        foreach ((int subPos, string lang, _, bool forced) in tracks)
        {
            if (forced)
            {
                continue;
            }

            TrackEntity? row = dbTracks.FindById(BusinessKey(mediaHash, subPos));
            if (row is { GateVerdict: not null, GateMeasuredAt: not null }
                && LanguageMatches(row.Language, lang))
            {
                continue;
            }

            toMeasure.Add((subPos, lang));
        }

        if (toMeasure.Count == 0)
        {
            LogUtil.Detail(
                logger,
                "[Sub Scribe-Seed] {File} — all embedded text tracks already measured, no ffmpeg (DL-26)",
                Path.GetFileName(mediaPath));
            return 0;
        }

        LogUtil.Detail(
            logger,
            "[Sub Scribe-Seed] {File} — measuring {Count} embedded text track(s) in one ffmpeg pass (DL-26)",
            Path.GetFileName(mediaPath),
            toMeasure.Count);

        var positions = toMeasure.Select(t => t.SubPos).ToList();
        (Dictionary<int, string?> texts, int exitCode) = await FfmpegTools.ExtractAllAsync(
                config.FfmpegPath ?? FfmpegTools.ResolvePath(config, logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
                mediaPath,
                positions,
                logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                config,
                ct)
            .ConfigureAwait(false);

        int written = 0;
        foreach ((int subPos, string lang) in toMeasure)
        {
            string? srtText = texts.TryGetValue(subPos, out string? value) ? value : null;
            if (!string.IsNullOrWhiteSpace(srtText))
            {
                ExtractedTrackStore.Put(trackCache, itemId, mediaPath, subPos, srtText);
            }

            TrackEntity? row = dbTracks.FindById(BusinessKey(mediaHash, subPos));
            GateVerdict verdict = await ApplyGateAndStoreAsync(
                    dbTracks,
                    row,
                    mediaHash,
                    subPos,
                    lang,
                    srtText,
                    runtimeTicks,
                    isEpisode,
                    config,
                    ct)
                .ConfigureAwait(false);

            if (verdict.Passes || verdict.Untestable || !string.IsNullOrEmpty(verdict.Reason))
            {
                written++;
            }
        }

        return written;
    }

    /// <summary>Builds the business key used to look up a cached track verdict.</summary>
    public static string BusinessKey(string mediaHash, int subPos)
        => mediaHash + "|" + subPos;

    private static GateVerdict? ReadCached(TrackEntity? row, string? expectedLanguage)
    {
        if (row is not { GateVerdict: not null, GateMeasuredAt: not null })
        {
            return null;
        }

        if (!LanguageMatches(row.Language, expectedLanguage))
        {
            return null;
        }

        return new GateVerdict(
            row.GateVerdict == OkVerdict,
            row.GateVerdict == OkVerdict ? null : row.GateVerdict,
            row.GateVerdict == UntestableVerdict,
            row.CueCount,
            row.CharCount);
    }

    private static async Task<GateVerdict> ApplyGateAndStoreAsync(
        ScribeSet<TrackEntity> tracks,
        TrackEntity? row,
        string mediaHash,
        int subPos,
        string? expectedLanguage,
        string? srtText,
        long? runtimeTicks,
        bool isEpisode,
        PluginConfiguration config,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(srtText))
        {
            return await StoreUntestableAsync(tracks, row, mediaHash, subPos, expectedLanguage, ct)
                .ConfigureAwait(false);
        }

        string? language = !string.IsNullOrWhiteSpace(expectedLanguage)
            ? expectedLanguage
            : (row?.Language ?? string.Empty);
        if (string.IsNullOrWhiteSpace(language))
        {
            language = null;
        }

        string? failReason = QaGates.DownloadGateFailure(
            srtText,
            language,
            runtimeTicks,
            isEpisode,
            config,
            out _);

        row = EnsureRow(row, mediaHash, subPos, language);
        bool passes = failReason == null;
        row.GateVerdict = passes ? OkVerdict : failReason;
        row.GateMeasuredAt = DateTime.UtcNow;
        row.CueCount = QaGates.ParseSrt(srtText)?.CueCount;
        row.CharCount = srtText.Length;
        row.LastSeen = DateTime.UtcNow;

        tracks.Upsert(row);

        return new GateVerdict(passes, failReason, false, row.CueCount, row.CharCount);
    }

    private static async Task<GateVerdict> StoreUntestableAsync(
        ScribeSet<TrackEntity> tracks,
        TrackEntity? row,
        string mediaHash,
        int subPos,
        string? expectedLanguage,
        CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        row = EnsureRow(row, mediaHash, subPos, expectedLanguage);
        row.GateVerdict = UntestableVerdict;
        row.GateMeasuredAt = DateTime.UtcNow;
        row.CueCount = null;
        row.CharCount = null;
        row.LastSeen = DateTime.UtcNow;

        tracks.Upsert(row);
        return new GateVerdict(false, UntestableVerdict, true, null, null);
    }

    private static TrackEntity EnsureRow(TrackEntity? row, string mediaHash, int subPos, string? language)
    {
        if (row != null)
        {
            return row;
        }

        return new TrackEntity
        {
            MediaHash = mediaHash,
            SubPos = subPos,
            Language = language ?? string.Empty,
            Created = DateTime.UtcNow,
            LastSeen = DateTime.UtcNow,
        };
    }

    private static bool LanguageMatches(string stored, string? expected)
    {
        if (string.IsNullOrWhiteSpace(expected))
        {
            return true; // no expectation: any stored language is acceptable
        }

        return string.Equals(stored, expected, StringComparison.OrdinalIgnoreCase)
            || QaGates.IsFamilyMatch(stored, expected);
    }

    private static async Task<string?> ExtractSingleAsync(
        string mediaPath,
        int subPos,
        string? ffmpegPath,
        ILogger? logger,
        CancellationToken ct,
        string? itemId,
        ArchiveDiskCache? trackCache)
    {
        if (ExtractedTrackStore.TryGet(trackCache, itemId, mediaPath, subPos, out string? cached)
            && !string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }

        string?[] all = await EmbeddedSubtitleReference.ReadAllSubtitlesAsync(
                ffmpegPath,
                mediaPath,
                logger,
                ct,
                itemId,
                trackCache)
            .ConfigureAwait(false);

        if (subPos >= 0 && subPos < all.Length)
        {
            return all[subPos];
        }

        return null;
    }
}
