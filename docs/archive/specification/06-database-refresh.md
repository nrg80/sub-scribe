## 6. Database Refresh

**F-M583 [U]:** **Verdicts without evidence are discarded — the refresh resets them and the next run normalises, with one exception.** Concept decision: `duplicate-content` without known origin is reset once in the store and normalised again afterwards. A `duplicate-content` only stands if some source demonstrably holds the text (upload mark or upload time) **or** the origin is known (downloaded, may not upload anywhere — F-M487). If both are missing, the verdict was a claim; it arose from queue and language checks (F-M581) or from evidence that could not be found again. `ClearVerdictsWithoutEvidence` deletes such rows (embedded and loose subtitle) — deleted means „unknown", and the next run judges anew. **Exception (F-M1225): `duplicate-self-echo` is no longer removed, because it is itself the evidence that the same (language, variant) pair is already uploaded at a source. The run turns it into a closed position by copying the holding source's receipt; only if no source holds the pair would the row lack evidence, and then it is removed like `duplicate-content`.** Idempotent: a run without such rows reports 0. The refresh reports the number in its summary **and in the worker line's sum** (the number was missing there once, which is why „removed 532 dead state" stood next to 968 verdicts in the log). Checked by T293 and T783.

**F-M94:** **Database refresh as scheduler task:** a dedicated task reconciles the stored state with reality — it removes tracker state for Jellyfin items that are gone and verifies the file side of stored verdicts (F-M234). The task, its dashboard name and its log prefix read "database refresh" (`[SubDL-Refresh]`). It uses the global run lock and operates on the shared database.

**F-M274:** **The refresh runs its steps in one fixed order, in a single run, under the global run lock, and reports what it changed.**

**0 — probe:** resolve the full item id set; an unqueryable or empty library skips the run. **1 — dead rows:** rows whose Jellyfin item is gone are removed and counted. **1b — gone files (F-M60 removal,):** media rows whose FILE is gone while the item survives are removed with their subtitles, by PATH. **2 — guid-keyed trackers:** the search and QA-fail trackers lose gone-item rows. **3 — OSHash cache paths:** cached paths under a non-listable root are dropped. **4 — vanished subtitle files:** the loose subtitle verdicts of F-M234 and the open required FILES of F-M283 (reported, never repaired). **4b — embedded rows:** F-M258. **5 — compaction:** the fold and rebuild of F-M214.

Steps 1b, 3, 4 share one fail-safe: every stored media root must exist and list cleanly, else the step is skipped, never judged ("unknown ≠ deleted"). The run's line reports removed rows per area and forgotten state; a no-change run reports the database matches reality; a lock-less run is `deferred`, never failed.

**F-M234:** **The state prune is a database refresh: it verifies the FILE side of a stored verdict, not only whether the item still exists.**

A subtitle file deleted while its item stays leaves a verdict ("uploaded"/"rejected"/"downloaded") and a download mark both permanently wrong, the item reported complete forever. A mark is stale only when the language has lost its evidence EVERYWHERE the configuration counts it: no loose subtitle file AND no embedded track, or a track settled as unavailable. The refresh reads "settled as unavailable" from the whole stored set, through the same reader the download pipeline uses.

Fail-safe: every stored-path root must exist and list cleanly, else the file side is skipped; rows without a stored path are never judged ("unknown ≠ deleted": a missed refresh costs nothing, a false one destroys valid verdicts). A missing probe is not a deletion: when the embedded half cannot be read, the check falls back to the files alone.

Subset rule: a stored language set that COVERS the configured one counts as complete, so removing a language does not invalidate every mark; adding one still does.

**F-M258 [D]:** **The database refresh checks the embedded side too, not only the loose subtitle side.**

For every media row whose Jellyfin item still exists and which has stored embedded rows, the refresh reads the item's current streams and forgets every stored row that disagrees — on the key (position) and on the recorded facts (language, hearing-impaired). A row whose position is gone, or whose language/HI no longer matches the stream at that position, is dropped.

The check is structural for observations only: a row carrying a verdict (`uploaded`/`rejected`) or a detection attempt is kept unconditionally; only a plain observation is dropped on a disagreement. The comparison is against positions, not the tracks whose language resolved: a position that exists but answered nothing keeps its row; only a position that exists and answers differently is a disagreement.

Fail-safe, as the rest of the refresh ("unknown ≠ deleted"): an unresolvable item, an unreadable stream list and an EMPTY stream list are skipped, not judged; only a NON-empty list that disagrees is evidence. The check runs only for files that HAVE stored rows.

**F-M214:** **A database refresh compacts the database in the same run.** The prune is followed, in the same run and while it holds the global run lock, by the compaction: fold the journal in (the journal fold), then rebuild the file (the rebuild) to release the free pages.

**Compaction is measured as the whole footprint** — data file plus journal, before and after.

**It must never fail the task:** an exception is logged as a warning and swallowed. It is housekeeping, and the refresh's own work has already succeeded.

**F-M237:** **A rebuild that cannot release the pages is replaced by a rebuild from the file's own rows.**

Rule: when the library's own the rebuild fails, rows are read out, written into a fresh file, counted against the original, and only a matching count is swapped in. Rows are never traded for a smaller file.

The swap is a rename, not a copy: a running Jellyfin holds the file open, and a copy over it is refused with "being used by another process".

The previous file survives as exactly one timestamped backup, reachable through the database restore function. Nothing is deleted until the row count is proven equal.

The rebuild's side files are addressed by their STEM (`subdl-scribe-log.db`, `subdl-scribe-temp.db`), never by appending to the full name, which matches nothing on disk.

**F-M236:** **A failed compaction must not leave the shared database dead.**

The compaction is verified, not trusted: after a failed rebuild the database is probed with a real query (the compatibility row), and only a failing probe replaces the engine.

The repair preserves the data: the failed swap leaves the original file on disk, so rows survive.

**F-M342 [D]:** **A database refresh refreshes the query statistics in the same pass as the compaction.** After the rebuild the run executes `ANALYZE`, which fills `sqlite_stat1` — the row count and the rows-per-key average of every index — because that is what the query planner reads to pick an index; without it the plan is a guess. Auf diesem Schema: `embeds WHERE MediaHash = ? AND Status = ?` searched one index before the statistics existed and another after, and MediaHash is the selective one (13 rows per key against 29).

The cost is one database page.

The statistics run as their OWN guarded step. A failure is logged as a warning and does **not** turn a shrunken file into a failed compaction — the file WAS rebuilt at that point, and the failure wording belongs to the rebuild alone.

The rewrite is folded in before the footprint is measured (the journal fold), so the reported "after" describes the settled file instead of a journal holding the rebuilt database. See F-M214.

**F-M404 [P]:** **The database refresh also cleans up the pack side: a `packs` row whose pack identifier no longer stands on any subtitle row is removed and counted in the refresh sum.** Such a row would have no carrier left — the media were rehashed, the files cleared away or the pack replaced —, but still claimed „this season is packed" and thereby shut it down for good.3.

**F-M964 [U]:** **Ein Download-Lauf räumt seine drei Ablagen einmal, bevor er den Platz freigibt.** Betreiber-Anweisung 11.12.2026: „Auch download runs speichern packs im cache und audio signaturen.. Da sollte dann auch aufgeräumt werden, einmal pro run" und „Plus cleanup im db refresh". Bis dahin räumte das Archiv nur nach Upload-Läufen (`UploadPipeline`) und die Klang-Signaturen nur beim Schreiben; ein reiner Download-Lauf konnte beide wachsen lassen, bis die wöchentliche Runde kam. Es gilt: **(a)** Im `finally` des Laufs, also auch nach einem Abbruch, laufen `ArchiveDiskCache.Trim`, `AudioFitCache.PruneFile` und `ApiSearchCache.Trim`. **(b)** Eine Zeile nennt die drei Zahlen, aber nur wenn etwas entfernt wurde. **(c)** Ein Fehler beim Räumen beendet den Lauf nicht, er wird als Warnung gemeldet. **(d)** Der Datenbank-Refresh räumt dieselben drei Ablagen weiterhin und faltet zusätzlich die Antworten. Gemessen in T587.

