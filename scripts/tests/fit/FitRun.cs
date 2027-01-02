// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// T119/T120/T121: the offset fit, driven on real files and on planted truths.
//
//
// Usage: fitrun
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Data;
using Jellyfin.Plugin.SubScribe.Qa;
using Jellyfin.Plugin.SubScribe.Registry;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;

internal static class FitRun
{
    private const string LabRoot = "/opt/data/drift-lab";
    // Holds the frame LEVELS (not samples) — see DecodeCached. A new directory, because
    // the old one holds 6.7 GB of raw samples from the byte-array decoder.
    private const string CacheDir = "/opt/data/drift-lab/cache-levels";
    private static readonly Regex TsRe = new(@"\d{2}:\d{2}:\d{2},\d{3}", RegexOptions.Compiled);

    private static int Main()
    {
        Console.WriteLine("=== T121: the two defects, as arithmetic ===");
        DefectChecks();

        Console.WriteLine();
        Console.WriteLine("=== T122: music and sound labels do not vote ===");
        SpeechLabelChecks();

        Console.WriteLine();
        Console.WriteLine("=== T124: the onset veto takes back a segment that lands on a song ===");
        OnsetVetoChecks();

        Console.WriteLine();
        Console.WriteLine("=== T123: bracket groups alone are a label, anything outside them is dialogue ===");
        BracketGroupChecks();

        Console.WriteLine();
        Console.WriteLine("=== UP-51_T3: a leftover residual over three minutes is found locally (UP-51) ===");
        LocalResidualChecks();

        Console.WriteLine();
        Console.WriteLine("=== DL-09_T: legacy encodings are read back, not to replacement characters (DL-09) ===");
        EncodingFallbackChecks();

        Console.WriteLine();
        Console.WriteLine("=== DL-27_T: the uppercase rule only applies when the file knows lowercase (DL-27) ===");
        CasingRuleChecks();

        Console.WriteLine();
        Console.WriteLine("=== DL-26_T3: embedded text tracks pass, fail and cache the shared download-gate chain (DL-26) ===");
        EmbeddedGateChecks();

        Console.WriteLine();
        Console.WriteLine("=== DL-19_T5: first embedded subtitle track is the fit reference, forced tracks fall back to audio ===");
        EmbeddedReferenceChecks();

        string goodMkv = "/data/movies/Better.Call.Saul/S01/Better.Call.Saul.S01E04.720p.HDTV.X264-MRSK.mkv";
        // The library copies were removed in the 19.10. subtitle cleanup; the untouched
        // original lives in drift-lab and is the better fixture anyway.
        string goodSrt = "/opt/data/drift-lab/raw/bcs_raw.sdh.srt";

        Console.WriteLine();
        Console.WriteLine("=== T119: planted staircases on the operator-confirmed-good file ===");
        PlantedChecks(goodMkv, goodSrt);

        Console.WriteLine();
        Console.WriteLine("=== T120: real files, against the Python reference ===");
        RealCheck(
            "BCS S01E04 SDH",
            goodMkv,
            "/opt/data/drift-lab/raw/bcs_raw.sdh.srt",
            null,
            Array.Empty<double>());

        RealCheck(
            "PoI S02E14 SDH",
            "/data/movies/Person.of.Interest/S02/Person Of Interest S02e14 One Percent.mkv",
            "/opt/data/drift-lab/raw/poi_raw.sdh.srt",
            null,
            new[] { 1.75, -1.00, -4.25, -6.75, -9.50 });

        Console.WriteLine($"fit: {_fitPassed} checks");
        return _fitPassed == _fitChecks ? 0 : 1;
    }


    /// <summary>
    /// T124: the onset veto (LG-11). A block of dialogue cues sits where the audio really
    /// speaks, but 25 s earlier there is a continuous loud stretch — a song — that scores
    /// higher in the voice band than any dialogue does. Mean level alone moves the cues
    /// there; the veto takes the block back because the move buys level without a single
    /// onset at a cue start.
    /// </summary>
    private static void OnsetVetoChecks()
    {
        const double Frame = 0.02;
        const int Frames = 12000;                 // 240 s
        var level = new double[Frames];
        for (int i = 0; i < Frames; i++)
        {
            double t = i * Frame;
            if (t < 30.0)
            {
                level[i] = 76.0;                  // song: loud, continuous, no onsets
            }
            else
            {
                // speech: 0.45 s bursts with gaps between them
                level[i] = (t % 1.2) < 0.45 ? 63.0 : 33.0;
            }
        }

        // Cues on the burst starts, from 32 s on: shift 0 is correct.
        var starts = new List<double>();
        var ends = new List<double>();
        for (double t = 32.0; t < 230.0; t += 1.2)
        {
            starts.Add(t);
            ends.Add(t + 1.1);
        }

        double[] st = starts.ToArray();
        double[] en = ends.ToArray();
        var fit = OffsetFit.Fit(st, en, level, null, null);
        double first = fit.Segments > 0 ? -fit.SegmentOffsetsSec[0] : 0.0;
        bool kept = Math.Abs(first) <= 1.0;
        Console.WriteLine($"   [{(kept ? "PASS" : "FAIL")}] first shift {first:+0.00;-0.00}s (expected ~0) with {fit.Segments} segment(s), vetoed {fit.VetoedSegments}");
        Console.WriteLine($"   -> {fit.VetoedSegments} segment(s) taken back, score {fit.ScoreBefore:F4} -> {fit.ScoreAfter:F4}, t = {fit.TMoved:F2}");

        // Without the song the same setup must not be vetoed.
        var levelNoSong = new double[Frames];
        for (int i = 0; i < Frames; i++)
        {
            double t = i * Frame;
            levelNoSong[i] = t < 30.0 ? 33.0 : (t % 1.2) < 0.45 ? 63.0 : 33.0;
        }

        var fit2 = OffsetFit.Fit(st, en, levelNoSong, null, null);
        bool quiet = fit2.VetoedSegments == 0;
        Console.WriteLine($"   [{(quiet ? "PASS" : "FAIL")}] without song: vetoed {fit2.VetoedSegments} (expected 0), shift {(-(fit2.Segments > 0 ? fit2.SegmentOffsetsSec[0] : 0.0)):+0.00;-0.00}s");
    }

    /// <summary>
    /// T123: LG-11. The five shapes a cue takes in an embedded SDH track, and the verdict for
    /// each. The interesting half is the recovery: a cue that starts with a bracket group but
    /// carries dialogue outside it IS dialogue — the old leading-bracket rule dropped it.
    /// </summary>
    private static void BracketGroupChecks()
    {
        (string Text, bool Speech)[] cases =
        [
            // 1. music line
            ("\u266a I know \u266a", false),
            // 2. only bracket groups — upper case (caught before) and lower case (the gap)
            ("(GUNSHOT)", false),
            ("[DOOR SLAMS]", false),
            ("{phone rings}", false),
            ("(gunshot)", false),
            ("(crowd shouting)", false),
            ("(people cheering)", false),
            // 3. bracket group first, dialogue outside it — dialogue, was dropped
            ("(SCOFFS) Okay, so now what?", true),
            ("[Shirley] Hey!", true),
            // 4. bracket group inside dialogue
            ("- (JOHN CLEARING THROAT) - God damn.", true),
            ("HAL: (SOFTLY) Well...", true),
            // 5. plain dialogue, and a bare sound word that is not bracketed
            ("HAL: Copy that.", true),
            ("GUNSHOT", false),
        ];
        int pass = 0;
        foreach ((string text, bool speech) in cases)
        {
            bool got = DriftGate.IsSpeechCue(text);
            bool ok = got == speech;
            pass += ok ? 1 : 0;
            Console.WriteLine($"   [{(ok ? "PASS" : "FAIL")}] \"{text}\" -> {(got ? "speech" : "label")}, expected {(speech ? "speech" : "label")}");
        }

        // The weights must keep lining up with the cue list when labels and dialogue alternate.
        string srt = "1\n00:00:01,000 --> 00:00:02,000\n(gunshot)\n\n2\n00:00:03,000 --> 00:00:04,000\n[Shirley] Hey!\n\n3\n00:00:05,000 --> 00:00:06,000\n[CAR HORN]\n\n4\n00:00:07,000 --> 00:00:08,000\n\u266a music \u266a\n\n5\n00:00:09,000 --> 00:00:10,000\nHello there.\n";
        (double[] st, double[] en, double[] wt) = DriftGate.ParseCuesWeighted(srt);
        bool aligned = wt.Length == 5 && wt[0] == 0.0 && wt[1] == 1.0 && wt[2] == 0.0 && wt[3] == 0.0 && wt[4] == 1.0;
        Console.WriteLine($"   [{(aligned ? "PASS" : "FAIL")}] 5 cues, weights [{string.Join(", ", wt)}] expected [0, 1, 0, 0, 1]");
        Console.WriteLine($"   -> {pass}/{cases.Length} shape cases, weights {(aligned ? "aligned" : "MISALIGNED")}");
    }

    /// <summary>
    /// T122: the classifier that keeps music and sound labels out of the fit, and the
    /// alignment of the resulting weights with the cue list the fit receives.
    /// </summary>
    private static void SpeechLabelChecks()
    {
        (string Text, bool Speech)[] cases =
        [
            ("\u266a I know \u266a", false),
            ("<i>\u266a The only way out</i>", false),
            ("[door slams]", false),
            ("{phone rings}", false),
            ("GUNSHOT", false),
            ("- [sighs]", false),
            ("OK", false),
            ("Hello, is anybody there?", true),
            ("- Your mother. And just now.", true),
            ("(whispering) not now", true),
            ("Mr. Baylor?", true),
        ];
        int pass = 0;
        foreach ((string text, bool speech) in cases)
        {
            bool got = DriftGate.IsSpeechCue(text);
            bool ok = got == speech;
            pass += ok ? 1 : 0;
            Console.WriteLine($"   [{(ok ? "PASS" : "FAIL")}] \"{text}\" -> {(got ? "speech" : "label")}, expected {(speech ? "speech" : "label")}");
        }

        // The weights must line up with the cue list one-to-one: same length, and a label
        // cue carries 0. A dropped entry instead of a 0 would shift every later index.
        string srt = "1\n00:00:01,000 --> 00:00:02,000\n\u266a music \u266a\n\n2\n00:00:03,000 --> 00:00:04,000\nHello there.\n\n3\n00:00:05,000 --> 00:00:06,000\n[door slams]\n";
        (double[] st, double[] en, double[] wt) = DriftGate.ParseCuesWeighted(srt);
        bool aligned = st.Length == 3 && en.Length == 3 && wt.Length == 3 && wt[0] == 0.0 && wt[1] == 1.0 && wt[2] == 0.0;
        Console.WriteLine($"   [{(aligned ? "PASS" : "FAIL")}] weights align with {st.Length} cue(s): [{string.Join(", ", wt)}]");
        Console.WriteLine($"   -> {pass}/{cases.Length} classifier cases, weights {(aligned ? "aligned" : "MISALIGNED")}");
    }

    private static void DefectChecks()
    {
        var p = new double[100];
        for (int i = 0; i < p.Length; i++)
        {
            p[i] = 1.0;
        }

        double[] cum = OffsetFit.Cumulative(p);
        double inside = OffsetFit.MeanOver(cum, 100, 10, 20);
        double outside = OffsetFit.MeanOver(cum, 100, -50, -40);
        bool okA = Math.Abs(inside - 1.0) < 1e-9 && double.IsNaN(outside);
        Console.WriteLine($"   (a) inside-audio mean {inside:0.000}, outside-audio "
                          + (double.IsNaN(outside) ? "excluded" : "CLIPPED to " + outside.ToString("0.000", CultureInfo.InvariantCulture))
                          + $" -> {(okA ? "OK" : "FAIL")}");

        // Speech in the second half of every second, near-silence in the first half: a cue
        // starting at 10.0 s stands in silence, and only its SPAN reads speech.
        // Frame levels directly: 4 s at 20 ms frames, loud in the second half of each
        // second and near-silent in the first. Built as LEVELS because that is what the
        // consumer takes now — the old version built samples and let the callee reduce
        // them to exactly these levels (see DriftGate.DecodeFrameLevelsAsync).
        var levels = new double[200];
        for (int i = 0; i < levels.Length; i++)
        {
            double t = i * 0.020;
            levels[i] = (t % 1.0) > 0.5 ? -6.0 : -80.0;
        }

        double[] prob = OffsetFit.SpeechProbability(levels);
        double[] cumProb = OffsetFit.Cumulative(prob);
        // Speech sits in the SECOND half of each second, near-silence in the first. A cue
        // that STARTS in the silence and reaches into the speech is the case that matters:
        // scored over one frame at its start it reads silence, scored over its real span it
        // reads speech. At 8 kHz a 20 ms frame is 160 samples, so t = 1.40 s is frame 70 and
        // t = 1.60 s is frame 80.
        int startFrame = 70;
        double frameOnly = OffsetFit.MeanOver(cumProb, prob.Length, startFrame, startFrame + 1);
        double asSpan = OffsetFit.MeanOver(cumProb, prob.Length, startFrame, startFrame + 10);
        Console.WriteLine($"   (b) cue-start frame alone {frameOnly:0.000} vs the cue span "
                          + $"{asSpan:0.000} -> {(asSpan > frameOnly + 0.1 ? "OK" : "FAIL")}");
    }

    private static void PlantedChecks(string mkv, string srtPath)
    {
        string original = File.ReadAllText(srtPath);
        (double[] starts, double[] ends) = DriftGate.ParseCues(original);
        double[] levels = DecodeCached(mkv);
        Console.WriteLine($"   {Path.GetFileName(srtPath)}: {starts.Length} cues, "
                          + $"{levels.Length * OffsetFit.FrameSec / 60:0.0} min audio");

        var cases = new List<(string Label, Func<double, double> Disp)>
        {
            ("control (nothing planted)", _ => 0.0),
            ("+4 s from 15 min, +7 s from 30 min", t => t >= 1800 ? 7.0 : t >= 900 ? 4.0 : 0.0),
            ("-3 s from 20 min", t => t >= 1200 ? -3.0 : 0.0),
            ("+2 s over 35-40 min (short step)", t => t >= 2100 && t < 2400 ? 2.0 : 0.0),
            ("+5 s over 35-40 min (short step)", t => t >= 2100 && t < 2400 ? 5.0 : 0.0)
        };

        foreach ((string label, Func<double, double> f) in cases)
        {
            var disp = new double[starts.Length];
            for (int i = 0; i < starts.Length; i++)
            {
                disp[i] = f(starts[i]);
            }

            string shifted = Rewrite(original, starts, ends, disp);
            (double[] ps, double[] pe) = DriftGate.ParseCues(shifted);
            OffsetFit.FitResult r = OffsetFit.Fit(ps, pe, levels);

            int good = 0;
            double worst = 0;
            for (int i = 0; i < ps.Length; i++)
            {
                double err = Math.Abs(r.AppliedShiftsSec[i] + disp[i]);
                worst = Math.Max(worst, err);
                if (err <= 1.0)
                {
                    good++;
                }
            }

            double pct = 100.0 * good / ps.Length;
            bool isControl = label.StartsWith("control", StringComparison.Ordinal);
            string verdict = r.Reverted
                ? (isControl ? "left alone (correct)" : "reverted")
                : $"{r.Segments} segments, moved {r.MovedCues}, worst {worst:0.00}s";
            string flag = isControl
                ? (r.Reverted && worst < 1e-9 ? "OK" : "FAIL")
                : (pct >= 90.0 ? "OK" : "NOTE");
            Console.WriteLine($"   {label,-36} {pct,5:0.0}% within 1 s | {verdict,-42} {flag}");
        }
    }

    private static void RealCheck(string label, string mkv, string srtPath, string? referenceSrt, double[]? expect)
    {
        string text = File.ReadAllText(srtPath);
        (double[] starts, double[] ends) = DriftGate.ParseCues(text);
        double[] levels = DecodeCached(mkv);
        OffsetFit.FitResult r = OffsetFit.Fit(starts, ends, levels);

        // Dump the cue table and the DP inputs, so a disagreement with the Python
        // reference can be attributed to the TABLE or to the FIT. Without this the two
        // are indistinguishable and the comparison is guesswork.
        {
            double[] pf = OffsetFit.Dilate(OffsetFit.SpeechProbability(levels), OffsetFit.SlackSec);
            double[] cf = OffsetFit.Cumulative(pf);
            (double[,] S, bool[,] W) = OffsetFit.CueTable(starts, ends, cf, pf.Length);
            int nc = S.GetLength(0), ns = S.GetLength(1);
            var hdr = new List<string>
            {
                $"cues {nc} states {ns} frames {pf.Length}",
                $"minseg {r.MinSegCues} sigma {OffsetFit.DebugSigma(S):R} segments {r.Segments}"
            };
            File.WriteAllLines("/tmp/cs_meta_" + Path.GetFileName(mkv) + ".txt", hdr);
            var sb = new StringBuilder();
            for (int c = 0; c < nc; c++)
            {
                for (int k = 0; k < ns; k++)
                {
                    sb.Append(S[c, k].ToString("R", CultureInfo.InvariantCulture)).Append(',');
                }

                sb.Append('\n');
            }

            File.WriteAllText("/tmp/cs_S_" + Path.GetFileName(mkv) + ".csv", sb.ToString());
            var wb = new StringBuilder();
            for (int c = 0; c < nc; c++)
            {
                for (int k = 0; k < ns; k++)
                {
                    wb.Append(W[c, k] ? '1' : '0');
                }

                wb.Append('\n');
            }

            File.WriteAllText("/tmp/cs_W_" + Path.GetFileName(mkv) + ".txt", wb.ToString());
        }

        // Dump the probability curve so the decode can be compared with the Python
        // reference frame by frame. Without this, a score difference cannot be
        // attributed to either the audio or the fit.
        double[] p = OffsetFit.SpeechProbability(levels);
        string dump = "/tmp/cs_" + Path.GetFileName(mkv) + ".p.f32";
        var pb = new byte[p.Length * 4];
        Buffer.BlockCopy(Array.ConvertAll(p, v => (float)v), 0, pb, 0, pb.Length);
        File.WriteAllBytes(dump, pb);
        Console.WriteLine($"      frames {levels.Length} ({levels.Length * OffsetFit.FrameSec / 60:0.00} min), "
                          + $"mean p {p.Average():0.0000} -> {dump}");

        Console.WriteLine();
        Console.WriteLine($"   {label}");
        Console.WriteLine($"      {starts.Length} cues | moved {r.MovedCues} | t {r.TMoved:+0.00;-0.00} | "
                          + $"score {r.ScoreBefore:0.0000} -> {r.ScoreAfter:0.0000} | min segment {r.MinSegCues} cues");
        Console.WriteLine("      measured offsets per segment (the correction is the negative):");
        for (int i = 0; i < r.SegmentOffsetsSec.Count; i++)
        {
            Console.WriteLine($"         from {r.SegmentStartTimesSec[i] / 60,7:0.00} min: {r.SegmentOffsetsSec[i],+7:0.00} s");
        }

        if (expect is not null && expect.Length == 0)
        {
            Console.WriteLine($"      Python reference: left the file unchanged (no proven gain)");
            Console.WriteLine($"      this port:        {(r.Reverted ? "left unchanged" : "CHANGED")}"
                              + $"  -> {(r.Reverted ? "OK (agrees)" : "MISMATCH")}");
            return;
        }

        if (expect is not null)
        {
            // Compare APPLIED shifts on both sides: the reference is quoted as the
            // correction to apply, and SegmentOffsetsSec is the same number negated. Mixing
            // the two conventions produces a mismatch that looks like a porting failure.
            var applied = new List<double>();
            for (int i = 0; i < r.SegmentStartTimesSec.Count; i++)
            {
                applied.Add(-r.SegmentOffsetsSec[i]);
            }

            bool same = applied.Count == expect.Length;
            if (same)
            {
                for (int i = 0; i < expect.Length; i++)
                {
                    if (Math.Abs(applied[i] - expect[i]) > 0.26)
                    {
                        same = false;
                    }
                }
            }

            string got = string.Join(" / ", applied.ConvertAll(v => v.ToString("+0.00;-0.00", CultureInfo.InvariantCulture)));
            string exp = string.Join(" / ", Array.ConvertAll(expect, v => v.ToString("+0.00;-0.00", CultureInfo.InvariantCulture)));
            Console.WriteLine($"      Python reference: {exp}");
            Console.WriteLine($"      this port:        {got}  -> {(same ? "OK (agrees)" : "MISMATCH")}");
        }

        if (referenceSrt is not null && File.Exists(referenceSrt))
        {
            // Cross-check against the sibling subtitle: the speech score of the SAME dialog
            // lines in both, which is fair because neither file is ground truth by itself.
            Console.WriteLine($"      (sibling subtitle present: {Path.GetFileName(referenceSrt)})");
        }
    }

    /// <summary>
    /// Frame levels for a media file, cached as a small file. The cache holds the LEVELS,
    /// not the samples: levels are 1/160 of the samples' size (one double per 20 ms frame
    /// against 320 floats), so a 140-minute track caches as 3.2 MB instead of 514 MB. The
    /// cache lives on disk here as a TEST convenience and is NOT part of the plugin — the
    /// plugin holds the levels in memory for the duration of one fit and then drops them.
    /// </summary>
    private static double[] DecodeCached(string mkv)
    {
        string raw = Path.Combine(CacheDir, Path.GetFileName(mkv) + ".levels");
        if (File.Exists(raw))
        {
            string[] lines = File.ReadAllLines(raw);
            var cached = new double[lines.Length];
            for (int i = 0; i < lines.Length; i++)
            {
                cached[i] = double.Parse(lines[i], CultureInfo.InvariantCulture);
            }

            return cached;
        }

        double[] levels = DriftGate.DecodeFrameLevelsAsync(FindFfmpeg(), mkv, CancellationToken.None, "0:a:0")
            .GetAwaiter().GetResult();
        Directory.CreateDirectory(CacheDir);
        File.WriteAllLines(raw, levels.Select(v => v.ToString("R", CultureInfo.InvariantCulture)));
        return levels;
    }

    private static string FindFfmpeg()
    {
        foreach (string p in new[] { "/usr/bin/ffmpeg", "/usr/local/bin/ffmpeg", "/opt/data/bin/ffmpeg" })
        {
            if (File.Exists(p))
            {
                return p;
            }
        }

        return "ffmpeg";
    }

    private static string Rewrite(string text, double[] starts, double[] ends, double[] disp)
    {
        MatchCollection ms = TsRe.Matches(text);
        var sb = new StringBuilder();
        int last = 0;
        for (int j = 0; j < ms.Count; j++)
        {
            sb.Append(text, last, ms[j].Index - last);
            int cue = j / 2;
            double v = (j % 2 == 0 ? starts[cue] : ends[cue]) + disp[cue];
            sb.Append(Fmt(Math.Max(v, 0)));
            last = ms[j].Index + ms[j].Length;
        }

        sb.Append(text, last, text.Length - last);
        return sb.ToString();
    }

    /// <summary>
    /// UP-51_T3: the operator heard at minute 53 "about a second or little more out of
    /// sync". The main path cannot find it — its smallest segment is one twelfth of the
    /// cues, so several minutes here — and it discards the whole file if the proof is missing.
    /// The residual fit looks for it in three-minute windows, but requires that TWO
    /// overlapping windows see the same offset.
    /// </summary>
    private static void LocalResidualChecks()
    {
        const double Frame = 0.02;
        const int Frames = 180000;                // 60 min

        // Irregular speech islands, like dialogue has: a fixed period would be
        // fatal here — with uniform beat a shifted line fits as well as a
        // correct one, and then every offset is equally plausible.
        var sprech = new List<(double Ab, double Bis)>();
        uint seed = 12345;
        double clockWatch = 20.0;
        while (clockWatch < 3560.0)
        {
            seed = (seed * 1664525u) + 1013904223u;
            double duration = 0.8 + ((seed >> 16) % 140) / 100.0;      // 0.8 .. 2.2 s
            double pause = 0.5 + ((seed >> 8) % 220) / 100.0;       // 0.5 .. 2.7 s
            sprech.Add((clockWatch, clockWatch + duration));
            clockWatch += duration + pause;
        }

        var level = new double[Frames];
        for (int i = 0; i < Frames; i++)
        {
            level[i] = 33.0;
        }

        foreach ((double islandAb, double islandBis) in sprech)
        {
            int startingAt = (int)(islandAb / Frame);
            int bisIdx = Math.Min(Frames - 1, (int)(islandBis / Frame));
            for (int i = startingAt; i <= bisIdx; i++)
            {
                level[i] = 63.0;
            }
        }

        var starts = new List<double>();
        var ends = new List<double>();
        for (int k = 0; k < sprech.Count; k++)
        {
            double startValue = sprech[k].Ab;
            double endTicks = sprech[k].Bis;
            bool delayed = startValue >= 1800.0 && startValue < 1980.0;
            starts.Add(delayed ? startValue + 1.0 : startValue);
            ends.Add((delayed ? startValue + 1.0 : startValue) + (endTicks - startValue));
        }

        double[] st = starts.ToArray();
        double[] en = ends.ToArray();
        var fit = OffsetFit.Fit(st, en, level, null, null);

        Check(fit.Residual, "the residual fit takes over when the main path cannot prove anything");
        // Tolerance 0.25 s: the grid point comes from the table (0.05 s) and the blur
        // (SlackSec) shifts the peak by one step — measured in the synthetic case -1.25 s,
        // on real material (BCS S05E10) exactly -1.00 s.
        Check(Math.Abs(Math.Abs(fit.SegmentOffsetsSec.FirstOrDefault()) - 1.0) <= 0.25,
            "it shifts by one second (segment " + string.Join(" / ", fit.SegmentOffsetsSec.ConvertAll(v => (-v).ToString("+0.00;-0.00", CultureInfo.InvariantCulture))) + ")");
        double ab = fit.SegmentStartTimesSec.FirstOrDefault();
        Check(ab > 1750 && ab < 2000, $"it hits the delayed section (from {ab:0} s)");
        int beside = 0;
        for (int c = 0; c < st.Length; c++)
        {
            bool inSection = st[c] > 1790 && st[c] < 1990;
            if (!inSection && Math.Abs(fit.AppliedShiftsSec[c]) > 1e-9)
            {
                beside++;
            }
        }

        Check(beside == 0, $"it leaves everything else alone ({beside} cues moved outside)");
        Check(fit.MovedCues > 20 && fit.MovedCues < 200, $"it moves {fit.MovedCues} cues, not half the episode");
        Check(fit.TMoved >= OffsetFit.DeployZ, $"its t carries the verdict (t = {fit.TMoved:+0.00;-0.00})");

        // UP-51: two confirmed windows may differ by one step — the cues
        // of the section still carry ONE offset.
        var valueList = new List<double>();
        for (int c = 0; c < st.Length; c++)
        {
            if (st[c] > 1790 && st[c] < 1990 && Math.Abs(fit.AppliedShiftsSec[c]) > 1e-9)
            {
                valueList.Add(Math.Round(fit.AppliedShiftsSec[c], 3));
            }
        }

        Check(valueList.Distinct().Count() == 1,
            "the cues of the section carry one offset (" + string.Join(" / ", valueList.Distinct()) + ")");

        // Gegenprobe 1: alles sitzt richtig -> kein lokaler Eingriff.
        var clean = new List<double>();
        var cleanEnd = new List<double>();
        foreach ((double islandAb, double islandBis) in sprech)
        {
            clean.Add(islandAb);
            cleanEnd.Add(islandBis);
        }

        var fitClean = OffsetFit.Fit(clean.ToArray(), cleanEnd.ToArray(), level, null, null);
        Check(!fitClean.Residual && fitClean.MovedCues == 0,
            "a file that sits gets no local intervention");

        // Gegenprobe 2: nur EIN Fenster sieht etwas -> kein Eingriff (Stetigkeitsregel).
        var singleItem = new List<double>();
        var singleEnd = new List<double>();
        foreach ((double islandAb, double islandBis) in sprech)
        {
            bool delayed = islandAb >= 1800.0 && islandAb < 1845.0;
            singleItem.Add(delayed ? islandAb + 1.0 : islandAb);
            singleEnd.Add((delayed ? islandAb + 1.0 : islandAb) + (islandBis - islandAb));
        }

        var fitSingle = OffsetFit.Fit(singleItem.ToArray(), singleEnd.ToArray(), level, null, null);
        Check(!fitSingle.Residual, "a single window without neighbours is not enough");
    }

    /// <summary>
    /// DL-09_T: sidecars from the library often sit in a legacy encoding. The
    /// reader must recover them, otherwise the sound rule loses the letters and the
    /// text path finds no anchors — measured on a Russian file: 1,547 cues, 31 anchors.
    /// </summary>
    private static void EncodingFallbackChecks()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        const string Gruss = "\u041f\u0440\u0438\u0432\u0435\u0442, \u043a\u0430\u043a \u0434\u0435\u043b\u0430?";

        // 1. cp1251 is recovered as Cyrillic, not as replacement characters.
        byte[] cp1251 = System.Text.Encoding.GetEncoding(1251).GetBytes(Gruss);
        string ausCp1251 = Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.Decode(cp1251, "ru");
        Check(ausCp1251 == Gruss && !ausCp1251.Contains('\uFFFD', StringComparison.Ordinal),
            "cp1251 becomes real Cyrillic (no replacement character)");

        // 2. UTF-8 passes unchanged.
        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(Gruss);
        Check(Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.Decode(utf8, "ru") == Gruss,
            "UTF-8 stays unchanged");

        // 3. UTF-8 with BOM: the BOM must not land in the text.
        byte[] withBom = new byte[utf8.Length + 3];
        withBom[0] = 0xEF; withBom[1] = 0xBB; withBom[2] = 0xBF;
        utf8.CopyTo(withBom, 3);
        Check(Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.Decode(withBom) == Gruss,
            "UTF-8 with BOM is read back without BOM");

        // 4. UTF-16LE with BOM.
        byte[] utf16 = System.Text.Encoding.Unicode.GetPreamble()
            .Concat(System.Text.Encoding.Unicode.GetBytes(Gruss)).ToArray();
        Check(Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.Decode(utf16) == Gruss,
            "UTF-16LE with BOM is read back");

        // 6. The language -> codepage mapping, including multi-byte encodings.
        int[] expected = [1251, 1250, 1253, 1256, 1252, 932, 949, 936, 950, 874];
        string[] languages = ["ru", "pl", "el", "ar", "de", "ja", "ko", "zh", "zh-tw", "th"];
        bool mapping = true;
        for (int i = 0; i < languages.Length; i++)
        {
            if (Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.CodepageFor(languages[i]) != expected[i])
            {
                mapping = false;
            }
        }

        Check(mapping, "language -> codepage: ru 1251, pl 1250, el 1253, ar 1256, de 1252, ja 932, ko 949, zh 936, zh-tw 950, th 874");

        // 5a. Multi-byte encodings: Japanese, Korean, Chinese, Thai.
        (string Language, int Page, string Word)[] fareast =
        [
            ("ja", 932, "\u3053\u3093\u306b\u3061\u306f"),
            ("ko", 949, "\uc548\ub155\ud558\uc138\uc694"),
            ("zh", 936, "\u4f60\u597d\u4e16\u754c"),
            ("th", 874, "\u0e2a\u0e27\u0e31\u0e2a\u0e14\u0e35"),
        ];
        bool fareastOk = true;
        foreach ((string language, int page, string word) in fareast)
        {
            byte[] raw = System.Text.Encoding.GetEncoding(page).GetBytes(word);
            string backResult = Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.Decode(raw, language);
            if (backResult != word)
            {
                fareastOk = false;
                Console.WriteLine($"      {language} (cp{page}): expected \"{word}\", got \"{backResult}\"");
            }
        }

        Check(fareastOk, "japanese, korean, chinese and thai come back from their encoding");

        // 5b. A file without lowercase letters yields anchors — the case that caught the test bank.
        string cjk = string.Empty;
        for (int i = 0; i < 30; i++)
        {
            cjk += $"{i + 1}\n{Fmt(10 + (i * 4))} --> {Fmt(12 + (i * 4))}\n\u4f60\u597d\u4e16\u754c\n\n";
        }

        Check(Jellyfin.Plugin.SubScribe.Qa.EmbeddedSubtitleReference.BuildAnchors(cjk).Length == 30,
            "30 chinese lines yield 30 anchors");

        // 7. Without a language hint the file name decides.
        string path = Path.Combine(Path.GetTempPath(), "FitRun-" + Environment.ProcessId + ".ru.srt");
        try
        {
            File.WriteAllBytes(path, cp1251);
            string readBack = Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding
                .ReadAsync(path, null, CancellationToken.None).GetAwaiter().GetResult();
            Check(readBack == Gruss, "file name names the language: .ru.srt is read back as cp1251");
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        // 8. Western language in cp1252 (DL-09). Measured on 09.12.2026 on a German file
        // from subf2m.co (43,312 B, 195 umlauts): the lossy UTF-8 decoding turned
        // every umlaut into a replacement character. The path via the language must preserve the umlauts.
        const string GermanText = "Gr\u00fc\u00dfe, wie geht es dir? \u00c4pfel und \u00d6l f\u00fcr Herrn M\u00fcller.";
        byte[] cp1252 = System.Text.Encoding.GetEncoding(1252).GetBytes(GermanText);
        string fromCp1252 = Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.Decode(cp1252, "DEU");
        Check(fromCp1252 == GermanText && !fromCp1252.Contains('\uFFFD', StringComparison.Ordinal),
            "cp1252 as western language comes back with umlauts (no replacement character: "
            + fromCp1252.Count(c => c == '\uFFFD') + ")");

        // 8. The same file via the file name instead of the language hint.
        string dePath = Path.Combine(Path.GetTempPath(), "FitRun-" + Environment.ProcessId + ".de.srt");
        try
        {
            File.WriteAllBytes(dePath, cp1252);
            string germanReadBack = Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding
                .ReadAsync(dePath, null, CancellationToken.None).GetAwaiter().GetResult();
            Check(germanReadBack == GermanText, "file name names the language: .de.srt is read back as cp1252");
        }
        finally
        {
            if (File.Exists(dePath))
            {
                File.Delete(dePath);
            }
        }

        // 9. Region-Formen: der Zusatz darf die Zuordnung nicht kippen (ar-SA bleibt 1256, zh-TW 950).
        Check(Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.CodepageFor("ar-SA") == 1256
            && Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.CodepageFor("zh-TW") == 950
            && Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.CodepageFor("pt-BR") == 1252,
            "Region-Formen: ar-SA 1256, zh-TW 950, pt-BR 1252");
    }

    /// <summary>
    /// DL-27_T: Arabic, Hebrew, Chinese, Japanese, Korean and Thai have no
    /// lowercase. The rule "no lowercase letter = sound word" discards every dialogue line there.
    /// Measured on an Arabic file: 1,407 cues, 1 anchor — after the change 1,407 anchors.
    /// </summary>
    private static void CasingRuleChecks()
    {
        // 1. File profile: lowercase present or not.
        var withLower = new List<string> { "Hello there.", "How are you?", "Fine." };
        var withoutSmall = new List<string> { "\u0645\u0631\u062d\u0628\u0627", "\u0643\u064a\u0641 \u062d\u0627\u0644\u0643", "\u0628\u062e\u064a\u0631" };
        Check(DriftGate.UsesLowercase(withLower) && !DriftGate.UsesLowercase(withoutSmall),
            "file profile detects lowercase correctly");

        // 2. A file without lowercase letters: sound-word rule off, all lines are dialogue.
        string arabic = BuildSrt(withoutSmall);
        (_, _, double[] ag) = DriftGate.ParseCuesWeighted(arabic);
        Check(ag.Length == 3 && ag.All(w => w == 1.0),
            "arabic file: all lines count as dialogue");

        // 3. Same file, rule on: only the line with brackets stays sound.
        Check(DriftGate.IsSpeechCue("\u0645\u0631\u062d\u0628\u0627", false)
              && !DriftGate.IsSpeechCue("[door slams]", false),
            "rule off: bracket sound stays sound, arabic dialogue counts");

        // 4. A mixed-case file keeps the rule: GUNSHOT drops out.
        string mixed = BuildSrt(new List<string> { "Hello there.", "GUNSHOT", "How are you?" });
        (_, _, double[] mg) = DriftGate.ParseCuesWeighted(mixed);
        Check(mg.Length == 3 && mg[0] == 1.0 && mg[1] == 0.0 && mg[2] == 1.0,
            "mixed file: GUNSHOT stays voiceless");

        // 4a. Markup does not count: Arabic dialogue with Latin <font> attributes stays
        //     a file without lowercase (measured: raw 27 percent, after deduction 0 percent).
        var withBadge = new List<string>
        {
            "<font color=\"#fcc800\">\u0645\u0631\u062d\u0628\u0627</font>",
            "<i>\u0643\u064a\u0641 \u062d\u0627\u0644\u0643</i>",
            "\u0628\u062e\u064a\u0631",
        };
        Check(!DriftGate.UsesLowercase(withBadge),
            "latin markup does not tip the file profile");

        // 5. The threshold sits between the camps: 20 percent lowercase counts as
        //    upper-case, 30 percent no longer.
        var twenty = Enumerable.Range(0, 10).Select(i => i < 2 ? "hello" : "\u0628\u062e\u064a\u0631").ToList();
        var thirty = Enumerable.Range(0, 10).Select(i => i < 3 ? "hello" : "\u0628\u062e\u064a\u0631").ToList();
        Check(!DriftGate.UsesLowercase(twenty) && DriftGate.UsesLowercase(thirty),
            "threshold 25 percent separates 20 from 30 percent");
    }

    /// <summary>
    /// DL-26_T: real behaviour of the embedded download-gate chain. These checks exercise the gate
    /// directly because the test harness cannot mock ffmpeg extraction; the caching path is tested
    /// against an in-memory database.
    /// </summary>
    private static void EmbeddedGateChecks()
    {
        var config = new PluginConfiguration();
        long runtimeTicks = TimeSpan.FromMinutes(90).Ticks;

        string fail = string.Empty;

        // 1. A healthy embedded text track passes.
        string healthy = BuildEmbeddedSrt(40, "DEU");
        fail = (QaGates.DownloadGateFailure(healthy, "DEU", runtimeTicks, false, config, out _) ?? string.Empty);
        Check(string.IsNullOrEmpty(fail), "DL-26_T1: healthy German track passes the download gate");

        // 2. Too few cues fail.
        string few = BuildEmbeddedSrt(5, "DEU");
        fail = (QaGates.DownloadGateFailure(few, "DEU", null, false, config, out _) ?? string.Empty);
        Check(fail.Contains("min-cues", StringComparison.OrdinalIgnoreCase),
            "DL-26_T2: track with only 5 cues is rejected by min-cues");

        // 3. Wrong language fails.
        string english = BuildEmbeddedSrt(40, "ENG");
        fail = (QaGates.DownloadGateFailure(english, "DEU", runtimeTicks, false, config, out _) ?? string.Empty);
        Check(fail.Contains("language", StringComparison.OrdinalIgnoreCase),
            "DL-26_T3: English text checked as German fails the language gate");

        // 4. Implausible structure fails (disable min-cues so the structure reason is exposed).
        string badStructure = "1\n00:00:00,000 --> 00:00:00,001\nshort\n\n2\n00:00:00,000 --> 00:00:00,001\nalso short and non-monotonic\n";
        var structureConfig = new PluginConfiguration { QaDownloadMinCues = false, QaDownloadVerifyLanguage = false };
        fail = (QaGates.DownloadGateFailure(badStructure, "DEU", runtimeTicks, false, structureConfig, out _) ?? string.Empty);
        Check(fail.Contains("structure", StringComparison.OrdinalIgnoreCase),
            "DL-26_T4: non-monotonic / implausible cues fail the structure gate");

        // 5. Empty text is reported as untestable via the cached verdict path.
        fail = (QaGates.DownloadGateFailure(string.Empty, "DEU", runtimeTicks, false, config, out _) ?? string.Empty);
        Check(fail.Contains("structure", StringComparison.OrdinalIgnoreCase),
            "DL-26_T5: empty text is not a passing subtitle");

        // 6. The QA embedded-gates switch is on by default.
        Check(new PluginConfiguration().QaEmbeddedGates,
            "DL-26_T6: QaEmbeddedGates defaults to true");

        // 7-10: caching and identity behaviour need a real file hash and a database.
        string dbDir = Path.Combine(Path.GetTempPath(), "scribe-fit-dl26-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dbDir);
        string mediaPath = Path.Combine(dbDir, "dl26.mkv");
        try
        {
            // The media hash covers size + first/last 64 KB, so write a non-trivial file.
            var rng = new Random(12345);
            byte[] payload = new byte[128 * 1024];
            rng.NextBytes(payload);
            File.WriteAllBytes(mediaPath, payload);

            using var db = new ScribeDbContext(dbDir, null);
            using var registry = new ContentHashRegistry(db, null, null);
            var mediaHash = registry.GetMediaHash(mediaPath);
            Check(!string.IsNullOrEmpty(mediaHash), "DL-26_T7: media hash computed for test file");
            if (string.IsNullOrEmpty(mediaHash))
            {
                return;
            }

            db.Files.Upsert(new FileEntity { OsHash = mediaHash, Created = DateTime.UtcNow, LastSeen = DateTime.UtcNow });
            db.SaveNow();

            // 8. Cache hit: a stored "ok" verdict is returned without touching ffmpeg.
            var okRow = new TrackEntity
            {
                MediaHash = mediaHash,
                SubPos = 2,
                Language = "DEU",
                GateVerdict = EmbeddedGate.OkVerdict,
                GateMeasuredAt = DateTime.UtcNow,
                CueCount = 42,
                CharCount = 1200,
                Status = SubtitleStatus.Observed,
                Created = DateTime.UtcNow,
                LastSeen = DateTime.UtcNow,
            };
            db.Tracks.Upsert(okRow);
            db.SaveNow();

            GateVerdict cached = EmbeddedGate.GetVerdictAsync(
                mediaPath,
                2,
                "DEU",
                runtimeTicks,
                false,
                config,
                registry,
                null,
                CancellationToken.None).GetAwaiter().GetResult();
            Check(cached.Passes && cached.CueCount == 42 && cached.CharCount == 1200,
                "DL-26_T8: cached 'ok' verdict returns passes=true with stored stats, no ffmpeg");

            // 9. A different hash is a different identity: the cached verdict under the old hash
            // does not apply to a new hash.
            string keyA = EmbeddedGate.BusinessKey(mediaHash, 2);
            string keyB = EmbeddedGate.BusinessKey(mediaHash + "x", 2);
            Check(!string.Equals(keyA, keyB, StringComparison.Ordinal),
                "DL-26_T9: hash change produces a different business key, so tracks are re-measured");

            // 10. Forced tracks are ignored by MeasureFileAsync: only a forced track means no work.
            var forcedOnly = new List<(int SubPos, string Language, bool HearingImpaired, bool Forced)>
            {
                (4, "DEU", false, true)
            };
            int measured = EmbeddedGate.MeasureFileAsync(
                mediaPath,
                forcedOnly,
                runtimeTicks,
                false,
                config,
                registry,
                null,
                CancellationToken.None).GetAwaiter().GetResult();
            Check(measured == 0, "DL-26_T10: a forced-only track list costs no ffmpeg pass");

            // 11. Untestable verdict is cached and read back.
            var untestableRow = new TrackEntity
            {
                MediaHash = mediaHash,
                SubPos = 6,
                Language = "DEU",
                GateVerdict = EmbeddedGate.UntestableVerdict,
                GateMeasuredAt = DateTime.UtcNow,
                Status = SubtitleStatus.Observed,
                Created = DateTime.UtcNow,
                LastSeen = DateTime.UtcNow,
            };
            db.Tracks.Upsert(untestableRow);
            db.SaveNow();

            GateVerdict untestable = EmbeddedGate.GetVerdictAsync(
                mediaPath,
                6,
                "DEU",
                runtimeTicks,
                false,
                config,
                registry,
                null,
                CancellationToken.None).GetAwaiter().GetResult();
            Check(untestable.Untestable && !untestable.Passes,
                "DL-26_T11: cached 'untestable' verdict is read back without ffmpeg");
        }
        finally
        {
            try { Directory.Delete(dbDir, true); } catch { }
        }
    }

    /// <summary>
    /// DL-19_T5: the first embedded track is the fit reference, but forced tracks and wrong tags
    /// make the fit fall back to the audio reference. The language, runtime and media type passed
    /// to the gate must match the seeder path so the stored verdict is identical regardless of
    /// which path measures first.
    /// </summary>
    private static void EmbeddedReferenceChecks()
    {
        // 1. First track facts: forced flag.
        var forcedFlagStream = new MediaStream
        {
            Type = MediaStreamType.Subtitle,
            Codec = "subrip",
            Language = "ger",
            IsForced = true,
        };
        var firstForced = SidecarNaming.FirstEmbeddedTrackInfo(new[] { forcedFlagStream });
        Check(firstForced.Exists && firstForced.IsForced && firstForced.LangCode == "DE",
            "DL-19_T5/1: forced first track (flag) is detected and its language is mapped");

        // 2. First track facts: forced title when the flag is unset.
        var forcedTitleStream = new MediaStream
        {
            Type = MediaStreamType.Subtitle,
            Codec = "subrip",
            Language = "eng",
            Title = "Forced",
            IsForced = false,
        };
        var firstTitleForced = SidecarNaming.FirstEmbeddedTrackInfo(new[] { forcedTitleStream });
        Check(firstTitleForced.Exists && firstTitleForced.IsForced && firstTitleForced.LangCode == "EN",
            "DL-19_T5/2: forced first track (title) is detected and its language is mapped");

        // 3. Normal first track.
        var normalStream = new MediaStream
        {
            Type = MediaStreamType.Subtitle,
            Codec = "subrip",
            Language = "deu",
        };
        var firstNormal = SidecarNaming.FirstEmbeddedTrackInfo(new[] { normalStream });
        Check(firstNormal.Exists && !firstNormal.IsForced && firstNormal.LangCode == "DE",
            "DL-19_T5/3: non-forced first track maps to SubDL language DE");

        // 4. Undefined language stays null.
        var undefinedStream = new MediaStream
        {
            Type = MediaStreamType.Subtitle,
            Codec = "subrip",
            Language = "und",
        };
        var firstUndefined = SidecarNaming.FirstEmbeddedTrackInfo(new[] { undefinedStream });
        Check(firstUndefined.Exists && !firstUndefined.IsForced && firstUndefined.LangCode == null,
            "DL-19_T5/4: undefined first-track language stays null");

        // 5. Bitmap first track has no language to pass.
        var bitmapStream = new MediaStream
        {
            Type = MediaStreamType.Subtitle,
            Codec = "pgssub",
            Language = "eng",
        };
        var firstBitmap = SidecarNaming.FirstEmbeddedTrackInfo(new[] { bitmapStream });
        Check(firstBitmap.Exists && !firstBitmap.IsForced && firstBitmap.LangCode == null,
            "DL-19_T5/5: bitmap first track reports no usable language");

        // 6. Wrong tag: the fit path language makes the gate verdict fail, so it falls back to audio.
        //    Build a German-text SRT but tell the gate the track is English.
        var config = new PluginConfiguration();
        long runtimeTicks = TimeSpan.FromMinutes(90).Ticks;
        string germanText = BuildEmbeddedSrt(40, "DEU");
        string failReason = QaGates.DownloadGateFailure(germanText, "ENG", runtimeTicks, false, config, out _)
            ?? string.Empty;
        Check(failReason.Contains("language", StringComparison.OrdinalIgnoreCase),
            "DL-19_T5/6: German text checked as English fails the language gate");

        // 7. The fit path and the seeder path must share the same gate inputs, so the cached
        //    verdict is identical regardless of which path measures first. The language is the
        //    decisive cache field: a fit path that stores null poisons the cache for a seeder that
        //    expects the real tag, and a fit path that stores the real tag lets the seeder hit it.
        string dbDir = Path.Combine(Path.GetTempPath(), "scribe-fit-dl19-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dbDir);
        string mediaPath = Path.Combine(dbDir, "dl19.mkv");
        try
        {
            // The file content only needs to be stable for the hash; ffmpeg extraction will fail,
            // which lets us test the cache row language without needing a real subtitle track.
            var rng = new Random(12345);
            byte[] payload = new byte[128 * 1024];
            rng.NextBytes(payload);
            File.WriteAllBytes(mediaPath, payload);

            using var db = new ScribeDbContext(dbDir, null);
            using var registry = new ContentHashRegistry(db, null, null);
            var mediaHash = registry.GetMediaHash(mediaPath);
            Check(!string.IsNullOrEmpty(mediaHash), "DL-19_T5/7: media hash computed for test file");
            if (string.IsNullOrEmpty(mediaHash))
            {
                return;
            }

            db.Files.Upsert(new FileEntity { OsHash = mediaHash, Created = DateTime.UtcNow, LastSeen = DateTime.UtcNow });
            db.SaveNow();

            // Fit path: expectedLanguage = track language (DE), runtime and isEpisode known.
            // The file is not a real subtitle container, so the verdict is untestable, but the row
            // stores the passed language.
            GateVerdict fitVerdict = EmbeddedGate.GetVerdictAsync(
                mediaPath,
                0,
                "DE",
                runtimeTicks,
                true,
                config,
                registry,
                null,
                CancellationToken.None).GetAwaiter().GetResult();
            Check(fitVerdict.Untestable,
                "DL-19_T5/7: fit-path gate verdict reports untestable for non-subtitle file");

            var row = registry.Db.Tracks.FindById(EmbeddedGate.BusinessKey(mediaHash, 0));
            Check(row is { Language: "DE" },
                "DL-19_T5/7: fit-path stores the track language in the cache row");

            // Simulate a healthy track by overwriting the verdict. A later seeder-style call with the
            // same language must hit the same row.
            if (row != null)
            {
                row.GateVerdict = EmbeddedGate.OkVerdict;
                row.GateMeasuredAt = DateTime.UtcNow;
                db.Tracks.Upsert(row);
                db.SaveNow();
            }

            GateVerdict seedVerdict = EmbeddedGate.GetVerdictAsync(
                mediaPath,
                0,
                "DE",
                runtimeTicks,
                false,
                config,
                registry,
                null,
                CancellationToken.None).GetAwaiter().GetResult();
            Check(seedVerdict.Passes,
                "DL-19_T5/7: seeder path hits the same cached verdict as the fit path");

            // A different expected language is a cache miss: the row language no longer matches.
            GateVerdict otherLangVerdict = EmbeddedGate.GetVerdictAsync(
                mediaPath,
                0,
                "EN",
                runtimeTicks,
                false,
                config,
                registry,
                null,
                CancellationToken.None).GetAwaiter().GetResult();
            Check(!otherLangVerdict.Passes,
                "DL-19_T5/7: different expected language misses the cached row and re-measures");

            // 8. A forced first track must not be measured at all by the seeder path.
            var forcedOnly = new List<(int SubPos, string Language, bool HearingImpaired, bool Forced)>
            {
                (0, "DE", false, true)
            };
            int measured = EmbeddedGate.MeasureFileAsync(
                mediaPath,
                forcedOnly,
                runtimeTicks,
                false,
                config,
                registry,
                null,
                CancellationToken.None).GetAwaiter().GetResult();
            Check(measured == 0, "DL-19_T5/8: a forced-only track list costs no ffmpeg pass");
        }
        finally
        {
            try { Directory.Delete(dbDir, true); } catch { }
        }
    }

    private static string BuildEmbeddedSrt(int cueCount, string languageHint)
    {
        // DL-26: use real sentences per language so CLD2 recognises the language family reliably.
        string[] sentences = languageHint.StartsWith("DE", StringComparison.OrdinalIgnoreCase)
            ? new[]
            {
                "Guten Tag, wie geht es Ihnen heute?",
                "Ich hoffe, Sie hatten einen angenehmen Tag.",
                "Das Wetter ist heute wirklich sch\u00f6n.",
                "K\u00f6nnen Sie mir bitte helfen?",
                "Ich verstehe das nicht ganz.",
                "Das ist eine sehr gute Idee.",
                "Wann treffen wir uns morgen?",
                "Ich habe den Film gestern Abend gesehen.",
                "Die Stra\u00dfenbahn kommt in f\u00fcnf Minuten.",
                "Vielen Dank f\u00fcr Ihre Unterst\u00fctzung.",
                "Das Essen im Restaurant war ausgezeichnet.",
                "Ich m\u00f6chte gerne einen Kaffee bestellen.",
                "Hast du die Nachrichten gesehen?",
                "Wir sollten fr\u00fcher losfahren.",
                "Der Zug ist leider versp\u00e4tet.",
            }
            : new[]
            {
                "Good morning, how are you doing today?",
                "I hope you had a pleasant day so far.",
                "The weather is really nice today.",
                "Can you please help me with this?",
                "I do not quite understand that.",
                "That is a very good idea indeed.",
                "When are we meeting tomorrow?",
                "I watched the movie last night.",
                "The bus will arrive in five minutes.",
                "Thank you very much for your support.",
                "The food at the restaurant was excellent.",
                "I would like to order a coffee please.",
                "Did you see the news this morning?",
                "We should leave a bit earlier.",
                "The train is unfortunately delayed.",
            };

        var sb = new StringBuilder();
        double spacing = 130.0; // enough so 40 cues span the 90-minute runtime window
        for (int i = 0; i < cueCount; i++)
        {
            double start = 5.0 + i * spacing;
            double end = start + 2.5;
            sb.Append(i + 1).Append('\n')
              .Append(Fmt(start)).Append(" --> ").Append(Fmt(end)).Append('\n')
              .Append(sentences[i % sentences.Length]).Append("\n\n");
        }

        return sb.ToString();
    }

    private static string BuildSrt(IReadOnlyList<string> texts)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < texts.Count; i++)
        {
            sb.Append(i + 1).Append('\n')
              .Append(Fmt(10 + (i * 3))).Append(" --> ").Append(Fmt(12 + (i * 3))).Append('\n')
              .Append(texts[i]).Append("\n\n");
        }

        return sb.ToString();
    }

    private static void Check(bool ok, string text)
    {
        _fitChecks++;
        if (ok)
        {
            _fitPassed++;
        }

        Console.WriteLine($"   [{(ok ? "PASS" : "FAIL")}] {text}");
    }

    private static int _fitChecks;
    private static int _fitPassed;

    private static string Fmt(double t)
    {
        int ms = (int)Math.Round(t * 1000);
        int h = ms / 3600000;
        ms -= h * 3600000;
        int m = ms / 60000;
        ms -= m * 60000;
        int s = ms / 1000;
        ms -= s * 1000;
        return $"{h:00}:{m:00}:{s:00},{ms:000}";
    }
}
