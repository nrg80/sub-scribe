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
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources;

/// <summary>
/// F-M682: the boundary between plugin and source. Four requests, no fifth.
/// <para>
/// Only neutral data crosses this boundary: no <c>HttpClient</c>, no JSON, no
/// address of a source, no foreign id form. Whoever knows a source stands BEHIND the boundary
/// (<c>Sources/&lt;Source&gt;/</c>); the run asks for capabilities and requests and names no
/// source name.
/// </para>
/// <para>
/// The four requests are deliberately the WHOLE conversation: <see cref="SearchAsync"/> (the request
/// carries everything we know about the title, the answer is a candidate list with an opaque
/// handle), <see cref="FetchAsync"/> (handle → bytes), <see cref="SendAsync"/> (bytes → the
/// source's verdict) and <see cref="ReportAsync"/> (foreign id + text → the source's verdict). What a
/// source can do in addition stands in <see cref="Capabilities"/> and is ASKED, not read off the name.
/// </para>
/// </summary>
public interface ISourceEngine
{
    /// <summary>
    /// Gets what this engine can do — key, display name, capabilities, rate limits and the
    /// mapping of our ISO languages onto the codes of this source.
    /// </summary>
    SourceCapabilities Capabilities { get; }

    /// <summary>
    /// F-M683: the settings THIS source declares — its own fields, in the order in which
    /// they are to appear.
    /// <para>
    /// That is the answer to "what does this source need, and what of it may be configured": the
    /// key (storage name), a German label, the kind, the default, whether the field is mandatory,
    /// a help text, limits for a number, the options for a selection and the
    /// condition under which a field is visible at all. The fields are a PROPERTY and not a
    /// request — the four requests stay four.
    /// </para>
    /// <para>
    /// Every field is stored in the source's own file
    /// (<c>&lt;data folder&gt;/sources/&lt;key&gt;.json</c>, F-M683), read via
    /// <see cref="SourceSettings"/>; a secret is never handed out.
    /// </para>
    /// </summary>
    IReadOnlyList<SourceField> Fields { get; }

    /// <summary>
    /// F-M682, request 1: searches subtitles for a title. Within ONE request the engine may make
    /// any number of fetches (find the series, the season, the episode page, the entries) — the limit
    /// counts requests, not queries.
    /// </summary>
    /// <param name="request">Everything we know about the title.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The candidates; empty when the source has none.</returns>
    Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct);

    /// <summary>
    /// F-M682, request 2: fetches the bytes behind a handle.
    /// </summary>
    /// <param name="request">Handle, for containers the episode and the member name.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Bytes, name inside the container, foreign id and content hash.</returns>
    Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct);

    /// <summary>
    /// F-M682, request 3: submits subtitles — single or as a container.
    /// </summary>
    /// <param name="request">Bytes, language, variant, release name, target, comment, scope.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The one outcome: accepted, refused, busy or failed, with a reason and — if the source gives one — its id.</returns>
    Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct);

    /// <summary>
    /// F-M682, request 4: reports a defect on a foreign id.
    /// </summary>
    /// <param name="request">Foreign id, kind of the defect, text.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The same one outcome as when sending: accepted, refused, busy (429) or failed.</returns>
    Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct);
}

/// <summary>
/// F-M682: what the plugin passes to the engine. The engine does NOT create an
/// <see cref="System.Net.Http.HttpClient"/> of its own and no own cookie container: the client comes
/// from outside, so that every query goes the same way as the rest of the run (exactly that is where
/// the tvst season fetch failed: own client, own cookie container, the test suite ran on 0 fetches).
/// </summary>
/// <param name="Http">The run's HttpClient — passed in, never built by itself.</param>
/// <param name="Logger">The run's logger.</param>
/// <param name="Clock">The run's clock (deadlines, RetryAfter).</param>
/// <param name="ArchiveCache">The shared archive cache, or null.</param>
/// <param name="Subdl">The already built SubDL client including access, when it exists.</param>
/// <param name="Tvst">The already built tvst client, when it exists.</param>
/// <param name="Msub">The already built movie client, when it exists.</param>
/// <param name="DataFolder">
/// F-M683: the plugin's data folder — the sources' settings files live there
/// (<c>sources/&lt;key&gt;.json</c>). Null means "no folder known": then the defaults of the
/// declaration apply and nothing is written.
/// </param>
public sealed record SourceEngineContext(
    HttpClient Http,
    ILogger Logger,
    TimeProvider Clock,
    ArchiveDiskCache? ArchiveCache = null,
    ScribeApiClient? Subdl = null,
    TvSubtitlesClient? Tvst = null,
    MovieSubtitlesClient? Msub = null,
    string? DataFolder = null,
    Action<string>? Trace = null);

/// <summary>
/// F-M735: the language report of a source. It answers three questions that used to run across the
/// static tables of the HTTP clients: how do I spell an ISO code on THIS site, what does a
/// code of THIS site mean in the store (F-M557), and does the site keep a closed list at all.
/// <para>
/// <see cref="Supported"/> is <c>null</c> when the source keeps no list (SubDL takes what comes) —
/// that is something different from an empty list, which would mean "I can do nothing".
/// </para>
/// </summary>
/// <param name="ToSite">ISO code → spelling of the site.</param>
/// <param name="FromSite">Spelling of the site → ISO code of the store.</param>
/// <param name="Supported">The closed list, or null for "keeps none".</param>
public sealed record SourceLanguageVoice(
    Func<string?, string?> ToSite,
    Func<string?, string?> FromSite,
    IReadOnlyList<string>? Supported);

/// <summary>
/// F-M682: what a source can do — asked, not read off the name.
/// <para>
/// The values describe the engine AS THE PLUGIN HAS WIRED IT FOR THIS RUN: the
/// capabilities of the source and the operator's switch are already accounted for in them
/// (<see cref="CanSeasonPacks"/> is exactly the question "does this source sit in the pack slot?").
/// That way the run asks a capability and compares no source name.
/// </para>
/// </summary>
public sealed record SourceCapabilities
{
    /// <summary>Gets the key of the source — the same value the store carries in its source column.</summary>
    public string Key { get; init; } = string.Empty;

    /// <summary>Gets the display name for log and UI.</summary>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>
    /// Gets F-M731: the short name a source carries in a row ("subdl", "tvst"). Empty means:
    /// take <see cref="Key"/>. Until now the coordinator had a special case for EXACTLY one
    /// source (`source == "tvsubtitles" ? "tvst" : source`, twice) — a switch that would have forced
    /// every fourth source to touch the coordinator. Now the source says it itself.
    /// </summary>
    public string ShortName { get; init; } = string.Empty;

    // F-M746 (operator request 25.11.2026: "We can introduce abbreviations for the tabs SubDL, tvst, mst"):
    // The tab label is NOT the short name of the row. F-M731 records that the row carries the source's
    // short name per pair and all other rows stay unchanged; an abbreviation for the tab must therefore
    // not drag the rows along. Hence a carrier of its own: empty means "take the short name".
    public string TabName { get; init; } = string.Empty;

    /// <summary>
    /// Gets the short name with default: empty means "take <see cref="Key"/>".
    /// </summary>
    public string Short => string.IsNullOrEmpty(ShortName) ? Key : ShortName;

    /// <summary>The label of the tab (F-M746); empty means: the short name of the row.</summary>
    public string Tab => string.IsNullOrEmpty(TabName) ? Short : TabName;

    /// <summary>
    /// Gets F-M768: the SEAT of this source in the question order. Sources with the same seat compete
    /// for THE SAME place — tvsubtitles.net and moviesubtitles.org are two addresses of ONE seat
    /// (<c>tvst</c>), and the media kind decides which of the two takes it. Empty means:
    /// the seat is the key itself (one source, one place).
    /// <para>
    /// Until now this statement stood in the run as <c>InFamily</c>/<c>FamilyPage</c> and knew exactly
    /// two names. Now the source says it itself, and the run asks it.
    /// </para>
    /// </summary>
    public string Family { get; init; } = string.Empty;

    /// <summary>Gets the seat with default: empty means "the seat is the key".</summary>
    public string Seat => string.IsNullOrEmpty(Family) ? Key : Family;

    /// <summary>
    /// Gets F-M769: does this source run the MAIN SEARCH of the run — the query with id check, backfill,
    /// HI pool and quota paths that does not go through an endpoint? Exactly one source does.
    /// <para>
    /// The question stood in the run as <c>quelle == SourceOrder.MainSearch</c> in four places until
    /// now; a fourth source would have inherited it without anybody noticing.
    /// </para>
    /// </summary>
    /// <summary>
    /// Gets F-M996: does the search of this source deliver BOTH sides of the HI split in one answer,
    /// without the fetch naming the property? OpenSubtitles marks every hit (`hearing_impaired` in the
    /// attribute) but does not query it — there one answer for both sides is the same answer, and the
    /// store may keep one row for both. SubDL, subsource and tvsubtitles separate already in the
    /// fetch; there the property stays part of the question.
    /// </summary>
    public bool SearchSweepsBothHiSides { get; init; }

    /// <summary>
    /// Gets F-M997: does the source take the SEASON alone — i.e. a question without the episode, whose
    /// answer then holds for all episodes of that season? subdl (season_number), subsource.net (the
    /// season page carries one number per season) and subf2m.co (-season-N) can do that; tvsubtitles
    /// needs the episode in the fetch and therefore leaves it out.
    /// <para>
    /// If it is true, the wrapper asks once per season and picks the episode only when reading. The
    /// key then carries no episode, and the second episode of the same season hits the same row.
    /// </para>
    /// </summary>
    public bool SearchTakesSeasonAlone { get; init; }

    public bool IsMainSearch { get; init; }

    /// <summary>
    /// Gets F-M769: does the search of this source need a MOVIE RECORD (title, year) beforehand and the
    /// number under which the site carries the movie? moviesubtitles.org searches that way; the other
    /// sources get by with id or name. The question replaces the name comparison in the run.
    /// </summary>
    public bool NeedsFilmRecord { get; init; }

    /// <summary>
    /// Gets F-M769: does the source send along the content hash of the VIDEO FILE and
    /// its size on a submission (opensubtitles.com associates a submission with a file via both)? The
    /// other sources need neither.
    /// </summary>
    public bool SendsMediaHash { get; init; }

    /// <summary>
    /// Gets F-M769: is this source kept in the endpoint catalog via the GENERAL engine endpoint
    /// (a thin adapter onto its four requests), instead of via a legacy client of this build? The run
    /// therefore builds the catalog from the capabilities, not from four fixed constructor calls.
    /// </summary>
    public bool UsesEngineEndpoint { get; init; }

    /// <summary>
    /// Gets F-M769: the DOWNLOAD switch of THIS run (<c>downloadEnabled</c> of its own file, with
    /// the legacy value as fallback). The registry accounts for it when building; an engine on its own
    /// says "not set" with <c>true</c>, because the switch is not its property.
    /// </summary>
    public bool DownloadEnabled { get; init; } = true;

    /// <summary>Gets F-M769: the UPLOAD switch of THIS run; the same origin as <see cref="DownloadEnabled"/>.</summary>
    public bool UploadEnabled { get; init; } = true;

    /// <summary>
    /// Gets F-M769: is what this source needs (access, key) present for the download? The question
    /// stood in the run as <c>_config.IsConfiguredForDownload(provider)</c>; the registry answers it
    /// from the capabilities of the source.
    /// </summary>
    public bool ReadyForDownload { get; init; } = true;

    /// <summary>Gets F-M769: is what this source needs present for the upload?</summary>
    public bool ReadyForUpload { get; init; } = true;

    /// <summary>
    /// Gets F-M769: the self-report of a source that keeps a network state of its own (last
    /// seen HTTP status, discarded entries, container faults, self-resolved number).
    /// <c>null</c> means: this source keeps none — the run then asks nothing and names 0.
    /// </summary>
    public ISourceDiagnostics? Diagnostics { get; init; }

    /// <summary>Gets F-M769: does this source serve the named media kind?</summary>
    /// <param name="isSeries">True for a series, false for a movie.</param>
    /// <returns>True when it is responsible for that kind.</returns>
    public bool Serves(bool isSeries) => isSeries ? ServesSeries : ServesMovies;

    /// <summary>Gets can the source accept its own subtitles?</summary>
    public bool CanUpload { get; init; }

    /// <summary>
    /// Gets F-M762: does the upload of this source have a follow-up? SubDL hands out a
    /// handle number on upload and delivers the final entry number only later — that follow-up is
    /// the reason an upload run schedules an appointment at all. The other sources do not have it.
    /// </summary>
    public bool CanPostprocess { get; init; }

    /// <summary>Gets does the source have a report route for defects?</summary>
    public bool CanReport { get; init; }

    /// <summary>Gets does the source separate the hearing-impaired version from the regular one?</summary>
    public bool CanHearingImpaired { get; init; }

    /// <summary>
    /// F-M809: the source can convert to a different frame rate during the fetch itself.
    /// <para>
    /// The frame rate check before the fetch (F-M43) so far discards every candidate whose
    /// stated rate deviates from the file by more than the tolerance — with the three legacy sources
    /// that is right, because they only deliver what they have. OpenSubtitles.com on the other hand
    /// accepts <c>in_fps</c> and <c>out_fps</c> in the fetch and converts on the server (documented in
    /// the OpenAPI file, measured on 29.11.2026). Where this capability stands, such a candidate is
    /// fetched instead of discarded — the conversion is then part of the fetch.
    /// </para>
    /// </summary>
    public bool CanConvertFramerate { get; init; }

    /// <summary>
    /// Gets can the source accept season containers at all? That is the capability of the SOURCE,
    /// independent of the operator's switch.
    /// </summary>
    public bool CanOfferSeasonPacks { get; init; }

    /// <summary>
    /// Gets does this source sit in the pack slot in THIS run? Capability AND switch — the answer
    /// the run needs when it does not want to compare a source name (F-M654/F-M680).
    /// </summary>
    public bool CanSeasonPacks { get; init; }

    /// <summary>
    /// F-M687: does the source take the FINISHED container (an archive in ONE field) instead of the
    /// single files? tvsubtitles.net puts a zip into its season slot, SubDL builds its container
    /// itself from the member files.
    /// <para>
    /// The question stands here because the run has to ask it without naming a source: the
    /// container form is a property of the source like any other. It only decides WHICH
    /// payload is built — not whether anything is sent.
    /// </para>
    /// </summary>
    public bool TakesPrebuiltPack { get; init; }

    /// <summary>Gets does the source create a missing title itself?</summary>
    public bool CanCreateTitle { get; init; }

    /// <summary>F-M625: does the source keep a quota and answer with exhaustion?</summary>
    public bool CanQuota { get; init; }

    /// <summary>
    /// F-M696: does the source serve TV SERIES? Operator announcement 22.11.2026: "Maybe pass to the gui
    /// whether it does tvshows, movies or only one of the two as a tag." The report stands here so that
    /// it can stand as a badge on the card AND be available as a variable — the seeder
    /// decides the kind today by fixed source names (ScribeSeeder.cs), not by a declaration.
    /// </summary>
    public bool ServesSeries { get; init; }

    /// <summary>F-M696: does the source serve MOVIES?</summary>
    public bool ServesMovies { get; init; }

    /// <summary>Gets does the source find via an IMDb id?</summary>
    public bool SearchesByImdb { get; init; }

    /// <summary>Gets does the source find via a TMDb id?</summary>
    public bool SearchesByTmdb { get; init; }

    /// <summary>Gets does the source find via a name?</summary>
    public bool SearchesByName { get; init; }

    /// <summary>Gets does the source find via a content hash?</summary>
    public bool SearchesByHash { get; init; }

    /// <summary>Gets the rate limits the source names itself.</summary>
    public SourcePace Pace { get; init; } = new();

    /// <summary>
    /// F-M735: the language report of THIS source — in both directions and with the statement whether
    /// it keeps a closed list. The run asks here; it names no client and no table.
    /// </summary>
    public SourceLanguageVoice? Language { get; init; }

    /// <summary>
    /// F-M682: can this engine answer a request of this kind at all? A missing
    /// capability is never called; the question stands here so that the run can ask it without
    /// knowing the source name.
    /// </summary>
    /// <param name="key">A search key.</param>
    /// <returns>True when the source can use this key.</returns>
    public bool SearchesBy(SourceSearchKey key) => key switch
    {
        SourceSearchKey.Imdb => SearchesByImdb,
        SourceSearchKey.Tmdb => SearchesByTmdb,
        SourceSearchKey.Name => SearchesByName,
        SourceSearchKey.Hash => SearchesByHash,
        _ => false,
    };
}

/// <summary>F-M682: the keys with which a source can search.</summary>
public enum SourceSearchKey
{
    /// <summary>IMDb id (<c>tt…</c>).</summary>
    Imdb,

    /// <summary>TMDb number.</summary>
    Tmdb,

    /// <summary>Name of the title (original or translated).</summary>
    Name,

    /// <summary>Content hash of the file (osHash).</summary>
    Hash,
}

/// <summary>
/// F-M682: the rate limits of a source, as the source names them itself. 0 means "the source names
/// no limit" — not "unlimited, go ahead".
/// </summary>
/// <param name="UploadsPerHour">Submissions per hour, 0 when the source names none.</param>
/// <param name="MinCallPauseSeconds">Minimum gap between two queries, 0 when none is known.</param>
public sealed record SourcePace(int UploadsPerHour = 0, double MinCallPauseSeconds = 0);

/// <summary>
/// F-M682, request 1: everything we know about the title. The request is the ONLY description
/// of the title the engine gets to see — it reads neither settings nor store.
/// </summary>
public sealed record SourceSearchRequest
{
    /// <summary>Gets the IMDb id, when known.</summary>
    public string? ImdbId { get; init; }

    /// <summary>Gets the TMDb number, when known.</summary>
    public string? TmdbId { get; init; }

    /// <summary>Gets the name of the title.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Gets the original name, when it differs from the name.</summary>
    public string OriginalName { get; init; } = string.Empty;

    /// <summary>Gets the year, when known.</summary>
    public int? Year { get; init; }

    /// <summary>Gets does the source search for a series (true) or a movie?</summary>
    public bool IsSeries { get; init; }

    /// <summary>Gets the season, when it is a series.</summary>
    public int? Season { get; init; }

    /// <summary>Gets the episode, when a specific one is meant.</summary>
    public int? Episode { get; init; }

    /// <summary>Gets the content hash of the file (osHash), when the source searches with it.</summary>
    public string? OsHash { get; init; }

    /// <summary>
    /// Gets F-M942: how long a source may remember a failure that is its own report
    /// ("there is nothing here for this season and language"). The run uses the cadence of the
    /// entry minus three hours; <see cref="TimeSpan.Zero"/> means "only within this run".
    /// </summary>
    public TimeSpan SeasonMissTtl { get; init; }

    /// <summary>
    /// F-M686: the number THIS medium already has at THIS source (store), when known.
    /// <para>
    /// It is the reason the search does not have to guess: the run reads it from its own
    /// store (F-M507) and passes it over as a string — the engine compares it with its
    /// own form and searches only when it is missing. No source has to know the store for that.
    /// </para>
    /// </summary>
    public string? MediaNumber { get; init; }

    /// <summary>
    /// F-M686: the search breadth — how many hits the source should contribute per language at most
    /// (0 = the source decides itself). It is the ONE setting of the correction attempts
    /// (F-M95/F-M331): how many candidates are searched and how many the run fetches at most.
    /// </summary>
    public int EarlyStop { get; init; }

    /// <summary>Gets the wanted languages in our ISO 639-2 spelling; empty means "any".</summary>
    public IReadOnlyList<string> Languages { get; init; } = Array.Empty<string>();

    /// <summary>Gets the wanted variant: true = HI only, false = regular only, null = any.</summary>
    public bool? HearingImpaired { get; init; }

    /// <summary>Gets does the run search for a container (season pack)?</summary>
    public bool WantsPack { get; init; }
}

/// <summary>
/// F-M682, request 1: a candidate of the source. The handle is opaque — only the engine that
/// handed it out knows what stands in it.
/// <para>
/// F-M686: the fields AFTER the four mandatory facts are what the run needs for ranking, reporting
/// and booking — and only the SOURCE fills them. They are named neutrally because the run reads them
/// without knowing who supplies them: <see cref="EntryId"/> is the id under which the
/// store keeps the entry, <see cref="Address"/> the address under which it lies at the source,
/// <see cref="ReportId"/> the id of its report route, and <see cref="Members"/> the content of a
/// container. A source that has none of something leaves it empty — nothing is guessed.
/// </para>
/// </summary>
/// <param name="Handle">Opaque handle for <see cref="ISourceEngine.FetchAsync"/>.</param>
/// <param name="Language">
/// Language of the entry in the spelling THIS source carries, capitalised (SubDL: its
/// code <c>EN</c>, tvsubtitles.net: ISO 639-2 <c>ENG</c>). F-M686: the run checks it against its
/// own language list — unifying a source's spelling afterwards would mean rewriting every
/// language statement in the store.
/// </param>
/// <param name="HearingImpaired">True for the hearing-impaired version.</param>
/// <param name="ReleaseName">The release name, as the source writes it.</param>
/// <param name="IsPack">True when the candidate is a container (several episodes in one file).</param>
public sealed record SourceCandidate(
    string Handle, string Language, bool HearingImpaired, string ReleaseName, bool IsPack)
{
    /// <summary>Gets the season, when the source names it (0 = none).</summary>
    public int Season { get; init; }

    /// <summary>Gets the episode, when the source names it (0 = none).</summary>
    public int Episode { get; init; }

    /// <summary>Gets F-M686: the first episode of a range container (0 = no statement).</summary>
    public int EpisodeFrom { get; init; }

    /// <summary>Gets F-M686: the last episode of a range container (0 = no statement).</summary>
    public int EpisodeEnd { get; init; }

    /// <summary>Gets F-M686: the frame rate the entry names (0 = no statement).</summary>
    public double Fps { get; init; }

    /// <summary>Gets F-M686: the number of fetches the source names (0 = no statement; tie-breaker).</summary>
    public long Downloads { get; init; }

    /// <summary>Gets F-M686: the uploader, when the source names it (log lines only).</summary>
    public string? Author { get; init; }

    /// <summary>Gets F-M686: the file name at the source, when it differs from the release name.</summary>
    public string? OriginalName { get; init; }

    /// <summary>
    /// Gets F-M686: the id under which the store keeps this entry (<c>originId</c>,
    /// <c>subdlDownloadId</c>, <c>tvSubtitlesDownloadId</c>, <c>moviesubtitlesDownloadId</c>). It is
    /// thus the mark at which QA and report recognise the same entry.
    /// </summary>
    public string? EntryId { get; init; }

    /// <summary>
    /// Gets F-M686: the address under which the entry lies at the source. The run uses it
    /// only as a key ("I have already tried this entry") and passes it back as the handle —
    /// it does not build it and does not parse it.
    /// </summary>
    public string? Address { get; init; }

    /// <summary>
    /// Gets F-M686: the id the REPORT ROUTE of the source needs (the run reports via
    /// <see cref="ISourceEngine.ReportAsync"/> with exactly this string). Empty when the source
    /// has no report route with an id.
    /// </summary>
    public string? ReportId { get; init; }

    /// <summary>
    /// Gets F-M686: the members of a container, in the source's order. Only this list
    /// lets the run weigh the CONTAINER against the single fetch (F-M384) and pick the one
    /// episode from it (F-M215) without ever seeing the foreign address.
    /// </summary>
    public IReadOnlyList<SourceMember> Members { get; init; } = Array.Empty<SourceMember>();

    /// <summary>
    /// Gets F-M760: how many subtitle files the container of this source holds — 0 when the source
    /// does not say. Filled from the container itself (SubDL counts its <c>unpack_files</c>, tvsubtitles
    /// the read season ZIP), never from a file name. The number is read only by the statistics
    /// (F-M759): from two files on, the delivery is a season pack. A source that keeps no containers
    /// leaves it alone — nothing is guessed.
    /// </summary>
    public int ContainerFileCount { get; init; }
}

/// <summary>
/// F-M686: a member of a container, as the search reports it — name, season, episode and the
/// HI mark of THIS file (it is often the other one than that of the container, F-M260).
/// </summary>
/// <param name="FileName">The name of the file inside the container.</param>
/// <param name="Season">The season the member belongs to (0 = no statement).</param>
/// <param name="Episode">The episode the member belongs to (0 = no statement).</param>
/// <param name="HearingImpaired">True when THIS file is the hearing-impaired version.</param>
public sealed record SourceMember(string FileName, int Season, int Episode, bool HearingImpaired);

/// <summary>F-M682, request 1: the answer of the search — candidates and, when it went wrong, the reason.</summary>
/// <param name="Candidates">The candidates in the source's order.</param>
/// <param name="Fault">The normalized fault, or null.</param>
public sealed record SourceSearchAnswer(
    IReadOnlyList<SourceCandidate> Candidates, SourceFaultInfo? Fault = null)
{
    /// <summary>An empty, clean answer.</summary>
    public static SourceSearchAnswer Empty { get; } = new(Array.Empty<SourceCandidate>());

    /// <summary>An answer that carries only the reason.</summary>
    /// <param name="fault">The normalized fault.</param>
    /// <returns>The answer.</returns>
    public static SourceSearchAnswer Because(SourceFaultInfo fault)
        => new(Array.Empty<SourceCandidate>(), fault);
}

/// <summary>F-M682, request 2: the handle the search handed out.</summary>
/// <param name="Handle">The opaque handle.</param>
/// <param name="Episode">For containers the wanted episode, otherwise null.</param>
/// <param name="MemberName">For containers the member name, otherwise null.</param>
public sealed record SourceFetchRequest(string Handle, int? Episode = null, string? MemberName = null)
{
    /// <summary>
    /// F-M686: the season, when the container has to be resolved via season AND episode — the same
    /// statement the fetch used to pass along.
    /// </summary>
    public int Season { get; init; }

    /// <summary>
    /// F-M686: the language to fetch for — for sources that carry several versions in ONE file
    /// and pick the right one via its language code in the file name (moviesubtitles.org for
    /// cut films). Empty means "any, the source takes the first".
    /// </summary>
    public string Language { get; init; } = string.Empty;

    /// <summary>
    /// F-M809: the frame rate in which the subtitle is present — only for sources with
    /// <see cref="SourceCapabilities.CanConvertFramerate"/>. Null means "no conversion".
    /// </summary>
    public double InFps { get; init; }

    /// <summary>
    /// F-M809: the frame rate in which the video file runs. Together with <see cref="InFps"/> the
    /// request "convert". Both 0 = deliver unchanged.
    /// </summary>
    public double OutFps { get; init; }
}

/// <summary>
/// F-M682, request 2: the bytes behind a handle.
/// </summary>
/// <param name="Bytes">The content, unchanged.</param>
/// <param name="FileName">The name of the subtitle inside the container (or its own name).</param>
/// <param name="RemoteId">The foreign id that lands in the store as <c>reference</c>.</param>
/// <param name="ContentHash">The content hash over the bytes (SHA-256, hex).</param>
/// <param name="Fault">The normalized fault, or null.</param>
public sealed record SourceFetchAnswer(
    byte[] Bytes, string FileName, string RemoteId, string ContentHash, SourceFaultInfo? Fault = null)
{
    /// <summary>An answer that carries only the reason.</summary>
    /// <param name="fault">The normalized fault.</param>
    /// <returns>The answer.</returns>
    public static SourceFetchAnswer Because(SourceFaultInfo fault)
        => new(Array.Empty<byte>(), string.Empty, string.Empty, string.Empty, fault);

    /// <summary>Gets the status the source named on the fetch (0 = no fetch).</summary>
    public int Status { get; init; }

    /// <summary>
    /// F-M845: True when the bytes came from the shared archive store and therefore NO fetch
    /// was necessary. The run reports that in the summary as a cache hit.
    /// </summary>
    public bool ServedFromCache { get; init; }

    /// <summary>
    /// F-M998 (operator, 12.12.2026: "Downloaded files / total number if files in the subs"): how
    /// many subtitles lay in the delivered CONTAINER. The fetch returns only the chosen episode —
    /// a season pack with ten episodes therefore reported ONE file so far. 0 means: no container,
    /// the bytes are the subtitle file itself.
    /// </summary>
    public int ContainerSubtitles { get; init; }

    /// <summary>
    /// F-M1033 (operator, 14.12.2026: "That is how it was meant from the start"): the container was
    /// FETCHED, but no episode out of it — the source loaded the season ZIP and chose no
    /// file. <see cref="Bytes"/> is empty then, and the run still counts the container:
    /// one file with <see cref="ContainerSubtitles"/> subtitles. The next candidate may keep
    /// trying; that is no reject, because the fetch was paid for.
    /// </summary>
    public bool ContainerOnly { get; init; }

    /// <summary>
    /// F-M686: a genuinely empty answer of the source — a 200 that carried nothing. It is to be
    /// distinguished from "no fetch" (status 0) and from a refusal; the run repeats exactly this
    /// case (F-M455).
    /// </summary>
    public bool GenuineEmpty => Status == 200 && Bytes.Length == 0;

    /// <summary>Does the answer have usable bytes?</summary>
    public bool HasBytes => Bytes.Length > 0 && Fault is null;
}

/// <summary>F-M682, request 3: the target of a submission. The source translates it into its own address.</summary>
/// <param name="IsSeries">True for a series, false for a movie.</param>
/// <param name="Title">The title, as it is written.</param>
/// <param name="Year">The year, when known.</param>
/// <param name="ImdbId">The IMDb id, when known.</param>
/// <param name="TmdbId">The TMDb number, when known.</param>
/// <param name="Season">The season for a series.</param>
/// <param name="Episode">The episode for a single upload, null for a container.</param>
public sealed record SourceSendTarget(
    bool IsSeries,
    string Title = "",
    int? Year = null,
    string? ImdbId = null,
    string? TmdbId = null,
    int? Season = null,
    int? Episode = null)
{
    /// <summary>
    /// Gets F-M687: the id the run has ALREADY resolved for this target at the source —
    /// the series number of the season slot or the movie number of the movie page, as a string,
    /// because the boundary carries no foreign id form.
    /// <para>
    /// It is the reason the send does not have to search a second time: the resolution the
    /// run has already done and checked in its store (F-M501/F-M508). If it is missing, the engine
    /// resolves itself — the same route as before, only as a fallback and not as the rule.
    /// </para>
    /// </summary>
    public string? MediaId { get; init; }
}

/// <summary>F-M682, request 3: a member of a container.</summary>
/// <param name="FileName">The name under which the member stands in the container or is sent.</param>
/// <param name="Episode">The episode the member belongs to.</param>
/// <param name="Bytes">The content.</param>
public sealed record SourcePackMember(string FileName, int Episode, byte[] Bytes);

/// <summary>
/// F-M682, request 3: a submission. The comment is the PLUGIN'S TEXT — the engine invents none
/// and writes neither version nor client name into it.
/// </summary>
public sealed record SourceSendRequest
{
    /// <summary>Gets the bytes: for a single upload the subtitle, for a container the finished container.</summary>
    public byte[] Bytes { get; init; } = Array.Empty<byte>();

    /// <summary>Gets the file name inside the source's container.</summary>
    public string FileName { get; init; } = string.Empty;

    /// <summary>Gets the language in our ISO 639-2 spelling.</summary>
    public string Language { get; init; } = string.Empty;

    /// <summary>Gets true for the hearing-impaired version.</summary>
    public bool HearingImpaired { get; init; }

    /// <summary>Gets the release name (for a container the pack name).</summary>
    public string ReleaseName { get; init; } = string.Empty;

    /// <summary>Gets the target: series or movie, season and episode.</summary>
    public SourceSendTarget Target { get; init; } = new(false);

    /// <summary>Gets the comment the PLUGIN built.</summary>
    public string Comment { get; init; } = string.Empty;

    /// <summary>Gets true when a container is submitted (then <see cref="Members"/> counts).</summary>
    public bool AsPack { get; init; }

    /// <summary>
    /// Gets F-M734: "create the title when it is missing" — operator decision 24.11.2026 ("2 can go
    /// into the upload contract").
    /// <para>
    /// Until now the coordinator resolved the title itself and created it via a resolver that
    /// read and wrote OUR store in the process. That tied the title route to two worlds at once. Now
    /// the question stands in the request: the engine searches and creates on ITS side (duplicate-entry
    /// protection included) and reports in <see cref="SourceSendAnswer.Title"/> what happened; the id
    /// is still written into the store by the run, because the engine does not know it.
    /// </para>
    /// <para>
    /// A source whose title is found via an id (SubDL) declares
    /// <c>CanCreateTitle = false</c> and answers <see cref="SourceTitleState.NotAskable"/>.
    /// </para>
    /// </summary>
    public bool EnsureTitle { get; init; }

    /// <summary>
    /// Gets F-M734: dry run — the engine builds what it would send and sends nothing. Necessary
    /// since the title creation stands in the request: a dry run must not create a movie or a series
    /// on the site, and it must not report a pair as "decided" either.
    /// </summary>
    public bool DryRun { get; init; }

    /// <summary>
    /// Gets the members of the container — for the sources that expect one part per episode.
    /// </summary>
    public IReadOnlyList<SourcePackMember> Members { get; init; } = Array.Empty<SourcePackMember>();

    /// <summary>
    /// Gets F-M687: the value that goes into the quality or rip field of THIS source — as the
    /// run has computed it.
    /// <para>
    /// The mapping "our release name → selection field of the site" is a property of the site and
    /// stays in the client; WHICH of our values goes in is decided by the run, because it was already
    /// decided there (SubDL takes the documented code, the series page its rip, the
    /// movie page its own set — F-M506/F-M511). Empty means "no statement", and that is allowed.
    /// </para>
    /// </summary>
    public string Quality { get; init; } = string.Empty;

    /// <summary>
    /// Gets F-M687: the frame rate code of the source (SubDL documents it, F-M350), empty when unknown.
    /// </summary>
    public string Framerate { get; init; } = string.Empty;

    /// <summary>
    /// Gets F-M687: the episode title the run knows — for the series page it is the only place
    /// where the correct name travels along, because the site builds the file name from its own
    /// episode entry (F-M572). Null when the run knows none.
    /// </summary>
    public string? EpisodeTitle { get; init; }

    /// <summary>
    /// Gets F-M687: the release names of the members of a container, in the order of the episodes —
    /// SubDL stores the field as a list, and a container carries the names of all its episodes.
    /// Empty means "only <see cref="ReleaseName"/>".
    /// </summary>
    public IReadOnlyList<string> Releases { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Gets the oshash of the VIDEO FILE (in the OpenSubtitles reading: file size plus the sum of
    /// the 64 KiB blocks from the beginning and the end), empty when the run does not know it.
    /// <para>
    /// Like <see cref="EnsureTitle"/> and <see cref="DryRun"/>, a field only a PART of the sources
    /// evaluates: OpenSubtitles associates a submission with a concrete file via <c>moviehash</c> and
    /// needs the size next to it. The three other sources do not read it — they leave it standing and
    /// behave unchanged. If the value is missing, nothing is guessed: the submission goes out without
    /// a hash and the source associates the entry with no movie.
    /// </para>
    /// </summary>
    public string MediaHash { get; init; } = string.Empty;

    /// <summary>
    /// Gets the size of the VIDEO FILE in bytes, 0 when the run does not know it — the same field as
    /// <see cref="MediaHash"/>, only the second half of the association (<c>moviebytesize</c>).
    /// </summary>
    public long MediaBytes { get; init; }
}

/// <summary>
/// F-M687: a container request — or the NO of one of the run's gates, with its reason.
/// <para>
/// The coordinator builds the container, the run knows where it goes (series title, year, number
/// of the site); both together make up <see cref="Request"/>. If a gate of the run says no, there is
/// no request and the reason stands in <see cref="Refusal"/> — nothing is sent then, and that is no
/// failure (F-M648).
/// </para>
/// </summary>
/// <param name="Request">The request to the engine, or null.</param>
/// <param name="Refusal">The reason of the gate, when there is no request.</param>
public sealed record SourcePackRequest(SourceSendRequest? Request, string? Refusal = null);

/// <summary>
/// F-M685: the ONE outcome of the two writing requests — the same for SENDING and REPORTING.
/// <para>
/// Until now there were two statements for the same matter: on sending "busy" was only a
/// side field (a 429 came back as "without verdict" with <c>Fault = RateLimited</c>), on reporting
/// "deferred" was an outcome of its own. Whoever read the answer had to know both — and otherwise
/// took a 429 for "don't know". Now there are four values, and the outcome alone says what to do.
/// </para>
/// <para>
/// <see cref="Accepted"/> and <see cref="Rejected"/> are decisions of the source;
/// <see cref="Busy"/> is "try again later" (the wait time stands at the outcome, not in the fault);
/// <see cref="Failed"/> is "do not book as a verdict, but log it" — network, login or
/// something unknown. Search and Fetch keep their fault route (<see cref="SourceFaultInfo"/>).
/// </para>
/// </summary>
public enum SourceOutcome
{
    /// <summary>The source has accepted.</summary>
    Accepted,

    /// <summary>The source has finally refused — the reason stands in the source's plain text.</summary>
    Rejected,

    /// <summary>Temporarily not possible — <see cref="SourceSendAnswer.RetryAfterSeconds"/> says how long.</summary>
    Busy,

    /// <summary>Network, login or something unknown — no verdict about the matter.</summary>
    Failed,
}

/// <summary>
/// F-M682/F-M685, request 3: answer to a submission.
/// </summary>
/// <param name="Outcome">The one outcome: accepted, refused, busy or failed.</param>
/// <param name="Reason">The reason in the source's plain text, when it names one.</param>
/// <param name="RetryAfterSeconds">
/// F-M685: the wait time for <see cref="SourceOutcome.Busy"/> — from <c>Retry-After</c> or the
/// reset time of the source, <c>null</c> when the source names none. It stands AT THE OUTCOME;
/// the fault route of Search and Fetch is unaffected by it.
/// </param>
/// <param name="SubmissionId">
/// The own submission id, IF the source returns one. SubDL answers with
/// <c>{"success": true}</c>, tvsubtitles.net with a page on which "thank" stands — both name
/// none. The field is therefore optional and there is NO column for it in the store.
/// </param>
/// <summary>
/// F-M734: what happened to the title, in NEUTRAL words — the states the run needs for its ladder
/// (F-M603/F-M607/F-M608/F-M610), without the words of a site.
/// </summary>
public enum SourceTitleState
{
    /// <summary>It was not asked (<see cref="SourceSendRequest.EnsureTitle"/> was false).</summary>
    NotAsked,

    /// <summary>The title exists and the id is there — sending is allowed.</summary>
    Ready,

    /// <summary>The title was created and the id read.</summary>
    Created,

    /// <summary>The title was created, but the site names no id (proof, no upload).</summary>
    CreatedWithoutId,

    /// <summary>The site already carries the title but names no id (proof, no upload).</summary>
    ExistsWithoutId,

    /// <summary>Not findable — a substantive no of the source.</summary>
    NotFound,

    /// <summary>What would be needed to ask (title, year) is missing — or the source searches via an id.</summary>
    NotAskable,

    /// <summary>No readable answer — no verdict, so decide nothing.</summary>
    Unclear,
}

/// <summary>
/// F-M734: the result of the title question. <paramref name="TitleId"/> is the id the site gives
/// the title (as a string, because the boundary carries no foreign id form); it goes into the
/// store as soon as the run sees it.
/// </summary>
/// <param name="State">What happened.</param>
/// <param name="TitleId">The id of the title, when the site names one.</param>
/// <param name="Reason">The source's plain text, when it gives one.</param>
public sealed record SourceTitleAnswer(SourceTitleState State, string? TitleId = null, string? Reason = null)
{
    /// <summary>F-M734: the question was not asked.</summary>
    public static SourceTitleAnswer NotAsked => new(SourceTitleState.NotAsked);

    /// <summary>Gets F-M734: the title exists and the send route may continue.</summary>
    public bool Resolved => State is SourceTitleState.Ready or SourceTitleState.Created;

    /// <summary>
    /// Gets F-M734: the site has proven the title but named no id — the pair is decided
    /// without an upload being claimed (F-M603/F-M610).
    /// </summary>
    public bool Settled => State is SourceTitleState.CreatedWithoutId or SourceTitleState.ExistsWithoutId;
}

public sealed record SourceSendAnswer(
    SourceOutcome Outcome, string? Reason = null, int? RetryAfterSeconds = null, string? SubmissionId = null)
{
    /// <summary>
    /// Gets F-M734: what happened to the title. <see cref="SourceTitleAnswer.NotAsked"/> means: the
    /// question was not asked.
    /// </summary>
    public SourceTitleAnswer Title { get; init; } = SourceTitleAnswer.NotAsked;

    /// <summary>F-M685: the source has accepted.</summary>
    /// <param name="submissionId">Its submission id, when it names one.</param>
    /// <param name="reason">Its text, when it gives one.</param>
    /// <returns>The answer.</returns>
    public static SourceSendAnswer Accepted(string? submissionId = null, string? reason = null)
        => new(SourceOutcome.Accepted, reason, null, submissionId);

    /// <summary>F-M685: the source has finally refused.</summary>
    /// <param name="reason">Its plain text.</param>
    /// <returns>The answer.</returns>
    public static SourceSendAnswer Rejected(string reason) => new(SourceOutcome.Rejected, reason);

    /// <summary>F-M685: temporarily not possible.</summary>
    /// <param name="retryAfterSeconds">The named wait time, or null.</param>
    /// <param name="reason">Its plain text, when it gives one.</param>
    /// <returns>The answer.</returns>
    public static SourceSendAnswer Busy(int? retryAfterSeconds, string? reason = null)
        => new(SourceOutcome.Busy, reason, retryAfterSeconds);

    /// <summary>F-M685: network, login or something unknown.</summary>
    /// <param name="reason">The reason, when one is known.</param>
    /// <returns>The answer.</returns>
    public static SourceSendAnswer Failed(string? reason) => new(SourceOutcome.Failed, reason);
}

/// <summary>F-M682, request 4: the kind of the defect, in neutral words.</summary>
public enum SourceReportKind
{
    /// <summary>The subtitle is missing or the file is no longer there.</summary>
    Missing,

    /// <summary>The content does not match the title.</summary>
    WrongContent,

    /// <summary>The language is labelled wrongly.</summary>
    WrongLanguage,

    /// <summary>The subtitle is not readable (broken, empty, unusable).</summary>
    Unplayable,

    /// <summary>Another defect.</summary>
    Other,
}

/// <summary>F-M682, request 4: a report to the source.</summary>
/// <param name="RemoteId">The foreign id of the entry.</param>
/// <param name="Kind">The kind of the defect, in neutral words.</param>
/// <param name="Text">The report text, as the plugin writes it.</param>
public sealed record SourceReportRequest(string RemoteId, SourceReportKind Kind, string Text);

/// <summary>
/// F-M682/F-M685, request 4: answer to a report.
/// </summary>
/// <param name="Outcome">The same one outcome as when sending.</param>
/// <param name="Reason">The reason in the source's plain text, when it names one.</param>
/// <param name="RetryAfterSeconds">F-M685: the wait time for <see cref="SourceOutcome.Busy"/>, otherwise null.</param>
/// <param name="MessageId">
/// The id the source gives the report, IF it gives one. Today none of the three sources
/// returns one; the field is optional and there is NO column for it.
/// </param>
public sealed record SourceReportAnswer(
    SourceOutcome Outcome, string? Reason = null, int? RetryAfterSeconds = null, string? MessageId = null)
{
    /// <summary>F-M685: the source has accepted the report.</summary>
    /// <param name="messageId">Its id, when it names one.</param>
    /// <param name="reason">Its text, when it gives one.</param>
    /// <returns>The answer.</returns>
    public static SourceReportAnswer Accepted(string? messageId = null, string? reason = null)
        => new(SourceOutcome.Accepted, reason, null, messageId);

    /// <summary>F-M685: the source has finally refused the report.</summary>
    /// <param name="reason">Its plain text.</param>
    /// <returns>The answer.</returns>
    public static SourceReportAnswer Rejected(string reason) => new(SourceOutcome.Rejected, reason);

    /// <summary>F-M685: temporarily not possible.</summary>
    /// <param name="retryAfterSeconds">The named wait time, or null.</param>
    /// <param name="reason">Its plain text, when it gives one.</param>
    /// <returns>The answer.</returns>
    public static SourceReportAnswer Busy(int? retryAfterSeconds, string? reason = null)
        => new(SourceOutcome.Busy, reason, retryAfterSeconds);

    /// <summary>F-M685: network, login or something unknown.</summary>
    /// <param name="reason">The reason, when one is known.</param>
    /// <returns>The answer.</returns>
    public static SourceReportAnswer Failed(string? reason) => new(SourceOutcome.Failed, reason);
}

/// <summary>
/// F-M682: the normalized faults of the boundary. Every engine translates its own states into these,
/// so that the run does not have to learn the fault language of a source.
/// </summary>
public enum SourceFault
{
    /// <summary>No fault.</summary>
    None,

    /// <summary>The source does not know the entry (any more).</summary>
    NotFound,

    /// <summary>The source throttles — <see cref="SourceFaultInfo.RetryAfterSeconds"/> says how long.</summary>
    RateLimited,

    /// <summary>The access is missing or no longer valid.</summary>
    AuthFailed,

    /// <summary>
    /// F-M844 (operator announcement 30.11.2026: "Fetch quota exhausted is not a reject but a
    /// pass." / "Not a pass but a skip"): The source is not allowed for this run, because its
    /// quota is used up or it is paused. No fault of the source, no fault of the
    /// candidate — the fetch is omitted and counted as a skip, not as a reject.
    /// </summary>
    QuotaSpent,

    /// <summary>The source has refused, with a reason.</summary>
    Rejected,

    /// <summary>Temporarily unreachable (5xx, connection fault, abort).</summary>
    Transient,

    /// <summary>The request carries nothing with which THIS source can search.</summary>
    NoSearchBase,
}

/// <summary>
/// F-M682: a normalized fault including the reason and — for <see cref="SourceFault.RateLimited"/> —
/// the wait time the source named.
/// </summary>
/// <param name="Kind">The normalized fault.</param>
/// <param name="Reason">The reason, in neutral words.</param>
/// <param name="RetryAfterSeconds">The named wait time, when the source names one.</param>
public sealed record SourceFaultInfo(SourceFault Kind, string? Reason = null, int? RetryAfterSeconds = null)
{
    /// <summary>The source does not know the entry.</summary>
    /// <param name="reason">The reason.</param>
    /// <returns>The fault.</returns>
    public static SourceFaultInfo NotFound(string? reason = null) => new(SourceFault.NotFound, reason);

    /// <summary>The source throttles.</summary>
    /// <param name="retryAfterSeconds">The named wait time.</param>
    /// <param name="reason">The reason.</param>
    /// <returns>The fault.</returns>
    public static SourceFaultInfo RateLimited(int? retryAfterSeconds, string? reason = null)
        => new(SourceFault.RateLimited, reason, retryAfterSeconds);

    /// <summary>The access is missing or no longer valid.</summary>
    /// <param name="reason">The reason.</param>
    /// <returns>The fault.</returns>
    public static SourceFaultInfo AuthFailed(string? reason = null) => new(SourceFault.AuthFailed, reason);

    /// <summary>The source has refused.</summary>
    /// <param name="reason">The reason.</param>
    /// <returns>The fault.</returns>
    public static SourceFaultInfo Rejected(string? reason = null) => new(SourceFault.Rejected, reason);

    /// <summary>Temporarily unreachable.</summary>
    /// <param name="reason">The reason.</param>
    /// <returns>The fault.</returns>
    public static SourceFaultInfo Transient(string? reason = null) => new(SourceFault.Transient, reason);

    /// <summary>The request carries nothing with which this source can search.</summary>
    /// <param name="reason">The reason.</param>
    /// <returns>The fault.</returns>
    public static SourceFaultInfo NoSearchBase(string? reason = null) => new(SourceFault.NoSearchBase, reason);
}

/// <summary>
/// F-M682: small, source-independent computations of the boundary — the content hash and the
/// spelling of a language. Both stand here so that no engine brings its own version.
/// </summary>
public static class SourceNeutral
{
    /// <summary>
    /// The content hash of the boundary: SHA-256 over the bytes, hex. Deliberately NOT the store's
    /// hash — the engine does not know the store (boundary rule c).
    /// </summary>
    /// <param name="bytes">The content.</param>
    /// <returns>64 hex characters, or empty for empty content.</returns>
    public static string ContentHash(byte[]? bytes)
        => bytes is { Length: > 0 }
            ? Convert.ToHexStringLower(SHA256.HashData(bytes))
            : string.Empty;

    /// <summary>
    /// The one spelling in which the boundary carries a language: ISO 639-2 in upper case
    /// (F-M557). The code of the source stays behind that.
    /// </summary>
    /// <param name="code">A language code, in whatever spelling.</param>
    /// <returns>The ISO code in upper case, or empty.</returns>
    public static string IsoLanguage(string? code)
        => string.IsNullOrWhiteSpace(code)
            ? string.Empty
            : (Language.LanguageMapper.Canonical(code) ?? string.Empty).ToUpperInvariant();

    /// <summary>
    /// F-M682: the seconds until a deadline the source has named — never negative, never guessed.
    /// </summary>
    /// <param name="resetUtc">The deadline, or null.</param>
    /// <param name="clock">The run's clock.</param>
    /// <returns>The wait time in seconds, or null.</returns>
    public static int? SecondsUntil(DateTime? resetUtc, TimeProvider clock)
    {
        if (resetUtc is not { } frist)
        {
            return null;
        }

        double sekunden = (frist - clock.GetUtcNow().UtcDateTime).TotalSeconds;
        return sekunden <= 0 ? 0 : (int)Math.Ceiling(sekunden);
    }

    /// <summary>
    /// F-M799: the file name a source gets — the neutral name with the code that
    /// THIS source carries.
    /// </summary>
    /// <remarks>
    /// The name names no human and no library: it carries the id of the title, the
    /// content hash of the subtitle and the language code of the source it goes to. Until 12.3.8.87 it
    /// was built once, with the SubDL two-letter code, and sent to all three sources — tvsubtitles.net
    /// and moviesubtitles.org read an id in it that they spell differently themselves (<c>CS</c> against
    /// <c>cz</c>, <c>EL</c> against <c>gr</c>, <c>ZH</c> against <c>cn</c>, <c>JA</c> against <c>jp</c>).
    /// </remarks>
    /// <param name="isSeries">True for an episode, false for a movie.</param>
    /// <param name="imdbId">The id of the title, as it stands in the name.</param>
    /// <param name="season">The season.</param>
    /// <param name="episode">The episode.</param>
    /// <param name="code">The language code of the source.</param>
    /// <param name="contentHash">The content hash of the subtitle.</param>
    /// <param name="hearingImpaired">True for the hearing-impaired version.</param>
    /// <returns>The file name, e.g. <c>tt1.S01E02.abc.CZ.srt</c>.</returns>
    public static string SendFileName(
        bool isSeries, string imdbId, int season, int episode, string code, string contentHash,
        bool hearingImpaired = false, string? releaseName = null, string? baseName = null)
    {
        // The same mark as Pipeline.SeasonPack.HiMarker — the name is the only place at which a
        // reader sees the hearing-impaired version, and it stands here as a string because the
        // boundary does not reach into the pipeline.
        string marker = hearingImpaired ? ".SDH" : string.Empty;

        // F-M1193 (operator 27.12.2026: "Wie Empfehlung. … nur Leerzeichen möchte ich keine"): when the
        // run knows a release name, the name goes out in the shape the other uploads of these sites
        // carry — release, then the identifier, then the language. Dots instead of spaces.
        string rumpf = isSeries
            ? (ReleaseBase(baseName) is { Length: > 0 } ausTitel ? ausTitel : SeriesBase(null, season, episode, releaseName))
            : MovieBase(null, null, releaseName ?? baseName);
        if (string.IsNullOrEmpty(rumpf))
        {
            rumpf = ReleaseBase(releaseName ?? baseName);
        }

        if (rumpf is { Length: > 0 })
        {
            return string.IsNullOrWhiteSpace(imdbId)
                ? $"{rumpf}.{code}{marker}.srt"
                : $"{rumpf}.{imdbId}.{code}{marker}.srt";
        }

        return isSeries
            ? $"{imdbId}.S{season.ToString("00", CultureInfo.InvariantCulture)}E{episode.ToString("00", CultureInfo.InvariantCulture)}.{contentHash}.{code}{marker}.srt"
            : $"{imdbId}.{contentHash}.{code}{marker}.srt";
    }

    /// <summary>
    /// F-M1194: the base of a SERIES name — the show title, the episode token and the quality marks the
    /// release carries, in dots. The show title comes from the library (the folder of the series) because
    /// a file name like <c>S01E01 - The Emperor's Peace.mkv</c> does not carry it.
    /// </summary>
    /// <param name="seriesTitle">The name of the series, when known.</param>
    /// <param name="season">The season.</param>
    /// <param name="episode">The episode.</param>
    /// <param name="releaseName">The release name of the run (source of the quality marks).</param>
    /// <returns>The base, or the empty string when the title is unknown.</returns>
    public static string SeriesBase(string? seriesTitle, int season, int episode, string? releaseName)
    {
        if (ReleaseBase(seriesTitle) is not { Length: > 0 } titel)
        {
            return string.Empty;
        }

        var teile = new System.Collections.Generic.List<string>
        {
            titel,
            "S" + season.ToString("00", CultureInfo.InvariantCulture) + "E" + episode.ToString("00", CultureInfo.InvariantCulture),
        };

        foreach (string marke in QualityMarks(releaseName))
        {
            teile.Add(marke);
        }

        // F-M1195: the release group closes the base, the way a release carries it — attached to the last
        // mark, so it reads `…x265-GRP` and never `…x265.-GRP`.
        if (ReleaseGroup(releaseName) is { Length: > 0 } gruppe)
        {
            teile[^1] = teile[^1] + "-" + gruppe;
        }

        return string.Join(".", teile);
    }

    /// <summary>
    /// F-M1203: the base of a MOVIE name — the title, the year and the quality marks the release
    /// carries, in dots. When no separate title/year are known, the release name itself is used.
    /// </summary>
    /// <param name="movieTitle">The title of the movie, when known.</param>
    /// <param name="year">The release year, when known.</param>
    /// <param name="releaseName">The release name of the run (source of the quality marks).</param>
    /// <returns>The base, or the empty string when nothing is usable.</returns>
    public static string MovieBase(string? movieTitle, int? year, string? releaseName)
    {
        // If a clean title + year are available, build from them and take marks/group from the release.
        string? titel = ReleaseBase(movieTitle);
        if (titel is { Length: > 0 } && year is > 0)
        {
            var teile = new System.Collections.Generic.List<string> { titel, year.Value.ToString(CultureInfo.InvariantCulture) };
            foreach (string marke in QualityMarks(releaseName))
            {
                teile.Add(marke);
            }

            if (ReleaseGroup(releaseName) is { Length: > 0 } gruppe && teile.Count > 0)
            {
                teile[^1] = teile[^1] + "-" + gruppe;
            }

            return string.Join(".", teile);
        }

        // Fallback: the release name itself is the base (e.g. "Fight.Club.1999.1080p.BluRay.x264-GRP").
        return ReleaseBase(releaseName);
    }

    /// <summary>
    /// F-M1195: the release group a release name carries — the part behind the last hyphen of its last
    /// dotted segment. A hyphen inside a title (<c>Spider-Man</c>) never counts, because that segment has
    /// no hyphen in front of a group; nor does a segment with spaces, which is prose and not a release.
    /// </summary>
    /// <param name="releaseName">The release name.</param>
    /// <returns>The group, or the empty string.</returns>
    public static string ReleaseGroup(string? releaseName)
    {
        if (string.IsNullOrWhiteSpace(releaseName))
        {
            return string.Empty;
        }

        string letztes = releaseName.Trim();
        int punkt = letztes.LastIndexOf('.');
        if (punkt >= 0 && punkt + 1 < letztes.Length)
        {
            letztes = letztes[(punkt + 1)..];
        }

        int strich = letztes.LastIndexOf('-');
        if (strich < 0 || strich + 1 >= letztes.Length)
        {
            return string.Empty;
        }

        string gruppe = letztes[(strich + 1)..].Trim();
        bool brauchbar = gruppe.Length is > 0 and <= 20
            && gruppe.All(c => char.IsLetterOrDigit(c))
            && gruppe.Any(char.IsLetter);
        return brauchbar ? gruppe : string.Empty;
    }

    /// <summary>
    /// F-M1194 / F-M1203: the quality marks a release name carries — resolution, then the source,
    /// then the codec. Only what really stands there is taken; nothing is guessed.
    /// </summary>
    /// <param name="releaseName">The release name.</param>
    /// <returns>The marks in the order resolution, source, codec.</returns>
    public static System.Collections.Generic.IReadOnlyList<string> QualityMarks(string? releaseName)
    {
        var marks = new System.Collections.Generic.List<string>(3);
        if (string.IsNullOrWhiteSpace(releaseName))
        {
            return marks;
        }

        string? aufloesung = null;
        foreach (string kandidat in new[] { "2160p", "1080p", "720p", "480p" })
        {
            if (releaseName.Contains(kandidat, StringComparison.OrdinalIgnoreCase))
            {
                aufloesung = kandidat;
                break;
            }
        }

        if (aufloesung != null)
        {
            marks.Add(aufloesung);
        }

        // F-M1203: the source token sits between resolution and codec, exactly as scene releases carry it.
        // Longer forms are tested first so "WEB-DL" is not swallowed by "WEB".
        string? quelle = null;
        foreach (string kandidat in new[] { "WEBRip", "WEB-DL", "BluRay", "BDRip", "HDTV", "DVDRip", "REMUX", "WEB" })
        {
            if (releaseName.Contains(kandidat, StringComparison.OrdinalIgnoreCase))
            {
                quelle = kandidat;
                break;
            }
        }

        if (quelle != null)
        {
            marks.Add(quelle);
        }

        foreach (string kandidat in new[] { "AV1", "x265", "x264", "HEVC", "H264" })
        {
            if (releaseName.Contains(kandidat, StringComparison.OrdinalIgnoreCase))
            {
                marks.Add(kandidat);
                break;
            }
        }

        return marks;
    }

    /// <summary>
    /// F-M1193: the release name in the shape a file name may carry — dots between the parts, nothing
    /// but letters, digits, dots and hyphens. Returns the empty string when nothing is left.
    /// </summary>
    /// <param name="releaseName">The release name of the run, as it read it.</param>
    /// <returns>The usable base, or the empty string.</returns>
    public static string ReleaseBase(string? releaseName)
    {
        if (string.IsNullOrWhiteSpace(releaseName))
        {
            return string.Empty;
        }

        var bau = new System.Text.StringBuilder(releaseName.Length);
        foreach (char c in releaseName.Trim())
        {
            bool behalten = c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-';
            if (behalten)
            {
                bau.Append(c);
            }
            else if (bau.Length > 0 && bau[^1] != '.')
            {
                // A space, a bracket, an underscore — every separator becomes ONE dot.
                bau.Append('.');
            }
        }

        string roh = bau.ToString().Trim('.', '-');
        return roh.Length == 0 ? string.Empty : roh;
    }

    /// <summary>
    /// F-M682: the language list of a request in the spelling of a source — via that source's own
    /// language bridge, never via a second table.
    /// </summary>
    /// <param name="codes">Our ISO codes.</param>
    /// <param name="map">The language bridge of the source.</param>
    /// <returns>The translated codes in the order of the request; unknown ones drop out.</returns>
    public static IReadOnlyList<string> MapLanguages(IEnumerable<string>? codes, Func<string, string?> map)
    {
        var ziele = new List<string>();
        foreach (string code in codes ?? Array.Empty<string>())
        {
            if (map(code) is { Length: > 0 } ziel && !ziele.Contains(ziel, StringComparer.Ordinal))
            {
                ziele.Add(ziel);
            }
        }

        return ziele;
    }

    /// <summary>
    /// F-M682: the language of a candidate in our spelling — the source names its code,
    /// the boundary passes it on in ISO 639-2.
    /// </summary>
    /// <param name="code">The code of the source.</param>
    /// <param name="map">The language bridge of the source (code of the source → ISO 639-2), when there is one.</param>
    /// <returns>The ISO code in upper case, or the source's code in upper case.</returns>
    public static string CandidateLanguage(string? code, Func<string, string?>? map = null)
    {
        // F-M908: the source's bridge too delivers a spelling that only the canon makes —
        // tvsubtitles names the bibliographic form (GER, FRE, CHI), and a store with GER next to
        // DEU carries two truths. What the bridge says therefore goes through the same conversion
        // as a raw code; only when the canon does not know it does it stay as is (F-M798: a
        // valid code for the wrong language is worse than none — so nothing is guessed here,
        // at most it is passed through unchanged).
        if (map?.Invoke(code ?? string.Empty) is { Length: > 0 } gemappt)
        {
            return (Language.LanguageMapper.Canonical(gemappt) ?? gemappt).ToUpperInvariant();
        }

        return IsoLanguage(code);
    }

    /// <summary>
    /// F-M682: the number a source names in an answer to a brake, in seconds.
    /// </summary>
    /// <param name="status">The HTTP status of the attempt.</param>
    /// <param name="resetUtc">The deadline of the source, when it named one.</param>
    /// <param name="clock">The run's clock.</param>
    /// <returns>RateLimited at 429, otherwise the matching fault — or null on success.</returns>
    public static SourceFaultInfo? FaultForStatus(int status, DateTime? resetUtc, TimeProvider clock)
    {
        if (status == 429)
        {
            return SourceFaultInfo.RateLimited(SecondsUntil(resetUtc, clock), "HTTP 429");
        }

        if (status is 401 or 403)
        {
            return SourceFaultInfo.AuthFailed("HTTP " + status.ToString(CultureInfo.InvariantCulture));
        }

        if (status is 404 or 410)
        {
            return SourceFaultInfo.NotFound("HTTP " + status.ToString(CultureInfo.InvariantCulture));
        }

        if (status >= 500 || status == 0)
        {
            return SourceFaultInfo.Transient(status == 0 ? "no answer" : "HTTP " + status.ToString(CultureInfo.InvariantCulture));
        }

        return null;
    }
}
