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
    /// F-M980 (Betreiber-Anweisung 12.12.2026: „auch bei einzelsubs kann eine zip mehr als ein srt
    /// tragen und die Dateianzahl und die Subanzahl so auseinander laufen"): die Zahl der Untertitel,
    /// die in den abgelegten EINZELDATEIEN steckten. <see cref="Downloaded"/> zaehlt Dateien, dieser
    /// Zaehler die Untertitel darin — die Statistik zeigt beide als „files/subs".
    /// </summary>
    public int DownloadedSubs { get; set; }

    /// <summary>
    /// F-M980: dasselbe fuer die Staffelpacks — die Zahl der Untertitel, die im abgelegten Archiv
    /// steckten (nicht die Zahl der bedienten Folgen).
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
    /// F-M939 (Betreiber-Anweisung 09.12.2026: „Bescheid", nach der Frage „Es stehen 2 in der
    /// Statistik"): warum ein Kandidat verworfen wurde — je Grund ein Zähler.
    /// <para>
    /// <see cref="RejectedCandidates"/> ist die Summe und bleibt es; diese Aufschlüsselung beantwortet
    /// die Frage, die die Summe offenlässt. Gemessen am 09.12.2026: die Statistik stand auf 2, im
    /// Protokoll war keine der beiden zu finden — drei der fünf Zählstellen schrieben keine Zeile.
    /// </para>
    /// </summary>
    public Dictionary<string, int> RejectedByReason { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// F-M958 (Betreiber-Anweisung 10.12.2026, wörtlich: „Ein download ist etwas das runtergeladen
    /// wurde und weiterverarbeitet wird … Hier gezählt als pack und als einzelsub", und auf die
    /// Rückfrage, welche Zahl denn gelten soll: „Alles"): ein Download ist der ABRUF, nicht die
    /// Ablage. Abgelegt oder nach der Verarbeitung verworfen ist danach dasselbe Ereignis — bezahlt
    /// wurde der Transfer. Diese Zahl ist die Menge der abgerufenen Einzeluntertitel, die verworfen
    /// wurden; sie geht in den Download-Zähler der Statistik ein.
    /// </summary>
    public int RejectedFetchedSingle { get; set; }

    /// <summary>
    /// F-M958: dasselbe für einen abgerufenen Staffelpack. Ein Archiv ist ein Download, nicht 20.
    /// </summary>
    public int RejectedFetchedPacks { get; set; }

    /// <summary>
    /// F-M939: verwirft einen Kandidaten und merkt sich den Grund. Jede Zählstelle im Abruf läuft
    /// hier durch, damit Summe und Aufschlüsselung nie auseinanderlaufen.
    /// </summary>
    /// <param name="reason">Der Grund, kurz und unveränderlich (englisch, klein geschrieben).</param>
    /// <param name="count">Wie viele Kandidaten dieser Grund trifft.</param>
    public void Reject(string reason, int count = 1, bool fetched = true, bool isPack = false)
    {
        if (count <= 0)
        {
            return;
        }

        RejectedCandidates += count;
        if (fetched && count > 0)
        {
            // F-M958: nur ein Abruf ist ein Download. Eine Kennung, die die Quelle schon in der
            // Trefferliste als unbrauchbar zurückweist, kam nie herunter und zählt hier nicht.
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
    /// F-M958: was wirklich herunterkam und nach der Verarbeitung verworfen wurde — Pack und
    /// Einzelsub zusammen. Das ist die Zahl, die die Statistik als „davon verworfen" führt.
    /// </summary>
    public int RejectedFetched => RejectedFetchedSingle + RejectedFetchedPacks;

    /// <summary>
    /// F-M987: die Zahl, die die Statistik als „geladen" führt — EINE Quelle fuer Laufende und
    /// abgeschlossene Anzeige.
    /// <para>
    /// F-M958 sagt seit dem 10.12.2026: ein Download ist der Abruf, nicht die Ablage; die
    /// Verwurf-Zeile ist eine TEILMENGE der Download-Zähler. Der gespeicherte Zuwachs hielt sich
    /// daran, der laufende Stand nicht — der reichte nur <see cref="Downloaded"/> weiter (die
    /// abgelegten) und daneben <see cref="RejectedCandidates"/> (auch nie Abgerufenes). Auf der
    /// Seite stand dann „0 geladen / 3 verworfen", also genau der Widerspruch, den F-M958(c)
    /// ausschliesst.
    /// </para>
    /// </summary>
    /// <summary>F-M988: <see cref="Downloaded"/> zaehlt seit dem 12.12.2026 JEDEN Abruf, verworfene
    /// eingeschlossen — die Summe mit den Verwurf-Zaehlern wuerde sie doppelt zaehlen.</summary>
    public int StatisticDownloaded => Downloaded;

    /// <summary>
    /// F-M987: die Verwurf-Zeile der Statistik — nur, was wirklich herunterkam (F-M848), also die
    /// Teilmenge zu <see cref="StatisticDownloaded"/>.
    /// </summary>
    public int StatisticRejected => RejectedFetched;

    /// <summary>
    /// F-M987: die Pack-Zeile der Statistik — behaltene plus verworfene Behälter, denn ein Behälter
    /// ist EIN Download (F-M958(b)).
    /// </summary>
    public int StatisticSeasonPacks => SeasonPacksDownloaded;

    /// <summary>F-M939: die Aufschlüsselung als ein Satz für die Schlusszeile; leer heißt „keiner".</summary>
    /// <returns>Die Gründe, häufigster zuerst.</returns>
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
    /// F-M913: wie viele dieser Anpassungen gegen den eingebetteten Untertitel gemessen wurden — der
    /// Ton war dann nicht im Spiel. Die Schlusszeile nennt beide Zahlen, damit „fitted" nicht mehr
    /// behauptet, jede Anpassung habe den Ton gelesen.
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
/// F-M1048: ein Platz in der Download-Warteschlange. Gehalten werden Kennung und die Felder, die die
/// Warteschlange selbst braucht — Sortierung nach Datum, Queue-Filter, Pack-Nachzügler. Das
/// Jellyfin-Objekt wird je Platz geholt und mit dem Schleifendurchlauf wieder freigegeben.
/// <para>
/// Vorher stand die ganze Auswahl als <c>List&lt;BaseItem&gt;</c> im Speicher: 2.765 Folgen waren rund
/// 126 MB (gemessen 15.12.2026: 719 → 845 MB beim Aufbau der Liste, danach flach über den Lauf).
/// </para>
/// </summary>
/// <param name="Id">Die Kennung des Bibliothekseintrags.</param>
/// <param name="SeriesId">Die Serie, zu der die Folge gehört; leer bei Filmen.</param>
/// <param name="Season">Die Staffel, wenn der Eintrag eine nennt.</param>
/// <param name="Episode">Die Folgennummer, wenn der Eintrag eine nennt.</param>
/// <param name="Name">Der Name — nur für Zeilen im Protokoll.</param>
/// <param name="DateCreated">Für die LIFO-Reihenfolge der Warteschlange.</param>
/// <param name="WithoutIds">Wahr, wenn weder IMDb- noch TMDb-Kennung bekannt ist (rutscht nach hinten).</param>
internal readonly record struct QueueSlot(
    Guid Id, Guid SeriesId, int? Season, int? Episode, string Name, DateTime DateCreated, bool WithoutIds)
{
    /// <summary>Baut einen Platz aus dem Bibliothekseintrag.</summary>
    /// <param name="item">Der Eintrag aus der Bibliothek.</param>
    /// <param name="withoutIds">Wahr, wenn er keine fremde Kennung trägt.</param>
    /// <returns>Der Platz ohne das Objekt selbst.</returns>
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
    /// <summary>F-M1087: das Zeitmuster der SRT-Pruefung — einmal gebaut.</summary>
    private static readonly Regex CueTimeRegex = new(
        @"(\d{2}):(\d{2}):(\d{2})[,.](\d{3})\s*-->\s*(\d{2}):(\d{2}):(\d{2})[,.](\d{3})",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private readonly ILogger<DownloadPipeline> _logger;
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly ScribeApiClient _api;

    /// <summary>
    /// F-M485 (operator order 15.11.2026: "beide upload und download bitte individuell schaltbar über
    /// die toggles"): the download endpoints this run may use. Built from the same clients the pipeline
    /// already holds, so the constructor stays as it is — SubDL is the source it always was, and
    /// tvsubtitles.net joins only when its switch is on.
    /// </summary>
    private readonly Api.Endpoints.SubtitleEndpointCatalog _endpoints;

    /// <summary>F-M533: Eintraege, die eine Fremdquelle wegen einer falschen Feldangabe verworfen hat.</summary>
    private int _tvstFormatRejected;

    /// <summary>
    /// F-M507: der Client der dritten Quelle und der Auflöser, der ihre Filmnummer in den Store legt.
    /// Beide hängen am selben Katalog-Eintrag wie der Endpunkt: der Auflöser sucht, der Endpunkt holt.
    /// </summary>
    private readonly Api.MovieSubtitlesClient _msubClient;

    // F-M521: the series address needs a name of its own here, because its debug channel is attached
    // per run like SubDL's — and the summary line asks this instance what the site answered.
    private Api.TvSubtitlesClient? _tvClient;

    /// <summary>F-M507: welche Nummer hat dieser Film bei moviesubtitles.org — gespeichert, sonst gesucht.</summary>
    private readonly Api.Endpoints.MsubMovieResolver _msubMovies;

    /// <summary>
    /// F-M504/F-M769: die Quelle der HAUPTSUCHE — die, deren Treffer <c>RunV2SearchAsync</c> oben bereits
    /// liefert (Id-Prüfung, Backfill, HI-Pool, Kontingent-Pfade), und die unten NICHT ein zweites Mal über
    /// ihren Endpunkt gefragt wird.
    /// <para>
    /// Sie ist keine Konstante mehr, sondern eine Frage an die Registry
    /// (<see cref="Sources.SourceCapabilities.IsMainSearch"/>): der Name verschwindet damit aus dem Ablauf,
    /// und dieselbe Fähigkeit sagt, wessen Suche den Sonderweg fährt.
    /// </para>
    /// </summary>
    private string MainSearchKey => _sources.MainSearch?.Capabilities.Key ?? string.Empty;

    /// <summary>F-M769: der Anbieter der Hauptsuche — für die Kandidatenform (Daten, keine Entscheidung).</summary>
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
    // F-M891: die Meldeaufträge liegen in einer eigenen Datenbank, nicht mehr in einer Feldliste des
    // Laufs. Ein Stop-Marker, ein Absturz oder ein erschöpftes Kontingent nimmt sie damit nicht mit.
    private readonly Data.ReportStore _reports;

    // Nur für die Buchführung des laufenden Prozesses: welcher Meldeauftrag gehört zu welcher
    // Kandidatenzeile. Die Queue selbst liegt in der Datenbank (F-M891); dieser Verweis erlaubt es,
    // die eigene Zeile nach einer Annahme als gemeldet zu markieren, mehr nicht.
    private readonly Dictionary<string, BadAppleEntity> _queuedRows = new(StringComparer.Ordinal);

    // F-M891 (Betreiber-Entscheidung 03.12.2026, wörtlich: „Für den lauf sperren ja, permanent nein."):
    // Kandidaten, deren Inhalt in DIESEM Lauf schon einmal geholt und als bekannt verworfen wurde.
    // Die Sperre ist ein Feld des Laufs — keine Datenbankzeile — und gilt beim nächsten Lauf nicht
    // mehr. Gemessen: 91 von 100 Verworfenen waren Duplikate, Person Of Interest S02E01 vier Abrufe
    // in einer Minute (04:39/04:40).
    private readonly HashSet<string> _duplikateImLauf = new(StringComparer.Ordinal);

    // F-M921: die Sperre lebt jetzt über den Lauf hinaus — 65 Tage wie die Meldedatenbank. Einmal
    // je Lauf gelesen, damit nicht jeder Kandidat eine Datenbankabfrage kostet.
    private HashSet<string>? _duplikateGespeichert;

    /// <summary>
    /// F-M472: what the last processed item got out of a season pack, or null. Read by the run
    /// loop right after the item, which then puts the remaining episodes of that SAME release in
    /// front of the queue instead of waiting for their own turn.
    /// </summary>
    private PackCover? _packCover;

    /// <summary>
    /// F-M759 (operator order 26.11.2026: "season packs downloaded unter subtitles downloaded …
    /// season packs dann nur noch unter seasonpacks, nicht mehr unter subtitles zählen. Ein zip ist
    /// ein seasonpack"): the archives this run has already counted. ONE fetched zip is ONE season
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
    /// F-M686: die Quellen dieses Laufs — Suche und Holen gehen über ihre vier Aufträge, nicht mehr an
    /// ihnen vorbei. Gebaut EINMAL je Lauf, aus der Konfiguration und mit dem, was der Lauf schon hat
    /// (HttpClient, gemeinsamer Archiv-Cache, Logger, Zeitgeber, die drei Clients samt Zugang).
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
    /// F-M713 (Betreiberansage 22.11.2026: „Nur subdl fällt aus"): kein Kennzeichen mehr für
    /// „ganzer Lauf zu Ende". Ein erschöpftes Kontingent oder ein abgelehnter Schlüssel betrifft EINE
    /// Quelle; sie fällt über <see cref="MerkeQuelleTot"/> für diesen Lauf aus, die anderen arbeiten
    /// weiter. Der Lauf endet erst, wenn keine Quelle mehr übrig ist (<see cref="_stopRunNoSources" />).
    /// </summary>
    private const bool StopRunRemoved = false;

    /// <summary>
    /// F-M591 (Operator-Anweisung 17.11.2026, gleiche Regel wie F-M590 beim Upload): ob die zuletzt
    /// gefragte Quelle gar nicht geantwortet hat — der HttpClient meldet seinen Timeout als
    /// <c>TaskCanceledException</c>, also als <c>OperationCanceledException</c>. Bis hierher flog das
    /// ungebremst bis zum Lauf-Ende durch: am 17.11.2026 fragte der Lauf um 22:27:45
    /// <c>moviesubtitles.org/search.php</c> fuer einen Film, bekam 90 Sekunden keine Antwort und der
    /// ganze Lauf endete mit „download: cancelled … 0 saved", obwohl SubDL erreichbar war.
    /// </summary>
    private bool _letzteFrageOhneAntwort;

    /// <summary>
    /// F-M871: wie viele Fehlschlaege einer Quelle eine Runde aushält, bevor sie aus dem Lauf fällt. Drei,
    /// weil ein einzelner Ausrutscher (5xx, Zeitüberschreitung) nichts über die Quelle sagt, drei gleiche
    /// Fehler hintereinander aber schon.
    /// </summary>
    /// <summary>
    /// F-M876 (Betreiber-Korrektur 01.12.2026: „Ss hat keinen meldeweg. Was ist das für eine
    /// Argumentation ich bilde die meldung, sag es aber keinem?"): die Kennung, unter der eine Quelle
    /// einen Eintrag führt, steht NICHT in <c>SubdlId</c> — das Feld ist ein Rest aus der Zeit, als nur
    /// SubDL da war. Es wird der neutral gelesen: erst <c>NId</c>, dann der Griff ohne sein Präfix
    /// (<c>s:</c> tvst, <c>n:</c> subdl, <c>m:</c> mst, <c>f:</c> os), zuletzt <c>SubdlId</c>. Vorher
    /// hatte ein tvst-Kandidat an dieser Stelle nichts stehen, und deshalb wurde für tvst nie gemeldet,
    /// obwohl die Quelle einen Meldeweg hat (CanReport=true).
    /// </summary>
    /// <param name="cand">Der Kandidat, wie die Quelle ihn geliefert hat.</param>
    /// <returns>Die Kennung, oder leer, wenn der Kandidat keine trägt.</returns>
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
    /// F-M871: die Fehlschlaege JE QUELLE in dieser Runde. Der Zaehler lebt nur so lange wie der Lauf —
    /// die Kette wird je Lauf neu gebaut (<c>PluginServiceRegistrator</c>), die Striche von gestern zaehlen
    /// also nicht mit.
    /// </summary>
    private readonly Dictionary<string, int> _fehlschlaege = new(StringComparer.Ordinal);

    /// <summary>F-M966: der Beginn des Strich-Fensters je Quelle; kein Eintrag heisst „kein offenes Fenster".</summary>
    private readonly Dictionary<string, DateTime> _strichFenster = new(StringComparer.Ordinal);

    /// <summary>
    /// F-M966 (Betreiber-Anweisung 11.12.2026: „3 Strikes nur bei fehler innerhalb von 60 sekunden
    /// quelle raus ist ein gutes Kriterium"): die drei Striche gelten nur, wenn sie zusammenhaengen.
    /// Gemessen am 11.12.2026 lagen drei 429 von SubDL ueber acht Minuten verteilt, dazwischen rund
    /// 400 erfolgreiche Suchen — die Leiter zaehlte sie trotzdem zusammen und stellte die gesuendeste
    /// Quelle des Laufs 15 Minuten zur Seite. Jetzt beginnt die Leiter neu, sobald der erste Strich
    /// laenger als <see cref="StrichFensterSekunden"/> zurueckliegt.
    /// </summary>
    private const int StrichFensterSekunden = 60;

    /// <summary>
    /// F-M592 (Operator-Anweisung 17.11.2026: „Jo"): merkt eine Quelle als in diesem Lauf ausgefallen
    /// und prueft, ob ueberhaupt noch eine uebrig ist. Eine tote Quelle wird fuer den REST des Laufs
    /// nicht mehr gefragt — sonst kostet jede weitere Spur erneut den vollen Client-Timeout (90 s),
    /// ohne Aussicht auf Antwort. Bleibt keine Quelle uebrig, endet der Lauf („erst wenn alle weg sind
    /// ist der Lauf ein Abbruch"). Der Schritt gilt nur fuer diesen Lauf; der naechste fragt wieder alle.
    /// <para>
    /// F-M769: gefragt wird mit dem Quellenschlüssel. „Ist noch eine übrig" ist eine Aussage über die
    /// Schalter und die Einsatzbereitschaft der Registry — nicht über eine Aufzählung von Namen.
    /// </para>
    /// </summary>
    /// <param name="key">The source that did not answer.</param>
    /// <param name="sofort">
    /// F-M927 (Betreiber-Anweisung 06.12.2026: „Ok. 3 strikes"): true nur, wenn die Quelle SELBST gesagt
    /// hat, dass sie nicht mehr kann — ihr Kontingent ist aufgebraucht, sie meldet sich pausiert, oder ihr
    /// Schlüssel wurde abgelehnt. Dann gilt F-M592 unverändert: raus für den Rest des Laufs, denn weiter
    /// fragen kostet nur Zeit und Kontingent. In allen anderen Fällen kostet die Nicht-Antwort einen von
    /// drei Streichen.
    /// <para>
    /// Warum: gemessen am 06.12.2026 im Lauf 17:12–18:40 auf prod fielen tvsubtitles.net (2 Fehler bei
    /// 469 Aufrufen) und moviesubtitles.org (0 Fehler bei 33 Aufrufen) nach JE EINER unbeantworteten
    /// Anfrage für den ganzen Lauf aus — beide Quellen haben gar kein Tageskontingent. Der Lauf endete
    /// danach mit „no download source is left — stopping the run early" bei 679 von 1478 Titeln, und die
    /// Aufgabe stand bis zum Recovery-Feuer am nächsten Vormittag still.
    /// </para>
    /// </param>
    /// <summary>
    /// F-M945 (Betreiber-Anweisung 09.12.2026: „Nein. Wir haben weiterhin gültige Quellen" und „Das
    /// sollte schon längst so sein"): <b>lebt noch eine Quelle?</b> Gefragt ist, ob eine Quelle
    /// eingeschaltet ist und für diesen Lauf nicht zur Seite gelegt wurde — nicht, ob sie ein Konto
    /// führt.
    /// <para>
    /// Gemessen am 09.12.2026 im Lauf ab 16:33 auf prod: um 17:45:35 fiel subsource aus, 17:45:50
    /// SubDL, 17:45:57 subf2m — danach meldete der Lauf „no download source is left" und endete bei 461
    /// von 1260, obwohl tvsubtitles weiterhin antwortete. Der alte Test verlangte zusätzlich
    /// <c>ReadyForDownload</c>, und das ist nur wahr, wenn ein Konto eingerichtet ist; diese Quelle
    /// braucht keines. Sie galt damit als „nicht bereit" und wurde nicht mitgezählt.
    /// </para>
    /// </summary>
    /// <param name="ausser">Eine Quelle, die nicht mitzählen soll.</param>
    /// <returns>True when at least one switched-on source is still in the run.</returns>
    /// <summary>
    /// F-M950: die eingeschalteten Abruf-Quellen als Schlüssel — die Bezugsgröße für „fällig": hat jede
    /// von ihnen ihren eigenen Stempel im Fenster, braucht der Eintrag keinen Lauf.
    /// </summary>
    /// <returns>Die Schlüssel der eingeschalteten Quellen.</returns>
    private List<string> EingeschalteteQuellen()
        => _sources.Engines
            .Where(e => e.Capabilities.DownloadEnabled)
            .Select(e => e.Capabilities.Key)
            .ToList();

    /// <summary>
    /// F-M945: lebt noch eine Quelle? Abgeschaltete Quellen zählen nicht mit.
    /// </summary>
    /// <param name="ausser">Der Schlüssel, der außer Betracht bleibt.</param>
    /// <returns>True when at least one download source is still in the run.</returns>
    private bool LebtNochEineQuelle(string? ausser = null)
        => _sources.Engines.Any(e =>
            e.Capabilities.DownloadEnabled
            && !_quellenTot.Contains(e.Capabilities.Key)
            && !string.Equals(e.Capabilities.Key, ausser, StringComparison.Ordinal));

    /// <summary>
    /// F-M946 (Betreiber-Anweisung 09.12.2026: „Erst wenn 6/6 raus oder laufende ist finito" und
    /// „Abgeschaltete quellen gelten als raus, egal wie sie heißen"): die Lage aller Quellen als Paar
    /// aus „raus" und „gesamt". Eine abgeschaltete Quelle zählt als raus — sie kann nichts liefern, und
    /// ohne diese Regel endet ein Lauf mit einer abgeschalteten Quelle nie.
    /// </summary>
    /// <returns>Wie viele Quellen raus sind und wie viele es insgesamt gibt.</returns>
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

            // Dritter Strich: nicht raus für den Lauf, sondern für JobSpacingMinutes zur Seite — danach
            // wird sie wieder gefragt, und die Leiter beginnt von vorn (F-M890, gleiche Regel wie oben).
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
    /// F-M941 (Betreiber-Anweisung 09.12.2026: „Das sollte längst so sein"): <b>Vor dem Stricheverteilen
    /// wird das Abruf-Kontingent der stimmen Quelle gelesen.</b> Eine Quelle, die nicht antwortet, ist
    /// keine Aussage über den Grund — die Stille kann ein Netzfehler sein oder ein leeres Kontingent.
    /// Bis hierher entschied allein die Antwort: die Vorprüfung aus F-M847 liest je Quelle <em>einmal</em>
    /// je Lauf, und der Abholweg (F-M844) greift erst, wenn ein Kandidat geholt werden soll. Antwortet die
    /// Quelle stattdessen gar nicht, lief beides ins Leere und es blieb bei der Strichleiter.
    /// <para>
    /// Gemessen am 09.12.2026 auf prod: opensubtitles.com stand bei <b>20 von 20</b> Abrufen
    /// (<c>state: Spent</c>, Reset 00:59 Ortszeit) und wurde trotzdem gefragt. Jede dieser Fragen kostete
    /// den vollen Client-Timeout von rund <b>150 s</b> und einen von drei Streichen — zweimal 150 s in
    /// einem Lauf, in dem ohnehin nichts zu finden war.
    /// </para>
    /// <para>
    /// Es gilt: sagt das Kontingent <see cref="Sources.SourceQuotaState.Spent"/> oder
    /// <see cref="Sources.SourceQuotaState.Paused"/>, ist die Quelle für den Rest des Laufs draußen, ohne
    /// Strich (F-M592/F-M829), und ein genannter Termin wird zum Wiederanlauf-Feuer (F-M821/F-M835).
    /// Antwortet die Auskunft selbst nicht oder sagt sie „verfügbar", bleibt es bei der Leiter aus F-M927.
    /// Die Auskunft ist eine Zugabe, kein Muss: jeder Fehler dabei führt zur Leiter zurück, nie zum Abbruch.
    /// </para>
    /// </summary>
    /// <param name="key">Der Quellenschlüssel der Quelle, die nicht geantwortet hat.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="summary">Der Lauf, wenn die Stelle ihn führt — dann zählt der Fall als Quota-Stopp.</param>
    private async Task MerkeNichtantwortAsync(string key, CancellationToken ct, DownloadRunSummary? summary = null)
    {
        string anzeige = _sources.Capabilities(key)?.DisplayName ?? key;

        if (_quellenTot.Contains(key) || _pauseBis.ContainsKey(key))
        {
            return; // schon draußen — kein zweiter Lesevorgang, keine zweite Zeile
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
            // F-M941: die Auskunft ist eine Zugabe. Antwortet sie nicht, gilt die Strichleiter.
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

    /// <summary>F-M592: Quellen, die in diesem Lauf ausgefallen sind.</summary>

    /// <summary>F-M591: wie viele Quellen dieses Vorgangs ohne Antwort blieben.</summary>
    private int _quellenOhneAntwortInDiesemItem;

    /// <summary>
    /// F-M847: die Quellen, deren Abruf-Kontingent in DIESEM Lauf schon einmal gelesen wurde. Die Frage
    /// kostet bei manchen Quellen einen Aufruf (opensubtitles.com fragt sein Konto), und sie je Item zu
    /// stellen hiesse: 1.493-mal dasselbe. Einmal je Lauf genügt — wird ein Kontingent spaeter leer, faengt
    /// der Abholweg es ab (QuotaSpent, F-M844) und nimmt die Quelle aus der Kette.
    /// </summary>
    private readonly HashSet<string> _abrufKontingentGelesen = new(StringComparer.Ordinal);

    /// <summary>
    /// F-M900: die Quellen, deren SUCH-Kontingent in diesem Lauf schon einmal gelesen wurde. Das ist ein
    /// anderer Topf als <see cref="_abrufKontingentGelesen"/> (Abruf): SubDL.com führt zwei Zähler
    /// (Suche/API-Aufrufe und Abrufe), und beide können getrennt leerlaufen.
    /// </summary>
    private readonly HashSet<string> _suchKontingentGelesen = new(StringComparer.Ordinal);

    /// <summary>
    /// F-M591: Artikel in Folge, bei denen KEINE Quelle geantwortet hat. Erst dann endet der Lauf —
    /// eine einzelne tote Seite ist ein Fehlschlag dieser Quelle, kein Abbruch.
    /// </summary>
    private int _quellenAusfaelleInFolge;

    /// <summary>F-M591: der Lauf endet, weil keine Quelle mehr antwortet (nicht: Kontingent).</summary>
    private bool _stopRunNoSources;

    /// <summary>
    /// F-M592 (Operator-Anweisung 17.11.2026: „Jo"): Quellen, die in diesem Lauf schon einmal nicht
    /// geantwortet haben. Sie werden fuer den REST des Laufs nicht mehr gefragt — sonst kostet jede
    /// weitere Spur erneut den vollen Client-Timeout (90 s), ohne Aussicht auf Antwort. Der Schritt
    /// gilt nur fuer diesen Lauf; der naechste fragt wieder alle.
    /// F-M769: geführt werden SCHLÜSSEL (was die Quelle ist), nicht Aufzählungswerte (wie sie heißt).
    /// </summary>
    private readonly HashSet<string> _quellenTot = new(StringComparer.Ordinal);

    /// <summary>
    /// F-M890 (Operator-Anweisung 03.12.2026: „Evtl statt 3 strikes eine Zwangspause von jobspacing
    /// minutes einführen dann darf die jeweilige engine wieder starten?"): die Zwangspause JE QUELLE.
    /// Der dritte vorübergehende Fehlschlag nimmt eine Quelle nicht mehr für den Rest des Laufs aus dem
    /// Verkehr, sondern pausiert sie für <c>JobSpacingMinutes</c>. Danach wird sie wieder gefragt:
    /// klappt es, läuft sie weiter; klappt es nicht, zählt sie erneut Strike 1, 2, 3 und pausiert wieder.
    /// Ein abgelehnter Schlüssel (AuthFailed) und das erschöpfte Tageskontingent bleiben davon
    /// unberührt — dort heilt Warten nichts.
    /// </summary>
    private readonly Dictionary<string, DateTime> _pauseBis = new(StringComparer.Ordinal);

    /// <summary>
    /// F-M966: zaehlt einen Strich — aber nur innerhalb des Fensters. Liegt der erste Strich laenger
    /// als <see cref="StrichFensterSekunden"/> zurueck, beginnt die Leiter bei eins.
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

    /// <summary>F-M890: die Dauer einer Zwangspause in Minuten — JobSpacing, wie im Rest des Plugins.</summary>
    private int ZwangspauseMinuten => Math.Clamp(_config.JobSpacingMinutes, 5, 120);

    /// <summary>
    /// F-M890: stellt eine Quelle für ihre Zwangspause zur Seite und setzt ihre Striche auf null.
    /// Sie bleibt im Lauf — nach der Pause wird sie erneut gefragt.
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
    /// F-M890: fragt, ob eine Quelle gerade in ihrer Zwangspause steht. Ist die Pause vorbei, wird sie
    /// gelöscht und das einmal gemeldet — die Quelle steigt damit wieder in den laufenden Lauf ein.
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
    /// F-M897 (Betreiber-Entscheid 30.11.2026: „nur diejenigen engines refiren die ins quota gelaufen
    /// sind"): der Umfang eines Wiederanlauf-Feuers — nur diese Quellen werden gefragt.
    /// <para>
    /// Null oder leer heißt „alle" und ist der Normalfall: Anker, Ankunft, Handlauf und Aufschub setzen
    /// die Eigenschaft nie. Sie kommt ausschließlich vom Feuer, das die erschöpften Quellen mitbringt.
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
        // F-M869 (Betreiberanweisung 01.12.2026: „Autosync bitte nur für die dauer die autosync aufgerufen
        // wird auf run"): Die Zeile steht ab jetzt GENAU für diesen Aufruf auf „run" und geht danach wieder
        // zurück. Vorher öffnete sie der Lauf am Rand des Downloads (MarkAutoSyncRunning) — sie war blau,
        // solange der Download lief, auch wenn nichts auszurichten war.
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

        // Der Lauf schreibt am Ende sein Urteil über die ganze Runde (RecordAutoSyncRow); hier geht die
        // Zeile nur für diesen einen Aufruf wieder zu, damit sie nicht dauerhaft blau stehen bleibt.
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

        // F-M485/F-M504: die Download-Quellen dieses Laufs. Der Katalog ist die EINE Stelle, an der
        // steht, welche Endpunkte es gibt; die REIHENFOLGE kommt aus der Konfiguration (SourceOrder),
        // nicht aus der Reihenfolge dieses Arrays.
        // F-M507: die dritte Quelle (moviesubtitles.org) ist dabei — als DOWNLOAD-Endpunkt. Einen
        // Upload-Endpunkt hat sie nicht, und deshalb steht sie auch nicht in der Upload-Liste des
        // Katalogs (SubtitleEndpointCatalog.HasUploadPath).
        // F-M665: jeder Client bekommt DENSELBEN Archiv-Cache des Laufs (F-M370) — eine Ablage, eine
        // Frist, eine Groessengrenze; welche Quelle eine Datei geliefert hat, steht im Schluesselraum
        // je Quelle. Konfiguriert und getrimmt wird er weiter unten (RunAsync) vor der ersten Anfrage;
        // die Instanz ist dieselbe.
        _tvClient = new Api.TvSubtitlesClient(
            ScribeApiClient.NewHttpClient(TimeSpan.FromSeconds(90)), _api.ArchiveDiskCache);
        var tvClient = _tvClient;
        _msubClient = new Api.MovieSubtitlesClient(ScribeApiClient.NewHttpClient(TimeSpan.FromSeconds(90)));
        _msubMovies = new Api.Endpoints.MsubMovieResolver(_msubClient, _logger);

        // F-M686: die Grenze zur Quellen-Engine — gebaut wie auf der Upload-Seite, aus derselben
        // Konfiguration und mit dem, was dieser Lauf schon hat: der HttpClient, der gemeinsame
        // Archiv-Cache (EINE Ablage, kein zweiter Pflegeweg), der Logger, der Zeitgeber und die drei
        // Clients samt Zugang. Suche und Holen rufen ab hier nur noch die vier Aufträge.
        // Sie steht VOR dem Endpunkt-Katalog, weil der Endpunkt der vierten Quelle die Engine DIESES
        // Laufs braucht (eine zweite Engine wäre eine zweite Wahrheit über denselben Zugang).
        _sources = Sources.SourceRegistry.Build(
            new Sources.SourceEngineContext(
                // Der HttpClient des Kontexts ist der Rückfall für eine Engine, der keiner gereicht
                // wurde; hier sind alle drei da, also wird er nicht benutzt.
                ScribeApiClient.NewHttpClient(TimeSpan.FromSeconds(90)),
                _logger,
                TimeProvider.System,
                ArchiveCache: _api.ArchiveDiskCache,
                Subdl: _api,
                Tvst: _tvClient,
                Msub: _msubClient,
                DataFolder: Plugin.Instance?.DataFolderPath,

                // F-M814: derselbe Kanal, den `_api.DebugTrace += OnApiTrace` oben bekommt — die vierte
                // Quelle schreibt damit in dasselbe Protokoll wie die drei anderen.
                Trace: OnApiTrace),
            config);

        // F-M769: der Katalog wird aus den Fähigkeiten gebaut — jede Quelle, deren Fähigkeit es sagt
        // (UsesEngineEndpoint), steht mit dem allgemeinen Engine-Endpunkt darin. Der Katalog trägt die
        // eine Auskunft „diese Quelle ist Teil dieses Builds"; DownloadQueryOrder nimmt eine Quelle nur
        // auf, wenn ihr Endpunkt verdrahtet ist. Kein Quellenname im Ablauf.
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

        // F-M993: der Zwischenspeicher fuer die GEPARSTE Suchantwort sitzt nicht mehr hier. Gemessen am
        // 12.12.2026 lief die Suche ueber `engine.SearchAsync` und erreichte diesen Dekorator nie —
        // 1.770 Datei-Cache-Zeilen, null Zeilen in der Ablage. Er steht jetzt um die Engine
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
        _abrufKontingentGelesen.Clear();   // F-M847: das Kontingent wird je Lauf einmal gelesen
        _suchKontingentGelesen.Clear();    // F-M900: dasselbe für das Such-Kontingent
        _gezaehlteArchive.Clear(); // F-M759: jede Archive-Kennung zaehlt einmal je Lauf

        // F-M598 (Operator-Anweisung 18.11.2026): auch der Download wird vermessen — Item-Liste,
        // Item-Schleife und Lauf gesamt, je eine Zeile auf `Detail` (Debug-LogMode).
        var laufTakt = System.Diagnostics.Stopwatch.StartNew();

        // F-M247: record that this run was a dry run. It searches, ranks and runs the QA gates,
        // so its summary fills up with numbers, but it saves nothing to disk — the statistics
        // must not receive them. Set here, at the source, so a later counter cannot forget it.
        // F-M277: der Download-Trockenlauf läuft Suche und Auswahl und stoppt vor dem Holen — das Suchkontingent IST verbraucht.
        summary.IsDryRun = _config.DownloadDryRun;
        _dailyLimitWaits = 0; // F-M49: fresh per run

        // F-M507: die Merkliste der Filmaulösung gilt je Lauf, nicht je Prozess — ein neuer Lauf fragt
        // die Seite neu, ein zweiter Film desselben Mediums im selben Lauf nicht.
        _msubMovies.BeginRun();

        // F-M767: der Logger steht VOR dem ersten Zugriff — sonst schweigen genau die zwei Zeilen,
        // die den Anfang machen ("configured" und "trim"). Gemessen auf jf-test 26.11.2026: Attach stand
        // hinter Configure/Trim, und im Lauf fehlten beide Zeilen.
        _api.ArchiveDiskCache.Attach(_logger, _config.LogMode);

        // F-M370: point the disk cache at this plugin's data folder and apply the two switches.
        // Either at 0 leaves it off; the trim happens before the first request so a run never
        // starts on a full volume, and it only deletes expired or over-ceiling archives.
        _api.ArchiveDiskCache.Configure(
            Plugin.Instance?.DataFolderPath, _config.DownloadArchiveCacheDays, _config.DownloadArchiveCacheMaxMb);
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

        // F-M884 (Betreiberanweisung 02.12.2026: „ich will das das plugin resourceneffizent
        // arbeitet. ohne GB an RAM"): eine gemessene Zahl je Lauf statt einer Vermutung.
        // `GC.GetTotalAllocatedBytes` zaehlt ALLE Allokationen des Prozesses waehrend des Laufs,
        // auch die sofort wieder verworfenen — genau die Groesse, die einen Lauf teuer macht und
        // die im `docker stats`-Bild nicht auftaucht, weil sie laengst eingesammelt ist. Der
        // Anfangsstand wird HIER genommen, nicht beim Prozessstart: fremde Arbeit (Jellyfins
        // Scans, Bildverarbeitung) laeuft im selben Heap und wuerde die Zahl sonst verfaelschen.
        // Grenze der Messung: ueberlappt sich der Lauf mit einem Scan, traegt er dessen Anteil
        // mit — die Zahl ist dann zu hoch, nie zu niedrig.
        // F-M891: die eigene Meldedatenbank anlegen (idempotent) und alles Abgelaufene entfernen —
        // 65 Tage für jeden Zustand, erledigt oder nicht. Das läuft am Lauf-Anfang, damit die Datei
        // nicht durch alte Aufträge wächst, wenn gerade nichts zu melden ist.
        _reports.Ensure();
        _reports.PurgeExpired(DateTime.UtcNow);

        // F-M891: der Rückstand geht VOR dem Walk raus. Ohne diesen Vorlauf warteten Meldungen auf
        // das Lauf-Ende — und genau das erreicht ein Lauf nicht, der am erschöpften Kontingent
        // abbricht (gemessen 03.12.: 7 Befunde, Lauf um 06:14 gestoppt, 0 Meldungen).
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

        Registry.BeginBatch(); // F-M602: ein Commit je Lauf (bzw. je 500 Zeilen) statt einem je Zeile

        // F-M24a (fixed 09.09.2026, user decision): run START is Normal-level —
        // critical errors, rate limits, run started/finished.
        // F-M309: the fit is a whole-run activity, so its START belongs at Normal — one line per
        // run, naming whether it is on. The per-file detail (which audio track, which subtitle it
        // was fitted against) stays at Verbose. F-M24d's "one summary line per direction" is not
        // violated: this is the run START line it already prescribes, carrying one more fact.
        // F-M684: die Zähler der Quellen gehören zu DIESEM Lauf — die Summenzeile steht im finally,
        // also auch dann, wenn der Lauf abbricht (dann mit dem Stand bis zum Abbruch).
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

        // F-M1048: die Warteschlange führt Plätze, nicht Objekte — das Bibliotheksobjekt lebt nur so
        // lange, wie es dieser eine Durchlauf braucht.
        // F-M1049: die Bibliothek wird stueckweise gelesen — Kennungen zuerst, Objekte in Bloecken.
        // Bis 12.4.2.157 stand hier `var alle = CollectItems(...)`: 2.765 Objekte auf einmal, rund
        // 400 MB, die bis zum Laufende lagen. Der Block faellt nach dem Auslesen der Platzfelder weg.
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
            // F-M614 (Operator-Anweisung 18.11.2026: „Und das generell. Also nicht pro track, nicht
            // pro lauf, pro file"): was der VORIGE Gegenstand geschrieben hat, geht jetzt in die Datei.
            // Bis heute lag alles bis zum Laufende in der F-M602-Klammer, und ein Neustart mitten im
            // Lauf rollte es zurueck. No-Op, wenn nichts offen ist.
            Registry.Flush();

            // F-M598: wie lange das vorige Item gedauert hat.
            LogUtil.Detail(_logger, "[Sub Scribe-D] LAUF download — item {Index}/{Count} {Name} — previous item took {Ms} ms (F-M598)",
                pos + 1, items.Count, items[pos].Name, itemTakt.ElapsedMilliseconds);
            itemTakt.Restart();

            // F-M1048: das Objekt dieses Platzes — und nur dieses. Ein Eintrag, den die Bibliothek
            // inzwischen nicht mehr kennt, fällt aus der Warteschlange statt den Lauf zu beenden.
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
                // F-M591: der Ausstieg wurde oben schon begruendet protokolliert.
                break;
            }

            // F-M713: hier stand der Ausstieg für den ganzen Lauf (F-M48). Eine Quelle, die ihr
            // Kontingent verbraucht hat, fällt jetzt allein aus — der Lauf arbeitet weiter.

            idx++;
            if (idx == 1)
            {
                // F-M919: die Phase ist das, was der Block auf der Statusseite als Wort zeigt.
                Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.SetPhase(upload: false, "download");
            }

            // Fine-grained progress: item start + item done (streams inside report via 0.5 steps)
            progress?.Report((idx - 1 + 0.05) / Math.Max(items.Count, 1) * 100);
            // F-M919/F-M920: derselbe Punkt geht an den Live-Stand — dort zählt er gegen die GANZE
            // Warteschlange (der Nenner steht im Verteiler) und trägt den Zählerstand dieses Laufs mit.
            Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Sync(
                upload: false,
                done: idx - 1,
                downloaded: summary.StatisticDownloaded,          // F-M987: F-M958 gilt auch laufend
                rejectedDownload: summary.StatisticRejected,      // F-M987: nur Abgerufenes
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
                downloaded: summary.StatisticDownloaded,          // F-M987: F-M958 gilt auch laufend
                rejectedDownload: summary.StatisticRejected,      // F-M987: nur Abgerufenes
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
                // order 13.11.2026: "doch nur die in der queue"). The archive is in the cache, so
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
            // F-M592: ein Timeout beim Melden ist kein Lauf-Abbruch — die Meldungen bleiben offen.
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

        // F-M535: die Spuren werden erst NACH dem Melde-Versand abgehaengt. Vorher stand das
        // Abhaengen davor, und damit fehlte im Log bei jeder Meldung, die im Flush hinausging, die
        // Zeile "API call POST …/report" — der Bericht stand in der Statistik, sein Beleg nicht im
        // Log (gemessen 16.11.: 2 Meldungen gezaehlt, 1 POST-Zeile sichtbar).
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

        // F-M884: die Messung des Laufs. `allocated` ist der Verbrauch, den der Lauf VERURSACHT hat
        // (Summe aller Allokationen, auch der verworfenen); `live heap` ist das, was danach noch im
        // GC steht, `working set` das, was der Prozess beim Betriebssystem belegt. Die drei Zahlen
        // zusammen trennen „teuer" von „haelt Speicher": ein Lauf mit 40 MB Allokation und 300 MB
        // Working Set ist billig, einer mit 2 GB Allokation ist es nicht, auch wenn er danach
        // wieder klein aussieht.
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
            // F-M1036: dieselbe Unterscheidung wie im Upload — ein Abbruch von innen ist kein Stopp.
            LogUtil.Normal(
                _logger,
                "[Sub Scribe-D] download: aborted from inside the run — not a stop, the run token was untouched ({Reason}). Keeping the partial result. {N} saved",
                ex.Message, summary.Downloaded);
            summary.TimedOut = true;
            return summary;
        }
        finally
        {
            Registry.EndBatch(); // F-M602: schreibt, was die Klammer gesammelt hat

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
            // F-M684: die Summenzeile der Netzarbeit, je Quelle eine — steht im finally, damit sie auch
            // nach einem Abbruch erscheint.
            Sources.SourceTraffic.WriteSummary(_logger, Sources.SourceTraffic.KnownKeys);

            // F-M964: ein Download-Lauf legt Packs im Archiv und Klang-Signaturen ab. Beide werden
            // EINMAL je Lauf geraeumt — sonst startet der naechste Lauf auf einem vollen Deckel, und
            // die woechentliche Runde waere die einzige, die je aufraeumt.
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

            // F-M965: die Summenzeile der Ablage gehoert zum Lauf — danach faengt sie neu an.
            Api.ApiSearchCache.WriteRunSummary(_logger);

            // F-M967/F-M970: der Kontext gibt seine 41.000 verfolgten Zeilen frei — als Nacharbeit
            // der Freigabe, also bevor ein wartender Lauf das Schloss bekommen kann.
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
    /// F-M684: die Paare sind Massenzeilen (gemessen 7 016 Aufruf/Antwort-Paare eines Tages) und stehen
    /// deshalb auf echtem Debug-Pegel. Der Kanal ist zugleich die Zählquelle der Netzarbeit: jede Zeile
    /// geht durch <see cref="Sources.SourceTraffic.NoteTrace"/>, das die Anfrage der Quelle zuordnet und
    /// in ihrem Zähler führt.
    /// </para>
    /// </summary>
    /// <param name="msg">Die Zeile des Kanals.</param>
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
    /// F-M813 (Betreiber-Anweisung 29.11.2026: „Api und download/upload rate limit gelten global für alle
    /// endpoints"): Das Kontingent gilt JE QUELLE und für ALLE ihre Endpunkte — die Reaktion auf eine 429
    /// muss deshalb die Quelle fragen, die sie geschickt hat.
    /// <para>
    /// Vorher stand hier <c>_sources.QuotaAsync(forDownload: true, ct)</c> ohne Schlüssel. Diese Form
    /// antwortet mit der ERSTEN Quelle der Registry, die ein Kontingent führt — also mit SubDL, egal wer
    /// die 429 geschickt hat. Eine 429 von opensubtitles.com (20 Abrufe am Tag) wurde damit gegen SubDLs
    /// Zähler geprüft, dort stand „verfügbar", und der Lauf hat sie als kurzfristige Drosselung
    /// verbucht statt als aufgebrauchtes Tagesbudget: der Abruf lief weiter und verbrannte Anfragen.
    /// </para>
    /// </summary>
    /// <param name="quelle">Der Schlüssel der Quelle, die die 429 geschickt hat; null = Vorgabe der Registry.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Wahr, wenn nach dem Warten weitergearbeitet werden soll.</returns>
    /// <param name="quelleFrist">
    /// F-M821: die Frist, die die <em>Antwort</em> der Quelle genannt hat (aus einem 406/429 des Abrufs),
    /// oder null. Sie schlägt alles andere — sie ist die einzige Auskunft, die zum eben gescheiterten
    /// Abruf gehört.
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
        // F-M960 (a) (Betreiber-Korrektur 10.12.2026: „Das ist aber ein Bug", zu F-M941 (c)/(d)):
        // eine unlesbare Auskunft ist KEINE Auskunft über das Kontingent. Sie nimmt die Quelle nicht
        // aus dem Lauf, sondern fällt auf die Leiter zurück — der Tagespfad gilt nur noch für ein
        // BESTÄTIGTES `Spent`.
        // F-M733: Kontingent über den Status-Vertrag.
        var kontingent = await _sources.QuotaAsync(quelle, forDownload: true, ct).ConfigureAwait(false);
        var read = kontingent.State switch
        {
            Sources.SourceQuotaState.Available => QuotaRead.Available,
            Sources.SourceQuotaState.Spent => QuotaRead.Spent,
            // F-M835: Stunde aufgebraucht — die Quelle pausiert, es wird kein Feuer gestellt.
            Sources.SourceQuotaState.Paused => QuotaRead.Paused,
            _ => QuotaRead.Unreadable,
        };
        if (read == QuotaRead.Paused)
        {
            // F-M898 (Betreiberanweisung 04.12.2026: „Und pause ist verkehrt. Ich will ein Recovery fire,
            // wie für das tageslimit auch"): die fünfte Quelle meldet ihre leere STUNDE nicht mehr als
            // „Paused", sondern wie das Tageslimit als „Spent" mit Termin — sie läuft damit durch
            // denselben Weg. Dieser Zweig bleibt für eine Quelle, die von sich aus pausiert: sie nimmt
            // für den Rest des Laufs nicht teil, ohne Feuer (F-M835).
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

        // F-M960 (a): nur ein BESTÄTIGTES `Spent` geht in den Tagespfad. Eine unlesbare Auskunft
        // (und jeder künftige Zustand, den dieser Schalter nicht kennt) kostet einen Strich und
        // lässt die Quelle im Rennen — F-M941 (d): „jeder Fehler dabei führt zur Leiter zurück und
        // nie zum Abbruch des Laufs". Gemessen am 10.12.2026 nahm der alte Zweig subf2m, tvst und
        // mst in 18 Sekunden aus dem Lauf, obwohl sie im selben Augenblick noch lieferten.
        if (read != QuotaRead.Spent)
        {
            if (!string.IsNullOrEmpty(quelle))
            {
                MerkeQuelleTot(quelle);   // Leiter (F-M927/F-M890), kein Tagesausschluss
            }

            return false;
        }

        // F-M829 (Betreiber-Korrektur 30.11.2026: „Kein retry, keine pause"): das Kontingent ist
        // aufgebraucht — die Quelle ist damit für den REST dieses Laufs raus, nicht nur für diesen
        // einen Abruf. Vorher fragte jedes weitere Item sie erneut: gemessen auf Prod am 30.11.2026
        // 341 OS-Aufrufe in 29 Minuten, Median 4 s Abstand, jedes Mal dieselbe Antwort („renewed in
        // 18 h 23 m"). Steht ein anderer Grund im Spiel (Netz, Zugang), hat F-M592 die Quelle schon
        // genommen; hier kommt der Fall, den nur die Quelle selbst kennt.
        if (!string.IsNullOrEmpty(quelle))
        {
            // F-M829: das Kontingent IST aufgebraucht — hier bleibt es beim sofortigen Aus (F-M927 nimmt
            // nur die Fälle, in denen die Quelle gar nicht erklärt hat, dass sie nicht mehr kann).
            MerkeQuelleTot(quelle, sofort: true);
        }

        // F-M817 (Betreiber-Anweisung 29.11.2026: „Ferner müsste das recovery fire für ost.com auch
        // eingeführt werden"): Der Reset kommt von der QUELLE, die die 429 geschickt hat. Bis hierher
        // stand hier ausschließlich `_api.RateLimitResetUtc` — die Kopfzeile von subdl.com. Eine 429
        // von opensubtitles.com hat keine solche Kopfzeile, also landete ihr Feuer auf „nächste
        // UTC-Mitternacht", obwohl die Quelle ihren Reset selbst nennt (`reset_time_utc`, gemessen:
        // 23:59:59 UTC). Reihenfolge: Selbstauskunft der gefragten Quelle, dann die Kopfzeile, dann
        // UTC-Mitternacht als Notanker.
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
            // F-M945: ein aufgebrauchtes Kontingent EINER Quelle beendet den Lauf nicht, solange eine
            // andere noch antwortet. Gemessen am 09.12.2026: der Lauf endete bei 461 von 1260, obwohl
            // tvsubtitles weiterlief.
            if (!LebtNochEineQuelle(quelle))
            {
                _logger.LogWarning(
                    "[Sub Scribe-D] Daily limit again and no source is left — run stopped, next scheduled run (F-M945).");
                return false;
            }

            _logger.LogWarning(
                "[Sub Scribe-D] {Source}: allowance spent — it stays out, the run continues with the others (F-M945).",
                quelle ?? "the source");

            // Die Quelle bleibt fuer den Rest des Laufs draussen (oben geschehen); false heisst hier
            // "diesen Abruf auslassen", NICHT "den Lauf beenden" — das entscheidet allein
            // LebtNochEineQuelle (F-M945).
            return false;
        }

        _dailyLimitWaits++;

        // (user decision 09.09.2026 "Neustart nach daily limit von random 2..4h nach
        // Offiziellem Reset"): resume 5-30 min AFTER the official reset (,
        // 11.09.2026: quota resets roll, big offset no longer needed) — not exactly at it —
        // every API consumer hammers SubDL at 00:00 UTC (verified: the 02:05 post-reset
        // run died on a service_busy 429 five minutes after reset, panel showed 24/2000).
        // Same anti-synchronization rationale as F-M51's per-installation anchors.
        // F-M817: der Reset der gefragten Quelle gilt, wenn sie einen nennt; sonst die Kopfzeile; sonst
        // der Notanker. Vorher entschied allein `_api.Edge429NoHeaders` bzw. die SubDL-Kopfzeile, sodass
        // die vierte Quelle immer auf dem Notanker landete.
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
        // F-M897: das Feuer traegt die Quelle mit, deren Kontingent erschoepft ist. Beim Feuern fragt der
        // Lauf dann nur sie — die uebrigen Engines haben in der Zwischenzeit nichts verpasst.
        // F-M898: die Zugabe hängt am FENSTER der Auskunft — die leere Stunde der fünften Quelle bekommt
        // 5..15 min, ihr Tag 15..45 min (F-M880), jede andere Quelle die allgemeinen 30..300 min (F-M874).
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
    /// F-M942: Vorlauf, um den ein gemerkter Fehlschlag VOR der nächsten Wiederfrage endet. Drei
    /// Stunden, weil der Versuch dann einmal vor dem fälligen Eintrag wiederholt wird statt danach.
    /// </summary>
    private static readonly TimeSpan SeasonMissLead = TimeSpan.FromHours(3);

    /// <summary>
    /// F-M942: die Merkfrist für Staffel-Fehlschläge des Eintrags, der gerade läuft (Takt − 3 h).
    /// </summary>
    private TimeSpan _seasonMissTtl;

    /// <summary>
    /// F-M953: das Rate-Limit des Eintrags — EINMAL bezahlt, gemessen über die ganze Engine-Schleife.
    /// <para>
    /// Betreiber-Anweisung 10.12.2026, wörtlich: „das api rate limit global über alle suchen der
    /// engines für den jeweiligen item gilt. Sprich: engine 6 ended minus engine 1 startet. Wenn dann
    /// noch nicht rate limit verbraucht ist die Differenz warten." Die Pause nach dem einzelnen Aufruf
    /// ist für die Dauer der Schleife ausgesetzt (<see cref="Api.ExternalApiPacer.SuspendForSweep"/>);
    /// hier wird nur noch gewartet, was bis zur eingestellten Pause fehlt. Ein Eintrag, dessen Suche
    /// ohnehin länger gedauert hat, wartet gar nicht.
    /// </para>
    /// </summary>
    /// <param name="item">Der Eintrag — nur für das Protokoll.</param>
    /// <param name="startTicks">Die Startmarke der Engine-Schleife.</param>
    /// <param name="ct">Cancellation token des Laufs.</param>
    /// <returns>Ein Task, der nach dem Rest der Pause fertig ist.</returns>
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

        // F-M956 (Betreiber-Anweisung 10.12.2026, auf die Frage nach dem Leerlauf: „Ja"): hat keine
        // Quelle wirklich gefragt — alles im Refetch-Fenster übersprungen, alle Quellen abgeschaltet —,
        // dann ist auch nichts zu bezahlen. Gemessen 10.12.2026: 246 von 249 Eintraegen hatten keinen
        // einzigen Aufruf und verbrannten zusammen 123 s.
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
            // F-M1040: die losen Seitenwagen stehen bei Jellyfin als externe Untertitelspuren —
            // mit Pfad, Sprache, HI und Forced. Kein Verzeichnisblick im Lauf.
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
        // F-M829: der Stempel führt die Quellenlage mit — eine geänderte Lage (Quelle dazu, weg oder
        // neu eingeschaltet) hebt den Takt von selbst auf, statt ein Urteil über drei Quellen als
        // Antwort auf eine Frage an vier stehen zu lassen.
        // F-M950: das Tor fragt jetzt zusätzlich die eingeschalteten Quellen — hat jede ihren eigenen
        // Zeitpunkt im Fenster, ist der Eintrag nicht fällig, auch ohne Gesamtstempel.
        if (!_searchTracker.IsDue(item.Id.ToString(), refetchGap, targets, QuellenFingerabdruck(), EingeschalteteQuellen()))
        {
            summary.SkippedItems++;
            summary.SkippedNotDue++;
            return;
        }

        // F-M942 (Bediener-Anweisung 09.12.2026: „Merkdauer … Refetch interval minus 3 h würde ich
        // dynamisch sagen"): die Frist eines gemerkten Fehlschlags ist der Takt DIESES Eintrags minus
        // drei Stunden — und der Takt kommt aus DERSELBEN Funktion wie das Tor oben
        // (`NextAskGap`), damit Merker und Wiederfrage nicht auseinanderlaufen. Ohne Takt
        // (Manual/Never) gibt es keine Frist; dann merkt nur der laufende Lauf.
        // F-M959: der Takt ist der Takt — eine leere Antwort verlaengert ihn nicht mehr.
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

        // F-M217 (27.09.2026, user decision "immer typneutral suchen und uns nicht auf
        // die JF-Klassifizierung einlassen"): the FILE NAME is the authority for the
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

        // F-M203 (25.09.2026, user decision "TMDb-Key wird verpflichtend, nur Serien
        // verweigern"): a SERIES cannot be matched without TMDB — the show id that both
        // the SubDL search and the series/episode pairing need comes from the key. Films
        // keep working. Same fail-closed rule as the upload side.
        // F-M231 (27.09.2026, user decision "Wir testen jfs id immer gegen tmdb"): the FILE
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
            // F-M1040: dieselbe Auskunft wie ein Verzeichnisblick, nur aus Jellyfins Spuren.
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

        // F-M504 (Nutzerkorrektur 15.11.2026: „Suchen engines werden der Reihenfolge nach befragt.
        // Zur zeit sind es 2"): die Quellen werden in der eingestellten Reihenfolge GEFRAGT, nicht nur
        // in ihr sortiert. Bis hierher stand die SubDL-Suche als fester Block in dieser Methode und
        // lief deshalb IMMER zuerst; die Einstellung `DownloadOrder` entschied danach nur, wer in der
        // Rangfolge fuehrt und wer als „Zusatzquelle" nachgefragt wird. Bei `TvSubtitlesFirst` wurde
        // tvsubtitles damit erst NACH SubDL gefragt — die eingestellte Reihenfolge war eine Aussage
        // ueber die Rangfolge, nicht ueber den Ablauf.
        //
        // Jetzt gibt es EINE Schleife ueber `DownloadQueryOrder()` — die eingestellte Quelle zuerst,
        // danach die uebrigen in Enum-Reihenfolge, JE QUELLE gefiltert ueber `SourceAllowed` und einen
        // verdrahteten Endpunkt:
        //
        //   * die Hauptsuche (SubDL) ist die Abfrage IHRER Quelle. `RunV2SearchAsync` ist mehr als
        //     eine Suchanfrage (Id-Pruefung mit Backfill, HI-Pool, Quota-Pfade) und bleibt deshalb
        //     genau der Block, der er war — er laeuft nur an der Stelle, die die Reihenfolge vorgibt.
        //   * jede andere Quelle wird fuer JEDE fehlende Sprache genau einmal ueber ihren Endpunkt
        //     gefragt (`ForeignCandidatesAsync`), in derselben Schleife, an ihrer Stelle.
        //
        // Innerhalb der Schleife gibt es KEINEN Ausstieg: eine leere Antwort der ersten Quelle beendet
        // nichts, die naechste wird trotzdem gefragt (F-M504). Erst NACH der Schleife entscheidet
        // sich, ob der Vorgang „keine Kandidaten" hat. Die Rangfolge der Treffer folgt derselben
        // Liste: Rang 0 ist die zuerst gefragte Quelle (`quellenRang` weiter unten).
        var quellenReihenfolge = DownloadQueryOrder(isSeries);

        // Die Antworten der Quellen. Die Hauptsuche traegt ihre Kandidaten selbst ein, jede
        // Zusatzquelle ihre Treffer je Sprache — nach der Schleife ist jede gefragte Quelle genau
        // einmal gelaufen, und keine hat auf die andere gewartet.
        List<SubtitleCandidate> candidates = new();
        bool usedBackup = false;
        int thresholdPassCount = 0;
        var fremdProSprache = new Dictionary<string, List<SubtitleCandidate>>(StringComparer.OrdinalIgnoreCase);

        // F-M664 (Betreiber-Anweisung 21.11.2026: „Jede engine arbeitet fur sich"): die HI-Treffer
        // werden JE ENGINE gefuehrt, nicht in einem gemeinsamen Topf. Der Schluessel ist die Quelle;
        // gelesen wird die Sammlung in der Reihenfolge, in der die Engines gefragt wurden
        // (`quellenReihenfolge`) — siehe `HiPoolForLanguage` weiter unten.
        //
        // F-M663 hat die zwei Seiten EINER Antwort getrennt (regulaer gegen HI). Das reichte nicht:
        // die HI-Treffer aller Zusatzquellen wurden danach in die Liste gekippt, die auch der
        // SubDL-HI-Pool speist — damit konnte die HI-Seite der einen Engine von der anderen gefuellt
        // werden. Hier steht deshalb ein Korb JE QUELLE, und keiner kennt den anderen.
        var hiProQuelle = new Dictionary<string, List<SubtitleCandidate>>(StringComparer.Ordinal);

        // F-M504: welche Quellen dieser Vorgang TATSAECHLICH gefragt hat, in Frage-Reihenfolge. Die
        // Abschlusszeile nennt genau diese Liste; eine uebersprungene Quelle (Schalter aus oder nicht
        // konfiguriert) steht nicht darin.
        var gefragteQuellen = new List<string>();

        // F-M504: die Abfrage der Hauptsuche als eigener Schritt. Sie ist mehr als eine Suchanfrage
        // (Id-Pruefung mit Backfill, HI-Pool, Quota-Pfade) und bleibt deshalb der Block, der sie war;
        // sie laeuft nur da, wo die Reihenfolge sie hinstellt. Rueckgabe falsch = die Suche kam nicht
        // durch (429/5xx/403): der Vorgang endet dann hier, wie bisher (F-M48).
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
            // F-M547: die 0,5-s-Pause vor der Suche entfaellt — der PacingHandler zieht sie jetzt nach
            // JEDER externen Antwort, also auch nach der vorigen. Vorher war sie doppelt (einmal vor
            // der Suche, einmal nach der Antwort davor).
            // (16.09.2026, user decision): this pause is the only one before a search. An
            // extra delay sat here once and doubled it — every search waited 2× MinCallPauseSec.

            // F-M947 (Betreiber-Anweisung 09.12.2026: „Es sind aber 3 Quellen draußen" und „Sehr gut.
            // Wir suchen bei subdl was, was wir dann nicht runterladen können"): die Hauptsuche wird
            // EINMAL je Lauf auf ihren ABRUF-Topf geprüft, bevor sie sucht. Bis hierher fragte nur der
            // 429-Zweig unten, und der liest den SUCH-Topf — ein leerer Abruf-Topf bei freier Suche
            // blieb damit unsichtbar: gemessen am 09.12.2026 stand SubDL bei 50/50 Downloads, hatte
            // 1.882/2.000 Suchen frei und wurde weiter gefragt (20 Anfragen in 65 s). Ein Treffer, den
            // man nicht holen darf, ist keiner.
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
                // F-M713: NICHT der ganze Lauf endet hier — nur diese Quelle. Sie wird für den Rest
                // des Laufs nicht mehr gefragt (MerkeQuelleTot), die anderen bedienen weiter.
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
                    // F-M733: Kontingent über den Status-Vertrag.
                    // F-M813: gefragt ist die Quelle, die gesucht hat (Hauptsuchquelle dieses Laufs).
                    var kontingent = await _sources.QuotaAsync(MainSearchKey, forDownload: false, ct).ConfigureAwait(false);
                    var read = kontingent.State switch
                    {
                        Sources.SourceQuotaState.Available => QuotaRead.Available,
                        Sources.SourceQuotaState.Spent => QuotaRead.Spent,
                        // F-M835: Stunde aufgebraucht — die Quelle pausiert, kein Feuer.
                        Sources.SourceQuotaState.Paused => QuotaRead.Paused,
                        _ => QuotaRead.Unreadable,
                    };
                    bool searchExhausted = read == QuotaRead.Spent;
                    bool searchUnreadable = read == QuotaRead.Unreadable;

                    // F-M835 (Betreiberansage 30.11.2026: „Bei Stundenlimit ss für den aktuellen lauf
                    // pausieren/rausnehmen"): nur das STUNDEN-Budget ist leer — die Quelle fällt für
                    // diesen Lauf aus der Kette, und es wird KEIN Feuer gestellt. In einer Stunde ist
                    // sie von selbst wieder da; ein Feuer gehört allein dem TAGES-Budget.
                    if (read == QuotaRead.Paused)
                    {
                        // F-M835 (Betreiberansage 30.11.2026: „bei Stundenlimit auch Recovery fire nur halt
                        // mit plus 2 min bis plus 5 min jitter"): die Quelle pausiert für diesen Lauf, und
                        // das Feuer steht auf der Frist der Antwort — Reset plus 2 bis 5 Minuten. Es gilt
                        // dieselbe Sammelregel wie beim Tag: der späteste aller Termine setzt sich durch.
                        summary.QuotaStopped++;
                        MerkeQuelleTot(MainSearchKey);
                        DateTime stundenFeuer = kontingent.ResetAtUtc?.UtcDateTime ?? DateTime.UtcNow.AddHours(1);
                        ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleRecoveryFireAt(upload: false, stundenFeuer);
                        _logger.LogWarning(
                            "[Sub Scribe-D] {Source}: hour allowance spent — source paused, one recovery fire at {Fire} UTC (F-M835).",
                            MainSearchKey, stundenFeuer.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));
                        return false;
                    }
                    // F-M960 (c) (Betreiber-Korrektur 10.12.2026: „Das ist aber ein Bug"): dieselbe Regel
                    // für die SUCHE. Eine unlesbare Auskunft ist keine Auskunft über das Kontingent; sie
                    // nimmt die Hauptsuche nicht für den Tag aus dem Lauf, sondern kostet einen Strich
                    // (F-M927/F-M890). Nur ein bestätigtes `Spent` geht in den Tagespfad.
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
                        unreadable: false);   // F-M960 (c): oben abgefangen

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
                        MerkeQuelleTot(MainSearchKey);   // F-M713: nur die Hauptsuche faellt aus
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
                        MerkeQuelleTot(MainSearchKey);   // F-M713: nur die Hauptsuche faellt aus
                        _logger.LogWarning(
                            "[Sub Scribe-D] Search allowance spent — this source is out at {File}; no recovery fire (continue-after-limit is off or arrival run) (F-M238).",
                            Path.GetFileName(mediaPath));
                    }
                }

                return false;
            }

            candidates = ergebnis.Candidates;
            // F-M664: der HI-Pool der Hauptsuche ist der Korb DIESER Engine — er wird nicht mit dem
            // einer Zusatzquelle geteilt.
            hiProQuelle[MainSearchKey] = ergebnis.HiCandidates;
            usedBackup = ergebnis.UsedFilenameFallback;
            thresholdPassCount = ergebnis.ThresholdPassCount;

            return true;
        }

        // Die Frage-Reihenfolge selbst: eine Quelle nach der anderen, jede genau einmal. Steht
        // tvsubtitles vorn, wird ERST fuer alle fehlenden Sprachen tvst gefragt und DANACH die
        // SubDL-Suche gefahren; steht SubDL vorn, ist es umgekehrt. In beiden Faellen laeuft
        // dieselbe Schleife — die Reihenfolge ist Daten, kein Sonderfall im Code.
        // F-M521: was die Adresse geantwortet hat, je Quelle EINE kurze Angabe. Sie geht in die
        // Verdichtungszeile, damit „asked: tvsubtitles" nicht mehr behauptet werden muss: dort steht
        // dann der Status der Seite und die Zahl der Treffer.
        var antworten = new Dictionary<string, string>(StringComparer.Ordinal);

        // F-M591: welche Quellen in DIESEM Artikel gar nicht geantwortet haben.
        var ohneAntwort = new List<string>();
        _quellenOhneAntwortInDiesemItem = 0;

        // F-M829: welche geplante Quelle in diesem Artikel gar nicht erst gefragt wurde, weil sie im
        // Lauf schon ausgefallen ist. Auch das ist keine Antwort — und damit kein Urteil, das
        // gestempelt werden darf.
        int uebersprungeneQuellen = 0;
        var kuerzlichGefragt = new List<string>();   // F-M949: diese Quelle hat den Eintrag schon gesehen

        // F-M953 (Betreiber-Anweisung 10.12.2026): das Rate-Limit gilt für den EINTRAG, nicht für
        // jeden Aufruf. Die Uhr läuft ab der ersten Engine, die Pause nach dem einzelnen Aufruf ist
        // für die Dauer der Schleife ausgesetzt — bezahlt wird unten einmal, und nur die Differenz.
        long taktStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        using IDisposable taktAussetzung = Api.ExternalApiPacer.SuspendForSweep();

        foreach (var engine in quellenReihenfolge)
        {
            ct.ThrowIfCancellationRequested();

            // F-M769: was diese Quelle IST und kann, steht in ihren Fähigkeiten — der Ablauf fragt
            // sie, statt den Anbieter mit einer Konstanten zu vergleichen.
            Sources.SourceCapabilities caps = engine.Capabilities;
            string key = caps.Key;
            Configuration.SubtitleProvider quelle = Api.Endpoints.Provenance.Provider(key) ?? default;

            // F-M592: eine Quelle, die in diesem Lauf schon stumm geblieben ist, wird nicht erneut
            // gefragt — der Timeout kostet sonst je Artikel 90 s ohne Aussicht auf Antwort.
            if (_quellenTot.Contains(key))
            {
                uebersprungeneQuellen++;   // F-M829: nicht gefragt ist nicht "nichts gefunden"
                continue;
            }

            // F-M890: eine Quelle in ihrer Zwangspause wird nicht gefragt. Anders als bei F-M592
            // scheidet sie damit nicht aus dem Lauf aus — sobald die Pause vorbei ist, steht sie hier
            // wieder zur Frage. Was in der Zwischenzeit ohne sie bearbeitet wurde, bleibt offen und
            // kommt im nächsten Lauf wieder dran.
            if (IstInZwangspause(key))
            {
                uebersprungeneQuellen++;   // F-M890: nicht gefragt ist nicht "nichts gefunden"
                continue;
            }

            // F-M949 (Betreiber-Anweisung 09.12.2026: „Evtl kann man die gesuchten quellen die
            // innerhalb der refetch frist erfolgreich waren ja überspringen"): eine Quelle, die diesen
            // Eintrag innerhalb der Frist schon gefragt hat, wird nicht erneut gefragt. Sie gilt als
            // ERLEDIGT, nicht als ausgefallen — nur so kann der Stempel landen, wenn in diesem Lauf
            // eine andere Quelle fehlt. Ohne diesen Merker fragt jeder Nachlauf dieselben Quellen
            // erneut, und der Wochen-Takt kommt nie zustande.
            // F-M950: EINE Regel für beide Seiten — `IsSourceDue` rechnet mit `NextAskGap` und der
            // Toleranz aus F-M949, genau wie das Tor oben. Zwei Rechnungen für dieselbe Frage laufen
            // sonst auseinander (Befund 09.12.2026).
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
                // F-M497: eine Quelle ohne das, was ihr Pfad braucht, tritt nicht an — sie steht
                // dann auch nicht in der Liste der gefragten Quellen.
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
                    // F-M591: dieselbe Regel fuer die Hauptsuche — faellt SIE in den Timeout, wird die
                    // naechste Quelle gefragt statt den Lauf zu beenden.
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
                    // F-M713: die Hauptsuche ist ausgefallen — der Vorgang läuft mit den übrigen
                    // Quellen weiter (sie werden in dieser Schleife danach gefragt). Vorher endete
                    // hier der ganze Lauf; damit standen auch Einträge still, die tvst oder mst
                    // bedienen konnten.
                    continue;
                }

                _letzteFrageOhneAntwort = false;
                gefragteQuellen.Add(key);
                _searchTracker.MarkSourceAsked(item.Id.ToString(), key, targets);   // F-M949

                // F-M866: auch die Hauptsuche sagt, was sie gehört hat. Vorher stand ihr Name NACKT in
                // der Liste, und „kein Status lesbar" war von „hat nicht geantwortet" nicht zu
                // unterscheiden — eine leere Antwort sah wie eine Systemstörung aus. Gezählt wird der
                // reguläre Korb; die HI-Seite dieser Quelle hat ihren eigenen.
                antworten[key] = Api.SiteTrace.Answer(caps.Diagnostics?.LastStatus ?? 0, candidates.Count);
                continue;
            }

            // F-M504: eine Zusatzquelle wird fuer ALLE fehlenden Sprachen gefragt — genau einmal je
            // Sprache —, bevor die naechste Quelle an die Reihe kommt. Ohne fehlende Sprache gibt es
            // nichts zu fragen; dann steht sie auch nicht in der Liste der gefragten Quellen.
            // F-M873: „nichts zu fragen" gilt nur noch fuer die regulaere Seite. Fehlt die Variante,
            // ist fuer diese Quelle sehr wohl etwas zu fragen — sonst faellt die ganze Leiter aus und
            // die HI-Suche bleibt wieder eine Sache der Hauptsuche.
            bool nurVarianten = false;
            if (missing.Count == 0)
            {
                if (!_config.DownloadHearingImpaired || variantMissing.Count == 0)
                {
                    continue;
                }

                nurVarianten = true;
            }

            // F-M847 (Betreiber-Korrektur 30.11.2026: „Hatten wir nicht gesagt dass bei download quota zu
            // auch die entsprechende engine nicht mehr sucht mit sonderlocke für subsource?"): F-M829 gilt
            // für JEDE Quelle, nicht nur für die Hauptsuche. Ist das ABRUF-Kontingent dieser Quelle
            // aufgebraucht oder pausiert sie, wird sie gar nicht erst gesucht — ein Kandidat, den man
            // nicht holen darf, ist keiner. Gemessen am 30.11.2026 auf prod: opensubtitles.com stand bei
            // 20/20 Abrufen und wurde trotzdem 40-mal gefragt, 39 Aufträge, 12 Fehler, 0 Treffer.
            // Die Sonderlocke der fünften Quelle liegt in ihrer EIGENEN Auskunft: sie führt kein
            // Abruf-Kontingent, sondern Raten je Fenster, und ihre Antwort meldet Spent/Paused schon aus
            // dem Tages-/Stundenfenster (F-M830, F-M835). Hier wird nichts quellenspezifisch geprüft.
            if (_abrufKontingentGelesen.Add(key))
            {
                var abrufKontingent = await _sources.QuotaAsync(key, forDownload: true, ct).ConfigureAwait(false);
                if (abrufKontingent.State is Sources.SourceQuotaState.Spent or Sources.SourceQuotaState.Paused)
                {
                    // F-M941: „nicht mehr gefragt" ist ein Ausschluss, kein Strich. Bis 12.4.2.58 stand hier
                    // die Strich-Fassung — seit der Leiter aus F-M927 (drei Striche) blieb die Quelle damit
                    // im Lauf, obwohl die Zeile „source not asked this run" sagte: gemessen am 09.12.2026
                    // wurde opensubtitles.com nach dieser Zeile um 11:18 erneut gefragt (Timeout, Strike 2).
                    MerkeQuelleTot(key, sofort: true);
                    summary.QuotaStopped++;

                    // F-M835 (Betreiberansage 01.12.2026: „daily quota exceeded: recovery fire plus 30min
                    // plus 300 min or later if already one scheduled"): nennt die Auskunft eine Frist, wird
                    // sie zum Feuer. Das TAGES-Budget der fünften Quelle trägt sie (nächste UTC-Mitternacht
                    // plus 30..300 min), das STUNDEN-Budget nicht mehr („no recovery fire"). Die Sammelstelle
                    // behält das spätere der beiden Feuer — „or later if already one scheduled".
                    if (abrufKontingent.ResetAtUtc is { } ablaufFrist)
                    {
                        // F-M874 (Betreiberanweisung 01.12.2026: „Ja trotzdem auf alle tageslimits beim
                        // recovery fire plus 30... 300 minuten ansetzen. Alle 3 os, ss, subdl"): die
                        // gewürfelte Zugabe gilt fuer JEDES Tageslimit, nicht nur fuer subsource. Der Weg
                        // ueber ScheduleRecoveryFire wuerfelt sie (30..300 min, Krypto-RNG) und legt sie
                        // auf die Frist der Quelle; ScheduleRecoveryFireAt setzt sie NICHT.
                        // Ausnahme: subsource traegt die Zugabe schon in ihrer eigenen Frist (DayFireAt =
                        // naechste UTC-Mitternacht + 30..300) — dort kaeme sie sonst zweimal drauf.
                        // F-M880 (Betreiberanweisung 02.12.2026: „Jitter für ss bitte ausreichend auf 15 bis 45
                        // Minuten wählen. Jitter für os und subdl bleibt bei 30..300 Minuten"): die fünfte
                        // Quelle wuerfelt ihr eigenes Fenster, die anderen bleiben bei 30..300. Beide Wege
                        // wuerfeln jetzt — F-M879 hat die Zugabe vom Balken genommen, also darf sie hier
                        // nicht mehr fehlen (vorher trug die Frist der fuenften Quelle sie schon).
                        // F-M898: das FENSTER der Auskunft entscheidet die Zugabe — „hour" bekommt
                        // 5..15 min (leere Stunde), „day" bei der fünften Quelle 15..45 min (F-M880),
                        // alles andere die allgemeinen 30..300 min (F-M874).
                        // F-M902: dasselbe Routing wie in der Suche — das Fenster der Auskunft
                        // entscheidet den Topf (Stunde = eigenes Feuer, Tag = Abstimmung ohne Jitter,
                        // danach ein Wurf 30..240 Minuten).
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

            // F-M873 (Betreiberanweisung 01.12.2026: „Die ladder soll auch für hi durchlaufen werden"):
            // die Varianten fehlen genauso wie eine regulaere Sprache, also laeuft die Leiter fuer sie
            // mit — je Quelle und je Varianten-Sprache ein eigener Durchgang mit `hearingImpaired: true`.
            // Vorher ging `variantMissing` ausschliesslich an die Hauptsuche; tvst und subsource wurden
            // bei einem Titel, dem nur die HI-Fassung fehlte, gar nicht gefragt.
            var frageListe = new List<(string Lang, bool Variante)>();
            if (!nurVarianten)
            {
                foreach (string l in missing) { frageListe.Add((l, false)); }
            }
            if (_config.DownloadHearingImpaired)
            {
                foreach (string l in variantMissing) { frageListe.Add((l, true)); }
            }

            foreach ((string lang, bool variante) in frageListe)
            {
                ct.ThrowIfCancellationRequested();
                var treffer = fremdProSprache.TryGetValue(lang, out var bisher)
                    ? bisher
                    : new List<SubtitleCandidate>();
                _letzteFrageOhneAntwort = false;

                // F-M664: der HI-Korb DIESER Quelle. Er lebt so lange wie der Vorgang, weil eine
                // Engine mehrere Sprachen liefert — und er ist der einzige, den diese Quelle fuellt.
                if (!hiProQuelle.TryGetValue(key, out var hiKorb))
                {
                    hiKorb = new List<SubtitleCandidate>();
                    hiProQuelle[key] = hiKorb;
                }

                // F-M663/F-M664: die Methode gibt nur die regulaere Seite zurueck; was sie als HI
                // erkennt, landet in `hiKorb` — dem HI-Pool DIESER Engine, nicht in dieser Liste und
                // nicht im Korb einer anderen Quelle. Die Stufenfolge innerhalb von tvst (ZIP →
                // Einzeleintrag → HI) entscheidet der Endpunkt; hier kommt sie fertig an.
                treffer.AddRange(await ForeignCandidatesAsync(engine, title, imdbId, isSeries, season, episode, lang, tmdbId, mediaPath, mediaHash, hiKorb, variante, ct).ConfigureAwait(false));

                if (_letzteFrageOhneAntwort)
                {
                    ohneAntwort.Add(key);
                }

                fremdProSprache[lang] = treffer;
            }

            // F-M521: the status of the LAST request that source made, plus the hits it produced.
            // Je Quelle der Client, der sie wirklich gefahren hat; eine Quelle ohne eigenen Client in
            // diesem Lauf (die vierte) meldet 0 = „kein Status zu lesen" statt der Zahl einer anderen.
            // F-M769: der Status kommt aus der Selbstauskunft der Quelle, nicht aus einem Vergleich
            // mit ihrem Namen. Führt sie keine, meldet sie 0 = „kein Status zu lesen".
            int status = caps.Diagnostics?.LastStatus ?? 0;
            int trefferZahl = fremdProSprache.Values.Sum(liste => liste.Count(c => c.Provider == quelle));
            antworten[key] = Api.SiteTrace.Answer(status, trefferZahl);

            gefragteQuellen.Add(key);
            _searchTracker.MarkSourceAsked(item.Id.ToString(), key, targets);   // F-M949
        }

        // F-M953: die Schleife ist zu Ende — was an Rate-Limit noch offen ist, wird hier EINMAL
        // gewartet. War der Eintrag ohnehin langsamer als die Pause (Seitenabruf, Netz), ist nichts
        // zu tun: „engine 6 endet minus engine 1 startet" deckt das Limit schon.
        await RateLimitFuerEintragAsync(item, taktStartTicks, ct).ConfigureAwait(false);
        taktAussetzung.Dispose();

        // F-M663/F-M664: die HI-Treffer bleiben in ihren Koerben. Sie haengen an derselben Bedingung wie
        // der SubDL-HI-Pool: ohne `DownloadHearingImpaired` gibt es keine HI-Seite zu fuellen, also wird
        // auch nichts gelesen (und der Fall „HI-Fassung als Hauptspur" bleibt aus, wie bei SubDL).
        // GEMISCHT wird nichts: bis F-M663 kippte hier jede fremde Liste in `hiCandidates`, den Topf der
        // Hauptsuche. Gelesen wird die Sammlung jetzt JE SPRACHE ueber `HiPoolForLanguage`, Engine fuer
        // Engine in Frage-Reihenfolge (unten in der Sprachschleife) — jede Engine fuellt nur ihre Seite.
        if (!_config.DownloadHearingImpaired)
        {
            hiProQuelle.Clear();
        }

        // F-M591: hat KEINE der gefragten Quellen geantwortet, ist das ein Ausfall der Seiten und kein
        // Urteil ueber den Film. Erst drei Artikel in Folge beenden den Lauf — sonst wuerde er
        // stundenlang gegen tote Seiten laufen.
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
        // F-M504 (Nutzerkorrektur 15.11.2026): der Takt gehoert zur HAUPTSUCHE. Lief sie in diesem
        // Lauf nicht (ihr Schalter aus oder nicht konfiguriert), wird sie auch nicht als „gefragt"
        // gestempelt — sonst schoebe ein tvst-only-Lauf die naechste SubDL-Suche um das ganze
        // Intervall, obwohl SubDL gar nicht gefragt wurde.
        // F-M829: derselbe Grundsatz für den Takt selbst — ein halber Lauf ist kein Stempel. Fiel in
        // diesem Artikel eine geplante Quelle aus (keine Antwort oder schon vorher aus dem Lauf
        // genommen), wird gar nicht gestempelt: das Item bleibt fällig und wird im nächsten Lauf
        // erneut gefragt, statt den Takt lang als „gefragt" zu gelten. Die Quellen, mit denen
        // gestempelt wurde, gehen in den Stempel ein (Entities.LastSearchSources), damit eine
        // geänderte Quellenlage den Takt später von selbst aufhebt.
        // F-M951 (Betreiber-Entscheidung 09.12.2026: „Wir brauchen den sammelzettel noch?" — „Ja", er
        // soll weg): es gibt keinen Sammelzettel mehr. Was gefragt wurde, steht in den Quellen-Zetteln
        // (F-M949/F-M951), und die entscheiden auch die Fälligkeit. Hier bleibt nur eins: kam etwas,
        // fällt der Leer-Merker, damit die nächste Frage nicht auf den langen Takt wartet.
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
            // F-M664: jeder Engine-Korb wird einzeln gefiltert — die Regel gilt je Kandidat, nicht je Topf.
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

        // F-M504: die Antworten BEIDER Quellen liegen seit der Schleife oben vor — `candidates` von
        // der Hauptsuche, `fremdProSprache` von jeder Zusatzquelle (einmal je Quelle und Sprache,
        // gefragt in der eingestellten Reihenfolge). Hier wird nichts mehr geholt und nichts mehr
        // entschieden: die Sprachschleife unten liest nur noch, was schon da ist.

        // Erst wenn ALLE gefragten Quellen nichts haben, gilt der Vorgang als „keine Kandidaten"
        // (F-M504).
        if (candidates.Count == 0 && !fremdProSprache.Values.Any(liste => liste.Count > 0))
        {
            summary.NotAvailable += missing.Count;
            summary.SkippedNoCandidates++;
            // F-M183: LogUtil.PerItem gates on Verbose internally, so the run-end
            // Aggregate below is what makes this visible at Normal level (keeps
            // per-item lines out of Normal — 400 items must not mean 400 lines).
            // F-M504: die Zeile nennt die Quellen, die TATSAECHLICH gefragt wurden. „no candidates on
            // SubDL" behauptete eine Suche, an der tvsubtitles gar nicht beteiligt war — und wenn es
            // gefragt wurde, ist „nur SubDL war leer" die falsche Auskunft.
            LogUtil.PerItem(_config.LogMode, _logger, "[Sub Scribe-D] {File} — no candidates for [{Langs}] — asked: {Sources}",
                Path.GetFileName(mediaPath),
                string.Join(",", missing),
                gefragteQuellen.Count == 0
                    ? "none"
                    : string.Join(", ", gefragteQuellen.Select(q =>
                        (_sources.Capabilities(q)?.Short ?? q)
                        + (antworten.TryGetValue(q, out var a) ? " (" + a + ")" : string.Empty))));

            // F-M959 (Betreiber-Klarstellung 10.12.2026: „Wir haben gar keinen lang stempel mehr"):
            // hier stand der Lang-Stempel aus F-M661 — eine leere Antwort nahm den ganzen Eintrag fuer
            // sieben Takte (bis 30 Tage) aus dem Verkehr. Seit F-M950 entscheiden die Quellen-Zettel,
            // wann wieder gefragt wird; ein Stempel ueber den ganzen Eintrag haette diese Entscheidung
            // ueberschrieben. Ein leerer Korb ist deshalb nur noch eine Auskunft im Protokoll.
            return;
        }

        // F-M504: der Rang einer Quelle in der Frage-Reihenfolge — 0 heisst „zuerst gefragt". Er ist die
        // fuehrende Stufe der Rangfolge weiter unten. Bei zwei Quellen ist das dieselbe Aussage wie
        // vorher (tvsubtitles-first ⇔ tvst vor SubDL), bei drei Quellen bleibt sie richtig, ohne Umbau.
        // F-M769: der Rang ist ein Rang der QUELLE (Schlüssel), kein Vergleich mit einem Namen.
        var quellenRang = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < quellenReihenfolge.Count; i++)
        {
            quellenRang[quellenReihenfolge[i].Capabilities.Key] = i;
        }

        string orderText = quellenReihenfolge.Count == 0
            ? "none"
            : string.Join(", ", quellenReihenfolge.Select(e => e.Capabilities.Short));

        // F-M769: die Adresse, die die Familie dieser Medienart einnimmt — aus der Registry, nicht aus
        // einem festen Seitennamen. Sie steht nur noch als Etikett der Zeile.
        string seitenLabel = _sources.Engines
            .FirstOrDefault(e => e.Capabilities.Seat != e.Capabilities.Key && e.Capabilities.Serves(isSeries))
            ?.Capabilities.Key ?? "family";

        string videoBase = Path.GetFileNameWithoutExtension(mediaPath);
        double? videoFps = GetVideoFps(item);
        foreach (string lang in missing)
        {
            ct.ThrowIfCancellationRequested();
            // F-M912: eine Fassung, deren Name sie als Tonbeschreibung ausweist („Sound Description",
            // „Audio Description", „Hörfilmfassung", „AD"), beschreibt Geräusche über einer
            // eingeblendeten Hörfassung — sie ist kein Dialog und wird weder geholt noch synchronisiert.
            var langCands = candidates
                .Where(c => c.Language == lang)
                .Where(c => !Qa.AudioTrackChoice.IsSoundDescriptionRelease(c.ReleaseName))
                .ToList();

            // F-M664 (Betreiber-Anweisung 21.11.2026: „Jede engine arbeitet fur sich"): die HI-Seite
            // DIESER Sprache, Engine fuer Engine in der Reihenfolge, in der gefragt wurde. Kein Korb
            // kennt einen anderen — wer zuerst gefragt wurde, steht auch auf der HI-Seite zuerst, und
            // eine Engine ohne eigene HI-Treffer bringt keine fremden mit.
            var hiCandidates = HiPoolForLanguage(quellenReihenfolge, hiProQuelle, lang);

            // F-M485: bevor eine Sprache als „nicht verfügbar" gilt, bekommen die Zusatzquellen ihre
            // Gelegenheit — aber nur, wenn ihr Schalter an ist. Die Treffer laufen danach durch
            // dieselbe Rangfolge, dieselben Tore, denselben Fit und dieselbe Ablage wie ein
            // SubDL-Treffer; sie sind nur woandersher.
            // F-M491: die Reihenfolge aus der GUI entscheidet, wer ZUERST gefragt wird.
            // F-M494 (Messung 15.11.2026): F-M491 liess die zuerst gefragte Quelle die andere
            // ERSETZEN (die tvst-Liste nahm die Stelle der SubDL-Liste ein). Bei tvsubtitles-first
            // heisst das: 27 Folgen, jede mit genau einem tvst-Treffer, keine einzige SubDL-Zeile im
            // Log — und weil eine tvst-Fassung ohne nachweisbare Korrektur die Suche fuer diese
            // Sprache beendet, kam SubDL nie zum Zug (6 signifikant, 19 als Original behalten, 1
            // verworfen). Jetzt werden ALLE Endpunkte in der eingestellten Reihenfolge gefragt, und
            // ihre Listen werden ZUSAMMENGEFUEHRT: jede Quelle bekommt ihren eigenen Versuch, auch
            // wenn die erste Treffer geliefert hat. Wer zuerst laeuft, entscheidet die fuehrende Stufe
            // dieser Rangfolge — hier geht keine Quelle verloren.
            //
            // F-M494, zweiter Teil (Operator-Anweisung 15.11.2026: „Vor Start des jeweiligen Endpunkts
            // pruefen ob er per Toggle freigeschaltet ist"): der Start jedes Endpunkts fragt den
            // Schalter ueber SourceAllowed, nicht ueber den Toggle direkt — dieselbe Pruefung steht
            // vor jedem Abruf eines Kandidaten.
            //
            // F-M504: die Treffer wurden OBEN geholt — einmal je Quelle und Sprache, VOR dem Ausstieg
            // bei leerer Hauptantwort. Hier wird die Antwort nur noch GELESEN, nicht erneut geholt:
            // `fremdProSprache` ist der einzige Zugang zu ihr, und es gibt keinen zweiten Aufruf, der
            // ihn umgehen koennte (kein Doppelabruf, fuer JEDE Quelle).
            if (fremdProSprache.TryGetValue(lang, out var fremd) && fremd.Count > 0)
            {
                // Anhaengen statt ersetzen (F-M494). Der Rest des Laufs (Rangfolge, Tore, Fit,
                // Ablage) bleibt derselbe — die Treffer sind nur woandersher.
                candidates.AddRange(fremd);
                langCands = candidates.Where(c => c.Language == lang).ToList();
            }

            if (gefragteQuellen.Any(key => key != MainSearchKey))
            {
                // Eine Zahl JE gefragter Quelle in EINER Zeile: eine Quelle, die nichts geliefert hat,
                // ist damit im Log sichtbar und nicht mehr nur abwesend (F-M494). Die Zeile laeuft
                // ueber die Liste der Quellen und nicht ueber zwei feste Namen (F-M504) — eine dritte
                // Quelle steht hier ohne Umbau. Die Bedingung fragt, ob ausser der Hauptsuche
                // ueberhaupt eine Quelle mitgelaufen ist; ohne sie waere die Zeile eine Selbstauskunft.
                string zaehlung = string.Join(", ", quellenReihenfolge.Select(engine =>
                    langCands.Count(c => Api.Endpoints.Provenance.Name(c.Provider) == engine.Capabilities.Key)
                        .ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + " " + engine.Capabilities.Short + " candidate(s)"
                    + (antworten.TryGetValue(engine.Capabilities.Key, out var a) ? " (" + a + ")" : string.Empty)));
                // F-M510 (Messung 15.11.2026, erster Film-Lauf auf jf-test): hier stand das Etikett der
                // SERIEN-Seite fest im Text, obwohl die gefragte Adresse moviesubtitles.org war. Es
                // nennt jetzt die Adresse, die TATSAECHLICH gefragt wurde: seitenLabel (der Sitz der Familie,
                // den die Registry für diese Medienart führt)
                // ist die eine Stelle, an der die Medienart eine Seite auswaehlt (Serie → tvsubtitles,
                // Film → moviesubtitles). Die Aussage der Zeile bleibt unveraendert — Kandidaten JE
                // gefragter Quelle und die Frage-Reihenfolge; die Zaehlung laeuft weiter ueber die Liste
                // der Quellen, nicht ueber einen festen Namen.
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
                // F-M494: die fuehrende Stufe ist die QUELLE, und zwar in der eingestellten
                // Reihenfolge. Jeder Treffer der zuerst gefragten Quelle steht damit vor jedem
                // Treffer der naechsten, auch wenn dessen Textscore hoeher liegt — die weitere Quelle
                // wird gefragt, aber sie verdraengt die erste nicht. Innerhalb einer Quelle bleibt die
                // Rangfolge unveraendert (Pack vor Textscore).
                // F-M504: „zuerst gefragt" ist ein RANG in der Frage-Reihenfolge, kein Vergleich mit
                // einer bestimmten Quelle — bei drei Quellen sortiert dieselbe Zeile sie richtig.
                .OrderBy(x => QuellenRang(quellenRang, Api.Endpoints.Provenance.Name(x.Cand.Provider)))
                .ThenByDescending(x => x.Pack)
                .ThenByDescending(x => x.Score)
                .ToList();

            // Skip candidates already QA-rejected in earlier runs —
            // the next run walks ONLY fresh candidates (user decision 11.09.2026:
            // "remember the 3 unsuitable ones and try 3 different ones next run").
            // F-M893: nach Quelle getrennt — eine Kennung ohne ihre Quelle ist keine Aussage.
            var qaKnownRejected = _qaFails.GetSkippedBySource(item.Id.ToString(), lang);
            if (qaKnownRejected.Count > 0)
            {
                // Match by stable per-upload id (exact upload, not release family);
                // candidates without a parsable id stay eligible.
                int beforeMemoryFilter = ranked.Count;
                // F-M893: verglichen wird (Quelle, Kennung). Nur die Nummer zu prüfen ließ eine als
                // „subdl" verbuchte tvst- oder subsource-Nummer einen echten SubDL-Kandidaten mit
                // derselben Zahl blocken — die Nummernkreise der Quellen überschneiden sich.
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
            // F-M893: zu jeder Kennung die Quelle, aus der sie kam. Der Lauf fragt mehrere Quellen;
            // die Liste oben trägt nur Nummern, und die verraten die Quelle nicht.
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
                // F-M912: gelesen wird die erste GESPROCHENE Spur der Datei, nicht die Spur in der
                // Sprache des Untertitels. Eine Audiodeskription spricht über die Handlung und liefert
                // eine andere Sprechkurve; sie wird übersprungen.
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

                // F-M663: der Abruf der HI-Fassung fragt DIE QUELLE des Kandidaten — SubDL ueber sein
                // Archiv (NId), jede Zusatzquelle ueber ihren Endpunkt. Bis hierher stand hier fest
                // `FetchArchiveAsync`; ein tvst-Treffer waere damit ohne NId sofort gescheitert.
                foreach (var hi in hiWalk)
                {
                    if (hiSaved || ct.IsCancellationRequested)
                    {
                        break;
                    }

                    // F-M494, zweiter Teil: auch die SDH-Variante wird ueber ihren Endpunkt geholt —
                    // ist die Quelle des Kandidaten aus, wird SIE uebersprungen, nicht der Durchlauf.
                    if (!SourceAllowed(hi.Provider))
                    {
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] {File} [{Lang}] — candidate from {Source} skipped: that source is switched off",
                            Path.GetFileName(mediaPath), lang, Api.Endpoints.Provenance.Name(hi.Provider));
                        continue;
                    }

                    // F-M891: derselbe Kandidat wurde in diesem Lauf schon einmal geholt und als
                    // bekannt verworfen — kein zweiter Abruf, sondern ein Skip. Die Quelle bekommt
                    // keine Anfrage, das Kontingent bleibt ganz, und der Zähler „verworfen" bleibt
                    // ehrlich. Die Sperre endet mit dem Lauf.
                    if (_duplikateImLauf.Contains(KandidatSchluessel(hi)))
                    {
                        summary.SkippedItems++;
                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] {File} [{Lang}] — candidate {Release} skipped: its content was already fetched once in this run (F-M891)",
                            Path.GetFileName(mediaPath), lang, hi.ReleaseName);
                        continue;
                    }

                    // F-M921 (Betreiber-Anweisung 06.12.2026: „Wie in Meldedatenbank"): dieselbe Sperre
                    // gilt jetzt 65 Tage statt nur im Lauf — der Kandidat wird VOR dem Abruf
                    // ausgelassen. Gemessen am 06.12.2026: 88 Kandidaten an einem Tag geholt und als
                    // bekannt verworfen, gegen 35 gespeicherte Dateien; jeder neue Lauf holte sie erneut.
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
                            // F-M548: hier stand die Transfer-Pause vor dem HI-Abruf. Sie gehoert hinter
                            // das Ablegen (siehe die Stelle bei summary.Downloaded++) — vor der Anfrage
                            // bestrafte sie den Versuch, nicht die Uebertragung.
                            // F-M464: the SDH fetch carries its own outcome — no reset, no state on
                            // the client, nothing a later request could overwrite.
                            DownloadOutcome hiDl = hi.Provider == MainSearchSource
                                ? await FetchArchiveAsync(hi.NId, ct, season, episode, null, hi.Handle).ConfigureAwait(false)
                                : await FetchForeignHitAsync(hi, ct).ConfigureAwait(false);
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
                                hiDl = hi.Provider == MainSearchSource
                                    ? await FetchArchiveAsync(hi.NId, ct, season, episode, null, hi.Handle).ConfigureAwait(false)
                                    : await FetchForeignHitAsync(hi, ct).ConfigureAwait(false);
                                hiBytes = hiDl.Content;
                            }

                            // F-M882: EINE Stelle für Korrektur und Bannerbereinigung — nach der
                            // letzten Antwort des Abrufs, weil die Wiederholung frische Bytes bringt.
                            hiBytes = PrepareFetchedBytes(hiBytes, lang, Path.GetFileName(mediaPath));

                            // F-M988: was ueber die Quelle kam, zaehlt — auch wenn dieses Gate es
                            // gleich verwirft, und nie, wenn der Archiv-Cache geantwortet hat.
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
                                        // F-M913: die Herkunft der Messung wird getrennt gezählt.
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
                                                    // F-M769: Herkunft und Kennung der Quelle aus einer Auskunft.
                                                    var herkunftHiOriginal = OriginOf(hi, _sources);
                                                    Registry.MarkAndFlush(() => Registry.MarkDownloaded(
                                                        hiOriginalHash, mediaHash, lang, true,
                                                        fileName: Path.GetFileName(hiOriginalPath), path: hiOriginalPath,
                                                        // F-M493: auch das behaltene HI-Original traegt seine Herkunft.
                                                        // Der HI-Pool ist SubDL — die Marke ist die des HI-Treffers.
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

                                        // F-M769: Herkunft und Kennung der Quelle aus einer Auskunft.
                                        var herkunftHi = OriginOf(hi, _sources);
                                        Registry.MarkAndFlush(() => Registry.MarkDownloaded(
                                            hiHash, mediaHash, lang, true,
                                            Path.GetFileName(hiPath), hiPath,
                                            // F-M493: jede Ablage traegt ihre Herkunft, auch die HI-Fassung.
                                            origin: herkunftHi.Origin,
                                            originId: herkunftHi.OriginId,
                                            subdlDownloadId: herkunftHi.Subdl,
                                            tvSubtitlesDownloadId: herkunftHi.Tvst,
                                        osDownloadId: herkunftHi.Os, ssDownloadId: herkunftHi.Ss,
                                            moviesubtitlesDownloadId: herkunftHi.Msub));
                                        _qaFails.RecordSuccess(item.Id.ToString(), lang); // HI save resets the pair counter too
                                        // F-M759: auch die HI-Fassung kann aus einem Archiv kommen — dann
                                        // zaehlt sie einen Season pack, keinen Untertitel.
                                        // F-M988: der Abruf ist oben gezaehlt (ZaehleAbruf), auch hier
                                        // keine zweite Zaehlung am Ablegen.
                                        // F-M594: keine Pause mehr HIER — der Takt sitzt als Slot vor dem
                                        // naechsten Abruf (`WaitForTransferSlotAsync` in
                                        // `DownloadCandidateRawAsync`) und rechnet ab dem Ende des letzten
                                        // echten Transfers. Der Anker wurde dort gesetzt, als die Bytes kamen;
                                        // eine Pause nach dem Ablegen zaehlte den Tonabgleich doppelt.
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
                                    // F-M891: der Inhalt ist bekannt — der Kandidat wird für den REST
                                    // dieses Laufs gesperrt, damit er nicht wieder und wieder angefragt
                                    // wird. F-M921: diese Sperre gilt seit 06.12.2026 zusätzlich 65
                                    // Tage in der Meldedatenbank — der nächste Lauf lässt ihn VOR dem
                                    // Abruf aus (Betreiber: „permanent nein", also begrenzt).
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
                                // F-M891 (Betreiber-Anweisung 03.12.2026, nach der Messung „2 von 100
                                // waren eigentlich Skips"): ein Kandidat, den die Quelle nicht
                                // beantworten DURFTE — Kontingent erschöpft, Quelle im Lauf draußen —
                                // ist KEIN Reject. Der Hauptpfad zählt das seit F-M844/F-M848 als
                                // Skip; der HI-Zweig zählte es als Reject und blähte den Zähler auf.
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

                // F-M43 Stufe 1 — FPS pre-check (skip criterion when candidate fps unknown)
                //
                // F-M809: Wo die Quelle selbst umrechnen kann, ist eine abweichende Rate kein
                // Ausschluss, sondern ein Auftrag. Der Kandidat traegt dann beide Raten und der Abruf
                // schickt sie mit; entschieden wird ueber die FAEHIGKEIT, nicht ueber den Quellennamen.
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
                        // F-M510 (Messung 15.11.2026, erster Film-Lauf): die Zeile nannte den
                        // Gewinner, aber nicht, WOHER er kam — bei zwei gefragten Quellen ist
                        // „wer hat gewonnen" genau die Frage, die ein Trockenlauf beantworten
                        // soll. Die Herkunft steht als erstes Feld der Klammer, damit die
                        // uebrigen Felder (score, hi) an ihrem Platz bleiben.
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

                // F-M494, zweiter Teil (Operator-Anweisung 15.11.2026: „Vor Start des jeweiligen
                // Endpunkts pruefen ob er per Toggle freigeschaltet ist"): der Schalter der QUELLE
                // entscheidet ueber den Abruf, nicht die Liste, aus der der Kandidat stammt — die
                // Listen beider Quellen sind seit F-M494 gemischt, ein Kandidat kann also aus einer
                // Suche stammen, die lief, als der Schalter noch an war. Aus heisst UEBERSPRINGEN,
                // nicht abbrechen: die andere Quelle kann den Rest des Laufs tragen.
                if (!SourceAllowed(cand.Provider))
                {
                    LogUtil.PerItem(_config.LogMode, _logger,
                        "[Sub Scribe-D] {File} [{Lang}] — candidate from {Source} skipped: that source is switched off",
                        Path.GetFileName(mediaPath), lang, Api.Endpoints.Provenance.Name(cand.Provider));
                    continue;
                }

                // F-M548 (Operator-Anweisung 16.11.2026: „Ja auch rate limit nachdem eine datei geladen
                // wurde"): der Rhythmus haengt NICHT mehr vor dem Abruf, sondern nach dem Ablegen. Die
                // Pause vorher stand hier seit F-M26; sie kostete auch den Abruf, der dann scheiterte,
                // und sie lag vor der Anfrage statt dahinter. Verlegt an die beiden Stellen, an denen
                // eine Datei wirklich abgelegt wird (HI und Hauptspur).
                // Die 0,5-s-API-Pause zieht der PacingHandler nach jeder externen Antwort.
                _watchdog?.Heartbeat();

                // F-M592: auch der ABRUF der Datei ist eine Frage an EINE Quelle. Antwortet sie nicht,
                // ist das ihr Fehlschlag: der naechste Kandidat kommt dran, und die Quelle bleibt fuer
                // den Rest des Laufs draussen. Vorher flog dieser Timeout bis zum Lauf-Ende durch —
                // der Such-Teil war seit F-M591 abgesichert, der Abhol-Teil nicht.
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
                    // Ein echter Abbruch (Nutzer-Stop, Watchdog, Neustart) gilt fuer den ganzen Lauf.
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
                // F-M813: die Quelle, die den Abruf beantwortet hat — nicht die Vorgabe der Registry.
                // F-M960 (b): und nur, wenn der 429-Marker dieser Quelle gehört (Hauptsuche).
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
                    // F-M713 (Betreiberansage 22.11.2026: „Nur subdl fällt aus"): der 429 beendet
                    // NICHT den Lauf, sondern nimmt diese Quelle für den Rest des Laufs heraus. Der
                    // Eintrag bleibt fällig (nicht als gesucht verbucht), die nächsten Einträge laufen
                    // mit den übrigen Quellen weiter.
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

                // F-M988: EIN Zaehler am Abruf, nicht am Ablegen. Er sieht beides richtig:
                // den Cache (kein Abruf, kein Download) und das verworfene Gate-Ergebnis
                // (Abruf bezahlt, Bytes da, Untertitel im Behaelter mitgekommen).
                ZaehleAbruf(dl, cand, bytes, summary);

                // F-M1033: der Behälter kam, aber keine Folge daraus — gezählt ist er, und der
                // nächste Kandidat bekommt seine Chance. Kein Reject: der Abruf hat etwas geliefert.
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
                    // F-M844 (Betreiberansage 30.11.2026): ein Kandidat, den die Quelle nicht
                    // beantworten DURFTE (Kontingent aufgebraucht, Quelle pausiert), ist kein Reject.
                    // Getrennt gezaehlt, mit eigener Zeile, und ohne die Berichtswege der Rejects.
                    // F-M848 (Betreiberfrage 01.12.2026: „41 downloads rejected after being fetched?"):
                    // die Regel gilt fuer JEDEN Weg ohne Abruf, nicht nur fuer die Kontingent-Sperre.
                    // Gemessen im Lauf 03:52 auf prod: 24 „rejected after fetch", davon 23 mit dem Grund
                    // „no bytes (no request made)" — Route `source-off` (die Quelle war im Lauf schon
                    // draussen). Ein Reject setzt einen Abruf voraus; ohne Abruf ist es ein Skip.
                    if (dl.Skipped || dl.NoRequest)
                    {
                        // F-M844 (Betreiber-Korrektur 30.11.2026: „Kein eigener Zähler"): der Skip zaehlt
                        // in den vorhandenen Skip-Topf, nicht in einen eigenen.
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
                    // F-M882 (Betreiber-Anweisung 02.12.2026: „Dann bau so wie geplant"): Korrektur
                    // und Bannerbereinigung sitzen an EINER Stelle — am Eingang der Tore — und geben
                    // die bereinigten Bytes per `ref` an den Aufrufer zurück. Vorher bereinigte das
                    // Tor still (Ergebnis verworfen) und der Speicherweg ein zweites Mal; jetzt
                    // beurteilt das Tor genau die Bytes, die danach geschrieben werden.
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

                // F-M891: was das Tor an DIESER Datei gemessen hat, überlebt den Behälter-Ausgang.
                // Betreiber-Einwand 03.12.2026, wörtlich: „wenn die schwesterdatei gut ist, ist die
                // betroffene datei es doch nicht. das heilt es für uns, aber doch nicht für die source."
                // F-M462 sagt dasselbe; der Geschwisterweg weiter unten setzte es außer Kraft.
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

                        // F-M686: auch ein zweites Mitglied desselben Behälters wird über den Auftrag
                        // geholt — mit dem Adress-Griff, den die Suche am Kandidaten führt (F-M386).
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
                        // F-M882: die Bereinigung macht der Eingang der Tore (`QaGateFailure`, per
                        // `ref`) — hier stand vorher eine eigene Kopie derselben Zeile.
                        string? siblingFail = QaGateFailure(ref siblingBytes);
                        if (siblingFail != null)
                        {
                            // F-M891: auch dieses Mitglied ist eine kaputte DATEI — Befund sammeln,
                            // nicht überschreiben. Vorher blieb nur der letzte Grund übrig.
                            weitereBefunde.Add((sibling.Name, siblingFail));
                            gateFail = siblingFail;
                            continue;
                        }

                        LogUtil.PerItem(_config.LogMode, _logger,
                            "[Sub Scribe-D] {File} [{Lang}] — next file of the same archive accepted: {Sibling} (first refused: {First})",
                            Path.GetFileName(mediaPath), lang, sibling.Name, gateFail);
                        // F-M891: der Behälter ist für uns bedient — die kaputten Dateien sind es
                        // nicht. Jeder gemessene Befund geht jetzt als eigene Meldung raus, mit
                        // Mitgliedsnamen, damit der Empfänger weiß, welche Datei gemeint ist.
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
                    // F-M893: die Quelle gehört zur Kennung — sonst wird eine tvst- oder subsource-
                    // Nummer später als SubDL verbucht und über den falschen Meldeweg geschickt.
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
                // F-M912: die erste gesprochene Spur der Datei ist der Bezug — nicht die Spur in der
                // Sprache des Untertitels. Ein Untertitel in Englisch auf einer deutschen Tonspur ist
                // der Normalfall, und der Fit lief bisher gegen die englische Spur (falls vorhanden).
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
                        // F-M308, F-M913: „fitted" nennt die Herkunft — der Untertitel derselben
                        // Datei oder der Ton.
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

                // F-M882: hier stand die zweite Bereinigung (F-M877). Sie ist überflüssig: die Bytes
                // kommen bereits bereinigt und kanonisch aus der einen Stelle
                // (`PrepareFetchedBytes`), und der Tonabgleich ändert nur Zeiten, keine Bannerzeilen.
                // Der Hash beschreibt damit weiterhin genau die Datei, die auf die Platte geht.

                string contentHash = ContentHashRegistry.ComputeHash(content);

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
                        // F-M333 (operator order 08.10.2026: "Doppeldatei vernünftig nummerieren"): the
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
                                // F-M769: Herkunft und Kennung der Quelle aus einer Auskunft.
                                var herkunftOriginal = OriginOf(cand, _sources);
                                Registry.MarkAndFlush(() => Registry.MarkDownloaded(
                                    originalHash, mediaHash, lang, effectiveHi,
                                    fileName: Path.GetFileName(originalPath), path: originalPath,
                                    // F-M493 (Messung jf-test 15.11.2026: 5 von 24 behaltenen Originalen
                                    // standen ohne Herkunft im Store): das behaltene Original ist eine
                                    // eigene Zeile, also braucht SIE die Marke — sonst weiss ein spaeterer
                                    // Upload nicht, wohin die Datei gehoert (F-M487), und „kein Reup je
                                    // Quelle" (F-M489) sieht sie nicht.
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
                    // F-M670: die Kennung des Funds steht als `subdlDownloadId` an der Marke (Matrix
                    // `SourceId`) — der zweite Ort (`embeds.SubdlId`/`sidecars.SubdlId`) ist entfallen.
                    // F-M769: Herkunft und Kennung der Quelle aus einer Auskunft.
                    var herkunft = OriginOf(cand, _sources);
                    Registry.MarkAndFlush(() => Registry.MarkDownloaded(
                        contentHash, mediaHash, lang, effectiveHi,
                        Path.GetFileName(targetPath), targetPath,
                        // F-M486: die Herkunft wandert in den Store — Quelle und deren eigene Id.
                        // Ohne sie wüsste ein späterer Upload nicht, wohin dieser Fund gehört (F-M487).
                        // F-M493: benannt uebergeben, damit alle vier Schreibstellen gleich aussehen.
                        origin: herkunft.Origin,
                        originId: herkunft.OriginId,
                        // F-M488: und zusätzlich in das eigene Feld der Quelle und Richtung.
                        subdlDownloadId: herkunft.Subdl,
                        tvSubtitlesDownloadId: herkunft.Tvst,
                                        osDownloadId: herkunft.Os, ssDownloadId: herkunft.Ss,
                        moviesubtitlesDownloadId: herkunft.Msub));
                    _qaFails.RecordSuccess(item.Id.ToString(), lang); // A real save resets the QA counter

                    // F-M491 (operator order 15.11.2026: "ein gefundenes und die signifikanz erfüllendes
                    // (bei auto sync, sonst nur heruntergeladen) gibt als erfolgreich heruntergeladen"):
                    // mit Auto-Sync ist nur eine Fassung erfolgreich, die die Signifikanz bestanden hat.
                    // Eine behaltene Originalfassung ist heruntergeladen — die Datei liegt ja —, aber
                    // nicht erfolgreich; das Paar bleibt damit offen (F-M452). Ist Auto-Sync aus, gibt es
                    // keinen Fit und damit keinen Unterschied: jeder Abruf zählt.
                    // F-M759: ein Zip ist ein Season pack. Kommen die Bytes aus einem Archiv, zaehlt die
                    // erste bediente Folge EINEN Season pack, und die weiteren Folgen aus demselben
                    // Archiv zaehlen gar nichts mehr — weder als Pack noch als Untertitel.
                    // F-M832 (gemessen 30.11.2026): die Signifikanz entscheidet, WIE ein Fund zählt — nicht,
                    // OB er zählt. Vorher fiel ein Behälter, dessen einzige bediente Folge gespeichert
                    // wurde, aber den Tonabgleich nicht bestand, in GAR KEINEN Zähler (der Pack-Zähler
                    // verlangt Erfolg, und der Zweig darunter war für Behälter nicht erreichbar): die
                    // Datei lag auf der Platte, und die Bilanz sagte „0 saved". Jetzt zählt jeder
                    // gespeicherte Fund genau einmal — ohne Signifikanz in seinen eigenen Topf, mit
                    // Signifikanz als Staffelpack (einmal je Archiv, F-M759) oder als Untertitel.
                    bool erfolg = !_config.QaDownloadAutoSync || alignedForNaming;
                    if (!erfolg)
                    {
                        summary.DownloadedWithoutSignificance++;
                    }
                    // F-M988: der Abruf wurde oben gezaehlt (ZaehleAbruf) — hier wird nichts mehr
                    // gezaehlt. Sonst zaehlte ein geholzter und abgelegter Kandidat zweimal, und
                    // das Ablegen hinge wieder am Erfolg.

                    // F-M594: derselbe Griff wie bei der HI-Fassung — der Takt ist der Slot vor dem
                    // naechsten Abruf, nicht eine Pause nach dem Ablegen.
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
                        // F-M551 (Operator-Frage 16.11.2026: „Und Download wird im log jetzt auch die
                        // Quelle angezeigt?"): nein, stand sie nicht — die Zeile nannte Release, SubDL-Name,
                        // Autor und Ids, aber nicht die Quelle, aus der die Datei kam. Jetzt steht sie
                        // direkt hinter SAVED, wie beim Upload.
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
                    // F-M494 (Messung 15.11.2026): ein Ablehnungswort stammt von EINER Quelle und sagt
                    // nichts ueber die andere. Bei tvsubtitles-first lieferten 27 Folgen je genau einen
                    // tvst-Treffer, und der Abbruch nach dessen Fit beendete die Suche fuer die
                    // Sprache, bevor SubDL ueberhaupt gefragt war: 6 signifikant, 19 als Original
                    // behalten, 1 verworfen — keine SubDL-Zeile im Log. Solange unter den noch nicht
                    // versuchten Kandidaten (`ranked.Skip(attempts)`) einer von der ANDEREN Quelle
                    // steht, laeuft die Suche deshalb fuer diese Quelle weiter: der Abbruch wird
                    // zurueckgenommen und der Ablehnungszaehler, auf dem er beruhte, auf 0 gesetzt —
                    // so bekommt der zweite Endpunkt seinen eigenen Versuch. Erst wenn keine andere
                    // Quelle mehr uebrig ist, endet der Lauf wie bisher.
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
        // F-M510 (Befund 15.11.2026, erster Film-Lauf auf jf-test — NICHT geaendert, Entscheidung offen):
        // die Zeile heisst „closed by the QA budget", aber `closedLangs` hat genau ZWEI Quellen — den
        // Ausstieg „not available" oben und den Zweig `if (savedAny)` darunter. Im Trockenlauf setzt der
        // Trockenlauf-Zweig `savedAny = true` (F-M22, „would have saved") und laeuft damit in denselben
        // Zweig: die Sprache gilt als geschlossen, obwohl NICHTS geladen und kein QA-Tor befragt wurde.
        // Gemessen im Lauf 22:12: Store ohne eine einzige `rejected_candidates`-Zeile fuer den Film,
        // Laufbilanz „1 would have saved … 0 lang not available" — und trotzdem diese Zeile mit „1".
        // Wer hier „QA budget" liest, sucht einen QA-Fehlerzaehler, den es nicht gibt. Was die Zeile
        // meint, ist „diese Sprache ist fuer diesen Lauf erledigt" (would-save, gespeichert oder nicht
        // verfuegbar); der Grund steht in der Zeile eine Ebene hoeher.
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

        // F-M937: das Jahr gehört in den Suchbegriff. Ohne es fragt der Lauf nur den Namen, und ein
        // Name wie "Matrix" liefert der Seite zehn fremde Titel (gemessen 09.12.2026: die Suche
        // antwortete mit "matrix-runs-on-windows-xp", "matrix-dezionized", "the-matrix-1999" — die
        // richtige Seite fehlte in den ersten drei). Mit Jahr nennt sie "the-matrix" an zweiter Stelle.
        int? suchJahr = (item as Movie)?.ProductionYear;

        // F-M497 (Operator-Anweisung 15.11.2026: „Wenn subdl nich konfiguriert -> skip subdl
        // download"): ohne API-Schluessel gibt es keine Suche der Hauptsuche. Sie faellt aus der Kette,
        // statt den Lauf mit einem 403 auf ihrem ersten Aufruf zu beenden (das war der alte Reflex: der
        // Schluessel fehlte, also starb der ganze Lauf). Die andere Quelle laeuft weiter; die Zeile
        // nennt den Grund genau einmal pro Datei.
        // F-M769: „liegt vor, was diese Quelle braucht" ist eine Fähigkeit der Hauptsuche, kein
        // Konfigurationsfeld mit ihrem Namen.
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
            // F-M686: die Suche geht an die QUELLE — als Auftrag der Engine, mit allem, was dieser Lauf
            // über den Titel weiß. Was hier bleibt, ist die Sprache dieser Zeile: welche Seiten des
            // Pools gefragt werden (hi=0 hier, hi=1 unten), ist eine Aussage des Laufs.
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

            // F-M529: Treffer, deren Feldgestalt SubDLs eigene Doku nicht erlaubt (z. B. framerate
            // als Kommazahl 23.98), sind im Client schon verworfen worden. Der Zaehler geht in die
            // Schlusszeile des Laufs, damit die Zahl sichtbar ist, ohne dass jemand ins Debug-Log muss.
            summary.Reject("format-api", _api.LastRejectedByFormat, fetched: false); // F-M939 / F-M958

            // F-M531: die vorbereiteten Meldungen abgeben — nur wenn der Schalter steht (derselbe wie
            // fuer defekte Untertitel, F-M450) und nur mit Melde-Id. Ein Fehlschlag aendert am Lauf
            // nichts: die Meldung ist Beiwerk, der Untertitel ist ohnehin verworfen.
            //
            // F-M687: die Meldung ist ein AUFTRAG an die Engine (ReportAsync). BUCHHALTUNG (bleibt): die
            // vorgemerkten Ids stammen aus der Warteschlange des Suchwegs selbst (`TakeFormatReports`
            // des Clients) — die Quelle ist damit die des Suchwegs, und der Schlüssel sagt, welche
            // Engine das ist. Kein Namensvergleich, sondern eine Aussage über die Herkunft der Nummer.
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
                    // F-M687: „beschäftigt" (429) ist KEIN Urteil — die Zeile bleibt offen und der
                    // nächste Lauf meldet erneut, genau wie vorher.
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
    /// F-M471 (operator order 12.11.2026: "Archiv immer als ganzes. In den cache, dann entpacken.
    /// Wege auf v2 harmonisieren"): ONE way to the bytes. The archive is fetched whole, it lands in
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
    /// <param name="handle">F-M808: der Griff, den die Suche ausgegeben hat. Ist er gesetzt, wird ER
    /// dem Abruf gegeben; nur ohne Griff wird die Kennung in die Altform <c>n:</c> gekleidet, die die
    /// Legacy-Clients fuehren.</param>
    /// <returns>What the fetch produced, with its own outcome.</returns>
    private async Task<DownloadOutcome> FetchArchiveAsync(string? nId, CancellationToken ct, int season, int episode, string? member, string? handle = null)
    {
        if (string.IsNullOrEmpty(nId))
        {
            // F-M471 (measured 12.11.2026): 121 hits over 13 searches — old films from 1942, 1954,
            // 1964 among them — and every single one carried a subtitlePage. The entry id is not a
            // "usually present" field, so the second address (the entry's own url) was a fallback
            // without a single measured case. It is gone: an entry without an id is skipped and SAID
            // SO, instead of being fetched over a shape nobody has ever verified.
            _logger.LogWarning(
                "[Sub Scribe-D] entry without an id (no subtitlePage) — cannot fetch S{Season}E{Episode}: {Member}",
                season, episode, member ?? "—");
            return DownloadOutcome.None("no-entry-id");
        }

        // F-M686: der Abruf geht an die QUELLE — als Auftrag der Engine, mit Griff, Staffel, Folge und
        // (bei Behältern) dem gewählten Mitglied. Der Archiv-Cache, den die Engine dafür benutzt, ist
        // DERSELBE, den dieser Lauf konfiguriert und trimmt (F-M370/F-M665): er wird nicht doppelt
        // gepflegt, sondern durchgereicht.
        Sources.ISourceEngine? engine = _sources.ByKey(Api.Endpoints.Provenance.Name(MainSearchSource));
        if (engine is null)
        {
            return DownloadOutcome.None("no-source-engine");
        }

        // F-M808: der Griff der Suche schlaegt die gebaute Altform. Die Form <c>n:</c> ist SubDLs
        // Griff-Sprache; jede andere Quelle haette hier ihre eigene Kennung als Datei-Kennung bekommen.
        string griff = string.IsNullOrEmpty(handle) ? "n:" + nId : handle;
        Sources.SourceFetchAnswer answer = await engine.FetchAsync(
            new Sources.SourceFetchRequest(griff, episode, member) { Season = season },
            ct).ConfigureAwait(false);

        // F-M821 (Betreiber-Anweisung 30.11.2026: „Den 406 dann bitte ins recovery fire delegieren"):
        // eine Bremse DIESER Quelle ist dieselbe Lage wie eine 429 der ersten — sie wird ausgesessen und
        // das Feuer auf die Frist der Antwort gestellt. Vorher setzte nur der SubDL-Client die Marke, ein
        // 406 der vierten Quelle blieb folgenlos beim Kandidaten liegen.
        answer = await DelegateSourceRateLimitAsync(answer, engine, griff, episode, member, season, ct)
            .ConfigureAwait(false);

        return OutcomeOf(answer, Api.Endpoints.Provenance.Name(MainSearchSource));
    }

    /// <summary>
    /// F-M663: EIN Treffer einer Zusatzquelle wird bei SEINEM Endpunkt geholt und als
    /// <see cref="DownloadOutcome"/> zurueckgegeben — dieselbe Form, die der HI-Durchlauf von
    /// <see cref="FetchArchiveAsync"/> kennt. Der Takt-Anker (F-M594) wird gesetzt, wenn Bytes kamen.
    /// </summary>
    /// <param name="hit">Der Kandidat, dessen Quelle gefragt wird.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Das Ergebnis des Abrufs; Status 0, wenn kein Endpunkt verdrahtet ist.</returns>
    private async Task<DownloadOutcome> FetchForeignHitAsync(SubtitleCandidate hit, CancellationToken ct)
    {
        var endpoint = EndpointFor(hit.Provider);
        if (endpoint is null)
        {
            return DownloadOutcome.None("no-source-endpoint");
        }

        // F-M686: der Abruf geht an die Engine DIESER Quelle — mit dem Griff, den ihre Suche ausgegeben
        // hat. Der Takt-Anker (F-M594) sitzt unverändert hier und nicht in der Quelle.
        Sources.ISourceEngine? engine = _sources.ByKey(Api.Endpoints.Provenance.Name(hit.Provider));
        if (engine is null)
        {
            return DownloadOutcome.None("no-source-engine");
        }

        // F-M808: derselbe Grundsatz wie beim Nebenquellen-Abruf — der Griff der Suche, nicht die Adresse.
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

        // F-M594: Anker setzen, sobald wirklich Bytes geholt wurden. Ein Kandidat ohne Antwort
        // (Timeout, leere Antwort, Quota) kostet den Takt nicht.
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
    /// F-M485/F-M504: fragt EINE Zusatzquelle nach dieser Sprache und gibt ihre Treffer als Kandidaten
    /// zurück — mit dem Anbieter, der sie geliefert hat, damit der Abruf weiß, wen er fragen muss. Leer,
    /// wenn es für diese Quelle keinen Endpunkt gibt, sie für dieses Medium nicht zuständig ist oder sie
    /// nichts hat.
    /// <para>
    /// Die Quelle ist ein PARAMETER (F-M504, „dritte bis n quelle"): die Methode kennt keine zweite
    /// Quelle und keinen Namen — sie holt den Endpunkt des Anbieters aus dem Katalog und bildet die
    /// Antwort auf den neutralen Kandidaten ab.
    /// </para>
    /// <para>
    /// F-M507: WAS die Quelle zum Suchen braucht, unterscheidet sich und steht deshalb hier, EINMAL:
    /// tvsubtitles.net sucht über Serienname, Staffel und Folge (ohne Staffel/Folge gibt es dort nichts
    /// zu suchen), moviesubtitles.org über Film-Titel und Jahr und kennt beides nicht. Die Medienart ist
    /// vorher schon entschieden (<see cref="Sources.SourceCapabilities.Serves"/>) — was hier steht, ist
    /// die zweite Frage: hat diese Quelle für DIESE Medienart überhaupt eine Suchform?
    /// </para>
    /// </summary>
    /// <param name="engine">Die Zusatzquelle, die gefragt wird.</param>
    /// <param name="title">Serien- bzw. Filmname (Quellen ohne Id-Index suchen daraus).</param>
    /// <param name="isSeries">Falsch bei Filmen — dann gibt es keine Staffel und keine Folge.</param>
    /// <param name="season">Staffel.</param>
    /// <param name="episode">Folge.</param>
    /// <param name="lang">Zielsprache.</param>
    /// <param name="tmdbId">TMDb-Id des Mediums, für den Film-Datensatz der dritten Quelle.</param>
    /// <param name="mediaPath">Pfad des Mediums (nur für die Logzeile).</param>
    /// <param name="mediaHash">Medium (OSHash), unter dem die Filmnummer gespeichert wird; null = unbekannt.</param>
    /// <param name="hiZiel">
    /// F-M663: der Korb für die HI-Treffer DIESER Quelle. Die Methode gibt nur die regulaere Seite
    /// zurück; was das Ohr-Bild (bzw. <c>.HI.</c> im ZIP-Namen) trägt, landet hier — getrennt, damit
    /// keine Seite die andere fuellen kann.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die Treffer dieser Quelle; leer, wenn sie nichts hat.</returns>
    private async Task<List<SubtitleCandidate>> ForeignCandidatesAsync(
        Sources.ISourceEngine engine,
        string title,
        string? imdbId,
        bool isSeries,
        int season,
        int episode,
        string lang,
        string? tmdbId,
        string? mediaPath,
        string? mediaHash,
        List<SubtitleCandidate> hiZiel,
        bool variante,
        CancellationToken ct)
    {
        var leer = new List<SubtitleCandidate>();
        Sources.SourceCapabilities caps = engine.Capabilities;
        Configuration.SubtitleProvider quelle = Api.Endpoints.Provenance.Provider(caps.Key) ?? default;
        var endpoint = EndpointFor(caps.Key);
        if (endpoint is null || string.IsNullOrWhiteSpace(title))
        {
            return leer;
        }

        // F-M497/F-M507: auch eine Zusatzquelle tritt nicht an, wenn ihr das fehlt, was ihr Weg braucht.
        // Fuer tvst und msub ist die Antwort immer wahr (keine Zugangsdaten) — die Tuer steht trotzdem
        // hier, damit die naechste Quelle mit Schluessel nicht an ihr vorbeilaeuft.
        if (!caps.ReadyForDownload)
        {
            LogUtil.PerItem(_config.LogMode, _logger,
                "[{Source}-D] {File} [{Lang}] — skipped — not configured",
                caps.Short, Path.GetFileName(mediaPath ?? title), lang);
            return leer;
        }

        // F-M507: die Medienart ist die erste Tuer — gefragt wird die Fähigkeit der Quelle
        // (F-M769: <see cref="Sources.SourceCapabilities.Serves"/>), nicht ihr Name. Sie steht hier ein
        // zweites Mal, weil diese Methode auch aus einem spaeteren Umbau heraus aufgerufen werden
        // koennte — der Aufrufer hat sie ueber DownloadQueryOrder schon gefiltert.
        if (!caps.Serves(isSeries))
        {
            return leer;
        }

        // Die Suchform der Quelle: Serien brauchen Name + Staffel + Folge (tvst hat keinen Id-Index),
        // Filme brauchen Titel + Jahr und haben beides nicht.
        if (isSeries && (season <= 0 || episode <= 0))
        {
            return leer;
        }

        // F-M686: was die Film-Adresse aus dem Bestand braucht (TMDb-Titel, TMDb-Jahr, die Nummer des
        // Films). Für die Serien-Adresse bleiben sie leer — dort sucht der Name mit Staffel und Folge.
        string? filmName = null;
        int? filmYear = null;
        string? filmNummer = null;

        if (caps.NeedsFilmRecord)
        {
            // F-M591: der Filmweg fragt TMDb und dann die Filmnummer der Seite — beides VOR dem
            // eigentlichen Suchversuch. Genau hier lief der Lauf am 17.11.2026 in den Timeout und
            // starb. Ein Timeout ist der Ausfall DIESER Quelle: eine Zeile, leere Antwort, der Lauf
            // laeuft mit den anderen Quellen weiter.
            try
            {
            // F-M507: Titel und Jahr kommen aus TMDb („Was was ist, Auflösung per tmdb"), nicht aus dem
            // Dateinamen. Die Nummer, unter der die Seite den Film führt, kommt aus dem Store, wenn sie
            // dort schon steht — sonst wird sie jetzt gesucht und abgelegt (MsubMovieResolver).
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
                // Filme ohne Jahr oder ohne Treffer: EINE Zeile, kein Fehler, keine Ausnahme.
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[moviesubtitles] {File} [{Lang}] — skipped: no film id ({Status}) (F-M507)",
                    Path.GetFileName(mediaPath ?? title), lang, film.Status);
                return leer;
            }

            // F-M686: die Nummer, die der Bestand für dieses Medium führt (F-M507), geht als Teil der
            // Anfrage an die Engine — sie muss den Store dafür nicht kennen.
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
        // F-M686: die Anfrage an DIESE Quelle — alles, was der Lauf über den Titel weiß, die eine
        // gewünschte Sprache und der Medienweg. Für die Film-Adresse sind Titel und Jahr die des
        // TMDb-Datensatzes (F-M507) und die Nummer die aus dem Bestand; die Serien-Adresse braucht
        // Name, Staffel und Folge.
        var abfrage = SearchRequestFor(
            imdbId: imdbId,
            tmdbId: tmdbId,
            name: filmName ?? title,
            isSeries: isSeries,
            season: season,
            episode: episode,
            languages: new[] { lang },
            // F-M873: im Varianten-Durchgang fragt der Lauf den HI-Pool der Quelle — dieselbe Sprache,
            // andere Seite. Im regulaeren Durchgang bleibt es bei `null` (die Quelle entscheidet, was
            // sie als HI erkennt und in den Korb legt).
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

            // F-M533: hat die tvst-Naht Eintraege wegen einer falschen Feldangabe verworfen, gehoert
            // die Zahl in dieselbe Schlusszeile wie bei SubDL (F-M529). Seit F-M686 liegt die Suche
            // hinter der Engine; der Zaehler steht am gemeinsamen Client (F-M686), den dieser Lauf
            // ohnehin haelt. Diese Methode fuehrt keine Zusammenfassung, deshalb sammelt das Feld und
            // die Schlusszeile addiert.
            // F-M769: die Zahl der verworfenen Einträge kommt aus der Selbstauskunft der Quelle. Führt
            // sie keine, gibt es nichts zu zählen.
            if (caps.Diagnostics is { } auskunft)
            {
                _tvstFormatRejected += auskunft.FormatRejected;
            }

            // F-M663: ist die Staffel-ZIP (Stufe 1) ausgefallen — keine ZIP, kaputte ZIP, Timeout —,
            // nennt EINE Zeile den Grund. Der Einzelweg der Folgenseite laeuft dann (oder ist gelaufen);
            // Stufe 1 blockiert ihn nicht.
            if (isSeries
                && caps.Diagnostics?.ContainerError is { Length: > 0 } packGrund)
            {
                LogUtil.PerItem(_config.LogMode, _logger,
                    "[Sub Scribe-D] {File} [{Lang}] — Staffel-ZIP von tvsubtitles nicht nutzbar ({Reason}); der Einzelweg der Folgenseite traegt diese Sprache (F-M663)",
                    Path.GetFileName(mediaPath ?? title), lang, packGrund);
            }

            // F-M523: die Nummer, die die Suche gerade aufgelöst hat, geht in den Store — der
            // Download schrieb sie bisher nie, deshalb holte jeder Lauf die Liste erneut. Derselbe
            // Weg wie die Filmnummer (F-M517): Hash zuerst, Pfad als zweite Adresse, bei Mehrdeutigkeit
            // gar nichts. Ein Probelauf schreibt nichts (F-M22), und eine schon gespeicherte Nummer
            // bleibt unangetastet — sie wurde geprüft, als sie geschrieben wurde.
            // F-M769: WELCHE Nummer und in WELCHES Feld, sagt die Selbstauskunft der Quelle. Der Ablauf
            // kennt weder die Seriennummer von tvsubtitles noch den Namen ihres Bestandsfeldes.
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

            // F-M663/F-M664: die Antwort wird an EINER Stelle in die zwei Seiten geteilt — die regulaere
            // geht zurueck, die HI-Treffer in den Korb DIESER Engine. Fuer tvst heisst das: der Endpunkt
            // hat die Staffel-ZIP (Stufe 1) und den Einzeleintrag der Folgenseite (Stufe 2) schon
            // abgearbeitet und seine HI-Treffer HINTER beide gelegt (Stufe 3) — hier wird diese fertige
            // Reihenfolge nur noch gelesen. Der Korb gehoert zur Quelle des Aufrufs, nicht zu einer
            // anderen Engine und nicht zum SubDL-Pool.
            var (regulaer, hi) = SplitByHearingImpaired(
                hits, quelle, lang, isSeries ? season : 0, isSeries ? episode : 0);
            if (variante)
            {
                // F-M873: in diesem Durchgang wurde der HI-Pool gefragt — jede Antwort ist ein
                // Varianten-Kandidat, auch wenn die Quelle ihn nicht selbst als solchen kennzeichnet.
                hiZiel.AddRange(regulaer);
                hiZiel.AddRange(hi);
                return new List<SubtitleCandidate>();
            }

            hiZiel.AddRange(hi);
            return regulaer;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // F-M591: der HttpClient meldet seinen Timeout als TaskCanceledException — also als
            // OperationCanceledException. Das ist der Ausfall DIESER Quelle, kein Abbruch des Laufs.
            _logger.LogWarning(
                "[{Source}-D] search for {Title} [{Lang}] — no answer (client timeout) — the run keeps going with the other sources (F-M591).",
                Api.Endpoints.Provenance.Name(quelle), title, lang);
            _letzteFrageOhneAntwort = true;
            await MerkeNichtantwortAsync(caps.Key, ct).ConfigureAwait(false); // F-M941
            return leer;
        }
        catch (OperationCanceledException)
        {
            // Ein echter Abbruch (Nutzer-Stop, Watchdog, Neustart) gilt fuer den ganzen Lauf.
            throw;
        }
        catch (Exception ex)
        {
            // Eine Zusatzquelle ist ein Zusatz, kein Muss: ein Fehler dort darf den Lauf nicht kippen.
            _logger.LogWarning("[{Source}-D] search failed for {Title} [{Lang}]: {Error}",
                Api.Endpoints.Provenance.Name(quelle), title, lang, ex.Message);
            return leer;
        }
    }

    /// <summary>
    /// F-M663: teilt die Antwort EINER Zusatzquelle in die zwei Seiten, die der Lauf getrennt fuehrt.
    /// <para>
    /// Die Regel ist eine Zeile und trotzdem die ganze Anforderung: ein Treffer mit HI-Marke geht auf
    /// die HI-Seite, jeder andere auf die regulaere — nie in beide, nie vertauscht. Sie steht als
    /// eigene, reine Funktion hier, damit sie ohne Lauf pruefbar ist; der Aufrufer bekommt die
    /// regulaere Liste zurueck und schuettet die HI-Liste in den HI-Pool.
    /// </para>
    /// <para>
    /// Gemessen an einer Serie S02 liegen beide Fassungen in EINER Staffel-ZIP (9 von 27 Eintraegen tragen
    /// <c>.HI.</c>): ohne diese Trennung waere die Verwechslung der Normalfall, nicht die Ausnahme.
    /// </para>
    /// </summary>
    /// <param name="hits">Die Treffer einer Quelle, in ihrer Reihenfolge.</param>
    /// <param name="provider">Die Quelle, die sie geliefert hat.</param>
    /// <param name="lang">Zielsprache (wird gross geschrieben, wie die SubDL-Schreibweise).</param>
    /// <param name="season">Staffel, 0 bei einem Film.</param>
    /// <param name="episode">Folge, 0 bei einem Film.</param>
    /// <returns>Die regulaeren Kandidaten und die HI-Kandidaten — getrennt, in Eingabereihenfolge.</returns>
    public static (List<SubtitleCandidate> Regular, List<SubtitleCandidate> HearingImpaired) SplitByHearingImpaired(
        IEnumerable<Api.Endpoints.SubtitleHit> hits,
        Configuration.SubtitleProvider provider,
        string lang,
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
                Language = (lang ?? string.Empty).ToUpperInvariant(),
                Url = h.Id,
                Handle = h.Id,

                // F-M507: ein Film hat keine Staffel und keine Folge — die Felder bleiben 0, damit weder
                // Pack-Rang noch Folgenfilter einen Film als Folge lesen.
                Season = season,
                Episode = episode,

                // F-M663: die Marke reist mit, damit die HI-Ablage (Name, hi=true im Store) sie traegt.
                HearingImpaired = h.HearingImpaired,

                // F-M760: die Zahl der Dateien im Behaelter reist ebenfalls mit — sonst zaehlte
                // dieselbe Lieferung auf diesem Weg als Untertitel statt als Season pack (F-M759).
                ContainerFileCount = h.ContainerFileCount,
            };

            (h.HearingImpaired ? hi : regulaer).Add(cand);
        }

        return (regulaer, hi);
    }

    /// <summary>
    /// F-M686: dieselbe Regel für die Kandidaten, die die ENGINE gemeldet hat — ein Kandidat mit
    /// HI-Marke geht auf die HI-Seite, jeder andere auf die regulaere. Die Entscheidung bleibt damit
    /// im Ablauf (sie ist übergeordnet, nicht Quellenwissen); sie steht nur ein zweites Mal hier, weil
    /// die Antwort seit F-M686 in unserer Form ankommt.
    /// </summary>
    /// <param name="hits">Die Kandidaten der Engine, in ihrer Reihenfolge.</param>
    /// <param name="quelle">Die Quelle, die sie geliefert hat.</param>
    /// <param name="lang">Zielsprache (wird gross geschrieben, wie die SubDL-Schreibweise).</param>
    /// <param name="season">Staffel, 0 bei einem Film.</param>
    /// <param name="episode">Folge, 0 bei einem Film.</param>
    /// <returns>Die regulaeren Kandidaten und die HI-Kandidaten — getrennt, in Eingabereihenfolge.</returns>
    public static (List<SubtitleCandidate> Regular, List<SubtitleCandidate> HearingImpaired) SplitByHearingImpaired(
        IEnumerable<Sources.SourceCandidate> hits,
        Configuration.SubtitleProvider quelle,
        string lang,
        int season,
        int episode)
    {
        var regulaer = new List<SubtitleCandidate>();
        var hi = new List<SubtitleCandidate>();
        foreach (Sources.SourceCandidate c in hits ?? Array.Empty<Sources.SourceCandidate>())
        {
            SubtitleCandidate cand = CandidateOf(c, quelle, lang, season, episode);
            (cand.HearingImpaired ? hi : regulaer).Add(cand);
        }

        return (regulaer, hi);
    }

    /// <summary>
    /// F-M664: die HI-Seite EINER Sprache — Engine fuer Engine, in der Reihenfolge, in der die Engines
    /// gefragt wurden.
    /// <para>
    /// Der Betreiber hat drei Dinge verlangt, und alle drei stehen hier: die ENGINES untereinander
    /// entscheidet die GUI-Reihenfolge (die Liste kommt aus <c>DownloadQueryOrder</c>); INNERHALB einer
    /// Engine ist die HI-Seite das Letzte, was sie beitraegt (der Endpunkt liefert ihre Treffer hinter
    /// beiden regulaeren Stufen); und keine Engine fuellt die Seite einer anderen — jeder Korb wird nur
    /// fuer sich gelesen, nie zusammengeschuettet.
    /// </para>
    /// <para>
    /// Reine Funktion, damit sie ohne Lauf pruefbar ist: die Reihenfolge der Ausgabe haengt allein an
    /// der uebergebenen Quellen-Reihenfolge und an den Koerben, die zu ihr passen. Ein Korb einer
    /// Quelle, die gar nicht gefragt wurde, steht nicht in der Ausgabe — gefragt wird, was die GUI
    /// sagt, nicht was zufaellig im Speicher liegt.
    /// </para>
    /// </summary>
    /// <param name="quellenReihenfolge">Die Engines in Frage-Reihenfolge (GUI, gefiltert).</param>
    /// <param name="hiProQuelle">Der HI-Korb je Engine.</param>
    /// <param name="lang">Zielsprache, in der Schreibweise der Kandidaten (Grossbuchstaben).</param>
    /// <returns>Die HI-Kandidaten dieser Sprache, zuerst gefragte Engine zuerst.</returns>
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
    /// F-M664/F-M769: dieselbe Frage mit Anbietern — für Aufrufer, die noch keine Engines halten (die
    /// Prüfungen). Sie ist nur eine Sicht auf die Fassung mit Schlüsseln.
    /// </summary>
    /// <param name="quellenReihenfolge">Die Quellen in Frage-Reihenfolge.</param>
    /// <param name="hiProQuelle">Der HI-Korb je Quelle.</param>
    /// <param name="lang">Zielsprache.</param>
    /// <returns>Die HI-Kandidaten dieser Sprache.</returns>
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

    /// <summary>F-M769: eine Quelle als Sicht für die Anbieter-Fassung von <see cref="HiPoolForLanguage"/>.</summary>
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
    /// F-M494 (Operator-Anweisung 15.11.2026: „Vor Start des jeweiligen Endpunkts pruefen ob er per
    /// Toggle freigeschaltet ist"): EIN Pruefpunkt fuer „darf diese Quelle jetzt abgerufen werden".
    ///
    /// Die Kandidatenliste ist die falsche Frage. Ein Kandidat kann aus einer Suche stammen, die lief,
    /// als der Schalter noch an war, und seit F-M494 tragen die Listen beider Quellen gemischt
    /// dieselben Eintraege. Wer den Abruf an der Liste entscheidet, holt also ueber einen Endpunkt, der
    /// abgeschaltet ist. Deshalb fragen ALLE Abrufstellen — der Hauptdurchlauf, die SDH-Variante und
    /// der Abruf selbst — diese eine Methode und lesen den Toggle nirgends sonst: sonst laeuft die
    /// Regel an drei Stellen auseinander, und die dritte Stelle vergisst man beim naechsten Umbau.
    /// </summary>
    /// <param name="provider">Die Quelle des Kandidaten, der abgerufen werden soll.</param>
    /// <returns>Wahr, wenn diese Quelle per Download-Schalter freigeschaltet ist.</returns>
    private bool SourceAllowed(Configuration.SubtitleProvider provider) => SourceAllowed(Api.Endpoints.Provenance.Name(provider));

    /// <summary>
    /// F-M960 (b) (Betreiber-Korrektur 10.12.2026: „Das ist aber ein Bug"): der 429-Marker des
    /// SubDL-Clients (<see cref="Api.ScribeApiClient.ServerRateLimited"/>) gehört der HAUPTSUCHE.
    /// Auf einen Kandidaten einer anderen Quelle angewandt, fragte er deren Kontingent, bekam
    /// „führt keins" und nahm sie für den Rest des Laufs aus dem Verkehr — gemessen am 10.12.2026
    /// fielen so subf2m, tvst und mst in 18 Sekunden, obwohl alle drei weiterlieferten (F-M813).
    /// </summary>
    /// <param name="provider">Der Anbieter des Kandidaten.</param>
    /// <returns>Wahr, wenn dieser Kandidat aus der Hauptsuche stammt.</returns>
    private bool IsMainSearchCandidate(Configuration.SubtitleProvider provider)
        => string.Equals(Api.Endpoints.Provenance.Name(provider), MainSearchKey, StringComparison.Ordinal);

    /// <summary>
    /// F-M769: derselbe Schalter mit dem Quellenschlüssel — die Form, die der Ablauf benutzt. Gefragt
    /// wird die ENGINE dieses Laufs (Capability <c>DownloadEnabled</c>), nicht ein Konfigurationsfeld je
    /// Quelle: die Quelle sagt selbst, ob sie darf, und der Alt-Wert ist in der Schalter-Tabelle
    /// (<see cref="Sources.SourceSwitches"/>) auf sie abgebildet.
    /// </summary>
    /// <param name="key">Der Quellenschlüssel.</param>
    /// <returns>Wahr, wenn diese Quelle in diesem Lauf herunterladen darf.</returns>
    private bool SourceAllowed(string key) => _sources.DownloadOn(key);

    /// <summary>
    /// F-M769: die Fähigkeiten der Quelle eines Kandidaten. Der Kandidat trägt seinen Anbieter als
    /// GESPEICHERTEN Wert (die Herkunft in der Datenbank); was daraus folgt — Abrufweg, Schalter,
    /// Herkunftsname —, sagt die Fähigkeit.
    /// </summary>
    /// <param name="provider">Der Anbieter des Kandidaten.</param>
    /// <returns>Die Fähigkeiten; eine leere, wenn diese Fassung die Quelle nicht baut.</returns>
    private Sources.SourceCapabilities CapsOf(Configuration.SubtitleProvider provider)
    {
        string key = Api.Endpoints.Provenance.Name(provider);
        return _sources.Capabilities(key)
            ?? Sources.SourceRegistry.Seat(key)
            ?? new Sources.SourceCapabilities();
    }

    /// <summary>
    /// F-M769: die fünf Angaben, die eine Ablage über ihre Herkunft braucht — der Name der Quelle und die
    /// Kennung, die sie zu diesem Fund genannt hat.
    /// </summary>
    /// <param name="Origin">Der Herkunftsname (der Schlüssel der Quelle).</param>
    /// <param name="OriginId">Die eigene Kennung des Funds.</param>
    /// <param name="Subdl">Die Kennung in der Spalte der Hauptsuche, sonst null.</param>
    /// <param name="Tvst">Die Kennung in der Spalte der Serien-Adresse, sonst null.</param>
    /// <param name="Msub">Die Kennung in der Spalte der Film-Adresse, sonst null.</param>
    private readonly record struct StoredOrigin(
        string Origin, string OriginId, string? Subdl, string? Tvst, string? Msub, string? Os, string? Ss = null);

    /// <summary>
    /// F-M769: die Herkunft einer Ablage aus den Fähigkeiten der Quelle.
    /// <para>
    /// Die letzte Weiche auf einen Quellennamen im Ablauf: der Bestand führt für die drei Alt-Quellen je
    /// eine eigene Kennungs-Spalte (<c>subdlDownloadId</c>, <c>tvSubtitlesDownloadId</c>,
    /// <c>moviesubtitlesDownloadId</c>). Das ist SCHEMA, nicht Entscheidung — sie fällt in Schritt B mit
    /// den Spalten. Alles davor (Name, eigene Kennung, ob es überhaupt eine gibt) kommt aus der Quelle.
    /// </para>
    /// </summary>
    /// <param name="cand">Der Kandidat.</param>
    /// <param name="sources">Die Registry dieses Laufs.</param>
    /// <returns>Die fünf Angaben.</returns>
    private static StoredOrigin OriginOf(SubtitleCandidate cand, Sources.SourceRegistry sources)
    {
        string key = Api.Endpoints.Provenance.Name(cand.Provider);
        Sources.SourceCapabilities caps = sources.Capabilities(key)
            ?? Sources.SourceRegistry.Seat(key)
            ?? new Sources.SourceCapabilities();
        string eigeneId = caps.OwnsArchiveFetch ? cand.SubdlId : cand.Url;

        return caps.Key switch
        {
            "tvsubtitles" => new StoredOrigin(caps.Key, eigeneId, null, eigeneId, null, null),
            "moviesubtitles" => new StoredOrigin(caps.Key, eigeneId, null, null, eigeneId, null),
            // F-M827: die vierte Quelle fuehrt ihre eigene Kennung wie die drei Altquellen.
            _ when string.Equals(caps.Key, Data.SourceStore.OpenSubtitles, StringComparison.Ordinal) =>
                new StoredOrigin(caps.Key, eigeneId, null, null, null, eigeneId),
            // F-M838: die fuenfte Quelle bekommt ihre Kennung in der Herkunft — ohne sie schreibt sie keine
            // Marke (WriteTrackMark steigt bei leerem Zeitpunkt, leerer Abruf- und Abgabe-Kennung aus).
            _ when string.Equals(caps.Key, Data.SourceStore.Subsource, StringComparison.Ordinal) =>
                new StoredOrigin(caps.Key, eigeneId, null, null, null, null, eigeneId),
            _ when caps.OwnsArchiveFetch => new StoredOrigin(caps.Key, eigeneId, eigeneId, null, null, null),
            _ => new StoredOrigin(caps.Key, eigeneId, null, null, null, null),
        };
    }

    /// <summary>
    /// F-M504: die Download-Quellen, die in DIESEM Lauf gefragt werden, in Frage-Reihenfolge — die
    /// konfigurierte Quelle zuerst, die uebrigen in Enum-Reihenfolge (<see cref="Api.Endpoints.SourceOrder"/>).
    /// <para>
    /// Die Schleife, die diese Liste abarbeitet, kennt keine Anzahl: JE QUELLE entscheidet
    /// <see cref="SourceAllowed"/>, und ein Anbieter ohne verdrahteten Endpunkt faellt hier heraus.
    /// Eine dritte Quelle braucht deshalb nur einen Enum-Eintrag und einen Endpunkt im Katalog.
    /// </para>
    /// <para>
    /// F-M507 (Nutzerauftrag 15.11.2026: „Nur das series halt nach tv show und movies nach
    /// moviesubtitels gehen."): die MEDIENART schneidet die Seite der anderen Art heraus
    /// (<see cref="Sources.SourceCapabilities.Serves"/>). Eine Serie fragt SubDL und tvsubtitles.net,
    /// ein Film SubDL und moviesubtitles.org — nie die jeweils andere Seite. Die Medienart kommt aus der
    /// TMDb-Aufloesung (<c>isSeries</c>), nicht aus einem Dateinamen und nicht aus einer Bibliothek.
    /// </para>
    /// </summary>
    /// <param name="isSeries">Wahr fuer eine Serie, falsch fuer einen Film (aus TMDb).</param>
    /// <returns>Die Quellen dieses Laufs, zuerst gefragte zuerst.</returns>
    private List<Sources.ISourceEngine> DownloadQueryOrder(bool isSeries) =>
        Api.Endpoints.SourceOrder.Engines(_sources, _config, isSeries, OnlySources)
            .Where(engine => engine.Capabilities.DownloadEnabled)
            .Where(engine => EndpointFor(engine.Capabilities.Key) is { Wired: true })
            .ToList();

    /// <summary>
    /// F-M829: die Quellenlage dieses Laufs als vergleichbare Liste — die eingeschalteten, verdrahteten
    /// Quellen BEIDER Medienarten, alphabetisch. Medienunabhängig mit Absicht: gestempelt wird über die
    /// Lage, nicht über die eine Frage eines Artikels, und ein Film fragt ohnehin andere Quellen als
    /// eine Serie. Sortiert, damit die Frage-Reihenfolge den Vergleich nicht verstellt.
    /// </summary>
    /// <returns>Die Quellenschlüssel, alphabetisch.</returns>
    private List<string> QuellenFingerabdruck()
        => DownloadQueryOrder(isSeries: true)
            .Concat(DownloadQueryOrder(isSeries: false))
            .Select(engine => engine.Capabilities.Key)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// F-M504: der Download-Endpunkt EINER Quelle aus dem Katalog — die einzige Stelle, an der ein
    /// Anbieter auf seinen Endpunkt abgebildet wird (Suche und Abruf fragen beide hier). Null, wenn es
    /// fuer diese Quelle keinen Endpunkt gibt.
    /// </summary>
    /// <param name="provider">Die Quelle.</param>
    /// <returns>Ihr Endpunkt, oder null.</returns>
    private Api.Endpoints.IDownloadEndpoint? EndpointFor(Configuration.SubtitleProvider provider) =>
        EndpointFor(Api.Endpoints.Provenance.Name(provider));

    /// <summary>F-M769: derselbe Endpunkt mit dem Quellenschlüssel — die Form, die der Ablauf benutzt.</summary>
    /// <param name="key">Der Quellenschlüssel.</param>
    /// <returns>Der Endpunkt, oder null.</returns>
    private Api.Endpoints.IDownloadEndpoint? EndpointFor(string key) =>
        _endpoints.AllDownloads.FirstOrDefault(
            endpoint => string.Equals(Api.Endpoints.Provenance.Name(endpoint.Provider), key, StringComparison.Ordinal));

    /// <summary>
    /// F-M504: der Rang einer Quelle in der Frage-Reihenfolge; 0 heisst „zuerst gefragt". Eine Quelle
    /// ohne Rang (nicht freigeschaltet) steht hinten — sie kann in der Rangfolge nur auftauchen, wenn
    /// ein Kandidat aus einer frueheren Konfiguration stammt.
    /// </summary>
    /// <param name="rang">Die Raenge der Quellen dieses Laufs.</param>
    /// <param name="provider">Die Quelle des Kandidaten.</param>
    /// <returns>Der Rang; <see cref="int.MaxValue"/> fuer unbekannte Quellen.</returns>
    private static int QuellenRang(IReadOnlyDictionary<string, int> rang, string key) =>
        rang.TryGetValue(key, out int index) ? index : int.MaxValue;

    /// <summary>
    /// F-M900: nach einer 429 in der Suche einmal nachsehen, ob das SUCH-Kontingent der Quelle leer ist,
    /// und daraus ein Feuer stellen. Derselbe Weg wie beim Tageslimit: der Termin kommt von der Quelle,
    /// die Zugabe von 30..300 Minuten (F-M874) beziehungsweise aus dem Fenster der Quelle (F-M898).
    /// </summary>
    /// <param name="key">Der Schlüssel der Quelle.</param>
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

        // F-M926 (Betreiber-Befund 06.12.2026: „Das recovery fire berücksichtigt das aber anscheinend
        // nicht", nach Messung: subsource meldete um 17:27:08 „Daily request limit reached" in der SUCHE,
        // die Such-Richtung stand aber auf „hour, 731/1800, Available" — die Wache stieg hier aus, BEVOR
        // gevotet wurde, und die Tagesfrist (0/7200, reset 07.12. 08:09 UTC) hat nur der Anzeige-Baustein
        // gelesen, der nicht abstimmt. Im Tages-Topf lag deshalb nur OpenSubtitles, das Feuer stand auf
        // 01:55 local — sieben Stunden vor dem, was subsource wirklich braucht. F-M902 will die Maximum-
        // Abstimmung aus vier Tageslimits; die fünfte Quelle fehlte darin, sobald nur die Suche anschlug.
        // Deshalb: ist die gefragte Richtung NICHT erschöpft, nennt die Quelle das TAGESfenster — einmal
        // nachlesen und mitstimmen lassen. Kein neuer Topf, keine zweite Regel.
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
            // F-M927: die Quelle hat NICHT erklärt, dass ihr Kontingent aufgebraucht ist — damit ist das
            // für den Lauf kein Ausfall, sondern ein Fehlversuch (Strich), und es wird kein Feuer gesetzt.
            return false;
        }

        // F-M902 (Betreiberanweisung 04.12.2026: „Für stundenlimit subsource ein eigenes recovery fire
        // einführen. Zeitpunkt übernächste ganze stunde plus 5 min plus 35 min"): das FENSTER der
        // Auskunft entscheidet den Topf. „hour" bekommt sein eigenes Feuer (übernächste volle Stunde
        // plus 5..35 min, pauschal), alles andere geht in die Tages-Abstimmung — dort wird das Maximum
        // der gemeldeten Fristen ohne Jitter gevotet und erst darauf EIN Wurf von 30..240 Minuten gelegt.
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
    /// F-M686: fragt EINE Quelle — und sagt mit <c>null</c>, dass sie nicht durchkam (429, 403, 5xx,
    /// Timeout des Clients). Genau diese Unterscheidung braucht der Lauf: „keine Kandidaten" ist ein
    /// Ergebnis, „keine Antwort" ist ein Grund, den Vorgang zu beenden (F-M48).
    /// <para>
    /// Die Anfrage geht an die Engine dieser Quelle; ihr Name steht hier nur, um sie in der Registry
    /// zu finden. Sortiert, gefiltert und beurteilt wird danach im Ablauf — Sprache, HI und Rang sind
    /// seine Aussagen, nicht die der Quelle.
    /// </para>
    /// </summary>
    /// <param name="quelle">Die Quelle, die gefragt wird.</param>
    /// <param name="request">Was sie hören soll.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die Antwort; null, wenn die Quelle nicht geantwortet hat.</returns>
    private async Task<Sources.SourceSearchAnswer?> SourceSearchAsync(
        Configuration.SubtitleProvider quelle,
        Sources.SourceSearchRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        Sources.ISourceEngine? engine = _sources.ByKey(Api.Endpoints.Provenance.Name(quelle));
        if (engine is null)
        {
            // Keine Engine, keine Frage: der Vorgang fährt mit den anderen Quellen fort.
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

        // F-M686: „nicht durchgekommen" bleibt „nicht durchgekommen". Ein Fehler, der die ganze Quelle
        // betrifft (Bremse, Zugang, Netz), endet wie bisher in der Antwort „keine Suchantwort"; ein
        // Ergebnis ohne Treffer ist eine leere Liste.
        // F-M829 (Betreiber-Korrektur 30.11.2026: „Ist doch kein technisches Versagen."): eine Quelle, die
        // NICHT geantwortet hat (Bremse, abgelehnter Schluessel, Netz), ist fuer diesen Lauf keine suchbare
        // Quelle mehr — und ihre Nicht-Antwort ist kein Treffer von null.
        if (answer.Fault is { } grund
            && grund.Kind is Sources.SourceFault.RateLimited or Sources.SourceFault.AuthFailed)
        {
            string bremsName = Api.Endpoints.Provenance.Name(quelle);
            LogUtil.PerItem(_config.LogMode, _logger,
                "[Sub Scribe-D] {Source} search did not come through ({Reason}) — {File}",
                bremsName, grund.Reason ?? grund.Kind.ToString(), Path.GetFileName(request.Name));

            // F-M900 (Betreiberanweisung 04.12.2026: „Auch wenn api requests von subdl aufgebraucht sind
            // bitte ein Recovery fire triggern. Mit dem Zeitpunkt den subdl meldet plus 30 min plus 300
            // min. Analog subdl tageslimit aufgebraucht"): eine 429 in der SUCHE blieb bis hierher ohne
            // Feuer — die Quelle fiel still aus dem Lauf, und der nächste Anker holte sie irgendwann. Jetzt
            // wird EINMAL je Lauf und Quelle die Such-Richtung gefragt; meldet sie „aufgebraucht" mit
            // einem Termin, wird daraus ein Feuer — genau wie beim Tageslimit: Termin der Quelle plus
            // 30..300 Minuten (F-M874), bei subsource.net je Fenster (F-M898).
            bool kontingentBestaetigt = false;
            if (grund.Kind is Sources.SourceFault.RateLimited && _suchKontingentGelesen.Add(bremsName))
            {
                kontingentBestaetigt = await BewacheSuchKontingentAsync(bremsName, ct).ConfigureAwait(false);
            }

            _letzteFrageOhneAntwort = true;
            // F-M927 (Betreiber-Anweisung 06.12.2026: „Ok. 3 strikes"): sofort aus dem Lauf nimmt nur ein
            // abgelehnter Schlüssel oder ein BESTÄTIGT aufgebrauchtes Kontingent. Ein 429, dessen Auskunft
            // „noch frei" sagt (gemessen bei subsource: „hour 731 of 1800 left"), ist ein Fehlversuch wie
            // jeder andere und kostet einen von drei Streichen.
            MerkeQuelleTot(bremsName, sofort: grund.Kind is Sources.SourceFault.AuthFailed || kontingentBestaetigt);
            return null;
        }

        // F-M871 (Betreiberanweisung 01.12.2026: „Wie reagiert mst denn generell auf not found, error, not
        // available. Dementsprechend den Status anpassen"): ein SERVER-FEHLER ist keine stumme Quelle. Eine
        // 5xx ist eine Antwort — die Seite steht, sie konnte nur dieses eine Mal nicht liefern. Bisher nahm
        // sie dieselbe Regel wie die Stille und fiel fuer den ganzen Lauf aus; gemessen am 01.12.2026 warf ein
        // einziger HTTP 500 von moviesubtitles.org die Quelle fuer die restlichen 1.493 Titel des Laufs weg.
        // Jetzt kostet ein Fehler einen von drei Streichen; erst der dritte nimmt die Quelle aus dem Lauf.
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
                // F-M890 (Operator-Anweisung 03.12.2026): der dritte Strich nimmt die Quelle nicht aus
                // dem Lauf, sondern stellt sie für JobSpacingMinutes zur Seite. Danach wird sie wieder
                // gefragt — klappt es nicht, beginnt die Leiter von vorn (Strike 1, 2, 3, Pause).
                MerkeZwangspause(name);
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
    /// F-M686: die Suchanfrage an EINE Quelle — alles, was dieser Ablauf über den Titel weiß, in
    /// unserem Wortschatz. Die Reihenfolge der QUELLEN bleibt Sache der Konfiguration
    /// (<see cref="DownloadQueryOrder"/>); hier steht nur, was DIESE Quelle zu hören bekommt.
    /// </summary>
    /// <param name="imdbId">Die IMDb-Kennung, wenn bekannt.</param>
    /// <param name="tmdbId">Die TMDb-Nummer, wenn bekannt.</param>
    /// <param name="name">Der Name des Titels, wie die Quelle ihn sucht.</param>
    /// <param name="isSeries">Wahr für eine Serie, falsch für einen Film.</param>
    /// <param name="season">Die Staffel (0 = keine).</param>
    /// <param name="episode">Die Folge (0 = keine).</param>
    /// <param name="languages">Die gewünschten Sprachen, in der Reihenfolge des Laufs.</param>
    /// <param name="hearingImpaired">Wahr = nur HI, falsch = nur normal, null = egal.</param>
    /// <param name="wantsPack">Sucht der Lauf einen Behälter?</param>
    /// <param name="earlyStop">Die Suchbreite (F-M95), 0 wenn sie nicht gilt.</param>
    /// <param name="year">Das Jahr, wenn bekannt.</param>
    /// <param name="mediaNumber">F-M507: die Nummer, die das Medium bei dieser Quelle schon hat.</param>
    /// <param name="osHash">Der Inhalts-Hash der Datei, wenn die Quelle damit sucht.</param>
    /// <returns>Die Anfrage.</returns>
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
    /// F-M686: ein Kandidat der Grenze in der Form, die dieser Ablauf schon kennt — mit SEINEN
    /// Angaben (Staffel und Folge, wie die Quelle sie nennt). Keine Kennung wird hier gebaut oder
    /// ausgelegt: was die Quelle führt, wird durchgereicht.
    /// </summary>
    /// <param name="c">Der Kandidat der Engine.</param>
    /// <param name="quelle">Die Quelle, die ihn geliefert hat.</param>
    /// <returns>Der Kandidat des Laufs.</returns>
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
    /// F-M686: derselbe Kandidat, aber mit den Angaben, die DIESER Lauf gefragt hat — der Weg der
    /// Zusatzquellen. Dort steht die Sprache des Laufs am Kandidaten (so war es immer), und Staffel
    /// und Folge sind die der Frage, nicht die einer Behälterliste.
    /// </summary>
    /// <param name="c">Der Kandidat der Engine.</param>
    /// <param name="quelle">Die Quelle, die ihn geliefert hat.</param>
    /// <param name="language">Die Sprache, die dieser Lauf gefragt hat.</param>
    /// <param name="season">Die Staffel der Frage.</param>
    /// <param name="episode">Die Folge der Frage.</param>
    /// <returns>Der Kandidat des Laufs.</returns>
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
    /// F-M686: die Antwort der Grenze auf einen Abruf in der Form, die dieser Ablauf kennt — Bytes,
    /// Name im Behälter, Urteil dieses Versuchs. Der Status der Quelle reist mit, damit eine echte
    /// leere Antwort (<see cref="DownloadOutcome.GenuineEmpty"/>) von „kein Abruf" zu unterscheiden
    /// bleibt (F-M455).
    /// </summary>
    /// <param name="answer">Die Antwort der Engine.</param>
    /// <param name="route">Die Route für die Diagnose (Name der Quelle).</param>
    /// <returns>Das Urteil dieses Versuchs.</returns>
    /// <summary>
    /// F-M821: die Bremse einer Quelle (406/429) an das Recovery-Feuer delegieren — einmal aussitzen, dann
    /// denselben Griff erneut holen. Die Wartezeit kommt aus der Antwort (<c>RetryAfterSeconds</c>); nennt
    /// sie keine, entscheidet <see cref="WaitOutDailyLimitAsync"/> mit dem Kontingent der gefragten Quelle
    /// und sonst dem Notanker.
    /// </summary>
    /// <param name="answer">Die Antwort der Quelle.</param>
    /// <param name="engine">Die Engine, die gefragt wurde.</param>
    /// <param name="griff">Der Griff des Kandidaten.</param>
    /// <param name="episode">Die Folge (0 = keine).</param>
    /// <param name="member">Der Name im Behältnis, oder null.</param>
    /// <param name="season">Die Staffel (0 = keine).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="language">Die Sprache, wenn die Anfrage sie trug.</param>
    /// <returns>Die Antwort — die alte, wenn es keine Bremse war oder das Aussitzen nichts half.</returns>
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
            // F-M844: die Quelle darf für diesen Lauf nicht — das ist ein Auslassen (skip), kein Reject.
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

        // F-M1033: der Behälter wurde geholt, aber keine Folge daraus. Das ist ein bezahlter Abruf —
        // er wird gezählt, und der Lauf macht mit dem nächsten Kandidaten weiter.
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
                // F-M998: eine Antwort aus der Ablage der Quelle ist KEIN Abruf und zählt nicht. Das
                // Kennzeichen setzt die Engine („written 24.2 h ago"); hier ging es bisher verloren,
                // und ein Pack aus der Ablage stand als Download in der Statistik.
                ServedFromCache = answer.ServedFromCache,
                Content = answer.Bytes,
                // F-M998: trägt der Körper einen Behälter (ZIP), zählt er seine Einträge. Das gilt für
                // JEDE Quelle — auch ein "einzelner" Abruf bei opensubtitles.com kann HI und non-HI in
                // einem ZIP tragen: eine Datei, zwei Untertitel.
                ContainerSubtitles = answer.ContainerSubtitles > 0
                    ? answer.ContainerSubtitles
                    : Api.ArchiveDiskCache.CountSubtitleEntries(answer.Bytes),
                Member = string.IsNullOrWhiteSpace(answer.FileName) ? null : answer.FileName,
            };
        }

        if (answer.Fault is { Kind: Sources.SourceFault.QuotaSpent })
        {
            // F-M844: kein Abruf, kein Reject — ein Auslassen mit eigenem Wort.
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
        // F-M494: die letzte Tuer vor dem Netz. Jeder Aufrufer prueft schon selbst und ueberspringt
        // den Kandidaten (der Durchlauf mit `continue`, damit die andere Quelle weitermacht) — hier
        // steht die Pruefung trotzdem ein zweites Mal, weil auch die Wiederholungen dieses Abrufs
        // (429, leere Antwort, Quota) durch diese Methode laufen und ein Lauf den Schalter waehrend
        // seiner Laufzeit nicht neu liest.
        if (!SourceAllowed(cand.Provider))
        {
            return new CandidateAttempt(null, null, DownloadOutcome.None("source-off"));
        }

        // F-M497: die zweite Tuer derselben Frage — eine Quelle ohne Konfiguration (SubDL ohne
        // API-Schluessel bzw. ohne Login-Paar) wird nicht abgerufen, auch nicht aus einer Liste, die
        // noch aus einer frueheren Konfiguration stammt.
        if (!_config.IsConfiguredForDownload(cand.Provider))
        {
            return new CandidateAttempt(null, null, DownloadOutcome.None("source-unconfigured"));
        }

        // F-M594: der Slot VOR dem Abruf — gemessen ab dem Ende des letzten echten Transfers,
        // nicht blind nach dem Ablegen. Damit ist die eingestellte Rate die tatsaechliche Rate:
        // Tonabgleich und Gate-Pruefungen der naechsten Spur sind Teil der Pause, kein Zuschlag.
        // Auch die Wiederholungen dieses Abrufs (429, leere Antwort, F-M455) laufen hier durch und
        // bekommen ihren eigenen Slot — eine Wiederholung ist ebenfalls eine Uebertragung.
        // F-M954 (Anweisung 10.12.2026): gewartet wird „jetziger Download startet minus letzter
        // Download beendet", und zwar der REST bis zur eingestellten Rate (500/h = 7,2 s, ohne
        // Jitter). Was die Spur dazwischen an Arbeit hatte, zaehlt mit — es wird nicht blind
        // nachgeholt, sondern nur ergaenzt, was fehlt.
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


        // F-M485/F-M504: ein Kandidat wird bei SEINEM Endpunkt geholt. F-M769: WELCHER Weg das ist,
        // sagt die Fähigkeit der Quelle (<c>OwnsArchiveFetch</c>) — nur die Hauptsuche holt ein ganzes
        // Archiv über den Cache; jede andere Quelle holt einen Griff über ihren Endpunkt. Die Frage ist
        // damit „welchen Abrufweg kann diese Quelle?", nicht „heißt sie wie die Hauptsuche?".
        Sources.SourceCapabilities caps = CapsOf(cand.Provider);
        if (!caps.OwnsArchiveFetch)
        {
            // F-M831 (gemessen 30.11.2026): der Abruf braucht KEINE Endpoint-Klasse. Seit F-M686 holt
            // der Ablauf einen Griff über den AUFTRAG DER ENGINE; die Endpoint-Klasse war davor die
            // Bedingung, und eine Quelle ohne sie — subsource.net, die ihr ZIP über ihre eigene Route
            // ausliefert — wurde VOR dem Netz verworfen: ein Staffelbehälter mit passender Folge
            // endete als „no bytes (no request made)", null Anfragen, obwohl die Engine das Archiv
            // auspackt. Verworfen wird jetzt nur noch, was wirklich fehlt: die Engine.

            // F-M686: geholt wird über den Auftrag der Engine — mit dem Griff, den ihre Suche ausgegeben
            // hat. Bytes, Name im Behälter und Status kommen zurück; was der Lauf damit tut, ist unverändert.
            Sources.ISourceEngine? fremdEngine = _sources.ByKey(caps.Key);
            if (fremdEngine is null)
            {
                return new CandidateAttempt(null, null, DownloadOutcome.None("no-source-engine"));
            }

            // F-M808: geholt wird mit dem GRIFF der Suche. Die Adresse (<c>Url</c>) ist keine Kennung —
            // mit ihr kam bei OpenSubtitles ein fremder Film (gemessen: Satz-ID 8077308 → „Sanford and
            // Son", 647 Cues, kroatisch). Nur wenn eine Quelle keinen Griff führt (Alt-Clients), bleibt
            // die Adresse der Weg.
            string griffNeben = string.IsNullOrEmpty(cand.Handle) ? cand.Url : cand.Handle;
            Sources.SourceFetchAnswer fremd = await fremdEngine.FetchAsync(
                new Sources.SourceFetchRequest(griffNeben)
                {
                    Season = season,
                    Language = cand.Language,
                    InFps = cand.ConvertFromFps,
                    OutFps = cand.ConvertToFps,
                },
                ct).ConfigureAwait(false);

            return fremd.HasBytes
                ? new CandidateAttempt(
                    fremd.Bytes,
                    null,
                    OutcomeOf(fremd, caps.Key))
                : new CandidateAttempt(null, null, DownloadOutcome.None("second-source-empty"));
        }

        // F-M464: the verdict of this attempt travels WITH the attempt (CandidateAttempt.Outcome).
        // A candidate that is thrown away before any request carries status 0, which reads "no
        // request made" — it can never quote what the previous candidate's request answered.

        // F-M471 (operator order 12.11.2026: "Archiv immer als ganzes. In den cache, dann
        // entpacken. Wege auf v2 harmonisieren"): ONE way to the bytes. The archive is fetched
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

        DownloadOutcome archive = await FetchArchiveAsync(cand.NId, ct, season, episode, want?.Name, cand.Handle).ConfigureAwait(false);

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

    // F-M536 und F-M936: die Alt-Codepage je Sprache steht EINMAL, in `Api/SubtitleTextDecoding.cs`
    // (`CodepageFor`), und `DecodeSrt` ruft sie auf. Die frueher hier gepflegte zweite Tabelle ist
    // entfallen: sie kannte keine westliche Sprache und liess UTF-8 mit Ersatzzeichen dekodieren,
    // was jeden Umlaut zerstoerte (F-M936).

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
    /// F-M877 (Betreiber-Anweisung 01.12.2026: „nur tvst und mst banner entfernen", „Log zeile ist ok"):
    /// entfernt die Bannerzeile der Sammelseiten aus den Bytes — VOR den Toren, damit die Tore
    /// genau das beurteilen, was gespeichert wird. Erkannt wird sie am Gastgeber-Namen im Text
    /// (<see cref="Qa.QaGates.StripBanners"/>); fremde Werbung bleibt stehen.
    /// F-M882 (02.12.2026): die Liste der Gastgeber führt auch `addic7ed.com` — die Zeile
    /// `Se7enOfNin9 for addic7ed.com` kam aus einer opensubtitles.com-Datei und blieb bisher stehen.
    /// </summary>
    /// <para>
    /// F-M882 (Betreiber-Anweisung 02.12.2026: „Dann bau so wie geplant"): diese Methode ist die
    /// EINE Stelle, an der ein abgerufener Untertitel für Tore und Ablage vorbereitet wird —
    /// unsichtbare Cues fallen weg, die Bannerzeile der Sammelseiten fällt weg, das Ergebnis ist
    /// kanonisch. Vorher lagen dieselben zwei Schritte an vier Stellen im Ablauf (HI-Abruf,
    /// HI-Wiederholung, Geschwisterdatei, Tor, Speicherweg) — eine Kopie mehr, sobald ein fünfter
    /// Abrufweg dazukommt.
    /// </para>
    /// <param name="raw">Die Bytes, wie sie aus der Quelle kamen (null, wenn nichts kam).</param>
    /// <param name="language">Sprachkennung für die Zeichenkodierung.</param>
    /// <param name="fileForLog">Dateiname für die Log-Zeile, oder null für stilles Entfernen.</param>
    /// <returns>Die bereinigten Bytes, unverändert, wenn nichts zu entfernen war — oder null.</returns>
    /// <summary>
    /// F-M883: die Banner-Muster aus der Einstellung, EINMAL beim Start eingelesen. Ein Lauf liest
    /// sie nicht neu — der Betreiber hat das so angesagt („Einlesen nur beim start"), und ein Lauf
    /// soll sich während seiner Laufzeit nicht ändern. Unbrauchbare Zeilen werden einzeln verworfen
    /// und einmal gemeldet; ist die Einstellung leer, gilt die Vorgabe des Plugins.
    /// </summary>
    /// <returns>Die kompilierten Muster.</returns>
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
        // F-M935: erst der Behälter, dann alles andere. Eine Datei in ASS, MicroDVD oder WebVTT
        // scheitert sonst nicht an EINER Prüfung, sondern an allen — und das Protokoll nennt es
        // "structure", als wäre die Datei kaputt.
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

        // F-M536 bleibt: ohne Sprachangabe wird nicht geraten — dann gilt verlustbehaftetes UTF-8,
        // und ein Ersatzzeichen zeigt an, dass die Sprache fehlt.
        if (string.IsNullOrWhiteSpace(language))
        {
            return System.Text.Encoding.UTF8.GetString(bytes);
        }

        // F-M936: MIT Sprache laeuft derselbe Helfer wie an jeder anderen Stelle — ein Dekodierer,
        // nicht zwei. Fuer eine westliche Sprache ist cp1252 die Vorgabe der Seite und von Windows;
        // die verlustbehaftete UTF-8-Dekodierung machte aus jedem Umlaut ein Ersatzzeichen (gemessen:
        // 195 Umlaute in einer 43.312-Byte-Datei, alle zu U+FFFD, kein einziger erhalten).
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
        var timeRegex = CueTimeRegex; // F-M1087: einmal gebaut, nicht je Pruefung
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
        // F-M876: dieselbe neutrale Kennung wie in den beiden Gate-Zweigen.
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
    /// F-M473 (operator order 12.11.2026): "die Funktion nach neuen und aktualisierten subs für die
    /// lib antriggern (kein vollständiger jf database scan)". Only libraries that received a
    /// subtitle are named, exactly once each, and only when the run really saved something — a dry
    /// run writes nothing, so it triggers nothing. Jellyfin queues the scan; the run does not wait.
    /// </summary>
    /// <param name="summary">The run summary that says whether anything was saved.</param>
    private void TriggerLibraryRefreshForSavedSubtitles(DownloadRunSummary summary)
    {
        // F-M473 (Betreiberentscheidung 15.12.2026: „Jetzt als festes Feature, nicht mehr
        // tooglebar"): der Hand-over ist keine Einstellung mehr. Ein Lauf, der etwas geschrieben
        // hat, meldet es der Bibliothek — immer. Ohne ihn sähe Jellyfin die eigenen Dateien erst
        // beim nächsten Scan, und genau dieses Fenster hat am 14.12. die Doppel-Downloads
        // mitverursacht.

        // F-M910: ein Behälter zaehlt in seinen eigenen Topf (SeasonPacksDownloaded), nicht in
        // Downloaded. Mit `summary.Downloaded <= 0` bekam ein Lauf, der ausschliesslich Folgen aus
        // Staffelpacks geschrieben hat, keinen Refresh — die Dateien lagen auf der Platte und die
        // Bibliothek erfuhr nichts davon.
        if (summary.IsDryRun || summary.Downloaded + summary.SeasonPacksDownloaded <= 0 || _savedSubtitlePaths.Count == 0)
        {
            return;
        }

        // Exactly the dashboard's "Bibliothek scannen → nach neuen und aktualisierten Dateien suchen"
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
        // F-M832: die Engine sagt es, und zwar als `FullSeason` — die Zahl der Mitglieder ist nur die
        // zweite Auskunft. subsource.net führt an einem Staffel-Behälter `files: null` (gemessen
        // 30.11.2026 am Behälter The.Rookie.S01.1080p…-NTb), der Behälter kam also mit 0 angekündigten
        // Dateien an und zählte als gewöhnlicher Untertitel — obwohl 20 Folgen darin lagen.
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
    /// F-M988: zaehlt EINEN Abruf — was ueber die Quelle kam, mit dem, was im Behaelter steckt.
    /// <para>
    /// Betreiber-Anweisung 12.12.2026: „5 staffelpacks mit insgesamt 32 subs — 5/32 runtergeladen,
    /// tatsaechlich ueber sourcezugriff, nicht ueber cache". Damit gilt:
    /// </para>
    /// <para>
    /// (a) Eine Antwort aus dem Archiv-Cache ist KEIN Download — sie hat keinen Abruf gekostet.
    /// Bis hierher zaehlte sie mit, weil niemand <see cref="DownloadOutcome.ServedFromCache"/>
    /// gelesen hat. (b) Gezaehlt wird der Abruf, nicht der Erfolg: faellt der Kandidat hinterher
    /// durch ein Gate (Laufzeit, Inhalt bekannt), sind die Bytes trotzdem gekommen, und die
    /// Untertitel im Behaelter sind mitgekommen. Genau deshalb stand vorher „4/0" — vier Behaelter
    /// geholt, null Untertitel gezaehlt, weil der Zaehler am Ablegen hing und nicht am Abruf.
    /// </para>
    /// <para>
    /// Ein Staffelpack zaehlt einmal je Archiv (<see cref="ZaehleSeasonPack"/>), seine Untertitel
    /// aus den tatsaechlichen Bytes (<see cref="Api.ArchiveDiskCache.CountSubtitleEntries"/>).
    /// </para>
    /// </summary>
    /// <summary>
    /// F-M998: die Zahl der Untertitel, die EIN Abruf gebracht hat. Öffentlich, damit der Probe-Endpunkt
    /// (<see cref="Api.StatsProbe"/>) genau die Funktion prüft, die im Lauf zählt — ein Test gegen eine
    /// Kopie der Regel würde die Statistik nicht beweisen.
    /// <para>
    /// Reihenfolge: was die Quelle beim Abruf über den Behälter gesagt hat; sonst die Mitgliederzahl aus
    /// ihrer Suche; sonst die gelisteten Mitglieder; sonst der Körper selbst.
    /// </para>
    /// </summary>
    /// <param name="dl">Der Abruf, dessen Behälterzahl geprüft wird.</param>
    /// <param name="cand">Der Kandidat, dessen Mitgliederzahl gilt.</param>
    /// <param name="bytes">Der gelieferte Körper.</param>
    /// <returns>Die Zahl der Untertitel in diesem einen Abruf (mindestens 1).</returns>
    public static int SubtitleCountOf(DownloadOutcome dl, SubtitleCandidate cand, byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0)
        {
            return 0;
        }

        // F-M998 (Befund aus dem Lauf 13.12. 08:49): eine Zahl von 1 sagt NICHTS. Die Quelle meldet
        // 1, wenn der Abruf schon die entpackte Einzeldatei lieferte — bei einem Staffelpack mit zehn
        // Folgen stand dann "1" da, obwohl die Suche zehn Mitglieder kannte. Erst ab 2 ist die Zahl
        // eine Aussage über den Behälter; darunter fällt die Entscheidung weiter auf die Suche.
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
        // F-M1033 (Betreiber, 14.12.2026: „So war es von Anfang an gemeint"): ein geholter Behälter
        // zählt, auch wenn keine Folge daraus kam. Gemessen 14.12.2026: 46 Staffel-ZIPs geladen, alle
        // mit „none matches episode 0" abgewiesen — bezahlt, abgelegt, und keine einzige Zahl in der
        // Statistik. Der Ablage-Treffer bleibt ausgenommen (F-M988): er hat nichts gekostet.
        bool behaelterOhneFolge = dl.ContainerOnly && dl.ContainerSubtitles > 1;

        if (dl.ServedFromCache || (!behaelterOhneFolge && (bytes == null || bytes.Length < 100)))
        {
            return;
        }

        // F-M998: der Abruf liefert die gewählte Folge, nicht den Behälter. Die Quelle nennt die Zahl
        // der Untertitel im Behälter mit; fehlt sie, zählt der Körper selbst.
        // Reihenfolge: die Zahl, die die Quelle beim Abruf über den Behälter genannt hat; sonst die
        // Mitgliederzahl aus ihrer Suche (`ContainerFileCount`, so meldet tvst sein Staffel-ZIP); sonst
        // die aufgelisteten Mitglieder; sonst der Körper selbst. Ohne die zweite Stufe zählte ein
        // Staffel-ZIP als eine Datei, weil der Abruf die gewählte Folge zurückgibt und nicht das Archiv.
        // F-M1029 (Betreiber, 14.12.2026: "Immer reinschauen, immer zaehlen bitte"): ein gelieferter
        // BEHAELTER wird immer geoeffnet und gezaehlt — unabhaengig davon, was die Quelle ueber ihn
        // behauptet. Ein Koerper, der KEIN Archiv ist, sagt ueber den Behaelter dagegen nichts: die
        // Engine hat dann die gewuenschte Folge entpackt und liefert eine Datei (gemessen 14.12.2026:
        // subf2m lag ein Staffel-ZIP mit 23 Eintraegen vor, der Koerper war eine Folge). Fuer diesen
        // Fall gilt die Zahl der Quelle (F-M998) — sonst zaehlte jedes Staffelpack als eine Datei mit
        // einem Untertitel, und die Zeile laese "380/380".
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
            // F-M998: die Zeile nennt jede Quelle der Zahl — sonst ist am Log nicht zu erkennen, WARUM
            // ein Staffelpack als eine Datei zählt.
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

        // F-M1030: auch der Einzelabruf nennt seine Zahl — sonst ist am Log nicht zu erkennen, WARUM
        // eine Zeile zwei Untertitel zaehlt, und der naechste Leser ist wieder beim Raten.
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
    /// F-M891 (Betreiber-Einwand 03.12.2026: „wenn die schwesterdatei gut ist, ist die betroffene datei
    /// es doch nicht. das heilt es für uns, aber doch nicht für die source."): reiht den Befund zu EINER
    /// Datei im fremden Behälter ein — auch dann, wenn ein anderes Mitglied desselben Archivs
    /// angenommen wurde und der Behälter für uns damit erledigt ist.
    /// </summary>
    /// <param name="cand">Der Kandidat (Behälter), aus dem die Datei kam.</param>
    /// <param name="lang">Die Sprache, für die geholt wurde.</param>
    /// <param name="mediaPath">Die Mediendatei, nur zur Nachvollziehbarkeit.</param>
    /// <param name="item">Das Jellyfin-Item.</param>
    /// <param name="member">Der Name der Datei im Behälter.</param>
    /// <param name="gateFailure">Das Urteil des Tores zu genau dieser Datei.</param>
    /// <summary>
    /// F-M891: der Schlüssel, unter dem ein Kandidat innerhalb eines Laufs als „schon geholt"
    /// geführt wird — Quelle, fremde Kennung, Sprache und Name. Nur im Speicher, nie auf der Platte.
    /// </summary>
    /// <param name="cand">Der Kandidat.</param>
    /// <returns>Der Laufsperr-Schlüssel.</returns>
    private string KandidatSchluessel(SubtitleCandidate cand)
        => string.Join('|', Api.Endpoints.Provenance.Name(cand.Provider), RemoteIdOf(cand), cand.Language, cand.ReleaseName);

    /// <summary>
    /// F-M921 (Betreiber-Anweisung 06.12.2026: „Wie in Meldedatenbank. Kann auch in die
    /// Meldedatenbank"): die Sperre eines Kandidaten, dessen Inhalt schon bekannt war, gilt jetzt
    /// <b>65 Tage</b> statt nur im laufenden Lauf. Der Betreiber hatte „permanent nein" gesagt —
    /// begrenzt, nicht für immer. Gelesen wird die Liste einmal je Lauf.
    /// </summary>
    /// <returns>Die gesperrten Kandidatenschlüssel; leer, wenn die Datenbank nicht lesbar ist.</returns>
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
    /// F-M921: einen Kandidaten als „Inhalt schon bekannt" merken — im Lauf und für 65 Tage in der
    /// Meldedatenbank. Ein Fehler beim Schreiben darf den Lauf nicht anhalten; dann gilt nur die
    /// Sperre dieses Laufs.
    /// </summary>
    /// <param name="cand">Der Kandidat.</param>
    /// <param name="mediaPath">Die Datei, an der der Abruf lief.</param>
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
            return; // kein Torurteil — kein Meldegrund (Verbindung, Kontingent, leere Antwort)
        }

        string source = Api.Endpoints.Provenance.Name(cand.Provider);
        if (!Sources.SourceSwitches.ReportsBroken(cand.Provider, _config)
            || _sources.ByKey(source)?.Capabilities.CanReport != true)
        {
            return; // subsource, mst und os haben keinen Meldeweg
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
            kennung, cand.ReleaseName, lang, finding, version, _api.AccountName,
            Path.GetFileName(mediaPath));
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

        // F-M893: dieselbe Bedingung wie im Kandidaten-Pfad (QueueReportForMember). Ohne Meldeweg
        // entsteht kein Auftrag: subsource, os und moviesubtitles haben CanReport = false, und ein
        // Auftrag für sie wäre ein Versand an eine Quelle, die die Kennung nicht kennt. Vorher fehlte
        // die Prüfung — subsource-Nummern wurden still als „subdl" eingereiht.
        if (string.IsNullOrWhiteSpace(row.Source)
            || !Sources.SourceSwitches.ReportsBroken(row.Source, _config)
            || _sources.ByKey(row.Source)?.Capabilities.CanReport != true)
        {
            return;
        }

        // F-M891 (Betreiberanweisung 03.12.2026: „Ja aber in eine eigene datenbank"): der Auftrag geht
        // VOR dem Senden auf die Platte. Damit hängt er nicht mehr am Lauf — ein Stop, ein Absturz oder
        // ein erschöpftes Kontingent nimmt ihn nicht mit, und ein Reset der Hauptdatenbank löscht ihn
        // nicht (eigene Datei, eigene Vorhaltezeit von 65 Tagen).
        string version = typeof(DownloadPipeline).Assembly.GetName().Version?.ToString() ?? string.Empty;
        ReportText? text = BrokenSubtitleReports.Build(
            row.NId, row.ReleaseName, row.Language, row.Finding, version, _api.AccountName, row.MediaFile);
        if (text == null)
        {
            return;
        }

        // F-M891: EIN Finding je DATEI. Der Mitgliedsname gehört in den Schlüssel, damit zwei kaputte
        // Dateien desselben Behälters nicht zu einer Zeile zusammenfallen (F-M679/F-M700).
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
        // F-M891: gesendet wird weiterhin gebündelt am Lauf-Ende — die Quelle bekommt keinen
        // Extra-Request mitten in den Walk (Isolation und Takt, F-M450). Der Unterschied zu vorher: die
        // Aufträge kommen aus der eigenen Datenbank, nicht aus einer Feldliste. Ein abgebrochener Lauf
        // verliert damit nichts; der nächste nimmt die Zeilen wieder auf.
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

                // F-M891: kein Annahme-Urteil — Zähler hoch, Grund und Wartezeit in der Zeile. Nach fünf
                // Versuchen gilt sie als aufgegeben und liegt bis zum Ablauf still.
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
                // F-M592: ein Timeout beim Melden ist kein Lauf-Abbruch — die Zeile bleibt offen und
                // derselbe Auftrag geht im nächsten Lauf wieder raus.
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
    /// F-M687: der EINE Meldeweg — ein <see cref="Sources.SourceReportRequest"/> an die Engine des
    /// Quellenschlüssels, zurück kommt der eine Ausgang. Kein Endpunkt, kein Client, kein Meldevokabular
    /// einer Quelle im Ablauf.
    /// <para>
    /// Der Schlüssel kommt aus der Zeile bzw. aus der Warteschlange, die die Nummer erzeugt hat — die
    /// Zuordnung „welche Engine wofür" steht in der Registry (F-M682), nicht in einem Vergleich.
    /// </para>
    /// </summary>
    /// <param name="source">Der Quellenschlüssel.</param>
    /// <param name="remoteId">Die fremde Kennung des Eintrags.</param>
    /// <param name="kind">Die Art des Defekts, neutral.</param>
    /// <param name="text">Der Meldungstext, wie der Lauf ihn schreibt.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Die Antwort der Quelle.</returns>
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
    /// F-M1049: die Bibliothek wird nicht mehr am Stueck geholt. Der frueher hier stehende
    /// <c>CollectItems</c> legte alle Filme und Folgen der gewaehlten Bibliotheken in eine Liste —
    /// auf prod 2.765 Objekte und knapp 400 MB, die bis zum Laufende lagen. An seine Stelle tritt
    /// <see cref="LibraryWalk.Blocks"/>, das dieselben Eintraege ueber Kennungen und Bloecke liest.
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
