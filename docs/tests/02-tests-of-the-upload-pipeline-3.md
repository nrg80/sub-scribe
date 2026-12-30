## 2. Tests of the upload pipeline (§3)

**T56:** loose subtitle names resolve through one reader, never through the language mapper (F-M239)

**T68:** A bare episode marker makes the item a series (F-M249, part a)

**T69:** The bare-marker guard rejects release-group suffixes, and the date rule needs text after the date (F-M249, parts a and b)

**T70:** The parser's four new shapes hold, and the library diff is the acceptance (F-M249/F-M250)

**T82:** A media file is rewritten at most once (F-M264)

**T84:** The sweep removes observations but never a verdict (F-M266)

**T166:** A complete season is packable, no matter how much of it sits in the queue (F-M394).

**T167:** Filler material must be uploaded (F-M395).

**T168:** No second pack with the same members, and dead pack rows drop out (F-M396).

**T169:** An `.srt` of SubDL provenance kills the pack (F-M397).

**T170:** Only the `packs` row substantiates a pack (F-M399).

**T171:** The language row establishes the finding (F-M400).

**T172:** "run dry" and one spelling for the mode (F-M401–F-M403).

**T174:** Single upload first, then the season pack. And in the arrival no pack at all (F-M418, F-M420).

**T286:** The cheap header exit (F-M576, F-M88c): the exit stands **before** the stream fetch, asks the mark per source (`IsCompleteFor(earlyHash, quelle, null)`) and `NewestCompletionStamp` delivers the most recent stamp for the loose subtitle question. **1 check** in `endpoints` (245 → 246).

**T287:** The parking of an extraction failure (F-M577): the reason `extraction-failed` stands in the existing plugin database, and the park question (`ExtractRejectIsStale`) takes the track up again after seven days. The **existence check stands before** the writing of the rejection: a missing file is not parked. **2 checks** in `endpoints` (246 → 248).

**T290:** A stored verdict closes the pair (F-M580): `PairIsDecided` asks for a `duplicate-content` verdict on the embedded **or** the loose subtitle row of the pair. The pair question asks this question **before** the source gate, and a stored ruling does not count the counter again. **2 checks** in `endpoints` (250 → 252).

**T291:** The pair question checks only the evidence (F-M581): between `AnyUploadSourceStillWants` and the next member stands neither `QueuedForSource(` nor `SiteLanguage(`. `IrgendeineQuelleHat` exists as its own check piece, and the self-echo branch closes the position as `uploaded` with the holding source's receipt (F-M1225): without evidence the line there reads "no source asks for this pair right now, no verdict written". **2 checks** in `endpoints` (252 → 254).

**T292:** "Duplicate" applies per source (F-M582): `SettleDuplicateContent` sends the candidate without evidence to the chain (`DueForAnotherSource`) as long as one source may take it, and `PairIsDecided` closes only on known origin. **2 checks** in `endpoints` (254 → 256).

**T294:** "Duplicate" applies per source in the pack builder (F-M584): `SpurIstGesperrt` asks the pair question per source on `duplicate-self-echo`, and the pack filler uses it instead of the source-neutral rejection. The header exit F-M541 applies only without an open pair. Since F-M1225 the self-echo position is closed as `uploaded` with the holding source's receipt, so it is terminal by evidence. **2 checks** in `endpoints` (258 → 260).

**T295:** Pack and single no longer exclude each other (F-M585): no `deletePublishedSubtitle` in the pack path, the member rows no longer get a pack id, and the single path skips no pack position. `CoveredByPack` reads the episode list of the `packs` row. **3 checks** in `endpoints` (260 → 263).

**T296:** A source without this language does not count as open (F-M586): `NimmtSprache` as the only place for language × source, the filtering in `AnyUploadSourceStillWants` and `SettleDuplicateContent`, the reason `unsupported-language` and the closing in `PairIsDecided`. **3 checks** in `endpoints`.

**T297:** Sources simultaneously instead of in sequence (F-M587): the chain collects the responsible sources (`zustaendig.Add`) and starts them via `Task.WhenAll` with 0–5 % offset (`versatzMs` from `TransferPauseMs`). It returns one failure per source instead of throwing it, and reads `mySubtitles` only with `maxPages: 1`. **3 checks** in `endpoints` (266 → 269).

**T298:** The SubDL id once at the run end (F-M588): the upload remembers the track instead of resolving it immediately. `ResolveDeferredUploadIdsAsync` fetches **one** list call, enters the ids via `SetDeferredSubdlId`, uses each entry exactly once (creation-time order) and pulls the published list once for what was released. **3 checks** in `endpoints` (269 → 272).

**T299:** The pause hangs on the track (F-M589): the flag is set per candidate, the file flag no longer carries a pause, and it stays at exactly one transfer pause in the path. **3 checks** in `endpoints` (272 → 275). The F-M547 check now asks the track flag.

**T300:** Note immediately and timeout per source (F-M590/F-M1200): the mark is written immediately after the source's answer. A timeout without a set `ct` becomes a failure of that source instead of a run abort; the run no longer ends after three tracks without an answer. **3 checks** in `endpoints` (275 → 278).

**T301:** Timeout per source also in the download (F-M591/F-M1200): the movie path is guarded, and search attempt and main search as well. A real cancellation flies on; the run no longer ends after three items without an answer. **3 checks** in `endpoints` (278 → 281).

**T302:** File fetch and reports guarded against timeout, dead sources stay out (F-M592): the fetch falls back to the next candidate. `MerkeQuelleTot` carries the failed sources for the rest of the run; without a remaining source the run ends, and open reports are deferred. **3 checks** in `endpoints` (281 → 284). Seit **F-M927** trägt die Prüfung die neue Signatur mit (`sofort`), und die Leiter steht in T558.


**T656:** Der Upload loest nur die Warteschlange auf (F-M1074). **2 Pruefungen** in `endpoints`. Die erste verlangt den Warteschlangen-Zweig mit `GetItemById` je Eintrag. Die zweite verlangt, dass der Bibliotheks-Walk nur noch im Zweig ohne Warteschlange steht.

**T659:** Jeder Gegenstand vermisst vier Abschnitte (F-M1077). **2 Pruefungen** in `endpoints`. Die erste verlangt die vier Marken `kopf`, `extraktion`, `versand`, `ende` im Upload-Pfad. Die zweite verlangt, dass die Messung Heap UND gehaltene Zeilen nennt und im Detail-Log steht.

**T660:** Die Taktzeile nennt den Heap vor und nach dem Senden (F-M1078). **2 Pruefungen** in `endpoints`. Die erste verlangt beide Messpunkte um die Quellenaufrufe. Die zweite verlangt, dass die Taktzeile beide Zahlen ausgibt.

**T661:** Die Marken zaehlen zugeteilte Bytes (F-M1079). **2 Pruefungen** in `endpoints`. Die erste verlangt die Zuordnungszahl in der Marke. Die zweite verlangt sie in der Taktzeile, mit der Gegenprobe vor und nach den Quellenaufrufen.

**T662:** Die Taktzeile nennt die Zuordnung je Abschnitt (F-M1080). **2 Pruefungen** in `endpoints`. Die erste verlangt die vier Zuordnungszahlen an den Zeitmarken. Die zweite verlangt, dass die Zeile sie ausgibt.

**T663:** Der Vorlauf nennt die Zuordnung je Paar (F-M1081). **2 Pruefungen** in `endpoints`. Die erste verlangt die Marke um den Vorlaufaufruf. Die zweite verlangt die Zeile mit Dauer, Bytes und Mitgliederzahl.

**T664:** Die Spurzeile nennt die Zuordnung in der Luecke und in der Kette (F-M1082). **2 Pruefungen** in `endpoints`. Die erste verlangt die beiden Messpunkte um die Kette. Die zweite verlangt beide Zahlen in der Zeile.

**T665:** Der Mitgliedspfad nennt seine Zuordnung (F-M1083). **2 Pruefungen** in `endpoints`. Die erste verlangt die Marke vor Spurenliste und Plattenlesen. Die zweite verlangt beide Zeilen.

**T666:** Die Pruefung nennt ihre zwei Kostenschritte (F-M1084). **2 Pruefungen** in `endpoints`. Die erste verlangt beide Marken. Die zweite verlangt beide Zeilen.

**T667:** Der Spracherkenner wird einmal gebaut (F-M1085). **3 Pruefungen** in `endpoints`. Die erste verlangt das statische Feld samt Schloss. Die zweite verlangt, dass `DetectLanguage` keinen neuen Erkenner mehr baut. Die dritte verlangt den einen Aufruf `Detector().Detect`.

**T668:** Der Spracherkenner wird am Laufende freigegeben (F-M1086). **3 Pruefungen** in `endpoints`. Die erste verlangt die Freigabe-Methode. Die zweite verlangt den Aufruf in beiden Laeufen. Die dritte verlangt den Aufruf im `finally` des Seeders.

**T669:** Die teuren Hilfsmittel entstehen einmal (F-M1087), und der Scan nennt seine Zuordnung (F-M1088). **6 Pruefungen** in `endpoints`. Je zwei fuer den geteilten Staffel-Index-Client, das geteilte Zeitmuster und die geteilten subf2m-Muster; die letzten zwei verlangen die Scan-Zeile.

**T670:** Suche und Abruf im Download nennen ihre Bytes (F-M1089). **3 Pruefungen** in `endpoints`. Die erste verlangt die Marke vor der Suchanfrage, die zweite die Zeile danach, die dritte die Zeile nach dem Abruf.

**T671:** Der Staffel-Index wird einmal gelesen (F-M1090). **4 Pruefungen** in `endpoints`. Die erste verlangt den gedeckelten Index, die zweite den Trefferpfad vor dem Lesen, die dritte das Fuellen nach Erfolg, die vierte die Freigabe am Laufende.




**T672:** Der Cachebestand stand in einer eigenen Datenbank (F-M1091). **Aufgegangen in T711**: der Index ist mit F-M1131 zurueckgenommen, die Nummer bleibt fuer die lueckenlose Zaehlung stehen.

**T673:** Der Cache-Index fuehrte die Sprache (F-M1092). **Aufgegangen in T711**: mit dem Index entfaellt die Spalte, die Sprache wird nur noch durchgereicht.

**T674:** Der Cache-Index war von aussen lesbar (F-M1093). **Aufgegangen in T711**: die Diagnosezeile bleibt, sie liest seither das Verzeichnis.

**T711:** Der Cache-Index ist zurueckgenommen (F-M1131). **12 Pruefungen** in `endpoints`. Geprueft wird: die Indexdatei fehlt, kein Code greift mehr auf einen Index zu, Bestand und Groesse kommen aus dem Verzeichnis. Dazu das Feld der Diagnose, das selbst zaehlt und Archive von Tracks am Praefix `track-` trennt. Treffer und atomares Ablegen sind unveraendert, kein `Forget` mehr, der Db-Reset bleibt. Die Sprache wird durchgereicht, aber nicht mehr gefuehrt.

**T675:** Die ZIP-Bytes werden einmal gehalten (F-M1094). **3 Pruefungen** in `endpoints`: der Vorrat ist gedeckelt, der Treffer steht vor dem Plattenzugriff, und die Freigabe raeumt ihn mit ab.

**T676:** Je Inhalt ein Kandidat je Item (F-M1095). **3 Pruefungen** in `endpoints`: die Kandidatenliste wird vor dem Senden gefiltert, der Schluessel ist der Inhalts-Hash, und der zweite Kandidat faellt mit eigener Logzeile heraus.

**T682:** Der Upload-Beleg wird auch ohne Trackposition gefunden (F-M1101). **3 Pruefungen** in `endpoints`: die Skip-Frage prueft zuerst die Position, danach dieselbe Marke als Paar, und der Code kennt keinen zweiten Speicherort fuer dieselbe Quittung.

**T684:** Eine neu angelegte Spurzeile traegt ihre Kennung, bevor eine Marke sie sucht (F-M1104). **3 Pruefungen** in `endpoints`: `MarkTrack` setzt die `TrackId` beim Anlegen, eine vorhandene leere Kennung wird nachgetragen, und Kapitel 03 nennt die Regel.

**T686:** Der Nachlauf löscht abgelehnte Uploads ohne Gegenprobe (F-M1106). **3 Pruefungen** in `endpoints`: der Löschpfad liest keine Kandidatenmenge mehr, markiert keine `DuplicateRemote`-Treffer mehr, und Kapitel 03 nennt die Regel.

**T687:** Die Kennung einer Spurzeile wird nie geaendert (F-M1107). **3 Pruefungen** in `endpoints`: der Reparaturzweig ersetzt die Zeile statt sie zu beschreiben, keine Zuweisung an `existing.TrackId` im Altzeilen-Zweig, und Kapitel 03 nennt die Regel.

**T688:** Die Quittung wird als Paar geschrieben und gelesen (F-M1108). **3 Pruefungen** in `endpoints`: der Schreibpfad faellt auf das Paar zurueck, die Skip-Frage liest die Paar-Marke, und Kapitel 03 nennt die Regel.

**T689:** Die Quittung lebt notfalls am reinen Schluessel (F-M1109). **2 Pruefungen** in `endpoints`: der Schluessel wird gebildet, und ohne Spur- oder Dateizeile wird er als Subjekt geschrieben.

**T690:** Eine ersetzte Spurzeile wird nicht doppelt verfolgt (F-M1110). **1 Pruefung** in `endpoints`: der Ersatzpfad schlaegt die Kennung nach, bevor er eine Instanz anlegt.

**T691:** Die Quittung haengt an der Folge (F-M1111). **2 Pruefungen** in `endpoints`: der Folgenschluessel wird gebildet, und die Skip-Frage liest ihn vor der Dateiebene.

**T713:** Die Ampel zeigt waehrend des Laufs den Lauf (F-M1135). **3 Pruefungen** in `endpoints`. Geprueft wird: der Endpunkt liest den Laufzeitzustand, der Zustand wird je Richtung ueberschrieben, und die Zeile daneben zeigt den Takt statt des alten Grundes.

**T744:** Der Steckbrief einer Staffel ersetzt die Frage an Jellyfin (F-M1175). **6 Pruefungen** in `endpoints`. Geprueft wird: die Tabelle steht als eigene Ablage im Kontext, gelesen wird mit Kopfzeilen statt mit Extraktion. Die Liste traegt Sprache und HI-Merkmal, die Pack-Entscheidung fragt nur Store und Steckbrief. Es faellt kein „kein Pack"-Urteil mehr, und der Steckbrief verfaellt mit der Datei und beim Reset der Staffel.

**T745:** Drei Aussetzer im API-Takt-Fenster legen eine Quelle still (F-M1177/F-M1208). **7 Pruefungen** in `endpoints`: Striche, Fenster und Clients lesen `ExternalApiPacer`; der Laufzeit-Check bestaetigt 62,5 s / 600 s bei 0,5 s Takt bzw. Standardtakt bei 0 s.

**T746:** Jede Folge eines Paares meldet ihren eigenen Verbrauch (F-M1178). **1 Pruefung** in `endpoints`: die Probe nennt Folge, Sprache, MB und das Ergebnis der Folge.

**T747:** Alte Pack-Urteile werden nach der Regeländerung einmal neu geprüft (F-M1179). **1 Prüfung** in `endpoints`: die Urteils-Version steht auf 3.

**T748:** Die Staffel-Urteile tragen keine Regel-Fassung mehr, alte Zeilen mit `|plan=N` passen weiter (F-M1180/F-M1202). **1 Prüfung** in `endpoints`: die Konstante `|plan=4` ist weg, `SeasonVerdictSignature` ist weg, und UploadPipeline/SeasonPackCoordinator uebergeben die nackte Signatur; `PlainSignature` vergleicht beidseitig ohne Zuschlag.

**T749:** Entscheidend sind Pack und Sprache, nicht eine einzelne Spur (F-M1182). **1 Prüfung** in `endpoints`: keine Spur-Absage und keine Positionsprüfung mehr im Füller, die Sprach-Absage steht.

**T750:** Die Marken werden einmal je Scan geladen (F-M1183). **1 Prüfung** in `endpoints`: Index öffnen und schließen sind vorhanden, der Lesezugriff fragt ihn zuerst, und der Index steht vor der Datei-Schleife.

**T751:** Auch die Absagen werden einmal je Scan geladen (F-M1184). **1 Prüfung** in `endpoints`: Index öffnen und schließen vorhanden, `RefusedAtPosition` fragt ihn zuerst, und der Seeder öffnet ihn.

**T752:** Die Zeile „no candidates for […]" nennt die tatsächlich gefragten Sprachen (F-M1185). **1 Prüfung** in `endpoints`.

**T753:** Der wyzie-Aufruf steht mit maskiertem Schlüssel im Log (F-M1186). **1 Prüfung** in `endpoints`.

**T754:** Die wyzie-Adresse entsteht in einer reinen Funktion und ist damit ohne Netz prüfbar (F-M1187). **1 Prüfung** in `endpoints`.

**T755:** Die Sprachen einer Seite gehen in einer Anfrage je Quelle hinaus, die Zuordnung passiert beim Einsortieren (F-M1188). **1 Prüfung** in `endpoints`.

**T756:** subsource.net fragt die Sprachliste in einer Anfrage, nicht je Sprache (F-M1189). **1 Prüfung** in `endpoints`.

**T757:** Ein Titel ohne Arbeit hinterlässt im Seeder keine Zeile (F-M1191). **1 Prüfung** in `endpoints`.

**T758:** Ohne Kennung 1, 7 und 30 Tage warten, dann erst "nie hochgeladen" (F-M1192). **3 Prüfungen** in `endpoints`.

**T759:** Upload-Name im Release-Stil mit Kennung und Sprache, ohne Leerzeichen (F-M1193). **3 Prüfungen** in `endpoints`.

**T760:** Serienname beginnt mit dem Serientitel, Sprache klein (F-M1194). **1 Prüfung** in `endpoints`.

**T761:** Release-Gruppe schließt den Seriennamen ab (F-M1195). **1 Prüfung** in `endpoints`.

**T765:** Pack-ZIP kurz, Pack-Mitglied und Längenschutz (F-M1204/F-M1203). **4 Prüfungen** in `endpoints`.

**T766:** Pack-ZIP kurz, Pack-Mitglied trägt Release-Form, IMDb-ID, Haus-Sprache, SDH und Längenschutz (F-M1204/F-M1203). **11 Prüfungen** in `seasonpack`.

**T767:** Der Upload-Kommentar nennt den vollen Release als letztes Stück, ohne Release bleibt der Text wie bisher (F-M1205). **3 Prüfungen** in `tvsubtitles`: Filmkommentar und Folgenkommentar tragen `Release: <releaseName>`, ein angehängtes `.srt` fällt weg, und der Release steht auch im Kommentar, wenn die Builder ihn mitgeben.

**T762:** Jede Statuskachel hat ihren eigenen Abruf, auch addic7ed und wyzie (F-M1196). **1 Prüfung** in `gui-structure`.

**T764:** Der Regel-Zuschlag am Pack-Urteil ist wieder weg, alte Zeilen passen weiter (F-M1202). **1 Prüfung** in `endpoints`: `PlainSignature` entfernt `|plan=N` und `|fill=N` beim Vergleich, `StillImpossible` und `FassungPasst` benutzen es, und die Schreibstellen uebergeben die nackte Signatur.

**T776:** Upload-Seeder und Pipeline-Kopf verwenden denselben Stream-Snapshot; die Pipeline wiederverwendet ihn im Loop (F-M1218). **2 Pruefungen** in `endpoints`: der Upload-Seeder liest `allSubs` aus `_mediaSourceManager.GetMediaStreams`, nicht aus dem scan-weiten `probe`, und `UploadPipeline` setzt im Loop `allSubs = kopfAlleSubs`.

**T777:** Eine geschlossene Titel-Sperre schliesst jede Position fuer diese Quelle, andere Quellen bleiben offen (F-M1215). **2 Pruefungen** in `endpoints`: `OpenPositionsFor` ist fuer moviesubtitles leer, fuer tvsubtitles steht die Position noch offen; der Check nutzt den Titel-Lock (F-M608/F-M771) und fasst den Absage-Key (subPos=-1) nicht an.

**T784:** Ein Text, der bei dieser Quelle schon hochgeladen ist, schliesst die Spur fuer diese Quelle — unabhaengig von Etikett und Position (F-M1215). **1 Pruefung** in `endpoints`: Spur 0 wird als EST fuer moviesubtitles hochgeladen, Spur 1 traegt denselben Content unter HYE; `IsEmbedTerminalFor` fuer Spur 1 ist fuer moviesubtitles true, fuer Subdl weiter false.

**T785:** Wenn der Titel-Ladder aufgibt, landet die Sperre im `TitleFailureStore` und schliesst jede Position der Quelle (F-M1215). **1 Pruefung** in `endpoints`: analog T777, aber die Sperre wird mit dem Grund des letzten Ladder-Zustands geschrieben; `IsClosed("moviesubtitles", titelId)` ist true und `OpenPositionsFor` ist fuer moviesubtitles leer, fuer tvsubtitles offen.

**T786:** Eine gemerkte Absage `film-source-title-closed` an Position 0 gilt fuer alle Spuren der Datei bei dieser Quelle; dasselbe gilt fuer dateiweite No-ID-Urteile wie `second-source-no-tmdb-id` (F-M1215). **4 Pruefungen** in `endpoints`: die Absage wird mit `SourceRefusalStore.Put` fuer Spur 0 geschrieben; `IsEmbedTerminalFor` ist true fuer Position 1 und 2 derselben Datei und Quelle, false fuer eine andere Quelle. Eine nachtraeglich eingetragene `second-source-no-tmdb-id`-Absage schliesst ebenfalls eine weitere Position der gleichen Datei und Quelle.

**T778:** Die Quittung ist gefuellt, sobald irgendein Nicht-Ablehnungs-Wert eingetragen ist (F-M1220). **10 Pruefungen** in `endpoints`: Zeitstempel, SourceId, UploadId, Fingerprint und MtimeUnix schliessen die Quittung jeweils; eine leere existierende Zeile und eine Ablehnung schliessen nicht. Zusaetzlich: eine gefuellte Episode-Quittung wird von der ersten und von einer zweiten Spur derselben Sprache in derselben Folge gesehen; eine leere Quittung laesst die Spur offen.

**T779:** Die Quittung wird geschrieben wie bei den anderen Quellen — Zeitpunkt und/oder Kennung (F-M1221). **3 Pruefungen** in `endpoints`: Erfolgszweig schreibt Zeitpunkt oder Kennung; ohne Quellenkennung wird `own:` mit Zeitpunkt gepraegt; leerer Aufruf bleibt aus.

**T780:** Die Quittungsbildung ist fuer alle vier Upload-Quellen nachweisbar (F-M1222). **9 Pruefungen** in `endpoints`: SubDL liest `subtitle_id`/`sd_id` bzw. `PackIdOf` und traegt eine echte Kennung, wenn die Antwort sie nennt; tvsubtitles.net, moviesubtitles.org und opensubtitles.com liefern im Erfolgsfall keine Upload-Kennung und bekommen `own:` plus Zeitstempel; fuer keine der vier Quellen bleibt die Quittung leer. Zusaetzlich: die Quittung wird fuer jede der vier Quellen relaxed gelesen (`Mark.IsClosed`), eine gefuellte Episode-Quittung schliesst jede Spur derselben Sprache in derselben Folge.

**T781:** Die Quittung entsteht im Moment des Uploads, nicht am Laufende (F-M1223). **1 Pruefung** in `endpoints`: im Erfolgszweig der Kandidaten-Schleife steht nach dem Markieren `Registry.Flush()`, so dass die Quittung fuer die naechste Spur derselben Sprache in derselben Folge sofort lesbar ist; die echte SubDL-Id wird weiterhin einmal am Laufende nachgetragen (F-M588).

**T782:** Lauf-Gedaechtnis je Item — gleicher Text innerhalb eines Mediums wird nur einmal hochgeladen (F-M1224). **4 Pruefungen** in `endpoints`: das Item-Gedaechtnis wird am Anfang jedes Items geleert. Vor dem Senden wird der Content-Hash geprüft; bei Treffer wird die Spur mit eigener SKIP-Zeile uebersprungen. In beiden Annahmepfaeden — echter Upload und „accepted ohne Kennung" — wird der Hash gemerkt. Der Schluessel ist nur der Content-Hash, so bleiben HI-Varianten getrennt.

**T783:** SelfEcho wird zur geschlossenen Spur — die Quittung der haltenden Quelle wird auf die Position kopiert (F-M1225). **6 Pruefungen** in `endpoints`: `UploadPipeline` enthaelt eine Hilfsmethode, die `HoldingSourceAndMark` aufruft und die Quittung als `Uploaded` ueber `MarkEmbed`/`MarkSidecar` schreibt; die drei frueheren `Rejected/SelfEcho`-Schreibstellen rufen sie auf. `ContentHashRegistry.HoldingSourceAndMark` liest fuer jede Upload-Quelle zuerst die Positions- und dann die Paar-Quittung. Eine alte `SelfEcho`-Zeile wird von `ClearVerdictsWithoutEvidence` nicht geloescht, solange eine Quelle das Paar haelt; `DuplicateContent` ohne Herkunft wird weiter entfernt. Das Kopieren der Quittung schliesst die SelfEcho-Position terminal.
