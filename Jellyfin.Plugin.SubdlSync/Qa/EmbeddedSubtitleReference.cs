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
/// F-M913: the first reference for the fit is the FIRST EMBEDDED SUBTITLE of the file — the audio is
/// only asked when that reference carries nothing.
/// </summary>
/// <remarks>
/// Betreiber-Anweisung 05.12.2026, wörtlich: „Dachte wir machen erst den first subtitle external
/// subtitle fit ohne non speech cues mit signifikanz Bewertung wieder als Segmentmodell. Erst wenn
/// das nix ist wird es ein audiofit."
/// <para>
/// WARUM DAS DIE BESSERE FRAGE IST: der Ton ist ein Umweg. Untertitel und Untertitel sind dieselbe
/// Art von Zeugen — beide tragen Zeitmarken für Sprechzeilen. Ein Untertitel, der zum eingebetteten
/// Untertitel derselben Datei passt, passt zur Datei; dafür braucht es keine Tonspur, keinen
/// Dekodierlauf und keine Sprecherkennung. Der Tonvergleich kostete am 05.12.2026 im Median 22 s je
/// Kandidat, dieser Vergleich liest zwei Textdateien.
/// </para>
/// <para>
/// DIE REFERENZ IST DIE ERSTE EINGEBETTETE UNTERTITELSPUR (<c>0:s:0</c>), nicht eine gewählte: sie ist
/// der Untertitel, der mit der Datei ausgeliefert wurde. Zeilen, die nur Geräusche beschreiben
/// (Musiknoten, <c>[door slams]</c>, <c>GUNSHOT</c>), zählen dabei NICHT als Sprechzeit — sie
/// beschreiben den Ton, nicht den Dialog, und dürfen die Zuordnung nicht verschieben. Dieselbe
/// Gewichtung benutzt der Segment-Fit bereits (<c>DriftGate.ParseCuesWeighted</c>).
/// </para>
/// <para>
/// DIE BRÜCKE ZUM BESTEHENDEN MODELL: der Fit rechnet gegen eine Hüllkurve. Aus den Sprechzeilen der
/// Referenz wird deshalb eine erzeugte Hüllkurve gebaut — laut innerhalb einer Sprechzeile, leise
/// außerhalb. Damit läuft derselbe Segment-Fit, dieselbe Signifikanzprüfung und dieselbe Anwendung
/// wie beim Tonvergleich; es gibt keinen zweiten Rechenweg, der anders entscheiden könnte.
/// </para>
/// </remarks>
public static class EmbeddedSubtitleReference
{
    /// <summary>Pegel innerhalb einer Sprechzeile (dB).</summary>
    private const double LoudDb = 90.0;

    /// <summary>Pegel außerhalb jeder Sprechzeile (dB).</summary>
    private const double QuietDb = -90.0;

    /// <summary>
    /// Liest die erste eingebettete Untertitelspur der Datei als Text.
    /// </summary>
    /// <param name="ffmpegPath">ffmpeg, oder <c>null</c>.</param>
    /// <param name="mediaPath">Die Mediendatei.</param>
    /// <param name="logger">Logger für den Grund eines Fehlschlags.</param>
    /// <param name="ct">Abbruchzeichen.</param>
    /// <returns>Der Untertiteltext, oder <c>null</c>, wenn die Datei keine Textspur hat.</returns>
    public static async Task<string?> ReadFirstSubtitleAsync(
        string? ffmpegPath,
        string mediaPath,
        Microsoft.Extensions.Logging.ILogger? logger,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
        {
            return null;
        }

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(mediaPath);
        psi.ArgumentList.Add("-map");
        // 0:s:0 — die ERSTE Untertitelspur des Behälters. Kein '?': fehlt sie, soll ffmpeg scheitern
        // und nicht still eine andere Spur liefern.
        psi.ArgumentList.Add("0:s:0");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("srt");
        psi.ArgumentList.Add("-");

        try
        {
            using Process? proc = Process.Start(psi);
            if (proc is null)
            {
                return null;
            }

            Task<string> fehler = proc.StandardError.ReadToEndAsync(ct);
            string text = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            _ = await fehler.ConfigureAwait(false);

            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(text))
            {
                Pipeline.LogUtil.Detail(
                    Configuration.LogLevelMode.Debug,
                    logger,
                    "[Sub Scribe-Cache] subtitle reference: no first embedded subtitle in {File} (ffmpeg exit {Code})",
                    Path.GetFileName(mediaPath),
                    proc.ExitCode);
                return null;
            }

            return text;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Pipeline.LogUtil.Detail(
                Configuration.LogLevelMode.Debug,
                logger,
                "[Sub Scribe-Cache] subtitle reference: reading {File} failed — {Reason}",
                Path.GetFileName(mediaPath),
                ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Die Anfänge der SPRECHZEILEN der Referenz — die Anker für <see cref="AnchorFit"/>.
    /// </summary>
    /// <param name="referenceSrt">Der Untertiteltext der Referenz.</param>
    /// <returns>Anfänge in Sekunden, aufsteigend; leer, wenn keine Sprechzeile übrig bleibt.</returns>
    public static double[] BuildAnchors(string referenceSrt)
    {
        (double[] starts, _, double[] weights) = DriftGate.ParseCuesWeighted(referenceSrt);
        var anker = new List<double>(starts.Length);
        for (int i = 0; i < starts.Length; i++)
        {
            // Gewicht 0: Musik- oder Geräuschbeschreibung — kein Anker für Sprechzeit.
            if (weights[i] > 0.0)
            {
                anker.Add(starts[i]);
            }
        }

        anker.Sort();
        return anker.ToArray();
    }

    /// <summary>
    /// Baut aus den SPRECHZEILEN eines Referenz-Untertitels eine Hüllkurve, gegen die der
    /// Segment-Fit läuft: laut innerhalb einer Sprechzeile, leise außerhalb.
    /// </summary>
    /// <param name="referenceSrt">Der Untertiteltext der Referenz.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="fileName">Dateiname für die Zeile.</param>
    /// <returns>Die Hüllkurve, ein Wert je 20-ms-Fenster; leer, wenn keine Sprechzeile übrig bleibt.</returns>
    public static double[] BuildLevels(string referenceSrt, Microsoft.Extensions.Logging.ILogger? logger, string fileName)
    {
        (double[] starts, double[] ends, double[] weights) = DriftGate.ParseCuesWeighted(referenceSrt);

        var sprech = new List<(double Start, double End)>();
        int stumm = 0;
        for (int i = 0; i < starts.Length; i++)
        {
            // Gewicht 0 heisst: Musik oder Geräuschbeschreibung. Das ist keine Sprechzeit.
            if (weights[i] <= 0.0)
            {
                stumm++;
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
                stumm);
            return [];
        }

        double dauer = sprech.Max(c => c.End);
        int frames = (int)Math.Ceiling(dauer / DriftGate.FrameSec) + 1;
        var levels = new double[frames];
        for (int i = 0; i < levels.Length; i++)
        {
            levels[i] = QuietDb;
        }

        foreach ((double start, double end) in sprech)
        {
            int von = Math.Clamp((int)Math.Floor(start / DriftGate.FrameSec), 0, frames - 1);
            int bis = Math.Clamp((int)Math.Ceiling(end / DriftGate.FrameSec), 0, frames - 1);
            for (int i = von; i <= bis; i++)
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
            stumm,
            dauer.ToString("0.0", CultureInfo.InvariantCulture));

        return levels;
    }
}
