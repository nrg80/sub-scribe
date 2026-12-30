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
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Filters;
using Jellyfin.Plugin.SubScribe.Language;
using Jellyfin.Plugin.SubScribe.Registry;
using Jellyfin.Plugin.SubScribe.ScheduledTasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;
using Movie = MediaBrowser.Controller.Entities.Movies.Movie;
using Jellyfin.Plugin.SubScribe.Data;

namespace Jellyfin.Plugin.SubScribe.Pipeline;

/// <summary>
/// Summary of one pipeline run (F-M23 basis).
/// </summary>
public class RunSummary
{
    /// <summary>F-M247: true when this run was a dry run — it did the work but wrote nothing.
    /// The statistics counters ignore everything a dry run produced; the run-end log line
    /// labels its numbers as hypothetical instead of claiming uploads that never happened.</summary>
    public bool IsDryRun { get; set; }

    /// <summary>Gets or sets the number of uploaded subtitles.</summary>
    public int Uploaded { get; set; }

    /// <summary>
    /// F-M759 (operator order 26.11.2026: "season packs uploaded counted under subtitles uploaded … season
    /// packs then only under seasonpacks, no longer counted under subtitles. A zip is one
    /// seasonpack"): accepted season containers. ONE container is ONE pack, however many episodes it
    /// carries — and its members no longer appear under <see cref="Uploaded"/>.
    /// </summary>
    public int SeasonPacksUploaded { get; set; }

    /// <summary>
    /// F-M985 (operator order 12.12.2026: „Season packs uploaded (files/subs)"): the number of
    /// subtitles IN the uploaded containers. The line thus names files and subs like its
    /// sibling in the download direction, instead of showing only one of the two numbers.
    /// </summary>
    public int SeasonPackSubsUploaded { get; set; }

    /// <summary>
    /// F-M999 (operator, 12.12.2026: „And please balance it the same way for upload"): the subtitles in
    /// the SINGLE submissions. Files and subtitles are not the same here either — one carrier can
    /// hold HI and non-HI in one ZIP.
    /// </summary>
    public int UploadedSubs { get; set; }

    /// <summary>Gets or sets the number of failed uploads.</summary>
    public int Failed { get; set; }

    /// <summary>
    /// F-M609: attempts that the source (or one of our pre-checks) answered with NO.
    /// That closes the pair.
    /// </summary>
    public int Refused { get; set; }

    /// <summary>
    /// F-M609: attempts without a verdict — timeout, connection error, 429, 5xx, hourly cap, abort.
    /// The pair stays open and is asked again on the next run.
    /// </summary>
    public int NoVerdicts { get; set; }

    /// <summary>F-M81z-2 (user decision 10.09.2026): run ended by hitting the daily
    /// quota (429) — a clean rescheduled stop, NOT an upload failure. Own counter
    /// in the Task finished line, symmetric to the download direction.</summary>
    public int QuotaStopped { get; set; }

    /// <summary>F-M94h: run was not started because another run holds the global lock.</summary>
    public bool SkippedByLock { get; set; }

    /// <summary>Gets or sets the number of skipped subtitle streams.</summary>
    public int SkippedStreams { get; set; }

    /// <summary>Gets or sets the count of items skipped by dir/file patterns (F-M24d aggregate).</summary>
    public int SkippedByFilter { get; set; }

    /// <summary>Gets or sets the number of skipped items (filters, no-imdb).</summary>
    public int SkippedItems { get; set; }

    /// <summary>Gets or sets the count of items skipped for missing IMDB/season/episode.</summary>
    public int SkippedNoImdb { get; set; }

    /// <summary>
    /// F-M286: candidates DISCARDED from the upload this run — every reject path, not the QA gates
    /// alone. F-M218 said "counted AT the gate, not at the skip counter"; the code implemented that at
    /// exactly one gate while 16 other paths recorded a Rejected verdict and counted nothing, so the
    /// GUI's upload column reported a fraction of the truth. This counter is the whole set:
    /// QA gates, und-off, unmapped language, self-echo, duplicate-remote, forced (F-M284).
    /// </summary>
    public int RejectedCandidates { get; set; }

    /// <summary>
    /// F-M595 (operator order 18.11.2026: „From now on count stopped before sending only for qa fails in
    /// the statistics. Wording: Uploads qa fails not uploaded"): the number that goes into the statistics.
    /// Only verdicts of the QUALITY gates (size floor, cue count, SRT structure, sync) count here —
    /// duplicates, missing identifiers, extraction errors and blocked sources are circumstances of
    /// the run, not a verdict on the subtitle. `RejectedCandidates` remains as the run figure.
    /// </summary>
    public int RejectedQaFail { get; set; }

    /// <summary>
    /// F-M539: entries recognised as done before the ffmpeg pass — every text track has
    /// its final state in the store and no allowed source still wants a pair of this file.
    /// </summary>
    public int SettledItems { get; set; }

    /// <summary>Gets or sets the number of rate-limit hits this run.</summary>
    public int RateLimitHits { get; set; }

    /// <summary>Gets or sets the number of media files processed.</summary>
    public int FilesSeen { get; set; }

    /// <summary>
    /// Distinct media files with at least one uploaded subtitle this run.
    /// Upload counters are per subtitle STREAM (one file can upload 19 languages),
    /// so the status card reports "X subtitles in Y files" — Y comes from here.
    /// </summary>
    public int FilesUploaded { get; set; }

    /// <summary>
    /// Distinct media files with candidate streams but zero uploads this run
    /// (all streams skipped/failed). Reported as "N files skipped".
    /// </summary>
    public int FilesSkipped { get; set; }

    /// <summary>
    /// User pressed the stop button during this run.
    /// </summary>
    public bool StopRequested { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the run ended because something inside it was
    /// cancelled — a request that ran into its timeout, or the watchdog (F-M1036). Deliberately NOT
    /// <see cref="StopRequested"/>: nobody pressed stop, so the cycle must not be treated as one.
    /// </summary>
    public bool TimedOut { get; set; }

}

/// <summary>
/// Core upload pipeline (B1): discovery → skip filters → text-sub extraction →
/// dedup → IMDB resolution → upload. QA gates are B2 (F-M13–M17), not in this version.
/// <para>
/// F-M389: it is also the pack filler — a season whose missing episode is already uploaded is
/// completed from the library instead of being dissolved into single uploads.
/// </para>
/// </summary>
public sealed class UploadPipeline : IPackFiller
{
    /// <summary>
    /// F-M1049: a slot in the upload queue — the identifier and what the run can decide
    /// without the Jellyfin object.
    /// <para>
    /// WHY IT EXISTS: per entry the run needs name, path, creation date and the information whether an
    /// identifier is present. It needs the object itself only in the pass that processes it. Until
    /// 12.4.2.157 a list of all 2,765 objects stood here; it cost almost 400 MB and lived until the
    /// end of the run. The slot costs about 100 bytes.
    /// </para>
    /// </summary>
    /// <param name="Id">The identifier of the library entry.</param>
    /// <param name="Path">The file path (for the extraction lookahead).</param>
    /// <param name="Name">The display name (for lines in the log).</param>
    /// <param name="WithoutIds">True when neither an IMDb nor a TMDB identifier is present.</param>
    /// <param name="Created">The creation date (F-M59: LIFO by this value).</param>
    internal readonly record struct UploadSlot(
        Guid Id,
        string? Path,
        string Name,
        bool WithoutIds,
        DateTime Created);

    /// <summary>
    /// F-M613: reports to the pump the next up to three files that really need work
    /// (in the queue and with text tracks). Called on EVERY item, even when it
    /// is skipped — otherwise the pump runs empty and every extraction starts cold.
    /// </summary>
    /// <param name="vorlauf">The pump.</param>
    /// <param name="items">The items of the run.</param>
    /// <param name="itemIndex">Where the run stands.</param>
    /// <param name="runCt">Cancellation of the run.</param>
    private void MeldeVorlauf(
        ExtractionLookahead vorlauf,
        IReadOnlyList<UploadSlot> items,
        int itemIndex,
        CancellationToken runCt)
    {
        var kandidaten = new List<(string Path, List<int> Positions)>();
        for (int i = itemIndex + 1; i < items.Count && kandidaten.Count < 3; i++)
        {
            // F-M1049: the slot carries path and identifier — the lookahead needs no object.
            var naechste = items[i];
            if (string.IsNullOrWhiteSpace(naechste.Path))
            {
                continue;
            }

            if (QueueFilter != null && !QueueFilter.Contains(naechste.Id.ToString()))
            {
                continue;
            }

            var positionen = TextSubtitlePositions(naechste.Id);
            if (positionen.Count == 0)
            {
                continue;
            }

            kandidaten.Add((naechste.Path!, positionen));
        }

        if (kandidaten.Count > 0)
        {
            vorlauf.Plan(kandidaten, _ffmpegPath, _logger, _config, runCt);
        }
    }
        /// <summary>
        /// Current postprocessing state for monitoring /Plugins/SubdlSync/PostprocessStatus.
        /// </summary>
        private static bool _postprocessingRunning;
    private static DateTime _postprocessingStartUtc = DateTime.MinValue;
        private static DateTime _postprocessingStartedUtc;
        private static int _postprocessingPendingTotal;
        private static int _postprocessingPendingRemaining;
        private static int _postprocessingResolved;
        private static int _postprocessingAccepted;
        private static int _postprocessingRejected;
        private static int _postprocessingDeleted;
        private static string _postprocessingLastResult = "never run";

        /// <summary>True while an upload postprocessing run is active.</summary>
        public static bool IsPostprocessingRunning => _postprocessingRunning;

        /// <summary>UTC start time of the current/last postprocessing run.</summary>
        public static DateTime PostprocessingStartedUtc => _postprocessingStartedUtc;

        /// <summary>Pending entries at the start of the current/last run.</summary>
        public static int PostprocessingPendingTotal => _postprocessingPendingTotal;

        /// <summary>Pending entries still unresolved after the current/last run.</summary>
        public static int PostprocessingPendingRemaining => _postprocessingPendingRemaining;

        /// <summary>Pending entries resolved in the current/last run.</summary>
        public static int PostprocessingResolved => _postprocessingResolved;

        /// <summary>Accepted uploads found in the current/last run.</summary>
        public static int PostprocessingAccepted => _postprocessingAccepted;

        /// <summary>Rejected/duplicate uploads found in the current/last run.</summary>
        public static int PostprocessingRejected => _postprocessingRejected;

        /// <summary>Dashboard uploads deleted in the current/last run.</summary>
        public static int PostprocessingDeleted => _postprocessingDeleted;

        /// <summary>Human-readable result of the current/last run.</summary>
        public static string PostprocessingLastResult => _postprocessingLastResult;

    private readonly ILogger<UploadPipeline> _logger;
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly ScribeApiClient _api;
    /// <summary>Always use the current Plugin.Instance registry so a DB reset is respected.</summary>
    private ContentHashRegistry Registry => Plugin.Instance?.Registry ?? throw new InvalidOperationException("Plugin not initialized");
    private readonly TmdbImdbResolver _tmdb;
    private readonly PluginConfiguration _config;

    /// <summary>F-M1175: the census of one season, kept for the duration of the run.</summary>
    private readonly Dictionary<(string ImdbId, int Season), Dictionary<int, HashSet<(string Language, bool Hi)>>> _census = new();

    /// <summary>F-M1175: the episodes the last census question found without the language.</summary>
    private string _letzteFehlendeFolgen = "-";
    private readonly GlobalRateLimiter _limiter;

    /// <summary>
    /// F-M501: the client of the second source and the resolution of its show number. Both live as long
    /// as the pipeline, because the creation lock is valid for ONE RUN (<see cref="Api.Endpoints.TvstShowLookup.BeginRun"/>):
    /// a resolver new per call would try to create the same series again for every episode.
    /// </summary>
    private readonly Api.TvSubtitlesClient _tvstClient;

    /// <summary>F-M501: the show-number resolution of the second source (stored → searched narrowly → created).</summary>

    /// <summary>
    /// F-M508: the client of the film address of the same family and its film-number resolution. Same
    /// lifetime as that of the show address — the resolver's memo list is valid per run
    /// (a per-run cache of the lookup path), so that a film with four missing
    /// languages does not search the site four times.
    /// </summary>
    private readonly Api.MovieSubtitlesClient _msubClient;

    /// <summary>F-M508: the film-number resolution of the film address (stored → searched narrowly).</summary>

    /// <summary>
    /// F-M682: the source engines of this run. They are built ONCE — from the configuration and
    /// with what the run already has (HttpClient, archive cache, logger, time provider, the two
    /// existing clients) — so that the engine creates none of it itself. The flow afterwards queries
    /// capabilities and names no source name.
    /// </summary>
    private readonly Sources.SourceRegistry _sources;

    /// <summary>
    /// F-M389: one item per (series IMDb id, season) that this run worked — the way into a season
    /// whose episodes are NOT all in the queue. Jellyfin stores the SERIES id on the series, never
    /// on the episode, so the season is found through an episode rather than by a provider query.
    /// </summary>
    private readonly Dictionary<(string ImdbId, int Season), BaseItem> _seasonAnchors = new();

    /// <summary>
    /// F-M389: the episode children of a season, per (series IMDb id, season), read once for all
    /// fills of that season. A filler call costs a library walk; eight of them must not cost eight.
    /// </summary>
    // F-M1047: identifiers only, not the objects. 2,765 episodes as BaseItem were ~390 MB (measured
    // 15.12.2026: upload run 1,692 items, +397 MB); as Guid it is ~0.4 MB, and the object is
    // fetched when a phase needs it.
    private readonly Dictionary<(string ImdbId, int Season), List<Guid>> _seasonEpisodeIds = new();

    /// <summary>
    /// F-M389: the episode items of every COMPLETE season found at run start. The fill-only plan needs
    /// them (a season the queue no longer touches has no anchor at all) and the season index already
    /// walked the library once — a second walk for the same answer would be waste.
    /// </summary>
    private readonly Dictionary<(string ImdbId, int Season), List<Guid>> _completeSeasonItemIds = new();

    /// <summary>
    /// F-M737: the verified identity of a series, once per run and series. Jellyfin carries
    /// namesakes (Brothers 2015 and Brothers 2026) and attaches a series to the one its
    /// search finds first; the pack phase then judged the wrong season — 262
    /// aired episodes against 8 files, i.e. „season not complete", and the verdict
    /// stayed stored. The key is the identifier the library carries.
    /// </summary>
    private readonly Dictionary<string, (string Imdb, string? Tmdb)> _packIdentity = new(StringComparer.Ordinal);

    /// <summary>
    /// F-M588 (operator order 17.11.2026: „Ok for mysubtitels"): a deferred upload
    /// whose SubDL id is still missing. Instead of pulling the complete own list after EVERY upload
    /// (measured: 340 kB / 798 entries per upload, 2,790 times a day), the id is fetched at the end of the run
    /// once for all open entries and entered here.
    /// </summary>
    /// <param name="ImdbId">IMDb id of the title, when known.</param>
    /// <param name="Season">Season, 0 for a film.</param>
    /// <param name="Episode">Episode, 0 for a film.</param>
    /// <param name="Lang">Language code as we store it (TR, not "Turkish").</param>
    /// <param name="Hi">Hearing-impaired flag of this track.</param>
    /// <param name="MediaHash">Media hash the mark belongs to.</param>
    /// <param name="SubPos">Stream position of the embedded track.</param>
    /// <param name="Loose">True when the upload was a sidecar file rather than an embedded stream.</param>
    /// <param name="FileName">Sidecar file name, when loose.</param>
    /// <param name="At">When the upload happened — the order of the claims.</param>
    private sealed record PendingSubdlId(
        string? ImdbId, int Season, int Episode, string Lang, bool Hi,
        string? MediaHash, int SubPos, bool Loose, string? FileName, string? Release, DateTime At);

    /// <summary>F-M588: the uploads of this run whose SubDL id still has to be read back.</summary>
    private readonly List<PendingSubdlId> _offeneSubdlIds = new();

    /// <summary>
    /// F-M590 (operator order 17.11.2026: „noting must work per source right after the upload
    /// works"): the mark of a source is written as soon as THIS source has answered —
    /// not only when the whole chain is through. Before, a submission already accepted was
    /// lost when the second source then ran into the timeout and the run aborted (measured
    /// 17.11.2026, `A.Talent.for.Murder.2026`: SubDL had accepted, moviesubtitles never answered).
    /// Since F-M587 the sources run concurrently — which is why this path writes under a lock.
    /// </summary>
    private readonly object _sofortMarkeLock = new();

    /// <summary>
    /// F-M590/F-M1200: every source notes its acceptance at once; a timeout of one source is a failure
    /// of that source. The run ends only when no source is left.
    /// </summary>
    /// <summary>
    /// F-M571: the pack pairs per season once per run. The planner asks the same season several times
    /// (collector, arrival branch, plan) — the answer does not change within a run.
    /// </summary>
    private readonly Dictionary<(string ImdbId, int Season), HashSet<(string Language, bool HearingImpaired)>> _packsInSeason = new();

    /// <summary>
    /// F-M575: the two collected maps — filled ONCE per run, afterwards only queried. Measured:
    /// per season the single query cost a full pass over all subtitle rows (9,385), with
    /// 125 seasons that is 125 passes and about 6 seconds per season.
    /// </summary>
    private Dictionary<(string ImdbId, int Season), HashSet<(string Language, bool HearingImpaired)>>? _allePacks;

    /// <summary>
    /// F-M643: the same run cache, but PER SOURCE. The map of F-M571 names all pack rows without
    /// regard to the source; as soon as two sources build packs, that is the wrong answer for the plan
    /// of the respective other source.
    /// </summary>
    private readonly Dictionary<(string ImdbId, int Season, string Source), HashSet<(string Language, bool HearingImpaired)>> _packsInSeasonSource = new();

    /// <summary>F-M643: the pack maps per source, read once per run (sister of <see cref="_allePacks"/>).</summary>
    private readonly Dictionary<string, Dictionary<(string ImdbId, int Season), HashSet<(string Language, bool HearingImpaired)>>> _allePacksSource = new();

    /// <summary>F-M575: languages of all seasons, read once per run.</summary>
    private Dictionary<(string ImdbId, int Season), HashSet<(string Language, bool HearingImpaired)>>? _alleSprachen;

    /// <summary>
    /// F-M429 (operator order 03.11.2026: "On pack building, the identified single uploads — remember the
    /// single upload for later"): the (series, season, language, variant) pairs a pack of THIS run actually
    /// carried. A single position covered by such a pair is skipped later in the run — the pack is the
    /// only carrier. Positions whose pack failed are absent, so their single goes up as usual.
    /// </summary>
    private readonly HashSet<(string ImdbId, int Season, string Lang, bool Hi)> _packAbsorbed = new();

    /// <summary>
    /// F-M577 (operator decision 17.11.2026, variant B): how long the refusal
    /// „Extraktion gescheitert" is valid before the track gets its next attempt.
    /// </summary>
    private static readonly TimeSpan ExtractRetryAfter = TimeSpan.FromDays(7);

    /// <summary>F-M88c/d: central OSHash cache (oshash-cache.json in the plugin data dir).</summary>
    /// Always use the current Plugin.Instance cache so a DB reset is respected.<
    private Registry.OshashCache OshashCache => Plugin.Instance?.SharedOshashCache ?? throw new InvalidOperationException("Plugin not initialized");

    /// <summary>Resolved ffmpeg path used to extract embedded text subtitles.</summary>
    private readonly string _ffmpegPath;

    /// <summary>
    /// F-M405 (operator order 02.11.2026): the pack filler extracts a file ONCE per run, not once per
    /// language. Filling a season for 37 languages meant 37 full passes over the same container — for 8
    /// episodes that is 296 re-reads where 8 do. The map is keyed by media path and lives exactly as
    /// long as the run.
    /// </summary>
    // F-M441: the extracted texts of this run live on disk, one file per episode/language/track.

    /// <summary>Process-static cache so ffmpeg is resolved once per plugin lifetime.</summary>
    private static string? _cachedFfmpegPath;

    /// <summary>Cache key — the FfmpegPath override that produced the cached path.</summary>
    private static string _cachedFfmpegConfig = "\x11NITIAL\x11"; // sentinel unlikely to match any config value

    /// <summary>F-M17y: serialized by the single global PipelineRunLock — no separate semaphore.</summary>
    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(pid);
            return proc.HasExited == false;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception)
        {
            return true; // cannot tell — assume alive (fail-safe)
        }
    }

    /// <summary>F-M17y: throttle upload postprocessing scheduling (at most once per minute).</summary>
    private static DateTime _lastPostprocessingScheduled = DateTime.MinValue;

    /// <summary>F-M49: daily-limit waits used this run (max 1 — second hit stops the run).</summary>
    private int _dailyLimitWaits;

    /// <summary>
    /// (user decision 09.09.2026, option B): arrival runs NEVER wait out the
    /// Daily limit — they stop clean and leave the quota wait (, 2-4h random
    /// post-reset offset) to the scheduled runs. Rationale: the arrival cycle runs
    /// download THEN upload sequentially; a multi-hour download wait would block the
    /// upload direction (verified live: The Runner arrival 06:25, download waited
    /// 23.5h and the upload of 38 subtitle streams never started although the API
    /// request quota was fine). Scheduled tasks (IsArrivalRun=false) keep the wait.
    /// </summary>
    public bool IsArrivalRun { get; set; }

    // F-M425 (operator order 02.11.2026): there is no per-trigger difference left. Every run — arrival,
    // refetch, manual, scheduled — asks the SAME question: are the episodes this run queued the whole
    // season? If yes, a pack is built out of those items and nothing else; if no, the run stays a single
    // uploader. The old fill-only route (a container assembled from what an earlier run had left in the
    // store) is gone: it produced packs out of material no run had touched.

    // ── F-M111: queue-driven operation (user decision 12.09.2026) ───────────
    // Same contract as the download pipeline: QueueFilter restricts the item
    // loop to queued ids; ItemResult reports per-item outcomes for the queue.
    public HashSet<string>? QueueFilter { get; set; }

    /// <summary>
    /// F-M546 (operator question 16.11.2026: „Why don't we then make one queue per source?"): the
    /// queue PER SOURCE. <see cref="QueueFilter"/> remains the union (which items the run
    /// touches at all); here it says which source queued which item. That way the run queries
    /// a file only against the sources that want it — a source that did not queue the item
    /// no longer keeps it open, and the head skip is again the cheap
    /// one-mark question of 12.1.12.378, only per source.
    /// </summary>
    public Dictionary<Configuration.SubtitleProvider, HashSet<string>>? QueueFilterBySource { get; set; }

    /// <summary>F-M546: the sources that queued the CURRENT item (null = unknown).</summary>
    private HashSet<Configuration.SubtitleProvider>? _queuedSourcesForItem;

    /// <summary>Per-item outcome report for the queue bookkeeping (fired per item).</summary>
    public event Action<string, ItemOutcome>? ItemResult;

    /// <summary>Per-item result class reported back to the queue bookkeeping.</summary>
    public enum ItemOutcome { Done, RealFailure, NotAvailable }

    /// <summary>Fires ItemResult — no-op when nobody listens.</summary>
    private void ReportOutcome(MediaBrowser.Controller.Entities.BaseItem item, ItemOutcome outcome)
    {
        try
        {
            ItemResult?.Invoke(item.Id.ToString(), outcome);
        }
        catch
        {
            // Queue bookkeeping must never break the pipeline.
        }
    }

    /// <summary>F-M94h: run was not started because another run holds the global lock.</summary>
    public bool SkippedByLock { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="UploadPipeline"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="mediaSourceManager">Media source manager (stream lookup in 10.11).</param>
    /// <param name="api">SubDL API client.</param>
    /// <param name="registry">Content hash registry.</param>
    /// <param name="tmdb">TMDB→IMDB resolver (required — gates SERIES items, F-M203).</param>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="limiter">Global rate limiter shared with the download pipeline (F-M20/F-M26).</param>
    public UploadPipeline(
        ILogger<UploadPipeline> logger,
        ILibraryManager libraryManager,
        IMediaSourceManager mediaSourceManager,
        ScribeApiClient api,
        TmdbImdbResolver tmdb,
        PluginConfiguration config,
        GlobalRateLimiter limiter)
    {
        _logger = logger;
        _libraryManager = libraryManager;
        _mediaSourceManager = mediaSourceManager;
        _api = api;
        _tmdb = tmdb;
        _config = config;
        _limiter = limiter;
        // F-M88c/d (user decision): OSHash cache lives in the plugin data dir via
        // the OshashCache property. Read-only shares keep their cache,
        // library folders stay clean.
        _ffmpegPath = FfmpegTools.ResolvePath(config, logger);

        // F-M501: ONE client and ONE resolver for the whole run — see the field remarks above.
        var tvstHttp = ScribeApiClient.NewHttpClient(ExternalApiPacer.AnswerTimeout);
        _tvstClient = new Api.TvSubtitlesClient(tvstHttp);

        // F-M521 (operator order 17.11.2026: „And logging for uploads?"): the upload direction of
        // the tvst family is traced too — the same two Debug lines per request as SubDL, so an upload
        // run proves which address it posted to and what came back.
        _tvstClient.DebugTrace += OnApiTrace;

        // F-M508: the same for the film address of the family — one client, one resolver, one run.
        _msubClient = new Api.MovieSubtitlesClient(ScribeApiClient.NewHttpClient(ExternalApiPacer.AnswerTimeout));
        _msubClient.DebugTrace += OnApiTrace;

        // F-M682: the boundary to the source engine. Built ONCE per run, from the configuration and with
        // what the run already has: this run's HttpClient, the shared archive cache, the
        // logger, the time provider and the two clients including access. The engine creates none of this
        // itself (boundary rule b) — which is why neither a source nor a source name stands here, but the
        // Registrierung.
        _sources = Sources.SourceRegistry.Build(
            new Sources.SourceEngineContext(
                tvstHttp,
                logger,
                TimeProvider.System,
                ArchiveCache: _api.ArchiveDiskCache,
                Subdl: _api,
                Tvst: _tvstClient,
                Msub: _msubClient,
                DataFolder: Plugin.Instance?.DataFolderPath,

                // F-M814: see DownloadPipeline — one channel for all sources.
                Trace: OnApiTrace),
            config);
    }

    /// <summary>
    /// Runs a full pipeline pass over the selected libraries.
    /// </summary>
    /// <param name="progress">Progress reporter.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Run summary.</returns>
    /// <summary>
    /// F-M919/F-M920: reports a point to Jellyfin's bar AND to the live state. The bar stays
    /// relative to the volume of this run (<paramref name="wert"/>), the live state counts against the whole
    /// queue and carries this run's counter value along — so the statistics do not only jump at
    /// Laufende.
    /// </summary>
    /// <param name="progress">The bar, or null.</param>
    /// <param name="idx">The point just processed, 1-based.</param>
    /// <param name="summary">This run's counter value.</param>
    /// <param name="wert">The bar value in percent for this run.</param>
    private void MeldeFortschritt(IProgress<double>? progress, int idx, RunSummary summary, double wert)
    {
        progress?.Report(wert);
        Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Sync(
            upload: true,
            done: idx,
            uploaded: summary.Uploaded,
            rejectedUpload: summary.Refused,
            seasonPacksUploaded: summary.SeasonPacksUploaded,
            seasonPackSubsUploaded: summary.SeasonPackSubsUploaded, // F-M985
            uploadedSubs: summary.UploadedSubs); // F-M999
    }

    public async Task<RunSummary> RunAsync(IProgress<double> progress, CancellationToken ct)
    {
        var summary = new RunSummary();

        // F-M598 (operator order 18.11.2026: „Also please introduce diagnostic points (log level detail) for the
        // whole upload lookahead (pack etc.) and the download."): the run itself is measured,
        // not only the single track. The lines stand on `Detail` (i.e. in the Debug log mode) and name
        // the duration per section: item list, pack phase, item loop, run total.
        var laufTakt = System.Diagnostics.Stopwatch.StartNew();

        // F-M684: the counters of the sources begin with THIS run; the summary line stands in the finally,
        // so also after an abort.
        Sources.SourceTraffic.BeginRun(_sources.Keys);

        // F-M445 (operator order 02.11.2026, "cancel existing jobs already at upload start"):
        // an order left over from an earlier run is dropped the moment THIS run starts. It would fire
        // against state this run is about to change, and the run's own end sets the new moment — so the
        // order is cancelled here and armed again in the finally below.
        ScheduledTasks.ScribeSchedulerCoordinator.Instance?.CancelUploadPostprocessing("upload run started");

        // F-M501: the creation lock of the tvst show resolution is valid per run, not per process — here is
        // the start of the run, so here it is cleared.

        // F-M508: the memo list of the film address likewise — it is valid per run, not per process.

        // F-M247: record that this run was a dry run. It does the searching and the QA, so its
        // summary fills up with numbers, but it writes nothing to SubDL — the statistics must
        // not receive them. Set here, at the source, so a later counter cannot forget it.
        summary.IsDryRun = _config.DryRun;

        // F-M94h (rework 25.09.2026): ONE global run lock for all six components.
        // No long wait: a brief hand-off grace only, then reschedule by JobSpacingMinutes.
        // The _uploadWorkLock semaphore that used to sit here was removed: it guarded
        // nothing the global lock did not already cover, and its WaitAsync sat OUTSIDE
        // the try block, so a cancellation between the two acquires leaked the run lock.
        if (!await PipelineRunLock.AcquireAsync(_logger, "upload", ct).ConfigureAwait(false))
        {
            summary.SkippedByLock = true;
            var spacingUp = JobSpacingMinutes();
            ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleRecoveryFireAt(upload: true, DateTime.UtcNow.AddMinutes(spacingUp));
            LogUtil.Normal(_logger, "[Sub Scribe] Upload deferred by {Spacing} min — global run lock busy.", spacingUp);
            return summary;
        }

        Registry.BeginBatch(); // F-M602: one commit per run (or per 500 rows) instead of two per track

        try
        {
        // F-M441: a run that was killed leaves its working directory behind — swept here, so a crash
        // costs temp disk until the next start and never longer.
        int sweptDirs = 0; // F-M785: the run cache is gone — there are no leftovers of an aborted run left to sweep.
        if (sweptDirs > 0)
        {
            LogUtil.Normal(_logger, "[Sub Scribe] upload: {Count} left-over working directorie(s) of an earlier run removed.", sweptDirs);
        }

        var skipFilter = new SkipFilter(_config.EffectiveSkipDirPatterns, _config.EffectiveSkipFilePatterns);

        // F-M19/F-M203: no partial operation. Without all four credentials the run cannot
        // do its job, and the failure would otherwise surface later at the first call that
        // needs the missing one (the login 404, a search without an API key, an id that
        // cannot be resolved). Refused here, with the fields named.
        var missingUp = _config.MissingCredentials();
        if (missingUp.Count > 0)
        {
            LogUtil.Normal(_logger, "[Sub Scribe] upload: NOT started — missing credential(s): {Missing}. Set them in the plugin configuration.", string.Join(", ", missingUp));
            return summary;
        }

        if (_config.SelectedLibraries.Count == 0)
        {
            LogUtil.Normal(_logger, "[Sub Scribe] No libraries selected — nothing to do.");
            return summary;
        }

        // NF-4: in-run watchdog — fixed 6-min grace, independent of the pacing knobs.
        // ApiActivity fires after every completed API round-trip.
        using var watchdog = new RunWatchdog(
            "SubDL", ct,
            RunWatchdog.Grace,
            msg => _logger.LogError("{Msg}", msg));
        _api.ApiActivity += watchdog.Heartbeat;
        var runCt = watchdog.Token;
        watchdog.Heartbeat();
        watchdog.Start();

        // F-M24a (fixed 09.09.2026): run START is Normal-level (user decision) —
        // critical errors, rate limits, run started/finished.
        // (10.09.2026): moved AFTER CollectItems — FilesSeen was always 0 here,
        // logging "0 items queued" although the scan runs 15 lines later and found 304.
        // F-M403 (operator order 02.11.2026): one spelling for the mode. Inline it is the lowercase
        // word "dry" (as in the workers line), on an event line it is the prefix "DRY-RUN".
        LogUtil.Normal(_logger, _config.DryRun
            ? "[Sub Scribe] upload: started, dry"
            : "[Sub Scribe] upload: started");

        PipelineStopSignal.ClearStaleMarkers(Plugin.Instance?.DataFolderPath ?? string.Empty);

        // F-M24a: forward per-call API traces to LogLevel.Debug
        _api.DebugTrace += OnApiTrace;

        // F-M767: the store gets the run's logger so that every cache operation appears in the log.
        _api.ArchiveDiskCache.Attach(_logger, _config.LogMode);

        // F-M786: the direction that so far ONLY appended now also sets up the store. Without folder,
        // deadline and cap it is switched off (`Enabled`), and the extraction store would have
        // written. The same numbers as in the download — it is ONE store with ONE cap (F-M784).
        _api.ArchiveDiskCache.Configure(
            Plugin.Instance?.DataFolderPath, Configuration.ArchiveCacheBounds.Days(_config.DownloadArchiveCacheDays), Configuration.ArchiveCacheBounds.Megabytes(_config.DownloadArchiveCacheMaxMb));
        _api.ArchiveDiskCache.Reset();
        _api.ArchiveDiskCache.Trim();

        // F-M232: the client's LogInfo channel (login retries, 429 raw bodies, rate
        // headers) was subscribed ONLY by the postprocessing path, so every upload-run
        // login diagnostic was dropped — the 02:05 login failure left no retry line
        // behind, only the raw trace. Subscribe it per run like the trace channel.
        _api.Log += OnApiLog;

        // F-M24a (user decision 09.09.2026): TMDB calls trace at VERBOSE (SubDL API calls are Debug).
        _tmdb.Trace += OnTmdbTrace;

        // F-M54: wrong TMDB key reported ONCE at Normal/Error level.
        _tmdb.AuthError += msg => _logger.LogError("[Sub Scribe] {Msg}", msg);

        // F-M190 (24.09.2026, user decision): a JF-vs-TMDB id disagreement is
        // reported at Normal level (the debug trace alone was invisible), and
        // TMDB wins. Detached on run end with the other TMDB handlers.
        void OnIdMismatch(string msg) => LogUtil.Normal(_logger, "[Sub Scribe] {Msg}", msg);
        _tmdb.IdMismatch += OnIdMismatch;

        // The 1-min metadata grace lives in the ARRIVAL WATCHER (once per
        // event, before the download run which fires first) — not here. Scheduled
        // runs never get one. No-id items still have the per-item 15-min ladder.

        // F-M389: one run, one view of the seasons it works. A fresh pipeline is built per run, but
        // an anchor must never outlive the selection it was read under.
        _seasonAnchors.Clear();
        _seasonEpisodeIds.Clear();
        _completeSeasonItemIds.Clear();
        _packIdentity.Clear(); // F-M737: ask anew per run, do not answer from the previous one
        _packsInSeason.Clear();
        _packsInSeasonSource.Clear(); // F-M643: the same freshness per source
        _allePacksSource.Clear();
        _packAbsorbed.Clear(); // F-M429: the memory of this run's packs, not the previous run's

        // F-M922 (operator finding 06.12.2026: „The upload shows strange percentages"): the lookahead of the
        // season packs reported nothing at all, which is why the line stood at „0 of 244 (0.0 %)" for 10 minutes.
        // It now reports its pairs (phase „packs"), and the single-item loop afterwards restores
        // the queue denominator. Its size is noted here ONCE, before the lookahead
        // changes the denominator.
        int warteschlange = Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Get(upload: true).QueueTotal;

        // F-M1049: the library is read block by block — identifiers and slot fields per block, no
        // object stays alive beyond the block. Until 12.4.2.157 a list of all
        // 2,765 Jellyfin objects stood here, which the run carried along until its end.
        //
        // F-M1074 (operator 16.12.2026: „I only need to extract what I hand to the engine
        // "): if there is a queue, ONLY it is resolved — one object per entry,
        // no library walk. Measured on 16.12.2026: an upload run with 19 entries read 1,701
        // objects (3,683 ms) and thereby touched the whole library, although 1,687 of them were
        // skipped immediately.
        var items = new List<UploadSlot>();
        if (QueueFilter is { Count: > 0 })
        {
            foreach (var kennung in QueueFilter)
            {
                if (!Guid.TryParse(kennung, out var id))
                {
                    continue;
                }

                var it = _libraryManager.GetItemById(id);
                if (it is not (Episode or Movie))
                {
                    continue;
                }

                var (im, tm, _, _, _) = ResolveIdsRaw(it);
                // (user decision 08.09.2026): id-less items go to the BACK — their 15-min metadata
                // ladder must not block items that already have ids. The decision is taken here, while
                // the object exists, and travels with the slot.
                items.Add(new UploadSlot(
                    it.Id,
                    it.Path,
                    it.Name,
                    string.IsNullOrWhiteSpace(im) && string.IsNullOrWhiteSpace(tm),
                    it.DateCreated));
            }

            LogUtil.Detail(
                _logger,
                "[Sub Scribe] LAUF upload — {Count} item(s) from the queue, library not walked (F-M1074)",
                items.Count);
        }
        else
        {
            foreach (var block in LibraryWalk.Blocks(_libraryManager, _config.SelectedLibraries, _logger))
            {
                foreach (var it in block)
                {
                    var (im, tm, _, _, _) = ResolveIdsRaw(it);
                    items.Add(new UploadSlot(
                        it.Id,
                        it.Path,
                        it.Name,
                        string.IsNullOrWhiteSpace(im) && string.IsNullOrWhiteSpace(tm),
                        it.DateCreated));
                }
            }
        }

        summary.FilesSeen = items.Count; // (not logged — stats-free log)

        // Stable partition, no TMDB calls (the decision was made during the walk).
        var withIds = new List<UploadSlot>();
        var withoutIds = new List<UploadSlot>();
        foreach (var it in items)
        {
            (it.WithoutIds ? withoutIds : withIds).Add(it);
        }

        if (withoutIds.Count > 0)
        {
            // No count line — partition stays internal.
            items = withIds.Concat(withoutIds).ToList();
        }

        LogUtil.Detail(_logger, "[Sub Scribe] LAUF upload — {Count} item(s) collected and ordered after {Ms} ms (F-M598)", items.Count, laufTakt.ElapsedMilliseconds);

        // F-M59 (user decision 09.09.2026): LIFO within BOTH partitions — newest items
        // (DateCreated descending) get the daily quota first, old library stock last.
        // LIFO queue order (F-M59): a brand-new arrival must not lose
        // the quota race against 284 legacy items (verified live 09.09.2026: The Runner,
        // arrived 06:14, hit the daily limit after the legacy stock had burned the
        // requests). The id-partition keeps priority (user decision: "id-less items go
        // to the back") — id-less items stay at the back even when newer.
        items = items
            .Select((it, i) => (Item: it, Pos: i, Created: it.Created))
            .OrderByDescending(x => x.Created)
            .ThenBy(x => x.Pos)
            .Select(x => x.Item)
            .ToList();

        // F-M372: can this season become a pack at all? A season is complete when the episodes the
        // library holds are exactly the episodes that aired (IMDb, TMDB as the fallback). A run that
        // sees only part of a season does not make it incomplete — the folder decides, not the queue.
        //
        // F-M420 (operator order 02.11.2026): "refetch and manual: single upload first, then
        // season pack". Nothing is held back for a pack any more. Every position goes up the SINGLE
        // way first, and the pack is assembled at the END of the run out of what is in the store by
        // then — this run's own uploads included — deleting the singles it absorbs (F-M391). An
        // arrival run builds NO pack at all — not from the library and not from its own arrivals
        // (F-M680, below; the F-M424 branch that packed a run's own episodes is gone).
        SeasonPackCoordinator? packCoordinator = null;
        IReadOnlyDictionary<(string ImdbId, int Season), IReadOnlyList<int>> completeSeasons
            = new Dictionary<(string ImdbId, int Season), IReadOnlyList<int>>();
        // F-M680 (operator order 22.11.2026: "Season packs only on refetch and manual runs (so
        // not on arrival runs) — and the same for all sources"): the F-M424 branch that let an
        // arrival run pack its own episodes is gone. An arrival run now takes no pack scope at all; it
        // says so in one line and uploads single. Only a full, refetch or manual run asks the
        // completeness question over the library.
        // F-M719 (announcement 23.11.2026: "Upload tab / upload season packs can then be dropped. Packing one
        // means upload and download for packs of the respective endpoint, ok"): the global
        // pack switch of the GUI no longer exists. Packing happens when at least one source has
        // its "Packs" switch open — and only those that have it open are addressed (PackSlot).
        if (PackSlotSources().Count > 0)
        {
            if (IsArrivalRun)
            {
                // F-M680 (operator order 22.11.2026: „Season packs only on refetch and manual runs
                // (so not on arrival runs) — and the same for all sources"): an arrival run
                // gets NO pack scope any more. Until 12.3.3.0 F-M424 applied here — the arrival run
                // packed its own episodes when they happened to be a whole season. That was the
                // source of the inequality: the same run built two SubDL packs on 21.11.2026 at 09:58
                // (Sample Show S02, regular 524,500 B and HI 574,748 B), while tvsubtitles.net in the same
                // run was excluded with „stays with a full run". Whoever arrives uploads single;
                // whoever packs is the refetch or the manual run.
                //
                // F-M764 (operator 26.11.2026: „Yes. Should have been that way long ago"): the question stands BEFORE the
                // check, not after it. Until 12.3.8.65 `CompleteSeasonsAsync` ran first and the
                // arrival branch threw the result away — measured in the arrival run 26.11.2026:
                // "LAUF upload — pack phase done after 166343 ms", containing 128 seasons with at least
                // two episodes, 1,093 verdict lines over 124 seasons, 1,084 language pairs and 85
                // candidates, all for nothing. An arrival run does not ask the completeness question.
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] arrival run — no season pack, the episodes go up single and the season stays with the next full, refetch or manual run (F-M680).");
                completeSeasons = new Dictionary<(string ImdbId, int Season), IReadOnlyList<int>>();
            }
            else
            {
                completeSeasons = await CompleteSeasonsAsync(runCt).ConfigureAwait(false);
                // F-M420 (operator approval 20.11.2026: „Yes. But only for the full run, refetch or
                // manual") — a full run packs from the LIBRARY and the store, not from its
                // queue. Before, the same narrowing applied here as on the arrival run: the run at
                // 05:05 had 71 complete seasons in front of it and 0 packs in the result.
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] full run — the pack scope is the library: {N} complete season(s); the packs are assembled from the store at the end of this run (F-M420).",
                    completeSeasons.Count);
            }
            if (completeSeasons.Count > 0)
            {
                // An EMPTY packable set on purpose: ShouldBuffer answers no for every season, so no
                // candidate is parked in a buffer and every one of them is uploaded single right away.
                // The pack exists only as the closing step, built from the store (F-M420).
                var packable = new HashSet<(string ImdbId, int Season)>();

                packCoordinator = new SeasonPackCoordinator(
                    _api,
                    Registry,
                    _logger,
                    _config,
                    completeSeasons,
                    packable,
                    // F-M1001: an accepted container is NOT a single submission. Until 12.4.2.118
                    // its subtitle count migrated into the file counter of the single line — 21 packs stood as
                    // "21/0" under the single submissions, while the pack line stayed empty.
                    (label, count) => { },
                    count => { summary.Failed += count; },
                    itemId => ItemResult?.Invoke(itemId, ItemOutcome.Done),
                    // F-M389: every member is fetched from the library by the filler, which runs the
                    // single path's gates and demands the content be known — the pack invents nothing.
                    this,
                    // F-M406: the pack loop reports progress so the watchdog does not abort it.
                    watchdog.Heartbeat,
                    // F-M687: the send path asks the registry for the engine of ITS key; which
                    // source is responsible for what stands there (order, capabilities), not in the send path.
                    _sources,
                    // F-M759: the accepted container counts as a season pack; its episodes do not
                    // count additionally as subtitles.
                    (label, count) =>
                    {
                        // F-M1002: a container is ONE file with its members — the same
                        // function as for the single item, so that test bench and run do not diverge.
                        var (packDateien, packUntertitel) = UploadCount.ForPack(count);
                        summary.SeasonPacksUploaded += packDateien;
                        summary.SeasonPackSubsUploaded += packUntertitel;
                    });

                // F-M611: the coordinator writes its verdicts with the file signature of the season
                // that the planning just computed (air count + size + store date per episode).
                packCoordinator.SeasonSignature =
                    (imdb, season) => _saisonSignatur.TryGetValue((imdb, season), out var sig) ? sig : string.Empty;

                // F-M687: the container goes to the engine as a request. What only the RUN knows (series title,
                // year, the site's number, the source's gates) goes into the request here — sending
                // happens in one place, in the coordinator.
                packCoordinator.PackRequest = PackRequestForAsync;
            }
        }

        int idx = 0;

        // F-M8: login once per run — token needed for uploads (dry-run skips it)
        if (!_config.DryRun)
        {
            // F-M49 (user decision 08.09.2026 "which messages to react to"): a failed
            // login (wrong credentials NOT_FOUND / 403 / daily limit) must abort the
            // run with a clear message — not crash the task with an unhandled exception.
            try
            {
                await _api.LoginAsync(runCt).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                // F-M232 (28.09.2026): a transient login failure (5xx/non-JSON after all
                // retries) is a server overload, not a config problem — F-M67 semantics
                // apply: schedule the overload fire and end the run cleanly, exactly like
                // a mid-run service_busy. Only a real verdict (wrong credentials 404,
                // 403, hourly cap) stops without a fire.
                if (_api.TransientOverload)
                {
                    _logger.LogWarning("[Sub Scribe] {Msg}", ex.Message);
                    ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleOverloadFire(upload: true, DateTime.UtcNow);
                    return summary;
                }

                _logger.LogError("[Sub Scribe] {Msg} — upload run aborted.", ex.Message);
                return summary;
            }
        }

        // F-M17f (own-account mySubtitles fetch) REMOVED 08.09.2026: the strict F-M17a
        // search (imdb+season+episode+language) queries the SAME SubDL database that
        // mySubtitles reads from — own uploads are included in the search results and
        // a release match skips them. No extra 8000-item fetch needed; also F-M17f's
        // blanket (imdb, episode, lang) skip would block desired second releases.

        // F-M429 (operator order 03.11.2026): "Pack building first, then single uploads. On pack building
        // identified single uploads, remember the single upload for later."
        //
        // The pack is built and sent FIRST, out of the queued episodes of this run. Only afterwards do
        // the single uploads run — and they skip every position a pack of this run already carries,
        // because a second copy beside the container is exactly the duplicate F-M391 deletes again.
        // A pack that fails leaves its positions OUT of the set, so those singles go up in the normal
        // single phase: nothing is lost, the plan is remembered instead of assumed.
        if (packCoordinator != null && completeSeasons.Count > 0)
        {
            // F-M599: the fill phase (FillAsync) measured separately — it talks to the network, the
            // planning does not. Only that way can one see which of the two parts holds the time.
            var fuellTakt = System.Diagnostics.Stopwatch.StartNew();
            int fuellVersuche = 0;
            // F-M640 (operator 19.11.2026, after „Was a season pack built now?" — no, and in the log
            // only the candidate line stood for the season): here it is counted per season whether the
            // planning had a pair for it at all. Seasons without a pair get their one line further down.
            var geplantProStaffel = new Dictionary<(string ImdbId, int Season), int>();

            // F-M647 (operator order 20.11.2026: „one slot per pair"): ONE slot per pair, holding BOTH
            // sources. Until 12.2.0.8 two separate phases ran — first the SubDL packs, then the
            // tvst packs —, and the members were collected twice and judged twice.
            // Now the coordinator collects ONCE (FillAsync), and the pipeline sends from that to
            // EVERY source of the slot SIMULTANEOUSLY (SendAsync per source, Task.WhenAll).
            //
            // Which sources stand in the slot is decided by the run and the switches, not by the pair:
            //   • an arrival run does not pack at all — it uploads single and leaves the season to the
            //     next full, refetch or manual run (F-M680, formerly F-M424),
            //   • the second source depends on ITS upload switch (F-M495),
            //   • the source's "Packs" switch applies to BOTH directions (F-M719, formerly the global
            //     switch UploadSeasonPacks from F-M641 — it no longer exists since 23.11.2026).
            // F-M680 (operator order 22.11.2026: „Season packs only on refetch and manual runs —
            // and the same for all sources"): the slot no longer asks which KIND the run is. An
            // arrival run never arrives here with a scope anyway (above, F-M680), and for the sources only
            // the source switch applies. Thus the slot reports the same sources symmetrically for every
            // run in which packing happens at all — before, tvsubtitles.net was left out on every arrival run
            // although the run on 21.11.2026 at 09:58 built two SubDL packs.
            var slotQuellen = PackSlotSources();
            // F-M682: the REASON too names no source name any more — the registry says whom its
            // switch keeps out of the slot (formerly: a comparison against `PackEntity.TvSubtitlesSource`).
            var draussen = _sources.PackSlotExcluded();
            var tvstDraussen = draussen.Count == 0
                ? string.Empty
                : "the upload switch of " + string.Join(", ", draussen)
                    + " is off — nothing is built or sent for this source (F-M495)";

            var packPaare = PlanPacksFromStore(completeSeasons, sources: slotQuellen);

            // F-M645 (operator order 20.11.2026: „Definitely log tvst pack building and transmission
            // "): the phase names itself at the Normal level — with the number of pairs, the scope
            // and the sources of the slot, and if a source is not among them, with its reason. Before
            // it was completely silent when the upload switch of tvsubtitles.net was off.
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] PACK — one slot per pair (F-M647): {Count} pair(s) to build, {Seasons} complete season(s) in scope, sources {Sources}{Out}",
                packPaare.Count,
                completeSeasons.Count,
                string.Join(", ", slotQuellen),
                string.IsNullOrEmpty(tvstDraussen)
                    ? string.Empty
                    : $"; not in the slot: {tvstDraussen} (F-M645)");

            // F-M922: the phase gets its own word — „seeding" stood here although packs had long been
            // built, and the counter stood still.
            Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.SetPhase(upload: true, "packs");

            // F-M1010: decided once per season is enough — a language-independent reason
            // (missing episode, season spread over several releases) applies to all its pairs.
            var staffelnAusgeschlossen = new HashSet<(string ImdbId, int Season)>();

            // F-M1022: the phase measures itself BEFORE stage 2 is built.
            SeasonPackCoordinator.ResetPhaseStats();

            foreach (var (packImdb, packSeason, packLang, packHi) in packPaare)
            {
                geplantProStaffel[(packImdb, packSeason)] =
                    (geplantProStaffel.TryGetValue((packImdb, packSeason), out int schonGeplantSkip) ? schonGeplantSkip : 0) + 1;

                if (staffelnAusgeschlossen.Contains((packImdb, packSeason)))
                {
                    LogUtil.Detail(
                        _logger,
                        "[Sub Scribe] season pack — {Imdb} S{Season} [{Lang}]: skipped, the season is already ruled out this run (F-M1010).",
                        packImdb, packSeason, SeasonPack.LangTag(packLang, packHi));
                    continue;
                }

                // F-M640: the same counting for both sources — a season with one pair has its
                // line, it must not additionally report „nothing to pack" further down.
                geplantProStaffel[(packImdb, packSeason)] =
                    (geplantProStaffel.TryGetValue((packImdb, packSeason), out int schonGeplant) ? schonGeplant : 0) + 1;
                fuellVersuche++;
                // F-M922: the lookahead counts against its OWN set (the pairs), not against the
                // queue — otherwise the bar would stay at 0 % for hours with 590 pairs.
                Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Sync(
                    upload: true,
                    done: fuellVersuche,
                    total: Math.Max(packPaare.Count, 1));

                // F-M647/F-M648: COLLECT and JUDGE — ONCE per pair, for all sources of the slot.
                // Completeness, language, episode N, quality/frame rate and the provenance of the text
                // (F-M487) are content verdicts and apply to both sources jointly; HI and plain stay
                // separate, because the pair is a variant.
                long taktEntscheidung = System.Diagnostics.Stopwatch.GetTimestamp();
                // F-M1081: what the preparation of ONE pair (one language) requests before a track
                // goes out — the number F-M1080 could not see.
                long allocVorPlan = GC.GetTotalAllocatedBytes(false);
                var plan = await packCoordinator
                    .FillAsync(packImdb, packSeason, packLang, packHi, slotQuellen, runCt)
                    .ConfigureAwait(false);
                long entscheidungMs = (System.Diagnostics.Stopwatch.GetTimestamp() - taktEntscheidung)
                    * 1000 / System.Diagnostics.Stopwatch.Frequency;
                SeasonPackCoordinator.NoteFill(System.Diagnostics.Stopwatch.GetTimestamp() - taktEntscheidung);
                LogUtil.Detail(
                    _logger,
                    "[Sub Scribe-Probe] vorbereitung {Imdb} S{Season} [{Lang}] — {Ms} ms, {Mb:0.0} MB allocated, {Members} member(s), plan {Plan} (F-M1081)",
                    packImdb, packSeason, SeasonPack.LangTag(packLang, packHi),
                    entscheidungMs, (GC.GetTotalAllocatedBytes(false) - allocVorPlan) / 1048576.0,
                    plan?.Ordered.Count ?? 0, plan == null ? "none" : "yes");

                if (plan == null)
                {
                    if (packCoordinator.LastRefusalIndependentOfLanguage)
                    {
                        staffelnAusgeschlossen.Add((packImdb, packSeason));
                    }

                    if (!string.IsNullOrEmpty(packCoordinator.LastSkipReason))
                    {
                        // F-M648: the reason so far stood only on Detail (stored verdict). It belongs
                        // on the Normal level — a pair without container names its reason.
                        LogUtil.Normal(
                            _logger,
                            "[Sub Scribe] season pack — {Imdb} S{Season} [{Lang}]: nothing to build — {Reason}",
                            packImdb, packSeason, SeasonPack.LangTag(packLang, packHi), packCoordinator.LastSkipReason);
                    }
                    else if (!string.IsNullOrEmpty(packCoordinator.LastRefusal))
                    {
                        // F-M611: the reason already stands as a verdict in the store (refuse in the coordinator). Here
                        // it only says that this run does nothing more for it.
                        LogUtil.Detail(
                            _logger,
                            "[Sub Scribe] PACK — {Imdb} S{Season} [{Lang}] no pack this run ({Reason}); the verdict with the files' signature is stored (F-M611)",
                            packImdb, packSeason, SeasonPack.LangTag(packLang, packHi), packCoordinator.LastRefusal);
                    }

                    continue;
                }

                // F-M647: ONE slot per pair. The cadence is paid ONCE — the rate counts pairs, not
                // sources, otherwise it would halve with every second source (the same rule as F-M587
                // per track). The containers are fixed beforehand (FillAsync), the sending happens simultaneously.
                await _limiter.WaitForTransferSlotAsync(runCt).ConfigureAwait(false);
                int packVersatzMs = Math.Max(1, (int)(_limiter.TransferPauseMs() * 0.05));

                async Task<SeasonPackCoordinator.PackSend> PackVersand(string quelle, int index)
                {
                    // F-M587 pattern: a small offset instead of a simultaneous start — the first source goes out
                    // immediately, every further one after 0-5 % of the transfer cadence (at 400/h that is up to 0.45 s).
                    if (index > 0)
                    {
                        try
                        {
                            await Task.Delay(Random.Shared.Next(1, packVersatzMs + 1), runCt).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            return new SeasonPackCoordinator.PackSend(quelle, SeasonPackCoordinator.PackSendOutcome.LeftOpen, "run cancelled before the send");
                        }
                    }

                    try
                    {
                        return await packCoordinator.SendAsync(plan, quelle, runCt).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // A real abort (user stop, watchdog, restart) applies to the whole run.
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // F-M629/F-M647: an error at THIS source does not end the sending to the OTHER
                        // one. It comes back as a result so that Task.WhenAll does not tear into the
                        // sending of the other source in the middle of it.
                        _logger.LogWarning(
                            "[Sub Scribe] season pack {Imdb} S{Season} [{Lang}] — {Source} failed: {Msg}; the other source keeps going.",
                            packImdb, packSeason, SeasonPack.LangTag(packLang, packHi), quelle, ex.Message);
                        return new SeasonPackCoordinator.PackSend(quelle, SeasonPackCoordinator.PackSendOutcome.Failed, ex.Message);
                    }
                }

                var packLaeufe = new Task<SeasonPackCoordinator.PackSend>[slotQuellen.Count];
                for (int i = 0; i < slotQuellen.Count; i++)
                {
                    packLaeufe[i] = PackVersand(slotQuellen[i], i);
                }

                var packErgebnisse = await Task.WhenAll(packLaeufe).ConfigureAwait(false);

                LogUtil.Detail(
                    _logger,
                    "[Sub Scribe] PACK — {Imdb} S{Season} [{Lang}]: one slot, {Count} source(s) sent together with up to {Offset} ms offset (F-M647)",
                    packImdb, packSeason, SeasonPack.LangTag(packLang, packHi), slotQuellen.Count, packVersatzMs);

                bool geliefert = packErgebnisse.Any(e => e.Delivered);
                if (geliefert)
                {
                    _packAbsorbed.Add((packImdb, packSeason, packLang, packHi));

                    // F-M647/F-M594: the cadence anchor is set when a container really went out —
                    // a pair pays ONE slot, and the next slot measures from the end of this transfer,
                    // not from that of the previous single upload.
                    _limiter.MarkTransferDone();
                }

                // F-M648/F-M649: ONE line per pair for everything that did not go through — never one per
                // source. Excepted are only the results that have already written their line
                // themselves: the failed send stands as SEASON PACK FAILED on the error level.
                var offen = packErgebnisse
                    .Where(e => !e.Delivered && e.Outcome != SeasonPackCoordinator.PackSendOutcome.Failed)
                    .ToList();
                if (offen.Count == 0)
                {
                    continue;
                }

                var teile = packErgebnisse
                    .Where(e => e.Outcome != SeasonPackCoordinator.PackSendOutcome.Failed)
                    .Select(e => e.Delivered
                        ? $"{PackSourceName(e.Source)} sent"
                        : $"{PackSourceName(e.Source)}: {e.Detail}")
                    .ToList();
                // F-M648: ONE line per pair, both sources with their reason. No own
                // quotation marks around placeholders — the log writer sets them itself (LOGGING.md 1.11).
                bool gescheitert = packErgebnisse.Any(e => e.Outcome == SeasonPackCoordinator.PackSendOutcome.Failed);
                string packZeile = geliefert
                    ? "[Sub Scribe] season pack — {Imdb} S{Season} [{Lang}]: {Parts} (F-M648)"
                    : offen.Any(e => e.Outcome == SeasonPackCoordinator.PackSendOutcome.LeftOpen)
                        ? "[Sub Scribe] season pack — {Imdb} S{Season} [{Lang}]: no container, no verdict — {Parts}; the pair stays open and the next run takes it again (F-M649)"
                        : gescheitert
                            ? "[Sub Scribe] season pack — {Imdb} S{Season} [{Lang}]: no container — {Parts} (F-M647)"
                            : "[Sub Scribe] season pack — {Imdb} S{Season} [{Lang}]: nothing to build — {Parts}; the singles it was meant to carry go up in the single phase (F-M429, F-M648)";

                LogUtil.Normal(
                    _logger,
                    packZeile,
                    packImdb, packSeason, SeasonPack.LangTag(packLang, packHi),
                    string.Join("; ", teile));
            }

            // F-M640: every complete season gets EXACTLY one line. Before, a season for
            // which the planning had no open pair dropped silently out of the phase: the candidate stood in the log,
            // and never again afterwards — „already all up", „no pair open" and „skipped" looked the same.
            foreach (var staffel in completeSeasons.Keys)
            {
                if (geplantProStaffel.ContainsKey(staffel))
                {
                    continue;
                }

                LogUtil.PerItem(
                    _config.LogMode,
                    _logger,
                    "[Sub Scribe] season pack — {Imdb} S{Season}: nothing to pack from this run — the plan found no open pair for this season, so every pair is either already up or was refused earlier (F-M640).",
                    staffel.ImdbId, staffel.Season);
            }

            LogUtil.Detail(
                _logger,
                "[Sub Scribe] PACK — fill phase: {N} attempt(s) in {Ms} ms (F-M599)",
                fuellVersuche, fuellTakt.ElapsedMilliseconds);

            LogUtil.Normal(
                _logger,
                "[Sub Scribe] pack phase done — {Count} language(s) are carried by packs of this run; their singles go up beside the pack (F-M585).",
                _packAbsorbed.Count);
        }

        long packFertigMs = laufTakt.ElapsedMilliseconds;
        LogUtil.Detail(_logger, "[Sub Scribe] LAUF upload — pack phase done after {Ms} ms (F-M598)", packFertigMs);

        // F-M1022: where the time of the decisions went — the basis for stage 2.
        var phasen = SeasonPackCoordinator.PhaseStats();
        if (phasen != null)
        {
            LogUtil.Detail(_logger, "[Sub Scribe] pack phase profile (F-M1022): {Phasen}", phasen);
        }

        bool alleQuellenWeg = false; // F-M590: only when every source strikes does the run end

        // F-M596 (operator approval 18.11.2026): index instead of foreach and ONE lookahead — the extraction
        // of the next file runs while this one sends. `using` cleans it up at run end, also
        // on the abort path.
        using var vorlauf = new ExtractionLookahead();
        var itemTakt = System.Diagnostics.Stopwatch.StartNew();

        for (int itemIndex = 0; itemIndex < items.Count; itemIndex++)
        {
            // F-M1049: the slot carries the identifier; the object is fetched for this one pass
            // and dropped again afterwards. If the library no longer knows the entry,
            // it falls out of the run instead of ending it.
            var platz = items[itemIndex];
            var item = _libraryManager.GetItemById(platz.Id);
            if (item is null)
            {
                LogUtil.Detail(
                    _logger,
                    "[Sub Scribe] upload: library entry {Name} ({Id}) is gone — skipped (F-M1049).",
                    platz.Name, platz.Id);
                continue;
            }

            // F-M1224: the per-item content-hash memory starts empty for every medium. It is only an
            // in-run shortcut; the store remains the truth for the next run.
            _itemGedaechtnis.Clear();

            // F-M598: the previous item ran for that long — the number makes visible whether the time sits in
            // a single item (extraction, many tracks) or between the items.
            // F-M614 (operator question 18.11.2026: „Why don't we write the store per file at
            // the end?"): what the PREVIOUS item wrote now goes into the file. Until today
            // everything hung in the F-M602 bracket until run end — and a restart in the middle of a run
            // (happened twice on 18.11.) rolled the verdicts back: the same eight titles ran
            // 482, 483 and 484 through the title ladder again. FlushPending is a no-op when nothing
            // is open, so it costs a commit only for items with a write.
            Registry.Flush();

            LogUtil.Detail(_logger, "[Sub Scribe] LAUF upload — item {Index}/{Count} {Name} — previous item took {Ms} ms (F-M598)",
                itemIndex + 1, items.Count, item.Name, itemTakt.ElapsedMilliseconds);
            PhaseProbe.Start(_logger, itemIndex + 1, items.Count, item.Name);
            itemTakt.Restart();
            // F-M1170: the run only ends when EVERY upload-enabled source is out of it. One source that
            // stopped answering is no reason to drop the run — the others still carry it (operator
            // order 25.12.2026). This sits on the same lever as F-M590, but asks per source instead of
            // counting three tracks without an answer.
            if (!alleQuellenWeg)
            {
                var aktiveQuellen = _sources.Keys.Where(_sources.UploadOn).ToList();
                var draussen = aktiveQuellen.Where(k => !SourceAllowed(k)).ToList();
                if (aktiveQuellen.Count > 0 && draussen.Count == aktiveQuellen.Count)
                {
                    alleQuellenWeg = true;
                    LogUtil.Normal(
                        _logger,
                        "[Sub Scribe] upload: every active source is out of this run ({Sources}) — the run ends here (F-M1170).",
                        string.Join(", ", draussen));
                }
            }

            if (alleQuellenWeg)
            {
                break;
            }

            // User stop marker — check BEFORE doing any work.
            if (PipelineStopSignal.IsStopped(Plugin.Instance?.DataFolderPath ?? string.Empty, upload: true, runCt))
            {
                LogUtil.Normal(_logger, "[Sub Scribe] upload: user stop requested — finishing current run.");
                summary.StopRequested = true;
                break;
            }

            // F-M111: queue-driven — only queued items are worked (seeder owns admission).
            if (QueueFilter != null && !QueueFilter.Contains(item.Id.ToString()))
            {
                continue;
            }

            runCt.ThrowIfCancellationRequested();
            watchdog.Heartbeat();
            idx++;
            if (idx == 1)
            {
                // F-M919: see DownloadPipeline — the phase stands as a word in the status block.
                Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.SetPhase(upload: true, "upload");
                // F-M922: back to the queue denominator — the lookahead had set it to the number of
                // pairs, and without this line the submission would afterwards stand against 590 instead of 244.
                if (warteschlange > 0)
                {
                    Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Sync(
                        upload: true,
                        done: Math.Max(0, idx - 1),
                        total: warteschlange);
                }

            }

            // Fine-grained progress: item start + item done (per-stream uploads report in between)
            MeldeFortschritt(progress, idx, summary, (idx - 1 + 0.05) / Math.Max(items.Count, 1) * 100);

            string? mediaPath = item.Path;
            if (string.IsNullOrWhiteSpace(mediaPath))
            {
                // F-M255: a skipped item is named, not silently dropped.
                LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe] SKIP {Name} — item has no file path", item.Name);
                continue;
            }

            // F-M88c: FIRST check — if this media file is already upload-complete, skip it
            // entirely without touching the OSHash cache, ffprobe, streams, or directory listings.
            // MediaHashFor is deliberately NOT called here for settled files.
            //
            // F-M499 (measured 15.11.2026, 16:17 in the live run): "upload-complete" was read
            // SOURCE-BLIND here — the file mark came from the SubDL uploads, tvsubtitles had
            // no track yet on the same files, and the pipeline threw away all 27 episodes
            // the seeder had queued per source ("[Sub Scribe] SKIP {File} — upload file-complete",
            // at run end "0 uploaded"). The same question F-M499 asks per source in the queue applies
            // at the head of the run: something is skipped only when NO source is still open.
            //
            // The sources are the same ones the chain starts (switch AND
            // configuration, in a dry run only the switch — F-M496). A run without a switched-on
            // source skips nothing: then there is no mark that could count as "done".
            // F-M509: the media kind is not yet resolved HERE (it comes from TMDb further down). It
            // is therefore not guessed: without it both addresses of the family stay open, and a
            // file only counts as done when BOTH have it. That can only lead to one item too many in the run,
            // never to an omitted one — the chain itself asks afterwards with the real media kind.
            // F-M544 (16.11.2026): the media kind stands on the item — it is read here, not guessed.
            // F-M509 left both addresses of the family open without a media kind („rather one line too many"),
            // and measured on 16.11. that cost the whole stock: 80 of the 92 files with an open source
            // stood as „still open: tvsubtitles, moviesubtitles" in the log — series for which
            // moviesubtitles.org never gets a mark, because we do not upload series there. Those
            // files thus never became „done" and returned in every cycle. Now
            // the item decides: episode ⇒ series, movie ⇒ film; everything else stays unknown and keeps the
            // cautious reading of F-M509.
            bool? medienart = item switch
            {
                Episode => true,
                Movie => false,
                _ => (bool?)null,
            };

            // F-M546: which sources have queued THIS item?
            _queuedSourcesForItem = null;
            if (QueueFilterBySource != null && QueueFilterBySource.Count > 0)
            {
                string itemId = item.Id.ToString();
                var gemeldet = new HashSet<Configuration.SubtitleProvider>();
                foreach (var paar in QueueFilterBySource)
                {
                    if (paar.Value.Contains(itemId))
                    {
                        gemeldet.Add(paar.Key);
                    }
                }

                if (gemeldet.Count > 0)
                {
                    _queuedSourcesForItem = gemeldet;
                }
            }

            string? earlyHash = Registry.GetMediaHash(mediaPath);
            var quellen = UploadSources(medienart);

            // ============================================================
            // F-M576 (operator finding 17.11.2026: „Certainly not gigabytes of extractions and
            // hundreds of db accesses"): the CHEAP HEAD EXIT returns.
            // 12.1.12.203 jumped out here with ONE look (GetMediaHash + IsSubtitlesUploaded,
            // line 481-492, „without touching the OSHash cache, ffprobe, streams, or directory
            // listings"). The port replaced that with GetMediaStreams, the position accounting per
            // source and one verdict per text track: with 58 tracks that is 58 store lookups — for
            // EVERY file of the library in EVERY cycle. Measured on 17.11.2026 (.449): 1,415
            // files, 16,395 writes and 139 ffmpeg passes (94 GB read) for 155
            // uploads.
            //
            // The per-source completion stamp stands in the media row (F-M557); ONE look at it
            // answers the same question the head proves per position below. The signature is
            // NOT passed along here: it changes only with the (language, HI) pairs of the file, and
            // those change only with the file — and that then has a new hash. The stamp is
            // therefore only valid as long as it belongs to the same file.
            //
            // The sidecar stays checked — the gap of F-M556 must not come back. The
            // directory listing itself is dropped when the directory is older than the youngest
            // stamp: then nothing can have been added since completion.
            // ============================================================
            if (quellen.Count > 0 && !string.IsNullOrEmpty(earlyHash)
                && quellen.All(quelle => Registry.IsCompleteFor(earlyHash, quelle, null)))
            {
                bool seitenwagenMoeglich = true;
                if (Registry.NewestCompletionStamp(earlyHash) is { } stempelZeit)
                {
                    try
                    {
                        var verzeichnis = Path.GetDirectoryName(mediaPath);
                        seitenwagenMoeglich = string.IsNullOrEmpty(verzeichnis)
                            || Directory.GetLastWriteTimeUtc(verzeichnis) > stempelZeit;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // A directory that cannot be read is no proof for "nothing
                        // added" — then it is asked, not assumed.
                        seitenwagenMoeglich = true;
                    }
                }

                bool seitenwagenOffenFrueh = false;
                if (seitenwagenMoeglich)
                {
                    var loseKandidatenFrueh = FindLooseSrts(mediaPath);
                    seitenwagenOffenFrueh = loseKandidatenFrueh.Count > 0
                        && quellen.Any(quelle => QueuedForSource(quelle)
                            && SidecarsNeedWorkFor(loseKandidatenFrueh, earlyHash, quelle, Registry));
                }

                if (!seitenwagenOffenFrueh)
                {
                    summary.SkippedItems++;
                    summary.FilesSkipped++;
                    summary.SettledItems++;
                    LogUtil.PerItem(
                        _config.LogMode,
                        _logger,
                        "[Sub Scribe] SKIP {File} — stamped complete for every source, no stream read (F-M576)",
                        Path.GetFileName(mediaPath));

                    continue;
                }
            }

            // F-M554: the tracks this file really has — not only those the store knows.
            // The same counting as further below (F-M5): position within the subtitle tracks,
            // and a forced sidecar is no upload work (F-M246/F-M284).
            var kopfAlleSubs = _mediaSourceManager.GetMediaStreams(item.Id)?
                .Where(s => s.Type == MediaStreamType.Subtitle && !s.IsExternal)
                .ToList() ?? new List<MediaStream>();
            var kopfPositionen = kopfAlleSubs
                .Where(Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsDialogueStream)
                .Select(s => kopfAlleSubs.FindIndex(x => x == s))
                .Where(p => p >= 0)
                .Distinct()
                .ToList();
            // F-M557/F-M559/F-M562 (operator correction 17.11.2026: „Isn't the goal generally to write the
            // verdict? A gap again already?"): the accounting PER SOURCE, here — before
            // any work, from the store. It is counted PER TRACK, not per (language, HI) pair: the
            // verdicts in the store stand per position, and the head proves further below at the same
            // positions that „every text track rejected" applies (F-M541). The pair version asked with a
            // different key and kept 22 mst files open although every track had a verdict.
            // A track is decided when this source has uploaded it, a rejection verdict
            // stands, or the provenance is known (IsEmbedTerminalFor — ONE rule, three callers).
            var kopfPosen = kopfAlleSubs
                .Where(Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsDialogueStream)
                .Select(s => (
                    Position: kopfAlleSubs.FindIndex(x => x == s),
                    Language: Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical(s.Language) ?? string.Empty,
                    Hi: Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsHearingImpairedStream(s)))
                .Where(p => p.Position >= 0)
                .ToList();
            var kopfSignatur = Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry.PositionSignatureOf(kopfPosen);
            foreach (var quelle in quellen)
            {
                var offen = Registry.OpenPositionsFor(earlyHash, quelle, kopfPosen.Select(p => p.Position));
                if (kopfPosen.Count > 0 && offen.Count == 0)
                {
                    Registry.MarkCompleteFor(earlyHash, quelle, kopfSignatur);
                    LogUtil.PerItem(
                        _config.LogMode,
                        _logger,
                        "[Sub Scribe] {File} — {Tracks} track(s), 0 open — stamp for {Source} (F-M559)",
                        Path.GetFileName(mediaPath),
                        kopfPosen.Count,
                        Api.Endpoints.Provenance.Name(quelle));
                }
                else if (offen.Count > 0)
                {
                    LogUtil.PerItem(
                        _config.LogMode,
                        _logger,
                        "[Sub Scribe] {File} — {Open} of {Tracks} track(s) open for {Source}: {List} (no stamp, F-M559)",
                        Path.GetFileName(mediaPath),
                        offen.Count,
                        kopfPosen.Count,
                        Api.Endpoints.Provenance.Name(quelle),
                        string.Join(", ", offen.Take(8).Select(x => "s" + x.ToString(System.Globalization.CultureInfo.InvariantCulture))));
                }
            }

            var offeneQuellen = quellen
                .Where(quelle => !Registry.IsCompleteFor(earlyHash, quelle, kopfSignatur))
                .ToList();
            if (quellen.Count > 0 && offeneQuellen.Count == 0)
            {
                // F-M556 (finding 16.11.2026): the embedded tracks can be done while
                // a LOOSE SIDECAR next to the file is still open. The enqueuer asks both and
                // therefore enqueues; this head knew only the embedded tracks and threw the
                // item away in EVERY cycle (measured in the 21:28 cycle: 292 discards, 0 uploads, and
                // the sidecar was never sent). Now the same rule applies here as there —
                // ONE question, two callers (SidecarsNeedWorkFor), and only the sources that
                // queued this item too keep it open.
                var loseKandidaten = FindLooseSrts(mediaPath);
                bool seitenwagenOffen = loseKandidaten.Count > 0
                    && quellen.Any(quelle => QueuedForSource(quelle)
                        && SidecarsNeedWorkFor(loseKandidaten, earlyHash, quelle, Registry));

                if (!seitenwagenOffen)
                {
                    summary.SkippedItems++;
                    summary.FilesSkipped++;
                    LogUtil.PerItem(
                        _config.LogMode,
                        _logger,
                        "[Sub Scribe] SKIP {File} — upload file-complete for every upload source ({Sources})",
                        Path.GetFileName(mediaPath),
                        string.Join(", ", quellen.Select(Api.Endpoints.Provenance.Name)));

                    continue;
                }

                LogUtil.PerItem(
                    _config.LogMode,
                    _logger,
                    "[Sub Scribe] keeping {File} — embedded tracks are settled, but {Count} loose sidecar(s) still need a source (F-M556)",
                    Path.GetFileName(mediaPath),
                    loseKandidaten.Count);
            }

            if (offeneQuellen.Count > 0)
            {
                // The reason belongs in the run: a file that is done for one source is not
                // for the other, and exactly this line was missing when the run said "0 uploaded".
                LogUtil.Detail(
                    _logger,
                    "[Sub Scribe] {File} — still open: {Sources} (F-M499)",
                    Path.GetFileName(mediaPath),
                    string.Join(", ", offeneQuellen.Select(Api.Endpoints.Provenance.Name)));
            }

            // F-M60 REMOVED (operator order 08.10.2026: "Then please drop file-retry in code and gui.
            // Sole task database refresh."). The file-missing give-up is no longer the
            // pipeline's job: the SEEDER already refuses an item whose file is gone
            // (ScribeSeeder.Scan: `!File.Exists(mediaPath)` -> continue), so a dead catalog entry
            // never reaches this loop, and what the counter used to clean up — the registry rows and
            // the OSHash entry of a vanished file — is now the DATABASE REFRESH's phase 3b
            // (PruneMissingPathMediaAndSubtitles, behind the same RootsUsable fail-safe as its
            // neighbours). Keeping a second, slower owner here is what the order removes.
            //
            // The ONE check that stays is the bare existence read below: it is not a give-up, it is
            // the loop's precondition — the path is used for hashing and probing, and a file that
            // vanishes BETWEEN seeding and this run must be reported as a failure rather than
            // crashing the run in the middle of it.
            if (!File.Exists(mediaPath))
            {
                summary.Failed++;
                ReportOutcome(item, ItemOutcome.RealFailure);
                LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe] FILE MISSING {File} — vanished between seeding and this run", Path.GetFileName(mediaPath));

                continue;
            }

            // F-M61: path-independent dedup key — OSHash of the video content, computed ONCE
            // per item per run (~128 KiB read). Survives restarts, moves and renames, unlike
            // the previous mediaPath key that Load() could not rebuild after a restart.
            // F-M88c/d: served from the central oshash-cache.json while the fingerprint
            // (size+mtime) matches and the OshashRefresh cadence (Never/Always/Weekly/
            // Monthly/Yearly) trusts the entry.
            string? mediaHash = MediaHashFor(mediaPath);

            // F-M22 (defect fixed 02.10.2026): this upsert runs per item, ahead of the upload
            // dry-run exit below — so a dry run wrote rows for items it only described. Held back
            // like its counterpart on the download side; the hash is still computed, because the
            // candidate path needs it either way.
            if (!string.IsNullOrEmpty(mediaHash) && !_config.DryRun)
            {
                Registry.MarkAndFlush(() => Registry.EnsureFile(mediaHash, item.Id.ToString("D"), mediaPath));
            }

            // Per-item outcome flags for the file-level counters on the status card.
            bool itemUploadedThisRun = false;
            bool itemHadCandidates = false;
            bool itemHadFailures = false; // F-M88c: do not mark file complete if any candidate failed

            // F-M34/M35: skip filters
            string? skip = skipFilter.GetSkipReason(mediaPath);
            if (skip != null)
            {
                summary.SkippedItems++;
                summary.SkippedByFilter++;
                summary.FilesSkipped++; // Fully skipped file for the status card
                LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe] SKIP {File} — {Reason}", Path.GetFileName(mediaPath), skip);

                continue;
            }

            // F-M66/F-M151: id resolution in ONE pass. Raw JF ids first, then the
            // optional upload ID quality gate (default ON) validates/corrects them
            // against TMDB. An item that stays unresolvable is skipped for this run and
            // retried by the next one: the give-up budget was REMOVED (operator order
            // 08.10.2026, "please delete the id resolution retries as well"), so the ladder
            // re-runs instead of retiring the item.
            var (imdbId, tmdbIdRaw, season, episode, isSeries) = ResolveIdsRaw(item);


            // F-M190 (24.09.2026, user decision): the FILE NAME is authoritative
            // for the media type and the season/episode numbers. An episode that
            // lives in a library typed "movies" is imported by Jellyfin as a
            // Movie, so class-based detection searches TMDB for a FILM named
            // after the episode ("Norway No How" instead of series "Best
            // Medicine") and finds nothing. Same rule the movies2 watchdog used.
            var parsedName = MediaNameParser.Parse(mediaPath);
            if (parsedName.IsSeries && !isSeries)
            {
                isSeries = true;
                season = parsedName.Season ?? season;
                episode = parsedName.Episode ?? episode;
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[Sub Scribe] {File}: file name marks a series (S{Season}E{Episode}) while Jellyfin reports no series — resolving as series.",
                    Path.GetFileName(mediaPath), parsedName.Season ?? 0, parsedName.Episode ?? 0);
            }

            // Title for the API search: for a series the SERIES name is required,
            // never the episode title. Jellyfin knows it for a real Episode; for a
            // mis-typed one the file name carries it.
            // F-M231/F-M217 (02.12.2026, Trinity): the FILE NAME's title wins for a series,
            // exactly as in the download pipeline. The Jellyfin series name is the value that
            // may itself be pinned to the wrong show (Trinity.2026 sat under "Trinity Blood"),
            // and a lookup keyed on it can only confirm the mistake — it answered
            // "strict title+year test found no hit for \"Trinity Blood\" (2026)" while the
            // file name's "Trinity" + 2026 would have matched tmdb 294607 exactly.
            string searchTitle =
                isSeries
                    ? (parsedName.IsSeries && parsedName.Title is { Length: >= 2 } parsedTitle
                        ? parsedTitle
                        : (item as Episode)?.Series?.Name ?? item.Name)
                    : item.Name;
            // Same source for BOTH halves of the pair: title and year must come from the file
            // name, never one from the name and one from Jellyfin — a mixed pair ("Trinity
            // Blood" + 2026) cannot exist and therefore never confirms anything.
            int? searchYear =
                parsedName.Year
                ?? ((item as Movie)?.ProductionYear is int py ? py
                    : (item as Episode)?.Series?.ProductionYear is int sy ? sy
                    : null);

            // F-M231 (27.09.2026, user decision "We always test the jfs id against tmdb"): the
            // FILE NAME's year wins for the id test. Jellyfin takes its year from the same
            // metadata that may be pinned to the wrong title, so asking with Jellyfin's year
            // can only confirm the mistake (Mayday: nfo year 2003 vs. name year 2026 — the
            // test needs 2026 to see the film at all). A name without a year keeps JF's.
            int? idTestYear = parsedName.Year ?? searchYear;

            // F-M203 (25.09.2026, user decision "TMDb key becomes mandatory, only series
            // refuse"): without a TMDB key the id resolution that guarantees a SHOW id
            // cannot run, and a series uploaded with Jellyfin's own ids would carry an
            // EPISODE id in the series slot (measured on the test library: every
            // mis-typed episode carries an episode id in BOTH provider fields). So a
            // SERIES is refused outright — fail-closed, reported, requeued. A FILM may
            // still upload: Jellyfin's film ids are the film's own ids, nothing is
            // mis-slotted, and the plugin stays usable for film-only libraries.
            // F-M191 (24.09.2026, user decision): a SERIES item needs SHOW-level ids —
            // TMDB and SubDL expect the tvshow id plus season/episode, never an episode
            // id. Jellyfin's provider ids for a mis-typed episode carry EPISODE ids in
            // both fields (measured: Tmdb 6676484 = S1E1, Imdb tt38949652 = S1E10 of the
            // SAME show), and /tv/{id} answers 404 for them — the old code kept them
            // silently, so the upload metadata carried an episode id where the series id
            // belongs, and the conflict report could never fire. Placed AFTER the name
            // detection (so name-detected series are covered too) and BEFORE the gate,
            // which then validates show-level ids instead of episode ids.
            //
            // F-M202 (25.09.2026): season/episode come from the parsed FILE NAME — they are
            // what lets an episode id be PROVEN against a candidate show.
            if (isSeries)
            {
                var (nlImdb, nlTmdb) = await _tmdb.NormalizeSeriesLevelIdsAsync(
                    imdbId, tmdbIdRaw, searchTitle, searchYear, season, episode, runCt).ConfigureAwait(false);
                imdbId = nlImdb;
                tmdbIdRaw = nlTmdb;
            }

            // F-M231 (27.09.2026, user decision "We always test the jfs id against tmdb"):
            // ALWAYS test Jellyfin's ids against TMDb by TITLE and YEAR. The pair check
            // inside ResolveAndValidateIdsAsync is tautological (it asks whether the two
            // ids describe the same entity, which a wrongly pinned pair does), so on its
            // own it confirms an item whose metadata points at the wrong title.
            var verified = await _tmdb.VerifyIdsAgainstTmdbAsync(imdbId, tmdbIdRaw, searchTitle, idTestYear, isSeries, runCt).ConfigureAwait(false);
            if (verified.Corrected)
            {
                imdbId = verified.Imdb;
                tmdbIdRaw = verified.Tmdb;
                isSeries = verified.IsSeries;
            }

            string title = searchTitle;
            int? year = searchYear;
            var (correctedImdb, correctedTmdb) = await _tmdb.ResolveAndValidateIdsAsync(imdbId, tmdbIdRaw, title, year, isSeries, runCt).ConfigureAwait(false);
            if (correctedImdb != null || correctedTmdb != null)
            {
                imdbId = correctedImdb ?? imdbId;
                tmdbIdRaw = correctedTmdb ?? tmdbIdRaw;
            }
            else
            {
                imdbId = null;
                tmdbIdRaw = null;
            }

            if (string.IsNullOrWhiteSpace(imdbId))
            {
                // No 60 s wait; go straight to the TMDB ladder when JF ids are empty.
                if (string.IsNullOrWhiteSpace(imdbId) && !string.IsNullOrWhiteSpace(tmdbIdRaw) && _tmdb.IsConfigured)
                {
                    imdbId = await _tmdb.ResolveImdbAsync(tmdbIdRaw, isSeries, runCt).ConfigureAwait(false);
                }

                if (string.IsNullOrWhiteSpace(imdbId) && _tmdb.IsConfigured)
                {
                    string ladderTitle = searchTitle;
                    int? ladderYear = searchYear;

                    // F-M190: for a name-detected series the type may still be
                    // wrong (Jellyfin said Movie) — ask TMDB WITHOUT a type
                    // assumption so its answer decides, and take the ids from
                    // that same hit. Falls back to the type-specific title
                    // search when the multi-search finds nothing.
                    var multi = await _tmdb.ResolveByMultiSearchAsync(ladderTitle, ladderYear, isSeries, runCt).ConfigureAwait(false);
                    if (multi.Found)
                    {
                        imdbId = multi.Imdb;
                        tmdbIdRaw = multi.Tmdb;
                        if (multi.IsSeries != isSeries)
                        {
                            isSeries = multi.IsSeries;
                            LogUtil.PerItem(_config.LogMode, _logger,
                                "[Sub Scribe] {File}: TMDB resolved this as a {Kind} — type corrected.",
                                Path.GetFileName(mediaPath), multi.IsSeries ? "series" : "movie");
                        }
                    }
                    else
                    {
                        (imdbId, tmdbIdRaw) = await _tmdb.ResolveImdbByTitleAsync(ladderTitle, ladderYear, isSeries, runCt).ConfigureAwait(false);
                    }
                }

                if (string.IsNullOrWhiteSpace(imdbId) && string.IsNullOrWhiteSpace(tmdbIdRaw))
                {
                    summary.SkippedNoImdb++;
                    summary.FilesSkipped++;
                    if (_config.LogMode >= LogLevelMode.Verbose)
                    {
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe] SKIP {File} — no-imdb (TMDB ladder failed) — requeued, not-found +1",
                            Path.GetFileName(mediaPath));
                    }

                    continue;
                }
            }

            bool idsOk = !string.IsNullOrWhiteSpace(imdbId)
                         && (!isSeries || (season >= 0 && episode >= 0));
            if (!idsOk)
            {
                summary.SkippedNoImdb++;
                summary.FilesSkipped++; // Fully skipped file for the status card
                LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe] SKIP {File} — no-imdb/no-season-ep (TMDB ladder)", Path.GetFileName(mediaPath));
                continue;
            }

            // (user decision 12.09.2026): IMDb present, TMDB missing → one
            // /find-by-imdb lookup so the upload carries tmdb_id metadata on SubDL.
            // Never blocking: null result = upload proceeds with imdb alone.
            if (string.IsNullOrWhiteSpace(tmdbIdRaw) && !string.IsNullOrWhiteSpace(imdbId) && _tmdb.IsConfigured)
            {
                string? tmdbBackfilled = await _tmdb.ResolveTmdbByImdbAsync(imdbId, runCt).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(tmdbBackfilled))
                {
                    tmdbIdRaw = tmdbBackfilled;
                }
            }

            // ============================================================
            // F-M69 (user decision 09.09.2026 "extract all languages per file
            // first, ONE comma-separated search, find all doubles from it"):
            // three-phase item processing. Phase 1 screens ALL streams + loose
            // SRTs LOCALLY (extraction, QA, dedup, F-M68 reject store) with ZERO
            // API calls. Phase 2 makes exactly ONE batched search call with the
            // comma-separated language list of the survivors. Phase 3 uploads the
            // streams that are not already on SubDL. Before F-M69 every stream
            // cost its own search request (Fauda S05E02: 30 streams = 30 searches);
            // now a whole item costs ONE search (30x fewer requests per item).
            // ============================================================

            // F-M3: only items with embedded TEXT subtitle streams.
            // IsExternal filters out loose .srt files JF mixes into the stream
            // list — ffmpeg extraction only works on container streams.
            // F-M246/F-M284: a FORCED track is not the film's subtitle — it carries only the lines
            // of foreign-language scenes, so there is nothing worth publishing. The question is
            // asked through the ONE predicate (SidecarNaming.IsDialogueStream), which the seeder's
            // prefilter and the language gate ask as well.
            // NOTE: allSubs stays UNFILTERED for the position lookup below — ffmpeg's 0:s:N
            // counts every subtitle stream including the forced and the bitmap ones, so the
            // index must be computed against the whole list.
            // F-M1218: the per-stream loop must reuse the same snapshot the head already built.
            // Recomputing the stream list here can return a different enumeration and silently drop
            // a stream the head counted as open (no SKIP, no DUE, no verdict — permanent "no stamp").
            var allSubs = kopfAlleSubs;
            var textStreams = allSubs
                .Where(Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsDialogueStream)
                .ToList();

            // ============================================================
            // F-M5: ONE ffmpeg pass for every text stream of this file, before the
            // per-stream loop. The single pass exists because the cost of the
            // per-stream shape is re-reading the whole container: "to avoid re-reading
            // large CIFS files". The C# port lost it and extracted per stream, so
            // ffmpeg reopened a ~1 GB file once per stream. Measured on prod
            // 28.09.2026 (upload run 15:24, 90 items, median item 11 s): the only
            // four items over 10 min were the stream-rich ones — 29 streams 31 min,
            // 33 streams 26 min, 83 streams 21 min, 33 streams 10 min — because
            // extraction re-read the container for each one. 81 files in the library
            // carry 80+ subtitle streams.
            // ============================================================
            var textPositions = textStreams
                .Select(s => allSubs.FindIndex(x => x == s))
                .Where(p => p >= 0)
                .Distinct()
                .OrderBy(p => p)
                .ToList();

            // ============================================================
            // F-M577 (operator decision 17.11.2026, variant B: „first check whether the file
            // is there at all"): a track whose extraction failed is recorded as
            // a refusal in the EXISTING store — reason `extraction-failed`, no new field,
            // no schema step. That settles the track: the file can get its completeness
            // mark, and the cheap head exit skips it. After
            // `ExtractRetryAfter` (7 days) the refusal counts as stale, and the track gets
            // its next attempt — without anyone having to delete anything.
            // ============================================================
            var gesperrtePositionen = new List<int>();
            if (textPositions.Count > 0)
            {
                var offenePositionen = new List<int>(textPositions.Count);
                foreach (int position in textPositions)
                {
                    if (Registry.EmbedRejectedReason(mediaHash, position) == RejectReason.ExtractionFailed
                        && !Registry.ExtractRejectIsStale(mediaHash, position, ExtractRetryAfter))
                    {
                        gesperrtePositionen.Add(position);
                        continue;
                    }

                    offenePositionen.Add(position);
                }

                if (gesperrtePositionen.Count > 0)
                {
                    LogUtil.PerItem(
                        _config.LogMode,
                        _logger,
                        "[Sub Scribe] {File}: {Parked} of {All} text stream(s) parked after an extraction failure ({List}, F-M577)",
                        Path.GetFileName(mediaPath),
                        gesperrtePositionen.Count,
                        textPositions.Count,
                        string.Join(", ", gesperrtePositionen.Take(8).Select(x => "s" + x.ToString(System.Globalization.CultureInfo.InvariantCulture))));
                    textPositions = offenePositionen;
                }
            }

            // ============================================================
            // F-M904 (operator decision 04.12.2026, verbatim: „Track level is enough. We filter
            // the duplicates ourselves, the rest subdl tvst mst recognises itself" and „We do not need pair
            // level for single subs"): ONE question, and on the track.
            // Finding 04.12.2026, 08:33 on Lupin S04E06: the head reported „11 of 42 track(s) open for
            // tvsubtitles", and immediately afterwards the same file fell out here as „settled" — the
            // PAIR side said „no source wants any more", and ArePositionsTerminal counts source-blind
            // only status Uploaded/Rejected. Eleven tracks thus stood there without a mark while the file
            // was discarded before any work; the same tracks went up only in the run at 21:29.
            // Since F-M904 this brake asks the same as the send path: open is what
            // OpenPositionsFor reports as open for a switched-on source (IsEmbedTerminalFor —
            // uploaded, rejected, provenance known, or refused by the source).
            // Two tracks of the same language are no reason to wait: the operator filters
            // duplicates himself, and the sources recognise their own entries again.
            // This one brake replaces the earlier second exit „all tracks were discarded"
            // (F-M541) together with its pair follow-up (F-M584, operator order 06.12.2026: „1774 samt
            // F-M584 line out"): a discarded track is a final state for EVERY source
            // (IsEmbedTerminalFor), so this line already covers the situation „everything discarded" — the
            // second exit was dead code after that and the only remaining pair question in the head.
            // ============================================================
            bool settledPositions = textPositions.Count > 0
                && (quellen.Count == 0
                    || quellen.All(quelle => Registry.OpenPositionsFor(mediaHash, quelle, textPositions).Count == 0));
            if (settledPositions)
            {
                // F-M613 (operator decision 18.11.2026: „the former" — the pump runs permanently
                // one file ahead): here too the lookahead is registered. Exactly this line was missing:
                // 541 skips per run, and the pump never got an order because it was only registered after a
                // real extraction. It ran empty, and the next file that
                // really had to extract started cold (measured: 2 of 34 extractions from the
                // lookahead).
                MeldeVorlauf(vorlauf, items, itemIndex, runCt);
                summary.SettledItems++;
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[Sub Scribe] SKIP {File} — item settled before extraction (every text stream has its end state for every switched-on source, F-M539/F-M904)",
                    Path.GetFileName(mediaPath));
                continue;
            }

            if (textPositions.Count == 0 && gesperrtePositionen.Count > 0)
            {
                summary.SettledItems++;
                LogUtil.PerItem(
                    _config.LogMode,
                    _logger,
                    "[Sub Scribe] SKIP {File} — every open text stream is parked after an extraction failure, no ffmpeg pass (F-M577)",
                    Path.GetFileName(mediaPath));
                continue;
            }

            // F-M1077: head completed (hash, source situation, inspection of the tracks) — before the extraction.
            PhaseProbe.Mark(_logger, "kopf");

            // F-M596: either the brought-forward result of this file or a fresh extraction.
            var (extracted, batchExit, ausVorlauf) = await vorlauf
                .TakeOrExtractAsync(mediaPath, textPositions, _ffmpegPath, _logger, _config, runCt)
                .ConfigureAwait(false);
            PhaseProbe.Mark(_logger, "extraktion");

            // When the one-pass call failed as a whole (non-zero exit, spawn error or
            // exception), a null per stream is a SUSPICION, not a verdict — ffmpeg never
            // got to write those files. Then every stream that came back empty is retried
            // individually, because a partial loss would otherwise be recorded as a real
            // extraction failure and the stream would be reported as failed forever.
            // Exit 0 means ffmpeg read every requested stream and some simply carried no
            // text: those nulls are verdicts and must NOT be retried.
            bool retryPerStream = batchExit != 0;
            if (textPositions.Count > 0)
            {
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[Sub Scribe] extraction: {Count} text stream(s) in ONE ffmpeg pass for {File} (exit {Exit}){Note}",
                    textPositions.Count, Path.GetFileName(mediaPath), batchExit,
                    retryPerStream ? " — per-stream retry for empty streams"
                    : ausVorlauf ? " — from the look-ahead (F-M596)" : string.Empty);
            }

            // F-M596: now bring the next steps forward. The extraction reads only one file and
            // writes text files into a temporary directory — everything that counts, sends or
            // writes to the store stays here in its place.
            //
            // ADDENDUM 18.11.2026 („Unbedingt", after the measurement 2 of 26 hits): no longer only the
            // next file registered, but up to three. The head exit regularly skips
            // files whose tracks are settled in the store; a lookahead for exactly such a file was
            // wasted, and the next one that really ran started cold at ~8 s. The pump works
            // off the registrations one after another (never two ffmpeg at once) and throws away what
            // meanwhile falls out of the plan.
            if (!retryPerStream)
            {
                MeldeVorlauf(vorlauf, items, itemIndex, runCt);
            }

            // Phase 1 candidates: (kind, stream/loose-data, lang, srtContent)
            // F-M71: HearingImpaired rides along — SDH streams upload with hi=true.
            var phase1 = new List<(bool IsLoose, MediaStream? Stream, int SubPos, string LoosePath, string Lang, string Srt, bool HearingImpaired, bool Forced)>();
            int looseSeen = 0, embeddedSeen = 0;

            foreach (var stream in textStreams)
            {
                runCt.ThrowIfCancellationRequested();
                watchdog.Heartbeat();
                // ffmpeg's 0:s:N numbering counts ALL subtitle streams (text + bitmap),
                // so the position must be computed against the unfiltered list
                int subPos = allSubs.FindIndex(s => s == stream);
                if (subPos < 0)
                {
                    // F-M255: the stream could not be located in the unfiltered list — without this
                    // line the position simply vanished from the run.
                    LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe] SKIP {File} — subtitle stream not in the unfiltered list", Path.GetFileName(mediaPath));
                    continue;
                }

                // F-M10: language mapping — 'und' (undefined) streams resolve via
                // F-M74 detection (tickbox UploadResolveUnd): detected language replaces
                // the tag; without the tickbox every 'und' stream is
                // removed from the upload set.
                string rawLang = stream.Language ?? string.Empty;
                // A NULL/empty tag means exactly what 'und' means (F-M261)
                // (movies2-sub-uploader.py: tags.get('language', 'und')). Before this fix
                // untagged streams (The.Hawk: 40 per file) fell through MapToSubdl → null
                // and were silently skipped without ever learning a pair → permanent walk.
                bool isUnd = string.IsNullOrWhiteSpace(rawLang)
                    || rawLang.Equals("und", StringComparison.OrdinalIgnoreCase)
                    || rawLang.Equals("undefined", StringComparison.OrdinalIgnoreCase);
                string? lang = null;

                if (isUnd)
                {
                    if (!_config.UploadResolveUnd)
                    {
                        summary.SkippedStreams++;
                        summary.RejectedCandidates++; // F-M286
                        LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe] SKIP {File}: untagged stream s{Pos} — resolve-und disabled",
                            Path.GetFileName(mediaPath), subPos);
                        // One row, one verdict: the stream is rejected with und-off. There is no
                        // second "settled" row to keep in sync — terminality is derived from this one.
                        Registry.MarkAndFlush(() => Registry.MarkEmbed(
                            mediaHash, subPos, "UN", Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsHearingImpairedStream(stream),
                            SubtitleStatus.Rejected, reason: RejectReason.UndOff));
                        continue;
                    }

                    // Detection needs the extracted text — defer resolution to phase 1;
                    // mark via the placeholder and resolve after extraction below.
                    lang = "UN"; // sentinel — resolved after ExtractSingleStreamAsync
                }
                else
                {
                    lang = LanguageMapper.MapToSubdl(rawLang);
                }

                if (lang == null)
                {
                    // Unmappable tag — terminal for this position.
                    summary.SkippedStreams++;
                    summary.RejectedCandidates++; // F-M286
                    Registry.MarkAndFlush(() => Registry.MarkEmbed(
                        mediaHash, subPos, rawLang, Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsHearingImpairedStream(stream),
                        SubtitleStatus.Rejected, reason: RejectReason.UnmappedLanguage));
                    // F-M255: the registry row above is not visible in the log — name the tag.
                    LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe] SKIP {File} s{Pos} — unmappable language tag {Tag}", Path.GetFileName(mediaPath), subPos, rawLang);
                    continue;
                }

                // F-M4/F-M61: dedup — (media content hash, language) pair already uploaded?
                // F-M71: HI variants have their own key space — a normal upload never blocks an SDH variant.
                bool streamHi = Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsHearingImpairedStream(stream);
                // F-M905: for the placeholder the question below answers itself with „open" — no
                // special case at the caller. The real question stands after the detection.
                if (!AnyUploadSourceStillWants(mediaHash, lang, streamHi, isSeries, subPos))
                {
                    if (IrgendeineQuelleHat(mediaHash, lang, streamHi, isSeries, subPos))
                    {
                        // F-M1225: pair already up — the position is closed by copying the holding
                        // source's receipt, not by writing a rejection. The pair stays terminal and
                        // evidence-based clean-up leaves it alone.
                        SchliesseSelfEchoPosition(
                            summary, mediaHash, subPos, lang, streamHi, isSeries,
                            contentHash: null, loosePath: null, forced: false,
                            logFileName: Path.GetFileName(mediaPath));
                    }
                    else
                    {
                        // F-M581: NO source has this pair — „already uploaded" would be a lie, and
                        // because „rejected" is a final state, it would have closed the pair forever.
                        // So no verdict, only a line: the track stays open and gets its
                        // attempt as soon as a source carries it again.
                        summary.SkippedStreams++;
                        LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe] SKIP {File} s{Pos} [{Lang}] — no source asks for this pair right now, no verdict written (F-M581)", Path.GetFileName(mediaPath), subPos, lang);
                    }

                    continue;
                }

                // F-M68: persistent reject store — a stream QA-rejected or dup-skipped
                // in a PREVIOUS run never burns a search request again.
                string? rejectReason = Registry.EmbedRejectedReason(mediaHash, subPos);
                if (rejectReason == RejectReason.ExtractionFailed
                    && Registry.ExtractRejectIsStale(mediaHash, subPos, ExtractRetryAfter))
                {
                    // F-M577: the lock has expired — the track gets its next attempt.
                    LogUtil.PerItem(
                        _config.LogMode,
                        _logger,
                        "[Sub Scribe] {File} s{Pos} — extraction failure older than {Days} day(s), trying again (F-M577)",
                        Path.GetFileName(mediaPath),
                        subPos,
                        (int)ExtractRetryAfter.TotalDays);
                    rejectReason = null;
                }

                if (rejectReason != null)
                {
                    // F-M298: `duplicate-content` is only a verdict while the content is NOT already up.
                    // The registry decides that on the CONTENT (see RecordSkippedContent) — replaying a
                    // stale reject over content that is demonstrably uploaded is what kept the position
                    // due and made the file re-extract on every run.
                    //
                    // F-M500 (measured 15.11.2026, 16:24): "already uploaded" takes the SOURCE along. If
                    // the content was at SubDL, the track is done for SubDL and open for tvsubtitles —
                    // then the candidate falls THROUGH here instead of being discarded, and the chain
                    // asks per source (its provenance gate stays untouched in front of it, F-M487).
                    string? rejectedContentHash = Registry.GetEmbed(mediaHash, subPos)?.ContentHash;
                    var (settleVerdict, settleOpen) = SettleDuplicateContent(
                        mediaHash, false, subPos, lang, streamHi, false, rejectedContentHash, rejectReason);

                    if (settleVerdict == ContentSettle.Settled)
                    {
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe] SETTLED {File} [{Lang}] — identical subtitle already uploaded earlier (F-M298)",
                            Path.GetFileName(mediaPath), lang);

                        continue;
                    }

                    if (settleVerdict == ContentSettle.DueForAnotherSource)
                    {
                        // No new verdict, no reject: the track is read anew and goes to the chain.
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe] REPLAY {File} s{Pos} [{Lang}] — rejected as duplicate-content earlier, still open for {Sources} (F-M500)",
                            Path.GetFileName(mediaPath), subPos, lang, settleOpen);
                    }
                    else
                    {
                        // F-M580: the verdict already stands in the store — it is no NEW refusal. Counting it here
                        // again drove „Uploads: stopped before sending" up in every run,
                        // without a single new decision having been made.
                        summary.SkippedStreams++;
                        // Known reject for THIS position — carry the original reason forward verbatim
                        // instead of replacing it with a generic note, so the cause stays readable.
                        LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe] SKIP {File} [{Lang}] — {Reason}", Path.GetFileName(mediaPath), lang, ExplainReject(rejectReason));

                        continue;
                    }
                }

                // F-M5: take the text from the one-pass extraction. Hit ffmpeg again only
                // when that pass failed as a whole and this stream came back empty — the
                // exit code decides, because an empty stream under a clean pass is a real
                // verdict (the stream carries no text) and must not cost another read.
                string? srt = extracted.TryGetValue(subPos, out var fromPass) ? fromPass : null;
                if (srt == null && retryPerStream)
                {
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe] per-stream retry after the failed one-pass call: {File} stream {Pos}",
                        Path.GetFileName(mediaPath), subPos);
                    srt = await ExtractSingleStreamAsync(mediaPath, subPos, runCt).ConfigureAwait(false);
                }

                if (string.IsNullOrEmpty(srt))
                {
                    summary.Failed++;
                    ReportOutcome(item, ItemOutcome.RealFailure);
                    // F-M577 (variant B): FIRST the question whether the file is there at all. A
                    // missing file is an access error (share gone, path moved), not a verdict
                    // on the track — it gets no refusal and is tried again in the next
                    // run. Only when the file is there and ffmpeg still delivers nothing is
                    // the track recorded as failed.
                    bool dateiDa = File.Exists(mediaPath);
                    if (dateiDa)
                    {
                        Registry.MarkAndFlush(() => Registry.MarkEmbed(
                            mediaHash, subPos, lang ?? "UN", streamHi, SubtitleStatus.Rejected,
                            reason: RejectReason.ExtractionFailed));
                        LogUtil.PerItem(
                            _config.LogMode,
                            _logger,
                            "[Sub Scribe] EXTRACTION FAILED {File} stream {Pos} — parked as rejected, next attempt in {Days} day(s) (F-M577)",
                            Path.GetFileName(mediaPath),
                            subPos,
                            (int)ExtractRetryAfter.TotalDays);
                    }
                    else
                    {
                        LogUtil.PerItem(
                            _config.LogMode,
                            _logger,
                            "[Sub Scribe] EXTRACTION FAILED {File} stream {Pos} — file is gone, no park, retried next run (F-M577)",
                            Path.GetFileName(mediaPath),
                            subPos);
                    }

                    continue;
                }

                // F-M185: canonicalize BEFORE QA, hashing and upload. ffmpeg writes
                // CRLF for some container streams and LF for others (measured: the
                // same episode yielded 293 CR in one run, 0 in the next), so without
                // this the identical text produced two different hashes AND two
                // different payloads — the duplicate pair in the SubDL inventory.
                srt = ContentHashRegistry.NormalizeSrt(srt);

                // F-M74: resolve the 'und' sentinel with real detection on the extracted
                // text (detection runs after extraction).
                // Size order matters: the 2 KB floor (hard, F-M16) runs BEFORE
                // detection — tiny und-streams skip instead of getting a garbage verdict.
                // Success → the detected language replaces the tag; failure → skip.
                if (lang == "UN")
                {
                    if (srt.Length < 2048)
                    {
                        summary.SkippedStreams++;
                        summary.RejectedCandidates++; // F-M286
                        LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe] SKIP {File}: untagged stream s{Pos} — too small to detect a language ({Bytes} bytes)",
                            Path.GetFileName(mediaPath), subPos, srt.Length);
                        // Persist the skip so the file can reach file-complete —
                        // otherwise und-skips never learn a pair and the file is re-walked forever.
                        string undContentHashFm87 = ContentHashRegistry.ComputeHash(srt);
                        Registry.MarkAndFlush(() => Registry.MarkEmbed(
                            mediaHash, subPos, "UN", Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsHearingImpairedStream(stream),
                            SubtitleStatus.Rejected, contentHash: undContentHashFm87, reason: RejectReason.UndTooSmall));
                        continue;
                    }

                    string? detected = Qa.QaGates.DetectLanguage(srt);
                    if (detected == null)
                    {
                        summary.SkippedStreams++;
                        summary.RejectedCandidates++; // F-M286
                        LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe] SKIP {File}: untagged stream s{Pos} — language could not be detected ({Bytes} bytes)",
                            Path.GetFileName(mediaPath), subPos, srt.Length);
                        // Same — persist detection failures so files can complete.
                        string undContentHashFm87 = ContentHashRegistry.ComputeHash(srt);
                        Registry.MarkAndFlush(() => Registry.MarkEmbed(
                            mediaHash, subPos, "UN", Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsHearingImpairedStream(stream),
                            SubtitleStatus.Rejected, contentHash: undContentHashFm87, reason: RejectReason.UndDetectionFailed));
                        continue;
                    }

                    lang = detected;
                    LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe] {File}: untagged stream s{Pos} — detected language {Lang} ({Bytes} bytes)",
                        Path.GetFileName(mediaPath), subPos, lang, srt.Length);

                    // F-M905: the pair question now comes up — with the language the text has, not
                    // with the placeholder. The same rule as above and the same two branches: with evidence
                    // a self-echo verdict, without evidence a line and no track closed.
                    if (!AnyUploadSourceStillWants(mediaHash, lang, streamHi, isSeries, subPos))
                    {
                        if (IrgendeineQuelleHat(mediaHash, lang, streamHi, isSeries, subPos))
                        {
                            // F-M1225: same self-echo closure as above, after the placeholder has been resolved.
                            SchliesseSelfEchoPosition(
                                summary, mediaHash, subPos, lang, streamHi, isSeries,
                                contentHash: null, loosePath: null, forced: false,
                                logFileName: Path.GetFileName(mediaPath));
                        }
                        else
                        {
                            summary.SkippedStreams++;
                            LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe] SKIP {File} s{Pos} [{Lang}] — no source asks for this pair right now, no verdict written (F-M581)", Path.GetFileName(mediaPath), subPos, lang);
                        }

                        continue;
                    }
                }

                embeddedSeen++;
                phase1.Add((false, stream, subPos, string.Empty, lang, srt, streamHi, forced: false));
            }

            // F-M48: loose SRT files — same phase-1 treatment (read + QA local)
            foreach (var (loosePath, looseLang, looseHi, looseForced) in FindLooseSrts(mediaPath))
            {
                runCt.ThrowIfCancellationRequested();
                watchdog.Heartbeat();

                // F-M284: a forced subtitle is OBSERVED, never DELIVERED — SubDL has no forced
                // counterpart (no filter, no field, no candidate names it), so there is nothing to
                // publish and nothing to search for. `IsDeliverable` is the predicate that says so;
                // this is a caller that PLANS WORK, which is exactly what must check it. Returning
                // before the read, the hash and the QA keeps the file out of the run entirely rather
                // than spending a search request to have the server reject it.
                //
                // The embedded side needs no counterpart here: its enumeration already runs through
                // IsDialogueStream, which drops a forced track before it can become a candidate.
                if (looseForced)
                {
                    summary.SkippedStreams++;
                    summary.RejectedCandidates++; // F-M286
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe] SKIP {File} — forced subtitle, observed but never uploaded (F-M284)",
                        Path.GetFileName(loosePath));
                    continue;
                }

                // F-M315 note: a kept unsynchronized original needs NO branch of its own here. The
                // download wrote a Rejected row for its content with the reason `original-kept`, and the
                // rejection check below already honours every terminal row by content — the same path
                // that keeps a QA-rejected sidecar out of the queue. Adding a second check for this one
                // reason would read the file twice and make the lock look like a special case.

                if (!AnyUploadSourceStillWants(mediaHash, looseLang, looseHi, isSeries))
                {
                    LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe] Loose SRT already uploaded — skipping: {File} ({Lang}{Hi})", Path.GetFileName(loosePath), looseLang, looseHi ? ",HI" : "");
                    continue;
                }

                // F-M68: loose file rejected previously — skip without a search
                // Sidecars are keyed by content: hash what is on disk, then ask about that content.
                string looseHashProbe;
                try
                {
                    looseHashProbe = ContentHashRegistry.ComputeHash(await File.ReadAllTextAsync(loosePath, runCt).ConfigureAwait(false));
                }
                catch
                {
                    summary.Failed++;
                    LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe] SKIP {Path} — sidecar unreadable", loosePath);
                    continue;
                }

                string? looseReject = Registry.SidecarRejectedReason(looseHashProbe);

                // F-M804: a sidecar whose
                // CONTENT this plugin fetched goes back to no source — not to the one it
                // came from, and not to another one. The retained original (slot 51–99) already falls out at the
                // enqueueing by its name (F-M315/F-M306); its corrected twin in the
                // 01 range carries a DIFFERENT content sum and therefore needs this question. It is
                // asked on the content and names no source (IsDownloadedFromAnySource) — that is
                // the lock for all three sources in one line.
                if (Registry.IsDownloadedFromAnySource(looseHashProbe))
                {
                    summary.SkippedStreams++;
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe] SKIP {File} [{Lang}] — this content was downloaded by the plugin, locked against re-upload to every source (F-M804)",
                        Path.GetFileName(loosePath), looseLang);

                    continue;
                }

                // F-M806: a corrected
                // copy carries different bytes than the retained original and therefore a DIFFERENT
                // content sum — the question about the content (F-M804) can therefore not catch it.
                // The range 51–99 arises exclusively for a fetched original (F-M315: the
                // lock is a property of the number), so a copy lying next to such an original
                // inherits its provenance. The mark is written for ITS hash,
                // so that the lock also applies across the content from the next run on — and the
                // legacy stock, for which no mark exists, is thus settled in the first run.
                if (TryInheritKeptOriginalProvenance(mediaPath, loosePath, looseLang, looseHi, looseHashProbe, mediaHash, out string? erbeAus))
                {
                    summary.SkippedStreams++;
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe] SKIP {File} [{Lang}] — provenance inherited from the kept original {Original}: downloaded by the plugin, locked against re-upload to every source (F-M806)",
                        Path.GetFileName(loosePath), looseLang, erbeAus);

                    continue;
                }

                if (looseReject != null)
                {
                    // F-M298: `duplicate-content` is only a verdict while the content is NOT already up.
                    // The registry decides that on the CONTENT (see RecordSkippedContent). A sidecar is
                    // keyed by its content, so the question is asked about exactly the bytes rejected.
                    //
                    // F-M500: and it asks PER SOURCE — if the content is at SubDL, the file is
                    // done for SubDL and open for tvsubtitles; then it falls through here and the chain
                    // decides per source (provenance gate unchanged, F-M487).
                    var (looseSettle, looseOpen) = SettleDuplicateContent(
                        mediaHash, true, -1, looseLang, looseHi, looseForced, looseHashProbe, looseReject,
                        fileName: Path.GetFileName(loosePath), path: loosePath);

                    if (looseSettle == ContentSettle.Settled)
                    {
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe] SETTLED {File} [{Lang}] — identical subtitle already uploaded earlier (F-M298)",
                            Path.GetFileName(loosePath), looseLang);

                        continue;
                    }

                    if (looseSettle == ContentSettle.DueForAnotherSource)
                    {
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe] REPLAY {File} [{Lang}] — rejected as duplicate-content earlier, still open for {Sources} (F-M500)",
                            Path.GetFileName(loosePath), looseLang, looseOpen);
                    }
                    else
                    {
                        // F-M580: stored verdict — no new refusal, hence no new counter.
                        summary.SkippedStreams++;
                        LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe] SKIP {File} [{Lang}] — {Reason}", Path.GetFileName(loosePath), looseLang, ExplainReject(looseReject));

                        continue;
                    }
                }

                try
                {
                    // F-M931: sidecars from the library can lie in a legacy encoding
                    // (cp1251, cp1250, cp1252). Without a replacement path every such file would be
                    // uploaded with replacement characters.
                    var looseSrt = await Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding
                        .ReadAsync(loosePath, null, runCt).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(looseSrt))
                    {
                        continue;
                    }

                    // F-M185: same canonical form for sidecar .srt files — a loose
                    // file written with CRLF must hash and upload like its LF twin.
                    looseSrt = ContentHashRegistry.NormalizeSrt(looseSrt);

                    // F-M74 for SIDECARS: a name without a language token is the sidecar
                    // counterpart of an 'und' stream — the name says nothing, so the text
                    // has to. Same toggle as the embedded path (UploadResolveUnd), same
                    // order, same outcomes:
                    //   switch off + no token in the name → skipped, logged
                    //   text below the 2 KB floor (F-M16)  → skipped as too little text
                    //   detection finds no language         → skipped
                    //   detection finds one                 → it IS the language
                    // The unlabelled "<base>.srt" used to be read as EN by Jellyfin's
                    // convention, which uploaded German text as English; that guess is gone
                    // (user decision 30.09.2026).
                    string? looseLangResolved = looseLang;
                    if (looseLangResolved == null)
                    {
                        if (!_config.UploadResolveUnd)
                        {
                            summary.SkippedStreams++;
                            summary.RejectedCandidates++; // F-M286
                            LogUtil.PerItem(_config.LogMode, _logger,
                                "[Sub Scribe] SKIP {File} — sidecar names no language and resolve-und is disabled",
                                Path.GetFileName(loosePath));
                            string offHash = ContentHashRegistry.ComputeHash(looseSrt);
                            Registry.MarkAndFlush(() => Registry.MarkSidecar(
                                offHash, mediaHash, "UN", looseHi, looseForced,
                                SubtitleStatus.Rejected, reason: RejectReason.UndOff,
                                fileName: Path.GetFileName(loosePath), path: loosePath));
                            continue;
                        }

                        if (looseSrt.Length < 2048)
                        {
                            summary.SkippedStreams++;
                            summary.RejectedCandidates++; // F-M286
                            LogUtil.PerItem(_config.LogMode, _logger,
                                "[Sub Scribe] SKIP {File} — sidecar names no language and is too small to detect one ({Bytes} bytes)",
                                Path.GetFileName(loosePath), looseSrt.Length);
                            string smallHash = ContentHashRegistry.ComputeHash(looseSrt);
                            Registry.MarkAndFlush(() => Registry.MarkSidecar(
                                smallHash, mediaHash, "UN", looseHi, looseForced,
                                SubtitleStatus.Rejected, reason: RejectReason.UndTooSmall,
                                fileName: Path.GetFileName(loosePath), path: loosePath));
                            continue;
                        }

                        string? looseDetected = Qa.QaGates.DetectLanguage(looseSrt);
                        if (looseDetected == null)
                        {
                            summary.SkippedStreams++;
                            summary.RejectedCandidates++; // F-M286
                            LogUtil.PerItem(_config.LogMode, _logger,
                                "[Sub Scribe] SKIP {File} — sidecar names no language and none could be detected ({Bytes} bytes)",
                                Path.GetFileName(loosePath), looseSrt.Length);
                            string failHash = ContentHashRegistry.ComputeHash(looseSrt);
                            Registry.MarkAndFlush(() => Registry.MarkSidecar(
                                failHash, mediaHash, "UN", looseHi, looseForced,
                                SubtitleStatus.Rejected, reason: RejectReason.UndDetectionFailed,
                                fileName: Path.GetFileName(loosePath), path: loosePath));
                            continue;
                        }

                        looseLangResolved = looseDetected;
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe] {File}: sidecar names no language — detected {Lang} ({Bytes} bytes)",
                            Path.GetFileName(loosePath), looseDetected, looseSrt.Length);
                    }

                    looseSeen++;
                    phase1.Add((true, null, -1, loosePath, looseLangResolved, looseSrt, looseHi, looseForced));
                }
                catch (Exception ex)
                {
                    summary.Failed++;
                    ReportOutcome(item, ItemOutcome.RealFailure);
                    _logger.LogError("[Sub Scribe] READ FAILED {File}: {Msg}", Path.GetFileName(loosePath), ex.Message);
                }
            }

            if (phase1.Count == 0)
            {
                // nothing survived local screening — no API call at all (F-M69)
                // This IS a "fully skipped" file for the status card — it
                // had streams, none survived QA, and nothing will ever be uploaded
                // from it this run. Previously the early continue bypassed the
                // per-file verdict and the card showed 0 files skipped forever.
                summary.FilesSkipped++;
                LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe] SKIP {File} — no stream survived local screening (F-M69)", Path.GetFileName(mediaPath));
                MeldeFortschritt(progress, idx, summary, (double)idx / Math.Max(items.Count, 1) * 100);
                continue;
            }

            // This file had at least one candidate stream/loose SRT.
            itemHadCandidates = true;

            // Phase 1 QA: run every candidate through the QA gates + content dedup.
            // QA rejects are persisted to the F-M68 reject store so they never
            // come back. QA needs the runtime for the sync gate.
            long runtimeMs = (item.RunTimeTicks ?? 0) / 10_000;
            var qaSurvivors = new List<(bool IsLoose, MediaStream? Stream, int SubPos, string LoosePath, string Lang, string Srt, bool HearingImpaired, bool Forced)>();
            foreach (var cand in phase1)
            {
                runCt.ThrowIfCancellationRequested();
                watchdog.Heartbeat();
                string? qaReject = ScreenContentQa(cand.Srt, cand.Lang, runtimeMs, out string contentHash, out string? correctedLang, out bool qaFail);
                if (qaReject != null)
                {
                    // F-M298: `duplicate-content` says "this text is already known" — and IsContentKnown
                    // counts a REJECTED row as known just as much as an uploaded one. So this gate fires
                    // for content that is genuinely UP, and recording "rejected" over an uploaded row made
                    // a settled file look unsettled: it was re-extracted and re-rejected on every later
                    // run (prod 06.10.2026: Lanterns S01E08, 39 streams, 0 uploaded / 39 rejected after a
                    // container tag write moved the media hash). The registry settles this on the CONTENT
                    // and reports whether it recorded an upload instead of a reject.
                    //
                    // F-M500 (measured 15.11.2026, 16:24): the verdict takes the SOURCE along. If the
                    // content is at SubDL and tvsubtitles does not have it yet, the candidate is NOT
                    // settled — it goes to the chain with its language, and there the
                    // unchanged provenance gate (F-M487) decides whether the open source may take it.
                    var (qaSettle, qaOpen) = SettleDuplicateContent(
                        mediaHash, cand.IsLoose, cand.SubPos, cand.Lang, cand.HearingImpaired, cand.Forced,
                        contentHash, qaReject,
                        fileName: cand.IsLoose ? Path.GetFileName(cand.LoosePath) : null,
                        path: cand.IsLoose ? cand.LoosePath : null);

                    if (qaSettle == ContentSettle.Settled)
                    {
                        summary.SkippedStreams++;
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe] SETTLED {File} [{Lang}] — identical subtitle already uploaded earlier (F-M298)",
                            Path.GetFileName(cand.IsLoose ? cand.LoosePath : mediaPath), cand.Lang);

                        continue;
                    }

                    if (qaSettle == ContentSettle.DueForAnotherSource)
                    {
                        // Same language, one source without the content: the candidate continues.
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe] DUE {File} [{Lang}] — content already up elsewhere, still open for {Sources} (F-M500)",
                            Path.GetFileName(cand.IsLoose ? cand.LoosePath : mediaPath), cand.Lang, qaOpen);

                        qaSurvivors.Add(correctedLang != null
                            ? (cand.IsLoose, cand.Stream, cand.SubPos, cand.LoosePath, correctedLang, cand.Srt, cand.HearingImpaired, cand.Forced)
                            : cand);
                        continue;
                    }

                    // F-M286: count the rejection itself. SkippedStreams also carries
                    // non-QA reasons (duplicates, missing ids), so it cannot serve as the
                    // rejected number either.
                    summary.RejectedCandidates++;
                    // F-M595: only the quality verdict goes INTO THE STATISTICS.
                    if (qaFail)
                    {
                        summary.RejectedQaFail++;
                    }
                    summary.SkippedStreams++;
                    // The reject row itself was already written by RecordSkippedContent above —
                    // it flushes immediately (F-M68 kill-safety: a hard JF kill between reject and
                    // run-end otherwise lost the entry; live, the 12:03 MS-mismatch vanished on the
                    // 12:05 deploy restart).

                    LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe] SKIP {File} [{Lang}] — {Reason}", Path.GetFileName(cand.IsLoose ? cand.LoosePath : mediaPath), cand.Lang, ExplainReject(qaReject));

                    continue;
                }

                if (correctedLang != null)
                {
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe] LANGUAGE {File} — tagged {Tag}, detected {Lang}; uploaded under {Lang} (F-M375)",
                        Path.GetFileName(cand.IsLoose ? cand.LoosePath : mediaPath), cand.Lang, correctedLang, correctedLang);
                    qaSurvivors.Add((cand.IsLoose, cand.Stream, cand.SubPos, cand.LoosePath, correctedLang, cand.Srt, cand.HearingImpaired, cand.Forced));
                    continue;
                }

                qaSurvivors.Add(cand);
            }

            if (qaSurvivors.Count == 0)
            {
                    MeldeFortschritt(progress, idx, summary, (double)idx / Math.Max(items.Count, 1) * 100);
                continue;
            }

            // F-M1095: two text tracks of ONE file can carry the same bytes (one titled
            // SDH, one not). The content bar asks the store, but the row is
            // written only after the item's send — so both went out, and the source refused
            // the second as a duplicate (measured 18.12.2026: 2 uploads, 1 track row). Hence here,
            // BEFORE the send: exactly one candidate per content, the first in track order.
            var einmalig = new List<(bool IsLoose, MediaStream? Stream, int SubPos, string LoosePath, string Lang, string Srt, bool HearingImpaired, bool Forced)>(qaSurvivors.Count);
            var gesehen = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var cand in qaSurvivors)
            {
                string inhaltsHash = ContentHashRegistry.ComputeHash(cand.Srt);
                string marke = cand.Lang + (cand.HearingImpaired ? "/SDH" : string.Empty);
                if (gesehen.TryGetValue(inhaltsHash, out string? zuerst))
                {
                    summary.SkippedStreams++;
                    summary.RejectedCandidates++;
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe] SKIP {File} — {Lang} traegt denselben Text wie {First} in diesem Item, einmal gesendet (F-M1095)",
                        Path.GetFileName(cand.IsLoose ? cand.LoosePath : mediaPath), marke, zuerst);
                    continue;
                }

                gesehen[inhaltsHash] = marke;
                einmalig.Add(cand);
            }

            qaSurvivors = einmalig;

            // ---- Phase 2 (F-M69): ONE batched search for the whole item ----
            // Comma-separated languages of the QA survivors — the same strict
            // server-side filters (imdb+season+episode); candidates carry their
            // Language so doubles can be matched per stream.
            // F-M184 (23.09.2026): the dry run no longer probes SubDL for duplicates —
            // it reports what WOULD be uploaded, without spending a search call.
            // F-M373: the frame rate is what decides whether the episodes share one source, so the
            // plan needs it in the dry run too — looked up once per item, as in phase 3.
            string itemFramerate = GetFramerateCode(item);

            // F-M376: what the file itself says about its resolution and codec — the only release
            // facts a pack has when the file names carry no release at all. One lookup per item.
            (int? itemVideoWidth, int? itemVideoHeight, string? itemVideoCodec) = GetVideoFacts(item);

            // F-M389: keep ONE item per (series, season) of this run. It is the way into the season's
            // episode children when a pack has to be filled from subtitles that are already up —
            // Jellyfin carries the series id on the series, not on the episode, so no query for
            // "all episodes of tt…" exists to ask for here.
            if (isSeries && !string.IsNullOrWhiteSpace(imdbId) && season > 0)
            {
                _seasonAnchors.TryAdd((imdbId!, season), item);
            }

            if (_config.DryRun)
            {
            foreach (var cand in qaSurvivors)
            {
                // F-M372/F-M373: a dry run shows the PACK it would send, not eight singles — the
                // plan is part of what the run decides, so it has to be visible without uploading.
                if (packCoordinator != null && !cand.IsLoose && !cand.Forced
                    && packCoordinator.ShouldBuffer(imdbId, season))
                {
                    await packCoordinator.AddAsync(
                        PackCandidate(item, mediaHash!, imdbId!, tmdbIdRaw, season, episode,
                            cand.Lang, cand.HearingImpaired, cand.Forced, cand.SubPos, cand.Srt,
                            mediaPath, itemFramerate, itemVideoWidth, itemVideoHeight, itemVideoCodec),
                        runCt).ConfigureAwait(false);
                    continue;
                }

                string neutralName = BuildNeutralName(
                    isSeries, imdbId!, season, episode, cand.Lang, ContentHashRegistry.ComputeHash(cand.Srt),
                    cand.HearingImpaired, Path.GetFileNameWithoutExtension(mediaPath),
                    isSeries
                        ? Sources.SourceNeutral.SeriesBase(
                            SeriesTitleFromPath(mediaPath), season, episode, Path.GetFileNameWithoutExtension(mediaPath))
                        : string.Empty);

                // F-M496 (operator order 15.11.2026): the dry run plays through the CHAIN, no
                // longer a single target. Until now ONE line stood here "[Sub Scribe] DRY-RUN would
                // upload …" — it concealed that since F-M495 two endpoints are queried in sequence,
                // and with that also the second switch. Now every source gets its own
                // line, in the same order in which the chain would ask them, and only AFTER
                // their toggle (and — live — their configuration) have been asked. No API call, no
                // login: the run ends here before any endpoint is touched.
                string dryHash = ContentHashRegistry.ComputeHash(cand.Srt);
                var dryHerkunft = Registry.GetOrigin(dryHash).Origin;
                // F-M721: the targets come from the registry, not from an enumeration in the caller —
                // a further source runs along without a line being added here.
                var dryGate = Api.Endpoints.UploadGate.Decide(
                    dryHerkunft,
                    Api.Endpoints.UploadGate.TargetsFrom(
                        _sources,
                        isSeries,
                        switchedOn: SourceAllowed,
                        // F-M669: the gate asks the mark of THIS position, not that of any track
                        // of the same language — otherwise the second track would count as settled.
                        alreadyThere: key => AlreadyAt(
                            key, mediaHash!, SourceStore.PositionOf(cand.IsLoose, cand.SubPos), cand.Lang, cand.HearingImpaired)));
                foreach (var quelle in UploadSourceOrder(isSeries))
                {
                    // F-M496: the toggle PER SOURCE, before its line — the same question the chain
                    // asks immediately before its start (SourceAllowed). Off means: this source
                    // does not appear in the report, the other one does.
                    if (!SourceAllowed(quelle))
                    {
                        // F-M508 (operator requirement: „Bevor wir falsche Sprachen hochladen, laden wir nix
                        // hoch."): the fact that the family's film address does NOT send is, in the dry run,
                        // information and not silence. It says why nothing goes out.
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe] DRY-RUN {Name} [{Lang}] — source {Source} not sent: that source is switched off",
                            neutralName, cand.Lang, Api.Endpoints.Provenance.Name(quelle));
                        continue;
                    }

                    // F-M497 (operator order: „a dry run needs no credentials"): a
                    // source that lacks ONLY the configuration is still shown in the dry run
                    // — it makes no call and therefore demands nothing. Live it falls
                    // out of the chain (F-M497); the dry run says what WOULD happen.
                    if (!Api.Endpoints.UploadGate.May(dryGate, quelle))
                    {
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe] {Name} [{Lang}] — source {Source} skipped: {Reason}",
                            neutralName, cand.Lang, Api.Endpoints.Provenance.Name(quelle),
                            Api.Endpoints.Provenance.MayUpload(dryHerkunft)
                                ? "already-uploaded:" + Api.Endpoints.Provenance.Name(quelle)
                                : Api.Endpoints.Provenance.OriginBlockedReason(dryHerkunft)
                                    ?? "no-upload-source");
                        continue;
                    }

                    // F-M496: ONE line per source, before its call — the tvst branch did not have it,
                    // and the exit further down (UploadSrtContentAsync) covered the chain only as
                    // a whole and said nothing about this source.
                    LogUtil.PerItem(_config.LogMode, _logger, DryRunLine(quelle), neutralName, cand.Lang);
                }
            }

            MeldeFortschritt(progress, idx, summary, (double)idx / Math.Max(items.Count, 1) * 100);
                continue;
            }

            // F-M184 (user decision 23.09.2026): the per-item batched duplicate
            // Pre-check (ONE v1 search per item, F-M69) is REMOVED. The duplicate
            // verdict is delegated to the postprocessing job, which reads mySubtitles,
            // deletes rejected entries and marks them remote-duplicate. The pre-check cost
            // one search call per item against the 400/h bucket and the daily search quota
            // just to prevent an upload that postprocessing removes anyway. Accepted
            // trade-off: a duplicate goes up once, appears as Rejected briefly and is
            // cleaned by the next postprocessing run — 1 upload instead of 1 search/item.
            // Consequence for the 429 path: the daily-limit detection that used to come
            // from the pre-check now happens on the real upload (UploadSubtitleAsync →
            // _api.ServerRateLimited, handled in the phase-3 switch), which is the
            // authoritative signal and needs no extra call.

            // ---- Phase 3: upload the survivors that are NOT already on SubDL ----
            // 13.09.2026 (user decision): run-local content dedup REMOVED — the
            // seeder owns all pre-queue checks (registry + content hash). The
            // pipeline uploads what the queue hands it; QA gates stay as the
            // upload action's own quality step.
            // F-M350: the frame rate is a property of the VIDEO, so it is looked up once per item and
            // handed to every candidate below — not once per uploadable track. (Computed above the
            // dry-run gate since F-M373 — the pack decision needs it there as well.)

            // F-M597 (addendum 18.11.2026: the measurement showed that the time does NOT lie in the track —
            // `send` 0.7–3.0 s, `qa`/`sources`/`slot` each under 100 ms, but the gap between two uploads
            // was 9.5 s. So now the loop itself is measured too: how long from the last
            // track to the call of the chain (verdict, store, bookkeeping) and how long the chain.
            var abstand = System.Diagnostics.Stopwatch.StartNew();
            // F-M1082: allocated bytes between two tracks — the gap F-M1080 does not see.
            long allocLetzteSpur = GC.GetTotalAllocatedBytes(false);
            foreach (var cand in qaSurvivors)
            {
                runCt.ThrowIfCancellationRequested();
                watchdog.Heartbeat();

                // F-M589 (operator rule 17.11.2026, tightened): the transfer pause hangs on a
                // REAL transmission of THIS track. Before, the file flag stood there
                // `itemUploadedThisRun`, which was set on the first upload and never
                // reset for the file — every further track paid 9 s, even when it was only skipped
                // (measured 17.11.: 41 such cases in 1,114 files, about 6 minutes a day).
                bool dieseSpurHochgeladen = false;

                // Check stop marker also between streams of the same item.
                if (PipelineStopSignal.IsStopped(Plugin.Instance?.DataFolderPath ?? string.Empty, upload: true, runCt))
                {
                    LogUtil.Normal(_logger, "[Sub Scribe] upload: user stop requested mid-item — finishing current run.");
                    summary.StopRequested = true;
                    break;
                }

                string fileName = cand.IsLoose ? cand.LoosePath : mediaPath;
                string contentHash = ContentHashRegistry.ComputeHash(cand.Srt);

                // F-M1224: before sending, check whether this exact text was already accepted for this
                // item. If so, copy the earlier receipt (source, id, timestamp) to this position and skip.
                if (TrySkipByItemMemory(
                    contentHash,
                    mediaHash,
                    fileName,
                    cand.IsLoose,
                    cand.LoosePath,
                    cand.SubPos,
                    cand.Lang,
                    cand.HearingImpaired,
                    cand.Forced,
                    summary))
                {
                    continue;
                }

                // Rev.2 (user decision 16.09.2026): persistent self-echo
                // guard instead of the run-local HashSet — after the first
                // upload of a (media, lang, hi) pair the registry KNOWS it
                // (MarkUploaded runs right after the API call), so any further
                // candidate for the same pair — later in this run OR in any
                // future run — skips without a SubDL pre-check (index lag makes
                // the remote check blind to our own fresh uploads). The
                // collector already consults the same registry entry (lines
                // 576/659); this closes the in-run gap between collect and mark.
                // F-M489: no longer "uploaded somewhere", but asked per source. Otherwise
                // a tvst upload blocked the SubDL upload and vice versa; and a re-up to the same source must
                // should be absent just like a source change.
                // F-M721: the film source is no longer attached by hand (F-M656) — which sources
                // carry this media kind is said by each engine itself (ServesSeries/ServesMovies, F-M696).
                var gateFrueh = Api.Endpoints.UploadGate.Decide(
                    Registry.GetOrigin(contentHash).Origin,
                    Api.Endpoints.UploadGate.TargetsFrom(
                        _sources,
                        isSeries,
                        switchedOn: SourceAllowed,
                        // F-M669: per POSITION — two tracks of the same language are two marks.
                        alreadyThere: key => AlreadyAt(
                            key, mediaHash, SourceStore.PositionOf(cand.IsLoose, cand.SubPos), cand.Lang, cand.HearingImpaired)));
                if (gateFrueh.SkipReason is not null)
                {
                    // F-M581: the gate can stay silent for three reasons — switch off, provenance known,
                    // or a source already has the pair. Only the last case is a verdict on the
                    // CONTENT and may stand in the store as `duplicate-self-echo`; the other two are
                    // circumstances of the run and get no line, otherwise the pair would be closed forever.
                    if (IrgendeineQuelleHat(mediaHash, cand.Lang, cand.HearingImpaired, isSeries,
                            SourceStore.PositionOf(cand.IsLoose, cand.SubPos)))
                    {
                        // F-M1225: close the self-echo position by copying the holding source's receipt.
                        // For sidecars this also records the copied mark on the loose file.
                        SchliesseSelfEchoPosition(
                            summary, mediaHash, cand.SubPos, cand.Lang, cand.HearingImpaired, isSeries,
                            contentHash: cand.IsLoose ? contentHash : null,
                            loosePath: cand.IsLoose ? cand.LoosePath : null,
                            forced: cand.Forced,
                            logFileName: Path.GetFileName(fileName));
                    }
                    else
                    {
                        summary.SkippedStreams++;
                    }

                    LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe] SKIP {File} [{Lang}] — {Reason} (registry gate)", gateFrueh.SkipReason, Path.GetFileName(fileName), cand.Lang);

                    continue;
                }

                // F-M184: the release-match duplicate check that lived here used the
                // phase-2 batched search result (existingAll) — both are removed; the
                // duplicate verdict now comes from postprocessing.
                // F-M20 (03.10.2026, user decision): the local call budget is removed — the plugin
                // counts no calls of its own and cannot refuse one. SubDL alone decides (daily
                // counters, answered below by the 429/QuotaStopDecision path).
                // The upload→upload transfer pause (F-M26) sits at the end of this loop, unchanged.

                // F-M372: a candidate of a complete season waits for its siblings instead of going
                // up alone. Loose sidecars and forced tracks never join a pack — the first has no
                // place in the season's container, the second is not the season's subtitle.
                if (packCoordinator != null && !cand.IsLoose && !cand.Forced
                    && packCoordinator.ShouldBuffer(imdbId, season))
                {
                    await packCoordinator.AddAsync(
                        PackCandidate(item, mediaHash!, imdbId!, tmdbIdRaw, season, episode,
                            cand.Lang, cand.HearingImpaired, cand.Forced, cand.SubPos, cand.Srt,
                            mediaPath, itemFramerate, itemVideoWidth, itemVideoHeight, itemVideoCodec),
                        runCt).ConfigureAwait(false);
                    continue;
                }

                long bisKette = abstand.ElapsedMilliseconds;
                long allocBisKette = GC.GetTotalAllocatedBytes(false);
                var ketteTakt = System.Diagnostics.Stopwatch.StartNew();
                var result = await UploadSrtContentAsync(
                    cand.IsLoose ? cand.LoosePath : null,
                    mediaPath,
                    cand.Lang,
                    imdbId!,
                    season,
                    episode,
                    isSeries,
                    mediaHash,
                    runCt,
                    cand.Srt,
                    runtimeMs,
                    skipPrecheck: true,
                    tmdbId: tmdbIdRaw,
                    hearingImpaired: cand.HearingImpaired,
                    subPos: cand.SubPos,
                    forced: cand.Forced,
                    framerate: itemFramerate).ConfigureAwait(false);

                // F-M597: the loop itself. `Abstand` = end of the last track to the call of this
                // chain (verdict, store rows, preparation), `Kette` = the measured track itself.
                LogUtil.Detail(
                    _logger,
                    "[Sub Scribe] TAKT-SPUR {Lang} — gap since the last track {Abstand} ms, of which the chain {Kette} ms, allocated MB in the gap {MbGap:0.0} / in the chain {MbKette:0.0} (F-M597, F-M1082)",
                    cand.Lang, bisKette, ketteTakt.ElapsedMilliseconds,
                    (allocBisKette - allocLetzteSpur) / 1048576.0,
                    (GC.GetTotalAllocatedBytes(false) - allocBisKette) / 1048576.0);
                allocLetzteSpur = GC.GetTotalAllocatedBytes(false);
                abstand.Restart();

                switch (result)
                {
                    case { Ok: true }:
                        // F-M763: one delivery per accepting source — not one per subtitle.
                        // F-M1002: both numbers come from ONE function, which the test bench also calls.
                        // F-M1030 (operator, 14.12.2026: „take the zip file, count the contents"): the
                        // body submitted counts, not the assumption "one subtitle per source". An
                        // SRT is one; a container with two versions (HI and plain text) are two.
                        var (abgabeDateien, abgabeUntertitel) = UploadCount.ForSingle(
                            result.AcceptedSources, System.Text.Encoding.UTF8.GetBytes(cand.Srt));
                        summary.Uploaded += abgabeDateien;
                        summary.UploadedSubs += abgabeUntertitel;
                        ReportOutcome(item, ItemOutcome.Done);
                        itemUploadedThisRun = true;
                        dieseSpurHochgeladen = true; // F-M589: only THIS track has transmitted
                        // F-M1007 (operator finding 13.12.2026: „Isn't how to rob a bank up long
                        // ago??"): HERE stood the success WITHOUT a mark. MarkEmbed/MarkSidecar only got
                        // the content — without a timestamp and without an identifier SourceStore.WriteTrackMark
                        // writes nothing („a mark without a completion is no mark", see the pre-check there).
                        // The track row said „uploaded" afterwards, the mark was missing, and the next run
                        // offered the same track again. Measured: one film went out 209 times, EN/ES/FR each
                        // 18 times. Now the success writes its mark with timestamp and identifier.
                        var angenommen = DateTime.UtcNow;
                        var annehmende = result.Source;
                        bool vonSubdl = annehmende == Configuration.SubtitleProvider.Subdl;
                        bool vonTvst = annehmende == Configuration.SubtitleProvider.TvSubtitles;
                        bool vonMsub = annehmende == Configuration.SubtitleProvider.MovieSubtitles;
                        bool vonOs = annehmende == Configuration.SubtitleProvider.OpenSubtitles;

                        // A completed upload is the verdict itself — one row, no companion marker.
                        if (cand.IsLoose)
                        {
                            Registry.MarkAndFlush(() => Registry.MarkSidecar(
                                ContentHashRegistry.ComputeHash(cand.Srt), mediaHash, cand.Lang, cand.HearingImpaired, cand.Forced,
                                SubtitleStatus.Uploaded,
                                fileName: Path.GetFileName(cand.LoosePath), path: cand.LoosePath,
                                subdlUploadId: vonSubdl ? result.SourceId : null,
                                subdlUploadedAt: vonSubdl ? angenommen : null,
                                tvSubtitlesUploadId: vonTvst ? result.SourceId : null,
                                tvSubtitlesUploadedAt: vonTvst ? angenommen : null,
                                moviesubtitlesUploadId: vonMsub ? result.SourceId : null,
                                moviesubtitlesUploadedAt: vonMsub ? angenommen : null,
                                osUploadId: vonOs ? result.SourceId : null,
                                osUploadedAt: vonOs ? angenommen : null));
                        }
                        else
                        {
                            Registry.MarkAndFlush(() => Registry.MarkEmbed(
                                mediaHash, cand.SubPos, cand.Lang, cand.HearingImpaired,
                                SubtitleStatus.Uploaded, contentHash: ContentHashRegistry.ComputeHash(cand.Srt),
                                subdlUploadId: vonSubdl ? result.SourceId : null,
                                subdlUploadedAt: vonSubdl ? angenommen : null,
                                tvSubtitlesUploadId: vonTvst ? result.SourceId : null,
                                tvSubtitlesUploadedAt: vonTvst ? angenommen : null,
                                moviesubtitlesUploadId: vonMsub ? result.SourceId : null,
                                moviesubtitlesUploadedAt: vonMsub ? angenommen : null,
                                osUploadId: vonOs ? result.SourceId : null,
                                osUploadedAt: vonOs ? angenommen : null));
                        }

                        // F-M1223: the receipt (timestamp + optional id) must be visible immediately,
                        // before the next candidate of the same episode/language is checked in this run.
                        Registry.Flush();

                        // F-M1224: remember this content hash for the rest of this item, so later tracks
                        // with identical text reuse the same receipt instead of uploading again.
                        RememberItemMemory(
                            ContentHashRegistry.ComputeHash(cand.Srt),
                            annehmende,
                            result.SourceId,
                            angenommen);

                        // F-M550 (operator question 16.11.2026: „Why does the log say that after subdl
                        // the upload happened, it is not currently uploading to tvst?"): the line did not name the
                        // source — only the old prefix [SubDL] stood in front of it, and that reads like
                        // „loaded to SubDL". Now the source stands in the line.
                        LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe] UPLOADED {File} [{Lang}] → {Source}", Path.GetFileName(fileName), cand.Lang, QuellName(result));

                        break;
                    case { SkippedItem: true }:
                        // F-M298: a duplicate-content skip means "SubDL already holds this text" — which
                        // is what an earlier UPLOAD of the same bytes produces just as much as a remote
                        // duplicate does. The registry settles this on the CONTENT: writing "rejected"
                        // over content that is demonstrably up left the position due forever, and the next
                        // run re-extracted the file to reject it again (prod 06.10.2026: Lanterns S01E08,
                        // 39 streams rejected while the same text sat uploaded under the pre-rewrite
                        // identity).
                        string skippedContentHash = ContentHashRegistry.ComputeHash(cand.Srt);
                        string skipReason = RejectReason.DuplicateRemote == result.Reason
                            ? RejectReason.DuplicateRemote
                            : result.Reason ?? RejectReason.CandidateRejected;
// F-M603 (operator decision 18.11.2026, route „A"): an ACCEPTED attempt without
                        // an identifier gets its mark BEFORE the verdict falls. Otherwise
                        // SettleDuplicateContent counts the source as open again (it lacks the evidence), the track
                        // stays „still open", and the next run unpacks the same file again —
                        // measured on „The End Of Oak Street" (18.11.2026): 209 open lines, 176 SKIPs,
                        // 0 uploads, ~20 s per run, since early morning.
                        if (result.SourceAccepted && result.Source is { } angenommeneQuelle)
                        {
                            DateTime angenommenAm = DateTime.UtcNow;
                            string angenommeneId = Api.Endpoints.Provenance.OwnUploadId(
                                angenommeneQuelle, skippedContentHash, skipReason, angenommenAm);
                            MarkAcceptedSource(
                                cand.IsLoose, cand.LoosePath, mediaHash, cand.SubPos, cand.Lang,
                                cand.HearingImpaired, cand.Forced, skippedContentHash, angenommeneQuelle,
                                angenommeneId, angenommenAm);

                            // F-M1224: this accepted-without-id content also counts as accepted for
                            // the current item, so later identical tracks skip without a second attempt.
                            RememberItemMemory(skippedContentHash, angenommeneQuelle, angenommeneId, angenommenAm);

                            LogUtil.PerItem(_config.LogMode, _logger,
                                "[Sub Scribe] ACCEPTED {File} [{Lang}] — {Source} took the attempt without naming an id, the pair is settled (F-M603)",
                                Path.GetFileName(fileName), cand.Lang, Api.Endpoints.Provenance.Name(angenommeneQuelle));
                        }

                        // F-M500: here too "already uploaded" asks per source. The chain has asked all sources;
                        // if one has the content, IT gets its mark, and the other stays open
                        // instead of being rejected source-neutral.
                        var (skipSettle, skipOpen) = SettleDuplicateContent(
                            mediaHash, cand.IsLoose, cand.SubPos, cand.Lang, cand.HearingImpaired, cand.Forced,
                            skippedContentHash, skipReason,
                            fileName: cand.IsLoose ? Path.GetFileName(cand.LoosePath) : null,
                            path: cand.IsLoose ? cand.LoosePath : null,
                            settleOnAnySkipReason: true);

                        if (skipSettle == ContentSettle.Settled)
                        {
                            summary.SkippedStreams++;
                            LogUtil.PerItem(_config.LogMode, _logger,
                                "[Sub Scribe] SETTLED {File} [{Lang}] — identical subtitle already uploaded earlier (F-M298)",
                                Path.GetFileName(fileName), cand.Lang);

                            break;
                        }

                        if (skipSettle == ContentSettle.DueForAnotherSource)
                        {
                            // No refusal: the content is at one source, the other had no attempt in THIS
                            // run (provenance, switch or outage). The track stays open for it
                            // instead of being discarded source-neutral (F-M500).
                            summary.SkippedStreams++;
                            LogUtil.PerItem(_config.LogMode, _logger,
                                "[Sub Scribe] DUE {File} [{Lang}] — content already up elsewhere, still open for {Sources} (F-M500)",
                                Path.GetFileName(fileName), cand.Lang, skipOpen);

                            break;
                        }

                        summary.SkippedStreams++;
                        summary.RejectedCandidates++; // F-M286
                        // A definitive skip verdict settles the position — but
                        // transient reasons (rate caps inside UploadSrtContentAsync return
                        // as failures, not skips) keep the stream due.
                        // The reject row itself was already written by RecordSkippedContent above.

                        LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe] SKIP {File} [{Lang}] → {Source} — {Reason}", Path.GetFileName(fileName), cand.Lang, QuellName(result), ExplainReject(result.Reason));

                        break;
                    default:
                        // F-M609: „no answer" is no refusal. Two lines, two counters —
                        // before, both were called „UPLOAD FAILED", and an outage looked like a no.
                        itemHadFailures = true; // F-M88c: failure blocks file-complete marker
                        if (result.Verdict == Api.UploadVerdict.NoVerdict)
                        {
                            summary.NoVerdicts++;
                            _logger.LogWarning(
                                "[Sub Scribe] NO ANSWER {File} [{Lang}] → {Source}: {Reason} — no verdict, the pair stays open (F-M609)",
                                Path.GetFileName(fileName), cand.Lang, QuellName(result), result.Reason);
                        }
                        else
                        {
                            summary.Refused++;
                            _logger.LogError(
                                "[Sub Scribe] REFUSED {File} [{Lang}] → {Source}: {Reason} (F-M609)",
                                Path.GetFileName(fileName), cand.Lang, QuellName(result), result.Reason);
                        }

                        break;
                }

                // F-M714 (operator announcement 22.11.2026: „That actually applies generally. When one source fails
                // the others continue"): a rejected key too only takes THIS source out of
                // the run. The others keep sending — their send does not need this key.
                if (_api.AuthBroken && !_quellenAus.Contains(MainSearchKey))
                {
                    summary.QuotaStopped++;
                    _quellenAus.Add(MainSearchKey);
                    _api.ResetRateLimitFlag();
                    _logger.LogError("[Sub Scribe] SubDL API key rejected (403) — SubDL is out for the rest of this run; "
                        + "the other sources keep uploading. Check the credentials (F-M714).");
                    continue;
                }

                // F-M72: upload hourly cap (500/h) — HTTP 200 + status:false, NOT a 429.
                // The candidate stays due (skip, not fail); the run stops cleanly and
                // the overload-recovery fire retries within 10–30 min when the next
                // hourly budget is available.
                if (_api.HourlyUploadCapHit && !_quellenAus.Contains(MainSearchKey))
                {
                    // F-M714: the hourly budget belongs to the SubDL account — it takes SubDL out of the run,
                    // not the other sources.
                    summary.QuotaStopped++;
                    _quellenAus.Add(MainSearchKey);
                    _api.ResetHourlyCapFlag();
                    _logger.LogWarning("[Sub Scribe] SubDL hourly cap (500/h) — SubDL is out for the rest of this run; "
                        + "the other sources keep uploading (F-M714). Next SubDL budget: next hour.");
                    continue;
                }

                // F-M713 (operator announcement 22.11.2026: „Only subdl drops out"): an exhausted SubDL account
                // takes ONLY SubDL out of the run. The check therefore applies only as long as SubDL still
                // plays along — otherwise it would trigger on every further entry and end the run
                // exactly as it stood here before.
                if (_api.ServerRateLimited && !_quellenAus.Contains(MainSearchKey))
                {
                    // Arrival runs never wait out the daily limit
                    if (IsArrivalRun)
                    {
                        summary.QuotaStopped++;
                        _quellenAus.Add(MainSearchKey);
                        _api.ResetRateLimitFlag();
                        _logger.LogWarning(
                            "[Sub Scribe] Daily limit (429), arrival run — SubDL is out for the rest of this run; "
                            + "the other sources keep uploading (F-M713).");
                        continue;
                    }

                    if (await WaitOutDailyLimitAsync(MainSearchKey, watchdog, runCt).ConfigureAwait(false))
                    {
                        _api.ResetRateLimitFlag();
                        watchdog.Heartbeat();
                    }
                    else
                    {
                        var fireInfoUp = ScheduledTasks.ScribeSchedulerCoordinator.Instance?.GetPendingFireUtc(upload: true);
                        summary.QuotaStopped++;
                        _quellenAus.Add(MainSearchKey);
                        _api.ResetRateLimitFlag();
                        _logger.LogWarning(
                            "[Sub Scribe] SubDL account daily limit (HTTP 429) — SubDL is out for the rest of this run; "
                            + "the other sources keep uploading (F-M713). SubDL restarts {FireLocal} local.{Pending}",
                            fireInfoUp?.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) ?? "see scheduler log",
                            fireInfoUp.HasValue ? string.Empty : " (no pending fire — SubDL rejoins at the next scheduled run)");
                        continue;
                    }
                }

                // F-M594 (operator order 18.11.2026): the pause no longer stands HERE, but
                // as a slot BEFORE the send of the next track (see `WaitForTransferSlotAsync`).
                // The reason is measured: waiting blindly after the transfer gave 8.2 s per
                // track at 600/h instead of 6 s, because extraction and preparation came on top. `dieseSpurHochgeladen`
                // stays as a counter for the summary — the pause no longer hangs on it.
            }

            // F-M1077: Versandschleife (QA, Slot, Senden, Store) abgeschlossen.
            PhaseProbe.Mark(_logger, "versand");

            // F-M88c: when every candidate of this media file has been settled and none
            // failed, mark the whole file complete so future runs skip it entirely.
            if (itemHadCandidates && !itemHadFailures && mediaHash != null)
            {
                Registry.MarkAndFlush(() => Registry.MarkSubtitlesUploaded(mediaHash));
                LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe] FILE COMPLETE {File} — all streams settled", Path.GetFileName(mediaPath));
            }

            // Per-file verdict for the status card ("X subtitles in Y files").
            // Counted once per item at the single exit point of the item body.
            if (itemUploadedThisRun)
            {
                summary.FilesUploaded++;
            }
            else if (itemHadCandidates)
            {
                summary.FilesSkipped++;
            }

            // item done — fine-grained progress
            PhaseProbe.Mark(_logger, "ende");
            MeldeFortschritt(progress, idx, summary, (double)idx / Math.Max(items.Count, 1) * 100);
        }

        _api.DebugTrace -= OnApiTrace;
        _api.Log -= OnApiLog; // F-M232: detach the client's LogInfo channel per run
        _tmdb.Trace -= OnTmdbTrace;
        _tmdb.IdMismatch -= OnIdMismatch; // F-M190: detach per-run handler
        Registry.Flush();
        OshashCache.Flush(); // F-M88c: kill-safe flush of the central OSHash cache
        // (user decision 14.09.2026, REVISED 02.10.2026 — F-M286): the rule used to be "no stats
        // line, no skip aggregates" for the upload, with per-item UPLOADED lines as the only run
        // output. That decision was made when the upload's reject number was a single gate; with the
        // counter now covering every reject path it is the number that explains a run which discarded
        // its whole inventory, and a run that rejected 40 of 40 candidates looked exactly like a run
        // that found nothing (the same blindness F-M183 fixed for the download).
        // What stays: this is ONE line with the two numbers, not a per-reason aggregate — the
        // per-item SKIP lines remain the Verbose detail.
        // F-M247: a dry run uploaded nothing, so its number is labelled hypothetical —
        // "N uploaded" would be a claim the run cannot back.
        // F-M372: every buffer that never filled goes up the single way before the run is closed —
        // an incomplete season must not lose the episodes it did have.
        if (packCoordinator != null)
        {
            // F-M429 (operator order 03.11.2026: "Pack building first, then single uploads"): the pack phase
            // now runs BEFORE the item loop — see the block above the loop. What stays here is the
            // flush: nothing is buffered any more (the packable set is empty), so it is the safety net
            // that makes sure no held-back candidate is lost when a run ends.
            await packCoordinator.FlushAsync(runCt).ConfigureAwait(false);
        }

        // F-M588: pull the SubDL ids of the singles uploaded in this run ONCE afterwards. Stands
        // deliberately here and not in postprocessing: this run still knows every track, its language,
        // its HI flag and its order — the mapping needs no second consumer
        // that races the run for the same list.
        await ResolveDeferredUploadIdsAsync(runCt).ConfigureAwait(false);

        if (summary.IsDryRun)
        {
            LogUtil.Detail(_logger, "[Sub Scribe] LAUF upload — done: item loop {Loop} ms, run total {Total} ms, {Items} item(s) (F-M598)",
                laufTakt.ElapsedMilliseconds - packFertigMs, laufTakt.ElapsedMilliseconds, items.Count);

            LogUtil.Normal(_logger, "[Sub Scribe] upload: finished — lock released. DRY-RUN would have uploaded {N} | {Rejected} rejected, {Refused} refused, {NoVerdict} without answer, {Skipped} stream(s) skipped (F-M609)",
                summary.Uploaded, summary.RejectedCandidates, summary.Refused, summary.NoVerdicts, summary.SkippedStreams);
        }
        else
        {
            LogUtil.Normal(_logger, "[Sub Scribe] upload: finished — lock released. {N} uploaded | {Rejected} rejected, {Refused} refused, {NoVerdict} without answer, {Skipped} stream(s) skipped (F-M609)",
                summary.Uploaded, summary.RejectedCandidates, summary.Refused, summary.NoVerdicts, summary.SkippedStreams);
        }

        return summary;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // F-M23: a run cancelled from outside (user stop marker, Jellyfin restart, task
            // cancel) used to propagate out of RunAsync, so the caller never saw a summary
            // and every subtitle already uploaded by this run stayed invisible in the
            // statistics. Return the partial summary instead — the uploads DID reach SubDL.
            // The cancellation is not swallowed: the caller still learns about it through
            // StopRequested/the stop marker and aborts the cycle.
            LogUtil.Normal(_logger, "[Sub Scribe] upload: cancelled — keeping the partial result. {N} uploaded", summary.Uploaded);
            summary.StopRequested = true;
            return summary;
        }
        catch (OperationCanceledException ex)
        {
            // F-M1036 (measured 14.12.2026, run 19:07–19:13): an abort from INSIDE is no
            // user stop. Until now this block caught every OperationCanceledException and reported
            // „cancelled", although nobody had stopped — no stop marker, no restart, only a
            // request that ran into its deadline (60 s per attempt + wait = the observed 73 s).
            // The retry handler says it itself: „A slow server therefore looked like the user pressing
            // stop." Now it is distinguished: the user token decides. If it is untouched, the
            // partial sum stays, the line names the reason, and the run does not count as a stop.
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] upload: aborted from inside the run — not a stop, the run token was untouched ({Reason}). Keeping the partial result. {N} uploaded",
                ex.Message, summary.Uploaded);
            summary.TimedOut = true;
            return summary;
        }
        finally
        {
            Registry.EndBatch(); // F-M602: writes what the bracket collected

            // F-M785: the run cache is gone. What a run unpacks now lies in the shared store
            // (F-M784) and survives the run — there is nothing left to clean up here, the deadline and the
            // cap of the store take care of that.

            // F-M445 (operator decision 02.11.2026): the end of every upload run re-arms the upload
            // postprocessing, and the last order wins — a run that ends later cancels the earlier
            // order. This is what makes the handle remap (upload id -> entry id) land on the same
            // day the pack was built instead of the next morning.
            //
            // A USER STOP cancels the order instead (operator order 02.11.2026: "A user stop also terminates
            // the scheduled run from postprocessing") — stop means stop, the scheduled run goes
            // with the run it belonged to. The next regular upload run arms it again.
            if (summary.StopRequested)
            {
                ScheduledTasks.ScribeSchedulerCoordinator.Instance?.CancelUploadPostprocessing(
                    $"upload run stopped by the user ({summary.Uploaded} uploaded)");
            }
            else if (PostprocessingSources() is { Count: > 0 } nachlauf)
            {
                // F-M465 (operator order 26.11.2026: "As soon as an upload runs that covers a source with
                // postprocessing (currently only subdl) the pp should be scheduled"): the appointment
                // hangs on the SOURCE with a follow-up, not on the number of uploads. A run that only
                // delivered season containers needs the follow-up just as much — without it the
                // handle number stays.
                ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ArmUploadPostprocessing(
                    $"upload run ended ({summary.Uploaded} uploaded, {summary.SeasonPacksUploaded} season pack(s); postprocessing for {string.Join(", ", nachlauf)})");
            }
            else
            {
                // F-M465: no source with a follow-up in the run — then there is nothing to assign either.
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] upload: no source with a postprocessing pass took part — no postprocessing order armed (F-M465).");
            }

            // F-M684: the summary line of the network work, one per source — in the finally, so that it
            // appears even after an abort.
            Sources.SourceTraffic.WriteSummary(_logger, _sources.Keys);

            // F-M965: the same summary line as in the download — one store, one measure.
            Api.ApiSearchCache.WriteRunSummary(_logger);

            // F-M967/F-M970: the same release on the upload side, likewise under the lock.
            PipelineRunLock.Release(
                _logger,
                "upload",
                () =>
                {
                    Plugin.Instance?.SharedDbContext.ReleaseTracker();
                    Qa.QaGates.ReleaseDetector(); // F-M1086
                });
        }
    }

    // F-M659: `ProcessAndUploadAsync` stood here — according to its own comment without
    // a caller since 28.09.2026, and it carried the reference to the likewise removed one-pass copy. Dead code,
    // which kept a second version of the extraction alive, is a trap for the next
    // change: it is found while searching for the path and used by accident.

    /// <summary>
    /// F-M69: local QA screening WITHOUT any API call — the gates F-M13–M16,
    /// the size floor and the content-hash dedup. Returns the reject reason
    /// (or null when the content passes) plus the computed content hash.
    /// </summary>

    /// <summary>
    /// F-M596: the subtitle positions of a file for the lookahead — the same selection as in the run
    /// (<see cref="SidecarNaming.IsDialogueStream"/> against the unfiltered subtitle list, because
    /// ffmpeg counts ALL subtitle tracks with <c>0:s:N</c>). Read-only, no store question: the
    /// lookahead should extract exactly what the run needs next, but judge nothing.
    /// </summary>
    /// <param name="itemId">The file that would be next.</param>
    /// <returns>The positions, ascending.</returns>
    private List<int> TextSubtitlePositions(Guid itemId)
    {
        var alle = _mediaSourceManager.GetMediaStreams(itemId)?
            .Where(s => s.Type == MediaStreamType.Subtitle && !s.IsExternal)
            .ToList() ?? new List<MediaStream>();

        return alle
            .Select((stream, position) => (stream, position))
            .Where(x => Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsDialogueStream(x.stream))
            .Select(x => x.position)
            .ToList();
    }

    private string? ScreenContentQa(string srtContent, string lang, long runtimeMs, out string contentHash, out string? correctedLang, out bool qaFail)
    {
        correctedLang = null;
        contentHash = ContentHashRegistry.ComputeHash(srtContent);
        qaFail = false;

        string? gate = GateReject(srtContent, lang, runtimeMs, out correctedLang);
        if (gate != null)
        {
            // F-M595: a verdict of the QUALITY gates — that is the only case the statistics count.
            qaFail = true;
            return gate;
        }

        // F-M17x: server-side duplicate verdict learned from previous runs
        if (Registry.IsRemoteDuplicate(contentHash))
        {
            return "duplicate-remote";
        }

        // F-M17c: content-hash dedup
        if (Registry.IsContentKnown(contentHash))
        {
            return "duplicate-content";
        }

        return null;
    }

    /// <summary>
    /// F-M389: the gates of 3.1 alone — size floor, cue count, SRT structure, sync — without the
    /// duplicate verdicts that <see cref="ScreenContentQa"/> adds on top.
    /// <para>
    /// The pack filler needs exactly this half. It asks the registry itself, and there "known" is the
    /// ANSWER the pack depends on ("this text was uploaded before"), not a refusal — a filler that
    /// went through <see cref="ScreenContentQa"/> would condemn every candidate it is supposed to
    /// find. The gates are shared rather than copied so a filler can never carry a track into a pack
    /// that the single path would have thrown away.
    /// </para>
    /// </summary>
    /// <param name="srtContent">Canonical subtitle text.</param>
    /// <param name="lang">Language the text is offered as.</param>
    /// <param name="runtimeMs">Item runtime in milliseconds (0 when unknown).</param>
    /// <param name="correctedLang">Language the content actually speaks, when a confident verdict differs from the tag.</param>
    /// <returns>The reject reason, or null when the text passes.</returns>
    private string? GateReject(string srtContent, string lang, long runtimeMs, out string? correctedLang)
    {
        correctedLang = null;

        // B1 simple size gate (full QA is B2/F-M13–M16)
        if (srtContent.Length < 2048)
        {
            return "too-small";
        }

        // ---- B2 QA gates (F-M13–M16), each opt-in via config checkbox ----
        var stats = Qa.QaGates.ParseSrt(srtContent);

        // F-M15 + F-M375 (operator order 01.11.2026): language verification — detected content
        // language vs. stream tag. A track whose tag does not match its text is not thrown away any more: the
        // detected language wins and the subtitle goes up under it, which is what the tag
        // should have said in the first place. Only the checkbox decides whether this runs.
        if (_config.QaVerifyLanguage)
        {
            correctedLang = Qa.QaGates.CorrectedLanguage(lang, srtContent);

            // null → tag holds, or no confident verdict → nothing to correct (fail-open)
        }

        // F-M16: minimum cue count (≥30) — beyond the hard 2 KB size floor
        if (_config.QaMinCues && (stats == null || stats.CueCount < 30))
        {
            return $"qa-too-few-cues ({stats?.CueCount ?? 0})";
        }

        // F-M13: SRT parser validation — timings parseable, monotonic starts, plausible durations
        if (_config.QaValidateSrt)
        {
            if (stats == null)
            {
                return "qa-invalid-srt (no cue timings)";
            }

            if (!stats.Monotonic)
            {
                return "qa-invalid-srt (non-monotonic timestamps)";
            }

            if (stats.MinCueMs <= 100 || stats.MaxCueMs >= 600_000)
            {
                return $"qa-invalid-srt (cue duration {stats.MinCueMs}–{stats.MaxCueMs} ms)";
            }
        }

        // F-M14: sync plausibility — cue span vs. item runtime, concentration check
        if (_config.QaCheckSync && stats != null && runtimeMs > 0)
        {
            if (stats.LastEndMs > runtimeMs + 300_000)
            {
                return $"qa-sync (span {stats.LastEndMs / 60000} min > runtime + 5 min)";
            }

            if ((stats.LastEndMs - stats.FirstStartMs) < runtimeMs / 10)
            {
                return "qa-sync (cues concentrated in <10% of runtime)";
            }
        }

        return null;
    }

    /// <summary>
    /// F-M48: finds loose SRT files next to the media file. Returns (path, language, HI, forced) tuples.
    /// <para>
    /// The name is read by <see cref="Registry.SidecarNaming"/>, the one parser — this method used to
    /// carry its own copy and the copies drifted.
    /// </para>
    /// </summary>
    /// <param name="mediaPath">Media file path.</param>
    /// <returns>One entry per loose sidecar.</returns>
    /// <remarks>
    /// Operator order 17.11.2026 ("please do not upload 5xer sidecars at all"): the reserved
    /// original block (slot 50–99) is filtered out here, at the one place upload candidates enter the
    /// run. Those files are the unsynchronized copies a correction keeps beside its result — publishing
    /// them would put the raw take up next to the corrected one under the same episode.
    /// </remarks>
    /// <summary>
    /// F-M556 (finding 16.11.2026: „Why is nothing being sent?"): does this source still need work
    /// for one of the loose sidecars next to the file?
    /// <para>
    /// THE RULE SO FAR STOOD ONLY IN THE ENQUEUER: it enqueued an item when everything embedded was done,
    /// but a sidecar stayed open (<c>SidecarsNeedWork</c>). The head of the run knew only the
    /// embedded tracks and therefore threw such items away in EVERY cycle — in the 21:28 cycle **292**
    /// discards at **0** uploads, and the sidecar was never sent. Now the question exists
    /// ONCE, and both places call it.
    /// </para>
    /// <para>
    /// Per source, not „somewhere": a tvst upload does not keep the pair out of the SubDL run. A
    /// REFUSAL stays source-neutral (verdict on the subtitle), a known find without
    /// source evidence likewise — the provenance gate blocks it anyway. An unreadable sidecar
    /// answers „yes" (work instead of skip).
    /// </para>
    /// </summary>
    /// <param name="loose">The loose sidecars of the file.</param>
    /// <param name="mediaHash">Media hash of the file they belong to.</param>
    /// <param name="quelle">The source in question.</param>
    /// <param name="registry">The registry to ask.</param>
    /// <returns>True when at least one sidecar still needs this source.</returns>
    public static bool SidecarsNeedWorkFor(
        List<(string Path, string Lang, bool HearingImpaired, bool Forced)> loose,
        string? mediaHash,
        Configuration.SubtitleProvider quelle,
        Registry.ContentHashRegistry registry)
    {
        if (loose == null || loose.Count == 0)
        {
            return false;
        }

        if (string.IsNullOrEmpty(mediaHash))
        {
            return true; // without a media hash no mark can be read — work instead of skip
        }

        foreach (var (loosePath, looseLang, looseHi, _) in loose)
        {
            if (registry.IsUploadedTo(mediaHash, looseLang, looseHi, quelle))
            {
                continue;
            }

            string looseContent;
            try
            {
                looseContent = File.ReadAllText(loosePath);
            }
            catch
            {
                return true; // unreadable sidecar → let the pipeline decide
            }

            string looseHash = Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry.ComputeHash(looseContent);
            if (registry.IsSidecarUploadedTo(looseHash, quelle) || registry.SidecarRejectedReason(looseHash) != null)
            {
                continue;
            }

            // F-M728: the same no, the same effect for the sidecar. It carries no video-track
            // position, its key is -1 (that is how the send path writes it), and without this line
            // a file considered itself open because mst never gets it (measured 24.11.2026:
            // „Sister.Act.2 … still open: moviesubtitles" in every run).
            if (Jellyfin.Plugin.SubScribe.Registry.SourceRefusalStore.RefusedAtPosition(
                    mediaHash, -1, quelle, looseHash, out _))
            {
                continue;
            }

            // F-M1167/F-M1168 (operator 25.12.2026: "Irgendeine Herkunft reicht ja", "Hochgeladen ja
            // eigentlich pro source"): eine lose Datei ist kein eigener Kandidat mehr, sobald eine Herkunft
            // an ihr steht ODER der Bestand sie als FUND kennt (heruntergeladen oder beim Abholen
            // abgelehnt). Eine Upload-Quittung sperrt hier bewusst NICHT: sie gilt je Quelle und wird oben
            // je Ziel gefragt — was bei einer Quelle liegt, darf zu einer zweiten gehen. Ohne jede Spur
            // ist die Datei die Handkopie des Betreibers.
            if (registry.GetOrigin(looseHash).Origin is not null || registry.HasFindTrace(looseHash))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    public static List<(string Path, string Lang, bool HearingImpaired, bool Forced)> FindLooseSrts(
        string mediaPath,
        IReadOnlyList<(string Path, string? Lang, bool HearingImpaired, bool Forced)>? listing = null)
        => (listing ?? Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.List(mediaPath))
            // Upload stays SRT-only: the QA reader parses SRT cue text, and SubDL takes `.srt`
            // (a `.ass` would be rejected as structure damage and recorded as a rejected content).
            // The other containers count towards COVERAGE (see SidecarNaming.List), not towards uploads.
            .Where(x => x.Path.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
            .Where(x => !Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsOriginalSidecar(x.Path, mediaPath))
            .ToList();

    /// <summary>
    /// F-M806: a corrected copy
    /// carries different bytes than the retained original and therefore a different content sum; the
    /// question about the content alone (F-M804) cannot catch it. The range 51–99 arises
    /// exclusively for a FETCHED original (F-M315: the lock is a property of the
    /// number), so a copy lying next to such an original of the same language and
    /// variant inherits its provenance. The mark is written for ITS hash — so the
    /// lock applies across the content from the next run on, and the legacy stock for which no
    /// mark exists is settled with it in the first run.
    /// </summary>
    /// <param name="mediaPath">Media file the sidecar belongs to.</param>
    /// <param name="loosePath">The sidecar under consideration for upload.</param>
    /// <param name="looseLang">Its language token.</param>
    /// <param name="looseHi">Whether it is the hearing-impaired variant.</param>
    /// <param name="looseHash">Content hash of the sidecar as it lies on disk.</param>
    /// <param name="mediaHash">Media hash, when known.</param>
    /// <param name="inheritedFrom">File name of the kept original the provenance was inherited from.</param>
    /// <returns>True when provenance was inherited — the caller must skip the file.</returns>
    private bool TryInheritKeptOriginalProvenance(
        string mediaPath,
        string loosePath,
        string looseLang,
        bool looseHi,
        string looseHash,
        string? mediaHash,
        out string? inheritedFrom)
    {
        inheritedFrom = null;
        if (string.IsNullOrEmpty(mediaPath) || string.IsNullOrEmpty(loosePath) || string.IsNullOrEmpty(looseLang))
        {
            return false;
        }

        foreach (var (keptPath, keptLang, keptHi, keptForced) in Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.List(mediaPath))
        {
            if (keptForced
                || !Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsOriginalSidecar(keptPath, mediaPath)
                || !string.Equals(keptLang, looseLang, StringComparison.OrdinalIgnoreCase)
                || keptHi != looseHi)
            {
                continue;
            }

            string kept;
            try
            {
                kept = File.ReadAllText(keptPath);
            }
            catch
            {
                return false;
            }

            string keptHash = Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry.ComputeHash(kept);
            (string? Origin, string? OriginId) herkunft = Registry.GetOrigin(keptHash);
            Registry.MarkAndFlush(() => Registry.MarkDownloaded(
                looseHash,
                mediaHash ?? string.Empty,
                looseLang,
                looseHi,
                fileName: Path.GetFileName(loosePath),
                path: loosePath,
                origin: herkunft.Origin,
                originId: herkunft.OriginId));
            inheritedFrom = Path.GetFileName(keptPath);
            return true;
        }

        return false;
    }

    /// <summary>
    /// F-M71: resolves a loose-file language token (2-letter direct, 3-letter ISO 639-2 via mapper).
    /// </summary>
    /// <summary>
    /// Translates the persisted reject codes into a human-readable log phrase.
    /// Only used for log output — the registry keeps storing the original codes so
    /// lookups stay stable across plugin versions.
    /// </summary>
    private static string ExplainReject(string? reason)
    {
        if (string.IsNullOrEmpty(reason))
        {
            return "rejected earlier";
        }

        if (reason.StartsWith("qa-lang-mismatch", StringComparison.Ordinal))
        {
            // "qa-lang-mismatch (tag SK, content IT)" → readable form
            // F-M375: no reject of this kind is written any more; rows from older runs stay readable.
            return string.Concat("quality gate: subtitle language did not match its tag (", reason.AsSpan("qa-lang-mismatch ".Length), ")");
        }

        return reason switch
        {
            "too-small" => "quality gate: subtitle too small",
            "duplicate-remote" => "SubDL already has this exact subtitle content (different release name)",
            "duplicate-content" => "identical subtitle already known in this file",
            "duplicate-self-echo" => "uploaded earlier in this run (self-echo lock, F-M142)",
            "duplicate-release" => "SubDL already has this release",
            "und-off (F-M74)" => "untagged stream skipped (resolve-und disabled)",
            "und-too-small (2 KB floor, F-M74)" => "untagged stream: too little text to detect a language",
            "und-detection-failed (F-M74)" => "untagged stream: language could not be detected",
            "no-imdb" => "item has no IMDb id — cannot upload",
            "no-season-ep" => "item has no season/episode numbers — cannot upload",
            "second-source-no-tmdb-id" => "no TMDb id, so there is no leading title for tvsubtitles.net (F-M501)",
            "second-source-no-series-record" => "TMDb answered no series record, so name and year are unknown (F-M501)",
            "second-source-no-language" => "the site does not carry this language, so it can never take it (F-M538)",
            _ => reason
        };
    }

    private static string? ResolveLooseLangToken(string token)
    {
        if (token.Length == 2)
        {
            return token.ToUpperInvariant();
        }

        if (token.Length == 3)
        {
            return LanguageMapper.MapToSubdl(token);
        }

        return null;
    }

    /// <summary>
    /// F-M30 (order 17.10.2026, "the full md5 makes sense"): the upload filename carries the content
    /// hash, so two uploads of the same item and language are told apart by what is INSIDE them
    /// rather than by who sent them.
    /// </summary>
    /// <remarks>
    /// Shape: imdb id, season/episode, hash, language, extension — the hash sits directly in front of
    /// the language, so the last two parts before the extension are always "what is inside" and "which
    /// language it is" (operator choice 18.10.2026).
    /// <para>
    /// The hash is the MD5 over the normalized bytes SubDL receives
    /// (<see cref="ContentHashRegistry.ComputeHash"/>), which makes it recomputable from the delivered
    /// file — a check, not a claim. It is deliberately the FULL 32 hex characters: the name is where
    /// a wrong pairing would be read by people, so uniqueness beats brevity.
    /// <para>
    /// It is not an installation, run or user identifier. F-M29 still forbids anything that links
    /// uploads to a user, a library, a path or a server; a content hash links nothing but files that
    /// are byte-identical after normalization, which is a property of the subtitle, not of the sender.
    /// </para>
    /// </remarks>
    /// <summary>
    /// F-M350: the frame rate code this item's video reports. Hands BOTH rates to
    /// <see cref="ScribeFramerate.CodeFor(double?, double?)"/>, which takes the average first and falls
    /// back to the real rate when the average is not a rate at all (measured on the operator's library:
    /// 27 files report 1000 in the average field with a correct real rate). Wrapped because
    /// GetMediaStreams can throw for an item that is being re-scanned, and a missing rate must cost a
    /// metadata field, never the upload.
    /// <para>
    /// Called ONCE per item, before the candidate loop: the answer is a property of the video, not of
    /// the subtitle track, so an item with four uploadable tracks must not look it up four times.
    /// </para>
    /// </summary>
    private string GetFramerateCode(BaseItem item)
    {
        try
        {
            var video = _mediaSourceManager.GetMediaStreams(item.Id)?
                .FirstOrDefault(s => s.Type == MediaStreamType.Video);
            if (video == null)
            {
                return ScribeFramerate.Unknown;
            }

            return ScribeFramerate.CodeFor(video.AverageFrameRate, video.RealFrameRate);
        }
        catch
        {
            return ScribeFramerate.Unknown;
        }
    }

    /// <summary>
    /// F-M376: resolution and codec of the item's video, read from the stream. A missing or throwing
    /// stream costs the release name a token, never the upload.
    /// </summary>
    /// <param name="item">Media item.</param>
    /// <returns>Height in pixels and codec name, both nullable.</returns>
    private (int? Width, int? Height, string? Codec) GetVideoFacts(BaseItem item)
    {
        try
        {
            var video = _mediaSourceManager.GetMediaStreams(item.Id)?
                .FirstOrDefault(s => s.Type == MediaStreamType.Video);
            if (video == null)
            {
                return (null, null, null);
            }

            // F-M380: the width decides the resolution token; the height is cropped on many encodes.
            return (video.Width, video.Height, video.Codec);
        }
        catch
        {
            return (null, null, null);
        }
    }

    /// <summary>
    /// F-M799: the file name that ONE source gets — with the language code THIS source uses.
    /// </summary>
    /// <remarks>
    /// Until 12.3.8.87 the name was built once, with the SubDL letter separator, and sent to all three sources:
    /// tvsubtitles.net and moviesubtitles.org read an identifier in the file name that they
    /// themselves write differently (<c>CS</c> versus <c>cz</c>, <c>EL</c> versus <c>gr</c>, <c>ZH</c> versus
    /// <c>cn</c>, <c>JA</c> versus <c>jp</c>). Now the name asks the bridge of the source it
    /// goes to. If the source does not use the language, the name keeps the client's code — the
    /// send refuses anyway then, and a name without a language would be worse than one with.
    /// </remarks>
    /// <param name="quelle">The source the name goes to.</param>
    /// <param name="isSeries">True for an episode, false for a film.</param>
    /// <param name="imdbId">The IMDb identifier as it appears in the name.</param>
    /// <param name="season">The season.</param>
    /// <param name="episode">The episode.</param>
    /// <param name="language">The language, in whichever spelling.</param>
    /// <param name="contentHash">The content hash of the subtitle.</param>
    /// <param name="hearingImpaired">True for the hearing-impaired version.</param>
    /// <returns>The file name with this source's language code.</returns>
    private static string SourceFileName(
        Configuration.SubtitleProvider quelle, bool isSeries, string imdbId, int season, int episode,
        string language, string contentHash, bool hearingImpaired, string? releaseName = null,
        string? baseName = null)
    {
        // F-M735: what is asked is the LANGUAGE INFORMATION OF THE SOURCE, not the table of an HTTP client. Every
        // source says itself how an ISO code is spelled on its site.
        // F-M1194 (operator 27.12.2026: "Ok für die Empfehlung"): the name carries the LANGUAGE in the
        // house spelling — three letters, lower case (eng, deu). The source keeps hearing its own code in
        // the language FIELD of the request, so nothing is lost where the site actually reads it.
        string kennung = (LanguageMapper.Canonical(language) ?? language ?? string.Empty).Trim().ToLowerInvariant();
        if (kennung.Length == 0)
        {
            kennung = Api.Endpoints.SourceOrder.KeyOf(quelle);
        }

        return BuildNeutralName(
            isSeries, imdbId, season, episode,
            kennung,
            contentHash,
            hearingImpaired,
            releaseName,
            baseName);
    }

    private static string BuildNeutralName(
        bool isSeries, string imdbId, int season, int episode, string lang, string contentHash,
        bool hi = false, string? releaseName = null, string? baseName = null)
        => Sources.SourceNeutral.SendFileName(isSeries, imdbId, season, episode, lang, contentHash, hi, releaseName, baseName);

    /// <summary>
    /// F-M1194: the title of the series a media file belongs to, read from its path — the folder of the
    /// series, and when the file sits in a season folder, the folder above it. Nothing is invented: a path
    /// without a usable folder gives the empty string, and the name then falls back to the release name.
    /// </summary>
    /// <param name="mediaPath">The path of the media file.</param>
    /// <returns>The series title, or the empty string.</returns>
    private static string SeriesTitleFromPath(string? mediaPath)
    {
        if (string.IsNullOrWhiteSpace(mediaPath))
        {
            return string.Empty;
        }

        string? ordner = Path.GetDirectoryName(mediaPath);
        if (string.IsNullOrEmpty(ordner))
        {
            return string.Empty;
        }

        string name = Path.GetFileName(ordner);
        if (System.Text.RegularExpressions.Regex.IsMatch(
                name,
                @"^(S\d{1,2}|Season[ ._-]?\d{1,2}|Specials|Staffel[ ._-]?\d{1,2})$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            ordner = Path.GetDirectoryName(ordner) ?? ordner;
            name = Path.GetFileName(ordner);
        }

        return name.TrimStart('.');
    }

    /// <summary>
    /// F-M71:
    /// detects a hearing-impaired (SDH) embedded subtitle stream. Sources, in order:
    /// the JF stream Title ("SDH"/"Hearing Impaired" — set by MediaElch/ TinyMediaManager
    /// or JF metadata) and the stream's own flag as a fallback.
    /// </summary>
    /// <summary>
    /// F-M88c/d (user decision 10.09.2026): OSHash with central cache — oshash-cache.json
    /// in the plugin data dir, never a sidecar next to the media. Fingerprint (size+mtime)
    /// mismatches always recompute (file replaced/remuxed/repaired detected immediately);
    /// the OshashRefresh cadence bounds trust time. Always = plain recompute every run.
    /// </summary>
    private string? MediaHashFor(string mediaPath)
    {
        // F-M119 (user decision 14.09.2026): the uploader is LAZY-ONLY — it trusts
        // the cache until a size+mtime fingerprint mismatch (the OshashRefresh
        // cadence is enforced by the scheduler-driven ScribeOshashRefreshTask on
        // its own diced WEEKLY anchor, NOT here). Cache miss (file never seen) →
        // compute self-healing so brand-new uploads keep working.
        long size = new System.IO.FileInfo(mediaPath).Length;
        long mtimeUnix = (long)(System.IO.File.GetLastWriteTimeUtc(mediaPath) - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;

        string? cached = OshashCache.Lookup(mediaPath, size, mtimeUnix, TimeSpan.Zero, out _);
        if (cached != null)
        {
            return cached;
        }

        string? computed = Registry.GetMediaHash(mediaPath);
        if (computed != null)
        {
            OshashCache.Store(mediaPath, computed, size, mtimeUnix);
            // F-M88c: stores are rare (only on fingerprint mismatch or refresh expiry) —
            // flush immediately so a cancelled/killed run keeps every hash it computed.
            OshashCache.Flush();
        }

        return computed;
    }


    /// <summary>
    /// Shared upload path for embedded (extracted) and loose (file) SRT content (F-M48).
    /// srtContent: the subtitle text; loosePath: originating loose file or null for embedded.
    /// </summary>
    /// <summary>
    /// F-M590: writes the mark of ONE source immediately after its answer. Only the fields of this source
    /// are set — <c>MarkEmbed</c>/<c>MarkSidecar</c> write known identifiers individually and
    /// leave those of the other source standing (F-M488), so a second report of the same track overwrites
    /// nothing. If a site names no id, a mark of its own is issued as before (F-M488).
    /// The call comes from the concurrently running sources, hence a lock.
    /// </summary>
    /// <param name="quelle">Which source answered.</param>
    /// <param name="id">The id it reported, if any.</param>
    /// <param name="mediaHash">Media hash of the row.</param>
    /// <param name="subPos">Stream position (embedded).</param>
    /// <param name="lang">Language code.</param>
    /// <param name="hearingImpaired">HI flag.</param>
    /// <param name="forced">Forced flag.</param>
    /// <param name="loosePath">Sidecar path, when the upload came from a loose file.</param>
    /// <param name="contentHash">Content hash of the text.</param>
    private void MarkSourceUploadNow(
        Configuration.SubtitleProvider quelle, string? id, string? mediaHash, int subPos, string lang,
        bool hearingImpaired, bool forced, string? loosePath, string contentHash)
    {
        string marke = string.IsNullOrWhiteSpace(id) ? "own:" + Guid.NewGuid().ToString("N") : id;
        var jetzt = DateTime.UtcNow;
        // F-M769: the column the mark belongs in comes from the SEAT of the source (the legacy schema
        // carries one column per legacy source; step B drops it together with the columns).
        var spalten = MarkColumns(quelle);
        string? subdlId = spalten.Subdl ? marke : null;
        string? tvstId = spalten.Tvst ? marke : null;
        string? msubId = spalten.Msub ? marke : null;
        string? osId = spalten.Os ? marke : null;

        lock (_sofortMarkeLock)
        {
            if (loosePath != null)
            {
                Registry.MarkAndFlush(() => Registry.MarkSidecar(
                    contentHash, mediaHash ?? contentHash, lang, hearingImpaired, forced,
                    SubtitleStatus.Uploaded,
                    fileName: Path.GetFileName(loosePath), path: loosePath,
                    subdlUploadId: subdlId,
                    tvSubtitlesUploadId: tvstId,
                    moviesubtitlesUploadId: msubId,
                    subdlUploadedAt: subdlId != null ? jetzt : null,
                    tvSubtitlesUploadedAt: tvstId != null ? jetzt : null,
                    moviesubtitlesUploadedAt: msubId != null ? jetzt : null,
                    osUploadId: osId,
                    osUploadedAt: osId != null ? jetzt : null));
            }
            else
            {
                Registry.MarkAndFlush(() => Registry.MarkEmbed(
                    mediaHash, subPos, lang, hearingImpaired,
                    SubtitleStatus.Uploaded, contentHash: contentHash, forced: forced,
                    subdlUploadId: subdlId,
                    tvSubtitlesUploadId: tvstId,
                    moviesubtitlesUploadId: msubId,
                    subdlUploadedAt: subdlId != null ? jetzt : null,
                    tvSubtitlesUploadedAt: tvstId != null ? jetzt : null,
                    moviesubtitlesUploadedAt: msubId != null ? jetzt : null,
                    osUploadId: osId,
                    osUploadedAt: osId != null ? jetzt : null));
            }
        }

        LogUtil.PerItem(_config.LogMode, _logger,
            "[Sub Scribe] {Source} recorded right away for {File} [{Lang}] — the other source cannot take the record with it any more (F-M590).",
            Api.Endpoints.Provenance.Name(quelle), Path.GetFileName(loosePath ?? "?"), lang);
    }

    private async Task<UploadResult> UploadSrtContentAsync(
        string? loosePath,
        string mediaPath,
        string lang,
        string imdbId,
        int season,
        int episode,
        bool isSeries,
        string? mediaHash,
        CancellationToken ct,
        string? srtContent = null,
        long runtimeMs = 0,
        bool skipPrecheck = false,
        string? tmdbId = null,
        bool hearingImpaired = false,
        int subPos = -1,
        bool forced = false,
        string framerate = ScribeFramerate.Unknown)
    {
        // F-M597 (operator approval 18.11.2026: „Ja", after the measurement „8.4 s without a single
        // log line"): the track is measured. Measured on 18.11.2026, the gap between two
        // uploads was 9.6 s (median, rate 500/h) — of which 2.0 s network and the rest in a block that
        // logged nothing. This line makes it visible: QA, source gates, slot, send.
        // It stands on `Detail` and is thus visible only in the Detail log mode.
        var takt = System.Diagnostics.Stopwatch.StartNew();
        long qaMs = 0, quellenMs = 0, slotMs = 0, versandMs = 0;
        // F-M1080: the same places as the times, only with allocated bytes.
        long allocTakt = GC.GetTotalAllocatedBytes(false);
        long allocQa = 0, allocQuellen = 0, allocSlot = 0, allocVersand = 0;

        // F-M429 (operator order 03.11.2026): a position a pack of this run already carries is not
        // uploaded single. The pack is the only carrier — a second copy beside it would be the very
        // duplicate the pack deletes again (F-M391). Positions of a pack that failed are not in the
        // set and reach this line as usual.
        // F-M585 (operator order 17.11.2026: „Subdl allows single uploads that are at the same time
        // part of a season pack"): until today the exit F-M429 stood here — „what the
        // pack of this run carries does not additionally go up as a single", written into the store as refusal
        // `pack-carries-it` (127 rows). SubDL allows both, so the
        // position now goes up as a single AND stands in the pack. The note remains as a line in the log.
        if (isSeries && season > 0 && _packAbsorbed.Contains((imdbId, season, lang.ToUpperInvariant(), hearingImpaired)))
        {
            LogUtil.PerItem(
                _config.LogMode,
                _logger,
                "[Sub Scribe] {File} [{Lang}] — carried by the pack built in this run and sent as a single beside it (F-M585, the pack row lists this episode: {Covered}).",
                Path.GetFileName(mediaPath), lang,
                CoveredByPack(imdbId, season, lang, hearingImpaired, episode) ? "yes" : "no");
        }

        // F-M48: loose file — read from disk
        if (srtContent == null && loosePath != null)
        {
            try
            {
                srtContent = await Jellyfin.Plugin.SubScribe.Api.SubtitleTextDecoding
                    .ReadAsync(loosePath, null, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return UploadResult.Failed("read failed: " + ex.Message);
            }
        }

        if (string.IsNullOrEmpty(srtContent))
        {
            return UploadResult.Failed("empty content");
        }

        // F-M185 safety net: the canonical form is established in phase 1, but this
        // method is also reachable directly (retry path, loose-path fallback above).
        // Normalizing again is idempotent and guarantees the bytes handed to SubDL
        // are exactly the bytes ComputeHash saw — the invariant the duplicate
        // detection on both sides depends on.
        srtContent = ContentHashRegistry.NormalizeSrt(srtContent);

        // F-M69: QA + content dedup run in phase 1 (ScreenContentQa) BEFORE the
        // batched search — this path is only reached with skipPrecheck=true from
        // the phase-3 loop. A direct call without the flag (retry path) keeps the
        // full inline QA as a safety net.
        string contentHashEarly = ContentHashRegistry.ComputeHash(srtContent);
        if (!skipPrecheck)
        {
            // F-M218: deliberately NOT counted here. The QA statistics counter is
            // incremented in the phase-1 precheck (the normal path, where the run
            // summary is in scope); counting this safety net as well would report
            // one rejection twice. This branch only runs for a direct/retry call.
            string? qaReject = ScreenContentQa(srtContent, lang, runtimeMs, out _, out string? correctedLang, out _);
            if (qaReject != null)
            {
                return UploadResult.Skipped(qaReject);
            }

            // F-M375: the retry path corrects the same way the phase-1 precheck does.
            lang = correctedLang ?? lang;
        }

        qaMs = takt.ElapsedMilliseconds; // F-M597
        allocQa = GC.GetTotalAllocatedBytes(false); // F-M1080


        // F-M29/F-M30: neutral filename, no user-identifying data; the content hash keeps two uploads
        // of the same item and language apart without identifying anybody (full MD5, order 17.10.2026)
        string serienBasis = isSeries
            ? Sources.SourceNeutral.SeriesBase(SeriesTitleFromPath(mediaPath), season, episode,
                Path.GetFileNameWithoutExtension(mediaPath))
            : string.Empty;
        string neutralName = BuildNeutralName(
            isSeries, imdbId, season, episode, lang, contentHashEarly, hearingImpaired,
            Path.GetFileNameWithoutExtension(mediaPath), serienBasis);

        string releaseName = Path.GetFileNameWithoutExtension(mediaPath);

        // F-M344: the source quality this upload reports. The subtitle's OWN name decides — a loose
        // sidecar states where that subtitle came from — and the container's name is read only when
        // the own name says nothing. Unrecognized stays "web", which is what shipped before.
        string quality = SourceQuality.Detect(loosePath, mediaPath);

        // F-M350 (operator order 18.10.2026): the frame rate code this upload reports, computed once
        // per item by the caller; anything outside SubDL's table is "0" (default/unknown), which is
        // what shipped before, so an unusual rate cannot become a wrong claim.

        // F-M22: dry run — no API calls. F-M496: the CHAIN's own dry-run line is per source and sits
        // in the batch block above (before this method is even reached); this guard stays as the last
        // door, so a caller that arrives here in dry mode still sends nothing.
        if (_config.DryRun)
        {
            LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe] DRY-RUN would upload {Name} [{Lang}]", neutralName, lang);

            return UploadResult.Skipped("dry-run");
        }

        // F-M184 (23.09.2026): the legacy inline duplicate pre-check was removed with
        // the phase-2 batched search. Duplicate handling is delegated to postprocessing.
        // NOTE: skipPrecheck stays — it still guards the QA safety net above.
        // F-M71 (user decision 09.09.2026 "if both are present, give both to the uploader"):
        // tmdb_id is the SubDL-recommended field; imdb_id rides along too. The API-side
        // precedence rule (tmdb empty → imdb only; both → both) lives in the client —
        // here we simply forward what JF metadata provided.
        // F-M485 (operator order 15.11.2026: "please make both upload and download individually switchable
        // via the toggles"): the UPLOAD follows its switches. SubDL is called exactly as before when
        // its switch is on — including the response body the caller reads below, which is why this is
        // not folded into a generic call. The second source joins only when its switch is on, and only
        // when SubDL is off or did not take the subtitle.
        // F-M487 (operator order 15.11.2026): no cross-contamination. The subtitle's provenance is read
        // from the store by its content hash; a known provenance may only go back to its OWN source.
        // Unknown provenance (hand copy, embedded track, older row) stays allowed everywhere.
        var herkunft = Registry.GetOrigin(contentHashEarly).Origin;
        // F-M489: the decision for BOTH sources in one place — switch, provenance (F-M487) and
        // "this source already has it" (F-M488). A re-up to the same source is just as unwanted
        // as a cross-contamination, and SubDL's old status must not block tvsubtitles.
        // F-M721: the targets come from the registry — which source carries this media kind is said by
        // the source itself. A further source runs along without a change at this place.
        var gate = Api.Endpoints.UploadGate.Decide(
            herkunft,
            Api.Endpoints.UploadGate.TargetsFrom(
                _sources,
                isSeries,
                switchedOn: SourceAllowed,
                // F-M669: the mark of this track position — a sidecar asks under its fixed
                // position, an embedded track under its stream position.
                alreadyThere: key => AlreadyAt(
                    key, mediaHash, SourceStore.PositionOf(loosePath != null, subPos), lang, hearingImpaired)));
        if (gate.SkipReason is not null)
        {
            LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe] {Name} [{Lang}] — skipped: {Reason}",
                neutralName, lang, gate.SkipReason);
            return UploadResult.Skipped(gate.SkipReason);
        }

        // F-M500 (operator order 15.11.2026): a known provenance blocks ALL sources. The line
        // names it, so that the run shows WHERE the text comes from and why it goes up nowhere.
        if (Api.Endpoints.Provenance.OriginBlockedReason(herkunft) is { } herkunftGesperrt)
        {
            LogUtil.PerItem(_config.LogMode, _logger,
                "[Sub Scribe] {Name} [{Lang}] — {Reason}", neutralName, lang, herkunftGesperrt);
        }

        // F-M495 (operator order 15.11.2026) / F-M509 (clarification: „Tvst is splitted into tvst and
        // moviesub itself"): ONE loop over the responsible sources — no case distinction
        // any more that throws „everything except SubDL" into one branch. What stands in the list is decided by the
        // order (family level) and the media kind: for a series SubDL and
        // tvsubtitles.net stand in it, for a film SubDL and moviesubtitles.org.
        //
        // PER SOURCE it holds: own switch, own configuration, own gate (provenance F-M487,
        // „this source already has it" F-M488), own attempt, own result, own mark — and an
        // error at ONE source does not end the chain (the next one's attempt continues).
        // Exactly for that reason the result is collected in one store PER SOURCE and not in two
        // named variables.
        var quellenReihenfolge = UploadSourceOrder(isSeries);
        var ergebnisse = new Dictionary<Configuration.SubtitleProvider, UploadResult>();
        var zustaendig = new List<Configuration.SubtitleProvider>();

        // F-M587 (operator order 17.11.2026: „Parallel to subdl and tvst, so to speak"): the sources
        // run SIMULTANEOUSLY per track instead of one after another. Measured on 17.11.2026 on one track
        // (Elle S01E08): tvst 0.9 s, SubDL 6.8 s — the old chain waited for both in sequence
        // (17.5 s per track, of which 9.8 s cadence). The cadence stays, but it is no longer paid twice per
        // track, and the short tvst branch disappears inside the long SubDL branch.
        //
        // Offset: the second source starts 0-5 % of the transfer cadence later (at 400/h that is up to
        // 0.45 s), so that no two requests leave the same run in the same millisecond —
        // the operator wanted „a small offset plus minus 5 percent", not a simultaneous start.
        //
        // What stays UNCHANGED: the checks per source (switch, credentials, gate) run
        // further BEFORE the send and in chain order, so that the log shows the same order and
        // the same justifications; collecting happens per source, and the selection of the version
        // (below) reads the chain order, not the response time.

        foreach (var quelle in quellenReihenfolge)
        {
            // F-M799: EVERY line of this pass names the name that goes to THIS source — with the
            // language code that THIS source uses (tvst: cz/gr/cn/jp, mst: br/ua, SubDL: CS/EL/ZH/JA).
            string quellName = SourceFileName(
                quelle, isSeries, imdbId ?? string.Empty, season, episode, lang, contentHashEarly, hearingImpaired,
                releaseName, serienBasis);

            // The toggle of the source, via the same checkpoint as gate and collection stage. Off means
            // SKIP, not abort: the other source can still take the subtitle.
            // F-M508: the film address is off by default — THAT it therefore does not send stands
            // as a line in the run, instead of being silently missing („Bevor wir falsche Sprachen hochladen, laden wir
            // nix hoch.").
            if (!SourceAllowed(quelle))
            {
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[Sub Scribe] {Name} [{Lang}] — source {Source} skipped: that source is switched off, nothing sent",
                    quellName, lang, Api.Endpoints.Provenance.Name(quelle));
                continue;
            }

            // F-M497 (operator order 15.11.2026): „If subdl is not configured -> skip subdl
            // upload". The second question beside the switch: HAS this source what its upload needs?
            // If it is missing, that is no error and no blocker any more (MissingCredentials knows only
            // the TMDb key) — the source falls out of the chain, the other continues, and the
            // reason stands once in the log. In the dry run the question does NOT apply: it makes no call
            // and therefore needs no credentials (F-M496) — it shows what a real run would do.
            if (!_config.DryRun && !CapsOf(quelle).ReadyForUpload)
            {
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[Sub Scribe] {Name} [{Lang}] — source {Source} skipped — not configured (required for SubDL only)",
                    quellName, lang, Api.Endpoints.Provenance.Name(quelle));
                continue;
            }

            // F-M489/F-M495: the two gates apply PER SOURCE — „this source already has it" (F-M488)
            // and the provenance (F-M487, tightened 15.11.2026: known = NOWHERE, unknown =
            // everywhere). A forbidden target is skipped and named in the log; the chain continues,
            // so the gate is not abolished but asked per source.
            if (!Api.Endpoints.UploadGate.May(gate, quelle))
            {
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[Sub Scribe] {Name} [{Lang}] — source {Source} skipped: {Reason}",
                    quellName, lang, Api.Endpoints.Provenance.Name(quelle),
                    Api.Endpoints.Provenance.MayUpload(herkunft)
                        ? "already-uploaded:" + Api.Endpoints.Provenance.Name(quelle)
                        : Api.Endpoints.Provenance.OriginBlockedReason(herkunft)
                            ?? "no-upload-source");
                continue;
            }

            // F-M587: what passed all checks is only NOTED now — started is
            // collected behind the loop, so that the sources run simultaneously.
            // F-M605 (operator question 18.11.2026: „Can't we first ask whether the id is usable, before the upload
            // works?"): the source has already given a content-level no for EXACTLY this content —
            // then it is not asked again as long as the text is the same. A temporary no
            // (rate limit, timeout, abort) does not stand here, that is asked anew every time.
            if (Jellyfin.Plugin.SubScribe.Registry.SourceRefusalStore.StillRefused(
                    mediaHash ?? string.Empty, subPos, SeasonPack.LangTag(lang, hearingImpaired), quelle.ToString(),
                    contentHashEarly, out string gemerktesNein))
            {
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[Sub Scribe] {Name} [{Lang}] — source {Source} skipped: remembered refusal ({Reason}) (F-M605)",
                    quellName, lang, Api.Endpoints.Provenance.Name(quelle), gemerktesNein);
                ergebnisse[quelle] = UploadResult.Skipped(gemerktesNein);
                continue;
            }

            zustaendig.Add(quelle);
        }

        // F-M587: offset between the sources — 0-5 % of the transfer cadence, at least 1 ms.
        int versatzMs = Math.Max(1, (int)(_limiter.TransferPauseMs() * 0.05));

        async Task<UploadResult> Versand(Configuration.SubtitleProvider quelle, int index)
        {
            // F-M799: here too the name of THIS source — the local function stands outside the
            // loop and therefore has to build the code itself.
            string quellName = SourceFileName(
                quelle, isSeries, imdbId ?? string.Empty, season, episode, lang, contentHashEarly, hearingImpaired,
                releaseName, serienBasis);

            // F-M587: a small offset instead of a simultaneous start — the first source goes out immediately, every
            // further one after 0-5 % of the cadence. With a single source nothing happens here.
            if (index > 0)
            {
                try
                {
                    await Task.Delay(Random.Shared.Next(1, versatzMs + 1), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return UploadResult.NoVerdict("run cancelled before the send");
                }
            }

            try
            {
                // One branch PER SOURCE — but no longer „SubDL or everything else": every source has its
                // own send method, and which one that is the provider says itself. A fourth
                // provider thus needs a method and an entry in the store, no new
                // case distinction here.
                var versand = await SendToSourceAsync(
                        quelle, srtContent, quellName, lang, releaseName, quality, imdbId, tmdbId,
                        isSeries, season, episode, hearingImpaired, mediaHash, mediaPath, framerate,
                        contentHashEarly, ct)
                    .ConfigureAwait(false);

                // F-M590: note immediately what THIS source has accepted — before the other source
                // has answered at all. An abort afterwards no longer takes the mark with it.
                if (versand.Ok)
                {
                    MarkSourceUploadNow(quelle, versand.SourceId, mediaHash, subPos, lang,
                        hearingImpaired, forced, loosePath, contentHashEarly);
                }

                return versand;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // F-M590: the HttpClient reports its timeout as TaskCanceledException — that is, as
                // OperationCanceledException. That is NO abort of the run: this one source has
                // failed, the other continues. Before, such a timeout tore down the whole run
                // (measured 17.11.2026: moviesubtitles did not answer for 90 s, the run ended with
                // „cancelled — 0 uploaded", although SubDL had already accepted the subtitle).
                // F-M715 (operator announcement 22.11.2026: „When one source fails the others
                // continue" — and the failed one is not asked again for 90 s per track): a
                // source that runs into the timeout is out for the REST of the run. The same
                // rule as F-M592 in the download; the next run asks it again.
                _logger.LogWarning(
                    "[Sub Scribe] source {Source} did not answer for {Name} [{Lang}] (client timeout) — the other source keeps going.",
                    Api.Endpoints.Provenance.Name(quelle), quellName, lang);
                if (_quellenAus.Add(Api.Endpoints.Provenance.Name(quelle)))
                {
                    _logger.LogWarning(
                        "[Sub Scribe] {Source} stays out for the rest of this run — a source that stops answering is not "
                        + "asked again for every track (F-M715).",
                        Api.Endpoints.Provenance.Name(quelle));
                }

                return UploadResult.NoVerdict("timeout");
            }
            catch (OperationCanceledException)
            {
                // A real abort (user stop, watchdog, restart) — that applies to the whole run.
                throw;
            }
            catch (Exception ex)
            {
                // F-M495: an error at THIS source must not prevent the attempt at the OTHER
                // one. The source's result is its own failure — and because the
                // sources run simultaneously since F-M587, the failure is returned instead of
                // thrown: otherwise Task.WhenAll would tear it into the send of the other source.
                _logger.LogWarning(
                    "[Sub Scribe] upload to {Source} failed for {Name} [{Lang}]: {Msg} — the other source is still tried.",
                    Api.Endpoints.Provenance.Name(quelle), quellName, lang, ex.Message);
                // F-M609: an exception is NO answer — no verdict, the pair stays open.
                return UploadResult.NoVerdict(ex.Message);
            }
        }

        quellenMs = takt.ElapsedMilliseconds; // F-M597
        allocQuellen = GC.GetTotalAllocatedBytes(false); // F-M1080

        if (zustaendig.Count > 0)
        {
            // F-M594: the slot is awaited BEFORE the send of this track — measured from the end
            // of the last real transfer, not blindly after the previous one. Extraction and
            // gate checks of the track are thus part of the pause instead of a surcharge on it.
            // A track gets ONE slot, even when two sources are served (F-M587): the
            // rate counts tracks, otherwise it would halve with every second source.
            await _limiter.WaitForTransferSlotAsync(ct).ConfigureAwait(false);
            slotMs = takt.ElapsedMilliseconds; // F-M597
            allocSlot = GC.GetTotalAllocatedBytes(false); // F-M1080

            // F-M1078: the send is the item that leaves ~43 MB per item behind — here
            // it gets its own number before and after the source calls.
            long heapVorVersand = GC.GetTotalMemory(false);
            var laeufe = new Task<UploadResult>[zustaendig.Count];
            for (int i = 0; i < zustaendig.Count; i++)
            {
                laeufe[i] = Versand(zustaendig[i], i);
            }

            var jeQuelle = await Task.WhenAll(laeufe).ConfigureAwait(false);
            versandMs = takt.ElapsedMilliseconds; // F-M597
            allocVersand = GC.GetTotalAllocatedBytes(false); // F-M1080
            long heapNachVersand = GC.GetTotalMemory(false);

            // F-M597: one line per track that shows the time instead of guessing it.
            LogUtil.Detail(
                _logger,
                "[Sub Scribe] TAKT {Name} [{Lang}] — qa {Qa} ms, sources {Quellen} ms, slot wait {Slot} ms, send {Versand} ms, total {Gesamt} ms, heap {H1}->{H2} MB, alloc MB qa {Aq:0.0} / sources {Aq2:0.0} / slot {As:0.0} / send {Av:0.0} (F-M597, F-M1078, F-M1079, F-M1080)",
                neutralName, lang,
                qaMs, quellenMs - qaMs, slotMs - quellenMs, versandMs - slotMs, takt.ElapsedMilliseconds,
                heapVorVersand / (1024 * 1024), heapNachVersand / (1024 * 1024),
                (allocQa - allocTakt) / 1048576.0,
                (allocQuellen - allocQa) / 1048576.0,
                (allocSlot - allocQuellen) / 1048576.0,
                (allocVersand - allocSlot) / 1048576.0);

            // F-M594: the anchor for the next slot. Set only when at least one source
            // has accepted the track — a failure without transmission must not cost the cadence
            // (F-M547/F-M589).
            if (jeQuelle.Any(r => r.Ok))
            {
                _limiter.MarkTransferDone();
            }

            // F-M1200: an all-timeout track is no verdict, but it is also no reason to stop
            // early any more. The run ends only when every active source is out.

            for (int i = 0; i < zustaendig.Count; i++)
            {
                // F-M550: the answering source travels along in the result — otherwise the caller does not know
                // who took it, and formerly only wrote the old prefix „[SubDL]" in front of it.
                jeQuelle[i].Source = zustaendig[i];
                ergebnisse[zustaendig[i]] = jeQuelle[i];
            }
        }

        UploadResult? Ergebnis(Configuration.SubtitleProvider provider) =>
            ergebnisse.TryGetValue(provider, out var e) ? e : null;

        // F-M605 (operator question 18.11.2026: „Can't we first ask whether the id is usable, before the upload goes
        // wrong?"): a source's no is remembered with the content hash — but only a content-level
        // one („the source does not know the film", „the site rejected the series"). A temporary
        // no (rate limit, timeout, abort) is NOT remembered: the next run must be allowed to ask anew
        // it. If a source has taken the content, an old no is forgotten.
        foreach (var (gemerkteQuelle, gemerkt) in ergebnisse)
        {
            if (gemerkt.Ok || gemerkt.SourceAccepted)
            {
                Jellyfin.Plugin.SubScribe.Registry.SourceRefusalStore.Forget(
                    mediaHash ?? string.Empty, subPos, SeasonPack.LangTag(lang, hearingImpaired),
                    gemerkteQuelle.ToString());
            }
            else if (Jellyfin.Plugin.SubScribe.Registry.SourceRefusalStore.ShouldRemember(gemerkt.Reason, gemerkt.Verdict))
            {
                // F-M609: every NO is remembered — no longer only a hand-maintained list of
                // word beginnings. A disturbance (NoVerdict) falls out here and may be asked anew on the next
                // run.
                Jellyfin.Plugin.SubScribe.Registry.SourceRefusalStore.Put(
                    mediaHash ?? string.Empty, subPos, SeasonPack.LangTag(lang, hearingImpaired),
                    gemerkteQuelle.ToString(), contentHashEarly, gemerkt.Reason ?? string.Empty,
                    gemerkt.Verdict);
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[Sub Scribe] {Name} [{Lang}] — source {Source} said no ({Reason}), remembered for this content (F-M605/F-M609)",
                    SourceFileName(gemerkteQuelle, isSeries, imdbId ?? string.Empty, season, episode, lang, contentHashEarly, hearingImpaired, releaseName, serienBasis), lang, Api.Endpoints.Provenance.Name(gemerkteQuelle), gemerkt.Reason);
            }
            else if (gemerkt.Verdict == Api.UploadVerdict.NoVerdict)
            {
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[Sub Scribe] {Name} [{Lang}] — source {Source} gave no verdict ({Reason}); the pair stays open, the next run asks again (F-M609)",
                    SourceFileName(gemerkteQuelle, isSeries, imdbId ?? string.Empty, season, episode, lang, contentHashEarly, hearingImpaired, releaseName, serienBasis), lang, Api.Endpoints.Provenance.Name(gemerkteQuelle), gemerkt.Reason);
            }
        }

        bool Genommen(Configuration.SubtitleProvider provider) => Ergebnis(provider) is { Ok: true };

        // F-M769: „did the main search take it" — the source is chosen by its capability, not
        // by its name. Its answer carries the entry id (F-M588).
        bool subdlGenommen = Api.Endpoints.Provenance.Provider(MainSearchKey) is { } haupt
            && Genommen(haupt);

        // F-M508: the film address keeps its own „taken" — it is NOT mixed with another
        // address, otherwise its mark would carry the timestamp of a foreign one. And because the site
        // names no id, what applies stands here: accepted, id unknown.
        // F-M769: the capability (NeedsFilmRecord) is asked, not the name of the film address.
        foreach (var filmEngine in _sources.Engines.Where(e => e.Capabilities.NeedsFilmRecord))
        {
            if (Api.Endpoints.Provenance.Provider(filmEngine.Capabilities.Key) is not { } filmQuelle
                || !Genommen(filmQuelle))
            {
                continue;
            }

            LogUtil.PerItem(_config.LogMode, _logger,
                "[{Source}] {Name} [{Lang}] — accepted, id unknown: the site names none (own mark minted)",
                filmEngine.Capabilities.Short,
                SourceFileName(filmQuelle, isSeries, imdbId ?? string.Empty, season, episode, lang, contentHashEarly, hearingImpaired, releaseName, serienBasis), lang);
        }

        // What the rest of the method reads: the version that took it — in chain order, because there
        // stands who was asked first. If none took it, the most meaningful failure (a
        // „not responsible" report from one source explains nothing when another tries it and does not
        // take it).
        UploadResult result = quellenReihenfolge.Select(Ergebnis).FirstOrDefault(e => e is { Ok: true })
            ?? quellenReihenfolge.Select(Ergebnis).FirstOrDefault(e => e is { SkippedItem: false })
            ?? quellenReihenfolge.Select(Ergebnis).FirstOrDefault(e => e is not null)
            ?? UploadResult.Skipped("no-upload-source");

        // F-M763: the statistics count PER SOURCE. The chain asks all responsible sources; how many
        // accepted stands here — a pass with two sources is two deliveries.
        if (result is { Ok: true })
        {
            result.AcceptedSources = System.Math.Max(1, ergebnisse.Values.Count(e => e is { Ok: true }));
        }

        if (result.Ok)
        {
            // F-M17y/F-M184: SubDL returns "sent for review" for every upload. The final
            // verdict (approved / rejected / duplicate-remote) is resolved by SubDL at a
            // time we neither control nor know — review latency varies (seconds to hours,
            // depending on backlog and content). There is therefore NO fixed wait here and
            // none anywhere else: the upload is considered live immediately, and the
            // postprocessing job picks the entry up on its own schedule, whenever it runs
            // and whatever the verdict says by then. A verdict that has not arrived yet is
            // simply resolved on a later run — nothing is polled and nothing times out.
            string? sdId = null;
            int? uploadId = null;
            // F-M495: the answer with `sd_id`/`subtitle_id` and the id follow-up at mySubtitles belong
            // to SubDL — if tvsubtitles took it alone, there is nothing to read here. The marks
            // of both sources stand further down and hang on `subdlGenommen`/`zweiteGenommen`.
            if (subdlGenommen && result.Response != null)
            {
                var root = result.Response.RootElement;

                // F-M532: the upload answer is checked the same way. If the shape is wrong, it is
                // reported and the id is NOT read — the entry stays without an id instead of with a guessed one.
                bool antwortInOrdnung = !Jellyfin.Plugin.SubScribe.Api.ScribeFieldSchema.Emit(
                    Jellyfin.Plugin.SubScribe.Api.ScribeFieldSchema.CheckUploadAnswer(root), "upload answer");
                if (antwortInOrdnung
                    && root.TryGetProperty("subtitle", out var subEl)
                    && subEl.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    if (subEl.TryGetProperty("sd_id", out var sdEl) && sdEl.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        sdId = sdEl.GetString();
                    }
                    if (subEl.TryGetProperty("subtitle_id", out var sidEl) && sidEl.ValueKind == System.Text.Json.JsonValueKind.Number)
                    {
                        if (sidEl.TryGetInt32(out var sid))
                        {
                            uploadId = sid;
                        }
                    }
                }
            }
            // F-M413 (operator order 02.11.2026): "we need the id for the upload". The upload answer
            // of a single subtitle carries no id — it says "subtitle sent for review" — so the row
            // kept NULL and the pack could never delete the single it absorbed. The id does exist:
            // /user/mySubtitles lists every own upload with its UploadId. It is fetched right here,
            // per upload, and written into the same row.
            if (subdlGenommen && uploadId != null)
            {
                // F-M421 (operator question 02.11.2026: "is the upload id listed in the log?"): yes,
                // in every case. The id is the only handle that can delete this single when a pack
                // replaces it, so it is named on the upload — not only when it had to be fetched.
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] upload id {Id} from the upload answer for {File} [{Lang}].",
                    uploadId, Path.GetFileName(loosePath ?? mediaPath ?? "?"), lang);
            }
            else if (subdlGenommen)
            {
                // F-M588 (operator order 17.11.2026: „Ok for mysubtitels"): the id is NO longer
                // fetched per upload. Measured on 17.11.2026: the answer never names it (0 of 2,790),
                // and the own list costs 340 kB / 798 entries per fetch — with ~2,790 uploads a
                // day that is about 950 MB and almost an hour of waiting time. Now the entry is only
                // NOTED here; at run end ONE fetch gets the ids for all open uploads
                // (ResolveDeferredUploadIdsAsync) and enters them into the rows.
                _offeneSubdlIds.Add(new PendingSubdlId(
                    imdbId, season, episode, lang, hearingImpaired,
                    mediaHash, subPos, loosePath != null, Path.GetFileName(loosePath), releaseName, DateTime.UtcNow));
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[Sub Scribe] upload saved for {File} [{Lang}] — the SubDL id is read back once at the end of the run (F-M588).",
                    Path.GetFileName(loosePath ?? mediaPath ?? "?"), lang);
            }

            // Metadata describing the file, and the verdict describing this subtitle, are two
            // different facts and get two rows in two areas.
            Registry.MarkAndFlush(() => Registry.PatchMediaMetadata(mediaHash, imdbId, season, episode, sdId, tmdbId));
            // F-M488/F-M490/F-M509: ONE mark PER SOURCE, from the same store in which the chain has
            // collected its results. The timestamp is taken ONCE, so that id and stamp
            // carry the same second; every source gets its own row, none inherits that of another
            // one.
            var jetzt = DateTime.UtcNow;
            var subdlMarke = MarkOf(ergebnisse, Configuration.SubtitleProvider.Subdl,
                uploadId?.ToString(System.Globalization.CultureInfo.InvariantCulture), contentHashEarly, releaseName, jetzt);
            var tvstMarke = MarkOf(ergebnisse, Configuration.SubtitleProvider.TvSubtitles,
                null, contentHashEarly, releaseName, jetzt);
            var msubMarke = MarkOf(ergebnisse, Configuration.SubtitleProvider.MovieSubtitles,
                null, contentHashEarly, releaseName, jetzt);

            Registry.MarkAndFlush(() =>
            {
                if (loosePath != null)
                {
                    Registry.MarkSidecar(contentHashEarly, mediaHash ?? contentHashEarly, lang, hearingImpaired, forced,
                        SubtitleStatus.Uploaded,
                        fileName: Path.GetFileName(loosePath), path: loosePath,
                        // F-M488: own field per source and direction. If the source delivers no id,
                        // we assign our own (prefix own:) — an upload without an identifier would not be distinguishable
                        // from one that never happened.
                        // F-M495: EVERY source gets its mark, as far as it took it — after the
                        // chain several fields can be set, before it was exactly one.
                        subdlUploadId: subdlMarke.Id,
                        tvSubtitlesUploadId: tvstMarke.Id,
                        moviesubtitlesUploadId: msubMarke.Id,
                        // F-M490: "uploaded" per source, with timestamp — only for the source that
                        // really took the upload.
                        subdlUploadedAt: subdlMarke.At,
                        tvSubtitlesUploadedAt: tvstMarke.At,
                        moviesubtitlesUploadedAt: msubMarke.At);
                }
                else
                {
                    // F-M670: the identifier of the upload stands at the mark as `subdlUploadId` (matrix
                    // `UploadId`) — there is no second write path into a column any more.
                    Registry.MarkEmbed(mediaHash, subPos, lang, hearingImpaired,
                        SubtitleStatus.Uploaded, contentHash: contentHashEarly,
                        // F-M495/F-M508: per source its own mark — several fields can be set.
                        subdlUploadId: subdlMarke.Id,
                        tvSubtitlesUploadId: tvstMarke.Id,
                        moviesubtitlesUploadId: msubMarke.Id,
                        // F-M490: "uploaded" per source, with timestamp — only for the source that
                        // really took the upload.
                        subdlUploadedAt: subdlMarke.At,
                        tvSubtitlesUploadedAt: tvstMarke.At,
                        moviesubtitlesUploadedAt: msubMarke.At);
                }
            });

        }
        else if (result.Reason == "duplicate-content")
        {
            // Legacy path: if the API ever answers an immediate duplicate verdict, handle
            // it right away. The delayed cleanup job also covers this case via mySubtitles.
            Registry.MarkAndFlush(() => Registry.PatchMediaMetadata(mediaHash, imdbId, season, episode, null, tmdbId));
            Registry.MarkAndFlush(() => Registry.MarkEmbed(
                mediaHash, subPos, lang, hearingImpaired,
                SubtitleStatus.Rejected, contentHash: contentHashEarly, reason: RejectReason.DuplicateRemote));
        }
        else if (_api.ServerRateLimited)
        {
            _logger.LogWarning("[Sub Scribe] SubDL account daily limit (HTTP 429) — upload run should stop early.");
        }

        return result;
    }

    /// <summary>
    /// F-M49 (split 08.09.2026 evening, user decision): wait out the account-wide
    /// SubDL daily API request quota once per run and continue after the
    /// server-reported reset. Uploads draw only from the API quota —
    /// UploadContinueAfterLimit governs this direction.
    /// </summary>
    /// <param name="watchdog">In-run watchdog (heartbeats keep it quiet during the wait).</param>
    /// <param name="ct">Cancellation token (user cancel + watchdog).</param>
    /// <returns>True when the wait completed and the upload can be retried.</returns>
    /// <summary>
    /// F-M24a (user decision 09.09.2026): the TMDb call trace goes through ONE gate,
    /// Verbose. F-M245 (28.09.2026): it also went through Detail, so at Debug mode every
    /// TMDb line appeared twice — Verbose is a SUBSET of Debug, not a separate tier, and
    /// "additionally at Debug" was the misconception behind the second call. Measured on
    /// the 28.09. upload run: 167 duplicated messages, all TMDb.
    /// </summary>
    private void OnTmdbTrace(string msg)
    {
        LogUtil.Trace(_config.LogMode, _logger, "{Tag} {Msg}", "[Sub Scribe]", msg);
    }

    /// <summary>
    /// F-M24a: per-API-call trace → LogLevel.Debug (never Normal/Verbose).
    /// <para>F-M684: bulk line at real Debug level; at the same time the counting source of the network work.</para>
    /// </summary>
    /// <param name="msg">The line of the channel.</param>
    private void OnApiTrace(string msg)
    {
        Sources.SourceTraffic.NoteTrace(msg);
        LogUtil.Debug(_config.LogMode, _logger, "[Sub Scribe] {Msg}", msg);
    }

    /// <summary>
    /// F-M232: routes the API client's LogInfo channel into the run log. Login retries,
    /// raw 429 bodies and rate headers arrive here; Detail keeps them at the plugin's
    /// own Debug mode so Normal stays a lifecycle-only log.
    /// </summary>
    /// <param name="msg">Message from the API client.</param>
    private void OnApiLog(string msg) => LogUtil.Detail(_config.LogMode, _logger, "[Sub Scribe] {Msg}", msg);

    /// <summary>
    /// F-M813: as in the download — the quota applies per source for all endpoints, so the
    /// source that sent the 429 is asked, not the registry's default.
    /// </summary>
    /// <param name="quelle">The key of the source that sent the 429.</param>
    /// <param name="watchdog">The watchdog of the run.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when work should continue after the wait.</returns>
    private async Task<bool> WaitOutDailyLimitAsync(string? quelle, RunWatchdog watchdog, CancellationToken ct)
    {
        if (!_config.UploadContinueAfterLimit)
        {
            // F-M152 (rev.10, user decision 17.09.2026): tick OFF = clean stop,
            // NO recovery fire. Items stay due; the next trigger is an arrival
            // event or the weekly anchor. (Old F-M65 fire-on-tick-off removed.)
            LogUtil.Normal(_logger, "[Sub Scribe] Daily limit reached — continue-after-limit is OFF: clean stop, no recovery fire (F-M152).");
            return false;
        }

        // F-M238 (user decision 28.09.2026): ask the counters before treating a 429 as
        // the spent allowance. Uploads draw on the same search allowance, so a trip that
        // left requests free is a rate-limit respacing (one fire after JobSpacingMinutes),
        // not a day-long stop. A spent OR unreadable allowance keeps the day-long path.
        // F-M733: the quota comes from the status contract — the pipeline asks no source directly.
        var kontingent = await _sources.QuotaAsync(quelle, forDownload: false, ct).ConfigureAwait(false);
        var read = kontingent.State switch
        {
            Sources.SourceQuotaState.Available => QuotaRead.Available,
            Sources.SourceQuotaState.Spent => QuotaRead.Spent,
            // F-M835: hour used up — the source pauses, no fire is scheduled.
            Sources.SourceQuotaState.Paused => QuotaRead.Paused,
            _ => QuotaRead.Unreadable,
        };
        if (read == QuotaRead.Available)
        {
            _api.ResetRateLimitFlag();
            ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleOverloadFire(upload: true, DateTime.UtcNow);
            _logger.LogWarning(
                "[Sub Scribe] 429 is a short-term rate limit — search allowance still has {Remaining}/{Limit} left; "
                + "run respaced by JobSpacingMinutes, items stay due (F-M238).",
                kontingent.Remaining, kontingent.Limit);
            return false;
        }

        if (read == QuotaRead.Spent
            && string.Equals(kontingent.Window, "hour", StringComparison.Ordinal)
            && kontingent.ResetAtUtc is { } stundenFrist)
        {
            // F-M898 (operator instruction 04.12.2026: „And pause is wrong. I want a recovery fire,
            // as for the daily limit too"): the empty HOUR runs like the daily limit — a fire on
            // the deadline of the report (next full hour) with the addition of the window (5..15 min).
            // F-M902: the hourly window goes into its OWN hourly fire — anchor at the next-but-one full
            // hour plus 5..35 minutes, independent of the direction's daily fire.
            ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleQuotaRecoveryFire(
                upload: true,
                stundenFrist.UtcDateTime,
                kontingent.Window,
                quelle);
            var stundenFeuer = ScheduledTasks.ScribeSchedulerCoordinator.Instance?.GetPendingFireUtc(upload: true);
            _logger.LogWarning(
                "[Sub Scribe] Hour allowance spent — run stopped; recovery fire ~{Next} local (F-M898).",
                stundenFeuer.HasValue
                    ? TimeZoneInfo.ConvertTimeFromUtc(stundenFeuer.Value, TimeZoneInfo.Local).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                    : "next scheduled run");
            return false;
        }

        var reset = _api.RateLimitResetUtc;

        // F-M49/F-M54 (user decision 08.09.2026 evening): the daily-limit 429 carries
        // NO reset header in practice (verified live) — fall back to the next
        // UTC midnight (the quota resets per UTC day, panel-verified 09.09.2026).
        if (!reset.HasValue)
        {
            var nowUtc = DateTime.UtcNow;
            reset = nowUtc.Date.AddDays(1); // next 00:00 UTC
            LogUtil.Normal(_logger, 
                "[Sub Scribe] Daily limit reached without a server-reported reset time — waiting until {ResetUtc} UTC (next UTC midnight) instead.",
                reset.Value.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));
        }

        if (_dailyLimitWaits >= 1)
        {
            _logger.LogWarning("[Sub Scribe] Daily limit again — run stopped, next scheduled run.");
            return false;
        }

        _dailyLimitWaits++;

        // (user decision 09.09.2026 "restart after daily limit, random 2..4h after
        // the official reset"): do NOT resume exactly at the official reset time — every
        // API consumer hammers SubDL at 00:00 UTC (verified: the 02:05 post-reset run
        // died on a service_busy 429 five minutes after reset, panel showed 24/2000).
        // Dice a random 5-30 min offset AFTER the reset time (, 11.09.2026:
        // F-M152 (rev.10): anchor = server reset (exact, from v2 headers) or
        // fail-safe next 00:00 UTC. No local dicing - the coordinator adds the
        // 30..300 min jitter per fire (direction-independent; the coordinator's dice,
        // ScribeSchedulerCoordinator. F-M152). Not to be confused with the plain deferral
        // (F-M26b), which offsets by JobSpacingMinutes.
        var effectiveReset = _api.Edge429NoHeaders || !_api.RateLimitResetUtc.HasValue
            ? NextMidnightUtc()
            : _api.RateLimitResetUtc.Value;

        // F-M182 (user report 23.09.2026): this used ScheduleRecoveryFireAt, whose
        // alreadyJittered:true disabled the coordinator's dice — the fire landed exactly
        // on the reset while the log claimed +30..300 min jitter (verified live on the
        // download twin: 21.09. reset 02:00 local → fire 02:00 local, +0 min).
        // ScheduleRecoveryFire lets the coordinator dice 30..300 min per fire (crypto
        // RNG, direction-independent), keeping this installation off the 00:00 UTC herd.
        // F-M897: pass along the source that reported the quota (for the status line; the submission
        // chooses its source per subtitle, no engine list is cut here).
        ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleRecoveryFire(
            upload: true, effectiveReset.ToUniversalTime(), quelle);

        string resetLocal = TimeZoneInfo.ConvertTimeFromUtc(effectiveReset, TimeZoneInfo.Local).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var fireInfo = ScheduledTasks.ScribeSchedulerCoordinator.Instance?.GetPendingFireUtc(upload: true);
        _logger.LogWarning(
            "[Sub Scribe] Account daily limit reached - run stopped; reset ~{ResetLocal} local, recovery fire ~{Next} local (F-M152, F-M182).",
            resetLocal,
            fireInfo.HasValue
                ? TimeZoneInfo.ConvertTimeFromUtc(fireInfo.Value, TimeZoneInfo.Local).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                : "next scheduled run");
        return false;
    }

    /// <summary>
    /// Resolve the ffmpeg executable path used to extract embedded text subtitles.
    /// Order of preference: explicit config override, Jellyfin's configured encoder path,
    /// "ffmpeg" in PATH, then common system locations. Logs the chosen path once at Info.
    /// </summary>
    /// <summary>
    /// Resolve ffmpeg once per process and reuse it. Re-resolves only when the
    /// explicit FfmpegPath override changes.
    /// </summary>
    private static string GetResolvedFfmpegPath(PluginConfiguration config, ILogger<UploadPipeline> logger)
    {
        string configKey = config.FfmpegPath ?? string.Empty;
        if (_cachedFfmpegPath != null && _cachedFfmpegConfig == configKey)
        {
            LogUtil.Detail(logger, "[Sub Scribe] ffmpeg path from cache: {Path}", _cachedFfmpegPath);
            return _cachedFfmpegPath;
        }

        string resolved = ResolveFfmpegPath(config, logger);
        _cachedFfmpegPath = resolved;
        _cachedFfmpegConfig = configKey;
        return resolved;
    }

    private static string ResolveFfmpegPath(
        PluginConfiguration config,
        ILogger<UploadPipeline> logger)
    {
        // 1) explicit user override
        if (!string.IsNullOrWhiteSpace(config.FfmpegPath))
        {
            var configured = config.FfmpegPath.Trim();
            if (File.Exists(configured))
            {
                LogUtil.Detail(config.LogMode, logger, "[Sub Scribe] ffmpeg path from config override: {Path}", configured);
                return configured;
            }

            logger.LogWarning("[Sub Scribe] configured ffmpeg override not found: {Path}, falling back to auto-detection", configured);
        }

        // 2) PATH lookup via "which ffmpeg" / "where ffmpeg"
        var candidates = new[] { "ffmpeg" };
        foreach (var candidate in candidates)
        {
            var path = FindInPath(candidate);
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                LogUtil.Detail(config.LogMode, logger, "[Sub Scribe] ffmpeg path from PATH: {Path}", path);
                return path;
            }
        }

        // 4) common static locations (Linux/Docker first, then macOS, then Windows)
        var staticCandidates = new[]
        {
            "/usr/lib/jellyfin-ffmpeg/ffmpeg",
            "/usr/share/jellyfin/ffmpeg/ffmpeg",
            "/usr/local/bin/ffmpeg",
            "/usr/bin/ffmpeg",
            "/opt/ffmpeg/ffmpeg",
            "/opt/jellyfin-ffmpeg/ffmpeg",
            "/config/ffmpeg",
            "/Applications/Jellyfin.app/Contents/MacOS/ffmpeg",
            "C:\\ProgramData\\Jellyfin\\Server\\ffmpeg.exe",
            "C:\\Program Files\\Jellyfin\\Server\\ffmpeg.exe"
        };

        foreach (var candidate in staticCandidates)
        {
            if (File.Exists(candidate))
            {
                LogUtil.Detail(logger, "[Sub Scribe] ffmpeg path from static fallback: {Path}", candidate);
                return candidate;
            }
        }

        // 5) last resort: keep "ffmpeg" and let the OS report the failure in the extraction log
        logger.LogWarning("[Sub Scribe] ffmpeg not found anywhere; extraction will fail until ffmpeg is installed or FfmpegPath is configured");
        return "ffmpeg";
    }

    /// <summary>Locate an executable in PATH. Uses "where" on Windows, "which" elsewhere.</summary>
    private static string? FindInPath(string name)
    {
        try
        {
            var isWindows = OperatingSystem.IsWindows();
            var psi = new ProcessStartInfo
            {
                FileName = isWindows ? "where" : "which",
                Arguments = isWindows ? $"\"{name}\"" : name,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return null;
            }

            string stdout = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit();
            if (proc.ExitCode != 0)
            {
                return null;
            }

            // where/which may return multiple lines; take the first non-empty one
            foreach (var line in stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = line.Trim();
                if (!string.IsNullOrEmpty(trimmed) && File.Exists(trimmed))
                {
                    return trimmed;
                }
            }
        }
        catch
        {
            // ignore
        }

        return null;
    }

        // F-M659: removed. This method took the external sidecar files into the track list and
        // filtered only by text — exactly the counting that F-M658 fixed. Without a caller it was
        // only a trap for the next change.

    private async Task<string?> ExtractSingleStreamAsync(string mediaPath, int subIndex, CancellationToken ct)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "subdl-scribe", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string tempSrt = Path.Combine(tempDir, $"stream{subIndex}.srt");
        try
        {
            var psi = new ProcessStartInfo
            {
                // ffmpeg 7.x: subtitle extraction needs an explicit codec (-c:s srt);
                // -map 0:s:{subIndex} selects the Nth SUBTITLE stream (JF's per-type
                // subtitle index matches ffmpeg's s:N numbering), NOT the container
                // index — mixing them maps onto video/audio (exit 8 / no-stream errors).
                FileName = _ffmpegPath,
                Arguments = $"-y -loglevel error -i \"{mediaPath}\" -map 0:s:{subIndex} -c:s srt \"{tempSrt}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            using var proc = Process.Start(psi);
            if (proc == null)
            {
                _logger.LogError("[Sub Scribe] ffmpeg failed to start for {File}", Path.GetFileName(mediaPath));
                return null;
            }

            string stderr = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            if (proc.ExitCode != 0 || !File.Exists(tempSrt))
            {
                _logger.LogError("[Sub Scribe] ffmpeg extraction failed for {File} stream {Idx}: exit={Exit}, stderr: {Err}",
                    Path.GetFileName(mediaPath), subIndex, proc.ExitCode, stderr.Length <= 300 ? stderr : stderr[..300]);
                return null;
            }

            return await File.ReadAllTextAsync(tempSrt, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError("[Sub Scribe] ffmpeg extraction error for {File}: {Msg}", Path.GetFileName(mediaPath), ex.Message);
            return null;
        }
        finally
        {
            // F-M7: always clean temp files (success AND failure)
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch (Exception)
            {
                // cleanup best effort
            }
        }
    }

    // F-M659: here stood a dead method that took the track list WITH the external
    // sidecar files and filtered only by text. Without a caller it was a trap for the next change.

    /// <summary>
    /// F-M9/F-M28 raw ID resolution from JF metadata ONLY (no TMDB calls — the key
    /// is spent only after the metadata wait, user decision 08.09.2026).
    /// </summary>
    /// <summary>
    /// F-M372: the seasons whose episodes on disk are exactly the episodes that aired, with the
    /// aired episode set. Only these are worth buffering into a pack.
    /// <para>
    /// Two questions, two sources: what we hold comes from the library (every Episode item of the
    /// season, deduplicated by episode number — a two-part file carries one number), what aired
    /// comes from <see cref="SeasonEpisodeIndex"/>. A season nobody can answer for is not packed.
    /// </para>
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Complete seasons keyed by (imdb id, season).</returns>
    /// <summary>F-M571: the packed pairs of a season, once per run from the store.</summary>
    /// <summary>
    /// F-M575: the packed pairs of a season — from the collected map that is filled once per run.
    /// </summary>
    /// <param name="imdbId">Series.</param>
    /// <param name="season">Season.</param>
    /// <returns>The pairs, empty when nothing is packed.</returns>
    /// <summary>
    /// F-M654 (operator order 20.11.2026: „Uploads bei subdl gelten bei subdl erledigt, updates bei
    /// tvst gelten bei tvst erledigt"): the sources of the pack slot. F-M680: for ALL runs the same
    /// answer; the earlier addition „only in the full run" has fallen.
    /// <para>
    /// F-M682: the answer comes from the registry and its capabilities — the flow names no
    /// source name any more and compares none. SubDL always stands in the slot (its switch decides
    /// one floor higher whether packing happens at all), the second source only with its upload switch
    /// switched on (F-M495); both stand in the registration, not here.
    /// </para>
    /// </summary>
    /// <returns>The sources for which a pack can arise in this run.</returns>
    private List<string> PackSlotSources() => _sources.PackSlot().ToList();

    /// <summary>
    /// F-M654: „already packed" only applies when EVERY source of the slot has its OWN pack for the pair
    /// — the intersection, not the union. Until 12.2.0.13 the plan read the source-blind
    /// sum: a SubDL pack also ended the season for tvsubtitles. Measured 20.11.2026: 36
    /// seasons with 177 pairs ended early with „already up as a pack", tvst packs for them 0.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <returns>The pairs that are packed at ALL sources of the slot.</returns>
    private HashSet<(string Language, bool HearingImpaired)> PacksOfAllSlotSources(string imdbId, int season)
    {
        HashSet<(string Language, bool HearingImpaired)>? schnitt = null;
        foreach (var quelle in PackSlotSources())
        {
            var proQuelle = PacksOfSource(imdbId, season, quelle);
            if (schnitt == null)
            {
                schnitt = new HashSet<(string Language, bool HearingImpaired)>(proQuelle);
                continue;
            }

            schnitt.IntersectWith(proQuelle);
        }

        return schnitt ?? new HashSet<(string Language, bool HearingImpaired)>();
    }

    private HashSet<(string Language, bool HearingImpaired)> PacksOf(string imdbId, int season)
    {
        var key = (imdbId, season);
        if (!_packsInSeason.TryGetValue(key, out var gepackt))
        {
            _allePacks ??= Registry.PacksBySeason();
            gepackt = _allePacks.TryGetValue(key, out var vorhanden)
                ? vorhanden
                : new HashSet<(string Language, bool HearingImpaired)>();
            _packsInSeason[key] = gepackt;
        }

        return gepackt;
    }

    /// <summary>
    /// F-M575: the languages of a season from the store — likewise from a collected map instead of a
    /// full table pass per season.
    /// </summary>
    /// <param name="imdbId">Series.</param>
    /// <param name="season">Season.</param>
    /// <returns>Language and HI variant, empty when the store knows nothing.</returns>
    /// <summary>
    /// F-M604: the signature of the pack members. Aired episodes plus number, size and
    /// store date per episode file — one <c>stat</c> per file, no read. If a member changes (re-ripped,
    /// replaced, added), the signature changes, and the stored verdict no longer applies.
    /// </summary>
    /// <param name="items">The episodes of the season as the library delivers them.</param>
    /// <param name="aired">The aired episode numbers.</param>
    /// <returns>The signature.</returns>
    private string SeasonSignatureOf(IEnumerable<BaseItem> items, IReadOnlyList<int> aired)
    {
        var dateien = new List<(int Episode, long Size, DateTime Written)>();
        foreach (var item in items)
        {
            var (_, _, _, folge, istSerie) = ResolveIdsRaw(item);
            if (!istSerie || folge < 1 || string.IsNullOrWhiteSpace(item.Path))
            {
                continue;
            }

            try
            {
                var datei = new System.IO.FileInfo(item.Path);
                if (!datei.Exists)
                {
                    continue;
                }

                dateien.Add((folge, datei.Length, datei.LastWriteTimeUtc));
            }
            catch (Exception)
            {
                // A file that is currently unreachable does not enter the signature — then
                // the old verdict simply does not apply and it is re-evaluated.
            }
        }

        // Operator decision 26.11.2026: the signature stays as it is — it carries the files,
        // not the rule. A stored verdict is instead explicitly reset in the expert view
        // (pack verdict per season), so that it stays visible WHEN someone discards a verdict.
        return Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.SignatureOf(aired, dateien);
    }

    private HashSet<(string Language, bool HearingImpaired)> LanguagesOf(string imdbId, int season)
    {
        _alleSprachen ??= Registry.LanguagePairsBySeason();
        return _alleSprachen.TryGetValue((imdbId, season), out var paare)
            ? paare
            : new HashSet<(string Language, bool HearingImpaired)>();
    }

    /// <summary>
    /// F-M737: the identity of a series is checked against TMDb BEFORE the season verdict — with the
    /// <b>year from the file name</b> (F-M231: Jellyfin's year comes from the same metadata source,
    /// which can be wrong, and would only confirm the error). If TMDb finds a different series under the title and
    /// year, the verdict is given under ITS identifier: the episode count, the signature and
    /// the stored verdict therefore hang on the series the files really are.
    /// </summary>
    /// <param name="imdb">Identifier the library carries.</param>
    /// <param name="tmdb">TMDb identifier the library carries (may be missing).</param>
    /// <param name="item">An episode of the season — it carries name and path.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The verified identifier; without a match the library's stays.</returns>
    private async Task<(string Imdb, string? Tmdb)> VerifiedSeriesIdentityAsync(
        string imdb, string? tmdb, BaseItem item, CancellationToken ct)
    {
        if (_packIdentity.TryGetValue(imdb, out var gemerkt))
        {
            return gemerkt;
        }

        var ergebnis = (Imdb: imdb, Tmdb: tmdb);
        try
        {
            var parsed = MediaNameParser.Parse(item.Path ?? item.Name);
            string? titel = (item as Episode)?.Series?.Name ?? parsed.Title ?? item.Name;
            int? jahr = parsed.Year ?? (item as Episode)?.Series?.ProductionYear;
            if (!string.IsNullOrWhiteSpace(titel) && jahr is int bekanntesJahr)
            {
                var geprueft = await _tmdb
                    .VerifyIdsAgainstTmdbAsync(imdb, tmdb, titel, bekanntesJahr, true, ct)
                    .ConfigureAwait(false);
                // F-M738: report only when the identifier really changes — "TMDb had a
                // different TMDb identifier" is no correction and read like one.
                if (geprueft.Corrected
                    && geprueft.IsSeries
                    && !string.IsNullOrWhiteSpace(geprueft.Imdb)
                    && !string.Equals(geprueft.Imdb, imdb, StringComparison.Ordinal))
                {
                    ergebnis = (geprueft.Imdb!, geprueft.Tmdb);
                    LogUtil.Normal(
                        _logger,
                        "[Sub Scribe] season pack: identity checked before the judgement — '{Title}' ({Year}) is {Imdb} on TMDb, the library carries {Library}; the season is judged under the TMDb id (F-M737).",
                        titel, bekanntesJahr, ergebnis.Imdb, imdb);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // No verdict on the identity is better than a wrong one: the library keeps the last word.
            LogUtil.Detail(_logger, "[Sub Scribe] season pack: identity check failed for {Imdb} ({Msg}) (F-M737)", imdb, ex.Message);
        }

        _packIdentity[imdb] = ergebnis;
        return ergebnis;
    }

    private async Task<Dictionary<(string ImdbId, int Season), IReadOnlyList<int>>> CompleteSeasonsAsync(CancellationToken ct)
    {
        var result = new Dictionary<(string ImdbId, int Season), IReadOnlyList<int>>();

        // F-M599 (operator: „I mean if something is off in the pack phase, I would still like to
        // optimise it"): the pack phase is measured from the inside, so that the optimisation starts at the big
        // number and not at the most conspicuous line. Three items: library walk,
        // episode-count queries (IMDb/TMDb) and the language look into the files. All on `Detail`.
        var paketTakt = System.Diagnostics.Stopwatch.StartNew();
        long walkMs = 0, airedMs = 0, dateiMs = 0;
        int airedCalls = 0, dateiScans = 0, airedAusStore = 0;

        // The same collection the run itself uses (path scope, not library name — F-M189), so the
        // seasons judged here are the seasons this run can actually see.
        // F-M1049: reading happens block by block; only season numbers and identifiers are held.
        int gesehen = 0;
        var present = new Dictionary<(string ImdbId, int Season), List<int>>();
        var tmdbOf = new Dictionary<(string ImdbId, int Season), string?>();
        // F-M389: the items themselves, one per episode number — a fill-only pack has to reach the
        // files the queue no longer hands it.
        var itemsOf = new Dictionary<(string ImdbId, int Season), List<Guid>>();
        try
        {
            foreach (var block in LibraryWalk.Blocks(_libraryManager, _config.SelectedLibraries, _logger))
            {
                foreach (var episode in block)
                {
                    gesehen++;
                    var (imdb, tmdb, season, number, isSeries) = ResolveIdsRaw(episode);
                    if (!isSeries || string.IsNullOrWhiteSpace(imdb) || season < 1 || number < 1)
                    {
                        continue;
                    }

                    // F-M737: first the identity, then the key. Otherwise the season counts under the
                    // identifier Jellyfin's search assigned, and a season with eight episodes looks
                    // like one with 262 — „not complete", no pack, and the verdict stays stored.
                    var geprueft = await VerifiedSeriesIdentityAsync(imdb!, tmdb, episode, ct).ConfigureAwait(false);
                    imdb = geprueft.Imdb;
                    tmdb = geprueft.Tmdb;

                    var key = (imdb!, season);
                    if (!present.TryGetValue(key, out var numbers))
                    {
                        numbers = new List<int>();
                        present[key] = numbers;
                        itemsOf[key] = new List<Guid>();
                    }

                    if (!numbers.Contains(number))
                    {
                        numbers.Add(number);
                        itemsOf[key].Add(episode.Id);
                    }

                    if (!tmdbOf.ContainsKey(key) && !string.IsNullOrWhiteSpace(tmdb))
                    {
                        tmdbOf[key] = tmdb;
                    }
                }
            }

            walkMs = paketTakt.ElapsedMilliseconds;
            LogUtil.Detail(_logger, "[Sub Scribe] PACK — library walk {Count} item(s) in {Ms} ms (F-M599)", gesehen, walkMs);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogUtil.Normal(_logger, "[Sub Scribe] season pack: library query failed ({Msg}) — no season is packed this run.", ex.Message);
            return result;
        }

        // F-M433: the pack phase runs BEFORE the item loop (F-M429), so the anchors that loop fills are
        // still empty when a pack asks its files. This scan has already walked every episode of every
        // season — hand its items over instead of enumerating the library a second time.
        foreach (var known in itemsOf)
        {
            if (!_seasonEpisodeIds.ContainsKey(known.Key))
            {
                _seasonEpisodeIds[known.Key] = known.Value;
            }
        }

        LogUtil.Normal(_logger, "[Sub Scribe] season pack: {Count} season(s) with at least two episodes on disk.", present.Count);
        foreach (var entry in present)
        {
            if (entry.Value.Count < 2)
            {
                continue;
            }

            // F-M573 (operator question 17.11.2026: „What about the excessive season-pack gathering, only
            // to then find out that everything is already done?"): the CHEAPEST question first. If all
            // pairs the store knows for this season are already packed, the season is done —
            // then it costs neither a TMDb episode count nor a look into a file nor a hash.
            // Before, the expensive chain (TMDb queries + release groups + files) ran for EVERY complete
            // season, only to report „already up as a pack" at the end.
            var staffelBekannt = LanguagesOf(entry.Key.Item1, entry.Key.Item2);
            // F-M654: the intersection across the sources of the slot — a pack of one source says
            // nothing about the other.
            var staffelGepackt = PacksOfAllSlotSources(entry.Key.Item1, entry.Key.Item2);
            if (staffelBekannt.Count > 0
                && staffelBekannt.All(p => staffelGepackt.Contains(p)))
            {
                LogUtil.PerItem(_config.LogMode,
                    _logger,
                    "[Sub Scribe] season pack: {Imdb} S{Season} — all {Count} known pair(s) already up as a pack for {Sources}, no TMDb call, no file read (F-M654).",
                    entry.Key.Item1, entry.Key.Item2, staffelBekannt.Count, string.Join(", ", PackSlotSources()));
                continue;
            }

            // F-M601 (operator 18.11.2026: „first the store, if it has nothing pull from tmdb and then
            // feed it into the store"): the episode count stands in the store. Measured 18.11.2026: 79 calls
            // = 16,248 ms, a good fifth of the pack phase — and again after every restart, because
            // SeasonEpisodeIndex only holds it in memory.
            IReadOnlyList<int>? aired = null;
            long airedVorher = paketTakt.ElapsedMilliseconds;
            if (AiredSeasonStore.TryGet(entry.Key.Item1, entry.Key.Item2, out var gespeichert)
                && AiredSeasonStore.Covers(gespeichert, entry.Value))
            {
                aired = gespeichert;
                airedAusStore++;
            }
            else
            {
                tmdbOf.TryGetValue(entry.Key, out string? tmdbId);
                aired = await SeasonEpisodeIndex.AiredAsync(entry.Key.Item1, entry.Key.Item2, tmdbId, _config.TmdbApiKey, _logger, ct).ConfigureAwait(false);
                airedMs += paketTakt.ElapsedMilliseconds - airedVorher;
                airedCalls++;
                if (aired is { Count: > 0 })
                {
                    AiredSeasonStore.Put(entry.Key.Item1, entry.Key.Item2, aired);
                }
            }
            if (aired == null)
            {
                LogUtil.PerItem(_config.LogMode,
                    _logger,
                    "[Sub Scribe] season pack skipped: {Imdb} S{Season} — no episode count (IMDb and TMDB both silent), stays single.",
                    entry.Key.Item1, entry.Key.Item2);
                continue;
            }

            // F-M417 (operator order 02.11.2026): the cheap questions come first — the store, not the
            // release names. Is the season already up as a pack for the languages the store knows, and
            // does any of them cover every aired episode? Only then are release groups worth reading,
            // and only then does anything get extracted.
            string saisonSignatur = SeasonSignatureOf(ResolveItems(itemsOf[entry.Key]), aired);

            // F-M611: the signature is left for the coordinator — with it he writes the verdicts
            // „no pack" (fill attempt failed) and obeys them on the next run.
            _saisonSignatur[(entry.Key.Item1, entry.Key.Item2)] = saisonSignatur;

            // F-M604: if the stored verdict „no pack" still applies to exactly these members, the
            // season is settled in one step — no language scan, no group migration.
            if (Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.StillImpossible(
                    entry.Key.Item1, entry.Key.Item2, Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.SeasonTag,
                    saisonSignatur, out string altGrund))
            {
                LogUtil.Detail(
                    _logger,
                    "[Sub Scribe] season pack — {Imdb} S{Season} unchanged since the last judgement ({Reason}), nothing examined (F-M604)",
                    entry.Key.Item1, entry.Key.Item2, altGrund);
                continue;
            }

            var known = LanguagesOf(entry.Key.Item1, entry.Key.Item2);

            // F-M433 (operator order 03.11.2026, "wieso geht Tracker einzeln hoch?"): the store names the
            // languages it has already seen. A season whose texts go up for the FIRST time names none, so
            // the plan refused the pack and the single phase sent 13 episodes one by one.
            // F-M1175: the languages of the files come from the census — the written finding, not from a
            // live stream question that answers "nothing" right after arrival. The census is written in the
            // same pass, so the later decision costs nothing.
            var pairs = new List<(string Language, bool HearingImpaired)>(known);
            long dateiVorher = paketTakt.ElapsedMilliseconds;
            var steckbriefDerStaffel = SeasonCensus(entry.Key.Item1, entry.Key.Item2, aired);
            dateiMs += paketTakt.ElapsedMilliseconds - dateiVorher;
            dateiScans++;
            foreach (var sprachen in steckbriefDerStaffel.Values)
            {
                foreach (var pair in sprachen)
                {
                    if (!pairs.Contains(pair))
                    {
                        pairs.Add(pair);
                    }
                }
            }

            // F-M571 (operator: „Already up as a pack is something you can check with the first file
            // and then skip the rest"): ONE look at the season instead of one query per
            // pair, and ONE line instead of one per pair — measured on „The Thundermans" 67 queries and
            // 67 lines in one minute, all with the same answer.
            // F-M654: here too the intersection — a pair is only settled when every source of the
            // Slots ihren eigenen Pack hat.
            var gepackt = PacksOfAllSlotSources(entry.Key.Item1, entry.Key.Item2);
            var open = new List<(string Language, bool HearingImpaired)>();
            int schonGepackt = 0;
            foreach (var (language, hi) in pairs)
            {
                if (gepackt.Contains((
                        Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical(language)
                            ?? (language ?? string.Empty).ToUpperInvariant(),
                        hi)))
                {
                    schonGepackt++;
                    continue;
                }

                // F-M433: the store's count decides nothing on its own — the files are the second witness.
                var mitSprache = Registry.EpisodesWithLanguage(entry.Key.Item1, entry.Key.Item2, language, hi);

                // F-M604: what the STORE knows about tracks belongs in the signature — otherwise a newly
                // arrived track of a missing pair would never be noticed (the files do not change in the process).
                string paarSignatur = saisonSignatur + "|store=" + mitSprache.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                string paarTag = SeasonPack.LangTag(language, hi);
                // F-M657: the collector's verdict too ("no pack, because episode N cannot join")
                // applies here — otherwise the plan checks the same pair against the files again on the next run.
                if (Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.StillImpossibleAny(
                        entry.Key.Item1, entry.Key.Item2, paarTag, saisonSignatur, mitSprache.Count,
                        out string paarGrund, out _))
                {
                    LogUtil.Detail(
                        _logger,
                        "[Sub Scribe] season pack — {Imdb} S{Season} [{Lang}] unchanged since the last judgement ({Reason}), nothing examined (F-M604)",
                        entry.Key.Item1, entry.Key.Item2, paarTag, paarGrund);
                    continue;
                }

                // F-M972: the verdict is there, but no longer applies — the line names the reason.
                string? urteilDrift = Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.DiagnoseAny(
                    entry.Key.Item1, entry.Key.Item2, paarTag, saisonSignatur, mitSprache.Count);
                if (urteilDrift != null)
                {
                    LogUtil.Detail(
                        _logger,
                        "[Sub Scribe] pack verdict re-examined — {Imdb} S{Season} [{Lang}]: {Drift} (F-M972)",
                        entry.Key.Item1, entry.Key.Item2, paarTag, urteilDrift);
                }

                // F-M1175: the census is the one file witness. The store first; what it does not know
                // comes from the written finding about the files, never from a live stream question.
                // No verdict is stored: the census goes stale by itself when a file changes, so a
                // wrongly refused season cannot stick (measured 25.12.2026: 70 of 71 variants refused
                // for tt32375763 while the same files carry 37 languages).
                bool whole = SeasonPack.IsComplete(aired, mitSprache)
                    || CensusCarries(entry.Key.Item1, entry.Key.Item2, aired, language, hi);

                if (whole)
                {
                    open.Add((language, hi));
                }
                else
                {
                    LogUtil.PerItem(_config.LogMode,
                        _logger,
                        "[Sub Scribe] season pack skipped — {Imdb} S{Season} [{Lang}]: the store knows {Known} of {Aired} episode(s), the census misses {Missing} — no pack for it, the single uploads of this run are unaffected.",
                        entry.Key.Item1, entry.Key.Item2, paarTag, mitSprache.Count, aired.Count, _letzteFehlendeFolgen);
                }
            }

            if (schonGepackt > 0)
            {
                LogUtil.PerItem(_config.LogMode,
                    _logger,
                    "[Sub Scribe] season pack: {Imdb} S{Season} — {Packed} of {Pairs} pair(s) already up as a pack, {Open} examined, nothing is extracted for the packed ones.",
                    entry.Key.Item1, entry.Key.Item2, schonGepackt, pairs.Count, open.Count);
            }

            if (pairs.Count > 0 && open.Count == 0)
            {
                continue;
            }

            // F-M408 (operator order 02.11.2026): "the season is complete when all episodes of the
            // same release group are there". A pack carries one release, one quality, one
            // frame rate — a season from two groups is no pack. The group that provides all
            // aired episodes wins; only its files may come along.
            var groupOf = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in ResolveItems(itemsOf[entry.Key]))
            {
                var (_, _, _, groupNumber, groupIsSeries) = ResolveIdsRaw(item);
                if (!groupIsSeries || groupNumber < 1)
                {
                    continue;
                }

                string group = SeasonPack.ReleaseGroup(item.Path) ?? SeasonPack.UnknownGroup;
                if (!groupOf.TryGetValue(group, out var groupNumbers))
                {
                    groupNumbers = new List<int>();
                    groupOf[group] = groupNumbers;
                }

                if (!groupNumbers.Contains(groupNumber))
                {
                    groupNumbers.Add(groupNumber);
                }
            }

            // F-M469: the group is binding in BOTH cases. "Every episode is on disk" was enough to hand
            // the whole folder to the pack — and a season of three encodes became one zip of three
            // releases, although the rule says a pack carries one release.
            string? completeGroup = SeasonPack.GroupCoveringSeason(
                aired, groupOf.Select(g => (g.Key, (IEnumerable<int>)g.Value)));

            if (SeasonPack.IsComplete(aired, entry.Value) && completeGroup != null)
            {
                result[entry.Key] = aired;
                // F-M1047: the objects live only for this one season, afterwards the identifiers remain.
                _completeSeasonItemIds[entry.Key] = ResolveItems(itemsOf[entry.Key])
                    .Where(x => string.Equals(
                        SeasonPack.ReleaseGroup(x.Path) ?? SeasonPack.UnknownGroup, completeGroup,
                        StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.Id)
                    .ToList();
                LogUtil.PerItem(_config.LogMode,
                    _logger,
                    "[Sub Scribe] season pack candidate: {Imdb} S{Season} — {Count} of {Aired} episode(s) on disk, season complete, release group {Group}.",
                    entry.Key.Item1, entry.Key.Item2, entry.Value.Count, aired.Count, completeGroup);
            }
            else if (SeasonPack.IsComplete(aired, entry.Value))
            {
                // F-M469: complete on disk, but not one release — no pack. The single uploads of the run
                // are unaffected; this is the pack's own refusal.
                Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.Put(
                    entry.Key.Item1, entry.Key.Item2, Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.SeasonTag,
                    saisonSignatur,
                    Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.NoPack,
                    "all aired episodes are on disk but split over " + groupOf.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " release(s)");
                LogUtil.PerItem(_config.LogMode,
                    _logger,
                    "[Sub Scribe] season pack skipped: {Imdb} S{Season} — all {Aired} episode(s) are on disk but split over {Groups} release(s) ({List}), a pack carries one release, stays single.",
                    entry.Key.Item1, entry.Key.Item2, aired.Count, groupOf.Count,
                    string.Join(", ", groupOf.Select(g => $"{g.Key}: {g.Value.Count}")));
            }
            else if (completeGroup != null)
            {
                result[entry.Key] = aired;
                // F-M1047: the objects live only for this one season, afterwards the identifiers remain.
                _completeSeasonItemIds[entry.Key] = ResolveItems(itemsOf[entry.Key])
                    .Where(x => string.Equals(
                        SeasonPack.ReleaseGroup(x.Path) ?? SeasonPack.UnknownGroup, completeGroup,
                        StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.Id)
                    .ToList();
                LogUtil.PerItem(_config.LogMode,
                    _logger,
                    "[Sub Scribe] season pack candidate: {Imdb} S{Season} — release group {Group} supplies all {Aired} episode(s), season complete.",
                    entry.Key.Item1, entry.Key.Item2, completeGroup, aired.Count);
            }
            else
            {
                Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.Put(
                    entry.Key.Item1, entry.Key.Item2, Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.SeasonTag,
                    saisonSignatur,
                    Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.NoPack, "no release group covers the season");
                LogUtil.PerItem(_config.LogMode,
                    _logger,
                    "[Sub Scribe] season pack skipped: {Imdb} S{Season} — {Have} episode(s) on disk against {Aired} aired, no release group covers the season, stays single.",
                    entry.Key.Item1, entry.Key.Item2, entry.Value.Count, aired.Count);
                    }
                    }

                    // F-M599: the numbers of the pack planning in one line — season count, episode-count queries and
                    // the language look into the files. Without this separation „the pack phase takes 70 s" is only a
                    // sum with which nobody can optimise anything.
                    LogUtil.Detail(
                    _logger,
                    "[Sub Scribe] PACK — planning done: {Count} season(s), aired lookups {Calls} call(s) {Aired} ms ({FromStore} from the store), file language scans {Scans} {Datei} ms, total {Gesamt} ms (F-M601)",
                    result.Count, airedCalls, airedMs, airedAusStore, dateiScans, dateiMs, paketTakt.ElapsedMilliseconds);

                    return result;
                    }

    /// <summary>
    /// F-M588: gets the SubDL ids of the singles uploaded in this run ONCE — instead of after every
    /// upload pulling the complete own list. The mapping is per key (IMDb, season,
    /// episode, language) in the order of the uploads against the entries by creation time; every
    /// entry is consumed exactly once, so that HI/non-HI pairs of the same episode are not swapped
    /// around. What SubDL has already released is no longer in the submission list — for that
    /// the published list is pulled once (F-M432).
    /// </summary>
    /// <param name="ct">Cancellation token of the run.</param>
    private async Task ResolveDeferredUploadIdsAsync(CancellationToken ct)
    {
        if (_offeneSubdlIds.Count == 0)
        {
            return;
        }

        int offen = _offeneSubdlIds.Count;
        var benutzt = new HashSet<string>(StringComparer.Ordinal);
        var erledigt = new HashSet<PendingSubdlId>();
        int getroffen = 0;

        // F-M732: the account bookkeeping runs via the second, narrow contract (account maintenance) — the
        // pipeline no longer calls the source client itself. Which source it asks is said by the registry.
        var pflege = _sources.Maintenance.Count > 0 ? _sources.Maintenance[0] : null;
        if (pflege == null)
        {
            _logger.LogWarning(
                "[Sub Scribe] deferred upload ids: no source offers its submissions — {Open} id(s) stay open (F-M588).",
                offen);
            return;
        }

        IReadOnlyList<Sources.SourceSubmission>? einreichungen = null;
        try
        {
            var antwort = await pflege
                .ListAsync(new Sources.SourceSubmissionQuery(MaxPages: 1), ct)
                .ConfigureAwait(false);
            einreichungen = antwort.Ok ? antwort.Submissions : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Sub Scribe] deferred upload ids: mySubtitles unreadable.");
        }

        getroffen += Zuteilen(einreichungen, "mySubtitles");

        if (getroffen < offen)
        {
            IReadOnlyList<Sources.SourceSubmission>? veroeffentlicht = null;
            try
            {
                var antwort = await pflege
                    .ListAsync(new Sources.SourceSubmissionQuery(Published: true, MaxPages: 2), ct)
                    .ConfigureAwait(false);
                veroeffentlicht = antwort.Ok ? antwort.Submissions : null;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Sub Scribe] deferred upload ids: published list unreadable.");
            }

            getroffen += Zuteilen(veroeffentlicht, "myPublishedSubtitles");
        }

        LogUtil.Normal(
            _logger,
            "[Sub Scribe] deferred upload ids: {Hit} of {Open} assigned with one list fetch (F-M588).",
            getroffen, offen);

        if (getroffen < offen)
        {
            _logger.LogWarning(
                // F-M412: deleting the single once a pack replaces it was given up — the id is a record,
                // not a delete handle. The warning therefore names the gap, not a promise.
                "[Sub Scribe] {Left} upload(s) of this run stayed without SubDL id — the record is incomplete, the uploads themselves went up (F-M412/F-M421).",
                offen - getroffen);
        }

        // F-M732: the language crosses the boundary in our ISO spelling, the key of the
        // group carries the source's code — both sides are brought to ISO, then compared.
        static bool GleicheSprache(string? quelleSprache, string? unserCode)
        {
            if (string.IsNullOrWhiteSpace(quelleSprache) || string.IsNullOrWhiteSpace(unserCode))
            {
                return true;
            }

            string a = LanguageMapper.Canonical(quelleSprache) ?? quelleSprache;
            string b = LanguageMapper.Canonical(unserCode) ?? unserCode;
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        int Zuteilen(IReadOnlyList<Sources.SourceSubmission>? liste, string quelle)
        {
            if (liste == null || liste.Count == 0)
            {
                return 0;
            }

            int n = 0;
            foreach (var gruppe in _offeneSubdlIds
                         .Where(x => !erledigt.Contains(x))
                         .OrderBy(x => x.At)
                         .GroupBy(x => (x.ImdbId, x.Season, x.Episode, x.Lang)))
            {
                var kandidaten = liste
                    .Where(e => !benutzt.Contains(e.Handle) && GleicheSprache(e.Language, gruppe.Key.Lang))
                    .Where(e => gruppe.Key.ImdbId is null
                                || string.Equals(e.ImdbId, gruppe.Key.ImdbId, StringComparison.OrdinalIgnoreCase))
                    .Where(e => gruppe.Key.Season <= 0 || e.Season == gruppe.Key.Season)
                    .Where(e => gruppe.Key.Episode <= 0 || e.Episode == gruppe.Key.Episode)
                    .OrderBy(e => e.CreatedAtUtc)
                    .ToList();
                if (kandidaten.Count == 0)
                {
                    continue;
                }

                foreach (var p in gruppe.OrderBy(x => x.At))
                {
                    // First the release name, then the time: the same grip as in ResolveOwnUploadIdAsync,
                    // only without a network call per track.
                    var treffer = kandidaten.FirstOrDefault(e => !benutzt.Contains(e.Handle)
                            && (MatchesRelease(e.Name, p.Release) || MatchesRelease(e.Name, p.FileName)))
                        ?? kandidaten.FirstOrDefault(e => !benutzt.Contains(e.Handle));
                    if (treffer == null)
                    {
                        break;
                    }

                    benutzt.Add(treffer.Handle);
                    erledigt.Add(p);
                    string id = treffer.Handle;

                    // F-M413/F-M435: the same information as formerly per upload — only now for all
                    // uploads together, hence on the PerItem level instead of the run level.
                    LogUtil.PerItem(_config.LogMode, _logger,
                        quelle == "myPublishedSubtitles"
                            ? "[Sub Scribe] entry id {Id} taken from myPublishedSubtitles for {File} [{Lang}] (F-M432/F-M435/F-M588)."
                            : "[Sub Scribe] upload id {Id} taken from mySubtitles for {File} [{Lang}] (F-M588, assigned at the end of the run).",
                        id, p.FileName ?? p.MediaHash ?? "?", p.Lang);
                    Registry.MarkAndFlush(() => Registry.SetDeferredSubdlId(
                        p.MediaHash, p.SubPos, p.Loose, p.FileName, p.Lang, p.Hi, id));
                    n++;
                }
            }

            return n;
        }
    }

    /// <summary>
    /// The coordinator's view of one candidate — used wherever a pack may take it, so the single
    /// path and the dry run hand over exactly the same thing.
    /// </summary>
    /// <param name="item">Media item.</param>
    /// <param name="mediaHash">Media hash.</param>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="tmdbId">TMDB id as it was read.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number.</param>
    /// <param name="lang">SubDL language code.</param>
    /// <param name="hearingImpaired">HI/SDH variant.</param>
    /// <param name="forced">Forced flag.</param>
    /// <param name="subPos">Stream position of the source track.</param>
    /// <param name="srt">Canonical subtitle text.</param>
    /// <param name="mediaPath">Path of the media file.</param>
    /// <param name="framerate">Frame rate code of the video.</param>
    /// <param name="videoHeight">Video height in pixels, when the stream reports one.</param>
    /// <param name="videoCodec">Video codec name from the stream.</param>
    /// <returns>The candidate as the coordinator expects it.</returns>

    /// <summary>F-M414: does the entry's release name carry ours, extension and case aside?</summary>
    private static bool MatchesRelease(string? entryName, string? ours)
    {
        if (string.IsNullOrWhiteSpace(entryName) || string.IsNullOrWhiteSpace(ours))
        {
            return false;
        }

        string a = Path.GetFileNameWithoutExtension(entryName.Trim());
        string b = Path.GetFileNameWithoutExtension(ours.Trim());
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
               || a.Contains(b, StringComparison.OrdinalIgnoreCase)
               || b.Contains(a, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>F-M414: "Turkish" and "TR" are the same language; both spellings come over the wire.</summary>
    private static bool SameLanguage(string? entryLanguage, string? ours)
    {
        if (string.IsNullOrWhiteSpace(entryLanguage) || string.IsNullOrWhiteSpace(ours))
        {
            return true;
        }

        if (string.Equals(entryLanguage, ours, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string? mapped = LanguageMapper.MapToSubdlName(entryLanguage);
        return string.Equals(mapped, ours, StringComparison.OrdinalIgnoreCase)
               || entryLanguage.StartsWith(ours, StringComparison.OrdinalIgnoreCase);
    }

    private static SeasonPackCoordinator.Candidate PackCandidate(
        BaseItem item, string mediaHash, string imdbId, string? tmdbId, int season, int episode,
        string lang, bool hearingImpaired, bool forced, int subPos, string srt,
        string mediaPath, string framerate, int? videoWidth, int? videoHeight, string? videoCodec,
        string? absorbedSingleId = null)
    => new(
            item,
            item.Id.ToString(),
            mediaHash,
            imdbId,
            tmdbId,
            season,
            episode,
            lang,
            hearingImpaired,
            forced,
            subPos,
            srt,
            Path.GetFileNameWithoutExtension(mediaPath),
            SourceQuality.Detect(null, mediaPath),
            framerate,
            videoWidth,
            videoHeight,
            videoCodec);

    /// <summary>
    /// F-M389 (operator order 02.11.2026): one missing episode of a pack, taken from the subtitle
    /// that is already uploaded for it.
    /// <para>
    /// The order is the guarantee. The episode is resolved from the library, the text is extracted
    /// from its own file, canonicalised, and then put through the SAME gates as a normal upload; only
    /// a text that survives them AND is known to the registry — the proof that it went up before —
    /// becomes a candidate. Everything else returns null, which makes the coordinator send nothing
    /// rather than a pack with a hole in it.
    /// </para>
    /// <para>
    /// It is deliberately not <see cref="ScreenContentQa"/>: that method's duplicate verdict is
    /// exactly what this one has to confirm, so it calls the gate half
    /// (<see cref="GateReject"/>) and asks the registry itself.
    /// </para>
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number the buffer does not cover.</param>
    /// <param name="lang">SubDL language code the pack is built for.</param>
    /// <param name="hearingImpaired">HI/SDH variant the pack is built for.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The candidate, or null when the episode cannot join the pack.</returns>

    /// <summary>
    /// F-M1175: the census of one season — which subtitle languages each episode's FILE carries,
    /// read once with ffprobe (no text decoded) and kept in the store until the file changes.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="aired">Aired episode numbers.</param>
    /// <returns>Episode to its language set; episodes that could not be read are absent.</returns>
    private Dictionary<int, HashSet<(string Language, bool Hi)>> SeasonCensus(
        string imdbId, int season, IEnumerable<int> aired)
    {
        var schluessel = (imdbId, season);
        if (_census.TryGetValue(schluessel, out var vorhanden))
        {
            return vorhanden;
        }

        var gespeichert = Jellyfin.Plugin.SubScribe.Registry.SeasonCensusStore.Read(
            Plugin.Instance?.SharedDbContext?.Context, imdbId, season);
        var ergebnis = new Dictionary<int, HashSet<(string Language, bool Hi)>>();
        int neuGelesen = 0;
        long gelesenMs = 0;

        foreach (int episode in SeasonPack.AiredNumbers(aired))
        {
            BaseItem? item = EpisodeItem(imdbId, season, episode);
            if (item?.Path == null)
            {
                continue;
            }

            long laenge = 0;
            long ticks = 0;
            try
            {
                var datei = new System.IO.FileInfo(item.Path);
                if (!datei.Exists)
                {
                    continue;
                }

                laenge = datei.Length;
                ticks = datei.LastWriteTimeUtc.Ticks;
            }
            catch (Exception)
            {
                continue;
            }

            if (gespeichert.TryGetValue(episode, out var zeile)
                && zeile.FileLength == laenge
                && zeile.FileWrittenTicks == ticks)
            {
                var gespeicherteSprachen = Jellyfin.Plugin.SubScribe.Registry.SeasonCensusStore.Decode(zeile.Languages);

                // F-M1175: a row of an older reading rule decodes to nothing. That is no finding —
                // an empty language list also means "read again", never "carries nothing".
                if (gespeicherteSprachen.Count > 0)
                {
                    ergebnis[episode] = gespeicherteSprachen;
                    continue;
                }
            }

            var uhr = System.Diagnostics.Stopwatch.StartNew();
            List<(int Position, string? Language, string? Title, bool Forced, string Codec)>? liste;
            try
            {
                liste = FfmpegTools.ReadSubtitleInventoryAsync(
                        _ffmpegPath, item.Path, _logger, CancellationToken.None)
                    .GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                liste = null;
            }

            uhr.Stop();
            gelesenMs += uhr.ElapsedMilliseconds;
            if (liste == null)
            {
                // Unreadable is not "carries nothing": the episode stays out of the census and the
                // next run asks again.
                continue;
            }

            neuGelesen++;
            var sprachen = new HashSet<(string Language, bool Hi)>();
            foreach (var spur in liste)
            {
                if (spur.Forced || !IsTextSubtitleCodec(spur.Codec))
                {
                    continue;
                }

                string? code = Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical(spur.Language);
                if (string.IsNullOrWhiteSpace(code))
                {
                    continue;
                }

                bool hi = TitelIstHearingImpaired(spur.Title);
                sprachen.Add((code!, hi));
            }

            LogUtil.PerItem(
                _config.LogMode,
                _logger,
                "[Sub Scribe] season census — {Imdb} S{Season}E{Episode}: {Count} language(s) read from the file ({Sample}), {Ms} ms.",
                imdbId, season, episode, sprachen.Count,
                string.Join("/", sprachen.Select(s => s.Language + (s.Hi ? "+hi" : string.Empty)).OrderBy(s => s, StringComparer.Ordinal).Take(6)),
                uhr.ElapsedMilliseconds);
            Jellyfin.Plugin.SubScribe.Registry.SeasonCensusStore.Put(
                Plugin.Instance?.SharedDbContext?.Context, imdbId, season, episode, sprachen, laenge, ticks);
            ergebnis[episode] = sprachen;
        }

        _census[schluessel] = ergebnis;

        // F-M1175: the verdicts of the old file question are taken back the moment the census exists —
        // they refused whole seasons because a stream list was still empty. Their removal is reported
        // once, so an operator sees why a season suddenly opens up.
        int altUrteile = Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.ForgetFileLanguageVerdicts(imdbId, season);
        if (altUrteile > 0)
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] season census — {Imdb} S{Season}: {Count} old verdict(s) of the file question taken back (F-M1175).",
                imdbId, season, altUrteile);
        }

        LogUtil.Normal(
            _logger,
            "[Sub Scribe] season census — {Imdb} S{Season}: {Episodes} episode(s) in the book, {Read} newly read in {Ms} ms, {Kept} from the store (F-M1175).",
            imdbId, season, ergebnis.Count, neuGelesen, gelesenMs, ergebnis.Count - neuGelesen);
        return ergebnis;
    }

    /// <summary>
    /// F-M1175: does the census carry this language in every aired episode? Sets
    /// <see cref="_letzteFehlendeFolgen"/> for the log line.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="aired">Aired episode numbers.</param>
    /// <param name="lang">Language of the pair.</param>
    /// <param name="hearingImpaired">HI/SDH variant of the pair.</param>
    /// <returns>True when every aired episode's file carries it.</returns>
    private bool CensusCarries(
        string imdbId, int season, IEnumerable<int> aired, string lang, bool hearingImpaired)
    {
        return SeasonCensusCarries(imdbId, season, aired.ToList(), lang, hearingImpaired, out _, out _);
    }

    /// <summary>
    /// F-M1175: the pack coordinator's question about a whole season — answered from the census, never
    /// from a live look into the files.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="aired">Aired episode numbers.</param>
    /// <param name="lang">Language of the pair.</param>
    /// <param name="hearingImpaired">HI/SDH variant of the pair.</param>
    /// <param name="carried">How many aired episodes the census finds with that language.</param>
    /// <param name="missing">Episodes the census misses, comma separated, "-" when none.</param>
    /// <returns>True when every aired episode carries it.</returns>
    public bool SeasonCensusCarries(
        string imdbId,
        int season,
        IReadOnlyList<int> aired,
        string lang,
        bool hearingImpaired,
        out int carried,
        out string missing)
    {
        var steckbrief = SeasonCensus(imdbId, season, aired);
        string kanon = Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical(lang)
                       ?? (lang ?? string.Empty).ToUpperInvariant();

        var fehlend = new List<int>();
        int da = 0;
        foreach (int episode in SeasonPack.AiredNumbers(aired))
        {
            if (steckbrief.TryGetValue(episode, out var sprachen) && sprachen.Contains((kanon, hearingImpaired)))
            {
                da++;
            }
            else
            {
                fehlend.Add(episode);
            }
        }

        carried = da;
        missing = fehlend.Count == 0 ? "-" : string.Join(",", fehlend);
        _letzteFehlendeFolgen = missing;
        return fehlend.Count == 0 && steckbrief.Count > 0;
    }

    /// <summary>
    /// F-M1175: the library item of one episode, matched by the series IMDb id the way the pack
    /// phase reads it (F-M433) — never through the episode's own id.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number.</param>
    /// <returns>The item, or null when the episode is not in the library.</returns>
    private BaseItem? EpisodeItem(string imdbId, int season, int episode)
    {
        return SeasonItems(imdbId, season).FirstOrDefault(candidate =>
        {
            var (candidateImdb, _, candidateSeason, candidateNumber, isSeries) = ResolveIdsRaw(candidate);
            return isSeries
                   && candidateNumber == episode
                   && candidateSeason == season
                   && string.Equals(candidateImdb, imdbId, StringComparison.OrdinalIgnoreCase);
        });
    }

    /// <summary>
    /// F-M1175: does this stream title mark a hearing-impaired track? Titles read „العربية | (SDH)",
    /// „Original | English | (SDH)" — the marker is a WORD inside the title, so the title is split at
    /// every separator the marker may sit behind. The first version compared the whole title with
    /// „sdh" and therefore called every track plain.
    /// </summary>
    /// <param name="title">Container title of the track.</param>
    /// <returns>True when one word of the title is the HI marker.</returns>
    private static bool TitelIstHearingImpaired(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        foreach (string teil in (title ?? string.Empty).Split(
                     new[] { ' ', '|', '(', ')', '[', ']', '{', '}', '-', '_', '/', '\\', ',', '.', ':', ';', '+' },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsHearingImpairedToken(teil))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// F-M1175: a codec that carries subtitle TEXT. A bitmap track (PGS, VobSub) is no subtitle
    /// text and does not count for an upload.
    /// </summary>
    /// <param name="codec">ffprobe's codec name.</param>
    /// <returns>True for a text-based subtitle codec.</returns>
    private static bool IsTextSubtitleCodec(string? codec)
    {
        switch ((codec ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "subrip":
            case "srt":
            case "ass":
            case "ssa":
            case "mov_text":
            case "webvtt":
            case "text":
            case "ttml":
            case "subviewer":
            case "microdvd":
            case "sami":
            case "realtext":
            case "jacosub":
            case "mpl2":
            case "pjs":
            case "stl":
            case "vplayer":
                return true;
            default:
                return false;
        }
    }

    /// <inheritdoc />
    public bool FileCarriesLanguage(string imdbId, int season, int episode, string lang, bool hearingImpaired)
    {
        // F-M433: matched through ResolveIdsRaw, not through episode.Series — the series object is often
        // not loaded when the pack phase asks (it runs before the item loop), and IsSeasonEpisode's
        // reliance on it made every file answer "no" for a language the files plainly carry.
        BaseItem? item = SeasonItems(imdbId, season).FirstOrDefault(candidate =>
        {
            var (candidateImdb, _, candidateSeason, candidateNumber, isSeries) = ResolveIdsRaw(candidate);
            return isSeries
                   && candidateNumber == episode
                   && candidateSeason == season
                   && string.Equals(candidateImdb, imdbId, StringComparison.OrdinalIgnoreCase);
        });

        return item?.Path != null && FindFillStreams(item, lang, hearingImpaired).Count > 0;
    }


    /// <summary>
    /// F-M389 (operator order 02.11.2026): one missing episode of a pack, taken from the subtitle
    /// that is already uploaded for it.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number the buffer does not cover.</param>
    /// <param name="lang">SubDL language code the pack is built for.</param>
    /// <param name="hearingImpaired">HI/SDH variant the pack is built for.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The candidate, or null when the episode cannot join the pack.</returns>
    /// <summary>
    /// F-M659: true when the last <see cref="FillAsync"/> returned null because the
    /// extraction pass itself failed (ffmpeg exit ≠ 0, also after an individual query) —
    /// not because the file does not carry the language. The coordinator writes NO
    /// store marker from it: a run circumstance is no verdict on the content.
    /// </summary>
    public bool LastFillInconclusive { get; private set; }

    public async Task<SeasonPackCoordinator.Candidate?> FillAsync(
        string imdbId, int season, int episode, string lang, bool hearingImpaired, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        LastFillInconclusive = false;

        // F-M444 (operator 04.11.2026, "improvement suggestions 1 to 4"): an episode can sit in the
        // library more than once — a second release of the same episode. Until now FirstOrDefault
        // decided, so a file that failed a gate killed the pack although another file of the SAME
        // episode carried the language too. Every file is tried now, in library order.
        var files = FindSeasonEpisodeItems(imdbId, season, episode)
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.Path))
            .ToList();
        if (files.Count == 0)
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] season pack filler: {Imdb} S{Season}E{Episode} [{Lang}] — the episode is not in the library, it does not join the pack.",
                imdbId, season, episode, SeasonPack.LangTag(lang, hearingImpaired));
            return null;
        }

        for (int index = 0; index < files.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            // F-M1178: die Vorbereitung eines PAARES meldet ihren Verbrauch; welcher Teil ihn macht,
            // sagt sie nicht. Gemessen am 26.12.2026: ein Paar mit 5 Mitgliedern erzeugte 113 MB,
            // waehrend dieselbe Staffel in anderen Sprachen mit 0,2 MB auskam. Deshalb misst ab jetzt
            // JEDE FOLGE ihren eigenen Verbrauch (Detail-Ebene), damit die naechste Messung die Stelle nennt.
            long allocVorFolge = GC.GetTotalAllocatedBytes(false);
            var (member, why) = await FillFromFileAsync(
                files[index], imdbId, season, episode, lang, hearingImpaired, ct).ConfigureAwait(false);
            LogUtil.Detail(
                _logger,
                "[Sub Scribe-Probe] folge {Imdb} S{Season}E{Episode} [{Lang}] — {Mb:0.0} MB allocated, {Ergebnis} (F-M1178)",
                imdbId, season, episode, SeasonPack.LangTag(lang, hearingImpaired),
                (GC.GetTotalAllocatedBytes(false) - allocVorFolge) / 1048576.0,
                member == null ? "kein Mitglied: " + (why ?? "-") : "Mitglied");
            if (member != null)
            {
                if (index > 0)
                {
                    LogUtil.Normal(
                        _logger,
                        "[Sub Scribe] season pack filler: {Imdb} S{Season}E{Episode} [{Lang}] — file {Nth} of {Count} joins the pack, the file(s) before it did not (F-M444).",
                        imdbId, season, episode, SeasonPack.LangTag(lang, hearingImpaired), index + 1, files.Count);
                }

                return member;
            }

            if (index < files.Count - 1)
            {
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack filler: {Imdb} S{Season}E{Episode} [{Lang}] — file {Nth} of {Count} does not qualify ({Reason}), trying the next file of this episode (F-M444).",
                    imdbId, season, episode, SeasonPack.LangTag(lang, hearingImpaired), index + 1, files.Count, why);
            }
        }

        return null;
    }

    /// <summary>
    /// F-M444: one file of an episode, put through the whole filler. Split out of
    /// <see cref="FillAsync"/> so that a second file of the same episode gets a full attempt of its own.
    /// </summary>
    /// <param name="item">Episode item (one file).</param>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number.</param>
    /// <param name="lang">SubDL language code.</param>
    /// <param name="hearingImpaired">HI variant.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The member (or null) and the reason the file was refused.</returns>
    private async Task<(SeasonPackCoordinator.Candidate? Member, string Reason)> FillFromFileAsync(
        BaseItem item, string imdbId, int season, int episode, string lang, bool hearingImpaired, CancellationToken ct)
    {
        string mediaPath = item.Path!;

        // F-M431 (operator order 03.11.2026: "when one language fails and another one is there, also
        // too"): a file may carry more than one track of the same language. Until
        // now only the FIRST one was tried — if it failed (extraction, a quality gate, a lying language
        // tag, text that is only known from a download), the whole pack died although a second track of
        // that language sat in the same file. Every track of the language is tried now, in file order,
        // and the first that passes every gate is the member.
        var fillPositions = FindFillStreams(item, lang, hearingImpaired);
        if (fillPositions.Count == 0)
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] season pack filler: {Imdb} S{Season}E{Episode} [{Lang}] — no embedded text track for this language and variant, it does not join the pack.",
                imdbId, season, episode, SeasonPack.LangTag(lang, hearingImpaired));
            return (null, "no embedded text track for this language and variant");
        }

        string? reason = null;

        // F-M443 (operator 04.11.2026, "improvement suggestions"): a track whose verdict is already in
        // the store is not extracted again. The single path has asked EmbedRejectedReason before doing
        // any work since F-M68; the fill did not, so every run pulled a stream it had already refused
        // out of the container once more.
        string? fillMediaHash = MediaHashFor(mediaPath);
        if (!string.IsNullOrWhiteSpace(fillMediaHash))
        {
            // F-M584: „refused" does not mean „done for all" — a self-echo only blocks the source,
            // the one that has the pair. If another source still demands it, the track is unpacked and the pack
            // can be built.
            var alreadyRefused = fillPositions
                .Where(position => SpurIstGesperrt(fillMediaHash, position, lang, hearingImpaired, isSeries: true, fuerPack: true))
                .ToList();
            if (alreadyRefused.Count > 0)
            {
                fillPositions = fillPositions.Where(position => !alreadyRefused.Contains(position)).ToList();
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack filler: {Imdb} S{Season}E{Episode} [{Lang}] — {Count} track(s) are already refused in the store, not extracted again (F-M443).",
                    imdbId, season, episode, SeasonPack.LangTag(lang, hearingImpaired), alreadyRefused.Count);
            }

            if (fillPositions.Count == 0)
            {
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack filler: {Imdb} S{Season}E{Episode} [{Lang}] — every track of this language is already refused in the store, nothing is extracted (F-M443).",
                    imdbId, season, episode, SeasonPack.LangTag(lang, hearingImpaired));
                return (null, "every track of this language is already refused in the store");
            }
        }

        // F-M441 (operator 04.11.2026, "no persistent store"): the member's text comes out of the
        // file, and it is written to the RUN's working directory — not held in memory for the whole
        // run and not kept past it. Reading every subtitle track of every touched file into one
        // dictionary is what made a run grow into the hundreds of megabytes (prod 04.11.2026: 689
        // files, ~21.000 texts, ~900 MB); a second pack that asks for the same file reads its text
        // back off the disk instead of calling ffmpeg again.
        // F-M441 (addendum 20.11.2026 — defect against the existing requirement: the cache key carried language and variant, so every language unpacked the same episode again):
        // ONE pass per file, not one per language. Until 12.2.0.11 the extracted texts lay under
        // a name with language and variant, so every language unpacked the same episode again —
        // measured on 20.11.2026: 15 s per episode and language, ten episodes = 2:45 per language, with around 20
        // languages almost an hour for one season. Now, on the first touch, ALL
        // dialogue tracks of the file are fetched in one ffmpeg pass and stored independently of the language
        // (`WriteTrack`); every further language reads them from disk.
        var alleSpuren = new List<int>();

        // F-M1021 (concept paper "pack building without file access", stage 1): per position the
        // content signature of the track. That way the text is found again even after a write into the
        // file — size and time then no longer matter.
        var signaturJePosition = new Dictionary<int, string?>();
        try
        {
            // F-M658: the same list as in the single path — without the sidecar files, otherwise
            // every position shifts by the number of .srt files next to the film.
            var spurenDesItems = ContainerSubtitleStreams(item);
            for (int i = 0; i < spurenDesItems.Count; i++)
            {
                signaturJePosition[i] = Api.ExtractedTrackStore.SignatureOf(
                    spurenDesItems[i].Codec, spurenDesItems[i].Title, spurenDesItems[i].IsForced, spurenDesItems[i].IsDefault);
                if (!spurenDesItems[i].IsExternal
                    && Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsDialogueStream(spurenDesItems[i]))
                {
                    alleSpuren.Add(i);
                }
            }
        }
        catch (Exception ex)
        {
            LogUtil.Detail(
                _logger,
                "[Sub Scribe] season pack filler: {File} — stream list for the one-pass extraction unavailable ({Msg}); this language is extracted on its own.",
                Path.GetFileName(mediaPath), ex.Message);
        }

        if (alleSpuren.Count == 0)
        {
            alleSpuren = fillPositions.ToList();
        }

        var cachedTexts = new Dictionary<int, string?>();
        var fehlend = new List<int>();
        // F-M1083: what the member path requests per episode — track list, disk, check.
        long allocMitglied = GC.GetTotalAllocatedBytes(false);

        // F-M803 (28.11.2026): only the tracks of THIS language are looked up. Before, the
        // loop ran over all dialogue tracks of the file, i.e. over 36 to 39 positions, of which exactly
        // one was needed — and that again per language, because every call starts anew here.
        // Measured in the run 05:43 to 06:32: 27,274 read accesses to 2,730 different texts.
        // The bulk pass below still fetches all dialogue tracks at once (F-M441) and stores
        // them, but only when one of the needed ones is missing.
        foreach (int position in fillPositions)
        {
            // F-M784: instead of the run cache (F-M441) now the persistent store — the same track is not
            // fetched through ffmpeg again on the next run. The key carries size, last
            // write time and creation of the container, so a replaced file is a miss.
            if (Api.ExtractedTrackStore.TryGet(
                    _api.ArchiveDiskCache,
                    item.Id.ToString("N", System.Globalization.CultureInfo.InvariantCulture),
                    mediaPath,
                    position,
                    signaturJePosition.TryGetValue(position, out string? signaturDerSpur) ? signaturDerSpur : null,
                    out string? onDisk)
                && !string.IsNullOrWhiteSpace(onDisk))
            {
                cachedTexts[position] = onDisk;
            }
            else
            {
                fehlend.Add(position);
            }
        }

        LogUtil.Detail(
            _logger,
            "[Sub Scribe-Probe] mitglied {Imdb} S{Season}E{Episode} [{Lang}] — streams+platte {Mb:0.0} MB, {Hit} from disk, {Miss} missing (F-M1083)",
            imdbId, season, episode, SeasonPack.LangTag(lang, hearingImpaired),
            (GC.GetTotalAllocatedBytes(false) - allocMitglied) / 1048576.0,
            cachedTexts.Count, fehlend.Count);

        if (fehlend.Count > 0)
        {
            var (extracted, exit) = await FfmpegTools
                .ExtractAllAsync(_ffmpegPath, mediaPath, alleSpuren, _logger, _config, ct)
                .ConfigureAwait(false);

            // F-M659 (operator question 20.11.2026: „Sure that the extraction error is fixed for all ffmpeg
            // calls?"): the exit code was THROWN AWAY here (`var (extracted, _)`).
            // ExtractAllAsync says explicitly that it is the difference between „this track has
            // no text" (0) and „the pass went wrong, follow up individually" (≠0) — the
            // collector made the same verdict out of both and wrote „no pack (extraction failed)" into
            // the store. Now, on ≠0, every empty position is followed up INDIVIDUALLY; only what even then
            // stays empty counts as a finding — and even that is not stored as a content verdict.
            if (exit != 0)
            {
                var leer = extracted.Where(x => string.IsNullOrWhiteSpace(x.Value)).Select(x => x.Key).ToList();
                int nachgefasst = 0;
                foreach (int position in leer)
                {
                    ct.ThrowIfCancellationRequested();
                    var (einzeln, exitEinzeln) = await FfmpegTools
                        .ExtractAllAsync(_ffmpegPath, mediaPath, new[] { position }, _logger, _config, ct)
                        .ConfigureAwait(false);
                    nachgefasst++;
                    if (exitEinzeln == 0)
                    {
                        extracted[position] = einzeln.TryGetValue(position, out string? text) ? text : null;
                    }
                }

                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack filler: {Imdb} S{Season}E{Episode} — the one-pass extraction exited {Exit}; {Count} empty position(s) retried one by one, {Still} still empty. What stays empty here is no verdict about the content (F-M659).",
                    imdbId, season, episode, exit, nachgefasst,
                    extracted.Count(x => string.IsNullOrWhiteSpace(x.Value)));
            }

            foreach (var pair in extracted)
            {
                cachedTexts[pair.Key] = pair.Value;
                if (!string.IsNullOrWhiteSpace(pair.Value))
                {
                    Api.ExtractedTrackStore.Put(
                        _api.ArchiveDiskCache,
                        item.Id.ToString("N", System.Globalization.CultureInfo.InvariantCulture),
                        mediaPath,
                        pair.Key,
                        signaturJePosition.TryGetValue(pair.Key, out string? signaturBeimAblegen) ? signaturBeimAblegen : null,
                        pair.Value);
                }
            }

            if (exit != 0 && extracted.Count > 0 && extracted.Values.All(string.IsNullOrWhiteSpace))
            {
                // The whole pass failed and the individual query saved nothing: that is
                // a circumstance of the run, not a finding about the file. The coordinator may derive no
                // store marker from it (F-M611/F-M659).
                LastFillInconclusive = true;
            }

            LogUtil.Normal(
                _logger,
                "[Sub Scribe] season pack filler: {Imdb} S{Season}E{Episode} — one pass over the file: {Count} text track(s) extracted, kept for every language of this run (F-M441).",
                imdbId, season, episode, extracted.Count(k => !string.IsNullOrWhiteSpace(k.Value)));
        }

        foreach (int position in fillPositions)
        {
            if (!cachedTexts.ContainsKey(position))
            {
                cachedTexts[position] = null;
            }
        }

        long allocVorPruefung = GC.GetTotalAllocatedBytes(false);
        for (int attempt = 0; attempt < fillPositions.Count; attempt++)
        {
            int subPos = fillPositions[attempt];
            var member = FillFromPosition(
                item, mediaPath, cachedTexts, subPos, imdbId, season, episode, lang, hearingImpaired, out reason);
            if (member != null)
            {
                LogUtil.Detail(
                    _logger,
                    "[Sub Scribe-Probe] mitglied {Imdb} S{Season}E{Episode} [{Lang}] — prüfung {Mb:0.0} MB, track {Nth}/{Count} (F-M1083)",
                    imdbId, season, episode, SeasonPack.LangTag(lang, hearingImpaired),
                    (GC.GetTotalAllocatedBytes(false) - allocVorPruefung) / 1048576.0,
                    attempt + 1, fillPositions.Count);
                if (attempt > 0)
                {
                    LogUtil.Normal(
                        _logger,
                        "[Sub Scribe] season pack filler: {Imdb} S{Season}E{Episode} [{Lang}] — track {Nth} of {Count} joins the pack, the tracks before it did not (F-M431).",
                        imdbId, season, episode, SeasonPack.LangTag(lang, hearingImpaired), attempt + 1, fillPositions.Count);
                }

                return (member, string.Empty);
            }

            if (attempt < fillPositions.Count - 1)
            {
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack filler: {Imdb} S{Season}E{Episode} [{Lang}] — track {Nth} of {Count} does not qualify ({Reason}), trying the next track of this language (F-M431).",
                    imdbId, season, episode, SeasonPack.LangTag(lang, hearingImpaired), attempt + 1, fillPositions.Count, reason);
            }
        }

        LogUtil.Normal(
            _logger,
            "[Sub Scribe] season pack filler: {Imdb} S{Season}E{Episode} [{Lang}] — none of the {Count} track(s) of this language qualifies ({Reason}), it does not join the pack.",
            imdbId, season, episode, SeasonPack.LangTag(lang, hearingImpaired), fillPositions.Count, reason);
        return (null, reason);
    }

    /// <summary>
    /// F-M431: one attempt — the text of a single track, put through every gate the pack demands.
    /// </summary>
    /// <param name="item">Episode item.</param>
    /// <param name="mediaPath">Path of the media file.</param>
    /// <param name="cachedTexts">Extracted texts of the file, by stream position.</param>
    /// <param name="subPos">Stream position of this attempt.</param>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number.</param>
    /// <param name="lang">SubDL language code.</param>
    /// <param name="hearingImpaired">HI variant.</param>
    /// <param name="reason">Why this track was refused, for the run log.</param>
    /// <returns>The member, or null with <paramref name="reason"/> set.</returns>
    private SeasonPackCoordinator.Candidate? FillFromPosition(
        BaseItem item, string mediaPath, Dictionary<int, string?> cachedTexts, int subPos,
        string imdbId, int season, int episode, string lang, bool hearingImpaired, out string reason)
    {
        reason = string.Empty;
        cachedTexts.TryGetValue(subPos, out string? extracted);
        if (string.IsNullOrWhiteSpace(extracted))
        {
            reason = "extraction failed";
            return null;
        }

        // F-M185: the same canonical form the single path uploads and hashes — a filler that skipped
        // this would hash its own bytes and prove nothing about the one that went up.
        long a0 = GC.GetTotalAllocatedBytes(false);
        string srt = ContentHashRegistry.NormalizeSrt(extracted);

        long runtimeMs = (item.RunTimeTicks ?? 0) / 10_000;
        string? gate = GateReject(srt, lang, runtimeMs, out string? correctedLang);
        long a1 = GC.GetTotalAllocatedBytes(false);
        LogUtil.Detail(
            _logger,
            "[Sub Scribe-Probe] prüfschritt {Imdb} S{Season}E{Episode} [{Lang}] — normalize+gate {Mb:0.0} MB (F-M1084)",
            imdbId, season, episode, SeasonPack.LangTag(lang, hearingImpaired), (a1 - a0) / 1048576.0);
        if (gate != null)
        {
            reason = "quality gate: " + gate;
            return null;
        }

        // F-M375 on the fill path: the single upload corrects a lying tag and sends the text under the
        // detected language. A pack is ONE language, so here a correction is a refusal — the episode
        // would have to go up under a language this container cannot claim.
        if (correctedLang != null && !string.Equals(correctedLang, lang, StringComparison.OrdinalIgnoreCase))
        {
            reason = "the text speaks " + correctedLang;
            return null;
        }

        // F-M395 (operator order 02.11.2026): filler must be text this account UPLOADED — a subtitle
        // that is only known because it was DOWNLOADED must never be packed back up. Packing a
        // download would put onto SubDL what is already there, under our name, as a new container.
        // So the proof is the row of THIS track: uploaded, not merely "content known" (which counts a
        // download and a reject just the same).
        string contentHash = ContentHashRegistry.ComputeHash(srt);
        // F-M410 (operator order 02.11.2026): one hash look per file. The proof and the candidate
        // both asked MediaHashFor and each call wrote its own oshash line — two lines per file for
        // one answer.
        string? proofMediaHash = MediaHashFor(mediaPath);
        var uploadedRow = string.IsNullOrWhiteSpace(proofMediaHash)
            ? null
            : Registry.GetEmbeds(proofMediaHash).FirstOrDefault(r => r.SubPos == subPos && r.Status == SubtitleStatus.Uploaded);
        long a2 = GC.GetTotalAllocatedBytes(false);
        LogUtil.Detail(
            _logger,
            "[Sub Scribe-Probe] prüfschritt {Imdb} S{Season}E{Episode} [{Lang}] — hash+nachweis {Mb:0.0} MB (F-M1084)",
            imdbId, season, episode, SeasonPack.LangTag(lang, hearingImpaired), (a2 - a1) / 1048576.0);

        // F-M429 (operator order 03.11.2026): "Pack building first, then single uploads"): the pack runs BEFORE
        // the single uploads, so for a new episode it is the FIRST publication of this text. The old proof
        // ("the row must say uploaded") would forbid exactly that and no arrival could ever pack.
        // F-M1182: the protection F-M395 no longer decides here. Whether a pack can go up is judged at
        // the level of PACK and LANGUAGE: the filler hands back a member per track, and only when no
        // track of that language yields a usable text does the language verdict fall.
        if (uploadedRow == null)
        {
            // F-M1182 (Betreiber 26.12.2026: "Nicht die Spur muss refused sein sondern das Pack mit
            // der Sprache"): ein Urteil ueber EINE Spur ist kein Urteil ueber das Pack.
            //
            // Der Füller fragte bis 12.4.3.70, ob diese Spur (Medien-Hash und Position) als
            // heruntergeladen oder abgelehnt vermerkt ist, und liess sie dann draussen. Gemessen am
            // 26.12.2026: 514 von 539 Sprachversuchen endeten so — an einer Ablehnung, die eine
            // EINZELNE hochgeladene Datei betraf. Ein Pack ist aber ein eigener Container mit der
            // ganzen Staffel; ob ihn SubDL annimmt, sagt die Ablehnung eines Singles nicht.
            //
            // Entschieden wird deshalb nur noch auf der Ebene Pack und Sprache: trägt keine Spur
            // dieser Sprache einen brauchbaren Text, faellt das Sprach-Urteil (Aufrufer), und nur das
            // wird gespeichert. Eine eingebettete Spur ist ohnehin nie ein Download — sie liegt im
            // Film, sie wurde nicht geholt (Betreiber, wörtlich: "Kein embedded subtitle kommt aus
            // einem download").
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] season pack filler: {Imdb} S{Season}E{Episode} [{Lang}] — first publication: the pack carries this text up, no single went up before it (F-M429).",
                imdbId, season, episode, SeasonPack.LangTag(lang, hearingImpaired));
        }

        string? mediaHash = proofMediaHash;
        if (string.IsNullOrWhiteSpace(mediaHash))
        {
            reason = "no media hash for the file";
            return null;
        }

        var (width, height, codec) = GetVideoFacts(item);
        // F-M391: the id of the single upload this member replaces travels with the candidate, so the
        // coordinator can delete it BEFORE the pack goes up. Empty means "no single to remove" — the
        // row may be a download, or an upload whose answer carried no id.
        // F-M670: the identifier stood in TWO fields (`SubdlId` at the row and `SubdlUploadId`); the
        // column is gone, `UploadId` at the track mark of the matrix is the only place — and the one
        // that `UploadIdFor` already read anyway.
        string? absorbed = Api.Endpoints.Provenance.Provider(MainSearchKey) is { } hauptQuelle
            ? Registry.UploadIdFor(proofMediaHash, lang, hearingImpaired, hauptQuelle)
            : null;
        return PackCandidate(
            item, mediaHash, imdbId, TmdbOfEpisode(item), season, episode, lang, hearingImpaired,
            forced: false, subPos, srt, mediaPath, GetFramerateCode(item), width, height, codec,
            absorbedSingleId: absorbed);
    }

    /// <summary>
    /// F-M389: the episode item of a season, as the library holds it. The season is entered through
    /// an item this run already worked (its season folder lists the siblings); the run's own
    /// collection is the fallback when no such anchor exists or the folder cannot be read.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number.</param>
    /// <returns>The episode item, or null.</returns>
    private BaseItem? FindSeasonEpisode(string imdbId, int season, int episode)
        => SeasonItems(imdbId, season).FirstOrDefault(c => IsSeasonEpisode(c, imdbId, season, episode));

    /// <summary>
    /// F-M444: every file of one episode, in library order — an episode may exist twice (a second
    /// release), and the first file is no longer the only one that gets a chance.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number.</param>
    /// <returns>The items that carry this episode.</returns>
    private List<BaseItem> FindSeasonEpisodeItems(string imdbId, int season, int episode)
        => SeasonItems(imdbId, season)
            .Where(candidate => IsSeasonEpisode(candidate, imdbId, season, episode))
            .ToList();

    /// <summary>
    /// F-M442 (operator 04.11.2026, "improvement suggestions"): the source facts of an aired episode,
    /// read WITHOUT extracting anything. Quality comes from the path and the file name, the frame rate
    /// from the stream list — both were checked only after every member had been pulled out of its
    /// container, which cost ten extractions for the mixed-source season measured on 04.11.2026.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number.</param>
    /// <returns>Quality and frame rate, null where the library cannot answer.</returns>
    public (string? Quality, string? Framerate, string? ReleaseGroup) SourceFacts(string imdbId, int season, int episode)
    {
        foreach (var item in FindSeasonEpisodeItems(imdbId, season, episode))
        {
            string? path = item.Path;
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            string loosePath = Path.GetFileNameWithoutExtension(path);
            return (SourceQuality.Detect(loosePath, path), GetFramerateCode(item), SeasonPack.ReleaseGroup(loosePath));
        }

        return (null, null, null);
    }

    /// <summary>
    /// F-M433: the language pairs the FILES of a season carry, read from the stream lists (no extraction).
    /// <para>
    /// The store can only name languages it has seen; a season that is about to be uploaded for the first
    /// time names none. This is the other witness, and the pack plan is allowed to start from it.
    /// </para>
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <returns>The pairs found in the files of that season.</returns>
    public IReadOnlyCollection<(string Language, bool HearingImpaired)> FileLanguages(string imdbId, int season)
    {
        var pairs = new HashSet<(string Language, bool HearingImpaired)>();
        foreach (var item in SeasonItems(imdbId, season))
        {
            if (item is not Episode episode
                || (episode.ParentIndexNumber ?? -1) != season
                || string.IsNullOrWhiteSpace(episode.Path))
            {
                continue;
            }

            string? seriesImdb = null;
            // F-M433: same reason as FileCarriesLanguage — the ids come from ResolveIdsRaw.
            var (fileImdb, _, fileSeason, fileNumber, fileIsSeries) = ResolveIdsRaw(item);
            if (!fileIsSeries
                || fileNumber < 1
                || fileSeason != season
                || !string.Equals(fileImdb, imdbId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // F-M789: the same trap as F-M468. The pack phase reads the season as folder children, and
            // such an item does not carry its tracks at the object — the own list is empty, and the
            // season delivered not a single language. Hence ask by identifier; the object list remains
            // the fallback in ContainerSubtitleStreams.
            IReadOnlyList<MediaStream> streams = ContainerSubtitleStreams(episode);
            if (streams.Count == 0)
            {
                continue;
            }

            foreach (var stream in streams)
            {
                if (stream.Type != MediaStreamType.Subtitle
                    || stream.IsExternal
                    || !Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsDialogueStream(stream))
                {
                    continue;
                }

                // F-M789: the plan speaks ISO (F-M557). The two-letter spelling of the source belongs
                // at the API boundary; here it stood in the plan and made every pair incomparable.
                string? code = LanguageMapper.Canonical(stream.Language);
                if (!string.IsNullOrWhiteSpace(code))
                {
                    pairs.Add((code!, Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsHearingImpairedStream(stream)));
                }
            }
        }

        return pairs;
    }

    /// <summary>
    /// F-M433: the episodes of a season, cached per season folder.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <returns>The candidate items of that season.</returns>
    /// <summary>
    /// F-M1047: fetches the objects for identifiers when a phase needs them. The library does not keep the
    /// episodes in memory permanently; one call materialises exactly the objects of the requested
    /// season and releases them again with the return value.
    /// </summary>
    /// <param name="ids">The identifiers, in the order of the library walk.</param>
    /// <returns>The objects found; an identifier without an object drops out.</returns>
    private List<BaseItem> ResolveItems(IReadOnlyList<Guid> ids)
    {
        var items = new List<BaseItem>(ids.Count);
        foreach (var id in ids)
        {
            var item = _libraryManager.GetItemById(id);
            if (item != null)
            {
                items.Add(item);
            }
        }

        return items;
    }

    private List<BaseItem> SeasonItems(string imdbId, int season)
    {
        var key = (imdbId, season);
        if (!_seasonEpisodeIds.TryGetValue(key, out var ids))
        {
            var episodes = new List<BaseItem>();
            if (_seasonAnchors.TryGetValue(key, out var anchor) && anchor.GetParent() is Folder seasonFolder)
            {
                try
                {
                    episodes.AddRange(seasonFolder.GetChildren(null, false));
                }
                catch (Exception ex)
                {
                    // A season folder that cannot be read costs the pack, never the run.
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe] season pack filler: reading the season folder of {Imdb} S{Season} failed ({Msg}) — falling back to the library.",
                        imdbId, season, ex.Message);
                }
            }

            if (episodes.Count == 0)
            {
                episodes.AddRange(CollectItems(_config.SelectedLibraries));
            }

            // F-M1047: only the identifiers are kept; the objects of this one season drop
            // away again afterwards.
            ids = episodes.Select(x => x.Id).ToList();
            _seasonEpisodeIds[key] = ids;
        }

        return ResolveItems(ids);
    }

    /// <summary>
    /// F-M389: does this library item stand for the episode the pack needs? Series id, season and
    /// episode number all have to agree — the filler may only ever use the episode it was asked for.
    /// </summary>
    /// <param name="candidate">Library item.</param>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number.</param>
    /// <returns>True when the item is that episode.</returns>
    private static bool IsSeasonEpisode(BaseItem candidate, string imdbId, int season, int episode)
    {
        if (candidate is not Episode ep
            || (ep.IndexNumber ?? -1) != episode
            || (ep.ParentIndexNumber ?? -1) != season)
        {
            return false;
        }

        string? seriesImdb = null;
        ep.Series?.ProviderIds?.TryGetValue("Imdb", out seriesImdb);
        return string.Equals(seriesImdb, imdbId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// F-M389: the ffmpeg position of the embedded track that carries this language and variant.
    /// <para>
    /// The position is taken against the UNFILTERED subtitle list, exactly as the item loop does it —
    /// ffmpeg's <c>0:s:N</c> counts bitmap and forced tracks too, and searching a filtered list maps
    /// onto the wrong stream.
    /// </para>
    /// </summary>
    /// <param name="item">Episode item.</param>
    /// <param name="lang">SubDL language code.</param>
    /// <param name="hearingImpaired">HI/SDH variant.</param>
    /// <returns>The stream position, or -1 when the file carries no such track.</returns>
    /// <summary>
    /// F-M658 (finding 20.11.2026): the sub-tracks ffmpeg sees in the container — without the
    /// lateral .srt files. ffmpeg's `0:s:N` counts EXCLUSIVELY tracks in the container; Jellyfin's
    /// track list also carries external subtitles (`IsExternal`). Whoever builds the position via the
    /// unfiltered list is off by the number of sidecar files: ffmpeg then gets
    /// `-map 0:s:2` on a file with two subtitle tracks, answers
    /// „Stream map '' matches no streams." and exits with 234 — the extraction counts as failed,
    /// although the track lies in the container (Sample Show S02E02 with two .de SRTs next to it).
    /// The single path has always filtered (UploadPipeline, `allSubs`), the collector did not.
    /// </summary>
    /// <param name="item">Episode item.</param>
    /// <returns>The subtitle streams inside the container, in container order.</returns>
    /// <summary>
    /// F-M789: two language specifications are the same language when their ISO form is the same. The client
    /// delivers <c>eng</c>, the store carries <c>ENG</c>, the source speaks <c>en</c> — what is compared is
    /// only the ISO form, the source code stays at the API boundary.
    /// <para>
    /// Deliberately strict: a track without a language specification is NO match. The existing
    /// <see cref="SameLanguage"/> (F-M414) lets empty specifications through, because it compares a source with us;
    /// here that would count every unnamed track as every language.
    /// </para>
    /// </summary>
    /// <param name="left">One spelling.</param>
    /// <param name="right">The other spelling.</param>
    /// <returns>True when both name the same language.</returns>
    private static bool SameLanguageIso(string? left, string? right)
    {
        string? a = LanguageMapper.Canonical(left);
        string? b = LanguageMapper.Canonical(right);
        return a != null && b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private List<MediaStream> ContainerSubtitleStreams(BaseItem item)
    {
        var streams = _mediaSourceManager.GetMediaStreams(item.Id) ?? item.GetMediaStreams();
        return streams?
            .Where(s => s.Type == MediaStreamType.Subtitle && !s.IsExternal)
            .ToList() ?? new List<MediaStream>();
    }

    private List<int> FindFillStreams(BaseItem item, string lang, bool hearingImpaired)
    {
        var positions = new List<int>();
        List<MediaStream> allSubs;
        try
        {
            // F-M431: enumerated exactly the way the extraction reads the file — every subtitle stream of
            // the item, external ones included — so a position means the same thing in both places.
            // F-M468 (measured 11.11.2026 on VisionQuest tt23112594): asked by ID, not on the object. The
            // pack phase reads a season as folder children, and such an item carries no media sources —
            // its own stream list is empty, so every language answered "the file does not carry it"
            // although the files carry 25. Every other place in this pipeline asks the media source
            // manager by id; the object is only the fallback for a source manager that has nothing.
            // F-M658: ONLY the tracks in the container — ffmpeg does not count the sidecar files next to it.
            allSubs = ContainerSubtitleStreams(item);
        }
        catch (Exception ex)
        {
            LogUtil.PerItem(_config.LogMode, _logger,
                "[Sub Scribe] season pack filler: stream list of {File} unavailable ({Msg}).",
                Path.GetFileName(item.Path ?? item.Name), ex.Message);
            return positions;
        }

        for (int i = 0; i < allSubs.Count; i++)
        {
            var stream = allSubs[i];
            if (stream.IsExternal
                || !Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsDialogueStream(stream)
                || Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsHearingImpairedStream(stream) != hearingImpaired
                || !SameLanguageIso(stream.Language, lang))
            {
                continue;
            }

            positions.Add(i);
        }

        return positions;
    }

    /// <summary>
    /// F-M389: the series TMDB id of an episode, read the way the run reads it (F-M9/F-M28) — from the
    /// SERIES, never from the episode.
    /// </summary>
    /// <param name="item">Media item.</param>
    /// <returns>The series TMDB id, or null.</returns>
    private static string? TmdbOfEpisode(BaseItem item)
    {
        string? tmdb = null;
        (item as Episode)?.Series?.ProviderIds?.TryGetValue("Tmdb", out tmdb);
        return string.IsNullOrWhiteSpace(tmdb) ? null : tmdb;
    }

    /// <summary>
    /// F-M389: which episodes of which season the queue hands this run — the input both pack plans
    /// read. A queued item is one this run will work (the queue filter of F-M111 applies).
    /// </summary>
    /// <param name="items">The run's items.</param>
    /// <returns>Episode numbers per (series, season).</returns>

    private Dictionary<(string ImdbId, int Season), List<int>> QueuedEpisodes(IReadOnlyList<BaseItem> items)
    {
        var queued = new Dictionary<(string ImdbId, int Season), List<int>>();
        foreach (var item in items)
        {
            if (QueueFilter != null && !QueueFilter.Contains(item.Id.ToString()))
            {
                continue;
            }

            var (imdb, _, season, episode, isSeries) = ResolveIdsRaw(item);
            if (!isSeries || string.IsNullOrWhiteSpace(imdb) || season < 1 || episode < 1)
            {
                continue;
            }

            var key = (imdb!, season);
            if (!queued.TryGetValue(key, out var numbers))
            {
                numbers = new List<int>();
                queued[key] = numbers;
            }

            if (!numbers.Contains(episode))
            {
                numbers.Add(episode);
            }
        }

        return queued;
    }

    /// <summary>
    /// F-M420 (operator order 02.11.2026): the seasons a pack may be closed for at the END of a run —
    /// every episode is up, so a container is what is left to do.
    /// <para>
    /// Asked AFTER the item loop on purpose: at that point this run's own single uploads are in the
    /// store, which is exactly what makes a season packable ("single upload first, then season pack").
    /// Asked before the loop instead, a season whose episodes went up minutes earlier looked unpackable
    /// and waited a whole cycle for its container.
    /// </para>
    /// <para>
    /// The language is not invented: it is the one every episode of the season carries an UPLOADED
    /// row for, read from the registry per file. A season that is already a pack is left alone — its
    /// rows then carry the pack id — because sending the same container again every run is not a
    /// pack, it is a loop.
    /// </para>
    /// </summary>
    /// <param name="complete">Complete seasons with their aired episode set.</param>
    /// <returns>One entry per (season, language, variant) a pack may be attempted for.</returns>
    /// <summary>
    /// F-M429: the language/variant pairs a pack can be built from — the embedded dialogue tracks of the
    /// file. Used because the pack runs before the singles now: a new episode has no store row when the
    /// plan is made, but its file already states every language it can deliver.
    /// </summary>
    /// <param name="episode">Episode item.</param>
    /// <param name="mediaHash">Media hash, for the store fallback.</param>
    /// <returns>The pairs the file offers.</returns>
    private HashSet<(string Lang, bool Hi)> PackPairsOf(BaseItem episode, string? mediaHash, string imdbId, int season)
    {
        var pairs = new HashSet<(string Lang, bool Hi)>();
        try
        {
            var streams = _mediaSourceManager.GetMediaStreams(episode.Id)
                ?.Where(s => s.Type == MediaStreamType.Subtitle && !s.IsExternal)
                .ToList();
            if (streams != null)
            {
                foreach (var stream in streams)
                {
                    if (!Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsDialogueStream(stream))
                    {
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(stream.Language))
                    {
                        continue;
                    }

                    // F-M789: ISO, as the store carries it — not the source code.
                    string? mapped = LanguageMapper.Canonical(stream.Language);
                    if (string.IsNullOrWhiteSpace(mapped))
                    {
                        continue;
                    }

                    pairs.Add((
                        mapped,
                        Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsHearingImpairedStream(stream)));
                }
            }
        }
        catch (Exception ex)
        {
            LogUtil.PerItem(_config.LogMode, _logger,
                "[Sub Scribe] season pack plan: the stream list of {File} is unavailable ({Msg}) — falling back to the store for its languages.",
                Path.GetFileName(episode.Path ?? episode.Name), ex.Message);
        }

        if (pairs.Count > 0)
        {
            return pairs;
        }

        foreach (var row in Registry.GetEmbeds(mediaHash))
        {
            if (row.Status != SubtitleStatus.Uploaded || row.Forced == true)
            {
                continue;
            }

            pairs.Add((row.Language, row.HearingImpaired ?? false));
        }

        // F-M977 (operator rule 11.12.2026: "It is enough when something stands in the field as a receipt —
        // empty: not uploaded, something/id: uploaded"): The store is asked via the SEQUENCE,
        // not via the media hash. The receipt stands in the `sidecar` row under the hash of the
        // SUBTITLE FILE; GetEmbeds(mediaHash) looks for it under the hash of the MKV and never finds it.
        // Measured 11.12.2026 on jf-test: ten episodes with Status=uploaded, Language=DEU, and the
        // plan reported "Episodes with no uploaded row at all: 1,2,...,10".
        foreach (var row in Registry.UploadedPairsOfEpisode(imdbId, season, episode.IndexNumber ?? 0))
        {
            pairs.Add(row);
        }

        return pairs;
    }

    /// <summary>
    /// F-M643: the same season question, but for ONE source — with its own run cache. Since
    /// tvsubtitles.net also builds packs, the unfiltered answer is wrong: it also names pairs
    /// that are packed only at the other source. The query per pair stays off (F-M571), only the
    /// cache is a second one.
    /// </summary>
    /// <param name="imdbId">Series.</param>
    /// <param name="season">Season.</param>
    /// <param name="source">The source whose packs are asked for.</param>
    /// <returns>The packed (language, HI) pairs of this source.</returns>
    private HashSet<(string Language, bool HearingImpaired)> PacksOfSource(string imdbId, int season, string source)
    {
        var key = (imdbId, season, source);
        if (!_packsInSeasonSource.TryGetValue(key, out var gepackt))
        {
            if (!_allePacksSource.TryGetValue(source, out var alle))
            {
                alle = Registry.PacksBySeason(source);
                _allePacksSource[source] = alle;
            }

            gepackt = alle.TryGetValue((imdbId, season), out var vorhanden)
                ? vorhanden
                : new HashSet<(string Language, bool HearingImpaired)>();
            _packsInSeasonSource[key] = gepackt;
        }

        return gepackt;
    }

    /// <summary>
    /// F-M648: the short name of a source for the one line per pair („subdl" / „tvst") — the
    /// key in the store remains the full name.
    /// </summary>
    /// <param name="source">The source key.</param>
    /// <returns>Short form.</returns>
    private string PackSourceName(string source)
        => _sources.ByKey(source)?.Capabilities.Short ?? source;

    private List<(string ImdbId, int Season, string Lang, bool Hi)> PlanPacksFromStore(
        IReadOnlyDictionary<(string ImdbId, int Season), IReadOnlyList<int>> complete,
        IReadOnlyList<string>? sources = null)
    {
        var planned = new List<(string ImdbId, int Season, string Lang, bool Hi)>();

        // F-M647: the planning asks for ALL sources of the slot. A pair only has nothing more to do
        // when EVERY one of them has the container — otherwise the container of the second source falls out
        // of the planning only because SubDL already carries it (and vice versa).
        IReadOnlyList<string> quellen = sources is { Count: > 0 } ? sources : new[] { PackEntity.SubdlSource };

        foreach (var entry in complete)
        {
            if (!_completeSeasonItemIds.TryGetValue(entry.Key, out var allEpisodeIds) || allEpisodeIds.Count == 0)
            {
                continue;
            }

            // F-M680: the arrival-scoped cut fell with F-M424 — a pack is only ever built by a full,
            // refetch or manual run, and that run sees the whole season. The scope therefore comes from
            // the library alone; the extra parameter had no caller left.
            var episodes = ResolveItems(allEpisodeIds);

            var seen = new Dictionary<(string Lang, bool Hi), int>();

            // F-M1175: the pairs of the whole season come from the census — one written finding per
            // episode instead of a live stream question per file. Right after arrival Jellyfin has not
            // looked into the files yet, and its empty answer was taken for "no language" (measured
            // 25.12.2026: tt32375763 was planned with 2 pairs while the files carry 36 languages).
            var steckbriefDerStaffel = SeasonCensus(
                entry.Key.Item1,
                entry.Key.Item2,
                episodes.Select(e => e.IndexNumber ?? 0).Where(n => n > 0));
            // F-M422 (operator doubt 02.11.2026: "it cannot really be that so little gets through
            // the reliability check"): the refusal below names which pair came closest and
            // which episodes it lacks. Without that the line was a verdict with no evidence, and the
            // difference between "one episode missing", "HI flag split" and "hash changed" was invisible.
            var pairEpisodes = new Dictionary<(string Lang, bool Hi), SortedSet<int>>();
            var episodesWithAnyRow = new SortedSet<int>();
            foreach (var episode in episodes)
            {
                string? path = episode.Path;
                string? mediaHash;
                try
                {
                    mediaHash = string.IsNullOrWhiteSpace(path) ? null : MediaHashFor(path);
                }
                catch (Exception ex)
                {
                    // A file that cannot be hashed contributes no language — the season is not planned.
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe] season pack plan: {File} could not be hashed ({Msg}) — no fill-only pack for {Imdb} S{Season}.",
                        Path.GetFileName(path ?? episode.Name), ex.Message, entry.Key.Item1, entry.Key.Item2);
                    continue;
                }
                // F-M429 (operator order 03.11.2026): the pack is now planned BEFORE the singles, so the
                // store says nothing about this run's episodes yet. What a pack can carry is what the
                // FILE carries: its embedded dialogue tracks. The store rows stay the fallback for the
                // case where the stream list cannot be read.
                var pairs = episode.IndexNumber is int folgenNummer
                            && steckbriefDerStaffel.TryGetValue(folgenNummer, out var ausSteckbrief)
                    ? ausSteckbrief
                    : PackPairsOf(episode, mediaHash, entry.Key.Item1, entry.Key.Item2);

                // Counted per EPISODE, not per row: a file may carry two tracks of the same language,
                // and the question is whether every episode has one, not how many.
                foreach (var pair in pairs)
                {
                    seen[pair] = seen.GetValueOrDefault(pair) + 1;

                    int number = episode.IndexNumber ?? 0;
                    if (!pairEpisodes.TryGetValue(pair, out var have))
                    {
                        have = new SortedSet<int>();
                        pairEpisodes[pair] = have;
                    }

                    if (number > 0)
                    {
                        have.Add(number);
                        episodesWithAnyRow.Add(number);
                    }
                }

            }

            foreach (var pair in seen.Where(p => p.Value == episodes.Count))
            {
                // F-M399 (operator doubt 02.11.2026, confirmed): the packs row is the ONLY proof. The
                // second proof this used to accept — "every episode carries a SubdlId" — was wrong: a
                // single upload writes its own id there too, so a season whose episodes all went up
                // alone looked "already packed" and was never packed at all. 98 seasons were reported
                // as inside a pack that never existed.
                // F-M571: the same season question as in the collector, no second query per pair.
                // F-M643: the question applies to ONE source — a tvst pack does not make the SubDL pack
                // superfluous and vice versa.
                // F-M647: therefore it is asked for EVERY source of the slot, and only when all of them
                // carry it does the pair fall out of the planning.
                var schonGepackt = new List<string>();
                foreach (string quelle in quellen)
                {
                    var gepacktHier = quelle == PackEntity.SubdlSource
                        ? PacksOf(entry.Key.Item1, entry.Key.Item2)
                        : PacksOfSource(entry.Key.Item1, entry.Key.Item2, quelle);
                    if (gepacktHier.Contains((
                            Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical(pair.Key.Lang)
                                ?? (pair.Key.Lang ?? string.Empty).ToUpperInvariant(),
                            pair.Key.Hi)))
                    {
                        schonGepackt.Add(PackSourceName(quelle));
                    }
                }

                if (schonGepackt.Count == quellen.Count)
                {
                    LogUtil.PerItem(
                        _config.LogMode,
                        _logger,
                        "[Sub Scribe] season pack plan: {Imdb} S{Season} [{Lang}] — already inside a pack at {Sources}, nothing is re-sent (F-M647).",
                        entry.Key.Item1, entry.Key.Item2, SeasonPack.LangTag(pair.Key.Lang, pair.Key.Hi),
                        string.Join(" and ", schonGepackt));
                    continue;
                }

                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack closing: {Imdb} S{Season} [{Lang}] — every episode is uploaded, the container is built from the store.",
                    entry.Key.Item1, entry.Key.Item2, SeasonPack.LangTag(pair.Key.Lang, pair.Key.Hi));
                planned.Add((entry.Key.Item1, entry.Key.Item2, pair.Key.Lang, pair.Key.Hi));
            }

            if (!seen.Any(p => p.Value == episodes.Count))
            {
                // F-M422: the verdict now carries its evidence — which language came closest, how far it
                // got, and which episodes it is missing. A season whose episodes have no row at all is
                // named separately: that is a hash/orphan problem, not a coverage problem.
                var closest = seen
                    .OrderByDescending(p => p.Value)
                    .ThenBy(p => p.Key.Lang, StringComparer.Ordinal)
                    .Take(3)
                    .Select(p =>
                    {
                        var have = pairEpisodes.TryGetValue(p.Key, out var set) ? set : new SortedSet<int>();
                        var missing = episodes
                            .Select(e => e.IndexNumber ?? 0)
                            .Where(n => n > 0 && !have.Contains(n))
                            .OrderBy(n => n)
                            .ToList();
                        return $"[{p.Key.Lang}{(p.Key.Hi ? "/SDH" : string.Empty)}] {p.Value}/{episodes.Count}, missing {string.Join(",", missing)}";
                    })
                    .ToList();

                var withoutRow = episodes
                    .Select(e => e.IndexNumber ?? 0)
                    .Where(n => n > 0 && !episodesWithAnyRow.Contains(n))
                    .OrderBy(n => n)
                    .ToList();

                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] season pack plan: {Imdb} S{Season} — no language is uploaded for every episode, no pack is built. Closest: {Closest}. Episodes with no uploaded row at all: {WithoutRow}.",
                    entry.Key.Item1, entry.Key.Item2,
                    closest.Count == 0 ? "none" : string.Join(" | ", closest),
                    withoutRow.Count == 0 ? "none" : string.Join(",", withoutRow));
            }
        }

        return planned;
    }

    /// <summary>
    /// F-M373: which complete seasons can still become a pack in THIS run — only those whose queued
    /// episodes are exactly the season that aired. A season that is only partly queued is already
    /// partly up, so it is worked as singles right away rather than buffered to the end of the run.
    /// </summary>
    /// <param name="complete">Complete seasons with their aired episode set.</param>
    /// <param name="items">The run's items, before the loop.</param>
    /// <returns>The seasons that may still form a pack.</returns>
    private ISet<(string ImdbId, int Season)> PlanSeasons(
        IReadOnlyDictionary<(string ImdbId, int Season), IReadOnlyList<int>> complete,
        IReadOnlyList<BaseItem> items)
    {
        var queued = QueuedEpisodes(items);

        var packable = new HashSet<(string ImdbId, int Season)>();
        foreach (var entry in complete)
        {
            queued.TryGetValue(entry.Key, out var numbers);
            var have = numbers ?? new List<int>();

            // F-M394 (operator order 02.11.2026): every season that is complete ON DISK is packable, no
            // matter how much of it this run happens to have queued. The old rule — pack only when ALL
            // episodes are queued, and fall back to singles otherwise — left a dead zone: a season with
            // 7 of 8 queued was neither packed nor filled, and the queue drained into single uploads.
            // What is queued goes into the buffer, what is missing is filled from what is already
            // uploaded; the coordinator decides in one place whether the pack can go up or not.
            packable.Add(entry.Key);
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] season pack plan: {Imdb} S{Season} — {Have} of {Count} episode(s) queued, the rest is filled from what is already uploaded.",
                entry.Key.Item1, entry.Key.Item2, have.Count, entry.Value.Count);
        }

        return packable;
    }

    /// <summary>
    /// F-M373: works the packable seasons first and consecutively, so a season closes in one go and
    /// no buffer outlives it. Everything else keeps the order the queue gave it.
    /// </summary>
    /// <param name="items">The run's items.</param>
    /// <param name="packable">Seasons that may form a pack.</param>
    /// <returns>The items in working order.</returns>
    private List<BaseItem> OrderForClosure(
        List<BaseItem> items, ISet<(string ImdbId, int Season)> packable)
    {
        var run = new List<SeasonPack.RunItem>(items.Count);
        foreach (var item in items)
        {
            var (imdb, _, season, episode, isSeries) = ResolveIdsRaw(item);
            run.Add(new SeasonPack.RunItem(item.Id.ToString(), isSeries ? imdb : null, season, episode));
        }

        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = SeasonPack.ClosureOrder(run, packable);
        for (int i = 0; i < order.Count; i++)
        {
            rank[order[i]] = i;
        }

        // Stable: items outside the plan keep their relative order behind the planned seasons.
        return items
            .OrderBy(i => rank.TryGetValue(i.Id.ToString(), out var r) ? r : int.MaxValue)
            .ToList();
    }

    /// <summary>
    /// F-M467 (measured 11.11.2026 on VisionQuest tt23112594): the IDS OF THE SERIES, and the series is
    /// resolved even when the episode does not carry it. <c>Episode.Series</c> is a convenience that is
    /// NULL for items read as children of a season folder — which is exactly how the pack phase reads a
    /// season it did not work this run. Every per-FILE language check then compared against a null id,
    /// answered "no" for every language, and no pack was built although the files carried 25 languages
    /// in all eight episodes. The lookup by <c>SeriesId</c> is the second witness; it is what makes a
    /// pack independent of whether the series object happened to be loaded.
    /// </summary>
    /// <param name="ep">Episode item.</param>
    /// <param name="byId">Resolves an item id, usually the library manager.</param>
    /// <returns>The series' IMDb and TMDB ids, or nulls when the series cannot be reached.</returns>
    internal static (string? ImdbId, string? TmdbId) SeriesIdsOf(Episode ep, Func<Guid, BaseItem?>? byId)
    {
        // The convenience getter throws when the episode cannot resolve its series (measured in the
        // harness: Episode.get_Series() raises instead of answering null), so the access is guarded —
        // a lookup that cannot answer must never cost the pack phase.
        MediaBrowser.Controller.Entities.TV.Series? series = null;
        try
        {
            series = ep.Series;
        }
        catch (Exception)
        {
            series = null;
        }

        if (series == null && ep.SeriesId != Guid.Empty && byId != null)
        {
            series = byId(ep.SeriesId) as MediaBrowser.Controller.Entities.TV.Series;
        }

        string? imdb = null;
        string? tmdb = null;
        series?.ProviderIds?.TryGetValue("Imdb", out imdb);
        series?.ProviderIds?.TryGetValue("Tmdb", out tmdb);
        return (imdb, tmdb);
    }

    private (string? ImdbId, string? TmdbId, int Season, int Episode, bool IsSeries) ResolveIdsRaw(BaseItem item)
    {
        switch (item)
        {
            case Episode ep:
                // F-M9/F-M28: SERIES IMDB, never episode IMDB — and F-M467: the series is resolved by id
                // when the episode does not carry it.
                var (seriesImdb, seriesTmdb) = SeriesIdsOf(ep, id => _libraryManager.GetItemById(id));
                return (seriesImdb, seriesTmdb, ep.ParentIndexNumber ?? -1, ep.IndexNumber ?? -1, true);
            case Movie movie:
                string? imdb = null;
                string? tmdb = null;
                movie.ProviderIds?.TryGetValue("Imdb", out imdb);
                movie.ProviderIds?.TryGetValue("Tmdb", out tmdb);
                return (imdb, tmdb, 0, 0, false);
            default:
                return (null, null, -1, -1, false);
        }
    }

    /// <summary>
    /// Metadata wait (on arrival, user decision 08.09.2026): max 15 min.
    /// Metadata is polled every 5 min (3 checks total); between polls a 30 s
    /// heartbeat loop keeps the in-run watchdog alive (its grace can be as low
    /// as 3× the call period). Returns the fresh item or null on timeout.
    /// </summary>

    private (string? ImdbId, int Season, int Episode, bool IsSeries) ResolveIds(BaseItem item)
    {
        switch (item)
        {
            case Episode ep:
                // F-M9/F-M28: SERIES IMDB, never episode IMDB — F-M467 resolves the series by id.
                var (seriesImdb, _) = SeriesIdsOf(ep, id => _libraryManager.GetItemById(id));
                return (seriesImdb, ep.ParentIndexNumber ?? -1, ep.IndexNumber ?? -1, true);
            case Movie movie:
                string? imdb = null;
                movie.ProviderIds?.TryGetValue("Imdb", out imdb);
                return (imdb, 0, 0, false);
            default:
                return (null, -1, -1, false);
        }
    }

    private List<BaseItem> CollectItems(List<string> libraryNames)
    {
        var result = new List<BaseItem>();
        // F-M189 (24.09.2026): collect via the PATH scope, not by library name —
        // a library nested inside another one owns no items of its own (JF logs
        // "Found duplicate path"), so a name-only match returns an empty list.
        var scope = LibraryScope.Create(_libraryManager, libraryNames, _logger);
        if (scope.IsEmpty)
        {
            return result;
        }

        // Enumerate virtual libraries via the user root folder (10.11-safe, no query types)
        var root = _libraryManager.GetUserRootFolder();
        foreach (var child in root.Children)
        {
            if (child is not CollectionFolder folder)
            {
                continue;
            }

            // Walk a library when the selection touches it — the outer library of
            // a nested selection holds the items, so it must be enumerated too.
            if (!scope.IsLibraryRelevant(folder.Name) && !scope.IsSelectedName(folder.Name))
            {
                continue;
            }

            result.AddRange(folder.GetRecursiveChildren()
                .Where(i => (i is Movie || i is Episode) && !string.IsNullOrWhiteSpace(i.Path))
                .Where(scope.Contains));
        }

        return result;
    }


    /// <summary>
    /// F-M152 (rev.10): the later of the API reset (v2 headers) and the
    /// download reset (v2 sources), default 00:00 UTC each. The recovery fire
    /// anchors on the LATER of the two so both quotas are guaranteed free.
    /// </summary>
    private DateTime LaterOfResets()
    {
        var apiReset = _api.RateLimitResetUtc ?? NextMidnightUtc();
        var dlReset = NextMidnightUtc(); // download quota resets at 00:00 UTC (50/day)
        return apiReset > dlReset ? apiReset : dlReset;
    }

    /// <summary>F-M152 (rev.10): next 00:00 UTC after now (fail-safe anchor).</summary>
    private DateTime NextMidnightUtc()
    {
        var now = DateTime.UtcNow;
        return now.Date.AddDays(now.TimeOfDay == TimeSpan.Zero ? 0 : 1);
    }



    /// <summary>
    /// F-M17y: cleans up rejected entries from /user/mySubtitles. Matched rejected uploads
    /// (by content hash or metadata) are counted separately; all rejected dashboard entries
    /// are deleted. Accepted entries disappear from mySubtitles on their own.
    /// </summary>
    /// <summary>
    /// F-M176: Upload postprocessing runs on its own schedule. It acquires the global
    /// PipelineRunLock (up to 10 min) and is rescheduled by JobSpacingMinutes on lock-busy.
    /// The same reschedule happens on hourly API rate-limit. Stale-lock detection is
    /// handled by PipelineRunLock (24 h / dead PID), so no separate semaphore is needed.
    /// </summary>
    internal static async Task RunUploadPostprocessingAsync()
    {
        var logger = Plugin.Instance?.LoggerFactory?.CreateLogger("SubDL-UploadPostprocessing");

        // F-M176: single global run lock. On overlap reschedule by JobSpacingMinutes
        // instead of waiting (rework 25.09.2026 — no more 10-minute poll loop).
        if (!await Pipeline.PipelineRunLock.AcquireAsync(logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, "postprocessing", CancellationToken.None).ConfigureAwait(false))
        {
            var spacing = JobSpacingMinutes();
            ScribeSchedulerCoordinator.Instance?.SchedulePostprocessFire(DateTime.UtcNow.AddMinutes(spacing));
            LogUtil.Normal(logger, "[Sub Scribe] Postprocessing deferred by {Spacing} min (global lock busy).", spacing);
            return;
        }

        try
        {
            _postprocessingRunning = true;
            _postprocessingStartUtc = DateTime.UtcNow;
            await RunUploadPostprocessingInternalAsync().ConfigureAwait(false);
        }
        finally
        {
            _postprocessingRunning = false;
            _postprocessingStartUtc = DateTime.MinValue;
            Pipeline.PipelineRunLock.Release(logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, "postprocessing");
        }
    }

    private static int JobSpacingMinutes()
    {
        try
        {
            return Math.Clamp(Plugin.Instance?.Configuration.JobSpacingMinutes ?? 15, 5, 120);
        }
        catch
        {
            return 15;
        }
    }

    private static async Task RunUploadPostprocessingInternalAsync()
    {
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            return;
        }

        var cfg = plugin.Configuration;
        var loggerFactory = plugin.LoggerFactory;
        if (loggerFactory == null)
        {
            return;
        }

        var registry = plugin.Registry;
        if (registry == null)
        {
            return;
        }

        var logger = loggerFactory.CreateLogger("SubDL-UploadPostprocessing");
        LogUtil.Detail(logger, "[Sub Scribe-Postprocessing] effective pacing: MinCallPauseSec={Pause} (no local call budget, F-M20).", cfg.MinCallPauseSec);

        try
        {
            _postprocessingStartedUtc = DateTime.UtcNow;
            _postprocessingRunning = true;
            _postprocessingPendingTotal = 0;
            _postprocessingPendingRemaining = 0;
            _postprocessingResolved = 0;
            _postprocessingAccepted = 0;
            _postprocessingRejected = 0;
            _postprocessingDeleted = 0;
            _postprocessingLastResult = "running";

            int maxPages = Math.Clamp(cfg.PostprocessMaxPages, 1, 20000);

            // F-M1097: no runtime cap any more. Measured 18.12.2026: 24 deletions in 5 minutes at
            // 11 s pause per entry — a stack of 1,281 would have needed 54 runs. The cap was
            // never a requirement, only a comment on the field, and it let the follow-up starve.
            // The run lock is the price for a complete follow-up.
            var ct = CancellationToken.None;

            // F-M343: same client identity as every other SubDL call.
            var http = ScribeApiClient.NewHttpClient(ExternalApiPacer.AnswerTimeout);

            // F-M729 (operator decision 24.11.2026: „Second narrow contract as maintenance engine.
            // With credentials from the source config file"): the follow-up no longer talks to the
            // source itself. It takes the second, narrow contract from the registry, and the access comes from
            // `sources/subdl.json` — the plugin configuration is no longer read here (F-M688 has
            // named this step as its own). Sign-in happens on first use.
            var pflege = Sources.SourceRegistry.BuildMaintenance(
                new Sources.SourceEngineContext(
                    http,
                    logger,
                    TimeProvider.System,
                    DataFolder: plugin.DataFolderPath),
                cfg);

            var limiter = new GlobalRateLimiter(cfg.UploadsPerHour, cfg.MinCallPauseSec);

            var einsendungen = new System.Collections.Generic.List<(Sources.ISourceMaintenance Owner, Sources.SourceSubmission Entry)>();
            bool gelesen = false;
            string? leseFehler = null;
            foreach (var maintenance in pflege.Maintenance)
            {
                try
                {
                    // F-M20 (03.10.2026): no local budget left to exhaust — the pause is the
                    // whole throttle and this fetch always goes ahead.
                    await limiter.PauseAsync(ct).ConfigureAwait(false);
                    var answer = await maintenance
                        .ListAsync(new Sources.SourceSubmissionQuery(MaxPages: maxPages), ct)
                        .ConfigureAwait(false);
                    if (!answer.Ok)
                    {
                        leseFehler ??= answer.Why ?? answer.Fault.ToString();
                        logger.LogWarning(
                            "[Sub Scribe] Upload postprocessing could not fetch mySubtitles from {Source}: {Fault} {Why}",
                            maintenance.Key,
                            answer.Fault,
                            answer.Why);
                        continue;
                    }

                    einsendungen.AddRange(answer.Submissions.Select(e => (maintenance, e)));
                    gelesen = true;
                }
                catch (OperationCanceledException)
                {
                    logger.LogWarning("[Sub Scribe] Upload postprocessing: fetching mySubtitles timed out.");
                    break;
                }
                catch (Exception ex)
                {
                    leseFehler ??= ex.Message;
                    logger.LogWarning("[Sub Scribe] Upload postprocessing could not fetch mySubtitles: {Msg}", ex.Message);
                }
            }

            if (!gelesen)
            {
                _postprocessingRunning = false;
                _postprocessingLastResult = leseFehler == null
                    ? "failed: no source offers its submissions"
                    : "failed: could not fetch mySubtitles";
                return;
            }

            // F-M729: every row remembers WHOSE account it belongs to — a withdrawal goes via the
            // contract it came from. No source comparison, only the grip it brings along.
            var rejectedEntries = einsendungen
                .Where(o => o.Entry.State == Sources.SubmissionState.Rejected)
                .ToList();

            // F-M435 (operator order 03.11.2026): an entry that was still awaiting review when it was
            // uploaded is stored with its upload id. Once SubDL publishes it, the delete route needs the
            // entry id — and the published list names both numbers for the same entry, so the stored
            // handle is moved over here instead of waiting for the next resolution to guess.
            int remappedHandles = 0;
            int pagesWalked = 0;
            // F-M894: the watermark itself too is read via the guard — it comes from the
            // state file and is therefore just as unknown territory as the source.
            DateTime watermark = cfg.PostprocessWatermarkUtc is { } wasserstandWert
                ? Sources.UtcGuard.ToUtc(wasserstandWert)
                : DateTime.MinValue;
            DateTime newestSeen = DateTime.MinValue;
            // F-M437 (operator decision 04.11.2026): walk down only until the entries are older than the
            // last pass reached. The list is newest first, so this is where the work of the last days
            // sits; a pass after a pause keeps going until the watermark and catches up on its own.
            // maxPages stays as the ceiling of that walk, not as its length. F-M729: the watermark
            // travels across the boundary as a question, instead of the follow-up walking the list itself.
            var wasserstand = watermark == DateTime.MinValue
                ? (DateTimeOffset?)null
                : new DateTimeOffset(watermark, TimeSpan.Zero);
            foreach (var maintenance in pflege.Maintenance)
            {
                try
                {
                    await limiter.PauseAsync(ct).ConfigureAwait(false);
                    var answer = await maintenance
                        .ListAsync(
                            new Sources.SourceSubmissionQuery(
                                Published: true,
                                MaxPages: maxPages,
                                NewerThan: wasserstand),
                            ct)
                        .ConfigureAwait(false);
                    if (!answer.Ok)
                    {
                        logger.LogWarning(
                            "[Sub Scribe] Upload postprocessing could not read myPublishedSubtitles from {Source}: {Fault} {Why}",
                            maintenance.Key,
                            answer.Fault,
                            answer.Why);
                        continue;
                    }

                    pagesWalked = Math.Max(pagesWalked, answer.PagesWalked);
                    foreach (var publishedEntry in answer.Submissions)
                    {
                        // F-M894: `CreatedAtUtc > newestSeen` stood here — that is a comparison of
                        // DateTimeOffset with DateTime, and the silent conversion of `newestSeen`
                        // (= DateTime.MinValue, kind Unspecified) adds the local time and runs
                        // out of range: „The UTC time represented when the offset is applied must be
                        // between year 0 and 10,000". Therefore the comparison itself throws; both sides
                        // are now compared as UTC instants.
                        if (publishedEntry.CreatedAtUtc.UtcDateTime > newestSeen)
                        {
                            newestSeen = publishedEntry.CreatedAtUtc.UtcDateTime;
                        }

                        if (publishedEntry.EntryHandle is not { Length: > 0 } entryHandle
                            || string.Equals(entryHandle, publishedEntry.Handle, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        remappedHandles += registry.RemapSubdlId(publishedEntry.Handle, entryHandle);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // F-M894: the kind of the exception belongs in the line — 01.-03.12.2026 only
                    // the sentence of a conversion stood there, without one seeing who threw it.
                    logger.LogWarning(ex, "[Sub Scribe] Upload postprocessing could not read myPublishedSubtitles ({Art}): {Msg}", ex.GetType().Name, ex.Message);
                }
            }

            // F-M437: the watermark is the newest createdAt this pass saw — stored through the partial
            // writer, so the next pass starts where this one ended instead of re-reading the whole list.
            if (newestSeen > watermark)
            {
                cfg.PostprocessWatermarkUtc = newestSeen;
                plugin.SavePluginState();
            }

            LogUtil.Normal(
                logger,
                "[Sub Scribe] Upload postprocessing: walked {Pages} page(s) down to the watermark, {Count} stored handle(s) moved to their published entry id (F-M435/F-M437).",
                pagesWalked, remappedHandles);


            LogUtil.Normal(logger, "[Sub Scribe] Upload postprocessing: fetched {Total} mySubtitles entries, {Rejected} rejected to clean up.", einsendungen.Count, rejectedEntries.Count);

            // F-M1106 (operator 19.12.2026: „Wozu?"): the counter-check „is this rejected row
            // a copy of something WE uploaded" has been dropped. It read all own uploads
            // per rejected row (prod 4,457) and queried the media row again for every candidate
            // — measured 18.4 s per row, thus for 1,399 rows a good seven hours.
            // The yield was zero: in the measurement of 18.12.2026, 0 of 1,244 rows were a hit,
            // all were foreign uploads. The memory that prevents the double upload is the
            // receipt (F-M1104) — it lies at the own subtitle, not at the foreign rejection.
            int unmatchedDeleted = 0, failedToDelete = 0;

            foreach (var (owner, rejected) in rejectedEntries)
            {
                if (ct.IsCancellationRequested)
                {
                    logger.LogWarning("[Sub Scribe] Upload postprocessing: run time limit reached, stopping early.");
                    break;
                }

                bool deleted = false;
                try
                {
                    // F-M20 (03.10.2026): the local call budget is gone, so this delete always
                    // goes ahead — only the pause remains. No cap can defer it any more.
                    await limiter.PauseAsync(ct).ConfigureAwait(false);
                    var delStart = DateTime.UtcNow;
                    using var deleteCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    var widerruf = await owner.WithdrawAsync(rejected.Handle, deleteCts.Token).ConfigureAwait(false);
                    deleted = widerruf.Ok;
                    if (!deleted && widerruf.Reason is { Length: > 0 } grund)
                    {
                        LogUtil.Detail(
                            logger,
                            "[Sub Scribe-Postprocessing] withdraw {Handle} not confirmed: {Reason}",
                            rejected.Handle,
                            grund);
                    }
                    LogUtil.Detail(logger, "[Sub Scribe-Postprocessing] delete {UploadId} took {ElapsedMs} ms (pause+network).", rejected.Handle, (DateTime.UtcNow - delStart).TotalMilliseconds);
                }
                catch (OperationCanceledException)
                {
                    logger.LogWarning("[Sub Scribe] Upload postprocessing: delete rejected upload {UploadId} timed out.", rejected.Handle);
                }
                catch (Exception delEx)
                {
                    logger.LogWarning("[Sub Scribe] Upload postprocessing: delete rejected upload {UploadId} failed: {Msg}", rejected.Handle, delEx.Message);
                }

                if (deleted)
                {
                    _postprocessingDeleted++;
                    unmatchedDeleted++;
                    LogUtil.PerItem(logger, "[Sub Scribe] Upload postprocessing: deleted rejected upload {UploadId} ({Name}).", rejected.Handle, rejected.Name);
                }
                else
                {
                    failedToDelete++;
                    LogUtil.Detail(logger, "[Sub Scribe-Postprocessing] rejected upload {UploadId} left in place after a failed delete.", rejected.Handle);
                }
            }

            // F-M1106: no hit branch any more — every rejected row is deleted, done.
            var postElapsed = DateTime.UtcNow - _postprocessingStartedUtc;
            _postprocessingResolved = unmatchedDeleted;
            _postprocessingLastResult = $"done in {postElapsed.TotalSeconds:F0}s: {unmatchedDeleted} rejected deleted, {failedToDelete} failed, {rejectedEntries.Count} rejected entries";
            LogUtil.Normal(logger,
                "[Sub Scribe] Upload postprocessing DONE in {Seconds:F0}s: {Deleted} rejected deleted, {Failed} failed, {Total} rejected in fetched pages.",
                postElapsed.TotalSeconds, unmatchedDeleted, failedToDelete, rejectedEntries.Count);
        }
        catch (Exception ex)
        {
            _postprocessingRunning = false;
            var elapsed = DateTime.UtcNow - _postprocessingStartedUtc;
            _postprocessingLastResult = $"failed after {elapsed.TotalSeconds:F0}s: {ex.Message}";
            logger.LogWarning("[Sub Scribe] Upload postprocessing failed: {Msg}", ex.Message);
        }
    }

    // F-M17y: pending upload attempt model removed; metadata lives in the registry.
    // Kept as a comment for history until the next cleanup.

    /// <summary>
    /// F-M509 (Operator-Klarstellung 15.11.2026: „Tvst is splitted into tvst and moviesub itself"):
    /// ONE send per source — the place where the chain maps its source to its method.
    /// <para>
    /// Until stage 2b the shape „if SubDL, then …, else the second source" stood here. It was the
    /// lock that prevented a third source from ever getting its own path: everything that was not
    /// SubDL landed at tvsubtitles.net — including a film. Now every source names itself, and
    /// the media kind is the condition in the endpoint itself (the film address refuses a ticket with season
    /// or episode, the series address one without).
    /// </para>
    /// <para>
    /// F-M508: the film address is only reached when the media kind is a film — that is decided by the
    /// list (<see cref="UploadSourceOrder"/>) via the capability <c>Serves</c>, not by this method.
    /// </para>
    /// </summary>
    /// <param name="quelle">The source that should send.</param>
    /// <param name="srtContent">The subtitle text.</param>
    /// <param name="neutralName">The neutral file name of the upload.</param>
    /// <param name="lang">The language code.</param>
    /// <param name="releaseName">The release name of the media file.</param>
    /// <param name="quality">The detected source/quality (rip field).</param>
    /// <param name="imdbId">IMDb identifier, when known.</param>
    /// <param name="tmdbId">TMDb identifier, when known.</param>
    /// <param name="isSeries">True for a series, false for a film.</param>
    /// <param name="season">Season (series) — 0 for a film.</param>
    /// <param name="episode">Episode (series) — 0 for a film.</param>
    /// <param name="hearingImpaired">HI variant.</param>
    /// <param name="mediaHash">Media (OSHash) for the number resolution in the store.</param>
    /// <param name="mediaPath">F-M517: the path of the media file — the second address of the media row, when
    /// no hash is known (the number must then not be lost).</param>
    /// <param name="framerate">Frame rate identifier (SubDL only).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The result of THIS source.</returns>
    /// <summary>
    /// F-M608 addendum (measurement 18.11.2026, 16:07): titles that were already closed in THIS run.
    /// Without this list the ladder ran again for every track of the same title — the whole ladder with 2+4+8 s
    /// pause per file, i.e. 14 s per track, and the store did not see the lock within the same run (the
    /// writes lie in the F-M602 bracket until the end). Measured: „tt14129116" ran the
    /// ladder again for every EN file.
    /// </summary>
    private readonly System.Collections.Generic.HashSet<string> _titelGeschlossen = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// F-M611: the file signature per season as computed in the pack planning. With it the
    /// coordinator writes its verdicts without querying the library a second time.
    /// </summary>
    private readonly System.Collections.Generic.Dictionary<(string ImdbId, int Season), string> _saisonSignatur = new();

    /// <summary>
    /// F-M609/F-M687: 429 („try again later") and 5xx are no decision about the subtitle — they
    /// must not close the pair. Since F-M687 the BOUNDARY answers this question: the engine
    /// translates the status into its one outcome, and
    /// <see cref="UploadResult.FromAnswer"/> makes the verdict out of it (<c>Busy</c> → no verdict,
    /// <c>Rejected</c> → rejected, <c>Failed</c> → no verdict). Therefore no second
    /// status reader stands here any more — the old <c>IstStoerung</c> fell with the endpoint.
    /// </summary>

    /// <summary>F-M608: the pauses of the title ladder — after failure 1 two, after 2 four, after 3 eight seconds.</summary>

    /// <summary>
    /// F-M608 (operator order 18.11.2026: „Create, search, fail 1: 2 seconds pause, fail 2: 4
    /// seconds pause, fail 3: 8 seconds pause. Fail4: permanently close all pairs of the movie or the series
    /// " — „With tvst and mst of course only"): runs the ladder for ONE title.
    /// <para>
    /// Four passes. Between the passes 2 s, 4 s, 8 s — the site sometimes needs a
    /// moment after creation until the follow-up search finds the title, and that is exactly what the pauses are for. Before every pass
    /// the run's cache is cleared (<paramref name="zwischenZug"/>), otherwise the resolver answers with
    /// the remembered failure and the next pass would be pointless. After the last failure the
    /// title is closed permanently: with that ALL pairs of this film or this series are decided.
    /// </para>
    /// </summary>
    /// <typeparam name="T">The resolver's answer type.</typeparam>
    /// <param name="quelle">The address — <c>tvsubtitles</c> or <c>moviesubtitles</c>.</param>
    /// <param name="titelId">IMDb id, else TMDb id, of the title.</param>
    /// <param name="versuch">One attempt.</param>
    /// <param name="gelungen">Whether an attempt succeeded.</param>
    /// <param name="grund">The status of a failed attempt.</param>
    /// <param name="zwischenZug">Clears the resolver's per-run memory (never null).</param>
    /// <param name="schonBelegt">
    /// F-M610: states that are EVIDENCE but no resolution — „the film exists, the identifier is
    /// not readable". They count as a success of the ladder, so that the pair is closed via F-M603 and
    /// NOT the whole title. Before, the ladder closed the title forever after four such passes,
    /// although the site carries the film — measured 18.11.2026 on 12 titles.
    /// </param>
    /// <param name="stoerung">
    /// F-M610: states without a verdict („unclear", server error). They do not count as a failure, and the
    /// title is NOT closed — otherwise a run during a server disturbance would be a permanent verdict,
    /// exactly what F-M609 already prevents for the pairs.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The last answer, whether it succeeded, and whether the title was closed.</returns>
    private Task<(T Ergebnis, bool Gelungen, bool Geschlossen)> MitTitelLeiterAsync<T>(
        string quelle,
        string titelId,
        Func<Task<T>> versuch,
        Func<T, bool> gelungen,
        Func<T, string?> grund,
        Func<T, bool>? schonBelegt,
        Func<T, bool>? stoerung,
        Action zwischenZug,
        CancellationToken ct) =>
        // F-M608: the ladder itself stands in TitleLadder — the container path needs the same one.
        TitleLadder.FahreAsync(quelle, titelId, versuch, gelungen, grund, schonBelegt, stoerung,
            zwischenZug, _config.DryRun, _config.LogMode, _logger, ct);

    /// <summary>
    /// F-M687: the submission goes as a REQUEST to the engine of THIS source — a <see cref="Sources.SourceSendRequest"/>
    /// with everything the body needs, and a <see cref="Sources.SourceSendAnswer"/> back. The
    /// switch only chooses WHICH pre-checks this source needs (TMDb entry, series/film number,
    /// title ladder) — the sending is the same at all three places, via the one request.
    /// </summary>
    private Task<UploadResult> SendToSourceAsync(
        Configuration.SubtitleProvider quelle, string srtContent, string neutralName, string lang,
        string releaseName, string quality, string? imdbId, string? tmdbId, bool isSeries,
        int season, int episode, bool hearingImpaired, string? mediaHash, string? mediaPath,
        string? framerate, string contentHash, CancellationToken ct)
    {
        // F-M769: what goes to THIS source are the capabilities of the source — no branch per name.
        //   * An address of a FAMILY carries its own file name (the site needs its
        //     language code in the name and checks it); all others get the neutral one.
        //   * A source that maps a file via its hash and its size gets both;
        //     all others do not.
        // The request itself is the same for every source — it already went to the engine before.
        Sources.SourceCapabilities caps = CapsOf(quelle);
        bool familienAdresse = caps.Family.Length > 0;
        string serienBasis = isSeries
            ? Sources.SourceNeutral.SeriesBase(SeriesTitleFromPath(mediaPath), season, episode, releaseName)
            : string.Empty;
        string fileName = familienAdresse
            ? SourceFileName(quelle, isSeries, imdbId ?? string.Empty, season, episode, lang, contentHash,
                hearingImpaired, releaseName, serienBasis)
            : neutralName;

        // The two OLD addresses of the tvst family each run their own pre-check in their path
        // (create title, series number, language set of the site) — that stays until step B merges the endpoint
        // classes. It is the only remaining switch, and it asks the SEAT
        // (Family) and the peculiarity (NeedsFilmRecord) — never a source name.
        if (familienAdresse)
        {
            if (caps.NeedsFilmRecord)
            {
                return SendToMovieSubtitlesAsync(
                    srtContent, fileName, lang, releaseName, quality, imdbId, tmdbId, isSeries, mediaHash,
                    mediaPath, ct);
            }

            return SendToTvSubtitlesAsync(
                srtContent, fileName, lang, releaseName, quality, imdbId, tmdbId, isSeries, season,
                episode, hearingImpaired, mediaHash, mediaPath, ct);
        }

        return SendAsync(
            quelle,
            new Sources.SourceSendRequest
            {
                Bytes = System.Text.Encoding.UTF8.GetBytes(srtContent),
                FileName = fileName,
                Language = lang,
                HearingImpaired = hearingImpaired,
                ReleaseName = releaseName,
                Quality = quality,
                Framerate = framerate ?? string.Empty,
                Target = new Sources.SourceSendTarget(
                    IsSeries: isSeries, ImdbId: imdbId, TmdbId: tmdbId, Season: season, Episode: episode),
                AsPack = false,

                // F-M769: only a source that demands it (SendsMediaHash) gets the hash of the
                // VIDEO FILE and its size. If one of the two is missing, the field stays empty or 0 —
                // nothing is guessed.
                MediaHash = caps.SendsMediaHash ? mediaHash ?? string.Empty : string.Empty,
                MediaBytes = caps.SendsMediaHash ? MediaLength(mediaPath) : 0,
            },
            ct);
    }

    /// <summary>
    /// The size of the video file in bytes, 0 when it is not readable. It goes as
    /// <c>moviebytesize</c> to the fourth source — the same figure whose first half the
    /// <c>mediaHash</c> is (OpenSubtitles identifies a file via both together).
    /// </summary>
    /// <param name="mediaPath">The path of the video file, or null.</param>
    /// <returns>The size in bytes, or 0.</returns>
    private static long MediaLength(string? mediaPath)
    {
        if (string.IsNullOrWhiteSpace(mediaPath))
        {
            return 0;
        }

        try
        {
            var datei = new System.IO.FileInfo(mediaPath);
            return datei.Exists ? datei.Length : 0;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            // Not readable means „no specification" — the submission goes out without a size, instead of
            // stopping (the same rule as for the hash).
            return 0;
        }
    }

    /// <summary>
    /// F-M687: the ONE send path — the request goes to the engine of the source key, its answer
    /// is interpreted at exactly one place (<see cref="UploadResult.FromAnswer"/>). No source name,
    /// no endpoint, no client.
    /// <para>
    /// The source is looked up via its key in the registry — the mapping „which engine for what"
    /// stands there (order, capabilities), not here.
    /// </para>
    /// </summary>
    /// <param name="quelle">The source the submission goes to.</param>
    /// <param name="request">The request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The verdict of the chain.</returns>
    private async Task<UploadResult> SendAsync(
        Configuration.SubtitleProvider quelle, Sources.SourceSendRequest request, CancellationToken ct)
    {
        Sources.ISourceEngine? engine = _sources.ByKey(Api.Endpoints.Provenance.Name(quelle));
        if (engine is null)
        {
            return UploadResult.Skipped("no-upload-path");
        }

        Sources.SourceSendAnswer answer = await engine.SendAsync(request, ct).ConfigureAwait(false);

        // F-M687: „busy" is NO verdict. The waiting time stands at the outcome and is logged,
        // so that the next run knows it; nothing is booked (F-M609/F-M649).
        if (answer.Outcome == Sources.SourceOutcome.Busy)
        {
            LogUtil.PerItem(_config.LogMode, _logger,
                "[Sub Scribe] {Name} [{Lang}] — {Source} is busy ({Reason}), retry after {Wait}s; no verdict is written (F-M687)",
                request.FileName, request.Language, engine.Capabilities.DisplayName,
                answer.Reason ?? "429", answer.RetryAfterSeconds?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?");
        }
        else if (answer.Outcome == Sources.SourceOutcome.Failed)
        {
            // F-M687: no verdict, but logged — a network outage must not look like a no.
            _logger.LogWarning(
                "[Sub Scribe] {Name} [{Lang}] — {Source} answered nothing ({Reason}); no verdict is written",
                request.FileName, request.Language, engine.Capabilities.DisplayName, answer.Reason ?? "?");
        }

        return UploadResult.FromAnswer(answer);
    }

    /// <summary>
    /// F-M508 (Etappe 2b): sends one subtitle to the FILM address of the tvst family
    /// (moviesubtitles.org).
    /// <para>
    /// The division of labour is that of the series address: the RESOLUTION of the film number („which film is
    /// this file") belongs in the store and stands in <see cref="Api.Endpoints.MsubMovieResolver"/> —
    /// stored number, otherwise a narrow search via TMDb title and TMDb year. If the number is missing at the end,
    /// this address is skipped and the chain continues. The TRANSPORT is the endpoint.
    /// </para>
    /// <para>
    /// F-M734: IF THE FILM IS MISSING, THE SEND REQUEST CREATES IT — not this file. The request carries the
    /// title question (<see cref="Sources.SourceSendRequest.EnsureTitle"/>); if the site searches and creates it, so
    /// it asks <see cref="Api.Endpoints.MsubMovieLookup"/> and reports neutrally back what happened
    /// (<see cref="Sources.SourceTitleAnswer"/>). The FLOW passes the stored number along and writes
    /// the new one itself — it reads and writes the stock, the site does not know it. The
    /// branch is only entered when the upload switch of the film address is on (gate of the chain, <c>SourceAllowed</c>);
    /// a dry run creates nothing and decides nothing.
    /// </para>
    /// <para>
    /// IT REMAINS LOCKED VIA THE SWITCH: the upload switch of this address is off when unset
    /// (F-M507/F-M508). It is checked against fixtures and counting handlers; without it no POST goes against
    /// the site.
    /// </para>
    /// </summary>
    /// <param name="srtContent">The subtitle text.</param>
    /// <param name="neutralName">The neutral file name of the upload.</param>
    /// <param name="lang">The language code.</param>
    /// <param name="releaseName">The release NAME of the media file — the endpoint cuts the group
    /// out of it (F-M505); the file name itself does not go into the field.</param>
    /// <param name="quality">The detected source/quality (rip field of the site).</param>
    /// <param name="imdbId">IMDb identifier, when known.</param>
    /// <param name="tmdbId">TMDb identifier, when known — without it there is no leading title.</param>
    /// <param name="isSeries">True for a series: then this address is not responsible.</param>
    /// <param name="mediaHash">Media (OSHash) for the number in the store.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The result of this address.</returns>
    private async Task<UploadResult> SendToMovieSubtitlesAsync(
        string srtContent, string neutralName, string lang, string releaseName, string quality,
        string? imdbId, string? tmdbId, bool isSeries, string? mediaHash, string? mediaPath,
        CancellationToken ct)
    {
        if (isSeries)
        {
            return UploadResult.Skipped("film-source-films-only");
        }

        // F-M538: the same for the film address — it has its own language set, not that of the series site.
        if (!Sources.SourceLanguages.NimmtSprache(
                Api.Endpoints.SourceOrder.KeyOf(Configuration.SubtitleProvider.MovieSubtitles), lang))
        {
            LogUtil.PerItem(_config.LogMode, _logger,
                "[moviesubtitles] {Name} [{Lang}] — skipped: the site has no such language (F-M538)",
                neutralName, lang);
            return UploadResult.Skipped("second-source-no-language");
        }

        // F-M508: without a TMDb identifier there is no leading title — then nothing is guessed.
        if (string.IsNullOrWhiteSpace(tmdbId))
        {
            LogUtil.PerItem(_config.LogMode, _logger,
                "[moviesubtitles] {Name} [{Lang}] — skipped: no TMDb id, so there is no leading title (F-M508)",
                neutralName, lang);
            return UploadResult.Skipped("film-source-no-tmdb-id");
        }

        var movie = await _tmdb.MovieInfoAsync(tmdbId!, ct).ConfigureAwait(false);
        if (movie is null)
        {
            LogUtil.PerItem(_config.LogMode, _logger,
                "[moviesubtitles] {Name} [{Lang}] — skipped: TMDb answered no film record for {Tmdb} (F-M508)",
                neutralName, lang, tmdbId);
            return UploadResult.Skipped("film-source-no-film-record");
        }

        // F-M608: title ladder (create → search, pauses 2/4/8 s, after the second failure the
        // title is permanently closed — with that all pairs of this film are decided).
        string msubTitelId = !string.IsNullOrWhiteSpace(imdbId) ? imdbId! : (tmdbId ?? mediaHash ?? string.Empty);
        string msubGesperrt = string.Empty;
        // F-M1192: once 1 + 7 + 30 days are waited, the pair counts as never uploaded and gets its mark.
        // This stands BEFORE the lock question: the end of the last pause is the mark, not a fourth attempt.
        if (Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.GivenUpWithoutId("moviesubtitles", msubTitelId))
        {
            LogUtil.PerItem(_config.LogMode, _logger,
                "[moviesubtitles] {Name} [{Lang}] — 1, 7 and 30 days waited and the site still names no film id — the pair counts as never uploaded (F-M1192)",
                neutralName, lang);
            return UploadResult.AcceptedWithoutId("film-source-movie-never-uploaded");
        }

        bool msubAusStore = Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.IsClosed("moviesubtitles", msubTitelId, out msubGesperrt);
        bool msubTitelZu = _titelGeschlossen.Contains("moviesubtitles|" + msubTitelId) || msubAusStore;

        // F-M619: the question „does the lock hold?" is answered at the call site, with the pipeline's
        // log — one line per title and run, independent of what the store itself reports.
        LogUtil.PerItem(_config.LogMode, _logger,
            "[moviesubtitles] title {Title}: store says closed={Closed} (\"{Reason}\"), run memo={Memo} (F-M619)",
            msubTitelId, msubAusStore, msubGesperrt, _titelGeschlossen.Contains("moviesubtitles|" + msubTitelId));
        if (msubTitelZu)
        {
            if (string.IsNullOrEmpty(msubGesperrt))
            {
                msubGesperrt = "closed in this run";
            }

            LogUtil.PerItem(_config.LogMode, _logger,
                "[moviesubtitles] {Name} [{Lang}] — title {Title} is paused after repeated failed creations ({Reason}), nothing asked until the pause ends (F-M608, F-M771)",
                neutralName, lang, msubTitelId, msubGesperrt);
            return UploadResult.Skipped("film-source-title-closed");
        }

        // F-M734: title and send are ONE request. If the film is missing, the engine creates it on the site
        // (EnsureTitle) and reports what happened; the PIPELINE writes the identifier into the stock, because the
        // engine does not know it. The ladder (F-M608) repeats only as long as NOTHING was sent — the
        // engine aborts before the send if the title does not stand, so a second pass is no
        // second upload.
        string? bekannteFilmId = !string.IsNullOrEmpty(mediaHash)
            ? Registry.GetMedia(mediaHash!)?.MsubMovieId
            : Registry.MsubMovieIdAtPath(mediaPath);

        var (answer, msubGelungen, msubGeschlossen) = await MitTitelLeiterAsync(
                "moviesubtitles",
                msubTitelId,
                () => SendAsync(
                    Configuration.SubtitleProvider.MovieSubtitles,
                    new Sources.SourceSendRequest
                    {
                        Bytes = System.Text.Encoding.UTF8.GetBytes(srtContent),
                        FileName = neutralName,
                        Language = lang,
                        HearingImpaired = false,
                        ReleaseName = releaseName,
                        Quality = quality,
                        Comment = Api.Endpoints.UploadComment.Movie(
                            imdbId, tmdbId, movie.Name, movie.ReleaseYear ?? 0, releaseName),
                        Target = new Sources.SourceSendTarget(
                            IsSeries: false,
                            Title: movie.Name,
                            Year: movie.ReleaseYear ?? 0,
                            ImdbId: imdbId,
                            TmdbId: tmdbId,
                            Season: 0,
                            Episode: 0)
                        {
                            // F-M508: the number from the stock leads — the send does not search a
                            // second time and creates nothing when it is already there.
                            MediaId = bekannteFilmId,
                        },
                        AsPack = false,

                        // F-M734: the title question stands in the request.
                        EnsureTitle = true,
                        DryRun = _config.DryRun,
                    },
                    ct),
                a => a.Title.Resolved,
                a => a.Title.Reason ?? a.Reason,
                a => a.Title.Settled,
                a => a.Title.State == Sources.SourceTitleState.Unclear,
                () => { },
                ct)
            .ConfigureAwait(false);

        if (!answer.Title.Resolved && !answer.Title.Settled)
        {
            // F-M610: only a content-level no closes the title. Without a verdict everything stays open.
            if (!msubGeschlossen)
            {
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[moviesubtitles] {Name} [{Lang}] — title {Title} got no verdict after the ladder ({State}), nothing closed (F-M610)",
                    neutralName, lang, msubTitelId, answer.Title.State);
                return UploadResult.NoVerdict("film-source-title-no-verdict");
            }

            LogUtil.PerItem(_config.LogMode, _logger,
                "[moviesubtitles] {Name} [{Lang}] — title {Title} could not be created and found after the ladder ({State}), nothing sent (F-M608)",
                neutralName, lang, msubTitelId, answer.Title.State);
            _titelGeschlossen.Add("moviesubtitles|" + msubTitelId);
            Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.Close(
                "moviesubtitles", msubTitelId, answer.Title.State.ToString());
            return UploadResult.Skipped("film-source-title-closed");
        }

        if (answer.Title.Settled)
        {
            // F-M1192 (operator 27.12.2026: "1 tag, 7 tage, 30 tage warten bevor es als nie hochgeladen
            // markiert wird"): the site accepted the title and named no id. The film usually IS there and
            // only the site's search index lags behind — measured 27.12.2026: created at 17:10, findable as
            // 26318 the same evening, while the old rule had closed the pair for good. So: pause 1, 7, 30
            // days, mark nothing here, and let the next attempt read the number.
            Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.CloseWithoutId(
                "moviesubtitles", msubTitelId, answer.Title.State.ToString());
            LogUtil.PerItem(_config.LogMode, _logger,
                "[moviesubtitles] {Name} [{Lang}] — the title is on the page and the answer names no id ({State}); the next attempt waits 1, 7 and 30 days (F-M1192)",
                neutralName, lang, answer.Title.State);
            return UploadResult.NoVerdict("film-source-movie-id-not-readable");
        }

        // The title stands and the identifier is there: it belongs in the stock (the same column as before).
        if (!_config.DryRun
            && answer.Title.TitleId is { Length: > 0 } neueFilmId
            && int.TryParse(neueFilmId, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int filmNummer)
            && filmNummer > 0)
        {
            Registry.MarkAndFlush(() => Registry.SetMsubMovieId(mediaHash, mediaPath, filmNummer));

            LogUtil.PerItem(_config.LogMode, _logger,
                "[moviesubtitles] {Name} [{Lang}] — film {Id} written to the store (F-M508/F-M734)",
                neutralName, lang, filmNummer);
        }

        LogUtil.PerItem(_config.LogMode, _logger,
            "[moviesubtitles] {Name} [{Lang}] — {Result}{Reason}",
            neutralName, lang,
            answer.Ok ? "accepted" : (answer.Verdict == Api.UploadVerdict.Refused ? "refused" : "no answer"),
            string.IsNullOrEmpty(answer.Reason) ? string.Empty : ": " + answer.Reason);

        // F-M508: the site's answer is passed through, not interpreted. It names no id —
        // then „unknown" stands here and the chain issues its own mark (own:moviesubtitles:…).
        LogUtil.PerItem(_config.LogMode, _logger,
            "[moviesubtitles] id of our upload: {Id}",
            answer.SourceId ?? (answer.Ok ? "not named by the site" : "none"));

        return answer;
    }

    /// <summary>
    /// F-M496: the dry-run line of ONE source. It stands here ONCE, because otherwise the report would have its own
    /// string per source and the next source would get none.
    /// </summary>
    /// <param name="quelle">The source the line speaks about.</param>
    /// <returns>The template for <see cref="LogUtil.PerItem"/>.</returns>
    private static string DryRunLine(Configuration.SubtitleProvider quelle) =>
        "[" + Api.Endpoints.Provenance.Name(quelle) + "] DRY-RUN would upload {Name} [{Lang}]";

    /// <summary>
    /// F-M769: which of the three legacy columns carries a source's mark. That is the stored SCHEMA
    /// (<c>subdlUploadId</c>, <c>tvSubtitlesUploadId</c>, <c>moviesubtitlesUploadId</c>), no
    /// decision: a fourth source has no column of its own and therefore gets no mark there —
    /// its provenance stands in the row of the matrix that has existed since F-M668.
    /// </summary>
    /// <param name="quelle">The source.</param>
    /// <returns>Three switches, one per legacy column.</returns>
    private static (bool Subdl, bool Tvst, bool Msub, bool Os) MarkColumns(Configuration.SubtitleProvider quelle)
    {
        Sources.SourceCapabilities caps = Sources.SourceRegistry.Seat(Api.Endpoints.Provenance.Name(quelle))
            ?? new Sources.SourceCapabilities();
        return (
            // F-M1125: SubDL carries its mark because it IS SubDL — not because a fetch capability
            // once stood for it. The capability is gone; the mark stays with the source.
            string.Equals(caps.Key, Data.SourceStore.Subdl, StringComparison.Ordinal),
            caps.Seat == "tvst" && !caps.NeedsFilmRecord,
            caps.NeedsFilmRecord,
            // F-M824: the fourth source carries its mark like the others. The store knows marks per
            // source (`SourceStore.MarkSources`); what was missing was the WRITER, not the place.
            string.Equals(caps.Key, Data.SourceStore.OpenSubtitles, StringComparison.Ordinal));
    }

    /// <summary>
    /// F-M488/F-M490/F-M508: the mark of ONE source from the chain's results. If the source
    /// took it, its mark is its own id — or, if it names none, a self-issued one
    /// (<c>own:&lt;quelle&gt;:&lt;Zeit&gt;:&lt;hex&gt;</c>). If it did not take it, both stay empty; a
    /// mark for an upload that did not happen would be a lie in the store.
    /// </summary>
    /// <param name="ergebnisse">The results of the chain, per source.</param>
    /// <param name="quelle">The source whose mark is asked for.</param>
    /// <param name="knownId">An already known id (only SubDL reads it from the answer).</param>
    /// <param name="contentHash">Content hash of the text (basis of the own mark).</param>
    /// <param name="releaseName">Release name (basis of the own mark).</param>
    /// <param name="jetzt">The time of the upload — the same for id and stamp.</param>
    /// <returns>The id (or null) and the time (or null).</returns>
    /// <summary>
    /// F-M603: writes the mark of ONE source that accepted the attempt but named no identifier.
    /// The other source fields stay untouched (<c>MarkEmbed</c>/<c>MarkSidecar</c> write only
    /// what is known), and the status stays „uploaded" — the content evidence is what closes the pair;
    /// the statistics still count the attempt as SKIP, not as an upload.
    /// </summary>
    private void MarkAcceptedSource(
        bool isLoose, string? loosePath, string? mediaHash, int subPos, string lang, bool hearingImpaired,
        bool forced, string contentHash, Configuration.SubtitleProvider quelle, string id, DateTime at)
    {
        // F-M769: which column carries the mark is said by the SEAT of the source (see MarkColumns).
        var spalten = MarkColumns(quelle);
        string? subdl = spalten.Subdl ? id : null;
        string? tvst = spalten.Tvst ? id : null;
        string? msub = spalten.Msub ? id : null;
        string? os = spalten.Os ? id : null;
        DateTime? subdlAt = spalten.Subdl ? at : null;
        DateTime? tvstAt = spalten.Tvst ? at : null;
        DateTime? msubAt = spalten.Msub ? at : null;
        DateTime? osAt = spalten.Os ? at : null;

        Registry.MarkAndFlush(() =>
        {
            if (isLoose && !string.IsNullOrEmpty(loosePath))
            {
                Registry.MarkSidecar(
                    contentHash, mediaHash ?? contentHash, lang, hearingImpaired, forced, SubtitleStatus.Uploaded,
                    fileName: Path.GetFileName(loosePath), path: loosePath,
                    subdlUploadId: subdl, tvSubtitlesUploadId: tvst, moviesubtitlesUploadId: msub,
                    subdlUploadedAt: subdlAt, tvSubtitlesUploadedAt: tvstAt, moviesubtitlesUploadedAt: msubAt,
                    osUploadId: os, osUploadedAt: osAt);
            }
            else
            {
                Registry.MarkEmbed(
                    mediaHash, subPos, lang, hearingImpaired, SubtitleStatus.Uploaded, contentHash: contentHash,
                    subdlUploadId: subdl, tvSubtitlesUploadId: tvst, moviesubtitlesUploadId: msub,
                    subdlUploadedAt: subdlAt, tvSubtitlesUploadedAt: tvstAt, moviesubtitlesUploadedAt: msubAt,
                    osUploadId: os, osUploadedAt: osAt);
            }
        });
    }

    /// <summary>
    /// F-M1224: if the same content was already accepted earlier in this item, write the same receipt
    /// (timestamp, source, id) for this position and skip without a network call. The store stays the
    /// truth for the next run; this is only an in-run shortcut.
    /// </summary>
    /// <returns>True when the candidate was skipped.</returns>
    private bool TrySkipByItemMemory(
        string contentHash,
        string? mediaHash,
        string fileName,
        bool isLoose,
        string? loosePath,
        int subPos,
        string lang,
        bool hearingImpaired,
        bool forced,
        RunSummary summary)
    {
        if (!_itemGedaechtnis.TryGetValue(contentHash, out var merke))
        {
            return false;
        }

        bool vonSubdl = merke.Source == Configuration.SubtitleProvider.Subdl;
        bool vonTvst = merke.Source == Configuration.SubtitleProvider.TvSubtitles;
        bool vonMsub = merke.Source == Configuration.SubtitleProvider.MovieSubtitles;
        bool vonOs = merke.Source == Configuration.SubtitleProvider.OpenSubtitles;

        if (isLoose && !string.IsNullOrEmpty(loosePath))
        {
            Registry.MarkAndFlush(() => Registry.MarkSidecar(
                contentHash, mediaHash, lang, hearingImpaired, forced,
                SubtitleStatus.Uploaded,
                fileName: Path.GetFileName(loosePath), path: loosePath,
                subdlUploadId: vonSubdl ? merke.SourceId : null,
                subdlUploadedAt: vonSubdl ? merke.At : null,
                tvSubtitlesUploadId: vonTvst ? merke.SourceId : null,
                tvSubtitlesUploadedAt: vonTvst ? merke.At : null,
                moviesubtitlesUploadId: vonMsub ? merke.SourceId : null,
                moviesubtitlesUploadedAt: vonMsub ? merke.At : null,
                osUploadId: vonOs ? merke.SourceId : null,
                osUploadedAt: vonOs ? merke.At : null));
        }
        else
        {
            Registry.MarkAndFlush(() => Registry.MarkEmbed(
                mediaHash, subPos, lang, hearingImpaired,
                SubtitleStatus.Uploaded, contentHash: contentHash,
                subdlUploadId: vonSubdl ? merke.SourceId : null,
                subdlUploadedAt: vonSubdl ? merke.At : null,
                tvSubtitlesUploadId: vonTvst ? merke.SourceId : null,
                tvSubtitlesUploadedAt: vonTvst ? merke.At : null,
                moviesubtitlesUploadId: vonMsub ? merke.SourceId : null,
                moviesubtitlesUploadedAt: vonMsub ? merke.At : null,
                osUploadId: vonOs ? merke.SourceId : null,
                osUploadedAt: vonOs ? merke.At : null));
        }

        summary.RejectedCandidates++; // F-M286: a candidate that did not need a fresh network call.
        LogUtil.PerItem(_config.LogMode, _logger,
            "[Sub Scribe] SKIP {File} [{Lang}] — duplicate-content within this item, receipt copied from earlier track (F-M1224)",
            Path.GetFileName(fileName), lang);
        return true;
    }

    /// <summary>
    /// F-M1224: remember that this content hash was accepted in the current item, so later candidates
    /// with the same text can reuse the receipt instead of uploading again.
    /// </summary>
    private void RememberItemMemory(string contentHash, Configuration.SubtitleProvider? source, string? sourceId, DateTime at)
    {
        if (string.IsNullOrEmpty(contentHash))
        {
            return;
        }

        _itemGedaechtnis[contentHash] = (source, sourceId, at);
    }

    private static (string? Id, DateTime? At) MarkOf(
        IReadOnlyDictionary<Configuration.SubtitleProvider, UploadResult> ergebnisse,
        Configuration.SubtitleProvider quelle, string? knownId, string contentHash, string releaseName,
        DateTime jetzt)
    {
        // F-M603: an ACCEPTED attempt without an id gets its mark too — otherwise the pair stays
        // open and the run repeats it forever.
        if (!ergebnisse.TryGetValue(quelle, out var ergebnis) || (!ergebnis.Ok && !ergebnis.SourceAccepted))
        {
            return (null, null);
        }

        var id = knownId ?? ergebnis.SourceId
            ?? Api.Endpoints.Provenance.OwnUploadId(quelle, contentHash, releaseName, jetzt);
        return (id, jetzt);
    }

    /// <summary>
    /// F-M485: sends one subtitle to the SERIES address of the tvst family (tvsubtitles.net).
    /// <para>
    /// F-M501 (operator order 15.11.2026): name and year now come from TMDb and the
    /// show number from the store — no longer from the file name. The name from the file name was a
    /// guess about a spelling (the uploader typed it), and the series number was
    /// searched anew on every call, which is why the store could never learn it. The order stands in
    /// <see cref="Api.Endpoints.TvstShowLookup"/>: gespeicherte Nummer → eng verglichener TMDb-Titel →
    /// create and search again. If the number is missing at the end, tvst is skipped; the chain
    /// continues, because the other source gets its attempt independently of it.
    /// </para>
    /// </summary>
    /// <summary>
    /// F-M572: the episode title the library knows („Tombstone" for „Mo" S01E05). A placeholder
    /// („Episode 5", „Folge 5", empty) does not go into the comment — it would only be a second wrong
    /// piece of information next to the one the site already shows.
    /// </summary>
    /// <param name="mediaPath">Path of the media file.</param>
    /// <returns>The title, or null.</returns>
    private string? EpisodeTitleOf(string? mediaPath)
    {
        if (string.IsNullOrWhiteSpace(mediaPath))
        {
            return null;
        }

        try
        {
            var item = _libraryManager.FindByPath(mediaPath, false);
            string? name = item?.Name?.Trim();
            if (string.IsNullOrWhiteSpace(name) || EpisodenPlatzhalter.IsMatch(name))
            {
                return null;
            }

            return name;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug("[Sub Scribe] no episode title for {Path}: {Msg}", mediaPath, ex.Message);
            return null;
        }
    }

    private static readonly System.Text.RegularExpressions.Regex EpisodenPlatzhalter = new(
        @"^(episode|folge|ep\.?)\s*\d+$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// F-M687 (formerly F-M643): the finished container goes as a REQUEST to the engine — the same path
    /// for every source of the pack. The coordinator has collected and built; here stands what only the RUN
    /// knows: the series title, the year of first airing, the number of the site and the gates of the
    /// source. What the source needs for its payload is said by its CAPABILITY
    /// (<see cref="Sources.SourceCapabilities.TakesPrebuiltPack"/>), not by its name.
    /// <para>
    /// The order is that of the single upload (F-M501/F-M608): switch of the source, language of the
    /// site, TMDb requirement, closed title, title ladder, then the request. A container for which
    /// one of these questions says „no" is NOT sent and also not booked as a failure — the
    /// reason travels back as <see cref="Sources.SourcePackRequest.Refusal"/> and stands as one line
    /// in the log.
    /// </para>
    /// <para>
    /// `hi` travels along as a field of the WHOLE container: the collector forms one
    /// pack per (language, variant), so a container is never half HI (F-M641).
    /// </para>
    /// </summary>
    /// <param name="plan">The collected container.</param>
    /// <param name="engine">The engine of the source it goes to.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The request, or a gate's no with its reason.</returns>
    private async Task<Sources.SourcePackRequest> PackRequestForAsync(
        SeasonPackCoordinator.PackPlan plan, Sources.ISourceEngine engine, CancellationToken ct)
    {
        var first = plan.Ordered[0];

        if (!engine.Capabilities.TakesPrebuiltPack)
        {
            // This source builds its container from the MEMBER files — the run passes them in
            // individually (name, episode, content), the source makes its pack out of them.
            return new Sources.SourcePackRequest(new Sources.SourceSendRequest
            {
                Bytes = Array.Empty<byte>(),
                FileName = plan.Name,
                Language = plan.Lang,
                HearingImpaired = plan.Hi,
                ReleaseName = plan.Name,
                Releases = plan.Releases,
                Quality = first.Quality,
                Framerate = first.Framerate ?? string.Empty,
                Target = new Sources.SourceSendTarget(
                    IsSeries: true,
                    ImdbId: plan.ImdbId,
                    TmdbId: first.TmdbId,
                    Season: plan.Season)
                {
                    // The episodes stand at the members; the range is their span.
                    Episode = plan.Ordered.Max(c => c.Episode),
                },
                AsPack = true,
                Members = plan.SubdlFiles
                    .Select((file, i) => new Sources.SourcePackMember(
                        file.FileName,
                        i < plan.Ordered.Count ? plan.Ordered[i].Episode : 0,
                        System.Text.Encoding.UTF8.GetBytes(file.Srt)))
                    .ToList(),
            });
        }

        // F-M495: the upload switch of the SOURCE, not that of the run. If tvst is not enabled for uploading,
        // no container is built — the collector then collected in vain, but
        // nothing left.
        if (!SourceAllowed(Configuration.SubtitleProvider.TvSubtitles))
        {
            return new Sources.SourcePackRequest(null, "second-source-switched-off");
        }

        // F-M538: the site does not carry this language — sending would be a refusal nobody
        // can explain.
        if (!Sources.SourceLanguages.NimmtSprache(
                Api.Endpoints.SourceOrder.KeyOf(Configuration.SubtitleProvider.TvSubtitles), plan.Lang))
        {
            return new Sources.SourcePackRequest(null, "second-source-no-language");
        }

        // F-M501: without a TMDb identifier there is no leading title — then nothing is guessed.
        if (string.IsNullOrWhiteSpace(first.TmdbId))
        {
            return new Sources.SourcePackRequest(null, "second-source-no-tmdb-id");
        }

        var series = await _tmdb.SeriesInfoAsync(first.TmdbId!, ct).ConfigureAwait(false);
        if (series is null)
        {
            return new Sources.SourcePackRequest(null, "second-source-no-series-record");
        }

        string tvstTitelId = !string.IsNullOrWhiteSpace(plan.ImdbId)
            ? plan.ImdbId
            : (first.TmdbId ?? first.MediaHash ?? string.Empty);

        // F-M608/F-M619: a title that was closed after two failures is not created
        // again — neither for an episode nor for a container.
        if (Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.IsClosed("tvsubtitles", tvstTitelId, out string tvstGesperrt)
            || _titelGeschlossen.Contains("tvsubtitles|" + tvstTitelId))
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe] season pack [{Lang}] {Imdb} S{Season}: title {Title} is closed ({Reason}), nothing sent (F-M643)",
                plan.Lang, plan.ImdbId, plan.Season, tvstTitelId,
                string.IsNullOrEmpty(tvstGesperrt) ? "closed in this run" : tvstGesperrt);
            return new Sources.SourcePackRequest(null, "second-source-title-closed");
        }

        // F-M734: the container arises from the episodes — the show number is not inside it, it
        // only addresses the season slot when SENDING. The build therefore only queries it in the stock now;
        // if it is missing, the request carries the title question (EnsureTitle) and the ladder runs in the send
        // (SeasonPackCoordinator, F-M608). Building for the bin thus happens ONCE: if the title is closed afterwards,
        // the lock check above stops the next run BEFORE the build.
        // F-M892: the stored number is checked against the year list before it leads; a wrong number is deleted.
        string? bekannteSerienId = await VerifiedTvstShowIdAsync(
            first.MediaHash, first.Item?.Path, series.Name, series.FirstAirYear, ct).ConfigureAwait(false);

        // F-M641: the season slot is episode=0 — that is not an episode without a number, but the season.
        // The container is ONE zip; the pack name stands in the release field (it is the only name the
        // site has for it), the comment names the season (UploadComment.Season), the year is that
        // of the FIRST AIRING (F-M574).
        return new Sources.SourcePackRequest(new Sources.SourceSendRequest
        {
            Bytes = plan.TvstZip ?? Array.Empty<byte>(),
            FileName = plan.Name + ".zip",
            Language = plan.Lang,
            HearingImpaired = plan.Hi,
            ReleaseName = plan.Releases[0],
            Releases = plan.Releases,
            Quality = Api.TvSubtitlesClient.RipFromQuality(plan.Ordered[0].Quality),
            Comment = Api.Endpoints.UploadComment.Season(
                plan.ImdbId, first.TmdbId, plan.Season, series.Name, series.FirstAirYear ?? 0, plan.Releases[0]),
            Target = new Sources.SourceSendTarget(
                IsSeries: true,
                Title: series.Name,
                Year: series.FirstAirYear ?? 0,
                ImdbId: plan.ImdbId,
                TmdbId: first.TmdbId,
                Season: plan.Season,
                Episode: 0)
            {
                // F-M501: the number from the stock leads; if it is missing, the engine searches and creates it.
                MediaId = bekannteSerienId,
            },
            AsPack = true,

            // F-M734: the title question stands in the request — the container only goes out when the title stands.
            EnsureTitle = true,
            DryRun = _config.DryRun,
        });
    }

    /// <summary>
    /// F-M892/F-M1214: a stored tvst show number is checked against the site's year list before it is used.
    /// If the stored number does not start in our year, it is deleted from the store and the caller
    /// must resolve the show as if no number were stored.
    /// </summary>
    private async Task<string?> VerifiedTvstShowIdAsync(
        string? mediaHash, string? mediaPath, string? title, int? year, CancellationToken ct)
    {
        string? stored = !string.IsNullOrEmpty(mediaHash)
            ? Registry.GetMedia(mediaHash!)?.TvstShowId
            : Registry.TvstShowIdAtPath(mediaPath);
        if (string.IsNullOrWhiteSpace(stored)
            || !int.TryParse(stored, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)
            || id <= 0)
        {
            return null;
        }

        if (year is not int unser || string.IsNullOrWhiteSpace(title))
        {
            // Without a known year we cannot verify — keep the stored value.
            // Creation itself is blocked by TvstShowLookup for unknown years (F-M1214-Nachtrag 2).
            return stored;
        }

        try
        {
            var jahre = await _tvstClient.ShowYearsAsync(ct).ConfigureAwait(false);
            if (jahre.TryGetValue(id, out ShowYears? eintrag))
            {
                if (unser == eintrag.First)
                {
                    return stored;
                }

                _logger.LogWarning(
                    "[tvsubtitles] stored show {Id} for \"{Name}\" starts in {First}, not {Year} — deleting from store (F-M892, F-M1214)",
                    id, title, eintrag.First, unser);
                if (!_config.DryRun)
                {
                    Registry.MarkAndFlush(() => Registry.ClearTvstShowId(mediaHash, mediaPath));
                }

                return null;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                "[tvsubtitles] could not verify stored show {Id} against year list: {Msg} (F-M892)", id, ex.Message);
        }

        // Verification impossible or id not in the year list: keep the stored value so the engine
        // can still use it and apply its own refusal rule if necessary.
        return stored;
    }

    private async Task<UploadResult> SendToTvSubtitlesAsync(
        string srtContent, string neutralName, string lang, string releaseName, string quality,
        string? imdbId, string? tmdbId, bool isSeries, int season, int episode, bool hearingImpaired,
        string? mediaHash, string? mediaPath, CancellationToken ct)
    {
        if (!isSeries || season <= 0 || episode <= 0)
        {
            return UploadResult.Skipped("second-source-episodes-only");
        }

        // F-M538: the site does not carry this language — so it is not sent AND not booked as a
        // failure. Before, the endpoint answered „not accepted", the chain made
        // a Failed out of it, and the log reported for the same pair in every run
        // „UPLOAD FAILED …: tvsubtitles.net has no language 'HR'".
        if (!Sources.SourceLanguages.NimmtSprache(
                Api.Endpoints.SourceOrder.KeyOf(Configuration.SubtitleProvider.TvSubtitles), lang))
        {
            LogUtil.PerItem(_config.LogMode, _logger,
                "[tvsubtitles] {Name} [{Lang}] — skipped: the site has no such language (F-M538)",
                neutralName, lang);
            return UploadResult.Skipped("second-source-no-language");
        }

        // F-M501: without a TMDb identifier there is no leading title — then nothing is guessed.
        if (string.IsNullOrWhiteSpace(tmdbId))
        {
            LogUtil.PerItem(_config.LogMode, _logger,
                "[tvsubtitles] {Name} [{Lang}] — skipped: no TMDb id, so there is no leading title (F-M501)",
                neutralName, lang);
            return UploadResult.Skipped("second-source-no-tmdb-id");
        }

        var series = await _tmdb.SeriesInfoAsync(tmdbId!, ct).ConfigureAwait(false);
        if (series is null)
        {
            LogUtil.PerItem(_config.LogMode, _logger,
                "[tvsubtitles] {Name} [{Lang}] — skipped: TMDb answered no series record for {Tmdb} (F-M501)",
                neutralName, lang, tmdbId);
            return UploadResult.Skipped("second-source-no-series-record");
        }

        // F-M608: the same ladder for the series — create, search, 2/4/8 s, after the fourth
        // failure all pairs of this series are closed.
        string tvstTitelId = !string.IsNullOrWhiteSpace(imdbId) ? imdbId! : (tmdbId ?? mediaHash ?? string.Empty);
        string tvstGesperrt = string.Empty;
        // F-M1192: same rule as at the film address — the end of the third pause is the mark.
        if (Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.GivenUpWithoutId("tvsubtitles", tvstTitelId))
        {
            LogUtil.PerItem(_config.LogMode, _logger,
                "[tvsubtitles] {Name} [{Lang}] — 1, 7 and 30 days waited and the site still names no show id — the pair counts as never uploaded (F-M1192)",
                neutralName, lang);
            return UploadResult.AcceptedWithoutId("second-source-show-never-uploaded");
        }

        bool tvstAusStore = Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.IsClosed("tvsubtitles", tvstTitelId, out tvstGesperrt);
        bool tvstTitelZu = _titelGeschlossen.Contains("tvsubtitles|" + tvstTitelId) || tvstAusStore;
        LogUtil.PerItem(_config.LogMode, _logger,
            "[tvsubtitles] title {Title}: store says closed={Closed} (\"{Reason}\"), run memo={Memo} (F-M619)",
            tvstTitelId, tvstAusStore, tvstGesperrt, _titelGeschlossen.Contains("tvsubtitles|" + tvstTitelId));
        if (tvstTitelZu)
        {
            if (string.IsNullOrEmpty(tvstGesperrt))
            {
                tvstGesperrt = "closed in this run";
            }

            LogUtil.PerItem(_config.LogMode, _logger,
                "[tvsubtitles] {Name} [{Lang}] — title {Title} is paused after repeated failed creations ({Reason}), nothing asked until the pause ends (F-M608, F-M771)",
                neutralName, lang, tvstTitelId, tvstGesperrt);
            return UploadResult.Skipped("second-source-title-closed");
        }

        // F-M734: title and send are ONE request — as with the film address. If the series is missing, the
        // engine creates it on the site (EnsureTitle) and reports what happened; the identifier is written by the
        // PIPELINE into the stock. The ladder (F-M608) repeats only as long as nothing was sent: the
        // engine aborts before the send if the title does not stand.
        // F-M892: the stored number is checked against the year list before it leads; a wrong number is deleted.
        string? bekannteSerienId = await VerifiedTvstShowIdAsync(
            mediaHash, mediaPath, series.Name, series.FirstAirYear, ct).ConfigureAwait(false);

        var (answer, tvstGelungen, tvstGeschlossen) = await MitTitelLeiterAsync(
                "tvsubtitles",
                tvstTitelId,
                () => SendAsync(
                    Configuration.SubtitleProvider.TvSubtitles,
                    new Sources.SourceSendRequest
                    {
                        Bytes = System.Text.Encoding.UTF8.GetBytes(srtContent),
                        FileName = neutralName,
                        Language = lang,
                        HearingImpaired = hearingImpaired,
                        ReleaseName = SeasonPack.ReleaseGroup(releaseName) ?? string.Empty,
                        Quality = Api.TvSubtitlesClient.RipFromQuality(quality),
                        EpisodeTitle = EpisodeTitleOf(mediaPath),
                        Comment = Api.Endpoints.UploadComment.Series(
                            imdbId, tmdbId, season, episode, series.Name, EpisodeTitleOf(mediaPath),
                            series.FirstAirYear ?? 0, releaseName),
                        Target = new Sources.SourceSendTarget(
                            IsSeries: true,
                            Title: series.Name,
                            Year: series.FirstAirYear ?? 0,
                            ImdbId: imdbId,
                            TmdbId: tmdbId,
                            Season: season,
                            Episode: episode)
                        {
                            // F-M501: the number from the stock leads — no second search in the send.
                            MediaId = bekannteSerienId,
                        },
                        AsPack = false,

                        // F-M734: the title question stands in the request.
                        EnsureTitle = true,
                        DryRun = _config.DryRun,
                    },
                    ct),
                a => a.Title.Resolved,
                a => a.Title.Reason ?? a.Reason,
                a => a.Title.Settled,
                a => a.Title.State == Sources.SourceTitleState.Unclear,
                () => { },
                ct)
            .ConfigureAwait(false);

        if (!answer.Title.Resolved && !answer.Title.Settled)
        {
            // F-M610: only a content-level no closes the title. Without a verdict everything stays open.
            if (!tvstGeschlossen)
            {
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[tvsubtitles] {Name} [{Lang}] — title {Title} got no verdict after the ladder ({State}), nothing closed (F-M610)",
                    neutralName, lang, tvstTitelId, answer.Title.State);
                return UploadResult.NoVerdict("second-source-title-no-verdict");
            }

            _titelGeschlossen.Add("tvsubtitles|" + tvstTitelId);
            Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.Close(
                "tvsubtitles", tvstTitelId, answer.Title.State.ToString());
            LogUtil.PerItem(_config.LogMode, _logger,
                "[tvsubtitles] {Name} [{Lang}] — title {Title} could not be created and found after the ladder ({State}), nothing sent (F-M608)",
                neutralName, lang, tvstTitelId, answer.Title.State);
            return UploadResult.Skipped("second-source-title-closed");
        }

        if (answer.Title.Settled)
        {
            // F-M1192: same rule as at the film address — a show the site accepted without naming an id is
            // paused 1, 7, 30 days instead of being closed, and only after the ladder is spent does the pair
            // count as never uploaded (see the gate above).
            Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.CloseWithoutId(
                "tvsubtitles", tvstTitelId, answer.Title.State.ToString());
            LogUtil.PerItem(_config.LogMode, _logger,
                "[tvsubtitles] {Name} [{Lang}] — created, the id is not readable ({State}); the next attempt waits 1, 7 and 30 days (F-M1192)",
                neutralName, lang, answer.Title.State);
            return UploadResult.NoVerdict("second-source-show-id-not-readable");
        }

        // The title stands and the identifier is there: it belongs in the stock.
        if (!_config.DryRun
            && answer.Title.TitleId is { Length: > 0 } neueSerienId
            && int.TryParse(neueSerienId, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int serienNummer)
            && serienNummer > 0)
        {
            Registry.MarkAndFlush(() => Registry.SetTvstShowId(mediaHash, mediaPath, serienNummer));
            LogUtil.PerItem(_config.LogMode, _logger,
                "[tvsubtitles] {Name} [{Lang}] — show {Id} written to the store (F-M501/F-M734)",
                neutralName, lang, serienNummer);
        }

        // LOGGING.md 1.9/1.11: no empty suffix and no quoted word — two templates
        // instead of an appended empty string, `:l` prints the word without quotation marks.
        LogUtil.PerItem(_config.LogMode, _logger,
            string.IsNullOrEmpty(answer.Reason)
                ? "[tvsubtitles] {Name} [{Lang}] — {Result:l}"
                : "[tvsubtitles] {Name} [{Lang}] — {Result:l}: {Reason}",
            neutralName, lang,
            answer.Ok ? "sent" : (answer.Verdict == Api.UploadVerdict.Refused ? "refused" : "no answer"),
            answer.Reason);
        LogUtil.PerItem(_config.LogMode, _logger,
            "[tvsubtitles] id of our upload: {Id}", answer.SourceId ?? "none — we write our own marker (F-M612)");

        return answer;
    }

    /// <summary>
    /// F-M495 (operator order 15.11.2026: „both endpoints one after another, in the configured
    /// order, and before the start of each endpoint its toggle"): ONE checkpoint for „may this
    /// source upload now".
    ///
    /// The upload no longer chooses its target at the start of the run (the old `vonZweiter` knew
    /// exactly one source); it goes through the sources one after another. That would mean reading the toggle at three
    /// places — chain, gate and collection stage —, and the next place forgets it. So
    /// all three ask this method and read the switch nowhere else.
    /// </summary>
    /// <param name="provider">The source that should upload.</param>
    /// <returns>True when this source is enabled via the upload switch.</returns>
    /// <summary>
    /// F-M713 (operator announcement 22.11.2026: „Only subdl drops out"): the switch of the source AND — whether it
    /// still plays along in this run. An exhausted SubDL account takes only SubDL out of the run; the
    /// remaining sources keep sending, because their send uses no SubDL quota.
    /// </summary>
    private bool SourceAllowed(Configuration.SubtitleProvider provider) =>
        SourceAllowed(Api.Endpoints.Provenance.Name(provider));

    /// <summary>
    /// F-M769: the key of the main search — the source whose account carries quota and hourly cap
    /// (capability <see cref="Sources.SourceCapabilities.IsMainSearch"/>). Where the run so far
    /// said „SubDL drops out", it now says „the main search drops out".
    /// </summary>
    private string MainSearchKey => _sources.MainSearch?.Capabilities.Key ?? string.Empty;

    /// <summary>
    /// F-M769: the same switch with the source key. What is asked is the capability of the ENGINE
    /// (<see cref="Sources.SourceCapabilities.UploadEnabled"/>): the source says itself whether it may, and
    /// the legacy value of the configuration is mapped onto it in <see cref="Sources.SourceSwitches"/>.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <returns>True when this source may send in this run.</returns>
    // F-M1170: a source that ran into its client timeout is out for the rest of this run — the shared
    // list in SourceTraffic carries that, so every path (single track, title ladder, pack) sees it.
    private bool SourceAllowed(string key) => _sources.UploadOn(key) && !_quellenAus.Contains(key) && !Sources.SourceTraffic.IsOutForRun(key);

    /// <summary>F-M769: the capabilities of the source of a stored provider (switches, readiness, peculiarities).</summary>
    /// <param name="provider">The provider.</param>
    /// <returns>The capabilities; an empty one when this version does not build the source.</returns>
    private Sources.SourceCapabilities CapsOf(Configuration.SubtitleProvider provider)
        => _sources.Capabilities(Api.Endpoints.Provenance.Name(provider))
            ?? Sources.SourceRegistry.Seat(Api.Endpoints.Provenance.Name(provider))
            ?? new Sources.SourceCapabilities();


    /// <summary>
    /// F-M465: which sources of THIS run have a follow-up? What is asked is the capability
    /// (<see cref="Sources.SourceCapabilities.CanPostprocess"/>) — no source name — and the switch of the
    /// source, because a switched-off source is not part of the run.
    /// </summary>
    /// <returns>The keys of the sources with a follow-up; empty when none is among them.</returns>
    private List<string> PostprocessingSources() =>
        _sources.With(c => c.CanPostprocess)
            .Select(engine => engine.Capabilities.Key)
            .Where(key => SourceAllowed(key))
            .ToList();

    /// <summary>
    /// F-M721: the mark of THIS track position at a source — likewise with a key, so that the gate
    /// does not have to know any source (F-M669: the mark of this position, not that of any track of the same
    /// language).
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <param name="mediaHash">The hash of the media file.</param>
    /// <param name="position">The position of the track.</param>
    /// <param name="lang">The language.</param>
    /// <param name="hearingImpaired">Is it the hearing-impaired version?</param>
    /// <returns>True when this source already has the text at this position.</returns>
    private bool AlreadyAt(string key, string? mediaHash, int position, string lang, bool hearingImpaired)
        => Api.Endpoints.Provenance.Provider(key) is { } provider
            && Registry.IsUploadedToPosition(mediaHash, position, lang, hearingImpaired, provider);

    /// <summary>F-M713: sources that dropped out in THIS run (quota, key). The next run asks them again.
    /// F-M769: kept as keys — what a source IS, not what it is called.</summary>
    private readonly HashSet<string> _quellenAus = new(StringComparer.Ordinal);

    /// <summary>
    /// F-M1224: content hashes accepted for the current item. Cleared at the start of every item,
    /// filled when a candidate is accepted, and checked before sending. Two tracks with identical
    /// text inside the same medium therefore get only one upload; the second receives the same receipt.
    /// </summary>
    private readonly Dictionary<string, (Configuration.SubtitleProvider? Source, string? SourceId, DateTime At)> _itemGedaechtnis = new();

    /// <summary>
    /// F-M499 (measured 15.11.2026, 16:17): the sources that really appear in THIS run — the
    /// double question „switch AND configuration", which the chain also asks before the start of every source
    /// (<see cref="SourceAllowed"/>, F-M477, and <see cref="Configuration.PluginConfiguration.IsConfiguredForUpload"/>,
    /// F-M497).
    /// <para>
    /// It stands here ONCE, because the head of the run needs it for the question „is this file done for all
    /// sources" and the chain for the question „who gets this subtitle". Two
    /// enumerations of the same condition would be two truths: the head could put a file aside as
    /// done because a source is missing that the chain would very well ask.
    /// </para>
    /// <para>
    /// In the dry run the configuration question does NOT apply (F-M496): it makes no call and therefore
    /// needs no credentials — it only shows what a real run would do.
    /// </para>
    /// <para>
    /// F-M509: the media kind cuts out the address of the other kind — series go to
    /// tvsubtitles.net, films to moviesubtitles.org. Without this cut the respectively foreign
    /// address would stand in the file as an „open source" and the file would never be done. If the media kind is not
    /// known (<c>null</c>), both addresses stay: better one line too many than a file
    /// that counts as done although one source does not have it yet.
    /// </para>
    /// </summary>
    /// <param name="isSeries">True for a series, false for a film, null when not (yet) known.</param>
    /// <returns>The sources of this run, in the order in which they appear.</returns>
    /// <summary>
    /// F-M550: the name of the source that answered. If the result knows none (no send
    /// succeeded), it says "no source answered" — nothing is guessed.
    /// </summary>
    /// <param name="result">The upload result.</param>
    /// <returns>The source's log name.</returns>
    private static string QuellName(UploadResult result) =>
        result.Source is { } quelle
            ? Api.Endpoints.Provenance.Name(quelle)
            : "no source answered";

    private List<Configuration.SubtitleProvider> UploadSources(bool? isSeries) =>
        UploadSourceOrder(isSeries)
            .Where(SourceAllowed)
            .Where(quelle => _config.DryRun || CapsOf(quelle).ReadyForUpload)
            .Where(QueuedForSource)
            .ToList();

    /// <summary>
    /// F-M546: has this source queued the current item? Without a report (or in a run without a
    /// queue per source) everything stays as before — the narrowing may only omit what was not
    /// wanted anyway, never a source that requested the item.
    /// </summary>
    /// <param name="quelle">The source in question.</param>
    /// <returns>True when this source may work on the current item.</returns>
    private bool QueuedForSource(Configuration.SubtitleProvider quelle) =>
        _queuedSourcesForItem == null || _queuedSourcesForItem.Contains(quelle);

    /// <summary>
    /// F-M496 (operator order 15.11.2026): the order in which the chain asks the sources —
    /// the configured download order, because there is no separate setting for the upload
    /// (F-M495). It stands here ONCE, because the dry run needs it as well: two
    /// enumerations of the same order would be two truths, and the dry run would eventually
    /// tell it differently than the real run takes it.
    /// </para>
    /// <para>
    /// F-M504 (user addition 15.11.2026: „A third to nth source is likewise conceivable"): the
    /// order comes from <see cref="Api.Endpoints.SourceOrder"/> and no longer from a
    /// two-value comparison. Until now an array with exactly two sources stood here; a third source
    /// would never have appeared in it. The chain itself already ran over the list — it thus took the new
    /// source along without a change.
    /// </para>
    /// <para>
    /// F-M509 (operator clarification 15.11.2026: „Tvst is splitted into tvst and moviesub itself"): the
    /// order applies at FAMILY level. „tvst first" means tvsubtitles.net first for a series
    /// and moviesubtitles.org first for a film; SubDL follows in both cases. The list therefore has
    /// exactly two entries in every media kind, and the media kind chooses the address of the family
    /// (<see cref="Api.Endpoints.SourceOrder.ForMedia"/>) — no third position in the order and
    /// no third setting.
    /// </para>
    /// <para>
    /// F-M508: the list is narrowed to the sources for which an UPLOAD endpoint exists
    /// (<see cref="Api.Endpoints.SubtitleEndpointCatalog.HasUploadPath"/>). The upload of the film address
    /// has been wired since stage 2b — so it stands here when its media kind applies, and the
    /// switch of the source decides whether it appears (and that is off by default).
    /// </para>
    /// </summary>
    /// <param name="isSeries">True for a series, false for a film, null when not known.</param>
    /// <returns>The sources in the order in which they appear — without sources that have no upload path.</returns>
    private Configuration.SubtitleProvider[] UploadSourceOrder(bool? isSeries)
    {
        // F-M698: the order comes from the stored list (any number of sources), no longer
        // from two values. If the media kind is unknown, both kinds count — every source once.
        // F-M769: the question „can this source upload at all" is its capability (CanUpload),
        // not an enumeration of names in a catalogue.
        IEnumerable<Sources.ISourceEngine> reihe = isSeries is { } art
            ? Api.Endpoints.SourceOrder.Engines(_sources, _config, art)
            : Api.Endpoints.SourceOrder.Engines(_sources, _config, isSeries: true)
                .Concat(Api.Endpoints.SourceOrder.Engines(_sources, _config, isSeries: false))
                .DistinctBy(engine => engine.Capabilities.Key);

        return reihe
            .Where(engine => engine.Capabilities.CanUpload)
            .Select(engine => Api.Endpoints.Provenance.Provider(engine.Capabilities.Key))
            .Where(provider => provider is not null)
            .Select(provider => provider!.Value)
            .ToArray();
    }

    /// <summary>
    /// F-M489: has ANY upload source still to get this pair? Asked per source, because a tvst upload must
    /// not keep the pair out of a SubDL upload and vice versa. Provenance is unknown at collection time
    /// without hashing the content, and unknown provenance is allowed everywhere (F-M487) — that is the
    /// safe direction here: it can only make the pair look MORE in need, never less.
    /// <para>
    /// F-M508: the film address of the family is asked too. It is the third source in the gate, not in
    /// the order: the order orders two sources (SubDL and the family), the gate asks every
    /// address that can upload in this build.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="language">Language code.</param>
    /// <param name="hearingImpaired">HI flag of the pair.</param>
    /// <param name="isSeries">True for a series: then only the series address of the family counts.</param>
    /// <returns>True when at least one enabled source that could take it does not have it yet.</returns>
    /// <summary>
    /// F-M586 (operator order 17.11.2026: „The track should then be closed for tvsubtitles or mst,
    /// the pair. Unsupported language or so"): does this source carry the language at all?
    /// <para>
    /// The two sites of the family each have their own language set, and a code the form does not
    /// know falls back to the first entry there (the upload lands as English, F-M480/F-M538).
    /// tvsubtitles.net offers 24 languages; Norwegian, Slovak and Estonian are not among them
    /// (measured 17.11.2026 on the <c>setlang</c> select of both sites and on the flag files).
    /// SubDL carries no such table in the plugin and therefore gets no restriction.
    /// </para>
    /// <para>
    /// The question is a pure property of language and source — no switch, no store, no
    /// provenance. It may therefore be asked everywhere a source is counted as „still wants
    /// this"; before, tvsubtitles stood in the DUE line for Norwegian in every run.
    /// </para>
    /// </summary>
    /// <param name="quelle">The source.</param>
    /// <param name="language">Language of the pair.</param>
    /// <param name="isSeries">True for a series, false for a film, null when unknown.</param>
    /// <returns>True when the source can accept this language.</returns>
    /// <remarks>
    /// F-M735: the language question goes to the SOURCE (via its information), no longer to the HTTP client
    /// by name. SubDL carries no list and is therefore open by itself; the two sites each carry
    /// a closed one and say no for the unknown.
    /// </remarks>
    public static bool NimmtSprache(Configuration.SubtitleProvider quelle, string? language, bool? isSeries)
    {
        // F-M509: a source that does not serve a media kind does not accept its languages. If the
        // media kind is unknown, every source that carries the language counts — that can at most count a source
        // as open LONGER, never wrongly close one.
        // F-M769: both halves are capabilities of the source (language information and media kinds), not
        // two names with one special rule each.
        Sources.SourceCapabilities seat = Sources.SourceRegistry.Seat(Api.Endpoints.SourceOrder.KeyOf(quelle))
            ?? new Sources.SourceCapabilities { Key = Api.Endpoints.SourceOrder.KeyOf(quelle), ServesSeries = true, ServesMovies = true };

        bool medienart = isSeries is not { } art || seat.Serves(art);
        return medienart && Sources.SourceLanguages.NimmtSprache(seat.Key, language);
    }

    private bool AnyUploadSourceStillWants(
        string? mediaHash, string language, bool hearingImpaired, bool isSeries, int? subPos = null)
    {
        // F-M905 (operator order 05.12.2026: „Build"): a placeholder is NO language. `und` is the
        // ISO 639-3 code for „undetermined"; `UN` does not exist as a language code, the plugin only carries it
        // internally so that the placeholder passes through the conversion. No source can carry „UN", so
        // this question must not answer „nobody wants it" for it — otherwise the track falls out
        // before anyone knows its language (measured 05.12.2026 on 12.12.12.S01E05: 43 tracks, 43x
        // „no source asks for this pair", 0 sends). The answer is: leave it open. The run
        // detects the language afterwards and asks again with it (UploadPipeline, after the extraction).
        if (IstSprachPlatzhalter(language))
        {
            return true;
        }

        return
        // F-M580 (operator order 17.11.2026: „It is a verdict, close the pair."): a stored
        // verdict is a final state — also for a SIDECAR file whose verdict hangs on the content and
        // not on a position. Without this line a file whose only candidate had long been refused as
        // „identical subtitle already known" stayed „still open" forever, was gone through again in every run
        // and counted the same verdict again as „stopped before sending"
        // (measured 17.11.2026: Best.Medicine.S02E06, five times the same sequence).
        !Registry.PairIsDecided(mediaHash, language, hearingImpaired)
        // F-M581 (operator approval 17.11.2026): this question now checks only the EVIDENCE. Until here it
        // additionally asked queue (F-M546) and language set of the site (F-M538) — and thereby answered „nobody
        // wants it" even when only the queue was empty or the language unknown on the site. The
        // caller wrote that answer into the store as `duplicate-self-echo` („already uploaded"), and
        // because „rejected" is a final state, the pair was closed forever with it. Measured 17.11.2026:
        // 700 such rows on 43 files, for Invasion S01E03/04/08 38 tracks each (ET, HR, ES …) — whole
        // files „done" without a single send; 5,114 such rows in the store.
        // Queue and language set belong in the CHAIN: the chain checks both itself before it lets a source
        // appear (QueuedForSource in the enqueuer, the language information of the source in SendToTv/
        // SendToMsub, F-M538).
        // F-M721: here too no enumeration — the media kind and the language are asked per engine by the gate,
        // the targets come from the registry.
        && Api.Endpoints.UploadGate.Decide(
            origin: null,
            Api.Endpoints.UploadGate.TargetsFrom(
                _sources,
                isSeries,
                switchedOn: SourceAllowed,
                // F-M509: only the address of the family that carries THIS media kind can want anything —
                // the media kind itself filters TargetsFrom via the engine's information.
                alsoTakes: key => Api.Endpoints.Provenance.Provider(key) is { } quelle
                    && NimmtSprache(quelle, language, isSeries),
                // F-M669: with a position it asks THIS track; without one (sidecar, pair head) it stays the
                // pair question.
                alreadyThere: key => Api.Endpoints.Provenance.Provider(key) is { } quelle
                    && Marke(quelle, mediaHash, language, hearingImpaired, subPos)))
        .SkipReason is null;
    }

    /// <summary>
    /// F-M905: does the language carry only a placeholder? <c>und</c> (ISO 639-3, „undetermined"), the empty
    /// identifier and the internal <c>UN</c> all say the same: the language is not known yet.
    /// </summary>
    private static bool IstSprachPlatzhalter(string? language) =>
        string.IsNullOrWhiteSpace(language)
        || language.Equals("UN", StringComparison.OrdinalIgnoreCase)
        || language.Equals("und", StringComparison.OrdinalIgnoreCase)
        || language.Equals("undefined", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// F-M584 (operator order 17.11.2026: „Then again compare only for the own source"):
    /// a stored refusal blocks a track only when it applies to THIS source.
    /// <para>
    /// <c>duplicate-self-echo</c> means „a source already has the pair". Until here the pack builder read
    /// only „rejected" and threw the track away — also for the source that does NOT have the pair. Measured
    /// 17.11.2026 on Hunting Alice Bell S01E01: the EN-HI track stood at tvsubtitles, was noted in the store as
    /// <c>duplicate-self-echo</c>, and the SubDL pack failed with „episode 1 cannot join" —
    /// although SubDL never got the episode.
    /// </para>
    /// <para>
    /// If any switched-on source still demands the pair (switch, media kind, evidence — F-M581),
    /// the track is available. Quality verdicts (too small, QA, pack carries it, language unknown,
    /// extraction failed) stay source-neutral and keep blocking for all.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Media hash of the file.</param>
    /// <param name="position">Index of the embedded text track.</param>
    /// <param name="language">Language of the pair.</param>
    /// <param name="hearingImpaired">HI flag of the pair.</param>
    /// <param name="isSeries">True for a series.</param>
    /// <returns>True when the refusal blocks the track for all sources.</returns>
    /// <param name="fuerPack">True when the question is asked for the SEASON PACK.</param>
    private bool SpurIstGesperrt(
        string? mediaHash, int position, string language, bool hearingImpaired, bool isSeries, bool fuerPack = false)
    {
        if (mediaHash is null)
        {
            return false;
        }

        string? reason = Registry.EmbedRejectedReason(mediaHash, position);
        if (reason is null)
        {
            return false;
        }

        // F-M585: the policy is „single when upload is on; pack when pack is on" — and an already
        // uploaded subtitle may ADDITIONALLY go into the pack once more. The two reasons that say exactly
        // that („already at a source") therefore do not block the pack. Everything else
        // (too small, QA, extraction failed, language table) stays blocked — there the content is missing.
        if (fuerPack
            && (reason == RejectReason.SelfEcho || reason == RejectReason.DuplicateContent))
        {
            return false;
        }

        if (reason == RejectReason.SelfEcho
            && AnyUploadSourceStillWants(mediaHash, language, hearingImpaired, isSeries, position))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// F-M585: does the season pack of this season carry the episode? Since F-M585 the pack evidence stands only
    /// in the <c>packs</c> row (PackId + <c>Episodes</c>), no longer on the episode row — the
    /// episode row is exclusively the single upload. That separates the two carriers and
    /// neither can declare the other as „already done".
    /// </summary>
    /// <param name="imdbId">Serien-IMDb.</param>
    /// <param name="season">Season.</param>
    /// <param name="language">Language of the pair.</param>
    /// <param name="hearingImpaired">HI-Variante.</param>
    /// <param name="episode">Folgennummer.</param>
    /// <returns>True when a pack of this season carries the episode.</returns>
    private bool CoveredByPack(string? imdbId, int season, string language, bool hearingImpaired, int episode)
    {
        if (string.IsNullOrWhiteSpace(imdbId) || season < 1 || episode < 1)
        {
            return false;
        }

        // F-M655: the source is named; the evidence counts when any source of the slot carries it.
        var pack = PackSlotSources()
            .Select(quelle => Registry.GetPack(imdbId, season, language, hearingImpaired, quelle))
            .FirstOrDefault(gefunden => gefunden is not null && !string.IsNullOrWhiteSpace(gefunden.Episodes));
        if (pack is null || string.IsNullOrWhiteSpace(pack.Episodes))
        {
            return false;
        }

        return pack.Episodes
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(x => int.TryParse(x, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int n) && n == episode);
    }

    /// <summary>
    /// F-M581: does ANY source demonstrably have this pair? Only then is „already up" a true
    /// statement and may stand in the store as <c>duplicate-self-echo</c>.
    /// </summary>
    private bool IrgendeineQuelleHat(
        string? mediaHash, string language, bool hearingImpaired, bool isSeries, int? subPos = null)
    {
        // F-M769: „does any source have this pair" runs via the SEATS: only a source that
        // serves the media kind and carries its own mark column can have something standing here.
        foreach (var seat in Sources.SourceRegistry.Seats)
        {
            if (!seat.CanUpload || !seat.Serves(isSeries)
                || Api.Endpoints.Provenance.Provider(seat.Key) is not { } quelle)
            {
                continue;
            }

            var spalten = MarkColumns(quelle);
            if (!spalten.Subdl && !spalten.Tvst && !spalten.Msub && !spalten.Os)
            {
                continue;
            }

            if (Marke(quelle, mediaHash, language, hearingImpaired, subPos))
            {
                return true;
            }

            // F-M1101 (operator 19.12.2026: „We do have a data field per track per source. What
            // is actually so incredibly difficult about tagging that as uploaded"): the evidence
            // stands PER SOURCE in the mark matrix. A loose subtitle file has no track position —
            // its evidence is written as a pair mark without a position (MarkSidecar, F-M669). The question
            // about the position alone never found it and sent the same content to the source again
            // (measured 19.12.2026: Frisco.King.S01E01 [ENG] went out twice, at 20:58 and 03:47, the
            // second copy was refused by SubDL as a duplicate). Hence the same store, second
            // view: position first, pair afterwards.
            if (subPos is not null && Marke(quelle, mediaHash, language, hearingImpaired, null))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// F-M1225: a self-echo position is not a rejection — it is the proof that the same (language,
    /// variant) pair is already uploaded. Copy the holding source's receipt to this position so the
    /// position becomes terminal and evidence-based clean-up leaves it alone.
    /// </summary>
    /// <param name="mediaHash">Media hash of the file.</param>
    /// <param name="subPos">Stream position for an embedded track; ignored for sidecars.</param>
    /// <param name="lang">Language code.</param>
    /// <param name="streamHi">HI variant of the track.</param>
    /// <param name="isSeries">True for series.</param>
    /// <param name="contentHash">Content hash for a sidecar; null for embedded tracks.</param>
    /// <param name="loosePath">Full sidecar path; null for embedded tracks.</param>
    /// <param name="forced">Forced flag for a sidecar; false for embedded tracks.</param>
    /// <param name="logFileName">File name to use in the log line.</param>
    private void SchliesseSelfEchoPosition(
        RunSummary summary, string? mediaHash, int subPos, string lang, bool streamHi, bool isSeries,
        string? contentHash = null, string? loosePath = null, bool forced = false,
        string? logFileName = null)
    {
        int position = contentHash != null ? SourceStore.SidecarPosition : subPos;
        var (halter, marke) = Registry.HoldingSourceAndMark(
            mediaHash, lang, streamHi, isSeries, position);

        if (halter is null || !marke.IsClosed)
        {
            summary.SkippedStreams++;
            LogUtil.PerItem(_config.LogMode, _logger,
                "[Sub Scribe] SKIP {File} [{Lang}] — duplicate-self-echo without holding mark, no verdict written",
                logFileName ?? Path.GetFileName(loosePath ?? "?"), lang);
            return;
        }

        summary.RejectedCandidates++; // F-M286: not counted as a new upload

        var spalten = MarkColumns(halter.Value);
        string? id = string.IsNullOrWhiteSpace(marke.UploadId) ? marke.SourceId : marke.UploadId;
        DateTime? closedAt = marke.ClosedAt;

        string? subdlId = spalten.Subdl ? id : null;
        string? tvstId = spalten.Tvst ? id : null;
        string? msubId = spalten.Msub ? id : null;
        string? osId = spalten.Os ? id : null;

        lock (_sofortMarkeLock)
        {
            if (loosePath != null)
            {
                Registry.MarkAndFlush(() => Registry.MarkSidecar(
                    contentHash, mediaHash ?? contentHash, lang, streamHi, forced,
                    SubtitleStatus.Uploaded,
                    fileName: Path.GetFileName(loosePath), path: loosePath,
                    subdlUploadId: subdlId,
                    tvSubtitlesUploadId: tvstId,
                    moviesubtitlesUploadId: msubId,
                    subdlUploadedAt: subdlId != null ? closedAt : null,
                    tvSubtitlesUploadedAt: tvstId != null ? closedAt : null,
                    moviesubtitlesUploadedAt: msubId != null ? closedAt : null,
                    osUploadId: osId,
                    osUploadedAt: osId != null ? closedAt : null));
            }
            else
            {
                Registry.MarkAndFlush(() => Registry.MarkEmbed(
                    mediaHash, subPos, lang, streamHi,
                    SubtitleStatus.Uploaded, contentHash: contentHash, forced: forced,
                    subdlUploadId: subdlId,
                    tvSubtitlesUploadId: tvstId,
                    moviesubtitlesUploadId: msubId,
                    subdlUploadedAt: subdlId != null ? closedAt : null,
                    tvSubtitlesUploadedAt: tvstId != null ? closedAt : null,
                    moviesubtitlesUploadedAt: msubId != null ? closedAt : null,
                    osUploadId: osId,
                    osUploadedAt: osId != null ? closedAt : null));
            }
        }

        LogUtil.PerItem(_config.LogMode, _logger,
            "[Sub Scribe] SKIP {File} [{Lang}] — duplicate-self-echo (pair already uploaded, HI={Hi}) — closed for good",
            logFileName ?? Path.GetFileName(loosePath ?? "?"), lang, streamHi);
    }

    /// <summary>
    /// F-M669: ONE place that asks the mark of a source with or without a position — the caller that
    /// has a position asks it; the one without (sidecar, pair head) asks the pair.
    /// </summary>
    private bool Marke(
        Configuration.SubtitleProvider provider, string? mediaHash, string language, bool hearingImpaired, int? subPos)
        => subPos is { } position
            ? Registry.IsUploadedToPosition(mediaHash, position, language, hearingImpaired, provider)
            : Registry.IsUploadedTo(mediaHash, language, hearingImpaired, provider);

    /// <summary>
    /// F-M500: what a settle verdict means for the candidate.
    /// </summary>
    private enum ContentSettle
    {
        /// <summary>No source evidence for the content: the refusal is written (source-neutral, F-M499).</summary>
        Reject,

        /// <summary>The content is at at least one source, and no open source may take it any more.</summary>
        Settled,

        /// <summary>
        /// The content is at one source, but another may take it and does not have it — the
        /// candidate is NOT settled and goes on to the chain.
        /// </summary>
        DueForAnotherSource
    }

    /// <summary>
    /// F-M500 (measured 15.11.2026, 16:24 in the live run): decides what a skip/settle reason does to
    /// a candidate — and that PER SOURCE.
    /// <para>
    /// The occasion: 27 embedded FR tracks ended as
    /// <c>"identical subtitle already uploaded earlier (F-M298)"</c>, because the content was at SubDL;
    /// tvsubtitles never got an attempt on those files, the run reported
    /// <c>"0 uploaded | 34 rejected, 61 stream(s) skipped"</c>. The verdict "already uploaded" was
    /// source-blind — it read <c>Status=Uploaded</c> and with that "uploaded somewhere".
    /// </para>
    /// <para>
    /// The rule stands here ONCE, because all four places (reject replay embedded and sidecar,
    /// QA dedupe, skip of the chain) ask the same question. In every case it writes exactly one row:
    /// if the content is at sources, the track becomes <c>uploaded</c> with THAT source of its mark
    /// (F-M488/F-M490) — a source without the content stays open. If it is nowhere, the
    /// source-neutral refusal remains (F-M499: a refusal is a verdict on the subtitle, not
    /// on the endpoint).
    /// </para>
    /// <para>
    /// "Open" means: switched on and configured (<see cref="UploadSources"/>, F-M496/F-M497),
    /// without the content, AND the provenance allows this source (<see cref="Api.Endpoints.Provenance.MayUpload"/>,
    /// F-M487). The provenance gate is only READ here, not rebuilt: a subtitle downloaded from SubDL
    /// stays <c>cross-source</c> at tvsubtitles and gets no attempt — not on
    /// this path either.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="isLoose">True for a sidecar, false for an embedded position.</param>
    /// <param name="subPos">Embedded stream position.</param>
    /// <param name="lang">Language code.</param>
    /// <param name="hearingImpaired">HI variant.</param>
    /// <param name="forced">Forced flag.</param>
    /// <param name="contentHash">Content hash of the text.</param>
    /// <param name="reason">Skip reason as reported.</param>
    /// <param name="fileName">Sidecar file name.</param>
    /// <param name="path">Sidecar full path.</param>
    /// <returns>The verdict and — for <see cref="ContentSettle.DueForAnotherSource"/> — the open sources.</returns>
    /// <param name="settleOnAnySkipReason">
    /// True at the place where the chain drops the candidate: there the reason is a SKIP reason
    /// (<c>already-uploaded:…</c>, <c>cross-source</c>, <c>not-configured</c>) and no verdict on the
    /// subtitle — it must not overwrite a demonstrably uploaded track as refused.
    /// <c>duplicate-remote</c> stays excepted: that is the server's verdict and source-neutral.
    /// </param>
    private (ContentSettle Verdict, string Open) SettleDuplicateContent(
        string? mediaHash, bool isLoose, int subPos, string lang, bool hearingImpaired, bool forced,
        string? contentHash, string? reason, string? fileName = null, string? path = null,
        bool settleOnAnySkipReason = false)
    {
        void WriteReject() => Registry.MarkAndFlush(() => Registry.RecordSkippedContent(
            mediaHash, isLoose, subPos, lang, hearingImpaired, forced, contentHash, reason,
            Array.Empty<Configuration.SubtitleProvider>(),
            fileName: fileName, path: path));

        // Only "duplicate-content" is a verdict on the CONTENT ("we already have this text").
        // Every other refusal — including the server's (duplicate-remote) — stays source-neutral.
        // At the end of the chain, by contrast, the reason is a SKIP reason and no verdict: there the evidence counts.
        bool inhaltSurteil = reason == RejectReason.DuplicateContent
            || (settleOnAnySkipReason && reason != RejectReason.DuplicateRemote);
        if (!inhaltSurteil || string.IsNullOrEmpty(contentHash))
        {
            WriteReject();
            return (ContentSettle.Reject, string.Empty);
        }

        // F-M509: here the media kind is not reliably known (the row can stem from a refusal
        // without TMDb resolution). It is not guessed: without it both addresses of the
        // family count. That can at most send a candidate FURTHER to the chain, never swallow evidence.
        // verschlucken.
        // F-M586: a source that does not carry this language at all is neither evidence nor an open source.
        // Before, tvsubtitles counted for Norwegian as „still wants this", and because „rejected" only takes effect after
        // the evidence, the pair stood in the DUE line again in every run (1,316 such lines,
        // 104 of them for Norwegian). Counted separately is WHO dropped out for language reasons: only then
        // does the verdict carry the reason `unsupported-language` instead of a content reason.
        var alleQuellen = UploadSources(isSeries: null);
        var quellen = alleQuellen
            .Where(quelle => NimmtSprache(quelle, lang, isSeries: null))
            .ToList();
        bool nurSpracheAusgeschlossen = quellen.Count < alleQuellen.Count;
        // Without a switched-on source there is no open one: then every evidence in the stock counts, so that a
        // run with the upload switched off does not refuse the content as "uploaded nowhere".
        var beleg = (quellen.Count > 0 ? quellen : UploadSourceOrder(isSeries: null).ToList())
            .Where(quelle => Registry.IsContentUploadedFor(contentHash, quelle))
            .ToList();

        if (beleg.Count == 0)
        {
            // F-M582 (operator order 17.11.2026: „It must be a duplicate at the same source. It should
            // be uploaded to tvst even if it is already present at subdl."): without evidence the text is
            // a duplicate for NO source — it is only „present again in this file". Before,
            // a source-neutral refusal was written here and the candidate dropped; with SubDL the
            // text was there, tvst never got it.
            // Now it holds: if any switched-on source may still take the text (provenance unknown),
            // the candidate goes to the chain. Only when no source MAY take it — provenance known
            // means: downloaded, goes up nowhere (F-M487) — is the pair decided.
            string? herkunftOhneBeleg = Registry.GetOrigin(contentHash).Origin;
            // F-M722: the provenance question applies equally to all sources — it is asked ONCE,
            // not per source (MayUpload no longer has a target parameter).
            var darfNoch = Api.Endpoints.Provenance.MayUpload(herkunftOhneBeleg)
                ? quellen.ToList()
                : new List<Configuration.SubtitleProvider>();
            if (darfNoch.Count > 0)
            {
                return (ContentSettle.DueForAnotherSource, string.Join(", ", darfNoch.Select(Api.Endpoints.Provenance.Name)));
            }

            // F-M586: if only the language remains as the reason, the verdict is called that way.
            if (nurSpracheAusgeschlossen)
            {
                reason = RejectReason.UnsupportedLanguage;
            }

            WriteReject();
            return (ContentSettle.Settled, string.Empty);
        }

        // The same provenance the chain also reads (F-M487) — here only as the question "may this source take it".
        string? herkunft = Registry.GetOrigin(contentHash).Origin;
        var offen = Api.Endpoints.Provenance.MayUpload(herkunft)
            ? quellen.Where(quelle => !beleg.Contains(quelle)).ToList()
            : new List<Configuration.SubtitleProvider>();

        var belegte = beleg.ToList();
        // F-M586: if the last open source drops out only because of its language list, the verdict carries
        // this reason — the pair is then decided for it, not „still open".
        if (offen.Count == 0 && nurSpracheAusgeschlossen)
        {
            reason = RejectReason.UnsupportedLanguage;
        }

        Registry.MarkAndFlush(() => Registry.RecordSkippedContent(
            mediaHash, isLoose, subPos, lang, hearingImpaired, forced, contentHash, reason, belegte,
            fileName: fileName, path: path));

        return offen.Count == 0
            ? (ContentSettle.Settled, string.Empty)
            : (ContentSettle.DueForAnotherSource, string.Join(", ", offen.Select(Api.Endpoints.Provenance.Name)));
    }
}
