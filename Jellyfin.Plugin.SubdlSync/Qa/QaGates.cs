// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version.
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.
using System;
using System.Collections.Frozen;
using System.Linq;
using System.Collections.Generic;
using System.Text.RegularExpressions;

using Jellyfin.Plugin.SubScribe.Language;

namespace Jellyfin.Plugin.SubScribe.Qa;

/// <summary>
/// QA gates for the upload pipeline (B2, UP-12–M16). Pure static logic — no I/O,
/// easily unit-testable. NOTE: the release-aware duplicate match (TM-08) is no
/// longer called from the pipeline (UP-40 removed the pre-check); ReleaseMatches
/// is retained for the QA unit tests.
/// </summary>
public static class QaGates
{
    /// <summary>
    /// Parsed SRT cue statistics — the shared basis for UP-12 (validity),
    /// UP-12 (sync plausibility) and UP-12 (minimum size/cue count).
    /// </summary>
    public sealed class SrtStats
    {
        /// <summary>Number of cues found.</summary>
        public int CueCount;

        /// <summary>First cue start in ms (-1 when no cues).</summary>
        public long FirstStartMs = -1;

        /// <summary>Last cue end in ms (-1 when no cues).</summary>
        public long LastEndMs = -1;

        /// <summary>True when cue starts are non-decreasing (overlapping cues are legal SRT).</summary>
        public bool Monotonic = true;

        /// <summary>Shortest cue duration in ms (long.MaxValue when no cues).</summary>
        public long MinCueMs = long.MaxValue;

        /// <summary>Longest cue duration in ms.</summary>
        public long MaxCueMs;

    }

    /// <summary>
    /// SR-25 (operator instruction 01.12.2026: "only remove tvst and mst banners. Maybe not
    /// quite such strict criteria"): the banner line of the aggregator pages is recognised by its
    /// host name in the text alone. Number and time line are NOT checked — both
    /// sites write them irregularly anyway (`00:00:0,500 --> 00:00:2,00`, single-digit seconds), so they are
    /// useless as a condition. Measured 01.12.2026: tvst `www.tvsubtitles.net`, moviesubtitles.org
    /// `www.moviesubtitles.org` — exactly one such line per file, as the last block.
    /// <para>
    /// tvst banners"): addic7ed.com stands as the third host on the list. Measured
    /// 02.12.2026 on 31 stored subtitles from opensubtitles.com: exactly one carried such a
    /// line (`Se7enOfNin9 for addic7ed.com`, The Hunting Party S02E06). It is recognised like the
    /// others by the host name — the line is a credit, not dialogue, and it got through
    /// because opensubtitles.com never stood on the list.
    /// </para>
    /// <para>
    /// SR-25 (operator instruction 08.12.2026: "Then add f2m to the banner list"): f2m.top stands as the
    /// fourth host on the list. Measured 08.12.2026 on the test corpus of subf2m.co: 4 of 329 files
    /// carried the line `<font color=#ff0000>[ wWw.F2M.Top ]</font>`, plus individual credits with a
    /// donation link. The host stands as an expression with a dot (`f2m\.top`), because otherwise the dot would be
    /// any character.
    /// </para>
    /// </summary>
    private static readonly string[] SiteBannerHosts =
        { "tvsubtitles.net", "moviesubtitles.org", "addic7ed.com", @"f2m\.top" };

    /// <summary>
    /// SR-25 (operator instruction 02.12.2026: "Please write the banners externally into a json with
    /// regexes that are to be removed from subs" and "banner lines editable under expert gui download from the
    /// gui"): the list is a setting, no longer code. Only the
    /// DEFAULT stands here — it applies as long as the setting is empty, and it is what a freshly
    /// installed plugin removes.
    /// </summary>
    public static IReadOnlyList<string> DefaultBannerHosts => SiteBannerHosts;

    /// <summary>SR-25: the default as compiled expressions (once per process).</summary>
    private static readonly Regex[] DefaultBannerRegex = CompileBannerPatterns(SiteBannerHosts)!;

    /// <summary>
    /// SR-25: turns a list of patterns into compiled expressions. A pattern without
    /// regex metacharacters is a substring comparison — that is the case of the three hosts.
    /// An unusable pattern is discarded ON ITS OWN, not the whole list: a typo in
    /// line 3 must not mean that lines 1 and 2 stop matching.
    /// </summary>
    /// <param name="patterns">Patterns, one per line.</param>
    /// <returns>The usable expressions; empty when none is left.</returns>
    public static Regex[]? CompileBannerPatterns(IEnumerable<string>? patterns)
    {
        if (patterns is null)
        {
            return null;
        }

        var list = new List<Regex>();
        foreach (string row in patterns)
        {
            string m = (row ?? string.Empty).Trim();
            if (m.Length == 0)
            {
                continue;
            }

            try
            {
                list.Add(new Regex(m, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(250)));
            }
            catch (ArgumentException)
            {
                // unusable pattern: skip it. The caller reports it once.
            }
        }

        return list.ToArray();
    }

    /// <summary>SR-25: the default as expressions.</summary>
    public static IReadOnlyList<Regex> DefaultBannerPatterns => DefaultBannerRegex;

    private static readonly Regex DayRegex = new(@"<[^>]*>|\{[^}]*\}|\[[^\]]*\]", RegexOptions.Compiled);

    private static readonly Regex CueRegex = new(@"(\d{2}):(\d{2}):(\d{2})[,.](\d{3})\s*-->\s*(\d{2}):(\d{2}):(\d{2})[,.](\d{3})", RegexOptions.Compiled);

    /// <summary>
    /// UP-12 basis: parses all cues and computes statistics. Returns null only when
    /// the content contains no cue timing at all.
    /// </summary>
    /// <param name="content">SRT text.</param>
    /// <returns>Cue statistics, or null when no timing line matched.</returns>
    public static SrtStats? ParseSrt(string content)
    {
        var stats = new SrtStats();
        long lastStart = -1;
        bool any = false;
        foreach (Match m in CueRegex.Matches(content))
        {
            any = true;
            long start = ToMs(m, 1);
            long end = ToMs(m, 5);
            stats.CueCount++;
            if (stats.FirstStartMs < 0)
            {
                stats.FirstStartMs = start;
            }

            if (lastStart >= 0 && start < lastStart)
            {
                stats.Monotonic = false; // UP-12: timestamps must grow monotonically
            }

            lastStart = start;
            long dur = end - start;
            stats.MinCueMs = Math.Min(stats.MinCueMs, dur);
            stats.MaxCueMs = Math.Max(stats.MaxCueMs, dur);
            stats.LastEndMs = Math.Max(stats.LastEndMs, end);
        }

        return any ? stats : null;
    }

    /// <summary>
    /// SR-25: is this cue text an advertising/banner line? The check runs on the text without markup.
    /// </summary>
    /// <param name="text">The text of the cue.</param>
    /// <returns>True when it carries a URL token.</returns>
    public static bool IsBannerCue(string? text) => IsBannerCue(text, DefaultBannerRegex);

    /// <summary>
    /// SR-25: the same question with a pattern list supplied from outside (setting).
    /// </summary>
    /// <param name="text">The text of the cue.</param>
    /// <param name="patterns">The compiled patterns.</param>
    /// <returns>True when one of the patterns matches the text without markup.</returns>
    public static bool IsBannerCue(string? text, IEnumerable<Regex> patterns)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        // SR-25: both the cleaned AND the raw text are checked. The banner line of f2m.top stands
        // entirely in markup (`<font …>[ wWw.F2M.Top ]</font>`); the cleanup takes the `[…]`
        // away with it, after which only whitespace is left — a pattern on the host would NEVER have matched
        // there and would be a dead entry in the list. Measured 08.12.2026 on the real line.
        string clear = DayRegex.Replace(text, " ");
        foreach (Regex printout in patterns)
        {
            if (printout.IsMatch(clear) || printout.IsMatch(text))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// SR-25: remove the advertising/banner lines from an SRT and renumber the counters. What
    /// is left is the dialogue; the file otherwise stays unchanged.
    /// </summary>
    /// <param name="content">The SRT as text.</param>
    /// <returns>The cleaned text and the number of removed blocks.</returns>
    public static (string Content, int Removed) StripBanners(string content)
        => StripBanners(content, DefaultBannerRegex);

    /// <summary>
    /// SR-25: the same cleanup with a pattern list supplied from outside (setting).
    /// </summary>
    /// <param name="content">The SRT as text.</param>
    /// <param name="patterns">The compiled patterns.</param>
    /// <returns>The cleaned text and the number of removed blocks.</returns>
    public static (string Content, int Removed) StripBanners(string content, IEnumerable<Regex> patterns)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return (content ?? string.Empty, 0);
        }

        string[] blocks = Regex.Split(content.Replace("\r\n", "\n", StringComparison.Ordinal), @"\n\s*\n");
        var keep = new List<string>(blocks.Length);
        int removed = 0;
        foreach (string block in blocks)
        {
            if (string.IsNullOrWhiteSpace(block))
            {
                continue;
            }

            string[] rows = block.Split('\n');
            int time = Array.FindIndex(rows, z => z.Contains("-->", StringComparison.Ordinal));
            if (time >= 0 && IsBannerCue(string.Join("\n", rows.Skip(time + 1)), patterns))
            {
                removed++;
                continue;
            }

            keep.Add(block);
        }

        if (removed == 0)
        {
            return (content, 0);
        }

        var fresh = new System.Text.StringBuilder(content.Length);
        for (int i = 0; i < keep.Count; i++)
        {
            string block = keep[i];
            string[] rows = block.Split('\n');
            int time = Array.FindIndex(rows, z => z.Contains("-->", StringComparison.Ordinal));
            if (time > 0)
            {
                rows[time - 1] = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            else if (time == 0)
            {
                rows = new[] { (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) }
                    .Concat(rows).ToArray();
            }

            fresh.Append(string.Join("\n", rows));
            fresh.Append("\n\n");
        }

        return (fresh.ToString().TrimEnd() + "\n", removed);
    }

    private static long ToMs(Match m, int offset) =>
        (long.Parse(m.Groups[offset].Value, System.Globalization.CultureInfo.InvariantCulture) * 3600
         + long.Parse(m.Groups[offset + 1].Value, System.Globalization.CultureInfo.InvariantCulture) * 60
         + long.Parse(m.Groups[offset + 2].Value, System.Globalization.CultureInfo.InvariantCulture)) * 1000
        + long.Parse(m.Groups[offset + 3].Value, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// (user decision 10.09.2026): language detection via the LanguageDetection
    /// NuGet (Cybozu n-gram port, Apache-2.0, offline) — replaces the hand-rolled
    /// Unicode-block + Latin stopword scan that produced 18/19 false positives on
    /// real-world tracks (TR→NL, DA→DE, FI→NL; verified against the detector's
    /// langdetect on the same corpus: langdetect 18/19 correct vs. stopwords 18/19 wrong).
    /// Deterministic: fixed seed, mirroring langdetect's DetectorFactory.seed = 0.
    /// Returns null when no confident verdict is possible — gate stays silent.
    /// </summary>
    /// <param name="content">Subtitle text.</param>
    /// <returns>The house form of the detected language (ISO 639-2/T, e.g. "DEU", "ENG"), or null
    /// when undetectable. UP-10: the library speaks ISO 639-1 and nothing else, so its answer is
    /// translated at this seam before any consumer compares it.</returns>
    /// <summary>UP-46: one detector for the whole process — the model costs around 45 MB.</summary>
    private static readonly object DetectorGate = new();
    private static global::LanguageDetection.LanguageDetector? _detector;

    /// <summary>
    /// UP-46: releases the model at the end of the run. One detector costs around 45 MB; keeping it until the
    /// next restart would be cheaper than one build per check, but still 45 MB
    /// that no run needs. The next run builds it once anew.
    /// </summary>
    public static void ReleaseDetector()
    {
        lock (DetectorGate)
        {
            _detector = null;
        }
    }

    private static global::LanguageDetection.LanguageDetector Detector()
    {
        if (_detector is { } isPresent)
        {
            return isPresent;
        }

        var builtDetector = new global::LanguageDetection.LanguageDetector
        {
            RandomSeed = 0, // deterministic — same text always same verdict
        };
        builtDetector.AddAllLanguages();
        _detector = builtDetector;
        return builtDetector;
    }

    public static string? DetectLanguage(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        try
        {
            // UP-46: the detector is built ONCE. Before, a new LanguageDetector together with AddAllLanguages()
            // arose here on every call — that loaded the whole CLD2 model each time.
            // Measured on 17.12.2026: 44,6 MB per member, 13 members = 580 MB per season pack.
            string detected;
            lock (DetectorGate)
            {
                detected = Detector().Detect(content);
            }

            if (string.IsNullOrEmpty(detected))
            {
                return null;
            }

            string upper = detected.ToUpperInvariant();

            // Normalize the few multi-variant codes the stream tags use as a single family:
            // pt-pt/pt-br both compare against PT-tagged streams; zh-cn/zh-tw → ZH.
            if (upper.StartsWith("PT", StringComparison.Ordinal)) { upper = "PT"; }
            else if (upper.StartsWith("ZH", StringComparison.Ordinal)) { upper = "ZH"; }

            // UP-10: the library answers in ISO 639-1 ("DE", "SV"); the house speaks ISO 639-2/T
            // ("DEU", "SWE"). Translating HERE is what keeps every comparison downstream true — the
            // pack join, the single upload's file name, the download gate, untagged tracks and loose
            // sidecars all read one form. An unknown code comes back upper-cased, never invented.
            return LanguageMapper.Canonical(upper);
        }
        catch
        {
            return null; // no confident verdict — gate stays silent (fail-open)
        }
    }

    /// <summary>
    /// (user decision 10.09.2026): family exceptions for the UP-11 language gate.
    /// Some stream-tag languages are either (a) so close to a relative that the CLD2
    /// detector legitimately lands on the relative, or (b) not supported by CLD2 at
    /// all, so the content is FORCED to be attributed to some neighbouring language —
    /// in both cases a "mismatch" verdict would reject perfectly fine subtitles.
    /// A reject now requires the detected language to lie OUTSIDE the family.
    /// Live cases that motivated this (registry 10.09.2026): MS->ID (Bahasa pair,
    /// 17×), CA->ES / GL->ES (Iberian neighbours), EU->ID (CLD2 has no Basque).
    /// Deliberately NOT included: main languages (DE/EN/NL/FR/IT/ES/PT/RU/PL...) —
    /// real mismatches there stay rejects.
    /// </summary>
    private static readonly FrozenDictionary<string, string[]> LangFamilyMap = new Dictionary<string, string[]>
    {
        // UP-10: keys and values speak ISO 639-2/T like every other table in the house. Before
        // 12.3.8.92 they were two-letter codes while the tag was three — the exception never fired,
        // and every tagged track looked like a mismatch.
        // The detector cannot emit these at all — accept the neighbouring attribution:
        ["MSA"] = new[] { "IND" },                          // Malay ≈ Indonesian (Bahasa family)
        ["EUS"] = new[] { "SPA", "POR", "FRA", "IND", "ITA" }, // Basque unsupported by the detector
        ["GLG"] = new[] { "SPA", "POR" },                   // Galician unsupported by the detector
        // Genuine close relatives the detector mixes up:
        ["CAT"] = new[] { "SPA", "POR", "ITA", "FRA" },     // Catalan vs Iberian neighbours
        ["DAN"] = new[] { "NOR", "SWE" },                   // Scandinavian congruence
        ["NOR"] = new[] { "DAN", "SWE" },
        ["SWE"] = new[] { "DAN", "NOR" },
        ["HRV"] = new[] { "SRP", "BOS", "SLV" },            // Serbo-Croatian cluster
        ["SRP"] = new[] { "HRV", "BOS", "SLV" },
        ["BOS"] = new[] { "HRV", "SRP", "SLV" },
        ["SLV"] = new[] { "HRV", "SRP", "BOS" },
        ["CES"] = new[] { "SLK" },                          // Czech vs Slovak
        ["SLK"] = new[] { "CES" },
        ["IND"] = new[] { "MSA" },
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// UP-11: the language a subtitle must be uploaded under when the stream tag does not match the text.
    /// Returns the detected language when the content clearly speaks another language than
    /// the tag claims, and null when the tag holds (or when there is no confident verdict —
    /// the gate stays fail-open, as it always did).
    /// </summary>
    /// <param name="tag">The language tag the container gave the stream.</param>
    /// <param name="content">The subtitle text.</param>
    /// <returns>Replacement language, or null when the tag stands.</returns>
    public static string? CorrectedLanguage(string dayName, string content)
    {
        string? detected = DetectLanguage(content);
        if (detected == null || IsFamilyMatch(dayName, detected))
        {
            return null;
        }

        return detected;
    }

    /// <summary>True when <paramref name="detected"/> is an accepted relative
    /// of the tagged <paramref name="lang"/> (or identical).</summary>
    public static bool IsFamilyMatch(string lang, string detected)
    {
        // UP-10: both sides are translated before they are compared. A caller may still hand in a
        // two-letter tag or a library code; without this the comparison is false and silent.
        string? left = LanguageMapper.Canonical(lang);
        string? right = LanguageMapper.Canonical(detected);
        if (left == null || right == null)
        {
            return false;
        }

        if (string.Equals(left, right, StringComparison.Ordinal))
        {
            return true;
        }

        return LangFamilyMap.TryGetValue(left, out var fam)
            && fam.Contains(right, StringComparer.Ordinal);
    }

    /// <summary>
    /// TM-08: does an existing SubDL candidate match our own release? Same group tag
    /// plus sufficient token overlap (same fuzzy logic as the download score, DL-03).
    /// A different release (different cut, group or tokens) is NOT a duplicate.
    /// </summary>
    /// <param name="candidateRelease">Release name of the existing SubDL sub.</param>
    /// <param name="ownRelease">Release name of our media file.</param>
    /// <returns>True when both describe the same release.</returns>
    public static bool ReleaseMatches(string candidateRelease, string ownRelease)
    {
        if (string.IsNullOrEmpty(candidateRelease) || string.IsNullOrEmpty(ownRelease))
        {
            return false;
        }

        var candTokens = Tokenize(candidateRelease);
        var ownTokens = Tokenize(ownRelease);
        if (ownTokens.Count == 0)
        {
            return false;
        }

        int overlap = 0;
        foreach (var t in ownTokens)
        {
            if (candTokens.Contains(t))
            {
                overlap++;
            }
        }

        double overlapPct = (double)overlap / ownTokens.Count;

        string? candGroup = candidateRelease.Contains('-', StringComparison.Ordinal) ? candidateRelease.Split('-')[^1].Trim() : null;
        string? ownGroup = ownRelease.Contains('-', StringComparison.Ordinal) ? ownRelease.Split('-')[^1].Trim() : null;
        if (candGroup != null && ownGroup != null)
        {
            // same group tag AND most tokens shared → same release
            return string.Equals(candGroup, ownGroup, StringComparison.OrdinalIgnoreCase) && overlapPct >= 0.6;
        }

        // one side has no group tag — require near-identical names instead
        return overlapPct >= 0.9;
    }

    /// <summary>Splits a release name into comparison tokens (DL-03 logic).</summary>
    public static HashSet<string> Tokenize(string s) =>
        new(s.Split(new[] { '.', '_', ' ', '-' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// DL-26 (operator order 02.01.2027): shared download-gate chain for both fetched candidates
    /// and embedded text tracks. Reuses the same thresholds and switches (QaDownloadMinCues,
    /// QaDownloadVerifyLanguage, DownloadRuntimeToleranceSharePercent) in both directions.
    /// Returns null when the subtitle passes; a short reason string when it fails.
    /// </summary>
    /// <param name="srtText">Decoded SRT text.</param>
    /// <param name="language">Expected language (ISO 639-2/T or 639-1), or null to skip language check.</param>
    /// <param name="runtimeTicks">Optional media runtime; when null or zero, the runtime check is skipped.</param>
    /// <param name="isEpisode">True for episodes, false for films; drives the runtime floor.</param>
    /// <param name="config">Configuration that carries the gate switches and tolerance.</param>
    /// <param name="stats">Cue statistics computed from the text.</param>
    /// <returns>Null on pass, otherwise a short reason token for logging.</returns>
    public static string? DownloadGateFailure(
        string srtText,
        string? language,
        long? runtimeTicks,
        bool isEpisode,
        Configuration.PluginConfiguration config,
        out SrtStats? stats)
    {
        stats = ParseSrt(srtText);

        if (config.QaDownloadVerifyLanguage
            && !string.IsNullOrWhiteSpace(language))
        {
            string? detected = DetectLanguage(srtText);
            if (detected != null
                && !IsFamilyMatch(language, detected))
            {
                return "language (" + detected + ")";
            }
        }

        bool structureOk = stats != null
            && stats.Monotonic
            && stats.MinCueMs > 100
            && stats.MaxCueMs < 600_000;
        if (!structureOk)
        {
            return "structure (no valid cues / non-monotonic / implausible duration)";
        }

        if (config.QaDownloadMinCues && (stats == null || stats.CueCount < 30))
        {
            return "min-cues (" + (stats?.CueCount ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture) + ")";
        }

        if (runtimeTicks is { } ticks && ticks > 0)
        {
            string? runtimeReason = RuntimeFailure(srtText, ticks, isEpisode, config.DownloadRuntimeToleranceSharePercent);
            if (runtimeReason != null)
            {
                return "runtime (" + runtimeReason + ")";
            }
        }

        return null;
    }

    private static string? RuntimeFailure(string srtText, long runtimeTicks, bool isEpisode, int sharePercent)
    {
        var stats = ParseSrt(srtText);
        if (stats == null || stats.FirstStartMs < 0 || stats.LastEndMs <= stats.FirstStartMs)
        {
            return null;
        }

        long spanSec = (stats.LastEndMs - stats.FirstStartMs) / 1000;
        long runtimeSec = runtimeTicks / TimeSpan.TicksPerSecond;
        int floorSec = RuntimeWindow.FloorFor(isEpisode);
        if (!RuntimeWindow.Covers(spanSec, runtimeSec, floorSec, sharePercent))
        {
            long tol = RuntimeWindow.ToleranceSeconds(floorSec, runtimeSec, sharePercent);
            return $"span {spanSec}s vs runtime {runtimeSec}s (tolerance ±{tol}s)";
        }

        return null;
    }
}