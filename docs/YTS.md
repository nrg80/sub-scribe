# yts-subs.com — the subtitle archive of the YIFY films

yts-subs.com is not a subtitle library of its own either: it collects subtitles for the **YIFY/YTS film
releases**. The footer says it plainly — the site is *not* operated by YTS and is not connected to it.
Films only: a series id answers `404` (measured on `tt0944947` and `tt0903747`).

It is addressed by the **IMDb id** and by nothing else: `/movie-imdb/tt0133093`. There is a name search on
the site, but the run holds the id — and a name would return the sequel and the remake along with the
film. A TMDb id does not exist here; when a title arrives with nothing but a TMDb id, the run's own TMDb
ladder resolves the IMDb id first (F-M66), and only then is this source asked.

The site carries **no account**. There is no key, no login, no captcha and no robots restriction —
measured, the whole path from page to file runs without a cookie.

## How it is wired

The wiring follows the checklist of the specification, §21.

- The engine reports `UsesEngineEndpoint = true`. Without that line the run keeps the source out of its
  question order **silently** — card on, lamp green, zero requests.
- The source sits on **seat 5 of 8**, directly in front of moviesubtitles.org (operator instruction
  20.12.2026: „bitte einbauen, vor moviesubtitles"). It answers faster than that site and carries far
  more films — but its strength is English, so it stands behind the sources that carry German.
- The direction switch lives in its own file (`sources/yts.json`) like every other source's.

## What it is

- **Search** — `GET /movie-imdb/tt0133093` returns one table with a row per subtitle file. Every row
  carries rating, language, release, uploader and its own link `/subtitles/<slug>`. The page lists **all
  languages at once**, so one request serves every target language of the run (measured: 229 rows for
  The Matrix).
- **Download** — `https://subtitles.yts-subs.com/subtitles/<slug>.zip`. The detail page hands the same
  address out base64-encoded; it is always derivable from the slug (measured on two films: identical), so
  a fetch costs one request and no page in between. The ZIP carries **exactly one** subtitle file —
  measured: `Inception-German.srt`, 139.956 B inside a 34.682 B archive.
- **Language** — the row prints it (`<span class="sub-lang">German</span>`) and the slug carries it
  (`…-german-yify-119081`). Both are read; the longest known spelling wins, so `chinese-simplified` is
  never mistaken for `chinese`.

## What it cannot do

No series, no upload, no reporting, no quota and **no hearing-impaired mark**. The columns of a row are
rating, language, release, uploader, download — a variant claim would be an invention, so the source
declares `CanHearingImpaired = false` and stays out of any request that asks for one.

## What is kept of this source

- **Files** — the unpacked subtitle under `yts-<slug>.srt` in the shared archive cache. The bytes are
  passed through unchanged: one sample arrived as cp1252, so the store never re-encodes.
- **Search answers** — the parsed row list in the answer shelf, once per key and window
  (`CachedSearchEngine`). The source offers no container, so pack and single question share one key
  (F-M1118) — for this source they are the same question anyway.
- **State** — nothing. There is no quota to remember.

## The coverage, measured on 20.12.2026

Films per language, from the site's own language pages (pages × 20 per page):

| Language | Films | Language | Films |
| --- | --- | --- | --- |
| English | ~48.100 | German | ~3.900 |
| Arabic | ~19.300 | Polish | ~3.700 |
| Spanish | ~14.300 | Czech | ~2.800 |
| Greek | ~13.000 | Japanese | ~2.300 |
| French | ~11.600 | Russian | ~2.100 |
| Dutch | ~10.100 | Ukrainian | ~1.520 |
| Swedish | ~7.500 | Hindi | ~620 |
| Turkish | ~7.100 | Chinese | ~60–80 |
| Korean | ~6.900 | | |

That is why this source stands where it stands: it is the strongest English source of the eight, and a
weak German one. Per film it usually carries **one** file per language — no variants, no packs
(measured: Dune 253 files, 3 of them German; Oppenheimer 116, 1 German).

## The language table

84 of the site's 90 spellings are mapped, harvested from the site's own language menu and matched
against the house language table. Six are a **deliberate skip** and count for the stamp (F-M561): four
carry two languages at once (`english-german`, `bulgarian-english`, `dutch-english`, `hungarian-english`)
and two name no language (`big-5-code`, `none`). A row with such a spelling produces no candidate — it
must never land in a foreign bin.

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
