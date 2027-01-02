# SR — Subtitle Sources

This area governs how subtitle sources are registered, queried and kept apart so that the pipeline treats every source through one shared contract and per-source evidence.

## SR-01 — Source Registration and Capabilities

The pipeline discovers every attached subtitle source through a single registry and communicates through one shared contract. Each source declares its own capabilities — search, fetch, upload, title creation, quota and short name — so the pipeline asks only for capabilities and never branches on source names. Precedence is configured per direction and applies identically to all files. The minimum attachment covers search, fetch and duplicate check; upload and title creation are optional.

**Why** — because hard-coding a source name in the pipeline creates two competing truths and breaks the single contract.

**Details** —
- Capabilities declared by each source: search, fetch, upload, title creation, quota, short name.
- Minimum scope of an attached source: search, fetch and duplicate check.
- Precedence is a per-direction setting.
- A source without a declared capability is never called for that capability.
- The short-name field is empty by default, meaning "take the full key".

## SR-02 — Isolated Source Failure

When a source reports an error, the remaining sources continue their work for the same file. The failing source receives a verdict with a written reason, and its evidence for that track stays open. Failure of one source never stops another source from being asked or from keeping its own evidence.

**Why** — because a source outage must not silence every other source for a file.

**Ohne Test** — Covered only in live multi-source runs; no test isolates a single-source failure while the others continue.

**Details** —
- A failed source writes a verdict with a reason.
- Its evidence stays open while other sources keep working.

## SR-03 — Evidence per Track-Source Pair

Evidence is keyed by the pair of track and source, so one track holds one independent evidence entry for every attached source. A write for one source replaces only that source's evidence and leaves every other source untouched. A verdict that a track exists at one source sets only that source's evidence; the same track remains open for all other sources.

**Why** — because each source must be able to catch up or finish independently without deleting another source's state.

**Ohne Test** — Bound by the data-model tests (`ST-12_T`, `ST-20_T`), which assert per-track, per-source evidence keys.

**Details** —
- Key: track + source.
- N attached sources produce N evidence entries per track.
- Entries of a source that is not attached stay readable and are not deleted automatically.

## SR-04 — Format Migration

A data-format change builds the new file next to the old one and switches to it only after line counts and source evidence match. The predecessor file is kept permanently as a fallback and is never deleted automatically. A build that has no takeover path creates an empty plugin database, leaves the predecessor untouched, and names the predecessor file in one line.

**Why** — because a failed migration must fall back to a working file without schema repair.

**Ohne Test** — Database migration behaviour; the safe fallback path is exercised by format-migration integration runs, not a unit test.

**Details** —
- New file is created beside the old one.
- Switch criteria: line counts and source evidence agree.
- Predecessor is kept permanently; going back is a file swap.
- No takeover path → empty plugin database.

## SR-05 — Season Packs

A season pack exists once per source, language and variant, stored in a row keyed by source as well as by season, language and variant. The pack is built during the full run by the same collector, without a precheck, using one slot per pair that serves both sources at the same time. Upload marks count only for the source that set them. A season archive that the site does not offer is never remembered in stock or in a wish list.

**Why** — because per-source storage and a single collector prevent double work and false inventory.

**Details** —
- One slot per pair serves both sources; members are collected once, and from them both packs arise.
- The pack switch is the source's "Packs" capability; the endpoint itself has no second switch.
- tvsubtitles.net has no season archives, so none are stored or remembered.
- Episode filenames inside the zip carry season and episode number.
- `hi` is set only when the whole pack is SDH; HI and non-HI are never mixed.
- An arrival run builds no library pack.

## SR-06 — Refused Packs

When a source refuses a season pack, the refusal is written into the pack row with reason, timestamp and content fingerprint, and the source stays closed as long as the season signature is unchanged. The pack phase reports such a skipped pair in exactly one line that names the reason rather than a missing identifier. The stored verdict is shared between the plan and the collector; content verdicts are reached once per pair, while source gates are applied per source.

**Why** — because a stored refusal must stop repeated unpacking without hiding the reason behind a second log line.

**Ohne Test** — Bound by the `seasonpack` suite (`ST-22_T`), which checks pack refusal storage and the one-line report.

**Details** —
- Refusal row stores reason, date (`RefusedAt`) and fingerprint of the content.
- Same fingerprint → pair is skipped with one line naming the reason and date.
- Changed content has a different fingerprint and is tried again.
- Success clears the refusal; the refusal clears evidence.
- Resetting a single file from the GUI lifts the season's rejection for that source.

## SR-07 — Explicit Source Arguments

Every pack method, pack-key builder and upload gate takes its source argument explicitly and has no default value. The early film gate also asks the movie-subtitles source. A forgotten or omitted source can therefore never silently fall back to another source.

**Why** — because a default source silently misroutes writes and questions to the wrong source.

**Details** —
- Mandatory `source` argument at: `RecordPack`, `RecordPackRefusal`, `GetPack`, `HasPack`, `PacksInSeason`, `PackKey`, `SeasonPackCoordinator.UploadAsync` and `UploadGate.Decide`.

## SR-08 — tvsubtitles.net Season Fetch

tvsubtitles.net is fetched as one season ZIP per series, season and language, before any single-episode fetch for that source. Regular and HI entries are kept separate from the same ZIP. The order of sources follows the GUI; within tvsubtitles.net the steps are season ZIP, single entry, HI.

**Why** — because one ZIP per season replaces many per-episode fetches and keeps variants apart.

**Ohne Test** — Bound by the `tvsubtitles` suite (`TM-10_T`), which drives the season ZIP and the regular/HI split.

**Details** —
- One fetch per series, season and language replaces one fetch per episode.
- HI entries are separated inside the same ZIP.
- The three internal tvsubtitles.net steps are exposed in the GUI order.

## SR-09 — Track Positions and ffmpeg Errors

Track positions are counted only from subtitle tracks that lie inside the media container; external subtitle files beside the media file are not included. A failed ffmpeg pass is recorded as a circumstance of the run with a reason, not as a content verdict, and each empty position is followed up individually.

**Why** — because a tool failure must not be stored as if the track itself had no text.

**Details** —
- ffmpeg exit code 0 means "this track has no text".
- ffmpeg exit code ≠ 0 means the pass went wrong and each position is followed up individually.
- On an unclear outcome `LastFillInconclusive` is set and no marker is written.

## SR-10 — Source-Keyed Archive Cache

The archive cache is keyed by source, so the source that delivered a cached file is part of the cache key rather than stored in the file area. The same cache structure, lifetime and size fields apply to every engine, with a separate key per source.

**Why** — because each engine must cache independently without sharing or overwriting another source's archive.

**Ohne Test** — Bound by the `archivecache` suite (`CF-22_T2`), which asserts source-keyed cache storage.

**Details** —
- Same cache with same lifetime and size fields for every engine.
- Separate key space per source.

## SR-11 — Refetch and Postprocessing

A refetch fire is postponed while an upload postprocessing deadline is open or an upload postprocessing is running, exactly as it is when a run lock is occupied. Any finished upload sets the postprocessing anchor.

**Why** — because a refetch must not run before postprocessing has finished.

**Ohne Test** — Covered by scheduler/postprocessing tests (`UP-27_T`, `RS-13_T`); exact deferral timing is visible only in operation logs.

**Details** —
- The postprocessing anchor is set to run end plus `UploadPostprocessDelayMinutes` (default 30).
- The last finished upload wins the anchor value.

## SR-12 — Account Ledger Contract

Each source with an account exposes a second, narrow account-ledger contract beside the four main jobs. The contract has exactly three tasks: list the source's own open submissions, list its published submissions, and withdraw a submission. Pipeline bookkeeping uses this contract outside the catch-up too, working with neutral fields: both handles, name, year, season, episode, UTC moment and a uniform language spelling.

**Why** — because account activity must be separated from the core pipeline and handled through a uniform boundary.

**Details** —
- Exactly three tasks: list own open submissions, list published submissions, withdraw a submission.
- A submission carries two handles: the withdrawal handle and the published-entry handle.
- States are open, accepted and rejected.
- Only sources with their own account fulfil this contract.

## SR-13 — Source Inquiry and Live Quota

Every source exposes a third, narrow inquiry contract with exactly one task: report how the source stands. The source sets its own key, label, light, access-deposited flag and plain text; the caller paints only what comes back. The live quota is part of the inquiry, not of the account-ledger contract or the send job.

**Why** — because reachability and quota are source-specific facts that must be read live from the source itself.

**Details** —
- One task: how the source stands.
- The source reports: key, label, light, access-deposited flag, plain text.
- Only sources whose capabilities promise a quota are asked for one.
- A source without an account answers "I keep no quota" instead of inventing numbers.
- Quota outcome: free, exhausted or unreadable, with limit, remainder and reset moment.

## SR-14 — Title Creation in Send Job

Title creation — searching for the site's own film or series identifier and creating the title if it is missing — belongs to the send job and never to a lookup that reads the plugin database. The send job carries the title, year and stored record identifiers, reports the outcome neutrally, and performs a dry run only when asked; a dry run creates nothing and decides no pair.

**Why** — because the source boundary must own its site's title logic while the pipeline owns the stored identifiers.

**Details** —
- Outcomes reported neutrally: ready, created, created without a readable identifier, title already exists without identifier, not findable, not askable.
- The pipeline passes the stored identifier and writes the new one; the source never reads or writes the plugin database.
- A dry run answers "not askable" and closes no pair.

## SR-15 — Language Mapping at Source Boundary

Each source declares which languages it accepts and in which code. Language values returned by a source pass through the same canonical mapping that raw codes pass through, so every source uses its own bridge and the result is canonicalised. A field's visibility condition is expressed in the language of that field: toggle fields check `true`/`false`, secret fields check `set`/`not set`.

**Why** — because mixing site codes, canonical codes and wrong condition vocabulary silently hides candidates and switches.

**Details** —
- Three states for a source's language list: supported languages, open without a list, and unknown key.
- An empty list is not a valid state.
- The source's bridge result passes through `LanguageMapper.Canonical`; if the canonical mapper does not know it, the value stays unchanged.

## SR-16 — Name Normalisation

Names are normalised at input by one public function above the packages, and the same normalisation is applied before every comparison. Filename, archive entry, source-list entry and database row name all pass through this function. The normalised form is never stored; it is a reading aid, not a correction.

**Why** — because four different call paths preparing names differently made equality checks depend on the caller.

**Ohne Test** — Bound by the `textfold` suite (`ST-43_T`), which asserts one shared normalisation function for every comparison.

**Details** —
- Normalisation: fold, trim both ends, collapse inner whitespace to one space.
- Both sides of a name comparison are normalised via the same function.
- Unicode normalisation in the runtime-environment sense is forbidden.

## SR-17 — Authenticated Plugin API

No route of the plugin API answers an anonymous caller. Reading routes require a signed-in user; writing and deleting routes require the administrator role. The connection address is never used as an authorization policy. No route carries `AllowAnonymous`.

**Why** — because diagnostics, controls and state-changing routes must not be reachable without authentication.

**Details** —
- Writing/deleting routes include: Stop, Resume, Reset, ResetPath, Restore, StatsReset, PostprocessUploads, CountMySubtitles, AdoptUploads and the single-source write route.
- The address-based policy `LocalAccessOrRequiresElevation` is not used.

## SR-18 — Fetch by Search Handle

Every fetch uses the search handle from the search result and never the raw address of the candidate. The candidate carries the handle as its own field, and all fetch paths — main search, side source, additional source and container member — read it. The address is kept only as a fallback for legacy clients.

**Why** — because using a page address as an identifier silently downloads the wrong file.

**Details** —
- The candidate has its own handle field.
- A page-style address (`…/subtitles/<id>`) is allowed only where it fails loudly with HTTP 406.

## SR-19 — Frame Rate Conversion

A deviating frame rate is converted when the source reports that capability and rejected only when it does not. The pre-fetch check asks the source capability `CanConvertFramerate`, never the source name, and passes both the input and output frame rates with the fetch request. OpenSubtitles.com accepts `in_fps` and `out_fps` and stretches the cues on the server; sources without the capability keep their old rejection path and log `FPS reject`.

**Why** — because a server-side conversion is a source capability, not a special case for one source, and a wrong rate must never silently download the wrong timing.

**Details** —
- `CanConvertFramerate` is declared by the source.
- The pre-fetch tolerance check marks the candidate and supplies `SourceFetchRequest.InFps/OutFps`.
- Sources that cannot convert still reject deviating frame rates.
- The log distinguishes `FPS convert` from `FPS reject`.

## SR-20 — OpenSubtitles.com Configuration and Reachability

OpenSubtitles.com separates key reachability from account figures and names its refusals. A rejected consumer key answers with `uploads_not_enabled` and is reported as a named rejection, not a network failure. Before a run, an empty upload probe tests key clearance and reaches the status light. The key alone is enough for search and fetch; only an account enables quota figures. A stored secret is cleared only when the field is sent as an explicit empty string.

**Why** — because 401/403 must not look like transient failures, and deleting a credential must be an explicit act.

**Details** —
- `uploads_not_enabled` is translated to `Rejected` with the source's own message.
- `OpenSubtitlesClient.CheckUploadPermissionAsync` sends an empty upload request to read key clearance.
- Without an account the status reports `reachable · no account` and the quota line says `no account: nothing to count`.
- `null` leaves a secret unchanged; `""` deletes it.
- The login light is always a fresh sign-in and is never cached.

## SR-21 — OpenSubtitles.com Upload and Download Markers

OpenSubtitles.com writes upload marks like every other source, searches the file hash first on both films and episodes, and keeps its own origin key. The upload path sets `osUploadId`/`osUploadedAt`. The series search order is hash → IMDb → TMDb → name, with hash on the first step for both media types. The origin `os` is stored as itself, not mapped to another source. The login light is never cached; the two help texts mention only the field and the account origin.

**Why** — because OpenSubtitles.com must not re-send already-uploaded subtitles or store its downloads under another source's row.

**Details** —
- `MarkColumns`, `MarkEmbed` and `MarkSidecar` carry the `os` switch.
- The series path uses `moviehash` first, with a TMDb fallback for the parent series.
- `SourceStore.SourceNameOf` maps `os` to itself and also accepts `opensubtitles`.
- `osDownloadId` is written to the sidecar position.
- The key help text is `Key from your opensubtitles.com account page.` and the login help text is `Login of the opensubtitles.com account.`

## SR-22 — Throttling and Quota per Source

API pacing and consumption quota are two independent limits, enforced per source across all its endpoints. Each source has its own status row and quota bars built from its own statement. A 429/406 naming a deadline is waited out and delegated to a recovery fire at the time the answer names. Every source logs every request in two lines without the query string.

**Why** — because a single shared limit or missing logs hide which source is exhausted and when it will be usable again.

**Details** —
- `ExternalApiPacer` sits in `ScribeApiClient.NewHttpClient` and applies to every engine.
- Quota is read per source key (`QuotaAsync(key, forDownload: …)`).
- Rate-limited responses delegate through `DelegateSourceRateLimitAsync` with the deadline from `reset_time_utc`, headers or body text.
- `SiteTrace` writes `API call` and `API response` lines; the query string is stripped before logging.

## SR-23 — Quota States and Their Meaning

A source's counters are read before its HTTP status code is judged. An hourly or API quota is not a content verdict. A 429 body that names `daily_limit`, or a daily limit with an empty search pot, is treated as a rate-limited receipt with a deadline. Day and hour resets follow the source's own statement; the hour does not judge the day. Not-found, error and not-available produce distinct reactions. The fallback ladder runs for variants too. A stored season container counts as `saved` both in the closing line and for the library refresh.

**Why** — because mixing up rate limits, content verdicts and missing subtitles creates wrong recovery fires and hides real progress.

**Details** —
- Hourly quota exhaustion skips the source for the run but writes no verdict.
- `daily_limit` in the body triggers a single quota read and a `RateLimited` outcome naming the spent pot.
- `not available` means the source was not asked; `not found` means it answered with nothing; `error` means a 5xx/429 without confirmed quota exhaustion and costs one strike.
- The variant search (`hi=1`) runs through the same source ladder.
- Season-pack downloads add to `SeasonPacksDownloaded`; the closing line and refresh count them together with `Downloaded`.

## SR-24 — Recovery Fires and Strike Ladder

Three transient failures within sixty seconds put a source on a forced pause of `JobSpacingMinutes`, after which it returns with a clean strike count. A source's participation light counts a direction only if the source declares that capability. Arrival cycles never set recovery fires. A recovery fire uses the reset reported by the source that sent the 429, plus jitter, and only the sources that exhausted a quota are re-asked. For subsource.net, an empty hour schedules its own fire on the next full hour plus 5–35 minutes.

**Why** — because a transient overload must not silence a source for the whole run, and recovery must follow the source that actually ran out, not a global guess.

**Details** —
- Strikes are counted in a sliding 60-second window.
- The third strike sets `_pauseBis` to `now + JobSpacingMinutes`.
- `participates` is true only for directions the source has (`CanUpload` / `CanDownload`).
- `ScheduleRecoveryFire` exits during an arrival cycle; scheduled runs set the fire.
- Recovery fires remember the source set in `downloadSources`/`uploadSources` and pass it to `TakeFiredScope`.
- Daily limits vote the maximum reported reset first, then add 30–240 minutes jitter once.
- subsource.net's empty hour uses the next full hour + 1 h as anchor, then 5–35 minutes jitter.

## SR-25 — Advertisement and Credit Strip

Banner and credit lines from the aggregator sites are removed before the QA gates. The patterns are stored in the editable setting `DownloadBannerPatterns`, loaded once at startup, checked against both cleaned and raw cue text, and reported per file. The default list covers `tvsubtitles.net`, `moviesubtitles.org`, `addic7ed.com` and `f2m.top`.

**Why** — because site branding must not be treated as subtitle content and must be editable without a code change.

**Details** —
- `PrepareFetchedBytes` calls the banner filter before the gates and before checksums.
- A regex per line matches the host name in the cue text.
- Invalid patterns are skipped individually; an empty setting means nothing is stripped.
- The log line names the count of removed cues per file.

## SR-26 — Foreign Format Conversion and Source Logging

Foreign subtitle containers are converted to SRT before any QA gate sees them. subf2m.co is searched only by IMDb id. When a film appears twice, the fuller slug is tried before the empty hull. Download statistics report the reasons candidates were discarded. Every engine logs through the plugin's single trace channel. A run reports its own allocation, live heap and working set on the Debug level.

**Why** — because unrecognized formats, ambiguous pages, silent logging and missing cost data make the pipeline hard to verify.

**Details** —
- `PrepareFetchedBytes` converts ASS/SSA, MicroDVD, WebVTT and single-entry archives to SRT.
- The MicroDVD conversion requires a frame rate from the header or filename.
- subf2m.co search uses the IMDb id only; the name is used only to order candidate slugs.
- `DownloadRunSummary.Reject(reason)` keeps a tally per reason.
- Engines use `SourceEngineContext.Trace` instead of direct `LogInformation`.
- The run writes one Debug line with `Alloc`, `Heap` and `Ws` in MB.

## SR-27 — Namesakes, Bad Candidates and Scan Stop

A namesake series whose start year differs from the requested year is not reused. A burned (skipped) candidate records the source it came from, and a report order is queued only for a source that has a report channel. The done-exit before extraction asks the track and the loose sidecars, not the pair alone. A scan that survives a plugin restart stops after the currently running item.

**Why** — because wrong-year matches, misattributed reports and early exits block real work, and a restarted host must not throw away half the library.

**Details** —
- tvsubtitles.net and addic7ed check `FromYear` against the requested start year.
- `QaFailTracker.RecordSkippedCandidates` takes the source as a mandatory argument.
- `QueueReport` checks `ReportsBroken` and `CanReport`.
- The pre-extraction terminal check uses `OpenPositionsFor` per source per track.
- `ScribeScanStop` is signalled on `Dispose()` and reset on construction; the scan loop breaks before the next item.

## SR-28 — Source Status, Findings and Menu

Each source has its own status row built from its own statement. A source that did not answer is no verdict. A stored timestamp that cannot be parsed is recorded as a finding but does not kill the run. The pack row leads and carries the season signature version. The plugin has its own entry in the administration menu. Measured findings survive the run for 65 days in their own database. The run button reports the server's reason and HTTP status instead of `unknown`.

**Why** — because status, findings and UI must keep working across restarts and bad data.

**Details** —
- The status endpoint builds one row per source from `ISourceStatus`.
- `MarkSearched` records which sources were asked; `IsDue` compares the set to today's order.
- `UtcGuard` clamps out-of-range offsets and reads them as UTC.
- `RecordPack` writes the member signature; `HasPack` ignores the verdict when the signature changes.
- `PluginPageInfo` registers `Sub Scribe` under `Plugins` in the main menu.
- `sub-scribe-reports.sqlite` holds pending and reported findings with a 65-day retention.
- The run button reads the full response text and reports `reason`, `error` or `HTTP <status>`.

## SR-29 — Engines in Catalog and UI

Every engine is listed in the catalog under its canonical name and key, with its access route, its seat in the default order, its entry in `manifest.json` and `README.md`, and its own row in the connection block.

**Why** — because a source that is wired but not catalogued or visible is not operational.

**Details** —
- Registry seats define the default order: subsource, subf2m, addic7ed, tvsubtitles, yts, moviesubtitles, subdl, opensubtitles, wyzie.
- The display name, tab label and status row use the canonical name (`subsource.net`, `opensubtitles`, `yts-subs.com`, etc.).
- `manifest.json` and `README.md` list each engine with its required key and help text.
- The status stream and the classic status page both draw one row per engine.

## SR-30 — Source Order Read Before Drawing

The default source order starts with subsource.net and follows the registry seats. Any operator-defined order is read from the stored configuration before lights, bars and rows are drawn. The connection block, the quota bars and the run list all follow that order.

**Why** — because the page must draw the operator's order, not a hard-coded fallback that overwrites itself on every page reload.

**Details** —
- `SourceRegistry.Seats` is the single source of truth for the default order.
- `SubdlSyncConfig.config.SourceOrderList` is populated before the UI renders.
- The connection block draws sources in seat order.
- Quota bars are drawn in `SourceOrderList` order, falling back to seat order.
- Changing the order with the arrow buttons updates the saved list immediately.

## SR-31 — Missing Key Declines Before Request

A source that needs an API key declines before any network request when the key is missing. OpenSubtitles.com requires both an API key and an account for every call; missing either makes the status yellow and reports `not configured — API key and login required`.

**Why** — because a request that is guaranteed to fail must not cost a strike or a quota point.

**Details** —
- Engines check the key in `SearchAsync` and `FetchAsync` before calling the site.
- opensubtitles.com `CanSearch`/`CanFetch` require key and account.
- The status line reads `not configured: API key and login required`.
- The free-anonymous mode is removed.

## SR-32 — Capability Switches per Source

Each source declares its own capabilities: pack retrieval, subtitle upload and broken-subtitle reports. Each capability has a dedicated switch on the source card. A source without an upload route carries no upload marker, and a source without a report route carries no report switch.

**Why** — because offering a switch for a route that does not exist hides real configuration and creates false expectations.

**Details** —
- `CanOfferSeasonPacks` controls the `Packs` and `Prefer season pack` switches.
- `CanUpload` controls the upload switch and the upload marker columns.
- `CanReport` controls the report switch.
- `CanQuota` controls whether quota bars are drawn.
- wyzie.io has no upload route and therefore no upload switch or marker.
- moviesubtitles.org has a report route and therefore a report switch.

## SR-33 — Broken-Subtitle Report Outcome

A broken-subtitle report carries the outcome and the reason that explains it, and the report text names no account. The reason is chosen from the concrete failure — missing identifier, missing category, missing report text, HTTP status with body, non-JSON answer, missing confirmation page — and a generic fallback is used only when none of these apply.

**Why** — because a report message must say why it failed without mixing in credentials that the receiving site already has or does not need.

|**Details** —
- Outcomes: missing identifier, missing category, missing report text, HTTP status/body, non-JSON answer, missing confirmation, generic fallback.
- No account name appears in the report text, even when the source requires a login.
- Outcome and reason are logged with the report.

## SR-34 — Shelf Before Fetch

Every fetch of a page, a parsed answer or an archive passes through the shared shelf before it leaves the plugin. The shelf is keyed by capability — page, parsed answer or archive — rather than by source name, reports its hits, misses and writes at the normal log level, and holds parsed answers alongside season pages and single subtitles.

**Why** — because caching by source name scatters the same concern across private stores and hides whether the cache is doing anything.

|**Details** —
- One shared shelf for pages, parsed answers and archives.
- Key is the capability/category, not the source name.
- HTML and JSON sources share the same shelf concept.
- Hit, miss and write are logged at normal level.
- addic7ed `ResolveAsync` (redirection) is excluded because it is not a page.

## SR-35 — Shelf Entry Naming and Stored Find Counting

A shelf entry is stored under a platform-independent file name and holds the parsed answer for HTML and JSON sources alike. A stored find — whether from a single subtitle or a season archive — always counts as a find in the run summary and triggers a library refresh.

**Why** — because platform-specific characters in file names break cross-platform installs, and a find that came from a pack must not look like zero work.

|**Details** —
- File names allow letters, digits, `-`, `_` and `.`; everything else is replaced by `_` plus a short hash of the original key.
- The parsed answer is stored, not the raw body (TMDb identifier facts are the exception).
- Season packs count in their own counter and also contribute to the refresh decision.
- A verdict of "no significance" does not remove the file from the saved count.

## SR-36 — Coalesced Keys and Duplicate Prevention

A search key is asked only once per run: concurrent workers with the same key wait for the first answer instead of duplicating the request. A find whose text matches an existing corrected or reserved file by checksum is not written again, and every hit list carries a durable source slug so the source can be recognised later. In addition, a second candidate for a pair that already holds a fitted sidecar in slots `01–49` is refused before it can claim the next free slot, because the fitted slot itself is evidence that the pair is settled (DL-33).

**Why** — because duplicate requests burn quota, duplicate files waste slots, a numeric identifier without a source can block the wrong candidate, and a different checksum must not bypass the rule that one fitted file per pair is enough.

|**Details** —
- One in-flight request per key; late callers share the result.
- Content checksum is compared against existing corrected and reserved files.
- A reserved original is kept only if its content differs from the corrected file.
- The hit list carries the source slug, not only a numeric id.
- A fitted sidecar in slots `01–49` closes the pair even when a later candidate carries different bytes; the refusal is logged as "one copy per pair".

## SR-37 — Per-Series Caching

Series numbers, season pages, series lists and year lists are held per series or per source list, each for a configured lifetime; the moviesubtitles letter list precedes a title search. Every run prints the shelf state per area so the operator can see what is cached.

**Why** — because resolving the same series or list once per episode multiplies minutes of network time across a season.

|**Details** —
- Series id facts are cached per source, name and year.
- tvsubtitles series list and year list, addic7ed season page, and moviesubtitles letter/movie lists are cached for one hour.
- The letter list is tried before a title search at moviesubtitles.
- Shelf state is printed per area on debug.

## SR-38 — Wyzie Quota Window and Probe

The wyzie day key is checked once per quota window; a fresh failure is treated differently from an open question, and two empty answers for a title in one run stop further questions for that title. The reset ping fires at window start plus five to ten minutes only when the key is due, and a probe hangs on the calendar day rather than the reported reset time.

**Why** — because wyzie's daily counter does not roll over until a billed request occurs, so a passive reader would otherwise wait forever.

|**Details** —
- Probe state is stored before the probe request and is cleared only on a new `reset_at`.
- The reset ping is scheduled at window start + 5..10 minutes, only if quota is exhausted.
- Two empty answers close the title for the run; a find resets the counter.
- Fresh failure and open-question states are distinguished.

## SR-39 — Wyzie Search Consolidation

One wyzie question covers both HI and non-HI sides, the target languages travel comma-separated in a single request, and a whole-season answer is available through the pack switch. Names or filenames that the source never sees are kept out of the cache key.

**Why** — because wyzie bills per library, not per language, and a pack answer costs one search while per-episode questions cost many.

|**Details** —
- `SearchSweepsBothHiSides` — HI filtering happens after the single answer is returned.
- All target languages are sent as one comma-separated parameter.
- Season-wide search is enabled by the pack capability and cached per language/season.
- Filename is dropped from the key when the source searches by identifier.

## SR-40 — Quota Bar Truth

Download marks are written per source. Every quota bar names the window and the reset day only when the source states them. An unreadable quota still keeps its row with the reason shown. Each bar shows the truth of its own pot — a spent hour does not colour the day row.

**Why** — because invented units or inherited colours from another pot make the GUI lie about why a source is stopped.

|**Details** —
- Window name comes from the source's answer; nothing is invented.
- Unreadable numbers keep the row and show the reason.
- Day and hour rows are independent.
- The reset day is shown when the reset falls on another calendar day, in the page's date format.
- Each source draws its own frame as its answer arrives.

## SR-41 — Rate Limit and Skip Semantics

Rate limits bind every source through the shared HTTP pacer. A source whose quota is spent is skipped instead of searched or rejected, and a zero-hit answer is a normal answer rather than a fault. A minute quota waits out the reset window plus a small jitter, and three unanswered attempts within sixty seconds silence a source for the rest of the run. No reject follows an unfetched question.

**Why** — because a quota wall, a network miss and a content rejection are three different things and must not be logged as one.

|**Details** —
- Global pacer and per-source quota checks apply to every source.
- Spent quota → Skip, not Reject.
- No request made → Skip, not Reject.
- Three misses in 60 s → source is silent for the rest of the run.
- Zero hits is a normal answer with status and hit count.

## SR-42 — Per-Source Quota Display

Quota bars are fetched and drawn per source as each answer arrives. Each bar shows the net amount the source reported, sits inside its own source frame, and a pending recovery fire is shown on the worker row alone, only once.

**Why** — because a slow source must not blank the whole status block, and the recovery time belongs to workers, not to the quota graph.

|**Details** —
- `GET /Plugins/SubdlQuota/Source?key=<source>` returns one source block at a time.
- The page draws placeholders in source order and fills each block when its answer arrives.
- The recovery fire is shown only in the worker list.
- No duplicate recovery line appears elsewhere.

## SR-43 — Tab Layout

The first tab is called Essential and is highlighted in red; the run gets its own Status tab. Status has three headings — Quota, Connections, Library directories — with no save control and the refresh button at the bottom. The tab bar uses a two-row grid, endpoint configuration precedes endpoint order, rows and headings keep their spacing, and bold is used as a single accent.

**Why** — because the previous single General tab mixed settings with status and buried the refresh button.

|**Details** —
- Tabs: Essential, Status, Download, Upload, Expert.
- Essential holds setup fields and source cards.
- Status holds quota bars, connection lights, worker list, statistics, library directories and refresh.
- No save button on Status.
- Essential spans the full first row; the other four tabs share the second row.
- Bold is restricted to outcome words, total lines, required markers and the small priority counter.

## SR-44 — Header and Setup

The run buttons Upload, Download and Stop sit side by side in one header above every tab, aligned with the tab edges. The setup block states its obligation once for both required fields, a changed non-secret setting is logged with its value, the status timestamp sits under the refresh button, and library rows and cards stay in English.

**Why** — because the operator must be able to start or stop a run from any tab and see what changed.

|**Details** —
- The run header is outside the tabs and visible on every tab.
- Buttons are in a three-column grid aligned with the tab grid.
- Setup (required) groups libraries, target languages and TMDb configuration.
- One line states: Empty = off: no libraries, no run; no languages, no download.
- Changed non-secret settings are logged with their value; secrets are logged only as set/unset.
- The status timestamp is below the refresh button.

## SR-45 — Pack Verdict

A pack verdict hangs on the file signature of the season. An embedded track is never treated as a download for pack decisions. The pack carrying a language is refused only when no track of that language is usable. A loose file is no upload candidate once stock knows it as a find. A find line locks every source while an upload receipt locks only its own.

For loose sidecars the same provenance rule applies via `SidecarsNeedWorkFor`: with `Relaxed reup protection` off, a known origin blocks every target; with the switch on, a fitted sidecar from a known origin may be uploaded to other sources, while same-source reup stays blocked. Unknown provenance and a find trace without origin stay open for every source. When no queued source still wants the sidecar under this rule, the pipeline skips it with a single TM-12 line.

**Why** — because packs and singles have different evidence; a download find should block pack uploads everywhere, but a successful upload to one source should still allow uploading to another, and a fitted sidecar may cross to another source when the operator accepts it. The sidecar check mirrors the embedded-track provenance rule so the seeder and the pipeline head make the same decision.

|**Details** —
- Pack verdict is stored with the season file signature.
- Embedded tracks do not count as downloads.
- Refusal is per language pack, not per single track.
- A loose file with any find/reject record is not uploaded anywhere as part of a pack.
- An upload receipt blocks only the source that issued it.

## SR-46 — Year Handling and Per-Episode Consumption

Each episode reports its own consumption during pack preparation. Series search uses the filename year before the production year; tvsubtitles requires the start year to match, and a namesake with another year is not a duplicate. The upload check reads the stored movie number first.

**Why** — because the wrong year makes the same title point to a different show or film, and a duplicate guard that ignores year creates false duplicates.

|**Details** —
- Per-episode log line: language, generated MB, outcome.
- Filename year takes precedence over production year for series search.
- tvsubtitles match requires start year == our year.
- A namesake with a different year is created, not rejected.
- moviesubtitles upload checks the stored movie id fact before searching.

## SR-47 — Parallel Status Lights

Each source status light is queried in parallel under its own time limit, so a slow or unresponsive source colours only its own row and never fails the whole status request.

**Why** — because one slow source must not paint every other source red or turn the page into an error.

|**Details** —
- Each source declares its own status timeout.
- Default 20 s; tvsubtitles 40 s; moviesubtitles and subf2m 25 s.
- Queries run in parallel with per-source cancellation.
- A timeout names the affected source only.
