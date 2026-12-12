## 12. Migration — how the ascent runs

**The version stands in one row.** `meta` with the identifier `db` carries `SchemaVersion`; this build
writes **24**. Every start compares that marker with what the build understands, and there are exactly
four cases:

- **no marker** (a file that did not exist) → the plugin initialises the file at the current version
  and writes one Normal line that says so;
- **marker older than this build** → the ascent runs, then raises the marker; the build **ignores
  records of another schema version rather than rewriting them**;
- **marker newer than this build** → **the plugin disables writing for the whole session**, with an
  error that says so and asks the operator to update. An older build never damages a newer file;
- **marker unreadable** → the check logs a warning and lets the plugin start. A broken compatibility
  check must not keep the plugin from running.

**The ascent itself** (F-M668, F-M670):

1. **The ascent takes a timestamped copy of the file first** — that copy is the only place material
   survives that cannot be placed (see below).
2. **Everything is read before the transaction**, and the write happens inside **one** transaction:
   there is no half-migrated state to resume from.
3. **The condition is the stock, not the marker.** As long as any legacy wide mark column, the old
   `source_marks` table or a legacy `SubdlId` column stands anywhere, there is something to take over.
   When all of them are gone the run does nothing — it is idempotent, so the next start repeats an
   aborted ascent instead of remembering it as finished.
4. **The ascent only narrows.** Wide columns become rows of the matrix; nothing is invented, and no
   value is guessed into a row.
5. **Rows without an anchor**, meaning no media hash and no owner row, cannot be placed in the current
   model. They live on **in the backup only**, and the ascent says so openly rather than patching them
   into a row (F-M670).

**A new build creates the tables it adds** on a file that predates them, once, on its first start
(the caches are the example) — a missing table is not an ascent, it is a creation.

## 13. A file from another version, and the empty case

- **Downgrade.** A file written by a newer build is read-only for this session. The log carries an
  error naming both numbers; the build writes no row and touches no table.
- **A build without a takeover path creates an empty plugin database** and reads the predecessor
  neither whole nor in part (F-M639). That is a deliberate trade: an empty database is honest, a
  half-read one is not.
- **Backups** carry their timestamp in the name and live in the files area; a migration never deletes
  the copy it took.

## The file itself

The database is one SQLite file named `sub-scribe.sqlite`, opened through the host's own provider with a 30-second
command timeout. An older build wrote `subdl-scribe.sqlite`, which is why a file of either name may be found. It
runs in WAL mode, so the committed state lies in the main file and in its write-ahead log together: a file-level
copy is taken only after a checkpoint, otherwise the copy misses the last commits.

Compaction is one statement. `VACUUM` rewrites the file and shrinks it, `ANALYZE` fills `sqlite_stat1` — the row
count and the rows-per-key of every index — and that is what the query planner reads. `VACUUM` cannot run inside a
transaction, so compaction runs outside one and reports the size before and after, which collections were
rebuilt, and whether the file really became smaller. A file that was rewritten without shrinking is reported as
exactly that, not as compacted.

Every migration takes a timestamped copy first and never deletes it, so two migrations in one day leave two
files. The names carry the time; the copies live in the plugin folder beside the database.

**A change to the form of a stored key needs a migration in the same release.** The language form moved from two
letters to three, and the season verdicts were carried over while the uploaded pairs were not — every full run
since then re-sends pairs it had already uploaded, because those keys cannot be found under the new form. A key
is not an internal detail: it is the address at which a decision was filed.

## 15. The checks

The suites that hold this shape: `storex` (the tables and their keys), `statefile` (the file and its
takeover), `coverage` (what a reader may conclude from the rows), `matrix` (`source_matrix`) and
`hipool`. The normative rules are `F-M194`…`F-M207`, `F-M282`…`F-M285` and `F-M639`…`F-M680` in
`SPECIFICATION.md` §14.
