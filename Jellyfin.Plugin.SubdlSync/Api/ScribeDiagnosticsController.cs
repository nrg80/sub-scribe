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

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// (20.09.2026): diagnostics endpoint that exposes store counters,
/// subtitle state and recent run records without requiring shell/SSH access.
/// </summary>
[ApiController]
[Route("Plugins/SubdlSync")]
public class ScribeDiagnosticsController : ControllerBase
{
    private readonly ILogger<ScribeDiagnosticsController> _logger;

    public ScribeDiagnosticsController(ILogger<ScribeDiagnosticsController> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Get a diagnostic dump of the plugin database: counters, subtitle totals,
    /// per-media upload state and recent pipeline runs.
    /// </summary>
    [Authorize]
    [HttpGet("Diagnostics")]
    public IActionResult GetDiagnostics()
    {
        try
        {
            var plugin = Plugin.Instance;
            if (plugin == null)
            {
                return StatusCode(503, new { error = "Plugin instance not available" });
            }

            var db = plugin.SharedDbContext;

            // CF-23: this endpoint only READS. That is why it takes the rows without tracking — otherwise
            // it would hang around 13,000 rows permanently in the shared context (CF-23: 31,117 tracked
            // rows measured). The clock beside it is for the debug line at the end.
            var clockWatch = System.Diagnostics.Stopwatch.StartNew();
            var readCounts = 0;

            var counters = db.Counters.ReadOnlySnapshot();
            readCounts += counters.Count;
            var notFoundCounters = counters
                .Where(c => c.Key.StartsWith("not-found:", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(c => c.Value)
                .Take(50)
                .Select(c => new
                {
                    Key = c.Key,
                    Value = c.Value,
                    Updated = c.Updated,
                    Expires = c.Expires
                })
                .ToList();

            var embeds = db.Tracks.ReadOnlySnapshot();
            var sidecars = db.Sidecars.ReadOnlySnapshot();
            var media = db.Files.ReadOnlySnapshot();
            var runs = db.Runs.ReadOnlySnapshot().OrderByDescending(r => r.Started).Take(20).ToList();
            var oshashes = db.Oshashes.CountReadOnly();
            var burnedCandidates = db.BadApples.CountReadOnly();
            readCounts += embeds.Count + sidecars.Count + media.Count + runs.Count;

            var mediaByUploadState = media
                .GroupBy(m => m.SubtitlesUploadedAt != null)
                .ToDictionary(g => g.Key ? "complete" : "pending", g => g.Count());

            var mediaSample = media
                .Where(m => m.SubtitlesUploadedAt == null)
                .OrderByDescending(m => m.LastSeen)
                .Take(20)
                .Select(m => new
                {
                    m.FileId,
                    m.Path,
                    m.ImdbId,
                    m.TmdbId,
                    m.SdId,
                    m.IsSeries,
                    m.Season,
                    m.Episode,
                    m.SubtitlesUploadedAt,
                    m.LanguagesAvailable,
                    m.LastSeen
                })
                .ToList();

            var subtitleTotals = new
            {
                Total = embeds.Count + sidecars.Count,
                Embeds = embeds.Count,
                Sidecars = sidecars.Count,
                EmbedsByStatus = embeds.GroupBy(s => s.Status).ToDictionary(g => g.Key, g => g.Count()),
                SidecarsByStatus = sidecars.GroupBy(s => s.Status).ToDictionary(g => g.Key, g => g.Count()),
                RejectedReasons = embeds.Where(s => s.Reason != null).Select(s => s.Reason!)
                    .Concat(sidecars.Where(s => s.Reason != null).Select(s => s.Reason!))
                    .GroupBy(r => r)
                    .ToDictionary(g => g.Key, g => g.Count()),
                // ST-19: the number comes from the marker matrix — there is no longer an id column on `embeds`/
                // `sidecars` from which it could be counted. "With id" means: the marker carries an
                // entry or submission id at SubDL.
                WithSubdlId = SourceStore.CountWithId(db, SourceStore.Subdl)
            };

            var result = new
            {
                DbPath = Data.DbFiles.PathIn(plugin.DataFolderPath),
                DbExists = System.IO.File.Exists(Data.DbFiles.PathIn(plugin.DataFolderPath)),
                DbSizeBytes = GetDbSize(plugin.DataFolderPath),
                Counters = new
                {
                    Total = counters.Count,
                    NotFound = notFoundCounters
                },
                Subtitles = subtitleTotals,
                Media = new
                {
                    Total = media.Count,
                    ByUploadState = mediaByUploadState,
                    PendingSample = mediaSample
                },
                Runs = runs.Select(r => new
                {
                    r.Id,
                    r.Direction,
                    r.Trigger,
                    Started = r.Started,
                    Ended = r.Ended,
                    r.ItemsTotal,
                    r.ItemsDone
                }),
                // TM-21: the state of the TMDb store — rows and bytes per kind and the size of the file.
                // Without these numbers a cover would be a claim.
                TmdbCache = DescribeTmdbCache(),
                CacheIndex = CacheIndexText(plugin.DataFolderPath), // UP-48
                OshashCacheEntries = oshashes,
                RejectedCandidateEntries = burnedCandidates,
                // CF-23: our own memory, measured from inside the process. Without these four numbers
                // "the plugin pulls RAM" is a claim — the diagnostics endpoint was the only place
                // where it can question itself, and until now it said nothing about it.
                // LG-22: the same switch applies to the diagnostics call — off means no memory block.
                Memory = plugin.Configuration.MemoryReportEnabled ? ReadMemory(db.Context) : null,
                Timestamp = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
            };

            // CF-23: one debug line per call — how many rows were read, how long it took and
            // how many rows the context tracks afterwards. Without it the log only says THAT someone reported,
            // not what the call cost.
            clockWatch.Stop();
            Pipeline.LogUtil.Detail(
                plugin.Configuration.LogMode,
                _logger,
                "[Sub Scribe] diagnostics read — {Rows} row(s) in {Ms} ms, {Tracked} row(s) tracked after it (CF-23)",
                readCounts,
                clockWatch.ElapsedMilliseconds,
                TrackedRowCount(db.Context));

            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Sub Scribe] diagnostics endpoint failed");
            return StatusCode(500, new { error = ex.Message, stack = ex.StackTrace });
        }
    }

    /// <summary>
    /// QA-05: only the memory report — without materialising the tables.
    /// <para>
    /// The heavy diagnostics endpoint reads row for row (counters, subtitles, runs) and thereby
    /// places the tables in the heap; measured on 15.12.2026 that was 46,862 rows per call, and
    /// the memory number it reports afterwards was caused by itself. Whoever only wants to observe usage
    /// will (during a run, once a minute) asks this endpoint: it reads exclusively
    /// process and GC numbers and touches no table. `TrackedRows` is therefore deliberately NOT
    /// included — that would again be a look into the ChangeTracker and thus a measurement of its own.
    /// </para>
    /// </summary>
    /// <returns>Heap, working set, private bytes and the GC counters.</returns>
    [Authorize]
    [HttpGet("Memory")]
    public IActionResult GetMemory()
    {
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            return StatusCode(503, new { error = "Plugin instance not available" });
        }

        // LG-22: default off — the report is a switch, not a permanent offering.
        if (!plugin.Configuration.MemoryReportEnabled)
        {
            return NotFound(new { error = "memory report is disabled (LG-22)" });
        }

        return Ok(new
        {
            Memory = ReadMemory(plugin.SharedDbContext.Context),
            Timestamp = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
        });
    }

    /// <summary>
    /// CF-23: our own memory, measured from inside the process. Without these four numbers
    /// "the plugin pulls RAM" is a claim.
    /// </summary>
    /// <param name="db">The shared database access (only for the row count).</param>
    /// <returns>The measured values of the process.</returns>
    /// <summary>
    /// UP-48 (operator instruction 20.12.2026: "I do not see the point"): the inventory is read from
    /// the directory again. The index that used to carry it is gone — a scan of 4.800 entries cost
    /// 21,5 ms on this host, and a second bookkeeping can drift against the disk it describes.
    /// </summary>
    /// <returns>One row per kind with count and size.</returns>
    private static string CacheIndexText(string? dataFolder)
    {
        try
        {
            string dir = System.IO.Path.Combine(dataFolder ?? string.Empty, "archive-cache");
            if (!System.IO.Directory.Exists(dir))
            {
                return "cache index: no store";
            }

            int archive = 0;
            int tracks = 0;
            long archiveBytes = 0;
            long trackBytes = 0;
            foreach (string path in System.IO.Directory.EnumerateFiles(dir, "*.zip"))
            {
                var file = new System.IO.FileInfo(path);
                if (!file.Exists)
                {
                    continue;
                }

                // The extracted tracks share the store with the archives and carry the prefix of
                // their key (UP-48); the prefix survives into the file name (SR-35).
                if (file.Name.StartsWith("track-", StringComparison.Ordinal))
                {
                    tracks++;
                    trackBytes += file.Length;
                }
                else
                {
                    archive++;
                    archiveBytes += file.Length;
                }
            }

            return string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "cache index: archive {0} ({1:0.0} MB), extract {2} ({3:0.0} MB)",
                archive,
                archiveBytes / 1048576.0,
                tracks,
                trackBytes / 1048576.0);
        }
        catch (Exception)
        {
            return "cache index: unreadable";
        }
    }

    private static object ReadMemory(Data.ScribeSqliteContext db)
    {
        return new
        {
            // What the GC considers reachable (after the last collection, without Collect).
            GcHeapBytes = GC.GetTotalMemory(false),
            // What the operating system gives the process — the number that counts in the container.
            WorkingSetBytes = Environment.WorkingSet,
            PrivateBytes = System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64,
            Gen0 = GC.CollectionCount(0),
            Gen1 = GC.CollectionCount(1),
            Gen2 = GC.CollectionCount(2),
            // Rows the shared context currently tracks — the largest item of our own (CF-23).
            // RS-19: this number is read under the shared lock as well, so that it does not
            // fall in the middle of a bulk write.
            // LG-22: plus the split by area — the sum alone names no culprit.
            TrackedRows = TrackedRowCount(db),
            TrackedByArea = TrackedRowsByArea(db)
        };
    }

    /// <summary>
    /// RS-19: the number of rows the shared context tracks — read under the shared
    /// lock, so that it does not fall in the middle of a bulk write.
    /// </summary>
    /// <param name="db">The shared database access.</param>
    /// <returns>The number of tracked rows.</returns>
    private static int TrackedRowCount(Data.ScribeSqliteContext db)
    {
        lock (db.Gate)
        {
            return db.ChangeTracker.Entries().Count();
        }
    }

    /// <summary>
    /// LG-22: which AREA holds the rows, not just how many there are.
    /// <para>
    /// WHY THIS SPLIT EXISTS: on 15.12.2026 the upload run held 73,041 tracked rows and
    /// 1.17 GB of heap on prod, but nobody could say which table they came from. Without this
    /// number one saves in the wrong place — the sum alone names no culprit.
    /// </para>
    /// </summary>
    /// <param name="db">The shared database access.</param>
    /// <returns>Rows per entity name, descending.</returns>
    private static Dictionary<string, int> TrackedRowsByArea(Data.ScribeSqliteContext db)
    {
        lock (db.Gate)
        {
            return db.ChangeTracker.Entries()
                .GroupBy(e => e.Entity.GetType().Name, StringComparer.Ordinal)
                .OrderByDescending(g => g.Count())
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// TM-21: rows, bytes and file size of the TMDb shelf, so its ceilings can be checked from outside.
    /// </summary>
    /// <returns>The state as the endpoint reports it.</returns>
    private static object DescribeTmdbCache()
    {
        var stats = ApiSearchCache.Stats();
        return new
        {
            stats.Enabled,
            stats.FactRows,
            stats.FactBytes,
            stats.BodyRows,
            stats.BodyBytes,
            stats.FileBytes,
            stats.CeilingBytes,
            ByKind = stats.ByScope.ToDictionary(
                e => e.Key,
                e => new { Rows = e.Value.Rows, Bytes = e.Value.Bytes })
        };
    }

    private static long? GetDbSize(string dataFolderPath)
    {
        try
        {
            var path = DbFiles.PathIn(dataFolderPath);
            return System.IO.File.Exists(path) ? new FileInfo(path).Length : null;
        }
        catch
        {
            return null;
        }
    }
}
