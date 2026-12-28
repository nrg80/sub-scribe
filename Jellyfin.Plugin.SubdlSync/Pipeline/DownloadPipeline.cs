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
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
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
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;
using Movie = MediaBrowser.Controller.Entities.Movies.Movie;
using Jellyfin.Plugin.SubScribe.Data;

namespace Jellyfin.Plugin.SubScribe.Pipeline;

/// <summary>
/// F-M472: the season pack one episode was served from — the SAME release, its season, and the
/// episodes it still holds.
/// </summary>
/// <param name="SeriesId">Series the pack belongs to.</param>
/// <param name="ReleaseName">Release name as SubDL lists it.</param>
/// <param name="Season">Season the members share.</param>
/// <param name="Episodes">Episode numbers of the other members of the same release.</param>
internal sealed record PackCover(Guid? SeriesId, string ReleaseName, int Season, IReadOnlyCollection<int> Episodes);

/// <summary>
/// Download pipeline run summary ([D] F-M41).
/// </summary>
public class DownloadRunSummary
{
    /// <summary>F-M247: true when this run was a dry run — it searched and ranked but saved
    /// nothing. The statistics counters ignore everything a dry run produced; the run-end log
    /// line labels its numbers as hypothetical instead of claiming saves that never happened.</summary>
    public bool IsDryRun { get; set; }

    /// <summary>Gets or sets the number of downloaded subtitles.</summary>
    public int Downloaded { get; set; }

    /// <summary>
    /// F-M759: season packs downloaded in this run — counted per ARCHIVE. A zip is a season pack, so
    /// the subtitle it served is not counted again under <see cref="Downloaded"/>, and the further
    /// episodes taken from the same archive are not counted at all.
    /// </summary>
    public int SeasonPacksDownloaded { get; set; }

    /// <summary>
    /// F-M491: downloads that were kept but did NOT pass the alignment significance while auto-sync is on.
    /// The file exists, so it is a download; it is not a success, so the pair stays open (F-M452) and a
    /// later candidate gets its chance.
    /// </summary>
    public int DownloadedWithoutSignificance { get; set; }

    /// <summary>Gets or sets the number of failed downloads.</summary>
    public int Failed { get; set; }

    /// <summary>
    /// F-M283 (user decision 02.10.2026): there is no download mark any more, so there is nothing to
    /// invalidate or to withhold. `MarksInvalidated` and `MarksWithheld` are removed with their
    /// subject — a counter that reports on a construct which no longer exists reads as information
    /// while telling nobody anything. What the run reports instead is which items are open and which
    /// searches were asked for; see the run line below.
    /// </summary>

    /// <summary>F-M282: open required files seen in this run (regular + hearing-impaired data).</summary>
    public int OpenFilesSeen { get; set; }

    /// <summary>Gets or sets the number of languages reported "not available" for an item.</summary>
    public int NotAvailable { get; set; }

    /// <summary>F-M81z-2 (user decision 10.09.2026): run ended by hitting the daily
    /// quota (429) — a clean rescheduled stop, NOT a download failure. Surfaced as
    /// its own "quota" counter in the Task finished line.</summary>
    public int QuotaStopped { get; set; }

    /// <summary>F-M94h: run was not started because another run holds the global lock.</summary>
    public bool SkippedByLock { get; set; }

    /// <summary>Gets or sets the number of items skipped (no id, filters, no missing languages).</summary>
    public int SkippedItems { get; set; }

    // F-M24d: skip-reason counters for the aggregate log lines (one line per reason
    // class at run end, Normal mode too — not 284 per-item lines).

    /// <summary>
    /// F-M449: candidates dropped because they come from the machine-translation account while
    /// the switch `Allow AI translated subs` is off. Counted per CANDIDATE at the search result —
    /// before ranking, before any download unit is spent.
    /// </summary>
    public int AiUploaderFiltered { get; set; }

    /// <summary>
    /// F-M450: reports this run filed with SubDL about a subtitle that failed twice (naked finding,
    /// no measurement history). Only counted when SubDL answered success:true.
    /// </summary>
    public int Reported { get; set; }

    /// <summary>
    /// F-M450: reports that SubDL did not take — rate limited (429) or refused. The rows stay
    /// unreported, so the next run picks them up again; nothing is lost and nothing is re-sent twice.
    /// </summary>
    public int ReportsDeferred { get; set; }

    /// <summary>
    /// F-M504: items where NOT ONE of the asked sources had a candidate — the counter used to mean
    /// "SubDL had nothing", which read as a verdict on a source that had never been asked.
    /// </summary>
    public int SkippedNoCandidates { get; set; }


    /// <summary>Gets or sets the count of items skipped for id-less (hard IMDB match).</summary>
    public int SkippedNoId { get; set; }

    /// <summary>
    /// F-M980 (operator order 12.12.2026: "even with single subs a zip can carry more than one srt
    /// and so the file count and the sub count can drift apart"): the number of subtitles that sat
    /// in the saved SINGLE FILES. <see cref="Downloaded"/> counts files, this counter counts the
    /// subtitles inside them — the statistics show both as "files/subs".
    /// </summary>
    public int DownloadedSubs { get; set; }

    /// <summary>
    /// F-M980: the same for the season packs — the number of subtitles that sat in the saved archive
    /// (not the number of episodes served).
    /// </summary>
    public int SeasonPackSubs { get; set; }


    /// <summary>Gets or sets the count of items skipped by the skip filters (dir/file patterns).</summary>
    public int SkippedByFilter { get; set; }

    /// <summary>Gets or sets the count of items not due for refetch (F-M47 gap).</summary>
    public int SkippedNotDue { get; set; }

    /// <summary>
    /// F-M286: candidates this run FETCHED and then threw away — every reject path, not the QA
    /// gates alone. The four gates (language/structure/min-cues/runtime) are a subset; a candidate
    /// whose bytes arrived and were discarded for any other reason (no usable data, content already
    /// known, a hearing-impaired gate) belongs here too. Reconciles with the day's quota:
    /// requests = saved + rejected. A candidate that was never fetched (empty HI pool, candidates
    /// left untried by keep-best) is NOT counted — nothing was spent on it.
    /// </summary>
    public int RejectedCandidates { get; set; }

    /// <summary>
    /// F-M939 (operator order 09.12.2026: "a straight answer", after the question "there are 2 in the
    /// statistics"): why a candidate was rejected — one counter per reason.
    /// <para>
    /// <see cref="RejectedCandidates"/> is the sum and stays the sum; this breakdown answers
    /// the question the sum leaves open. Measured on 09.12.2026: the statistics showed 2, but
    /// neither of the two could be found in the log — three of the five counting sites wrote no line.
    /// </para>
    /// </summary>
    public Dictionary<string, int> RejectedByReason { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// F-M958 (operator order 10.12.2026, verbatim: "A download is something that was downloaded
    /// and is processed further … Here counted as pack and as single sub", and on the
    /// follow-up question which number should count: "Everything"): a download is the FETCH, not the
    /// save. Saved or rejected after processing is therefore the same event — what was paid for
    /// was the transfer. This number is the set of fetched single subtitles that were
    /// rejected; it feeds into the statistics' download counter.
    /// </summary>
    public int RejectedFetchedSingle { get; set; }

    /// <summary>
    /// F-M958: the same for a fetched season pack. One archive is one download, not 20.
    /// </summary>
    public int RejectedFetchedPacks { get; set; }

    /// <summary>
    /// F-M939: rejects a candidate and remembers the reason. Every counting site in the fetch goes
    /// through here, so the sum and the breakdown can never drift apart.
    /// </summary>
    /// <param name="reason">The reason, short and immutable (English, lower case).</param>
    /// <param name="count">How many candidates this reason matches.</param>
    public void Reject(string reason, int count = 1, bool fetched = true, bool isPack = false)
    {
        if (count <= 0)
        {
            return;
        }

        RejectedCandidates += count;
        if (fetched && count > 0)
        {
            // F-M958: only a fetch is a download. An id that the source already rejects as
            // unusable in the result list never came down and is not counted here.
            if (isPack)
            {
                RejectedFetchedPacks += count;
            }
            else
            {
                RejectedFetchedSingle += count;
            }
        }
        RejectedByReason[reason] = (RejectedByReason.TryGetValue(reason, out int bisher) ? bisher : 0) + count;
    }

    /// <summary>
    /// F-M958: what really came down and was rejected after processing — pack and
    /// single sub together. That is the number the statistics list as "of which rejected".
    /// </summary>
    public int RejectedFetched => RejectedFetchedSingle + RejectedFetchedPacks;

    /// <summary>
    /// F-M987: the number the statistics list as "downloaded" — ONE source for the running and the
    /// completed display.
    /// <para>
    /// F-M958 says since 10.12.2026: a download is the fetch, not the save; the
    /// reject line is a SUBSET of the download counters. The stored increment held to
    /// that, the running figure did not — it passed on only <see cref="Downloaded"/> (the
    /// saved ones) and next to it <see cref="RejectedCandidates"/> (which also holds never-fetched ones). On the
    /// page it then said "0 downloaded / 3 rejected", which is exactly the contradiction that F-M958(c)
    /// rules out.
    /// </para>
    /// </summary>
    /// <summary>F-M988: <see cref="Downloaded"/> counts since 12.12.2026 EVERY fetch, rejected ones
    /// included — the sum with the reject counters would count them twice.</summary>
    public int StatisticDownloaded => Downloaded;

    /// <summary>
    /// F-M987: the reject line of the statistics — only what really came down (F-M848), i.e. the
    /// subset of <see cref="StatisticDownloaded"/>.
    /// </summary>
    public int StatisticRejected => RejectedFetched;

    /// <summary>
    /// F-M987: the pack line of the statistics — kept plus rejected containers, because a container
    /// is ONE download (F-M958(b)).
    /// </summary>
    public int StatisticSeasonPacks => SeasonPacksDownloaded;

    /// <summary>F-M939: the breakdown as one sentence for the final line; empty means "none".</summary>
    /// <returns>The reasons, most frequent first.</returns>
    public string RejectReasonText()
        => RejectedByReason.Count == 0
            ? "none"
            : string.Join(", ", RejectedByReason
                .OrderByDescending(p => p.Value)
                .ThenBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => p.Key + " " + p.Value));

    /// <summary>
    /// F-M308: subtitles this run FITTED to their audio track. Counts the correction when it is
    /// APPLIED — a fit that was measured and then refused by its own deploy rule is not a fit.
    /// <para>
    /// F-M322 (operator order 08.10.2026): the operator's wording is that the statistics measure
    /// SUCCESSFUL auto-syncs only, so this counter covers the files that were really MOVED. A file
    /// the fit found nothing wrong with is NOT added here — it was not aligned, and counting it would
    /// make the row claim an alignment that never happened. Such files have their own counter
    /// (<see cref="AlreadyGoodAsDownloaded"/>).
    /// </para>
    /// </summary>
    public int FittedToAudio { get; set; }

    /// <summary>
    /// F-M913: how many of these fits were measured against the embedded subtitle — the
    /// audio was not in play then. The final line names both numbers, so that "fitted" no longer
    /// claims every fit read the audio.
    /// </summary>
    public int FittedToSubtitle { get; set; }

    /// <summary>
    /// F-M321/F-M322: files the fit found NOTHING WRONG WITH ("no proven gain"). They ARE the good
    /// version of their language, so they are not successful alignments — nothing was moved — and
    /// they are reported separately. The auto-sync light turns green for them because the work was
    /// done, while the statistics' alignment counter stays honest about what it counts.
    /// </summary>
    public int AlreadyGoodAsDownloaded { get; set; }

    /// <summary>
    /// F-M323: auto-sync measurements that FAILED — no ffmpeg, undecodable audio, a fit that threw.
    /// <para>
    /// Its own counter because the worker's row needs its own evidence: the row used to go red on
    /// <see cref="Failed"/>, which counts the DOWNLOAD's failures, so a network error on an
    /// unrelated subtitle painted the alignment red. A refusal is NOT counted here — declining a
    /// correction is an outcome, not a breakdown.
    /// </para>
    /// </summary>
    public int AutoSyncFailed { get; set; }

    /// <summary>
    /// F-M310: total milliseconds the run spent aligning subtitles to their audio. The counter
    /// above says HOW MANY were aligned; this says what the alignment COST, which is the number
    /// that tells whether the correction is a footnote or the bulk of a run's wall time.
    /// </summary>
    public long FitMsTotal { get; set; }

    /// <summary>
    /// User pressed the stop button during this run.
    /// </summary>
    public bool StopRequested { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the run ended because something inside it was
    /// cancelled — a request that ran into its timeout, or the watchdog (F-M1036). Deliberately NOT
    /// <see cref="StopRequested"/>: nobody pressed stop.
    /// </summary>
    public bool TimedOut { get; set; }

    // Id sanity-check / backfill counters (one aggregate line at run end).
    /// <summary>Searches where results[0] ids were compared against the searched ids.</summary>
    public int IdChecks { get; set; }

    /// <summary>Items dropped because SubDL's results[0] film disagrees with the searched id.</summary>
    public int IdMismatches { get; set; }

    /// <summary>Missing imdb/tmdb ids backfilled from SubDL's results[0] film header.</summary>
    public int IdBackfilledFromApi { get; set; }

    /// <summary>Items whose resolved id set contains an imdb id.</summary>
    public int IdImdbOk { get; set; }

    /// <summary>Items whose resolved id set contains a tmdb id.</summary>
    public int IdTmdbOk { get; set; }

    /// <summary>Items where the filename-based TMDB fallback resolved an id.</summary>
    public int IdResolvedFromFilename { get; set; }

    /// <summary>Gets or sets the count of items with no missing target languages.</summary>
    public int SkippedNothingMissing { get; set; }

    /// <summary>Gets or sets the number of media files processed.</summary>
    public int FilesSeen { get; set; }
}

/// <summary>
/// Download pipeline ([D] F-M41–M47): for every item in the selected libraries,
/// find missing target-language subtitles on SubDL, pick the best candidate
/// (release-score, F-M44), download it and place it next to the media file.
/// Uses the same API client, registry and language mapper as the upload pipeline (F-M37).
/// </summary>
/// <summary>
/// F-M1048: a slot in the download queue. It holds the id and the fields the
/// queue itself needs — sorting by date, queue filter, pack follow-ups. The
/// Jellyfin object is fetched per slot and released again with the loop iteration.
/// <para>
/// Before this, the whole selection sat in memory as a <c>List&lt;BaseItem&gt;</c>: 2,765 episodes were around
/// 126 MB (measured 15.12.2026: 719 → 845 MB while the list was built, flat afterwards for the rest of the run).
/// </para>
/// </summary>
/// <param name="Id">The id of the library entry.</param>
/// <param name="SeriesId">The series the episode belongs to; empty for movies.</param>
/// <param name="Season">The season, when the entry names one.</param>
/// <param name="Episode">The episode number, when the entry names one.</param>
/// <param name="Name">The name — only for lines in the log.</param>
/// <param name="DateCreated">For the LIFO order of the queue.</param>
/// <param name="WithoutIds">True when neither an IMDb nor a TMDb id is known (slides to the back).</param>
internal readonly record struct QueueSlot(
    Guid Id, Guid SeriesId, int? Season, int? Episode, string Name, DateTime DateCreated, bool WithoutIds)
{
    /// <summary>Builds a slot from the library entry.</summary>
    /// <param name="item">The entry from the library.</param>
    /// <param name="withoutIds">True when it carries no foreign id.</param>
    /// <returns>The slot without the object itself.</returns>
    public static QueueSlot Of(MediaBrowser.Controller.Entities.BaseItem item, bool withoutIds)
    {
        var episode = item as Episode;
        return new QueueSlot(
            item.Id,
            episode?.SeriesId ?? Guid.Empty,
            episode?.ParentIndexNumber,
            episode?.IndexNumber,
            item.Name ?? string.Empty,
            item.DateCreated,
            withoutIds);
    }
}

public sealed class DownloadPipeline : IDisposable
{
    private static readonly Regex FpsRegex = new(@"(\d{1,3}(?:\.\d+)?)\s*fps", RegexOptions.IgnoreCase);
    /// <summary>F-M1087: the time pattern of the SRT check — built once.</summary>
    private static readonly Regex CueTimeRegex = new(
        @"(\d{2}):(\d{2}):(\d{2})[,.](\d{3})\s*-->\s*(\d{2}):(\d{2}):(\d{2})[,.](\d{3})",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private readonly ILogger<DownloadPipeline> _logger;
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly ScribeApiClient _api;

    /// <summary>
    /// F-M485 (operator order 15.11.2026: "please make both upload and download individually switchable via
    /// the toggles"): the download endpoints this run may use. Built from the same clients the pipeline
    /// already holds, so the constructor stays as it is — SubDL is the source it always was, and
    /// tvsubtitles.net joins only when its switch is on.
    /// </summary>
    private readonly Api.Endpoints.SubtitleEndpointCatalog _endpoints;

    /// <summary>F-M533: entries a foreign source rejected because of a wrong field indication.</summary>
    private int _tvstFormatRejected;

    /// <summary>
    /// F-M507: the client of the third source and the resolver that puts its movie number into the store.
    /// Both hang on the same catalog entry as the endpoint: the resolver looks it up, the endpoint fetches it.
    /// </summary>
    private readonly Api.MovieSubtitlesClient _msubClient;

    // F-M521: the series address needs a name of its own here, because its debug channel is attached
    // per run like SubDL's — and the summary line asks this instance what the site answered.
    private Api.TvSubtitlesClient? _tvClient;

    /// <summary>F-M507: which number does this movie have at moviesubtitles.org — stored, otherwise looked up.</summary>
    private readonly Api.Endpoints.MsubMovieResolver _msubMovies;

    /// <summary>
    /// F-M504/F-M769: the source of the MAIN SEARCH — the one whose results <c>RunV2SearchAsync</c> already
    /// delivers above (id check, backfill, HI pool, quota paths), and which below is NOT asked a second time via
    /// its endpoint.
    /// <para>
    /// It is no longer a constant but a question to the registry
    /// (<see cref="Sources.SourceCapabilities.IsMainSearch"/>): the name thus disappears from the flow,
    /// and the same capability says whose search takes the special path.
    /// </para>
    /// </summary>
    private string MainSearchKey => _sources.MainSearch?.Capabilities.Key ?? string.Empty;

    /// <summary>F-M769: the provider of the main search — for the candidate shape (data, not a decision).</summary>
    private Configuration.SubtitleProvider MainSearchSource =>
        Api.Endpoints.Provenance.Provider(MainSearchKey) ?? default;

    /// <summary>Always use the current Plugin.Instance registry so a DB reset is respected.</summary>
    private ContentHashRegistry Registry => Plugin.Instance?.Registry ?? throw new InvalidOperationException("Plugin not initialized");
    private readonly TmdbImdbResolver _tmdb;

    /// <summary>F-M218: the summary of the run in flight, for event handlers.</summary>
    private DownloadRunSummary? _runSummaryForEvents;

    /// <summary>
    /// F-M450: rows whose report is confirmed and waiting to be filed. Reporting is housekeeping: it
    /// runs AFTER the walk, never inside a download unit, so a slow or failing report cannot delay,
    /// fail or reorder anything the pipeline is doing.
    /// </summary>
    // F-M891: the report jobs live in their own database, no longer in a field list of the
    // run. A stop marker, a crash or an exhausted allowance thus does not take them down with it.
    private readonly Data.ReportStore _reports;

    // Only for the bookkeeping of the running process: which report job belongs to which
    // candidate row. The queue itself lives in the database (F-M891); this reference allows
    // marking one's own row as reported after an acceptance, nothing more.
    private readonly Dictionary<string, BadAppleEntity> _queuedRows = new(StringComparer.Ordinal);

    // F-M891 (operator decision 03.12.2026, verbatim: "Lock for the run yes, permanently no."):
    // candidates whose content was already fetched once in THIS run and rejected as known.
    // The lock is a field of the run — no database row — and no longer applies to the next run.
    // Measured: 91 of 100 rejects were duplicates, Person Of Interest S02E01 four fetches
    // in one minute (04:39/04:40).
    private readonly HashSet<string> _duplikateImLauf = new(StringComparer.Ordinal);

    // F-M921: the lock now outlives the run — 65 days like the report database. Read once
    // per run, so that not every candidate costs a database query.
    private HashSet<string>? _duplikateGespeichert;

    /// <summary>
    /// F-M472: what the last processed item got out of a season pack, or null. Read by the run
    /// loop right after the item, which then puts the remaining episodes of that SAME release in
    /// front of the queue instead of waiting for their own turn.
    /// </summary>
    private PackCover? _packCover;

    /// <summary>
    /// F-M759 (operator order 26.11.2026: "season packs downloaded under subtitles downloaded …
    /// then count season packs only under seasonpacks, no longer under subtitles. A zip is
    /// a seasonpack"): the archives this run has already counted. ONE fetched zip is ONE season
    /// pack — the further episodes served from the same archive count neither as a pack nor as a
    /// subtitle, so one delivery is never counted twice. Cleared at the start of a run.
    /// </summary>
    private readonly HashSet<string> _gezaehlteArchive = new(StringComparer.Ordinal);

    /// <summary>
    /// Libraries something was actually saved into during this run. F-M473: at the end of the run
    /// each of them gets ONE "scan for new and updated files" so the new subtitles show up in
    /// Jellyfin right away — the full database scan is not what is wanted.
    /// </summary>
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;
    private readonly HashSet<Guid> _librariesSaved = new();
    private readonly HashSet<string> _savedSubtitlePaths = new(StringComparer.Ordinal);
    private readonly PluginConfiguration _config;
    private readonly GlobalRateLimiter _limiter;
    private readonly DownloadSearchTracker _searchTracker;

    /// <summary>
    /// F-M686: this run's sources — search and fetch go through their four jobs, no longer past
    /// them. Built ONCE per run, from the configuration and with what the run already has
    /// (HttpClient, shared archive cache, logger, time provider, the three clients including access).
    /// </summary>
    private readonly Sources.SourceRegistry _sources;

    /// <summary>
    /// Directories proven read-only THIS run (probe cached per run — a share can
    /// be remounted writable between runs, so the verdict must never outlive the run).
    /// </summary>
    private readonly HashSet<string> _readonlyDirs = new(System.StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Directories already probed (writable) this run — probe once per run per dir.
    /// </summary>
    private readonly HashSet<string> _probedDirs = new(System.StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// F-M455 (operator order 10.11.2026): candidates whose empty answer was already answered with
    /// the one refetch of this run. The refetch happens ONCE per candidate, so a second empty answer
    /// is the second failure — and only that one is filed with SubDL. Measured that night: a single
    /// release answered 200 with nothing at 04:0x and delivered 83,119 B a few hours later, so one
    /// empty answer proves nothing at all.
    /// </summary>
    private readonly HashSet<string> _emptyRetried = new(System.StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Probe write — exactly mirrors AtomicWriteAsync's.part path. Returns false
    /// and caches the directory on any failure (read-only share, permission, quota).
    /// </summary>
    private async Task<bool> ProbeWritableAsync(string dir, CancellationToken ct)
    {
        string probePath = Path.Combine(dir, ".subdl-write-probe");
        try
        {
            await File.WriteAllBytesAsync(probePath, new byte[] { 0x70 }, ct).ConfigureAwait(false);
            File.Delete(probePath);
            return true;
        }
        catch (Exception)
        {
            _readonlyDirs.Add(dir);
            LogUtil.Normal(_logger, "[Sub Scribe-D] Directory not writable — skipped this run: {Dir}", dir);
            return false;
        }
    }
    private readonly Registry.QaFailTracker _qaFails;

    /// <summary>In-run watchdog (NF-4); non-null only while a run is active.</summary>
    private RunWatchdog? _watchdog;

    /// <summary>
    /// F-M713 (operator announcement 22.11.2026: "Only subdl drops out"): no flag any more for
    /// "whole run finished". An exhausted allowance or a rejected key affects ONE
    /// source; it drops out for this run via <see cref="MerkeQuelleTot"/>, the others keep
    /// working. The run only ends when no source is left over (<see cref="_stopRunNoSources" />).
    /// </summary>
    private const bool StopRunRemoved = false;

    /// <summary>
    /// F-M591 (operator order 17.11.2026, same rule as F-M590 on upload): whether the source asked
    /// last did not answer at all — the HttpClient reports its timeout as
    /// <c>TaskCanceledException</c>, i.e. as <c>OperationCanceledException</c>. Until here that flew
    /// through unchecked to the end of the run: on 17.11.2026 the run asked at 22:27:45
    /// <c>moviesubtitles.org/search.php</c> for a movie, got no answer for 90 seconds and the
    /// whole run ended with "download: cancelled … 0 saved", although SubDL was reachable.
    /// </summary>
    private bool _letzteFrageOhneAntwort;

    /// <summary>
    /// F-M871: how many failures of one source a round tolerates before it drops out of the run. Three,
    /// because a single slip (5xx, timeout) says nothing about the source, but three identical
    /// errors in a row do.
    /// </summary>
    /// <summary>
    /// F-M876 (operator correction 01.12.2026: "Ss has no reporting path. What kind of
    /// argumentation is that: I create the report but tell nobody?"): the id under which a source
    /// keeps an entry is NOT in <c>SubdlId</c> — that field is a leftover from the time when only
    /// SubDL existed. It is read neutrally: first <c>NId</c>, then the handle without its prefix
    /// (<c>s:</c> tvst, <c>n:</c> subdl, <c>m:</c> mst, <c>f:</c> os), last <c>SubdlId</c>. Before,
    /// a tvst candidate had nothing at this spot, and that is why nothing was ever reported for tvst,
    /// although the source has a reporting path (CanReport=true).
    /// </summary>
    /// <param name="cand">The candidate as the source delivered it.</param>
    /// <returns>The id, or empty when the candidate carries none.</returns>
    private static string RemoteIdOf(SubtitleCandidate cand)
    {
        if (!string.IsNullOrWhiteSpace(cand.NId))
        {
            return cand.NId;
        }

        if (!string.IsNullOrWhiteSpace(cand.SubdlId))
        {
            return cand.SubdlId;
        }

        string griff = cand.Handle ?? string.Empty;
        int doppelpunkt = griff.IndexOf(':', StringComparison.Ordinal);
        return doppelpunkt >= 0 && doppelpunkt + 1 < griff.Length ? griff[(doppelpunkt + 1)..] : string.Empty;
    }

    private const int FehlschlaegeBisAusfall = 3;

    /// <summary>
    /// F-M871: the failures PER SOURCE in this round. The counter lives only as long as the run —
    /// the chain is rebuilt per run (<c>PluginServiceRegistrator</c>), so yesterday's strikes do
    /// not count along.
    /// </summary>
    private readonly Dictionary<string, int> _fehlschlaege = new(StringComparer.Ordinal);

    /// <summary>F-M966: the start of the strike window per source; no entry means "no open window".</summary>
    private readonly Dictionary<string, DateTime> _strichFenster = new(StringComparer.Ordinal);

    /// <summary>
    /// F-M966 (operator order 11.12.2026: "3 strikes only for an error within 60 seconds
    /// source out is a good criterion"): the three strikes only count if they are connected.
    /// Measured on 11.12.2026, three 429s from SubDL were spread over eight minutes, with around
    /// 400 successful searches in between — the ladder still added them up and set the healthiest
    /// source of the run aside for 15 minutes. Now the ladder starts over as soon as the first strike
    /// is more than <see cref="StrichFensterSekunden"/> in the past.
    /// F-M1197 (operator order 28.12.2026): the window is two minutes and the client timeout 30 s.
    /// With the old 90 s timeout the second strike always fell outside a one-minute window, so a
    /// dead source never reached the third strike and cost its timeout on every single item.
    /// </summary>
    private const int StrichFensterSekunden = 120;

    /// <summary>
    /// F-M592 (operator order 17.11.2026: "Yep"): records a source as failed in this run
    /// and checks whether any is left over at all. A dead source is no longer asked
    /// for the REST of the run — otherwise every further trail again costs the full client timeout (90 s),
    /// with no prospect of an answer. If no source is left, the run ends ("only when all are gone
    /// is the run an abort"). The step applies to this run only; the next one asks all again.
    /// <para>
    /// F-M769: the question is asked with the source key. "Is one still left" is a statement about the
    /// switches and the readiness of the registry — not about an enumeration of names.
    /// </para>
    /// </summary>
    /// <param name="key">The source that did not answer.</param>
    /// <param name="sofort">
    /// F-M927 (operator order 06.12.2026: "Ok. 3 strikes"): true only when the source ITSELF said
    /// that it cannot go on — its allowance is used up, it reports itself as paused, or its
    /// key was rejected. Then F-M592 applies unchanged: out for the rest of the run, because asking
    /// further only costs time and allowance. In all other cases the non-answer costs one of
    /// three strikes.
    /// <para>
    /// Why: measured on 06.12.2026 in the run 17:12–18:40 on prod, tvsubtitles.net (2 errors in
    /// 469 calls) and moviesubtitles.org (0 errors in 33 calls) dropped out after EACH ONE unanswered
    /// request for the whole run — both sources have no daily allowance at all. The run ended
    /// afterwards with "no download source is left — stopping the run early" at 679 of 1478 titles, and the
    /// task stood still until the recovery fire the next morning.
    /// </para>
    /// </param>
    /// <summary>
    /// F-M945 (operator order 09.12.2026: "No. We still have valid sources" and "That
    /// should have been the case long ago"): <b>is a source still alive?</b> The question is whether a source
    /// is switched on and was not set aside for this run — not whether it
    /// keeps an account.
    /// <para>
    /// Measured on 09.12.2026 in the run from 16:33 on prod: at 17:45:35 subsource failed, 17:45:50
    /// SubDL, 17:45:57 subf2m — after that the run reported "no download source is left" and ended at 461
    /// of 1260, although tvsubtitles still answered. The old test additionally required
    /// <c>ReadyForDownload</c>, and that is only true when an account is set up; this source
    /// needs none. It thus counted as "not ready" and was not included.
    /// </para>
    /// </summary>
    /// <param name="ausser">A source that should not count.</param>
    /// <returns>True when at least one switched-on source is still in the run.</returns>
    /// <summary>
    /// F-M950: the switched-on fetch sources as keys — the reference for "due": if each
    /// of them has its own stamp inside the window, the entry needs no run.
    /// </summary>
    /// <returns>The keys of the switched-on sources.</returns>
    private List<string> EingeschalteteQuellen()
        => _sources.Engines
            .Where(e => e.Capabilities.DownloadEnabled)
            .Select(e => e.Capabilities.Key)
            .ToList();

    /// <summary>
    /// F-M945: is a source still alive? Switched-off sources do not count.
    /// </summary>
    /// <param name="ausser">The key that stays out of consideration.</param>
    /// <returns>True when at least one download source is still in the run.</returns>
    private bool LebtNochEineQuelle(string? ausser = null)
        => _sources.Engines.Any(e =>
            e.Capabilities.DownloadEnabled
            && !_quellenTot.Contains(e.Capabilities.Key)
            && !string.Equals(e.Capabilities.Key, ausser, StringComparison.Ordinal));

    /// <summary>
    /// F-M946 (operator order 09.12.2026: "Only when 6/6 are out or running is finito" and
    /// "Switched-off sources count as out, no matter what they are called"): the state of all sources as a pair
    /// of "out" and "total". A switched-off source counts as out — it can deliver nothing, and
    /// without this rule a run with a switched-off source never ends.
    /// </summary>
    /// <returns>How many sources are out and how many there are in total.</returns>
    private (int Raus, int Gesamt) Quellenlage()
    {
        int gesamt = _sources.Engines.Count;
        int raus = _sources.Engines.Count(e =>
            !e.Capabilities.DownloadEnabled || _quellenTot.Contains(e.Capabilities.Key));
        return (raus, gesamt);
    }

    private void MerkeQuelleTot(string key, bool sofort = false)
    {
        if (string.IsNullOrEmpty(key) || _quellenTot.Contains(key))
        {
            return;
        }

        if (!sofort)
        {
            int striche = Strich(key);

            if (striche < FehlschlaegeBisAusfall)
            {
                _logger.LogWarning(
                    "[Sub Scribe-D] {Source} did not answer — strike {Strike} of {Limit}, the source keeps its place (F-M927).",
                    _sources.Capabilities(key)?.DisplayName ?? key,
                    striche,
                    FehlschlaegeBisAusfall);
                return;
            }

            // F-M1130 (operator order 20.12.2026): for the four sources without a quota endpoint the
            // third strike ends their part in THIS run and arms a dedicated fire by the hour rule —
            // the same shape as an exhausted subsource hour budget (F-M898/F-M902): anchor is the hour
            // after next, plus 5 to 35 minutes of jitter. All other sources keep F-M890 (aside for
            // JobSpacingMinutes, then asked again).
            if (Stundenfeuer(key))
            {
                MerkeQuelleTot(key, sofort: true);
                ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleQuotaRecoveryFire(
                    upload: false,
                    DateTime.UtcNow,
                    "hour",
                    key);
                return;
            }

            MerkeZwangspause(key);
            return;
        }

        if (!_quellenTot.Add(key))
        {
            return;
        }

        var (raus, gesamt) = Quellenlage();
        _logger.LogWarning(
            "[Sub Scribe-D] {Source} did not answer — it stays out for the rest of this run (F-M592); {Raus} von {Gesamt} raus.",
            _sources.Capabilities(key)?.DisplayName ?? key, raus, gesamt);

        if (!LebtNochEineQuelle())
        {
            _stopRunNoSources = true;
            _logger.LogWarning(
                "[Sub Scribe-D] {Raus} von {Gesamt} raus — no download source is left; stopping the run early (F-M592/F-M946).",
                raus,
                gesamt);
        }
    }

    /// <summary>
    /// F-M941 (operator order 09.12.2026: "That should have been the case long ago"): <b>before the strikes are
    /// handed out, the fetch allowance of the silent source is read.</b> A source that does not answer is
    /// no statement about the reason — the silence can be a network error or an empty allowance.
    /// Until here only the answer decided: the pre-check from F-M847 reads per source <em>once</em>
    /// per run, and the fetch path (F-M844) only steps in when a candidate is to be fetched. If the
    /// source instead does not answer at all, both ran into nothing and it stayed with the strike ladder.
    /// <para>
    /// Measured on 09.12.2026 on prod: opensubtitles.com stood at <b>20 of 20</b> fetches
    /// (<c>state: Spent</c>, reset 00:59 local time) and was still asked. Each of these questions cost
    /// the full client timeout of around <b>150 s</b> and one of three strikes — twice 150 s in
    /// a run in which there was nothing to find anyway.
    /// </para>
    /// <para>
    /// It holds: if the allowance says <see cref="Sources.SourceQuotaState.Spent"/> or
    /// <see cref="Sources.SourceQuotaState.Paused"/>, the source is out for the rest of the run, without a
    /// strike (F-M592/F-M829), and a named deadline becomes the restart fire (F-M821/F-M835).
    /// If the information itself does not answer or says "available", it stays with the ladder from F-M927.
    /// The information is a bonus, not a must: any error in it leads back to the ladder, never to an abort.
    /// </para>
    /// </summary>
    /// <param name="key">The source key of the source that did not answer.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="summary">The run, when the site carries it — then the case counts as a quota stop.</param>
    private async Task MerkeNichtantwortAsync(string key, CancellationToken ct, DownloadRunSummary? summary = null)
    {
        string anzeige = _sources.Capabilities(key)?.DisplayName ?? key;

        if (_quellenTot.Contains(key) || _pauseBis.ContainsKey(key))
        {
            return; // already out — no second read, no second line
        }

        Sources.SourceQuotaAnswer? kontingent = null;
        try
        {
            kontingent = await _sources.QuotaAsync(key, forDownload: true, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // F-M941: the information is a bonus. If it does not answer, the strike ladder applies.
            LogUtil.Detail(
                _config.LogMode,
                _logger,
                "[Sub Scribe-D] {Source}: the allowance could not be read after a non-answer ({Reason}) — the strike ladder decides (F-M941).",
                anzeige,
                ex.Message);
        }

        if (kontingent is { } gelesen
            && gelesen.State is Sources.SourceQuotaState.Spent or Sources.SourceQuotaState.Paused)
        {
            MerkeQuelleTot(key, sofort: true);
            if (summary is not null)
            {
                summary.QuotaStopped++;
            }

            if (gelesen.ResetAtUtc is { } frist)
            {
                ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleQuotaRecoveryFire(
                    upload: false,
                    frist.UtcDateTime,
                    gelesen.Window,
                    key);
            }

            LogUtil.Normal(
                _logger,
                "[Sub Scribe-D] {Source}: allowance spent ({Reason}) — out for the rest of this run, no strike (F-M941).",
                anzeige,
                gelesen.Reason ?? gelesen.State.ToString());
            return;
        }

        MerkeQuelleTot(key);
    }

    /// <summary>F-M592: sources that failed in this run.</summary>

    /// <summary>F-M591: how many sources of this item stayed without an answer.</summary>
    private int _quellenOhneAntwortInDiesemItem;

    /// <summary>
    /// F-M847: the sources whose fetch allowance was already read once in THIS run. The question
    /// costs a call at some sources (opensubtitles.com asks its account), and asking it per item
    /// would mean: 1,493 times the same. Once per run is enough — if an allowance runs empty later,
    /// the fetch path catches it (QuotaSpent, F-M844) and takes the source out of the chain.
    /// </summary>
    private readonly HashSet<string> _abrufKontingentGelesen = new(StringComparer.Ordinal);

    /// <summary>
    /// F-M900: the sources whose SEARCH allowance was already read in this run. That is a
    /// different pot than <see cref="_abrufKontingentGelesen"/> (fetch): SubDL.com keeps two counters
    /// (search/API calls and fetches), and both can run empty separately.
    /// </summary>
    private readonly HashSet<string> _suchKontingentGelesen = new(StringComparer.Ordinal);

    /// <summary>
    /// F-M591: items in a row in which NO source answered. Only then does the run end —
    /// a single dead site is a failure of that source, not an abort.
    /// </summary>
    private int _quellenAusfaelleInFolge;

    /// <summary>F-M591: the run ends because no source answers any more (not: allowance).</summary>
    private bool _stopRunNoSources;

    /// <summary>
    /// F-M592 (operator order 17.11.2026: "Yep"): sources that have already failed to answer
    /// once in this run. They are no longer asked for the REST of the run — otherwise every
    /// further trail again costs the full client timeout (90 s), with no prospect of an answer. The step
    /// applies to this run only; the next one asks all again.
    /// F-M769: what is kept are KEYS (what the source is), not enumeration values (what it is called).
    /// </summary>
    private readonly HashSet<string> _quellenTot = new(StringComparer.Ordinal);

    /// <summary>
    /// F-M1130 (operator order 20.12.2026: "Also überall wo kein api mitlauft plus subsource hourly
    /// wie gehabt"): a source WITHOUT a quota endpoint leaves the run on its third strike and gets a
    /// dedicated fire by the hour rule. That is addic7ed, moviesubtitles, tvsubtitles, subf2m and
    /// yts-subs — for them a 429 or a 503 is the site throttling us, and the answer heals by itself.
    /// Sources that DO answer a quota (subdl, opensubtitles, subsource, wyzie) keep the old ladder
    /// (F-M890: aside for JobSpacingMinutes, then asked again); subsource's empty HOUR keeps its own
    /// rule (F-M898) untouched.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <returns>True when this source runs on the hour-fire ladder.</returns>
    private bool Stundenfeuer(string key)
        => _sources.Capabilities(key) is { CanQuota: false };

    /// <summary>
    /// F-M890 (operator order 03.12.2026: "Maybe instead of 3 strikes introduce a forced pause of jobspacing
    /// minutes then the respective engine may start again?"): the forced pause PER SOURCE.
    /// The third temporary failure no longer takes a source out of circulation for the rest of the
    /// run, but pauses it for <c>JobSpacingMinutes</c>. Afterwards it is asked again:
    /// if it works, it keeps running; if it does not, it again counts strike 1, 2, 3 and pauses again.
    /// A rejected key (AuthFailed) and the exhausted daily allowance remain
    /// untouched by this — waiting heals nothing there.
    /// </summary>
    private readonly Dictionary<string, DateTime> _pauseBis = new(StringComparer.Ordinal);

    /// <summary>
    /// F-M966: counts a strike — but only inside the window. If the first strike is more
    /// than <see cref="StrichFensterSekunden"/> in the past, the ladder starts at one.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <returns>The number of strikes inside the open window.</returns>
    private int Strich(string key)
    {
        DateTime jetzt = DateTime.UtcNow;
        _fehlschlaege.TryGetValue(key, out int bisher);
        if (bisher == 0
            || !_strichFenster.TryGetValue(key, out DateTime beginn)
            || (jetzt - beginn).TotalSeconds > StrichFensterSekunden)
        {
            bisher = 0;
            _strichFenster[key] = jetzt;
        }

        int striche = bisher + 1;
        _fehlschlaege[key] = striche;
        return striche;
    }

    /// <summary>F-M890: the duration of a forced pause in minutes — JobSpacing, as in the rest of the plugin.</summary>
    private int ZwangspauseMinuten => Math.Clamp(_config.JobSpacingMinutes, 5, 120);

    /// <summary>
    /// F-M890: sets a source aside for its forced pause and resets its strikes to zero.
    /// It stays in the run — after the pause it is asked again.
    /// </summary>
    /// <param name="key">The source key that failed three times.</param>
    private void MerkeZwangspause(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        int minuten = ZwangspauseMinuten;
        _pauseBis[key] = DateTime.UtcNow.AddMinutes(minuten);
        _fehlschlaege[key] = 0;
        _strichFenster.Remove(key);
        _logger.LogWarning(
            "[Sub Scribe-D] {Source} paused for {Minutes} min after {Strikes} failures (F-M890) — it is asked again once the pause is over.",
            _sources.Capabilities(key)?.DisplayName ?? key,
            minuten,
            FehlschlaegeBisAusfall);
    }

    /// <summary>
    /// F-M890: asks whether a source is currently in its forced pause. If the pause is over, it is
    /// cleared and that is reported once — the source thus re-enters the running run.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <returns>True while the pause is still running.</returns>
    private bool IstInZwangspause(string key)
    {
        if (!_pauseBis.TryGetValue(key, out DateTime bis))
        {
            return false;
        }

        if (DateTime.UtcNow < bis)
        {
            return true;
        }

        _pauseBis.Remove(key);
        _logger.LogInformation(
            "[Sub Scribe-D] {Source} pause is over (F-M890) — asked again from here.",
            _sources.Capabilities(key)?.DisplayName ?? key);
        return false;
    }

    // Per-item filename-title fallback (soft mode last rung)

    /// <summary>
    /// True only for arrival-watcher-triggered runs — the 15-min metadata
    /// wait applies to them (the item just landed). Scheduled refetch runs skip
    /// the wait and go straight to the TMDB ladder.
    /// </summary>
    public bool IsArrivalRun { get; set; }

    /// <summary>
    /// F-M897 (operator decision 30.11.2026: "only refire those engines that ran into the quota"):
    /// the scope of a restart fire — only these sources are asked.
    /// <para>
    /// Null or empty means "all" and is the normal case: anchor, arrival, manual run and deferral never
    /// set the property. It comes exclusively from the fire that the exhausted sources bring along.
    /// </para>
    /// </summary>
    public IReadOnlyCollection<string>? OnlySources { get; set; }

    // ── F-M111: queue-driven operation (user decision 12.09.2026) ───────────
    // When set, the item loop processes ONLY these item ids (the seeder filled
    // the queue). Null = classic full-scan behaviour (legacy manual runs).
    public HashSet<string>? QueueFilter { get; set; }


    /// <summary>Per-item outcome report for the queue bookkeeping (fired by ProcessItemAsync).</summary>
    public event Action<string, ItemOutcome>? ItemResult;

    /// <summary>Per-item result class reported back to the queue bookkeeping.</summary>
    public enum ItemOutcome { Done, RealFailure, NotAvailable }

    /// <summary>Fires ItemResult — no-op when nobody listens.</summary>
    private void ReportOutcome(BaseItem item, ItemOutcome outcome)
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

    /// <summary>
    /// F-M49: daily-limit waits already performed in this run — at most ONE.
    /// A second 429 after a successful resume stops the run; the next
    /// scheduled run continues with the fresh quota.
    /// </summary>
    private int _dailyLimitWaits;

    /// <summary>
    /// F-M310/F-M323: hands one subtitle to the auto-sync worker and books what it cost.
    /// <para>
    /// The MEASUREMENT moved into the worker (F-M323): it reports the time it spent, so a second
    /// fit path cannot bypass the stopwatch by forgetting to wrap it. The ACCOUNTING stays here —
    /// the limiter's credit and the run total are the run's books, not the worker's.
    /// </para>
    /// </summary>
    /// <param name="mediaPath">Media file the subtitle belongs to.</param>
    /// <param name="content">Decoded subtitle text.</param>
    /// <param name="audioMap">ffmpeg map argument for the audio track.</param>
    /// <param name="ffmpegForDrift">Resolved ffmpeg path, or null when the fit is off.</param>
    /// <param name="summary">The run summary the credit is booked on.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The worker's outcome: a status and its output.</returns>
    private async Task<Qa.AutoSyncWorker.Outcome> SyncMeasuredAsync(
        string mediaPath, string content, string audioMap, string? ffmpegForDrift,
        DownloadRunSummary summary, CancellationToken ct, string? itemId = null)
    {
        // F-M869 (operator order 01.12.2026: "Autosync please only for the duration the autosync is invoked
        // on run"): the row stands from now on at "run" for EXACTLY this call and goes back
        // afterwards. Before this, the run opened it at the edge of the download (MarkAutoSyncRunning) — it was blue
        // as long as the download ran, even when there was nothing to fix.
        var autoSyncZeile = Plugin.Instance?.WorkerRuns;
        autoSyncZeile?.Start(
            Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.AutoSyncWorkerKey, Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Name);

        Qa.AutoSyncWorker.Outcome outcome;
        try
        {
            outcome = await Qa.AutoSyncWorker.RunAsync(
                mediaPath, content, audioMap, ffmpegForDrift, switchedOn: true, _logger, ct,
                itemId, _api.ArchiveDiskCache).ConfigureAwait(false);
        }
        catch
        {
            autoSyncZeile?.Finish(
                Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.AutoSyncWorkerKey,
                Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Name,
                Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Outcome.Failed,
                "measurement aborted");
            throw;
        }

        // At the end the run writes its verdict over the whole round (RecordAutoSyncRow); here the
        // row only closes again for this one call, so that it does not stay blue permanently.
        autoSyncZeile?.Finish(
            Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.AutoSyncWorkerKey,
            Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Name,
            outcome.IsBroken ? Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Outcome.Failed : Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Outcome.Ok,
            outcome.IsBroken ? outcome.Reason : "measured one file" + (outcome.Applied ? " — corrected" : string.Empty));

        // F-M310: the fit's time comes off the next transfer pause. Booked here because the limiter
        // and the run total belong to the run — the worker only reports what it spent.
        _limiter.AddFitMs(outcome.ElapsedMs);
        summary.FitMsTotal += outcome.ElapsedMs;
        return outcome;
    }



    /// <summary>
    /// Initializes a new instance of the <see cref="DownloadPipeline"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="mediaSourceManager">Media source manager.</param>
    /// <param name="api">SubDL API client.</param>
    /// <param name="registry">Content hash registry.</param>
    /// <param name="tmdb">TMDB→IMDB resolver (required — gates SERIES items, F-M203).</param>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="limiter">Global rate limiter shared with the upload pipeline (F-M20/F-M26).</param>
    /// <param name="searchTracker">Per-item search timestamps (F-M47).</param>
    public DownloadPipeline(
        ILogger<DownloadPipeline> logger,
        ILibraryManager libraryManager,
        IProviderManager providerManager,
        IFileSystem fileSystem,
        IMediaSourceManager mediaSourceManager,
        ScribeApiClient api,
        TmdbImdbResolver tmdb,
        PluginConfiguration config,
        GlobalRateLimiter limiter,
        DownloadSearchTracker searchTracker,
        Registry.QaFailTracker qaFails,
        Data.ReportStore reports)
    {
        _logger = logger;
        _libraryManager = libraryManager;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _mediaSourceManager = mediaSourceManager;
        _api = api;
        _tmdb = tmdb;
        _config = config;
        _limiter = limiter;
        _searchTracker = searchTracker;
        _qaFails = qaFails;
        _reports = reports;

        // F-M485/F-M504: the download sources of this run. The catalog is the ONE place that
        // states which endpoints exist; the ORDER comes from the configuration (SourceOrder),
        // not from the order of this array.
        // F-M507: the third source (moviesubtitles.org) is included — as a DOWNLOAD endpoint. It has
        // no upload endpoint, which is why it is also not in the catalog's
        // upload list (SubtitleEndpointCatalog.HasUploadPath).
        // F-M665: every client gets THE SAME archive cache of the run (F-M370) — one store, one
        // deadline, one size limit; which source delivered a file is recorded in the key space
        // per source. It is configured and trimmed further below (RunAsync) before the first request;
        // the instance is the same.
        _tvClient = new Api.TvSubtitlesClient(
            ScribeApiClient.NewHttpClient(TimeSpan.FromSeconds(30)), _api.ArchiveDiskCache);
        var tvClient = _tvClient;
        _msubClient = new Api.MovieSubtitlesClient(ScribeApiClient.NewHttpClient(TimeSpan.FromSeconds(30)));
        _msubMovies = new Api.Endpoints.MsubMovieResolver(_msubClient, _logger);

        // F-M686: the boundary to the source engine — built as on the upload side, from the same
        // configuration and with what this run already has: the HttpClient, the shared
        // archive cache (ONE store, no second maintenance path), the logger, the time provider and the three
        // clients including access. From here on, search and fetch only call the four jobs.
        // It stands BEFORE the endpoint catalog, because the endpoint of the fourth source needs THIS
        // run's engine (a second engine would be a second truth about the same access).
        _sources = Sources.SourceRegistry.Build(
            new Sources.SourceEngineContext(
                // The context's HttpClient is the fallback for an engine that was handed none;
                // here all three are present, so it is not used.
                ScribeApiClient.NewHttpClient(TimeSpan.FromSeconds(30)),
                _logger,
                TimeProvider.System,
                ArchiveCache: _api.ArchiveDiskCache,
                Subdl: _api,
                Tvst: _tvClient,
                Msub: _msubClient,
                DataFolder: Plugin.Instance?.DataFolderPath,

                // F-M814: the same channel that `_api.DebugTrace += OnApiTrace` above gets — the fourth
                // source thus writes into the same log as the other three.
                Trace: OnApiTrace),
            config);

        // F-M769: the catalog is built from the capabilities — every source whose capability says so
        // (UsesEngineEndpoint) is in it with the general engine endpoint. The catalog carries the
        // one statement "this source is part of this build"; DownloadQueryOrder only takes a source
        // if its endpoint is wired. No source name in the flow.
        var downloadEndpunkte = new List<Api.Endpoints.IDownloadEndpoint>
        {
            new Api.Endpoints.ScribeDownloadEndpoint(api),
            new Api.Endpoints.TvSubtitlesDownloadEndpoint(tvClient),
            new Api.Endpoints.MovieSubtitlesDownloadEndpoint(_msubClient, _logger),
        };
        downloadEndpunkte.AddRange(_sources.Engines
            .Where(engine => engine.Capabilities.UsesEngineEndpoint)
            .Select(engine => (Api.Endpoints.IDownloadEndpoint)new Api.Endpoints.OsDownloadEndpoint(
                engine, Api.Endpoints.Provenance.Provider(engine.Capabilities.Key) ?? default)));

        // F-M993: the cache for the PARSED search answer no longer sits here. Measured on
        // 12.12.2026, the search ran via `engine.SearchAsync` and never reached this decorator —
        // 1,770 file cache lines, zero lines in the store. It now sits around the engine
        // (`Sources.CachedSearchEngine`, F-M993).

        _endpoints = new Api.Endpoints.SubtitleEndpointCatalog(
            downloadEndpunkte,
            new[] { (Api.Endpoints.IUploadEndpoint)new Api.Endpoints.ScribeUploadEndpoint(api) });
    }

    /// <summary>Gets the effective target languages (F-M42), parsed from config, ordered, deduped.</summary>
    public List<string> TargetLanguages =>
        _config.DownloadLanguages
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.ToUpperInvariant())
            .Distinct()
            .ToList();

    /// <summary>
    /// Runs a full download pass over the selected libraries.
    /// </summary>
    /// <param name="progress">Progress reporter.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Run summary.</returns>
    public async Task<DownloadRunSummary> RunAsync(IProgress<double> progress, CancellationToken ct)
    {
        var summary = new DownloadRunSummary();
        _abrufKontingentGelesen.Clear();   // F-M847: the allowance is read once per run
        _suchKontingentGelesen.Clear();    // F-M900: the same for the search allowance
        _gezaehlteArchive.Clear(); // F-M759: every archive id counts once per run

        // F-M598 (operator order 18.11.2026): the download is measured as well — item list,
        // item loop and the whole run, one line each at `Detail` (Debug LogMode).
        var laufTakt = System.Diagnostics.Stopwatch.StartNew();

        // F-M247: record that this run was a dry run. It searches, ranks and runs the QA gates,
        // so its summary fills up with numbers, but it saves nothing to disk — the statistics
        // must not receive them. Set here, at the source, so a later counter cannot forget it.
        // F-M277: the download dry run performs search and selection and stops before the fetch — the search allowance IS spent.
        summary.IsDryRun = _config.DownloadDryRun;
        _dailyLimitWaits = 0; // F-M49: fresh per run

        // F-M507: the memo of the movie resolution applies per run, not per process — a new run asks
        // the site again, a second movie of the same medium in the same run does not.
        _msubMovies.BeginRun();

        // F-M767: the logger is attached BEFORE the first access — otherwise exactly the two lines
        // that make the start ("configured" and "trim") stay silent. Measured on jf-test 26.11.2026: Attach came
        // after Configure/Trim, and both lines were missing in the run.
        _api.ArchiveDiskCache.Attach(_logger, _config.LogMode);

        // F-M370: point the disk cache at this plugin's data folder and apply the two switches.
        // Either at 0 leaves it off; the trim happens before the first request so a run never
        // starts on a full volume, and it only deletes expired or over-ceiling archives.
        _api.ArchiveDiskCache.Configure(
            Plugin.Instance?.DataFolderPath, Configuration.ArchiveCacheBounds.Days(_config.DownloadArchiveCacheDays), Configuration.ArchiveCacheBounds.Megabytes(_config.DownloadArchiveCacheMaxMb));
        _api.ArchiveDiskCache.Reset();
        _api.ArchiveDiskCache.Trim();

        // F-M94h (rework 25.09.2026): ONE global run lock for all six components.
        // No long wait: a brief hand-off grace only, then reschedule by JobSpacingMinutes.
        if (!await PipelineRunLock.AcquireAsync(_logger, "download", ct).ConfigureAwait(false))
        {
            summary.SkippedByLock = true;
            var spacing = Math.Clamp(_config.JobSpacingMinutes, 5, 120);
            ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleRecoveryFireAt(upload: false, DateTime.UtcNow.AddMinutes(spacing));
            LogUtil.Normal(_logger, "[Sub Scribe-D] Download deferred by {Spacing} min — global run lock busy.", spacing);
            return summary;
        }
        try
        {
        // F-M19/F-M203: no partial operation — same gate as the upload side, from the same
        // source. Without all four credentials the search cannot run (the API key) and the
        // ids cannot be resolved (the TMDb key), so the run is refused up front.
        var missingDown = _config.MissingCredentials();
        if (missingDown.Count > 0)
        {
            LogUtil.Normal(_logger, "[Sub Scribe-D] download: NOT started — missing credential(s): {Missing}. Set them in the plugin configuration.", string.Join(", ", missingDown));
            return summary;
        }

        var targets = TargetLanguages;
        if (targets.Count == 0)
        {
            LogUtil.Normal(_logger, "[Sub Scribe-D] No target languages configured — nothing to do.");
            return summary;
        }

        // F-M213 (26.09.2026, user decision): an empty library selection is a
        // hard stop for BOTH directions. UploadPipeline always had this check;
        // DownloadPipeline did not, so a run with nothing selected still went
        // through the full setup (watchdog, API/TMDB handler wiring, the
        // "download: started" line) and only filtered everything away later in
        // CollectItems — which reads like "it scanned the whole server".
        if (_config.SelectedLibraries.Count == 0)
        {
            LogUtil.Normal(_logger, "[Sub Scribe-D] No libraries selected — nothing to do.");
            return summary;
        }

        // F-M64 (user decision 09.09.2026 "download at the next run is ok"):
        // when the configured language list CHANGES, the recorded refetch timestamps
        // belong to the OLD list — items missing a newly added language must not wait
        // out the refetch gap. Reset all timestamps once; the next run treats every
        // item as never-searched. Cost control: MissingLanguages runs BEFORE any API
        // call, so items that already have all (new) target languages skip for free —
        // search calls only happen where a new language is genuinely absent.
        // The former explicit "language list changed → reset every timestamp" pass is gone: each
        // file records the language list it was searched under, and IsDue compares that against the
        // current configuration. A file whose stored list differs is simply due again — no global
        // reset, no second bookkeeping row to keep in step.
        LogUtil.Detail(_config.LogMode, _logger, "[Sub Scribe-D] target languages: {Languages}", string.Join(",", targets));

        // NF-4: in-run watchdog — fixed 6-min grace, independent of the pacing knob.
        // ApiActivity fires after EVERY completed API round-trip (search pages,
        // downloads, uploads, retries) — the heartbeat that keeps the watchdog
        // quiet while the run is making legal slow progress.
        _watchdog = new RunWatchdog(
            "SubDL-D", ct,
            RunWatchdog.Grace,
            msg => _logger.LogError("{Msg}", msg));
        _api.ApiActivity += _watchdog.Heartbeat;
        var runCt = _watchdog.Token;
        _watchdog.Heartbeat();
        _watchdog.Start();

        // F-M884 (operator order 02.12.2026: "I want the plugin to work resource-efficiently.
        // without GB of RAM"): a measured number per run instead of a guess.
        // `GC.GetTotalAllocatedBytes` counts ALL allocations of the process during the run,
        // including the ones discarded right away — exactly the figure that makes a run expensive and
        // that does not show up in `docker stats`, because it was collected long ago. The
        // starting value is taken HERE, not at process start: foreign work (Jellyfin's
        // scans, image processing) runs in the same heap and would otherwise distort the number.
        // Limit of the measurement: if the run overlaps with a scan, it carries that scan's share
        // as well — the number is then too high, never too low.
        // F-M891: create the dedicated report database (idempotent) and remove everything expired —
        // 65 days for every state, done or not. This runs at the start of the run, so that the file
        // does not grow through old jobs when there is nothing to report.
        _reports.Ensure();
        _reports.PurgeExpired(DateTime.UtcNow);

        // F-M891: the backlog goes out BEFORE the walk. Without this run-up, reports would wait for
        // the end of the run — and that is exactly what a run does not reach when it aborts on the
        // exhausted allowance (measured 03.12.: 7 findings, run stopped at 06:14, 0 reports).
        try
        {
            await FlushReportsAsync(new DownloadRunSummary(), runCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Sub Scribe-D] report backlog not sent before the walk: {Msg}", ex.Message);
        }
        long allocStart = GC.GetTotalAllocatedBytes(precise: true);

        Registry.BeginBatch(); // F-M602: one commit per run (or per 500 rows) instead of one per row

        // F-M24a (fixed 09.09.2026, user decision): run START is Normal-level —
        // critical errors, rate limits, run started/finished.
        // F-M309: the fit is a whole-run activity, so its START belongs at Normal — one line per
        // run, naming whether it is on. The per-file detail (which audio track, which subtitle it
        // was fitted against) stays at Verbose. F-M24d's "one summary line per direction" is not
        // violated: this is the run START line it already prescribes, carrying one more fact.
        // F-M684: the source counters belong to THIS run — the summary line stands in the finally,
        // so also when the run aborts (then with the state up to the abort).
        Sources.SourceTraffic.BeginRun(Sources.SourceTraffic.KnownKeys);

        LogUtil.Normal(_logger, _config.DownloadDryRun
                ? "[Sub Scribe] download: started, dry, refetch={Refetch}, audio fit={Fit:l}"
                : "[Sub Scribe] download: started, refetch={Refetch}, audio fit={Fit:l}",
            _config.RefetchInterval, _config.QaDownloadAutoSync ? "on" : "off");

        PipelineStopSignal.ClearStaleMarkers(Plugin.Instance?.DataFolderPath ?? string.Empty);

        // F-M24a: forward per-call API traces to LogLevel.Debug
        _api.DebugTrace += OnApiTrace;

        // F-M521: the tvst family gets the same channel as SubDL, in both directions. Without it the
        // answer of tvsubtitles.net / moviesubtitles.org never reached the log, so a run that asked the
        // site looked exactly like a run that never did.
        if (_tvClient is not null)
        {
            _tvClient.DebugTrace += OnApiTrace;
        }

        _msubClient.DebugTrace += OnApiTrace;

        // F-M232: the client's LogInfo channel (429 raw bodies, rate headers, login
        // diagnostics) was subscribed only by the postprocessing path, so a download
        // run's rate-limit diagnosis never reached the log. Subscribe it per run.
        _api.Log += OnApiLog;

        // F-M24a (user decision 09.09.2026): TMDB calls trace at VERBOSE (SubDL API calls are Debug).
        _tmdb.Trace += OnTmdbTrace;
        _runSummaryForEvents = summary; // F-M218: event handlers need the running summary
        _librariesSaved.Clear(); // F-M473: this run names only the libraries IT saved into
        _savedSubtitlePaths.Clear();

        // F-M54: wrong TMDB key reported ONCE at Normal/Error level.
        _tmdb.AuthError += msg => _logger.LogError("[Sub Scribe-D] {Msg}", msg);

        // NO run-level metadata grace here — the arrival watcher grants ONE
        // 1-min grace per event before this (first) pipeline starts. Scheduled
        // refetch runs get none. No-id items still have the per-item 15-min ladder.

        // F-M47: per-item refetch gap (F-M111: unified interval, user decision 12.09.2026).
        var refetchGap = ScribeDownloadTask.IntervalToGap(_config.RefetchInterval);

        // F-M1048: the queue holds slots, not objects — the library object lives only as long
        // as this one iteration needs it.
        // F-M1049: the library is read in pieces — ids first, objects in blocks.
        // Until 12.4.2.157 this line read `var alle = CollectItems(...)`: 2,765 objects at once, around
        // 400 MB, which lay around until the end of the run. The block is dropped after the slot fields are read.
        var items = new List<QueueSlot>();
        foreach (var block in LibraryWalk.Blocks(_libraryManager, _config.SelectedLibraries, _logger))
        {
            foreach (var it in block)
            {
                var (im, tm, _, _, _) = ResolveIds(it);
                items.Add(QueueSlot.Of(it, string.IsNullOrWhiteSpace(im) && string.IsNullOrWhiteSpace(tm)));
            }
        }

        LogUtil.Detail(_logger, "[Sub Scribe-D] LAUF download — {Count} item(s) collected after {Ms} ms (F-M598)", items.Count, laufTakt.ElapsedMilliseconds);
        summary.FilesSeen = items.Count;

        // (user decision 08.09.2026): id-less items go to the BACK — their
        // 15-min metadata ladder must not block items that already have ids.
        var withIds = new List<QueueSlot>();
        var withoutIds = new List<QueueSlot>();
        foreach (var it in items)
        {
            (it.WithoutIds ? withoutIds : withIds).Add(it);
        }

        if (withoutIds.Count > 0)
        {
            items = withIds.Concat(withoutIds).ToList();
        }

        // F-M59 (user decision 09.09.2026): LIFO within BOTH partitions — newest items
        // (DateCreated descending) get the daily quota first. Same rationale as upload;
        // id-partition keeps priority over recency.
        items = items
            .Select((it, i) => (Item: it, Pos: i, Created: it.DateCreated))
            .OrderByDescending(x => x.Created)
            .ThenBy(x => x.Pos)
            .Select(x => x.Item)
            .ToList();

        var skipFilter = new SkipFilter(_config.EffectiveSkipDirPatterns, _config.EffectiveSkipFilePatterns);

        // F-M183 (user report 23.09.2026): the run counters used items.Count (= every
        // item in the selected libraries, e.g. 1125) as their denominator, but the
        // queue filter below skips non-queued items — so a run stopped after 400 queue
        // items reported "400/1125" (25%) while it had actually consumed 400 of only
        // 727 queued items (55%). Count the queue as
        // the denominator: the number the run can really work, and the one that
        // makes the hourly-cap decision legible.
        int queuedTotal = QueueFilter == null
            ? items.Count
            : items.Count(it => QueueFilter.Contains(it.Id.ToString()));

        int idx = 0;
        // F-M472: episodes pulled in from a season pack are worked even though no arrival queued
        // them — that is the point of the rule, so they are named here and pass the queue filter.
        var packQueued = new HashSet<string>(StringComparer.Ordinal);
        // An index loop, not foreach: the pack hand-over INSERTS items behind the current one, and
        // inserting into a list while it is being enumerated throws.
        var itemTakt = System.Diagnostics.Stopwatch.StartNew();
        for (int pos = 0; pos < items.Count; pos++)
        {
            // F-M614 (operator order 18.11.2026: "And that in general. So not per track, not
            // per run, per file"): what the PREVIOUS item wrote now goes into the file.
            // Until today everything lay in the F-M602 bracket until the end of the run, and a restart in the middle of the
            // run rolled it back. No-op when nothing is open.
            Registry.Flush();

            // F-M598: how long the previous item took.
            LogUtil.Detail(_logger, "[Sub Scribe-D] LAUF download — item {Index}/{Count} {Name} — previous item took {Ms} ms (F-M598)",
                pos + 1, items.Count, items[pos].Name, itemTakt.ElapsedMilliseconds);
            itemTakt.Restart();

            // F-M1048: the object of this slot — and only this one. An entry that the library
            // no longer knows falls out of the queue instead of ending the run.
            var item = _libraryManager.GetItemById(items[pos].Id);
            if (item == null)
            {
                LogUtil.Detail(_logger, "[Sub Scribe-D] queue: the library no longer knows {Id} — skipped (F-M1048).", items[pos].Id);
                continue;
            }
            // User stop marker — check BEFORE doing any work.
            if (PipelineStopSignal.IsStopped(Plugin.Instance?.DataFolderPath ?? string.Empty, upload: false, runCt))
            {
                LogUtil.Normal(_logger, "[Sub Scribe-D] download: user stop requested — finishing current run.");
                summary.StopRequested = true;
                break;
            }

            runCt.ThrowIfCancellationRequested();
            _watchdog.Heartbeat();

            // F-M111: queue-driven — only queued items are worked; others stay
            // invisible to this run (the seeder owns admission). F-M472 adds the pack hand-over:
            // an episode that the same release already covers IS worked, queued or not.
            if (QueueFilter != null && !QueueFilter.Contains(item.Id.ToString())
                && !packQueued.Contains(item.Id.ToString()))
            {
                continue;
            }

            ct.ThrowIfCancellationRequested(); // F-M131: user stop aborts the run
            if (_stopRunNoSources)
            {
                // F-M591: the exit was already logged with its reason above.
                break;
            }

            // F-M713: the exit for the whole run used to stand here (F-M48). A source that has used up its
            // allowance now drops out on its own — the run keeps working.

            idx++;
            if (idx == 1)
            {
                // F-M919: the phase is what the block on the status page shows as a word.
                Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.SetPhase(upload: false, "download");
            }

            // Fine-grained progress: item start + item done (streams inside report via 0.5 steps)
            progress?.Report((idx - 1 + 0.05) / Math.Max(items.Count, 1) * 100);
            // F-M919/F-M920: the same point goes to the live state — there it counts against the WHOLE
            // queue (the denominator sits in the dispatcher) and carries this run's counter state along.
            Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Sync(
                upload: false,
                done: idx - 1,
                downloaded: summary.StatisticDownloaded,          // F-M987: F-M958 also applies while running
                rejectedDownload: summary.StatisticRejected,      // F-M987: only what was fetched
                seasonPacksDownloaded: summary.StatisticSeasonPacks, // F-M987
                downloadedSubs: summary.DownloadedSubs, // F-M980: files/subs
                seasonPackSubs: summary.SeasonPackSubs, // F-M980: files/subs
                fittedToAudio: summary.FittedToAudio,
                fittedToSubtitle: summary.FittedToSubtitle); // F-M928
            _packCover = null;
            await ProcessItemAsync(item, targets, summary, skipFilter, refetchGap, runCt).ConfigureAwait(false);
            progress?.Report((double)idx / Math.Max(items.Count, 1) * 100);
            Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Sync(
                upload: false,
                done: idx,
                downloaded: summary.StatisticDownloaded,          // F-M987: F-M958 also applies while running
                rejectedDownload: summary.StatisticRejected,      // F-M987: only what was fetched
                seasonPacksDownloaded: summary.StatisticSeasonPacks, // F-M987
                downloadedSubs: summary.DownloadedSubs, // F-M980: files/subs
                seasonPackSubs: summary.SeasonPackSubs, // F-M980: files/subs
                fittedToAudio: summary.FittedToAudio,
                fittedToSubtitle: summary.FittedToSubtitle); // F-M928

            // F-M472 (operator order 12.11.2026): when an episode was served from a season pack, the
            // remaining episodes of that SAME release are worked immediately after it — the archive
            // is in the cache, so they cost neither a download nor a wait for their own turn. No
            // completeness check: whatever the release covers gets served.
            if (_packCover is { } cover)
            {
                // F-M472: the pack that just served this episode names the other episodes of its own
                // entry, so the ones already waiting further back in THIS run's queue come along right
                // behind it. Only the queue — an episode nobody queued stays untouched (operator
                // order 13.11.2026: "but only those in the queue"). The archive is in the cache, so
                // they cost no download, and the per-item open-pair check still drops any that have
                // the language before an API call is made.
                var pulled = new List<QueueSlot>();
                for (int k = items.Count - 1; k > pos; k--)
                {
                    var kandidat = items[k];
                    if (kandidat.Episode is int number
                        && cover.Episodes.Contains(number)
                        && kandidat.Season == cover.Season
                        && kandidat.SeriesId == cover.SeriesId)
                    {
                        pulled.Insert(0, kandidat);
                        items.RemoveAt(k);
                    }
                }

                if (pulled.Count > 0)
                {
                    items.InsertRange(pos + 1, pulled);
                    foreach (var sibling in pulled)
                    {
                        packQueued.Add(sibling.Id.ToString());
                        if (QueueFilter == null || !QueueFilter.Contains(sibling.Id.ToString()))
                        {
                            queuedTotal++;
                        }
                    }

                    var numbers = pulled.Select(p => p.Episode ?? 0).OrderBy(n => n).ToList();
                    LogUtil.Normal(_logger,
                        "[Sub Scribe-D] pack \"{Release}\" covers {Season}x{First}-{Last} — {N} episode(s) of that release moved right after {File}",
                        cover.ReleaseName, cover.Season, numbers[0], numbers[^1], pulled.Count, Path.GetFileName(item.Path));
                }
            }
        }

        _runSummaryForEvents = null;
        Registry.Flush();
        _searchTracker.Flush(); // F-M47: persist search timestamps after the run
        // F-M183 (user report 23.09.2026, supersedes the "saved only" rule for
        // the run-end line): a run that searched 400 items and saved nothing looked
        // identical to a run that did nothing at all — the single "{N} saved" line hid
        // whether items had no candidates, were already complete, or were skipped as
        // not-due. Print one compact aggregate so a 0-saved run is diagnosable in
        // Normal mode without raising LogMode to Verbose (per-item lines stay Verbose).
        // F-M247: in a dry run nothing was saved. Keep the whole diagnostic aggregate — a dry
        // run is exactly when those counts matter — but label the first number as what it is:
        // the saves the run would have made.
        string savedLabel = summary.IsDryRun ? "would have saved" : "saved";

        // F-M450: reports are filed here — after the walk, before the line that counts them.
        try
        {
            await FlushReportsAsync(summary, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // F-M592: a timeout while reporting is no run abort — the reports stay open.
            _logger.LogWarning(
                "[Sub Scribe-D] report flush stopped on a client timeout — the open reports stay due for the next run (F-M592).");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Sub Scribe-D] report flush failed: {Msg}", ex.Message);
        }

        // F-M535: the traces are detached only AFTER the report dispatch. Before, the
        // detaching came first, and therefore for every report that went out in the flush the log lacked the
        // line "API call POST …/report" — the report stood in the statistics, its evidence not in the
        // log (measured 16.11.: 2 reports counted, 1 POST line visible).
        _api.DebugTrace -= OnApiTrace;
        if (_tvClient is not null)
        {
            _tvClient.DebugTrace -= OnApiTrace;
        }

        _msubClient.DebugTrace -= OnApiTrace;
        _api.Log -= OnApiLog; // F-M232: detach the client's LogInfo channel per run
        _tmdb.Trace -= OnTmdbTrace;
        // F-M473 (operator order 12.11.2026): a saved subtitle is a file Jellyfin has not seen yet.
        // After the walk — and only when something was really saved — each affected library gets
        // the narrow "new and updated files" scan, so the subtitles appear without waiting for the
        // next full database scan. One call per library, never per file; the run does not wait on it.
        TriggerLibraryRefreshForSavedSubtitles(summary);

        // F-M286: {Rejected} names what was FETCHED AND THROWN AWAY. Without it a run that spent
        // its whole daily quota and kept 41 of 50 files read exactly like one that kept everything:
        // "skipped" counts items NOT PROCESSED, so the nine discards sat in no field at all.
        summary.Reject("format-tvst", _tvstFormatRejected, fetched: false); // F-M533 / F-M939 / F-M958

        LogUtil.Detail(_logger, "[Sub Scribe-D] LAUF download — done after {Ms} ms, {Items} item(s) (F-M598)", laufTakt.ElapsedMilliseconds, items.Count);

        // F-M884: the measurement of the run. `allocated` is the consumption the run CAUSED
        // (sum of all allocations, including the discarded ones); `live heap` is what is still in the
        // GC afterwards, `working set` what the process occupies at the operating system. The three numbers
        // together separate "expensive" from "holds memory": a run with 40 MB allocation and 300 MB
        // working set is cheap, one with 2 GB allocation is not, even if it looks
        // small again afterwards.
        long allocEnd = GC.GetTotalAllocatedBytes(precise: true);
        double allocMb = (allocEnd - allocStart) / 1048576.0;
        double perItemMb = items.Count <= 0 ? 0 : allocMb / items.Count;
        double heapMb = GC.GetTotalMemory(forceFullCollection: false) / 1048576.0;
        double wsMb = System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / 1048576.0;
        LogUtil.Debug(
            _logger,
            "[Sub Scribe-D] memory: one run allocated {Alloc} MB for {Items} item(s) ({PerItem} MB/item); live heap {Heap} MB, working set {Ws} MB (F-M884)",
            allocMb.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
            items.Count,
            perItemMb.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
            heapMb.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
            wsMb.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));

        LogUtil.Normal(_logger, 
            "[Sub Scribe-D] download: finished — lock released. {Saved} " + savedLabel + " single file(s) ({SavedSubs} subtitle(s) in them) | {Packs} season pack file(s) ({PackSubs} subtitle(s) in them, files/subs) | {Fitted} fitted ({FitSub} against the embedded subtitle, {FitAudio} to audio) ({FitSec}s) | {NotSignificant} saved without significance | {Rejected} rejected after fetch ({Reasons}) | {NoCand} no candidates | {Ai} AI uploader filtered | {Reported} reported ({ReportsDeferred} deferred) | {NotAvail} lang not available | {Skipped} skipped ({NotDue} not due, {Filtered} filtered, {NoId} no id, {NothingMissing} nothing open) | {Open} open file(s) seen | {Failed} failed | processed {Done}/{Queued} queued | {CacheHits} archive hit(s)",
            summary.Downloaded,
            summary.DownloadedSubs, // F-M980: files/subs
            summary.SeasonPacksDownloaded,
            summary.SeasonPackSubs, // F-M980: files/subs
            summary.FittedToSubtitle + summary.FittedToAudio,
            summary.FittedToSubtitle,
            summary.FittedToAudio,
            (summary.FitMsTotal / 1000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture),
            summary.DownloadedWithoutSignificance,
            summary.RejectedCandidates,
            summary.RejectReasonText(), // F-M939
            summary.SkippedNoCandidates,
            summary.AiUploaderFiltered,
            summary.Reported,
            summary.ReportsDeferred,
            summary.NotAvailable,
            summary.SkippedItems,
            summary.SkippedNotDue,
            summary.SkippedByFilter,
            summary.SkippedNoId,
            summary.SkippedNothingMissing,
            summary.OpenFilesSeen,
            summary.Failed,
            idx,
            queuedTotal,
            _api.ArchiveDiskCache.Hits);
        return summary;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // F-M23: same as the upload pipeline — a run cancelled from outside (user stop,
            // restart, task cancel) must not discard the downloads it already completed.
            // Return the partial summary; the caller still sees the cancel via StopRequested.
            LogUtil.Normal(_logger, "[Sub Scribe-D] download: cancelled — keeping the partial result. {N} saved", summary.Downloaded);
            summary.StopRequested = true;
            return summary;
        }
        catch (OperationCanceledException ex)
        {
            // F-M1036: the same distinction as in the upload — an abort from inside is not a stop.
            LogUtil.Normal(
                _logger,
                "[Sub Scribe-D] download: aborted from inside the run — not a stop, the run token was untouched ({Reason}). Keeping the partial result. {N} saved",
                ex.Message, summary.Downloaded);
            summary.TimedOut = true;
            return summary;
        }
        finally
        {
            Registry.EndBatch(); // F-M602: writes what the bracket collected

            // The watchdog belongs to THIS run and must go down with it even when the run
            // dies on an exception. Before this, disposal sat on the success path only
            // (it was inside the try), so any exception left the monitor alive: it kept
            // polling, and 2.5 min later reported "no progress" for a run that had been
            // dead since the throw. Measured 25.09.2026 — six such phantom aborts, each
            // exactly ~2.5 min after a failed cycle, all with no run in flight. Nothing
            // was actually aborted (the token is per-run and the monitor returns right
            // after firing), but the ERROR line made six dead runs look like six real
            // watchdog aborts. UploadPipeline already did this correctly via `using`.
            if (_watchdog != null)
            {
                _api.ApiActivity -= _watchdog.Heartbeat;
            }

            _watchdog?.Dispose();
            _watchdog = null;

            // F-M369: the archive cache is run-scoped — release its memory with the run so a
            // finished run leaves nothing behind on the Pi.

            // F-M23: keep the partial summary even when the run is cancelled — the caller
            // reads StopRequested and the counters include the work that did land.
            // F-M684: the summary line of the network work, one per source — stands in the finally, so that it also
            // appears after an abort.
            Sources.SourceTraffic.WriteSummary(_logger, Sources.SourceTraffic.KnownKeys);

            // F-M964: a download run deposits packs in the archive and audio signatures. Both are
            // cleaned ONCE per run — otherwise the next run starts on a full lid, and
            // the weekly round would be the only one that ever cleans up.
            try
            {
                int packsWeg = _api.ArchiveDiskCache.Trim();
                int klangWeg = Qa.AudioFitCache.PruneFile(Plugin.Instance?.DataFolderPath);
                int antwortWeg = Api.ApiSearchCache.Trim();
                if (packsWeg + klangWeg + antwortWeg > 0)
                {
                    _logger.LogInformation(
                        "[Sub Scribe] Ablagen nach dem Lauf geraeumt: Archiv {Packs}, Audio {Audio}, Antworten {Answers} (F-M964).",
                        packsWeg,
                        klangWeg,
                        antwortWeg);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[Sub Scribe] Ablagen nach dem Lauf nicht geraeumt: {Msg}", ex.Message);
            }

            // F-M965: the store's summary line belongs to the run — afterwards it starts over.
            Api.ApiSearchCache.WriteRunSummary(_logger);

            // F-M967/F-M970: the context releases its 41,000 tracked lines — as follow-up
            // work of the release, i.e. before a waiting run can get the lock.
            PipelineRunLock.Release(
                _logger,
                "download",
                () =>
                {
                    Plugin.Instance?.SharedDbContext.ReleaseTracker();
                    Qa.QaGates.ReleaseDetector(); // F-M1086
                    Api.TvSubtitlesClient.ResetPackIndex(); // F-M1090
                });
        }
    }

    /// <summary>
    /// F-M49: optional resume after the SubDL daily download limit. With
    /// DownloadContinueAfterLimit enabled and a usable server-reported reset
    /// time, waits — watchdog-kept, cancellable — until the quota window resets
    /// and returns true. Returns false when disabled, when no usable reset time
    /// was reported, or on a second limit hit in the same run; the caller then
    /// stops the run.
    /// </summary>
    /// <param name="ct">Cancellation token (user cancel + watchdog).</param>
    /// <returns>True when the wait completed and the download can be retried.</returns>
    /// <summary>
    /// F-M24a (user decision 09.09.2026): the TMDb call trace goes through ONE gate,
    /// Verbose. F-M245 (28.09.2026): it also went through Detail, so at Debug mode every
    /// TMDb line appeared twice — Verbose is a SUBSET of Debug, not a separate tier, and
    /// "additionally at Debug (superset)" was the misconception behind the second call.
    /// Measured on the 28.09. download run: 198 duplicated messages, all TMDb.
    /// </summary>
    private void OnTmdbTrace(string msg)
    {
        LogUtil.Trace(_config.LogMode, _logger, "{Tag} {Msg}", "[Sub Scribe-D]", msg);
    }

    /// <summary>
    /// F-M24a: per-API-call trace → LogLevel.Debug (never Normal/Verbose).
    /// <para>
    /// F-M684: the pairs are bulk lines (measured 7,016 call/response pairs in one day) and therefore
    /// sit at real Debug level. The channel is at the same time the counting source of the network work: every line
    /// goes through <see cref="Sources.SourceTraffic.NoteTrace"/>, which assigns the request to the source and
    /// keeps it in that source's counter.
    /// </para>
    /// </summary>
    /// <param name="msg">The line of the channel.</param>
    private void OnApiTrace(string msg)
    {
        Sources.SourceTraffic.NoteTrace(msg);
        LogUtil.Debug(_config.LogMode, _logger, "[Sub Scribe-D] {Msg}", msg);
    }

    /// <summary>
    /// F-M232: routes the API client's LogInfo channel into the run log (429 raw bodies,
    /// rate headers, login diagnostics). Detail keeps them at the plugin's own Debug mode.
    /// </summary>
    /// <param name="msg">Message from the API client.</param>
    private void OnApiLog(string msg) => LogUtil.Detail(_config.LogMode, _logger, "[Sub Scribe-D] {Msg}", msg);

    /// <summary>
    /// F-M813 (operator order 29.11.2026: "Api and download/upload rate limit apply globally to all
    /// endpoints"): the allowance applies PER SOURCE and for ALL its endpoints — the reaction to a 429
    /// must therefore ask the source that sent it.
    /// <para>
    /// Before, this stood here as <c>_sources.QuotaAsync(forDownload: true, ct)</c> without a key. That form
    /// answers with the FIRST source of the registry that keeps an allowance — i.e. with SubDL, no matter who
    /// sent the 429. A 429 from opensubtitles.com (20 fetches a day) was thus checked against SubDL's
    /// counter, which said "available", and the run booked it as short-term throttling
    /// instead of an exhausted daily budget: the fetch went on and burned requests.
    /// </para>
    /// </summary>
    /// <param name="quelle">The key of the source that sent the 429; null = registry default.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when work should continue after the wait.</returns>
    /// <param name="quelleFrist">
    /// F-M821: the deadline that the source's <em>answer</em> named (from a 406/429 of the fetch),
    /// or null. It beats everything else — it is the only statement that belongs to the fetch that just
    /// failed.
    /// </param>
    private async Task<bool> WaitOutDailyLimitAsync(string? quelle, CancellationToken ct, DateTime? quelleFrist = null)
    {
        if (!_config.DownloadContinueAfterLimit)
        {
            // F-M152 (rev.10, user decision 17.09.2026): tick OFF = clean stop,
            // NO recovery fire. Items stay due; the next trigger is an arrival
            // event or the weekly anchor. (Old F-M65 fire-on-tick-off removed.)
            LogUtil.Normal(_logger, "[Sub Scribe-D] Daily limit reached - continue-after-limit is OFF: clean stop, no recovery fire (F-M152).");
            return false;
        }

        // (user decision 09.09.2026, option B): arrival runs NEVER wait out the
        // Daily limit — they stop clean; the scheduled runs own the quota wait.
        // The sequential arrival cycle (download THEN upload) would otherwise block
        // the upload direction for hours behind the download wait (verified live).
        if (IsArrivalRun)
        {
            _logger.LogWarning("[Sub Scribe-D] Daily limit (429), arrival run — not waiting, next scheduled run.");
            return false;
        }

        // F-M238 (user decision 28.09.2026): the 429 alone does not prove the
        // allowance is spent — ask the counters first (same source the settings page
        // shows). A trip that left quota free is a rate-limit respacing, not a
        // day-long stop: it gets one fire after JobSpacingMinutes.
        // F-M960 (a) (operator correction 10.12.2026: "But that is a bug", on F-M941 (c)/(d)):
        // an unreadable answer is NO answer about the allowance. It does not take the source out
        // of the run, but falls back to the ladder — the daily path applies only to a
        // CONFIRMED `Spent`.
        // F-M733: allowance via the status contract.
        var kontingent = await _sources.QuotaAsync(quelle, forDownload: true, ct).ConfigureAwait(false);
        var read = kontingent.State switch
        {
            Sources.SourceQuotaState.Available => QuotaRead.Available,
            Sources.SourceQuotaState.Spent => QuotaRead.Spent,
            // F-M835: the hour is used up — the source pauses, no fire is scheduled.
            Sources.SourceQuotaState.Paused => QuotaRead.Paused,
            _ => QuotaRead.Unreadable,
        };
        if (read == QuotaRead.Paused)
        {
            // F-M898 (operator order 04.12.2026: "And pause is wrong. I want a recovery fire,
            // like for the daily limit as well"): the fifth source no longer reports its empty HOUR as
            // "Paused", but like the daily limit as "Spent" with a deadline — it thus runs through
            // the same path. This branch stays for a source that pauses on its own: it does not take part
            // for the rest of the run, without a fire (F-M835).
            if (!string.IsNullOrEmpty(quelle))
            {
                MerkeQuelleTot(quelle, sofort: true);
            }

            _logger.LogWarning(
                "[Sub Scribe-D] {Source}: the source reports itself paused — out for this run (F-M835).",
                quelle ?? "source");
        }

        if (read == QuotaRead.Available)
        {
            _api.ResetRateLimitFlag();
            ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleOverloadFire(upload: false, DateTime.UtcNow);
            _logger.LogWarning(
                "[Sub Scribe-D] 429 is a short-term rate limit — download allowance still has {Remaining}/{Limit} left; "
                + "run respaced by JobSpacingMinutes, item stays due (F-M238).",
                kontingent.Remaining, kontingent.Limit);
            return false;
        }

        // F-M960 (a): only a CONFIRMED `Spent` enters the daily path. An unreadable answer
        // (and any future state this switch does not know) costs one strike and
        // leaves the source in the race — F-M941 (d): "any error in it leads back to the ladder and
        // never to an abort of the run". Measured on 10.12.2026, the old branch took subf2m, tvst and
        // mst out of the run within 18 seconds, although they were still delivering in that same moment.
        if (read != QuotaRead.Spent)
        {
            if (!string.IsNullOrEmpty(quelle))
            {
                MerkeQuelleTot(quelle);   // ladder (F-M927/F-M890), no daily exclusion
            }

            return false;
        }

        // F-M829 (operator correction 30.11.2026: "No retry, no pause"): the allowance is
        // used up — the source is therefore out for the REST of this run, not only for this
        // one fetch. Before, every further item asked it again: measured on prod on 30.11.2026
        // 341 OS calls in 29 minutes, median 4 s apart, the same answer every time ("renewed in
        // 18 h 23 m"). If another reason is in play (network, access), F-M592 has already taken the
        // source out; here comes the case that only the source itself knows.
        if (!string.IsNullOrEmpty(quelle))
        {
            // F-M829: the allowance IS used up — here it stays with the immediate exit (F-M927 covers
            // only the cases in which the source did not explain at all that it cannot go on).
            MerkeQuelleTot(quelle, sofort: true);
        }

        // F-M817 (operator order 29.11.2026: "Furthermore the recovery fire should also be
        // introduced for ost.com"): the reset comes from the SOURCE that sent the 429. Until here
        // only `_api.RateLimitResetUtc` stood here — the header of subdl.com. A 429
        // from opensubtitles.com has no such header, so its fire landed on "next
        // UTC midnight", although the source names its reset itself (`reset_time_utc`, measured:
        // 23:59:59 UTC). Order: self-report of the source asked, then the header, then
        // UTC midnight as an emergency anchor.
        DateTime? quelleReset = quelleFrist ?? kontingent.ResetAtUtc?.UtcDateTime;
        var reset = quelleReset ?? _api.RateLimitResetUtc;

        if (quelleReset.HasValue)
        {
            LogUtil.Normal(
                _logger,
                "[Sub Scribe-D] Daily limit of {Source} — it names its own reset {ResetUtc} UTC; the recovery fire hangs on that (F-M817).",
                quelle ?? "the source",
                quelleReset.Value.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));
        }

        // F-M49/F-M54 (user decision 08.09.2026 evening): the daily-limit 429 carries
        // NO reset header in practice (verified live) — fall back to the next
        // UTC midnight (the quota resets per UTC day, panel-verified 09.09.2026).
        if (!reset.HasValue)
        {
            var nowUtc = DateTime.UtcNow;
            reset = nowUtc.Date.AddDays(1); // next 00:00 UTC
            LogUtil.Normal(_logger, 
                "[Sub Scribe-D] Daily limit reached without a server-reported reset time — waiting until {ResetUtc} UTC (next UTC midnight) instead.",
                reset.Value.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));
        }

        if (_dailyLimitWaits >= 1)
        {
            // F-M945: an exhausted allowance of ONE source does not end the run as long as another
            // still answers. Measured on 09.12.2026: the run ended at 461 of 1260, although
            // tvsubtitles kept running.
            if (!LebtNochEineQuelle(quelle))
            {
                _logger.LogWarning(
                    "[Sub Scribe-D] Daily limit again and no source is left — run stopped, next scheduled run (F-M945).");
                return false;
            }

            _logger.LogWarning(
                "[Sub Scribe-D] {Source}: allowance spent — it stays out, the run continues with the others (F-M945).",
                quelle ?? "the source");

            // The source stays out for the rest of the run (done above); false here means
            // "skip this fetch", NOT "end the run" — that is decided solely by
            // LebtNochEineQuelle (F-M945).
            return false;
        }

        _dailyLimitWaits++;

        // (user decision 09.09.2026 "restart after the daily limit at a random 2..4 h after
        // the official reset"): resume 5-30 min AFTER the official reset (,
        // 11.09.2026: quota resets roll, big offset no longer needed) — not exactly at it —
        // every API consumer hammers SubDL at 00:00 UTC (verified: the 02:05 post-reset
        // run died on a service_busy 429 five minutes after reset, panel showed 24/2000).
        // Same anti-synchronization rationale as F-M51's per-installation anchors.
        // F-M817: the reset of the source asked applies when it names one; otherwise the header; otherwise
        // the emergency anchor. Before, only `_api.Edge429NoHeaders` or the SubDL header decided, so that
        // the fourth source always landed on the emergency anchor.
        var effectiveReset = reset.Value;
        // F-M152 rev.10: no local dicing - the coordinator adds 30..300 min
        // per fire (direction-independent, crypto RNG).

        string resetLocal = TimeZoneInfo.ConvertTimeFromUtc(effectiveReset, TimeZoneInfo.Local).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var fireInfo = ScheduledTasks.ScribeSchedulerCoordinator.Instance?.GetPendingFireUtc(upload: false);
        _logger.LogWarning(
            "[Sub Scribe-D] Daily download limit (429) — run stopped. Reset ~{ResetLocal} local; recovery fire ~{Next} local (F-M152, F-M182).",
            resetLocal,
            fireInfo.HasValue
                ? TimeZoneInfo.ConvertTimeFromUtc(fireInfo.Value, TimeZoneInfo.Local).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                : "next scheduled run");

        // F-M152: NO in-run wait — the task stops clean and the SchedulerCoordinator
        // re-fires this direction once at anchor + jitter (30..300 min, diced per fire —
        // the coordinator's dice; a plain deferral uses JobSpacingMinutes instead).
        // F-M182 (user report 23.09.2026): this used ScheduleRecoveryFireAt, which sets
        // alreadyJittered:true — the fire landed EXACTLY on the reset (verified live:
        // 21.09. download, reset 02:00 local → fire 02:00 local, +0 min) while the log
        // claimed "+30..300 min jitter". SubDL reports reset_at = 00:00 UTC for every
        // consumer, so a jitter-free fire walks straight into the collective-restart
        // herd the jitter exists to avoid. ScheduleRecoveryFire leaves the dicing to the
        // coordinator (30..300 min, crypto RNG, per fire, direction-independent).
        // F-M897: the fire carries the source along whose allowance is exhausted. When firing, the
        // run then asks only it — the other engines have missed nothing in the meantime.
        // F-M898: the extra depends on the WINDOW of the statement — the empty hour of the fifth source gets
        // 5..15 min, its day 15..45 min (F-M880), every other source the general 30..300 min (F-M874).
        var zugabeFenster = Sources.Subsource.SubsourceBackoff.QuotaJitterMinutes(quelle, kontingent.Window)
            ?? (ScheduledTasks.ScribeSchedulerCoordinator.QuotaJitterLowMinutes,
                ScheduledTasks.ScribeSchedulerCoordinator.QuotaJitterHighMinutes);
        ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleRecoveryFire(
            upload: false,
            effectiveReset.ToUniversalTime(),
            zugabeFenster.Item1,
            zugabeFenster.Item2,
            quelle);
        return false;
    }

    /// <summary>
    /// F-M942: the lead by which a remembered failure ends BEFORE the next re-ask. Three
    /// hours, because the attempt is then repeated once before the due entry rather than after it.
    /// </summary>
    private static readonly TimeSpan SeasonMissLead = TimeSpan.FromHours(3);

    /// <summary>
    /// F-M942: the memo deadline for season failures of the entry that is currently running (interval − 3 h).
    /// </summary>
    private TimeSpan _seasonMissTtl;

    /// <summary>
    /// F-M953: the entry's rate limit — paid ONCE, measured across the whole engine loop.
    /// <para>
    /// Operator order 10.12.2026, verbatim: "the api rate limit applies globally across all searches of the
    /// engines for the respective item. I.e.: engine 6 ended minus engine 1 started. If then the rate limit is
    /// not yet used up, wait the difference." The pause after the individual call
    /// is suspended for the duration of the loop (<see cref="Api.ExternalApiPacer.SuspendForSweep"/>);
    /// here only what is still missing up to the configured pause is waited. An entry whose search
    /// took longer anyway does not wait at all.
    /// </para>
    /// </summary>
    /// <param name="item">The entry — only for the log.</param>
    /// <param name="startTicks">The start mark of the engine loop.</param>
    /// <param name="ct">Cancellation token of the run.</param>
    /// <returns>A task that completes after the rest of the pause.</returns>
    private async Task RateLimitFuerEintragAsync(BaseItem item, long startTicks, CancellationToken ct)
    {
        int sollMs = Api.ExternalApiPacer.PauseMs;
        if (sollMs <= 0)
        {
            return;
        }

        int istMs = (int)System.Diagnostics.Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
        int restMs = sollMs - istMs;
        string datei = Path.GetFileName(item.Path ?? item.Name);

        // F-M956 (operator order 10.12.2026, on the question about the idle time: "Yes"): if no
        // source was really asked — everything skipped inside the refetch window, all sources switched off —,
        // then there is nothing to pay either. Measured 10.12.2026: 246 of 249 entries had not a
        // single call and together burned 123 s.
        if (Api.ExternalApiPacer.SweepCalls == 0)
        {
            LogUtil.PerItem(
                _config.LogMode,
                _logger,
                "[Sub Scribe-D] {File} — engine sweep {Ist} ms, no engine was asked, nothing is paid (F-M956)",
                datei,
                istMs);
            return;
        }

        if (restMs <= 0)
        {
            LogUtil.PerItem(
                _config.LogMode,
                _logger,
                "[Sub Scribe-D] {File} — engine sweep {Ist} ms, the {Soll} ms rate limit is already covered (F-M953)",
                datei,
                istMs,
                sollMs);
            return;
        }

        LogUtil.PerItem(
            _config.LogMode,
            _logger,
            "[Sub Scribe-D] {File} — engine sweep {Ist} ms, waits {Rest} ms to pay the {Soll} ms rate limit once for the item (F-M953)",
            datei,
            istMs,
            restMs,
            sollMs);

        await Task.Delay(restMs, ct).ConfigureAwait(false);
    }

    private async Task ProcessItemAsync(BaseItem item, List<string> targets, DownloadRunSummary summary, SkipFilter skipFilter, TimeSpan refetchGap, CancellationToken ct)
    {
        string? mediaPath = item.Path;
        if (string.IsNullOrWhiteSpace(mediaPath))
        {
            summary.SkippedItems++;
            summary.SkippedByFilter++;
            return;
        }

        // F-M60 REMOVED (operator order 08.10.2026): the file-missing give-up and its counter are
        // gone from both pipelines — "Alleinige Aufgabe database refresh". The seeder already refuses
        // an item whose file is gone before it can enter a queue, so this branch could only fire for
        // a file that vanished mid-run, and that case is reported as a failure below rather than
        // counted towards a give-up. The registry cleanup it performed now belongs to the refresh's
        // phase 3b, which does it by PATH on every run and behind the same fail-safe as its
        // neighbours.

        // (10.09.2026, user decision): one probe write per directory PER RUN,
        // lazily on first contact — runs BEFORE any API search/download work for this
        // item. A read-only directory short-circuits the whole item (and every later
        // item in the same directory) with a single clear log line instead of a
        // per-file write failure + retry loop. The verdict never outlives the run.
        string itemDir = Path.GetDirectoryName(mediaPath) ?? ".";
        if (_readonlyDirs.Contains(itemDir))
        {
            summary.SkippedItems++;
            summary.SkippedByFilter++;
            return;
        }

        if (!_probedDirs.Add(itemDir))
        {
            // already probed this run and found writable — fall through
        }
        else if (!await ProbeWritableAsync(itemDir, ct).ConfigureAwait(false))
        {
            summary.SkippedItems++;
            summary.SkippedByFilter++;
            return;
        }

        // The bare existence read stays: it is the loop's precondition, not a give-up. A file that
        // vanished between seeding and this run is reported as a failure instead of crashing the run
        // halfway through its per-language work.
        if (!File.Exists(mediaPath))
        {
            summary.Failed++;
            ReportOutcome(item, ItemOutcome.RealFailure);
            LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe-D] FILE MISSING {File} — vanished between seeding and this run", Path.GetFileName(mediaPath));

            return;
        }

        // F-M263 (user decision 30.09.2026): the language gate is NOT called here any more.
        // It was redundant: the seeder resolves untagged tracks before the queue decision, and there
        // is no way into this pipeline that skips that scan — `SeedAndMaybeRunAsync` seeds first and
        // only then calls `RunDirectionAsync`, and every trigger goes through it (scheduled task,
        // arrival, follow-up, manual). So by the time an item is worked here, the seeder has already
        // corrected its container AND moved its registry rows. Calling the gate again found nothing
        // to do; what it could still do was harmful, because this call site passed NO registry
        // (`new LanguageTagGate(_logger, _config)`) and therefore got no hash pair back — a write
        // here would have left the file with two identities and the download mark on the dead one,
        // the exact defect F-M261's `ReplaceMediaIdentity` exists to prevent. And with a dry run
        // armed it rewrote media files before the first dry-run check in this method was reached.
        // The coverage check below reads the seeder's result from the REGISTRY instead.

        // F-M88c + F-M234 (B): media content hash for file-complete short-circuit.
        string? mediaHash = Registry.GetMediaHash(mediaPath);

        // F-M22 (defect fixed 02.10.2026): BOTH registry writes below are STORED STATE and run
        // ahead of the dry-run exit (which sits per language, far below this method's pro-item
        // section). A dry run must write no stored verdict, so the pair moves behind one guard.
        // The hash itself is still read — the coverage check needs it either way; only the
        // WRITING is held back. In a real run the behaviour is unchanged.
        if (!_config.DownloadDryRun)
        {
            if (!string.IsNullOrEmpty(mediaHash))
            {
                Registry.MarkAndFlush(() => Registry.EnsureFile(mediaHash, item.Id.ToString("D"), mediaPath));
            }

            // F-M257: record what the container carries, before any work decision is taken. The
            // download side asks what subtitle data are covered (F-M282); on an install where the
            // uploader never runs that area was empty, so the question was answered "absent" forever
            // for a track sitting right there. This runs ahead of the open-pair check on purpose: a
            // settled item still has facts worth having — but only a real run records them.
            ObserveEmbeddedFacts(item, mediaHash);
        }

        // F-M283 (user decision 02.10.2026): the download mark is GONE, and with it the short-circuit
        // this block used to be. It read a stored verdict, then re-derived a list of "open tokens"
        // from a DIFFERENT set of evidence than the check that had written it — so a variant embedded
        // in the container had a registry verdict and no sidecar, the withhold check refused the mark,
        // the mark was never written, and the item stayed due forever while the regular subtitle was
        // re-fetched on every pass.
        //
        // The question is now asked once, at the grain of the subtitle datum: which of the required
        // PAIRS have no evidence? Both answers — "is this file done" and "may it be marked done" —
        // were always the same question, and with the mark deleted there is only one of them left.
        var required = Jellyfin.Plugin.SubScribe.Registry.SubtitleRef
            .Required(TargetLanguages, _config.DownloadHearingImpaired);
        var openPairs = Registry.OpenPairs(
            mediaPath, required, EmbeddedPresentLanguagesOf(item),
            onlyOwnDownloads: !_config.DownloadOnlyMissing,
            countOriginals: !_config.QaDownloadAutoSync,
            // F-M1040: the loose sidecars appear at Jellyfin as external subtitle tracks —
            // with path, language, HI and Forced. No directory listing in the run.
            listing: Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.FromStreams(
                _mediaSourceManager.GetMediaStreams(item.Id)),
            listDirectory: false);

        // F-M320 (operator order 08.10.2026): a gate rejection no longer closes a pair. The QA retry
        // limit is the FIT's budget (F-M318) — it says how often another candidate may be fetched
        // hoping for a provable correction, not how often a language may be tried. The give-up filter
        // that used to sit here removed a pair from the work list after N gate rejections, which made
        // a file whose candidates are all badly ripped look "settled as unavailable" and stopped it
        // ever being searched again. What still bounds the work on such a file is the download budget
        // (F-M50) per run, plus the burned-release memory (F-M200) so the same discard is never
        // fetched twice.
        var openStale = openPairs.ToList();

        if (openStale.Count == 0)
        {
            // Everything required has evidence, or SubDL settled it as unavailable. Nothing to do —
            // and because the answer is derived, it cannot be stale: deleting a subtitle puts its
            // pair back in this list on the next ask, with no invalidation step and no stored stamp
            // to be overtaken. That is why `MarksInvalidated` is gone: there was never a mark to
            // invalidate, only a deletion whose evidence disappeared.
            summary.SkippedItems++;
            LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe-D] SKIP {File} — nothing open", Path.GetFileName(mediaPath));
            return;
        }

        if (openPairs.Count > openStale.Count)
        {
            // Something is open but settled-as-unavailable. Only informative: the QA budget is not a
            // give-up, it says "do not ask SubDL for this again this cycle".
            LogUtil.PerItem(
                _config.LogMode,
                _logger,
                "[Sub Scribe-D] open but QA-exhausted {File}: {Pairs}",
                Path.GetFileName(mediaPath),
                string.Join(",", openPairs.Select(r => r.ToString())));
        }

        // F-M47: per-item refetch gate — never-searched items (new arrivals) pass
        // immediately; already-searched items only when the interval has elapsed
        // F-M829: the stamp carries the source state along — a changed state (source added, gone or
        // newly switched on) lifts the interval by itself, instead of leaving a verdict about three sources as the
        // answer to a question about four.
        // F-M950: the gate now additionally asks the switched-on sources — if each has its own
        // timestamp inside the window, the entry is not due, even without an overall stamp.
        if (!_searchTracker.IsDue(item.Id.ToString(), refetchGap, targets, QuellenFingerabdruck(), EingeschalteteQuellen()))
        {
            summary.SkippedItems++;
            summary.SkippedNotDue++;
            return;
        }

        // F-M942 (operator order 09.12.2026: "Memo duration … refetch interval minus 3 h I would
        // say dynamically"): the deadline of a remembered failure is THIS entry's interval minus
        // three hours — and the interval comes from the SAME function as the gate above
        // (`NextAskGap`), so that memo and re-ask do not drift apart. Without an interval
        // (Manual/Never) there is no deadline; then only the running run remembers.
        // F-M959: the interval is the interval — an empty answer no longer extends it.
        TimeSpan takt = DownloadSearchTracker.NextAskGap(refetchGap);
        _seasonMissTtl = takt > SeasonMissLead ? takt - SeasonMissLead : TimeSpan.Zero;

        // REMOVED (user decision 11.09.2026): move detection was dropped —
        // a moved file is simply treated as new content; MissingLanguages (file
        // existence, zero API cost for present SRTs) drives what is searched.

        // F-M34/M35: global skip filters (same as upload)
        string? skip = skipFilter.GetSkipReason(mediaPath);
        if (skip != null)
        {
            summary.SkippedItems++;
            summary.SkippedByFilter++;
            LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe-D] SKIP {File} — {Reason}", Path.GetFileName(mediaPath), skip);

            return;
        }

        // F-M45: hard mode → no id, no download; soft mode → title-based search.
        // F-M66 (user decision 09.09.2026, replaces the 15-min wait): id resolution
        // in ONE pass whenever the IMDb ID is missing — 60 s metadata wait (arrival
        // only, 30 s heartbeat loop), then the TMDB ladder (id→IMDB, title search),
        // then requeue-with-counter.
        // F-M151b: the download ID quality gate — first validate/correct JF ids against
        // TMDb so JF and TMDb point at the same title. No switch: it is the standard path,
        // and the run does not start without the TMDb key it depends on (F-M203).
        var (imdbId, tmdbId, season, episode, isSeries) = ResolveIds(item);

        // F-M217 (27.09.2026, user decision "always search type-neutral and do not get involved with
        // the JF classification"): the FILE NAME is the authority for the
        // content TYPE and for the episode numbers. F-M190 already established that
        // for the upload side ("an episode in a 'movies' library is imported as a
        // Movie") and MediaNameParser was written for it — but the download side
        // never applied it. Consequences measured 27.09.2026 on the test library:
        // an episode sitting in a library typed movies arrives as a Movie, so
        // ResolveIds reports season=0/episode=0 and the item NAME is the raw file
        // name ("Reacher.S03E01"), which the type-neutral TMDb search/multi cannot
        // match (0 hits for "Reacher.S03E01", immediate hits for "Reacher"). Both
        // broke the run before it started; the pack fix (F-M215) could never fire
        // because its guard needs season/episode > 0.
        var parsedName = MediaNameParser.Parse(mediaPath);
        if (parsedName.IsSeries)
        {
            if (!isSeries)
            {
                isSeries = true;
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[Sub Scribe-D] type from file name (not Jellyfin) {File} — series, name states S{Season}E{Episode}",
                    Path.GetFileName(mediaPath), parsedName.Season ?? 0, parsedName.Episode ?? 0);
            }

            if (parsedName.Season is int ps && ps > 0)
            {
                season = ps;
            }

            if (parsedName.Episode is int pe && pe > 0)
            {
                episode = pe;
            }
        }

        // Title that every lookup below asks about: the series name for episodes,
        // the parsed file-name title when the name itself stated the series (the
        // JF NAME is the raw file name in exactly the mis-typed case this fixes).
        string title = isSeries ? (item as Episode)?.Series?.Name ?? item.Name : item.Name;
        if (parsedName.IsSeries && parsedName.Title is { Length: >= 2 } parsedTitle)
        {
            title = parsedTitle;
        }

        // F-M203 (25.09.2026, user decision "the TMDb key becomes mandatory, only series get
        // refused"): a SERIES cannot be matched without TMDB — the show id that both
        // the SubDL search and the series/episode pairing need comes from the key. Films
        // keep working. Same fail-closed rule as the upload side.
        // F-M231 (27.09.2026, user decision "we always test jf's id against tmdb"): the FILE
        // NAME's year wins for the id test — Jellyfin's year comes from the same metadata
        // that may be pinned to the wrong title, so asking with it can only confirm the
        // mistake. Mayday: nfo year 2003 (documentary) vs. name year 2026 (the film); the
        // test needs 2026 to see anything but the wrong series.
        int? idTestYear = parsedName.Year ?? ((item as Movie)?.ProductionYear is int ipy ? ipy
            : (item as Episode)?.Series?.ProductionYear is int isy ? isy
            : null);

        if (!string.IsNullOrWhiteSpace(imdbId) || !string.IsNullOrWhiteSpace(tmdbId))
        {
            // F-M231: ALWAYS test Jellyfin's ids against TMDb by TITLE and YEAR before using
            // them. ResolveAndValidateIdsAsync below only asks whether the two ids describe
            // the same entity — a wrongly pinned pair passes that, so it cannot catch an
            // item whose metadata points at the wrong title.
            var verified = await _tmdb.VerifyIdsAgainstTmdbAsync(imdbId, tmdbId, title, idTestYear, isSeries, ct).ConfigureAwait(false);
            if (verified.Corrected)
            {
                imdbId = verified.Imdb;
                tmdbId = verified.Tmdb;
                isSeries = verified.IsSeries;
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[Sub Scribe-D] TMDb id test corrected the item — tmdb={Tmdb} imdb={Imdb} {File}.",
                    tmdbId ?? "-", imdbId ?? "-", Path.GetFileName(mediaPath));
            }

            // title comes from the F-M217 block above (file name wins).
            int? year = (item as Movie)?.ProductionYear is int py ? py
                : (item as Episode)?.Series?.ProductionYear is int sy ? sy
                : null;
            var (correctedImdb, correctedTmdb) = await _tmdb.ResolveAndValidateIdsAsync(imdbId, tmdbId, title, year, isSeries, ct).ConfigureAwait(false);
            if (correctedImdb != null || correctedTmdb != null)
            {
                imdbId = correctedImdb ?? imdbId;
                tmdbId = correctedTmdb ?? tmdbId;
            }
            else
            {
                imdbId = null;
                tmdbId = null;
            }
        }

        if (string.IsNullOrWhiteSpace(imdbId))
        {
            // (user decision 12.09.2026 "Ne. Direkt starten."): the 60 s
            // metadata wait is GONE — arrival runs go straight to the TMDB ladder
            // when the JF ids are empty. The ladder itself (tmdb->imdb, title
            // search, filename parse) is fast and idempotent; JF metadata that
            // arrives late is picked up by the next run's ladder re-run.

            // F-M66: TMDB ladder now runs in BOTH directions without RequireImdb gating —
            // "if tmdb available, fetch imdb" (user decision 09.09.2026): TMDB→IMDB via key,
            // then a title search.
            if (string.IsNullOrWhiteSpace(imdbId) && !string.IsNullOrWhiteSpace(tmdbId) && _tmdb.IsConfigured)
            {
                imdbId = await _tmdb.ResolveImdbAsync(tmdbId, isSeries, ct).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(imdbId) && _tmdb.IsConfigured)
            {
                // title comes from the F-M217 block above (file name wins).
                int? year = (item as Movie)?.ProductionYear is int py ? py
                    : (item as Episode)?.Series?.ProductionYear is int sy ? sy
                    : null;

                // F-M219 (27.09.2026): the TYPE-NEUTRAL search runs FIRST, like the upload
                // side (F-M190). The typed search below searches one endpoint only, so it
                // inherits whatever type Jellyfin guessed — the very assumption F-M217
                // stopped trusting. A name-detected series that Jellyfin typed as a Movie
                // therefore asked search/movie and could not match. The multi-search lets
                // TMDB decide the type, and its year check keeps that from costing
                // precision on ambiguous titles. The typed search stays as the second
                // rung, where a known type plus the year is the sharper query.
                var multi = await _tmdb.ResolveByMultiSearchAsync(title, year, isSeries, ct).ConfigureAwait(false);
                if (multi.Found)
                {
                    imdbId = multi.Imdb;
                    tmdbId = multi.Tmdb;
                    if (multi.IsSeries != isSeries)
                    {
                        isSeries = multi.IsSeries; // TMDB decides, not Jellyfin
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] TMDb resolved this as a {Kind} — type corrected {File}.",
                            multi.IsSeries ? "series" : "movie", Path.GetFileName(mediaPath));
                    }
                }
                else
                {
                    (imdbId, tmdbId) = await _tmdb.ResolveImdbByTitleAsync(title, year, isSeries, ct).ConfigureAwait(false);
                }

                // (user decision 11.09.2026): filename fallback — when the
                // JF title search failed, parse the RELEASE FILENAME (the most
                // honest data: user-renamed files, JF wrong content-type) and
                // retry with the parsed title/year/type. Fixes e.g. "New Zealand
                // Spy 2026 S01E01 …" searched as movie (JF typed it as movie) →
                // 0 results, while search/tv finds it instantly.
                if (string.IsNullOrWhiteSpace(imdbId) && string.IsNullOrWhiteSpace(tmdbId))
                {
                    string fnFileName = Path.GetFileName(mediaPath);
                    var fnParsed = ParseFileNameForIds(fnFileName);
                    string? fnTitle = fnParsed.Title;
                    int? fnYear = fnParsed.Year;
                    bool fnIsSeries = fnParsed.IsSeries;
                    string? fnImdbFromName = MediaNameParser.ExtractImdbId(fnFileName);
                    // F-M348 (11.10.2026, operator decision): a parsed title that still carries brackets or
                    // percent signs is not a title — refusing here keeps the banal mis-hits out ("English"
                    // → "Johnny English"; a name whose title is only "S01"). 54 of 1224 measured.
                    bool fnTitleUsable = fnTitle != null && fnTitle.Length >= 2
                        && !fnTitle.AsSpan().ContainsAny(UnusableTitleChars);
                    if (fnTitle != null && !fnTitleUsable)
                    {
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] filename fallback refused {File} — the name yields no usable title (\"{Title}\")",
                            fnFileName, fnTitle);
                    }

                    if (fnTitleUsable && (fnIsSeries != isSeries || fnTitle != title))
                    {
                        // F-M346/F-M347 (11.10.2026, operator decisions): this fallback CONFIRMS, it never
                        // guesses. A series without a year is resolved through the episode its name states
                        // (61 of 70 series names carry no year, and the loose first-hit route was right 4 of
                        // 14 times). A film without a year stays unresolved instead of being pinned to TMDb's
                        // most popular namesake. An id the name states counts only when the title route agrees
                        // with it — one measured entry stated an id belonging to a different film.
                        string? fnNameImdb = null;
                        string? fnNameTmdb = null;
                        if (fnIsSeries && fnParsed.Season is int fnSeason && fnParsed.Episode is int fnEpisode)
                        {
                            (fnNameImdb, fnNameTmdb) = await _tmdb.ResolveSeriesByEpisodeAsync(fnTitle!, fnSeason, fnEpisode, ct).ConfigureAwait(false);
                        }
                        else if (fnYear is int fnYearAsked)
                        {
                            var fnStrict = await _tmdb.ResolveByTitleYearAsync(fnTitle!, fnYearAsked, fnIsSeries, ct).ConfigureAwait(false);
                            if (fnStrict.Found)
                            {
                                fnNameImdb = fnStrict.Imdb;
                                fnNameTmdb = fnStrict.Tmdb;
                            }
                        }

                        string? fnIdTmdb = null;
                        if (fnImdbFromName != null)
                        {
                            fnIdTmdb = await _tmdb.ResolveTmdbByImdbAsync(fnImdbFromName, ct).ConfigureAwait(false);
                            if (fnIdTmdb != null && fnNameTmdb != null
                                && !string.Equals(fnIdTmdb, fnNameTmdb, StringComparison.Ordinal))
                            {
                                LogUtil.PerItem(_config.LogMode, _logger,
                                    "[Sub Scribe-D] filename fallback refused {File} — the name states imdb={Imdb} (tmdb={IdTmdb}) while its own title \"{Title}\" ({Year}) resolves to tmdb={NameTmdb}; neither is trusted",
                                    fnFileName, fnImdbFromName, fnIdTmdb, fnTitle,
                                    fnYear.HasValue ? fnYear.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "no year",
                                    fnNameTmdb);
                                fnIdTmdb = null;
                                fnNameTmdb = null;
                                fnNameImdb = null;
                            }
                        }

                        imdbId = !string.IsNullOrWhiteSpace(fnNameImdb) ? fnNameImdb : (fnNameTmdb != null ? fnImdbFromName : null);
                        tmdbId = fnNameTmdb ?? fnIdTmdb;
                        if (!string.IsNullOrWhiteSpace(imdbId) || !string.IsNullOrWhiteSpace(tmdbId))
                        {
                            isSeries = fnIsSeries; // the filename knows the content type
                            summary.IdResolvedFromFilename++;
                            LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe-D] filename fallback {File} — title {Title} ({Kind} {Year}) → imdb={Imdb}",
                                Path.GetFileName(mediaPath), fnTitle, fnIsSeries ? "tv" : "movie", fnYear, imdbId);
                        }
                    }
                }
            }

            // F-M45 (operator order 08.10.2026): the IMDb/TMDb match is a HARD criterion — the
            // switch that could soften it is gone. An item with no resolvable id does not search
            // SubDL at all. The removed soft mode ran a film_name search on a PARSED FILENAME, and a
            // title-only hit on a wrong-year release is exactly the mis-download this gate prevents —
            // the switch that could let it through is gone (no replacement; see F-M45).
            if (string.IsNullOrWhiteSpace(imdbId) && string.IsNullOrWhiteSpace(tmdbId))
            {
                summary.SkippedItems++;
                summary.SkippedNoId++;
                if (_config.LogMode >= LogLevelMode.Verbose)
                {
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe-D] SKIP {File} — no id resolvable (TMDb ladder failed) — the next run tries again",
                        Path.GetFileName(mediaPath));
                }

                return;
            }

        }

        // F-M66: the ladder above already resolved TMDB→IMDB and ran the title
        // search when the item arrived id-less. Items that entered this method
        // WITH a tmdb id (JF metadata) still need the IMDB fetch here.
        if (string.IsNullOrWhiteSpace(imdbId) && _tmdb.IsConfigured && !string.IsNullOrWhiteSpace(tmdbId))
        {
            imdbId = await _tmdb.ResolveImdbAsync(tmdbId, isSeries, ct).ConfigureAwait(false);
        }

        // F-M45 (operator order 08.10.2026): an id-less item (no IMDB, no TMDB at all) does not
        // search SubDL, full stop — the switch that once let it continue with the TMDB id alone is
        // gone. This second gate stays because an item can still arrive here id-less: the TMDB
        // fetch above needs a tmdb id to begin with, and directed fires never ran the ladder.
        if (string.IsNullOrWhiteSpace(imdbId) && string.IsNullOrWhiteSpace(tmdbId))
        {
            summary.SkippedItems++;
            summary.SkippedNoId++;
            LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe-D] SKIP {File} — no id resolvable (after wait + TMDB)", Path.GetFileName(mediaPath));

            return;
        }

        // F-M282 (user decision 02.10.2026): the two search pools are fed from the PAIRS, separately.
        //
        // This is the spot that produced the wasted downloads. The old code asked which LANGUAGES had
        // no variant and appended them to the same `missing` list that feeds the `hi=0` search — so a
        // missing German variant made the regular German subtitle "missing", the search ran with
        // `hi=0` on a language whose .de.srt had been on disk for days, and the file was re-fetched.
        // SubDL serves the two sides from separate, non-overlapping pools (F-M241), so they must be
        // fed separately here: `regularMissing` drives `&hi=0`, `variantMissing` drives `&hi=1`.
        var requiredPairs = RequiredPairs(targets);
        var openPairsNow = Registry.OpenPairs(
            mediaPath, requiredPairs, EmbeddedPresentLanguagesOf(item),
            onlyOwnDownloads: !_config.DownloadOnlyMissing,
            countOriginals: !_config.QaDownloadAutoSync,
            // F-M1040: the same information as a directory listing, only from Jellyfin's tracks.
            listing: Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.FromStreams(
                _mediaSourceManager.GetMediaStreams(item.Id)),
            listDirectory: false);

        var regularMissing = Jellyfin.Plugin.SubScribe.Registry.SubtitleCoverage
            .RegularLanguages(openPairsNow);
        var variantMissing = Jellyfin.Plugin.SubScribe.Registry.SubtitleCoverage
            .VariantLanguages(openPairsNow);
        var missing = new List<string>(regularMissing);

        if (missing.Count == 0 && variantMissing.Count == 0)
        {
            summary.SkippedItems++;
            summary.SkippedNothingMissing++;
            // F-M283: nothing open means nothing to fetch. No mark is written any more — the question
            // at the top of this method IS the answer, asked fresh every run, so there is no stored
            // verdict left to settle or to contradict.
            return;
        }

        // The variant pool is asked even when nothing regular is missing: that is the whole point of
        // judging the datum instead of the language. A file with its German on disk but no German
        // variant has work to do, and it must not be reached by re-requesting German.
        if (missing.Count == 0)
        {
            LogUtil.PerItem(
                _config.LogMode,
                _logger,
                "[Sub Scribe-D] {File} — only the variant is open: {Pairs} (regular files present, no re-fetch)",
                Path.GetFileName(mediaPath),
                string.Join(",", openPairsNow.Select(p => p.ToString())));
        }

        // F-M88c: track which target languages reached a terminal state this run
        // (downloaded, not-available, or QA-exhausted). Used at the end to decide
        // whether the whole file can be marked complete.
        var closedLangs = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // F-M320 (operator order 08.10.2026): the QA retry limit is the FIT's budget (F-M318), so it no
        // longer removes a language from the search. The removal that used to sit here — "QA-exhausted
        // pairs are removed BEFORE the search" — was the other half of the give-up the operator
        // removed; keeping it would have left the same silence at a different place in the run. What
        // bounds a hopeless file now is the download budget per run (F-M50) and the burned-release
        // memory (F-M200), both of which leave the search itself intact.

        // F-M504 (user correction 15.11.2026: "Search engines are queried in order.
        // At the moment there are 2"): the sources are ASKED in the configured order, not merely
        // sorted in it. Until here the SubDL search stood as a fixed block in this method and
        // therefore ALWAYS ran first; the `DownloadOrder` setting afterwards only decided who leads in the
        // ranking and who is queried as an "additional source". With `TvSubtitlesFirst`,
        // tvsubtitles was thus asked only AFTER SubDL — the configured order was a statement
        // about the ranking, not about the flow.
        //
        // Now there is ONE loop over `DownloadQueryOrder()` — the configured source first,
        // then the others in enum order, PER SOURCE filtered via `SourceAllowed` and a
        // wired endpoint:
        //
        //   * the main search (SubDL) is the query of ITS OWN source. `RunV2SearchAsync` is more than
        //     a search request (id check with backfill, HI pool, quota paths) and therefore remains
        //     exactly the block it was — it just runs at the place the order prescribes.
        //   * every other source is asked exactly once for EVERY missing language via its endpoint
        //     (`ForeignCandidatesAsync`), in the same loop, at its place.
        //
        // Inside the loop there is NO exit: an empty answer of the first source ends
        // nothing, the next one is asked anyway (F-M504). Only AFTER the loop does it
        // decide whether the item has "no candidates". The ranking of the hits follows the same
        // list: rank 0 is the source asked first (`quellenRang` further below).
        var quellenReihenfolge = DownloadQueryOrder(isSeries);

        // The answers of the sources. The main search enters its candidates itself, every
        // additional source its hits per language — after the loop every source asked has run exactly
        // once, and none waited for another.
        List<SubtitleCandidate> candidates = new();
        bool usedBackup = false;
        int thresholdPassCount = 0;
        var fremdProSprache = new Dictionary<string, List<SubtitleCandidate>>(StringComparer.OrdinalIgnoreCase);

        // F-M1185: was der Lauf TATSAECHLICH gefragt hat. Die Zeile "no candidates for [...]" nannte
        // bisher `missing`, also nur die regulaere Liste — bei einem Titel, dem nur die HI-Fassung fehlt,
        // stand dort "[]", obwohl sehr wohl nach DEU (HI) gefragt wurde. Das Log behauptete damit einen
        // Aufruf ohne Zielsprache, den es nicht gab (26.12.2026 als Defekt gelesen).
        var gefragtSprachen = new System.Collections.Generic.SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        // F-M664 (operator order 21.11.2026: "Every engine works for itself"): the HI hits
        // are kept PER ENGINE, not in a shared pot. The key is the source;
        // the collection is read in the order in which the engines were asked
        // (`quellenReihenfolge`) — see `HiPoolForLanguage` further below.
        //
        // F-M663 separated the two sides of ONE answer (regular against HI). That was not enough:
        // the HI hits of all additional sources were afterwards tipped into the list that also feeds the
        // SubDL HI pool — so the HI side of one engine could be filled by the other. Here, therefore,
        // there is a basket PER SOURCE, and none knows the other.
        var hiProQuelle = new Dictionary<string, List<SubtitleCandidate>>(StringComparer.Ordinal);

        // F-M504: which sources this item ACTUALLY asked, in asking order. The
        // closing line names exactly this list; a skipped source (switch off or not
        // configured) is not in it.
        var gefragteQuellen = new List<string>();

        // F-M504: the query of the main search as its own step. It is more than a search request
        // (id check with backfill, HI pool, quota paths) and therefore remains the block it was;
        // it just runs where the order places it. Return false = the search did not get
        // through (429/5xx/403): the item then ends here, as before (F-M48).
        async Task<bool> RunMainSearchAsync()
        {
            // F-M20/F-M26: the configured rate paces this search; the plugin holds no budget of
            // its own. A per-run hourly bucket sat here until 03.10.2026 and could stop the whole run
            // via `_stopRun`. It was our own invention — SubDL publishes DAILY counters only — and it
            // stopped runs the server would have allowed (735 of 2000 searches still free when it
            // fired). Enforcement belongs to SubDL: a real 429 is answered below by the
            // QuotaStopDecision path, which reads the live counters before it decides.
            // The pause stays (F-M48 fix 08.09.2026): without it the search path fired up to 100
            // requests in ~9 s, SubDL answered 429 and every result was silently discarded as
            // "no candidates".
            // F-M547: the 0.5 s pause before the search is dropped — the PacingHandler now applies it after
            // EVERY external answer, so also after the previous one. Before, it was doubled (once before
            // the search, once after the answer before it).
            // (16.09.2026, user decision): this pause is the only one before a search. An
            // extra delay sat here once and doubled it — every search waited 2× MinCallPauseSec.

            // F-M947 (operator order 09.12.2026: "But 3 sources are out" and "Very good.
            // We search something at subdl that we then cannot download"): the main search is
            // checked ONCE per run against its FETCH pot before it searches. Until here only the
            // 429 branch below asked, and that reads the SEARCH pot — an empty fetch pot with a free search
            // thus stayed invisible: measured on 09.12.2026 SubDL stood at 50/50 downloads, had
            // 1,882/2,000 searches free and was still asked (20 requests in 65 s). A hit that
            // one may not fetch is none.
            if (_abrufKontingentGelesen.Add(MainSearchKey))
            {
                var abrufTopf = await _sources.QuotaAsync(MainSearchKey, forDownload: true, ct).ConfigureAwait(false);
                if (abrufTopf.State is Sources.SourceQuotaState.Spent or Sources.SourceQuotaState.Paused)
                {
                    summary.QuotaStopped++;
                    MerkeQuelleTot(MainSearchKey, sofort: true);
                    if (abrufTopf.ResetAtUtc is { } abrufFrist)
                    {
                        ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleQuotaRecoveryFire(
                            upload: false, abrufFrist.UtcDateTime, abrufTopf.Window, MainSearchKey);
                    }

                    _logger.LogWarning(
                        "[Sub Scribe-D] {Source}: download allowance spent ({Reason}) — the search is not asked "
                        + "either, the run continues with the others (F-M947).",
                        MainSearchKey,
                        abrufTopf.Reason ?? abrufTopf.State.ToString());
                    return false;
                }
            }

            // One search per item with the server-side filters (season, episode, target
            // languages) — strict, no fallbacks (user decision 08.09.2026). The client-side
            // episode filter stays as a second safety net.
            // F-M58 (09.09.2026): a transient service_busy 429 (retryAfterSeconds) is
            // NOT the daily limit — wait the short window and retry the SAME search up
            // to 3 times before giving up. Only a real daily-limit 429 aborts the run.
            _watchdog?.Heartbeat();
            // (16.09.2026, user decision): v2 filename batch (BACKUP) REMOVED — it added a
            // filename-similarity second pass on top of the v1 search for nothing. With F-M45 hardened
            // (operator order 08.10.2026) the v1 MAIN search is an ID search, period: no title anchor,
            // no soft-mode rung. Main path is the episode-exact v1 search (GET /api/v1/subtitles by
            // imdb/tmdb + season/episode, unpack=1); no v2 search remains in the download path.
            var ergebnis = await RunV2SearchAsync(
                item, mediaPath, imdbId, tmdbId, season, isSeries ? episode : 0, missing, variantMissing, summary, ct);

            const int maxTransientRetries = 3;
            int transientAttempt = 0;
            while (ergebnis.Candidates == null && _api.TransientOverload && transientAttempt < maxTransientRetries)
            {
                // F-M152 (rev.10): NO /me diagnostic call - a service_busy 429 is
                // server overload (or Edge throttling); the run retries briefly and
                // stops with the overload fire if it persists.
                transientAttempt++;
                int waitSec = Math.Max(5, _api.TransientRetrySeconds);
                _logger.LogWarning(
                    "[Sub Scribe-D] SubDL transiently overloaded (429 service_busy) at {File} — waiting {Sec}s, retry {Attempt}/{Max}. Not the daily limit; run continues.",
                    Path.GetFileName(mediaPath), waitSec, transientAttempt, maxTransientRetries);
                await Task.Delay(TimeSpan.FromSeconds(waitSec), ct).ConfigureAwait(false);
                _watchdog?.Heartbeat();
                _api.ResetRateLimitFlag(); // clear the transient marker before the retry
                ergebnis = await RunV2SearchAsync(
                    item, mediaPath, imdbId, tmdbId, season, isSeries ? episode : 0, missing, variantMissing, summary, ct);
            }

            // F-M52: requirement marker added for traceability.
            // F-M48 fix (08.09.2026): null = search did not complete (429/5xx/403) — do NOT
            // mark the item "searched"; abort the run so this and all remaining items
            // stay due for the next run instead of being poisoned with garbage results.
            if (ergebnis.Candidates == null)
            {
                // F-M713: NOT the whole run ends here — only this source. It is no longer
                // asked for the rest of the run (MerkeQuelleTot), the others keep serving.
                if (_api.AuthBroken)
                {
                    _logger.LogError("[Sub Scribe-D] API key rejected (403) at {File} — this source is out for the rest "
                        + "of the run, the other sources keep working; check credentials (F-M713).",
                        Path.GetFileName(mediaPath));
                    MerkeQuelleTot(MainSearchKey);
                }
                else if (_api.TransientOverload)
                {
                    // F-M152 (rev.10): NO /me diagnostic call — service_busy is real
                    // server overload; the recovery fire is the short overload fire.
                    ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleOverloadFire(upload: false, DateTime.UtcNow);
                    _logger.LogWarning(
                        "[Sub Scribe-D] SubDL still overloaded (429 service_busy) after {Max} retries — stopping run at {File}; item stays due for the overload fire.",
                        maxTransientRetries, Path.GetFileName(mediaPath));
                    MerkeQuelleTot(MainSearchKey);   // F-M713
                }
                else
                {
                    // F-M238: a 429 on the search endpoint is not automatically the daily
                    // allowance — SubDL answers the same code for a short-term trip. Ask the
                    // live counters which one it is, then let the decision name the retry
                    // shape. A spent OR unreadable allowance earns the day-long fire; only a
                    // free allowance is respaced. Both day-long cases MUST schedule, or the
                    // item waits for the next regular anchor instead of the reset.
                    // F-M733: allowance via the status contract.
                    // F-M813: the source asked for is the one that searched (the main search source of this run).
                    var kontingent = await _sources.QuotaAsync(MainSearchKey, forDownload: false, ct).ConfigureAwait(false);
                    var read = kontingent.State switch
                    {
                        Sources.SourceQuotaState.Available => QuotaRead.Available,
                        Sources.SourceQuotaState.Spent => QuotaRead.Spent,
                        // F-M835: the hour is used up — the source pauses, no fire.
                        Sources.SourceQuotaState.Paused => QuotaRead.Paused,
                        _ => QuotaRead.Unreadable,
                    };
                    bool searchExhausted = read == QuotaRead.Spent;
                    bool searchUnreadable = read == QuotaRead.Unreadable;

                    // F-M835 (operator announcement 30.11.2026: "On the hourly limit ss pause/remove
                    // for the current run"): only the HOURLY budget is empty — the source drops out of the chain
                    // for this run, and NO fire is scheduled. In an hour it is
                    // back by itself; a fire belongs to the DAILY budget alone.
                    if (read == QuotaRead.Paused)
                    {
                        // F-M835 (operator announcement 30.11.2026: "on the hourly limit also a recovery fire, only just
                        // with plus 2 min to plus 5 min jitter"): the source pauses for this run, and
                        // the fire stands on the deadline of the answer — reset plus 2 to 5 minutes. The same
                        // aggregation rule applies as for the day: the latest of all deadlines wins.
                        summary.QuotaStopped++;
                        MerkeQuelleTot(MainSearchKey);
                        DateTime stundenFeuer = kontingent.ResetAtUtc?.UtcDateTime ?? DateTime.UtcNow.AddHours(1);
                        ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleRecoveryFireAt(upload: false, stundenFeuer);
                        _logger.LogWarning(
                            "[Sub Scribe-D] {Source}: hour allowance spent — source paused, one recovery fire at {Fire} UTC (F-M835).",
                            MainSearchKey, stundenFeuer.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));
                        return false;
                    }
                    // F-M960 (c) (operator correction 10.12.2026: "But that is a bug"): the same rule
                    // for the SEARCH. An unreadable answer is no answer about the allowance; it does not
                    // take the main search out of the run for the day, but costs one strike
                    // (F-M927/F-M890). Only a confirmed `Spent` enters the daily path.
                    if (searchUnreadable)
                    {
                        MerkeQuelleTot(MainSearchKey);
                        _logger.LogWarning(
                            "[Sub Scribe-D] {Source}: search allowance unreadable — strike ladder, no day stop (F-M960).",
                            MainSearchKey);
                        return false;
                    }

                    var stop = QuotaStopDecision.Decide(
                        _config.DownloadContinueAfterLimit,
                        IsArrivalRun,
                        searchExhausted,
                        unreadable: false);   // F-M960 (c): caught above

                    if (stop == QuotaStop.Respaced)
                    {
                        _api.ResetRateLimitFlag();
                        ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleOverloadFire(upload: false, DateTime.UtcNow);
                        _logger.LogWarning(
                            "[Sub Scribe-D] 429 at {File} is a short-term rate limit — search allowance still has {Remaining}/{Limit} left; "
                            + "run respaced by JobSpacingMinutes, item stays due (F-M238).",
                            Path.GetFileName(mediaPath), _api.Quota?.SearchRemaining, _api.Quota?.SearchLimit);
                    }
                    else if (stop == QuotaStop.NextDayFire)
                    {
                        // Count the stop, or the dispatcher cannot tell it from an "ok" cycle: it would
                        // paint the download light GREEN and mark every item this run never worked as
                        // Done, removing it from the queue. `QuotaStopped` is the only flag the
                        // dispatcher reads (ScribeEventDispatcher.CleanupDirectionQueue).
                        summary.QuotaStopped++;
                        MerkeQuelleTot(MainSearchKey);   // F-M713: only the main search drops out
                        // Day-long: anchor on the server's reset (or the fail-safe midnight),
                        // exactly like the download-429 path. Without this the search path
                        // stopped without scheduling anything and nothing retried until the
                        // next regular anchor.
                        var anchor = _api.RateLimitResetUtc ?? NextMidnightUtc();
                        ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleRecoveryFire(upload: false, anchor.ToUniversalTime());
                        _logger.LogWarning(
                            "[Sub Scribe-D] Search allowance spent ({Reason}) — run stopped at {File}; one recovery fire after the reset at {Reset} local (F-M238).",
                            searchExhausted ? "counter says spent" : "allowance unreadable, treated as spent",
                            Path.GetFileName(mediaPath),
                            TimeZoneInfo.ConvertTimeFromUtc(anchor, TimeZoneInfo.Local).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        // A spent allowance with a clean stop and no fire — still a quota stop (the work
                        // did not happen), so the counter and the queue guard apply.
                        summary.QuotaStopped++;
                        MerkeQuelleTot(MainSearchKey);   // F-M713: only the main search drops out
                        _logger.LogWarning(
                            "[Sub Scribe-D] Search allowance spent — this source is out at {File}; no recovery fire (continue-after-limit is off or arrival run) (F-M238).",
                            Path.GetFileName(mediaPath));
                    }
                }

                return false;
            }

            candidates = ergebnis.Candidates;
            // F-M664: the HI pool of the main search is the basket of THIS engine — it is not shared with
            // that of an additional source.
            hiProQuelle[MainSearchKey] = ergebnis.HiCandidates;
            usedBackup = ergebnis.UsedFilenameFallback;
            thresholdPassCount = ergebnis.ThresholdPassCount;

            return true;
        }

        // The asking order itself: one source after the other, each exactly once. If
        // tvsubtitles stands in front, tvst is asked FIRST for all missing languages and THEN the
        // SubDL search is run; if SubDL stands in front, it is the other way round. In both cases
        // the same loop runs — the order is data, not a special case in the code.
        // F-M521: what the address answered, one short statement per source. It goes into the
        // condensed line, so that "asked: tvsubtitles" no longer has to be claimed: there one finds
        // the status of the site and the number of hits.
        var antworten = new Dictionary<string, string>(StringComparer.Ordinal);

        // F-M591: which sources did not answer at all in THIS item.
        var ohneAntwort = new List<string>();
        _quellenOhneAntwortInDiesemItem = 0;

        // F-M829: which scheduled source was not even asked in this item because it had already
        // failed in the run. That too is no answer — and thus no verdict that may be
        // stamped.
        int uebersprungeneQuellen = 0;
        var kuerzlichGefragt = new List<string>();   // F-M949: this source has already seen the entry

        // F-M953 (operator order 10.12.2026): the rate limit applies to the ENTRY, not to
        // each call. The clock runs from the first engine, the pause after the individual call is
        // suspended for the duration of the loop — the payment happens once below, and only the difference.
        long taktStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        using IDisposable taktAussetzung = Api.ExternalApiPacer.SuspendForSweep();

        foreach (var engine in quellenReihenfolge)
        {
            ct.ThrowIfCancellationRequested();

            // F-M769: what this source IS and can do stands in its capabilities — the flow asks
            // them instead of comparing the provider with a constant.
            Sources.SourceCapabilities caps = engine.Capabilities;
            string key = caps.Key;
            Configuration.SubtitleProvider quelle = Api.Endpoints.Provenance.Provider(key) ?? default;

            // F-M592: a source that has already stayed silent in this run is not asked
            // again — otherwise the timeout costs 90 s per item with no prospect of an answer.
            if (_quellenTot.Contains(key))
            {
                uebersprungeneQuellen++;   // F-M829: not asked is not "nothing found"
                continue;
            }

            // F-M890: a source in its forced pause is not asked. Unlike F-M592
            // it does not drop out of the run — as soon as the pause is over it is
            // available for the question again. What was processed without it in the meantime stays open and
            // comes up again in the next run.
            if (IstInZwangspause(key))
            {
                uebersprungeneQuellen++;   // F-M890: not asked is not "nothing found"
                continue;
            }

            // F-M949 (operator order 09.12.2026: "Maybe one can skip the sources searched that
            // were successful within the refetch deadline"): a source that has already asked for this
            // entry within the deadline is not asked again. It counts as
            // DONE, not as failed — only thus can the stamp land when in this run
            // another source is missing. Without this memo every follow-up asks the same sources
            // again, and the weekly interval never comes about.
            // F-M950: ONE rule for both sides — `IsSourceDue` computes with `NextAskGap` and the
            // tolerance from F-M949, exactly like the gate above. Two computations for the same question otherwise
            // drift apart (finding 09.12.2026).
            if (!_searchTracker.IsSourceDue(item.Id.ToString(), refetchGap, key, targets))
            {
                kuerzlichGefragt.Add(key);
                LogUtil.PerItem(
                    _config.LogMode,
                    _logger,
                    "[Sub Scribe-D] {File} — {Source} skipped: searched this item within the refetch window (F-M949)",
                    Path.GetFileName(mediaPath),
                    caps.DisplayName);
                continue;
            }

            if (caps.IsMainSearch)
            {
                // F-M497: a source without what its path needs does not compete — it is
                // then also not in the list of sources asked.
                if (!caps.ReadyForDownload)
                {
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe-D] {File} — SubDL skipped — not configured (required for SubDL only)",
                        Path.GetFileName(mediaPath));
                    continue;
                }

                bool hauptsucheLief;
                try
                {
                    hauptsucheLief = await RunMainSearchAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // F-M591: the same rule for the main search — if IT runs into the timeout, the
                    // next source is asked instead of ending the run.
                    _logger.LogWarning(
                        "[{Source}-D] {File} — no answer from the main search (client timeout) — asking the other sources (F-M591).",
                        Api.Endpoints.Provenance.Name(quelle), Path.GetFileName(mediaPath));
                    _letzteFrageOhneAntwort = true;
                    _quellenOhneAntwortInDiesemItem++;
                    await MerkeNichtantwortAsync(key, ct, summary).ConfigureAwait(false); // F-M941
                    continue;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }

                if (!hauptsucheLief)
                {
                    // F-M713: the main search has failed — the item continues with the remaining
                    // sources (they are asked later in this loop). Before, the whole run ended
                    // here; that also stopped entries that tvst or mst
                    // could have served.
                    continue;
                }

                _letzteFrageOhneAntwort = false;
                gefragteQuellen.Add(key);
                _searchTracker.MarkSourceAsked(item.Id.ToString(), key, targets);   // F-M949

                // F-M866: the main search also says what it heard. Before, its name stood NAKED in
                // the list, and "no status readable" could not be told apart from "did not answer"
                // — an empty answer looked like a system fault. What is counted is the
                // regular basket; the HI side of this source has its own.
                antworten[key] = Api.SiteTrace.Answer(caps.Diagnostics?.LastStatus ?? 0, candidates.Count);
                continue;
            }

            // F-M504: an additional source is asked for ALL missing languages — exactly once per
            // language — before the next source takes its turn. Without a missing language there is
            // nothing to ask; then it is also not in the list of sources asked.
            // F-M873: "nothing to ask" now applies only to the regular side. If the variant is missing,
            // there is very well something to ask this source — otherwise the whole ladder drops out and
            // the HI search becomes a matter of the main search again.
            bool nurVarianten = false;
            if (missing.Count == 0)
            {
                if (!_config.DownloadHearingImpaired || variantMissing.Count == 0)
                {
                    continue;
                }

                nurVarianten = true;
            }

            // F-M847 (operator correction 30.11.2026: "Didn't we say that on a download quota the
            // respective engine no longer searches either, with a special case for subsource?"): F-M829 applies
            // to EVERY source, not only to the main search. If the FETCH allowance of this source is
            // used up or it is paused, it is not searched at all — a candidate that one
            // may not fetch is none. Measured on 30.11.2026 on prod: opensubtitles.com stood at
            // 20/20 fetches and was still asked 40 times, 39 items, 12 errors, 0 hits.
            // The special case of the fifth source lies in its OWN statement: it keeps no
            // fetch allowance but rates per window, and its answer reports Spent/Paused already from
            // the daily/hourly window (F-M830, F-M835). Nothing source-specific is checked here.
            if (_abrufKontingentGelesen.Add(key))
            {
                var abrufKontingent = await _sources.QuotaAsync(key, forDownload: true, ct).ConfigureAwait(false);
                if (abrufKontingent.State is Sources.SourceQuotaState.Spent or Sources.SourceQuotaState.Paused)
                {
                    // F-M941: "no longer asked" is an exclusion, not a strike. Until 12.4.2.58 the
                    // strike version stood here — since the ladder from F-M927 (three strikes), the source thus stayed
                    // in the run although the line said "source not asked this run": measured on 09.12.2026
                    // opensubtitles.com was asked again at 11:18 after this line (timeout, strike 2).
                    MerkeQuelleTot(key, sofort: true);
                    summary.QuotaStopped++;

                    // F-M835 (operator announcement 01.12.2026: "daily quota exceeded: recovery fire plus 30min
                    // plus 300 min or later if already one scheduled"): if the statement names a deadline, it becomes
                    // the fire. The DAILY budget of the fifth source carries one (next UTC midnight
                    // plus 30..300 min), the HOURLY budget no longer ("no recovery fire"). The collection point
                    // keeps the later of the two fires — "or later if already one scheduled".
                    if (abrufKontingent.ResetAtUtc is { } ablaufFrist)
                    {
                        // F-M874 (operator order 01.12.2026: "Yes, nevertheless apply the
                        // recovery fire plus 30... 300 minutes to all daily limits. All 3 os, ss, subdl"): the
                        // diced extra applies to EVERY daily limit, not only to subsource. The path
                        // via ScheduleRecoveryFire dices it (30..300 min, crypto RNG) and places it
                        // on the source's deadline; ScheduleRecoveryFireAt does NOT set it.
                        // Exception: subsource already carries the extra in its own deadline (DayFireAt =
                        // next UTC midnight + 30..300) — there it would otherwise be added twice.
                        // F-M880 (operator order 02.12.2026: "please choose the jitter for ss sufficiently at 15 to 45
                        // minutes. Jitter for os and subdl stays at 30..300 minutes"): the fifth
                        // source dices its own window, the others stay at 30..300. Both paths
                        // now dice — F-M879 removed the extra from the bar, so it must not
                        // be missing here any more (before, the deadline of the fifth source already carried it).
                        // F-M898: the WINDOW of the statement decides the extra — "hour" gets
                        // 5..15 min (empty hour), "day" at the fifth source 15..45 min (F-M880),
                        // everything else the general 30..300 min (F-M874).
                        // F-M902: the same routing as in the search — the window of the statement
                        // decides the pot (hour = own fire, day = vote without jitter,
                        // afterwards one dice throw of 30..240 minutes).
                        ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleQuotaRecoveryFire(
                            upload: false,
                            ablaufFrist.UtcDateTime,
                            abrufKontingent.Window,
                            key);
                    }
                    _logger.LogWarning(
                        "[Sub Scribe-D] {File} — {Source}: download allowance spent ({Reason}) — source not asked this run (F-M847).",
                        Path.GetFileName(mediaPath), Api.Endpoints.Provenance.Name(quelle),
                        abrufKontingent.Reason ?? abrufKontingent.State.ToString());
                    continue;
                }
            }

            // F-M873 (operator order 01.12.2026: "The ladder should also run for hi"):
            // the variants are missing just like a regular language, so the ladder runs
            // for them as well — one pass per source and per variant language with `hearingImpaired: true`.
            // Before, `variantMissing` went exclusively to the main search; tvst and subsource were
            // not asked at all for a title that was only missing the HI version.
            var frageListe = new List<(string Lang, bool Variante)>();
            if (!nurVarianten)
            {
                foreach (string l in missing) { frageListe.Add((l, false)); }
            }
            if (_config.DownloadHearingImpaired)
            {
                foreach (string l in variantMissing) { frageListe.Add((l, true)); }
            }

            // F-M1188 (operator: "Das sollte längst so sein"): the languages of one side go out in ONE
            // request per source. The API takes a comma separated list and states the price plainly —
            // "A search costs 1 request per source", independent of how many languages it names. The
            // loop before asked once per language, so the second language paid the full price for the
            // same answer. What still runs per side is only the HI pass, because subdl keeps `hi` in its
            // key (F-M996) and the other sources answer both sides with `hi` left out (F-M1122).
            foreach (bool variante in new[] { false, true })
            {
                var sprachen = frageListe
                    .Where(f => f.Variante == variante)
                    .Select(f => f.Lang)
                    .Where(l => !string.IsNullOrWhiteSpace(l))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (sprachen.Count == 0)
                {
                    continue;
                }

                ct.ThrowIfCancellationRequested();
                foreach (string s in sprachen)
                {
                    gefragtSprachen.Add(s + (variante ? " (HI)" : string.Empty)); // F-M1185
                }

                _letzteFrageOhneAntwort = false;

                // F-M664: the HI basket of THIS source. It lives as long as the item, because one
                // engine delivers several languages — and it is the only one that this source fills.
                if (!hiProQuelle.TryGetValue(key, out var hiKorb))
                {
                    hiKorb = new List<SubtitleCandidate>();
                    hiProQuelle[key] = hiKorb;
                }

                // F-M663/F-M664: the method returns only the regular side; what it recognises as HI
                // lands in `hiKorb` — the HI pool of THIS engine, not in this list and
                // not in the basket of another source. The step order inside tvst (ZIP →
                // single entry → HI) is decided by the endpoint; here it arrives finished.
                var antwort = await ForeignCandidatesAsync(engine, title, imdbId, isSeries, season, episode, sprachen, tmdbId, mediaPath, mediaHash, hiKorb, variante, ct).ConfigureAwait(false);

                if (_letzteFrageOhneAntwort && !ohneAntwort.Contains(key))
                {
                    ohneAntwort.Add(key);
                }

                // F-M1188: the answer of one request carries several languages — every candidate is
                // filed under the language it names. A candidate that names none of the requested
                // languages stays out of the baskets; it would otherwise be weighed for a language
                // nobody asked for.
                foreach (SubtitleCandidate cand in antwort)
                {
                    string sprache = sprachen.FirstOrDefault(s => string.Equals(s, cand.Language, StringComparison.OrdinalIgnoreCase))
                        ?? (sprachen.Count == 1 ? sprachen[0] : null);
                    if (sprache is null)
                    {
                        continue;
                    }

                    if (!fremdProSprache.TryGetValue(sprache, out var bisher))
                    {
                        bisher = new List<SubtitleCandidate>();
                        fremdProSprache[sprache] = bisher;
                    }

                    bisher.Add(cand);
                }
            }

            // F-M521: the status of the LAST request that source made, plus the hits it produced.
            // Per source the client that really ran it; a source without its own client in
            // this run (the fourth) reports 0 = "no status to read" instead of another's number.
            // F-M769: the status comes from the source's self-report, not from a comparison
            // with its name. If it keeps none, it reports 0 = "no status to read".
            int status = caps.Diagnostics?.LastStatus ?? 0;
            int trefferZahl = fremdProSprache.Values.Sum(liste => liste.Count(c => c.Provider == quelle));
            antworten[key] = Api.SiteTrace.Answer(status, trefferZahl);

            gefragteQuellen.Add(key);
            _searchTracker.MarkSourceAsked(item.Id.ToString(), key, targets);   // F-M949
        }

        // F-M953: the loop is over — whatever rate limit is still open is waited for ONCE
        // here. If the entry was slower than the pause anyway (page fetch, network), there is nothing
        // to do: "engine 6 ends minus engine 1 starts" already covers the limit.
        await RateLimitFuerEintragAsync(item, taktStartTicks, ct).ConfigureAwait(false);
        taktAussetzung.Dispose();

        // F-M663/F-M664: the HI hits stay in their baskets. They depend on the same condition as
        // the SubDL HI pool: without `DownloadHearingImpaired` there is no HI side to fill, so
        // nothing is read either (and the case "HI version as main track" does not arise, as with SubDL).
        // NOTHING is MIXED: until F-M663 every foreign list was tipped in here into `hiCandidates`, the pot of the
        // main search. The collection is now read PER LANGUAGE via `HiPoolForLanguage`, engine for
        // engine in asking order (below in the language loop) — every engine fills only its own side.
        if (!_config.DownloadHearingImpaired)
        {
            hiProQuelle.Clear();
        }

        // F-M591: if NONE of the sources asked answered, that is an outage of the sites and no
        // verdict about the movie. Only three items in a row end the run — otherwise it would
        // run for hours against dead sites.
        if (gefragteQuellen.Count > 0 && ohneAntwort.Count >= gefragteQuellen.Count)
        {
            _quellenAusfaelleInFolge++;
            if (_quellenAusfaelleInFolge >= 3)
            {
                _stopRunNoSources = true;
                _logger.LogWarning(
                    "[Sub Scribe-D] no source answered for {N} item(s) in a row — stopping the run early; nothing was searched, the items stay due for the next run (F-M591).",
                    _quellenAusfaelleInFolge);
            }
        }
        else if (gefragteQuellen.Count > 0)
        {
            _quellenAusfaelleInFolge = 0;
        }

        // F-M47: search performed (success OR no-candidates) — start the per-item
        // refetch clock. Items with missing languages get re-searched after the
        // configured interval; new arrivals pass immediately. 5xx errors don't count
        // as a search (fail-open empty result above, but the refetch clock stays off).
        //
        // F-M22 (defect fixed 02.10.2026): NOT in a dry run. The stamp is a stored verdict
        // about this item, and a dry run may write none — "what a dry run leaves behind must
        // not change what a later run finds". Without this guard the clock ran anyway, so a
        // dry run made every item it reported read as `not due` for the whole refetch
        // interval: the very run meant to answer "what WOULD happen" silently suppressed the
        // next real one. Unlike the old download mark there is no invalidation pass to undo
        // a wrong stamp — the pipeline trusts it — so this one did not self-heal.
        // F-M504 (user correction 15.11.2026): the interval belongs to the MAIN SEARCH. If it did not run in this
        // run (its switch off or not configured), it is also not stamped as "asked"
        // — otherwise a tvst-only run would push the next SubDL search out by the whole
        // interval, although SubDL was not asked at all.
        // F-M829: the same principle for the interval itself — half a run is no stamp. If in
        // this item a scheduled source failed (no answer or already taken out of the run
        // before), nothing is stamped at all: the item stays due and is asked again in the next run,
        // instead of counting as "asked" for the whole interval. The sources with which it was
        // stamped go into the stamp (Entities.LastSearchSources), so that a
        // changed source state later lifts the interval by itself.
        // F-M951 (operator decision 09.12.2026: "Do we still need the collector sheet?" — "Yes", it
        // is to go): there is no collector sheet any more. What was asked stands in the source sheets
        // (F-M949/F-M951), and those also decide the due date. Only one thing remains here: if something came,
        // the empty memo falls, so that the next question does not wait for the long interval.
        if (!_config.DownloadDryRun && gefragteQuellen.Count > 0)
        {
            _searchTracker.MarkFound(item.Id.ToString(), targets);
            if (ohneAntwort.Count > 0 || uebersprungeneQuellen > 0 || kuerzlichGefragt.Count > 0)
            {
                LogUtil.PerItem(
                    _config.LogMode,
                    _logger,
                    "[Sub Scribe-D] {File} — asked {Asked} source(s); {Missing} not part of this run, "
                    + "{Recent} already searched within the window (F-M951)",
                    Path.GetFileName(mediaPath),
                    gefragteQuellen.Count,
                    ohneAntwort.Count + uebersprungeneQuellen,
                    kuerzlichGefragt.Count);
            }
        }

        // ID sanity check + fallback — compare the searched id with the
        // film header SubDL returned (results[0]) and backfill the missing one.
        // The per-candidate ids are stamped by the client (StampFilmIds).
        // F-M93d-fix (live evidence Moon.2009): only the ID actually SENT to the
        // API decides a mismatch — SubDL search filters server-side on that one
        // id, so its own secondary-id mapping (e.g. a different tmdb_id for the
        // same imdb) is irrelevant and must NOT drop correct candidates.
        string? resolvedImdb = imdbId;
        string? resolvedTmdb = tmdbId;
        if (candidates.Count > 0)
        {
            string? returnedImdb = candidates[0].ImdbId;
            string? returnedTmdb = candidates[0].TmdbId;
            summary.IdChecks++;

            bool searchedByImdb = !string.IsNullOrWhiteSpace(imdbId);
            bool searchedByTmdb = !searchedByImdb && !string.IsNullOrWhiteSpace(tmdbId);

            bool mismatch =
                (searchedByImdb && !string.IsNullOrWhiteSpace(returnedImdb) &&
                 !string.Equals(imdbId!.Trim(), returnedImdb.Trim(), StringComparison.OrdinalIgnoreCase)) ||
                (searchedByTmdb && !string.IsNullOrWhiteSpace(returnedTmdb) &&
                 !string.Equals(tmdbId!.Trim(), returnedTmdb.Trim(), StringComparison.OrdinalIgnoreCase));

            if (mismatch)
            {
                summary.IdMismatches++;
                _logger.LogWarning(
                    "[Sub Scribe-D] ID mismatch {File} — searched imdb={SImdb}/tmdb={STmdb}, SubDL returned imdb={RImdb}/tmdb={RTmdb}; dropping all {N} candidates for this item",
                    Path.GetFileName(mediaPath), imdbId ?? "—", tmdbId ?? "—", returnedImdb ?? "—", returnedTmdb ?? "—", candidates.Count);
                summary.NotAvailable += missing.Count;
                return;
            }

            // Fallback: backfill ids we didn't have from the film header.
            if (string.IsNullOrWhiteSpace(resolvedImdb) && !string.IsNullOrWhiteSpace(returnedImdb))
            {
                resolvedImdb = returnedImdb;
                summary.IdBackfilledFromApi++;
                LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe-D] ID backfill {File} — imdb={Imdb} from SubDL results[0] (searched by tmdb={Tmdb})",
                    Path.GetFileName(mediaPath), returnedImdb, tmdbId);
            }

            if (string.IsNullOrWhiteSpace(resolvedTmdb) && !string.IsNullOrWhiteSpace(returnedTmdb))
            {
                resolvedTmdb = returnedTmdb;
                summary.IdBackfilledFromApi++;
                LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe-D] ID backfill {File} — tmdb={Tmdb} from SubDL results[0] (searched by imdb={Imdb})",
                    Path.GetFileName(mediaPath), returnedTmdb, imdbId);
            }

            if (!string.IsNullOrWhiteSpace(resolvedImdb))
            {
                summary.IdImdbOk++;
            }

            if (!string.IsNullOrWhiteSpace(resolvedTmdb))
            {
                summary.IdTmdbOk++;
            }
        }

        // F-M449: machine-translated uploads leave the pool HERE — on the search result, before the
        // ranking picks a best candidate and before any download unit is spent. The switch that
        // allows them back is `Allow AI translated subs` (off by default). HI candidates come from
        // the same account and are filtered with the same rule, so an item cannot get its SDH
        // variant from a source its regular variant was denied.
        if (!_config.AllowAiTranslatedSubs)
        {
            int droppedAi = AiTranslatedSubs.Remove(candidates);
            // F-M664: every engine basket is filtered individually — the rule applies per candidate, not per pot.
            foreach (var hiKorb in hiProQuelle.Values)
            {
                droppedAi += AiTranslatedSubs.Remove(hiKorb);
            }
            if (droppedAi > 0)
            {
                summary.AiUploaderFiltered += droppedAi;
                LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe-D] {File} — {N} candidate(s) from the AI translation account dropped (switch »Allow AI translated subs (SUBDL AI)« off)", Path.GetFileName(mediaPath), droppedAi);
            }
        }

        // F-M504: the answers of BOTH sources are available since the loop above — `candidates` from
        // the main search, `fremdProSprache` from every additional source (once per source and language,
        // asked in the configured order). Nothing is fetched here any more and nothing is
        // decided: the language loop below only reads what is already there.

        // Only when ALL sources asked have nothing does the item count as "no candidates"
        // (F-M504).
        if (candidates.Count == 0 && !fremdProSprache.Values.Any(liste => liste.Count > 0))
        {
            summary.NotAvailable += missing.Count;
            summary.SkippedNoCandidates++;
            // F-M183: LogUtil.PerItem gates on Verbose internally, so the run-end
            // Aggregate below is what makes this visible at Normal level (keeps
            // per-item lines out of Normal — 400 items must not mean 400 lines).
            // F-M504: the line names the sources that were ACTUALLY asked. "no candidates on
            // SubDL" claimed a search in which tvsubtitles did not take part at all — and if it
            // was asked, "only SubDL was empty" is the wrong statement.
            LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe-D] {File} — no candidates for [{Langs}] — asked: {Sources}",
                Path.GetFileName(mediaPath),
                gefragtSprachen.Count == 0 ? "none" : string.Join(", ", gefragtSprachen), // F-M1185
                gefragteQuellen.Count == 0
                    ? "none"
                    : string.Join(", ", gefragteQuellen.Select(q =>
                        (_sources.Capabilities(q)?.Short ?? q)
                        + (antworten.TryGetValue(q, out var a) ? " (" + a + ")" : string.Empty))));

            // F-M959 (operator clarification 10.12.2026: "We no longer have any long stamp"):
            // the long stamp from F-M661 stood here — an empty answer took the whole entry out of
            // circulation for seven intervals (up to 30 days). Since F-M950 the source sheets decide
            // when it is asked again; a stamp over the whole entry would have overwritten that decision.
            // An empty basket is therefore only a statement in the log.
            return;
        }

        // F-M504: the rank of a source in the asking order — 0 means "asked first". It is the
        // leading step of the ranking further below. With two sources that is the same statement as
        // before (tvsubtitles-first ⇔ tvst before SubDL), with three sources it stays correct without rework.
        // F-M769: the rank is a rank of the SOURCE (key), not a comparison with a name.
        var quellenRang = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < quellenReihenfolge.Count; i++)
        {
            quellenRang[quellenReihenfolge[i].Capabilities.Key] = i;
        }

        string orderText = quellenReihenfolge.Count == 0
            ? "none"
            : string.Join(", ", quellenReihenfolge.Select(e => e.Capabilities.Short));

        // F-M769: the address that the family of this media type occupies — from the registry, not from
        // a fixed site name. It stands only as a label of the line.
        string seitenLabel = _sources.Engines
            .FirstOrDefault(e => e.Capabilities.Seat != e.Capabilities.Key && e.Capabilities.Serves(isSeries))
            ?.Capabilities.Key ?? "family";

        string videoBase = Path.GetFileNameWithoutExtension(mediaPath);
        double? videoFps = GetVideoFps(item);
        foreach (string lang in missing)
        {
            ct.ThrowIfCancellationRequested();
            // F-M912: a version whose name marks it as an audio description ("Sound Description",
            // "Audio Description", "Hörfilmfassung", "AD") describes noises over an
            // embedded hearing version — it is no dialogue and is neither fetched nor synchronised.
            var langCands = candidates
                .Where(c => c.Language == lang)
                .Where(c => !Qa.AudioTrackChoice.IsSoundDescriptionRelease(c.ReleaseName))
                .ToList();

            // F-M664 (operator order 21.11.2026: "Every engine works for itself"): the HI side
            // of THIS language, engine for engine in the order in which it was asked. No basket
            // knows another — whoever was asked first also stands first on the HI side, and
            // an engine without its own HI hits brings no foreign ones along.
            var hiCandidates = HiPoolForLanguage(quellenReihenfolge, hiProQuelle, lang);

            // F-M485: before a language counts as "not available", the additional sources get their
            // chance — but only when their switch is on. The hits then run through
            // the same ranking, the same gates, the same fit and the same store as a
            // SubDL hit; they merely come from elsewhere.
            // F-M491: the order from the GUI decides who is asked FIRST.
            // F-M494 (measurement 15.11.2026): F-M491 let the source asked first REPLACE the other
            // (the tvst list took the place of the SubDL list). With tvsubtitles-first
            // that means: 27 episodes, each with exactly one tvst hit, not a single SubDL line in the
            // log — and because a tvst version without provable correction ends the search for that
            // language, SubDL never got its turn (6 significant, 19 kept as original, 1
            // rejected). Now ALL endpoints are asked in the configured order, and
            // their lists are MERGED: every source gets its own attempt, even
            // when the first one delivered hits. Who runs first is decided by the leading step
            // of this ranking — no source is lost here.
            //
            // F-M494, second part (operator order 15.11.2026: "Before the start of the respective endpoint
            // check whether it is enabled via toggle"): the start of every endpoint asks the
            // switch via SourceAllowed, not via the toggle directly — the same check stands
            // before every fetch of a candidate.
            //
            // F-M504: the hits were fetched ABOVE — once per source and language, BEFORE the exit
            // on an empty main answer. Here the answer is only READ, not fetched again:
            // `fremdProSprache` is the only access to it, and there is no second call that
            // could bypass it (no double fetch, for EVERY source).
            if (fremdProSprache.TryGetValue(lang, out var fremd) && fremd.Count > 0)
            {
                // Append instead of replace (F-M494). The rest of the run (ranking, gates, fit,
                // store) stays the same — the hits merely come from elsewhere.
                candidates.AddRange(fremd);
                langCands = candidates.Where(c => c.Language == lang).ToList();
            }

            if (gefragteQuellen.Any(key => key != MainSearchKey))
            {
                // One number PER source asked in ONE line: a source that delivered nothing
                // is thus visible in the log and no longer merely absent (F-M494). The line runs
                // over the list of sources and not over two fixed names (F-M504) — a third
                // source stands here without rework. The condition asks whether, apart from the main search,
                // any source ran along at all; without it the line would be a self-statement.
                string zaehlung = string.Join(", ", quellenReihenfolge.Select(engine =>
                    langCands.Count(c => Api.Endpoints.Provenance.Name(c.Provider) == engine.Capabilities.Key)
                        .ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + " " + engine.Capabilities.Short + " candidate(s)"
                    + (antworten.TryGetValue(engine.Capabilities.Key, out var a) ? " (" + a + ")" : string.Empty)));
                // F-M510 (measurement 15.11.2026, first movie run on jf-test): here the label of the
                // SERIES site stood fixed in the text, although the address asked was moviesubtitles.org. It
                // now names the address that was ACTUALLY asked: seitenLabel (the seat of the family,
                // which the registry keeps for this media type)
                // is the one place where the media type selects a site (series → tvsubtitles,
                // movie → moviesubtitles). The statement of the line stays unchanged — candidates PER
                // source asked and the asking order; the count continues to run over the list
                // of sources, not over a fixed name.
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[{Src}-D] {File} [{Lang}] — {Counts}, order {Order}",
                    seitenLabel,
                    Path.GetFileName(mediaPath), lang, zaehlung, orderText);
            }

            if (langCands.Count == 0)
            {
                summary.NotAvailable++;
                ReportOutcome(item, ItemOutcome.NotAvailable);
                LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe-D] {File} [{Lang}] — not available", Path.GetFileName(mediaPath), lang);

                closedLangs.Add(lang); // F-M88c: definitively not available = terminal
                continue;
            }

            // F-M44: weighted release score, best candidate first.
            // F-M241: the pool is ALREADY the regular side (the search ran with hi=0), so no
            // HI filtering happens here any more. The old filter had to strip HI out of a mixed
            // response, which meant the regular ranking silently depended on how many HI releases
            // SubDL happened to return.
            // F-M384 (measured 01.11.2026): one archive fetch serves every episode of the pack, so a
            // pack candidate beats an equally good single — and a pack whose archive is ALREADY
            // cached beats both, because it costs no download unit at all. The preference is a sort
            // key in front of the text score, not a change to it: a pack only wins when it carries
            // this episode (CandidateRank returns 0 otherwise), and the text similarity still
            // decides between two packs.
            var ranked = langCands
                .Select(c => (Cand: c, Score: Score(c, videoBase), Pack: CandidateRank(c, season, episode)))
                // F-M494: the leading step is the SOURCE, and indeed in the configured
                // order. Every hit of the source asked first thus stands before every
                // hit of the next one, even if its text score is higher — the further source
                // is asked, but it does not displace the first. Within a source the
                // ranking is unchanged (pack before text score).
                // F-M504: "asked first" is a RANK in the asking order, not a comparison with
                // a particular source — with three sources the same line sorts them correctly.
                .OrderBy(x => QuellenRang(quellenRang, Api.Endpoints.Provenance.Name(x.Cand.Provider)))
                .ThenByDescending(x => x.Pack)
                .ThenByDescending(x => x.Score)
                .ToList();

            // Skip candidates already QA-rejected in earlier runs —
            // the next run walks ONLY fresh candidates (user decision 11.09.2026:
            // "remember the 3 unsuitable ones and try 3 different ones next run").
            // F-M893: separated by source — an id without its source is no statement.
            var qaKnownRejected = _qaFails.GetSkippedBySource(item.Id.ToString(), lang);
            if (qaKnownRejected.Count > 0)
            {
                // Match by stable per-upload id (exact upload, not release family);
                // candidates without a parsable id stay eligible.
                int beforeMemoryFilter = ranked.Count;
                // F-M893: what is compared is (source, id). Checking only the number let a tvst- or
                // subsource number booked as "subdl" block a real SubDL candidate with
                // the same number — the number ranges of the sources overlap.
                ranked = ranked.Where(x =>
                {
                    if (string.IsNullOrEmpty(x.Cand.SubdlId))
                    {
                        return true;
                    }

                    return !qaKnownRejected.TryGetValue(
                               Api.Endpoints.Provenance.Name(x.Cand.Provider), out HashSet<string>? verbraucht)
                           || !verbraucht.Contains(x.Cand.SubdlId);
                }).ToList();

                // F-M255: the memory filter dropped candidates without a word. Name what it took
                // out, so a shrinking candidate list is never read as a thin search result.
                if (beforeMemoryFilter > ranked.Count)
                {
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe-D] {File} [{Lang}] — {N} candidate(s) skipped before the walk: QA-rejected in an earlier run ({Ids})",
                        Path.GetFileName(mediaPath), lang, beforeMemoryFilter - ranked.Count,
                        string.Join(",", qaKnownRejected.SelectMany(
                            kv => kv.Value.Select(id => kv.Key + ":" + id))));

                    // F-M450: the safety net. These candidates were refused in an earlier run and are
                    // refused here without another fetch. Since 349 a defect is filed in the run that
                    // observed it, so this path normally finds nothing to do — it stays for the rows
                    // that were remembered while the switch was off.
                    if (Sources.SourceSwitches.ReportsBroken(MainSearchSource, _config))
                    {
                        foreach (var row in _qaFails.GetRows(item.Id.ToString(), lang))
                        {
                            if (!Sources.SourceSwitches.ReportsBroken(row.Source, _config)
                                || row.ReportedAt != null
                                || string.IsNullOrWhiteSpace(row.NId)
                                || string.Equals(row.Kind, "qa", StringComparison.Ordinal)
                                || !qaKnownRejected.TryGetValue(row.Source ?? string.Empty, out HashSet<string>? verbrauchtIds)
                                || !verbrauchtIds.Contains(row.SourceId))
                            {
                                continue;
                            }

                            QueueReport(row);
                        }
                    }
                }
            }

            // F-M46 + F-M43 Stufe 1: try candidates in score order until one passes all checks
            bool savedAny = false;
            int attempts = 0;

            // Releases tried and QA-rejected in this run — recorded at run end,
            // so the next run walks fresh candidates only.
            var qaRejectedReleases = new List<string>();
            // F-M450: what a report would say about each of them — kept as the gate saw it.
            var qaRejectedFacts = new Dictionary<string, ReportFacts>();
            // F-M893: for every id the source it came from. The run asks several sources;
            // the list above carries only numbers, and those do not reveal the source.
            var qaRejectedSources = new Dictionary<string, string>(StringComparer.Ordinal);
            int savedCount = 0;
            // F-M317 (operator order 08.10.2026): corrected and unprocessed files take their
            // numbers from OPPOSITE ENDS of the range, so they need counters of their own. One
            // shared counter would let an unprocessed file consume slot 01 and push a corrected
            // file to 02 — the operator's rule is that a corrected file starts at 01.
            int correctedSlotCount = 0;
            int hiCorrectedSlotCount = 0;
            // F-M318/F-M331 (operator order 08.10.2026): ONE number bounds this walk — the configured
            // "Auto-Sync attempts and max. download/search limit". It is the same setting that decides
            // how many candidates per language the SEARCH fetches (DownloadBudget), because the two
            // were always the same intent: how many candidates the Auto-Sync may pull before it gives
            // up on this language.
            //
            // The former second cap is GONE. It counted every attempt — gate rejections included — and
            // was checked FIRST, so at equal values it always fired before the limit below: measured by
            // replaying the loop, at 3/3 the cap stopped the walk in EVERY ordering and the limit could
            // never trigger. It won only when raised above it, which was the keep-best raise that went
            // with F-M319.
            int walkLimit = Math.Max(0, _config.DownloadQaRetryLimit);

            // F-M318 (operator order 08.10.2026): the Auto-Sync's refusal does NOT end the walk — the
            // operator asked for the download to REPEAT until a candidate's correction proves itself
            // against the audio, bounded by the ONE correction-attempts setting (walkLimit above):
            //
            //   refusalsThisRun — candidates pulled and handed to the Auto-Sync, which could not prove
            //                     a correction. Each one is KEPT, so this is also the number of
            //                     unprocessed files written. Only FITS are counted: a gate rejection
            //                     (language, structure, min-cues, runtime, FPS) is a verdict on the
            //                     candidate, not a pull the Auto-Sync worked on — the walk moves on
            //                     (F-M320).
            // F-M476 (operator finding 16.11.2026): the hearing-impaired pool is WALKED, and it also
            // carries the main track when the regular pool ran dry.
            //
            // Two defects it repairs, both visible in one run of Sample Series S02:
            //  * the pool was a single grab (FirstOrDefault) — one candidate, and if it turned out to
            //    be a duplicate or failed a gate, the pool was closed for that language although more
            //    uploads were listed;
            //  * the block sat INSIDE the "a subtitle was saved" branch, so an episode whose pack
            //    produced no usable file never touched its hearing-impaired pool at all (E03: three
            //    English single-episode uploads in the pool, episode marked "language not available").
            //
            // The switch decides whether this exists: with DownloadHearingImpaired off the pool is not
            // searched, so there is nothing to walk and nothing to fall back to.
            //
            // The files stay as they are — SDH lines are NOT stripped. A file taken as the main track
            // carries the same HI marker in its name and hi=true in the store, so a reader can always
            // tell what it has.
            async Task<bool> RunHiPoolAsync(bool asMainTrack)
            {
                var hiWalk = hiCandidates
                    .Where(c => c.Language == lang && !string.IsNullOrEmpty(c.Url))
                    .Where(c => !Qa.AudioTrackChoice.IsSoundDescriptionRelease(c.ReleaseName))
                    .OrderByDescending(c => CandidateRank(c, season, episode))
                    .ThenByDescending(c => Score(c, videoBase))
                    .ThenByDescending(c => c.DownloadCount)
                    .ToList();
                if (hiWalk.Count == 0)
                {
                    // F-M255: the HI pool had no usable entry for this language — previously
                    // indistinguishable from "the pool was empty".
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe-D] HI reject {File} [{Lang}]: no usable candidate in the HI pool ({N} in pool)",
                        Path.GetFileName(mediaPath), lang, hiCandidates.Count(c => c.Language == lang));
                    return false;
                }

                // Same two facts the main walk uses, computed here because the fallback runs after the
                // candidate walk and must not inherit a decision made for a different candidate.
                // F-M912: what is read is the first SPOKEN track of the file, not the track in the
                // language of the subtitle. An audio description speaks over the plot and delivers
                // a different speech curve; it is skipped.
                string hiAudioMap = "0:a:0";
                var hiAudioChoice = _config.QaDownloadFitFirstTrack
                    ? Qa.AudioTrackChoice.ChooseSpoken(_mediaSourceManager.GetMediaStreams(item.Id))
                    : Qa.AudioTrackChoice.Choose(_mediaSourceManager.GetMediaStreams(item.Id), lang);
                if ((_config.QaDownloadFitFirstTrack || _config.QaDownloadAudioTrackByLanguage) && hiAudioChoice.TrackCount > 0)
                {
                    hiAudioMap = "0:a:" + hiAudioChoice.Position.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }

                string? hiFfmpeg = _config.QaDownloadAutoSync ? FfmpegTools.ResolvePath(_config, _logger) : null;
                string hiTargetDir = Path.GetDirectoryName(mediaPath) ?? ".";
                bool hiSaved = false;

                // F-M663: the fetch of the HI version asks THE SOURCE of the candidate — SubDL via its
                // archive (NId), every additional source via its endpoint. Until here `FetchArchiveAsync`
                // stood fixed here; a tvst hit without NId would have failed immediately.
                foreach (var hi in hiWalk)
                {
                    if (hiSaved || ct.IsCancellationRequested)
                    {
                        break;
                    }

                    // F-M494, second part: the SDH variant is fetched via its endpoint as well —
                    // if the candidate's source is switched off, IT is skipped, not the pass.
                    if (!SourceAllowed(hi.Provider))
                    {
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] {File} [{Lang}] — candidate from {Source} skipped: that source is switched off",
                            Path.GetFileName(mediaPath), lang, Api.Endpoints.Provenance.Name(hi.Provider));
                        continue;
                    }

                    // F-M891: the same candidate was already fetched once in this run and rejected as
                    // known — no second fetch, but a skip. The source receives
                    // no request, the allowance stays whole, and the "rejected" counter stays
                    // honest. The lock ends with the run.
                    if (_duplikateImLauf.Contains(KandidatSchluessel(hi)))
                    {
                        summary.SkippedItems++;
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] {File} [{Lang}] — candidate {Release} skipped: its content was already fetched once in this run (F-M891)",
                            Path.GetFileName(mediaPath), lang, hi.ReleaseName);
                        continue;
                    }

                    // F-M921 (operator order 06.12.2026: "As in the report database"): the same lock
                    // now applies for 65 days instead of only within the run — the candidate is skipped
                    // BEFORE the fetch. Measured on 06.12.2026: 88 candidates fetched in one day and rejected as
                    // known, against 35 stored files; every new run fetched them again.
                    if (GesperrteKandidaten().Contains(KandidatSchluessel(hi)))
                    {
                        summary.SkippedItems++;
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] {File} [{Lang}] — candidate {Release} skipped: its content was already fetched and discarded inside the retention window (F-M921)",
                            Path.GetFileName(mediaPath), lang, hi.ReleaseName);
                        continue;
                    }

                            // F-M26: the HI variant is a SECOND real download for this item, so it
                            // carries the transfer pause (main subtitle → HI variant). The local cap that
                            // used to skip the fetch (F-M20) is gone — nothing here can refuse it any more,
                            // because the plugin holds no budget of its own. Only SubDL can say no.
                            {
                            // (16.09.2026): pause between two real downloads
                            // (main subtitle → HI variant) = the steered rate-limit
                            // interval (3600/cap). Bare API calls stay on
                            // MinCallPauseSec; failed/skipped candidates get no
                            // Transfer pause (transaction semantics intact).
                            // F-M310: the main subtitle was aligned in exactly this gap, so that
                            // measured time comes off the pause. Both pauses carry it, because both
                            // gaps contain an alignment — this one the main track's, the next one the
                            // HI track's. Floor 0.
                            // F-M548: the transfer pause stood here before the HI fetch. It belongs after
                            // the save (see the spot at summary.Downloaded++) — before the request
                            // it punished the attempt, not the transfer.
                            // F-M464: the SDH fetch carries its own outcome — no reset, no state on
                            // the client, nothing a later request could overwrite.
                            // F-M1125: the SDH hit is fetched through ITS engine, like every
                            // other hit. The legacy endpoint path stays only as a fallback for a
                            // source that brings no engine at all.
                            DownloadOutcome hiDl = _sources.ByKey(CapsOf(hi.Provider).Key) is null
                                ? await FetchForeignHitAsync(hi, ct).ConfigureAwait(false)
                                : await FetchArchiveAsync(CapsOf(hi.Provider), hi, ct, season, episode, null).ConfigureAwait(false);
                            byte[]? hiBytes = hiDl.Content;

                            // F-M455/F-M460: an empty answer is asked once more after ten seconds,
                            // here as well. The SDH pool is where the uploaders put their own cuts,
                            // so a single empty answer is even less of a verdict than on the main
                            // track.
                            bool hiEmptyAnswer = hiDl.GenuineEmpty;
                            if ((hiBytes == null || hiBytes.Length < 100)
                                && hiEmptyAnswer
                                && _emptyRetried.Add("hi|" + lang + "|" + hi.Url))
                            {
                                LogUtil.PerItem(_config.LogMode, _logger,
                                    "[Sub Scribe-D] {File} [{Lang}] — SDH: empty answer from {Release}, asking once more in 10 s (F-M455)",
                                    Path.GetFileName(mediaPath), lang, hi.ReleaseName);
                                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                                _watchdog?.Heartbeat();
                                _api.ResetRateLimitFlag();
                                hiDl = _sources.ByKey(CapsOf(hi.Provider).Key) is null
                                    ? await FetchForeignHitAsync(hi, ct).ConfigureAwait(false)
                                    : await FetchArchiveAsync(CapsOf(hi.Provider), hi, ct, season, episode, null).ConfigureAwait(false);
                                hiBytes = hiDl.Content;
                            }

                            // F-M882: ONE place for correction and banner cleanup — after the
                            // last answer of the fetch, because the repetition brings fresh bytes.
                            hiBytes = PrepareFetchedBytes(hiBytes, lang, Path.GetFileName(mediaPath));

                            // F-M988: what came via the source counts — even if this gate
                            // discards it right away, and never when the archive cache answered.
                            ZaehleAbruf(hiDl, hi, hiBytes, summary);

                            var hiStats = hiBytes != null && hiBytes.Length >= 100 ? Qa.QaGates.ParseSrt(DecodeSrt(hiBytes, lang)) : null;
                            bool hiStructureOk = hiStats != null
                                && hiStats.Monotonic
                                && hiStats.MinCueMs > 100
                                && hiStats.MaxCueMs < 600_000;
                            bool hiBytesUsable = hiBytes != null && hiBytes.Length >= 100;
                            string? hiRuntimeReason = null;
                            bool hiRuntimeOk = false;
                            if (hiBytesUsable)
                            {
                                hiRuntimeOk = RuntimeMatches(item, hiBytes!, lang, out hiRuntimeReason);
                            }
                            if (hiBytesUsable && hiStructureOk && hiRuntimeOk)
                            {
                                // F-M296: the HI variant goes through the SAME auto-sync as the
                                // regular one. Leaving it out would have produced the absurd case
                                // of a corrected main subtitle beside an uncorrected HI file of
                                // the same episode. The HI pool is exactly where the drift gate
                                // measured its findings (all 38 measured HI files drifted), so
                                // this is the case the sync more often CANNOT fix — and then it
                                // writes nothing and says so.
                                byte[] hiWriteBytes = hiBytes!;
                                string hiContent = DecodeSrt(hiBytes!, lang);
                                string? hiUnsync = null;
                                // F-M321: the HI refusal was "no proven gain" — best version already.
                                bool hiGoodAsDownloaded = false;
                                if (_config.QaDownloadAutoSync)
                                {
                                    // F-M307: the HI variant goes through the SAME correction as
                                    // the main track — one implementation, both tracks, so the two
                                    // cannot drift apart. The HI pool is where the drift lives,
                                    // and the fit's own deploy rule decides per file.
                                    Qa.AutoSyncWorker.Outcome hiSync = await SyncMeasuredAsync(
                                        mediaPath, hiContent, hiAudioMap, hiFfmpeg, summary, ct,
                                        item.Id.ToString("N", System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
                                    if (hiSync.Applied)
                                    {
                                        hiUnsync = hiContent;
                                        hiWriteBytes = ContentHashRegistry.EncodeCanonical(hiSync.Corrected);
                                        hiContent = hiSync.Corrected;
                                        // F-M309: the HI track is a subtitle the run fitted too, so it
                                        // counts. Without this the counter under-reported exactly the
                                        // pool where the drift lives (all 38 measured HI files drifted).
                                        // F-M913: the origin of the measurement is counted separately.
                                        if (hiSync.ViaSubtitleReference)
                                        {
                                            summary.FittedToSubtitle++;
                                        }
                                        else
                                        {
                                            summary.FittedToAudio++;
                                        }

                                        LogUtil.PerItem(_config.LogMode, _logger,
                                            "[Sub Scribe-D] HI auto-sync {Reason} for {File} [{Lang}] ({Release})",
                                            hiSync.Reason, Path.GetFileName(mediaPath), lang, hi.ReleaseName);
                                    }
                                    else
                                    {
                                        // F-M321: the HI track follows the main track's rule — a
                                        // "no proven gain" file needs no correction, so it is the good
                                        // version and takes the upper range (01, 02 …), with its original
                                        // at 99. The HI pool is where the drift lives, so this is the
                                        // branch that fires most often.
                                        hiGoodAsDownloaded = hiSync.AlreadyGood;
                                        if (hiSync.IsBroken)
                                        {
                                            summary.AutoSyncFailed++;
                                        }

                                        if (_config.LogMode >= LogLevelMode.Verbose)
                                        {
                                            LogUtil.PerItem(_config.LogMode, _logger,
                                                "[Sub Scribe-D] HI auto-sync not applied for {File} [{Lang}]: {Reason} ({Release})",
                                                Path.GetFileName(mediaPath), lang, hiSync.Reason, hi.ReleaseName);
                                        }
                                    }
                                }

                                string hiHash = ContentHashRegistry.ComputeHash(hiContent);
                                if (!Registry.IsContentKnown(hiHash))
                                {
                                    if (!_config.DownloadDryRun)
                                    {
                                        // F-M317 (operator order 08.10.2026): the HI variant follows the
                                        // SAME rule as the main track — aligned 01, 02, 03 … upward, not
                                        // aligned 99, 98, 97 … downward. The HI pool is where the drift
                                        // lives, so it is the pool most likely to land in the reserved
                                        // block; leaving this branch on the old rule would put a corrected
                                        // HI file at 01 beside an unaligned one at 01 as well.
                                        // F-M260: the shared builder, not a hand-written
                                        // concatenation — the same rule the reader parses.
                                        bool hiAligned = hiUnsync != null || hiGoodAsDownloaded;
                                        string? hiPath;
                                        if (hiAligned)
                                        {
                                            hiPath = SidecarNaming.Build(
                                                mediaPath, lang, hearingImpaired: true, hiCorrectedSlotCount + 1);
                                        }
                                        else
                                        {
                                            System.Collections.Generic.HashSet<string>? hiSlotNames =
                                                SidecarNamesInDirectory(hiTargetDir);
                                            hiPath = hiSlotNames == null
                                                ? null
                                                : SidecarNaming.PlanOriginalTarget(
                                                    mediaPath, lang, hearingImpaired: true, hiSlotNames);
                                        }

                                        if (hiPath == null)
                                        {
                                            // Every reserved slot taken, or the directory could not be
                                            // listed. Refusing is the safe direction — an invented name
                                            // would overwrite an unprocessed file already kept — and it is
                                            // counted, because this is the one path where a fetched
                                            // subtitle is not written at all.
                                            summary.Reject("hi-save-refused", isPack: IstSeasonPack(hi)); // F-M958
                                            LogUtil.PerItem(_config.LogMode, _logger,
                                                "[Sub Scribe-D] HI SAVE REFUSED {File} [{Lang}] — not aligned and no free slot in the reserved range 51–99; nothing written ({Release})",
                                                Path.GetFileName(mediaPath), lang, hi.ReleaseName);
                                        }
                                        else
                                        {
                                        await AtomicWriteAsync(hiPath, hiWriteBytes, ct).ConfigureAwait(false);
                                        if (hiAligned)
                                        {
                                            hiCorrectedSlotCount++;
                                        }
                                        else
                                        {
                                            // F-M452: same rule for the variant — the kept original is not
                                            // evidence, so the release is remembered instead of refetched.
                                            _qaFails.RecordSkippedCandidates(
                                                item.Id.ToString(), lang, new[] { RemoteIdOf(hi) },
                                                source: Api.Endpoints.Provenance.Name(hi.Provider),
                                                reason: "original kept — alignment refused", kind: "original");
                                        }

                                        // F-M315: the HI track's original is kept the same way — a loose
                                        // sidecar in the reserved block, carried with the `.sdh` marker so
                                        // it sits on the variant's own name space, and locked against
                                        // upload by a Rejected row on its content. Canonical bytes, so the
                                        // row and the file describe the same sequence (see the main path).
                                        //
                                        // It is NOT marked forced: an unsynchronized original is not a
                                        // forced subtitle (F-M315).
                                        // F-M321: for a "no proven gain" HI file both files are the
                                        // original — the 99 write reuses the array that went to 01, so the
                                        // two are byte-identical. Symmetric to the main track.
                                        if (hiUnsync != null || hiGoodAsDownloaded)
                                        {
                                            System.Collections.Generic.HashSet<string>? hiNames = SidecarNamesInDirectory(hiTargetDir);
                                            string? hiOriginalPath = hiNames == null
                                                ? null
                                                : SidecarNaming.PlanOriginalTarget(mediaPath, lang, hearingImpaired: true, hiNames);

                                            if (hiOriginalPath == null)
                                            {
                                                LogUtil.PerItem(_config.LogMode, _logger,
                                                    "[Sub Scribe-D] HI original NOT kept for {File} [{Lang}] — no free slot in the reserved range 51–99",
                                                    Path.GetFileName(mediaPath), lang);
                                            }
                                            else if (string.Equals(
                                                         hiGoodAsDownloaded ? hiHash : ContentHashRegistry.ComputeHash(hiUnsync!),
                                                         hiHash,
                                                         StringComparison.Ordinal))
                                            {
                                                // F-M1153: same rule on the HI variant's name space — an
                                                // original that repeats the corrected file byte for byte is
                                                // not kept (measured 23.12.2026: 281 such groups .51 == .53).
                                                LogUtil.PerItem(_config.LogMode, _logger,
                                                    "[Sub Scribe-D] HI original NOT kept for {File} [{Lang}] — the corrected HI file already holds exactly this content (same checksum, F-M1153)",
                                                    Path.GetFileName(mediaPath), lang);
                                            }
                                            else
                                            {
                                                try
                                                {
                                                    string hiOriginalHash = hiGoodAsDownloaded
                                                        ? hiHash
                                                        : ContentHashRegistry.ComputeHash(hiUnsync!);
                                                    await AtomicWriteAsync(
                                                        hiOriginalPath,
                                                        hiGoodAsDownloaded ? hiWriteBytes : ContentHashRegistry.EncodeCanonical(hiUnsync!),
                                                        ct).ConfigureAwait(false);

                                                    // Same row as the HI corrected file (see the main path).
                                                    // F-M769: origin and id of the source from one statement.
                                                    var herkunftHiOriginal = OriginOf(hi, _sources);
                                                    Registry.MarkAndFlush(() => Registry.MarkDownloaded(
                                                        hiOriginalHash, mediaHash, lang, true,
                                                        fileName: Path.GetFileName(hiOriginalPath), path: hiOriginalPath,
                                                        // F-M493: the kept HI original carries its origin as well.
                                                        // The HI pool is SubDL — the mark is that of the HI hit.
                                                        origin: herkunftHiOriginal.Origin,
                                                        originId: herkunftHiOriginal.OriginId,
                                                        subdlDownloadId: herkunftHiOriginal.Subdl,
                                                        tvSubtitlesDownloadId: herkunftHiOriginal.Tvst,
                                        osDownloadId: herkunftHiOriginal.Os, ssDownloadId: herkunftHiOriginal.Ss,
                                                        moviesubtitlesDownloadId: herkunftHiOriginal.Msub));

                                                    if (_config.LogMode >= LogLevelMode.Verbose)
                                                    {
                                                        LogUtil.PerItem(_config.LogMode, _logger,
                                                            "[Sub Scribe-D] HI original kept as {Path} — locked against upload (F-M315)",
                                                            Path.GetFileName(hiOriginalPath));
                                                    }
                                                }
                                                catch (Exception ex)
                                                {
                                                    _logger.LogWarning(ex,
                                                        "[Sub Scribe-D] could not keep the unsynchronized HI original for {File}",
                                                        Path.GetFileName(hiPath));
                                                }
                                            }
                                        }

                                        // F-M769: origin and id of the source from one statement.
                                        var herkunftHi = OriginOf(hi, _sources);
                                        Registry.MarkAndFlush(() => Registry.MarkDownloaded(
                                            hiHash, mediaHash, lang, true,
                                            Path.GetFileName(hiPath), hiPath,
                                            // F-M493: every save carries its origin, the HI version too.
                                            origin: herkunftHi.Origin,
                                            originId: herkunftHi.OriginId,
                                            subdlDownloadId: herkunftHi.Subdl,
                                            tvSubtitlesDownloadId: herkunftHi.Tvst,
                                        osDownloadId: herkunftHi.Os, ssDownloadId: herkunftHi.Ss,
                                            moviesubtitlesDownloadId: herkunftHi.Msub));
                                        _qaFails.RecordSuccess(item.Id.ToString(), lang); // HI save resets the pair counter too
                                        // F-M759: the HI version can also come from an archive — then
                                        // it counts a season pack, not a subtitle.
                                        // F-M988: the fetch is counted above (ZaehleAbruf), so here too
                                        // no second count at the save.
                                        // F-M594: no pause HERE any more — the interval sits as a slot before the
                                        // next fetch (`WaitForTransferSlotAsync` in
                                        // `DownloadCandidateRawAsync`) and counts from the end of the last
                                        // real transfer. The anchor was set there, when the bytes came;
                                        // a pause after the save counted the audio fit twice.
                                        RememberSavedLibrary(item, hiPath); // F-M473
                                        ReportOutcome(item, ItemOutcome.Done);
                                        hiSaved = true;
                                        if (_config.LogMode >= LogLevelMode.Verbose)
                                        {
                                            LogUtil.PerItem(_config.LogMode, _logger,(asMainTrack
                                                ? "[Sub Scribe-D] SAVED {Source} HI as main track {Path} (lang={Lang}, release {Release}, subdl={ScribeName}, author={Author}, imdb={Imdb}, tmdb={Tmdb})"
                                                : "[Sub Scribe-D] SAVED {Source} HI variant {Path} (lang={Lang}, release {Release}, subdl={ScribeName}, author={Author}, imdb={Imdb}, tmdb={Tmdb})"),
                                                Api.Endpoints.Provenance.Name(hi.Provider),
                                                Path.GetFileName(hiPath), lang, hi.ReleaseName,
                                                string.IsNullOrEmpty(hi.OriginalName) ? "—" : hi.OriginalName,
                                                string.IsNullOrEmpty(hi.Author) ? "—" : hi.Author,
                                                resolvedImdb ?? "—", resolvedTmdb ?? "—");
                                        }
                                        }
                                    }
                                    else
                                    {
                                        // Safety, not a promise: the dry run never reaches the fetch
                                        // (it breaks before it, F-M22). If that ever changes, this
                                        // guard still stops the HI file from being written.
                                        LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe-D] DRY-RUN would save HI variant for {File} [{Lang}]", Path.GetFileName(mediaPath), lang);
                                    }
                                }
                                else
                                {
                                    // F-M286: fetched and discarded — the bytes were spent on the
                                    // request, so this belongs in the same number as the main-path
                                    // rejects. It was the largest single hole: seven of nine discards
                                    // in the audited run exited here and counted nothing.
                                    summary.Reject("content-known", isPack: IstSeasonPack(hi)); // F-M958
                                    // F-M255: fetched, but the content is already known — a distinct
                                    // outcome that previously looked exactly like "not saved".
                                    // F-M891: the content is known — the candidate is locked for the REST
                                    // of this run, so that it is not requested again and again.
                                    // F-M921: since 06.12.2026 this lock additionally applies for 65
                                    // days in the report database — the next run skips it BEFORE the
                                    // fetch (operator: "permanently no", i.e. limited).
                                    MerkeBekanntenInhalt(hi, mediaPath);
                                    LogUtil.PerItem(_config.LogMode, _logger,
                                        "[Sub Scribe-D] HI reject {File} [{Lang}]: content already known ({Release}) — candidate blocked for this run and for the retention window (F-M891, F-M921)",
                                        Path.GetFileName(mediaPath), lang, hi.ReleaseName);
                                }
                            }
                            else
                            {
                                // F-M255: the HI fetch was thrown away by a gate, with the measured
                                // value — four silent exits produced the "14 searches, 1 file" picture
                                // that could not be explained from the log at all.
                                // F-M891 (operator order 03.12.2026, after the measurement "2 of 100
                                // were actually skips"): a candidate that the source was not
                                // ALLOWED to answer — allowance exhausted, source out of the run —
                                // is NO reject. The main path has counted that as a
                                // skip since F-M844/F-M848; the HI branch counted it as a reject and inflated the counter.
                                if (hiDl.Skipped || hiDl.NoRequest)
                                {
                                    summary.SkippedItems++;
                                    LogUtil.PerItem(_config.LogMode, _logger,
                                        "[Sub Scribe-D] {File} [{Lang}] — HI skip {Release}: {Reason} (F-M844/F-M891)",
                                        Path.GetFileName(mediaPath), lang, hi.ReleaseName, hiDl.Route);
                                    continue;
                                }

                                // F-M286: fetched and threw the bytes away in a gate — same spend,
                                // same counter. One increment for every reason in this branch.
                                summary.Reject("hi-gate", isPack: IstSeasonPack(hi)); // F-M958
                                string hiRejectReason = !hiBytesUsable
                                    ? (hiBytes == null
                                        ? "no bytes (" + hiDl.Label + ")"
                                        : "only " + hiBytes.Length + " bytes (" + hiDl.Label + ")")
                                    : !hiStructureOk
                                        ? (hiStats == null
                                            ? "structure: no parsable cues"
                                            : $"structure: monotonic={hiStats.Monotonic} min={hiStats.MinCueMs}ms max={hiStats.MaxCueMs}ms")
                                        : "runtime: " + (hiRuntimeReason ?? "no match");
                                LogUtil.PerItem(_config.LogMode, _logger,
                                    "[Sub Scribe-D] HI reject {File} [{Lang}]: {Reason} ({Release})",
                                    Path.GetFileName(mediaPath), lang, hiRejectReason, hi.ReleaseName);

                                // F-M460 (operator order 10.11.2026): the SDH walk measures the SAME
                                // verdicts as the main track — a cue running over the whole film, a
                                // span 763 s off the runtime — and said nothing, because only the main
                                // path filed reports. Measured that morning: two of the run's four
                                // rejects were exactly this (one film EN structure, DE runtime).
                                // Same categories, same wording, same switch. Filed HERE and not at run
                                // end, because the end-of-language flush only runs when nothing was
                                // saved — and the main subtitle usually IS saved, which is how these
                                // two findings died.
                                string? hiFinding = hiBytes == null
                                    ? null // F-M456: nothing delivered, nothing measured — not a finding
                                    : BrokenSubtitleReports.FindingFromGateFailure(hiRejectReason);
                                string hiKennung = RemoteIdOf(hi);
                                if (Sources.SourceSwitches.ReportsBroken(hi.Provider, _config)
                                    && hiFinding != null
                                    && !string.IsNullOrEmpty(hiKennung))
                                {
                                    // F-M450: the same rule as the main path — a pack report names
                                    // the file the gate measured. Here the name is the entry the
                                    // resolution actually took (hiDl.Member), because the SDH walk
                                    // asks the archive by episode, not by listed name.
                                    if (!string.IsNullOrWhiteSpace(hiDl.Member))
                                    {
                                        hiFinding += " ('" + hiDl.Member + "')";
                                    }

                                    _qaFails.RecordSkippedCandidates(
                                        item.Id.ToString(), lang, new[] { hi.SubdlId },
                                        Api.Endpoints.Provenance.Name(hi.Provider),
                                        RejectReason.CandidateRejected,
                                        new Dictionary<string, ReportFacts>
                                        {
                                            [hiKennung] = new ReportFacts(hiKennung, hiFinding, hi.ReleaseName, hiDl.Member)
                                        },
                                        "qa");

                                    foreach (var row in _qaFails.GetRows(item.Id.ToString(), lang))
                                    {
                                        if (row.ReportedAt == null
                                            && string.Equals(row.Kind, "qa", StringComparison.Ordinal)
                                            && string.Equals(row.SourceId, hiKennung, StringComparison.Ordinal))
                                        {
                                            QueueReport(row);
                                        }
                                    }
                                }
                            }
                }

                }
                return hiSaved;
            }


            //   correctedSaved  — candidates whose correction WAS applied. Only these end the walk
            //                     (F-M319): an unprocessed file is a fallback, never a "best".
            int refusalsThisRun = 0;
            int correctedSaved = 0;
            bool correctionHuntAbandoned = false;
            foreach (var (cand, _, _) in ranked)
            {
                // THE walk's limit (F-M318/F-M331): the configured correction attempts are spent —
                // give up on this language for this run. Sits BEFORE the fetch on purpose: breaking
                // after the refusal would burn one more download from the daily quota and keep a file
                // the limit says not to keep.
                //
                // It bounds BOTH modes, which is the point of one setting with two effects:
                //   Auto-Sync ON  — candidates it pulled and could not fit (only FITS are counted; a
                //                   gate rejection is a verdict on the candidate, not a pull the
                //                   Auto-Sync worked on, F-M320).
                //   Auto-Sync OFF — candidates pulled through the active quality gates and kept as
                //                   99, 98, 97 … here every pull counts, because there is no fit to
                //                   ask whether the result "passes".
                if (walkLimit > 0 && refusalsThisRun >= walkLimit)
                {
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe-D] {File} [{Lang}] — candidate limit reached: {N} candidate(s) pulled (limit {Limit}); {Kept} file(s) kept, {M} lower-ranked candidate(s) not tried",
                        Path.GetFileName(mediaPath), lang, refusalsThisRun, walkLimit,
                        refusalsThisRun, Math.Max(0, ranked.Count - attempts));
                    break;
                }

                attempts++;

                // F-M43 step 1 — FPS pre-check (skip criterion when candidate fps unknown)
                //
                // F-M809: where the source can convert itself, a deviating rate is no
                // exclusion but a task. The candidate then carries both rates and the fetch
                // sends them along; the decision is made by the CAPABILITY, not by the source name.
                Sources.SourceCapabilities? candCaps = _sources.ByKey(Api.Endpoints.Provenance.Name(cand.Provider))?.Capabilities;
                bool candCanConvert = candCaps?.CanConvertFramerate == true;
                if (videoFps.HasValue && cand.Fps > 0 && _config.DownloadFpsTolerancePercent > 0)
                {
                    double diffPct = Math.Abs(cand.Fps - videoFps.Value) / videoFps.Value * 100.0;
                    if (diffPct > _config.DownloadFpsTolerancePercent && candCanConvert)
                    {
                        cand.ConvertFromFps = cand.Fps;
                        cand.ConvertToFps = videoFps.Value;

                        if (_config.LogMode >= LogLevelMode.Verbose)
                        {
                            LogUtil.PerItem(_config.LogMode, _logger,
                                "[Sub Scribe-D] {File} [{Lang}] — FPS convert {Release}: {CandFps} -> {VidFps} (source converts)",
                                Path.GetFileName(mediaPath), lang, cand.ReleaseName, cand.Fps, videoFps.Value);
                        }
                    }
                    else if (diffPct > _config.DownloadFpsTolerancePercent)
                    {
                        if (_config.LogMode >= LogLevelMode.Verbose)
                        {
                            LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe-D] {File} [{Lang}] — FPS reject {Release}: {CandFps} vs {VidFps} (>±{Tol}%)",
                                Path.GetFileName(mediaPath), lang, cand.ReleaseName, cand.Fps, videoFps.Value, _config.DownloadFpsTolerancePercent);
                        }

                        continue; // next candidate
                    }
                }

                // (15.09.2026): dry-run makes NO download fetch — search +
                // threshold + ranking are logged, QA-Gates/Saves are skipped
                // (real download quota is untouched).
                if (_config.DownloadDryRun)
                {
                    if (_config.LogMode >= LogLevelMode.Verbose)
                    {
                        // Compact — no nId (Debug detail), file first. The HI flag of the
                        // candidate and of the alternative is part of the line: which file
                        // would be saved, and whether the HI variant would be fetched, is the
                        // one thing a dry run must be able to answer.
                        // F-M510 (measurement 15.11.2026, first movie run): the line named the
                        // winner, but not WHERE it came from — with two sources asked,
                        // "who won" is exactly the question a dry run is meant to answer.
                        // The origin stands as the first field of the bracket, so that the
                        // remaining fields (score, hi) stay in their place.
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] DRY-RUN {File} [{Lang}] → {Release} ({Source}, score {Score}, hi={Hi})",
                            Path.GetFileName(mediaPath), lang, cand.ReleaseName,
                            Api.Endpoints.Provenance.Name(cand.Provider),
                            Score(cand, videoBase),
                            cand.HearingImpaired ? "yes" : "no");
                    }

                    // F-M319: the slot preview is GONE with the setting. It existed to show the X
                    // slots "best subtitles to keep" would fill (F-M242). One corrected file per
                    // language means there is exactly one slot, and a one-line preview of a single
                    // fixed name would say nothing the DRY-RUN line above does not already say.

                    // F-M241: the HI answer comes from the hi=1 search's own pool. A dry run must
                    // report it, because the real selection happens after the file download, which
                    // a dry run never reaches — without this the run logged nothing about HI.
                    if (_config.DownloadHearingImpaired)
                    {
                        var hiForLang = hiCandidates.Where(c => c.Language == lang).ToList();
                        var hiPick = hiForLang
                            .OrderByDescending(c => CandidateRank(c, season, episode))
                            .ThenByDescending(c => Score(c, videoBase))
                            .ThenByDescending(c => c.DownloadCount)
                            .FirstOrDefault();
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] DRY-RUN HI {File} [{Lang}] → {Result} ({HiCount} in the HI pool)",
                            Path.GetFileName(mediaPath), lang,
                            hiPick == null ? "none on SubDL" : hiPick.ReleaseName,
                            hiForLang.Count);
                    }

                    summary.Downloaded++;
                    RememberSavedLibrary(item, mediaPath); // F-M473
                    ReportOutcome(item, ItemOutcome.Done);
                    // F-M22: `savedAny` stays set on purpose although nothing was saved. It is not
                    // the mark's only reader: it also decides whether this language counts as a
                    // FAILED run (the QA retry counter below). Clearing it would make every dry run
                    // burn a retry on every language and give up after the limit. The completion
                    // mark is guarded at its own site instead.
                    savedAny = true;
                    break;
                }

                // F-M494, second part (operator order 15.11.2026: "Before the start of the respective
                // endpoint check whether it is enabled via toggle"): the switch of the SOURCE
                // decides about the fetch, not the list the candidate comes from — the
                // lists of both sources are mixed since F-M494, so a candidate can come from a
                // search that ran when the switch was still on. Off means SKIP,
                // not abort: the other source can carry the rest of the run.
                if (!SourceAllowed(cand.Provider))
                {
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe-D] {File} [{Lang}] — candidate from {Source} skipped: that source is switched off",
                        Path.GetFileName(mediaPath), lang, Api.Endpoints.Provenance.Name(cand.Provider));
                    continue;
                }

                // F-M548 (operator order 16.11.2026: "Yes also rate limit after a file was
                // downloaded"): the rhythm no longer hangs before the fetch, but after the save. The
                // pause before stood here since F-M26; it also cost the fetch that then failed,
                // and it lay before the request instead of after it. Moved to the two places where
                // a file is really saved (HI and main track).
                // The 0.5 s API pause is applied by the PacingHandler after every external answer.
                _watchdog?.Heartbeat();

                // F-M592: the FETCH of the file is also a question to ONE source. If it does not answer,
                // that is its failure: the next candidate gets its turn, and the source stays out for
                // the rest of the run. Before, this timeout flew through to the end of the run —
                // the search part had been protected since F-M591, the fetch part was not.
                if (_quellenTot.Contains(Api.Endpoints.Provenance.Name(cand.Provider)))
                {
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe-D] {File} [{Lang}] — candidate from {Source} skipped: that source stopped answering in this run (F-M592)",
                        Path.GetFileName(mediaPath), lang, Api.Endpoints.Provenance.Name(cand.Provider));
                    continue;
                }

                DownloadOutcome dl = DownloadOutcome.None("candidate");
                CandidateAttempt attempt;
                try
                {
                    attempt = await DownloadCandidateAsync(cand, season, episode, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning(
                        "[Sub Scribe-D] {File} [{Lang}] — {Source} did not answer while delivering the file (client timeout); trying the next candidate (F-M592).",
                        Path.GetFileName(mediaPath), lang, Api.Endpoints.Provenance.Name(cand.Provider));
                    _letzteFrageOhneAntwort = true;
                    await MerkeNichtantwortAsync(Api.Endpoints.Provenance.Name(cand.Provider), ct, summary)
                        .ConfigureAwait(false); // F-M941
                    continue;
                }
                catch (OperationCanceledException)
                {
                    // A real abort (user stop, watchdog, restart) applies to the whole run.
                    throw;
                }
                byte[]? bytes = attempt.Bytes;
                SubtitleUnpackFile? packFile = attempt.PackFile;
                dl = attempt.Outcome;

                // F-M260: the file the bytes actually came from. Absent for a whole-candidate
                // download; present for a pack, where it carries that ONE file's own HI flag —
                // the pack header's flag says nothing about its contents (often the opposite).
                // The candidate's own flag is the fallback, because for a single-file release the
                // candidate IS the file.
                bool effectiveHi = packFile?.HearingImpaired ?? cand.HearingImpaired;

                // F-M58 (09.09.2026): transient service_busy 429 during the file download —
                // wait the short window and retry the same candidate up to 3 times.
                // DownloadSubtitleFileAsync already does 3 internal backoff attempts,
                // so this loop only fires when the overload persisted through those.
                const int maxDlTransientRetries = 3;
                int dlTransientAttempt = 0;
                while (bytes == null && _api.TransientOverload && dlTransientAttempt < maxDlTransientRetries)
                {
                    dlTransientAttempt++;
                    int waitSec = Math.Max(5, _api.TransientRetrySeconds);
                    _logger.LogWarning(
                        "[Sub Scribe-D] SubDL transiently overloaded during download of {File} — waiting {Sec}s, retry {Attempt}/{Max}. Not the daily limit; run continues.",
                        Path.GetFileName(mediaPath), waitSec, dlTransientAttempt, maxDlTransientRetries);
                    await Task.Delay(TimeSpan.FromSeconds(waitSec), ct).ConfigureAwait(false);
                    _watchdog?.Heartbeat();
                    _api.ResetRateLimitFlag();
                    attempt = await DownloadCandidateAsync(cand, season, episode, ct).ConfigureAwait(false);
                    bytes = attempt.Bytes;
                    packFile = attempt.PackFile;
                    dl = attempt.Outcome;
                    effectiveHi = packFile?.HearingImpaired ?? cand.HearingImpaired;
                }

                // F-M49: optional daily-limit resume — wait out the quota window
                // once, then retry the same candidate with the fresh quota.
                // F-M813: the source that answered the fetch — not the registry default.
                // F-M960 (b): and only when the 429 marker belongs to this source (main search).
                if (_api.ServerRateLimited && !_api.TransientOverload && IsMainSearchCandidate(cand.Provider)
                    && await WaitOutDailyLimitAsync(Api.Endpoints.Provenance.Name(cand.Provider), ct).ConfigureAwait(false))
                {
                    _api.ResetRateLimitFlag();
                    _watchdog?.Heartbeat();
                    attempt = await DownloadCandidateAsync(cand, season, episode, ct).ConfigureAwait(false);
                    bytes = attempt.Bytes;
                    packFile = attempt.PackFile;
                    dl = attempt.Outcome;
                    effectiveHi = packFile?.HearingImpaired ?? cand.HearingImpaired;
                }

                if (_api.ServerRateLimited && !_api.TransientOverload && IsMainSearchCandidate(cand.Provider))
                {
                    // Quota reset info is logged once by WaitForDailyLimitResetAsync; no second line here.
                    summary.QuotaStopped++;
                    // F-M713 (operator announcement 22.11.2026: "Only subdl drops out"): the 429 does
                    // NOT end the run, but takes this source out for the rest of the run. The
                    // entry stays due (not booked as searched), the next entries continue
                    // with the remaining sources.
                    MerkeQuelleTot(MainSearchKey);
                    return;
                }

                // F-M58: transient overload persisted through all retries — count the
                // candidate as exhausted (same as a failed download) and move on to
                // the next candidate; the run itself continues.
                if (_api.TransientOverload)
                {
                    _api.ResetRateLimitFlag();
                }

                if (bytes == null || bytes.Length < 100)
                {
                    // F-M455 (operator order 10.11.2026): an empty answer is not a verdict — it is
                    // asked ONCE more, ten seconds later. Measured that night on "A Bona Fide
                    // Killer" S01E10/E11: the single candidate answered 200 with nothing at 04:0x
                    // and delivered 83,119 B a few hours later. Only the SECOND empty answer is a
                    // finding; that is what the report below is for, and it is the one place where
                    // the two-failure rule the pipeline dropped in 12.1.12.347 still holds.
                    bool genuineEmptyNow = dl.GenuineEmpty;
                    if (genuineEmptyNow && _emptyRetried.Add(lang + "|" + cand.Url))
                    {
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] {File} [{Lang}] — empty answer from {Release}, asking once more in 10 s (F-M455)",
                            Path.GetFileName(mediaPath), lang, cand.ReleaseName);
                        await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                        _watchdog?.Heartbeat();
                        _api.ResetRateLimitFlag();
                        attempt = await DownloadCandidateAsync(cand, season, episode, ct).ConfigureAwait(false);
                        bytes = attempt.Bytes;
                        packFile = attempt.PackFile;
                        dl = attempt.Outcome;
                        effectiveHi = packFile?.HearingImpaired ?? cand.HearingImpaired;
                    }
                }

                // F-M988: ONE counter at the fetch, not at the save. It sees both correctly:
                // the cache (no fetch, no download) and the discarded gate result
                // (fetch paid, bytes present, subtitle brought along in the container).
                ZaehleAbruf(dl, cand, bytes, summary);

                // F-M1033: the container arrived, but no episode out of it — it is counted, and the
                // next candidate gets its chance. No reject: the fetch delivered something.
                if (dl.ContainerOnly)
                {
                    LogUtil.PerItem(
                        _config.LogMode,
                        _logger,
                        "[Sub Scribe-D] {File} [{Lang}] — container fetched {Release}: {N} subtitle(s), no episode for this item ({Route}, from {P}) (F-M1033)",
                        Path.GetFileName(mediaPath), lang, cand.ReleaseName, dl.ContainerSubtitles, dl.Route, cand.Provider);
                    continue;
                }

                if (bytes == null || bytes.Length < 100)
                {
                    // F-M844 (operator announcement 30.11.2026): a candidate that the source was not
                    // ALLOWED to answer (allowance used up, source paused) is no reject.
                    // Counted separately, with its own line, and without the report paths of the rejects.
                    // F-M848 (operator question 01.12.2026: "41 downloads rejected after being fetched?"):
                    // the rule applies to EVERY path without a fetch, not only to the allowance lock.
                    // Measured in the run 03:52 on prod: 24 "rejected after fetch", of which 23 with the reason
                    // "no bytes (no request made)" — route `source-off` (the source was already
                    // out of the run). A reject presupposes a fetch; without a fetch it is a skip.
                    if (dl.Skipped || dl.NoRequest)
                    {
                        // F-M844 (operator correction 30.11.2026: "No separate counter"): the skip counts
                        // into the existing skip pot, not into its own.
                        summary.SkippedItems++;
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] {File} [{Lang}] — download skip {Release}: {Reason} (F-M844)",
                            Path.GetFileName(mediaPath), lang, cand.ReleaseName, dl.Route);
                        continue;
                    }

                    // F-M286: fetched and thrown away — the bytes came back (or the call answered
                    // without a body) and were discarded, so the request was spent. Counted here,
                    // like every other reject path; F-M255 added the line, F-M286 the number.
                    summary.Reject("fetch-discarded", isPack: IstSeasonPack(cand)); // F-M958
                    // F-M255: no candidate is discarded without a line. This exit had none, so a
                    // fetched-and-thrown-away candidate left no trace at all.
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe-D] {File} [{Lang}] — download reject {Release}: {Reason}",
                        Path.GetFileName(mediaPath), lang, cand.ReleaseName,
                        bytes == null
                            ? "no bytes (" + dl.Label + ")"
                            : "only " + bytes.Length + " bytes (" + dl.Label + ")");

                    // F-M450: a package that answers without data is remembered, and filed once the
                    // same package has failed a second time — but NOT when the candidate is a season
                    // or range pack. A pack that has no file for the episode we asked for is OUR
                    // selection outcome, not a broken upload: measured on 08.11.2026, every single
                    // "no bytes returned" of that run was such a pack ("23 files but none for
                    // S3E11"). Reporting those would be a false diagnosis.
                    // F-M450 (09.11.2026): only a 200 that carries nothing is a broken upload. A 409
                    // (subtitle exists only as an archive) or a 429 (daily limit) is OUR request
                    // being refused — reporting those would accuse the uploader of a defect we
                    // caused ourselves. The measured night: 43 rejects, all 409, zero reportable.
                    // F-M455: "no members" was the wrong test — with unpack=1 a single release
                    // carries exactly ONE member, the file itself, so the guard kept every ordinary
                    // candidate from ever being reported. A pack is more than one member; one member
                    // is one file.
                    // F-M456: status 200 is REQUIRED — 0 means no request was made at all (the
                    // candidate could not even be resolved to the episode), and a candidate we
                    // never asked about says nothing about the upload. The old "200 or 0" let the
                    // previous candidate's answer speak for this one.
                    bool genuineEmpty = dl.GenuineEmpty;
                    if (genuineEmpty && !cand.FullSeason && cand.UnpackFiles.Count <= 1)
                    {
                        await RememberAndReportAsync(
                            item.Id.ToString(),
                            lang,
                            cand,
                            BrokenSubtitleReports.EmptyPayload(dl.Bytes),
                            "empty",
                            summary,
                            ct).ConfigureAwait(false);
                    }

                    continue; // download failed → next candidate
                }

                // (user decision 10.09.2026): no pause between a search and its
                // own download — they are ONE transaction. The steered-rate pause runs
                // only BETWEEN transactions (search→search, download→next search,
                // upload→anything). Slot accounting unchanged.
                _watchdog?.Heartbeat();

                // F-M387 (operator order 02.11.2026): the four content gates are a verdict on a
                // FILE, not on a candidate. A pack can carry several files for the same episode — a
                // plain one and an SDH one, two release variants — and a verdict on the first says
                // nothing about its sibling. So they live in one place here, which lets the same
                // gates run again on the next file of the SAME archive. That retry costs nothing:
                // the archive is already on disk (F-M386), only another entry is taken out of it.
                //
                // The counters and the burned candidate stay with the CALLER: they belong to the
                // candidate, and one candidate is burned once, however many of its files failed.
                string? QaGateFailure(ref byte[] candidateBytes)
                {
                    // F-M882 (operator order 02.12.2026: "Then build it as planned"): correction
                    // and banner cleanup sit in ONE place — at the entrance of the gates — and return
                    // the cleaned bytes to the caller by `ref`. Before, the
                    // gate cleaned silently (result discarded) and the storage path a second time; now
                    // the gate judges exactly the bytes that are written afterwards.
                    candidateBytes = PrepareFetchedBytes(candidateBytes, lang, Path.GetFileName(mediaPath))
                        ?? candidateBytes;

                    // Gate 2: language verification (F-M15) — detected content
                    // language vs requested tag; fail-open when CLD2 has no verdict.
                    if (_config.QaDownloadVerifyLanguage)
                    {
                        string? detected = Qa.QaGates.DetectLanguage(DecodeSrt(candidateBytes, lang));
                        if (detected != null
                            && !string.Equals(detected, lang, StringComparison.OrdinalIgnoreCase)
                            && !Qa.QaGates.IsFamilyMatch(lang, detected))
                        {
                            return "language " + detected;
                        }
                    }

                    // F-M43 Stufe 2 (structure, fixed part): corruption check on the
                    // already-downloaded bytes — free (no extra quota), rejects broken
                    // SRTs (no timings, non-monotonic timestamps, implausible cue
                    // durations) BEFORE they are saved next to the media file.
                    var srtStats = Qa.QaGates.ParseSrt(DecodeSrt(candidateBytes, lang));
                    bool structureOk = srtStats != null
                        && srtStats.Monotonic
                        && srtStats.MinCueMs > 100
                        && srtStats.MaxCueMs < 600_000;
                    if (!structureOk)
                    {
                        return "structure (no valid cues / non-monotonic / implausible duration)";
                    }

                    // Gate 1: minimum cue count (≥30, F-M16 threshold) — catches
                    // valid-but-stub SRTs the structure gate lets through.
                    if (_config.QaDownloadMinCues && (srtStats == null || srtStats.CueCount < 30))
                    {
                        return "min-cues (" + (srtStats?.CueCount ?? 0) + ")";
                    }

                    // F-M43 Stufe 2 (runtime): cue span vs item runtime
                    if (!RuntimeMatches(item, candidateBytes, lang, out string? runtimeReason) && runtimeReason != null)
                    {
                        return "runtime (" + runtimeReason + ")";
                    }

                    return null;
                }

                string? gateFail = QaGateFailure(ref bytes);

                // F-M891: what the gate measured on THIS file survives the container exit.
                // Operator objection 03.12.2026, verbatim: "if the sister file is good, the
                // affected file is not, is it. that heals it for us, but not for the source."
                // F-M462 says the same; the sibling path further below overrode it.
                string? ersterBefund = gateFail;
                string ersterName = packFile?.Name ?? string.Empty;

                // F-M387: before the candidate is given up, ask the archive that is already here for
                // its next file for this episode. SDH is matched with SDH only (operator order
                // 02.11.2026) — a plain request never takes an SDH file and vice versa.
                if (gateFail != null && packFile != null && cand.UnpackFiles.Count >= 2)
                {
                    var weitereBefunde = new List<(string Name, string Grund)>();
                    foreach (var sibling in cand.FindUnpackFiles(season, episode, effectiveHi))
                    {
                        if (string.Equals(sibling.Name, packFile.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            continue; // the file the gate just refused
                        }

                        // F-M686: a second member of the same container is fetched via the job as well
                        // — with the address handle that the search keeps on the candidate (F-M386).
                        Sources.ISourceEngine? eigeneQuelle = _sources.ByKey(
                            Api.Endpoints.Provenance.Name(cand.Provider));
                        byte[]? siblingBytes = eigeneQuelle is null
                            ? null
                            : (await eigeneQuelle.FetchAsync(
                                new Sources.SourceFetchRequest(
                                    string.IsNullOrEmpty(cand.Handle) ? "u:" + cand.Url : cand.Handle,
                                    MemberName: sibling.Name)
                                {
                                    Season = season,
                                    InFps = cand.ConvertFromFps,
                                    OutFps = cand.ConvertToFps,
                                },
                                ct).ConfigureAwait(false)).Bytes;
                        if (siblingBytes is { Length: 0 })
                        {
                            siblingBytes = null;
                        }
                        if (siblingBytes == null || siblingBytes.Length < 100)
                        {
                            continue;
                        }

                        // F-M388: the same correction the fetched candidate got — a gate must judge
                        // the file as it would be written, not as the archive happened to store it.
                        // F-M882: the cleanup is done by the entrance of the gates (`QaGateFailure`, via
                        // `ref`) — a copy of the same line stood here before.
                        string? siblingFail = QaGateFailure(ref siblingBytes);
                        if (siblingFail != null)
                        {
                            // F-M891: this member is a broken FILE as well — collect findings,
                            // do not overwrite. Before, only the last reason remained.
                            weitereBefunde.Add((sibling.Name, siblingFail));
                            gateFail = siblingFail;
                            continue;
                        }

                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] {File} [{Lang}] — next file of the same archive accepted: {Sibling} (first refused: {First})",
                            Path.GetFileName(mediaPath), lang, sibling.Name, gateFail);
                        // F-M891: the container is served for us — the broken files are
                        // not. Every measured finding now goes out as its own report, with the
                        // member name, so that the receiver knows which file is meant.
                        QueueReportForMember(cand, lang, mediaPath, item, ersterName, ersterBefund);
                        foreach ((string name, string grund) in weitereBefunde)
                        {
                            QueueReportForMember(cand, lang, mediaPath, item, name, grund);
                        }

                        bytes = siblingBytes;
                        packFile = sibling;
                        effectiveHi = sibling.HearingImpaired;
                        gateFail = null;
                        break;
                    }
                }

                if (gateFail != null)
                {
                    // Burned fetch (QA gate): the request was spent and nothing is kept.
                    summary.Reject("qa", isPack: IstSeasonPack(cand)); // F-M286 / F-M387 / F-M939 / F-M958
                    qaRejectedReleases.Add(cand.SubdlId); // burned fetch → memorized
                    // F-M893: the source belongs to the id — otherwise a tvst- or subsource
                    // number is later booked as SubDL and sent via the wrong reporting path.
                    qaRejectedSources[RemoteIdOf(cand)] = Api.Endpoints.Provenance.Name(cand.Provider);
                    qaRejectedSources[cand.SubdlId] = Api.Endpoints.Provenance.Name(cand.Provider);

                    // F-M450: keep the gate's own wording as the naked finding. The report is queued
                    // right here, at the end of the run that measured it — a verdict on delivered bytes
                    // reads the same on a second fetch, so waiting for one would confirm nothing.
                    string? gateFinding = BrokenSubtitleReports.FindingFromGateFailure(gateFail);
                    string kennung = RemoteIdOf(cand);
                    if (gateFinding != null && !string.IsNullOrEmpty(kennung))
                    {
                        // F-M450: a pack has many members and the report must say WHICH one is broken —
                        // otherwise the uploader has to guess. The member name is the one the gate
                        // actually measured; it goes into the finding, and the category is still read
                        // from the part before it. F-M961: it also travels as its own field, so the
                        // report key separates two broken members of the same pack.
                        if (packFile != null && !string.IsNullOrWhiteSpace(packFile.Name))
                        {
                            gateFinding += " ('" + packFile.Name + "')";
                        }

                        qaRejectedFacts[kennung] = new ReportFacts(kennung, gateFinding, cand.ReleaseName, packFile?.Name);

                        // F-M462 (operator order 10.11.2026): the finding is filed HERE, not at the end
                        // of the language walk. That flush only runs when NOTHING was saved for the
                        // language, so a verdict on candidate 1 died the moment candidate 2 was saved
                        // — a measured verdict does not improve by the episode being served by another
                        // upload. Same shape as the SDH filing (F-M460), and the ReportedUtc mark keeps
                        // the run-end pass from filing it twice.
                        if (Sources.SourceSwitches.ReportsBroken(cand.Provider, _config))
                        {
                            _qaFails.RecordSkippedCandidates(
                                item.Id.ToString(), lang, new[] { kennung },
                                Api.Endpoints.Provenance.Name(cand.Provider),
                                RejectReason.CandidateRejected,
                                new Dictionary<string, ReportFacts>
                                {
                                    [kennung] = qaRejectedFacts[kennung]
                                },
                                "qa");

                            foreach (var row in _qaFails.GetRows(item.Id.ToString(), lang))
                            {
                                if (row.ReportedAt == null
                                    && string.Equals(row.Kind, "qa", StringComparison.Ordinal)
                                    && string.Equals(row.SourceId, kennung, StringComparison.Ordinal))
                                {
                                    QueueReport(row);
                                }
                            }
                        }
                    }

                    if (_config.LogMode >= LogLevelMode.Verbose)
                    {
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] {File} [{Lang}] — QA reject {Release}: {Reason} (no usable file left in this archive)",
                            Path.GetFileName(mediaPath), lang, cand.ReleaseName, gateFail);
                    }

                    continue; // next candidate
                }

                // F-M296 (development): the auto-sync. Two settings act here.
                //
                // (1) WHICH TRACK the audio gates read. Both audio-reading gates used
                // to decode 0:a:0 with a comment defending the hard index; measured on
                // this library that picks the wrong track in ~9 % of (file, language)
                // cases — typically an Italian release whose first track is the dub.
                // The choice is by language now, unless the switch is off.
                //
                // (2) WHETHER the fetched subtitle is SHIFTED by the constant offset the
                // audio reports, and the original kept beside it. The shift happens
                // BEFORE the hash is computed, because the registered hash must describe
                // the file that lies on disk (user specification). A file whose offset
                // MOVES is never shifted.
                // F-M912: the first spoken track of the file is the reference — not the track in the
                // language of the subtitle. An English subtitle on a German audio track is
                // the normal case, and the fit used to run against the English track (if present).
                string audioMap = "0:a:0";
                var audioChoice = _config.QaDownloadFitFirstTrack
                    ? Qa.AudioTrackChoice.ChooseSpoken(_mediaSourceManager.GetMediaStreams(item.Id))
                    : Qa.AudioTrackChoice.Choose(_mediaSourceManager.GetMediaStreams(item.Id), lang);
                if ((_config.QaDownloadFitFirstTrack || _config.QaDownloadAudioTrackByLanguage) && audioChoice.TrackCount > 0)
                {
                    audioMap = "0:a:" + audioChoice.Position.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    // F-M309: WHICH audio track, WHICH subtitle — the two facts a Verbose reader
                    // needs to reproduce a fit. Gated on the fit switch, because with the fit off
                    // nothing reads the audio and a line claiming "fit reads track 2" would be a
                    // lie; the run-level "audio fit=on|off" is the Normal line. The default case
                    // (track 0 of N, no substitution) is as informative as a substitution — a
                    // reader reproducing a fit needs the track that was READ, not the exceptions.
                    if (_config.QaDownloadAutoSync)
                    {
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] {File} [{Lang}] — fit reads audio track {Pos} of {N} ({Reason}); subtitle {Sub}",
                            Path.GetFileName(mediaPath), lang, audioChoice.Position,
                            audioChoice.TrackCount, audioChoice.Reason,
                            cand.ReleaseName ?? "(unknown)");
                    }
                }

                string? ffmpegForDrift = null;
                if (_config.QaDownloadAutoSync)
                {
                    ffmpegForDrift = FfmpegTools.ResolvePath(_config, _logger);
                }

                // F-M307: the auto-sync — the ONE correction method. The offset is fitted as a
                // piecewise-constant function of time by exact DP; a constant offset is the
                // same fit with one segment, so the constant and the staircase cases cannot
                // disagree. The fit applies its own deploy rule (a correction must PROVE
                // itself against the audio), so a refusal here is a measurement, not a policy.
                // F-M388: these are the CORRECTED bytes (invisible cues dropped, renumbered), so the
                // file on disk, the hash computed just below and the text the gates saw are one artefact.
                byte[] writeBytes = bytes;
                string content = DecodeSrt(bytes, lang);
                string? unsyncPayload = null;
                // F-M318: does THIS candidate's refusal justify walking to the next one? Only a
                // verdict on the file does; a verdict on the audio (or a missing ffmpeg) would be
                // repeated identically for every candidate, so the walk stops after the save.
                bool huntForCorrection = false;
                string huntReason = "not measured";
                // F-M321: the refusal was "no proven gain" — the file is already the best version.
                bool goodAsDownloaded = false;
                if (_config.QaDownloadAutoSync)
                {
                    // F-M323 (operator order 08.10.2026): the auto-sync is a worker with a contract —
                    // it is handed the subtitle and hands back a status and its output. The run keeps
                    // the FILES (01/99) and the counters; the worker owns the outcome.
                    Qa.AutoSyncWorker.Outcome syncResult = await SyncMeasuredAsync(
                        mediaPath, content, audioMap, ffmpegForDrift, summary, ct,
                        item.Id.ToString("N", System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);

                    if (syncResult.Applied)
                    {
                        // F-M296: the CORRECTED file is written canonical (UTF-8, no BOM, LF) —
                        // the same form ComputeHash below describes. The ORIGINAL is kept
                        // untouched, exactly as fetched, as the one-entry archive (F-M306).
                        unsyncPayload = content;
                        writeBytes = ContentHashRegistry.EncodeCanonical(syncResult.Corrected);
                        content = syncResult.Corrected;
                        // F-M308, F-M913: "fitted" names the origin — the subtitle of the same
                        // file or the audio.
                        if (syncResult.ViaSubtitleReference)
                        {
                            summary.FittedToSubtitle++;
                        }
                        else
                        {
                            summary.FittedToAudio++;
                        }

                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] {File} [{Lang}] — auto-sync {Reason}",
                            Path.GetFileName(mediaPath), lang, syncResult.Reason);
                    }
                    else
                    {
                        // F-M323: the WORKER states what its refusal was. Deriving it here from the
                        // reason string is what the worker exists to end — the download reads a
                        // status, and the rules live in one place.
                        //
                        // F-M318: a verdict on the FILE keeps the hunt alive; a verdict on the audio
                        // or the tooling does not (the worker's CandidateSpecific).
                        huntForCorrection = syncResult.CandidateSpecific;
                        huntReason = syncResult.Reason;

                        // F-M321 (operator order 08.10.2026): "no proven gain" is the deploy rule
                        // DECLINING to move the file — nothing had to move, so the file as downloaded
                        // IS the good version of this language. The operator's order: no proven gain
                        // writes 01 AND 99, both the original. So it goes into the upper range (01,
                        // 02 …), advances the corrected counter, gets a byte-identical copy at 99, and
                        // ENDS the walk. Hunting on would spend the daily quota looking for a candidate
                        // that cannot beat a file the fit found nothing wrong with.
                        goodAsDownloaded = syncResult.AlreadyGood;
                        if (goodAsDownloaded)
                        {
                            // F-M321: no hunt, and the file is counted as ALREADY GOOD rather than as
                            // an alignment — the statistics measure successful auto-syncs only (F-M322).
                            huntForCorrection = false;
                            summary.AlreadyGoodAsDownloaded++;
                        }

                        // F-M323: the worker's own failures are counted on the run so its ROW can go
                        // red for a broken fit. Without this the row could only ever report the
                        // DOWNLOAD's failures — a network error on an unrelated file painted the
                        // alignment red, which is a claim the alignment never made.
                        if (syncResult.IsBroken)
                        {
                            summary.AutoSyncFailed++;
                        }

                        // F-M309: ONE branch, not two. The "ffmpeg not available" case had its own
                        // branch, but it called the same PerItem helper as the general one and was
                        // therefore gated by the same Verbose threshold — two branches, one
                        // outcome, and the split only suggested a policy that did not exist. A
                        // missing ffmpeg is reported ONCE per run by FfmpegTools.LogWarning
                        // regardless of the mode, which is where it is visible at Normal.
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] {File} [{Lang}] — auto-sync not applied: {Reason}",
                            Path.GetFileName(mediaPath), lang, syncResult.Reason);
                    }
                }

                // F-M882: the second cleanup stood here (F-M877). It is superfluous: the bytes
                // already come cleaned and canonical from the one place
                // (`PrepareFetchedBytes`), and the audio fit only changes times, not banner lines.
                // The hash thus still describes exactly the file that goes to disk.

                string contentHash = ContentHashRegistry.ComputeHash(content);

                // F-M1152 (Betreiber 23.12.2026: "Pruefen konnte man bestenfalls ob das srt es schon
                // mit genau der checksum da liegt und dann das doppelt schreiben verhindern"):
                // a fetch whose content already lies beside the media file in the CORRECTED block is
                // not written a second time. Measured 23.12.2026: the same German subtitle came out of
                // the archive twice and the run wrote `.deu.02.srt` next to a byte-identical
                // `.deu.01.srt` (both md5 f7e647842727f0849d1af3bc515eefce); the second file bought
                // nothing and Jellyfin listed both as the same language. The comparison is the CONTENT
                // hash and nothing else — a second file that really differs is still written, and the
                // reserved originals (51+) never count as the copy the operator already has.
                if (await IdenticalCorrectedSidecarAsync(contentHash, mediaPath, lang, effectiveHi, ct)
                        .ConfigureAwait(false) is { } schonDa)
                {
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe-D] NOT WRITTEN {File} [{Lang}] — the same content already lies there as {Existing} (same checksum, F-M1152); no second file, no second slot",
                        Path.GetFileName(mediaPath), lang, Path.GetFileName(schonDa));
                    // The existing file is named as the saved path on purpose: a run that was
                    // interrupted after the write and before the library refresh leaves the file
                    // UNSEEN by Jellyfin — the skip must not also skip the hand-over.
                    RememberSavedLibrary(item, schonDa);
                    ReportOutcome(item, ItemOutcome.Done);
                    continue;
                }

                // 13.09.2026 (user decision): F-M39 re-download skip REMOVED — the
                // seeder owns all pre-queue checks. The download action itself
                // still records the content hash below so the seeder's checks
                // keep working.

                try
                {
                    // F-M317 (operator order 08.10.2026): the SLOT now encodes WHICH KIND of file
                    // this is, and the two kinds number from opposite ends:
                    //
                    //   corrected ("aligned")          -> 01, 02, 03 … upward, its own counter
                    //   unprocessed (fit refused, or    -> 99, 98, 97 … downward
                    //   the fit switch is off)
                    //
                    // "Regardless of whether a corrected version exists" is the operator's own
                    // wording: an unprocessed file takes a reserved slot even when nothing was
                    // corrected beside it. So the reserved block is no longer only the home of the
                    // ORIGINAL OF a correction — it is the home of everything that was not aligned.
                    //
                    // The two counters are separate ON PURPOSE. With one shared counter an
                    // unprocessed file would consume slot 01 and push the next CORRECTED file to 02,
                    // while the rule the operator stated is that alignment starts at 01.
                    //
                    // Slot 1 = "<base>.<lang>.01.srt", further slots "<base>.<lang>.02.srt", …
                    // (F-M316, two digits) — Jellyfin lists every external file as its own
                    // selectable track, in the order the NAMES sort.
                    // F-M260: the name comes from the shared builder, so a name composed here is
                    // one SidecarNaming.Parse recognizes by construction. A hearing-impaired file
                    // gets the ".sdh" marker the reader demands — without it the file never counted
                    // as HI again and the F-M254 reader reported the variant as absent forever.
                    // F-M321 (operator order 08.10.2026): a "no proven gain" refusal is NOT
                    // "unprocessed" in that sense — the file needs no correction, so it is the good
                    // version of the language and takes the upper range (01, 02 …) like a corrected
                    // file. Its original is written at 99 as well (both are the same bytes).
                    // Only a refusal that says the file is WRONG (too few cues, a shift beyond the
                    // limit) keeps the reserved range, where it is a fallback the next run may beat.
                    bool alignedForNaming = unsyncPayload != null || goodAsDownloaded;
                    string? targetPath;
                    if (alignedForNaming)
                    {
                        // F-M333 (operator order 08.10.2026: "number the duplicate file sensibly"): the
                        // slot is planned against the files ACTUALLY in the directory, not counted from
                        // zero per run. The counter alone was correct while only MISSING languages were
                        // fetched — nothing could collide. With "Only missing languages" off the same
                        // language IS fetched over a file that is already there, and a per-run counter
                        // would hand out `.01` again: `AtomicWriteAsync` moves with `overwrite: true`,
                        // so the fetch the operator asked for would silently DESTROY the subtitle it
                        // was meant to sit beside. `PlanTarget` is the shared planner (F-M315) and
                        // returns the first free corrected slot; it never returns one above
                        // `CorrectedSlotMax`, so the reserved originals (51–99) stay untouched.
                        var namesHere = SidecarNamesInDirectory(Path.GetDirectoryName(mediaPath) ?? ".");
                        targetPath = namesHere == null
                            ? SidecarNaming.Build(mediaPath, lang, effectiveHi, correctedSlotCount + 1)
                            : SidecarNaming.PlanTarget(mediaPath, lang, effectiveHi, namesHere);
                    }
                    else
                    {
                        // Unprocessed: the file IS the original, so it lands in the reserved block
                        // itself. No corrected sibling is written beside it.
                        System.Collections.Generic.HashSet<string>? namesForSlot =
                            SidecarNamesInDirectory(Path.GetDirectoryName(mediaPath) ?? ".");
                        targetPath = namesForSlot == null
                            ? null
                            : SidecarNaming.PlanOriginalTarget(mediaPath, lang, effectiveHi, namesForSlot);
                        if (targetPath == null)
                        {
                            // All ten reserved slots taken, or the directory could not be listed.
                            // Refusing is the safe direction — an invented name would overwrite an
                            // unprocessed file already kept — but it is NOT silent: this is the one
                            // path where a fetched subtitle is not written at all.
                            summary.Failed++;
                            ReportOutcome(item, ItemOutcome.RealFailure);
                            LogUtil.PerItem(_config.LogMode, _logger,
                                "[Sub Scribe-D] SAVE REFUSED {File} [{Lang}] — not aligned and no free slot in the reserved range 51–99; nothing written",
                                Path.GetFileName(mediaPath), lang);
                            continue;
                        }
                    }

                    // (10.09.2026, user decision): per-run read-only guard — one cheap
                    // probe write per DIRECTORY (cached for the run) before the first real
                    // save. On a read-only share the probe fails once with a clear log line
                    // and every later save into that directory short-circuits BEFORE the
                    // API download/archive work, instead of failing write-by-write with a
                    // retry loop. Uploads are unaffected (they never write next to media);
                    // the .part probe mirrors the AtomicWriteAsync path it protects.
                    string targetDir = Path.GetDirectoryName(targetPath) ?? ".";
                    if (_readonlyDirs.Contains(targetDir))
                    {
                        summary.Failed++;
                        ReportOutcome(item, ItemOutcome.RealFailure);
                        LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe-D] SKIP {File} [{Lang}] — directory not writable: {Dir} (F-M89 read-only guard)", Path.GetFileName(mediaPath), lang, targetDir);
                        continue;
                    }

                    await AtomicWriteAsync(targetPath, writeBytes, ct).ConfigureAwait(false);

                    if (!alignedForNaming)
                    {
                        // F-M452: an original does not close the pair, so this release must not be
                        // fetched again on the next run — the memory makes the walk skip it BEFORE any
                        // download. Without this the open pair would re-fetch the same bad release
                        // every run and pay a quota unit for a verdict it already has.
                        _qaFails.RecordSkippedCandidates(
                            item.Id.ToString(), lang, new[] { cand.SubdlId },
                            source: Api.Endpoints.Provenance.Name(cand.Provider),
                            reason: "original kept — alignment refused", kind: "original");
                    }

                    // F-M306/F-M315: the untouched original is kept beside the corrected file.
                    //
                    // Until 07.10.2026 it was kept as a one-entry archive (`<name>.unsynced.zip`),
                    // which the operator could only reach by unpacking it himself. He ordered that
                    // replaced (07.10.2026): the original now lands as a LOOSE sidecar named
                    // `<base>.<lang>.51.srt` — numbered from 51 upward — which Jellyfin lists as
                    // its own selectable track, titled with the number. He also ordered the archive
                    // gone; archives already on disk are left exactly as they are.
                    //
                    // The name is the ONLY difference from a normal sidecar: same language token,
                    // same `.sdh` marker when the corrected file is the variant, no marker of its
                    // own (it is not forced — F-M315). The reserved block 51–99 keeps it away from
                    // the corrected files, which stop at slot 49.
                    //
                    // WATCH THE ENCODING. The bytes written are the ORIGINAL TEXT in the canonical
                    // form (F-M296: UTF-8, no BOM, LF), NOT the payload as fetched. Byte fidelity
                    // matters for the archive this replaces (it existed to be the uncorrected file
                    // bit for bit); a selectable track matters here, and — the decisive reason —
                    // the registry row written below hashes exactly these bytes, so the lock and
                    // the file on disk describe the same sequence. Writing the fetched style back
                    // would leave the row pointing at bytes that exist nowhere, and the duplicate
                    // guard would read the file as unknown and upload it.
                    //
                    // The row is the LOCK, and it is the SAME row the corrected file gets:
                    // MarkDownloaded. A downloaded row already counts as known content, so both
                    // readers stop at it without any new vocabulary — the seeder drops the file from
                    // the queue (IsContentKnown) and the uploader returns duplicate-content. Nothing
                    // had to be invented for this; every downloaded subtitle is treated this way
                    // today, and the original is a downloaded subtitle. Guarded by the dry-run flag
                    // like every other write (F-M287).
                    // F-M321 (operator order 08.10.2026): for a "no proven gain" file there is nothing
                    // to correct, so BOTH files are the original — the 01 file and the 99 file carry the
                    // same subtitle, and the 99 write REUSES the array that went to 01 rather than
                    // re-encoding the text. Only that makes them identical, and identity is what the
                    // operator asked for ("beide original"). (For a real correction the 99 copy is the
                    // ORIGINAL text and therefore differs from the corrected 01 file — unchanged.)
                    byte[]? reservedBytes = unsyncPayload != null
                        ? ContentHashRegistry.EncodeCanonical(unsyncPayload)
                        : (goodAsDownloaded ? writeBytes : null);
                    if (reservedBytes != null && !_config.DownloadDryRun)
                    {
                        try
                        {
                            // F-M317: the corrected file took its number from the corrected counter, and
                            // the slot it used is now ON DISK — SidecarNamesInDirectory must see it, or
                            // the original could be handed the same name.
                            System.Collections.Generic.HashSet<string>? names = SidecarNamesInDirectory(targetDir);
                            string? originalPath = names == null
                                ? null
                                : SidecarNaming.PlanOriginalTarget(mediaPath, lang, effectiveHi, names);

                            if (originalPath == null)
                            {
                                // Every reserved slot taken, or the directory could not be listed.
                                // Refusing is the safe direction: an invented name would overwrite
                                // an original already kept.
                                LogUtil.PerItem(_config.LogMode, _logger,
                                    "[Sub Scribe-D] original NOT kept for {File} [{Lang}] — no free slot in the reserved range 51–99",
                                    Path.GetFileName(mediaPath), lang);
                            }
                            else if (string.Equals(
                                         goodAsDownloaded ? contentHash : ContentHashRegistry.ComputeHash(unsyncPayload!),
                                         contentHash,
                                         StringComparison.Ordinal))
                            {
                                // F-M1153 (Betreiber 23.12.2026: "Auch das 5xer braucht nicht mehr
                                // gespeichert werden wenn es das 0xer schon so gibt"): the reserved
                                // copy is only worth its place when it holds DIFFERENT content. For a
                                // "no proven gain" file both files are the same bytes anyway (F-M321),
                                // and a fit that moved nothing produces the same text on both sides.
                                // Measured on the library 23.12.2026: 394 of 762 byte-identical
                                // groups were exactly this pair (.01 == .51), all pure weight. The
                                // corrected file keeps its registry row and its upload lock; the
                                // reserved row existed only to describe a file that no longer exists.
                                LogUtil.PerItem(_config.LogMode, _logger,
                                    "[Sub Scribe-D] original NOT kept for {File} [{Lang}] — the corrected file {Corrected} already holds exactly this content (same checksum, F-M1153)",
                                    Path.GetFileName(mediaPath), lang, Path.GetFileName(targetPath));
                            }
                            else
                            {
                                // F-M321: for a "no proven gain" file the reserved copy holds the SAME
                                // bytes as the corrected slot, so it hashes to the SAME content hash —
                                // which is the key of the registry row. One row therefore describes both
                                // files, and the later write below (the .01 one) names the path. That is
                                // the existing design rather than a new special case: identity is
                                // content-keyed, and a downloaded row is what locks a file against
                                // upload — so both files are locked by the one row.
                                string originalHash = goodAsDownloaded
                                    ? contentHash
                                    : ContentHashRegistry.ComputeHash(unsyncPayload!);
                                await AtomicWriteAsync(
                                    originalPath,
                                    reservedBytes!,
                                    ct).ConfigureAwait(false);

                                // The lock is the SAME row the corrected file gets: MarkDownloaded.
                                // A downloaded row is already "known content", and both readers ask
                                // IsContentKnown / the content hash before doing anything — the seeder
                                // drops the file from the queue and the uploader returns
                                // duplicate-content. No new vocabulary, no second mechanism.
                                // F-M769: origin and id of the source from one statement.
                                var herkunftOriginal = OriginOf(cand, _sources);
                                Registry.MarkAndFlush(() => Registry.MarkDownloaded(
                                    originalHash, mediaHash, lang, effectiveHi,
                                    fileName: Path.GetFileName(originalPath), path: originalPath,
                                    // F-M493 (measurement jf-test 15.11.2026: 5 of 24 kept originals
                                    // stood in the store without origin): the kept original is its
                                    // own row, so IT needs the mark — otherwise a later
                                    // upload does not know where the file belongs (F-M487), and "no reup per
                                    // source" (F-M489) does not see it.
                                    origin: herkunftOriginal.Origin,
                                    originId: herkunftOriginal.OriginId,
                                    subdlDownloadId: herkunftOriginal.Subdl,
                                    tvSubtitlesDownloadId: herkunftOriginal.Tvst,
                                        osDownloadId: herkunftOriginal.Os, ssDownloadId: herkunftOriginal.Ss,
                                    moviesubtitlesDownloadId: herkunftOriginal.Msub));

                                if (_config.LogMode >= LogLevelMode.Verbose)
                                {
                                    LogUtil.PerItem(_config.LogMode, _logger,
                                        "[Sub Scribe-D] original kept as {Path} — locked against upload (F-M315)",
                                        Path.GetFileName(originalPath));
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            // The corrected file is already on disk and correct — a failure to
                            // keep the original must not undo it, but it must be visible.
                            _logger.LogWarning(ex,
                                "[Sub Scribe-D] could not keep the unsynchronized original for {File}",
                                Path.GetFileName(targetPath));
                        }
                    }

                    Registry.MarkAndFlush(() => Registry.PatchMediaMetadata(mediaHash, resolvedImdb, season, isSeries ? episode : null, null, resolvedTmdb));
                    // F-M260: the real flag, not the hard-coded false it used to be. A
                    // hearing-impaired file recorded as hi=false made the HI reader (F-M254) ask
                    // for a variant that was already on disk, run after run.
                    // F-M670: the id of the finding stands as `subdlDownloadId` on the mark (Matrix
                    // `SourceId`) — the second place (`embeds.SubdlId`/`sidecars.SubdlId`) has been dropped.
                    // F-M769: origin and id of the source from one statement.
                    var herkunft = OriginOf(cand, _sources);
                    Registry.MarkAndFlush(() => Registry.MarkDownloaded(
                        contentHash, mediaHash, lang, effectiveHi,
                        Path.GetFileName(targetPath), targetPath,
                        // F-M486: the origin moves into the store — source and its own id.
                        // Without it a later upload would not know where this finding belongs (F-M487).
                        // F-M493: passed by name, so that all four writing sites look the same.
                        origin: herkunft.Origin,
                        originId: herkunft.OriginId,
                        // F-M488: and additionally into the source's and direction's own field.
                        subdlDownloadId: herkunft.Subdl,
                        tvSubtitlesDownloadId: herkunft.Tvst,
                                        osDownloadId: herkunft.Os, ssDownloadId: herkunft.Ss,
                        moviesubtitlesDownloadId: herkunft.Msub));
                    _qaFails.RecordSuccess(item.Id.ToString(), lang); // A real save resets the QA counter

                    // F-M491 (operator order 15.11.2026: "a found one that meets the significance
                    // (with auto sync, otherwise just downloaded) counts as successfully downloaded"):
                    // with auto-sync only a version that passed the significance is successful.
                    // A kept original version is downloaded — the file is there, after all —, but
                    // not successful; the pair thus stays open (F-M452). With auto-sync off there is
                    // no fit and therefore no difference: every fetch counts.
                    // F-M759: a zip is a season pack. If the bytes come from an archive, the
                    // first episode served counts ONE season pack, and the further episodes from the same
                    // archive count nothing at all — neither as a pack nor as a subtitle.
                    // F-M832 (measured 30.11.2026): the significance decides HOW a finding counts — not
                    // WHETHER it counts. Before, a container whose only served episode was saved
                    // but did not pass the audio fit fell into NO counter at all (the pack counter
                    // requires success, and the branch below was unreachable for containers): the
                    // file lay on disk, and the balance said "0 saved". Now every
                    // saved finding counts exactly once — without significance in its own pot, with
                    // significance as a season pack (once per archive, F-M759) or as a subtitle.
                    bool erfolg = !_config.QaDownloadAutoSync || alignedForNaming;
                    if (!erfolg)
                    {
                        summary.DownloadedWithoutSignificance++;
                    }
                    // F-M988: the fetch was counted above (ZaehleAbruf) — nothing is counted
                    // here any more. Otherwise a fetched and saved candidate would count twice, and
                    // the save would depend on success again.

                    // F-M594: the same handle as with the HI version — the interval is the slot before the
                    // next fetch, not a pause after the save.
                    RememberSavedLibrary(item, targetPath); // F-M473
                    ReportOutcome(item, ItemOutcome.Done);
                    // F-M472: this save came out of a season pack, and the archive holding the other
                    // episodes of the SAME release is already here. Remember the cover so the run
                    // loop can put those episodes right after this one.
                    RememberPackCover(item, season, episode, cand);
                    savedCount++;
                    // F-M317: only an ALIGNED file advances the corrected counter. An unprocessed
                    // file already took its number from the reserved block and must not consume a
                    // corrected slot.
                    if (alignedForNaming)
                    {
                        correctedSlotCount++;
                        correctedSaved++;
                        savedAny = true;
                    }
                    else
                    {
                        // F-M318: the refusal is MEMORIZED as a download (the file IS kept) but it is
                        // NOT a "best" — so `savedAny` stays false here on purpose, and the walk keeps
                        // hunting for a candidate whose correction proves itself.
                        refusalsThisRun++;

                        // ...but only a verdict about the FILE is worth another download. A verdict
                        // about the audio or the tooling ("ffmpeg not available") would be repeated
                        // word for word for every candidate, so the walk ends after this save instead
                        // of spending the daily quota to reach an identical answer.
                        //
                        // GATED ON THE AUTO-SYNC BEING ON (operator order 08.10.2026): with the
                        // Auto-Sync OFF there is no fit and therefore no verdict at all — nothing was
                        // measured, so nothing can be "a reason no other candidate can change".
                        // Without this gate the abandon fired on the FIRST candidate of every
                        // language (huntForCorrection starts false and only a fit ever sets it), so a
                        // run with the Auto-Sync off pulled exactly ONE candidate per language and
                        // stopped. The operator's rule for that mode: the walk pulls n candidates
                        // (the configured correction attempts) through the active quality gates and
                        // keeps them as 99, 98, 97 … — n comes from the text field, and the walk's
                        // own limit below is what ends it.
                        if (_config.QaDownloadAutoSync && !huntForCorrection)
                        {
                            correctionHuntAbandoned = true;
                            LogUtil.PerItem(_config.LogMode, _logger,
                                "[Sub Scribe-D] {File} [{Lang}] — correction hunt abandoned after {N} candidate(s): the fit refused for a reason no other candidate can change ({Reason})",
                                Path.GetFileName(mediaPath), lang, refusalsThisRun, huntReason);
                        }
                    }
                    if (_config.LogMode >= LogLevelMode.Verbose)
                    {
                        // F-M551 (operator question 16.11.2026: "And download now also shows the
                        // source in the log?"): no, it did not — the line named release, SubDL name,
                        // author and ids, but not the source the file came from. Now it stands
                        // directly behind SAVED, as with the upload.
                        LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe-D] SAVED {Source} {Path} (lang={Lang}, score {Score}, release {Release}, subdl={ScribeName}, author={Author}, imdb={Imdb}, tmdb={Tmdb}) for {File}",
                            Api.Endpoints.Provenance.Name(cand.Provider),
                            Path.GetFileName(targetPath), lang, Score(cand, videoBase), cand.ReleaseName,
                            string.IsNullOrEmpty(cand.OriginalName) ? "—" : cand.OriginalName,
                            string.IsNullOrEmpty(cand.Author) ? "—" : cand.Author,
                            resolvedImdb ?? "—", resolvedTmdb ?? "—", Path.GetFileName(mediaPath), savedCount);
                    }

                    // F-M42b + F-M241: the hearing-impaired variant, from the SECOND search's own
                    // pool. This block sits BEFORE the corrected-file break on purpose — it used to sit
                    // after it, and with the walk ending at the first save the break always fired
                    // first, so the block was unreachable and no HI variant was ever fetched
                    // (measured: zero "SAVED HI variant" lines in every log). The HI candidate
                    // comes from the hi=1 search, not from the regular pool: the two pools share
                    // no releases (measured on tt0448694), so picking from the regular list could
                    // only ever find what the unfiltered response happened to mix in.
                    // F-M260: `effectiveHi` also guards this — when the file we just saved WAS
                    // the pack's hearing-impaired entry, the HI variant is already on disk. The old
                    // condition (`!cand.HearingImpaired`) missed exactly that case, because a pack's
                    // header flag can be false while every file inside it is true.
                    if (_config.DownloadHearingImpaired && !effectiveHi)
                    {
                        await RunHiPoolAsync(asMainTrack: false).ConfigureAwait(false);
                    }

                    // F-M319 (operator order 08.10.2026): the walk ends after the FIRST corrected file.
                    // The "best X per language" setting is gone, so there is no count left to compare
                    // against — what remains is the rule the setting's default always expressed: one
                    // corrected file per language. An unprocessed file is a FALLBACK and does NOT end
                    // the walk; only a proven correction does.
                    if (correctedSaved >= 1)
                    {
                        // F-M255: name the candidates this stop leaves untried — otherwise they are
                        // absent from the record although the next run will walk them.
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] {File} [{Lang}] — corrected file saved; {N} lower-ranked candidate(s) not tried this run",
                            Path.GetFileName(mediaPath), lang,
                            Math.Max(0, ranked.Count - attempts));

                        break;
                    }

                    // F-M318: a refusal no other candidate can change ends the hunt here. Continuing
                    // would download every remaining candidate to receive the same refusal word for
                    // word, while each one still costs daily quota and writes another unprocessed file
                    // — up to ten of them for one episode.
                    //
                    // F-M494 (measurement 15.11.2026): a refusal word comes from ONE source and says
                    // nothing about the other. With tvsubtitles-first, 27 episodes delivered exactly one
                    // tvst hit each, and the abort after its fit ended the search for the
                    // language before SubDL had even been asked: 6 significant, 19 kept as original,
                    // 1 rejected — no SubDL line in the log. As long as among the not yet
                    // tried candidates (`ranked.Skip(attempts)`) one from the OTHER source
                    // stands, the search therefore continues for that source: the abort is
                    // withdrawn and the refusal counter it was based on is set to 0 —
                    // thus the second endpoint gets its own attempt. Only when no other
                    // source is left does the run end as before.
                    if (correctionHuntAbandoned)
                    {
                        var offeneAndereQuelle = ranked.Skip(attempts).Where(x => x.Cand.Provider != cand.Provider).ToList();
                        if (offeneAndereQuelle.Count == 0)
                        {
                            break;
                        }

                        correctionHuntAbandoned = false;
                        refusalsThisRun = 0;
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] {File} [{Lang}] — correction hunt continues on {Other}: the refusal came from {Source}, {N} candidate(s) of the other source are still untried (F-M494)",
                            Path.GetFileName(mediaPath), lang,
                            Api.Endpoints.Provenance.Name(offeneAndereQuelle[0].Cand.Provider),
                            Api.Endpoints.Provenance.Name(cand.Provider),
                            offeneAndereQuelle.Count);
                    }

                    // No break here. There used to be an unconditional one at this point, which
                    // made the whole setting dead: the loop ended after the FIRST save no matter
                    // what KeepBestPerLanguage said, so the numbered slots ("name.en.2.srt") were
                    // never written and the GUI option had no effect (F-M242). The break above is
                    // the only exit, and it is what implements the setting.
                }
                catch (Exception ex)
                {
                    summary.Failed++;
                    ReportOutcome(item, ItemOutcome.RealFailure);
                    _logger.LogError("[Sub Scribe-D] WRITE FAILED {File} [{Lang}]: {Msg}", Path.GetFileName(mediaPath), lang, ex.Message);
                    break; // IO error — retrying another candidate won't help
                }
            }

            // Run end (before the next language starts): remember the burned releases so the next run
            // walks FRESH candidates.
            //
            // F-M320 (operator order 08.10.2026): the failed-run counter and its give-up are GONE
            // here. It counted every saveless run of a (item, language) pair and closed the pair after
            // DownloadQaRetryLimit of them — the same give-up the operator removed, one layer up, and
            // it closed a pair on GATE rejections, which are now explicitly not a budget. The counter
            // itself survives for the FIT (F-M318 uses its value as the refusal budget), so it is no
            // longer incremented on gate rejections: RecordSkippedCandidates below is what remembers
            // this run's discards, and it is keyed by release id, which is the grain that matters.
            if (!savedAny && attempts > 0)
            {
                if (qaRejectedReleases.Count > 0)
                {
                    _qaFails.RecordSkippedCandidates(
                        item.Id.ToString(), lang, qaRejectedReleases, string.Empty,
                        RejectReason.CandidateRejected,
                        qaRejectedFacts, "qa", qaRejectedSources);

                    // F-M450: a gate verdict is a MEASUREMENT of the file, not a guess — the same
                    // bytes will read the same way next run. So the report goes out now, in this
                    // run's flush, instead of waiting for a second sighting that would only confirm
                    // what was already counted. (Only "no bytes returned" still waits, because there
                    // a provider hiccup is plausible.)
                    if (Sources.SourceSwitches.ReportsBroken(MainSearchSource, _config))
                    {
                        foreach (var row in _qaFails.GetRows(item.Id.ToString(), lang))
                        {
                            if (Sources.SourceSwitches.ReportsBroken(row.Source, _config)
                                && row.ReportedAt == null
                                && string.Equals(row.Kind, "qa", StringComparison.Ordinal)
                                && qaRejectedSources.TryGetValue(row.SourceId, out string? quelle)
                                && string.Equals(quelle, row.Source, StringComparison.Ordinal))
                            {
                                QueueReport(row);
                            }
                        }
                    }

                    if (_config.LogMode >= LogLevelMode.Verbose)
                    {
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] {File} [{Lang}] — run ended without save; {N} download(s) memorized, next run takes fresh candidates",
                            Path.GetFileName(mediaPath), lang, qaRejectedReleases.Count);
                    }
                }
            }

            // F-M476: the regular pool ended without a proven save. Before the language is declared
            // unavailable, the hearing-impaired pool gets its turn as a MAIN track — the same walk, the
            // same gates, the same fit; the files keep their SDH lines and carry the HI marker.
            if (!savedAny && _config.DownloadHearingImpaired)
            {
                savedAny = await RunHiPoolAsync(asMainTrack: true).ConfigureAwait(false);
            }

            if (savedAny)
            {
                closedLangs.Add(lang); // F-M88c: language saved = terminal
            }
            else if (ranked.Count > 0)
            {
                summary.NotAvailable++;
                ReportOutcome(item, ItemOutcome.NotAvailable);
                if (_config.LogMode >= LogLevelMode.Verbose)
                {
                    LogUtil.PerItem(_config.LogMode, _logger,"[Sub Scribe-D] {File} [{Lang}] — no candidate passed checks (F-M46), language marked not-available",
                        Path.GetFileName(mediaPath), lang);
                }
            }
        }

        // F-M283 (user decision 02.10.2026): the completion mark is GONE. This block used to decide
        // whether to WRITE one, and that decision was a third reading of the same question — it asked
        // `MissingTokens` (disk only) while the reader above asked disk plus the stored variant
        // verdict, so the two disagreed on exactly the case that mattered: a variant embedded in the
        // container. The withhold refused the mark, the item stayed due, and the regular subtitle was
        // re-fetched on every pass.
        //
        // Nothing is settled here any more, so there is nothing to report as withheld or complete:
        // the open-pair question at the top of the run is the only answer, and it is asked fresh
        // every time. What this spot still reports is the outcome of the search itself — a language
        // whose candidates were all rejected and whose QA budget is spent is closed for this cycle,
        // which is informative, not a give-up (F-M42b: no expiry, no retry budget as a brake).
        //
        // F-M510 (finding 15.11.2026, first movie run on jf-test — NOT changed, decision open):
        // the line says "closed by the QA budget", but `closedLangs` has exactly TWO sources — the
        // exit "not available" above and the branch `if (savedAny)` below. In a dry run the
        // dry-run branch sets `savedAny = true` (F-M22, "would have saved") and thus runs into the same
        // branch: the language counts as closed although NOTHING was loaded and no QA gate was asked.
        // Measured in the run 22:12: store without a single `rejected_candidates` line for the movie,
        // run balance "1 would have saved … 0 lang not available" — and still this line with "1".
        // Whoever reads "QA budget" here looks for a QA error counter that does not exist. What the line
        // means is "this language is done for this run" (would-save, saved or not
        // available); the reason stands in the line one level up.
        if (!_stopRunNoSources && missing.Count > 0 && missing.All(l => closedLangs.Contains(l)))
        {
            LogUtil.PerItem(
                _config.LogMode,
                _logger,
                "[Sub Scribe-D] {File} — {Count} language(s) closed by the QA budget this run; nothing left to search",
                Path.GetFileName(mediaPath),
                missing.Count);
        }
    }

    /// <summary>
    /// F-M257: writes this file's embedded tracks into the registry as observations.
    /// <para>
    /// The download pipeline already holds the streams for its presence check (F-M246) and asks the
    /// registry for the HI verdict (F-M254) — but on an install with <c>UploadEnabled=false</c>
    /// nothing had ever written that area, so the verdict was always "absent". This closes the gap on
    /// the read side's own doorstep rather than relying on the uploader having run.
    /// </para>
    /// <para>
    /// An existing verdict is never overwritten (<see cref="ContentHashRegistry.ObserveEmbed"/>),
    /// and a failure changes nothing about the download: an observation is an improvement, not a
    /// precondition.
    /// </para>
    /// </summary>
    /// <param name="item">Jellyfin item.</param>
    /// <param name="mediaHash">Media content hash, or null when unknown.</param>
    /// <returns>Number of rows created or changed.</returns>
    private int ObserveEmbeddedFacts(BaseItem item, string? mediaHash)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return 0;
        }

        try
        {
            var streams = _mediaSourceManager.GetMediaStreams(item.Id);
            var tracks = Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.EmbeddedTracks(streams);

            // F-M263: the gate's own verdict no longer needs to be merged in here. The seeder runs the
            // gate before the queue decision and records its result in the REGISTRY; this pass reads
            // the stream list, which is Jellyfin's CACHED snapshot and can therefore still report the
            // old tag for a container corrected in the same cycle. That is why this pass only ADDS
            // what it can read (ObserveEmbed never overwrites an existing row), while the corrected
            // language is already stored — and the coverage check reads it from there.
            int written = 0;
            foreach (var (subPos, lang, hi, forced) in tracks)
            {
                if (Registry.ObserveEmbed(mediaHash, subPos, lang, hi, forced))
                {
                    written++;
                }
            }

            return written;
        }
        catch (Exception ex)
        {
            LogUtil.Detail(_config.LogMode, _logger, "[Sub Scribe-D] embedded facts not recorded: {Msg}", ex.Message);
            return 0;
        }
    }


    private IEnumerable<string> EmbeddedPresentLanguagesOf(BaseItem item)
    {
        if (!_config.DownloadOnlyMissing)
        {
            return Enumerable.Empty<string>();
        }

        return Jellyfin.Plugin.SubScribe.Registry.SidecarNaming
            .EmbeddedPresentLanguages(_mediaSourceManager.GetMediaStreams(item.Id));
    }

    /// <summary>
    /// F-M282 (user decision 02.10.2026): the subtitle DATA this run must deliver for this file —
    /// the regular subtitle of each configured language, plus its variant when the HI switch is on.
    /// <para>
    /// This replaces <c>RequiredTokens</c>. It is a pure projection of the configuration, and pairs
    /// carry the hearing-impaired property structurally: turning the switch on ADDS the variant
    /// pairs, so an item that already has its subtitles simply becomes due for the variant, and
    /// turning it off removes them so nothing has to be cleaned up.
    /// </para>
    /// </summary>
    /// <param name="targets">Configured target languages.</param>
    /// <returns>One pair per required file.</returns>
    private List<Jellyfin.Plugin.SubScribe.Registry.SubtitleRef> RequiredPairs(IReadOnlyList<string> targets)
        => Jellyfin.Plugin.SubScribe.Registry.SubtitleRef
            .Required(targets, _config.DownloadHearingImpaired);

    /// <summary>
    /// F-M282: which required PAIRS have no evidence for this file.
    /// <para>
    /// Read through the one shared reader (<see cref="Jellyfin.Plugin.SubScribe.Registry.SubtitleCoverage"/>),
    /// so this answer and the coverage question at the top of the run can never be fed different
    /// evidence — which is precisely how a complete item used to keep looking due.
    /// </para>
    /// </summary>
    /// <param name="targets">Configured target languages.</param>
    /// <param name="mediaPath">Media file path.</param>
    /// <returns>Pairs without evidence.</returns>
    /// <summary>F-M44 weighted release score: group match × WeightGroup + token overlap × WeightToken + min(dl,500) × WeightDownload.</summary>
    /// <summary>
    /// (15.09.2026): MAIN = v1 id search (GET /api/v1/subtitles by
    /// imdb/tmdb + season/episode — episode-exact server-side, live-verified).
    /// BACKUP = v2 filename batch (POST /api/v2/files/search), only when the
    /// id search yields nothing (or the item carries no id). v2 id search is
    /// retired as a search path (its season/episode params are ignored
    /// server-side); the similarity ranking is token-based and episode-blind.
    /// Returns (candidates, usedFilenameFallback, thresholdPassCount); null only
    /// when the search did not complete (429/5xx/403 — run must stop, F-M48).
    /// </summary>
    /// <param name="missing">Regular subtitle pairs without evidence — drives the <c>hi=0</c> search.</param>
    /// <param name="variantMissing">Variant pairs without evidence — drives the <c>hi=1</c> search.</param>
    /// <param name="summary">Run summary.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<(List<SubtitleCandidate>? Candidates, bool UsedFilenameFallback, int ThresholdPassCount, List<SubtitleCandidate> HiCandidates)> RunV2SearchAsync(
        BaseItem item, string mediaPath, string? imdbId, string? tmdbId, int season, int episode, List<string> missing, List<string> variantMissing, DownloadRunSummary summary, CancellationToken ct)
    {
        string filename = Path.GetFileName(mediaPath);
        string langs = string.Join(",", missing);
        var noHi = new List<SubtitleCandidate>();

        // F-M937: the year belongs in the search term. Without it the run asks only the name, and a
        // name like "Matrix" gets the site ten foreign titles (measured 09.12.2026: the search
        // answered with "matrix-runs-on-windows-xp", "matrix-dezionized", "the-matrix-1999" — the
        // right page was missing in the first three). With the year it names "the-matrix" in second place.
        int? suchJahr = (item as Movie)?.ProductionYear;

        // F-M497 (operator order 15.11.2026: "If subdl is not configured -> skip subdl
        // download"): without an API key there is no search of the main search. It drops out of the chain
        // instead of ending the run with a 403 on its first call (that was the old reflex: the
        // key was missing, so the whole run died). The other source keeps running; the line
        // names the reason exactly once per file.
        // F-M769: "does what this source needs exist" is a capability of the main search, not a
        // configuration field with its name.
        if (_sources.MainSearch?.Capabilities.ReadyForDownload != true)
        {
            LogUtil.PerItem(_config.LogMode, _logger,
                "[Sub Scribe-D] {File} — SubDL skipped — not configured (required for SubDL only)",
                filename);
            return (new List<SubtitleCandidate>(), false, 0, new List<SubtitleCandidate>());
        }

        // ---- Main: v1 id search (episode-exact, server-side verified) ----
        // (15.09.2026): v2 id-search ignores season/episode server-side
        // (live: BCS S02E01 query returned 30 candidates incl. S06 packs and
        // The Simpsons); v1 filters episode-exact. Early-stop is fed by
        // DownloadBudget.SearchEarlyStopThreshold (F-M95), derived from the ONE correction-attempts
        // setting (operator order 08.10.2026): the search must never fetch fewer candidates than the
        // Auto-Sync may pull, nor more than it will discard.
        // F-M45 (operator order 08.10.2026): the title rung is gone with the switch, so this is an
        // id search or nothing. An item that lost its ids after the ladder (the TMDB fetch above
        // needs one to begin with; directed fires skip the ladder) must not be searched by name —
        // the wording names the fact instead of a fallback that no longer exists.
        if (string.IsNullOrWhiteSpace(imdbId) && string.IsNullOrWhiteSpace(tmdbId))
        {
            LogUtil.PerItem(_config.LogMode, _logger,
                "[Sub Scribe-D] MAIN (v1 id) skipped {File} — no TMDB/IMDb ID resolvable, no title search (F-M45)",
                filename);
        }
        else
        {
            // F-M241 (user decision 28.09.2026): TWO searches, one per side of the HI split.
            // The API filters this server-side (&hi=0 / &hi=1) and the two pools do not overlap
            // (measured on tt0448694: 13 regular, 30 HI, zero shared releases), so a single
            // unfiltered search returned a MIXTURE in which the regular slot and the HI slot had
            // to be sorted out of one list — and the regular slot's ranking depended on how many
            // HI releases the response happened to contain. The HI search only runs when the HI
            // switch asks for it, so a user who does not want HI variants pays exactly one search,
            // as before.
            // F-M95/F-M331: the search's width IS the single correction-attempts setting — the same
            // number that bounds the walk. One setting, two effects: how many candidates per language
            // are searched, and how many the Auto-Sync may pull before it gives up.
            int earlyStop = DownloadBudget.SearchEarlyStopThreshold(
                _config.DownloadQaRetryLimit);
            // F-M282: the regular search runs only when a REGULAR file is open. When the variant is
            // the only thing missing, `langs` is empty and this call would be a search for nothing —
            // worse, it used to be the call that re-fetched a subtitle already on disk.
            // F-M686: the search goes to the SOURCE — as a job of the engine, with everything this run
            // knows about the title. What stays here is the language of this line: which pages of the
            // pool are asked (hi=0 here, hi=1 below) is a statement of the run.
            var mainAnswer = langs.Length == 0
                ? Sources.SourceSearchAnswer.Empty
                : await SourceSearchAsync(
                    MainSearchSource,
                    SearchRequestFor(
                        imdbId, tmdbId, filename, item is Episode, season, episode,
                        missing, hearingImpaired: false, wantsPack: false, earlyStop, year: suchJahr,
                        seasonMissTtl: _seasonMissTtl),
                    ct).ConfigureAwait(false);
            if (mainAnswer is null)
            {
                return (null, false, 0, noHi); // 429/5xx/403 → stop the run
            }

            var main = mainAnswer.Candidates
                .Select(c => CandidateOf(c, MainSearchSource))
                .ToList();

            // F-M529: hits whose field shape SubDL's own docs do not allow (e.g. framerate
            // as a decimal 23.98) have already been discarded in the client. The counter goes into the
            // final line of the run, so that the number is visible without anyone having to go into the debug log.
            summary.Reject("format-api", _api.LastRejectedByFormat, fetched: false); // F-M939 / F-M958

            // F-M531: hand over the prepared reports — only when the switch is on (the same as
            // for broken subtitles, F-M450) and only with a report id. A failure changes nothing
            // about the run: the report is a side matter, the subtitle is rejected anyway.
            //
            // F-M687: the report is a JOB to the engine (ReportAsync). BOOKKEEPING (stays): the
            // pre-noted ids come from the queue of the search path itself (`TakeFormatReports`
            // of the client) — the source is thus that of the search path, and the key says which
            // engine that is. No name comparison, but a statement about the origin of the number.
            foreach (var meldung in _api.TakeFormatReports())
            {
                if (!Sources.SourceSwitches.ReportsBroken(MainSearchSource, _config))
                {
                    break;
                }

                var answer = await ReportToSourceAsync(
                    Api.Endpoints.Provenance.Name(MainSearchSource),
                    meldung.NId,
                    ReportKinds.Of(meldung.Category),
                    meldung.Comment,
                    ct).ConfigureAwait(false);
                if (answer.Outcome == Sources.SourceOutcome.Accepted)
                {
                    summary.Reported++;
                }
                else if (answer.Outcome == Sources.SourceOutcome.Busy)
                {
                    // F-M687: "busy" (429) is NO verdict — the line stays open and the
                    // next run reports again, exactly as before.
                    summary.ReportsDeferred++;
                }
                else
                {
                    LogUtil.Detail(_config.LogMode, _logger,
                        "[Sub Scribe-D] report for {NId} not accepted ({Reason}) — no verdict, nothing recorded",
                        meldung.NId, answer.Reason ?? "?");
                }
            }

            if (variantMissing.Count > 0 && _config.DownloadHearingImpaired)
            {
                // Second search, fed from the VARIANT pairs only. A failure here must NOT lose the
                // regular candidates: the HI variant is a bonus (F-M42b), the regular subtitle is the
                // actual target, so an error only means "no HI pool this run".
                //
                // The language list is `variantMissing`, never `missing`: sending the regular list
                // asked SubDL for the regular side of a language whose variant was missing, and the
                // result was a regular subtitle fetched over the file already on disk.
                var hiLangs = string.Join(",", variantMissing);
                var hiAnswer = await SourceSearchAsync(
                    MainSearchSource,
                    SearchRequestFor(
                        imdbId, tmdbId, filename, item is Episode, season, episode,
                        variantMissing, hearingImpaired: true, wantsPack: false, earlyStop, year: suchJahr,
                        seasonMissTtl: _seasonMissTtl),
                    ct).ConfigureAwait(false);
                var hi = hiAnswer?.Candidates
                    .Select(c => CandidateOf(c, MainSearchSource))
                    .ToList();
                summary.Reject("format-api-hi", _api.LastRejectedByFormat, fetched: false); // F-M529 / F-M958
                if (hi != null && hi.Count > 0)
                {
                    noHi = hi.Where(c => c.Language != null && variantMissing.Contains(c.Language, StringComparer.OrdinalIgnoreCase)).ToList();
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe-D] HI search {File} [{Langs}] — {N} hearing-impaired candidates (separate pool, F-M241)",
                        filename, hiLangs, noHi.Count);
                }
                else if (hi == null)
                {
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe-D] HI search {File} — failed this run; regular candidates kept (F-M241)", filename);
                }
            }

            if (main.Count > 0)
            {
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[Sub Scribe-D] MAIN (v1 id) {File} [{Langs}] — {N} candidates (episode-exact)",
                    filename, langs, main.Count);
                return (main, false, 0, noHi);
            }

            LogUtil.Detail(_config.LogMode, _logger, "[Sub Scribe-D] MAIN (v1 id) {File} — no candidates → filename fallback", filename);
        }

        // V2 filename batch backup REMOVED — the MAIN v1 search already
        // Covers the title anchor (soft mode). No-candidates here means
        // the item is genuinely without results on SubDL.
        return (new List<SubtitleCandidate>(), false, 0, noHi);
    }

    /// <summary>
    /// Candidate download dispatcher. v2 candidates carry an nId →
    /// GET /api/v2/subtitles/{nId}/download?format=file (Bearer). v1-style zip
    /// urls (backup unpack_files already carry ready single-file urls on
    /// dl.subdl.com) → legacy DownloadSubtitleFileAsync with the url prefix logic.
    /// </summary>
    /// <summary>
    /// F-M215: downloads the single file of a candidate that belongs to <paramref name="season"/>/
    /// <paramref name="episode"/>.
    /// <para>
    /// F-M260: also reports WHERE the bytes came from, because a season or range pack carries one
    /// file per episode and EACH of those files states its own hearing-impaired flag — independently
    /// of the pack's own header, which is often the opposite of its contents (measured on
    /// <c>Mo.S01.WEBRip.x265-ION265</c>: header <c>hi=false</c>, all 8 files <c>hi=true</c>). That
    /// per-file flag was parsed and then never read, so a hearing-impaired file was saved as a plain
    /// <c>.srt</c> and recorded as <c>hi=false</c>. Since <c>SidecarNaming.IsHearingImpairedToken</c>
    /// accepts only <c>sdh</c>, such a file never counted as hearing impaired again — the F-M254 HI
    /// reader kept answering "absent" for a variant that was sitting on disk.
    /// </para>
    /// </summary>
    /// <param name="cand">Candidate to fetch.</param>
    /// <param name="season">Wanted season (0 = none).</param>
    /// <param name="episode">Wanted episode (0 = none).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The bytes, and the source they came from (null source = the candidate as a whole).</returns>
    /// <summary>
    /// F-M388 (operator order 02.11.2026): every candidate leaves here with its invisible cues
    /// already gone. A cue that is on screen for a millimetre of time is dropped and the file is
    /// renumbered — the same rule the upload side has had since F-M382 — instead of the file being
    /// convicted by a gate for carrying one.
    /// <para>
    /// It happens HERE, before the gates and long before the write, because the state hash must
    /// describe the file that gets written. <c>writeBytes</c> starts as these very bytes and
    /// <c>ComputeHash</c> describes the normalized text; if the correction came later, the hash would
    /// describe a file that exists nowhere on disk.
    /// </para>
    /// </summary>
    /// <param name="cand">Candidate being fetched (only for the log line).</param>
    /// <param name="season">Wanted season.</param>
    /// <param name="episode">Wanted episode.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The fetched payload, corrected.</returns>
    /// <summary>F-M464: the bytes of one candidate attempt together with the verdict that produced
    /// them. Payload and outcome cannot be separated, so no stage can quote someone else's status.</summary>
    private sealed record CandidateAttempt(byte[]? Bytes, SubtitleUnpackFile? PackFile, DownloadOutcome Outcome);

    /// <summary>
    /// F-M471 (operator order 12.11.2026: "Always the archive as a whole. Into the cache, then unpack.
    /// Harmonise the paths on v2"): ONE way to the bytes. The archive is fetched whole, it lands in
    /// the disk cache, and the wanted member is unpacked from that body — the HI route, the pack
    /// route and the plain route all come through here. The address is a parameter: the nId when the
    /// entry carries one (v2, Bearer), else the entry's own url (v1). Nothing fetches a single
    /// member url any more.
    /// </summary>
    /// <param name="nId">Entry id (<c>subtitlePage</c> tail). Required — see the note below.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="season">Wanted season (0 = none).</param>
    /// <param name="episode">Wanted episode (0 = none).</param>
    /// <param name="member">Member name to prefer inside the archive (null = derive from season/episode).</param>
    /// <param name="handle">F-M808: the handle that the search emitted. If it is set, IT
    /// is given to the fetch; only without a handle is the id dressed in the legacy form <c>n:</c> that the
    /// legacy clients keep.</param>
    /// <returns>What the fetch produced, with its own outcome.</returns>
    private async Task<DownloadOutcome> FetchArchiveAsync(Sources.SourceCapabilities caps, SubtitleCandidate cand, CancellationToken ct, int season, int episode, string? member)
    {
        // F-M808: the handle of the SEARCH is the address of the fetch. The old form <c>n:</c> is
        // SubDL's handle language and stays as the fallback for a candidate that carries none.
        string? griff = cand.Handle;
        if (string.IsNullOrEmpty(griff))
        {
            if (string.IsNullOrEmpty(cand.NId))
            {
                // F-M471 (measured 12.11.2026): an entry without an id is skipped and SAID SO,
                // instead of being fetched over a shape nobody has ever verified.
                _logger.LogWarning(
                    "[Sub Scribe-D] entry without an id (no subtitlePage) — cannot fetch S{Season}E{Episode}: {Member}",
                    season, episode, member ?? "—");
                return DownloadOutcome.None("no-entry-id");
            }

            griff = "n:" + cand.NId;
        }

        // F-M1125: the fetch is a job of the SOURCE's engine — for every source the same way.
        // The archive cache the engine uses for it is THE SAME one this run configures and trims
        // (F-M370/F-M665): it is not maintained twice, but passed through.
        Sources.ISourceEngine? engine = _sources.ByKey(caps.Key);
        if (engine is null)
        {
            return DownloadOutcome.None("no-source-engine");
        }

        // F-M809: the frame-rate conversion travels with the fetch — the engine converts, the run
        // only hands over what it knows. Both paths used to carry this separately; since F-M1125
        // there is one fetch site, and it carries the rates.
        Sources.SourceFetchAnswer answer = await engine.FetchAsync(
            new Sources.SourceFetchRequest(griff, episode, member)
            {
                Season = season,
                InFps = cand.ConvertFromFps,
                OutFps = cand.ConvertToFps,
            },
            ct).ConfigureAwait(false);

        // F-M821: a brake of THIS source is waited out and the fire is placed on its deadline.
        answer = await DelegateSourceRateLimitAsync(answer, engine, griff, episode, member, season, ct)
            .ConfigureAwait(false);

        return OutcomeOf(answer, Api.Endpoints.Provenance.Name(cand.Provider));
    }

    /// <summary>
    /// F-M663: ONE hit of an additional source is fetched at ITS endpoint and returned as
    /// <see cref="DownloadOutcome"/> — the same shape that the HI pass knows from
    /// <see cref="FetchArchiveAsync"/>. The interval anchor (F-M594) is set when bytes came.
    /// </summary>
    /// <param name="hit">The candidate whose source is asked.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The result of the fetch; status 0 when no endpoint is wired.</returns>
    private async Task<DownloadOutcome> FetchForeignHitAsync(SubtitleCandidate hit, CancellationToken ct)
    {
        var endpoint = EndpointFor(hit.Provider);
        if (endpoint is null)
        {
            return DownloadOutcome.None("no-source-endpoint");
        }

        // F-M686: the fetch goes to the engine of THIS source — with the handle that its search emitted.
        // The interval anchor (F-M594) sits here unchanged and not in the source.
        Sources.ISourceEngine? engine = _sources.ByKey(Api.Endpoints.Provenance.Name(hit.Provider));
        if (engine is null)
        {
            return DownloadOutcome.None("no-source-engine");
        }

        // F-M808: the same principle as with the side-source fetch — the handle of the search, not the address.
        string griffHit = string.IsNullOrEmpty(hit.Handle) ? hit.Url : hit.Handle;
        Sources.SourceFetchAnswer answer = await engine
            .FetchAsync(new Sources.SourceFetchRequest(griffHit) { Language = hit.Language }, ct)
            .ConfigureAwait(false);

        answer = await DelegateSourceRateLimitAsync(answer, engine, griffHit, 0, null, 0, ct, hit.Language)
            .ConfigureAwait(false);

        if (!answer.HasBytes)
        {
            return DownloadOutcome.None(Api.Endpoints.Provenance.Name(hit.Provider));
        }

        if (answer.Bytes.Length >= 100)
        {
            _limiter.MarkTransferDone();
        }

        return OutcomeOf(answer, Api.Endpoints.Provenance.Name(hit.Provider));
    }

    private async Task<CandidateAttempt> DownloadCandidateAsync(
        SubtitleCandidate cand, int season, int episode, CancellationToken ct)
    {
        long abrufStart = GC.GetTotalAllocatedBytes(false); // F-M1089
        long abrufUhr = Environment.TickCount64;
        CandidateAttempt rawAttempt = await DownloadCandidateRawAsync(cand, season, episode, ct).ConfigureAwait(false);
        LogUtil.Detail(
            _logger,
            "[Sub Scribe-Probe] fetch {Source} '{Release}' [{Lang}] — {Ms} ms, {Mb:0.0} MB allocated, {Bytes} byte(s) (F-M1089)",
            Api.Endpoints.Provenance.Name(cand.Provider), cand.ReleaseName, cand.Language,
            Environment.TickCount64 - abrufUhr,
            (GC.GetTotalAllocatedBytes(false) - abrufStart) / 1048576.0,
            rawAttempt.Bytes?.Length ?? 0);
        byte[]? raw = rawAttempt.Bytes;
        byte[]? corrected = CorrectInvisibleCues(raw, cand.Language);
        if (corrected != null && raw != null && corrected.Length != raw.Length)
        {
            LogUtil.PerItem(_config.LogMode, _logger,
                "[Sub Scribe-D] {Release} [{Lang}] — invisible cues dropped: {Before} → {After} cue(s)",
                cand.ReleaseName, cand.Language,
                Qa.QaGates.ParseSrt(DecodeSrt(raw, cand.Language))?.CueCount ?? 0,
                Qa.QaGates.ParseSrt(DecodeSrt(corrected, cand.Language))?.CueCount ?? 0);
        }

        // F-M594: set the anchor as soon as bytes were really fetched. A candidate without an answer
        // (timeout, empty answer, quota) does not cost the interval.
        if (rawAttempt.Bytes is { Length: >= 100 })
        {
            _limiter.MarkTransferDone();
        }

        return rawAttempt with { Bytes = corrected };
    }

    /// <summary>
    /// F-M388: drops the cues nobody can read and renumbers what is left. Wraps
    /// <see cref="ContentHashRegistry.NormalizeSrt"/>, which is also what <c>EncodeCanonical</c> and
    /// <c>ComputeHash</c> use — one rule, so written bytes, hashed bytes and gated bytes are the same
    /// bytes. What comes out is always the CANONICAL form — UTF-8 without BOM, LF, no trailing blank
    /// line — for clean input as well, because the hash describes exactly that form. A clean file
    /// therefore keeps its cues and its text unchanged; only the byte style follows the canonical
    /// rule (a trailing newline is dropped by the same trim the upload side has always applied).
    /// </summary>
    /// <param name="raw">Payload as fetched.</param>
    /// <param name="language">Language of the candidate — decides the codepage when the bytes are not UTF-8 (F-M536).</param>
    /// <returns>Corrected payload, or null when nothing was fetched.</returns>
    public static byte[]? CorrectInvisibleCues(byte[]? raw, string? language = null)
    {
        if (raw is not { Length: > 0 })
        {
            return raw;
        }

        return System.Text.Encoding.UTF8.GetBytes(ContentHashRegistry.NormalizeSrt(DecodeSrt(raw, language)));
    }

    /// <summary>
    /// F-M485/F-M504: asks ONE additional source for this language and returns its hits as candidates
    /// — with the provider that delivered them, so that the fetch knows whom to ask. Empty
    /// when there is no endpoint for this source, when it is not responsible for this media type, or when it
    /// has nothing.
    /// <para>
    /// The source is a PARAMETER (F-M504, "third to nth source"): the method knows no second
    /// source and no name — it takes the provider's endpoint from the catalog and maps the
    /// answer onto the neutral candidate.
    /// </para>
    /// <para>
    /// F-M507: WHAT the source needs in order to search differs and therefore stands here, ONCE:
    /// tvsubtitles.net searches via series name, season and episode (without season/episode there is nothing
    /// to search there), moviesubtitles.org via movie title and year and knows neither. The media type is
    /// decided before (<see cref="Sources.SourceCapabilities.Serves"/>) — what stands here is
    /// the second question: does this source have a search form for THIS media type at all?
    /// </para>
    /// </summary>
    /// <param name="engine">The additional source that is asked.</param>
    /// <param name="title">Series or movie name (sources without an id index search from it).</param>
    /// <param name="isSeries">False for movies — then there is no season and no episode.</param>
    /// <param name="season">Season.</param>
    /// <param name="episode">Episode.</param>
    /// <param name="lang">Target language.</param>
    /// <param name="tmdbId">TMDb id of the medium, for the movie record of the third source.</param>
    /// <param name="mediaPath">Path of the medium (only for the log line).</param>
    /// <param name="mediaHash">Medium (OSHash) under which the movie number is stored; null = unknown.</param>
    /// <param name="hiZiel">
    /// F-M663: the basket for the HI hits of THIS source. The method returns only the regular side
    /// back; what the ear picture (or <c>.HI.</c> in the ZIP name) carries lands here — separated, so
    /// that no side can fill the other.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The hits of this source; empty when it has nothing.</returns>
    private async Task<List<SubtitleCandidate>> ForeignCandidatesAsync(
        Sources.ISourceEngine engine,
        string title,
        string? imdbId,
        bool isSeries,
        int season,
        int episode,
        IReadOnlyList<string> sprachen,
        string? tmdbId,
        string? mediaPath,
        string? mediaHash,
        List<SubtitleCandidate> hiZiel,
        bool variante,
        CancellationToken ct)
    {
        var leer = new List<SubtitleCandidate>();
        string lang = sprachen.Count == 0 ? string.Empty : string.Join(", ", sprachen);
        Sources.SourceCapabilities caps = engine.Capabilities;
        Configuration.SubtitleProvider quelle = Api.Endpoints.Provenance.Provider(caps.Key) ?? default;
        var endpoint = EndpointFor(caps.Key);
        if (endpoint is null || string.IsNullOrWhiteSpace(title))
        {
            return leer;
        }

        // F-M497/F-M507: an additional source does not compete either if it lacks what its path needs.
        // For tvst and msub the answer is always true (no credentials) — the door still stands
        // here, so that the next source with a key does not slip past it.
        if (!caps.ReadyForDownload)
        {
            LogUtil.PerItem(_config.LogMode, _logger,
                "[{Source}-D] {File} [{Lang}] — skipped — not configured",
                caps.Short, Path.GetFileName(mediaPath ?? title), lang);
            return leer;
        }

        // F-M507: the media type is the first door — what is asked is the source's capability
        // (F-M769: <see cref="Sources.SourceCapabilities.Serves"/>), not its name. It stands here a
        // second time because this method could also be called from a later rework — the caller has
        // already filtered it via DownloadQueryOrder.
        if (!caps.Serves(isSeries))
        {
            return leer;
        }

        // The search form of the source: series need name + season + episode (tvst has no id index),
        // movies need title + year and have neither.
        if (isSeries && (season <= 0 || episode <= 0))
        {
            return leer;
        }

        // F-M686: what the movie address needs from the catalogue (TMDb title, TMDb year, the number of the
        // movie). For the series address they stay empty — there the name searches with season and episode.
        string? filmName = null;
        int? filmYear = null;
        string? filmNummer = null;

        if (caps.NeedsFilmRecord)
        {
            // F-M591: the movie path asks TMDb and then the movie number of the site — both BEFORE the
            // actual search attempt. Exactly here the run ran into the timeout on 17.11.2026 and
            // died. A timeout is the failure of THIS source: one line, empty answer, the run
            // continues with the other sources.
            try
            {
            // F-M507: title and year come from TMDb ("What is what, resolution via tmdb"), not from the
            // file name. The number under which the site keeps the movie comes from the store if it
            // is already there — otherwise it is looked up now and stored (MsubMovieResolver).
            if (string.IsNullOrWhiteSpace(tmdbId))
            {
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[moviesubtitles] {File} [{Lang}] — skipped: no TMDb id, so there is no leading film record (F-M507)",
                    Path.GetFileName(mediaPath ?? title), lang);
                return leer;
            }

            var movie = await _tmdb.MovieInfoAsync(tmdbId!, ct).ConfigureAwait(false);
            if (movie is null)
            {
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[moviesubtitles] {File} [{Lang}] — skipped: TMDb answered no film record for {Tmdb} (F-M507)",
                    Path.GetFileName(mediaPath ?? title), lang, tmdbId);
                return leer;
            }

            var film = await _msubMovies
                .ResolveForMediaAsync(Registry, mediaHash, movie, _config.DownloadDryRun, ct, mediaPath)
                .ConfigureAwait(false);
            if (!film.Resolved)
            {
                // Movies without a year or without a hit: ONE line, no error, no exception.
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[moviesubtitles] {File} [{Lang}] — skipped: no film id ({Status}) (F-M507)",
                    Path.GetFileName(mediaPath ?? title), lang, film.Status);
                return leer;
            }

            // F-M686: the number that the catalogue keeps for this medium (F-M507) goes to the engine as part of
            // the request — it need not know the store for that.
            filmName = movie.Name;
            filmYear = movie.ReleaseYear;
            filmNummer = film.MovieId!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(
                    "[moviesubtitles] {File} [{Lang}] — the film record did not answer (client timeout) — the run keeps going with the other sources (F-M591).",
                    Path.GetFileName(mediaPath ?? title), lang);
                _letzteFrageOhneAntwort = true;
                await MerkeNichtantwortAsync(caps.Key, ct).ConfigureAwait(false); // F-M941
                return leer;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
        }
        // F-M686: the request to THIS source — everything the run knows about the title, the one
        // wanted language and the media path. For the movie address, title and year are those of the
        // TMDb record (F-M507) and the number is the one from the store; the series address needs
        // name, season and episode.
        var abfrage = SearchRequestFor(
            imdbId: imdbId,
            tmdbId: tmdbId,
            name: filmName ?? title,
            isSeries: isSeries,
            season: season,
            episode: episode,
            languages: sprachen,
            // F-M873: on the variant pass the run asks the source's HI pool — same language,
            // other side. On the regular pass it stays `null` (the source decides what
            // it recognises as HI and puts into the basket).
            hearingImpaired: variante ? true : null,
            wantsPack: false,
            earlyStop: 0,
            year: filmYear,
            mediaNumber: filmNummer,
            osHash: mediaHash,
            seasonMissTtl: _seasonMissTtl);

        try
        {
            var antwort = await SourceSearchAsync(quelle, abfrage, ct).ConfigureAwait(false);
            var hits = antwort?.Candidates ?? Array.Empty<Sources.SourceCandidate>();

            // F-M533: if the tvst seam discarded entries because of a wrong field indication, the
            // number belongs in the same final line as with SubDL (F-M529). Since F-M686 the search
            // sits behind the engine; the counter is on the shared client (F-M686), which this run
            // holds anyway. This method keeps no summary, so the field collects and
            // the final line adds up.
            // F-M769: the number of discarded entries comes from the source's self-report. If it keeps
            // none, there is nothing to count.
            if (caps.Diagnostics is { } auskunft)
            {
                _tvstFormatRejected += auskunft.FormatRejected;
            }

            // F-M663: if the season ZIP (step 1) failed — no ZIP, broken ZIP, timeout —,
            // ONE line names the reason. The single path of the episode page then runs (or has run);
            // step 1 does not block it.
            if (isSeries
                && caps.Diagnostics?.ContainerError is { Length: > 0 } packGrund)
            {
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[Sub Scribe-D] {File} [{Lang}] — Staffel-ZIP von tvsubtitles nicht nutzbar ({Reason}); der Einzelweg der Folgenseite traegt diese Sprache (F-M663)",
                    Path.GetFileName(mediaPath ?? title), lang, packGrund);
            }

            // F-M523: the number that the search just resolved goes into the store — the
            // download never wrote it so far, which is why every run fetched the list again. The same
            // way as the movie number (F-M517): hash first, path as second address, on ambiguity
            // nothing at all. A dry run writes nothing (F-M22), and an already stored number
            // stays untouched — it was checked when it was written.
            // F-M769: WHICH number into WHICH field is said by the source's self-report. The flow
            // knows neither tvsubtitles' series number nor the name of its store field.
            if (isSeries
                && caps.Diagnostics is { ResolvedMediaNumber: { Length: > 0 } aufgeloest } nummerAuskunft
                && nummerAuskunft.MediaNumberField.Length > 0
                && !_config.DryRun
                && int.TryParse(aufgeloest, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int nummer)
                && nummer > 0)
            {
                string? gespeichert = Registry.MediaNumberAt(mediaHash, mediaPath, nummerAuskunft.MediaNumberField);
                if (string.IsNullOrEmpty(gespeichert))
                {
                    var wie = Registry.SetMediaNumber(mediaHash, mediaPath, nummerAuskunft.MediaNumberField, nummer);
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[{Source}] {Media}: \"{Title}\" ist Nummer {Id} — {Note}",
                        caps.Short, mediaHash ?? "?", title, nummer, Api.Endpoints.MediaNumberNote.Of(wie));
                }
            }

            // F-M663/F-M664: the answer is split into the two sides at ONE place — the regular
            // goes back, the HI hits into the basket of THIS engine. For tvst that means: the endpoint
            // has already worked through the season ZIP (step 1) and the single entry of the episode page (step 2)
            // and placed its HI hits BEHIND both (step 3) — here this finished
            // order is only read. The basket belongs to the source of the call, not to another
            // engine and not to the SubDL pool.
            var (regulaer, hi) = SplitByHearingImpaired(
                hits, quelle, sprachen, isSeries ? season : 0, isSeries ? episode : 0);
            if (variante)
            {
                // F-M873: on this pass the HI pool was asked — every answer is a
                // variant candidate, even if the source does not mark it as such itself.
                hiZiel.AddRange(regulaer);
                hiZiel.AddRange(hi);
                return new List<SubtitleCandidate>();
            }

            hiZiel.AddRange(hi);
            return regulaer;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // F-M591: the HttpClient reports its timeout as TaskCanceledException — i.e. as
            // OperationCanceledException. That is the failure of THIS source, not an abort of the run.
            _logger.LogWarning(
                "[{Source}-D] search for {Title} [{Lang}] — no answer (client timeout) — the run keeps going with the other sources (F-M591).",
                Api.Endpoints.Provenance.Name(quelle), title, lang);
            _letzteFrageOhneAntwort = true;
            await MerkeNichtantwortAsync(caps.Key, ct).ConfigureAwait(false); // F-M941
            return leer;
        }
        catch (OperationCanceledException)
        {
            // A real abort (user stop, watchdog, restart) applies to the whole run.
            throw;
        }
        catch (Exception ex)
        {
            // An additional source is an addition, not a must: an error there must not tip the run over.
            _logger.LogWarning("[{Source}-D] search failed for {Title} [{Lang}]: {Error}",
                Api.Endpoints.Provenance.Name(quelle), title, lang, ex.Message);
            return leer;
        }
    }

    /// <summary>
    /// F-M1188: the language of one hit — the spelling the run asked for, never a guess. A source that
    /// names its language exactly is taken at its word (case ignored); a name of only two letters is
    /// mapped onto the requested code; when only one language was asked, an unreadable name still
    /// belongs to that one. Anything else stays empty and is not filed in any basket.
    /// </summary>
    /// <param name="quelle">The spelling of the source, may be null or empty.</param>
    /// <param name="sprachen">The languages that were asked.</param>
    /// <returns>The language in the run's spelling, or empty.</returns>
    private static string SpracheVon(string? quelle, IReadOnlyList<string> sprachen)
    {
        string roh = (quelle ?? string.Empty).Trim();
        if (roh.Length > 0)
        {
            foreach (string s in sprachen)
            {
                if (string.Equals(s, roh, StringComparison.OrdinalIgnoreCase))
                {
                    return s.ToUpperInvariant();
                }
            }

            if (roh.Length >= 2)
            {
                string zwei = roh[..2];
                foreach (string s in sprachen)
                {
                    if (string.Equals(s, zwei, StringComparison.OrdinalIgnoreCase))
                    {
                        return s.ToUpperInvariant();
                    }
                }
            }
        }

        return sprachen.Count == 1 ? sprachen[0].ToUpperInvariant() : string.Empty;
    }

    /// <summary>
    /// F-M663: splits the answer of ONE additional source into the two sides that the run keeps separately.
    /// <para>
    /// The rule is one line and still the whole requirement: a hit with an HI mark goes to
    /// the HI side, every other one to the regular — never into both, never swapped. It stands here as
    /// its own pure function, so that it is testable without a run; the caller gets the
    /// regular list back and pours the HI list into the HI pool.
    /// </para>
    /// <para>
    /// Measured on a series S02, both versions lie in ONE season ZIP (9 of 27 entries carry
    /// <c>.HI.</c>): without this separation the mix-up would be the normal case, not the exception.
    /// </para>
    /// </summary>
    /// <param name="hits">The hits of a source, in their order.</param>
    /// <param name="provider">The source that delivered them.</param>
    /// <param name="sprachen">The languages that were asked, in the run's spelling (capitalised, like SubDL's).</param>
    /// <param name="season">Season, 0 for a movie.</param>
    /// <param name="episode">Episode, 0 for a movie.</param>
    /// <returns>The regular candidates and the HI candidates — separated, in input order.</returns>
    public static (List<SubtitleCandidate> Regular, List<SubtitleCandidate> HearingImpaired) SplitByHearingImpaired(
        IEnumerable<Api.Endpoints.SubtitleHit> hits,
        Configuration.SubtitleProvider provider,
        IReadOnlyList<string> sprachen,
        int season,
        int episode)
    {
        var regulaer = new List<SubtitleCandidate>();
        var hi = new List<SubtitleCandidate>();
        foreach (var h in hits)
        {
            var cand = new SubtitleCandidate
            {
                Provider = provider,
                ReleaseName = h.Release.Length > 0 ? h.Release : Api.Endpoints.Provenance.Name(provider) + " " + h.Rip,
                Language = SpracheVon(h.Language, sprachen),
                Url = h.Id,
                Handle = h.Id,

                // F-M507: a movie has no season and no episode — the fields stay 0, so that neither
                // the pack rank nor the episode filter reads a movie as an episode.
                Season = season,
                Episode = episode,

                // F-M663: the mark travels along, so that the HI save (name, hi=true in the store) carries it.
                HearingImpaired = h.HearingImpaired,

                // F-M760: the number of files in the container travels along as well — otherwise
                // the same delivery would count as a subtitle instead of a season pack on this path (F-M759).
                ContainerFileCount = h.ContainerFileCount,
            };

            (h.HearingImpaired ? hi : regulaer).Add(cand);
        }

        return (regulaer, hi);
    }

    /// <summary>
    /// F-M686: the same rule for the candidates that the ENGINE reported — a candidate with an
    /// HI mark goes to the HI side, every other one to the regular. The decision thus stays
    /// in the flow (it is superordinate, not source knowledge); it stands here a second time only because
    /// the answer arrives in our shape since F-M686.
    /// </summary>
    /// <param name="hits">The candidates of the engine, in their order.</param>
    /// <param name="quelle">The source that delivered them.</param>
    /// <param name="sprachen">The languages that were asked, in the run's spelling (capitalised, like SubDL's).</param>
    /// <param name="season">Season, 0 for a movie.</param>
    /// <param name="episode">Episode, 0 for a movie.</param>
    /// <returns>The regular candidates and the HI candidates — separated, in input order.</returns>
    public static (List<SubtitleCandidate> Regular, List<SubtitleCandidate> HearingImpaired) SplitByHearingImpaired(
        IEnumerable<Sources.SourceCandidate> hits,
        Configuration.SubtitleProvider quelle,
        IReadOnlyList<string> sprachen,
        int season,
        int episode)
    {
        var regulaer = new List<SubtitleCandidate>();
        var hi = new List<SubtitleCandidate>();
        foreach (Sources.SourceCandidate c in hits ?? Array.Empty<Sources.SourceCandidate>())
        {
            SubtitleCandidate cand = CandidateOf(c, quelle, SpracheVon(c.Language, sprachen), season, episode);
            (cand.HearingImpaired ? hi : regulaer).Add(cand);
        }

        return (regulaer, hi);
    }

    /// <summary>
    /// F-M664: the HI side of ONE language — engine for engine, in the order in which the engines
    /// were asked.
    /// <para>
    /// The operator asked for three things, and all three stand here: among the ENGINES
    /// the GUI order decides (the list comes from <c>DownloadQueryOrder</c>); WITHIN one
    /// engine the HI side is the last thing it contributes (the endpoint delivers its hits behind
    /// both regular steps); and no engine fills the side of another — every basket is read only
    /// on its own, never poured together.
    /// </para>
    /// <para>
    /// Pure function, so that it is testable without a run: the order of the output depends solely on
    /// the passed source order and on the baskets that match it. A basket of a
    /// source that was not asked at all is not in the output — what is asked is what the GUI
    /// says, not what happens to lie in memory.
    /// </para>
    /// </summary>
    /// <param name="quellenReihenfolge">The engines in asking order (GUI, filtered).</param>
    /// <param name="hiProQuelle">The HI basket per engine.</param>
    /// <param name="lang">Target language, in the candidates' spelling (upper case).</param>
    /// <returns>The HI candidates of this language, engine asked first first.</returns>
    public static List<SubtitleCandidate> HiPoolForLanguage(
        IReadOnlyList<Sources.ISourceEngine> quellenReihenfolge,
        IReadOnlyDictionary<string, List<SubtitleCandidate>> hiProQuelle,
        string lang)
    {
        var seite = new List<SubtitleCandidate>();
        if (quellenReihenfolge is null || hiProQuelle is null || string.IsNullOrEmpty(lang))
        {
            return seite;
        }

        foreach (var engine in quellenReihenfolge)
        {
            if (!hiProQuelle.TryGetValue(engine.Capabilities.Key, out var korb) || korb is null)
            {
                continue;
            }

            foreach (var cand in korb)
            {
                if (string.Equals(cand.Language, lang, StringComparison.OrdinalIgnoreCase))
                {
                    seite.Add(cand);
                }
            }
        }

        return seite;
    }

    /// <summary>
    /// F-M664/F-M769: the same question with providers — for callers that do not yet hold engines (the
    /// tests). It is only a view of the version with keys.
    /// </summary>
    /// <param name="quellenReihenfolge">The sources in asking order.</param>
    /// <param name="hiProQuelle">The HI basket per source.</param>
    /// <param name="lang">Target language.</param>
    /// <returns>The HI candidates of this language.</returns>
    public static List<SubtitleCandidate> HiPoolForLanguage(
        IReadOnlyList<Configuration.SubtitleProvider> quellenReihenfolge,
        IReadOnlyDictionary<Configuration.SubtitleProvider, List<SubtitleCandidate>> hiProQuelle,
        string lang)
    {
        var nachSchluessel = new Dictionary<string, List<SubtitleCandidate>>(StringComparer.Ordinal);
        if (hiProQuelle is not null)
        {
            foreach (var paar in hiProQuelle)
            {
                nachSchluessel[Api.Endpoints.Provenance.Name(paar.Key)] = paar.Value;
            }
        }

        var sichten = (quellenReihenfolge ?? Array.Empty<Configuration.SubtitleProvider>())
            .Select(quelle => new Sicht(quelle))
            .ToList();
        return HiPoolForLanguage(sichten, nachSchluessel, lang);
    }

    /// <summary>F-M769: a source as a view for the provider version of <see cref="HiPoolForLanguage"/>.</summary>
    private sealed class Sicht : Sources.ISourceEngine
    {
        public Sicht(Configuration.SubtitleProvider provider)
            => Capabilities = new Sources.SourceCapabilities { Key = Api.Endpoints.Provenance.Name(provider) };

        public Sources.SourceCapabilities Capabilities { get; }

        public IReadOnlyList<Sources.SourceField> Fields => Array.Empty<Sources.SourceField>();

        public Task<Sources.SourceSearchAnswer> SearchAsync(Sources.SourceSearchRequest request, CancellationToken ct)
            => Task.FromResult(Sources.SourceSearchAnswer.Empty);

        public Task<Sources.SourceFetchAnswer> FetchAsync(Sources.SourceFetchRequest request, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<Sources.SourceSendAnswer> SendAsync(Sources.SourceSendRequest request, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<Sources.SourceReportAnswer> ReportAsync(Sources.SourceReportRequest request, CancellationToken ct)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// F-M494 (operator order 15.11.2026: "Before the start of the respective endpoint check whether it is
    /// enabled via toggle"): ONE check point for "may this source be fetched now".
    ///
    /// The candidate list is the wrong question. A candidate can come from a search that ran
    /// when the switch was still on, and since F-M494 the lists of both sources carry
    /// the same entries mixed. Whoever decides the fetch on the list therefore fetches via an endpoint that
    /// is switched off. That is why ALL fetch sites — the main pass, the SDH variant and
    /// the fetch itself — ask this one method and read the toggle nowhere else: otherwise the
    /// rule drifts apart at three places, and the third place is forgotten in the next rework.
    /// </summary>
    /// <param name="provider">The source of the candidate to be fetched.</param>
    /// <returns>True when this source is enabled via the download switch.</returns>
    private bool SourceAllowed(Configuration.SubtitleProvider provider) => SourceAllowed(Api.Endpoints.Provenance.Name(provider));

    /// <summary>
    /// F-M960 (b) (operator correction 10.12.2026: "But that is a bug"): the 429 marker of the
    /// SubDL client (<see cref="Api.ScribeApiClient.ServerRateLimited"/>) belongs to the MAIN SEARCH.
    /// Applied to a candidate of another source, it asked that source's allowance, got
    /// "keeps none" and took it out of circulation for the rest of the run — measured on 10.12.2026
    /// subf2m, tvst and mst thus fell within 18 seconds, although all three kept delivering (F-M813).
    /// </summary>
    /// <param name="provider">The provider of the candidate.</param>
    /// <returns>True when this candidate comes from the main search.</returns>
    private bool IsMainSearchCandidate(Configuration.SubtitleProvider provider)
        => string.Equals(Api.Endpoints.Provenance.Name(provider), MainSearchKey, StringComparison.Ordinal);

    /// <summary>
    /// F-M769: the same switch with the source key — the form that the flow uses. What is asked
    /// is the ENGINE of this run (capability <c>DownloadEnabled</c>), not a configuration field per
    /// source: the source says itself whether it may, and the legacy value is mapped onto it in the
    /// switch table (<see cref="Sources.SourceSwitches"/>).
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <returns>True when this source may download in this run.</returns>
    private bool SourceAllowed(string key) => _sources.DownloadOn(key);

    /// <summary>
    /// F-M769: the capabilities of a candidate's source. The candidate carries its provider as a
    /// STORED value (the origin in the database); what follows from it — fetch path, switch,
    /// origin name — is said by the capability.
    /// </summary>
    /// <param name="provider">The provider of the candidate.</param>
    /// <returns>The capabilities; an empty one when this build does not build the source.</returns>
    private Sources.SourceCapabilities CapsOf(Configuration.SubtitleProvider provider)
    {
        string key = Api.Endpoints.Provenance.Name(provider);
        return _sources.Capabilities(key)
            ?? Sources.SourceRegistry.Seat(key)
            ?? new Sources.SourceCapabilities();
    }

    /// <summary>
    /// F-M769: the five statements that a save needs about its origin — the name of the source and the
    /// id that it named for this finding.
    /// </summary>
    /// <param name="Origin">The origin name (the key of the source).</param>
    /// <param name="OriginId">The finding's own id.</param>
    /// <param name="Subdl">The id in the main search's column, otherwise null.</param>
    /// <param name="Tvst">The id in the series address's column, otherwise null.</param>
    /// <param name="Msub">The id in the movie address's column, otherwise null.</param>
    private readonly record struct StoredOrigin(
        string Origin, string OriginId, string? Subdl, string? Tvst, string? Msub, string? Os, string? Ss = null);

    /// <summary>
    /// F-M769: the origin of a save from the capabilities of the source.
    /// <para>
    /// The last switch on a source name in the flow: the store keeps a separate id column for each of the
    /// three legacy sources (<c>subdlDownloadId</c>, <c>tvSubtitlesDownloadId</c>,
    /// <c>moviesubtitlesDownloadId</c>). That is SCHEMA, not a decision — it falls in step B with
    /// the columns. Everything before that (name, own id, whether there is one at all) comes from the source.
    /// </para>
    /// </summary>
    /// <param name="cand">The candidate.</param>
    /// <param name="sources">The registry of this run.</param>
    /// <returns>The five statements.</returns>
    private static StoredOrigin OriginOf(SubtitleCandidate cand, Sources.SourceRegistry sources)
    {
        string key = Api.Endpoints.Provenance.Name(cand.Provider);
        Sources.SourceCapabilities caps = sources.Capabilities(key)
            ?? Sources.SourceRegistry.Seat(key)
            ?? new Sources.SourceCapabilities();
        // F-M1125: SubDL keeps its own id in the origin because it IS the first source, not
        // because a fetch capability used to stand for that.
        bool istSubdl = string.Equals(caps.Key, Data.SourceStore.Subdl, StringComparison.Ordinal);
        string eigeneId = istSubdl ? cand.SubdlId : cand.Url;

        return caps.Key switch
        {
            "tvsubtitles" => new StoredOrigin(caps.Key, eigeneId, null, eigeneId, null, null),
            "moviesubtitles" => new StoredOrigin(caps.Key, eigeneId, null, null, eigeneId, null),
            // F-M827: the fourth source keeps its own id like the three legacy sources.
            _ when string.Equals(caps.Key, Data.SourceStore.OpenSubtitles, StringComparison.Ordinal) =>
                new StoredOrigin(caps.Key, eigeneId, null, null, null, eigeneId),
            // F-M838: the fifth source gets its id in the origin — without it, it writes no
            // mark (WriteTrackMark exits on an empty timestamp, empty fetch and submit id).
            _ when string.Equals(caps.Key, Data.SourceStore.Subsource, StringComparison.Ordinal) =>
                new StoredOrigin(caps.Key, eigeneId, null, null, null, null, eigeneId),
            _ when istSubdl => new StoredOrigin(caps.Key, eigeneId, eigeneId, null, null, null),
            _ => new StoredOrigin(caps.Key, eigeneId, null, null, null, null),
        };
    }

    /// <summary>
    /// F-M504: the download sources that are asked in THIS run, in asking order — the
    /// configured source first, the others in enum order (<see cref="Api.Endpoints.SourceOrder"/>).
    /// <para>
    /// The loop that works through this list knows no count: PER SOURCE
    /// <see cref="SourceAllowed"/> decides, and a provider without a wired endpoint drops out here.
    /// A third source therefore only needs an enum entry and an endpoint in the catalog.
    /// </para>
    /// <para>
    /// F-M507 (user request 15.11.2026: "Only the series should go to tv show and movies to
    /// moviesubtitels."): the MEDIA TYPE cuts out the site of the other type
    /// (<see cref="Sources.SourceCapabilities.Serves"/>). A series asks SubDL and tvsubtitles.net,
    /// a movie SubDL and moviesubtitles.org — never the respective other site. The media type comes from the
    /// TMDb resolution (<c>isSeries</c>), not from a file name and not from a library.
    /// </para>
    /// </summary>
    /// <param name="isSeries">True for a series, false for a movie (from TMDb).</param>
    /// <returns>The sources of this run, asked first first.</returns>
    private List<Sources.ISourceEngine> DownloadQueryOrder(bool isSeries) =>
        Api.Endpoints.SourceOrder.Engines(_sources, _config, isSeries, OnlySources)
            .Where(engine => engine.Capabilities.DownloadEnabled)
            .Where(engine => EndpointFor(engine.Capabilities.Key) is { Wired: true })
            .ToList();

    /// <summary>
    /// F-M829: the source state of this run as a comparable list — the switched-on, wired
    /// sources of BOTH media types, alphabetically. Media-independent on purpose: the stamp is taken over the
    /// state, not over the one question of an item, and a movie asks different sources than
    /// a series anyway. Sorted, so that the asking order does not distort the comparison.
    /// </summary>
    /// <returns>The source keys, alphabetically.</returns>
    private List<string> QuellenFingerabdruck()
        => DownloadQueryOrder(isSeries: true)
            .Concat(DownloadQueryOrder(isSeries: false))
            .Select(engine => engine.Capabilities.Key)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// F-M504: the download endpoint of ONE source from the catalog — the only place where a
    /// provider is mapped onto its endpoint (search and fetch both ask here). Null when there
    /// is no endpoint for this source.
    /// </summary>
    /// <param name="provider">The source.</param>
    /// <returns>Its endpoint, or null.</returns>
    private Api.Endpoints.IDownloadEndpoint? EndpointFor(Configuration.SubtitleProvider provider) =>
        EndpointFor(Api.Endpoints.Provenance.Name(provider));

    /// <summary>F-M769: the same endpoint with the source key — the form that the flow uses.</summary>
    /// <param name="key">The source key.</param>
    /// <returns>The endpoint, or null.</returns>
    private Api.Endpoints.IDownloadEndpoint? EndpointFor(string key) =>
        _endpoints.AllDownloads.FirstOrDefault(
            endpoint => string.Equals(Api.Endpoints.Provenance.Name(endpoint.Provider), key, StringComparison.Ordinal));

    /// <summary>
    /// F-M504: the rank of a source in the asking order; 0 means "asked first". A source
    /// without a rank (not enabled) stands at the back — it can only appear in the ranking if
    /// a candidate comes from an earlier configuration.
    /// </summary>
    /// <param name="rang">The ranks of the sources of this run.</param>
    /// <param name="provider">The source of the candidate.</param>
    /// <returns>The rank; <see cref="int.MaxValue"/> for unknown sources.</returns>
    private static int QuellenRang(IReadOnlyDictionary<string, int> rang, string key) =>
        rang.TryGetValue(key, out int index) ? index : int.MaxValue;

    /// <summary>
    /// F-M900: after a 429 in the search, look once whether the SEARCH allowance of the source is empty,
    /// and schedule a fire from it. The same path as with the daily limit: the deadline comes from the source,
    /// the extra of 30..300 minutes (F-M874) resp. from the source's window (F-M898).
    /// </summary>
    /// <param name="key">The key of the source.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<bool> BewacheSuchKontingentAsync(string key, CancellationToken ct)
    {
        Sources.SourceQuotaAnswer antwort;
        try
        {
            antwort = await _sources.QuotaAsync(key, forDownload: false, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("[Sub Scribe-D] {Source}: search allowance unreadable: {Msg}", key, ex.Message);
            return false;
        }

        // F-M926 (operator finding 06.12.2026: "The recovery fire apparently does not take
        // that into account", after measurement: subsource reported at 17:27:08 "Daily request limit reached" in the SEARCH,
        // but the search direction stood at "hour, 731/1800, Available" — the guard exited here BEFORE
        // the vote was taken, and the daily deadline (0/7200, reset 07.12. 08:09 UTC) was read only by the display
        // component, which does not vote. In the daily pot there was therefore only OpenSubtitles, the fire stood at
        // 01:55 local — seven hours before what subsource really needs. F-M902 wants the maximum
        // vote from four daily limits; the fifth source was missing from it as soon as only the search tripped.
        // Therefore: if the direction asked is NOT exhausted, the source names the DAILY window — read it
        // once and let it vote along. No new pot, no second rule.
        if (antwort.State is not Sources.SourceQuotaState.Spent)
        {
            try
            {
                antwort = await _sources.QuotaAsync(key, forDownload: true, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug("[Sub Scribe-D] {Source}: day allowance unreadable: {Msg}", key, ex.Message);
                return false;
            }
        }

        if (antwort.State is not Sources.SourceQuotaState.Spent || antwort.ResetAtUtc is not { } frist)
        {
            // F-M927: the source did NOT declare that its allowance is used up — so for the run this is
            // no failure but a failed attempt (strike), and no fire is set.
            return false;
        }

        // F-M902 (operator order 04.12.2026: "Introduce a separate recovery fire for the hourly limit of
        // subsource. Time at the next whole hour but one plus 5 min plus 35 min"): the WINDOW of the
        // statement decides the pot. "hour" gets its own fire (next whole hour but one
        // plus 5..35 min, flat), everything else goes into the daily vote — there the maximum
        // of the reported deadlines is voted without jitter, and only then is ONE dice throw of 30..240 minutes applied.
        ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleQuotaRecoveryFire(
            upload: false,
            frist.UtcDateTime,
            antwort.Window,
            key);

        var feuer = ScheduledTasks.ScribeSchedulerCoordinator.Instance?.GetPendingFireUtc(upload: false);
        _logger.LogWarning(
            "[Sub Scribe-D] {Source}: its request allowance is spent ({Reason}) — one recovery fire stands, {Fire} local (F-M900).",
            key,
            antwort.Reason ?? "spent",
            feuer.HasValue
                ? TimeZoneInfo.ConvertTimeFromUtc(feuer.Value, TimeZoneInfo.Local).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                : "next scheduled run");

        return true;
    }

    /// <summary>
    /// F-M686: asks ONE source — and says with <c>null</c> that it did not get through (429, 403, 5xx,
    /// the client's timeout). Exactly this distinction is what the run needs: "no candidates" is a
    /// result, "no answer" is a reason to end the item (F-M48).
    /// <para>
    /// The request goes to the engine of this source; its name stands here only to find it in the
    /// registry. Sorting, filtering and judging then happen in the flow — language, HI and rank are
    /// its statements, not the source's.
    /// </para>
    /// </summary>
    /// <param name="quelle">The source that is asked.</param>
    /// <param name="request">What it should hear.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The answer; null when the source did not answer.</returns>
    private async Task<Sources.SourceSearchAnswer?> SourceSearchAsync(
        Configuration.SubtitleProvider quelle,
        Sources.SourceSearchRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        Sources.ISourceEngine? engine = _sources.ByKey(Api.Endpoints.Provenance.Name(quelle));
        if (engine is null)
        {
            // No engine, no question: the item continues with the other sources.
            return Sources.SourceSearchAnswer.Empty;
        }

        long suchStart = GC.GetTotalAllocatedBytes(false); // F-M1089
        long suchUhr = Environment.TickCount64;
        Sources.SourceSearchAnswer answer = await engine.SearchAsync(request, ct).ConfigureAwait(false);
        LogUtil.Detail(
            _logger,
            "[Sub Scribe-Probe] search {Source} '{File}' — {Ms} ms, {Mb:0.0} MB allocated (F-M1089)",
            Api.Endpoints.Provenance.Name(quelle), Path.GetFileName(request.Name),
            Environment.TickCount64 - suchUhr,
            (GC.GetTotalAllocatedBytes(false) - suchStart) / 1048576.0);

        // F-M686: "did not get through" stays "did not get through". An error that affects the whole source
        // (brake, access, network) ends as before in the answer "no search answer"; a
        // result without hits is an empty list.
        // F-M829 (operator correction 30.11.2026: "That is no technical failure, is it."): a source that did
        // NOT answer (brake, rejected key, network) is no longer a searchable source for this run
        // — and its non-answer is no hit of zero.
        if (answer.Fault is { } grund
            && grund.Kind is Sources.SourceFault.RateLimited or Sources.SourceFault.AuthFailed)
        {
            string bremsName = Api.Endpoints.Provenance.Name(quelle);
            LogUtil.PerItem(_config.LogMode, _logger,
                "[Sub Scribe-D] {Source} search did not come through ({Reason}) — {File}",
                bremsName, grund.Reason ?? grund.Kind.ToString(), Path.GetFileName(request.Name));

            // F-M900 (operator order 04.12.2026: "Even when api requests from subdl are used up,
            // please trigger a recovery fire. With the time subdl reports plus 30 min plus 300
            // min. Analogously when the subdl daily limit is used up"): a 429 in the SEARCH so far stayed without a
            // fire — the source dropped out silently from the run, and the next anchor picked it up at some point. Now
            // the search direction is asked ONCE per run and source; if it reports "used up" with
            // a deadline, that becomes a fire — exactly as with the daily limit: the source's deadline plus
            // 30..300 minutes (F-M874), at subsource.net per window (F-M898).
            bool kontingentBestaetigt = false;
            if (grund.Kind is Sources.SourceFault.RateLimited && _suchKontingentGelesen.Add(bremsName))
            {
                kontingentBestaetigt = await BewacheSuchKontingentAsync(bremsName, ct).ConfigureAwait(false);
            }

            _letzteFrageOhneAntwort = true;
            // F-M927 (operator order 06.12.2026: "Ok. 3 strikes"): only a rejected key or a
            // CONFIRMED used-up allowance takes the source out of the run immediately. A 429 whose statement
            // says "still free" (measured at subsource: "hour 731 of 1800 left") is a failed attempt like
            // any other and costs one of three strikes.
            MerkeQuelleTot(bremsName, sofort: grund.Kind is Sources.SourceFault.AuthFailed || kontingentBestaetigt);
            return null;
        }

        // F-M871 (operator order 01.12.2026: "How does mst react in general to not found, error, not
        // available. Adjust the status accordingly"): a SERVER ERROR is not a silent source. A
        // 5xx is an answer — the site is up, it merely could not deliver this one time. So far it took
        // the same rule as the silence and dropped out for the whole run; measured on 01.12.2026, a
        // single HTTP 500 from moviesubtitles.org threw the source away for the remaining 1,493 titles of the run.
        // Now an error costs one of three strikes; only the third takes the source out of the run.
        if (answer.Fault is { Kind: Sources.SourceFault.Transient } voruebergehend)
        {
            string name = Api.Endpoints.Provenance.Name(quelle);
            int striche = Strich(name);
            _letzteFrageOhneAntwort = true;

            LogUtil.PerItem(_config.LogMode, _logger,
                "[Sub Scribe-D] {Source} search failed ({Reason}) — strike {Strike} of {Limit}, the source keeps its place — {File}",
                name,
                voruebergehend.Reason ?? voruebergehend.Kind.ToString(),
                striche,
                FehlschlaegeBisAusfall,
                Path.GetFileName(request.Name));

            if (striche >= FehlschlaegeBisAusfall)
            {
                // F-M1130 (operator order 20.12.2026: "Nur addicted, mst, tvst, f2m"): these four leave
                // this run on the third strike and get a dedicated hour fire; the rest keep F-M890.
                if (Stundenfeuer(name))
                {
                    MerkeQuelleTot(name, sofort: true);
                    ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleQuotaRecoveryFire(
                        upload: false,
                        DateTime.UtcNow,
                        "hour",
                        name);
                }
                else
                {
                    MerkeZwangspause(name);
                }
            }

            return null;
        }

        if (answer.Fault is { Kind: Sources.SourceFault.NoSearchBase })
        {
            LogUtil.Detail(_config.LogMode, _logger,
                "[Sub Scribe-D] {Source} was not asked — {Reason}",
                Api.Endpoints.Provenance.Name(quelle), answer.Fault.Reason ?? "no search base");
        }

        return answer;
    }

    /// <summary>
    /// F-M686: the search request to ONE source — everything this flow knows about the title, in
    /// our vocabulary. The order of the SOURCES stays a matter of the configuration
    /// (<see cref="DownloadQueryOrder"/>); here stands only what THIS source gets to hear.
    /// </summary>
    /// <param name="imdbId">The IMDb id, when known.</param>
    /// <param name="tmdbId">The TMDb number, when known.</param>
    /// <param name="name">The name of the title, as the source searches it.</param>
    /// <param name="isSeries">True for a series, false for a movie.</param>
    /// <param name="season">The season (0 = none).</param>
    /// <param name="episode">The episode (0 = none).</param>
    /// <param name="languages">The wanted languages, in the order of the run.</param>
    /// <param name="hearingImpaired">True = only HI, false = only normal, null = either.</param>
    /// <param name="wantsPack">Does the run search for a container?</param>
    /// <param name="earlyStop">The search width (F-M95), 0 when it does not apply.</param>
    /// <param name="year">The year, when known.</param>
    /// <param name="mediaNumber">F-M507: the number that the medium already has at this source.</param>
    /// <param name="osHash">The content hash of the file, when the source searches with it.</param>
    /// <returns>The request.</returns>
    private static Sources.SourceSearchRequest SearchRequestFor(
        string? imdbId,
        string? tmdbId,
        string name,
        bool isSeries,
        int season,
        int episode,
        IEnumerable<string> languages,
        bool? hearingImpaired,
        bool wantsPack,
        int earlyStop,
        int? year = null,
        string? mediaNumber = null,
        string? osHash = null,
        TimeSpan seasonMissTtl = default)
        => new()
        {
            ImdbId = string.IsNullOrWhiteSpace(imdbId) ? null : imdbId,
            TmdbId = string.IsNullOrWhiteSpace(tmdbId) ? null : tmdbId,
            Name = name ?? string.Empty,
            IsSeries = isSeries,
            Season = isSeries && season > 0 ? season : null,
            Episode = isSeries && episode > 0 ? episode : null,
            Languages = languages.ToList(),
            HearingImpaired = hearingImpaired,
            WantsPack = wantsPack,
            EarlyStop = earlyStop,
            Year = year,
            MediaNumber = mediaNumber,
            OsHash = osHash,
            SeasonMissTtl = seasonMissTtl,
        };

    /// <summary>
    /// F-M686: a candidate of the boundary in the shape that this flow already knows — with ITS
    /// statements (season and episode, as the source names them). No id is built or
    /// parsed here: what the source keeps is passed through.
    /// </summary>
    /// <param name="c">The candidate of the engine.</param>
    /// <param name="quelle">The source that delivered it.</param>
    /// <returns>The candidate of the run.</returns>
    private static SubtitleCandidate CandidateOf(Sources.SourceCandidate c, Configuration.SubtitleProvider quelle)
    {
        ArgumentNullException.ThrowIfNull(c);
        return new SubtitleCandidate
        {
            Provider = quelle,
            ReleaseName = c.ReleaseName,
            Language = c.Language,
            Url = c.Address ?? c.Handle,
            Handle = c.Handle ?? string.Empty,
            Season = c.Season,
            Episode = c.Episode,
            EpisodeFrom = c.EpisodeFrom,
            EpisodeEnd = c.EpisodeEnd,
            FullSeason = c.IsPack,
            FpsLiteral = c.Fps > 0 ? c.Fps : null,
            HearingImpaired = c.HearingImpaired,
            DownloadCount = c.Downloads,
            NId = c.ReportId ?? string.Empty,
            OriginalName = c.OriginalName ?? string.Empty,
            SubdlId = c.EntryId ?? string.Empty,
            Author = c.Author ?? string.Empty,
            ContainerFileCount = c.ContainerFileCount, // F-M760
            UnpackFiles = c.Members
                .Select(m => new SubtitleUnpackFile
                {
                    Name = m.FileName,
                    Season = m.Season,
                    Episode = m.Episode,
                    HearingImpaired = m.HearingImpaired,
                })
                .ToList(),
        };
    }

    /// <summary>
    /// F-M686: the same candidate, but with the statements that THIS run asked for — the path of the
    /// additional sources. There the language of the run stands on the candidate (so it always was), and season
    /// and episode are those of the request, not those of a container list.
    /// </summary>
    /// <param name="c">The candidate of the engine.</param>
    /// <param name="quelle">The source that delivered it.</param>
    /// <param name="language">The language that this run asked for.</param>
    /// <param name="season">The season of the request.</param>
    /// <param name="episode">The episode of the request.</param>
    /// <returns>The candidate of the run.</returns>
    private static SubtitleCandidate CandidateOf(
        Sources.SourceCandidate c, Configuration.SubtitleProvider quelle, string language, int season, int episode)
    {
        SubtitleCandidate cand = CandidateOf(c, quelle);
        cand.Language = (language ?? string.Empty).ToUpperInvariant();
        cand.Season = season;
        cand.Episode = episode;
        return cand;
    }

    /// <summary>
    /// F-M686: the boundary's answer to a fetch in the shape that this flow knows — bytes,
    /// name in the container, verdict of this attempt. The status of the source travels along, so that a
    /// genuine empty answer (<see cref="DownloadOutcome.GenuineEmpty"/>) stays distinguishable from "no fetch"
    /// (F-M455).
    /// </summary>
    /// <param name="answer">The answer of the engine.</param>
    /// <param name="route">The route for the diagnosis (name of the source).</param>
    /// <returns>The verdict of this attempt.</returns>
    /// <summary>
    /// F-M821: delegate a source's brake (406/429) to the recovery fire — wait it out once, then
    /// fetch the same handle again. The waiting time comes from the answer (<c>RetryAfterSeconds</c>); if it names
    /// none, <see cref="WaitOutDailyLimitAsync"/> decides with the allowance of the source asked
    /// and otherwise the emergency anchor.
    /// </summary>
    /// <param name="answer">The answer of the source.</param>
    /// <param name="engine">The engine that was asked.</param>
    /// <param name="griff">The handle of the candidate.</param>
    /// <param name="episode">The episode (0 = none).</param>
    /// <param name="member">The name in the container, or null.</param>
    /// <param name="season">The season (0 = none).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="language">The language, when the request carried it.</param>
    /// <returns>The answer — the old one, when it was no brake or the waiting out did not help.</returns>
    private async Task<Sources.SourceFetchAnswer> DelegateSourceRateLimitAsync(
        Sources.SourceFetchAnswer answer,
        Sources.ISourceEngine engine,
        string griff,
        int episode,
        string? member,
        int season,
        CancellationToken ct,
        string? language = null)
    {
        if (answer.Fault is not { Kind: Sources.SourceFault.RateLimited } bremse)
        {
            return answer;
        }

        DateTime? frist = bremse.RetryAfterSeconds is { } sekunden && sekunden > 0
            ? DateTime.UtcNow.AddSeconds(sekunden)
            : null;

        LogUtil.Normal(
            _logger,
            "[Sub Scribe-D] {Source} says the allowance is spent ({Reason}) — handing the wait to the recovery fire (F-M821).",
            engine.Capabilities.DisplayName,
            bremse.Reason ?? "rate limited");

        if (!await WaitOutDailyLimitAsync(engine.Capabilities.Key, ct, frist).ConfigureAwait(false))
        {
            // F-M844: the source may not for this run — that is a skip, not a reject.
            return Sources.SourceFetchAnswer.Because(
                new Sources.SourceFaultInfo(Sources.SourceFault.QuotaSpent, "quota-exhausted"));
        }

        _watchdog?.Heartbeat();
        return await engine
            .FetchAsync(
                episode > 0 || member is not null || season > 0
                    ? new Sources.SourceFetchRequest(griff, episode, member) { Season = season, Language = language }
                    : new Sources.SourceFetchRequest(griff) { Language = language },
                ct)
            .ConfigureAwait(false);
    }

    private static DownloadOutcome OutcomeOf(Sources.SourceFetchAnswer answer, string route)
    {
        ArgumentNullException.ThrowIfNull(answer);

        // F-M1033: the container was fetched, but no episode out of it. That is a paid fetch —
        // it is counted, and the run continues with the next candidate.
        if (answer.ContainerOnly)
        {
            return new DownloadOutcome
            {
                Status = answer.Status == 0 ? 200 : answer.Status,
                Bytes = 0,
                Route = route,
                ServedFromCache = answer.ServedFromCache,
                ContainerOnly = true,
                ContainerSubtitles = answer.ContainerSubtitles,
            };
        }

        if (answer.HasBytes)
        {
            return new DownloadOutcome
            {
                Status = answer.Status == 0 ? 200 : answer.Status,
                Bytes = answer.Bytes.Length,
                Route = route,
                // F-M998: an answer from the source's store is NO fetch and does not count. The
                // mark is set by the engine ("written 24.2 h ago"); here it got lost so far,
                // and a pack from the store stood as a download in the statistics.
                ServedFromCache = answer.ServedFromCache,
                Content = answer.Bytes,
                // F-M998: if the body carries a container (ZIP), it counts its entries. That applies to
                // EVERY source — even a "single" fetch at opensubtitles.com can carry HI and non-HI in
                // one ZIP: one file, two subtitles.
                ContainerSubtitles = answer.ContainerSubtitles > 0
                    ? answer.ContainerSubtitles
                    : Api.ArchiveDiskCache.CountSubtitleEntries(answer.Bytes),
                Member = string.IsNullOrWhiteSpace(answer.FileName) ? null : answer.FileName,
            };
        }

        if (answer.Fault is { Kind: Sources.SourceFault.QuotaSpent })
        {
            // F-M844: no fetch, no reject — a skip with its own word.
            return DownloadOutcome.Skip(answer.Fault.Reason ?? "quota-exhausted");
        }

        return new DownloadOutcome
        {
            Status = answer.Status,
            Route = route,
            Error = answer.Fault?.Reason,
        };
    }

    private async Task<CandidateAttempt> DownloadCandidateRawAsync(
        SubtitleCandidate cand, int season, int episode, CancellationToken ct)
    {
        // F-M494: the last door before the network. Every caller already checks itself and skips
        // the candidate (the pass with `continue`, so that the other source keeps going) — here
        // the check still stands a second time, because the repetitions of this fetch
        // (429, empty answer, quota) also run through this method, and a run does not re-read the switch
        // during its lifetime.
        if (!SourceAllowed(cand.Provider))
        {
            return new CandidateAttempt(null, null, DownloadOutcome.None("source-off"));
        }

        // F-M497: the second door of the same question — a source without configuration (SubDL without
        // API key resp. without login pair) is not fetched, not even from a list that
        // still comes from an earlier configuration.
        if (!_config.IsConfiguredForDownload(cand.Provider))
        {
            return new CandidateAttempt(null, null, DownloadOutcome.None("source-unconfigured"));
        }

        // F-M594: the slot BEFORE the fetch — measured from the end of the last real transfer,
        // not blindly after the save. Thus the configured rate is the actual rate:
        // the audio fit and gate checks of the next track are part of the pause, not a surcharge.
        // The repetitions of this fetch (429, empty answer, F-M455) also pass through here and
        // get their own slot — a repetition is a transfer as well.
        // F-M954 (order 10.12.2026): what is waited for is "current download starts minus last
        // download ended", namely the REST up to the configured rate (500/h = 7.2 s, without
        // jitter). Whatever work the track had in between counts along — nothing is blindly
        // made up, only what is missing is added.
        TimeSpan slotWartezeit = await _limiter.WaitForTransferSlotAsync(ct).ConfigureAwait(false);
        if (slotWartezeit > TimeSpan.Zero)
        {
            LogUtil.PerItem(
                _config.LogMode,
                _logger,
                "[Sub Scribe-D] transfer slot — {Rate}/h = {Interval} ms; the {Waited} ms left were waited (F-M954)",
                _limiter.TransfersPerHour,
                _limiter.TransferIntervalMs(),
                (int)slotWartezeit.TotalMilliseconds);
        }


        // F-M485/F-M504: a candidate is fetched at ITS source. There is no second path any more.
        // F-M1125: ONE fetch path for every source. The capability `OwnsArchiveFetch` is gone —
        // SubDL is a source like the other seven: its bytes come through its own engine, and the
        // engine uses the run's shared archive cache. What stays is the pack guard below, because
        // only sources that OFFER containers carry an entry list at all.
        Sources.SourceCapabilities caps = CapsOf(cand.Provider);

        // F-M464: the verdict of this attempt travels WITH the attempt (CandidateAttempt.Outcome).
        // A candidate that is thrown away before any request carries status 0, which reads "no
        // request made" — it can never quote what the previous candidate's request answered.

        // F-M471 (operator order 12.11.2026: "Always the archive as a whole. Into the cache, then
        // unpack. Harmonise the paths on v2"): ONE way to the bytes. The archive is fetched
        // whole, it lands in the disk cache, and the wanted episode is unpacked from that body.
        // The address is a parameter — the nId when the entry carries one, else the entry's own
        // url — so there is no member url and no single-file shortcut left. A whole archive costs
        // one download unit and serves every further episode of the same pack from the cache
        // (measured 12.11.2026: 79 member fetches from 38 packs, 41 of them for two archives);
        // a season zip of .srt files is one or two megabytes, so the bytes never justified
        // splitting the way in the first place.
        // F-M215 stays: the archive is resolved to OUR episode, never "the first .srt".
        SubtitleUnpackFile? want = null;
        if (cand.UnpackFiles.Count > 0 && (episode > 0 || season > 0))
        {
            want = cand.FindUnpackFile(season, episode);
            if (want == null)
            {
                // The pack carries a file list but nothing matches our episode. Taking the first
                // entry would write the wrong episode's text next to this file — worse than not
                // saving anything, so treat it as no candidate (F-M215).
                _logger.LogWarning(
                    "[Sub Scribe-D] pack {Release} has {N} files but none for S{Season}E{Episode} — candidate skipped instead of saving the wrong episode.",
                    cand.ReleaseName, cand.UnpackFiles.Count, season, episode);
                return new CandidateAttempt(null, null, DownloadOutcome.None("candidate"));
            }

            if (_config.LogMode >= LogLevelMode.Debug)
            {
                LogUtil.Detail(_config.LogMode, _logger,
                    "[Sub Scribe-D] unpack pick S{Season}E{Episode} from pack {Release} → {File} (HI={Hi})",
                    season, episode, cand.ReleaseName, want.Name, want.HearingImpaired);
            }
        }

        DownloadOutcome archive = await FetchArchiveAsync(caps, cand, ct, season, episode, want?.Name).ConfigureAwait(false);

        if (archive.Content is { Length: > 0 })
        {
            if (want != null)
            {
                // Info, not Detail: this line marks every episode served from the ARCHIVE instead
                // of its own member URL — once per pack the archive is fetched, every further
                // episode of the same pack is a cache hit.
                _logger.LogInformation(
                    "[Sub Scribe] pack served whole — {N} file(s) per archive fetch: {Release}",
                    cand.UnpackFiles.Count, cand.ReleaseName);
            }

            return new CandidateAttempt(archive.Content, want, archive);
        }

        if (want != null)
        {
            _logger.LogWarning(
                "[Sub Scribe-D] pack {Release} did not resolve S{Season}E{Episode} from the archive — nothing saved.",
                cand.ReleaseName, season, episode);
        }

        return new CandidateAttempt(null, want, archive);

    }


    /// <summary>
    /// F-M384/F-M474: what a candidate COSTS this run, and how much it covers. The scarce unit is a
    /// download (50 a day), so nothing that costs one is taken while something free is on offer,
    /// and a season pack is preferred over a single at the same price because one fetch serves every
    /// episode of the season (F-M472 hands them over).
    /// <para>
    /// <c>4</c> pack that carries this episode, archive cached (free, and free for the season);
    /// <c>3</c> single file, archive cached (free, this episode only);
    /// <c>2</c> pack that carries this episode, must be fetched (one unit, whole season);
    /// <c>1</c> single file, must be fetched (one unit, one episode);
    /// <c>0</c> pack without this episode — it could not serve it at all.
    /// </para>
    /// </summary>
    /// <param name="c">Candidate from the search.</param>
    /// <param name="season">Wanted season (0 = unknown).</param>
    /// <param name="episode">Wanted episode (0 = unknown).</param>
    /// <returns>Cost rank, higher wins.</returns>
    private long CandidateRank(SubtitleCandidate c, int season, int episode)
    {
        bool cached = _api.IsEntryArchiveCached(c.NId);

        if (c.UnpackFiles.Count >= 2)
        {
            if (season <= 0 && episode <= 0)
            {
                return 0;
            }

            return c.FindUnpackFile(season, episode) != null
                ? (cached ? 4 : 2)
                : 0;
        }

        return cached ? 3 : 1;
    }

    private long Score(SubtitleCandidate c, string videoBase)
    {
        long score = 0;
        string? vfGroup = videoBase.Contains('-', StringComparison.Ordinal) ? videoBase.Split('-')[^1].TrimEnd(']').Trim() : null;
        if (vfGroup != null && c.ReleaseName.Contains('-', StringComparison.Ordinal))
        {
            string subGroup = c.ReleaseName.Split('-')[^1].TrimEnd(']').Trim();
            if (string.Equals(subGroup, vfGroup, StringComparison.OrdinalIgnoreCase))
            {
                score += _config.DownloadScoreWeightGroup;
            }
        }

        var vfTokens = Tokenize(videoBase);
        var subTokens = Tokenize(c.ReleaseName);
        score += (long)vfTokens.Intersect(subTokens, StringComparer.OrdinalIgnoreCase).Count() * _config.DownloadScoreWeightToken;
        // (19.09.2026): tie-breaker restored — the v1 client parses
        // download_count (ScribeApiClient line ~1526), so the criterion works
        // Again; 's removal reason ("v2 carries no count") no longer applies.
        score += Math.Min(c.DownloadCount, 500) * _config.DownloadScoreWeightDownload; // capped tie-breaker
        return score;
    }

    /// <summary>Video FPS from the item's primary video stream (F-M43 Stufe 1). Null when unknown.</summary>
    private double? GetVideoFps(BaseItem item)
    {
        try
        {
            var streams = _mediaSourceManager.GetMediaStreams(item.Id);
            var video = streams?.FirstOrDefault(s => s.Type == MediaStreamType.Video);
            if (video != null && video.AverageFrameRate != 0)
            {
                return video.AverageFrameRate;
            }

            if (video != null && video.RealFrameRate != 0)
            {
                return video.RealFrameRate;
            }
        }
        catch
        {
        }

        return null;
    }

    private static HashSet<string> Tokenize(string s) =>
        new(s.Split(new[] { '.', '_', ' ', '-' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);


    /// <summary>Strict UTF-8: throws on a byte sequence that is not UTF-8 — the signal to look at the language.</summary>
    private static readonly System.Text.UTF8Encoding StrictUtf8 =
        new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // F-M536 and F-M936: the legacy codepage per language stands ONCE, in `Api/SubtitleTextDecoding.cs`
    // (`CodepageFor`), and `DecodeSrt` calls it. The second table formerly maintained here has
    // been dropped: it knew no western language and let UTF-8 decode with replacement characters,
    // which destroyed every umlaut (F-M936).

    /// <summary>
    /// Decode SRT bytes with BOM detection (UTF-8/UTF-16LE/UTF-16BE) before any QA parse. The old
    /// hard-coded UTF-8 read mangled valid UTF-16 files (live case Coherence.zh: valid file appeared
    /// cue-less → false-positive structure reject).
    /// </summary>
    /// <remarks>
    /// F-M187: this is the ONLY path from downloaded bytes to text. Every
    /// consumer (QA parse, runtime check, content hash) must go through it —
    /// a caller using <c>Encoding.UTF8.GetString</c> directly turns a UTF-16
    /// payload into mojibake, and then the hash computed at download time no
    /// longer equals the hash the upload side computes later over the same
    /// file, so <c>IsContentKnown</c> misses and the file is uploaded again.
    /// The runtime check degrades silently as well: NUL bytes break the
    /// timecode regex, so it reports "matches" without actually checking.
    /// <para>
    /// F-M536: without a BOM the bytes are first tried as strict UTF-8. Only when that FAILS does the
    /// language's own codepage step in — measured on the site's real files, Arabic arrived as cp1256,
    /// Greek as cp1253, Bulgarian as cp1251 and were rendered as <c>�</c> before this. Pure-ASCII or
    /// already-UTF-8 payloads never reach the codepage branch, so nothing that works today changes.
    /// </para>
    /// </remarks>
    /// <param name="bytes">Payload as fetched.</param>
    /// <param name="language">Language of the candidate, for the legacy-codepage fallback.</param>
    /// <returns>The text of the file.</returns>
    /// <summary>
    /// F-M877 (operator order 01.12.2026: "only remove the tvst and mst banner", "log line is ok"):
    /// removes the banner line of the aggregator sites from the bytes — BEFORE the gates, so that the gates
    /// judge exactly what is saved. It is recognised by the host name in the text
    /// (<see cref="Qa.QaGates.StripBanners"/>); foreign advertising stays.
    /// F-M882 (02.12.2026): the list of hosts also carries `addic7ed.com` — the line
    /// `Se7enOfNin9 for addic7ed.com` came from an opensubtitles.com file and stayed so far.
    /// </summary>
    /// <para>
    /// F-M882 (operator order 02.12.2026: "Then build it as planned"): this method is the
    /// ONE place where a fetched subtitle is prepared for gates and store —
    /// invisible cues fall away, the banner line of the aggregator sites falls away, the result is
    /// canonical. Before, the same two steps lay at four places in the flow (HI fetch,
    /// HI repetition, sibling file, gate, storage path) — one copy more as soon as a fifth
    /// fetch path is added.
    /// </para>
    /// <param name="raw">The bytes as they came from the source (null when nothing came).</param>
    /// <param name="language">Language code for the character encoding.</param>
    /// <param name="fileForLog">File name for the log line, or null for silent removal.</param>
    /// <returns>The cleaned bytes, unchanged when there was nothing to remove — or null.</returns>
    /// <summary>
    /// F-M883: the banner patterns from the setting, read in ONCE at startup. A run does not
    /// re-read them — the operator said so ("reading in only at start"), and a run
    /// should not change during its lifetime. Unusable lines are discarded individually
    /// and reported once; if the setting is empty, the plugin's default applies.
    /// </summary>
    /// <returns>The compiled patterns.</returns>
    private IReadOnlyList<Regex> BannerMuster()
    {
        if (_bannerMuster != null)
        {
            return _bannerMuster;
        }

        string quelle = _config.DownloadBannerPatterns ?? string.Empty;
        var zeilen = quelle.Split('\n').Select(z => z.Trim()).Where(z => z.Length > 0).ToList();
        if (zeilen.Count == 0)
        {
            _bannerMuster = Qa.QaGates.DefaultBannerPatterns;
            return _bannerMuster;
        }

        Regex[]? kompiliert = Qa.QaGates.CompileBannerPatterns(zeilen);
        int brauchbar = kompiliert?.Length ?? 0;
        if (brauchbar < zeilen.Count)
        {
            _logger.LogWarning(
                "[Sub Scribe-D] banner patterns: {Invalid} of {Total} line(s) are not valid regular expressions and are ignored",
                zeilen.Count - brauchbar, zeilen.Count);
        }

        _bannerMuster = kompiliert is { Length: > 0 } ? kompiliert : Array.Empty<Regex>();
        return _bannerMuster;
    }

    private IReadOnlyList<Regex>? _bannerMuster;

    private byte[]? PrepareFetchedBytes(byte[]? raw, string? language, string? fileForLog = null)
    {
        // F-M935: container first, then everything else. A file in ASS, MicroDVD or WebVTT
        // would otherwise fail not on ONE check but on all — and the log calls it
        // "structure", as if the file were broken.
        raw = ConvertForeignContainer(raw, language, fileForLog);

        if (raw is not { Length: > 0 })
        {
            return raw;
        }

        byte[]? korrigiert = CorrectInvisibleCues(raw, language);
        if (korrigiert is not { Length: > 0 })
        {
            return korrigiert;
        }

        var (clean, removed) = Qa.QaGates.StripBanners(DecodeSrt(korrigiert, language), BannerMuster());
        if (removed == 0)
        {
            return korrigiert;
        }

        if (!string.IsNullOrEmpty(fileForLog))
        {
            LogUtil.PerItem(_config.LogMode, _logger,
                "[Sub Scribe-D] {File} [{Lang}] — {Count} Bannerzeile(n) der Sammelseite entfernt (F-M877)",
                fileForLog, language, removed);
        }

        return ContentHashRegistry.EncodeCanonical(clean);
    }

    /// <summary>
    /// Brings a foreign container (ASS/SSA, MicroDVD, WebVTT) into SRT before any gate sees it
    /// (F-M935). SRT and unknown bytes come back unchanged; a MicroDVD file without a frame rate
    /// is left alone on purpose, because a guessed rate moves every timestamp.
    /// </summary>
    /// <param name="raw">The bytes as fetched.</param>
    /// <param name="language">The language of the request, used for the codepage.</param>
    /// <param name="fileForLog">The file name for the log line and the frame rate hint.</param>
    /// <returns>SRT bytes when converted, the input otherwise.</returns>
    private byte[] ConvertForeignContainer(byte[]? raw, string? language, string? fileForLog)
    {
        if (raw is not { Length: > 0 })
        {
            return raw ?? Array.Empty<byte>();
        }

        try
        {
            string text = DecodeSrt(raw, language);
            Qa.SubtitleFormat format = Qa.SubtitleFormats.Sniff(text);
            if (format is Qa.SubtitleFormat.Srt or Qa.SubtitleFormat.Unknown)
            {
                return raw;
            }

            if (!Qa.SubtitleFormats.TryConvert(text, fileForLog, out string srt, out int inCues, out int outCues))
            {
                if (!string.IsNullOrEmpty(fileForLog))
                {
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe-D] {File} [{Lang}] — {Format} nicht umgewandelt (Bildrate unbekannt oder keine Cues)",
                        fileForLog, language, format);
                }

                return raw;
            }

            if (!string.IsNullOrEmpty(fileForLog))
            {
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[Sub Scribe-D] {File} [{Lang}] — {Format} nach SRT umgewandelt ({In} → {Out} Cues, F-M935)",
                    fileForLog, language, format, inCues, outCues);
            }

            return System.Text.Encoding.UTF8.GetBytes(srt);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Sub Scribe-D] Behälter-Umwandlung übersprungen");
            return raw;
        }
    }

    private static string DecodeSrt(byte[] bytes, string? language = null)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return System.Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        if (bytes.Length >= 2)
        {
            if (bytes[0] == 0xFF && bytes[1] == 0xFE) return System.Text.Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes[0] == 0xFE && bytes[1] == 0xFF) return System.Text.Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (System.Text.DecoderFallbackException)
        {
        }

        // F-M536 stays: without a language indication nothing is guessed — then lossy UTF-8 applies,
        // and a replacement character shows that the language is missing.
        if (string.IsNullOrWhiteSpace(language))
        {
            return System.Text.Encoding.UTF8.GetString(bytes);
        }

        // F-M936: WITH a language the same helper runs as everywhere else — one decoder,
        // not two. For a western language cp1252 is the default of the site and of Windows;
        // the lossy UTF-8 decoding turned every umlaut into a replacement character (measured:
        // 195 umlauts in a 43,312-byte file, all to U+FFFD, not a single one preserved).
        return Api.SubtitleTextDecoding.Decode(bytes, language);
    }


    /// <summary>F-M43 Stufe 2: SRT cue span vs item runtime, tolerance from config. Returns (ok, reason).</summary>
    private bool RuntimeMatches(BaseItem item, byte[] srtBytes, string? language, out string? reason)
    {
        reason = null;
        bool episode = item is Episode;
        int floorSec = Qa.RuntimeWindow.FloorFor(episode);
        if ((item.RunTimeTicks ?? 0) <= 0)
        {
            return true; // no runtime metadata
        }

        string content = DecodeSrt(srtBytes, language);
        long firstStart = -1, lastEnd = -1;
        var timeRegex = CueTimeRegex; // F-M1087: built once, not per check
        foreach (Match m in timeRegex.Matches(content))
        {
            long start = ToMs(m, 1);
            long end = ToMs(m, 5);
            if (firstStart < 0)
            {
                firstStart = start;
            }

            lastEnd = Math.Max(lastEnd, end);
        }

        if (firstStart < 0 || lastEnd <= firstStart)
        {
            return true; // unparseable SRT → skip check (fail-open)
        }

        long spanSec = (lastEnd - firstStart) / 1000;
        long runtimeSec = (item.RunTimeTicks ?? 0) / TimeSpan.TicksPerSecond;

        // F-M43: the window is a floor plus a share of the runtime, never the floor alone — a long
        // film carries long credits, and a subtitle that stops with the dialogue is complete.
        int sharePercent = _config.DownloadRuntimeToleranceSharePercent;
        long toleranceSec = Qa.RuntimeWindow.ToleranceSeconds(floorSec, runtimeSec, sharePercent);
        if (!Qa.RuntimeWindow.Covers(spanSec, runtimeSec, floorSec, sharePercent))
        {
            reason = $"span {spanSec}s vs runtime {runtimeSec}s (tolerance ±{toleranceSec}s)";
            return false;
        }

        return true;
    }

    private static long ToMs(Match m, int groupStart)
    {
        int h = int.Parse(m.Groups[groupStart].Value, System.Globalization.CultureInfo.InvariantCulture);
        int min = int.Parse(m.Groups[groupStart + 1].Value, System.Globalization.CultureInfo.InvariantCulture);
        int s = int.Parse(m.Groups[groupStart + 2].Value, System.Globalization.CultureInfo.InvariantCulture);
        int ms = int.Parse(m.Groups[groupStart + 3].Value, System.Globalization.CultureInfo.InvariantCulture);
        return ((h * 60L + min) * 60L + s) * 1000L + ms;
    }

    /// <summary>
    /// Kill-safe atomic write (NF-4): writes to a temp file next to the target,
    /// then renames. A crash mid-write leaves the temp file (cleaned on the next
    /// run) — the target file never exists in a half-written state, so a subtitle
    /// is either fully there or counts as missing again.
    /// </summary>
    private static async Task AtomicWriteAsync(string targetPath, byte[] bytes, CancellationToken ct)
    {
        string tmpPath = targetPath + ".part";
        await File.WriteAllBytesAsync(tmpPath, bytes, ct).ConfigureAwait(false);
        File.Move(tmpPath, targetPath, overwrite: true);
    }

    /// <summary>
    /// The file names of one directory, or null when it cannot be listed.
    /// <para>
    /// F-M315: used to pick a free slot out of the reserved original block. Null and "empty" are kept
    /// apart on purpose — an empty set would hand out slot 99 to a file that may well be sitting
    /// there, and the write would then overwrite an original the operator wants to keep. A caller
    /// that cannot list must refuse, not guess.
    /// </para>
    /// </summary>
    /// <param name="directory">Directory to list.</param>
    /// <returns>File names, or null when the listing failed.</returns>
    private static System.Collections.Generic.HashSet<string>? SidecarNamesInDirectory(string directory)
    {
        try
        {
            var names = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string f in Directory.EnumerateFiles(directory, "*.srt"))
            {
                names.Add(Path.GetFileName(f));
            }

            return names;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Parses a release file name into (title, year, isSeries) for the TMDb fallback when
    /// Jellyfin's own metadata is unusable.
    /// </summary>
    /// <remarks>
    /// F-M251 (29.09.2026): this used to be a SECOND name parser with its own SxxExx regex,
    /// its own year regex and its own quality-tag list. It therefore kept every gap the main
    /// parser had already closed — measured on the test instance, the download side still
    /// resolved the Cunk name as the strand "BBC Documentaries" while the upload side had
    /// been fixed (F-M249b) — and any future name shape would have had to be fixed twice.
    /// It now delegates to <see cref="MediaNameParser"/>, which is the single authority for
    /// what a file name means. The return shape is unchanged.
    /// </remarks>
    /// <summary>F-M348: characters that make a parsed title unusable as a search term.</summary>
    private static readonly System.Buffers.SearchValues<char> UnusableTitleChars =
        System.Buffers.SearchValues.Create("%[](){}");

    /// <summary>F-M346: the whole parse — the fallback needs the id and the season/episode too.</summary>
    private static ParsedMediaName ParseFileNameForIds(string fileName) => MediaNameParser.Parse(fileName);

    private (string? Imdb, string? Tmdb, int Season, int Episode, bool IsSeries) ResolveIds(BaseItem item)
    {
        switch (item)
        {
            case Episode ep:
                string? seriesImdb = null;
                string? seriesTmdb = null;
                ep.Series?.ProviderIds?.TryGetValue("Imdb", out seriesImdb);
                ep.Series?.ProviderIds?.TryGetValue("Tmdb", out seriesTmdb);
                return (NormalizeId(seriesImdb), NormalizeId(seriesTmdb), ep.ParentIndexNumber ?? 0, ep.IndexNumber ?? 0, true);
            case Movie movie:
                string? imdb = null;
                string? tmdb = null;
                movie.ProviderIds?.TryGetValue("Imdb", out imdb);
                movie.ProviderIds?.TryGetValue("Tmdb", out tmdb);
                return (NormalizeId(imdb), NormalizeId(tmdb), 0, 0, false);
            default:
                return (null, null, 0, 0, false);
        }
    }

    /// <summary>
    /// Treats empty/whitespace/placeholder IDs (e.g. "0") as missing so the TMDB
    /// ladder and the skip logic handle them consistently.
    /// </summary>
    /// <summary>
    /// F-M450: remembers a defect and files the report once the SAME candidate has failed a SECOND
    /// time. The store row is the memory: first failure writes it, the next run reads it and only
    /// then reports. Nothing is reported on a single observation — one empty answer can be a
    /// hiccup on SubDL's side, two are a broken package.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="lang">Language code.</param>
    /// <param name="cand">The candidate that failed.</param>
    /// <param name="finding">Naked finding.</param>
    /// <param name="kind">"empty" (does not block) or "qa" (blocks, as before).</param>
    /// <param name="summary">Run summary.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    private async Task RememberAndReportAsync(
        string itemId, string lang, SubtitleCandidate cand, string finding, string kind,
        DownloadRunSummary summary, CancellationToken ct)
    {
        // F-M876: the same neutral id as in the two gate branches.
        string kennung = RemoteIdOf(cand);
        if (string.IsNullOrEmpty(kennung) || string.IsNullOrWhiteSpace(finding))
        {
            return;
        }

        _qaFails.RecordSkippedCandidates(
            itemId,
            lang,
            new[] { kennung },
            Api.Endpoints.Provenance.Name(cand.Provider),
            RejectReason.CandidateRejected,
            new Dictionary<string, ReportFacts>
            {
                [kennung] = new ReportFacts(kennung, finding, cand.ReleaseName)
            },
            kind);

        // Operator order 09.11.2026: no second sighting. Every observed defect is filed in the run
        // that observed it — a measured gate verdict as much as an answer that carried nothing.
        // ReportedUtc is what keeps a filing from happening twice; the wait was never a safety net,
        // it only delayed a diagnosis that was already made.
        if (!Sources.SourceSwitches.ReportsBroken(cand.Provider, _config))
        {
            return;
        }

        var row = _qaFails.GetRows(itemId, lang)
            .FirstOrDefault(r => string.Equals(r.SourceId, kennung, StringComparison.Ordinal)
                                 && string.Equals(r.Kind, kind, StringComparison.Ordinal));
        if (row != null && row.ReportedAt == null)
        {
            QueueReport(row);
        }
    }

    /// <summary>
    /// F-M473: notes the library an item belongs to, so the end of the run can tell it to look for
    /// new and updated files. Nested libraries resolve to the folder Jellyfin itself scans (F-M189).
    /// </summary>
    /// <param name="item">Item a subtitle was just saved for.</param>
    /// <param name="savedPath">The subtitle file that was written, if this call is a real save.</param>
    /// <summary>
    /// F-M1152: the sidecar of this language that already carries exactly this content, or null.
    /// <para>
    /// Only the CORRECTED block counts (slots 01–49). A file in the reserved block is the
    /// unprocessed original a correction keeps for the record — the operator asked for that pair,
    /// so it must never be the reason a real finding is not written.
    /// </para>
    /// </summary>
    /// <param name="contentHash">The hash of the text that is about to be written.</param>
    /// <param name="mediaPath">The media file the sidecar belongs to.</param>
    /// <param name="lang">The language of the finding.</param>
    /// <param name="hi">Whether the finding is the hearing-impaired variant.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The path of the identical sidecar, or null when there is none.</returns>
    private static async Task<string?> IdenticalCorrectedSidecarAsync(
        string contentHash, string mediaPath, string lang, bool hi, CancellationToken ct)
    {
        try
        {
            foreach (var eintrag in SidecarNaming.List(mediaPath))
            {
                if (eintrag.Lang is null
                    || !string.Equals(eintrag.Lang, lang, StringComparison.OrdinalIgnoreCase)
                    || eintrag.HearingImpaired != hi
                    || eintrag.Forced
                    || SidecarNaming.IsOriginalSidecar(eintrag.Path, mediaPath))
                {
                    continue;
                }

                string vorhanden;
                try
                {
                    vorhanden = await SubtitleTextDecoding.ReadAsync(eintrag.Path, lang, ct).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    continue;   // an unreadable file is no proof of anything
                }

                if (string.Equals(ContentHashRegistry.ComputeHash(vorhanden), contentHash, StringComparison.Ordinal))
                {
                    return eintrag.Path;
                }
            }
        }
        catch (Exception)
        {
            // No listing = no proof. The fetch is written as before rather than lost.
        }

        return null;
    }

    private void RememberSavedLibrary(BaseItem item, string? savedPath = null)
    {
        try
        {
            foreach (var folder in _libraryManager.GetCollectionFolders(item))
            {
                _librariesSaved.Add(folder.Id);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("[Sub Scribe-D] library lookup failed for {Item}: {Msg}", item.Id, ex.Message);
        }

        if (!string.IsNullOrWhiteSpace(savedPath))
        {
            _savedSubtitlePaths.Add(savedPath);
        }
    }

    /// <summary>
    /// F-M473 (operator order 12.11.2026): "trigger the function for new and updated subs for the
    /// lib (no full jf database scan)". Only libraries that received a
    /// subtitle are named, exactly once each, and only when the run really saved something — a dry
    /// run writes nothing, so it triggers nothing. Jellyfin queues the scan; the run does not wait.
    /// </summary>
    /// <param name="summary">The run summary that says whether anything was saved.</param>
    private void TriggerLibraryRefreshForSavedSubtitles(DownloadRunSummary summary)
    {
        // F-M473 (operator decision 15.12.2026: "Now as a fixed feature, no longer
        // toggleable"): the hand-over is no longer a setting. A run that wrote something
        // reports it to the library — always. Without it, Jellyfin would see its own files only
        // at the next scan, and exactly that window contributed to the double downloads
        // on 14.12.

        // F-M910: a container counts into its own pot (SeasonPacksDownloaded), not into
        // Downloaded. With `summary.Downloaded <= 0`, a run that wrote exclusively episodes from
        // season packs got no refresh — the files lay on disk and the
        // library learned nothing about them.
        if (summary.IsDryRun || summary.Downloaded + summary.SeasonPacksDownloaded <= 0 || _savedSubtitlePaths.Count == 0)
        {
            return;
        }

        // Exactly the dashboard's "scan library → search for new and updated files"
        // (jellyfin-web refreshdialog: mode "scan" sends MetadataRefreshMode AND ImageRefreshMode as
        // Default, Recursive, no replace), queued on the library the subtitles went into. Jellyfin 12
        // offers this per ITEM (IProviderManager.QueueRefresh); the only library-wide call is
        // ValidateMediaLibrary, the full database scan that was ruled out. Queued, not awaited.
        foreach (var libraryId in _librariesSaved)
        {
            try
            {
                var options = new MetadataRefreshOptions(new DirectoryService(_fileSystem))
                {
                    MetadataRefreshMode = MetadataRefreshMode.Default,
                    ImageRefreshMode = MetadataRefreshMode.Default,
                    ReplaceAllImages = false,
                    ReplaceAllMetadata = false,
                    ForceSave = false,
                    IsAutomated = false,
                    RemoveOldMetadata = false,
                };

                _providerManager.QueueRefresh(libraryId, options, RefreshPriority.High);
                LogUtil.Normal(_logger,
                    "[Sub Scribe-D] library {Library}: scan for new and updated files queued ({Count} subtitle(s) saved in this run, {Files} file(s) reported)",
                    libraryId.ToString("N"), summary.Downloaded, _savedSubtitlePaths.Count);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[Sub Scribe-D] library update for {Library} failed: {Msg}", libraryId.ToString("N"), ex.Message);
            }
        }
    }

    /// <summary>
    /// F-M472: remembers the season pack an episode was just served from, so the run loop can put
    /// the remaining episodes of the SAME release right after it. Only members that name the same
    /// release count: a pack of mixed releases is not "one release", and completeness of the season
    /// is deliberately NOT required (operator order 12.11.2026) — whatever the pack covers is served.
    /// </summary>
    /// <param name="item">The item that was just saved.</param>
    /// <param name="season">Season of that item.</param>
    /// <param name="episode">Episode number of that item.</param>
    /// <param name="cand">The candidate the file came from.</param>
    private void RememberPackCover(BaseItem item, int season, int episode, SubtitleCandidate cand)
    {
        // Never clear here. The item starts with a clean marker, and a save from a single-file entry
        // — the follow-up candidate after the pack already served the language — must not wipe the
        // cover the pack just recorded. Measured on the bench 13.11.2026: the pack saved at 09:11:03,
        // the follow-up one second later, and the hand-over found nothing.
        if (cand.UnpackFiles.Count < 2)
        {
            return; // one member is a single file, not a pack
        }

        // The pack IS the release: it answered this episode, so every member of the same entry
        // belongs to the release that just proved itself. No name comparison — measured on SubDL
        // 13.11.2026 (Sample Series S9, entry …-3055878) the pack is called
        // "Sample.Series.S09.1080p.AMZN.WEB-DL.DDP5.1.H.264-GRP" while its members are named
        // "Sample Series - S09E01 (JJJJ) WEB.eng.srt" …, so any string comparison against the pack
        // name — or between member names — only invents a way to drop members that are in fact
        // the same release. What separates releases is the entry, and the entry has already matched.
        var episodes = new SortedSet<int>();
        foreach (var member in cand.UnpackFiles)
        {
            int memberSeason = member.Season > 0 ? member.Season : season;
            if (memberSeason != season)
            {
                continue;
            }

            int memberEpisode = member.Episode > 0
                ? member.Episode
                : SubtitleCandidate.EpisodeFromFileName(member.Name, memberSeason);

            // The episode that was just served, and anything the pack itself could not name, is not
            // a lead for another item.
            if (memberEpisode <= 0 || memberEpisode == episode)
            {
                continue;
            }

            episodes.Add(memberEpisode);
        }

        if (episodes.Count == 0)
        {
            return;
        }

        _packCover = new PackCover(item is Episode ep ? ep.SeriesId : null, cand.ReleaseName, season, episodes);
    }

    /// <summary>
    /// F-M759: is this offer a season pack? Measured, not guessed: SubDL wraps EVERY delivery in a zip —
    /// on 25.11.2026, 75 of 85 saved downloads carried a <c>.zip</c> name and most of those were single
    /// films. The file NAME therefore proves nothing, and neither does the source's own "is pack" flag,
    /// which is already true when the archive lists one file (24.11.2026: nine such single-file zips).
    /// What decides is the member list: the archive carried at least two episodes.
    /// </summary>
    /// <param name="cand">The candidate the saved subtitle came from.</param>
    /// <returns>True when the bytes came out of a real season archive.</returns>
    private static bool IstSeasonPack(SubtitleCandidate cand)
        // F-M832: the engine says it, and indeed as `FullSeason` — the number of members is only the
        // second statement. subsource.net carries `files: null` on a season container (measured
        // 30.11.2026 on the container The.Rookie.S01.1080p…-NTb), so the container arrived with 0 announced
        // files and counted as an ordinary subtitle — although 20 episodes lay inside.
        => cand.FullSeason || cand.ContainerFileCount >= 2;

    /// <summary>
    /// F-M759: the identity of the archive behind a candidate — the entry id when the source names one,
    /// else its download address, else the release name. Used to count an archive once per run.
    /// </summary>
    /// <param name="cand">The candidate the saved subtitle came from.</param>
    /// <returns>A key that is stable for one archive within one run.</returns>
    private static string ArchivKennung(SubtitleCandidate cand)
        => !string.IsNullOrWhiteSpace(cand.NId) ? "n:" + cand.NId
            : !string.IsNullOrWhiteSpace(cand.Url) ? "u:" + cand.Url
            : "r:" + cand.ReleaseName;

    /// <summary>
    /// F-M759: counts a season pack instead of a subtitle. Only the FIRST episode served from one
    /// archive can count, and only when that save counts as a success at all.
    /// </summary>
    /// <param name="cand">The candidate the saved subtitle came from.</param>
    /// <param name="erfolg">Whether this save counts as a successful download.</param>
    /// <returns>True when a season pack is to be counted.</returns>
    private bool ZaehleSeasonPack(SubtitleCandidate cand, bool erfolg)
        => _gezaehlteArchive.Add(ArchivKennung(cand)) && erfolg;

    /// <summary>
    /// F-M988: counts ONE fetch — what came via the source, with what sits in the container.
    /// <para>
    /// Operator order 12.12.2026: "5 season packs with 32 subs in total — 5/32 downloaded,
    /// actually via source access, not via cache". Thus:
    /// </para>
    /// <para>
    /// (a) An answer from the archive cache is NO download — it cost no fetch.
    /// Until here it counted along, because nobody read <see cref="DownloadOutcome.ServedFromCache"/>.
    /// (b) What is counted is the fetch, not the success: if the candidate then fails
    /// a gate (runtime, content known), the bytes still came, and the
    /// subtitles in the container came along. Exactly that is why "4/0" stood before — four containers
    /// fetched, zero subtitles counted, because the counter hung on the save and not on the fetch.
    /// </para>
    /// <para>
    /// A season pack counts once per archive (<see cref="ZaehleSeasonPack"/>), its subtitles
    /// from the actual bytes (<see cref="Api.ArchiveDiskCache.CountSubtitleEntries"/>).
    /// </para>
    /// </summary>
    /// <summary>
    /// F-M998: the number of subtitles that ONE fetch brought. Public, so that the probe endpoint
    /// (<see cref="Api.StatsProbe"/>) tests exactly the function that counts in the run — a test against a
    /// copy of the rule would not prove the statistics.
    /// <para>
    /// Order: what the source said about the container during the fetch; otherwise the member count from
    /// its search; otherwise the listed members; otherwise the body itself.
    /// </para>
    /// </summary>
    /// <param name="dl">The fetch whose container count is checked.</param>
    /// <param name="cand">The candidate whose member count applies.</param>
    /// <param name="bytes">The delivered body.</param>
    /// <returns>The number of subtitles in this one fetch (at least 1).</returns>
    public static int SubtitleCountOf(DownloadOutcome dl, SubtitleCandidate cand, byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0)
        {
            return 0;
        }

        // F-M998 (finding from the run 13.12. 08:49): a number of 1 says NOTHING. The source reports
        // 1 when the fetch already delivered the unpacked single file — for a season pack with ten
        // episodes it then said "1", although the search knew ten members. Only from 2 on is the number
        // a statement about the container; below that the decision falls further back to the search.
        if (dl.ContainerSubtitles > 1)
        {
            return dl.ContainerSubtitles;
        }

        if (cand.ContainerFileCount > 0)
        {
            return cand.ContainerFileCount;
        }

        if (cand.UnpackFiles.Count > 0)
        {
            return cand.UnpackFiles.Count;
        }

        return Api.ArchiveDiskCache.CountSubtitleEntries(bytes);
    }

    private void ZaehleAbruf(DownloadOutcome dl, SubtitleCandidate cand, byte[]? bytes, DownloadRunSummary summary)
    {
        // F-M1033 (operator, 14.12.2026: "That is how it was meant from the start"): a fetched container
        // counts, even if no episode came out of it. Measured 14.12.2026: 46 season ZIPs loaded, all
        // rejected with "none matches episode 0" — paid, saved, and not a single number in the
        // statistics. The store hit stays excluded (F-M988): it cost nothing.
        bool behaelterOhneFolge = dl.ContainerOnly && dl.ContainerSubtitles > 1;

        if (dl.ServedFromCache || (!behaelterOhneFolge && (bytes == null || bytes.Length < 100)))
        {
            return;
        }

        // F-M998: the fetch delivers the chosen episode, not the container. The source names the number
        // of subtitles in the container along with it; if it is missing, the body itself counts.
        // Order: the number that the source named about the container during the fetch; otherwise the
        // member count from its search (`ContainerFileCount`, that is how tvst reports its season ZIP); otherwise
        // the listed members; otherwise the body itself. Without the second step, a
        // season ZIP would count as one file, because the fetch returns the chosen episode and not the archive.
        // F-M1029 (operator, 14.12.2026: "Always look inside, always count please"): a delivered
        // CONTAINER is always opened and counted — regardless of what the source
        // claims about it. A body that is NO archive, on the other hand, says nothing about the container: the
        // engine has then unpacked the wanted episode and delivers a file (measured 14.12.2026:
        // subf2m had a season ZIP with 23 entries, the body was one episode). For this
        // case the source's number applies (F-M998) — otherwise every season pack would count as one file with
        // one subtitle, and the line would read "380/380".
        int imKoerper = bytes is { Length: > 0 } && Api.ArchiveDiskCache.LooksLikeZip(bytes)
            ? Api.ArchiveDiskCache.CountSubtitleEntries(bytes)
            : 0;
        int subs = behaelterOhneFolge
            ? dl.ContainerSubtitles
            : (imKoerper > 0 ? imKoerper : SubtitleCountOf(dl, cand, bytes));
        if (imKoerper == 0)
        {
            LogUtil.Detail(_config.LogMode, _logger,
                "[Sub Scribe-D] body is one file, not a container \"{Release}\" — counting the source's figure ({N})",
                cand.ReleaseName, subs);
        }

        if (behaelterOhneFolge || IstSeasonPack(cand))
        {
            // F-M998: the line names every source of the number — otherwise the log does not reveal WHY
            // a season pack counts as one file.
            LogUtil.Detail(_config.LogMode, _logger,
                "[Sub Scribe-D] pack counted \"{Release}\" — {N} subtitle(s) (source {S}, members {M}, body {B}, from {P})",
                cand.ReleaseName, subs, dl.ContainerSubtitles, cand.ContainerFileCount != 0 ? cand.ContainerFileCount : cand.UnpackFiles.Count,
                Api.ArchiveDiskCache.CountSubtitleEntries(bytes), cand.Provider);

            if (ZaehleSeasonPack(cand, true))
            {
                summary.SeasonPacksDownloaded++;
                summary.SeasonPackSubs += subs;
            }

            return;
        }

        summary.Downloaded++;
        summary.DownloadedSubs += subs;

        // F-M1030: the single fetch names its number as well — otherwise the log does not reveal WHY
        // a line counts two subtitles, and the next reader is back to guessing.
        LogUtil.Detail(_config.LogMode, _logger,
            "[Sub Scribe-D] single counted \"{Release}\" — {N} subtitle(s) (body {B}, source {S}, from {P})",
            cand.ReleaseName, subs, Api.ArchiveDiskCache.CountSubtitleEntries(bytes), SubtitleCountOf(dl, cand, bytes), cand.Provider);
    }


    /// <summary>
    /// F-M450: files one stored defect with SubDL and marks the row when SubDL takes it. A report
    /// that is not taken (rate limited, refused) leaves the row unreported, so the next run picks it
    /// up again — deferred, never dropped and never sent twice.
    /// </summary>
    /// <param name="row">Stored defect.</param>
    /// <param name="lang">Language code.</param>
    /// <param name="summary">Run summary.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    /// <summary>
    /// F-M450: puts a confirmed row on the report queue. Filing happens after the walk, so nothing
    /// here can slow down or break a download unit.
    /// </summary>
    /// <param name="row">Confirmed defect.</param>
    /// <summary>
    /// F-M891 (operator objection 03.12.2026: "if the sister file is good, the affected file
    /// is not, is it. that heals it for us, but not for the source."): queues the finding for ONE
    /// file in the foreign container — even when another member of the same archive
    /// was accepted and the container is thus done for us.
    /// </summary>
    /// <param name="cand">The candidate (container) the file came from.</param>
    /// <param name="lang">The language it was fetched for.</param>
    /// <param name="mediaPath">The media file, only for traceability.</param>
    /// <param name="item">The Jellyfin item.</param>
    /// <param name="member">The name of the file in the container.</param>
    /// <param name="gateFailure">The verdict of the gate on exactly this file.</param>
    /// <summary>
    /// F-M891: the key under which a candidate is kept as "already fetched" within a run
    /// — source, foreign id, language and name. In memory only, never on disk.
    /// </summary>
    /// <param name="cand">The candidate.</param>
    /// <returns>The run lock key.</returns>
    private string KandidatSchluessel(SubtitleCandidate cand)
        => string.Join('|', Api.Endpoints.Provenance.Name(cand.Provider), RemoteIdOf(cand), cand.Language, cand.ReleaseName);

    /// <summary>
    /// F-M921 (operator order 06.12.2026: "As in the report database. Can also go into the
    /// report database"): the lock of a candidate whose content was already known now applies
    /// <b>65 days</b> instead of only in the running run. The operator had said "permanently no" —
    /// limited, not forever. The list is read once per run.
    /// </summary>
    /// <returns>The locked candidate keys; empty when the database is not readable.</returns>
    private HashSet<string> GesperrteKandidaten()
    {
        if (_duplikateGespeichert is not null)
        {
            return _duplikateGespeichert;
        }

        try
        {
            _duplikateGespeichert = _reports.LiveDuplicateKeys(DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "[Sub Scribe-D] duplicate block list unreadable ({Msg}) — only this run's block applies (F-M921).",
                ex.Message);
            _duplikateGespeichert = new HashSet<string>(StringComparer.Ordinal);
        }

        return _duplikateGespeichert;
    }

    /// <summary>
    /// F-M921: remember a candidate as "content already known" — in the run and for 65 days in the
    /// report database. An error while writing must not stop the run; then only the
    /// lock of this run applies.
    /// </summary>
    /// <param name="cand">The candidate.</param>
    /// <param name="mediaPath">The file on which the fetch ran.</param>
    private void MerkeBekanntenInhalt(SubtitleCandidate cand, string mediaPath)
    {
        string schluessel = KandidatSchluessel(cand);
        _duplikateImLauf.Add(schluessel);
        try
        {
            _reports.RememberDuplicate(
                schluessel,
                Api.Endpoints.Provenance.Name(cand.Provider),
                cand.Language,
                cand.ReleaseName,
                Path.GetFileName(mediaPath));
            GesperrteKandidaten().Add(schluessel);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "[Sub Scribe-D] duplicate block not written ({Msg}) — only this run's block applies (F-M921).",
                ex.Message);
        }
    }

    private void QueueReportForMember(
        SubtitleCandidate cand,
        string lang,
        string mediaPath,
        BaseItem item,
        string member,
        string? gateFailure)
    {
        string? finding = BrokenSubtitleReports.FindingFromGateFailure(gateFailure);
        if (finding == null)
        {
            return; // no gate verdict — no report reason (connection, allowance, empty answer)
        }

        string source = Api.Endpoints.Provenance.Name(cand.Provider);
        if (!Sources.SourceSwitches.ReportsBroken(cand.Provider, _config)
            || _sources.ByKey(source)?.Capabilities.CanReport != true)
        {
            return; // subsource, mst and os have no reporting path
        }

        string kennung = RemoteIdOf(cand);
        if (string.IsNullOrEmpty(kennung))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(member))
        {
            finding += " ('" + member + "')";
        }

        string version = typeof(DownloadPipeline).Assembly.GetName().Version?.ToString() ?? string.Empty;
        ReportText? text = BrokenSubtitleReports.Build(
            kennung, cand.ReleaseName, lang, finding, version, Path.GetFileName(mediaPath));
        if (text == null)
        {
            return;
        }

        var job = new Data.ReportJob
        {
            DedupeKey = string.Join('|', source, kennung, member, lang, text.Category),
            Source = source,
            RemoteId = kennung,
            Member = member,
            Language = lang,
            ReleaseName = cand.ReleaseName,
            MediaItem = item?.Id.ToString() ?? string.Empty,
            Finding = finding,
            Category = text.Category,
            Comment = text.Comment,
            State = Data.ReportJob.StatePending,
        };

        if (_reports.Add(job))
        {
            LogUtil.Detail(_config.LogMode, _logger,
                "[Sub Scribe-D] report queued for the refused file {Member} of {Release} ({Source}/{Category}) (F-M891)",
                member, cand.ReleaseName, source, text.Category);
        }
    }

    private void QueueReport(BadAppleEntity row)
    {
        if (string.IsNullOrWhiteSpace(row.NId))
        {
            return;
        }

        // F-M893: the same condition as in the candidate path (QueueReportForMember). Without a reporting path
        // no job is created: subsource and os have CanReport = false, and a job for them would be a dispatch
        // to a source that does not know the id. Before, the check was missing — subsource numbers were
        // queued silently as "subdl". (moviesubtitles reported none until F-M1114; since then it does.)
        if (string.IsNullOrWhiteSpace(row.Source)
            || !Sources.SourceSwitches.ReportsBroken(row.Source, _config)
            || _sources.ByKey(row.Source)?.Capabilities.CanReport != true)
        {
            return;
        }

        // F-M891 (operator order 03.12.2026: "Yes but into a separate database"): the job goes to disk
        // BEFORE sending. Thus it no longer depends on the run — a stop, a crash or
        // an exhausted allowance does not take it down, and a reset of the main database does not delete it
        // (own file, own retention of 65 days).
        string version = typeof(DownloadPipeline).Assembly.GetName().Version?.ToString() ?? string.Empty;
        ReportText? text = BrokenSubtitleReports.Build(
            row.NId, row.ReleaseName, row.Language, row.Finding, version, row.MediaFile);
        if (text == null)
        {
            return;
        }

        // F-M891: ONE finding per FILE. The member name belongs in the key, so that two broken
        // files of the same container do not collapse into one row (F-M679/F-M700).
        string member = row.Member ?? string.Empty;
        var job = new Data.ReportJob
        {
            DedupeKey = string.Join('|', row.Source, row.NId, member, row.Language, text.Category),
            Source = row.Source,
            RemoteId = row.NId,
            Member = member,
            Language = row.Language,
            ReleaseName = row.ReleaseName,
            MediaItem = row.SubjectId,
            Finding = row.Finding,
            Category = text.Category,
            Comment = text.Comment,
            State = Data.ReportJob.StatePending,
        };

        _queuedRows[job.DedupeKey] = row;
        if (_reports.Add(job))
        {
            LogUtil.Detail(_config.LogMode, _logger,
                "[Sub Scribe-D] report queued for {Source} ({Category}) — subtitle {NId}, '{Member}', stored as job {Job} (F-M891)",
                job.Source, job.Category, job.RemoteId, string.IsNullOrEmpty(member) ? "-" : member, job.Id);
        }
    }

    /// <summary>
    /// F-M450: files every queued report. Each call is wrapped: the report route is undocumented, and
    /// a reporting defect must never surface as a pipeline failure.
    /// </summary>
    /// <param name="summary">Run summary.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    private async Task FlushReportsAsync(DownloadRunSummary summary, CancellationToken ct)
    {
        // F-M891: sending still happens bundled at the end of the run — the source gets no
        // extra request in the middle of the walk (isolation and pacing, F-M450). The difference to before:
        // the jobs come from the dedicated database, not from a field list. An aborted run
        // thus loses nothing; the next one picks the rows up again.
        DateTime jetzt = DateTime.UtcNow;
        IReadOnlyList<Data.ReportJob> faellig = _reports.Due(jetzt);
        if (faellig.Count == 0)
        {
            return;
        }

        foreach (Data.ReportJob job in faellig)
        {
            try
            {
                Sources.SourceReportAnswer answer = await ReportToSourceAsync(
                    job.Source, job.RemoteId, ReportKinds.Of(job.Category), job.Comment, ct).ConfigureAwait(false);

                if (answer.Outcome == Sources.SourceOutcome.Accepted)
                {
                    _reports.MarkDone(job.Id, DateTime.UtcNow);
                    if (_queuedRows.Remove(job.DedupeKey, out BadAppleEntity? zeile))
                    {
                        _qaFails.MarkReported(zeile);
                    }

                    summary.Reported++;
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe-D] {Release} [{Lang}] — reported to {Source} ({Category}) for subtitle {NId} (F-M891)",
                        job.ReleaseName, job.Language, job.Source, job.Category, job.RemoteId);
                    continue;
                }

                // F-M891: no acceptance verdict — counter up, reason and waiting time in the row. After five
                // attempts it counts as given up and lies still until it expires.
                summary.ReportsDeferred++;
                DateTime? wartezeit = answer.RetryAfterSeconds is int sekunden && sekunden > 0
                    ? DateTime.UtcNow.AddSeconds(sekunden)
                    : null;
                _reports.MarkAttempt(job.Id, job.Attempts + 1, DateTime.UtcNow, wartezeit, answer.Reason);
                if (answer.Outcome == Sources.SourceOutcome.Rejected)
                {
                    LogUtil.Detail(_config.LogMode, _logger,
                        "[Sub Scribe-D] {Release}/{Member} [{Lang}] — {Source} refused the report: {Reason}",
                        job.ReleaseName, job.Member, job.Language, job.Source, answer.Reason ?? "?");
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // F-M592: a timeout while reporting is no run abort — the row stays open and
                // the same job goes out again in the next run.
                summary.ReportsDeferred++;
                _reports.MarkAttempt(job.Id, job.Attempts + 1, DateTime.UtcNow, null, "client timeout");
                _logger.LogWarning(
                    "report for {Release} not filed: no answer from the API (client timeout) — deferred to the next run (F-M592); the job stays open in the report database (F-M891).",
                    job.ReleaseName);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                summary.ReportsDeferred++;
                _reports.MarkAttempt(job.Id, job.Attempts + 1, DateTime.UtcNow, null, ex.Message);
                _logger.LogWarning("[Sub Scribe-D] report for {Release} not filed: {Msg}", job.ReleaseName, ex.Message);
            }
        }
    }

    /// <summary>
    /// F-M687: the ONE reporting path — a <see cref="Sources.SourceReportRequest"/> to the engine of the
    /// source key, back comes the one outcome. No endpoint, no client, no reporting vocabulary
    /// of a source in the flow.
    /// <para>
    /// The key comes from the row resp. from the queue that produced the number — the
    /// assignment "which engine for what" stands in the registry (F-M682), not in a comparison.
    /// </para>
    /// </summary>
    /// <param name="source">The source key.</param>
    /// <param name="remoteId">The foreign id of the entry.</param>
    /// <param name="kind">The kind of defect, neutral.</param>
    /// <param name="text">The report text as the run writes it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The answer of the source.</returns>
    private async Task<Sources.SourceReportAnswer> ReportToSourceAsync(
        string source, string remoteId, Sources.SourceReportKind kind, string text, CancellationToken ct)
    {
        Sources.ISourceEngine? engine = _sources.ByKey(source);
        if (engine is null)
        {
            return Sources.SourceReportAnswer.Failed("no engine for the source of this report");
        }

        return await engine.ReportAsync(new Sources.SourceReportRequest(remoteId, kind, text), ct)
            .ConfigureAwait(false);
    }

    private static string? NormalizeId(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var trimmed = id.Trim();
        if (trimmed == "0")
        {
            return null;
        }

        return trimmed;
    }

    /// <summary>
    /// Metadata wait (on arrival, user decision 08.09.2026): max 15 min.
    /// Metadata is polled every 5 min (3 checks total); between polls a 30 s
    /// heartbeat loop keeps the in-run watchdog alive. Returns the fresh item
    /// or null on timeout.
    /// </summary>

    /// <summary>
    /// F-M1049: the library is no longer fetched in one piece. The <c>CollectItems</c> that formerly
    /// stood here put all movies and episodes of the selected libraries into one list —
    /// on prod 2,765 objects and nearly 400 MB, which lay there until the end of the run. In its place comes
    /// <see cref="LibraryWalk.Blocks"/>, which reads the same entries via ids and blocks.
    /// </summary>
    /// <inheritdoc />
    public void Dispose()
    {
        if (_watchdog != null && _api != null)
        {
            _api.ApiActivity -= _watchdog.Heartbeat;
        }

        _watchdog?.Dispose();
        _watchdog = null;
    }

    /// <summary>F-M152 (rev.10): next 00:00 UTC after now (fail-safe anchor for
    /// Edge 429s without rate headers).</summary>
    private DateTime NextMidnightUtc()
    {
        var now = DateTime.UtcNow;
        return now.Date.AddDays(now.TimeOfDay == TimeSpan.Zero ? 0 : 1);
    }
}
