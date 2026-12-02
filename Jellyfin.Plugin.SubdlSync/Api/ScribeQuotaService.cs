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
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.SubScribe.Configuration;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// F-M70 (user decision 09.09.2026 "show API-key usage in the general menu"):
/// plugin API endpoint that reports the live SubDL account quota
/// (requestUsage / downloadUsage) to the config page. The endpoint proxies
/// the SubDL /api/v1/me call SERVER-SIDE so the API key never travels to the
/// browser. Verified live 09.09.2026: /api/v1/me does NOT consume request
/// quota (two consecutive calls, counter unchanged at 2125/2000) — the config
/// page can query freely. Answers are cached for 5 minutes per process
/// (anti-hammering; the panel view does not need second-freshness).
/// Route: GET /Plugins/{pluginId}/Quota  (plugin controller route prefix).
/// </summary>
[ApiController]
[Route("Plugins/SubdlQuota/[action]")]
public class ScribeQuota : ControllerBase
{
    private readonly ILogger<ScribeQuota> _logger;

    // F-M343: /me is a SubDL call like any other, so it identifies the plugin too.
    private static readonly Lazy<HttpClient> SharedHttp = new(() => ScribeApiClient.NewHttpClient(TimeSpan.FromSeconds(20)));

    // F-M70: 5-minute cache — repeated page loads/reloads don't hit SubDL at all.
    // Key + fetch time travel WITH the cache so (a) a changed API key never shows
    // the old key's numbers (cache bypass on key change, user decision 09.09.2026)
    // and (b) the UI can display when the data was last fetched.
    private static (DateTime ExpiresUtc, DateTime FetchedUtc, string Key, JsonElement Body)? _cached;
    private static readonly object CacheLock = new();

    // F-M811: Die Zeilen je Quelle tragen die Zahlen, die die Quellen SELBST nennen (SubDL zwei
    // Zähler, opensubtitles.com einen). Sie werden getrennt zwischengespeichert, weil sie einen
    // anderen Weg gehen (Kontingent-Abfrage je Quelle statt ein /me-Aufruf) — und mit derselben
    // Fünf-Minuten-Frist, damit ein Neuladen der Seite keine Fremdaufrufe auslöst.
    private static (DateTime ExpiresUtc, System.Collections.Generic.List<object> Rows)? _cachedRows;
    private static readonly object RowsLock = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="ScribeQuota"/> class.
    /// </summary>
    public ScribeQuota(ILogger<ScribeQuota> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// GET /Plugins/ScribeQuota/Get — live quota for the configured API key.
    /// </summary>
    /// <returns>JSON: { requestUsage:{today,total,limit}, downloadUsage:{…}, cached:bool } or { error }.</returns>
    [Authorize]
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        // F-M730: der Schlüssel kommt aus der Datei der Quelle (`sources/subdl.json`), nicht mehr aus der
        // Plugin-Konfiguration — dieselbe eine Ablage wie für die vier Aufträge und die Konto-Pflege.
        var plugin = Plugin.Instance;
        string? key = Jellyfin.Plugin.SubScribe.Sources.SourceSettingsFile
            .Load(
                plugin?.DataFolderPath,
                Jellyfin.Plugin.SubScribe.Sources.Subdl.SubdlEngine.SourceKey,
                Jellyfin.Plugin.SubScribe.Sources.Subdl.SubdlEngine.Declared,
                _logger)
            .Secret(Jellyfin.Plugin.SubScribe.Sources.Subdl.SubdlEngine.FieldApiKey);

        if (string.IsNullOrWhiteSpace(key))
        {
            return Ok(new { error = "no-api-key", sources = await QuotaRowsAsync(cancellationToken).ConfigureAwait(false) });
        }

        // F-M811: die Zeilen aller Quellen stehen neben der alten Antwort. Sie werden VOR dem Schloss
        // geholt — ein await im lock-Body ist in C# nicht erlaubt (CS1996), und das Schloss soll
        // ohnehin nur den Zwischenspeicher schützen, nicht einen Netzzugriff umklammern.
        var zeilen = await QuotaRowsAsync(cancellationToken).ConfigureAwait(false);

        lock (CacheLock)
        {
            if (_cached.HasValue && _cached.Value.ExpiresUtc > DateTime.UtcNow
                && string.Equals(_cached.Value.Key, key, StringComparison.Ordinal))
            {
                return Ok(WrapWithSources(_cached.Value.Body, _cached.Value.FetchedUtc, cached: true, zeilen));
            }
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            using var resp = await SharedHttp.Value
                .GetAsync($"https://api.subdl.com/api/v2/me?api_key={Uri.EscapeDataString(key)}", cts.Token)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("[Sub Scribe] Quota endpoint: /me answered HTTP {Code}", (int)resp.StatusCode);
                return Ok(new { error = "subdl-http-" + (int)resp.StatusCode, sources = await QuotaRowsAsync(cancellationToken).ConfigureAwait(false) });
            }

            var json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement.Clone(); // clone out of the disposing doc

            lock (CacheLock)
            {
                _cached = (DateTime.UtcNow.AddMinutes(5), DateTime.UtcNow, key, root);
            }

            return Ok(WrapWithSources(root, DateTime.UtcNow, cached: false, zeilen));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Sub Scribe] Quota endpoint failed: {Msg}", ex.Message);
            return Ok(new { error = "unreachable", sources = await QuotaRowsAsync(cancellationToken).ConfigureAwait(false) });
        }
    }

    // (15.09.2026): v2/me shape — plan + separated counters.
    // The UI renders exactly the docs structure: plan, search, downloads,
    // errors. All strings resolved server-side; UI only formats numbers.
    /// <summary>
    /// The LOCAL deferral state for the answer: every worker that has a deferred fire pending, with
    /// the moment it is due (F-M288/F-M294, reworked 03.10.2026).
    /// <para>
    /// The server counters cannot express this. They can read 3/1000 while a worker is already
    /// deferred, so a box built from them alone shows blue bars and no hint that nothing will run
    /// for the next quarter of an hour. The values come from the scheduler's pending fires — the
    /// same source the Workers list and the server log read, so all three agree.
    /// </para>
    /// <para>
    /// The user's rule (03.10.2026): "defer whenever a fire was scheduled, whichever worker". So
    /// this is not limited to the two directions — the database refresh, the OSHash refresh and
    /// postprocessing carry fires of their own and are named by their own worker name.
    /// </para>
    /// <para>
    /// The reason comes from the worker's own stored row, passed through verbatim rather than
    /// summarised: a deferral is a run-lock push just as often as it is a rate limit, and a label
    /// saying "rate limit" on a lock deferral would send the reader looking for a quota problem
    /// that does not exist.
    /// </para>
    /// </summary>
    /// <returns>The deferred workers, each with its short name, cause and due moment; empty when nothing is deferred.</returns>
    /// <summary>
    /// F-M475: the reason of the PENDING attempt that belongs to this worker, or null when the worker
    /// has no pending fire (or is not one of the two directions). Kept out of the note loop so the loop
    /// itself stays direction-blind — every worker runs through the same pass (F-M436).
    /// </summary>
    /// <param name="coord">The scheduler, or null while the plugin is still starting.</param>
    /// <param name="workerKey">The worker's key.</param>
    /// <returns>The reason text, or null.</returns>
    private static string? PendingReasonForWorker(ScheduledTasks.ScribeSchedulerCoordinator? coord, string workerKey)
    {
        if (coord == null)
        {
            return null;
        }

        if (string.Equals(workerKey, Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.DownloadWorkerKey, StringComparison.Ordinal))
        {
            return coord.PendingFireReason(upload: false);
        }

        if (string.Equals(workerKey, Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.UploadWorkerKey, StringComparison.Ordinal))
        {
            return coord.PendingFireReason(upload: true);
        }

        // F-M475 (operator order 15.11.2026, "das sollte laengst so sein"): the maintenance slots carry
        // their reason the same way. They deferred for one cause only — a busy run lock — but they used
        // to print the previous run's text beside a fresh moment, exactly like the direction rows did.
        if (string.Equals(workerKey, "SubdlSyncDatabaseRefreshTask", StringComparison.Ordinal))
        {
            return coord.PendingMaintenanceReason("refresh");
        }

        if (string.Equals(workerKey, "SubdlSyncOshashRefreshTask", StringComparison.Ordinal))
        {
            return coord.PendingMaintenanceReason("oshash");
        }

        if (string.Equals(workerKey, "SubDLPostprocessTask", StringComparison.Ordinal))
        {
            return coord.PendingMaintenanceReason("postprocess");
        }

        return null;
    }

    // F-M879: der spaeteste Wiederanlauf der Tagesbalken, gerechnet aus dem, was die Quellen selbst
    // melden (ihre Frist, sonst die UTC-Mitternacht) plus der gewuerfelten Zugabe von 30..300 min.
    // Er wird zusammen mit den Zeilen gelesen und gilt bis zum naechsten Lesen.
    private static DateTime? _latestDailyRecoveryUtc;

    /// <summary>
    /// F-M880: die Zugabe der Quellen mit dem weiteren Fenster (os, subdl) — 30..300 Minuten, einmal je
    /// Installation gewürfelt, damit die Zeile „Recovery fire" nicht bei jedem Lesen springt. Die fünfte
    /// Quelle bringt ihre eigene Zugabe mit (<see cref="Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceBackoff.DayRecoveryOffsetOnce"/>,
    /// 15..45 Minuten).
    /// </summary>
    private static readonly TimeSpan OthersDailyOffsetOnce = TimeSpan.FromMinutes(
        Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.QuotaJitterLowMinutes
        + (int)(System.Security.Cryptography.RandomNumberGenerator.GetInt32(
            0,
            Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.QuotaJitterHighMinutes
            - Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.QuotaJitterLowMinutes
            + 1)));

    private static object LocalRateLimitState()
    {
        var entries = new System.Collections.Generic.List<object>();

        // F-M352 (operator order 19.10.2026): the switched-off directions belong on the SAME line as the
        // deferral ("als statustext da wo auch das deferred fire at x pm steht"), so they travel in the
        // same payload. Read before any early return — a page with nothing deferred still has to state
        // that a direction is off.
        var offEntries = StatusNotes();
        try
        {
            var coord = Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.Instance;
            if (coord == null)
            {
                return new { deferred = entries, notes = offEntries, recoveryFire = RecoveryFireUtc() };
            }

            var fires = coord.GetPendingFires();

            // F-M436: an empty fire list no longer ends the pass — a worker whose last run failed keeps
            // its note until it runs ok again, fire or no fire. The loop below simply finds nothing to
            // say for a healthy worker, so the old early return is gone on purpose.

            var registry = Jellyfin.Plugin.SubScribe.Plugin.Instance?.WorkerRuns;

            // Display order follows the Workers list, so the line reads in the same sequence as the
            // lamps above it. A worker with a fire but no known name still appears — under its key.
            foreach (var worker in Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.KnownWorkers)
            {
                var hasFire = fires.TryGetValue(worker.Key, out var due);
                var row = registry?.Get(worker.Key);
                var outcome = row?.Outcome ?? string.Empty;
                var isFailed = string.Equals(
                    outcome,
                    Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Outcome.Failed,
                    StringComparison.Ordinal);

                // F-M436 (operator decision 04.11.2026): a failure keeps its voice until the worker's
                // NEXT run succeeds — not only while a retry happens to be pending. The row's own red
                // lamp says "failed" (or yellow "defer" while a fire waits) but it never carries the
                // cause, so without this the reason vanishes the moment the fire is consumed.
                // A worker with nothing to report stays silent: no fire and no failure, no entry.
                if (!hasFire && !isFailed)
                {
                    continue;
                }

                // F-M475 (operator finding 15.11.2026, "defer um 15 min taucht nirgendwo auf,
                // stattdessen defer auf den alten anchor"): the reason is taken from the PENDING FIRE,
                // not from the worker row. The row is the last run's verdict and — by design, F-M436 —
                // keeps its text until the next successful run; pairing it with a fresh moment printed
                // "download quota/rate limit — rescheduled — next attempt 4:24 AM" while the real wait
                // was the library scan that had just deferred the seed by 15 minutes. The direction
                // mapping lives in the helper, so this loop stays direction-blind (F-M436).
                var fireReason = PendingReasonForWorker(coord, worker.Key);

                var reason = string.Empty;
                if (isFailed)
                {
                    // The failure outranks the deferral: the cause is what the reader needs, and the
                    // next attempt is appended after it.
                    reason = "last run failed"
                        + (string.IsNullOrWhiteSpace(row!.Detail) ? string.Empty : ": " + row.Detail.Trim());
                }
                else if (string.Equals(
                             outcome,
                             Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Outcome.Deferred,
                             StringComparison.Ordinal))
                {
                    // The pending attempt's own reason wins over the row's stored text (F-M475).
                    reason = fireReason ?? row!.Detail ?? string.Empty;
                }
                else if (hasFire)
                {
                    // No direction row was written (F-M365: nothing ran, so nothing to record), but an
                    // attempt is pending — it still has to say why (F-M475).
                    reason = fireReason ?? string.Empty;
                }

                // F-M470 (operator 11.11.2026, "wieso wird postprocessing jetzt 2x gemeldet?"): the armed
                // postprocessing order has its OWN line on the page ("Postprocessing due <when>", F-M445),
                // so it must not be repeated here — the same moment stood twice, once as "Postprocessing
                // due 9:04 PM" and once as "Upl. Postproc.: schedule — next attempt Wed 9:04 PM".
                // F-M447 had given it the word "schedule" on this line; that turned a duplicate into a
                // duplicate with a nicer word. The schedule is the other line's job. What stays is the one
                // thing this line alone can say: a FAILED postprocessing run, whose cause would otherwise
                // vanish (F-M436).
                if (string.Equals(worker.Key, Jellyfin.Plugin.SubScribe.Registry.WorkerOffState.PostprocessWorkerKey, StringComparison.Ordinal)
                    && !isFailed)
                {
                    continue;
                }

                entries.Add(new
                {
                    name = worker.Name,
                    key = worker.Key,
                    reason,
                    due = hasFire
                        ? due.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
                        : string.Empty
                });
            }
        }
        catch
        {
            // The plugin may not be fully started (page requested during a restart) — the line then
            // simply carries no note; it must never fail the quota call itself.
        }

        return new { deferred = entries, notes = offEntries, recoveryFire = RecoveryFireUtc() };
    }

    /// <summary>
    /// F-M879 (Betreiberanweisung 02.12.2026: „Recovery fire (latest der single daily recovery fires
    /// inklusive jitter von ss, os, subdl)"): das EINE Wiederanlauf-Feuer des Abrufs, so wie der
    /// Zeitplan es führt — die Sammelstelle behält den spätesten aller anstehenden Termine (F-M822),
    /// und jede Quelle bringt ihre gewürfelte Zugabe schon mit (30..300 min, F-M874). Die Balken zeigen
    /// dagegen nur, was die Quelle selbst meldet: ihr Zähler und ihre eigene Frist.
    /// </summary>
    /// <returns>Der Zeitpunkt in UTC, oder null, wenn kein Feuer ansteht.</returns>
    private static DateTime? RecoveryFireUtc()
    {
        DateTime? geplant = null;
        try
        {
            geplant = Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.Instance
                ?.GetPendingFireUtc(upload: false);
        }
        catch (InvalidOperationException)
        {
            geplant = null;
        }

        // F-M879: nach einem Neustart haelt der Zeitplan kein Feuer mehr (die Felder leben im
        // Speicher), die Quellen sind aber weiterhin erschoepft. Deshalb gilt der spaetere der beiden
        // Termine — „or later if already one scheduled" (F-M822).
        DateTime? gerechnet = _latestDailyRecoveryUtc;
        if (geplant is { } a && gerechnet is { } b)
        {
            return a >= b ? a : b;
        }

        return geplant ?? gerechnet;
    }

    /// <summary>
    /// F-M352: what the status line says about directions and maintenance workers that do not run on
    /// their own — "off" for a direction that cannot start at all, "manual" for a worker whose cadence
    /// is Manual (its dashboard button still runs it).
    /// </summary>
    /// <returns>One string per switched-off or manual-only worker, in the order the operator named them.</returns>
    private static System.Collections.Generic.List<string> StatusNotes()
    {
        var notes = new System.Collections.Generic.List<string>();
        try
        {
            var config = Jellyfin.Plugin.SubScribe.Plugin.Instance?.Configuration;
            if (config == null)
            {
                return notes;
            }

            var off = Jellyfin.Plugin.SubScribe.Registry.WorkerOffState.Applies;
            var manual = Jellyfin.Plugin.SubScribe.Registry.WorkerOffState.IsManualOnly;
            var keys = Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.DownloadWorkerKey;
            var uploadKey = Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.UploadWorkerKey;
            var postKey = Jellyfin.Plugin.SubScribe.Registry.WorkerOffState.PostprocessWorkerKey;

            // "off" says the direction cannot start; "manual" says it can, but nothing starts it by itself
            // (the unified refetch rhythm stands on Manual). "off" outranks "manual" — both at once would be
            // two words for one fact.
            if (off(keys, config))
            {
                notes.Add("download off");
            }
            else if (manual(keys, config))
            {
                notes.Add("download manual");
            }

            if (off(uploadKey, config))
            {
                notes.Add("upload off");
            }
            else if (manual(uploadKey, config))
            {
                notes.Add("upload manual");
            }

            // F-M352 (operator order 19.10.2026, "Upload Postprocessing off bitte komplett durch manual
            // ersetzen"): the postprocessing has exactly ONE wording — "manual". Whether the upload switch
            // is off or the cadence sits on Manual, the fact is the same: it does not run by itself, and
            // its button does. No "off" for this worker.
            if (!config.IsUploadEnabled(SubtitleProvider.Subdl) || manual(postKey, config))
            {
                notes.Add("upload postprocessing manual");
            }

            if (manual(Jellyfin.Plugin.SubScribe.Registry.WorkerOffState.DatabaseWorkerKey, config))
            {
                notes.Add("database refresh manual");
            }

            if (manual(Jellyfin.Plugin.SubScribe.Registry.WorkerOffState.OshashWorkerKey, config))
            {
                notes.Add("oshash refresh manual");
            }
        }
        catch
        {
            // The plugin may not be fully started — then the line simply carries no note.
        }

        return notes;
    }

    /// <summary>
    /// The stored outcome and detail of one worker row, or empty strings when it has none.
    /// </summary>
    private static (string? Outcome, string? Detail) ReadWorker(Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry registry, string key)
    {
        var row = registry.Get(key);
        return (row?.Outcome, row?.Detail);
    }

    /// <summary>
    /// F-M811 (Betreiber-Auftrag 29.11.2026: „Da haben wir ein Balkendiagramm in der GUI … muss jetzt
    /// SubDL plan: free, Opensubtitles plan: XXX"): die Balken JE QUELLE.
    /// <para>
    /// Der Weg ist quellenblind: die Registrierung wird gebaut, jede Quelle wird nach ihrem Kontingent
    /// gefragt, und wer keines führt, sagt das selbst („this source keeps no quota"). Hier steht kein
    /// Name einer Quelle und keine Verzweigung über einen Quellenschlüssel — eine fünfte Quelle
    /// erscheint im Diagramm, sobald sie <c>CanQuota</c> setzt und ihr Kontingent beantwortet.
    /// </para>
    /// <para>
    /// Zwei Zeilen je Quelle: die Abrufe (<c>forDownload: true</c>) und die Anfragen
    /// (<c>forDownload: false</c>). SubDL zählt beides, opensubtitles.com nur die Abrufe und sagt das
    /// für die Anfragen ausdrücklich — eine Zeile, die es nicht gibt, wird deshalb weggelassen und
    /// nicht mit einer Null gefüllt. Der Tarif steht an jeder Zeile, weil er zur Auskunft gehört.
    /// </para>
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Eine Zeile je Zähler und Quelle; leer, solange die Registrierung nicht steht.</returns>
    private async Task<System.Collections.Generic.List<object>> QuotaRowsAsync(CancellationToken ct)
    {
        lock (RowsLock)
        {
            if (_cachedRows.HasValue && _cachedRows.Value.ExpiresUtc > DateTime.UtcNow)
            {
                return _cachedRows.Value.Rows;
            }
        }

        var rows = new System.Collections.Generic.List<object>();
        try
        {
            var plugin = Plugin.Instance;
            if (plugin == null)
            {
                return rows;
            }

            using var http = ScribeApiClient.NewHttpClient(TimeSpan.FromSeconds(15));
            var registry = Jellyfin.Plugin.SubScribe.Sources.SourceRegistry.BuildStatus(
                new Jellyfin.Plugin.SubScribe.Sources.SourceEngineContext(
                    http,
                    _logger,
                    TimeProvider.System,
                    DataFolder: plugin.DataFolderPath),
                plugin.Configuration ?? new PluginConfiguration());

            // F-M867 (Betreiberanweisung 01.12.2026: „Die qouta balken auf gui status bitte auch in
            // die Reihenfolge subsouce, subdl, os bringen"): die Balken folgen derselben Reihenfolge wie
            // Karten, Reiter und Läufe — der gespeicherten Liste des Betreibers, sonst den Sitzen. Die
            // Reihenfolge der Selbstauskunft ist dafür NICHT maßgeblich: sie führt SubDL zuerst, weil
            // dort das Konto sitzt, und die Balken liefen der Seite damit hinterher.
            var reihe = Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder
                .DisplayKeys(plugin.Configuration)
                .ToList();

            foreach (var quelle in registry.Status.OrderBy(quelle => Rang(reihe, quelle.Key)))
            {
                foreach (var richtung in new[] { true, false })
                {
                    Jellyfin.Plugin.SubScribe.Sources.SourceQuotaAnswer antwort;
                    try
                    {
                        antwort = await quelle.QuotaAsync(richtung, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug("[Sub Scribe-Q] {Source} quota row ({Direction}): {Msg}", quelle.Key, richtung ? "downloads" : "requests", ex.Message);
                        // F-M839: ein Fehler beim Lesen ist keine Auskunft über das Kontingent — die
                        // Zeile bleibt stehen und nennt ihn. Vorher verschwand mit der Ausnahme auch
                        // der ganze Block der Quelle.
                        rows.Add(new
                        {
                            key = quelle.Key,
                            name = quelle.Name,
                            direction = richtung ? "downloads" : "requests",
                            plan = (string?)null,
                            state = "Unreadable",
                            limit = 0,
                            remaining = -1,
                            used = 0,
                            resetAtUtc = (string?)null,
                            reason = "read failed: " + ex.Message
                        });
                        continue;
                    }

                    // F-M839: nur eine Quelle OHNE Kontingent bekommt keine Zeile. Eine, die eines
                    // führt und es gerade nicht lesen kann, behält ihre Zeile — sonst nimmt eine
                    // gescheiterte Anmeldung (HTTP 503, gemessen 30.11.2026) den Balken mit.
                    if (!antwort.KeepsQuota)
                    {
                        continue;
                    }

                    // F-M879: „Recovery fire (latest der single daily recovery fires inklusive jitter von
                    // ss, os, subdl)" — je erschoepftem TAGESbudget die Frist der Quelle (sonst die
                    // UTC-Mitternacht) plus die Zugabe; der spaeteste gewinnt (F-M822).
                    if (richtung && antwort.State == Jellyfin.Plugin.SubScribe.Sources.SourceQuotaState.Spent)
                    {
                        DateTime grundlage = antwort.ResetAtUtc?.UtcDateTime
                                             ?? DateTime.UtcNow.Date.AddDays(1);
                        TimeSpan zugabe = string.Equals(quelle.Key, "subsource", StringComparison.Ordinal)
                            ? Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceBackoff.DayRecoveryOffsetOnce()
                            : OthersDailyOffsetOnce;
                        DateTime kandidat = grundlage + zugabe;
                        if (kandidat.Kind != DateTimeKind.Utc)
                        {
                            kandidat = DateTime.SpecifyKind(kandidat, DateTimeKind.Utc);
                        }

                        if (_latestDailyRecoveryUtc is not { } bisher || kandidat > bisher)
                        {
                            _latestDailyRecoveryUtc = kandidat;
                        }
                    }

                    rows.Add(new
                    {
                        key = quelle.Key,
                        name = quelle.Name,
                        // F-M839: eine Quelle ohne eigenes Abruf-Kontingent nennt ihre Zeile nach dem
                        // Fenster ihrer Rate ("requests (hour)"), nicht nach einer Richtung, die es dort
                        // nicht gibt.
                        direction = antwort.Window is { Length: > 0 } fenster839
                            ? "requests (" + fenster839 + ")"
                            : (richtung ? "downloads" : "requests"),
                        plan = antwort.Plan,
                        state = antwort.State.ToString(),
                        limit = antwort.Limit,
                        remaining = antwort.Remaining,
                        used = antwort.Limit > 0 && antwort.Remaining >= 0 ? antwort.Limit - antwort.Remaining : 0,
                        resetAtUtc = antwort.ResetAtUtc?.ToString("O"),
                        reason = antwort.Reason
                    });
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Die Zeilen sind eine Zugabe zur alten Antwort — sie dürfen das Kontingent selbst nie
            // scheitern lassen. Was fehlt, fehlt sichtbar: dann steht kein Balken da.
            _logger.LogDebug("[Sub Scribe-Q] quota rows failed: {Msg}", ex.Message);
        }

        lock (RowsLock)
        {
            _cachedRows = (DateTime.UtcNow.AddMinutes(5), rows);
        }

        return rows;
    }

    // F-M811: die alte Antwort (Plan/Suche/Abrufe von SubDL) plus die Zeilen aller Quellen. Die alten
    // Felder bleiben unverändert, weil die Seite sie schon liest und die Abschaffung ein eigener
    // Schritt wäre — die neuen Zeilen stehen daneben.
    private static object WrapWithSources(JsonElement me, DateTime fetchedUtc, bool cached, System.Collections.Generic.List<object> rows)
    {
        var alt = (System.Collections.Generic.IDictionary<string, object?>)ToDictionary(Wrap(me, fetchedUtc, cached));
        alt["sources"] = rows;
        return alt;
    }

    private static System.Collections.Generic.Dictionary<string, object?> ToDictionary(object anonym)
    {
        var map = new System.Collections.Generic.Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var feld in anonym.GetType().GetProperties())
        {
            map[feld.Name] = feld.GetValue(anonym);
        }

        return map;
    }

    private static object Wrap(JsonElement me, DateTime fetchedUtc, bool cached)
    {
        string plan = "Free";
        if (me.ValueKind == JsonValueKind.Object && me.TryGetProperty("plan", out var pl)
            && pl.ValueKind == JsonValueKind.Object && pl.TryGetProperty("name", out var pn)
            && pn.ValueKind == JsonValueKind.String)
        {
            plan = pn.GetString() ?? "Free";
        }

        JsonElement search = default, downloads = default;
        if (me.ValueKind == JsonValueKind.Object && me.TryGetProperty("usage", out var us)
            && us.ValueKind == JsonValueKind.Object)
        {
            if (us.TryGetProperty("search", out var s) && s.ValueKind == JsonValueKind.Object) search = s.Clone();
            if (us.TryGetProperty("downloads", out var d) && d.ValueKind == JsonValueKind.Object) downloads = d.Clone();
        }

        // FetchedAt: ISO-8601 UTC; the UI renders it in the viewer's timezone (user decision 09.09.2026)
        return new { plan, search, downloads, cached, local = LocalRateLimitState(), fetchedAt = fetchedUtc.ToString("O") };
    }

    /// <summary>
    /// F-M867: der Platz einer Quelle in der Anzeigereihenfolge; was die Reihenfolge nicht nennt,
    /// steht hinten.
    /// </summary>
    /// <param name="reihe">Die Anzeigereihenfolge als Schlüssel.</param>
    /// <param name="key">Der Schlüssel der Quelle.</param>
    /// <returns>Der Platz, oder <see cref="int.MaxValue"/>.</returns>
    private static int Rang(System.Collections.Generic.List<string> reihe, string key)
    {
        int platz = reihe.FindIndex(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        return platz < 0 ? int.MaxValue : platz;
    }
}
