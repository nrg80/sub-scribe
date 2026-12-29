## 16. Tests of the rules from the test bench (F-M927–F-M932, F-M941–F-M945)

**T1:** Episode with mixed-language text subs and one wrong stream tag

**T2:** Movie with bitmap subs only (PGS) is ignored

**T3:** Corrupted subtitle stream in a pack passes to the QA reject

**T4:** Mini sub below 2 KB and 30 cues hits the size gate

**T5:** Series without a series IMDB is skipped as "no-imdb"

**T6:** Skip-dir and filename pattern hits are skipped

**T7:** An already uploaded file is not uploaded twice

**T9:** The same episode in two library copies is recognised by content hash

**T10:** Rate-limit timing stays inside the target rate and the jitter band

**T99:** The candidate walk's exits are reachable and each is the one that applies: it stops at the first CORRECTED file, and it stops when the download budget is spent.

**T104:** The upload binding binds the SCHEDULED run only: with upload switched off no anchor is armed, while BOTH manual routes still work, the dashboard button and the job's own endpoint, neither of which carries an upload gate any more.

**T105:** With a deferred fire pending, the direction's worker row is painted yellow (`defer`) even when its last run ended `ok`, and it returns to green once the fire is consumed. A red, grey or running row is left untouched, and the stored outcome underneath is unchanged.

**T111:** End-to-end against real audio, driving the FEATURE rather than a copy of its arithmetic. The sign of the correction is established on the material itself, by planting +5 s and applying BOTH directions. The direction landing within 0.7 s of the plain subtitle is `−detector`, and the check asserts that, so a sign flip fails here instead of doubling every corrected file. A subtitle already in sync comes back `applied=False`. The check measures and removes a shift planted at +2.5 / −1.8 / +6.0 s, with the corrected text lying within 0.7 s of the plain subtitle by MEDIAN offset, a file that took no part in the measurement.

**T112:** Driving the registry decision itself, not a copy of its arithmetic. An `uploaded` row survives a `duplicate-content` skip: after the identity move that the language-tag gate triggers, a skip over the same content leaves the row `uploaded` with its reason cleared and increments no reject. The same skip over content that is NOT up still writes `rejected` with its reason intact, so the two cases are told apart rather than both being called settled.

**T113:** Driving the rendered page text, not the markup. Every intro block under a section heading measures at most **300 rendered characters**, with tags stripped and whitespace collapsed, and carries **no measured value**. The ban list is the forensic vocabulary itself: `Measured`, a before/after arrow, an episode count, an accuracy figure, so re-introducing "Measured on 36 drifting episodes: worst line 10.74 s → 0.17 s" fails here rather than passing as prose.

**T114:** The staircase correction, driven on the SAME synthetic episode whose cues were built from a known burst list, and judged against that burst list. The ground truth that took no part in the measurement, because a correction scored with the detector that produced it is the exact inverse of its own measurement and always reports success.

**T115:** The specification's structure, checked without a build or a host. Every Contents counter equals the number of definition lines in its section, sub-headings and superseded entries included. Every requirement id is defined exactly once, the test numbering is gapless from T1, and every test a requirement names exists as a definition. The header status names the version `build.yaml` builds.

**T116:** The correction section's wiring, driven against the page file and the built DLL: exactly ONE checkbox in the section. Its id present in the markup and bound on load (default-on aware) and on save. The four absent ids (drift check, drift refusal, the per-language audio-track check, the anchor sync check) ABSENT from the markup and from the inline script. The configuration page as an embedded resource, so the page actually ships inside the DLL. And the automatic sync check defaulting to `true` in C#.

**T117:** The staircase scored against REAL material with the AUDIO as the only yardstick: no subtitle takes part, neither embedded nor as a loose subtitle.

**T119:** The fit is scored per cue against a **planted** truth on a file the operator has confirmed as good. Staircases are planted (a three-step staircase, a fine multi-step staircase in the opposite direction, a reversal, and an untouched control) and every applied correction must land within the tolerance of the planted value.

**T122:** The streaming decoder is asserted as two ABSENCES on the plugin source, because neither shows up in a log line and both would return silently. The materialising decoder does not exist (kein `ms.ToArray` and no `new float[…]` on the audio path: it held a 514 MB `byte[]` and a 514 MB `float[]` at once, and the OOM killer took the 140-minute files), while the streaming entry point exists. And **nothing persists the level curve**: no file, no cache, no database column, and no curve-shaped field in the data model.

**T123:** The statistics table renders one ROW per counter with the label and its number in two bounded columns, and every row names the direction its count belongs to where the data is per-direction.

**T124:** The fit's logging split, asserted on the source. The run START line names the fit switch (`audio fit=`), the run DONE line carries the fit counter (`fitted to audio`), and the per-file track line is emitted only under the fit switch and only at Verbose.

**T125:** The alignment time is credited against the transfer pacing, with a floor at zero, driven against the real limiter. An unbooked credit returns the jittered pause. A credit above the pause lands on exactly 0 and never negative (asserted at two rates, because one base value would make the bound look like an artefact). A partial credit pulls the pause under the ceiling that credit implies. The credit is spent once and not carried. Zero and negative bookings are discarded, asserted through the pause because a negative booking would ADD to it.

**T126:** The seeder's language-code counter reaches the statistics row and survives all four paths it must cross: row field, writer, reset, API, plus the GUI row that displays it.

**T127:** The loose-subtitle counter reaches the statistics row and the dry run does not rename.

**T129:** The loose subtitle name carries its slot as a two-digit number, always, and the number is what orders the track list.

**T130:** The slot tells the two kinds of downloaded file apart, and the two ranges are counted separately.

**T131:** The download repeats until a correction proves itself, capped at the QA retry limit.

**T132:** The QA retry limit bounds the fit and nothing else.

**T133:** The refusal's TEXT is pinned on the real builder with one synthetic fit per cause, so the four shapes cannot collapse back into one. The thin-gain case must carry `t = +1.71 < 2.0`, the score pair and delta, the segment offsets, `887/887 cues` and `largest 2.50 s`. `nothing to move` must name the cue count; `the correction would make it worse (untreated better)` must name both scores, and must NOT print the `t < 2.0` comparison, which was not the condition that refused it. `below floor` must name the floor it missed (0.7 s).

**T134:** The auto-sync has its own worker row and its own light, and the statistics count only alignments that happened.

**T135:** The auto-sync is a worker with a contract, subtitle in, status and output back, and the download run keeps the files and the counters.

**T136:** The configuration page carries its JavaScript exactly ONCE.

**T137:** the plugin database is SQLite through the host and the engine rides along in no ZIP.

**T138:** the plugin database runs in WAL, and every file-level copy of it is checkpointed.

**T139:** A version that meets a leftover document plugin database does NOT import it and does NOT delete it.

**The same harness then drives the three paths the operator reaches for once an import has landed: DATABASE REFRESH, RESET and RESTORE. The plugin database suite covers them against a SEEDED plugin database, and a seeded plugin database is not what an import leaves behind.**

Every section works on its OWN COPY of the imported file. The refresh prunes rows and the reset deletes them, so a shared directory would let one section's housekeeping decide whether the next has anything to assert, and a suite whose green depends on the order of its own sections proves nothing. The REFRESH half needs no Jellyfin host. The harness drives it through the same entry points the task calls (each tracker's dead-item prune, the oshash and loose subtitle sweeps), with a fixture the harness owns so both directions are provable. A DEAD item loses its search stamp, its retry budget and its burned candidate, while a LIVE item keeps all three **with its value**.

The file side keeps the verdict of a subtitle that exists and forgets the one whose file is gone. And the suite asserts the FAIL-SAFE rule from both sides: an unusable root (missing, and an empty list) prunes NOTHING even with a dead entry planted and waiting, because the dangerous outcome is not a missed prune but a false one on an unmounted volume. The RESET half drives all three scopes with a completed fixture, since a reset tested against a plugin database with nothing to clear proves nothing. `upload` clears every marked row and no embedded row, `download` removes every downloaded loose subtitle while an observed one survives AND clears the retired `file-retry:` rows (the only access to these orphans (F-M60)). And `all` runs the file-replacing sequence and must leave an empty but usable plugin database with no side file behind and a backup that opens ON ITS OWN with every row the plugin database held.

The RESTORE half mutates the plugin database first: two rows deleted, one planted, counters cleared, the three counters all set to 999. It then asserts VALUES, not presence, because a restore that keeps the old rows is the exact silent failure the pool caused. It also plants a foreign `-wal` beside the database and requires the restore to clear it. And it carries the negative control that gives the whole path its meaning. An OPEN context keeps reading its own generation across a file swap, which is why the plugin disposes and drops the pooled handles first: with those two calls withheld the plugin database still answers with the old generation.

**The order is asserted against the plugin's own source, not only against the harness.** The sections above drive the sequence as this file writes it, so they would stay green if the reset code changed its order. A separate check therefore reads the source and requires it: in `Restore`, the side files are cleared and the pooled handles dropped BEFORE the backup is copied over; in the `all` scope of `Reset`, the checkpoint precedes the backup and the backup precedes the delete. Two mistakes are invisible in behaviour and would otherwise pass: a backup taken without folding the journal looks valid and is missing the recent writes, and a restore that leaves the old `-wal` in place lets SQLite replay foreign pages over the restored file.

**Isolation is also proven, and the guard is tested where it is actually reached.** A check plants the old document plugin database BACK beside the populated SQLite file, the case a botched upgrade leaves behind, and the one the rename in the import path never exercises. It requires the plugin database's per-area counts to be untouched and the old file to still be in place. Because a check that cannot fail is not a check: the source file is located by walking up from the working directory and its absence is a FAILURE, not a skip. A fixed relative path silently pointed nowhere once and the section reported a skip that read like a pass: the measured lesson being that a suite's reachability check belongs to the suite.

**Planted and confirmed RED, one defect per assertion group:** the prune ignoring liveness (the LIVE item's stamp is lost). The oshash fail-safe removed (a dead entry disappears under an unusable root). The restore clearing the side files AFTER the copy, and not clearing them at all. The all-scope reset withholding the pooled-handle drop, and withholding the checkpoint before the backup. And the import's short-circuit removed, which re-imports over a populated plugin database. All confirmed RED, and the harness restores its own baseline to green afterwards. (F-M327)

**T140:** One worker row, one worker's own result, and the download tab in the cycle's order.

**T141:** One lit lamp, for the worker that is working.

**T142:** The IMDb/TMDb match is hard and has no switch.

**T143:** A spent allowance acts like the download switch.

**T144:** A worker row may not claim work the run did not do.

**T145:** The General tab carries everything a run needs: Target languages sits on the General tab, directly below the library selection and above the refetch interval, and is **absent** from the Download tab.

**T146:** The two daily-limit switches read the SAME sentence, and the upload one carries no "API".

**T147:** Every upload quality gate names its default.

**T148:** The Auto-Sync row is reachable while it runs, and closed by whoever opened it.

**T149:** Every number in an Auto-Sync log line is separated by a POINT, whatever the host's culture wants.

**T150:** The compaction refreshes the query statistics.

**T151:** Every SubDL call names its integration and carries the versioned agent.

**T152:** The upload reports the source quality of the subtitle.

**T153:** The filename fallback holds for real SubDL names. The plugin's own parser (reached by
reflection, since the parser is internal), plus source assertions for the wiring. The series route, the
strict title+year route, the confirmation of an id stated in the name, the refusal of a contradiction,
the refusal of an unusable title, the episode call in the resolver and the gate in front of the fold. The
fold checks skip themselves on a runtime without ICU instead of failing, because normalization is a
globalization feature.

**T154:** The arrival follow-up takes its directions from the follow-up **settings**, never from the cycle that happened to be running (F-M177, F-M1a). Asserted structurally on `ScribeEventDispatcher.RunFollowUpRoundsAsync`, because the defect is invisible in the log: the follow-up looked complete while one direction was simply absent.

The two follow-up switches must derive from the follow-up rounds of the download / the follow-up rounds of the upload and must name no cycle direction. Both legs must be guarded by their own flag, and each leg must run its own direction. Download must sit before upload (the F-M177 order), and both switches off must return before the scan.

**Mutation-verified, two plants:** the removed `dir != CycleDirection.DownloadOnly` term (RED by name in two checks) and a swap of the two legs (RED on the order check). (F-M177) **25 checks**, Suite `followup`.

**T155:** The upload filename carries the full content MD5, and both the dry run and the real upload take it from the same helper (F-M30). Asserted structurally on the upload pipeline, because a wrong name is invisible until somebody reads the file list at SubDL.

The neutral name must place `{contentHash}` in front of `{lang}` in BOTH branches, with `.srt` last. The episode branch must keep imdbId/season/episode. Both call sites must go through the helper: one must feed the early content hash (the hash of the bytes actually sent), the other `ContentHashRegistry.ComputeHash(cand.Srt)` (the candidate the dry run advertises). And no hashless inline name may survive outside the helper.

**Mutation-verified, three plants:** re-inlining the dry run's name (RED on three checks), dropping `{contentHash}` from the episode branch (RED on two), and substituting a random GUID for the content hash (RED on two). Such a per-upload id looks like a name fix and is exactly the fingerprint F-M29 forbids.

**T161:** Proves that one archive serves a whole download run. A second pass hits, the per-archive ceiling refuses oversized archives, the entry and byte ceilings evict the oldest, a re-plugin database replaces, an empty body is refused, `Reset` empties entries and counters, and the pipeline resets at both points.

**T162:** Proves the archive key and the disk cache. The entries of one pack share a key, an unusable URL has none, only ZIP bodies are stored. Retention expires and a hit restarts it, the ceiling drops the oldest first, and both switches read 0 as off.

**T163:** The season-pack suite asks the arithmetic and the documented upload shape without a network: the aired set drops the E0 entry IMDb reports, completeness is set equality on both sides, the pack hash is order-sensitive and changes with a corrected episode. The name carries no `.zip` because SubDL appends it, and the pack call sends the array of file ids with `is_full_season=true` and the episode range. **84 checks.**

**T164:** The season-pack suite asks the run plan without a library. A packable season is worked first and in episode order, the queued work outside it keeps its order. An empty plan leaves the order untouched. A season that is only partly queued is not the season that aired and is therefore not buffered, and the plan asks the same completeness rule as the season index.

**T165:** The language-correction suite asks the shipped gate without a library. A lying tag corrects to the detected language, a tag that holds corrects nothing, and a relative of the tag is not corrected. Text without a confident verdict corrects nothing, and the correction only runs behind the language checkbox. No mismatch reject is written any more, while rows from older runs stay readable. The corrected language reaches the candidate the run keeps and the retry path, and the GUI description says what is corrected and where it goes. **19 checks.**

**T178:** *(Stillgelegt am 20.12.2026 mit der Suite `storex`: der Betreiber will keine unnoetigen Funktionen, und die Suite lief seit dem 12.12. nicht mehr.)* the plugin database harness refuses a repository as working directory and a call without directory: it deletes every file in its directory, and a repository root was once emptied that way. **3 checks** (repo marker, missing argument, normal operation).

**T194:** One way to the bytes: fetch the whole archive, put it in the area, unpack the member from it; only the entry id as address; no single-file shape; an entry without identifier is skipped and named. **8 checks.**

**T195:** A season pack passes on to the remaining episodes of the same release: only the episodes from the run's queue, no name comparison against the pack name, no completeness check. Insertion directly behind the served episode, index loop instead of enumeration; and a follow-up candidate of the same episode does not delete the memo. **7 checks.**

**T196:** The run queues the library with "search for new and updated files": only on stored files, once per library, no full scan; the switch before the quality gates can turn it off. **8 checks in the run, 4 in the GUI.**

**T197:** The ranking of candidates follows price and reach: four levels, free before paid, season pack before single version at the same price, a pack without the episode stays out. The cache check goes via the entry id, and the ranking also applies to the follow-up and the HI variant. **6 checks.**

**T198:** A deferral of the seed run is a fire of the direction. It replaces a later fire of the same direction and does not push an earlier one back. It sits in the fire list from which the status line reads its moments, survives a restart with its cause. The status line names the fire's cause instead of the last run's line. No timer in memory carries the wait, and a fire that is being consumed right now names its cause even once its deadline has passed.

The same holds for the three maintenance fires (Database, OSHash, follow-up): they name their cause, a normal arming clears the old cause, and a short marker without a fire is not shown. **61 checks.**

**T199:** The dry run is asserted against the QUEUE, per direction, and the Auto-Sync row against its own start.

**T200:** The dry run is exempt from the DOWNLOAD brake and NOT from the search one. The probe asserts the two halves by INDENTATION: the guard sits one level above the download read and exactly level with the search read, which is precisely the claim.

**T201:** The HI pool is a ranked list, not a single grab. It is walked, a duplicate does not end it, a saved candidate does. The same walk serves the variant beside a saved main track, and it serves the fallback when the regular walk ends without a save. The fallback stands before the "not available" message and counts as saving the language.

Both calls hang on the HI switch, a saved file carries the marker in its name and `hi = true` in the plugin database, its SDH lines stay in place, and the walk orders by price and reach before the text score. **20 checks.**

**T203:** The tvsubtitles.net methods are checked against the pages the site really delivered: 24 language codes of the site (not ISO) including the pairs an ISO table gets wrong, comment line from TMDb and IMDb identifier, an additional text sits behind it.

Rejection is checked for show id 0, season 0/23, episode −1/101, unknown language code, unknown rip, missing identifiers, empty file and wrong extension. The field order is as in the form, **`author` does not occur**, `double`/`hi` only when set, the multipart body is byte-exact with file part and boundary, and a dry run sends nothing and still reports the body size.

A real run goes as `multipart/form-data` to `/add1.php` with `/add.html` as referer, with the creation fields in their order. Plus the parsers against the fixtures: series list, exact name beats "contains", seasons, 24 episode pages without duplicates, `2x24` from the heading, entries with flag language, file name from the JavaScript fragments, and the zip detection at the bytes.

**42 checks**, all in the suite `tvsubtitles`; the live probe against the site is explicitly **no** part of the checks.

**T204:** The seam carries four endpoints and the rest remains: two download and two upload endpoints, one per source. The catalogue yields only what is **switch on** and **included**; tvsubtitles stays out even with the switch on and is named as refused with the sentence of the configuration page.

The SubDL mapping of a candidate onto the neutral hit is complete and invents no rip, and the site's series resolution needs the name. The language bridge knows the site's vocabulary. The tvsubtitles search walks the real pages and finds exactly the wanted language; a missing episode and an unknown series deliver nothing, and the fetch delivers name and unchanged bytes.

The upload dry run builds the body and sends nothing. The season pack is refused with reason as a non-zip and without pack name, and the endpoint holds no pack switch of its own (F-M765); unknown language, missing name and unknown series likewise. The SubDL endpoint refuses season pack, missing IMDb identifier and non-UTF-8 bytes, and without session a readable rejection comes instead of an exception.

Counting happens in T205: the same suite carries both.

**T205:** Both directions are individually switchable and the switches have an effect. With the tvsubtitles switch on, the catalogue yields **both** endpoints of one direction; with download-only exactly the download endpoint, with upload-only exactly the upload endpoint, with SubDL upload alone exactly that one. With all switches on nothing is refused, with the source switch off it is named as `switched off`. The series resolution of the second source still delivers hits only with a name, and the dry run of the upload endpoint sends nothing. A namesake with a different first year leads to creation; if the site attaches it to an existing namesake, the result stays `NotAskable`. Plus the source-text binding: `DownloadPipeline` asks the second source exactly at the place where a language would otherwise be "not available", and fetches foreign candidates at their own endpoint. `UploadPipeline` calls the second source exactly when the switch is on and SubDL has not taken it, both checked as source-text binding, so that a later rebuild does not silently remove the rule. **38 checks**, all in the suite `endpoints`.

**T206:** The origin of a subtitle stands in the plugin database and keeps the sources apart: the plugin database value names the source and can be read back (also `null`/empty as "says nothing"). A **known** origin is refused for **both** sources (tightened: "origin subdl: never back to subdl, never to tvst") and the reason names it (`origin:subdl — downloaded there, never uploaded`). Unknown origin remains allowed everywhere, and the rejection names both sides. The download writes origin **and** the source's id, the upload reads the origin before the endpoint choice, and schema 10 including the `ALTER TABLE` step is present. **8 checks**, all in the suite `endpoints` (counted in T205 together with the cut).

**T207:** The four own identifiers stand in the plugin database and are filled correctly: all four fields are present, and schema 11 adds them in `sidecars` **and** `embeds`. The download writes the field of its source, the SubDL upload writes its id into its own field, and the second source's id travels in the result and lands in its field. The read-backer exists (`FindUploadedIdAsync`) including `SourceId` in the result. A **missing** id is replaced by an own one: `OwnUploadId` always delivers an `own:` prefix, is recognizable as an own identifier (`IsOwnUploadId`), is reproducible on the same input and differs on other content. In the run, only the field of the source that took it is set. **9 checks**, all in the suite `endpoints`.

**T208:** Re-up and cross-contamination are prevented per source: without uploads both sources may run. If tvsubtitles is served, only SubDL remains (and vice versa); if both are served, nothing runs and the reason names both. Cross-contamination is refused before the re-up question, switched-off switches yield `no-upload-source`, and the pipeline asks **twice** through the same gate and no longer uses the old "uploaded somewhere" inquiry at this place. **8 checks**, all in the suite `endpoints`.

**T209:** "Uploaded" stands per source in the plugin database: both timestamp fields are present, and schema 12 adds them in `sidecars` **and** `embeds`. The run sets only the timestamp of the source that took it, `IsUploadedTo` reads the timestamp first (identifier as fallback), and an empty value overwrites no timestamp. **4 checks**, all in the suite `endpoints`.

**T211:** Source-dependent pre-checks. The SubDL key hangs on the SubDL download, the login pair on the SubDL upload, the TMDb key stays mandatory. A cycle without a SubDL download does not read the SubDL counters, and an exhausted SubDL quota does not hold a cycle that still has tvst. **6 checks**, Suite `endpoints`.

**T212:** Provenance at every deposit: **every** `MarkDownloaded` call in the download passes `origin:` (counted, not estimated), and the closing line names `DownloadedWithoutSignificance`. **2 checks**, Suite `endpoints`.

**T214:** The upload walks the chain: both sources in the configured order, and no single target any more (`vonZweiter` is gone, both fields may be set). The chain asks each source's toggle immediately before its start, through **one** helper (skip instead of abort, with a log line), and the provenance gate still decides per source: a forbidden target is skipped with its reason, not the chain ended. **3 checks**, Suite `endpoints`.

**T215:** The dry run asks for no credentials and plays the chain through. `MissingCredentials()` names only the TMDb key for a SubDL upload without a login pair (nothing refused). The tvst branch has its own dry-run guard **before** every call: one line per source (`[SubDL]`/`[tvsubtitles] DRY-RUN would upload`), order as in the chain, toggle before the line, result "skipped", no sending. **2 checks**, Suite `endpoints`.

**T216:** Only the TMDb key is mandatory (if it is missing, the run blocks), a missing SubDL configuration on the other hand skips the source instead of blocking. Upload via the switch **and** `IsConfiguredForUpload` with a log line, download via `IsConfiguredForDownload` before search and fetch, and the dry run does not ask the configuration question. **2 checks**, Suite `endpoints`.

**T217:** The configuration page marks the three SubDL fields as "Required for SubDL only" and the TMDb key as "Required" (the only mandatory one), without new switches and without renaming existing field ids. **1 check**, Suite `gui-structure`.

**T218:** The TMDb block stands in the page **before** the SubDL account block (index comparison of both headings and their fields). The JS bindings for loading and saving still hang on the field IDs, not on the position: the swap changes only the order, no ID, no field, no switch. **1 check**, suite `gui-structure`.

**T219:** Rip mapping (WEB-DL → WEB), call via the mapping, hearing-impaired field, error text without a wrong parameter name. **4 checks**, Suite `endpoints`.

**T278:** The same mapping in `endpoints`: header **and** single-rower call `LanguageMapper.MapToSubdl` before they ask the plugin database, and an unknown identifier is compared raw. **1 check** in `endpoints` (236 → 237).

**T279:** The ISO plugin database in `endpoints`: `LanguageMapper.Canonical` exists, every language-keying registry method normalizes its input, and schema 16 migrates the plugin database and empties the access stamps. **2 checks** in `endpoints` (237 → 239).

**T280:** The settlement per track in `endpoints`: `OpenPositionsFor` asks `IsEmbedTerminalFor` per position (no second verdict space), `PositionSignatureOf` carries position, language and HI, and neither header nor single-rower knows a `SettlementFor`. **2 checks** in `endpoints` (239 → 241).

**T281:** The season inquiry in `endpoints`: `PacksInSeason` reads the pack rows of the season, the planner fetches them via `PacksOf` from the run cache instead of per pair from the plugin database. **1 check** in `endpoints` (241 → 242).

**T282:** The comment in `endpoints`: the ticket carries `EpisodeTitle`, the tvst endpoint passes it on as `commentExtra`, the chain fills it from the library and filters placeholders. **1 check** in `endpoints` (242 → 243).

**T283:** The order of the season inquiries in `endpoints`: the packed season is rejected **before** `SeasonEpisodeIndex.AiredAsync`. **1 check** in `endpoints` (243 → 244).

**T284:** The comment builder in `tvsubtitles` and `moviesubtitles`: three lines with official spelling, missing parts drop out. The movie knows no episode line: two checks in `tvsubtitles` replace the old comment checks (the suite stays at **98**), and the comment check in `moviesubtitles` now carries title and year.

**T285:** The collection cards in `endpoints`: both tables are read once per run, the individual questions have disappeared from the chain. **1 check** in `endpoints` (244 → 245).

**T391:** A remembered no closes the track of its source, and a fetched subtitle goes back to no source, in `dupskip`. **11 checks**: `IsEmbedTerminalFor` answers `true` for the refusing source and `false` for the other. A new text on the same track is asked again, and the sidecar position follows the same rule. `IsDownloadedFromAnySource` locks a download and its corrected sibling, leaves an own upload free, and the reserved slots stay excluded by name (F-M298, F-M728, F-M804).

**T403:** No document carries a credential, an address or an operator path (NF-10), in `spec-doc`. The check reads every Markdown file under `docs/` plus the README, and a credential value behind `api_key`/`token`/`password`/`secret`, a provider key shape, a hex string of 32+ characters, a foreign e-mail address, a private host address, an IBAN or an absolute operator path is a failure. A state word (`apiKey = set`) and a template (`{key}`) are not. **1 check** in `spec-doc` (8 → 9).

These entries carry no `F-M` reference: they are older than the tagging discipline. 33 of them are
bound to a suite in `scripts/tests/counts.json`, the rest are proven where they stand.

**T442:** A verdict tag that was two letters moves too (F-M794), in `endpoints`. **1 check**. `tt794|1|EN non-HI` becomes `tt794|1|ENG non-HI`, `tt794|1|DE HI` becomes `tt794|1|DEU HI`, `tt794|1|spa non-hi` becomes `tt794|1|SPA non-hi`, and the season-level verdict keeps its place without a language.

**T443:** The bridge comes from the official list, and nothing is guessed (F-M797, F-M798), in `endpoints`. **5 checks**. Fijian reaches `FJ` where the old guess said `FI` (Finnish). Both three-letter forms meet in the canon. An unknown code, a language without a two-letter form and `und` all answer with nothing. The four codes that name no language are named as such. And the counter tells an unknown code from a known one.

**T444:** Each source reads its own code in the file name (F-M799), in `endpoints`. **3 checks**. The same subtitle is named `…CS.srt` for SubDL and `…CZ.srt` for tvsubtitles.net, Greek/Chinese/Japanese differ the same way, a movie name carries no episode, and moviesubtitles.org writes `br` where SubDL writes `PT` and takes no European Portuguese.

**T445:** Ein bereits hochgeladener Einzel darf zusätzlich in den Pack (F-M585), in `endpoints`. **2 Prüfungen**. Beide Pack-Aufrufstellen fragen die Sperre mit `fuerPack: true`, und die Ausnahme deckt genau die beiden „liegt schon"-Gründe (`duplicate-self-echo`, `duplicate-content`) — alles andere bleibt gesperrt.

**T446:** Der Pack als geschlossenes Papier (F-M800), in `endpoints`. **3 Prüfungen**. Das Papier nennt die sieben Prüfungen ohne Extraktion und beide Schalter; der Spezifikationseintrag zeigt darauf und verengt die Herkunft nicht mehr auf eine Quelle; `IsDownloadedFromAnySource` steht an der einen Stelle, und kein Aufrufort benutzt den alten Namen.

**T447:** Die vier Wege als je ein geschlossenes Papier (F-M801), in `endpoints`. **2 Prüfungen**. Jedes der vier Papiere existiert, hält die Bauform (Inhaltsverzeichnis, „What the log says", „never does") und ist im README verlinkt; der Spezifikationseintrag nennt alle vier.
**T448:** Der Spracherkenner gibt die Hausform (F-M802), in `langcorrect`. **6 Prüfungen**. `DetectLanguage` liefert für deutschen Text `DEU` und für englischen `ENG`, also dreistellig wie der Bestand. `IsFamilyMatch("DEU","DE")` ist wahr, weil die Form vor dem Vergleich übersetzt wird. `IsFamilyMatch("MSA","IND")` bleibt wahr. `CorrectedLanguage("SWE", deutscher Text)` gibt `DEU`, also die Hausform statt `DE`; `CorrectedLanguage("DEU", deutscher Text)` gibt `null` — der Fehlschlag, der jeden Pack verweigerte, ist damit zu; und `CorrectedLanguage("POR", portugiesischer Text)` gibt `null`.
**T449:** Jede Route der Plugin-API verlangt eine Anmeldung (F-M805), in `endpoints`. **15 Prüfungen**. Keine der sieben Controller-Dateien enthält noch `[AllowAnonymous]`, und in jeder Datei trägt jede Aktion ein `Authorize`-Attribut. Einzeln geprüft: Diagnostics, Status, Stats, WorkerRuns, PostprocessStatus, List und Quota verlangen einen angemeldeten Nutzer; Stop, Resume, StatsReset, PostprocessUploads, CountMySubtitles, AdoptUploads und die drei schreibenden Aktionen in `ScribeReset` verlangen `RequiresElevation`. Die Quellen-Schreibroute `POST Plugins/SubdlSync/Sources/{key}` hängt als Klassenregel an `RequiresElevation` und nicht mehr an der IP-Policy. Zuletzt: keine Datei benutzt `LocalAccessOrRequiresElevation` — hinter einem Reverse-Proxy wäre die IP-Prüfung wirkungslos (live gemessen: `GET Plugins/SubdlSync/Sources` antwortete vor dem Fix 200 ohne Key).
**T450:** Die Herkunft wird mitvererbt (F-M806), in `endpoints`. **6 Prüfungen**. Die Vererbung wird im Pfad der losen Seitenwagen gefragt und ist genau einmal definiert; sie steht NACH der Inhaltsfrage aus F-M804 und nie an ihrer Stelle; ihr Anker ist der reservierte Block (`IsOriginalSidecar`), verglichen in Sprache und Variante. Die Marke wird für den EIGENEN Hash der Kopie geschrieben (`MarkDownloaded(looseHash, …)`, `path: loosePath`); die Herkunft selbst kommt vom behaltenen Original (`GetOrigin(keptHash)`, `origin`/`originId`); und eine beerbte Datei wird übersprungen und im Log benannt.
**T451:** Jede Anfrage der Einstellungsseite trägt das Sitzungstoken (F-M807), in `gui-structure`. **3 Prüfungen**. Die Seite hat genau einen Helfer, der den Kopf baut und dabei `ApiClient.accessToken()` liest; kein `fetch()` schickt einen blanken `Accept`-Kopf; und der Helfer wird an jeder Stelle benutzt, die eine Plugin-Route ruft.

**T452:** Der Abruf nimmt den Griff, nicht die Adresse (F-M808), in `sources`. **10 Prüfungen**. Der Kandidat trägt seinen Griff als eigenes Feld, und Staffel und Folge sind beim Einbau nicht verloren gegangen. Der Kandidat der Hauptsuche bekommt den Griff der Quelle; der Nebenquellen-, der Zusatzquellen- und der Behälter-Abruf nehmen ihn und lassen die Adresse nur als Rückfall stehen; die Hauptsuche kleidet nur noch ohne Griff in die Altform `n:`. Keine Abrufstelle gibt eine Adresse ungeprüft als Griff aus. OpenSubtitles legt seine Satz-Kennung nicht mehr ins Adressfeld, sondern verweist auf die Seite des Eintrags.

**T453:** Die Bildraten-Umrechnung ist eine Fähigkeit (F-M809), in `sources`. **8 Prüfungen**. `CanConvertFramerate` steht im Vertrag, `InFps`/`OutFps` im Abrufauftrag, und OpenSubtitles.com erklärt die Fähigkeit. Der Client schickt `in_fps` und `out_fps` und lässt beide weg, wenn eine Rate fehlt. Die Vorprüfung entscheidet über die Fähigkeit und nicht über den Quellennamen, schreibt `FPS convert` ins Protokoll, und BEIDE Kandidaten-Abrufe geben die Raten mit; die Engine reicht sie an den Client durch.

**T454:** Die Balken je Quelle tragen den Tarif, den die Quelle selbst nennt (F-M811), in `sources`. **10 Prüfungen**. Der Kontingent-Vertrag trägt `Plan`, die Quelle nennt ihren Anzeigenamen selbst (`ISourceStatus.Name`), subdl.com füllt den Tarif aus `plan.name`, opensubtitles.com aus `level`, der Endpunkt fragt `quelle.QuotaAsync(richtung, ct)` und setzt `name = quelle.Name`, jede Zeile nennt ihren Zähler (`downloads`/`requests`), im Endpunkt steht keine Verzweigung über einen Quellenschlüssel. Die Oberfläche zeichnet je Quelle eine Überschrift „… — plan: …" samt Balken nach `direction`.

**T455:** Zwei Grenzen, zwei Stellen: der API-Takt gilt je echtem Aufruf je Host (F-M812/F-M1198), in `sources`. **16 Prüfungen**. `ScribeApiClient.NewHttpClient` hängt `ApiSearchCacheHandler` aussen und `PacingHandler` innen in jede Kette. `ExternalApiPacer` merkt das Ende jedes Aufrufs je Host in einem `ConcurrentDictionary<string, DateTime>`; `WaitForApiSlotAsync(key)` und `MarkCallEnd(key)` nehmen den Host-Schluessel entgegen; `PacingHandler` wartet vor `base.SendAsync` und setzt die Marke danach, auch bei einer Absage. Der Takt ist die dokumentierte halbe Sekunde aus `MinCallPauseSec`, kennt kein `tmdbSlot`-Flag mehr und kein Kontingent/Abruf/Abgabe, das Tageskontingent bremst ueber `WaitOutDailyLimitAsync` den Abruf, der Lauf drosselt nicht selbst und setzt den Takt nicht fuer die Engine-Schleife aus. Die Engines bekommen ihre Kette aus dieser einen Stelle.

**T456:** Beide Grenzen gelten je Quelle für alle ihre Endpunkte (F-M813), in `sources`. **10 Prüfungen**. `WaitOutDailyLimitAsync` nimmt in Abruf und Abgabe den Schlüssel der Quelle entgegen und fragt genau diese (`QuotaAsync(quelle, …)`), der Abruf reicht die Herkunft des Kandidaten (`Provenance.Name(cand.Provider)`), Suche und Abgabe die Hauptsuchquelle mit, im Code der Pipelines steht keine schlüssellose Kontingentfrage mehr (Kommentarzeilen ausgenommen). Das Protokoll nennt die Zahlen der gefragten Quelle statt `_api.Quota`.

**T457:** Debug-Kanal von opensubtitles.com (F-M814), in `sources`. **11 Prüfungen**. Der Client führt `DebugTrace` und schreibt Anmeldung, den einen Weg aller übrigen Anfragen und den Dateiabruf (mit Bytes) durch `SiteTrace`; `SourceEngineContext` trägt den Kanal, die Engine hängt ihn an ihren Client, beide Abläufe reichen `OnApiTrace` hinein. Und `SiteTrace.Short` schneidet die Abfrage vor dem Auswerten und lässt Dateiadressen stehen, damit weder Schlüssel noch Suchwort in eine Protokolldatei geraten.

**T458:** Die Abgabe-Antwort von opensubtitles.com wird gelesen, nicht nur gezählt (F-M815), in `sources`. **5 Prüfungen**. `OsEngine.Translate` führt `uploads_not_enabled` als Absage mit dem Satz der Quelle (`Rejected`, nicht `Failed`), jeder andere 401/403 bleibt ein Fehlschlag, 409 „already in database" bleibt ein Ja, und 406/429 bleiben „beschäftigt".

**T459:** Die Abgabe-Erlaubnis wird erfragt und in der Ampel genannt (F-M816), in `sources`. **9 Prüfungen**. Die Sonde schickt einen leeren Auftrag (kein `subcontent`, kein `moviehash` — sie kann nichts speichern), liest `uploads_not_enabled` als „nicht erlaubt" und jede Feld-Absage als „erlaubt". `OsStatus` hängt den Satz an die Ampel, merkt ihn eine Stunde, fragt nur bei eingeschalteter Abgabe-Richtung dieser Quelle, braucht keine Anmeldung (die Erlaubnis hängt am Schlüssel, nicht am Konto), und der Status-Client hängt am selben Trace-Kanal wie die Engine. Der Satz lautet genau „API key not allowed for upload" und steht als Zusatz an der Ampel („reachable · API key not allowed for upload"); die Ampel wiederholt die Zahlen des Balkens nicht, und der Balken trägt keine Notiz.

**T460:** Das Recovery-Feuer hängt am Reset der gefragten Quelle (F-M817), in `sources`. **6 Prüfungen**. `WaitOutDailyLimitAsync` nimmt zuerst `kontingent.ResetAtUtc` (opensubtitles.com nennt `reset_time_utc`), dann die SubDL-Kopfzeile, dann den Notanker; das Feuer wird mit genau diesem Reset gestellt, der Jitter bleibt beim Koordinator, und das Protokoll nennt Quelle und Reset.

**T461:** Der Schlüssel allein trägt die Erreichbarkeit, das Konto die Zahlen (F-M818), in `sources`. **5 Prüfungen**. Die Erreichbarkeit wird über `/infos/formats` gefragt (nicht über das Konto, das ohne Merkzeichen 401 antwortet); ohne Konto meldet die Ampel „reachable · no account", es gibt keine Kontingent-Zeile sondern die Auskunft „no account: nothing to count", und „Konto" heißt Benutzer **und** Kennwort.

**T462:** Geheimfelder löschen (F-M819), in `sources`. **4 Prüfungen** plus die umgestellte Prüfung aus F-M683. `null` heißt „ich sage nichts dazu" (Wert bleibt), der ausdrücklich leere Text löscht den Eintrag und steht in `written`, die alte Regel (leer = unverändert) ist fort.


**T463:** Zwei Ampel-Zeilen für opensubtitles.com (F-M820), in `sources`. **6 Prüfungen**. Eigene Schlüssel `os` und `osLogin`, Etiketten „OpenSubtitles.com API" und „OpenSubtitles.com Login". Die API-Zeile fragt die Erreichbarkeit (kleine Auskunft), nicht das Konto. Ohne Zugangsdaten ist die Login-Zeile **gelb** und sagt „not configured — API key and login required" (F-M1159 nahm die kostenlosen fünf Abrufe heraus); mit Konto sagt sie „OK". Die Seite zeichnet die zweite Zeile und liest den Schlüssel `OsLogin`.

**T464:** Der 406 geht ins Recovery-Feuer (F-M821), in `sources`. **5 Prüfungen**. `reset_time_utc` an der Wurzel ist eine Zeichenkette (vorher als Objekt erwartet und verworfen); die Klartext-Form („renewed in … (… UTC)") wird gelesen; `WaitOutDailyLimitAsync` nimmt die Frist der Antwort zuerst; beide Abrufstellen (Haupt- und Nebenquelle) delegieren über `DelegateSourceRateLimitAsync`; das Protokoll sagt es.

**T465:** Der spätere Termin gewinnt (F-M822), in `sources`. **5 Prüfungen**, drei davon rechnen mit `LaterFire`: subdl 01:00 gegen os 00:30 bleibt 01:00; os 00:30 zuerst und subdl 01:00 danach verschiebt auf 01:00; ohne gestellten Termin gilt der neue. Dazu: der Koordinator nimmt `LaterFire(existing, fireAt)` und nennt es im Protokoll, und die alte „first-wins"-Regel ist fort.

**T466:** Die zwei Hilfetexte von opensubtitles.com (F-M823), in `sources`. **2 Prüfungen**: der Schlüssel-Hilfetext lautet `Key from your opensubtitles.com account page.`, der Kontoname-Hilfetext `Login of the opensubtitles.com account.` — ohne „Free", ohne „raises the daily downloads".

**T467:** opensubtitles.com schreibt ihre Upload-Marke (F-M824), in `sources`. **5 Prüfungen**: `MarkEmbed` nimmt `osUploadId`/`osUploadedAt` und schreibt sie an die Spur; der Seitenwagen-Weg schreibt sie an die Seitenwagen-Position; `MarkColumns` liefert vier Schalter aus dem Sitz der Quelle; beide Schreiber des Laufs reichen sie durch; „hat irgendeine Quelle das Paar" zählt opensubtitles.com mit.

**T468:** TMDb-Rückfall im Serienweg (F-M825), in `sources`. **3 Prüfungen**: ohne IMDb-Kennung fragt der Serienweg `tmdb_id` der Serie (vor dem Namen); der zweite Schritt (Eltern-Kennung) läuft auch aus dem TMDb-Weg; ein Eintrag mit anderer Staffel/Folge fällt heraus.

**T469:** Der Datei-Hash im Serienweg (F-M826), in `sources`. **2 Prüfungen**: der Serienweg fragt `moviehash`; und die Leiter steht in der Reihenfolge Hash → IMDb → TMDb → Name.

**T470:** Die Abruf-Marke von opensubtitles.com (F-M827), in `sources`. **5 Prüfungen** mit echten Aufrufen von `SourceStore.SourceNameOf`: `os` bleibt `os`; `opensubtitles` gehört zu opensubtitles.com; die drei Altquellen bleiben, was sie sind; die alten Textformen (`tvsubtitles.net`, `moviesubtitles.org`) werden weiter erkannt; der Abruf schreibt die Kennung in das eigene Feld der Quelle.

**T471:** Die Login-Ampel cacht nicht (F-M828), in `sources`. **4 Prüfungen**: opensubtitles.com ruft `AccountAsync(ct, freshSignIn: true)`; der Weg ohne Cache ist `SignInAsync(force: …)` selbst; subdl.com fragt ohnehin bei jeder Prüfung an; keine Stelle der Ampel nimmt die gemerkte Sitzung.

**T472:** Wer nicht antwortet, ist kein Urteil (F-M829), in `endpoints`. **4 Prüfungen**: die Quellenlage des Stempels steht als späte Spalte `LastSearchSources` an `file` — im Modell, in der DDL und im additiven Nachzug für Altdateien. `IsDue` vergleicht sie mit der Lage von heute und macht das Item bei Abweichung fällig; `MarkSearched` schreibt sie. Eine Quelle ohne Antwort fällt über `MerkeQuelleTot` für den Rest des Laufs aus der Kette — im Suchweg wie im Kontingent-Fall des Abholwegs, der dafür den Quellenschlüssel übergibt. Gestempelt wird, für Takt wie Leer-Merker, nur bei Antwort von jeder geplanten Quelle; eine übersprungene Quelle zählt als Nicht-Antwort.

**T473:** Die Fenster der Sonderlocke subsource.net (F-M830, F-M835), in `sources`. **4 Prüfungen** mit echten Aufrufen von `SubsourceBackoff`: Minutenfenster +0,1–0,25 s; Stundenfenster +30–90 s; Tagesfenster +30–300 min. Ein unbekanntes Fenster gilt als Tagesfenster; das Fenster kommt aus `x-ratelimit-window` (fehlt es, gilt der Tag); die Sonderlocke steht in ihrer eigenen Datei bei subsource.net.

**T474:** Die zwei Packs-Schalter subsource.net (F-M831), in `sources`. **5 Prüfungen** an der eigenen Datei und an einer Suche gegen die Seite im Kleinen: `Packs` ist ein Badge mit Vorgabe an, `Prefer season pack` steht als Zeile darunter, mit Hilfetext und **ohne** Sichtbarkeits-Bedingung (F-M901: die alte Bedingung war nie erfüllt, die Zeile blieb unsichtbar). Die Vorliebe gilt nur, wenn BEIDE Schalter an sind. Mit Vorliebe liefert die Suche den Behälter (`p:…`) UND die Einzelfolge (`s:…`); ohne Vorliebe bleibt der Behälter draußen und nur die Einzelfolge kommt an — bei derselben Seitensuche, denn abgeschaltet wird am Angebot, nicht am Netz.

**T475:** Wie ein gespeicherter Fund zählt (F-M832), in `seasonpack`. **3 Prüfungen**: ein Behälter ist einer, wenn die Engine es sagt (`FullSeason`) ODER die Quelle zwei Mitglieder nennt — der gemessene subsource-Behälter meldet `files: null` und ist trotzdem einer. Die Signifikanz wird VOR dem Behälter-Zweig geprüft, damit jeder gespeicherte Fund in genau einem Topf landet; und der Pack-Zähler bekommt die Signifikanz nicht mehr durchgereicht.

**T486:** Der Verbindungsblock bekommt Luft (F-M843), in `gui-structure`. **4 Prüfungen**: Ampel-Zeilen mit 0,35em und Haarlinie je Quelle, Balken 12 px auf hellerer Bahn, Zahl ohne Transparenz in `tabular-nums`.

**T476:** Sitz und Hilfetext subsource.net (F-M833), in `sources`. **2 Prüfungen**: die Sitzreihe führt subsource an dritter Stelle (hinter SubDL und tvsubtitles, vor moviesubtitles und opensubtitles); der Hilfetext des Schlüsselfelds ist der Satz der SubDL-Karte mit der Adresse dieser Seite und dem Link auf die Seite selbst.

**T477:** Die Beschriftungen subsource.net (F-M834), in `sources`. **3 Prüfungen**: der Reiter von opensubtitles.com ist ausgeschrieben (`opensubtitles`), der Reiter von subsource.net bleibt kurz (`subsource`, ohne `.net`), und die Karte von subsource.net trägt den vollen Namen `subsource.net`.

**T478:** Die neu gefasste Sonderlocke subsource.net (F-M835), in `sources`. **4 Prüfungen**: nur das Minutenfenster wird ausgesessen, Stunde und Tag nicht; die Quelle führt ein lesbares Kontingent (`CanQuota`); der Client liest beide großen Töpfe (`x-ratelimit-remaining-hour/-day`) in einem eigenen Aufruf.

**T479:** Die Standardreihenfolge der Quellen (F-M836), in `sources`. **1 Prüfung**: die Sitzreihe lautet `subsource, subdl, tvsubtitles, moviesubtitles, os`.

**T480:** Katalog und Anleitung nennen subsource.net (F-M837), in `sources`. **2 Prüfungen**: `manifest.json` nennt `subsource.net`, und die `README.md` führt den Schlüssel als eigenen Schritt mit dem Hilfetext der Karte.

**T481:** Die Abruf-Marke subsource.net (F-M838), in `sources`. **3 Prüfungen** (die Marke selbst wurde am 30.11.2026 in `sub-scribe.sqlite` gemessen — vier `reference`-Zeilen für `subsource`, erneuert um 17:08:56 UTC): beide Zweige schreiben die Marke, `MarkSidecar`/`MarkEmbed` nehmen `ssDownloadId` an, und der Ablauf reicht die Kennung an allen vier Marken-Stellen durch.

**T482:** Die Kontingent-Balken (F-M839), in `sources`. **7 Prüfungen**: Rest und Grenze kommen aus demselben Topf (Abruf = Tag, Suche = Stunde), die Grenzen der großen Töpfe werden gelesen, nur eine Quelle ohne Kontingent verliert ihre Zeile, der Vertrag trägt `KeepsQuota`. Die Seite zeichnet ohne Grenze den Grund als Text; die Zeilen subsource.net heißen nach dem Fenster.

**T483:** Keine erfundene Frist bei subsource.net (F-M840), in `sources`. **2 Prüfungen**: die Auskunft behauptet keine Frist für Tag oder Stunde, und das Stunden-Feuer rechnet eine volle Stunde plus 2 bis 5 Minuten.

**T484:** Die Ampel-Zeilen stehen in Sitzreihenfolge (F-M841), in `sources`. **1 Prüfung**: `SubsourceStatus` steht vor `SubdlLoginStatus` vor `TvstStatus` vor `OsStatus`.

**T485:** Die Drosseln erreichen auch subsource.net und opensubtitles.com (F-M842), in `sources`. **4 Prüfungen**: die Client-Fabrik hängt die API-Pause an jede Kette, beide Engines rufen über den Kontext-Client ab, der Übertragungs-Takt steht in Abruf und Abgabe, und der Slot im Abruf sitzt im quellenneutralen Weg. Gemessen: 86 → 594 ms (subsource.net), 43 → 546 ms (opensubtitles.com) bei `MinCallPauseSec` 0,5.

**T487:** Erschöpftes Kontingent ist ein Skip und subsource-Packs liegen in der Ablage (F-M844, F-M845), in `sources`. **7 Prüfungen**: Zählung im vorhandenen Skip-Topf ohne eigenen Zähler, eigene Zeile, kein Urteil und kein Reject im Skip-Zweig, Vertrag und Ergebnis kennen `QuotaSpent`/`Skipped`, subsource.net liest und schreibt die Ablage, abgelegt wird nur ein ZIP, und die Antwort nennt `ServedFromCache`.

**T488:** Balken wirklich groß und keine Regel doppelt (F-M846), in `gui-structure`. **5 Prüfungen**: 14 px auf hellerer Bahn mit runder Kante, Zahl in tabular-nums ohne Transparenz, kein Selektor zweimal im Blatt, die Reset-Zeile ist eine Klasse, und die Zeile trägt ihre Luft.

**T489:** Keine Suche ohne Abrufkontingent (F-M847), in `sources`. **4 Prüfungen**: die Kontingent-Frage steht vor der Suche der Zusatzquelle, gefragt wird das Abruf-Kontingent einmal je Lauf, eine erschöpfte Quelle fällt mit eigener Zeile aus der Kette, und es gibt keine quellenspezifische Ausnahme (die Sonderlocke liegt in der Auskunft der Quelle). und der Skip-Zweig greift für JEDEN Weg ohne Abruf (`NoRequest`, F-M848).

**T490:** Die Ablage hängt an der Pack-Fähigkeit (F-M849), in `sources`. **5 Prüfungen**: jede Engine mit `CanOfferSeasonPacks = true` benutzt die gemeinsame Ablage (eigene oder über `OwnsArchiveFetch`), die Zahl der pack-fähigen Quellen ist gezählt, keine davon steht ohne Ablage da, und die Ablage meldet Treffer wie Ablage im normalen Log.

**T491:** Die Reiterlaute und der Schnitt zwischen Essential und Status (F-M850), in `gui-structure`. **5 Prüfungen**: die Folge `Essential, Status, Download, Upload, Expert`; Essential trägt die Einstellungen bis einschließlich `Media files` und kein `Connections`; Status trägt `Connections`, `Workers` und `Statistics`; Essential ist rot und Status nicht; die Seite öffnet auf Essential.

**T492:** Drei Hauptüberschriften im Status-Reiter, keine Trenner, einzeilige Ampeln (F-M851), in `gui-structure`. **5 Prüfungen**: `Quota` über den Balken und `Connections` über den Ampeln, `Library directories` als eigene Überschrift außerhalb des Ampelblocks, die Haarlinien sind weg, die Zeile bricht nicht um (Auslassungspunkte), und die Beschriftung behält Adresse und „ API" (sie schrumpft nicht).

**T493:** Kein Speichern auf dem Status-Reiter, Auffrischknopf ganz unten (F-M852), in `gui-structure`. **2 Prüfungen**: die Speichern-Zeile verschwindet bei `status` und kommt sonst zurück; der Auffrischknopf steht unter der Statistik.

**T494:** Keine Systemmeldung steht in voller Länge in der Ampel (F-M851), in `sources`. **4 Prüfungen**: die Meldung der Engine geht durch die Kurzform, die einer Ausnahme ebenso, TLS- und Zeitfehler haben je ein Wort, und kein Weg schreibt die volle Systemmeldung in die Ampel.

**T625:** Der Speicherbericht ist ein Schalter, Default off (F-M1044), in `endpoints`. **2 Prüfungen**: `MemoryReportEnabled` steht mit `= false` in der Konfiguration, aus heisst 404 und kein `Memory`-Block.

**T626:** Derselbe Schalter in der Oberfläche (F-M1044), in `gui-structure`. **3 Prüfungen**: die Checkbox sitzt im Expert-Reiter unter General, wird geladen und gespeichert, und die Beschreibung nennt `Default: off.`

**T624:** Am Laufende fallen Tracker und Zeilenlisten; `/Memory` liest keine Tabelle (F-M1043), in `endpoints`. **2 Prüfungen**: `ReleaseTracker` leert den ChangeTracker und ruft `ForgetCache` für die Areas auf, und der leichte Endpunkt existiert und benutzt die gemeinsame Messung, ohne Tabellen zu materialisieren.

**T623:** Das Ende einer beim Start geschlossenen Zeile steht sofort in der Datei (F-M1042), in `endpoints`. **1 Prüfung**: `CloseOpenRunsOnStartup` ruft vor dem Rücksprung `SaveNow` — ohne ihn bleibt das Ende im Kontext stehen und der nächste Start findet dieselbe Leiche.

**T622:** Ein lahmes Quellenlicht färbt nicht die ganze Ampel rot (F-M1041), in `sources`. **2 Prüfungen**: die Quellen werden parallel gefragt (`Task.WhenAll`, kein sequentielles `foreach`), und jede hat ihr eigenes Zeitlimit, während nur ein echter Abbruch des Aufrufers weiterfliegt.

**T495:** Die Gliederung des Essential-Reiters (F-M853), in `gui-structure`. **4 Prüfungen**: `Endpoints` ist als Überschrift weg, `Endpoint order` ist eine Hauptüberschrift über ihrem Block, `Endpoint configuration (Recommended)` steht über der Reiterleiste, und die TMDb-Überschrift lautet `TMDb Configuration (required)`.

**T496:** Zeilenabstand der Ampeln, Reiteraufteilung und Luft vor Hauptüberschriften (F-M854, F-M855), in `gui-structure`. **3 Prüfungen**: Ampel-, Verzeichnis- und Worker-Zeilen teilen einen Takt (kein eigener Rand, `row-gap: 4px`), `Essential` steht über die volle Breite und die vier übrigen teilen die Zeile darunter, und jede Hauptüberschrift bekommt mehr Luft nach oben (die erste bleibt nah).

**T497:** Tausch der beiden Blöcke, gemeinsame Reiterkanten und zentrierte Essential-Beschriftung (F-M856), in `gui-structure`. **2 Prüfungen**: `Endpoint configuration` steht mit Karten vor `Endpoint order`, und die Reiterleiste ist ein Raster mit vier Spalten, in dem Essential alle vier spannt und zentriert ist.

**T498:** Fettschrift auf fünf Regeln reduziert (F-M857), in `gui-structure`. **3 Prüfungen**: genau fünf Regeln mit `font-weight` (Ergebnis, Summe, Kartenname, Pflicht, Prioritäts-Zähler), Beschriftungen/Ergebnisfarben/Fließtext ohne Fett, und kein Deklarationsblock ohne Selektor im eingebetteten CSS.

**T499:** Laufknöpfe als Kopfzeile, Balken-Rahmen je Quelle und kleine TMDb-Schreibweise (F-M858, F-M859), in `gui-structure`. **4 Prüfungen**: die drei Knöpfe stehen in einer Kopfzeile außerhalb der Reiter, keiner liegt mehr in einem Reiter, die TMDb-Überschrift schreibt `configuration` klein, und jeder Quellenblock der Balken trägt einen Rahmen.

**T500:** Der Setup-Block und die entlastete Quellkarte (F-M860), in `gui-structure`. **3 Prüfungen**: eine `Setup (required)`-Überschrift mit genau einer Pflichtmarke und den drei `h4`-Feldern, eine gemeinsame Erklärzeile statt zweier, und keine Karte trägt mehr ein Namenselement (Name und Schlüssel hängen am `title`).

**T501:** Die Reihenfolge liest die gespeicherte Liste (F-M861), in `gui-structure`. **4 Prüfungen**: das Konfigurationsobjekt trägt die geladene Konfiguration, die Liste wird nicht vor der Konfiguration gezeichnet (Warteschlange + Freigabe an beiden Wegen), die Vorbelegung wird erst nach Feld und Konfiguration gelesen, und ein Pfeilklick markiert die Folge als die des Betreibers.

**T502:** Wert-sichtbares Einstellungs-Protokoll (F-M862), in `sources`. **3 Prüfungen**: die Liste der wertsichtbaren Einstellungen existiert, `SourceOrderList` steht darin und wird mit Wert angezeigt, und die Anzeige bekommt den Eigenschaftsnamen.

**T503:** Die Laufknöpfe als Drei-Spalten-Raster an den Reiterkanten (F-M863), in `gui-structure`. **3 Prüfungen**: Raster mit drei gleichen Spalten und 6 px Abstand, jeder Knopf füllt seine Spalte, und die Kopfzeile steht mit denselben Außenkanten über der Reiterleiste.

**T504:** Die Knopfreihe schließt mit den Reitern ab (F-M864), in `gui-structure`. **2 Prüfungen**: die Kopfzeilenknöpfe setzen `margin: 0`, und das Raster gibt jedem Knopf die volle Spaltenbreite (kein Rand außerhalb der Spalte).

**T505:** Der Zeitstempel steht unter dem Auffrischknopf (F-M865), in `gui-structure`. **1 Prüfung**, zusammen mit der bestehenden Prüfung auf genau ein Element: der Stempel liegt hinter dem Knopf.

**T506:** Null Treffer sind eine Antwort, keine Störung (F-M866), in `sources`. **13 Prüfungen**: jede der fünf Engines meldet den Status ihres Weges und keine bleibt ohne Auskunft, `no answer` steht nur für Status 0, die Hauptsuche schreibt Status und Trefferzahl in die Verdichtungszeile, und alle drei Suchwege setzen den Status am Suchbeginn zurück.

**T507:** Die Kontingent-Balken stehen in der Anzeigereihenfolge (F-M867), in `endpoints`. **3 Prüfungen**: mit gespeicherter Liste und ohne stehen `subsource`, `subdl`, `os` voran, und der Kontingent-Endpunkt ordnet seine Zeilen nach dieser Reihenfolge statt nach der Selbstauskunft.

**T508:** Die Zeile von Auto-Sync gehört dem Aufruf, und ein Stopp ist kein „deferred" (F-M340, F-M870), in `gui-structure`. **7 Prüfungen**: die Zeile wird im Aufruf der Messung geöffnet und wieder geschlossen (auch bei Abbruch), der Laufrand öffnet sie nicht mehr, das Urteil der Runde steht weiter im Abschluss, der Stopp schlägt ein erschöpftes Kontingent. Erkannt wird er am Marker.

**T509:** Drei Fälle, drei Reaktionen (F-M871), in `sources`. **6 Prüfungen**: ein Server-Fehler kostet einen von drei Streichen und erst der dritte nimmt die Quelle aus dem Lauf, eine stumme Quelle fällt sofort heraus, mst merkt seine letzte Antwort, und die Statuszeile trägt sie neben der Erreichbarkeit. Seit **F-M927** gilt die Leiter auch für stumme Quellen — die Messung dazu steht in T558.

**T510:** Gezählt wird vor dem Status (F-M872), in `sources`. **6 Prüfungen**: kein Statusfilter vor dem Lesen der Töpfe. Nur eine Antwort ohne Topf gilt als unlesbar und behält ihre Zeile. Rest und Grenze beider großer Töpfe werden unabhängig vom Statuscode gelesen, eine leere Stunde nimmt die Quelle aus dem Lauf (ohne Feuer), der Balken folgt `KeepsQuota`. Zahl und Grenze kommen in jedem Urteil aus dem Topf der angefragten Richtung.

**T511:** Die Leiter läuft auch für die Varianten (F-M873), in `sources`. **6 Prüfungen**: die Leiter fragt je Quelle fehlende Sprachen und fehlende Varianten, der Varianten-Durchgang folgt dem HI-Schalter, die Zusatzquelle fragt dabei ihren HI-Pool (`hi=1`), was er liefert, landet im Varianten-Korb der Quelle, die Kennzeichnung wird bis zum Aufruf durchgereicht. Eine Zusatzquelle wird auch dann gefragt, wenn nur die Variante fehlt.

**T512:** *(überholt durch T536)* Jedes Tageslimit bekommt die Zugabe von 30 bis 300 Minuten (F-M874), in `sources`. *(F-M902: 30..240 min, gewürfelt erst nach der Abstimmung; die Prüfung liest `ScheduleQuotaRecoveryFire`, die Politik misst T536.)* **3 Prüfungen**: ein erschöpftes Abruf-Kontingent setzt sein Feuer über den Jitter-Weg, nur subsource bleibt außen vor (ihre Frist trägt die Zugabe schon). Die Zugabe selbst ist 30 bis 300 Minuten, frisch gewürfelt je Feuer.

**T513:** Der Tages-Termin von subsource kommt aus ihrer eigenen Auskunft (F-M875), in `sources`. **5 Prüfungen**: die Zugabe wird einmal je Installation gewürfelt, die Frist ist die Selbstauskunft der Quelle (Mitternacht nur Notanker), die 30–300 Minuten kommen obendrauf, die falsche Annahme „kein Tages-Termin" ist verschwunden. Bei leerem Tag bleibt die Stundenzeile verfügbar und ohne Feuer.

**T514:** Die Bannerzeile der Sammelseiten wird vor den Toren entfernt (F-M877, F-M882, F-M883, F-M934), in `sources`. **13 Prüfungen**: die Gastgeber tvst, mst und addic7ed werden erkannt, fremde Werbung und Dialog bleiben unberührt. Genau die Bannerzeile fällt weg, der Dialog steht unverändert, die Zähler werden neu vergeben, die krumme Zeitzeile bleibt für das Tor unsichtbar. Korrektur und Bereinigung liegen an einer Stelle (`PrepareFetchedBytes`, aufgerufen am Eingang der Tore und im HI-Zweig), die vier alten Aufrufstellen sind weg, die Log-Zeile nennt die Zahl. Die gemessene Gutschriftzeile `Se7enOfNin9 for addic7ed.com` fällt weg, während ihr Dialog bleibt. Die Muster sind eine Einstellung mit den drei Gastgebern als Vorgabe, in der GUI (Expert → Download) editierbar.

**T515:** Der Ausgang einer Meldung trägt ihren Grund (F-M878), in `reporting`. **6 Prüfungen**: der Grund der Quelle steht in der Antwort, der alte Pauschsatz bleibt nur als Rückfall, die Auslastung trägt ihren Grund, fehlende Kennung und Kategorie stehen vor dem Aufruf (nichts geht raus), Status/Antwort ohne `success`/Nicht-JSON werden unterschieden. Die zweite Quelle meldet ihre Gründe genauso.

**T516:** Der Balken ist netto (F-M879), in `sources`. **2 Prüfungen**: die Tageszeile trägt die Frist der Quelle wörtlich, die Zugabe (heute 30..240 min, F-M902) steht nicht mehr am Balken. Die Auskunft nennt das eine Wiederanlauf-Feuer aus dem Zeitplan (`local.recoveryFire`), und die Seite zeigt dafür eine Zeile „Recovery fire" mit Datum und Uhrzeit. Der Termin steht auch ohne geplantes Feuer da, aus dem erschöpften Tagesbudget gerechnet; seit F-M902 stimmen die nackten Fristen ab und das Maximum gewinnt.

**T517:** *(Tageshälfte abgelöst durch T536)* Zwei Jitter-Fenster (F-M880), in `sources`. **4 Prüfungen**: subsource.net würfelt 15 bis 45 Minuten, os und subdl bleiben bei 30 bis 300, das Feuer nimmt seine Grenzen als Parameter statt sie fest zu kennen, und die Zeile „Recovery fire" rechnet je Quelle im eigenen Fenster. *(F-M902 hat das Tagesfenster auf 30..240 vereinheitlicht und hinter die Abstimmung gelegt; die Prüfungen lesen jetzt `QuotaJitterHighMinutes == 240`, `ScheduleQuotaRecoveryFire` und `StableOffset`. T536 misst die neue Politik, T517 bleibt als Herkunftsnachweis stehen.)* Die bestehenden Prüfungen aus F-M835/F-M874 tragen jetzt dieselben Grenzen.

**T526:** Ein Namensvetter mit fremdem Jahr wird nicht bespielt, und ohne bekanntes Jahr wird weder eine Serie noch ein Film angelegt (F-M892/F-M1214), in `sources`. **10 Prüfungen**: der Zeitraum der Seitensuche wird gelesen (531 → 2009-2009), der Zeitraum wird vom Namen getrennt (sonst fände der enge Vergleich nichts). Ein Namensvetter, der nicht in unserem Anfangsjahr startet, führt zur Neuanlage; ein Treffer, der in unserem Jahr startet (2005), bleibt die Antwort. Eine Spanne, die unser Jahr enthält aber nicht damit startet (2005-2026 für 2026), ist kein Treffer. Schweigen der weichen Suche behauptet nichts, der Versand fragt das Jahr mit und lässt einen fremden Namensvetter zur Anlage laufen, ein angelegter Titel wird nachgesehen statt geglaubt. `TvstShowLookup.cs` enthält den Guard `no first-air year to prove the page entry`; `MsubMovieLookup.cs` enthält den Guard `year is not > 0`.

**T525:** Ein gemessener Befund überlebt den Lauf (F-M891), in `sources`. **12 Prüfungen**: die Aufträge liegen in einer eigenen Datei mit eigenem Schema, die Vorhaltezeit ist 65 Tage für jeden Zustand und wird über `expires_at` abgeräumt. Der Schlüssel enthält den Mitgliedsnamen, und die Kategorie ist auf die drei definierten Werte festgenagelt. Erledigt wird eine Zeile erst mit `reported_at`, der Flush liest aus der Datenbank statt aus einer Feldliste. Eine angenommene Schwesterdatei widerruft den Befund zur kaputten Datei nicht, der HI-Zweig bucht „no request made" als Skip. Reset (Scope `reports` und `all`) und Refresh-Task nehmen die Datei mit, der Lauf bekommt den Bestand als eigene Abhängigkeit. Ein als bekannt verworfenes Duplikat sperrt den Kandidaten für den Rest des Laufs (Feld, keine Zeile in der Datenbank). Diese Laufsperre wird vor dem Abruf geprüft.

**T519:** Ein Lauf nennt seine eigenen Kosten (F-M884), in `sources`. **4 Prüfungen**: die Allokation wird am Lauf-Anfang und am Lauf-Ende gelesen statt geschätzt, die Zeile nennt die Allokation des Laufs als MB je Item, neben ihr stehen lebender Heap und Arbeitssatz des Prozesses. Sie steht auf Debug, damit sie das Normal-Protokoll nicht verlärmt.

**T518:** Der Wiederanlauf gehört zur Workers-Liste (F-M881), in `sources`. **4 Prüfungen**: die Quota-Auskunft und der Quota-Kasten tragen kein Feuer mehr, die Workers-Auskunft meldet das anstehende Feuer des Abrufs, und der Termin wird nur einmal genannt (die eigene Zeile `Recovery fire` ist entfallen, F-M885).

**T520:** Der Anker wartete auf das Feuer seiner Richtung (F-M886 — am 30.11.2026 zurückgenommen, siehe T531), in `endpoints`. **5 Prüfungen.** Heute trägt keine mehr F-M886; der Inhalt lebt unter F-M897 in T531. Damals: der Download-Task tritt zurück, solange ein Download-Feuer in der Zukunft ansteht (die Abfrage steht vor dem `TriggerCycle`), und der Upload-Task tut dasselbe nur für sein eigenes Feuer — die Richtungen bleiben getrennt. Der Handlauf aus der Oberfläche geht durch diese Vorprüfung NICHT (`Plugins/SubdlSync/Run` mit eigenem Grund `manual-download`/`manual-upload`), die Knöpfe rufen ihn statt der geplanten Aufgabe, und von Hand abgelehnt werden nur eine abgeschaltete Richtung und ein laufender Zyklus.

**T521:** Ein mehrzeiliges Feld steht unter seiner Überschrift (F-M887), in `gui-structure`. **1 Prüfung**: jedes `<textarea>` der Konfigurationsseite trägt `class="emby-input"` — rot gemessen mit dem alten Markup (Feld stand 50 px über der Überschrift), grün mit der Klasse.

**T522:** Eine Ankunft startet bei freiem Lock ohne Kontingent-Abfrage (F-M888), in `endpoints`. **2 Prüfungen**: der Ankunftspfad bis `RunCycleAsync("event", …)` nennt weder ein Kontingent noch ein Wiederanlauf-Feuer, und die Warte-Logik aus F-M886 kommt im Dispatcher nicht vor.

**T523:** Eine Ankunft stellt kein Wiederanlauf-Feuer und wartet JobSpacing (F-M889), in `endpoints`. **4 Prüfungen**: der Ankunfts-Zyklus meldet sich an und ab, alle drei Wege ein Feuer zu stellen fragen zuerst nach der Ankunft, eine Ankunft stellt gar kein Feuer (auch kein gestelltes wird angefasst), und ein aufgeschobener Ankunfts-Lauf wartet JobSpacing statt 90 Sekunden.

**T524:** Der dritte Strich gilt für jede Quelle gleich (F-M890, F-M1130, aufgehoben durch F-M1197/F-M1208), in `endpoints`. **4 Prüfungen**: der Strike-Block nimmt die Quelle aus dem Lauf, im Code stehen kein `Stundenfeuer`, keine Zwangspause und kein `_pauseBis` mehr. Ein abgelehnter Schlüssel samt erschöpftem Tageskontingent nimmt die Quelle weiterhin sofort heraus.

**T710:** Der dritte Strich setzt ein Stundenfeuer, für jede Quelle gleich (F-M1130, aufgehoben durch F-M1197/F-M1208), in `endpoints`. **4 Prüfungen**: der dritte Strich nimmt die Quelle aus dem Lauf, ohne Sonderrolle und ohne Zwangspause; das Feuer geht über `ScheduleQuotaRecoveryFire` mit Fenster `hour`, dessen Anker `HourRecoveryAnchor` und Jitter 5–35 Minuten sind; und der Weg der Nicht-Antwort nimmt denselben Weg.

**T712:** Eine Quelle ohne Schluessel sagt ab, bevor sie anklopft (F-M1133). **3 Pruefungen** in `endpoints`. Geprueft wird: wyzie haelt den Schluessel im eigenen Feld, beide Wege pruefen ihn, und die Pruefung steht vor dem Netzzugriff.

**T530:** Das Plugin steht im Menü (F-M896), in `gui-structure`. **4 Prüfungen**: `EnableInMainMenu = true`; der Punkt heißt „Sub Scribe" (`DisplayName`); `MenuSection` und `MenuIcon` sind gesetzt; und die eingetragene Seite (`…SubScribe.Configuration.configPage.html`) existiert auch als Datei — ein Menüpunkt ins Leere fällt damit auf.

**T536:** Zwei Feuertöpfe: Tageslimits stimmen ohne Jitter ab, erst danach ein Wurf (F-M902), in `sources`. **7 Prüfungen**: (1) das Maximum der nackten Fristen wird gevotet, der Wurf kommt erst auf den Gewinner; (2) der Wurf hängt am Zeitpunkt (zweimal dieselbe Frist = derselbe Termin); (3) das Stundenfeuer rechnet „übernächste volle Stunde + 5…35". 13:22 → 15:00 → 15:05…15:35; (4) Stunden- und Tagesfeuer stehen getrennt, ein spätes Tagesfeuer verschluckt die Stunde nicht; (5) beide Töpfe überleben einen Neustart getrennt; (6) bei jeder Kontingent-Lesung steht eine Zeile mit Fenster, Urteil, Zahlen und Termin im Log. (7) die Workers-Zeile trägt das Stundenfeuer mit — Ampel auf „defer", Termin und eigener Grund („subsource hourly window spent — rescheduled").

**T537:** Die Papiere halten die Lesbarkeitsgrenzen (NF-11, Regeln in [STYLE.md](STYLE.md)), in `readability`. **33 Prüfungen**: jedes Dokument unter `docs/` und das README wird als Ganzes gemessen, und zwar je Block — kein Satz über 45 Wörter, kein Prosa-Absatz über 200, kein Listenblock über 400. Code-Blöcke, Überschriften, das Inhaltsverzeichnis, Tabellenzeilen und die Kopfzeilen der Papiere sind ausgenommen, Aufzählungs- und Anforderungszeilen stehen für sich. Ein Verstoß nennt Datei, Zeile, Art und Wortzahl und schlägt fehl.

**T538:** Ein Scan endet, wenn der Host das Plugin entsorgt (F-M903), in `shutdown`. **16 Prüfungen**: die Bremse ist in der ausgelieferten Assembly vorhanden und trägt ihre vier Elemente (Zustand, `Signal`, `Reset`, Klassifizierung). Ein frischer Prozess ist ungebremst, `Signal()` bremst, ein zweites `Signal()` bleibt derselbe Zustand statt eines Zählers, `Reset()` löst wieder. Eine `ObjectDisposedException("IServiceProvider")` gilt als „Host geht"; ein entsorgter **Datei**strom, eine gewöhnliche Ausnahme und `null` gelten ausdrücklich nicht. Die Scan-Schleife fragt die Bremse, verlässt sie mit `break` und zwar **vor** dem Item-Zugriff. `Dispose()` setzt die Bremse, ein startender Dispatcher löst sie, und beide Per-Item-Fänge rufen die Klassifizierung auf.

**T539:** Die Frage „will das jemand haben?" laesst einen Sprach-Platzhalter offen, gefragt wird nach der Erkennung (F-M905), in `endpoints`. **4 Pruefungen**: die Frage kehrt fuer einen Platzhalter sofort mit „offen" zurueck (`IstSprachPlatzhalter`). Der Helfer kennt `und`, `UN`, `undefined` und die leere Kennung. Die Erkennung steht **vor** der zweiten Frage, und der zweite Aufruf fragt ungefiltert und schreibt dieselben zwei Zweige — Selbst-Echo nur mit Beleg, sonst eine Zeile ohne Urteil. Grund: `UN` ist kein Sprachcode, `und` ist ISO 639-3 fuer „unbestimmt". Seit F-M798 antwortet die Umrechnung fuer `UN` mit null, die Frage also immer „keiner will es" — gemessen am 05.12.2026 an `12.12.12.S01E05` (43 Spuren, 43 Skips, 0 Sendungen).
**T540:** Ein 429 mit dem Rumpfnamen `daily_limit` ist eine Quota, kein Netzfehler (F-M906), in `endpoints`. **4 Prüfungen.** Der Client kennt den Rumpfnamen und merkt ihn sich (`BodyDailyLimit`). Der Zweig steht **vor** dem Rand-429, und das Merkmal wird je Aufruf zurückgesetzt. Bei gesetztem Merkmal fragt die Suche einmal das Konto (`ReadQuotaAsync`, `forDownload: true`). Sie antwortet dann `RateLimited` mit Topf und Frist statt `Transient("the search answered nothing usable")`. Der Grund nennt den leeren Topf (Abrufe 50/Tag bzw. Suche 2.000/Tag), die Frist kommt aus `reset_at`. Grund: am 04.12.2026 kam dreimal `{"error":"daily_limit"}` ohne `x-ratelimit-*` und ohne `retry-after`. Daraus wurden Strikes statt einer Quittung, und der Nachlauf am 05.12. fragte `subdl` gar nicht erst.
**T541:** Ein SubDL-Kandidat trägt seine Sprache in ISO (F-M907), in `endpoints`. **4 Prüfungen.** SubDL gibt die Sprache über `SourceNeutral.CandidateLanguage` weiter, wie jede andere Quelle auch. Der kurze Code der API steht nicht mehr ungefiltert am Kandidaten. Die Anfrage fragt weiterhin in der Schreibweise der Quelle (`LanguageMapper.MapToSubdl`). Der Lauf vergleicht Kandidaten gegen die gefragte ISO-Sprache. Grund: am 05.12.2026 wurden aus 17 SubDL-Treffern 0 Kandidaten, und die Sprache galt als nicht verfügbar. Nach dem Fix lieferten 16 Treffer zwei DEU- und 14 ENG-Kandidaten, und der Abruf schrieb zwei Sidecars.

**T542:** Die Sprachbrücke jeder Quelle wird kanonisiert (F-M908), in `endpoints`. **3 Prüfungen**: was die Grenze von der Brücke bekommt, geht durch `LanguageMapper.Canonical`. moviesubtitles reicht `MsubLanguages.FromSite` mit, statt die amtliche Tafel über sein Kürzel entscheiden zu lassen. Das Kennzeichen der Seiten für Brasilianisch (`pob`) wird zu `POR` — nicht zu `POB` und nicht zu `BRE`. Grund: `br` wurde über die Tafel zu Bretonisch — ein gültiges Kennzeichen für die falsche Sprache (F-M798).

**T543:** Ein `daily_limit` bei leerem Suchtopf ist eine Quittung (F-M909), in `endpoints`. **1 Prüfung**: der 429-Zweig der Suche entscheidet am gelesenen Stand (`zahlen.SearchExhausted || zahlen.DownloadsExhausted`) und nicht mehr am Etikett der Abfrage (`gelesen == QuotaRead.Spent`), sodass der Zweig „search allowance spent" erreichbar ist.

**T544:** Ein gespeicherter Behälter zählt als gespeichert (F-M910), in `endpoints`. **2 Prüfungen**: die Schlusszeile des Downloads nennt ihn (`({Packs} as season pack)`) und gibt `summary.SeasonPacksDownloaded` mit; der Bibliotheks-Refresh zählt `summary.Downloaded + summary.SeasonPacksDownloaded` und läuft damit auch für einen Lauf, der ausschließlich Folgen aus Staffelpacks geschrieben hat.

**T545:** Der Handlauf meldet den Grund der Antwort (F-M911), in `gui-structure`. **4 Prüfungen**: `subdlRunDirection` holt die Antwort über `ApiClient.fetch` samt `status` und liest sie als Text; der Grund kommt aus `reason`, dann `error`, sonst aus `'HTTP ' + antwort.status`; liegt der Status über 299, steht er zusätzlich in der Meldung; und der Ersatzgrund `unknown` ist verschwunden.

**T546:** Der Tonvergleich liest die erste gesprochene Spur, und die Hüllkurve liegt in einer eigenen Datenbank (F-M912), in `endpoints`. **6 Prüfungen.** `AudioTrackChoice.ChooseSpoken` wählt die erste Spur und überspringt Tonbeschreibungen. Ein Quellenname mit Tonbeschreibung wird erkannt, auch das Kürzel `AD` als eigenes Wort. Der Abruf wählt diese Spur und filtert beide Kandidatenlisten. Der Fit sucht die Hüllkurve vor dem Dekodieren und legt sie danach ab. Drei Tage und 128 MB sind die Vorgabe, und der Schlüssel nennt Pfad, Größe und Änderungszeit. Die Hüllkurven liegen in `audio-fit.sqlite` mit eigener Tabelle und eigenem Aufräumen, nicht im Zustandsbestand; aufgeräumt wird beim Schreiben und im Database Refresh (F-M915).

**T547:** Erst der eingebettete Untertitel als Referenz, dann der Ton (F-M913), in `endpoints`. **13 Prüfungen.** Die erste Untertitelspur des Behälters wird als Text gelesen. Geräuschzeilen (Gewicht 0) zählen nicht als Sprechzeit. Der Fit läuft über die Zeilenanfänge der Referenz (Anker), nicht über eine laut/leise-Maske; ein Anker hinter der Zeile zählt nicht als Treffer. Die Zahl der Stücke ist begrenzt, jeder Schnitt muss mindestens 0,03 Passung bringen. Bei vorhandener Textspur wird der Ton NICHT befragt — abgelehnt wird abgelehnt. Alle Untertitelspuren werden in einem ffmpeg-Aufruf geholt und in den Extraktions-Cache gelegt; der Lauf reicht Artikel und Cache bis zum Fit durch. Eine Verschiebung über einer Sekunde braucht mindestens 0,30 Passungsgewinn. Die Ampel liest ihr Feuer aus recovery-fires.json.  Die Schlusszeile trennt beide Messungen.

**T535:** Jede Sichtbarkeits-Bedingung spricht die Sprache ihres Feldes (F-M901), in `sources`. **1 Prüfung**: über alle drei field-erklärenden Engines (subsource, SubDL.com, tvsubtitles.net) wird für jedes Feld mit `VisibleWhen` die Art des steuernden Feldes gelesen — ein Schalter muss `true`/`false` erwarten, ein Geheimfeld `set`/`not set`; jede andere Paarung wird mit Engine, Feld und Bedingung gemeldet. Dazu prüft die F-M831-Prüfung, dass „Prefer season pack" subsource.net einen Hilfetext trägt und **keine** Bedingung mehr.

**T534:** Ein erschöpftes API-Request-Kontingent stellt ein Feuer (F-M900), in `sources`. **1 Prüfung**: der 429-Zweig der Suche ruft `BewacheSuchKontingentAsync`, genau einmal je Lauf und Quelle (`_suchKontingentGelesen.Add(bremsName)`). Dort liest er die Such-Richtung (`QuotaAsync(key, forDownload: false)`) und stellt bei `Spent` ein Feuer über `ScheduleQuotaRecoveryFire` — Fenster „hour" ins eigene Stundenfeuer, sonst in die Tages-Abstimmung (F-M902). Die Zeile lautet „one recovery fire stands, {Fire} local (F-M900)".

**T533:** Die Teilnahme-Ampel zählt nur vorhandene Richtungen (F-M899), in `sources`. **1 Prüfung**: `SourceSettingsView` holt `kannUpload = engine.Capabilities.CanUpload` und verundet es mit dem Upload-Schalter, statt ein fehlendes Feld als „an" zu lesen; die Summe `uploadRichtung || downloadRichtung` entscheidet `Participates`. Beweis am lebenden Endpunkt: `GET /Plugins/SubdlSync/Sources` → `Participates: false` für subsource.net bei Download aus.

**T532:** Das Stundenbudget subsource.net stellt ein Feuer wie das Tageslimit (F-M898), in `sources`. **4 Prüfungen**: die leere Stunde meldet `SourceQuotaState.Spent` und ankert pauschal auf der **übernächsten** vollen Stunde (`SubsourceBackoff.HourRecoveryAnchor`), ohne die gemeldete Zeit zu lesen (`fristOffset ??` kommt dort nicht vor) und ohne Zusatzfeld `PauseFireAtUtc`. `HourRecoveryOffset` liefert über den ganzen Würfelbereich 5 bis 35 Minuten (5 fest + bis 30 Jitter), und der Anker liegt nachweislich eine Stunde hinter der nächsten vollen Stunde. Der Pausenzweig der Abruf-Pipeline nimmt die Quelle aus dem Lauf und stellt selbst kein Feuer; und beide Feuerstellen ihre Zugabe inzwischen über `ScheduleQuotaRecoveryFire` / `StableOffset` holen (F-M902: die Stunde in ihr eigenes Feuer, der Tag in die Abstimmung). *(Der Satz „danach gilt das späteste aller Feuer" traf bis 04.12.2026 auch das Tagesfeuer — seit F-M902 sind die Töpfe getrennt; T536 misst das.)*

**T531:** Nur die erschöpften Quellen feuern wieder, und der Anker tritt dafür nicht mehr zurück (F-M897), in `endpoints`. **11 Prüfungen**: kein Task fragt mehr ein anstehendes Feuer (F-M886 ist gestrichen, `scheduled run skipped` kommt nicht mehr vor); jede Aufgabe holt den Umfang genau einmal ab (`TakeFiredScope`) und reicht ihn an `TriggerCycle`. Das Feuer führt die anfordernden Quellen je Richtung (`_recoveryFireDownloadSources`/`…UploadSources`, `quellen.Add(quelle)`); der Umfang überlebt einen Neustart (`downloadSources` in der Feuer-Datei, `+`-getrennt). Der Abruf schneidet seine Frage-Reihenfolge (`SourceOrder.Engines(…, OnlySources)`), und der Filter lässt nie eine leere Liste stehen (`gefiltert.Count > 0 ? gefiltert : alle`); der Umfang wird beim Feuern geleert, beim Abbestellen und beim Aufgeben des Feuers ebenfalls (kein Umfang ohne Feuer), und Handlauf wie Ankunftspfad holen ihn nie.

**T529:** Der Zettel führt und trägt die Fassung (F-M895), in `packretry`. **7 Prüfungen**: kein Aufräumer mehr — weder im Database Refresh noch im Register; das Pack-Tor nimmt die Fassung entgegen (`HasPack(…, string? signature = null)`); `FassungPasst` vergleicht die gespeicherte Mitglieder-Signatur mit der des Laufs. Ein Zettel, der eine andere Fassung beschreibt, wird über `ResetPackMark` → `ForgetSubjectForSource` **zurückgesetzt** statt mit der Zeile gelöscht; `RecordPack` schreibt `Signature` und zählt die Mitglieder einmal (`EpisodeCount`). Der Lauf sagt es laut („season pack version changed — the note for {Source} is reset"); und das Tor lässt eine Absage weiterhin nicht als Pack durch, eine fremde Fassung ebenso wenig.

**T528:** Eine gelesene Zeit ist ein Befund, keine Rechnung (F-M894), in `sources`. **8 Prüfungen**: eine Zeit nahe dem Anfang des Bereichs (`DateTime.MinValue`+30 min, Kind `Local`) wird gelesen statt geworfen und bleibt Jahr 1 in UTC. Am Ende des Bereichs dasselbe mit Jahr 9999; ein gewöhnlicher Wert (`2026-12-03T12:00:09Z`) bleibt unverändert — der Wächter verschiebt nichts; `UtcGuard.ToOffset` liefert den Versatz null; `SubdlMaintenance` führt kein nacktes `CreatedAt.ToUniversalTime()` mehr. `UtcGuard.ToUtc(e.CreatedAt)`; `UploadPipeline` liest den Wasserstand über `Sources.UtcGuard.ToUtc(wasserstandWert)` und die Warnzeile trägt Ausnahmeart (`({Art})`) und Stapel (`LogWarning(ex, …)`); auch die Quota-Frist der Quelle (`SubdlStatus`) läuft über `UtcGuard.ToOffset`; der Wasserstand wird als UTC-Zeitpunkt verglichen (`CreatedAtUtc.UtcDateTime > newestSeen`) statt umgerechnet — der Vergleich selbst war die Wurfstelle.

**T527:** Ein verbranntes Kandidat trägt seine eigene Quelle, und nur Quellen mit Meldeweg bekommen einen Auftrag (F-M893), in `endpoints`. **5 Prüfungen**: `RecordSkippedCandidates` hat keinen Standardwert „subdl" mehr und nimmt eine Quellen-Karte je Kennung, alle sechs Aufrufstellen im Download-Lauf übergeben eine Quelle, `QueueReport(row)` prüft `CanReport` wie der Kandidaten-Pfad, die Verbrannt-Liste vergleicht Quelle **und** Kennung (`GetSkippedBySource` statt `GetSkippedCandidates`). Der Sammelaufruf am Lauf-Ende führt die Quelle je Kennung mit.

**T548:** Der Cache liegt gepackt, und der Database Refresh räumt alle Ablagen auf (F-M915), in `endpoints`. **4 Prüfungen.** Die Hüllkurve trägt die Kennung `SSAF0002` und wird mit GZip gepackt abgelegt; alte ungepackte Einträge bleiben lesbar. Der Refresh ruft das Aufräumen der Hüllkurven ohne Schreiben auf, zieht Archiv und Extraktionsspuren über die eingestellte Gültigkeit und den Deckel und lässt die TMDb-Ablage aufräumen; er meldet die drei Zahlen in einer Zeile.

**T549:** Die Gewinn-Hürde trägt beide Messarten (F-M916), in `endpoints`. **2 Prüfungen.** Die Hürde steht als eigener Schritt hinter der Grenzprüfung des Tonwegs und misst `ScoreAfter − ScoreBefore` gegen 0,30 ab 1,0 s. Beide Wege melden ihre Ablehnung mit demselben Satz, damit ein Ausreißer im Protokoll nicht nach zwei Ursachen aussieht.

**T550:** Eine Statuszeile sagt jede Sache einmal (F-M917), in `endpoints`. **2 Prüfungen.** Der Grund des Feuers trägt nur die Ursache — kein `— rescheduled`, kein `retry in N min` — und die Seite hängt den Termin genau einmal an. Geprüft am Wortlaut der Quellen, nicht an einem laufenden Server: die Zeile entsteht im Browser aus beiden Teilen.

**T551:** Stehen beide Töpfe an, nennt die Zeile beide (F-M918), in `endpoints`. **3 Prüfungen.** Der nächste Lauf bleibt der frühere der beiden Termine; der zweite wird mit seiner Art (`daily`/`hourly`) angehängt, und der Koordinator gibt die beiden Töpfe einzeln heraus, statt sie wie bisher zu einem zu verschmelzen.

**T552:** Der Balken misst gegen die Warteschlange dieses Laufs und wandert (F-M919), in `endpoints`. **4 Prüfungen.** Der Verteiler setzt den Nenner aus `filter.Count` — die Warteschlange dieses Laufs (F-M925). Beide Pipelines melden jeden Punkt an den Live-Stand, beide wartenden Aufgaben melden ihn an Jellyfins Balken, und die Seite liest ihn über einen eigenen Endpunkt — nicht aus einem Ereignis, das ein später Leser verpasst.

**T553:** Die Statistik zählt den laufenden Lauf mit (F-M920), in `endpoints`. **2 Prüfungen.** Der Zuschlag steht in der Antwort von `Stats`, getrennt je Richtung, und gilt nur bei `Running` — sonst zählte die Zeile ihre eigenen Zahlen ein zweites Mal.

**T554:** Ein als bekannt verworfener Kandidat bleibt 65 Tage gesperrt (F-M921), in `reporting`. **10 Prüfungen.** Gemessen wird an einem echten Store im Temp-Verzeichnis. Die Sperre teilt die Vorhaltezeit der Meldedatenbank und sperrt den Kandidaten. Sie steht in der Sperrliste des Laufs und lässt ihn nach 65 Tagen wieder frei. Bei erneutem Befund verlängert sie sich um die volle Frist. Der Refresh räumt nur abgelaufene Sperren ab, und beim Leeren bleiben die Meldungen stehen. Zwei Prüfungen halten die Verdrahtung: die Pipeline prüft **vor** dem Abruf und sperrt beim Verwerfen, der Refresh räumt ab und der Reset nimmt die Sperren mit.

**T555:** Der Vorlauf der Staffel-Packs hat seinen eigenen Nenner (F-M922), in `endpoints`. **7 Prüfungen.** Gemessen am echten Zähler: `Begin` merkt sich die Warteschlange, `Sync` mit `total` stellt den Nenner auf die Paare, und danach steht die Warteschlange wieder. Der Upload meldet den Vorlauf mit dem Wort „packs", und der Endpunkt trägt beide Nenner.

**T556:** Der OpenSubtitles-Agent nennt Produkt und laufende Version (F-M924), in `sources`. **2 Prüfungen.** Der Wert wird aus dem Assembly gebaut (`Sub Scribe v<Version>`, Form „App vX.Y") und der feste alte Text steht nicht mehr im Baum.

**T557:** Die Such-Wache liest bei freier Such-Richtung das Tagesfenster nach (F-M926), in `sources`. **4 Prüfungen.** Geprüft wird die Reihenfolge im Code (Nachlese vor der Erschöpft-Prüfung), die Bedingung, an der die Wache bisher ausstieg, das Fenster als Abstimmungs-Eingang — und die Abstimmung selbst mit den gemessenen Fristen: subsource 07.12. 08:09 UTC schlägt opensubtitles 06.12. 23:59 UTC in beiden Reihenfolgen.

**T558:** Bei einer Nicht-Antwort greift die Strich-Leiter (F-M927), in `sources`. **5 Prüfungen.** Geprüft wird die Reihenfolge im Code: Strich 1 und 2, dann das Aus für den Lauf, seit F-M1197/F-M1208 ohne Zwangspause. Dazu: ein aufgebrauchtes Kontingent und eine selbst gemeldete Pause nehmen sofort heraus, und die Such-Wache meldet zurück, ob das Kontingent bestätigt aufgebraucht ist.

**T559:** Der Fit sortiert keine falschen Untertitel aus, und die Statistik zählt beide Messarten (F-M928), in `endpoints` und `gui-structure`. **5 Prüfungen** (plus zwei auf der Seite). Die Textfit-Hürde steht wieder bei 2,0, mit der Betreiber-Begründung im Quelltext. Eine Referenz ohne bewegte Zeile gilt als gute Fassung und steht VOR der Ablehnung „proves nothing". Die Statuszeile führt `FittedToSubtitle`, und der Zähler läuft durch Delta, Plugin und Live-Stand. Die Seite zeigt die zwei Zeilen Text und Ton, die die API auch liefert.

**T560:** Die Meldung nennt die betroffene Folge und die Toleranz (F-M929), in `reporting`. **5 Prüfungen**. Die Toleranz des Laufzeittors überlebt bis in den Text. Ein Staffel-Pack-Release nennt die gemessene Datei nach dem Muster `— for "<datei>":`, und der Name steht vollständig darin, ohne Auslassung. Ohne gemessene Datei erfindet der Text keine Folge; ein leerer Name zählt wie keiner.

**T561:** Ein stehengebliebener Rest über Minuten wird lokal gefunden, ohne falsche Fenster zu übernehmen (F-M930), in `fit`. **9 Prüfungen**. Der Restabgleich greift, wenn der Hauptweg nichts beweisen kann, verschiebt um eine Sekunde, trifft den verspäteten Abschnitt und lässt alles andere stehen. Er bewegt dabei einen Anteil der Zeilen, nicht die halbe Folge, und sein t trägt das Urteil. Die Zeilen des korrigierten Abschnitts tragen dabei einen einzigen Versatz, auch wenn zwei bestätigte Fenster sich um eine Stufe unterscheiden. Eine Datei, die sitzt, bekommt keinen Eingriff; ein einzelnes Fenster ohne Nachbarn ebenfalls nicht.

**T562:** Altkodierungen werden gelesen, nicht zu Ersatzzeichen (F-M931, F-M936), in `fit`. **11 Prüfungen**. Eine Datei in cp1251 wird als echtes Kyrillisch zurückgewonnen, und gültiges UTF-8 läuft unverändert durch. Ein UTF-8-BOM landet nicht im Text, UTF-16LE mit BOM wird gelesen. Die Zuordnung Sprache zu Codepage nennt zehn Sprachen richtig. Japanische, koreanische, chinesische und thailändische Bytes kommen aus ihrer Kodierung zurück, dreißig chinesische Zeilen ergeben dreißig Anker. Ohne Sprachangabe entscheidet der Dateiname. Eine deutsche Datei in cp1252 kommt über die Sprachangabe und über `.de.srt` mit ihren Umlauten zurück; Region-Formen bleiben zugeordnet (ar-SA 1256, zh-TW 950, pt-BR 1252).

**T563:** Die Großbuchstaben-Regel gilt nur in Dateien, die Kleinbuchstaben kennen (F-M932), in `fit`. **6 Prüfungen**. Das Dateiprofil erkennt Kleinbuchstaben, eine arabische Datei gilt vollständig als Dialog. Die abgeschaltete Regel lässt Klammer-Laute weiter als Geräusch stehen, eine gemischt geschriebene Datei behält die Regel für `GUNSHOT`, lateinische Auszeichnung kippt das Profil nicht, und die Schwelle trennt 20 von 30 Prozent.

**T564:** Der Leser von subf2m.co trägt die Seite so, wie sie gemessen ist (F-M933, F-M937, F-M938), in `subf2m`. **47 Prüfungen**. Die Suche liefert Zielseiten und findet die Staffel über die Ziffer wie über das Ordinalwort (`-seventh-season`), eine fehlende Staffel ergibt keine Seite. Die englische Sprachseite führt 31 Einträge, davon 17 `good`; Folgenkennungen werden aus `SxxExx` und `NxNN` gelesen, und ein Staffelname gilt als Behälter-Hinweis, obwohl er nur einen Namen nennt. Die unbekannte Sprachkennung wird abgewiesen, weil der Leser den Pfad und den ausgeschriebenen Sprachnamen prüft. Die Tafel führt 59 Kennungen mit den Fehlern der Seite (`ukranian`, `farsi_persian`, `big_5_code`), ein unbekannter Name ergibt null. Der Griff trägt Slug, Sprache, Kennung und Folge und weist fremde Griffe ab. Fähigkeiten, Reiter und die vier Schalter samt Vorgaben stehen fest, und der `good`-Filter ist aus. Zwei Prüfungen halten fest, dass der Rückfall der Behälter-Schalter die Vorgabe der Quelle ist und nicht der Upload-Slot. Zwei weitere sichern die Verdrahtung: die Quelle meldet ihren Engine-Endpunkt (ohne ihn fällt sie still aus der Frage-Reihenfolge des Laufs) und sie zieht den Archiv-Cache nicht selbst. Drei Prüfungen fahren den Behälter-Weg mit einem Netz-Attrappen durch: der erste Abruf holt das ZIP vom Netz, es liegt danach in der Ablage, und die zweite Folge kommt ohne neue Anfrage daraus. Die vierte Adresse ist f2m.top: geprüft wird die echte Zeile `<font color=#ff0000>[ wWw.F2M.Top ]</font>` — sie steht vollständig in Markup, deshalb sieht die Prüfung den rohen Text mit, und der Dialog daneben bleibt stehen. Für einen Film stehen beide Seiten desselben Titels als Kandidaten bereit, die volle Seite vor der leeren Hülle, und die erste Frage geht an die volle. Der Suchbegriff ist der Name mit Jahr, die IMDb-Kennung folgt erst als Rückfall; ohne Namen bleibt sie, ohne beides bleibt nichts zu fragen. Die Kandidatenliste zieht den kürzesten passenden Slug nach vorn, weil die Seitenreihenfolge bei einem nackten Namen in die Irre führt.
**T565:** Ein fremder Behälter wird zu SRT, bevor ein Gate ihn sieht (F-M935), in `formats`. **17 Prüfungen**. ASS wird am Kopf erkannt, SRT am Zeitstempel, MicroDVD an den Frame-Klammern, WebVTT am Kopf; Bilddaten bleiben unbekannt und unangetastet. Aus ASS werden Zentisekunden zu Millisekunden (`0:00:01.50` → `00:00:01,500`), Auszeichnung und `\N`/`\h` verschwinden, eine `Comment:`-Zeile fällt weg, und zwei gleichzeitige Zeilen ergeben zwei Cues, wobei der frühere am Start des nächsten gekürzt wird. Arabischer und chinesischer Text kommen zeichengleich heraus. MicroDVD wird mit Bildrate aus der Kopfzeile und aus dem Dateinamen umgewandelt und ohne Beleg gar nicht. WebVTT verarbeitet die kurze Zeitform, Cue-Einstellungen und einen `NOTE`-Block, SRT bleibt unverändert. Eine Prüfung hält die Verdrahtung fest: die Umwandlung steht in `PrepareFetchedBytes` vor dem Schnitt der unsichtbaren Cues.


**T567:** Vor dem Stricheverteilen wird das Kontingent der stummen Quelle gelesen (F-M941), in `endpoints`. **4 Prüfungen**. Der Helfer `MerkeNichtantwortAsync` liest das Abruf-Kontingent und nimmt eine Quelle mit `Spent` oder `Paused` sofort aus dem Lauf, ohne Strich; sagt die Auskunft „verfügbar" oder antwortet sie selbst nicht, fällt die Entscheidung wie bisher an die Leiter. Alle vier Zeitüberschreitungs-Stellen im Abruf — Hauptsuche, Auslieferung einer Datei, Filmsatz und Zusatzquelle — laufen durch diesen Helfer, keine von ihnen zählt mehr direkt einen Strich. Ein Fehler beim Lesen führt zur Leiter zurück und nie zum Abbruch. Auch die Vorprüfung selbst nimmt eine erschöpfte Quelle sofort aus dem Lauf — „nicht mehr gefragt" ist ein Ausschluss, kein Strich.


**T566:** Die Statistik nennt die Gründe der verworfenen Kandidaten; eine Quelle schreibt in den einen Kanal (F-M939, F-M940), in `endpoints`. **3 Prüfungen**. Keine Zählstelle im Abruf zählt an der Aufschlüsselung vorbei — jede läuft durch `Reject(Grund)`, das Summe und Gründe zugleich führt. Die Aufschlüsselung findet sich in der Zeile (`RejectedReasons`), in der Migration (`ALTER TABLE … ADD COLUMN`), im Schreiber (Zurücksetzen leert sie mit) und im Endpunkt (`RejectedDownloadByReason`). Der f2m-Engine schreibt seine Zeilen über den Trace-Kanal der Quellen und nicht mehr mit `LogInformation` am Protokoll-Modus vorbei.

**T568:** Ein Staffel-Fehlschlag wird nach seiner Auskunft gemerkt, statt wiederholt zu werden (F-M942), in `tvsubtitles`. **6 Prüfungen**. Die Suite fährt einen Client gegen eine Staffelseite, die keine deutsche ZIP führt: der zweite Griff im selben Lauf kostet keine Anfrage, und ein neuer Client mit derselben Ablage fragt ebenfalls nicht. Der Vermerk liegt dabei als `.miss` neben den Behältern und zählt nicht als Treffer. Ohne Takt bleibt die Platte frei; ein abgelaufener Vermerk führt zum Abruf und räumt sich weg. Zwei Nahtprüfungen halten fest, dass der Takt aus einer Funktion kommt und der Lauf die Frist in allen drei Anfragen mitgibt.

**T569:** Die Übersicht einer Staffel sagt, welche Sprachen sie führt (F-M943), in `tvsubtitles`. **5 Prüfungen**. Eine Sprache, die die Übersicht nicht nennt, kostet keinen Abruf der Folgenseite; der ZIP-Knopf wird gar nicht erst gedrückt, und der Grund nennt die Übersicht statt einer fehlenden ZIP. Die zweite Folge derselben Staffel drückt nicht wieder auf den Knopf. Die Gegenprobe zeigt, dass eine geführte Sprache erst gesehen und dann geholt wird. Eine Nahtprüfung hält fest, dass beide Leser sich einen Abruf der Staffelseite teilen und beide Aufräumwege ihn verwerfen.

**T570:** Der Vermerk einer Staffel trägt eine Frist und steht dann auf der Platte (F-M942), in `tvsubtitles`. **1 Prüfung**. Mit gesetzter Frist (`SeasonMissTtl`) schreibt der Lauf eine `.miss`-Datei, die zweite Folge derselben Staffel kostet keinen ZIP-Abruf, und ihr Grund nennt den Vermerk statt einer fehlenden ZIP.

**T571:** Der Lauf endet erst, wenn keine Quelle mehr lebt (F-M945), in `endpoints`. **4 Prüfungen**. Die Lebendprüfung fragt nach dem Schalter, nicht nach `ReadyForDownload`. „Bereit" fragt nach dem, was die Quelle braucht — f2m und mst brauchen kein Konto. Der Ausfall einer Quelle geht über eine einzige Stelle, und ein aufgebrauchtes Kontingent beendet den Lauf nur, wenn keine Quelle mehr übrig ist.

**T572:** Der Lauf endet erst bei 6 von 6 (F-M946), in `endpoints`. **1 Prüfung**. Die Lage aller Quellen wird als Paar aus „raus" und „gesamt" geführt, eine abgeschaltete Quelle zählt als raus, und die Ausfallzeile nennt den Stand.

**T573:** Ein leerer Abruf-Topf nimmt auch die Hauptsuche raus (F-M947), in `endpoints`. **1 Prüfung**. Die Hauptsuche wird einmal je Lauf auf ihren Abruf-Topf geprüft, und der Grund sagt, dass auch nicht mehr gesucht wird.

**T585:** Der Mitgliedsname eines Packs reist als eigenes Feld mit (F-M961), in `reporting`. **3 Prüfungen**. Beide Tor-Zweige übergeben ihn an `ReportFacts`; `QaFailTracker` schreibt und ergänzt ihn in `badapple`; der Meldungsschlüssel führt ihn, sodass zwei kaputte Member zwei Aufträge bleiben.

**T584:** Die Prüfrunde eines Releases fährt nur die betroffenen Suiten (NF-12), in `endpoints`. **2 Prüfungen**. `release.sh` lässt den Diff die Suiten nennen und reicht sie an `counts` weiter; `affected.sh` kennt `--list` und `ALL`, `counts` nimmt `--suites`.

**T583:** Ein unbekanntes Kontingent nimmt keine Quelle aus dem Lauf (F-M960), in `endpoints`. **5 Prüfungen**. Der Tagespfad folgt nur einem bestätigten `Spent` — im Abruf wie in der Suche —, die unlesbare Auskunft fällt auf die Strichleiter zurück, und der 429-Marker der Hauptsuche wird keinem fremden Kandidaten zugerechnet.

**T582:** Es gibt keinen Lang-Stempel (F-M959), in `endpoints`. **3 Prüfungen**. Der Faktor und die verlängerte Frist sind aus `DownloadSearchTracker` verschwunden, der Takt ist der eingestellte Takt — auch nach einer leeren Antwort —, und die Laufdatei stempelt keinen Leer-Merker mehr.

**T581:** Ein Download ist der Abruf, nicht die Ablage (F-M958), in `endpoints`. **4 Prüfungen**. Verworfene Einzelsubs und Packs zählen als Download, ein nie abgerufener Kandidat zählt nicht, und die Verwurf-Zeile führt die Teilmenge.

**T580:** Der API-Takt gilt je echtem Aufruf je Host, nicht pro Eintrag (F-M1198), in `endpoints`. **5 Prüfungen**. Der Anker liegt je Host in einem `ConcurrentDictionary<string, DateTime>`; `WaitForApiSlotAsync` und `MarkCallEnd` nehmen einen Schluessel entgegen; `SuspendForSweep`, `SweepCalls`, `AfterCallAsync` und `RateLimitFuerEintragAsync` sind entfernt; der Lauf oeffnet keine Aussetzung fuer die Engine-Schleife.

**T579:** Der API-Abstand wird vor jedem echten Aufruf je Host gehalten (F-M1198), in `endpoints`. **5 Prüfungen**. `PacingHandler` ruft `WaitForApiSlotAsync(host)` vor `base.SendAsync` auf, `MarkCallEnd(host)` faellt nach der Antwort, auch bei einer Absage; das `tmdbSlot`-Flag ist entfernt; der Cache sitzt ausserhalb der Takt-Kette in `ScribeApiClient.NewHttpClient` und in `PluginServiceRegistrator`.

**T578:** Auch der Transferslot wartet nur den Rest, mit der eingestellten Rate (F-M954), in `endpoints`. **2 Prüfungen**. Der Slot rechnet mit `TransferIntervalMs()` (3600/Rate, keine Streuung), und er gibt die tatsächlich gewartete Zeit zurück, die im Protokoll erscheint.

**T577:** Der Download-Lauf bezahlt keine Pause pro Eintrag (F-M1198), in `endpoints`. **5 Prüfungen**. `DownloadPipeline` enthält weder `RateLimitFuerEintragAsync` noch `SuspendForSweep` noch `taktStartTicks`; jede `PacingHandler`-Instanz wird ohne `tmdbSlot` gebaut; der Takt sitzt in der HTTP-Kette und wird je echtem Aufruf je Host gezahlt.

**T576:** Das Sammelschreiben und die Diagnose nehmen dasselbe Schloss (F-M952), in `endpoints`. **2 Prüfungen**. `FlushPending` und `RequestSave` laufen unter dem gemeinsamen Schloss, und die Zahl der geführten Zeilen wird ebenfalls dort gelesen.

**T574:** Der Sammelzettel ist weg (F-M951), in `endpoints`. **1 Prüfung**. Gefragt wird je Quelle über ihren eigenen Zettel, der Zeitpunkt und Sprachliste führt; das Tor nimmt die eingeschalteten Quellen mit, und der Sammelzettel entscheidet nichts mehr.

**T575:** Toleranz und Quellen-Merker (F-M949), in `endpoints`. **3 Prüfungen**. Die Frist gilt drei Stunden früher als abgelaufen, nie mehr als der Takt selbst. Jede Quelle führt ihren eigenen Zeitpunkt am Eintrag, samt später Spalte. Eine Quelle innerhalb des Fensters wird übersprungen und zählt als erledigt.

**T627:** Kontingent-Zeilen nennen das Fenster der Quelle (F-M1045), in `endpoints`. **3 Prüfungen**: der Schnappschuss liest `period` aus `search` und `downloads`, SubDL reicht es als `Period` weiter, und der Zeilenbau hängt es hinter die Richtung an, statt sie zu ersetzen.

**T628:** Der Store deckelt Cache und Mapping und gibt den Cache am Laufende frei (F-M1046), in `endpoints`. **3 Prüfungen**: `cache_size=-2000` steht ausdrücklich im Pragmas-Block (und nicht auf 8 MB), kein Schein-Pragma (`mmap_size`, `temp_store`) ist zurück, und `ReleaseTracker` ruft `PRAGMA shrink_memory`. Die Messung, die zu dieser Fassung geführt hat (50.000 Zeilen, 14,9 MB, `cache_size` 100 KiB bis 100 MB: gleiche Laufzeit, gleicher Spitzen-RSS), steht in der Anforderung.

**T629:** Die Pack-Phase hält Kennungen statt Jellyfin-Objekte (F-M1047), in `endpoints`. **3 Prüfungen**: beide Ablagen führen `List<Guid>` und keine `List<BaseItem>` mehr, `ResolveItems` holt die Objekte über `GetItemById`, und `SeasonItems` legt die Kennungen ab.

**T630:** Die Download-Warteschlange hält Plätze statt Jellyfin-Objekte (F-M1048), in `endpoints`. **3 Prüfungen**: `QueueSlot` ersetzt die `List<BaseItem>`, das Objekt kommt je Platz über `GetItemById`, und der Pack-Nachzügler vergleicht Staffel, Folge und Serie aus dem Platz.

**T631:** Die Bibliothek wird blockweise gelesen statt am Stück (F-M1049), in `endpoints`. **3 Prüfungen**: Der Walk seitenweise über `StartIndex`/`Limit` mit Gesamtzahl auf der ersten Seite, der Rückfall auf den ganzen Weg bei fehlender Kennung, und beide Richtungen lesen über den Walk (`UploadSlot` statt `List<BaseItem>`).

**T632:** Der Speicherbericht nennt die Zeilen je Area (F-M1050), in `endpoints`. **2 Prüfungen**: `TrackedByArea` mit Gruppierung nach Entitätsnamen, und die Aufteilung liest unter dem Gate und fasst keine Tabelle an.

**T633:** Große Areas werden als Auskunft gelesen, nicht als Objekte (F-M1051), in `endpoints`. **2 Prüfungen**: `Project`/`CountWhere` ohne Verfolgung, und Belege wie Urteile kommen als Auskunft statt als `FindAll().Select`.

**T634:** Eine Marke zu lesen lädt keine Area (F-M1052), in `endpoints`. **2 Prüfungen**: `FindByIdDetached` fragt die Datenbank nach dem Schlüssel, und `MarkOf` benutzt ihn für Belege und Urteile.

**T635:** Die Spurensuche fragt die Datenbank, nicht die Area (F-M1053), in `endpoints`. **2 Prüfungen**: `FindWhere`/`FindOneWhere` suchen in der Datenbank, und die Spur- und Beistell-Suche nutzt sie statt `FindAll`/`Find`.

**T636:** Die Sprachpflege lädt keine Tabelle (F-M1054), in `endpoints`. **2 Prüfungen**: die Vorabfrage über die verschiedenen Werte, und der Sprachbefund läuft einmal je Prozess.

**T637:** Eine Wanderung, die nichts ändert, ist keine (F-M1055), in `endpoints`. **2 Prüfungen**: der Schlüsselvergleich vor dem Umschreiben, und die Vorabfrage zählt Groß- und Kleinschreibung als Kanon.

**T638:** Auch die Hash-Wanderung lädt keine Spur-Tabelle (F-M1056), in `endpoints`. **1 Prüfung**: die Suche nach den Spuren einer Datei geht über den Präfix in die Datenbank.

**T639:** Die Beleg-Prüfung liest eine Auskunft, keine Objekte (F-M1057), in `endpoints`. **1 Prüfung**: die Prüfung holt die Spuren als Auskunft und löscht nur die beanstandete Zeile einzeln.

**T640:** Schreiben und Wandern benutzen dieselbe Schreibweise (F-M1058), in `endpoints`. **1 Prüfung**: `KeyOf` bildet den kanonischen Tag in Großbuchstaben.

**T641:** Die Datenbank-Auffrischung liest Auskünfte (F-M1059), in `endpoints`. **3 Prüfungen**: Pfad-Auskunft für die Wurzeln, Kennungen für den Flag-Nachtrag, Auskunft für die offenen Paare.

**T642:** Auch die Staffelfrage und die Aufräumarbeit lesen Auskünfte (F-M1060), in `endpoints`. **3 Prüfungen**: Auskunft in der Staffelplanung, Auskunft beim Aufräumen toter Items, Auskunft beim Oshash-Schwund.

**T643:** Die Kennungsbildung fragt die Datenbank (F-M1061), in `endpoints`. **3 Prüfungen**: Datei über den Hash, Kennungsprüfung als Zählung, Spurliste über den Präfix.

**T644:** Leser verfolgen nicht (F-M1062), in `endpoints`. **2 Prüfungen**: die beiden Methoden `…Detached` gibt es, und die Leser benutzen sie.

**T645:** Jede Ampel hat ihr eigenes Zeitlimit (F-M1063), in `endpoints`. **3 Prüfungen**: die Vorgabe im Vertrag, das eigene Limit von tvst (40 s), und der Abbruch mit dem Limit der betroffenen Ampel.

**T646:** Die Subjektsuche laedt keine Tabelle, und der Speicher geht am Laufende zurueck (F-M1064), in `endpoints`. **2 Prüfungen**: `SubjectsOf` fragt mit Bedingung und Auskunft, und `ReleaseTracker` verdichtet den Speicher.

**T647:** Der Seeder fragt, ohne zu behalten (F-M1065), in `endpoints`. **2 Prüfungen**: die Existenzpruefung zaehlt in der Datenbank, und die gesuchte Spur kommt ohne Verfolgung.

**T648:** Die Sprachfrage einer Staffel ist eine Auskunft (F-M1066), in `endpoints`. **2 Prüfungen**: die Spuren liefern nur den Hash, und die Beistellungen fragen mit Bedingung.

**T649:** Die Inhaltsfrage liest eine Auskunft (F-M1067), in `endpoints`. **2 Prüfungen**: Spuren und Beistellungen fragen mit Bedingung, und die Auskunft nennt die Felder des Urteils.

**T650:** Eine Ja/Nein-Frage laedt keine Area (F-M1068), in `endpoints`. **2 Prüfungen**: `Exists` fragt die Datenbank ohne Verfolgung, und der Weg ueber `Rows()` ist fort.

**T651:** Die Kennungs-Wanderung sucht in der Datenbank (F-M1069), in `endpoints`. **2 Prüfungen**: die Belege fragen mit Bedingung, und geschrieben wird einzeln.

**T652:** Auch der Seeder gibt seinen Speicher am Ende zurueck (F-M1070), in `endpoints`. **2 Prüfungen**: der Scan ruft `ReleaseTracker` im `finally`, auf beiden Wegen.

**T653:** Schreiben und vergessen (F-M1071), in `endpoints`. **3 Prüfungen**: `ForgetAfterSave` haengt die Zeile nach dem Schreiben ab, `Upsert` fragt bei einem Fehlschlag die Datenbank, und der Hash-Cache nutzt den Haken.

**T654:** Eine auslaufende Generation laesst ihren Kontext los (F-M1072), in `endpoints`. **2 Prüfungen**: das Abhaengen nennt alle sechs Registries, und ein Dienst am Anwendungsende ruft es.

**T655:** Der Index eines Scans lebt einen Lauf (F-M1073), in `endpoints`. **2 Prüfungen**: die Registratur kann ihren Index freigeben, und der Seeder tut es am Laufende.

**T714:** Die Reset-Zeile traegt Datum und Uhrzeit wie der Rest der Seite (F-M1165, abgeloest von F-M1136/F-M1140). **3 Pruefungen** in `endpoints`. Geprueft wird: `subdlFmtReset` gibt an `subdlFmtDateTime` ab, die Ausnahme fuer den heutigen Tag ist verschwunden, und beide Aufrufstellen (Quellenzeile und Sammelblock) nutzen denselben Formatierer.

**T715:** Genau eine Probe je Reset-Fenster (F-M1137). **5 Pruefungen** in `endpoints`. Geprueft wird: der reine Entscheid mit drei Faellen, die Regeln (gehalten sperrt, offener Topf fragt normal, verbrauchte Probe sperrt), der Vermerk vor der Anfrage, die Einzelanfrage der Probe und dass ein Plugin-Reset den Vermerk mitnimmt..

**T733:** Kein anonymer Zugriff auf opensubtitles.com (F-M1159). **4 Pruefungen** in `sources`: ohne Konto ist die Login-Zeile gelb und sagt „not configured — API key and login required", die Kontingent-Auskunft nennt denselben Grund, der Satz „5 free downloads" steht nirgends mehr im Code, und die Engine verlangt Kennung und Konto vor jeder Anfrage.

**T763:** Ein 429 wird dreimal im API-Takt wiederholt — erst mit 5×, dann mit 25× und dann mit 125× des Takts —, erst dann ein Strich (F-M1201). **16 Prüfungen** in `endpoints`. `PacingHandler` führt `RateLimitRetries = 3`. Die Schleife sendet höchstens viermal und wartet vor jedem Versuch erneut. Eine 429 ohne Inhalt wird verworfen und wiederholt; die letzte geht unverworfen an den Aufrufer. Anfragen mit Inhalt werden nicht wiederholt. `ExternalApiPacer.RetryWaitMs` liefert für Versuch 1 das Fünffache, für Versuch 2 das 25-Fache und für Versuch 3 das 125-Fache von `PauseMs`. `PacingHandler` wartet diesen Betrag mit `Task.Delay` ab. Bei `PauseMs == 0` beträgt die Wartezeit 0. Der Wiederholversuch meldet sich über `Log`. `PluginServiceRegistrator` setzt `Log` an beiden `PacingHandler`-Instanzen. Ein 429-Body, der `daily_limit` nennt (SubDL), wird sofort zurückgegeben — er überspringt die Leiter und geht direkt in die Tages-Recovery (F-M1210); der Body wird als `ByteArrayContent` mit kopiertem `Content-Type` wiederhergestellt, und die Ausnahme loggt sich.
