## 10. Scheduler, Quota and Timing

**F-M20 [B1]:** Configurable pacing — a transfer rate (**default 400/h**) and a pause between API calls (**0.1–2 s, default 0.5 s**) — **and no local call limit of any kind**. A configured pause replaces the rate-derived one; the two are not compared. The range is the server's own fastest allowed rate at the floor (SubDL allows 600 req/min = 0.1 s) and a moderate upper bound at the top. It never permits an unpaused burst. The GUI range and the limiter clamp are identical (0.1–2), so a value entered in the page is the value the limiter uses. The rate is clamped to **1–2000**. **The plugin enforces no quota of its own.** No code path counts API calls and no run is stopped for making "too many" calls. **Only SubDL stops a run**: on a real HTTP 429 the server's own counters are read and the quota decision decides between a short respacing and a day-long stop (F-M238). The limiter now only spaces calls; it cannot refuse one.

**F-M288:** **A LOCAL deferral is reported under the Workers list, in plain text — the quota bars stay a pure server reading.**

The line sits under the Workers list, in the page's normal text colour, and is not part of the quota box. The bars keep the 75 %/95 % rule unchanged, and the two facts stand side by side instead of over each other.

**The cause is passed through, never guessed.** `deferred` covers three unrelated situations: the run lock being busy, our own quota/rate cap, and a user stop. The line carries the direction's own stored wording ("download quota/rate limit — rescheduled", "cycle already active", "run lock busy — rescheduled") instead of a label invented in the page.

**F-M1217 [U]:** **A quota-stopped run is reported as `deferred` only when a recovery fire for that direction is actually pending; otherwise it ends `ok` with the detail "no recovery fire pending, not rescheduled".** An arrival run never arms a recovery fire (F-M889), and a planned run can exhaust its recovery-fire cap (F-M1213); both cases must not paint a grey deferral when nothing is scheduled again.

**A direction may carry TWO fires since F-M902** — the day pot and the hour pot of subsource.net — and the line names the **earlier** of the two. The cause belongs to the pot that is due. A spent hour therefore reads *„subsource hourly window spent — rescheduled"* and never wears the day-limit wording. **The line answers "why is this direction idle", so it is gated on the direction being STOPPED — a pending fire alone is not enough** (reworked). **A deferral whose fire is gone is not shown either**, because when the scheduler holds no fire the task has already moved on. The time the line names is that fire, in the viewer's zone.

**F-M272:** **The page has THREE refresh cadences, and none of them is "10 s for everything".**

**The SubDL/TMDb lights, the login light and the library read/write rows** have **NO interval at all** — they run at page init, after Save, and on the Refresh button only.

**Every refreshed endpoint carries a cache-buster** (a cache-buster), so no layer can serve a stale body.

**F-M238:** **A 429 is not a verdict — the COUNTERS decide whether the allowance is spent.**

Every 429 is classified: rate headers → the daily allowance, exact reset from the header; body `service_busy` → transient overload; body `rate_limit` with a retry hint → a short-term trip, waited out like the overload. Only when the counters say the allowance is spent does the run stop for the day.

Counters come from the settings page's source — the quota inquiry (search/downloads) — read only after a 429. Each direction names its own. An unreadable quota is not free: a failed or limit-less read leaves the 429 a stop. **Seit F-M960 gilt das nur noch für die Suche:** im Abrufweg ist eine unlesbare Auskunft kein Urteil — sie kostet einen Strich (F-M927), und nur ein bestätigtes `Spent` nimmt die Quelle aus dem Lauf.

A next-day fire anchors on the server's own `reset_at`, never a local midnight guess; `Continue after daily limit` gates that path per direction. The respacing offset is the job spacing (5–120 min, default 15; clamped 5–120). Every day-long stop ends in a fire at the reset plus a **30–240 min throw**. Since **F-M902** that throw comes *after* the day limits have voted with their **bare** reported times: SubDL downloads, SubDL API requests, subsource.net daily and opensubtitles.com daily, with the maximum winning. The four limits therefore share ONE moment instead of four diced ones. The empty **hour** of subsource.net is not part of that vote. It carries its **own** fire, anchored on the **next-next full hour plus 5–35 minutes** (13:22 spent → 15:00 anchor → 15:05…15:35), so a later day fire can no longer swallow it. Only the toggle off, or an arrival run holding the slot, stops without a fire.

**F-M927 [D]:** **Eine Nicht-Antwort kostet einen von drei Streichen; sofort aus dem Lauf nimmt nur, wer selbst sagt, dass er nicht mehr kann.** Betreiber-Anweisung 06.12.2026, wörtlich: „Ok. 3 strikes". Gemessen im Lauf 17:12–18:40 auf prod: `tvsubtitles.net` fiel nach **einer** unbeantworteten Anfrage aus, obwohl sie im selben Lauf 469 Aufrufe mit 2 Fehlern bedient hatte. `moviesubtitles.org` fiel bei **0 Fehlern** in 33 Aufrufen aus. Beide Quellen haben kein Tageskontingent. Danach stand „no download source is left — stopping the run early (F-M592)", der Lauf endete bei **679 von 1478** Titeln, und die Aufgabe wartete bis zum Feuer am nächsten Vormittag.

Seit F-M927 gilt die Leiter aus F-M871/F-M890 auch für die Nicht-Antwort. Strich eins und zwei: die Quelle behält ihren Platz. Strich drei: die Quelle verlässt den Lauf und bekommt ein Stundenfeuer nach der Regel aus F-M898 — übernächste volle Stunde plus 5–35 Minuten. Das gilt seit F-M1197 für jede Quelle, auch SubDL; die Zwangspause aus F-M890 ist gefallen. Sofort aus dem Lauf nimmt nur eine Quelle, die ihr Kontingent bestätigt aufgebraucht hat, sich selbst pausiert meldet oder deren Schlüssel abgelehnt wird (F-M829, F-M835). Ein 429, dessen Kontingent-Auskunft noch freie Zeit nennt, ist ein Fehlversuch wie jeder andere. Gemessen in T558.

**F-M1207 [U]:** **Antwort-Timeout und Strike-Fenster leiten sich vom API-Takt ab.** Betreiber-Anweisung 28.12.2026, wörtlich: „Set answer timeout to 125 x rate limit and 3 strikes in 500 x rate limit".

**(a)** Der Antwort-Timeout je Versuch beträgt **125 × API-Takt**; bei der Vorgabe von 0,5 s sind das **62,5 s** (vorher fest 30 s).

**(b)** Das Strike-Fenster betrug **500 × API-Takt**; bei der Vorgabe von 0,5 s waren das **250 s** (vorher fest 120 s). Anzahl der Striche bleibt 3.

**(c)** Ist der Takt auf 0 konfiguriert (`MinCallPauseSec = 0`), wird für die Rechnung der dokumentierte Standardtakt von 500 ms verwendet, damit Timeout und Fenster nicht auf 0 fallen.

**(d)** Der Grund: mit der 5/25/125-Leiter aus F-M1201 wartet der dritte Retry 62,5 s; drei solche Versuche passen nicht in ein festes 120-s-Fenster, und ein toter Server konnte innerhalb von 120 s gar nicht dreimal zuschlagen.

**F-M1208 [U]:** **Strike-Fenster 1200 × API-Takt.** Betreiber-Anweisung 28.12.2026, wörtlich: „Mach 1200x takt für 3 strikes". Grund: die drei Fehler liegen durch zwei Versuche plus der 5/25/125-Leiter etwa 135 s auseinander, drei Striche spannen damit 405 s. Das Strike-Fenster aus F-M1207 (250 s) und die erste Korrektur auf 1000 × API-Takt (500 s) reichten dem Betreiber nicht; die Quelle soll breiter liegen. Das Strike-Fenster beträgt **1200 × API-Takt**; bei der Vorgabe von 0,5 s sind das **600 s**. Antwort-Timeout und Strichzahl bleiben unverändert (125 × bzw. 3).

**F-M1211 [U]:** **Keine Antwort innerhalb des Antwort-Timeouts ist sofort ein Strich; eine 429 läuft weiter ihre Leiter.** Betreiber-Anweisung 28.12.2026, wörtlich: „Bei keiner Antwort innerhalb von 135x takt können wir immer einen strich vergeben. 429 heißt du bist mir zu schnell, da kann man etwas entspannter reagieren und den strich erst nach der ladder vergeben" — und auf die Rückfrage ausdrücklich: „1 nur mit 125x timeout".

**(a)** Läuft eine Anfrage in den Antwort-Timeout (**125 × API-Takt**, 62,5 s bei 0,5 s Takt) und kommt keine Antwort, ist das **sofort ein Strich**. Der Versuch kostet damit 62,5 s, dann wird die Transient-Fault an die Strike-Wache weitergereicht. Drei Striche im Fenster legen die Quelle für den Rest des Laufs still.

**(b)** Eine **429** bleibt entspannt: sie läuft die Leiter 5×/25×/125× des API-Takts (F-M1201/F-M1206) und bekommt erst danach einen Strich. SubDLs `daily_limit` überspringt die Leiter und geht in die Tages-Recovery (F-M1210).

**(c)** Andere Transienten (5xx-Login, Connection refused, Reset, DNS-Fehler) werden weiter bis zu 3× mit 1 s/2 s Backoff wiederholt. Ein Aufrufer-Stopp (`callerCancelled`) wird weiter nie wiederholt.

**(d)** Rechnung: ein Timeout-Versuch dauert 62,5 s. Drei Timeouts im gleichen Fenster liegen mindestens 125 s auseinander (zwei Pausen von je 62,5 s), also passen sie problemlos in das Strike-Fenster von 600 s. Vor F-M1211 kostete ein Timeout bis zu drei Versuche und damit über 125 s, bevor er als Strich zählte.

**F-M1212 [U]:** **Ein geworfener Netzfehler zählt wie ein zurückgegebener Transient-Fault.** Betreiber-Befund 28.12.2026, Lauf 20:34:57: `addic7ed` antwortete nicht (TCP-Connect-Timeout, 135 s je Versuch); nach 18,5 min waren 8 Timeouts geloggt, aber **null** Striche, weil die Exception in `AuditedSourceEngine` gefangen und weitergeworfen wurde. Weder die Strike-Wache noch `MerkeQuelleTot` sahen einen Fault.

**(a)** Wirft `_inner.SearchAsync` oder `_inner.FetchAsync` eine Exception, die `TransientRetryHandler.IsTransient` als transient einstuft (Timeout, Socket-Fehler, `HttpRequestException`, `IOException`), wandelt die `StrikeGuardEngine` sie in einen `Transient`-Fault um und gibt ihn wie eine normale Antwort zurück. Dadurch greift der bewährte Weg: Strichzähler, "strike N of 3"-Logzeile und nach dem dritten Strich das Aus für den Rest des Laufs plus Stundenfeuer (F-M1197).

**(b)** Ein Aufrufer-Stopp (`OperationCanceledException` bei `ct.IsCancellationRequested`) wird weitergeworfen und **nicht** als Strich gezählt.

**(c)** Das Item-Ergebnis bleibt „keine Antwort, 0 Treffer“ (F-M686): es entstehen keine neuen Kandidaten, der Lauf bricht aber nicht ab.

**F-M1209 [U]:** **Takt-Deckel 2 s.** Betreiber-Anweisung 28.12.2026, wörtlich: „Und max api rate limit bitte auf 2 Sekunden reduzieren. Gui zext nicht vergessen". Der obere Wert des API-Takts (`MinCallPauseSec`) ist **2 s** statt 10 s; Untergrenze 0,1 s und Vorgabe 0,5 s bleiben. GUI-Label, `max`-Attribut und JavaScript-Clamp ziehen mit.

**F-M926 [D]:** **subsource.net zieht mit, auch wenn nur die Suche anschlägt.** Betreiber-Befund 06.12.2026, wörtlich: „Das recovery fire berücksichtigt das aber anscheinend nicht", danach „Lies die Aufgabenstellung". Gemessen auf prod: um 17:27:08 meldete subsource in der Suche „Daily request limit reached". Die Wache der Such-Richtung fragte nur diese Richtung. Sie stand auf `hour, 731/1800, Available` und stieg aus, **bevor** gevotet wurde. Die Tagesfrist (`0/7200`, Reset 07.12. 08:09 UTC) las 30 Sekunden später nur der Anzeige-Baustein, der nicht abstimmt. Im Tages-Topf lag deshalb allein opensubtitles.com (23:59:59 UTC); das Feuer stand auf 01:55 local, rund sieben Stunden vor dem, was subsource braucht.

Seit F-M926 liest die Such-Wache das **Tagesfenster derselben Quelle** nach, wenn die gefragte Richtung nicht erschöpft ist. Die Frist geht mit ihrem Fenster in denselben Tages-Topf. Es gibt keinen zweiten Topf und keine zweite Regel. Das Maximum gewinnt wie in F-M902, der Gewinner bekommt danach EINEN Wurf von 30..240 Minuten, und die andere Quelle wartet mit (F-M822). Gemessen in T557.

A dry run reports the hearing-impaired choice (`DRY-RUN HI … (n/m candidates are HI)`).

**F-M26 [B2]:** **Random jitter in the rate limit — on the transfer rhythm, not on bare calls.**

The pause between two real transfers (upload→upload, download→download) is the base interval ±30 % (the transfer pause).

The pause between two API calls carrying no transfer (empty search, skip, metadata lookup) is **deterministic** (the bare-call pause): exactly the configured minimum pause when configured, otherwise `3600/rate`.

The band is base ±30 %, floor 1 s. With the default rate of 400/h that is 6.3–11.7 s.

A failed or skipped candidate gets **no** transfer pause — nothing was transferred — and stays on the bare-call pause (F-M26a).

The "derive from the rate" sentinel `-1` is **not** clamped; only a real value is clamped.

**F-M49 [D]:** **Daily-limit resume per direction:** two independent checkboxes, "Continue after daily limit" (Download) and "Continue after daily limit" (Upload). **Both default ON.** ON → wait once until reset (max 24 h) and retry; OFF → clean stop.

**F-M338 [D]:** **The two directions read the same sentence.**„In upload gui: continue after daily limit (without api)"*. The upload control carried a word the download control does not — *"Continue after daily **API** limit"* against *"Continue after daily limit"* — and that difference is misleading rather than merely redundant. The two switches do the same thing in their own direction (F-M49), so different wording reads as different behaviour. The same fault was corrected on the page texts before (*"the three maintenance menus read just Manual"*), which is why the parity is asserted as a **pair of labels** and not as the absence of one word.

**F-M51:** **Per-installation random schedule anchors:** all scheduled fires come from a background coordinator (30-s tick). Daily, weekly and monthly anchors are diced once per installation and persisted in config, and every maintenance job carries its own weekly anchor. No default fixed-time triggers. `Manual` disables the scheduled pipeline fires.

**F-M65:** **One-shot night recovery fire per direction:** a run stopped on the daily limit schedules one re-fire after the quota reset plus a random 30–300 min jitter (away from the 00:00 UTC herd), diced freshly per fire by cryptographic RNG — see F-M182.

**F-M351 [D]:**a stop cancels the pending fire of the direction it names.** The stop call now calls `ScribeSchedulerCoordinator.CancelPendingFire(direction)` in addition to writing the marker and aborting the running cycle. That direction's one-shot fire is nulled, its reschedule counter is reset (the fire was removed by hand, not exhausted by the budget), and the fire list is rewritten so a restart cannot resurrect it (F-M116). The other direction keeps its fire; `all` cancels both — the page's single button ("\u25a0 Stop all uploads & downloads") issues both calls. The cancelled moment is logged in UTC, unconverted, like the deferred fire's retry moment.

**A stop does not block the regular anchor** (operator decision): the direction comes back at its next anchor, and the manual task button clears the marker and runs. Reason: no path in the fire ladder read the stop marker, and both pipelines clear the markers at run start, so the marker was no backstop either. See F-M65, F-M26b, F-M116.

**F-M182:** **Jittered recovery fire after the daily limit:** when a pipeline stops on the daily quota, the direction is re-fired once after the server-reported reset plus a random 30–300 minutes. The offset is diced freshly per fire (cryptographic RNG) and rolled independently per direction, so the retry does not land on the 00:00 UTC reset moment every API consumer hits. The jitter applies to the **quota-anchor path only**; fires carrying their own offset (run-lock retry, rate-limit respacing) keep their exact time. Log lines name the reset anchor, the resulting fire time in the local zone, and the jitter window applied.

**F-M116:** **Scheduler state persisted:** the next scheduled download/upload fire times, the anchor markers, the catch-up flag and the lock-busy deferrals are persisted and restored on restart.

**F-M248:** **The scheduler's whole due-state is persisted, and a missed anchor slot is caught up instead of waiting for the next window.**

Every dedup marker, the catch-up flag and the lock-busy deferrals survive a restart. A slot that already fired stays consumed; a slot whose window was missed fires on the first tick where it is past-due and unconsumed. No fire carries a time window.

The marker counts the CLAIM, not the outcome: a run that fails after being queued stays consumed for the day, so persistence cannot turn a failure into an infinite retry.

**No fire window.** The refetch slot carried `if (now > fire.Effective.AddSeconds(2 * TickSeconds)) continue;` — a 60-s window that made a missed anchor wait for the NEXT regular window, contradicting F-M156. It is removed: a past-due, unconsumed slot fires on the next tick, and stacking is prevented by the persisted marker.

**F-M54:** **Reaction matrix per server response:** 403 auth → immediate stop. 429 → classified by variant (F-M238) and decided against the live counters — a spent allowance follows F-M49/F-M182 (wait-until-reset or clean stop per the direction's setting), a short-term `service_busy`/`rate_limit` trip is respaced by the job spacing. 5xx → retry with backoff. 200 + `status:false` → warn, fail-open for searches.

**F-M204:** **A running cycle is never widened and a trigger is never merged into it.** Any overlap between scheduled upload and download is answered by a **reschedule**: `ScheduleRecoveryFireAt(direction, now + JobSpacingMinutes)` for the direction not covered by the running cycle. The dispatcher logs `rescheduled +N min — cycle already running` and returns `false`. When the fire comes due, the coordinator's tick re-checks the lock check and defers again if still busy. The per-direction latch exists for the fresh-cycle case only.

**F-M67:** **A service overload gets a short recovery window.** A temporarily busy service ends the run cleanly and schedules a nearby fire; it is not a quota problem.

**F-M70:** **The page shows the account's quota without handing out the key.** The inquiry runs server-side, is briefly cached, and is discarded when the key changes.

**F-M72:** **The upload's hourly cap is not an error.** When SubDL reports the limit, the item stays due, the run ends, and a later run continues with a fresh hourly budget; the mark is reset at run start.

**F-M81z:** **A run ended by the daily quota is a clean stop, not a failure.** Per direction the open fire is stored and can be queried.

**F-M117:** **A fire that hits a running run is deferred.** The new fire time stands in the log; the mark stays unset so the schedule tries it again.

**F-M146:** **When the global run lock skips a direction, that direction reschedules itself.** The new fire time stands in the log as a warning.

**F-M149:** **In the first round the download goes before the upload.**
**F-M593 [U]:** **The transfer rhythm is adjustable from 50 to 500, default 450 — and the page says why no more.** Until now 100–500 with default 400 applied (F-M20). Concept decision: the rate limit is adjustable from 100 to 650 with default 450, later from 60 to 600, with a GUI note that SubDL allows 500 uploads or downloads per hour.

Pulled along with F-M594 („The adjustable limit must then go back to 50 to 500"), because the slot makes the pacing exact and 500/h is the limit SubDL itself enforces. New: the bound in the input field (`min="50"`, `max="500"`), the label „Transfer rate per hour (50–500)", the check on save (`Math.min(500, Math.max(50, …))`, fallback 450) and the default in the configuration model (`UploadsPerHour = 450`). The GUI note on SubDL's 500/h demanded first — „Pick a value below is stupid" → „SubDL temporarily blocks any prolonged upload/downloads at a rate above 500 per hour." — is **removed** again. Concept decision: the SubDL rate-limit note in the GUI description goes away again. The description names only pacing and default, because the server's limit now already sits in the field's upper bound (500). Verified by T303.

**F-M594 [U]:** **The pacing is a slot BEFORE the transfer, counted from the end of the last real transfer — not a pause after it.** Concept decision: the time since the end of the last download or upload is measured and the pause adjusted exactly, so that the rate-limit pause takes place exactly before the upload or download that actually occurs. Finding before that: after a transfer, `TransferPauseMs()` was waited out **blindly** (upload) or `TransferPauseMsLessFit()` (download); extraction, gate checks and preparation of the next track came **on top**. Measured at a configured 600/h: 6 s pacing, actually **8.2 s per track** (around 440/h by pacing, 276/h by wall clock).

New: `GlobalRateLimiter` holds a **process-wide time anchor** (`_lastTransferDoneUtc`) with `WaitForTransferSlotAsync` and `MarkTransferDone`. Before the transfer of a track, `ziel = anker + Intervall (3600/Rate, ±30 %)` is computed and only the **difference** is waited; if the target lies in the past, nothing is waited. Afterwards the track sets the anchor — **only** if it really moved bytes (upload: at least one source accepted; download: `rawAttempt.Bytes.Length >= 100`), so a skip or failure track does not penalise the rhythm (F-M547/F-M589). One slot per **track**, not per source, otherwise the rate would halve with two sources (F-M587).

The anchor is static because upload and download share **one** field — otherwise each direction would pay its own pacing. The old post-pauses are removed (upload `Task.Delay(_limiter.TransferPauseMs())`, download both `TransferPauseMsLessFit()`); `TransferPauseMsLessFit` stays as a method but is no longer called by the run — the credit for the audio alignment (F-M310) is contained in the slot, because the audio alignment lies between two transfers. Verified by T304.

**F-M941 [U]:** **Vor dem Stricheverteilen wird das Abruf-Kontingent der stummen Quelle gelesen.** Betreiber-Anweisung 09.12.2026, wörtlich: „Das sollte längst so sein", auf den Befund, dass opensubtitles.com bei 20 von 20 Abrufen trotzdem gefragt wurde. Die Stille einer Quelle sagt nichts über ihren Grund; bis hierher entschied allein die Antwort. Die Vorprüfung aus F-M847 liest das Kontingent je Quelle **einmal** je Lauf, der Abholweg aus F-M844 greift erst, wenn ein Kandidat geholt werden soll — antwortet die Quelle stattdessen gar nicht, lief beides ins Leere und es blieb bei der Leiter aus F-M927. Gemessen am 09.12.2026 auf prod: opensubtitles.com stand auf `state: Spent` (20/20, Reset 00:59 Ortszeit) und kostete je Frage den vollen Client-Timeout von rund **150 s** plus einen von drei Streichen — zweimal in einem Lauf, in dem ohnehin nichts zu finden war. Es gilt: **(a)** Antwortet eine Quelle nicht, wird ihr Abruf-Kontingent gelesen, bevor ein Strich fällt. **(b)** Steht dort `Spent` oder `Paused`, ist sie für den Rest des Laufs draußen, ohne Strich (F-M592, F-M829), und ein genannter Termin wird zum Wiederanlauf-Feuer (F-M821, F-M835, F-M902). **(c)** Sagt die Auskunft „verfügbar" oder antwortet sie selbst nicht, bleibt es bei der Leiter. **(d)** Die Auskunft ist eine Zugabe: jeder Fehler dabei führt zur Leiter zurück und nie zum Abbruch des Laufs. **(e)** Auch die Vorprüfung aus F-M847 nimmt eine erschöpfte Quelle **sofort** aus dem Lauf: „nicht mehr gefragt" ist ein Ausschluss, kein Strich. Bis 12.4.2.58 stand dort die Strich-Fassung — seit der Leiter aus F-M927 (drei Striche) blieb die Quelle im Lauf, obwohl die Zeile „source not asked this run" sagte; gemessen am 09.12.2026 wurde opensubtitles.com um 11:18 so ausgeschlossen und um 11:25 trotzdem wieder gefragt (Timeout, Strike 2). Gemessen in T567.

**F-M942 [U]:** **Ein Fehlschlag, der die Auskunft der Seite IST, wird gemerkt.** Betreiber-Anweisung 09.12.2026, wörtlich: „Merkdauer scheint mir etwas lang gewählt. Refetch interval minus 3 h würde ich dynamisch sagen". Gemessen an einem Lauf: 132 Versuche auf zwei Staffeln sagten dasselbe — „die Staffelseite trug keine ZIP für de".

**(a)** Gemerkt wird allein die Auskunft „für diese Sprache trägt die Staffel keine ZIP". Ein Netzfehler, ein Timeout oder eine unlesbare ZIP sind Wehen und werden nicht gemerkt. Sonst sperrte ein schlechter Tag eine Sprache für Tage.

**(b)** Im selben Lauf kostet der zweite Griff keine Anfrage: der Client führt den Merker für Serie, Staffel und Sprache selbst.

**(c)** Über den Lauf hinaus gilt der Merker bis zum Takt des Eintrags minus drei Stunden. Das sind 21 h bei Daily, 6 Tage 21 h bei Weekly und 29 Tage 21 h bei Monthly. Ohne Takt — Manual oder Never — wird nichts auf die Platte geschrieben; dann gilt er nur im Lauf.

**(d)** Takt und Merker fragen DIESELBE Funktion: `NextAskGap` in `DownloadSearchTracker`, dieselbe, die `IsDue` benutzt. Vorher schlief ein Eintrag mit leerer Suche 30 Tage, während der Merker nach 6 Tagen 21 h abgelaufen wäre. Er hätte für genau diese Einträge nichts getan.

**(e)** Der Merker liegt neben den Behältern als `<key>.miss` in der Ablage und zählt weder als Treffer noch als Ablage. Ein abgelaufener Vermerk wird entfernt und der Gegenstand neu gefragt; kommt doch eine ZIP, fällt er weg. Gemessen in T568.

**F-M943 [U]:** **Die Übersicht einer Staffel sagt, ob eine Sprache überhaupt geführt wird.** Betreiber-Anweisung 09.12.2026, wörtlich: „Wenn de doch gar nicht bei tvst geführt wird in der Übersicht". Gemessen an „The Middle" Staffel 8: die Staffelseite nennt je Folge nur `en` (24 Folgen) und `fr` (23), kein `de` — der Lauf griff trotzdem 44-mal nach dem deutschen Staffelpaket.

**(a)** Die Staffelseite führt die vorhandenen Sprachen als eigene Verweise je Folge (`episode-77929-en.html`). EIN Blick auf die Seite, die der Lauf für die Folgenliste ohnehin holt, beantwortet die Frage für alle Folgen einer Staffel.

**(b)** Die Übersicht wird **vor** dem Griff gelesen, nicht danach: „Erst sehen was da ist, dann zugreifen" (Betreiber-Anweisung 09.12.2026). Nennt sie die Sprache nicht, wird die Staffel-ZIP gar nicht erst verlangt — es wird keine Taste gedrückt, die die Seite selbst nicht führt. Die Sprache gilt dann als entschieden: sie wird gemerkt (F-M942), und auch der Einzelweg der Folgenseite bleibt ungefragt. Ein Paket, das trägt, kostet dafür eine Seite mehr je Staffel und Lauf — dieselbe Seite, die die Folgenliste ohnehin liest.

**(c)** Eine leere Auskunft — die Seite war nicht lesbar — sperrt nichts. Dann entscheidet wie bisher der Griff selbst, nie die Lücke einer Seite.

**(d)** Beide Leser der Staffelseite teilen sich EINEN Abruf je Lauf; das Aufräumen nach einer eigenen Anlage verwirft Folgenliste, Sprachauskunft und Seite gemeinsam. Gemessen in T569.

**F-M944 [D]:** **Eine Zeile je Anfrage an die Seite.** Betreiber-Anweisung 09.12.2026, wörtlich: „Soll ich diese eine Diagnose-Zeile bauen? — Ja". Ohne sie ist im Log nicht zu sehen, welche Seite geholt wurde und ob der Merker einer Staffel gegriffen hat; ein Verdacht bleibt dann Vermutung.

**(a)** Jede Anfrage dieser Quelle schreibt eine Zeile mit ihrer Art — `ZIP-Knopf`, `Staffelseite`, `Uebersicht`, `Folgenseite`, `Seriensuche` — und dem Pfad.

**(b)** Der Merker meldet sich mit seiner Kennung und seiner Frist: ein Treffer mit „bis", ein Fehlschlag mit der geltenden Frist. Eine Frist von null heißt, dass nur der laufende Lauf merkt.

**(c)** Die Zeile ändert kein Verhalten. Sie ist Auskunft, keine Steuerung.

**F-M945 [U]:** **Der Lauf endet erst, wenn keine Quelle mehr lebt.** Betreiber-Anweisung 09.12.2026, wörtlich: „Nein. Wir haben weiterhin gültige Quellen" und „Das sollte schon längst so sein". Gemessen am 09.12.2026 im Lauf ab 16:33: um 17:45:35 fiel subsource.net aus, 17:45:50 SubDL, 17:45:57 subf2m — danach meldete der Lauf „no download source is left" und endete bei 461 von 1260, obwohl tvsubtitles weiterhin antwortete.

**(a)** „Lebt noch eine Quelle" fragt nach dem Schalter der Quelle und danach, ob sie für diesen Lauf zur Seite gelegt wurde. Es fragt **nicht** nach `ReadyForDownload`; das ist nur wahr, wenn ein Konto eingerichtet ist, und eine Quelle ohne Konto braucht keines.

**(b)** Ein aufgebrauchtes Kontingent einer Quelle beendet den Lauf nicht. Die Quelle bleibt für den Rest des Laufs draußen, die anderen arbeiten weiter; erst wenn keine mehr übrig ist, endet der Lauf.

**(c)** Die Entscheidung fällt an einer Stelle. Ein Ausfall, ein aufgebrauchtes Kontingent und eine pausierte Quelle fragen dieselbe Funktion, damit Anzeige und Lauf nicht auseinanderlaufen.

**(d)** „Bereit für den Download" fragt nach dem, was **diese** Quelle braucht — nicht danach, ob es für sie ein Konto gibt. Betreiber-Anweisung 09.12.2026: „Auch f2m Und mst brauchen keins". Die Regel steht seit F-M768 in `SourceSwitches`: nur die Hauptsuche verlangt ihren Schlüssel, jede andere liest öffentlich oder führt ihren Zugang in ihrer eigenen Datei. Über `IsConfiguredForDownload(provider)` galten dagegen alle Quellen ohne Konto-Eintrag als „nicht bereit".

**F-M946 [U]:** **Der Lauf endet erst bei 6 von 6 — oder wenn die Warteschlange abgearbeitet ist.** Betreiber-Anweisung 09.12.2026, wörtlich: „Erst wenn 6/6 raus oder laufende ist finito" und „Abgeschaltete quellen gelten als raus, egal wie sie heißen".

**(a)** Gezählt werden alle sechs Quellen des Laufs. Eine abgeschaltete Quelle zählt als raus; ohne diese Regel endet ein Lauf mit einer abgeschalteten Quelle nie.

**(b)** Jeder Ausfall nennt die Lage: „… raus; 3 von 6 raus". Am Ende steht „6 von 6 raus — no download source is left".

**(c)** Der Termin für den Wiederanlauf bleibt die Abstimmung der gemeldeten Fristen; die späteste gewinnt (Betreiber-Anweisung: „Voting spateste reset beibehalten").

**F-M947 [U]:** **Ein leerer Abruf-Topf nimmt auch die Hauptsuche raus.** Betreiber-Anweisung 09.12.2026, wörtlich: „Es sind aber 3 Quellen draußen" und „Wir suchen bei subdl was, was wir dann nicht runterladen können".

**(a)** Die Hauptsuche wird einmal je Lauf auf ihren **Abruf**-Topf geprüft, bevor sie sucht. Bis dahin fragte nur der 429-Zweig, und der liest den **Such**-Topf.

**(b)** Ein leerer Abruf-Topf bei freier Suche bleibt damit nicht mehr unsichtbar: gemessen am 09.12.2026 stand die Hauptsuche bei 50/50 Abrufen, hatte 1.882/2.000 Suchen frei und wurde weiter gefragt — 20 Anfragen in 65 Sekunden.

**(c)** Der Grund nennt den Topf, das Feuer hängt an der Frist der Auskunft, und der Lauf arbeitet mit den übrigen Quellen weiter (F-M945, F-M946).

**F-M948 [U]:** **Abgelöst durch F-M950.** Am 09.12.2026 verlangte der Gesamtstempel kurzzeitig die Antwort jeder eingeschalteten Quelle. Das hielt jeden Eintrag dauerhaft fällig, solange eine Quelle ihr Tageskontingent aufgebraucht hatte — der Wochen-Takt kam so nie zum Tragen. F-M950 nimmt die Fälligkeit aus den Quellen-Stempeln.

**F-M949 [U]:** **Die Frist hat drei Stunden Toleranz, und eine Quelle, die den Eintrag schon gesehen hat, wird nicht erneut gefragt.** Betreiber-Anweisung 09.12.2026, wörtlich: „Evtl kann man die gesuchten quellen die innerhalb der refetch frist erfolgreich waren ja überspringen. Die refetch frist sollte ferner eine Toleranz haben 3 stunden vor ablauf darf wieder gesucht werden."

**(a)** Fällig ist ein Eintrag drei Stunden vor Ablauf seines Takts: bei einem Wochen-Takt von 6 Tagen und 21 Stunden also nach 6 Tagen und 18 Stunden. Die Zugabe ist nie größer als der Takt selbst, damit eine kurze Frist nicht aufgehoben wird.

**(b)** Jede Quelle führt ihren **eigenen** Zeitpunkt am Eintrag, gesetzt sobald sie ihn gefragt hat — auch dann, wenn der Gesamtstempel scheitert, weil eine andere Quelle fehlte. Der Gesamtstempel allein sagt nur „wann zuletzt" und kommt im Problemfall gar nicht zustande.

**(c)** Beim Abarbeiten wird eine Quelle nicht gefragt, deren eigener Zeitpunkt innerhalb des Fensters liegt (Takt minus Toleranz). Sie gilt als **erledigt**, nicht als ausgefallen: nur so kann der Stempel aus F-M948 landen, wenn eine andere Quelle in diesem Lauf fehlt.

**(d)** Alte Einträge ohne Quellen-Zeitpunkt werden einmal normal gefragt; der Merker entsteht beim ersten Lauf.

**F-M951 [U]:** **Der Sammelzettel ist weg — je Quelle ein Zettel, und der nennt die Sprache.** Betreiber-Entscheidung 09.12.2026, wörtlich: „Wir brauchen den sammelzettel noch?" — „Ja", er soll weg.

**(a)** Je Eintrag und Quelle steht ein Zettel: wann diese Quelle den Eintrag gefragt hat **und für welche Sprachliste**. Er entsteht beim Fragen, unabhängig davon, was andere Quellen getan haben.

**(b)** Fällig ist der Eintrag, sobald **eine** eingeschaltete Quelle fällig ist: kein Zettel, eine **andere Sprachliste** oder älter als das Fenster (Takt minus Toleranz aus F-M949).

**(c)** Ein Sprachwechsel macht den Eintrag damit von selbst wieder fällig — niemand muss etwas löschen. Eine neu eingeschaltete Quelle hat keinen Zettel und ist sofort dran; eine abgeschaltete fragt niemand mehr.

**(d)** Der Sammelstempel (Zeitpunkt, Sprachliste, Quellenlage) entscheidet nichts mehr und wird nicht mehr geschrieben. Zählung, Reset und das Zusammenführen doppelter Zeilen arbeiten auf den Quellen-Zetteln.

**(e)** Der Leer-Merker bleibt: er ist eine Aussage über die Verfügbarkeit des Titels, nicht über eine Quelle. Er verlangt weiterhin die Antwort jeder geplanten Quelle und fällt, sobald etwas gefunden wurde.

**F-M952 [U]:** **Das Sammelschreiben nimmt dasselbe Schloss wie jeder andere Zugriff — und die Diagnose liest ihre Zahl ebenso.** Messung 09.12.2026, 23:00:46 auf Prod.

**(a)** Der Lauf starb mit „A second operation was started on this context instance before a previous operation completed", während die Statusseite die Datenbank las. Der Weg war `DownloadPipeline.RunAsync` → `FlushPending` → `SaveChanges`.

**(b)** Ursache: alle Lese- und Schreibwege sichern sich über ein gemeinsames Schloss; `FlushPending` und `RequestSave` taten das nicht. Traf das Sammelschreiben auf eine gleichzeitige Anfrage, brach EF ab und der ganze Lauf war verloren.

**(c)** Beides läuft jetzt unter demselben Schloss. Es ist wiedereintrittsfähig, verschachtelte Aufrufe aus bereits gesperrten Blöcken bleiben also erlaubt.

**(d)** Die Diagnose zählt die geführten Zeilen des geteilten Kontexts (F-M769) ebenfalls unter diesem Schloss — dieselbe Zahl, nur nicht mehr mitten im Schreiben.

**F-M953 [U]:** **Das Rate-Limit gilt für den Eintrag, nicht für jeden Aufruf.** Betreiber-Anweisung 10.12.2026, wörtlich: „das api rate limit global über alle suchen der engines für den jeweiligen item gilt. Sprich: engine 6 ended minus engine 1 startet. Wenn dann noch nicht rate limit verbraucht ist die Differenz warten."

**(a)** Die Uhr läuft ab der ersten Engine der Schleife bis zur letzten: „letzte Engine endet minus erste Engine startet". Was der Eintrag an Suche gebraucht hat, zählt auf das Limit ein.

**(b)** Die Pause nach dem einzelnen Aufruf (`MinCallPauseSec`, Vorgabe 0,5 s) ist für die Dauer der Engine-Schleife ausgesetzt. Sie gilt weiter überall sonst — bei Metadaten, beim Abruf, beim Senden.

**(c)** Nach der Schleife wird EINMAL gewartet, und nur die fehlende Differenz zur eingestellten Pause. Ein Eintrag, der ohnehin länger gebraucht hat, wartet gar nicht.

**(d)** Beides steht im Protokoll: `engine sweep {Ist} ms, the {Soll} ms rate limit is already covered` oder `engine sweep {Ist} ms, waits {Rest} ms to pay the {Soll} ms rate limit once for the item`.

**(e)** Aufgehoben durch F-M1198.

**F-M954 [U]:** **Auch der Transferslot wartet nur den Rest — und rechnet mit der eingestellten Rate, nicht mit einem gestreuten Wert.** Betreiber-Anweisung 10.12.2026, wörtlich: „Und das download rate limit ähnlich. Jetziger download gestartet minus Letzter download beendet, wenn dann noch zeit übrig bleibt soll der rest der Transfer aktuell 500/h gewartet werden."

**(a)** Gemessen wird ab dem Ende des letzten echten Transfers bis zum Start des nächsten. Was die Spur dazwischen gearbeitet hat — Auspacken, Tore, Tonabgleich —, zählt als Wartezeit mit.

**(b)** Das Ziel ist die eingestellte Rate ohne Jitter: bei 500/h **7.200 ms**. Der ±30-%-Jitter bleibt den kleinen Versätzen vorbehalten und rührt die Zusage nicht an.

**(c)** Gewartet wird nur, was bis zum Ziel fehlt; liegt das Ende des letzten Transfers länger zurück, wartet nichts.

**(d)** Die Wartezeit steht im Protokoll: `transfer slot — {Rate}/h = {Interval} ms; the {Waited} ms left were waited`.

**F-M955 [U]:** **Der Abstand der TMDb-Aufrufe wird VOR dem Aufruf gehalten, gemessen ab dem Ende des letzten.** Betreiber-Anweisung 10.12.2026, wörtlich: „Auch den tmdb api können wir umstellen auf letzter api call beendet und jetztiger api call start. Wenn noch api rate limit gewartet werden muss, dass vor dem start tun." Präzisiert am selben Tag: „api call difference dedicated to tmdb calls war gemeint."

**(a)** Die Regel gilt der **TMDb-Kette** — und nur ihr. Der Anker ist das Ende des letzten TMDb-Aufrufs; vor dem nächsten wird nur die fehlende Differenz zur eingestellten Pause gewartet.

**(b)** Die Marke fällt nach der Antwort, auch nach einer Absage: die Anfrage hat stattgefunden und zählt.

**(c)** Die Quellen-Ketten (tvsubtitles, moviesubtitles, SubDL, subsource, os) warten seit F-M1198 ebenso VOR dem Aufruf; der Anker liegt je Host.

**(d)** Die Marke fällt nach jedem echten Aufruf, auch nach einer Absage. Eine Ausnahme für die Engine-Schleife gibt es seit F-M1198 nicht mehr.

**(e)** Der Anker rückt **nur** durch echte Aufrufe. Eine bezahlte Pause rückt ihn nicht, und ein Eintrag, der nichts gefragt hat, rückt ihn auch nicht — sonst würde der nächste Aufruf grundlos warten.

**(f)** Damit zählt die Arbeit zwischen zwei TMDb-Aufrufen (Antwort auswerten, Kandidaten ordnen) als Wartezeit mit, statt obendrauf zu kommen.

**F-M956 [U]:** **Ein Eintrag, den keine Quelle gefragt hat, kostet keine Pause.** Betreiber-Anweisung 10.12.2026 auf den Befund zum Leerlauf, wörtlich: „Ja."

**(a)** Gezählt wird der Aufruf, der wirklich rausgeht. Eine Schleife, in der alles im Refetch-Fenster übersprungen wurde oder alle Quellen abgeschaltet sind, hat keinen Aufruf.

**(b)** Steht der Zähler auf null, wird nichts gewartet. Der Anker der TMDb-Slots rückt dabei **nicht** (F-M955 (e)): es gab keinen Aufruf, also auch nichts zu datieren.

**(c)** Der Zähler gilt je Engine-Schleife und beginnt bei jeder bei null. Gemessen vor der Änderung: 246 von 249 Einträgen ohne einen einzigen Aufruf, zusammen 123 s Wartezeit.

**(d)** Die Zeile im Protokoll: `engine sweep {Ist} ms, no engine was asked, nothing is paid`.

**(e)** Aufgehoben durch F-M1198.

**(f)** Der Zähler der Aufrufe je Schleife ist ebenfalls weg (F-M1198): es gibt keine Eintrags-Pauschale mehr, jeder echte Aufruf zahlt seinen eigenen Abstand.

**F-M1198 [U]:** **Das Rate-Limit gilt dem einzelnen Aufruf je Quelle.** Betreiber-Anweisung 28.12.2026, wörtlich: „Api rate limit pro engine (tatsächlicher aufruf) statt pro item".

**(a)** Vor jedem echten Aufruf wird die fehlende Differenz bis `MinCallPauseSec` seit dem Ende des letzten Aufrufs an denselben Host gewartet. Der Anker liegt je Host.

**(b)** Die Pause nach der Antwort (F-M547) und die Pause je Eintrag (F-M953, F-M956) entfallen.

**(c)** Cache-Treffer zahlen nichts: `ApiSearchCacheHandler` sitzt außerhalb der Takt-Kette.

**(d)** Die Regel gilt für Download und Upload; beide nutzen dieselbe Kette.


**F-M1199 [U]:** **Ein 429 ist erst ein Strich, wenn zwei Wiederholungen im API-Takt nichts gebracht haben.** Betreiber-Anweisung 28.12.2026, wörtlich: „429 bis zu 2 mal mit api rate limit timen, dann erster strike" und „Für alle engines". Aufgehoben durch F-M1201.

**(a)** Antwortet eine Quelle mit HTTP 429, wiederholt der Takt-Handler die Anfrage bis zu zweimal. Die erste Wiederholung wartet das Doppelte des API-Takts (2 × `MinCallPauseSec`, bei 0,5 s also 1,0 s), die zweite das Vierfache (4 × = 2,0 s).

**(b)** Erst wenn auch der dritte Versuch mit 429 endet, geht die 429 an den Aufrufer zurück und zählt als Fehlschlag (F-M927).

**(c)** Die Regel sitzt im `PacingHandler` und gilt damit für jede Kette und jede Quelle.

**(d)** Anfragen mit Inhalt (POST/PUT) werden nicht wiederholt.

**(e)** Ist `MinCallPauseSec` auf 0 gesetzt, entfällt die zusätzliche Wartezeit; die Schleife läuft dann sofort weiter.


**F-M1201 [U]:** **Ein 429 wird dreimal im API-Takt wiederholt — 5×, 25×, 125× des Takts —, dann zählt er als erster Strich.** Betreiber-Anweisung 28.12.2026, wörtlich: „Und die 429 ladder bitte in vielfachen zu api rate limit 5x, 25x, 125x, first strike". Verweis auf T763, T745 und T589.

**(a)** Antwortet eine Quelle mit HTTP 429, wiederholt der `PacingHandler` die Anfrage bis zu dreimal. Die erste Wiederholung wartet das Fünffache des API-Takts (5 × `MinCallPauseSec`, bei 0,5 s also 2,5 s), die zweite das 25-Fache (25 × = 12,5 s) und die dritte das 125-Fache (125 × = 62,5 s).

**(b)** Erst wenn auch der vierte Versuch mit 429 endet, geht die 429 unverworfen an den Aufrufer zurück und zählt als Fehlschlag (F-M927).

**(c)** Die Regel sitzt im `PacingHandler` und gilt damit für jede Kette und jede Quelle.

**(d)** Anfragen mit Inhalt (POST/PUT) werden nicht wiederholt.

**(e)** Ist `MinCallPauseSec` auf 0 gesetzt, entfällt die zusätzliche Wartezeit; die Schleife läuft dann sofort weiter.


**F-M1210 [U]:** **Ein SubDL-`daily_limit` im 429-Body überspringt die Leiter und geht direkt in die Tages-Recovery.** Betreiber-Anweisung 28.12.2026, wörtlich: „der api limit reached bei subdl ist anders, der geht direkt ins daily recovery" und auf die Rückfrage, ob `daily_limit` die Leiter überspringen soll: „Ok".

**(a)** Nennt der Body einer HTTP-429-Antwort die Tagesgrenze (SubDL: `{"error":"daily_limit"}`), liest der `PacingHandler` den Body, baut ihn mit `ByteArrayContent` und kopiertem `Content-Type` neu auf und gibt die Antwort sofort an den Aufrufer zurück — ohne Wartezeit, ohne Retry, ohne Streich.

**(b)** Der Aufrufer klassifiziert die Antwort wie bisher (`BodyDailyLimit`); der SubDL-Adapter liest `/api/v2/me` und macht daraus den `RateLimited`-Fault mit Tages-Recovery (F-M906/F-M817).

**(c)** Alle anderen 429 (ohne Body, `service_busy`, Rate-Header, fremde Hosts) behalten die Leiter 5×/25×/125× (F-M1201/F-M1206) unverändert.


**F-M959 [U]:** **Es gibt keinen Lang-Stempel.** Betreiber-Klarstellung 10.12.2026, wörtlich: „Wir haben gar keinen lang stempel mehr".

**(a)** Der Takt eines Eintrags ist der eingestellte Takt. Eine leere Antwort — keine Quelle hatte einen Kandidaten — verlängert ihn **nicht**; es gibt weder einen Faktor noch einen Deckel.

**(b)** Wann wieder gefragt wird, entscheiden allein die Quellen-Zettel aus F-M950/F-M951: eine Quelle im Fenster wird übersprungen, eine ohne Zettel ist fällig. Ein Stempel über den ganzen Eintrag hätte diese Entscheidung überschrieben — deshalb ist er weg.

**(c)** Die Spalte `LastSearchEmptyUtc` bleibt am Datensatz (alte Zeilen behalten ihren Wert), sie wird aber nicht mehr geschrieben und nicht mehr gelesen. Ein leeres Ergebnis steht nur noch als Auskunft im Protokoll (`no candidates … — asked: …`).

**F-M960 [U]:** **Ein unbekanntes Kontingent nimmt keine Quelle aus dem Lauf.** Betreiber-Korrektur 10.12.2026, wörtlich: „Das ist aber ein Bug", auf den Befund, dass der Lauf um 03:41:41 „6 von 6 raus" meldete, obwohl subf2m.co, tvsubtitles.net und moviesubtitles.org im selben Augenblick noch lieferten.

**(a)** Der Tagespfad aus F-M238 gilt nur einem BESTÄTIGTEN `Spent`. Sagt die Auskunft „führt kein Kontingent" oder antwortet sie nicht, kostet der Fehlversuch einen Strich (F-M927) und die Quelle bleibt im Rennen. F-M941 (d) verlangt das ausdrücklich: „jeder Fehler dabei führt zur Leiter zurück und nie zum Abbruch des Laufs".

**(b)** Der 429-Marker des SubDL-Clients (`ServerRateLimited`) gehört der Hauptsuche. Er wird nur einem Kandidaten DIESER Quelle zugerechnet (F-M813); vorher nahm er nach SubDLs Tageslimit jeden folgenden Kandidaten der übrigen Quellen mit. Gemessen am 10.12.2026: drei Quellen in 18 Sekunden ausgetragen, die letzten 81 von 1.489 Einträgen blieben ungefragt. Gemessen in T583.

**(c)** Dieselbe Regel gilt für die **Suche**: eine unlesbare Auskunft kostet einen Strich auf der Hauptsuche und stellt kein Feuer; nur ein bestätigtes `Spent` geht in den Tagespfad. Vorher entschied `QuotaStopDecision` auch dort „unlesbar wie aufgebraucht" und beendete die Suche für den Tag. Gemessen in T583.

**F-M961 [U]:** **Der Mitgliedsname eines Packs ist ein eigenes Feld, nicht nur ein Zusatz im Befund.** Betreiber-Befund 10.12.2026 („Dateiname im pack mitgeschickt?"), gemessen an Auftrag 104 vom 09.12.2026: der Name stand im Meldetext, aber die Spalte `member` war leer und die Logzeile zeigte `"-"`.

**(a)** Beide Tor-Zweige führen den Namen, den das Tor gemessen hat, als viertes Feld von `ReportFacts` mit (`packFile.Name` im Hauptweg, `hiDl.Member` im SDH-Weg). Der Befund behält den Zusatz ` ('<member>')`, damit der Empfänger ihn im Text sieht (F-M450).

**(b)** `QaFailTracker` schreibt ihn in die Spalte `member` der Zeile in `badapple` und ergänzt ihn wie `NId`, Befund und Release — ein späterer Aufruf ohne Namen darf den gemessenen nicht leeren.

**(c)** Der Meldungsschlüssel `Quelle|Kennung|Member|Sprache|Kategorie` trennt damit zwei kaputte Dateien desselben Packs. Vorher teilten sie einen Schlüssel, und der zweite Auftrag wurde als Duplikat verschluckt, obwohl der Text ihn nannte. Gemessen in T585.

**F-M950 [U]:** **Fällig ist, was eine Quelle noch nicht gesehen hat.** Betreiber-Anweisung 09.12.2026, wörtlich: „Den gesamtstempel brauchen wir dann eigentlich nicht mehr. Es reicht ein Stempel pro source und ein skip pro source wenn item noch nicht due".

**(a)** Der Eintrag ist fällig, sobald **eine** eingeschaltete Quelle fällig ist: kein Zettel, eine **andere Sprachliste** oder ihr Zeitpunkt älter als das Fenster (Takt minus Toleranz). Hat jede eingeschaltete Quelle einen frischen Zeitpunkt, ist der Eintrag nicht fällig.

**(b)** Der Lauf fragt je Quelle nur, was für sie selbst fällig ist; eine Quelle im Fenster wird übersprungen und gilt als erledigt. Dieselbe Regel entscheidet an beiden Stellen, damit Tor und Lauf nicht auseinanderlaufen.

**(c)** Der Gesamtstempel entscheidet nichts mehr; F-M951 hat ihn ganz abgelöst und nimmt auch die Sprachliste mit auf den Zettel der Quelle.

**(d)** Die Spracheinstellung bleibt ein Ungültig-Macher: eine geänderte Sprachliste macht den Eintrag sofort fällig — seit F-M951, weil der Zettel der Quelle die Sprache trägt und nicht mehr passt.


**F-M1213 [U]:** **Höchstens 6 tägliche und 6 stündliche Wiederanlauf-Feuer je Richtung zwischen zwei regulären Läufen.** Betreiber-Anweisung 28.12.2026, wörtlich: „Pls build a maximum number of hourly and daily recovery fires. Selectable from download gui each. Counter is indicated xoy in the workers status bar. Default for each is 6.", nachgeschoben: „Counter shall reset on each on arrival, manual or refetch run of the direction. Range 0..30 each". **(a)** Vier Werte: `DownloadMaxDailyFires`, `DownloadMaxHourlyFires`, `UploadMaxDailyFires`, `UploadMaxHourlyFires`, Bereich 0..30, Vorgabe 6; 0 heißt kein Feuer dieses Topfes. **(b)** F-M1213 Nachtrag 5 (Betreiber am 28.12.2026): die beiden Kästchen `DownloadRecoveryFireEnabled` / `UploadRecoveryFireEnabled` (F-M1160) entfallen. `RecoveryFiresEnabled(upload)` beantwortet sich jetzt aus den Deckeln: `DayFireCap(upload) > 0 || HourFireCap(upload) > 0`. Beim Stellen eines Feuers wird der Topf geprüft: ein Tagesfeuer wird nicht gestellt, wenn `DayFireCap == 0`; ein Stundenfeuer nicht, wenn `HourFireCap == 0`. Ein gespeichertes `false` der alten Schalter wird beim Plugin-Start einmalig in 0-Deckel migriert (`MigrateRecoveryFireSwitches`). **(c)** Gezählt wird, was gefeuert hat (`TryFireDueDirection`): ein gestelltes, aufgeschobenes oder verworfenes Feuer zählt nicht. Tages- und Stundentopf werden getrennt gezählt und getrennt begrenzt. **(d)** Steht der Zähler am Deckel, wird das fällige Feuer verworfen und `Recovery fire ({Direction}, {Pot}) not fired: the cap is reached ({Used} of {Cap}) — waiting for the next regular run (F-M1213).` geschrieben; die Richtung wartet auf ihren nächsten regulären Lauf. **(e)** Rücksetzung bei jedem regulären Lauf in `ScribeEventDispatcher` (`RunDirectionAsync`, `NoteSilentDirectionRun`): Handstart (`manual-download`/`manual-upload`) und geplanter Lauf ohne F-M897-Feuerscope (`scheduled-download`/`scheduled-upload` mit leerem `onlySources`) — also Anker, Catch-up und Dashboard-Start. Ankunft und Feuerlauf setzen nichts zurück. **(f)** Die Zähler reisen in `recovery-fires.json` mit (Schlüssel mit `Count`), damit ein Neustart keine frischen Feuer erfindet. **(g)** Aufgehoben durch F-M1216 — die Worker-Zeile zeigte „Recovery fires since last run: …" aus `GET /Plugins/SubdlSync/WorkerRuns` (`FireCounts`). Geprüft in T769. **(h)** F-M1213 Nachtrag 4: Die Rücksetz-Entscheidung liegt allein im Dispatcher (`ScribeEventDispatcher.TriggerCycle`), nicht mehr im Scheduler-Koordinator. Geprüft in T770 und T771.

**F-M1216 [U]:** **Die Worker-Zeile zählt nur die anstehenden Wiederanlauf-Feuer je Richtung, täglich und stündlich getrennt (`FirePending`, `TryDirectionFires`); die Zähler aus F-M1213 (g) und ihre Deckel werden in der Retry-Spalte der Tabelle „Next activities" gezeigt (F-M1216-Nachtrag 7).** Für verschobene Termine (`Respaced`) zeigt die Retry-Spalte den Reschedule-Zähler aus F-M205 als kommenden Versuch (z. B. ` 4/16`); für `day`/`hour`-Zeilen zeigt sie den Recovery-fire-Zähler (z. B. ` 3/ 6`); Zeilen ohne Zähler lassen die Zelle leer. Ebenso steht in der Zeile, ob ein Ankunftsfeuer der Richtung ansteht (`FireArrival`, aus dem Debounce-Timer des Dispatchers). Alles, was die Zeile berechnet, steht zusätzlich auf Debug im Log. F-M1216-Nachtrag 2: die Worker-Zeile führt zusätzlich die Liste der nächsten Feuer mit ISO-8601-UTC-Datum (`FireNext`): je Richtung (`download`/`upload`) und Topf (`day`/`hour`), das anstehende Ankunftsfeuer je Richtung (`arrival`) und den nächsten geplanten Refetch-Termin aus dem Koordinator (`refetch`, Richtung `both`). Leere Richtungen werden auf der Seite ausgeblendet; `OnArrival`/`Manual` liefern über `GetNextRefetchFire` keinen Refetch-Termin. F-M1216-Nachtrag 3: `FireNext` nimmt auch die drei verbleibenden Jobs auf. Der Database-Refresh (`database`, Richtung `both`) kommt über `GetNextDatabaseRefreshFire` und folgt der `PruneMode`-Kadenz: wöchentlich, alle 4 Wochen oder alle 52 Wochen; `Manual`/`Never` liefern keinen Termin. Der OSHash-Refresh (`oshash`, Richtung `both`, wöchentlich) kommt über `GetNextOshashRefreshFire`. Das Upload-Postprocessing (`postprocess`, Richtung `both`) erscheint nur, wenn Upload eingeschaltet ist und ein armed Moment über `GetUploadPostprocessDue` vorliegt. Ein aktives Deferral gewinnt gegen den jeweiligen Anker. F-M1216-Nachtrag 4: die Kind-Spalte der Tabelle führt je Art eine Lang- und eine Kurzform. Die Paare sind `1d-rec`/`1d-recovery`, `1h-rec`/`1h-recovery`, `db refr.`/`db refresh`, `osh. r.`/`oshash refresh` und `postpr.`/`postprocess`; `refetch` und `arrival` bleiben einwortig. Beim Darstellen wird die Langform gewählt, wenn sie einzeilig in die Zelle passt; sonst bleibt es bei der Kurzform. Beim Drehen des Geräts wird neu entschieden. Serverseitig bleibt der Flag `Respaced` und das Log-Wort „respaced" erhalten; die Seite hängt lediglich das Suffix `' spaced'` an. F-M1216-Nachtrag 5: die Next-Spalte der Tabelle zeigt Tag und Uhrzeit ohne Jahr (`subdlFmtDateTimeShort`). Das Datum schmiegt sich rechtsbündig direkt an die Uhrzeit, ohne Lücke, ohne Füllzeichen, ohne Felder; AM/PM stehen dadurch untereinander. Die Datums-Schrägstriche müssen nicht mehr fluchten. Reset-Zeilen und andere Stellen behalten `subdlFmtDateTime` mit Jahr. F-M1216-Nachtrag 7: die Retry-Spalte ist 5ch breit und tabular-nums; Zähler und Grenze stehen ohne führende Null in je 2ch, Zähler rechtsbündig, Limit linksbündig, damit `/` fluchtet und keine Leerstelle danach bleibt. Geprüft in T774.
