## 12. Tests of the data model and persistence (§14)

**T17:** Two streams of the same language keep independent verdicts (F-M197)

**T18:** A higher schema version disables writing and is never rewritten (F-M195)

**T19:** A renamed or moved loose subtitle stays one row; different text stays two (F-M199)

**T49:** Replaced by F-M283. The refresh REPORTS open required files and writes nothing: there is no download mark left to drop (F-M234/F-M283)

**T57:** Replaced by F-M282/F-M283. A vanished `.sdh.srt` is an open pair on the next ask, with no invalidation step (F-M240, F-M283)

**T79:** The subtitle datum is the pair — a variant is a different datum from its regular file, and a variant file still proves its language (F-M282)

**T90:** One coverage reader feeds the pipeline, the seeder and the refresh, and splits the two search pools apart: only the variant is open when only the variant is missing (F-M282/F-M283)

**T91:** A forced subtitle is a datum with its own flag, observed in both areas, and it never covers its language (F-M284)

**T92:** The refresh backfills the forced flag on rows written before the field existed, from their own names (F-M284)

**T93:** `hi` and `forced` are three-valued — a legacy row reads back as `null` and claims nothing, a fresh write states `false` explicitly (F-M285)

**T94:** A forced subtitle is observed but never uploaded — the loose-file path asks its deliverability check and skips it, the embedded path drops it via the dialogue check (F-M284)

**T95:** A media container rewrite re-states the forced disposition and is REJECTED if it did not survive, so a language-tag write can never silently turn a forced track into the film's dialogue (F-M284)

**T173:** The `packs` table keeps what it promises (F-M390).

**T236:** A row without a business key is not appended, and a refused append does not make the plugin database unwritable (F-M514), driven on real plugin database files, not only on the source text.

The incident's call (`Registry.MarkDownloaded(contentHash, mediaHash: null, …)`, i.e. `MarkSidecar` → `EnsureMedia(null)`) **does not throw**, creates **no** media row (row count unchanged, no row with an empty `Id`) and writes the loose subtitle row with an empty media hash. `Media.Upsert` with `Id = null` **and** with `Id = ""` is refused without throwing and without a row.

Afterwards the plugin database keeps writing: the seeder and upload rows of the `WorkerRunRegistry` read **from the file** as `ok`. A deliberately poisoned change tracker (appending a media row without an id past the set, as EF Core 10 leaves it) is **repaired** on `SaveChanges` (no throw). The change set before the save survives (detail `ueberlebte die Reparatur` read from the file). The repair is therefore no silent data loss.

On the source text: `EnsureMedia` takes `string? mediaHash` and writes nothing without a hash. The shared set refuses keyless entries in `Upsert`, `Update(IEnumerable)` and `InsertBulk` (three guard sites). `SaveChanges` is overridden and names `Unexpected entry.EntityState` and `ChangeTracker.Clear()`. `MarkSidecar` takes `string? mediaHash` and normalises to the empty value, and the film line no longer claims a save (`ist Film {Id} — {Note}`, the old wording `gespeichert.` gone). **10 checks**, all in the suite `endpoints`.

**T277:** Completeness per source from chapter 3.4 in `endpoints`: the access verdict is a `file` row of the mark matrix per source (`CompleteSubdl`/`CompleteTvSubtitles`/`CompleteMsub`/`CompleteSignature` stood at `media` until schema 18, F-M668). The signature stands beside it as `Fingerprint`. `IsCompleteFor`/`MarkCompleteFor`/`SignatureOf` exist, and "done" demands stamp **and** the same signature. The settlement `SettlementFor` reads rejections along (`x.Status == SubtitleStatus.Rejected`), and the header sets the stamp only after `offen.Count == 0`. Header and single-rower ask the same question (`IsCompleteFor`). **4 checks** in `endpoints` (232 → 236).

**T334:** *(Stillgelegt am 20.12.2026 mit der Suite `storex`: der Betreiber will keine unnoetigen Funktionen, und die Suite lief seit dem 12.12. nicht mehr.)* The mark matrix as the ONLY truth.

Build, takeover of the old stock and the laying down of the broad columns (F-M667/F-M668), in `storex` against a **rebuilt old file** (full plugin database, then the matrix table removed, the broad columns re-created and filled, marker reset to 17). **Before**, the file carries 5 normal tracks, 1 HI track, 2 media with access stamps and 2 packs **only** in the columns, and the table `source_matrix` does not exist. **after opening**, **11 marks in 7 pairs of source and kind** stand there (subdl/track 4, tvsubtitles/track-hi 1, moviesubtitles/track 1, one file mark each for the three sources, subdl/pack 2). Two tracks of the same language are **two** marks at their positions (2 and 3) with **their own** timestamp and **their own** ids (`SourceId`/`UploadId`). The loose subtitle carries the fixed position −1.

The HI track is its own row with its own source and own id, a source without a stamp gets **no** file mark. And the rejected pack stands there with reason, date, fingerprint and pack id (without verdict), the accepted one with verdict and member fingerprint. **The old columns are GONE** — checked via `PRAGMA table_info` across all four tables (nine track columns, four media columns, six pack columns), while all 6 track rows and the loose subtitle remain. **every mark exists exactly once** (row count = number of keys, 11). **exactly ONE** backup file lies beside it. It is demonstrably the file **before** the run (marker 17, marks still in the broad columns), the marker stands at **20** afterwards, and a **second** start does not take over again (same row count, same number of backups).

**One mark per position:** the neighbouring position of the same language stays open although the other is closed (F-M669). **No fallback:** the track mark comes from the matrix; if the row is removed, the source is **open**, for track, file and pack, because there is no old column any more that could answer. Plus the **format switch** (F-M637): a file under the predecessor name is converted, its matrix is filled, its old columns are gone, and **no** second backup arises (F-M638). 24 checks, all in `storex` (62 → 86). **F-M670 adds 15 checks** in the same run: in the rebuilt old file there are additionally the old table `source_marks` (three rows: one covers an existing mark, one carries a mark that exists only there, one points to no owner row). And the id column `SubdlId` (three values, one of them without a counterpart in the broad columns).

After opening the **table is gone**, the **column on `embeds` and `sidecars` is gone**. The two id values and two old marks (of them **one new**) are in the matrix, the row without owner gets **no** matrix row, every identifier stands **exactly once**, and the run reports 0 conflicts. Plus the path **20 → 21** on a real 20 file (matrix filled, no broad column, but both remnants there, marker 20). Marker 21, table and column gone, the real identifier **replaces** the self-assigned mark (`own:…`) and the timestamp remains. A mark from the old table stands there with id and time, **one** backup, a second start without a second backup. **39 checks**, all in `storex` (62 → 101).

**T335:** *(Stillgelegt am 20.12.2026 mit der Suite `storex`: der Betreiber will keine unnoetigen Funktionen, und die Suite lief seit dem 12.12. nicht mehr.)* The four levels with their own identifiers (F-M671, step A), in `storex` against **rebuilt old files from their OLD DDL** — columns and keys exactly as schema 17 or 20/21, the rows by hand. **The build is the test:** an old file does **not** arise by renaming or copying the new tables. That would create artifacts (a primary key `PackId`, a missing `Id`) that never existed in a real file of that schema.

Checked is the result: 44 `media`/315 `embeds`/13 `sidecars`/4 `packs` of a 17 file become **44 `file`/315 `track`/13 `sidecar`/4 `pack`**. Every track and every loose subtitle gets **one** number from the number circle of its file (per file unbroken 0…n−1, no doubling, no reuse). `FfmpegIndex` yields the pack index for embedded tracks and **−1** for a loose subtitle. Every file and every embedded track of a pack carries its `PackId`, a loose subtitle carries **no** `PackId` column, and `OriginId` survives the takeover.

The four old tables are **gone** afterwards, the marker stands at **22**, **exactly one** backup file lies beside it, and a **second** start does nothing (no second backup, no second run). Plus the path **21 → 22** on a file that already carries the matrix. **20 checks**, all in `storex` (101).

**T336:** *(Stillgelegt am 20.12.2026 mit der Suite `storex`: der Betreiber will keine unnoetigen Funktionen, und die Suite lief seit dem 12.12. nicht mehr.)* The four levels and the three source tables since schema 23 (F-M672…F-M677), in `storex` against real old files. Identifier shapes `[xxxx]`/`#yyyyy`/`#yyyyy#zzz`/`#yyyyy&zzz`, one number circle per file across track and loose subtitle, `pack_track` with foreign keys, `upload`/`reference`/`badapple` with a subject column, no foreign identifier outside `reference`/`badapple`, `source_matrix` and `rejected_candidates` gone after the ascent, `OriginId` without loss of value into `reference`. Ascent 17→23 and 22→23 with exactly one backup and a second start that does nothing. **15 checks**, the last for the source neutrality of `badapple` (also a non-numeric identifier such as `download-3234-2-en` beside a SubDL number).

**T337:** *(Stillgelegt am 20.12.2026 mit der Suite `storex`: der Betreiber will keine unnoetigen Funktionen, und die Suite lief seit dem 12.12. nicht mehr.)* The member in the bad download (F-M679), in `storex` against a real schema 23 file. `badapple` arises in it from the OLD DDL (three-part key, no `Member`), one row with reason, finding, report state and write time.

After opening, the table carries `Member` (13 columns), and the row stands there with `Member = ''` and unchanged reason and finding. `ReportState`, `Written` and `ReportedAt` are **copied along** and not newly derived. The marker stands at **24**, **exactly one** backup file lies beside it, and it is the state **before** the run (`PRAGMA table_info` finds no `Member` there).

Afterwards: two rows that differ **only** in the member both exist (the key contains it). A second report of **the same** sub stays one update (three rows instead of four), and a row with member is re-read unchanged via its key. A **second start** does nothing: no second backup, no second row.

Plus the path **22 → 24**: a plugin database from schema 22 carries no `badapple` at all. The table arises freshly WITH `Member` on the ascent, one backup, afterwards `file.PackId` and `source_matrix` are gone. **15 checks** in `storex` (116 → 129).

**T338:** The matrix "source × form × language × direction" (F-M681), in `matrix`: **96 cells** are really driven. 3 sources × 4 forms (single non-HI/HI, pack non-HI/HI) × 4 languages (EN, DE, FR, ES; in the plugin database ENG/GER/FRE/SPA) × 2 directions.

The cell count is computed (3 × 4 × 4 × 2 = 96) **and** counted: every cell exactly once, no duplicate cell key, no check without cell. The plugin database is **real** (production writer in a `ScribeDbContext` in the temp directory). Per cell stand the identifier forms (`#yyyyy`, `#yyyyy#zzz`, `#yyyyy&zzz`, `[xxxx]`, no double mark), language and HI on **pack and track** (the file carries neither of them, checked by reflection, and no pack), IMDb **and** TMDb on file **and** pack. The evidence per direction (`reference.DownloadSourceId` in the engine's form, `upload.Source`+`UploadedAt`, own submission identifier). The membership in `pack_track` (and its absence for the single sub). The comment field from the **real** body (`BuildUpload`/`BuildSeasonPack`, `BuildUpload` for msub) against `UploadComment` without plugin version, and refusal/bad download (open verdict; `badapple` with source, identifier and `Member`). The suite measures the source itself against fixtures where there are some: tvst (en/fr) and msub (en).

DE/ES and SubDL run **without** HTTP, and that is stated in the report. moviesubtitles.org carries no seasons: its 16 pack cells check the source (empty season search, rejected SeasonPack ticket, no row) instead of staying silent. **678 checks** in `matrix` (0 → 678).

**T339:** The plugin ↔ source engine boundary (F-M682), in `sources` — the suite MEASURES the boundary instead of describing it, and speaks with no source thereby. **The engine side:** under `Sources/<Quelle>/` there lies exactly one file per source (three adapters, counted). None of them names `Data.` or `Pipeline.`, none the plugin database or an identifier builder (`ScribeDbContext`, `SourceStore`, `ContentHashRegistry`, `ScribeIds`, `MarkKind`, `PackEntity`, `PackKey`, `OwnUploadId`), and none builds one of our marks (`[xxxx]`, `#yyyyy`, checked at their shape). **The flow side:** none of the 28 files in `Pipeline/` and `Data/` names an engine namespace or an engine class; the flow builds the registry and passes the context into it. **The registry:** every engine file is explicitly built in `SourceRegistry.cs`, and the registry does not scan (no `GetTypes`, no `Activator.CreateInstance`, no `IServiceProvider`). The **real** registry delivers three engines in the order `subdl, tvsubtitles, moviesubtitles`: the values the plugin database carries in its source column. Every engine names key and display name, `ByKey` finds each and invents none, and each maps `DEU` onto its code (`DE`, `de`, `de`). The capabilities are right (SubDL via id and with packs, tvst via the name, the movie without pack and without report path).

 **The contract:** exactly **four** public methods (`SearchAsync`, `FetchAsync`, `SendAsync`, `ReportAsync`, counted, without the accessor of the property) and exactly **two** properties (`Capabilities` and `Fields`, methods and properties counted separately). The search request carries all twelve details about the title, and handle, pack membership, member name, comment, target, members and foreign identifier stand in the jobs. The context carries HttpClient, logger, timer and archive cache, and the six normalized faults stand in the contract. **No own HttpClient:** no file under `Sources/` creates one. **The one wiring point:** `PackSlotSources()` asks the registry (`_sources.PackSlot()`), the two hard-wired names have disappeared from the slot question, and the answer is unchanged: without the tvst upload switch `subdl`, with it `subdl, tvsubtitles`. Also the REASON why a source is outside comes from the registry (`PackSlotExcluded()`), not from a name comparison. **27 checks** in `sources` (0 → 27).

**T340:** The settings per source (F-M683), in `sources` — the suite speaks with no source (no HTTP, no upload; the only check value is an invented key in the temp directory, and it is only compared, never output).

**The contract:** four public methods as before and exactly TWO properties (`Capabilities`, `Fields`), counted separately, so that a new property does not pass as a fifth job.

**The transition:** from a configuration with key and account, the first run writes exactly one file per source under `sources/`. The key and the account read from the file are the previous ones (compared, not output). The file carries `schema 1` and its source key; a second run writes nothing and leaves the bytes unchanged.

**The files:** three different paths `<key>.json`, each source reads its own. A copied file does NOT apply to the other source (it names its key); the file's permissions are 0600.

**The endpoint:** one entry per source in registry order. Every declared field arrives in declaration order, with label, kind and mandatory flag, and no field is invented (4/1/2 fields). The defaults are the clients' addresses (`https://api.subdl.com`, `https://www.tvsubtitles.net`, `https://www.moviesubtitles.org`); the check key stands NOWHERE in the serialized answer, only `gesetzt: true`. A write to one source leaves the other sources' files byte-identical, and an empty secret field leaves the deposited value standing. An unknown field is rejected. After writing, a NEWLY built engine reads account and switches from the file.

A broken file makes exactly one source unconfigured (plain-text note, the others keep running), and this source refuses the search with a reason instead of going to the network. No secret field carries a default. The routes stand as `GET Sources` and `POST Sources/{key}` and hang on `LocalAccessOrRequiresElevation`, not on `AllowAnonymous`. **20 checks** in `sources` (27 → 47).

**T341:** The diagnostics (F-M684), in `sources` — the suite claims nothing it does not measure: with a collecting logger, the LEVEL of every line, and the counters in the plugin database; no network access, no upload (every job ends before the first inquiry). **The level (source text):** the line per record in the plugin database stands as `LogUtil.Debug(… "file upsert"`, and every search stamp line in the tracker stands at Debug (there is no `Detail` line in the tracker any more). The mark lines (`embed`, `sidecar`, `subtitles uploaded-complete`) stand at Debug, and the API pairs of both directions stand at Debug. `LogUtil.Debug` writes with `LogDebug`, while the `LogMode` switch (`mode >= LogLevelMode.Debug`) is preserved.

 **The four jobs:** search, fetch, send and report each produce at least one line with `[Sub Scribe-Q]` and the job name; the line is a REAL debug line (`LogLevel.Debug`) and still carries the `[D]` marker; "no search basis" and "field rejected" stand visibly at `WRN`. **The counters:** two searches count two fetches and two jobs; the endpoint names the numbers per source including the last fault; the live channel counts an inquiry and a 2xx answer as a page with time, a 429 as its own failure with reason. An unreadable settings file produces a log line AND a counter, and only for its source. **The summary line:** a line `[N] SubDL: 5 Aufrufe, 0 Seiten, 3 Fehler, 0 s (5 Aufträge)`. **No secret value:** none of the collected lines contains the check key, although it stands in the file. **20 checks** in `sources` (47 → 67).

**T342:** The one outcome of both directions (F-M685), in `sources` — the suite measures at the contract and at fixtures of the real source answers, it speaks with no source.

(a) `SourceOutcome` has **exactly four** values in the order Accepted, Rejected, Busy, Failed (`Enum.GetNames` counted).

(b) `SourceSendStatus` and `SourceReportStatus` no longer exist (searched by name in the assembly, not in the comment), and `NoVerdict`/`Deferred` no longer occur in the source text of `Sources/` (**0 hits**). `Failed` remains, because it is a value of the NEW outcome.

(c) A 429 answer yields `Busy` with `RetryAfterSeconds > 0` (SubDL fixture with reset time) and is explicitly **not** `Failed`, while a 429 without a stated wait time yields `Busy` with `null`. (d) A login answer (401 at tvst, 403 at msub) yields `Failed`.

(e) "duplicate … already published", "already-uploaded", "season must be 1..22", "Film nicht hochladbar" and "could not be served … cookies disabled" yield `Rejected` **with the source text as reason** (five cases, wording compared).

(f) The acceptance (`{"success": true}` → client `Ok`) yields `Accepted` including submission identifier, "thank" likewise, on both site adapters.

(g) Send and report carry **the same** outcome type (`Outcome` of both answers is `SourceOutcome`, the set of types has cardinality 1), and report counts into the same counters.

(h) `RetryAfterSeconds` stands as `int?` on the outcome, neither of the two answers carries a `SourceFaultInfo` field, and search/fetch keep `Fault`.

**The shell and the counters:** a "busy" answer counts `Busy` (2 jobs → `Busy = 2`) with `Errors = 0`. The WRN line names outcome and wait time (`beschäftigt: 30 s warten, nächster Versuch ab …`), the debug line says `→ beschäftigt (30 s)`, and the summary line carries "busy" as its own item with the stated wait time. No network, no upload, no credentials in any line. **21 checks** in `sources` (67 → 88).

**T343:** Search and fetch across the four jobs (F-M686), in `sources`. On an **identical** fixture the suite runs the old path (client or endpoint directly) and the new one (via the engine) and compares the result sets without speaking to a source.

(a) SubDL: the same candidates in the same order by handle, language, HI, release name, pack, season/episode, `EntryId`, `ReportId`, `Address`, framerate and fetch (comparison line by line). The member list of a pack travels along completely (name, season, episode and the HI mark of the SINGLE file). An entry without identifier does NOT drop out but gets the address handle (`u:`).

(b) SubDL fetch: **byte-identical** bytes from the archive, the same file name in the pack, the same foreign identifier and a content hash over exactly these bytes at status 200.

(c) tvsubtitles.net: the same entries (identifier, HI mark, release name, order) from the captured pages, and on fetch the same bytes, the same file name and the same identifier.

(d) moviesubtitles.org: the same entries of the movie page (identifier, release name, order), no packs, and the identifier of the plugin database is that of the entry. No network, no upload, no credentials in any line. **11 checks** in `sources` (88 → 99).

**T344:** Send and report across the four jobs (F-M687), in `sources` — per case the suite runs **both** paths via the same fixture handler (old path = client or endpoint directly, new path = job) and compares them. (a) The **inquiries** — method, path and body field by field, the random multipart boundary replaced from the Content-Type. (b) The **reading** of the answer in the three classes from which the plugin database effect follows (closed / rejected / open). Twelve send cases. SubDL single and SubDL pack each accepted / rejected / busy (429) / failed (500), tvsubtitles.net single and moviesubtitles.org single likewise. Per case the same body (series number, season/episode, language, rip, group, comment, member files, release list, `is_full_season`) and per case the prescribed outcome (`Accepted` → closed, `Rejected` → rejected, `Busy`/`Failed` → open).

 Six report cases: SubDL and tvsubtitles each accepted / busy / failed with the same body (targetType, nId, reason, comment) and the same outcome; moviesubtitles.org has no report path and answers `Failed` without a single inquiry. The one deviation found is recorded as its own check: a 200 answer with "could not be served" or "could not be uploaded" previously meant "uploaded" (only the status counted) and now means "rejected" (the source's sentence decides, F-M685). Two guards keep the comparison honest: no inquiry goes to an address that is not a fixture, and every inquiry hits a path the fixture answers. Otherwise two empty bodies would stand against each other. No network, no upload, no credentials in any line. **53 checks** in `sources` (99 → 152).

**T345:** The sources section (F-M688), in `gui-structure` — the suite reads the page and checks what it DOES, not what it claims. The section exists exactly once, stands as a real `<h3>` in the `general` tab (a block outside would appear under every tab) and its cards come from the endpoint (`GET Plugins/SubdlSync/Sources`, loading on page build, writing via `Sources/<key>`). In the drawing block stands **no** source name, neither `subdl` nor `tvsubtitles` nor `moviesubtitles`.

All six field kinds (`text`, `url`, `secret`, `number`, `switch`, `choice`) occur in it. The number carries `min`/`max`, the choice its `options`, `help` stands under the field and `required` is noticeable on the field. The page reads `visibleWhen` from the schema (`field.visibleWhen`) and evaluates it on every typing and toggling (listener on the card). A secret carries **no** `data-value` into the DOM, only its state "set"/"not set", and an empty secret field is not sent along; an invisible field is likewise not sent along.

The button is called "Save", writes exactly one source (`Sources/<key>` per POST) and does **not** call `updatePluginConfiguration`. The state is "active"/"off" from `configured`, and the capabilities stand as pure display without input, selection or checkbox. After saving the card is refilled from the answer and names the written fields, and a rejection appears in the plain text of the answer on the card.

The three old SubDL fields (`Username`, `Password`, `ApiKey`) have disappeared from the page, and the page no longer writes `config.Username`/`config.Password`/`config.ApiKey` either. The page's collective save is still exactly one call. Plus the counter-check outside the suite. The page ran against a rebuilt DOM with an answer of the endpoint (three sources, all six field kinds, `visibleWhen` on `account`), and 28 checks were green. Among them: the appearance of the account on typing, the empty secret cell, the body of a card save, the refill after writing and the 400 display. **25 checks** in `gui-structure` (335 → 362).

**T346:** The translation of the endpoint spelling (F-M689), in `gui-structure` — four checks: the page carries `subdlSourceWert`/`subdlSourceAntwort`; the painter takes the translated answer (`payload.quellen`) and no longer reads the raw key `payload.sources` anywhere; the write path also goes through the translation. And the translation functions are **driven** with `node` against a real endpoint answer (two sources, "active" and "off", all six field kinds in order, `visibleWhen` on `apiKey`, `gesetzt`, capabilities, tempo 500, language chart `DEU`→`DE`), the result compared field by field. If `node` is missing, the check fails with a reason, not silently. **4 checks** in `gui-structure`.

**T347:** The English interface in the Endpoints section (F-M690), in `gui-structure` — two checks: the heading is `Endpoints` (and `Quellen` no longer occurs), and the card's own words are `on`/`off`, `Save`, `set`/`not set`, while the condition value in the schema is language-neutral `"set"`. **2 checks** in `gui-structure`.

**T348:** The direction switches in the source's file (F-M691), in `sources`. **19 checks**. Every engine declares the directions it can serve (moviesubtitles without upload), and they stand first with the defaults download on / upload off. The file carries them. `ReadFlag` reads them without a schema (missing file, missing field and foreign file give `null`, not "off"). The file beats the old value in both directions, and without a file the old value answers as before. The addendum writes today's value exactly once without touching a stored value or the access.

**T349:** The page no longer carries its own direction switches (F-M691), in `gui-structure`. **3 checks**. The upload and the download tab carry no checkbox `*UploadEnabled`/`*DownloadEnabled` and point to **Endpoints** instead, and saving this page no longer writes the old fields (otherwise every click in another tab would reset the directions). The family sentence (Series go to tvsubtitles.net, films to moviesubtitles.org, TMDb decides) stays in both tabs, because it says where a submission goes, not whether it takes place.

**T350:** The address is no longer a field (F-M692), in `sources`. **3 checks**: no engine declares `baseUrl`, no card holds a field of the kind `url`, and **no engine compares the address from the file with the build's constant any more**. The third check came after the deploy of 12.3.8.3: there, on every call of the endpoint, `names the address „"` stood three times in the log, because the comparison read the default value of a field no longer declared. The expected list of fields moves along (tvsubtitles carries only its two directions).

**T351:** The sparse card (F-M692), in `gui-structure`. **3 checks**. The characteristics are ONE text of at most three words (upload, report, packs) instead of a row of checkboxes, a secret field carries a placeholder instead of an empty box and **no** dead `is="emby-input"`, and the card no longer draws an address field.

**T352:** The four capabilities as switches (F-M693), in `sources`. **4 checks**. The badges are exactly upload/download/packs/report in that order (moviesubtitles only the download, no access field in the row). `packsEnabled`/`reportEnabled` at `false` take the source out of the pack slot and off the report path. The season ZIP switch arrives from the file, and what the file does not say stays at the old value.

**T353:** The season ZIP switch of tvsubtitles (F-M693), in `tvsubtitles`. **2 checks**. With the switch off the season page is not fetched and no ZIP is loaded (only the single path of the episode page), and the single path still delivers hits, none of them from a pack. Driven against a handler that counts inquiries per kind.

**T354:** The card stays sparse and operable (F-M693), in `gui-structure`. **4 checks**. The characteristics row is gone and the badges carry their own switches, a badge field is drawn exactly once, the save button carries `raised button-submit` like the other buttons, and every `SUBDL_SOURCE_*` identifier the page uses is also defined on the page. The definition of `SUBDL_SOURCE_CAP_KEYS` dropped out while a function still read it. `node --check` was green, the card stayed empty in the browser.

**T355:** The three accesses of the SubDL card (F-M694), in `sources`. **2 checks**. The card carries `apiKey` (secret), `account` with the label **Email** and `password` (secret) in that order, and e-mail plus password from the file then stand at the client the run uses: the file beats the old value (`alt@example.org`/`altes-passwort` becomes `konto@example.org`/`geheim-123`).

**T356:** The Download and Upload tabs no longer describe a source (F-M694), in `gui-structure`. **2 checks** (per tab): neither the note about the cards nor the family sentence stands in the markup. Checked is the markup of the tab, not the JavaScript block, because a comment in the script is not text the operator reads.

**T357:** No field without a question (F-M695), in `sources`. **1 check**: moviesubtitles no longer declares a field `access`, and no other engine carries one; the expected list of fields moves along (this source carries only its download switch).

**T358:** The save button is an upgraded Emby element (F-M695), in `gui-structure`. **2 checks**. The button arises via `subdlSourceButton('button','emby-button')` with `createElement(tag, { is: isName })` and carries `raised button-submit emby-button`, and fields, checkboxes and selection of a card arise the same way (`emby-input`, `emby-checkbox`, `emby-select`). A subsequently set `is="…"` is not upgraded by the browser.

**T359:** Checkboxes stay clickable and the kind stands on the card (F-M696). **3 checks**: `gui-structure` proves that fields, checkboxes and selection are **not** upgraded (no `subdlSourceButton('input'` / `('select'`) and carry their Emby class. The card header builds its characteristic via `subdlSourceServes` from `servesSeries`/`servesMovies`. `sources` proves the declaration itself (subdl = series and movies, tvsubtitles = only series, moviesubtitles = only movies).

**T360:** A card talks little (F-M697), in `sources`. **1 check**: no description of a field is longer than 40 characters; the message names the longest.

**T361:** The order for any number of sources (F-M698), in `sources`. **4 checks**. A stored list `moviesubtitles,subdl,tvsubtitles,unbekannt` gives `MovieSubtitles, Subdl` for a movie and `TvSubtitles, Subdl` for a series (the family is resolved, the unknown key drops out), a list with only `subdl` appends the family, and without a list the old two-value setting applies. Plus `endpoints` (the pipelines read `SourceOrder.Sequence(_config, …)` instead of the old two-value setting) and `gui-structure` (order on the General tab, no two-value box, rows from the answer, the list is saved and `DownloadOrder` derived from it).

**T362:** The card header names the name once (F-M699), in `gui-structure`. **1 check**: no `subdl-source-key` element in the card header any more, the key hangs on the name as `title`.

**T363:** The light stands under the heading (F-M700), in `gui-structure`. **1 check**: the card header no longer carries a `subdl-source-state` element, the light sits in its own row (`.subdl-source-state-row`) directly after the header.

**T364:** Without a stored list the order shows the old setting (F-M701), in `gui-structure`. **1 check**: both preassignments (`tvsubtitles,moviesubtitles,subdl` and `subdl,tvsubtitles,moviesubtitles`) stand in the page, and the fallback is bound to `if (!liste)`.

**T365:** What a card says about a field (F-M702, F-M745). **4 checks** in `sources`. A help text is one line, with no line break. No help text is longer than 80 characters. An address travels only as a pair of link word and address, and that address is `https`, with its link word standing verbatim in the line. The ban on help texts was lifted by the operator: "too much talk" meant short, not silent. The check therefore guards the limit instead of the silence. Everything else of F-M702 — no placeholder, no `set` line, the light as the summary — is checked where it stood.

**T366:** The order stands under Endpoints (F-M703), in `gui-structure`. **1 check**: the block `SourceOrderBlock` lies in the section between the heading `Endpoints` and `Media files`, **before** `SourceCards`, and no longer in the General tab.

**T367:** A secret field carries neither a placeholder nor a `set` row (F-M702), in `gui-structure`. **1 check**: `set — type to replace` and `subdl-source-secret-state` do not occur in the page, but `input.placeholder = ''` does.

**T368:** The kind of a source and its light arrive (F-M704), in `gui-structure`. **3 checks**: the capabilities list stands **once** and names `servesSeries`/`servesMovies`, a secret answers the condition of another field with `set`/`not set`, and every row of the order carries kind and light.

**T369:** Only the movement is saved (F-M705), in `gui-structure`. **1 check**: the body arises from the difference, `nothing changed` stands ready as a message, and the old call that always sent all fields no longer occurs.

**T370:** Light, arrows, required mark, dot pattern and feedback (F-M706), in `gui-structure`. **5 checks**. The light stands only in the order (no `subdl-source-state-row`), the arrows hang on `margin-left: auto`, the card builds no `Required` mark, the secret field sets `••••••••`, and the feedback names `on`/`off` per moved switch. Check F-M700 moves along (it demanded the row in the card).

**T371:** Endpoint order without media kind, light centred (F-M707), in `gui-structure`. **2 checks**: the heading reads `Endpoint order`, a row no longer builds a `subdl-order-tag`, and the light stands via `flex: 0 0 3.2em; text-align: center` in its column. Check F-M704 (c) moves along: it demanded the kind in the row.

**T372:** Feedback and light (F-M708), in `gui-structure`. **3 checks**: the message builds `<Beschriftung> on|off` and chooses `fail` with ✖ on switching off, the light of the order reads `participates` and is redrawn after saving, and the lamp on the tab strip is redrawn from the same answer while the open tab stays open.

**T373:** Every switch has an effect (F-M709), in `sources`. **9 checks**: with all switches on, three sources and both pack sources run in the slot; `downloadEnabled=false` really switches moviesubtitles.org **and** tvsubtitles.net off without dragging the other source along. `packsEnabled=false` takes SubDL out of the slot and names it as the reason; `reportEnabled=false` takes the report path; `uploadEnabled=false` switches the tvst upload off.

**T374:** The block names only its name (F-M710), in `gui-structure`. **1 check**: the sentence "Asked in this order" no longer occurs in the page.

**T376:** moviesubtitles.org declares both directions, the upload is off (F-M712), in `sources`. **2 checks**: the field `uploadEnabled` with default `false` beside `downloadEnabled`, and the badge row of the card reads `uploadEnabled, downloadEnabled` (before only the download).

**T377:** A quota takes only the one source out of the run (F-M713), in `sources`. **5 checks**. No `_stopRun` in the download path any more, `MerkeQuelleTot(Subdl)` in the 429 branch, `continue` instead of `return` on failure of the main search, `SourceAllowed` with `_quellenAus` and the end of "stopping upload run early" in the upload path.

**T378:** Every failure reason takes only the affected source out (F-M714), in `sources`. **2 checks**: "upload stopped" (403) and "run stopped" (hourly budget) no longer occur in the upload path, and both replacement messages name the rule in plain text.

**T379:** A timeout takes the source out for the rest of the run (F-M715), in `sources`. **1 check**: the timeout branch of the upload enters the source into `_quellenAus`, names F-M715 and lets the other source continue.

**T740:** A silent source ends only its own part of the run (F-M1170), in `endpoints`. **5 checks**. The audited send turns a client timeout into an answer with reason `timeout` and puts the source on the run list, and that list is cleared at the start of a run. The title ladder ends at once and closes nothing. The run stops only when every active source is out, and a pack whose account list stays silent keeps its id unknown instead of ending the run.

**T743:** Die Marken eines Titels kommen aus einer Abfrage (F-M1173), in `endpoints`. **4 Pruefungen**. Die gebuendelte Ladung filtert ueber den Praefix des Medien-Hash, der Markenleser fragt zuerst das Fenster, ein Schluessel ausserhalb des Praefixes geht an die Datenbank, und der Scan schliesst das Fenster auch im Fehlerfall.

**T741:** A composed key is searched as two columns (F-M1171), in `endpoints`. **4 checks**. The set carries a pair expression beside the translated one, the lookup splits the key at the last separator, both source tables are registered with the pair form, and the reader asks that lookup first.

**T380:** A vanished row does not end the cleanup run (F-M716), in `seasonpack`. **2 checks**: `DeleteMany` skips `EntityState.Deleted`, and `SaveChanges` catches the `DbUpdateConcurrencyException`, ticks the row off as done and repeats the write.

**T381:** The repetition after a vanished row runs in a loop (F-M717), in `seasonpack`. **2 checks**: `RetryAfterVanishedRows` is called, and the loop (`runde <= 200`) writes one row per round with count and round number.

**T382:** TMDb stands as the first light (F-M718), in `gui-structure`. **1 check**: the five status rows lie in this order inside `#ScribeStatusBox`.

**T383:** The pack switch belongs to the source and means both directions (F-M719), in `seasonpack`. **3 checks**: the configuration field has dropped out, the upload page carries no checkbox, and `UploadPipeline` packs on `PackSlotSources().Count > 0`. One check each runs too, in `gui-structure` and `endpoints` that the checkbox does not come back.

**T384:** One rule, n sources (F-M721/F-M722), in `sources`. **3 checks**: the decision body runs over the list and names no source, `TargetsFrom` asks every engine of the registry. Four or five targets run unchanged (a known origin locks all, a mark locks exactly one). The origin is asked exactly **once** per decision and accepts no target.

**T385:** A dropdown value takes everything about a file (F-M723), in `endpoints`. **1 check**: `what=all` calls `ForgetMedia`, this deletes all track rows and loose subtitles and the marks **before** the rows, and the dropdown offers the entry.

**T386:** The expert block is one sentence (F-M723), in `gui-structure`. **2 checks**: the entry "everything of this file" stands in the dropdown, and the three old explanation paragraphs are gone.

**T388:** A cancellation is not a fault (F-M726), in `endpoints`. **1 check**: the read-back body catches `OperationCanceledException` with `ct.IsCancellationRequested` **before** the general catch, writes a detail line and passes the cancellation on with `throw`.

**T389:** The reset reports its findings (F-M727), in `endpoints`. **1 check**: return with `FoundTracks`/`FoundSidecars`/`Known`, loose subtitle search via the path stem (`GehoertZurDatei`), `false` on unknown file, and the three fields in the answer.

**T390:** The reset deletes via `Remove(entity)`, not via an identifier (F-M727a), in `endpoints`. **1 check**: `Remove` for tracks and loose subtitles, and the old `Delete(TrackId)` call no longer occurs.

**T397:** The series identity stands before the season verdict (F-M737), in `seasonpack`. **6 checks**: there is exactly one place that checks the identity; the grouping calls it before it forms the season key. The call lies in reading the library, not behind it; the inquiry uses the year from the file name (F-M231); a correction is named with title, year and both identifiers; and the memo holds per run (`_packIdentity.Clear()` at start).

**T399:** The reset forgets season verdicts without triggering an upload (F-M739), in `endpoints`. **4 checks**: the range `pack` exists and calls `ClearAll` or `ClearSeason(imdb, season)`. Without an identifier all verdicts fall, with an identifier only one series; log line and answer carry the number; and the `upload` branch stays untouched.

**T400:** Take a season completely out of the plugin database (F-M740), in `endpoints`. **6 checks**: the purge counts ten tables; the children fall before the parents; `dryRun` deletes nothing. Refusals are found via the media hash and verdicts via the season prefix; the reset offers the range `season` with `dry` while the plugin database is appended; and no query accesses the unmapped `FileId`.

**T401:** The language inquiry decides before collecting (F-M741), in `endpoints`. **4 checks**: the collector divides the sources without packs into "does not carry the language" and "collects". If none remains, nothing is collected and the reason is named; the `HasPack` gate applies only if really every source has the pack; and the single path asks the same inquiry before extraction.

**T402:** The light speaks English and does not repeat the bars (F-M742), in `endpoints`. **4 checks**: the SubDL light names no quota numbers. The reachability light says `reachable` and carries the code only when needed; the login light names the three cases in English with `OK` as success; and no German message text stands in the status path any more.

