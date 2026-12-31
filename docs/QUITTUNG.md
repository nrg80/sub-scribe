# Die Quittung — eine Regel, ein Feld

Zentrale Übersicht beider Richtungen: [MARKEN.md](MARKEN.md). Diese Seite ist die verbindliche Fassung
für den Upload. Wo ältere Nummern (ST-19, UP-42, UP-43, UP-44,
UP-52, UP-44, UP-42, UP-44, UP-44) etwas anderes sagen, gilt diese Seite; die Nummern bleiben nur als Geschichte
stehen.

## Die Regel

**Eine Quittung je Folge, Sprache und Quelle.** Nicht je Datei, nicht je Spur, nicht je Hash.

- **Leer** — nicht hochgeladen.
- **Gefüllt** (Zeitpunkt oder Id) — hochgeladen.

Geschrieben wird wie bei den anderen Quellen: **Zeitpunkt und/oder Kennung** — keine Sonderform,
kein eigener Marker, kein Ersatzwert nur damit etwas drinsteht. Liefert die Quelle keine Kennung,
wird die eigene Kennung `own:` mit dem Zeitpunkt geschrieben, wie bisher (TM-12/TM-13).
**Gelesen wird relaxed:** jeder eingetragene Nicht-Ablehnungs-Wert qualifiziert (UP-42/UP-42).
**Die Reihenfolge:** der Zeitpunkt der Annahme wird direkt nach dem erfolgreichen Markieren in den
Store geschrieben (`Registry.Flush()` in `UploadPipeline.cs:3069`). Bis 12.4.4.30 hielt der
Laufende-Batch der Pipeline (ST-16) die Zeile bis zum Laufende fest. Eine zweite Spur derselben
Sprache im selben Item fand die Quittung nicht und lud erneut hoch. Die echte SubDL-Id
und andere nachträgliche Kennungen werden weiterhin einmal am Laufende nachgetragen.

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
   Quellen geschrieben — Zeitpunkt und/oder Kennung, der Zeitpunkt mit der Annahme, die Kennung
   nachgetragen (UP-42). Nur das Lesen ist relaxed: ein eingetragener Wert gilt, eine leere Zeile
   oder eine Ablehnung ist keine Quittung (UP-42/UP-42).

## Je Quelle (UP-42)

| Quelle | Was die Quelle liefert | Was in der Quittung steht | Ort | Gelesen |
| --- | --- | --- | --- | --- |
| SubDL | `subtitle_id` / `sd_id` aus der Upload-Antwort, falls vorhanden; sonst keine Kennung | echte Kennung oder `own:` + Zeitpunkt | `ScribeApiClient.UploadSubtitleAsync`/`PackIdOf` → `SubdlEngine.Translate` → `UploadPipeline.MarkOf` | relaxed |
| tvsubtitles.net | HTTP 200 + Text, aber **keine** Upload-Kennung | `own:` + Zeitpunkt | `TvSubtitlesUploadResult` → `TvstEngine.Translate` → `UploadPipeline.MarkOf` | relaxed |
| moviesubtitles.org | HTTP 200 + Text, aber **keine** Upload-Kennung | `own:` + Zeitpunkt | `MovieSubtitlesUploadResult` → `MsubEngine.Translate` → `UploadPipeline.MarkOf` | relaxed |
| opensubtitles.com | HTTP 200/201/409 + Grundtext, aber **keine** Upload-Kennung | `own:` + Zeitpunkt | `OsUploadResult` → `OsEngine.Translate` → `UploadPipeline.MarkSourceUploadNow` | relaxed |

Alle vier Quellen schreiben also eine Quittung; bei fehlender Kennung wird die eigene `own:`-Kennung mit demselben Zeitstempel verwendet (TM-12/TM-13). SubDL ist der einzige Fall, der regelmäßig eine echte Kennung zurückliefern kann.

**Gelesen wird für alle vier Quellen auf dieselbe Weise:** `Mark.IsClosed` in `Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs:1837`. Jeder eingetragene Nicht-Ablehnungs-Wert (Zeitstempel, SourceId, UploadId, Fingerprint oder MtimeUnix) qualifiziert; eine leere Zeile oder eine Ablehnung ist keine Quittung. Es gibt keinen Sonderweg je Engine und keine Formatprüfung, die eine Quelle anders lesen würde als die anderen — der Upload-Gate sowie jede Lesestelle gehen über `SourceStore.TrackMarkAt`/`TrackMark` → `MarkOf` → `Mark.IsClosed`.

**UP-41:** Innerhalb eines Laufs merkt sich die Pipeline je Item (je Mediendatei) die Content-Hashes, die sie schon angenommen hat. Eine spätere Spur desselben Items mit identischem Text bekommt dieselbe Quittung kopiert und überspringt den Netzaufruf. Für den nächsten Lauf bleibt der Store die alleinige Wahrheit; das Item-Gedächtnis ist nur eine Abkürzung innerhalb eines Laufs.
Beleg Bench 12.4.4.32 auf `Buddy.2026`: 6 Uploads, 1 `SKIP` (`already-uploaded:moviesubtitles+subdl … FR (registry gate)`); auf der Gegenseite 3 offene Einreichungen = 1× French, 2× English — jeder Text genau einmal.

**UP-43:** SelfEcho ist keine Ablehnung. Wenn dieselbe (Sprache, Variante) bereits von einer Quelle gehalten wird, wird deren Quittung auf die eigene Position kopiert und als `uploaded` geschrieben — damit ist die Position terminal und hat einen nachweisbaren Beleg. Alte `duplicate-self-echo`-Zeilen bleiben nur stehen, solange eine Quelle das Paar hält; sonst fallen sie wie bisher unter ST-02.

## Drei Zustände je Quelle — hochgeladen, abgelehnt, pausiert

Für jede Quelle gibt es drei Zustände, und sie liegen in drei Speichern mit verschiedener Reichweite:

- **hochgeladen** — die Quittung (dieses Feld), je Folge, Sprache und Quelle.
- **abgelehnt** — `SourceRefusalStore`, Schlüssel Medien-Hash + Position + Sprache + Quelle; gilt für
  immer, bis ein Erfolg oder geänderter Text sie löst. Jede substanzielle Absage schließt die ganze
  Datei für diese Quelle, Grund egal (UP-40).
- **pausiert** — `TitleFailureStore`, Schlüssel Quelle + Titel, mit Stufe und Fälligkeit (5/30/90
  Tage; 12/50/156 Stunden, wenn die Seite den Titel ohne Kennung angelegt hat).

Die Pause hängt am Titel (alle Spuren, alle Sprachen), Quittung und Absage an der Spur. **Eine Pause
schreibt keine Absage:** sie ist in diesem Durchgang nur ein Skip, die Datei bleibt für diese Quelle
offen und kommt nach Ablauf der Pause wieder auf die Liste, wo der Lauf erneut fragt. Stand die
Pause fälschlich im Absage-Speicher, war die Datei endgültig zu und die Wartezeit lief leer (UP-40).

## Was NICHT dazugehört

- Kein Abgleich gegen alle eigenen Uploads (kostete 18 s je Zeile und fand nie etwas).
- Kein zweiter Beleg an einer anderen Stelle (Datei-Hash, Trackzeile, Pack).
- Keine Ablehnung als Quittung: eine Ablehnung wird gelöscht, nicht gemerkt.
