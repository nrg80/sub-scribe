## The tabs

| Tab | Carries |
|---|---|
| Essential (red) | what a run needs, in the order it is read: `Setup (required)` with the libraries, the target languages and the TMDb key as three sub-sections, one hint line under them (SR-44), then `Endpoint configuration (Recommended)` with the source tabs and cards and, below it, `Endpoint order`, then the refetch interval, `Media files` and `Library IDs`; the tab carries a red background so the first page is unmistakable (SR-43, SR-43, SR-43) |
| Status | the run itself, never a setting, in three blocks with their own headings: `Quota` (the bars per source), `Connections` (the status lights, one line each — no separators, ellipsis instead of wrapping, short system words like `TLS error`), `Library directories`; then `Workers` with the deferral lines, `Statistics`, `Reset statistics`, the page-wide `Refresh status` button and, under it, the refresh stamp (SR-43, SR-43, CF-07, SR-44) |
| Upload, Download | the run's own controls for that direction: arrival and follow-up rounds, the quality gates, the embedded-text-track gate switch and, on the download side, the runtime tolerance; no provider tab of its own (CF-13) |
| Expert | the run's knobs: log verbosity, debounce, job spacing, rate limit, retries; the maintenance intervals with their manual buttons; the archive cache, banner patterns, score weights, dry runs and the `Database console`; the hand-edited skip directories and file-name patterns, one entry per line, defaults pre-filled (CF-02); the plugin database actions |

The three run buttons and the `Stop all` button are no tab's property: they stand as a header directly below the tab
strip and above the tab content, and hold on every tab (SR-44). They sit in a three-column grid with the tab strip's own gap and share its
outer edges to the pixel (SR-44). The header sets `margin: 0` on its buttons, because the `emby-button` margin of
`.3em` that Jellyfin gives every button lands outside a grid column (SR-44).

The `Statistics` block carries nine rows. The two volume counters lead (`Subtitles fetched (files/subs)` and `Subtitles uploaded (files/subs)`). Then come the rejected downloads, the auto-sync pair, the broken reports, the upload QA fails, the media files whose language codes were written, and the Jellyfin ids corrected by the library id worker.
The auto-sync stands TWICE — `Downloads: Auto-Sync (text)` and `Downloads: Auto-Sync (audio)` — because the fit measures against two references. A single row read only the audio side and said 0 while the run was aligning against the embedded text track (DL-19, UP-51). Each row reads a field the statistics endpoint declares. The `Jellyfin ids corrected` row reads the same `IdsCorrected` field that the reset endpoint returns (CF-12, TM-27).

Most sections begin with an intro block that says what the section does; `Endpoint order`, `Quota`, `Statistics`,
`Rate Limit`, `Retries` and `Skip filters` begin with the heading alone. Both controls at the end of the Status tab share one footprint:
full width, same grey (CF-07). No measurement appears on the page (CF-10).

## The required fields

One `required` marker stands on the page, in the heading of the setup block: `Setup (required)`, in the accent colour `#00a4dc`,
without extra spacing (CF-09, SR-44). The three fields under it carry no required marker of their own: `Libraries (opt-in)`,
`Target languages (download)` and `TMDb`. Every field still says where its value comes from (CF-09). The TMDb key is the
only mandatory credential (TM-01); a missing source key costs that source, never the run.

| Field | Where it stands | What its text says |
|---|---|---|
| Libraries (CF-01) | the page's own form, as the opt-in list of Jellyfin libraries | opt-in: nothing is processed until a library is picked — `Empty = off: no libraries, no run; no languages, no download.` (CF-01) |
| SubDL API key (TM-01, ST-27) | the source card; the engine declares it a secret field and marks it required in its schema | `Free API key after registration at subdl.com.`, with `subdl.com` as the link word; a field may carry one line of at most 80 characters (CF-10) |
| TMDb API key (TM-01) | the page's own form, as any secret field of a card (CF-15) | `Free API key after registration at themoviedb.org.`, the address as the link word; the stored key is never written into it, it shows the same dot pattern, and an empty field means leave it as it is (CF-11) |
| Target languages (DL-27) | the page's own form | — |

## The switches

Every source carries an `Upload` and a `Download` switch, and subsource.net and subf2m.co carry
`Download` alone, because neither has an upload route (ST-28, ST-29). The page carries no global direction switch any more. A switch nobody touched
falls back to that source's old value, and then to the source's default (CF-13, CF-13). A switch for a capability the site does not
offer is visible, switched off, and says why (CF-13) — except where the source has no such route at all and declares no field
(subsource.net's upload, below).
The page shows the effective state, not the stored field: an unset field appears ticked when
its default is on (CF-13), a stored `false` stays off, the tvst download is on unset and the tvst upload stays off. The quality-gate switch
names its own action, and the two directions do not share a wording (CF-13).

## The fields of a source

A source declares its own fields and the page renders them: `text`, `secret`, `number`, `switch`, `choice` and `url`. A `secret` field shows
its state, never its value, and `VisibleWhen` shows a field only while another field holds the expected value (CF-09 with §22).

| Source | Fields |
|---|---|
| `subdl` | eleven fields: the badges `Upload` (off), `Download` (on), `Packs` (on) and `Report` (on); `API key` (secret, required); `Email` and `Password` (visible while a key is stored — the login the key belongs to); `Prefer season pack` (on, with a help line as on every card — CF-11); `Continue after limit (upload)` and `Continue after limit (download)` (both on); `Allow AI translated subs` (off) |
| `tvsubtitles` | the badges `Upload` (off), `Download` (on), `Packs` (on) and `Report` (on), and `Prefer season pack` (on); the site demands no access data and declares no address field |
| `moviesubtitles` | the badges `Upload` (off) and `Download` (on); neither an address nor an access field — the access field fell out, it was empty from the start |
|| `subsource` | `Download` switch, one **secret** `API key` marked required, the `Packs` badge and `Prefer season pack` (always visible — no `VisibleWhen`, SR-15) (help `Free API key after registration at subsource.net.`, linking to `https://subsource.net`); the source declares no `Upload` field, see the card section below |
| `subf2m` | `Download` and `Packs` badges, `Prefer season pack` (on, same help line as the sibling cards) and `Good tag only` (**off**, help `Takes only entries the site rates good. Default: off.`); no access field and no address field — the site wants neither (SR-29) |
| `yts` | `Download` badge only (help `Films only — the site carries no series.`); no access field, no packs, no report — the site has no account and no upload route (SR-29) |
| `wyzie` | `Download` badge and one **secret** `API key` marked required (help `Key at sub.wyzie.io/redeem.` with the address as a link); the **four free libraries** `charlie`, `oscar`, `quebec`, `xray` stand as one row captioned `free libraries`, the **nine Pro libraries** `foxtrot`, `india`, `juliet`, `mike`, `papa`, `romeo`, `zulu`, `tango`, `delta` as the row `pro libraries` below them (all off), then `AI translations` (**off**, help `Takes machine-translated rows along. Off: machine=exclude.`); no upload badge — the interface has no submit route (SR-32, SR-44) |

A source that cannot take part shows a dead lamp on its tab: filled green when it takes part, hollow grey when not (CF-14). The state
belongs where the choice between sources is made, and no card repeats it as a word. The endpoint's own `participates` answers, so a source
without access data, or with both directions closed, never looks like a running one; the hint under the name says what is missing, and grey
marks the state, not red (CF-09).

## Library ids and the database console

Two switches sit outside the source cards and outside the direction controls.

Under **Essential → Library IDs**, `Correct IMDb / TMDb ids from TMDb` is off by default. When it is
on, every seeder run tests each library item's ids against TMDb by title and year and writes the
corrected pair back to Jellyfin before the pipelines of the same cycle run. The worker has its own
`IDs` row in the status list and reports how many ids were corrected; see [docs/ID-CORRECTION.md](../ID-CORRECTION.md) (TM-27).

Under **Expert → General**, `Database console` is off by default. When it is off, the path
`/Plugins/SubdlSync/Database` answers HTTP 404. When it is on, the same path offers a read/write SQLite
console for the plugin's own databases. The switch is documented as LG-23.

Under **Download → Quality gates**, `Replace embedded subtitles that fail the download gates` is on by default. It makes the plugin treat an embedded text track as absent when the same language, structure, minimum-cue and runtime checks that reject a fetched candidate also reject the embedded track (DL-26). PGS and VobSub tracks are not measurable text and are treated as open. The switch is independent of `Only missing languages`; even with `Only missing languages` off, the auto-sync still checks the embedded track before using it as a reference.

Under **Upload → General**, `Relaxed reup protection` is on by default. When it is on, fitted subtitles (sidecar slots 01–49 or embedded/already-good tracks) from a known source may be uploaded to other sources; same-source reup and untouched originals (slots 51–99) stay blocked. When it is off, the old strict rule applies: a known origin blocks every target (TM-12). The same question is asked once by `SidecarsNeedWorkFor` and used both by the seeder and by the pipeline head, so a sidecar that is open for a source in the queue is also open when the run reaches the file.

The cards stand behind one tab per source, not stacked one below the other (CF-14). Each tab
carries the source's short name as its label; the full name lives in the tooltip and the card head
while its card, light and status row say `subsource.net` (SR-29). The card head links the full
domain next to the Movies/TV shows tag, opening it externally with `target="_blank"` and
`rel="noopener noreferrer"`; the link text and target are taken from the source's own `displayName`,
with no hard-coded domain list. Exactly one card is visible, the first tab open when the page is
drawn, and the strip carries the source name and a dot once the source is configured, so one glance
says which sources run. Switching hides the other cards but keeps them in the document, with their
values, their `VisibleWhen`, their own `Save` and their result line. The values live in one file per
source beside the plugin data, not in the page and not in the plugin database, and the addresses come
from the clients' constants, never from a second hand-typed copy (§22).

The endpoint order stands under the strip, below the cards (SR-43). What a source is and can comes first, the order in
which the sources are asked second. `Endpoint order` is no sort of the hits. It is the order in which the sources are asked, and
the leading rank when the candidates are ranked (TM-14, TM-14).

## The worker rows

Seven rows stand in the Workers block of the Status tab, one per worker: the display name, the moment the run began, and one outcome word
with its colour. The answer behind them also carries the run's one-line detail, and the row never prints it. The rows are read from the
plugin database, not from memory, so a Jellyfin restart neither resets them nor turns a run of two minutes ago into "never run" (LG-15); a
worker that never ran reads `never` with an empty start (LG-16, LG-16).

| Row | What it owns | Who writes it |
| --- | --- | --- |
| `Seeder` | the scan of the selected libraries and the queue it fills | the event dispatcher, before each direction runs |
| `Download` | the download run's own work | the download run, from the moment its queue is prepared |
| `Auto-Sync` | the alignment of the fetched files onto the file's own first embedded subtitle text track, but only when that track passes the download gates; the audio track is used only when the text track fails or is absent | the download run that feeds it |
| `Upload` | the upload run's own work | the upload run, from the moment its queue is prepared |
| `Postproc` | moving stored upload ids to the published entry ids | the postprocessing task |
| `Database` | checking the stored state against the filesystem | the database refresh task |
| `OSHash` | recomputing expired or changed hashes | the hash refresh task |

The order and the names live in one list in the registry, so the section is complete before any worker has run, and a rename reaches rows of
an older build without a migration. A row whose key is gone from that list is dropped.

## One row, one result

Every worker reports only itself (DL-25, DL-22): the download row says what the download did, the upload row what the upload did, and the
seeder's counts stay on the seeder's row. A direction row is written by that direction's own run, start to finish, and the waiting task
marks nothing. A direction must never light up while the seeder is still scanning, because the light means work in flight and the scan is
the seeder's work (LG-16). One cycle started at 16:16, the seeder scanned until 17:12, and the page read `ok`, because the waiting task had
reported success for work that was not its own. A full scan of 748 items took 56 minutes on the measured host, and that hour belongs to the
seeder's row and to no other. A direction that did nothing gets no row at all — switched off, allowance spent, or a cycle that ended before
it began — and the log carries the line instead (LG-16, LG-16).

## Who marks a row and who closes it

A row turns `run` when its own work begins, not when the cycle does: the seeder just before its scan, a direction once its queue is
prepared, the alignment when a download run with its switch on opens it. `Finish` closes it with the end stamp and the outcome, keeping the
start stamp it finds, so the duration is the run's real one. The start writes whether the run is dry, so the grey `dry` stands beside the
word while it runs (LG-17, UP-25). A cancellation stamps both ends with the moment and reads `cancel` in the same grey as `skip`
(`#767676`), since nothing went wrong either way (LG-16, LG-17). Every write is wrapped, so a failing record never breaks the run.

Only `Finish` and the cancellation close a row, and both need the living process, so a restart in mid-run left `run` without an end while
the stop button answered that no cycle was active. The start sweeps every open row, writes the moment it was found as the end, `failed` as
the outcome and `process ended mid-run (closed at the next start)` as the detail; it is no cancellation, because nobody pressed a button
(LG-15, LG-15).

## A pending fire and a deferral

A recovery fire is one shot per direction, armed whenever that direction has to come back later — a quota stop, an overload, a busy lock, a
library scan in the way — and it survives a restart in its own file (RS-10, RS-13). While one is pending, the row reads `defer` in yellow
whichever outcome it stored, including `failed`, because the retry is what happens next; only `run` is stronger (UP-24). The moment and
cause stand on the line under the list: the worker's name, the server's wording and `next attempt` with day and time, and the armed
postprocessing has its own line there (UP-27). An elapsed deadline is not a pending fire, so row and line fall back to the record (ST-01).

A job that meets a busy run lock does not wait: it returns at once and reschedules in job-spacing steps (LG-12), and the two maintenance
rows write `deferred` with `lock busy — rescheduled`. The cycle owns no row, so its deferral carries its own due moment, reason and attempt
against the limit on the cycle's line below the list (LG-18); the reason belongs to the moment, so a fresh deferral cannot wear the
previous run's cause (UP-29).

