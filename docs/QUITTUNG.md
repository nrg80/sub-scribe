# Die Quittung — eine Regel, ein Feld

Zentrale Übersicht beider Richtungen: [MARKEN.md](MARKEN.md). Diese Seite ist die verbindliche Fassung
für den Upload. Wo ältere Nummern (F-M669, F-M977, F-M1101, F-M1104,
F-M1106, F-M1107, F-M1108, F-M1109, F-M1110) etwas anderes sagen, gilt diese Seite; die Nummern bleiben nur als Geschichte
stehen.

## Die Regel

**Eine Quittung je Folge, Sprache und Quelle.** Nicht je Datei, nicht je Spur, nicht je Hash.

- **Leer** — nicht hochgeladen.
- **Gefüllt** (Zeitpunkt oder Id) — hochgeladen.

Geschrieben wird wie bei den anderen Quellen: **Zeitpunkt und/oder Kennung** — keine Sonderform,
kein eigener Marker, kein Ersatzwert nur damit etwas drinsteht. Liefert die Quelle keine Kennung,
wird die eigene Kennung `own:` mit dem Zeitpunkt geschrieben, wie bisher (F-M488/F-M490).
**Gelesen wird relaxed:** jeder eingetragene Nicht-Ablehnungs-Wert qualifiziert (F-M1220/F-M1221).

Gelesen wird mit demselben Schlüssel, mit dem geschrieben wurde: Folge (Serie, Staffel, Nummer) +
Sprache (+ Variante HI) + Quelle. Es gibt genau **ein** Feld dafür, keinen zweiten Beleg.

## Was daraus folgt

1. **Vor dem Upload fragen, nach dem Upload schreiben.** Beides über den Folgenschlüssel. Kein
   Nachschlagen über Medien-Hash, Datei-Hash oder Trackposition.
2. **Kein Treffer heißt: hochladen.** Ein fehlender Eintrag ist keine Ablehnung.
3. **Zwei Spuren derselben Sprache in einer Folge sind EINE Quittung.** Wer EN in zwei Spuren hat,
   lädt EN einmal hoch — die zweite Spur fragt dieselbe Quittung und findet sie gefüllt.
4. **Fehlt die Zeile, wird sie angelegt** — nicht die Quittung verworfen. Eine Quittung, die nicht
   geschrieben werden kann, ist der Fehler, nicht der Normalfall.
5. **Die Position ist kein Teil des Schlüssels.** Sie hat den Schlüssel am 21.11.2026 (Schema 20)
   gesprengt: eine Quittung je Spur statt je Folge und Sprache, dazu Zeilen ohne Kennung, die nie
   gefunden wurden. Das wird zurückgenommen.
6. **Schreiben bleibt normal, Lesen bleibt relaxed.** Die Quittung wird wie bei den anderen
   Quellen geschrieben — Zeitpunkt und/oder Kennung. Nur das Lesen ist relaxed: ein eingetragener
   Wert gilt, eine leere Zeile oder eine Ablehnung ist keine Quittung (F-M1220/F-M1221).

## Was NICHT dazugehört

- Kein Abgleich gegen alle eigenen Uploads (kostete 18 s je Zeile und fand nie etwas).
- Kein zweiter Beleg an einer anderen Stelle (Datei-Hash, Trackzeile, Pack).
- Keine Ablehnung als Quittung: eine Ablehnung wird gelöscht, nicht gemerkt.
