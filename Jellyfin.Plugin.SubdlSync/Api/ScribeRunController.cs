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
using Jellyfin.Plugin.SubScribe.Pipeline;
using Jellyfin.Plugin.SubScribe.ScheduledTasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// Der Handlauf einer Richtung — „Run download now" und „Run upload now" in der Oberfläche.
/// </summary>
/// <remarks>
/// WARUM ES DIESEN WEG GIBT (F-M886, Betreiber-Korrektur 03.12.2026, wörtlich: „Nur den scheduled
/// upload/download unterbinden bei anliegendem recovery fire in die Richtung. Nicht manual. Das ist
/// ein Unterschied und war deutlich kommuniziert"):
/// <para>
/// Der Rücktritt vor einem anliegenden Recovery-Feuer ist eine Regel des ZEITPLANS, nicht des
/// Willens. Der geplante Lauf hat keinen Eilfall — er darf warten, bis das Feuer fällig ist, weil
/// ohnehin niemand auf ihn wartet. Ein Handlauf ist das Gegenteil: der Betreiber sitzt davor und
/// will jetzt etwas sehen. Bis 12.4.2.0 lief der Knopf über Jellyfins Aufgaben-API
/// (<c>POST /ScheduledTasks/Running/{id}</c>) und damit durch DIESELBE Vorprüfung wie der Zeitplan —
/// er endete in 0,2 ms als „Completed", ohne eine Zeile zu schreiben. Gemessen auf prod am
/// 03.12.2026, 06:49:22.
/// </para>
/// <para>
/// Der Handlauf startet die Richtung deshalb direkt über den Verteiler
/// (<see cref="ScribeEventDispatcher.TriggerCycle(string)"/>), mit eigenem Grund
/// <c>manual-download</c> / <c>manual-upload</c>. Die Vorprüfung des Zeitplans wird dabei nicht
/// befragt; nur die Regeln, die immer gelten, greifen weiter (Richtung eingeschaltet, keine Zuweisung
/// im gleichen Prozess, Takt über den Koordinator).
/// </para>
/// </remarks>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
// F-M886: KEIN Platzhalter für den Aktionsnamen im Klassenweg. Traegt man dort `Plugins/SubdlSync/`
// plus `[action]` ein und am Aktionsweg zusaetzlich `Run`, haengt ASP.NET den Aktionsweg AN — die
// Route hiess dann `Plugins/SubdlSync/Run/Run`, und der Knopf im GUI lief auf einen 405. Gemessen
// auf prod am 03.12.2026 (POST Run/Run -> 400 bad-direction, POST Run -> 405).
[Route("Plugins/SubdlSync")]
public class ScribeRun : ControllerBase
{
    private readonly ILogger<ScribeRun> _logger;

    /// <summary>Initialisiert den Controller.</summary>
    /// <param name="logger">Logger.</param>
    public ScribeRun(ILogger<ScribeRun> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Startet eine Richtung von Hand: <c>download</c> oder <c>upload</c>.
    /// </summary>
    /// <param name="direction">Die Richtung — <c>download</c> oder <c>upload</c>.</param>
    /// <returns>Ob der Lauf gestartet wurde und warum nicht, wenn er es nicht wurde.</returns>
    [HttpPost("Run")]
    public IActionResult Run([FromQuery] string? direction)
    {
        string dir = (direction ?? string.Empty).Trim().ToLowerInvariant();
        if (dir != "download" && dir != "upload")
        {
            return BadRequest(new { ok = false, error = "bad-direction", allowed = new[] { "download", "upload" } });
        }

        var config = Plugin.Instance?.Configuration;
        if (config == null)
        {
            return StatusCode(503, new { ok = false, error = "plugin-not-loaded" });
        }

        // Dieselbe Schranke wie im Zeitplan, aber NUR diese: eine abgeschaltete Richtung startet auch
        // von Hand nicht — dort ist kein Feuer im Weg, sondern eine Einstellung des Betreibers.
        bool eingeschaltet = dir == "download" ? config.AnyDownloadEnabled : config.AnyUploadEnabled;
        if (!eingeschaltet)
        {
            return Ok(new { ok = false, started = false, reason = "direction-disabled" });
        }

        var dispatcher = ScribeEventDispatcher.Instance;
        if (dispatcher == null)
        {
            return StatusCode(503, new { ok = false, error = "dispatcher-unavailable" });
        }

        // manual-download / manual-upload: eigener Grund, damit im Protokoll steht, wer gestartet hat.
        // Seit der Streichung von F-M886 (30.11.2026) gibt es keine Vorpruefung des Zeitplans mehr, die
        // einen geplanten von einem Handlauf unterscheiden muesste — der Grund bleibt fuer das Protokoll.
        // F-M897: der Handlauf holt bewusst KEINEN Feuer-Umfang ab; er fragt immer alle Engines.
        string grund = "manual-" + dir;
        bool gestartet = dispatcher.TriggerCycle(grund);
        if (gestartet)
        {
            LogUtil.Normal(_logger,
                "[Sub Scribe-D] {Direction} run started by hand ({Reason}).",
                dir == "download" ? "download" : "upload", grund);
        }
        else
        {
            // Kein Fehler: der Verteiler nimmt keinen zweiten Zyklus an. Der Betreiber bekommt den
            // Grund im Klartext statt eines stummen Knopfes.
            LogUtil.Normal(_logger,
                "[Sub Scribe-D] {Direction} run started by hand ({Reason}) — refused: a cycle is already running or this direction is queued.",
                dir == "download" ? "download" : "upload", grund);
        }

        return Ok(new { ok = true, started = gestartet, reason = gestartet ? grund : "cycle-busy" });
    }
}
