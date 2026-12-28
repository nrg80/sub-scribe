# wyzie.io — one interface, thirteen libraries

wyzie.io is not a library of its own. It is a JSON interface in front of thirteen subtitle libraries,
which the service exposes under **NATO codenames**: `charlie`, `oscar`, `quebec`, `xray` and nine more.
Which sites hide behind them is not published. The codename is therefore what the plugin passes.

It is never asked by a title. The search runs on the
**IMDb id** (`tt0133093`) or, when that is missing, on the **TMDb id** (`603`). Measured on 20.12.2026: a
bare number answers The Matrix like the `tt` id does, and the operator's rule is "nur über imdb oder tmdb
id".

The interface answers four things that matter here: a search, a per-file download link, a usage counter
and a list of the live libraries. It has **no upload route and no reporting route**, so this source only
downloads. That is a statement about the interface, not about the sites behind it.

## How it is wired

The wiring follows the checklist of the specification, §21. Three points apply to this source directly.

- The engine reports `UsesEngineEndpoint = true`. Without that line the run keeps the source out of its
  question order **silently** — card on, lamp green, and zero requests.
- Every declared field has a reader. The four free libraries, the nine Pro libraries and the AI switch
  are all read in the engine constructor, not only shown on the card.
- The source sits on the **last seat**, behind opensubtitles.com — F-M1127 reset the default order
  (subsource.net, subf2m.co, addic7ed.com, tvsubtitles.net, yts-subs.com, moviesubtitles.org,
  SubDL.com, opensubtitles.com, wyzie.io) and with it the earlier "vorletzter vor os" (F-M1118). Four
  carriers state that order and all four agree: the seat list, the built engine list, the status block
  of the page and the stored `SourceOrderList`.

## What it is

- **Search** — `GET /search?id=tt…&language=de&source=charlie,oscar&key=…`. The answer is a JSON array,
  one row per subtitle file. Rows carry `language`, `release`, `releases`, `fileName`, `source`,
  `isHearingImpaired`, `ai`, `machine` and a `rank`.
- **Download** — every row carries its own `url` with an encrypted `tok`. That link needs no key, lasts
  60 days and opens exactly that file. Measured: `text/plain`, a plain SRT, no ZIP.
- **Usage** — `GET /usage?key=…` is **free on every key**. It names the balance, the day limit and the
  reset, and it is the only quota source this plugin reads without spending a request.
- **Libraries** — `GET /sources` lists the live libraries and their tier. It needs no key.

The search is billed **per library named**, not per call. Four free libraries cost four requests, one
costs one. `machine=exclude` costs nothing extra and drops the machine-translated rows before paging.

## The key goes into the query

The documentation advertises a header, `X-Wyzie-Key`. Measured on 20.12.2026 that header answers
`401 API key required`; only `&key=…` works. Two consequences follow, and both are in the code.

- The client never logs a request URL. `WyzieClient.Redacted` is the only form that may be printed.
- The settings field is a secret like the SubDL and subsource.net keys, and it never leaves the file.

## The libraries are the switches

Thirteen switches, and their defaults are the decision of the operator (20.12.2026: "dann alle bitte …
aber nur die freien voreingestellt und die anderen mit pro gekennzeichnet").

| Field | Label | Default | Meaning |
|---|---|---|---|
| `downloadEnabled` | Download | on | the source takes part in downloads |
| `apiKey` | API key | empty | the free key from `sub.wyzie.io/redeem` |
| `charlie` … `xray` | the codename | **on** | the four libraries a free key may query |
| `foxtrot` … `delta` | the codename | **off** | the nine libraries that need a Pro key |
| `aiTranslations` | KI-Übersetzungen | **off** | takes machine-translated rows along |

The four free switches are on because they are the part of this interface a free key can actually use.
The nine Pro switches are off because a free key cannot query them and every name in a search costs a
request. Turning one on is a deliberate act, and the card says "Pro library" next to it.

## Machine translations are dropped by default

Every row carries two flags: `ai` for a subtitle translated on the fly by the service, and `machine` for
a provider file that is machine translated. With the AI switch off the search sends `machine=exclude`.
That drops both kinds before paging and costs nothing.

The engine checks the flags a second time on the answer. The switch decides the query, and the answer is
still filtered — one of the two would be enough, and neither is expensive.

## Languages — two letters, taken from the house table

The interface speaks **ISO 639-1**: `language=de`. The house carries `DEU`. The table in
`WyzieLanguages` is not written out by hand; it is built from `LanguageTable.Rows`, so it cannot drift
apart from the store when a language is added there.

An unknown code is not refused with an empty list. Measured: `tt0133093` with a nonsense code answers
`404`, while the documentation warns that other codes return rows in whatever language. The engine
therefore checks the `language` field of every row against the requested one instead of trusting the
query.

## The handle carries the download link

`SourceFetchRequest` carries no URL, so the handle carries it: `wz:<id>:<base64 url>:<base64 name>`.
Both parts are base64 because the link itself contains `/`, `?` and `&`. A handle that does not start
with `wz:` is refused, and a part that is not valid base64 leaves the URL empty — the fetch answers
`NotFound` instead of guessing.

## Where it sits

The last seat, behind opensubtitles.com. The default order since F-M1127 is `subsource.net`,
`subf2m.co`, `addic7ed.com`, `tvsubtitles.net`, `yts-subs.com`, `moviesubtitles.org`, `SubDL.com`,
`opensubtitles.com`, `wyzie.io`.

## What it costs and what it limits

A free key carries **1 000 requests per day**, shared by searches and downloads. There is no separate
download allowance, so the number in the bar is one pool. That is why only one row appears: the search
direction answers "searches and downloads share one balance" instead of repeating the same figure.

`GET /usage` is free and is asked for the lamp and for the bar. A held key reports `Spent` whatever its
balance says, because every billed route answers `403` in that state.

The rate brake is the run's own (`MinCallPauseSec`). The interface answers `429` with `Retry-After`; the
client reads it and the engine maps `429` and `402` to `RateLimited`, so the run spaces the source out
instead of hammering it.

## What is kept of this source

Two things, two homes.

- **The search answer** — the parsed hit list, in the answer shelf beside the plugin database. The rules
  are the common ones: 60 minutes with hits, 30 minutes for an empty list, the parser version in the key.
  The question is asked **wide**: all target languages of the run in one answer, and one key for a pack
  question and a single-file question, because this source offers no pack and cannot answer them
  differently. Narrowing happens after the read.
- **The file** — the bytes, in the archive store under `wyzie-<id>.srt`. A row is one file, so the store
  wraps it into a one-entry container itself (F-M980). A second request for the same row costs nothing;
  measured on 20.12.2026: first fetch 89 493 B from the net, second fetch the same bytes from the store
  with `ServedFromCache`.

The quota is never kept. It is read live, every time; a stored number would be yesterday's.

**An episode cannot be dropped from the key here.** Measured on 20.12.2026: `season=1` without an
episode answers `400`, `episode=1,2` and `episode=all` answer `400`, and `episode=0` answers `404`. The
interface has no season-wide search, so a series is asked per episode and each episode carries its own
row. That is a limit of the source, not a decision of the cache.

## Where it fails and how we answer

- **Zero hits are an answer.** An empty array or `404 No subtitles found` yields no candidates and no
  fault; the run's condensation line shows `HTTP 200, 0 hit(s)` or `HTTP 404, 0 hit(s)`.
- **A wrong or missing key** is `AuthFailed` on `401`/`403`, with the source's own message.
- **A spent balance** is `429` or `402` and maps to `RateLimited` with the `Retry-After` the answer named.
- **An unknown language** is a no-search-base with the language named — the same shape the other sources
  use — when the house table does not know it at all.

## The checks

`scripts/tests/sources` carries the block for this source. It holds the field list, with the four free
switches on and the nine Pro switches off, and the seat order in all four carriers. It also holds the
cache binding: the read **and** the write, because a read alone passes every presence test while the
store stays empty.

The wire itself was measured on 20.12.2026 with the real key. `usage` was readable and named a free key
with 1 000 requests a day. A search of `tt0133093` in German answered 14 rows at a cost of four
requests, and the first row downloaded as 89 493 bytes of plain SRT with 5 923 lines. The second call
came from the store. An unknown language answered 0 candidates, and the AI switch off dropped the
machine rows before the answer.

## Where the rules live

F-M1118 in §22 of `SPECIFICATION.md` states the requirement; this paper is the reading view of it. The
code lives in `Jellyfin.Plugin.SubdlSync/Sources/Wyzie/` — `WyzieClient.cs` (search, download, usage,
parsing), `WyzieEngine.cs` (seat, fields, the libraries, the handle, the cache), `WyzieLanguages.cs`
(the two-letter table) and `WyzieStatus.cs` (one lamp, one counter).

## The third strike carries a fire (F-M1130, F-M1207)

Operator order 20.12.2026: "Also überall wo kein api mitlauft plus subsource hourly wie gehabt."
Before the first strike, a 429 is retried three times inside the API pace — first at 5×, then at 25×, then at 125× the pause (F-M1201).
Three failures inside the strike window (F-M966/F-M1207) take this source out of the REST of the run, the
same shape an exhausted hour budget has. They also arm a dedicated fire by the hour rule: the anchor
is the hour after next, plus 5 to 35 minutes of jitter — exactly the rule after an empty subsource
hour (F-M898/F-M902). The source comes back on its own, once, without a user.

Since F-M1197 (operator order 28.12.2026: "Keine Sonderrolle für subdl") the rule holds for **every**
source. F-M1207 replaced the fixed 120-second window and 30-second timeout with values derived from
the API pace. F-M1208 widened the strike window to 1200× the API pace (600 s with the default 0.5 s
tick). The split by quota capability (F-M1130) and the forced pause (F-M890) have fallen.

F-M1211 adds: a request that gets no answer within the answer timeout (125× the API pace) is one
strike at once and is not retried. Only a 429 walks the 5/25/125 ladder first; a silent server counts
as a fault immediately.

F-M1212 adds: a thrown network failure (timeout, socket error, `HttpRequestException`, `IOException` —
anything `TransientRetryHandler.IsTransient` classifies as transient) counts as a strike just like a
returned Transient fault; caller cancellation is rethrown and not counted.
