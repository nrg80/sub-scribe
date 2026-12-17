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

            // F-M770: dieser Endpunkt LIEST nur. Deshalb nimmt er die Zeilen ohne Verfolgung — sonst
            // haengt er rund 13.000 Zeilen dauerhaft in den geteilten Kontext (F-M769: 31.117 mitgefuehrte
            // Zeilen gemessen). Die Uhr daneben ist fuer die Debug-Zeile am Ende.
            var uhr = System.Diagnostics.Stopwatch.StartNew();
            var gelesen = 0;

            var counters = db.Counters.ReadOnlySnapshot();
            gelesen += counters.Count;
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
            gelesen += embeds.Count + sidecars.Count + media.Count + runs.Count;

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
                // F-M670: die Zahl kommt aus der Marken-Matrix — es gibt keine Id-Spalte an `embeds`/
                // `sidecars` mehr, aus der sie gezählt werden könnte. „Mit Id" heißt: die Marke führt eine
                // Eintrags- oder Einsende-Id bei SubDL.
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
                // F-M778: der Zustand der TMDb-Ablage — Zeilen und Bytes je Art und die Groesse der Datei.
                // Ohne diese Zahlen waere eine Decke eine Behauptung.
                TmdbCache = DescribeTmdbCache(),
                CacheIndex = CacheIndexText(plugin.DataFolderPath), // F-M1093
                OshashCacheEntries = oshashes,
                RejectedCandidateEntries = burnedCandidates,
                // F-M769: der eigene Speicher, aus dem Prozess heraus gemessen. Ohne diese vier Zahlen
                // ist "das Plugin zieht RAM" eine Behauptung — der Diagnose-Endpunkt war der einzige Ort,
                // an dem er sich selbst befragen kann, und er sagte bisher nichts dazu.
                // F-M1044: derselbe Schalter gilt fuer den Diagnose-Abruf — aus heisst kein Memory-Block.
                Memory = plugin.Configuration.MemoryReportEnabled ? ReadMemory(db.Context) : null,
                Timestamp = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
            };

            // F-M770: eine Debug-Zeile je Abruf — wie viele Zeilen gelesen wurden, wie lange es dauerte und
            // wie viele Zeilen der Kontext danach mitfuehrt. Ohne sie steht im Log nur, DASS jemand berichtet
            // hat, nicht was der Abruf gekostet hat.
            uhr.Stop();
            Pipeline.LogUtil.Detail(
                plugin.Configuration.LogMode,
                _logger,
                "[Sub Scribe] diagnostics read — {Rows} row(s) in {Ms} ms, {Tracked} row(s) tracked after it (F-M770)",
                gelesen,
                uhr.ElapsedMilliseconds,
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
    /// F-M1043: nur der Speicherbericht — ohne die Tabellen zu materialisieren.
    /// <para>
    /// Der schwere Diagnose-Endpunkt liest Zeile fuer Zeile (Zaehler, Untertitel, Laeufe) und legt
    /// dabei die Tabellen in den Heap; gemessen am 15.12.2026 waren das 46.862 Zeilen je Abruf, und
    /// die Speicherzahl, die er danach meldet, hat er selbst verursacht. Wer nur Verbrauch beobachten
    /// will (waehrend eines Laufs, im Minutentakt), fragt diesen Endpunkt: er liest ausschliesslich
    /// Prozess- und GC-Zahlen und fasst keine Tabelle an. `TrackedRows` ist deshalb bewusst NICHT
    /// enthalten — das waere wieder ein Blick in den ChangeTracker und damit eine eigene Messung.
    /// </para>
    /// </summary>
    /// <returns>Heap, Working Set, Private Bytes und die GC-Zaehler.</returns>
    [Authorize]
    [HttpGet("Memory")]
    public IActionResult GetMemory()
    {
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            return StatusCode(503, new { error = "Plugin instance not available" });
        }

        // F-M1044: Default off — der Bericht ist ein Schalter, kein Dauerangebot.
        if (!plugin.Configuration.MemoryReportEnabled)
        {
            return NotFound(new { error = "memory report is disabled (F-M1044)" });
        }

        return Ok(new
        {
            Memory = ReadMemory(plugin.SharedDbContext.Context),
            Timestamp = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
        });
    }

    /// <summary>
    /// F-M769: der eigene Speicher, aus dem Prozess heraus gemessen. Ohne diese vier Zahlen ist
    /// "das Plugin zieht RAM" eine Behauptung.
    /// </summary>
    /// <param name="db">Der geteilte Datenbankzugang (nur fuer die Zeilenzahl).</param>
    /// <returns>Die Messwerte des Prozesses.</returns>
    /// <summary>
    /// F-M1091: der Cachebestand, wie ihn der Index fuehrt. Leer heisst: der Index ist aus (Prozess
    /// ohne native SQLite-Ablage) oder noch nicht gefuellt.
    /// </summary>
    /// <returns>Eine Zeile je Art mit Anzahl und Groesse.</returns>
    private static string CacheIndexText(string? dataFolder)
    {
        try
        {
            // F-M1091: die Diagnose ist der Ort, an dem der Betreiber nachsieht — sie darf den Index
            // nicht "off" nennen, nur weil seit dem Start noch kein Lauf ihn konfiguriert hat.
            Registry.CacheIndex.Configure(dataFolder);
            return Registry.CacheIndex.Describe();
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
            // Was der GC als erreichbar ansieht (nach der letzten Sammlung, ohne Collect).
            GcHeapBytes = GC.GetTotalMemory(false),
            // Was das Betriebssystem dem Prozess gibt — die Zahl, die im Container zählt.
            WorkingSetBytes = Environment.WorkingSet,
            PrivateBytes = System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64,
            Gen0 = GC.CollectionCount(0),
            Gen1 = GC.CollectionCount(1),
            Gen2 = GC.CollectionCount(2),
            // Zeilen, die der geteilte Kontext gerade mitführt — der größte eigene Posten (F-M769).
            // F-M952: auch diese Zahl wird unter dem gemeinsamen Schloss gelesen, damit sie nicht
            // mitten in ein Sammelschreiben fällt.
            // F-M1050: dazu die Aufteilung nach Area — die Summe allein nennt keinen Verursacher.
            TrackedRows = TrackedRowCount(db),
            TrackedByArea = TrackedRowsByArea(db)
        };
    }

    /// <summary>
    /// F-M952: die Zahl der Zeilen, die der geteilte Kontext mitführt — gelesen unter dem gemeinsamen
    /// Schloss, damit sie nicht mitten in ein Sammelschreiben fällt.
    /// </summary>
    /// <param name="db">Der geteilte Datenbankzugang.</param>
    /// <returns>Die Zahl der geführten Zeilen.</returns>
    private static int TrackedRowCount(Data.ScribeSqliteContext db)
    {
        lock (db.Gate)
        {
            return db.ChangeTracker.Entries().Count();
        }
    }

    /// <summary>
    /// F-M1050: welche AREA die Zeilen haelt, nicht nur wie viele es sind.
    /// <para>
    /// WARUM ES DIESE AUFTEILUNG GIBT: am 15.12.2026 standen im Upload-Lauf 73.041 gehaltene Zeilen und
    /// 1,17 GB Heap auf prod, aber niemand konnte sagen, aus welcher Tabelle sie kommen. Ohne diese
    /// Zahl wird am falschen Ort gespart — die Summe allein nennt keinen Verursacher.
    /// </para>
    /// </summary>
    /// <param name="db">Der geteilte Datenbankzugang.</param>
    /// <returns>Zeilen je Entitaetsname, absteigend.</returns>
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
    /// F-M778: rows, bytes and file size of the TMDb shelf, so its ceilings can be checked from outside.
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
