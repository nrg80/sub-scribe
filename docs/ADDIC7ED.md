# addic7ed.com — a name, a number, a referer

addic7ed.com is an old PHP site with no interface at all: HTML pages, numeric language ids, and a
download that refuses to hand out the file without a `Referer`. Everything below was measured on
20.12.2026 with `curl` against `https://www.addic7ed.com` — 36 requests, no account, no cookie, a
browser user agent. `robots.txt` blocks three audit bots (`SiteAuditBot`, `SemrushBot`, `Xombot`) and
nothing else; there is no `User-agent: *` block and no `Crawl-delay`.

It is the **ninth source** and sits on **seat 4 of 9, directly in front of tvsubtitles.net** (operator
instruction 20.12.2026: "Sitzplatz DIREKT VOR tvst"). It carries German — 16 German versions for one
season-1 episode of *Game of Thrones* — and both media types, but the way in is a name only, so it must
not lead the sources that can be reached by an id.

## The route

| Step | Request | Answer |
|---|---|---|
| name → title | `GET /search.php?search=<name>` | **302** onto `/show/1245` (series) or `/movie/105322` (film) when the title is exact |
| … when it is not exact | same | **200** with a flat list of **episodes**, `50 results found` at most |
| season table | `GET /ajax_loadShow.php?show=1245&season=1&langs=\|11\|&hd=-1&hi=-1` | **200**, the 11-column table of the whole season (16 German rows) |
| episode page | `GET /serie/<Show>/<S>/<E>/<langid>` | **200**, 4 blocks for German; **404** without the language segment |
| film page | `GET /movie/105322` | **200**, one block per file, all languages in one page |
| download | `GET /original/<subid>/<version>` or `/updated/<lang>/<subid>/<version>` | **200**, `text/srt` — **only with a `Referer`** |

The redirect is not read off the header: the run's `HttpClient` follows it, and the page the answer ends
on names the kind (`/show/1245`, `/movie/105322`). Only when the site answers the search page itself is
the flat list read; it names episodes, not titles, and is capped at 50 rows — with a partial name the
wrong season wins from the top of that list.

**There is no identifier route.** `search.php?search=tt0944947` and `?search=0944947` both answer
`0 results found`, and the series page (189 KB) carries neither `imdb.com`, `themoviedb`, `thetvdb` nor a
`tt\d{6,}` anywhere. A run that knows only an IMDb or TMDb id cannot enter this source.

## The languages are numbers

The site carries 65 languages plus `All`, all of them numeric:
`1` English, `4` Spanish, `8` French, `11` German, `24`/`41` Chinese (Traditional/Simplified), `61`
Klingon, `69` Spanish (Argentina). The filter field is **pipe-separated** (`langs=|11|`, several:
`|38|41|30|`), not CSV, and `hd`/`hi` are tri-state (`-1` all, `0` no, `1` yes).

Two traps, both measured:

- `langs=11` **without** the pipes is read as English without a word of complaint (87 rows, all
  `English`). The format is not a nicety, it is the question.
- A **wrong or unknown language** is not an error. `/serie/…/1/1/de` (text code), `/serie/…/1/1/999`
  (invalid id), Klingon and Hindi all answer **HTTP 200 with the whole list in every language** — 39
  rows, no 404, no message. The engine therefore checks the language of **every row** before it builds a
  candidate; a filter that trusted the question would hand an English file over as German.

`Addic7edLanguages` is the table: house code (ISO 639-2/T) → id, and id **or** printed name → house
code. It was harvested from the site's own option list and is checked against a saved page: all 65
entries, same id, same spelling, nothing missing and nothing invented.

## The download needs a page as `Referer`

| Request | Answer |
|---|---|
| `GET /original/42883/1` **without** referer | **302** onto the episode page — the file never arrives |
| with `Referer: …/serie/Game_of_Thrones/1/1/1` | **200**, 46.432 B, `text/srt` |
| with a referer on another page of the same domain | **200**, byte-identical |

Any referer under the domain is enough; it does not have to be the matching page. The handle the search
hands out therefore carries both — the page the row came from and the path of the file:
`a7ed:/movie/105322|/original/105322/3`.

The file address is **not derivable** and is taken over unchanged from the row. `/original/<subid>/<n>`
carries no language: `/original/42883/14` (from the English page) is English, `/original/42883/19` (from
the German page) is German, and the second number is a file index. Only `/updated/<lang>/<subid>/<n>`
names the language — which is why a client must never build the address out of language and episode.

The `content-type` header is worthless: it says `text/srt; charset=` (empty) resp. `charset=ASCII` on a
file that is UTF-8 without a BOM (626 non-ASCII bytes). The bytes travel unchanged and the run's own
decoder decides.

## One file per row — no container, no upload

- **No season ZIP.** `zip`, `torrent` and "download all" appear 0× on the front page, the series page and
  the episode page. The only multi-download is a checkbox form onto `/downloadmultiple.php`, and that
  answers **302 onto `/login.php`** without an account (the page's own `checkLogin()` says "Login before
  using this feature").
- **No upload.** `/upload.php` and `/add.php` answer **404** with the title *"Addic7ed - You shouldn't be
  here"*; editing needs an account ("You must be a user for a few days before you can make edits" stands
  at the edit links).
- **No report route, no quota, no key.** Nothing to log into, nothing to spend.

The row carries what the ranking needs, and it is richer than on most other sources: version name
(`Version FEVER, Duration:` resp. the table's `Version` column), `Completed`, hearing-impaired mark,
corrected mark, fetch counter, uploader. The hearing-impaired mark is the reason this source declares
`CanHearingImpaired = true`, and since one answer carries both sides of the split it also declares
`SearchSweepsBothHiSides` — the run sieves the side it wants after reading.

## Pace

Measured: five requests at 0.3 s distance answered five times **200** (answer times 0.49 s, 0.90 s,
0.60 s, 0.61 s, 1.34 s), no 429, no 403 and no captcha in 36 requests; the server is `nginx` with
PHP 5.4.16 and no CDN header. The source names **one second** between two requests — the cushion the
measurement supports. Each version costs its own request: a season in one language is up to 10–20
requests, because there is no pack to buy.

## What the engine says about itself

| Capability | Value | Why |
|---|---|---|
| `ServesSeries`, `ServesMovies` | true, true | `/show/1245`, `/serie/…` and `/movie/105322` all answer |
| `SearchesByName` | true | the only route; ids answer `0 results found` |
| `SearchesByImdb`, `SearchesByTmdb`, `SearchesByHash` | false | no id anchor on the site |
| `CanHearingImpaired` | true | the row and the block carry the mark |
| `CanUpload`, `CanReport`, `CanQuota` | false | no route, no account |
| `CanOfferSeasonPacks`, `CanSeasonPacks` | false | no ZIP, `/downloadmultiple.php` needs a login |
| `UsesEngineEndpoint` | true | without it the run never asks the source |
| Fields | `downloadEnabled` only | no key, no account, no library |

One known gap, stated rather than hidden: the status page carries eight tiles and has **no light for this
source** yet. Its requests are counted in the traffic table (`SourceTraffic.KnownKeys`) and its searches
appear in the log and in the answer lines, so a silent source is still visible there.

## The two failures this source is built against

1. **The silent language misdirection.** An unknown language answers 200 with everything. The check
   stands per row (`Addic7edLanguages.FromSite(row.Printed)` against the requested code), and the test
   proves it on the real table: the same German season yields four candidates for `DEU` and **zero** for
   `FRA`.
2. **The missing referer.** A download without one looks like "no access" (a 302, no body). The handle
   carries the page, the client sets the header, and the test reads both facts out of the code.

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
