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
/// RS-09 (user decision 09.09.2026 "show API-key usage in the general menu"):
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

    // TM-03: /me is a SubDL call like any other, so it identifies the plugin too.
    private static readonly Lazy<HttpClient> SharedHttp = new(() => ScribeApiClient.NewHttpClient(TimeSpan.FromSeconds(20)));

    // RS-09: 5-minute cache — repeated page loads/reloads don't hit SubDL at all.
    // Key + fetch time travel WITH the cache so (a) a changed API key never shows
    // the old key's numbers (cache bypass on key change, user decision 09.09.2026)
    // and (b) the UI can display when the data was last fetched.
    private static (DateTime ExpiresUtc, DateTime FetchedUtc, string Key, JsonElement Body)? _cached;
    private static readonly object CacheLock = new();

    // SR-22: the rows per source carry the numbers that the sources name THEMSELVES (SubDL two
    // counters, opensubtitles.com one). They are cached separately because they take a
    // different path (quota query per source instead of one /me call) — and with the same
    // five-minute deadline, so that reloading the page triggers no third-party calls.
    //
    // SR-42 (operator order 20.12.2026: "es wird anscheinend gewartet bis antworten von allen apis
    // vorliegen und dann gezeichnet. das einfach pro source pollen und dann einzeln zeichnen"):
    // the cache is per SOURCE, not one list for everything. A page that asks one source at a time
    // draws each bar as soon as that source answers, instead of waiting for the slowest one.
    private static readonly System.Collections.Generic.Dictionary<string, (DateTime ExpiresUtc, System.Collections.Generic.List<object> Rows)> _cachedRows =
        new(StringComparer.Ordinal);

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
        // SR-13: the key comes from the source's file (`sources/subdl.json`), no longer from the
        // plugin configuration — the same single store as for the four jobs and the account maintenance.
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

        // SR-22: the rows of all sources stand beside the old answer. They are fetched BEFORE the lock
        // — an await in a lock body is not allowed in C# (CS1996), and the lock should
        // anyway protect only the cache, not wrap a network call.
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
    /// the moment it is due (RS-09/LG-18, reworked 03.10.2026).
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
    /// UP-29: the reason of the PENDING attempt that belongs to this worker, or null when the worker
    /// has no pending fire (or is not one of the two directions). Kept out of the note loop so the loop
    /// itself stays direction-blind — every worker runs through the same pass (UP-24).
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

        // UP-29 (operator order 15.11.2026, "that should have been the case long ago"): the maintenance slots carry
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

    private static object LocalRateLimitState()
    {
        var entries = new System.Collections.Generic.List<object>();

        // LG-17 (operator order 19.10.2026): the switched-off directions belong on the SAME line as the
        // deferral ("as status text where the deferred fire at x pm also stands"), so they travel in the
        // same payload. Read before any early return — a page with nothing deferred still has to state
        // that a direction is off.
        var offEntries = StatusNotes();
        try
        {
            var coord = Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.Instance;
            if (coord == null)
            {
                return new { deferred = entries, notes = offEntries };
            }

            var fires = coord.GetPendingFires();

            // UP-24: an empty fire list no longer ends the pass — a worker whose last run failed keeps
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

                // UP-24 (operator decision 04.11.2026): a failure keeps its voice until the worker's
                // NEXT run succeeds — not only while a retry happens to be pending. The row's own red
                // lamp says "failed" (or yellow "defer" while a fire waits) but it never carries the
                // cause, so without this the reason vanishes the moment the fire is consumed.
                // A worker with nothing to report stays silent: no fire and no failure, no entry.
                if (!hasFire && !isFailed)
                {
                    continue;
                }

                // UP-29 (operator finding 15.11.2026, "defer by 15 min appears nowhere,
                // instead defer to the old anchor"): the reason is taken from the PENDING FIRE,
                // not from the worker row. The row is the last run's verdict and — by design, UP-24 —
                // keeps its text until the next successful run; pairing it with a fresh moment printed
                // "download quota/rate limit — rescheduled — next attempt 4:24 AM" while the real wait
                // was the library scan that had just deferred the seed by 15 minutes. The direction
                // mapping lives in the helper, so this loop stays direction-blind (UP-24).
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
                    // The pending attempt's own reason wins over the row's stored text (UP-29).
                    reason = fireReason ?? row!.Detail ?? string.Empty;
                }
                else if (hasFire)
                {
                    // No direction row was written (LG-16: nothing ran, so nothing to record), but an
                    // attempt is pending — it still has to say why (UP-29).
                    reason = fireReason ?? string.Empty;
                }

                // DL-23 (operator 11.11.2026, "why is postprocessing now reported 2x?"): the armed
                // postprocessing order has its OWN line on the page ("Postprocessing due <when>", UP-27),
                // so it must not be repeated here — the same moment stood twice, once as "Postprocessing
                // due 9:04 PM" and once as "Upl. Postproc.: schedule — next attempt Wed 9:04 PM".
                // UP-32 had given it the word "schedule" on this line; that turned a duplicate into a
                // duplicate with a nicer word. The schedule is the other line's job. What stays is the one
                // thing this line alone can say: a FAILED postprocessing run, whose cause would otherwise
                // vanish (UP-24).
                if (string.Equals(worker.Key, Jellyfin.Plugin.SubScribe.Registry.WorkerOffState.PostprocessWorkerKey, StringComparison.Ordinal)
                    && !isFailed)
                {
                    continue;
                }

                // UP-32: if BOTH pots are pending for the direction, the line names the second as well. Until now
                // it showed only the earlier one (SR-24) — the daily fire was thereby invisible, although it stood
                // in the file and the worker line carried it. The direction assignment lives in the helper,
                // so that this loop stays direction-blind (UP-24, DL-23).
                var zweites = SecondFireForWorker(coord, worker.Key);

                entries.Add(new
                {
                    name = worker.Name,
                    key = worker.Key,
                    reason,
                    due = hasFire
                        ? due.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
                        : string.Empty,
                    due2 = zweites.Iso,
                    due2Kind = zweites.Kind
                });
            }
        }
        catch
        {
            // The plugin may not be fully started (page requested during a restart) — the line then
            // simply carries no note; it must never fail the quota call itself.
        }

        return new { deferred = entries, notes = offEntries };
    }

    /// <summary>
    /// UP-32: the SECOND pending appointment of a direction — the one that <see cref="Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.TryDirectionFires"/>
    /// knows in addition. Empty when only one pot is pending or the worker is no direction. The
    /// direction assignment belongs here and not in the loop that runs over ALL workers (UP-24).
    /// </summary>
    /// <param name="coord">The schedule, or null during a restart.</param>
    /// <param name="workerKey">The key of the worker.</param>
    /// <returns>ISO time of the second appointment and its kind, otherwise two empty strings.</returns>
    private static (string Iso, string Kind) SecondFireForWorker(
        Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator? coord,
        string workerKey)
    {
        if (coord == null)
        {
            return (string.Empty, string.Empty);
        }

        bool? upload = null;
        if (string.Equals(workerKey, Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.DownloadWorkerKey, StringComparison.Ordinal))
        {
            upload = false;
        }
        else if (string.Equals(workerKey, Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.UploadWorkerKey, StringComparison.Ordinal))
        {
            upload = true;
        }

        if (!upload.HasValue
            || !coord.TryDirectionFires(upload.Value, out DateTime topfTag, out DateTime topfStunde)
            || topfTag == default
            || topfStunde == default)
        {
            return (string.Empty, string.Empty);
        }

        bool tagIstSpaeter = topfTag > topfStunde;
        DateTime spaeter = tagIstSpaeter ? topfTag : topfStunde;
        return (spaeter.ToString("O", System.Globalization.CultureInfo.InvariantCulture), tagIstSpaeter ? "daily" : "hourly");
    }

    /// <summary>
    /// SR-42 (operator instruction 02.12.2026: "Recovery fire (latest of the single daily recovery fires
    /// including jitter from ss, os, subdl)"): the ONE restart fire of the fetch, as the
    /// schedule keeps it — the collector keeps the latest of all pending appointments (SR-24),
    /// and every source brings its rolled extra along (30..300 min, SR-24). The bars show
    /// by contrast only what the source reports itself: its counter and its own deadline.
    /// </summary>
    /// <returns>The point in time in UTC, or null when no fire is pending.</returns>

    /// <summary>
    /// LG-17: what the status line says about directions and maintenance workers that do not run on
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

            // LG-17 (operator order 19.10.2026, "Upload Postprocessing off please replace completely with manual
            // setting"): the postprocessing has exactly ONE wording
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

            if (off(Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.LibraryIdsWorkerKey, config))
            {
                notes.Add("library ids off");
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
    /// SR-22 (operator order 29.11.2026: "We have a bar chart in the GUI there … must now
    /// SubDL plan: free, Opensubtitles plan: XXX"): the bars PER SOURCE.
    /// <para>
    /// The path is source-blind: the registry is built, every source is asked for its quota,
    /// and whoever keeps none says so itself ("this source keeps no quota"). Here stands no
    /// name of a source and no branching over a source key — a fifth source
    /// appears in the chart as soon as it sets <c>CanQuota</c> and answers its quota.
    /// </para>
    /// <para>
    /// Two rows per source: the fetches (<c>forDownload: true</c>) and the searches
    /// (<c>forDownload: false</c>). SubDL counts both, opensubtitles.com only the fetches and says so
    /// explicitly for the searches — a row that does not exist is therefore omitted and
    /// not filled with a zero. The plan stands on every row, because it belongs to the answer.
    /// </para>
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>One row per counter and source; empty as long as the registry does not stand.</returns>
    /// <summary>
    /// SR-42 (operator order 20.12.2026: „das einfach pro source pollen und dann einzeln
    /// zeichnen"): the rows of ONE source. The page asks source by source and draws each bar the
    /// moment its answer is there — before, one answer carried every source and the page waited
    /// for the slowest one before it drew anything.
    /// </summary>
    /// <param name="key">The source key as `GET /Plugins/SubdlSync/Sources` names it.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>JSON: { key, name, rows } — `rows` empty when the source keeps no quota.</returns>
    [Authorize]
    [HttpGet]
    public async Task<IActionResult> Source(string key, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return BadRequest(new { error = "missing-key" });
        }

        var rows = await QuotaRowsForSourceAsync(key, cancellationToken).ConfigureAwait(false);
        return Ok(new { key, name = QuelleName(key), cached = true, rows });
    }

    /// <summary>
    /// Every row of every source, in the page's order. Kept for callers of the old answer; the page
    /// itself no longer uses it (SR-42 — it polls <see cref="Source"/> per source instead).
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The rows of all sources.</returns>
    private async Task<System.Collections.Generic.List<object>> QuotaRowsAsync(CancellationToken ct)
    {
        var rows = new System.Collections.Generic.List<object>();
        foreach (var key in QuotaOrder())
        {
            rows.AddRange(await QuotaRowsForSourceAsync(key, ct).ConfigureAwait(false));
        }

        return rows;
    }

    // SR-30 (operator instruction 01.12.2026: "the qouta bars on gui status please also into
    // the order subsouce, subdl, os"): the bars follow the same order as cards, tabs and runs — the
    // operator's stored list, otherwise the seats. The order of the self-report is NOT authoritative
    // for that: it leads with SubDL, because that is where the account sits, and the bars would
    // thereby lag behind the page.
    // SR-42: wyzie.io stands BEFORE opensubtitles.com, exactly like its light on the page.
    private static System.Collections.Generic.List<string> QuotaOrder()
    {
        var plugin = Plugin.Instance;
        var reihe = Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder
            .DisplayKeys(plugin?.Configuration)
            .ToList();
        return reihe;
    }

    /// <summary>
    /// The rows of one source, read from that source itself and cached for five minutes.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The rows of the source (one per direction it keeps a quota for).</returns>
    private async Task<System.Collections.Generic.List<object>> QuotaRowsForSourceAsync(string key, CancellationToken ct)
    {
        lock (RowsLock)
        {
            if (_cachedRows.TryGetValue(key, out var hit) && hit.ExpiresUtc > DateTime.UtcNow)
            {
                return hit.Rows;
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

            foreach (var quelle in registry.Status.Where(q => string.Equals(q.Key, key, StringComparison.Ordinal)))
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
                        // SR-40: an error while reading is no statement about the quota — the
                        // row stays and names it. Before, the whole block of the source disappeared
                        // together with the exception.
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

                    // SR-40: only a source WITHOUT a quota gets no row. One that keeps one and just
                    // cannot read it at the moment keeps its row — otherwise a failed login
                    // (HTTP 503, measured 30.11.2026) takes the bar with it.
                    if (!antwort.KeepsQuota)
                    {
                        continue;
                    }

                    // SR-40: the row shows the truth of ITS pot. When the verdict belongs to the
                    // other pot, the answer carries the row's own numbers in `BarRow` — the run
                    // keeps reading the verdict above.
                    var reihe = antwort.BarRow ?? antwort;
                    rows.Add(new
                    {
                        key = quelle.Key,
                        name = quelle.Name,
                        // SR-40: a source without its own fetch quota names its row after the
                        // window of its rate ("requests (hour)"), not after a direction that does
                        // not exist there.
                        // SR-40: a real quota keeps its direction and gets the window
                        // behind it ("downloads (day)") — the earlier form put the window IN PLACE OF
                        // the direction, which at subdl.com would have turned "downloads" into "requests".
                        direction = antwort.Window is { Length: > 0 } fenster839
                            ? "requests (" + fenster839 + ")"
                            : (richtung ? "downloads" : "requests")
                                + (antwort.Period is { Length: > 0 } periode1045 ? " (" + periode1045 + ")" : string.Empty),
                        plan = antwort.Plan,
                        // SR-40: the row shows the truth of ITS pot. When the verdict belongs to
                        // the other pot, the answer carries the row's own numbers in `BarRow` —
                        // the run keeps reading the verdict above.
                        state = reihe.State.ToString(),
                        limit = reihe.Limit,
                        remaining = reihe.Remaining,
                        used = reihe.Limit > 0 && reihe.Remaining >= 0 ? reihe.Limit - reihe.Remaining : 0,
                        resetAtUtc = reihe.ResetAtUtc?.ToString("O"),
                        reason = reihe.Reason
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
            // The rows are an addition to the old answer — they must never let the quota itself
            // fail. What is missing is visibly missing: then no bar stands there.
            _logger.LogDebug("[Sub Scribe-Q] quota rows failed: {Msg}", ex.Message);
        }

        lock (RowsLock)
        {
            _cachedRows[key] = (DateTime.UtcNow.AddMinutes(5), rows);
        }

        return rows;
    }

    /// <summary>
    /// The display name of a source key, for the page's per-source answer.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <returns>The name the source carries in the status list, or the key itself.</returns>
    private static string QuelleName(string key)
    {
        try
        {
            var plugin = Plugin.Instance;
            if (plugin == null)
            {
                return key;
            }

            using var http = ScribeApiClient.NewHttpClient(TimeSpan.FromSeconds(5));
            var registry = Jellyfin.Plugin.SubScribe.Sources.SourceRegistry.BuildStatus(
                new Jellyfin.Plugin.SubScribe.Sources.SourceEngineContext(
                    http,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                    TimeProvider.System,
                    DataFolder: plugin.DataFolderPath),
                plugin.Configuration ?? new PluginConfiguration());
            foreach (var q in registry.Status)
            {
                if (string.Equals(q.Key, key, StringComparison.Ordinal))
                {
                    return q.Name;
                }
            }
        }
        catch (Exception)
        {
            // A name is decoration; the key is enough for the page.
        }

        return key;
    }

    // SR-22: the old answer (plan/search/fetches from SubDL) plus the rows of all sources. The old
    // fields stay unchanged, because the page already reads them and removing them would be its own
    // step — the new rows stand beside them.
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
    /// SR-30: the place of a source in the display order; what the order does not name
    /// stands at the back.
    /// </summary>
    /// <param name="reihe">The display order as keys.</param>
    /// <param name="key">The key of the source.</param>
    /// <returns>The place, or <see cref="int.MaxValue"/>.</returns>
    private static int Rang(System.Collections.Generic.List<string> reihe, string key)
    {
        int platz = reihe.FindIndex(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        return platz < 0 ? int.MaxValue : platz;
    }
}
