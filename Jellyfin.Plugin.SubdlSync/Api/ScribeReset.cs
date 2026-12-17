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
using System.IO;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.SubScribe.Pipeline;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// F-M90: registry reset endpoint — clears the plugin's stored state.
/// After confirmation, the database file is renamed with a timestamped backup
/// and the shared context is recreated. The next run starts fresh: hashes
/// recompute, streams re-screen, uploads re-check against SubDL.
/// Route: POST /Plugins/ScribeReset/Reset?confirm=true
/// </summary>
[ApiController]
[Route("Plugins/SubdlReset/[action]")]
public class ScribeReset : ControllerBase
{
    private readonly ILogger<ScribeReset> _logger;

    public ScribeReset(ILogger<ScribeReset> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Resets the requested state. Requires confirm=true.
    /// </summary>
    /// <param name="confirm">Must be exactly "true".</param>
    /// <param name="scope">all | upload | download | pack — which state to wipe.</param>
    /// <param name="imdb">Nur bei <c>pack</c> und <c>season</c>: eine Serie (IMDb-Kennung); leer = alle Urteile.</param>
    /// <param name="season">Nur bei <c>pack</c> und <c>season</c>: die Staffel zu <paramref name="imdb"/>.</param>
    /// <param name="dry">Nur bei <c>season</c>: nur zählen, nichts löschen.</param>
    [Authorize(Policy = "RequiresElevation")]
    [HttpPost]
    public IActionResult Reset(
        [FromQuery] string confirm = "",
        [FromQuery] string scope = "all",
        [FromQuery] string imdb = "",
        [FromQuery] int season = 0,
        [FromQuery] bool dry = false)
    {
        if (!string.Equals(confirm, "true", StringComparison.OrdinalIgnoreCase))
        {
            return Ok(new { ok = false, error = "confirmation-missing" });
        }

        string dataDir = Plugin.Instance?.DataFolderPath
            ?? throw new InvalidOperationException("plugin not initialized");

        // F-M1091: der Cache-Index gehoert zum geloeschten Zustand. Er wird hier GELEERT und nicht
        // neu geschrieben — das Neu-Schreiben ist Sache des Refresh-Ankers, der die Platte kennt.
        Registry.CacheIndex.Clear();

        var db = Plugin.Instance.SharedDbContext;
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        string dbPath = Data.DbFiles.PathIn(dataDir);
        string backupPath = dbPath + ".bak-" + stamp;

        try
        {
            if (scope.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                // Fold the WAL in BEFORE the copy. Without it the backup is the main file alone and
                // every write since the last checkpoint is missing from it (see ScribeDbContext.
                // Checkpoint). The old single-file engine had no such side file, so this is a step
                // the format change introduced.
                try { db.Checkpoint(); }
                catch (Exception ex) { _logger.LogWarning(ex, "[Sub Scribe] checkpoint before the reset backup failed; the backup may miss recent writes."); }

                db.Dispose();

                // Drop pooled handles before touching the file: a pooled connection would keep the
                // old file open and the new one would not be seen.
                Data.ScribeDbContext.ClearPoolFor(dbPath);

                if (System.IO.File.Exists(dbPath))
                {
                    System.IO.File.Copy(dbPath, backupPath, overwrite: true);
                    System.IO.File.Delete(dbPath);
                }

                // A -wal/-shm left beside a deleted database would be applied to whatever file comes
                // next, so they go with it.
                DeleteSideFiles(dbPath);

                // F-M983: die Warteschlange des Verteilers ist laufender Zustand, kein Altbestand —
                // sie wird geloescht, nicht umbenannt. `ReloadQueues` am Ende des Resets leert danach
                // den Speicher, sodass Datei und Speicher denselben (leeren) Stand haben.
                ClearQueueFile(dataDir);

                // F-M181: keep only the most recent backup; delete older .bak-* files.
                foreach (var old in System.IO.Directory.GetFiles(dataDir, Data.DbFiles.BackupPrefix + "*"))
                {
                    if (!string.Equals(old, backupPath, StringComparison.OrdinalIgnoreCase))
                    {
                        try { System.IO.File.Delete(old); }
                        catch (Exception ex) { _logger.LogWarning(ex, "[Sub Scribe] Could not delete old backup {Old}.", old); }
                    }
                }

                // Also clean up old JSON state files if still present.
                foreach (var old in GetLegacyStateFiles())
                {
                    var oldPath = Path.Combine(dataDir, old);
                    if (System.IO.File.Exists(oldPath))
                    {
                        System.IO.File.Move(oldPath, oldPath + ".bak-" + stamp, overwrite: true);
                    }
                }

                // F-M427 (operator order 03.11.2026): the archive cache goes with the database. A reset
                // says "forget everything"; keeping hundreds of megabytes of fetched archives behind
                // would mean the next run serves files from a state that no longer exists anywhere.
                int purgedArchives = ArchiveDiskCache.PurgeDirectory(dataDir, _logger);

                // F-M772: ein Reset heisst "alles vergessen" — die TMDb-Ablage ist eine Datei und wird
                // mitgeloescht.
                ApiSearchCache.Clear();

                // F-M983 (Betreiber-Auftrag 12.12.2026: „Lücken schließen"): die Mess-Ablage des
                // Tonabgleichs lag bisher in KEINEM Reset — der Refresh prunte nur abgelaufene Zeilen,
                // ein "Reset all" ließ bis zu 128 MB Messungen stehen. Sie geht jetzt mit.
                bool audioFitWeg = Qa.AudioFitCache.Clear(dataDir);

                // F-M983: die Liste der aus der Bibliothek verschwundenen Einträge (purged-items.json)
                // hing ebenfalls in keinem Weg — weder Reset noch Refresh. Nach "alles vergessen" darf
                // sie nicht weiter behaupten, ein Titel sei endgültig weg.
                int vergessen = ClearPurgedItems(dataDir);


                Plugin.Instance.RecreateDbContext();

                // The counters live in the data file now, so the whole-scope reset zeroes them as
                // part of the same operation. Without this the display would keep reporting totals
                // from before the reset while the database it describes is empty — the exact drift
                // the move out of the configuration XML was meant to remove.
                Plugin.Instance.ResetStatusStats();
                // F-M891: der Meldebestand wohnt in einer eigenen Datei und gehört zum Voll-Reset
                // dazu — sonst blieben Meldungen offen, deren Befund niemand mehr nachvollziehen kann.
                int gemeldet = ClearReportStore();
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] Reset \"all\": status counters zeroed with the database, {Count} cached archive(s) purged, {Reports} report job(s) cleared, audio fit store {Audio}, {Purged} forgotten purged item(s) (F-M983).",
                    purgedArchives, gemeldet, audioFitWeg ? "deleted" : "absent", vergessen);
            }
            else if (scope.Equals("upload", StringComparison.OrdinalIgnoreCase))
            {
                // Upload side = the embedded tracks of every file.
                db.Tracks.DeleteAll();

                // F-M192 (24.09.2026): the flags must be written back as the SAME
                // objects that were mutated. The old code called
                // Update(db.Files.FindAll()) — a SECOND, freshly deserialized list
                // whose UploadFileComplete is still true — so the reset reported
                // "completed" while the database kept every marker (measured: reset
                // at 15:41:50, subdl-sync.db mtime stayed 15:07 and the next run
                // skipped all 25 files as file-complete). Collect the touched rows
                // and persist exactly those.
                var touched = new List<FileEntity>();
                foreach (var media in db.Files.FindAll().Where(m => m.SubtitlesUploadedAt != null))
                {
                    media.SubtitlesUploadedAt = null;
                    touched.Add(media);
                }

                if (touched.Count > 0)
                {
                    db.Files.Update(touched);
                }

                LogUtil.Normal(_logger, "[Sub Scribe] Reset upload: {Count} file-complete marker(s) cleared.", touched.Count);
            }
            else if (scope.Equals("pack", StringComparison.OrdinalIgnoreCase))
            {
                // F-M739: die gespeicherten Staffelurteile (F-M604) vergessen. Sie hängen am
                // Schlüssel `imdb|staffel|sprachtag`; wurde eine Serie vorher unter einer falschen
                // Kennung geurteilt, sind die alten Zeilen unerreichbar, blockieren aber jeden Blick
                // in die Tabelle. Ohne `imdb` fallen alle Urteile, mit `imdb` (und optional
                // `season`) nur die einer Serie.
                int vergessen = string.IsNullOrWhiteSpace(imdb)
                    ? Registry.PackSeasonStore.ClearAll()
                    : Registry.PackSeasonStore.ClearSeason(imdb, season);
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] Reset \"pack\": {Count} stored season verdict(s) forgotten{Scope}.",
                    vergessen,
                    string.IsNullOrWhiteSpace(imdb) ? string.Empty : $" for {imdb} S{season}");
                return Ok(new
                {
                    ok = true,
                    scope = "pack",
                    forgotten = vergessen,
                    imdb = string.IsNullOrWhiteSpace(imdb) ? null : imdb,
                    season = season > 0 ? season : (int?)null,
                    backup = System.IO.Path.GetFileName(backupPath),
                });
            }
            else if (scope.Equals("season", StringComparison.OrdinalIgnoreCase))
            {
                // F-M740: eine Staffel vollständig aus dem Store nehmen — Dateien, Spuren, Beiwerk,
                // Marken, Verweise, Behälter, Urteile, ausgestrahlte Folgen, Absagen und
                // Titel-Erschöpfung. Einzelne Tabellen zu leeren hinterlässt den Rest, und der nächste
                // Lauf verhält sich weiter, als wäre die Staffel erledigt. `dry=true` zählt nur.
                var (zahlen, geloescht) = Registry.SeasonPurge.Purge(imdb, season, dry);
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] Reset \"season\" {Mode}: {Imdb} S{Season} — {Zahlen}.",
                    dry ? "counted" : (geloescht ? "deleted" : "failed"),
                    imdb,
                    season,
                    string.Join(", ", zahlen.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => k.Key + "=" + k.Value)));
                return Ok(new
                {
                    ok = geloescht || dry,
                    scope = "season",
                    imdb,
                    season,
                    dry,
                    deleted = geloescht,
                    rows = zahlen,
                    backup = System.IO.Path.GetFileName(backupPath),
                });
            }
            else if (scope.Equals("download", StringComparison.OrdinalIgnoreCase))
            {
                // Download side = downloaded sidecars and burned candidates.
                db.Sidecars.DeleteMany(x => x.Status == SubtitleStatus.Downloaded);
                db.BadApples.DeleteAll();
                // `id-not-found:` AND `file-retry:` are cleaned as RETIRED keys: the give-up budgets
                // went with IdRetryLimit and with the file-missing counter (both 08.10.2026), so no code
                // writes or reads either one any more — a database carried over from before still holds
                // rows, and this scope is where they go. The file-retry clause is deliberately kept even
                // though its tracker type is deleted: that is the ONLY place those orphaned rows can be
                // cleared, and a later reader who finds the prefix "unused" must not delete the clause.
                db.Counters.DeleteMany(x => x.Key.StartsWith("qa-fail:") || x.Key.StartsWith("id-not-found:") || x.Key.StartsWith("file-retry:"));
                // F-M951: fällig wird ein Eintrag über seine Quellen-Zettel — der Reset nimmt sie mit.
                // Die alten Spalten werden nur noch geleert, damit keine Reste aus früheren Fassungen
                // stehen bleiben.
                foreach (var media in db.Files.Find(x =>
                             (x.LastSearchPerSource != null && x.LastSearchPerSource != string.Empty)
                             || x.LastSearchUtc != null))
                {
                    media.LastSearchPerSource = null;
                    media.LastSearchUtc = null;
                    media.LastSearchLanguages = null;
                    media.LastSearchSources = null;
                    media.LastSearchEmptyUtc = null;
                    db.Files.Update(media);
                }

                // F-M283 (user decision 02.10.2026): there is no download completion mark to clear.
                // The reset keeps the part that is real state — the downloaded sidecar rows, the
                // burned candidates, the QA counters and the search stamps — and drops the sweep
                // over `SubtitlesDownloadedAt`, because the item is re-asked from its evidence on
                // the very next run. Nothing needs clearing to make it due again.
                LogUtil.Normal(_logger, "[Sub Scribe] Reset download: downloaded sidecars, burned candidates and search stamps cleared. No completion mark exists (F-M283).");
            }
            else if (scope.Equals("reports", StringComparison.OrdinalIgnoreCase))
            {
                // F-M891: eigener Scope für die Meldedatenbank — Meldungen weg, alles andere bleibt.
                int gemeldet = ClearReportStore();
                LogUtil.Normal(_logger, "[Sub Scribe] Reset reports: {Reports} report job(s) cleared (F-M891).", gemeldet);
            }
            else
            {
                return Ok(new { ok = false, error = "bad-scope" });
            }

            ScheduledTasks.ScribeEventDispatcher.Instance?.ReloadQueues();
            _logger.LogWarning("[Sub Scribe] Registry reset ({Scope}) completed; backup {Backup}.", scope, backupPath);
            return Ok(new { ok = true, scope, backup = Path.GetFileName(backupPath) });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Sub Scribe] Registry reset ({Scope}) failed.", scope);
            return Ok(new { ok = false, error = "reset-error" });
        }
    }

    /// <summary>
    /// F-M891: leert die eigene Meldedatenbank. Kein Sicherungsabzug — der Betreiber hat für
    /// angeordnete Löschungen keine Kopie verlangt, und der Bestand ist aus den Logzeilen ableitbar.
    /// </summary>
    /// <returns>Die Zahl der gelöschten Zeilen.</returns>
    private int ClearReportStore()
    {
        var store = new Data.ReportStore(Plugin.Instance?.DataFolderPath ?? string.Empty, _logger);
        store.Ensure();
        // F-M921: die Kandidatensperren leben in derselben Datei — der Reset nimmt sie mit, sonst
        // steht nach einem Reset noch eine Sperre im Weg, deren Anlass gelöscht wurde.
        int sperren = store.ClearDuplicates();
        if (sperren > 0)
        {
            LogUtil.Normal(_logger, "[Sub Scribe] reset: {N} Kandidatensperre(n) aus der Meldedatenbank entfernt (F-M921).", sperren);
        }

        return store.Clear();
    }

    /// <summary>Lists restorable database backups.</summary>
    [Authorize]
    [HttpGet]
    public IActionResult List()
    {
        string dataDir = Plugin.Instance?.DataFolderPath
            ?? throw new InvalidOperationException("plugin not initialized");

        var backups = new List<string>();
        try
        {
            foreach (var f in System.IO.Directory.GetFiles(dataDir, Data.DbFiles.BackupPrefix + "*"))
            {
                var suffix = Path.GetFileName(f).Substring(Data.DbFiles.BackupPrefix.Length);
                if (System.Text.RegularExpressions.Regex.IsMatch(suffix, "^[0-9]{8}-[0-9]{6}$"))
                {
                    backups.Add(suffix);
                }
            }
        }
        catch { /* unreadable dir — leave empty */ }

        backups.Sort(StringComparer.Ordinal);
        backups.Reverse();
        return Ok(new { ok = true, file = Data.DbFiles.Name, backups });
    }

    /// <summary>
    /// F-M992: leert die Antwort-Ablage allein — ohne Datenbank, ohne Datei-Cache.
    /// <para>
    /// Betreiber-Anweisung 12.12.2026: „Api-Cache-Datenbank für den Zweck im neuen Build am besten
    /// einmal komplett löschen und neu generieren lassen." Der Umbau auf die geparste Antwort (F-M989,
    /// F-M991) macht die alten rohen Zeilen wertlos: sie tragen den alten Schlüsselraum (Adresse statt
    /// Frage), eine andere Frist und keine Parser-Fassung. Sie würden die neuen Einträge nur verdrängen,
    /// bis der Deckel greift. Deshalb dieser eine Knopf: Tabelle leeren, Datei falten, Datei bleibt.
    /// </para>
    /// </summary>
    /// <param name="confirm">Must be exactly "true".</param>
    /// <returns>How many rows went.</returns>
    [Authorize(Policy = "RequiresElevation")]
    [HttpPost]
    public IActionResult CacheReset([FromQuery] string confirm = "")
    {
        if (!string.Equals(confirm, "true", StringComparison.OrdinalIgnoreCase))
        {
            return Ok(new { ok = false, error = "confirmation-missing" });
        }

        var vorher = ApiSearchCache.Stats();
        long rows = vorher.BodyRows + vorher.FactRows;
        ApiSearchCache.Clear();
        _logger.LogInformation(
            "[Sub Scribe] answer shelf cleared on request — {Rows} row(s) removed, the file starts empty and grows again (F-M992)",
            rows);
        return Ok(new { ok = true, removed = rows });
    }

    /// <summary>
    /// Restores the database from a timestamped backup.
    /// </summary>
    /// <param name="confirm">Must be exactly "true".</param>
    /// <param name="stamp">Backup timestamp in yyyyMMdd-HHmmss format.</param>
    [Authorize(Policy = "RequiresElevation")]
    [HttpPost]
    public IActionResult Restore([FromQuery] string confirm = "", [FromQuery] string stamp = "")
    {
        if (!string.Equals(confirm, "true", StringComparison.OrdinalIgnoreCase))
        {
            return Ok(new { ok = false, error = "confirmation-missing" });
        }

        if (string.IsNullOrEmpty(stamp)
            || !System.Text.RegularExpressions.Regex.IsMatch(stamp, "^[0-9]{8}-[0-9]{6}$"))
        {
            return Ok(new { ok = false, error = "bad-args" });
        }

        string dataDir = Plugin.Instance?.DataFolderPath
            ?? throw new InvalidOperationException("plugin not initialized");
        string dbPath = Data.DbFiles.PathIn(dataDir);
        string backupPath = dbPath + ".bak-" + stamp;

        if (!System.IO.File.Exists(backupPath))
        {
            return Ok(new { ok = false, error = "backup-missing" });
        }

        try
        {
            var db = Plugin.Instance.SharedDbContext;

            string restoreStamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            if (System.IO.File.Exists(dbPath))
            {
                // BEFORE Dispose: a checkpoint needs the open connection. Folding the WAL first is
                // what makes the pre-restore copy a complete snapshot rather than the main file
                // alone.
                try { db.Checkpoint(); }
                catch (Exception ex) { _logger.LogWarning(ex, "[Sub Scribe] checkpoint before the pre-restore copy failed."); }
            }

            db.Dispose();

            // Drop pooled handles BEFORE the copy. Without this the copied file is not what the next
            // open reads — measured in a probe: the restore silently kept the old rows and values.
            Data.ScribeDbContext.ClearPoolFor(dbPath);

            if (System.IO.File.Exists(dbPath))
            {
                System.IO.File.Copy(dbPath, dbPath + ".pre-restore-" + restoreStamp, overwrite: true);
            }

            // The restored file must not find a write-ahead log belonging to the OLD file: SQLite
            // would try to replay it over the restored pages. Clear the side files first, then copy.
            DeleteSideFiles(dbPath);
            System.IO.File.Copy(backupPath, dbPath, overwrite: true);
            Plugin.Instance.RecreateDbContext();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Sub Scribe] Restore failed.");
            return Ok(new { ok = false, error = "restore-error" });
        }

        ScheduledTasks.ScribeEventDispatcher.Instance?.ReloadQueues();
        _logger.LogWarning("[Sub Scribe] Restored database from backup {Stamp}.", stamp);
        return Ok(new { ok = true, stamp });
    }

    /// <summary>
    /// F-M620 (Operator-Anweisung 19.11.2026): oeffnet genau EINE Datei wieder fuer die Upload-Schleife,
    /// statt den ganzen Store zu verwerfen.
    /// <para>
    /// Die Queue entsteht aus offenen Stempeln (F-M557/F-M563): steht ein Stempel, wird die Datei nie
    /// wieder angesehen. Diese Route nimmt den Stempel fuer den angegebenen Pfad zurueck — und, wenn
    /// gewuenscht, die abgelehnten Spur-Urteile dazu —, damit der naechste Scan die Datei erneut
    /// einreiht. Echte Uploads und die Herkunft eines Funds bleiben unberuehrt, siehe
    /// <see cref="Registry.ContentHashRegistry.ReopenForRetry"/>.
    /// </para>
    /// Route: POST /Plugins/SubdlReset/ResetPath?confirm=true&amp;path=/data/movies/…/Folge.mkv
    /// </summary>
    /// <param name="confirm">Muss genau "true" sein.</param>
    /// <param name="path">Absoluter Pfad der Mediendatei, wie Jellyfin ihn fuehrt.</param>
    /// <param name="what">
    /// both (Vorgabe) | stamps | verdicts | pack — einzeln oder mit '+' verbunden, z. B.
    /// <c>verdicts+pack</c>. `pack` raeumt die Urteile der Pack-Phase fuer diese Staffel (F-M660).
    /// </param>
    [Authorize(Policy = "RequiresElevation")]
    [HttpPost]
    public IActionResult ResetPath(
        [FromQuery] string confirm = "",
        [FromQuery] string path = "",
        [FromQuery] string what = "both")
    {
        if (!string.Equals(confirm, "true", StringComparison.OrdinalIgnoreCase))
        {
            return Ok(new { ok = false, error = "confirmation-missing" });
        }

        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathRooted(path))
        {
            return Ok(new { ok = false, error = "path-missing-or-relative" });
        }

        // F-M660: `what` ist eine Liste, nicht mehr ein Entweder-Oder. Bisher gab es nur die Achse
        // Stempel <-> Spur-Urteile; die Urteile der Pack-Phase lagen in einem dritten Speicher, den
        // kein Wert erreichte. Jetzt waehlbar: stamps, verdicts, pack — einzeln oder mit '+' verbunden,
        // `both` bleibt die alte Bedeutung (Stempel und Spur-Urteile).
        var teile = (what ?? string.Empty)
            .Split(new[] { '+', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim().ToLowerInvariant())
            .ToHashSet();
        bool stempel = teile.Count == 0 || teile.Contains("both") || teile.Contains("stamps");
        bool urteile = teile.Count == 0 || teile.Contains("both") || teile.Contains("verdicts");
        bool staffel = teile.Contains("pack");

        // F-M723 (Betreiberanweisung 24.11.2026): „alle Eintraege des Files" — der einzige Weg, der
        // AUCH erledigte Urteile und die Seitenwagen nimmt. `all` schliesst die uebrigen Achsen ein;
        // danach sieht der naechste Scan die Datei als neu.
        bool alles = teile.Contains("all") || teile.Contains("everything") || teile.Contains("file");

        try
        {
            var db = Plugin.Instance?.SharedDbContext;
            if (db == null)
            {
                return Ok(new { ok = false, error = "plugin-not-initialized" });
            }

            var registry = new Registry.ContentHashRegistry(db);
            var hashes = registry.MediaAtPath(path)
                .Select(m => m.OsHash ?? string.Empty)
                .Where(h => !string.IsNullOrEmpty(h))
                .Distinct()
                .ToList();

            if (hashes.Count == 0 && registry.GetMediaHash(path) is { } frisch)
            {
                hashes.Add(frisch);
            }

            if (hashes.Count == 0)
            {
                return Ok(new { ok = false, error = "path-unknown", path });
            }

            int stempelGesamt = 0;
            int urteileGesamt = 0;
            int packAbsagen = 0;
            int staffelUrteile = 0;
            int spurZeilen = 0;
            int wagenZeilen = 0;
            int markenGesamt = 0;
            // F-M727: die FUND-Zahlen. „0 geloescht" allein sagte nicht, ob nichts zu loeschen war oder
            // ob der Schluessel nicht traf — die offene S01-Frage hing genau daran.
            int spurGefunden = 0;
            int wagenGefunden = 0;
            int dateienUnbekannt = 0;
            foreach (string hash in hashes)
            {
                if (alles)
                {
                    var (spurenWeg, wagenWeg, stempelWeg, markenWeg, gefundenSpuren, gefundenWagen, bekannt) =
                        registry.ForgetMedia(hash);
                    spurZeilen += spurenWeg;
                    wagenZeilen += wagenWeg;
                    spurGefunden += gefundenSpuren;
                    wagenGefunden += gefundenWagen;
                    if (!bekannt)
                    {
                        dateienUnbekannt++;
                    }
                    stempelGesamt += stempelWeg;
                    markenGesamt += markenWeg;
                    packAbsagen += registry.ReopenPackRefusals(hash);
                    staffelUrteile += registry.ReopenSeasonVerdicts(hash);
                    continue;
                }

                var (s, v) = registry.ReopenForRetry(hash, stempel, urteile);
                stempelGesamt += s;
                urteileGesamt += v;
                // F-M644: der Reset gilt der DATEI und der Staffel, in der sie liegt — eine gemerkte
                // Ablehnung des Staffel-Packs faellt mit. Sonst ginge die Folge erneut hoch und der Pack
                // bliebe an einer Absage haengen, die der Bediener gerade zurueckgenommen hat.
                packAbsagen += registry.ReopenPackRefusals(hash);
                if (staffel)
                {
                    staffelUrteile += registry.ReopenSeasonVerdicts(hash);
                }
            }

            LogUtil.Normal(
                _logger,
                "[Sub Scribe] reset path {File} — {Stamps} stamp(s) and {Verdicts} rejected verdict(s) cleared; the next scan queues it again (F-M620).",
                System.IO.Path.GetFileName(path),
                stempelGesamt,
                urteileGesamt);

            if (packAbsagen > 0)
            {
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] reset path {File} — {Count} refused season pack(s) of this season are open again (F-M644).",
                    System.IO.Path.GetFileName(path),
                    packAbsagen);
            }

            if (staffel && !alles)
            {
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] reset path {File} — {Count} season verdict(s) of the pack phase cleared; the plan examines this season again (F-M660).",
                    System.IO.Path.GetFileName(path),
                    staffelUrteile);
            }

            if (alles)
            {
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] reset path {File} — forgot EVERYTHING about it: {Tracks} track row(s), {Sidecars} sidecar row(s), {Stamps} stamp(s), {Marks} mark(s) (F-M723).",
                    System.IO.Path.GetFileName(path),
                    spurZeilen,
                    wagenZeilen,
                    stempelGesamt,
                    markenGesamt);
            }

            ScheduledTasks.ScribeEventDispatcher.Instance?.ReloadQueues();
            return Ok(new
            {
                ok = true,
                path,
                media = hashes.Count,
                stamps = stempelGesamt,
                verdicts = urteileGesamt,
                packRefusals = packAbsagen,
                seasonVerdicts = staffelUrteile,
                forgottenTracks = spurZeilen,
                forgottenSidecars = wagenZeilen,
                forgottenMarks = markenGesamt,
                foundTracks = spurGefunden,
                foundSidecars = wagenGefunden,
                unknownFiles = dateienUnbekannt,
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Sub Scribe] reset path failed.");
            return Ok(new { ok = false, error = "reset-path-error" });
        }
    }

    /// <summary>
    /// Removes the side files SQLite keeps beside a database. They belong to one file generation and
    /// must never outlive it — see <see cref="Data.ScribeDbContext.Checkpoint"/>.
    /// </summary>
    /// <param name="dbPath">Path of the database file.</param>
    private static void DeleteSideFiles(string dbPath)
    {
        foreach (var suffix in Data.DbFiles.SideSuffixes)
        {
            try
            {
                var side = Data.DbFiles.SidePath(dbPath, suffix);
                if (System.IO.File.Exists(side))
                {
                    System.IO.File.Delete(side);
                }
            }
            catch (Exception)
            {
                // A leftover side file is not worth failing the reset for; the next open recreates it.
            }
        }
    }

    /// <summary>
    /// F-M983: entfernt <c>purged-items.json</c> samt Zwischendatei und meldet, wie viele Einträge
    /// vergessen wurden. Die Datei ist kein Altbestand, sondern laufender Zustand — deshalb steht sie
    /// nicht in <see cref="GetLegacyStateFiles"/>, sondern wird hier gezielt gelöscht.
    /// </summary>
    /// <param name="dataDir">Der Datenordner des Plugins.</param>
    /// <returns>Anzahl der vergessenen Einträge (0, wenn keine Datei lag).</returns>
    private static int ClearPurgedItems(string dataDir)
    {
        string path = Path.Combine(dataDir, "purged-items.json");
        int anzahl = 0;
        try
        {
            if (System.IO.File.Exists(path))
            {
                string roh = System.IO.File.ReadAllText(path);
                try
                {
                    var liste = System.Text.Json.JsonSerializer.Deserialize<HashSet<string>>(roh);
                    anzahl = liste?.Count ?? 0;
                }
                catch (System.Text.Json.JsonException)
                {
                    anzahl = 0; // unlesbar ist auch vergessen
                }

                System.IO.File.Delete(path);
            }

            string tmp = path + ".tmp";
            if (System.IO.File.Exists(tmp))
            {
                System.IO.File.Delete(tmp);
            }
        }
        catch (Exception)
        {
            // Eine gesperrte Datei ist kein Grund, den Reset zu verlieren.
        }

        return anzahl;
    }

    private static IReadOnlyList<string> GetLegacyStateFiles() => new[]
    {
        "content-hash-registry.json",
        "oshash-cache.json",
        "file-retry-state.json",
        "download-search-state.json",
        "download-search-meta.json",
        "id-not-found-state.json",
        "qa-fail-state.json"

        // F-M983: "cycle-queues.json" steht NICHT mehr hier. Die Datei ist kein Altbestand, sondern
        // laufender Zustand des Verteilers: sie wurde frueher umbenannt, waehrend der Verteiler sie
        // weiter schrieb — danach lagen zwei Staende nebeneinander. Sie wird jetzt geloescht
        // (ClearQueueFile), und `ReloadQueues` leert danach den Speicher.
    };

    /// <summary>
    /// F-M983: loescht die Warteschlangendatei des Verteilers, damit nach dem Reset beide Seiten —
    /// Datei und Speicher — leer sind.
    /// </summary>
    /// <param name="dataDir">Der Datenordner des Plugins.</param>
    /// <returns>True, wenn eine Datei entfernt wurde.</returns>
    private static bool ClearQueueFile(string dataDir)
    {
        bool weg = false;
        foreach (string name in new[] { "cycle-queues.json", "cycle-queues.json.tmp" })
        {
            try
            {
                string path = Path.Combine(dataDir, name);
                if (System.IO.File.Exists(path))
                {
                    System.IO.File.Delete(path);
                    weg = true;
                }
            }
            catch (Exception)
            {
                // siehe oben: ein gesperrter Zustand darf den Reset nicht kippen
            }
        }

        return weg;
    }
}
