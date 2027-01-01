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
//
// SR-26: a downloaded file is brought into the ONE form the rest of the run speaks — SRT.
//
// WHY THIS EXISTS AT ALL. Every gate behind the fetch works on SRT text: the structure check
// (`hh:mm:ss,mmm --> hh:mm:ss,mmm`), the cue minimum, the runtime window, the language verdict,
// the banner filter, the audio fit. A file in another container therefore does not fail a check —
// it fails ALL of them, and the log says "structure (no valid cues / non-monotonic / implausible
// duration)", which reads like a broken file instead of a different format. Measured 09.12.2026:
// a German season pack delivered as Advanced SubStation Alpha (8 of 8 files) lost the whole season;
// two single ASS uploads of `stranger.things.s01e02.720p.webrip.hevc.x265.rmteam` were rejected the
// same way, while their timings were perfect (818 cues, 1.0–5.0 s per cue).
//
// WHAT IS CONVERTED, and what is deliberately NOT:
//   SRT            unchanged — the run speaks it already.
//   ASS / SSA      read from `[Events]`, `Format:` decides the field order (`Start,End,Text` is the
//                  common one, not the only one), times are CENTISECONDS (`h:mm:ss.cc`), inline
//                  `{...}` overrides are dropped, `\N`/`\n` become line breaks, `\h` a space.
//                  Overlaps are TRUNCATED at the next start, never merged: merging produced 43 s
//                  cues on the measured files, truncation keeps the longest at 14 s.
//   MicroDVD       `{start}{end}text` counts FRAMES, so the frame rate decides every timestamp.
//                  It is taken from the header line (`{1}{1}25.0`) or from the file name
//                  (`..._23.976fps.sub`). Without that evidence nothing is converted: a guessed
//                  rate would move the whole file by minutes and still pass a ±240 s window by
//                  luck — measured on `Matrix-ru2.sub`, where 23.976/25/29.97 put the end at
//                  1:00:10, 0:57:42 and 0:48:08.
//   WebVTT         `WEBVTT` header, `hh:mm:ss.mmm` and short `mm:ss.mmm` stamps, cue settings and
//                  `<...>` markup dropped, `NOTE`/`STYLE`/`REGION` blocks skipped.
//
// NOT converted on purpose: VobSub (`.idx`/`.sub` as images) — no text to read, OCR is a different
// task; SAMI/TTML/YouTube-XML are not served by any attached source (measured over 98 files in 17
// scripts) and stay unknown rather than half-parsed.
//
// PRIOR ART. The format table was written here from the observed files; the layout of the parsers
// follows the one AlexPoint/SubtitlesParser (MIT) uses for the same formats, which was read as a
// template. No code was copied, and nothing of it is linked — see `licenses/THIRD-PARTY.txt`.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.SubScribe.Qa;

/// <summary>The containers the sources actually deliver (SR-26).</summary>
public enum SubtitleFormat
{
    /// <summary>SubRip — what the rest of the run speaks.</summary>
    Srt,

    /// <summary>Advanced SubStation Alpha / SubStation Alpha (`[Script Info]`, `[Events]`).</summary>
    SubStationAlpha,

    /// <summary>MicroDVD — frame numbers, useless without a frame rate.</summary>
    MicroDvd,

    /// <summary>WebVTT.</summary>
    WebVtt,

    /// <summary>Anything else, including image formats — left alone.</summary>
    Unknown,
}

/// <summary>Sniffs the container of a decoded subtitle and converts it to SRT (SR-26).</summary>
public static class SubtitleFormats
{
    private static readonly Regex MicroDvdLine = new(@"^\{(\d+)\}\{(\d+)\}(.*)$", RegexOptions.Compiled);
    private static readonly Regex AssTime = new(@"^(\d+):(\d{2}):(\d{2})[.:](\d{2})$", RegexOptions.Compiled);
    private static readonly Regex VttLong = new(@"^(\d{2}):(\d{2}):(\d{2})[,.](\d{3})$", RegexOptions.Compiled);
    private static readonly Regex VttShort = new(@"^(\d{2}):(\d{2})[,.](\d{3})$", RegexOptions.Compiled);
    private static readonly Regex SrtStamp = new(@"\d{2}:\d{2}:\d{2}[,.]\d{3}\s*-->", RegexOptions.Compiled);
    private static readonly Regex Override = new(@"\{[^}]*\}", RegexOptions.Compiled);
    private static readonly Regex HtmlDay = new(@"</?[a-zA-Z][^>]*>", RegexOptions.Compiled);
    private static readonly Regex FpsInName = new(@"(\d{2}[.,]\d{3}|\d{2})\s*fps", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Which container the text is in.</summary>
    /// <param name="text">The decoded subtitle text.</param>
    /// <returns>The container.</returns>
    public static SubtitleFormat Sniff(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return SubtitleFormat.Unknown;
        }

        string headerValue = text.TrimStart('\uFEFF', '\r', '\n', ' ', '\t');
        if (headerValue.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
        {
            return SubtitleFormat.WebVtt;
        }

        string probe = text.Length > 4000 ? text[..4000] : text;
        if (probe.Contains("[Script Info]", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("ScriptType:", StringComparison.OrdinalIgnoreCase))
        {
            return SubtitleFormat.SubStationAlpha;
        }

        if (SrtStamp.IsMatch(probe))
        {
            return SubtitleFormat.Srt;
        }

        foreach (string row in headerValue.Split('\n', '\r').Take(12))
        {
            if (MicroDvdLine.IsMatch(row.Trim()))
            {
                return SubtitleFormat.MicroDvd;
            }
        }

        return SubtitleFormat.Unknown;
    }

    /// <summary>
    /// Converts a foreign container to SRT. Returns false when the text is already SRT, when the
    /// container is unknown, or when the evidence for a correct conversion is missing (MicroDVD
    /// without a frame rate).
    /// </summary>
    /// <param name="text">The decoded subtitle text.</param>
    /// <param name="fileNameHint">The file name, used for the frame rate of MicroDVD.</param>
    /// <param name="srt">The converted SRT text.</param>
    /// <param name="inCues">Cues the source declared.</param>
    /// <param name="outCues">Cues that made it into the SRT.</param>
    /// <returns>True when the text was converted.</returns>
    public static bool TryConvert(string text, string? fileNameHint, out string srt, out int inCues, out int outCues)
    {
        srt = text;
        inCues = 0;
        outCues = 0;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        switch (Sniff(text))
        {
            case SubtitleFormat.SubStationAlpha:
                return ConvertSubStationAlpha(text, out srt, out inCues, out outCues);

            case SubtitleFormat.MicroDvd:
                return ConvertMicroDvd(text, fileNameHint, out srt, out inCues, out outCues);

            case SubtitleFormat.WebVtt:
                return ConvertWebVtt(text, out srt, out inCues, out outCues);

            default:
                return false;
        }
    }

    /// <summary>The frame rate a MicroDVD file declares, or 0 when it declares none.</summary>
    /// <param name="text">The MicroDVD text.</param>
    /// <param name="fileNameHint">The file name.</param>
    /// <returns>Frames per second, or 0.</returns>
    public static double FrameRateOf(string text, string? fileNameHint)
    {
        foreach (string row in text.Split('\n').Take(3))
        {
            Match m = MicroDvdLine.Match(row.Trim());
            if (m.Success && m.Groups[1].Value == "1" && m.Groups[2].Value == "1")
            {
                if (double.TryParse(m.Groups[3].Value.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double fps)
                    && fps is > 1 and < 121)
                {
                    return fps;
                }
            }
        }

        if (!string.IsNullOrEmpty(fileNameHint))
        {
            Match m = FpsInName.Match(fileNameHint);
            if (m.Success
                && double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double fps)
                && fps is > 1 and < 121)
            {
                return fps;
            }
        }

        return 0;
    }

    private static bool ConvertSubStationAlpha(string text, out string srt, out int inCues, out int outCues)
    {
        srt = text;
        inCues = 0;
        outCues = 0;

        var fields = new List<string>();
        var hit = new List<(long Start, long EndTicks, string Text)>();
        bool inEvents = false;

        foreach (string rohzeile in text.Split('\n'))
        {
            string row = rohzeile.Trim().TrimEnd('\r');
            if (row.StartsWith('['))
            {
                inEvents = row.StartsWith("[Events]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inEvents)
            {
                continue;
            }

            if (row.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
            {
                fields = row[7..].Split(',').Select(f => f.Trim().ToLowerInvariant()).ToList();
                continue;
            }

            if (!row.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase) || fields.Count == 0)
            {
                continue;
            }

            inCues++;
            string[] parts = row[9..].Split(',', fields.Count);
            if (parts.Length < fields.Count)
            {
                continue;
            }

            int iStart = fields.IndexOf("start");
            int iEnd = fields.IndexOf("end");
            int iText = fields.IndexOf("text");
            if (iStart < 0 || iEnd < 0 || iText < 0)
            {
                continue;
            }

            long start = AssToMs(parts[iStart]);
            long endTicks = AssToMs(parts[iEnd]);
            if (start < 0 || endTicks <= start)
            {
                continue;
            }

            string content = Override.Replace(parts[iText], string.Empty)
                .Replace("\\N", "\n", StringComparison.Ordinal)
                .Replace("\\n", "\n", StringComparison.Ordinal)
                .Replace("\\h", " ", StringComparison.Ordinal);
            content = string.Join("\n", content.Split('\n').Select(z => z.Trim()).Where(z => z.Length > 0));
            if (content.Length == 0)
            {
                continue;
            }

            hit.Add((start, endTicks, content));
        }

        srt = BuildSrt(hit, out outCues);
        return outCues > 0;
    }

    private static bool ConvertMicroDvd(string text, string? fileNameHint, out string srt, out int inCues, out int outCues)
    {
        srt = text;
        inCues = 0;
        outCues = 0;

        double fps = FrameRateOf(text, fileNameHint);
        if (fps <= 0)
        {
            // Without a frame rate the frames are not times. Guessing would be worse than refusing.
            return false;
        }

        var hit = new List<(long Start, long EndTicks, string Text)>();
        foreach (string rohzeile in text.Split('\n'))
        {
            string row = rohzeile.Trim().TrimEnd('\r');
            Match m = MicroDvdLine.Match(row);
            if (!m.Success)
            {
                continue;
            }

            inCues++;
            long a = (long)Math.Round(long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 1000.0 / fps);
            long b = (long)Math.Round(long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) * 1000.0 / fps);
            if (b <= a)
            {
                continue;
            }

            string content = Override.Replace(m.Groups[3].Value, string.Empty).Replace('|', '\n');
            content = string.Join("\n", content.Split('\n').Select(z => z.Trim()).Where(z => z.Length > 0));
            if (content.Length == 0)
            {
                continue;
            }

            hit.Add((a, b, content));
        }

        srt = BuildSrt(hit, out outCues);
        return outCues > 0;
    }

    private static bool ConvertWebVtt(string text, out string srt, out int inCues, out int outCues)
    {
        srt = text;
        inCues = 0;
        outCues = 0;

        var hit = new List<(long Start, long EndTicks, string Text)>();
        string[] rows = text.Split('\n').Select(z => z.TrimEnd('\r')).ToArray();
        for (int i = 0; i < rows.Length; i++)
        {
            string row = rows[i].Trim();
            if (row.StartsWith("NOTE", StringComparison.OrdinalIgnoreCase)
                || row.StartsWith("STYLE", StringComparison.OrdinalIgnoreCase)
                || row.StartsWith("REGION", StringComparison.OrdinalIgnoreCase))
            {
                // skip the block until an empty line comes.
                while (i + 1 < rows.Length && rows[i + 1].Trim().Length > 0)
                {
                    i++;
                }

                continue;
            }

            int pfeil = row.IndexOf("-->", StringComparison.Ordinal);
            if (pfeil < 0)
            {
                continue;
            }

            inCues++;
            string left = row[..pfeil].Trim();
            string right = row[(pfeil + 3)..].Trim().Split(' ', 2)[0];
            long start = VttToMs(left);
            long endTicks = VttToMs(right);
            if (start < 0 || endTicks <= start)
            {
                continue;
            }

            var textRows = new List<string>();
            while (i + 1 < rows.Length && rows[i + 1].Trim().Length > 0)
            {
                i++;
                string t = HtmlDay.Replace(rows[i].Trim(), string.Empty);
                if (t.Length > 0)
                {
                    textRows.Add(t);
                }
            }

            if (textRows.Count == 0)
            {
                continue;
            }

            hit.Add((start, endTicks, string.Join("\n", textRows)));
        }

        srt = BuildSrt(hit, out outCues);
        return outCues > 0;
    }

    /// <summary>
    /// Writes SRT and settles overlaps. Two lines on screen at once are legal in ASS and in VTT,
    /// impossible in SRT: the earlier cue is cut at the start of the next one. Merging instead
    /// glues a whole dialogue block into one cue — measured 43 s on the probe files.
    /// </summary>
    private static string BuildSrt(List<(long Start, long EndTicks, string Text)> hit, out int outCues)
    {
        outCues = 0;
        if (hit.Count == 0)
        {
            return string.Empty;
        }

        var sortiert = hit.OrderBy(t => t.Start).ThenByDescending(t => t.EndTicks).ToList();
        var fertig = new List<(long Start, long EndTicks, string Text)>();
        foreach (var (start, endTicks, content) in sortiert)
        {
            if (fertig.Count > 0 && start < fertig[^1].EndTicks)
            {
                fertig[^1] = (fertig[^1].Start, start, fertig[^1].Text);
            }

            fertig.Add((start, endTicks, content));
        }

        var sb = new StringBuilder();
        int number = 0;
        foreach (var (start, endTicks, content) in fertig)
        {
            if (endTicks <= start)
            {
                // A cue that the overlap pressed to zero is not a cue.
                continue;
            }

            number++;
            sb.Append(number.ToString(CultureInfo.InvariantCulture)).Append('\n')
              .Append(Stamp(start)).Append(" --> ").Append(Stamp(endTicks)).Append('\n')
              .Append(content).Append('\n').Append('\n');
        }

        outCues = number;
        return sb.ToString().TrimEnd();
    }

    private static long AssToMs(string value)
    {
        Match m = AssTime.Match(value.Trim());
        if (!m.Success)
        {
            return -1;
        }

        long h = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        long mi = long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        long s = long.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        long cs = long.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
        return (((h * 60) + mi) * 60 + s) * 1000 + (cs * 10);
    }

    private static long VttToMs(string value)
    {
        Match lang = VttLong.Match(value.Trim());
        if (lang.Success)
        {
            long h = long.Parse(lang.Groups[1].Value, CultureInfo.InvariantCulture);
            long mi = long.Parse(lang.Groups[2].Value, CultureInfo.InvariantCulture);
            long s = long.Parse(lang.Groups[3].Value, CultureInfo.InvariantCulture);
            long ms = long.Parse(lang.Groups[4].Value, CultureInfo.InvariantCulture);
            return (((h * 60) + mi) * 60 + s) * 1000 + ms;
        }

        Match brief = VttShort.Match(value.Trim());
        if (brief.Success)
        {
            long mi = long.Parse(brief.Groups[1].Value, CultureInfo.InvariantCulture);
            long s = long.Parse(brief.Groups[2].Value, CultureInfo.InvariantCulture);
            long ms = long.Parse(brief.Groups[3].Value, CultureInfo.InvariantCulture);
            return (mi * 60 + s) * 1000 + ms;
        }

        return -1;
    }

    private static string Stamp(long ms)
    {
        long h = ms / 3_600000;
        long rest = ms % 3_600000;
        long mi = rest / 60_000;
        rest %= 60_000;
        long s = rest / 1000;
        long milli = rest % 1000;
        return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00},{3:000}", h, mi, s, milli);
    }
}
