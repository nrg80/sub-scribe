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
/// F-M913: der Fit eines Untertitels gegen den eingebetteten Untertitel derselben Datei —
/// über ZEILENANFÄNGE, nicht über eine laut/leise-Maske.
/// </summary>
/// <remarks>
/// WARUM NICHT ÜBER EINE MASKE (gemessen, nicht vermutet): <see cref="DriftVerdict"/> hält die
/// Versuche fest, die vor dieser Lösung verworfen wurden — „binärmask cross-correlation (found ±25 s
/// jumps in the clean file, scatter 12.7 s)". Eine Maske aus dem Referenztext ist genau derselbe
/// Fehler in neuer Form: bei dichter Rede verschmelzen die Zeilen zu einem durchgehenden Block, und
/// eine um 1,8 s verschobene Zeile liegt weiterhin darin. Deshalb kam am 06.12.2026 der Textfit für
/// zwei von drei Folgen auf t = 0, obwohl die Wahrheit bekannt war.
/// <para>
/// DER ANSATZ, DER DAMALS TRUG: der ANKER. Für eine Zeile bei t zählt der letzte Sprech-Anfang
/// davor, und der Abstand τ = t − Anker wird bewertet. Ein Anker NACH der Zeile ist unplausibel —
/// ein Untertitel sagt die Stimme nicht vorher — und wird bestraft. Der Abstand zum NÄCHSTGELEGENEN
/// Anfang ist falsch: in dichter Rede liegt immer einer fast daneben, die Bewertung flacht ab, und
/// die Verschiebung landet irgendwo (gemessen +10,70 s bei Wahrheit +4,65 s).
/// </para>
/// <para>
/// UND DIE ANZAHL DER STÜCKE IST BEGRENZT: „with a free offset per segment, each extra boundary pays
/// for itself, so k pins to its upper limit whatever the data" — freie Stücke überfitten
/// strukturell. Am 06.12.2026 kam ein bereits passender Untertitel als 4-Stück-Fit heraus. Deshalb
/// kennt dieser Fit nur EIN oder ZWEI Stücke, und das zweite muss sich den Gewinn verdienen.
/// </para>
/// </remarks>
public static class AnchorFit
{
    /// <summary>Rasterweite der Verschiebung (Sekunden). Text braucht kein Ton-Raster.</summary>
    public const double GridSec = 0.05;

    /// <summary>Größte Verschiebung, die gesucht wird (Sekunden).</summary>
    public const double MaxOffsetSec = 20.0;

    /// <summary>So weit darf ein Anker hinter der Zeile liegen, bevor er nicht mehr zählt.</summary>
    public const double AheadToleranceSec = 0.45;

    /// <summary>Ab hier fällt die Passung hinter einem Anker auf 0.</summary>
    public const double BehindDecaySec = 0.90;

    /// <summary>Mindestgewinn, den ein zusätzlicher Schnitt bringen muss.</summary>
    public const double SplitGain = 0.03;

    /// <summary>Ab dieser Verschiebung muss die Passung den Eingriff belegen (Sekunden).</summary>
    public const double GainGateFromSec = 1.0;

    /// <summary>
    /// Mindestgewinn der Passung für eine große Verschiebung. Betreiber-Entscheidung 06.12.2026
    /// („Ok zur gewinn Huerde“), am 07.12.2026 auf 0,15 gesenkt („Auf 0.15 senken für audio und
    /// textfit“). Gemessen im Testlauf: die vier brauchbaren Anpassungen lagen bei 0,59–0,60
    /// Gewinn, die drei Ausreißer bei 0,07–0,19 — darunter ein konstant verschobener Untertitel mit
    /// +19,90 s. Kleine Korrekturen unter einer Sekunde sind unschädlich und brauchen die Hürde
    /// nicht.
    /// <para>
    /// Warum 0,15: der Lauf am 07.12.2026 (10:50–11:58) lehnte 29 Fälle an dieser Hürde ab. Ihre
    /// Verschiebungen lagen bei 4,1 bis 16,7 s, ihre Gewinne bei 0,01 bis 0,30 — bei
    /// <b>Median 0,20</b>. Ein Werbeeinschnitt erklärt einen Versatz von fünf bis dreizehn Sekunden
    /// und läßt die Passung trotzdem unter 0,30; die Hürde hat diese Fälle also nicht als fremd
    /// entlarvt, sondern als unbestätigt abgewiesen. Bei 0,15 gehen 24 der 29 durch.
    /// </para>
    /// </summary>
    public const double MinGainForLongShift = 0.15;

    /// <summary>Kleinste Zeilenzahl je Stück — darunter ist ein eigener Offset nicht belegt.</summary>
    public const int MinCuesPerSegment = 20;

    /// <summary>
    /// Höchstzahl der Stücke. Werbeblöcke erzeugen mehrere Sprünge; acht deckt eine Folge mit
    /// mehreren Einschüben ab, ohne der freien Wahl wieder Tür und Tor zu öffnen.
    /// </summary>
    public const int MaxSegments = 8;

    /// <summary>Ergebnis eines Textfits.</summary>
    /// <param name="Ran">True, wenn ein Urteil vorliegt.</param>
    /// <param name="SegmentOffsetsSec">Verschiebung je Stück (negativ = nach vorn holen).</param>
    /// <param name="SegmentStartCue">Erste Zeile je Stück.</param>
    /// <param name="MovedCues">Zeilen, die sich überhaupt bewegen.</param>
    /// <param name="TMoved">Signifikanz über die bewegten Zeilen.</param>
    /// <param name="ScoreBefore">Mittlere Passung ohne Verschiebung.</param>
    /// <param name="ScoreAfter">Mittlere Passung mit Verschiebung.</param>
    /// <param name="SkipReason">Grund, wenn kein Urteil vorliegt.</param>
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
    /// Fittet Kandidatenzeilen gegen die Zeilenanfänge der Referenz.
    /// </summary>
    /// <param name="cueStarts">Anfänge der Kandidatenzeilen, aufsteigend.</param>
    /// <param name="cueWeights">Gewicht je Zeile (0 = Geräuschbeschreibung, zählt nicht).</param>
    /// <param name="anchors">Anfänge der Sprechzeilen aus der Referenz, aufsteigend.</param>
    /// <returns>Das Ergebnis.</returns>
    public static FitResult Fit(double[] cueStarts, double[] cueWeights, double[] anchors)
    {
        int[] zeilen = Sprechzeilen(cueStarts, cueWeights);
        if (zeilen.Length < 40)
        {
            return Leer($"only {zeilen.Length} spoken cue(s)");
        }

        if (anchors.Length < 20)
        {
            return Leer($"only {anchors.Length} anchor(s) in the reference");
        }

        // Passung je Zeile und Verschiebung, einmal gerechnet.
        int schritte = (int)Math.Round(2 * MaxOffsetSec / GridSec) + 1;
        var passung = new double[zeilen.Length, schritte];
        for (int z = 0; z < zeilen.Length; z++)
        {
            for (int k = 0; k < schritte; k++)
            {
                double verschiebung = -MaxOffsetSec + k * GridSec;
                passung[z, k] = Passung(cueStarts[zeilen[z]] + verschiebung, anchors);
            }
        }

        int nullIndex = (int)Math.Round(MaxOffsetSec / GridSec);
        double ohne = Mittel(passung, 0, zeilen.Length, nullIndex);

        // REKURSIVE TEILUNG (Betreiber-Hinweis 06.12.2026: „Wieso 2 Stücke? Wir haben ständig
        // mehrfach Blöcke aufgrund von Werbung"). Werbeblöcke erzeugen mehrere Sprünge in einer
        // Folge, nicht einen. Deshalb wird jeder Abschnitt erneut geprüft, und ein Schnitt wird nur
        // gesetzt, wenn er den Gewinn deutlich hebt — sonst überfittet freie Wahl (siehe oben).
        var stuecke = new List<(int Von, int Index)>();
        Teilen(passung, 0, zeilen.Length, 0, stuecke);
        stuecke.Sort((a, b) => a.Von.CompareTo(b.Von));

        var offsets = new List<double>();
        var starts = new List<int>();
        foreach ((int von, int index) in stuecke)
        {
            offsets.Add(Verschiebung(index));
            starts.Add(zeilen[von]);
        }

        (double Gewinn, int Index) bestes = BestesStueck(passung, 0, zeilen.Length);
        double gewinnEin = bestes.Gewinn - ohne;

        // Signifikanz über die Zeilen, die sich bewegen: Gewinn je Zeile, Mittel ÷ Standardfehler.
        var gewinne = new List<double>();
        for (int z = 0; z < zeilen.Length; z++)
        {
            int stueck = 0;
            for (int s = 0; s < starts.Count; s++)
            {
                if (z >= starts[s])
                {
                    stueck = s;
                }
            }

            int k = (int)Math.Round((offsets[stueck] + MaxOffsetSec) / GridSec);
            double vorher = passung[z, nullIndex];
            double nachher = passung[z, k];
            if (Math.Abs(offsets[stueck]) > 1e-9)
            {
                gewinne.Add(nachher - vorher);
            }
        }

        double t = 0;
        if (gewinne.Count > 1)
        {
            double mittel = 0;
            foreach (double g in gewinne)
            {
                mittel += g;
            }

            mittel /= gewinne.Count;
            double varianz = 0;
            foreach (double g in gewinne)
            {
                varianz += (g - mittel) * (g - mittel);
            }

            varianz = Math.Max(varianz / (gewinne.Count - 1), 0.0);
            double se = Math.Sqrt(varianz / gewinne.Count);
            t = se > 0 ? mittel / se : 0.0;
        }

        double mit = 0;
        for (int s = 0; s < starts.Count; s++)
        {
            int bis = s + 1 < starts.Count ? starts[s + 1] : zeilen.Length;
            mit += Mittel(passung, starts[s], bis, (int)Math.Round((offsets[s] + MaxOffsetSec) / GridSec))
                   * (bis - starts[s]);
        }

        mit /= zeilen.Length;

        bool alleNull = true;
        foreach (double v in offsets)
        {
            alleNull &= Math.Abs(v) < 1e-9;
        }

        if (alleNull)
        {
            return new FitResult(true, offsets, starts, 0, 0, ohne, ohne, "nothing moved");
        }

        _ = gewinnEin;
        return new FitResult(true, offsets, starts, gewinne.Count, t, ohne, mit, null);
    }

    /// <summary>
    /// True, wenn die Passung eine große Verschiebung belegt — oder die Verschiebung klein genug ist,
    /// dass sie nichts kaputt machen kann.
    /// </summary>
    /// <param name="result">Ergebnis des Fits.</param>
    /// <returns>True, wenn angewendet werden darf.</returns>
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
    /// Eine Verschiebung je Zeile (auch für die Geräuschzeilen, die erben ihre Nachbarzeile) —
    /// so, wie <c>SubtitleSync.ShiftByStaircasePerCue</c> sie braucht.
    /// </summary>
    /// <param name="cueCount">Zahl der Zeilen im Untertitel.</param>
    /// <param name="result">Ergebnis des Fits.</param>
    /// <returns>Verschiebung je Zeile.</returns>
    public static double[] ShiftsPerCue(int cueCount, FitResult result)
    {
        var verschiebungen = new double[cueCount];
        for (int i = 0; i < cueCount; i++)
        {
            int stueck = 0;
            for (int s = 0; s < result.SegmentStartCue.Count; s++)
            {
                if (i >= result.SegmentStartCue[s])
                {
                    stueck = s;
                }
            }

            verschiebungen[i] = result.SegmentOffsetsSec[stueck];
        }

        return verschiebungen;
    }

    private static FitResult Leer(string grund) => new(false, [], [], 0, 0, 0, 0, grund);

    private static int[] Sprechzeilen(double[] starts, double[] weights)
    {
        var liste = new List<int>();
        for (int i = 0; i < starts.Length; i++)
        {
            if (i < weights.Length && weights[i] <= 0)
            {
                continue; // Musik oder Geräuschbeschreibung: keine Sprechzeit
            }

            liste.Add(i);
        }

        return liste.ToArray();
    }

    /// <summary>
    /// Passung einer Zeilenlage gegen die Anker: 1, wenn ein Referenzanfang fast getroffen wird,
    /// fallend bis 0. Ein Anker HINTER der Zeile zählt nicht als Treffer (Asymmetrie).
    /// </summary>
    private static double Passung(double zeit, double[] anchors)
    {
        int i = Array.BinarySearch(anchors, zeit);
        if (i < 0)
        {
            i = ~i;
        }

        double beste = 0;
        // Der nächste Anker davor und der nächste danach.
        for (int j = Math.Max(i - 2, 0); j < Math.Min(i + 2, anchors.Length); j++)
        {
            double abstand = zeit - anchors[j];
            if (abstand < -AheadToleranceSec)
            {
                continue; // Anker liegt deutlich hinter der Zeile — kein Treffer
            }

            // KEIN PLATEAU: früher gab es für alles innerhalb ±0,45 s volle Punktzahl, dann ist der
            // Höchstwert eine Stufe und die Suche nimmt deren Rand — gemessen lag jeder Fit dadurch
            // 0,4 s daneben (06.12.2026: erwartet −2,40 / gemessen −2,80). Jetzt ist der Höchstwert
            // eine Spitze bei Abstand 0.
            double wert;
            if (abstand >= 0)
            {
                wert = Math.Max(0.0, 1.0 - (abstand / BehindDecaySec));
            }
            else
            {
                // Anker knapp HINTER der Zeile: halb zählen, damit die Spitze eindeutig bleibt.
                wert = 0.9 * Math.Max(0.0, 1.0 + (abstand / AheadToleranceSec));
            }

            if (wert > beste)
            {
                beste = wert;
            }
        }

        return beste;
    }

    private static double Verschiebung(int index) => -MaxOffsetSec + index * GridSec;

    private static double Mittel(double[,] passung, int von, int bis, int index)
    {
        if (bis <= von)
        {
            return 0;
        }

        double summe = 0;
        for (int z = von; z < bis; z++)
        {
            summe += passung[z, index];
        }

        return summe / (bis - von);
    }

    private static (double Gewinn, int Index) BestesStueck(double[,] passung, int von, int bis)
    {
        int schritte = passung.GetLength(1);
        double beste = double.NegativeInfinity;
        int besterIndex = 0;
        for (int k = 0; k < schritte; k++)
        {
            double wert = Mittel(passung, von, bis, k);
            if (wert > beste)
            {
                beste = wert;
                besterIndex = k;
            }
        }

        return (beste, besterIndex);
    }

    /// <summary>
    /// Teilt einen Abschnitt rekursiv, solange ein Schnitt den Gewinn deutlich hebt.
    /// </summary>
    /// <param name="passung">Passung je Zeile und Verschiebung.</param>
    /// <param name="von">Erste Sprechzeile des Abschnitts.</param>
    /// <param name="bis">Erste Zeile NACH dem Abschnitt.</param>
    /// <param name="tiefe">Aktuelle Tiefe (begrenzt die Zahl der Stücke).</param>
    /// <param name="ziel">Gefundene Stücke.</param>
    private static void Teilen(double[,] passung, int von, int bis, int tiefe, List<(int Von, int Index)> ziel)
    {
        if (tiefe >= MaxSegments || bis - von < 2 * MinCuesPerSegment)
        {
            ziel.Add((von, BestesStueck(passung, von, bis).Index));
            return;
        }

        (double Gewinn, int Index) einzeln = BestesStueck(passung, von, bis);

        double besterGewinn = double.NegativeInfinity;
        int besterTrenner = -1;
        int besterLinks = 0;
        int besterRechts = 0;
        for (int s = von + MinCuesPerSegment; s <= bis - MinCuesPerSegment; s++)
        {
            (double lg, int li) = BestesStueck(passung, von, s);
            (double rg, int ri) = BestesStueck(passung, s, bis);
            double wert = (lg * (s - von) + rg * (bis - s)) / (bis - von);
            if (wert > besterGewinn)
            {
                besterGewinn = wert;
                besterTrenner = s;
                besterLinks = li;
                besterRechts = ri;
            }
        }

        if (besterTrenner < 0 || besterGewinn - einzeln.Gewinn < SplitGain)
        {
            ziel.Add((von, einzeln.Index));
            return;
        }

        Teilen(passung, von, besterTrenner, tiefe + 1, ziel);
        Teilen(passung, besterTrenner, bis, tiefe + 1, ziel);
    }
}
