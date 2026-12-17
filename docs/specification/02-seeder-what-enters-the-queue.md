## 2. Seeder — what enters the queue

**F-M1 [B1]:** Automatic upload of new media files via scheduled task, interval configurable (per F-M21). The task is a trigger only and starts a dispatch cycle; "on new file" is the arrival path (F-M1a).

**F-M4a [B1]:** Only process libraries selected in the config (F-M18)

**F-M189 [B1]:** **Library selection resolves to PATHS, so a selection keeps working when libraries are NESTED.** An item is accepted when its path lies under a selected root on a **directory boundary** (a selected path prefix must not match, and the comparison follows the filesystem's case semantics), or when the resolved collection-folder name is selected. The containment check also marks libraries that CONTAIN or are CONTAINED BY a selected path. The gate applies at the seeder's hard gate and its event-path gate, the collection step in both pipelines, the dispatcher's event-library resolution and the status controller's directory check. The selected names are resolved per call site, not cached across a run.

**The scope must handle subdirectories of a selected library:** an inner library created over an already-covered path stays empty.

**F-M1a [B3]:** ItemAdded real-time trigger — the item-added event subscription in the event dispatcher (the handler); there is no separate watcher class. Each arrival starts a non-resetting debounce timer (the arrival debounce window, default 3 min, operator order 05.12.2026 — lowered from 5: an import of one season is done in well under three minutes and waiting longer only delays the first pass). On fire the dispatcher runs one cycle: seed → download → upload (download first, F-M149). Events during an active cycle collect in the pending ids. A follow-up reseed runs at cycle end only if that list is non-empty; the follow-up settings decide which directions take part. Arrivals that are still pending when the cycle ends start one further full cycle after a 90-second delay.

**F-M233:** **An on-arrival run works ONLY the arrivals; a full-coverage pass happens on the schedule or the manual button.**

The arrival path must be scoped to the items that arrived. Unscoped, one arrival window swept every gap in the library into the queue and the run died on the daily limit before reaching its own items.

The debounce window collects EVERY event in it, not merely the first, and arrivals during an active run form the follow-up window. An arrival cycle seeds and works exactly those ids.

Only `event` and `arrival-followup` are scoped. `scheduled-upload`, `scheduled-download`, recovery fires and the manual button carry no item scope and keep full coverage for the selected libraries.

"Kein treffer, kein lauf": an arrival-scoped round whose seed queued nothing for that direction ends; it does not work leftover queue entries.

An arrival cycle with an empty collector ends without a scan. Falling back to a full scan on the arrival path is a defect, not a graceful default.

**F-M244 [B1/D]:** **The queue item is a complete work order; the pipelines only carry it out.** The seeder decides WHAT is to be done and hands it over in the item; the downloader and the uploader execute that order.

The download pipeline reads its languages from the item and does not answer the HI question again — that decision is the HI wish plus the languages the order names. The upload pipeline likewise consumes the positions it was handed.

The pipelines keep ONE non-derivation check — the media file's existence. It is the loop's precondition (F-M60), not a give-up, and a file that vanishes between seeding and the run is reported as a failure. The **Seeder** refuses such an item before it can enter a queue (`Scan` skips on `!File.Exists`), and a file already gone from disk is the **Database Refresh's** phase 1b.

**F-M263:** **A dry run suppresses the media container rewrite — for BOTH directions — and the seeder is the only caller of the language gate.**

With a dry run (upload) OR a dry run (download) armed, the gate still resolves untagged tracks and reports them but writes nothing into the media file. Detection is not suppressed: a dry run's value is answering what it WOULD do (F-M22).

**F-M259 [D]:** **Loose.srt files are observed by the seeder's scan.**

The scan records every loose subtitle file beside the media whose NAME carries a language as an observation row, keyed by the normalized content hash (the loose subtitle's identity) with its language and HI flag. A loose subtitle whose name carries no language token is resolved by detection and renamed first (F-M278); if its language cannot be established it gets no observation row. `Status = observed`, no verdict; an existing verdict is never overwritten.

Content is the key, not the path, and the hash is the uploader's own function. Two loose subtitles with the same language but different text stay two rows.

**F-M278 [D]:** **An unlabelled loose subtitle is detected and then RENAMED to the shape this plugin writes — `<base>.<lang>[.sdh].srt`. Only a file whose name carries no language token is touched.** The run order is detect, then rename, then record. Detection reads the file's own text (no ffmpeg pass). The gates apply unchanged and in this order: switch **`Allocate missing language codes` off** (F-M314 — the same switch as the pack write, NOT the resolution of undetermined language codes), text below the 2 KB floor (F-M16), or no language found. All of them mean **the file is left exactly as it is** — no rename, no row; only a detection that names a language renames. A file that already carries a language token is never renamed. A taken combination takes the next free slot (`<base>.<lang>.01.srt`, F-M316; then `.02.srt`, `.03.srt`, …), never an overwrite, and the slot is per combination. A rename moves the stored row's location with it: the content hash — the row key — is unchanged, so the row keeps its verdict. A refused rename is not a failed observation: a file that cannot be renamed is recorded under its current name.

**F-M55:** **Download-on-arrival as its own switch** + UI restructure: "Download subtitles on arrival" checkbox (Download tab), independent of the upload arrival setting. Both directions share the same diced anchors/jitter.

**F-M888 [D]:** **Eine Ankunft startet, sobald der Lock frei ist — der Kontingentstand wird vorher nicht gefragt.** Betreiberanweisung 02.12.2026, wörtlich: „Arrival downloads und uploads bei freiem lock bitte immer anstoßen. Egal ob quota irgendwo besetzt oder nicht." Der Ankunftspfad (`OnItemAdded` → Entprellfenster → `TimerFiredAsync` → `RunCycleAsync("event", …)`) liest vor dem Start weder ein Kontingent noch ein anstehendes Wiederanlauf-Feuer: ist kein Zyklus aktiv, läuft er. Eine Quelle ohne Kontingent fällt währenddessen heraus (F-M847), die übrigen arbeiten weiter. Die Wartelogik aus F-M886 sitzt ausschließlich in den beiden Aufgaben (`ScribeDownloadTask`, `ScribeUploadTask`) und darf den Ankunftspfad nie erreichen. Gemessen in T522.

**F-M57:** **Symmetric per-direction config, one shared rhythm:** each direction carries its own "… on arrival" checkbox — "Upload subtitles on arrival" and "Download subtitles on arrival". The scheduled rhythm is **not** per direction: the single refetch dropdown governs both (F-M111). Both directions share the same diced anchors; `Manual` suppresses the scheduled pipeline fires for both.

**F-M111:** **Queue-driven operation:** both pipelines run only over items the seeder placed in the in-memory queue. Runs are atomic per direction and serialized by a global run lock.

**F-M188:** **Without a chosen library the seeder does not start.** The check sits before the run lock, before the pass over the change stamps and before every database access; the same condition stands in the scan itself as well.


**F-M1075 [A]:** **Der Scan liest die Hash-Tabelle einmal, nicht je Titel.** Gemessen am 16.12.2026: der Scan brauchte **604 s** fuer 2.771 Titel (218 ms je Titel), davon **489 s** in der Quellenpruefung. Ursache war eine Zeile, die je Titel einen neuen `ContentHashRegistry` baute — jeder frische Zugriff liest die Tabelle der Datei-Hashes erneut. F-M1017 hatte das fuer die Quellenpruefung abgestellt, die Hash-Abfrage davor blieb stehen. Seit dieser Nummer gilt **ein** Zugriff je Scan; der Titel wird nur noch uebergeben. Betreiber-Befund: „Es ist die Verschwendung fuer eine kleine Aufgabe". Gemessen in T657.

**F-M1088 [A]:** **Der Scan nennt seine zugeteilten Bytes.** Bis zum 17.12.2026 war der Scan die groesste unbekannte Groesse im Speicherbild — die Summenzeile des Prozesses zaehlte hunderte GB, ohne zu sagen, wie viel davon ein Scan anfordert. Seit dieser Nummer merkt sich das Scan-Profil die zugeteilten Bytes beim Start und schreibt am Ende eine Detail-Zeile: MB gesamt, Anzahl Items, MB je Item. Reine Beobachtung. Gemessen in T669.
