# Library id correction — how Jellyfin's ids are tested against TMDb

A Jellyfin library item often arrives with provider identifiers already attached, but Jellyfin does
not verify them against a single source of truth. The library id correction worker tests every item's
IMDb and TMDb ids against TMDb by the title and year the file name states, and writes the corrected
pair back into the library before the upload or download pipelines of the same cycle see the item.
The rule that governs it is TM-27.

## What the worker does

For each candidate the worker asks TMDb: does the title at this year resolve to a film or series,
and if so, which IMDb and TMDb ids does TMDb carry? The question uses the strict title-plus-year
path (`TmdbImdbResolver.VerifyIdsAgainstTmdbAsync`), so a miss is a miss and a fallback to the most
popular hit never counts as confirmation. The answer is compared with the ids Jellyfin currently
holds; when they differ, TMDb's pair wins.

The worker only ever writes the `Imdb` and `Tmdb` keys of the item's `ProviderIds` dictionary. It
uses `ILibraryManager.UpdateItemAsync(item, null, ItemUpdateType.MetadataEdit)` and deliberately does
not trigger a `RefreshMetadata` cycle. That keeps the correction lightweight: the ids are updated in
place and the pipelines of the current cycle read the new values, but no broader metadata refresh is
started.

If TMDb has no exact match for the title and year, the item is left untouched. If TMDb's hit carries
no IMDb id, the old IMDb id is removed, because the pair must stay a pair: a series id of one title
must not stand next to the IMDb id of another.

## Where the candidates come from

The seeder already walks every selected library once per cycle, so the worker reuses that walk
instead of enumerating the library a second time. During the seeder pass `LibraryIdsWorker.FromItem`
builds a candidate for each movie and episode that has a title, a year and at least one of IMDb or
TMDb already set.

- A full scan produces candidates for the whole selection.
- An arrival run produces candidates only for the changed items the collector gathered.
- Episodes are not tested individually: their series is the candidate, because the ids live on the
  series and the title and year of the series decide the identity.
- A candidate whose file name gives a year keeps that year; otherwise the item's production year is
  used. The title likewise prefers the parsed file name over the display name, exactly as TM-05
  requires for id tests.

An item without a readable title or year cannot be tested strictly, so it is skipped. An item without
any existing id is also skipped: the worker corrects ids, it does not invent them.

## When it runs

The seeder is the trigger. After its scan finishes and before it merges the fresh snapshot into the
persisted queues, the dispatcher starts the library id worker when `CorrectLibraryIdsEnabled` is on
(`ScribeEventDispatcher.SeedAsync`). The worker has its own row in the worker registry, keyed by
`WorkerRunRegistry.LibraryIdsWorkerKey` and displayed as `IDs`, with the same three outcome words as
the other workers: `run`, `ok`, `failed`.

The detail line after a run is either `{n} id(s) corrected of {m} tested` or `nothing to test`. A
failure of the worker as a whole marks the row `failed`, but a per-item error is counted and skipped:
the cycle continues and the queues are merged afterwards regardless.

## When it is off, and what the seeder does

The switch is **Essential → Library IDs → Correct IMDb / TMDb ids from TMDb**, and it defaults to
off. When the switch is off the worker row notes that it is off, and the seeder does not start the
worker at all.

The seeder's own "off" note is separate: the seeder is off only when both download and upload are
disabled **and** the library id worker is off too. The seeder still has to walk the libraries to feed
the id worker even when both directions are disabled, so the three conditions together decide whether
the seeder has anything to do.

## Limits and costs

The worker pays only for the TMDb calls it actually makes. Those calls travel through the same HTTP
chain the rest of the plugin uses: `PacingHandler`, `TransientRetryHandler`, `ApiSearchCacheHandler`
and the shared `HttpClient` built in `PluginServiceRegistrator`. The shelf below the chain
(`TmdbAnswerStore`, the persistent `tmdb_answers` table) means a question already asked costs no
new request and does not consume the per-host pause. A cache miss counts one pause to the host,
exactly as TM-21 says.

There is no separate budget, no audit log and no undo. One verbose log line is written per
correction:

```
[Sub Scribe] id corrected {File}: imdb {A} -> {B}, tmdb {C} -> {D}
```

Per-item errors are logged at detail level, counted as skipped, and the worker moves on. There is no
switch to run only some cycles: when the feature is enabled, the seeder triggers it after every scan
it performs.

The number of real corrections is also counted as its own statistics row, `Jellyfin ids corrected`.
It is the `IdsCorrected` counter on the status page. It is cumulative, reset together with the other
statistics, and counts only the items that were actually written back to Jellyfin. The number of
tested items is shown in the worker line, not in the counter. The dispatcher books the count through
the same journal the other counters use, so a repeated report of the same cycle does not double it
(CF-16, TM-27).

## Where the rule lives

The requirement is TM-27. The worker itself is
`Jellyfin.Plugin.SubScribe.ScheduledTasks.LibraryIdsWorker`. The seeder collects the candidates in
`Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSeeder`, and the dispatcher starts the worker in
`Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeEventDispatcher`. The worker registry,
`Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry`, owns the `IDs` row; the off-state logic lives
in `Jellyfin.Plugin.SubScribe.Registry.WorkerOffState`. The TMDb question is answered by
`Jellyfin.Plugin.SubScribe.Api.TmdbImdbResolver`, and the shared HTTP chain is assembled in
`Jellyfin.Plugin.SubScribe.PluginServiceRegistrator`.
