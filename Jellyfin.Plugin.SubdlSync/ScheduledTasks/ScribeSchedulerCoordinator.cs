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
using System.Globalization;
using System.Linq;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.SubScribe.Pipeline;

namespace Jellyfin.Plugin.SubScribe.ScheduledTasks;

/// <summary>
/// THE scheduler (UP-01 08.09.2026, 12.09.2026, 14.09.2026):
/// one owner of all due times — refetch anchors (diced once per installation,
/// persisted in plugin config), recovery fires (RS-10, persisted to
/// recovery-fires.json since RS-13) and the weekly database refresh job. A 30-s tick
/// fires due jobs THROUGH the global run lock: busy lock → the job defers by
/// JobSpacingMinutes (config, default 15) and retries — nothing is dropped,
/// nothing overlaps. A missed anchor slot IS caught up (DL-28): the slot fires on the
/// first tick where it is past-due and unconsumed, and the persisted marker keeps it from
/// stacking or replaying across a restart. Past-due recovery fires fire on the next tick. Jobs are
/// queued via ITaskManager so they stay visible/manually triggerable in the
/// dashboard; the event dispatcher executes them (see its header).
/// </summary>
public sealed class ScribeSchedulerCoordinator : IDisposable
{
    /// <summary>
    /// RS-10: singleton reference — pipelines (built outside DI by
    /// PluginServiceRegistrator) reach the coordinator to schedule recovery fires
    /// without a constructor-injection detour. Set once by the DI singleton, cleared on dispose.
    /// </summary>
    public static ScribeSchedulerCoordinator? Instance { get; private set; }

    /// <summary>
    /// RS-15-Nachtrag: single probe for the plugin data folder. Live it points at the plugin
    /// instance's data folder; tests override it so the stop-marker directory is separate from the
    /// configuration directory that holds recovery-fires.json.
    /// </summary>
    public static Func<string?> DataFolder { get; set; } = () => Plugin.Instance?.DataFolderPath;

    /// <summary>
    // RS-21: requirement marker added for traceability.
    /// LG-12 (rev.10): crypto-RNG uint32 for jitter dicing — every recovery
    /// fire rolls its own offset, direction-independent.
    /// </summary>
    private static uint GetCryptoUInt32()
    {
        var buf = RandomNumberGenerator.GetBytes(4);
        return BitConverter.ToUInt32(buf, 0);
    }

    private const int TickSeconds = 30;

    private readonly ITaskManager _taskManager;
    private readonly ILogger<ScribeSchedulerCoordinator> _logger;
    private readonly string _configDirectory;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    // RS-13 (user report 14.09.2026): pending recovery fires used to live in RAM
    // only — a JF restart (deploy/manual) silently discarded a scheduled quota-reset
    // fire (verified: 02:30 fire lost to the 23:05 restart; nothing fired at all).
    // The fire is now mirrored to recovery-fires.json and re-loaded on startup,
    // including past-due fires (they fire on the next tick immediately).
    private const string RecoveryFile = "recovery-fires.json";

    // (user decision 29.09.2026): the weekly anchor markers lived in RAM only. The dedup
    // test is `_lastXMarker != marker` with NO window bound, so on the anchor DAY, from the
    // anchor time until midnight, every Jellyfin restart re-claimed the slot and re-fired
    // the job. Measured on prod 28.09.2026 (OSHash anchor Sunday 07:46 local): 23 restarts,
    // 22 OSHash fires, of which exactly ONE was the real anchor fire (07:46:22, 5.2 h after
    // the previous restart) — the other 21 landed 0-1 s after a "Loaded assembly" line,
    // which is the signature of a restart, not of the scheduler. The database refresh
    // carries the same shape on its own anchor day. The markers are now mirrored to
    // anchor-fires.json and restored on startup, so a restart stops re-claiming a slot
    // that already fired today. The marker counts the CLAIM, not the outcome — a run that
    // fails after being queued stays consumed for the day, exactly as it did before.
    // (user decision 29.09.2026): ALL scheduler state is persisted, not just the two
    // weekly anchor markers. Every dedup test in this class was answered against a RAM
    // field, so a Jellyfin restart re-claimed slots that had already fired: the anchor
    // markers (22 OSHash fires against 1 real anchor fire on prod 28.09.), the refetch
    // slot (3 replayed catch-ups on the test instance) and the postprocessing slot
    // (22 fires, 20 of them 0-1 s after a restart). The whole state — four markers, the
    // catch-up flag and the three lock-busy deferrals — now lives in one file and is
    // restored on startup. Written at most once per tick, only when something changed.
    private const string SchedulerStateFile = "scheduler-state.json";
    private bool _stateDirty;

    // RS-10 (user decision 09.09.2026): one-shot recovery fires per direction. When a
    // pipeline hits the daily limit with ContinueAfterLimit OFF, it stops clean AND asks
    // the coordinator to re-fire JUST that direction after the quota reset
    // (next reset + 30..300 min jitter, LG-12 rev.11; 's 5..30 window replaced).
    // SR-24: the fifth source gets its own window (SubsourceBackoff.DayLow/DayHigh, 15..45).

    /// <summary>LG-12: lower addition of the quota fires in minutes (os and subdl).</summary>
    public const int QuotaJitterLowMinutes = 30;

    /// <summary>
    /// SR-38 (operator order 25.12.2026: "die 5 plus 20 Minuten"): lower addition of the wyzie reset
    /// ping. The provider's own reset is at the day boundary; the ping waits this many minutes, so it
    /// does not race the reset itself.
    /// </summary>
    public const int WyziePingLowMinutes = 5;

    /// <summary>
    /// SR-38 (operator correction 25.12.2026: "Plus 5 plus 10 Minuten"): upper addition of the wyzie
    /// reset ping — 5 to 10 minutes after the reset.
    /// </summary>
    public const int WyziePingHighMinutes = 10;

    /// <summary>
    /// SR-24 (operator instruction 04.12.2026: "The maximum of the pending daily limits is
    /// voted on: subdl download, subdl api, subsource api daily, ope subtitles daily. First max, then jitter 30 min
    /// to 240 min."): upper addition of the DAY fires — lowered from 300 to 240 minutes, because the roll
    /// now comes AFTER the vote and no longer per event.
    /// </summary>
    public const int QuotaJitterHighMinutes = 240;

    /// <summary>SR-24: lower addition of the OWN hourly fire (the fixed 5 minutes).</summary>
    public const int HourJitterLowMinutes = 5;

    /// <summary>SR-24: upper addition of the own hourly fire ("plus 5 min plus 35 min").</summary>
    public const int HourJitterHighMinutes = 35;
    // One entry per direction; consumed on fire (one-shot, no persistence — a
    // restart before the reset simply falls back to the regular anchors, acceptable).
    private DateTime? _recoveryFireDownloadUtc;
    private DateTime? _recoveryFireUploadUtc;

    // UP-29 (operator finding 15.11.2026, "a defer by 15 min shows up nowhere, instead the defer goes
    // to the old anchor"): every pending fire carries WHY it waits. Until now the moment and the
    // reason were read from two different places — the moment from the fire, the reason from the
    // worker row — so a fresh deferral was printed with the PREVIOUS run's cause (live 15.11.2026
    // 03:49: fire at 04:24 for a quota reset, while the real wait was the library scan that had
    // just deferred the seed by 15 min).
    //
    // A TOKEN, not a sentence: the fire file is a hand-rolled {"download":"…","upload":"…"} pair that
    // LoadRecoveryFires splits on ',' and ':' — a sentence containing either character would break
    // the parser. The readable text is built from the token in PendingFireReason.
    private string? _recoveryFireDownloadWhy;
    private string? _recoveryFireUploadWhy;

    // SR-24 (operator decision 30.11.2026: "Then the function goes with it" + earlier "only those
    // engines that ran into the quota refire"): the fire remembers WHICH sources requested it.
    // The set travels with the due time, so that a run asks only those engines when it fires — the
    // others have missed nothing in the meantime. Empty means "no restriction" (all engines);
    // that is the normal case (anchor, arrival, manual run, deferral).
    private readonly System.Collections.Generic.HashSet<string> _recoveryFireDownloadSources = new(StringComparer.Ordinal);
    private readonly System.Collections.Generic.HashSet<string> _recoveryFireUploadSources = new(StringComparer.Ordinal);

    // SR-24 (operator instruction 04.12.2026: "Introduce a separate recovery fire for the hourly limit
    // of subsource. Moment is the hour after next plus 5 min plus 35 min. So ss hourly exhausted at
    // 13:22 -> recovery between 15:05 and 15:35"): there are TWO fire pools per direction.
    //
    //  - DAY: the MAXIMUM of the reported deadlines is voted on — and WITHOUT jitter ("please with the
    //    metric daily limits without jitter. The jitter then on top"). Only on the winner comes ONE roll
    //    of 30..240 minutes. The roll hangs on the chosen moment, not on the event: the same deadline
    //    does not roll anew on every request.
    //  - HOUR (only the fifth source, reported as window "hour"): a SEPARATE fire. Until here
    //    SR-24 "the later one wins" applied to both together — if the day fire lay later, the
    //    hour fire was invisible and the hour was only retried on the next day.
    private DateTime? _dayBaseDownloadUtc;
    private DateTime? _dayBaseUploadUtc;
    private DateTime? _hourFireDownloadUtc;
    private DateTime? _hourFireUploadUtc;
    private DateTime? _hourBaseDownloadUtc;
    private DateTime? _hourBaseUploadUtc;
    private string? _hourFireDownloadWhy;
    private string? _hourFireUploadWhy;
    private readonly System.Collections.Generic.HashSet<string> _hourFireDownloadSources = new(StringComparer.Ordinal);
    private readonly System.Collections.Generic.HashSet<string> _hourFireUploadSources = new(StringComparer.Ordinal);

    // RS-11: how many fires of each direction and pot have RUN since the last regular run
    // (on arrival, manual, refetch). The regular run resets them; the configuration caps them
    // (0..30, default 6). A fire that is only armed, deferred or dropped does not count.
    private int _dayFiresDownload;
    private int _dayFiresUpload;
    private int _hourFiresDownload;
    private int _hourFiresUpload;

    // SR-24: the scope of the run that JUST fired. The tick deletes the due time BEFORE it queues
    // the task; the scope must therefore travel along with the task. A one-time take-up, so that a second
    // run (manual run, arrival) does not run into the fire's restriction.
    private string[]? _firedScopeDownload;
    // SR-38: the day the wyzie reset ping was already tried (yyyyMMdd, UTC) — one attempt per day,
    // so a failed or pointless ping does not hammer the free /usage endpoint on every tick.
    private string? _wyziePingMarker;

    private string[]? _firedScopeUpload;

    // RS-15 (operator finding 29.12.2026): the recovery-fire fields are read, written and persisted
    // from the API thread (Stop), the scheduler tick and pipeline threads. One lock keeps the in-memory
    // state and the file in step: PersistRecoveryFires builds the snapshot and writes it inside the lock.
    private readonly object _fireLock = new();

    // DL-28 (20.09.2026): one-time global catch-up. If any anchor window is
    // missed, queue exactly one catch-up run. It does NOT stack per missed slot.
    // Reset when a regular anchor fire runs again.
    private bool _catchUpFired;

    private string? _lastFiredMarker;
    // ST-01: the spacing the refetch deferral PRINTS, now actually stored. Kept out of
    // GetPendingFires deliberately: the refetch slot is the pipeline cycle, not one worker, and the
    // direction lamps are painted from their own recovery fires.
    private DateTime _refetchDeferredUntil = DateTime.MinValue;
    private string? _lastPruneMarker; // Dedup for the weekly database refresh job
    private string? _lastOshashMarker; // ST-05: dedup for the weekly oshash-refresh job
    // UP-27 (operator decision 02.11.2026): there is no fixed anchor and no marker any more. The
    // postprocessing is ARMED — one timestamp, overwritten by every finished upload run ("the last
    // order wins"). MinValue means nothing is armed, i.e. no upload run is waiting to be resolved.
    private DateTime _postprocessArmUtc = DateTime.MinValue;
    // (user decision 14.09.2026): when the anchor fire defers on a busy
    // lock, back off JobSpacingMinutes instead of probing every 30 s — and the
    // reschedule is NOT bound to the 30-min anchor window anymore.
    private DateTime _pruneDeferredUntil = DateTime.MinValue;
    private DateTime _oshashDeferredUntil = DateTime.MinValue;
    // UP-29 (operator order 15.11.2026, "that should have been the case long ago"): every slot's pending moment
    // carries its own reason token, not just the two direction fires. Without it the status line paired
    // a fresh attempt with the PREVIOUS run's cause — the defect the download deferral showed live on
    // 15.11.2026 ("a defer by 15 min shows up nowhere, instead the defer goes to the old anchor").
    // Tokens only: the state file splits on ',' and ':'.
    private string? _refreshFireWhy;
    private string? _oshashFireWhy;
    private string? _postprocessFireWhy;
    // LG-18: the refetch is the cycle, not a worker — which is why its reason stood nowhere.
    private string? _refetchFireWhy;

    /// <summary>
    /// (user decision 25.09.2026: stop rescheduling at the limit): every
    /// reschedule of a slot (lock-busy defer, rate-limit spacing) is COUNTED. After <see cref="MaxRescheduleAttempts"/> (16) the
    /// rescheduling stops instead of silently pushing the same work forward
    /// forever. The slot's next REGULAR anchor picks the work up again — which is
    /// why giving up is a warning, not an error. Reset on a real fire, and at the
    /// daily roll-over (see <see cref="ResetDailyRescheduleBudget"/>).
    /// </summary>
    // UP-28: every reschedule is counted; after 16 the slot is refused. Log lines render {Limit},
    // so raising the constant touches no message text.
    private const int MaxRescheduleAttempts = 16;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _rescheduleCounts =
        new(StringComparer.Ordinal);

    /// <summary>
    /// UTC day the reschedule budget was last reset for. The counters are per-day, so a slot that
    /// exhausted its budget today gets a fresh one tomorrow instead of staying blocked until a
    /// restart — the counter lives in RAM, so without this the limit was effectively
    /// "until the next process start" (measured 25.09.2026: a slot sat at 11 attempts with no path
    /// back, because the refusal drops its recovery fire and a Manual install has no regular anchor
    /// that could clear it).
    /// </summary>
    private DateTime _rescheduleBudgetDayUtc = DateTime.UtcNow.Date;

    /// <summary>
    /// Counts one reschedule for a slot. Returns false when the attempt limit is
    /// exhausted — the caller must then NOT reschedule (the regular anchor owns
    /// the slot again).
    /// </summary>
    /// <param name="slot">Slot label: download, upload, postprocess, refresh, oshash, refetch.</param>
    /// <param name="reason">Why the reschedule happened (lock-busy, rate-limit, …) — log only.</param>
    /// <returns>True when another reschedule is still allowed.</returns>
    /// UP-28: one counter per slot, cleared on a real fire and by the per-day budget reset (TM-04).
    public bool TryCountReschedule(string slot, string reason)
    {
        ResetDailyRescheduleBudget();
        int attempt = _rescheduleCounts.AddOrUpdate(slot, 1, (_, old) => old + 1);
        if (attempt > MaxRescheduleAttempts)
        {
            // Warn exactly once when the limit is crossed; further attempts stay on
            // debug so a repeatedly-triggered slot cannot flood the log.
            if (attempt == MaxRescheduleAttempts + 1)
            {
                _logger.LogWarning(
                    "[Sub Scribe] {Slot} reschedule limit reached ({Limit}x, {Reason}) — NOT rescheduling again today; "
                    + "the budget resets at the next UTC day roll-over (00:00 UTC).",
                    slot, MaxRescheduleAttempts, reason);
            }
            else
            {
                LogUtil.Detail(_logger,
                    "[Sub Scribe] {Slot} reschedule refused again ({Attempt}x, limit {Limit}).",
                    slot, attempt, MaxRescheduleAttempts);
            }

            return false;
        }

        LogUtil.Detail(_logger,
            "[Sub Scribe] {Slot} reschedule {Attempt}/{Limit} ({Reason}).",
            slot, attempt, MaxRescheduleAttempts, reason);
        return true;
    }

    /// <summary>
    /// Clears the reschedule counter for a slot — called when the slot actually
    /// fired, i.e. the blockage cleared (user decision 25.09.2026).
    /// </summary>
    /// <param name="slot">Slot label, see <see cref="TryCountReschedule"/>.</param>
    public void ResetReschedule(string slot)
    {
        if (_rescheduleCounts.TryRemove(slot, out int had) && had > 0)
        {
            LogUtil.Detail(_logger, "[Sub Scribe] {Slot} reschedule counter reset (was {Count}).", slot, had);
        }
    }

    /// <summary>
    /// RS-11-Nachtrag 7 (operator instruction 29.12.2026): the current reschedule count for a slot,
    /// read-only. Returns 0 when the slot has never been rescheduled today. The count is the number of
    /// reschedules already consumed; the next attempt is <c>count + 1</c> (capped at
    /// <see cref="MaxRescheduleAttempts"/>).
    /// </summary>
    /// <param name="slot">Slot label, see <see cref="TryCountReschedule"/>.</param>
    /// <returns>The consumed reschedule count (0..<see cref="MaxRescheduleAttempts"/>).</returns>
    public int GetRescheduleCount(string slot)
    {
        return _rescheduleCounts.TryGetValue(slot, out int count) ? count : 0;
    }

    /// <summary>
    /// Clears the reschedule budget for every slot once the UTC day rolls over — the same boundary
    /// the SubDL quota reset uses. Called from the scheduler tick (so it also happens while nothing
    /// else is running) and from <see cref="TryCountReschedule"/> (so a trigger arriving right after
    /// midnight is never counted against yesterday's budget).
    /// <para>
    /// The counters are per-day on purpose: the limit exists to stop one slot from spinning inside a
    /// single day, not to block it across days. Without this the limit was unbounded in time,
    /// because a refused slot loses its recovery fire and cannot reach the on-fire reset.
    /// </para>
    /// </summary>
    public void ResetDailyRescheduleBudget()
    {
        var today = DateTime.UtcNow.Date;
        if (today <= _rescheduleBudgetDayUtc)
        {
            return;
        }

        _rescheduleBudgetDayUtc = today;
        int slots = _rescheduleCounts.Count;
        _rescheduleCounts.Clear();
        if (slots > 0)
        {
            LogUtil.Detail(_logger,
                "[Sub Scribe] reschedule budget reset for the new UTC day ({Slots} slot(s) cleared) (TM-04).",
                slots);
        }
    }

    /// <summary>
    /// RS-15 (order 18.10.2026): cancels this direction's pending one-shot fire, because pressing Stop
    /// in the GUI means "stop, and do not come back on your own".
    /// <para>
    /// Measured on 18.10.2026: Stop only cancelled the RUNNING cycle (<c>_stopCts</c>) and wrote a marker;
    /// the armed fire was untouched and nothing in the fire path reads that marker, so a deferred upload
    /// re-armed itself and started as if the operator had not pressed anything. The marker was not even a
    /// backstop: both pipelines clear the markers at run start, so the fire wiped its own stop signal.
    /// </para>
    /// <para>
    /// The slot's reschedule counter is reset as well: the fire was removed by the operator, not
    /// exhausted by the 16x budget, so the next genuine deferral gets its full allowance.
    /// </para>
    /// </summary>
    /// <param name="upload">Direction whose fire is cancelled.</param>
    /// <param name="reason">Why (log only).</param>
    /// <returns>True when a fire was pending and is now gone.</returns>
    public bool CancelPendingFire(bool upload, string reason)
    {
        DateTime? was;
        bool had;
        lock (_fireLock)
        {
            was = upload ? _recoveryFireUploadUtc : _recoveryFireDownloadUtc;
            had = was.HasValue || (upload ? _hourFireUploadUtc : _hourFireDownloadUtc).HasValue;
            if (!had)
            {
                LogUtil.Detail(_logger,
                    "[Sub Scribe] stop ({Direction}): no fire pending — nothing to cancel (RS-15).",
                    upload ? "upload" : "download");
                return false;
            }

            ClearDirectionFire(upload);
            ResetReschedule(upload ? "upload" : "download");
            PersistRecoveryFires();
        }

        // LG-16 (operator order 19.10.2026, "A. For upload and download"): the lamp must stop claiming a
        // deferral it no longer has. Until now a stop only cleared the fire, so the row kept reading
        // "defer" (live 19.10.2026 01:34: the fire was cancelled and the download row still said defer,
        // detail "download limit spent (50/50)" from the evening before). The row now carries the
        // cancellation: word "cancel", the moment it happened, and why. A stop is NOT a run, so it has a
        // moment and no beginning/end — MarkCancelled stamps BOTH with now. Finish() would keep the old
        // start (that is its job for real runs), and the display reads Started, so the cancellation would
        // wear the previous run's date — exactly what happened on the test bench on 19.10.2026.
        try
        {
            var row = CancelledRow(upload);
            Jellyfin.Plugin.SubScribe.Plugin.Instance?.WorkerRuns?.MarkCancelled(row.Key, row.Name, row.Detail);
            LogUtil.Detail(_logger, "[Sub Scribe] stop ({Direction}): worker row marked cancelled.", upload ? "upload" : "download");
        }
        catch (Exception ex)
        {
            // A row that cannot be written must never make the stop fail — the fire is already gone.
            LogUtil.Detail(_logger, "[Sub Scribe] stop ({Direction}): marking the worker row failed: {Msg}", upload ? "upload" : "download", ex.Message);
        }
        // The moment is logged in UTC and NOT converted: DeferFire prints its retry the same way, and a
        // local time labelled "UTC" is worse than no label — the first live test on the dev instance
        // reported "02:30 UTC" for a fire that was armed at 00:30Z.
        LogUtil.Normal(_logger,
            "[Sub Scribe] stop ({Direction}): pending fire for {Due:yyyy-MM-dd HH:mm} UTC cancelled — {Reason} (RS-15).",
            upload ? "upload" : "download",
            was!.Value,
            reason);
        return true;
    }

    /// <summary>
    /// LG-16 (operator order 19.10.2026): the detail written to the row of a direction whose pending fire
    /// was cancelled. It names the cause, not a run — a stop is not a run.
    /// </summary>
    public const string CancelledDetail = "fire cancelled — stopped by operator";

    /// <summary>
    /// LG-16: the worker row a cancelled fire belongs to.
    /// <para>
    /// Static and free of side effects so a harness can prove the direction mapping without a database.
    /// </para>
    /// </summary>
    /// <param name="upload">True for the upload direction, false for the download.</param>
    /// <returns>The row key, its display name, and the detail to store.</returns>
    public static (string Key, string Name, string Detail) CancelledRow(bool upload)
        => upload
            ? (Registry.WorkerRunRegistry.UploadWorkerKey, "Upload", CancelledDetail)
            : (Registry.WorkerRunRegistry.DownloadWorkerKey, "Download", CancelledDetail);

    /// <summary>
    /// RS-15: helper that clears both fire pools of one direction. Must be called under <see cref="_fireLock"/>.
    /// </summary>
    private void ClearDirectionFire(bool upload)
    {
        if (upload)
        {
            _recoveryFireUploadUtc = null;
            _recoveryFireUploadWhy = null;
            _recoveryFireUploadSources.Clear(); // SR-24: no scope without a fire
            _hourFireUploadUtc = null;          // SR-24: a stop cancels BOTH pools
            _hourFireUploadWhy = null;
            _hourFireUploadSources.Clear();
        }
        else
        {
            _recoveryFireDownloadUtc = null;
            _recoveryFireDownloadWhy = null;
            _recoveryFireDownloadSources.Clear(); // SR-24: no scope without a fire
            _hourFireDownloadUtc = null;        // SR-24
            _hourFireDownloadWhy = null;
            _hourFireDownloadSources.Clear();
        }
    }

    /// <summary>RS-15: true when a stop marker for this direction exists in the plugin data folder.</summary>
    private static bool DirectionStopMarkerPresent(string dataDir, bool upload)
    {
        if (string.IsNullOrEmpty(dataDir))
        {
            return false;
        }

        var name = upload ? ".stop-upload" : ".stop-download";
        return File.Exists(Path.Combine(dataDir, name));
    }

    /// <summary>
    /// RS-10: schedules a ONE-SHOT recovery fire for one direction at resetUtc + jitter.
    /// Called by a pipeline that stopped on the daily limit with ContinueAfterLimit OFF.
    /// </summary>
    /// <param name="upload">The direction.</param>
    /// <param name="resetUtc">The source's deadline.</param>
    /// <param name="source">SR-24: the source whose quota requests the fire (empty = direction-wide).</param>
    public void ScheduleRecoveryFire(bool upload, DateTime resetUtc, string? source = null)
        => ScheduleRecoveryFire(upload, resetUtc, QuotaJitterLowMinutes, QuotaJitterHighMinutes, source);

    /// <summary>
    /// SR-24 (operator instruction 02.12.2026: "Please choose the jitter for ss generously at 15 to 45 minutes.
    /// The jitter for os and subdl stays at 30..300 minutes"): the same fire with its own
    /// bounds — the fifth source rolls 15..45 minutes, the others stay at 30..300.
    /// </summary>
    /// <param name="upload">The direction.</param>
    /// <param name="resetUtc">The source's deadline.</param>
    /// <param name="lowMinutes">Lower addition in minutes.</param>
    /// <param name="highMinutes">Upper addition in minutes.</param>
    /// <param name="source">SR-24: the requesting source, or empty for a direction-wide fire.</param>
    /// <summary>
    /// SR-24 (operator instruction 04.12.2026): ONE quota fire, routed by the WINDOW of the
    /// report. If the source reports "hour" (the empty hour of the fifth source), it goes into the SEPARATE
    /// hour fire — due time is the hour after next plus 5..35 minutes, flat, without reading the reported
    /// time. Everything else goes into the DAY pool: there the maximum of the reported deadlines is
    /// voted without jitter, and only on the winner comes ONE roll of 30..240 minutes.
    /// </summary>
    /// <param name="upload">The direction.</param>
    /// <param name="resetUtc">The deadline reported by the source (ignored for the hour window).</param>
    /// <param name="window">The window of the report: "hour", "day" or empty.</param>
    /// <param name="source">The requesting source, or empty for a direction-wide fire.</param>
    public void ScheduleQuotaRecoveryFire(bool upload, DateTime resetUtc, string? window, string? source)
    {
        if (string.Equals(window, "hour", StringComparison.OrdinalIgnoreCase))
        {
            ScheduleHourRecoveryFire(upload, Sources.Subsource.SubsourceBackoff.HourRecoveryAnchor(TimeProvider.System), source);
            return;
        }

        ScheduleRecoveryFire(upload, resetUtc, source);
    }

    /// <summary>
    /// SR-24: the SEPARATE fire of the empty hour. The anchor is the HOUR AFTER NEXT — with
    /// "exhausted at 13:22" that is 15:00 — and on top of that come 5 to 35 minutes ("15:05 to 15:35").
    /// The roll hangs on the anchor, so that the same hour does not roll anew on every read; several
    /// requests of the same hour collect their sources, and the latest window wins.
    /// </summary>
    /// <param name="upload">The direction.</param>
    /// <param name="anchorUtc">The anchor (hour after next, UTC).</param>
    /// <param name="source">The requesting source, or empty.</param>
    public void ScheduleHourRecoveryFire(bool upload, DateTime anchorUtc, string? source = null)
    {
        if (HourFireCap(upload) <= 0)
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] Recovery fire ({Direction}, hour) not armed: the cap is 0 (RS-11).",
                upload ? "upload" : "download");
            return;
        }

        if (ArrivalArmsNoFire(upload))
        {
            return; // SR-24
        }

        DateTime feuer;
        System.Collections.Generic.HashSet<string> quellen;
        string? quelle;
        DateTime basis;
        lock (_fireLock)
        {
            var basisVorher = upload ? _hourBaseUploadUtc : _hourBaseDownloadUtc;
            basis = basisVorher.HasValue && basisVorher.Value > anchorUtc ? basisVorher.Value : anchorUtc;
            feuer = basis.AddMinutes(StableOffset(upload, "hour", basis, HourJitterLowMinutes, HourJitterHighMinutes));

            quelle = string.IsNullOrWhiteSpace(source) ? null : source.Trim();
            quellen = upload ? _hourFireUploadSources : _hourFireDownloadSources;
            if (quelle != null)
            {
                quellen.Add(quelle);
            }

            if (upload)
            {
                _hourBaseUploadUtc = basis;
                _hourFireUploadUtc = feuer;
                _hourFireUploadWhy = "hourquota";
            }
            else
            {
                _hourBaseDownloadUtc = basis;
                _hourFireDownloadUtc = feuer;
                _hourFireDownloadWhy = "hourquota";
            }

            PersistRecoveryFires();
        }

        LogUtil.Normal(
            _logger,
            "[Sub Scribe] Recovery fire ({Direction}, hour): the hourly window is spent — anchor {Anchor:yyyy-MM-dd HH:mm} local + {Low}..{High} min → fire {Fire:yyyy-MM-dd HH:mm} local, {Sources} (SR-24).",
            upload ? "upload" : "download",
            TimeZoneInfo.ConvertTimeFromUtc(basis, TimeZoneInfo.Local),
            HourJitterLowMinutes,
            HourJitterHighMinutes,
            TimeZoneInfo.ConvertTimeFromUtc(feuer, TimeZoneInfo.Local),
            quellen.Count > 0 ? string.Join(", ", quellen) : "every source");
    }

    /// <summary>
    /// SR-24: the addition hangs on the CHOSEN moment, not on the event. That way the same
    /// vote does not roll anew on every request, and "first max, then jitter" stays honoured;
    /// if a later deadline is added, the roll for the new winner is drawn exactly once more.
    /// </summary>
    private static int StableOffset(bool upload, string slot, DateTime basisUtc, int low, int high)
    {
        if (high <= low)
        {
            return low;
        }

        var saat = slot + "|" + (upload ? "u" : "d") + "|" + basisUtc.ToString("O", CultureInfo.InvariantCulture);
        uint h = 2166136261;
        foreach (var c in saat)
        {
            h = (h ^ c) * 16777619;
        }

        return low + (int)(h % (uint)(high - low + 1));
    }

    public void ScheduleRecoveryFire(bool upload, DateTime resetUtc, int lowMinutes, int highMinutes, string? source = null)
    {
        if (DayFireCap(upload) <= 0)
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] Recovery fire ({Direction}, day) not armed: the cap is 0 (RS-11).",
                upload ? "upload" : "download");
            return;
        }

        if (ArrivalArmsNoFire(upload))
        {
            return; // SR-24
        }

        // RS-14 (user decision 09.09.2026, "in such a case maybe trigger the retry
        // triggern"): overload variant — a transient service_busy stop (NOT a quota
        // problem) gets a SHORT recovery window so the retry happens soon, not
        // tomorrow night. Same dedup (one pending fire per direction, first-wins);
        // a pending quota fire is NOT overwritten by an overload fire and vice versa.
        ScheduleRecoveryFireInternal(
            upload, resetUtc, overload: false, alreadyJittered: false, why: "quota", lowMinutes, highMinutes, source);
    }

    /// <summary>
    /// UP-27 (operator decision 02.11.2026, "with every new upload run cancel an existing
    /// postprocessing due time and schedule it for run end + 30 minutes"): arms the upload
    /// postprocessing <see cref="PluginConfiguration.UploadPostprocessDelayMinutes"/> minutes after the
    /// run that just ended. **The last order wins** — an already armed moment is cancelled and replaced,
    /// never added to, so a cycle that ends at 12:30 pushes the fire to 13:00 and the one armed for
    /// 12:45 is gone. <see cref="DateTime.MinValue"/> stays the "nothing armed" marker.
    /// </summary>
    /// <param name="reason">Where the order came from (run end, rate-limit, lock-busy) — for the log.</param>
    public void ArmUploadPostprocessing(string reason)
    {
        var delay = Plugin.Instance?.Configuration.UploadPostprocessDelayMinutes ?? 30;
        if (delay > 1440)
        {
            delay = 1440;
        }

        // UP-27 (operator order 02.11.2026, "0 inaktiv"): a zero delay disables the postprocessing —
        // no order is armed at all, and an order that is still open is cancelled.
        if (delay <= 0)
        {
            CancelUploadPostprocessing($"delay is 0 — the postprocessing is inactive ({reason})");
            return;
        }

        ArmUploadPostprocessingAt(DateTime.UtcNow.AddMinutes(delay), reason);
    }

    /// <summary>
    /// UP-27: arms the upload postprocessing for an explicit moment. Same "last order wins" rule as
    /// <see cref="ArmUploadPostprocessing"/> — the previous moment is replaced, not compared.
    /// </summary>
    /// <param name="fireAtUtc">The moment (UTC) the postprocessing is due.</param>
    /// <param name="reason">Where the order came from — for the log.</param>
    /// <param name="why">UP-29: the reason TOKEN for the status line, or null for a normal arming.</param>
    public void ArmUploadPostprocessingAt(DateTime fireAtUtc, string reason, string? why = null)
    {
        var previous = _postprocessArmUtc;
        _postprocessArmUtc = fireAtUtc;
        // A normal arming (an upload run just finished) has nothing to explain — the token is cleared,
        // so an old lock-busy note cannot stick to a fresh order (UP-29).
        _postprocessFireWhy = why;
        _stateDirty = true;
        ResetReschedule("postprocess");
        LogUtil.Normal(
            _logger,
            previous == DateTime.MinValue
                ? "[Sub Scribe] Upload postprocessing armed for {FireAt:yyyy-MM-dd HH:mm} UTC — {Reason} (UP-27)."
                : "[Sub Scribe] Upload postprocessing re-armed for {FireAt:yyyy-MM-dd HH:mm} UTC — {Reason}; the order for {Previous:yyyy-MM-dd HH:mm} UTC is cancelled, the last one wins (UP-27).",
            fireAtUtc, reason, previous);
    }

    /// <summary>
    /// UP-27 (operator order 02.11.2026): cancels an open postprocessing order. The order is cancelled
    /// when an upload run STARTS — while the run works, its own end will set the new moment, and a
    /// leftover order from an earlier run must not fire against a half-written state.
    /// </summary>
    /// <param name="reason">Why the order is dropped — for the log.</param>
    public void CancelUploadPostprocessing(string reason)
    {
        if (_postprocessArmUtc == DateTime.MinValue)
        {
            return;
        }

        var cancelled = _postprocessArmUtc;
        _postprocessArmUtc = DateTime.MinValue;
        _postprocessFireWhy = null;
        _stateDirty = true;
        LogUtil.Normal(
            _logger,
            "[Sub Scribe] Upload postprocessing cancelled — the order for {Cancelled:yyyy-MM-dd HH:mm} UTC is dropped: {Reason} (UP-27).",
            cancelled, reason);
    }

    /// <summary>
    /// UP-27: the moment the upload postprocessing is due, or null when none is armed. The status page
    /// prints it on its own line under the workers, and the line disappears as soon as it fires.
    /// </summary>
    /// <returns>The armed moment (UTC), or null.</returns>
    public DateTime? GetUploadPostprocessDue()
        => _postprocessArmUtc == DateTime.MinValue ? null : _postprocessArmUtc;

    /// <summary>
    /// UP-27, kept for its callers: a rate-limit or lock-busy re-fire that must respect the spacing.
    /// </summary>
    /// <param name="fireAtUtc">The moment (UTC) the next attempt is due.</param>
    public void SchedulePostprocessFire(DateTime fireAtUtc)
    {
        if (!TryCountReschedule("postprocess", "lock-busy/rate-limit"))
        {
            return;
        }

        ArmUploadPostprocessingAt(fireAtUtc, "lock-busy/rate-limit re-fire", why: "lockbusy");
    }

    public void ScheduleRefreshFire(DateTime fireAtUtc)
    {
        // ST-01: the slot is "refresh" — the same one the anchor block counts and the fire resets.
        // "dbrefresh" was a second, never-reset budget: after 16 task-side deferrals in one UTC day
        // ScheduleRefreshFire refused silently and armed no deadline at all.
        if (!TryCountReschedule("refresh", "lock-busy"))
        {
            return;
        }

        if (_pruneDeferredUntil == DateTime.MinValue || fireAtUtc < _pruneDeferredUntil)
        {
            _pruneDeferredUntil = fireAtUtc;
            _refreshFireWhy = "lockbusy";
            _stateDirty = true;
            LogUtil.Normal(_logger, "[Sub Scribe] Database refresh re-fire scheduled at {FireAt:yyyy-MM-dd HH:mm} UTC.", fireAtUtc);
        }
    }

    public void ScheduleOshashFire(DateTime fireAtUtc)
    {
        if (!TryCountReschedule("oshash", "lock-busy"))
        {
            return;
        }

        if (_oshashDeferredUntil == DateTime.MinValue || fireAtUtc < _oshashDeferredUntil)
        {
            _oshashDeferredUntil = fireAtUtc;
            _oshashFireWhy = "lockbusy";
            _stateDirty = true;
            LogUtil.Normal(_logger, "[Sub Scribe] OSHash refresh re-fire scheduled at {FireAt:yyyy-MM-dd HH:mm} UTC.", fireAtUtc);
        }
    }

    /// <summary>
    /// Fires at the exact given time — the caller already applied its own
    /// offset (lock retry and rate-limit deferral: now + JobSpacingMinutes).
    /// No second jitter on top. Do NOT use this overload for daily-limit quota anchors:
    /// those need the coordinator's 30..300 min dice — use ScheduleRecoveryFire instead
    /// (RS-10, 23.09.2026: alreadyJittered:true silently disabled the anti-herd jitter).
    /// </summary>
    /// <returns>True when the fire was (re)scheduled; false when the slot's
    /// reschedule limit (16) is exhausted (user decision 25.09.2026).</returns>
    /// <param name="source">SR-24/SR-24: the source whose quota requests the fire.</param>
    public bool ScheduleRecoveryFireAt(bool upload, DateTime fireAtUtc, string? source = null)
    {
        // RS-11: a cap of 0 means no fires of this direction; do not arm a respaced fire when
        // every pot is turned off.
        if (!RecoveryFiresEnabled(upload))
        {
            return true;
        }

        // The respacing path (lock-busy / rate limit): every REQUEST is
        // counted, before the duplicate check, so repeated triggers for the same slot
        // cannot push the work forward forever (user decision 25.09.2026:
        // "stop rescheduling at the limit"). The duplicate check below still keeps the
        // fire from stacking.
        if (ArrivalArmsNoFire(upload))
        {
            return true; // SR-24: the queued fire stands, the arrival run does not touch it
        }

        if (!TryCountReschedule(upload ? "upload" : "download", "lock-busy/rate-limit respacing"))
        {
            return false;
        }

        ScheduleRecoveryFireInternal(
            upload, fireAtUtc, overload: false, alreadyJittered: true, why: "respaced", source: source);
        return true;
    }

    /// <summary>
    /// UP-29: arms the retry a library-scan deferral needs — exactly <c>now + JobSpacingMinutes</c>,
    /// no jitter, on the direction that was deferred.
    /// <para>
    /// Replaces the in-process timer the scan deferral used until now. That timer re-ran the
    /// ARRIVAL cycle (<c>TimerFiredAsync</c>), so with no arrivals it did nothing at all (measured
    /// 15.11.2026: deferred 03:38:10, timer fired 03:53:10, cycle start "event", "no arrivals
    /// collected — no run", download task still on its 03:38 run), it was invisible to the status
    /// line (which reads pending fires), and it died with the process.
    /// </para>
    /// <para>
    /// The SOONER attempt wins: a pending quota fire may sit hours in the future while the scan it
    /// waited for is already gone, so an earlier scan retry replaces it. A fire that is already
    /// earlier than the new one is kept — nothing is pushed back.
    /// </para>
    /// </summary>
    /// <param name="upload">Direction: upload vs download.</param>
    /// <param name="fireAtUtc">The moment (UTC) the deferred direction may try again.</param>
    /// <param name="minutes">The spacing that produced the moment — carried into the reason text.</param>
    /// <returns>True when this call armed the fire; false when an earlier one was already pending.</returns>
    public bool ScheduleScanDeferFire(bool upload, DateTime fireAtUtc, int minutes)
    {
        bool moved;
        bool armed;
        DateTime? previous;
        lock (_fireLock)
        {
            var existing = upload ? _recoveryFireUploadUtc : _recoveryFireDownloadUtc;
            if (existing.HasValue && existing.Value <= fireAtUtc)
            {
                LogUtil.Detail(
                    _logger,
                    "[Sub Scribe] Scan defer ({Direction}): fire at {Existing:yyyy-MM-dd HH:mm} UTC is already sooner — keeping it (UP-29).",
                    upload ? "upload" : "download",
                    existing.Value);
                return false;
            }

            previous = existing;
            if (upload)
            {
                _recoveryFireUploadUtc = fireAtUtc;
                _recoveryFireUploadWhy = "scan" + minutes.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                _recoveryFireDownloadUtc = fireAtUtc;
                _recoveryFireDownloadWhy = "scan" + minutes.ToString(CultureInfo.InvariantCulture);
            }

            PersistRecoveryFires();
            moved = previous.HasValue;
            armed = true;
        }

        if (moved)
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] Scan defer ({Direction}): fire moved from {Previous:yyyy-MM-dd HH:mm} UTC to {FireAt:yyyy-MM-dd HH:mm} UTC — the sooner attempt wins (UP-29).",
                upload ? "upload" : "download",
                previous!.Value,
                fireAtUtc);
        }
        else
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] Scan defer ({Direction}): fire armed for {FireAt:yyyy-MM-dd HH:mm} UTC — retry in {Min} min (UP-29).",
                upload ? "upload" : "download",
                fireAtUtc,
                minutes);
        }

        return armed;
    }

    /// <summary>
    /// UP-29: the token that says why a direction's fire waits, or null when none is pending.
    /// Tokens are <c>quota</c>, <c>respaced</c>, <c>overload</c> and <c>scan&lt;minutes&gt;</c>.
    /// </summary>
    /// <param name="upload">Direction: upload vs download.</param>
    /// <returns>The stored token, or null.</returns>
    public string? GetPendingFireWhy(bool upload)
    {
        // SR-24: a direction can carry TWO fires. The reason belongs to the respective pending
        // pool — if only the hour fire is pending, the status line must be allowed to name its reason,
        // otherwise there would be a due time without a cause.
        lock (_fireLock)
        {
            var tag = upload ? _recoveryFireUploadUtc : _recoveryFireDownloadUtc;
            if (tag.HasValue && DateTime.UtcNow < tag.Value)
            {
                return upload ? _recoveryFireUploadWhy : _recoveryFireDownloadWhy;
            }

            var stunde = upload ? _hourFireUploadUtc : _hourFireDownloadUtc;
            if (stunde.HasValue && DateTime.UtcNow < stunde.Value)
            {
                return upload ? _hourFireUploadWhy : _hourFireDownloadWhy;
            }

            return null; // an elapsed deadline is not a pending fire (ST-01)
        }
    }

    /// <summary>
    /// RS-11-Nachtrag 5 (operator finding 29.12.2026): the reason token for ONE pot of a direction,
    /// so the status table can label a respaced day/hour fire as <c>lock spacing</c>.
    /// </summary>
    /// <param name="upload">Direction: upload vs download.</param>
    /// <param name="isHour">True for the hour pool, false for the day pool.</param>
    /// <returns>The stored token, or null.</returns>
    public string? GetPendingFireWhy(bool upload, bool isHour)
    {
        lock (_fireLock)
        {
            if (isHour)
            {
                var stunde = upload ? _hourFireUploadUtc : _hourFireDownloadUtc;
                if (stunde.HasValue && DateTime.UtcNow < stunde.Value)
                {
                    return upload ? _hourFireUploadWhy : _hourFireDownloadWhy;
                }
            }
            else
            {
                var tag = upload ? _recoveryFireUploadUtc : _recoveryFireDownloadUtc;
                if (tag.HasValue && DateTime.UtcNow < tag.Value)
                {
                    return upload ? _recoveryFireUploadWhy : _recoveryFireDownloadWhy;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// UP-29: the sentence the status line prints next to a pending attempt. The reason belongs to
    /// the MOMENT, not to the last run — pairing a fresh deferral with the previous run's cause was
    /// the defect this requirement fixes.
    /// </summary>
    /// <param name="upload">Direction: upload vs download.</param>
    /// <returns>The reason text, or null when no fire is pending.</returns>
    public string? PendingFireReason(bool upload)
    {
        lock (_fireLock)
        {
            var why = GetPendingFireWhy(upload);
            if (string.IsNullOrEmpty(why))
            {
                // A fire from an older state file carries no token — say that it is a retry, not why.
                var irgendwas = upload
                    ? (_recoveryFireUploadUtc.HasValue || _hourFireUploadUtc.HasValue)
                    : (_recoveryFireDownloadUtc.HasValue || _hourFireDownloadUtc.HasValue);
                return irgendwas ? "retry scheduled (reason not recorded)" : null;
            }

            return ReasonText(upload ? "upload" : "download", why);
        }
    }

    /// <summary>
    /// UP-29: the reason of the pending attempt for one of the maintenance slots, or null when nothing
    /// is pending for it. Same clock rule as <see cref="PendingFireReason"/>: an elapsed deadline is not
    /// a pending attempt (ST-01), so its reason is not offered either.
    /// </summary>
    /// <param name="slot">"refresh" (database), "oshash", or "postprocess".</param>
    /// <returns>The sentence, or null.</returns>
    public string? PendingMaintenanceReason(string slot)
    {
        var nowUtc = DateTime.UtcNow;
        switch (slot)
        {
            case "refresh":
                return _pruneDeferredUntil != DateTime.MinValue && nowUtc < _pruneDeferredUntil
                    ? ReasonText("database", _refreshFireWhy)
                    : null;
            case "oshash":
                return _oshashDeferredUntil != DateTime.MinValue && nowUtc < _oshashDeferredUntil
                    ? ReasonText("oshash", _oshashFireWhy)
                    : null;
            case "postprocess":
                return _postprocessArmUtc != DateTime.MinValue && nowUtc < _postprocessArmUtc
                    ? ReasonText("upload", _postprocessFireWhy)
                    : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// RS-11-Nachtrag 5: the raw reason token for a maintenance slot, or null when nothing is pending.
    /// The token is what decides whether the row is a lock-busy respacing ("lockbusy") or a normal
    /// scheduled moment (anything else / null).
    /// </summary>
    /// <param name="slot">"refresh" (database), "oshash", or "postprocess".</param>
    /// <returns>The stored token, or null.</returns>
    public string? GetMaintenanceFireWhy(string slot)
    {
        var nowUtc = DateTime.UtcNow;
        switch (slot)
        {
            case "refresh":
                return _pruneDeferredUntil != DateTime.MinValue && nowUtc < _pruneDeferredUntil
                    ? _refreshFireWhy
                    : null;
            case "oshash":
                return _oshashDeferredUntil != DateTime.MinValue && nowUtc < _oshashDeferredUntil
                    ? _oshashFireWhy
                    : null;
            case "postprocess":
                return _postprocessArmUtc != DateTime.MinValue && nowUtc < _postprocessArmUtc
                    ? _postprocessFireWhy
                    : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// UP-29: renders a stored reason token. Pure and clock-free on purpose: the moment a fire is
    /// CONSUMED has already passed when the tick reads it, and <see cref="PendingFireReason"/> answers
    /// "nothing pending" for an elapsed deadline (ST-01). Measured on the bench 15.11.2026: the scan
    /// deferral armed at 04:02:31 and fired at 04:07:35, and the log said "retry scheduled (reason not
    /// recorded)" because the reason was fetched through the status accessor.
    /// </summary>
    /// <param name="direction">"download" or "upload" — used in the quota wording.</param>
    /// <param name="why">The stored token, or null.</param>
    /// <returns>The sentence, or null when there is no token.</returns>
    private static string? ReasonText(string direction, string? why)
    {
        if (string.IsNullOrEmpty(why))
        {
            return null;
        }

        // UP-32 (operator finding 06.12.2026, verbatim: "The defer fire is still reported twice in the
        // worker status line"): the reason names only the CAUSE. When the next attempt
        // rises, the line says so itself at its end ("— next attempt …"); a "— rescheduled" or
        // "retry in N min" in the reason was the second announcement of the same due time.
        if (why.StartsWith("scan", StringComparison.Ordinal))
        {
            return "library scan running";
        }

        return why switch
        {
            "quota" => direction + " quota/rate limit",
            // SR-24: the SEPARATE fire of the empty hour — it is not a daily limit and should not
            // be called one either, otherwise the reader looks for the fault in the wrong pool.
            "hourquota" => "subsource hourly window spent",
            "respaced" => "rate limit or lock busy",
            // The maintenance slots (database refresh, OSHash refresh, upload postprocessing) defer for
            // exactly one cause — a run lock that was busy (UP-29).
            "lockbusy" => "run lock busy",
            "overload" => "SubDL was overloaded (service_busy)",
            _ => "retry scheduled (" + why + ")"
        };
    }

    /// <summary>
    /// RS-08-2: the pending one-shot fire time for this direction (UTC), or null
    /// when no recovery fire is scheduled — used for logging the restart date.
    /// </summary>
    public DateTime? GetPendingFireUtc(bool upload)
    {
        // SR-24: a direction can now carry TWO fires (day and hour). To the outside the
        // earlier due time counts — that is the next run the operator must see.
        lock (_fireLock)
        {
            var tag = upload ? _recoveryFireUploadUtc : _recoveryFireDownloadUtc;
            var stunde = upload ? _hourFireUploadUtc : _hourFireDownloadUtc;
            if (tag.HasValue && stunde.HasValue)
            {
                return tag.Value <= stunde.Value ? tag : stunde;
            }

            return tag ?? stunde;
        }
    }

    /// <summary>SR-24: the due time of a direction's SEPARATE hour fire, or null.</summary>
    /// <param name="upload">The direction.</param>
    /// <returns>The moment (UTC), or null.</returns>
    public DateTime? GetPendingHourFireUtc(bool upload)
    {
        lock (_fireLock)
        {
            return upload ? _hourFireUploadUtc : _hourFireDownloadUtc;
        }
    }

    /// <summary>
    /// Every pending one-shot fire, keyed by the WORKER it belongs to (LG-18, user decision
    /// 03.10.2026: "defer whenever a fire was scheduled, whichever worker").
    /// <para>
    /// The GUI needs this to paint a worker's lamp yellow and to name the moment. Only DEFERRED
    /// re-fires appear here — the regular anchors are computed from the interval and carry no
    /// stored fire, so a worker that is simply waiting for its next window is not "deferred".
    /// </para>
    /// <para>
    /// The seeder has no fire of its own: it runs inside a cycle, driven by whichever direction
    /// triggered it. The five keys below are exactly the workers that can hold one.
    /// </para>
    /// <para>
    /// RS-11: a direction whose recovery caps are both 0 reports no fire at all — the same answer the
    /// tick gives when it drops a pending one. Otherwise the Workers line would keep naming a due
    /// time for a fire that will never be served.
    /// </para>
    /// </summary>
    /// <returns>Worker key → the moment (UTC) that worker's fire is due. Empty when nothing is pending.</returns>
    public System.Collections.Generic.Dictionary<string, DateTime> GetPendingFires()
    {
        var result = new System.Collections.Generic.Dictionary<string, DateTime>(StringComparer.Ordinal);

        // RS-15: the recovery-fire fields are protected by _fireLock so the HTTP thread reads a
        // consistent snapshot. The maintenance slots are independent and only read here.
        var post = _postprocessArmUtc;
        var prune = _pruneDeferredUntil;
        var oshash = _oshashDeferredUntil;
        var nowUtc = DateTime.UtcNow;

        lock (_fireLock)
        {
            // SR-24: per direction the EARLIER of the two pools counts — the line promises the next
            // run, not the largest due time.
            var downTag = _recoveryFireDownloadUtc;
            var upTag = _recoveryFireUploadUtc;
            var downStunde = _hourFireDownloadUtc;
            var upStunde = _hourFireUploadUtc;
            var down = downTag.HasValue && downStunde.HasValue
                ? (downTag.Value <= downStunde.Value ? downTag : downStunde)
                : (downTag ?? downStunde);
            var up = upTag.HasValue && upStunde.HasValue
                ? (upTag.Value <= upStunde.Value ? upTag : upStunde)
                : (upTag ?? upStunde);

            // ST-01: a deadline that has already passed is NOT a pending fire.
            if (RecoveryFiresEnabled(upload: false) && down.HasValue && nowUtc < down.Value)
            {
                result[Registry.WorkerRunRegistry.DownloadWorkerKey] = down.Value;
            }

            if (RecoveryFiresEnabled(upload: true) && up.HasValue && nowUtc < up.Value)
            {
                result[Registry.WorkerRunRegistry.UploadWorkerKey] = up.Value;
            }
        }

        if (post != DateTime.MinValue && nowUtc < post)
        {
            result["SubDLPostprocessTask"] = post;
        }

        if (prune != DateTime.MinValue && nowUtc < prune)
        {
            result["SubdlSyncDatabaseRefreshTask"] = prune;
        }

        if (oshash != DateTime.MinValue && nowUtc < oshash)
        {
            result["SubdlSyncOshashRefreshTask"] = oshash;
        }

        return result;
    }

    /// <summary>RS-11: the documented default of the fire cap.</summary>
    public const int DefaultFireCap = 6;

    /// <summary>RS-11: may a due fire of this pot still run? False once the counter stands at the cap.</summary>
    /// <param name="used">Fires of this pot that already ran since the last regular run.</param>
    /// <param name="cap">The configured cap (0..30).</param>
    /// <returns>True while the counter is below the cap.</returns>
    public static bool FireWithinCap(int used, int cap) => used < cap;

    /// <summary>RS-11: the upper end of the 0..30 range.</summary>
    public const int MaxFireCap = 30;

    /// <summary>
    /// RS-11: how many fires of this direction have RUN since the last regular run of the
    /// direction (on arrival, manual, refetch) — day pot and hour pot separately. An armed,
    /// deferred or dropped fire does not count.
    /// </summary>
    /// <param name="upload">True for the upload, false for the fetch.</param>
    /// <returns>The two counters.</returns>
    public (int Day, int Hour) FireCounts(bool upload)
    {
        lock (_fireLock)
        {
            return upload ? (_dayFiresUpload, _hourFiresUpload) : (_dayFiresDownload, _hourFiresDownload);
        }
    }

    /// <summary>
    /// RS-11: resets the fire counters. Called from the dispatcher after a regular run of the
    /// direction. Null resets both directions.
    /// </summary>
    /// <param name="upload">The direction, or null for both.</param>
    public void ResetFireCounts(bool? upload = null)
    {
        lock (_fireLock)
        {
            if (upload != true)
            {
                _dayFiresDownload = 0;
                _hourFiresDownload = 0;
            }

            if (upload != false)
            {
                _dayFiresUpload = 0;
                _hourFiresUpload = 0;
            }

            PersistRecoveryFires();
        }
    }

    /// <summary>RS-11: the configured cap of the day pot — 0..30, default 6.</summary>
    /// <param name="upload">The direction.</param>
    /// <returns>The cap.</returns>
    public static int DayFireCap(bool upload)
    {
        var c = Plugin.Instance?.Configuration;
        return c == null
            ? DefaultFireCap
            : Math.Clamp(upload ? c.UploadMaxDailyFires : c.DownloadMaxDailyFires, 0, MaxFireCap);
    }

    /// <summary>RS-11: the configured cap of the hour pot — 0..30, default 6.</summary>
    /// <param name="upload">The direction.</param>
    /// <returns>The cap.</returns>
    public static int HourFireCap(bool upload)
    {
        var c = Plugin.Instance?.Configuration;
        return c == null
            ? DefaultFireCap
            : Math.Clamp(upload ? c.UploadMaxHourlyFires : c.DownloadMaxHourlyFires, 0, MaxFireCap);
    }

    /// <summary>
    /// RS-11-Nachtrag 2: the next scheduled refetch anchor from the coordinator's rhythm.
    /// <para>
    /// Pure read: no marker, no state change, no log line. OnArrival and Manual mean no automatic
    /// refetch, so the method returns null. For every other interval the first future slot within
    /// the next 35 days is returned in UTC.
    /// </para>
    /// </summary>
    /// <returns>The next refetch fire in UTC, or null when none is scheduled.</returns>
    public DateTime? GetNextRefetchFire()
    {
        var config = Plugin.Instance?.Configuration;
        if (config == null)
        {
            return null;
        }

        var effective = config.RefetchInterval;
        if (effective is UpdateInterval.OnArrival || effective == UpdateInterval.Manual)
        {
            return null;
        }

        var nowLocal = DateTime.Now;
        for (int offset = 0; offset <= 35; offset++)
        {
            var day = nowLocal.AddDays(offset);
            foreach (var slot in EffectiveFiresToday(effective, config, day))
            {
                if (slot.Effective > nowLocal)
                {
                    return slot.Effective.ToUniversalTime();
                }
            }
        }

        return null;
    }

    /// <summary>
    /// RS-11-Nachtrag 3: the next scheduled database refresh from the coordinator's rhythm.
    /// <para>
    /// Pure read: no marker, no state change, no log line. Manual/Never means no scheduled refresh.
    /// A pending deferral wins over the anchor. For Weekly/Monthly/Yearly the first future weekly
    /// slot that also satisfies the cadence (every 1st/4th/52nd ISO week) is returned in UTC.
    /// </para>
    /// </summary>
    /// <returns>The next database refresh fire in UTC, or null when none is scheduled.</returns>
    public DateTime? GetNextDatabaseRefreshFire()
    {
        var config = Plugin.Instance?.Configuration;
        if (config == null)
        {
            return null;
        }

        int mod = config.PruneMode switch
        {
            Configuration.PruneMode.Weekly => 1,
            Configuration.PruneMode.Monthly => 4,
            Configuration.PruneMode.Yearly => 52,
            _ => 0
        };
        if (mod == 0)
        {
            return null;
        }

        var nowUtc = DateTime.UtcNow;
        if (_pruneDeferredUntil != DateTime.MinValue && _pruneDeferredUntil > nowUtc)
        {
            return _pruneDeferredUntil;
        }

        var nowLocal = DateTime.Now;
        var spec = config.RandomPruneTime;
        if (string.IsNullOrWhiteSpace(spec))
        {
            return null;
        }

        var anchorDay = AlignToWeeklySpecDay(spec, nowLocal);
        if (!anchorDay.HasValue)
        {
            return null;
        }

        for (int w = 0; w <= 60; w++)
        {
            var slot = ParseWeeklySpec(spec, anchorDay.Value.AddDays(7 * w));
            if (slot.HasValue && IsoWeek(slot.Value) % mod == 0 && slot.Value > nowLocal)
            {
                return slot.Value.ToUniversalTime();
            }
        }

        return null;
    }

    /// <summary>
    /// RS-11-Nachtrag 3: the next scheduled OSHash refresh from the coordinator's weekly anchor.
    /// <para>
    /// Pure read: no marker, no state change, no log line. A pending deferral wins over the anchor.
    /// The first future weekly slot is returned in UTC.
    /// </para>
    /// </summary>
    /// <returns>The next OSHash refresh fire in UTC, or null when none is scheduled.</returns>
    public DateTime? GetNextOshashRefreshFire()
    {
        var config = Plugin.Instance?.Configuration;
        if (config == null)
        {
            return null;
        }

        var nowUtc = DateTime.UtcNow;
        if (_oshashDeferredUntil != DateTime.MinValue && _oshashDeferredUntil > nowUtc)
        {
            return _oshashDeferredUntil;
        }

        var nowLocal = DateTime.Now;
        var spec = config.RandomOshashTime;
        if (string.IsNullOrWhiteSpace(spec))
        {
            return null;
        }

        var anchorDay = AlignToWeeklySpecDay(spec, nowLocal);
        if (!anchorDay.HasValue)
        {
            return null;
        }

        for (int w = 0; w <= 8; w++)
        {
            var slot = ParseWeeklySpec(spec, anchorDay.Value.AddDays(7 * w));
            if (slot.HasValue && slot.Value > nowLocal)
            {
                return slot.Value.ToUniversalTime();
            }
        }

        return null;
    }

    /// <summary>
    /// RS-11-Nachtrag 3: starting from <paramref name="now"/>, move to the next date whose
    /// weekday matches the day number in a "D HH:mm" weekly spec (1=Monday..7=Sunday).
    /// </summary>
    /// <param name="spec">The weekly spec.</param>
    /// <param name="now">The starting local time.</param>
    /// <returns>The nearest matching date, or null when the spec is malformed.</returns>
    private static DateTime? AlignToWeeklySpecDay(string? spec, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return null;
        }

        var parts = spec.Split(' ');
        if (parts.Length != 2 || !int.TryParse(parts[0], out int targetD) || targetD < 1 || targetD > 7)
        {
            return null;
        }

        if (IsWeeklyDaySpec(spec, now))
        {
            return now;
        }

        int todayD = now.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)now.DayOfWeek;
        int diff = (targetD - todayD + 7) % 7;
        return now.AddDays(diff == 0 ? 7 : diff);
    }

    /// <summary>
    /// UP-32 (operator finding 06.12.2026, verbatim: "actually hourly and daily recovery
    /// fire should be pending now, but only hourly is reported"): the two pools of a direction separately, so that the
    /// status line can name both. <see cref="GetPendingFires"/> stays at ONE due time per direction
    /// (SR-24: the earlier one) — that is the next run; here it is about the second one, which would otherwise
    /// stay invisible. Elapsed due times do not count (ST-01).
    /// </summary>
    /// <param name="upload">True for the upload, false for the fetch.</param>
    /// <param name="tag">The day pool, if it lies in the future.</param>
    /// <param name="stunde">The hour pool, if it lies in the future.</param>
    /// <returns>True when at least one of the two is pending.</returns>
    public bool TryDirectionFires(bool upload, out DateTime tag, out DateTime stunde)
    {
        var jetzt = DateTime.UtcNow;
        tag = default;
        stunde = default;

        lock (_fireLock)
        {
            var tagRoh = upload ? _recoveryFireUploadUtc : _recoveryFireDownloadUtc;
            var stundeRoh = upload ? _hourFireUploadUtc : _hourFireDownloadUtc;

            bool hatTag = tagRoh.HasValue && jetzt < tagRoh.Value;
            bool hatStunde = stundeRoh.HasValue && jetzt < stundeRoh.Value;
            if (hatTag)
            {
                tag = tagRoh!.Value;
            }

            if (hatStunde)
            {
                stunde = stundeRoh!.Value;
            }

            return hatTag || hatStunde;
        }
    }

    /// <summary>
    /// SR-24: the scope of the fire that just fired — a one-time take-up.
    /// <para>
    /// The tick deletes the due time before it queues the task, so the run can no longer
    /// ask for it. That is why the tick deposits the sources here; the scheduled task collects them and passes
    /// them to the run. A second fetch yields null — a manual run or an arrival that runs afterwards
    /// is never drawn into a foreign fire's restriction.
    /// </para>
    /// </summary>
    /// <param name="upload">The direction.</param>
    /// <returns>The sources, or null for "no restriction".</returns>
    public string[]? TakeFiredScope(bool upload)
    {
        var scope = upload ? _firedScopeUpload : _firedScopeDownload;
        if (upload)
        {
            _firedScopeUpload = null;
        }
        else
        {
            _firedScopeDownload = null;
        }

        return scope;
    }

    /// <summary>
    /// SR-24: which sources requested the pending fire — for the status line.
    /// </summary>
    /// <param name="upload">The direction.</param>
    /// <returns>The sources; empty when the fire is direction-wide or none is pending.</returns>
    public System.Collections.Generic.IReadOnlyList<string> GetPendingFireSources(bool upload)
    {
        lock (_fireLock)
        {
            return (upload ? _recoveryFireUploadSources : _recoveryFireDownloadSources).OrderBy(x => x, StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>
    /// LG-18 (operator instruction 19.11.2026: "Only the cycle deferral"): the deferred
    /// refetch fire moment as its own report.
    /// <para>
    /// WHY NOT IN <see cref="GetPendingFires"/>: the refetch is the cycle, not a worker, and
    /// the list below the workers list attaches every report to a row. On 19.11.2026 the
    /// day anchor "daily 05:43" was pushed seven times ("a run holds the lock"), while the display showed
    /// nothing — the reason stood only in the log. Hence own fields, exactly as with postprocessing
    /// (UP-27), and NOT as a yellow worker row: the cycle has no row of its own to hang
    /// on, and a permanent yellow on a foreign worker would be a lie.
    /// </para>
    /// <para>
    /// An elapsed moment is no report (ST-01): the tick lets it through, the display
    /// must no longer show it.
    /// </para>
    /// </summary>
    /// <returns>Due time, reason and attempt count; all null/0 when nothing is deferred.</returns>
    public (DateTime? DueUtc, string? Why, int Attempt) GetCycleDeferral()
    {
        var when = _refetchDeferredUntil;
        if (when == DateTime.MinValue || DateTime.UtcNow >= when)
        {
            return (null, null, 0);
        }

        _rescheduleCounts.TryGetValue("refetch", out int versuche);
        return (when, _refetchFireWhy ?? "retry scheduled", versuche);
    }

    /// <summary>
    /// LG-18: the upper bound of the deferrals, so that the display can write "7/16" without
    /// duplicating the number.
    /// </summary>
    public static int RescheduleAttemptLimit => MaxRescheduleAttempts;

    /// <summary>
    /// RS-14: overload variant — one-shot recovery fire 10–30 min after a
    /// transient service_busy stop. The quota reset is not involved; the window
    /// is short because the SubDL server is usually back within minutes.
    /// </summary>
    /// <param name="upload">Direction: upload vs download.</param>
    /// <param name="nowUtc">Stop moment; the fire lands JobSpacingMinutes after this (LG-12 rev.10).</param>
    public void ScheduleOverloadFire(bool upload, DateTime nowUtc)
    {
        if (ArrivalArmsNoFire(upload))
        {
            return; // SR-24
        }

        // LG-12 (rev.10): the overload/hourly-cap fire uses the configurable
        // JobSpacingMinutes gap (same spacing as run-lock re-fires) instead of
        // the old fixed 10..30 min window.
        // RS-04: clamped like every other reader of this setting (5..120, the range
        // the settings page enforces). It used Math.Max(1, …), so a hand-edited value
        // above the GUI range produced a far longer spacing here than at any sibling
        // deferral site — one setting with two meanings.
        var spacing = 15; // default; Plugin.Instance config read below when available
        try
        {
            spacing = Math.Clamp(
                Jellyfin.Plugin.SubScribe.Plugin.Instance?.Configuration.JobSpacingMinutes ?? 15,
                5,
                120);
        }
        catch
        {
            spacing = 15; // plugin not ready (unit tests) - default gap
        }

        // service_busy overload is a rate-limit respacing → counted like the others.
        if (!TryCountReschedule(upload ? "upload" : "download", "service_busy overload"))
        {
            return;
        }

        ScheduleRecoveryFire(upload, nowUtc.AddMinutes(spacing), overload: true);
    }

    private void ScheduleRecoveryFire(bool upload, DateTime fireAtUtc, bool overload)
    {
        if (DayFireCap(upload) <= 0)
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] Recovery fire ({Direction}, day) not armed: the cap is 0 (RS-11).",
                upload ? "upload" : "download");
            return;
        }

        ScheduleRecoveryFireInternal(upload, fireAtUtc, overload, alreadyJittered: false, why: "overload");
    }

    /// <summary>
    /// SR-24: the later of two due times. The operator's requirement (30.11.2026): one fire per
    /// direction, and the latest of all requests applies — if subdl.com has its deadline at 01:00 and
    /// opensubtitles.com at 00:30, then the run fires at 01:00, not at 00:30.
    /// </summary>
    /// <param name="existing">The already queued due time, or null.</param>
    /// <param name="candidate">The new due time.</param>
    /// <returns>The later of the two; the new one when none was queued.</returns>
    public static DateTime LaterFire(DateTime? existing, DateTime candidate)
        => existing is { } e && e >= candidate ? e : candidate;

    /// <summary>
    /// SR-24 (operator instruction 02.12.2026, verbatim: "Arrivals also trigger no recovery runs. They
    /// simply run when the lock is free, otherwise delayed by job spacing. An already pending recovery
    /// stays untouched. So the only thing that triggers a recovery run on an exhausted daily quota
    /// is a scheduled run."): an arrival cycle NEVER queues a fire — no daily quota fire,
    /// no overload fire. It simply runs; an already queued fire stays untouched, and if
    /// its sources are exhausted it drops out (SR-41) and the next anchor queues the fire.
    /// </summary>
    private bool ArrivalArmsNoFire(bool upload)
    {
        if (!ScheduledTasks.ScribeEventDispatcher.ArrivalCycleActive)
        {
            return false;
        }

        LogUtil.Normal(
            _logger,
            "[Sub Scribe] no recovery fire for {Direction} — an arrival run does not arm one; a scheduled run does (SR-24).",
            upload ? "upload" : "download");
        return true;
    }

    /// <summary>
    /// SR-38: the one request that rolls wyzie.io's day counter over. It runs beside the tick, never
    /// inside it — the tick may not wait on the network. Without a key nothing goes out, so an
    /// installation that never configured wyzie sees one debug line and no traffic.
    /// </summary>
    /// <returns>A task that finishes when the ping is answered or refused.</returns>
    private async Task RunWyzieResetPingAsync()
    {
        try
        {
            var plugin = Plugin.Instance;
            if (plugin is null)
            {
                return;
            }

            using var http = Api.ScribeApiClient.NewHttpClient(TimeSpan.FromSeconds(60));
            var registry = Sources.SourceRegistry.Build(
                new Sources.SourceEngineContext(
                    http,
                    _logger,
                    TimeProvider.System,
                    DataFolder: plugin.DataFolderPath),
                plugin.Configuration ?? new Configuration.PluginConfiguration());

            var wyzie = registry.WyzieEngineInstance;

            if (wyzie is null || !wyzie.HasKey)
            {
                LogUtil.Detail(_logger, "[Sub Scribe] wyzie reset ping skipped: no key configured (SR-38).");
                return;
            }

            string ergebnis = await wyzie.ResetPingAsync(CancellationToken.None).ConfigureAwait(false);
            LogUtil.Normal(_logger, "[Sub Scribe] wyzie reset ping: {Result} (SR-38).", ergebnis);
        }
        catch (Exception ex)
        {
            LogUtil.Normal(_logger, "[Sub Scribe] wyzie reset ping failed: {Msg} (SR-38).", ex.Message);
        }
    }

    /// <summary>
    /// RS-11: may this direction arm recovery fires? A cap of 0 means "no fires of this pot";
    /// the old  toggle has retired. The answer is true while at least one pot still has room.
    /// </summary>
    /// <param name="upload">The direction.</param>
    /// <returns>True when fires may be armed and served.</returns>
    private static bool RecoveryFiresEnabled(bool upload)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            return true;
        }

        return DayFireCap(upload) > 0 || HourFireCap(upload) > 0;
    }

    private void ScheduleRecoveryFireInternal(
        bool upload,
        DateTime fireAtUtc,
        bool overload,
        bool alreadyJittered,
        string why,
        int lowMinutes = QuotaJitterLowMinutes,
        int highMinutes = QuotaJitterHighMinutes,
        string? source = null)
    {
        // SR-24 (operator instruction 30.11.2026: "If subdl has a recovery at 1 a.m. but os at 0 a.m.
        // At 0:30 os would be free again, subdl not yet. The later of all requests must be taken
        // in each case"): there is ONE fire per direction, and the LATEST of all requests applies.
        // Until here "first-wins" applied: whoever asked first owned the due time — if their deadline was earlier than
        // that of another source, the run started while the other was still locked, and the
        // run hit the same wall. The decision is in <see cref="LaterFire"/> and is made below
        // after the jitter addition.
        string? quelle;
        DateTime fireAt;
        bool hasExisting;
        DateTime? previousUtc;
        bool keptLater;
        bool scopeAdded;
        bool movedLater;
        System.Collections.Generic.HashSet<string> quellen;
        DateTime gewaehlt;
        DateTime tagesBasis;
        DateTime? tagesBasisVorher;
        bool voteChanged;
        lock (_fireLock)
        {
            var existing = upload ? _recoveryFireUploadUtc : _recoveryFireDownloadUtc;
            hasExisting = existing.HasValue;
            previousUtc = existing;
            fireAt = fireAtUtc;
            tagesBasisVorher = upload ? _dayBaseUploadUtc : _dayBaseDownloadUtc;

            // NOTE: the overload path (service_busy) and the respacing path
            // (alreadyJittered) are COUNTED by their public entry points
            // (ScheduleOverloadFire / ScheduleRecoveryFireAt) — never here, or one
            // request would consume two reschedule slots.
            if (!overload && !alreadyJittered)
            {
                // SR-24 (operator instruction 04.12.2026): the reported deadline goes BARE into the vote.
                // The winner is the maximum of all deadlines reported up to here; ONLY then comes ONE
                // roll of 30..240 minutes.
                tagesBasis = tagesBasisVorher.HasValue && tagesBasisVorher.Value > fireAtUtc
                    ? tagesBasisVorher.Value
                    : fireAtUtc;
                if (upload)
                {
                    _dayBaseUploadUtc = tagesBasis;
                }
                else
                {
                    _dayBaseDownloadUtc = tagesBasis;
                }

                voteChanged = tagesBasisVorher.HasValue && tagesBasis > tagesBasisVorher.Value;
                fireAt = tagesBasis.AddMinutes(StableOffset(upload, "day", tagesBasis, lowMinutes, highMinutes));
            }
            else
            {
                tagesBasis = default;
                voteChanged = false;
            }

            // SR-24: the later due time wins. The jitter only shifts backwards, so a
            // later due time never lies before the deadline of an earlier request — the maximum is the safe choice.
            // SR-24: the requesting source moves into this direction's set. It stays
            // there even when a LATER request pushes the due time back.
            quelle = string.IsNullOrWhiteSpace(source) ? null : source.Trim();
            quellen = upload ? _recoveryFireUploadSources : _recoveryFireDownloadSources;

            gewaehlt = LaterFire(existing, fireAt);
            keptLater = existing.HasValue && gewaehlt == existing.Value;
            if (keptLater)
            {
                scopeAdded = quelle != null && quellen.Add(quelle);
                if (scopeAdded)
                {
                    PersistRecoveryFires();
                }

                movedLater = false;
                // leave lock before logging
            }
            else
            {
                scopeAdded = false;
                movedLater = existing.HasValue;
                fireAt = gewaehlt;

                if (quelle != null)
                {
                    quellen.Add(quelle);
                }

                if (upload)
                {
                    _recoveryFireUploadUtc = fireAt;
                    _recoveryFireUploadWhy = why;
                }
                else
                {
                    _recoveryFireDownloadUtc = fireAt;
                    _recoveryFireDownloadWhy = why;
                }

                PersistRecoveryFires();
            }
        }

        if (voteChanged)
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] Day-limit vote ({Direction}): {Later:yyyy-MM-dd HH:mm} local beats {Earlier:yyyy-MM-dd HH:mm} local before the jitter (SR-24).",
                upload ? "upload" : "download",
                TimeZoneInfo.ConvertTimeFromUtc(tagesBasis, TimeZoneInfo.Local),
                TimeZoneInfo.ConvertTimeFromUtc(tagesBasisVorher!.Value, TimeZoneInfo.Local));
        }

        if (keptLater)
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] Recovery fire ({Direction}): {Existing:yyyy-MM-dd HH:mm} local is later than {New:yyyy-MM-dd HH:mm} local — keeping the later one (SR-24).",
                upload ? "upload" : "download",
                TimeZoneInfo.ConvertTimeFromUtc(previousUtc!.Value, TimeZoneInfo.Local),
                TimeZoneInfo.ConvertTimeFromUtc(fireAt, TimeZoneInfo.Local));

            if (scopeAdded)
            {
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] Recovery fire ({Direction}) also waits for {Source} — the run will ask {Sources} only (SR-24).",
                    upload ? "upload" : "download",
                    quelle,
                    string.Join(", ", quellen));
            }

            return;
        }

        if (movedLater)
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] Recovery fire ({Direction}) moved later: {Previous:yyyy-MM-dd HH:mm} local -> {Chosen:yyyy-MM-dd HH:mm} local — the later requirement wins (SR-24).",
                upload ? "upload" : "download",
                TimeZoneInfo.ConvertTimeFromUtc(previousUtc!.Value, TimeZoneInfo.Local),
                TimeZoneInfo.ConvertTimeFromUtc(gewaehlt, TimeZoneInfo.Local));
        }

        if (quelle != null)
        {
            // SR-24: a line that names the scope — otherwise one would have to guess which
            // engine triggered the fire.
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] Recovery fire ({Direction}) is scoped to {Sources} — the engines that ran into their quota (SR-24).",
                upload ? "upload" : "download",
                string.Join(", ", quellen));
        }

        if (overload)
        {
            LogUtil.Normal(_logger,
                "[Sub Scribe] Overload recovery fire scheduled ({Direction}): {FireAt:yyyy-MM-dd HH:mm} local — SubDL was transiently overloaded (service_busy); retrying this direction once in 10–30 min (RS-14).",
                upload ? "upload" : "download",
                TimeZoneInfo.ConvertTimeFromUtc(fireAt, TimeZoneInfo.Local));
        }
        else if (alreadyJittered)
        {
            // Lock-busy / rate-limit reschedule: the caller already
            // computed the exact time (now + JobSpacingMinutes) and no
            // jitter applies to it.
            LogUtil.Normal(_logger,
                // TM-04: a respacing fire carries no jitter and must not claim a quota reset.
                "[Sub Scribe] Recovery fire scheduled ({Direction}): {FireAt:yyyy-MM-dd HH:mm} local — respaced by JobSpacingMinutes after lock-busy or rate-limit (no jitter).",
                upload ? "upload" : "download",
                TimeZoneInfo.ConvertTimeFromUtc(fireAt, TimeZoneInfo.Local));
        }
        else
        {
            LogUtil.Normal(_logger,
                "[Sub Scribe] Recovery fire scheduled ({Direction}): quota reset {Reset:yyyy-MM-dd HH:mm} local + {Low}..{High} min jitter → fire ~{FireAt:yyyy-MM-dd HH:mm} local — re-firing this direction once after the reset (RS-10, LG-12).",
                upload ? "upload" : "download",
                TimeZoneInfo.ConvertTimeFromUtc(fireAtUtc, TimeZoneInfo.Local),
                lowMinutes,
                highMinutes,
                TimeZoneInfo.ConvertTimeFromUtc(fireAt, TimeZoneInfo.Local));
        }
    }

    public ScribeSchedulerCoordinator(ITaskManager taskManager, IApplicationPaths applicationPaths, ILogger<ScribeSchedulerCoordinator> logger)
    {
        Instance = this;
        _taskManager = taskManager;
        _logger = logger;
        _configDirectory = applicationPaths.ConfigurationDirectoryPath;
        LoadRecoveryFires();
        LoadSchedulerState();
        _loop = Task.Run(() => LoopAsync(_cts.Token));
        LogUtil.Normal(_logger,
            "[Sub Scribe] Refetch scheduler started.");
    }

    /// <summary>
    /// UP-01: fixed-time triggers are forbidden — all scheduled fires come from the
    /// coordinator's random anchors. JF persists dashboard trigger edits as
    /// {ConfigurationDirectory}/scheduledtasks/{TaskId}.js; installs that ran an
    /// older version (or where the user edited triggers) still carry the old
    /// DailyTrigger there. Remove the file and reload — LoadTriggers then falls
    /// back to our empty GetDefaultTriggers().
    /// </summary>
    private void ClearStaleTriggers()
    {
        try
        {
            foreach (var worker in _taskManager.ScheduledTasks)
            {
                if (worker.ScheduledTask is not (ScribeDownloadTask or ScribeUploadTask or ScribePostprocessTask))
                {
                    continue;
                }

                var file = Path.Combine(_configDirectory, "scheduledtasks", worker.Id + ".js");
                bool hadFile = File.Exists(file);
                if (hadFile)
                {
                    File.Delete(file);
                }

                if (hadFile || worker.Triggers.Count > 0)
                {
                    LogUtil.Normal(_logger,
                        "[Sub Scribe] Scheduler: clearing {Count} stale trigger(s) from '{Task}' (fixed-time fires replaced by random anchors).",
                        worker.Triggers.Count, worker.Name);
                    worker.ReloadTriggerEvents(); // reloads from file → now empty defaults
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Sub Scribe] Scheduler: stale-trigger cleanup failed: {Msg}", ex.Message);
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    ResetDailyRescheduleBudget(); // midnight may have passed while idle
                    CheckAndFire();
                    if (_stateDirty)
                    {
                        PersistSchedulerState();
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError("[Sub Scribe] Scheduler tick failed: {Msg}", ex.Message);
                }

                await Task.Delay(TimeSpan.FromSeconds(TickSeconds), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// True when the given plugin task type is registered with the TaskManager.
    /// During early startup Jellyfin has not registered the plugin's tasks yet,
    /// and QueueScheduledTask at that moment logs "Unable to find scheduled task
    /// of type ... in QueueScheduledTask" and DROPS the fire silently. Every fire
    /// path must therefore test this BEFORE it consumes its marker (or resets its
    /// reschedule counter), so an unregistered task leaves the slot claimable and
    /// the next 30-s tick retries it. Same guard class as the RS-10 recovery
    /// fires, which had it for download/upload only (UP-30).
    /// </summary>
    /// <summary>
    /// UP-29: true while Jellyfin is building or validating a library (or refreshing the metadata of
    /// freshly imported items). A scan creates the item first and attaches its media streams when its
    /// analysis runs — a seed that looks in between finds an item with no stream list at all.
    /// </summary>
    public bool IsLibraryScanRunning()
    {
        try
        {
            return _taskManager.ScheduledTasks.Any(t =>
                t.State == MediaBrowser.Model.Tasks.TaskState.Running
                && (string.Equals(t.ScheduledTask.Key, "RefreshLibrary", System.StringComparison.Ordinal)
                    || string.Equals(t.ScheduledTask.Key, "RefreshMediaMetadata", System.StringComparison.Ordinal)));
        }
        catch
        {
            // A throwing probe must never stop a seed — it only costs the deferral.
            return false;
        }
    }

    private bool IsTaskRegistered<T>()
        where T : IScheduledTask =>
        _taskManager.ScheduledTasks.Any(t => t.ScheduledTask is T);

    /// <summary>
    /// SR-24: fires a direction as soon as its DAY or its HOUR fire is due. Both carry
    /// their own scope (SR-24); if both are due, the union goes along. The guards are the
    /// old ones: without a registered task the fire stays pending, a held run defers it.
    /// </summary>
    /// <param name="upload">The direction.</param>
    /// <param name="nowUtc">The tick's clock.</param>
    /// <returns>True when this tick handled the direction (fired or deferred).</returns>
    private bool TryFireDueDirection(bool upload, DateTime nowUtc)
    {
        // RS-11: a direction whose recovery caps are both 0 takes both fires out. A fire that is still
        // pending (armed before the cap was set to 0, or restored from recovery-fires.json after a
        // restart) is dropped here: a cap that only stopped NEW fires would leave the old one standing
        // and fire it anyway.
        if (!RecoveryFiresEnabled(upload))
        {
            bool tagOffen;
            bool stundeOffen;
            lock (_fireLock)
            {
                tagOffen = (upload ? _recoveryFireUploadUtc : _recoveryFireDownloadUtc).HasValue;
                stundeOffen = (upload ? _hourFireUploadUtc : _hourFireDownloadUtc).HasValue;
                if (tagOffen || stundeOffen)
                {
                    ClearDirectionFire(upload);
                    PersistRecoveryFires();
                }
            }

            if (tagOffen || stundeOffen)
            {
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] Recovery fire ({Direction}) dropped: both caps are 0, the pending fire ({Scope}) is not served (RS-11).",
                    upload ? "upload" : "download",
                    tagOffen && stundeOffen ? "day and hour" : tagOffen ? "day" : "hour");
            }

            return false;
        }

        // Take a consistent snapshot of the due fires and the counters.
        bool tagFaellig;
        bool stundeFaellig;
        int tagGefeuert;
        int stundeGefeuert;
        lock (_fireLock)
        {
            var tagFeuer = upload ? _recoveryFireUploadUtc : _recoveryFireDownloadUtc;
            var stundenFeuer = upload ? _hourFireUploadUtc : _hourFireDownloadUtc;
            tagFaellig = tagFeuer.HasValue && nowUtc >= tagFeuer.Value;
            stundeFaellig = stundenFeuer.HasValue && nowUtc >= stundenFeuer.Value;
            (tagGefeuert, stundeGefeuert) = FireCounts(upload);
        }

        if (!tagFaellig && !stundeFaellig)
        {
            return false;
        }

        // RS-15-Nachtrag: a stop marker overrides any stored fire for this direction, but only when
        // a fire is actually due. When nothing is pending we already returned false so the tick
        // continues to the anchor jobs. The marker is NOT consumed here — it is removed by the next
        // run or by Resume.
        if (DirectionStopMarkerPresent(DataFolder(), upload))
        {
            bool had;
            lock (_fireLock)
            {
                var tag = upload ? _recoveryFireUploadUtc : _recoveryFireDownloadUtc;
                var stunde = upload ? _hourFireUploadUtc : _hourFireDownloadUtc;
                had = tag.HasValue || stunde.HasValue;
                if (had)
                {
                    ClearDirectionFire(upload);
                    PersistRecoveryFires();
                }
            }

            if (had)
            {
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] Recovery fire ({Direction}) dropped: stop marker is set — the stored fire will not fire (RS-15).",
                    upload ? "upload" : "download");
            }

            return true; // direction handled for this tick
        }

        // RS-11: the maximum number of fires per pot and direction. A due fire whose counter
        // already stands at the cap is dropped — the direction waits for its next regular run
        // (on arrival, manual, refetch), which resets the counters. Both pots are judged
        // separately, the other one may still fire.
        if (tagFaellig && !FireWithinCap(tagGefeuert, DayFireCap(upload)))
        {
            lock (_fireLock)
            {
                if (upload)
                {
                    _recoveryFireUploadUtc = null;
                    _recoveryFireUploadWhy = null;
                    _recoveryFireUploadSources.Clear();
                }
                else
                {
                    _recoveryFireDownloadUtc = null;
                    _recoveryFireDownloadWhy = null;
                    _recoveryFireDownloadSources.Clear();
                }

                PersistRecoveryFires();
            }

            LogUtil.Normal(
                _logger,
                "[Sub Scribe] Recovery fire ({Direction}, day) not fired: the cap is reached ({Used} of {Cap}) — waiting for the next regular run (RS-11).",
                upload ? "upload" : "download",
                tagGefeuert,
                DayFireCap(upload));
            tagFaellig = false;
        }

        if (stundeFaellig && !FireWithinCap(stundeGefeuert, HourFireCap(upload)))
        {
            lock (_fireLock)
            {
                if (upload)
                {
                    _hourFireUploadUtc = null;
                    _hourFireUploadWhy = null;
                    _hourFireUploadSources.Clear();
                }
                else
                {
                    _hourFireDownloadUtc = null;
                    _hourFireDownloadWhy = null;
                    _hourFireDownloadSources.Clear();
                }

                PersistRecoveryFires();
            }

            LogUtil.Normal(
                _logger,
                "[Sub Scribe] Recovery fire ({Direction}, hour) not fired: the cap is reached ({Used} of {Cap}) — waiting for the next regular run (RS-11).",
                upload ? "upload" : "download",
                stundeGefeuert,
                HourFireCap(upload));
            stundeFaellig = false;
        }

        if (!tagFaellig && !stundeFaellig)
        {
            return true; // both due fires were dropped at the cap
        }

        // (14.09.2026): during early startup the TaskManager may not have registered the plugin tasks
        // yet — QueueScheduledTask then just logs 'Unable to find scheduled task' and drops the fire.
        // Guard: only fire when the task is registered; otherwise keep the fire pending.
        bool registriert = upload ? IsTaskRegistered<ScribeUploadTask>() : IsTaskRegistered<ScribeDownloadTask>();
        if (!registriert)
        {
            return true; // fire stays pending, file stays as backup
        }

        if (!Pipeline.PipelineRunLock.IsFree(_logger))
        {
            DeferFire(upload);
            return true;
        }

        // Consume the fire under lock. Re-check the due state because another thread may have
        // cancelled or deferred it while we were outside the lock.
        var umfang = new List<string>();
        var gruende = new List<string>();
        string[]? umfangFest;
        lock (_fireLock)
        {
            var tagFeuer = upload ? _recoveryFireUploadUtc : _recoveryFireDownloadUtc;
            var stundenFeuer = upload ? _hourFireUploadUtc : _hourFireDownloadUtc;
            tagFaellig = tagFeuer.HasValue && nowUtc >= tagFeuer.Value;
            stundeFaellig = stundenFeuer.HasValue && nowUtc >= stundenFeuer.Value;

            if (tagFaellig)
            {
                var quellen = upload ? _recoveryFireUploadSources : _recoveryFireDownloadSources;
                umfang.AddRange(quellen);
                quellen.Clear();
                gruende.Add(ReasonText(upload ? "upload" : "download", upload ? _recoveryFireUploadWhy : _recoveryFireDownloadWhy)
                    ?? "quota window has reset");
                if (upload)
                {
                    _recoveryFireUploadUtc = null;
                    _recoveryFireUploadWhy = null;
                    _dayFiresUpload++;
                }
                else
                {
                    _recoveryFireDownloadUtc = null;
                    _recoveryFireDownloadWhy = null;
                    _dayFiresDownload++;
                }
            }

            if (stundeFaellig)
            {
                var quellen = upload ? _hourFireUploadSources : _hourFireDownloadSources;
                umfang.AddRange(quellen);
                quellen.Clear();
                gruende.Add("the hourly window has rolled on");
                if (upload)
                {
                    _hourFireUploadUtc = null;
                    _hourFireUploadWhy = null;
                    _hourFiresUpload++;
                }
                else
                {
                    _hourFireDownloadUtc = null;
                    _hourFireDownloadWhy = null;
                    _hourFiresDownload++;
                }
            }

            umfangFest = umfang.Distinct(StringComparer.Ordinal).ToArray();
            if (upload)
            {
                _firedScopeUpload = umfangFest.Length > 0 ? umfangFest : null;
            }
            else
            {
                _firedScopeDownload = umfangFest.Length > 0 ? umfangFest : null;
            }

            var richtung = upload ? "upload" : "download";
            ResetReschedule(richtung); // really fired — clear the 16x counter
            PersistRecoveryFires();
        }

        var richtungName = upload ? "upload" : "download";
        LogUtil.Normal(
            _logger,
            "[Sub Scribe] Recovery fire: {Direction} — {Reason}; queueing {Direction} run (RS-10, UP-29, SR-24).",
            richtungName,
            string.Join("; ", gruende));
        if (upload)
        {
            _taskManager.QueueScheduledTask<ScribeUploadTask>(new TaskOptions());
        }
        else
        {
            _taskManager.QueueScheduledTask<ScribeDownloadTask>(new TaskOptions());
        }

        return true;
    }

    private void CheckAndFire()
    {
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            return;
        }

        // Self-healing trigger cleanup (UP-01): runs every tick, idempotent, cheap.
        // Fixed-time triggers are forbidden — scheduling belongs to this coordinator.
        ClearStaleTriggers();

        // RS-10: one-shot recovery fires (daily-limit stop with ContinueAfterLimit OFF).
        // Each direction fires INDEPENDENTLY — only the direction that hit the limit
        // gets re-fired; the other one is untouched. Consumed on fire.
        var nowUtc = DateTime.UtcNow;

        // SR-24: two pools per direction (day and hour). A direction is due as soon as ONE of
        // the two has expired; both may fire in the same tick — then a run starts with the
        // union of their sources.
        if (TryFireDueDirection(upload: false, nowUtc))
        {
            return;
        }

        if (TryFireDueDirection(upload: true, nowUtc))
        {
            return;
        }

        var config = plugin.Configuration;

        // Weekly database refresh job — fired by the scheduler on the diced weekly
        // anchor (same anchor the refetch uses), NOT by a JF trigger anymore.
        // Runs even when both pipelines are disabled; respects the global lock
        // (defer like every job) and dedups via marker (one run per anchor day).
        // RT-05 (user decision 12.09.2026): ONE unified refetch interval for both
        // directions (GUI General). No per-direction scheduling anymore — one
        // rhythm drives the cycle tick (the dispatcher sequences seed→down→up).
        //
        // The "no scheduled refetch fires" decision for OnArrival/Manual is applied
        // AFTER the three independent anchor jobs below, NOT here. Those jobs — refresh,
        // OSHash refresh and upload postprocessing — each have their OWN setting and
        // their own diced anchor, and are documented as independent of the pipeline.
        // Gating them on RefetchInterval silenced all three: with RefetchInterval=Manual
        // the tick returned before reaching them, so not one anchor-driven run ever
        // happened (measured 26.09.2026 over every log: 0 "Database refresh fire at", 0
        // "OSHash-refresh fire at", 0 "Postprocessing fire at" — the only runs were
        // manual API triggers and one lock-recovery start).
        // SR-38 (operator order 25.12.2026: "Den api ping hätte ich gerne zum reset Zeitpunkt plus 5
        // plus 20 Minuten, falls wyzie konfiguriert ist", corrected the same night: "Plus 5 plus 10
        // Minuten und ersatzweise weiterhin bei run..bitte nur triggern falls erforderlich. Dh wenn
        // noch Kontingent frei nicht triggern."): the day counter of wyzie.io rolls over on the next
        // BILLED request, not on the clock — until here the bar kept the old day until a run happened.
        // One probe request 5..10 minutes after the reset settles that, and only when one is OWED: with
        // a balance above zero the engine decides "Frei" and nothing goes out. The marker file in the
        // plugin's data folder keeps it at ONE per day, so neither a restart nor this tick repeats it.
        {
            var tagBeginn = nowUtc.Date;
            var pingFaellig = tagBeginn.AddMinutes(
                StableOffset(upload: false, "wyzie", tagBeginn, WyziePingLowMinutes, WyziePingHighMinutes));
            string tagMarke = tagBeginn.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            if (nowUtc >= pingFaellig && !string.Equals(_wyziePingMarker, tagMarke, StringComparison.Ordinal))
            {
                _wyziePingMarker = tagMarke;
                _ = Task.Run(RunWyzieResetPingAsync);
            }
        }

        var now = DateTime.Now;
        // ST-01: `nowUtc` (declared above) is for deadlines, `now` is for anchors — local wall-clock
        // time. Keep both and never mix them: the mixed comparison is what made a "re-fire at 15:40 UTC"
        // look already expired at 16:25 local, and what silently dropped the retry afterwards.

        // The database refresh runs regardless of pipeline switches (rationale).
        // (14.09.2026): the refresh block no longer aborts the tick —
        // both the deferred case (lock busy) and the fired case fall through
        // to the run fires below. QueueScheduledTask only QUEUES; running the
        // refresh beside a queued run fire is fine (the run lock serializes them;
        // the refresh task itself re-checks and waits/bails via UP-28).
        {
            // Own diced anchor — no longer the refetch weekly anchor.
            int refreshWeekMod = config.PruneMode switch
            {
                Configuration.PruneMode.Weekly => 1,
                Configuration.PruneMode.Monthly => 4,
                Configuration.PruneMode.Yearly => 52,
                // Manual, and its legacy spelling Never: no scheduled fire at all, the dashboard
                // button is the only way in (UP-30).
                _ => 0
            };
            var refreshAnchor = IsWeeklyDaySpec(config.RandomPruneTime, now)
                ? ParseWeeklySpec(config.RandomPruneTime, now)
                : (DateTime?)null;
            var refreshMarker = refreshAnchor?.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var refreshCadenceDue = refreshWeekMod > 0 && IsoWeek(now) % refreshWeekMod == 0;
            // ST-01: the deferral is its own term. It used to sit INSIDE "due" as
            // `|| now < _pruneDeferredUntil`, which cancelled the gate in the block below.
            var refreshDeferPending = _pruneDeferredUntil != DateTime.MinValue;
            var refreshDue = AnchorJobGate.IsDue(
                now, refreshAnchor, refreshCadenceDue, _lastPruneMarker, refreshMarker, refreshDeferPending);
            if (refreshDue && AnchorJobGate.DeferralElapsed(nowUtc, _pruneDeferredUntil))
            {
                if (!IsTaskRegistered<ScribeDatabaseRefreshTask>())
                {
                    return; // UP-30: task not registered yet — marker not consumed, retried next tick
                }

                if (Pipeline.PipelineRunLock.IsFree(_logger))
                {
                    _lastPruneMarker = refreshMarker;
                    _stateDirty = true;
                    _pruneDeferredUntil = DateTime.MinValue;
                    _refreshFireWhy = null; // fired — the reason goes with the moment (UP-29)
                    _stateDirty = true;
                    ResetReschedule("refresh"); // fired — clear the 16x counter
                    LogUtil.Normal(_logger, "[Sub Scribe] Database refresh fire at {Anchor:yyyy-MM-dd HH:mm} local ({Mode}).", (DateTime)refreshAnchor, config.PruneMode);
                    _taskManager.QueueScheduledTask<ScribeDatabaseRefreshTask>(new TaskOptions());
                }
                else
                {
                    // Reschedule instead of window-bound retry — next
                    // attempt JobSpacingMinutes out, regardless of the anchor window.
                    if (TryCountReschedule("refresh", "lock-busy anchor"))
                    {
                        _pruneDeferredUntil = nowUtc.AddMinutes(Math.Max(1, config.JobSpacingMinutes));
                        _refreshFireWhy = "lockbusy";
                        _stateDirty = true;
                        LogUtil.Normal(_logger, "[Sub Scribe] Database refresh deferred to {Until:HH:mm} local (lock busy).", _pruneDeferredUntil.ToLocalTime());
                    }
                }
            }
        }

        // (user decision 14.09.2026): OSHash cache refresh on the diced
        // WEEKLY anchor (same anchor as the refresh — the cadence menu already
        // offers Weekly; a monthly reshash made no sense against it). Same
        // reschedule mechanic as the refresh: busy lock → back off
        // JobSpacingMinutes, NOT bound to the 30-min window.
        {
            // Own diced anchor.
            var osAnchor = IsWeeklyDaySpec(config.RandomOshashTime, now)
                ? ParseWeeklySpec(config.RandomOshashTime, now)
                : (DateTime?)null;
            var osMarker = osAnchor?.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            // ST-01: same split as the refresh block — deferral separate from due, UTC deadline.
            var osDeferPending = _oshashDeferredUntil != DateTime.MinValue;
            var osDue = AnchorJobGate.IsDue(
                now, osAnchor, cadenceDue: true, _lastOshashMarker, osMarker, osDeferPending);
            if (osDue && AnchorJobGate.DeferralElapsed(nowUtc, _oshashDeferredUntil))
            {
                if (!IsTaskRegistered<ScribeOshashRefreshTask>())
                {
                    return; // UP-30: task not registered yet — marker not consumed, retried next tick
                }

                if (Pipeline.PipelineRunLock.IsFree(_logger))
                {
                    _lastOshashMarker = osMarker;
                    _stateDirty = true;
                    _oshashDeferredUntil = DateTime.MinValue;
                    _oshashFireWhy = null; // fired — the reason goes with the moment (UP-29)
                    _stateDirty = true;
                    ResetReschedule("oshash"); // fired — clear the 16x counter
                    LogUtil.Normal(_logger, "[Sub Scribe] OSHash-refresh fire at {Anchor:yyyy-MM-dd HH:mm} local.", (DateTime)osAnchor);
                    _taskManager.QueueScheduledTask<ScribeOshashRefreshTask>(new TaskOptions());
                }
                else
                {
                    if (TryCountReschedule("oshash", "lock-busy anchor"))
                    {
                        _oshashDeferredUntil = nowUtc.AddMinutes(Math.Max(1, config.JobSpacingMinutes));
                        _oshashFireWhy = "lockbusy";
                        _stateDirty = true;
                        LogUtil.Normal(_logger, "[Sub Scribe] OSHash-refresh deferred to {Until:HH:mm} local (lock busy).", _oshashDeferredUntil.ToLocalTime());
                    }
                }
            }
        }

        // UP-27 (operator decision 02.11.2026): the fixed postprocessing anchor is GONE — no interval,
        // no diced day+time, no minimum spacing. One armed moment decides, and every finished upload run
        // re-arms it ("the last order wins"). Upload switched off means nothing is armed at all: the
        // postprocessing resolves rejected uploads, work that only exists while the direction is on
        // (UP-27).
        if (Sources.SourceRegistry.MainSearchUploadOn(config) && _postprocessArmUtc != DateTime.MinValue)
        {
            if (nowUtc >= _postprocessArmUtc)
            {
                if (!IsTaskRegistered<ScribePostprocessTask>())
                {
                    // UP-30: task not registered yet — keep the order, try again next tick.
                    return;
                }

                if (!Pipeline.PipelineRunLock.IsFree(_logger))
                {
                    // Busy lock: push the order forward by the job spacing instead of probing every tick.
                    ArmUploadPostprocessingAt(nowUtc.AddMinutes(config.JobSpacingMinutes), "run lock busy", why: "lockbusy");
                }
                else
                {
                    _postprocessArmUtc = DateTime.MinValue;
                    _postprocessFireWhy = null; // fired — the reason goes with the moment (UP-29)
                    _stateDirty = true;
                    ResetReschedule("postprocess");
                    LogUtil.Normal(
                        _logger,
                        "[Sub Scribe] Upload postprocessing fires now — armed 30-minute rhythm after the last upload run (UP-27).");
                    _taskManager.QueueScheduledTask<ScribePostprocessTask>(new TaskOptions());
                }
            }
        }

        // ── Refetch rhythm (the unified pipeline cycle) ──────────────────────
        // Only here does RefetchInterval decide anything: OnArrival and Manual mean
        // "no automatic pipeline cycles". This gate deliberately sits AFTER the refresh,
        // OSHash and postprocessing, which run on their own settings/anchors.
        var effective = config.RefetchInterval;
        if (effective is UpdateInterval.OnArrival || effective == UpdateInterval.Manual)
        {
            return; // no scheduled refetch fires (arrival-only or manual-only)
        }

        foreach (var fire in EffectiveFiresToday(effective, config, now))
        {
            if (now < fire.Effective)
            {
                continue;
            }

            if (fire.Marker == _lastFiredMarker)
            {
                continue;
            }

            // (user decision 29.09.2026): NO fire window. The 60-s window
            // (2 * Tick) was a rollback against DL-28: it made a missed anchor wait for
            // the NEXT regular window instead of being caught up, so the one-shot catch-up
            // below had to exist as a workaround. A due slot now fires on the first tick
            // where it is past-due and unconsumed — the same logic the database refresh,
            // the OSHash refresh and postprocessing already have (they carry no window
            // either). The marker is what prevents stacking: it is persisted, so a restart
            // does not replay the slot, and a missed window is picked up on the next tick.

            // A due anchor fire respects the global lock — if a run is
            // active, defer (retry at now + JobSpacing) instead of dropping the
            // window. The marker is NOT set on defer, so the slot stays claimable.
            // ST-01: honour the spacing this block PRINTS. It stored nothing before, so the next tick
            // (30 s) found the slot due again, deferred again, and burned the 16× budget in about eight
            // minutes — after which it kept probing every tick without a log line. The deadline is armed
            // on every deferral; the counter now only decides whether it gets logged.
            if (!AnchorJobGate.DeferralElapsed(nowUtc, _refetchDeferredUntil))
            {
                return;
            }

            // SR-11 (operator order 21.11.2026, "Refetch counts the postprocessing too"): a pending
            // or running upload postprocessing holds the refetch back like a held run lock — same deferral,
            // same deadline, same 16× budget, and the marker is NOT consumed, so the slot is picked up once
            // the postprocessing is done. It sits BEFORE the lock test on purpose: while the postprocessing
            // runs it is the lock holder, and "run holds the lock" then named the wrong cause.
            var postprocessHold = AnchorJobGate.UploadPostprocessHold(
                nowUtc,
                GetUploadPostprocessDue(),
                Pipeline.UploadPipeline.IsPostprocessingRunning,
                Sources.SourceRegistry.MainSearchUploadOn(config),
                config.UploadPostprocessDelayMinutes);
            if (postprocessHold is not null)
            {
                _refetchDeferredUntil = nowUtc.AddMinutes(JobSpacing(config));
                _refetchFireWhy = postprocessHold;
                _stateDirty = true;

                if (TryCountReschedule("refetch", "postprocessing pending"))
                {
                    LogUtil.Normal(_logger,
                        "[Sub Scribe] Refetch fire ({Anchor}) deferred — {Why}; retrying at {Retry:yyyy-MM-dd HH:mm} local (SR-11).",
                        fire.AnchorDesc, postprocessHold, _refetchDeferredUntil.ToLocalTime());
                }

                return; // marker NOT set → the slot fires once the postprocessing is done
            }

            if (!Pipeline.PipelineRunLock.IsFree(_logger))
            {
                _refetchDeferredUntil = nowUtc.AddMinutes(JobSpacing(config));
                _refetchFireWhy = "run holds the lock";
                _stateDirty = true;

                if (TryCountReschedule("refetch", "lock-busy anchor"))
                {
                    LogUtil.Normal(_logger,
                        "[Sub Scribe] Refetch fire ({Anchor}) deferred — a run holds the lock; retrying at {Retry:yyyy-MM-dd HH:mm} local (RS-14).",
                        fire.AnchorDesc, _refetchDeferredUntil.ToLocalTime());
                }

                return; // marker NOT set → slot retries after the spacing window
            }

            // UP-30: during early startup the tasks may not be registered yet, and
            // QueueScheduledTask then drops the fire silently. Test this BEFORE the
            // marker is consumed so the slot stays claimable for the next tick.
            // TM-28: the ids worker also needs a cycle, so at least one direction task
            // must be queued; when both directions are off we still need the seeder walk.
            bool idsOnlyCycle = config.CorrectLibraryIdsEnabled && !config.AnyDownloadEnabled && !config.AnyUploadEnabled;
            bool downloadJoins = Sources.SourceRegistry.MainSearchDownloadOn(config);
            bool uploadJoins = Sources.SourceRegistry.MainSearchUploadOn(config);
            if ((downloadJoins && !IsTaskRegistered<ScribeDownloadTask>())
                || (uploadJoins && !IsTaskRegistered<ScribeUploadTask>())
                || (idsOnlyCycle && !IsTaskRegistered<ScribeDownloadTask>() && !IsTaskRegistered<ScribeUploadTask>()))
            {
                return; // marker NOT set → fires on a later tick
            }

            _lastFiredMarker = fire.Marker;
            _refetchDeferredUntil = DateTime.MinValue; // ST-01: fired — the spacing is spent
            _refetchFireWhy = null;
            _catchUpFired = false; // regular fire resets global catch-up state
            _stateDirty = true;
            ResetReschedule("refetch"); // fired — clear the 16x counter
            ResetReschedule("download"); // regular anchor owns both directions again
            ResetReschedule("upload");
            LogUtil.Normal(_logger,
                "[Sub Scribe] Refetch fire: rhythm={Rhythm} anchor {Anchor} — queueing cycle (unified refetch interval, RT-05).",
                effective, fire.AnchorDesc);

            // RT-05 (user decision 12.09.2026): the unified refetch rhythm fires
            // the cycle via the dispatcher (seed → down → up). The per-direction
            // task queueing stays as the delivery mechanism — both tasks forward
            // to TriggerCycle, which is idempotent (one cycle at a time).

            if (downloadJoins || idsOnlyCycle)
            {
                _taskManager.QueueScheduledTask<ScribeDownloadTask>(new TaskOptions());
            }

            if (uploadJoins)
            {
                _taskManager.QueueScheduledTask<ScribeUploadTask>(new TaskOptions());
            }

            return; // one fire per tick
        }

        // DL-28: one-shot global catch-up — REDUNDANT since the fire window was removed
        // (RS-13, 29.09.2026). The regular fire above already claims every past-due,
        // unconsumed slot, and its test (`now >= anchor`) is strictly weaker than this
        // block's (`now > anchor + 60 s`), so the regular fire always wins and this code
        // cannot be reached. It is kept rather than deleted because DL-28 is still a
        // standing requirement and the block is the exact shape to restore if a window is
        // ever reintroduced — but no path leads here today. Do not read a run without a
        // "Refetch catch-up" line as a defect.
        // If any of today's fire slots has
        // already passed and no regular fire has run for the current slot, queue
        // exactly one catch-up run — regardless of how many slots were missed.
        var anyMissed = EffectiveFiresToday(effective, config, now)
            .Any(f => now > f.Effective.AddSeconds(2 * TickSeconds) && _lastFiredMarker != f.Marker);
        if (anyMissed && !_catchUpFired)
        {
            if (!Pipeline.PipelineRunLock.IsFree(_logger))
            {
                return; // still within catch-up window; retry on next tick
            }

            // UP-30: catch-up queueing needs the same registration guard as the
            // regular fire — an early-startup miss would otherwise set _catchUpFired
            // and drop the cycle for the whole day.
            bool idsOnlyCatchUp = config.CorrectLibraryIdsEnabled && !config.AnyDownloadEnabled && !config.AnyUploadEnabled;
            bool downloadJoinsCatchUp = Sources.SourceRegistry.MainSearchDownloadOn(config);
            bool uploadJoinsCatchUp = Sources.SourceRegistry.MainSearchUploadOn(config);
            if ((downloadJoinsCatchUp && !IsTaskRegistered<ScribeDownloadTask>())
                || (uploadJoinsCatchUp && !IsTaskRegistered<ScribeUploadTask>())
                || (idsOnlyCatchUp && !IsTaskRegistered<ScribeDownloadTask>() && !IsTaskRegistered<ScribeUploadTask>()))
            {
                return; // retry on a later tick
            }

            _catchUpFired = true;
            _stateDirty = true;
            LogUtil.Normal(_logger,
                "[Sub Scribe] Refetch catch-up: missed anchor window — queueing one cycle (DL-28).");

            if (downloadJoinsCatchUp || idsOnlyCatchUp)
            {
                _taskManager.QueueScheduledTask<ScribeDownloadTask>(new TaskOptions());
            }

            if (uploadJoinsCatchUp)
            {
                _taskManager.QueueScheduledTask<ScribeUploadTask>(new TaskOptions());
            }
        }
    }

    /// <summary>Spacing window for deferred jobs (config, clamped 5..120).</summary>
    private static int JobSpacing(PluginConfiguration config) =>
        Math.Clamp(config.JobSpacingMinutes is int m && m > 0 ? m : 15, 5, 120);

    /// <summary>Pushes a pending recovery fire back by JobSpacing minutes
    /// (lock was busy when it came due) and mirrors that to the fire file.
    /// Counted against the reschedule limit (user decision 25.09.2026).</summary>
    private void DeferFire(bool upload)
    {
        if (!TryCountReschedule(upload ? "upload" : "download", "lock-busy at due time"))
        {
            // Limit reached: stop pushing this fire forward. Drop it so the
            // direction falls back to its regular anchor instead of spinning.
            lock (_fireLock)
            {
                ClearDirectionFire(upload);
                PersistRecoveryFires();
            }

            _logger.LogWarning(
                "[Sub Scribe] Recovery fire ({Direction}) dropped — reschedule limit reached, falling back to regular anchor (RS-14).",
                upload ? "upload" : "download");
            return;
        }

        var spaced = DateTime.UtcNow.AddMinutes(JobSpacing(Plugin.Instance!.Configuration));
        var jetzt = DateTime.UtcNow;

        // SR-24: what was due is what gets deferred. If only the hour fire is pending, it moves — otherwise
        // a held run would have put the day fire on a due time that never fired.
        lock (_fireLock)
        {
            if (upload)
            {
                if (_recoveryFireUploadUtc is { } tagUp && jetzt >= tagUp)
                {
                    _recoveryFireUploadUtc = spaced;
                    _recoveryFireUploadWhy = "respaced";
                }

                if (_hourFireUploadUtc is { } stundeUp && jetzt >= stundeUp)
                {
                    _hourFireUploadUtc = spaced;
                    _hourFireUploadWhy = "respaced";
                }
            }
            else
            {
                if (_recoveryFireDownloadUtc is { } tagDown && jetzt >= tagDown)
                {
                    _recoveryFireDownloadUtc = spaced;
                    _recoveryFireDownloadWhy = "respaced";
                }

                if (_hourFireDownloadUtc is { } stundeDown && jetzt >= stundeDown)
                {
                    _hourFireDownloadUtc = spaced;
                    _hourFireDownloadWhy = "respaced";
                }
            }

            PersistRecoveryFires();
        }

        _logger.LogWarning(
            "[Sub Scribe] Recovery fire ({Direction}) deferred — a run holds the lock; retrying at {Retry:yyyy-MM-dd HH:mm} UTC (RS-14).",
            upload ? "upload" : "download",
            spaced);
    }

    /// <summary>One fire slot: effective moment (the diced anchor), dedup marker, description.</summary>
    private sealed record FireSlot(DateTime Effective, string Marker, string AnchorDesc);

    /// <summary>All effective fire moments for today under the current interval.</summary>
    private List<FireSlot> EffectiveFiresToday(UpdateInterval effective, PluginConfiguration config, DateTime now)
    {
        var result = new List<FireSlot>();
        switch (effective)
        {
            case UpdateInterval.Daily:
                AddSlot(result, ParseHhMm(config.RandomDailyTime, now), "daily " + config.RandomDailyTime);
                break;

            case UpdateInterval.TwiceDaily:
                AddSlot(result, ParseHhMm(config.RandomDailyTime, now), "twice-daily " + config.RandomDailyTime);
                AddSlot(result, ParseHhMm(config.RandomDailyTime, now)?.AddHours(12), "twice-daily+12h " + config.RandomDailyTime);
                break;

            case UpdateInterval.Weekly:
                if (IsWeeklyDay(config, now))
                {
                    AddSlot(result, ParseWeekly(config, now), "weekly " + config.RandomWeeklyTime);
                }

                break;

            case UpdateInterval.TwiceWeekly:
                // anchor day + anchor+3d12h ≈ every 3.5 days (DL-28 mapping)
                if (IsWeeklyDay(config, now))
                {
                    AddSlot(result, ParseWeekly(config, now), "twice-weekly " + config.RandomWeeklyTime);
                }

                if (IsWeeklyDay(config, now.AddDays(-3)) && ParseWeekly(config, now.AddDays(-3)).HasValue)
                {
                    var second = ParseWeekly(config, now.AddDays(-3))!.Value.AddHours(12);
                    AddSlot(result, second, "twice-weekly+3.5d " + config.RandomWeeklyTime);
                }

                break;

            case UpdateInterval.Monthly:
                if (now.Day == config.RandomMonthlyDay)
                {
                    AddSlot(result, ParseHhMm(config.RandomMonthlyTime, now), $"monthly day {config.RandomMonthlyDay} {config.RandomMonthlyTime}");
                }

                break;
        }

        return result;
    }

    // (user decision 12.09.2026): no per-fire jitter anymore — runs are
    // processed sequentially (one queue), so simultaneous anchors across
    // installations are harmless.
    private void AddSlot(List<FireSlot> list, DateTime? anchor, string desc)
    {
        if (anchor == null)
        {
            return;
        }

        var effective = anchor.Value;
        if (effective.Date != anchor.Value.Date && anchor.Value.Date == DateTime.Today.AddDays(1))
        {
            return; // rolled past midnight into tomorrow — not today's slot
        }

        list.Add(new FireSlot(effective, effective.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture), desc));
    }

    /// <summary>Parses "HH:mm" into today's DateTime (local). Null when malformed.</summary>
    private static DateTime? ParseHhMm(string? value, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var parts = value.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], out int h) || !int.TryParse(parts[1], out int m))
        {
            return null;
        }

        if (h < 0 || h > 23 || m < 0 || m > 59)
        {
            return null;
        }

        return now.Date.AddHours(h).AddMinutes(m);
    }

    /// <summary>Parses "D HH:mm" (D=1..7 Mon..Sun) into today's DateTime. Null when malformed.</summary>
    private static DateTime? ParseWeekly(PluginConfiguration config, DateTime now)
        => ParseWeeklySpec(config.RandomWeeklyTime, now);

    /// <summary>Same "D HH:mm" parsing for the dedicated refresh/oshash anchors.</summary>
    private static DateTime? ParseWeeklySpec(string? spec, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return null;
        }

        var parts = spec.Split(' ');
        return parts.Length == 2 ? ParseHhMm(parts[1], now) : null;
    }

    /// <summary>Parses the "HH:mm" portion of a "D HH:mm" weekly anchor for daily cadences.</summary>
    private static DateTime? ParseHhMmFromWeeklySpec(string? spec, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return null;
        }

        var parts = spec.Split(' ');
        if (parts.Length != 2)
        {
            return null;
        }

        return ParseHhMm(parts[1], now);
    }


    /// <summary>True when today's weekday matches the diced weekly anchor "D".</summary>
    private static bool IsWeeklyDay(PluginConfiguration config, DateTime now)
        => IsWeeklyDaySpec(config.RandomWeeklyTime, now);

    /// <summary>Day-match for the dedicated refresh/oshash anchors.</summary>
    private static bool IsWeeklyDaySpec(string? spec, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return false;
        }

        var parts = spec.Split(' ');
        if (parts.Length != 2 || !int.TryParse(parts[0], out int d) || d < 1 || d > 7)
        {
            return false;
        }

        int todayD = now.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)now.DayOfWeek;
        return todayD == d;
    }

    /// <summary>ISO-8601 week number (1..53) for cadence gating.</summary>
    private static int IsoWeek(DateTime date)
    {
        var cal = System.Globalization.CultureInfo.InvariantCulture.Calendar;
        return cal.GetWeekOfYear(date.Date, System.Globalization.CalendarWeekRule.FirstFourDayWeek, DayOfWeek.Monday);
    }

    /// <summary>RT-06: rhythm → approximate day distance (for "shorter rhythm wins").</summary>
    private static int RhythmDays(UpdateInterval interval) => interval switch
    {
        UpdateInterval.Daily => 1,
        UpdateInterval.TwiceDaily => 0, // twice a day — tightest
        UpdateInterval.TwiceWeekly => 3,
        UpdateInterval.Weekly => 7,
        UpdateInterval.Monthly => 30,
        _ => int.MaxValue // Manual/OnArrival/unknown
    };

    /// <summary>RS-13: mirror pending recovery fires to recovery-fires.json
    /// (UTC ISO-8601, round-trip 'O'); consumed keys are written as null.</summary>
    private void PersistRecoveryFires()
    {
        lock (_fireLock)
        {
            try
            {
                // UP-29: the reason token travels with the moment, so a restart keeps both. Tokens carry
                // no ',' and no ':' — LoadRecoveryFires splits on exactly those.
                // SR-24: two pools per direction (day and hour). Each line carries moment, reason, scope
                // and the VOTE BASIS (the bare deadline without jitter) — without the basis, the roll
                // would be redone after a restart and the vote would lose its reference.
                var payload = string.Format(
                    CultureInfo.InvariantCulture,
                    "{{\"download\":\"{0}\",\"upload\":\"{1}\",\"downloadHour\":\"{2}\",\"uploadHour\":\"{3}\","
                    + "\"downloadWhy\":\"{4}\",\"uploadWhy\":\"{5}\",\"downloadHourWhy\":\"{6}\",\"uploadHourWhy\":\"{7}\","
                    + "\"downloadBase\":\"{8}\",\"uploadBase\":\"{9}\",\"downloadHourBase\":\"{10}\",\"uploadHourBase\":\"{11}\","
                    + "\"downloadSources\":\"{12}\",\"uploadSources\":\"{13}\",\"downloadHourSources\":\"{14}\",\"uploadHourSources\":\"{15}\","
                    + "\"downloadDayCount\":\"{16}\",\"downloadHourCount\":\"{17}\",\"uploadDayCount\":\"{18}\",\"uploadHourCount\":\"{19}\"}}",
                    _recoveryFireDownloadUtc?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                    _recoveryFireUploadUtc?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                    _hourFireDownloadUtc?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                    _hourFireUploadUtc?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                    _recoveryFireDownloadUtc.HasValue ? (_recoveryFireDownloadWhy ?? string.Empty) : string.Empty,
                    _recoveryFireUploadUtc.HasValue ? (_recoveryFireUploadWhy ?? string.Empty) : string.Empty,
                    _hourFireDownloadUtc.HasValue ? (_hourFireDownloadWhy ?? string.Empty) : string.Empty,
                    _hourFireUploadUtc.HasValue ? (_hourFireUploadWhy ?? string.Empty) : string.Empty,
                    _dayBaseDownloadUtc?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                    _dayBaseUploadUtc?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                    _hourBaseDownloadUtc?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                    _hourBaseUploadUtc?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                    // SR-24: the scope survives a restart too — otherwise a restored
                    // fire would fire the whole library again after the start.
                    _recoveryFireDownloadUtc.HasValue ? string.Join("+", _recoveryFireDownloadSources) : string.Empty,
                    _recoveryFireUploadUtc.HasValue ? string.Join("+", _recoveryFireUploadSources) : string.Empty,
                    _hourFireDownloadUtc.HasValue ? string.Join("+", _hourFireDownloadSources) : string.Empty,
                    _hourFireUploadUtc.HasValue ? string.Join("+", _hourFireUploadSources) : string.Empty,
                    // RS-11: the counters survive a restart too, so a restart loop cannot mint fresh fires.
                    _dayFiresDownload.ToString(CultureInfo.InvariantCulture),
                    _hourFiresDownload.ToString(CultureInfo.InvariantCulture),
                    _dayFiresUpload.ToString(CultureInfo.InvariantCulture),
                    _hourFiresUpload.ToString(CultureInfo.InvariantCulture));
                File.WriteAllText(Path.Combine(_configDirectory, RecoveryFile), payload);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[Sub Scribe] Recovery-fire persist failed: {Msg}", ex.Message);
            }
        }
    }

    /// <summary>
    /// RS-13: reload pending recovery fires on startup. Past-due fires stay as-is — CheckAndFire
    /// consumes them on the first tick (immediate fire).
    /// <para>
    /// RS-15: if a stop marker exists for a direction, any fire stored for that direction is
    /// discarded before it reaches the in-memory fields, and the file is rewritten empty so the
    /// next restart does not resurrect it either.
    /// </para>
    /// </summary>
    private void LoadRecoveryFires()
    {
        try
        {
            var file = Path.Combine(_configDirectory, RecoveryFile);
            if (!File.Exists(file))
            {
                return;
            }

            var payload = File.ReadAllText(file);
            bool any = false;
            lock (_fireLock)
            {
                foreach (var part in payload.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = part.Split(':', 2);
                    if (kv.Length != 2)
                    {
                        continue;
                    }

                    var raw = kv[1].Trim().Trim('"', '}');
                    if (string.IsNullOrWhiteSpace(raw))
                    {
                        continue;
                    }

                    // SR-24: the keys are compared EXACTLY. Before, `Contains` decided, and
                    // "downloadHour" contains "download" — the hour fire would have been loaded as a day fire
                    // and the separation of the two pools would be gone again at the first restart.
                    var schluessel = kv[0].Trim().Trim('"');
                    bool stunde = schluessel.Contains("Hour", StringComparison.OrdinalIgnoreCase);
                    bool basis = schluessel.Contains("Base", StringComparison.OrdinalIgnoreCase);
                    bool hoch = schluessel.Contains("upload", StringComparison.OrdinalIgnoreCase);

                    // RS-11: the fire counters travel with the file — digits, not a date.
                    if (schluessel.Contains("Count", StringComparison.OrdinalIgnoreCase))
                    {
                        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var anzahl))
                        {
                            if (hoch)
                            {
                                if (stunde)
                                {
                                    _hourFiresUpload = anzahl;
                                }
                                else
                                {
                                    _dayFiresUpload = anzahl;
                                }
                            }
                            else if (stunde)
                            {
                                _hourFiresDownload = anzahl;
                            }
                            else
                            {
                                _dayFiresDownload = anzahl;
                            }
                        }

                        continue;
                    }

                    if (schluessel.Contains("Why", StringComparison.OrdinalIgnoreCase))
                    {
                        var grund = string.IsNullOrWhiteSpace(raw) ? null : raw;
                        if (stunde && hoch)
                        {
                            _hourFireUploadWhy = grund;
                        }
                        else if (stunde)
                        {
                            _hourFireDownloadWhy = grund;
                        }
                        else if (hoch)
                        {
                            _recoveryFireUploadWhy = grund;
                        }
                        else
                        {
                            _recoveryFireDownloadWhy = grund;
                        }

                        continue;
                    }

                    if (schluessel.Contains("Sources", StringComparison.OrdinalIgnoreCase))
                    {
                        var ziel = stunde
                            ? (hoch ? _hourFireUploadSources : _hourFireDownloadSources)
                            : (hoch ? _recoveryFireUploadSources : _recoveryFireDownloadSources);
                        ziel.Clear();
                        foreach (var name in raw.Split('+', StringSplitOptions.RemoveEmptyEntries))
                        {
                            var sauber = name.Trim();
                            if (sauber.Length > 0)
                            {
                                ziel.Add(sauber);
                            }
                        }

                        continue;
                    }

                    if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when))
                    {
                        var zeit = when.ToUniversalTime();
                        if (basis)
                        {
                            if (stunde && hoch)
                            {
                                _hourBaseUploadUtc = zeit;
                            }
                            else if (stunde)
                            {
                                _hourBaseDownloadUtc = zeit;
                            }
                            else if (hoch)
                            {
                                _dayBaseUploadUtc = zeit;
                            }
                            else
                            {
                                _dayBaseDownloadUtc = zeit;
                            }
                        }
                        else if (stunde && hoch)
                        {
                            _hourFireUploadUtc = zeit;
                        }
                        else if (stunde)
                        {
                            _hourFireDownloadUtc = zeit;
                        }
                        else if (hoch)
                        {
                            _recoveryFireUploadUtc = zeit;
                        }
                        else
                        {
                            _recoveryFireDownloadUtc = zeit;
                        }
                    }
                }

                // RS-15: a stop marker overrides the file. Drop the direction's fires before they
                // become live state, and mirror the cleared state back to disk.
                bool stopDownload = DirectionStopMarkerPresent(DataFolder(), upload: false);
                bool stopUpload = DirectionStopMarkerPresent(DataFolder(), upload: true);
                if (stopDownload)
                {
                    _recoveryFireDownloadUtc = null;
                    _recoveryFireDownloadWhy = null;
                    _recoveryFireDownloadSources.Clear();
                    _hourFireDownloadUtc = null;
                    _hourFireDownloadWhy = null;
                    _hourFireDownloadSources.Clear();
                    _dayBaseDownloadUtc = null;
                    _hourBaseDownloadUtc = null;
                }

                if (stopUpload)
                {
                    _recoveryFireUploadUtc = null;
                    _recoveryFireUploadWhy = null;
                    _recoveryFireUploadSources.Clear();
                    _hourFireUploadUtc = null;
                    _hourFireUploadWhy = null;
                    _hourFireUploadSources.Clear();
                    _dayBaseUploadUtc = null;
                    _hourBaseUploadUtc = null;
                }

                if (stopDownload || stopUpload)
                {
                    PersistRecoveryFires();
                }

                any = _recoveryFireDownloadUtc.HasValue || _recoveryFireUploadUtc.HasValue
                    || _hourFireDownloadUtc.HasValue || _hourFireUploadUtc.HasValue;
            }

            if (any)
            {
                // The four fields are UTC in the file, the rest of this class logs local time
                // ("anchor … local", "-> fire … local"). Printing the raw UTC digits here read
                // like a missed fire: 16:29 in the log was 17:29 local on 29.12.2026.
                LogUtil.Normal(_logger,
                    "[Sub Scribe] Recovery fires restored from disk: download {D} local, upload {U} local, download hour {Dh} local, upload hour {Uh} local (RS-13, SR-24).",
                    RestoreZeit(_recoveryFireDownloadUtc),
                    RestoreZeit(_recoveryFireUploadUtc),
                    RestoreZeit(_hourFireDownloadUtc),
                    RestoreZeit(_hourFireUploadUtc));
            }

            static string RestoreZeit(DateTime? utc)
            {
                if (!utc.HasValue)
                {
                    return "none";
                }

                var wert = utc.Value.Kind == DateTimeKind.Utc
                    ? utc.Value
                    : DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc);
                return TimeZoneInfo.ConvertTimeFromUtc(wert, TimeZoneInfo.Local)
                    .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Sub Scribe] Recovery-fire reload failed: {Msg}", ex.Message);
        }
    }

    /// <summary>(user decision 29.09.2026): mirror the WHOLE scheduler state to
    /// scheduler-state.json. Every dedup test in this class is answered against a RAM
    /// field, so without this a Jellyfin restart re-claims slots that already fired
    /// today and re-runs work that was done: measured on prod 28.09.2026 (OSHash anchor
    /// Sunday 07:46) 23 restarts produced 22 OSHash fires against ONE real anchor fire,
    /// and postprocessing fired 22 times with 20 of them 0-1 s after a restart. The
    /// marker counts the CLAIM, not the outcome — a run that fails after being queued
    /// stays consumed for the day, exactly as it did before.
    /// Written at most once per tick and only when something actually changed.</summary>
    private void PersistSchedulerState()
    {
        try
        {
            var payload = string.Format(
                CultureInfo.InvariantCulture,
                "{{\"refresh\":\"{0}\",\"oshash\":\"{1}\",\"postprocess\":\"{2}\",\"fired\":\"{3}\","
                // UP-27: "postprocessDefer" keeps its field name — it now carries the ARMED moment
                // rather than a lock-busy deferral, so an existing state file keeps working.
                + "\"catchup\":{4},\"refreshDefer\":\"{5}\",\"oshashDefer\":\"{6}\",\"postprocessDefer\":\"{7}\",\"refetchDefer\":\"{8}\","
                // UP-29: the reason tokens travel with their moments, so a restart does not turn a
                // named retry into an anonymous one.
                + "\"refreshWhy\":\"{9}\",\"oshashWhy\":\"{10}\",\"postprocessWhy\":\"{11}\"}}",
                _lastPruneMarker ?? string.Empty,
                _lastOshashMarker ?? string.Empty,
                string.Empty, // UP-27: no postprocessing marker any more — the armed moment decides
                _lastFiredMarker ?? string.Empty,
                _catchUpFired ? "true" : "false",
                _pruneDeferredUntil.ToString("O", CultureInfo.InvariantCulture),
                _oshashDeferredUntil.ToString("O", CultureInfo.InvariantCulture),
                _postprocessArmUtc.ToString("O", CultureInfo.InvariantCulture),
                _refetchDeferredUntil.ToString("O", CultureInfo.InvariantCulture),
                _refreshFireWhy ?? string.Empty,
                _oshashFireWhy ?? string.Empty,
                _postprocessFireWhy ?? string.Empty);
            File.WriteAllText(Path.Combine(_configDirectory, SchedulerStateFile), payload);
            _stateDirty = false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Sub Scribe] Scheduler-state persist failed: {Msg}", ex.Message);
        }
    }

    /// <summary>(user decision 29.09.2026): reload the scheduler state on startup. A
    /// marker restored from disk is already consumed for its day, so the due-test skips
    /// the slot until the next anchor day — which is what stops a restart from replaying
    /// it. A missing or unreadable file simply leaves the fields at their defaults (the
    /// pre-persist behaviour), so a fresh install or a deleted file is never worse.</summary>
    private void LoadSchedulerState()
    {
        try
        {
            var file = Path.Combine(_configDirectory, SchedulerStateFile);
            if (!File.Exists(file))
            {
                return;
            }

            var payload = File.ReadAllText(file);
            // Split on ',' then ':' — the values carry no comma (markers are digits,
            // instants use the round-trip 'O' format, which has no separator conflict).
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var part in payload.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split(':', 2);
                if (kv.Length != 2)
                {
                    continue;
                }

                fields[kv[0].Trim().TrimStart('{').Trim('"')] =
                    kv[1].Trim().Trim('"', '}', ' ');
            }

            if (fields.TryGetValue("refresh", out var r) && !string.IsNullOrWhiteSpace(r))
            {
                _lastPruneMarker = r;
            }

            if (fields.TryGetValue("oshash", out var o) && !string.IsNullOrWhiteSpace(o))
            {
                _lastOshashMarker = o;
            }

            if (fields.TryGetValue("fired", out var f) && !string.IsNullOrWhiteSpace(f))
            {
                _lastFiredMarker = f;
            }

            if (fields.TryGetValue("catchup", out var c)
                && bool.TryParse(c, out var catchUp))
            {
                _catchUpFired = catchUp;
            }

            _pruneDeferredUntil = ParseInstant(fields, "refreshDefer");
            _oshashDeferredUntil = ParseInstant(fields, "oshashDefer");
            // UP-27: the armed moment survives a restart — an upload run that finished before the
            // restart still gets its postprocessing.
            var armed = ParseInstant(fields, "postprocessDefer");
            _postprocessArmUtc = armed == DateTime.MinValue ? DateTime.MinValue : AnchorJobGate.NormalizeDeadline(armed);
            _refetchDeferredUntil = ParseInstant(fields, "refetchDefer");
            // UP-29: a token without its moment would be a stray note — take it only when the moment
            // came back too, and drop it when the file has none (older state file).
            _refreshFireWhy = _pruneDeferredUntil == DateTime.MinValue ? null : ParseToken(fields, "refreshWhy");
            _oshashFireWhy = _oshashDeferredUntil == DateTime.MinValue ? null : ParseToken(fields, "oshashWhy");
            _postprocessFireWhy = _postprocessArmUtc == DateTime.MinValue ? null : ParseToken(fields, "postprocessWhy");

            LogUtil.Normal(_logger,
                "[Sub Scribe] Scheduler state restored from disk: refresh {Refresh}, oshash {Oshash}, postprocessing armed for {Pp}, refetch slot {Fired}, catch-up {CatchUp}.",
                _lastPruneMarker ?? "-",
                _lastOshashMarker ?? "-",
                _postprocessArmUtc == DateTime.MinValue ? "-" : _postprocessArmUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                _lastFiredMarker ?? "-",
                _catchUpFired);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Sub Scribe] Scheduler-state reload failed: {Msg}", ex.Message);
        }
    }

    /// <summary>
    /// UP-29: reads one reason token. Kept separate from <see cref="ParseInstant"/> because a token is
    /// text: parsing it as a date would fail and quietly leave the field empty.
    /// </summary>
    /// <param name="fields">The parsed state file.</param>
    /// <param name="key">The field name.</param>
    /// <returns>The token, or null when absent or blank.</returns>
    private static string? ParseToken(Dictionary<string, string> fields, string key)
        => fields.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw) ? raw : null;

    /// <summary>Reads one UTC instant written in round-trip format; MinValue when absent
    /// or unparseable, which is the "no deferral pending" value the due-tests expect.</summary>
    private static DateTime ParseInstant(Dictionary<string, string> fields, string key)
    {
        if (fields.TryGetValue(key, out var raw)
            && DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when))
        {
            // ST-01: a state file written before the fix carries LOCAL deadlines next to UTC ones, and
            // DateTime comparisons ignore Kind — normalise so the mixed clock cannot survive an upgrade.
            return AnchorJobGate.NormalizeDeadline(when);
        }

        return DateTime.MinValue;
    }

    public void Dispose()
    {
        Instance = null;
        _cts.Cancel();
        _cts.Dispose();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
        }
    }
}