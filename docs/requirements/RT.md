# RT — Run-Time

The run-time rules govern how the seeder builds the in-memory queue and how scheduled, manual and arrival-triggered passes start.

## RT-01 — Scheduled library scan

A scheduled task scans the configured libraries at a configurable interval.

**Why** — The scheduled pass is the non-arrival trigger for the full-coverage pipeline.

**Details**
- The task is a trigger only and starts a dispatch cycle.
- The interval is configurable.

## RT-02 — Arrival runs vs. full-coverage passes

The item-added event subscription in the event dispatcher starts an on-arrival run that works only the arrivals, and a full-coverage pass runs on the schedule or the manual button.

**Why** — Separate triggers keep arrivals processed quickly without mixing them with the scheduled full scan.

**Details**
- Each arrival starts a non-resetting debounce timer with a default of three minutes.
- On fire the dispatcher runs one cycle: seed → download → upload.
- Events that arrive during an active cycle collect in the pending ids.
- A follow-up reseed runs at cycle end only if the pending list is non-empty.
- Arrivals still pending when the cycle ends start one further full cycle after a 90-second delay.

## RT-03 — Library selection resolves to paths

The seeder processes only the libraries selected in the configuration, resolving the selection to paths so nested libraries keep working and accepting an item when its path lies under a selected root on a directory boundary.

**Why** — Path-based resolution keeps library selection correct even when libraries are nested or renamed.

**Details**
- An item is accepted when its path lies under a selected root on a directory boundary; a selected path prefix must not partially match, and the comparison follows the filesystem's case semantics.
- The resolved collection-folder name may also be selected.
- The containment check marks libraries that contain or are contained by a selected path.
- The gate applies at the seeder's hard gate and its event-path gate, the collection step in both pipelines, the dispatcher's event-library resolution, and the status controller's directory check.
- Selected names are resolved per call site and are not cached across a run.

## RT-04 — No library selection blocks the run

The seeder does not start without a chosen library, and this check sits before the run lock, the change-stamp pass and every database access.

**Why** — Skipping the run when no library is selected avoids wasted work and protects the database.

**Details**
- The same condition stands in the scan itself.

## RT-05 — Queue-driven pipelines

Both pipelines run only over the items the seeder placed in the in-memory queue.

**Why** — Queue-driven operation keeps the pipelines deterministic and bounded to the seeder's output.

**Details**
- Runs are atomic per direction and serialized by a global run lock.

## RT-06 — Symmetric per-direction arrival switches

The configuration exposes a symmetric per-direction arrival switch, with separate Upload subtitles on arrival and Download subtitles on arrival checkboxes on their own tabs.

**Why** — Independent per-direction arrival switches let the operator control upload and download triggers separately.

**Details**
- The Upload subtitles on arrival checkbox is on the upload tab; the Download subtitles on arrival checkbox is on the download tab.
- Both directions share the same diced anchors and jitter.
- The scheduled rhythm is not per direction: a single refetch dropdown governs both directions.
- The Manual setting suppresses scheduled pipeline fires for both directions.

## RT-07 — Arrivals ignore quota before starting

An arrival starts as soon as the lock is free, without a prior check of the quota state.

**Why** — Arrivals must not be delayed by quota occupancy in unrelated sources.

**Details**
- The arrival path reads no quota and no pending restart before starting.
- A source without quota drops out during the run while the remaining sources continue.
- The wait logic for quota sits only in the download and upload tasks and never reaches the arrival path.

## RT-08 — Loose .srt files are normalised

The seeder's scan observes loose .srt files and renames an unlabelled one to the shape the plugin writes, `<base>.<lang>[.sdh].srt`.

**Why** — Unlabelled loose subtitles are normalised to the plugin's naming convention so the rest of the pipeline can track them.

**Details**
- Detection reads the file's own text; no ffmpeg pass is used.
- A file whose name already carries a language token is never renamed.
- If Allocate missing language codes is off, the text is below the 2 KB floor, or no language is found, the file is left exactly as it is.
- Only a detection that names a language triggers a rename.
- A taken combination takes the next free slot (`<base>.<lang>.01.srt`, then `.02.srt`, `.03.srt`, …); the slot is per combination and never overwrites an existing file.
- A rename moves the stored row's location with it; the content hash, which is the row key, stays unchanged, so the row keeps its verdict.
- A refused rename is not a failed observation: a file that cannot be renamed is recorded under its current name.

## RT-09 — Dry run suppresses media rewrites

A dry run suppresses the media container rewrite in both directions, and the seeder is the only caller of the language gate.

**Why** — Dry-run mode previews the outcome without altering media files.

## RT-10 — Hash table is read once per scan

The scan reads the hash table once per run rather than per title and reports its allocated bytes.

**Why** — Reusing the hash table across the scan removes redundant I/O and memory churn.

**Details**
- The scan keeps one ContentHashRegistry access per scan and passes it to each title.
- At the end the scan writes a detail line with total MB, item count, and MB per item.

## RT-11 — Queue item as complete work order

The seeder builds each queue item as a complete work order that names the languages and hearing-impaired variant to process. The download and upload pipelines execute that order and do not reconsider those decisions. Missing media files are refused before the item enters the queue.

**Why** — Separating decisions from execution keeps the pipelines deterministic and bounded.
