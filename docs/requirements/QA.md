# QA — Subtitle Quality Assurance

This area governs how subtitle streams are extracted, decoded, queued, validated, logged, and how external metadata and reporting are handled.

## QA-01 — Single ffmpeg pass per file

The ffmpeg pass runs once per file identity for every non-external text subtitle stream of that file. A central helper, `FfmpegTools.ExtractFileTextsAsync`, collects all text positions — including forced tracks — and extracts them in a single invocation with repeated `-map 0:s:N -c:s srt -f srt` output pairs. The extracted texts are shared through `ExtractedTrackStore` and keyed by item identifier, media path and stream position. If every text position is already cached with real content, no ffmpeg process starts; if any position is missing, ONE sweep over all text positions of the file is run and every extracted text is written to the store.

Bitmap streams (PGS, VobSub, DVB bitmap and similar) stay outside the sweep. Stream positions are subtitle-relative (`0:s:N`), and no trailing `?` is used on the index. Exit 0 with an empty result means the stream carries no text and is a final verdict. A non-zero exit means the whole pass failed; the helper retries each still-empty position once with a per-stream call and caches any text it manages to retrieve, so callers never run a second extraction themselves. A settled entry ends before the ffmpeg pass, and an entry ends before extraction when every text position carries a discard reason. The settled question also checks loose sidecars: a file whose embedded tracks are all settled is still not settled while a loose sidecar that still needs work lies beside it. The sidecar check uses the same predicate as the completion stamp so the head, the seeder and the per-source mark all agree. The helper is called by the language-tag gate (`LanguageTagGate`), the embedded download gate (`EmbeddedGate`), the subtitle-fit reference (`EmbeddedSubtitleReference`), the normal upload path and the season-pack filler; none of them extracts on its own.

**Why** — Because one file should not be decoded three times in the same scan, and a shared store makes the first caller pay the extraction cost while every later caller reads from cache.

**Ohne Test** — The single ffmpeg pass is an extraction optimisation; it is exercised indirectly by extraction tests, but the exact invocation count is not asserted.

**Details** —
- The single invocation uses one input and repeated output pairs.
- A full cache hit costs zero ffmpeg calls; a partial miss still sweeps every text position once.
- Forced tracks are extracted with the sweep but are not measured by the dialogue gates (ST-07).
- The engine applies the SR-09 per-stream fallback internally; callers treat an empty result as a verdict.
- A settled item logs "item settled before extraction".

## QA-02 — Language resolution and encoding by file language

An untagged or `und` subtitle track is resolved through the file's language, and the found language is written back into the pack; the resolution and write-back are switchable and default to off. Differently encoded subtitles are read via the file's language: a BOM is tried first, then strict UTF-8, and if that fails the file's known language selects the codepage.

**Why** — Because without a reliable language anchor an unknown encoding destroys the text before QA can hash or store it.

**Ohne Test** — Codepage fallback depends on real file encodings; the encoding path is only verified against actual problematic samples.

**Details** —
- Codepage mapping: `ar` → 1256, `gr`/`el` → 1253, `bg`/`ru`/`ua` → 1251, `cz`/`pl`/`hu`/`ro`/`sl` → 1250, `tr` → 1254, `he` → 1255, `jp` → 932, `cn` → 936, `ko` → 949, `th` → 874, `vi` → 1258.
- Region and three-letter forms are included in the mapping.
- Without a language, the track is not decoded through the codepage branch.
- ST-02/QA-02: after the seeder writes a missing language code into the container, the cached stream list is patched in the same scan. Without the patch, Jellyfin would keep returning the old tag until the next scan, so the queue decision, download gate and fit would see the corrected language only on a later run.

## QA-03 — Retry policy for id resolution and file errors

An item whose id cannot be resolved is skipped for the current run and retried by the next run. A file error leads straight to the final skip without a retry counter or limit.

**Why** — Because id resolution may succeed on a later run when new metadata is available, and file errors are handled by the Database Refresh phase without accumulating retry counters.

**Ohne Test** — Retry policy for id resolution is a scheduling decision; retries happen across real runs and are not reproducible in a single test.

## QA-04 — Per-source queues with refresh and persistence

Queues are kept per source and processed newest-first, with id-resolvable items before the id-less backlog. An entry already present in a queue is refreshed on every seeding so its source specification stays current, and the source list for each item is stored with the item and survives a restart.

**Why** — Because a per-source queue and a fresh source specification prevent asking sources that do not need an item.

**Ohne Test** — Queue persistence survives a restart; the restart path is only exercised in integration or manual runs.

**Details** —
- `UploadTodoSources` yields the sources an item still needs.
- The dispatcher rebuilds the per-source maps from the stored items.
- An empty seeder answer does not delete a known specification.
- Items without a stored specification keep asking all switched-on sources.
- The scan line names the numbers per source, e.g. `977 upload queued (subdl 92, tvsubtitles 61, moviesubtitles 4)`.

## QA-05 — Memory held beyond the run is released

Five places that hold memory beyond the run are closed. The debounce stores only identifiers, not `BaseItem` objects; the object is fetched once when firing and dropped afterwards. Both runs release the change tracker at the end after all writes complete, and the run end also releases the area row lists for upload and download. Four static caches have ceilings and reset when reached: title search 20,000, season responses 5,000, OSHash messages 20,000, JSON anomalies 2,000; the subf2m request is disposed.

**Why** — Because memory held across runs accumulates until the process is restarted.

**Details** —
- `Rows()` is not cleared during a run because the write path relies on the held row instance.
- Permanent stores (answer store, archive, TMDb store) keep their data; the caps apply only to the in-process copy.
- The memory endpoint reports only process and GC numbers, without reading any table.

## QA-06 — Bounded and shared reading with piecewise library walk

Both directions read the library piecewise, every foreign body is read under shared byte limits that apply across calls, and the tracker release has no gap. A walk reads identifiers first and objects in blocks of 100 per library; the pack phase keeps only season numbers and identifiers. A single subtitle body is read up to 8 MB, a season or pack archive up to 200 MB, a text or JSON page up to 8 MB, and a retry body up to 200 MB. Reading happens in 64 KB chunks. A declared length above the limit fails immediately, and otherwise reading stops when the limit is exceeded. At most two large bodies are read concurrently, small bodies up to 8 MB run freely, and the buffer is pre-sized to the declared length up to 8 MB.

**Why** — Because reading everything at once or unbounded bodies can exhaust the process memory.

**Details** —
- If a walk is missing an entry, the library is read whole for that run so no episode is lost.
- `max` must be positive, and missing content counts as empty.
- The change-tracker release runs in the gap between two runs before the next runner takes the lock.
- `LogSafe` normalises U+2028/U+2029, bidi characters U+202A–U+202E, and U+2066–U+2069.

## QA-07 — Media kind and rip mapping for tvst

The upload takes the media kind from the item: an `Episode` maps to the series address on tvsubtitles.net, a `Movie` maps to the film address on moviesubtitles.org, and any other kind stays unknown and keeps both addresses open. The rip is derived from the release name and mapped onto the page's seven values (WEB, HDTV, HEVC, DVDRip, DVDSCR, BDRip, BluRay); source beats codec, and no hit leaves the field empty. The hearing-impaired flag is sent as `hi=1` when set, and the author field stays empty.

**Why** — Because the wrong media kind leaves unneeded sources permanently open, and the page only accepts specific rip values.

**Ohne Test** — Rip mapping and media kind are derived from real item metadata; the mapping is only verified against actual tvst page structures.

## QA-08 — Run head judges real tracks and skips original loose files

The run head judges the tracks that lie in the file, including loose subtitles, not only the rows stored in the plugin database. It skips an item only when no embedded track and no loose subtitle still needs work for the sources that queued it. Loose subtitles from the original block, with slot numbers 50–99, are never uploaded; the corrected block with slots 1–49 remains a candidate.

**Why** — Because judging only stored rows can mark a file done while real tracks remain unsent.

**Ohne Test** — Judging real tracks requires actual media files with embedded and loose subtitles; the decision is only fully exercised in real scans.

**Details** —
- The decision for slot 50–99 files is made by the sidecar name alone; no file is opened.
- A loose subtitle that is unreadable or lacks a media hash counts as work, not as a skip.

## QA-09 — TMDb answers are cached in the plugin database

Every TMDb answer is deposited in the plugin database and answered from there. A cache handler intercepts every GET request to `api.themoviedb.org` and returns the stored 200 response when available; only a miss reaches the network, and the key is the address without `api_key` prefixed with `url:`. The plugin database is attached on every path where a context arises.

**Why** — Because repeated TMDb requests for the same title waste network calls and their answers disappear on restart.

**Ohne Test** — TMDb caching intercepts live network calls; the cache hit path is only observable when the same query runs twice in production.

**Details** —
- Only status 200 responses are stored; errors are not answers.
- An answer with an id is kept for 180 days, a miss for 7 days; cleanup at start removes expired entries.
- Without an attached plugin database the resolver works in memory only.
- Stored keys cover resolver questions such as `imdb|tmdb|gefunden|istSerie`, `imdb:<tmdbId>|S`, `tmdb:<imdbId>|M`, `showByEp:…`, and `1`/`0`.

## QA-10 — Log category and source naming

The log category is `Sub Scribe`. Log lines name the source that answered: `UPLOADED`, `UPLOAD FAILED`, and `SKIP` carry the source, and the download line names its source directly after `SAVED`. The tvst family logs every inquiry in both directions at Debug level as `API call` and `API response` lines that name method and path, never the query; a Verbose summary line names the identifier and hit count.

**Why** — Because a log without a source or without evidence of the inquiry cannot be verified.

**Ohne Test** — Log source naming is a text-formatting rule; the exact line prefixes are asserted by the logging test suite.

**Details** —
- The assembly name is `Jellyfin.Plugin.SubdlSync`; stored paths and routes depend on it.
- Stored keys and GUI routes remain unchanged.

## QA-11 — Rate limits apply after real work

Rate limits hang on the external request and on the real transfer. The hourly limit applies only after an external API is asked, and the API pause applies only after a real request to an external API. The transfer rhythm is applied after a file is actually deposited, both for the main track and for a hearing-impaired variant; dry-run transfers wait for nothing.

**Why** — Because limiting every processed file regardless of network use adds idle time when only the local database answers.

**Details** —
- The pause does not sit before the fetch; only a successful transfer pays the rhythm.
- The HI version and main track each pay the transfer pause; the kept original version without significance counts along.

## QA-12 — tvst page and series caching per run

The episode page and the tvst series list are fetched once per run and remembered for that run only. The client remembers page headings, episode lists per series and season, and the resolved episode page; the episode list is discarded when a show is created or on explicit invalidation per season. The series and movie numbers from tvst are stored in the plugin database on download too.

**Why** — Because re-fetching immutable lists for every candidate creates quadratic network load.

**Ohne Test** — tvst page caching is per-run state; cache invalidation is only triggered by real show creation or manual invalidation.

**Details** —
- An empty series-list answer is never stored.
- A real creation discards the cached plugin database list.
- The fields `MediaEntity.TvstShowId` and `MediaEntity.MsubMovieId` are written on the download path as well as on upload.

## QA-13 — Language filtering per page and per-source marks

Each page carries only its own languages. The seeder checks whether a page carries any of the file's tagged languages before checking the mark, and the marks stay per source. If a page carries none of the tagged languages, the entry is skipped for that source; an untagged track keeps the entry open.

**Why** — Because sending unsupported languages through the chain wastes calls and blocks file marks.

**Ohne Test** — Language filtering depends on the source's real language list; the skip path is only exercised against live or realistic page data.

**Details** —
- tvsubtitles.net uses 24 language codes; moviesubtitles.org uses 13 plus ISO3 aliases.
- SubDL is not filtered; it has its own wider language set.
- The pair question compares spelling and HI flag exactly, so it is stricter than a plain mark check.

## QA-14 — tvst family as one source in the GUI

The tvst family has one switch per direction in the interface; the two addresses are data fields, not controls, and TMDb decides which address an object gets. Neither tab carries a `tvst` heading. Every setting that concerns only one source carries a source badge inside the switch text.

**Why** — Because two address switches and a family heading make the interface look like separate sources when the family behaves as one source with two addresses.

**Ohne Test** — The tvst family GUI layout is a configuration-page structure rule; it is checked by the configuration-page regression suite.

**Details** —
- The badge is marked `SubDL only` or `TVST only` and sits inside the text span so the Jellyfin checkbox outline chain stays intact.
- For download, `null` counts as on for the effective state.
- The order selection names "tvst first".

## QA-15 — Field-shape checks for SubDL and tvst answers

SubDL and tvsubtitles.net answers are both checked for field shape and share one report class. A documented field with a wrong value is reported by attribute and subtitle, the hit is dropped, and the run continues. A foreign number in a SubDL field costs only that hit, is logged, and does not stop the run. A field with an undocumented shape is dropped, counted, and visible in the run summary without an individual report.

**Why** — Because malformed metadata must not tear down the whole run and should be reported precisely.

**Ohne Test** — Field-shape checks handle malformed live API responses; the error branches are only triggered by real foreign-server anomalies.

**Details** —
- SubDL shape checks cover the film block, quota answer, own subtitle list, and upload answer.
- tvst checks cover language against the page's 24 codes, rip against the seven values or empty, and season/episode within the accepted ranges.
- The report has four lines: `Metadata format mismatch.`, `Attribute: … (documented: …, received: …)`, `Subtitle: <id> (<release>, <lang>)`, and `Automated report by …`.
- Undocumented-field hits increment `LastRejectedByFormat` and flow into the run's closing line via `summary.RejectedCandidates`.

## QA-16 — Report dispatch flushes before detach

The report dispatch keeps running until the flush is done, so the number of accepted reports in the statistics matches the number in the log. The flush completes before the trace listener is detached.

**Why** — Because detaching the listener before the flush hides the POST evidence of accepted reports.

**Ohne Test** — Report flush timing is a concurrency concern; the listener detach order is only observable under real async timing.

## QA-17 — Failed cycles mark the direction as failed without logging

A failed cycle sets the affected direction's outcome to Failed and leaves the detail empty. No exception message, stack trace, or other explanatory text is logged in the cycle path.

**Why** — Because the operator wants the failure state recorded on the worker row without additional log noise.

**Ohne Test** — Failed cycle handling is an exception-handling rule; the empty detail is only verified when a real failure occurs.

## QA-18 — Specification is checked like code

The specification is checked like the code, so a section that loses a rule turns red.

**Why** — Because a missing rule in the specification must surface as visibly as a failing test.

**Ohne Test** — Specification-as-code is enforced by `scripts/tests/spec-doc/check.py`; it is a meta-check, not a product test.
