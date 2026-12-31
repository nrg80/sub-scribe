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
// Event dispatcher (RT-05, user decision 12.09.2026): thin coordinator. Owns
// the event sources (library changes via debounce, refetch tick, quota recovery
// fire) and the run sequence (seed → download → upload → reseed). The workers
// (seeder, pipelines) know nothing about each other.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Pipeline;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.ScheduledTasks;

/// <summary>
/// (user decision 14.09.2026): the EXECUTION engine ("EventTrigger").
/// Three event sources feed one cycle machine:
///   1. Library change (ItemAdded) → on-arrival gates (RT-06) → arrival debounce (RT-02)
///      (NOT reset by further events, user decision 12.09.2026) → cycle scoped
///      to the directions that want on-arrival.
///   2. Refetch tick (from the scheduler coordinator / scheduled tasks) → cycle.
///   3. Quota recovery fire → cycle (seed finds nothing → cheap no-op).
/// Cycle = seed → downloader → uploader (sequenced per direction, user decision
/// 13.09.2026) → new material during cycle? → repeat, else done.
/// The WHEN belongs to the scheduler (ScribeSchedulerCoordinator): it
/// owns due times, the lock probe and the spacing deferral; this class only
/// decides HOW a run executes once triggered.
/// </summary>
public sealed class ScribeEventDispatcher : IDisposable
{
    /// <summary>The process-wide instance (static access for task entry points).</summary>
    public static ScribeEventDispatcher? Instance { get; private set; }

    private const string QueueFileName = "cycle-queues.json";
    private const int MaxRetries = 3;

    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly ScribeSeeder _seeder;

    // Debounce timer (event path). First event arms it — further events do NOT
    // reset the countdown (user decision 12.09.2026).
    private Timer? _debounceTimer;
    private bool _timerArmed;

    // RS-11-Nachtrag: the moment the on-arrival debounce will fire. Set when the timer is armed,
    // cleared when it fires, is discarded or the dispatcher is disposed. A stale value must never
    // be reported as pending.
    private DateTime? _arrivalDueUtc;

    // UP-29 (operator order 05.11.2026): a seed that meets a running library scan waits instead of
    // scanning. One-shot timer — a second trigger simply moves the retry further out.
    private readonly object _lock = new();

    // RT-05 (user decision 12.09.2026): event-scoped seeding — the dispatcher
    // remembers the library of the changed item; the event seed scans ONLY that
    // library. Null = seed everything (refetch/recovery path).
    private System.Collections.Generic.HashSet<string>? _eventLibraries; // targeted set: grows per event, capped

    // Fix 13.09.2026: items from events, resolved to libraries at TIMER FIRE
    // (ItemAdded fires before JF links the item to its virtual folder).
    // QA-05: a list of BaseItem objects once stood here. A BaseItem is the heaviest
    // object in the process (paths, metadata, provider references, image reference); on a
    // library refresh hundreds of them accumulated and stayed alive until the debounce.
    // Now only the identifier is stored; the run fetches the object back once when it
    // needs the library name. See _pendingEventIds.

    // RT-02 (28.09.2026, user decision): the ids of everything that arrived inside
    // the current debounce window. The event cycle is scoped to exactly these items
    // ("restrict to the arrivals only"); a full-library pass stays with the
    // schedule and the manual button.
    private System.Collections.Generic.HashSet<string>? _pendingEventIds;

    // (19.09.2026): arrivals DURING an active cycle. They must not be
    // Dropped — the running cycle's later rounds rely only on the
    // DateCreated/DateModified pre-check, and a fresh import whose media probe
    // completes shortly after its DB write carries a DateCreated OLDER than the
    // last scan stamp → the pre-check skips and the item is never seeded.
    private System.Collections.Generic.List<string>? _pendingDuringCycleIds;

    // One cycle at a time. Workers report per-item outcomes back into the queues.
    private bool _cycleActive;

    /// <summary>Direction filter for a cycle/seed pass (user decision 13.09.2026:
    /// scheduled/manual upload fires seed+run ONLY upload, download fires ONLY
    /// download — the unified event path keeps Both).</summary>
    public enum CycleDirection { Both, UploadOnly, DownloadOnly }

    /// <summary>Direction requested by a trigger that arrived while a cycle was
    /// already running — merged into the running cycle (latch, never shrinks).</summary>
    private volatile CycleDirection _pendingDirection = CycleDirection.Both;
    private CycleDirection _eventDirection = CycleDirection.Both; // Direction requested by the armed event debounce

    // ── Queues (owned here, persisted) ──────────────────────────────────────
    // RT-11: the seeder decides WHAT is to be done and hands it over in the item. The pipelines
    // carry that order out rather than re-deriving it.
    private List<QueueItem> _uploadQueue = new();

    /// <summary>
    /// QA-04: which source queued which item. Empty means "not known" — then the
    /// pipeline asks all enabled sources, as before.
    /// </summary>
    private Dictionary<Configuration.SubtitleProvider, HashSet<string>> _uploadBySource = new();
    // RT-11: the download side reads its languages from the item and does not answer again.
    private List<QueueItem> _downloadQueue = new();

    // Fix 13.09.2026 (user decision "kein Re-Extrakt-Loop"): item IDs whose
    // uploads/downloads permanently failed (purged after MaxRetries) — the
    // seeder skips these forever. Tombstones in the queue files are not enough
    // since Done/Purged leave the queue immediately (12.09.2026 decision).
    private HashSet<string> _purgedIds = new(System.StringComparer.OrdinalIgnoreCase);
    private bool _purgedDirty;
    private volatile bool _runActive;

    // SR-24: the scope of the next fetch — set only by the recovery fire and consumed after the run.
    // Empty/null means "all engines" and is the normal case.
    private System.Collections.Generic.IReadOnlyCollection<string>? _sourceScope;

    // RS-11: true while the current cycle is a regular run that must reset the recovery-fire
    // counters. Decided in TriggerCycle from the reason and the SR-24 source scope; cleared in
    // RunCycleAsync's finally so the flag lives only for this cycle.
    private volatile bool _runResetsCounters;

    /// <summary>
    /// SR-24: true while an arrival cycle is running. The coordinator then leaves an already
    /// placed recovery fire unchanged (a pending recovery stays untouched by the
    /// arrival) — otherwise the run would re-roll the same reset with fresh jitter.
    /// </summary>
    public static volatile bool ArrivalCycleActive;

    private volatile bool _upQuotaStopped;   // Direction hit quota/rate limit in THIS cycle
    private volatile bool _downQuotaStopped; // → drain loop must not re-seed/re-run that direction

    // UP-25 (02.10.2026): the dry-run state of the direction currently running. The per-item
    // outcome handler (OnItemResult / ApplyOutcomeUpload) fires DURING the pipeline and used to
    // mark items `Done` for a run that only described them. The run's own summary is not available
    // yet at that moment, so the flag is set before the pipeline starts and cleared in `finally`.
    /// <summary>
    /// UP-25: ", dry" when either direction is in dry mode, empty otherwise — appended to the cycle
    /// lines so a log reader never has to guess whether the numbers describe real work.
    /// </summary>
    private static string DrySuffix()
    {
        try
        {
            var c = Plugin.Instance?.Configuration;
            if (c != null && (c.DryRun || c.DownloadDryRun))
            {
                return ", dry";
            }
        }
        catch (Exception)
        {
            // A log suffix must never be the reason a cycle fails.
        }

        return string.Empty;
    }

    private volatile bool _upInFlightDryRun;
    private volatile bool _downInFlightDryRun;

    // Fate of each direction in the cycle that just ended, so the waiting download/upload task can
    // report what happened to ITS direction instead of a blanket "ok". Live 30.09.2026 18:51: the
    // download direction was stopped by the daily quota (429) after 2 of 1144 items and the GUI
    // still read "ok". Null = nothing to report, the seeder's row decides.
    private volatile string? _dirOutcomeUp;
    private volatile string? _dirOutcomeDown;
    private volatile string? _dirDetailUp;
    private volatile string? _dirDetailDown;

    // The seeder's fate in THIS cycle, in memory. The database row alone is not enough: a cycle
    // that only ran a pre-check skip leaves the previous cycle's row untouched, so reading it would
    // report a stale fate (a leftover "deferred" would paint a clean cycle yellow).
    private volatile string? _seederOutcome;
    private volatile string? _seederDetail;
    private volatile int _lastSeedNewItems;  // Items the last seed ADDED (new material)

    // LG-05: media files whose language codes a scan WROTE and that no run has reported yet.
    // Accumulated across scans and consumed ONCE by the statistics writer. Both halves matter: the
    // allocation pass is direction-independent (it sits before the direction checks and edits each
    // file once, and the second scan of a cycle finds the tags already on disk), so a cycle that
    // seeds both directions produces the count only on its first scan — but a scan whose direction
    // then ends WITHOUT a run (no arrivals, empty queue) would lose its number if this were
    // assigned rather than added.
    private int _pendingLanguageCodesAllocated;
    // Rev.3: the ITEM IDS the last seed added (per direction) — the
    // final sweep run processes ONLY these, never the retry-queued leftovers
    // of the earlier run in the same cycle.
    private readonly System.Collections.Generic.HashSet<string> _lastSeedNewIdsUp = new(System.StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Generic.HashSet<string> _lastSeedNewIdsDown = new(System.StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource _cts = new();
    // UP-31 (15.09.2026, user decision): the Jellyfin stop button must abort the
    // CURRENT run — not just detach from it. _stopCts is cancelled by
    // RequestUserStop(); the pipelines receive a token linked against it and
    // their loops abort like a quota stop (remaining items stay due).
    private CancellationTokenSource _stopCts = new();
    private volatile bool _userStopActive;

    // (15.09.2026): start time of the last REAL seed scan. Seed rounds
    // 2..n compare the library's newest item change (JF DB) against this; no
    // change since → skip the expensive scan. Persisted so a restart keeps the
    // fast path (round 1 / first post-restart seed always scans anyway).
    // Rev.2 (15.09.2026, mid-scan-arrival test): TWO stamps, one per
    // direction. A direction-scoped scan (UploadOnly/DownloadOnly in loop
    // rounds) only moves ITS stamp — otherwise a download-side scan would
    // burn the upload side's pre-check while the upload seed never saw the
    // new item (missed arrivals until the next anchor).
    private DateTime _lastScanStampUpUtc = DateTime.MinValue;
    private DateTime _lastScanStampDownUtc = DateTime.MinValue;
    private const string SeedStampFileName = "seed-scan-stamp.txt";

    private static readonly JsonSerializerOptions s_jsonOptions = new() { WriteIndented = true };

    private string QueuePath => Path.Combine(Plugin.Instance!.DataFolderPath, QueueFileName);
    private string PurgedPath => Path.Combine(Plugin.Instance!.DataFolderPath, "purged-items.json");
    private readonly LibraryIdsWorker _libraryIdsWorker;

    /// <summary>Initializes the dispatcher (DI singleton — eager resolution via task ctors).</summary>
    public ScribeEventDispatcher(ILibraryManager libraryManager, IProviderManager providerManager, IFileSystem fileSystem, IMediaSourceManager mediaSourceManager, ILoggerFactory loggerFactory, TmdbImdbResolver tmdb)
    {
        _libraryManager = libraryManager;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _mediaSourceManager = mediaSourceManager;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger("Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeEventDispatcher");
        _seeder = new ScribeSeeder(libraryManager, mediaSourceManager, loggerFactory, tmdb);
        _libraryIdsWorker = new LibraryIdsWorker(libraryManager, tmdb, loggerFactory);
        _libraryManager.ItemAdded += OnItemAdded;
        LoadQueues();
        Instance = this;
        // SR-27: a fresh dispatcher means the host is up again — release the scan brake a previous
        // shutdown may have set.
        ScribeScanStop.Reset();
        LogUtil.Normal(_logger, "[Sub Scribe-Dispatch] Active."); // No queue counts
    }

    /// <summary>Library (collection) name of an item, preferring the SELECTED library.</summary>
    private string? ResolveLibraryName(MediaBrowser.Controller.Entities.BaseItem item)
    {
        // Fix 13.09.2026 (user report "library unknown — full scan"): the old
        // parent-walk failed on JF 10.11 — libraries are plain Folders there,
        // freshly-added items have no parent chain yet, and GetItemById(root)
        // can return null. GetCollectionFolders is the canonical API: it maps
        // the item to its virtual (library) folder(s) directly.
        //
        // RT-03 (24.09.2026): with NESTED libraries GetCollectionFolders
        // returns the OUTER name (the inner library owns no items — JF logs
        // "Found duplicate path"), so resolving through the selected scope
        // first keeps the event path targeted on the selected subtree instead
        // of widening it to the outer library.
        try
        {
            var selected = LibraryScope.Create(
                _libraryManager,
                Plugin.Instance?.Configuration.SelectedLibraries,
                _logger);
            var viaScope = selected.ResolveSelectedName(item);
            if (viaScope != null)
            {
                return viaScope;
            }

            var folders = _libraryManager.GetCollectionFolders(item);
            var first = folders.FirstOrDefault();
            return first?.Name;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Sub Scribe-Dispatch] ResolveLibraryName failed for {Name}: {Msg}", item?.Name ?? "?", ex.Message);
            return null;
        }
    }

    /// <summary>Debounce window (minutes, config-driven, default 3).</summary>
    private static TimeSpan DebounceWindow => TimeSpan.FromMinutes(
        Plugin.Instance?.Configuration.ArrivalDebounceMinutes is int m && m > 0 ? Math.Clamp(m, 1, 120) : 3);

    // ────────────────────────────────────────────────────────────────────────
    //  EVENT SOURCE 1: library changes
    // ────────────────────────────────────────────────────────────────────────

    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        var plugin = Plugin.Instance;
        var config = plugin?.Configuration;
        if (config == null)
        {
            return;
        }

        if (e.Item is not (Movie or Episode))
        {
            return;
        }

        if (config.SelectedLibraries.Count == 0)
        {
            return;
        }

        // RT-06 arrival gates (restored 14.09.2026): events only start a
        // cycle when the direction actually wants on-arrival. If only ONE
        // direction listens, the cycle is scoped to that direction; the other
        // direction still gets its regular anchor runs.
        bool upArr = config.AnyUploadEnabled && config.UploadOnArrival;
        bool downArr = config.AnyDownloadEnabled && config.DownloadOnArrival;
        if (!upArr && !downArr)
        {
            LogUtil.PerItem(Plugin.Instance?.Configuration.LogMode ?? LogLevelMode.Normal, _logger,"[Sub Scribe-Dispatch] Event ignored — on-arrival disabled for both directions: {Name}", e.Item.Name);
            return;
        }

        lock (_lock)
        {
            if (_cycleActive)
            {
                // (19.09.2026): remember the item — the final seed sweep
                // ("catch it") never existed as a collector; the follow-up rounds'
                // Pre-check misses imports whose probe finishes after the
                // last scan stamp (DateCreated < stamp). Force one extra scan.
                lock (_lock)
                {
                    _pendingDuringCycleIds ??= new System.Collections.Generic.List<string>();
                    _pendingDuringCycleIds.Add(e.Item.Id.ToString());
                }
                LogUtil.PerItem(Plugin.Instance?.Configuration.LogMode ?? LogLevelMode.Normal, _logger,"[Sub Scribe-Dispatch] Event during cycle — next seed round will include it: {Name}", e.Item.Name);
                return;
            }

            if (_timerArmed)
            {
                // RT-05 + RT-02: further events do NOT reset the timer — but they
                // DO join the id collector, so the window's single cycle covers every
                // arrival in it. Dropping them would lose arrivals now that the run
                // is scoped to the collected ids.
                _pendingEventIds ??= new System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
                _pendingEventIds.Add(e.Item.Id.ToString());
                LogUtil.PerItem(Plugin.Instance?.Configuration.LogMode ?? LogLevelMode.Normal, _logger,"[Sub Scribe-Dispatch] Event during debounce (timer not reset, joined): {Name}", e.Item.Name);
                return;
            }

            _eventDirection = upArr && downArr ? CycleDirection.Both : upArr ? CycleDirection.UploadOnly : CycleDirection.DownloadOnly;
            _timerArmed = true;
            _arrivalDueUtc = DateTime.UtcNow + DebounceWindow;
        }

        // RT-05: remember the CHANGED ITEMS (not libraries — Fix 13.09.2026:
        // at ItemAdded time JF has not linked the item to its virtual folder
        // yet, so ResolveLibraryName here always returned null → "unknown —
        // full scan". The library names are resolved at timer fire, 5 min
        // later, when the import is complete).
        lock (_lock)
        {
            _pendingEventIds ??= new System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            _pendingEventIds.Add(e.Item.Id.ToString());
        }

        LogUtil.PerItem(Plugin.Instance?.Configuration.LogMode ?? LogLevelMode.Normal, _logger,"[Sub Scribe-Dispatch] Event: {Name} — cycle in {Min} min.", e.Item.Name, DebounceWindow.TotalMinutes);
        _debounceTimer ??= new Timer(_ => _ = TimerFiredAsync(), null, Timeout.Infinite, Timeout.Infinite);
        _debounceTimer.Change(DebounceWindow, Timeout.InfiniteTimeSpan);
    }

    private async Task TimerFiredAsync()
    {
        System.Collections.Generic.HashSet<string>? pending;
        lock (_lock)
        {
            _timerArmed = false;
            _arrivalDueUtc = null;
            if (_cycleActive)
            {
                // RT-02: a cycle is running, so this window cannot start its own.
                // Hand its items to the during-cycle collector — the running cycle's
                // follow-up picks them up. Dropping them here would lose arrivals
                // now that the follow-up is scoped to exactly that collector.
                if (_pendingEventIds is { Count: > 0 })
                {
                    _pendingDuringCycleIds ??= new System.Collections.Generic.List<string>();
                    foreach (var id in _pendingEventIds)
                    {
                        if (!_pendingDuringCycleIds.Contains(id))
                        {
                            _pendingDuringCycleIds.Add(id);
                        }
                    }

                    LogUtil.Normal(_logger, "[Sub Scribe-Dispatch] debounce fired during a running cycle — {N} arrival(s) handed to the follow-up.", _pendingEventIds.Count);
                }

                _pendingEventIds = null;
                _eventLibraries = null;
                return;
            }

            _cycleActive = true;
            // Fix 13.09.2026: resolve library names NOW (import complete) — at
            // ItemAdded time the virtual-folder link does not exist yet.
            //
            // UP-34 (finding 11.12.2026): the identifiers stay in the field. Until 12.4.2.88 they
            // were cleared here, and `PrepareCycleState` reads exactly this field — the run saw null
            // arrivals and aborted with "no arrivals collected". The field is now consumed only there
            // where the run reads it.
            pending = _pendingEventIds;
            _eventLibraries = null;
        }

        var eventDirection = _eventDirection; // Direction latched when the debounce was armed

        if (pending != null)
        {
            // QA-05: the identifier becomes an object ONCE, only to read the library name — after that
            // the reference drops away again. Before, it hung in a list until the end of the window.
            foreach (var id in pending)
            {
                MediaBrowser.Controller.Entities.BaseItem? item = null;
                if (Guid.TryParse(id, out Guid itemId))
                {
                    try
                    {
                        item = _libraryManager.GetItemById(itemId);
                    }
                    catch (Exception ex)
                    {
                        LogUtil.Detail(Plugin.Instance?.Configuration.LogMode ?? LogLevelMode.Normal, _logger, "[Sub Scribe-Dispatch] Event item {Id} not readable: {Msg}", id, ex.Message);
                    }
                }

                var libName = item is null ? null : ResolveLibraryName(item);
                if (libName == null)
                {
                    _logger.LogWarning("[Sub Scribe-Dispatch] Library unresolvable for {Name} — full scan.", item?.Name ?? id);
                    lock (_lock)
                    {
                        _eventLibraries = null;
                        break;
                    }
                }

                lock (_lock)
                {
                    _eventLibraries ??= new System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
                    _eventLibraries.Add(libName);
                }
            }

            LogUtil.PerItem(Plugin.Instance?.Configuration.LogMode ?? LogLevelMode.Normal, _logger,"[Sub Scribe-Dispatch] Event libraries: {Libs}", _eventLibraries == null ? "unknown — full scan" : string.Join(", ", _eventLibraries));
        }

        try
        {
            await RunCycleAsync("event", eventDirection).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            MarkCycleFailure(string.Empty);
        }
        finally
        {
            lock (_lock)
            {
                _cycleActive = false;
            }
            Fm152cFollowUpIfPending();
        }
    }

    /// <summary>
    /// RS-11-Nachtrag: exposes the pending on-arrival fire, if any. Only armed timers with a future
    /// due time count; the direction is taken from the direction latched when the debounce was armed.
    /// </summary>
    /// <returns>Download flag, upload flag and the due time (UTC).</returns>
    public (bool Download, bool Upload, DateTime? Due) GetArrivalFire()
    {
        if (!_timerArmed || _arrivalDueUtc == null || _arrivalDueUtc.Value <= DateTime.UtcNow)
        {
            return (false, false, null);
        }

        bool download = _eventDirection == CycleDirection.Both || _eventDirection == CycleDirection.DownloadOnly;
        bool upload = _eventDirection == CycleDirection.Both || _eventDirection == CycleDirection.UploadOnly;
        return (download, upload, _arrivalDueUtc);
    }

    /// <summary>(19.09.2026): if during-cycle arrivals were collected but
    /// the cycle ended before any forced seed consumed them (late arrival after
    /// the last follow-up round), kick a follow-up cycle so the forced scan
    /// actually runs. 90 s delay: the media probe usually needs a moment.</summary>
    private void Fm152cFollowUpIfPending()
    {
        bool hasPending;
        lock (_lock)
        {
            hasPending = (_pendingDuringCycleIds?.Count ?? 0) > 0;
        }
        if (!hasPending)
        {
            return;
        }
        // (19.09.2026, user "if the tickbox is set"): the follow-up run
        // is a 2..n round — only kick it when at least one direction still has
        // follow-up rounds enabled. Both off → next scheduled cycle catches up.
        var cfgFm152c = Plugin.Instance?.Configuration;
        if (cfgFm152c?.FollowUpRoundsDownload == false && cfgFm152c?.FollowUpRoundsUpload == false)
        {
            return;
        }
        // SR-24 (operator instruction 02.12.2026: "They simply run when the lock is free, otherwise delayed by
        // job spacing"): the follow-up waits JobSpacingMinutes, not 90 seconds — the same spacing that
        // every other deferred run gets.
        var followUpDelay = Math.Clamp(Plugin.Instance?.Configuration.JobSpacingMinutes ?? 15, 5, 120);
        LogUtil.Normal(_logger, "[Sub Scribe-Dispatch] during-cycle arrivals still pending at cycle end — follow-up cycle in {Min} min (JobSpacing, SR-24).", followUpDelay);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(followUpDelay), _cts.Token).ConfigureAwait(false);
                TriggerCycle("arrival-followup"); // DirectionOf default → Both
            }
            catch (OperationCanceledException)
            {
                // Dispatcher shut down before the 90 s delay finished — expected, no action needed.
            }
            catch (Exception ex)
            {
                // Exception is swallowed: no log message, the cycle state is already recorded elsewhere.
            }
        }, _cts.Token);
    }

    // ────────────────────────────────────────────────────────────────────────
    //  EVENT SOURCE 2+3: refetch tick / quota recovery (fire-and-forget)
    // ────────────────────────────────────────────────────────────────────────

    /// <summary>Direction implied by a trigger reason (user decision 13.09.2026):
    /// the upload task seeds+runs upload only, the download task download only,
    /// everything else (event, recovery) both.</summary>
    private static CycleDirection DirectionOf(string reason) => reason switch
    {
        "scheduled-upload" => CycleDirection.UploadOnly,
        "scheduled-download" => CycleDirection.DownloadOnly,
        "arrival-upload" => CycleDirection.UploadOnly, // Arrival watcher hands over
        "arrival-download" => CycleDirection.DownloadOnly,
        // RS-22: the manual run from the UI ("Run download now") has its own reason. It
        // passes no pre-check of the schedule — it only signifies the direction.
        "manual-upload" => CycleDirection.UploadOnly,
        "manual-download" => CycleDirection.DownloadOnly,
        _ => CycleDirection.Both
    };

    /// <summary>
    /// RT-02 (28.09.2026, user decision "full run only in the schedule or the manual
    /// button"): true when the trigger must work ONLY the collected arrivals instead of
    /// scanning the whole selection — the event debounce and its follow-up. Scheduled,
    /// manual and recovery triggers return false and keep full coverage.
    /// </summary>
    /// <param name="reason">Cycle trigger reason.</param>
    /// <returns>True for the on-arrival path.</returns>
    private static bool IsArrivalTrigger(string reason)
        => reason is "event" or "arrival-followup";

    /// <summary>
    /// RT-02 ("no hit, no run"): an arrival-scoped round starts no run when
    /// its own arrivals queued nothing. A non-scoped round (schedule/manual) always
    /// proceeds. Extracted so the rule is testable without the Jellyfin host.
    /// </summary>
    /// <param name="scopedOnly">True for an arrival-scoped round.</param>
    /// <param name="freshCount">Items the seed just added for this direction.</param>
    /// <returns>True when the run must be skipped.</returns>
    public static bool ShouldSkipRunForArrivalScope(bool scopedOnly, int freshCount)
        => scopedOnly && freshCount == 0;

    /// <summary>
    /// RT-02: true when an arrival cycle has nothing to work and must end without
    /// widening to a full scan. Schedule and manual runs are never empty (they carry
    /// no item scope at all, so they always proceed).
    /// </summary>
    /// <param name="isArrivalTrigger">True for the event/follow-up triggers.</param>
    /// <param name="collectedCount">Number of collected arrival ids.</param>
    /// <returns>True when the cycle must end immediately.</returns>
    public static bool ArrivalCycleHasNothingToDo(bool isArrivalTrigger, int collectedCount)
        => isArrivalTrigger && collectedCount == 0;

    /// <summary>Fired by scheduled tasks and recovery fires. Returns true when the
    /// request STARTED a fresh cycle; false when a cycle is already running — the
    /// trigger is then RESCHEDULED by JobSpacingMinutes (user decision 25.09.2026:
    /// no merge, a running cycle is never widened) and the caller can finish.</summary>
    private volatile TaskCompletionSource<bool>? _cycleDone; // Task-visible completion

    /// <summary>
    /// Awaits the END of the cycle that a TriggerCycle call started (or
    /// the one currently running). Returns false when nothing is/was running or
    /// on timeout/cancel — the caller (scheduled task) can then finish, and
    /// Jellyfin's "task completed" line lands after the real work, not before.
    /// </summary>
    public async Task<bool> WaitForCycleAsync(TimeSpan timeout, CancellationToken ct)
    {
        TaskCompletionSource<bool>? tcs;
        lock (_lock)
        {
            if (!_cycleActive)
            {
                return false;
            }
            tcs = _cycleDone ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout, ct)).ConfigureAwait(false);
        return done == tcs.Task;
    }

    /// <param name="onlySources">
    /// SR-24: the scope of a recovery fire — the fetch asks only these sources. Empty means
    /// "no restriction" and is the normal case.
    /// </param>
    public bool TriggerCycle(string reason, System.Collections.Generic.IReadOnlyCollection<string>? onlySources = null)
    {
        var dir = DirectionOf(reason);
        if (onlySources is { Count: > 0 })
        {
            _sourceScope = onlySources;
        }

        lock (_lock)
        {
            if (_cycleActive)
            {
                // (user decision 25.09.2026, "no merge, reschedule with spacing"):
                // a running cycle is NEVER widened and the trigger is NEVER merged
                // into it. The other direction wants its own run — push it forward by
                // JobSpacingMinutes via the coordinator's one-shot fire, which re-checks
                // the global run lock when it comes due and defers again if still busy.
                var spacing = Math.Clamp(Plugin.Instance?.Configuration.JobSpacingMinutes ?? 15, 5, 120);
                var fireAt = DateTime.UtcNow.AddMinutes(spacing);
                bool accepted = true;
                if (dir != CycleDirection.DownloadOnly)
                {
                    accepted &= ScribeSchedulerCoordinator.Instance?.ScheduleRecoveryFireAt(upload: true, fireAt) ?? false;
                }

                if (dir != CycleDirection.UploadOnly)
                {
                    accepted &= ScribeSchedulerCoordinator.Instance?.ScheduleRecoveryFireAt(upload: false, fireAt) ?? false;
                }

                if (accepted)
                {
                    _logger.LogWarning(
                        // RS-14: a running cycle is never widened; the overlap is answered by a reschedule.
                        "[Sub Scribe-Dispatch] {Reason} rescheduled +{Spacing} min — cycle already running (dir {Running}, requested {Requested}).",
                        reason, spacing, _pendingDirection, dir);
                }
                else
                {
                    _logger.LogWarning(
                        "[Sub Scribe-Dispatch] {Reason} NOT rescheduled — reschedule limit reached for today; "
                        + "the budget resets at the next UTC day roll-over (00:00 UTC) (dir {Running}, requested {Requested}).",
                        reason, _pendingDirection, dir);
                }

                return false;
            }

            _cycleActive = true;
            _pendingDirection = dir; // fresh cycle: latch starts at the trigger's direction
        }

        // RS-11: a regular run resets the recovery-fire counters. Regular = manual start, or a
        // scheduled start without an SR-24 source scope (empty/null). A scheduled start that
        // carries a scope is a recovery fire and must NOT reset; arrivals never reset.
        _runResetsCounters = reason is "manual-download" or "manual-upload"
            || (reason is "scheduled-download" or "scheduled-upload" && (onlySources?.Count ?? 0) == 0);

        _ = Task.Run(async () =>
        {
            try
            {
                await RunCycleAsync(reason, dir).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                MarkCycleFailure(string.Empty);
            }
            finally
            {
                lock (_lock)
                {
                    _cycleActive = false;
                    _cycleDone?.TrySetResult(true);
                    _cycleDone = null;
                }
                Fm152cFollowUpIfPending();
            }
        }, _cts.Token);
        return true;
    }

    // ────────────────────────────────────────────────────────────────────────
    //  CYCLE: seed → download → upload → reseed → repeat|complete
    // ────────────────────────────────────────────────────────────────────────

        /// <summary>
    /// Cycle orchestrator: seed → run rounds until no new material appears.
    /// </summary>
    private async Task RunCycleAsync(string trigger, CycleDirection initialDirection)
    {
        var (dir, onlyLibs, onlyItems) = PrepareCycleState(trigger, initialDirection);

        // RT-02: scheduled, manual and recovery runs keep full coverage; only the
        // arrival path is narrowed to the collected items.
        if (IsArrivalTrigger(trigger))
        {
            // Guard: an arrival cycle must NEVER widen to a full scan. The follow-up
            // trigger fires 90 s after the cycle that drained the collector — if
            // nothing new arrived in the meantime, there is nothing to do and the
            // full-coverage path stays reserved for schedule/manual.
            if (ArrivalCycleHasNothingToDo(true, onlyItems?.Count ?? 0))
            {
                LogUtil.Normal(_logger, "[Sub Scribe-Dispatch] {Trigger}: no arrivals collected — no run.", trigger);
                return;
            }
        }
        else
        {
            onlyItems = null;
        }

        // An ARRIVAL cycle has no waiting scheduled task to write the direction rows: Download and
        // Upload were only ever recorded by ScribeDownloadTask/ScribeUploadTask, and an event never
        // goes through them. Observed live 03.10.2026: two real arrival cycles ran (Ted Lasso 06:40,
        // Dark Matter 09:45), both directions did their work, yet the GUI kept showing the previous
        // scheduled run — only the Seeder row moved. The dispatcher therefore records those two rows
        // itself, but ONLY for the arrival triggers: on a scheduled or manual run the waiting task
        // owns them, and two writers on one row would fight.
        //
        // Operator order 08.10.2026 ("seeder gets blue only, download only download, upload only
        // upload — as it is successive"): the rows are NOT marked running here any more. This call
        // sat at the CYCLE's start, so both directions lit blue while the seeder was still scanning —
        // measured on prod, Seeder 19:12:52 and Upload 19:12:52 from one and the same cycle, two lit
        // lamps for one worker. Each direction now marks itself when its own run begins.
        // SR-24: the arrival run announces itself — the coordinator leaves a placed fire standing.
        ArrivalCycleActive = IsArrivalTrigger(trigger);

        try
        {
            await RunCycleBodyAsync(trigger, dir, onlyLibs, onlyItems).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Before the rows are written, so a failure is RED rather than green. The outer caller
            // calls this again — it fills only the fates that are still null, so that is a no-op.
            MarkCycleFailure(string.Empty);
            throw;
        }
        finally
        {
            ArrivalCycleActive = false; // SR-24
            _runResetsCounters = false; // RS-11: the reset flag lives only for this cycle
            if (IsArrivalTrigger(trigger))
            {
                RecordArrivalDirectionFinish(dir);
            }
        }
    }

    /// <summary>
    /// The cycle's work: seed and run each direction, then the follow-up rounds.
    /// <para>
    /// Split out of <see cref="RunCycleAsync"/> so the arrival rows can be written in a
    /// <c>finally</c>. Every exit — an early return while the seed lock is busy just as much as an
    /// exception out of the pipeline — then leaves a finished row instead of one stuck on "run".
    /// </para>
    /// </summary>
    /// <param name="trigger">Cycle trigger reason.</param>
    /// <param name="dir">Direction this cycle works.</param>
    /// <param name="onlyLibs">Libraries the event arrived in, or null for a full scan.</param>
    /// <param name="onlyItems">Item ids the event collected, or null for full coverage.</param>
    private async Task RunCycleBodyAsync(string trigger, CycleDirection dir, System.Collections.Generic.ISet<string>? onlyLibs, System.Collections.Generic.ISet<string>? onlyItems)
    {
        // Rev.3: clear stale stop markers at cycle start so a leftover marker
        // from a previous crashed/restarted run cannot abort this cycle before it begins.
        Pipeline.PipelineStopSignal.ClearStaleMarkers(Plugin.Instance?.DataFolderPath ?? string.Empty);

        var configForCycle = Plugin.Instance!.Configuration;

        // RS-12: download before upload in round 1.
        // RT-02: an arrival cycle is scoped (onlyItems) and must NOT start a run
        // when the seed found nothing new for that direction ("no hit, no run").
        bool arrivalScoped = onlyItems != null;

        // DL-07 (operator order 08.10.2026): "Api limit or download limit full, downloader
        // does not even start." Asked ONCE per cycle, before the download seed, and only when the
        // cycle actually covers the download direction — a directed upload fire must not spend a
        // probe on a question it never asks. The answer is then consulted exactly where
        // `config.DownloadEnabled` is consulted, so a spent allowance behaves like the download
        // switch being off: no queue entries AND no run.
        _downloadAllowanceHeld = null;
        if (dir != CycleDirection.UploadOnly && Sources.SourceRegistry.MainSearchDownloadOn(configForCycle))
        {
            _downloadAllowanceHeld = await ReadDownloadAllowanceAsync(configForCycle).ConfigureAwait(false);
            if (_downloadAllowanceHeld != null)
            {
                LogUtil.Normal(_logger, "[Sub Scribe-Dispatch] download held back this cycle — {Reason} (DL-07).", _downloadAllowanceHeld);
            }
        }

        // TM-28: both directions are off but the library id correction worker is on. Run exactly
        // ONE seed (full walk, Both direction) so the ids worker gets its candidates; no direction
        // pipeline may start. This path is separate so the normal direction gating stays untouched.
        if (!configForCycle.AnyDownloadEnabled && !configForCycle.AnyUploadEnabled && configForCycle.CorrectLibraryIdsEnabled)
        {
            bool seeded = await SeedAsync(trigger, onlyLibs, CycleDirection.Both, precheck: arrivalScoped, onlyItems, downloadAllowed: true).ConfigureAwait(false);
            if (seeded)
            {
                LogUtil.Normal(_logger, "[Sub Scribe-Dispatch] scan finished (ids) — {Candidates} candidate(s) for the library ids (TM-28).", _lastSeedNewItems);
            }

            LogCycleEnd(trigger, dir);
            return;
        }

        if (dir != CycleDirection.UploadOnly
            && !await SeedAndMaybeRunAsync(trigger, onlyLibs, configForCycle, upload: false, scopedOnly: arrivalScoped, onlyItems: onlyItems).ConfigureAwait(false))
        {
            return;
        }
        if (dir != CycleDirection.DownloadOnly
            && !await SeedAndMaybeRunAsync(trigger, onlyLibs, configForCycle, upload: true, scopedOnly: arrivalScoped, onlyItems: onlyItems).ConfigureAwait(false))
        {
            return;
        }

        await RunFollowUpRoundsAsync(trigger, onlyLibs, configForCycle, dir, onlyItems).ConfigureAwait(false);
        LogCycleEnd(trigger, dir);
    }

    /// <summary>
    /// Resets per-cycle state and consumes any latched direction.
    /// </summary>
    private (CycleDirection dir, System.Collections.Generic.ISet<string>? onlyLibs, System.Collections.Generic.ISet<string>? onlyItems) PrepareCycleState(string trigger, CycleDirection initialDirection)
    {
        _upQuotaStopped = false;
        _downQuotaStopped = false;
        _downHeldByAllowance = false;
        _dirOutcomeUp = null;
        _dirOutcomeDown = null;
        _dirDetailUp = null;
        _dirDetailDown = null;
        _seederOutcome = null;
        _seederDetail = null;
        // Operator order 08.10.2026 ("every worker only reports itself"): the seeder row
        // SUMS the cycle's legs. A Both cycle seeds the download leg and then the upload leg, and
        // the second write overwrote the first, so the download leg's numbers vanished from a row
        // that claims to summarise the cycle. Fresh per cycle, accumulated per leg.
        _seedLegsScanned = 0;
        _seedCoveredUp = false;
        _seedCoveredDown = false;
        _seedQueuedUp = 0;
        _seedQueuedDown = 0;
        _dirRowWrittenUp = false;
        _dirRowWrittenDown = false;
        lock (_lock) { _userStopActive = false; }
        try { _stopCts.Dispose(); } catch { }
        _stopCts = new CancellationTokenSource();
        // UP-25 (operator order 02.11.2026): the cycle line says whether this cycle runs dry — the
        // log has to answer "was that a dry run?" the same way the workers line does.
        _cycleStartedUtc = System.DateTime.UtcNow; // CF-16: identifier of this cycle for the counter journal
        LogUtil.Normal(_logger, DrySuffix().Length == 0
            ? "[Sub Scribe-Dispatch] cycle start ({Trigger}, dir {Dir})."
            : "[Sub Scribe-Dispatch] cycle start ({Trigger}, dir {Dir}{Dry}).", trigger, initialDirection, DrySuffix());

        // CF-16: the state before the journal is taken over ONCE, so that the old numbers do not
        // disappear. After that there is nothing left to reconcile — the display sums the journal.
        try
        {
            var store = Jellyfin.Plugin.SubScribe.Plugin.Instance?.SharedDbContext;
            if (store != null && Jellyfin.Plugin.SubScribe.Pipeline.StatisticsLedger.EnsureBaseline(store))
            {
                LogUtil.Normal(_logger, "[Sub Scribe] statistics baseline taken from the old totals row (CF-16).");
            }
        }
        catch (System.Exception ex)
        {
            LogUtil.Normal(_logger, "[Sub Scribe] statistics baseline skipped: {Msg}", ex.Message);
        }

        CycleDirection dir;
        lock (_lock)
        {
            dir = initialDirection == CycleDirection.Both ? CycleDirection.Both : _pendingDirection;
            _pendingDirection = dir; // consumed
        }

        System.Collections.Generic.ISet<string>? onlyLibs;
        System.Collections.Generic.ISet<string>? onlyItems = null;
        lock (_lock)
        {
            onlyLibs = trigger == "event" ? _eventLibraries : null;

            // RT-02: the arrival path carries the ids that actually arrived. The
            // follow-up trigger reuses whatever the event left behind (its own window
            // is the during-cycle collector below). Taken under the same lock as the
            // libraries so the two sets cannot describe different windows.
            if (trigger == "event")
            {
                onlyItems = _pendingEventIds;
                _pendingEventIds = null; // consumed by this cycle
            }
            else if (trigger == "arrival-followup")
            {
                onlyItems = _pendingDuringCycleIds != null
                    ? new System.Collections.Generic.HashSet<string>(_pendingDuringCycleIds, System.StringComparer.OrdinalIgnoreCase)
                    : null;
            }
        }

        return (dir, onlyLibs, onlyItems);
    }

    private void LogCycleEnd(string trigger, CycleDirection dir)
    {
        if (_userStopActive)
        {
            LogUtil.Normal(_logger, DrySuffix().Length == 0
                ? "[Sub Scribe-Dispatch] cycle end ({Trigger}, dir {Dir}) — user stop."
                : "[Sub Scribe-Dispatch] cycle end ({Trigger}, dir {Dir}{Dry}) — user stop.", trigger, dir, DrySuffix());
        }
        else
        {
            LogUtil.Normal(_logger, DrySuffix().Length == 0
                ? "[Sub Scribe-Dispatch] cycle end ({Trigger}, dir {Dir})."
                : "[Sub Scribe-Dispatch] cycle end ({Trigger}, dir {Dir}{Dry}).", trigger, dir, DrySuffix());
        }
    }

    /// <summary>
    /// Asks SubDL whether the download direction has any allowance left, ONCE per cycle.
    /// <para>
    /// Operator order 08.10.2026: "Api limit oder download limit voll, downloader startet erst
    /// garnicht." Measured on prod the same day: the 50/day download limit had been spent since
    /// 05:59, yet four further cycles (20:45, 21:09, 21:32, 21:33) each walked ~1 000 of 1 144
    /// queued items, spent the day's SEARCH allowance (59 → 194) and saved nothing — 104 s per
    /// cycle into the same wall.
    /// </para>
    /// <para>
    /// The check lives HERE, not in the seeder: the seeder fills queues and does not decide policy,
    /// so it takes the answer as a plain flag exactly like <c>config.DownloadEnabled</c>. One
    /// read-only call to <c>/me</c> per cycle, which consumes no allowance (verified: the settings
    /// page queries it freely).
    /// </para>
    /// <para>
    /// A failure to READ the counters is NOT a verdict — it returns null and the cycle proceeds as
    /// before. Fail-closed here would turn a network hiccup into a silent day without downloads,
    /// which is worse than one wasted run; the pipeline still guards itself.
    /// </para>
    /// </summary>
    /// <param name="config">Plugin configuration (credentials).</param>
    /// <returns>The reason to hold back, or null when the direction may proceed.</returns>
    private async Task<string?> ReadDownloadAllowanceAsync(PluginConfiguration config)
    {
        if (config.MissingCredentials().Count > 0)
        {
            return null; // the pipeline refuses on its own; not this check's verdict to make
        }

        // TM-14 (operator order 15.11.2026, found on jf-test: a tvsubtitles-first cycle died on
        // "download limit spent (50/50)" although SubDL was never going to fetch that file). The counters
        // belong to the SubDL ACCOUNT, so they may only hold a cycle that is going to ask SubDL:
        //   - SubDL download switched off      → the counters say nothing about this cycle, no call at all
        //   - SubDL on but spent, tvst usable  → SubDL sits this cycle out, the other source runs
        //   - SubDL the only source            → the hold stands, exactly as before (DL-07)
        if (!Sources.SourceRegistry.MainSearchDownloadOn(config))
        {
            return null;
        }

        // CF-23: the second source is the family's series address — chosen by its capabilities.
        var secondSourceCanRun = Sources.SourceRegistry.FamilySeriesDownloadOn(config);

        var (api, http) = PluginServiceRegistrator.BuildApiClient(config);
        try
        {
            // DL-06 (operator order 09.10.2026): a DRY RUN fetches no FILE, so the download counter
            // cannot stop it. Measured on the test server: the limit stood at 50/50 and the probe held
            // back the one run whose whole purpose is to report what WOULD happen — the operator's
            // dry-run test could not be started at all. The counter is still read and reported below
            // when the run is real, which is when a file fetch is actually at stake.
            if (!config.DownloadDryRun)
            {
                // The download counter: it is the one that stops the FILE fetch, and the one that
                // was spent in the case DL-07 was written for.
                var down = await api.ReadQuotaAsync(forDownload: true, System.Threading.CancellationToken.None).ConfigureAwait(false);
                if (down == QuotaRead.Spent && api.Quota != null)
                {
                    if (secondSourceCanRun)
                    {
                        // TM-14: no hold — SubDL is spent, but the cycle still has a source. Reported
                        // once per cycle so the reason SubDL delivered nothing is in the log.
                        LogUtil.Normal(
                            _logger,
                            "[Sub Scribe-Dispatch] SubDL download limit spent ({0}/{1}) — this cycle runs on tvsubtitles.net only (TM-14)",
                            api.Quota.DownloadsUsed,
                            api.Quota.DownloadsLimit);
                        return null;
                    }

                    return string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        "download limit spent ({0}/{1})",
                        api.Quota.DownloadsUsed,
                        api.Quota.DownloadsLimit);
                }
            }

            // The search allowance applies to a dry run too, and this is not an oversight: a dry run
            // DOES search every item — it spends search quota, and it draws every line it prints from
            // those answers. Without the allowance it could not produce one line, so the hold is right
            // in both modes. Only the FILE fetch is what a dry run never reaches.
            var search = await api.ReadQuotaAsync(forDownload: false, System.Threading.CancellationToken.None).ConfigureAwait(false);
            if (search == QuotaRead.Spent && api.Quota != null)
            {
                return string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "search allowance spent ({0}/{1})",
                    api.Quota.SearchUsed,
                    api.Quota.SearchLimit);
            }

            return null;
        }
        catch (Exception ex)
        {
            // Unreadable is not spent — see the summary above.
            LogUtil.Detail(config.LogMode, _logger, "[Sub Scribe-Dispatch] quota probe failed ({Msg}) — proceeding as before.", ex.Message);
            return null;
        }
        finally
        {
            http.Dispose();
        }
    }

    /// <summary>
    /// Seed + run helper used by round 1 and follow-up rounds.
    /// </summary>
    /// <summary>
    /// UP-29: waits when a library scan is running. Returns true when the seed must not scan now.
    /// <para>
    /// The scan is what creates the item; its media streams arrive with the analysis that follows it.
    /// Scanning in that window reads an empty stream list and the arrival is lost (measured: Sample Show
    /// S02E08 and Best.Medicine S02E06 both wrote a media row with no languages and were never queued).
    /// </para>
    /// <para>
    /// Waits the EXISTING job spacing (operator order 05.11.2026: "no new gui field, we already have the job
    /// respacing interval default 15 min") — one knob for "the thing I was waiting
    /// for is still busy", not a second one that could disagree with it.
    /// </para>
    /// <para>
    /// UP-29: the wait is armed as the DIRECTION's scheduled fire (persisted, visible on the status
    /// line), not as an in-process timer — see the notes at the arming site.
    /// </para>
    /// </summary>
    private bool TryDeferForLibraryScan(PluginConfiguration config, string reason, CycleDirection dir)
    {
        // LG-01: the reason may carry a file name; a line break inside it would invent a second
        // log line. Sanitised once, all three lines of this procedure are clean that way.
        reason = Jellyfin.Plugin.SubScribe.Api.LogSafe.Line(reason);
        int minutes = config.JobSpacingMinutes;
        if (minutes <= 0)
        {
            return false;
        }

        if (ScribeSchedulerCoordinator.Instance?.IsLibraryScanRunning() != true)
        {
            return false;
        }

        LogUtil.Normal(_logger, "[Sub Scribe-Seed] library scan running — seed deferred {Min} min ({Reason}, dir {Dir}).", minutes, reason, dir);
        // GREY: the seed did not scan and did not fail — it waited for a scan it cannot see into.
        var scanDetail = string.Format(System.Globalization.CultureInfo.InvariantCulture, "library scan running — retry in {0} min", minutes);
        RecordSeeder(Registry.WorkerRunRegistry.Outcome.Deferred, scanDetail);

        // UP-29 (operator finding 15.11.2026): the retry is a SCHEDULED FIRE, not a timer.
        // What stood here was an in-process timer that re-ran the ARRIVAL cycle: with no arrivals it
        // did nothing (measured 15.11.2026: deferred 03:38:10 → timer fired 03:53:10 → cycle start
        // "event", "no arrivals collected — no run", the download task still on its 03:38 run while
        // the scan was long done). The fire keeps the direction, shows up in the status line and
        // survives a restart; the timer did none of the three, because GetPendingFires only knows
        // the coordinator's own fires and a Timer is disposed with the process.
        var fireAt = DateTime.UtcNow.AddMinutes(minutes);
        var coord = ScribeSchedulerCoordinator.Instance;
        bool armedDown = dir != CycleDirection.UploadOnly
            && coord?.ScheduleScanDeferFire(upload: false, fireAt, minutes) == true;
        bool armedUp = dir != CycleDirection.DownloadOnly
            && coord?.ScheduleScanDeferFire(upload: true, fireAt, minutes) == true;
        if (!armedDown && !armedUp)
        {
            // Nothing armed means an EARLIER attempt is already pending — that one wins, so the
            // deferral is not lost. Only a missing coordinator (shutdown) leaves nothing behind,
            // and then there is nothing left to defer.
            LogUtil.Detail(_logger, "[Sub Scribe-Seed] scan defer: an earlier fire is already pending ({Dir}) — nothing to arm (UP-29).", dir);
        }

        // The reason belongs to the moment: the status line pairs the pending fire with this text,
        // so it no longer prints the previous run's cause beside a fresh attempt (UP-29).
        if (dir != CycleDirection.UploadOnly)
        {
            SetDirectionOutcome(upload: false, Registry.WorkerRunRegistry.Outcome.Deferred, scanDetail);
        }

        if (dir != CycleDirection.DownloadOnly)
        {
            SetDirectionOutcome(upload: true, Registry.WorkerRunRegistry.Outcome.Deferred, scanDetail);
        }

        return true;
    }

    private async Task<bool> SeedAndMaybeRunAsync(string trigger, System.Collections.Generic.ISet<string>? onlyLibs, PluginConfiguration config, bool upload, bool scopedOnly, bool precheck = false, System.Collections.Generic.ISet<string>? onlyItems = null)
    {
        if (_userStopActive)
        {
            return true; // UP-31: user stop — no further seeding/running
        }
        // DL-07 (operator order 08.10.2026): the download switch and a spent allowance are the
        // SAME kind of gate here — both mean "this direction does no work this cycle": no queue
        // fill, no run, items stay due, and the direction still writes its own row.
        bool heldByAllowance = !upload && _downloadAllowanceHeld != null;
        if (upload ? !config.AnyUploadEnabled : (!config.AnyDownloadEnabled || heldByAllowance))
        {
            if (heldByAllowance)
            {
                // LG-16: no direction outcome, so no row — nothing ran, and a status row would
                // have to invent a time for work that did not happen.
                _downHeldByAllowance = true;
                LogUtil.Normal(_logger, "[Sub Scribe-Dispatch] download held back — {Reason}. Queued items stay due (DL-07).", _downloadAllowanceHeld);
            }

            return true; // toggle off (or no allowance) = direction permanently "done" for this cycle
        }
        bool seeded = await SeedAsync(trigger, onlyLibs, upload ? CycleDirection.UploadOnly : CycleDirection.DownloadOnly, precheck, onlyItems, downloadAllowed: _downloadAllowanceHeld == null).ConfigureAwait(false);
        if (!seeded)
        {
            return false; // seed lock busy (run active) — next event/anchor retries
        }

        if (upload && _upQuotaStopped) return true;
        if (!upload && _downQuotaStopped) return true;

        var fresh = upload ? _lastSeedNewIdsUp : _lastSeedNewIdsDown;

        // RT-02: an arrival cycle runs ONLY when its own arrivals produced new work.
        if (ShouldSkipRunForArrivalScope(scopedOnly, fresh.Count))
        {
            LogUtil.PerItem(config.LogMode, _logger, "[Sub Scribe-Dispatch] no arrivals queued for {Dir} — no run.", upload ? "upload" : "download");
            NoteSilentDirectionRun(upload, fresh.Count);
            return true; // nothing new this round — direction ends
        }

        var queueAll = upload ? _uploadQueue : _downloadQueue;
        if (queueAll.Any(x => x.State == QueueItem.ItemState.Queued))
        {
            // RT-02: the run is narrowed to the freshly queued arrivals, so leftover
            // queued work of earlier runs is not swept along by an arrival event.
            var scopeIds = scopedOnly ? new System.Collections.Generic.HashSet<string>(fresh, System.StringComparer.OrdinalIgnoreCase) : null;
            await RunDirectionAsync(upload: upload, scopeIds: scopeIds, trigger: trigger).ConfigureAwait(false);
        }
        else
        {
            // CF-18 (finding 13.12.2026, 17:00): without an entry no direction ran at all — and thus
            // nobody wrote the worker row either. It kept the old "failed" from the restart,
            // although two manual runs had cleanly reported "0 upload queued". A run that has run
            // writes its result, even when it means "nothing to do".
            NoteSilentDirectionRun(upload, fresh.Count);
        }
        return true;
    }

    /// <summary>
    /// Writes a direction's worker row for a run that scanned but found nothing to hand over.
    /// <para>
    /// CF-18: the row is the only place that says how a direction ended, so it may not keep an
    /// older verdict. Nothing is written over a row that a NEWER run started.
    /// </para>
    /// </summary>
    /// <param name="upload">Direction that ran without work.</param>
    /// <param name="queued">How many items the seed put in that direction's queue.</param>
    private void NoteSilentDirectionRun(bool upload, int queued)
    {
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            return;
        }

        ResetFireCountsForDirection(upload);

        var key = upload ? Registry.WorkerRunRegistry.UploadWorkerKey : Registry.WorkerRunRegistry.DownloadWorkerKey;
        var name = upload ? "Upload" : "Download";
        var gespeichert = plugin.WorkerRuns.Get(key);
        if (gespeichert?.Started.HasValue == true && _cycleStartedUtc != default)
        {
            var fremderStart = gespeichert.Started.Value;
            if (fremderStart.Kind == System.DateTimeKind.Local)
            {
                fremderStart = fremderStart.ToUniversalTime();
            }
            else if (fremderStart.Kind == System.DateTimeKind.Unspecified)
            {
                fremderStart = System.DateTime.SpecifyKind(fremderStart, System.DateTimeKind.Utc);
            }

            if (fremderStart > _cycleStartedUtc)
            {
                return;
            }
        }

        var dryRun = upload ? plugin.Configuration.DryRun : plugin.Configuration.DownloadDryRun;
        var detail = string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "{0} {1} queued",
            queued,
            upload ? "upload" : "download");
        plugin.WorkerRuns.Start(key, name, dryRun: dryRun);
        plugin.WorkerRuns.Finish(key, name, Registry.WorkerRunRegistry.Outcome.Ok, detail, dryRun);
        if (upload)
        {
            _dirRowWrittenUp = true;
            _dirStartedUp = false;
        }
        else
        {
            _dirRowWrittenDown = true;
            _dirStartedDown = false;
        }
    }

    /// <summary>
    /// CF-24 (21.09.2026): follow-up reseed runs exactly once per cycle, and only
    /// when new library arrivals were collected while seed/download/upload were
    /// already running. The forced scan then seeds those items; if that adds new
    /// work to the queues, download runs first, then upload.
    /// </summary>
    private async Task RunFollowUpRoundsAsync(string trigger, System.Collections.Generic.ISet<string>? onlyLibs, PluginConfiguration config, CycleDirection dir, System.Collections.Generic.ISet<string>? onlyItems = null)
    {
        // CF-24/RT-02: the follow-up SETTINGS decide which directions take part — the direction of
        // the cycle that happened to be running does not. An arrival that lands inside a one-sided
        // run gets both directions in the follow-up, exactly as an arrival that starts its own cycle
        // does; gating the counter-direction out here left its work waiting for the next anchor.
        bool followUpDown = Plugin.Instance?.Configuration?.FollowUpRoundsDownload != false;
        bool followUpUp = Plugin.Instance?.Configuration?.FollowUpRoundsUpload != false;

        if (!followUpDown && !followUpUp)
        {
            return;
        }

        bool hasPending;
        System.Collections.Generic.ISet<string>? followUpItems;
        lock (_lock)
        {
            hasPending = (_pendingDuringCycleIds?.Count ?? 0) > 0;

            // RT-02: the follow-up works what arrived while the cycle was running.
            // That is a LATER window than the one the cycle started with, so its own
            // set wins; without one the inherited scope stays.
            followUpItems = hasPending
                ? new System.Collections.Generic.HashSet<string>(_pendingDuringCycleIds!, System.StringComparer.OrdinalIgnoreCase)
                : onlyItems;
        }

        if (!hasPending)
        {
            LogUtil.PerItem(Plugin.Instance?.Configuration.LogMode ?? LogLevelMode.Normal, _logger, "[Sub Scribe-Dispatch] no during-cycle arrivals — skip follow-up reseed.");
            return;
        }

        LogUtil.PerItem(Plugin.Instance?.Configuration.LogMode ?? LogLevelMode.Normal, _logger, "[Sub Scribe-Dispatch] during-cycle arrivals pending — one follow-up reseed.");

        if (followUpDown && config.AnyDownloadEnabled)
        {
            if (!await SeedAndMaybeRunAsync(trigger, onlyLibs, config, upload: false, scopedOnly: true, precheck: true, onlyItems: followUpItems).ConfigureAwait(false))
            {
                return;
            }
        }

        if (followUpUp && config.AnyUploadEnabled)
        {
            if (!await SeedAndMaybeRunAsync(trigger, onlyLibs, config, upload: true, scopedOnly: true, precheck: true, onlyItems: followUpItems).ConfigureAwait(false))
            {
                return;
            }
        }

        LogUtil.PerItem(Plugin.Instance?.Configuration.LogMode ?? LogLevelMode.Normal, _logger, "[Sub Scribe-Dispatch] follow-up cycle done.");
    }


    /// <summary>
    /// Runs one direction against its queue: the pipeline gets the queued ids as
    /// QueueFilter and reports per-item outcomes via ItemResult → bookkeeping here.
    /// </summary>
    /// <summary>
    /// This direction's own one-line result, for its worker row.
    /// <para>
    /// Only the parts that happened are named, so a quiet run reads as quiet instead of as a row of
    /// zeroes. A run that never reached the pipeline reports that instead of borrowing a neighbour's
    /// sentence.
    /// </para>
    /// </summary>
    /// <param name="upload">Direction being described.</param>
    /// <param name="upSummary">Upload run summary, when the upload leg produced one.</param>
    /// <param name="downSummary">Download run summary, when the download leg produced one.</param>
    /// <returns>Short detail text for the direction's row.</returns>
    // DL-22: every worker row reports only its own result and borrows no sentence from its neighbour.
    private static string DescribeDirectionRun(bool upload, Pipeline.RunSummary? upSummary, Pipeline.DownloadRunSummary? downSummary, bool dryRun)
    {
        // DL-22 (operator finding 09.10.2026, live on the test bench): this row claimed work the
        // run had not done. Measured: a download DRY RUN stored "20 downloaded, 22 unavailable,
        // 1 skipped" while carrying DryRun=1, and the run's own log line for the same run said
        // "20 would have saved". The log had the label right since LG-04; the row did not, because
        // this method takes the summaries but never the mode - so the dry run's hypothetical count
        // was printed as a claim. The row is what the operator reads on the page, which makes it
        // the worse half of the two.
        //
        // The label follows the run's own log line ("would have saved" / "would have uploaded") so
        // the two can be compared word for word. A dry run's counters are honest numbers about what
        // it FOUND; only the verb was wrong, which is why the fix is the label and not the counter.
        var parts = new System.Collections.Generic.List<string>(3);
        if (upload)
        {
            if (upSummary == null)
            {
                return "no run — nothing queued";
            }

            if (upSummary.Uploaded > 0)
            {
                parts.Add(string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    dryRun ? "{0} would have uploaded" : "{0} uploaded",
                    upSummary.Uploaded));
            }

            if (upSummary.Failed > 0)
            {
                parts.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} failed", upSummary.Failed));
            }

            if (upSummary.RejectedCandidates > 0)
            {
                parts.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} rejected", upSummary.RejectedCandidates));
            }

            // Operator finding 08.10.2026, live on prod: a run that EXAMINED five items and refused
            // every one of them ("no-imdb/no-season-ep") read as "nothing to do". A row that hides the
            // work it did is worse than a short one — the operator reads the row to know whether the
            // worker looked at anything.
            //
            // The counter is FilesSkipped, NOT SkippedItems. Measured on the source: the upload
            // increments SkippedItems on exactly two paths (file-complete, dir/file filter) while
            // every refusal path increments FilesSkipped — the no-imdb ladder, the exhausted id
            // budget, no-surviving-stream, and the item that had candidates but uploaded none. A row
            // reading SkippedItems therefore printed nothing for the very run that exposed this,
            // which is how the first attempt at this fix taught nothing.
            if (upSummary.FilesSkipped > 0)
            {
                parts.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} skipped", upSummary.FilesSkipped));
            }
        }
        else
        {
            if (downSummary == null)
            {
                return "no run — nothing queued";
            }

            if (downSummary.Downloaded > 0)
            {
                parts.Add(string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    dryRun ? "{0} would have saved" : "{0} downloaded",
                    downSummary.Downloaded));
            }

            if (downSummary.Failed > 0)
            {
                parts.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} failed", downSummary.Failed));
            }

            if (downSummary.NotAvailable > 0)
            {
                parts.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} unavailable", downSummary.NotAvailable));
            }

            if (downSummary.RejectedCandidates > 0)
            {
                parts.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} rejected", downSummary.RejectedCandidates));
            }

            // Same finding as the upload side: a run that looked at items and refused them all must
            // not read as "nothing to do". Here SkippedItems IS the counter for it — the download
            // increments it on ten refusal paths, including the no-id and filter paths.
            if (downSummary.SkippedItems > 0)
            {
                parts.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} skipped", downSummary.SkippedItems));
            }
        }

        return parts.Count == 0 ? "nothing to do" : string.Join(", ", parts);
    }

    // RS-11: a regular run resets the recovery-fire counters for the direction that runs.
    // Arrivals and recovery-fire runs leave them untouched.
    private void ResetFireCountsForDirection(bool upload)
    {
        if (!_runResetsCounters)
        {
            return;
        }

        var coord = ScribeSchedulerCoordinator.Instance;
        if (coord != null)
        {
            coord.ResetFireCounts(upload);
        }
    }

    /// <summary>
    /// Runs one direction against its queue. Orchestrates setup, execution,
    /// result bookkeeping and cleanup.
    /// </summary>
    private async Task RunDirectionAsync(bool upload, System.Collections.Generic.HashSet<string>? scopeIds = null, string? trigger = null)
    {
        if (_userStopActive)
        {
            return;
        }
        var plugin = Plugin.Instance;
        var config = plugin?.Configuration;
        if (plugin == null || config == null)
        {
            return;
        }

        bool enabled = upload ? config.AnyUploadEnabled : config.AnyDownloadEnabled;
        if (!enabled)
        {
            return;
        }

        if (!TryAcquireRunLock(upload))
        {
            return;
        }

        try
        {
            ResetFireCountsForDirection(upload);
            var (queue, filter, retriesAtStart) = PrepareDirectionRun(upload, scopeIds);
            if (filter.Count == 0)
            {
                return;
            }

            // This direction's run really starts HERE — mark its own row running only now. See
            // RunCycleAsync for why the cycle no longer lights both directions up front. The row is
            // started with no name so a row that has never run keeps its stored display name.
            MarkDirectionRunning(upload);
            // DL-22 (operator finding 09.10.2026): "traffic light auto sync should jump to run". The
            // alignment's row is opened HERE, at this run's edge, and NOT in RecordAutoSyncRow.
            // Measured: Start() and all five Finish() calls sat in one SYNCHRONOUS block that runs
            // only once the download summary exists, so the row was opened and closed in the same
            // instant — the GUI polls every 10 s and could never see it blue. A worker that can never
            // be seen running cannot be watched, which is the one thing the row exists for (DL-25).
            // : the Auto-Sync row is no longer opened here. It belongs to the call
            // itself (DownloadPipeline.SyncMeasuredAsync) — "run" applies exactly for the duration of the measurement.

            // UP-33: the progress measures against the queue of THIS run. `filter` is exactly the
            // set that the run works through now: only entries in state Queued AND — for an
            // arrival run — only the delivered identifiers. UP-34 (operator finding 06.12.2026:
            // "Why does it show 1400 total on the on arrival download and not just the 8 actually?"):
            // here stood `queue.Count` — that is the whole direction directory including long-finished
            // and foreign entries, which is why an arrival run over eight episodes showed "1,400".
            Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Begin(upload, filter.Count);

            var progress = new Progress<double>();
            // UP-34: the scope IS the arrival statement — it hands the flags to the pipeline.
            var (upSummary, downSummary) = await ExecutePipelineAsync(
                upload, config, filter, progress, trigger, scopeIds != null,
                upload ? _uploadBySource : null).ConfigureAwait(false);
            // If this direction was stopped by marker, stop the whole cycle.
            // LG-15 (user decision 03.10.2026): gated on the MARKER, not on StopRequested alone.
            // A shutdown also leaves StopRequested true (the pipeline keeps its partial result and
            // flags the stop), and this call sets Cancelled/"user stop" for BOTH directions — so a
            // restart at 14:18 painted the download as a user stop although its run had finished
            // clean ten minutes earlier, and the upload as stopped by a button nobody pressed.
            // Measured on prod: 'cycle end ("event", dir Both) — user stop.' was logged for a
            // restart, which is the line the user then read off the page.
            if ((upload && upSummary?.StopRequested == true
                    && Pipeline.PipelineStopSignal.HasMarker(Plugin.Instance?.DataFolderPath ?? string.Empty, upload: true))
                || (!upload && downSummary?.StopRequested == true
                    && Pipeline.PipelineStopSignal.HasMarker(Plugin.Instance?.DataFolderPath ?? string.Empty, upload: false)))
            {
                RequestUserStop($"stop marker {(upload ? "upload" : "download")}");
            }
            // LG-03: single writer for the statistics row; the dry-run filter lives in StatusCounterDelta.
            ApplyStatusCounters(config, upSummary, downSummary);
            // DL-25 (operator order 08.10.2026): the auto-sync's own worker row, written here because
            // this is the only place that HOLDS the download run's summary — the waiting download task
            // never sees it. Its light answers the question the Download row cannot: did the alignment
            // work? Colour rule LG-17, and a dry run reports grey/`skipped` because a dry run aligns
            // nothing (LG-04: a dry run contributes nothing to the statistics).
            RecordAutoSyncRow(config, downSummary);
            // Operator order 08.10.2026 ("every worker only reports itself"): this direction's row
            // states what THIS direction did, built from the run summary only this method holds —
            // the waiting task never sees it and had to borrow the seeder's sentence instead.
            // Deliberately BEFORE CleanupDirectionQueue: that call overwrites both fields when the run
            // was quota-stopped, and a quota stop is this direction's own stronger fate.
            // DL-22: the mode is read HERE, ahead of the row's own write, and passed in - the
            // label cannot be derived inside DescribeDirectionRun (it takes no configuration) and a
            // caller left on the old two-argument form would compile and print the old claim.
            // The same expression CleanupDirectionQueue uses for its own dry-run guard.
            bool directionWasDryRun = upload ? upSummary?.IsDryRun == true : downSummary?.IsDryRun == true;
            SetDirectionDetail(upload, DescribeDirectionRun(upload, upSummary, downSummary, directionWasDryRun));
            CleanupDirectionQueue(upload, queue, filter, retriesAtStart, upSummary, downSummary);
        }
        catch (OperationCanceledException)
        {
            // Not a user stop (those are absorbed in ExecutePipelineAsync) — a real abort.
            SetDirectionOutcome(upload, Registry.WorkerRunRegistry.Outcome.Cancelled, string.Empty);
            throw;
        }
        catch (Exception ex)
        {
            // RED for THIS direction. The exception is swallowed at dispatcher level;
            // this direction's row must still report failed.
            SetDirectionOutcome(upload, Registry.WorkerRunRegistry.Outcome.Failed, string.Empty);
            throw;
        }
        finally
        {
            // DL-22: the Auto-Sync row, too, must be closed by whoever opened it. This run opened it
            // before ExecutePipelineAsync, and that call can fail or be cancelled BEFORE the summary
            // path ever sees it — without this guard the light would stay blue after the run ended,
            // which is a worse lie than never lighting up at all. Runs BEFORE the direction row so a
            // failure still reads in the correct order.
            // : there is nothing left to close here — the Auto-Sync row is opened and closed
            // by the call itself (DownloadPipeline.SyncMeasuredAsync).

            // The direction's OWN row, written from its own fate — start and finish, one worker.
            // In the finally so a failure or a stop still closes the row it opened; a direction that
            // never began leaves the row untouched (see FinishDirectionRow).
            FinishDirectionRow(upload);
            // UP-33: the progress of this direction ends with its run. The counter state stays
            // in place, so that the statistics keep showing it until the next run (UP-33).
            Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.End(upload);
            lock (_lock)
            {
                _runActive = false;
            }
        }
    }

    /// <summary>
    /// Acquires the global run lock for one direction.
    /// </summary>
    private bool TryAcquireRunLock(bool upload)
    {
        lock (_lock)
        {
            if (_runActive)
            {
                _logger.LogWarning("[Sub Scribe-Dispatch] {Dir} skipped — spacing.", upload ? "Upload" : "Download");
                return false;
            }

            _runActive = true;
            return true;
        }
    }

    /// <summary>
    /// Builds the snapshot of queued items for this direction run.
    /// </summary>
    private (List<QueueItem> queue, System.Collections.Generic.HashSet<string> filter, System.Collections.Generic.Dictionary<string, int> retriesAtStart)
        PrepareDirectionRun(bool upload, System.Collections.Generic.HashSet<string>? scopeIds)
    {
        var queue = upload ? _uploadQueue : _downloadQueue;
        var queued = scopeIds == null
            ? queue.Where(x => x.State == QueueItem.ItemState.Queued).ToList()
            : queue.Where(x => x.State == QueueItem.ItemState.Queued && scopeIds.Contains(x.ItemId)).ToList();
        // 12.09.2026 (user decision, end-of-noodle-loop): snapshot the retry
        // counters — items still Queued with an UNCHANGED count after the run
        // were skipped without any outcome (refetch gap, nothing missing,
        // FILE SKIP) → neutral-done and removed below.
        var retriesAtStart = queued.ToDictionary(x => x.ItemId, x => x.Retries);
        var filter = queued.Select(x => x.ItemId).ToHashSet();
        return (queue, filter, retriesAtStart);
    }

    /// <summary>
    /// Executes the upload or download pipeline and returns its summary.
    /// Handles user-stop cancellation and lock-loss recovery scheduling.
    /// </summary>
    private async Task<(Pipeline.RunSummary? up, Pipeline.DownloadRunSummary? down)> ExecutePipelineAsync(
        bool upload, PluginConfiguration config, System.Collections.Generic.HashSet<string> filter, IProgress<double> progress, string? trigger = null, bool arrivedScoped = false, Dictionary<Configuration.SubtitleProvider, HashSet<string>>? uploadBySource = null)
    {
        bool arrivalScoped = arrivedScoped;
        if (upload)
        {
            var bundle = PluginServiceRegistrator.BuildPipeline(_loggerFactory, _libraryManager, _mediaSourceManager, config);
            bundle.Pipeline.QueueFilter = filter;

            // QA-04: the queue PER SOURCE goes into the run as well.
            bundle.Pipeline.QueueFilterBySource = uploadBySource;
            // UP-34 (operator order 05.11.2026, "behaviour should be as before"): an arrival run is
            // recognised by its SCOPE, not by a literal. The flag had been hardcoded to false since the
            // scoping moved to QueueFilter, so both arrival exemptions — no waiting out the daily limit
            // (RS-10/section 4) — never applied: an arrival run that hit a 429 waited like a scheduled
            // one and held the run lock while doing it.
            bundle.Pipeline.IsArrivalRun = arrivalScoped;
            // UP-20 (operator order 02.11.2026): the fill-only way — a pack built from subtitles that
            // are already uploaded — belongs to the full-coverage runs (refetch cycle, manual button).
            // An arrival run carries only the arrivals it was started for and stays with singles.
            bundle.Pipeline.ItemResult += (id, outcome) => OnUploadItemResult(_uploadQueue, id, outcome);
            _upInFlightDryRun = config.DryRun; // UP-25: the outcome handler consults this per item
            try
            {
                using var stopLinkedUp = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, _stopCts.Token); // UP-31
                var upSummary = await bundle.Pipeline.RunAsync(progress, stopLinkedUp.Token).ConfigureAwait(false);
                if (upSummary.SkippedByLock)
                {
                    ScheduleLockRetry(config, upload: true);
                    return (null, null);
                }
                return (upSummary, null);
            }
            catch (OperationCanceledException) when (_userStopActive)
            {
                _upQuotaStopped = true;
                return (null, null);
            }
            finally
            {
                _upInFlightDryRun = false; // UP-25: the flag lives exactly as long as the run
                PluginServiceRegistrator.DisposePipeline(bundle);
                // UP-27 removed: postprocessing now runs on its own schedule (UP-27+).
                // It is no longer auto-triggered after every upload run.
            }
        }
        else
        {
            var bundle = PluginServiceRegistrator.BuildDownloadPipeline(_loggerFactory, _libraryManager, _providerManager, _fileSystem, _mediaSourceManager, config);
            bundle.Pipeline.QueueFilter = filter;
            bundle.Pipeline.IsArrivalRun = arrivalScoped; // UP-34: same rule for the download leg

            // SR-24: the scope of the fire applies exactly to this run — afterwards it is consumed, so that
            // a later anchor or arrival run asks all engines again.
            if (_sourceScope is { Count: > 0 } scopeDown)
            {
                bundle.Pipeline.OnlySources = scopeDown;
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe-Dispatch] run scope: {Sources} only — the engines that ran into their quota (SR-24).",
                    string.Join(", ", scopeDown));
                _sourceScope = null;
            }
            bundle.Pipeline.ItemResult += (id, outcome) => OnItemResult(_downloadQueue, id, outcome);
            _downInFlightDryRun = config.DownloadDryRun; // UP-25: the outcome handler consults this per item
            try
            {
                using var stopLinkedDown = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, _stopCts.Token); // UP-31
                var downSummary = await bundle.Pipeline.RunAsync(progress, stopLinkedDown.Token).ConfigureAwait(false);
                if (downSummary.SkippedByLock)
                {
                    ScheduleLockRetry(config, upload: false);
                    return (null, null);
                }
                return (null, downSummary);
            }
            catch (OperationCanceledException) when (_userStopActive)
            {
                _downQuotaStopped = true;
                return (null, null);
            }
            finally
            {
                _downInFlightDryRun = false; // UP-25: the flag lives exactly as long as the run
                PluginServiceRegistrator.DisposeDownloadPipeline(bundle);
            }
        }
    }

    /// <summary>
    /// A run that lost the global lock re-fires itself via the scheduler.
    /// </summary>
    private void ScheduleLockRetry(PluginConfiguration config, bool upload)
    {
        var fireAt = DateTime.UtcNow.AddMinutes(Math.Max(1, config.JobSpacingMinutes));
        ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleRecoveryFireAt(upload, fireAt);
        _logger.LogWarning("[Sub Scribe] {Dir} skipped by global run lock — self re-fire at {FireLocal} local (RS-14).", upload ? "Upload" : "Download", fireAt.ToLocalTime());
    }

    /// <summary>
    /// LG-03: updates the persisted cumulative status counters from pipeline summaries.
    /// <para>
    /// Stored in the database since 25.09.2026 (was: plugin configuration XML). The XML sits next to
    /// user settings while the data being counted lives in the database, so a database reset used to
    /// leave the counters behind and the display drifted from the data (measured 25.09.2026: 311
    /// uploaded rows in the database, 743 in the display). Writing them here keeps both in step.
    /// </para>
    /// </summary>
    /// <summary>
    /// DL-25 (operator order 08.10.2026): writes the auto-sync's own worker row for the download run.
    /// <para>
    /// The light answers ONE question — did the alignment work — and the operator asked for it as its
    /// own line, both in the Workers list and under the download switch. It uses the SAME status words
    /// and colours as every other worker (LG-17), so nothing new had to be invented for it:
    /// </para>
    /// <list type="bullet">
    /// <item>GREEN (`ok`) — the run aligned at least one subtitle, or found every candidate it measured
    /// already in sync (DL-21). Both are the work DONE; the statistics counter, by the operator's own
    /// order, covers only the files that were really MOVED.</item>
    /// <item>YELLOW/GREY (`skipped`) — the alignment is switched off, or the run measured nothing at
    /// all. Nothing was asked of it and nothing is broken.</item>
    /// <item>RED (`failed`) — the run reported failures and aligned nothing.</item>
    /// </list>
    /// <para>
    /// A dry run reports skipped with its own note: a dry run writes no file, so it cannot have aligned
    /// anything, and a green light would claim a correction that exists nowhere (LG-04).
    /// </para>
    /// </summary>
    /// <param name="config">Live configuration.</param>
    /// <param name="downSummary">The download run's summary, or null when this direction is the UPLOAD:
    /// the auto-sync belongs to the download run, and an upload run holds no alignment result.</param>
    private void RecordAutoSyncRow(PluginConfiguration config, Pipeline.DownloadRunSummary? downSummary)
    {
        var runs = Plugin.Instance?.WorkerRuns;
        if (runs == null)
        {
            return;
        }

        // The row belongs to the DOWNLOAD run. ExecutePipelineAsync returns (upSummary, null) for the
        // upload direction, so an upload run arrives here with no summary at all — guarded rather than
        // documented, because the earlier "never null at the call site" was written from the download
        // path alone and the NRE it hid repainted BOTH lamps red for a cycle whose download and upload
        // had just finished green (live 08.10.2026 18:21, prod and test alike). Keeping the download's
        // own verdict is the honest reading: this cycle did no alignment work to report.
        if (downSummary == null)
        {
            return;
        }

        // : the row is opened and closed per call during the round
        // (DownloadPipeline.SyncMeasuredAsync); here, at the end of the round, the verdict over all
        // measurements falls and thereby overwrites the last individual row.

        if (downSummary.IsDryRun)
        {
            runs.Finish(
                Registry.WorkerRunRegistry.AutoSyncWorkerKey,
                Registry.WorkerRunRegistry.Name,
                Registry.WorkerRunRegistry.Outcome.Skipped,
                "dry run — nothing aligned",
                dryRun: true);
            return;
        }

        int aligned = downSummary.FittedToAudio;
        int alreadyGood = downSummary.AlreadyGoodAsDownloaded;

        if (!config.QaDownloadAutoSync)
        {
            runs.Finish(
                Registry.WorkerRunRegistry.AutoSyncWorkerKey,
                Registry.WorkerRunRegistry.Name,
                Registry.WorkerRunRegistry.Outcome.Skipped,
                "alignment switched off");
            return;
        }

        if (aligned > 0 || alreadyGood > 0)
        {
            string detail = aligned > 0
                ? $"{aligned} aligned, {alreadyGood} already in sync ({downSummary.FitMsTotal / 1000.0:0.#}s)"
                : $"{alreadyGood} already in sync — nothing to correct";
            runs.Finish(Registry.WorkerRunRegistry.AutoSyncWorkerKey, Registry.WorkerRunRegistry.Name, Registry.WorkerRunRegistry.Outcome.Ok, detail);
            return;
        }

        // DL-22: the row goes red for ITS OWN breakdown only. It used to read downSummary.Failed —
        // the DOWNLOAD's failure count — so an unrelated network error painted the alignment red,
        // a claim the alignment never made. Refusals and already-good files are outcomes, not
        // breakdowns, so neither reaches this branch.
        if (downSummary.AutoSyncFailed > 0)
        {
            runs.Finish(
                Registry.WorkerRunRegistry.AutoSyncWorkerKey,
                Registry.WorkerRunRegistry.Name,
                Registry.WorkerRunRegistry.Outcome.Failed,
                $"{downSummary.AutoSyncFailed} measurement(s) failed, nothing aligned");
            return;
        }

        runs.Finish(
            Registry.WorkerRunRegistry.AutoSyncWorkerKey,
            Registry.WorkerRunRegistry.Name,
            Registry.WorkerRunRegistry.Outcome.Skipped,
            "nothing to align this run");
    }

    /// <summary>
    /// LG-03: updates the persisted cumulative status counters from pipeline summaries.
    /// <para>
    /// Stored in the database since 25.09.2026 (was: plugin configuration XML). The XML sits next to
    /// user settings while the data being counted lives in the database, so a database reset used to
    /// leave the counters behind and the display drifted from the data (measured 25.09.2026: 311
    /// uploaded rows in the database, 743 in the display). Writing them here keeps both in step.
    /// </para>
    /// </summary>
    /// LG-03: the ONE writer of the cumulative counters; a database reset resets them with it.
    /// <param name="config">Live configuration.</param>
    /// <param name="upSummary">The upload run's summary, or null.</param>
    /// <param name="downSummary">The download run's summary, or null.</param>
    /// <summary>CF-16: running number of the statistics booking in the current cycle.</summary>
    private long _statusBookingSeq;

    /// <summary>CF-16: the cycle that <see cref="_statusBookingSeq"/> belongs to.</summary>
    private DateTime _statusBookingCycle;

    /// <summary>
    /// CF-16: identifier of ONE statistics booking — cycle plus running number, so that two runs
    /// of the same cycle both count.
    /// </summary>
    /// <returns>Identifier, or null when no cycle is running.</returns>
    private string? NaechsteBuchung()
    {
        if (_cycleStartedUtc == default)
        {
            return null;
        }

        lock (_lock)
        {
            if (_statusBookingCycle != _cycleStartedUtc)
            {
                _statusBookingCycle = _cycleStartedUtc;
                _statusBookingSeq = 0;
            }

            return "cycle-" + _cycleStartedUtc.ToString("O") + "|"
                + (++_statusBookingSeq).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private void ApplyStatusCounters(
        PluginConfiguration config,
        Pipeline.RunSummary? upSummary,
        Pipeline.DownloadRunSummary? downSummary)
    {
        // LG-05: the seeder's language-code writes belong to this run. Consumed here so the second
        // direction of the same cycle cannot report them a second time.
        long langAllocated = _pendingLanguageCodesAllocated;
        _pendingLanguageCodesAllocated = 0;
        // LG-04 (user decision 28.09.2026: "a dry run never goes into the statistics"): the dry-run
        // filter lives in StatusCounterDelta.From, not here — this method stays a plain
        // write, and the rule sits in one testable place. A dry run does real work (search,
        // ranking, id test, QA) and so fills its summary, but it writes nothing to SubDL or
        // to disk; counting it reported subtitles nobody ever wrote. Live 28.09.2026: 771 of
        // the 858 "downloaded" entries came from one afternoon of dry runs.
        var delta = Pipeline.StatusCounterDelta.From(upSummary, downSummary, langAllocated);
        if (delta.IsEmpty)
        {
            return;
        }

        try
        {
            Plugin.Instance!.AddStatusCounters(
                delta.Uploaded,
                delta.Downloaded,
                delta.RejectedDownload,
                delta.RejectedUpload,
                delta.FittedToAudio,
                delta.LanguageCodesAllocated,
                delta.BrokenReported, // DL-16: broken subtitles filed with SubDL and accepted
                delta.SeasonPacksUploaded,   // CF-17
                delta.SeasonPacksDownloaded, // CF-17
                delta.FittedToSubtitle,      // UP-51
                delta.DownloadedSubs,        // SR-34: files/subs
                delta.SeasonPackSubs,        // SR-34: files/subs
                delta.RejectedReasons,       // SR-26
                delta.SeasonPackSubsUploaded, // LG-05: files/subs (upload)
                delta.UploadedSubs, // : files/subs (upload, einzelne)
                // CF-16: the same cycle books its numbers exactly once — if it reports them again
                // (a repeat within the same run), the journal creates no second row.
                // CF-16 (finding 13.12.2026, 18:34): the identifier was ONLY the cycle start. The follow-up
                // of a cycle reports its numbers under the same identifier — the primary key
                // discards them, the sum stays. Measured: 18:31 "40 uploaded" -> 40, 18:34
                // "28 uploaded" -> still 40. Now the booking's running number counts along.
                operationId: NaechsteBuchung());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Sub Scribe] failed to update the status counters.");
        }
    }

    /// <summary>
    /// Marks neutral-done items and removes finished items from the queue file.
    /// </summary>
    private void CleanupDirectionQueue(
        bool upload,
        List<QueueItem> queue,
        System.Collections.Generic.HashSet<string> filter,
        System.Collections.Generic.Dictionary<string, int> retriesAtStart,
        Pipeline.RunSummary? upSummary,
        Pipeline.DownloadRunSummary? downSummary)
    {
        // Umbau 12.09.2026 (user decision): Done/Purged leave the queue file
        // IMMEDIATELY — the queue holds only open work. Items without any
        // reported outcome (skipped/no-op) are neutral-done: removed too.
        // 13.09.2026 fix: EXCEPT on a quota-stopped run — unprocessed items must
        // stay Queued, otherwise they are silently dropped.
        // Rev.2: same for user-stop runs.
        bool quotaStopped = (upSummary?.QuotaStopped ?? 0) > 0 || (downSummary?.QuotaStopped ?? 0) > 0;
        bool stopRequested = upSummary?.StopRequested == true || downSummary?.StopRequested == true;

        // LG-15 (operator instruction 01.12.2026: "when download goes to stop it is not defer"): A
        // stop is a stop. If an exhausted quota AND the stop button stood in the same round,
        // the quota branch wrote "deferred — rescheduled" over the "user stop". The
        // stop is recognised by the MARKER (LG-15): a restart sets StopRequested too and is no stop.
        bool stopByMarker = (upSummary?.StopRequested == true
                && Pipeline.PipelineStopSignal.HasMarker(Plugin.Instance?.DataFolderPath ?? string.Empty, upload: true))
            || (downSummary?.StopRequested == true
                && Pipeline.PipelineStopSignal.HasMarker(Plugin.Instance?.DataFolderPath ?? string.Empty, upload: false));
        if (upload) { _upQuotaStopped = quotaStopped; } else { _downQuotaStopped = quotaStopped; }

        // Record the fate so the waiting task reports it instead of a blanket "ok". Quota/rate limit
        // = deferred only when a recovery fire is actually pending; otherwise the cycle ends ok
        // because nothing is scheduled again (RS-08).
        if (quotaStopped && !stopByMarker)
        {
            var coord = ScheduledTasks.ScribeSchedulerCoordinator.Instance;
            bool firePending = coord != null
                && (coord.GetPendingFireUtc(upload).HasValue || coord.GetPendingHourFireUtc(upload).HasValue);
            if (firePending)
            {
                SetDirectionOutcome(
                    upload,
                    Registry.WorkerRunRegistry.Outcome.Deferred,
                    upload ? "upload quota/rate limit — rescheduled" : "download quota/rate limit — rescheduled");
            }
            else
            {
                SetDirectionOutcome(
                    upload,
                    Registry.WorkerRunRegistry.Outcome.Ok,
                    upload ? "upload quota/rate limit — no recovery fire pending, not rescheduled"
                           : "download quota/rate limit — no recovery fire pending, not rescheduled");
            }
        }
        else if (quotaStopped && stopByMarker)
        {
            // Both in one round: the stop wins (LG-15), and the line names both reasons.
            SetDirectionOutcome(
                upload,
                Registry.WorkerRunRegistry.Outcome.Cancelled,
                "user stop — quota/rate limit had stopped the run before");
        }
        // UP-25 (defect fixed 02.10.2026): a dry run must not take work away. This block used to
        // mark every processed item `Done` and — via the RemoveAll below — delete it from
        // `cycle-queues.json` on DISK. A dry run reports outcomes for items it never worked (it sets
        // ItemOutcome.Done and counts a "would have saved"), so the next real run found those items
        // gone from the queue instead of waiting for them: the report-only mode consumed the work it
        // was describing. The queue is a stored statement about what is still open, and UP-25 allows
        // no stored verdict to be written or cleared by a dry run. With this guard the items stay
        // `Queued` and the next real run works them.
        //
        // Per direction: at most one of the two summaries is the run that just finished. The
        // worker-run status above is NOT held back — a dry run did run, and recording that it ran is
        // a truthful transparency record about the WORKER, not a stored verdict about an item.
        bool dryRun = upload ? upSummary?.IsDryRun == true : downSummary?.IsDryRun == true;

        if (!quotaStopped && !stopRequested && !dryRun)
        {
            foreach (var qi in queue)
            {
                if (qi.State == QueueItem.ItemState.Queued
                    && filter.Contains(qi.ItemId)
                    && retriesAtStart.TryGetValue(qi.ItemId, out var startRetries)
                    && qi.Retries == startRetries)
                {
                    qi.State = QueueItem.ItemState.Done;
                }
            }
        }

        int removed = dryRun ? 0 : queue.RemoveAll(x => x.State != QueueItem.ItemState.Queued);
        if (dryRun)
        {
            LogUtil.PerItem(Plugin.Instance?.Configuration.LogMode ?? LogLevelMode.Normal, _logger,
                "[Sub Scribe-Dispatch] DRY-RUN — {Count} item(s) left Queued in the {Queue} queue (UP-25: a dry run removes no work).",
                queue.Count(x => x.State == QueueItem.ItemState.Queued), upload ? "upload" : "download");
        }
        else if (removed > 0)
        {
            LogUtil.PerItem(Plugin.Instance?.Configuration.LogMode ?? LogLevelMode.Normal, _logger,"[Sub Scribe-Dispatch] {Count} finished items removed from {Queue} queue.", removed, upload ? "upload" : "download");
        }

        SaveQueues();
    }

    /// <summary>
    /// Retry bookkeeping (user decision 12.09.2026):
    ///   Done → leaves the queue. RealFailure → stays, retry++, purge at limit.
    ///   NotAvailable → stays, counter untouched (refetch brings results).
    /// </summary>
    private void OnItemResult(List<QueueItem> queue, string itemId, Pipeline.DownloadPipeline.ItemOutcome outcome)
    {
        var qi = queue.FirstOrDefault(x => x.ItemId == itemId);
        if (qi == null || qi.State != QueueItem.ItemState.Queued)
        {
            return;
        }

        switch (outcome)
        {
            case Pipeline.DownloadPipeline.ItemOutcome.Done:
                // UP-25 (defect fixed 02.10.2026): this is where the real damage happened. A dry run
                // reports ItemOutcome.Done for items it only DESCRIBED (it sets `savedAny = true` and
                // counts a "would have saved"), and this handler marked them `Done` immediately —
                // live, not at cleanup. CleanupDirectionQueue then deleted them from
                // `cycle-queues.json`. So one dry run emptied the queue of every item it reported,
                // and the next real run had nothing to work: the report-only mode consumed the work
                // it was describing. UP-25: "what a dry run leaves behind must not change what a
                // later run finds."
                // DL-06 (operator order 09.10.2026): this line used to read `_upInFlightDryRun` —
                // the UPLOAD dry-run flag. On a download run that flag is false, so the guard never
                // fired and the DOWNLOAD dry run marked every item it had only DESCRIBED as `Done`.
                // Measured on the test bench: a download dry run wrote 7 `Done` rows, exactly the 7
                // items it had printed a DRY-RUN line for, and the next real run skipped them — the
                // report-only mode consumed the work it was describing. That is the same UP-25 defect
                // the sibling upload branch had already been fixed for, which is why only one half
                // was repaired: an asymmetry that reads as correct on either side alone.
                if (_downInFlightDryRun) { break; }
                ApplyItem(queue, itemId, QueueItem.ItemState.Done);
                break;

            case Pipeline.DownloadPipeline.ItemOutcome.NotAvailable:
                // NOT a retry — the refetch interval delegates this (user decision).
                break;

            case Pipeline.DownloadPipeline.ItemOutcome.RealFailure:
                ApplyItem(queue, itemId, QueueItem.ItemState.Queued, bumpRetry: true);
                break;
        }
    }

    private void OnUploadItemResult(List<QueueItem> queue, string itemId, Pipeline.UploadPipeline.ItemOutcome outcome)
        => ApplyOutcomeUpload(queue, itemId, outcome);

    private void ApplyOutcomeUpload(List<QueueItem> queue, string itemId, Pipeline.UploadPipeline.ItemOutcome outcome)
    {
        switch (outcome)
        {
            case Pipeline.UploadPipeline.ItemOutcome.Done:
                // UP-25: same as the download side — a dry upload reports Done for items it only
                // described, and that must not remove them from the queue.
                if (_upInFlightDryRun) { break; }
                ApplyItem(queue, itemId, QueueItem.ItemState.Done, bumpRetry: false);
                break;
            case Pipeline.UploadPipeline.ItemOutcome.RealFailure:
                ApplyItem(queue, itemId, QueueItem.ItemState.Queued, bumpRetry: true);
                break;
            default:
                break; // NotAvailable: no retry semantics on upload
        }
    }

    private void ApplyItem(List<QueueItem> queue, string itemId, QueueItem.ItemState state, bool bumpRetry)
    {
        var qi = queue.FirstOrDefault(x => x.ItemId == itemId);
        if (qi == null || qi.State != QueueItem.ItemState.Queued)
        {
            return;
        }

        if (bumpRetry)
        {
            qi.Retries++;
            if (qi.Retries >= MaxRetries)
            {
                qi.State = QueueItem.ItemState.Purged;
                _purgedIds.Add(qi.ItemId);
                _purgedDirty = true;
                _logger.LogWarning("[Sub Scribe-Dispatch] Retry limit ({Max}) — purged: {Name}", MaxRetries, qi.Name);
            }
        }
        else if (state == QueueItem.ItemState.Done)
        {
            qi.State = QueueItem.ItemState.Done;
        }

        qi.ChangedUtc = DateTime.UtcNow;
    }

    private void ApplyItem(List<QueueItem> queue, string itemId, QueueItem.ItemState state)
    {
        ApplyItem(queue, itemId, state, bumpRetry: false);
    }

    // ────────────────────────────────────────────────────────────────────────
    //  DIRECTION FATE (for the two wait-only scheduled tasks)
    // ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// What the last cycle did to one direction: <c>deferred</c> when the quota/rate limit stopped
    /// it or the run lock pushed it forward, <c>cancelled</c> on a user stop, null when the
    /// direction ran without a special fate.
    /// </summary>
    /// <param name="upload">True for the upload direction.</param>
    /// <returns>Outcome word and detail, both possibly null.</returns>
    public (string? Outcome, string? Detail) GetDirectionOutcome(bool upload)
        => upload ? (_dirOutcomeUp, _dirDetailUp) : (_dirOutcomeDown, _dirDetailDown);

    /// <summary>
    /// The seeder's fate in the cycle that just ended, or null when it reported none. Read from
    /// memory rather than the database row: a pre-check skip leaves the stored row untouched, so
    /// the row can still carry the PREVIOUS cycle's fate.
    /// </summary>
    /// <returns>Outcome word and detail, both possibly null.</returns>
    public (string? Outcome, string? Detail) GetSeederOutcome() => (_seederOutcome, _seederDetail);

    /// <summary>
    /// True when THIS cycle held the download direction back for a spent allowance (LG-16).
    /// The direction ran nothing, so neither the waiting task nor the cycle-end writer may give it
    /// a row: a status with a timestamp would claim a run that never happened.
    /// </summary>
    /// <returns>True when the download was held by the allowance.</returns>
    public bool DownloadHeldByAllowance() => _downHeldByAllowance;

    // DL-07 (operator order 08.10.2026): "Api limit oder download limit voll, downloader startet
    // erst garnicht." The reason the download direction may not be filled/run this cycle, or null
    // when it may. Read once per cycle before the download seed and consulted exactly where
    // `config.DownloadEnabled` is consulted, so a spent allowance acts like the download switch
    // being off rather than like a decision the seeder makes.
    private string? _downloadAllowanceHeld;

    // LG-16 (operator decision 20.10.2026): "If nothing runs there is no status." A download
    // direction held back by a spent allowance runs NOTHING — no seed, no fetch, no queue work —
    // so it must not write a worker row either. The row used to be written with the cycle's
    // timestamp and the word "defer", which read as "a download run happened at 20:41 and was
    // deferred", while the statistics stayed at zero. The hold is logged; the row is left alone.
    private volatile bool _downHeldByAllowance;

    // True when THIS cycle already wrote a direction's own row (start AND finish). The waiting
    // task and the arrival path then leave that row alone — see FinishDirectionRow.
    /// <summary>CF-16: start of the running cycle — the identifier under which its numbers are booked.</summary>
    private System.DateTime _cycleStartedUtc;

    private bool _dirRowWrittenUp;
    private bool _dirRowWrittenDown;

    // LG-16 (operator order 12.12.2026: "then no 'still running' line can remain standing for hours
    // "): which direction row did THIS run open? Until now FinishDirectionRow closed
    // only when an outcome or a detail was present — a run that ended normally but set no sentence
    // left its row on "run" until the next process start entered it as a failure.
    // Measured on prod: start 20:08:52, closed only at 05:29 on restart, although the
    // run ended at 20:16 with "upload: finished". Whoever opens the row also closes it.
    private bool _dirStartedUp;
    private bool _dirStartedDown;

    // The current cycle's seeder accounting, one entry per leg. See PrepareCycleState for why.
    private int _seedLegsScanned;
    private bool _seedCoveredUp;
    private bool _seedCoveredDown;
    private int _seedQueuedUp;
    private int _seedQueuedDown;

    /// <summary>
    /// The seeder row's detail for the cycle so far, naming ONLY the directions the cycle's scans
    /// actually covered.
    /// <para>
    /// A gated scan is handed one direction and never fills the foreign queue, so formatting both
    /// counts unconditionally printed a structural `0` for the direction it never looked at — read
    /// as "nothing to do" when the truth is "not asked" (operator order 08.10.2026).
    /// </para>
    /// </summary>
    /// <returns>Detail text such as "5 upload queued" or "5 upload, 3 download queued".</returns>
    private string SeederQueuedDetail()
    {
        var parts = new System.Collections.Generic.List<string>(2);
        if (_seedCoveredUp)
        {
            parts.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} upload", _seedQueuedUp));
        }

        if (_seedCoveredDown)
        {
            parts.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} download", _seedQueuedDown));
        }

        return parts.Count == 0 ? "scan finished" : string.Join(", ", parts) + " queued";
    }

    /// <summary>
    /// Whether THIS cycle already wrote the given direction's row itself (start and finish).
    /// <para>
    /// The waiting scheduled tasks and the arrival path both used to write these rows after the
    /// whole cycle, which is why a direction stayed blue while its SIBLING ran: the download leg
    /// ended, nobody finished its row, and the upload leg then lit a second lamp. A row written by
    /// the direction itself is complete and must not be overwritten with a cycle-level summary.
    /// </para>
    /// </summary>
    /// <param name="upload">Direction to ask about.</param>
    /// <returns>True when this cycle already wrote that row.</returns>
    public bool DirectionRowWritten(bool upload) => upload ? _dirRowWrittenUp : _dirRowWrittenDown;

    /// <summary>
    /// LG-16: remembers that this run opened the direction row. The closer
    /// (<see cref="FinishDirectionRow"/>) then closes it even without its own outcome sentence —
    /// otherwise it stays on "run" until a process start wrongly enters it as a failure.
    /// </summary>
    /// <param name="upload">Direction whose row was opened.</param>
    internal void NoteDirectionRowOpened(bool upload)
    {
        if (upload)
        {
            _dirStartedUp = true;
        }
        else
        {
            _dirStartedDown = true;
        }
    }

    /// <summary>
    /// Writes a direction's row from ITS OWN result, start to finish — the row states what this
    /// direction did and nothing else.
    /// <para>
    /// Operator order 08.10.2026 ("every worker only reports itself"; "seeder gets blue only,
    /// download only download, upload only upload — as it is successive"). Called from
    /// <see cref="RunDirectionAsync"/>'s finally, so it runs on the success path, on a failure and
    /// on a cancellation; a direction that had nothing to say (its queue was empty, so no run ever
    /// began) leaves the row to the waiting task exactly as before.
    /// </para>
    /// </summary>
    /// <param name="upload">Direction whose run just ended.</param>
    private void FinishDirectionRow(bool upload)
    {
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            return;
        }

        // LG-16: if THIS run opened the row, it is also closed here — if need be with
        // a neutral sentence. The old early exit left exactly that case standing in which the run
        // ended normally but set no sentence of its own: the row stayed on "run", and the next
        // process start wrote "process ended mid-run" over it, although nothing had been cancelled.
        bool geoeffnet = upload ? _dirStartedUp : _dirStartedDown;
        var (outcome, detail) = GetDirectionOutcome(upload);
        if (outcome == null && detail == null && !geoeffnet)
        {
            // CF-18 (finding 13.12.2026, 15:36): a row can also have been opened by ANOTHER path —
            // for a manual run via the task, not via this dispatcher. The old
            // early exit then left it standing: the run ended cleanly at 15:02 ("upload: finished",
            // "cycle end"), the row stayed on "run", and the next process start wrote
            // "failed — process ended mid-run" over it. That is why the STORED
            // state now decides, not just this dispatcher's own note.
            var schluessel = upload ? Registry.WorkerRunRegistry.UploadWorkerKey : Registry.WorkerRunRegistry.DownloadWorkerKey;
            var gespeichert = plugin.WorkerRuns.Get(schluessel);
            if (gespeichert != null
                && !string.Equals(gespeichert.Outcome, Registry.WorkerRunRegistry.Outcome.Running, StringComparison.Ordinal))
            {
                // CF-18 (finding 13.12.2026, 16:42): the row still carried the old "failed" from the restart.
                // Two manual runs then ended cleanly with "0 upload queued" (16:26, 16:42) — and the
                // row stayed unchanged, because the early exit only took over OPEN rows.
                // A run that has run writes its result, even when it means "nothing to do".
                // Only a row that began AFTER this cycle start belongs to another run.
                if (gespeichert.Started.HasValue && _cycleStartedUtc != default)
                {
                    var fremderStart = gespeichert.Started.Value;
                    if (fremderStart.Kind == System.DateTimeKind.Local)
                    {
                        fremderStart = fremderStart.ToUniversalTime();
                    }
                    else if (fremderStart.Kind == System.DateTimeKind.Unspecified)
                    {
                        fremderStart = System.DateTime.SpecifyKind(fremderStart, System.DateTimeKind.Utc);
                    }

                    if (fremderStart > _cycleStartedUtc)
                    {
                        return; // a newer run owns the row — this one must not write over it
                    }
                }
            }
        }

        // A run that finished with nothing special to report is GREEN with its own one-line result;
        // a quota stop, a user stop or a failure keeps its own stronger word.
        var word = outcome ?? Registry.WorkerRunRegistry.Outcome.Ok;
        var text = detail ?? "run ended without a summary of its own";
        var dryRun = upload ? plugin.Configuration.DryRun : plugin.Configuration.DownloadDryRun;
        if (upload)
        {
            plugin.WorkerRuns.Finish(Registry.WorkerRunRegistry.UploadWorkerKey, "Upload", word, text, dryRun);
            _dirRowWrittenUp = true;
            _dirStartedUp = false;
        }
        else
        {
            plugin.WorkerRuns.Finish(Registry.WorkerRunRegistry.DownloadWorkerKey, "Download", word, text, dryRun);
            _dirRowWrittenDown = true;
            _dirStartedDown = false;
        }
    }

    /// <summary>
    /// Marks ONE direction's row as running, because that direction's own run is starting.
    /// <para>
    /// Operator order 08.10.2026: "seeder gets blue only, download only download, upload only
    /// upload — as it is successive." A direction must therefore never light up for work the seeder
    /// or its sibling is doing. Called from <see cref="RunDirectionAsync"/> at the moment the
    /// direction's own queue is prepared, not when the enclosing cycle starts.
    /// </para>
    /// </summary>
    /// <param name="upload">Direction whose run is starting.</param>
    // LG-16: the direction row is written by whoever owns the cycle — in the arrival case the dispatcher, not the waiting task.
    private static void MarkDirectionRunning(bool upload)
    {
        var runs = Plugin.Instance?.WorkerRuns;
        if (runs == null)
        {
            return;
        }

        if (upload)
        {
            runs.Start(Registry.WorkerRunRegistry.UploadWorkerKey, "Upload");
            ScribeEventDispatcher.Instance?.NoteDirectionRowOpened(upload: true);
        }
        else
        {
            runs.Start(Registry.WorkerRunRegistry.DownloadWorkerKey, "Download");
            ScribeEventDispatcher.Instance?.NoteDirectionRowOpened(upload: false);
        }
    }

    /// <summary>
    /// Sets a direction's detail WITHOUT touching its outcome — for a run that ended green and has
    /// no special fate of its own. A fate recorded deliberately (a quota stop, a user stop) is
    /// never overwritten, because <see cref="SetDirectionOutcome"/> owns both fields together and
    /// <see cref="CleanupDirectionQueue"/> runs after this.
    /// </summary>
    /// <param name="upload">Direction to record.</param>
    /// <param name="detail">This direction's own one-line result.</param>
    private void SetDirectionDetail(bool upload, string detail)
    {
        if (upload)
        {
            if (_dirOutcomeUp == null)
            {
                _dirDetailUp = detail;
            }
        }
        else if (_dirOutcomeDown == null)
        {
            _dirDetailDown = detail;
        }
    }

    /// <summary>
    /// Records the seeder's fate both in memory (for the waiting task) and in the database row
    /// (for the configuration page). Every seeder path must call this, including the ones that
    /// never scan — otherwise the row keeps a stale outcome.
    /// </summary>
    /// <param name="outcome">One of the <see cref="Registry.WorkerRunRegistry.Outcome"/> values.</param>
    /// <param name="detail">Short human-readable summary.</param>
    private void RecordSeeder(string outcome, string detail)
    {
        // A Both cycle scans the download leg and then finds the upload leg unchanged, whose pre-check
        // reports grey "no changes — scan skipped". That write used to REPLACE the scan's own numbers,
        // so a row claiming to summarise the cycle dropped the leg that actually ran and read as if the
        // cycle had found nothing. Once a leg of THIS cycle has scanned, a later grey verdict is logged
        // but does not take the row over; the numbers stay until the cycle ends.
        if (outcome == Registry.WorkerRunRegistry.Outcome.Skipped && _seedLegsScanned > 0)
        {
            LogUtil.Normal(_logger, "[Sub Scribe-Seed] leg skipped after a scan this cycle — seeder row keeps the scan's result ({Detail}).", detail);
            return;
        }

        _seederOutcome = outcome;
        _seederDetail = detail;
        Plugin.Instance?.WorkerRuns.Finish(Registry.WorkerRunRegistry.SeederKey, "Seeder", outcome, detail);
    }

    /// <summary>
    /// Writes the arrival cycle's direction rows, ranked by the same rule the waiting tasks use
    /// (<see cref="Registry.WorkerRunRegistry.DescribeCycle"/>), so a row reads identically whether
    /// an arrival or a schedule produced the cycle. Without it a quota stop or a failed arrival
    /// cycle would keep showing the previous run's green — exactly the blindness it fixes.
    /// </summary>
    /// <param name="dir">Direction this cycle works.</param>
    private void RecordArrivalDirectionFinish(CycleDirection dir)
    {
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            return;
        }

        var config = plugin.Configuration;
        var (seedOutcome, seedDetail) = GetSeederOutcome();

        // A DISABLED direction is not a green one. The arrival path leaves a switched-off direction
        // untouched — it has nothing to report — so DescribeCycle would fall through to `ok` and paint
        // "nothing happened here" as "this ran fine". The scheduled task records `skipped`/"disabled"
        // for exactly that case; the arrival path has to say the same thing.
        // Operator order 08.10.2026: a direction that RAN writes its own row, start to finish, and
        // this cycle-level write must leave it alone. What is left here is the case the direction
        // cannot report itself: its run never began (switched off, or nothing queued), where the row
        // would otherwise keep a stale outcome from a previous cycle.
        // LG-16 (operator decision 20.10.2026): nothing ran, so there is no status. Both blocks
        // below used to write a direction row for a direction that did NOTHING this cycle — the
        // switch being off ("skipped/disabled", which the lamps render as a grey "skip"), or a run
        // that never began, where DescribeCycle fell back to the SEEDER's sentence. A direction row
        // is now written by exactly one thing: its own run, when it begins. The cycle still says in
        // the log what it did not do, which is where a missing row has an explanation.
        if (dir != CycleDirection.UploadOnly && !_dirRowWrittenDown)
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe-Dispatch] download ran nothing this cycle ({Why}) — no worker row (LG-16).",
                config.AnyDownloadEnabled ? "run never began" : "switched off");
        }

        if (dir != CycleDirection.DownloadOnly && !_dirRowWrittenUp)
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe-Dispatch] upload ran nothing this cycle ({Why}) — no worker row (LG-16).",
                config.AnyUploadEnabled ? "run never began" : "switched off");
        }
    }

    /// <summary>
    /// Marks a FAILED cycle on the directions that have no fate of their own yet.
    /// <para>
    /// Belt and braces for failures outside a pipeline run (queue merge, save, follow-up). A fate
    /// that was already recorded deliberately — a quota stop, a user stop — is left alone: those
    /// describe what happened BEFORE the exception, and overwriting them would hide the root cause.
    /// </para>
    /// </summary>
    /// <param name="message">The exception message (kept for signature compatibility; the detail stays empty).</param>
    private void MarkCycleFailure(string message)
    {
        if (_dirOutcomeDown == null)
        {
            SetDirectionOutcome(upload: false, Registry.WorkerRunRegistry.Outcome.Failed, string.Empty);
        }

        if (_dirOutcomeUp == null)
        {
            SetDirectionOutcome(upload: true, Registry.WorkerRunRegistry.Outcome.Failed, string.Empty);
        }
    }

    private void SetDirectionOutcome(bool upload, string outcome, string detail)
    {
        if (upload)
        {
            _dirOutcomeUp = outcome;
            _dirDetailUp = detail;
        }
        else
        {
            _dirOutcomeDown = outcome;
            _dirDetailDown = detail;
        }
    }

    // ────────────────────────────────────────────────────────────────────────
    //  SEEDER CALL + QUEUE MERGE
    // ────────────────────────────────────────────────────────────────────────

    /// <param name="downloadAllowed">
    /// Whether the download queue may be filled this scan — the plain flag the seeder takes, exactly
    /// like its own <c>config.DownloadEnabled</c>. Lowered when SubDL reports no download allowance
    /// left (DL-07); the seeder never asks the API itself.
    /// </param>
    private async Task<bool> SeedAsync(string reason, System.Collections.Generic.ISet<string>? onlyLibraries = null, CycleDirection dir = CycleDirection.Both, bool precheck = false, System.Collections.Generic.ISet<string>? onlyItemIds = null, bool downloadAllowed = true)
    {
        // RT-04/LG-21: no library selected = there is nothing this seeder could look at, so it does
        // not even start. The same condition is checked again inside Scan(), but by then the run lock
        // is held, the pre-check has already walked the library for change stamps and the database has
        // been touched — all of it to arrive at "nothing to queue". Checked here it costs one lookup.
        //
        // GREY, not green: a scan that was never allowed to run must not read like one that ran and
        // found nothing. The wording matches Scan()'s own line so the two cannot be told apart in the
        // log either.
        if (LibraryScope.Create(_libraryManager, Plugin.Instance?.Configuration?.SelectedLibraries, _logger).IsEmpty)
        {
            LogUtil.Normal(_logger, "[Sub Scribe-Seed] No libraries selected — seeder not started ({Reason}).", reason);
            _lastSeedNewIdsUp.Clear();
            _lastSeedNewIdsDown.Clear();
            _lastSeedNewItems = 0;
            RecordSeeder(Registry.WorkerRunRegistry.Outcome.Skipped, "no libraries selected");
            return true; // nothing to seed; the directions have no work either
        }

        // Cross-run mutual exclusion via the single global block file (stale detection inside).
        if (!await Pipeline.PipelineRunLock.AcquireAsync(_logger, "seeder").ConfigureAwait(false))
        {
            // Overlap: another component holds the one global lock. Reschedule this
            // direction by JobSpacingMinutes instead of dropping the cycle
            // (rework 25.09.2026). Both-direction seeds arm each side separately.
            var spacingSeed = Math.Clamp(Plugin.Instance?.Configuration.JobSpacingMinutes ?? 15, 5, 120);
            if (dir != CycleDirection.UploadOnly)
            {
                ScribeSchedulerCoordinator.Instance?.ScheduleRecoveryFireAt(upload: false, DateTime.UtcNow.AddMinutes(spacingSeed));
            }

            if (dir != CycleDirection.DownloadOnly)
            {
                ScribeSchedulerCoordinator.Instance?.ScheduleRecoveryFireAt(upload: true, DateTime.UtcNow.AddMinutes(spacingSeed));
            }

            // Lock busy → the direction is pushed forward: a deferral, not a run. The seeder never
            // scanned, so it reports the same: YELLOW, because nothing is broken and it will retry.
            if (dir != CycleDirection.DownloadOnly)
            {
                SetDirectionOutcome(upload: true, Registry.WorkerRunRegistry.Outcome.Deferred, "run lock busy — rescheduled");
            }
            if (dir != CycleDirection.UploadOnly)
            {
                SetDirectionOutcome(upload: false, Registry.WorkerRunRegistry.Outcome.Deferred, "run lock busy — rescheduled");
            }
            RecordSeeder(Registry.WorkerRunRegistry.Outcome.Deferred, "run lock busy — rescheduled");
            LogUtil.Normal(_logger, "[Sub Scribe-Seed] Deferred by {Spacing} min — global run lock busy.", spacingSeed);
            return false;
        }

        try
        {
            if (_runActive)
            {
                // Seeder never overlaps a run (user decision 12.09.2026) — the
                // reseed step of the running cycle catches up. Deferred, not skipped: the work
                // is pending, not switched off.
                RecordSeeder(Registry.WorkerRunRegistry.Outcome.Deferred, "run in progress — reseed catches up");
                return false;
            }

            var config = Plugin.Instance!.Configuration;

            // (19.09.2026): a during-cycle arrival forces the next seed
            // Of EACH direction to do one real scan (bypasses the
            // pre-check, whose DateCreated/DateModified anchor misses fresh
            // imports whose media probe completes after the last scan stamp).
            // The item itself is a normal scan candidate; the probe has had the
            // debounce/cycle-runtime to finish, so IsUploadTodo/IsDownloadTodo
            // see the final stream list. The list is drained AFTER a successful
            // scan below (early returns here must not lose it).
            bool forcedScan;
            bool drainDuringCycle;
            lock (_lock)
            {
                drainDuringCycle = (_pendingDuringCycleIds?.Count ?? 0) > 0;
            }

            // RT-02: an explicit arrival id set is itself a reason to scan — the
            // DateCreated/DateModified pre-check would otherwise skip the scan and the
            // arrivals would never be looked at (the second direction of a follow-up
            // cycle sees an already-drained during-cycle list).
            // NOTE: the drain stays tied to drainDuringCycle, NOT to forcedScan —
            // otherwise an arrival cycle would clear the during-cycle list it is
            // itself filling while its scan runs, losing mid-scan arrivals.
            forcedScan = drainDuringCycle || onlyItemIds != null;
            if (forcedScan)
            {
                LogUtil.Normal(_logger, "[Sub Scribe-Seed] during-cycle arrival pending — forcing scan ({Reason}, dir {Dir}).", reason, dir);
            }

            // (15.09.2026): rounds 2..n run a cheap JF-DB pre-check
            // (newest item DateModified/DateCreated) against the last real
            // scan's start time; no change → skip the scan entirely. Round 1
            // and the first post-restart seed always scan (MinValue stamp).
            var lastStamp = dir == CycleDirection.UploadOnly ? _lastScanStampUpUtc
                          : dir == CycleDirection.DownloadOnly ? _lastScanStampDownUtc
                          : (_lastScanStampUpUtc > _lastScanStampDownUtc ? _lastScanStampUpUtc : _lastScanStampDownUtc);
            if (precheck && !forcedScan && lastStamp > DateTime.MinValue)
            {
                var newest = _seeder.MaxChangedUtc(config, onlyLibraries);
                if (newest <= lastStamp)
                {
                    _lastSeedNewIdsUp.Clear();
                    _lastSeedNewIdsDown.Clear();
                    _lastSeedNewItems = 0;
                    LogUtil.Detail(_logger, "[Sub Scribe-Seed] pre-check: no changes since {Stamp:HH:mm:ss} — skipped ({Reason}).", lastStamp.ToLocalTime(), reason);
                    // GREY, not green: the seeder did not scan — it looked, found no change and had
                    // nothing to do. Reporting "ok" here would read as a full scan.
                    RecordSeeder(Registry.WorkerRunRegistry.Outcome.Skipped, "no changes — scan skipped");
                    return true;
                }
                LogUtil.Detail(_logger, "[Sub Scribe-Seed] pre-check: changed {Newest:HH:mm:ss} — full scan ({Reason}).", newest.ToLocalTime(), reason);
            }

            // UP-29 (operator order 05.11.2026): "defer 15 min (from gui) when the seeder meets a
            // laufenden bib scan trifft" — waited in job-spacing steps, the setting that already
            // exists. The deferral happens BEFORE the scan and returns without touching the queues, the
            // scan stamps or the during-cycle list: the arrival stays remembered, the retry finds the
            // finished scan.
            if (TryDeferForLibraryScan(config, reason, dir))
            {
                return false;
            }

            DateTime scanStartedUtc = DateTime.UtcNow;
            LogUtil.Detail(_logger, "[Sub Scribe-Seed] start ({Reason}, dir {Dir}).", reason, dir);
            _lastSeedNewIdsUp.Clear();
            _lastSeedNewIdsDown.Clear();
            // The seeder is the longest part of a cycle and had NO row of its own, so the GUI showed
            // its work under the wait-only upload/download task (measured 30.09.2026: a 56-minute
            // scan while the GUI read "ok"). It records its own row here, before the scan, so a
            // restart mid-scan leaves a visible "run" instead of silence.
            var seederWorker = Plugin.Instance?.WorkerRuns;
            seederWorker?.Start(Registry.WorkerRunRegistry.SeederKey, "Seeder");
            SeedSnapshot snapshot;
            try
            {
                snapshot = _seeder.Scan(config, onlyLibraries, dir, onlyItemIds, downloadAllowed);

                // LG-05: hand the scan's writes to the statistics row. ADDED, not overwritten.
                // A scan does NOT always get a run: the direction ends before it when no arrivals
                // were queued ("no arrivals queued — no run") or when its queue holds nothing to do,
                // and the seeder has edited files either way. Assigning would let the NEXT scan's
                // number wipe the first one's before any run could report it — the work would then
                // be done on disk and absent from the statistics forever. Adding keeps it until a
                // run consumes it. Double counting is impossible: the counter is cleared exactly
                // once, by the writer, and only a scan adds to it.
                _pendingLanguageCodesAllocated += snapshot.LanguageCodesAllocated;
                // Accumulate the leg, then report the cycle's running total — see SeederQueuedDetail.
                // The gate mirrors the scan's own: a leg only counts the direction it was asked for,
                // because the foreign queue is left structurally empty by that gate.
                if (dir != CycleDirection.DownloadOnly)
                {
                    _seedCoveredUp = true;
                    _seedQueuedUp += snapshot.Upload.Count;
                }

                if (dir != CycleDirection.UploadOnly)
                {
                    _seedCoveredDown = true;
                    _seedQueuedDown += snapshot.Download.Count;
                }

                _seedLegsScanned++;
                RecordSeeder(Registry.WorkerRunRegistry.Outcome.Ok, SeederQueuedDetail());
            }
            catch (Exception ex)
            {
                // RED: the scan threw — the direction cannot run at all.
                RecordSeeder(Registry.WorkerRunRegistry.Outcome.Failed, ex.Message);
                throw;
            }

            // TM-27: correct library ids BEFORE merging the queues, so the pipelines of this cycle
            // see the corrected ids. The worker has its own row and never lets a failure stop the
            // seeder cycle.
            if (config.CorrectLibraryIdsEnabled)
            {
                var workerRuns = Plugin.Instance?.WorkerRuns;
                workerRuns?.Start(Registry.WorkerRunRegistry.LibraryIdsWorkerKey, "IDs");
                try
                {
                    var (checkedCount, correctedCount, _) = await _libraryIdsWorker
                        .RunAsync(snapshot.IdCandidates, config, CancellationToken.None)
                        .ConfigureAwait(false);
                    string detail = checkedCount == 0
                        ? "nothing to test"
                        : $"{correctedCount} id(s) corrected of {checkedCount} tested";
                    workerRuns?.Finish(Registry.WorkerRunRegistry.LibraryIdsWorkerKey, Registry.WorkerRunRegistry.Outcome.Ok, detail);
                }
                catch (Exception ex)
                {
                    workerRuns?.Finish(Registry.WorkerRunRegistry.LibraryIdsWorkerKey, Registry.WorkerRunRegistry.Outcome.Failed, ex.Message);
                    LogUtil.Normal(_logger, "[Sub Scribe-LibraryIds] worker failed: {Msg}", ex.Message);
                }
            }

            int newUp = MergeQueue(_uploadQueue, snapshot.Upload, _lastSeedNewIdsUp);

            // QA-04/QA-04: the queue per source comes from the ITEMS themselves, not from the last scan.
            // The queue is merged across scans; a map that only the fresh scan fills does not
            // know the older entries and lets them fall back to "all sources".
            RebuildUploadBySource();
            int newDown = MergeQueue(_downloadQueue, snapshot.Download, _lastSeedNewIdsDown);
            _lastSeedNewItems = newUp + newDown;
            SaveQueues();
            // This was a REAL scan — move the fast-path anchor forward.
            SaveSeedStamp(scanStartedUtc, dir);
            // The forced scan happened — drain the during-cycle list.
            lock (_lock)
            {
                if (drainDuringCycle)
                {
                    _pendingDuringCycleIds = null;
                    LogUtil.Normal(_logger, "[Sub Scribe-Seed] during-cycle arrival consumed — forced scan done ({Reason}, dir {Dir}).", reason, dir);
                }
            }
            // No candidate/queue counts in the log.
            LogUtil.Detail(_logger, "[Sub Scribe-Seed] done ({Reason}, dir {Dir}).", reason, dir);
            return true;
        }
        finally
        {
            Pipeline.PipelineRunLock.Release(_logger, "seeder");
        }
    }

    /// <summary>
    /// Merge rule: new candidates enter as Queued (unless already known);
    /// existing entries keep their retry counter and state. Since the 12.09.2026
    /// queue-file rework the queue holds only OPEN work (Queued/RealFailure) —
    /// finished items are removed at run end, so a removed item re-entering as
    /// Queued is EXPECTED: the refetch gate (searchTracker/IsDue) and the
    /// content registry decide whether it is actually worked on again.
    /// </summary>
    private int MergeQueue(List<QueueItem> queue, List<QueueItem> candidates, System.Collections.Generic.HashSet<string>? newIdsSink = null)
    {
        var known = queue.Select(x => x.ItemId).ToHashSet(System.StringComparer.OrdinalIgnoreCase);
        int added = 0;
        foreach (var c in candidates)
        {
            // Fix 13.09.2026: purged items never re-enter the queue (no
            // re-extract loop — the pipeline verdict was permanent).
            if (_purgedIds.Contains(c.ItemId))
            {
                LogUtil.PerItem(Plugin.Instance?.Configuration.LogMode ?? LogLevelMode.Normal, _logger,"[Sub Scribe-Seed] skip purged item: {Name}", c.Name);
                continue;
            }
            if (!known.Contains(c.ItemId))
            {
                queue.Add(c);
                added++;
                newIdsSink?.Add(c.ItemId); // Rev.3: sweep run scope = only the fresh arrivals
                continue;
            }

            // QA-04 (finding 16.11.2026, "Why do we still have so many stopped before
            // sending?"): an already queued item was NEVER refreshed here. An entry from a
            // version before QA-04 thus permanently carried no source statement, and the run kept asking
            // ALL sources for it — with a 38-track file that is 38 store queries for a source
            // that has nothing to do with the file anymore. The seeder's fresh answer replaces the old
            // statement; without a statement the old one stays (no guessing).
            var vorhanden = queue.First(x => string.Equals(x.ItemId, c.ItemId, StringComparison.OrdinalIgnoreCase));
            if (c.Sources != null && c.Sources.Count > 0)
            {
                vorhanden.Sources = c.Sources;
            }

            if (!string.IsNullOrEmpty(c.Path))
            {
                vorhanden.Path = c.Path;
            }

            if (!string.IsNullOrEmpty(c.Name))
            {
                vorhanden.Name = c.Name;
            }
        }
        return added;
    }

    // ────────────────────────────────────────────────────────────────────────
    //  PERSISTENCE
    // ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// QA-04: builds the queue per source from the items of the stored queue. Items without a statement (queue
    /// from a version before QA-04) stay without an entry — for them the run asks all
    /// enabled sources, as before, instead of guessing.
    /// </summary>
    private void RebuildUploadBySource()
    {
        var karte = new Dictionary<Configuration.SubtitleProvider, HashSet<string>>();
        foreach (var item in _uploadQueue)
        {
            if (item.Sources == null || item.Sources.Count == 0 || string.IsNullOrEmpty(item.ItemId))
            {
                continue;
            }

            foreach (var name in item.Sources)
            {
                if (!Enum.TryParse<Configuration.SubtitleProvider>(name, out var quelle))
                {
                    continue;
                }

                if (!karte.TryGetValue(quelle, out var menge))
                {
                    menge = new HashSet<string>(StringComparer.Ordinal);
                    karte[quelle] = menge;
                }

                menge.Add(item.ItemId);
            }
        }

        _uploadBySource = karte;
    }

    private sealed class QueueFile
    {
        public List<QueueItem> Upload { get; set; } = new();
        public List<QueueItem> Download { get; set; } = new();
    }

    private void LoadQueues()
    {
        // Load the last real seed-scan stamp (fast-path anchor).
        try
        {
            var stampPath = Path.Combine(Plugin.Instance!.DataFolderPath, SeedStampFileName);
            if (File.Exists(stampPath))
            {
                var parts = File.ReadAllLines(stampPath);
                // Legacy format (one line) sets both stamps; new format: line 1 = up, line 2 = down.
                if (parts.Length >= 2)
                {
                    _lastScanStampUpUtc = DateTime.Parse(parts[0].Trim(), null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();
                    _lastScanStampDownUtc = DateTime.Parse(parts[1].Trim(), null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();
                }
                else
                {
                    var legacy = DateTime.Parse(parts[0].Trim(), null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();
                    _lastScanStampUpUtc = legacy;
                    _lastScanStampDownUtc = legacy;
                }
            }
        }
        catch (Exception ex)
        {
            LogUtil.Detail(_logger, "[Sub Scribe-Dispatch] seed-scan stamp unreadable ({Msg}) — starting empty.", ex.Message);
        }

        try
        {
            if (!File.Exists(QueuePath))
            {
                return;
            }

            var file = JsonSerializer.Deserialize<QueueFile>(File.ReadAllText(QueuePath));
            if (file != null)
            {
                _uploadQueue = file.Upload ?? new List<QueueItem>();

                // QA-04: the sources per item stand ON the item and come back with the queue.
                RebuildUploadBySource();
                _downloadQueue = file.Download ?? new List<QueueItem>();
            }

            // Fix 13.09.2026: reload the purged tombstones (no re-seed of
            // permanently failed items after a restart).
            if (File.Exists(PurgedPath))
            {
                var purged = JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(PurgedPath), s_jsonOptions);
                if (purged != null)
                {
                    _purgedIds = new HashSet<string>(purged, System.StringComparer.OrdinalIgnoreCase);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Sub Scribe-Dispatch] Queue load failed: {Msg}", ex.Message);
        }
    }

    /// <summary>
    /// Persist the fast-path anchor (start time of the last real scan).
    /// Synchronous on purpose (called from async SeedAsync — CA1849 wants sync
    /// file IO out of async context; the 20-byte write is negligible but the
    /// analyzer is strict).
    /// </summary>
    private void SaveSeedStamp(DateTime stampUtc, CycleDirection dir)
    {
        // Rev.2: only the scanned direction moves its stamp. A
        // direction-scoped scan must not burn the other side's pre-check.
        if (dir != CycleDirection.DownloadOnly)
        {
            _lastScanStampUpUtc = stampUtc;
        }

        if (dir != CycleDirection.UploadOnly)
        {
            _lastScanStampDownUtc = stampUtc;
        }

        try
        {
            var stampPath = Path.Combine(Plugin.Instance!.DataFolderPath, SeedStampFileName);
            var tmp = stampPath + ".tmp";
            File.WriteAllText(tmp, _lastScanStampUpUtc.ToString("o") + "\n" + _lastScanStampDownUtc.ToString("o"));
            File.Move(tmp, stampPath, true);
        }
        catch (Exception ex)
        {
            LogUtil.Detail(_logger, "[Sub Scribe-Dispatch] seed-scan stamp save failed: {Msg}", ex.Message);
        }
    }

    private void SaveQueues()
    {
        try
        {
            // Tombstone prune removed (12.09.2026 rework): finished items are
            // removed at run end — this save only persists open work.

            var file = new QueueFile { Upload = _uploadQueue, Download = _downloadQueue };
            var tmp = QueuePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(file, s_jsonOptions));
            File.Move(tmp, QueuePath, true);

            // Fix 13.09.2026: persist the purged tombstones alongside the queues.
            if (_purgedDirty)
            {
                var purgedTmp = PurgedPath + ".tmp";
                File.WriteAllText(purgedTmp, JsonSerializer.Serialize(_purgedIds, s_jsonOptions));
                File.Move(purgedTmp, PurgedPath, true);
                _purgedDirty = false;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Sub Scribe-Dispatch] Queue save failed: {Msg}", ex.Message);
        }
    }

    /// <summary>
    /// RT-05: re-read cycle-queues.json from disk (called after a database reset —
    /// the reset wiped the file, the in-memory copy must go too).
    /// </summary>
    public void ReloadQueues()
    {
        lock (_lock)
        {
            _uploadQueue = new List<QueueItem>();
            _downloadQueue = new List<QueueItem>();
        }

        LoadQueues();
        LogUtil.PerItem(Plugin.Instance?.Configuration.LogMode ?? LogLevelMode.Normal, _logger,"[Sub Scribe-Dispatch] Queues reloaded (reset): {Up} up / {Down} down.", _uploadQueue.Count, _downloadQueue.Count);
    }

    /// <summary>
    /// UP-31: aborts the currently running cycle's pipeline runs (user stop via
    /// the Jellyfin scheduled-task cancel button). The cycle unwinds gracefully:
    /// the active run stops like a quota stop (remaining items stay due/queued),
    /// further seed rounds are skipped, and the direction rows are marked Cancelled
    /// with an empty detail.
    /// </summary>
    public void RequestUserStop(string reason)
    {
        lock (_lock)
        {
            if (!_cycleActive)
            {
                return;
            }
            _userStopActive = true;
        }
        SetDirectionOutcome(upload: true, Registry.WorkerRunRegistry.Outcome.Cancelled, string.Empty);
        SetDirectionOutcome(upload: false, Registry.WorkerRunRegistry.Outcome.Cancelled, string.Empty);
        try { _stopCts.Cancel(); } catch (ObjectDisposedException)
        {
            // _stopCts already disposed during shutdown — the caller only needs the cancellation signal once.
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _libraryManager.ItemAdded -= OnItemAdded;
        // SR-27: the host is taking the plugin down. A scan that is still running must not start
        // another item — its media-source reads fail on the disposed provider and each such item
        // would drop out of the queue without a word.
        ScribeScanStop.Signal();
        _debounceTimer?.Dispose();
        _timerArmed = false;
        _arrivalDueUtc = null;
        _cts.Cancel();
        _cts.Dispose();
        if (Instance == this)
        {
            Instance = null;
        }
    }
}
