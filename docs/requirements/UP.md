# UP — Upload Pipeline

The upload pipeline decides which subtitle text is extracted, checked, named and sent to the upload sources, and how the plugin records what went up.

## UP-01 — Upload material

A media file is upload material when it holds at least one text subtitle stream or at least one loose subtitle file next to it. Bitmap subtitle streams such as PGS or VobSub do not qualify, and neither does a forced track that carries only foreign-language scene lines. A stream Jellyfin reports as external is treated as a loose file rather than as a container stream.

**Why** — Because only text-bearing subtitle data can be uploaded to subtitle sources, while bitmap data and forced-only tracks carry no usable dialogue.

**Ohne Test** — No dedicated test — the bitmap/forced-only exclusions are exercised only against real media files; T2 covers the PGS-only case indirectly.

**Details** —
- Loose `.srt` files are an additional upload source, taking their language from the file name.
- A loose file with no language token goes through language detection at the same switch as an `und` stream; switch off, text below the 2 KB floor, or no language found means skip, never guess.
- The marker is `sdh` only; such a file is uploaded with the hearing-impaired flag set.
- `hi` is the ISO 639-1 code for Hindi, not a marker — a `.hi.srt` file is a Hindi subtitle.
- The hearing-impaired flag is part of the identity in both upload and download areas.

## UP-02 — One extraction and cache per file

Every upload path — the single-file loop and the season-pack filler — extracts a file through the shared engine `FfmpegTools.ExtractFileTextsAsync`. The engine reads the persistent track cache first; on a miss it runs exactly one ffmpeg sweep over every non-external text subtitle stream of the file and writes every extracted text back to the cache. No caller builds its own cache, runs its own sweep, or probes tracks individually in the happy path.

**Why** — Because two upload paths extracting the same file independently wastes ffmpeg passes and disk bandwidth, and a single persistent cache lets later runs skip extraction entirely.

**Ohne Test** — No dedicated test — the exact cache-hit ratio is only observable in a real run; the structural tests verify that all callers route through the engine.

**Details** —
- Working folder: `<Temp>/subdl-scribe/run-<timestamp>-<id>` still exists as a transient extraction area.
- The persistent store is `ExtractedTrackStore` under the download cache's retention and ceiling (CF-22).
- A replaced or remuxed container is a cache miss because its size/timestamps change.
- The engine accepts an optional pre-computed signature per position so callers (e.g. the pack filler) do not rebuild the key.
- SR-09 per-stream fallbacks live inside the engine, not in the upload loop or filler.

## UP-03 — Extraction pacing

Extraction stays one file ahead of the sender, with at most one ffmpeg process running at any time. The pack loop reports progress continuously so the run monitor does not treat it as stalled. The lookahead registers the next up to three files that need work and calls the shared engine for each; the engine extracts every text position, so the lookahead does not select positions itself.

**Why** — Because preparing the next file while the current one sends keeps the rate bounded by transmission rather than by preparation time, and a silent loop would be aborted as dead.

**Details** —
- Up to three lookahead files; memory cost equals the text of at most three files.
- `ReportLeadTime` registers the next up to three files that really need work.
- Before a fresh extraction, `ExtractionLookahead.Release()` releases the pump; afterwards the plan registers anew — never two ffmpeg at once.
- The run monitor aborts after six minutes without a sign of life; the pack loop reports every episode it reads.

## UP-04 — Queue scope and search economy

An upload run works only its queued items, skips an item whose embedded subtitle side is complete before any probing, and spends at most one search per item.

**Why** — Because a queue-driven run must touch only promised work, avoid wasted probes, and ask a source once per media item rather than once per track.

**Details** —
- With a queue, the run fetches exactly one object per queued entry via `GetItemById`; without a queue it walks the library.
- Removed entries fall out of the run.
- The denominator is the queue (`filter.Count`), not the whole direction directory.
- Completeness means every stream position reached a terminal state (uploaded or rejected); complete files skip before ffprobe, directory walk or API call.
- One search uses a comma-separated language list for all open languages.

## UP-05 — Pack filler efficiency

The pack filler reads each media file once per run, asks the media hash once per episode, reuses already uploaded subtitle text, and logs a cache hit once per file.

**Why** — Because repeating full passes, hash calls or track extractions for the same episode wastes time and creates duplicate rows.

**Ohne Test** — No dedicated test — the single-read and cache-hit behaviour is visible only in a real pack run; the pack tests exercise the pack path indirectly.

**Details** —
- The filler uses the same one-pass ffmpeg call as the single upload and keeps the result per media path for the duration of the run.
- Proof hash and candidate hash are one call, not two.
- A cache hit is logged once per file and names the number of hits.
- Already-uploaded episode text is read from the file and placed in the run's working folder; a second pack needing the same episode reads it from there.
- Only the actually requested tracks are read, never all tracks of the media container.

## UP-06 — File-name parser

The file-name parser reads `NxNN` and trailing `SxxExx` markers, a bare episode marker without season, a mid-name broadcast date with the title after it, and treats a bracketed tail year as a year.

**Why** — Because release names use many season/episode and year conventions that must be resolved without guessing.

**Ohne Test** — No dedicated test — the parser is exercised through many fixtures, but this release-name convention list itself is only checked operationally.

**Details** —
- Two series marker forms are read: `NxNN` and `SxxExx` at the end of the name.
- A bare episode marker without a season is recognised.
- A broadcast date in the middle of the name, with the title after it, is recognised.
- The tail-year rule accepts `(YYYY)` and `[YYYY]` at the tail; the opening bracket is not part of the title.

## UP-07 — Release group and pack homogeneity

A release group is read in every spelling the file name offers, and a season pack requires every episode to come from the same release group, release, quality and frame rate.

**Why** — Because a pack is a single release artifact, so mixed releases or missed group spellings would break its identity.

**Ohne Test** — No dedicated test — the group-spelling and pack-homogeneity rules are verified through season-pack fixtures such as ST-22_T rather than bound to this rule.

**Details** —
- Captured forms include dot-separated (`x264.YIFY`), space-separated (`HEVC x265 GRP`), bracketed (`(1080p AMZN WEB-DL x265 Ghost)`), and a site-tag behind the group (`x265-MeGusta[EZTVx.to]`, `x264.[MPup]`, `x264-[YTS.LT]`).
- A closing bracket or bracket group is cut off first; only then is the bracket content read.
- The last token after `-`, `.` or space counts only when the preceding token is technical (codec, source, audio, resolution, bit depth, HDR, edition).
- A segment with spaces is prose, not a group; underscore-pair group names and a second extension (`.mp4`) are also resolved.
- Names without a release statement still yield `null`; technical tokens like `-AAC5.1` stay `null`.
- A season is complete only when all aired episodes share one group; a split season yields no pack.

## UP-08 — House language code

One language code is used inside the client, in file names and in the store: ISO 639-2/T. Translation into a source's spelling happens only at the boundaries.

**Why** — Because a single canonical form prevents false mismatches when store rows, file names and stream tags are compared.

**Details** —
- Canonical examples: `DEU`, `CES`, `NLD`, `FRA`, `RON`, `ELL`, `MSA`, `ZHO`.
- Bibliographic spellings such as `GER`, `CZE` and `DUT` are translated on reading so stored rows stay readable.
- Sidecar names use the same form in lower case, three letters (`Movie.deu.01.srt`); the reader still accepts two-letter and old spellings for backwards compatibility.
- A startup pass moves stored rows and season verdicts to T, and a counter checks six places for values still outside the canon.
- SubDL and the other sources keep their own codes at the seam.

## UP-09 — Generated language bridge

The code table is generated from the ISO registration data, maps every known two-letter code to its three-letter form, names any code it cannot translate, and moves stored values outside the canon into it.

**Why** — Because a hand-maintained bridge misses codes, invents wrong mappings and hides values that never migrated.

**Details** —
- The table is generated by `scripts/tools/gen-language-table.py` from the cached official file.
- It holds 486 codes, 183 of them with a two-letter form, and 20 whose two three-letter forms differ.
- Codes that were outside the table, such as Basque `eu`/EUS, Galician `gl`/GLG and Mongolian `mn`/MON, are mapped now.
- Unknown codes are returned unchanged and reported by the startup census with place and count.
- The four non-language codes (undetermined, multiple, no linguistic content, uncoded) answer with nothing.
- Verdict tags written as two letters are also migrated, and case differences are still reported as second spellings.

## UP-10 — Source and detector boundary translation

Each upload source and the language detector speak their own code at the boundary, and the client translates their answers into the house form before anything compares them.

**Why** — Because the offline detector speaks only ISO 639-1 and each site spells languages differently, so the seam must be normalised once.

**Details** —
- The SubDL name uses the source's own two-letter code (for example `NO` for `nob`).
- Sites differ in spelling: `CS` versus `cz`, `EL` versus `gr`, `ZH` versus `cn`, `JA` versus `jp`, `PT` versus `br`.
- `QaGates.DetectLanguage` returns `LanguageMapper.Canonical(...)`.
- The family list speaks T, for example `MSA`→`IND`, `EUS`→`SPA/POR/FRA/IND/ITA`, `GLG`→`SPA/POR`, `CAT`→`SPA/POR/ITA/FRA`, `DAN`↔`NOR`↔`SWE`, `HRV`/`SRP`/`BOS`/`SLV` among themselves, `CES`↔`SLK`, `IND`↔`MSA`.
- `IsFamilyMatch` canonicalises both sides before comparing.

## UP-11 — Language verification and correction

Content language is verified by detection before upload. An undetermined stream is resolved before upload, a tag that contradicts the detected text is corrected rather than rejected, and the log states the tag and the finding neutrally.

**Why** — Because a wrong tag is a metadata error, not a content error, so the correct language should travel while the lie is recorded.

**Ohne Test** — No dedicated test — the correction gate is covered by UP-10_T3, but the exact neutral logging wording is only observable in a real run.

**Details** —
- The gate is switchable in each direction, default on; undetectable content passes (fail-open).
- An `und` stream: the detected language replaces the tag and uploads normally; failed detection skips the stream; with the switch off, every `und` stream is removed from the upload set.
- A stream below the 2 KB floor is skipped as too little text for detection.
- A tag that names a relative of the detected language is left alone (Norwegian written forms, Czech versus Slovak, the Serbo-Croatian block).
- In a season pack a correction becomes a refusal, because a container cannot claim another language.
- Log line: `LANGUAGE … — tagged X, detected Y; uploaded under Y`.

## UP-12 — Quality gates and rejection persistence

Every upload passes switchable SRT parser, sync-plausibility and language checks plus a fixed 2 KB size floor and a minimum cue count, and a rejected track is recorded per file content hash and track so it is not extracted again.

**Why** — Because malformed, mistimed or too-small subtitles must not reach sources, and once rejected a track should stay rejected across both single and pack paths.

**Ohne Test** — No dedicated test — the gate thresholds and rejection persistence are exercised by T3/T4; the 2 KB floor default is only enforced at runtime.

**Details** —
- SRT parser: at least one cue, monotonically increasing timestamps, plausible cue duration (>0.1 s, <10 min).
- Sync plausibility: cue span versus media runtime (+5 min tolerance); all cues concentrated in <10 % of runtime is a reject.
- The 2 KB size floor applies to UPLOADS only and is always on.
- The cue count (30) applies in BOTH directions, is switchable per direction and defaults on.
- The rejection record is keyed per (file content hash, track).
- The pack filler asks the same rejection record before the ffmpeg call; if all tracks of a language are rejected, nothing is extracted.

## UP-13 — Duplicate prevention

An (item, language) pair or content hash already uploaded is never uploaded twice, a remote duplicate rejection is learned as duplicate-remote, and an existing pair is closed by copying its receipt.

**Why** — Because republishing the same subtitle wastes source capacity and pollutes the registry, and a known-good pair should terminal every matching position.

**Ohne Test** — No dedicated test — self-echo and duplicate-remote handling are covered by UP-40_T6/UP-40_T7/UP-40_T8, but the exact copy-receipt path is only observable in operation.

**Details** —
- The (item, language) pair plus content hash is stored in persistent state; in-session-processed hashes are also skipped.
- A SubDL rejection with the text "Duplicate upload: identical file already published" stores the normalised content hash as `duplicate-remote`.
- A stream whose (media content hash, language, hearing-impaired) pair is already up is skipped; instead of writing `duplicate-self-echo`, the source, timestamp and id from the holding source are copied to the current position and recorded as `uploaded`.
- The hearing-impaired variant has its own key space, so a normal upload never blocks an SDH variant.

## UP-14 — SubDL upload endpoint and id resolution

Uploads run through the SubDL login and upload endpoint, every entry id is retrieved from `/user/mySubtitles` and the publication list and logged with its origin, the stored handle is the entry id, and already published uploads can be taken over into the registry.

**Why** — Because the upload answer often lacks an id, and the entry id is the only handle that can delete a published subtitle later.

**Details** —
- API base: `https://api.subdl.com`; login returns a token; the call rate is configured.
- Single and pack ids are fetched from `/user/mySubtitles` directly after upload, matched by release name, otherwise by IMDb id + season + episode + language, newest first.
- The publication list is queried page by page, newest first, when the submission list yields nothing.
- The publication list carries `id` (published entry id) and `subtitles_uploaded_id` (internal upload id); the delete call `/user/deletePublishedSubtitle` takes the entry id, so the entry id is what is stored.
- The log line names the origin and both numbers: `entry id … (upload id …)`.
- Postprocessing catches up entry ids by forming upload id → entry id and rewriting handles in the three tables.
- The takeover endpoint accepts `{path, subPos, language, subdlId, hearingImpaired}` and writes `Status = uploaded` with the id.

## UP-15 — Upload metadata

Upload metadata is the series IMDb id with season and episode for TV episodes, the movie IMDb id for films, a proven episode TMDb id, and nothing that identifies a user.

**Why** — Because subtitle sources need show and episode identifiers, but no user, library or server data may leak with the upload.

**Ohne Test** — No dedicated test — metadata leakage is an architecture decision; the exact fields sent are only auditable against live upload traffic.

**Details** —
- A series item must carry show-level ids, never an episode id.
- Without an IMDb id the item is skipped.
- No username, library or path information, source media filenames, server or installation identifiers, or version telemetry is included.
- A content hash of the uploaded bytes is allowed in the filename because it is a property of the subtitle, not of the sender.
- An episode TMDb id must be proven against a candidate show and is never guessed.

## UP-16 — Upload file name

The upload file name is the release name closed by its release group, with series title, IMDb id, house-spelled language and SDH marker, using dots and never internal paths or user names.

**Why** — Because a readable release-shaped name matches site conventions and hides sender identity, while a content hash in the name is unnecessary.

**Details** —
- Base episode form: `<Series>.<SxxExx>[.<resolution>.<source>.<codec>[-<group>]].<imdb>.<lang>[.SDH].srt`.
- Example: `Foundation.S01E01.1080p.WEB-DL.AV1.tt8887436.eng.srt`.
- The series title is read from the library path; if it is unavailable, the name falls back to the release base.
- Resolution tokens: `2160p`/`1080p`/`720p`/`480p`; source tokens: `WEBRip`/`WEB-DL`/`BluRay`/`BDRip`/`HDTV`/`DVDRip`/`REMUX`/`WEB`; codec tokens: `AV1`/`x265`/`x264`/`HEVC`/`H264`.
- The group is read from the last dotted segment behind the last hyphen; if none is found, the name simply ends with the codec.
- The language token is the lower-case house code (`eng`, `deu`); sites read their own spelling from the request language field.
- Every character that is not a letter, digit or hyphen becomes one dot; ends are trimmed; no spaces appear in the name.
- The SDH variant carries `.SDH`; `sdh` is the marker and `hi` is Hindi.

## UP-17 — Season pack names and comment

A pack member carries the same release form as a single episode, the ZIP name is the short `{imdbId}.S{ss}.{lang}[.SDH]` form, and the upload comment ends with the full release name.

**Why** — Because the container name only needs to stay short for unpacking, while members must carry the release identity and the comment must name the release.

**Details** —
- Member form: `<Series>.S<ss>E<ee>[.<resolution>.<source>.<codec>[-<group>]].<imdb>.<lang>[.SDH].srt`.
- Example: `Dexter.Resurrection.S01E01.1080p.WEBRip.x265-KONTRAS.tt33282920.eng.srt`.
- Missing release tokens drop out; over 150 characters the name first loses the group and then falls back to the neutral form with the content hash.
- Pack ZIP name: `{imdbId}.S{ss}.{lang}[.SDH]`, for example `tt33282920.S01.eng`; `.zip` is appended by SubDL.
- The comment appends `Release: <release>` as the final segment and strips a trailing `.srt`; it is used on tvsubtitles.net and moviesubtitles.net.
- Without a release, the comment stays as before (ids, episode, year).

## UP-18 — Media file rewriting and registry sweep

A media file is rewritten at most once, a track that already carries a tag in the media container is left alone, a plugin-owned configuration field missing from the file is written for the next load, and the registry sweep removes observations only.

**Why** — Because rewriting a container twice or wiping verdicts would corrupt metadata, and missing configuration fields must survive a Jellyfin restart.

**Ohne Test** — No dedicated test — T82 covers the single rewrite and T84 covers the sweep, but the configuration-field persistence is only observable after a Jellyfin restart.

**Details** —
- A track that already carries a tag in the media container is never written again.
- The registry sweep removes OBSERVATIONS only; VERDICT and detection-attempt records are out of its reach.
- The partial writer sets element text and removes `xsi:nil` when setting a `Nullable<DateTime>`.
- An unknown field is inserted before the first element declared after it, because Jellyfin's serializer reads elements in declaration order.
- Both cases are recorded, with the old spelling kept as a counter-proof.

## UP-19 — Pack material is own uploads only

A pack is filled only from subtitle text this account uploaded. A subtitle fetched from a source, or any corrected copy formed from it, is never given back to a source as part of a season pack.

**Why** — Because republishing downloaded or corrected text in a pack would pass foreign or already-published material off as a new upload.

**Details** —
- Pack membership requires a stored `uploaded` row for exactly this track; content checks alone are not enough.
- A downloaded subtitle or a rejected one blocks the whole season pack, not just the single episode.
- Single uploads absorbed into a pack are deleted beforehand so the pack becomes the only carrier.
- The corrected copy (slot 01) formed from a kept original inherits the original's downloaded provenance mark.
- The reserved sidecar block (slots 51–99) exists only for fetched files and is never an upload candidate.
- Single sidecar uploads follow TM-12: with relaxed reup protection on they may reach other sources, with the switch off a known origin blocks every source. The pack rule stays strict regardless of the relaxed switch.

## UP-20 — Single and pack switches

Switches alone decide whether a single upload or a season pack travels. Every trigger asks whether its own queued items close the season, and planned packs are filled and uploaded before any singles.

**Why** — Because the decision must depend on configuration and the actual work of this run, not on the trigger type or hidden rules.

**Details** —
- A single upload is attempted when the upload switch of a source is on; a pack is attempted when the pack switch is on; the two may both be on.
- For every trigger the run asks whether the episodes queued in this run cover the whole aired season.
- Planned packs are filled and uploaded before the single-item loop; episodes taken by the pack are skipped as singles.
- Arrival runs build packs only from their own arrivals; other runs may also fill from already-uploaded episodes.
- A pack is the first publication of its text when none of its members have gone up before.

## UP-21 — Completeness before extraction

Completeness is decided per language from the plugin database and from file names before any extraction. A pack asks the database per episode before its first extraction, and a season that cannot be packed names its evidence.

**Why** — Because the most expensive work must stand at the back, and an aborted pack must say why it stopped.

**Ohne Test** — No dedicated test — completeness-before-extraction is exercised by the pack tests indirectly; the per-episode reasons surface only in operation.

**Details** —
- The check order is plugin database first, file names second, extraction last.
- A season can be complete for one language and incomplete for another.
- Files serve as second witness for first-time uploads that the plugin database does not yet know.
- Per-episode checks run before the first ffmpeg call and report the exact reason a member cannot join.
- A season whose languages are already inside a pack ends before investigation; the log names deviating episodes and missing tracks.

## UP-22 — Packable from disk regardless of queue

A season complete on disk is packable regardless of the queue and is filled from subtitles already uploaded. The filler tries every track of the requested language and every library file of a duplicated episode.

**Why** — Because a partly queued season should not dissolve into single uploads when the missing episodes are already in the library as uploaded text.

**Ohne Test** — No dedicated test — the pack test covers packable seasons regardless of queue, but the disk-fill path is only exercised when the library already holds uploaded text.

**Details** —
- The queue determines selection order, not feasibility: fresh content is preferred over fill material.
- Already-uploaded episode text is read from the file and placed in the run's working folder.
- The filler walks every matching embedded track in file order and reports why each is discarded.
- If an episode exists in several library versions, every version is tried in order.
- One release group, one quality and one frame rate still must hold across all aired episodes.

## UP-23 — Pack state and signatures

Pack presence rests on a `packs` row. A stored verdict with a member signature covers both planning and fill attempts; the episode count is cached from the database then TMDb, with future episodes excluded; the counter reads after the write; and the per-episode state records whether this account uploaded it.

**Why** — Because a pack needs durable proof, stable episode counts and verifiable accounting, not heuristics or timing races.

**Details** —
- The only proof of an existing pack is a `packs` row; member ids alone prove nothing.
- The pack verdict carries a signature of aired episode numbers plus, per file, episode number, size and storage date.
- Episode counts come from TMDb first, IMDb as fallback; future episodes do not count toward completeness.
- Counts are read after the store commit so they report the state just written.
- The per-episode state records `uploaded` for this account; a pack may be built from episodes already uploaded earlier.

## UP-24 — Scheduled intervals and deferral

A full rebuild runs as a manual scheduled task. The update interval is manual, daily, twice daily, twice weekly, weekly or monthly. A deferred direction fires its recovery `JobSpacingMinutes` after the stop and an open fire is shown as `defer`.

**Why** — Because the run cadence must be explicit and a stopped direction must recover cleanly with honest status wording.

**Ohne Test** — No dedicated test — the interval choices are a configuration setting set by the operator; recovery timing is checked by scheduler tests such as T22/RS-15_T.

**Details** —
- The full library rebuild is a scheduled task under the Sub Scribe dashboard heading.
- The cycle interval is one of: Manual, Daily, Twice daily, Twice weekly, Weekly, Monthly.
- Job spacing is the single knob for recovery timing, clamped 5–120 minutes, default 15.
- A deferral is stored as a scheduled appointment of the affected direction with a reason code.
- An open recovery fire shows `defer`; the status line names the cause and the next attempt once.

## UP-25 — Dry-run mode

The dry-run switch exists per direction. It walks the whole decision chain without credentials or API calls, writes nothing and marks every line as dry with one spelling.

**Why** — Because a dry run must predict behaviour without side effects and without confusing the log with mixed spellings.

**Ohne Test** — No dedicated test — the dry-run test covers the log spelling; the guard placement and write suppression are only verified against the live code path.

**Details** —
- Upload dry run walks the upload decision path up to the transfer and spends no API call.
- Every source gets its own line in the order the real chain would ask it; switched-off sources do not appear.
- The worker line shows the word `dry` in grey next to the result during the run.
- Log lines use the single spelling `DRY-RUN` as a prefix and inline `dry` as a flag.
- The guard sits at every write reachable from a dry run, not at the mode's exit.

## UP-26 — Postprocessing and archive cache

Postprocessing pages up to the watermark daily. The archive cache defaults to 15 days and 256 MB, and a full database reset also purges its files.

**Why** — Because entry ids arrive only after release, the cache must stay bounded, and a full reset must forget everything.

**Ohne Test** — No dedicated test — the archive-cache bounds are a configuration default; cache eviction is exercised only in long-running operation.

**Details** —
- Postprocessing reads the publication list newest first until it reaches the stored watermark.
- The daily cadence catches fresh uploads; a backlog runs until the watermark or the runtime limit.
- Archive cache defaults: 15 days retention, 256 MB size cap.
- A database reset with `scope=all` also deletes the archive-cache directory.
- Other reset scopes (`upload`, `download`) leave the archive cache untouched.

## UP-27 — Upload postprocessing scheduling

Upload postprocessing is re-anchored after every finished upload run and starts on its own schedule. It retries after the job spacing when the global run lock is busy, the page button starts the postprocessing task that writes the durable status row, and upload binding constrains only scheduled runs.

**Why** — Because postprocessing must follow uploads without a fixed anchor, while still honouring locks and manual overrides.

**Ohne Test** — No dedicated test — postprocessing scheduling is covered by scheduler tests such as RS-15_T/RS-11_T5; the durable status row is only observable in operation.

**Details** —
- At the start of an upload run any pending postprocessing appointment is cancelled; at the end a new one is set.
- Postprocessing has its own cadence and diced anchor, independent of the upload cycle interval.
- If the global run lock is busy, postprocessing reschedules itself by the job spacing and does not wait.
- The dashboard postprocessing button starts the task, which writes the durable status row.
- Scheduled postprocessing is inhibited when the upload direction is off; manual postprocessing always works.

## UP-28 — Global run lock

One global run lock serializes all six state-mutating components, and every reschedule is counted per slot until the sixteenth reschedule stops further retries.

**Why** — Because all major workers touch the same state, and unbounded rescheduling would hide real failures.

**Ohne Test** — No dedicated test — the global run lock is an internal coordination mechanism; its reschedule cap is only observable in concurrent operation.

**Details** —
- The six serialized components are: seeder, downloader, uploader, postprocessing, database refresh, OSHash refresh.
- A caller that cannot acquire the lock is refused immediately and reschedules by the job spacing.
- Each reschedule increments a per-slot counter; after 16 the slot stops being rescheduled.
- Database refresh carries two slot keys, one for its anchor and one for its reschedule fire.
- The constant 16 is rendered from a single value in every log line.

## UP-29 — Seed run deferral during library scan

A seed run that meets a running library scan is deferred by the job spacing as a scheduled appointment for its direction and names that reason.

**Why** — Because running a seed against a scanning library wastes work and may race with Jellyfin's own changes.

**Ohne Test** — No dedicated test — library-scan deferral is covered by RS-15_T; the exact interaction with Jellyfin scans is only observable in operation.

**Details** —
- A seed run checks for a running library scan or media refresh before it starts.
- If a scan is running, the direction is deferred by the configured job spacing.
- The deferral is stored as a scheduled appointment with reason code `scan<minutes>`.
- Wait lists, scan timestamps and arrival memo lists remain unchanged during the deferral.
- The status line shows `deferred` with the text `library scan running — retry in <N> min`.

## UP-30 — Sub Scribe branding and scheduled tasks

Every plugin task appears under one Sub Scribe dashboard heading and every user-visible name says Sub Scribe while the assembly name stays unchanged. The OpenSubtitles agent reports its product and running version, and each scheduled job has its own cadence and anchor, offers a manual start button labelled Manual, and receives no fire before its task is registered.

**Why** — Because the plugin must present one consistent brand without breaking persistence tied to the assembly name.

**Details** —
- Every scheduled task reports `Category => "Sub Scribe"` in the dashboard.
- User-visible strings, resources, console tags and GPL headers use `Sub Scribe`; the assembly name remains unchanged.
- The OpenSubtitles user agent reports `Sub Scribe v<Assembly-Version>`.
- Database refresh, OSHash refresh and upload postprocessing each have their own cadence and diced anchor.
- A manual start button is offered only where a `Manual` cadence option exists, and the button reaches the task through the task itself.
- Every fire path tests task registration before consuming its slot, so unregistered tasks retry on the next tick.

## UP-31 — Dry-run guard and stop markers

Every write that a dry run can reach is guarded by the dry-run flag at the write itself, and a manual stop writes `.stop-upload` and `.stop-download` marker files in the plugin data directory.

**Why** — Because a dry run must touch no state, and a stop must be visible to every pipeline stage without relying on a task wrapper that may finish an item first.

**Ohne Test** — No dedicated test — dry-run guards are covered by the dry-run test and stop markers by manual-stop tests; their exact write reach is only verified operationally.

**Details** —
- The guard sits at each write, not at the mode's exit, so no code path can forget to check the flag.
- The stop button creates `.stop-upload` and/or `.stop-download` in the plugin data directory.
- The upload pipeline checks the marker before the next item and between streams of the same item; the download pipeline checks before the next item.
- The marker is deleted and reported after the cancellation; the delayed postprocessing task is not affected.

## UP-32 — Status-line wording

A status line names the cause of a deferral once, names both pending pots of a direction with the earlier as the next run, and shows a scheduled postprocessing order as `schedule` while `deferred` stays reserved for deferrals.

**Why** — Because the worker line must say one thing per part: the cause, the next attempt, and the nature of the second appointment.

**Details** —
- The words `— rescheduled` and `retry in N min` are removed from the cause; the page already appends `— next attempt <date, time>`.
- If both an hourly and a daily recovery fire are pending, both appear: the earlier as the next run, the later with its type (`; daily fire <date, time>` or `; hourly fire <time>`).
- A scheduled postprocessing order is shown as `schedule`, not as `deferred`; `deferred` remains only for real deferrals.

## UP-33 — Progress, statistics and traffic light

A run's progress bar measures against the whole queue and moves with it, live statistics include the running run, a season-pack pre-run reports its own progress before the queue resumes, and the traffic light reflects the run that is working.

**Why** — Because the dashboard must show current work rather than stale state, and a long pack phase must not look like a stuck run.

**Details** —
- The denominator is the queue of this run (`filter.Count`), not the remaining filtered set; the counter is the processed items.
- Percentage is capped at 100 and is stored in `LiveRunProgress` so the Jellyfin task bar and the status page read the same value.
- `GET Plugins/SubdlSync/RunProgress` returns the live state every ten seconds.
- Statistics add the running run's numbers and only while it runs, so they are not counted twice after completion.
- The season-pack pre-run reports its own progress before the single-item loop resumes.

## UP-34 — Arrival run

An arrival run carries its arrival flag throughout the pipeline, uses its own points as denominator, and keeps its arrivals across the run.

**Why** — Because an arrival run must scope, count and retain only the freshly arrived items, otherwise it would dissolve into a full-library run or lose its queue.

**Details** —
- The flag is derived from a non-null scope and is the same in both directions.
- The denominator is `filter.Count` of the arrival points, not the whole direction directory.
- Arrivals stay stored until the run reads them; a run that consumes them clears the field itself.
- If a cycle is already running, arrivals are passed to the next run and the field is cleared.

## UP-35 — Pack names and upload comment

A pack name carries the SDH variant, its width follows the resolution token rather than the height, series names lose filesystem-invalid characters, and the upload comment carries IMDb/TMDb ids, episode and year plus the episode title while the uploaded file keeps the site's file name.

**Why** — Because the container and member names must be safe, complete and readable, while the comment can carry extra metadata without changing the delivered file name.

**Ohne Test** — No dedicated test — pack naming and comment shape are covered by UP-17_T/UP-17_T2/UP-17_T3, but filesystem safety and width rules are only checked against real names.

**Details** —
- The SDH variant is named in the pack name, in archive, member file and entry title.
- Width is decided by the resolution token; a cropped image stays 1080p even when the height falls below the next threshold.
- Filesystem-invalid characters are removed from the series name so they never enter an archive name.
- The comment has three lines — ids, episode, year — and appends the episode title when it is not a placeholder.
- The actual file name sent to the site remains the site's own file name.

## UP-36 — Closedness, accounting and snapshots

Closedness is one stamp per source on the file with per-track accounting and the track signature beside the stamp. Deliberate skips count while failed attempts do not. Every file logs its counts. Active means switched on with an upload path. `IsCompleteFor` is the single authority the queue is derived from. The head and stream loop walk the same snapshot the seeder queries live. The done entry takes one final look into the media row before stream fetches, position accounting and directory listings.

**Why** — Because a file is complete only when every relevant track position is accounted for, and the queue must be derived from the same truth the pipeline later walks.

**Details** —
- The stamp is per source; per-track accounting records uploaded, skipped and unaccounted dialogue tracks.
- A deliberate skip (unsupported language, self-echo, unfit text) counts; a failed upload, abort, read error or deferral does not.
- Every file logs its counts in one line and either gets a stamp or explains why not.
- `IsCompleteFor(file, source)` is the only authority; both the queuer and the run head call it.
- The head and the per-stream loop use the same stream snapshot; the seeder asks the same live source.
- The done entry checks the media row once, before any stream fetch, accounting or directory listing.
- A per-source completion stamp is only written when the embedded tracks are settled AND no loose sidecar still needs that source; the same sidecar question guards the settled-before-extraction exit.

## UP-37 — Unsupported language

A source that does not carry a track's language closes that pair as `unsupported-language` and logs the refusal as the source's own voice.

**Why** — Because a site that does not serve a language must be considered done for that pair, otherwise the file stays open forever.

**Details** —
- The pair is closed for the source that does not carry the language; other sources stay open.
- The refusal is recorded in the plugin database as `unsupported-language` for that source.
- The log line names the source and the language; the count is per file.

## UP-38 — Pack question economy

The pack question is asked once per season and per source, cheapest first, with each season table read once per run.

**Why** — Because asking the same question per pair or per season wastes database calls and TMDb lookups when the answer is already known.

**Ohne Test** — No dedicated test — the once-per-season query is covered by UP-49_T/SR-45_T3/SR-45_T4, but the run memory itself is only observable in operation.

**Details** —
- `PacksInSeason` answers per source in one query, and the run remembers the result per source.
- If every known pair of a season is already packed for every active source, the season ends with one line and no further lookup.
- A SubDL pack does not end the season for tvsubtitles.
- The collective season question reads the relevant table once per run and answers subsequent per-season lookups from memory.

## UP-39 — Parallel sources and fault tolerance

The two sources of a track upload in parallel with a small offset. Upload ids are resolved once at the end of the run. The transfer pause follows a real transmission of the track. Each source notes acceptance immediately. A source timeout or death fails only that source for the rest of the run. The existing strikes suffice without a run ending after three silent items.

**Why** — Because two sources should not be serialized by id lookup or rate-limit pauses, and one sick source must not abort a healthy one.

**Details** —
- SubDL and tvsubtitles upload in parallel; the SubDL id is resolved once from `/user/mySubtitles` at the end of the run.
- The pause for the transfer cadence is paid only after a real transmission of this track; skipped tracks pay no pause.
- Each source records acceptance directly after its own upload.
- A client timeout or source death is converted to a per-source failure; the source is taken out for the rest of the run.
- The same safeguard covers search, file fetch and reporting on the download side.
- The existing strikes mechanism is enough; the run does not end after three silent items.

## UP-40 — Scope of duplicate, rejection and verdict checks

Duplicate and rejection checks are scoped to the same source. Extraction errors park as `extraction-failed` only when the file exists. Single and pack uploads do not exclude each other. The pair question relies on stored proof rather than run circumstances. A stored verdict closes the pair including sidecars and states why it has expired. A language placeholder leaves the question open until detection. A closed title lock makes every position terminal for that source.

**Why** — Because a verdict must close the right thing for the right reason, and circumstances of one run must not write permanent rejections.

**Details** —
- `duplicate` applies only within the same source; a subtitle already at SubDL still goes to tvsubtitles.
- A rejection locks a track only for the source it concerns; a quality verdict stays source-neutral.
- A `duplicate-self-echo` is written only when some source demonstrably holds the pair.
- Single upload and season pack are controlled by switches alone and do not exclude each other.
- The pair question asks only switch, media type and proof; queue state and site language list are checked by the chain, not by the verdict.
- A stored verdict closes the pair for embedded tracks and for sidecar files.
- An extraction error is parked as `extraction-failed` only when the file exists; missing files get no verdict.
- `und`, `UN`, `undefined` and empty tags leave the pair open until detection resolves the language.
- A remembered substantive refusal of a source on any track/position of a file makes every position of that file terminal for that source, regardless of subPos, language tag, content signature or reason wording. Pauses (title lock, NoVerdict, accepted-without-id ladder) are not refusals and stay in their own stores. A title pause and the no-id ladder write no refusal at all, so the file stays open for that source and returns to the queue after the pause ends.
- A text already uploaded by this source under any language or position makes the track terminal for this source; the per-source rule stays intact so the other source keeps its own attempt.
- A title whose no-id ladder is spent closes every position of that title for that source.
- A stored verdict reports why it does not apply when its signature has changed.

## UP-41 — Content-hash economy and HI pool

A content hash is uploaded once per medium. A candidate with already known content is locked for 65 days and skipped. One candidate per content is emitted per item even when two text tracks carry the same bytes. The HI pool is walked in ranking order so its variant carries the main track when the regular source is exhausted.

**Why** — Because the same bytes must not be submitted repeatedly, and a hearing-impaired variant should still be able to carry the main track.

**Details** —
- Known content is locked for 65 days, matching the reporting database retention.
- Within one item, a content hash is emitted only once as a candidate; later tracks with the same bytes are skipped and copied the same receipt.
- Two text tracks in the same file that carry identical bytes still produce only one candidate.
- The HI pool is walked in ranking order; if the regular walk of a language ends without storing, the same pool serves as the source of the main track with `hi=true`.

## UP-42 — Receipts

A receipt is filled by any non-rejection value. It is written immediately after acceptance with timestamp and/or id and never only a placeholder. It is completed for all four upload sources, read through the episode rather than a hash, and kept once per episode, language and source. A submission list reports its rows as submissions rather than published entries.

**Why** — Because a receipt must prove that something was accepted, and all sources must write one in a uniform way.

**Details** —
- A receipt is considered filled as soon as it carries a timestamp, an id, a fingerprint or an mtime; an empty row or a rejection is not a receipt.
- The receipt is written immediately after the successful upload mark, before the next candidate is checked; the real SubDL id is still filled in once at the end of the run.
- All four upload sources write receipts, using the real id when available or an `own:` id with the same timestamp when not.
- Receipts are read and written per episode, language and source, so a different release of the same episode finds the same mark.
- The submission list reports its rows as submissions; only the publication list sets the entry id.

## UP-43 — Uploaded proof and self-echo

The uploaded proof is read per source where it is written, including files without a track position, and a self-echo closes the position as `uploaded` rather than as a rejection.

**Why** — Because a self-echo is evidence of an existing upload, not a duplicate to be rejected.

**Details** —
- `IrgendeineQuelleHat` checks the position first, then the same field as a pair mark, so sidecars without a track position also find their proof.
- When a position is skipped because the same language-variant pair is already held by a source, the holding source's receipt is copied to the current position.
- The current position is then recorded as `uploaded`; the reason `duplicate-self-echo` is not written.

## UP-44 — Pack marks and track-row identity

A pack mark records `uploaded` without requiring an id and a mark without an id closes no season. A new track row carries its id before any mark points to it. A track row id is never changed and an old row without an id is replaced. The track mark may fall back to the bare key. A track row is followed only once per context. The pack phase holds ids rather than Jellyfin objects.

**Why** — Because the pack mark must prove publication without pretending to have a handle, and the pack phase must not hold large object graphs in memory.

**Details** —
- A pack mark is set to `uploaded` as soon as the upload field is filled; an empty mark without an id does not close a season.
- The pack name is never stored as an id; a later id replaces an empty one.
- A newly created track row receives its `TrackId` before any mark can point to it.
- A track row's id is immutable; an existing row without an id is deleted and recreated with a fresh id.
- If no track or file row exists, the track mark falls back to the bare hash-key form.
- Within one context a track row is followed only once; a replacement reuses the tracked instance.
- The pack phase stores `List<Guid>` instead of `List<BaseItem>`, resolving Jellyfin objects only when a phase actually needs them.

## UP-45 — Memory and allocation accounting

Each upload object logs heap size and held row counts at section boundaries. The send line reports heap before and after source calls. Allocated bytes are recorded per track, section, pair preparation, gap and pack member including its two check steps. Download search and fetch log their allocated bytes too.

**Why** — Because a run that approaches its container memory limit must expose which step is allocating, rather than only reporting final heap size.

**Details** —
- Four markers per object: start, head, extraction, send and end; each states duration, heap, delta and row count.
- The send line states heap before the transmission slot and heap after the source calls.
- Markers also report `GC.GetTotalAllocatedBytes` since the previous marker, in MB with one decimal.
- The per-track tick line reports allocated bytes at QA, sources, slot and send.
- Pair preparation logs identifier, season, language, duration, allocated MB, member count and whether a plan was produced.
- The gap between two tracks logs allocated MB in the gap and in the chain itself.
- A pack member logs allocated bytes during stream list/disk read and during the chosen-track check.
- The member check logs normalise/quality gate and hash/proof separately.
- The pack member accounting line reports how many tracks came from cache/engine and how many were missing, because the shared engine now serves both the single path and the pack filler.
- Every download search and fetch logs source, target, duration, allocated MB and, for fetches, delivered bytes.

## UP-46 — Expensive helper lifetime

The language detector is created once per process and released at run end, and other expensive helpers are likewise created once and shared rather than rebuilt per call.

**Why** — Because rebuilding heavy objects such as the CLD2 model, HTTP handlers or regex patterns for every call wastes memory and time.

**Details** —
- `QaGates.DetectLanguage` keeps a static `LanguageDetector`; calls are serialised under a lock because the model is not thread-safe.
- The detector is released in the run teardown (upload, download and seeder), so its memory does not persist until the next restart.
- The season-index client reuses one `HttpClient`/handler chain instead of building a new one per question.
- The SRT validator reuses its time pattern instead of rebuilding it per check.
- The subf2m parser reuses its fixed patterns instead of rebuilding them per page.

## UP-47 — Season ZIP caching

The season ZIP index is read once per season and its bytes are held once, not re-read and re-extracted for every question or episode.

**Why** — Because repeatedly reading and unpacking the same archive for every query or member is the dominant download cost when many episodes share one pack.

**Details** —
- `TvSubtitlesClient.SeasonPackAsync` keeps a capped in-memory index (128 seasons) that stores entry metadata — name, season, episode, language, HI — not subtitle bytes.
- The ZIP bytes are also cached: at most four containers up to 4 MB each, per client, released at run end.
- The cache key is series, season and language.

## UP-48 — File cache without index database

The file cache keeps no separate index database; its inventory is discovered directly from disk, and a short-lived in-memory summary answers frequent size/count questions.

**Why** — Because maintaining a parallel `cache-index.sqlite` introduced a second truth and reconciliation logic for a directory scan that takes only milliseconds.

**Details** —
- `cache-index.sqlite` is removed; the disk is the single source of truth.
- A per-directory memory summary holds count and total size for up to five seconds; writes and deletes invalidate it.
- The next read performs exactly one directory enumeration when the summary is missing or stale.
- The diagnostic `CacheIndex` line reads the same directory and separates archives from extracted tracks by the `track-` prefix.

## UP-49 — Scan-wide mark and refusal loading

Marks and rejections are loaded once per scan, titles with no open work produce no seeder row, and the pack phase uses a stored season profile instead of querying Jellyfin for stream lists.

**Why** — Because reading marks and refusals per track and asking Jellyfin live during pack planning turned the seeder and pack phase into quadratic or stale-data bottlenecks.

**Details** —
- The seed scan loads marks and source refusals with one range query per table and answers them in memory.
- A title whose every source reports no work is silent in the seeder; reasons are emitted only when at least one source found work.
- `season_census` stores, per (series, season, episode), the canonical languages plus HI flag, file size and write time.
- The census is populated by a single ffprobe header read per episode (no text extracted).
- The pack decision reads the store and the season census only; live Jellyfin stream queries and stale `no-pack` verdicts play no part.
- A changed file size or write time invalidates the cached census row.

## UP-50 — Wyzie search request shape

A wyzie call is logged with its key masked. The search URL is built by a pure function, and one request per page and source carries all target languages. subsource.net receives the language list in one request, and the no-candidates line names the languages that were actually asked.

**Why** — Because wyzie charges per source, not per language, and the search URL must be testable and auditable without sending a request.

**Details** —
- The log line masks the API key so the request remains inspectable.
- `WyzieClient.SearchUrl(...)` builds the URL without network or state; `SearchAsync` only calls it.
- One request per page and source contains the comma-separated language list; results are sorted into the requested languages by their own language tag.
- The HI variant still triggers a second request because SubDL carries `hi` in the key while the other sources answer both variants on the non-HI page.
- `subsource.net` is sent the full comma-separated language list in one request.
- The `no candidates for […]` line lists the requested languages and marks the HI variant with ` (HI)`.

## UP-51 — Fit gate

Subtitle candidates must pass an automated fit/synchronization gate before they are accepted for upload; files that fail the gate are recorded as rejected and do not advance to metadata assembly.

**Why** — Because uploading poorly synchronized subtitles damages receiver trust and creates support work; a machine-readable gate is cheaper than manual review and consistent across sources.

**Details** —
- The fit gate runs after extraction and language detection, before duplicate checks and upload metadata assembly.
- A candidate fails if its frame-level alignment score is below the configured threshold or if the detected drift exceeds the allowed window.
- Failed candidates are written to the rejection log with reason `fit:low` or `fit:drift`, including the measured score and the threshold.
- A rejection is source-scoped: the same file from a different source is re-evaluated independently.
- The gate is skipped in dry-run mode; the result is logged as `fit:skipped` but does not reject the candidate.

## UP-52 — Follow-up rejects rejected uploads

A follow-up run re-evaluates subtitles already recorded as uploaded that have since accumulated a rejection verdict in the downstream tracker; confirmed rejects are removed from the remote upload record and marked locally so they are not re-uploaded.

**Why** — Because a subtitle that was acceptable when uploaded can later be reported broken or out-of-sync; removing it automatically keeps the uploader account healthy and prevents the same bad file from being re-seeded.

**Details** —
- The follow-up phase runs after the normal seed/upload phase and operates only on titles with at least one prior upload that has a stored remote ID.
- It queries the remote tracker for the current verdict of each known upload.
- Uploads whose current verdict is `rejected` or `broken` are removed via the remote delete endpoint and logged with reason `follow-up:rejected`.
- Locally, the content hash is added to the permanent rejection set so the next seed run will not re-select it.
- If the remote query fails or the verdict is unchanged, the upload is left untouched and the failure is logged for the next follow-up.

