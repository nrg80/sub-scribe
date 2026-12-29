## 11. Tests of the configuration and the settings page (§13)

**T39:** The plugin's own log mode produces each level's lines without touching the server configuration (F-M224)

**T43:** Required markers render in the accent colour with no stray space (F-M228)

**T44:** Every anchor on the settings page is the accent blue, none the browser default (F-M229)

**T45:** The Libraries description states function and default only (F-M230)

**T202:** The switches are separate per provider and direction and the old value remains the fallback: the provider switch wins, also against the old value. As long as it is empty, the old value answers in both directions; tvsubtitles.net counts as a provider, its two directions are individually switchable (F-M485), and in the unset case the tvst download is on, the tvst upload off (F-M503). **10 checks**, all in the suite `offstate`.

**T225:** The default of the two tvst directions runs counter to each other (F-M503). Without a set switch the tvst **download** is on, even when the legacy switch `DownloadEnabled` is off. An explicitly stored `false` still means OFF and is overwritten by no default. And without a set tvst **upload** switch the upload stays off, even when `UploadEnabled` is on. **3 checks**, all in the suite `offstate`; the consequences for the catalogue are recorded by the same suite `endpoints` (the unset tvst download pulls the second endpoint in, a set `false` keeps it out, "everything off" demands both download switches).

**T305:** The statistics count only the QA verdicts (F-M595): own counter beside the rejections, and `qaFail` only at the place of the gate verdict. The statistics read `RejectedQaFail` instead of `RejectedCandidates`, and the line reads "Uploads: QA fails not sent". **4 checks** in `endpoints` (292 → 296).

**T306:** The pre-run (F-M596): own class with login/take/clean-up, use only on the same file and all positions, **three** candidates in advance, one pump with exactly one ffmpeg. The run announces the candidates, and a cancellation really ends ffmpeg. **6 checks** in `endpoints` (296 → 302).

**T307:** Every track carries a stopwatch across four phases (F-M597): stopwatch and counters, four marks, the line names all four phases at `Detail`, and a second line measures the loop between two tracks. **4 checks** in `endpoints` (302 → 306).

**T308:** The whole run is measured (F-M598): upload names item list, pack phase and run end, plus every item individually; the download has the same points; all run lines lie at `Detail`. **4 checks** in `endpoints` (306 → 310).

**T309:** The pack phase from the inside (F-M599): walk, episode count inquiries, file language scan, summary line and the separate fill phase, all at `Detail`. **4 checks** in `endpoints` (310 → 314).


**T310:** Die Vorpruefung der Pack-Phase ist entfallen (F-M600, zurueckgezogen). **1 Pruefung** in `endpoints`: der Koordinator fragt den Filler nicht mehr nach einer Folge, der Vertrag kennt `EpisodeCannotJoin` nicht mehr, und die Implementierung ist mit ihr gegangen.
**T311:** The episode count in the plugin database (F-M601): reading/writing/appending/covering, same table name in schema and creation, plugin database before network with feeding in, appending at both context places and the number in the planning row. **5 checks** in `endpoints` (318 → 323).

**T312:** The accepted attempt (F-M603): result shape, both addresses (movie and series), mark before the verdict and `MarkOf` lets them through, statistics without upload claim. **5 checks** in `endpoints` (323 → 328).

**T313:** The write bracket (F-M602): `BeginBatch`/`EndBatch` at the plugin database, both runs open it and close it in the `finally`. **3 checks** in `endpoints` (328 → 331).

**T314:** The stored pack verdict (F-M604): signature content, validity only on the same signature, table, `stat` instead of reading, both levels. **5 checks** in `endpoints` (331 → 336).

**T315:** The remembered no (F-M605): signature, whitelist, three places, table. **4 checks** in `endpoints` (336 → 342).

**T316:** The pre-inquiry of the movie identifier (F-M606) — check before sending, reason on missing identifier. **2 checks** in `endpoints` (336 → 342).

**T317:** Create, search up, close the pair (F-M607). **1 check** in `endpoints` (342 → 343).

**T318:** The title ladder (F-M608): pause table 2/4/8 s, lock after the **second** failure (four until 29.11.2026), cache before every access, only tvst and mst, memo list against the repetition per track. **5 checks** in `endpoints` (343 → 348).

**T319:** The three verdicts (F-M609): four verdict values, no verdict on timeout/exception/cancellation, 429/5xx as disruption, SubDL special cases, remembering after the verdict, separate header. **6 checks** in `endpoints`.

**T320:** Not closing too much (F-M610): evidence instead of lock, disruption does not count, `NoVerdict` instead of closure, evidence locks are discarded. **4 checks** in `endpoints`.

**T321:** The pack verdict for the fill attempt (F-M611): signature, stored no, both abort paths, passing on from planning. **4 checks** in `endpoints`.

**T322:** The tvst identifier (F-M612): no re-reading any more, own mark. **2 checks** in `endpoints`.

**T323:** The pump stays fed (F-M613): login at every subject, also in the skip path, and release before fresh extraction. **3 checks** in `endpoints`.

**T324:** the plugin database per subject (F-M614): real flush, call in upload **and** download pipeline. **3 checks** in `endpoints`.

**T325:** No silent failure in the title plugin database (F-M615): log, messages, appending at start. **3 checks** in `endpoints`.

**T326:** All stores on both start paths (F-M616): one helper, two calls, no plugin database bypassed. **3 checks** in `endpoints`.

**T327:** Every plugin database helps itself (F-M617): self-help in all five stores. **1 check** in `endpoints`.

**T404:** The source cards sit behind a tab strip (F-M743), in `gui-structure`. **4 checks**. The strip `#SourceTabs` exists, and `subdlSourceTabs` is called after the cards are built. Exactly one card is visible. The `active` card carries a CSS rule that shows it *and* an inline `display`, because a rule alone once kept every card hidden: the tabs were there and no window was. The hidden cards stay in the document, so values, `visibleWhen`, the per-card `Save` and the result line keep working. The first tab opens when the page is drawn. The source tabs carry their own class `subdl-source-tab`, because `subdlShowTab` clears `.subdl-tab-btn` and would otherwise strip their active state.

**T405:** The 'Required' marker in the headings keeps its accent blue (F-M228), in `gui-structure`. **1 check**. `.subdl-required` has its own CSS rule with `color: #00a4dc`, and at least three headings carry the class. The rule had gone missing while the source cards were built, and without it the span falls back to the heading's text colour — the marker read as just another word.

**T406:** A source that cannot take part shows a dead lamp on its tab (F-M744), in `gui-structure`. **3 checks**. The lamp hangs on the tab strip — one per source — and no card carries a state word any more. It reads the endpoint's `participates`, never a second check of the page. Its colour is green when the source takes part and a hollow grey ring when it does not; red stays reserved for destructive and failing states (F-M228).

**T407:** A tab carries an abbreviation of its source (F-M746), in `gui-structure`. **3 checks**. The tab button takes `tabName`, falling back to the display name and then the key. The full name stays in its tooltip. The abbreviation arrives through the source endpoint on its own carrier (`TabName` / `Tab` in the capabilities). The read path carries it through the response mapper as well; without that line the tab falls back to the full name silently, which is exactly what happened the first time. The page holds no list of names of its own, and the row labels of F-M731 stay untouched.

**T408:** A help line with an address (F-M745), in `gui-structure`. **3 checks**. The line is built by the helper that replaces its link word with an anchor made of document nodes. The field mapper carries address and link word through; without those two lines the text stays unlinked, the same silent fallback as in F-M746. The source names address and link word, and the page sets no HTML from it.

