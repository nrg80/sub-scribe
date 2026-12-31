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
using System.IO;
using System.Xml.Linq;
using Jellyfin.Plugin.SubScribe.Data;
// The cadence enums live in the Configuration namespace. Imported as a namespace, NOT reached
// through the `Configuration` property of this class, which would resolve to the config object and
// not to the type (the migration in DiceSchedulerConfig needs the TYPES).
using Jellyfin.Plugin.SubScribe.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Pipeline;

namespace Jellyfin.Plugin.SubScribe;

/// <summary>
/// Main plugin entry point for Sub Scribe (upload + download pipelines).
/// </summary>
public class Plugin : BasePlugin<Configuration.PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Application paths.</param>
    /// <param name="xmlSerializer">XML serializer.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer, ILoggerFactory loggerFactory)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        _loggerFactory = loggerFactory;
        DiceSchedulerConfig();

        // (rework 25.09.2026): clear any leftover run-lock block file. After a restart
        // no previous run can still be alive, so a file found here is always a corpse —
        // without this, the stale-detection path has to discover that the hard way.
        Pipeline.PipelineRunLock.ClearOnStartup(
            _loggerFactory?.CreateLogger("SubDL-Lock")
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        // LG-15 (operator instruction 19.11.2026): the same dead-run thought for the worker rows. The
        // end of a row is written only by Finish and MarkCancelled, and both need the running
        // process: if Jellyfin died in the middle of a run (19.11.2026, 04:36:40, download at item 1015/1417),
        // "Ended" stayed empty and "Outcome" stayed at "run" — the display reported "running", and the stop button
        // answered "no cycle active", because there was no cycle left that it could have aborted.
        // Explicitly NO user stop (LG-15): the outcome is "failed", the detail names the
        // reason, otherwise an operator would be credited with a button press that nobody made.
        try
        {
            int beendet = WorkerRuns.CloseOpenRunsOnStartup(
                // CF-18: honest wording. "process ended mid-run" claimed an abort that the
                // cleanup cannot see — on 13.12. it stood on a run that had finished at 15:02
                // and simply had not been ticked off.
                "the row was still open at the next start — no end was recorded");
            if (beendet > 0)
            {
                Pipeline.LogUtil.Normal(
                    _loggerFactory?.CreateLogger("SubDL-Start")
                        ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                    "[Sub Scribe] closed {Count} worker row(s) a previous process left open — nothing was running any more (LG-15).",
                    beendet);
            }
        }
        catch (Exception ex)
        {
            _loggerFactory?.CreateLogger("SubDL-Start")?.LogWarning(
                "[Sub Scribe] closing the worker rows left open by a previous process failed: {Msg}",
                ex.Message);
        }

        // QA-15: the tvst findings report through the same path as everything else — one reporting point.
        // LG-09 (operator 19.12.2026: "Debug for the whole write / fetch chain"): the
        // marker store keeps no logger of its own. The hook hangs here so that every row lands in the
        // same log as the run that caused it — key and result per
        // write and read operation.
        var marksLog = _loggerFactory?.CreateLogger("SubDL-Mark");
        Jellyfin.Plugin.SubScribe.Data.SourceStore.Trace = msg =>
        {
            if ((Instance?.Configuration?.LogMode ?? Jellyfin.Plugin.SubScribe.Configuration.LogLevelMode.Normal) != Jellyfin.Plugin.SubScribe.Configuration.LogLevelMode.Normal)
            {
                marksLog?.LogInformation("[Sub Scribe-Mark] {Msg}", msg);
            }
        };

        var tvstLog = _loggerFactory?.CreateLogger("SubDL-Tvst");
        Api.TvstMetadataChecks.OnMessage = msg => tvstLog?.LogInformation("{Msg}", msg);

        // ST-27: the transition of the source settings into their own files — ONCE on the first
        // start, never again afterwards (the mark in `sources/` says so). It stands here and not only at the
        // registry build, so that a server that never starts a run still has its files.
        // Errors here must not prevent the start: they are reported, the sources then simply
        // count as not configured.
        try
        {
            var adopted = Sources.SourceSettingsSeed.Ensure(DataFolderPath, Configuration);
            if (adopted.Count > 0)
            {
                _loggerFactory?.CreateLogger("SubDL-Start")?.LogInformation(
                    "[Sub Scribe] the settings of {Count} source(s) were moved into their own file: {Keys} (ST-27).",
                    adopted.Count,
                    string.Join(", ", adopted));
            }

            // ST-28: adding the account password afterwards — its own mark.
            var credentials = Sources.SourceSettingsSeed.EnsureCredentials(DataFolderPath, Configuration);
            if (credentials.Count > 0)
            {
                _loggerFactory?.CreateLogger("SubDL-Start")?.LogInformation(
                    "[Sub Scribe] the account password of {Count} source(s) now lives in their own file: "
                    + "{Keys} (ST-28).",
                    credentials.Count,
                    string.Join(", ", credentials));
            }

            // ST-29: the same addition for packs and reporting — its own mark.
            var faehigkeiten = Sources.SourceSettingsSeed.EnsureCapabilitySwitches(DataFolderPath, Configuration);
            if (faehigkeiten.Count > 0)
            {
                _loggerFactory?.CreateLogger("SubDL-Start")?.LogInformation(
                    "[Sub Scribe] the packs and report switch of {Count} source(s) now lives in their own "
                    + "file: {Keys} (ST-29).",
                    faehigkeiten.Count,
                    string.Join(", ", faehigkeiten));
            }

            // ST-28: adding the direction switches afterwards. Its own mark, its own call — the migration from
            // ST-27 has long run on a live instance, but this addition has not.
            var moveDirections = Sources.SourceSettingsSeed.EnsureDirectionSwitches(DataFolderPath, Configuration);

            // ST-28: migrating the earlier "SubDL only" settings into the source file.
            _ = Sources.SourceSettingsSeed.EnsureSubdlSwitches(DataFolderPath, Configuration);
            if (moveDirections.Count > 0)
            {
                _loggerFactory?.CreateLogger("SubDL-Start")?.LogInformation(
                    "[Sub Scribe] the upload/download switch of {Count} source(s) now lives in their own file: "
                    + "{Keys} (ST-28).",
                    moveDirections.Count,
                    string.Join(", ", moveDirections));
            }

            // RS-11 addendum 5: the  recovery-fire toggles are retired — a cap of 0 now
            // means "no fires". Translate a stored-off switch into zero caps once, then drop it.
            Configuration.MigrateRecoveryFireSwitches();
        }
        catch (Exception ex)
        {
            _loggerFactory?.CreateLogger("SubDL-Start")?.LogWarning(
                "[Sub Scribe] moving the source settings into their own files failed: {Msg}", ex.Message);
        }

        // Stats period start defaults to plugin install/first start —
        // the GUI "since" always shows a real date until "Reset statistics" re-sets it.
    }

    /// <summary>
    /// Reads the cumulative GUI counters from the database. Creates the row on first use so the
    /// caller always gets a valid object instead of a null check.
    /// </summary>
    /// <returns>The stored counters (never null).</returns>
    public Data.StatusStatsEntity GetStatusStats()
    {
        // LG-03 (operator finding 12.12.2026: "Lots of zeros for yesterday 2 pm"): read fresh from the
        // file. The row store of the area keeps its instances for life, and the statistics
        // are written only once per run — the page therefore read the state that an
        // earlier context had loaded.
        var db = SharedDbContext;
        var row = db.StatusStats.ReadFresh("status");
        if (row == null)
        {
            row = new Data.StatusStatsEntity { Id = "status", SinceUtc = DateTime.UtcNow, Updated = DateTime.UtcNow };
            db.StatusStats.Upsert(row);
            db.FlushPending();
        }

        //  (finding 13.12.2026, 13:54): HERE the migration stood AFTER the row construction, and the
        // answer came from the journal alone. On prod the journal was empty, the old row was created on
        // the first read — and the display then stood at 0, although 167/167 were stored.
        // A zero that follows from an empty journal is no answer. Therefore: first the
        // migration, then the sum — and if the journal knows nothing at all, the row remains the
        // answer, as before.
        Pipeline.StatisticsLedger.EnsureBaseline(db);
        if (!Pipeline.StatisticsLedger.HatEreignisse(db))
        {
            return row;
        }

        row.Uploaded = Pipeline.StatisticsLedger.Sum(db, "Uploaded");
        row.UploadedSubs = Pipeline.StatisticsLedger.Sum(db, "UploadedSubs");
        row.SeasonPacksUploaded = Pipeline.StatisticsLedger.Sum(db, "SeasonPacksUploaded");
        row.SeasonPackSubsUploaded = Pipeline.StatisticsLedger.Sum(db, "SeasonPackSubsUploaded");
        row.Downloaded = Pipeline.StatisticsLedger.Sum(db, "Downloaded");
        row.DownloadedSubs = Pipeline.StatisticsLedger.Sum(db, "DownloadedSubs");
        row.SeasonPacksDownloaded = Pipeline.StatisticsLedger.Sum(db, "SeasonPacksDownloaded");
        row.SeasonPackSubs = Pipeline.StatisticsLedger.Sum(db, "SeasonPackSubs");
        row.RejectedDownload = Pipeline.StatisticsLedger.Sum(db, "RejectedDownload");
        row.RejectedUpload = Pipeline.StatisticsLedger.Sum(db, "RejectedUpload");
        row.FittedToAudio = Pipeline.StatisticsLedger.Sum(db, "FittedToAudio");
        row.FittedToSubtitle = Pipeline.StatisticsLedger.Sum(db, "FittedToSubtitle");
        row.LanguageCodesAllocated = Pipeline.StatisticsLedger.Sum(db, "LanguageCodesAllocated");
        row.BrokenReported = Pipeline.StatisticsLedger.Sum(db, "BrokenReported");

        return row;
    }

    /// <summary>
    /// Adds finished work to the cumulative counters. Called once per run with the run's own summary
    /// numbers, so the counters describe what actually happened rather than what was attempted.
    /// </summary>
    /// <param name="uploaded">Subtitles uploaded in this run.</param>
    /// <param name="downloaded">Subtitles downloaded in this run.</param>
    /// <param name="rejectedDownload">LG-04: download candidates fetched and thrown away.</param>
    /// <param name="rejectedUpload">LG-04: upload candidates discarded from the upload.</param>
    /// <param name="fittedToAudio">LG-03: downloaded subtitles fitted to their audio track.</param>
    /// <param name="languageCodesAllocated">LG-05: media files whose language codes were written into their container.</param>
    /// <param name="brokenReported">DL-16: broken subtitles this run reported to SubDL, accepted by the portal.</param>
    public void AddStatusCounters(
        long uploaded,
        long downloaded,
        long rejectedDownload = 0,
        long rejectedUpload = 0,
        long fittedToAudio = 0,
        long languageCodesAllocated = 0,
        long brokenReported = 0,
        long seasonPacksUploaded = 0,
        long seasonPacksDownloaded = 0,
        long fittedToSubtitle = 0,
        long downloadedSubs = 0,
        long seasonPackSubs = 0,
        IReadOnlyDictionary<string, int>? rejectedReasons = null,
        long seasonPackSubsUploaded = 0,
        long uploadedSubs = 0,
        string? operationId = null)
    {
        if (uploaded == 0 && downloaded == 0
            && rejectedDownload == 0 && rejectedUpload == 0 && fittedToAudio == 0
            && languageCodesAllocated == 0 && brokenReported == 0
            && seasonPacksUploaded == 0 && seasonPacksDownloaded == 0 && fittedToSubtitle == 0
            && downloadedSubs == 0 && seasonPackSubs == 0 && seasonPackSubsUploaded == 0
            && uploadedSubs == 0)
        {
            return; // nothing happened — do not touch the row (keeps Updated meaningful)
        }

        // CF-16 (finding 13.12.2026, 12:12:31): the path via Upsert + SaveChanges reported success
        // ("-> now 24 up"), but the row in the file stayed at 0 — cross-checked with CF-16,
        // without an error row before and without an exception after. That is why the row is now written
        // forward DIRECTLY via SQL: the increment is the statement that was executed, and the cross-read
        // afterwards is the probe on it.
        var db = SharedDbContext;
        var now = DateTime.UtcNow;
        var beforeNow = db.StatusStats.ReadFresh("status");
        if (beforeNow == null)
        {
            db.ExecuteSql(
                "INSERT OR IGNORE INTO status_stats (Id, SinceUtc, Updated, RejectedReasons) VALUES ('status', {0}, {1}, '');",
                now,
                now);
        }

        string? gruende = null;
        if (rejectedReasons is { Count: > 0 })
        {
            // SR-26: the reasons count along — as JSON beside the sum.
            gruende = System.Text.Json.JsonSerializer.Serialize(MergeRejectedReasons(beforeNow?.RejectedReasons, rejectedReasons));
        }

        // CF-16: every delta is booked as an event FIRST. If the same operation reports its numbers
        // a second time (retry, restart in the middle of writing), the primary key
        // creates no second row — and the sum row is then not touched at all.
        string operation = string.IsNullOrWhiteSpace(operationId) ? System.Guid.NewGuid().ToString("N") : operationId;
        var deltas = new (string column, long Wert)[]
        {
            ("Uploaded", uploaded), ("Downloaded", downloaded),
            ("RejectedDownload", rejectedDownload), ("RejectedUpload", rejectedUpload),
            ("FittedToAudio", fittedToAudio), ("FittedToSubtitle", fittedToSubtitle),
            ("LanguageCodesAllocated", languageCodesAllocated),
            ("BrokenReported", brokenReported), ("SeasonPacksUploaded", seasonPacksUploaded),
            ("SeasonPacksDownloaded", seasonPacksDownloaded), ("DownloadedSubs", downloadedSubs),
            ("SeasonPackSubs", seasonPackSubs), ("SeasonPackSubsUploaded", seasonPackSubsUploaded),
            ("UploadedSubs", uploadedSubs)
        };

        // CF-16 (simple version): there is no sum row left that would have to be written
        // forward. Every delta is a row in the journal; the answer is the sum over it. That makes
        // the whole apparatus of cross-reading, repeating and healing unnecessary — there is nothing that
        // could drift between two steps.
        bool newlyBooked = Pipeline.StatisticsLedger.RecordAll(db, operation, deltas);

        if (!newlyBooked && !string.IsNullOrWhiteSpace(operationId))
        {
            var replayLog = _loggerFactory?.CreateLogger("SubDL-Stats")
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            replayLog.LogInformation(
                "[Sub Scribe] statistics replay of operation \"{Vorgang}\" — already booked, nothing is counted twice",
                operation);
        }

        db.FlushPending();
        var row = db.StatusStats.ReadFresh("status")
            ?? new Data.StatusStatsEntity { Id = "status", SinceUtc = now, Updated = now };

        var statsLog = _loggerFactory?.CreateLogger("SubDL-Stats")
            ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        statsLog.LogInformation(
            "[Sub Scribe] statistics +{Up} up / +{Down} down — singles: {Subs} subtitle(s) in {Files} file(s); packs: {PackSubs} subtitle(s) in {Packs} pack(s) -> now {TotalUp} up / {TotalDown} down since {Since}",
            uploaded,
            downloaded,
            downloadedSubs,
            downloaded,
            seasonPackSubs,
            seasonPacksDownloaded,
            Pipeline.StatisticsLedger.Sum(db, "Uploaded"),
            Pipeline.StatisticsLedger.Sum(db, "Downloaded"),
            row.SinceUtc);
    }

    /// <summary>
    /// SR-26: merges a run's reject reasons into the stored breakdown — per key added, never
    /// replaced, so the sum in <see cref="Data.StatusStatsEntity.RejectedDownload"/> and the parts
    /// keep the same total.
    /// </summary>
    /// <param name="storedValue">The stored JSON, or an empty/invalid string.</param>
    /// <param name="added">The reasons this run contributed.</param>
    /// <returns>The merged breakdown.</returns>
    private static Dictionary<string, int> MergeRejectedReasons(
        string? storedValue, IReadOnlyDictionary<string, int> added)
    {
        var stand = new Dictionary<string, int>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(storedValue))
        {
            try
            {
                var previous = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(storedValue);
                if (previous is not null)
                {
                    foreach (var paar in previous)
                    {
                        stand[paar.Key] = paar.Value;
                    }
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // A broken row is no reason to lose the run — it is overwritten.
            }
        }

        foreach (var paar in added)
        {
            stand[paar.Key] = (stand.TryGetValue(paar.Key, out int soFar) ? soFar : 0) + paar.Value;
        }

        return stand;
    }

    /// <summary>
    /// Zeroes the cumulative counters and restarts the period ("Reset statistics").
    /// </summary>
    /// <returns>The fresh, zeroed counters.</returns>
    public Data.StatusStatsEntity ResetStatusStats()
    {
        var db = SharedDbContext;
        // CF-16: the journal IS the counter — a reset must empty it, otherwise the display would keep
        // summing the old events.
        Pipeline.StatisticsLedger.Clear(db);
        var row = db.StatusStats.ReadFresh("status") ?? new Data.StatusStatsEntity { Id = "status" };
        row.Uploaded = 0;
        row.Downloaded = 0;
        row.RejectedDownload = 0;
        row.RejectedUpload = 0;
        row.RejectedReasons = "{}"; // SR-26
        row.FittedToAudio = 0; // LG-03
        row.FittedToSubtitle = 0; // UP-51
        row.LanguageCodesAllocated = 0; // LG-05
        row.BrokenReported = 0; // DL-16
        row.SeasonPacksUploaded = 0; // CF-17
        row.SeasonPacksDownloaded = 0; // CF-17
        row.DownloadedSubs = 0; // SR-34
        row.SeasonPackSubs = 0; // SR-34
        row.SeasonPackSubsUploaded = 0; // LG-05
        row.UploadedSubs = 0; //
        row.SinceUtc = DateTime.UtcNow;
        row.Updated = DateTime.UtcNow;
        db.StatusStats.Upsert(row);
        db.FlushPending(); // LG-03: the reset must stand in the file before the page shows it
        return row;
    }

    /// <summary>
    /// UP-01 (user decision 08.09.2026): dice the per-installation random schedule
    /// anchors ONCE — only when the stored value is empty. Persisted in the plugin
    /// config; survives restarts. New install = new dice; config edits never re-roll.
    /// </summary>
    private void DiceSchedulerConfig()
    {
        var c = Configuration;
        bool changed = false;

        if (string.IsNullOrWhiteSpace(c.RandomDailyTime))
        {
            c.RandomDailyTime = $"{Random.Shared.Next(0, 24):D2}:{Random.Shared.Next(0, 60):D2}";
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(c.RandomWeeklyTime))
        {
            c.RandomWeeklyTime = $"{Random.Shared.Next(1, 8)} {Random.Shared.Next(0, 24):D2}:{Random.Shared.Next(0, 60):D2}";
            changed = true;
        }

        if (c.RandomMonthlyDay <= 0 || string.IsNullOrWhiteSpace(c.RandomMonthlyTime))
        {
            c.RandomMonthlyDay = Random.Shared.Next(1, 29);
            c.RandomMonthlyTime = $"{Random.Shared.Next(0, 24):D2}:{Random.Shared.Next(0, 60):D2}";
            changed = true;
        }

        // Prune + oshash get their own anchors (breaking point fix —
        // shared weekly anchor fired refetch + prune + rehash together).
        if (string.IsNullOrWhiteSpace(c.RandomPruneTime))
        {
            c.RandomPruneTime = $"{Random.Shared.Next(1, 8)} {Random.Shared.Next(0, 24):D2}:{Random.Shared.Next(0, 60):D2}";
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(c.RandomOshashTime))
        {
            c.RandomOshashTime = $"{Random.Shared.Next(1, 8)} {Random.Shared.Next(0, 24):D2}:{Random.Shared.Next(0, 60):D2}";
            changed = true;
        }

        // UP-30 (operator order 10.10.2026): "Never / manual for all 3 jobs resolve to manual".
        // The three cadence menus had two spellings for ONE setting — the label read Manual while the
        // stored value was Never — because the value had been frozen to avoid resetting a choice
        // already made. Now the page offers Manual as the VALUE, so a file still carrying Never is
        // read as Manual here, on every load.
        //
        // Deliberately NOT written back, and deliberately NOT `changed = true`: these are USER fields
        // and this plugin persists only its own (CF-05), so the file keeps Never until its owner
        // saves the page — and the two spellings mean the same thing, which is what makes leaving the
        // file alone safe. The legacy members stay in the enums so an old name still deserialises
        // instead of throwing and falling back to a cadence nobody chose.
        if (c.PruneMode == PruneMode.Never)
        {
            c.PruneMode = PruneMode.Manual;
        }

        if (c.OshashRefresh == OshashRefreshMode.Never)
        {
            c.OshashRefresh = OshashRefreshMode.Manual;
        }

        if (changed)
        {
            SavePluginState();
        }
    }

    /// <summary>
    /// Fields this plugin maintains itself (scheduler anchors, statistics). Everything else in
    /// the configuration belongs to the user.
    /// </summary>
    // CF-05: the plugin persists ONLY these fields, patched into the file on disk; the rest of the
    // document is preserved byte for byte.
    private static readonly string[] PluginOwnedFields =
    [
        "RandomDailyTime", "RandomWeeklyTime", "RandomMonthlyTime", "RandomMonthlyDay",
        "RandomPruneTime", "RandomOshashTime", "PostprocessWatermarkUtc",
        "StatusUploaded", "StatusDownloaded", "StatusStatsSinceUtc"
    ];

    /// <summary>
    /// Persists the fields this plugin owns WITHOUT touching user settings.
    /// <para>
    /// Why not <c>SaveConfiguration</c>: Jellyfin has no partial write — <c>SaveConfiguration</c>
    /// serialises the WHOLE in-memory configuration object over the file. Measured 25.09.2026 on
    /// the test instance: after an unclean restart the in-memory state was empty, the constructor
    /// saw the emptiness as "fresh install", re-diced the anchors and called SaveConfiguration —
    /// which wrote that emptiness to disk and destroyed Username, Password, ApiKey and
    /// SelectedLibraries. Silent, unrecoverable from the log (no warning, no error).
    /// <para>
    /// Here the file on disk is the source of truth for user settings: it is re-read, the
    /// plugin-owned fields are replaced in that document only, and the result is written back.
    /// An empty in-memory state can therefore no longer erase credentials, by construction.
    /// </para>
    /// <para>
    /// The write itself is a temp file plus rename, so an interrupted save can never replace a
    /// valid file with a truncated one.
    /// </para>
    /// </summary>
    public void SavePluginState()
    {
        try
        {
            string path = ConfigurationFilePath;
            var mine = new Dictionary<string, string?>(StringComparer.Ordinal);

            var cfg = Configuration;
            mine["RandomDailyTime"] = cfg.RandomDailyTime;
            mine["RandomWeeklyTime"] = cfg.RandomWeeklyTime;
            mine["RandomMonthlyTime"] = cfg.RandomMonthlyTime;
            mine["RandomMonthlyDay"] = cfg.RandomMonthlyDay.ToString(CultureInfo.InvariantCulture);
            mine["RandomPruneTime"] = cfg.RandomPruneTime;
            mine["RandomOshashTime"] = cfg.RandomOshashTime;
            mine["StatusUploaded"] = cfg.StatusUploaded.ToString(CultureInfo.InvariantCulture);
            mine["StatusDownloaded"] = cfg.StatusDownloaded.ToString(CultureInfo.InvariantCulture);
            mine["StatusStatsSinceUtc"] = cfg.StatusStatsSinceUtc?.ToUniversalTime()
                .ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);
            // UP-26: the postprocessing watermark is plugin state like the anchors — written through the
            // same partial writer so an empty in-memory configuration can never erase user settings.
            mine["PostprocessWatermarkUtc"] = cfg.PostprocessWatermarkUtc is { } waterLevelValue
                ? Sources.UtcGuard.ToUtc(waterLevelValue)
                    .ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture)
                : null;

            PatchPluginStateFile(path, mine, ConfigurationElementOrder);
        }
        catch (Exception ex)
        {
            _loggerFactory?.CreateLogger<Plugin>().LogError(ex,
                "[Sub Scribe] failed to persist plugin state (user settings left untouched).");
        }
    }

    /// <summary>
    /// The order Jellyfin's XML serializer expects the configuration elements in — the declaration order
    /// of the properties. Only used to place a field that is new to an existing file (UP-18).
    /// </summary>
    private static readonly string[] ConfigurationElementOrder = typeof(Configuration.PluginConfiguration)
        .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
        .Select(p => p.Name)
        .ToArray();

    /// <summary>
    /// The element a missing field has to be inserted BEFORE: the first element of the document that the
    /// configuration declares after this field. Null when the field is the last one declared, or when the
    /// order is unknown — then appending is correct.
    /// </summary>
    private static XElement? FindInsertionAnchor(XElement root, string field, IReadOnlyList<string>? order)
    {
        if (order == null)
        {
            return null;
        }

        int mine = -1;
        for (int i = 0; i < order.Count; i++)
        {
            if (string.Equals(order[i], field, StringComparison.Ordinal))
            {
                mine = i;
                break;
            }
        }

        if (mine < 0)
        {
            return null;
        }

        foreach (var candidate in root.Elements())
        {
            for (int i = mine + 1; i < order.Count; i++)
            {
                if (string.Equals(order[i], candidate.Name.LocalName, StringComparison.Ordinal))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Replaces the given fields inside the configuration file, leaving every other element
    /// exactly as it is on disk. Writes to a temp file and renames, so an interrupted write
    /// cannot replace a valid file with a partial one.
    /// </summary>
    /// <param name="path">Path of the plugin configuration file.</param>
    /// <param name="fields">Field name to value. Null values are skipped, not written as empty.</param>
    /// <param name="order">
    /// UP-18 (measured 04.11.2026): the declaration order of the configuration properties. Jellyfin's
    /// XML serializer matches elements in the order the class declares them, so an element that does not
    /// exist yet has to be INSERTED at its declared position. Appending it to the end of the document —
    /// which is what this writer did — puts it after later members and the value is silently ignored on
    /// the next load: exactly one restart, then the field reads as unset again.
    /// </param>
    /// <returns>True when the file was written.</returns>
    public static bool PatchPluginStateFile(
        string path,
        IReadOnlyDictionary<string, string?> fields,
        IReadOnlyList<string>? order = null)
    {
        // Missing file: write only the plugin's own fields. Seeding a full document from the
        // in-memory object would be the very overwrite this class exists to prevent.
        var doc = File.Exists(path)
            ? XDocument.Load(path, LoadOptions.PreserveWhitespace)
            : new XDocument(new XElement("PluginConfiguration"));

        var root = doc.Root;
        if (root == null)
        {
            return false;
        }

        foreach (var kv in fields)
        {
            if (kv.Value == null)
            {
                continue;
            }

            var el = root.Element(kv.Key);
            if (el != null)
            {
                // UP-18 (measured 04.11.2026): a nullable value type is serialised as an element with
                // xsi:nil="true", not left out. Setting the text alone leaves that attribute in place and
                // the next load reads null again — the field looked saved and was gone after a restart.
                el.Attribute(XName.Get("nil", "http://www.w3.org/2001/XMLSchema-instance"))?.Remove();
                el.Value = kv.Value;
                continue;
            }

            var fresh = new XElement(root.Name.Namespace + kv.Key, kv.Value);
            var anchor = FindInsertionAnchor(root, kv.Key, order);
            if (anchor != null)
            {
                anchor.AddBeforeSelf(fresh);
            }
            else
            {
                root.Add(fresh);
            }
        }

        string tmp = path + ".tmp";
        doc.Save(tmp);
        File.Move(tmp, path, overwrite: true);
        return true;
    }

    /// <summary>
    /// Recreate the shared data context after a reset/restore.
    /// </summary>
    public void RecreateDbContext()
    {
        _sharedDbContext?.Dispose();
        _sharedDbContext = null;
        _sharedOshashCache = null;
        _sharedRegistry = null;
        _sharedWorkerRuns = null;
        var logger = _loggerFactory?.CreateLogger<ScribeDbContext>();
        _sharedDbContext = new ScribeDbContext(DataFolderPath, logger);

        AttachStores(_sharedDbContext.Context, logger, DataFolderPath, Configuration.LogMode);
    }

    /// <summary>
    /// ST-17: attaches ALL stores to a data context. There are two places where a context
    /// arises — this path and the normal start via the getter — and both must see the same list.
    /// Exactly that was the bug: TM-19 and TM-18 were attached only here, they were missing in the
    /// normal start, and the title lock wrote into the void.
    /// </summary>
    /// <param name="db">The data context.</param>
    /// <param name="logger">The log (LG-08).</param>
    private static void AttachStores(Data.ScribeSqliteContext? db, Microsoft.Extensions.Logging.ILogger? logger, string? dataFolder, Configuration.LogLevelMode logMode)
    {
        // TM-20: the one store for all answers from TMDb — its own file, two covers, deadlines per kind.
        Api.ApiSearchCache.Attach(dataFolder, logger, logMode);
        // LG-09: the sound store gets the same log — read, write and delete accesses,
        // but only at debug (a run reads the envelope per file).
        Qa.AudioFitCache.Attach(logger);

        // QA-09: the questions of the resolver are facts and lie in the same store.
        Jellyfin.Plugin.SubScribe.Registry.TmdbAnswerStore.Attach(db);

        // UP-23: the aired episode numbers of a season live in the store too.
        Jellyfin.Plugin.SubScribe.Registry.AiredSeasonStore.Attach(db);

        // UP-23: so do the pack verdicts, with the signature of the members they were made for.
        Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.Attach(db);
        Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.Logger = logger;
        Jellyfin.Plugin.SubScribe.Registry.SeasonPurge.Attach(db);

        // TM-19: and the refusals the sources have already given for a track.
        Jellyfin.Plugin.SubScribe.Registry.SourceRefusalStore.Attach(db);

        // ST-19 (21.11.2026): `SourceMarkStore` is gone. The legacy table `source_marks` had
        // no reader and no writer left; its evidence stands in the marker matrix (ST-19), and
        // the migration brought it there on opening and removed the table.

        // TM-18: and the ladder that closes a title after two failed creations (four until 29.11.2026).
        Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.Attach(db);

        // LG-08: without a log a silent failure stays invisible.
        Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.AttachLogger(logger);
    }

    /// <summary>
    /// ST-47: the registries release their data context. The context holds the row store
    /// of its generation; if it stays reachable via the registries, no generation can leave
    /// memory — measured, nine lay side by side.
    /// </summary>
    internal static void DetachStores()
    {
        Jellyfin.Plugin.SubScribe.Registry.TmdbAnswerStore.Attach(null);
        Jellyfin.Plugin.SubScribe.Registry.AiredSeasonStore.Attach(null);
        Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.Attach(null);
        Jellyfin.Plugin.SubScribe.Registry.SeasonPurge.Attach(null);
        Jellyfin.Plugin.SubScribe.Registry.SourceRefusalStore.Attach(null);
        Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.Attach(null);
    }

    /// <inheritdoc />
    /// <summary>
    /// CF-15: every written setting says so itself. The operator asked on 25.11.2026
    /// "Maybe that should go into debug. Which confi is changed when" — the point in time stands in the
    /// timestamp of the row, the rest in its text.
    /// </summary>
    /// <param name="configuration">The new state that Jellyfin wants to write.</param>
    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        Configuration.PluginConfiguration? beforeNow = Configuration;
        base.UpdateConfiguration(configuration);
        Jellyfin.Plugin.SubScribe.Configuration.SettingsChangeLog.PluginSettings(
            _loggerFactory?.CreateLogger("Sub Scribe-Settings"), beforeNow, Configuration);
    }

    public override string Name => "Sub Scribe";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("7d1c5a2e-3f4b-4d6e-9a8b-5c2f8e1d4a9b"); // matches build.yaml — stable plugin identity

    /// <summary>Gets the plugin description (shown in Dashboard → Plugins).</summary>
    /// <remarks>
    /// This string is compiled into the DLL and is what the plugin card renders — NOT
    /// build.yaml, which only feeds the catalog manifest. Keep it to two sentences: the
    /// card is a one-glance summary, not a feature list or an explanation of the id
    /// resolution design (that lives in TM-01/TM-05 and the README).
    /// </remarks>
    /// CF-03/TM-01: this string and build.yaml must hold the same text, under 320 characters, and
    /// must name both required keys. The card reads the DLL, not build.yaml.
    /// Operator order 10.10.2026: the card carries the AI disclosure as its last sentence. The card
    /// and the catalogue therefore say the same thing; the catalogue reads it from build.yaml, and a
    /// Jellyfin with the plugin installed copies this text into its own meta.json at install time —
    /// so a card without the sentence would hide it exactly where the plugin is in use.
    public override string Description =>
        "Sub Scribe brings subtitles to Jellyfin from SubDL.com, tvsubtitles.net, yts-subs.com, moviesubtitles.org, opensubtitles.com, subsource.net, subf2m.co, addic7ed.com and wyzie.io, and Auto-Sync fits each subtitle to the file's audio. A TMDb API Key is required. Created by AI under the directions of the maintainer.";

    /// <summary>
    /// Gets the current plugin instance.
    /// </summary>
    public static Plugin? Instance { get; private set; }

    private static ScribeDbContext? _sharedDbContext;
    private static ILoggerFactory? _loggerFactory;

    /// <summary>Guards the lazy creation of the shared context.</summary>
    /// <para>
    /// Without this, two scheduled tasks starting in the same tick both see
    /// <c>_sharedDbContext == null</c> and each construct a ScribeDbContext over the same data
    /// file. The engine then in use had a non-thread-safe object mapper, so the concurrent
    /// schema setup raced and one task died with
    /// <c>System.NotSupportedException: Member Id not found on BsonMapper for type
    /// TrackEntity</c> (measured 26.09.2026 at 08:21:09.081/.082, prune and OSHash firing
    /// in the same scheduler tick — the first occurrence in any log). The task itself is fine:
    /// started alone it completes normally.
    /// </para>
    /// <para>
    /// The lock is kept although the engine changed: two contexts over one SQLite file is still a
    /// race this design does not want — the second one sees a half-initialised schema, and the
    /// shared instance is what every registry was handed at construction.
    /// </para>
    // CF-06: the shared database context is created under a lock; two contexts over one data file
    // race the object mapper and one task is lost.
    private static readonly object SharedDbContextLock = new();

    /// <summary>
    /// Shared data context. Lazy-created on first use; all registries
    /// and scheduled tasks share this one instance.
    /// </summary>
    public ScribeDbContext SharedDbContext
    {
        get
        {
            if (_sharedDbContext == null)
            {
                lock (SharedDbContextLock)
                {
                    if (_sharedDbContext == null)
                    {
                        var logger = _loggerFactory?.CreateLogger<ScribeDbContext>();
                        _sharedDbContext = new ScribeDbContext(DataFolderPath, logger);

                        // Area 0: record which plugin and Jellyfin version last wrote this data file.
                        // Done once per context creation, not per run — an audit record that rewrites
                        // itself every cycle is a write amplifier and tells nobody anything.
                        _sharedDbContext.RecordVersions(Version?.ToString(), JellyfinVersionProbe());

                        // QA-09/QA-09 (measured 16.11.2026, 16:01): the store was attached only in
                        // RecreateDbContext, that is after a reset — the NORMAL start goes
                        // via this getter, and the call was missing there. Effect: 42 of 42 TMDb questions
                        // of the 15:48 cycle had already been asked once, the store was empty the whole
                        // time. The check in the test run covered only the store itself, not
                        // its wiring — therefore the call now stands in BOTH places, in
                        // those where a context arises.
                        // ST-17 (18.11.2026): all stores hang here, not just three. TM-19
                        // (refusals) and TM-18 (title lock) were attached only in RecreateDbContext
                        // — that is after a reset. On the normal start the title lock therefore had
                        // NO database: Close and IsClosed ran into the void, and the same
                        // eight titles ran through the ladder again in 482–487 in every run.
                        AttachStores(_sharedDbContext.Context, logger, DataFolderPath, Configuration.LogMode);
                    }
                }
            }

            return _sharedDbContext;
        }
    }

    /// <summary>
    /// Jellyfin's own version, read from the loaded server assembly. Null when unavailable (unit
    /// test host, stripped build) — the caller stores null rather than inventing a value.
    /// <para>
    /// (25.09.2026, measured): the server assembly is named <c>jellyfin</c> (lower case, from
    /// jellyfin.dll) — <c>Jellyfin.Server</c> is only a NAMESPACE inside it, and there is no
    /// assembly by that name. The earlier probe therefore never matched and the recorded field
    /// was always null while the server was running normally. Verified against the live
    /// instance: <c>jellyfin.dll</c> reports Name=jellyfin, Version=12.1.0.0.
    /// </para>
    /// </summary>
    private static string? JellyfinVersionProbe()
    {
        // Names in order of preference; the entry assembly wins when Jellyfin is hosted differently.
        string[] candidates = ["jellyfin", "Jellyfin.Server", "Jellyfin.Server.Implementations"];

        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        foreach (var name in candidates)
        {
            var asm = assemblies.FirstOrDefault(a =>
                string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase));
            var version = asm?.GetName().Version?.ToString();
            if (!string.IsNullOrEmpty(version))
            {
                return version;
            }
        }

        // Last resort: the entry assembly, if it looks like the server.
        try
        {
            var entry = System.Reflection.Assembly.GetEntryAssembly();
            var entryName = entry?.GetName().Name;
            if (entryName != null && entryName.Contains("jellyfin", StringComparison.OrdinalIgnoreCase))
            {
                return entry?.GetName().Version?.ToString();
            }
        }
        catch
        {
            // fall through to null
        }

        return null;
    }

    private static Registry.OshashCache? _sharedOshashCache;

    /// <summary>
    /// ST-05 (user decision 14.09.2026): ONE shared OshashCache instance for
    /// the upload pipeline AND the scheduler-driven refresh task — backed by
    /// SharedDbContext so no JSON flush collisions can happen.
    /// </summary>
    public Registry.OshashCache SharedOshashCache => _sharedOshashCache ??= new Registry.OshashCache(SharedDbContext, _loggerFactory?.CreateLogger<Registry.OshashCache>());

    private static Registry.ContentHashRegistry? _sharedRegistry;

    /// <summary>
    /// UP-27: shared content-hash registry used by the upload pipeline and the
    /// duplicate cleanup (postprocessing job, own schedule — UP-40).
    /// </summary>
    public Registry.ContentHashRegistry Registry => _sharedRegistry ??= new Registry.ContentHashRegistry(SharedDbContext, SharedOshashCache, _loggerFactory?.CreateLogger<Registry.ContentHashRegistry>());

    private static Registry.WorkerRunRegistry? _sharedWorkerRuns;

    /// <summary>
    /// The last run of each worker, stored in the data file (one row per worker).
    /// <para>
    /// Shared like the other registries, so the scheduled tasks and the configuration endpoint read
    /// the same rows. Recreated by <see cref="RecreateDbContext"/> after a reset/restore, because the
    /// area it reads is inside the data file that was just replaced.
    /// </para>
    /// </summary>
    public Registry.WorkerRunRegistry WorkerRuns => _sharedWorkerRuns ??= new Registry.WorkerRunRegistry(SharedDbContext, _loggerFactory?.CreateLogger<Registry.WorkerRunRegistry>());

    /// <summary>UP-27: logger factory for cleanup tasks that run outside DI.</summary>
    public ILoggerFactory? LoggerFactory => _loggerFactory;

    /// <inheritdoc />
    public System.Collections.Generic.IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                // SR-28 (operator request 03.12.2026: "In the menu. In the menu on the left side"):
                // the page now hangs as its own item in the administration menu, instead of having to
                // be searched for via Plugins -> All -> Sub Scribe. The four fields are the whole
                // Mechanismus (Jellyfin.Model 12.1.0: PluginPageInfo.EnableInMainMenu/MenuSection/
                // MenuIcon/DisplayName); without them the server registers only a configuration page.
                DisplayName = "Sub Scribe",
                EnableInMainMenu = true,
                MenuSection = "Plugins",
                MenuIcon = "subtitles",
                EmbeddedResourcePath = "Jellyfin.Plugin.SubScribe.Configuration.configPage.html"
            }
        ];
    }
}