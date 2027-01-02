# CF — Core Configuration, Counters and Cache

This area governs the plugin's settings page, library scope, shared database, statistics counting, subtitle cache, diagnostics and the seeding follow-up pass.

## CF-01 — Library selection is a hard gate

The General tab offers a checkbox list of all Jellyfin libraries, with none selected by default. Only the selected libraries are scanned or uploaded, and every report names only what was selected.

**Why** — because an unscoped run would scan or upload libraries the operator never intended to touch.

**Ohne Test** — The library scope is an operator setting on the General tab; automated coverage needs a configured Jellyfin instance, so it is only verified in a live setup.

**Details**
- Field label states the function and the default in one line: `Libraries to work in. Empty = no run.`

## CF-02 — Skip lists for directories and filenames

Two configurable lists skip library folders and filenames. Path patterns and substrings are each maintained as a one-entry-per-line textarea on the configuration page, pre-filled with `incomplete`, `sample`, `trailer`, `partial` and `downloading`.

**Why** — because partial, sample or in-progress files must not be treated as regular media.

**Ohne Test** — Skip-list patterns are operator-editable values; the pre-filled defaults and layout are checked by the configuration-page structure suite, not by a functional run test.

**Details**
- A directory match is reported with reason `skip-dir`.
- A filename match is reported with reason `skip-pattern`; matching is case-insensitive and uses simple substrings.
- Pre-filled values: `incomplete`, `sample`, `trailer`, `partial`, `downloading`.

## CF-03 — The plugin description has three carriers

The plugin description is carried by the card, by the installed Jellyfin package's `build.yaml`, and by the manifest. The card reads the DLL, an installed Jellyfin reads the package's `build.yaml`, and the manifest carries its own copy; the three must not drift.

**Why** — because each carrier is read by a different consumer, and drift between them creates mismatched expectations about the plugin version.

**Ohne Test** — The card, build.yaml and manifest are build-time artifacts; their consistency is enforced by packaging checks and manual release review, not by a runtime test.

## CF-04 — Database maintenance exposes Reset and Restore only

The configuration page exposes only Reset and Restore for `subdl-scribe.db`. A reset creates one timestamped backup, then removes the database so the plugin starts fresh; after the reset every older `subdl-scribe.db.bak-*` file is deleted, leaving only the backup created by that reset.

**Why** — because database maintenance must be simple and must not leave an unbounded stack of old backups behind.

**Ohne Test** — Reset and restore are operator-triggered database maintenance actions; destructive paths are only exercised in a real or staged database run.

**Details**
- Restore brings back the most recent backup after a single confirmation.
- No "Initialize database" control exists.

## CF-05 — Configuration mutations are written back explicitly

A partial reset writes back every row it mutates, and the plugin patches its own configuration fields into the file on disk rather than overwriting the file with its in-memory object.

**Why** — because a partial reset must persist its scope, and a full-file overwrite would discard settings written by other paths.

**Ohne Test** — Configuration write-back is an internal persistence mechanism; it is indirectly exercised by configuration round-trip tests but not asserted directly.

**Details**
- For a partial reset, the entities returned by the full read are mutated and then written back; the scope logs the number of cleared markers.
- For configuration persistence, the file is read first, only the plugin's own fields are replaced, the rest of the document is preserved, and the result is written through a temp file that replaces the original.

## CF-06 — The shared database context is created under a lock

The shared database context is created under a lock so that two jobs firing in the same tick yield exactly one context. Every write takes the gate, whoever starts it, and the remaining direct set read takes it too.

**Why** — because two contexts over the same data file race the object mapper and one task is lost.

**Ohne Test** — The shared-context lock is a concurrency guard; the single-context guarantee is only observable when two workers collide in a real running process.

## CF-07 — Refresh and reset controls on the General tab

The General tab carries the manual run buttons and the statistics reset. A single page-wide Refresh status button sits at the end of the tab and reloads every live readout at once. The refresh timestamp has exactly one writer: that button's own click handler. The reset control has the same footprint as the refresh control.

**Why** — because the refresh control is the handle for live readouts, and the reset control must be visually consistent with it without competing with the blue Save button.

**Details**
- Both controls are full width, flush with both edges, and the same grey; Save remains the only blue control of the tab.

## CF-08 — General tab block order

The General tab orders its blocks from the run outward: the Connections block stands above the Workers list, the Workers list stands directly above Statistics, the refetch interval stands directly above the media files block, and Statistics is the final block.

**Why** — because the tab is read from the run outward, ending with the live readouts the refresh control reloads.

**Details**
- The deferral line keeps its place directly under the Workers list.
- The refresh control follows the library directory rows in the Status block, and the statistics with their reset button sit under it.

## CF-09 — Required fields and links use the accent colour

Every required field is marked once on the configuration page in the accent colour `#00a4dc`, together with a line stating where to get the value. Links on the settings page use the same accent blue as the rest of the page.

**Why** — because a mandatory marker in red looks like a fault, and links must share exactly one blue rather than fall back to the browser default.

**Details**
- The inline marker carries no margin of its own.
- Rule: `#SubdlSyncConfigPage a { color: #00a4dc; }` — one blue, no separate hover shade.

## CF-10 — Section intros, field placement and help lines

A section heading is followed by an intro block describing what the section does. Measurements do not appear on the settings page. A multi-line field sits under its heading, and a field carries at most one help line of 80 characters.

**Why** — because the settings page must describe behaviour, not report diagnostics, and a help line longer than one sentence becomes documentation rather than a hint.

**Details**
- Intro blocks are budgeted to 300 rendered characters.
- A help line may carry one address as a link; the source names the address and the link word, and the page builds the anchor from document nodes.

## CF-11 — Consistent wording for season-pack switch, TMDb key and runtime tolerance

The season-pack switch carries the same name and the same help line on every card that offers it. The TMDb help line reads only `Free API key after registration at themoviedb.org.` The runtime tolerance field states what it measures, its default and its floor.

**Why** — because identical behaviour must be labelled identically, and a percentage field needs its subject, default and floor to be set correctly.

**Details**
- Season-pack switch: `Prefer season pack`, help line `Takes the season pack instead of single episodes.`
- Runtime tolerance first line: `Allowed drift between the cue span and the media runtime.`
- Runtime tolerance second line: `Default 12 %. Floor: 7 min films, 4 min episodes; 0 = floor only.`
- The settings key stays `preferSeasonZip`.

## CF-12 — JSON requests and authenticated plugin calls

A plugin endpoint that answers `application/json` is requested with `dataType: "json"`, and every request the settings page makes carries the session token because every plugin route demands a signed-in caller.

**Why** — because a missing `dataType` leaves the response object raw and unreadable, and a bare `fetch()` without credentials returns 401 against a route that requires authentication.

**Details**
- `dataType: "json"` is set on the statistics GET and the reset POST in the page's inline script.
- One helper (`subdlAuthHeaders`) builds the header set from `ApiClient.accessToken()` and passes through extra headers; every `fetch()` uses it, and no `fetch()` may send an `Accept` header alone.

## CF-13 — Direction switches per source and per direction

Upload and download are switched per source and direction, with one row per source in the tab of that direction. The old global switch remains the fallback for unset values. tvsubtitles download defaults on and tvsubtitles upload defaults off. A switch for a source that has no built-in provider stays visible, switched off and disabled, with a reason line under it. The quality-gate switch names its own action in its direction's wording.

**Why** — because the direction is the user's question, and a missing provider must not look like an available choice.

**Details**
- Four nullable fields replace the two global ones: `ScribeDownloadEnabled`, `ScribeUploadEnabled`, `TvSubtitlesDownloadEnabled`, `TvSubtitlesUploadEnabled`.
- Reading is exclusively through `IsDownloadEnabled(provider)` and `IsUploadEnabled(provider)`.
- The arrival switches `DownloadOnArrival` and `UploadOnArrival` stay global.
- Missing-provider reason comes from `MissingProviderReason` and is written as `false` on save.
- Upload language gate: `Correct language (content vs. tag)`.
- Download language gate: `Reject wrong language (content vs. tag)`.
- Statistics attempt row: `Uploads: stopped before sending`.

## CF-14 — Source tabs and reporting switch

Sources stand as tabs: one tab per source, one card visible at a time. The tab carries the source's abbreviation, the card head carries the full name. A source that cannot take part shows a dead lamp on its tab. Reporting is a switch on the source card, not a switch in the download section.

**Why** — because stacked cards push the work off the first screen, and the report decision belongs to the source that may or may not have a report route.

**Details**
- Tab abbreviations: `SubDL`, `tvst`, `mst`; an empty abbreviation carrier falls back to the row's short name.
- The participation lamp is filled green when the source takes part and a hollow grey ring when it does not; the tooltip names the reason.
- A source takes part only when configured and at least one direction is open.
- A source card without a report route carries no reporting switch.
- The old reporting value survives as the fallback for source files that predate the field.

## CF-15 — Secret handling, setting writes and debug-level run notes

A secret field shows the stored value only while its eye button is pressed; the TMDb key field follows the same pattern. A written setting logs its file, field and value before and after at detail level. No password and no API key reaches the log, even at debug. Five run notes log at debug level.

**Why** — because secrets must not sit in logs read by more eyes than the settings page, and a changed switch must be traceable without exposing credentials.

**Details**
- Secret values come over a dedicated route, one field per call, only for fields the source declares as secret; every call is logged with source and field, never the value.
- A value shown by the eye counts as unchanged, so pressing the eye and saving does not send the secret back.
- The TMDb key field uses an eight-dot placeholder and is not a required HTML input; the page keeps the requirement and refuses to save while neither a stored nor a typed key exists.
- A written setting line is at detail level with a `[D]` marker, one line per changed field, naming file, field and value before/after.
- Free text and secrets are reported as `gesetzt (<n> chars)` or `leer`; a replaced key reads `gesetzt -> gesetzt (neu)`.
- The five debug-level run notes: empty-path notes of the database refresh, the compaction line, the pack-phase profile line, and the leftover lock file at startup.

## CF-16 — Counting deliveries and writing marks

Every delivery counts per source in both directions through one counting function. A statistics write is read back and repeated when the stored total differs. The row is advanced by a single SQL statement. The counter is a journal, and the display is its sum. Two runs of one cycle both count. An accepted upload writes its mark with a closed-at time and the source's id.

**Why** — because a subtitle accepted by two sources is two deliveries, a lost write must not be hidden behind a successful entity save, and an unmarked accepted subtitle is offered again.

**Details**
- `Pipeline/UploadCount` is the single function that counts an upload; `POST /Plugins/SubdlStats/Probe` calls the same function.
- One delivery counts one file and one subtitle per accepting source; an accepted container counts one file and as many subtitles as it has members.
- The statistics row is updated with `UPDATE status_stats SET <column> = <column> + n … WHERE Id = 'status'`, created with `INSERT OR IGNORE` when absent, then read back.
- The journal table is `count_event`; the id is `<operation>|<column>`; repeated reports of the same operation are skipped, while a follow-up run inside the same cycle gets its own booking number.
- The journal is booked per operation in one transaction.
- A baseline migration from the old totals row runs once when no baseline exists.
- A reset deletes the journal.
- `SourceStore.WriteTrackMark` drops a call that carries neither a closed-at time nor a source id.
- The mark key is `(media hash, position, language, HI, source)`.

## CF-17 — Statistics rows and live snapshots

The statistics read `files/subs` per direction, with separate rows for season packs. The container's file count comes from the container itself. A live snapshot carries every number it holds. The library id correction worker contributes its own row, `Jellyfin ids corrected`, which counts only the library items whose IMDb/TMDb ids were actually rewritten.

**Why** — because the container's own listing is the only neutral source count, a snapshot that omits in-flight numbers lies while the run is running, and a metadata correction is neither a download nor an upload but still needs its own visible counter.

**Details**
- Download rows: `Subtitles fetched` and `Season packs downloaded`; upload rows: `Subtitles uploaded` and `Season packs uploaded`.
- A season pack counts when its archive carried at least two episodes; one accepted container is one uploaded pack, regardless of episode count; further episodes served from the same archive count neither as a pack nor as a subtitle.
- A body read from the cache on disk is not a fetch; the log notes `written <age> ago` and the counters stay unchanged.
- `LiveRunProgress.Get` builds the snapshot from every field of the live slot.
- `IdsCorrected` is booked to the same journal as the direction counters; the column is added to `status_stats` with an additive migration and is reset together with the whole statistics row.

## CF-18 — Worker rows, run closure and scan progress

A worker row is closed by the run that ended it, whoever opened it. A run that ran writes its result, even when the result is "nothing to do". Both direction lamps close their own row. A long scan reports how far it has got and where its time went in one line.

**Why** — because a row left open by a finished run looks like an abort on the next start, and a silent long scan is indistinguishable from a stuck one.

**Details**
- The row is closed from the stored state; if it still says `run`, this run closes it.
- The startup closer logs `the row was still open at the next start — no end was recorded` rather than claiming an abort.
- Each task closes, in a `finally`, a row that is still `run` and was started by this very task, using the direction's own outcome.
- Scan progress is written every 250 entries, for example `scanning 750 of 2649`; the start time stays unchanged, and a finished row is not woken up again.
- Every scan logs seven numbers in one line: enumeration time, items and total loop time with per-item average, sidecar listing time, sidecar observation time, language codes time, download gate time, upload gate time.

## CF-19 — Stored verdicts and per-season reasons

A stored verdict is read back after it is written and logs whether it arrived. A stored verdict whose signature differs from the current pair is logged with both signatures. A reason that concerns the season or the library, not the subtitle text, is decided once per season.

**Why** — because a silent store and a reused-but-mismatched verdict look identical, and repeating the same season-level reason for every language wastes work.

**Details**
- Verdict read-back logs `verdict <key>: stored (<signature>)` or `verdict <key>: NOT stored — the read-back found another value`; a write that throws logs its message.
- Signature mismatch logs `verdict lookup "<key>": row found, signature differs — stored "<old>" / now "<new>"`.
- Season- or library-level reasons (for example, `the episode is not in the library`, `split over N releases`) are written to the season and skip the remaining pairs of that season in the same run; text-level reasons stay per pair.

## CF-20 — Scan cost measurement

The scan measures its own cost. One media hash is computed per episode and one store handle is opened per scan. The track table is indexed once per scan, the source question is timed in its three parts and remembered for the scan, a stored track is found again after the container is written, and the pack phase reports how its time is spent.

**Why** — because optimising a slow scan requires knowing which part costs the time, not guessing.

**Details**
- The upload gate is split into folder look and source question, each timed in milliseconds.
- Each episode's hash is computed once and passed down; one store handle is opened per scan.
- The three timed source questions are: `is the episode complete`, `are the positions done`, `how many pairs are known`.
- Track lookups use the scan index; the answer to `does this source have it` is remembered for the scan and cleared on every write.
- A second track key is kept from item, position and track signature (codec, title, forced, default), excluding the language tag so a tag write does not invalidate the lookup.
- The pack phase times its five parts — pack question, source language gate, completeness, uniformity, and whole fill — and writes one profile line at debug.

## CF-21 — Detected language storage and seeder file handling

A detected language is stored in the store. With the language-code switch on, the detected language is written into the media file's subtitle-track tags; with the switch off, the media file is left untouched. The seeder never renames or otherwise rewrites library files.

**Why** — because the library file belongs to the operator and must not be changed unless the switch explicitly requests the tag write.

**Details**
- Language detection still runs when the write is switched off.
- With the switch on, only writes that actually happen are counted; a missing ffmpeg or a refused write does not count as an edit.
- A tag rewrite changes the file hash and moves registry rows.
- Loose `.srt` files are never renamed to `<Film>.<lang>.srt`; the original name is preserved and `detected <lang>; the name is left as it is` is logged.

## CF-22 — Extracted-track cache

An extracted track outlives the run in the shared cache folder under the download cache's retention and ceiling. Each entry is named from the item, track position, container size and timestamps without a content hash, holds one subtitle under a fixed member name and stamp, and is stored only after the pair verdict lets it through. Every cache operation logs a debug line. The cache is read by the shared extraction engine before any ffmpeg pass and is written by the engine after a sweep. Both upload and download use the same store, so a track extracted during an upload is available to later download gates without a second pass.

**Why** — because a track cache avoids repeated ffmpeg passes on a host where disk stalls dominate, while a content hash would cost as much as a miss. Sharing the same cache across upload and download removes the last duplicate extractions.

**Details**
- The entry namespace is separate from stored archives.
- A replaced or remuxed container is a miss because its size changes.
- The ZIP is unpacked in memory on access and keeps nothing on disk; an entry that will not unpack is removed, not repaired.
- The archive is not remembered in memory; each call reads from the disk cache or fetches once.
- Callers may pass a pre-computed content signature per position; when present it is part of the key, otherwise the engine builds the signature from stream metadata.
- Cache debug lines cover: on (folder, retention, size), hit (key, bytes, age, state), miss, refused store with reason, trim and purge.

## CF-23 — Diagnostics memory and read-only reader

The diagnostics endpoint reports the heap the collector holds, the working set and the private bytes of the process, plus collection counters and the number of rows the plugin's shared context carries. A read-only reader reports every big area without tracking or remembering anything, logging what it read, how long it took and how many rows the context carries afterwards.

**Why** — because memory claims must be testable from the outside, and a reporting caller must not leave rows behind in the shared context.

**Details**
- The memory reading takes no forced collection.
- Big areas (tracks, loose subtitles, media, counters) are read only through the read-only reader or its count method.
- Each diagnostic read writes one Debug line with rows read, milliseconds and rows carried afterwards.

## CF-24 — Conditional follow-up reseed and pack decisions

A conditional follow-up reseed runs once per cycle only when new library arrivals were collected while a seed, download or upload was already running. Whether a source needs a follow-up pass is a source capability. The arrival question is asked before the library is examined. The upload endpoint carries no pack switch of its own. A release group is read from the file name only behind a technical word, never behind an episode title.

**Why** — because a follow-up that runs after the work, an endpoint that invents a pack gate, or a group read from a title would all make wrong pack decisions.

**Details**
- The follow-up runs only if arrivals are pending; follow-up settings decide which directions take part, and with both off no reseed runs.
- The forced scan seeds pending arrivals and, if it adds new work, download runs before upload.
- SubDL is the source that currently declares it needs a follow-up pass.
- The upload endpoint checks the container (a pack is one `.zip`) and nothing else; the source's pack switch decides whether packs are allowed.
- A release group behind a dash counts only when the segment in front of it is a technical token; a segment ending in an episode tag can never be followed by a group.

## CF-25 — No loose subtitle rename

Loose subtitle files are never renamed. The detected language is stored in the registry, but the original file name on disk is left untouched. The statistics line for renamed loose subtitles is removed.

**Why** — Renaming library files is no longer performed, so no counter can report it.

**Ohne Test** — Loose subtitle renaming is an architectural decision enforced by omission; no counter exists, so the rule is only observable in production logs.
