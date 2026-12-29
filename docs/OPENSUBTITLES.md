# opensubtitles.com — the documented-API source

opensubtitles.com carries film and series subtitles in 105 languages and is the one source whose whole
interface is written down: a REST API with an OpenAPI file, a documented parameter list per
route and a documented download allowance. It answers on `api.opensubtitles.com` and it is the source that
brings identifiers we can trust — an IMDb id, a TMDb id or a file hash reaches the entry directly instead of
guessing at a release name.

This paper describes what the site does and where the limits are. The rules themselves stand in
`SPECIFICATION.md`, the vocabulary in `TERMS.md`, the boundary in `CONTRACTS.md`. Everything marked
*measured* was observed against the live API on 29.11.2026 with a real account; everything marked
*documented* stands in the vendor's own reference (see [References](#references)); the two are named apart
because a documented parameter and a measured answer are different claims.

## What it is

A REST service, `https://api.opensubtitles.com/api/v1`, with a second host for VIP accounts
(`https://vip-api.opensubtitles.com/api/v1`). Two authentications are used together: a static consumer key
per application in the header `Api-Key`, and a user session as a JWT in `Authorization: Bearer …`. A
`User-Agent` of the form `<app> v<version>` is required on every request.

The consumer key belongs to the application and not to an account — a new account therefore does not need a
new key, and one key can log several accounts in. The JWT is valid for 24 hours; the client caches it per
account, because about thirteen requests within a few seconds are answered with `429` — on `/login` as well,
which makes a re-login per call self-defeating (*measured*).

**One place does not use that cache: the status page** (F-M828, operator order 30.11.2026: „Login Ampel nicht
cachen"). Its login line signs in on every check (`SignInAsync(force: true)`), so a changed password shows up
there at once instead of waiting for the cached session to expire. The runs keep using the cache — they ask
often, and the `/login` limit is real.

## Which media reach it

Films and series both, and both are found by identifier before anything else is tried:

- a film by `imdb_id`, `tmdb_id`, `moviehash` or `query` (*measured*: 7 / 4 / 1 / 9 candidates for the four
  paths on one film),
- an episode by the **episode's own** IMDb id, by the series' **TMDb** id, or by its **IMDb** id together
  with `season_number` and `episode_number` (*documented* parameters, all *measured* to answer).

The ladder is the same for both kinds — **file hash → IMDb → TMDb → name** — and the hash is the first
question because it identifies the file and not a title. The id paths do not return the same set: the
episode's IMDb id answered 5 entries where the parent id answered 6, the union 11 (*measured* 29.11.2026),
so the questions are asked together and the answers merged.

Two traps, both *measured* on 30.11.2026 (Breaking Bad, S01E01, German):

- The **series' IMDb id in `imdb_id`** returns nothing (`total_count: 0`). A zero there is not evidence that
  the episode has no subtitle — the series id belongs in `parent_imdb_id`, and its TMDb id (`tmdb_id=1396`
  or `parent_tmdb_id=1396`) is a valid search key in its own right.
- **`season_number` and `episode_number` are not applied to the answer.** All three series queries returned
  the same 37 entries for a German S01E01 — the first of them S01E07. The engine therefore drops every entry
  that names another season or episode (entries that name neither stay), and the 37 became **8** candidates,
  exactly the 8 the episode's IMDb id yields.

## The mark after an upload

A subtitle that went up is recorded **per source**. The next run sees it as "already there" for that
source and leaves it alone (F-M824, *measured* 30.11.2026). The record is a row of the mark table keyed by
the source, `os` among them. The three older sites had a column of their own; this one had none, and the
writer was missing, so an upload stayed open for ever. The beta upload route does not return a usable
identifier in the accepted answer, so the mark is written with an `own:` id and a timestamp, like the other
sources that name none. See `docs/QUITTUNG.md` (F-M1222) for the rule shared by all four upload sources; the receipt is read back relaxed: any non-refusal value counts.

## The path (download)

Search, then download, then the link.

Search answers `data[]`, one entry per subtitle, each with `attributes.language`, `release`,
`hearing_impaired`, `fps`, `download_count`, `uploader`, `files[]` and `feature_details`. **Two identifier
spaces live in one entry and they are not interchangeable:** `data[].id` is the record id of the subtitle,
`data[].attributes.files[0].file_id` is the download id. `POST /download` wants the second one. Handing it
the first does not fail — it answers `200` with a valid SRT, takes one download from the allowance and
delivers a *different* subtitle from the other number space (*measured*: a German `Beauty and the Beast`
request delivered `Sanford and Son`, then `Street Fighter`, then `Duck Soup`). The engine reads `file_id`
from `files[0]` and nothing else, and an id that resolves to nothing is answered with `406 Invalid file_id`
rather than a substitute.

The download itself is `POST /download` with `{"file_id": …, "sub_format": "srt"}`, answering `link`,
`file_name`, `remaining` and `reset_time_utc`. The `link` is fetched **with** the same `User-Agent`: without
it the CDN answers `403` (*measured*). Documented extras that are still unused: `timeshift` in seconds and
`file_name` for the delivered name.

### The frame rate is converted on the server (F-M809)

`in_fps`/`out_fps` are part of the download body, and this source is the only one of the four that can do
the conversion: subdl.com, tvsubtitles.net and moviesubtitles.org deliver what they have. Before this
capability existed, the run's frame-rate pre-check threw such a candidate away — *measured* in one run:
`Die.Schoene.und.das.Biest.1991.German.Theatrical.Cut` and `…Extended.DVDRip` were rejected with
`25 vs 23.976024627685547 (>±1%)`, two German candidates lost to a mismatch the API could have fixed.

Measured on the real file (`file_id 578173`, authored at 25 fps, target 23.976 fps, 1103 cues in both
cases): the unconverted download runs `00:01:16,160 → 01:21:05,869`, the same file with
`in_fps=25, out_fps=23.976` runs `00:01:19,413 → 01:24:33,687` — a factor of exactly
`25 / 23.976 = 1,04271`, so the subtitles are stretched onto the slower video. The capability is
`SourceCapabilities.CanConvertFramerate`; the pre-check asks it instead of naming a source, marks the
candidate, and the two values travel in `SourceFetchRequest.InFps/OutFps` to the download body. A source
that does not read them is unaffected, and where the capability is absent the old reject stands.

Documented search filters that decide whether an entry is acceptable at all:
`hearing_impaired` (`include|exclude|only`), `foreign_parts_only`, `machine_translated` (**default
`exclude`**), `ai_translated` (**default `include`**), `trusted_sources`, `moviehash_match`, `order_by`,
`page`, `type` (`movie|episode|all`). The `ai_translated` default is the one to watch: the plugin's own
`allowAiTranslatedSubs` switch exists for subdl.com, and a source that silently includes machine-translated
entries would fill the library with what the operator switched off elsewhere.

### The handle, not the address (F-M808)

The two identifier spaces are not only an API matter — the *run* has to keep them apart too. A
candidate carries a `handle` (the value its own source's search handed out) and an `address` (`Url`:
where the entry lies at the source). Only the handle may be given to a fetch. This source used to
put its record id into the address field, and the download path used the address as the fetch
handle. The record id went out as a `file_id`, the API answered `200` with a valid file, and the
run measured `647` cues and the language verdict `HRV` for a German `Beauty and the Beast`
request (*measured*: the delivered file was `Sanford and Son S04E22`, Croatian). The same candidate fetched
by its handle delivers `1861` cues of German (*measured*). The candidate therefore carries `Handle`
separately, every fetch site prefers it and falls back to the address only for the legacy clients.
An `Address` that could be mistaken for an id is now the entry's page
(`https://www.opensubtitles.com/en/subtitles/<record id>`) so that a wrong value fails loudly with
`406` instead of delivering another film. The check block `(q)` in `scripts/tests/sources` holds the
shape.

## The path (upload)

`POST /subtitles/upload` is a beta route: the vendor's OpenAPI file does not carry it at all (*documented*
by absence), while the house's own Python uploader has used it since the `.com` accounts existed.

**Measured, and it corrects an earlier verdict.** An entry uploaded on 16.08.2026 17:02 was found again on
29.11.2026 through two different searches: by `moviehash=7e8023bb6254954d` (the hash that upload sent) and
under the episode it belongs to (`parent_imdb_id=7772588`, `season_number=1`, `episode_number=5`,
`languages=hi`) — entry `11822640`, file `12731085`, release `For.All.Mankind.S01E05.Into.the.Abyss.1080p.WEB-DL.6CH.x265.HEVC-PSA.mkv`,
`feature_details.feature_id 1048273` (type `Episode`, parent `For All Mankind`). So the route stores, links the
entry to its film or episode, and the entry is reachable — the earlier reading of "stores nothing anyone can
find, `feature_id: null`" came from a test whose form was evidently missing the linking fields.

What it does **not** do is attribute the upload: `uploader` is `Anonymous` with `uploader_id: null`, which is
why the documented own-listing (`GET /subtitles?uploader_id=<numeric id>`) answers zero for both house
accounts — measured, while the same query for a foreign uploader `1396899` answers 227 entries. No credit,
no rank, no listing under the account, and nothing to read back later. The form itself follows the house
uploader: `sublanguageid` in three letters, `subcontent` as Base64 of the **gzipped** raw SRT, `subhash` as
the MD5 of the **raw** SRT, plus `moviehash`, `moviebytesize`, `moviefilename`, `subfilename`,
`hearing_impaired`, `foreign_parts_only`, `imdb_id` and `high_definition`. `409` means "already in database"
and is an answer, not a failure.

Because nothing comes back — no credit, no submission id to follow, no listing under the account — the source
declares the upload capability while expecting nothing from it (F-M810). Anything that reads a credit must not
read it from here.

## Languages

`GET /infos/languages` returns 105 codes (*measured*), each with a two-letter code and a name. Our own store
speaks ISO 639-2 (`ger`, `eng`), the API speaks ISO 639-1 (`de`, `en`) in searches, and the upload wants the
bibliographic three-letter form again (`ger`, `eng`). Portuguese is the one language the site splits into
`pt-pt` and `pt-br`, and the two are kept apart.

## The four jobs

| Job | Question | Answer of this source |
| --- | --- | --- |
| search | which subtitles do you have for this title? | candidates with a handle, a language, a release name, HI flag, fps, download count |
| fetch | give me this subtitle | bytes as SRT, the site's file name, the file id as identifier, a content hash |
| send | take this subtitle | accepted, rejected, busy or failed — into a route that credits nothing |
| report | this entry is broken | not offered: no report or rating route exists in the API (*measured* `404`, *documented* by absence) |

Packs are not offered either: the API has no container form, so the source neither offers nor takes a season
pack, and the contract's pack question is answered "no" rather than "later". Titles are found by identifier
only, so the source never creates one.

## What it costs

Twenty downloads per day for a signed-up account, one thousand for a VIP account, resetting at 00:00 UTC
(`reset_time_utc` in every download answer). **An API key alone is not enough** — since F-M1159 the
service is used with key **and** login; without either the source answers a search-basis fault and sends
no request at all, and the lamp reads `not configured — API key and login required`.

Searching is free of charge and unlimited; the throttling above is a rate limit, not an allowance.
The two must not be confused, and the code keeps them apart in two different places (F-M812). The **rate limit** hangs on the API call itself (`ExternalApiPacer` — a pause after
every external answer, `MinCallPauseSec`, default 0,5 s, drawn by `PacingHandler` inside every HTTP
chain). The **allowance** hangs on the fetch and the send (the daily counter,
`WaitOutDailyLimitAsync`, the source's own `SourceQuotaAnswer`). A spent download allowance takes the
source out of the run, search included (F-M847); a run with room left fetches and searches. Uploading
costs nothing because it achieves nothing.

## What is documented, what is measured, what is not proven

- **Documented and relied on:** the two authentications, `/subtitles` and its parameters (including
  `parent_imdb_id`, `parent_tmdb_id`, `season_number`, `episode_number`, `year`), `/download` and its body,
  `/infos/languages`, `/infos/user`, the download allowance and its reset.
- **Measured and relied on:** the `file_id`/`id` trap, the handle-does-not-equal-address trap (F-M808:
  record id as fetch handle → `Sanford and Son`, 647 cues, Croatian instead of 1861 cues of German), the
  `403` without `User-Agent` on the link, the episode-id union, `429` under bursts, the invisible upload
  route, the missing report route.
- **Not proven:** whether the upload route ever credits anything in a future version; whether the API
  accepts the terminological `deu` where we send bibliographic `ger`; whether `timeshift` and `in_fps`/
  `out_fps` produce the quality the fit in `AUTOSYNC.md` measures.

## The boundary

The source sits behind the job contract like every other source and never sees the store, the pipeline or
another source's identifiers. The two values only it needs — the file hash and the file size for the upload
form — travel inside the send job as optional fields; a source that does not read them is unaffected by
their presence.

## The checks

`scripts/tests/sources` asks the registry for its keys and for the card this source declares. The
live paths (identifier search, episode union, download, `406` on a broken id, allowance) were walked
against the real API and are recorded with their numbers in `scripts/tests/sources` and in the run
notes.

## References

Vendor documentation, read 29.11.2026:

- Documentation home: <https://opensubtitles.stoplight.io/>
- Getting started, authentication and the download allowance:
  <https://opensubtitles.stoplight.io/docs/opensubtitles-api/e3750fd63a100-getting-started>
- The API reference (one page per route): <https://opensubtitles.stoplight.io/docs/opensubtitles-api/b1eb44d4c8502-open-subtitles-api>
- **The OpenAPI file itself** — the authoritative list of routes and parameters:
  <https://stoplight.io/api/v1/projects/opensubtitles/opensubtitles-api/nodes/open_api.json>
- Movie-hash source codes: <https://opensubtitles.stoplight.io/docs/opensubtitles-api/xpbw6cpowt72j-hash-source-codes>
- Error codes: <https://opensubtitles.stoplight.io/docs/opensubtitles-api/12f131ce12132-error-codes>
- API subscription prices: <https://opensubtitles.stoplight.io/docs/opensubtitles-api/fcgiyz3p7sqn9-api-subscription-prices>
- Terms of use for integrators: <https://opensubtitles.stoplight.io/docs/opensubtitles-api/f43c0749230b3-terms-of-use-for-integrators>
- Changelog: <https://opensubtitles.stoplight.io/docs/opensubtitles-api/51ea4c484e6e5-changelog>
- Consumer keys (profile): <https://www.opensubtitles.com/consumers>

For the neighbouring source, its own reference is the place to look: `SUBDL.md` cites both
<https://subdl.com/api-doc> (v1) and <https://subdl.com/developers> (v2).

## What a run writes about it (F-M814)

Debug level, two lines per request, same shape as the other three sources: `API call GET
https://api.opensubtitles.com/api/v1/subtitles` and `API response GET … → 200`. The channel is
`OpenSubtitlesClient.DebugTrace`, fed by `SourceEngineContext.Trace`, which both pipelines hand
`OnApiTrace` — one path for every source, no special case. The file fetch adds its size in the same answer
line (`→ 200 (152442 bytes)`), so a fetch that returned nothing is visible as such.

Neither the API key nor the password nor a search term can reach a log file: the line carries host and path
only. That promise needed fixing on 29.11.2026 — a bare path (`/subtitles?imdb_id=…`) was read by `Uri` as a
*file*, and the short form came out as `file:///subtitles%3Fimdb_id=…`, query percent-encoded into the path
instead of removed. `SiteTrace.Short` now cuts the query before parsing and leaves file addresses alone.
Measured after: 2 lines for a seven-candidate search, no allowance spent (searching is free).

## Sending: this consumer may not (F-M815)

Measured 29.11.2026, 21:34, through the engine with a real file from a run (Tracker S01E01, German, 47.099
bytes; video 332.030.358 bytes, oshash `fab4480b5741bf56`): login answered **200**, then
`POST /subtitles/upload` answered **403** —

```json
{"error_code":"uploads_not_enabled","message":"Uploads are not enabled for this API consumer. Please contact us to request upload access."}
```

So the consumer key Sub Scribe carries may not send at all. The entry of 16.08.2026 (`11822640`) came through
one of the four older consumer keys that `scripts/movies2-sub-uploader.py` uses — those hold the permission,
which is why the earlier reading "the send arrives, but anonymously" belongs to *those* keys. For this one the
send is not anonymous, it is impossible until opensubtitles.com grants upload access to the consumer.

The verdict was mis-booked as well: a 403 counted as *failed*, which reads like a network fault the next run
would retry. `OsEngine.Translate` reads the body now — `uploads_not_enabled` becomes a **rejection** with the
source's own sentence, every other 401/403 stays a failure.

## How to check whether a key may upload (F-M816)

There is no field for it. `GET /infos/user` reports `allowed_downloads`, `allowed_translations`,
`downloads_count`, `ext_installed`, `level`, `remaining_downloads`, `reset_time`, `reset_time_utc`,
`user_id`, `username`, `vip` — and nothing about uploads. The route itself decides, and it decides *before*
it looks at the content:

- `POST /subtitles/upload` with an **empty object** → `403 uploads_not_enabled` means the consumer may not
  send; a field rejection (`400`/`422`) means it may. An empty payload can never store anything, because
  neither `subcontent` nor `moviehash` travels with it. One API call (the pacer, F-M812), no download
  allowance.
- Measured 29.11.2026: **all five** consumer keys on this host — the one Sub Scribe carries and the four older
  ones `scripts/movies2-sub-uploader.py` uses — answer `403 uploads_not_enabled`, and they do so **without a
  token**: the permission hangs on the consumer key, not on the account, and it is checked before any login.
- The permission existed once. The uploader's log carries **3.754** successful sends (✅) through this same
  route, the last run on 26.08.2026 04:41 ending "59 ok, 3 failed" with no `403` anywhere. It was withdrawn
  between 26.08.2026 and today — not absent from the start. The permission that produced
  the entry of 16.08.2026 is present on none of them today.

In the plugin the answer reaches the operator without opening a log: `OsStatus` appends it to its light —
`reachable · API key not allowed for upload` — remembered for an hour and only asked
when that source's upload switch is on. Measured: first call 6 trace lines (login, `/infos/user`, probe), second
call 2.

## Where the operator sees it (F-M816/F-M817)

The light for this source in Status → *opensubtitles.com* carries the sentence; the bar keeps the numbers
(operator: "Die upload nachricht und nur die war an der ampel schon gut. Reachable, API key not allowed for
upload"):

```
● opensubtitles.com   reachable · API key not allowed for upload
```

```
OpenSubtitles.com — plan: Sub leecher
  OpenSubtitles.com downloads                       17 / 20
  resets 00:59
```

It appears **only while that source's upload switch is on** (operator: "und nur wenn upload … eingeschaltet"),
is remembered for an hour and costs one call without a login. Ampel = Zustand, Balken = Zahlen; neither
repeats the other.

The daily allowance arms the recovery fire from the reset *this source* names (`reset_time_utc`,
`23:59:59Z`), not from SubDL's rate-limit header, and not from the fallback "next UTC midnight" this
source used to land on.

## Key alone, or key plus account (F-M818, F-M1159)

Since F-M1159 there is no anonymous use: the service is used with **key and login**, and anything less
is not configured. Both fields are therefore mandatory.

| Configuration | Search / fetch | Numbers at the bar | Light |
| --- | --- | --- | --- |
| neither, or key only | no request leaves the house (search-basis fault naming what is missing) | none — `/infos/user` needs a token | yellow: `not configured — API key and login required` |
| API key + account | yes (20 downloads per day) | `17 / 20 · plan: Sub leecher` | `reachable` |

Measured 29.11.2026: `GET /infos/user` answers `401 {"errors":["No token in request"]}` without a token, while
`GET /infos/formats` answers `200` to the key alone — so reachability is asked with the small call, and the
account fields are what turn numbers on. Without an account the bar draws no row at all instead of a zero
(F-M733).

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
