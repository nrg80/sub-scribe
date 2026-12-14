// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Pipeline;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// F-M998: Prüfstand für die Statistik-Zählung, direkt auf einem laufenden Server.
/// <para>
/// Betreiber-Anweisung 12.12.2026: „Ich dachte das wäre einfach zu zählen ist es offensichtlich aber
/// nicht. Bitte ein testsetup auf jf prod für die Statistik Zählung." Deshalb läuft dieser Prüfstand
/// auf dem Server selbst und ruft GENAU die Funktion, die im Lauf zählt
/// (<see cref="DownloadPipeline.SubtitleCountOf"/>) — kein Nachbau, keine Kopie der Regel.
/// </para>
/// <para>
/// Vier Formen, die im Betrieb vorkommen: ein Staffelpack, dessen Abruf eine einzelne Folge liefert;
/// eine einzelne Datei; ein Körper mit zwei Untertiteln (opensubtitles: HI und non-HI in einem ZIP);
/// und ein Behälter, dessen Mitgliederzahl nur die Suche kennt (tvsubtitles-Staffel-ZIP).
/// </para>
/// </summary>
[ApiController]
[Route("Plugins/SubdlStats/[action]")]
public class StatsProbe : ControllerBase
{
    private readonly ILogger<StatsProbe> _logger;

    public StatsProbe(ILogger<StatsProbe> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Zählt vier erfundene Behälter durch die echte Zählfunktion und meldet Soll und Ist je Form.
    /// Schreibt nichts in die Statistik und lädt nichts herunter.
    /// </summary>
    /// <param name="confirm">Muss exakt "true" sein.</param>
    [Authorize(Policy = "RequiresElevation")]
    [HttpPost]
    public IActionResult Probe([FromQuery] string confirm = "")
    {
        if (!string.Equals(confirm, "true", StringComparison.OrdinalIgnoreCase))
        {
            return Ok(new { ok = false, error = "confirmation-missing" });
        }

        var rows = new List<object>();
        bool allGood = true;

        void Row(string name, int expected, int actual, string note)
        {
            bool pass = expected == actual;
            allGood &= pass;
            rows.Add(new { fixture = name, expected, actual, pass, note });
            _logger.LogInformation(
                "[Sub Scribe-Stats] probe \"{Fixture}\": expected {Expected}, counted {Actual} — {Verdict} ({Note})",
                name, expected, actual, pass ? "ok" : "WRONG", note);
        }

        // 1) Staffelpack: der Abruf liefert die gewählte Folge, der Behälter hatte zehn.
        byte[] season = Zip(10, "S01E{n:00}.srt");
        var seasonCand = new SubtitleCandidate { ReleaseName = "PACK.S01.1080p", FullSeason = true };
        Row(
            "season-pack",
            10,
            DownloadPipeline.SubtitleCountOf(new DownloadOutcome { Status = 200, Route = "probe", Content = Encoding.UTF8.GetBytes(Subtitle("pack member")) }, seasonCand, season),
            "one fetch, ten subtitles in the container; the body is only the member the pipeline picked");

        // 2) Einzelne Datei.
        byte[] single = Encoding.UTF8.GetBytes(Subtitle("single"));
        Row(
            "single-file",
            1,
            DownloadPipeline.SubtitleCountOf(new DownloadOutcome { Status = 200, Route = "probe", Content = single }, new SubtitleCandidate { ReleaseName = "FILM.1080p" }, single),
            "one body, one subtitle");

        // 3) opensubtitles: HI und non-HI in einem Körper.
        byte[] pair = Zip(2, "film.{n:00}.srt");
        Row(
            "hi-and-plain",
            2,
            DownloadPipeline.SubtitleCountOf(new DownloadOutcome { Status = 200, Route = "probe", Content = Encoding.UTF8.GetBytes(Subtitle("hi")) }, new SubtitleCandidate { ReleaseName = "FILM.1080p.HI" }, pair),
            "one file, two subtitles — hearing impaired and plain in one body");

        // 4) tvsubtitles-Staffel-ZIP: die Mitgliederzahl kennt nur die Suche.
        byte[] tvstZip = Zip(8, "Episode.{n:00}.srt");
        var tvstCand = new SubtitleCandidate { ReleaseName = "SHOW.S01", FullSeason = true, ContainerFileCount = 8 };
        Row(
            "season-zip-members-from-search",
            8,
            DownloadPipeline.SubtitleCountOf(new DownloadOutcome { Status = 200, Route = "probe", Content = Encoding.UTF8.GetBytes(Subtitle("episode")) }, tvstCand, tvstZip),
            "the fetch returns one episode, the search said eight members");

        // 5) subsource: die Quelle nennt die Behälterzahl selbst.
        Row(
            "container-count-from-source",
            10,
            DownloadPipeline.SubtitleCountOf(new DownloadOutcome { Status = 200, Route = "probe", ContainerSubtitles = 10, Content = Encoding.UTF8.GetBytes(Subtitle("episode")) }, new SubtitleCandidate { ReleaseName = "SHOW.S01", FullSeason = true }, season),
            "the source reported ten subtitles in the container it came from");

        // 6) Der Befund aus dem Lauf 13.12. 08:49: die Quelle sagte 1, die Suche kannte zehn.
        Row(
            "source-says-one-search-says-ten",
            10,
            DownloadPipeline.SubtitleCountOf(
                new DownloadOutcome { Status = 200, Route = "probe", ContainerSubtitles = 1, Content = Encoding.UTF8.GetBytes(Subtitle("episode")) },
                new SubtitleCandidate { ReleaseName = "SHOW.S02", FullSeason = true, ContainerFileCount = 10 },
                Encoding.UTF8.GetBytes(Subtitle("episode"))),
            "a source that returns the unpacked episode says one; the search knows ten, and ten wins");

        // F-M1002: die Upload-Seite im selben Aufruf. Bis hierher bewies der Pruefstand nur die
        // Download-Zeilen, und die Abgabe-Seite fiel erst im Panel auf ("21/0").
        void RowPaar(string name, (int Files, int Subs) erwartet, (int Files, int Subs) gezaehlt, string note)
        {
            bool pass = erwartet == gezaehlt;
            allGood &= pass;
            rows.Add(new { fixture = name, expectedFiles = erwartet.Files, actualFiles = gezaehlt.Files, expectedSubs = erwartet.Subs, actualSubs = gezaehlt.Subs, pass, note });
            _logger.LogInformation(
                "[Sub Scribe-Stats] probe \"{Fixture}\": expected {EF}/{ES} (files/subs), counted {AF}/{AS} — {Verdict} ({Note})",
                name, erwartet.Files, erwartet.Subs, gezaehlt.Files, gezaehlt.Subs, pass ? "ok" : "WRONG", note);
        }

        RowPaar("upload-single-one-source", (1, 1), UploadCount.ForSingle(1), "one subtitle accepted by one source: one file, one subtitle");
        RowPaar("upload-single-two-sources", (2, 2), UploadCount.ForSingle(2), "the same subtitle accepted by two sources: two files, two subtitles");
        // F-M1030 (Betreiber, 14.12.2026: „Zip datei nehmen inhalte zählen"): gezaehlt wird der
        // abgegebene Koerper. Ein Einzelkoerper mit HI und Klartext ist ZWEI Untertitel, nicht einer.
        RowPaar(
            "upload-single-hi-and-plain",
            (1, 2),
            UploadCount.ForSingle(1, Zip(2, "Episode.{n:00}.srt")),
            "one delivery whose body carries hearing impaired and plain: two subtitles from one file");
        RowPaar(
            "upload-pack-zip-ten",
            (1, 10),
            UploadCount.ForDeliveredContainer(Zip(10, "Episode.{n:00}.srt"), 10),
            "the container that goes out is opened and its ten subtitle entries are counted");
        RowPaar(
            "upload-pack-members-only",
            (1, 6),
            UploadCount.ForDeliveredContainer(Array.Empty<byte>(), 6),
            "a source that builds its own container from the members: the six files with content are its entries");
        RowPaar(
            "upload-pack-empty",
            (1, 1),
            UploadCount.ForDeliveredContainer(Array.Empty<byte>(), 0),
            "a container nobody described counts as one — never as zero");
        RowPaar("upload-pack-members-fallback", (1, 8), UploadCount.ForPack(8), "a caller that only knows the member count books one file with those members");

        _logger.LogInformation(
            "[Sub Scribe-Stats] probe finished — {Verdict}, {Count} form(s) checked",
            allGood ? "every form counts as expected" : "AT LEAST ONE FORM COUNTS WRONG", rows.Count);

        return Ok(new { ok = allGood, fixtures = rows, note = "nothing was downloaded and nothing was written to the statistics" });
    }

    private static byte[] Zip(int entries, string pattern)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (int n = 1; n <= entries; n++)
            {
                string name = pattern.Replace("{n:00}", n.ToString("00", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
                using var writer = new StreamWriter(archive.CreateEntry(name).Open(), Encoding.UTF8);
                writer.Write(Subtitle(name));
            }
        }

        return buffer.ToArray();
    }

    private static string Subtitle(string tag)
    {
        return "1\r\n00:00:01,000 --> 00:00:03,000\r\n" + tag + "\r\n\r\n";
    }
}
