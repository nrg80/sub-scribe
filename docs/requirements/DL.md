# DL — Subtitle download and alignment

This area governs how subtitles are searched, selected, fetched, unpacked, quality-checked and aligned to the media before they are written as sidecar files.

## DL-01 — Search budget and candidate limit

The search walks pages up to the page budget without a per-language candidate cap. It stops early once every requested language holds at least as many candidates as the single correction-attempts setting allows, and that same setting bounds how many candidates the downloader may pull.

**Why** — A single number for both search and download keeps the two sides consistent and prevents the search cap from silently overriding the correction budget.

**Details** —
- The correction-attempts setting is the only value that feeds both the early-stop threshold and the downloader pull limit.
- A setting of `0` disables the early stop.

## DL-02 — Identifier matching

Candidates match the item by IMDb and TMDb identifiers in both directions. An item without a resolvable identifier does not search SubDL at all, and only the identifier that was actually sent may reject a candidate.

**Why** — Server-side filtering happens on one identifier, so treating the other identifier as a hard gate would discard matches that the provider already accepted.

## DL-03 — Candidate selection

Selection picks one best candidate per item and language from the combined release, runtime/FPS and identifier score, preferring a candidate whose correction can be proven.

**Why** — A single ranked winner per language avoids keeping multiple equivalent files and lets the quality gates focus on the most promising source.

**Details** —
- FPS difference greater than ±1 % rejects a candidate when the candidate provides a framerate.
- Runtime check uses a share of the item runtime with a fixed floor: 420 s for films and 240 s for episodes; the share defaults to 12 % and `0` means the floor alone.
- Release match scores release-group match above token overlap above download-count tie-breaker; weights are configurable in expert mode.
- If no candidate passes, the language counts as not available.

## DL-04 — Candidate ranking

Ranking puts a season pack ahead of an equally good single file and a cached pack ahead of one that still needs fetching, ordered by the price the run pays and the reach of the file.

**Why** — Reusing an already fetched archive and covering multiple episodes in one go saves both quota and runtime.

**Ohne Test** — Ranking is an internal ordering heuristic; it is only observable by comparing the candidate selected in a live download run against its alternatives.

## DL-05 — AI-translated subtitles

Subtitles from translation accounts load only when the AI-translated-subtitles switch is on. The account filter matches every automated uploader by its normalised account key.

**Why** — Automated uploaders share the same badge, so the gate must compare against a maintained list rather than a single hard-coded name.

**Details** —
- The switch is labelled "Allow AI translated subs (SUBDL AI)" and is off by default.
- Account keys are normalised by removing spaces, dots, hyphens and underscores before comparison.
- Discarded AI candidates are counted in the run summary.

## DL-06 — Download dry run

A download dry run runs search and selection, spends the search quota, escapes the download brake but not the search brake, stops before the fetch and leaves no work consumed.

**Why** — The point of a dry run is to report what would happen, so it must see the search side while never writing done-rows or downloading bytes.

**Ohne Test** — The download dry-run behaviour is covered by `gui-structure` (the dry-run switch escapes the download brake but not the search brake; the queue guard).

## DL-07 — Allowance and transient overload

A spent download allowance stops the downloader like a closed switch. A `service_busy` 429 counts as server overload rather than a spent allowance. The overload retry ladder waits 5×, 25× and 125× the API pace before the first strike.

**Why** — Overload and quota exhaustion need different reactions: one waits and retries, the other ends the run until the quota recovers.

**Ohne Test** — Allowance and overload handling depend on live API responses; the retry ladder is only observable against a real `service_busy` 429.

**Details** —
- `service_busy` 429 is retried up to three times with waits 5×, 25× and 125× the configured API pause.
- `daily_limit` 429 ends the run and schedules a quota-recovery fire.
- 404 and 403 fail closed immediately; 5xx or non-JSON bodies after the retry budget end the run as transient overload and schedule an overload fire.

## DL-08 — Search failure and unwritable target

An incomplete search aborts the run and leaves the item and every following item due. An unwritable target directory skips only that file and records its reason in the log.

**Why** — A global search failure invalidates the whole run, while a per-file write problem should not stop unrelated items.

**Ohne Test** — Search-failure vs. per-file write-error handling depends on real API responses and filesystem permissions; it is only observable in live integration logs.

## DL-09 — Subtitle decoding and name parsing

Downloaded bytes take one decode path that honours a UTF-16 byte-order mark and falls back from strict UTF-8 to the language code page. File names parse through the same parser the upload side uses.

**Why** — One shared path guarantees that the bytes hashed for matching match the text written to disk and that both directions interpret file names the same way.

**Details** —
- UTF-16 LE/BE byte-order marks are stripped.
- For languages without a table entry the default code page is cp1252; region forms keep their assignment.
- Uncorrected files on disk stay byte-identical to the provider payload.

## DL-10 — Archive fetch

Every fetch requests the archive in full via the entry id, keeps it in the files area, unpacks the wanted member from it, and treats a refused request as no defect of the upload.

**Why** — The archive is the only form that exists for every subtitle; refusing it is a provider-side finding, not a reason to report the upload as broken.

**Ohne Test** — Archive fetch and unpack are exercised by `seasonpack`, which builds and resolves packs from cached archive bytes without network calls.

**Details** —
- A member without identifier is skipped and named in the log.
- A `200` response carrying nothing is the finding; an archive without a matching member is not an empty answer.
- The archive is cached by its identifier, so a season pack is fetched once per run.

## DL-11 — Season and range pack resolution

A pack is fetched as the whole archive or from its own file listing and resolves to exactly one file per episode, reading ornamental digits and `Staffel.episode` forms in the name, with the chosen file name carried into the fetch.

**Why** — A pack must yield the right episode, not just any member, and the fetch must reuse the bytes already on disk when the name already selected a member.

**Ohne Test** — Pack episode resolution is exercised by `seasonpack`, which reads ornamental digits and `Staffel.episode` forms from archive member names.

**Details** —
- A pack with at least two files costs one download unit for the whole archive.
- Supported episode forms include `S01E06`, `s01.e06`, `1x06`, `S0106` and the bare `6.10 …` form at the start of the name.
- Mathematical alphanumerics and fullwidth characters are folded to ASCII before parsing.
- A single-digit zero in the season (`S0E10`) counts as season 0; `S00` is also season 0.
- If the pack file does not name the episode in its name, the already chosen file name is passed to the fetch; a missing member triggers an episode search on the same cached bytes.

## DL-12 — Pack release and fingerprint

A pack carries only the release group that supplies every aired episode. The built pack is remembered per series, season, language and variant under a fingerprint over its members.

**Why** — A season pack is only valid if one coherent group covers all episodes; fingerprinting prevents re-deriving or re-sending the same pack.

**Ohne Test** — Pack release-group homogeneity and fingerprinting are exercised by `seasonpack`, which rejects mixed-group packs and remembers built packs by fingerprint.

**Details** —
- Files without a recognisable release form their own group and never win against a named one.
- A row without a fingerprint falls back to member comparison.

## DL-13 — Pack reuse and language closure

A season pack immediately serves the remaining episodes of the same release already in the queue and closes the language for its source on every episode it really contains.

**Why** — Once the archive is on disk, the other episodes of the same release should be served in the same run without extra fetches or later searches.

**Ohne Test** — Pack reuse and language closure are exercised by `seasonpack`, which serves queued followers from a cached archive and marks languages closed.

**Details** —
- Only episodes already in the queue are re-sorted and served; the pack does not require completeness of the whole season.
- Episodes the pack does not contain stay open.

## DL-14 — Queue slots and id lookups

The download queue holds slots rather than Jellyfin objects. Series and track lookups go through the id, with the object's own list only as fallback.

**Why** — Holding full Jellyfin objects for thousands of episodes inflates memory; a lightweight slot releases the object after each pass and lets missing items drop out cleanly.

**Details** —
- A slot carries identifier, series identifier, season, episode, name and creation date plus a flag for items without identifiers.
- The object is fetched each pass via `GetItemById` and released afterwards.
- Pack followers compare season, episode and series identifier from the slot.

## DL-15 — Fetch verdicts

Each fetch route records its own status, error name, byte count and payload in one result, starts from a cleared verdict so an unmade request reads as no request made, and files that verdict where it was measured.

**Why** — Mixing verdicts between routes or candidates would blame the wrong source and hide the real outcome of each fetch attempt.

**Ohne Test** — Per-route fetch verdicts are only observable by inspecting the run log and the reported outcome of each candidate fetch in a live run.

**Details** —
- An entry resolved once is passed on as identity and not read again from the file name at a deeper level.
- The finding is reported on the spot; a `ReportedUtc` mark prevents the in-flight pass from filing it twice.

## DL-16 — Empty fetch retry and defect reporting

An empty fetch is repeated once after ten seconds before it counts as a finding. Every finding such as an empty answer, a pack without data or a failed content check is reported to SubDL in the same run, and the SDH path reports with the same categories.

**Why** — A single transient empty response should not burn a candidate, but a confirmed defect must be reported and marked spent in the same run.

**Details** —
- A pack with more than one member produces a selection result, not a defective upload; a one-member pack is reportable.
- A reported candidate is spent and is not fetched again.
- The accepted reports appear in the statistics as "Downloads: Broken subtitles reported" under the Auto-Sync row.

## DL-17 — Quality gate per file

A quality gate judges each file rather than its candidate, drops cues below the visibility threshold before the checks and the write, and takes the state hash after that drop.

**Why** — A pack can contain several files for the same episode, and a sub-millisecond cue is noise, not evidence against the whole archive.

**Details** —
- Cues of 100 ms or less are dropped before the gates run; the remainder is renumbered and written in canonical form.
- The state hash is taken after the drop.
- If the first file fails, the archive on disk is asked for its next matching file without a new request or download unit; only when every matching file fails is the candidate rejected after fetch.

## DL-18 — Offset fitting and repair

The offset is a piecewise-constant function of time fitted by exact dynamic programming, applied as one constant offset or a per-segment staircase, and a moving offset is repaired segment by segment at the drift gate's boundaries.

**Why** — Subtitles can be shifted by a single delay or by several changing delays, so the fit must find the simplest model that the evidence supports and apply it exactly where the evidence says the delay changes.

**Ohne Test** — The offset fit/repair algorithm has no automated test; its output is only validated against real drift corrections observed in production runs.

## DL-19 — Fit reference and audio fallback

The fit first reads the first embedded subtitle text track, but only when that first track is not forced. A forced first track carries only foreign-language scenes (ST-07) and is never a valid dialogue reference; it is skipped immediately and the audio reference is used directly, and no second text track is tried. When the first track is non-forced, it only counts as a valid reference when it passes the same download-gate chain as a fetched candidate: language check (when enabled), structure, minimum cue count and runtime span. A track that fails any gate or is not measurable (PGS, VobSub, missing) is treated as absent and the audio reference is used directly. No second text track is tried. Music and noise lines do not count as speech time, the original audio track is preserved, and a shift above one second must prove itself by the same gain threshold on both reference paths.

**Why** — A text reference is independent of every subtitle being tested, but only when it is healthy enough to be a reliable anchor; an unhealthy text track or a forced fragment must not be used while a usable audio fallback exists.

**Details** —
- First subtitle track `0:s:0` is read as text and checked against the download-gate chain when it is not forced.
- A forced first track falls back to audio immediately and no further text track is tried.
- A failing or untestable non-forced text track falls back to audio immediately; no further text tracks are considered.
- The fit compares line starts against line starts, splitting recursively with a minimum gain of `0.03`, at most eight segments, and at least twenty lines per segment.
- The text reference is rejected when its significance is below `2.00` or it offers too few lines; the audio path is used only if no usable text track is present.
- The audio fallback reads the first spoken track in container order, excluding audio description, commentary and sound-description tracks; a language-matched track remains available as a non-default path.
- Candidates whose release name marks them as audio description (`Audio Description`, `Hörfilmfassung` or `AD` as a word) are neither fetched nor synchronised.
- The audio envelope is one value per 20 ms window in the 16 kHz speech band, stored compressed in `<data-folder>/audio-fit.sqlite`, valid for three days, capped at 128 MB compressed; cleanup runs on write and during Database Refresh.
- A shift above one second needs at least `0.15` gain on both the text and the audio path; the same code writes the corrected lines for either measurement.
- The language, runtime and media type passed to the embedded gate from the fit path are the same ones the seeder path uses, so the stored verdict is identical regardless of which path measures first.

## DL-20 — Sidecar slot assignment

Aligned files are written from slot 01 upward and untouched originals from slot 51 upward. Kept originals occupy slots 51 to 99 while corrected files stop at 49. Every slot is written in two digits in track order with the original selectable and locked against upload.

**Why** — Encoding the file kind in the slot number lets Jellyfin present aligned and preserved originals separately and prevents the upload side from treating an untouched original as publishable.

**Ohne Test** — Sidecar slot assignment is checked by `gui-structure` (slot-range wording) and exercised by `dupskip`, which relies on slots 51–99 being reserved for kept originals.

**Details** —
- Corrected and aligned files use slots `01–49`.
- Kept untouched originals use slots `51–99`.
- The slot is always written as two digits and reflects track order.
- Kept originals are selectable in the player but locked against upload.
- In relaxed reup-protection mode, corrected files in slots `01–49` may be cross-published to other sources; originals in slots `51–99` are never cross-published.

## DL-21 — Correction retry and language closure

The downloader repeats a candidate until its correction proves itself within the QA retry limit that bounds the fit. A file the fit finds nothing wrong with becomes the good file at slot 01 with its original at slot 51. A language closes on exactly one corrected file once a version passes significance.

**Why** — Bounding retries keeps runtime predictable, while the significance gate ensures only a genuinely corrected subtitle marks the language as complete.

**Details** —
- The QA retry limit applies only to the fit; other quality gates do not give up.
- A good file is written to slot `01` upward, its untouched original to slot `51` upward, and the walk ends.
- A language receives exactly one corrected file.
- A kept original in slots `51–99` does not count as evidence that the pair is closed; the pair stays open and the run remembers the release to avoid refetching it.
- Only a version that passes significance closes the language pair.

## DL-22 — Auto-sync worker isolation

The auto-sync runs as a worker of its own with its own status row shown only while it works, and every worker row reports only its own result in the run's own log words.

**Why** — Treating auto-sync as a separate worker shows exactly when alignment is happening and keeps dry-run wording consistent with the rest of the run log.

**Details** —
- The auto-sync status row is opened immediately before the measurement and closed afterwards, including on abort.
- The row uses the run's own log wording (for example "would have saved" / "would have uploaded" in a dry run).
- Each worker row reports only its own result and does not borrow text from another row.

## DL-23 — Upload follow-up scheduling

An upload run arms the follow-up appointment when a source with a postprocessing pass takes part, and the scheduled follow-up job appears exactly once in its own row.

**Why** — The postprocessing pass is required for handle remapping regardless of how many uploads succeeded, and the follow-up job needs a dedicated status line instead of being folded into another worker.

**Ohne Test** — Upload follow-up scheduling is exercised by the `followup` suite, which verifies that the dispatcher arms the postprocessing appointment and shows it in its own row.

**Details** —
- The follow-up is armed whenever a source with a postprocessing pass participates, independent of how many uploads or packs the run delivered.
- The scheduled follow-up is shown by its own row exactly once.

## DL-24 — Configuration page layout

The download tab reads in cycle order with everything a run needs in the general library tab. The correction block is one section with one switch that covers the whole of what it names. The page carries its JavaScript once, and user-facing text never contradicts the code.

**Why** — Settings must follow the operator's mental model of a run, switches must control exactly what they claim, and duplicated or misleading text causes real misconfiguration.

**Ohne Test** — The download-tab layout is checked by `gui-structure` (cycle order, target-languages placement, single-script inclusion, text-vs-code consistency).

**Details** —
- Target languages move to the General tab directly under the library selection.
- Download tab order: "Continue after daily limit", "Follow-up rounds for downloads", "Automatically synchronize" — all above the quality gates.
- Correction is one section with one switch and no intermediate heading.
- The page includes its JavaScript once; there is no second script route or page-script file.
- User-visible text must not refute the code (for example "cannot correct", "never shifted", "is only reported", "cannot touch").

## DL-25 — Run reporting and statistics

The run reports its abort against queued items and its progress over every selected item, counts only alignments that really happened, and formats each statistics row so the name keeps the number in its column at one right edge.

**Why** — Honest counts and a stable table layout let the operator distinguish a run that found nothing from one that did nothing.

**Ohne Test** — Run reporting and statistics layout are checked by `gui-structure` (the statistics table and its row labels) and exercised by the `reporting` suite.

**Details** —
- The abort denominator counts queued items; the progress counter covers every selected item.
- The end-of-run aggregate line distinguishes saved, no candidates, language not available, skipped with reasons, failed, and processed/queued.
- Auto-sync has its own status row; statistics count only real alignments.
- No statistics row name is longer than `Downloads: Broken subtitles reported`.
- Values are right-aligned at the table's right edge; narrow devices scroll horizontally instead of squeezing the number.

## DL-26 — Embedded download gates

Embedded text tracks are judged by the same download-gate chain as fetched candidates: language check (when enabled), structure, minimum cue count and runtime span. The language, runtime and media type passed to the gate must be the ones the seeder path and the fit path share, so the cached verdict is identical regardless of which caller measures first. A track only counts as present for "only missing" downloads, and as a valid auto-sync reference, when it passes. A track that cannot be measured as text (PGS, VobSub) or that fails a gate is treated as absent. Forced tracks are not measured and never serve as a fit reference; they do not count as dialogue subtitles (ST-07). The gate has its own switch that is on by default and is independent of `DownloadOnlyMissing`.

**Why** — Reusing the candidate gates on embedded tracks prevents a broken, foreign-language or stub embedded track from making the plugin believe the language is already covered, and prevents a bad embedded track from steering the auto-sync. Identical inputs from both callers keep the cache consistent.

**Details** —
- The switch `QaEmbeddedGates` defaults to `true`.
- The switch is independent of `DownloadOnlyMissing`: when `DownloadOnlyMissing` is off, the gates are not consulted for coverage, but the auto-sync still uses them for reference selection.
- PGS and VobSub tracks are not text; they are reported as `untestable` and treated as absent.
- Forced tracks are not measured and are never a fit reference; they do not count as dialogue subtitles (ST-07).
- The verdict is cached per file hash, stream position and language in the `track` row (`GateVerdict`, `GateMeasuredAt`, `CueCount`, `CharCount`).
- The cache is invalidated when the media file changes (hash change), not by configuration changes.
- The fit path passes the track's mapped language, the item runtime and whether the item is an episode, matching the values the seeder path uses.
- A single helper, `FfmpegTools.ExtractFileTextsAsync`, extracts every non-external text position of the file in one ffmpeg pass and stores the results in `ExtractedTrackStore`. It is shared by the seeder, the embedded gate and the fit reference so the same file is never extracted twice in one scan.
- A full cache hit on every text position skips ffmpeg entirely; a partial miss still sweeps all text positions once and fills the store for the missing and the already-cached positions alike.
- Bitmap tracks (PGS, VobSub) are not part of the sweep and remain `untestable`. Forced text tracks are extracted with the sweep but are not measured by the dialogue gate (ST-07).

## DL-27 — Languages and hearing-impaired handling

Target languages form an unordered multi-select with an optional hearing-impaired addition searched in its own HI lane. The downloader reads the HI flag of the file it actually fetched. Only-missing has two real modes, a language change needs no reset pass, and the loud-word rule applies only where the file uses lowercase.

**Why** — Languages and HI variants must be requested, stored and interpreted consistently without forcing a global rescan for every configuration change.

**Details** —
- Target languages are a multi-select without priority; the default is `AR, EN, ES, FR, HI, ZH`; empty means download is off; `DE` is absent.
- The hearing-impaired checkbox is off by default; the best HI candidate per item and language is downloaded in addition and stored as `<basename>.<lang>.sdh.srt` from a separate `&hi=1` search.
- The HI flag is read from the actual pack member file that was fetched; for a plain single-file release the candidate's flag governs.
- "Only missing languages" off means one download per language regardless of existing tracks; on means both sidecar and embedded track count as present.
- A target-language change compares the stored language list and timestamp against the current configuration; affected files become due again without a global reset pass.
- The loud-word rule applies only when the file uses lowercase letters; scripts without case distinction are excluded.

## DL-28 — Refetch schedule and library notification

Refetch runs on a manual, daily, weekly or monthly interval governed by the per-file last-search stamp, a missed anchor is taken up by the next regular fire, and a run that saved subtitles enqueues a Jellyfin search for new and updated files.

**Why** — The refetch rhythm controls API load, missed slots must not stack, and Jellyfin must index freshly written sidecars.

**Ohne Test** — Refetch rhythm and Jellyfin library-notification timing are only observable in the live scheduler log and the Jellyfin library scan queue.

**Details** —
- Refetch interval: manual / daily / weekly / monthly; default weekly.
- The per-file last-search stamp and the stored language list protect already-downloaded languages and control re-search.
- The empty-answer extension column stays on the record and plays no part in the re-search decision.
- A missed anchor is taken up by the next regular fire; the marker counts the claim, not the outcome, and missed slots do not stack.
- A run that saved subtitles enqueues a Jellyfin library scan in "search for new and updated files" mode (`MetadataRefreshMode` and `ImageRefreshMode` = `Default`); the notification is enqueued, not awaited.
- The hand-over to Jellyfin is not toggleable.

## DL-29 — Missing external subtitle download pipeline

The download pipeline searches each queued item for missing external subtitles against the configured target-language list. It downloads the best candidate through the shared API client, registers the result in the registry, and writes the subtitle as an external sidecar next to the media file. The pipeline has its own scheduled task, its own switch and its own status block.

**Why** — The missing-subtitle search and download is a distinct pipeline with its own controls and reporting.

**Ohne Test** — The missing-external-subtitle pipeline is a high-level architecture summary; the end-to-end behaviour is only observable in a live download run with missing sidecars.

## DL-30 — Shared loose subtitle file-name reader

One shared reader resolves loose subtitle file names to a language and a hearing-impaired flag. The uploader, the pipeline's missing-language check and the database refresh all call it. The only hearing-impaired marker is `sdh`; `.part` is never a subtitle; a marker is consumed by itself and the language token is read from the position before it. Recognized shapes are `<base>.srt` (no language, detected before upload), `<base>.<lang>.srt`, `<base>.<lang>.sdh.srt`, and the numbered slots `<base>.<lang>.<n>.srt` the downloader writes.

**Why** — A single name parser prevents duplicated rules and inconsistent interpretation.

**Ohne Test** — The shared loose-subtitle name reader is exercised by `endpoints` and `dupskip`, which parse and build the `<base>.<lang>[.sdh].srt` shapes the seeder and uploader share.

## DL-32 — Completeness inquiry

Completeness for an item and a source derives from the result rows through one shared inquiry, with a total verdict space of delivered, already present and missing, no verdict without a decision, a pack closing its episodes, and the inquiry order leaving the verdict unchanged.

**Why** — Completeness must be evidence-based and stable, regardless of which source was asked first or whether the result came from a single file or a pack.

**Ohne Test** — The shared completeness inquiry is only observable in the run log and the resulting open/closed language verdicts in a live or replayed run.

**Details** —
- Verdicts per target language and source are delivered, deliberately rejected, and neutrally already present.
- Quota exhaustion, network or write errors, failed fit, aborted cycle and deferred are not verdicts; the language stays open and is asked again in the next cycle.
- Once one active source delivers, other active sources see the already-present verdict for that language.
- A source that is switched off, unconfigured or does not carry the media kind is not active and holds nothing open.
- The status line lists open languages per source, not as a sum over sources.

## DL-33 — One fitted sidecar per (language, hearing-impaired) pair

A single sidecar in the corrected range `01–49` closes its pair `(language, hearing-impaired)`. The pair is closed regardless of the stored status of that sidecar — `rejected`, `downloaded`, `uploaded` and `observed` all name a file that exists — and regardless of the `Only missing languages` switch. A forced sidecar is a different datum (ST-07) and does not count. The download pipeline refuses a second write for the same pair with its own log line, even if the arriving candidate differs in content.

**Why** — One proven or fitted file per pair is enough; searching for or writing a second subtitle of the same language and variant only burns quota and slots. The slot number itself is the evidence.

**Details** —
- A sidecar whose name places it in slots `01–49` closes `(language, hi)` for both the regular and the variant search.
- Originals in slots `51–99` still do not close the pair (DL-20, DL-21).
- The rule applies in `onlyOwnDownloads` mode as well; the fitted slot overrides the switch.
- The download pipeline checks the rule after the byte-identical guard (SR-36) and before choosing the next free slot.
- A rejected fitted sidecar is still evidence; it only means this plugin already judged the file, not that the file is absent.

## DL-31 — Forced-release candidates are rejected

A candidate whose release name carries `.forced` as a component (for example `Movie.2020.forced.srt`,
case-insensitive) is discarded before any save, counter or upload. `Unforced`, a bare `forced` without a
separator, and `forced` embedded in a larger word do not match. Sidecars already on disk stay untouched —
only the candidate selection changes (operator decision 01.01.2027).

**Why** — A forced subtitle carries only the foreign-language parts over dialogue and is no dialogue
subtitle of its own; keeping it would fill a language slot with a fragment.

