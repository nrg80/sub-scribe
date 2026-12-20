## 14. Tests of the test discipline itself (§19)

**T242:** "5xer" are no upload candidates (F-M519), in the suite `endpoints`: `IsOriginalSidecar` refuses the slots **51**, **52**, **50** and the variant with `sdh` marker and slot **99**, while the corrected block (**01**, **49**, without slot) remains a candidate. The candidate list from `FindLooseSrts` then contains **no** entry from the original block. **3 checks**, all in the suite `endpoints` (179 → 182).

**T243:** The interface shows the tvst family as **one** source with **one** switch per direction (F-M520), in the suite `gui-structure`: in both tabs stands exactly one box (`TvstUploadEnabled` or `TvstDownloadEnabled`) and **none** of the four old address boxes. Heading "tvst" exactly once, and one sentence names both addresses and "TMDb decides". Saving writes **both** address fields (`tvstUp`/`tvstDown`), loading reads the effective state of both. **8 checks**, all in the suite `gui-structure` (318 → 326).

**T244:** The tvst family logs its inquiries (F-M521), in the suite `endpoints`: the inquiry line names method and path **without** query, and the answer line repeats the path with identifier. `SiteTrace.Answer` reads as `HTTP 200, 3 hit(s)` or `no answer, 0 hit(s)`. Both clients carry a `DebugTrace` event and `LastStatus`, and **both** pipelines hang on it (`_tvClient`/`_msubClient` on download, `_tvstClient`/`_msubClient` on upload). **5 checks**, all in the suite `endpoints` (182 → 187).

**T245:** The series list is fetched once per run (F-M522), in the suite `tvsubtitles`: two `ShowsAsync` calls yield **one** inquiry and the same list. An **empty** answer is not stored (two calls, two inquiries). After a **real** `AddShowAsync` the plugin database falls (list, POST, list = **three** inquiries, so that the new number is seen). **3 checks**, all in the suite `tvsubtitles` (76 → 79).

**T246:** The download writes the tvst series number (F-M523), in the suite `tvsubtitles`: a search over the page images of Sample Series reports `LastResolvedShowId` = **512**. A following search for an unknown title sets it to **null** (no leftover value). The download pipeline uses `SetTvstShowId` for writing, reads the stored value beforehand via `TvstShowIdAtPath` and is covered by `!_config.DryRun`. **3 checks**, all in the suite `tvsubtitles` (79 → 82).

**T247:** The cycle's fault path logs the exception with stack (F-M524), checked in the suite `counts`/`spec-doc` environment via the source text of `ScribeEventDispatcher.cs`: the site `_logger.LogError(ex,` stands there, and `MarkCycleFailure(ex.Message)` before it is preserved. **1 check**, suite `endpoints` (187 → 188).

**T249:** The source badges (F-M526), in `gui-structure`: each of the six SubDL-only controls carries `src-subdl` in its surroundings (window around the control, because on number fields the badge stands in the label **before** it). The three CSS classes are present, and the text reads `SubDL only`. `src-tvst` occurs **once** (only as a class, no badge set: there is no tvst-only case). **10 checks** in `gui-structure` (321 → 331).

**T251:** Leniency when reading foreign numbers (F-M528), in `seasonpack`: a hit with `"season": 1.7`, `"episode": "3"`, `"episode_from": 99999999999`, `"framerate": 1e3` and `"download_count": {"n": 5}` does **not** throw, and delivers 1 / 3 / `int.MaxValue` / 1000 / 0. The source text goes via `JsonAnomalies.GetInt`, and the batch catches `FormatException` per hit. **F-M529:** the hit is discarded (`LastRejectedByFormat++`, `LastJsonMismatches = befund`) and the number reaches the closing line via `summary.RejectedCandidates`. **12 checks** in `seasonpack` (203 → 215).

**T252:** The field-shape table (F-M530), in `seasonpack`: a documented entry, including `"fps": "23.976"` as text, yields **0** findings. An entry with `"season": "3"`, `framerate: 23.98`, `"hi": "true"`, `author: ["a"]` and `unpack_files[0].season = 1.5` yields **5**, each named. `unpack_files` as text instead of array is a finding instead of a crash. The identity (id, release name, language) is readable from the entry, so that the finding names its sub. **9 checks** in `seasonpack` (215 → 224).

**T253:** The report text (F-M531), in `seasonpack`: five lines, first line `Metadata format mismatch.`, second names attribute with documented and received shape, third the sub with release name and language, fourth empty, fifth the origin. Category `wrong_release_info`; and the text contains neither `because` nor `please`. **5 checks** in `seasonpack` (224 → 229).

**T254:** The field-shape check of the remaining answers (F-M532), in `seasonpack`: movie block reports `imdb_id` as number. The quota answer reports `search.limit` as text and `downloads.used` as decimal (nested, path in the finding). An entry of the own list reports `subtitle.id` as text, the upload answer reports `subtitle.subtitle_id` as text, and a finding from the movie block reaches the same reporter (`OnMismatch`). **5 checks** in `seasonpack` (229 → 234).

**T254b:** The stub in the upload tab (F-M534), in `gui-structure`: `<h3>tvst</h3>` no longer occurs in **either** of the two tabs (before, the same place checked it for **exactly one**). Same check number (338), only the expectation turned.

**T255:** Robustness and report path of the tvst site (F-M533), in `tvsubtitles`: a documented entry yields 0 findings; unknown language code, `WEB-DL` as rip and a season/episode outside 1–22 / 0–100 each yield one finding, an empty rip **not**. The report text goes via `/report_bad.php` with `sid` and `message`. **7 checks** in `tvsubtitles` (82 → 89), plus **1** in `reporting` (82 → 83: the label no longer names a source, and the old wording must not come back). Plus in `gui-structure`: the report switch no longer carries a source badge and reads `<span>Report broken subtitles</span>` (**2 checks**, 336 → 338).

**T256:** The order flush → detach (F-M535), in `reporting`: in the pipeline's source text `FlushReportsAsync(summary, ct)` must stand **before** `_api.DebugTrace -= OnApiTrace` (**1 check**, 83 → 84).

**T257:** Legacy code pages on fetch (F-M536), in `packretry`: the same SRT line as **cp1256** (Arabic) with `ar`, as **cp1251** (Bulgarian) with `bg` and as **cp1253** (Greek) with `gre` yields the **readable** text each time and no `U+FFFD`. The same cp1256 bytes **without** language indication still yield `U+FFFD` (nothing is guessed). A **UTF-8** payload with `ar` stays UTF-8, because strict UTF-8 applies first. **5 checks** in `packretry` (128 → 133).

**T258:** The client on every tvst inquiry (F-M537), in `tvsubtitles`: `SiteClientQuery` is `sub-scribe-` **plus** the running assembly version. `WithClient` appends `?client=` to a URL without query and `&client=` to one with query; **every** `HttpRequestMessage` build in the client goes via the helper (`ziel`). And a real search call via the client shows `client=` in the incoming URL. **5 checks** in `tvsubtitles` (89 → 94).

**T259:** The own language set per site (F-M538), in `endpoints`: `AnyUploadSourceStillWants` filters series and movie address each via their **own** table. A language not carried ends as `Skipped("second-source-no-language")` with its own plain text, and the tables are really separate (Hindi on neither site, Arabic on both). **3 checks** in `endpoints` (188 → 191).

**T260:** The early exit for done entries (F-M539, neu gefasst durch F-M904), in `endpoints`: er steht **vor** der Extraktion, er fragt **nur die Spur-Ebene** (`OpenPositionsFor` je eingeschalteter Quelle), die Paar-Frage ist aus diesem Tor verschwunden, und ein Schalterwechsel öffnet den Eintrag weiterhin. **4 checks** in `endpoints`.

**T261:** The queue asks the plugin database per pair and per source (F-M540), in `endpoints`: `IsUploadedTo(mediaHash, mapped, hi, quelle)` replaces the counting heuristic, the page is asked for its language, untagged tracks and loose `.srt` keep the entry open. **3 checks** in `endpoints` (194 → 197); the existing F-M499 check was pulled onto the new place.

**T262:** The exit for files with only discarded tracks (F-M541), in `endpoints`: it stands **before** `FfmpegTools.ExtractAllAsync`, checks all positions via `EmbedRejectedReason`, and the line stands once per file. **2 checks** in `endpoints` (197 → 199).

**T263:** *(Stillgelegt am 20.12.2026 mit der Suite `storex`: der Betreiber will keine unnoetigen Funktionen, und die Suite lief seit dem 12.12. nicht mehr.)* The TMDb answers in the plugin database (F-M542) — as a **runtime** check in `storex`, not as a source-text search. Unknown question without answer, answer in the same process, answer **after a restart** (new context, empty plugin database). The series switch as part of the key, the stored non-hit as a real answer, a 200-day-old id answer and an 8-day-old non-hit as expired, and the cleanup removes both. **8 checks** in `storex` (35 → 43).

**T264:** The memos in the tvst client (F-M543) in `tvsubtitles`: a synthetic season 9x01–9x05 with a counter per inquiry: the episode page is found, the same question costs **no** second inquiry. A later episode of the same season costs **2** instead of 5 again. After `InvalidateSeasonPages` the client reads the season list anew exactly once, the headings not. **4 checks** in `tvsubtitles` (94 → 98).

**T265:** The media kind at the file header (F-M544) in `endpoints`: the header reads it from the item (`Episode`/`Movie`), and an unknown type keeps `null` and thus the cautious reading. The dry run stays at exactly one place without media kind. **2 checks** in `endpoints` (199 → 201).

**T266:** The wiring of the TMDb plugin database (F-M545) in `endpoints`: the attachment stands at exactly **two** places (RecreateDbContext and the getter `SharedDbContext`), and the plugin database fetches a missing context itself. **2 checks** in `endpoints` (201 → 203).

**T267:** The queue per source (F-M546) in `endpoints`: the seeder carries it (`UploadBySource`, `UploadTodoSources`, entry per source), and the run limits its sources per item (property, field, `QueuedForSource` in the source list **and** in the gate). Nothing is omitted without a report, and the scan row breaks down the numbers. **4 checks** in `endpoints` (203 → 207).

**T268:** The limits (F-M547) in `endpoints`: the `PacingHandler` sits in **both** HTTP chains and **inside** (every attempt counts). The pause comes **after** the answer and has 0.5 s default, 0 disables it, the transfer rhythm hangs on `itemUploadedThisRun` (exactly one call site), and the download search no longer pauses before the inquiry. **5 checks** in `endpoints` (207 → 212).

**T269:** The download rhythm (F-M548) in `endpoints`: exactly **two** pause places, both **after** the deposit (comment anchor per place), no pause in the 400-character window before the fetch any more, and no pause in the window around the dry-run path. **3 checks** in `endpoints` (212 → 215).

**T270:** The sources per item (F-M549) in `endpoints`: the item carries them as names and the seeder sets them. The distributor builds the card **from the queue** (exactly two calls: after the merge and after loading), the assignment from the scan is gone, and a missing indication falls back to "all sources" instead of guessing. **3 checks** in `endpoints` (215 → 218).

**T271:** Stamp and source name in the log (F-M550) in `endpoints`: the upload row names the answering source (`QuellName(result)`, set in the chain, field on the result). No stamp in upload/download/seeder starts with `[SubDL` any more, and an unknown source is called `no source answered`. **3 checks** in `endpoints` (218 → 221).

**T272:** The source in the download row (F-M551) in `endpoints`: the `SAVED` row carries `{Source}` and fills it from `cand.Provider`, and both HI rows (own version and as main track) carry it from `hi.Provider`. **2 checks** in `endpoints` (221 → 223).

**T273:** The refresh on merge (F-M552) in `endpoints`: a known item gets the seeder's fresh source list, and an empty answer overwrites no known one. **2 checks** in `endpoints` (223 → 225).

**T274:** The header question of F-M554 in `endpoints`: the pipeline passes the real tracks along, and the mark applies only if every present track is done (the fallback without positions remains). **2 checks** in `endpoints` (225 → 227).

**T275:** The TMDb plugin database of F-M555 in `endpoints`: the handler exists and stores or reads, it touches only `api.themoviedb.org`, the key carries no `api_key` and the prefix `url:`, and it sits in **both** HTTP chains. **3 checks** in `endpoints` (227 → 230).

**T276:** The shared loose subtitle rule from F-M556 in `endpoints`: it exists as `SidecarsNeedWorkFor` and is called by both places (no second copy any more), and the header skips only on `!seitenwagenOffen`. **2 checks** in `endpoints` (230 → 232).

