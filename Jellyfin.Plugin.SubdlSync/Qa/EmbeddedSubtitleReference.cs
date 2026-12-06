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
    /// <summary>
    /// Holt ALLE Untertitelspuren des Behälters in EINEM ffmpeg-Aufruf und legt jede in den Cache.
    /// </summary>
    /// <remarks>
    /// Betreiber-Anweisung 06.12.2026, wörtlich: „Ruhig alle tracks in einem Rutsch in den cache
    /// legen." Ein Aufruf je Spur kostete 15–30 s (gemessen); mehrere Ausgaben in einem Aufruf
    /// dekodieren den Behälter nur einmal und füllen den Cache für alle Spuren.
    /// </remarks>
    /// <param name="ffmpegPath">Pfad zu ffmpeg.</param>
    /// <param name="mediaPath">Der Behälter.</param>
    /// <param name="logger">Protokoll.</param>
    /// <param name="ct">Abbruch.</param>
    /// <param name="itemId">Artikelkennung für den Cache-Schlüssel.</param>
    /// <param name="trackCache">Der gemeinsame Extraktions-Cache.</param>
    /// <returns>Der Text je Spur; leere Einträge, wo eine Spur nichts hergab.</returns>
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

        int spuren = await CountSubtitleStreamsAsync(ffmpegPath, mediaPath, ct).ConfigureAwait(false);
        if (spuren <= 0)
        {
            return [];
        }

        var ziele = new string[spuren];
        for (int i = 0; i < spuren; i++)
        {
            ziele[i] = Path.Combine(Path.GetTempPath(), "sub-scribe-ref-" + Guid.NewGuid().ToString("N") + ".srt");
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
            for (int i = 0; i < spuren; i++)
            {
                // Je Spur eine Ausgabe — ffmpeg dekodiert die Datei dabei nur einmal.
                psi.ArgumentList.Add("-map");
                psi.ArgumentList.Add("0:s:" + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("srt");
                psi.ArgumentList.Add(ziele[i]);
            }

            using Process? proc = Process.Start(psi);
            if (proc is not null)
            {
                await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
                await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            }

            var texte = new string?[spuren];
            for (int i = 0; i < spuren; i++)
            {
                if (!File.Exists(ziele[i]))
                {
                    continue;
                }

                string inhalt = await File.ReadAllTextAsync(ziele[i], ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(inhalt))
                {
                    continue;
                }

                texte[i] = inhalt;
                Api.ExtractedTrackStore.Put(trackCache, itemId, mediaPath, i, inhalt);
            }

            Pipeline.LogUtil.Detail(
                Configuration.LogLevelMode.Debug,
                logger,
                "[Sub Scribe-Cache] {Count} subtitle track(s) read and cached in one pass {File} (F-M913)",
                spuren,
                Path.GetFileName(mediaPath));

            return texte;
        }
        finally
        {
            foreach (string ziel in ziele)
            {
                try
                {
                    File.Delete(ziel);
                }
                catch (Exception)
                {
                    // Ein liegengebliebener Rest ist kein Grund, den Fit scheitern zu lassen.
                }
            }
        }
    }

    /// <summary>
    /// Zählt die Untertitelspuren des Behälters, ohne etwas zu extrahieren.
    /// </summary>
    /// <param name="ffmpegPath">Pfad zu ffmpeg.</param>
    /// <param name="mediaPath">Der Behälter.</param>
    /// <param name="ct">Abbruch.</param>
    /// <returns>Zahl der Untertitelspuren.</returns>
    private static async Task<int> CountSubtitleStreamsAsync(string ffmpegPath, string mediaPath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };

        // Ohne Ausgabedatei bricht ffmpeg nach der Beschreibung ab — das ist hier gewollt.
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

            string bericht = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            int zahl = 0;
            foreach (string zeile in bericht.Split('\n'))
            {
                if (zeile.Contains(": Subtitle: ", StringComparison.Ordinal))
                {
                    zahl++;
                }
            }

            return zahl;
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

        // F-M913: Der Extraktions-Cache des Hauses wird auch hier benutzt. Dieselbe Aufgabe — eine
        // Untertitelspur aus einem Behälter holen — wird vom Upload-Weg schon gecacht
        // (ExtractedTrackStore, F-M787). Gemessen am 06.12.2026 kostete eine Extraktion 14,9 / 30,2 /
        // 28,2 s je Lauf; ohne Cache wurde sie für JEDEN Kandidaten derselben Folge wiederholt.
        if (Api.ExtractedTrackStore.TryGet(trackCache, itemId, mediaPath, 0, out string? ausCache)
            && !string.IsNullOrWhiteSpace(ausCache))
        {
            Pipeline.LogUtil.Detail(
                Configuration.LogLevelMode.Debug,
                logger,
                "[Sub Scribe-Cache] reference track hit {File} (F-M913)",
                Path.GetFileName(mediaPath));
            return ausCache;
        }

        // Kein Treffer: ALLE Spuren in einem Rutsch holen und dabei den Cache füllen. Die erste Spur
        // ist die Referenz; die übrigen liegen danach bereit, ohne dass erneut dekodiert wird.
        string?[] alle = await ReadAllSubtitlesAsync(ffmpegPath, mediaPath, logger, ct, itemId, trackCache)
            .ConfigureAwait(false);
        return alle.Length > 0 ? alle[0] : null;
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
