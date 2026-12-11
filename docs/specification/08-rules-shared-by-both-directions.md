## 8. Rules Shared by Both Directions

**F-M5:** **One ffmpeg call per file, however many subtitle streams it carries.** All text subtitle streams are extracted in a SINGLE invocation into a temp folder: repeated `-map 0:s:N -c:s srt -f srt <out>` output pairs on one input.
**The index rule:** stream positions are SUBTITLE-relative (`0:s:N`), never pack indices. Mixing the two numbering schemes lands on video or audio and fails with exit 8 or a no-stream error.
**No optional mapping — `0:s:N` without `?`.** On an index that does not exist a trailing `?` makes ffmpeg write the FIRST subtitle stream into that slot, exit 0 and report nothing. An unknown index must fail the call; the caller reads that as a whole-pass failure and retries the empty streams one at a time.
**The fallback rule:** ffmpeg's exit code decides what an empty result means. Exit 0 → the stream carries no text; that is a verdict and must NOT be retried. Non-zero → the pass failed as a whole, and each empty stream is retried once with the per-stream call.

**F-M261 [D]:** **An untagged or `und` subtitle track is resolved, and the found language is written back into the pack. Switchable, default off — it governs both the resolution and the write.**

A text track whose tag is absent, empty, `und` or `undefined` is not a fact about its language: the gate extracts it, detects offline, records an observation and — when enabled — writes the tag into the pack. It belongs to the SEEDER, before the queue decision.

**Sequence:** untagged text tracks from the stream list → one ffmpeg pass for all (F-M5) → offline detect with the 2 KB floor (F-M74) → write the codes → move the registry state to the new hash → record the tracks.

**Registry move:** the rewrite changes the file's IDENTITY, so the identity shift rewrites the state. **Position rule:** position is `0:s:N` over TEXT-eligible subtitle streams only (not external, not forced, not bitmap); bitmap and forced tracks occupy and keep a position, external streams are skipped. **The write is a stream copy (`-c copy`)**, read back and verified, and counts as PRESENT for the same run's coverage check.

**F-M66 [D]:** **Id resolution has NO give-up — an item without a resolvable id is retried by the next run.** Concept decision: the id-resolution retries are deleted. The counter and the limit appear in neither configuration, page, both pipelines nor the refresh; `0`-means-never-give-up was the only surviving meaning, so the rule is now unconditional.  An id-less item is skipped for the run and re-enters the ladder next time, which costs one TMDb attempt per run at worst.

**F-M59:** **LIFO queue order:** both pipelines process items by the creation stamp descending — newest first. The id-order partition keeps id-resolvable items before the id-less backlog.

**F-M60:** **Removed — there is no file-error retry before the final skip.** The counter per item, the setting the retry limit), its page field and both pipelines' give-up branches are removed, and the tracker type is deleted. **The gone-file case has one owner now and it is the Database Refresh (phase 1b, F-M274):** it sweeps media rows by PATH behind the same root fail-safe as its neighbours, so it also reaches rows whose item is fine. A second, slower owner that only fired after three failed runs was what the order removes.

