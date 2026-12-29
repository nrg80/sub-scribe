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
**Die Reihenfolge:** der Zeitpunkt der Annahme wird direkt nach dem erfolgreichen Markieren in den
Store geschrieben (`Registry.Flush()` in `UploadPipeline.cs:3069`). Bis 12.4.4.30 hielt der
Laufende-Batch der Pipeline (F-M602) die Zeile bis zum Laufende fest. Eine zweite Spur derselben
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
   nachgetragen (F-M1223). Nur das Lesen ist relaxed: ein eingetragener Wert gilt, eine leere Zeile
   oder eine Ablehnung ist keine Quittung (F-M1220/F-M1221).

## Je Quelle (F-M1222)

| Quelle | Was die Quelle liefert | Was in der Quittung steht | Ort | Gelesen |
| --- | --- | --- | --- | --- |
| SubDL | `subtitle_id` / `sd_id` aus der Upload-Antwort, falls vorhanden; sonst keine Kennung | echte Kennung oder `own:` + Zeitpunkt | `ScribeApiClient.UploadSubtitleAsync`/`PackIdOf` → `SubdlEngine.Translate` → `UploadPipeline.MarkOf` | relaxed |
| tvsubtitles.net | HTTP 200 + Text, aber **keine** Upload-Kennung | `own:` + Zeitpunkt | `TvSubtitlesUploadResult` → `TvstEngine.Translate` → `UploadPipeline.MarkOf` | relaxed |
| moviesubtitles.org | HTTP 200 + Text, aber **keine** Upload-Kennung | `own:` + Zeitpunkt | `MovieSubtitlesUploadResult` → `MsubEngine.Translate` → `UploadPipeline.MarkOf` | relaxed |
| opensubtitles.com | HTTP 200/201/409 + Grundtext, aber **keine** Upload-Kennung | `own:` + Zeitpunkt | `OsUploadResult` → `OsEngine.Translate` → `UploadPipeline.MarkSourceUploadNow` | relaxed |

Alle vier Quellen schreiben also eine Quittung; bei fehlender Kennung wird die eigene `own:`-Kennung mit demselben Zeitstempel verwendet (F-M488/F-M490). SubDL ist der einzige Fall, der regelmäßig eine echte Kennung zurückliefern kann.

**Gelesen wird für alle vier Quellen auf dieselbe Weise:** `Mark.IsClosed` in `Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs:1837`. Jeder eingetragene Nicht-Ablehnungs-Wert (Zeitstempel, SourceId, UploadId, Fingerprint oder MtimeUnix) qualifiziert; eine leere Zeile oder eine Ablehnung ist keine Quittung. Es gibt keinen Sonderweg je Engine und keine Formatprüfung, die eine Quelle anders lesen würde als die anderen — der Upload-Gate sowie jede Lesestelle gehen über `SourceStore.TrackMarkAt`/`TrackMark` → `MarkOf` → `Mark.IsClosed`.

**F-M1224:** Innerhalb eines Laufs merkt sich die Pipeline je Item (je Mediendatei) die Content-Hashes, die sie schon angenommen hat. Eine spätere Spur desselben Items mit identischem Text bekommt dieselbe Quittung kopiert und überspringt den Netzaufruf. Für den nächsten Lauf bleibt der Store die alleinige Wahrheit; das Item-Gedächtnis ist nur eine Abkürzung innerhalb eines Laufs.
Beleg Bench 12.4.4.32 auf `Buddy.2026`: 6 Uploads, 1 `SKIP` (`already-uploaded:moviesubtitles+subdl … FR (registry gate)`); auf der Gegenseite 3 offene Einreichungen = 1× French, 2× English — jeder Text genau einmal.

**F-M1225:** SelfEcho ist keine Ablehnung. Wenn dieselbe (Sprache, Variante) bereits von einer Quelle gehalten wird, wird deren Quittung auf die eigene Position kopiert und als `uploaded` geschrieben — damit ist die Position terminal und hat einen nachweisbaren Beleg. Alte `duplicate-self-echo`-Zeilen bleiben nur stehen, solange eine Quelle das Paar hält; sonst fallen sie wie bisher unter F-M583.

## Was NICHT dazugehört

- Kein Abgleich gegen alle eigenen Uploads (kostete 18 s je Zeile und fand nie etwas).
- Kein zweiter Beleg an einer anderen Stelle (Datei-Hash, Trackzeile, Pack).
- Keine Ablehnung als Quittung: eine Ablehnung wird gelöscht, nicht gemerkt.
