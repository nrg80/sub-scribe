## 15. Logging, Status and Transparency

**F-M273:** **The configuration page has a host-free structural regression check.**

**The checks are structural, not wording-dependent:** a comment rewrite must not be able to raise a false failure.

**F-M23 [B2]:** Status view: two cumulative counters on the config page — subtitles uploaded and downloaded since the last reset. The line reads "N subtitles uploaded, M subtitles downloaded since the last reset"; the date stands on its own line below it. "Reset statistics" zeroes both and moves the date. Both are incremented at the end of every run from that run's summary, including runs cancelled from outside.

**F-M595 [U]:** **The statistics line "stopped before sending" counts only QA verdicts — and is called that.** Concept decision: the stopped-before-sending line counts only QA fails in the statistics. Finding: `StatusCounterDelta.rejectedUpload` fed from `summary.RejectedCandidates`, and this counter stood at **twelve** places — duplicates (`duplicate-remote`, `duplicate-content`), unmappable language identifiers, extraction faults, locked sources, self-echo. The line thereby claimed a quality verdict over tracks that had never seen a gate. New: `summary.RejectedQaFail` counts exclusively the verdicts from `GateReject` (size floor 2 KB, cue count < 30, SRT structure, sync plausibility) — `ScreenContentQa` returns `out bool qaFail` for that and sets it at exactly one place. The statistics read `RejectedQaFail`, `RejectedCandidates` remains as a run count in the log. The line is now called "Uploads: QA fails not sent", 25 characters, under the table width of 41. Checked by T305.

**F-M207:** **The cumulative counters live in the database; a database reset resets them with it.** Stored as one single row in the database, with 64-bit counters.

`scope=all` calls the reset in the same operation, so display and data cannot disagree.

There is no one-off adoption of the XML totals, together with its flag. The XML fields stay in place, unread, so a downgrade finds them — nothing adopts them and nothing writes them. Counters that a database reset clears stay cleared; no path seeds them back from the configuration file.

**F-M209:** **A run's in-run watchdog is torn down on EVERY exit path, and its grace is a constant 6 minutes.** The grace does not scale with any setting: it must cover the longest legal single operation. One file transfer is allowed 5 minutes, so a scaled value could abort a working run (the old scale gave 2.4–3.8 min). Waiting out a configured pause is always legal; only a genuinely frozen run exceeds the grace.

**F-M224:** **The plugin's own log mode is the only authority.** Jellyfin's Serilog pipeline filters a record before the sink writes it, and Jellyfin exposes no API to change its own log level. The plugin therefore writes **everything at the normal level** and gates the detail itself in the log helper (the per-item level, the trace level → Verbose+; the detail level → Debug+); `Normal` stays lifecycle/summary only and warnings/errors are never gated. No plugin line may be written at Trace.

**F-M615 [U]:** **The title database no longer keeps silent.** Concept decision: the title database no longer keeps silent about its faults. `IsClosed`, `Close`, `Note` and `Clear` caught **every** exception without a word; the title lock did not hold in four runs (482–485, always `tt35538033`, `tt34685692`, `tt34379051` → `exists-other-year`), and nothing was to be seen in the log. Now the plugin attaches a log at start (`AttachLogger`): read, write and close faults appear as a warning with type and text, an **unattached** database is reported once per process. Every access stands as a Debug line in the log (`not in the store`, `open, attempts N`, `is closed`, `attempt N written`, `closed and written`). That makes visible in the next run whether the entry is written and is there again in the next run. **Addendum F-M771:** two lines join them, both at Information: `reopened for a probe after N day(s)` and, in the closing line, `closed and written until <date>`. Without them a probe would be invisible — a run would look exactly like a run on a closed title. **Addendum 487:** the first three lines (`attempt N written`, `closed and written`, `is closed … the ladder is skipped`) stand at **Information** — Jellyfin does not show Debug in the standard log, which is why run 486 was blind despite the log (0 lines). Checked by T325.

**F-M618 [U]:** **The title database says loudly what it reads.** Finding: `tt28638842` was closed at 21:14 and logged (`closed and written`), but began the next run again at `attempt 1 written`. The line was gone or was not found, and the read lines stood on Debug (hence invisible). Now **every** read access stands at Information: `NOT in the store — the ladder runs again`, `open, attempts N (<Grund>)` or `is closed (<Grund>, attempts N) — the ladder is skipped`. Three lines per title and run, so it is unambiguous whether it is written, read or deleted. Checked by T325 (the lines are the same, only at Information).

**F-M619 [U]:** The call site logs the answer of the title database itself: `title <id>: store says closed=<wahr/falsch> ("<Grund>"), run memo=<wahr/falsch>` — one line per title and run, through the log of the pipeline (not through that of the plugin database). Reason: in 490 all write lines stood in the log, but **no** read line — so the answer had to be made visible where the question is asked.

**F-M226:** **Every plugin line's level is visible — as a text marker, written at the normal level (F-M224).** The marker `[N]` (Normal), `[V]` (Verbose and up), `[D]` (Debug and up) sits in front of the message. It is written by the normal level/the per-item level/the detail level/the trace level. Warnings and errors carry no marker.

**F-M225:** **Every plugin line belongs to exactly one level — and the statistics never depend on logging.** Ungated normal-level calls must not make `Normal` show diagnostics (resolved ffmpeg path, reschedule budget, seed pre-check timestamps). Assignment: internals and diagnostics → the detail level; per-item work → the per-item level; run lifecycle, abort reasons and task summaries stay at Normal. The counters are written in the single statistics writer from the run summaries, unguarded in the run path, and no log call carries a side effect in its arguments, so a `Normal` run counts exactly like a `Debug` run.

**F-M247:** **A dry run contributes NOTHING to the statistics — all six counters, not only the volume ones.**

A run started with a dry run/a dry run adds zero to uploads, downloads, QA-rejected downloads, QA-rejected uploads. A dry run does real work — searches, ranking, the TMDb id test, the QA gates — so its summary fills with plausible numbers while it saves no file and uploads nothing.

The log line reads `DRY RUN, would have uploaded {N}` / `{Saved} would have saved`. The rest of the download diagnostic aggregate is unchanged.

**F-M245:** **A message reaches the log through exactly ONE gate.** A call site picks the lowest level that must carry its message and calls the one matching gate; it never calls two gates for the same message. `Normal < Verbose < Debug` is cumulative, so two gates for one message put it in the log twice. Scope: the TMDb call trace in both pipelines.

**F-M597 [U]:** **Every track is measured — QA, source gates, slot waiting, sending.** Concept decision: every track is timed. The measurement showed: the interval between two uploads lay at 9.6 s (median, 500/h), of which 2.0 s network. The rest lay in a block that wrote **not a single log line**. Instead of guessing, `UploadSrtContentAsync` now carries a stopwatch: `qa`, `sources`, `slot wait`, `send`, `total` per track as one line at `Detail` (hence visible only in the debug log mode, so that normal operation is not spammed). The purpose is explicitly the diagnosis: the line says which step holds the time, and every optimisation afterwards can be checked against it instead of against a guess. **Addendum:** the first measurement showed that the time does **not** lie in the track (`send` 0.7–3.0 s, `qa`/`sources`/`slot` each under 100 ms at an interval of 9.5 s between two uploads). Therefore the same line now also measures the loop: `TAKT-SPUR` names per candidate the **interval since the last track** (verdict, database lines, bookkeeping) and the share of the chain in it. Checked by T307.

**F-M598 [U]:** **The whole run is measured too — upload with pack phase, and the download.** Concept decision: diagnosis points at the detail log level cover the whole upload run-up (pack etc.) and the download. Four lines at `Detail` per direction: **item list** (count after collecting and sorting), **pack phase** (duration until the end of the season pack planning, upload only). The other two are **item loop** (one line per item with the duration of the previous item, so that a single expensive item does not disappear in the sum) and **run end** (item loop and total duration). Together with F-M597 (track) and F-M596 (lookahead) every second of a run can thereby be assigned: run → item → track → phase. The lines lie explicitly at `Detail`, so that normal operation remains unchanged. Checked by T308.

**F-M599 [U]:** **The pack phase is measured from the inside.** Concept decision: the pack phase is optimised, so it has to be measured from the inside. The phase line from F-M598 names only the sum (measured 70.7 s at 1,416 items), with which nothing can be optimised. Therefore four further lines at `Detail`: **library walk** (the episode list that `CompleteSeasonsAsync` fetches once more itself), **episode count inquiries** (count and sum of the IMDb/TMDb calls via `SeasonEpisodeIndex.AiredAsync`), **file language scan** (count and sum of the looks into the files via `FileLanguages`). Separated from the planning is the **fill phase** (`FillOnly` per pack) — planning computes, filling talks to the network; whoever throws both into one number optimises the wrong part. Checked by T309.

**F-M218:** **The reject counters are persisted too, per direction, next to the volume counters.** Two 64-bit fields on the same single status row as F-M207, one field per counter — rejected downloads / rejected uploads: candidates **fetched and then thrown away**, one field per direction. The scope is every reject path, and it is F-M286 that defines it.

**Two counters were WITHDRAWN from this requirement:** *type-corrected-from-file-name* and *TMDb year-filter misses* — the row AND the counter. They are removed from every carrier: the two statistics rows, both entity fields, the writer and its early-out, the reset, both API responses, the pipeline increments and the resolver event. The BEHAVIOUR they measured is unchanged and still required (F-M217). Withdrawing a counter means withdrawing it everywhere: the check asserts the absence across page, entity, writer and API.

Every timestamp uses one format — US order (M/D/YYYY) with local AM/PM time — through the timestamp formatter and the time formatter, so stamps cannot drift apart per call site.

**F-M310 [B1]:** **The time an audio alignment spends is taken off the next download's pacing wait, never below zero.** The alignment runs after a subtitle download and before the next real download, inside a transfer pause sized for a download only.

Measured and settled in the rate limiter: the fit time books, the pause spends. Both alignments are measured — main track and hearing-impaired — in one helper. The measurement wraps the CALL, not the write, in a `finally` block, so a cancelled or failed alignment also counts. The credit is CONSUMED at the pause, once, and never banked: it can only bring the next pause down, never a later one. Floor 0 — the plugin never waits a negative time. Zero and negative bookings are discarded, not booked. With the alignment switched off nothing is measured, so the pauses are exactly as configured. Uploads are NOT affected (own limiter, own rhythm).

The run's DONE line reports what the alignment cost: `N fitted to audio (Xs)`. See F-M26, F-M308, F-M309.

**F-M309 [B1]:** **The audio fit is logged on two levels: WHETHER at Normal, WHAT AGAINST at Verbose.** At Normal, in the lines F-M24d prescribes: the run START line names the switch — `audio fit=on|off`. The run DONE line carries the counter — `N fitted to audio` (F-M286). At Verbose, the per-file detail to REPRODUCE a fit: `fit reads audio track {Pos} of {N} ({Reason}); subtitle {Release}` — the track actually READ, gated on the fit switch. Verdict lines: `auto-sync corrected …` / `not applied: …` at Verbose (F-M24a), one branch each; there is no `ffmpeg not available` branch, a missing ffmpeg reported once per run at Warning. See F-M24a, F-M286, F-M307.

**F-M314 [D]:** **The loose subtitle rename is gated by the SAME switch as the pack write — `Allocate missing language codes` — and not through resolving undetermined language codes.** Default changes ON→OFF, because `Allocate missing language codes` is off by default (F-M261). The gate only gates: the file is left as it is, the 2 KB floor and the "no confident verdict" exit unchanged.

**F-M313 [B1]:** **The statistics row counts the LOOSE subtitle files the seeder renamed so their name carries the language, in its own row.**

F-M278 renames an unlabelled loose subtitle to the shape this plugin writes. That is work on a file the operator owns, and it was visible only in the log. It gets its own row — `Loose subtitles: language codes added` — rather than sharing the pack row, because it is a different act on a different kind of file. A media container gets a language tag **inside**, a loose `.srt` gets a new **name**. One number for both could be read as either.

**No direction prefix**, for exactly the reason the pack row has none: the seeder serves both directions.

Counted on the MOVE, not on the attempt. Every refusal — the target name taken, a directory that cannot be listed, a filesystem error — leaves the file where it was and must not appear in the statistics as work that was done.

**F-M312 [B1]:** **A dry run does not rename either.**

The media container rewrite was already suppressed by F-M263, but this rename had **no dry-run guard at all**: the seeder contained not a single dry-run check, and the gate's switch covers the pack only. So a dry run moved the user's files around while its documentation promises it "writes nothing" (F-M22). The seeder now has one predicate for the whole class — the dry-run check, true when **either** direction has a dry run armed — because the seeder belongs to no direction. Tying it to one switch would let the other dry run edit the library. Detection still runs: the value of a dry run is answering what it WOULD do. The file is then recorded under its CURRENT name, the one really on disk.

 See F-M22, F-M259, F-M263, F-M278, F-M311.

**F-M311 [B1]:** **The statistics row counts the media FILES whose language codes the seeder wrote, and that row carries no direction.**

The seeder's allocation pass (F-M261) rewrites media containers; it is work the run did to the LIBRARY, so it gets its own statistics row. The count is one per FILE, not per code: a file that got three tags counts once. The gate keeps reporting the per-track number on its own Normal line.

**No direction prefix** — the seeder serves both directions, and the allocation pass sits BEFORE the direction checks, so a `Downloads:` prefix would claim a scope the count does not have. The label reads `Media files: language codes added`.

Counted only when the write actually happened: a dry run `stand`s the write down (F-M263), the switch `Allocate missing language codes` is off by default, and an undecidable detector writes nothing (F-M261) — all three leave the counter at 0. See F-M261, F-M308.

**Placement:** the row sits with the upload rows, directly under `Uploads: stopped before sending`. The two rows that carry NO direction (F-M311/F-M313) stay the last two — asserted in T123. A new row reads naturally as "append at the end", and only the grouping is lost when it goes there.

The column reaches an EXISTING plugin database: the schema is created only for a new file, so a new column arrives through an explicit `ALTER TABLE` guarded by `PRAGMA table_info`. The schema version is deliberately not bumped — the row grows by addition, an older build ignores the extra column, and a bump would stop the previous build from writing for nothing. See F-M30, F-M308, F-M311.

**F-M308 [B1]:** **The statistics counters are a TABLE, one row per counter, and the table names the direction each count belongs to.**

Form: label left, number right, both columns bounded so the numbers form **one vertical line**. Order: the two volume counters with **download first**, then the counter covering **both** directions, then the remaining rows **grouped by direction — all downloads, then uploads**. A row whose data is per-direction names it (`Uploads:` / `Downloads:`); one covering both says so. Order asserted (T123).

The wording states what happened, not the code's vocabulary:

 uploads DISCARDED BEFORE TRANSFER — upload candidates dropped before anything was sent, on the QA gates, the und/language checks and the self-echo guard; the upload direction fetches NOTHING.
 downloads rejected after being fetched — download candidates fetched and then thrown away.
 auto-synch — downloaded subtitles whose timing the run MOVED onto their audio track (F-M307), counted when APPLIED; no upload row. Operator's wording: `Downloads: Auto-Sync`.
 broken subtitles reported — sits under the Auto-Sync row, because the fit measures the file and this number counts the answer to it: files reported to SubDL as broken and accepted by the portal (F-M455). Only an accepted report is counted; a deferred or rejected one is none.

 See F-M218, F-M286.

**F-M286 [B1]:** **A reject counter counts what the run SPENT, and every counter is printed somewhere.**

Scope: **every path that fetches and then discards** — no bytes, content already known, broken content, hearing-impaired gate, und-off, unmappable language, self-echo, duplicate-remote, forced. A stored `Rejected` verdict without an increment is a silent discard.

Not counted: anything the run did not spend on — an empty hearing-impaired pool, candidates the walk left untried, a retry that re-runs a gate already counted.

The number reconciles with the day's quota (`requests = saved + rejected`) and both run lines print it. See F-M218, F-M24d.

**F-M958 [U]:** **Ein Download ist der Abruf, nicht die Ablage.** Betreiber-Anweisung 10.12.2026, wörtlich: „Ein download ist etwas das runtergeladen wurde und weiterverarbeitet wird. Down loaded. Hier gezählt als pack und als einzelsub", und auf die Rückfrage, welche der beiden Zahlen gilt: „Alles".

**(a)** Die Statistik führt zwei Download-Zähler: Einzeluntertitel und Staffelpacks. Ein abgelegter Untertitel, ein ohne Signifikanz abgelegter und ein nach der Verarbeitung verworfener zählen gleich — bezahlt wurde in allen drei Fällen der Transfer.

**(b)** Ein Staffelpack ist **ein** Download, nicht einer je Folge. Er zählt im Pack-Zähler, gleich ob er behalten oder verworfen wurde.

**(c)** Verworfen bleibt eine eigene Zeile und ist jetzt eine **Teilmenge** der Download-Zähler: sie zählt nur, was wirklich herunterkam. Eine Kennung, die die Quelle schon in der Trefferliste als unbrauchbar zurückweist, kam nie herunter und zählt weder als Download noch als Verwurf.

**(d)** Gemessen am 10.12.2026 im laufenden Betrieb: 32 abgelegte und 50 verworfene Einzelsubs sind danach 82 Downloads, dazu 5 Packs. Unter der alten Zählweise standen dort 32.

**F-M987 [U]:** **F-M958 gilt auch für den laufenden Lauf.** Betreiber-Befund 12.12.2026: „Nichts wurde geladen aber etwas abgelehnt?" — die Seite zeigte `0` geladen und `3` verworfen, obwohl F-M958(c) die Verwurf-Zeile als **Teilmenge** der Download-Zähler festlegt und die drei also auch als Downloads zählen müssen. Ursache: der gespeicherte Zuwachs rechnete richtig, der **laufende** Stand nicht — er reichte `Downloaded` (nur die abgelegten) und daneben `RejectedCandidates` (auch nie Abgerufenes, gegen F-M848) weiter. Es gilt: **(a)** `StatisticDownloaded`, `StatisticRejected` und `StatisticSeasonPacks` am Lauf-Ergebnis sind die **einzige** Quelle; gespeicherter Zuwachs und laufende Anzeige lesen dieselben drei. **(b)** Laufend wie gespeichert gilt: verworfen ⊆ geladen, und die Verwurf-Zeile trägt nur Abgerufenes. **(c)** Die Pack-Zeile zählt behaltene und verworfene Behälter, ein Behälter bleibt ein Download. Gemessen in T608.

**F-M24a [B1]:** **Tiered logging, all levels via Jellyfin's logger. DEFAULT: Normal.**

Normal: run STARTED/DONE lines with counters, run aborts with reason, critical errors, aggregate skip lines per reason class, wrong API keys reported ONCE as Error.

Verbose: per-file up-/downloads, SKIP reasons, dry-run lines, search results, QA reject reasons, TMDB API traces.

Debug: every SubDL API round-trip (search, download, upload, login), api_key always redacted; TMDB round-trips too.

**F-M24d [B1]:** **High-level log concept for Normal mode:** one summary line per run/direction with counters; one aggregate line covering the skip reasons of a download run; lifecycle events and warnings/errors once per event. **Amended (F-M286): the upload run writes ONE line with its two numbers — uploads and rejections — instead of none.** The old sentence ("no skip aggregate") dates from when the upload's reject number covered a single gate. With the counter now spanning every reject path, a run that discarded its whole inventory read exactly like a run that found nothing. What stays: it is one line with two numbers, not a per-reason aggregate — the per-item SKIP lines remain the Verbose detail.

**F-M152:** **The 429 reaction is decided by the server's rate headers and a live counter read, never by the status code alone.** Every response is parsed for the API's rate headers; the values are the daily limit, the remaining count and the exact server reset.

The counter is read from the account endpoint after a 429 and only then.

A 429 carrying a reset header is the account's daily limit: the run stops against the live counter unless continue-after-limit is on, and the next fire is anchored on the server reset plus the randomised 30–300 min offset (F-M182).

A 429 naming a transient server state is retried in place (F-M58); a 429 carrying no rate header and no named state is treated as an edge case and anchored on the next midnight, not on the daily limit.

The daily-limit decision and its anchor are one rule (F-M62, F-M238).

**F-M255 [D]:** **No candidate and no stream is discarded without a line naming it and the reason.**

Every exit inside the candidate walk that does not end in a save, and every per-stream exit of the upload collector, writes one line at Verbose (`[SubDL-D] … reject …` / `[SubDL-V] …`) carrying the release or file, the language, and the measured reason. The gates are named individually: download failure (no bytes, too few bytes, with the byte count), language detection, structure (monotonic flag, cue span), cue count, runtime, content-already-known. Named too: keep-best stop (with the number of untried lower-ranked candidates), the QA memory filter (with the ids it removed), the correction-hunt stop and its abandonment (with the reason no other candidate could change), and the empty HI pool (with its size). The reason carries the measured value, not a verdict.

Every candidate walk and upload-collector exit carries its measured value (monotonic flag, cue span, byte count).

The level is Verbose, not Normal: these lines are per candidate and per stream. The exits that already carried a counter but no line gained the line; the counters keep their meaning.

**F-M262:** **A rewritten pack is reported at NORMAL — one line per file naming which languages were written; the per-track detail stays at Verbose.**

The gate logged through the per-item level (Verbose and up) and the tag writer logged nothing on success, so at the default `Normal` a rewrite of a media file left no trace at all. A pass that EDITS the user's media must be visible at the level every install runs at.

One Normal line names the file, how many codes were written, which languages (distinct ISO codes, position order) and — when the identity moved — the old and new hash. Per-track positions and byte counts stay at Verbose. The seeder's identity line carries only what only the seeder knows, so the two do not repeat each other.

**F-M267:** **The waiting download/upload rows report the CYCLE's fate, not their own wait.**

`WorkerRunRegistry.DescribeCycle(cycleFinished, seederOutcome, seederDetail, directionOutcome, directionDetail)` decides the row of a wait-only task, with a strict ranking. Top of the ranking: (1) cycle not finished at the wait cap → `running` ("cycle still running at the wait cap"); (2) a `failed` direction or seeder → `failed`. Then (3) a `deferred`/`cancelled` direction, then a `deferred`/`cancelled` seeder → yellow; (4) a `skipped` direction, then a `skipped` seeder → grey; (5) otherwise → `ok`, carrying the seeder's numbers when it reported any, else "cycle finished".

Reporting the task's own "ok" is wrong twice over. It claims success when the wait cap expires while the seeder is still scanning, and it hides a quota stop behind a green light. the fallback word substitutes "not recorded" so a row cannot show a bare outcome word.

**F-M289:** **The direction rows are written by whoever OWNS the cycle — on an arrival cycle that is the dispatcher, not the waiting task.**

An arrival cycle starts in the dispatcher and never passes through the download/upload tasks. The dispatcher records both direction rows for the arrival triggers (`event`, `arrival-followup`) and only for those: on a scheduled or manual run the waiting task owns its row, and a second writer would fight it. The ranking is the cycle description (F-M267), so a row reads identically whichever path produced the cycle. The dispatcher marks both rows `running` at cycle start, so a cycle that dies mid-scan shows the attempt rather than the previous green.

A direction that is switched OFF is recorded `skipped`/`disabled`, not `ok`.

**F-M290:** **With no library selected the seeder does not start at all — it does not scan, pre-check, or take the run lock to conclude that there is nothing to do.**

No selection means there is nothing this seeder could look at, so the answer is known before any work begins. The check sits at the TOP of the seed step, ahead of the global run lock, the change-stamp pre-check and every database read. Reaching the same conclusion from inside `Scan` costs a held lock, a walked library and a touched database for a result that was already certain.

The row is `skipped` with "no libraries selected" — GREY, because a scan that was never allowed to run must not read like one that ran and found nothing. The wording matches the line `Scan` logs for the same condition, so the two cannot be told apart.

**F-M330 [D]:** **One lit lamp, for the worker that is working.**

Concept decision: the seeder gets blue only, download only download, upload only upload — not seeder and downloader, because they are successive. The cycle is a sequence — seed, then download, then upload — so at most ONE direction may be blue, and blue claims its own work, never a sibling's.

Each direction marks its run at the moment its own queue is prepared, and closes its own row from its own fate in a `finally` (closing the direction row). A failure or a stop still leaves no lamp hanging. The wait-only scheduled tasks never call `Start`: they start a cycle and wait. A direction whose run never began (switched off, empty queue, lock busy) keeps its row for the waiting task — which is what governs the writing of the direction row.

**F-M268:** **One colour rule for every worker: green = the work ran and ended without an exception, yellow = the work did not happen but nothing is broken, red = something is broken, grey = not run.**

The palette: the page accent is `#00a4dc`. `run` → accent; `ok` → `#107c10`; `failed` → `#a4262c`; `cancelled` and `deferred` → `#ffc107` (quota, run-lock deferral, user stop); `skipped` and `never` → `#767676`; a dry-run note → `#9a9a9a`.

The accent is also the link colour (F-M229) and the required-field colour (F-M228). Red is reserved for destructive and failed states. The quota bar uses the same palette for fill, warning (`#ffc107` at 75 %) and danger (`#a4262c` at 95 %). The bar's colour is decided by the fill ALONE — a local deferral never recolours it; that state is stated as its own line under the Workers list (F-M288).

**F-M352 [D]:**the status line names what does not run by itself — the lamps stay untouched.**

**F-M353 [D]:** **A stop clears the direction's lamp with its fire.** A stop cancels the direction's pending fire, and the quota answer carries no fire (`deferred: []`, `Deferred: false`). The row stops showing `defer` with the previous run's detail, instead of waiting for the next run to rewrite it.

**F-M354 [D]:**a status line names the STATE, not the row's own name a second time.** The three status rows are labelled `SubDL Login`, `SubDL API` and `TMDb API`. Their messages therefore carry the state only: `OK`, `reachable`, `wrong username/password`, `not authorized — check API key`, `rate-limited — try again later`, `no token returned`. The success lines carry no duplicated prefix: Upload and Download share one API line, `reachable` is ONE wording, used twice. The counter stands at exactly 2; statements about the KEY — `API key invalid / not authorized`, `API key not configured`, `API key invalid (HTTP 401)` — stay as they are, because the key is a different subject than the endpoint.

**F-M355 [D]:**a directory row names the library and its state — the path is not repeated.** The `Library directories` rows render the library name plus the state only (`Writable`, `Not writable: …`, `Directory does not exist`). The absolute path is not appended, because „Movies Writable" says the same thing twice and a long path pushed the state off a phone-width line. The path stays in the API answer (`DirectoryStatusDto.Path`) — diagnostics and tests read it from there, the page does not.

**F-M356 [D]:**the state word sits on the RIGHT edge of its row.** `SubDL Login`, `SubDL API`, `TMDb API` and the `Library directories` rows put the state word on the row's right edge (`.subdl-msg { margin-left: auto; text-align: right; }`). The word sits in one column with the workers block, instead of starting right after the label. Reason: the labels have different widths (login, API, library name, test line), so a left-aligned message began at a different x on every line and the block read ragged; `text-align: right` also keeps long messages (`Not writable: …`) ending on that same edge. The workers block itself stays LEFT-aligned — a right-pinned worker table was rejected earlier (F-M308 comment) and is not reintroduced.

**F-M357 [D]:**the refetch field describes itself in the words of its own name.** The description under `Refetch interval` reads `Refetch interval for download and upload.` The text names the thing, not a second name for it (F-M354/F-M355).

**F-M358 [D]:** *(überholt am 30.11.2026 durch F-M843 — der Betreiber hat die Randlosigkeit aufgehoben; die Messung bleibt als Beleg stehen.)* the status rows sit on the same rhythm as the worker lines.** At 390 px the three status rows lay **40 px** apart (19 px line + 2×4 px row margin + 12.8 px flex gap from the inline style). The workers block packs its lines at **one line height** — its rows are `display:contents` inside a grid without row-gap, so margins and gap have no effect there. Two blocks of the same page therefore breathed differently and the airy one looked broken on a phone. The flex gap left the inline style of `#ScribeStatusBox` and `#ScribeStatusBox.subdl-status-row { margin: 0; }` puts both groups on one rhythm; the `h4` between them keeps its own margin.

**F-M359 [D]:**the deferral note names the DAY of the next attempt.** The line below the Workers list reads e.g. `Download: download quota/rate limit — rescheduled — next attempt Tue 6:10 AM`: short weekday from the locale plus the time to the minute. The seconds are dropped here; a scheduled slot does not need them.

**Where.** The line under the Workers list that already reports a pending fire (`#ScribeLocalDeferLine`). The notes are appended after the fire notes, separated with `·`, and come from the same answer as the fire notes (quota `local.notes`), so the two cannot disagree. Nothing to say ⇒ empty line.

**The two words.** `off` = cannot start at all. `manual` = can start, but nothing starts it by itself. No word = it runs by itself; that includes `OnArrival`, which is an automatism too. One word per worker: `off` wins over `manual`.

**When `off`.** Download and Upload: toggle off, no library selected, or credentials missing. Download also: no target language set.

**When `manual`.** Download and Upload: the refetch interval (default weekly) on `Manual` (or the legacy `Never`) — no automatic pipeline cycles. Upload Postprocessing: upload toggle off, or its cadence on `Manual`/`Never`. Database refresh: the cleanup mode (default weekly) on `Manual`/`Never`. OSHash refresh: the hash refresh (default monthly) on `Manual`/`Never`.

**Unchanged.** The lamps, the stored results, the details and pending fires stay as they are, so a run never disappears behind a switch.

**F-M360 [D]:**the offset fit is fitted on the DIALOGUE lines only.** Music (`♪`/`♫`), bracketed sound labels (`[door slams]`, `{phone rings}`) and bare capitalised sound words (`GUNSHOT`) are excluded from the fit's input; every other cue is used. They are still MOVED — each takes the shift of the last dialogue cue at or before it, so the writer shifts every cue of the file. Fewer than 40 dialogue cues ⇒ the file is fitted on all its cues. Why: those lines sit on music or effects, vote the same at every candidate offset, and set σ, the segment-length floor and the block grid. Measured: Line.of.Fire S01E02 collapsed a real 6 s drop into one step (3 s off for 4.5 minutes) and Lioness S02E06 left a 12 s block standing. The exclusion fixed both and left seven exact files exact.

**F-M366 [D]:**no status without a run.** F-M365 took the row away from a download held back by the spent allowance; this closes the other four paths that wrote a row for work that never happened. The lamps know `run`, `ok`, `fail`, `cancel`, `skip`, `defer` and the grey "never" of a missing row — a switched-off direction rendered as a grey `skip`, which reads like a run that skipped something. Now no row is written for: the switch being off (download and upload), a cycle already active when the task fires, a run that never began (where DescribeCycle painted the SEEDER's sentence onto the direction's line). Nor for a Jellyfin restart before the run started (which claimed `ok / restart`). The cycle keeps saying all of it in the log — `download ran nothing this cycle (switched off|run never began) — no worker row` — so a missing row always has an explanation. A direction row is now written by exactly one thing: its own run, when it begins. A user stop still writes `cancel`, and a real deferral with a scheduled re-fire still writes `defer` with its time.

**F-M365 [D]:**a held direction writes no row.** When the SubDL download allowance is spent the direction does no work at all — no seed, no fetch. An own row with the cycle's timestamp and the word `defer` is dropped: the flag means „a re-fire is scheduled", which a spent allowance does not schedule. The hold is logged (`download held back — "download limit spent (50/50)"`) and both writers now leave the row alone: the waiting task and the cycle-end writer skip it. The switch being off still writes `skipped: disabled` — that is a deliberate configuration state, not a run that did not happen. Supersedes the row-writing half of F-M331.

**F-M364 [D]:**a segment that buys level on a song is vetoed.** The objective is the mean voice-band level under a cue, and sung vocals are louder there than speech. The Rainmaker S02E01 scored 0.640 for its opening block placed on the title song against 0.538 where the dialogue sits. So the fit pushed 58 cues 15.50 s early and the writer clamped two of them to `00:00:00,000 --> 00:00:00,000`. Mean level cannot separate the two, the ONSET at a cue start can: the level rises by 0.0006 across the cue starts on the song against 0.0227 for the same file's dialogue. Each segment is checked AFTER the fit; a segment that wins ≥ 0.10 mean level over the unshifted placement with an onset below 0.01 takes its NEIGHBOUR's shift. Calibrated on 46 files (~16 000 cues): exactly one segment reaches the 0.10 floor (Rainmaker +0.132; next-highest anywhere: 0.057), so only that file changes — from `−15,50` to `−2,00`, the shift its own remaining segments already use. The onset argmax inside a segment was rejected as a rule: it swings ±0.1 between neighbouring 0.25 s grid points and would fit noise.

**F-M361 [D]:** **A cue is a sound label when nothing but bracket groups remain.** After the markup strip and the dash trim, every `(..)`, `[..]` and `{..}` group is removed; if no letter or digit is left outside them, the cue does not feed the fit. This REPLACES the capitalisation guess and the leading-bracket rule of F-M360. Embedded SDH writes labels in lower case — `(gunshot)`, `(crowd shouting)` — which the capitals rule could not see: 336 of 22 992 cues over 30 embedded HI tracks. A cue that starts with a group but carries dialogue outside it — `(SCOFFS) Okay, so now what?`, `[Shirley] Hey!` — IS dialogue, and the old rule had thrown 1 848 of those away. Net on the same corpus: labels drop from 22.9 % to 16.3 % of the cues, the fit gains 1 848 dialogue anchors, 0 false hits on bracket-free lines.

**F-M193 [B1]:** **`/user/mySubtitles` is NOT paginated — the counters must count DISTINCT upload ids.** The endpoint ignores `page`, `per_page`, `offset`, `limit` and `start`. The listing deduplicates by the upload id and breaks on the first page that adds no new id; rows with `UploadId <= 0` are kept unconditionally. The status line does not claim "in N pages".

**F-M265:** **The LAST run of each worker is stored in the database and shown in a "Workers" section on the General tab of the configuration page — one line per worker with the time of its last run and how it ended.** Only the last run is stored, not a history.

**Six outcomes**, each mapped to a colour and a word in the GUI: `ok`, `failed`, `cancelled`, `skipped` (a scan that found nothing to do). Also `deferred` (nothing broken, the work was pushed forward: run lock busy, quota, user stop) and `never`, plus `running` while a cycle is still working at the wait cap. Colour rule: F-M268. A `skipped` run still writes its row — "the task was not allowed to run" is information, and without it a disabled direction looks identical to a broken one.

**The dry-run note is CONDITIONAL**: a grey `dry run` note appears in the result cell only while the direction's dry-run flag is on. With the flag off the line stays clean.

**F-M398 [P]:** **The worker row of the status page marks a dry run with the word `dry`, grey, directly next to the result word.** When the worker stands on `run` (blue), the row reads as "run dry". A badge in its own column widened the row by roughly 50 px and pushed the status out of frame on narrow displays.

**F-M409 [P]:** **The `dry` mark carries the same grey as the word `cancel` (`#767676`).** Two shades of grey side by side on the same page claimed two meanings where one is meant: "nothing happened".

**F-M293:** **A Jellyfin restart is not a user stop; the worker row reports what it actually did.**

**F-M870:** **Ein Stopp ist ein Stopp — nicht „deferred".** Betreiberanweisung 01.12.2026: „Wenn download auf stopp geht ist es nicht defer". Standen in derselben Runde ein erschöpftes Kontingent **und** der Stopp-Knopf, schrieb der Kontingent-Zweig „deferred — rescheduled" über das „user stop" der Stopp-Route. Jetzt gewinnt der Stopp: die Zeile steht auf `cancelled`, und ihr Detail nennt beide Gründe („user stop — quota/rate limit had stopped the run before"). Erkannt wird der Stopp am **Marker**, nicht am blossen `StopRequested` — ein Neustart setzt das Flag ebenfalls und ist kein Stopp (F-M293). Gemessen in T508.

A restart cancels the running task exactly as the stop button does, and the token carries no reason. The task's catch therefore treated both the same — it wrote a stop marker, called the user-stop path, and that records `cancelled`/"user stop" for **both** directions at once, so a restart reported an action the user never took.

**The stop marker is the discriminator:** the `Stop` endpoint writes it *before* it signals, a shutdown never does. `PipelineStopSignal.HasMarker` tests it **without consuming it**; without it the row is `ok`/"restart". A worker with no stop button (postprocessing, OSHash refresh) can therefore never report a user stop.

**F-M294:** **"Deferred" means a fire was scheduled — for ANY worker, and the moment is named.**

A pending re-fire IS the deferral: it exists only because a run could not finish, so it decides the word and the colour of that worker's row — YELLOW as `defer` — for every row that does not claim something stronger. `failed` (broken) and `run` (in progress) are left alone; `ok` and `cancelled` both claim that nothing is owed, and a fire proves otherwise. All workers that can hold a fire are covered (both directions, database refresh, OSHash refresh, postprocessing), and the flag is read per worker from the coordinator rather than from the row.

The line under the Workers list names, per worker and in list order, its stored cause and when the fire is due. It is gated on the fire alone, so a restart cannot blank it; the seeder holds no fire of its own and never appears.

**F-M269:** **The database refresh's detail line names the compaction fallback.**

**This is a NOTE, not a red light:** the outcome stays `ok`.

**F-M339 [D]:** **Every number in an Auto-Sync log line is written culture-invariantly.** An interpolated number follows the host's locale, so the same code printed `t = +8,62` on one day and `t = +8.62` on the next, and the operator parses these lines. **The SRT timestamp formatter keeps its comma** — that is the file format, not a display choice.

**F-M292:** **A worker with an open fire is yellow, regardless of which worker it is.** The stored row describes the past run, the open fire describes what is still outstanding.

**F-M341:** **Every number in the correction line carries a decimal point, regardless of the host's language.** Tools read this line; a comma breaks the reader.

**F-M621 [D]:** **A worker row whose process died mid-run is closed at the next start — as `failed`, not as `cancelled`.** The end of a row is written only by `Finish` and `MarkCancelled`, and both need the running process. After a restart mid-run `Ended` stayed empty and `Outcome` at `run` (restart 04:36:40, the download last at item 1015 of 1417). The display reported „running" and the stop button answered `no cycle active — nothing to stop`, because there was no cycle left for it to abort. The lock file has long been treated as a corpse at start-up (`PipelineRunLock.ClearOnStartup`: „after a restart no previous run can still be alive"). The worker rows get the same counterpart: `WorkerRunRegistry.CloseOpenRunsOnStartup` closes every row with `Outcome=run` to `failed` with the detail „process ended mid-run (closed at the next start)" and writes a log line with the code F-M621 for it. **No user stop:** F-M293 records that a restart is not a button press, and `cancelled` would pin a stop on the operator that nobody pressed. `Ended` carries the moment the corpse was found, because at start-up nobody knows any more when the process really died.

**F-M623 [D]:** **The deferred cycle gets its own row under the workers — with reason and attempt count.** The refetch is the pipeline cycle, not a worker; that is why it was deliberately left out of `GetPendingFires` (F-M368) and appeared nowhere in the display. The daily anchor „daily 05:43" moved seven times in a row („Refetch fire … deferred — a run holds the lock"), while nothing stood under the Workers list — the reason existed only in the log. `ScribeSchedulerCoordinator.GetCycleDeferral` returns due time, reason and attempt count, the `WorkerRuns` answer is given `CycleDue`/`CycleWhy`/`CycleAttempt`/`CycleAttemptLimit`, and the page writes **one** line from them („Next cycle Fri 7:28 AM — run holds the lock (attempt 7/16)"), which disappears as soon as nothing is deferred. Deliberately **no** yellow worker row: the cycle has no own row it could hang on, and a permanent yellow on a foreign worker would be a lie. An expired due time is no report (F-M368).

**F-M640 [D]:** **Every complete season gets exactly one line from the pack phase — built, skipped or rejected, with reason.** For `tt0000001` S2 (Sample Show, 10 of 10 episodes, one release group) at 20:36:46 only the candidate line stood in the log. After that never again a line about this season — neither pack nor rejection. Cause: the plan had no open pair for the season (each was already up as a single upload), so the pair loop ran empty, and the candidate fell silently out of the phase. From „everything already up" through „no pair open" to „skipped" nothing could be distinguished from the log — the operator asked whether a pack had been built, and the log could not answer. The phase therefore counts per season whether the plan had a pair for it, and writes **one** line for every season without a pair („nothing to pack from this run — the plan found no open pair for this season"). Seasons with pairs report per pair, unchanged.

**Addendum (12.2.0.2):** the line hangs not on the run but on the library — a season that is complete in the library but brings no episode from an **arrival run** no longer falls out silently. It reports at the debug level „complete in the library (N episode(s)), but this run brings none of them — an arrival run builds no pack". Exactly this case remained open on 19.11. after the first fix (Sample Show S2: candidate 22:06:33, nothing after).

**Addendum (12.2.0.3):** F-M420 now applies literally — a **full** run (refetch, manual) packs from the **library and the plugin database**, not from its queue. Only the arrival run stays limited to its own episodes. Before, the narrowing to the queue was active in both cases. The full run on 20.11. had 71 complete seasons in front of it and produced **0** packs, because only 64 positions lay in the queue.

**Addendum (12.2.0.4):** two silent spots closed. (1) `SeasonPack.ReleaseGroup` gets a **path with extension** — with `… 5.1 GRP.mkv` the last dot token was the extension, the group token before it was never checked (Pierre S1 reported `release group "?"`). The video extension now falls away first. (2) A file that carries **bitmap subtitles only** (PGSSUB or similar) now says so: `bitmap only (PGSSUB) — no text subtitle in this file, nothing to upload from it`. Before, the text filter produced an empty list and the run stayed silent — exactly the Pierre case, six episodes, only `eng` as PGS/SDH.

**F-M969 [S]:** **Ein fremder Text ergibt genau eine Protokollzeile.** CodeQL meldete dreimal `cs/log-forging`: Dateinamen aus der Platte und aus fremden Antworten gingen ungeprüft in Logzeilen, ein Zeilenumbruch darin hätte einen zweiten Eintrag erfunden. `LogSafe.Line` ersetzt Steuerzeichen, begrenzt auf **300 Zeichen** und wird auf den Grund angewendet, bevor er in die drei Zeilen des Warteverfahrens geht. Gemessen in T591.

**F-M982 [S]:** **Die beiden Download-Zeilen der Statistik zeigen Dateien UND die darin enthaltenen Untertitel — als `files/subs`.** Betreiber-Anweisung 12.12.2026: „Single subtitles downloaded (files/subs)" und „Season Packs downloaded (files/subs)", mit dem Beispiel „30/55" und der Begründung „auch bei einzelsubs kann eine zip mehr als ein srt tragen und die Dateianzahl und die Subanzahl so auseinander laufen". Es gilt: **(a)** `Downloaded`/`SeasonPacksDownloaded` zählen **Dateien**, die neuen Spalten `DownloadedSubs`/`SeasonPackSubs` die **Untertitel** darin. **(b)** Die Sub-Zahl wird aus den **tatsächlichen Bytes** gezählt (`ArchiveDiskCache.CountSubtitleEntries`: ZIP → Zahl der Untertitel-Einträge, sonst 1), nicht aus der Trefferliste geschätzt. **(c)** Die Seite schreibt „Single subtitles downloaded (files/subs)" und „Season packs downloaded (files/subs)" und setzt den Wert als `<Dateien>/<Subs>`. **(d)** Der laufende Lauf trägt beide Zahlen live mit (`LiveRunProgress`), die Schlusszeile nennt sie ebenfalls. **(e)** Verworfene bleiben ein eigener Zähler. Gemessen in T603.

**F-M983 [S]:** **Ein Voll-Reset lässt keinen Bestand zurück.** Betreiber-Auftrag 12.12.2026: „Lücken schließen" — nach der Frage „Haben wir Datenbanken die nicht im refresh oder reset sind?". Gemessen am 12.12.2026: `audio-fit.sqlite` hing **nur** im Refresh (`PruneFile` räumt Abgelaufenes), ein „Reset all" ließ bis zu 128 MB Messungen stehen; `purged-items.json` hing in **keinem** der beiden Wege; `cycle-queues.json` wurde beim Reset **umbenannt**, obwohl der Verteiler sie weiter schreibt. Es gilt: **(a)** Der Voll-Reset löscht `audio-fit.sqlite` samt `-wal`/`-shm` (`AudioFitCache.Clear`). **(b)** Er löscht `purged-items.json` samt Zwischendatei und meldet die Zahl der vergessenen Einträge. **(c)** Die Warteschlangendatei wird gelöscht statt umbenannt; `ReloadQueues` leert danach den Speicher, sodass Datei und Speicher denselben Stand haben. **(d)** Der Refresh bleibt unverändert: er prunt (Frist/Deckel), der Reset vergisst. Gemessen in T604.

**F-M984 [S]:** **Wer eine Richtungszeile öffnet, schließt sie auch.** Betreiber-Auftrag 12.12.2026: „dann kann keine ‚läuft noch'-Zeile über Stunden stehen bleiben". Gemessen auf prod: die Upload-Zeile stand von 20:08:52 bis 05:29 auf `run`, obwohl der Lauf um 20:16:49 mit `upload: finished` endete — erst der nächste Prozessstart schrieb `process ended mid-run (closed at the next start)` darüber, und der Betreiber las einen Fehlschlag, der keiner war. Es gilt: **(a)** Die Richtung merkt sich beim Öffnen ihrer Zeile, dass sie es getan hat. **(b)** Der Schließer im `finally` schreibt die Zeile auch dann, wenn der Lauf keinen eigenen Ergebnis-Satz hinterlässt — Ausgang `ok`, Detail `run ended without a summary of its own`. **(c)** Der Merker fällt beim Schließen. **(d)** Eine Richtung, die nie begann, fasst die Zeile weiterhin nicht an (F-M366). Gemessen in T605.

**F-M985 [S]:** **Auch die Upload-Pack-Zeile nennt Dateien und Untertitel.** Betreiber-Anweisung 12.12.2026: „Season packs uploaded (files/subs)". Die Zeile trug bisher nur eine Zahl (die Behälter) und ließ offen, wie viele Untertitel darin steckten. Es gilt: **(a)** `SeasonPacksUploaded` zählt Behälter, `SeasonPackSubsUploaded` die Untertitel darin — gezählt beim Abschluss des Behälters aus dessen Mitgliederzahl. **(b)** Die Seite schreibt „Season packs uploaded (files/subs)" und setzt den Wert als `<Dateien>/<Subs>`; die Einzelzeile heißt „Single subtitles uploaded" — dort sind Datei und Untertitel dasselbe, eine zweite Zahl wäre eine Wiederholung. **(c)** Der laufende Lauf trägt beide Zahlen mit. **(d)** Ein trockener Lauf trägt nichts bei. Gemessen in T606.

**F-M986 [S]:** **Die Statistik wird frisch gelesen und sofort geschrieben.** Betreiber-Befund 12.12.2026: „Viele Nullen für gestern 14 Uhr" — die Zeile stand seit 11.12. 14:31 still, obwohl ein Reset um 20:40 und ein Lauf um 03:20 (19 gespeicherte Untertitel) folgten. Ursache: der Zeilenspeicher einer Area lädt **einmal je Kontext** und hält die Instanzen lebenslang; die Statistik wird aber je Lauf nur **einmal** geschrieben und dauernd gelesen. Es gilt: **(a)** Lesen und Schreiben der Statistik gehen über eine Kopie **aus der Datei** (`ReadFresh`), nicht über die lebenslange Kopie. **(b)** Zähler und Reset schieben ihren Schreibvorgang mit `FlushPending()` sofort auf die Platte — ein Zuwachs darf nicht in einer offenen Sammelklammer warten. **(c)** Jeder Lauf schreibt **eine** Protokollzeile mit Zuwachs und neuem Stand (`statistics +X up / +Y down … -> now …`), damit der nächste Lauf den Ankunftsnachweis liefert. Gemessen in T607.

**F-M988 [U]:** **Ein Download ist der Abruf — eine Antwort aus dem Archiv-Cache ist keiner.** Vorgabe des Betreibers am 12.12.2026: 5 Staffelpacks mit 32 Untertiteln sind als `5/32` zu zählen, und zwar über den Sourcezugriff, nicht über den Cache. Bis hierher hing der Zähler am **Ablegen**. Ein Behälter, der geholt und vom Gate verworfen wurde, zählte als Datei, sein Inhalt aber nicht. Die Anzeige las sich deshalb „4/0": vier Behälter, null Untertitel. Jetzt gilt: **(a)** gezählt wird am Abruf (`ZaehleAbruf`), nicht am Ablegen. **(b)** Eine Antwort aus dem Archiv-Cache (`ServedFromCache`) zählt gar nicht — kein Abruf, kein Download. **(c)** Die Untertitel kommen aus den tatsächlichen Bytes (`CountSubtitleEntries`); ein Staffelpack zählt einmal je Archiv. **(d)** Verworfene Kandidaten sind enthalten, weil ihre Bytes kamen. Die Verwurf-Zeile bleibt die Teilmenge (F-M958). Die Begriffe stehen in `docs/TERMS.md` (Abschnitt *The two directions*), damit Download, Save und Upload nicht wieder vermischt werden. Gemessen in T609.

**F-M990 [S]:** **Jeder Cache-Zugriff schreibt eine Zeile — aber nur auf Debug.** Betreiber-Anweisung 12.12.2026: „Lese- und Schreibzugriffe, Löschzugriffe für alle Cache-Operationen (Datei, API, Audiosignatur) — aber Level Debug nur." Es gilt für alle drei Ablagen. **(a)** Datei-Cache (`ArchiveDiskCache`): `read hit`, `miss`, `write`, `removed`, `trim`, `purge`. **(b)** Antwort-Ablage (`ApiSearchCache`) und die neue Ebene der geparsten Treffer (`Sources.CachedSearchEngine`, F-M993): `read hit`, `read miss`, `write`, `VACUUM`, `clear`, `checkpoint`. **(c)** Klang-Speicher (`AudioFitCache`): `read hit`, `read miss`, `write`, `delete`, `prune`. Die Zeile nennt Schlüssel, Größe bzw. Anzahl und bei einem Treffer das Alter. Auf `Normal` steht keine davon — an einem Tag mit 968 Cache-Treffern ist das Protokoll sonst unlesbar; die Laufsumme (F-M965) bleibt die Zahl für den Bericht. Gemessen in T611.

