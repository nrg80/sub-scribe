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
/// : a test bench for the statistics counting, directly on a running server.
/// <para>
/// Operator instruction 12.12.2026: "I thought this would be easy to count, but it obviously
/// is not. Please set up a test setup on jf prod for the statistics counting." That is why this bench
/// runs on the server itself and calls EXACTLY the function that counts during a run
/// (<see cref="DownloadPipeline.SubtitleCountOf"/>) — no re-implementation, no copy of the rule.
/// </para>
/// <para>
/// Four shapes that occur in operation: a season pack whose fetch delivers a single episode;
/// a single file; a body with two subtitles (opensubtitles: HI and non-HI in one ZIP);
/// and a container whose member count only the search knows (tvsubtitles season ZIP).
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
    /// Counts four invented containers through the real counting function and reports expected and actual per shape.
    /// Writes nothing to the statistics and downloads nothing.
    /// </summary>
    /// <param name="confirm">Must be exactly "true".</param>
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

        // 1) Season pack: the fetch delivers the chosen episode, the container had ten.
        byte[] season = Zip(10, "S01E{n:00}.srt");
        var seasonCand = new SubtitleCandidate { ReleaseName = "PACK.S01.1080p", FullSeason = true };
        Row(
            "season-pack",
            10,
            DownloadPipeline.SubtitleCountOf(new DownloadOutcome { Status = 200, Route = "probe", Content = Encoding.UTF8.GetBytes(Subtitle("pack member")) }, seasonCand, season),
            "one fetch, ten subtitles in the container; the body is only the member the pipeline picked");

        // 2) A single file.
        byte[] single = Encoding.UTF8.GetBytes(Subtitle("single"));
        Row(
            "single-file",
            1,
            DownloadPipeline.SubtitleCountOf(new DownloadOutcome { Status = 200, Route = "probe", Content = single }, new SubtitleCandidate { ReleaseName = "FILM.1080p" }, single),
            "one body, one subtitle");

        // 3) opensubtitles: HI and non-HI in one body.
        byte[] pair = Zip(2, "film.{n:00}.srt");
        Row(
            "hi-and-plain",
            2,
            DownloadPipeline.SubtitleCountOf(new DownloadOutcome { Status = 200, Route = "probe", Content = Encoding.UTF8.GetBytes(Subtitle("hi")) }, new SubtitleCandidate { ReleaseName = "FILM.1080p.HI" }, pair),
            "one file, two subtitles — hearing impaired and plain in one body");

        // 4) tvsubtitles season ZIP: only the search knows the member count.
        byte[] tvstZip = Zip(8, "Episode.{n:00}.srt");
        var tvstCand = new SubtitleCandidate { ReleaseName = "SHOW.S01", FullSeason = true, ContainerFileCount = 8 };
        Row(
            "season-zip-members-from-search",
            8,
            DownloadPipeline.SubtitleCountOf(new DownloadOutcome { Status = 200, Route = "probe", Content = Encoding.UTF8.GetBytes(Subtitle("episode")) }, tvstCand, tvstZip),
            "the fetch returns one episode, the search said eight members");

        // 5) subsource: the source names the container count itself.
        Row(
            "container-count-from-source",
            10,
            DownloadPipeline.SubtitleCountOf(new DownloadOutcome { Status = 200, Route = "probe", ContainerSubtitles = 10, Content = Encoding.UTF8.GetBytes(Subtitle("episode")) }, new SubtitleCandidate { ReleaseName = "SHOW.S01", FullSeason = true }, season),
            "the source reported ten subtitles in the container it came from");

        // 6) The finding from the run of 13.12. 08:49: the source said 1, the search knew ten.
        Row(
            "source-says-one-search-says-ten",
            10,
            DownloadPipeline.SubtitleCountOf(
                new DownloadOutcome { Status = 200, Route = "probe", ContainerSubtitles = 1, Content = Encoding.UTF8.GetBytes(Subtitle("episode")) },
                new SubtitleCandidate { ReleaseName = "SHOW.S02", FullSeason = true, ContainerFileCount = 10 },
                Encoding.UTF8.GetBytes(Subtitle("episode"))),
            "a source that returns the unpacked episode says one; the search knows ten, and ten wins");

        // CF-16: the upload side in the same call. Until then the bench proved only the
        // download lines, and the submission side only showed up in the panel ("21/0").
        void RowPaar(string name, (int Files, int Subs) expectedCount, (int Files, int Subs) countedItems, string note)
        {
            bool pass = expectedCount == countedItems;
            allGood &= pass;
            rows.Add(new { fixture = name, expectedFiles = expectedCount.Files, actualFiles = countedItems.Files, expectedSubs = expectedCount.Subs, actualSubs = countedItems.Subs, pass, note });
            _logger.LogInformation(
                "[Sub Scribe-Stats] probe \"{Fixture}\": expected {EF}/{ES} (files/subs), counted {AF}/{AS} — {Verdict} ({Note})",
                name, expectedCount.Files, expectedCount.Subs, countedItems.Files, countedItems.Subs, pass ? "ok" : "WRONG", note);
        }

        RowPaar("upload-single-one-source", (1, 1), UploadCount.ForSingle(1), "one subtitle accepted by one source: one file, one subtitle");
        RowPaar("upload-single-two-sources", (2, 2), UploadCount.ForSingle(2), "the same subtitle accepted by two sources: two files, two subtitles");
        // LG-06 (operator, 14.12.2026: "take zip file, count contents"): what is counted is the
        // submitted body. A single body with HI and plain text is TWO subtitles, not one.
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
