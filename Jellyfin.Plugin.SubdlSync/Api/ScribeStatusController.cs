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
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.SubScribe.Pipeline;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// (20.09.2026): live traffic-light status for SubDL/TMDB credentials,
/// API health and media-directory write access. Used by the plugin status tab.
/// </summary>
[ApiController]
[Route("Plugins/SubdlSync")]
public class ScribeStatusController : ControllerBase
{
    private readonly ILogger<ScribeStatusController> _logger;
    private readonly ILibraryManager _libraryManager;
    // TM-03: this one client serves two probes — the SubDL search probe (a SubDL call like any
    // other, see below) and the TMDb configuration probe at the bottom of this file — so both
    // identify the plugin. TMDb seeing it is intended; see ScribeApiClient.DefaultUserAgent.
    // TM-21: the probe really asks — it bypasses the shelf (TM-21) and pays the pacing for that,
    // like every other external request.
    private static readonly HttpClient _httpClient = BuildProbeClient();

    /// <summary>
    /// QA-11/RS-03: the status probe's client — its own pacing, its own handler, no shelf. The probe asks
    /// "is TMDb reachable", so it must really ask (TM-21) and pay the pacing for it (QA-11).
    /// </summary>
    /// <returns>The one client the status probes use.</returns>
    private static HttpClient BuildProbeClient()
    {
        var client = new HttpClient(new PacingHandler(new SocketsHttpHandler()))
        {
            Timeout = TimeSpan.FromSeconds(100)
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ScribeApiClient.DefaultUserAgent);
        return client;
    }

    public ScribeStatusController(
        ILogger<ScribeStatusController> logger,
        ILibraryManager libraryManager,
        MediaBrowser.Common.Configuration.IApplicationPaths applicationPaths)
    {
        _logger = logger;
        _libraryManager = libraryManager;
        // : the traffic light reads the fire from recovery-fires.json — the durable copy that survives a
        // restart. The coordinator's store hides expired appointments (ST-01)
        // and on 06.12.2026 left a yellow dot standing without a visible reason.
        _fireFile = Path.Combine(applicationPaths.ConfigurationDirectoryPath, "recovery-fires.json");
    }

    /// <summary>: the path of the durable fire copy.</summary>
    private readonly string _fireFile;

    /// <summary>
    /// : reads a direction's pending fire from recovery-fires.json.
    /// </summary>
    /// <param name="moveDirection">"download" or "upload".</param>
    /// <param name="bis">The appointment, if one stands.</param>
    /// <param name="reason">The reason token, if present.</param>
    /// <returns>True when a fire stands in the file.</returns>
    private bool TryReadFire(string moveDirection, out DateTime bis, out string? reason)
    {
        bis = default;
        reason = null;
        try
        {
            if (!System.IO.File.Exists(_fireFile))
            {
                return false;
            }

            using var doc = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(_fireFile));
            if (!doc.RootElement.TryGetProperty(moveDirection, out var time) || time.ValueKind != System.Text.Json.JsonValueKind.String)
            {
                return false;
            }

            string roh = time.GetString() ?? string.Empty;
            if (roh.Length == 0
                || !DateTime.TryParse(roh, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out DateTime readCounts))
            {
                return false;
            }

            bis = readCounts.ToUniversalTime();
            if (doc.RootElement.TryGetProperty(moveDirection + "Why", out var warum) && warum.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                reason = warum.GetString();
            }

            return true;
        }
        catch (Exception ex)
        {
            // An unreadable file is no reason to let the traffic light fail.
            _logger.LogDebug(ex, "[Sub Scribe] recovery-fires.json unreadable — lamps fall back to their rows ().");
            return false;
        }
    }

    /// <summary>
    /// Get a traffic-light status overview.
    /// </summary>
    /// <returns>Status object with subdl, tmdb and directory entries.</returns>
    [Authorize]
    [HttpGet("Status")]
    public async Task<IActionResult> GetStatus(CancellationToken ct, [FromQuery] string? only = null)
    {
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var plugin = Plugin.Instance;

        // LG-20 (operator instruction 18.12.2026: "draw the lamps as soon as they are there please"): one source per
        // call. Before, the whole response waited for the slowest — tvst takes 40 s (SR-47), and
        // the whole block stood on "Checking…" that long (measured 40.3 s on 18.12.2026).
        if (!string.IsNullOrWhiteSpace(only))
        {
            return await GetSingleStatusAsync(cfg, plugin, only!.Trim(), ct).ConfigureAwait(false);
        }

        // SR-13 (operator decision 24.11.2026: "That could also be brought into the maintenance/status
        // engine."): The page no longer builds source clients or reads credentials
        // from the plugin configuration. It asks each source for its self-report and only
        // paints tiles — which lights a source sets is decided by the source.
        // SR-47 (operator decision 15.12.2026: "Ok" on the finding that one sluggish tvst paints seven
        // lights red): the sources are asked IN PARALLEL, each with its own time limit.
        // Before, a foreach ran over ONE HttpClient with a 15 s timeout, and the
        // `catch (OperationCanceledException) { throw; }` tore down the whole
        // response when one source was slow — HTTP 500, and the page painted all eight lights red ("Status probe failed").
        // Measured on 15.12.2026: tvsubtitles.net needed 11.9 s for the start page; three fetches
        // took 20.1 / 16.5 / 16.3 s, the third answered 500. Now a sluggish source costs
        // exactly its own light.
        var lichter = new System.Collections.Concurrent.ConcurrentDictionary<string, ApiStatusDto>(StringComparer.OrdinalIgnoreCase);
        using (var statusHttp = ScribeApiClient.NewHttpClient(Timeout.InfiniteTimeSpan))
        {
            var registry = Jellyfin.Plugin.SubScribe.Sources.SourceRegistry.BuildStatus(
                new Jellyfin.Plugin.SubScribe.Sources.SourceEngineContext(
                    statusHttp,
                    _logger,
                    TimeProvider.System,
                    DataFolder: plugin?.DataFolderPath),
                cfg);

            var abfragen = registry.Status.Select(async source =>
            {
                using var eigenes = CancellationTokenSource.CreateLinkedTokenSource(ct);
                eigenes.CancelAfter(source.StatusTimeout); // SR-47: every lamp gets its own limit
                try
                {
                    return (
                        SourceInfo: source,
                        answerValue: (Jellyfin.Plugin.SubScribe.Sources.SourceStatusAnswer?)await source.StatusAsync(eigenes.Token).ConfigureAwait(false),
                        ErrorMessage: (string?)null);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // The caller cancelled — that stays a cancellation, not a source error.
                    throw;
                }
                catch (Exception ex)
                {
                    return (
                        SourceInfo: source,
                        answerValue: (Jellyfin.Plugin.SubScribe.Sources.SourceStatusAnswer?)null,
                        ErrorMessage: (string?)(ex is OperationCanceledException ? "timeout after " + (int)source.StatusTimeout.TotalSeconds + " s" : Short(ex.Message)));
                }
            }).ToList();

            foreach (var (source, response, error) in await Task.WhenAll(abfragen).ConfigureAwait(false))
            {
                if (response == null)
                {
                    lichter[source.Key] = new ApiStatusDto
                    {
                        Label = source.Key,
                        Configured = true,
                        Light = "red",
                        RateLimited = false,
                        Message = error ?? "no answer"
                    };
                    continue;
                }

                foreach (var licht in response.Lights)
                {
                    lichter[licht.Key] = Licht(licht);
                }
            }
        }

        ApiStatusDto Kachel(string key, string ersatz) =>
            lichter.TryGetValue(key, out var dto)
                ? dto
                : new ApiStatusDto
                {
                    Label = ersatz,
                    Light = "red",
                    Configured = false,
                    Message = "no answer",
                };

        var result = new StatusDto
        {
            Subdl = Kachel("subdl", "SubDL.com API"),
            SubdlLogin = Kachel("subdlLogin", "SubDL.com Login"),
            Tmdb = await CheckTmdbAsync(cfg, ct).ConfigureAwait(false),
            Tvst = Kachel("tvst", "tvst (tvsubtitles.net)"),
            Mst = Kachel("mst", "mst (moviesubtitles.org)"),

            // The fourth source reports for itself (OsStatus) — the same tile shape, no probe of its own in
            // this controller. SR-28: it keeps TWO rows like subdl.com (address and login); both
            // have to get through here, otherwise the second is missing from the response and the page shows "—".
            Os = Kachel("os", "OpenSubtitles.com API"),
            OsLogin = Kachel("osLogin", "OpenSubtitles.com Login"),

            // The fifth source reports for itself (SubsourceStatus) — one tile, because it keeps an account
            // via its key and has nothing else to say.
            Subsource = Kachel("subsource", "subsource.net API"),

            // The sixth source has neither account nor key: its tile is the reachability
            // of the site.
            Subf2m = Kachel("subf2m", "subf2m.co site"),

            // SR-29: addic7ed.com sits right below subf2m.co in the row (SR-30). It has neither
            // account nor key on the search path; the tile is the reachability of the site.
            Addic7ed = Kachel("addic7ed", "addic7ed (addic7ed.com)"),

            // wyzie.io has a key and a quota: its tile is the reachability of the key (GET /usage is
            // free on every key).
            Wyzie = Kachel("wyzie", "wyzie.io API"),

            // yts-subs.com has neither account nor key: its tile is the reachability of the site.
            Yts = Kachel("yts", "yts-subs.com site"),
            Directories = CheckDirectories(cfg),
            Timestamp = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
        };
        return Ok(result);
    }

    /// <summary>
    /// LG-20: the lamps as a stream — every row goes out as soon as its source has answered.
    /// <para>
    /// The browser allows six connections per host; eight individual calls (seven lamps and the
    /// directories) therefore arrived in two waves. A stream needs one connection, and the
    /// order of the rows is the order of the answers.
    /// </para>
    /// </summary>
    /// <param name="ct">The caller's cancellation.</param>
    /// <returns>One JSON row per lamp, at the end <c>{"done":true}</c>.</returns>
    [Authorize]
    [HttpGet("Status/Stream")]
    public async Task GetStatusStream(CancellationToken ct)
    {
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var plugin = Plugin.Instance;

        Response.ContentType = "application/x-ndjson";
        Response.Headers["Cache-Control"] = "no-store";

        var optionen = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);

        async Task ZeileAsync(object content)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(content, optionen) + "\n");
            await Response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
            await Response.Body.FlushAsync(ct).ConfigureAwait(false);
        }

        // The directories hang on no source — they go out immediately.
        await ZeileAsync(new { key = "directories", directories = CheckDirectories(cfg) }).ConfigureAwait(false);

        using (var statusHttp = ScribeApiClient.NewHttpClient(System.Threading.Timeout.InfiniteTimeSpan))
        {
            var registry = Jellyfin.Plugin.SubScribe.Sources.SourceRegistry.BuildStatus(
                new Jellyfin.Plugin.SubScribe.Sources.SourceEngineContext(
                    statusHttp,
                    _logger,
                    TimeProvider.System,
                    DataFolder: plugin?.DataFolderPath),
                cfg);

            var laeufe = new List<Task<(string Key, Dictionary<string, ApiStatusDto> Lichter)>>();

            laeufe.Add(Task.Run(async () =>
            {
                var lichter = new Dictionary<string, ApiStatusDto>(StringComparer.OrdinalIgnoreCase)
                {
                    ["tmdb"] = await CheckTmdbAsync(cfg, ct).ConfigureAwait(false),
                };
                return ("tmdb", lichter);
            }, ct));

            foreach (var source in registry.Status)
            {
                var ein = source;
                laeufe.Add(Task.Run(async () =>
                {
                    using var eigenes = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    eigenes.CancelAfter(ein.StatusTimeout);
                    try
                    {
                        var response = await ein.StatusAsync(eigenes.Token).ConfigureAwait(false);
                        var lichter = new Dictionary<string, ApiStatusDto>(StringComparer.OrdinalIgnoreCase);
                        foreach (var licht in response.Lights)
                        {
                            lichter[licht.Key] = Licht(licht);
                        }

                        return (ein.Key, lichter);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        return (ein.Key, new Dictionary<string, ApiStatusDto>(StringComparer.OrdinalIgnoreCase)
                        {
                            [ein.Key] = new ApiStatusDto
                            {
                                Label = ein.Key,
                                Configured = true,
                                Light = "red",
                                RateLimited = false,
                                Message = ex is OperationCanceledException
                                    ? "timeout after " + (int)ein.StatusTimeout.TotalSeconds + " s"
                                    : Short(ex.Message),
                            },
                        });
                    }
                }, ct));
            }

            while (laeufe.Count > 0)
            {
                var fertig = await Task.WhenAny(laeufe).ConfigureAwait(false);
                laeufe.Remove(fertig);
                var (_, lichter) = await fertig.ConfigureAwait(false);
                foreach (var kv in lichter)
                {
                    await ZeileAsync(new { key = kv.Key, light = kv.Value }).ConfigureAwait(false);
                }
            }
        }

        await ZeileAsync(new { done = true }).ConfigureAwait(false);
    }

    /// <summary>
    /// LG-20: one source per call — the page paints every row as soon as its answer is there.
    /// </summary>
    /// <param name="cfg">The configuration.</param>
    /// <param name="plugin">The plugin instance (data folder).</param>
    /// <param name="key">The source (<c>subdl</c>, <c>tvst</c>, …), <c>tmdb</c> or <c>directories</c>.</param>
    /// <param name="ct">The caller's cancellation.</param>
    /// <returns>Only the lights of this one source, or its directory list.</returns>
    private async Task<IActionResult> GetSingleStatusAsync(PluginConfiguration cfg, Plugin? plugin, string key, CancellationToken ct)
    {
        if (string.Equals(key, "directories", StringComparison.OrdinalIgnoreCase))
        {
            return Ok(new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["directories"] = CheckDirectories(cfg),
            });
        }

        if (string.Equals(key, "tmdb", StringComparison.OrdinalIgnoreCase))
        {
            return Ok(new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["tmdb"] = await CheckTmdbAsync(cfg, ct).ConfigureAwait(false),
            });
        }

        var responses = new Dictionary<string, ApiStatusDto>(StringComparer.OrdinalIgnoreCase);
        using (var statusHttp = ScribeApiClient.NewHttpClient(System.Threading.Timeout.InfiniteTimeSpan))
        {
            var registry = Jellyfin.Plugin.SubScribe.Sources.SourceRegistry.BuildStatus(
                new Jellyfin.Plugin.SubScribe.Sources.SourceEngineContext(
                    statusHttp,
                    _logger,
                    TimeProvider.System,
                    DataFolder: plugin?.DataFolderPath),
                cfg);

            // LG-20: the lamp is named differently from the source (lamp "tvst", source "tvsubtitles").
            // Without this translation the single call answered 404 and the page painted exactly
            // those rows red that take longest (measured 18.12.2026 on 12.4.2.215).
            var sourceKeys = key;
            if (string.Equals(key, "tvst", StringComparison.OrdinalIgnoreCase)) { sourceKeys = "tvsubtitles"; }
            if (string.Equals(key, "mst", StringComparison.OrdinalIgnoreCase)) { sourceKeys = "moviesubtitles"; }

            var source = registry.Status.FirstOrDefault(q => string.Equals(q.Key, sourceKeys, StringComparison.OrdinalIgnoreCase));
            if (source == null)
            {
                return NotFound(new { error = "unknown lamp '" + key + "'" });
            }

            using var eigenes = CancellationTokenSource.CreateLinkedTokenSource(ct);
            eigenes.CancelAfter(source.StatusTimeout);
            try
            {
                var response = await source.StatusAsync(eigenes.Token).ConfigureAwait(false);
                foreach (var licht in response.Lights)
                {
                    responses[licht.Key] = Licht(licht);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                responses[key] = new ApiStatusDto
                {
                    Label = key,
                    Configured = true,
                    Light = "red",
                    RateLimited = false,
                    Message = ex is OperationCanceledException
                        ? "timeout after " + (int)source.StatusTimeout.TotalSeconds + " s"
                        : Short(ex.Message),
                };
            }
        }

        return Ok(responses);
    }

    /// <summary>
    /// SR-43: a traffic light from a source's self-report — in one place, so that the
    /// full call and the single call (LG-20) deliver the same shape.
    /// </summary>
    /// <param name="licht">The source's light.</param>
    /// <returns>The page's tile.</returns>
    private static ApiStatusDto Licht(Jellyfin.Plugin.SubScribe.Sources.SourceStatusLight licht) => new()
    {
        // SR-43 (operator correction 01.12.2026: "please do not omit com net org api"): the
        // label stays COMPLETE — address and " API" belong to the source's name.
        Label = licht.Label,
        Configured = licht.Configured,
        Light = licht.Health switch
        {
            Jellyfin.Plugin.SubScribe.Sources.SourceHealth.Good => "green",
            Jellyfin.Plugin.SubScribe.Sources.SourceHealth.Warn => "yellow",
            _ => "red",
        },
        RateLimited = licht.Health == Jellyfin.Plugin.SubScribe.Sources.SourceHealth.Warn,
        Message = Short(licht.Message),
    };

    /// <summary>
    /// Reads the cumulative GUI counters from the database.
    /// <para>
    /// Kept out of <c>getPluginConfiguration</c> on purpose: the counters live in the data file now
    /// (25.09.2026), so the GUI must ask the database, not the configuration.
    /// </para>
    /// </summary>
    /// <returns>Uploaded/downloaded totals and the period start.</returns>
    [Authorize]
    [HttpGet("Stats")]
    public IActionResult GetStats()
    {
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            return StatusCode(503, new { error = "Plugin instance not available" });
        }

        var row = plugin.GetStatusStats();

        // UP-33 (operator order 06.12.2026, verbatim: "i want the statistics to become live, e.g.
        // being updated every page intervall"): the stored counters get the state of the
        // RUNNING run added. `AddStatusCounters` only writes at the end of a run — without this addition
        // the statistics jumped in one go instead of working along. Counting happens only while the run
        // is running: after the end its numbers already stand in the row, a second addition would be
        // double.
        var runFetch = Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Get(upload: false);
        var runSubmission = Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Get(upload: true);
        long runningFetch = runFetch.Running ? 1 : 0;
        long runningSubmission = runSubmission.Running ? 1 : 0;

        // LG-03: the quality counters ride along with the volume counters.
        return Ok(new
        {
            Uploaded = row.Uploaded + (runningSubmission * runSubmission.Uploaded),
            Downloaded = row.Downloaded + (runningFetch * runFetch.Downloaded),
            // SR-34: files/subs — the live running run already carries its sub count.
            DownloadedSubs = row.DownloadedSubs + (runningFetch * runFetch.DownloadedSubs),
            RejectedDownload = row.RejectedDownload + (runningFetch * runFetch.RejectedDownload),
            // SR-26: the sum alone left the question "what were the two?" open — here the
            // reasons stand alongside. Read from the row; a running run only enters its reasons at the end.
            RejectedDownloadByReason = RejectedReasonMap(row.RejectedReasons),
            RejectedUpload = row.RejectedUpload + (runningSubmission * runSubmission.RejectedUpload),
            FittedToAudio = row.FittedToAudio + (runningFetch * runFetch.FittedToAudio),
            FittedToSubtitle = row.FittedToSubtitle + (runningFetch * runFetch.FittedToSubtitle), // UP-51
            BrokenReported = row.BrokenReported, // DL-16
            SeasonPacksUploaded = row.SeasonPacksUploaded + (runningSubmission * runSubmission.SeasonPacksUploaded), // CF-17
            SeasonPacksDownloaded = row.SeasonPacksDownloaded + (runningFetch * runFetch.SeasonPacksDownloaded), // CF-17
            SeasonPackSubs = row.SeasonPackSubs + (runningFetch * runFetch.SeasonPackSubs), // SR-34
            SeasonPackSubsUploaded = row.SeasonPackSubsUploaded + (runningSubmission * runSubmission.SeasonPackSubsUploaded), // LG-05
            UploadedSubs = row.UploadedSubs + (runningSubmission * runSubmission.UploadedSubs), //
            LanguageCodesAllocated = row.LanguageCodesAllocated,
            SinceUtc = row.SinceUtc?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            Updated = row.Updated.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
        });
    }

    /// <summary>
    /// UP-33 (operator order 06.12.2026, verbatim: "I want the upload and download run in jellyfin,
    /// the bar, run the correct percentage. Ie current seeding in upload and download as a ratio of the
    /// total queue"): the live state of both directions — completed items against the whole queue.
    /// <para>
    /// What is read is a state, not an event: the page may ask at any time, and a call that comes
    /// in the middle of a run gets the state of that moment.
    /// </para>
    /// </summary>
    /// <returns>One entry per direction with count, percentage and phase.</returns>
    [Authorize]
    [HttpGet("RunProgress")]
    public IActionResult GetRunProgress()
    {
        return Ok(new
        {
            download = ShapeRun(Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Get(upload: false)),
            upload = ShapeRun(Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Get(upload: true))
        });
    }

    /// <summary>UP-33: a snapshot for the page.</summary>
    /// <param name="stand">The state of one direction.</param>
    /// <returns>The state as a flat object with percentage and text.</returns>
    private static object ShapeRun(Jellyfin.Plugin.SubScribe.Registry.LiveRunSnapshot stand)
    {
        return new
        {
            running = stand.Running,
            total = stand.Total,
            // UP-33: the size of the queue stays visible, even when the advance run of the
            // season packs is currently counting against its own quantity.
            queueTotal = stand.QueueTotal,
            done = stand.Done,
            percent = stand.Percent,
            phase = stand.Phase,
            text = stand.Text(),
            // UP-33: the same state that the statistics add — visible, so that a run that
            // finds nothing does not look like a run without numbers.
            downloaded = stand.Downloaded,
            uploaded = stand.Uploaded,
            rejectedDownload = stand.RejectedDownload,
            rejectedUpload = stand.RejectedUpload,
            startedUtc = stand.StartedUtc == DateTime.MinValue ? string.Empty : stand.StartedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            updatedUtc = stand.UpdatedUtc == DateTime.MinValue ? string.Empty : stand.UpdatedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
        };
    }

    /// <summary>
    /// The last run of every worker, read from the DATA FILE.
    /// <para>
    /// The postprocessing status used to be static in-memory state, so it read "never run" after every
    /// Jellyfin restart even when the task had run minutes earlier (measured 30.09.2026). This endpoint
    /// answers from the stored rows instead, which survive a restart, and reports every known worker —
    /// including ones that have never run, so the section is complete from the first page load.
    /// </para>
    /// </summary>
    /// <returns>One entry per worker with its last run.</returns>
    /// <summary>UP-25: true when this row describes a run that is in flight right now.</summary>
    /// <summary>
    /// UP-33: the outcome of a worker for the moment it is asked. A direction that is working
    /// now answers "run", whatever the stored row says — the two displays then read from one source.
    /// </summary>
    /// <param name="id">The worker key.</param>
    /// <param name="stored">The stored outcome of the last finished run.</param>
    /// <param name="download">The live download run.</param>
    /// <param name="upload">The live upload run.</param>
    /// <returns>"run" while that direction works, otherwise the stored value.</returns>
    private static string LiveOutcome(string id, string stored, Registry.LiveRunSnapshot download, Registry.LiveRunSnapshot upload)
    {
        if (string.Equals(id, Registry.WorkerRunRegistry.DownloadWorkerKey, StringComparison.Ordinal) && download.Running)
        {
            return Registry.WorkerRunRegistry.Outcome.Running;
        }

        if (string.Equals(id, Registry.WorkerRunRegistry.UploadWorkerKey, StringComparison.Ordinal) && upload.Running)
        {
            return Registry.WorkerRunRegistry.Outcome.Running;
        }

        return stored;
    }

    /// <summary>
    /// UP-33: the line beside the lamp while the direction works — the progress text of that run.
    /// Without it the row would read "run" and still carry the reason of the last finished run.
    /// </summary>
    /// <param name="id">The worker key.</param>
    /// <param name="stored">The stored detail.</param>
    /// <param name="download">The live download run.</param>
    /// <param name="upload">The live upload run.</param>
    /// <returns>The live text while that direction works, otherwise the stored text.</returns>
    private static string LiveDetail(string id, string stored, Registry.LiveRunSnapshot download, Registry.LiveRunSnapshot upload)
    {
        if (string.Equals(id, Registry.WorkerRunRegistry.DownloadWorkerKey, StringComparison.Ordinal) && download.Running)
        {
            return download.Text();
        }

        if (string.Equals(id, Registry.WorkerRunRegistry.UploadWorkerKey, StringComparison.Ordinal) && upload.Running)
        {
            return upload.Text();
        }

        return stored;
    }

    private static bool IsLive(Data.WorkerRunEntity row)
        => string.Equals(row.Outcome, Registry.WorkerRunRegistry.Outcome.Running, StringComparison.Ordinal);

    /// <summary>
    /// UP-25: the dry flag of the run that is in flight for this worker, from live configuration.
    /// Falls back to the stored flag for every worker that has no dry mode of its own.
    /// </summary>
    private static bool LiveDryFlag(Data.WorkerRunEntity row)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg == null)
        {
            return row.DryRun;
        }

        if (string.Equals(row.Id, Registry.WorkerRunRegistry.UploadWorkerKey, StringComparison.Ordinal))
        {
            return cfg.DryRun;
        }

        if (string.Equals(row.Id, Registry.WorkerRunRegistry.DownloadWorkerKey, StringComparison.Ordinal))
        {
            return cfg.DownloadDryRun;
        }

        return row.DryRun;
    }

    /// <summary>
    /// RS-11-Nachtrag 7 (operator instruction 29.12.2026): compute the retry counters for a single
    /// FireNext row. Respaced rows read the slot's reschedule count from the coordinator; day/hour
    /// rows read the recovery-fire counter; everything else reports 0/0 (empty Retry cell).
    /// </summary>
    /// <param name="coord">The scheduler coordinator.</param>
    /// <param name="direction">The row direction.</param>
    /// <param name="kind">The row kind.</param>
    /// <param name="respaced">Whether the row was moved by lock spacing.</param>
    /// <returns>(_retryCount, _retryLimit).</returns>
    private static (int RetryCount, int RetryLimit) ComputeRetryCounts(
        Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator coord,
        string direction,
        string kind,
        bool respaced)
    {
        if (respaced)
        {
            string slot = kind switch
            {
                "database" => "refresh",
                "oshash" => "oshash",
                "postprocess" => "postprocess",
                "refetch" => "refetch",
                _ => direction == "upload" ? "upload" : "download"
            };
            return (coord.GetRescheduleCount(slot), Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.RescheduleAttemptLimit);
        }

        if (string.Equals(kind, "day", StringComparison.Ordinal))
        {
            bool upload = string.Equals(direction, "upload", StringComparison.Ordinal);
            var (day, _) = coord.FireCounts(upload);
            return (day, Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.DayFireCap(upload));
        }

        if (string.Equals(kind, "hour", StringComparison.Ordinal))
        {
            bool upload = string.Equals(direction, "upload", StringComparison.Ordinal);
            var (_, hour) = coord.FireCounts(upload);
            return (hour, Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.HourFireCap(upload));
        }

        return (0, 0);
    }

    [Authorize]
    [HttpGet("WorkerRuns")]
    public IActionResult GetWorkerRuns()
    {
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            return StatusCode(503, new { error = "Plugin instance not available" });
        }

        var cfg = plugin.Configuration;

        var rows = plugin.WorkerRuns.List();

        // LG-17/LG-18 (user decision 03.10.2026): a worker whose deferred fire is still pending is
        // painted YELLOW, whichever worker it is — not just the two directions. A fire exists only
        // because a run could not do its work (quota, run lock, a restart mid-run), so the stored row
        // describes the past while the fire describes what is still owed.
        //
        // Measured on prod 03.10.2026: the download hit its daily limit at 06:08 leaving 384 of 412
        // queued items due and armed its fire for 04:37 the next day, then ran normally at 10:30 and
        // 13:50 — its last row read ok, the lamp went green, and the backlog was still waiting.
        //
        // Read from the coordinator rather than the stored row: the fire is live state, the row is a
        // record. Keys are the worker keys, so every worker can hold one.
        //  (operator instruction 06.12.2026, verbatim: "Only the lamp. From recovery-fires.json"):
        // The fire comes from the durable copy, not from the coordinator's store. The
        // store hides expired appointments (ST-01), the file does not — it says whether something
        // is pending, even when the appointment has passed and nobody has picked it up. Without a fire the
        // state of the run applies.
        var pendingFires = new System.Collections.Generic.Dictionary<string, DateTime>(StringComparer.Ordinal);
        if (TryReadFire("download", out DateTime feuerDownload, out _))
        {
            pendingFires[Registry.WorkerRunRegistry.DownloadWorkerKey] = feuerDownload;
        }

        if (TryReadFire("upload", out DateTime feuerUpload, out _))
        {
            pendingFires[Registry.WorkerRunRegistry.UploadWorkerKey] = feuerUpload;
        }

        // LG-17 (operator order 19.10.2026): the off state is NOT painted onto the lamps, and this
        // endpoint does not carry it either — it rides on the deferral status line, which the quota
        // answer feeds (ScribeQuotaService.LocalRateLimitState → `local.off`). The outcome, the detail and
        // a pending fire here stay exactly as they are, so a run never disappears behind a switch.
        // UP-27 (operator order 02.11.2026, "write a log line under the workers when a
        // postprocessing is due. Line is dropped when started"): the armed moment is reported on its
        // OWN field. It deliberately does NOT ride on the worker row: every finished upload run arms it,
        // so the row would sit on yellow "defer" permanently and the light would stop meaning anything.
        // LG-18 (operator instruction 19.11.2026): the deferred cycle has no worker row on
        // which its report could hang — hence its own fields, as with postprocessing (UP-27).
        DateTime? cycleDue = null;
        string? cycleWhy = null;
        int cycleAttempt = 0;
        int cycleAttemptLimit = 0;
        try
        {
            var coordCycle = Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.Instance;
            if (coordCycle != null)
            {
                var (dueCycle, whyCycle, attemptsCycle) = coordCycle.GetCycleDeferral();
                cycleDue = dueCycle;
                cycleWhy = whyCycle;
                cycleAttempt = attemptsCycle;
                cycleAttemptLimit = Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.RescheduleAttemptLimit;
            }
        }
        catch
        {
            // Plugin not fully started — no line then.
        }

        DateTime? postprocessDue = null;
        try
        {
            postprocessDue = Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.Instance?
                .GetUploadPostprocessDue();
        }
        catch
        {
            // Plugin not fully started — no line then, the workers keep their own colours.
        }

        // UP-27: the postprocessing keeps its own line, so its worker row must NOT be repainted as
        // "defer" — every upload run arms the order, and a permanently yellow light says nothing.
        var workerFires = new System.Collections.Generic.Dictionary<string, DateTime>(pendingFires, StringComparer.Ordinal);
        workerFires.Remove("SubDLPostprocessTask");

        // UP-33 (operator 21.12.2026, verbatim: "both should reflect what is happening right now"):
        // while a direction works, its lamp IS the live state. The stored row is written when the run
        // ends — and a deferral can be stored while the queue is still being worked through — so the
        // page showed "defer" beside a moving bar on 21.12. The live progress is the truth for the
        // moment; the row stays the truth for a finished run.
        var liveDownload = Registry.LiveRunProgress.Get(upload: false);
        var liveUpload = Registry.LiveRunProgress.Get(upload: true);

        // SR-42 (operator instruction 02.12.2026, verbatim: "The recovery fire belongs only in the workers
        // line and only when it is due. Nobody gave the order to write that in there"): the
        // restart belongs to the workers list, not in the quota box. Only a
        // PENDING fire is reported — GetPendingFires already omits expired appointments (ST-01), and the
        // fetch is the direction in question (ss, os, subdl).
        DateTime? recoveryFire = null;
        if (workerFires.TryGetValue(
                Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.DownloadWorkerKey,
                out var recoveryDue))
        {
            recoveryFire = recoveryDue;
        }

        // RS-11: the recovery-fire counters of both directions — how many fires ran since the
        // last regular run (on arrival, manual, refetch) and the configured cap of each pot.
        int fireDayDownload = 0, fireHourDownload = 0, fireDayUpload = 0, fireHourUpload = 0;
        int fireDayDownloadMax = Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.DefaultFireCap;
        int fireHourDownloadMax = fireDayDownloadMax;
        int fireDayUploadMax = fireDayDownloadMax;
        int fireHourUploadMax = fireDayDownloadMax;
        try
        {
            var coordFires = Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.Instance;
            if (coordFires != null)
            {
                (fireDayDownload, fireHourDownload) = coordFires.FireCounts(upload: false);
                (fireDayUpload, fireHourUpload) = coordFires.FireCounts(upload: true);
                fireDayDownloadMax = Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.DayFireCap(upload: false);
                fireHourDownloadMax = Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.HourFireCap(upload: false);
                fireDayUploadMax = Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.DayFireCap(upload: true);
                fireHourUploadMax = Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.HourFireCap(upload: true);
            }
        }
        catch
        {
            // Plugin not fully started — the line then reads 0 of 6.
        }

        // RS-11: pending recovery fires by direction and pot — what the coordinator still has to fire.
        int pendingDownloadDay = 0, pendingDownloadHour = 0, pendingUploadDay = 0, pendingUploadHour = 0;
        DateTime pendingDownloadDayUtc = default, pendingDownloadHourUtc = default;
        DateTime pendingUploadDayUtc = default, pendingUploadHourUtc = default;
        try
        {
            var coordPending = Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.Instance;
            if (coordPending != null)
            {
                if (coordPending.TryDirectionFires(upload: false, out pendingDownloadDayUtc, out pendingDownloadHourUtc))
                {
                    pendingDownloadDay = pendingDownloadDayUtc != default ? 1 : 0;
                    pendingDownloadHour = pendingDownloadHourUtc != default ? 1 : 0;
                }

                if (coordPending.TryDirectionFires(upload: true, out pendingUploadDayUtc, out pendingUploadHourUtc))
                {
                    pendingUploadDay = pendingUploadDayUtc != default ? 1 : 0;
                    pendingUploadHour = pendingUploadHourUtc != default ? 1 : 0;
                }
            }
        }
        catch
        {
            // Plugin not fully started — the line reads all pending 0.
        }

        // RS-11-Nachtrag: the on-arrival debounce of the dispatcher is itself a pending fire.
        DateTime? arrivalDown = null;
        DateTime? arrivalUp = null;
        try
        {
            var arrival = Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeEventDispatcher.Instance?.GetArrivalFire() ?? (false, false, (DateTime?)null);
            if (arrival.Download && arrival.Due.HasValue)
            {
                arrivalDown = arrival.Due.Value;
            }

            if (arrival.Upload && arrival.Due.HasValue)
            {
                arrivalUp = arrival.Due.Value;
            }
        }
        catch
        {
            // Plugin not fully started — no arrival fire then.
        }

        var arrivalDownText = arrivalDown?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) ?? "-";
        var arrivalUpText = arrivalUp?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) ?? "-";

        // RS-11-Nachtrag 5 (operator 29.12.2026): Kind stays the real type (day/hour/database/
        // oshash/postprocess/refetch); a bool Respaced says that the appointment was shifted due to
        // lock-spacing. Day/hour carry the token "respaced" (lock-busy/rate-limit respacing),
        // the maintenance slots carry "lockbusy", and the refetch anchor from GetCycleDeferral is the
        // deferred cycle anchor.
        var fireNextItems = new System.Collections.Generic.List<(string Direction, string Kind, bool Respaced, System.DateTime At, int RetryCount, int RetryLimit)>();
        try
        {
            var coordNext = Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.Instance;
            if (coordNext != null)
            {
                if (coordNext.TryDirectionFires(upload: false, out var dlDay, out var dlHour))
                {
                    if (dlDay != default)
                    {
                        var dlDayWhy = coordNext.GetPendingFireWhy(upload: false, isHour: false);
                        var dlDayRespaced = string.Equals(dlDayWhy, "respaced", StringComparison.Ordinal);
                        var dlDayRetry = ComputeRetryCounts(coordNext, "download", "day", dlDayRespaced);
                        fireNextItems.Add(("download", "day", dlDayRespaced, dlDay, dlDayRetry.RetryCount, dlDayRetry.RetryLimit));
                    }

                    if (dlHour != default)
                    {
                        var dlHourWhy = coordNext.GetPendingFireWhy(upload: false, isHour: true);
                        var dlHourRespaced = string.Equals(dlHourWhy, "respaced", StringComparison.Ordinal);
                        var dlHourRetry = ComputeRetryCounts(coordNext, "download", "hour", dlHourRespaced);
                        fireNextItems.Add(("download", "hour", dlHourRespaced, dlHour, dlHourRetry.RetryCount, dlHourRetry.RetryLimit));
                    }
                }

                if (coordNext.TryDirectionFires(upload: true, out var ulDay, out var ulHour))
                {
                    if (ulDay != default)
                    {
                        var ulDayWhy = coordNext.GetPendingFireWhy(upload: true, isHour: false);
                        var ulDayRespaced = string.Equals(ulDayWhy, "respaced", StringComparison.Ordinal);
                        var ulDayRetry = ComputeRetryCounts(coordNext, "upload", "day", ulDayRespaced);
                        fireNextItems.Add(("upload", "day", ulDayRespaced, ulDay, ulDayRetry.RetryCount, ulDayRetry.RetryLimit));
                    }

                    if (ulHour != default)
                    {
                        var ulHourWhy = coordNext.GetPendingFireWhy(upload: true, isHour: true);
                        var ulHourRespaced = string.Equals(ulHourWhy, "respaced", StringComparison.Ordinal);
                        var ulHourRetry = ComputeRetryCounts(coordNext, "upload", "hour", ulHourRespaced);
                        fireNextItems.Add(("upload", "hour", ulHourRespaced, ulHour, ulHourRetry.RetryCount, ulHourRetry.RetryLimit));
                    }
                }

                // RS-11-Nachtrag 6 (operator instruction 29.12.2026): refetch follows the direction
                // switches. Both on → both; only download → download; only upload → upload; neither →
                // the refetch row is omitted entirely, unless the library id correction worker is
                // enabled, in which case the cycle still runs and the row shows a seed cycle without
                // a direction pipeline.
                string? refetchDirection = cfg.AnyDownloadEnabled && cfg.AnyUploadEnabled ? "both"
                    : cfg.AnyDownloadEnabled ? "download"
                    : cfg.AnyUploadEnabled ? "upload"
                    : cfg.CorrectLibraryIdsEnabled ? "both"
                    : null;

                // RS-11-Nachtrag 2: the regular refetch anchor (from the configured interval).
                var refetchFire = coordNext.GetNextRefetchFire();
                if (refetchDirection != null && refetchFire.HasValue)
                {
                    var refetchRetry = ComputeRetryCounts(coordNext, refetchDirection, "refetch", false);
                    fireNextItems.Add((refetchDirection, "refetch", false, refetchFire.Value, refetchRetry.RetryCount, refetchRetry.RetryLimit));
                    if (cfg.CorrectLibraryIdsEnabled)
                    {
                        fireNextItems.Add((refetchDirection, "ids", false, refetchFire.Value, 0, 0));
                    }
                }

                // RS-11-Nachtrag 3: database refresh, OSHash refresh and upload postprocessing
                // are part of the unified next-fire list. The postprocessing only appears when upload
                // is enabled and an armed moment exists.
                var dbFire = coordNext.GetNextDatabaseRefreshFire();
                if (dbFire.HasValue)
                {
                    var dbWhy = coordNext.GetMaintenanceFireWhy("refresh");
                    var dbRespaced = string.Equals(dbWhy, "lockbusy", StringComparison.Ordinal);
                    var dbRetry = ComputeRetryCounts(coordNext, "both", "database", dbRespaced);
                    fireNextItems.Add(("both", "database", dbRespaced, dbFire.Value, dbRetry.RetryCount, dbRetry.RetryLimit));
                }

                var oshashFire = coordNext.GetNextOshashRefreshFire();
                if (oshashFire.HasValue)
                {
                    var oshashWhy = coordNext.GetMaintenanceFireWhy("oshash");
                    var oshashRespaced = string.Equals(oshashWhy, "lockbusy", StringComparison.Ordinal);
                    var oshashRetry = ComputeRetryCounts(coordNext, "both", "oshash", oshashRespaced);
                    fireNextItems.Add(("both", "oshash", oshashRespaced, oshashFire.Value, oshashRetry.RetryCount, oshashRetry.RetryLimit));
                }

                var ppFire = coordNext.GetUploadPostprocessDue();
                if (ppFire.HasValue
                    && Jellyfin.Plugin.SubScribe.Sources.SourceRegistry.MainSearchUploadOn(cfg))
                {
                    var ppWhy = coordNext.GetMaintenanceFireWhy("postprocess");
                    var ppRespaced = string.Equals(ppWhy, "lockbusy", StringComparison.Ordinal);
                    var ppRetry = ComputeRetryCounts(coordNext, "upload", "postprocess", ppRespaced);
                    fireNextItems.Add(("upload", "postprocess", ppRespaced, ppFire.Value, ppRetry.RetryCount, ppRetry.RetryLimit));
                }

                // LG-18/RS-11-Nachtrag 5: the deferred cycle anchor is the refetch anchor pushed
                // back by the lock — report it as refetch with Respaced=true.
                var cycleDeferral = coordNext.GetCycleDeferral();
                if (refetchDirection != null && cycleDeferral.DueUtc.HasValue)
                {
                    var cycleRetry = ComputeRetryCounts(coordNext, refetchDirection, "refetch", true);
                    fireNextItems.Add((refetchDirection, "refetch", true, cycleDeferral.DueUtc.Value, cycleRetry.RetryCount, cycleRetry.RetryLimit));
                    if (cfg.CorrectLibraryIdsEnabled)
                    {
                        fireNextItems.Add((refetchDirection, "ids", true, cycleDeferral.DueUtc.Value, 0, 0));
                    }
                }
            }
        }
        catch
        {
            // Plugin not fully started — the list stays empty.
        }

        if (arrivalDown.HasValue)
        {
            fireNextItems.Add(("download", "arrival", false, arrivalDown.Value, 0, 0));
        }

        if (arrivalUp.HasValue)
        {
            fireNextItems.Add(("upload", "arrival", false, arrivalUp.Value, 0, 0));
        }

        fireNextItems.Sort((a, b) => a.At.CompareTo(b.At));
        var fireNextDebug = fireNextItems.Count == 0
            ? "next []"
            : "next [" + string.Join(", ", fireNextItems.Select(x => $"{x.Direction} {x.Kind}{(x.Respaced ? " (respaced)" : "")} {x.At:yyyy-MM-dd HH:mm}Z")) + "]";

        // RS-11: one debug line with everything the worker line calculated. No warning/info.
        _logger.LogDebug(
            "[Sub Scribe] recovery fires: counts download {DD}/{DH} upload {UD}/{UH}, "
            + "caps download {DDC}/{DHC} upload {UDC}/{UHC}, "
            + "pending download day {PDT} hour {PDH}, upload day {PUT} hour {PUH}, "
            + "arrival download {ADT} upload {AUT} "
            + "{FireNextDebug} "
            + "-> FirePending {FPDD}/{FPDH}/{FPUD}/{FPUH} (RS-11).",
            fireDayDownload, fireHourDownload, fireDayUpload, fireHourUpload,
            fireDayDownloadMax, fireHourDownloadMax, fireDayUploadMax, fireHourUploadMax,
            pendingDownloadDayUtc == default ? "-" : pendingDownloadDayUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            pendingDownloadHourUtc == default ? "-" : pendingDownloadHourUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            pendingUploadDayUtc == default ? "-" : pendingUploadDayUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            pendingUploadHourUtc == default ? "-" : pendingUploadHourUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            arrivalDownText,
            arrivalUpText,
            fireNextDebug,
            pendingDownloadDay, pendingDownloadHour, pendingUploadDay, pendingUploadHour);

        return Ok(new
        {
            PostprocessDue = postprocessDue?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            // SR-42: empty as long as nothing is due — the page then writes no row.
            RecoveryFire = recoveryFire?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            // RS-11: "x of y" of both pots and directions for the workers line.
            FireCounts = new
            {
                DownloadDay = fireDayDownload,
                DownloadHour = fireHourDownload,
                DownloadDayMax = fireDayDownloadMax,
                DownloadHourMax = fireHourDownloadMax,
                UploadDay = fireDayUpload,
                UploadHour = fireHourUpload,
                UploadDayMax = fireDayUploadMax,
                UploadHourMax = fireHourUploadMax
            },
            // RS-11: which pots are still pending, shown in the worker line.
            FirePending = new
            {
                DownloadDay = pendingDownloadDay,
                DownloadHour = pendingDownloadHour,
                UploadDay = pendingUploadDay,
                UploadHour = pendingUploadHour
            },
            // RS-11-Nachtrag: the on-arrival debounce fire, per direction, shown in the worker line.
            FireArrival = new
            {
                Download = arrivalDown?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                Upload = arrivalUp?.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
            },
            // RS-11-Nachtrag 5: the unified next-fire list with ISO-8601 UTC stamps and a Respaced flag.
            // Empty directions are omitted by the page, not by the endpoint.
            // RS-11-Nachtrag 7 (operator instruction 29.12.2026): RetryCount is the already-consumed
            // counter (0 = none); RetryLimit is 16 for respaced rows or the configured fire cap for
            // day/hour rows (0 = no counter). The page computes the displayed x as min(count + 1, limit).
            FireNext = fireNextItems.Select(x => new
            {
                x.Direction,
                x.Kind,
                x.Respaced,
                At = x.At.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                x.RetryCount,
                x.RetryLimit
            }).ToList(),
            CycleDue = cycleDue?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            CycleWhy = cycleWhy,
            CycleAttempt = cycleAttempt,
            CycleAttemptLimit = cycleAttemptLimit,
            Workers = rows.Select(r => new
            {
                r.Id,
                r.Name,
                Started = r.Started?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                Ended = r.Ended?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                Outcome = LiveOutcome(r.Id, r.Outcome, liveDownload, liveUpload),
                Detail = LiveDetail(r.Id, r.Detail, liveDownload, liveUpload),
                // UP-25 (operator order 02.11.2026): while a worker runs, the dry flag is the LIVE one.
                // The stored row is written when the run ENDS ("run" can also be written by the wait cap
                // of a cycle that is still working), so reading the row alone left "run" without the
                // marker exactly when the operator was watching. The live configuration is the truth
                // during a run; the stored flag stays the truth for a finished one.
                DryRun = IsLive(r) ? LiveDryFlag(r) : r.DryRun,
                // LG-18: per worker, plus the moment the fire is due so the page can name it.
                Deferred = workerFires.ContainsKey(r.Id),
                DeferUntil = workerFires.TryGetValue(r.Id, out var due)
                    ? due.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
                    : null
            }),
            Timestamp = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
        });
    }

    /// <summary>
    /// Zeroes the cumulative GUI counters and restarts the period ("Reset statistics").
    /// </summary>
    /// <param name="confirm">Must be exactly "true".</param>
    /// <returns>The zeroed counters.</returns>
    [Authorize(Policy = "RequiresElevation")]
    [HttpPost("StatsReset")]
    public IActionResult ResetStats([FromQuery] string confirm = "")
    {
        if (!string.Equals(confirm, "true", StringComparison.OrdinalIgnoreCase))
        {
            return Ok(new { ok = false, error = "confirmation-missing" });
        }

        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            return StatusCode(503, new { ok = false, error = "plugin not initialized" });
        }

        var row = plugin.ResetStatusStats();
        LogUtil.Normal(_logger, "[Sub Scribe] statistics reset: counters zeroed, period restarted.");

        // LG-03/TM-05: the response is fed straight back into the renderer by the GUI
        // (window.subdlRenderStats(res)), so it must carry the SAME fields the Stats GET
        // returns. Returning only the volume counters left the quality line reading
        // "undefined typed by file name, undefined TMDb year-filter misses…" right after a
        // reset — the CF-12 class of bug, one endpoint over.
        return Ok(new
        {
            ok = true,
            Uploaded = row.Uploaded,
            Downloaded = row.Downloaded,
            SeasonPacksUploaded = row.SeasonPacksUploaded, // CF-17
            SeasonPacksDownloaded = row.SeasonPacksDownloaded, // CF-17
            DownloadedSubs = row.DownloadedSubs, // SR-34: files/subs
            SeasonPackSubs = row.SeasonPackSubs, // SR-34: files/subs
            SeasonPackSubsUploaded = row.SeasonPackSubsUploaded, // LG-05: files/subs (upload)
            UploadedSubs = row.UploadedSubs, // : files/subs (upload)
            RejectedDownload = row.RejectedDownload,
            RejectedDownloadByReason = RejectedReasonMap(row.RejectedReasons), // SR-26
            RejectedUpload = row.RejectedUpload,
            FittedToAudio = row.FittedToAudio,
            FittedToSubtitle = row.FittedToSubtitle, // UP-51
            BrokenReported = row.BrokenReported, // DL-16
            LanguageCodesAllocated = row.LanguageCodesAllocated,
            SinceUtc = row.SinceUtc?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            Updated = row.Updated.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
        });
    }

    /// <summary>
    /// SR-26: reads the stored reject breakdown. A broken or missing value reads as an empty map —
    /// the statistics must not fail because one column cannot be parsed.
    /// </summary>
    /// <param name="gespeichert">The stored JSON.</param>
    /// <returns>Reason → count, empty when nothing was recorded.</returns>
    private static IReadOnlyDictionary<string, int> RejectedReasonMap(string? storedValue)
    {
        if (string.IsNullOrWhiteSpace(storedValue))
        {
            return new Dictionary<string, int>();
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(storedValue)
                ?? new Dictionary<string, int>();
        }
        catch (System.Text.Json.JsonException)
        {
            return new Dictionary<string, int>();
        }
    }

    private async Task<ApiStatusDto> CheckTmdbAsync(PluginConfiguration cfg, CancellationToken ct)
    {
        var dto = new ApiStatusDto { Label = "TMDb API", Configured = !string.IsNullOrWhiteSpace(cfg.TmdbApiKey) };
        if (!dto.Configured)
        {
            // REQUIRED, not optional (user decision 25.09.2026): id resolution is
            // TMDB-authoritative and series are skipped entirely without a key, so a
            // missing key is a defect the user must see as red — not a yellow
            // "optional, fine to leave empty" hint.
            dto.Light = "red";
            dto.Message = "Not configured — REQUIRED: series are skipped without it (films still upload)";
            return dto;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            // TM-21: this request DELIBERATELY bypasses the shelf. It is not a question for
            // information but the question "is TMDb reachable right now" — a probe answered from the shelf
            // would be green for days, even when the key has long been invalid. The separate
            // HttpClient thus stays right here; it is the only place that skips the shelf.
            var url = $"https://api.themoviedb.org/3/configuration?api_key={WebUtility.UrlEncode(cfg.TmdbApiKey)}";
            using var resp = await _httpClient.GetAsync(url, cts.Token).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                dto.Light = "red";
                dto.Message = "API key invalid (HTTP 401)";
            }
            else if ((int)resp.StatusCode == 429)
            {
                dto.Light = "yellow";
                dto.Message = "Rate limited (HTTP 429)";
                dto.RateLimited = true;
            }
            else if (resp.IsSuccessStatusCode)
            {
                dto.Light = "green";
                dto.Message = "reachable";
            }
            else
            {
                dto.Light = "red";
                dto.Message = $"API returned HTTP {(int)resp.StatusCode}";
            }
        }
        catch (Exception ex)
        {
            dto.Light = "red";
            dto.Message = Short(ex.Message);
        }

        return dto;
    }

    private List<DirectoryStatusDto> CheckDirectories(PluginConfiguration cfg)
    {
        var result = new List<DirectoryStatusDto>();
        if (_libraryManager == null)
        {
            return result;
        }

        var scope = LibraryScope.Create(_libraryManager, cfg.SelectedLibraries, _logger);
        if (scope.IsEmpty)
        {
            return result;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = _libraryManager.GetVirtualFolders();
        foreach (var folder in folders)
        {
            // CF-01 (26.09.2026, user decision): the report is about the
            // SELECTION, never about the walk scope. A nested selection's items
            // do live in the outer library (RT-03) and the walk must keep
            // enumerating it — but listing that outer library here showed a
            // directory the user never picked (/media/films next to the
            // selected /media/films/Testing), which reads as "all of this is
            // scanned". A status row therefore names what was selected.
            if (!scope.IsSelectedName(folder.Name))
            {
                continue;
            }

            foreach (var loc in folder.Locations)
            {
                if (!seen.Add(loc))
                {
                    continue;
                }

                var dto = new DirectoryStatusDto
                {
                    LibraryName = folder.Name,
                    Path = loc,
                    Exists = Directory.Exists(loc),
                    Writable = false
                };

                if (!dto.Exists)
                {
                    dto.Light = "red";
                    dto.Message = "Directory does not exist";
                }
                else
                {
                    try
                    {
                        var probe = Path.Combine(loc, ".subdl-write-probe");
                        System.IO.File.WriteAllBytes(probe, new byte[] { 0x70 });
                        System.IO.File.Delete(probe);
                        dto.Writable = true;
                        dto.Light = "green";
                        dto.Message = "Writable";
                    }
                    catch (Exception ex)
                    {
                        dto.Light = "red";
                        dto.Message = $"Not writable: {ex.Message}";
                    }
                }

                result.Add(dto);
            }
        }

        return result;
    }

    /// <summary>DTO returned by /Plugins/SubdlSync/Status.</summary>
    public class StatusDto
    {
        public ApiStatusDto Subdl { get; set; } = new();
        public ApiStatusDto SubdlLogin { get; set; } = new();
        public ApiStatusDto Tmdb { get; set; } = new();

        /// <summary>
        /// Operator order 16.11.2026: the tvst family has two addresses and each is probed on its
        /// own — one can answer while the other does not. The SubDL quota bars above are SubDL's
        /// allowance, not theirs; the labels say so.
        /// </summary>
        public ApiStatusDto Tvst { get; set; } = new();

        /// <summary>See <see cref="Tvst"/>: the film address of the same family.</summary>
        public ApiStatusDto Mst { get; set; } = new();

        /// <summary>
        /// The fourth source (opensubtitles.com). Its self-report names quota and reachability;
        /// the tile carries both, because the page only paints what the source says.
        /// </summary>
        public ApiStatusDto Os { get; set; } = new();

        /// <summary>Gets or sets the login row of the fourth source (SR-28, like <c>SubdlLogin</c>).</summary>
        public ApiStatusDto OsLogin { get; set; } = new();

        /// <summary>
        /// The fifth source (subsource.net). It keeps ONE light: its key — an account whose
        /// quota could fill a second row is unknown to its API.
        /// </summary>
        public ApiStatusDto Subsource { get; set; } = new();

        /// <summary>
        /// The sixth source (subf2m.co). It keeps ONE light — the site is readable without access,
        /// so the tile shows whether it answers at all.
        /// </summary>
        public ApiStatusDto Subf2m { get; set; } = new();

        /// <summary>
        /// addic7ed.com (SR-29). It keeps ONE light — the site is asked for its start page; the
        /// source has no account and no key on the search path.
        /// </summary>
        public ApiStatusDto Addic7ed { get; set; } = new();

        /// <summary>
        /// The seventh source (wyzie.io). It keeps ONE light — the cheapest question is
        /// <c>GET /usage</c>, which is free on every key and answers 401 for a wrong one.
        /// </summary>
        public ApiStatusDto Wyzie { get; set; } = new();

        /// <summary>
        /// The eighth source (yts-subs.com). It keeps ONE light — the site is asked for its home
        /// page, there is no account and no key.
        /// </summary>
        public ApiStatusDto Yts { get; set; } = new();
        public List<DirectoryStatusDto> Directories { get; set; } = new();
        public string Timestamp { get; set; } = string.Empty;
    }

    /// <summary>Traffic-light status for a single API.</summary>
    public class ApiStatusDto
    {
        public string Label { get; set; } = string.Empty;
        public string Light { get; set; } = "red";
        public bool Configured { get; set; }
        public bool RateLimited { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>Traffic-light status for a single library directory.</summary>
    public class DirectoryStatusDto
    {
        public string LibraryName { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public bool Exists { get; set; }
        public bool Writable { get; set; }
        public string Light { get; set; } = "red";
        public string Message { get; set; } = string.Empty;
    }
        // SR-43 (operator instruction 01.12.2026: "cut the lamp texts so short that everything fits in one phone line
        // inclucive system messages like the ssl connect...."): a system message is a state,
        // not a stack trace. Known cases get one word, everything else is truncated; the full text
        // still stands in the log, where one needs it.
    private static string Short(string? text)
        {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "—";
        }

        string t = text.Trim();
        if (t.Contains("SSL", StringComparison.OrdinalIgnoreCase)
            || t.Contains("TLS", StringComparison.OrdinalIgnoreCase)
            || t.Contains("certificate", StringComparison.OrdinalIgnoreCase))
        {
            return "TLS error";
        }

        if (t.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || t.Contains("timeout", StringComparison.OrdinalIgnoreCase))
        {
            return "timeout";
        }

        if (t.Contains("Name or service not known", StringComparison.OrdinalIgnoreCase)
            || t.Contains("No such host", StringComparison.OrdinalIgnoreCase)
            || t.Contains("resolve", StringComparison.OrdinalIgnoreCase))
        {
            return "DNS error";
        }

        if (t.Contains("Connection refused", StringComparison.OrdinalIgnoreCase))
        {
            return "refused";
        }

        return t.Length <= 24 ? t : t[..23].TrimEnd(' ', '.', ',') + "…";
        }

}
