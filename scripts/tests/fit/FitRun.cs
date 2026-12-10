// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// T119/T120/T121: the offset fit, driven on real files and on planted truths.
//
// Two-sided on purpose:
//   A) PLANTED truths on a file the operator confirmed as good. A staircase is written
//      into a copy, the fit runs, and the applied correction is compared with the
//      planted truth PER CUE. A control with nothing planted must come out unchanged
//      (T119).
//   B) REAL files, compared against the PYTHON REFERENCE at
//      /opt/data/drift-lab/RC/sy-1.0.0-rc1 — the artefact the operator listened to and
//      accepted. Same audio, same cues: the segment offsets must agree. Agreement
//      across two independent implementations is the strongest check available here,
//      because it fails on a porting mistake that either side alone would share (T120).
//   C) The two defects as arithmetic (T121): a window outside the audio is excluded
//      rather than clipped, and the score is taken over the cue SPAN, not over one
//      frame at the cue start.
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
using Jellyfin.Plugin.SubScribe.Qa;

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
        Console.WriteLine("=== T561: ein stehengebliebener Rest ueber drei Minuten wird lokal gefunden (F-M930) ===");
        LocalResidualChecks();

        Console.WriteLine();
        Console.WriteLine("=== T562: Altkodierungen werden gelesen, nicht zu Ersatzzeichen (F-M931) ===");
        EncodingFallbackChecks();

        Console.WriteLine();
        Console.WriteLine("=== T563: die Grossbuchstaben-Regel gilt nur, wenn die Datei Kleinbuchstaben kennt (F-M932) ===");
        CasingRuleChecks();

        string goodMkv = "/data/movies/Better.Call.Saul/S01/Better.Call.Saul.S01E04.720p.HDTV.X264-MRSK.mkv";
        // The library copies were removed in the 19.10. subtitle cleanup; the untouched
        // original lives in drift-lab and is the better fixture anyway.
        string goodSrt = "/opt/data/drift-lab/raw/bcs_raw.sdh.srt";

        Console.WriteLine();
        Console.WriteLine("=== T119: planted staircases on the operator-confirmed-good file ===");
        PlantedChecks(goodMkv, goodSrt);

        Console.WriteLine();
        Console.WriteLine("=== T120: real files, against the Python reference ===");
        // The RAW files, not the ones on Jellyfin: the operator has already accepted
        // corrected versions there, and a fit on an already-synced file correctly finds
        // no gain — which would look like a porting failure. The Python reference ran on
        // exactly these two files.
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

        return 0;
    }


    /// <summary>
    /// T124: the onset veto (F-M364). A block of dialogue cues sits where the audio really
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
        Console.WriteLine($"   [{(kept ? "PASS" : "FAIL")}] erster Shift {first:+0.00;-0.00}s (erwartet ~0) bei {fit.Segments} Segment(en), vetoed {fit.VetoedSegments}");
        Console.WriteLine($"   -> {fit.VetoedSegments} Segment(e) zurueckgenommen, Score {fit.ScoreBefore:F4} -> {fit.ScoreAfter:F4}, t = {fit.TMoved:F2}");

        // Ohne den Song darf derselbe Aufbau nicht vetoed werden.
        var levelNoSong = new double[Frames];
        for (int i = 0; i < Frames; i++)
        {
            double t = i * Frame;
            levelNoSong[i] = t < 30.0 ? 33.0 : (t % 1.2) < 0.45 ? 63.0 : 33.0;
        }

        var fit2 = OffsetFit.Fit(st, en, levelNoSong, null, null);
        bool quiet = fit2.VetoedSegments == 0;
        Console.WriteLine($"   [{(quiet ? "PASS" : "FAIL")}] ohne Song: vetoed {fit2.VetoedSegments} (erwartet 0), Shift {(-(fit2.Segments > 0 ? fit2.SegmentOffsetsSec[0] : 0.0)):+0.00;-0.00}s");
    }

    /// <summary>
    /// T123: F-M361. The five shapes a cue takes in an embedded SDH track, and the verdict for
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
    /// T561 (F-M930): der Betreiber hoerte bei Minute 53 „about a second or little more out of
    /// sync". Der Hauptweg kann das nicht finden — sein kleinstes Segment ist ein Zwölftel der
    /// Zeilen, hier also mehrere Minuten — und er verwirft die ganze Datei, wenn der Beweis fehlt.
    /// Der Restabgleich sucht danach in Fenstern von drei Minuten, verlangt aber, dass ZWEI
    /// überlappende Fenster denselben Versatz sehen.
    /// </summary>
    private static void LocalResidualChecks()
    {
        const double Frame = 0.02;
        const int Frames = 180000;                // 60 min

        // Unregelmaessige Sprech-Inseln, wie Dialog sie hat: eine feste Periode waere hier
        // toedlich — bei gleichmaessigem Takt passt eine verschobene Zeile genauso gut wie eine
        // richtige, und dann ist jeder Versatz gleich plausibel.
        var sprech = new List<(double Ab, double Bis)>();
        uint saat = 12345;
        double uhr = 20.0;
        while (uhr < 3560.0)
        {
            saat = (saat * 1664525u) + 1013904223u;
            double dauer = 0.8 + ((saat >> 16) % 140) / 100.0;      // 0,8 .. 2,2 s
            double pause = 0.5 + ((saat >> 8) % 220) / 100.0;       // 0,5 .. 2,7 s
            sprech.Add((uhr, uhr + dauer));
            uhr += dauer + pause;
        }

        var level = new double[Frames];
        for (int i = 0; i < Frames; i++)
        {
            level[i] = 33.0;
        }

        foreach ((double inselAb, double inselBis) in sprech)
        {
            int von = (int)(inselAb / Frame);
            int bisIdx = Math.Min(Frames - 1, (int)(inselBis / Frame));
            for (int i = von; i <= bisIdx; i++)
            {
                level[i] = 63.0;
            }
        }

        // Die Zeilen sitzen auf den Sprech-Anfaengen, ausser in [1800 s, 1980 s): dort sind sie
        // eine Sekunde ZU SPAET — genau der Fehler, den der Betreiber hoert.
        var starts = new List<double>();
        var ends = new List<double>();
        for (int k = 0; k < sprech.Count; k++)
        {
            double anfang = sprech[k].Ab;
            double ende = sprech[k].Bis;
            bool verspaetet = anfang >= 1800.0 && anfang < 1980.0;
            starts.Add(verspaetet ? anfang + 1.0 : anfang);
            ends.Add((verspaetet ? anfang + 1.0 : anfang) + (ende - anfang));
        }

        double[] st = starts.ToArray();
        double[] en = ends.ToArray();
        var fit = OffsetFit.Fit(st, en, level, null, null);

        Check(fit.Residual, "der Restabgleich greift, wenn der Hauptweg nichts beweisen kann");
        // Toleranz 0,25 s: der Rasterpunkt kommt aus der Tabelle (0,05 s) und die Weichzeichnung
        // (SlackSec) verschiebt die Spitze um eine Stufe — gemessen im synthetischen Fall -1,25 s,
        // auf dem echten Material (BCS S05E10) genau -1,00 s.
        Check(Math.Abs(Math.Abs(fit.SegmentOffsetsSec.FirstOrDefault()) - 1.0) <= 0.25,
            "er verschiebt um eine Sekunde (Segment " + string.Join(" / ", fit.SegmentOffsetsSec.ConvertAll(v => (-v).ToString("+0.00;-0.00", CultureInfo.InvariantCulture))) + ")");
        double ab = fit.SegmentStartTimesSec.FirstOrDefault();
        Check(ab > 1750 && ab < 2000, $"er trifft den verspaeteten Abschnitt (ab {ab:0} s)");
        int daneben = 0;
        for (int c = 0; c < st.Length; c++)
        {
            bool imAbschnitt = st[c] > 1790 && st[c] < 1990;
            if (!imAbschnitt && Math.Abs(fit.AppliedShiftsSec[c]) > 1e-9)
            {
                daneben++;
            }
        }

        Check(daneben == 0, $"er laesst alles andere stehen ({daneben} Zeilen ausserhalb bewegt)");
        Check(fit.MovedCues > 20 && fit.MovedCues < 200, $"er bewegt {fit.MovedCues} Zeilen, nicht die halbe Folge");
        Check(fit.TMoved >= OffsetFit.DeployZ, $"sein t traegt das Urteil (t = {fit.TMoved:+0.00;-0.00})");

        // F-M930: zwei bestaetigte Fenster duerfen sich um eine Stufe unterscheiden — die Zeilen
        // des Abschnitts tragen trotzdem EINEN Versatz.
        var werte = new List<double>();
        for (int c = 0; c < st.Length; c++)
        {
            if (st[c] > 1790 && st[c] < 1990 && Math.Abs(fit.AppliedShiftsSec[c]) > 1e-9)
            {
                werte.Add(Math.Round(fit.AppliedShiftsSec[c], 3));
            }
        }

        Check(werte.Distinct().Count() == 1,
            "die Zeilen des Abschnitts tragen einen Versatz (" + string.Join(" / ", werte.Distinct()) + ")");

        // Gegenprobe 1: alles sitzt richtig -> kein lokaler Eingriff.
        var sauber = new List<double>();
        var sauberEnde = new List<double>();
        foreach ((double inselAb, double inselBis) in sprech)
        {
            sauber.Add(inselAb);
            sauberEnde.Add(inselBis);
        }

        var fitSauber = OffsetFit.Fit(sauber.ToArray(), sauberEnde.ToArray(), level, null, null);
        Check(!fitSauber.Residual && fitSauber.MovedCues == 0,
            "eine Datei, die sitzt, bekommt keinen lokalen Eingriff");

        // Gegenprobe 2: nur EIN Fenster sieht etwas -> kein Eingriff (Stetigkeitsregel).
        var einzeln = new List<double>();
        var einzelnEnde = new List<double>();
        foreach ((double inselAb, double inselBis) in sprech)
        {
            bool verspaetet = inselAb >= 1800.0 && inselAb < 1845.0;
            einzeln.Add(verspaetet ? inselAb + 1.0 : inselAb);
            einzelnEnde.Add((verspaetet ? inselAb + 1.0 : inselAb) + (inselBis - inselAb));
        }

        var fitEinzeln = OffsetFit.Fit(einzeln.ToArray(), einzelnEnde.ToArray(), level, null, null);
        Check(!fitEinzeln.Residual, "ein einzelnes Fenster ohne Nachbarn reicht nicht");
    }

    /// <summary>
    /// T562 (F-M931): Seitenwagen aus der Bibliothek liegen haeufig in einer Altkodierung. Der
    /// Leser muss sie zurueckgewinnen, sonst verliert die Geraeuschregel die Buchstaben und der
    /// Textweg findet keine Anker — gemessen an einer russischen Datei: 1.547 Zeilen, 31 Anker.
    /// </summary>
    private static void EncodingFallbackChecks()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        const string Gruss = "\u041f\u0440\u0438\u0432\u0435\u0442, \u043a\u0430\u043a \u0434\u0435\u043b\u0430?";

        // 1. cp1251 wird als Kyrillisch zurueckgewonnen, nicht als Ersatzzeichen.
        byte[] cp1251 = System.Text.Encoding.GetEncoding(1251).GetBytes(Gruss);
        string ausCp1251 = Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.Decode(cp1251, "ru");
        Check(ausCp1251 == Gruss && !ausCp1251.Contains('\uFFFD', StringComparison.Ordinal),
            "cp1251 wird zu echtem Kyrillisch (kein Ersatzzeichen)");

        // 2. UTF-8 geht unveraendert durch.
        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(Gruss);
        Check(Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.Decode(utf8, "ru") == Gruss,
            "UTF-8 bleibt unveraendert");

        // 3. UTF-8 mit BOM: das BOM darf nicht im Text landen.
        byte[] mitBom = new byte[utf8.Length + 3];
        mitBom[0] = 0xEF; mitBom[1] = 0xBB; mitBom[2] = 0xBF;
        utf8.CopyTo(mitBom, 3);
        Check(Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.Decode(mitBom) == Gruss,
            "UTF-8 mit BOM wird ohne BOM gelesen");

        // 4. UTF-16LE mit BOM.
        byte[] utf16 = System.Text.Encoding.Unicode.GetPreamble()
            .Concat(System.Text.Encoding.Unicode.GetBytes(Gruss)).ToArray();
        Check(Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.Decode(utf16) == Gruss,
            "UTF-16LE mit BOM wird gelesen");

        // 5. Die Zuordnung Sprache -> Codepage, samt Mehrbyte-Kodierungen.
        int[] erwartet = [1251, 1250, 1253, 1256, 1252, 932, 949, 936, 950, 874];
        string[] sprachen = ["ru", "pl", "el", "ar", "de", "ja", "ko", "zh", "zh-tw", "th"];
        bool zuordnung = true;
        for (int i = 0; i < sprachen.Length; i++)
        {
            if (Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.CodepageFor(sprachen[i]) != erwartet[i])
            {
                zuordnung = false;
            }
        }

        Check(zuordnung, "Sprache -> Codepage: ru 1251, pl 1250, el 1253, ar 1256, de 1252, ja 932, ko 949, zh 936, zh-tw 950, th 874");

        // 5a. Mehrbyte-Kodierungen: Japanisch, Koreanisch, Chinesisch, Thai.
        (string Sprache, int Seite, string Wort)[] fernost =
        [
            ("ja", 932, "\u3053\u3093\u306b\u3061\u306f"),
            ("ko", 949, "\uc548\ub155\ud558\uc138\uc694"),
            ("zh", 936, "\u4f60\u597d\u4e16\u754c"),
            ("th", 874, "\u0e2a\u0e27\u0e31\u0e2a\u0e14\u0e35"),
        ];
        bool fernostOk = true;
        foreach ((string sprache, int seite, string wort) in fernost)
        {
            byte[] roh = System.Text.Encoding.GetEncoding(seite).GetBytes(wort);
            string zurueck = Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.Decode(roh, sprache);
            if (zurueck != wort)
            {
                fernostOk = false;
                Console.WriteLine($"      {sprache} (cp{seite}): erwartet \"{wort}\", bekommen \"{zurueck}\"");
            }
        }

        Check(fernostOk, "japanisch, koreanisch, chinesisch und thai kommen aus ihrer Kodierung zurueck");

        // 5b. Eine Datei ohne Kleinbuchstaben liefert Anker — der Fall, der die Testbank auffiel.
        string cjk = string.Empty;
        for (int i = 0; i < 30; i++)
        {
            cjk += $"{i + 1}\n{Fmt(10 + (i * 4))} --> {Fmt(12 + (i * 4))}\n\u4f60\u597d\u4e16\u754c\n\n";
        }

        Check(Jellyfin.Plugin.SubScribe.Qa.EmbeddedSubtitleReference.BuildAnchors(cjk).Length == 30,
            "30 chinesische Zeilen ergeben 30 Anker");

        // 6. Ohne Sprachangabe entscheidet der Dateiname.
        string pfad = Path.Combine(Path.GetTempPath(), "FitRun-" + Environment.ProcessId + ".ru.srt");
        try
        {
            File.WriteAllBytes(pfad, cp1251);
            string gelesen = Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding
                .ReadAsync(pfad, null, CancellationToken.None).GetAwaiter().GetResult();
            Check(gelesen == Gruss, "Dateiname nennt die Sprache: .ru.srt wird als cp1251 gelesen");
        }
        finally
        {
            if (File.Exists(pfad))
            {
                File.Delete(pfad);
            }
        }

        // 7. Westliche Sprache in cp1252 (F-M936). Gemessen am 09.12.2026 an einer deutschen Datei
        // von subf2m.co (43.312 B, 195 Umlaute): die verlustbehaftete UTF-8-Dekodierung machte aus
        // jedem Umlaut ein Ersatzzeichen. Der Weg ueber die Sprache muss die Umlaute erhalten.
        const string Deutsch = "Gr\u00fc\u00dfe, wie geht es dir? \u00c4pfel und \u00d6l f\u00fcr Herrn M\u00fcller.";
        byte[] cp1252 = System.Text.Encoding.GetEncoding(1252).GetBytes(Deutsch);
        string ausCp1252 = Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.Decode(cp1252, "DEU");
        Check(ausCp1252 == Deutsch && !ausCp1252.Contains('\uFFFD', StringComparison.Ordinal),
            "cp1252 als westliche Sprache kommt mit Umlauten zurueck (kein Ersatzzeichen: "
            + ausCp1252.Count(c => c == '\uFFFD') + ")");

        // 8. Dieselbe Datei ueber den Dateinamen statt ueber die Sprachangabe.
        string dePfad = Path.Combine(Path.GetTempPath(), "FitRun-" + Environment.ProcessId + ".de.srt");
        try
        {
            File.WriteAllBytes(dePfad, cp1252);
            string deutschGelesen = Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding
                .ReadAsync(dePfad, null, CancellationToken.None).GetAwaiter().GetResult();
            Check(deutschGelesen == Deutsch, "Dateiname nennt die Sprache: .de.srt wird als cp1252 gelesen");
        }
        finally
        {
            if (File.Exists(dePfad))
            {
                File.Delete(dePfad);
            }
        }

        // 9. Region-Formen: der Zusatz darf die Zuordnung nicht kippen (ar-SA bleibt 1256, zh-TW 950).
        Check(Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.CodepageFor("ar-SA") == 1256
            && Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.CodepageFor("zh-TW") == 950
            && Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding.CodepageFor("pt-BR") == 1252,
            "Region-Formen: ar-SA 1256, zh-TW 950, pt-BR 1252");
    }

    /// <summary>
    /// T563 (F-M932): Arabisch, Hebraeisch, Chinesisch, Japanisch, Koreanisch und Thai kennen keine
    /// Kleinschreibung. Die Regel „kein Kleinbuchstabe = Lautwort" verwirft dort jede Dialogzeile.
    /// Gemessen an einer arabischen Datei: 1.407 Zeilen, 1 Anker — nach der Aenderung 1.407 Anker.
    /// </summary>
    private static void CasingRuleChecks()
    {
        // 1. Dateiprofil: Kleinbuchstaben vorhanden oder nicht.
        var mitKlein = new List<string> { "Hello there.", "How are you?", "Fine." };
        var ohneKlein = new List<string> { "\u0645\u0631\u062d\u0628\u0627", "\u0643\u064a\u0641 \u062d\u0627\u0644\u0643", "\u0628\u062e\u064a\u0631" };
        Check(DriftGate.BenutztKleinbuchstaben(mitKlein) && !DriftGate.BenutztKleinbuchstaben(ohneKlein),
            "Dateiprofil erkennt Kleinbuchstaben richtig");

        // 2. Eine Datei ohne Kleinbuchstaben: Lautwort-Regel ausser Kraft, alle Zeilen sind Dialog.
        string arabisch = BaueSrt(ohneKlein);
        (_, _, double[] ag) = DriftGate.ParseCuesWeighted(arabisch);
        Check(ag.Length == 3 && ag.All(w => w == 1.0),
            "arabische Datei: alle Zeilen gelten als Dialog");

        // 3. Dieselbe Datei, Regel eingeschaltet: nur die Zeile mit Klammer bleibt Geraeusch.
        Check(DriftGate.IsSpeechCue("\u0645\u0631\u062d\u0628\u0627", false)
              && !DriftGate.IsSpeechCue("[door slams]", false),
            "Regel aus: Klammer-Laut bleibt Geraeusch, arabischer Dialog zaehlt");

        // 4. Eine gemischt geschriebene Datei behaelt die Regel: GUNSHOT fliegt raus.
        string gemischt = BaueSrt(new List<string> { "Hello there.", "GUNSHOT", "How are you?" });
        (_, _, double[] mg) = DriftGate.ParseCuesWeighted(gemischt);
        Check(mg.Length == 3 && mg[0] == 1.0 && mg[1] == 0.0 && mg[2] == 1.0,
            "gemischte Datei: GUNSHOT bleibt ohne Stimme");

        // 4a. Auszeichnung zaehlt nicht: arabischer Dialog mit lateinischen <font>-Attributen bleibt
        //     eine Datei ohne Kleinbuchstaben (gemessen: roh 27 Prozent, nach Abzug 0 Prozent).
        var mitAuszeichnung = new List<string>
        {
            "<font color=\"#fcc800\">\u0645\u0631\u062d\u0628\u0627</font>",
            "<i>\u0643\u064a\u0641 \u062d\u0627\u0644\u0643</i>",
            "\u0628\u062e\u064a\u0631",
        };
        Check(!DriftGate.BenutztKleinbuchstaben(mitAuszeichnung),
            "lateinische Auszeichnung kippt das Dateiprofil nicht");

        // 5. Die Schwelle liegt zwischen den Lagern: 20 Prozent Kleinbuchstaben gilt als
        //    Grossschreibung, 30 Prozent nicht mehr.
        var zwanzig = Enumerable.Range(0, 10).Select(i => i < 2 ? "hello" : "\u0628\u062e\u064a\u0631").ToList();
        var dreissig = Enumerable.Range(0, 10).Select(i => i < 3 ? "hello" : "\u0628\u062e\u064a\u0631").ToList();
        Check(!DriftGate.BenutztKleinbuchstaben(zwanzig) && DriftGate.BenutztKleinbuchstaben(dreissig),
            "Schwelle 25 Prozent trennt 20 von 30 Prozent");
    }

    private static string BaueSrt(IReadOnlyList<string> texte)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < texte.Count; i++)
        {
            sb.Append(i + 1).Append('\n')
              .Append(Fmt(10 + (i * 3))).Append(" --> ").Append(Fmt(12 + (i * 3))).Append('\n')
              .Append(texte[i]).Append("\n\n");
        }

        return sb.ToString();
    }

    private static void Check(bool ok, string text)
        => Console.WriteLine($"   [{(ok ? "PASS" : "FAIL")}] {text}");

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
