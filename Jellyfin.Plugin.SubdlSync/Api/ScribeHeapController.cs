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
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// F-M1072: eine Speicheraufnahme ohne Shell und ohne Docker-Socket. Der Dienst laeuft im selben
/// Prozess wie der Speicher, den die Aufnahme zeigen soll — er kann ihn selbst schreiben.
/// </summary>
[ApiController]
[Route("Plugins/SubdlSync")]
public class ScribeHeapController : ControllerBase
{
    private const string DateiName = "heap.dmp";
    private static readonly SemaphoreSlim Einmal = new(1, 1);
    private readonly ILogger<ScribeHeapController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ScribeHeapController"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    public ScribeHeapController(ILogger<ScribeHeapController> logger)
    {
        _logger = logger;
    }

    /// <summary>F-M1072: schreibt eine Speicheraufnahme in den Datenordner des Plugins.</summary>
    /// <returns>Pfad, Groesse und Dauer.</returns>
    [Authorize]
    [HttpPost("Heap")]
    public async Task<ActionResult<object>> Aufnehmen()
    {
        if (!Einmal.Wait(0))
        {
            return Conflict(new { Error = "an heap capture is already running" });
        }

        try
        {
            var ordner = Plugin.Instance?.DataFolderPath;
            if (string.IsNullOrWhiteSpace(ordner))
            {
                return StatusCode(503, new { Error = "the plugin has no data folder" });
            }

            Directory.CreateDirectory(ordner);
            var ziel = Path.Combine(ordner, DateiName);
            if (System.IO.File.Exists(ziel))
            {
                System.IO.File.Delete(ziel);
            }

            // F-M1072: erst aufraeumen, dann aufnehmen. Ohne diesen Schritt enthaelt die Aufnahme auch
            // den Muell, den der GC noch nicht geholt hat — sie saehe groesser aus als der lebende
            // Speicher und wuerde die falsche Frage beantworten.
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

            int pid = Environment.ProcessId;
            var takt = Stopwatch.StartNew();
            var client = new DiagnosticsClient(pid);
            await Task.Run(() => client.WriteDump(DumpType.WithHeap, ziel, false)).ConfigureAwait(false);
            takt.Stop();

            var groesse = new FileInfo(ziel).Length;
            _logger.LogInformation(
                "[Sub Scribe-Heap] capture written: {Bytes} bytes in {Seconds} s (F-M1072)",
                groesse,
                takt.Elapsed.TotalSeconds);
            return Ok(new
            {
                File = ziel,
                Bytes = groesse,
                Seconds = Math.Round(takt.Elapsed.TotalSeconds, 1),
                Download = "Plugins/SubdlSync/Heap"
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Sub Scribe-Heap] capture failed: {Msg}", ex.Message);
            return StatusCode(500, new { Error = ex.Message });
        }
        finally
        {
            Einmal.Release();
        }
    }

    /// <summary>F-M1072: gibt die Aufnahme zurueck.</summary>
    /// <returns>Die Datei.</returns>
    [Authorize]
    [HttpGet("Heap")]
    public ActionResult Herunterladen()
    {
        var ordner = Plugin.Instance?.DataFolderPath;
        if (string.IsNullOrWhiteSpace(ordner))
        {
            return StatusCode(503);
        }

        var pfad = Path.Combine(ordner, DateiName);
        if (!System.IO.File.Exists(pfad))
        {
            return NotFound();
        }

        return PhysicalFile(pfad, "application/octet-stream", DateiName);
    }
}
