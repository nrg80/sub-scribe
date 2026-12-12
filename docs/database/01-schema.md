## 1. What it is

The plugin database is our own store of rows: identifiers, marks, locks, counters — and the only place
where the plugin's knowledge survives a restart (F-M194). It is not a cache of Jellyfin's library and
not a copy of any source's catalogue: it holds what **we** decided and what **we** saw.

## 2. The four levels

The **table name is the level**, and every identifier says which level it belongs to (F-M671, F-M676):

- **`pack`**: a whole season's subtitles for one language, as one container. Identifier `[xxxx]`.
- **`file`**: one media file. Identifier `#yyyyy`.
- **`track`**: one subtitle stream **inside** a media file. Identifier `#yyyyy#zzz`, where the file
  stands in the identifier (F-M676).
- **`sidecar`**: a loose subtitle beside the media file. Identifier `#yyyyy&zzz`, again with the file
  in it (F-M674).

Two prohibitions follow from that, and they are worth naming because they were defects before.
**file and track carry no pack identifier**, because the membership lives in its own table (F-M673,
F-M677), and **no column is called `Id`** while meaning something else.

## 3. The tables at a glance

Fourteen tables exist. Nine belong to the model proper, five are small side tables that migrations
create.

**The entity level**
- `pack` has 16 columns: `PackId`, `SeasonKey`, `Source`, title identifiers, `Season`, `Language`,
  `HearingImpaired`, `ReleaseName`, `Signature`, `MtimeUnix`, `EpisodeCount`, `Episodes`,
  `AbsorbedIds`, `Created`, `Updated`.
- `file` has 24 columns: `FileId`, `OsHash`, `FileName`, `Size`, `MtimeUnix`, `Path`, `JellyfinItemId`,
  the per-source title identifiers, `IsSeries`, `Season`, `Episode`, the search bookkeeping, `Created`,
  `LastSeen`. **No language, no hearing-impaired, no pack identifier**, because a file has no subtitle
  property.
- The search bookkeeping is **one note per source** (`LastSearchPerSource`): which source asked this
  entry, when, and for which language list. It decides what is due — an entry is due as soon as one
  switched-on source has no note, a note for another language list, or one older than the window
  (F-M951). `LastSearchEmptyUtc` stays beside it: it says the title is not there, not that a source
  is behind. `LastSearchUtc`, `LastSearchLanguages` and `LastSearchSources` are the older single stamp;
  they are no longer written and only cleared, so that rows carried over from earlier versions leave
  nothing behind.
- `track` has 16 columns: `TrackId`, `TrackNumber`, `MediaHash`, `SubPos`, `Language`,
  `HearingImpaired`, `Forced`, `ContentHash`, `Status`, `Reason`, `StatusAt`, `Origin`, the
  detection fields, `Created`, `LastSeen`.
- `sidecar` has 20 columns: `TrackId`, `TrackNumber`, `MediaHash`, `ContentHash`, `FileName`, `Path`,
  `Language`, `HearingImpaired`, `Forced`, `Status`, `Reason`, `StatusAt`, `Origin`, title
  identifiers, `IsSeries`, `Season`, `Episode`, `Created`, `LastSeen`.

**The membership**
- `pack_track` holds `PackId`, `TrackId` and `Added`, with a foreign key on both sides.

**The source level**
- `upload` has `SubjectId`, `Source`, `UploadedAt`, `RefusedAt`, `RefusedReason`, `RefusalSignature`,
  `Fingerprint`, `MtimeUnix`, `Written`. `UploadedAt` is the receipt of that send: set means uploaded,
  empty means not uploaded (F-M977).
- `reference` has `SubjectId`, `Source`, `DownloadSourceId`, `UploadedId`, `ItemId`, `SdId`, `Url`,
  `Written` (F-M672).
- `badapple` has `SubjectId`, `Source`, `SourceId`, `Member`, `Language`, `Reason`, `Finding`, `NId`,
  `ReleaseName`, `Kind`, `ReportedAt`, `ReportState`, `Written`.
- `source_matrix` has 20 columns: `Id`, `MediaHash`, the title identifiers, `Source`, `Kind`,
  `Language`, `Season`, `Episode`, `SubPos`, `HearingImpaired`, `ClosedAt`, `Fingerprint`,
  `MtimeUnix`, `SourceId`, `UploadId`, the refusal triple, `Written` (F-M650, F-M668, F-M669).

**The side tables**
- `tmdb_answers` has `Id` and `Value`: the answers a title question already got.
- `aired_seasons` has `Id` and `Value`: how many seasons a series has aired.
- `title_failures` has `Id`, `Attempts`, `Closed` and `Reason`: the title lock (F-M198). Its write date is the anchor of the pause (F-M771) — the moment the title opens for its one probe is computed from it, so no column is added for a date that can be computed.
- `source_refusals` has `Id`, `Signature` and `Reason`: a refusal that a changed content no longer matches.
- `pack_seasons` has `Id`, `Signature`, `Verdict` and `Reason`: the per-season refusal, keyed on the
  fingerprint of the content.

## 4. Keys and identifiers

- **The key is the identifier.** `FileId` is the text `#yyyyy` itself, not a number pointing at one
  (F-M676); the same for `TrackId` (`#yyyyy#zzz`) and for a loose subtitle (`#yyyyy&zzz`, F-M674).
- **The number inside is one range per file across `track` and `sidecar`**: the plugin assigns it at
  first sight and never re-assigns or reuses it. It derives the ffmpeg position (`0:s:N`) from it at
  runtime and never stores it as the identity.
- **One unique property per file:** `OsHash` has a unique index (`IX_file_OsHash`), and the plugin
  checks it against path and file name: a media file that was re-hashed is the same row, a different
  file with the same name is not.
- **The content hash is the second key space**, on track and sidecar (`ContentHash`): it describes
  the bytes and therefore the duplicate guards, not the place.

## 5. The membership table

`pack_track` holds which tracks belong to which pack, with the timestamp of the joining. That is why
`file` and `track` carry no pack identifier (F-M673, F-M677): membership is a relation, not a column,
and a pack that is purged takes its rows with it while the tracks stay where they are.

## 6. The source level

Everything that belongs to **one** source lives in its own table, never in a column of the entity level
— that is what makes a third source possible without touching the entity tables (F-M668, F-M669):

- `upload` says what a source answered about one subtitle: the time it went up, or the refusal with
  its reason, its signature and the fingerprint of the content.
- `reference` keeps the foreign identifiers apart: the source's own download identifier, our upload
  identifier, the item identifier, `SdId`, a URL (F-M672).
- `badapple` keeps a bad download together with the foreign identifier **and the member**, the file
  inside the pack that was bad (F-M679).
- `source_matrix` is the mark matrix: one row per (media, source, kind, language), carrying the
  verdict, the signature and the time.

## 7. Adding another source

**A source is a value, never a schema object.** That is the whole rule, and it is what makes a third
source possible (F-M668, F-M669): there is no table per source, no column per source, and nothing in
the model knows a source by name.

What a new source brings, and where it appears without any schema change:

- its **settings file of its own** and its entry in the catalogue, both outside the database
  (F-M683);
- rows in **`source_matrix`** as soon as it has marks: one row per (media, source, kind, language), and
  for a track also per **position**, because `file` and `pack` carry no position (F-M669);
- rows in **`upload`** when it answers a submission, with the refusal triple when it refuses;
- rows in **`reference`** for its own identifiers: the download identifier, our upload identifier, the
  item identifier (F-M672);
- rows in **`badapple`** when a download from it turned out bad, with the foreign identifier and the
  member inside the pack (F-M679).

**The test of the model:** if attaching a source ever needs a migration or a schema version bump, the
model is wrong and the new column is the defect. A source that is withdrawn keeps its rows — they are
history — but nothing reads them any more, and its marks are never read as another source's.

