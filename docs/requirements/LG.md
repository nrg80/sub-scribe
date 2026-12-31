# LG — Logging and Status

This area governs what the plugin writes to the log, how counters and status are displayed, and how worker and direction rows report the outcome of a run.

## LG-01 — Log levels and gating

Every plugin message passes through exactly one log-level gate. The gate writes a visible marker in front of the message: `[N]` for lifecycle and summary lines, `[V]` for per-item work, and `[D]` for internals and diagnostics. Warnings and errors carry no marker. The chosen log level never influences counters or statistics.

**Why** — because a message that appears at two gates would be duplicated and because a Normal run must count exactly the same as a Debug run.

**Ohne Test** — Log-level gating is a cross-cutting policy; each level is exercised through logging tests, but the global gate is only verified by reading real log output.

**Details**
- `Normal` carries lifecycle events, abort reasons and task summaries; warnings and errors are never gated.
- `Verbose` carries per-item work; `Debug` carries internals, diagnostics and trace detail.
- A call site picks the lowest gate that must carry its message and calls that gate alone.
- Foreign text is sanitised before it enters any log line: control characters are replaced and the line is capped at 300 characters.

## LG-02 — Normal-mode summaries

Normal mode writes exactly one summary line per run and direction, one aggregate line that lists the skip reasons for a download run, and every lifecycle event, warning and error once per event.

**Why** — because the operator needs the run outcome without wading through per-item detail.

**Ohne Test** — Summary format is a text-layout concern; the exact summary wording is asserted by the logging test suite's output checks.

**Details**
- The upload run summary carries its two numbers — successful uploads and QA rejections — on a single line.

## LG-03 — Cumulative counters and reset

The configuration page shows cumulative volume and reject counters as a table that names each counter's direction. The counters live as 64-bit fields on a single database status row and are read fresh from the file and flushed immediately on every change. A full reset removes every related inventory file and clears the in-memory copy.

**Why** — because a stale copy or a partial reset would show yesterday's numbers after today's run.

**Details**
- Volume counters count subtitles uploaded and downloaded since the last reset.
- Reject counters count fetched-then-discarded candidates per direction.
- Reads use `ReadFresh`; the lifelong context copy is not used for statistics. Writes call `FlushPending()` immediately.
- Each run writes one log line that states the increment and the new totals.
- A full reset deletes `audio-fit.sqlite` plus its WAL/SHM files, `purged-items.json` plus its intermediate file, and `cycle-queues.json` directly, then reloads the queues so memory matches the file.

## LG-04 — Dry runs, rejects and QA verdicts

A dry run contributes zero to all six statistics counters. A reject counter counts only what the run actually spent effort on. The stopped-before-sending line counts exclusively QA verdicts.

**Why** — because a reject must describe spent work, not every reason a candidate left the pipeline.

**Details**
- The QA-fail line is labelled "Uploads: QA fails not sent".
- QA verdicts come from `GateReject` checks: a 2 KB size floor, fewer than 30 cues, valid SRT structure and plausible sync.

## LG-05 — Volume reporting

Statistics print one combined volume line per direction, reporting files and the subtitles inside them as `files/subs`. Closing lines separate single files and season packs so that zero singles do not look like an idle run. Files whose language codes the seeder wrote are counted without a direction, and upload listings are counted by distinct upload id.

**Why** — because pack and single subtitles are two sources of the same total and because the upload endpoint is not paginated.

**Details**
- Download line: "Subtitles downloaded (files/subs)" = `Downloaded + SeasonPacksDownloaded` files / `DownloadedSubs + SeasonPackSubs` subtitles.
- Upload line: "Subtitles uploaded (files/subs)" = singles plus season packs, with pack subtitles counted when the container is finalised.
- Closing wording distinguishes "saved single file(s)" from "season pack file(s)".
- The seeder's language-code row counts media files and carries no direction.
- `/user/mySubtitles` ignores page parameters, so the counter deduplicates by upload id and breaks on the first page that adds no new id.

## LG-06 — What counts as a download

A download is the fetch of a subtitle body, not its store or an archive-cache hit. Every fetched container is opened and its subtitle entries are counted before the pipeline decides whether it is a pack or a single. A container that delivers no matching episode still counts. Each counting line names the source that provided the body.

**Why** — because only a network fetch costs quota and because the delivered bytes reveal the true subtitle count.

**Details**
- Cache hits (`ServedFromCache`) do not count.
- `ZaehleAbruf` opens delivered archives and counts entries with `ArchiveDiskCache.CountSubtitleEntries`; non-archive bodies fall back to the source count.
- Upload containers are counted with `Pipeline/UploadCount` (`ForDeliveredContainer`, `ForSingle`) after they are built.
- Sources that unpack a ZIP report `ContainerSubtitles` so the run books one file with all entries and does not recount the same archive.
- Debug lines `pack counted`, `single counted` and `container fetched` end with `from <Provider>`.

## LG-07 — Timing and culture-invariant numbers

Every track, the whole run, the pack phase from the inside and each scan phase are timed at Debug level. Every interpolated number in a log line is written culture-invariantly with a decimal point.

**Why** — because optimisation needs to know where time is spent and because tools parse these numbers.

**Details**
- Per-track timing covers QA, source gates, slot wait and send, plus the loop interval (`TAKT-SPUR`).
- Per-run timing covers the item list, pack phase, item loop and run end for each direction.
- Pack-phase timing covers library walk, episode-count inquiries, file-language scan and fill phase.
- Scan-phase timing reports mark reads, table fullness, in-memory searches and projections with count, duration and row deltas.
- SRT timestamps keep their comma because that is the file format.

## LG-08 — Title database logging

The title database logs every read, write and close fault at Information level, and the call site logs the database's answer per title and run, including the closed state, the reason and the run memo. The database refresh's detail line names its compaction fallback.

**Why** — because a silently failing title store makes repeats invisible to the operator.

**Ohne Test** — Title database faults and answers are only produced when the store misbehaves; the failure paths are not triggered by automated tests.

**Details**
- Read lines state whether the title is in the store, open with a number of attempts, or closed with a reason.
- Write lines state each attempt and the closing boundary date.
- An unattached database is reported once per process.

## LG-09 — Visibility of discards, gates and cache access

No candidate or stream is discarded without a line that names it and gives the reason. The download gate logs per item the evidence it considered, the verdict it reached and the resulting enrollment. Every cache access, cleaner inventory and mark-chain read/write logs its key and verdict at Debug level.

**Why** — because a silent discard or a silent cache hit cannot be diagnosed.

**Details**
- Download-gate evidence includes the item id, kind, path, directory `lastWriteUtc`, list origin, up to twelve parsed names, target languages, hearing-impaired flag, auto-sync flag and required-pair count.
- File-cache (`ArchiveDiskCache`) lines: read hit, miss, write, removed, trim, purge.
- Search-cache lines: read hit, read miss, write, VACUUM, clear, checkpoint.
- Audio-cache lines: read hit, read miss, write, delete, prune.
- Oshash cleaner line: `oshash prune — N stale row(s) removed, M kept, R root(s) verified`.
- Mark-chain lines name source, hash prefix, position, language, hearing-impaired flag and subject count.

## LG-10 — Pack phase reporting

The pack phase writes exactly one line for every complete season, stating whether the season was built, skipped or rejected and why. A rewritten season pack is reported at Normal with one line per file naming the languages written. Loose-subtitle language allocation uses the same switch as pack writing.

**Why** — because the operator must be able to tell whether a pack was produced or why not.

**Ohne Test** — Pack phase reporting is a log/text-output rule; the per-season line is asserted by the logging suite's pack-phase output checks.

**Details**
- If a season has no open pair, the line reads "nothing to pack from this run — the plan found no open pair for this season".
- The switch is "Allocate missing language codes".

## LG-11 — Audio fit behaviour

The audio fit logs whether it is enabled at Normal level and what it fitted against at Verbose level. It fits its offset on dialogue lines only. It treats a cue that contains only bracket groups as a sound label. It vetoes any segment that wins level by aligning with a song. It also deducts the alignment time from the next download's pacing wait without dropping below zero.

**Why** — because fitting on music or effects would shift dialogue incorrectly and because alignment time must not double the pacing pause.

**Ohne Test** — Audio-fit behaviour depends on actual audio content; alignment decisions are only verified against real media files in manual runs.

**Details**
- A missing ffmpeg is reported once per run at Warning level.
- A cue is a sound label when, after stripping markup and dashes, only `(..)`, `[..]` or `{..}` groups remain and no letter or digit is left outside them.
- Fewer than 40 dialogue cues causes the fit to use all cues.
- A segment is vetoed when its mean level is at least 0.10 above the unshifted placement and its onset is below 0.01; it then takes the neighbouring segment's shift.

## LG-12 — Rate-limit reaction

A 429 response is handled by parsing the API's rate headers — daily limit, remaining count and exact server reset — and by reading the live counter, never by the status code alone.

**Why** — because the status code alone does not say when the limit resets.

**Ohne Test** — Rate-limit reaction parses live API headers; the exact header handling is only observable during real server overload.

## LG-13 — In-run watchdog

The in-run watchdog is torn down on every exit path and uses a constant six-minute grace period.

**Why** — because the longest legal single operation is allowed five minutes and a scaled grace could abort a working run.

**Ohne Test** — The watchdog grace period is a defensive timeout; it is only exercised when an operation exceeds five minutes in production.

## LG-14 — Configuration-page regression check

The configuration page carries a host-free structural regression check.

**Why** — because the page layout must survive across hosts without host-specific tweaking.

## LG-15 — Worker run registry

The Workers section stores the last run of each worker with its end time and outcome. A row left open by a process that died mid-run is closed as failed at the next start, and that end is written to the file immediately. A Jellyfin restart is reported as a restart, an internal abort is reported as an abort, and a user stop is reported as a cancel.

**Why** — because a restart or an internal timeout must not be pinned on the operator as a stop.

**Details**
- Open rows with `Outcome=run` are closed with the detail "process ended mid-run (closed at the next start)".
- `OperationCanceledException` is only treated as a user stop when the cancellation token was actually requested.
- An internal abort keeps the partial result and sets the outcome to timed-out, not stopped.
- A stop overrides a pending quota/rate-limit deferral; the line becomes `cancelled` and names both reasons.

## LG-16 — Direction rows

Only the owner of a cycle writes the direction row, and the row reports the cycle's fate. A held direction writes no row, no row exists without an actual run, every opened row is closed, and a stop cancels the direction's pending fire.

**Why** — because a direction row must describe a run that happened, not a wait or a future schedule.

**Details**
- The dispatcher owns the row on an arrival cycle, not the waiting task.
- A spent SubDL download allowance logs "download held back" and writes no row.
- A switched-off direction renders as a grey `skip` on the lamp, not as a row.
- A direction that never began logs the reason and leaves the row untouched.
- A direction that opened its row closes it even when the run produces no summary of its own, with outcome `ok` and detail "run ended without a summary of its own".

## LG-17 — Worker lamps

Each worker shows one lamp that is lit while it works. The lamp is green when the work ran without exception, yellow when nothing is broken but work is pending or a fire is open, red when something is broken, and grey when the worker has not run. A dry run is marked with the word `dry` in the same grey as `cancel`. The status line names anything that does not run by itself.

**Why** — because colour must mean the same thing for every worker and because a dry run is not a normal result.

**Details**
- The dry colour is `#767676`.

## LG-18 — Deferred cycles

Deferred means a recovery fire was scheduled for a worker or the pipeline cycle and the next moment is named. The deferred cycle gets its own row with reason and attempt count. The deferral note names the weekday and time of the next attempt.

**Why** — because a scheduled retry is a state of its own and must be visible without implying a broken worker.

**Ohne Test** — Deferred cycle rows are produced by the scheduler; the exact deferral note is only visible during real recovery scheduling.

**Details**
- The note only appears when a recovery fire is actually pending.
- The weekday is taken from the locale; seconds are dropped.
- The cycle deferral line includes the attempt count and its limit.

## LG-19 — Status-row wording

Status rows name the state rather than repeating the row's own label. They place the state word on the right edge of the row. They show a directory's library name and state without repeating the path. They describe the refetch field in its own words, and never fall back to a question mark for the library name.

**Why** — because a duplicated label or an absolute path pushes the actual state out of view and because a question mark hides a parsing mismatch.

**Details**
- The three API rows (`SubDL Login`, `SubDL API`, `TMDb API`) carry only the state word (`OK`, `reachable`, `wrong username/password`, `not authorized — check API key`, `rate-limited — try again later`, `no token returned`); success lines share one wording without a duplicated prefix.
- Library-directory rows render the library name plus its state (`Writable`, `Not writable: …`, `Directory does not exist`) and leave the absolute path in the API DTO, not on the page.
- The state word is right-aligned in its column so that ragged labels do not misalign the message block.
- The `Refetch interval` description reads `Refetch interval for download and upload.` — it names the field, not a second name for it.
- The library name is read from `libraryName`/`LibraryName`; if neither is present the path is used before any fallback to `?`.

## LG-20 — Status lights fetch and stream

Every status light fetches its own answer in parallel so that no row waits for the slowest source; the endpoint also streams all rows as one NDJSON response. The page accepts both `camelCase` and `PascalCase` spellings, every source including the slow ones appears in the single-fetch fallback list, and each row paints its own single-fetch result before the stream updates it.

**Why** — because a single slow probe would keep every lamp stuck on "Checking…" and because a blocked stream must not leave the page blank.

**Details**
- The status endpoint answers `?only=<source>` for one probe and `/Status/Stream` for all probes flushed line by line.
- The stream starts all probes at once and flushes each answer immediately, so rows paint as results arrive.
- Browsers without `ReadableStream` fall back to the single-fetch list.
- The renderer accepts `light`/`message` and `Light`/`Message` for every row, including the directory list.
- The single-fetch list covers all nine sources: `tmdb`, `subsource`, `subdl`, `subf2m`, `tvst`, `mst`, `os`, `addic7ed`, `wyzie`.

## LG-21 — No library, no seeder run

With no library selected the seeder does not start at all — it does not scan, pre-check, or take the run lock to conclude that there is nothing to do.

**Why** — because taking a lock and running an empty seed cycle would look like activity where none is possible.

**Ohne Test** — The no-library early exit is a short-circuit guard; it is indirectly covered by the library-scope tests but has no dedicated assertion.

## LG-22 — Memory report switch

The memory report lives on the Expert tab as a switch that defaults to off; when enabled it names the retained rows per area, not only their total.

**Why** — because raw process memory belongs in expert diagnostics and because the total alone does not say which area holds the rows.

**Details**
- When the switch is off the `/Plugins/SubdlSync/Memory` endpoint returns 404 and the status response carries no `Memory` field.
- When the switch is on the endpoint returns heap, working set, private bytes and GC counters alongside the plugin's `TrackedRows`.
- `TrackedRows` is accompanied by `TrackedByArea`, a descending list of counts per entity name, read under the same lock as `TrackedRows`.

## LG-23 — Database console switch

The database console lives on the Expert tab as a switch that defaults to off. When enabled it offers a read/write endpoint for the plugin's SQLite databases.

**Why** — because direct database access is an expert diagnostic tool and should not be exposed by default.

**Details**
- When the switch is off the `/Plugins/SubdlSync/Database` endpoint returns 404 for both GET and POST.
- When the switch is on GET accepts a single read-only statement per request and POST accepts a single write statement (INSERT/UPDATE/DELETE) with optional positional parameters.
- Allowed databases are fixed: `main` (`sub-scribe.sqlite`), `reports` (`sub-scribe-reports.sqlite`), `search-cache` (`api-search-cache.sqlite`) and `audio-fit` (`audio-fit.sqlite`). Anything else returns 400.
- GET allows only statements whose first keyword is `SELECT`, `WITH`, `PRAGMA` or `EXPLAIN`; POST allows only `INSERT`, `UPDATE` or `DELETE`. DDL, `ATTACH`/`DETACH` and `PRAGMA` writes are rejected with 400.
- Only one statement per request is allowed; a semicolon anywhere in the SQL returns 400.
- GET caps the result at 500 rows and sets `truncated: true` when the cap is hit.
- POST logs one line: `[Sub Scribe-DB] write {db}: {rowsAffected} row(s)`, without the SQL text.
- NULL values are returned as `null`; BLOBs are returned as Base64 strings.
