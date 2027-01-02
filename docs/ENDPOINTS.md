# Endpoints — every source, one path

Eight endpoints carry one per source and direction, and the rest of the plugin stays as it is; this paper applies to the endpoints of the client. The checklist and its pitfalls stand normatively in §21 of `SPECIFICATION.md`, the boundary in `CONTRACTS.md`.

| Direction | SubDL | tvsubtitles.net | moviesubtitles.org | opensubtitles.com |
|---|---|---|---|---|
| Download | `ScribeDownloadEndpoint` — **wired** | `TvSubtitlesDownloadEndpoint` — in place, **wired** | `MovieSubtitlesEndpoints` — **wired** | `OsEndpoints` — **wired** while the engine is in the registry |
| Upload | `ScribeUploadEndpoint` — **wired** | `TvSubtitlesUploadEndpoint` — in place, **wired** | `MovieSubtitlesEndpoints` — **wired** | `OsEndpoints` — **wired**; the upload itself is the beta route, see `OPENSUBTITLES.md` |

`Wired` is the one answer to "does this source take part in the run". It is no longer a constant per class: the fourth source answers `_engine is not null`, because being in the registry is what makes it reachable.

`DownloadPipeline`, `UploadPipeline`, the plugin database, QA gates, the scheduler and the GUI layout are untouched. The SubDL endpoint is a thin translation around exactly the calls the pipeline made itself before, and the seam claims no wiring that does not exist — see `Wired`.

**subf2m.co brings no endpoint class either.** subf2m.co delivers its subtitles as containers it fetches itself (the pipeline calls that engine's `FetchAsync`), and it has no upload line at all: the page has no submission form (`/upload` answers 404). Its four page shapes, its 59 language keys and its two pack traps stand in [SUBF2M.md](SUBF2M.md).

**subsource.net brings no endpoint class, and that is on purpose.** subsource.net delivers its subtitles as containers it fetches itself, so the pipeline calls *that* engine's `FetchAsync` with the handle the search produced (CF-23/SR-29). It therefore adds no `…Endpoint` type, and it adds no upload line either: the documented API has no submit route. Its routes, its limits and its own waits stand in [SUBSOURCE.md](SUBSOURCE.md).

**yts-subs.com brings no endpoint class either.** Its archive address follows from the row's slug
(`https://subtitles.yts-subs.com/subtitles/<slug>.zip`), so the engine fetches the file itself
(fetched by its engine) and needs no page in between; there is no upload line. Films only, one
file per row — see [YTS.md](YTS.md).

**wyzie.io brings no endpoint class either.** Each hit carries its own token link, which the engine fetches itself (the pipeline calls that engine's `FetchAsync`), and it has no upload line at all: the interface has no submit route. Its codenames, its per-library billing and its one free usage route stand in [WYZIE.md](WYZIE.md).

**addic7ed.com brings no endpoint class either.** The download address is not derivable: `/original/<subid>/<version>` carries no language, `/updated/<lang>/<subid>/<version>` does. The row's own `href` is therefore taken over unchanged. The handle also carries the page the row came from, because the site answers a download without a `Referer` with a 302 onto the episode page. The engine fetches the file itself (the pipeline calls that engine's `FetchAsync`), it has no upload line (`/upload.php` answers 404 "You shouldn't be here") and no container. Its name-only route, its numeric languages and its per-row language check stand in [ADDIC7ED.md](ADDIC7ED.md).

## The seam

```csharp
public interface IDownloadEndpoint
{
    SubtitleProvider Provider { get; }
    bool Wired { get; }
    Task<IReadOnlyList<SubtitleHit>> SearchAsync(SubtitleQuery query, CancellationToken ct);
    Task<SubtitlePayload?> FetchAsync(SubtitleHit hit, CancellationToken ct);
}

public interface IUploadEndpoint
{
    SubtitleProvider Provider { get; }
    bool Wired { get; }
    Task<EndpointAnswer> SendAsync(UploadTicket ticket, CancellationToken ct);
}
```

`SubtitleQuery`, `SubtitleHit`, `SubtitlePayload`, `UploadTicket` and `EndpointAnswer` are neutral: no SubDL fields, no tvsubtitles fields. What a source cannot do is stated by its own endpoint with a reason, not by the caller through guessing.

## The catalog

```csharp
var catalog = new SubtitleEndpointCatalog(downloads, uploads);
catalog.AllDownloads            // all four, whether switched on or not
catalog.EnabledDownloads(config) // switch ON and Wired
catalog.Refused(config, SubtitleDirection.Download) // what does not run, with reason
```

`Enabled…` requires both, the switch and `Wired`; every source of the four answers `Wired` true today, so what keeps one out of a run is its switch, not its endpoint. `Refused` delivers the sentence the configuration page shows under the switch — one statement, not three. An endpoint on `Wired = false` reads: `tvsubtitles.net — endpoints are in place (fetch and upload), but not yet wired into the run: the switch has no effect yet.`

## ScribeDownloadEndpoint

It calls `SearchSubtitlesAsync` for one page and `DownloadSubtitleFileAsync`. `Map(SubtitleCandidate)` is a pure function and the suite checks it without network. SubDL has no rip cell, so the hit invents none and the rip stays in the release name.

## ScribeUploadEndpoint

It covers the single upload and refuses with a reason instead of sending halfway: season pack, because the pipeline builds that; missing IMDb identifier as `no-imdb`; bytes that are not UTF-8, because SubDL takes text and reading a cp1250 file as UTF-8 breaks Hungarian. Without a session a readable rejection comes back, not an exception.

## TvSubtitlesDownloadEndpoint

It resolves the series via the name, because the source has no id index, walks the episode pages of the season until one says `Staffel x Folge`, and filters the entries down to the wanted language. `SiteLanguage` is the only place that knows both vocabularies: `de → de`, `pt → pt`, `xx → null`.

## TvSubtitlesUploadEndpoint

It builds the form and sends multipart. Dry run is the default and is set from outside, from the plugin's `DryRun`, not read internally, which keeps the endpoint checkable. Season pack, unknown language, missing series name and a series the site does not carry: one reason each, no send attempt.

## Origin in the plugin database

| Field | Content |
|---|---|
| `Origin` | `subdl` or `tvsubtitles` |
| `OriginId` | the source's own id — tvsubtitles subtitle id (e.g. `170678`) or SubDL entry id |

Both fields have been carried since schema 10, in `sidecars` and in `embeds`. A tvst find is unambiguously identifiable: the id names the entry on the site and the content hash names the text, so both together are unambiguous and stored in the plugin database, not only in the log. `null` means "this row says nothing" — old row, hand copy, embedded track — and is never guessed, because a writer without knowledge does not delete an existing statement.

## Origin and re-up (TM-12)

Every subtitle carries its origin in the plugin database (`Origin`, `OriginId`, schema 10). `UploadGate.Decide` applies the rule per target source. With `Relaxed reup protection` on — the default — a fitted subtitle (sidecar slot 01–49, or an embedded/already-good track) from a known origin may be uploaded to any other source; same-source reup and untouched originals (slot 51–99) stay blocked. With the switch off, a known origin blocks every target. Unknown provenance allows every target, so the operator's own files are not rejected. The reasons are `origin:<source> — downloaded there, never uploaded` in strict mode, `same-source:<target> (came from <origin>)` for same-source reup in relaxed mode, `not-fitted` for an original sidecar in relaxed mode, and `already-uploaded:<source>` when the target already has the mark. Downloads write `Origin` with `Provenance.Name(cand.Provider)` plus the source's id.

## Four marks, one per source and direction (TM-12)

| Field | When it is filled | Where the value comes from |
|---|---|---|
| `ScribeDownloadId` | Download from SubDL | the SubDL entry id of the hit |
| `ScribeUploadId` | Upload to SubDL | the id from the upload's answer |
| `TvSubtitlesDownloadId` | Download from tvsubtitles.net | the subtitle id of the site (e.g. `170678`) |
| `TvSubtitlesUploadId` | Upload to tvsubtitles.net | **read back** from the episode page; if missing, an **own** id (`own:…`) |

Nothing new was needed for SubDL, whose answer already carries the id; it is only written into its own field as well. tvsubtitles.net answers the upload without an id, so the plugin reads it from the episode page afterwards, where language and release must match. If the read-back finds nothing, the plugin assigns an own id, `own:<quelle>:<Zeitstempel>:<8 Hex>`; the prefix makes it unmistakable against an id of the site, and the row then says "this upload happened, its target is our own mark" instead of "unknown". Only the field of the source that really took the upload is set. Schema 11 added the fields by `ALTER TABLE` in `sidecars` and `embeds`; only what is known is written, and an empty value deletes no existing statement.

## Order

Under Downloads the order is set: tvsubtitles.net first as the default, or SubDL first. Both endpoints are asked in that order, and their candidates for the same language are merged: the second endpoint gets its own attempt even if the first delivered a hit, and displaces nothing. The ranking leads with the source in the configured order, and pack and text score decide behind it. The abort "no other candidate can change this rejection" applies per source, so the search continues while a candidate of the other source is untried and counts its rejection budget anew. Before search, main pass, SDH variant and fetch, the switch of the own source is checked as `SourceAllowed`, and a candidate of a switched-off source is skipped instead of ending the run. Ranking, gates, fit, files area and origin are the same code for both orders.

## What counts as downloaded

With Auto-Sync on, a download counts as successful when the version passed significance (`alignedForNaming`). A kept original version is downloaded, not successful (`DownloadedWithoutSignificance`): the file is there and the pair stays open. With Auto-Sync off there is no fit and therefore no difference, so every fetch counts.

## Uploaded per source

The receipt is a row in the mark matrix: `Kind = track` or `file`, one `SourceId`, and `UploadedAt` set (ST-19,
UP-42). Filled means uploaded, empty means not, an id inside is a handle that may arrive later. The per-source
columns `ScribeUploadedAt` and `TvSubtitlesUploadedAt` are gone; a row that carried them was folded into the
matrix by the migration.

## No re-up, per source

"Already uploaded" is read from the target source's own mark, never from a shared `Status`. A single closed mark for `(mediaHash, position, language, HI)` of that source blocks the upload; who created the mark and which content hash it rests on do not matter. The origin check is separate (TM-12). `UploadGate.Decide` names the reason as `already-uploaded:<source>` or one of the TM-12 reasons.

## Upload: both endpoints in a chain

The upload walks the sources in the configured download order; a separate upload order does not exist. Before each source its switch is checked; off means skip this source and name it in the log, not end the chain. For each source `UploadGate.Decide` asks two questions: does the source already have its own closed mark, and does the provenance allow this target. With `Relaxed reup protection` on, a fitted subtitle from another source is allowed; same-source reup and originals stay blocked. With the switch off, a known origin blocks every target. Unknown provenance is allowed everywhere. A forbidden target is skipped with the matching reason. An error at A does not prevent B, because priority always wins. Afterwards every source that took the upload carries its own mark; before, none did.

## What is not wired yet

`Wired = true` for tvsubtitles means the pipelines call the catalog instead of the SubDL client, which wires it into the run. That is deliberately not done yet, because the order was "leave the rest as it is."

## Checks

Suite `scripts/tests/endpoints`, 1284 checks, no network:

```bash
DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 <dotnet>/dotnet run \
  --project scripts/tests/endpoints/endpoints.csproj -c Release -- <repo>
```

It drives the tvsubtitles side over a faked HTTP handler against the real pages from `scripts/tests/tvsubtitles/fixtures`, from the series list to the ZIP, and checks the SubDL side through its pure mapping and its rejections.

## Where the rules live

[SPECIFICATION.md](SPECIFICATION.md), mainly ST-22, DL-21, CF-13, TM-10, TM-10, TM-11, TM-11, TM-12, TM-12, TM-12, TM-13, TM-13, TM-14, TM-14 and TM-14; T204 runs in `endpoints`.

## Database console

`Plugins/SubdlSync/Database` is a read/write SQLite console for the plugin's own databases. It is gated by the `DatabaseConsoleEnabled` switch in Expert → General; when the switch is off both methods return 404.

| `db` value | File |
|---|---|
| `main` | `sub-scribe.sqlite` |
| `reports` | `sub-scribe-reports.sqlite` |
| `search-cache` | `api-search-cache.sqlite` |
| `audio-fit` | `audio-fit.sqlite` |

Any other name, or a name containing `/`, `\` or `..`, returns 400.

### GET `Plugins/SubdlSync/Database?db=<name>&sql=<statement>`

Read-only access. The connection is opened with `Mode=ReadOnly`. Allowed first keywords (case-insensitive, after comments/whitespace) are `SELECT`, `WITH`, `PRAGMA` and `EXPLAIN`. Exactly one statement is allowed; a `;` anywhere in the text returns 400. Results are capped at 500 rows; `truncated` is `true` when the cap is hit. Command timeout is 15 seconds.

Response: `{ "db": "...", "columns": ["..."], "rows": [[...]], "rowsAffected": 0, "truncated": false }`.

### POST `Plugins/SubdlSync/Database`

Body: `{ "db": "<name>", "sql": "<statement>", "params": [ ... ] }`. `params` is optional; values are bound positionally as `@p0`, `@p1`, etc.

Read-write access. Allowed first keywords are `INSERT`, `UPDATE` and `DELETE`. DDL (`CREATE`, `DROP`, `ALTER`, `VACUUM`, `REINDEX`), `ATTACH`/`DETACH` and `PRAGMA` are rejected with 400. Exactly one statement is allowed.

Response: `{ "db": "...", "columns": [], "rows": [], "rowsAffected": N, "truncated": false }`.

Each successful write logs one line at Normal level: `[Sub Scribe-DB] write {db}: {rowsAffected} row(s)`. The SQL text is never logged.

Both endpoints require an authenticated Jellyfin user (`[Authorize]`).
