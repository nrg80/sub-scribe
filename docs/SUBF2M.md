# subf2m.co — subf2m.co, HTML without a key

subf2m.co carries film and series subtitles and has **no interface at all**: no API, no key, no login, no
JSON. What it has is a search field, a page per title, a page per language and a download per entry — all
HTML, all to be read. That is the whole reason this paper is longer on *reading* than on *calling*: every
route below was measured by fetching the page, not by reading documentation.

The source has neither an upload nor a reporting channel (F-M933 f): `/upload`, `/subtitles/upload`,
`/login` and `/register` all answer 404, and nothing on the start page links to a submission form. It is a
pure output side, and the plugin treats it that way.

## How it is wired

The wiring of a new source is where the quiet failures live; the checklist stands in the specification,
§21, and three of its points hit this source in particular:

- The engine reports `UsesEngineEndpoint = true`. Without it the run keeps the source out of its question
  order **silently** (measured 09.12.2026: 0 requests against 48/49/47/85 of the other sources).
- The season ZIP lands in the shared archive cache (`Put` after a **multi-file** fetch). The read side had
  been wired alone, so every episode of a pack re-downloaded the whole body.
- The banner host `f2m.top` is on the banner list, matched against the **raw** text as well — the line is
  pure markup, so a cleaned-text-only pattern would never fire (F-M934).

## What it is

The whole conversation is four page shapes:

- **Search** — `GET /subtitles/searchbytitle?query=<text>` returns blocks (`<h2>Exact</h2>`,
  `<h2>Popular</h2>`) of links to title pages. The field is fuzzy by design, and it resolves an
  **IMDb identifier** (`tt…`) exactly: `tt33043892` answers just the two `Dexter: Resurrection` seasons,
  while a bare number (`1375666`) answers foreign titles. That is why the engine asks with the IMDb id
  first and only falls back to the name (F-M933).
- **Title page / season page** — `GET /subtitles/<slug>` lists the languages the title is carried in as
  links of the form `/subtitles/<slug>/<language-key>`. A series has **one page per season**, and the page
  names the season out (`-seventh-season`, `-first-season`) as often as it numbers it (`-season-2`).
- **Language page** — `GET /subtitles/<slug>/<language-key>` carries **all** entries on a single page. It
  does not paginate. Each entry lists one or more release names, a rating the site itself assigns
  (`good`, `bad`, or nothing) and its language written out.
- **Download** — `GET /subtitles/<slug>/<language-key>/<id>/download` answers a **ZIP** with one or more
  `.srt` files inside, occasionally a single loose file.

There is no field for episode, frame rate or release anywhere in the query: the episode exists only inside
the release name, and a container is only recognisable from the ZIP.

## Which media reach it

Both. The title page of a film and the season page of a series are the same shape, so one path serves both
(`ServesMovies` and `ServesSeries` are true). A film needs no season and no episode; a series needs a season
page and, from the entries, the episode.

## Seasons — the page names them out

Measured on Game of Thrones: the search answers the seasons in **arbitrary order**, beginning with the
seventh, and most of them carry an ordinal word instead of a number. The engine therefore tries the number
first (`-season-<n>`), then the ordinal word (`-first-season` … `-tenth-season`), and a season the site does
not carry yields **no page** rather than a guessed one (F-M933 b).

## Languages — 59 keys, harvested

The language is the key in the path, and the site writes its own keys with its own mistakes. The table in
`Subf2mLanguages` was harvested on 09.12.2026 from 60 films (every language link of every title page
opened, the written-out name read from the entry): **59 keys**, each with a page and at least one entry.
Three of them are worth naming because a "corrected" spelling retrieves nothing:

- `ukranian` — Ukrainian, misspelled by the site;
- `brazillian-portuguese` — Brazilian Portuguese;
- `chinese-bg-code` (simplified, GB) and `big_5_code` (traditional, Big5, **with an underscore**);
- `farsi_persian` — Persian, **also with an underscore**. The first harvest read only `[a-z0-9-]` and missed
  both underscore keys, which made Persian look like a language the site does not carry.

**A wrong key is not a 404.** An unknown language key answers HTTP 200 with the **whole** subtitle list of
the title, but under the paths of the real languages: `/subtitles/avatar/farsi-persian` (hyphen) returned
806 entries, every one of them labelled "Serbian". Two things follow, and both are in the code: the reader
matches the exact path `<slug>/<language>/<id>`, and the engine additionally compares the **written-out
language name** of the entries against the requested one. Only then does "this language is not carried"
stay a result instead of becoming 806 wrong candidates (F-M933 d).

The CSS class is worthless as a signal: **every** language page carries
`class='language farsi-persian'`, whatever the language is.

## Packs — the ZIP is the proof, not the name

The site marks no container. What an entry calls itself says little: `S01.COMPLETE` lists **one** name and
its ZIP holds **ten** files, while `s01e06.1080p` lists **two** names (aliases) for the **same** file. So a
season word in a release name is a **hint** for the pre-selection, and the download decides: more than one
subtitle file inside means a container (F-M933 e). The engine writes both numbers into its log line
(`1 name(s) on the page`, `10 file(s) in the ZIP`) so that the difference stays visible.

Two switches gate the offer, exactly as at SubDL and tvsubtitles.net: **Packs** (`packsEnabled`) and
**Prefer season pack** (`preferSeasonZip`, same help text as the sibling cards). The shared archive cache is
used for containers (F-M845) and not for single fetches — a single file is episode-specific.

## The four switches (F-M933 a)

| Field | Label | Default | Meaning |
|---|---|---|---|
| `downloadEnabled` | Download | on | the source takes part in downloads |
| `packsEnabled` | Packs | on | season archives are offered and taken |
| `preferSeasonZip` | Prefer season pack | on | the pack is the first step, singles the fallback |
| `goodTagOnly` | Good tag only | **off** | only entries the site rates `good` |

`goodTagOnly` is off by default by the operator's decision (09.12.2026, answer to the question which
default he wants: "Aus (alle Einträge)"). The filter is a switch and not a fixed rule because the rating
belongs to the site, not to us.

## The handle

`SourceFetchRequest` carries no episode, but a container has to be resolved to one — so the handle carries
everything: `2m:<slug>:<language-key>:<id>:<episode>` (F-M933 g). A handle that does not start with `2m:` is
refused; the engine guesses nothing.

## Where it sits

**Seat 2 of 9** (operator's words 09.12.2026: "oder: right above tvst", F-M933); since F-M1127
addic7ed.com sits between it and tvsubtitles.net. The default order is `subsource.net`, `subf2m.co`,
`addic7ed.com`, `tvsubtitles.net`, `yts-subs.com`, `moviesubtitles.org`, `SubDL.com`,
`opensubtitles.com`, `wyzie.io`, and it is carried in four places that all have to agree:
`SourceRegistry.Seats`, the `gehoert` array of `SourceRegistry.Build`, the status-light block of
`configPage.html` and the stored `SourceOrderList`.

## What it costs and what it limits

Nothing in the way of an account and nothing in the way of a documented quota. The site answers without
credentials and sets no `x-ratelimit-*` header, so this source's pace is the run's pace (F-M587,
`MinCallPauseSec`). `CanQuota` is false for the same reason: there is no counter to read, and an invented
limit would be a claim about the source that nobody measured.

## Where it fails and how we answer

- **Zero hits are an answer.** An empty search or an empty language page yields no candidates and no fault;
  the run's condensation line shows `HTTP 200, 0 hit(s)`.
- **A container without the wanted episode** is a fault of the fetch, named in plain words: "the download
  holds N file(s) and none matches episode E".
- **An unknown language key** is answered as a no-search-base with the language named — the same shape
  tvsubtitles.net uses.
- **A transport failure** is `Transient`, so the other sources carry on (F-M629). Since F-M1211 a request that gets
  no answer within the answer timeout (125× the API pace) is one strike at once and is not retried; other transport
  errors keep the retry path. A 429 still walks the 5/25/125 ladder first. Since F-M1212 a thrown network failure
  (timeout, socket error, `HttpRequestException`, `IOException` — anything `TransientRetryHandler.IsTransient`
  classifies as transient) counts as a strike just like a returned Transient fault; caller cancellation is rethrown
  and not counted.

## The checks

`scripts/tests/subf2m` (T564, 35 checks) reads the parsers against stored pages — no network. It proves the
search and the season choice, by number and by ordinal word, and the 31 entries with 17 `good`. It also
covers the episode keys from `SxxExx` and `NxNN`, the container hint, the wrong language and the 59-key
table. The handle round trip, the four switches and the capabilities close it.

Next to it, the engine was measured on a real corpus of **345 files** (26 MB, 15 languages) assembled by the
standalone collector before the port: films, series, packs and single episodes. That corpus is also where
two decoding defects of the reader were found (a Latin-script file decoded as cp1251, and a plausibility
check that threw away 20 files) — both fixed, both now covered by F-M931's replacement path in the plugin.

## Where the rules live

F-M933 in `SPECIFICATION.md` §22 states the requirement; this paper is the reading view of it. The code
lives in `Jellyfin.Plugin.SubdlSync/Sources/Subf2m/` — `Subf2mClient.cs` (pages, parsing, download),
`Subf2mEngine.cs` (the four jobs, the handle, the container choice, the cache), `Subf2mLanguages.cs` (the
59-key table).

## What is kept of this source (F-M989)

Three different things, three homes, and the word *download* means only the first of them: a subtitle or a pack
coming from subf2m.co to us, counted as the container and the subtitles inside it.

- **The search answer** — the offers subf2m.co just listed, kept as the parsed list (`SubtitleHit`: identifier,
  language, rip, release, whole season, hearing impaired, files in the container) in the answer shelf beside the
  plugin database. One rule for every source: **60 minutes** with hits, **30 minutes** when the list was empty, and
  the parser version is part of the key, so a corrected reader takes effect at once. The page itself is never
  kept — it is 150–300 KB of menus, graphics, scripts and a session marker, while the answer is a few kilobytes.
- **The file** — the bytes subf2m.co delivers, kept in the archive store under the key that names the file
  (`/subtitles/searchbytitle?query=…` is a question and never a key). A subtitle that is not a ZIP is wrapped into a one-entry container
  first. This is what makes a second episode of the same pack cost no request.
- **Never kept** — the quota, the rate limit and anything else that changes with every request. Those are read
  live, every time; a stored state is a number from yesterday, and a run would decide on it.

The search itself (/subtitles/searchbytitle?query=…, then the title page and the subtitle list) runs only when the shelf has no answer. A hit costs no request, so it
does not appear in the source's light either — those count what went out.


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

F-M1212 adds: a thrown network failure (timeout, socket error, `HttpRequestException`, `IOException` —
anything `TransientRetryHandler.IsTransient` classifies as transient) counts as a strike just like a
returned Transient fault; caller cancellation is rethrown and not counted.
