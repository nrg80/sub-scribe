# A new source, end to end — the checklist that would have saved a day

This paper is written for the **next** engine. Every item below was measured on subf2m.co on 09.12.2026,
while wiring the sixth source into a build that already had five. None of it is theory: each line names the
symptom that sent us looking, and the numbers that proved it.

The short version: **an engine can be complete, compile, pass its own unit tests, light up green on the
card — and still never be asked.** Nothing in the build says so; the only witness is the counter block in
`GET Plugins/SubdlSync/Sources`.

## The seven doors

### 1. The run asks only sources with a wired download endpoint

`DownloadQueryOrder` keeps `EndpointFor(key) is { Wired: true }`, and the endpoint catalogue is filled from
the engines that report `UsesEngineEndpoint`. An engine that omits the capability is dropped **silently**,
before any request.

- **Symptom:** every switch on, light green, `Participates: true` — and the source appears in no log line.
- **Measurement:** counters for the same run — subsource **48** requests, subdl **49**, tvst **47**, os
  **85**, subf2m **0**.
- **Rule:** a new engine sets `UsesEngineEndpoint = true` in its `Seat` unless it truly owns its own
  endpoint class. subsource.net and opensubtitles.com do exactly this.

### 2. The archive cache has a read side and a write side

`ArchiveDiskCache` is shared by every source that offers packs. Reading is easy to wire by accident;
writing is the half that is forgotten.

- **Symptom:** a season pack is downloaded again for every episode of the same pack.
- **Measurement:** the whole Subf2m folder contained **no** `Put` call; the engine read a key that
  nothing ever wrote.
- **Rule:** after a successful **multi-file** archive fetch, `cache.Put(key, bytes)`. A single-file fetch
  never goes in — it belongs to one episode and would be served to the next one under the same key.
- **Proof:** fetch episode 1 (one network call), then episode 2 — served from disk, still one call
  (T564, F-M933 l).

### 3. A capability's fallback is the SEAT, not the registry parameter

`seasonPacks` in the registry is the **upload slot** (F-M654) and is always off for a download-only source.
Used as the fallback for `CanOfferSeasonPacks`, it switches every pack off while the card shows "Packs on".

- **Symptom:** the card said `packsEnabled: true`, the live self-report said `CanOfferSeasonPacks: false`.
- **Rule:** fall back to `Seat.CanOfferSeasonPacks` (F-M933 i).

### 4. The enum and the store name travel together

`SubtitleProvider` gets the value at the **end** (existing numbers stay), and `SourceStore` gets the key in
`MarkSources`. Without the second half, `SourceNameOf` falls back to SubDL and the source writes its
subtitles under a foreign name (the F-M827 trap).

### 5. The page must show the seat order, not an old default

`configPage.html` pre-filled the hidden order field with the three-name list
(`subdl,tvsubtitles,moviesubtitles`). Everything the list did not name was appended — a new source landed
on **place 6** while cards, run and self-report said place 3.

- **Rule:** with no saved list the order is the seat order, and writing the page does not silently derive a
  new value for an empty list (F-M933 j).

### 6. The banner list needs the source's own host — and the raw text

Every site stamps its name into some downloads. The list is `DownloadBannerPatterns`, defaulted from
`QaGates.SiteBannerHosts`.

- **Measured on subf2m.co:** 4 of 329 corpus files carry `<font color=#ff0000>[ wWw.F2M.Top ]</font>`, plus
  single uploader credits with a donation link.
- **Trap:** the line is **entirely markup** — the cleaner removes `<…>` and the whole `[…]`, leaving
  whitespace. A pattern matched only against the cleaned text never fires (a dead entry in the list). The
  check therefore matches cleaned **and** raw text (F-M934).
- **Rule:** host as an expression with an escaped dot (`f2m\.top`), never as a bare name.

### 7. Verify live, not only in the unit test

The unit test asserted `Engine.Seat` and was green while the running plugin answered
`CanOfferSeasonPacks: false`. The live answer is the one the operator sees.

- `GET Plugins/SubdlSync/Sources` → `Capabilities`, `Configured`, `Participates`, `Fields`, `Counters`.
- `GET Plugins/SubdlSync/Status` → the light of the new source.
- `GET Plugins/SubdlSync/Quota` → does the source have a quota at all (subf2m has none).
- After the first real run: `Counters.Requests` must be **> 0**. Zero there means "never asked", not
  "nothing found".

## What a source must also decide, once

- **Directions.** Download and upload are separate switches. subf2m.co has no upload and no reporting
  channel (`/upload`, `/login`, `/register` → 404), so `SendAsync` and `ReportAsync` answer "not
  possible" instead of pretending.
- **Seasons.** `CanOfferSeasonPacks` (offer packs) and `CanSeasonPacks` (upload slot) are two answers, not
  one. A source that only downloads keeps the second off and the first on.
- **Strikes.** The ladder is the same for every source: only a transient fault costs a strike; strikes 1
  and 2 keep the place, the third pauses the source for `JobSpacingMinutes` (default 15, clamp 5–120).
  "Nothing found" is `NoSearchBase` and costs nothing. A source with no key and no quota can never leave a
  run "for good" — only the pause applies.
- **Silence.** An engine that logs nothing is invisible in a run. That is not what makes it unasked (the
  counter is), but it is what makes the diagnosis take a day.
