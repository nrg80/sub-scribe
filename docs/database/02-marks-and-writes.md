## 8. Verdicts, refusals and evidence

- A **verdict** about a pair is a fact of the row that carries the subtitle: `Status`, `Reason`,
  `StatusAt` on `track` or `sidecar`.
- The plugin remembers a **refusal** by a source so that the same content is not offered twice: the
  fingerprint of what was refused decides whether a changed content may try again (`upload`, the
  refusal triple, `pack_seasons`, `source_refusals`).
- A **lock** closes a title after repeated failure (`title_failures`); it is the only row whose
  `Closed` flag makes the pipeline stop asking — and the only one that stops asking only for a while, because the pause is read from its write date (F-M771).
- **Evidence beats a refusal and a refusal beats evidence**: a success clears the refusal, a refusal
  clears the success — the two live in the same row and exclude each other.

## 9. The mark matrix

`source_matrix` is the one place the marks of all sources stand side by side (F-M667, F-M668). One row
per media, source, kind and language — no per-source table, no per-source column. Its `Fingerprint`
and the refusal triple give the matrix the same memory the `upload` table has for a single submission,
and the build adopts the matrix once at the first start (F-M667).

## 10. Caches

`tmdb_answers` and `aired_seasons` are answers we already paid for: the title question and the aired
count of a season. They are caches in the strict sense — deletable without losing a decision — and
they exist so a run does not ask the same question twice.

## 11. Who writes what

The pipeline writes; an engine never does (see `CONTRACTS.md` §7 for the boundary and the full list).
The short form: the seeder writes `file` and `sidecar` observations, a download writes `track`,
sidecar and `reference`, an upload writes `upload` and `source_matrix`, the database refresh
reconciles and removes, and the reporting keeps the counters in their single status row (F-M207).

## 14. What the plugin database never holds

- **No credentials.** A source's access data lives in its own settings file, never in a row.
- **No media, no subtitle bytes.** Only their hashes, their names and their places.
- **No library inventory.** The Jellyfin item identifier is a pointer, not a copy of the library.
- **No statistics of a dry run.** A dry run creates nothing and decides nothing (F-M247).

