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
    // F-M343: this one client serves two probes — the SubDL search probe (a SubDL call like any
    // other, see below) and the TMDb configuration probe at the bottom of this file — so both
    // identify the plugin. TMDb seeing it is intended; see ScribeApiClient.DefaultUserAgent.
    // F-M783: die Probe fragt wirklich — sie geht an der Ablage vorbei (F-M779) und zahlt dafuer den Takt,
    // wie jede andere externe Anfrage auch.
    private static readonly HttpClient _httpClient = BuildProbeClient();

    /// <summary>
    /// F-M783: der Client der Statusprobe — eigener Takt, eigener Handler, kein Regal. Die Probe fragt
    /// "ist TMDb erreichbar", also muss sie wirklich fragen (F-M779) und dafuer den Takt zahlen (F-M547).
    /// </summary>
    /// <returns>The one client the status probes use.</returns>
    private static HttpClient BuildProbeClient()
    {
        var client = new HttpClient(new PacingHandler(new SocketsHttpHandler(), tmdbSlot: true))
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
        // F-M914: die Ampel liest das Feuer aus recovery-fires.json — der dauerhaften Kopie, die einen
        // Neustart ueberlebt. Der Speicher des Koordinators blendet abgelaufene Termine aus (F-M368)
        // und liess am 06.12.2026 einen gelben Punkt ohne sichtbaren Grund stehen.
        _fireFile = Path.Combine(applicationPaths.ConfigurationDirectoryPath, "recovery-fires.json");
    }

    /// <summary>F-M914: der Pfad der dauerhaften Feuerkopie.</summary>
    private readonly string _fireFile;

    /// <summary>
    /// F-M914: liest das anstehende Feuer einer Richtung aus recovery-fires.json.
    /// </summary>
    /// <param name="richtung">"download" oder "upload".</param>
    /// <param name="bis">Der Termin, falls eines steht.</param>
    /// <param name="grund">Der Grund-Token, falls vorhanden.</param>
    /// <returns>True, wenn ein Feuer in der Datei steht.</returns>
    private bool TryReadFire(string richtung, out DateTime bis, out string? grund)
    {
        bis = default;
        grund = null;
        try
        {
            if (!System.IO.File.Exists(_fireFile))
            {
                return false;
            }

            using var doc = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(_fireFile));
            if (!doc.RootElement.TryGetProperty(richtung, out var zeit) || zeit.ValueKind != System.Text.Json.JsonValueKind.String)
            {
                return false;
            }

            string roh = zeit.GetString() ?? string.Empty;
            if (roh.Length == 0
                || !DateTime.TryParse(roh, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out DateTime gelesen))
            {
                return false;
            }

            bis = gelesen.ToUniversalTime();
            if (doc.RootElement.TryGetProperty(richtung + "Why", out var warum) && warum.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                grund = warum.GetString();
            }

            return true;
        }
        catch (Exception ex)
        {
            // Eine unlesbare Datei ist kein Grund, die Ampel scheitern zu lassen.
            _logger.LogDebug(ex, "[Sub Scribe] recovery-fires.json unreadable — lamps fall back to their rows (F-M914).");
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

        // F-M1098 (Betreiberanweisung 18.12.2026: "Ampeln zeichnen sobald da bitte"): eine Quelle je
        // Aufruf. Vorher wartete die ganze Antwort auf die langsamste — tvst hat 40 s (F-M1063), und
        // so lange stand der ganze Block auf "Checking…" (gemessen 40,3 s am 18.12.2026).
        if (!string.IsNullOrWhiteSpace(only))
        {
            return await GetSingleStatusAsync(cfg, plugin, only!.Trim(), ct).ConfigureAwait(false);
        }

        // F-M730 (Betreiber-Entscheidung 24.11.2026: „Auch das könnte man in die maintenance/status
        // engine einbringen."): Die Seite baut keine Quellen-Clients mehr und liest keine Zugangsdaten
        // aus der Plugin-Konfiguration. Sie fragt jede Quelle nach ihrer Selbstauskunft und malt nur
        // noch Kacheln — welche Lichter eine Quelle setzt, entscheidet die Quelle.
        // F-M1041 (Betreiberentscheidung 15.12.2026: „Ok" auf den Befund, dass ein lahmes tvst sieben
        // Lichter rot faerbt): die Quellen werden PARALLEL gefragt, jede mit eigenem Zeitlimit.
        // Vorher lief ein foreach ueber EINEN HttpClient mit 15 s Timeout, und der
        // `catch (OperationCanceledException) { throw; }` riss bei einer langsamen Quelle die ganze
        // Antwort mit — HTTP 500, und die Seite malte alle acht Lichter rot („Status probe failed").
        // Gemessen am 15.12.2026: tvsubtitles.net brauchte 11,9 s fuer die Startseite; drei Abrufe
        // dauerten 20,1 / 16,5 / 16,3 s, der dritte antwortete 500. Jetzt kostet eine lahme Quelle
        // genau ihr eigenes Licht.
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

            var abfragen = registry.Status.Select(async quelle =>
            {
                using var eigenes = CancellationTokenSource.CreateLinkedTokenSource(ct);
                eigenes.CancelAfter(quelle.StatusTimeout); // F-M1063: jede Ampel ihr eigenes Limit
                try
                {
                    return (
                        Quelle: quelle,
                        Antwort: (Jellyfin.Plugin.SubScribe.Sources.SourceStatusAnswer?)await quelle.StatusAsync(eigenes.Token).ConfigureAwait(false),
                        Fehler: (string?)null);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Der Aufrufer hat abgebrochen — das bleibt ein Abbruch, kein Quellenfehler.
                    throw;
                }
                catch (Exception ex)
                {
                    return (
                        Quelle: quelle,
                        Antwort: (Jellyfin.Plugin.SubScribe.Sources.SourceStatusAnswer?)null,
                        Fehler: (string?)(ex is OperationCanceledException ? "Zeitueberschreitung nach " + (int)quelle.StatusTimeout.TotalSeconds + " s" : Kurz(ex.Message)));
                }
            }).ToList();

            foreach (var (quelle, antwort, fehler) in await Task.WhenAll(abfragen).ConfigureAwait(false))
            {
                if (antwort == null)
                {
                    lichter[quelle.Key] = new ApiStatusDto
                    {
                        Label = quelle.Key,
                        Configured = true,
                        Light = "red",
                        RateLimited = false,
                        Message = fehler ?? "keine Antwort"
                    };
                    continue;
                }

                foreach (var licht in antwort.Lights)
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

            // Die vierte Quelle meldet sich selbst (OsStatus) — dieselbe Kachelform, keine eigene Probe in
            // diesem Controller. F-M820: sie führt ZWEI Zeilen wie subdl.com (Adresse und Anmeldung); beide
            // müssen hier durch, sonst fehlt die zweite in der Antwort und die Seite zeigt „—".
            Os = Kachel("os", "OpenSubtitles.com API"),
            OsLogin = Kachel("osLogin", "OpenSubtitles.com Login"),

            // Die fünfte Quelle meldet sich selbst (SubsourceStatus) — eine Kachel, weil sie ein Konto
            // über ihren Schlüssel führt und sonst nichts zu sagen hat.
            Subsource = Kachel("subsource", "subsource.net API"),

            // Die sechste Quelle hat weder Konto noch Schlüssel: ihre Kachel ist die Erreichbarkeit
            // der Seite.
            Subf2m = Kachel("subf2m", "subf2m.co Seite"),
            Directories = CheckDirectories(cfg),
            Timestamp = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
        };
        return Ok(result);
    }

    /// <summary>
    /// F-M1099: die Ampeln als Strom — jede Zeile geht raus, sobald ihre Quelle geantwortet hat.
    /// <para>
    /// Der Browser laesst sechs Verbindungen je Host zu; acht Einzelabrufe (sieben Ampeln und die
    /// Verzeichnisse) kamen deshalb in zwei Wellen an. Ein Strom braucht eine Verbindung, und die
    /// Reihenfolge der Zeilen ist die Reihenfolge der Antworten.
    /// </para>
    /// </summary>
    /// <param name="ct">Der Abbruch des Aufrufers.</param>
    /// <returns>Eine Zeile JSON je Ampel, am Ende <c>{"done":true}</c>.</returns>
    [Authorize]
    [HttpGet("Status/Stream")]
    public async Task GetStatusStream(CancellationToken ct)
    {
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var plugin = Plugin.Instance;

        Response.ContentType = "application/x-ndjson";
        Response.Headers["Cache-Control"] = "no-store";

        var optionen = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);

        async Task ZeileAsync(object inhalt)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(inhalt, optionen) + "\n");
            await Response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
            await Response.Body.FlushAsync(ct).ConfigureAwait(false);
        }

        // Die Verzeichnisse haengen an keiner Quelle — sie gehen sofort raus.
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

            foreach (var quelle in registry.Status)
            {
                var ein = quelle;
                laeufe.Add(Task.Run(async () =>
                {
                    using var eigenes = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    eigenes.CancelAfter(ein.StatusTimeout);
                    try
                    {
                        var antwort = await ein.StatusAsync(eigenes.Token).ConfigureAwait(false);
                        var lichter = new Dictionary<string, ApiStatusDto>(StringComparer.OrdinalIgnoreCase);
                        foreach (var licht in antwort.Lights)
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
                                    ? "Zeitueberschreitung nach " + (int)ein.StatusTimeout.TotalSeconds + " s"
                                    : Kurz(ex.Message),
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
    /// F-M1098: eine Quelle je Aufruf — die Seite malt jede Zeile, sobald ihre Antwort da ist.
    /// </summary>
    /// <param name="cfg">Die Konfiguration.</param>
    /// <param name="plugin">Die Plugin-Instanz (Datenordner).</param>
    /// <param name="key">Die Quelle (<c>subdl</c>, <c>tvst</c>, …), <c>tmdb</c> oder <c>directories</c>.</param>
    /// <param name="ct">Der Abbruch des Aufrufers.</param>
    /// <returns>Nur die Lichter dieser einen Quelle beziehungsweise ihre Verzeichnisliste.</returns>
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

        var antworten = new Dictionary<string, ApiStatusDto>(StringComparer.OrdinalIgnoreCase);
        using (var statusHttp = ScribeApiClient.NewHttpClient(System.Threading.Timeout.InfiniteTimeSpan))
        {
            var registry = Jellyfin.Plugin.SubScribe.Sources.SourceRegistry.BuildStatus(
                new Jellyfin.Plugin.SubScribe.Sources.SourceEngineContext(
                    statusHttp,
                    _logger,
                    TimeProvider.System,
                    DataFolder: plugin?.DataFolderPath),
                cfg);

            // F-M1098: die Lampe heisst anders als die Quelle (Lampe "tvst", Quelle "tvsubtitles").
            // Ohne diese Uebersetzung antwortete der Einzelabruf mit 404 und die Seite malte genau
            // die Zeilen rot, die am laengsten brauchen (gemessen 18.12.2026 an 12.4.2.215).
            var quellenSchluessel = key;
            if (string.Equals(key, "tvst", StringComparison.OrdinalIgnoreCase)) { quellenSchluessel = "tvsubtitles"; }
            if (string.Equals(key, "mst", StringComparison.OrdinalIgnoreCase)) { quellenSchluessel = "moviesubtitles"; }

            var quelle = registry.Status.FirstOrDefault(q => string.Equals(q.Key, quellenSchluessel, StringComparison.OrdinalIgnoreCase));
            if (quelle == null)
            {
                return NotFound(new { error = "unknown lamp '" + key + "'" });
            }

            using var eigenes = CancellationTokenSource.CreateLinkedTokenSource(ct);
            eigenes.CancelAfter(quelle.StatusTimeout);
            try
            {
                var antwort = await quelle.StatusAsync(eigenes.Token).ConfigureAwait(false);
                foreach (var licht in antwort.Lights)
                {
                    antworten[licht.Key] = Licht(licht);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                antworten[key] = new ApiStatusDto
                {
                    Label = key,
                    Configured = true,
                    Light = "red",
                    RateLimited = false,
                    Message = ex is OperationCanceledException
                        ? "Zeitueberschreitung nach " + (int)quelle.StatusTimeout.TotalSeconds + " s"
                        : Kurz(ex.Message),
                };
            }
        }

        return Ok(antworten);
    }

    /// <summary>
    /// F-M851: eine Ampel aus der Selbstauskunft einer Quelle — an einer Stelle, damit der
    /// Gesamtaufruf und der Einzelaufruf (F-M1098) dieselbe Form liefern.
    /// </summary>
    /// <param name="licht">Das Licht der Quelle.</param>
    /// <returns>Die Kachel der Seite.</returns>
    private static ApiStatusDto Licht(Jellyfin.Plugin.SubScribe.Sources.SourceStatusLight licht) => new()
    {
        // F-M851 (Betreiberkorrektur 01.12.2026: "Com net org api bitte nocht entfallen lassen"): die
        // Beschriftung bleibt VOLLSTAENDIG — Adresse und " API" gehoeren zum Namen der Quelle.
        Label = licht.Label,
        Configured = licht.Configured,
        Light = licht.Health switch
        {
            Jellyfin.Plugin.SubScribe.Sources.SourceHealth.Good => "green",
            Jellyfin.Plugin.SubScribe.Sources.SourceHealth.Warn => "yellow",
            _ => "red",
        },
        RateLimited = licht.Health == Jellyfin.Plugin.SubScribe.Sources.SourceHealth.Warn,
        Message = Kurz(licht.Message),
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

        // F-M920 (Betreiber-Auftrag 06.12.2026, wörtlich: „i want the statistics to become live, e.g.
        // being updated every page intervall"): die gespeicherten Zähler bekommen den Stand des
        // LAUFENDEN Laufs dazu. `AddStatusCounters` schreibt erst am Laufende — ohne diesen Zusatz
        // sprang die Statistik in einem Rutsch, statt mitzuarbeiten. Gezählt wird nur, solange der Lauf
        // läuft: nach dem Laufende stehen seine Zahlen schon in der Zeile, ein zweiter Zuschlag wäre
        // doppelt.
        var laufAbruf = Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Get(upload: false);
        var laufAbgabe = Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Get(upload: true);
        long laufendAbruf = laufAbruf.Running ? 1 : 0;
        long laufendAbgabe = laufAbgabe.Running ? 1 : 0;

        // F-M218: the quality counters ride along with the volume counters.
        return Ok(new
        {
            Uploaded = row.Uploaded + (laufendAbgabe * laufAbgabe.Uploaded),
            Downloaded = row.Downloaded + (laufendAbruf * laufAbruf.Downloaded),
            // F-M980: files/subs — der live laufende Lauf traegt seine Sub-Zahl schon mit.
            DownloadedSubs = row.DownloadedSubs + (laufendAbruf * laufAbruf.DownloadedSubs),
            RejectedDownload = row.RejectedDownload + (laufendAbruf * laufAbruf.RejectedDownload),
            // F-M939: die Summe allein ließ die Frage „was waren die zwei?" offen — hier stehen die
            // Gründe daneben. Gelesen aus der Zeile; ein laufender Lauf trägt seine Gründe erst am Ende ein.
            RejectedDownloadByReason = RejectedReasonMap(row.RejectedReasons),
            RejectedUpload = row.RejectedUpload + (laufendAbgabe * laufAbgabe.RejectedUpload),
            FittedToAudio = row.FittedToAudio + (laufendAbruf * laufAbruf.FittedToAudio),
            FittedToSubtitle = row.FittedToSubtitle + (laufendAbruf * laufAbruf.FittedToSubtitle), // F-M928
            BrokenReported = row.BrokenReported, // F-M455
            SeasonPacksUploaded = row.SeasonPacksUploaded + (laufendAbgabe * laufAbgabe.SeasonPacksUploaded), // F-M759
            SeasonPacksDownloaded = row.SeasonPacksDownloaded + (laufendAbruf * laufAbruf.SeasonPacksDownloaded), // F-M759
            SeasonPackSubs = row.SeasonPackSubs + (laufendAbruf * laufAbruf.SeasonPackSubs), // F-M980
            SeasonPackSubsUploaded = row.SeasonPackSubsUploaded + (laufendAbgabe * laufAbgabe.SeasonPackSubsUploaded), // F-M985
            UploadedSubs = row.UploadedSubs + (laufendAbgabe * laufAbgabe.UploadedSubs), // F-M999
            LanguageCodesAllocated = row.LanguageCodesAllocated,
            SinceUtc = row.SinceUtc?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            Updated = row.Updated.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
        });
    }

    /// <summary>
    /// F-M919 (Betreiber-Auftrag 06.12.2026, wörtlich: „I want the upload and download run in jellyfin,
    /// the bar, run the correct percentage. Ie current seeding in upload and download as a ratio of the
    /// total queue"): der Live-Stand beider Richtungen — erledigte Punkte gegen die ganze Warteschlange.
    /// <para>
    /// Gelesen wird ein Zustand, kein Ereignis: die Seite darf jederzeit fragen, und ein Aufruf, der
    /// mitten im Lauf kommt, bekommt den Stand dieses Augenblicks.
    /// </para>
    /// </summary>
    /// <returns>Ein Eintrag je Richtung mit Anzahl, Prozent und Phase.</returns>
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

    /// <summary>F-M919: eine Momentaufnahme für die Seite.</summary>
    /// <param name="stand">Der Stand einer Richtung.</param>
    /// <returns>Der Stand als flaches Objekt mit Prozentwert und Text.</returns>
    private static object ShapeRun(Jellyfin.Plugin.SubScribe.Registry.LiveRunSnapshot stand)
    {
        return new
        {
            running = stand.Running,
            total = stand.Total,
            // F-M922: die Größe der Warteschlange bleibt sichtbar, auch wenn der Vorlauf der
            // Staffel-Packs gerade gegen seine eigene Menge zählt.
            queueTotal = stand.QueueTotal,
            done = stand.Done,
            percent = stand.Percent,
            phase = stand.Phase,
            text = stand.Text(),
            // F-M920: derselbe Stand, den die Statistik zuschlaegt — sichtbar, damit ein Lauf, der
            // nichts findet, nicht wie ein Lauf ohne Zahlen aussieht.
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
    /// <summary>F-M401: true when this row describes a run that is in flight right now.</summary>
    private static bool IsLive(Data.WorkerRunEntity row)
        => string.Equals(row.Outcome, Registry.WorkerRunRegistry.Outcome.Running, StringComparison.Ordinal);

    /// <summary>
    /// F-M401: the dry flag of the run that is in flight for this worker, from live configuration.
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

    [Authorize]
    [HttpGet("WorkerRuns")]
    public IActionResult GetWorkerRuns()
    {
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            return StatusCode(503, new { error = "Plugin instance not available" });
        }

        var rows = plugin.WorkerRuns.List();

        // F-M292/F-M294 (user decision 03.10.2026): a worker whose deferred fire is still pending is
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
        // F-M914 (Betreiberanweisung 06.12.2026, wörtlich: „Nur die Ampel. Aus recovery-fires.json"):
        // Das Feuer kommt aus der dauerhaften Kopie, nicht aus dem Speicher des Koordinators. Der
        // Speicher blendet abgelaufene Termine aus (F-M368), die Datei nicht — sie sagt, ob etwas
        // aussteht, auch wenn der Termin vorbei ist und niemand ihn geholt hat. Ohne Feuer gilt der
        // Stand des Laufs.
        var pendingFires = new System.Collections.Generic.Dictionary<string, DateTime>(StringComparer.Ordinal);
        if (TryReadFire("download", out DateTime feuerDownload, out _))
        {
            pendingFires[Registry.WorkerRunRegistry.DownloadWorkerKey] = feuerDownload;
        }

        if (TryReadFire("upload", out DateTime feuerUpload, out _))
        {
            pendingFires[Registry.WorkerRunRegistry.UploadWorkerKey] = feuerUpload;
        }

        // F-M352 (operator order 19.10.2026): the off state is NOT painted onto the lamps, and this
        // endpoint does not carry it either — it rides on the deferral status line, which the quota
        // answer feeds (ScribeQuotaService.LocalRateLimitState → `local.off`). The outcome, the detail and
        // a pending fire here stay exactly as they are, so a run never disappears behind a switch.
        // F-M445 (operator order 02.11.2026, "eine logzeile unter die worker schreiben wann ein
        // postprocessing ansteht. Zeile entfällt wenn gestartet"): the armed moment is reported on its
        // OWN field. It deliberately does NOT ride on the worker row: every finished upload run arms it,
        // so the row would sit on yellow "defer" permanently and the light would stop meaning anything.
        // F-M623 (Operator-Anweisung 19.11.2026): der aufgeschobene Zyklus hat keine Worker-Zeile, an
        // der seine Meldung haengen koennte — deshalb eigene Felder, wie beim Postprocessing (F-M445).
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

        // F-M445: the postprocessing keeps its own line, so its worker row must NOT be repainted as
        // "defer" — every upload run arms the order, and a permanently yellow light says nothing.
        var workerFires = new System.Collections.Generic.Dictionary<string, DateTime>(pendingFires, StringComparer.Ordinal);
        workerFires.Remove("SubDLPostprocessTask");

        // F-M881 (Betreiberanweisung 02.12.2026, wörtlich: „Das recovery fire gehört nur in die workers
        // zeile und nur wenn es ansteht. Den Auftrag das da reinzuschreiben hat niemand gegeben"): der
        // Wiederanlauf gehört zur Workers-Liste, nicht in den Quota-Kasten. Gemeldet wird nur ein
        // ANSTEHENDES Feuer — GetPendingFires lässt abgelaufene Termine schon weg (F-M368), und der
        // Abruf ist die Richtung, um die es geht (ss, os, subdl).
        DateTime? recoveryFire = null;
        if (workerFires.TryGetValue(
                Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.DownloadWorkerKey,
                out var recoveryDue))
        {
            recoveryFire = recoveryDue;
        }

        return Ok(new
        {
            PostprocessDue = postprocessDue?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            // F-M881: leer, solange nichts ansteht — die Seite schreibt dann keine Zeile.
            RecoveryFire = recoveryFire?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            // F-M623: der Zyklus selbst — Faelligkeit, Grund, Versuch. Leer, wenn nichts aufgeschoben ist.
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
                r.Outcome,
                r.Detail,
                // F-M401 (operator order 02.11.2026): while a worker runs, the dry flag is the LIVE one.
                // The stored row is written when the run ENDS ("run" can also be written by the wait cap
                // of a cycle that is still working), so reading the row alone left "run" without the
                // marker exactly when the operator was watching. The live configuration is the truth
                // during a run; the stored flag stays the truth for a finished one.
                DryRun = IsLive(r) ? LiveDryFlag(r) : r.DryRun,
                // F-M294: per worker, plus the moment the fire is due so the page can name it.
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

        // F-M218/F-M219: the response is fed straight back into the renderer by the GUI
        // (window.subdlRenderStats(res)), so it must carry the SAME fields the Stats GET
        // returns. Returning only the volume counters left the quality line reading
        // "undefined typed by file name, undefined TMDb year-filter misses…" right after a
        // reset — the F-M216 class of bug, one endpoint over.
        return Ok(new
        {
            ok = true,
            Uploaded = row.Uploaded,
            Downloaded = row.Downloaded,
            SeasonPacksUploaded = row.SeasonPacksUploaded, // F-M759
            SeasonPacksDownloaded = row.SeasonPacksDownloaded, // F-M759
            DownloadedSubs = row.DownloadedSubs, // F-M980: files/subs
            SeasonPackSubs = row.SeasonPackSubs, // F-M980: files/subs
            SeasonPackSubsUploaded = row.SeasonPackSubsUploaded, // F-M985: files/subs (upload)
            UploadedSubs = row.UploadedSubs, // F-M999: files/subs (upload)
            RejectedDownload = row.RejectedDownload,
            RejectedDownloadByReason = RejectedReasonMap(row.RejectedReasons), // F-M939
            RejectedUpload = row.RejectedUpload,
            FittedToAudio = row.FittedToAudio,
            FittedToSubtitle = row.FittedToSubtitle, // F-M928
            BrokenReported = row.BrokenReported, // F-M455
            LanguageCodesAllocated = row.LanguageCodesAllocated,
            SinceUtc = row.SinceUtc?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            Updated = row.Updated.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
        });
    }

    /// <summary>
    /// F-M939: reads the stored reject breakdown. A broken or missing value reads as an empty map —
    /// the statistics must not fail because one column cannot be parsed.
    /// </summary>
    /// <param name="gespeichert">The stored JSON.</param>
    /// <returns>Reason → count, empty when nothing was recorded.</returns>
    private static IReadOnlyDictionary<string, int> RejectedReasonMap(string? gespeichert)
    {
        if (string.IsNullOrWhiteSpace(gespeichert))
        {
            return new Dictionary<string, int>();
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(gespeichert)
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
            // F-M779: diese Anfrage geht BEWUSST an der Ablage vorbei. Sie ist keine Frage nach einer
            // Auskunft, sondern die Frage "ist TMDb gerade erreichbar" — eine aus der Ablage beantwortete
            // Probe waere tagelang gruen, auch wenn der Schluessel laengst nicht mehr gilt. Der eigene
            // HttpClient bleibt hier also richtig; er ist die einzige Stelle, die das Regal ueberspringt.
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
            dto.Message = Kurz(ex.Message);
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
            // F-M213 (26.09.2026, user decision): the report is about the
            // SELECTION, never about the walk scope. A nested selection's items
            // do live in the outer library (F-M189) and the walk must keep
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
        /// Die vierte Quelle (opensubtitles.com). Ihre Selbstauskunft nennt Kontingent und Erreichbarkeit;
        /// die Kachel trägt beides, weil die Seite nur malt, was die Quelle sagt.
        /// </summary>
        public ApiStatusDto Os { get; set; } = new();

        /// <summary>Gets or sets die Anmelde-Zeile der vierten Quelle (F-M820, wie <c>SubdlLogin</c>).</summary>
        public ApiStatusDto OsLogin { get; set; } = new();

        /// <summary>
        /// Die fünfte Quelle (subsource.net). Sie führt EIN Licht: ihren Schlüssel — ein Konto, dessen
        /// Kontingent eine zweite Zeile füllen könnte, kennt ihre Schnittstelle nicht.
        /// </summary>
        public ApiStatusDto Subsource { get; set; } = new();

        /// <summary>
        /// Die sechste Quelle (subf2m.co). Sie führt EIN Licht — die Seite ist ohne Zugang lesbar,
        /// also zeigt die Kachel, ob sie überhaupt antwortet.
        /// </summary>
        public ApiStatusDto Subf2m { get; set; } = new();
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
        // F-M851 (Betreiberanweisung 01.12.2026: "die Ampeltexte so kurzen, dass alles in eine handyzeile
        // passt, inclucive Systemmeldungen wie the ssl connect...."): eine Systemmeldung ist ein Zustand,
        // kein Stacktrace. Bekannte Faelle bekommen ein Wort, alles andere wird beschnitten; der volle Text
        // steht weiter im Log, wo man ihn braucht.
    private static string Kurz(string? text)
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
