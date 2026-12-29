## 3. Tests of the download pipeline (§4)

**T15:** UTF-16 downloaded bytes decode to the same content hash as the uploaded file (F-M187)

**T35:** A mis-typed episode is searched by its parsed name and receives its own pack entry (F-M217, F-M215)

**T58:** The HI variant comes from its own search (F-M241)

**T59:** One corrected file per language: the walk stops at the first candidate whose correction proves itself, and an unprocessed file never ends it (F-M319/F-M318)

**T71:** One name parser, and a bracketed year leaves no bracket in the title (F-M251/F-M252)

**T77:** The fetched file's own HI flag decides its name and its record (F-M260)

**T98:** The walk's candidate limit and the search's early-stop threshold are the SAME number, derived from the ONE correction-attempts setting (F-M50): with that setting at 3 both are 3, at 2 both are 2, at `0` both stay unlimited.

**T108:** The drift detector, driven with synthetic material, reports NO drift for cues that track the speech at a constant offset. It recovers planted steps of known size and time at 20 and 30 min, with a span matching the planted total, and reports drift for a ramped offset. The factored two-offset marginal used in the port equals the explicit outer log-sum-exp: worst deviation < 1e-6 over 20 random trials (F-M295)

**T109:** End-to-end on a real episode: the plain subtitle comes back steady while the hearing-impaired variant of the same episode comes back drifting with a span and boundaries named, and the verdict states a span rather than a correction value (F-M295)

**T110:** The auto-sync's two file-level halves, without audio. The audio-track rule picks (1) the track in the subtitle's language, (2) English, (3) the first untagged track, with the 2-vs-3-letter codes (`en` against `eng`, `de` against `deu`/`ger`, `zh` against `zho`/`chi`) resolving as equal and `und`/null resolving as "no language". A planted constant shift moves every timestamp by exactly that amount while text, cue count and cue order stay unchanged. A shift that would push the first cue below zero is APPLIED and that cue is CLAMPED to 0, with every later cue still carrying the full measured shift. The corrected file is written CANONICAL (UTF-8, no BOM, LF) — asserted on the real writer, so a reintroduced re-encode to the fetched byte style fails here — while the archived original keeps its own byte style. And the kept name `<base>.<lang>.srt.unsynced.zip` does NOT match the loose subtitle listing pattern of the name stem with `.srt`, while the swapped order does (F-M296, F-M306)

**T118:** The kept original, driven through the real planner and read back through the real name parser. The first original takes slot **51** beside the corrected file. The name **matches** the loose subtitle listing — that match is the point, since it is how the file becomes a selectable track — and parses as the corrected file's own language with `hi=false` and `forced=false`. With 51 taken, the next original takes **52**, and the numbering stays inside 51–99. When all 49 reserved slots are taken, **no name is returned**, so nothing can overwrite an original already kept; and **every corrected slot taken returns the plain name**, never a reserved one: the collision F-M315 exists to prevent.

**T120:** Real material is scored against the **audio**, never against another subtitle (F-M305), and the run is repeated on its own output to assert idempotence in the same test: the timeline must be unchanged on the second pass.

**T121:** The two defects of F-M307 are regression cases and must fail loudly if they return. **(a)** A shifted cue window that falls outside the audio scores 0 and is **excluded**: the fit must never return a boundary-runner shift on cues that were not moved (the clipped behaviour returned shifts at the search limit). **(b)** The before/after report is scored with the **real cue ends**, asserted against a known value: a report over one frame at the cue start silently makes the deploy rule revert good files.

**T128:** The reserved block is exactly **90–99**: the reservation test is true at 90 and 99 and false at 89 and 1. The target-name search runs **downwards**: 99 first, then 98. It returns **null** when all ten are taken, never a name that would overwrite. The target name for corrected files never hands out a reserved slot: with slots 1–89 taken it returns slot 1 (`<base>.<lang>.01.srt`, F-M316) so the caller's own existence check refuses the move.

**T175:** The account filter of the download search — account identifier, no mis-grab on foreign uploaders, exclusion before the ranking and the switch including its label (F-M449).

**T658:** Die Liste der automatischen Konten (F-M1076), in `aifilter`. **7 Prüfungen**. Beide Schlüssel der Liste greifen — mit den beiden echten automatischen Konten SubDL AI und Crunchyroll. Zwei Nachbarnamen greifen nicht. Die Ausschluss-Schleife leert nur die gelisteten Konten. Die ausgelieferte Liste führt genau diese beiden Schlüssel und ist normalisiert, und eine leere Liste schließt nichts aus.

**T409:** The runtime window (F-M43), in `reporting`. **12 checks**. The tolerance is a share of the runtime with a fixed floor under it: 7 min for a film, 4 min for an episode, and neither floor is a configuration value. The share is the only setting: 0 leaves the floor alone, 20 % widens the window to a fifth of the runtime. The two reported cases of the run (88 % and 91 % of their film) sit inside the window, a genuinely cut subtitle is still rejected, and a missing runtime passes everything. The page carries the share and no field to type a floor in, and the verdict names the window applied.

**T410:** Where the report switch lives (F-M747), in `reporting`. **10 checks**. A source file that says nothing falls back to the old value, and a source file with the tick set to off silences that source while the others keep reporting. The pipeline never asks the global switch and asks the source at every filing site, the download section carries no report switch, both sources with a report route declare the tick in their card, and the source without one carries none.

**T411:** The eye on a secret field (F-M748), in `sources`. **4 checks**. The stored value of a secret field comes out on demand, an unknown field and an ordinary field are both refused, and one route of its own serves the value while the list keeps carrying nothing. The log names source and field, never the value.

**T412:** The eye in the page (F-M748), in `gui-structure`. **3 checks**. The eye asks on pointer down and gives the value back on release; a late answer after the release shows nothing. It sits inside the field at the right edge and the field keeps its width. Both API keys carry it, a secret the eye is showing does not count as a change, and the eye stands only where a secret is stored.

**T413:** The place of the Connections block (F-M749), in `gui-structure`. **3 checks**. The Connections heading and its lights stand above the Worker list, and the Worker list stands directly above Statistics, which stays the last block. The deferral line keeps its place under the Worker list.

**T414:** The self-naming settings line (F-M750/F-M751), in `sources`. **4 checks**. A write logs exactly the changed fields, on the debug level, with old → new, and the value of a text field stays out of the line. A written plugin setting names every changed property, character strings only as `gesetzt`/`leer` — no value, no length. A replaced secret reads as `gesetzt -> gesetzt (neu)`. The path the page actually takes carries the hook: the plugin configuration write compares before and after.

**T415:** The interval above the files (F-M752), in `gui-structure`. **2 checks**. The refetch interval stands after the source cards and directly before the media files heading. The interval is named exactly once, and the schedule line sits under it, inside the same block.

**T416:** The TMDb key under the card pattern (F-M753), in `gui-structure`. **4 checks**. The stored key is held beside the field, never inside it. The field carries the same dot pattern as a source card. An empty field means unchanged, and the input is no longer a required HTML field. The eye appears only while a key is stored and takes the shown value back.

**T417:** One name for the season-pack switch (F-M754), in `sources`. **2 checks**. The switch reads `Prefer season pack` on both cards and carries the same help line, which stays within 80 characters. The stored key remains `preferSeasonZip`, so no stored value is orphaned.

**T418:** The one-line TMDb help (F-M755), in `gui-structure`. **1 check**. The line says how to get a free key, names the address as the link word, and stays within 80 characters.

**T419:** The runtime tolerance field in two lines (F-M756), in `gui-structure`. **1 check**. The first line names the measurement, the second carries the default and the floor, and neither line exceeds 80 characters.

**T420:** The statistics as the last block of the General tab (F-M757), in `gui-structure`. **2 checks**. The
Statistics block stands below the refresh control, and it is the last block of the tab: after the media
files, the workers and the status, and before the next tab opens.

**T421:** The reset control in the refresh control's footprint (F-M758), in `gui-structure`. **2 checks**. Both
controls carry the same classes and the same inline width, depth and grey, and the reset control never takes
the blue action look.

**T422:** The season-pack counters go through the one writer (F-M759), in `seasonpack`. **5 checks**. A run with two
accepted containers reports two packs and no subtitle, and is therefore not empty; a dry run reports none; the
download side reports its packs apart from its subtitles; the container path and the single-upload path keep
separate counters.

**T423:** The two pack rows in the statistics table (F-M759), in `gui-structure`. **3 checks**. Each direction
carries its pack row directly under its subtitle row, and each pack row reads its own counter.

**T424:** The container's file count is measured on the container (F-M760), in `endpoints`. **1 check**. The
counting rule reads that one number, SubDL fills it from the entry's file list, tvsubtitles from the season
archive it has read, and no rule anywhere reads a file name ending in `.zip`.

**T429:** Every cache operation is logged (F-M767), in `archivecache`. **8 checks**. Enabling names folder, retention and size. A store names key, bytes and the state of the store. A hit names key, bytes and age, a miss its reason. A refused store names its reason, and an expired archive is reported as expired and as removed. The trim names expired, evicted and the state. The purge reports its count without a live instance, a cache without a logger keeps working silently, and the run attaches its logger before the first access.
**T430:** The diagnostics endpoint reports the plugin's own process memory — GC heap, working set,
private bytes, the three collection counters and the tracked rows of the shared context, in
`endpoints`. **7 checks**.

**T431:** The diagnostics endpoint reads without remembering (F-M770), in `endpoints`. **4 checks**. The
store offers a read-only snapshot that tracks nothing and leaves the row memory untouched. It also offers a
count that does not pull the rows into the context. The endpoint reaches Tracks, Sidecars, Files and Counters
through that path and keeps no `FindAll`. Per call it writes one Debug line naming the rows read, the
milliseconds it took and the rows the context carries afterwards.

**T432:** A closed title is a pause, not an end (F-M771), in `endpoints`. **4 checks**. The pause is five days, and the probe never opens earlier. The offset comes from the lock key, so the same key yields the same moment on every read. Two hundred keys spread over the whole window instead of one minute. A probe is exactly one attempt, with a line in the log when it opens and the reopening date in the line that closes it again.

**T433:** The one TMDb shelf (F-M772, F-M773, F-M775, F-M776, F-M777, F-M778), in `endpoints`. **6 checks**. The lifetimes follow the kind of answer — a year for an identifier TMDb stated, a month for a guessed one, a day for a miss, half a year for anything else, three days for a raw answer and one for a search. The kind follows from the shape of the question key. A real round trip against a file of its own writes a fact, reads it back, records a miss and removes the file on a purge. The state is reported with rows, bytes, file size and both ceilings. And the raw answers, the resolver's answers, the ladder and the start all hang on that one shelf.

**T434:** Every question through the shelf (F-M779, F-M780, F-M781, F-M782), in `endpoints`. **6 checks**. The season index hangs on the same chain instead of fetching past it — one own client fewer, and the only one left is the IMDb path. The status probe stays the one exception, because a reachability light must not be answered from a shelf. An answer is written once: the old table is no longer filled, it is dropped once without any takeover, and it is not created at startup any more. And the database refresh folds the shelf with the same run, with `VACUUM` after a checkpoint, reporting bytes before and after — and folding really returns the pages a shelf gave up, so the file gets smaller.

**T435:** The pause hangs on the real request (F-M783), in `endpoints`. **3 checks**. A miss pays the API pause and makes exactly one request; a hit costs no pause and makes no second request; and the season index and the status probe hang in the same order — the shelf outside, the pause inside.

**T436:** The extraction store (F-M784 to F-M788), in `endpoints`. **6 checks**. A track is written and read back byte for byte. It is one ZIP with one member, and the key carries no path. The body is built deterministically, so two writes of the same text are the same bytes. A replaced container is a miss because the name carries size and times. An entry that will not unpack is removed rather than repaired, and the run cache is gone: no `RunWorkFiles` is left, and the upload configures the shared store itself.

**T437:** One language code inside (F-M789), in `endpoints`. **4 checks**. The three spellings `en`, `eng` and `EN` meet in one form. The languages of a file are asked by id and named in ISO — not read off the object, not in the source spelling. The pack plan carries ISO everywhere and compares ISO against ISO. And the comparison is strict: a track without a language is never a match.

**T438:** One form everywhere (F-M790), in `endpoints`. **4 checks**. The sidecar name carries T in lower case, whichever spelling the caller hands in. The reader answers in that same form for `deu`, `de` and `ger`, and the markers survive. The old spelling is translated on reading — `ger` becomes `DEU`, `cze` becomes `CES`, `dut` becomes `NLD`. And coverage keys on the canon, so a sidecar, a store row and a wish list meet under one key.

**T439:** Stored season verdicts move to the one language form (F-M790), in `endpoints`. **3 checks**. A verdict filed under `GER non-HI` sits under `DEU non-HI` afterwards, with signature, verdict and date carried over. The old spelling is gone while `ENG` and the season-level verdict stay untouched — four rows, four keys. Two spellings meeting on one key leave one row, and the younger statement wins.

**T440:** No half migration (F-M790), in `endpoints`. **3 checks**. A store seeded with the older spelling in all six places — track, sidecar, pack, bad apple, both text lists of the file row and the verdict key — comes out of the startup pass in the canon. A second start changes nothing, so the pass is a state and not an event. And a stored list is brought in line token by token, duplicates fall away, the order stays.

**T441:** What the table does not know is named, not invented (F-M791), in `endpoints`. **4 checks**. The table knows `de`; it does not know `zz`, and `Canonical` echoes such a code instead of inventing a three-letter one. The three codes the live store was carrying — `eu`, `gl`, `mn` — reach `EUS`, `GLG`, `MON` (F-M792). And a list whose members are all canonical but merely unsorted counts as form, not as a language (F-M793). Two letters is never the canon — neither as a stored value nor as a member of a stored list, so both are counted and named in the log instead of passing silently.


**T428:** The season archive is not remembered at all (F-M766/F-M768), in `tvsubtitles`. **2 checks**. The entry type has `Name` but no `Data`, and a member read after a run that already paid for the archive comes back byte-identical with **0** requests — from disk, not from memory.

**T427:** An arrival run never asks the completeness question (F-M764), in `packretry`. **2 checks**. The arrival line stands before the single `CompleteSeasonsAsync` call, and that call appears exactly once, in the else branch of the guard.

**T426:** The statistics count per source, not per subtitle (F-M763), in `seasonpack`. **3 checks**. The result carries the number of accepting sources (default 1 for a single send), the chain counts the acceptances, and the run adds that number instead of incrementing by one.

**T425:** A release group needs a technical word in front of it (F-M761), in `seasonpack`. **3 checks**. Episode
titles behind an episode tag yield no group, real groups behind a codec survive (including `H.264` written with
dots), and the measured special shapes (`X64`, `ESub`, `SubS`, `H 264`, an uploader pair) keep their group.

**T176:** The report of an observed defect — wording without justification, category per finding, name of the affected file in both tracks, sender line with version and account name. Report in the same run, deferral instead of discarding, locked candidate after the report, switch and its position as the second-to-last entry (F-M450). **4 checks on the file naming.**

**T177:** What a file on disk proves — the reserved original block (51–99) closes no pair, an aligned `01` does, a deleted `01` opens it again, an unnumbered name still counts, and the slot reader reads what the writer writes (F-M452). **12 checks.**

**T179:** Which name carries an episode — `6.10 …` in a pack is E10, `5.10 …` is never season 6, `DDP5.1` is no E1, `S06.1080p` is no episode, and `SxxExx` works unchanged beside it (F-M454). **6 checks.**

**T180:** An empty fetch is no verdict — the refetch after ten seconds, exactly once per candidate, reported only on the second empty fetch. A member is a file and thus reportable, a pack is not; and the accepted report reaches the statistics row, a dry run does not (F-M455). **6 checks.**

**T181:** Decorative letters and verdict per attempt — `𝐒𝟎𝐄𝟏𝟎` and fullwidth are read, the written `S00` stays season 0, a deleted verdict carries no status, and only a real 200 counts as empty answer (F-M456/F-M457). **7 checks.**

**T182:** No statistic name is longer than the longest row the table already carries — the name is shortened, never the number (F-M458). **1 check.**

**T183:** The statistics spans the field and pushes the number to its right edge, so that it ends on the same vertical as the status columns (F-M459). **1 check.**

**T184:** The SDH path reports its measurements — structure and runtime verdict become findings, what was not delivered does not, the empty fetch is repeated once, and the finding is set immediately instead of at run end (F-M460). **6 checks.**

**T185:** The v1 fetch path writes status, error name and length of its own answer — a reject names the reason of this inquiry, not that of the previous one (F-M461). **1 check.**

**T186:** The finding of the main path is set where it was measured — before continuing to the next candidate, not behind "nothing stored" (F-M462). **1 check.**

**T187:** The chosen file name decides in the archive — it resolves an entry without episode name, a non-existent name stays null, and the episode search comes before the reload (F-M463). **7 checks.**

**T188:** A fetch carries its verdict, a resolution happens once — no client state, a common resolution order, archive via the path of the file list (F-M464). **9 checks.**

**T189:** The upload follow-up hangs on a source with a postprocessing pass (not on the upload count), the season memo on the fingerprint (F-M465, F-M466, F-M762). **9 checks.**

**T190:** The series is resolved via its id — without a loaded series, without lookup, and with precedence of the loaded series (F-M467). **4 checks.**

**T191:** The track list is read via the medium's id, the object list remains the fallback (F-M468). **2 checks.**

**T192:** The group choice is binding: split season without coverage, covering group, nameless group (F-M469). **5 checks.**

**T193:** The follow-up stands once on the page; the status line stays silent about it as long as it is healthy, and names it in the failure case (F-M470). **3 checks.**

**T288:** No candidate cap per language (F-M578): `PluginConfiguration` carries no field `DownloadMaxCandidatesPerLanguage`, and the parameter `maxCandidatesPerLanguage` occurs **only** in `ScribeApiClient.cs`. No call site sets it. **1 check** in `endpoints` (248 → 249).

**T289:** No IMDb mandatory switch (F-M579): `PluginConfiguration` carries no field `DownloadRequireImdb`, and the download pipeline fetches the missing IMDb id via `ResolveImdbAsync` as soon as TMDb is configured. **1 check** in `endpoints` (249 → 250).

