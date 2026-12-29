## 4. Download Pipeline

**F-M151a [B3]:** **Download-side short-circuit — replaced by the derived open-pair question.**

There is no download-side completion mark any more. The pipeline asks the subtitle coverage which required PAIRS have no evidence (14.2b) and returns when the answer is empty. That answer is derived fresh on every run, so it cannot be overtaken by a deletion. It needs no stored language set and no validation pass. See F-M283 for why the stored mark had to go.

**F-M578 [U]:** **The search knows no candidate cap per language — it runs to the page budget.** The `DownloadMaxCandidatesPerLanguage` switch of the predecessor version (default 3) is gone. `SearchSubtitlesAsync` still only accepts the threshold as a parameter, and **no call site sets it** (default `0` = off). The early exit "enough candidates for this language, end the search" does not take place. A parameter that nobody sets is not a feature — whoever brings the rule back needs a requirement of its own including a switch. Concept decision: the absence of a cap stands as a requirement of its own, because the removal had been without evidence during the review of the store concepts. Verified by T288.

**F-M579 [U]:** **There is no mandatory IMDb switch — the ID ladder runs in both directions.** The `DownloadRequireImdb` switch of the predecessor version (default `true`) is gone; the gate question no longer exists. If the IMDb id is missing, the ladder fetches it from TMDb (`ResolveImdbAsync`) as soon as a TMDb key is configured, and only afterwards falls back to the title search. Concept decision: if TMDb is available, the IMDb id is fetched, and the switch's removal stands as a requirement. Verified by T289.

**F-M187:** **Downloaded bytes have exactly one decode path.** Every conversion of downloaded subtitle bytes to text goes through one path, which honours a UTF-16 byte-order mark (LE/BE, stripped) and falls back to UTF-8. The download side hashes the decode path, and the upload side later reads the written file as UTF-8/UTF-16 text, so the two must agree. An **uncorrected** file on disk stays **byte-identical** to SubDL's payload — normalization applies in memory for hashing and upload, never to the stored file.

The one exception is a file the correction CHANGED: that goes out canonical (F-M296), because the bytes on disk must be the bytes the stored hash describes. The archived original is always the fetched bytes verbatim (F-M306).

**F-M251:** **One name parser, not two.** Both directions read names through the same parser; the download side holds no copy of the name logic.

**Scope is arithmetic:** the files this change may touch fall into six named groups (`NxNN`, bare `Exx`, `SxxExx`-at-end, date names, long form, bracket titles), and the groups must add up to the diff total. If they do not, an unintended change hides in it.

**F-M41 [D, parallel]:** **Download pipeline in the same plugin:** search for missing external subtitles per item (missing languages against a configurable target-language list), download via the same API client, registration in the registry, storage as an external stream next to the media file. Own scheduled task, own switch, own status block.

**F-M42 [D]:** **Preferred languages:** target-language list (multi-select, no priority). Default `AR, EN, ES, FR, HI, ZH`; empty = download off. `DE` is absent.

**F-M42b [D]:** **Hearing-impaired version additionally** (checkbox, default off): when on, the best hearing-impaired candidate per (item, language) is downloaded in addition to the regular version and stored as `<basename>.<lang>.sdh.srt`. It comes from the second search (F-M241), and the branch must sit before the best-per-language cut break, or with the default one per language it is unreachable.

**F-M333 [D]:** **"Only missing languages" has TWO real modes. OFF means: once per language, whatever the file already carries.** *"If on: embedded counts as present, sidecar counts as present. If off: a single download of the language regardless of whether a sidecar or an embedded track is there."* **ON (unchanged):** sidecar and embedded track both count as present.

**OFF:** only **our own recorded download** closes a pair. Library sidecars, embedded tracks and the stream list stop counting, so every configured language is fetched once even when the file carries it. Reason: *"An embedded title disappears with its container"* — a language never fetched has no copy this plugin can re-derive. **"Once" is our own row, not the disk:** the reader RETURNS after the `downloaded` rows and never reads the file's own evidence. That evidence would close the pair again. Intended: the second download lands beside the existing file (numbered cleanly). A deleted subtitle heals, because the refresh forgets the row whose file is gone (F-M234). **No overwrite:** the slot is planned against the directory (F-M315). **One reader, three callers** — pipeline, seeder and refresh pass the mode in.

**F-M334 [D]:** **A DOWNLOAD dry run escapes the download brake, but not the search one.** *"Well, that sounds as if this brake would have to be exempted from the dry run test"*, and *"So continue when the download dry run test is on"*. **The defect it fixes:** with the account at 50/50 downloads, F-M331 held back the very run whose whole purpose is to report what WOULD happen. The dry-run test could not be started at all (measured on the test server: `download held back this cycle — "download limit spent (50/50)"`, then `cycle end`, not one dry-run line).

**The exception is HALF, and that is the point:** only the DOWNLOAD brake is skipped, because a dry run fetches no file. The SEARCH allowance keeps holding it in both modes. A dry run does search every item, spends search quota and draws every line it prints from those answers. Lifting that brake too would let it walk a library with the allowance spent and print nothing — the same wall F-M331 was written against. A real run reads both counters exactly as before.

**F-M335 [D]:** **The dry run consumes no work, and every worker row opens itself.** **(1) The download dry run marked its items `Done`:** the download outcome handler guarded on `_upInFlightDryRun` — the **upload** flag — so on a download run the guard never fired. A dry run wrote **7 `Done` rows, exactly the 7 items it printed a DRY-RUN line for**, and the next real run skipped them.

Same F-M22 defect the upload branch was already fixed for. Only one half was repaired, and an asymmetry reads as correct on either side alone. The dead half is the tell: `_downInFlightDryRun` was **written and never read**. Each direction now consults its **own** flag, asserted as write **and** read.

**(2) The Auto-Sync row was only ever FINISHED, never STARTED:** every writer called `Finish` for the alignment while `Start` ran for the seeder, both directions and the three refresh tasks. `Finish` falls back to "now" only when `Started` is null, so a stale stamp survived. Prod showed **a nine-hour run**: *"5 aligned, 5 already in sync (274.9s)"*. The row now opens from the download summary that holds the work, **before every outcome branch**.

**F-M340 [D]:** **Die Zeile von Auto-Sync ist sichtbar, solange Auto-Sync arbeitet.** Betreiberanweisung 01.12.2026: „Autosync bitte nur für die dauer die autosync aufgerufen wird auf run". Die Zeile wird im Aufruf der Messung selbst geöffnet (`DownloadPipeline.SyncMeasuredAsync`, unmittelbar vor `AutoSyncWorker.RunAsync`) und danach wieder geschlossen — auch wenn der Aufruf abbricht. Der Abschluss der Runde schreibt sein Urteil über alle Messungen darüber (`RecordAutoSyncRow`); die Einzelzeile je Aufruf ist keine Bilanz. Am Rand des Download-Laufs wird die Zeile **nicht** geöffnet: dort war sie blau, solange der Download lief, auch wenn nichts auszurichten war. Gemessen in T508.

It now opens at the **run’s edge**, before `await ExecutePipelineAsync`, and is closed by the summary path or, when a run ends without one, by the `finally` guard. **Not in the worker** (static, no `Plugin.Instance`, called PER CANDIDATE — the row would flicker) and **not around the sync measurement** (the candidate, not the run; never runs with the switch off).

**F-M336 [D]:** **A worker row may not claim work the run did not do.** The row's verb follows the run's own log words (**"would have saved"** / **"would have uploaded"**), so row and log can be compared word for word. The counters are untouched, because a dry run's counts are honest about what it FOUND and only the verb is wrong. The mode is read at the call site from the summary of the direction being written — each direction consults its **own** summary (the F-M335(1) asymmetry) — and passed in; a method that takes no configuration cannot derive it. The log line carries the same label (F-M247).

**F-M337 [D]:** **The General tab carries everything a run needs.** *"Target languages (download, required) please under library in general gui. That is not quite clean but then we have everything important on the first page"*, and on the shape: *"The download is missing in the heading and the heading is not a heading"*. **Target languages moves from the Download tab to the General tab, directly under the library selection** — libraries, languages and the schedule in that order: the first page answers the three questions a run depends on. The operator accepted the impurity himself (*"not quite clean"*: a download setting on a general page).

**Moved, not copied:** a second control would render on both tabs. Both would be bound at save and the last one read would win. **It is a real `<h3>` and it names the direction** — it was a field caption (a caption in a field block, the form this page uses for fields) reading *"Target languages"* alone, while its siblings name theirs. Only the control moves: the picker button, the modal and the four JS bindings stay and keep working.

**F-M260 [D]:** **The downloader reads the hearing-impaired flag of the file it actually fetched.** When a candidate resolves to one file inside a season or range pack (the pack member), that file's own `hi` flag governs naming and registration. For a plain single-file release the candidate's flag does, since the candidate is the file.

The HI block of the download loop is guarded by the *effective* flag, not the candidate's: when the file just saved already was the HI variant, no second download follows.

**F-M319 [D]:** **A language receives exactly ONE corrected file. The "best subtitles to keep per language" setting is REMOVED.**

**F-M242:** Withdrawn — the rule stands in F-M319.

**The rule.** The candidate walk ends at the first candidate whose correction proves itself against the audio. An **unprocessed** file does not end it: it is a fallback, kept so the repeat costs no content (F-M317/F-M318).

**Why the setting went.** It existed to save X numbered files per language. Once the slot encodes WHICH KIND a file is (F-M317) and the walk repeats until a correction is proven (F-M318), the count had one meaningful value left — `1`, its own default. Every other value asked for the same language twice. The setting, its GUI field, the slot preview, the second parameter of the download budget

**A removed setting must be removed at every layer** (config type, page, pipeline): a field left on the config type is a knob the next reader wires back up. Asserted in T131.

**F-M95:** **The search's early stop is the one correction-attempts setting, derived — never a literal.** The page walk stops once every requested language has at least N candidates, where N is that setting (F-M50); `0` disables the early stop. Until then the threshold was hard-coded to 3, so raising the setting widened the download side but never the search. The walk still stopped after three candidates per language and the loop never saw a fourth. Until then there were two settings feeding it; **one setting, one number** — the helper takes that value alone.

**F-M241 [D]:** **Two searches, one per side of the hearing-impaired split.** The regular slot is filled from a `&hi=0` search and the HI slot from a `&hi=1` search. The HI search runs only while the switch is on, so a user who does not want HI pays one search exactly as before.

SubDL filters HI server-side and the two pools do not overlap — a release appears in one or the other, never both. An unfiltered response is a MIXTURE, and the regular ranking would silently depend on how many HI releases it happened to contain.

A failed HI search keeps the regular candidates and logs it — the HI variant is a bonus (F-M42b), the regular subtitle is the target.

A dry run reports the HI pick from the HI pool; the real selection happens after the file download, which a dry run never reaches.

**F-M47 [D]:** **Configurable refetch interval:** manual / daily / weekly / monthly. **Default: Weekly.** The per-file last-search stamp (the last-search stamp and the stored language list) protects already-downloaded languages and controls re-search. The unified cycle interval governs both directions; the per-direction refetch property is carried for XML compatibility only and read by no code path.

**F-M661 [U] (superseded by F-M959):** **An empty answer buys a longer clock.** Die Messung, die dazu führte, bleibt gültig: mit täglichem Takt gingen **2.015 SubDL-Suchen je Lauf** auf **1.160 Ziele**, von denen **1.128** leer zurückkamen (`no candidates`). Der Merker ist mit F-M959 entfallen; die Spalte `LastSearchEmptyUtc` bleibt am Datensatz stehen und entscheidet nichts mehr.

**F-M215 [D]:** **A season or range pack is resolved to the episode it belongs to — never saved whole.** A pack must yield exactly one subtitle file per episode, chosen from the pack's own listing:

**The ZIP fallback matches the entry NAME** (`S01E06`, `s01.e06`, `1x06`, SubDL's `S0106`). A multi-file archive whose entry cannot be resolved returns **null**.

A pack with no entry for this episode is **skipped**, not saved wrong. Non-pack paths keep their existing behaviour.

**F-M383 [D]:** **A pack that lists at least two files is fetched as the whole archive; the episode is then taken from that archive's own listing.** A member file costs **one** download unit, and the whole archive costs the same **one** unit. Ten episodes of a season therefore cost one unit instead of ten.

The archive body stays in the archive cache on disk (15 days by default, F-M370/F-M386/F-M428), so the remaining episodes of the same season are served without another request. The run summary reports them as archive hits. The episode is still chosen by name from `unpack_files` (F-M215), never as "the first.srt": an archive that lacks this episode, and a pack that lists only one file, fall back to the single-file download.

**F-M388 [D]:** **A cue too short to be seen is dropped on the download side too — and the state hash is taken afterwards.** The rule existed only on the upload side (F-M382). A downloaded file carrying a 1-ms cue was convicted by the structure gate, so the very defect that had once blocked a season upload still threw away downloads. The fetched payload is now corrected before the gates run: cues of 100 ms or less fall away, the remainder is renumbered, and the file goes to disk in the canonical form.

Because that happens first, gated text, written bytes and the stored hash are one artefact. The hash of a corrected file is never the hash of the payload it was cut from. A clean file keeps every cue; only the canonical byte style is applied (UTF-8 without BOM, LF, no trailing blank line), the form the content hash has always described. The retried sibling of an archive (F-M387) and the hearing-impaired file are corrected the same way.

**F-M387 [D]:** **A quality gate judges a FILE, not a candidate.** A pack can carry several files for the same episode, and a verdict on the first says nothing about its sibling. Before the candidate is given up, the archive that is already on disk is asked for its next file — no request, no download unit — and the gates run again. Only when every matching file failed is the candidate counted as `rejected after fetch` and burned, and the reject line then says that the archive was exhausted rather than that one file failed.

**SDH is matched with SDH only.** A plain request never falls back to an SDH file and an SDH request never to a plain one. The filter compares the file's OWN `hearing_impaired` flag, never the pack header (which is often the opposite of its contents, F-M260). The two are different tracks, and swapping them silently changes what the viewer gets.

**F-M384 [D]:** **The ranking prefers a season pack over an equally good single file, and a cached pack over one it would still have to fetch.** Two sort keys sit in front of the text score, which itself is unchanged:

- `2` for a pack that carries this episode and whose archive already sits in the run or disk cache (free);
- `1` for a pack that carries it but must be fetched;
- `0` for everything else.

A pack without the episode never wins the preference.

Between two packs the text similarity still decides, and a matching release group still beats a foreign pack, because the preference is a rank and not a score bonus.

**F-M156:** **Missed refetch anchors:** an unhandled anchor is taken up by the next regular fire; the marker counts the claim, not the outcome. Missed slots do not stack.

**F-M58:** **Transient-overload 429 classification.** A `service_busy` 429 is server overload, not the daily allowance. The `PacingHandler` retries a bodyless 429 up to three more times. The first retry waits 5× the API pause, the second 25×, the third 125×. Only after the fourth 429 does the failure reach the caller and count as a strike (F-M1201). A `daily_limit` 429 from the upload side ends the run and schedules a quota-recovery fire (F-M238). The status code and the body tell overload from spent allowance. A login failure is classified rather than propagated. 404 and 403 are auth verdicts and fail closed at once. A 5xx or a non-JSON body after the retry budget ends the run as a transient overload and schedules the overload fire.

**F-M1206 [U]:** **The 429 retry ladder waits 5×, 25× and 125× the API pace before the first strike.** Operator instruction 28.12.2026, verbatim: "Und die 429 ladder bitte in vielfachen zu api rate limit 5x, 25x, 125x, first strike". The three retry waits are powers of five, replacing the previous 3×, 9× and 27× ladder (F-M1201).

**F-M64:** **Target-language change needs no reset pass:** each file stores the language list it was last searched under plus the timestamp (the stored language list). The due check compares that stored list against the current configuration, so a changed list simply makes affected files due again — no global reset run and no second bookkeeping row. Items already holding all new languages still skip without API calls.

**F-M183:** **Legible download run reporting:** the download run counts **queued** items as the denominator of its abort line; the progress counter runs over every item of the selected libraries. At run end one compact aggregate line (saved, no candidates, language not available, skipped with reasons, failed, processed/queued), so a run that searched and saved nothing is distinguishable from a run that did nothing without raising the log mode.

**F-M52:** **An incomplete search does not count as done.** If the search delivers no result (rate limit, server error, denied access), the run aborts; the item and all following stay due instead of counting as done with empty results.

**F-M89:** **An unwritable target directory skips the file and does not abort the run.** The reason stands per file in the log.

**F-M93d:** **For the match only the identifier that was actually sent counts.** If SubDL filters server-side on one identifier, its own second identifier is meaningless and may not sort out a matching candidate.

**F-M382:** **A subtitle cue below the visibility threshold is discarded, not used as evidence against the file.** That holds in both directions and happens before the checks and before the write, so that the state hash describes the file actually written.

### 4.1 Quality Gates — Download

The download chain runs against each candidate in score order, before the file is saved. F-M15 and F-M16 are the two gates both directions share.

**F-M44 [D]:** **Release match:** candidate release name scored against the local filename: release-group match > token overlap > download-count tie-breaker. Weights configurable (expert mode).

**F-M43 [D]:** **Runtime/FPS match with tolerance:**
**Stage 1 — pre-download (FPS):** SubDL provides `framerate`/`fps` per candidate. If set: difference > ±1 % vs. item FPS → candidate rejected. Missing → criterion skipped, no hard fail.
**Stage 2 — post-download (structure + runtime):** corruption check on the downloaded bytes (cue timings present, monotonically increasing, plausible durations), then runtime check of the SRT cue span against the item runtime. The window is a share of the item runtime with a fixed floor under it, whichever is larger. The share is the only setting of this check (default 12 %, `0` = the floor alone). The floors are fixed constants: 420 s = 7 min for a film, 240 s = 4 min for an episode, and an episode is measured with the episode floor, a film with the film floor; outside → discard, and the verdict names the effective window. A missing runtime metadata deactivates the criterion.

Concept decision: the window grows with the item, because a long film carries long credits, and an episode carries less of them than a feature. A subtitle that ends when the dialogue ends is complete, and one fixed number measured the credits of a short film and of a long film with the same ruler. The share never tightens the floor, and the check stays symmetric.

**F-M45 [D]:** **IMDB/TMDB match — HARD, with no switch.** Candidates are matched against item IDs, and an item with no resolvable id does not search SubDL at all: no id, no download.

**There is no such switch.** It was `Require IMDb/TMDb match` (default on, F-M45 until) and its OFF position ran a `film_name` search on a title **parsed from the release filename**. That is the defect it looks like: a filename-parsed title is a guess, SubDL matches it against its own catalogue. A wrong-year release with the same title passes the search and is fetched. The hard gate is the only position that stays correct on its own — so the option went, not the gate. The `film_name` branch in the search call is removed with it, and `_searchFnTitle`/`_searchFnYear` (the parsed-title state) went too.

**Two gates carry this, and both must stay.** The ladder's id-less branch returns before any search, and the item-level gate does the same for an item that arrives id-less *after* the ladder. The TMDb fetch needs a tmdb id to begin with, and a directed fire never runs the ladder.

**F-M50 [D]:** **ONE setting, TWO effects: how many candidates per language are searched, and how many the downloader may pull before it gives up** (page label: *Auto-Sync attempts and max. download/search limit*). There is no second setting ("Max candidates per language") — the two knobs described one intent and drifted. The walk's cap was checked before the correction budget and counted the same attempts, so at equal defaults the cap always fired first and the budget could never trigger.

With the Auto-Sync **on** the limit counts only **fits** the walk could not resolve, never gate rejections (F-M320). With the Auto-Sync **off** there is no fit and no verdict, so the walk pulls N candidates through the active quality gates and keeps them at 50, 51, 52 … `0` = no limit, in both modes. Fixed with it: the "correction hunt abandoned" break fired on the **first** candidate of every language whenever the Auto-Sync was off.

**The same language verification runs here verbatim** (F-M15), on the downloaded bytes, with its own per-direction switch.

**F-M295 [D]:** **Drift gate — cue vs. speech: does the subtitle hold ONE offset, or does that offset MOVE?**
Decodes the audio, derives speech islands from the frame envelope, anchors each cue to the last island start before it, and compares the model "one offset" against "two offsets split at a candidate cue" by their marginal likelihood (Bayes factor). Recursion left and right finds further boundaries. Two switches: **analyse** (report only) and **reject**; both default off.

**What it decides — and what it refuses to:** a direction plus a span. A drifting file has NO valid single offset, so a correction value printed here would be read as an instruction and would be wrong. The gate therefore never emits a shift.

**Failure posture:** no ffmpeg, unreadable audio, no speech, or too few cues → the gate reports "did not run" and the file passes, like every other gate.

**F-M331 [D]:** **A spent allowance acts like the download switch.** *"API limit or download limit full, downloader does not even start."*

**Rule.** A direction whose allowance is spent is switched off for that cycle exactly as the download switch being off does it: the queue is **not filled** and the **run does not start**. No queue entry, no run, items stay due, and the direction still writes its own row. Both allowances are checked: the file-download counter (50/day) and the search allowance the search phase needs before any candidate exists.

**The verdict is the dispatcher's.** The seeder fills queues, reads a flag and owns no quota logic; the dispatcher probes **once per cycle, before the download seed**, and only when the cycle covers the download direction. The read is the quota inquiry, which consumes no allowance.

**An unreadable counter is NOT a verdict.** A failed quota read returns null and the cycle proceeds as before — the usual fail-closed posture is deliberately not taken here.

**F-M46 [D]:** **Overall selection:** one best candidate per (item, language) by combined score from F-M43–F-M45 — the best CORRECTED one where a correction can be proven (F-M318/F-M319). No candidate passing → the language counts as "not available".

**F-M449 [D]:** **Machine-translated subtitles are off by default.** A subtitle of the translation account (SUBDL AI) is only loaded when the switch `Allow AI translated subs (SUBDL AI)` is set. The exclusion takes effect at the search result: such a candidate neither enters the ranking nor costs a download unit, and the SDH variant follows the same rule. The account is recognised by the uploader name; spaces, dots, hyphens and underscores fall away before the comparison, other names stay untouched. The run summary names the discarded count.

**F-M1076 [D]:** **The AI account filter holds a list.** SubDL marks more than one automated uploader with the same `Automated` badge. Measured 2026-12-29, the second badge holder is the official-source importer `Crunchyroll`; the API author is exactly `Crunchyroll`. The badge itself does not appear in the API, so the author name is the carrier. The filter of F-M449 therefore compares against a list of normalised account keys; a new automated uploader is one line in the list, while the ranking, the run counter and the switch stay as they are.

**F-M450 [D]:** **An observed defect is reported to SubDL.** If a pack delivers no data or a file fails a content check, the finding is reported in the same run; an answer without content is a finding too. A reported finding is never repeated, and a reported candidate is spent — it is not fetched again, because every further request costs a quota unit and can change nothing about the finding.

Reporting goes through the portal's report form, with the bare finding (pack identifier, release name, language, measured value) and the assignment to one of four categories (no subtitle, wrong release details, copied, other). For a pack it carries the name of the affected file, taken from the resolution of the archive and not from a guess, in both tracks (main and SDH). It also carries a sender line from product name, version and account name — never the login address. A pack without a report identifier is not reported. If the portal does not accept a report, it stays open and is retried in the next run; an accepted report is never repeated. The run summary names reports and deferrals. The switch `Report broken subtitles to SubDL` is on by default.

**F-M451 [D]:** **A refusal of the fetch is no defect of the upload.** What is requested is the archive — the only form that answers for every subtitle; the wanted episode is unpacked from it. An archive carries a fixed cache key from its identifier, so a season pack is fetched once per run. If the archive answers with `200` and carries nothing, that is the finding: no second request in another form follows. The single file is only requested when the archive itself was refused. Rejection lines name the HTTP status and the portal's error name instead of a guess. A subtitle is only reported when the response actually came with `200` and contained nothing — status and content length are recorded for that, and an archive without a matching file does not count as an empty answer. A lock of the daily allowance ends the run, it is never reported.

**F-M452 [D]:** **Only a version that passed significance closes a language pair.** A subtitle in the reserved original block (51–99) is the uncorrected fetch that a rejected alignment kept — it lies there *because* the file proved wrong. It therefore does not count as evidence: the pair stays open, the run keeps its N attempts, and a later candidate still has the chance to land as `01`. File names without a slot (written before F-M316) belong to no block and count as before. The rule applies only with alignment switched on. If Auto-Sync is off, nothing is ever aligned, every file lands in the original block — then the first fetch closes the pair, otherwise none ever would. So that the open pair does not pull the same bad release again every round, the run remembers the release when keeping the original. The marker skips it before every fetch and costs no quota. Only a real success — after sync or when the file was already good — clears the burned candidates; a kept original leaves them in place so the same release is not fetched again.

**F-M454 [D]:** **A pack is resolved via the episode, and the episode may also stand in the name as `Staffel.episode`.** The search runs with a file list, and the file that names *our* episode is pulled — never the first in the archive. Beside `S01E06`, `s01.e06`, `1x06` and SubDL's `S0106`, the bare form `6.10 …` applies; the API reports season 0 and episode 0 for such members, the episode stands only in the name. This form is checked last and read only at the name start, so that `DDP5.1` does not count as season 5 episode 1 and a resolution does not become an episode. The season named in the name decides, a deviating season yields no episode. If no file names the episode, nothing is written — better no subtitle than one of a foreign episode.

**F-M455 [D]:** **An empty fetch is no verdict — it is repeated once after ten seconds, and only the second empty fetch is a finding.** Therefore the run asks the same candidate again exactly **once** (ten seconds, no second attempt, no quota special path). Only when this attempt stays empty too is the finding reported — the only place where the two-failure rule still applies. A finding is thus still reported in the same run. A pack stays exempt: more than one member means a selection result, not a defective upload; **one** member is the file itself and therefore reportable. The statistics carry the accepted reports as their own row `Downloads: Broken subtitles reported` directly under the Auto-Sync row.

**F-M456 [D]:** **What was no fetch is no empty answer.** Every fetch attempt begins with a cleared verdict; if a candidate lies there before the first request, the log reads `no bytes (no request made)` instead of a status that stems from another candidate. A candidate that lies before the first request carries no foreign status. An empty answer is one only when it came with **200**; status 0 means: we did not ask.

**F-M457 [D]:** **Ornamental letters in the name are read before the episode is read.** Releases name their episode mark in stylized characters (`𝐒𝟎𝐄𝟏𝟎`, fullwidth forms); the mathematical alphanumerics and fullwidths are folded back to ASCII, then the four name forms apply. The folding is arithmetic and needs no ICU — a Unicode normalization throws under invariant globalization, which a Jellyfin host may well run. A **single-digit** zero in the season (`S0E10`) counts as a lost digit, the written `S00` stays season 0.

**F-M458 [D]:** **A statistics row is named so that the number stays in its column.** No row name is longer than `Downloads: rejected after being fetched` — the longest row the table already carries. Trimming happens at the name, never at the number.

**F-M459 [D]:** **The statistics' numbers end on the same vertical as the status columns.** Right-aligned in the value column alone is not enough: as long as the table is only as wide as caption plus number, its right edge lies where the widest caption ends. The table therefore spans the field, the caption column stays `max-content` and the value column is pushed to the right edge — a narrow device scrolls horizontally as before instead of squeezing the number.

**F-M460 [D]:** **The SDH path reports what it found.** The SDH fetch checks the same things as the main path — structure, runtime, bytes — and reports with the same categories, the same wording and the same switch. The finding is filed **on the spot**, not at the end of the language run. Nothing delivered stays no finding (F-M456), and an empty SDH fetch is likewise repeated once after ten seconds (F-M455).

**F-M461 [D]:** **Every fetch route writes its own verdict.** The v1 route (`dl.subdl.com/subtitle/…`, single file or archive) and the v2 route both record status, error name and length of the **own** answer. A rejection reason thus names the reason of this request, never that of another.

**F-M462 [D]:** **A measured verdict is filed where it was measured — not at the end of the language run.** At the end of the language run, cleanup happens only when **nothing** was saved for the language. A later hit leaves the previous candidate's finding untouched. The finding goes into the queue on the spot, and the `ReportedUtc` mark prevents the in-flight pass from filing it a second time.

**F-M463 [D]:** **The chosen file name goes into the fetch.** If a pack file does not name its episode in the name (`16 - Relevance.en.srt`), the resolution via season and episode does not find it. The fetch therefore receives the already chosen file name and takes exactly that entry; if it is missing in the archive, the episode search follows on the **same** bytes, and only afterwards is the archive loaded anew. An archive that already lies on disk is never paid for a second time.

**F-M464 [D]:** **A fetch carries its own verdict; a resolution happens once.** Every fetch returns status, bytes, error name and payload as one result; no consumer reads state that a later fetch can overwrite. An entry resolved once (name, season, episode) is passed on as identity and not read again from the file name at a deeper level. An archive is fetched via the route its file list comes from; the cache key is the archive's identity, not the route.

**F-M465 [D]:** **The upload follow-up hangs on a source that has one.** Concept decision: an upload run arms the follow-up appointment whenever a source with a postprocessing pass takes part in it — whether that run delivered subtitles, season packs or nothing at all. The count of uploads is not the criterion. The pass exists for the handle remap: SubDL hands out a handle while uploading, and only the pass brings the entry id beside it. A run that delivered nothing but containers therefore needs the pass exactly as much as one that delivered singles. A source whose upload switch is off, or which dropped out of the run, is not part of it and arms nothing; an appointment set from another place stays untouched. A user stop still cancels.

<!-- Bediener-Anweisung 11.11.2026: "nur bei > 0 uploaded anmahnen" — abgeloest am 26.11.2026. -->
<!-- Bediener-Anweisung 26.11.2026: "Sobald ein Upload laeuft der eine Quelle mit Postprocessing umfasst (aktuell nur subdl) soll das pp geschuled werden" -->

**F-M466 [D]:** **Season memo with fingerprint.** Per series, season, language and variant the built pack is remembered with a fingerprint over its members. The same fingerprint means the same pack: nothing is derived or sent again. A different fingerprint means a new pack. A row without a fingerprint falls back to the member comparison.

**F-M467 [D]:** **The series is resolved via its id, not via the convenience of the object.** If an episode does not carry its series (the pack phase reads a season as folder children), it is fetched via `SeriesId`; an access that cannot answer costs the pack phase nothing. Every per-file language check compares against the series' ids, never against the episode's.

**F-M468 [D]:** **Tracks are read via the id of the medium.** The per-file language check asks the media source manager with the entry's id; the object's own track list is only the fallback when this delivers nothing. A season read as folder children carries no media sources — its own list is empty and would deny every language.

**F-M469 [D]:** **A pack carries one release — even when the season lies completely on disk.** Only the release group that supplies all aired episodes is packed; if no group supplies the season, no pack arises, the single uploads remain. Files without a recognisable release form their own group and never win against a named one.

**F-M470 [D]:** **One circumstance, one row.** The scheduled follow-up job is shown exactly once — by its own row. The workers' status row no longer lists it; it names it only when its last run failed, because the reason would otherwise stand nowhere.

**F-M471 [D]:** **The archive is the one route.** A fetch gets the archive in full, places it in the files area and unpacks the wanted member from it — via the entry id, the only address route. There is no single-file fetch, no member link, no second address and no second shape behind the archive: a refused archive is the finding, and an entry without identifier is skipped and named.

**F-M472 [D]:** **A season pack immediately serves the remaining episodes of the same release.** If an episode comes from a season pack, the remaining episodes of this release that already stand in the queue in the same run are enqueued immediately afterwards and served in the same run. The archive already lies in the files area, so they cost neither a fetch nor a wait for their own round. Decisive is solely the entry that served the episode: its members are the release, a name comparison does not take place. Only the queue is re-sorted — an episode nobody enqueued stays untouched; completeness of the season is not required.

**F-M473 [D]:** **After the run Jellyfin learns of the new subtitles.** If a run ends in which subtitles were saved, the library is enqueued with the mode **search for new and updated files** — the same function the dashboard offers as "scan library" (`MetadataRefreshMode` and `ImageRefreshMode` = `Default`, no replace, no ForceSave). The notification is enqueued, not awaited; the run ends, the server works afterwards. A full database scan is not triggered; a dry run reports nothing because it writes nothing. Der Hand-over ist **kein Schalter** (Betreiberentscheidung 15.12.2026: „Jetzt als festes Feature, nicht mehr tooglebar"): Jeder Lauf, der etwas geschrieben hat, meldet es der Bibliothek — es gibt keinen Ausschalter mehr, und die Einstellung ist aus der Download-Registerkarte entfernt.

**F-M474 [D]:** **What costs nothing comes first — and a season pack before the single version.** The ranking of the candidates follows the price the run pays and the reach:

- <c>4</c> season pack with this episode, archive already in the files area (costs nothing and serves the whole season);
- <c>3</c> single version, archive already in the files area (costs nothing, serves this episode);
- <c>2</c> season pack with this episode, must be loaded (one fetch, whole season);
- <c>1</c> single version, must be loaded (one fetch, one episode);
- <c>0</c> pack without this episode.

The fetch is the scarce unit, so nothing is paid as long as something free lies there, and at equal price the pack covers the season. The ranking applies equally to the first choice, to the follow-up and to the HI variant; the text score decides only within a price tier. Whether an archive lies in the files area is checked via the entry id — via the address under which it is also loaded — not via the old single URL.

### 4.2 Dry Run — Download

**F-M277:** **The download dry run runs the search and the selection, and stops before the fetch — the search quota IS spent.**

It runs: the id quality gate (F-M151b), the searches (F-M241), the release scoring and ranking (F-M44), the FPS tolerance filter (F-M43), the skip of candidates QA-rejected in earlier runs (F-M50), and the choice of the best candidate per language.

It does not run: the file fetch, the quality gates of 4.1 (language verify, minimum cue count, runtime match), the file write, the download mark and the registry write.

The report names, per language, the chosen release with its score and its hearing-impaired flag; while the hearing-impaired switch is on, the candidate from the hearing-impaired pool is also named (F-M241). It stops at the candidate, not the file: a dry run fetches nothing, so it cannot know the byte size and never builds the F-M260 name's hearing-impaired marker.

The searches DO cost API quota, one per language set (two while the HI switch is on, F-M241); the GUI text must name both "without saving files" and "without API calls". Statistics stay untouched (F-M247).

### 4.3 Auto-Sync — Download

**Explained in `docs/AUTOSYNC.md`.** That paper carries the constants of the fit, the speech rule that keeps cues describing sound from voting, the gap and order rules between cues and the significance rules that decide when a correction is written. This section states the rules normatively.

#### 4.3.1 Der Textfit — die eigene Spur als Referenz

**Weg und Reihenfolge:** siehe F-M913. Gilt für jede Datei, die eine Untertitelspur trägt.

**F-M913 [A]:** **Die erste Referenz des Fits ist der erste eingebettete Untertitel — über seine ZEILENANFÄNGE, und ohne Rückgriff auf den Ton.** Betreiber-Anweisung 05./06.12.2026, wörtlich: „Dachte wir machen erst den first subtitle external subtitle fit ohne non speech cues mit signifikanz Bewertung wieder als Segmentmodell. Erst wenn das nix ist wird es ein audiofit." und „textfit mit t groesser 3. Audio nur wenn keine Textspur zum angleich da ist." Es gilt: **(a)** Vor jedem Tonvergleich wird die erste Untertitelspur des Behälters (`0:s:0`) als Text gelesen. **(b)** Ihre Musik- und Geräuschzeilen (Gewicht 0) zählen nicht als Sprechzeit — sie beschreiben den Ton und dürfen die Zuordnung nicht verschieben. **(c)** Der Fit vergleicht ZEILENANFÄNGE gegen ZEILENANFÄNGE: für jede Kandidatenzeile zählt der letzte Referenzanfang davor, und ein Anker HINTER der Zeile gilt nicht als Treffer. Eine laut/leise-Maske ist ausdrücklich unzulässig — sie wurde laut `DriftVerdict` schon einmal verworfen. **(d)** Die Verschiebung wird rekursiv geteilt, jeder Abschnitt erneut geprüft. Ein Schnitt entsteht nur bei mindestens 0,03 Gewinn; höchstens acht Stücke, mindestens 20 Zeilen je Stück, damit mehrere Werbeeinschübe passen. **(e)** Beweist die Textreferenz nichts (t < 3,00, zu wenige Zeilen), wird ABGELEHNT; der Ton wird nur befragt, wenn gar keine Textspur vorhanden ist. Seit F-M928 steht die Hürde bei 2,00, und eine Referenz, die keine Zeile bewegt, gilt als gute Fassung statt als Ablehnung. **(f)** Die Referenzspur kommt über den Extraktions-Cache (`ExtractedTrackStore`, F-M787). Bei einem Fehltreffer werden ALLE Spuren in einem ffmpeg-Aufruf gelesen und abgelegt; ein Einzelaufruf kostete 14,9 bis 30,2 s. **(g)** Eine Verschiebung über einer Sekunde muss die Passung belegen: mindestens 0,30 Gewinn. Darunter wird abgelehnt. Seit F-M928 liegt die Hürde bei 0,15. Brauchbare Anpassungen lagen bei 0,59–0,60, die Ausreißer bei 0,07–0,19. **(h)** Die Worker-Ampel nimmt ihr Feuer aus `recovery-fires.json`. Der Speicher blendet abgelaufene Termine aus, die Datei nicht; ohne Feuer zeigt sie den Stand des Laufs. **(i)** Beide Wege sind EINE Routine mit zwei Messarten: `SubtitleSync.SyncAsync` wählt den Weg, beide liefern dieselbe Verschiebung je Abschnitt, und derselbe Code schreibt die Zeilen. **(j)** Die Schlusszeile trennt die Messungen: `N fitted (X against the embedded subtitle, Y to audio)`. Gemessen in T547: Einzelfälle auf 0,00 s genau, Werbetreppe −1,00 / −3,00, vier Blöcke 351 von 352 Zeilen, fremde Folge abgelehnt.

#### 4.3.2 Der Tonfit — die gesprochene Spur als Rückfall, mit eigener Ablage

**Weg:** nur wenn keine brauchbare Textspur da ist. F-M912 regelt Spur und Ablage, F-M915 das Packen und das Aufräumen.

**F-M912 [A]:** **Der Tonvergleich liest die erste GESPROCHENE Spur, und ihre Hüllkurve liegt drei Tage in einer eigenen Datenbank.** Betreiber-Auftrag 05.12.2026, wörtlich: „Fitten am embedded ersten track mit signifikanzkeiterien und ignorieren von Sound beschreibungen / nicht gesprochener sprache in quelle und download". Zur Ablage: „Audosnyc Aufbereitung cachen für 3 tage 128mb ceiling". Nach dem ersten Entwurf mit einer Datei je Folge ergänzte er: „Eigene db für den audiofit cache". Es gilt: **(a)** `AudioTrackChoice.ChooseSpoken` wählt die erste Tonspur in Behälterreihenfolge, die nicht als Tonbeschreibung, Hörfilmfassung, Kommentar oder Geräuschspur gekennzeichnet ist (Titel oder Anzeigetitel). Die Sprachwahl nach dem Untertitel (F-M309, `Choose`) bleibt als Weg erhalten, ist aber nicht mehr die Vorgabe (`QaDownloadFitFirstTrack`, Default true). **(b)** Ein Kandidat, dessen Veröffentlichungsname ihn als Tonbeschreibung ausweist (`Audio Description`, `Hörfilmfassung`, das Kürzel `AD` als eigenes Wort), wird weder geholt noch synchronisiert — in der Hauptliste wie im HI-Korb. **(c)** Die Hüllkurve (ein Wert je 20-ms-Fenster, 16 kHz, Sprechband) wird EINMAL je Datei und Spur berechnet und in einer eigenen Datenbank `<Datenordner>/audio-fit.sqlite` abgelegt (Tabelle `audio_fit`, Schlüssel aus Pfad, Größe, Änderungszeit und Spur). Gültigkeit drei Tage, Obergrenze 128 MB; aufgeräumt wird beim Schreiben und im Database Refresh (erst Älteres als die Gültigkeit, dann der älteste Eintrag, bis die Summe wieder darunter liegt). Die Ablage ist fail-open: jeder Lese- oder Schreibfehler gilt als Fehltreffer. **(d)** Der Zustandsbestand wird nicht angefasst — ein Reset des Zustands lässt die Hüllkurven stehen, und ihre Sicherung wird nicht größer. Grund: der Tonvergleich kostete am 05.12.2026 im Median 22 s je Kandidat (min 14 s, max 73 s); eine Folge hat mehrere Kandidaten, und dieselbe Hüllkurve wurde für jeden erneut gerechnet. Gemessen in T546.

**F-M915 [A]:** **Die Hüllkurve liegt gepackt, und der Database Refresh räumt jede Ablage zusätzlich auf.** Betreiber-Auftrag 06.12.2026, wörtlich: „Aufräumen für alle caches zusätzlich in den db refresh. Audio cache in den db refresh. Hüllkurve zippen". Es gilt: **(a)** Die Hüllkurve wird mit GZip gepackt abgelegt (Kennung `SSAF0002` im entpackten Kopf); Einträge der alten, ungepackten Form bleiben lesbar. **(b)** Die Obergrenze misst die gepackte Größe, also den Platz auf der Platte, nicht die Größe vor dem Packen. **(c)** Der Database Refresh räumt alle Ablagen zusätzlich auf: Hüllkurven (Gültigkeit und Deckel wie eingestellt), Archiv samt Extraktionsspuren und die TMDb-Ablage. Grund: Aufräumen lief bisher nur beim Schreiben, eine Ablage ohne Zulauf hielt alte Einträge also beliebig lange. **(d)** Das Aufräumen ist fail-open: ein Fehler in einer Ablage bricht den Refresh nicht ab. Gemessen am 06.12.2026 auf der Testinstanz: eine echte Hüllkurve mit 70.104 Werten belegte gepackt 246.533 B statt 280.428 B (88 %), und der Refresh entfernte eine abgelaufene Zeile, während die frische blieb. Gemessen in T548.

**F-M916 [A]:** **Die Gewinn-Hürde gilt auch auf dem Tonweg.** Betreiber-Anweisung 06.12.2026, wörtlich: „Hürde auch auf tonweg". Eine Verschiebung über `AnchorFit.GainGateFromSec` (1,0 s) braucht auch dort einen Gewinn der mittleren Passung von mindestens `MinGainForLongShift` (0,30), sonst wird abgelehnt. Seit F-M928 sind es 0,15. Beide Wege nennen dieselbe Ablehnung in demselben Satz: `the shift of 20.00s is not backed by the fit (gain 0.08 < 0.30)`. Anlass: auf prod ging am 06.12.2026 eine Verschiebung von −20,00 s durch den Tonweg — die Suchgrenze selbst, t = +12,90, Passung 0,4875 → 0,5701, also 0,08 Gewinn. Der Textweg hätte sie abgelehnt. Gemessen in T549.

**F-M296 [D]:** **A fetched subtitle is shifted to the audio: by the ONE constant offset the detector measures while that offset is constant, and by a STAIRCASE — one offset per segment — when it moves (F-M300).**

The feature has two halves that must not be confused: **which** track the audio is read from, and **whether** the file is then moved.

**F-M297:** **As reference for the correction an audio track of the same language is preferred.** The unchanged original is preserved in both cases.

#### 4.3.1 Method — the audio track is chosen by LANGUAGE, not by stream order

**Rule.** Priority: **(1)** a track whose language equals the subtitle's language, **(2)** an English track, **(3)** the first track without a language tag, else the first track at all.

#### 4.3.2 Method — a constant offset is corrected, a moving one is corrected as a staircase

**The sign.** The correction is **minus** the detector's value — `srt_time − measured = synced`. The sign is measured, never assumed, and T111 drives both directions so a future flip fails loudly.

**The refusal names its cause.** A refusal carries which of its four conditions refused — no movement, not significant, worse value, below the threshold — and the numbers the decision was made on. The measurement survives the revert, so a refusal is never composed from values the revert has already zeroed. **Significance settles the class, not the score (operator).** No correction is deployed without `t > DeployZ`, and there is no such thing as a material score improvement without significance. An improvement under `DeployZ` is not sufficiently evidenced and hunts the next candidate, and so is a correction that is worse but not significantly worse. The score keeps exactly one vote, where it decides: a correction at `t > DeployZ` that would LOWER the score is refused as "worse". Nowhere else is the score consulted; it is reported so the operator can read it.

**Two classes, and the difference decides whether another candidate is fetched**: a correction that improves the score but cannot prove it is `gain not statistically proven (..) — original kept, next candidate` and is CANDIDATE-SPECIFIC. The reserved `9x` original stays and the pipeline pulls the next candidate (F-M318). `no proven gain` stays for the three shapes where the file really is the best there is — nothing had to move, the shift is below the floor, or the untreated file is SIGNIFICANTLY better (`t <= -2`) — and only those END the walk. The rejection check matches the `no proven gain` prefix exactly, which is what keeps the two apart.

**Applied to times only.** Text is carried through byte-for-byte, the cue count and cue order are unchanged, and the corrected file is written **canonical** (UTF-8, no BOM, LF, trailing whitespace trimmed) — the same form F-M185 establishes and the content hash describes. The fetched original is untouched by this: it keeps its own byte style inside the archive (F-M306), because that artefact is the uncorrected file.

**`I wanted files I change to be written normalized right away as well.` The former rule wrote the corrected file in the fetched payload's own byte style, which made the stored hash describe a byte sequence that existed nowhere on disk. The two agreed only because the normaliser happened to strip exactly what the style put back. Normalizing on the way out makes written bytes and hashed bytes identical **by construction**, so the correction and the hash cannot disagree.

#### 4.3.3 STAIRCASE — a moving offset is repaired segment by segment (F-M300)

**Rule.** When the detector reports `Drifts = true`, each cue is shifted by the offset of **its own segment**: the boundaries the detector already found divide the cue list, and segment *k* covers the cues from its start time up to the next boundary. The applied shift is **minus** that offset — the same sign the constant path proved by measurement (§4.3.2).

**The staircase is the ONE correction for a moving offset.** There is no second route: the audio is the only reference, and the segments the detector found are the repair.

**Order guard.** At a step the two neighbours move by different amounts. Where that would push a cue back across its neighbour's end — the case a player renders as stacked text — the previous cue's shift is carried forward. The guard is measured against the **previous cue's END**, and because the staircase **adds** its shift the bound is a **lower** one (`eff[k] ≥ eff[k−1] − gap + MinGapSec`, `MinGapSec` = 0.04 s). A gap already below the floor is not shrunk further: then the previous shift is carried forward unchanged. Demanding the floor everywhere makes the guard fire on nearly every cue and flattens the staircase into one constant shift while the step heights still look right.

**F-M305 [D]:** **A real-material score is taken against the AUDIO, never against a subtitle.** The synthetic episode T114 runs on puts the boundaries where the test put them, so it cannot fail on boundary placement — the decider on real audio. A real-material score is therefore required, and its yardstick must be independent of every subtitle: **the audio envelope itself**, the same input the correction reads.

The detector runs on it and the result is read as the **per-segment offset curve** — in sync yields offsets near zero and a small span, drifting yields several segments far apart. **A subtitle must not be the yardstick, because that makes the measurement circular:** a reference that itself drifts makes the result look better than it is. It may be used to **find** a defect, never as the number a requirement is accepted on. **The control run comes first:** the untouched material is measured before anything is corrected, and the **order-guard count is read with the result** (a guard firing on hundreds of cues flattens the staircase into one constant shift while the step heights still look right).

**F-M300 [D]:** **A subtitle whose offset MOVES is repaired segment by segment — one offset per segment, the boundaries the drift gate already found — instead of being left as downloaded.**

This supersedes the "a drifting file is only reported" clause of F-M296. The average describes no real state, so it must not be applied; the **segments** are not an average, they are the steps themselves. Constants, the speech rule and the significance rules: `docs/AUTOSYNC.md`.

**F-M302:** **A user-facing text must not contradict the code, and length plus a ban list cannot carry that.** A short sentence stating the opposite of the code satisfies a length cap AND a ban list. So T113 also matches the **refuted claims** — `cannot correct` / `can not correct`, `has no valid single correction`, `is only reported`, `never shifted`, `cannot touch` — across **every user-visible text node**: the section intros, the per-switch description blocks **and the switch labels**. A description-only scope misses a label. The list stays narrow on purpose: it names the refuted phrasings, not every mention of drift, because a check that fires on correct prose gets disabled.

**F-M303:** **The correction sections are ONE section, and it carries ONE switch.** One block, one switch, the automatic sync check, governing the ONE correction — and the block carries **no intermediate heading**: the switch is the entry point, not a heading above it. What the switch does sits in its **own** description block: the audio path of §4.3, constant as one shift and moving as a staircase. The audio track is chosen by language (§4.3.1) — not a choice the operator makes, so it carries no switch. **The behaviour stays.** The removed entries keep their defaults in the configuration file (the per-language track check `true`; the drift check and its rejection switch `false`), so an existing installation behaves as the page shows.

**F-M304 [D]:** **A switch switches the whole of what it names, and the page offers no switch for something that is simply right.**

**Rule — the switch governs every route that moves the file.** One visible switch, the automatic sync check, governs the constant shift (§4.3.2) **and** the staircase (§4.3.3) — every path that moves a file. A switch that does not switch what it names is worse than no switch.

**Rule — the absence of a removed control is asserted, not assumed.** A check that asserts only PRESENCE stays green over a stale checkbox left in the markup. The failure mode that matters is the other one. A leftover element access on an element that does not exist returns `null`, the next property read throws, and the throw aborts the whole load handler — every binding on the page dies although the surviving switch's own markup is present and correct. The check therefore asserts the absent ids (Drift-Prüfung, Drift-Ablehnung, die Prüfung der Tonspur je Sprache, die Anker-Synchronprüfung) are absent from the markup **and** from the inline script, and counts the section's checkboxes and fails unless there is exactly **one**.

#### 4.3.4 Order of operations, and what the database is told

**Order (user specification):**

1. fetch the candidate bytes,
2. **sync** — measure and, if the offset is constant, shift,
3. **normalize** (idempotent, F-M185) — the correction output is written canonical, so written bytes and hashed bytes are identical by construction,
4. **write two files**: the corrected `<base>.<lang>.srt` **and** the untouched original as the one-entry archive `<base>.<lang>.srt.unsynced.zip` (F-M306),
5. **register the hash of the CORRECTED subtitle.**

The hash describes the file that lies on disk and that later goes up to SubDL, so the duplicate guards (content check, sidecar upload check, rejection reason) keep seeing the truth. **A correction must never lift a duplicate guard** — had the hash been registered over the pre-shift bytes, every corrected file would have looked new and been re-downloaded and re-uploaded.

**Why the name sits AFTER `.srt`.** The sidecar listing is `Directory.EnumerateFiles(dir, baseName + "*.srt")` (F-M251). Against this pattern: a name ending in `.srt.unsynced.zip` is **ignored** (correct), while the swapped `<base>.<lang>.unsynced.srt` **matches** — and the name parser then reads `unsynced` as a language code, inventing a language. Jellyfin does not index such a name as an external subtitle track either, so exactly one new track appears per corrected file. The archive keeps the `.unsynced` part in its name for the same reason the name sits where it does: it is the artefact, and it stays recognisable.

**The original is kept on purpose, as an archive.** It makes the correction reversible without spending download quota again — and re-downloading may return the same drifting file. It is kept as the one-entry zip of F-M306 and nothing else; unpacking it is the operator's step. A failure to write it does not undo the corrected file; it is logged as a warning.

**F-M306 [D]:** **The untouched original is kept as a selectable sidecar in the reserved slot block, and is locked against upload.**

**Rule.** After a correction the pipeline writes the original beside the corrected file as a **loose sidecar** `<base>.<lang>.51.srt`, **numbered from 51 upward** to the first free number up to **99**. It carries the corrected file's language token and `.sdh` marker, and **no marker of its own**. The reserved block is **51–99**; the writer of *corrected* files stops at slot **49** (F-M315). With every reserved slot taken, **no original is written** and the pipeline refuses.

**The lock.** The original is registered like every other downloaded subtitle — a row booked as downloaded, keyed on the content hash of the bytes on disk. The content check counts every row **except `observed`** as known content and the uploader does too, so the seeder drops the file and the uploader returns `duplicate-content`. **Canonical** bytes (F-M296); both tracks share one helper under the automatic sync check (F-M304).

**F-M315 [D]:** **The slots 51–99 are reserved for kept originals; corrected files stop at 49.**

**Rule.** The naming rule carries the reservation as a pure property of the number: the reservation check is true for 51–99 and for nothing else. The target name — the name a *corrected* sidecar is moved to, and the name the downloader composes — never returns a reserved slot: it walks 1…49 and, when every one is taken, returns slot 1 so the caller's own existence check refuses the move. The target name search for originals runs **50…99** and returns **null** when all fifty are taken. Both blocks count upward on purpose — corrected from 1, originals from 50 — so a viewer reads the reserved number in the track list and tells the two kinds apart without opening anything (F-M316).

**Why the cap is not cosmetic.** Without it, the next corrected file of a language whose slots 1–49 are taken would be handed a name an original already occupies — the correction would overwrite the very file it exists to keep. The corrected writer therefore stops at 49 and returns slot 1 when the block is full, never a reserved number (F-M316).

**F-M316 [D]:** **The slot is always written, always two digits; it is the track order.**

**Rule.** `SidecarNaming.Build` composes every sidecar name as `<base>.<lang>[.sdh][.forced].<NN>.srt` with `NN` = the slot as `D2` (`01`…`99`). Slot 1 does not carry the bare name. The number stays the LAST name token, so the name parser reads it exactly as before — they accept one and two digits, so names written before F-M316 keep parsing and no migration shim exists. The track list therefore runs languages alphabetically and, within a language, `01`…`49` (corrected) before `50`…`99` (originals) — the order F-M315 reserves them for.

**Cost.** Names written before this rule keep their old form until they are renamed; the pipeline only writes new names, and nothing renames on disk by itself.

**F-M317 [D]:** **The slot encodes WHICH KIND the file is: aligned takes 01 upward, unprocessed 51 upward.**

**Rule.** A downloaded subtitle goes into one of two ranges: was it ALIGNED?

- **Aligned** (the fit applied a correction, or the fit is off and the file is the corrected artifact) → `<base>.<lang>.<NN>.srt`, `NN` = `01`, `02`, `03` … **upward**, its own counter.
- **Unprocessed** (the fit found the file **WRONG** — shift beyond the limit, first cue negative, too few cues — or the fit is off) → the **reserved block**, `50`, `51`, `52` … **upward**.
- **`no proven gain` is NEITHER** (F-M321): `01` **and** a byte-identical copy at `51`.

**"Regardless of whether a corrected version exists"**: an unprocessed file takes a reserved slot **even with no corrected sibling beside it** (F-M321).

The counters of corrected slots rise on the aligned path only; the unprocessed path writes once. Every reserved slot taken → the write is **refused** and counted. F-M315's reservation (51–99, corrected stops at 49) stands; GUI text must match the code (F-M302).

**F-M318 [D]:** **The download REPEATS until a candidate's correction proves itself, capped at the QA retry limit.**

**The rule.** A fetched subtitle whose correction the fit REFUSES does not end the walk. The pipeline keeps fetching lower-ranked candidates, up to **the number of download QA retries (default 3)** candidates refused by the fit (default 3, the same knob the QA-reject give-up already uses; `0` = no cap). It stops at the first candidate whose correction proves itself against the audio.

Only a verdict on the FILE justifies another download; a verdict on the AUDIO or the tooling ends the hunt (T131). Each refused candidate is still kept, landing in the reserved block as an unprocessed file (`50`, `51`, `52` … F-M317).

The repeat sits AFTER every other download gate (FPS, no-bytes, language verification, structure, min-cues, runtime). The walk's candidate limit still caps the total fetches, counting only fits the worker could not resolve, never gate rejections (F-M50); each budget has its own log line.

**F-M320 [D]:** **The QA retry limit bounds the FIT. No other gate gives up, and nothing closes a pair.**

**The rule.** The number of download QA retries (default 3) is the fit's budget — how many candidates may be fetched hoping for a provable correction (F-M318). Nothing else counts. A gate rejection (language, structure, min-cues, runtime, FPS, no-bytes) is **not** a budget: the candidate is discarded, counted among the rejected candidates, memorized by release id (F-M200, so it is never fetched twice), and the walk moves on.

Counters of failed runs (error counter and exhaustion check) and the two status counters do not exist (skipped counter and give-up counter); nothing closes a (item, language) pair. The QA counter is the record of burned candidates and nothing else. What bounds the work is the download budget per run (F-M50) plus the burned-release memory (F-M200).

**F-M321 [D]:** **A file the fit finds nothing wrong with is a GOOD file: it is written at 01 upward, its original at 51 upward, and the walk ends.**

**The rule.** `no proven gain` is not a failure — the deploy rule DECLINES to move the file, so the file as downloaded is the best version of that language. It is written as a **good file at `01` upward** (`<base>.<lang>.01.srt`, then `02` … F-M316), advances the **corrected counter** (the reserved block stays free for wrong files), and its **original is written too**, into the reserved block (`51` upward). "both original": BOTH carry the original subtitle, identical by construction because the reserved write REUSES the array sent to `01`. The walk **ENDS** there: no candidate can beat a file the fit found nothing wrong with (F-M318).

Only the deploy rule's OWN refusal counts: a refusal that says the file is **wrong** keeps the reserved range and the F-M318 hunt alive. `SubtitleSync.RefusalMeansAlreadyGood` tells the two apart on the exact `no proven gain` prefix. Both tracks carry the rule (F-M317).

**F-M322 [D]:** **The auto-sync has its own status row, the same words as every worker; and the statistics count only the alignments that really happened.**

The alignment's status is its own readout, in ONE place: a **row of its own** in the Workers list — `Auto-Sync`, kept as `WorkerRunRegistry.AutoSyncWorkerKey` — separate from Download, which cannot say whether anything was aligned. A second readout (a light under the download switch) is asserted ABSENT (T134). **The words and colours are the existing ones** (F-M268): `ok` green when it aligned something or was already in sync, `skipped` grey when switched off or nothing measured, `failed` red when the run failed and aligned nothing; a DRY RUN reports `skipped`.

**The statistics count successful auto-syncs only.** The row is `Downloads: Auto-Sync`, reading the fitted-to-audio figure, advanced ONLY where a correction was really applied; an already-good file (F-M321) does NOT reach it and keeps the already-good mark. The setting's label reads *"Automatically synchronize subtitle"*; its description names the file's own first embedded subtitle as the reference, the audio as the fallback, and the index rules 01/51. the postprocessing row is `Upl. Postproc.`.

**F-M323 [D]:** **The auto-sync is a WORKER of its own — it is handed the subtitle and hands back a status and its output.**

one entry point for both tracks (F-M307 kept). It returns the corrected text and a status; the **download run keeps writing the files and counting**. **Input:** subtitle as **decoded TEXT**; audio as a **file reference plus a stream map** (file path plus track map, e.g. `0:a:2`). **Output:** `Outcome(Status, Applied, Corrected, Reason, ElapsedMs, AlreadyGood, CandidateSpecific)`; `Corrected` is text — the worker writes NO file, files no slot, keeps NO counter.

**Six per-file statuses** (vs F-M268's per-RUN vocabulary): `ok` (moved), `already-good` (declined — F-M321), `disabled` (switch off), `refused-audio` (nothing about the file — F-M318), `refused-file` (about this file), `failed` (could not measure).

**Measurement (F-M310):** the stopwatch wraps the fit and reports its duration. **The row goes red for its OWN breakdown only** (`DownloadRunSummary.AutoSyncFailed`), never a refusal.

See F-M307, F-M310, F-M318, F-M321, F-M322.

**F-M324 [D]:** **The configuration page carries its JavaScript ONCE. There is no second page script, no second script route, and no page-script file.**

**The rule.** The page carries its JavaScript exactly once, inline in the configuration page. There is no second copy: no second page script, no second page-info entry, the resource registration and the API route `Plugins/SubdlSync/ConfigJs` are all removed. Five assertions of ABSENCE hold the state — no file beside the page, no controller, no registration, no resource, and the renderer present exactly once.

**What stands unchanged:** the renderer's FIELD must still be `s.FittedToAudio`, and the statistics endpoints must still declare the JSON data type (F-M216).

**F-M328 [D]:** **Every worker row reports only ITS OWN result; no row borrows a neighbour's sentence.**

**The rule.** A worker's light and its detail text are both derived from that worker's own evidence, and from nothing else:

- The cycle's **green** fallback states the DIRECTION's own detail, never the seeder's string.
- This holds at the level the rows are WRITTEN: the check reads the live endpoint and requires that no two rows carry the same detail, not merely that each field is non-empty.
- A direction that never reached the pipeline reports that.
- The direction's own detail is set **before** the cleanup may record a quota stop; a quota stop outranks a green one-line result.
- A **skipped leg does not overwrite a scan that ran this cycle.**

**A gated scan names only the directions it covered** — a hard `0` is never printed for a direction that was not asked. **The seeder row SUMS the cycle's legs**, so the download leg's numbers do not vanish.

The download tab's switch-block order and the row-level rule are asserted against source and the live endpoint.

**F-M329 [D]:** **The download tab reads in the order the cycle works: "Continue after daily limit", then "Follow-up rounds for downloads", then "Automatically synchronize" — all three above the quality gates.**

**The reason is the operator's own:**„automatically synchronized goes in download gui up right below follow-up rounds and both go below continue after daily limit."* The three controls render correctly in any sequence, so the rule is asserted as an **ORDER**, never as presence. A presence check passes on exactly the layout this rule exists to correct.

See F-M328.

See F-M216, F-M218, F-M323.

**F-M307 [D]:** **The offset is a piecewise-constant function of time, fitted by exact dynamic programming. Supersedes the recursive Bayes-factor gate (F-M295) and the staircase applied from gate boundaries (F-M300).**

**Speech** (§4.3.1): mono 16 kHz, band-pass **300–3400 Hz**, **20 ms** RMS frames; levels clipped at the file's **10th** and **90th percentiles** → the percentile value lies in **0–1**; dilate **0.30 s** (`SLACK`).

**Score:** a cue at shift `d` scores the mean `p(t)` over its shifted window; off-audio → **0**, excluded (T121). **161** shifts (**−20…+20 s**, step **0.25 s**) per cue.

**Fit:** maximise `sum(score) − Z·sigma·sqrt(cues)` exactly by DP over **`BLOCK_CUES = 40`** blocks; `Z = 1.0`; `MIN_SEG_FRAC = 0.12` of the file's cues, floor **40 cues**; a shift-**0** segment competes.

**Deploy (all must hold):** moved cues gain over `DeployZ = 2.0` standard errors (paired, moved cues only); file not worse; largest shift ≥ the minimum shift (§4.3.2).

**Scope:** language-neutral, times only, text byte-for-byte; below-zero clamped to **0**; no audio or speech ⇒ "did not run".

#### 4.3.5 Wie der Text gelesen wird — Zeichensatz und Schreibprofil (F-M931, F-M932)

Der Textfit steht und fällt damit, dass der Text richtig gelesen wird. Zwei Regeln tragen das: der Zeichensatz-Ersatzweg (F-M931) und das Schreibprofil der Geräuschregel (F-M932).

**F-M931 [A]:** **Untertiteldateien werden mit Zeichensatz-Ersatzweg gelesen: BOM, dann striktes UTF-8, dann die Codepage der Sprache.** Anlass ist ein Befund aus der Testbank: Seitenwagen aus der Bibliothek liegen häufig in cp1251 oder cp1250. `File.ReadAllTextAsync` liest UTF-8 und ersetzt jede ungültige Folge durch `U+FFFD`. Die Geräuschregel prüft auf Buchstaben und verwirft dann jede Zeile.

**(a)** Die Reihenfolge ist BOM (UTF-8, UTF-16LE, UTF-16BE), dann striktes UTF-8, dann die Codepage der Sprache, zuletzt eine Heuristik über cp1251, cp1250 und cp1252. **(b)** Die Sprache kommt aus dem Dateinamen (`.ru.srt`) oder vom Aufrufer. **(c)** Die Zuordnung lautet ru, uk, bg zu 1251. Dazu pl, cs, sk, hu, ro, hr, sl zu 1250, el zu 1253, ar, fa, ur zu 1256, he zu 1255.
**(c1)** Für Mehrbyte-Sprachen gilt ja zu 932, ko zu 949, zh zu 936, zh-TW zu 950, th zu 874 und vi zu 1258; alle übrigen Fälle nehmen 1252. **(d)** Reines ASCII und gültiges UTF-8 laufen unverändert durch; der Ersatzweg greift nur bei ungültigen Folgen.

Gemessen an einer russischen Datei mit 1.547 Zeilen in cp1251: als UTF-8 gelesen bleiben 31 Sprechzeilen, und der Textweg braucht 40. Gemessen in T562.

**F-M932 [A]:** **Die Geräuschregel „nur Großbuchstaben heißt Lautwort" gilt nur, wenn die Datei überhaupt Kleinbuchstaben benutzt.** Arabisch, Hebräisch, Chinesisch, Japanisch, Koreanisch und Thai kennen keine Kleinschreibung; dort verwarf die Regel jede Dialogzeile als Geräusch. Gemessen an einer arabischen Datei mit 1.407 Zeilen: 1 Anker.

**(a)** Beim Einlesen wird der Anteil der Zeilen mit Kleinbuchstaben gezählt. Liegt er unter 0,25, entfällt die Großbuchstaben-Regel für diese Datei. **(b)** Die Regeln für `♪`/`♫` und reine Klammergruppen bleiben, sie brauchen keine Schreibung. **(b1)** Auszeichnung zählt nicht mit: vor der Messung werden `<…>`-Gruppen entfernt, sonst kippen lateinische Schriftattribute das Profil. Gemessen an einer arabischen Datei: roh 27 Prozent der Zeilen mit Kleinbuchstaben, nach Abzug der Auszeichnung 0 Prozent. **(c)** Die Schwelle liegt in der Lücke zwischen den Lagern: gemischt geschriebene Sprachen liegen bei 96 bis 100 Prozent, Sprachen ohne Kleinschreibung bei 0.

Gemessen an der arabischen Fassung von Rocky Balboa (1.407 Zeilen): vorher 1 Anker, nachher 1.407, und eine gepflanzte Treppe wird exakt zurückgenommen. Gemessen in T563.

**F-M936 [U]:** **Ein westlicher Untertitel kommt mit seinen Umlauten an.** Gemessen am 09.12.2026 an einer deutschen Datei von subf2m.co (43.312 B, 195 Umlaute, cp1252): der Seitenwagen `…deu.53.srt` enthielt **195 Ersatzzeichen und keinen einzigen Umlaut**, während die Schwesterdateien in UTF-8 unversehrt blieben. Die Ursache war ein zweiter Dekodierer im Weg der Dateien: er kannte nur die Tabelle der nicht-westlichen Sprachen und ließ für alles andere `Encoding.UTF8.GetString` laufen, das jedes ungültige Byte durch `U+FFFD` ersetzt. Es gilt: **(a)** `DecodeSrt` dekodiert nicht selbst, sondern ruft `Api.SubtitleTextDecoding.Decode` — den einen Weg von Bytes zu Text, den F-M187 zusichert. **(b)** Für eine Sprache ohne Eintrag in der Tabelle gilt **cp1252**, die Vorgabe der Seite und von Windows, nicht verlustbehaftetes UTF-8; ohne Sprachangabe wird weiterhin nicht geraten (F-M536). **(c)** Region-Formen behalten ihre Zuordnung: `ar-SA` bleibt 1256, `zh-TW` bleibt 950, `pt-BR` fällt auf 1252. Gemessen in T562.

### 4.4 Season Packs — Download

This subsection records what the download side does with packs and why that binds the upload side. It introduces **no new requirements**; the normative sentences stand under the cited IDs.

**A pack is the cheaper source.** A pack candidate is preferred over an equally good single candidate: one archive body serves **all** episodes of the pack and costs one quota unit. A pack already lying in the disk cache stands right at the front (F-M384). When unpacking, the `hearing_impaired` flag **of the individual file** applies, not that of the pack header (F-M384). Which file is the wanted episode is decided by the member name (F-M454). Every unpacked file is booked as `downloaded` — exactly the provenance that later disqualifies it as pack material.

**What a dry run on the download side never reaches.** A dry run fetches no archive body, thus unpacks nothing and writes no file — the numbers it names are hypothetical, and it leaves no `downloaded` row behind (F-M334).

**The one direction that follows from this.** Every unpacked file is booked as `downloaded`, and exactly this provenance later disqualifies it as pack material at upload: if only one `.srt` of a pack comes from SubDL, the whole pack falls out (F-M397).

### 4.5 Download completion criteria

**Why a chapter of its own.** For the upload, "done" stood nowhere (chapter 3.4) — on the download side the counter-rule did stand in the code (`ArePositionsTerminal`: "the answer comes from the result rows instead of parallel settled rows"), but not in the specification. Not **what** a result row must be for it to count as a verdict, not what **no** verdict is, and not that the question is asked **per source**. Without that the same gap remains as at upload, only in the other direction: the episode comes back because nobody ever decided.

**F-M565 [U]:** **The download's completeness is derived from the result rows, not from a second stamp.** There are no parallel "settled" rows beside the result — one row says what happened, and from that follows "closed" or "open". The same lesson as chapter 3.4, other direction: a claim without evidence would again be a second truth.

**F-M566 [U]:** **The verdict space is total per (target language, source) — three verdicts, no more.**
*Delivered:* the own identifier and the own timestamp of this source stand at the track (`SubdlDownloadId`/`SubdlUploadedAt`, `TvSubtitles…`, `Moviesubtitles…`). *Deliberately rejected:* the site does not carry the language (F-M538), or it had no candidate after exhausting its search, or all its candidates failed the quality check — per source with reason. *Neutrally done:* the language already lies in the file or in the library; that is no statement about an endpoint and therefore holds for **every** active source.

**F-M567 [U]:** **No verdict without a decision.** Exhausted quota (429), network and write errors, failed fit, aborted cycle and `deferred` are **no** verdicts — the language stays open and is asked again in the next cycle. A verdict is only what would still be true on the next run.

**F-M568 [U]:** **The inquiry order does not break completeness.** If the first source delivers, the language counts as done, and for the second source "already present" is the neutral verdict (F-M566). Otherwise the second source would have to keep asking forever although the language is present. Conversely: a source that was **not asked**, because it is switched off or not configured or does not carry the media kind, is **not active** (chapter 3.4/F-M560) and holds nothing open.

**F-M569 [U]:** **A season pack delivers the language for its episodes.**
A pack closes the language for the source on every episode it really contains. Episodes the pack does not contain stay open. The known blocker (the filler delivers no text for episode 1, S02 only 3 of 24 episodes) is thus **no** completeness case but a pack case, and is reported as such, not booked as "done".

**F-M570 [U]:** **One inquiry, two callers — and the status says per source what is missing.**
The enqueuer and the run's head call the same function, `IsDownloadCompleteFor(file, quelle)`, as at
upload (F-M563). The status line names **per source** the open languages, not a sum: "tvst: DE missing,
mst: —, SubDL: DE, FR". A sum over sources is the answer that was already wrong once.

**F-M1048 [S]:** **Die Download-Warteschlange führt Plätze, nicht Jellyfin-Objekte.** Dieselbe Frage wie F-M1047, eine Ebene tiefer: `items = CollectItems(...)` hielt die ganze Auswahl als `List<BaseItem>` und arbeitete sie über den Lauf ab, weil die Warteschlange sie selbst mutiert (`RemoveAt`, `InsertRange` für Pack-Nachzügler). Gemessen am 15.12.2026: der Aufbau der Liste hob den Working Set von **719 auf 845 MB**, rund 126 MB für 2.765 Folgen; danach blieb er über den Lauf flach. Es gilt: **(a)** Der Platz ist ein `QueueSlot` aus Kennung, Serien-Kennung, Staffel, Folge, Name und Anlagedatum — dazu das Merkmal `WithoutIds`, das die bisherige Zweiteilung trägt. **(b)** Das Objekt wird je Durchlauf über `_libraryManager.GetItemById` geholt und mit dem Durchlauf freigegeben; ein Eintrag, den die Bibliothek nicht mehr kennt, fällt aus der Warteschlange, statt den Lauf zu beenden. **(c)** Der Pack-Nachzügler vergleicht Staffel, Folge und Serien-Kennung aus dem Platz — er braucht das Objekt dafür nicht. **(d)** Reihenfolge (LIFO nach Anlagedatum), Zähler und Fortschritt bleiben unverändert. Gemessen in T630.
