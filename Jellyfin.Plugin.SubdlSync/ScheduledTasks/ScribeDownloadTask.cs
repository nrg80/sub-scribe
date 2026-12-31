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
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.SubScribe.Pipeline;

namespace Jellyfin.Plugin.SubScribe.ScheduledTasks;

/// <summary>
/// Scheduled task for the SubDL download pipeline ([D] DL-29/DL-28).
/// Refetch interval comes from RefetchInterval (unified since RT-05; default: monthly).
/// </summary>
public class ScribeDownloadTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly ILogger<ScribeDownloadTask> _logger;
    private readonly ILoggerFactory _loggerFactory;

    /// <summary>
    /// Initializes a new instance of the <see cref="ScribeDownloadTask"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="mediaSourceManager">Media source manager.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="loggerFactory">Logger factory.</param>
    public ScribeDownloadTask(ILibraryManager libraryManager, IMediaSourceManager mediaSourceManager, ILogger<ScribeDownloadTask> logger, ILoggerFactory loggerFactory, ScribeEventDispatcher? dispatcher = null, ScheduledTasks.ScribeSchedulerCoordinator? coordinator = null)
    {
        _libraryManager = libraryManager;
        _mediaSourceManager = mediaSourceManager;
        _logger = logger;
        _loggerFactory = loggerFactory;
    }

    /// <inheritdoc />
    public string Name => "Sub Scribe — Subtitle Download";

    /// <inheritdoc />
    public string Key => "SubdlSyncDownloadTask";

    /// <inheritdoc />
    public string Description => "Searches missing subtitles for the selected libraries on SubDL and downloads them as external .srt files.";

    /// <inheritdoc />
    // UP-30: every task this plugin schedules reports ONE category, so the dashboard shows one
    // group instead of splitting the plugin's work.
    public string Category => "Sub Scribe";

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        // UP-01 (user decision 08.09.2026): no default triggers — the ScribeSchedulerCoordinator
        // owns all scheduled fires (diced per-installation anchors + jitter). OnArrival =
        // watcher only; Manual = dashboard only. JF persists these defaults once at first
        // registration; existing installs must have their stored DailyTrigger cleared once
        // (the coordinator also clears stale triggers at startup).
        return []; // empty — scheduled fires come from ScribeSchedulerCoordinator only
    }

    /// <summary>
    /// DL-28: interval mapping to a minimum gap between refetch runs. Applied
    /// PER ITEM by the pipeline (never-searched items always pass immediately);
    /// Manual is handled here as a hard skip.
    /// </summary>
    public static TimeSpan IntervalToGap(UpdateInterval interval) => interval switch
    {
        UpdateInterval.TwiceDaily => TimeSpan.FromHours(12),
        UpdateInterval.Weekly => TimeSpan.FromDays(7),
        UpdateInterval.TwiceWeekly => TimeSpan.FromDays(3.5),
        UpdateInterval.Monthly => TimeSpan.FromDays(30),
        UpdateInterval.Daily => TimeSpan.FromDays(1), // (user decision 11.09.2026): Daily was gap=0 (every daily run re-searched everything); now a 1-day refetch gap — a no-candidates item is re-searched tomorrow, not on every arrival follow-up.
        _ => TimeSpan.Zero
    };

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            _logger.LogError("[Sub Scribe-D] Plugin instance missing — cannot run.");
            return;
        }

        // Operator order 08.10.2026: this task WAITS for a cycle whose seed may run for minutes, so
        // marking its direction running here lit a lamp for work that had not started — measured on
        // prod, the Seeder scanned while Download and Upload were both already blue. The direction
        // marks itself when its own run begins (ScribeEventDispatcher.MarkDirectionRunning); this
        // task only records the outcome it waited for.
        var config = plugin.Configuration;
        // TM-28: the library id correction worker needs the seeder even when both directions
        // are switched off, so the task starts the cycle whenever EITHER a direction or the ids
        // worker has work. The dispatcher then decides what actually runs.
        if (!config.AnyDownloadEnabled && !config.CorrectLibraryIdsEnabled)
        {
            // LG-16 (operator decision 20.10.2026: "We have no disabled in the traffic light").
            // The lamps know run/ok/fail/cancel/skip/defer — a disabled direction rendered as a
            // grey "skip", which reads like a run that skipped something. Nothing ran, so nothing
            // is claimed: the log carries the line, the row stays as it is.
            LogUtil.Normal(_logger, "[Sub Scribe-D] Download pipeline disabled — run skipped, no worker row (LG-16).");
            return;
        }

        // RS-22 was dropped on 30.11.2026 (operator decision: "Then the feature goes away with it").
        // The anchor stepped back as long as a restart fire was pending for this direction — measured
        // on 03.12.2026 five times, every time for an appointment a good 20 hours in the future. The
        // step-back saved nothing: an exhausted source switches itself off within the run (RS-04,
        // SR-41, SR-24), the anchor then only asks the remaining engines. In return the library keeps
        // running. SR-24: a fire brings its scope along (only the exhausted engines) and is picked up
        // here once.
        var scope = ScribeSchedulerCoordinator.Instance?.TakeFiredScope(upload: false);

        // RT-05 (user decision 12.09.2026): the task hands over to the event
        // dispatcher (seed → download → upload → reseed). Idempotent: a cycle
        // already running makes this a no-op.
        // Wait for the cycle to end so the task-completion line is real.
        var dispatcher = ScribeEventDispatcher.Instance;
        if (dispatcher == null)
        {
            RecordWorker(plugin, Registry.WorkerRunRegistry.Outcome.Failed, "dispatcher unavailable");
            return;
        }
        // : the start of this task, so that a later completion closes only the row
        // this run created itself.
        DateTime startUtc = DateTime.UtcNow;
        var started = dispatcher.TriggerCycle("scheduled-download", scope);
        if (!started)
        {
            // LG-16: a cycle is already running and this direction is part of it, but THIS task
            // ran nothing. The deferral belongs in the log, not in a row that would have to borrow
            // the running cycle's timestamp.
            LogUtil.Normal(_logger, "[Sub Scribe-D] cycle already active — this task ran nothing, no worker row (LG-16).");
            return;
        }
        try
        {
            // The cycle's real end. A false return means the wait cap expired while the cycle was
            // still working — the seeder, not this task, is the honest status source then. This task
            // does no work of its own: it starts the cycle and waits.
            // UP-33 (operator order 06.12.2026: "the bar, run the correct percentage ... as a ratio of the
            // total queue"): this task does no work of its own — it waits for the cycle. So that the
            // bar in Jellyfin's task list moves anyway, the waiting side reports the live state of the
            // direction every three seconds. Before that the bar stayed without a value, because the dispatcher
            // gave its progress to a progress object without a receiver.
            var waitFlag = dispatcher.WaitForCycleAsync(TimeSpan.FromMinutes(30), cancellationToken);
            progress?.Report(1);
            while (!waitFlag.IsCompleted)
            {
                var tick = await Task.WhenAny(waitFlag, Task.Delay(TimeSpan.FromSeconds(3), cancellationToken)).ConfigureAwait(false);
                var stand = Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Get(upload: false);
                if (stand.Total > 0)
                {
                    progress?.Report(Math.Max(1d, stand.Percent));
                }

                if (ReferenceEquals(tick, waitFlag))
                {
                    break;
                }
            }

            bool cycleFinished = await waitFlag.ConfigureAwait(false);
            // The seeder's and this direction's fate IN THIS CYCLE, both read from memory: the
            // stored seeder row is left untouched by a pre-check skip and can carry an older fate.
            // A quota stop or a failed cycle outranks a green "ok" (prod 30.09.2026: daily limit
            // 429 after 2 of 1144 items, and a failed upload cycle, both shown as ok before).
            var (seedOutcome, seedDetail) = dispatcher.GetSeederOutcome();
            var (dirOutcome, dirDetail) = dispatcher.GetDirectionOutcome(upload: false);
            // Operator order 08.10.2026: the direction writes its OWN row (start to finish) when its
            // run begins, so this task must not repaint it with a cycle-level summary — that summary
            // is what made every direction row carry the seeder's sentence. It writes only for a
            // direction whose run never began (empty queue, lock busy), where the row would otherwise
            // keep a stale outcome.
            if (dispatcher.DirectionRowWritten(upload: false))
            {
                return;
            }

            // LG-16 (operator decision 20.10.2026): a download held back by a spent allowance ran
            // nothing, so it gets no row at all — least of all one carrying the seeder's sentence.
            if (dispatcher.DownloadHeldByAllowance())
            {
                return;
            }

            // LG-16: neither row guard above returned, so this direction's run never began —
            // nothing ran. Writing DescribeCycle here made the Download line carry the SEEDER's
            // sentence, which is a status for work that did not happen. Log only.
            LogUtil.Normal(
                _logger,
                "[Sub Scribe-D] cycle finished without a download run (cycleFinished {Done}, seeder {SO}/{SD}, direction {DO}/{DD}) — no worker row (LG-16).",
                cycleFinished,
                seedOutcome ?? "-",
                seedDetail ?? "-",
                dirOutcome ?? "-",
                dirDetail ?? "-");
        }
        catch (OperationCanceledException)
        {
            // UP-31 (15.09.2026, user decision): the stop button aborts the CURRENT run — the
            // dispatcher unwinds the cycle gracefully.
            // LG-15 (user decision 03.10.2026): a JELLYFIN RESTART is not a user stop. This catch
            // used to write a stop marker and call RequestUserStop unconditionally, and that call
            // sets Cancelled for BOTH directions — so a restart at 14:18 painted the download as
            // "user stop" although its own run had finished clean at 14:08, and the upload side as
            // stopped by a button nobody pressed. The stop marker is the discriminator: the Stop
            // endpoint writes it BEFORE it signals, a shutdown never does. Without it this is a
            // restart, and the work that did land is reported as such.
            if (Pipeline.PipelineStopSignal.HasMarker(plugin.DataFolderPath, upload: false))
            {
                dispatcher.RequestUserStop("download task cancelled");
                RecordWorker(plugin, Registry.WorkerRunRegistry.Outcome.Cancelled, "user stop");
            }
            else if (dispatcher.DirectionRowWritten(upload: false))
            {
                // The run's own row is already there and stays: it describes work that really
                // happened before the restart.
                LogUtil.Normal(_logger, "[Sub Scribe-D] jellyfin restart — the run's own row stands.");
            }
            else
            {
                // LG-16: the restart cut this task before any download run began, so "ok / restart"
                // claimed a run that never happened. Log only.
                LogUtil.Normal(_logger, "[Sub Scribe-D] jellyfin restart before any download run — no worker row (LG-16).");
            }
        }
        finally
        {
            //  (operator 14.12.2026: "Yes. Like upload please"): the same assurance the
            // upload got with CF-18. If this task ends while its row still says
            // "run", it is closed here with the result of the run. Measured on
            // 13.12.2026: the download finished cleanly at 22:32:07 ("download: finished — lock
            // released"), but the traffic light showed "failed" with "the row was still open at the next
            // start — no end was recorded", because nobody had written the end to THIS row.
            try
            {
                var row = plugin.WorkerRuns.List()
                    .FirstOrDefault(r => string.Equals(
                        r.Id, Registry.WorkerRunRegistry.DownloadWorkerKey, StringComparison.Ordinal));
                bool stillOpen = row != null
                    && string.Equals(row.Outcome, Registry.WorkerRunRegistry.Outcome.Running, StringComparison.Ordinal)
                    && row.Started.HasValue
                    && row.Started.Value >= startUtc;
                if (stillOpen)
                {
                    var (finalOutcome, endeDetail) = dispatcher.GetDirectionOutcome(upload: false);
                    RecordWorker(
                        plugin,
                        finalOutcome ?? Registry.WorkerRunRegistry.Outcome.Ok,
                        endeDetail ?? "run ended without an end of its own ()");
                    LogUtil.Detail(
                        _logger,
                        "[Sub Scribe-D] the download row was still open when this task ended — closed with the run's own result ().");
                }
            }
            catch (Exception ex)
            {
                LogUtil.Detail(_logger, "[Sub Scribe-D] closing an open download row failed: {Msg}", ex.Message);
            }
        }
    }

    /// <summary>
    /// Stores this worker's last run in the data file. The task-completion line above is Jellyfin's own
    /// record and evaporates on restart; this row is what the configuration page reads.
    /// <para>
    /// The dry-run note is appended ONLY while a dry run is active: in that mode the numbers in the log
    /// are hypothetical, and a reader who cannot see the flag would take the run for a real one. When
    /// the flag is off the line stays clean.
    /// </para>
    /// </summary>
    private void RecordWorker(Plugin plugin, string outcome, string detail)
    {
        // The dry-run note is a FLAG, not text: the line shows light, date and outcome only.
        plugin.WorkerRuns.Finish(Registry.WorkerRunRegistry.DownloadWorkerKey, Name, outcome, detail, plugin.Configuration.DownloadDryRun);
    }

    /// <summary>Marks the start of this worker's run, so the recorded time is the run's beginning.</summary>
    private void RecordWorkerStart(Plugin plugin)
        => plugin.WorkerRuns.Start(Registry.WorkerRunRegistry.DownloadWorkerKey, Name, dryRun: plugin.Configuration.DownloadDryRun);
}