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
// Queue seeder (RT-05, user decision 12.09.2026): scans the library and fills
// the upload/download queues as plain candidates. Knows NOTHING about runs —
// the dispatcher owns run sequencing; this file only scans and merges.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Pipeline;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

using Jellyfin.Plugin.SubScribe.Language;
using Jellyfin.Plugin.SubScribe.Data;
using Jellyfin.Plugin.SubScribe.Configuration;

namespace Jellyfin.Plugin.SubScribe.ScheduledTasks;

/// <summary>
/// What one sidecar observation pass produced. CF-21: the pass no longer renames anything, so the
/// number of renamed files is gone with the act.
/// </summary>
/// <param name="Rows">Registry rows created or changed.</param>
public readonly record struct SidecarObservation(int Rows);

/// <summary>Result of one seeder pass: fresh candidate lists per direction.</summary>
public sealed class SeedSnapshot
{
    /// <summary>Library candidates for the upload queue.</summary>
    public List<QueueItem> Upload { get; } = new();

    /// <summary>
    /// QA-04 (operator question 16.11.2026: "So why don't we make a queue per source?"): the
    /// upload queue PER SOURCE. <see cref="Upload"/> stays the union and therefore the list of
    /// items the run touches at all; here it says WHICH source queued which item.
    /// </summary>
    public Dictionary<Configuration.SubtitleProvider, HashSet<string>> UploadBySource { get; } = new();

    /// <summary>Library candidates for the download queue.</summary>
    public List<QueueItem> Download { get; } = new();

    /// <summary>
    /// LG-05: language codes this scan WROTE into media containers. Carried on the snapshot because
    /// the count is produced by the scan and consumed by the statistics row, which is written from
    /// the dispatcher — the seeder has no other channel to the row.
    /// </summary>
    public int LanguageCodesAllocated { get; set; }

    /// <summary>
    /// TM-27: candidates for the library id correction worker. Collected during the same library walk
    /// so the worker does not need a second enumeration.
    /// </summary>
    public List<LibraryIdCandidate> IdCandidates { get; } = new();
}

/// <summary>One queue entry (shared by seeder and dispatcher).</summary>
public sealed class QueueItem
{
    /// <summary>Queue states: waiting, processed, or dropped after retry limit.</summary>
    public enum ItemState
    {
        /// <summary>Waiting to be processed by the pipeline.</summary>
        Queued,

        /// <summary>Processed successfully — tombstone, skipped by future seeds.</summary>
        Done,

        /// <summary>Purged (retry limit / manual) — tombstone, skipped by future seeds.</summary>
        Purged,
    }

    /// <summary>Jellyfin item id.</summary>
    public string ItemId { get; set; } = string.Empty;

    /// <summary>Media file path (existence check).</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Display name (log only).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Consecutive REAL-failure counter (max 3 → purge).</summary>
    public int Retries { get; set; }

    /// <summary>Queue state (done/purged act as tombstones the seeder skips).</summary>
    public ItemState State { get; set; } = ItemState.Queued;

    /// <summary>
    /// QA-04: which sources queued this item — on the item itself, so the statement survives a
    /// restart together with the stored queue. Before, it hung next to the queue as a map and knew
    /// only the last scan; items from an earlier scan therefore fell back to "all sources",
    /// and a tvst file again reported SubDL as open (measured 16.11.2026: 116 files with
    /// "subdl open" against 67 SubDL entries in the queue). Stored as a name, not as a number: a
    /// reordering of the enumeration must not reinterpret the stored queue.
    /// </summary>
    public List<string> Sources { get; set; } = new();

    /// <summary>Item creation time (UTC) — LIFO sort key for seeding (RT-05).</summary>
    public DateTime SortCreatedUtc { get; set; }

    /// <summary>Last state change (UTC, for tombstone pruning).</summary>
    public DateTime ChangedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Library seeder: one pass over the selected libraries, every Movie/Episode with
/// an existing media file becomes a queue candidate. Pure producer — the dispatcher
/// merges the snapshot into the persisted queues (retry counters and tombstones
/// are preserved there).
/// </summary>
/// ST-12: persistent state is split by the kind of thing described (section 3.18).
public sealed class ScribeSeeder
{
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly ILogger _logger;
    private readonly TmdbImdbResolver _tmdb;

    /// <summary>Initializes the seeder.</summary>
    public ScribeSeeder(ILibraryManager libraryManager, IMediaSourceManager mediaSourceManager, ILoggerFactory loggerFactory, TmdbImdbResolver tmdb)
    {
        _libraryManager = libraryManager;
        _mediaSourceManager = mediaSourceManager;
        _tmdb = tmdb;
        _logger = loggerFactory.CreateLogger("Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSeeder");
    }

    /// <summary>
    /// Scans the selected libraries and returns candidates per direction.
    /// <paramref name="onlyLibraries"/> (event path, user decision 12.09.2026):
    /// when non-empty, ONLY items of these library names are scanned — the
    /// dispatcher passes the libraries of the changed items (grows per event,
    /// caps back to "all" above the targeted-set limit). Null/empty = all
    /// selected libraries.
    /// Order (user decision 12.09.2026): LIFO (DateCreated descending); items
    /// WITHOUT imdb AND tmdb id go artificially to the queue END (same partition
    /// Rule as the pipeline's ladder).
    /// </summary>
    /// <summary>
    /// (15.09.2026, user request): cheap pre-check for seed rounds 2..n —
    /// the newest library-side change timestamp (JF housekeeping: item
    /// DateModified/DateCreated from the server DB, no file walk). Compared
    /// against the previous real scan's start time; unchanged libraries let the
    /// dispatcher skip the expensive scan entirely. Pure-DB: fast even for
    /// large libraries.
    /// </summary>
    public DateTime MaxChangedUtc(Configuration.PluginConfiguration config, System.Collections.Generic.ISet<string>? onlyLibraries = null)
    {
        DateTime max = DateTime.MinValue;
        try
        {
            // RT-04 (24.09.2026): same hard scope as Scan() — otherwise the
            // pre-check sees changes in NON-selected libraries, reports
            // "changed" and forces a full scan that then filters everything
            // out. Correct result, wasted work.
            // RT-03: the scope is PATH-based (see LibraryScope) so nested
            // library selections resolve correctly.
            var scope = LibraryScope.Create(_libraryManager, config.SelectedLibraries, _logger);
            if (scope.IsEmpty)
            {
                return DateTime.MinValue;
            }

            // Event path: only the named libraries (resolved the same way, so a
            // nested selection is filtered by its subtree, not by a name that
            // never matches).
            LibraryScope? eventScope = null;
            if (onlyLibraries is { Count: > 0 })
            {
                eventScope = LibraryScope.Create(_libraryManager, onlyLibraries, _logger);
            }

            var query = new InternalItemsQuery(null)
            {
                IncludeItemTypes = new[] { Jellyfin.Data.Enums.BaseItemKind.Movie, Jellyfin.Data.Enums.BaseItemKind.Episode },
                Recursive = true,
                IsVirtualItem = false
            };

            foreach (var item in _libraryManager.GetItemList(query))
            {
                if (item is not (Movie or Episode))
                {
                    // LG-09: a discarded entry without a row cannot be told from "nothing found"
                    // — the reason belongs in the log.
                    LogUtil.Detail(_logger, "[Sub Scribe-Seed] skip \"" + item.Name + "\" — type " + item.GetType().Name + " is neither movie nor episode");
                    continue;
                }

                if (!scope.Contains(item))
                {
                    LogUtil.Detail(_logger, "[Sub Scribe-Seed] skip \"" + Path.GetFileName(item.Path ?? item.Name) + "\" — path outside the selected libraries [" + string.Join(",", config.SelectedLibraries) + "]");
                    continue;
                }

                if (eventScope != null && !eventScope.Contains(item))
                {
                    continue;
                }

                var mod = item.DateModified.ToUniversalTime();
                var created = item.DateCreated.ToUniversalTime();
                if (mod > max) { max = mod; }
                if (created > max) { max = created; }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Sub Scribe-Seed] Change pre-check failed ({Msg}) — forcing full scan.", ex.Message);
            return DateTime.MaxValue; // safe direction: pre-check never skips
        }

        return max;
    }

    /// <summary>
    /// RT-02: the arrival-scope decision, extracted so it is testable without the
    /// Jellyfin host. Null set = no narrowing (schedule/manual: full coverage).
    /// </summary>
    /// <param name="itemId">Candidate item id.</param>
    /// <param name="onlyItemIds">The arrived ids, or null for a full run.</param>
    /// <returns>True when the item must be skipped for this run.</returns>
    public static bool SkipForArrivalScope(string itemId, System.Collections.Generic.ISet<string>? onlyItemIds)
        => onlyItemIds != null && !onlyItemIds.Contains(itemId);

    /// <param name="downloadAllowed">
    /// Whether the download direction may be filled this scan. A plain flag handed in from
    /// outside, exactly like <c>config.DownloadEnabled</c> and for the same reason: the seeder does
    /// not decide policy, it fills queues. The dispatcher lowers it when SubDL has no download
    /// allowance left (DL-07) — the seeder never asks the API itself.
    /// </param>
    public SeedSnapshot Scan(Configuration.PluginConfiguration config, System.Collections.Generic.ISet<string>? onlyLibraries = null, ScribeEventDispatcher.CycleDirection dir = ScribeEventDispatcher.CycleDirection.Both, System.Collections.Generic.ISet<string>? onlyItemIds = null, bool downloadAllowed = true)
    {
        var snapshot = new SeedSnapshot();
        string dirLabel = dir switch
        {
            ScribeEventDispatcher.CycleDirection.UploadOnly => "upload",
            ScribeEventDispatcher.CycleDirection.DownloadOnly => "download",
            _ => "both"
        };
        LogUtil.Normal(_logger, "[Sub Scribe-Seed] scan started ({Direction})", dirLabel);


        // RT-03: requirement marker added for traceability.
        // RT-03: selected libraries resolve to their media PATHS, so a
        // selection also covers a library nested inside another one.
        var scope = LibraryScope.Create(_libraryManager, config.SelectedLibraries, _logger);

        // RT-04 (24.09.2026): the selected-library scope is a HARD gate for
        // every trigger. Before this, only the event path filtered by library
        // (via onlyLibraries); a scheduled/manual run passed null and scanned
        // the whole server. The pipeline's own CollectItems() masked the
        // damage locally, but the queue filled with items no pipeline would
        // ever work (measured: 913 queued for a 26-item test library).
        if (scope.IsEmpty)
        {
            LogUtil.Normal(_logger, "[Sub Scribe-Seed] No libraries selected — nothing to queue.");
            return snapshot;
        }

        // Event path: filter to the changed libraries' subtrees.
        LibraryScope? eventScope = null;
        if (onlyLibraries is { Count: > 0 })
        {
            eventScope = LibraryScope.Create(_libraryManager, onlyLibraries, _logger);
        }

        // The whole scan is ONE unit of work: every observation it records is committed once at the
        // end instead of once per row. Measured live (08.10.2026): 9 644 single-row commits at a flat
        // 45 ms each made a pass that queued 0 items take 496 s. Readers inside this pass are not
        // affected — they go through the per-area row cache — so only the file's write frequency
        // changes. The open sits AFTER the early return above, so no exit can leave it unbalanced.
        var scanDb = Plugin.Instance?.SharedDbContext;
        scanDb?.BeginBatch();

        try
        {
            var query = new InternalItemsQuery(null)
            {
                IncludeItemTypes = new[] { Jellyfin.Data.Enums.BaseItemKind.Movie, Jellyfin.Data.Enums.BaseItemKind.Episode },
                Recursive = true,
                IsVirtualItem = false
            };

            // CF-18 (request 13.12.2026: "to what extent can the seeding process be optimised"):
            // an idle pass cost 5:51 for "0 upload queued" — without a measurement every optimisation
            // would be guesswork. Seven numbers per scan, one line at the end, no behaviour changed.
            _scanRegistry = null;   // CF-20: one fresh registry access per scan
            Registry.ContentHashRegistry.ResetGateStats();   // CF-20
            var profile = new ScanProfile
            {
                AllocatedAtStart = GC.GetTotalAllocatedBytes(false), // RT-10
                ProbeStart = Data.StoreProbe.Take(),             // LG-07
            };
            var listTact = System.Diagnostics.Stopwatch.StartNew();
            var itemList = _libraryManager.GetItemList(query);
            profile.EnumerateMs += listTact.ElapsedMilliseconds;

            // UP-49: load the marks ONCE for the whole run. The per-file window (ST-50) was
            // right idea, but only one file wide; in a run that is ~11,000 queries for nothing.
            long beforeIndex = listTact.ElapsedMilliseconds;
            var markIndex = System.Diagnostics.Stopwatch.StartNew();
            int markRows = Data.SourceStore.BeginScanMarks(Plugin.Instance?.SharedDbContext);
            LogUtil.Normal(
                _logger,
                "[Sub Scribe-Seed] mark index: {Rows} mark(s) loaded once for the whole scan in {Ms} ms (UP-49).",
                markRows, markIndex.ElapsedMilliseconds);

            // UP-49: the same for the refusals — the source check asked for them per track and source
            // by starts-with/ends-against the table (110 s per run).
            var refusalIndex = System.Diagnostics.Stopwatch.StartNew();
            int refusalRows = Registry.SourceRefusalStore.BeginScanRefusals(Plugin.Instance?.SharedDbContext?.Context);
            LogUtil.Normal(
                _logger,
                "[Sub Scribe-Seed] refusal index: {Rows} refusal(s) loaded once for the whole scan in {Ms} ms (UP-49).",
                refusalRows, refusalIndex.ElapsedMilliseconds);

            int total = itemList.Count;
            foreach (var item in itemList)
            {
                profile.Items++;

                // CF-18: write progress into the running line every 250 entries. A scan
                // over 2 649 entries takes six minutes; without this line, "running" cannot be
                // told from the outside apart from a hung line.
                if (profile.Items % 250 == 0)
                {
                    Plugin.Instance?.WorkerRuns.NoteProgress(
                        Registry.WorkerRunRegistry.SeederKey,
                        $"scanning {profile.Items} of {total}");
                }

                var itemTakt = System.Diagnostics.Stopwatch.StartNew();

                // SR-27 (measured 04.12.2026): a scan that was running when Jellyfin disposed the
                // plugin went on for the rest of the library, and from that moment on every item
                // failed on the disposed service provider — 721 items in one minute, all of them
                // silently missing from the queue. The brake lives in ScribeScanStop and is set by
                // the dispatcher's Dispose; leaving here costs nothing, the next scan does the work.
                if (ScribeScanStop.IsSignalled)
                {
                    LogUtil.Normal(_logger, "[Sub Scribe-Seed] scan stopped — the plugin is going down (SR-27); the remaining items are work for the next scan.");
                    break;
                }

                if (item is not (Movie or Episode))
                {
                    continue;
                }

                // RT-02: an on-arrival run works ONLY the items that actually
                // arrived. The set is passed by the dispatcher for the event and
                // follow-up triggers — a scheduled or manual run passes null and
                // keeps scanning the whole selection (the user's full-coverage path).
                if (SkipForArrivalScope(item.Id.ToString(), onlyItemIds))
                {
                    continue;
                }

                // RT-04: hard scope — an item outside the selected libraries
                // never enters a queue, whatever triggered this scan.
                // RT-03: matched by PATH, so a nested selection works.
                if (!scope.Contains(item))
                {
                    continue;
                }

                string? mediaPath = item.Path;
                if (string.IsNullOrEmpty(mediaPath))
                {
                    continue;
                }

                // TM-27: collect id-correction candidates during the same walk. The worker will test
                // each item's ids against TMDb by title and year before the pipelines of this cycle run.
                var idCandidate = LibraryIdsWorker.FromItem(item);
                if (idCandidate != null)
                {
                    snapshot.IdCandidates.Add(idCandidate);
                }

                // ST-08 (operator decision 15.12.2026: "The jf database is there for that"): no
                // File.Exists on the media file. Whether the item exists is
                // stated by Jellyfin — the second opinion from disk was a panic brake against
                // a window in which the database lags behind anyway, and cost
                // 2,748 stats per run.

                var qi = new QueueItem
                {
                    ItemId = item.Id.ToString(),
                    Path = mediaPath,
                    Name = item.Name ?? System.IO.Path.GetFileName(mediaPath)
                };

                //  (measured 24.11.2026): ONE stream look and ONE directory look per item.
                // Before, the scan asked Jellyfin's stream list up to six times per item (twice here,
                // once per source in UploadTodoSources, once in the download gate) and read the loose
                // .srt directories up to nine times. Upload scan: 209.8 s / 2,500 items (84 ms), pure
                // download scan: 75.1 s (30 ms) — the difference was exactly that repeated work.
                // The list is the same within one scan: Jellyfin caches it, which is why passing it
                // on changes nothing in the result (see the note in AllocateMissingLanguageCodes).
                // ST-08: ONE directory look per item. It feeds the observation (which read it
                // itself until now) and the gate (which read a second one); the run then reads the
                // rows from the store. Measured: four directory queries per item, three of them
                // duplicated within seconds.
                long beforeSidecar = itemTakt.ElapsedMilliseconds;
                // ST-08: the sidecars come from Jellyfin's tracks (external subtitles with a
                // path), not from the directory. No file system access in the scan.
                var sidecarListing = Registry.SidecarNaming.FromStreams(
                    _mediaSourceManager.GetMediaStreams(item.Id));
                profile.SidecarMs += itemTakt.ElapsedMilliseconds - beforeSidecar;
                var itemStreams = new StreamProbe(_mediaSourceManager, item.Id);
                // ST-08: record what the container CARRIES before deciding anything about it.
                // The embedded area's only writer was the upload pipeline, so with the shipped
                // default (UploadEnabled=false) no row existed and the HI reader (ST-07) answered
                // "absent" forever for tracks that were right there. The scan already walks every
                // item and the streams are cheap here; the write is idempotent after the first pass.
                // RT-08: the same for the loose .srt files beside the media.
                long beforeObserve = itemTakt.ElapsedMilliseconds;
                ObserveSidecarFacts(mediaPath, sidecarListing);
                // CF-25: the pass reports two numbers; the rename count is what the statistics line
                // shows. `Rows` is not counted there — registry rows are bookkeeping, not work the
                // operator asked about.
                _ = ObserveSidecarFacts(mediaPath); // CF-21: nothing is renamed any more, so nothing to count
                profile.ObserveMs += itemTakt.ElapsedMilliseconds - beforeObserve;

                // QA-02 (user decision 30.09.2026): allocate missing language codes BEFORE the
                // queue decision. This is a seeder job and not a pipeline job, and the order is the
                // reason: `IsDownloadTodo` below asks `MissingLanguagesOf`, which reads the language
                // of a track through `LanguageMapper` — for an untagged or `und` track that answer
                // is "not present", so the item is queued and searched for a language its container
                // demonstrably carries. Only a resolution that has already happened can change that
                // answer. The pipeline's own gate stays for the upload direction and for a directed
                // download fire, where the seeder did not run.
                // LG-05: the return value is the number of codes WRITTEN (0 in a dry run or with
                // the switch off), and it goes on the snapshot because only the dispatcher may
                // write the statistics row.
                long beforeAlloc = itemTakt.ElapsedMilliseconds;
                snapshot.LanguageCodesAllocated += AllocateMissingLanguageCodes(mediaPath, item, itemStreams);
                profile.AllocMs += itemTakt.ElapsedMilliseconds - beforeAlloc;

                // Event path: only the changed libraries (user decision 12.09.2026,
                // extended 12.09.2026: targeted growth — each changed library JOINS
                // the set instead of widening to "all"). RT-03: subtree match,
                // so a nested selection filters by its own path.
                if (eventScope != null && !eventScope.Contains(item))
                {
                    continue;
                }

                // RT-05: carry DateCreated for the LIFO ordering (separate field —
                // ChangedUtc stays the tombstone clock).
                qi.SortCreatedUtc = item.DateCreated.ToUniversalTime();

                // 12.09.2026 (user decision): the seeder only queues ACTUAL todo —
                // items the pipelines would skip locally (settled uploads, refetch
                // gap, nothing-missing downloads, QA-exhausted) never enter the
                // queue. Defense in depth stays: the pipelines keep their checks.
                // 13.09.2026 (user decision): a directed cycle seeds ONLY its
                // direction — an upload-button fire must not fill the download
                // queue (and vice versa).
                // DL-07 (operator order 08.10.2026): the download queue fills exactly like the
                // download switch allows it. `downloadAllowed` is that same kind of flag — lowered
                // by the dispatcher when SubDL has no download allowance left — so a spent limit
                // keeps items out of the queue the way switching the direction off does.
                // TM-14: queuing asks the DIRECTION, not SubDL — otherwise a run fills with
                // SubDL and leaves tvst on an empty queue (measured 15.11.2026: "0 download queued"
                // although 27 episodes without ES subtitles were sitting there). `downloadAllowed` only says
                // whether the SubDL account may still; if another source is there, it does not stop queuing.
                bool downloadQueueable = config.AnyDownloadEnabled
                    && (downloadAllowed || Sources.SourceRegistry.FamilySeriesDownloadOn(config));
                long beforeDownTor = itemTakt.ElapsedMilliseconds;
                bool downloadTodo = dir != ScribeEventDispatcher.CycleDirection.UploadOnly
                    && downloadQueueable
                    && IsDownloadTodo(item, mediaPath, config, itemStreams, sidecarListing);
                profile.DownloadGateMs += itemTakt.ElapsedMilliseconds - beforeDownTor;
                if (downloadTodo)
                {
                    snapshot.Download.Add(Clone(qi));
                }

                if (LogUtil.DetailEnabled)
                {
                    LogUtil.Detail(
                        _logger,
                        "[Sub Scribe-Seed] queue \"" + Path.GetFileName(mediaPath) + "\" — direction=" + dir
                        + ", downloadQueueable=" + downloadQueueable + ", todo=" + downloadTodo
                        + ", downloadAllowed=" + downloadAllowed + ", anyDownloadEnabled=" + config.AnyDownloadEnabled
                        + (downloadTodo ? " → queued" : " → NOT queued"));
                }

                long beforeUpTor = itemTakt.ElapsedMilliseconds;
                bool upGateRun = dir != ScribeEventDispatcher.CycleDirection.DownloadOnly && config.AnyUploadEnabled;
                profile.UploadTorStart = upGateRun;
                if (upGateRun)
                {
                    // : the loose file list ONCE per item — and only here, because only the
                    // upload branch needs it (a pure download scan must not touch the directories).
                    // The moment is part of the promise: AFTER the renaming above, otherwise
                    // old names would be queried. Before, every source (up to three) and every
                    // branch in UploadTodoFor asked the same directories again — up to nine
                    // passes per item, measured 209.8 s against 75.1 s at 2,500 items.
                    long beforeLoose = itemTakt.ElapsedMilliseconds;
                    var itemLoose = Pipeline.UploadPipeline.FindLooseSrts(mediaPath);
                    profile.LooseMs += itemTakt.ElapsedMilliseconds - beforeLoose;
                    long beforeSources = itemTakt.ElapsedMilliseconds;
                    // QA-04: the queue is filled per source. An item that only tvst still needs
                    // then stands only in the tvst queue — SubDL and mst no longer hold it open.
                    // CF-20: ONE hash per episode, afterwards only passed through.
                    string? episodeHash = null;
                    long beforeHash = itemTakt.ElapsedMilliseconds;
                    try
                    {
                        // RT-10 (operator 16.12.2026: "It is a waste for a small
                        // task"): the scan built a NEW ContentHashRegistry per item — and every
                        // fresh access reads the file-hash table again. CF-20 had already stopped
                        // that for the source check but left the line before it in place;
                        // measured, the scan thus cost 604 s for 2,771 titles (218 ms per title, of which
                        // 489 s in the source check). Now ONE access applies per scan.
                        episodeHash = (_scanRegistry ??= new Registry.ContentHashRegistry(Plugin.Instance!.SharedDbContext))
                            .GetMediaHash(mediaPath);
                    }
                    catch (Exception ex)
                    {
                        LogUtil.Detail(_logger, "[Sub Scribe-Seed] media hash not readable for {File}: {Msg}",
                            System.IO.Path.GetFileName(mediaPath), ex.Message);
                    }

                    profile.HashMs += itemTakt.ElapsedMilliseconds - beforeHash;

                    // ST-50: the marks of THIS item are loaded once, in one query per source table —
                    // the source check then answers every mark question from that load. Measured
                    // 25.12.2026: 26,028 single lookups at 12.3 ms each (LG-07).
                    Data.SourceStore.BeginItemMarks(Plugin.Instance!.SharedDbContext, episodeHash);
                    List<Configuration.SubtitleProvider> todoSources;
                    try
                    {
                        todoSources = UploadTodoSources(item, mediaPath, config, itemStreams, itemLoose, episodeHash);
                    }
                    finally
                    {
                        Data.SourceStore.EndItemMarks();
                    }

                    profile.SourcesMs += itemTakt.ElapsedMilliseconds - beforeSources;
                    profile.GateItems++;
                    if (todoSources.Count > 0)
                    {
                        var entry = Clone(qi);
                        entry.Sources = todoSources.Select(source => source.ToString()).ToList();
                        snapshot.Upload.Add(entry);
                        if (!string.IsNullOrEmpty(qi.ItemId))
                        {
                            foreach (var source in todoSources)
                            {
                                if (!snapshot.UploadBySource.TryGetValue(source, out var itemQuantity))
                                {
                                    itemQuantity = new HashSet<string>(StringComparer.Ordinal);
                                    snapshot.UploadBySource[source] = itemQuantity;
                                }

                                itemQuantity.Add(qi.ItemId);
                            }
                        }
                    }
                }

                if (upGateRun)
                {
                    profile.UploadGateMs += itemTakt.ElapsedMilliseconds - beforeUpTor;
                }

                profile.LoopMs += itemTakt.ElapsedMilliseconds;
            }

            Data.SourceStore.EndScanMarks(); // UP-49
            Registry.SourceRefusalStore.EndScanRefusals(); // UP-49

            // RT-05: LIFO + id-less partition (user decision 12.09.2026).
            foreach (var list in new[] { snapshot.Download, snapshot.Upload })
            {
                var (withIds, withoutIds) = PartitionByIds(list, config);
                list.Clear();
                list.AddRange(withIds);
                list.AddRange(withoutIds);
            }

            // Operator order 08.10.2026: name ONLY the directions this scan covered. The scan is
            // gated to one direction and leaves the foreign queue structurally empty, so formatting
            // both counts unconditionally printed a hard `0` for the direction it was never asked
            // about — read as "nothing to do" when the truth is "not asked".
            bool coversUp = dir != ScribeEventDispatcher.CycleDirection.DownloadOnly;
            bool coversDown = dir != ScribeEventDispatcher.CycleDirection.UploadOnly;
            string covered = coversUp && coversDown
                ? string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} upload, {1} download queued", snapshot.Upload.Count, snapshot.Download.Count)
                : coversUp
                    ? string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        "{0} upload queued{1}",
                        snapshot.Upload.Count,
                        PerSourceSummary(snapshot))
                    : string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} download queued", snapshot.Download.Count);
            LogUtil.Normal(_logger, "[Sub Scribe-Seed] scan finished ({Direction}) — {Covered}", dirLabel, covered);
            profile.Log(_logger, dirLabel);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Sub Scribe-Seed] Library scan failed: {Msg}", ex.Message);
        }
        finally
        {
            // Commit even on the failure path: the observations recorded before it threw are as true
            // as the ones before a clean end, and dropping them would make the next pass redo them.
            scanDb?.EndBatch();

            // ST-47: the scan is the last work of this run — so the context releases its
            // rows here and compacts. Without this call, memory stayed allocated after a seeder run
            // while download and upload had already returned theirs.
            scanDb?.ReleaseTracker();

            // ST-47: the scan's index hangs on no row any more. If it stayed,
            // seeder and registry would hold the track table of their generation forever.
            _scanRegistry?.ForgetIndexes();
            Qa.QaGates.ReleaseDetector(); // UP-46
            _scanRegistry = null;
        }

        return snapshot;
    }

    private (List<QueueItem> With, List<QueueItem> Without) PartitionByIds(List<QueueItem> items, Configuration.PluginConfiguration config)
    {
        var with = new List<QueueItem>();
        var without = new List<QueueItem>();
        foreach (var qi in items)
        {
            // Parity: no imdb AND no tmdb id → back of the queue (the pipeline
            // would spend its 15-min metadata ladder on them). Episodes: series ids
            // count.
            var item = GetItem(qi.ItemId);
            var (imdb, tmdb, _, _, _) = ResolveIdsOf(item);
            if (string.IsNullOrWhiteSpace(imdb) && string.IsNullOrWhiteSpace(tmdb))
            {
                without.Add(qi);
            }
            else
            {
                with.Add(qi);
            }
        }

        // LIFO within both partitions (newest first).
        with.Sort((a, b) => b.SortCreatedUtc.CompareTo(a.SortCreatedUtc));
        without.Sort((a, b) => b.SortCreatedUtc.CompareTo(a.SortCreatedUtc));
        return (with, without);
    }

    private BaseItem? GetItem(string itemId)
    {
        try
        {
            return _libraryManager.GetItemById(Guid.Parse(itemId));
        }
        catch
        {
            return null;
        }
    }

    private (string?, string?, int, int, bool) ResolveIdsOf(BaseItem? item)
    {
        return ResolveIdsOfAsync(item).GetAwaiter().GetResult();
    }

    private async Task<(string?, string?, int, int, bool)> ResolveIdsOfAsync(BaseItem? item)
    {
        var (imdb, tmdb, season, episode, isSeries) = ResolveIdsOfCore(item);
        if (!string.IsNullOrWhiteSpace(imdb) || !string.IsNullOrWhiteSpace(tmdb) || item == null)
        {
            return (imdb, tmdb, season, episode, isSeries);
        }

        // TMDb fallback: when no provider id is present, try a title search.
        if (!_tmdb.IsConfigured)
        {
            return (null, null, season, episode, isSeries);
        }

        string? title = null;
        int? year = null;
        string? mediaPath = null;
        switch (item)
        {
            case Episode ep:
                title = ep.Series?.Name;
                mediaPath = ep.Path;
                if (ep.Series?.ProductionYear is > 0)
                {
                    year = ep.Series.ProductionYear;
                }

                break;
            case Movie movie:
                title = movie.Name;
                mediaPath = movie.Path;
                if (movie.ProductionYear is > 0)
                {
                    year = movie.ProductionYear;
                }

                break;
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            return (null, null, season, episode, isSeries);
        }

        try
        {
            // TM-05 (27.09.2026): the FILE NAME decides type and title before TMDB is
            // asked, exactly as TM-07 established for the pipeline. ResolveIdsOfCore reads
            // `movie.Name` for a Movie, and for an episode that Jellyfin imported as a Movie
            // that name IS the raw file name ("Reacher.S03E01") — the typed search below
            // then asks search/movie for a file name and finds nothing, while the type it
            // assumed came from the library that TM-05/TM-07 stopped trusting.
            bool nameSaysSeries = isSeries;
            if (mediaPath is { Length: > 0 })
            {
                var parsed = MediaNameParser.Parse(mediaPath);
                if (parsed.IsSeries)
                {
                    nameSaysSeries = true;
                    if (parsed.Title is { Length: >= 2 } parsedTitle)
                    {
                        title = parsedTitle;
                    }

                    if (parsed.Year is int py && py > 0)
                    {
                        year = py;
                    }

                    if (!isSeries)
                    {
                        isSeries = true; // the name knows the type, Jellyfin did not
                        season = parsed.Season ?? season;
                        episode = parsed.Episode ?? episode;
                    }
                }
            }

            // Type-neutral first (TMDB decides the type), typed search as the second rung
            // where a known type plus the year is the sharper query.
            var multi = await _tmdb.ResolveByMultiSearchAsync(title, year, nameSaysSeries, default).ConfigureAwait(false);
            if (multi.Found)
            {
                return (multi.Imdb, multi.Tmdb, season, episode, multi.IsSeries);
            }

            var (resolvedImdb, resolvedTmdb) = await _tmdb.ResolveImdbByTitleAsync(title, year, nameSaysSeries, default).ConfigureAwait(false);
            return (resolvedImdb, resolvedTmdb, season, episode, nameSaysSeries);
        }
        catch (Exception ex)
        {
            LogUtil.Detail(_logger, ex, "[Sub Scribe-Seeder] TMDb fallback failed for {Title}", title);
        }

        return (null, null, season, episode, isSeries);
    }

    private (string?, string?, int, int, bool) ResolveIdsOfCore(BaseItem? item)
    {
        switch (item)
        {
            case Episode ep:
                string? seriesImdb = null;
                string? seriesTmdb = null;
                ep.Series?.ProviderIds?.TryGetValue("Imdb", out seriesImdb);
                ep.Series?.ProviderIds?.TryGetValue("Tmdb", out seriesTmdb);
                return (seriesImdb, seriesTmdb, ep.ParentIndexNumber ?? 0, ep.IndexNumber ?? 0, true);
            case Movie movie:
                string? imdb = null;
                string? tmdb = null;
                movie.ProviderIds?.TryGetValue("Imdb", out imdb);
                movie.ProviderIds?.TryGetValue("Tmdb", out tmdb);
                return (imdb, tmdb, 0, 0, false);
            default:
                return (null, null, 0, 0, false);
        }
    }

    // RT-03 (24.09.2026): the old parent-walk / name-only resolvers
    // (IsInSelectedLibrary / IsInLibrary) are GONE — replaced by LibraryScope,
    // which matches the item PATH against the selected libraries' locations and
    // therefore also works when libraries are nested. Do not re-add a
    // name-only scope check: it silently selects nothing for an inner library.

    // ── Seeder prefilter (12.09.2026, user decision "only actual todo in queue") ──

    /// <summary>
    /// True when the download pipeline would actually work on this item: id
    /// resolvable (including TMDb fallback), refetch gap elapsed, at least one
    /// target language missing that is not QA-exhausted.
    /// </summary>
    private bool IsDownloadTodo(
        BaseItem item,
        string mediaPath,
        Configuration.PluginConfiguration config,
        StreamProbe? probe = null,
        IReadOnlyList<(string Path, string? langCode, bool HearingImpaired, bool Forced)>? sidecarListing = null)
    {
        try
        {
            var db = Plugin.Instance!.SharedDbContext;
            var targetRaw = TargetLanguagesOf(config);
            var gateListing = LogGateListing(item, mediaPath, config, sidecarListing, targetRaw);

            // TM-07 (27.09.2026, user decision "take the id resolution out of the
            // prefilter"): the id gate is GONE. It asked ResolveIdsOf, which for an item
            // Jellyfin typed as a Movie looks up the raw item name ("Reacher.S03E01")
            // and finds nothing — with DownloadRequireImdb on, such an item never
            // reached the queue, so the pipeline's own ladder (file-name parse plus
            // TYPE-NEUTRAL TMDb search/multi) could never run. Measured 27.09.2026 on
            // the test library: 44 items, 23 with ids, 21 without — 0 of the 21 were
            // queued. The pipeline keeps the fail-closed decision: an item that stays
            // id-less is skipped there (SkippedNoId, no-id requeue), not here.

            // DL-28: refetch gate.
            var searchTracker = new Registry.DownloadSearchTracker(db);
            // RS-17: the gate asks the SOURCE stamps. Without this list the old
            // overall stamp would still decide, and an entry that no source ever saw would drop out here already.
            var enabled = Sources.SourceRegistry.Seats
                .Where(seat => Sources.SourceSwitches.DownloadOn(seat.Key, config))
                .Select(seat => seat.Key)
                .ToList();
            var gap = ScribeDownloadTask.IntervalToGap(config.RefetchInterval);
            bool due = searchTracker.IsDue(item.Id.ToString(), gap, targetRaw, null, enabled);
            if (!due)
            {
                LogUtil.Detail(
                    _logger,
                    "[Sub Scribe-Seed] gate \"" + Path.GetFileName(mediaPath) + "\" — due=false (refetch window "
                    + gap + ", sources [" + string.Join(",", enabled) + "]) → not queued");
                return false;
            }

            // DL-21 (operator order 08.10.2026): the QA retry limit is the FIT's budget, so it no
            // longer drops a pair out of the open list. A pair whose candidates were all gate-rejected
            // stays open and is searched again — the burned-release memory (ST-12) keeps the run from
            // re-fetching the same discards, and the download budget (DL-01) bounds each run.
            var open = OpenPairsOf(item, mediaPath, targetRaw, config.DownloadOnlyMissing, probe, gateListing);
            LogUtil.Detail(
                _logger,
                "[Sub Scribe-Seed] gate \"" + Path.GetFileName(mediaPath) + "\" — due=true, onlyMissing="
                + config.DownloadOnlyMissing + ", targets raw [" + string.Join(",", targetRaw) + "] → canon ["
                + CanonicalTargetList(config) + "], required " + RequiredPairs(config).Count + " pair(s), open "
                + open.Count
                + (open.Count == 0 ? " → nothing to do" : " → " + string.Join(", ", open.ConvertAll(p => p.ToString()))));
            return open.Count > 0;
        }
        catch (Exception ex)
        {
            // LG-09: this branch used to return true without a trace — an item could be queued
            // without a single line saying why. Fail-open stays, silence does not.
            LogUtil.Detail(
                _logger,
                "[Sub Scribe-Seed] gate \"" + Path.GetFileName(mediaPath) + "\" — prefilter EXCEPTION, queued fail-open: "
                + ex.GetType().Name + ": " + ex.Message);
            return true; // prefilter failure → treat as todo (pipeline decides)
        }
    }

    /// <summary>
    /// LG-09 (diagnostics, operator instruction 15.12.2026): one debug line per item that shows EXACTLY the
    /// evidence on which the download gate decided — where the file list came from
    /// (caller snapshot or directory), how many entries it had, what each name yielded,
    /// and in which state the directory itself was. That distinguishes a stale list from a
    /// parser misfire: the line carries number AND names, an empty or
    /// truncated list is visible instead of guessed.
    /// <para>
    /// The return value is the list the gate uses: under Debug it is read ONCE and
    /// passed on, instead of twice here and in <see cref="OpenPairsOf"/>.
    /// </para>
    /// </summary>
    private IReadOnlyList<(string Path, string? langCode, bool HearingImpaired, bool Forced)>? LogGateListing(
        BaseItem item,
        string mediaPath,
        Configuration.PluginConfiguration config,
        IReadOnlyList<(string Path, string? langCode, bool HearingImpaired, bool Forced)>? sidecarListing,
        IReadOnlyList<string> targetRaw)
    {
        if (!LogUtil.DetailEnabled)
        {
            return sidecarListing;
        }

        // ST-08: no more fallback directory read. The scan builds the list from Jellyfin's
        // tracks; if it is missing, the line says so and does not guess.
        bool fromCaller = sidecarListing != null;
        var listing = sidecarListing ?? new List<(string Path, string? langCode, bool HearingImpaired, bool Forced)>();

        const int shown = 12;
        int take = Math.Min(listing.Count, shown);
        var parts = new List<string>(take);
        for (int i = 0; i < take; i++)
        {
            var e = listing[i];
            parts.Add(
                Path.GetFileName(e.Path) + " => " + (e.langCode ?? "<none>")
                + (e.HearingImpaired ? "+HI" : string.Empty)
                + (e.Forced ? "+forced" : string.Empty));
        }

        string dirState;
        try
        {
            var info = new DirectoryInfo(Path.GetDirectoryName(mediaPath) ?? ".");
            dirState = info.Exists
                ? "dir=exists, lastWriteUtc=" + info.LastWriteTimeUtc.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + "Z"
                : "dir=MISSING";
        }
        catch (Exception ex)
        {
            dirState = "dir=unreadable (" + ex.GetType().Name + ")";
        }

        LogUtil.Detail(
            _logger,
            "[Sub Scribe-Seed] gate \"" + Path.GetFileName(mediaPath) + "\" — item=" + item.Id
            + ", kind=" + item.GetType().Name + ", path=\"" + mediaPath + "\", " + dirState
            + ", listingSource=" + (fromCaller ? "caller-snapshot" : "directory")
            + ", entries=" + listing.Count
            + ", targets raw [" + string.Join(",", targetRaw) + "] → canon [" + CanonicalTargetList(config) + "]"
            + ", onlyMissing=" + config.DownloadOnlyMissing
            + ", hearImpaired=" + config.DownloadHearingImpaired
            + ", autoSync=" + config.QaDownloadAutoSync
            + ", required=" + RequiredPairs(config).Count + " pair(s)"
            + (listing.Count > shown
                ? " | first " + shown + ": " + string.Join(" | ", parts)
                : " | " + (parts.Count == 0 ? "(no sidecars seen)" : string.Join(" | ", parts))));

        return listing;
    }

    /// <summary>LG-09: the target languages in house form, as the comparison sees them.</summary>
    private static string CanonicalTargetList(Configuration.PluginConfiguration config)
        => string.Join(
            ",",
            TargetLanguagesOfStatic(config).Select(l => LanguageMapper.Canonical(l) ?? l));

    /// <summary>LG-09: the mandatory pairs the gate checks against (language plus HI variant).</summary>
    private static List<Registry.SubtitleRef> RequiredPairs(Configuration.PluginConfiguration config)
        => Registry.SubtitleRef.Required(TargetLanguagesOfStatic(config), config.DownloadHearingImpaired);

    private static List<string> TargetLanguagesOfStatic(Configuration.PluginConfiguration config)
        => (config.DownloadLanguages ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.ToUpperInvariant())
            .Distinct()
            .ToList();

    /// <summary>
    /// True when the upload pipeline would actually work on this media file FOR AT LEAST ONE SOURCE.
    /// <para>
    /// TM-14 (measured 15.11.2026, 16:04): here "already uploaded" was asked SOURCE-BLIND —
    /// <c>ArePositionsTerminal</c> and <c>CountKnownPairs</c> read <c>Status=Uploaded</c>, and that means
    /// "uploaded somewhere". A run that had uploaded 27 embedded FR tracks via SubDL found
    /// every track done afterwards, queued 0 episodes ("scan finished (upload) — 0 upload queued"), and
    /// the second endpoint never got its own attempt. Now it is asked PER SOURCE: the item is
    /// todo as soon as ONE source does not yet carry its own mark (TM-12/TM-13).
    /// </para>
    /// <para>
    /// The language stays the source's business: no language or codec mapping is decided
    /// here (user instruction 15.11.2026: "But keep it tvst specific. The other mapping is subdl
    /// specific."). tvst maps in its client, SubDL in its own — the chain asks there.
    /// </para>
    /// </summary>
    private bool IsUploadTodo(BaseItem item, string mediaPath, Configuration.PluginConfiguration config) =>
        UploadTodoSources(item, mediaPath, config).Count > 0;

    /// <summary>
    /// QA-04: which sources would have queued this item for themselves. The same question as
    /// <see cref="IsUploadTodo"/>, only with the answer instead of a yes/no — the queue is kept
    /// per source so that one source does not hold the item open for another.
    /// </summary>
    /// <param name="item">The library item.</param>
    /// <param name="mediaPath">Path of the media file.</param>
    /// <param name="config">Plugin configuration.</param>
    /// <returns>The sources that still have something to do for this item.</returns>
    private List<Configuration.SubtitleProvider> UploadTodoSources(
        BaseItem item,
        string mediaPath,
        Configuration.PluginConfiguration config,
        StreamProbe? probe = null,
        List<(string Path, string langCode, bool HearingImpaired, bool Forced)>? loose = null,
        string? knownHash = null)
    {
        var offen = new List<Configuration.SubtitleProvider>();
        try
        {
            // TM-14: only sources that really take part — switch AND configuration (TM-01).
            // A source the chain skips anyway must not fill the queue.
            // TM-14/TM-07: and only the address of the family that carries this media type — the type
            // comes from the STORE, no longer from the Jellyfin type alone (see MediaKindFor).
            bool? isSeries = MediaKindFor(item, mediaPath);
            var dropouts = new List<string>();
            foreach (var source in UploadSources(config, isSeries))
            {
                if (UploadTodoFor(item, mediaPath, config, source, probe, loose, knownHash, dropouts))
                {
                    offen.Add(source);
                }
            }

            // UP-49: reasons only for an item that HAS work — otherwise the scan says nothing about it.
            if (offen.Count > 0)
            {
                foreach (string row in dropouts)
                {
                    LogUtil.Detail(_logger, row);
                }
            }

            return offen; // empty means: every source that took part has its mark
        }
        catch
        {
            // prefilter failure → treat as todo (pipeline decides) for ALL sources
            return UploadSources(config, null);
        }
    }

    /// <summary>
    /// TM-07 (user decision 15.11.2026: "Yes, determine the type from tmdb"): the media type for
    /// the question WHICH address of the tvst family is responsible — the STORE first, Jellyfin's type only
    /// as a fallback.
    /// <para>
    /// WHY THE STORE IS THE BETTER SOURCE: the pipelines' resolution overwrites Jellyfin's type
    /// (file name, then TMDb) and writes the result via
    /// <c>ContentHashRegistry.PatchMediaMetadata</c> into the media row — the enqueuer only ever read
    /// the item and never saw the correction. Measured 15.11.2026: Jellyfin carries the episode as a movie, TMDb
    /// says series → only the movie address was considered, an open tvst source never got the item;
    /// conversely an address that could never be served was queued anew in every scan (no-op runs).
    /// </para>
    /// <para>
    /// THE ACCESS STAYS CHEAP: <see cref="Registry.ContentHashRegistry.MediaKindIsSeries"/> is ONE
    /// query over the primary key per item, without a network call and without a TMDb request; the media hash
    /// comes from the same OSHash cache that the enqueuer asks anyway in <see cref="UploadTodoFor"/>.
    /// What the row does not prove, it does not prove — then the store answers <c>null</c>.
    /// </para>
    /// <para>
    /// AND THE PROMISE STAYS: if the type is neither proven in the store nor readable on the item, this
    /// method returns <c>null</c>, and <see cref="UploadSources"/> then leaves BOTH addresses standing —
    /// "rather one item too many" (TM-14/TM-14).
    /// </para>
    /// </summary>
    /// <param name="item">Jellyfin item, the fallback source.</param>
    /// <param name="mediaPath">Path of the media file; its OSHash forms the key of the media row.</param>
    /// <returns>True for a series, false for a movie, null when neither says anything.</returns>
    private static bool? MediaKindFor(BaseItem item, string mediaPath)
    {
        var stored = StoredMediaKind(mediaPath);
        if (stored.HasValue)
        {
            return stored;
        }

        return item is Episode ? true : item is Movie ? false : null;
    }

    /// <summary>
    /// TM-07: the media row as a statement about the type, without network and without file content.
    /// <para>
    /// An error here must not stop the scan or claim a type: then "the store says
    /// nothing" applies, and <see cref="MediaKindFor"/> falls back to Jellyfin's type.
    /// </para>
    /// </summary>
    /// <param name="mediaPath">Path of the media file.</param>
    /// <returns>True/false per the store, null when the store proves nothing.</returns>
    private static bool? StoredMediaKind(string mediaPath)
    {
        try
        {
            var registry = new Registry.ContentHashRegistry(Plugin.Instance!.SharedDbContext);
            return registry.MediaKindIsSeries(registry.GetMediaHash(mediaPath));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// TM-14: the sources that really take part in the upload — the same double question that the chain asks
    /// before the start of every source (<see cref="Configuration.PluginConfiguration.IsUploadEnabled"/>
    /// and <see cref="Configuration.PluginConfiguration.IsConfiguredForUpload"/>), here for the queue.
    /// <para>
    /// TM-14/TM-07: the media type is asked along — a series goes to tvsubtitles.net, a movie to
    /// moviesubtitles.org. A queue that counts the foreign address queues the same file in every
    /// run again, although that address can never get it. The type comes from the store, otherwise
    /// from Jellyfin (<see cref="MediaKindFor"/>); if it is proven nowhere, both addresses
    /// stay standing.
    /// </para>
    /// </summary>
    /// <param name="config">Configuration to read the two switches from.</param>
    /// <param name="isSeries">True for a series, false for a movie, null when not readable.</param>
    /// <returns>The sources that may take part in this upload direction.</returns>
    private static List<Configuration.SubtitleProvider> UploadSources(
        Configuration.PluginConfiguration config, bool? isSeries = null)
    {
        // CF-23: the sources come from the SEATS of the registry — capability (can upload?), media type
        // and switch are stated by the sources themselves. A new source appears here without change.
        var sources = new List<Configuration.SubtitleProvider>();
        foreach (Sources.SourceCapabilities seat in Sources.SourceRegistry.Seats
                     .Where(seat => seat.CanUpload)
                     .Where(seat => isSeries is not { } art || seat.Serves(art))
                     .Where(seat => Sources.SourceSwitches.UploadOn(seat.Key, config)))
        {
            if (Api.Endpoints.Provenance.Provider(seat.Key) is { } source && config.IsConfiguredForUpload(source))
            {
                sources.Add(source);
            }
        }

        return sources;
    }

    /// <summary>
    /// True when the upload pipeline would actually work on this media file FOR THIS SOURCE.
    /// Mirrors the file-level fast paths (): fully settled embedded
    /// streams — settled FOR THIS SOURCE — or a complete known-pairs set without loose sidecars → skip.
    /// Loose sidecars keep the item as todo — the pipeline owns their checks.
    /// </summary>
    /// <param name="item">Jellyfin item.</param>
    /// <param name="mediaPath">Media file path.</param>
    /// <param name="config">Configuration (same reader as the queue gate).</param>
    /// <param name="source">The source this answer is about.</param>
    /// <returns>True when this source still has something to do here.</returns>
    /// <summary>
    /// QA-04: the queue per source in the scan line — "61 tvsubtitles, 92 subdl" instead of a bare
    /// number. Without this breakdown the number does not say whom it means.
    /// </summary>
    /// <param name="snapshot">The scan result.</param>
    /// <returns>A suffix like " (tvsubtitles 61, subdl 92)", empty when nothing is queued.</returns>
    private static string PerSourceSummary(SeedSnapshot snapshot)
    {
        if (snapshot.UploadBySource.Count == 0)
        {
            return string.Empty;
        }

        var parts = snapshot.UploadBySource
            .OrderByDescending(paar => paar.Value.Count)
            .Select(paar => string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "{0} {1}",
                Api.Endpoints.Provenance.Name(paar.Key),
                paar.Value.Count));
        return " (" + string.Join(", ", parts) + ")";
    }

    private bool UploadTodoFor(
        BaseItem item,
        string mediaPath,
        Configuration.PluginConfiguration config,
        Configuration.SubtitleProvider source,
        StreamProbe? probe = null,
        List<(string Path, string langCode, bool HearingImpaired, bool Forced)>? loose = null,
        string? knownHash = null,
        List<string>? dropouts = null)
    {
        try
        {
            var db = Plugin.Instance!.SharedDbContext;

            // LG-09: every silent exit names its reason. Without this line, "0 upload
            // queued" cannot be told from "nothing to check".
            // UP-49 (operator 27.12.2026: "A title where nothing is open should not appear in the seeder
            // at all — no line, no task"): the reason line is buffered while the sources are
            // asked. Only when THIS item really has work (at least one source answers yes) the reasons of
            // the other sources are printed. An item with nothing to do leaves no line at all.
            bool Nein(string reason, string file)
            {
                string row = "[Sub Scribe-Seed] skip \"" + file + "\" — " + reason + " [LG-09]";
                if (dropouts is not null)
                {
                    dropouts.Add(row);
                }
                else
                {
                    LogUtil.Detail(_logger, row);
                }

                return false;
            }

            // CF-20: ONE registry (and thus ONE OshashCache) per scan. Before, every call built
            // its own, and every fresh cache re-read the file-hash table —
            // at ~4,000 calls per scan that is the difference between 198 s and under one
            // second. The cache is DB-backed but must be the same instance to have any effect.
            var registry = _scanRegistry ??= new Registry.ContentHashRegistry(db);

            // UP-36: the upload todo must count against the same stream snapshot the pipeline
            // head later walks. The probe is a scan-wide cache, but between seed and run the
            // _mediaSourceManager view can refresh the container, so positions must not be taken
            // from a potentially stale enumeration. Using the same live source closes the gap that
            // kept a position "open" in the seeder while the pipeline silently discarded it.
            var allSubs = _mediaSourceManager.GetMediaStreams(item.Id)?
                .Where(s => s.Type == MediaStreamType.Subtitle && !s.IsExternal)
                .ToList() ?? new List<MediaStream>();
            // ST-07/ST-06: a forced track is not upload work — asked through the ONE predicate
            // (IsDialogueStream), so the prefilter, the pipeline and the language gate cannot drift
            // apart on what counts as a track worth publishing.
            var textStreams = allSubs
                .Where(Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsDialogueStream)
                .ToList();

            if (textStreams.Count == 0)
            {
                var looseOnly = loose ?? Pipeline.UploadPipeline.FindLooseSrts(mediaPath);
                if (looseOnly.Count == 0)
                {
                    return Nein("no embedded text stream and no loose srt", Path.GetFileName(mediaPath));
                }

                string looseHash = knownHash ?? registry.GetMediaHash(mediaPath);
                if (looseHash == null)
                {
                    return true;
                }

                return SidecarsNeedWork(looseOnly, looseHash, source);
            }

            // CF-20: the media hash is computed ONCE per episode (caller) and only
            // passed in here. Before, EVERY source fetched its own ContentHashRegistry with its own
            // empty Oshash cache — and every one of those instances re-read the file. Measured:
            // 198 s for 1,626 episodes; with a warm cache the same scan took 0.8 s.
            string? mediaHash = knownHash ?? registry.GetMediaHash(mediaPath);
            if (mediaHash == null)
            {
                return true;
            }

            // UP-36/UP-36 (operator decision 16.11.2026: "And the queue is only built from files
            // whose source stamp is not closed?"): the queue arises from the open stamp.
            // If the file is closed for this source — stamp present and track signature unchanged — it is
            // not even queued here: no entry, no extraction, no API call. Exactly
            // that makes the full pass cheap without needing a second (incremental) mode.
            // The signature counts PAIRS, not tracks (UP-36), and the question is the same
            // one the head of the run asks (IsCompleteFor).
            // UP-36/UP-36 (operator correction 17.11.2026): signature and stamp ask PER TRACK, not per
            // (language, HI) pair — the verdicts in the store hang on the position. The same signature as in the
            // head of the run, otherwise one writes what the other does not read (PositionSignatureOf).
            var seedPosen = textStreams
                .Select(s => (
                    Position: allSubs.FindIndex(x => x == s),
                    Language: Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical(s.Language) ?? string.Empty,
                    Hi: Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsHearingImpairedStream(s)))
                .Where(p => p.Position >= 0)
                .ToList();
            if (registry.IsCompleteFor(
                    mediaHash, source, Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry.PositionSignatureOf(seedPosen)))
            {
                return Nein("file mark closed for this source (IsCompleteFor)", Path.GetFileName(mediaPath));
            }

            // ============================================================
            // QA-13 (operator instruction 16.11.2026: "Check already in the seeder whether language / sub
            // is already marked as uploaded. If yes skip. Check for subdl and tvst,
            // each its own queue"): the SITE's language applies here already, not only in the
            // chain (there since QA-13). If the site carries NONE of the tagged languages of this file,
            // it can never get anything here — its mark stays empty forever, and the entry
            // stood in its queue in every run anyway (measured 16.11.: Cunk on Cinema
            // S01E01–E06, 6 entries, 22 languages each, 8 of them ID/HE/NO/TH/VI/HR/TL/ET, which tvst
            // does not carry — 156 self-echo lines, 0 real uploads).
            // Untagged tracks keep the entry open: their language is only known after
            // extraction, and nothing is guessed.
            // The rest of the check stays unchanged — the marks per source are still read by
            // ArePositionsTerminalFor/CountKnownPairsFor (TM-14).
            // ============================================================
            // CF-23: the check applies to every source that carries a CLOSED language list — the
            // source's language statement says so itself (SubDL carries none and stays open).
            if (Sources.SourceRegistry.Seat(Api.Endpoints.SourceOrder.KeyOf(source))?.Language?.Supported is not null)
            {
                bool anyUntagged = textStreams.Any(s => string.IsNullOrWhiteSpace(s.Language));
                bool anyCarried = textStreams.Any(s =>
                {
                    if (string.IsNullOrWhiteSpace(s.Language))
                    {
                        return false;
                    }

                    string? mapped = LanguageMapper.MapToSubdl(s.Language) ?? s.Language;
                    // SR-15: the SOURCE's language statement, not its HTTP client's table.
                    return Sources.SourceLanguages.NimmtSprache(
                        Api.Endpoints.SourceOrder.KeyOf(source), mapped);
                });
                if (!anyUntagged && !anyCarried)
                {
                    return Nein("source does not carry any of the tagged languages", Path.GetFileName(mediaPath));
                }
            }

            // Parity: settled positions skip the embedded walk. Loose sidecars
            // DO keep their own checks — but those are pure registry lookups
            // (IsUploadedTo / RejectedReason per language, zero I/O), so the seeder
            // runs them here too (user request 13.09.2026: seeder decides the
            // sidecars directly). Only a sidecar that is neither uploaded (to THIS
            // source) nor rejected keeps the item as todo.
            // TM-14: "settled" means "done for THIS source" — a terminal row reads
            // Status=Uploaded and thus "uploaded somewhere"; ArePositionsTerminalFor asks the
            // source's own mark (TM-12/TM-13) and lets a discarded track count for all.
            if (registry.ArePositionsTerminalFor(mediaHash, textStreams.Select(s => allSubs.FindIndex(x => x == s)), source))
            {
                var looseHere = loose ?? Pipeline.UploadPipeline.FindLooseSrts(mediaPath);
                if (!SidecarsNeedWork(looseHere, mediaHash, source))
                {
                    return Nein("every position terminal for this source, no sidecar open", Path.GetFileName(mediaPath));
                }

                return true;
            }

            // Parity: distinct (language, HI) pairs fully known — FOR THIS SOURCE — plus no loose
            // sidecars → nothing to do. The mapping below is SubDL's own and stays untouched (user
            // order 15.11.2026: tvst maps in its client, SubDL in its client, no shared table); the
            // net is a cheap "everything known" answer, never a language decision.
            if ((loose ?? Pipeline.UploadPipeline.FindLooseSrts(mediaPath)).Count == 0)
            {
                var needed = new HashSet<string>(StringComparer.Ordinal);
                int untagged = 0;
                foreach (var s in textStreams)
                {
                    string? mapped = s.Language is null ? null : LanguageMapper.MapToSubdl(s.Language);
                    if (mapped is null)
                    {
                        untagged++;
                    }
                    else
                    {
                        needed.Add(mapped + "|" + (Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsHearingImpairedStream(s) ? "1" : "0"));
                    }
                }

                if (registry.CountKnownPairsFor(mediaHash, source) >= needed.Count + untagged)
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return true; // prefilter failure → treat as todo (pipeline decides)
        }
    }

    /// <summary>
    /// True when any loose sidecar still needs the upload pipeline FOR THIS SOURCE: neither
    /// uploaded to this source, nor rejected, nor content-hash already known. The hash check
    /// mirrors the uploader's UP-13 final net (user request 13.09.2026:
    /// seeder decides sidecars via content hashes). File reads only happen
    /// for sidecars that pass the registry lookups — settled items cost two
    /// dictionary hits and no I/O.
    /// </summary>
    /// <param name="loose">Loose sidecars beside the media file.</param>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="source">The source this answer is about (TM-14).</param>
    /// <returns>True when this source still has work on a sidecar here.</returns>
    private bool SidecarsNeedWork(
        List<(string Path, string langCode, bool HearingImpaired, bool Forced)> loose,
        string mediaHash,
        Configuration.SubtitleProvider source)
    {
        // QA-08 (finding 16.11.2026): the rule now stands ONCE in
        // <see cref="Pipeline.UploadPipeline.SidecarsNeedWorkFor"/> — the seeder queued items whose
        // loose sidecars were open, and the head of the run threw them away because it only
        // looked at the embedded tracks (292 discards, 0 uploads in the 21:28 cycle). Two copies of the same
        // question would only have allowed the error again.
        return Pipeline.UploadPipeline.SidecarsNeedWorkFor(
            loose, mediaHash, source, new Registry.ContentHashRegistry(Plugin.Instance!.SharedDbContext));
    }

    private List<string> TargetLanguagesOf(Configuration.PluginConfiguration config)
        => config.DownloadLanguages
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.ToUpperInvariant())
            .Distinct()
            .ToList();

    /// <summary>
    /// ST-06 (user decision 02.10.2026): the subtitle DATA missing for this file, at the grain of
    /// the datum.
    /// <para>
    /// This replaces the language-keyed <c>MissingLanguagesOf</c>, and with it the fourth copy of
    /// the sidecar-name parse (DL-30: a copy without the <c>sdh</c> marker read
    /// <c>Movie.de.sdh.srt</c> as the phantom language "SD", so a file carrying its only German
    /// variant looked like it was missing German and was queued on every scan) and the
    /// <c>MissingHearingImpaired</c> projection that followed it.
    /// </para>
    /// <para>
    /// That projection is where the model broke: it answered with LANGUAGES whose variant was
    /// absent, and the caller dropped those into the same list that drives the search — so a missing
    /// variant made the REGULAR subtitle due, and it was fetched over the file already on disk (41
    /// downloads in one run against a 50/day limit, the same content hash on three consecutive days).
    /// A pair list cannot be re-projected like that: the regular German and the German variant come
    /// back as two entries, and the search asks SubDL for whichever one is actually absent.
    /// </para>
    /// <para>
    /// The queue gate and the pipeline now ask the SAME reader
    /// (<see cref="Registry.SubtitleCoverage"/>), so an item the seeder queues is an item the
    /// pipeline has work for — the mismatch that queued 290 items and let the pipeline skip 280 of
    /// them as "nothing missing" cannot recur.
    /// </para>
    /// </summary>
    /// <param name="item">Jellyfin item.</param>
    /// <param name="mediaPath">Media file path.</param>
    /// <param name="targets">Configured target languages.</param>
    /// <param name="onlyMissing">True when embedded streams count as evidence.</param>
    /// <returns>The pairs without evidence.</returns>
    private List<Jellyfin.Plugin.SubScribe.Registry.SubtitleRef> OpenPairsOf(
        BaseItem item,
        string mediaPath,
        List<string> targets,
        bool onlyMissing,
        StreamProbe? probe = null,
        IReadOnlyList<(string Path, string? langCode, bool HearingImpaired, bool Forced)>? sidecarListing = null)
    {
        // ST-07: one rule with the pipeline — a forced track does not make its language present.
        // The language-level stream evidence only counts when the configuration says embedded
        // tracks are coverage (DownloadOnlyMissing); the embedded ROWS the registry holds are
        // always consulted by the reader itself, because a stored row is a fact.
        // DL-27: with "Only missing languages" OFF, embedded/foreign evidence must not close a pair
        // and Jellyfin's stream list must not be fed in at all — the reader's own mode handles this,
        // so the list is left null rather than being collected and then discarded.
        IEnumerable<string>? streamLangs = onlyMissing
            ? Jellyfin.Plugin.SubScribe.Registry.SidecarNaming
                .EmbeddedPresentLanguages(probe?.Get() ?? _mediaSourceManager.GetMediaStreams(item.Id))
            : null;
        var streamList = streamLangs?.ToList();

        var required = Jellyfin.Plugin.SubScribe.Registry.SubtitleRef.Required(
            targets, Plugin.Instance?.Configuration.DownloadHearingImpaired == true);

        var offen = (Plugin.Instance?.Registry
                ?? throw new InvalidOperationException("registry unavailable"))
            .OpenPairs(mediaPath, required, streamList, onlyOwnDownloads: !onlyMissing,
                countOriginals: Plugin.Instance?.Configuration.QaDownloadAutoSync != true,
                listing: sidecarListing,
                listDirectory: sidecarListing is null);

        LogUtil.Detail(
            _logger,
            "[Sub Scribe-Seed] pairs \"" + Path.GetFileName(mediaPath) + "\" — reader="
            + (onlyMissing ? "embedded+sidecars count (DownloadOnlyMissing=true)" : "own downloads only (DownloadOnlyMissing=false)")
            + ", listing=" + (sidecarListing is null ? "directory read" : "caller snapshot (" + sidecarListing.Count + " entries)")
            + ", embedded=[" + (streamList == null ? "-" : string.Join(",", streamList)) + "]"
            + ", required [" + string.Join(", ", required.ConvertAll(r => r.ToString())) + "]"
            + ", open " + offen.Count
            + (offen.Count == 0 ? string.Empty : " = [" + string.Join(", ", offen.ConvertAll(r => r.ToString())) + "]"));

        return offen;
    }


    /// <summary>
    /// QA-02 (user decision 30.09.2026): gives an untagged or <c>und</c> subtitle track its real
    /// language code, in the container and in the registry.
    /// <para>
    /// This runs in the SCAN, before <see cref="IsDownloadTodo"/> decides whether the item is
    /// queued. That order is the entire point: the queue gate reads a track's language through
    /// <see cref="LanguageMapper"/>, which answers "absent" for an untagged or <c>und</c> track —
    /// so the item was queued and searched for a language it was carrying all along. A resolution
    /// that has not happened yet cannot change that answer.
    /// </para>
    /// <para>
    /// The sequence is forced rather than chosen:
    /// <list type="number">
    /// <item>find the tracks that carry no usable tag (one ffmpeg pass, QA-01);</item>
    /// <item>detect their language offline, with the 2 KB floor (UP-11);</item>
    /// <item>write the found codes into the container (<c>-c copy</c>, verified before the original
    /// is replaced) — the file changes identity here;</item>
    /// <item>move every registry row of the file from the old hash to the new one, so the file keeps
    /// ONE identity and its marks are not orphaned;</item>
    /// <item>record the tracks under the new hash, so the queue gate below reads the corrected
    /// language.</item>
    /// </list>
    /// </para>
    /// <para>
    /// Cost, measured on a 525 MB episode with 44 text tracks: 0.8 s extraction, 13.7 s detection,
    /// 29.9 s write. It hits a file once — after that its tracks carry tags and the gate has nothing
    /// to do. It is off by default for exactly that reason: a first pass over an untagged library is
    /// a long task, not a scan detail.
    /// </para>
    /// <para>
    /// Failure is swallowed per file: an unreadable container, an absent ffmpeg or a refused write
    /// leaves the file as it was and the scan continues. The item then stays queued exactly as
    /// before this change — the previous behaviour, never a worse one.
    /// </para>
    /// </summary>
    /// <param name="mediaPath">Media file to inspect and, when needed, to rewrite.</param>
    /// <param name="item">Jellyfin item the file belongs to.</param>
    /// <summary>
    /// QA-02 with LG-05: resolves untagged tracks and writes the found languages back, returning
    /// how many codes were actually WRITTEN (0 when the switch is off, when the detector could not
    /// decide, or in a dry run — the write half stands down there). The return value is what the
    /// statistics row counts; the method's own reporting stays as it was.
    /// </summary>
    /// <param name="mediaPath">Media file to inspect.</param>
    /// <param name="item">The Jellyfin item owning it.</param>
    /// <returns>1 when this file was written, 0 when nothing was written. One per FILE, not per
    /// code: the statistics line answers "how many media files did the run edit".</returns>
    private int AllocateMissingLanguageCodes(
        string mediaPath, BaseItem item, StreamProbe? probe = null)
    {
        try
        {
            var config = Plugin.Instance?.Configuration;
            if (config?.AllocateMissingLanguageCodes != true)
            {
                return 0;
            }

            var db = Plugin.Instance?.SharedDbContext;
            if (db == null)
            {
                return 0;
            }

            var registry = new Registry.ContentHashRegistry(db);
            var gate = new Pipeline.LanguageTagGate(_logger, config, registry);
            var streams = probe?.Get() ?? _mediaSourceManager.GetMediaStreams(item.Id);

            // A file whose every track already carries a usable tag has no work here, and this
            // answers that for the price of the stream list — no ffmpeg call at all.
            bool anyUntagged = streams != null && streams.Any(s =>
                s.Type == MediaStreamType.Subtitle && !s.IsExternal
                && Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsDialogueStream(s)
                && Pipeline.LanguageTagGate.IsUntagged(s.Language));

            if (!anyUntagged)
            {
                return 0;
            }

            // CF-21 (operator order 25.12.2026): the switch does what its name says — with
            // "language codes added" on, the scan WRITES the detected codes into the container.
            // CF-21 had switched that write off on 13.12. and kept the detected language in the
            // store only; the switch then no longer added anything, while the statistics still
            // counted the file. The known cost is back: a tag write rewrites the file, changes its
            // hash and forces the registry rows to move with it (QA-02) — which is exactly what the
            // identity pair below handles.
            var resolved = gate.RunAsync(
                    mediaPath, streams, Pipeline.FfmpegTools.ResolvePath(config, _logger), System.Threading.CancellationToken.None)
                .GetAwaiter().GetResult();

            if (resolved.Tracks.Count == 0)
            {
                return 0;
            }

            // The file was rewritten: it has a new identity. Move everything it owned across, or it
            // keeps two rows and the marks stay on the dead one (QA-02).
            if (resolved.OldHash != null && resolved.NewHash != null)
            {
                int moved = registry.ReplaceMediaIdentity(resolved.OldHash, resolved.NewHash);

                // LG-10: the write itself is reported by the gate at NORMAL — file, count, languages
                // and the identity pair. This line therefore carries only what the seeder adds and the
                // gate cannot know: how many registry rows the rename actually carried across.
                LogUtil.PerItem(config.LogMode, _logger,
                    "[Sub Scribe-Seed] {File} — identity moved, {Moved} registry row(s) carried across",
                    System.IO.Path.GetFileName(mediaPath), moved);
            }

            // Record the tracks under the CURRENT hash — the queue gate below reads them from here.
            // NOT through ObserveEmbeddedFacts: that one reads Jellyfin's stream list, and Jellyfin
            // CACHES it, so the very tags this gate just wrote are still reported as "none" for the
            // rest of this scan. Writing the gate's own verdict is the only way the queue decision
            // below sees the corrected language (the same reason DownloadPipeline keeps
            // _resolvedByPosition alongside its own observation pass).
            // CF-21: first the normal observation, THEN the result of the detection. Before, it stood
            // the other way round, and because Jellyfin caches its stream list within a scan,
            // the second pass could overwrite the language just noted back to "unknown".
            // The detected language is the better statement and must come last.
            ObserveEmbeddedFacts(item, mediaPath, probe);

            string? newHash = resolved.NewHash ?? registry.GetMediaHash(mediaPath);
            if (!string.IsNullOrEmpty(newHash))
            {
                registry.EnsureFile(newHash, item.Id.ToString("D"), mediaPath);
                foreach (var (subPos, lang, hi) in resolved.Tracks)
                {
                    registry.ObserveEmbed(newHash, subPos, lang, hi);
                }
            }

            // LG-05 (user decision 07.10.2026): the statistics line counts FILES, not codes — so a
            // file that got three tags counts once, not three times. Which is the question the line
            // answers: "how many files did the run edit", not "how many tags exist now". The GATE
            // keeps reporting the per-track number (its own Normal line names the count and the
            // languages); only what reaches the statistics row is collapsed to one per file.
            // CF-21: "edit" now means the write really happened — a refused or impossible write
            // (ffmpeg missing, read-only file) leaves the file untouched and must not be counted.
            return resolved.Written > 0 ? 1 : 0;
        }
        catch (Exception ex)
        {
            // Never a precondition: the item is queued by the rules that applied before this gate.
            LogUtil.Detail(_logger, "[Sub Scribe-Seed] language allocation skipped for {File}: {Msg}",
                System.IO.Path.GetFileName(mediaPath), ex.Message);
            // SR-27: a disposed service provider means the host is taking the plugin down — the
            // scan must not walk into the same wall for every remaining item.
            if (ScribeScanStop.HostIsGoingAway(ex))
            {
                ScribeScanStop.Signal();
            }

            return 0;
        }
    }

    /// <summary>
    ///  (measured 24.11.2026): ONE access to Jellyfin's stream list per item and scan.
    /// <para>
    /// Before, a single scan queried the same list up to six times — twice in the body
    /// (<see cref="ObserveEmbeddedFacts"/>, <see cref="AllocateMissingLanguageCodes"/>), once per
    /// source in <see cref="UploadTodoFor"/> (up to three) and once in the download gate. Every call
    /// goes through <c>IMediaSourceManager</c>; if the entry is no longer in the cache, it costs a
    /// probe of the file. The upload scan was therefore at 84 ms/item against 30 ms/item in a pure
    /// download scan (209.8 s against 75.1 s at 2,500 items).
    /// </para>
    /// <para>
    /// WHY NOT A SIMPLY COMPUTED LIST: 169 items per scan throw here
    /// <c>Cannot access a disposed object</c>, and every caller has its OWN handling of it —
    /// <see cref="ObserveEmbeddedFacts"/> and <see cref="AllocateMissingLanguageCodes"/> skip
    /// their work, <see cref="UploadTodoFor"/> queues the item ("todo, the chain decides").
    /// A swallowed error would silently remove the 169 from the upload queue. This
    /// probe remembers the error and throws it again on EVERY fetch — a real access,
    /// unchanged behaviour at every call site.
    /// </para>
    /// </summary>
    /// <summary>CF-20: the one registry access of a scan (see UploadTodoFor).</summary>
    private Registry.ContentHashRegistry? _scanRegistry;

    private sealed class StreamProbe
    {
        private readonly IMediaSourceManager _manager;
        private readonly Guid _itemId;
        private bool _done;
        private IReadOnlyList<MediaStream>? _streams;
        private Exception? _error;

        public StreamProbe(IMediaSourceManager manager, Guid itemId)
        {
            _manager = manager;
            _itemId = itemId;
        }

        /// <summary>One access, repeated as often as needed; an error is remembered the first time and
        /// thrown again afterwards.</summary>
        public IReadOnlyList<MediaStream>? Get()
        {
            if (!_done)
            {
                _done = true;
                try
                {
                    _streams = _manager.GetMediaStreams(_itemId);
                }
                catch (Exception ex)
                {
                    _error = ex;
                }
            }

            if (_error != null)
            {
                throw _error;
            }

            return _streams;
        }
    }

    /// <summary>
    /// ST-08: writes the embedded tracks of this file into the registry as OBSERVATIONS.
    /// <para>
    /// This is the write path the embedded area never had. It runs for every scanned item in both
    /// directions and regardless of <c>UploadEnabled</c>, because the facts are the file's, not a
    /// work decision: which language sits at which position, and whether that track is
    /// hearing-impaired. Readers (the HI question, ST-07) can then answer from the registry on an
    /// install where the uploader never runs.
    /// </para>
    /// <para>
    /// Positions are computed against the UNFILTERED subtitle list, exactly like the upload
    /// pipeline does: ffmpeg's <c>0:s:N</c> counts bitmap and forced tracks too, so an index taken
    /// from a filtered list would point at a different stream. Forced tracks are skipped for the
    /// same reason the pipeline skips them (ST-07) — a forced track carries a handful of cues for
    /// foreign-language scenes and is not a subtitle of the film.
    /// </para>
    /// <para>
    /// Failure is swallowed on purpose: an observation is an improvement, never a precondition. A
    /// scan that cannot read the streams must still queue its items normally.
    /// </para>
    /// </summary>
    /// <param name="item">Jellyfin item.</param>
    /// <param name="mediaPath">Media file path.</param>
    /// <returns>Number of rows created or changed.</returns>
    private int ObserveEmbeddedFacts(
        BaseItem item, string mediaPath, StreamProbe? probe = null)
    {
        try
        {
            var db = Plugin.Instance?.SharedDbContext;
            if (db == null)
            {
                return 0;
            }

            var registry = new Registry.ContentHashRegistry(db);
            string? mediaHash = registry.GetMediaHash(mediaPath);
            if (string.IsNullOrEmpty(mediaHash))
            {
                return 0;
            }

            // ST-08: one shared enumeration (SidecarNaming.EmbeddedTracks) — position against the
            // unfiltered list, forced tracks out, bitmap tracks out, unmappable tags out. A second
            // copy here would drift from the uploader's, which is how the four name parsers went wrong.
            // The parent row's "last seen" belongs to the ITEM, so it is refreshed here — once per
            // item — rather than from ObserveEmbed, which runs once per embedded track (measured: 87
            // calls for one file). The observation loop below therefore only records track facts.
            registry.EnsureFile(mediaHash, item.Id.ToString("D"), mediaPath);

            var tracks = Jellyfin.Plugin.SubScribe.Registry.SidecarNaming
                .EmbeddedTracks(probe?.Get() ?? _mediaSourceManager.GetMediaStreams(item.Id));

            int written = 0;
            foreach (var (subPos, lang, hi, forced) in tracks)
            {
                if (registry.ObserveEmbed(mediaHash, subPos, lang, hi, forced))
                {
                    written++;
                }
            }

            return written;
        }
        catch (Exception ex)
        {
            // An observation is never a precondition — a file whose streams cannot be read is still
            // scanned and queued like any other.
            LogUtil.Detail(_logger, "[Sub Scribe-Seed] embedded facts not recorded for {File}: {Msg}",
                System.IO.Path.GetFileName(mediaPath), ex.Message);
            // SR-27: same brake as in the language gate — a disposed service provider is the host
            // leaving, not a property of this file.
            if (ScribeScanStop.HostIsGoingAway(ex))
            {
                ScribeScanStop.Signal();
            }

            return 0;
        }
    }

    /// <summary>
    /// CF-21: true when EITHER direction has a dry run armed, so the write halves must stand down.
    /// One predicate for the whole seeder, mirroring <c>LanguageTagGate.DryRunActive</c> — the seeder
    /// belongs to no direction (it scans before both), so tying a write to one switch would let the
    /// other dry run edit the library, which is exactly what UP-25 forbids.
    /// </summary>
    private static bool DryRunActive()
        => Plugin.Instance?.Configuration is { } c && (c.DryRun || c.DownloadDryRun);

    /// <summary>
    /// RT-08: writes the loose .srt files beside this media into the registry as OBSERVATIONS.
    /// <para>
    /// The sidecar area's only writers were the two pipelines, both behind their own switch — so a
    /// subtitle file that no plugin run ever touched (another tool wrote it, it predates the
    /// registry, or upload is off) had no row. The download side reads the DISK for "is the language
    /// there?" but asks the REGISTRY for the HI question (ST-07): for such a file the language
    /// looked present and its hearing-impaired variant looked absent, on every run.
    /// </para>
    /// <para>
    /// The read is the sidecar's content, because content is the sidecar's identity — the same rule
    /// the uploader follows, so a row observed here is the row the uploader would find. Failure is
    /// swallowed: an observation is an improvement, never a precondition.
    /// </para>
    /// </summary>
    /// <param name="mediaPath">Media file path.</param>
    /// <returns>Number of rows created or changed (CF-21: nothing is renamed any more).</returns>
    private SidecarObservation ObserveSidecarFacts(
        string mediaPath,
        IReadOnlyList<(string Path, string? langCode, bool HearingImpaired, bool Forced)>? sidecarListing = null)
    {
        try
        {
            var db = Plugin.Instance?.SharedDbContext;
            if (db == null)
            {
                return new SidecarObservation(0);
            }

            var registry = new Registry.ContentHashRegistry(db);
            string? mediaHash = registry.GetMediaHash(mediaPath);
            if (string.IsNullOrEmpty(mediaHash))
            {
                return new SidecarObservation(0);
            }

            int written = 0;
            //  (measured 24.11.2026): fetch the sidecar rows ONCE, so that the
            // stamp question below does not cost a query per file.
            var knownSidecars = registry.GetSidecars(mediaHash);
            // DL-30/RT-08: the shared name reader (SidecarNaming.List), NOT the seeder's own
            // FindLooseSrts below — that copy returns bare paths and carries no language or HI
            // marker, so it cannot answer the question this method records. Reading a name here with
            // a fifth parser is exactly how the earlier four drifted apart.
            foreach (var (loosePath, looseLang, looseHi, looseForced) in
                     Pipeline.UploadPipeline.FindLooseSrts(mediaPath, sidecarListing))
            {
                // : a named, already recorded sidecar that is unchanged since it was last seen
                // is NOT read any more. Measured: 1,287 sidecar rows went through a full File.ReadAllText on every
                // scan — on network storage the most expensive part of
                // this pass, although the hash already sits in the store. Named means: there is nothing
                // to detect and nothing to rename, so the content is needed nowhere. The
                // ObserveSidecar row below stays and keeps refreshing `LastSeen`.
                string? knownHash = null;
                if (looseLang != null)
                {
                    var fi = new FileInfo(loosePath);
                    var known = knownSidecars.FirstOrDefault(r =>
                        r.ContentHash != null
                        && string.Equals(r.FileName, fi.Name, StringComparison.OrdinalIgnoreCase));
                    if (known != null && fi.LastWriteTimeUtc <= known.LastSeen)
                    {
                        knownHash = known.ContentHash;
                    }
                }

                string content = string.Empty;
                if (knownHash == null)
                {
                    try
                    {
                        content = File.ReadAllText(loosePath);
                    }
                    catch
                    {
                        continue; // unreadable — the pipeline's business, not an observation
                    }
                }

                bool wasUnlabeled = looseLang == null;
                string? resolvedLang = looseLang;

                if (wasUnlabeled)
                {
                    // RT-08 (user decision 01.10.2026): the NAME carries no language, so the text has
                    // to. The 2 KB floor still refuses a verdict from too little text, and a detection
                    // that returns nothing leaves the file exactly as it is. Only a detection that
                    // names a language continues.
                    //
                    // Detection needs no ffmpeg here: an .srt is plain text and is already in hand.
                    //
                    // LG-10 (user decision 07.10.2026): the gate is `Allocate missing language codes`,
                    // the SAME switch that governs the container write (QA-02). A rename allocates a
                    // missing language code too — it writes it into the NAME instead of the container —
                    // so two different switches for one act would let the operator ask for allocation
                    // and still be left with a library that reads as unlabelled. It used to hang off
                    // `UploadResolveUnd`, which is the UPLOADER's und-resolution switch on the Upload
                    // tab: that decides whether the upload direction looks at an untagged stream, and it
                    // was never the right owner of a seeder pass that serves BOTH directions. The
                    // container path never consulted it either — this makes the two halves agree.
                    var config = Plugin.Instance?.Configuration;
                    if (config?.AllocateMissingLanguageCodes != true)
                    {
                        continue; // allocation off — an unlabelled name is left as it is
                    }

                    string normalized = Registry.ContentHashRegistry.NormalizeSrt(content);
                    if (normalized.Length < 2048)
                    {
                        LogUtil.Detail(_logger,
                            "[Sub Scribe-Seed] {File} names no language and is too small to detect one ({Bytes} bytes) — left as is",
                            System.IO.Path.GetFileName(loosePath), normalized.Length);
                        continue;
                    }

                    string? detected = Qa.QaGates.DetectLanguage(normalized);
                    if (detected == null)
                    {
                        LogUtil.Detail(_logger,
                            "[Sub Scribe-Seed] {File} names no language and none could be detected ({Bytes} bytes) — left as is",
                            System.IO.Path.GetFileName(loosePath), normalized.Length);
                        continue;
                    }

                    resolvedLang = detected;
                }

                // A rename does not touch the content, so this hash is the same before and after it.
                // : if it is already in the store and the file is unchanged, it is not recomputed.
                string contentHash = knownHash ?? Registry.ContentHashRegistry.ComputeHash(content);
                string factPath = loosePath;

                // CF-21 (operator decision 13.12.2026, "leave renaming entirely"): the seeder
                // no longer touches any file. Up to here a loose <Film>.srt got a
                // language code written into its name after language detection — the same treatment of
                // a foreign file that CF-21 ended for the container. The detected
                // language sits in the store; the name stays as the operator created it.
                if (wasUnlabeled)
                {
                    LogUtil.Detail(
                        _logger,
                        "[Sub Scribe-Seed] {File} names no language — detected {Lang}; the name is left as it is (CF-21).",
                        System.IO.Path.GetFileName(loosePath), resolvedLang);
                }

                if (registry.ObserveSidecar(contentHash, mediaHash, resolvedLang!, looseHi, looseForced,
                        System.IO.Path.GetFileName(factPath), factPath))
                {
                    written++;
                }
            }

            return new SidecarObservation(written);
        }
        catch (Exception ex)
        {
            LogUtil.Detail(_logger, "[Sub Scribe-Seed] sidecar facts not recorded for {File}: {Msg}",
                System.IO.Path.GetFileName(mediaPath), ex.Message);
            return new SidecarObservation(0);
        }
    }



    private static QueueItem Clone(QueueItem qi) => new()
    {
        ItemId = qi.ItemId,
        Path = qi.Path,
        Name = qi.Name
    };

    /// <summary>
    /// CF-18: the stages of a scan, as numbers. Occasion: an idle scan on 13.12.2026 cost
    /// 5:51 for "0 upload queued" (1,159 movies, 87 series, 1,490 episodes) — without this line
    /// every optimisation would be guesswork.
    /// </summary>
    private sealed class ScanProfile
    {
        public long EnumerateMs { get; set; }

        public long LoopMs { get; set; }

        public long SidecarMs { get; set; }

        public long ObserveMs { get; set; }

        public long AllocMs { get; set; }

        public long DownloadGateMs { get; set; }

        public long UploadGateMs { get; set; }

        /// <summary>CF-20: the directory look per item (FindLooseSrts).</summary>
        public long LooseMs { get; set; }

        /// <summary>CF-20: the source check per item (UploadTodoSources).</summary>
        public long SourcesMs { get; set; }

        /// <summary>LG-07: the part of <see cref="SourcesMs"/> that went into the media hash.</summary>
        public long HashMs { get; set; }

        /// <summary>LG-07: the store counters when the scan started, for the difference.</summary>
        public Data.StoreProbe.Snapshot ProbeStart { get; set; }

        /// <summary>CF-20: how many items even entered the upload gate.</summary>
        public int GateItems { get; set; }

        public int Items { get; set; }

        /// <summary>RT-10: bytes allocated at the start of the scan.</summary>
        public long AllocatedAtStart { get; set; }

        public int Seen { get; set; }

        public bool UploadTorStart { get; set; }

        public void Log(Microsoft.Extensions.Logging.ILogger logger, string direction)
        {
            double jeItem = Items == 0 ? 0 : (double)LoopMs / Items;
            LogUtil.Normal(
                logger,
                "[Sub Scribe-Seed] scan profile ({Direction}, CF-18): enumerate {Enumerate} ms, {Items} item(s) in {Loop} ms ({PerItem:0} ms each) — sidecar {Sidecar} ms, observe {Observe} ms, language codes {Alloc} ms, download gate {Down} ms, upload gate {Up} ms (of {GateItems} item(s): folder {Loose} ms, sources {Sources} ms)",
                direction,
                EnumerateMs,
                Items,
                LoopMs,
                jeItem,
                SidecarMs,
                ObserveMs,
                AllocMs,
                DownloadGateMs,
                UploadGateMs,
                GateItems,
                LooseMs,
                SourcesMs);
            double allocMb = (GC.GetTotalAllocatedBytes(false) - AllocatedAtStart) / 1048576.0;
            LogUtil.Detail(
                logger,
                "[Sub Scribe-Seed] scan allocation (RT-10): {Mb:0.0} MB for {Items} item(s), {PerItem:0.00} MB each",
                allocMb, Items, Items == 0 ? 0 : allocMb / Items);

            // LG-07 (operator order 25.12.2026: "measurement lines for seeder up and download,
            // debug level in the plugin"): the phases alone could not answer where the time sat —
            // "sources 464 s" names a block, not a cause. This line counts what the store did in it.
            // Written with the [D] marker at INFORMATION, not at real debug level: Jellyfin filters
            // a LogDebug record before the sink, so the first version of this line reached no log on
            // production (measured 25.12.2026, 0 of 160,080 debug records written). The plugin's own
            // mode stays the switch — the line appears exactly when LogMode is Debug (ST-34).
            var now = Data.StoreProbe.Take();
            var seitStart = now.Minus(ProbeStart);
            LogUtil.Detail(
                logger,
                "[Sub Scribe-Seed] scan detail ({Direction}, LG-07): media hash {Hash} ms, source check {Sources} ms of {GateItems} item(s) ({PerItem:0} ms each) — store: marks {Marks} in {MarkMs} ms ({PerMark:0.0} ms each), table loads {Loads} with {Rows} row(s) in {LoadMs} ms, in-memory finds {Finds} with {FindRows} row(s) in {FindMs} ms, projections {Projs} with {ProjRows} row(s) in {ProjMs} ms, database total {DbMs} ms",
                direction,
                HashMs,
                SourcesMs,
                GateItems,
                GateItems == 0 ? 0 : (double)SourcesMs / GateItems,
                seitStart.MarkReads,
                seitStart.MarkMs,
                seitStart.MarkReads == 0 ? 0 : (double)seitStart.MarkMs / seitStart.MarkReads,
                seitStart.RowLoads,
                seitStart.RowRows,
                seitStart.RowMs,
                seitStart.FindCalls,
                seitStart.FindRows,
                seitStart.FindMs,
                seitStart.ProjectCalls,
                seitStart.ProjectRows,
                seitStart.ProjectMs,
                seitStart.MarkMs + seitStart.RowMs + seitStart.FindMs + seitStart.ProjectMs);
            var fragen = Registry.ContentHashRegistry.GateStats();
            if (fragen != null)
            {
                LogUtil.Detail(logger, "[Sub Scribe-Seed] gate questions (CF-20): {Fragen}", fragen);
            }
        }
    }
}
