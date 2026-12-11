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

## 3. The answer shelf — do not skip this

The shelf is `ApiSearchCache`, reached through `ApiSearchCacheHandler` in the HTTP chain. A source joins
it with **one entry** in `ApiSearchCacheHandler.Policy`: host, path and the lifetime of that question.

- **A stable identity may live long.** An identifier or a season map changes rarely; days are fine.
- **A listing lives short.** Entries appear hourly. Half an hour to one hour is the range that pays
  within a run without hiding new material.
- **A file is never cached here.** Downloads belong in `ArchiveDiskCache`. Addresses with `download`
  in the path stay out of the policy on purpose.
- **A miss lives shorter than a hit.** An empty answer must not hide a title that appears tomorrow.

A source without an entry is asked every time and nothing is stored. That is deliberate: a fifth
source inherits the shelf when someone writes its rule, not by accident.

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
