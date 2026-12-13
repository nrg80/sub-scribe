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

        // F-M621 (Operator-Anweisung 19.11.2026): derselbe Leichen-Gedanke fuer die Worker-Zeilen. Das
        // Ende einer Zeile schreiben nur Finish und MarkCancelled, und beide brauchen den laufenden
        // Prozess: starb Jellyfin mitten im Lauf (19.11.2026, 04:36:40, Download bei Item 1015/1417),
        // blieb "Ended" leer und "Outcome" auf "run" — die Anzeige meldete "laeuft", und der Stop-Knopf
        // antwortete "no cycle active", weil es keinen Zyklus mehr gab, den er haette abbrechen koennen.
        // Ausdruecklich KEIN Nutzer-Stop (F-M293): der Ausgang heisst "failed", das Detail nennt den
        // Grund, sonst wuerde dem Betreiber ein Knopfdruck untergeschoben, den niemand getan hat.
        try
        {
            int beendet = WorkerRuns.CloseOpenRunsOnStartup(
                "process ended mid-run (closed at the next start)");
            if (beendet > 0)
            {
                Pipeline.LogUtil.Normal(
                    _loggerFactory?.CreateLogger("SubDL-Start")
                        ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                    "[Sub Scribe] closed {Count} worker row(s) a previous process left open — nothing was running any more (F-M621).",
                    beendet);
            }
        }
        catch (Exception ex)
        {
            _loggerFactory?.CreateLogger("SubDL-Start")?.LogWarning(
                "[Sub Scribe] closing the worker rows left open by a previous process failed: {Msg}",
                ex.Message);
        }

        // F-M533: die tvst-Befunde melden ueber denselben Weg wie alles andere — eine Meldestelle.
        var tvstLog = _loggerFactory?.CreateLogger("SubDL-Tvst");
        Api.TvstMetadataChecks.OnMessage = msg => tvstLog?.LogInformation("{Msg}", msg);

        // F-M683: der Uebergang der Quellen-Einstellungen in ihre eigenen Dateien — EINMAL beim ersten
        // Start, danach nie wieder (die Marke in `sources/` sagt es). Er steht hier und nicht nur am
        // Registry-Bau, damit ein Server, der nie einen Lauf startet, trotzdem seine Dateien hat.
        // Fehler dabei duerfen den Start nicht verhindern: sie werden gemeldet, die Quellen gelten dann
        // eben als nicht eingerichtet.
        try
        {
            var uebernommen = Sources.SourceSettingsSeed.Ensure(DataFolderPath, Configuration);
            if (uebernommen.Count > 0)
            {
                _loggerFactory?.CreateLogger("SubDL-Start")?.LogInformation(
                    "[Sub Scribe] the settings of {Count} source(s) were moved into their own file: {Keys} (F-M683).",
                    uebernommen.Count,
                    string.Join(", ", uebernommen));
            }

            // F-M694: das Kontopasswort nachtragen — eigene Marke.
            var zugang = Sources.SourceSettingsSeed.EnsureCredentials(DataFolderPath, Configuration);
            if (zugang.Count > 0)
            {
                _loggerFactory?.CreateLogger("SubDL-Start")?.LogInformation(
                    "[Sub Scribe] the account password of {Count} source(s) now lives in their own file: "
                    + "{Keys} (F-M694).",
                    zugang.Count,
                    string.Join(", ", zugang));
            }

            // F-M693: derselbe Nachtrag für Packs und Meldung — eigene Marke.
            var faehigkeiten = Sources.SourceSettingsSeed.EnsureCapabilitySwitches(DataFolderPath, Configuration);
            if (faehigkeiten.Count > 0)
            {
                _loggerFactory?.CreateLogger("SubDL-Start")?.LogInformation(
                    "[Sub Scribe] the packs and report switch of {Count} source(s) now lives in their own "
                    + "file: {Keys} (F-M693).",
                    faehigkeiten.Count,
                    string.Join(", ", faehigkeiten));
            }

            // F-M691: die Richtungsschalter nachtragen. Eigene Marke, eigener Aufruf — die Übernahme von
            // F-M683 ist auf einer laufenden Instanz längst gelaufen, dieser Nachtrag aber noch nicht.
            var richtungen = Sources.SourceSettingsSeed.EnsureDirectionSwitches(DataFolderPath, Configuration);

            // F-M711: die frueheren "SubDL only"-Einstellungen in die Datei der Quelle nachtragen.
            _ = Sources.SourceSettingsSeed.EnsureSubdlSwitches(DataFolderPath, Configuration);
            if (richtungen.Count > 0)
            {
                _loggerFactory?.CreateLogger("SubDL-Start")?.LogInformation(
                    "[Sub Scribe] the upload/download switch of {Count} source(s) now lives in their own file: "
                    + "{Keys} (F-M691).",
                    richtungen.Count,
                    string.Join(", ", richtungen));
            }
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
        // F-M986 (Betreiber-Befund 12.12.2026: „Viele Nullen für gestern 14 Uhr"): frisch aus der
        // Datei lesen. Der Zeilenspeicher der Area haelt seine Instanzen lebenslang, und die Statistik
        // wird von jedem Lauf nur einmal geschrieben — die Seite las deshalb den Stand, den ein
        // frueherer Kontext geladen hatte.
        var db = SharedDbContext;
        var row = db.StatusStats.ReadFresh("status");
        if (row == null)
        {
            row = new Data.StatusStatsEntity { Id = "status", SinceUtc = DateTime.UtcNow, Updated = DateTime.UtcNow };
            db.StatusStats.Upsert(row);
            db.FlushPending();
        }

        return row;
    }

    /// <summary>
    /// Adds finished work to the cumulative counters. Called once per run with the run's own summary
    /// numbers, so the counters describe what actually happened rather than what was attempted.
    /// </summary>
    /// <param name="uploaded">Subtitles uploaded in this run.</param>
    /// <param name="downloaded">Subtitles downloaded in this run.</param>
    /// <param name="rejectedDownload">F-M286: download candidates fetched and thrown away.</param>
    /// <param name="rejectedUpload">F-M286: upload candidates discarded from the upload.</param>
    /// <param name="fittedToAudio">F-M308: downloaded subtitles fitted to their audio track.</param>
    /// <param name="languageCodesAllocated">F-M311: media files whose language codes were written into their container.</param>
    /// <param name="looseSubtitlesRenamed">F-M313: loose subtitle files renamed so their name carries the language.</param>
    /// <param name="brokenReported">F-M455: broken subtitles this run reported to SubDL, accepted by the portal.</param>
    public void AddStatusCounters(
        long uploaded,
        long downloaded,
        long rejectedDownload = 0,
        long rejectedUpload = 0,
        long fittedToAudio = 0,
        long languageCodesAllocated = 0,
        long looseSubtitlesRenamed = 0,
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
            && languageCodesAllocated == 0 && looseSubtitlesRenamed == 0 && brokenReported == 0
            && seasonPacksUploaded == 0 && seasonPacksDownloaded == 0 && fittedToSubtitle == 0
            && downloadedSubs == 0 && seasonPackSubs == 0 && seasonPackSubsUploaded == 0
            && uploadedSubs == 0)
        {
            return; // nothing happened — do not touch the row (keeps Updated meaningful)
        }

        // F-M1004 (Befund 13.12.2026, 12:12:31): der Weg ueber Upsert + SaveChanges meldete Erfolg
        // ("-> now 24 up"), die Zeile in der Datei blieb aber auf 0 stehen — gegengelesen mit F-M1003,
        // ohne Fehlerzeile davor und ohne Ausnahme danach. Deshalb wird die Zeile jetzt DIREKT per SQL
        // fortgeschrieben: der Zuwachs ist die Anweisung, die ausgefuehrt wurde, und das Gegenlesen
        // danach ist die Probe darauf.
        var db = SharedDbContext;
        var jetzt = DateTime.UtcNow;
        var vorher = db.StatusStats.ReadFresh("status");
        if (vorher == null)
        {
            db.ExecuteSql(
                "INSERT OR IGNORE INTO status_stats (Id, SinceUtc, Updated, RejectedReasons) VALUES ('status', {0}, {1}, '');",
                jetzt,
                jetzt);
        }

        string? gruende = null;
        if (rejectedReasons is { Count: > 0 })
        {
            // F-M939: die Gruende zaehlen mit — als JSON neben der Summe.
            gruende = System.Text.Json.JsonSerializer.Serialize(MergeRejectedReasons(vorher?.RejectedReasons, rejectedReasons));
        }

        // F-M1006: Jedes Delta wird ZUERST als Ereignis gebucht. Meldet derselbe Vorgang seine Zahlen
        // ein zweites Mal (Wiederholung, Neustart mitten im Schreiben), legt der Primaerschluessel
        // keine zweite Zeile an — und die Summenzeile wird dann gar nicht erst angefasst.
        string vorgang = string.IsNullOrWhiteSpace(operationId) ? System.Guid.NewGuid().ToString("N") : operationId;
        var deltas = new (string Spalte, long Wert)[]
        {
            ("Uploaded", uploaded), ("Downloaded", downloaded),
            ("RejectedDownload", rejectedDownload), ("RejectedUpload", rejectedUpload),
            ("FittedToAudio", fittedToAudio), ("FittedToSubtitle", fittedToSubtitle),
            ("LanguageCodesAllocated", languageCodesAllocated), ("LooseSubtitlesRenamed", looseSubtitlesRenamed),
            ("BrokenReported", brokenReported), ("SeasonPacksUploaded", seasonPacksUploaded),
            ("SeasonPacksDownloaded", seasonPacksDownloaded), ("DownloadedSubs", downloadedSubs),
            ("SeasonPackSubs", seasonPackSubs), ("SeasonPackSubsUploaded", seasonPackSubsUploaded),
            ("UploadedSubs", uploadedSubs)
        };

        // F-M1006: Journal und Summenzeile gehen in EINER Transaktion raus. Zwischen beiden darf kein
        // Absturz liegen — sonst steht das Ereignis da und die Zahl fehlt (Einwand der Zweitmeinung).
        var schritte = new System.Collections.Generic.List<(string Sql, object?[] Args)>();
        foreach (var (spalte, wert) in deltas)
        {
            if (wert != 0)
            {
                schritte.Add((
                    "INSERT OR IGNORE INTO count_event (Id, Kind, Units, CreatedAt) VALUES ({0}, {1}, {2}, {3});",
                    new object?[] { vorgang + "|" + spalte, spalte, wert, jetzt }));
            }
        }

        if (schritte.Count == 0 && !string.IsNullOrWhiteSpace(operationId))
        {
            // Alles schon gebucht: dieser Lauf meldet sich ein zweites Mal. Die Summenzeile bleibt.
            var replayLog = _loggerFactory?.CreateLogger("SubDL-Stats")
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            replayLog.LogInformation(
                "[Sub Scribe] statistics replay of operation \"{Vorgang}\" — already booked, the totals stay as they are",
                vorgang);
            return;
        }

        string fortschreiben =
            "UPDATE status_stats SET "
            + "Uploaded = Uploaded + {0}, Downloaded = Downloaded + {1}, "
            + "RejectedDownload = RejectedDownload + {2}, RejectedUpload = RejectedUpload + {3}, "
            + "FittedToAudio = FittedToAudio + {4}, FittedToSubtitle = FittedToSubtitle + {5}, "
            + "LanguageCodesAllocated = LanguageCodesAllocated + {6}, LooseSubtitlesRenamed = LooseSubtitlesRenamed + {7}, "
            + "BrokenReported = BrokenReported + {8}, SeasonPacksUploaded = SeasonPacksUploaded + {9}, "
            + "SeasonPacksDownloaded = SeasonPacksDownloaded + {10}, DownloadedSubs = DownloadedSubs + {11}, "
            + "SeasonPackSubs = SeasonPackSubs + {12}, SeasonPackSubsUploaded = SeasonPackSubsUploaded + {13}, "
            + "UploadedSubs = UploadedSubs + {14}, Updated = {15}"
            + (gruende == null ? string.Empty : ", RejectedReasons = {16}")
            + " WHERE Id = 'status';";

        object?[] werte = gruende == null
            ? new object?[] { uploaded, downloaded, rejectedDownload, rejectedUpload, fittedToAudio, fittedToSubtitle, languageCodesAllocated, looseSubtitlesRenamed, brokenReported, seasonPacksUploaded, seasonPacksDownloaded, downloadedSubs, seasonPackSubs, seasonPackSubsUploaded, uploadedSubs, jetzt }
            : new object?[] { uploaded, downloaded, rejectedDownload, rejectedUpload, fittedToAudio, fittedToSubtitle, languageCodesAllocated, looseSubtitlesRenamed, brokenReported, seasonPacksUploaded, seasonPacksDownloaded, downloadedSubs, seasonPackSubs, seasonPackSubsUploaded, uploadedSubs, jetzt, gruende };

        schritte.Add((fortschreiben, werte));
        var ergebnisse = db.ExecuteSqlAtomically(schritte.ToArray());
        bool neuGebucht = false;
        for (int i = 0; i < ergebnisse.Length - 1; i++)
        {
            if (ergebnisse[i] > 0)
            {
                neuGebucht = true;
            }
        }

        if (!neuGebucht && !string.IsNullOrWhiteSpace(operationId))
        {
            var replayLog2 = _loggerFactory?.CreateLogger("SubDL-Stats")
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            replayLog2.LogInformation(
                "[Sub Scribe] statistics replay of operation \"{Vorgang}\" — already booked, the totals stay as they are",
                vorgang);
        }

        var row = db.StatusStats.ReadFresh("status")
            ?? new Data.StatusStatsEntity { Id = "status", SinceUtc = jetzt, Updated = jetzt };

        db.FlushPending();

        // F-M1003 (Befund 13.12.2026): der Satz unter dieser Zeile meldete „now 21 up", die Zeile
        // stand danach aber weiter auf 0 — gemerkt erst beim Neustart, als der Zuwachs weg war.
        // Deshalb wird die geschriebene Summe GEGENGELESEN und ein verfehlter Schreibvorgang einmal
        // sofort wiederholt; bleibt sie falsch, sagt das Protokoll es mit beiden Zahlen.
        var geschrieben = db.StatusStats.ReadFresh("status");
        if (geschrieben == null || geschrieben.Uploaded != row.Uploaded || geschrieben.Downloaded != row.Downloaded)
        {
            db.SaveNow();
            geschrieben = db.StatusStats.ReadFresh("status");
        }

        var statsLog = _loggerFactory?.CreateLogger("SubDL-Stats")
            ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        statsLog.LogInformation(
            "[Sub Scribe] statistics +{Up} up / +{Down} down ({Subs} subtitle(s) in {Files} file(s), {PackSubs} in {Packs} pack(s)) -> now {TotalUp} up / {TotalDown} down since {Since}",
            uploaded,
            downloaded,
            downloadedSubs,
            downloaded,
            seasonPackSubs,
            seasonPacksDownloaded,
            row.Uploaded,
            row.Downloaded,
            row.SinceUtc);

        bool haelt = geschrieben != null
            && geschrieben.Uploaded == row.Uploaded
            && geschrieben.Downloaded == row.Downloaded;
        if (!haelt)
        {
            statsLog.LogError(
                "[Sub Scribe] statistics write did NOT reach the file (F-M1003) — expected {Up} up / {Down} down, the stored row holds {RowUp} up / {RowDown} down",
                row.Uploaded,
                row.Downloaded,
                geschrieben?.Uploaded ?? -1,
                geschrieben?.Downloaded ?? -1);
        }
    }

    /// <summary>
    /// F-M939: merges a run's reject reasons into the stored breakdown — per key added, never
    /// replaced, so the sum in <see cref="Data.StatusStatsEntity.RejectedDownload"/> and the parts
    /// keep the same total.
    /// </summary>
    /// <param name="gespeichert">The stored JSON, or an empty/invalid string.</param>
    /// <param name="dazu">The reasons this run contributed.</param>
    /// <returns>The merged breakdown.</returns>
    private static Dictionary<string, int> MergeRejectedReasons(
        string? gespeichert, IReadOnlyDictionary<string, int> dazu)
    {
        var stand = new Dictionary<string, int>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(gespeichert))
        {
            try
            {
                var alt = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(gespeichert);
                if (alt is not null)
                {
                    foreach (var paar in alt)
                    {
                        stand[paar.Key] = paar.Value;
                    }
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // Eine kaputte Zeile ist kein Grund, den Lauf zu verlieren — sie wird überschrieben.
            }
        }

        foreach (var paar in dazu)
        {
            stand[paar.Key] = (stand.TryGetValue(paar.Key, out int bisher) ? bisher : 0) + paar.Value;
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
        var row = db.StatusStats.ReadFresh("status") ?? new Data.StatusStatsEntity { Id = "status" };
        row.Uploaded = 0;
        row.Downloaded = 0;
        row.RejectedDownload = 0;
        row.RejectedUpload = 0;
        row.RejectedReasons = "{}"; // F-M939
        row.FittedToAudio = 0; // F-M308
        row.FittedToSubtitle = 0; // F-M928
        row.LanguageCodesAllocated = 0; // F-M311
        row.LooseSubtitlesRenamed = 0; // F-M313
        row.BrokenReported = 0; // F-M455
        row.SeasonPacksUploaded = 0; // F-M759
        row.SeasonPacksDownloaded = 0; // F-M759
        row.DownloadedSubs = 0; // F-M980
        row.SeasonPackSubs = 0; // F-M980
        row.SeasonPackSubsUploaded = 0; // F-M985
        row.UploadedSubs = 0; // F-M999
        row.SinceUtc = DateTime.UtcNow;
        row.Updated = DateTime.UtcNow;
        db.StatusStats.Upsert(row);
        db.FlushPending(); // F-M986: der Reset muss in der Datei stehen, bevor die Seite ihn zeigt
        return row;
    }

    /// <summary>
    /// F-M48 (user decision 08.09.2026): dice the per-installation random schedule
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

        // F-M210a (operator order 10.10.2026): "Never / manual für alle 3 jobs zu manual auflösen".
        // The three cadence menus had two spellings for ONE setting — the label read Manual while the
        // stored value was Never — because the value had been frozen to avoid resetting a choice
        // already made. Now the page offers Manual as the VALUE, so a file still carrying Never is
        // read as Manual here, on every load.
        //
        // Deliberately NOT written back, and deliberately NOT `changed = true`: these are USER fields
        // and this plugin persists only its own (F-M201), so the file keeps Never until its owner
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
    // F-M201: the plugin persists ONLY these fields, patched into the file on disk; the rest of the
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
            // F-M437: the postprocessing watermark is plugin state like the anchors — written through the
            // same partial writer so an empty in-memory configuration can never erase user settings.
            mine["PostprocessWatermarkUtc"] = cfg.PostprocessWatermarkUtc is { } wasserstandWert
                ? Sources.UtcGuard.ToUtc(wasserstandWert)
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
    /// of the properties. Only used to place a field that is new to an existing file (F-M438).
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
    /// F-M438 (measured 04.11.2026): the declaration order of the configuration properties. Jellyfin's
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
                // F-M438 (measured 04.11.2026): a nullable value type is serialised as an element with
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
    /// F-M616: haengt ALLE Stores an einen Datenkontext. Es gibt zwei Stellen, an denen ein Kontext
    /// entsteht — dieser Weg und der normale Start ueber den Getter — und beide muessen dieselbe Liste
    /// sehen. Genau das war der Fehler: F-M605 und F-M608 waren nur hier angehaengt, im normalen Start
    /// fehlten sie, und die Titelsperre schrieb ins Nichts.
    /// </summary>
    /// <param name="db">Der Datenkontext.</param>
    /// <param name="logger">Das Protokoll (F-M615).</param>
    private static void AttachStores(Data.ScribeSqliteContext? db, Microsoft.Extensions.Logging.ILogger? logger, string? dataFolder, Configuration.LogLevelMode logMode)
    {
        // F-M772: die eine Ablage fuer alle Antworten von TMDb — eigene Datei, zwei Decken, Fristen nach Art.
        Api.ApiSearchCache.Attach(dataFolder, logger, logMode);
        // F-M990: der Klang-Speicher bekommt dasselbe Protokoll — Lese-, Schreib- und Loeschzugriffe,
        // aber nur auf Debug (ein Lauf liest die Huellkurve je Datei).
        Qa.AudioFitCache.Attach(logger);

        // F-M542: die Fragen des Resolvers sind Tatsachen und liegen in derselben Ablage.
        Jellyfin.Plugin.SubScribe.Registry.TmdbAnswerStore.Attach(db);

        // F-M601: the aired episode numbers of a season live in the store too.
        Jellyfin.Plugin.SubScribe.Registry.AiredSeasonStore.Attach(db);

        // F-M604: so do the pack verdicts, with the signature of the members they were made for.
        Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.Attach(db);
        Jellyfin.Plugin.SubScribe.Registry.SeasonPurge.Attach(db);

        // F-M605: and the refusals the sources have already given for a track.
        Jellyfin.Plugin.SubScribe.Registry.SourceRefusalStore.Attach(db);

        // F-M670 (21.11.2026): `SourceMarkStore` ist entfallen. Die Alt-Tabelle `source_marks` hatte
        // keinen Leser und keinen Schreiber mehr; ihre Belege stehen in der Marken-Matrix (F-M668), und
        // die Übernahme hat sie beim Öffnen dorthin gebracht und die Tabelle entfernt.

        // F-M608: and the ladder that closes a title after two failed creations (four until 29.11.2026).
        Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.Attach(db);

        // F-M615: ohne Protokoll bleibt ein stiller Fehlschlag unsichtbar.
        Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.AttachLogger(logger);
    }

    /// <inheritdoc />
    /// <summary>
    /// F-M750: jede geschriebene Einstellung nennt sich selbst. Der Betreiber fragte am 25.11.2026
    /// „Evtl sollte das ins debug. Welche konfi wann geändert wird" — der Zeitpunkt steht im
    /// Zeitstempel der Zeile, der Rest in ihrem Text.
    /// </summary>
    /// <param name="configuration">Der neue Stand, den Jellyfin schreiben will.</param>
    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        Configuration.PluginConfiguration? vorher = Configuration;
        base.UpdateConfiguration(configuration);
        Jellyfin.Plugin.SubScribe.Configuration.SettingsChangeLog.PluginSettings(
            _loggerFactory?.CreateLogger("Sub Scribe-Settings"), vorher, Configuration);
    }

    public override string Name => "Sub Scribe";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("7d1c5a2e-3f4b-4d6e-9a8b-5c2f8e1d4a9b"); // matches build.yaml — stable plugin identity

    /// <summary>Gets the plugin description (shown in Dashboard → Plugins).</summary>
    /// <remarks>
    /// This string is compiled into the DLL and is what the plugin card renders — NOT
    /// build.yaml, which only feeds the catalog manifest. Keep it to two sentences: the
    /// card is a one-glance summary, not a feature list or an explanation of the id
    /// resolution design (that lives in F-M203/F-M219 and the README).
    /// </remarks>
    /// F-M220/F-M221: this string and build.yaml must hold the same text, under 320 characters, and
    /// must name both required keys. The card reads the DLL, not build.yaml.
    /// Operator order 10.10.2026: the card carries the AI disclosure as its last sentence. The card
    /// and the catalogue therefore say the same thing; the catalogue reads it from build.yaml, and a
    /// Jellyfin with the plugin installed copies this text into its own meta.json at install time —
    /// so a card without the sentence would hide it exactly where the plugin is in use.
    public override string Description =>
        "Sub Scribe brings subtitles to Jellyfin from SubDL.com, tvsubtitles.net, moviesubtitles.org, opensubtitles.com, subsource.net and subf2m.co: it downloads what is missing and uploads your own. Each source has its own switches. A TMDb API Key is required. Created by AI under the directions of the maintainer.";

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
    // F-M211: the shared database context is created under a lock; two contexts over one data file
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

                        // F-M542/F-M545 (gemessen 16.11.2026, 16:01): der Store wurde nur in
                        // RecreateDbContext angehaengt, also nach einem Reset — der NORMALE Start geht
                        // ueber diesen Getter, und dort fehlte der Aufruf. Folge: 42 von 42 TMDb-Fragen
                        // des Zyklus 15:48 waren schon einmal gestellt worden, der Store war die ganze
                        // Zeit leer. Die Pruefung im Prueflauf deckte nur den Store selbst ab, nicht
                        // seine Verdrahtung — deshalb steht der Aufruf jetzt an BEIDEN Stellen, an
                        // denen ein Kontext entsteht.
                        // F-M616 (18.11.2026): alle Stores haengen hier, nicht nur drei. F-M605
                        // (Verweigerungen) und F-M608 (Titelsperre) waren nur in RecreateDbContext
                        // angehaengt — also nach einem Reset. Im normalen Start hatte die Titelsperre
                        // deshalb KEINE Datenbank: Close und IsClosed liefen ins Leere, und dieselben
                        // acht Titel liefen in 482–487 in jedem Lauf erneut durch die Leiter.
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
    /// F-M119 (user decision 14.09.2026): ONE shared OshashCache instance for
    /// the upload pipeline AND the scheduler-driven refresh task — backed by
    /// SharedDbContext so no JSON flush collisions can happen.
    /// </summary>
    public Registry.OshashCache SharedOshashCache => _sharedOshashCache ??= new Registry.OshashCache(SharedDbContext, _loggerFactory?.CreateLogger<Registry.OshashCache>());

    private static Registry.ContentHashRegistry? _sharedRegistry;

    /// <summary>
    /// F-M17y: shared content-hash registry used by the upload pipeline and the
    /// duplicate cleanup (postprocessing job, own schedule — F-M184).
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

    /// <summary>F-M17y: logger factory for cleanup tasks that run outside DI.</summary>
    public ILoggerFactory? LoggerFactory => _loggerFactory;

    /// <inheritdoc />
    public System.Collections.Generic.IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                // F-M896 (Betreiber-Wunsch 03.12.2026: „Im Menü. Im Menü auf der linken Seite"):
                // die Seite haengt ab jetzt als eigener Punkt im Administrationsmenue, statt dass man
                // sie ueber Plugins -> Alle -> Sub Scribe suchen muss. Die vier Felder sind der ganze
                // Mechanismus (Jellyfin.Model 12.1.0: PluginPageInfo.EnableInMainMenu/MenuSection/
                // MenuIcon/DisplayName); ohne sie registriert der Server nur eine Konfigurationsseite.
                DisplayName = "Sub Scribe",
                EnableInMainMenu = true,
                MenuSection = "Plugins",
                MenuIcon = "subtitles",
                EmbeddedResourcePath = "Jellyfin.Plugin.SubScribe.Configuration.configPage.html"
            }
        ];
    }
}