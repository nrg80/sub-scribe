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
// F-M935: a downloaded file is brought into the ONE form the rest of the run speaks — SRT.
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

/// <summary>The containers the sources actually deliver (F-M935).</summary>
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

/// <summary>Sniffs the container of a decoded subtitle and converts it to SRT (F-M935).</summary>
public static class SubtitleFormats
{
    private static readonly Regex MicroDvdLine = new(@"^\{(\d+)\}\{(\d+)\}(.*)$", RegexOptions.Compiled);
    private static readonly Regex AssTime = new(@"^(\d+):(\d{2}):(\d{2})[.:](\d{2})$", RegexOptions.Compiled);
    private static readonly Regex VttLong = new(@"^(\d{2}):(\d{2}):(\d{2})[,.](\d{3})$", RegexOptions.Compiled);
    private static readonly Regex VttShort = new(@"^(\d{2}):(\d{2})[,.](\d{3})$", RegexOptions.Compiled);
    private static readonly Regex SrtStamp = new(@"\d{2}:\d{2}:\d{2}[,.]\d{3}\s*-->", RegexOptions.Compiled);
    private static readonly Regex Override = new(@"\{[^}]*\}", RegexOptions.Compiled);
    private static readonly Regex HtmlTag = new(@"</?[a-zA-Z][^>]*>", RegexOptions.Compiled);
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

        string kopf = text.TrimStart('\uFEFF', '\r', '\n', ' ', '\t');
        if (kopf.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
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

        foreach (string zeile in kopf.Split('\n', '\r').Take(12))
        {
            if (MicroDvdLine.IsMatch(zeile.Trim()))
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
        foreach (string zeile in text.Split('\n').Take(3))
        {
            Match m = MicroDvdLine.Match(zeile.Trim());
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

        var felder = new List<string>();
        var treffer = new List<(long Start, long Ende, string Text)>();
        bool inEvents = false;

        foreach (string rohzeile in text.Split('\n'))
        {
            string zeile = rohzeile.Trim().TrimEnd('\r');
            if (zeile.StartsWith('['))
            {
                inEvents = zeile.StartsWith("[Events]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inEvents)
            {
                continue;
            }

            if (zeile.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
            {
                felder = zeile[7..].Split(',').Select(f => f.Trim().ToLowerInvariant()).ToList();
                continue;
            }

            if (!zeile.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase) || felder.Count == 0)
            {
                continue;
            }

            inCues++;
            string[] teile = zeile[9..].Split(',', felder.Count);
            if (teile.Length < felder.Count)
            {
                continue;
            }

            int iStart = felder.IndexOf("start");
            int iEnd = felder.IndexOf("end");
            int iText = felder.IndexOf("text");
            if (iStart < 0 || iEnd < 0 || iText < 0)
            {
                continue;
            }

            long start = AssToMs(teile[iStart]);
            long ende = AssToMs(teile[iEnd]);
            if (start < 0 || ende <= start)
            {
                continue;
            }

            string inhalt = Override.Replace(teile[iText], string.Empty)
                .Replace("\\N", "\n", StringComparison.Ordinal)
                .Replace("\\n", "\n", StringComparison.Ordinal)
                .Replace("\\h", " ", StringComparison.Ordinal);
            inhalt = string.Join("\n", inhalt.Split('\n').Select(z => z.Trim()).Where(z => z.Length > 0));
            if (inhalt.Length == 0)
            {
                continue;
            }

            treffer.Add((start, ende, inhalt));
        }

        srt = BuildSrt(treffer, out outCues);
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
            // Ohne Bildrate sind die Frames keine Zeiten. Raten waere schlimmer als ablehnen.
            return false;
        }

        var treffer = new List<(long Start, long Ende, string Text)>();
        foreach (string rohzeile in text.Split('\n'))
        {
            string zeile = rohzeile.Trim().TrimEnd('\r');
            Match m = MicroDvdLine.Match(zeile);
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

            string inhalt = Override.Replace(m.Groups[3].Value, string.Empty).Replace('|', '\n');
            inhalt = string.Join("\n", inhalt.Split('\n').Select(z => z.Trim()).Where(z => z.Length > 0));
            if (inhalt.Length == 0)
            {
                continue;
            }

            treffer.Add((a, b, inhalt));
        }

        srt = BuildSrt(treffer, out outCues);
        return outCues > 0;
    }

    private static bool ConvertWebVtt(string text, out string srt, out int inCues, out int outCues)
    {
        srt = text;
        inCues = 0;
        outCues = 0;

        var treffer = new List<(long Start, long Ende, string Text)>();
        string[] zeilen = text.Split('\n').Select(z => z.TrimEnd('\r')).ToArray();
        for (int i = 0; i < zeilen.Length; i++)
        {
            string zeile = zeilen[i].Trim();
            if (zeile.StartsWith("NOTE", StringComparison.OrdinalIgnoreCase)
                || zeile.StartsWith("STYLE", StringComparison.OrdinalIgnoreCase)
                || zeile.StartsWith("REGION", StringComparison.OrdinalIgnoreCase))
            {
                // Block ueberspringen, bis eine Leerzeile kommt.
                while (i + 1 < zeilen.Length && zeilen[i + 1].Trim().Length > 0)
                {
                    i++;
                }

                continue;
            }

            int pfeil = zeile.IndexOf("-->", StringComparison.Ordinal);
            if (pfeil < 0)
            {
                continue;
            }

            inCues++;
            string links = zeile[..pfeil].Trim();
            string rechts = zeile[(pfeil + 3)..].Trim().Split(' ', 2)[0];
            long start = VttToMs(links);
            long ende = VttToMs(rechts);
            if (start < 0 || ende <= start)
            {
                continue;
            }

            var textzeilen = new List<string>();
            while (i + 1 < zeilen.Length && zeilen[i + 1].Trim().Length > 0)
            {
                i++;
                string t = HtmlTag.Replace(zeilen[i].Trim(), string.Empty);
                if (t.Length > 0)
                {
                    textzeilen.Add(t);
                }
            }

            if (textzeilen.Count == 0)
            {
                continue;
            }

            treffer.Add((start, ende, string.Join("\n", textzeilen)));
        }

        srt = BuildSrt(treffer, out outCues);
        return outCues > 0;
    }

    /// <summary>
    /// Writes SRT and settles overlaps. Two lines on screen at once are legal in ASS and in VTT,
    /// impossible in SRT: the earlier cue is cut at the start of the next one. Merging instead
    /// glues a whole dialogue block into one cue — measured 43 s on the probe files.
    /// </summary>
    private static string BuildSrt(List<(long Start, long Ende, string Text)> treffer, out int outCues)
    {
        outCues = 0;
        if (treffer.Count == 0)
        {
            return string.Empty;
        }

        var sortiert = treffer.OrderBy(t => t.Start).ThenByDescending(t => t.Ende).ToList();
        var fertig = new List<(long Start, long Ende, string Text)>();
        foreach (var (start, ende, inhalt) in sortiert)
        {
            if (fertig.Count > 0 && start < fertig[^1].Ende)
            {
                fertig[^1] = (fertig[^1].Start, start, fertig[^1].Text);
            }

            fertig.Add((start, ende, inhalt));
        }

        var sb = new StringBuilder();
        int nummer = 0;
        foreach (var (start, ende, inhalt) in fertig)
        {
            if (ende <= start)
            {
                // Ein Cue, den die Ueberlappung auf null gedrueckt hat, ist kein Cue.
                continue;
            }

            nummer++;
            sb.Append(nummer.ToString(CultureInfo.InvariantCulture)).Append('\n')
              .Append(Stamp(start)).Append(" --> ").Append(Stamp(ende)).Append('\n')
              .Append(inhalt).Append('\n').Append('\n');
        }

        outCues = nummer;
        return sb.ToString().TrimEnd();
    }

    private static long AssToMs(string wert)
    {
        Match m = AssTime.Match(wert.Trim());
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

    private static long VttToMs(string wert)
    {
        Match lang = VttLong.Match(wert.Trim());
        if (lang.Success)
        {
            long h = long.Parse(lang.Groups[1].Value, CultureInfo.InvariantCulture);
            long mi = long.Parse(lang.Groups[2].Value, CultureInfo.InvariantCulture);
            long s = long.Parse(lang.Groups[3].Value, CultureInfo.InvariantCulture);
            long ms = long.Parse(lang.Groups[4].Value, CultureInfo.InvariantCulture);
            return (((h * 60) + mi) * 60 + s) * 1000 + ms;
        }

        Match kurz = VttShort.Match(wert.Trim());
        if (kurz.Success)
        {
            long mi = long.Parse(kurz.Groups[1].Value, CultureInfo.InvariantCulture);
            long s = long.Parse(kurz.Groups[2].Value, CultureInfo.InvariantCulture);
            long ms = long.Parse(kurz.Groups[3].Value, CultureInfo.InvariantCulture);
            return (mi * 60 + s) * 1000 + ms;
        }

        return -1;
    }

    private static string Stamp(long ms)
    {
        long h = ms / 3_600_000;
        long rest = ms % 3_600_000;
        long mi = rest / 60_000;
        rest %= 60_000;
        long s = rest / 1000;
        long milli = rest % 1000;
        return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00},{3:000}", h, mi, s, milli);
    }
}
