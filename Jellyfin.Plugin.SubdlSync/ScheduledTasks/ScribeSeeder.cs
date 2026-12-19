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
// Queue seeder (F-M111, user decision 12.09.2026): scans the library and fills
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
/// What one sidecar observation pass produced. F-M1024: the pass no longer renames anything, so the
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
    /// F-M546 (Operator-Frage 16.11.2026: „Wieso machen wir dann nicht eine queue pro quelle?"): die
    /// Upload-Queue JE QUELLE. <see cref="Upload"/> bleibt die Vereinigung und damit die Liste der
    /// Items, die der Lauf ueberhaupt anfasst; hier steht, WELCHE Quelle welches Item eingereiht hat.
    /// </summary>
    public Dictionary<Configuration.SubtitleProvider, HashSet<string>> UploadBySource { get; } = new();

    /// <summary>Library candidates for the download queue.</summary>
    public List<QueueItem> Download { get; } = new();

    /// <summary>
    /// F-M311: language codes this scan WROTE into media containers. Carried on the snapshot because
    /// the count is produced by the scan and consumed by the statistics row, which is written from
    /// the dispatcher — the seeder has no other channel to the row.
    /// </summary>
    public int LanguageCodesAllocated { get; set; }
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
    /// F-M549: welche Quellen dieses Item eingereiht haben — am Item selbst, damit die Angabe mit der
    /// gespeicherten Queue den Neustart ueberlebt. Vorher hing sie als Karte neben der Queue und kannte
    /// nur den letzten Scan; Items aus einem frueheren Scan fielen damit auf „alle Quellen" zurueck,
    /// und eine tvst-Datei meldete wieder SubDL als offen (gemessen 16.11.2026: 116 Dateien mit
    /// „subdl offen" gegen 67 SubDL-Eintraege in der Queue). Als Name gespeichert, nicht als Zahl: eine
    /// Umsortierung der Aufzaehlung darf die gespeicherte Queue nicht umdeuten.
    /// </summary>
    public List<string> Sources { get; set; } = new();

    /// <summary>Item creation time (UTC) — LIFO sort key for seeding (F-M111).</summary>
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
/// F-M38: persistent state is split by the kind of thing described (section 3.18).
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
            // F-M188 (24.09.2026): same hard scope as Scan() — otherwise the
            // pre-check sees changes in NON-selected libraries, reports
            // "changed" and forces a full scan that then filters everything
            // out. Correct result, wasted work.
            // F-M189: the scope is PATH-based (see LibraryScope) so nested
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
                    // F-M1103: ein verworfener Eintrag ohne Zeile ist von "nichts gefunden" nicht zu
                    // unterscheiden — der Grund gehoert ins Log.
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
    /// F-M233: the arrival-scope decision, extracted so it is testable without the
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
    /// allowance left (F-M331) — the seeder never asks the API itself.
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


        // F-M4a: requirement marker added for traceability.
        // F-M189: selected libraries resolve to their media PATHS, so a
        // selection also covers a library nested inside another one.
        var scope = LibraryScope.Create(_libraryManager, config.SelectedLibraries, _logger);

        // F-M188 (24.09.2026): the selected-library scope is a HARD gate for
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

            // F-M1011 (Auftrag 13.12.2026: „inwieweit laesst sich der seeding-prozess optimieren"):
            // ein Leerlauf kostete 5:51 fuer „0 upload queued" — ohne Messung waere jede Optimierung
            // geraten. Sieben Zahlen je Scan, eine Zeile am Ende, kein Verhalten geaendert.
            _scanRegistry = null;   // F-M1017: je Scan ein frischer Registry-Zugriff
            Registry.ContentHashRegistry.ResetGateStats();   // F-M1019
            var profil = new ScanProfile { AllocatedAtStart = GC.GetTotalAllocatedBytes(false) }; // F-M1088
            var listeTakt = System.Diagnostics.Stopwatch.StartNew();
            var itemListe = _libraryManager.GetItemList(query);
            profil.EnumerateMs += listeTakt.ElapsedMilliseconds;

            int gesamt = itemListe.Count;
            foreach (var item in itemListe)
            {
                profil.Items++;

                // F-M1013: alle 250 Eintraege den Fortschritt in die laufende Zeile schreiben. Ein Scan
                // ueber 2 649 Eintraege dauert sechs Minuten; ohne diese Zeile ist „running" von aussen
                // nicht von einer haengenden Zeile zu unterscheiden.
                if (profil.Items % 250 == 0)
                {
                    Plugin.Instance?.WorkerRuns.NoteProgress(
                        Registry.WorkerRunRegistry.SeederKey,
                        $"scanning {profil.Items} of {gesamt}");
                }

                var itemTakt = System.Diagnostics.Stopwatch.StartNew();

                // F-M903 (measured 04.12.2026): a scan that was running when Jellyfin disposed the
                // plugin went on for the rest of the library, and from that moment on every item
                // failed on the disposed service provider — 721 items in one minute, all of them
                // silently missing from the queue. The brake lives in ScribeScanStop and is set by
                // the dispatcher's Dispose; leaving here costs nothing, the next scan does the work.
                if (ScribeScanStop.IsSignalled)
                {
                    LogUtil.Normal(_logger, "[Sub Scribe-Seed] scan stopped — the plugin is going down (F-M903); the remaining items are work for the next scan.");
                    break;
                }

                if (item is not (Movie or Episode))
                {
                    continue;
                }

                // F-M233: an on-arrival run works ONLY the items that actually
                // arrived. The set is passed by the dispatcher for the event and
                // follow-up triggers — a scheduled or manual run passes null and
                // keeps scanning the whole selection (the user's full-coverage path).
                if (SkipForArrivalScope(item.Id.ToString(), onlyItemIds))
                {
                    continue;
                }

                // F-M188: hard scope — an item outside the selected libraries
                // never enters a queue, whatever triggered this scan.
                // F-M189: matched by PATH, so a nested selection works.
                if (!scope.Contains(item))
                {
                    continue;
                }

                string? mediaPath = item.Path;
                if (string.IsNullOrEmpty(mediaPath))
                {
                    continue;
                }

                // F-M1040 (Betreiberentscheidung 15.12.2026: „Dafuer gibt es doch die jf
                // datenbank"): kein File.Exists auf die Mediendatei. Ob das Item existiert,
                // sagt Jellyfin — die zweite Meinung von der Platte war eine Notbremse gegen
                // ein Fenster, in dem die Datenbank ohnehin hinterherhinkt, und kostete
                // 2.748 Stats je Lauf.

                var qi = new QueueItem
                {
                    ItemId = item.Id.ToString(),
                    Path = mediaPath,
                    Name = item.Name ?? System.IO.Path.GetFileName(mediaPath)
                };

                // F-M725 (gemessen 24.11.2026): EIN Stream-Blick und EIN Verzeichnis-Blick je Item.
                // Vorher fragte der Scan Jellyfins Stream-Liste bis zu sechsmal pro Item (zweimal hier,
                // einmal je Quelle in UploadTodoSources, einmal im Download-Gate) und las die losen
                // .srt-Verzeichnisse bis zu neunmal. Upload-Scan: 209,8 s / 2 500 Items (84 ms), reiner
                // Download-Scan: 75,1 s (30 ms) — die Differenz war genau diese Mehrfacharbeit.
                // Die Liste ist innerhalb eines Scans dieselbe: Jellyfin cacht sie, deshalb aendert das
                // Weiterreichen nichts am Ergebnis (siehe den Hinweis in AllocateMissingLanguageCodes).
                // F-M971: EIN Verzeichnis-Blick je Item. Ernaehert die Beobachtung (die ihn bisher
                // selbst las) und das Tor (das bisher einen zweiten las); der Lauf liest danach die
                // Zeilen aus der Ablage. Gemessen: vier Verzeichnis-Abfragen je Item, drei davon
                // innerhalb von Sekunden doppelt.
                long vorSidecar = itemTakt.ElapsedMilliseconds;
                // F-M1040: die Seitenwagen kommen aus Jellyfins Spuren (externe Untertitel mit
                // Pfad), nicht aus dem Verzeichnis. Kein Dateisystem-Zugriff im Scan.
                var sidecarListing = Registry.SidecarNaming.FromStreams(
                    _mediaSourceManager.GetMediaStreams(item.Id));
                profil.SidecarMs += itemTakt.ElapsedMilliseconds - vorSidecar;
                var itemStreams = new StreamProbe(_mediaSourceManager, item.Id);
                // F-M257: record what the container CARRIES before deciding anything about it.
                // The embedded area's only writer was the upload pipeline, so with the shipped
                // default (UploadEnabled=false) no row existed and the HI reader (F-M254) answered
                // "absent" forever for tracks that were right there. The scan already walks every
                // item and the streams are cheap here; the write is idempotent after the first pass.
                // F-M259: the same for the loose .srt files beside the media.
                long vorObserve = itemTakt.ElapsedMilliseconds;
                ObserveSidecarFacts(mediaPath, sidecarListing);
                // F-M313: the pass reports two numbers; the rename count is what the statistics line
                // shows. `Rows` is not counted there — registry rows are bookkeeping, not work the
                // operator asked about.
                _ = ObserveSidecarFacts(mediaPath); // F-M1024: nichts wird mehr umbenannt, also nichts zu zaehlen
                profil.ObserveMs += itemTakt.ElapsedMilliseconds - vorObserve;

                // F-M261 (user decision 30.09.2026): allocate missing language codes BEFORE the
                // queue decision. This is a seeder job and not a pipeline job, and the order is the
                // reason: `IsDownloadTodo` below asks `MissingLanguagesOf`, which reads the language
                // of a track through `LanguageMapper` — for an untagged or `und` track that answer
                // is "not present", so the item is queued and searched for a language its container
                // demonstrably carries. Only a resolution that has already happened can change that
                // answer. The pipeline's own gate stays for the upload direction and for a directed
                // download fire, where the seeder did not run.
                // F-M311: the return value is the number of codes WRITTEN (0 in a dry run or with
                // the switch off), and it goes on the snapshot because only the dispatcher may
                // write the statistics row.
                long vorAlloc = itemTakt.ElapsedMilliseconds;
                snapshot.LanguageCodesAllocated += AllocateMissingLanguageCodes(mediaPath, item, itemStreams);
                profil.AllocMs += itemTakt.ElapsedMilliseconds - vorAlloc;

                // Event path: only the changed libraries (user decision 12.09.2026,
                // extended 12.09.2026: targeted growth — each changed library JOINS
                // the set instead of widening to "all"). F-M189: subtree match,
                // so a nested selection filters by its own path.
                if (eventScope != null && !eventScope.Contains(item))
                {
                    continue;
                }

                // F-M111: carry DateCreated for the LIFO ordering (separate field —
                // ChangedUtc stays the tombstone clock).
                qi.SortCreatedUtc = item.DateCreated.ToUniversalTime();

                // 12.09.2026 (user decision): the seeder only queues ACTUAL todo —
                // items the pipelines would skip locally (settled uploads, refetch
                // gap, nothing-missing downloads, QA-exhausted) never enter the
                // queue. Defense in depth stays: the pipelines keep their checks.
                // 13.09.2026 (user decision): a directed cycle seeds ONLY its
                // direction — an upload-button fire must not fill the download
                // queue (and vice versa).
                // F-M331 (operator order 08.10.2026): the download queue fills exactly like the
                // download switch allows it. `downloadAllowed` is that same kind of flag — lowered
                // by the dispatcher when SubDL has no download allowance left — so a spent limit
                // keeps items out of the queue the way switching the direction off does.
                // F-M492: das Einreihen fragt die RICHTUNG, nicht SubDL — sonst fuellt ein Lauf mit
                // SubDL aus und tvst an eine leere Queue (gemessen 15.11.2026: „0 download queued",
                // obwohl 27 Folgen ohne ES-Untertitel dastanden). `downloadAllowed` sagt nur, ob das
                // SubDL-Konto noch darf; ist eine andere Quelle da, haelt es das Einreihen nicht auf.
                bool downloadQueueable = config.AnyDownloadEnabled
                    && (downloadAllowed || Sources.SourceRegistry.FamilySeriesDownloadOn(config));
                long vorDownTor = itemTakt.ElapsedMilliseconds;
                bool downloadTodo = dir != ScribeEventDispatcher.CycleDirection.UploadOnly
                    && downloadQueueable
                    && IsDownloadTodo(item, mediaPath, config, itemStreams, sidecarListing);
                profil.DownloadGateMs += itemTakt.ElapsedMilliseconds - vorDownTor;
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

                long vorUpTor = itemTakt.ElapsedMilliseconds;
                bool upGateGelaufen = dir != ScribeEventDispatcher.CycleDirection.DownloadOnly && config.AnyUploadEnabled;
                profil.UploadTorStart = upGateGelaufen;
                if (upGateGelaufen)
                {
                    // F-M725: die lose Dateiliste EINMAL je Item — und nur hier, weil nur der
                    // Upload-Zweig sie braucht (ein reiner Download-Scan soll die Verzeichnisse nicht
                    // anfassen). Der Zeitpunkt ist Teil der Zusage: NACH dem Umbenennen oben, sonst
                    // wuerden alte Namen befragt. Vorher fragte jede Quelle (bis zu drei) und jede
                    // Verzweigung in UploadTodoFor dieselben Verzeichnisse erneut — bis zu neun
                    // Durchläufe je Item, gemessen 209,8 s gegen 75,1 s bei 2 500 Items.
                    long vorLoose = itemTakt.ElapsedMilliseconds;
                    var itemLoose = Pipeline.UploadPipeline.FindLooseSrts(mediaPath);
                    profil.LooseMs += itemTakt.ElapsedMilliseconds - vorLoose;
                    long vorQuellen = itemTakt.ElapsedMilliseconds;
                    // F-M546: die Queue wird je Quelle gefuellt. Ein Item, das nur tvst noch braucht,
                    // steht danach nur in der tvst-Queue — SubDL und mst halten es nicht mehr offen.
                    // F-M1017: EIN Hash je Folge, danach nur noch durchreichen.
                    string? hashDerFolge = null;
                    try
                    {
                        // F-M1075 (Betreiber 16.12.2026: „Es ist die Verschwendung für eine kleine
                        // Aufgabe"): der Scan baute je Item einen NEUEN ContentHashRegistry — und jeder
                        // frische Zugriff liest die Tabelle der Datei-Hashes erneut. F-M1017 hatte das
                        // schon fuer die Quellenpruefung abgestellt, die Zeile davor aber stehen lassen;
                        // gemessen kostete der Scan damit 604 s fuer 2.771 Titel (218 ms je Titel, davon
                        // 489 s in der Quellenpruefung). Jetzt gilt EIN Zugriff je Scan.
                        hashDerFolge = (_scanRegistry ??= new Registry.ContentHashRegistry(Plugin.Instance!.SharedDbContext))
                            .GetMediaHash(mediaPath);
                    }
                    catch (Exception ex)
                    {
                        LogUtil.Detail(_logger, "[Sub Scribe-Seed] media hash not readable for {File}: {Msg}",
                            System.IO.Path.GetFileName(mediaPath), ex.Message);
                    }

                    var todoQuellen = UploadTodoSources(item, mediaPath, config, itemStreams, itemLoose, hashDerFolge);
                    profil.QuellenMs += itemTakt.ElapsedMilliseconds - vorQuellen;
                    profil.GateItems++;
                    if (todoQuellen.Count > 0)
                    {
                        var eintrag = Clone(qi);
                        eintrag.Sources = todoQuellen.Select(quelle => quelle.ToString()).ToList();
                        snapshot.Upload.Add(eintrag);
                        if (!string.IsNullOrEmpty(qi.ItemId))
                        {
                            foreach (var quelle in todoQuellen)
                            {
                                if (!snapshot.UploadBySource.TryGetValue(quelle, out var menge))
                                {
                                    menge = new HashSet<string>(StringComparer.Ordinal);
                                    snapshot.UploadBySource[quelle] = menge;
                                }

                                menge.Add(qi.ItemId);
                            }
                        }
                    }
                }

                if (upGateGelaufen)
                {
                    profil.UploadGateMs += itemTakt.ElapsedMilliseconds - vorUpTor;
                }

                profil.LoopMs += itemTakt.ElapsedMilliseconds;
            }

            // F-M111: LIFO + id-less partition (user decision 12.09.2026).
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
            profil.Log(_logger, dirLabel);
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

            // F-M1070: der Scan ist die letzte Arbeit dieses Laufs — also gibt der Kontext hier seine
            // Zeilen frei und verdichtet. Ohne diesen Aufruf blieb der Speicher nach einem Seeder-Lauf
            // stehen, waehrend Download und Upload ihn schon zurueckgaben.
            scanDb?.ReleaseTracker();

            // F-M1072: der Index des Scans haengt an keiner Zeile mehr. Blieb er stehen, hielten
            // Seeder und Registry die Spurtabelle ihrer Generation fuer immer.
            _scanRegistry?.ForgetIndexes();
            Qa.QaGates.ReleaseDetector(); // F-M1086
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
            // would spend its 15-min metadata ladder on them). Episoden: Series-Ids
            // zählen.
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
            // F-M219 (27.09.2026): the FILE NAME decides type and title before TMDB is
            // asked, exactly as F-M217 established for the pipeline. ResolveIdsOfCore reads
            // `movie.Name` for a Movie, and for an episode that Jellyfin imported as a Movie
            // that name IS the raw file name ("Reacher.S03E01") — the typed search below
            // then asks search/movie for a file name and finds nothing, while the type it
            // assumed came from the library that F-M190/F-M217 stopped trusting.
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

    // F-M189 (24.09.2026): the old parent-walk / name-only resolvers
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
        IReadOnlyList<(string Path, string? Lang, bool HearingImpaired, bool Forced)>? sidecarListing = null)
    {
        try
        {
            var db = Plugin.Instance!.SharedDbContext;
            var targetRaw = TargetLanguagesOf(config);
            var gateListing = LogGateListing(item, mediaPath, config, sidecarListing, targetRaw);

            // F-M217 (27.09.2026, user decision "die id-Aufloesung aus dem Prefilter
            // nehmen"): the id gate is GONE. It asked ResolveIdsOf, which for an item
            // Jellyfin typed as a Movie looks up the raw item name ("Reacher.S03E01")
            // and finds nothing — with DownloadRequireImdb on, such an item never
            // reached the queue, so the pipeline's own ladder (file-name parse plus
            // TYPE-NEUTRAL TMDb search/multi) could never run. Measured 27.09.2026 on
            // the test library: 44 items, 23 with ids, 21 without — 0 of the 21 were
            // queued. The pipeline keeps the fail-closed decision: an item that stays
            // id-less is skipped there (SkippedNoId, no-id requeue), not here.

            // F-M47: refetch gate.
            var searchTracker = new Registry.DownloadSearchTracker(db);
            // F-M950: das Tor fragt die QUELLEN-Stempel. Ohne diese Liste entschiede weiter der alte
            // Gesamtstempel, und ein Eintrag, den eine Quelle nie gesehen hat, fiele hier schon heraus.
            var eingeschaltet = Sources.SourceRegistry.Seats
                .Where(seat => Sources.SourceSwitches.DownloadOn(seat.Key, config))
                .Select(seat => seat.Key)
                .ToList();
            var gap = ScribeDownloadTask.IntervalToGap(config.RefetchInterval);
            bool due = searchTracker.IsDue(item.Id.ToString(), gap, targetRaw, null, eingeschaltet);
            if (!due)
            {
                LogUtil.Detail(
                    _logger,
                    "[Sub Scribe-Seed] gate \"" + Path.GetFileName(mediaPath) + "\" — due=false (refetch window "
                    + gap + ", sources [" + string.Join(",", eingeschaltet) + "]) → not queued");
                return false;
            }

            // F-M320 (operator order 08.10.2026): the QA retry limit is the FIT's budget, so it no
            // longer drops a pair out of the open list. A pair whose candidates were all gate-rejected
            // stays open and is searched again — the burned-release memory (F-M200) keeps the run from
            // re-fetching the same discards, and the download budget (F-M50) bounds each run.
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
            // F-M1038: this branch used to return true without a trace — an item could be queued
            // without a single line saying why. Fail-open stays, silence does not.
            LogUtil.Detail(
                _logger,
                "[Sub Scribe-Seed] gate \"" + Path.GetFileName(mediaPath) + "\" — prefilter EXCEPTION, queued fail-open: "
                + ex.GetType().Name + ": " + ex.Message);
            return true; // prefilter failure → treat as todo (pipeline decides)
        }
    }

    /// <summary>
    /// F-M1038 (Diagnose, Betreiber-Anweisung 15.12.2026): eine Debug-Zeile je Item, die GENAU die
    /// Beweislage zeigt, ueber die das Download-Tor entschieden hat — woher die Dateiliste kam
    /// (Aufrufer-Snapshot oder Verzeichnis), wie viele Eintraege sie hatte, was jeder Name ergab,
    /// und in welchem Zustand das Verzeichnis selbst war. Damit ist eine veraltete Liste von einem
    /// Parser-Fehlgriff zu unterscheiden: die Zeile traegt Zahl UND Namen, eine leere oder
    /// abgeschnittene Liste ist sichtbar statt vermutet.
    /// <para>
    /// Der Rueckgabewert ist die Liste, die das Tor benutzt: bei Debug wird EINMAL gelesen und
    /// weitergereicht, statt hier und in <see cref="OpenPairsOf"/> zweimal.
    /// </para>
    /// </summary>
    private IReadOnlyList<(string Path, string? Lang, bool HearingImpaired, bool Forced)>? LogGateListing(
        BaseItem item,
        string mediaPath,
        Configuration.PluginConfiguration config,
        IReadOnlyList<(string Path, string? Lang, bool HearingImpaired, bool Forced)>? sidecarListing,
        IReadOnlyList<string> targetRaw)
    {
        if (!LogUtil.DetailEnabled)
        {
            return sidecarListing;
        }

        // F-M1040: keine Verzeichnis-Ersatzlesung mehr. Der Scan baut die Liste aus Jellyfins
        // Spuren; fehlt sie, sagt die Zeile das und raet nicht.
        bool fromCaller = sidecarListing != null;
        var listing = sidecarListing ?? new List<(string Path, string? Lang, bool HearingImpaired, bool Forced)>();

        const int shown = 12;
        int take = Math.Min(listing.Count, shown);
        var parts = new List<string>(take);
        for (int i = 0; i < take; i++)
        {
            var e = listing[i];
            parts.Add(
                Path.GetFileName(e.Path) + " => " + (e.Lang ?? "<none>")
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

    /// <summary>F-M1038: die Zielsprachen in der Hausform, wie der Vergleich sie sieht.</summary>
    private static string CanonicalTargetList(Configuration.PluginConfiguration config)
        => string.Join(
            ",",
            TargetLanguagesOfStatic(config).Select(l => LanguageMapper.Canonical(l) ?? l));

    /// <summary>F-M1038: die Pflichtpaare, gegen die das Tor prueft (Sprache plus HI-Variante).</summary>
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
    /// F-M499 (gemessen 15.11.2026, 16:04): hier wurde "schon hochgeladen" QUELLENBLIND gefragt —
    /// <c>ArePositionsTerminal</c> und <c>CountKnownPairs</c> lesen <c>Status=Uploaded</c>, und das heisst
    /// "irgendwo hochgeladen". Ein Lauf, der 27 eingebettete FR-Spuren ueber SubDL hochgeladen hatte, fand
    /// danach jede Spur erledigt, reihte 0 Folgen ein ("scan finished (upload) — 0 upload queued"), und
    /// der zweite Endpunkt bekam seinen eigenen Versuch nie. Jetzt wird JE QUELLE gefragt: das Item ist
    /// todo, sobald EINE Quelle ihre eigene Marke noch nicht hat (F-M488/F-M490).
    /// </para>
    /// <para>
    /// Die Sprache bleibt Sache der Quelle: hier wird keine Sprach- oder Codec-Zuordnung entschieden
    /// (Nutzer-Anweisung 15.11.2026: "Aber halt tvst spezifisch. Das andere mapping ist subdl
    /// spezifisch."). tvst bildet in seinem Client ab, SubDL in seinem — die Kette fragt dort.
    /// </para>
    /// </summary>
    private bool IsUploadTodo(BaseItem item, string mediaPath, Configuration.PluginConfiguration config) =>
        UploadTodoSources(item, mediaPath, config).Count > 0;

    /// <summary>
    /// F-M546: welche Quellen dieses Item fuer sich eingereiht haetten. Dieselbe Frage wie
    /// <see cref="IsUploadTodo"/>, nur mit der Antwort statt einem Ja/Nein — die Queue wird je Quelle
    /// gefuehrt, damit eine Quelle die andere nicht offen haelt.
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
        List<(string Path, string Lang, bool HearingImpaired, bool Forced)>? loose = null,
        string? knownHash = null)
    {
        var offen = new List<Configuration.SubtitleProvider>();
        try
        {
            // F-M499: nur Quellen, die auch wirklich antreten — Schalter UND Konfiguration (F-M497).
            // Eine Quelle, die die Kette ohnehin ueberspringt, darf die Queue nicht fuellen.
            // F-M509/F-M512: und nur die Adresse der Familie, die diese Medienart fuehrt — die Art
            // kommt aus dem STORE, nicht mehr allein vom Jellyfin-Typ (siehe MediaKindFor).
            bool? isSeries = MediaKindFor(item, mediaPath);
            foreach (var quelle in UploadSources(config, isSeries))
            {
                if (UploadTodoFor(item, mediaPath, config, quelle, probe, loose, knownHash))
                {
                    offen.Add(quelle);
                }
            }

            return offen; // leer heisst: jede angetretene Quelle hat ihre Marke
        }
        catch
        {
            // prefilter failure → treat as todo (pipeline decides) fuer ALLE Quellen
            return UploadSources(config, null);
        }
    }

    /// <summary>
    /// F-M512 (Nutzerentscheidung 15.11.2026: „Ja den typ augrund tmdb bestimmen"): die Medienart für
    /// die Frage, WELCHE Adresse der tvst-Familie zuständig ist — der STORE zuerst, Jellyfins Typ nur
    /// als Rückfall.
    /// <para>
    /// WARUM DER STORE DIE BESSERE QUELLE IST: die Auflösung der Pipelines überschreibt Jellyfins Typ
    /// (Dateiname, dann TMDb) und schreibt das Ergebnis über
    /// <c>ContentHashRegistry.PatchMediaMetadata</c> in die Medienzeile — der Einreiher las bisher nur
    /// das Item und sah die Korrektur nie. Gemessen 15.11.2026: Jellyfin führt die Folge als Film, TMDb
    /// sagt Serie → nur die Filmadresse wurde erwogen, eine offene tvst-Quelle bekam das Item nie;
    /// umgekehrt wurde eine nie erfüllbare Adresse in jedem Scan neu eingereiht (No-op-Läufe).
    /// </para>
    /// <para>
    /// DER ZUGRIFF BLEIBT BILLIG: <see cref="Registry.ContentHashRegistry.MediaKindIsSeries"/> ist EINE
    /// Abfrage über den Primärschlüssel je Item, ohne Netzaufruf und ohne TMDb-Request; der Medien-Hash
    /// kommt aus demselben OSHash-Cache, den der Einreiher in <see cref="UploadTodoFor"/> ohnehin
    /// fragt. Was die Zeile nicht belegt, belegt sie nicht — dann antwortet der Store <c>null</c>.
    /// </para>
    /// <para>
    /// UND DIE ZUSAGE BLEIBT: ist die Art weder im Store belegt noch am Item ablesbar, gibt diese
    /// Methode <c>null</c> zurück, und <see cref="UploadSources"/> lässt dann BEIDE Adressen stehen —
    /// „lieber ein Item zu viel" (F-M499/F-M509).
    /// </para>
    /// </summary>
    /// <param name="item">Jellyfin-Item, die Rückfall-Quelle.</param>
    /// <param name="mediaPath">Pfad der Mediendatei, über den OSHash der Schlüssel der Medienzeile.</param>
    /// <returns>Wahr für eine Serie, falsch für einen Film, null wenn beides nichts sagt.</returns>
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
    /// F-M512: die Medienzeile als Auskunft über die Art, ohne Netz und ohne Dateiinhalt.
    /// <para>
    /// Ein Fehler hier darf den Scan nicht anhalten und keine Art behaupten: dann gilt „der Store sagt
    /// nichts", und <see cref="MediaKindFor"/> fällt auf Jellyfins Typ zurück.
    /// </para>
    /// </summary>
    /// <param name="mediaPath">Pfad der Mediendatei.</param>
    /// <returns>Wahr/falsch laut Store, null wenn der Store nichts belegt.</returns>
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
    /// F-M499: die Quellen, die im Upload wirklich antreten — dieselbe Doppelfrage, die die Kette vor
    /// dem Start jeder Quelle stellt (<see cref="Configuration.PluginConfiguration.IsUploadEnabled"/>
    /// und <see cref="Configuration.PluginConfiguration.IsConfiguredForUpload"/>), hier fuer die Queue.
    /// <para>
    /// F-M509/F-M512: die Medienart wird mitgefragt — eine Serie geht an tvsubtitles.net, ein Film an
    /// moviesubtitles.org. Eine Queue, die die fremde Adresse mitzaehlt, reiht dieselbe Datei in jedem
    /// Lauf wieder ein, obwohl diese Adresse sie nie bekommen kann. Die Art kommt aus dem Store, sonst
    /// von Jellyfin (<see cref="MediaKindFor"/>); ist sie nirgends belegt, bleiben beide Adressen
    /// stehen.
    /// </para>
    /// </summary>
    /// <param name="config">Configuration to read the two switches from.</param>
    /// <param name="isSeries">Wahr für eine Serie, falsch für einen Film, null wenn nicht ablesbar.</param>
    /// <returns>The sources that may take part in this upload direction.</returns>
    private static List<Configuration.SubtitleProvider> UploadSources(
        Configuration.PluginConfiguration config, bool? isSeries = null)
    {
        // F-M769: die Quellen kommen aus den SITZEN der Registry — Fähigkeit (kann hochladen?), Medienart
        // und Schalter sagen die Quellen selbst. Eine neue Quelle erscheint hier ohne Aenderung.
        var quellen = new List<Configuration.SubtitleProvider>();
        foreach (Sources.SourceCapabilities seat in Sources.SourceRegistry.Seats
                     .Where(seat => seat.CanUpload)
                     .Where(seat => isSeries is not { } art || seat.Serves(art))
                     .Where(seat => Sources.SourceSwitches.UploadOn(seat.Key, config)))
        {
            if (Api.Endpoints.Provenance.Provider(seat.Key) is { } quelle && config.IsConfiguredForUpload(quelle))
            {
                quellen.Add(quelle);
            }
        }

        return quellen;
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
    /// <param name="quelle">The source this answer is about.</param>
    /// <returns>True when this source still has something to do here.</returns>
    /// <summary>
    /// F-M546: die Queue je Quelle in der Scan-Zeile — „61 tvsubtitles, 92 subdl" statt einer nackten
    /// Zahl. Ohne diese Aufschluesselung sagt die Zahl nicht, wen sie meint.
    /// </summary>
    /// <param name="snapshot">The scan result.</param>
    /// <returns>A suffix like " (tvsubtitles 61, subdl 92)", empty when nothing is queued.</returns>
    private static string PerSourceSummary(SeedSnapshot snapshot)
    {
        if (snapshot.UploadBySource.Count == 0)
        {
            return string.Empty;
        }

        var teile = snapshot.UploadBySource
            .OrderByDescending(paar => paar.Value.Count)
            .Select(paar => string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "{0} {1}",
                Api.Endpoints.Provenance.Name(paar.Key),
                paar.Value.Count));
        return " (" + string.Join(", ", teile) + ")";
    }

    private bool UploadTodoFor(
        BaseItem item,
        string mediaPath,
        Configuration.PluginConfiguration config,
        Configuration.SubtitleProvider quelle,
        StreamProbe? probe = null,
        List<(string Path, string Lang, bool HearingImpaired, bool Forced)>? loose = null,
        string? knownHash = null)
    {
        try
        {
            var db = Plugin.Instance!.SharedDbContext;

            // F-M1103: jeder stille Ausgang nennt seinen Grund. Ohne diese Zeile ist "0 upload
            // queued" von "nichts zu prüfen" nicht zu unterscheiden.
            bool Nein(string grund, string datei)
            {
                LogUtil.Detail(_logger, "[Sub Scribe-Seed] skip \"" + datei + "\" — " + grund + " [F-M1103]");
                return false;
            }

            // F-M1017: EIN Registry (und damit EIN OshashCache) je Scan. Vorher baute jeder Aufruf
            // sein eigenes, und jeder frische Cache hat die Tabelle der Datei-Hashes neu gelesen —
            // bei ~4.000 Aufrufen je Scan ist das der Unterschied zwischen 198 s und unter einer
            // Sekunde. Der Cache ist DB-gestuetzt, muss aber dieselbe Instanz sein, um zu wirken.
            var registry = _scanRegistry ??= new Registry.ContentHashRegistry(db);

            var allSubs = (probe?.Get() ?? _mediaSourceManager.GetMediaStreams(item.Id))?
                .Where(s => s.Type == MediaStreamType.Subtitle && !s.IsExternal)
                .ToList() ?? new List<MediaStream>();
            // F-M246/F-M284: a forced track is not upload work — asked through the ONE predicate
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

                return SidecarsNeedWork(looseOnly, looseHash, quelle);
            }

            // F-M1017: der Medien-Hash wird EINMAL je Folge berechnet (Aufrufer) und hier nur
            // uebergeben. Vorher holte sich JEDE Quelle einen eigenen ContentHashRegistry mit eigenem,
            // leerem Oshash-Cache — und jede dieser Instanzen hat die Datei neu gelesen. Gemessen:
            // 198 s fuer 1.626 Folgen; mit warmem Cache lag derselbe Scan bei 0,8 s.
            string? mediaHash = knownHash ?? registry.GetMediaHash(mediaPath);
            if (mediaHash == null)
            {
                return true;
            }

            // F-M557/F-M563 (Operator-Entscheidung 16.11.2026: „Und die queue wird nur aus files
            // gebildet deren Quellstempel nich zu ist?"): die Queue entsteht aus dem offenen Stempel.
            // Ist die Datei für diese Quelle zu — Stempel da und Spursignatur unveraendert —, wird sie
            // hier gar nicht erst eingereiht: kein Eintrag, keine Extraktion, kein API-Aufruf. Genau
            // das macht den vollen Durchlauf billig, ohne dass es einen zweiten (inkrementellen) Modus
            // braucht. Die Signatur zaehlt PAARE, nicht Spuren (F-M562), und die Frage ist dieselbe,
            // die der Kopf des Laufs stellt (IsCompleteFor).
            // F-M557/F-M562 (Operator-Korrektur 17.11.2026): Signatur und Stempel fragen JE SPUR, nicht je
            // (Sprache, HI)-Paar — die Urteile im Store haengen an der Position. Dieselbe Signatur wie im
            // Kopf des Laufs, sonst schreibt der eine, was der andere nicht liest (PositionSignatureOf).
            var seedPosen = textStreams
                .Select(s => (
                    Position: allSubs.FindIndex(x => x == s),
                    Language: Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical(s.Language) ?? string.Empty,
                    Hi: Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsHearingImpairedStream(s)))
                .Where(p => p.Position >= 0)
                .ToList();
            if (registry.IsCompleteFor(
                    mediaHash, quelle, Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry.PositionSignatureOf(seedPosen)))
            {
                return Nein("file mark closed for this source (IsCompleteFor)", Path.GetFileName(mediaPath));
            }

            // ============================================================
            // F-M540 (Operator-Anweisung 16.11.2026: „Prüfung bereits im seeder ob sprache / sub
            // bereits als hochgeladen markiert ist. Wenn ja skip. Prüfung für subdl und tvst,
            // jeweils eine eigene queue"): die Sprache der SEITE gilt schon hier, nicht erst in der
            // Kette (dort seit F-M538). Führt die Seite KEINE der getaggten Sprachen dieser Datei,
            // kann sie hier nie etwas bekommen — ihre Marke bleibt für immer leer, und der Eintrag
            // stand trotzdem in jedem Lauf in ihrer Queue (gemessen 16.11.: Cunk on Cinema
            // S01E01–E06, 6 Einträge, je 22 Sprachen, 8 davon ID/HE/NO/TH/VI/HR/TL/ET, die tvst
            // nicht führt — 156 Selbst-Echo-Zeilen, 0 echte Uploads).
            // Ungetaggte Spuren halten den Eintrag offen: ihre Sprache steht erst nach dem
            // Extrahieren fest, und geraten wird nicht.
            // Der Rest der Prüfung bleibt unverändert — die Marken je Quelle liest weiter
            // ArePositionsTerminalFor/CountKnownPairsFor (F-M499).
            // ============================================================
            // F-M769: die Pruefung gilt jeder Quelle, die eine GESCHLOSSENE Sprachliste fuehrt — die
            // Sprachauskunft der Quelle sagt das selbst (SubDL fuehrt keine und bleibt offen).
            if (Sources.SourceRegistry.Seat(Api.Endpoints.SourceOrder.KeyOf(quelle))?.Language?.Supported is not null)
            {
                bool anyUntagged = textStreams.Any(s => string.IsNullOrWhiteSpace(s.Language));
                bool anyCarried = textStreams.Any(s =>
                {
                    if (string.IsNullOrWhiteSpace(s.Language))
                    {
                        return false;
                    }

                    string? mapped = LanguageMapper.MapToSubdl(s.Language) ?? s.Language;
                    // F-M735: die Sprachauskunft der QUELLE, nicht die Tafel ihres HTTP-Clients.
                    return Sources.SourceLanguages.NimmtSprache(
                        Api.Endpoints.SourceOrder.KeyOf(quelle), mapped);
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
            // F-M499: "settled" heisst "fuer DIESE Quelle erledigt" — eine Terminalzeile liest
            // Status=Uploaded und damit "irgendwo hochgeladen"; ArePositionsTerminalFor fragt die
            // eigene Marke der Quelle (F-M488/F-M490) und laesst eine verworfene Spur fuer alle gelten.
            if (registry.ArePositionsTerminalFor(mediaHash, textStreams.Select(s => allSubs.FindIndex(x => x == s)), quelle))
            {
                var looseHere = loose ?? Pipeline.UploadPipeline.FindLooseSrts(mediaPath);
                if (!SidecarsNeedWork(looseHere, mediaHash, quelle))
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

                if (registry.CountKnownPairsFor(mediaHash, quelle) >= needed.Count + untagged)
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
    /// mirrors the uploader's F-M17c final net (user request 13.09.2026:
    /// seeder decides sidecars via content hashes). File reads only happen
    /// for sidecars that pass the registry lookups — settled items cost two
    /// dictionary hits and no I/O.
    /// </summary>
    /// <param name="loose">Loose sidecars beside the media file.</param>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="quelle">The source this answer is about (F-M499).</param>
    /// <returns>True when this source still has work on a sidecar here.</returns>
    private bool SidecarsNeedWork(
        List<(string Path, string Lang, bool HearingImpaired, bool Forced)> loose,
        string mediaHash,
        Configuration.SubtitleProvider quelle)
    {
        // F-M556 (Befund 16.11.2026): die Regel steht ab jetzt EINMAL in
        // <see cref="Pipeline.UploadPipeline.SidecarsNeedWorkFor"/> — der Seeder reihte Items ein, deren
        // lose Seitenwagen offen waren, und der Kopf des Laufs warf sie weg, weil er nur die
        // eingebetteten Spuren ansah (292 Wegwuerfe, 0 Uploads im 21:28-Zyklus). Zwei Kopien derselben
        // Frage haetten den Fehler nur wieder erlaubt.
        return Pipeline.UploadPipeline.SidecarsNeedWorkFor(
            loose, mediaHash, quelle, new Registry.ContentHashRegistry(Plugin.Instance!.SharedDbContext));
    }

    private List<string> TargetLanguagesOf(Configuration.PluginConfiguration config)
        => config.DownloadLanguages
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.ToUpperInvariant())
            .Distinct()
            .ToList();

    /// <summary>
    /// F-M282 (user decision 02.10.2026): the subtitle DATA missing for this file, at the grain of
    /// the datum.
    /// <para>
    /// This replaces the language-keyed <c>MissingLanguagesOf</c>, and with it the fourth copy of
    /// the sidecar-name parse (F-M239: a copy without the <c>sdh</c> marker read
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
        IReadOnlyList<(string Path, string? Lang, bool HearingImpaired, bool Forced)>? sidecarListing = null)
    {
        // F-M246: one rule with the pipeline — a forced track does not make its language present.
        // The language-level stream evidence only counts when the configuration says embedded
        // tracks are coverage (DownloadOnlyMissing); the embedded ROWS the registry holds are
        // always consulted by the reader itself, because a stored row is a fact.
        // F-M333: with "Only missing languages" OFF, embedded/foreign evidence must not close a pair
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
    /// F-M261 (user decision 30.09.2026): gives an untagged or <c>und</c> subtitle track its real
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
    /// <item>find the tracks that carry no usable tag (one ffmpeg pass, F-M5);</item>
    /// <item>detect their language offline, with the 2 KB floor (F-M74);</item>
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
    /// F-M261 with F-M311: resolves untagged tracks and writes the found languages back, returning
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

            // F-M1015: NUR erkennen, NICHTS in die Datei schreiben. Die Anweisung vom 13.12.2026 ist
            // eindeutig („Lass das file unangetastet"): ein Kennzeichen im Container macht aus einer
            // 55652-Byte-Datei eine andere, aendert ihren Hash und zwingt danach jeden Store-Umzug mit.
            // Die Sprache ist im Store genauso gut aufgehoben — und der Hash bleibt stabil.
            var resolved = gate.RunAsync(
                    mediaPath, streams, Pipeline.FfmpegTools.ResolvePath(config, _logger), System.Threading.CancellationToken.None,
                    writeToContainer: false)
                .GetAwaiter().GetResult();

            if (resolved.Tracks.Count == 0)
            {
                return 0;
            }

            // The file was rewritten: it has a new identity. Move everything it owned across, or it
            // keeps two rows and the marks stay on the dead one (F-M261).
            if (resolved.OldHash != null && resolved.NewHash != null)
            {
                int moved = registry.ReplaceMediaIdentity(resolved.OldHash, resolved.NewHash);

                // F-M262: the write itself is reported by the gate at NORMAL — file, count, languages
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
            // F-M1015: erst die normale Beobachtung, DANN das Ergebnis der Erkennung. Vorher stand es
            // umgekehrt, und weil Jellyfin seine Stream-Liste innerhalb eines Scans zwischenspeichert,
            // konnte der zweite Durchgang die eben notierte Sprache wieder als „unbekannt" ueberschreiben.
            // Die erkannte Sprache ist die bessere Auskunft und muss zuletzt stehen.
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

            // F-M311 (user decision 07.10.2026): the statistics line counts FILES, not codes — so a
            // file that got three tags counts once, not three times. Which is the question the line
            // answers: "how many files did the run edit", not "how many tags exist now". The GATE
            // keeps reporting the per-track number (its own Normal line names the count and the
            // languages); only what reaches the statistics row is collapsed to one per file.
            // Deliberately `1`, not `resolved.Written`: the file was written, and how OFTEN is a
            // detail the per-file line carries.
            return 1;
        }
        catch (Exception ex)
        {
            // Never a precondition: the item is queued by the rules that applied before this gate.
            LogUtil.Detail(_logger, "[Sub Scribe-Seed] language allocation skipped for {File}: {Msg}",
                System.IO.Path.GetFileName(mediaPath), ex.Message);
            // F-M903: a disposed service provider means the host is taking the plugin down — the
            // scan must not walk into the same wall for every remaining item.
            if (ScribeScanStop.HostIsGoingAway(ex))
            {
                ScribeScanStop.Signal();
            }

            return 0;
        }
    }

    /// <summary>
    /// F-M725 (gemessen 24.11.2026): EIN Zugriff auf Jellyfins Stream-Liste je Item und Scan.
    /// <para>
    /// Vorher fragte ein einziger Scan dieselbe Liste bis zu sechsmal ab — zweimal im Rumpf
    /// (<see cref="ObserveEmbeddedFacts"/>, <see cref="AllocateMissingLanguageCodes"/>), einmal je
    /// Quelle in <see cref="UploadTodoFor"/> (bis zu drei) und einmal im Download-Gate. Jeder Aufruf
    /// geht durch <c>IMediaSourceManager</c>; ist der Eintrag nicht mehr im Cache, kostet er einen
    /// Probe der Datei. Der Upload-Scan lag deshalb bei 84 ms/Item gegen 30 ms/Item im reinen
    /// Download-Scan (209,8 s gegen 75,1 s bei 2 500 Items).
    /// </para>
    /// <para>
    /// WARUM NICHT EINE EINFACH GERECHNETE LISTE: 169 Items je Scan werfen hier
    /// <c>Cannot access a disposed object</c>, und jeder Aufrufer hat einen EIGENEN Umgang damit —
    /// <see cref="ObserveEmbeddedFacts"/> und <see cref="AllocateMissingLanguageCodes"/> ueberspringen
    /// ihre Arbeit, <see cref="UploadTodoFor"/> reiht das Item ein („todo, die Kette entscheidet").
    /// Ein verschluckter Fehler wuerde die 169 stillschweigend aus der Upload-Queue nehmen. Diese
    /// Sonde merkt sich den Fehler und wirft ihn bei JEDEM Abruf erneut — ein echter Zugriff,
    /// unveraendertes Verhalten an jeder Aufrufstelle.
    /// </para>
    /// </summary>
    /// <summary>F-M1017: der eine Registry-Zugriff eines Scans (siehe UploadTodoFor).</summary>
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

        /// <summary>Ein Zugriff, beliebig oft wiederholt; ein Fehler wird beim ersten Mal gemerkt und
        /// danach erneut geworfen.</summary>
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
    /// F-M257: writes the embedded tracks of this file into the registry as OBSERVATIONS.
    /// <para>
    /// This is the write path the embedded area never had. It runs for every scanned item in both
    /// directions and regardless of <c>UploadEnabled</c>, because the facts are the file's, not a
    /// work decision: which language sits at which position, and whether that track is
    /// hearing-impaired. Readers (the HI question, F-M254) can then answer from the registry on an
    /// install where the uploader never runs.
    /// </para>
    /// <para>
    /// Positions are computed against the UNFILTERED subtitle list, exactly like the upload
    /// pipeline does: ffmpeg's <c>0:s:N</c> counts bitmap and forced tracks too, so an index taken
    /// from a filtered list would point at a different stream. Forced tracks are skipped for the
    /// same reason the pipeline skips them (F-M246) — a forced track carries a handful of cues for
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

            // F-M257: one shared enumeration (SidecarNaming.EmbeddedTracks) — position against the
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
            // F-M903: same brake as in the language gate — a disposed service provider is the host
            // leaving, not a property of this file.
            if (ScribeScanStop.HostIsGoingAway(ex))
            {
                ScribeScanStop.Signal();
            }

            return 0;
        }
    }

    /// <summary>
    /// F-M312: true when EITHER direction has a dry run armed, so the write halves must stand down.
    /// One predicate for the whole seeder, mirroring <c>LanguageTagGate.DryRunActive</c> — the seeder
    /// belongs to no direction (it scans before both), so tying a write to one switch would let the
    /// other dry run edit the library, which is exactly what F-M22 forbids.
    /// </summary>
    private static bool DryRunActive()
        => Plugin.Instance?.Configuration is { } c && (c.DryRun || c.DownloadDryRun);

    /// <summary>
    /// F-M259: writes the loose .srt files beside this media into the registry as OBSERVATIONS.
    /// <para>
    /// The sidecar area's only writers were the two pipelines, both behind their own switch — so a
    /// subtitle file that no plugin run ever touched (another tool wrote it, it predates the
    /// registry, or upload is off) had no row. The download side reads the DISK for "is the language
    /// there?" but asks the REGISTRY for the HI question (F-M254): for such a file the language
    /// looked present and its hearing-impaired variant looked absent, on every run.
    /// </para>
    /// <para>
    /// The read is the sidecar's content, because content is the sidecar's identity — the same rule
    /// the uploader follows, so a row observed here is the row the uploader would find. Failure is
    /// swallowed: an observation is an improvement, never a precondition.
    /// </para>
    /// </summary>
    /// <param name="mediaPath">Media file path.</param>
    /// <returns>Number of rows created or changed (F-M1024: nothing is renamed any more).</returns>
    private SidecarObservation ObserveSidecarFacts(
        string mediaPath,
        IReadOnlyList<(string Path, string? Lang, bool HearingImpaired, bool Forced)>? sidecarListing = null)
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
            // F-M725 (gemessen 24.11.2026): die Zeilen der Seitenwagen EINMAL holen, damit die
            // Stempel-Frage unten nicht je Datei eine Abfrage kostet.
            var knownSidecars = registry.GetSidecars(mediaHash);
            // F-M239/F-M259: the shared name reader (SidecarNaming.List), NOT the seeder's own
            // FindLooseSrts below — that copy returns bare paths and carries no language or HI
            // marker, so it cannot answer the question this method records. Reading a name here with
            // a fifth parser is exactly how the earlier four drifted apart.
            foreach (var (loosePath, looseLang, looseHi, looseForced) in
                     Pipeline.UploadPipeline.FindLooseSrts(mediaPath, sidecarListing))
            {
                // F-M725: ein benannter, bereits erfasster und seit dem letzten Sehen unveraenderter
                // Seitenwagen wird NICHT mehr gelesen. Gemessen: 1 287 Seitenwagen-Zeilen lagen bei jedem
                // Scan als vollstaendiger File.ReadAllText an — auf einem Netzlager der teuerste Teil
                // dieses Durchlaufs, obwohl der Hash schon im Store steht. Benannt heisst: es gibt nichts
                // zu erkennen und nichts umzubenennen, der Inhalt wird also nirgends gebraucht. Die
                // ObserveSidecar-Zeile unten bleibt und frischt `LastSeen` weiter auf.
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
                    // F-M278 (user decision 01.10.2026): the NAME carries no language, so the text has
                    // to. The 2 KB floor still refuses a verdict from too little text, and a detection
                    // that returns nothing leaves the file exactly as it is. Only a detection that
                    // names a language continues.
                    //
                    // Detection needs no ffmpeg here: an .srt is plain text and is already in hand.
                    //
                    // F-M314 (user decision 07.10.2026): the gate is `Allocate missing language codes`,
                    // the SAME switch that governs the container write (F-M261). A rename allocates a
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
                // F-M725: liegt er schon im Store und die Datei ist unveraendert, wird er nicht neu gerechnet.
                string contentHash = knownHash ?? Registry.ContentHashRegistry.ComputeHash(content);
                string factPath = loosePath;

                // F-M1024 (Bediener-Entscheidung 13.12.2026, „Umbenennen ganz lassen"): der Seeder
                // fasst keine Datei mehr an. Bis hierher bekam eine lose <Film>.srt nach der
                // Spracherkennung ein Sprachkuerzel in den Namen geschrieben — derselbe Umgang mit
                // einer fremden Datei, den F-M1015 fuer den Container beendet hat. Die erkannte
                // Sprache steht im Store; der Name bleibt, wie der Betreiber ihn angelegt hat.
                if (wasUnlabeled)
                {
                    LogUtil.Detail(
                        _logger,
                        "[Sub Scribe-Seed] {File} names no language — detected {Lang}; the name is left as it is (F-M1024).",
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
    /// F-M1011: die Stufen eines Scans, als Zahlen. Anlass: ein Leerlauf-Scan kostete am 13.12.2026
    /// 5:51 fuer „0 upload queued" (1 159 Filme, 87 Serien, 1 490 Folgen) — ohne diese Zeile waere
    /// jede Optimierung geraten.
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

        /// <summary>F-M1016: der Verzeichnisblick je Item (FindLooseSrts).</summary>
        public long LooseMs { get; set; }

        /// <summary>F-M1016: die Quellenpruefung je Item (UploadTodoSources).</summary>
        public long QuellenMs { get; set; }

        /// <summary>F-M1016: wie viele Items das Upload-Tor ueberhaupt betreten haben.</summary>
        public int GateItems { get; set; }

        public int Items { get; set; }

        /// <summary>F-M1088: zugeteilte Bytes beim Start des Scans.</summary>
        public long AllocatedAtStart { get; set; }

        public int Seen { get; set; }

        public bool UploadTorStart { get; set; }

        public void Log(Microsoft.Extensions.Logging.ILogger logger, string direction)
        {
            double jeItem = Items == 0 ? 0 : (double)LoopMs / Items;
            LogUtil.Normal(
                logger,
                "[Sub Scribe-Seed] scan profile ({Direction}, F-M1011): enumerate {Enumerate} ms, {Items} item(s) in {Loop} ms ({PerItem:0} ms each) — sidecar {Sidecar} ms, observe {Observe} ms, language codes {Alloc} ms, download gate {Down} ms, upload gate {Up} ms (of {GateItems} item(s): folder {Loose} ms, sources {Quellen} ms)",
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
                QuellenMs);
            double allocMb = (GC.GetTotalAllocatedBytes(false) - AllocatedAtStart) / 1048576.0;
            LogUtil.Detail(
                logger,
                "[Sub Scribe-Seed] scan allocation (F-M1088): {Mb:0.0} MB for {Items} item(s), {PerItem:0.00} MB each",
                allocMb, Items, Items == 0 ? 0 : allocMb / Items);
            var fragen = Registry.ContentHashRegistry.GateStats();
            if (fragen != null)
            {
                LogUtil.Detail(logger, "[Sub Scribe-Seed] gate questions (F-M1019): {Fragen}", fragen);
            }
        }
    }
}
