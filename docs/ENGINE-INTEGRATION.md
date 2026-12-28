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

Name the limits — per day, per hour, per minute — and the reset. Errors and throttles are counted
per source, not per run. **The reaction is one rule for every source (F-M1197)**; a new engine
inherits it and does not re-decide it.

- **An answer is an answer; a miss is a miss.** A 2xx whose body parses is an answer, also when it
  carries nothing: an empty search is `NoSearchBase`, costs no strike and reads `HTTP 200, 0 hit(s)`
  — `no answer, 0 hit(s)` is printed only when no status arrived at all (`SiteTrace.Answer`). A
  malformed body is an answer too and is never retried (F-M232); only a transport fault is repeated:
  3 attempts, 1 s base backoff doubling (F-M1207 c).
- **Slow is retried, silent is not.** A bodyless 429 (GET) walks the ladder 5×, 25×, 125× the API
  pace (`PacingHandler`, F-M1201/F-M1206) and costs the first strike after the third retry; a POST
  is not retried by it (F-M58). A request without an answer within the answer timeout (125× the
  pace, 62.5 s at the default 0.5 s tick) costs one strike at once and is not retried (F-M1211); a
  thrown network failure counts the same way (F-M1212), a caller stop never does. A 5xx is an answer
  and costs a strike (F-M871).
- **Three strikes within the window** put the source aside for the rest of the run and arm one hour
  fire (hour after next + 5–35 minutes, F-M898/F-M902) — one rule for every source since F-M1197.
  The window is 1200× the API pace (600 s at 0.5 s, F-M1208); the log names the source and the
  window.
- **At once, without a strike,** leave only a refused key (401/403, `AuthFailed`) and a confirmed
  spent allowance (`Spent`/`Paused`, F-M829/F-M835) — the latter with its fire. Before a silent
  source is struck, its download allowance is read once per run (F-M941): `Spent` or `Paused` takes
  it out without a strike and arms the fire.
- **A spent allowance is a stop plus one fire per direction, never a wait inside the run**
  ([QUOTA.md](QUOTA.md)) — subsource.net's minute window is the one exception, it is sat out.

### What a valid call is

What the client sends, and what it accepts as an answer. A body that does not match this shape is
an answer for the engine (no retry), not a reason to try again.

| Source | Address and credential | What counts as an answer |
|---|---|---|
| SubDL.com | `api.subdl.com` (files on `dl.subdl.com`); key in the query `api_key=…` on the v1 routes and `/api/v2/me`; the v2 API also takes `Authorization: Bearer` or `X-API-Key` | 2xx with `status:true`; 401/403 is `AuthFailed`, 200 + `status:false` is an empty search |
| opensubtitles.com | `api.opensubtitles.com/api/v1`; `Api-Key` header plus the account as JWT in `Authorization: Bearer` — without either no request leaves | 2xx with a `data` array; 403 without a key (`You cannot consume this service`) |
| subsource.net | `api.subsource.net/api/v1`, GET only; `X-API-Key` header — a missing key is refused before the request | 2xx JSON with `pagination`/rows; 401 `API key required` without a key; the download is a ZIP, decided on `PK\x03\x04`, not on the Content-Type |
| wyzie.io | key in the query (`&key=…`); the documented header `X-Wyzie-Key` answers 401 — search by IMDb or TMDb id only | 2xx JSON array; 404 `No subtitles found`; `GET /usage` is free |
| tvsubtitles.net | no API, no key, no account — HTML pages, addressed by series name | 200 with the expected episode page; a missing entry is no hit |
| moviesubtitles.org | no API, no key — letter list and film page | 200 with the film table; `not-found` skips the candidate |
| subf2m.co | no API, no key — HTML search and language pages | 200 with the listing |
| addic7ed.com | no API, no key — name search only; a download needs the page as `Referer` | 200 with the table; a download without `Referer` is a 302 and no body |
| yts-subs.com | no API, no key — `/movie-imdb/<id>`, IMDb id only | 200 table; the ZIP address follows from the row's slug |

### Exhausted, slow, silent, empty

| Source | Allowance spent | 429 / slow | No answer | Nothing found |
|---|---|---|---|---|
| SubDL.com | `daily_limit` in the body skips the ladder into the daily recovery (F-M1210); the 500-an-hour upload ceiling arrives as 200 with a refusal and takes it out | ladder; bodyless `service_busy` is overload, not allowance (F-M58) | strike, 125× timeout | empty list, no strike |
| opensubtitles.com | 20 downloads a day (signed in), `reset_time_utc`; search is free, but a spent download allowance takes the source out of the run (F-M847) | burst 429 walks the ladder | strike, 125× timeout | 200 with `total_count: 0` |
| subsource.net | hour and day bucket each: out of the run + one fire (own backoff, F-M830/F-M898); no separate download allowance | minute window is sat out: reset + 3–5 s (F-M830), after the 5/25/125 ladder | strike, 125× timeout | 0 rows is an answer — also for a wrong language value; a wrong parameter name is ignored and returns all languages (filter client-side) |
| wyzie.io | 1000 requests a day, shared by search and download, read from `/usage`; a held key answers 403 → `Spent` | 429 or 402 → `RateLimited` with the `Retry-After`; the run respaces | strike, 125× timeout | empty array or 404 `No subtitles found` |
| tvsubtitles.net | no allowance (`CanQuota` false) | 429 never observed; ladder applies | strike, 125× timeout | episode page without an entry |
| moviesubtitles.org | no allowance | ladder; 5xx costs a strike (F-M871) | strike, 125× timeout | film record without the entry |
| subf2m.co | no allowance; sets no rate header | ladder; a container without the wanted episode is a named fetch fault | strike, 125× timeout | empty page, no key match |
| addic7ed.com | no allowance | ladder; 429 never seen at the measured 1 s pace | strike, 125× timeout | `0 results found` |
| yts-subs.com | no allowance | ladder | strike, 125× timeout | empty table |

The per-source papers carry the same facts in their own words, with what was measured:
[SUBDL.md](SUBDL.md), [OPENSUBTITLES.md](OPENSUBTITLES.md), [SUBSOURCE.md](SUBSOURCE.md),
[WYZIE.md](WYZIE.md), [TVSUBTITLES.md](TVSUBTITLES.md), [MOVIESUBTITLES.md](MOVIESUBTITLES.md),
[SUBF2M.md](SUBF2M.md), [ADDIC7ED.md](ADDIC7ED.md), [YTS.md](YTS.md).

## 5. Tests and papers

- A suite under `scripts/tests/<name>/`, or checks in an existing one, plus the entry in
  `scripts/tests/counts.json`.
- One requirement in `SPECIFICATION.md` (§22 for the contract, §9 for the API) and one test in
  `TESTS.md`.
- A page like [SUBSOURCE.md](SUBSOURCE.md): what it is, which media reach it, the paths, languages,
  jobs, cost, failures and what is not proven.
- This page: add the source to the table below.

## The sources today

One paper per source: [SubDL.com](SUBDL.md), [opensubtitles.com](OPENSUBTITLES.md),
[subsource.net](SUBSOURCE.md), [wyzie.io](WYZIE.md), [tvsubtitles.net](TVSUBTITLES.md),
[moviesubtitles.org](MOVIESUBTITLES.md), [subf2m.co](SUBF2M.md), [addic7ed.com](ADDIC7ED.md) and
[yts-subs.com](YTS.md). Every one of them keeps its parsed search answer on the shelf and its files
in the archive store, API and HTML alike (F-M980/F-M989) — the lifetimes are in
[CACHING.md](CACHING.md).
