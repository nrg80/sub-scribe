# subdl.com — the API source

subdl.com carries film and series subtitles in many languages, including machine-translated ones, and it is
one of the two sources of the four that offer an API instead of a page to read (opensubtitles.com is the
other, `OPENSUBTITLES.md`). It answers on
`api.subdl.com` and hands files out from `dl.subdl.com` (F-M682). Films and series both live here, so this is
the source that serves a film when the other three have nothing.

## What a search returns

A search returns candidates, each with an opaque handle, a language, a release name and whether it belongs to
a pack. The question is put by title and by identifiers — never by file name or folder name. The handle is
opaque and is never parsed: it names one candidate, and it is the only thing a fetch asks for. A candidate
without an acceptable subtitle for the track is rejected before the fetch, so that refusal costs no request.

## What a fetch returns

A fetch returns the bytes as a ZIP, either one subtitle or the whole season, together with a file name, the
site's own identifier and a content hash. The archive cache sits in front of the call, so a season fetched
once is not paid for twice, and the engine receives that cache from outside instead of opening one of its own.

## The four jobs

| Job | Question | Answer of this source |
| --- | --- | --- |
| search | which subtitles do you have for this title? | candidates with a handle, a language, a release name, pack membership |
| fetch | give me this subtitle | bytes as a ZIP, a file name, the site's identifier, a content hash |
| send | take this subtitle, single or as a pack | accepted, rejected, busy or failed (F-M685) |
| report | this entry is broken | accepted, rejected, busy or failed (F-M685) |

It answers all four, and it is the only one of the four that answers the report job at all (F-M682) —
opensubtitles.com has no report route, the other two have no report job. Sending a single and sending a
season are the same job with a different body: one subtitle, or the episode files of one season in one
language and one variant.

## The pack as the site receives it

A pack is one season, one language and one variant, and the site builds the archive itself. We send one
`uploadSingleSubtitle` per episode and then one `uploadSubtitle` that carries the list of those file ids with
`is_full_season=true`; its `name` becomes the zip name on download. A season therefore costs one subtitle
request per episode plus one closing request, and the container never exists on our side. A pack that is
refused comes back with a reason, and the single file of the same language may still be sent afterwards.

The `name` for the ZIP is short as decided with F-M1204: `{imdbId}.S{ss}.{lang}[.SDH]`
(e.g. `tt33282920.S01.eng`, with SDH: `tt33282920.S01.eng.SDH`). The file name for every member
follows the release form introduced with F-M1203:
`<Series>.S<ss>E<ee>[.<resolution>.<source>.<codec>[-<group>]].<imdb>.<lang>[.SDH].srt`. This keeps the IMDb identifier and the house-spelled language (`eng`, `deu`) in every member name, lets SubDL parse season and episode from each member's own name (F-M378), and keeps the container name short because SubDL titles the pack after `releases[0]`, not the `name` field. The tvsubtitles.net and moviesubtitles.net upload comment (F-M574, F-M1205) is not used for SubDL; the `name` field here is the pack title.
A mark that the release does not carry drops out, so a name never claims a resolution or group it lacks. A member name over 150 characters loses its group first, and only then falls back to the neutral form with the content hash.

## The report job

A broken entry is reported back to the site behind the `Report` switch, and the answer is one of the same four
outcomes (F-M685). The plugin passes the site's own text through unchanged, so a refusal reads as the site
wrote it. The report changes nothing in the plugin database: it is a statement about the site's entry, not a
verdict about a track.

The comment names three things and invents nothing (F-M450, F-M929): the entry, the release as the site lists
it, and the file the finding was measured against. That last one stands there complete and uncut, because a
season pack's release name says nothing about which episode is broken. A finding that names a pack member
carries that name as well. The text is one sentence plus the attribution, which states the plugin version and the account:

`Package ZSYjzoshjd ('The.Middle.S04 HDTV.XviD-FUM', EN) — for "The Middle.S04E02.MULTI.1080p.WEB-DL.H265-FTMVHD.mkv": cue span 2394s vs. runtime 1290s (tolerance ±240s).`

`Automated report by Sub Scribe (Jellyfin plugin) v12.4.2.40, account <account>.`

The numbers come from the gate that refused, not from a second opinion, and the tolerance belongs to them: an
uploader reading `span 2394s vs. runtime 1290s` alone cannot tell whether the pair is inside the configured
window.

## The title question inside a send

The send job carries the title question with it, and the answer says which of seven things happened: ready,
created, created without a readable identifier, the site already carries the title without an identifier, not
findable, not askable, or no verdict. Creating a title is no job of its own and no part of this contract
(F-M734): the two page-based sources create, this one does not, and a medium the site does not know stays not
askable instead of being invented. A dry run creates nothing and decides nothing, so a missing title there is
not askable and not a no.

## The switches

The card carries four switches: `Download` (on by default), `Upload` (off by default), `Packs` and `Report`
(both on by default). `Packs` is what puts the source into a season-pack slot and allows a season to go up as
a pack. `Prefer season pack` sits on the same card under that switch, but it works in the other direction: it
makes a download ask for an archive before a single, and it only counts while `Packs` is on. `Report` allows a
broken entry to be reported back to the site. A switch is a permission only, and the checks decide whether the
request happens.

## The account ledger

subdl.com is the only source with an account we can read, and therefore the only one that answers the
account-ledger contract (F-M729). Two calls do three tasks: one reads what the account holds — our own
submissions or the published entries — and one pulls a single submission back. `Key` names the source in the
same value the plugin database carries, so no caller has to know which source it is talking to.

There is no third route and no edit. A submission is withdrawn and sent again, never patched, and a draft
cannot be published from here. Diagnosis walks the account pages at a page depth of one, through our own
submissions, and invents no path of its own.

## Two number spaces

The upload id of a submission and the entry id of the published subtitle are different numbers (F-M435). A
published submission carries the handle to withdraw it and, next to it, the handle of its published entry; an
open submission carries only the first. The state is coarser than any source — open, accepted, rejected, and
on a rejection the site's own plain text alongside — and what only one side knows does not cross the boundary
(F-M729). Withdrawing ends in the same four outcomes as sending, and the ledger answers no reachability and no
quota question (F-M730).

## Capabilities

| Capability | Answer of this source |
| --- | --- |
| short name | `subdl` (F-M731) |
| upload | yes |
| report | yes, behind the `Report` switch |
| season packs | yes, behind `Packs`; `Prefer season pack` only shapes the download question |
| hearing-impaired marks | yes |
| quota | yes — the only source that answers it (F-M733) |
| title creation | no (F-M734) |

## Languages

For the upload receipt of this source see `docs/QUITTUNG.md` (F-M1222); SubDL is the only one of the four upload sources that regularly returns a real identifier (`subtitle_id`/`sd_id`) in the answer. The receipt is read back relaxed: any non-refusal value counts.

The site publishes no list of the languages it accepts, so its enumeration is open without a list and it takes
what comes (F-M735). There is nothing to hold a language against, and an empty list would have been the wrong
claim: it would have meant the source can take nothing.

What the plugin asks is only which identifier this source uses for a language it already knows, and the answer
is a two-letter upper-case code in the source's own spelling. A language the site does not carry comes back as
an empty answer, never as a refusal of the mapping. The bridge translates in one direction only, and the
plugin database keeps the ISO spelling above every source.

## How we talk to it

| What | Answer |
| --- | --- |
| API base and download host | `api.subdl.com` and `dl.subdl.com` (F-M682) |
| a search | candidates with a handle, a language, a release name and pack membership |
| a fetch | bytes, a file name, the site's own identifier and a content hash |
| a send | one of the four outcomes: accepted, rejected, busy, failed (F-M685) |
| a report | one of the four outcomes, for an entry that is broken (F-M685) |
| the ledger | published entries with two number spaces, the entry id and the upload id (F-M435) |

A refused pack — unknown language, missing release name or non-UTF-8 body — is answered with a reason, not
with an exception, and the reason travels back as the site wrote it (F-M685).

## What a send refuses before it starts

Three things never leave the client. The single-file endpoint refuses a season pack with a reason, because a
container is not its business and the pack has a call of its own. A missing IMDb identifier is refused as
`no-imdb`, and bytes that are not UTF-8 are refused because the site takes text: reading a cp1250 file as
UTF-8 turns Hungarian into noise. Without a session the answer is a readable rejection rather than an
exception.

## What a hit does not carry

The site has no rip cell. The hit therefore invents none, and the rip stays where the site put it, inside the
release name. Whoever needs a rip value reads it there, and no source-invented field is written into the
plugin database.

## What it costs

The free account has a daily number of searches and a daily number of downloads, and both are read live
rather than assumed (F-M733). The allowance is two allowances: a run can be out of downloads while its
searches are still free, so each is judged on its own. A download spends the download number, a search spends
the search number, and a send spends the search number too, because an upload is a request like a search.

It is read, not counted. The plugin keeps no budget of its own; the client files the limit, the remainder and
the reset from the answer's rate headers away beside the numbers, and no other code reads them. One unit is
paid per archive and not per subtitle, so an archive already on disk pays nothing.

## Three refusal shapes

At the limit the site answers `daily_limit` or `api_download_limit` in plain words, and that answer carries no
rate header and no retry window. Three shapes are told apart because they need three different reactions. A
rate header can arrive and name the exact reset. The site can be briefly overloaded or rate-limited for
seconds; the `PacingHandler` retries that case three times at 5×, then 25×, then 125× the API pause before it counts as a
failure (F-M1201). Or the body names the spent allowance, and the numbers have to be read from `/api/v2/me` afterwards
(F-M238). A body that names the spent allowance never walks that ladder: the 429 goes straight back to the client, which
reads the allowance and hands the direction to the daily recovery (F-M1210). A spent allowance earns a stop and one fire per direction, and the fire takes the site's own reset
as its anchor when the answer or that read carries one.

A transport timeout is a fourth shape, treated differently from a 429. Since F-M1211 a request that gets no answer within
the answer timeout (125× the API pace, 62.5 s at the default 0.5 s tick) costs one strike at once and is not retried. Only a
429 walks the 5/25/125 ladder first; a silent server is a fault immediately.

## The hourly ceiling

The upload carries a ceiling of its own, five hundred subtitles in an hour, and that ceiling is not the daily
allowance. It arrives as a 200 with a refusal in the body rather than as a 429, and it takes the source out of
the run the same way a spent allowance does.

## When it says no

A spent download allowance stops the run asking this source and leaves the other sources working; the item
stays queued and the direction reports a deferral instead of a green run. A rate limit makes the login state
say so in plain text instead of reporting a wrong password. A candidate without an acceptable subtitle for the
track is rejected before the fetch, so the refusal is not counted as a failure. An answer to a send is one of
four things — accepted, rejected, busy or failed — and a refused pack comes back with a reason, not with an
exception (F-M685).

An identical file the site already holds comes back as `Duplicate upload: identical file already published`.
That is a rejection of this one request, and the plugin records it against the content, so the track is closed
for both sources of the slot and the next run does not offer it again.

## What the answer leaves behind

Two marks belong to this source and nothing new was needed for either, because the site's answers carry them
(F-M488). The download mark is the entry id of the hit, the upload mark is the id from the upload's answer,
and a timestamp stands beside each mark, since „uploaded" without „when" answers half the question. Only the
field of the source that really took the upload is written, and an empty value never overwrites a statement
that is already there.

## A find from here is not sent there

An origin that is known allows no target at all, so a find from this source is never uploaded: not back here
and not to the tvst family, and a find from the family is treated the same way (F-M487, F-M500). The rule sits
in one place and the upload reads the origin before it chooses a target; a blocked track is skipped with a
line, not with an exception:

```
origin:subdl — downloaded there, never uploaded
```

## Where it stands in the order

The order setting ranks the family against this source, and both are asked in that order, each with its own
attempt: the second source gets its turn even when the first already delivered a hit, and it displaces
nothing. The ranking leads with the source order and lets pack and text score decide behind it, so a second
source never silently replaces the answer of the first.

## What it cannot do

It creates no title, it cannot edit a submission, it cannot publish a draft, and it cannot say why somebody
else rejected one; the plugin passes the site's own text through as written. It also cannot name a closed list
of languages, so a language refusal by this source never comes from a mapping table.

It answers questions about the allowance but not about its own health: how the site is doing is only what the
address and the login state say (F-M730). It reports no quota before a refusal, because it is asked only after
one, and it cannot tell a spent allowance from one it failed to read — both take the same road.

## The boundary

The engine knows no plugin database, no identifier shape of ours and no row of our storage. It receives its
network connection, its archive cache, a logger and its settings from outside and writes nothing itself
(F-M682). The pipeline names it nowhere: it asks the registry for the capabilities and reads the short name
`subdl` as a data value (F-M731).

The pipeline hands in the query — which list, how deep, from which water mark — and the engine answers with
entries plus the number of pages it spent. Everything it returns is a proposal with evidence: an identifier,
a state or a plain text, and only the pipeline decides what enters the plugin database.

## The v2 API

The site publishes a second, cleaner interface next to the old one, documented at
<https://subdl.com/developers>. It is the reference for everything below; the older page `subdl.com/api-doc`
still exists and describes the v1 routes our search uses today.

Authentication changed shape: the key travels as `Authorization: Bearer <key>` or `X-API-Key`, and the
legacy `?api_key=` query is only still accepted for download links. The host stays `https://api.subdl.com`.

| Route | What it answers |
| --- | --- |
| `GET /api/v2/movies/search` | title search for autocomplete, with `sd_id`, `imdb_id`, `tmdb_id`, poster and `subtitles_count` |
| `GET /api/v2/files/search` | a release file name in, the matched title and that exact release's subtitles out, each with a `match_score` from 0 to 1 (≥ 0.8 is a confident match) |
| `POST /api/v2/files/search` | the same for up to 50 file names in one call, `files[]` in input order, a miss answered with `match: null` instead of a dropped entry |
| `GET /api/v2/subtitles/search` | exact search by `sd_id`/`imdb_id`/`tmdb_id`/`film_name`/`file_name`, with `season`/`episode`, `full_season=1` and `unpack_files[]` per archive |
| `GET /api/v2/subtitles/{nId}/download` | one subtitle by `n_id`, `format=zip` (default) or `format=file` for the archive's first file |
| `GET /api/v2/me` | plan plus separated counters for search/day, downloads/day and AI/month, each with remaining and period |
| `GET /api/v2/ai/translations` (+ `/{id}`, `/{id}/download`) | AI translation of an existing subtitle, 202 with a `request_id`, polled until `download_ready` |
| `GET /api/v2/ai/languages`, `GET /api/v2/ai/filename-search` | target-language list, and an AI file-name matcher (paid plans) |

Every response carries `X-RateLimit-Limit`, `X-RateLimit-Remaining` and `X-RateLimit-Reset`, and errors share
one shape: `{"error": {"code", "message", "docs_url"}}`.

The allowances are documented per tier, and they are the numbers a run has to live within:

| Tier | Search / day | Downloads / day | AI |
| --- | --- | --- | --- |
| Free | 2 000 | 50 | 1 file-name match / month |
| SubDL Plus | 2 000 | 50 | 60 translations / month |
| SubDL Pro | 30 000 | 2 000 | 120 translations / month |
| SubDL Max | 60 000 | 5 000 | 300 translations / month |
| SubDL Ultra | 1 000 000 | 40 000 | 600 translations / month |

One identifier distinction is documented and easy to get wrong: a download is addressed by the subtitle's
`n_id`, **not** by a `file_n_id` — to pull one file out of a multi-file archive, the archive's
`unpack_files[].url` is the way, not a constructed download address.

**What this client uses today:** v1 for the search (`GET /api/v1/subtitles` with `api_key`), v2 for the
download (`/api/v2/subtitles/{nId}/download`) and v2 for the allowance (`/api/v2/me`). **This split is the
operator's decision and stands:** the search stays on v1, the client does not move to
`/api/v2/subtitles/search`, does not adopt the `files/search` matching and does not switch its authentication
to `Bearer`. The v2 routes are documented here so that a later question about them is answered instead of
re-opened, not as a work list.

## Where the rules live

[SPECIFICATION.md](SPECIFICATION.md), mainly F-M238, F-M435, F-M682, F-M685, F-M729, F-M730, F-M733, F-M735 and
F-M799. Guarded by `sources`, `endpoints` and `archivecache`.

## References

The vendor's reference is the authority for every parameter this paper mentions, and the code comments in
`Api/ScribeApiClient.cs`, `Api/ScribeFieldSchema.cs` and `Pipeline/SourceQuality.cs` cite it by the same
address:

- **API documentation (the reference for search, download, upload and `/me`):** <https://subdl.com/api-doc>
- **The v2 API documentation (Bearer auth, the newer search and AI routes, the tier table):**
  <https://subdl.com/developers>
- Search and upload host: `https://api.subdl.com` — files are handed out from `dl.subdl.com`
- The account route read for the allowance: `GET https://api.subdl.com/api/v2/me?api_key=…`

Where the documented value list and our convenience disagree, the documented one wins and the
disagreement is named at the point of use rather than smoothed over. The `framerate` code table and
the `quality` list are the two places where this rule had to be written down.

The open counterpart is `OPENSUBTITLES.md`: that source publishes an OpenAPI file, this one publishes a
documentation page, and both are cited by address so a later reader can check a claim instead of trusting it.

