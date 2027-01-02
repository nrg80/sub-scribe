# ST — State and Store

This area governs how the plugin keeps, refreshes and compacts its persistent state, how subtitles and media files are identified, and how the administrative reset routes touch that state.


## ST-01 — Database refresh as one locked run

The database refresh is a scheduler task that runs under the global run lock and executes its steps in one fixed order within a single run. It reports every count it changes. When a busy lock defers the run, the task re-arms itself so the next fire is not lost. All refresh deadlines live in the scheduler clock.

**Why** — because a deferred run that loses its scheduled return never comes back, and reported counts let the operator verify what changed.

**Ohne Test** — No dedicated test — the database refresh task is a scheduler job; its locking and re-arming are only observable in a running server.

**Details**
- Dashboard name and log prefix read "database refresh" (`[SubDL-Refresh]`).
- The task operates on the shared database.

## ST-02 — Verdicts must carry evidence

The database refresh verifies both the file side and the embedded side of every stored verdict, not only whether the Jellyfin item still exists. Verdicts that have no evidence behind them are deleted and counted in the refresh summary. A `duplicate-self-echo` verdict is kept and turned into a closed position by copying the holding source's receipt.

**Why** — because a verdict without evidence is only a claim, while a self-echo carries its own proof as the upload of the same language variant.

**Details**
- Deleted verdicts are counted in the refresh summary and in the worker line sum.
- The exception applies only to `duplicate-self-echo`; plain `duplicate-content` without origin or upload mark is removed.

## ST-03 — Compaction belongs to the same locked refresh

In the same locked run the database refresh folds the journal, rebuilds the database file and runs `ANALYZE` to refresh query statistics. If the rebuild cannot release pages, it falls back to a rebuild from the file's own rows. The refresh also removes `packs` rows that no subtitle row references, and a failed compaction does not leave the shared database dead.

**Why** — because keeping maintenance in one locked run prevents a half-maintained database and keeps the query planner informed.

**Ohne Test** — No dedicated test — compaction order and orphan-pack removal are maintenance behaviour; the maintenance tests cover ANALYZE, the rest is only observable in operation.

**Details**
- Maintenance order: journal fold, rebuild, `ANALYZE`.
- A `packs` row with no remaining carrier is removed and counted.

## ST-04 — One archive cache on disk

There is exactly one archive cache and it is the disk cache. A pack body is fetched once and kept on disk for later episodes and later runs. Single files are never cached. A cached archive that lacks a wanted entry is fetched again. Retention days and a size ceiling are configurable and trimmed at the start of a run; zero in either setting disables the cache. Every download run trims the archive, audio-fit and API-search caches once in its `finally`; the database refresh trims the same three caches and folds the answer store.

**Why** — because two cache layers for the same rule duplicate paths and hide whether hits actually happen.

**Details**
- Default retention: 15 days.
- Default size ceiling: 256 MB, trimmed oldest first.
- A disk hit restarts the retention clock.
- The run summary reports the number of archive hits.

## ST-05 — Weekly OSHash refresh on its own anchor

The OSHash refresh is a dedicated scheduler task that runs weekly on its own diced anchor under the global run lock. It works on a snapshot of the cache and recomputes entries that are expired or whose file fingerprint changed. The cadence bounds how long a cached fingerprint is trusted. Setting the cadence to `Manual` does not disable the job.

**Why** — because an unbounded fingerprint trust would serve stale hashes, and a task that must run must not be silenced by its cadence setting.

**Ohne Test** — No dedicated test — the weekly OSHash refresh is a scheduled task; its anchor and fingerprint recomputation are only observable in operation.

**Details**
- Anchor format is `D HH:mm`, drawn once at install.
- `Manual` is stored as `Never` and still allows fingerprint-mismatch recomputation.

## ST-06 — HI and forced are separate subtitle data

A hearing-impaired or forced subtitle is its own datum with its own row, identity, content hash and flag. Every subtitle datum states `hi` and `forced` explicitly as `true` or `false`; `null` means unstated. There is no download completion mark; completeness is derived from the stored rows. A fitted sidecar in the corrected range `01–49` closes its `(language, hearing-impaired)` pair regardless of its stored status (DL-33).

**Why** — because a variant or a forced track is not a property of the media file and must not be merged with its plain counterpart, and a fitted file is enough evidence by itself.

**Ohne Test** — No dedicated test — T79/T91/T93/T94 exercise the HI/forced datum model; the explicit true/false storage shape is only checked at the database level.

**Details**
- Grain for the hearing-impaired variant is `(language, hearing-impaired)`.
- Grain with forced is `(language, hearing-impaired, forced)`.
- A fitted sidecar in slots `01–49` closes its pair even when the stored row says `rejected`; the row proves a file exists, not that the file is absent.

## ST-07 — Language presence and HI need come from stored rows

Only a hearing-impaired track makes its language present; a forced track does not. `hearing-impaired` and `forced` are read from the track title as well as from the disposition flag, matched on a word boundary. The language tags `nob`, `nno`, `nb` and `nn` all count as the single language `NO`. Whether a target language still needs its hearing-impaired variant is read from the stored embedded and loose subtitle rows, never from live streams or file names.

**Why** — because the registry is the single source of truth for what the system has already done, and live sources change between runs.

**Ohne Test** — No dedicated test — T64/T91 cover language presence from rows; the word-boundary parsing of titles is only exercised with real stream metadata.

**Details**
- Jellyfin's own hearing-impaired stream flag is read through one shared detector.
- A word-boundary match prevents titles like `enforced` from being read as forced.

## ST-08 — Hash, name list and download rows come from the store

A registry lookup takes the media path and resolves the content hash itself. Any reader of the streams writes the embedded area. The scan builds each item's subtitle name list once from Jellyfin's own streams without filesystem access. The download run reuses the seeder's rows rather than re-reading the directory. When the stream list is unavailable, coverage falls back to the stored sidecar rows; a fitted sidecar in slots `01–49` closes its pair regardless of status, while a rejected row for an original in slots `51–99` does not (DL-33, DL-20).

**Why** — because repeated directory access per item multiplies work, and Jellyfin already knows the external subtitle streams; the fallback rows must apply the same one-copy-per-pair rule.

**Details**
- A stream without path or with language `und` becomes `null`, not guessed.
- If no prepared list exists, coverage falls back to reading itself.
- A stored fitted sidecar (slot `01–49`) closes its pair even when the row status is `rejected`; the slot is the evidence.
- A stored original (slot `51–99`) does not close the pair unless `countOriginals` is on.

## ST-09 — One canonical SRT form and SubDL's MD5

Every extracted or loose SRT is normalized once into one canonical form that feeds both the hash and the upload body: a leading UTF-8 BOM is stripped, line endings become LF, lone CR becomes LF, and trailing whitespace is trimmed. The registry content hash is SubDL's MD5 over that payload, written as 32 lowercase hex characters.

**Why** — because the same bytes must produce the same hash and the same upload body, or the registry and the remote store diverge.

**Ohne Test** — No dedicated test — T13/T14 cover canonical normalization and hash form; the exact SRT body fed to SubDL is only verifiable in operation.

**Details**
- Normalization is idempotent.
- It runs at extraction, at loose-file read and in the upload path.

## ST-10 — Content hash dedup and OSHash media key

Every subtitle the system uploads or downloads is registered under its normalized content hash, so a subtitle already handled in either direction is not fetched or sent again. The media key is the path-independent OSHash, persisted across restarts, moves and renames.

**Why** — because a moved or renamed file is still the same file, and a known subtitle must not be fetched or sent twice.

**Ohne Test** — No dedicated test — T19/T9 cover hash dedup and OSHash persistence; the moved-file identity is only observable when the filesystem changes.

**Details**
- The upload side asks the content-known check on the candidate right before sending.
- The download seeder asks content-known before the item enters the queue.
- The hearing-impaired variant asks it during the fetch.

## ST-11 — Outcome states are mutually exclusive

Upload dedup treats any stored verdict as known and an observation row as unknown. A `duplicate-content` skip never overwrites an `uploaded` row. A subtitle sits in exactly one of `uploaded`, `rejected` or `downloaded`; `pending` is never stored, and the reason lives in its own field.

**Why** — because state and reason must not be encoded in the same value, and an uploaded subtitle must not be demoted by a later duplicate finding.

**Ohne Test** — No dedicated test — CF-21_T2 covers outcome exclusivity; the reason-field separation is only checked at the storage layer.

## ST-12 — State split by the kind of thing described

Persistent state is split by the kind of thing described. There is one row per video file keyed by its OSHash, carrying path, Jellyfin and catalogue ids, season, episode and last-seen stamp. There is one row per embedded stream keyed by media hash and stream position. There is one row per loose `.srt` keyed by its normalized content hash. There is one row per fetched-and-discarded download candidate keyed by item, language and source id. There is a path-keyed lookup row of hash, size and modification time; a size or mtime mismatch is treated as a miss.

**Why** — because each kind has its own identity, and a shared key space would force the wrong grain and hide duplicates.

**Ohne Test** — No dedicated test — the row-kind split is an architecture decision exercised by the whole persistence layer; ST-36_T2 cover the resulting tables.

## ST-13 — SQLite plugin database through EF Core

The plugin database is SQLite through the host's Entity Framework Core, kept in its own file `subdl-scribe.sqlite` in the plugin data directory. It is created without migrations. Computed business keys are the primary keys and no row has an auto-assigned id; counters and pipeline runs use a database-assigned id behind a separate key field. The database runs in WAL mode with a busy timeout, is checkpointed before any file-level copy, and connection pooling is off.

**Why** — because the database file belongs to the plugin, must stay consistent across copies, and business keys prevent accidental duplicate rows.

**Ohne Test** — No dedicated test — SQLite/EF Core choice and WAL mode are infrastructure decisions; the storage tests cover SQLite but not this rule directly.

**Details**
- WAL mode is set explicitly, `busy_timeout` is 5000 ms.
- Reset and restore routes checkpoint first and clear WAL side files before copying.

## ST-14 — One meta row and schema version

The database carries exactly one meta row keyed `db` that holds a hand-raised schema version, the plugin version that wrote it last, the Jellyfin version and a timestamp. Records from an unrecognised schema version are ignored rather than rewritten. Structural changes are not migrated. An older database format is adopted once at start before the plugin database is opened, and the adoption keeps a backup of the old file without deleting it.

**Why** — because an unknown schema must not be silently rewritten, and a structural change needs a deliberate reset rather than an automatic half-migration.

**Ohne Test** — No dedicated test — T18 covers schema-version handling; the one-meta-row invariant is only verifiable by inspecting the database file.

## ST-15 — Keep untranslatable predicates outside the query

No construct the database cannot translate crosses into a query. A string-comparison overload, a helper-method call or any predicate without a database expression is applied outside the query lambda, while the indexed equality stays inside.

**Why** — because a predicate that EF Core cannot translate becomes a full client-side evaluation that defeats the index and loads the whole table.

**Ohne Test** — No dedicated test — T29 covers predicate translatability; the exact client-side/index split is only verifiable by reading query plans.

## ST-16 — One write batch per run, flushed per item

The writes of a run are bundled in one batch with a commit per run or per 500 lines. The pending batch is flushed at the start of each item, so at most the running item's writes stay open across a restart.

**Why** — because committing every track wastes time, while committing only at run end loses progress on a restart.

**Details**
- Batch floor is 500 lines.
- `FlushPending` is a no-op when there are no open lines.

## ST-17 — One helper attaches all stores on both start paths

All five stores are attached through one `AttachStores` helper on both start paths. Each store additionally attaches a missing context itself through the shared accessor and warns once when that fails. A refused attach or a row without a business key never poisons the database.

**Why** — because a store that writes into null silently loses state, and a missing store must not corrupt the rest.

## ST-18 — Reset routes touch only what they name

Reset routes touch only what they name. `POST /Plugins/SubdlReset/ResetPath` with `confirm=true` and an absolute path clears stamps, verdicts or both for one file and can also carry pack-phase verdicts. `CacheReset` with `confirm=true` empties only the response store and leaves the rest of the state standing.

**Why** — because a reset that reaches further than its name promises would delete evidence the operator wants to keep.

**Ohne Test** — No dedicated test — ST-43_T3/ST-43_T4/ST-43_T/ST-38_T/ST-38_T2 cover reset routes; the scope names and confirm handling are only fully exercised in integration.

**Details**
- `confirm` must be exactly `true` and the path must be absolute, otherwise the route returns `{"ok":false,"error":…}` without writing.
- The `what` parameter accepts `both`, `stamps`, `verdicts` and `pack` (single values or joined with `+`).

## ST-19 — Source verdicts and identifiers live in three tables

Source verdicts, foreign identifiers and bad-download records live in three tables — `upload`, `reference` and `badapple` — each with a single subject column. Every source id stands exactly once, the origin of a find is stored as a source name on the track, and the foreign identifier is held in `reference` so no value is lost.

**Why** — because the previous mark matrix mixed different kinds of data into one table, forced duplicate storage and lost the source of an identifier.

**Ohne Test** — No dedicated test — ST-36_T2 cover the three source tables; the exact subject-column shape is only verifiable against the database schema.

**Details**
- The legacy `source_matrix` table and the `SubdlId` column are dropped; there is no second mark table and no id column on `embeds`, `sidecars`, `media` or `packs`.
- `OriginId` is removed from `track`/`sidecar`; identifiers migrate into `reference.DownloadSourceId`.
- Migration paths `17 → 23` and `22 → 23` run once, with one timestamped backup, and are idempotent.

## ST-20 — The level is a property of the row

The level is a property of the row: a media file carries neither language, hearing-impaired flag nor pack; a `track-hi` verdict is a kind of its own beside `track`; and pack membership is stored relationally in `pack_track` with real foreign keys and indexes.

**Why** — because mixing a `PackId` onto the file forced one pack per file, made 315 tracks appear in the wrong pack, and a flag alone would merge HI and plain verdicts again.

**Ohne Test** — No dedicated test — ST-36_T2 cover the pack_track relationship; the no-PackId-on-file invariant is only verifiable at the schema level.

**Details**
- The `pack_track` table maps pack identifiers to track identifiers.
- There is no `PackId` column on `track` or `file` rows.
- Pack language and HI live in the pack; track language and HI live in the track.

## ST-21 — Random, immutable identifiers for every level

The four levels — pack, file, track and sidecar — carry their own short random immutable identifiers. The readable form is the identifier itself (`[xxxx]` pack, `#yyyyy` file, `#yyyyy#zzz` embedded track, `#yyyyy&zzz` loose subtitle), so there is no separate display column, and a file's number range allocates track and loose-subtitle numbers without reuse.

**Why** — because an identifier must name the thing, not its content; a repack that changes the hash must not create a new identity for the same file and tracks.

**Ohne Test** — No dedicated test — the database tests cover identifier shapes; the per-level immutability is only enforceable by code review and operation.

**Details**
- Track id format is `#<fileId>#<trackNo>`, loose subtitle is `#<fileId>&<sidecarNo>`.
- `ScribeIds.FileOf` extracts the file identifier from a track or sidecar id.
- The leading `&` makes loose subtitles distinguishable from embedded tracks of the same file.
- The primary key of an existing row is never changed; a write error clears the change tracker so the next save can run.

## ST-22 — A season pack is earned, never assumed

A season pack is formed only when the run plans the whole aired season in one go and every episode passed the single-upload gates. There is one pack per language, hearing-impaired flag and source, and published packs are remembered in a `packs` table keyed by IMDb, season, language and HI-or-plain, carrying release, pack id, contained episodes and absorbed upload ids.

**Why** — because an incomplete or partially-gated season sent as a pack would claim a source it does not have, and without a memory of packing the run would repeat the same pack forever.

**Details**
- The packable plan is built before the first item and runs consecutively per series, season and episode.
- Incomplete seasons are uploaded as singles immediately instead of waiting for the rest of the run.
- The `packs` table is created without migrations and additionally ensured at start.

## ST-23 — Pack upload naming and episode placement

A pack upload sends `is_full_season=true` with the season and no episode range. Its members are named `S<season>E<episode> - <episode title>.<lang>.srt` so the remote side reads season and episode from each file name. The pack title is the first season release only when every episode reduces to the same release; otherwise a neutral label is used. When no file name carries a release, the name is assembled from the video stream's resolution and codec, the documented quality code and the series name; a name date counts only when text follows it.

**Why** — because the remote side places episodes by file name, mixes releases if asked to, and treats a bare trailing date as part of a title.

**Details**
- Episode markers in member names are required for correct placement.
- Release reduction strips episode markers to season form and requires all episodes to match.
- Unknown parts are left out rather than invented.

## ST-24 — Title lock grows in steps

The title lock grows in steps of twelve, fifty and one hundred fifty-six hours, and from the fourth closure the title stays closed for good. The step is counted on the row.

**Why** — because re-trying the same false title match every few hours wastes work and still never succeeds after repeated failures.

**Details**
- First closing = 12 hours, second = 50 hours, third = 156 hours.
- Existing rows start the step count at one.
- A permanent closure is logged as `for good`.

## ST-25 — tvsubtitles season archives carry season cookies

A tvsubtitles.net season archive is fetched in a session that carries the cookies of the season page. The cookies are read from its `Set-Cookie` headers and sent on the download through the same `HttpClient`.

**Why** — because the download page rejects requests without those cookies, so the shared cookie-less client returned empty error pages for every language.

**Ohne Test** — No dedicated test — the tvsubtitles season-cookie behaviour is only observable against the live site or a faithful fixture; TM-10_T/RS-18_T cover related client logic.

**Details**
- The same `HttpClient` is used for the season page and the archive download.
- Fixture handlers remain effective through the shared client.

## ST-26 — One engine boundary for all sources

All contact with a subtitle source runs through one engine and its four orders — search, fetch, send and report — chosen by capability instead of by name. Both pipelines, including pack dispatch and broken-subtitle reports, call only those orders, while marks and verdicts stay in the pipelines.

**Why** — because dozens of call sites that recognised sources by name created duplicate paths and let pipelines talk past the engine boundary.

**Details**
- The four orders are the only functions an engine exposes.
- Search and fetch moved from the pipeline into the engine; send, report and pack dispatch followed.
- No pipeline code names a source directly.

## ST-27 — Every engine declares its own settings

Every engine declares its own settings through field descriptors, a configuration file of its own and a read/write endpoint. The Endpoints section — the page speaks English and the section carries that name — draws and saves one card per engine from that declaration, reading the endpoint in its own field spelling.

**Why** — because source-specific details such as the season-ZIP preference or the HI adjustment belong to the source, not to global tabs.

**Details**
- Each engine has its own JSON config file under the source key.
- The UI endpoint returns the spelling .NET uses; the page must consume that exact spelling.
- Languages and rate limits remain global; source-specific switches live on the card.

## ST-28 — Source switches live on the source card

A source's direction switches, its access credentials and its source-specific switches live in the file of that source and stand on its card. The global Download and Upload tabs describe no source, and no source marker remains.

**Why** — because storing source switches in the plugin configuration mixed unrelated sources and made the tabs unreadable as source properties.

**Details**
- SubDL's API key, email and password move to the SubDL card.
- The two daily-limit switches and the AI switch become SubDL source fields.
- The `SubDL only` badge and marker fall away.
- The card shows the effective direction value — the source file first, then the legacy configuration, then the source default.

## ST-29 — Source cards show four capability switches

Each source card shows its four possibilities — upload, download, packs, report — as switches, its media kind as a badge taken from its own declaration, and its pack switch covers both directions. An upload switch that exists only as a prepared path defaults to off.

**Why** — because a source's capabilities must be visible and controllable per source, and a pack switch must govern both upload and download of packs for that source.

**Details**
- `uploadEnabled`, `downloadEnabled`, `packsEnabled` and `reportEnabled` are declared by the engine.
- The media-kind badge is `series`, `movies` or both, taken from the engine declaration.
- `moviesubtitles.org` gets an upload switch that defaults to off.

## ST-30 — A source card stays sparse

A card stays sparse: the name shows the source key only as a tooltip, one line of badges is shown, and a secret field looks filled. A description is only a few words. No field queries nothing, no placeholder and no set line are used. Only the save button carries the page's blue type.

**Why** — because a busy card duplicates information and buries the state under help text and placeholders.

**Details**
- The source key is reachable as the title attribute on the name.
- Descriptions are at most a few words; longer reasons belong in documentation.
- No help text, placeholder or `set` line sits on a card field.

## ST-31 — Endpoint order sits beneath the Endpoints heading

The block named `Endpoint order` stands directly beneath the Endpoints heading and before the cards. It carries no description and no media kind, lists number, name, light and two arrows per row with the light in a centred column of its own, and an empty order is filled from the seat order of the engines.

**Why** — because the order belongs to the source section, not to a general tab, and pre-filling from the engine order makes display and run agree when nothing is stored yet.

**Details**
- The order block has its own fixed-width centred light column.
- Media kind appears on the card, not in the order row.
- If `SourceOrderList` is empty it is pre-filled from the engine seat order.

## ST-32 — Source status light lives only in the Endpoint order

The light of a source stands only in its row of the Endpoint order and depends on participation — configured and at least one direction open. The save feedback names the field label with a green tick for on and a red cross for off. The order and the tab strip redraw from the answer, and the card keeps no light row, no required marker and sits its arrows at the right.

**Why** — because duplicating the light on the card and in the order made state look different in two places, and drawing it only from configured state kept a source lit after both directions were switched off.

**Details**
- `Participates` means configured AND at least one direction is enabled.
- The order is redrawn from the save response so the light updates immediately.
- The tab strip redraws from the same response to keep the tab lamp consistent.
- A required field can be bound to a direction: SubDL requires the `Email` and `Password` fields only while `Upload` is enabled.

## ST-33 — Save only what moved and every switch has an evidenced effect

The page saves only the values that differ from what the card currently shows, so an unchanged card sends no request. Every source switch has a measured effect: an off direction switch is off immediately, while pack and report switches take effect from the next run.

**Why** — because sending unchanged values hides real changes and makes the operator doubt whether a switch actually does anything.

**Details**
- The request body contains only the deviation (`data-value`; an empty secret means unchanged).
- A card with no change reports `✔ nothing changed`.
- Direction switches (`uploadEnabled`, `downloadEnabled`) are read on every call.
- Pack and report switches are read when the run builds its registry.

## ST-34 — Run diagnostics stay honest and status lights stay ordered

Mass lines are written at debug level, network work is grouped per run, the four engine orders speak for every source, and per-source counters are reported. The status lights speak English, carry no quota numbers, and stand in order of importance with TMDb first.

**Why** — because a log that marks every mass line as information drowns real events, and a status light that repeats quota bars buries the actual state.

**Details**
- `media upsert`, API calls and episode-page lines are `[DBG]`.
- Counters are kept per source.
- Status order: TMDb API, SubDL login, SubDL API, then website reachability.

## ST-35 — A failed source leaves only its own part of the run

A source that fails — quota exhausted, key refused, budget spent, timeout or silence — is marked out for the rest of the run and is not asked again for further tracks. Both write orders return the same four outcomes, with `busy` as a first-class outcome. The run continues with the remaining sources and ends only when every active source is out.

**Why** — because one broken source must not abort work that other sources can still do, and the same answer shape prevents a busy response from being read as "unknown".

**Details**
- `SourceAllowed` checks the switch and the run-wide failure list.
- A source is marked out via the shared traffic list so every path reads the same verdict.
- The run stops when no source is left.

## ST-36 — Bad-download grain and pack conditions

A bad-download record names the single subtitle member that failed, not the whole pack entry. Season packs are built only in a full, refetch or manual run, and the same condition applies to every source. The source test matrix covers every source in individual and pack form, in both directions and several languages, with each cell checked against the same metadata set.

**Why** — because one broken subtitle in a pack must not burn the whole pack, and pack behaviour must be verified for every source under identical data.

**Details**
- `badapple` key includes `Member`.
- Pack eligibility excludes arrival runs.
- Test matrix is source × form (individual/pack) × HI/plain × language × direction.

## ST-37 — Series identity before season judgement

The identity of a series is settled before its season is judged for packing, so any identity conflict is resolved before a pack verdict is written.

**Why** — because a wrong series identity makes a complete season look incomplete and blocks a valid pack forever.

## ST-38 — Season removal and verdict forgetting

A season can be removed completely from the plugin database — ten tables in dependency order, counted before anything is deleted. Season-level pack verdicts can also be forgotten by scope, for one series and season or for all, without touching the upload state.

**Why** — because deleting tables in the wrong order leaves dangling rows that make the next run behave as if the season still exists, and forgetting pack verdicts must not trigger a re-upload.

**Details**
- Removal order: marks, loose subtitles, tracks, then files and dependent tables.
- `scope=pack` forgets all pack verdicts or only those for a given IMDb and season.
- Upload rows are left untouched.

## ST-39 — Source language statement before pack collection

A source's language statement is answered before the collector builds a pack, so a season is never unpacked for a source that cannot carry the language.

**Why** — because unpacking a whole season for a source that does not support the language wastes work and leaves the season open forever.

## ST-40 — Source refusal closes the track permanently

A source's refusal closes the track for that source permanently and is read on every dispatch. A test proves the behaviour.

**Why** — because a content-related no must stop repeated attempts for the same track in every run, not only in the dispatch path.

## ST-41 — One arithmetic fold for every name comparison

Every name comparison uses one shared fold that computes arithmetically rather than through ICU normalisation. The fold covers mathematical alphanumerics, fullwidth forms, circled and squared letters, super- and subscript digits and small capitals, while leaving modifier letters alone.

**Why** — because two fold implementations with different answers let styled titles slip past comparison, and ICU normalisation does nothing under invariant globalization.

**Details**
- Covered ranges: U+1D400–U+1D7FF, U+FF01–U+FF5E, U+24B6–U+24E9, U+1F130–U+1F149, super/subscript digits, small capitals.
- Modifier letters U+02B0–U+02FF are not folded.
- `Text/TextFold` is used by the sources and the pipeline.

## ST-42 — An abort during read-back is not an error

An aborted read-back is not treated as an error and makes no statement about the content; a cancellation passes through as an abort with one detail line rather than being caught per track and reported as no text.

**Why** — because catching a cancellation as a per-track error makes every track look unread and returns exit code zero, with no way to distinguish "no text" from "not read".

**Details**
- `OperationCanceledException` is caught before the general catch and re-thrown after one detail line.
- Callers treat it as an abort.
- The companion-file count stays untouched because container streams exclude external tracks.

## ST-43 — File reset removes every row of that file

A file reset removes every row of that file by media hash, file identifier and path stem — marks first, then tracks and loose subtitles — and reports what it found as well as what it deleted. Deletions operate on the entity itself rather than on a passed identifier that may not match the stored key.

**Why** — because the rows of a file hang on different keys and deleting by a mismatched key reports success while leaving the data in place.

**Details**
- Marks are removed first, then tracks and loose subtitles.
- Tracks match by `MediaHash` and `FileId`; loose subtitles match by `MediaHash`, `FileId` and path-stem prefix.
- The response carries `foundTracks`, `foundSidecars` and `unknownFiles`.

## ST-44 — Deletes tolerate already-vanished rows

A row that is already gone when a write runs counts as done — a delete skips rows marked for deletion — and the write detaches the reported rows and repeats the batch until none is left, up to a fixed bound.

**Why** — because EF throws a concurrency exception when a batch DELETE hits a row already removed by a cascade, and treating that as failure aborts a maintenance run that has already achieved its intent.

**Details**
- `DeleteMany` skips entries with `EntityState.Deleted`.
- `SaveChanges` catches `DbUpdateConcurrencyException`, detaches the vanished entries, and retries.
- The retry loop is bounded; each round logs the count and round number.

## ST-45 — One origin rule decides every upload

One origin rule over a list of targets decides upload — no source is counted up, and anything ever fetched by us from any source never uploads — while the origin question is asked once and bound permanently to the content.

**Why** — because putting the rule per source duplicates the same decision at every engine and lets a downloaded subtitle leak into an upload when a new source is added.

**Details**
- `UploadGate.Decide` takes a target list built from the registry; the gate body contains no source name.
- `Provenance.MayUpload` answers the origin question once, without a target parameter.
- Origin is written on download to `track.Origin` and `sidecar.Origin` and survives refresh and new verdicts.

## ST-46 — A closed title is a pause, not a schedule

A closed title is a pause: the close date sits in the write date of its row. The opening time is computed from the key as five days plus an offset of up to six hours. Reading past that date answers open for exactly one probe.

**Why** — because a fixed short retry repeats the same false match forever, while scheduling openings in a second table adds state that can drift or be missed.

**Details**
- The ladder steps are 12 hours, 50 hours, 156 hours, then closed for good.
- Existing rows start the step count at one.
- The offset is derived from the lock key, not from a random number.

## ST-47 — Memory returns at every run boundary

The store pins its page cache to the default value. A shrinking call returns the connection's cache at run end. A compacting collection returns the heap. Rows only created leave the context after the next successful write. A finished generation detaches its six registries, and the seeder frees its index when its scan ends.

**Why** — because the context lives as long as the process and holds every tracked row, so memory grows across runs unless each boundary explicitly releases what it does not need.

**Details**
- `PRAGMA cache_size` stays at the default; `ReleaseTracker` calls `shrink_memory` at run end.
- `ForgetAfterSave` detaches newly created rows after the next successful write.
- `Plugin.DetachStores` detaches the six static registries at application shutdown.
- The seeder calls `ForgetIndexes` after its scan.

## ST-48 — Read-only paths ask the database, not the area

The database refresh, the season planning and the cleanup read answers rather than objects: only the columns and conditions they need leave the database, and a count comes from a counting query while the write path keeps loading the rows themselves.

**Why** — because `FindAll` pulls whole tables into the identity map and leaves them there for the lifetime of the process, turning read-only checks into memory leaks.

**Details**
- Use `Project(selector)` for readers that only need columns.
- Use `Project(where, selector)` so the condition is evaluated in the database.
- Use `CountWhere` for counts.
- The write path keeps using `FindAll`/`FindById` because it needs tracked instances.

## ST-49 — Single-row readers stay detached

A single row, a track by hash and position, a subject and a yes/no question are answered by the database without pulling an area into the context, and a reader takes detached rows while the write path keeps tracked ones.

**Why** — because `FindById` and `FindWhere` over the row cache load the entire area on the first lookup, even when only one row is needed.

**Details**
- `FindByIdDetached` queries the database by key and returns an untracked row.
- `FindWhereDetached` / `FindOneWhereDetached` use `AsNoTracking` for readers.
- The key expression is passed as a translatable SQL expression for composite keys.
- The write path remains on `FindById` / `FindWhere` with tracking.

## ST-50 — Composite keys and title marks use the index

A composite key is asked as a two-column pair and the marks of a title are read as one prefix-range window per title, with keys outside the prefixes going to the database and the window closed on every path.

**Why** — because concatenating a composite key in SQLite forces a full table scan, and asking per individual mark multiplies lookups by thousands.

**Details**
- A two-part key is passed as a pair expression and split at the last separator: `SubjectId = ? AND Source = ?`.
- Title marks are loaded in one index range scan per title over the three subject prefixes.
- The window is read-only, closed on every path, and skipped when no media hash is available.

## ST-51 — Language maintenance checks before rewriting

Language maintenance asks the database for values outside the canon before rewriting anything. A migration that would change nothing does not run. Writes and migrations form language keys in the same canonical spelling.

**Why** — because rewriting every row on every start loads whole tables and creates work where none is needed.

**Details**
- `NormaliseLanguages` checks for non-canonical values first.
- If everything is canonical, no row is loaded.
- The language diagnostic runs once per process.
- `KeyOf` and migration use the same canonical spelling.

## ST-52 — Maintenance queries read only what they judge

The hash migration, the evidence check, identifier formation and the identifier remap each query the database with their own condition and read only the keys or fields they need to decide.

**Why** — because loading whole tables to judge a few rows holds the rows in memory and slows maintenance.

## ST-53 — The seeder asks without keeping rows

The seeder asks questions without keeping rows: existence and season-language queries return only the columns they need, content queries are answered by key, and the seeder observes each file without tracking rows in the context.

**Why** — because the seeder touches every file, and keeping rows tracked would fill the context for the lifetime of the process.

**Details**
- `ObserveEmbed` uses counting queries and detached reads.
- `EpisodesWithLanguage` projects only the needed columns.
- `IsContentUploadedFor` queries by content key.