## 9. SubDL/TMDb API, IDs and Credentials

**F-M11 [B1]:** Upload queue with retry: a failed item is retried across runs up to the configured maximum, without backoff. At the limit it is purged. Timeouts are retried in-transport three times with a doubling 1 s backoff.

**F-M12 [B1]:** Configurable account (SubDL user/pass) in plugin config, password never in plaintext in logs

**F-M17c2:** **Remote duplicate detection requires a canonical payload AND a matching hash function.** The registry hash is comparable with SubDL's stored raw-file MD5 only when both describe the same bytes and use the same function (F-M185, F-M186).

**F-M19 [B1]:** **All four credentials are required — they are not alternatives.** The SubDL **email/password** pair authenticates the UPLOAD; its three steps carry a Bearer token from `/login`. The SubDL **API key** authenticates search, file download and the quota read. The **TMDb key** resolves and corrects the ids in both directions. A missing one is not a degraded mode: the run is refused up front, naming the field (F-M203).

**F-M208:** **The reschedule budget is per UTC day and resets at the day roll-over** — the same 00:00 UTC boundary the SubDL quota reset uses, so the budget returns when the quota does. The daily reset clears every slot at the roll-over. It is a no-op when the day has not changed.

A slot at the limit has no other path back: the refusal drops its pending fire, so it can never fire, so it can never clear its counter. With `RefetchInterval = Manual`/`OnArrival` no anchor exists that could.

Both refusal messages name the day roll-over as the recovery path, and do not promise a regular anchor — that anchor does not exist in those modes.

A manual run and a successful run do not clear the counter. Only a real fire or the day roll-over does.

**F-M219:** **The type-neutral TMDb search is the FIRST rung wherever an id is resolved, and the year is checked on its RESULTS.**

The year is not sent to `search/multi`. The typed endpoints honour it, and the typed search is the second rung.

The year is applied when the hits are read: a hit whose own date (`first_air_date`, `release_date`) equals the year wins over the first hit. With no year-equal hit the first film/series hit is used; a Jellyfin year is often the import year (F-M217).

Both id-less paths start type-neutral: the download pipeline's title rung and the id resolution. A typed search inherits Jellyfin's guess, so a name-detected series typed as a film asks `search/movie` and can never match.

The seeder parses the file name before it asks TMDb (the same parser, F-M217), and returns the type TMDb reports.

**F-M231:** **Jellyfin's ids are ALWAYS tested against TMDb by TITLE and YEAR; the year comes from the FILE NAME when it states one.**

Year source: the file name's year first, Jellyfin's only as fallback (Jellyfin's film year, else Jellyfin's series year) — Jellyfin's year comes from the metadata that may be pinned to the wrong title.

Title source: **the same rule applies to the title, and it was missing.** The parsed file name's title comes first; Jellyfin's series name is only the fallback (UploadPipeline.cs, as the download path has always done under F-M217). Measured 02.12.2026: `Trinity.2026.S01…` lay under the 2005 anime "Trinity Blood", and the upload path asked TMDb with Jellyfin's **title** and the name's **year**. "Trinity Blood" (2026) is a pair that cannot exist, so TMDb answered nothing, the strict twin refused to correct, and 245 entries went up under `tt0791163` while the file name stated `tt37433759`. A mixed pair is not a conservative default — it is a guaranteed non-match: title and year must come from the SAME source, and that source is the release name.

Correction only on an EXACT year match (the strict year match, the strict twin of the multi-search). No exact hit ⇒ Jellyfin's ids stand, so a missing year or a differently spelled title costs nothing (F-M190).

**F-M738 [D]:** **The identity check decides on the PAIR, not on an identifier.** Finding: `Too Good to Be True` lay in the library as a series with the IMDb identifier of the 2024 four-parter and the TMDb identifier of the 2003 two-parter — two entities in one item.

The check compared only the TMDb identifier and, when the IMDb was missing in the hit, carried the **old** IMDb on: `(strict.Imdb ?? jfImdb, strict.Tmdb, …)`. The result was a pair made of two series, which lay accidentally right or wrong depending on the data situation.

Likewise the flag `Corrected` reported a correction already when **nothing** changed — it meant „TMDb identifier deviates", not „something was changed". Callers and log thereupon claimed a correction that was none.

Newly a **pure function** computes the result. (1) TMDb wins. (2) **a pair stays a pair** — if the IMDb identifier is missing in the hit, Jellyfin's IMDb is **discarded** instead of mixed. (3) `Corrected` means „what comes out differs from what came in", across all three fields (IMDb, TMDb, type). A type change (series ↔ film) counts as a correction. Verified by T398.

**F-M232:** **A login that fails on a server error is CLASSIFIED, never propagated raw.**

An unclassified failure propagates as a raw parse exception: the cycle logs a generic failure, the recoverable overload is never recognised, and the F-M67 overload fire is never scheduled.

Every login attempt is classified. 404 is a not-found verdict, and 403 is an auth verdict (fail closed). 429 keeps its retry/backoff. A 5xx, or a non-JSON body after the retries exhaust, is a **transient overload**: it sets a transient overload, ends the run cleanly, and schedules the F-M67 fire.

A JSON body behind a 5xx is still transient, never a credentials verdict: the status code decides.

The client's log channel (login retries, raw 429 bodies, rate headers) is subscribed per run by both pipelines, so the retry line is reachable.

**F-M235 [ÜBERHOLT durch F-M1211]:** **Seit F-M1211 ist ein Transport-Timeout kein Retry mehr: ein Timeout ist ein Strich.** Ein Benutzer-Stopp wird weiterhin nie wiederholt.

A timeout is transient, like the 5xx login answer of F-M232. An expired request threw a timeout, which the API clients do not catch. It therefore reached the run loop's `catch (OperationCanceledException)` and was reported as "cancelled — keeping the partial result": a slow server looked like the stop button.

The two cancellations are told apart by the caller's token. Already cancelled → the request is not repeated. Otherwise the cancel came from the handler's own per-attempt timeout and the request is a fault — one strike, no repeat (F-M1211).

Budget: 3 attempts per request (as in F-M232) for transport errors that are **not** timeouts, 1 s base backoff, doubling. Transient means a timeout, a cancellation or a transport error; a malformed answer is an answer and is never retried. **A timeout itself is not retried any more; it counts as one strike at once.**

Per-request timeout, not one global value. 125 × API-Takt per attempt for API calls (F-M1207), overridable via the per-request timeout; a subtitle FILE download asks 5 minutes. The client-wide timeout is disabled.

The request body is buffered once and the request rebuilt per attempt.

The give-up line names the server as not answering in time, never as a caller cancel, and the retry lines are routed into the run's log channel.

**F-M221:** **The plugin card states the defaults and the two required keys in the same sentence as what the plugin does.** Card text (all carriers, F-M220): *"Sub Scribe brings SubDL.com to Jellyfin: it downloads missing subtitles for the languages and libraries you pick and uploads your own. Download is on by default; upload is off — enable at your choice. Requires a SubDL login and API Key plus a TMDb API Key."*

Order: what it does, both things the user picks (languages AND libraries — F-M42 pre-fills a list, it is not a commitment), download on by default, upload off by default and enabled by choice (F-M41), then the keys.

Do not write non-ASCII characters as `\uXXXX` escapes in the plugin description literal: the F-M220 guard compares source text, and an escape is six characters where the YAML carries one.

**F-M24b [B1]:** **Credentials never in logs:** password/API key/token are never written at any log level (redaction before writing, also in Debug)

**F-M25 [NOT IMPLEMENTED]:** A per-run start offset (random wait before the first upload) is not implemented — no code path delays a run, no config property backs it. The anti-herd function is carried by the per-installation diced fire times (F-M51), the per-stop deferral offset (the job spacing, F-M26b) and the daily-limit recovery jitter (F-M182, 30–300 min). Manually triggered runs start immediately.

**F-M26a:** **Which pause applies where (single source of truth).** The bare-call pause — bare API calls, deterministic. The transfer pause — real transfers, ±30 %.

**F-M27 [B2]:** **Auto-backoff:** on HTTP 429/rate-limit or 5xx a file transfer is retried up to 3 attempts with exponential backoff (2 s, then 4 s). The server's retry hint with a 5 s floor applies on the login and transient paths. On exhaustion the request fails cleanly and the run-level reaction matrix (F-M54) applies.

**F-M28 [B1]:** **IMDB ID mandatory — correct per media type.** For series strictly the series IMDB (tvshow, not episode) plus season and episode; for movies the movie IMDB. Resolution order: (1) Jellyfin metadata as-is; (2) TMDB id → IMDB via the TMDB REST API (key required, F-M203); (3) TMDB title search; (4) skip "no-imdb". Episode IMDB is never used.

**F-M190 [B1]:** **ID resolution is type-free and TMDB-authoritative, and it is the standard path for every upload.**

**Type detection comes from the FILE NAME and from TMDB, never from the Jellyfin library type.** The parser reads the name (`S01E05`, `Season 1 Episode 5`, TV stamps). When it reports a series while Jellyfin reports none, the item IS resolved as a series. A later `search/multi` answer overrides the type — **TMDB decides** film or series.

**ID arbitration (JF vs TMDB) with a report:** both IDs present → cross-validate; on disagreement a **Normal-level** ID-conflict line is emitted and **TMDB wins**.

**Fallback chain:** TMDB returns no IMDb → the Jellyfin ids are kept; Jellyfin carries only a TMDB id → the IMDb id is fetched from TMDB; **no IMDb resolvable at all → NO upload** (fail-closed). **Upload payload:** IMDb + TMDB when both are known, IMDb alone when TMDB is missing, neither → no upload. **Series IMDb needs `/external_ids`:** the detail endpoint reports `imdb_id: null` for series, while `<kind>/<id>/external_ids` returns the real `tt…`. The fallback uses it when the detail response leaves the id empty.

**F-M28a:** Before every SubDL search/upload the plugin calls the id validation to cross-check and correct Jellyfin's IDs via TMDB when a key is configured. Mismatches are corrected, missing IDs backfilled. Automatic whenever a TMDB key is present; no separate UI switch.

**F-M151 [B1]:** **The upload ID quality gate — no switch, it always runs.** Before an upload Jellyfin's IMDb/TMDb ids are validated against TMDb: missing ids are filled, conflicting ids are corrected towards TMDb, and the type is re-decided from the answer. A quality-gate setting existed and was read by no code path — the gate is not an option but the thing that makes the TMDb key load-bearing (F-M203).

**F-M151b [D]:** **The download ID quality gate — same, and no switch either.** Before a search the ids are validated and corrected via TMDb so the SubDL search points at the right title. The download-side gate was equally unread.

**F-M203 [B1]:** **The TMDb API key is required — without it no run starts, in either direction.**

Rationale: id resolution is TMDB-authoritative (F-M190) and the SHOW id a series upload must carry (F-M191) is only obtainable through the key. With Jellyfin's own ids a mis-typed episode would be uploaded with an **episode id in the series slot**.

**No partial operation.** Id resolution runs in both directions and feeds the search and the upload payload alike. The plugin refuses to start and names the missing field (F-M19).

Upload and download side alike, from one check (`MissingCredentials`): the run stops before the first item, so nothing is ever uploaded or searched with unverified ids.

GUI: the field label reads **"TMDb API key (v3) — required"**, the input carries `required`, and the save handler **refuses to save an empty key**.

Status: a missing key reports **red**; the settings page refuses to save it and the run refuses to start.

**F-M63:** **Official API endpoint:** `https://api.subdl.com` for all API calls (login, search, upload, /me).

**F-M217 [D]:** **For a download the FILE NAME decides type, title and episode — not the Jellyfin library.** Jellyfin types an episode living in a library declared as *movies* as a film, and its item NAME is the raw file name, which resolves against nothing. Three consequences:

**The seeder prefilter must not drop such an item:** the id gate may not depend on a lookup that resolves the item's name. An item that cannot be resolved by name still has to reach the queue.

**The search query is the PARSED title** (the file-name parser) — a raw file name returns 0 hits against the type-neutral `search/multi`, its parsed title returns the show.

**Season and episode come from the file name too.** For a film-typed item Jellyfin reports 0/0, so the F-M215 pack guard (`episode > 0 || season > 0`) could never fire.

**A year-filtered search retries once without the year.** Jellyfin's year is frequently the IMPORT year (a 2022 show carrying 2025): the filtered query returns 0 hits where the unfiltered one finds the title.

**F-M62:** **429 classification fix:** a 429 carrying no rate headers and naming neither `service_busy` nor `rate_limit` is treated as the conservative fallback (server-level 429, next-midnight anchor), not as the daily allowance. A 429 whose kind cannot be named must never be guessed in the direction that discards a day of work. The real daily allowance carries a reset signal.

**F-M206:** **A respacing log line must not claim a quota reset.** A fire carrying an exact, caller-computed time (lock-busy, rate-limit respacing) applies **no jitter** and must log `respaced by JobSpacingMinutes after lock-busy or rate-limit (no jitter)`. The quota-reset wording (reset anchor + 30–300 min jitter) is confined to the branch that actually dices it.

**F-M191b [D]:** **Unresolvable IMDb id ⇒ DROP it, never keep it.** When `/find` returns every result array empty, TMDB does not index that IMDb id at all — for a series item it is an episode id TMDB has no record of. Keeping it "as the best available" uploads an episode IMDb id in the SERIES slot, exactly what this rule forbids. Both ids are dropped so the caller's type-free title search resolves the show by name.

**F-M343 [D]:** **Every SubDL call names the integration, and the agent carries the real version — the TMDb calls carry that agent too.** The search appends `client=other`. The published value list is bazarr, stremio, kodi, subdl_player, custom_integration, other (subdl.com/api-doc, read). This plugin has no entry of its own, and `other` is the honest value rather than claiming `custom_integration` — a category the operator did not choose. A dedicated value is SubDL's call, not ours. The parameter is documented for the SEARCH endpoint only, so no other call carries it.

The same search with and without the parameter returned an IDENTICAL payload (HTTP 200, status true, 10 candidates, equal content signature), and an unknown value (`client=bogus_wert`) was accepted just as silently. The parameter cannot break a call, and the published list is a convention rather than a server-side check.

The User-Agent is built from the assembly version and names the product — `Sub Scribe/<version> (+https://github.com/nrg80/sub-scribe)`. F-M537 replaced the retired project name `SubDL-Scribe` there; that is also the name every request to tvsubtitles.net carries as `client=sub-scribe-<version>`. Until then it was the fixed literal `Jellyfin.Plugin.SubdlSync/1.0`: every release since 1.0 introduced itself to SubDL as version 1.0, and no two versions could be told apart. Read from the assembly, a version bump needs no second edit and cannot fall out of step with it.

`ScribeApiClient.NewHttpClient` is the one factory every SubDL client is built with, and the client factory sets the same agent as its own client's default. Both exist for the same reason. The LOGIN call builds its own request and adds no header of its own. The plugin also builds SubDL clients at more than one place: the main API client, the status probe, the quota read, the upload postprocessing controller and the upload pipeline's own pass. Those ad-hoc clients carried NO agent at all, so their calls (login in particular) went out with no User-Agent whatsoever. Verified that login succeeds with the plugin agent, with the old one and with none, so the agent is free to set. The status probe's said `SubDL-Sync-Status/1.0` — the pre-rename product name, frozen at the same version — and carries the shared agent now.

**Who sees the agent (traced through the tree):** three counterparties — `api.subdl.com` (search, login, quota read, status probe), `dl.subdl.com` (the subtitle file download) and `api.themoviedb.org`. The third is not an oversight and the operator confirmed it on. The same client factory hands its HttpClient to the resolver, and the status controller's probe client serves the TMDb configuration probe as well. So an id lookup identifies its caller for the same reason a search does. Both services sit behind a TLS-terminating front, so the operator and its edge read the header; the plugin's own log, Jellyfin itself, the LAN and the ISP do not. The `client=other` parameter reaches less far than the header: it is appended to `api.subdl.com` search URLs only, so TMDb never sees it.

**F-M344 [D]:** **The upload reports the SOURCE quality of the subtitle, read from the file name; the fixed literal `web` is not sent.** subdl.com/api-doc lists exactly five values for the upload field `quality` — `web` (Web release, streaming, WEB-DL), `bluray`, `dvd`, `hdtv`, `cam`. The metadata step sent `web` for every file since the first upload implementation (F-M8), with no requirement behind it. It was wrong for every non-streaming file: the Dinosaurs `480p DVD x265 Panda` episodes went to SubDL as WEB, and so does every BluRay or HDTV file. The field is the release's quality tag in SubDL's lists and what its own filters read, so a wrong value mislabels the upload for everyone who filters by quality. On the live site: our own uploads, sent as `web`, carry the tag `webdl` — the label differs from the value, the value is accepted.

The value is read from the NAME, and the subtitle's OWN name wins over the pack's: a loose subtitle states where THAT subtitle came from, while the file next to it may be a different release of the same film. An embedded track has no own name, so the media file is read.

The LAST source word in the name decides, and words are matched as WHOLE TOKENS. A release name puts its title first and its source after it, so `The.DVD.Club.2019.1080p.BluRay.x264` is a BluRay and the disc word belongs to the title. A substring rule would read the CAM inside an ordinary word as a camera recording. Compact forms are consulted only when no token matched and only against distinctive strings (`BLURAY`, `BDRIP`, `DVDRIP`, `HDTV` …), for spellings whose separators swallow the word (`Blu-Ray`).

**The asymmetry decides the tables:** a missed BluRay falls back to `web`, which is the behaviour that shipped before, while a false BluRay mislabels a streaming release — so the fallback is cheap and the false positive is not. The value is a REQUIRED parameter of the upload call, with no default, so no call site can silently keep the literal. `SourceQuality.Allowed` carries the documented five and the assertion reads it.

**F-M350 [D]:** **The upload reports the FRAME RATE CODE of the item's video; the fixed literal `0` is not sent.** The metadata step sent `framerate=0` — SubDL's "default/unknown" — although the rate is already read for the download-side FPS gate (F-M43 stage 1).

The codes are SubDL's, not invented. Measured on the live search API across 120 entries: code `2` always arrives with `fps: 23.976` and code `0` always with `fps: null`. The numeric table is the one the download side already parses (`0` unknown, `2` = 23.976, `3` = 25, `4` = 29.97, `5` = 24, `7` = 30).

The rate comes from the item's primary video stream (average first, real second). The **nearest** table entry wins, because 23.976 sits only 0.024 from 24 — a fixed epsilon would have to be smaller than that and would then reject the float noise of real pack values. Anything further than 0.05 away, and every rate outside the table (48, 50, 59.94, 60), stays `0`, which is what shipped before, so an unusual rate cannot become a wrong claim.

**Fallback:** neither field is trustworthy alone. In one library 27 files carry a wrong average (`1000`, which a pack reports for one frame in one millisecond) with a correct real rate, 18 a good average with a real rate 0.05+ off (`29.9166`). And 11 map to a DIFFERENT code from both.

The average is taken first and the real rate only when the average does not map. **98.0 % of the library then reports a code, against 96.8 % on the average alone and 97.3 % on the real rate alone.** The average goes first because it is the playback rate — frames divided by duration, so a file with every second frame dropped reports 12.6 against a real 25. It also goes first because the download gate (F-M43 stage 1) reads the same order, so a file gets the same rate in the gate and in the upload; on the 11 conflicts that is a consistency choice, not a truth claim.

The lookup runs **once per ITEM**, before the candidate loop — the rate is a property of the video, so an item with four uploadable tracks must not read it four times. **`production_type` deliberately stays `0`:** SubDL documents no value list for it and the search API does not return the field at all, so a guessed enum would be a claim without evidence. See F-M8, F-M325.

**F-M17a:** **The search is narrowed to the one episode.** Season and episode number go with it; without them a season pack fills the page limit and hides matching releases on later pages.

**F-M17d:** **A search error does not block the item.** What the search delivers holds; an error leads to an open result, not to exclusion.

**F-M17f:** **Withdrawn — there is no inquiry of the own publication list before the search.**

**F-M190b:** **If the IMDb identifier is missing in the detail answer of a series, it is fetched via the external identifiers of the same id.** The detail answer carries it empty for series. Without the second call every series episode would have counted as „without IMDb" and would never have gone up.

**F-M480 [D]:** **tvsubtitles.net is opened up via its pages, not via an API — and the path is the site's own.** The site has no API (measured: `/api*`, `/xmlrpc.php` and `api.tvsubtitles.net` → 404 resp. no DNS; only `/rss.xml` without episode data). The fetch therefore runs `/add.html` → `/tvshow-<id>.html` → `/tvshow-<id>-<staffel>.html` → `/episode-<seite>.html` → `/subtitle-<id>.html` → `/download-<id>.html`.

**The language is not in the text** — only the flag image is reliable, and it is read **per block** (from one subtitle anchor to the next), because a search across the whole page catches the flag of the following entry. Entries without a flag are skipped. **Page ids are not episode numbers** and the season list runs descending — season and episode come from the heading of the episode page, with fallback to the first `NxM`. **The download's file name is not in the link**, but as numbered JavaScript fragments on the download page, which are assembled in order. Every parser is its own side-effect-free function and is driven by the `tvsubtitles` suite with the pages actually delivered, not with the live page. Verified by T203.

**F-M481 [D]:** **The upload is the site's form, and the comment field carries the identifiers.** Sent is `multipart/form-data` to `/add1.php` with Referer `/add.html`; the fields go in the site's order: `tvshow`, `season` (1–22), `episode` (0–100), `lang`, `rip`, `release`, `comment`, `go`, plus `double` and `hi` **only when applicable**. `comment` carries **only** the TMDb and IMDb identifier (`TMDB 1422 / IMDb tt1442464`), because the site has no field for it; **without both identifiers the build aborts**.

The client note is **no longer** in the field — what stood there before stays on the site, because it knows no editing. The field `author` is **not sent along** — a missing part is the only way not to overwrite a prefill of the site.

The language codes are the site's, not ISO (`br` = Brazilian Portuguese, `cn` = Chinese, `jp` = Japanese, `gr` = Greek, `cz` = Czech, `ro` = Romanian). A code the select list does not know makes the form fall back to its first entry and the upload lands as English — therefore it is checked against the language mapping. A series is created via `/add-tvshow1.php` (`name`, `year_s`, `seasons`, `go`), **after** the name has been searched in the series list. A dry run builds the body completely and sends nothing; it sends only with an explicit `dryRun: false`. Verified by T203.

**F-M482 [P]:** **The transport does not decode, and it decides on the bytes that came.** The download endpoint answers in two forms — sometimes with the waiting page including the file name in the script, sometimes with the zip directly (measured). The client checks the zip header (`PK\u0003\u0004`) and parses only when no archive came, instead of relying on a Content-Type that the site does not always set.

The subtitle bytes are passed on **unchanged**: the site delivers per language UTF-8 next to cp1250, cp1251, cp1253, cp1254 and cp1256, and `cp1252` practically never fails — exactly from that arose the codepage error that made Russian, Greek and Arabic unreadable. Decoding happens in the pipeline, not in the transport. Verified by T203.

**F-M483 [D]:** **There are two download endpoints and two upload endpoints, and the rest of the plugin stays as it is.** One per source and direction: `ScribeDownloadEndpoint`/`ScribeUploadEndpoint` and `TvSubtitlesDownloadEndpoint`/`TvSubtitlesUploadEndpoint`, behind a common pair of interfaces (`IDownloadEndpoint`, `IUploadEndpoint`) with a neutral model (`SubtitleQuery`, `SubtitleHit`, `SubtitlePayload`, `UploadTicket`, `EndpointAnswer`).

The SubDL endpoint is a **translation, not a rewrite**: it calls exactly the methods the pipeline called itself before, and routes, quota, cache and gates stay where they were. `DownloadPipeline`, `UploadPipeline`, plugin database, QA gates, scheduler and GUI structure are not touched.

What a source cannot do, **its** endpoint says with a reason instead of sending halfway: season pack (the pipeline builds it, F-M372), missing IMDb identifier, bytes that are not UTF-8 (SubDL takes text, F-M482), unknown language, missing series name, series not on the site. One rejection each, no exception for something the caller could have known. Verified by T204.

**F-M484 [D]:** **An endpoint that is not wired into the run says so — the catalog delivers only what may run.** `SubtitleEndpointCatalog.Enabled…` demands **both**: the switch from F-M477 **and** `Wired`. As long as the pipelines do not call the tvsubtitles endpoint, it stands at `Wired = false` and stays outside even with the switch on.

`Refused(...)` names it together with the reason, and this sentence is **literally the same** one the configuration page carries under the switch and `MissingProviderReason` — one statement, not three (line from F-M366). A wired endpoint whose switch is off reports `switched off`. Verified by T204.

**F-M485 [D]:** **Both directions are switchable individually, and the switches take effect in the run.** With F-M483/F-M484 the four endpoints are wired in, not merely present.

**Download** — if SubDL has no candidate for a language, the second source gets its opportunity, provided its download switch is on. Its hits then run through **the same** ranking, the same gates, the same fit and the same files area as a SubDL hit. They only carry their provider in the candidate and are fetched at their own endpoint (the SubDL routes archive/cache/v2 apply to SubDL only).

**Upload** — SubDL is called exactly as before as long as its switch is on (the response body is read by the caller and preserved). If it is off or does not take the subtitle, the same subtitle goes to the second source, provided its upload switch is on. The series name for the second source comes from the media file name via the same parser the download uses — the source has no id index.

**Every switch acts for itself:** SubDL download on and upload off, tvsubtitles only upload, everything off — the catalog (F-M484) delivers exactly what the switch says. **Limits that remain:** season packs and the HI pool are SubDL's business, the second source can only do single episodes. An error of the second source does not tip the run, it is logged as a warning. Verified by T205 and T202.

**F-M486 [D]:** **A downloaded subtitle carries its origin together with the source's id in the plugin database.** Two fields are kept per subtitle: `Origin` (`subdl` or `tvsubtitles`) and `OriginId` — the source's **own id**, i.e. the tvsubtitles subtitle id (e.g. `170678`) or the SubDL entry id.

A find is thereby unambiguously identifiable: the id names the entry, the content hash names the text, and together they say what came from where. `null` means **„this line says nothing"** (legacy line, or a file the plugin did not fetch) and is never guessed. A later writer without knowledge may not delete an existing statement. The fields live in `sidecars` and `embeds` (schema 10, the migration adds them). Verified by T206.

**F-M487 [D]:** **No cross-contamination: a find goes back only to its own source.** On upload the origin is read from the plugin database via the content hash; if it is **known**, the subtitle may be uploaded exclusively at **the same** source — a tvsubtitles find never to SubDL, a SubDL find never to tvsubtitles. If it is **unknown** (`null`: manual copy, embedded track, legacy line), every endpoint stays permitted, otherwise the operator could no longer upload his own files.

The rejection is logged and names both sides. The rule is deliberately short and sits in one place (`Provenance.MayUploadTo`), so that it does not get two versions in two pipelines. Verified by T206.

**Addendum — Concept decision: a subtitle found at subdl is never uploaded back to subdl and never to tvst.** A known origin is **not uploaded at all** any more — not back to its own source (reup) and not to the other (cross-contamination). A download is a find, not an own candidate. Unknown resp. external origin (embedded tracks, loose `.srt` without origin) stays permitted to **both** endpoints, in chain order and per source with its own mark. The reason stands in the log as `origin:subdl — downloaded there, never uploaded` resp. `origin:tvsubtitles — downloaded there, never uploaded` (`Provenance.OriginBlockedReason`).

**F-M488 [D]:** **Four own identifiers in the plugin database, one per source and direction** — `ScribeDownloadId`, `ScribeUploadId`, `TvSubtitlesDownloadId`, `TvSubtitlesUploadId` (schema 11, in `sidecars` **and** `embeds`, added via `ALTER TABLE`). A line thereby says by itself what happened where; nobody has to interpret `Status`.

The download writes the field of **its** source (`ScribeId` resp. the tvsubtitles subtitle id), the upload writes the id that the source returns for **our** upload. **SubDL** delivers its id in the answer of the upload — nothing new was needed for that, it is merely written additionally into its own field. **tvsubtitles.net returns no id**, therefore it is **read back** from the episode page after sending (language + release must match; `FindUploadedIdAsync`, 60-second leash).

**Every upload gets an identifier:** if the source delivers no id — the read-back finds nothing, or SubDL answers without one — **the plugin assigns its own**. The format is `own:<quelle>:<JJJJMMTTTHHMMSSZ>:<8 Hex>`, always with the prefix `own:`, so that it is never taken for an id of the site (`Provenance.OwnUploadId`, `IsOwnUploadId`). An upload without an identifier could not be distinguished from one that never took place.

Only the field of the source that **really took** the upload is set. Only what is known is written; an empty value does not delete an existing statement. The upgrade path 9 → 11 was tested on a real database. Verified by T207.

**F-M603 [U]:** **An accepted attempt without an identifier closes the pair.** Concept decision: path "A" — Oak Street is old, which reads as a pair not being closed there. Measured was the file "The End Of Oak Street" on 18.11. with **465 log lines, 209 × "still open", 176 SKIP duplicate-self-echo and 0 uploads** — and it returned in every run, each time with extraction (2.7 s) and 26 database writes (~20 s). Cause: the film address reported for the EN track after a real attempt (`search.php` → 500 with body, `add-movie.php` → **200**) `created-id-not-readable`, hence "created, identifier not readable". According to the operator's finding the film does **not exist at all** there ("Osk street does not exist as a film on moviesubtitels"), so the `200` had created nothing.

Exactly therefore it remains a SKIP without an upload claim: the attempt is proven, the success is not. That was booked as a SKIP without a mark — the proof was missing, the pair stayed open, the next run repeated everything. Now there is `UploadResult.AcceptedWithoutId` (SKIP **with** proof: `SourceAccepted`), the mark is written **before** the verdict (`MarkAcceptedSource`, own `own:` identifier) and `MarkOf` lets it through.

**The statistics still claim no upload** (`Ok = false`) — the attempt counts as skipped, not as uploaded. The same gap had the series address (`TvstShowStatus.CreatedIdUnknown`, "created, number not readable", the operator asked whether it is the same uploader): there too the accepted attempt now closes the pair. Checked by T312.

**F-M612 [U]:** **The tvst identifier is no longer read back.** Concept decision: the tvst identifier is not read back — the number addresses nothing, so we write none or our own mark. It stood only as a mark in the database ("uploaded for tvst"), and for that `MarkOf` has always written its own mark `own:tvsubtitles:<Zeit>:<hex>`. F-M488 had built in the read-back because the page returns no id on the upload; the 60 s deadline was the most expensive item of the run. Measured: **88 attempts, 0 readable identifiers, ~15 s each** (largest `send` values 15.3 / 16.0 / 17.3 s), for a file with ~24 tracks six minutes for nothing. The call is removed; the log line now says "none — we write our own marker". The method `FindUploadedIdAsync` remains in the client (it is proven and tested), but is used by no upload any more. Checked by T322.

**F-M489 [D]:** **No reup, and that per source.** „Already uploaded" is no longer read from `Status=Uploaded` (that means „uploaded somewhere"), but from the **source's own identifier** (F-M488): `ScribeUploadId` for SubDL, `TvSubtitlesUploadId` for tvsubtitles — in `embeds` **and** `sidecars`. Thereby: **no reup from SubDL to SubDL**, **no reup from tvst to tvst**, and yet **no mutual blocking** — a tvst upload does not stop a SubDL upload and vice versa.

The decision for both sources falls in **one** place (`UploadGate.Decide`: switch × origin × „does the source already have it") and is used in three places: collection stage (embed), collection stage (loose file), upload itself. Legacy lines without an own identifier count as uploaded for SubDL when `ScribeId` **and** `Status=Uploaded` are set — otherwise every old upload would go out a second time after the upgrade. `ScribeId` alone does not suffice, because the download writes it too. The reason is logged (`already-uploaded:subdl+tvsubtitles`, `cross-source`, `no-upload-source`). Verified by T208.

**F-M490 [D]:** **„Uploaded" stands per source as its own field in the plugin database** — `ScribeUploadedAt` and `TvSubtitlesUploadedAt` (schema 12, `sidecars` **and** `embeds`, added via `ALTER TABLE`). A point in time instead of a switch: „uploaded" without „when" answers half the question, and a line can carry **both** sources — in March to SubDL, in November to tvsubtitles.

Only the timestamp of the source that really took the upload is set; a timestamp is never overwritten with an empty value. `Registry.IsUploadedTo` reads this timestamp first and then falls back to the source's identifier (F-M488) — a line with an id but without a timestamp (legacy data from schema 11) still counts as uploaded. Thereby F-M489 no longer hangs on whether an id was present, but on an own, readable statement. The upgrade path 11 → 12 was tested on a real database. Verified by T209.

**F-M491 [D]:** **The order of the download sources is configurable, and „successfully downloaded" demands the significance.** Under Downloads stands the choice `SubDL first, tvsubtitles.net as fallback` / `tvsubtitles.net first, SubDL as fallback` (`DownloadOrder`, default **tvsubtitles.net first** — Concept decision: tvst is first). If tvst stands in front, it is **asked first**; the SubDL candidates of the same language are **merged** afterwards, not replaced (F-M494). The rest of the run — ranking, gates, fit, files area, origin (F-M487) — is the same for both orders.

**Success term:** with auto-sync on, only a version that has **passed the significance** (`alignedForNaming`) counts as successfully downloaded. A kept original version is **downloaded, not successful** (`summary.DownloadedWithoutSignificance`, the pair stays open via the coverage — F-M452). If auto-sync is **off**, there is no fit and hence no difference: every fetch counts. Applies equally to both sources. Verified by T210.

**F-M492 [D]:** **Credentials and quota follow the sources that are really in play.** Found in the testbench run: a tvsubtitles-first run died twice on checks that concern SubDL only — first on missing SubDL credentials, then on „download limit spent (50/50)". Both belong to the SubDL account, not to the run.

Therefore: the **SubDL API key** is demanded only when SubDL download is on (it authenticates search, file fetch and quota read). The **login pair** is demanded only when SubDL upload is on (it authenticates the upload). The **TMDb key** stays mandatory in both directions and for both sources, because it resolves the ids on which plugin database, ranking and the tvst upload comment rest.

The **download quota** holds a cycle only when SubDL is the only source. If SubDL download is off, it is not read at all; if SubDL is exhausted and tvst available, the cycle runs on tvst and the reason stands once in the log.

The direction gates also ask the **direction**, not SubDL: the download task, the upload task and the light-off states use `AnyDownloadEnabled`/`AnyUploadEnabled`. Otherwise „SubDL off, tvst on" would look like a switched-off direction and the run would be skipped with „Download pipeline disabled" (exactly what happened in the testbench run). The **enqueueing** in the seeder also asks the direction (`AnyDownloadEnabled`/`AnyUploadEnabled`). The SubDL download quota may empty the queue only when no other source is there — otherwise a run with SubDL exhausted and tvst on would fill an empty queue (measured: „0 download queued", although 27 episodes stood there without an ES subtitle). Verified by T211.

**Continued by F-M497:** the *demand* itself has become narrower in the meantime — only the TMDb key is mandatory, and an unconfigured source drops out of the chain instead of blocking the run.

**F-M497 [D]:** **Only the TMDb key is mandatory; SubDL is optional and is passed over without configuration — in both directions.** Concept decision: the TMDb key is the only mandatory configuration; if SubDL is not configured, SubDL upload and download are skipped and the SubDL fields are marked as required.

Until here four credentials stood in ONE mandatory list (F-M19/F-M203/F-M492): if one was missing, the run did not start at all. Thereby a run died on an account it would never have addressed — measured twice on jf-test.

Now: (1) **The TMDb key is the only mandatory one.** It resolves and corrects the ids on which plugin database, ranking, fit and the tvst upload comment rest in **both** directions and for **both** sources. Without it no direction can do its work, so the run is **not started** as before with a named message. `MissingCredentials()` delivers exactly this one entry.

(2) **The SubDL credentials are a source question, not a run error.** If the API key (download) or the login pair (upload) is missing, that is **no blocker**. The source does not step up and is passed over with **one** line (`[SubDL] … — skipped — not configured (required for SubDL only)`, Download: `[SubDL-D] … — SubDL skipped — not configured …`), the other source keeps running.

The question stands as an **own helper** (`IsConfiguredForDownload` / `IsConfiguredForUpload`) and is put **next to** the switch (`SourceAllowed`) immediately before the start of every source — toggle **and** configuration decide together whether a source steps up. In the download the search already drops out without an API key (otherwise its 403 ended the run), and the fetch itself asks the same door a second time.

(3) **The page says it.** The three SubDL fields (API key, user name, password) carry the label **„Required for SubDL only"**, the TMDb key stands as **Required** and as the only mandatory field. And that **before** the SubDL block (use: „Tmdb confi then also before subdl confi in the gui"). Whoever reads the page first sees what he must have. Only the two blocks are swapped; loading and saving runs over the field ids, which know nothing of their position. Field ids and switches stay unchanged, no new option is added.

(4) **Interaction with the dry run (F-M496):** nothing is *necessary* in the dry run — it makes no call and is never turned away for credentials; a source must be *present* only when it really steps up, i.e. live. The two sentences describe two different questions and do not contradict each other. Verified by T216, T217 and T218.

**F-M493 [D]:** **Every files area carries its origin — at all four write points.** Measurement on jf-test: 5 of 24 kept originals stood in the plugin database without `Origin`, because the path „keep original" wrote its own line without origin.

The kept original is its own line, so IT needs the mark — otherwise a later upload does not know where the file belongs (F-M487), and „no reup per source" (F-M489) does not see it. Applies to the main files area, the kept original, the HI files area and the kept HI original. The run completion additionally names `DownloadedWithoutSignificance`. Verified by T212.

**F-M494 [D]:** **Both download endpoints are asked, the second gets its own attempt.** Measurement (jt-test, 27 episodes, tvsubtitles-first): every episode had exactly one tvst hit, and because F-M491 put the tvst list in the place of the SubDL list, **not a single SubDL line** stood in the log. Of 27 episodes 6 were aligned to the sound, 19 remained lying as original, 1 was discarded.

Two consequences: (1) the candidate lists of both sources are **merged** instead of replacing each other — tvst hits and the SubDL hits **of the same language**, each source only if its download switch is on. The log line names **both** numbers (`{Tv} tvsubtitles candidate(s), {Sd} SubDL candidate(s), order …`). (2) The ranking gets a **leading stage by source** that follows the configured order (`TvSubtitlesFirst`: tvst before SubDL; `ScribeFirst`: the reverse); pack and text score stay unchanged behind it — the second endpoint is asked but does not displace the first.

(3) The abort of the correction search applies per source: a rejection word stems from **one** source and says nothing about the other. If among the not yet attempted candidates (`ranked.Skip(attempts)`) at least one of the other source stands, the abort is withdrawn and this source's rejection counter set to 0 — the other source gets its own attempt. Only when no candidate of the other source is left does the search end as before (F-M318).

(4) **Before the start of every endpoint** it is checked whether exactly this source is released by its switch — via **one** helper (`SourceAllowed(provider)`), which the start of the tvst search, the main pass, the SDH variant and the fetch itself use. A switched-off source means „skip this candidate", never „end the run", and the line `candidate from {Source} skipped: that source is switched off` stands in the log (Concept decision: before starting the respective endpoint it is checked whether the toggle releases it). Verified by T213.

**F-M504 [D]:** **The sources are asked in the configured order — an empty first source no longer ends the procedure, and the sources are a list, not a pair.** Measured in the trial run on jf-test (dry run with production configuration, `DownloadLanguages` DE): for every episode only `[SubDL-D] … — no candidates on SubDL for [DE]` stood in the log. **27 lines, not a single `[tvsubtitles-D]` line**, although the tvst download switch was on the whole time.

Cause was the construction, not a switch: after the SubDL search the procedure ended at `candidates.Count == 0`, and the place that asked the second source lay **behind** it in the language loop. The second source was thereby mute exactly in the case it exists for (F-M485) — with the first source holding hits everything ran as expected.

Now: (1) **The sources are asked in the configured order, not merely sorted in it** (Concept decision: the search engines are asked in order; at the moment there are 2). Until then the SubDL search ran as a fixed block **always first**, and `DownloadOrder` decided only about rank and follow-up inquiry — with `TvSubtitlesFirst` tvsubtitles was therefore asked **after** SubDL.

Now the inquiry order is a **loop over the same list**: if tvsubtitles.net stands in front (default), tvst is asked **first** for all missing languages and **then** the SubDL search is run; if SubDL stands in front, it is the reverse. The position of the SubDL search in this list (`SourceOrder.MainSearch`) is the one statement that determines the pipeline; it remains an **own inquiry** (id check with backfill, HI pool, quota paths) and is merely no longer fixedly the first.

It is asked **before** every exit decision, for **all** missing languages, **each source once per side with the whole language list** (F-M1188). The loop has **no early exit**: an empty answer of the first source ends nothing and skips no source (both remain the occasion of F-M504). The **ranking of the hits follows the same order** — rank 0 is the source asked first —, pack and text score stay unchanged behind it.

(2) **Exactly once per source and language:** the answer lies in a dictionary (language → hit list) and is only **read** in the language loop; there is exactly **one** call site of `ForeignCandidatesAsync`. A double fetch (same question, second network access, potentially different answer) is thereby excluded — the rule applies to **every** source, not only to the second.

(3) **Only when all asked sources are empty** does the previous result stand (`NotAvailable`, `SkippedNoCandidates`, return without fetch). The line names the sources that were **actually** asked (`no candidates for [DE] — asked: subdl, tvsubtitles`), instead of claiming a SubDL search in which tvst was not involved.

(4) **No two-source assumption** (Concept decision: a third to n-th source is likewise conceivable): the list comes from `Enum.GetValues<SubtitleProvider>()` in the order of **`SourceOrder.ForOrder(DownloadOrder)`** — the configured source first, all others in enum order —, and **per source** `SourceAllowed` decides whether it is asked. A third source therefore needs only an enum entry and an endpoint in the catalog; the loops, the search (`ForeignCandidatesAsync(quelle, …)`) and the fetch (`EndpointFor(provider)`) do not change.

(5) **The gates stay unchanged:** `DownloadOrder` decides **who is asked first** (and thereby who leads the ranking) — not **whether** it is asked. The leading rank stage is a **rank** in the inquiry order (`QuellenRang`, 0 = first), with two sources the same statement as before, with three correct without a rebuild. The significance term (F-M491) is **not** touched. Films are untouched: `ForeignCandidatesAsync` exits itself without series/season/episode before it touches the network (F-M480/F-M503).

**The upload does not have this error** (its chain asks every source per candidate, a failure is logged as a warning and the next source keeps running, F-M495). There only the order derivation was two-valued and now uses the same `SourceOrder` helper.

**Remaining one-source assumption:** the main search is SubDL's id search (`RunV2SearchAsync` via `ScribeApiClient`, with id check, HI pool and quota paths) and delivers the candidates of the leading SubDL source itself. Converting it to the endpoint catalog would be an own rebuild and is named as `MainSearchSource` (an alias on `SourceOrder.MainSearch` — inquiry order and pipeline thereby read the same statement). Verified by T226.

**F-M495 [D]:** **The upload too asks both endpoints one after the other, in the configured order.** Until here the run chose exactly **one** target (`vonZweiter`) and took the second source only when the first had rejected. Afterwards exactly one source stood in the fields.

Now a **chain** runs: source A is attempted, then source B — in the configured download order (no own setting, no new GUI option) —, and every source gets its own attempt. Before the start of **every** endpoint its **toggle** is asked via **one** helper (`SourceAllowed`, the same checkpoint as gate and collection stage). Off means „skip this source" with a log line (`source {Source} skipped: that source is switched off`), not „end the chain".

The existing gates remain and are asked **per source** instead of being abolished: (a) „this source already has it" via its timestamp and id fields (F-M488/F-M490), (b) origin via `Provenance.MayUploadTo` — known means **only** to the own source, unknown everywhere (F-M487). A forbidden target is skipped and named (`cross-source`, `already-uploaded:<Quelle>`). An **error** at source A does not prevent the attempt at source B (principle: the priority always goes; if the second cannot, that is acceptable) — the exception is logged as a warning, the chain keeps running.

After the chain **both** id/timestamp field sets are set, as far as the respective source took it. The SubDL-specific id follow-up inquiry (`mySubtitles`) runs only when SubDL really took it. Verified by T214.

**F-M499 [D]:** **The upload queue too asks per source — the second endpoint gets its attempt all the way into the queue.** Measured at 16:04 in the testbench: a run had uploaded 27 embedded FR tracks via SubDL. Afterwards the seeder enqueued **0 episodes** (`scan finished (upload) — 0 upload queued`), so no further run started, and the second endpoint never got its own attempt.

Cause was the question „already uploaded" in the queue: it ran via `ArePositionsTerminal`, `CountKnownPairs` and `IsSidecarUploaded`, and those read `Status=Uploaded` — that means „uploaded somewhere" (F-M489 has abolished exactly this reading in the upload itself).

Now the condition is per source. `IsUploadTodo` runs over the sources that **switch and configuration** jointly permit (`IsUploadEnabled` **and** `IsConfiguredForUpload`, F-M477/F-M497), and the item is todo as soon as **one** of these sources does not yet have its own mark (`IsUploadedTo(…, provider)`, F-M488/F-M490 — in `embeds` **and** `sidecars`). The blind readers remain but are no longer used by the queue: `ArePositionsTerminalFor`, `CountKnownPairsFor` and `IsSidecarUploadedTo` are their per-source counterparts, and „this source has it" is read via the same rule at all three.

A **rejection** stays source-neutral: it is a verdict about the subtitle (structure, running time, language check), is written before every source choice, and reading it per source would hold the track open for the other source forever.

The language remains the source's business — here **no** common language or codec mapping is introduced. Concept decision: the mapping stays tvst specific; the other mapping is SubDL specific. So tvst maps in `TvSubtitlesClient`, SubDL in `ScribeApiClient`, and the pair counter keeps using SubDL's own mapping without deciding a language question with it.

**Second part, measured at 16:17 in the live run:** the seeder enqueued 27 episodes, and the pipeline threw them **all** away again (`[SubDL] SKIP {File} — upload file-complete`). The run ended with `0 uploaded` — the same source-blind question still stood in the head of the run. The file mark `SubtitlesUploadedAt` says „this file is done", not „who made it done", and tvsubtitles had no track yet on these files, so it never got its turn.

The mark stays source-blind — it describes the file, not the endpoint — and its per-source counterpart `IsSubtitlesUploadedFor(mediaHash, provider)` filters it at the source. It holds only when it stands **and** every embedded track is done for **this** source (`IsEmbedTerminalFor`, i.e. the source's own mark or a source-neutral rejection — the same reading rule as in the upload itself).

The run skips a medium only when **none** of the switched-on **and** configured sources is still open (`UploadSources()`; in the dry run without the configuration question, F-M496) and names them in the skip log. If a source is open, it stands in the detail log. Without a switched-on source and without track evidence there is **no** skip: then the run works the item instead of putting it aside on suspicion for all. Verified by T220 and T221.

**F-M500 [D]:** **The SETTLE verdict too („is this subtitle already uploaded") asks per source — an upload at SubDL does not settle tvsubtitles.** Measured at 16:24 in the live run: the run processed the 27 embedded FR tracks but ended with `0 uploaded | 34 rejected, 61 stream(s) skipped`, and **every** line read „identical subtitle already uploaded earlier (F-M298)".

The place is `Registry.RecordSkippedContent`, called from four points of the upload path (reject replay embedded and loose subtitle, QA dedupe, skip of the chain). It decided the reason `duplicate-content` via `IsContentUploaded` — i.e. via „uploaded somewhere". If the text lay at SubDL, tvsubtitles counted as done and never got an attempt.

Now the verdict takes the source along. `IsContentUploadedFor(contentHash, provider)` answers per source from that source's **own** mark (timestamp, own id, for SubDL the legacy line `Uploaded`+`ScribeId`, F-M488/F-M490), and `RecordSkippedContent(…, settledSources)` writes the `Uploaded` line **only** with the marks of the sources that really hold the content. A source without the content stays open.

The rule stands ONCE in `UploadPipeline.SettleDuplicateContent`: if the content lies at one source and an **other** is still open (switched on, configured, without the content), the candidate counts as **not** settled, the rejection is not written, and the candidate goes on to the chain. There `UploadGate` asks per source, and SubDL recognises its own text as `already-uploaded:subdl`. **Pure content dedupe against duplicate entries at the SAME source remains:** the same content may go up at tvst although it lies at SubDL, but not twice at tvst. A **rejection** stays source-neutral, and `duplicate-remote` (the server's verdict) is likewise no source evidence.

**The origin gate applies unchanged strictly and is only read.** Concept decision: a subtitle downloaded from one source is never uploaded to any source — not back to the source it came from and not to the other. The settle path asks `Provenance.MayUploadTo` before it lets a candidate run on; a subtitle with **known** origin gets no attempt on this path either, and `IsEmbedTerminalFor` reads the same origin, so that such a track is not enqueued again in every run.

**Unknown resp. external** origin (embedded tracks, loose `.srt` without origin) may go to both endpoints, in chain order and per source with its own mark. The queue reads the same question (`ScribeSeeder.SidecarsNeedWork`: known is no longer a skip when the **other** source holds the content). An `Uploaded` line **without** a source mark (settle from before F-M500, pack line) still counts as SubDL evidence, so that this text does not go to SubDL a second time. For tvsubtitles it does not count — otherwise the rebuild would continue the measured defect. Verified by T222.

**F-M501 [D]:** **The tvst series number stands in the plugin database, and a missing series is created with the TMDb title.** Concept decision: the tvst series number goes into the store on the same level as the TMDb show id and the TMDb id. The TMDb title leads, also for duplicate entries. The series lookup is a similarity search after all: case ignored, the ampersand counts as the same word as and, spacing is flexible, and the match stays tight.

Until here the endpoint resolved the series on EVERY call from the **file name** (`MediaNameParser`) and compared with „contains" — a guess about a spelling, and the number stood nowhere, which is why the plugin database could never learn it. A series the site does not carry was never created.

(1) **The field `MediaEntity.TvstShowId`** (`string?`) sits directly next to `TmdbId`/`ImdbId` — no own table, because it answers the same question: which series IS this file. Schema **12 → 13** with migration at start (`EnsureMediaColumns`: `ALTER TABLE media ADD COLUMN TvstShowId TEXT NULL`, bound to the column list, failure logged and swallowed). An existing plugin database stays valid, all lines read the field as `null` = „not yet determined".

(2) **The order of resolution** (the path that searches and creates the series) is fixed. **a)** if the number stands at the medium, IT is used — **no network access for the search, no comparison, no creation**.

**b)** otherwise the TMDb title is searched in the site's series list, **compared tightly** (`NormalizeShowName`: upper/lower case irrelevant, `&`/`and`/`und` as the same **word**, whitespace to one space, otherwise **equality** — no substring, no Levenshtein, no token quota, no cutting of leading articles, no year tolerance). A hit is written into the medium and used.

**c)** no hit: create with `name` = TMDb title, `year_s` = TMDb first-air year, `seasons` = TMDb season count **limited to 1..22**. The own check `BuildAddShow` now likewise permits only 1..22 instead of 1..100, because the site's select field does not reach further and a larger value would be silently pulled to 22. Then fetch the series list **again** and search tightly again: **only when the number stands there** is it written. An unclear answer (timeout, exception, page without select field) is followed up **once**; if it stays unclear **nothing** is written, a line is logged and tvst is skipped for this medium. **d)** creation happens **at most once per medium and run** (`BeginRun` clears the lock at the start of the run), so that a failure is not attempted again on every episode.

(3) **None of this blocks the chain:** every outcome is a result, not a throw — if the number is missing or the creation fails, tvst is skipped (`Skipped`) and SubDL gets its attempt as before. Without a TMDb identifier or without a TMDb series record it is likewise skipped instead of guessed. The TMDb record (name, original title, first-air year, season count) comes from `TmdbImdbResolver.SeriesInfoAsync` (`/tv/{id}`, cached).

(4) **The dry run creates nothing and writes nothing** (`would-create`, no POSTs). The endpoint uses the number from the ticket (`UploadTicket.TvstShowId`) and then fetches the series list **not at all**; only without a number does it search the name, with the same tight comparison. Verified by T223.

**F-M502 [D]:** **The language check of the tvst upload runs via a tvst-specific bridge from ISO to the site's codes — and only there.** Concept decision: the mapping stays tvst specific; the other mapping is SubDL specific.

Measured: `TvSubtitlesClient.Languages` is **complete** — the site's 24 codes, congruent with the real form `/add.html` —, but four of them are **not ISO**: `gr` instead of `el`/`ell`/`gre`, `cz` instead of `cs`/`ces`/`cze`, `cn` instead of `zh`/`zho`/`chi`, `jp` instead of `ja`/`jpn`.

Jellyfin delivers languages as **three-letter codes** (`gre`, `cze`, `chi`, `jpn`), configuration and target languages partly as **two-letter codes** (`el`, `cs`, `zh`, `ja`). If such a code arrived, the check of `BuildUpload` found nothing and the upload was rejected with „language must be one of the site's codes".

Now: (1) **`TvSubtitlesClient.SiteLanguage(code)`** is the only mapping place. It knows the four deviations in every common spelling (`el`/`ell`/`gre` → `gr`, `cs`/`ces`/`cze` → `cz`, `zh`/`zho`/`chi` → `cn`, `ja`/`jpn` → `jp`) and the remaining site languages in their ISO-639-2 form (/B and /T). These are: `eng`→`en`, `spa`→`es`, `fra`/`fre`→`fr`, `deu`/`ger`→`de`, `pob`→`br`, `por`→`pt`, `rus`→`ru`, `ukr`→`ua`, `ita`→`it`, `ara`→`ar`, `hun`→`hu`, `pol`→`pl`, `tur`→`tr`, `nld`/`dut`→`nl`, `swe`→`sv`, `dan`→`da`, `fin`→`fi`, `kor`→`ko`, `bul`→`bg`, `ron`/`rum`→`ro`. The site's own codes stay valid unchanged.

(2) **Upper/lower case does not count**, and a statement with region or script falls back to the base code: `zh-Hans`/`zh_CN` → `cn`, `ja-JP` → `jp`, `es-419` → `es`. The **one** exception is the region that IS the language: `pt-BR` (also `pt_BR`) → `br` (Brazilian Portuguese), while `pt` and `pt-PT` stay European Portuguese (`pt`) — the site carries both separately, therefore this rule stands **before** the base-code reduction.

(3) **Unknown means `null`, not guessed:** what stands neither in the bridge nor in the language mapping is rejected as before, with **one** line that names the site's codes (`language must be one of the site's codes (ISO codes are mapped): …`).

(4) **The bridge applies at every language site of the client:** the check of `BuildUpload` (and thereby the field `lang`, which now always carries the **site code**). The language mapping `TvSubtitlesDownloadEndpoint.SiteLanguage` (which now only passes through) and the read-back `FindUploadedIdAsync`, which sends the searched code and the flag language of the entry through the same bridge. Otherwise it would not find an entry that the upload has just created.

**The upload's file name is not rewritten:** it keeps its ending, and the three letters for the name continue to come from the site's language mapping (`gre`, `cze`, `chi`, `jpn`, `pob`, `rum`). **No common mapping:** SubDL maps in `ScribeApiClient` and stays untouched (F-M499). Verified by T224.

**F-M505 [D]:** **The release field of the tvst upload carries the release GROUP, not the file name — and stays empty when the name names no group.** Finding on the site: in the release column of tvsubtitles.net stands the group. 193 entries of the first season of *Sample Series* read out — 2HD (28×), REWARD (24×), FQM (14×), GRP, POW4, CTU, LOL, DIMENSION, **91 entries empty**, and **not a single one** with dots.

Our upload carried the media file name instead: on `episode-26403.html` stood literally `Sample Series.S01E21.MULTI.1080p.WEB-DL`. The rest `.H265-GRP` was missing, because the site cuts the value at the hyphen server-side, and the group (GRP) did not appear in the field at all.

Rule: the field is filled from the release name via `SeasonPack.ReleaseGroup` (the same rule as for the download rank, F-M430). If the name names no group (`null`), an **empty field** is sent — that is a permitted value and the majority of the site, so neither a reason to refuse the upload nor an invention. The file name may no longer occur in the tvst ticket. Verified by T227.

**F-M506 [D]:** **The third source is a client for films alone — with its own mappings, its own resolver, and without any wiring.** Finding, recorded **exclusively reading** (no POST to `add.php`/`add-movie.php`, no upload, no film created): moviesubtitles.org has **no API** (`/api.php`, `/sitemap.xml`, `/rss.xml`, `/login.php`, `/panel.php`, `/upload.php` → 302 to `/`), everything runs via HTML. `movies-<A..Z|0>.html` **or** `search.php?q=` **or** `add.php?filter=` → `movie-<id>.html` → `subtitle-<id>.html` → `download-<id>.html` → **302 with a RELATIVE `Location`** → `files/<…>.zip`.

Three measurements forbid any reuse of the tvsubtitles mappings. The supported languages list has **13** instead of 24 codes (no `pt`/European Portuguese, no `cz`, `cn`, `jp`, `nl`, `sv`, `da`, `fi`, `ko`, `bg`, `ro`), and the file ending is the site's **two-letter code** (`Sample_Film_JJJJ.WEB-DL.GRP.en.zip`), not ISO3. The rip field knows **eight named values** (`DVDRip BluRay BrRip BDRip HDRip WEB WEBRip WEB-DL`) plus the empty value, which the select field carries **twice** (first and last entry) — so nine different values. `HDTV`, `HEVC` and `DVDSCR` are missing there and `WEB-DL`, `WEBRip`, `BrRip`, `HDRip` exist only here. `search.php` answers **HTTP 500 with a valid hit list in the body**; titles stand **inverted** (`Sample Film, The`); an unknown id looks like success (`subtitle-…` HTTP 200 with an empty title and `size: 9140 kb`, `download-…` 302 to `files/`).

Rule: (1) **Two own mappings per source** — `MovieSubtitlesClient.Languages` (13 values with display name, `portugese(br)` in the site's spelling, and the file code) and `MovieSubtitlesClient.Rips` (the nine values in form order); no common mapping with tvst and none with SubDL.

(2) **The language bridge knows only what the 13 give:** `eng spa fra/fre deu/ger pob rus uk/ukr ita el/ell/gre ara hun pol tur`, region only where it IS the language (`pt-BR`/`pt_BR` → `br`). `pt`/`por` (European Portuguese), `nl`/`dut`, `sv`, `da`, `fi`, `ko`, `zh`/`zho`/`chi`, `ja`/`jpn`, `bg`, `cs`/`ces`/`cze`, `ro`/`rum` and everything unknown deliver **`null`** — **no fallback to English**, no guess.

(3) **Rip: source before codec, and NO codec fallback.** `WEB-DL` stays `WEB-DL` (not `WEB`), `BluRay.x265` becomes `BluRay` — but `x265`, `HEVC` or `H.265` **alone** yield the **empty** value, not `HEVC`. tvst pulls a codec onto `HEVC` because its select field carries `HEVC`. This one carries no codec, and a codec as rip would be a claim about the source that the site does not make. For the same reason `HDTV` stays empty.

(4) **Resolution tight and without guessing:** the comparison key (`TitleKey`) lifts the article inversion (`Sample Film, The` = `The Matrix`) and otherwise applies exactly the three alignments from `TvSubtitlesClient.NormalizeShowName` (upper/lower case, `&`/`and`/`und` as word, whitespace). The **year must match** (a wrong year is no hit, not even „approximately"), and if **more than one** candidate remains, **nothing** is delivered — the site has no year search and no desired id (`filter=dune` → five films).

(5) **All parsers are `static`** and take the HTML as a string; the language of an entry comes from the **flag image of its own block**, and free rip values of old entries (`1080p`, `720p.BlueRay`) stay — the nine values are a **write** list.

(6) **Download:** the 302 is evaluated (target **relative**, parentheses such as `ru(2).zip` remain part of the name), decided on the **bytes** whether a zip (`PK\x03\x04`) or a bare `.srt` came. And from the zip the file with the language code is taken, otherwise the first. `parts`>1 is **marked** in the result (`Members`, `IsMultiPart`) instead of being silently glued together — that is a cut film, not a pack. A target `files/` is the **error signature** and is refused.

(7) **Upload:** the fields literally as the form (`tvid lang rip release author UFile UFile2 UFile3 comments go`), `go=1`. **`author` is absent entirely** when it is empty (a missing part does not overwrite a prefill). **`release` carries the release GROUP** via `SeasonPack.ReleaseGroup` (the same rule as F-M505), **never the file name**, and stays empty when the name names no group. `comments` carries the identifiers and the client (TMDb/IMDb + assembly version); `UFile2`/`UFile3` go along only when they are filled.

The check runs **before** building: `tvid` > 0, language in the mapping (ISO is mapped), rip in the mapping **or empty**, at least one id, file not empty, ending `.srt`/`.zip` — otherwise `ArgumentException` with **one** line and **no network call**. `dryRun` comes from the caller and is never read from the configuration.

(8) **None of this is wired:** no configuration field, no plugin database column, no endpoint, no entry in the source catalog — that is stage 2. The client stands alone so that the protocol can be proven against the recorded pages before anything depends on it. Verified by T228.

**F-M507 [D]:** **The third source is a provider — and it is responsible ONLY for films; TMDb decides the media kind.** Concept decision: the third source carries the series to tvsubtitles.net and the films to moviesubtitles.org, for upload and download alike; what a title is gets resolved via TMDb; SubDL does not differentiate and stays responsible for both. Stage 2a wires the **download** of it; upload path, GUI fields and documentation chapter of the source are stage 2b.

Rule: (1) **The assignment stands in ONE place** (`SourceOrder.AppliesTo(provider, isSeries)`). SubDL does not differentiate and stays responsible for **both**; tvsubtitles.net carries series (`isSeries`), moviesubtitles.org carries films (`!isSeries`) — mutually exclusive. The media kind comes from the **TMDb resolution** (`isSeries` after `VerifyIdsAgainstTmdbAsync`/`ResolveByMultiSearchAsync`), **never** from the file name and never from the library name.

With one medium only ONE of the two pages is thereby ever applicable. The order setting (`DownloadOrder`) therefore in fact decides only between SubDL and the responsible page, and `DownloadSourceOrder` needs no third value.

(2) **The source's two switches** (`MovieSubtitlesDownloadEnabled`, `MovieSubtitlesUploadEnabled`, both `bool?`) fall contrary like with tvst (F-M503): `null` → download **on**, upload **off**; an explicit `false` stays off, an explicit `true` holds. The old switch (`DownloadEnabled`) does **not** answer for this source (F-M477). `HasProvider` is true for it, `IsConfiguredForDownload`/`IsConfiguredForUpload` too — the site takes no access.

(3) **The origin knows it** (`Provenance.Name`/`Parse` = `moviesubtitles`), and the one rule remains: a **known** origin is not uploaded to **all** targets (F-M487).

(4) **Plugin database, schema 14:** `sidecars` and `embeds` get `MoviesubtitlesDownloadId`, `MoviesubtitlesUploadId`, `MoviesubtitlesUploadedAt`; the medium gets `MsubMovieId` (`string?`) on the same level as `TvstShowId`/`TmdbId`. Added at start (`EnsureReportColumns` for the two subtitle tables, `EnsureMediaColumns` as a list for the medium), every `ALTER` bound to `PRAGMA table_info`, a failure logged and swallowed. Existing lines stay untouched and read the new fields as `null`. The upload timestamp and the upload id are written only in stage 2b.

(5) **The download path** asks per medium only the responsible sources (`DownloadQueryOrder(isSeries)`), every applicable source **once per side with the whole language list** (F-M1188), without early exit. The gates (`SourceAllowed`, wired endpoint) stand before the inquiry.

For the film page the resolution runs via the **TMDb** data: `TmdbImdbResolver.MovieInfoAsync` delivers title and year, `MsubMovieResolver` reads `MsubMovieId` from the medium or searches it (title **and** year, compared tightly, inverted spelling, nothing on ambiguity) and writes it firmly. `MovieSubtitlesDownloadEndpoint` fetches the ONE film page (cached 15 minutes) and filters the entries via the language **of their flag**. Films without year, without a TMDb record or without an unambiguous hit get **one log line and no error** — the other sources keep running. The ranking of the hits stays unchanged (inquiry order → pack → text score); the significance term (F-M491) is not touched.

(6) **The upload path does not know the source.** Concept decision: rather than upload wrong languages, nothing is uploaded. `SubtitleEndpointCatalog.HasUploadPath` is false for it in stage 2a, and the chain order is cut to that. It does **not even stand there as a dead entry**, because the chain has exactly one branch for „everything except SubDL" (tvst) and a dead entry would get its endpoint.

**Continued by F-M508:** the upload path exists since stage 2b, `HasUploadPath` is true for it, and the chain has no „everything else" branch any more; it stays locked via the switch (default: off). Verified by T229/T230.

**F-M508 [D]:** **The upload path of the film endpoint is built, wired and LOCKED — it is released only after a proven language mapping.** Concept decision: the series go to tvsubtitles.net and the films to moviesubtitles.org, for upload and download alike, and rather than upload wrong languages nothing is uploaded. Stage 2b builds the path and does **not** arm it.

Rule: (1) **One endpoint, one ticket, one film** (`MovieSubtitlesUploadEndpoint`, `IUploadEndpoint`, `Provider = MovieSubtitles`, `Wired = true`): the ticket carries title, year, `MsubMovieId` and the release name. Season or episode in the ticket are **rejected** („a film has no season and no episode"), a season pack likewise — a film has neither.

(2) **The number leads from the plugin database:** `MsubMovieId` is used when it is set (then the endpoint does not ask the site's search at all). If it is missing, it resolves via title **and** year, and without a year nothing is guessed.

(3) **The payload comes from `MovieSubtitlesClient.BuildUpload`**, unchanged: `tvid lang rip release`, then `author` **only when set** (the plugin carries no author; a missing part does not overwrite a prefill), then `UFile`/`UFile2`/`UFile3`, finally `comments` and `go`. `release` is the release **group** from the release name, never the file name (F-M505).

(4) **No invented id, no invented moderation:** what the site says on acceptance is **not proven**; the endpoint passes the text of the answer through, reports success only on HTTP 2xx and returns `Id = null` („accepted, id unknown"). The identifier is assigned by the chain as `own:moviesubtitles:<Zeit>:<hex>` (F-M488). A non-2xx is a rejection that names the status and carries the site's text.

(5) **The chain is a loop over the responsible sources** (`UploadSourceOrder(isSeries)` → `SourceOrder.ForMedia`), no case distinction „SubDL or everything else" any more: for a series SubDL and tvsubtitles.net stand in it, for a film SubDL and moviesubtitles.org. Per source: own switch (`SourceAllowed`), own configuration, own gate (`UploadGate.May`), own dispatch (`SendToSourceAsync`), **own result** in a files area per source, **own mark** and **own timestamp** (`MarkOf`), and an error at one source does not end the chain.

`UploadGate.Decide` knows the third endpoint (`MovieSubtitles`, `AllowedCount`), `IsUploadedTo`/`IsContentUploadedFor` read its columns, `RecordSkippedContent` writes its timestamp, the mark-less line counts its mark too.

(6) **The lock is hard:** `MovieSubtitlesUploadEnabled` is `bool?` and **off** in the unset case (F-M503 rule). That a source therefore does not send stands as a line in the run („skipped: that source is switched off, nothing sent", in the dry run „DRY-RUN … not sent"). **In this stage the endpoint is checked exclusively against fixtures — no POST to the site, not even as a test.** Verified by T230.

**F-M509 [D]:** **Two sources, not three: SubDL and the tvst family — and the family resolves to its endpoint by media kind.** Concept decision: the sources separate into SubDL and the tvst family; the tvst family is split within itself into tvsubtitles.net and moviesubtitles.org.

Rule: (1) **At the top level there are two sources** — SubDL and the tvst family. The family is **split within itself** into tvsubtitles.net (series) and moviesubtitles.org (films); which of the two is asked is decided **solely** by the media kind from TMDb (`SourceOrder.FamilyPage(isSeries)`).

(2) **The order applies at family level**, not at page level: `DownloadSourceOrder` stays **two-valued** (SubDL first / tvst first) — there is **no third value**. „tvst first" means tvsubtitles.net first for a series, moviesubtitles.org first for a film, then SubDL; „SubDL first" is the reverse. Thereby the setting acts in **both** media kinds; the gap from F-M507 („tvsubtitles first" had no effect on films because SubDL always led) is closed.

(3) **`SourceOrder.ForMedia(order, isSeries)`** delivers exactly **two** entries in every media kind: the family's endpoint for that kind and SubDL, in the configured order; `FamilyFirst(order)` and `InFamily(provider)` say the same one level down.

(4) **The upload follows the same order** (there is still no own upload setting, F-M495), and there too the endpoint of the family that carries this kind stands in every media kind.

(5) **The GUI shows the family as one source with two endpoints:** a common heading over the two switch pairs (download/upload per page), then the two-valued select field of the order. It is **one source with two endpoints**, not three sources. Verified by T230.

**F-M510 [D]:** **The first film run on a film library says WHICH endpoint was asked, WHICH source delivers the winner — and the title comparison against TMDb separates a bracketed year.** Measured at 22:12 on jf-test (first film library `Movies_Test`, `Sample Film (2023)`, TMDb 872585, IMDb tt15398776, `DownloadLanguages` EN, dry run, `DownloadOrder` tvst-first):

```
[V] [tvsubtitles-D] Sample Film (2023).mkv [EN] — 2 moviesubtitles candidate(s), 9 subdl candidate(s), order moviesubtitles, subdl
[V] [SubDL-D] DRY-RUN Sample Film (2023).mkv [EN] → MA (score 0, hi=no)
[V] [SubDL-D] [TMDB] strict title+year test found no hit for "Sample Film (2023)" (2023) — not confirming
[V] [SubDL-D] Sample Film (2023).mkv — 1 language(s) closed by the QA budget this run; nothing left to search
```

Three findings, three rules: (1) **The label of the collection line is the endpoint that was asked, no fixed text.** The line counted correctly (`moviesubtitles` stood in the count), but its label claimed the **series** page of the family — the text stood fixed in the code. It now comes from `SourceOrder.FamilyPage(isSeries)`, the one place where the media kind selects a page: film → `[moviesubtitles-D]`, series → `[tvsubtitles-D]`.

The **statement** of the line stays unchanged — candidates **per asked source** and the inquiry order. The count keeps running over the list of sources, not over a fixed name. The same applies to the shared lines of both directions: the upload dry run and the count read `Provenance.Name(quelle)`. A fixed label remains permitted only where it stands in the **own** endpoint branch (the film endpoint calls itself `[moviesubtitles]` in its film branch).

(2) **The dry run names the winner's origin.** The line reads now `DRY-RUN <Datei> [<Sprache>] → <Release> (<Quelle>, score <n>, hi=<ja|nein>)` — with two asked sources, „who won" is exactly the question a dry run is to answer. The source comes from the **candidate** (`cand.Provider`), not from the inquiry order: only the candidate knows where it comes from. `score` and `hi` keep their place and order, the line shape of the other suites is untouched.

(3) **A final bracketed year belongs separated off before the TMDb title comparison — only there, and only a final one.** `Sample Film (2023)` + year 2023 found nothing, because **both** the search inquiry and the year hit carried the name with the year statement. TMDb carries the film as `Sample Film` (`release_date` 2023-07-19). `TmdbImdbResolver.ComparisonTitle` removes **one** final `(Jahr)`, `(Jahr–Jahr)` or `[Jahr]` (also with `-`/`–`/`—` as span) and is used at **both** title searches (type-neutral `search/multi` and typed `search/movie|tv`), together with the cache key, so that the second inquiry does not cost again. A separation is logged in the dry-run trace as `title for the compare: "<roh>" → "<rein>"`. **Only for the comparison:** the display name of the item, the file name, the loose subtitle name, the pack formation and `MatchesRelease` read the raw name unchanged — nothing is renamed. **Sample Title (Sample Subtitle_ Live …)** therefore stays as it is, likewise **Sample Film 2049** (year in the title, without brackets) and the doubling `O Beautiful (2002) (2002)` (only ONE final year goes).

(4) **Finding without change — „closed by the QA budget" is wrongly labelled in the dry run** (decision open): `closedLangs` has exactly two sources, „not available" and the branch `if (savedAny)`. The dry run sets `savedAny = true` (F-M22, „would have saved") and thereby closes the same language without **any** QA gate having been asked. Evidence: the same run reports „1 would have saved … 0 lang not available", and the plugin database contains **no** `rejected_candidates` line for this medium (the three present belong to another episode). So it is **no** spent budget and no budget of the second source — it is the would-save mark. The comment at the log line records that; the text itself is **not** changed. Verified by T231/T232.

**F-M511 [D]:** **The quality from the release name is pulled onto a rip value of the film page for the film upload — once in the endpoint, before the form.** Finding on jf-test (first film upload after F-M508): the chain passed the quality **raw** into the ticket (measured `"web"`), `Api/Endpoints/MovieSubtitlesEndpoints.cs` gave `ticket.Rip` raw to `MovieSubtitlesClient.BuildUpload`, and the client accepts only the nine values of its select field. The answer is `ArgumentException` with the wording „rip must be empty or one of: DVDRip, BluRay, BrRip, BDRip, HDRip, WEB, WEBRip, WEB-DL (Parameter 'upload')", from that `Ok=false`. Only the **empty** statement got through: so **every** film upload failed.

Rule: (1) **The mapping is mandatory on the way into the form** — `MovieSubtitlesClient.RipFromQuality(ticket.Rip)`; the language mapping is the site's (F-M506): `web`→`WEB`, `1080p BluRay x264`→`BluRay`, `WEB-DL`→`WEB-DL`, `HDTV`→empty (this site does not know it), `x265`→empty (no codec fallback), empty→empty.

(2) **It sits in the ENDPOINT, not at the call sites:** the endpoint is the one seam of every film upload (chain as well as direct call). The chain keeps passing the raw quality in — as it does for the series endpoint, where `TvSubtitlesClient.RipFromQuality` does the mapping (F-M498).

(3) **Dry run and the real case are the same body:** the payload is built **once before** the dry-run branch, therefore the dry run shows byte-identically what the real case sends.

(4) **The mappings stay separate** (F-M506): the film page keeps `WEB-DL` where the series page writes `WEB` — borrowing the foreign assignment would mean sending a value that the select field of this page means differently. Verified by T233.

**F-M512 [D]:** **The seeder determines the media kind from the PLUGIN DATABASE (TMDb-corrected) — Jellyfin's type is only the fallback.** Concept decision: the type is determined based on TMDb.

Finding: `ScribeSeeder.IsUploadTodo` read `item is Episode ? true : item is Movie ? false : null`, i.e. **Jellyfin's** type. The pipelines however correct the kind from the file name and from TMDb (`UploadPipeline`: file name, then `verified.IsSeries`) and write it via `ContentHashRegistry.PatchMediaMetadata` into the media line — the seeder **never** saw the correction. Consequence on a deviation Jellyfin↔TMDb: Jellyfin says film, TMDb says series → the queue considered only the **film endpoint**, an open tvst source **never** got the item. Conversely a never fulfillable endpoint was enqueued anew in **every** scan (no-op runs).

Rule: (1) **First source is the plugin database:** `ContentHashRegistry.MediaKindIsSeries(mediaHash)` answers `true` (series) at `media.IsSeries`, `false` (film) only for a **resolved** line (it carries the IMDb/TMDb identifier of the same patch) and `null` when the line proves nothing. `false` alone is no evidence, because any arbitrary line (`EnsureMedia`, `MarkSearched`) stands on the default value and a series would thereby wrongly become a film. Reason in the code: the media line is the **only** place where a run deposits the TMDb-corrected kind.

(2) **The access stays cheap:** ONE inquiry via the primary key per item, no network call, no TMDb request in the scan; the media hash comes from the same OSHash cache the seeder asks anyway.

(3) **Otherwise Jellyfin's type, otherwise both endpoints:** without an answer from the plugin database the item type decides (episode/film). If that is unknown too, `null` remains, and **both** endpoints of the family stay — „rather one item too many" (F-M499/F-M509), no narrowing that would lose an item.

(4) **The selection itself stays with `SourceOrder.AppliesTo`** (F-M507/F-M509): better proven is the media kind, not the rule. Verified by T234.

**F-M513 [D]:** **A missing film is created on upload — with a tight duplicate-entry guard, and the new number is looked up instead of guessed.** Concept decision: a film that moviesubtitles.org does not carry is created on upload and the subtitle uploaded for it, and the creation is tested once.

Finding: `MovieSubtitlesClient.BuildAddMovie`/`AddMovieAsync` were **not built** until then („Films are only created when the resolution answers cleanly and the language mapping is proven"). Both are proven now (live evidence: film download 5819, film upload 23716/entry 133347).

Rule: (1) **Payload:** `BuildAddMovie(name, year)` builds `name`, `year`, `go=1` in the order of the form and checks BEFORE sending — an empty name and a year outside 1888..current year+3 are an `ArgumentException` without a request. A one-letter title is permitted. `BuildAddMovieBody` makes the multipart body out of it including the boundary, so that dry run and the real case are **byte-identical**.

(2) **The site's answer is unproven** (no POST was ever made): `AddMovieAsync` does not interpret it. On 2xx it **looks it up** — the same tight search as before (`CheckForAddAsync`, title + year, all spellings) — and takes the number from the hit list. If the follow-up search names nothing, the result is `created-id-unknown` („created, id not readable") **with the text of the answer** and without an id. A non-2xx is `http-error` with `Ok=false` and the status as reason; a rejection invents nothing and does not search either.

(3) **The duplicate-entry guard is tight and decides in ONE search round** (`CheckForAddAsync` → `ResolveForAdd`, `TitleMatches`/`TitleKey`). *same year and exactly one line* → take this number, create nothing (`take`). *title exists with a different (or unknown) year or in more than one line* → **do not** create (`refuse`, the found year and the hit count stand in the result, so that the log line can name them — the user does not want duplicates). *no title hit, but at least one readable answer* → create (`create`). *no readable answer* → `unclear`, likewise **do not** create („does not exist" is unproven). The decision stands in the result object (`MovieSubtitlesAddCheck`), not only in the log.

(4) **The creation sits in the upload path, nowhere else:** `MsubMovieResolver.ResolveOrCreateForMediaAsync` is the only version that may create. `ResolveForMediaAsync` (download path) stays unchanged and never creates. It is called only from `UploadPipeline.SendToMovieSubtitlesAsync`, i.e. only when the upload switch of the film endpoint is on (gate/`SourceAllowed`).

The line reads fixed `[moviesubtitles] '<Titel>' (<Jahr>) neu angelegt — Id <n>`; the new `tvid` goes **immediately** via the same `Persist` method as the resolution into `MediaEntity.MsubMovieId`. The dry run builds the same payload, reports its size (`would-create`, `AddMovieBytes`) and sends nothing.

(5) **The endpoint stays transport and creates nothing** — if it lacks the number, it searches it and refuses with 'film not resolvable on moviesubtitles.org by title and year'. A second creation place would be a second way to a number nobody checked. `ReportBrokenSubtitles` is untouched. Verified by T235.

**F-M515 [D]:** **The answer on `add-movie.php` is read at two live-proven markers — „created" is said only by whoever read the site's sentence, and an id never comes from the answer.** Live measured against moviesubtitles.org — supplement to F-M513, whose point (2) „the answer is unproven" is thereby overtaken.

(a) **The form.** `GET /add-movie.php` answers 200 with **8399 bytes**, `<form action="/add-movie.php" method="post" enctype="multipart/form-data">` and exactly the fields `name` (text), `year` (text, `maxlength=4`), `go` (hidden, `1`), submit `Send`.

(b) **The wrong way.** A POST with `application/x-www-form-urlencoded` and `go=Add movie` gets 200 and **the same form** back — no message, no entry; that is **no** creation, yet looked like one to the plugin.

(c) **The success.** A POST as multipart with `go=1`, `name=The Little Rascals`, `year=1994` answers **200, 8467 bytes**, in the body `<div class="subtitle2"><b>Movie has been added. Thank you.</b></div>` — **no `Location`, no film id, no link**.

(d) **The duplicate case.** The same POST a second time answers **200, 8459 bytes** with `<div class="subtitle2"><b>This Movie already exist</b></div>` (the site writes „exist"). The same sentence came for `Project Hail Mary` (2026), although search, `movies-P.html` and `add.php?filter=` do **not** carry the film — the sentence therefore proves only the refusal, not the findability.

(e) **After the creation.** The search (`POST search.php`, `q=Little Rascals`) found **0** hits, `movies-L.html` stayed byte-identical (478353 bytes, no „Rascal"), `add.php?filter=Rascals` delivered **0** lines, the statistics stayed at `Movies: 23368`. The newest film page `movie-26230.html` carries the year `(1994)` with an **empty name**, `movie-26231.html` and following do not exist — the id is thereby **not proven by title**, and none is claimed.

Rule: (1) **The request is multipart/form-data with `go=1`** (`BuildAddMovieBody`), byte-identical in the dry run.

(2) **Classification runs at exactly two markers** (`ClassifyAddMovieAnswer`): `Movie has been added` → created, `This Movie already exist` → refused; **everything else** — including the unchanged form — is `rejected` with `Ok=false` and the text excerpt as reason. There is no third proven sentence, so none is invented either.

(3) **`Ok=true` only with the success marker**; a 2xx alone is no creation any more.

(4) **„already exists" leads to exactly ONE follow-up search** (`CheckForAddAsync`, title + year, all spellings), **never to a second POST and never to an error**. If the search names the film, its number is the result (`exists`); if it does not name it, the result is `exists-id-not-readable` — no `tvid`, no upload.

(5) **The id always comes from the follow-up search**, never from the answer (which names none): `created` resp. `created-id-unknown`. In the resolver the branches `MsubMovieStatus.ExistsFound` (number stored, nothing created) and `ExistsWithoutId` (nothing stored, no upload) are visible, and the log lines name the site's sentence word for word.

(6) **The finding stays reported as open:** that a created film is not findable via search/letter list/filter is a property of the site, not of the client — the client therefore says „created, id not readable" and uploads nothing. Verified by T237.

**F-M516 [D]:** **A missing series is created with the site's form, the answer is read at ONE proven marker, and the series number comes from the site's search — not from the answer and not from „highest id + 1".** Concept decision: the creation of a missing series runs in the plugin, with proven answer evaluation and without a guessed number.

Starting point: the path was built (`TvstShowLookup.cs` → `TvSubtitlesClient.BuildAddShow`/`AddShowAsync`), but **never ran** — no creation entry in the log of the test instance or in prod. The three known series numbers (4238 *Babylon Berlin*, 4239 *The Thundermans*, 4240 *Cunk on Earth*) came from a search, not from a creation.

Finding, exclusively reading plus **exactly one** real creation: (a) **The form** (`GET /add-tvshow.php`, 13767 bytes) reads `<form action="/add-tvshow1.php" method="post" enctype="multipart/form-data">` and stands — like the upload form — in a broken nesting (`<table><form …>`). It has **exactly four fields**: `name` (text), `year_s` (text, `maxlength=4`), `seasons` (text, `maxlength=2`), `go` (hidden, `1`, behind the submit line, still inside the form). The submit button `Send` carries **no `name`** and therefore does not go along. No captcha, no token, no account, no comment field, no external identifier — the name is the only key.

(b) **Our client's body was already correct in form** (multipart, four fields in form order, Referer `/add-tvshow.php`), but **unchecked**: `AddShowAsync` returned only `Status`/`Text`, the resolver demanded `Status is 200..299` and would have read the real answer as an error.

(c) **The answer, measured on a real creation** (`Weissensee`, 2010, 4 seasons; absence proven beforehand by search **and** by the complete series list — 0 hits among 2.772 entries, no spelling variant): `POST /add-tvshow1.php` → **HTTP 302**, body empty, `Location: https://www.tvsubtitles.net/add-tvshow.php?done=yes`. This page prints `<div class="subtitle2"><b>TV-Show has been added. Thank you.</b></div>`. **No id, in no form.** The „TV Shows" counter of the sidebar stayed at **2768** (before and after the creation) — reading a creation off the counter is no evidence.

**„Already exists" and a refusal are NOT proven:** a second POST would either have produced a duplicate entry (a creation cannot be deleted on the site) or proven nothing.

(d) **The id** stood immediately afterwards in the site search (`GET /search2.php?qs=Weissensee` → `<a href="/tvshow-4242.html">Weissensee (2010-2026)</a>`) and in the select field of `/add.html` (`4242` → `Weissensee`). `/tvshows.html` did **not yet** carry it (2.772 lines before and after the creation) and is no evidence. The season count was taken over: `/tvshow-4242.html` answers 302 to `tvshow-4242-4.html`, title „… season 4", season links 1–4.

Rule: (1) **`BuildAddShow`** builds exactly the four fields of the form in its order (trimmed), `seasons` 1..22; a field the site does not have is not invented. **`AddShowAsync`** sends them as `multipart/form-data` to `/add-tvshow1.php` with Referer `/add-tvshow.php` — not URL-encoded (the error the film site has just shown). The **dry run** builds the same body, reports its size and sends nothing (check: same byte count as the real case).

(2) **Classification runs at exactly one marker** (`ClassifyAddShow`): `created` only when the target URL or the text names `done=yes` resp. „TV-Show has been added.". An error status (≥400) is `refused`; **everything else — including a 2xx with the unchanged form — is `unclear`** and is never output as a creation. There is no proven sentence for „already exists", so none is invented or guessed either.

(3) **The number comes from the search, then from the list** (`TvSubtitlesClient.SearchShowsAsync`/`ParseShowSearch`, fallback `ShowsAsync`), and both run through the same **tight** comparison (`ResolveShow`, F-M501). The site search is **soft** — measured: `Pagan Peak` delivers *Twin Peaks* and *Peaky Blinders* —, its result alone is no proof, and „no hit" means nothing there. The year range (`… (2010-2026)`) is cut off when parsing, otherwise the tight comparison would never find the name again.

(4) **The resolver decides on the evidence, not on the wording** (`TvstShowLookup.SettleStatus`). Series found **and** confirmed → `created`. Found **without** confirmation → `existed` (it stood there already, the number is stored, **no** second entry). Not found **and** confirmed → `created-id-unknown` (**nothing** is stored, honest log line). Not found **and** refused → `refused`; otherwise `unclear`. **Only** a number really seen is stored (`MediaEntity.TvstShowId`), at most one creation attempt per medium and run, none in the dry run.

(5) **None of this blocks the chain:** every outcome is a result, not a throw; without a number tvst is skipped for this medium and the other source gets its attempt. Verified by T238.

**F-M606 [U]:** **First ask whether the identifier is usable — then send.** Concept decision: whether the identifier is usable is asked before the upload, and nothing is sent when it is not usable. Measured on "The End Of Oak Street": the film does not stand at moviesubtitles, `add-movie.php` nevertheless answers `200`, the identifier is not readable — the attempt ended in a SKIP without proof. Now the film address fetches `add.php?let=<tvid>` before sending and checks whether the upload form stands there (language selection, `tvid`, film reference). If it is missing, **nothing** is sent and the reason `film-source-id-not-usable` is remembered (F-M605). If the page does not answer at all, that counts **not** as "not usable" — then it is sent as before and the result of the chain decides. Checked by T316.

**F-M1112 [M]:** **The usability question is asked at the form itself, and an unusable identifier gets one second chance.** Measured 19.12.2026: the question went to `add.php?let=<id>`, but `let` is the site's letter filter (`add.php?let=B`) — the answer was always the general A–Z page, and every film whose identifier the run already carried was refused and remembered; nothing was created. The address is now `add.php?tvid=<id>`, and the answer counts as the form when the language select and `tvid` stand in it (`movie-` is no longer part of the page). With an identifier the number is only checked. Without one, or when the check refuses, the title runs through the page's own search once — found titles are taken, missing ones are created (F-M734), and the new number is checked the same way. Dry runs ask nothing. Checked by T693.

**F-M607 [U]:** **Create → search → if the title does not appear, the pair is closed.** Concept decision: the title is created anew first, then searched; if it does not appear, the pair is skipped and closed. The order of the film address is thereby fixed: first it is created (`add-movie.php`), then searched (the search in the same call, `AddMovieAsync` reads the identifier from it). If the search names no identifier, the pair is decided and is not repeated. That holds for the two cases in which the page proves that the title stands there (`created-id-not-readable`, `exists-id-not-readable`), with a mark (F-M603), and for all others (`not-found`, `exists-other-year`, `create-failed`, `unclear`, `no-title`, `no-year`) as a remembered substantive No (F-M605). **No case claims an upload thereby.** Checked by T317.

**F-M1192 [U]:** **Accepted without an identifier: the pair waits 12, 50, 156 hours — only then does it count as never uploaded.** Operator instruction 27.12.2026, verbatim: "1 tag, 7 tage, 30 tage warten bevor es als nie hochgeladen markiert wird". Measured the same evening on "Descendants: Wicked Wonderland" (`tt34477910`). The film address created the film at 17:10 (`add-movie.php`, no identifier readable) and the rule of F-M603/F-M607 closed all nine pairs at once. The film itself stood on the site as `movie-26318` with zero subtitles: the site's search index lags behind its own create. The two outcomes `created-id-not-readable` and `exists-id-not-readable` therefore no longer settle a pair. The title is paused on a ladder of its own (`TitleFailureStore.NoIdLadder`: 12, then 50, then 156 hours, marker `no id: ` in `title_failures`), and no mark is written. The run ends as a **NoVerdict**. The probe at the end of each pause asks again — with the number from the store as soon as one is readable. Only when the third pause has run out does the pair get its mark and count as never uploaded. That mark falls at the END of the 156-hour pause and stands before the lock question: a title whose ladder is spent gets no fourth attempt. The 5/30/90 cascade of F-M974 stays untouched: that one answers "the site does not know the title", this one answers "the site knows it and has not indexed it yet". Checked by T758.

**F-M608 [U]:** **Title ladder: create, search, 2 s — on the second failure the title is closed.** Concept decision: create, search, then fail 1 → 2 s, fail 2 → close all pairs of the movie, of the series; tvst and mst only. **Shortened by the operator on 29.11.2026** ("Ja mit der Pause würde ich die ladder bitte auf 2 statt 4 Versuche kürzen") from four moves with 2 s / 4 s / 8 s to two moves with 2 s. The lock is a pause and not an end (F-M771), so the waiting happens between runs; during an outage the third and fourth move only burn twelve seconds per title and write the same warning again. Affected are exactly the two addresses that must **create** titles — subdl submits and done, there is no such step there. The closure is a pause and not an end since F-M771: after five days the title opens for one probe.

Two moves per title, in between 2 s, because the page sometimes needs a moment after creating until
the search finds the title. Until the shortening of 29.11.2026 there were four moves with 2 s, 4 s
and 8 s; the pause table in `TitleLadder` still carries all three values, the second and third are
simply not reached. Before each move the memo of the run is cleared (otherwise the resolver answers with the
remembered No and the move would be pointless). After the second failure a **title lock** lies in
the database (`title_failures`, key `quelle|imdb-oder-tmdb-kennung`): all pairs of this film or this
series are thereby decided and are no longer asked. A successful move deletes the count. In the dry
run there is only one move — pauses without effect would be only waiting time.

**Addendum (measurement):** the ladder initially ran again **per file**. For "tt14129116" four times 2+4+8 s, hence 14 s per track, because the database did not see the lock in the same run (the writes lie in the bracket from F-M602 until the run end). Now the run keeps a memo list (`_titelGeschlossen`): a title that was closed in this run is skipped immediately for every further track. Checked by T318.

**F-M609 [U]:** **Three verdicts instead of "everything that did not work".** Concept decision: not everything that fails acceptance is a rejection; a connection fault or no answer is something other than no positive verdict. Every attempt now ends in exactly one of four cases. **Accepted**: 2xx at tvst/mst, `status:true` at SubDL. **AcceptedWithoutId** (F-M603): the source has taken, but names no identifier. **Refused**: there is a decision — every answer other than 2xx with the exception of 429 and 5xx, **or** one of our pre-checks without a request (season outside the form, no TMDb entry, identifier not usable). **NoVerdict**: nobody decided — timeout, connection fault, 429, 5xx, SubDL hourly cap, `rate-limited`, abort by us.

**Only Refused closes the pair**; NoVerdict writes nothing and is asked anew in the next run — otherwise the IP block (21:25–22:41, 76 minutes) would have become the permanent verdict for every subtitle requested in that time. The whitelist from F-M605 is thereby gone: remembered is by **verdict** (`ShouldRemember(reason, verdict)`), not by a hand-kept list of word beginnings. Exactly on that "season must be 1..22" fell through, which is why Grey's Anatomy S23 cost four failures including ffmpeg extraction in every run.

The verdict is **different per source**, because the sources answer differently: SubDL delivers JSON (the hourly cap comes as HTTP 200 with `status:false`!), tvst and mst deliver only an HTTP status. The header line separates the cases: `… | N rejected, N refused, N without answer, N stream(s) skipped`; in the log two separate lines stand for that (`REFUSED …` and `NO ANSWER …`). Checked by T319.

**F-M610 [U]:** **The ladder only closes what it can prove.** Concept decision: the ladder closes only what it can prove. Two signs of overblocking stood: **(1)** `MitTitelLeiterAsync` closed after the fourth failure **regardless of the reason**, hence also after a timeout or a server fault — in contradiction to F-M609, which forbids exactly that for the pairs. **(2)** `created-id-not-readable` and `exists-id-not-readable` are a **proof** ("the page carries the title, only the identifier is not readable") and **not a No** — yet afterwards the whole title lay in the lock forever, with all its tracks. Measured: **12 titles**, 57 lines `exists-id-not-readable`, 29 lines `exists-other-year`. Now this holds: a proof counts as a success of the ladder and the pair is closed via F-M603, the title stays open. `unclear` does not count as a failure and closes nothing (answer `NoVerdict`, the next run asks anew); closed is only a substantive No (`not-found` after creating, `exists-other-year`, `create-failed`, `refused`). Existing lock lines that rest on a proof are **discarded** on read and removed from the database — no clean-up run needed. Checked by T320.

**F-M605 [U]:** **A source's No is remembered.** Concept decision: the plugin database remembers a source's substantive No, also where the title is created anew at tvst. F-M603 closed only the case "created, identifier not readable". Every other state of an address — at tvsubtitles `would-create`, `create-already-tried`, `refused`, `unclear`, `no-title`, `no-year`, at moviesubtitles the corresponding film states — still ended as SKIP **without** a mark, the pair stayed open and the file returned in every run. Now the plugin database remembers the substantive No per **track, source and content** (`source_refusals`, key `mediaHash|subPos|langTag|quelle`, signature = content hash): the same track is not asked again for the same text, a different text (or a newly ripped medium) asks again. **Not** remembered are temporary Nos (rate limit, timeout, abort) — they may and must be asked again in the next run; if a source has taken the content, an old No is forgotten. Checked by T315.

**F-M517 [D]:** **A found opposite-site number goes into the plugin database even when no media hash is known — the same column is written, only the line is found via its path.** Evidence (real run at 04:13, jf-test, `jf-run.log`): `[moviesubtitles] ?: 'Sample Film' (2015) ist Film 13392 — nicht gespeichert: kein Medien-Hash bekannt — die Nummer gilt nur für diesen Lauf.` The upload passed afterwards, the number was gone.

Cause, in this order: (1) the media hash comes from `ContentHashRegistry.GetMediaHash` (Registry/ContentHashRegistry.cs, „Media hash for a file: cache first … computed and stored on a miss"), and the method answers **`null`** as soon as the file is not readable. Measured, the path `media/movies-test/Sample Film (2015)/Sample Film (2015).mkv` is a **symlink without a target** (`readlink -f` → `<library>//…ShAaNiG.mkv`, `test -e` → not present), so there is neither an OSHash entry nor a freshly computed hash.

(2) `MsubMovieResolver.Persist` returned **silently** on empty `mediaHash` („without a medium there is no line"), although `MediaEntity` is identified via `Id` **and** `Path` and the line was unambiguously addressable via its path. (3) The log line read only the hash and therefore reported „not stored". The same gap hit the **series number**: the write path of the plugin database had the same early exit and did not write `TvstShowId` in the same case.

Rule: (1) **One write path, two addresses.** `ContentHashRegistry.SetMsubMovieId`/`SetTvstShowId` (jointly via `SetMediaNumber`) write with an existing hash as before (line via `Id`, path is written along), otherwise into **exactly one** line that carries this `Path` — **the same column**, no new field, no second storage path.

(2) **No guessing.** No hash **and** no path line, or **several** lines with the same path → `MediaNumberWrite.None`: nothing is written and no line is chosen; the log line then says so too.

(3) **The number must also be readable back.** Without a hash, `MsubMovieIdAtPath`/`TvstShowIdAtPath` read the same line (only on uniqueness). Otherwise a number stored via the path would be invisible to every subsequent run and would be searched anew; the run's memo is accordingly the path, no longer only the title.

(4) **Both resolvers and both paths.** `ResolveForMediaAsync`/`ResolveOrCreateForMediaAsync` (film) and the path that searches and creates the series (series) take the path of the media file as parameter; `UploadPipeline` (film and series endpoint) and `DownloadPipeline` pass it along.

(5) **The log line says HOW**. One text for both addresses (`Api/Endpoints/MediaNumberNote`): „stored (via the media hash).", „stored via the path (no media hash known)." or „not stored: no media hash and no unambiguous path line in the plugin database — the number holds only for this run."

Evidence on the image of the live plugin database (copy, only the copy written): 31 lines, **0** lines with the film's path → `None`, 31 → 31. Line present, hash not → `ByPath`, `MsubMovieId = 13392`, 32 → 32 (the +1 came from creating the line for the evidence). The same write again → 32 → 32; read via path and hash 13392 each. Honestly: for *this* film it stays at „not stored" on the test instance as long as no line with its path exists — the symlink points into the void, so no hash arises either. The fix works where the line is there and only the hash is missing. Verified by T239 and T240.

**F-M772 [S]:** **Every answer from TMDb lives in one shelf, on disk, in its own file.** Concept decision: the shelf is a file of its own beside the plugin database, with a ceiling of 16 MB over its facts and 16 MB over its raw answers. It is its own file for one reason. In SQLite, removing rows does not shrink the file they live in, so a ceiling in the plugin database would be a calculation while the file stays large. In its own file the ceiling is the file, and "keep nothing" is a file to remove. A reset of the plugin database removes the shelf with it. Until 12.3.8.71 the answers sat in the plugin database, in one table, under lifetimes that knew no kind. Checked by T433.

**F-M773 [S]:** **A fact is kept, the raw answer only as a net.** Concept decision: what the shelf keeps is the answer the plugin reads — an identifier, a runtime, a year, a season and an episode count, an air date. The whole response is kept only as a fallback, for addresses that carry no rule and for the burst of repeats inside a run. Measured on 2026-11-27: a search answer 2.327 B, a film detail 1.749 B, the same with release dates 19.823 B, a series with appended blocks 55.963 B — and the fact read out of it 64 to 66 B. The HTTP chain cuts the fact out of the response in the same pass in which it stores it, so the fact outlives the response. Every operation writes one line at the plugin's Debug mode. Checked by T433.

**F-M775 [S]:** **Two kinds of identifier, two lifetimes.** Seit F-M963 gilt die Frist je Zeile; die Niete lebt 30 Minuten statt eines Tages. Concept decision: an identifier TMDb stated — asked by number, answered by number — lives 365 days. An identifier the plugin guessed from a title and a year lives 30 days, and its key carries the title and the year as evidence, so a different question is a different key and therefore a miss. An answer that found nothing lives one day, and every other fact 180 days. The kind follows from the shape of the question key and not from the caller, so no call site can forget it. A guess can be old or wrong — a 2024 series once matched its 2003 namesake — and thirty days is how long such an error may last. Checked by T433.

**F-M776 [S]:** **A raw answer lives three days, a search answer one.** Seit F-M963 entscheidet die Richtlinie des Handlers je Adresse; für subsource.net und SubDL gelten kürzere Fristen. Concept decision: a raw answer is kept three days and an answer to a search one day, because a search is a guess about a title and TMDb's answer improves as titles are added. What the short life has to catch are the repeats inside a run and the run after it — measured 2026-11-16: 1.221 requests, 305 different addresses, 916 repeats, the same series twenty-one times a day, sometimes twice in one second. A title that only the weekly run touches pays one extra request; that is the price of not carrying stale answers. Checked by T433.

**F-M777 [S]:** **The shelf never closes a title.** Concept decision: the HTTP chain counts how often the shelf answered and how often TMDb was really asked; if every attempt of a ladder run was answered from the shelf, the attempts are counted but the title is not closed. Without this rule one cached "nothing found" would close a title with pauses of two, four and eight seconds and without a single question asked — the lock would become cheaper to trigger than it was before the shelf existed. Checked by T433.

**F-M778 [S]:** **The shelf reports itself.** Seit F-M963 meldet sie Zeilen und Bytes je Bereich (Scope) und einen Deckel von 128 MB. Concept decision: the diagnostics endpoint reports rows and bytes per kind and the size of the file, so both ceilings can be checked from outside instead of being taken on trust. Every operation — start, hit, miss, store, refused store, trim, purge — writes one line under one prefix at the plugin's Debug mode. No line carries a key, an identifier or an excerpt. Checked by T433.

**F-M779 [S]:** **Every question to TMDb goes through the shelf, except the reachability probe.** Concept decision: the season index used to build its own HTTP client and fetched each season a second time, past the shelf the resolver used. It now hangs on the same chain, so one season is one request and one entry. The status probe on `/configuration` stays the single exception, and on purpose: it does not ask for a fact but whether TMDb answers at all, and a probe answered from the shelf would stay green for days after the key expired. The log names both. Checked by T434.

**F-M780 [S]:** **An answer is written once.** Concept decision: until 12.3.8.72 every answer was written twice — into the shelf and into the plugin database's own answer table under different lifetimes — so the database kept growing while nothing read it any more. The old write is gone. Checked by T434.

**F-M781 [S]:** **The old answer table is dropped, not migrated.** Concept decision (operator order 2026-11-27: <!-- "Ich will keine Übernahme für den cache. Einfach einmal entfernen." --> “No takeover for the cache. Just remove it once.”): what still sits in that table is thrown away and the table is dropped, and it is no longer created at startup. The rows were written under lifetimes that no longer exist, and a takeover would carry that doubt into the new shelf. The cost is visible and small: the first run asks TMDb again for whatever it needs, and the shelf fills from those answers. Checked by T434.

**F-M782 [S]:** **The database refresh folds the shelf too.** Concept decision: deleting rows frees pages inside a SQLite file but never releases them, so a shelf that meets both ceilings can still hold a file at its high-water mark. The refresh that already compacts the plugin database compacts the shelf in the same run — `VACUUM` after a journal checkpoint — and reports bytes before and after. The diagnostics endpoint reports the file together with its journal for the same reason. Checked by T434.

**F-M783 [S]:** **The API pause hangs on the real request, not on the lookup.** Concept decision: the rate limit applies when TMDb is really asked, and not when the shelf answers. The chain is shelf, then retries, then the pause, then the network. A hit is answered by the shelf before the pause is reached, so it costs nothing; a miss pays exactly one pause. Measured in the test: a miss 500 ms with one real request, a hit under 200 ms with no second request. The season index and the status probe hang in the same order — the shelf outside, the pause inside — because the season index used to reach the network without any pause at all. Checked by T435. <!-- Operator order 2026-11-27, verbatim: "Ähnlich wie beim upload/download soll für tmdb das rate limit nur gelten, wenn tmdb tatsächlich angefragt wird, nicht wenn der cache benutzt wird" -->

**F-M962 (superseded by F-M963):** **Titelsuche und Seitenseite einer Quelle wurden je Lauf einmal je Schlüssel gefragt.** subsource.net hat keinen Folgen-Parameter; der Lauf dachte in Folgen und fragte deshalb je Folge neu — gemessen am 11.12.2026 231 Suchen für 45 (Titel, Staffel), Faktor 5,1 ohne neuen Inhalt. Der Zwischenspeicher lebte genau einen Lauf lang und wurde von der gemeinsamen Ablage abgelöst, die dieselben Schlüssel mit 30 Minuten Frist hält (F-M963). Der Code dazu ist entfernt; T586 prüft heute F-M963, weil der Laufzeitspeicher mit seiner Ablösung verschwand.

**F-M963 [U]:** **Eine Ablage für alle Antworten der fremden Schnittstellen, mit einer Frist je Zeile.** Betreiber-Anweisung 11.12.2026: „Ich würde nix umbauen sondern neu aufbauen … und auch eine allgemeingültige Architektur für alle api searches (aktuell os, ss, subdl) einführen", ergänzt um „Plus tmdb" und „Wenn die neue db aufgebaut ist kann die alte weg". Sie löst die TMDb-Ablage und den laufgebundenen Speicher der Quelle ab: eine Datei `api-search-cache.sqlite`, eine Tabelle `answer` mit `TtlSeconds` an der Zeile. Gemessen am 11.12.2026: subsource.net fragte je Folge, obwohl die Quelle je Staffel antwortet — 231 Suchen für 45 (Titel, Staffel). Es gilt: **(a)** Die Frist steht am Eintrag, nicht an der Art: TMDb-Kennung 365 Tage, TMDb-Suche 1 Tag, TMDb-Detail 3 Tage, Titelsuche und Seitenseite je 30 Minuten, SubDL und OpenSubtitles 1 Stunde, Niete 30 Minuten. **(b)** Der Deckel ist 128 MB über alle Zeilen; geräumt wird erst Abgelaufenes, dann die älteste Zeile. **(c)** Ein Handler in der HTTP-Kette beantwortet nur Adressen mit Eintrag in der Richtlinie; Downloads und Nicht-GET bleiben draußen. **(d)** Der Schlüssel trägt Host, Pfad und Query ohne Zugangsdaten. **(e)** Der Refresh löscht Abgelaufenes, faltet die Datei und entfernt die alte `tmdb-cache.sqlite` sieben Tage nach dem Umzug. **(f)** Der Reset leert die Tabelle und faltet sie. Gemessen in T586.

**F-M965 [U]:** **Der Speicher sagt, was er tut.** Betreiber-Frage 11.12.2026: „Haben wir debug log zeilen um den cache zu beobachten?" und „Und schreib Vorgänge auch". Bis dahin gab es nur vier Zeilen bei Zustandswechsel (geöffnet, geräumt, gefaltet, geleert); Treffer und Nieten waren unsichtbar. Es gilt: **(a)** Je Anfrage eine Zeile auf Debug: `hit` mit Bereich, gekürztem Schlüssel, Alter in Minuten und Bytes, `miss` mit Grund (nichts gespeichert, abgelaufen), `stored` mit Bytes und Frist. **(b)** Die Zeilen erscheinen nur bei Protokollstufe Debug, weil ein Lauf hunderte schreibt. **(c)** Am Ende jedes Laufs, im `finally` von Download und Upload, eine Zeile auf Info: Treffer, Nieten und Schreibvorgänge je Bereich, dazu Zeilen und MB. **(d)** Die Zähler beginnen mit jedem Lauf neu. Gemessen in T588.

