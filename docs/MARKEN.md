# Die Marken — eine Stelle für beide Richtungen

Diese Seite ist die zentrale Fassung für die Frage „was merkt sich das Plugin, und was macht es beim
nächsten Lauf damit". Sie gilt für **Download und Upload**. Wo eine ältere Nummer etwas anderes sagt,
gilt diese Seite; die Nummern bleiben als Geschichte stehen.

## 1. Die Upload-Quittung

**Eine Quittung je Folge, Sprache und Quelle.** Leer = nicht hochgeladen, gefüllt = hochgeladen.
**Geschrieben wird wie bei den anderen Quellen** — Zeitpunkt und/oder Kennung; liefert die Quelle
keine Kennung, wird die eigene Kennung `own:` mit dem Zeitpunkt geschrieben (F-M488/F-M490).
**Gelesen wird relaxed** — jeder eingetragene Nicht-Ablehnungs-Wert qualifiziert; eine leere Zeile
oder eine Ablehnung ist keine Quittung (F-M1220/F-M1221).
**Der Zeitpunkt steht mit der Annahme, die echte Kennung wird nachgetragen** — die Quittung wird
sofort nach dem erfolgreichen Markieren geflusht, bevor der nächste Kandidat geprüft wird
(F-M1223). **Innerhalb eines Items merkt sich der Lauf die bereits akzeptierten Content-Hashes;**
eine spätere Spur mit identischem Text bekommt dieselbe Quittung kopiert und überspringt den
Netzaufruf (F-M1224). Zwei verschiedene Übersetzungen derselben Sprache bleiben zwei
berechtigte Einträge — der Schlüssel ist der Text-Hash, nicht die Sprache.

Gelesen wird mit demselben Schlüssel, mit dem geschrieben wird: `e:<IMDb>|<Staffel>x<Nummer>|<Variante>|<Sprache>`.
Ausführlich: [QUITTUNG.md](QUITTUNG.md) und der Einzelupload in [SINGLE-UPLOAD.md](SINGLE-UPLOAD.md).

## 2. Die Download-Marke

Ein Abruf, der geschrieben wurde, ist eine **Seitenwagen-Zeile** mit Status `downloaded`, geschlüsselt
über den **Inhalts-Hash** des Untertitels (`ContentHashRegistry.MarkDownloaded`). Sie sagt: diesen Text
gibt es auf der Platte.

- **Gelesen** wird sie über denselben Inhalts-Hash — vor jedem Abruf, und beim Hochladen (was wir selbst
  geholt haben, gilt als bekannt und wird nicht zurückgeschickt).
- **Ein Treffer heißt: nicht noch einmal holen.** Sie ist kein Urteil über die Folge, nur über den Text.
- Sie verschwindet nicht, wenn die Datei gelöscht wird — der Text bleibt bekannt (F-M200).

## 3. Wann ein Kandidat verbrannt ist

Ein Kandidat wird **erst geprüft, dann gezählt**:

1. Er wird geholt (ein Abruf, ein Budgetposten) und durch die Tore geschickt: Fit, Qualität, Sprachprobe.
2. Fällt er durch, kostet er einen von **drei** Fit-Versuchen (`DownloadQaRetryLimit`, Vorgabe 3; F-M318).
3. Ist die Grenze erreicht, wird er als **verbrannt** gemerkt — geschlüsselt über Datei + Quelle +
   Kennung des Kandidaten (`QaFailTracker`, F-M200). Er wird **nie wieder geholt**, auch nicht im
   nächsten Lauf.
4. Ein Paket, dessen Dateien alle durchgefallen sind, wird als Ganzes verbrannt (F-M387).

Verbrannt heißt **nicht**: die Folge ist erledigt. Das Paar bleibt fällig, der nächste Lauf sucht einen
**anderen** Kandidaten.

## 4. Wie oft gefragt wird, wann pausiert wird

- **Je Kandidat:** höchstens drei Fit-Versuche, dann verbrannt (siehe 3).
- **Je Quelle und Lauf:** drei **Striche**, wenn sie nicht antwortet (F-M927). Strich 1 und 2: sie behält
  ihren Platz. Strich 3: sie verlässt den Lauf und setzt ein Stundenfeuer (F-M898). Die drei Striche
  müssen innerhalb des Strike-Fensters liegen — das Fenster ist **1200 × API-Takt**, bei der Vorgabe
  von 0,5 s also **600 s** (F-M1208). Liegt der Fensterbeginn länger zurück, beginnt die Leiter von vorn.
- **Sofort aus dem Lauf** nimmt nur eine Quelle, die ihr Kontingent bestätigt aufgebraucht hat, sich
  selbst pausiert meldet oder deren Schlüssel abgelehnt wird — ohne Strich (F-M592, F-M829, F-M835).
- **Kein Kontingent, aber Stille:** Vor dem Stricheverteilen wird das Abruf-Kontingent gelesen. Steht dort
  `Spent` oder `Paused`, ist die Quelle für den Rest des Laufs draußen, ohne Strich, und ein genannter
  Termin wird zum Wiederanlauf-Feuer (F-M941).

## 5. Das Wiederanlauf-Feuer fragt nur die schuldigen Engines

Ein Feuer, das eine Quelle wegen ihres Kontingents anfordert, trägt **ihre Kennung** mit (F-M897). Der
Lauf, der daraufhin startet, fragt **nur diese Quellen** — im Log: `run scope: {Sources} only — the
engines that ran into their quota (F-M897)`. Der Umfang gilt für genau einen Lauf und ist danach
verbraucht. Ein Feuer ohne Kennung (z. B. nach einer reinen Sperre) ist richtungsweit.

## 6. Das Licht in der Oberfläche

Die Zeilen im Status-Reiter heißen **Licht** (früher „Ampel"):

- **Jede Zeile malt ihre eigene Antwort.** Sie fragt selbst und färbt sich selbst; der laufende Strom
  färbt nur nach (F-M1105). Ein hängender Strom lässt keine Zeile auf „Checking…" stehen.
- **Gefragt wird parallel**, jede Quelle mit eigenem Zeitlimit — eine lahme färbt die anderen nicht rot
  (F-M1041).
- **Eine Zeile, ein Zustand, ein Wort.** Keine Systemmeldung in voller Länge; lange Meldungen gehen durch
  die Kurzform (F-M851).
- **Farbe:** grün = erreichbar, gelb = vorübergehend (z. B. `defer`), rot = Fehler. Rot ist für
  zerstörende und fehlgeschlagene Zustände reserviert (F-M228).

## Was NICHT dazugehört

- Kein zweiter Beleg an anderer Stelle (Datei-Hash, Trackposition, Pack) für dieselbe Frage.
- Kein Abgleich gegen alle eigenen Uploads.
- Keine Ablehnung als Quittung: eine Ablehnung wird gelöscht, nicht gemerkt.
