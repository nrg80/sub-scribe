## 13. Tests of logging, status and transparency (§15)

**T26:** The counters live in the database, reset with it, and are adopted from the XML exactly once (F-M207)

**T28:** A run that leaves on an exception tears its watchdog down (F-M209)

**T34:** The reject counters, download and upload, persist, reset with the volume counters and render as numbers (F-M218). The type and year counters were withdrawn on and must NOT reappear in any carrier.

**T40:** A `Normal` run counts exactly like a `Debug` run (F-M225)

**T41:** Every plugin line carries its level marker at every setting (F-M226)

**T62:** One message produces exactly one log line at every level (F-M245)

**T65:** A dry run contributes nothing to any of the six counters (F-M247)

**T72:** Every discarded candidate and stream is named with its reason (F-M255)

**T80:** A media container rewrite is reported at `Normal`, the per-track detail at `Verbose` (F-M262)

**T83:** The stored last-run rows survive a restart and are read from the database (F-M265)

**T85:** The waiting row reports the cycle's fate in the right colour (F-M267/F-M268)

**T86:** The refresh detail line names a rebuild fallback without turning the light red (F-M269)

**T87:** The configuration page's structure and wiring hold without a host (F-M270–F-M273)

**T96:** Every path that fetches and then discards a candidate increments the reject counter, the count reconciles with the day's spend (requests = saved + rejected), and both the download and the upload run line print it (F-M286)

**T102:** An arrival cycle updates the Download, Upload and Seeder rows together. Each direction's row carries that cycle's fate: green on work done, yellow on a quota stop, red on a failure. A direction that is switched off is recorded grey/`disabled` rather than green. A scheduled cycle leaves the arrival path out of it entirely (F-M289)

**T103:** With no library selected, a seed step leaves a grey `skipped`/"no libraries selected" seeder row, logs `No libraries selected — seeder not started`, holds no run lock and does not walk the library, neither on a scheduled run nor on an arrival (F-M290)

**T106:** A Jellyfin restart during a run records `ok`/"restart" for the affected worker, not `cancelled`/"user stop". No stop marker exists, so neither the task catch nor the in-cycle path reports a user stop, and both directions keep their own fate. A real stop through the endpoint still records `cancelled`/"user stop" for the direction it names (F-M293)

**T107:** Every worker holding a pending deferred fire shows a yellow `defer` lamp and its own line under the Workers list naming the worker, its stored cause and the moment the fire is due. The fire overrides `ok` AND `cancelled` — a direction with a pending fire is never shown as cancelled — while `failed` and `run` are left alone. The line is gated on the fire alone, so it survives a restart and disappears once the fire is consumed. The seeder never appears (F-M294)

**T158:** Off and manual are named on the status line (F-M352).

**T603:** Die Download-Zeilen zeigen files/subs (F-M982), in `statefile`. **4 Prüfungen**. Die Statistik-Zeile trägt die Sub-Zahl neben der Datei-Zahl, der Lauf reicht beide weiter, die API liefert beide (auch live), und die Seite schreibt „Single subtitles downloaded (files/subs)" / „Season packs downloaded (files/subs)" und rechnet den Wert aus beiden Zahlen.

**T604:** Ein Voll-Reset lässt keinen Bestand zurück (F-M983), in `statefile`. **3 Prüfungen**. Der Voll-Reset löscht die Mess-Ablage des Tonabgleichs, löscht `purged-items.json` und die Warteschlangendatei (statt sie umzubenennen), und die Ablage bietet dafür einen eigenen Löschweg — `PruneFile` räumt nur Abgelaufenes.

**T605:** Wer eine Richtungszeile öffnet, schließt sie auch (F-M984), in `endpoints`. **3 Prüfungen**. Der Lauf merkt sich das Öffnen; der Schließer schreibt auch ohne eigenen Ergebnis-Satz; der Merker fällt beim Schließen.

**T606:** Auch die Upload-Pack-Zeile nennt files/subs (F-M985), in `statefile`. **2 Prüfungen**. Die Zeile trägt Datei- und Sub-Zahl, und die Seite rechnet sie als `files/subs`.

**T607:** Statistik frisch gelesen und sofort geschrieben (F-M986), in `statefile`. **3 Prüfungen**. Lesen/Schreiben gehen an der Zeilenkopie vorbei, Zähler und Reset schieben sofort, und der Lauf protokolliert Zuwachs und neuen Stand.

**T608:** F-M958 gilt auch für den laufenden Lauf (F-M987), in `endpoints`. **2 Prüfungen**. Die laufende Anzeige liest dieselben Statistik-Zahlen wie der gespeicherte Zuwachs, und verworfen bleibt die Teilmenge der geladenen.

**T609:** Ein Download ist der Abruf (F-M988), in `endpoints`. **3 Prüfungen**. Die Antwort aus dem Archiv-Cache zählt nicht, die Untertitel werden aus den Bytes gezählt, und die Begriffe stehen in `docs/TERMS.md`.

**T611:** Jeder Cache-Zugriff protokolliert auf Debug (F-M990), in `endpoints`. **3 Prüfungen**. Datei-Cache und Antwort-Ablage lesen/schreiben/entfernen mit eigener Zeile, der Klang-Speicher ebenso, und keine dieser Zeilen steht auf `Normal`.

**T614:** Ein gelieferter Behaelter wird geoeffnet, ein Einzelkoerper zaehlt die Quelle (F-M1029), in `endpoints`. **1 Pruefung**. Die Zaehlung steht vor der Frage, ob der Abruf ein Staffelpack ist; `LooksLikeZip` entscheidet, ob der Koerper oder die Quellenangabe die Zahl liefert.

**T615:** Was abgegeben wird, entscheidet die Zahl (F-M1030), in `endpoints`. **4 Pruefungen**. Ein abgegebener Zip mit zehn Eintraegen zaehlt zehn Untertitel, ein Auftrag ohne Koerper zaehlt seine Mitglieder mit Inhalt (und nie null), ein Einzelkoerper mit zwei Fassungen zaehlt zwei gegen eins beim einzelnen SRT, und der Koordinator ruft die Funktion statt `ordered.Count` zu buchen.

**T616:** Die Statistik fuehrt eine Volumen-Zeile je Richtung (F-M1031), in `gui-structure`. **3 Pruefungen**. Es gibt keine eigene Pack-Zeile mehr in der Seite, und die Download- wie die Upload-Zeile tragen Einzel und Behaelter in Datei- und Untertitelzahl.

**T619:** Jede Zaehlzeile nennt den Absender (F-M1034), in `endpoints`. **1 Pruefung**. `pack counted`, `single counted` und `container fetched` tragen `from <Provider>`.

**T742:** Der Scan zaehlt nach, was der Speicher getan hat (F-M1172), in `endpoints`. **4 Pruefungen**. Der Zaehler kennt Stellenzugriffe, Tabellen-Vollstaende, Speichersuchen und Projektionen; er wird an allen vier Stellen gefuehrt; die Scan-Zeile nennt Medienhash, Quellenpruefung und die Speichersumme; sie geht auf Debug-Ebene mit Marker hinaus.

**T620:** Ein Abbruch von innen ist kein Nutzer-Stopp (F-M1036), in `endpoints`. **2 Pruefungen**. Upload und Download greifen nur bei wirklich abgebrochenem Nutzer-Token, melden sonst den Grund und setzen `TimedOut` statt `StopRequested`.

**T621:** Der oshash-Aufraeumer nennt seinen Bestand (F-M1037), in `endpoints`. **2 Pruefungen**. Die Debug-Zeilen fuer Bestand und Grund sind vorhanden, und der Refresh gibt dem Aufraeumer seinen Logger mit.

**T679:** Jede Ampel einzeln (F-M1098). **3 Pruefungen** in `endpoints`: der Endpunkt kennt `only`, er fragt genau eine Quelle (bzw. `tmdb`/`directories`), und die Seite feuert einen Abruf je Quelle statt eines Gesamtaufrufs.

**T680:** Die Ampeln als Strom (F-M1099). **3 Pruefungen** in `endpoints`: der Endpunkt schreibt NDJSON mit Flush je Zeile, die Seite liest den Strom und faellt ohne `ReadableStream` auf die Einzelabrufe zurueck.

**T681:** Einzeldateien und Pakete in der Schlusszeile (F-M1100). **2 Pruefungen** in `endpoints`: die Download-Zeile nennt "single file(s)", die Statistikzeile trennt "singles:" und "packs:".

**T716:** Der Bibliotheksname steht in beiden Schreibweisen (F-M1138). **2 Pruefungen** in `endpoints`: die Seite liest `LibraryName`/`libraryName`/`Path`/`path`, und der Strom schreibt nachweislich camelCase (`JsonSerializerDefaults.Web`).

**T717:** wyzie wird einmal je Titel gefragt, die Sprachen reisen mit (F-M1139). **4 Pruefungen** in `endpoints`: der Motor baut eine komma-getrennte Liste statt einer Sprache je Aufruf, die Staffelfrage traegt dieselbe Liste, der Client haengt `&language=` an, wenn eine Liste vorliegt, und die Treffer werden zusaetzlich lokal ueber `WyzieLanguages.FromSite` nach Haussprache gesiebt.

**T718:** Das Reset-Datum am Kontinentbalken traegt das Seitenformat (F-M1140). **2 Pruefungen** in `endpoints`: die Zeile baut ihr Datum mit `toLocaleDateString('en-US', …)`, und die alte Punktform kommt im Code nicht mehr vor.

**T683:** Die Seite malt beide Schreibweisen der Statuszeile (F-M1102). **3 Pruefungen** in `gui-structure`: `malen` liest `Light` und `light`, die Verzeichnisliste ebenso, und der Strompfad ruft dieselbe Malfunktion.

**T685:** Jede Statuszeile malt zuerst ihren eigenen Abruf (F-M1105). **3 Pruefungen** in `gui-structure`: `subdlLoadStatus` ruft `einzeln()` auf, bevor der Strom geöffnet wird; der Strom-Zweig hat keinen Rückfall mehr auf `einzeln()`; und `einzeln` fragt jede der acht Quellen einzeln ab.

**T719:** wyzie fragt beide HI-Seiten in einer Anfrage (F-M1141). **3 Pruefungen** in `endpoints`: der Motor setzt `SearchSweepsBothHiSides`, er siebt die gewuenschte Seite je Treffer heraus, und der Cache gibt bei diesem Schalter kein HI-Merkmal weiter.

**T720:** Seriennummer je Serie gemerkt statt je Datei (F-M1142). **6 Pruefungen** in `endpoints`: der Schluessel nennt Name und Jahr, Treffer und Fehlschlaege werden unterschiedlich lange gehalten, alle drei betroffenen Quellen lesen und schreiben den Speicher, und Schreib- und Leseform stimmen bei tvst und mst ueberein (bei addic7ed traegt der Wert die Art, `show|122`).

**T721:** Staffelfrage bei wyzie.io und kein Pro-Kennzeichen an der Karte (F-M1143/F-M1144). **4 Pruefungen** in `endpoints`: der Schalter ist der gemeinsame Packs-Schalter, die Staffelfrage geht an `/search/season` je Sprache, der Client liest `results` und `pending`, und ein Pro-Kennzeichen steht weder an der Karte noch im Vertrag.

**T722:** addic7ed-Staffelseite im Regal (F-M1145). **3 Pruefungen** in `endpoints`: der Regalplatz ist eigener Art, der Schluessel nennt Serie, Staffel und Sprache mit einer Stunde Lebensdauer, und ein Treffer steht im Trace und an der Antwort.

**T723:** Ein Fehlschlag wird nicht sofort neu gefragt (F-M1146). **2 Pruefungen** in `endpoints`: das Regal unterscheidet einen frischen leeren Wert von einer offenen Frage, und tvst wie mst respektieren ihn.

**T724:** Die Upload-Pruefung liest den gemerkten Film (F-M1147). **1 Pruefung** in `endpoints`: die Nummer aus dem Regal wird vor der Suche genommen, ein Fehlschlag aber nicht.

**T725:** Die Serienliste von tvst liegt eine Stunde im Regal (F-M1148). **1 Pruefung** in `endpoints`: Schluessel, Lebensdauer und beide Regalwege stehen im Client.

**T726:** Die Filmlisten von mst liegen eine Stunde im Regal (F-M1149). **1 Pruefung** in `endpoints`: Schluessel, Lebensdauer, Ablage als geparste Liste und alle drei Listenwege.

**T727:** Die Buchstabenliste geht der Suche voran (F-M1150). **2 Pruefungen** in `endpoints`: die Liste wird vor der Suche gefragt (Artikel hinter dem Komma), und ein Nichttreffer wird nicht als Abwesenheit gelesen.

**T728:** Die Jahresliste der Serien wird gelesen (F-M1151). **4 Pruefungen** in `tvsubtitles` gegen die echte Seite (`fixtures/tvshows.html`, 600.160 Bytes): Umfang, die Jahre von Malcolm in the Middle, ein brauchbares Startjahr je Zeile, und eine Serie mit einem Jahr statt einer Spanne.

**T729:** Gleicher Inhalt wird nicht ein zweites Mal geschrieben (F-M1152). **3 Pruefungen** in `endpoints`: die Pruefung steht vor dem Schreiben, verglichen wird der Inhalts-Hash, und die reservierten Originale (51+) zaehlen nicht als Kopie.

**T730:** Kein reserviertes Original, das die Korrektur nur wiederholt (F-M1153). **3 Pruefungen** in `endpoints`: der Verzicht ist der Zweig vor dem Schreiben, verglichen wird der Inhalts-Hash, und die HI-Variante folgt derselben Regel.

**T731:** Ein Regal greift nur, wenn jeder Leser denselben Weg nimmt (F-M1157). **3 Pruefungen** in `endpoints`: der tvst-Sprachbericht ruft `SeasonHtmlAsync` und holt die Staffelseite nicht mehr selbst; mst fragt und fuellt `page:msub:movie`; f2m fragt und fuellt `page:subf2m:entries`.

**T732:** Ein Name, den die Quelle nie sieht, faellt aus dem Schluessel (F-M1158). **3 Pruefungen** in `endpoints`: `KeyOf` laesst den Namen bei `SearchesByName = false` und vorhandener Kennung fallen, die Huelle reicht den Schalter der Quelle durch, und subdl steht auf `SearchesByName = false`.

**T735:** wyzie-Reset-Ping (F-M1161). **4 Pruefungen** in `endpoints`. Die Engine hat `ResetPingAsync` und schreibt den Vermerk vor der Anfrage. Ohne Schluessel geht nichts hinaus. Der Scheduler rechnet den Termin als Fensterbeginn plus 5 bis 10 Minuten und merkt sich den Tag.

**T736:** Ein Tor fuer jede HTML-Seite (F-M1162). **5 Pruefungen** in `endpoints`. Das Tor `page:html` hat eine einheitliche Frist von 60 Minuten. Der Schluessel laesst den Versionsstempel weg. Alle fuenf HTML-Quellen rufen `HtmlShelf.GetAsync` und geben ihren Logger mit — sonst bliebe ihr Seitenverkehr unsichtbar. Neben dem Tor steht kein privates Seitenregal mehr.

**T737:** Der Ist-Stand des Regals in jedem Lauf (F-M1163). **3 Pruefungen** in `endpoints`. Die Zeile `held by scope` existiert mit Zeilensumme, Dateigroesse und Deckel. Sie laeuft auf Debug. Sie steht vor der Abbruchpruefung des Zaehlers und erscheint damit auch in einer Stunde ohne Anfragen.

**T738:** Der Balken zeigt die Wahrheit seines eigenen Topfes (F-M1164). **3 Pruefungen** in `endpoints`: `SourceQuotaAnswer` traegt eine Balkenzeile `BarRow`, die leere Stunde gibt dem Tagesbalken seine eigenen Zahlen statt Urteil und Frist der Stunde, und der Quotendienst baut die Reihe aus `BarRow`.

**T739:** Eine lose Datei ist kein eigener Kandidat, sobald der Bestand sie als Fund kennt (F-M1167/F-M1168). **3 Pruefungen** in `endpoints`: das Tor fragt Herkunft **oder** Fund-Spur, die alte Herkunft-only-Abfrage steht nicht mehr im Code, und `HasFindTrace` zaehlt nur `downloaded` und `rejected` — eine Upload-Quittung entscheidet keine fremde Quelle.

**T734:** Recovery-Fire-Schalter entfallen; Deckel 0 bedeutet kein Feuer des Topfes (F-M1213 Nachtrag 5). **8 Pruefungen** in `endpoints`. Die alten Konfigurationsfelder `DownloadRecoveryFireEnabled` / `UploadRecoveryFireEnabled` bleiben als `Obsolete`-Altfelder erhalten, und ein gespeichertes `false` wird beim Start in 0-Deckel migriert. `RecoveryFiresEnabled` beantwortet sich aus den Deckeln. Tag- und Stundenzweig stellen bei Deckel 0 kein neues Feuer. Ein noch gestelltes Feuer wird verworfen, wenn beide Deckel 0 sind. Die Oberflaeche zeigt die Schalter nicht mehr.
