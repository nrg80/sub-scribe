# subsource.net — the film and series source

subsource.net carries film and series subtitles behind a documented, key-protected HTTP API, and it is the
only source of the five that hands out a real download link instead of a page to be read. It is asked with
an API key, it answers with JSON, and its own pace limits are named in every answer — which is why this
source reads its header instead of guessing, and why it is the one source whose waits are its own
(F-M830).

## What it is

The documented API lives at `api.subsource.net/api/v1` and is called with the header `X-API-Key`
(F-M829). Its documentation at `/api-docs` is a page that renders in a browser only; a plain request
returns the shell and no endpoints, so the routes below were read from answered calls, not from a page.

Next to it the *site* runs a second, undocumented API at `api.subsource.net/v1/…` — same host, prefix
without `/api`. That namespace serves the web app (session cookie instead of key) and is described under
„The path (upload)“. The plugin does not use it.

## Which media reach it

Films and series. A **series is one entry per season**: the season is part of the movie id (Dark:
S1 = 29047, S2 = 29171, S3 = 29185), so the search is asked once per season. There is **no episode
parameter** — `episode=1` and `episode=6` answer the same rows — and with it no „one episode at a time“
address the way tvsubtitles has one.

## The path (download)

```
GET /movies/search?searchType=text&q=<name>        → movieId, title, type, imdbId, tmdbId, subtitleCount
GET /movies/search?searchType=imdb&imdb=tt0903747  → the same, by identifier (parameter is `imdb`)
GET /movies/{id}                                   → one entry, including imdbId and tmdbId
GET /subtitles?movieId=<id>&language=german        → rows of one language (20 per page, pagination.pages)
GET /subtitles?movieId=<id>&releaseInfo=<release>  → the same by release name, no id needed
GET /subtitles/{id}                                → one row, with `files` and `link`
GET /subtitles/{id}/download                       → application/zip with the subtitle inside
```

Four properties of this path decide the client, and each of them was measured:

- **The language is spelled out.** `language=german`, not `de`. A wrong **value** on the right parameter
  (`language=de`) answers **zero rows** — an empty page, not an error — while a wrong **parameter name**
  (`languages=…`, `lang=…`) is ignored and every language comes back. So every row's own `language`
  field is re-checked, and an empty filtered page is read once unfiltered and filtered in the client: a
  spelling the site's table does not know must not cost all candidates (F-M827).
- **The download is always a container.** `application/zip`, with the subtitle as a member; measured
  member `06 In der Hoehle des Loewen (1080p HD).14.de.srt`. The client decides on the bytes
  (`PK\x03\x04`), not on a Content-Type, and picks the member that carries the episode when several are
  inside.
- **`files` is not a pack marker.** It is `null` even for real season packs (Dark S1 German carries
  `Dark.S01` and `Dark.S01.WEBRip.x264-STRiFE-DE`). Whether a find is a container is read from the release
  name — season marker (`S01`, `Staffel 1`) without an episode marker — and the ZIP itself is the truth.
- **The episode is in the release name.** `releaseInfo[0]` starts with a zero-padded number
  (`06 In der Hoehle des Loewen`) or an `SxxExx`/`NxNN` marker, and the member name repeats it. With no
  episode parameter in the search, that string is the only place the episode exists — which is why the
  episode travels inside the handle (`s:<id>:<episode>` / `p:<id>:<episode>`) and not in the request
  (F-M769: the pipeline fills season, language and fps, never the episode).

Rows carry `subtitleId`, `language`, `releaseInfo` (an **array**), `hearingImpaired`, `framerate`,
`downloads`, `rating`, `size`, `preview`, `commentary`, `foreignParts`, `contributors`, `productionType`,
`releaseType`, `mediaType` and `link`. `productionType` is one of `retail`, `translated`, `improved`,
`transcript`; `releaseType` is `web` or `bluray` (the upload form also offers `trailer`, `special`,
`multiple`, `others`). Read over 70 rows of the live API, not assumed.

## The path (upload)

The plugin does not use it. `CanUpload` is **false**, and the reason is the interface the plugin is
bound to, not the platform: the documented API has **no** submit route, and that is proven rather
than assumed. With a valid key, `POST` on `/api/v1/upload`, `/subtitles/upload`, `/subtitle/upload`,
`/subtitles/create`, `/subtitles/post`, `/subtitles/new`, `/subtitles/add` and `/upload` all answer
`Cannot POST /api/v1/…`, the same bytes a nonsense control route answers, while a keyed existing
route answers JSON (`{"success":true,…}` or `{"error":true,"message":"Bad Request"}`).

The **site** does take uploads, and its own API was measured so that a later decision does not have to
start over:

```
POST /v1/subtitle/upload/files      multipart, field `files` (one or more)  → {uploadSessionId}   (HTTP 201)
POST /v1/subtitle/upload/complete   JSON                                    → {status: pending|success}
```

`complete` takes `uploadSessionId`, `movieId` (integer), `language`, `releaseInfo` (comma-joined string),
`productionType`, `releaseType` and optionally `framerate`, `commentary`, `hearingImpaired`,
`foreignParts`, `episodeNumber` (series only) and `collaborators`. An empty body answers
`{"success":false,"message":"Upload session ID is required"}`; a file of the wrong kind answers
`No valid subtitle files uploaded. Supported formats: .srt, .txt, .smi, .ssa, .sub, .ass, .idx, .sup,
.vtt, .webvtt, .ttml, .ttml2…`. The rest of this namespace — what is public, what needs a session, and what was only found in the bundle —
stands in the next section.

What stands in the way of an automatic send is the **login**: `/v1/auth/login` demands a Cloudflare
Turnstile token (`{identifier, password, cf_turnstile_token}`), and the sign-in is CAPTCHA-guarded,
so a session cannot be minted by the plugin. Once a session exists — `subsource.sid` from a browser
sign-in — it works from a server without being bound to that browser. It cannot be obtained or kept
alive without a person, which is no basis for a plugin that runs for other people's installations as
well.

The decision is therefore **closed: no upload for this source.** It was measured four ways, and each
one alone would be enough: the documented API carries nine routes and every one of them is a `GET`.
Thirteen `POST` candidates on it answer `404`, which is the answer for a route that does not exist;
the API key opens no write route. Not as a header (`X-API-Key`, `api-key`, `apikey`, `x-api-token`,
`Authorization: Bearer|ApiKey|Key|raw`), not as a query parameter, not as a cookie, not in the body
of either upload step; and the site's own form sends a single field, `files`, with the session as
the only credential. The source stays download-only, and no upload line is offered for it.

## Routes the official documentation does not name

The site runs a second namespace, `api.subsource.net/v1/…` — same host, no `/api` — and **nothing about it
is documented anywhere public**: it is what the site's own front end calls, read here from the app bundle
and then answered, route by route. It is written down for two reasons: the plugin must not silently depend
on guesses, and the next decision (an upload path) has to start from facts instead of another round of
guesswork.

Its model differs from the documented API in three ways. It authenticates with the **session cookie**
`subsource.sid` (express-session, shape `s:<id>.<signature>`) plus Cloudflare's `cf_clearance`, and an API
key does **not** open it — a valid `X-API-Key` still answers `401 {"message":"Not authenticated"}` on
`/v1/user/api-keys`. It is CORS-open to its own page (`access-control-allow-origin: https://subsource.net`
with `allow-credentials: true`; the preflight answers `204` and allows `GET,HEAD,PUT,PATCH,POST,DELETE` with
`content-type`). And its field names are snake_case (`release_type`, `hearing_impaired`, `media_type`),
unlike the documented API's camelCase.

**Public without any credentials** — these answered `200` to a plain request:

| Route | Answer |
| --- | --- |
| `GET /v1/movie/{id}` | `title`, `type`, `releaseYear`, `poster`, `link`, `subtitleCount`, `genres`, `cast` |
| `GET /v1/movie/trending` | a list of five entries with `id`, `title`, `type`, `season`, `releaseYear`, `poster` |
| `GET /v1/subtitles/recent` | `{filters, pagination, subtitles}` — 30 rows of `id`, `title`, `language` (site spelling), `release_type`, `upload_date`, `hearing_impaired`, `comments`, `downloads`, `rating`, `is_ai`, `media_type`, `poster`, `link`, `uploader` |
| `GET /v1/{home}/donations` | the donations page's data |

`is_ai` is worth knowing: the site marks a machine-translated upload itself, row by row.

**Session only** — each answers `401 {"message":"Not authenticated"}` without the cookie, and the key does
not help: `GET /v1/auth/me`, `/v1/user/profile/me`, `/v1/user/mysubsource`, `/v1/user/api-keys`,
`/v1/user/api-plans`, `/v1/user/notifications`, `/v1/users/search`, `/v1/user/username`,
`GET /v1/subtitle/{id}`. What they carry was measured with a signed-in session. `mysubsource` holds
the account's own uploads (`total_subtitles_uploaded`, the rows themselves), and `api-keys` its key
id, plan (`free`, `paid`, `expiresAt`) and live `rateLimit`. `api-plans` names the plan list with its
allowances, and `notifications` the message types `subtitle_approved`, `subtitle_rejected` and
`followed_user_subtitle` (answered `304` when unchanged).

**Found in the bundle, not answered from this side** — recorded so nobody has to dig again:
`PUT /v1/subtitle/{id}`, `PUT /v1/subtitle/{id}/filenames`, `DELETE /v1/subtitle/{id}`,
`POST /v1/subtitle/{id}/report-rating`, `GET /v1/subtitle/{id}/ratings`,
`/v1/auth/{register,logout,verify,forgot-password,reset-password,resend-verification}`,
`/v1/user/{avatar,bio,donate-link,social-media,last-seen}`, `/v1/user/api-keys/regenerate`,
`/v1/user/api-subscriptions`, `/v1/user/notifications/{read,mark-all-as-read}`,
`/v1/movie/{imdb,tmdb,imdb/create,tmdb/create,custom/create}` and `POST /v1/movie/{id}/report` (a `GET`
there answers `Cannot GET`). Two traps are measured: `/v1/subtitle/download/10292780` needs a **token**
instead of the id and answers `{"error":true,"message":"Download token not found."}`, and
`/v1/movie/search?q=…` is caught by the `/v1/movie/:id` route and answers
`{"error":"Movie ID is required"}`. A live channel runs on the same host:
`/socket.io/?EIO=4&transport=websocket`.

How the plugin stands to this section: **nothing here is used by a run.** The engine speaks only the
documented `/api/v1`, because this namespace is undocumented, changes with a web deploy and needs a session
that a CAPTCHA guards. Anything taken from it later needs its own decision and its own test.

## Languages

The site names languages in words (`german`, `english`, `brazilian_portuguese`, `french_canada`, …); the
client's table carries **80 names**. A candidate's language is built through
`SourceNeutral.CandidateLanguage(<siteValue>, FromSite)` and is **three letters across the house**:
`LanguageMapper.Canonical("de")` is `DEU`. The download run filters with an exact comparison
(`c.Language == lang`), so a source that answered `DE` would lose every candidate silently and look like
„this source has nothing“ (F-M827).

## Supported languages

Everything the table names, with hearing-impaired marks carried as the source's own field. A language the
site does not know is a zero-row search, not an error, so it is treated like „nothing found“ and the next
source is asked.

## The jobs it answers

| Capability | Answer of this source |
| --- | --- |
| short name | `subsource` |
| upload | no — the documented API has no submit route |
| postprocessing | no |
| report | no — the documented API knows no report route (the web namespace does) |
| season packs | yes as an **offer** (`CanOfferSeasonPacks`), never in the upload pack slot (`CanSeasonPacks` false); two switches decide it — `Packs` and `Prefer season pack` (F-M831) |
| hearing-impaired marks | yes — a field of every row |
| quota | no — the API names no account route, so there is no allowance to read |
| title creation | no — searched, never created |
| serves series | yes, one entry per season |

## The account ledger

Nothing is listed, withdrawn or checked here: the documented API has no account, submission or ledger
route, and the key's own limits are read from the answer headers instead. The web namespace knows more
(`/v1/user/mysubsource` lists one's own uploads, `/v1/user/api-keys` reports plan and live limits,
`/v1/user/api-plans`, `/v1/user/notifications` with `subtitle_approved` / `subtitle_rejected`), but that
namespace is the browser's, not the plugin's, and it is not read on a run.

## What it costs and what it limits

No money. A free key allows **60 requests per minute, 1,800 per hour and 7,200 per day**; a paid plan
(300 / 10,000 / 100,000) is unnecessary for this plugin. Every answer carries
`x-ratelimit-limit`, `-remaining`, `-reset` and `-window`, and those headers are read instead of assumed.
The free key is created in the account's API tab.

## Where it fails and how we answer

A `429` is answered with a wait, and this wait is the source's own: per operator order the plugin waits
by sitting out the **minute** window and adding a freshly drawn offset of **three to five seconds**
(F-M830). The two larger windows are not waited out: an exhausted **hour** or **day** bucket takes the
source out of the run and arms a recovery fire instead (F-M898/F-M902). The offsets are never stored, so two waits cannot draw the same one. These waits belong to this
source alone and must not leak into the pacing the other sources use; an exhausted **download** quota is a
different case and drops the engine from the run instead of waiting.

A failing source does not hold up the others (F-M629): the run carries on and this pair stays open.

## What is not proven

An upload through the plugin is not proven — it is not built, and the two-step route above was verified
by reading and by validation answers, not by sending a subtitle from this side. A report route in the
documented API does not exist; whether the web namespace's report endpoint would be acceptable for the
plugin was never asked. Whether a signed-in session survives longer than a browser session was not
measured either. And one point is **open, not resolved**: the card carries no `Upload` switch at all,
while F-M478 asks for a visible, switched-off switch that says why a capability is missing — the page
therefore says nothing where it should say „no upload route“.

## The boundary

The client is bound in as `subsource`, and the engine knows no plugin database, no identifier shape of
ours and no row of our storage: it receives connection, archive cache, logger and settings from outside
and writes nothing itself (F-M682). The capability that once asked
which fetch path a source can, so the pipeline calls *this* engine's `FetchAsync` with the handle the
search produced; setting it true would hand the bytes to another source's archive cache (F-M769).
`CanSeasonPacks` is false because that field is the *upload* pack slot, and a source without an upload
route sitting in it would block „already packed“ for every other source (F-M654).

## The pack switches (F-M831)

The site carries season archives (measured 30.11.2026: *The Rookie* S01 answers one German pack,
`The.Rookie.S01.1080p.AMZN.WEB-DL.DDP5.1.H.264-NTb`, id 2575332, 20 files inside). Two switches decide
what the run does with them, and they are the same two, with the same keys and the same wording, as on the
SubDL and tvsubtitles cards:

- `Packs` (`packsEnabled`, badge, default on) — whether archives are offered at all.
- `Prefer season pack` (`preferSeasonZip`, default on, always visible since F-M901 — the old `VisibleWhen`
  asked a switch for "set", which a switch never answers, so the row stayed hidden) — whether the
  archive is taken instead of single episodes.

An archive is offered only when **both** are on. Switching them off works on the offer, not on the wire: the
run still reads the same page, the archive simply does not become a candidate. The old fetch capability stays
false, so the bytes come from this engine's own `FetchAsync`, which picks the wanted episode out of the ZIP.

The offer alone was not enough: the run found the pack and dropped it before any request
(`no bytes (no request made)`) because the archive path demanded an endpoint class this source deliberately
does not have. The path now asks the engine instead (F-M831), and the same run on the test instance then
booked the episode from that archive.

## The checks

Driven against the live API and the test instance's own settings file, without a run and without an
upload: Parasite (2019) in German answers **6 candidates**, Dark S01E03 answers **3**, all recognised as
containers. One fetch returns **124,894 bytes**, the file `Parasite (Gisaengchung) (German).srt`, id
2189885, and the content really is an SRT — not a `PK` header. A container fetch returns **26,280 bytes**
with the member `Dark.S01E03.Past.and.Present_track7_[ger].srt`, so the episode is really picked out of the
season ZIP. An Icelandic request answers **0 candidates** — nothing foreign passes. Both light states were
seen: keyed `Good` / `reachable`, without a key `Warn` / `No key`.

The waits are proven without waiting: `OffsetFor` and `DelayFor` are pure and take their dice from
outside, so the boundaries of all three windows are asserted in the `sources` suite (T473, F-M830).

## Where the rules live

[SPECIFICATION.md](SPECIFICATION.md), mainly F-M625, F-M629, F-M654, F-M682, F-M769, F-M827, F-M829 and
F-M830. Endpoints and limits also stand in [ENDPOINTS.md](ENDPOINTS.md) and [QUOTA.md](QUOTA.md); the
capabilities table in [GUI.md](GUI.md). Guarded by `sources`, `endpoints` and `doc-hygiene`.

## Where it sits

The source holds the **third** seat in `SourceRegistry.Seats` — behind SubDL and tvsubtitles, before
moviesubtitles and opensubtitles (F-M833). That one line is the order: the cards, the registry and the
fallback of the query read it. A list the operator stores himself (`SourceOrderList`) keeps its own order;
whatever it does not name is appended in seat order.

The card's key field carries the same sentence as the SubDL card, with this site's address:
`Free API key after registration at subsource.net.` — and the link next to it leads to
`https://subsource.net`, because that is where the page lives.

## When the counters speak (F-M835)

Every answer names all three buckets — `x-ratelimit-remaining` for the minute, `-remaining-hour` and
`-remaining-day` for the two big ones (measured 30.11.2026: 60 · 1798/1800 · 6730/7200). The source
therefore keeps a **readable** allowance (`CanQuota = true`) and the run asks for it before calling.

A spent **hour** bucket takes the source out of the run and arms the **hour fire**, which is a pot of its
own since F-M902. Its anchor is the **next-next full hour**, so spent at 13:22 → 15:00, plus **five to
thirty-five minutes** of dice, which lands at 15:05…15:35. It is deliberately **not** merged with the day
fire, because a later day fire used to swallow it. A spent **day** bucket takes the source out as well, and its fire goes
into the shared **day pot**. There all four day limits vote with their bare reported times, and the
maximum wins (F-M902). Only then is a single 30–240 minute throw added, so the older "latest deadline
wins" rule of F-M822 no longer decides the day moment. Only the **minute** window is sat out, and its
offset is **three to five seconds**.

## Where it sits

The source leads the default order (F-M836); the sequence itself is the seat list of `SourceRegistry`
(last set by F-M1127). The catalogue overview in `manifest.json` and the README name it as well (F-M837).

## The third strike carries a fire (F-M1130, F-M1207)

The 429 brake of this source keeps its own rule (F-M830): only the **minute** window is sat out
(reset plus three to five seconds), while a spent **hour** or **day** bucket takes the source out of
the run and arms its fire (F-M898/F-M902, described above). That rule is unchanged.

A source that does not answer follows the house rule like every other. Three faults of the transient
kind inside the strike window take it out of the **rest of the run** and arm one hour fire — the hour
after next, plus 5 to 35 minutes (F-M898/F-M902). The window is **1200× the API pace** (600 s with the
default 0.5 s tick, F-M1208). A request that gets no answer within the answer timeout (**125× the API
pace**, 62.5 s at the default tick) costs one strike at once and is not retried (F-M1211); a thrown
transient network failure counts the same way (F-M1212); a caller stop never does. A bodyless 429
still walks the 5/25/125 ladder first (F-M1201) — this source's own wait then runs on top of it.

Since F-M1197 (operator order 28.12.2026: "Keine Sonderrolle für subdl") the rule holds for **every**
source; the former split by quota capability (F-M1130) and the forced pause (F-M890) have fallen.
