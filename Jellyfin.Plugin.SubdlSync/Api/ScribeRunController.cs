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
/// The manual run of one direction — "Run download now" and "Run upload now" in the UI.
/// </summary>
/// <remarks>
/// WHY THIS PATH EXISTS (F-M886, operator correction 03.12.2026, verbatim: "Only stop the scheduled
/// upload/download when a recovery fire is pending in that direction. Not manual. That is
/// a difference and was communicated clearly"):
/// <para>
/// Backing off before a pending recovery fire is a rule of the SCHEDULE, not of
/// intent. The scheduled run has no emergency — it may wait until the fire is due, because
/// nobody is waiting for it anyway. A manual run is the opposite: the operator sits in front of it and
/// wants to see something now. Until 12.4.2.0 the button went through Jellyfin's task API
/// (<c>POST /ScheduledTasks/Running/{id}</c>) and thus through the SAME pre-check as the schedule —
/// it ended in 0.2 ms as "Completed", without writing a single line. Measured on prod on
/// 03.12.2026, 06:49:22.
/// </para>
/// <para>
/// The manual run therefore starts the direction directly through the dispatcher
/// (<see cref="ScribeEventDispatcher.TriggerCycle(string)"/>), with its own reason
/// <c>manual-download</c> / <c>manual-upload</c>. The pre-check of the schedule is not
/// consulted; only the rules that always apply still take effect (direction enabled, no assignment
/// in the same process, cadence via the coordinator).
/// </para>
/// </remarks>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
// F-M886: NO placeholder for the action name in the class route. If one puts `Plugins/SubdlSync/`
// plus `[action]` there and additionally `Run` on the action route, ASP.NET APPENDS the action route — the
// route was then called `Plugins/SubdlSync/Run/Run`, and the button in the GUI ran into a 405. Measured
// on prod on 03.12.2026 (POST Run/Run -> 400 bad-direction, POST Run -> 405).
[Route("Plugins/SubdlSync")]
public class ScribeRun : ControllerBase
{
    private readonly ILogger<ScribeRun> _logger;

    /// <summary>Initializes the controller.</summary>
    /// <param name="logger">Logger.</param>
    public ScribeRun(ILogger<ScribeRun> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Starts a direction by hand: <c>download</c> or <c>upload</c>.
    /// </summary>
    /// <param name="direction">The direction — <c>download</c> or <c>upload</c>.</param>
    /// <returns>Whether the run was started and why not, if it was not.</returns>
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

        // The same barrier as in the schedule, but ONLY this one: a disabled direction does not start
        // by hand either — there is no fire in the way there, but an operator setting.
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

        // manual-download / manual-upload: a reason of its own, so that the log shows who started it.
        // Since F-M886 was dropped (30.11.2026) there is no schedule pre-check left that would have to
        // tell a scheduled run apart from a manual one — the reason remains for the log.
        // F-M897: the manual run deliberately does NOT fetch a fire scope; it always asks all engines.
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
            // Not an error: the dispatcher accepts no second cycle. The operator gets the
            // reason in plain text instead of a silent button.
            LogUtil.Normal(_logger,
                "[Sub Scribe-D] {Direction} run started by hand ({Reason}) — refused: a cycle is already running or this direction is queued.",
                dir == "download" ? "download" : "upload", grund);
        }

        return Ok(new { ok = true, started = gestartet, reason = gestartet ? grund : "cycle-busy" });
    }
}
