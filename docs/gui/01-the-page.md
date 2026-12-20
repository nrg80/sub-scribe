## The tabs

| Tab | Carries |
|---|---|
| Essential (red) | what a run needs, in the order it is read: `Setup (required)` with the libraries, the target languages and the TMDb key as three sub-sections, one hint line under them (F-M860), then `Endpoint configuration (Recommended)` with the source tabs and cards and, below it, `Endpoint order`, then the refetch interval and `Media files`; the tab carries a red background so the first page is unmistakable (F-M850, F-M853, F-M856) |
| Status | the run itself, never a setting, in three blocks with their own headings: `Quota` (the bars per source), `Connections` (the status lights, one line each — no separators, ellipsis instead of wrapping, short system words like `TLS error`), `Library directories`; then `Workers` with the deferral lines, `Statistics`, `Reset statistics`, the page-wide `Refresh status` button and, under it, the refresh stamp (F-M851, F-M850, F-M270, F-M865) |
| Upload, Download | the run's own controls for that direction: arrival and follow-up rounds, the quality gates and, on the download side, the runtime tolerance; no provider tab of its own (F-M479) |
| Expert | the run's knobs: log verbosity, debounce, job spacing, rate limit, retries; the maintenance intervals with their manual buttons; the archive cache, banner patterns, score weights and dry runs; the hand-edited skip directories and file-name patterns, one entry per line, defaults pre-filled (F-M36); the plugin database actions |

The three run buttons and the `Stop all` button are no tab's property: they stand as a header directly below the tab
strip and above the tab content, and hold on every tab (F-M858). They sit in a three-column grid with the tab strip's own gap and share its
outer edges to the pixel (F-M863). The header sets `margin: 0` on its buttons, because the `emby-button` margin of
`.3em` that Jellyfin gives every button lands outside a grid column (F-M864).

The `Statistics` block carries eleven rows, in one order: the four direction counters (`Subtitles downloaded`, `Season packs downloaded`,
`Subtitles uploaded`, `Season packs uploaded`), the downloaded files rejected after the fetch, the auto-sync pair, the broken reports,
the upload QA fails and the two language-code rows. The auto-sync stands TWICE — `Downloads: Auto-Sync (text)` and
`Downloads: Auto-Sync (audio)` — because the fit measures against two references; a single row read only the audio side and said 0 while the
run was aligning against the embedded text track (F-M913, F-M928). Each row reads a field the statistics endpoint declares (F-M216).

Most sections begin with an intro block that says what the section does; `Endpoint order`, `Quota`, `Statistics`,
`Rate Limit`, `Retries` and `Skip filters` begin with the heading alone. Both controls at the end of the Status tab share one footprint:
full width, same grey (F-M758). No measurement appears on the page (F-M299).

## The required fields

One `required` marker stands on the page, in the heading of the setup block: `Setup (required)`, in the accent colour `#00a4dc`,
without extra spacing (F-M228, F-M860). The three fields under it carry no required marker of their own: `Libraries (opt-in)`,
`Target languages (download)` and `TMDb`. Every field still says where its value comes from (F-M222). The TMDb key is the
only mandatory credential (F-M497); a missing source key costs that source, never the run.

| Field | Where it stands | What its text says |
|---|---|---|
| Libraries (F-M213) | the page's own form, as the opt-in list of Jellyfin libraries | opt-in: nothing is processed until a library is picked — `Empty = off: no libraries, no run; no languages, no download.` (F-M230) |
| SubDL API key (F-M497, F-M688) | the source card; the engine declares it a secret field and marks it required in its schema | `Free API key after registration at subdl.com.`, with `subdl.com` as the link word; a field may carry one line of at most 80 characters (F-M745) |
| TMDb API key (F-M203) | the page's own form, as any secret field of a card (F-M753) | `Free API key after registration at themoviedb.org.`, the address as the link word; the stored key is never written into it, it shows the same dot pattern, and an empty field means leave it as it is (F-M755) |
| Target languages (F-M42) | the page's own form | — |

## The switches

Every source carries an `Upload` and a `Download` switch, and subsource.net and subf2m.co carry
`Download` alone, because neither has an upload route (F-M691, F-M693). The page carries no global direction switch any more. A switch nobody touched
falls back to that source's old value, and then to the source's default (F-M477, F-M503). A switch for a capability the site does not
offer is visible, switched off, and says why (F-M478) — except where the source has no such route at all and declares no field
(subsource.net's upload, below).
The page shows the effective state, not the stored field: an unset field appears ticked when
its default is on (F-M503), a stored `false` stays off, the tvst download is on unset and the tvst upload stays off. The quality-gate switch
names its own action, and the two directions do not share a wording (F-M385).

## The fields of a source

A source declares its own fields and the page renders them: `text`, `secret`, `number`, `switch`, `choice` and `url`. A `secret` field shows
its state, never its value, and `VisibleWhen` shows a field only while another field holds the expected value (F-M222 with §22).

| Source | Fields |
|---|---|
| `subdl` | eleven fields: the badges `Upload` (off), `Download` (on), `Packs` (on) and `Report` (on); `API key` (secret, required); `Email` and `Password` (visible while a key is stored — the login the key belongs to); `Prefer season pack` (on, with a help line as on every card — F-M754); `Continue after limit (upload)` and `Continue after limit (download)` (both on); `Allow AI translated subs` (off) |
| `tvsubtitles` | the badges `Upload` (off), `Download` (on), `Packs` (on) and `Report` (on), and `Prefer season pack` (on); the site demands no access data and declares no address field |
| `moviesubtitles` | the badges `Upload` (off) and `Download` (on); neither an address nor an access field — the access field fell out, it was empty from the start |
|| `subsource` | `Download` switch, one **secret** `API key` marked required, the `Packs` badge and `Prefer season pack` (always visible — no `VisibleWhen`, F-M901) (help `Free API key after registration at subsource.net.`, linking to `https://subsource.net`); the source declares no `Upload` field, see the card section below |
| `subf2m` | `Download` and `Packs` badges, `Prefer season pack` (on, same help line as the sibling cards) and `Good tag only` (**off**, help `Takes only entries the site rates good. Default: off.`); no access field and no address field — the site wants neither (F-M933) |
| `yts` | `Download` badge only (help `Films only — the site carries no series.`); no access field, no packs, no report — the site has no account and no upload route (F-M1120) |
| `wyzie` | `Download` badge and one **secret** `API key` marked required (help `Key at sub.wyzie.io/redeem.` with the address as a link); the **four free libraries** `charlie`, `oscar`, `quebec`, `xray` stand as one row captioned `free libraries`, the **nine Pro libraries** `foxtrot`, `india`, `juliet`, `mike`, `papa`, `romeo`, `zulu`, `tango`, `delta` as the row `pro libraries` below them (all off), then `Ki-Übersetzungen` (**off**, help `Nimmt maschinell übersetzte Zeilen mit. Aus: machine=exclude.`); no upload badge — the interface has no submit route (F-M1118, F-M1121) |

A source that cannot take part shows a dead lamp on its tab: filled green when it takes part, hollow grey when not (F-M744). The state
belongs where the choice between sources is made, and no card repeats it as a word. The endpoint's own `participates` answers, so a source
without access data, or with both directions closed, never looks like a running one; the hint under the name says what is missing, and grey
marks the state, not red (F-M228).

The cards stand behind one tab per source, not stacked one below the other (F-M743), each tab
carrying the source's short name as its label with the full name in its tooltip and the card head
(F-M746). subsource.net's tab is written out as `opensubtitles` and the first keeps `subsource`
while its card, light and status row say `subsource.net` (F-M834). Exactly one card is visible, the
first tab open when the page is drawn, and the strip carries the source name and a dot once the
source is configured, so one glance says which sources run. Switching hides the other cards but
keeps them in the document, with their values, their `VisibleWhen`, their own `Save` and their
result line. The values live in one file per source beside the plugin data, not in the page and not
in the plugin database, and the addresses come from the clients' constants, never from a second
hand-typed copy (§22).

The endpoint order stands under the strip, below the cards (F-M856). What a source is and can comes first, the order in
which the sources are asked second. `Endpoint order` is no sort of the hits. It is the order in which the sources are asked, and
the leading rank when the candidates are ranked (F-M494, F-M504).

## The worker rows

Seven rows stand in the Workers block of the Status tab, one per worker: the display name, the moment the run began, and one outcome word
with its colour. The answer behind them also carries the run's one-line detail, and the row never prints it. The rows are read from the
plugin database, not from memory, so a Jellyfin restart neither resets them nor turns a run of two minutes ago into "never run" (F-M621); a
worker that never ran reads `never` with an empty start (F-M365, F-M366).

| Row | What it owns | Who writes it |
| --- | --- | --- |
| `Seeder` | the scan of the selected libraries and the queue it fills | the event dispatcher, before each direction runs |
| `Download` | the download run's own work | the download run, from the moment its queue is prepared |
| `Auto-Sync` | the alignment of the fetched files onto their own embedded subtitle, and onto the audio only when there is no text track | the download run that feeds it |
| `Upload` | the upload run's own work | the upload run, from the moment its queue is prepared |
| `Upl. Postproc.` | moving stored upload ids to the published entry ids | the postprocessing task |
| `Database` | checking the stored state against the filesystem | the database refresh task |
| `OSHash` | recomputing expired or changed hashes | the hash refresh task |

The order and the names live in one list in the registry, so the section is complete before any worker has run, and a rename reaches rows of
an older build without a migration. A row whose key is gone from that list is dropped.

## One row, one result

Every worker reports only itself (F-M322, F-M328): the download row says what the download did, the upload row what the upload did, and the
seeder's counts stay on the seeder's row. A direction row is written by that direction's own run, start to finish, and the waiting task
marks nothing. A direction must never light up while the seeder is still scanning, because the light means work in flight and the scan is
the seeder's work (F-M289). One cycle started at 16:16, the seeder scanned until 17:12, and the page read `ok`, because the waiting task had
reported success for work that was not its own. A full scan of 748 items took 56 minutes on the measured host, and that hour belongs to the
seeder's row and to no other. A direction that did nothing gets no row at all — switched off, allowance spent, or a cycle that ended before
it began — and the log carries the line instead (F-M365, F-M366).

## Who marks a row and who closes it

A row turns `run` when its own work begins, not when the cycle does: the seeder just before its scan, a direction once its queue is
prepared, the alignment when a download run with its switch on opens it. `Finish` closes it with the end stamp and the outcome, keeping the
start stamp it finds, so the duration is the run's real one. The start writes whether the run is dry, so the grey `dry` stands beside the
word while it runs (F-M398, F-M401). A cancellation stamps both ends with the moment and reads `cancel` in the same grey as `skip`
(`#767676`), since nothing went wrong either way (F-M353, F-M409). Every write is wrapped, so a failing record never breaks the run.

Only `Finish` and the cancellation close a row, and both need the living process, so a restart in mid-run left `run` without an end while
the stop button answered that no cycle was active. The start sweeps every open row, writes the moment it was found as the end, `failed` as
the outcome and `process ended mid-run (closed at the next start)` as the detail; it is no cancellation, because nobody pressed a button
(F-M621, F-M293).

## A pending fire and a deferral

A recovery fire is one shot per direction, armed whenever that direction has to come back later — a quota stop, an overload, a busy lock, a
library scan in the way — and it survives a restart in its own file (F-M65, F-M116). While one is pending, the row reads `defer` in yellow
whichever outcome it stored, including `failed`, because the retry is what happens next; only `run` is stronger (F-M436). The moment and
cause stand on the line under the list: the worker's name, the server's wording and `next attempt` with day and time, and the armed
postprocessing has its own line there (F-M445). An elapsed deadline is not a pending fire, so row and line fall back to the record (F-M368).

A job that meets a busy run lock does not wait: it returns at once and reschedules in job-spacing steps (F-M152), and the two maintenance
rows write `deferred` with `lock busy — rescheduled`. The cycle owns no row, so its deferral carries its own due moment, reason and attempt
against the limit on the cycle's line below the list (F-M623); the reason belongs to the moment, so a fresh deferral cannot wear the
previous run's cause (F-M475).

