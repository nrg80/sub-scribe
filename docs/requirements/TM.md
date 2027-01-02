# TM — TMDb, SubDL and tvst Identifiers and Endpoints

This area governs the mandatory and optional credentials, API endpoints, TMDb identifier resolution, source-specific upload and download behaviour, and the foreign-API shelf that caches answers on disk.

## TM-01 — TMDb key is mandatory, SubDL is optional

The TMDb API key is mandatory and a run refuses to start in either direction without it. SubDL credentials remain optional and a run passes that source over when they are absent. The plugin card states the default switch positions and the two required keys in the same sentence as what the plugin does.

**Why** — because reliable title resolution depends on TMDb, while SubDL can be skipped without breaking the rest of the run.

**Ohne Test** — Covered by `endpoints` startup checks and the `gui-structure` suite; the mandatory-key refusal is observed when a run starts without it.

**Details**
- Card text: `Sub Scribe brings SubDL.com to Jellyfin: it downloads missing subtitles for the languages and libraries you pick and uploads your own. Download is on by default; upload is off — enable at your choice. Requires a SubDL login and API Key plus a TMDb API Key.`

## TM-02 — Credentials live on the source card and are redacted in logs

Credentials live on each source's own card under `sources/<key>.json`; only the operator of that Jellyfin instance can read them there. The three legacy fields in the plugin configuration (`ApiKey`, `Username`, `Password`) remain as a fallback for inventories that do not yet have a card. Passwords, API keys and tokens are redacted before writing so they never appear in logs at any level, including Debug.

A source is ready when the fields of its card are set; when the card is missing, the old configuration field stands.

**Why** — because the source card is the only place the operator maintains accesses for each source, while the legacy fields keep old inventories working; plain credentials in logs would leak operator secrets.

**Ohne Test** — Bound by the `apiclient` suite (`TM-03_T`) and logging checks, which assert credentials are redacted in every emitted line; the source-card readiness is covered by the `sources` suite (`ST-27_T4`).

## TM-03 — SubDL and TMDb calls carry the integration name and a Bearer token

All SubDL API calls use `https://api.subdl.com` and name the integration with `client=other`. The HTTP agent carries the real plugin version, and TMDb calls carry the same agent. When SubDL credentials are configured, the email/password pair authenticates uploads through a Bearer token obtained from `/login`, and every later upload step carries that token.

**Why** — because SubDL requires the integration name and a valid token, while TMDb needs the same versioned agent for consistent identification.

**Ohne Test** — Bound by the `apiclient` suite (`TM-03_T`), which inspects the real HTTP headers, query string and Bearer token.

## TM-04 — Pacing and retry follow one layer-specific table

Pacing and retry follow a single layer-specific table. A failed queue item is retried across runs up to the configured maximum without backoff and is purged at the limit. A file transfer retries HTTP 429 or 5xx up to three attempts with 2 s then 4 s exponential backoff. A 429 that carries no rate headers and names neither `service_busy` nor `rate_limit` is treated as a server-level 429 anchored at next midnight. The reschedule budget is per UTC day and resets at the day roll-over. A respacing fire that carries an exact caller-computed time applies no jitter and logs only the respacing it applies without claiming a quota reset. A login that fails on a server error is classified rather than propagated raw.

**Why** — because layer-specific pacing and conservative classification prevent premature quota loss and noisy failures.

**Ohne Test** — Partially covered by `apiclient` / `endpoints` suites; the full layer-specific ladder is verified against fixtures.

**Details**
- Timeouts are retried in-transport three times with a doubling 1 s backoff.
- The server's retry hint with a 5 s floor applies on the login and transient paths.

## TM-05 — Identifier resolution is type-free and TMDb-authoritative

Identifier resolution is type-free and TMDb-authoritative for every upload. The type-neutral TMDb search is the first rung and its results are checked by year. Jellyfin identifiers are always tested against TMDb by title and year, with the year taken from the file name when it states one. The test also compares the file runtime against the TMDb candidate runtime, using the same `Runtime tolerance share` window that download QA uses, so a title+year hit with the wrong length cannot confirm the wrong identifier. For series items with known season and episode, the candidate runtime is the runtime of that episode from TMDb; otherwise the series' `episode_run_time` is used. When several candidates fall within the window, the one with the smallest absolute runtime difference to the file is chosen; ties keep the earlier TMDb hit. The IMDb identifier is mandatory per media type: a series item carries the series IMDb identifier together with season and episode, while a film carries the movie IMDb identifier. When a series detail answer leaves the IMDb identifier empty, the identifier is completed through the item's external identifiers. An IMDb identifier that TMDb cannot resolve is dropped. One entry method handles both paths, choosing by runtime availability.

**Why** — because wrong or mismatched identifiers would upload subtitles to the wrong title, so every identifier is verified against the authoritative source.

**Ohne Test** — Bound by the `moviesubtitles` and `endpoints` suites (`TM-14_T7`, `RS-01_T`), which correct Jellyfin ids against TMDb answers.

**Details**
- Resolution order: Jellyfin metadata as-is; TMDb id → IMDb via the TMDb REST API; TMDb title search; skip `no-imdb`.
- Episode IMDb identifiers are never used.

## TM-06 — The identifier quality gate runs before every search and upload

An identifier quality gate runs before every search and every upload without a UI switch. The gate validates Jellyfin's IMDb and TMDb identifiers against TMDb, fills missing identifiers and corrects conflicting ones so the request points at the right title.

**Why** — because automatic validation makes the TMDb key load-bearing and prevents misdirected searches and uploads.

**Ohne Test** — Bound by the `moviesubtitles` / `endpoints` suites (`TM-14_T9`, `RS-01_T`), where wrong Jellyfin ids are corrected before search and upload.

**Details**
- The gate is not an option; the previous quality-gate setting was read by no code path.

## TM-07 — Media kind and identity come from evidence

Media kind and identity come from evidence rather than from the library. For a download the file name decides type, title and episode. The seeder reads the media kind from the TMDb-corrected plugin database, with Jellyfin's type only as fallback. An identity check decides on the title-and-year pair rather than on a single identifier. When TMDb confirms the same TMDb id but provides no IMDb id, Jellyfin's existing IMDb id is kept. Nothing is corrected and nothing is deleted. Only when the TMDb id itself changes and the new TMDb hit carries no IMDb id is the old IMDb id dropped; a log line then notes that the IMDb id is missing.

**Why** — because Jellyfin may type an episode as a film or hold mismatched identifiers, so the actual file and TMDb-corrected data decide. Keeping an IMDb id next to a confirmed TMDb id is safe; keeping it next to a changed TMDb id would pair one title with another title's identifier.

## TM-08 — Search is narrowed to the one episode

A search is narrowed to the one episode by season and episode number. A search error never excludes the item but yields an open result.

**Why** — because without season and episode a season pack fills the page limit and hides matching releases, and an error must not silently drop the item.

**Ohne Test** — Bound by the `tvsubtitles` and `download` suites; season/episode narrowing is checked in the tvst parser tests (`TM-10_T`).

## TM-09 — Upload reports real source quality and frame rate

The upload reports the subtitle's source quality read from the file name and the item video's frame-rate code. The fixed literals `web` and `0` are not sent.

**Why** — because sending fixed values mislabels the release quality and discards the known frame-rate information.

**Ohne Test** — Bound by the upload-pipeline and `moviesubtitles` suites (the `moviesubtitles` suite and `TM-14_T10`), which assert real quality and frame-rate values.

**Details**
- SubDL quality values: `web`, `bluray`, `dvd`, `hdtv`, `cam`.
- The frame rate is read from the video for the download-side FPS gate and reused for upload.

## TM-10 — tvsubtitles.net uses the site's own pages and form

tvsubtitles.net is reached through the site's own pages; the site has no API. The upload posts `multipart/form-data` to `/add1.php` with `Referer /add.html`, in the site's field order, and the identifiers go in the comment field. The transport decodes nothing and decides on the bytes that arrived in either of the download endpoint's two answer forms.

**Why** — because the site has no API, so the plugin must follow the site's own pages and forms.

**Details**
- Download path: `/add.html` → `/tvshow-<id>.html` → `/tvshow-<id>-<season>.html` → `/episode-<page>.html` → `/subtitle-<id>.html` → `/download-<id>.html`.
- Upload fields: `tvshow`, `season` (1–22), `episode` (0–100), `lang`, `rip`, `release`, `comment`, `go`, plus `double` and `hi` only when applicable.
- The `comment` field carries only the TMDb and IMDb identifiers.
- The zip header check looks for `PK\x03\x04` to distinguish a direct archive from a waiting page.

## TM-11 — Endpoints are delivered by a switched catalog

One download endpoint and one upload endpoint exist per source. A catalog delivers only endpoints that are both switched on and wired. Both directions switch individually and the switches take effect in the run.

**Why** — because wired-in endpoints behind explicit switches prevent half-enabled sources from running.

**Details**
- Common interfaces: `IDownloadEndpoint`, `IUploadEndpoint`.
- Neutral models: `SubtitleQuery`, `SubtitleHit`, `SubtitlePayload`, `UploadTicket`, `EndpointAnswer`.

## TM-12 — Origin and reup protection prevent cross-source contamination

A downloaded subtitle carries its origin and the source's own identifier in the plugin database alongside four own identifiers, one per source and direction, that every files area writes at all four write points. By default, reup protection is **relaxed**: a fitted subtitle (slot 01–49 or an embedded/already-good track) from a known origin may be uploaded to any **other** source, while the same source and untouched originals (slots 51–99) stay blocked. The same rule applies to loose sidecars via `SidecarsNeedWorkFor`: a sidecar is open for a target source when its provenance is unknown, or when relaxed mode is on and the sidecar comes from a different source. Turning the `Relaxed reup protection` switch off restores the old strict rule: a known origin blocks **every** target. Unknown provenance and a find trace without origin are allowed everywhere. Season packs keep the strict rule regardless of the switch: a downloaded subtitle never joins a pack (UP-19).

**Why** — because tracking origin per subtitle prevents uploading a tvsubtitles find back to tvsubtitles, while still allowing a corrected subtitle to cross to another source when the operator accepts it, and keeping packs limited to the account's own uploads.

**Details**
- Origin values: `subdl`, `tvsubtitles`, `moviesubtitles`, `opensubtitles`, `os` or any source key registered by an engine.
- `OriginId` holds the source's own id, for example a tvsubtitles subtitle id or a SubDL entry id.
- Four identifiers: `ScribeDownloadId`, `ScribeUploadId`, `TvSubtitlesDownloadId`, `TvSubtitlesUploadId`, in `sidecars` and `embeds`.
- Relaxed mode allows a fitted candidate to reach other sources; same-source reup is still forbidden.
- Untouched originals (sidecar slots 51–99) are never cross-published, even in relaxed mode.
- The decision is made per target by `UploadGate.Decide` so a fourth or fifth engine needs no special-casing.
- For loose sidecars the pipeline also asks `SidecarsNeedWorkFor`; if no queued source still wants the sidecar under the relaxed/strict rule, it is skipped early with a TM-12 line.

## TM-13 — Upload state is tracked per source

Upload state is tracked per source in the mark matrix. A single closed mark of the target source for the same `(mediaHash, position, language, HI)` is enough to block a re-upload. It does not matter who created that mark or which content hash it rests on; origin is checked separately by TM-12. Remote duplicate detection compares the registry hash with SubDL's stored raw-file MD5 only when the canonical payload and the hash function describe the same bytes.

**Why** — because a global status would make an upload at one source settle the other, and hash comparison must be byte-for-byte valid.

**Details**
- A closed mark is any receipt row for the target source in `source_matrix`: a timestamp, a source id or an upload id.
- The already-uploaded question is scoped to `(mediaHash, position, language, HI variant)`.

## TM-14 — Sources are asked in configurable order

The sources form a configurable list of SubDL and the tvst family. Their order is configurable and the tvst family resolves to its endpoint by media kind. Both sources are asked in that order for downloads, uploads, the upload queue and the already-uploaded verdict. An empty or failing first source does not end the procedure and the second source gets its own attempt. Credential and quota checks follow only the sources actually in play.

**Why** — because a single source should not block the whole run, and checks must match the sources that are actually invoked.

**Details**
- `DownloadOrder` options: `SubDL first, tvsubtitles.net as fallback` and `tvsubtitles.net first, SubDL as fallback`.
- Default: `tvsubtitles.net first`.
- SubDL candidates are merged after the tvst list, not replaced.

## TM-15 — tvst series, language bridge and release field

The tvst series number is stored in the plugin database and a missing series is created with the TMDb title. The tvst upload's language check runs through a tvst-specific ISO-to-site-code bridge used nowhere else. The release field carries the release group rather than the file name and stays empty when the name names no group.

**Why** — because tvst needs its own series number, language mapping and release metadata to post correctly.

**Ohne Test** — Bound by the `tvsubtitles` suite (`TM-10_T`), which checks the ISO-to-site bridge, series lookup and release-group field.

**Details**
- Series lookup ignores case, treats `&` as `and`, allows flexible spacing and keeps a tight match.
- The release group is extracted from the file name; the field stays empty when none is present.

## TM-16 — Missing titles are created on upload with a tight duplicate guard

A film or series missing on a source is created on upload under a tight duplicate-entry guard. The site's form and its answer are read at one or two proven markers. The new number is taken from the site's search rather than from the answer or a guessed highest id. The film page's rip value receives the quality from the release name before the form. A run logs which endpoint was asked and which source won. A found opposite-site number is written into the plugin database even without a known media hash.

**Why** — because creating missing titles requires reading the site's real response and avoiding guessed identifiers that would collide.

**Ohne Test** — Bound by the `tvsubtitles` and `moviesubtitles` suites (`TM-10_T`, `TM-14_T7`), which drive title creation and the duplicate guard.

**Details**
- Film upload `rip` must be empty or one of: `DVDRip`, `BluRay`, `BrRip`, `BDRip`, `HDRip`, `WEB`, `WEBRip`, `WEB-DL`.
- Series creation reads the answer at one proven marker; film creation reads it at two proven markers.
- The new id is taken from the site's search, never from the creation answer.
- After creation the follow-up search retries up to four times within 10 s, each attempt bypassing the shelf, until the new id is readable or the answer is a clear refusal.

## TM-17 — Identifier usability is checked at the form

An identifier's usability is checked before anything is sent, at the form itself. An unusable identifier gets one second chance through the page's own search.

**Why** — because sending blindly wastes requests and creates false records when the target page does not actually carry the title.

**Details**
- Usability check address: `add.php?tvid=<id>`.
- The form is considered present when the language select and `tvid` stand in it.
- Without identifier or when the check refuses, the title runs through the page's own search once; found titles are taken, missing ones are created, and the new number is checked the same way.
- Dry runs ask nothing.

## TM-18 — Upload acceptance runs a proof-bound ladder

Upload acceptance runs a proof-bound ladder: create, search, then a 2 s wait, with the second failure closing only what it can prove. An accepted attempt without an identifier closes the pair, a title that does not appear after creation and search closes the pair, and failures split into three verdicts: rejection, connection fault and no answer.

**Why** — because the ladder must close only what it can prove and distinguish between a real refusal and an inconclusive response.

**Details**
- Verdicts: `Accepted`, `AcceptedWithoutId`, `Refused`, `NoVerdict`.
- A closure pause is not an end and reopens after five days for one probe.
- Existing lock lines based on proof are discarded on read and removed from the database.

## TM-19 — Substantive refusals, own tvst marks and the no-identifier acceptance ladder

A source's substantive No is remembered per track, source and content in the plugin database. The tvst upload identifier is not read back and receives none or an own mark. A pair accepted without a readable identifier waits 12, 50 and 156 hours before it counts as never uploaded.

**Why** — because a refusal must persist for the same content without blocking new rips, because tvst pages return no usable identifier, and because sites may lag before indexing a newly created title.

**Details**
- Refusals are stored under the key `mediaHash|subPos|langTag|quelle` in `source_refusals`, signed by the content hash. Temporary Nos such as rate limits, timeouts or aborts are not remembered, and a later successful upload clears an old No.
- The tvst upload writes its own marker through `MarkOf` (`own:tvsubtitles:<time>:<hex>`) and never asks for a stored remote id.
- `TitleFailureStore.NoIdLadder` pauses the title for 12, 50 and 156 hours with the marker `no id:` in `title_failures`. The run ends as `NoVerdict` and the title is probed again at the end of each pause; only after the third pause expires does the pair receive its final mark.

## TM-20 — Foreign-API answers live in one on-disk shelf with per-row expiry

Every foreign-API answer lives in a single on-disk shelf beside the plugin database. The shelf stores the fact the plugin reads and keeps the raw answer only as a fallback net. Each row carries its own expiry set by the handler's policy per address. Identifiers resolved by number and identifiers guessed from title and year have different lifetimes; a miss lives 30 minutes. An answer is written once, the old plugin-database answer table is dropped rather than migrated, and both facts and raw answers obey size ceilings.

**Why** — because caching answers avoids repeating the same request within a run while keeping the cache bounded and trustworthy.

**Details**
- Shelf file: `api-search-cache.sqlite`, table `answer` with `TtlSeconds` per row. The key carries host, path and query without credentials. Downloads and non-GET requests bypass the shelf.
- Default lifetimes: a TMDb identifier by number lives 365 days; a title-and-year guess lives 30 days. A TMDb detail lives 3 days; a TMDb search lives 1 day. A title search or page request lives 30 minutes. SubDL and OpenSubtitles answers live 1 hour. A miss lives 30 minutes.
- Ceilings: 16 MB over facts and 16 MB over raw answers, with a total file ceiling of 128 MB. Eviction removes expired rows first, then the oldest rows.
- Refresh deletes expired rows, runs `VACUUM` after a journal checkpoint, and removes the legacy `tmdb-cache.sqlite` seven days after migration. Reset empties the table and folds the file.

## TM-21 — TMDb calls use the shelf while the pause stays on real requests

Every TMDb question goes through the shelf except the reachability probe on `/configuration`. The API pause is applied only when the request actually reaches TMDb, not when the shelf answers. The shelf reports rows, bytes and scope under its size cap and never closes a title. The database refresh compacts the shelf, and every shelf operation logs what it did.

**Why** — because a cached hit must not consume the rate limit or trigger failure ladders, and the operator must be able to observe the cache.

**Details**
- The HTTP chain order is shelf, retries, pause, network; a hit is returned before the pause is reached. The season index and the status probe follow the same order, except `/configuration`, which is always sent live to detect an expired key.
- Shelf diagnostics report rows and bytes per scope plus file size, so both the 128 MB ceiling and the per-kind counters are visible externally.
- A title is never closed solely on shelf answers; attempts are counted, but real TMDb contact is required before a failure ladder advances.
- At the end of each run an Info line reports hits, misses and writes per scope together with row count and megabytes. Per-request Debug lines cover `hit`, `miss` and `stored` without carrying keys, identifiers or excerpts.

## TM-22 — Source page and title search are asked once per run per key

A source's title search and page request is asked once per run per key.

**Why** — because the same title, season or page should not be re-fetched for every episode.

**Ohne Test** — Bound by the `endpoints` / `archivecache` suites (`TM-20_T2`, `TM-20_T`), which assert the shared shelf answers identical keys within one run.

**Details**
- The shared shelf holds title searches and page requests with a 30-minute TTL; subsequent identical keys within the same run return the cached answer.

## TM-23 — An IMDb identifier in the file name is confirmed against the title route

An IMDb identifier stated in a release name is looked up through `/find/{id}` and used only when the title route agrees with it. A contradiction is logged and neither route is trusted. The identifier is stripped from the title before the title is used for searching.

**Why** — because an embedded id is reliable only when it matches the textual title, and leaving it in the title would corrupt the search.

**Ohne Test** — Bound by the `moviesubtitles` / `endpoints` suites (`TM-14_T9`), which check the file-name IMDb id against the TMDb title route.

**Details**
- The fallback parses `tt` followed by seven to nine digits from the file name.
- `/find/{id}` resolves the id; if the title route does not agree, both routes are discarded and the mismatch is logged.

## TM-24 — Series without a year are resolved through the episode itself

A series whose name states season and episode but no year is resolved by asking `tv/{id}/season/{s}/episode/{e}` for the first search candidates and accepting the first candidate that carries that episode. A film without a year stays unresolved rather than taking TMDb's most popular namesake.

**Why** — because most series file names omit a year and the loose first candidate is often wrong, while a film without a year would otherwise match the wrong title.

**Ohne Test** — Bound by the `endpoints` suite (`RS-01_T`), which resolves series without a year through the episode endpoint.

**Details**
- The candidate list is checked in order until an episode record exists for the requested season and episode; if none does, the series is unresolved.
- Films never fall back to the most popular namesake when the year is missing.

## TM-25 — Title parsing strips labels, rejects malformed titles and folds presentation forms

Parsing strips leading bracket labels from a title, refuses a parsed title that still carries brackets or percent signs, and folds presentation-form characters with Unicode NFKD only when such a character is present.

**Why** — because bracket labels are metadata rather than title text, leftover brackets or percent signs indicate a broken parse, and presentation-form characters would otherwise hide years and release groups.

**Ohne Test** — Bound by the `download` suite name-parser tests (`T71`, `TM-14_T9`), which strip labels and reject malformed titles.

**Details**
- Leading labels such as `[NETFLIX]`, `[Crunchyroll]` or `[cFpR]` are removed before the title is parsed.
- A parsed title that still contains brackets or percent signs is rejected and treated as unresolved.
- NFKD normalization is applied only if the name contains a presentation-form character, so ordinary names remain byte-identical.

## TM-26 — tvsubtitles.net client identification

Every request to tvsubtitles.net carries the query parameter `client=sub-scribe-<Assembly-Version>` and the same client name and version appear in the user agent. The parameter is added in one place and applies to all site pages and forms, including search, show list, show/episode/subtitle/download page, the report form, title creation and upload.

**Why** — Identifying the client on every tvst request keeps compatibility and logging consistent.

**Ohne Test** — Bound by the `tvsubtitles` suite (`TM-10_T`), which checks the `client=` parameter and user-agent on every request path.

## TM-27 — Library id correction

When enabled, a dedicated worker tests every Jellyfin library item's IMDb/TMDb ids against TMDb by title and year. If TMDb finds an exact match whose ids differ, the corrected ids are written back into the Jellyfin library via `ILibraryManager.UpdateItemAsync`. The worker runs before the upload/download pipelines of the same cycle so those pipelines see the corrected ids. The feature is opt-in and default off, controlled by a checkbox in Essential → Library IDs (`Correct IMDb / TMDb ids from TMDb`).

**Why** — Keeping library ids in sync with TMDb prevents stale or mismatched ids from flowing into subtitle search, upload matching and report metadata.

**Ohne Test** — Bound by the `endpoints` suite (`TM-27_T`), the `gui-structure` suite (`TM-27_T2`) and the `offstate` suite (`TM-27_T3`).

## TM-28 — Seeder and library id correction run when both directions are off

When `CorrectLibraryIdsEnabled` is on, a cycle starts through the normal task and refetch triggers even if both download and upload directions are switched off. The seeder performs exactly one walk over the selected libraries, the library id correction worker runs on the resulting candidates, and no download or upload pipeline starts. Direction rows stay untouched (a switched-off direction has not run). When at least one direction is enabled, the cycle behaves exactly as before. The **Next activities** table shows the cycle as a `refetch` row and, while the library id worker is enabled, an additional `ids` row with the same timestamp, so the operator sees when the worker will run.

**Why** — The seeder is the only component that can feed candidates to the library id correction worker, so the worker must not depend on a download or upload run being enabled.

**Ohne Test** — Bound by the `endpoints` suite (`TM-28_T`) and the `offstate` suite (`TM-28_T2`).

