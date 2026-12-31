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
using System.Globalization;

namespace Jellyfin.Plugin.SubScribe.Qa;

/// <summary>
/// DL-19: the fit of a subtitle against the embedded subtitle of the same file —
/// over LINE STARTS, not over a loud/quiet mask.
/// </summary>
/// <remarks>
/// WHY NOT OVER A MASK (measured, not assumed): <see cref="DriftVerdict"/> records the
/// attempts that were discarded before this solution — "binary mask cross-correlation (found ±25 s
/// jumps in the clean file, scatter 12.7 s)". A mask from the reference text is exactly the same
/// mistake in a new form: in dense speech the lines merge into one continuous block, and
/// a line shifted by 1.8 s still lies inside it. That is why on 06.12.2026 the text fit for
/// two of three episodes came to t = 0, although the truth was known.
/// <para>
/// THE APPROACH THAT WORKED THEN: the ANCHOR. For a line at t, the last speech start before it
/// counts, and the distance τ = t − anchor is scored. An anchor AFTER the line is implausible —
/// a subtitle does not announce the voice in advance — and is penalised. The distance to the
/// NEAREST start is wrong: in dense speech one is always almost next to it, the score flattens
/// out, and the shift lands anywhere (measured +10.70 s against a truth of +4.65 s).
/// </para>
/// <para>
/// AND THE NUMBER OF PIECES IS LIMITED: "with a free offset per segment, each extra boundary pays
/// for itself, so k pins to its upper limit whatever the data" — free pieces overfit
/// structurally. On 06.12.2026 an already fitting subtitle came out as a 4-piece fit. That is why
/// this fit knows only ONE or TWO pieces, and the second has to earn its gain.
/// </para>
/// </remarks>
public static class AnchorFit
{
    /// <summary>Grid width of the shift (seconds). Text needs no audio grid.</summary>
    public const double GridSec = 0.05;

    /// <summary>Largest shift that is searched (seconds).</summary>
    public const double MaxOffsetSec = 20.0;

    /// <summary>This far an anchor may lie behind the line before it no longer counts.</summary>
    public const double AheadToleranceSec = 0.45;

    /// <summary>From here on the fit behind an anchor drops to 0.</summary>
    public const double BehindDecaySec = 0.90;

    /// <summary>Minimum gain an additional cut has to bring.</summary>
    public const double SplitGain = 0.03;

    /// <summary>From this shift on the fit has to prove the intervention (seconds).</summary>
    public const double GainGateFromSec = 1.0;

    /// <summary>
    /// Minimum fit gain for a large shift. Operator decision 06.12.2026
    /// ("OK on the gain hurdle"), lowered to 0.15 on 07.12.2026 ("lower to 0.15 for audio and
    /// text fit"). Measured in the test run: the four usable adjustments sat at 0.59–0.60
    /// gain, the three outliers at 0.07–0.19 — among them a constantly shifted subtitle with
    /// +19.90 s. Small corrections under one second are harmless and do not need the hurdle
    /// at all.
    /// <para>
    /// Why 0.15: the run on 07.12.2026 (10:50–11:58) refused 29 cases at this hurdle. Their
    /// shifts lay between 4.1 and 16.7 s, their gains between 0.01 and 0.30 — at a
    /// <b>median of 0.20</b>. An ad break explains an offset of five to thirteen seconds
    /// and still leaves the fit below 0.30; so the hurdle did not expose these cases as foreign
    /// but rejected them as unconfirmed. At 0.15, 24 of the 29 pass.
    /// </para>
    /// </summary>
    public const double MinGainForLongShift = 0.15;

    /// <summary>Smallest number of lines per piece — below that a separate offset is not proven.</summary>
    public const int MinCuesPerSegment = 20;

    /// <summary>
    /// Maximum number of pieces. Ad blocks produce several jumps; eight covers an episode with
    /// several insertions without throwing the door wide open to free choice again.
    /// </summary>
    public const int MaxSegments = 8;

    /// <summary>Result of a text fit.</summary>
    /// <param name="Ran">True when a verdict is present.</param>
    /// <param name="SegmentOffsetsSec">Shift per piece (negative = pull forward).</param>
    /// <param name="SegmentStartCue">First line per piece.</param>
    /// <param name="MovedCues">Lines that move at all.</param>
    /// <param name="TMoved">Significance over the moved lines.</param>
    /// <param name="ScoreBefore">Mean fit without shift.</param>
    /// <param name="ScoreAfter">Mean fit with shift.</param>
    /// <param name="SkipReason">Reason when no verdict is present.</param>
    public readonly record struct FitResult(
        bool Ran,
        IReadOnlyList<double> SegmentOffsetsSec,
        IReadOnlyList<int> SegmentStartCue,
        int MovedCues,
        double TMoved,
        double ScoreBefore,
        double ScoreAfter,
        string? SkipReason);

    /// <summary>
    /// Fits candidate lines against the line starts of the reference.
    /// </summary>
    /// <param name="cueStarts">Starts of the candidate lines, ascending.</param>
    /// <param name="cueWeights">Weight per line (0 = sound description, does not count).</param>
    /// <param name="anchors">Starts of the speech lines from the reference, ascending.</param>
    /// <returns>The result.</returns>
    public static FitResult Fit(double[] cueStarts, double[] cueWeights, double[] anchors)
    {
        int[] rows = SpeechLines(cueStarts, cueWeights);
        if (rows.Length < 40)
        {
            return Empty($"only {rows.Length} spoken cue(s)");
        }

        if (anchors.Length < 20)
        {
            return Empty($"only {anchors.Length} anchor(s) in the reference");
        }

        // Fit per line and shift, computed once.
        int schritte = (int)Math.Round(2 * MaxOffsetSec / GridSec) + 1;
        var passung = new double[rows.Length, schritte];
        for (int z = 0; z < rows.Length; z++)
        {
            for (int k = 0; k < schritte; k++)
            {
                double verschiebung = -MaxOffsetSec + k * GridSec;
                passung[z, k] = Passung(cueStarts[rows[z]] + verschiebung, anchors);
            }
        }

        int nullIndex = (int)Math.Round(MaxOffsetSec / GridSec);
        double ohne = median(passung, 0, rows.Length, nullIndex);

        // RECURSIVE SPLITTING (operator note 06.12.2026: "Why 2 pieces? We constantly have
        // multiple blocks because of ads"). Ad blocks produce several jumps in one
        // episode, not one. That is why every section is checked again, and a cut is only
        // placed when it clearly raises the gain — otherwise free choice overfits (see above).
        var pieceList = new List<(int From, int Index)>();
        Teilen(passung, 0, rows.Length, 0, pieceList);
        pieceList.Sort((a, b) => a.From.CompareTo(b.From));

        var offsets = new List<double>();
        var starts = new List<int>();
        foreach ((int startingAt, int index) in pieceList)
        {
            offsets.Add(Verschiebung(index));
            starts.Add(rows[startingAt]);
        }

        (double Gewinn, int Index) bestes = BestPiece(passung, 0, rows.Length);
        double gewinnEin = bestes.Gewinn - ohne;

        // Significance over the lines that move: gain per line, mean ÷ standard error.
        var gewinne = new List<double>();
        for (int z = 0; z < rows.Length; z++)
        {
            int pieceValue = 0;
            for (int s = 0; s < starts.Count; s++)
            {
                if (z >= starts[s])
                {
                    pieceValue = s;
                }
            }

            int k = (int)Math.Round((offsets[pieceValue] + MaxOffsetSec) / GridSec);
            double beforeNow = passung[z, nullIndex];
            double afterwards = passung[z, k];
            if (Math.Abs(offsets[pieceValue]) > 1e-9)
            {
                gewinne.Add(afterwards - beforeNow);
            }
        }

        double t = 0;
        if (gewinne.Count > 1)
        {
            double mean = 0;
            foreach (double g in gewinne)
            {
                mean += g;
            }

            mean /= gewinne.Count;
            double varianz = 0;
            foreach (double g in gewinne)
            {
                varianz += (g - mean) * (g - mean);
            }

            varianz = Math.Max(varianz / (gewinne.Count - 1), 0.0);
            double se = Math.Sqrt(varianz / gewinne.Count);
            t = se > 0 ? mean / se : 0.0;
        }

        double withValue = 0;
        for (int s = 0; s < starts.Count; s++)
        {
            int bis = s + 1 < starts.Count ? starts[s + 1] : rows.Length;
            withValue += median(passung, starts[s], bis, (int)Math.Round((offsets[s] + MaxOffsetSec) / GridSec))
                   * (bis - starts[s]);
        }

        withValue /= rows.Length;

        bool allZero = true;
        foreach (double v in offsets)
        {
            allZero &= Math.Abs(v) < 1e-9;
        }

        if (allZero)
        {
            return new FitResult(true, offsets, starts, 0, 0, ohne, ohne, "nothing moved");
        }

        _ = gewinnEin;
        return new FitResult(true, offsets, starts, gewinne.Count, t, ohne, withValue, null);
    }

    /// <summary>
    /// True when the fit proves a large shift — or the shift is small enough
    /// that it cannot break anything.
    /// </summary>
    /// <param name="result">Result of the fit.</param>
    /// <returns>True when it may be applied.</returns>
    public static bool BackedByGain(FitResult result)
    {
        double groesste = 0;
        foreach (double v in result.SegmentOffsetsSec)
        {
            groesste = Math.Max(groesste, Math.Abs(v));
        }

        return groesste <= GainGateFromSec || result.ScoreAfter - result.ScoreBefore >= MinGainForLongShift;
    }

    /// <summary>
    /// One shift per line (for the sound lines too, they inherit their neighbour line) —
    /// as <c>SubtitleSync.ShiftByStaircasePerCue</c> needs them.
    /// </summary>
    /// <param name="cueCount">Number of lines in the subtitle.</param>
    /// <param name="result">Result of the fit.</param>
    /// <returns>Shift per line.</returns>
    public static double[] ShiftsPerCue(int cueCount, FitResult result)
    {
        var verschiebungen = new double[cueCount];
        for (int i = 0; i < cueCount; i++)
        {
            int pieceValue = 0;
            for (int s = 0; s < result.SegmentStartCue.Count; s++)
            {
                if (i >= result.SegmentStartCue[s])
                {
                    pieceValue = s;
                }
            }

            verschiebungen[i] = result.SegmentOffsetsSec[pieceValue];
        }

        return verschiebungen;
    }

    private static FitResult Empty(string reason) => new(false, [], [], 0, 0, 0, 0, reason);

    private static int[] SpeechLines(double[] starts, double[] weights)
    {
        var list = new List<int>();
        for (int i = 0; i < starts.Length; i++)
        {
            if (i < weights.Length && weights[i] <= 0)
            {
                continue; // music or sound description: no speech time
            }

            list.Add(i);
        }

        return list.ToArray();
    }

    /// <summary>
    /// Fit of a line position against the anchors: 1 when a reference start is almost hit,
    /// falling to 0. An anchor BEHIND the line does not count as a hit (asymmetry).
    /// </summary>
    private static double Passung(double time, double[] anchors)
    {
        int i = Array.BinarySearch(anchors, time);
        if (i < 0)
        {
            i = ~i;
        }

        double beste = 0;
        // The next anchor before and the next one after.
        for (int j = Math.Max(i - 2, 0); j < Math.Min(i + 2, anchors.Length); j++)
        {
            double abstand = time - anchors[j];
            if (abstand < -AheadToleranceSec)
            {
                continue; // anchor lies clearly behind the line — no hit
            }

            // NO PLATEAU: there used to be full marks for everything within ±0.45 s, and then the
            // maximum is a step and the search takes its edge — measured, every fit was
            // 0.4 s off because of it (06.12.2026: expected −2.40 / measured −2.80). Now the maximum
            // is a peak at distance 0.
            double value;
            if (abstand >= 0)
            {
                value = Math.Max(0.0, 1.0 - (abstand / BehindDecaySec));
            }
            else
            {
                // anchor just BEHIND the line: count half, so that the peak stays unambiguous.
                value = 0.9 * Math.Max(0.0, 1.0 + (abstand / AheadToleranceSec));
            }

            if (value > beste)
            {
                beste = value;
            }
        }

        return beste;
    }

    private static double Verschiebung(int index) => -MaxOffsetSec + index * GridSec;

    private static double median(double[,] passung, int startingAt, int bis, int index)
    {
        if (bis <= startingAt)
        {
            return 0;
        }

        double runningSum = 0;
        for (int z = startingAt; z < bis; z++)
        {
            runningSum += passung[z, index];
        }

        return runningSum / (bis - startingAt);
    }

    private static (double Gewinn, int Index) BestPiece(double[,] passung, int startingAt, int bis)
    {
        int schritte = passung.GetLength(1);
        double beste = double.NegativeInfinity;
        int besterIndex = 0;
        for (int k = 0; k < schritte; k++)
        {
            double value = median(passung, startingAt, bis, k);
            if (value > beste)
            {
                beste = value;
                besterIndex = k;
            }
        }

        return (beste, besterIndex);
    }

    /// <summary>
    /// Splits a section recursively as long as a cut clearly raises the gain.
    /// </summary>
    /// <param name="passung">Fit per line and shift.</param>
    /// <param name="from">First speech line of the section.</param>
    /// <param name="bis">First line AFTER the section.</param>
    /// <param name="tiefe">Current depth (limits the number of pieces).</param>
    /// <param name="target">Pieces found.</param>
    private static void Teilen(double[,] passung, int startingAt, int bis, int tiefe, List<(int From, int Index)> target)
    {
        if (tiefe >= MaxSegments || bis - startingAt < 2 * MinCuesPerSegment)
        {
            target.Add((startingAt, BestPiece(passung, startingAt, bis).Index));
            return;
        }

        (double Gewinn, int Index) singleResult = BestPiece(passung, startingAt, bis);

        double besterGewinn = double.NegativeInfinity;
        int besterTrenner = -1;
        int bestLeft = 0;
        int bestRight = 0;
        for (int s = startingAt + MinCuesPerSegment; s <= bis - MinCuesPerSegment; s++)
        {
            (double lg, int li) = BestPiece(passung, startingAt, s);
            (double rg, int ri) = BestPiece(passung, s, bis);
            double value = (lg * (s - startingAt) + rg * (bis - s)) / (bis - startingAt);
            if (value > besterGewinn)
            {
                besterGewinn = value;
                besterTrenner = s;
                bestLeft = li;
                bestRight = ri;
            }
        }

        if (besterTrenner < 0 || besterGewinn - singleResult.Gewinn < SplitGain)
        {
            target.Add((startingAt, singleResult.Index));
            return;
        }

        Teilen(passung, startingAt, besterTrenner, tiefe + 1, target);
        Teilen(passung, besterTrenner, bis, tiefe + 1, target);
    }
}
