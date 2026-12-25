## 13. Configuration and Settings Page

**The page as the operator meets it — tabs, fields, switches, readouts, colours and wording — stands in
`docs/GUI.md`**, every statement there carrying its `F-M` tag. This chapter keeps the normative rules.

**F-M18 [B1]:** Library selection: checkbox list of all JF libraries — only selected ones are scanned/uploaded (default: none).

**F-M53:** Manual run buttons and statistics reset on the General tab

**F-M216:** **A GUI call to a plugin endpoint that answers `application/json` must request `dataType: "json"`.** Without it the Jellyfin apiclient bundle returns the **raw response object** — `application/json` is not `text/*`, so the bundle falls through to its last branch. The object is truthy, so a `!s` guard never fires, while every field reads `undefined`. Set `dataType: "json"` on the statistics endpoint GET **and** the reset endpoint POST, in the **inline script of the page markup** — the page's only JavaScript since F-M324 withdrew the second copy (no file-pair trap; cf. F-M218). Other loaders in this file call `.json` themselves.

**F-M270:** **ONE page-wide "Refresh status" button at the END of the General tab reloads every live readout at once.**

**Rule:** the button sits INSIDE the general tab pack, at its very end below the Connections block (F-M749), and writes one timestamp line directly above itself. It refreshes five readouts in one click: the API/search quota AND the download quota (both in `#ScribeQuotaBox`), the SubDL/TMDb lights AND the library read/write rows, the statistics counters, and the Workers list. Implementation: the refresh control.

**It is not a form action:** it must NOT sit next to Save, and no tab may carry a second refresh button. Nothing live exists on the Expert/Upload/Download tabs, so the General tab is the only correct home.

**Width and depth are set INLINE** (`display:block;width:100%;box-sizing:border-box;background-color:#424242;border-color:#5a5a5a;color:rgba(255,255,255,0.85)`) with `class="raised button-submit block emby-button"` as a fallback, inside a bare wrapper `<div>` — any wrapper margin breaks the flush fit with Save. The `block` class alone is NOT authoritative: a client/theme whose own `.emby-button` rule is ordered after `.block` overrides it silently.

**F-M271:** **The refresh timestamp has exactly ONE writer — the button's own click handler — and it names the manual act.**

**Rule:** the stamp sits directly above the button and reads `Manually refreshed <time>`, rendered from the CLICK moment in the viewer's timezone, seconds included. `Not refreshed yet.` before the first click.

**Resolution IS the feedback:** the time formatter must show seconds. It rendered hour/minute only, so a refresh inside the same minute produced a byte-identical string and the user concluded the button was broken.

**F-M222:** **Every required field is marked ONCE on the configuration page, and states where to get the value.**

Four required inputs: **Libraries** (F-M213), **SubDL account** (login + API key), **TMDb API key** (F-M203), **Download target languages** (F-M42: empty = download off). Each carries a required marker via `.subdl-required` / `.subdl-req-inline`, defined in both the page markup and the page script. The colour is F-M228's accent blue.

The marker sits in parentheses after the field name: `Libraries (opt-in, Required)`, `SubDL Account (Required)`, `TMDb (Required)`, `Target languages (Required)`. Opt-in and required are separated by a comma in the same parenthesis, never stacked.

The description explains what the value is for. A requirement repeated per field (label suffix, `required` attribute, bold "Required") reads as emphasis and stops being read.

Each field names its source in the order the user needs it — register first, then the key. SubDL: `https://subdl.com`, then `https://subdl.com/api-doc`. TMDb: `https://www.themoviedb.org`, then `https://www.themoviedb.org/settings/api`.

Libraries is opt-in AND required: nothing is processed until a library is picked, and the description states that an empty list stops every run.

**F-M230:** **The Libraries description states function and default in one line.** Wording: `Libraries to work in. Empty = no run.` Field descriptions state function plus default value, nothing else. **Every gate names its default, not just the newest lines** — *"the defaults are still missing in the GUI for quality gates upload"*, then *"3 of 5 are missing"*. Of the five gates under *"Quality gates (before upload)"* exactly three carried no default (the minimum number of cues, the SRT check, the sync check), while the two written later did. A default is what makes a switch readable without flipping it: the operator must be able to see what happens out of the box.

**F-M299:** **An intro block under a section heading describes what the section does — measurements never appear on the settings page.** Measurements, episode counts, before/after figures, accuracy figures and shares are **spec and commit material**, not UI text. **Budget: 300 rendered characters** per intro. The same holds for a description block under a checkbox: it states what the switch does and its default, and a diagnostic figure such as a failure share belongs in the log line that measures it.
**F-M229:** **Links in the settings page use the same accent blue as the rest of the page.** Jellyfin's stylesheet ships only `a{color:inherit}`, so the links in the field descriptions fell back to the browser default `#0000EE`. Rule: `#SubdlSyncConfigPage a { color: #00a4dc; }` — exactly one blue, no separate hover shade. Scope: link colour only; the destructive red and the status colours are untouched.

**F-M228:** **The settings page marks required fields in the accent colour `#00a4dc`, without extra spacing.** Red is reserved for destructive and failed states, so a red marker made a mandatory field look like a fault. The inline variant carries no margin of its own. Scope: the markers in the three headings and the inline variant, each with its own style rule.

**F-M36 [B2]:** Both lists maintainable on the config page (one pattern per line, textarea), defaults pre-filled (`incomplete`, `sample`, `trailer`, `partial`, `downloading`).

**F-M90:** **Database maintenance UI:** the config page exposes only **Reset** and **Restore** for `subdl-scribe.db`. **Reset** creates a timestamped backup, then removes the database so the plugin starts with a fresh registry. **Restore** restores the most recent backup after a single confirmation. No "Initialize database" control exists.

**Initialisation, first start:** the shared context creates the plugin data directory, opens the data file, raises the collection indexes and checks the schema marker. A missing data file is created empty; an existing one is opened and kept.

**Initialisation, every start:** the same sequence runs on each context creation, so a data file that lost its indexes or its schema marker is repaired to the current shape on open.

**Schema mismatch:** a lower stored schema version logs a warning and raises the marker (F-M195b); a data file written by a newer build is opened read-only.

**Reset is the only path to an empty registry.** Structural changes are never migrated; the stored state is reconstructible from the media files.

**F-M181:** **Single backup retention:** after a database reset all older `subdl-scribe.db.bak-*` files are deleted; only the backup created by that reset remains.

**F-M385 [D]:** **A quality-gate switch names its own action, and the two directions do not share a wording.** The upload language gate corrects (F-M375) and is labelled `Correct language (content vs. tag)`. The download gate throws the candidate away and is labelled `Reject wrong language (content vs. tag)`. The statistics row for attempts that never left reads `Uploads: stopped before sending` — "discarded" was read as SubDL throwing a finished upload away.

**F-M477 [D]:** **Upload and download are switched per source and direction, and the old switch remains the fallback.** Four switches replace the two global ones: `ScribeDownloadEnabled`, `ScribeUploadEnabled`, `TvSubtitlesDownloadEnabled`, `TvSubtitlesUploadEnabled`. The four are **nullable**, so that "never touched" stays distinguishable from "switched off". As long as a source switch is empty, the old value answers (`DownloadEnabled` or `UploadEnabled`), and a configuration file from before the split still means exactly what it meant — without migration, without a restart artifact. Reading happens exclusively through `IsDownloadEnabled(provider)` and `IsUploadEnabled(provider)`, never through the field: no caller may rebuild the order itself. The two **arrival switches** (`DownloadOnArrival`, `UploadOnArrival`) stay global — they say *when* a direction runs, not *where to*, and quadrupled per source it would become a schedule nobody can oversee. Checked by T202.

**F-M503 [D]:** **The tvst download is ON in the unset state, the tvst upload stays OFF.** Concept decision: tvst download is the download default; its upload default is deactivated. `IsDownloadEnabled(TvSubtitles)` therefore answers `TvSubtitlesDownloadEnabled ?? true`, `IsUploadEnabled(TvSubtitles)` stays `TvSubtitlesUploadEnabled ?? false` — the two directions of the same source come out **counter-running** in the default.

The default answers **only** the case "never written": a stored `false` still means OFF and is overwritten by no default. The old switch (`DownloadEnabled`) does **not** answer for tvst (it belongs to SubDL, F-M477), so a configuration from before the split changes nothing about tvst. Consequence that explicitly holds: `DownloadEnabled = false` no longer switches the **direction** off as long as the tvst switch is unset. The download light and the task read `AnyDownloadEnabled` (F-M492) and stay on until **both** sources are off; "everything off" has meant, since this decision: both download switches off.

The page shows the **effective** state: an empty field is displayed as ticked (the old `!!value` expression showed OFF where ON held), and the field description names "Default: on" for the download and "Default: off" for the upload. Movies are not affected: tvst has no id index and is not even asked without series/season/episode (`ForeignCandidatesAsync` exits before the call), the default costs no call there. Checked by T225.

**F-M478 [D]:** **A switch without a built-in source is visible, switched off and says why.** tvsubtitles.net has its two switches on the page, but neither a fetch nor an upload in the code. `HasProvider(TvSubtitles)` is false, both directions are off regardless of the stored value, and under the switch stands the reason (`MissingProviderReason`) in the same wording that the worker note also uses. The field is switched off (`disabled`) and is written to `false` on save, so that an old value never remains standing as an invitation. The rule is the same as with F-M366: a control that does nothing is worse than none, because it claims a choice. Checked by T202. **Continued by F-M485:** the second source is wired in — `HasProvider(TvSubtitles)` has been true since, the two fields are operable, and the switches act per direction (the source part of this entry no longer holds). **Continued by F-M503:** the default of the two tvst directions is download **on**, upload **off**. Checked by T225.

**F-M479 [P]:** **The four switches stand in the tab of their direction, not in a provider tab of their own.** Download switches in the download tab, upload switches in the upload tab, one row per source with the source name in the label (`Download enabled — SubDL`). A provider tab would have separated the direction from its switching and forced the path "first here, then there"; the direction is the question the user has.

**F-M743 [U]:** **The sources stand as tabs, not as a stack: one tab per source, one card visible at a time.** Concept decision: the endpoint cards are cycled through, because three stacked cards pushed the media-file block off the first screen and made the page scroll before the operator had seen anything. The tab strip carries the source's short name (F-M746) and a dot that says whether the source takes part (F-M744), so one glance says which sources run at all. The first tab is open when the page is drawn. Switching hides the other cards but keeps them in the document: values, `visibleWhen`, the per-card `Save` and the result line all keep working on the hidden card, and nothing is written that the operator did not ask for. The endpoint order (F-M698) keeps standing directly under the `Endpoints` heading, above the strip. Checked by T404.

**F-M744 [U]:** **A source that cannot take part shows a dead lamp on its tab; no card carries a state word.** Concept decision: three cards repeating `on`/`off` is too much on one page, so the state sits where the choice between sources is made — one lamp per tab. Filled green means the source takes part, a hollow grey ring means it does not, and the tooltip names the reason; the hint under the card's name says what is missing. The answer comes from the source endpoint (`participates`): `off` holds when the source is not configured *or* when both of its directions are closed, `on` only when it is configured and at least one direction is open (F-M708). Grey marks the state, not red — red stays reserved for destructive and failing states (F-M228). Checked by T406.

**F-M745 [U]:** **A field of a source card may carry one short line of help — at most 80 characters.** Concept decision: a short hint under a field is allowed, a paragraph is not. That is the operator's line: the ban in F-M702 came from "too much talk in sources gui description", and a ban was the wrong reading of it. So: one sentence, one line, 80 characters at most, naming the place or the unit — never a reason, never a second sentence, never a step-by-step. Everything else of F-M702 stands unchanged: a secret field carries no placeholder and no `set`/`not set` line, and the light at the top stays the one summary of whether a secret is stored. The card is drawn from the schema, so the page needs no second copy of any text. **A help line may carry one address as a link.** The source names the address and the word of the line that becomes the link; the page builds the anchor from document nodes, so no markup crosses the source boundary and the line stays the same sentence (F-M682). Concept decision: the access fields point at the provider — the API key line names registration, the email line names the login credentials — and the switches say in one line what they do. The three later switches of the SubDL card read: continue after limit waits for the daily quota reset in both directions, prefer season ZIPs takes the pack instead of single episodes, and the machine-translation switch names the account it concerns. Checked in `sources` and `gui-structure`.

**F-M746 [U]:** **A tab carries an abbreviation of its source; the card head keeps the full name.** Concept decision: three full source names side by side eat the width of the bar, so the tabs read `SubDL`, `tvst` and `mst`. The abbreviation rides on its own carrier in the source's capabilities, and an empty carrier means "take the row's short name". It is *not* the row's short name itself: F-M731 keeps the labels of the pipeline lines as they are, and a tab label is not a log label. The full name stays in the tooltip and in the card head, so nothing has to be guessed. Checked in `gui-structure`.

**F-M747 [U]:** **Reporting is a switch of the source, not of the download section.** Each source card carries the tick that decides whether broken subtitles of that source are reported back to it; the card of a source without a report route carries none. Concept decision: the old switch in the download section said the same thing for every source at once, which is wrong for a source that has no report route, and it hid the decision away from the card it belongs to. Its stored value survives as the fallback for a source file that predates the field, so nothing that was switched off comes back on. Checked in `reporting`.

**F-M748 [U]:** **A secret field carries an eye that shows the stored value for as long as it is pressed.** Operator request: while the button is held the field shows the value instead of the dots, and on release the dots are back. Concept decision: the page never receives a secret with the list, and that rule stays. The value comes over a route of its own instead: one field per call, and only for a field the source declares as secret; anything else is refused. Every call is logged with source and field, never with the value. The eye stands on the two API keys and on the password; the address of the SubDL card stays a plain text field and carries none. A value that is currently shown counts as unchanged, so pressing the eye and saving does not send the secret back. Checked in `sources` and `gui-structure`.

**F-M749 [G]:** **The Connections block stands above the Workers list, and the Workers list directly above Statistics.** Concept decision (operator 28.11.2026: "Statistics weiterhin ganz unten, workers darueber"): the connections come first, then what the plugin did, then the counters — and the Statistics block stays the last block of the tab (F-M757). The block keeps its content unchanged — quota bars, the five lights, the library directory rows — and the refresh control follows the directory rows. The deferral line keeps its place directly under the Workers list (F-M288). Checked in `gui-structure`.

**F-M750 [U]:** **A written setting names itself in the log — which file, which field, which value before and after.** Concept decision: the line is a detail line — written at information with the `[D]` marker, so the server level never has to be raised, and shown while the plugin's own mode is `Debug`. It stands one per changed field, and an unchanged field stays silent so that a save with nothing to change costs no line. The value appears only for switches, numbers and selections; free text and secrets are reported as `gesetzt (<n> chars)` or `leer`, because a log line is no place for an address or a key (F-M683). Both write paths are covered: the card of a source, which writes one settings file, and the settings page, which writes the plugin configuration. Reason: two lines 32 seconds apart reported opposite states of the upload direction, and nothing in the log could decide whether a switch had been misread or just saved. Checked in `sources`.

**F-M751 [U]:** **No password and no API key reaches the log, not even on the debug level.** Concept decision: a settings line names switches, numbers and selections with their value, and every character string only as `gesetzt` or `leer` — no length, no excerpt, no beginning. That covers passwords, API keys, addresses and library names alike, because a log line is read by more eyes than the settings page. A replaced key still reads as a change: `gesetzt -> gesetzt (neu)`, so a swapped secret never looks like nothing happened. Checked in `sources`.

**F-M752 [G]:** **The refetch interval stands directly above the media files block.** Concept decision: the General tab is read from the run outward — libraries, target languages, the TMDb key, the endpoint order and the source cards, then the interval, then the work on the files. The field stays inside the page form and its save path is untouched, and the schedule line that names the next run travels with it. Checked in `gui-structure`.

**F-M753 [G]:** **The TMDb key field follows the pattern of a source card's secret field.** Concept decision: the
stored key is never written into the field, so the field cannot show one dot per character while a source card
shows a fixed pattern. The field carries the same eight-dot placeholder. The eye stands on it only while a
key is stored, and it takes the shown value back on release. An empty field means *leave the stored key
alone* — the same rule that governs a secret in a card. The field is therefore no longer a required HTML
input; the page keeps the requirement and refuses to save while neither a stored nor a typed key exists.
Checked in `gui-structure`.

**F-M887 [D]:** **Ein mehrzeiliges Feld steht unter seiner Überschrift.** Betreibermeldung 02.12.2026, wörtlich: „Jetzt ist zwar die farbe anders aber das textfeld wieder nicht unter der Überschrift und darunter die Beschreibung." Ursache gemessen im Browser mit der ausgelieferten Seite. Ein `<textarea>` ohne die Klasse `emby-input` ist `inline-block` mit Default-Breite, rutscht neben das `label` und zieht es über die Baseline-Ausrichtung nach unten (Feld `top 193`, Überschrift `top 243` — das Feld stand 50 px HÖHER als seine eigene Überschrift). Jedes Textfeld der Konfigurationsseite trägt deshalb `class="emby-input"`: dieselbe Regel, die die einzeiligen Felder auf `display:block; width:100%` bringt, damit die Reihenfolge Überschrift → Feld → Beschreibung gilt. Die Farben kommen aus derselben Klasse wie bei den einzeiligen Feldern. Gemessen in T521.

**F-M754 [G]:** **The season-pack switch carries one name and one help line on every card that offers it.** Concept
decision: the switch reads `Prefer season pack` on the SubDL card and on the tvsubtitles card alike. Both carry the
sentence `Takes the season pack instead of single episodes.` A switch that means the same thing says the same thing —
and the help line is the one a field may carry, at most 80 characters (F-M745). The key in the settings file stays
`preferSeasonZip`; renaming it would orphan every stored value for a word nobody reads. Checked in `sources`.

**F-M755 [G]:** **The TMDb help line says how to get a free key, and nothing else.** Concept decision: the line reads
`Free API key after registration at themoviedb.org.` — one sentence, the address as the link word and its target the start page of that site, 50 characters. What the
key is used for is not said again: the heading already carries `Required`, and the page's other lines stay silent about it.
Checked in `gui-structure`.

**F-M756 [G]:** **The runtime tolerance field says what it measures, then its default and its floor.** Concept decision:
the field carries two lines. The first names the measurement — `Allowed drift between the cue span and the media
runtime.` The second carries the setting — `Default 12 %. Floor: 7 min films, 4 min episodes; 0 = floor only.` Two lines
are the exception this field needs: a percentage whose subject stays unnamed cannot be set well, and the floor is part of
the rule rather than a reason (F-M745). Checked in `gui-structure`.

**F-M757 [G]:** **The Statistics block is the last block of the General tab.** Concept decision: the counters describe what the refresh control reloads, so the control is the handle and the numbers stand under it. The tab is read from the run outward and ends with the two readouts that report the run: the Status block, the refresh control, and then the statistics with their reset button. The block itself is unchanged, and the counters still belong to the tab that holds every live readout (F-M270). Checked in `gui-structure`.

**F-M758 [G]:** **The reset control carries the footprint of the refresh control.** Concept decision: both controls only re-read or clear a readout, neither of them saves, so they look alike — full width, flush with both edges, the same grey. The blue Save stays the only blue control of the tab, and the page never shows two different kinds of button in one column. Checked in `gui-structure`.

**F-M759 [S]:** **Season packs are counted as season packs.** Concept decision: the statistics carry two rows per direction — *Season packs downloaded* directly under *Subtitles downloaded*, and *Season packs uploaded* directly under *Subtitles uploaded*. A delivery counts as a season pack when its archive carried at least two episodes — SubDL wraps every delivery in a zip, so the file name proves nothing. One accepted container is one uploaded pack, however many episodes it carries. One fetched archive is one downloaded pack, and further episodes served from that same archive count neither as a pack nor as a subtitle. A dry run counts no packs, like every other counter. The two rows reach an existing data file additively, so a counter that did not exist before starts at zero while the older volume row keeps its history. Checked in `seasonpack` and `gui-structure`.

**F-M760 [S]:** **The container's file count comes from the container.** Concept decision: every source fills one neutral number on the offer it makes — how many subtitle files the archive holds, or zero when the source does not say. SubDL counts the files it lists for the entry, tvsubtitles counts the season archive it has just read, and a source that carries no archives leaves the number alone. Nothing is read from a file name: SubDL wraps every delivery in a zip, so a name ending in `.zip` says nothing about how many episodes travelled inside. The statistics read that one number and nothing else, which is why the same rule holds for every source. Checked in `endpoints`.

**F-M1002 [G]:** **One function counts an upload, and the probe calls it.** The upload rows read `files/subs` like
the download rows, and the rule lives in `Pipeline/UploadCount`: a single delivery counts one file and one subtitle
per accepting source, an accepted container counts one file and as many subtitles as it has members — never as zero
when a source forgot to describe it. The run books through that function and `POST /Plugins/SubdlStats/Probe` calls
the same one, so the probe proves the shipped rule instead of a copy. Checked in `endpoints`.

**F-M1003 [G]:** **A statistics write is read back before it is believed.** The row is written, flushed, read fresh
again; differs the stored total from the one just counted, the write is repeated at once, and if the file still does
not carry it the log says so with both numbers (`statistics write did NOT reach the file (F-M1003)`). The occasion:
the log announced `now 21 up` while the row stayed at zero, and a restart in between removed every trace of it.

**F-M1004 [G]:** **The statistics row is advanced by one statement, not by an object.** Measured on 13.12.2026 at
12:12:31: the run logged `statistics +24 up … -> now 24 up` and the read-back said `the stored row holds 0 up` — the
write through the entity layer reported success and left the file untouched, with no exception before or after. The
row is now updated with `UPDATE status_stats SET <column> = <column> + n … WHERE Id = 'status'`, created with
`INSERT OR IGNORE` when absent, and read back afterwards. The delta is the statement that ran; a lost write can no
longer hide behind a successful save.

**F-M1169 [G]:** **The language-code switch writes again.** Operator order 25.12.2026: with "language codes added" on, the seeding
pass must again write the language it detected into the media file's subtitle tracks — the behaviour F-M1015 had switched off.
The toggle then means what its name says, and the statistics line counts only files whose write really happened (a missing
ffmpeg or a refused write no longer counts as an edit). The cost that F-M1015 avoided is accepted: a tag write rewrites the
file, changes its hash and moves its registry rows with it (F-M261).

**F-M1028 [G]:** **Five run notes move to debug.** Audit of all 927 log calls (14.12.2026): nearly every line was already split
correctly between per-item (`Detail`/`PerItem`) and run level (`Normal`). Five rare notes that still spoke at info were moved to
debug: the empty-path notes of the database refresh, the compaction line, the pack-phase profile line (F-M1022) and the leftover
lock file at startup. Genuine failures and user stops keep their louder level.

**F-M1027 [G]:** **Both lamps close their own row.** Measured 14.12.2026: the dashboard showed Download and Upload red with
"the row was still open at the next start — no end was recorded" although both runs had finished cleanly — the end was written
nowhere. Each task now closes, in a `finally`, a row that is still `run` and was started by this very task, using the direction's
own outcome; a newer run's row is never touched. Log line at debug level only.

**F-M1026 [G]:** **A verdict that no longer applies names both signatures.** Measured 14.12.2026: every run stored about
five hundred pack verdicts, and the next run reused none of them — with no line saying why. When a stored verdict is found
and its signature differs from the current one, the log now carries `verdict lookup "<key>": row found, signature differs —
stored "<old>" / now "<new>"`, so the part that drifts (the aired list, the files' size and time, or the number of stored
tracks) is named instead of guessed.

**F-M1024 [G]:** **The seeder no longer writes in any file of the library.** Operator decision 13.12.2026 ("leave the
renaming altogether"): a loose `<Film>.srt` used to be renamed to `<Film>.<lang>.srt` after the text language was
detected. F-M1015 ended that same grip on the container; F-M1169 brought the container half back by operator order of
25.12.2026, the rename stays off. The detected language is recorded in the
store and the name stays exactly as the operator wrote it; the log says `detected <lang>; the name is left as it is`. With
that, the seeding pass reads files and writes rows, nothing else.

**F-M1023 [G]:** **A stored verdict says whether it arrived.** Measured 13.12.2026: the pack phase stored a "no pack"
verdict for hundreds of pairs, and not one line in the log said whether the row was written — a silent failure and a
healthy store read the same. Every store of a verdict now reads the row back and logs `verdict <key>: stored (<signature>)`
or `verdict <key>: NOT stored — the read-back found another value`; a write that throws logs its message instead of
vanishing.

**F-M1022 [G]:** **The pack phase names where its time goes.** Stage 2 of the concept paper starts with a measurement, not
a rewrite: roughly 1,300 decisions per run at about 0.8 s each, and no evidence which part of one decision costs it. Each
decision now times its five parts — the pack question, the source language gate, completeness, uniformity, and the whole
fill — and the run writes one profile line. Nothing is changed in the decisions themselves.

**F-M1021 [G]:** **A stored track is found again after the container was written.** Stage 1 of the concept paper on pack
building. Measured 13.12.2026: 26 extractions for two seasons whose texts had been stored an hour before. The key carried
file size and file time, and writing a language tag into the container changes both. The store now keeps a second key
built from item, position and the signature of the track — codec, title, forced, default. The language tag is deliberately
not part of it: a tag write does not change the text. The exact key stays in place, so older entries keep answering.

**F-M1020 [G]:** **A track is looked up once per scan, and the source question is remembered.** The measurement of
F-M1019 named the two costly questions: "are the positions done" (73 s) and "how many pairs are known" (38 s, 100 ms per
call). Both asked the store row by row for facts about the same episode. Track lookups now go through the scan index, and
the answer to "does this source have it" is remembered for the duration of one scan, cleared on every write.

**F-M1019 [G]:** **The source question is timed in its three parts.** Two attempts to shorten the 145 s of the source
question were guesses and both failed to show an effect (222 s before, 221 s after the track index). Instead of a third
guess, the three questions — "is the episode complete", "are the positions done", "how many pairs are known" — now count
their own time and calls in the scan log, and the profile names the one that costs the seconds.

**F-M1018 [G]:** **The track table is indexed once per scan, not searched per question.** After F-M1017 the scan fell
from 333 s to 222 s, and 149 s of the remainder sat in the source question. Cause: every lookup searched ALL track rows
(~35,000) for one file — about sixteen thousand times per scan. Each scan now builds one index from a single read and
answers from it.

**F-M1017 [G]:** **One media hash per episode, one store handle per scan.** Measured 13.12.2026: the upload gate cost
198 s for 1,626 episodes while the same gate had cost 0.8 s that morning. Cause: every source question built its own
registry handle, and a fresh handle reads the file-hash table again — about four thousand times per scan. The scan now
opens one handle and computes each episode's hash once, then passes it down. Nothing else changes: the same questions are
asked, only not from a cold cache each time.

**F-M1016 [G]:** **The upload gate names its two halves.** Measured 13.12.2026: the scan spent 228 s of 315 s in
the upload gate for 2,696 items, while the same gate cost under a second that morning. The profile line now splits it into
the folder look and the source question, each with a millisecond count, so the next measurement names the slow half
instead of the whole block. No behaviour changes.

**F-M1015 [G] (superseded by F-M1169):** **A detected language goes into the store, never into the media file.** Operator order 13.12.2026
("Lass das file unangetastet"). Until now the seeder wrote the detected language into the container, which rewrote the
file, changed its hash and forced every registry row to move with it — measured on 16 episodes, each about four seconds
of ffmpeg. Detection still runs, but the write is switched off and nothing touches the file: no rewrite, no new identity,
no row migration. A later run reads the language from the store.

**F-M1014 [G]:** **Two runs of one cycle both count.** Measured 13.12.2026: a run reported 40 uploads and the total
moved to 40; the follow-up of the same cycle reported 28 and the total stayed at 40 — the 28 were booked under the same
identifier and the primary key dropped them. The identifier now carries the number of the booking inside the cycle, so a
follow-up run gets its own line while a repeated report of the SAME run still counts once.

**F-M1013 [G]:** **A long scan says how far it has got.** Measured 13.12.2026: a scan over 2,649 entries ran six
minutes and the worker row said "running" the whole time — from outside that is indistinguishable from a stuck row. The
seed row now carries `scanning 750 of 2649` and the like, written every 250 entries. Progress never restarts a run: the
start time stays, and a finished row is not woken up again. The line is a report, not a change of behaviour.

**F-M1012 [G]:** **A write waits for the gate, whoever starts it.** Measured 13.12.2026: the statistics route failed
**11 times** with "A second operation was started on this context instance" while a run wrote — several registries call
the context's `SaveChanges` without holding its gate. A database context serves one operation at a time, so every write
now takes the gate itself, and the one remaining direct set read takes it too. The regression test holds the gate in one
thread and asserts a write waits, then runs 60 long writes against 600 reads; without the gate it reports **261
exceptions**, with it none.

**F-M1011 [G]:** **A scan says where its time went, in one line.** Measured 13.12.2026: an idle scan cost **5 min 51 s**
and queued **nothing** (1,159 movies, 87 series, 1,490 episodes) — far too much to optimise by guesswork. Every scan now
logs seven numbers: enumeration, items and total loop time with the per-item average, sidecar listing, sidecar
observation, language codes, download gate, upload gate. Nothing in the run changes; the line exists so the next step is
a measurement and not an opinion.

**F-M1010 [G]:** **A reason that has nothing to do with the language is decided once per season.** Measured
13.12.2026 in one upload run: **408 pair verdicts for 22 seasons**, 398 of them the same `episode 1 cannot join`, and
every language of a season searched the same missing episode again. A reason that names the season or the library
(`the episode is not in the library`, `split over N releases`) is now written to the season as well, and the remaining
pairs of that season are skipped within the same run. A reason about the TEXT (`the text speaks …`, a quality gate) stays
per pair — it can differ per language and must not condemn the season.

**F-M1009 [G]:** **A run that ran writes its result, even when the result is "nothing to do".** The worker row is the
only place that says how a direction ended, so an old verdict may not outlive the run that replaced it. Measured
13.12.2026: two manual upload runs ended clean (`0 upload queued` at 16:26 and 16:42) and the row still read `failed`
with the end of the restart at 14:36 — the writer only took over rows that were still open, and this one was closed.
The row is now written by every run of that direction, including a run that scanned and queued nothing. That case
never reached the writer at all: with an empty queue no direction ran, so nobody wrote, and the old `failed` survived
the clean runs at 17:00. Only a row that a NEWER run started keeps its owner.

**F-M1008 [G]:** **A worker row is closed by the run that ended, whoever opened it — and a row found open is not called
a failure it never was.** Two paths open the row: the dispatcher's own cycle and the manual run that goes through the
task. The dispatcher closed only what it had opened itself, so a manual run that finished clean left the row on `run`;
the next process start then wrote `failed — process ended mid-run` over a run that had ended forty minutes earlier with
`upload: finished` and `cycle end`. The row is now closed from the stored state (if it still says `run`, this run closes
it), and the startup closer says what it can see — `the row was still open at the next start — no end was recorded` —
instead of claiming an abort. Checked in `workerruns` on a real store and in `endpoints`.

**F-M1007 [G]:** **An accepted upload writes its mark — with a time and the source's id, or it does not count as uploaded.**
The success branch of a single delivery used to write only the track verdict, not the mark. `SourceStore.WriteTrackMark`
drops a call that carries neither a closed-at time nor an id (`a mark without a close is not a mark`). The position then
read as *uploaded* while the pair stayed open, and the next run offered the same subtitle again. Measured 13.12.2026:
one film was delivered **209 times**, English, Spanish, French and Portuguese **18 times each**, over 21 languages. The
success branch now passes the accepting source's timestamp and its id for every source (embedded and sidecar alike), so
the mark closes under the same key the reader asks for: `(media hash, position, language, HI, source)`. Measured
13.12.2026 on jf-test with 12.4.2.124: the first run delivered one subtitle (`#C65fO#exz`, 15:55:52) and the counter
moved `20 -> 21` files and `1 -> 2` subtitles; the second run on the same file ended with `scan finished (upload) —
0 upload queued`. Checked in `uploadmark` on a real store and in `endpoints`.

**F-M1006 [G]:** **The counter is a journal, and the display is its sum.** Every delta a run reports is written as a
row in `count_event`; the id is `<operation>|<column>`, so the same run reporting its numbers twice adds nothing and a
repeat logs `statistics replay of operation "<id>" — already booked, nothing is counted twice`. There is no totals row
to advance any more: the settings page reads `SUM(Units)` per column, which is why the defects of 13.12.2026 have no
place to hide — a write cannot report success while a second copy stays behind, because there is no second copy. What
was counted before the journal is taken over ONCE into the journal as `baseline` rows (from the old totals row, only
when no baseline exists), so the history survives the switch without anyone maintaining it. A store whose journal holds
no event at all keeps its old totals row as the answer. The deploy of 12.4.2.123 read an empty journal, built the row,
and replaced `167/167` with `0/0`. A display must never turn *I know nothing yet* into *nothing ever happened*. A reset deletes the
journal — it is the counter. The journal is booked per operation in ONE transaction, so a crash cannot leave half a run
counted. Checked in `countjournal` (real SQLite: repeat, baseline, reset), `endpoints` and `gui-structure`.

**F-M1005 [G]:** **A live snapshot carries every number it holds, or it lies while the run is running.** Measured on
13.12.2026 while an upload run was in flight: the page read `2/0` on the single-delivery row although the run had booked
two single deliveries. The counter was set in the live slot and reached the statistics page, but `LiveRunProgress.Get`
built its snapshot without `UploadedSubs` — the page added the snapshot's zero to the stored row. Every field of the
snapshot is now taken from the slot, and the `endpoints` suite reads the class and fails when a field exists without a
matching `slot.<name>` (checked against the file, not against a sample). Checked in `endpoints`.

**F-M1000 [G]:** **The Statistics count fetches, and every fetch names what it carried.** Concept decision: each row
reads `files/subs`. The first number is source requests the run actually spent; the second is the subtitle files those
bodies carried. A body read from the cache on disk is neither — the log prints `written 24.2 h ago` for it, no request
went out, and the counters stay where they were. A container counts as one file and as many subtitles as it holds: the
number comes from the source's own listing or from the search that offered it, never from a file name. A single body
that carries a hearing-impaired and a plain subtitle counts one file and two subtitles. The upload rows balance the same
way, one accepted container per accepting source. The count is proved on the running server by
`POST /Plugins/SubdlStats/Probe?confirm=true`, which asks the same function the pipeline asks. Checked in `endpoints`.

**F-M761 [S]:** **A release group stands behind a technical word, never behind an episode title.** Concept decision: a season pack carries one release, so the group is read from the file name — but only where the name states one. Behind a dash the group counts only when the whole segment in front of it is a technical token, which is the same rule the dot and space branches already follow. A segment that ends on an episode tag can never be followed by a group: `Sample Show - S04E01 - Episode Title.mkv` ends in a title. Nothing is invented where a name names nothing; those episodes share the unknown group, and a season that is unknown throughout still becomes one pack. A stored pack verdict is not invalidated by a rule change; the operator clears it for the season in the expert view, so the moment a verdict is set aside stays visible. Checked in `seasonpack`.

**F-M762 [S]:** **Whether a source has a follow-up pass is a capability of that source.** Concept decision: the run asks each source whether its uploads need a postprocessing pass and arms the appointment from that answer, so the pipeline names no source. SubDL is the one source that says yes today — it hands out a handle while uploading and needs the pass for the entry id; a second such source would be wired by its engine alone. Checked in `packretry`.

**F-M767 [S]:** **Every cache operation writes a line at the plugin's Debug mode.** Concept decision: the cache reports switching on (folder, retention, size), every hit (key, bytes, age, state), every miss and every refused store with its reason, the trim and the purge. The run hands it its logger and its log mode, so the lines appear exactly when the plugin logs at Debug. Until 12.3.8.66 the cache said nothing itself — a season archive served from disk was invisible. The lines are listed in `SEASON-PACK-CACHING.md`, checked in `archivecache`.

**F-M766 [S]:** **The season archive is not remembered at all — everything comes from the cache on disk.** Concept decision: the client keeps no memo. Every call reads the archive from the disk cache (or fetches it **once**) and unpacks it; what it costs is a read and an unpack, not a request. Until 12.3.8.66 the memo held the unpacked subtitles of every season it had touched for the whole run, which contradicted F-M663/F-M665. One consequence is named on purpose: a season whose archive is missing or unreadable is asked again on the next call. Described in `SEASON-PACK-CACHING.md`, checked in `tvsubtitles`.

**F-M769 [S]:** **The plugin measures its own memory and names it in the diagnostics.** Concept decision: the diagnostics endpoint reports the heap the collector holds, the working set, the private bytes of the process, the three collection counters and the number of rows the shared context carries. The reading takes no forced collection, so asking does not change the answer; the tracked rows are the part the plugin holds itself, and they are the only figure that can grow with the library. Until 12.3.8.68 the endpoint described the store and said nothing about the process it lives in, so a claim about the plugin's memory could not be tested from the outside. Checked in `endpoints`.

**F-M770 [S]:** **A reader reads without remembering, and says what the read cost.** Concept decision: the store offers a read-only look at an area. It tracks nothing there and leaves the row memory of the write path untouched. It also offers a count that does not pull the rows into the context at all. The diagnostics endpoint reads every big area only through those two: tracks, loose subtitles, media and counters. Per call it writes one Debug line naming the rows it read, the milliseconds that took and the rows the context carries afterwards. The write path stays as it is, because there the identity map is the save. Until 12.3.8.69 the endpoint read the three big areas through the write path and left roughly 13.000 rows in the shared context, 10 to 30 MB that only a restart freed (F-M769 showed 31.117 carried rows); a caller that only reports must leave nothing behind. Checked in `endpoints`.











**F-M765 [S]:** **The upload endpoint carries no pack switch of its own.** Concept decision: whether a pack may go up is decided by the source (the switch **Packs**, `PackSlot`), never by the endpoint. The tvsubtitles upload endpoint still held a parameter that refused a pack with the reason `season packs are switched off in the settings (UploadSeasonPacks)` — a setting that fell away on 23.11.2026 (F-M719), so the refusal named a switch nobody could reach. The parameter is gone; the endpoint checks the container (a pack is one `.zip`) and nothing else. Checked in `endpoints`.

**F-M764 [S]:** **The arrival question comes before the work, not after it.** Concept decision: an arrival run asks whether it builds a pack *before* the library is examined, so the completeness question is never put to it. Until 12.3.8.65 the scan ran first and the arrival branch then emptied the set. Measured in the arrival run of 26.11.2026: `pack phase done after 166343 ms` inside a 9 min 35 s run. In it stood 128 seasons with at least two episodes, 1,093 judgement lines over 124 seasons, 1,084 language pairs and 85 candidates — discarded two lines later. A guard that stands behind the work is not a guard. Checked in `packretry`.

**F-M763 [S]:** **Every delivery counts — the statistics count per source, in both directions.** Concept decision: a subtitle that two sources accept is two deliveries, and the counter says two; a container likewise counts once per source. Until here the upload counter added one per subtitle, no matter how many sources took it, while the pack counter already counted per send — measured on 26.11.2026: 42 subtitles stayed 42 in the statistics but were 70 deliveries (SubDL 42, tvsubtitles 28). The download direction needs no change: a fetched subtitle comes from exactly one source, so counting per save already counts per source, and one archive counts one pack at the source that served it. A dry run still counts nothing. Checked in `seasonpack`.

**F-M784 [S]:** **An extracted track outlives the run.** Concept decision: a track that left the media container is stored in the shared cache folder, under the retention and the ceiling of the download cache, in a key space of its own. A stored subtitle therefore never answers for a stored archive. What it saves is not the packing but the read of the container: one full pass of ffmpeg per track and per run, on a host whose disk stalls far longer than its memory is ever full. Checked by T436. <!-- Operator order 2026-11-27, verbatim: "Bau den extraktionscache. Unglaublich. Kann der laufcache dann weg und durch den extraktionscache ersetzt werden?" -->

**F-M785 [S]:** **The run cache is gone.** Concept decision: the run-scoped working folder (`RunWorkFiles`, F-M441) existed only so that one run would not extract the same track twice. The store does that and survives the run, so the folder, its purge at the end of the run and the sweep of a killed run were removed with it. The upload direction configures the store itself now — folder, retention, ceiling, counters — because attaching alone leaves it switched off. Checked by T436.

**F-M786 [S]:** **The name of a track needs no hash.** Concept decision: an entry is named from the item, the position of the track, the size of the container, its last write and its creation. A content hash costs a full read of the container, which is exactly the work the store exists to avoid; paying it before the lookup would make every hit as expensive as a miss. A replaced file is a miss because the numbers change; a remuxed container is a miss because its size does. Checked by T436.

**F-M787 [S]:** **One track, one ZIP, unpacked on access, byte for byte the same.** Concept decision: an entry holds exactly one subtitle under one fixed member name, written with a fixed stamp, so the body is deterministic and a hit cannot be told from a fresh extraction. Reading unpacks in memory and keeps nothing. An entry that will not unpack is removed, not repaired, and counts as a miss. Checked by T436.

**F-M788 [S]:** **Nothing unsuccessful is ever stored.** Concept decision: only a track that actually came out of the container is written, and only after the verdict of a pair has let it through. A failed pass leaves no entry, so a transient fault cannot poison the store and a later run is free to try again. Checked by T436.

**F-M807 [G]:** **Every request the settings page makes carries the session token.** F-M805 makes every
plugin route demand a signed-in caller, and a bare `fetch()` sends no credential at all: the answer
became **401**, the page showed `failed` in all four connection lights, and the library traffic
light disappeared although the routes were healthy. (1) **One helper** (`subdlAuthHeaders`) builds
the header set from the session the page already has (`ApiClient.accessToken()`) and passes extra
headers such as `Content-Type` through; (2) **every** `fetch()` of the page goes through it. The
quota box, the status probe, the source list, a source's secret read and the source write — while
the calls that already use `ApiClient.ajax` keep their own token handling; (3) **no** `fetch()` may
send an `Accept` header alone. Checked by T451. The labels of the same page name the source
"SubDL.com" (tab), "SubDL.com Login", "SubDL.com API" and the source list entry "SubDL.com".
