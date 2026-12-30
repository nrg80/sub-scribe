## 21. Adding another source — checklist and pitfalls

**F-M564 [U]:** **A further source is adopted through the contract, never through the pipeline.**
The pipeline knows no source by name: it asks the registry which engines exist, whether the switch is on
and whether the source carries the language. Whoever parks a source "quickly" in an `if` chain of the
pipeline has two truths — exactly the defect from chapter 3.4, only in another place.

The order below is the order of the dependencies. Every step without the previous one yields a source that
silently does not run: it compiles, it lights up green on its card, and a run never asks it. Steps 1–5 make
it exist, 6–12 make it visible to the run, 13–18 make it honest and proven.

### 21.1 Make it exist

1. **The engine** implements `ISourceEngine` — `Capabilities`, `Fields`, `SearchAsync`, `FetchAsync`,
   `SendAsync`, `ReportAsync`. A direction the site does not have answers "not possible" with a reason
   instead of an empty success: subf2m.co has no upload and no reporting channel, so both jobs answer
   `Failed` with a sentence (F-M933 f).
2. **The seat.** Each engine carries one static `Seat` (a `SourceCapabilities`) and stands in
   `SourceRegistry.Seats`. **The position in that line is the default question order** — cards, the
   overview and the fallback of the run all read it (F-M767/F-M768), so the operator's ranking is set here
   and not in the pipeline (F-M833/F-M836/F-M933).
3. **`UsesEngineEndpoint = true`** — unless the source brings its own endpoint class. `DownloadQueryOrder`
   keeps `EndpointFor(key) is { Wired: true }`, and the endpoint catalogue only takes the engines that
   report the capability. Omitted, the source is dropped **silently**, before any request: measured
   09.12.2026 subf2m **0** requests against subsource 48, subdl 49, tvst 47, os 85 (F-M933 k).
4. **The keys, all four.** `SubtitleProvider` value at the **end** of the enum; a branch in
   `SourceSwitches.KeyOf`; the key in `SourceTraffic.KnownKeys`; and the key in `SourceStore` plus
   `MarkSources`. `Provenance.Name` resolves through the seat, so a forgotten branch falls back to
   **subdl** and the source writes under a foreign name (F-M827). The run resets its counters from
   `KnownKeys`, so a forgotten entry there shows a foreign source's numbers.
5. **The store columns** stay what they are: since F-M668 the source is a **value** in `source_matrix`, not
   a column pair. Never share a field of another source — one upload would settle the other along with it
   (F-M500).

### 21.1a Both stores, or it is not integrated

Betreiber-Regel 12.12.2026: **jede neue Quelle legt sich in beide Ablagen**, gleich ob sie eine API hat oder
HTML liest. Zwei Häuser, zwei Inhalte, ein Maßstab:

- **Dateien → Datei-Cache** (`ArchiveDiskCache`): jeder geholte Körper liegt unter einem Schlüssel, der die
  DATEI nennt (`os-<file_id>`, `msub-<entry>`, `subsource-<entry>`, `subf2m-<slug>-<site>-<entry>`), nie unter
  einer geteilten Seite. Erst lesen, dann fragen; nach dem Holen ablegen.
- **Suchantworten → API-Cache** (`ApiSearchCache` + `Sources/CachedSearchEngine`): abgelegt wird die geparste
  Liste (`SubtitleHit`), nicht die Seite. Die Hülle um die Engine erledigt das für jede Quelle, die in
  `SourceRegistry` mit `CachedSearchEngine` umschlossen wird (F-M993).
- **Die Seite → nirgendwohin.** Menüs, Grafiken, Skripte und Sitzungsmarke sind Verpackung, nicht Antwort.
- **Zustand → nie.** Kontingent, Restabrufe und Rate-Grenzen werden bei jeder Frage frisch gelesen.

Eine Quelle, die keine der beiden Ablagen füllt, ist nicht integriert, sondern nur verdrahtet.

### 21.2 Make it visible to the run

6. **The switch file** `sources/<key>.json` carries the four names every source shares —
   `downloadEnabled`, `uploadEnabled`, `packsEnabled`, `reportEnabled`. Read them through
   `SourceSwitches.Flag(key, field)` and never invent a fifth name (F-M683/F-M691/F-M768). The legacy
   takeover into that file runs **once** and leaves a mark in `sources/`; after it the file is the only
   truth (F-M683).
7. **The direction switches** are derived in `SourceSwitches.DownloadOn`/`UploadOn` — own file first, then
   the legacy value, then the default. Do not re-derive them in the engine: the pipeline reads
   `Capabilities.DownloadEnabled`, which the switch wrapper already computed (F-M769).
8. **A capability's fallback is the SEAT, not a registry parameter.** `seasonPacks` is the **upload slot**
   (F-M654) and is always off for a download-only source; read as the fallback for `CanOfferSeasonPacks`,
   it switches every pack off while the card says "Packs on" (F-M933 i).
9. **The order** lives in `Api.Endpoints.SourceOrder` — `Sits`, `Lead`, `Sequence`, `Engines` — never in
   the pipeline. With no saved list the order is the seat order. Writing the settings page must not
   derive a value for an empty list: the old three-name pre-fill pushed every unnamed source to the end
   (measured: subf2m on place 6 while the run had it on 3, F-M933 j).
10. **The network** — every client runs through `ScribeApiClient.NewHttpClient` and therefore through
    `PacingHandler` inside and `TransientRetryHandler` outside. No client with its own `HttpClient` outside
    that chain: the API pause (`MinCallPauseSec`, default 0,5 s) and the response cache are missing at
    exactly that spot, and a new source inherits both by asking for that client (F-M547/F-M555/F-M812).
11. **The archive cache** is written as well as read. After a successful **multi-file** fetch the engine
    calls `Put(key, bytes)`; a single-file fetch never goes in, because it belongs to one episode and would
    be served to the next under the same key. Read side alone is silent waste: measured 09.12.2026 the
    Subf2m folder held no `Put` at all, so every episode of a pack downloaded the whole body again
    (F-M933 l).
12. **The banner list** — the site's own host belongs in `QaGates.SiteBannerHosts`, as an expression with
    an escaped dot, and the check matches the cleaned **and** the raw cue text. A banner that stands
    entirely in markup (measured: `<font color=#ff0000>[ wWw.F2M.Top ]</font>`, 4 of 329 files) is gone
    from the cleaned text, so a cleaned-only pattern is a dead entry (F-M934).

### 21.3 Make it honest and proven

13. **The language voice** — `SourceCapabilities.Language` with its own table, its own site spellings and
    its own ISO aliases; no table shared with another site (F-M538). What the site does not carry is a
    **deliberate skip** and counts for its stamp (F-M561). subf2m.co carries 59 site codes, and
    `Farsi/Persian` and `Cambodian/Khmer` only resolve when every non-letter splits the name (F-M933 e).
14. **Quota and strikes.** `CanQuota` decides whether a quota is read at all; a source without a key and
    without a limit answers "no" and is never asked again for one. The strike ladder is the same for every
    source (F-M927): only a **transient** fault costs a strike, strikes 1 and 2 keep the place. A 429 is
    retried three times inside the API pace before it counts — first at 5×, then at 25×, then at 125× the pause (F-M1201). The
    fourth 429 takes the source out for the rest of the run and arms an hour fire (hour after next
    plus 5–35 minutes, F-M898) — one rule for every source since F-M1197; the split by `CanQuota`
    (F-M1130) and the forced pause (F-M890) have fallen. "Nothing found" is
    `NoSearchBase` and costs nothing — measured on a source without a quota, which therefore can never
    leave a run "for good".
15. **The GUI card comes from the engine's `Fields`** (`SourceFieldSchema`), rendered by
    `SourceSettingsView`; the operator sentence for an inert switch comes from
    `PluginConfiguration.MissingProviderReason` (F-M478). No per-source page code, no second wording.
16. **The counters.** The audited wrapper gives every engine a request counter, a page counter and a line
    per job (F-M684) — nothing to write per engine, and no excuse to be silent either. Silence is what
    makes the diagnosis take a day.
17. **The papers.** One paper `docs/<SOURCE>.md` for the site itself, the description in `README.md`,
    `build.yaml`, `Plugin.cs` and `manifest.json` in the same words (max 320 characters, closing with the
    AI disclosure), and the requirement in §22 with its own F-M tag.
18. **Prove it, twice.** Cases in the suite that belongs to the shape (`scripts/tests/sources`,
    `scripts/tests/subf2m`, …) with their number in `counts.json` and `docs/TESTS.md`; the requirement of
    this chapter counts in `spec-doc`. Then **live**, because a unit test asserted `Engine.Seat` and stayed
    green while the running plugin answered otherwise (F-M933 i). `GET Plugins/SubdlSync/Status` shows the
    light of the new source, `GET Plugins/SubdlSync/Sources` its `Capabilities`, `Fields` and `Counters` —
    and after the first real run **`Counters.Requests` must be greater than zero**: zero means "never
    asked", not "nothing found".

### 21.4 What goes wrong (measured)

- **The source that is never asked:** complete engine, green light, all switches on — and 0 requests.
  Nothing in the build says so; the witness is the counter block in `GET Plugins/SubdlSync/Sources`
  (F-M933 k).
- **The cache that is only read:** every episode of a season pack downloads the whole body again
  (F-M933 l).
- **The capability that follows the wrong field:** card says "Packs on", self-report says "no packs"
  (F-M933 i).
- **The order that follows an old default:** the new source lands on the last place while run and cards
  say otherwise (F-M933 j).
- **The banner that stands in markup:** the cleaner removes the host along with the markup, and the entry
  in the list never fires (F-M934).
- **Silent language exclusion:** without a row in the plugin database the track stays open for the site —
  174 cases on one day (F-M561).
- **Language mapping shared:** one common table for two sites uploads languages that one of the two does
  not carry ("Bevor wir falsche Sprachen hochladen, laden wir nix hoch").
- **Response cache per call site:** helps at 9 of 13 places and falls flat on the tenth (F-M555).
- **Two truths about "done":** the enqueuer and the head of the run must call **the same** function
  (F-M563), otherwise the file returns forever (chapter 3.4).
- **Order in the pipeline:** whoever hard-codes the asking order there bypasses the setting and the dry
  run (F-M496/F-M504).

### 21.5 What stays off limits

- **Assembly name and data folder** (`Jellyfin.Plugin.SubdlSync`) — the plugin database and the configuration hang on that.
- **Stored configuration keys** (`SubdlUploadEnabled`, `SubdlDownloadEnabled`, `SubdlFirst`,
  `SubdlLogin`), **API routes** (`Plugins/SubdlSync|SubdlReset|SubdlQuota`) and **DB column names**
  of existing sources (`SubdlId`, `Origin`, `OriginId`). A renaming sweep over them sets switches to
  default, sends buttons into the void or breaks the cycle with `SQLite Error 1: 'no such column: e.ScribeId'`
  (F-M553).
- **The four switch names** of the source files — they are the operator's contract with his own settings.
- **The product name in the log and in the GUI** — that is "Sub Scribe"; the project name is history.

