# RS — Scheduler, Quota and Timing

This area governs how the plugin paces API calls, reacts to server answers and quotas, and schedules, persists, and recovers from regular and ad-hoc runs.

## RS-01 — Configurable transfer rate and API pause

The transfer rate is configurable from 50 to 500 transfers per hour with a default of 450, and the pause between API calls is configurable from 0.1 s to 2 s with a default of 0.5 s. The GUI range and the limiter clamp for the pause are identical, so a value entered on the page is the value the limiter uses. The plugin does not enforce any quota of its own.

**Why** — Consistent, bounded pacing prevents unpaused bursts while leaving all quota decisions to the servers.

**Details**
- Transfer-rate GUI range: 50–500 transfers/hour; default 450.
- API-call pause range: 0.1–2 s; default 0.5 s; GUI range and limiter clamp are the same.
- Rate values are clamped to 1–2000 at the lower level.

## RS-02 — Pre-call pacing slot

Pacing is a slot kept before each transfer or search call, measured from the end of the last real call, so only the remaining gap is waited. The gap is calculated from the configured rate, not from a jittered value. An entry that no source was asked for costs no pause.

**Why** — Waiting the remainder before the next real call keeps the effective rhythm at the configured rate without adding overhead to entries that do not touch a server.

**Details**
- The slot applies to transfers and to search calls such as TMDb lookups.
- The wait is measured from the end of the previous real call to the start of the next one.

## RS-03 — Per-engine call pacing with jitter

The API rate limit applies to each actual call per engine rather than once per item. The transfer rhythm carries random jitter.

**Why** — Applying the limit per real engine call reflects how servers see traffic, and jitter spreads the rhythm so runs do not hit a single beat.

**Details**
- Jitter is applied to the transfer rhythm, not to bare calls.

## RS-04 — Reaction matrix for server responses

Each server response has a fixed reaction. An HTTP 403 auth response stops the run immediately. A 5xx response is retried with backoff. A 200 response whose body has `status:false` is logged as a warning and treated as fail-open for searches. A 429 response is classified by its variant against the live quota counters and is not taken as a verdict on its own.

**Why** — Treating response codes by fixed rules lets the plugin distinguish between authentication failures, transient faults, empty results, and rate-limit events.

**Ohne Test** — No dedicated test — the reaction matrix is an architecture decision; T11/T12/T52 exercise the 403/429/200-false branches indirectly.

## RS-05 — 429 retry ladder and daily-limit shortcut

A 429 response is retried three times at 5×, 25× and 125× the API pace. Only after the third retry does it count as the first strike. If the 429 body contains a SubDL `daily_limit` indication, the ladder is skipped and the direction goes straight into daily recovery.

**Why** — Short-term rate spikes deserve a short backoff ladder, while an explicit daily-limit signal is treated as a quota exhaustion that needs a longer recovery window.

**Details**
- Retry multipliers: 5×, 25×, 125× the configured API pace.
- A `daily_limit` body from SubDL bypasses the ladder.

## RS-06 — Three-strike source health rule

A source is allowed three strikes. A missing answer within the answer timeout of 125× the API pace and a thrown network error each cost one strike immediately. The strikes are counted over a window of 1200× the API pace. A 429 runs its retry ladder before it counts as a strike. Only a source that declares itself unable leaves the run at once.

**Why** — Network silence and transient faults must degrade a source gradually, but a source that itself reports it cannot continue should not waste further attempts.

**Details**
- Answer timeout: 125× the API pace.
- Strike window: 1200× the API pace (600 s at the default 0.5 s pace).
- Maximum strikes per source: 3.

## RS-07 — Per-direction daily-limit resume

Daily-limit resume is a per-direction choice. Download and upload each have an identical label, "Continue after daily limit". Both default to on. When the setting is on, the direction waits until the server-reported reset (up to 24 h) and then retries. When it is off, the run ends cleanly.

**Why** — Download and upload behave the same way and are controlled independently, so a daily quota in one direction does not dictate the fate of the other.

**Ohne Test** — No dedicated test — the per-direction daily-limit resume is a configuration default set by the operator; its effect is only observable when a real daily quota fires.

**Details**
- Labels for download and upload are identical.
- Default state: on for both directions.
- On: wait for reset, then retry; maximum wait 24 h.
- Off: clean stop.

## RS-08 — Clean quota-stopped run reporting

A run stopped by the daily quota is a clean stop. It is reported as deferred only while a recovery fire for that direction is actually pending; otherwise it ends as ok with the detail that no recovery fire is pending and no reschedule is scheduled. An upload hourly cap is not an error: the item stays due, the run ends, and a later run continues with a fresh hourly budget; the mark is reset at run start.

**Why** — Quota limits are expected server conditions, not failures, and should only be shown as deferrals when a retry is actually armed.

## RS-09 — Server-side quota reading and local deferral display

The page reads the account quota through a server-side, briefly cached inquiry that never exposes the key and is discarded when the key changes. A local deferral is reported under the Workers list in plain text, while the quota bars remain a pure server reading. The page uses three separate refresh cadences.

**Why** — Server-side quota reading protects the API key, and separating local deferral text from the quota bars keeps the displayed numbers honest.

**Ohne Test** — No dedicated test — the deferral line placement is checked in the reporting suite; server-side quota reading is only observable against the live API response shape.

## RS-10 — Jittered recovery fire after daily quota

A run stopped by the daily quota schedules one recovery fire per direction at the server-reported reset plus a random offset of 30–300 minutes. The offset is diced freshly per fire and per direction by a cryptographic RNG. The quota anchor takes the daily limit reported by a source's search direction into account. Fires that carry their own offset, such as run-lock retries or rate-limit respacing, keep their exact time.

**Why** — Adding per-fire jitter after the reported reset spreads the retry away from the moment every API consumer hits the server, and considering search-side quotas prevents a premature fire.

**Details**
- Random jitter window: 30–300 minutes per fire.
- Jitter is applied independently per direction.
- The scheduled fire time, the reset anchor, and the jitter window are logged in the local time zone.

## RS-11 — Daily and hourly recovery-fire caps

At most six daily and six hourly recovery fires per direction are allowed between regular runs. Each cap is selectable from 0 to 30, defaulting to 6. Daily and hourly counters are counted separately, persisted across restarts, and reset by every regular run of that direction, including manual starts, but not by arrival or fire runs. The Workers line and the retry column of Next activities show the pending fires and counters.

**Why** — Capping recovery fires prevents an endless retry storm while still allowing each direction to catch up within bounded windows.

**Details**
- Caps: `DownloadMaxDailyFires`, `DownloadMaxHourlyFires`, `UploadMaxDailyFires`, `UploadMaxHourlyFires`.
- Range per cap: 0–30; default 6.
- A cap of 0 disables fires of that pot.
- Regular runs that reset the counters include scheduled and manual runs.
- Arrival runs and fire runs do not reset the counters.
- The Workers line shows pending daily and hourly fires per direction.
- The retry column in Next activities shows the used and cap counters.

## RS-12 — Background coordinator and random anchors

All scheduled fires come from a background coordinator that ticks every 30 s. Daily, weekly and monthly anchors are diced once per installation and persisted in config. Every maintenance job carries its own weekly anchor. Manual mode disables the scheduled pipeline fires. In the first round, download is processed before upload.

**Why** — Random per-installation anchors avoid a fixed global fire time, and separating maintenance anchors prevents one job from dragging all others to the same moment.

**Ohne Test** — No dedicated test — T66/T67 cover persisted state and catch-up; the 30-second coordinator tick is only observable in a running process.

**Details**
- Coordinator tick: 30 s.
- Anchors are random per installation and persisted.
- Manual mode disables scheduled pipeline fires.

## RS-13 — Persisted scheduler state and catch-up

The next download and upload fire times, the anchor markers, the catch-up flag and the lock-busy deferrals are persisted and restored on restart. A missed anchor slot is caught up instead of waiting for the next window.

**Why** — Persisting the full due-state lets the scheduler resume exactly where it left off, and catching up missed slots prevents a skipped cycle from being silently lost.

**Ohne Test** — No dedicated test — T66/T67 cover persisted fire times; catch-up of missed anchors is only exercised when the process was down during a scheduled slot.

## RS-14 — No widening of running cycles

A running cycle is never widened and a trigger is never merged into it. An overlapping scheduled direction is rescheduled. A fire that arrives during a running run or while the global run lock is held is deferred, its new time is logged, and the mark is left unset. A temporarily busy service ends the run cleanly and schedules a nearby recovery fire.

**Why** — Keeping cycles separate avoids race conditions between overlapping directions and prevents a busy service from being mistaken for a quota failure.

**Ohne Test** — No dedicated test — T23 covers overlapping-trigger rescheduling; the no-widening rule is only observable under real overlap.

## RS-15 — Stop cancels the named direction's pending fire

A stop cancels the pending fire of the direction it names, resets that direction's reschedule counter, and rewrites the persisted fire list so a restart cannot resurrect it. The other direction keeps its pending fire. A stop all command cancels both directions.

**Why** — A manual stop must remove the exact fire it aborts without affecting the other direction, and the cancellation must survive a restart.

## RS-16 — Quota pre-check for silent sources

When a source stays silent, its fetch quota is read before a strike is assigned. If the quota is spent or paused, the source is removed for the rest of the run without a strike, and its reset is turned into a recovery fire. An unknown quota never removes a source. A source whose fetch pot is empty also leaves the main search. The run ends only when no enabled source is left or the queue is drained.

**Why** — Silence alone does not prove a source is broken; checking the quota first avoids punishing a source that has simply run out of allowance.

**Details**
- Quota states `Spent` or `Paused` exclude the source for the current run without costing a strike.
- An unknown quota keeps the source in the run.
- An empty fetch pot removes the source from the main search.
- The run continues while at least one enabled source remains and the queue is not empty.

## RS-17 — Per-source due stamps and refetch tolerance

An entry is due for a source when that source has not yet seen it. Per-source stamps replace the global stamp. A source that already saw the entry is skipped inside the refetch deadline, except during the last three hours of the deadline, when it may be asked again. A season overview that does not list the language suppresses the lookup for that language. There is no long stamp.

**Why** — Per-source tracking avoids re-asking a source that already returned an answer while still allowing a final refresh window before the deadline expires.

**Details**
- Refetch deadline tolerance: last 3 hours.
- Season language lists without the target language prevent the lookup.

## RS-18 — Site-answer failure memory and request logging

A failure that is the page's own answer is remembered for the refetch interval minus three hours. Every request to a site is logged as one diagnostic line.

**Why** — Remembering a site's own negative answer avoids repeating the same doomed request, and a single diagnostic line per request makes it possible to trace what was asked and when.

## RS-19 — Notes per source and the shared lock

Notes are kept per source and name the language. The collective note is removed. Any collective write uses the same lock as every other access, and the diagnostics read the note count under that lock.

**Why** — Per-source notes let each source track what it already handled, removing a shared bottleneck. Protecting both the write path and the diagnostic read with the same lock keeps the reported count consistent with the stored state.

**Details**
- Each source keeps its own note, tagged with the language.
- The collective note is removed.
- Collective writes and diagnostics share one lock.
- Diagnostic reads of the note count happen under that lock.

## RS-20 — Transport timeout and retry policy

A transport timeout counts as one strike and is not retried within the same request. A user stop is never retried. Other transport errors are retried up to three times with exponential backoff starting at 1 s and doubling. A malformed answer is an answer and is never retried.

**Why** — Timeouts and user cancellations must not be confused or repeated.

**Ohne Test** — No dedicated test — RS-06_T3/ST-35_T6 cover strike counting and timeout handling; the exact 1 s exponential backoff is only measurable in operation.

## RS-21 — No per-run start offset

No per-run start offset is implemented. There is no code path that delays a run and no config property that backs it. Anti-herd spacing is provided by per-installation diced anchors, the spacing between job stops, and daily-limit recovery jitter of 30–300 minutes. Manual and scheduled runs start immediately.

**Why** — Manual and scheduled runs start immediately; randomisation is anchored at installation level.

**Ohne Test** — No dedicated test — the absence of a start-offset is an architecture decision; scheduling relies on diced anchors tested elsewhere.

## RS-22 — Scheduled run skips pending recovery fire

A scheduled pipeline run is skipped while a recovery fire for the same direction is still pending; the next scheduled moment is only taken once the fire has passed. The block applies to scheduled runs only; manual runs are not held back by a pending recovery fire. A download recovery fire blocks only the scheduled download run; the upload direction still runs.

**Why** — Waiting for the pending recovery prevents a scheduled run from colliding with the recovery that already governs the direction.
