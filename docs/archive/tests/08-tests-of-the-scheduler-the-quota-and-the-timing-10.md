## 8. Tests of the scheduler, the quota and the timing (§10)

**T11:** An HTTP 429 answers with backoff or waits for the reset (F-M54)

**T12:** A 403 stops the run immediately (F-M54)

**T21:** The transfer pause is spread ±30 %, the bare-call pause is constant (F-M26/F-M26a)

**T22:** A deferral lands exactly the job interval (default 15 min, 5–120 min) after the STOP moment (no roll-over anchor, no added jitter). It carries the direction's own stored cause rather than a generic "rate limit", and the unchanged items stay `Queued` with the worker row reading `deferred` (F-M26b/F-M288)

**T23:** An overlapping trigger reschedules instead of widening the running cycle (F-M204)

**T52:** A 429 is classified by its variant, not by its status code (F-M238)

**T53:** The quota counters decide exhaustion, and an unreadable quota stops (F-M238)

**T55:** Every day-long 429 stop schedules a fire (F-M238)

**T66:** The scheduler's due-state survives a restart (F-M248)

**T67:** A missed anchor slot is caught up on the next tick (F-M248)

**T100:** A deferred direction shows its own stored cause under the Workers list, never a generic "rate limit". That line sits below the quota box rather than inside it, and the bars keep their 75 %/95 % colours at every fill level. The line disappears once the scheduler holds no fire for that direction (F-M288)

**T101:** No code path counts API calls against a local limit. The limiter exposes no bucket, no counter and no refusing call. A run that makes 4000 calls in a minute is never stopped by the plugin; only a real HTTP 429 stops it (F-M20)

**T157:** A GUI stop cancels the pending fire of the direction it names (F-M351).

**T250:** The source badge does not break Jellyfin's check-mark chain (F-M527), in `gui-structure`: `</span> <span class="src-badge` occurs in the page **0×**, each of the four badge-carrying switch controls contains `SubDL only</span></span>` (thus in the text span), and F-M338 compares the visible sentence. **7 checks** in `gui-structure` (331 → 338).

**T303:** The tempo is adjustable 50–500, default 450, and the note names SubDL's 500/h (F-M593). One field for upload and download: the label in the form, `max="500"` on the field, the check on save including the fallback and the description WITHOUT the SubDL note and the default in the configuration model. **4 checks** in `endpoints` (284 → 288).

**T304:** The tempo is a slot before the transfer (F-M594): the limiter holds the static anchor and offers `WaitForTransferSlotAsync`/`MarkTransferDone`, and only the difference to the target is waited. The upload occupies the slot before dispatch and sets the mark only after an acceptance; the download occupies it before the fetch and sets it only on bytes. **4 checks** in `endpoints` (288 → 292).

**T375:** The last source badges are gone, their settings stand in the source (F-M711), in `gui-structure`. **4 checks**: no `SubDL only` and no badge shape in the page any more, the three boxes including IDs deleted, and the three fields declared in `SubdlEngine.Declared`. Two checks from F-M338 (sentence equality of the daily-limit boxes) and F-M527 (badge in the label) drop out with the boxes; the GUI gate therefore counts 8 checks fewer (383 → 375).

**T768:** A thrown network failure counts as a strike like a returned Transient fault. Caller cancellation and non-transient exceptions are rethrown and not counted (F-M1212). **5 checks** in `endpoints`: three thrown `HttpRequestException` searches set `StrikeGuardEngine.SetAside` on the third and return a Transient fault. A thrown `OperationCanceledException` with a cancelled caller token is rethrown and does not count. `StrikeGuardEngine.FetchAsync` converts a thrown transient exception to a Transient fault. A non-transient exception propagates unchanged.

**T769:** At most the configured number of daily and hourly recovery fires runs between two regular runs of a direction (F-M1213). **10 checks** in `endpoints`: the four caps exist with default 6 and are clamped to 0..30. Both cap branches drop the due fire and name it in the log. The counters stand at the firing site. The dispatcher decides reset from `reason` and `onlySources` in `TriggerCycle` and resets in `RunDirectionAsync` and `NoteSilentDirectionRun`; the coordinator's refetch anchor no longer resets. `TriggerCycle` itself does not call `ResetFireCountsForDirection`. The counters travel in `recovery-fires.json`. The worker answer carries `FireCounts`. The page shows the four fields, saves them and draws the worker line. Three more checks in `stopfire` drive the real coordinator: `FireWithinCap` allows below the cap and refuses at it, a fresh coordinator counts zero, and a reset writes the counters into the file.

**T770:** An arrival run does not reset the recovery-fire counters (F-M1213 (d)). **1 check** in `endpoints`: `TriggerCycle` only sets `_runResetsCounters` for `manual-download`/`manual-upload` and for `scheduled-download`/`scheduled-upload` with empty `onlySources`; `arrival-followup` is not a resetting reason.

**T771:** A scheduled recovery-fire run does not reset the recovery-fire counters (F-M1213 (d)). **1 check** in `endpoints`: the scheduled branch of the `_runResetsCounters` assignment requires `(onlySources?.Count ?? 0) == 0`, so a scheduled run with a non-empty F-M897 scope does not reset.

**T774:** The worker line counts only pending recovery fires by direction and pot (`FirePending`, `TryDirectionFires`). The fired counters and caps from F-M1213 stay in the endpoint but are no longer shown. The line also shows any pending on-arrival fire per direction (`FireArrival`, from the dispatcher debounce). Everything the line computes is also logged at debug level (F-M1216). F-M1216-Nachtrag 2 adds the unified `FireNext` list with ISO-8601 UTC stamps. Each item carries `Direction` (`download`/`upload`/`both`), `Kind` (`day`/`hour`/`arrival`/`refetch`) and `At`. The refetch anchor comes from `GetNextRefetchFire`; empty directions are hidden on the page; when `FireNext` is present, the arrival fire is included in the list instead of being shown again. F-M1216-Nachtrag 3 adds `database`, `oshash` and `postprocess` items to `FireNext`. `database` and `oshash` come from `GetNextDatabaseRefreshFire` and `GetNextOshashRefreshFire`; `postprocess` only appears when upload is on and an armed postprocessing moment exists. `kindText` maps them to `database refresh`, `oshash refresh` and `postprocessing`. **16 checks** in `endpoints`. The `FirePending` mapping uses the two `TryDirectionFires` calls and the four `!= default ? 1 : 0` mappings. The dispatcher sets and clears `_arrivalDueUtc`. `GetArrivalFire` checks `_timerArmed` and the future due time. The controller adds `FireArrival = new` with `GetArrivalFire()`. The page reads `d.FireArrival` and writes `Arrival fire pending: `. The `_logger.LogDebug` line carries `(F-M1216).` `FireCounts = new` remains in the controller response. `GetNextRefetchFire()` exists, returns null for `OnArrival`/`Manual`, scans today through +35 days, and returns UTC. The controller adds `FireNext = ` using `GetNextRefetchFire()`. The page reads `d.FireNext`, writes `Next attempt: `, maps `day`/`hour` to `daily`/`hourly`, groups by direction (`download`, `upload`, then `both`), sorts by time, and only emits a direction group when it has entries. `GetNextDatabaseRefreshFire()` exists and checks `PruneMode`. It respects `_pruneDeferredUntil` and scans weekly slots with the correct cadence. `GetNextOshashRefreshFire()` exists, uses `RandomOshashTime`, and respects `_oshashDeferredUntil`. The controller adds the three items with `Direction = "both"`. It calls `MainSearchUploadOn` for `postprocess`.

**T775:** A quota-stopped run is reported as `deferred` only when a recovery fire for that direction is actually pending; otherwise it ends `ok` with the detail "no recovery fire pending, not rescheduled" (F-M1217). **3 checks** in `offstate`: the quota branch queries `GetPendingFireUtc` and `GetPendingHourFireUtc` before it decides `Outcome.Deferred`; the `ok` branch with the wording "no recovery fire pending, not rescheduled" exists for both directions; the `cancelled` branch for a user stop remains unchanged.