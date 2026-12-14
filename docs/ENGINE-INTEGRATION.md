# A new source — the integration list

A source is not finished when it can search. It is finished when the pipeline, the shelf, the quota and
the papers know it. This page is the list, in the order the work is done, and it exists because one
step is easy to forget: the answer shelf. A source that is not entered there is asked on every run,
and nobody notices, because it works.

## 1. The contract it answers

Choose one of the three contracts in [CONTRACTS.md](CONTRACTS.md) for every job: search, fetch, send,
report, ledger, inquiry. A job the source does not offer is left out, not answered with an empty
result. Write down the choice before writing code; a source that answers "everything" answers nothing
precisely.

## 2. The engine

Put the engine under `Sources/<Name>/`, implement `ISubtitleSource` (or the narrower interface it
declares) and register it in `SourceRegistry`. Rules that already exist and are not re-decided here:

- **One client, from the context.** `context.Http` is the only HttpClient a source uses. A source that
  builds its own leaves the pacing chain and the shelf behind, and both were built once for all.
- **Its own credential file.** The access sits in the source's own file, never in the plugin
  configuration (F-M729/F-M730).
- **Its own traffic counters.** Report through `SourceTraffic` so the run summary names the source.

## 3. The two stores — every new engine goes through both

Betreiber-Regel 12.12.2026: **jede neue Quelle legt sich in beide Ablagen** — gleich, ob sie eine API hat
oder HTML liest. Das ist keine Kür und keine Frage der Bauart. Wer diese Zeile nicht erfüllt, fragt die
Quelle bei jedem Lauf erneut und ist damit fertig, bevor er angefangen hat.

- **The files → the file cache** (`ArchiveDiskCache`, F-M980). Every fetched body is stored under a key
  that names the FILE, never a shared page: `os-<file_id>`, `msub-<entry>`, `subsource-<entry>`,
  `subf2m-<slug>-<site>-<entry>`, or the archive key for a pack. A body that is not a ZIP is wrapped into
  a one-entry container first, and unwrapped again on the way out. Put happens after a successful fetch,
  read happens before the request — a hit costs neither a request nor a quota unit.
- **The search answers → the answer shelf** (`ApiSearchCache` + `Sources/CachedSearchEngine`, F-M989/F-M993). Every
  source that answers a search keeps the PARSED list (`SubtitleHit`), not the page. The decorator around
  the download endpoints does this for you as soon as the engine registers as an `IDownloadEndpoint`;
  anyone who bypasses that path writes the same two calls themselves. Key = the question plus the parser
  version, one lifetime per kind (search 60 minutes, page 120, empty answer 30).
- **The page → nowhere.** A search page of a site without an interface is 150–300 KB of menus, graphics,
  scripts and a session marker, and its charset depends on the language. Keeping the parse removes the
  charset question, the session question and the size question at once.
- **A stable identity may live long.** An identifier or a season map changes rarely; days are fine.
- **A listing lives short.** Entries appear hourly. One hour pays within a run without hiding new material.
- **A miss lives shorter than a hit.** An empty answer must not hide a title that appears tomorrow.
- **Never stored: state.** Quota, remaining requests and rate limits change with every request and are
  read live, every time. A stored state is a number from yesterday that a run would then decide on.

A source that fulfils neither store is not integrated, it is only wired. The two files to copy are
`Api/ArchiveDiskCache.cs` (read `TryGetBody` before, `PutBody` after) and
`Sources/CachedSearchEngine.cs` (the shape the wrapper expects — it sits around the engine, because
that is where a search is actually asked).


## 4. Quota and failure

Name the limits — per day, per hour, per minute — and the reset. A source that stops answering is
taken out for the rest of the run (F-M592) and must say so in the log. Errors and throttles are
counted per source, not per run.

## 5. Tests and papers

- A suite under `scripts/tests/<name>/`, or checks in an existing one, plus the entry in
  `scripts/tests/counts.json`.
- One requirement in `SPECIFICATION.md` (§22 for the contract, §9 for the API) and one test in
  `TESTS.md`.
- A page like [SUBSOURCE.md](SUBSOURCE.md): what it is, which media reach it, the paths, languages,
  jobs, cost, failures and what is not proven.
- This page: add the source to the table below.

## The sources today

- **SubDL** — search, fetch, send, report, ledger, inquiry. Shelf: search one hour, never a download.
- **OpenSubtitles** — search, fetch, send. Shelf: search one hour, never a download.
- **subsource.net** — search, fetch. Shelf: title lookup thirty minutes, page thirty minutes.
- **tvsubtitles / moviesubtitles** — search, fetch by page. No API, therefore no shelf entry.
- **subf2m** — search, fetch by page. No API, therefore no shelf entry.

The shelf itself is described in [CACHING.md](CACHING.md).
