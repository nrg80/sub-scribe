## 4. Tests of upload postprocessing (§5)

**T8:** A duplicate release is uploaded, then removed by postprocessing and marked `duplicate-remote` (F-M184)

**T24:** Sixteen reschedules are accepted, the seventeenth is refused once (F-M205)

**T30:** Refresh, OSHash, postprocessing and the refetch cycle each fire on their own setting (F-M210/F-M210a/F-M211)

**T31:** A fire that comes due before the tasks are registered is not consumed (F-M212)

**T38:** Log lines carry the new namespace while the data folder keeps the assembly name (F-M223)

**T42:** Every task the plugin registers reports the Sub Scribe category (F-M227)

**T97:** A dry run leaves no stored verdict in either direction - the refetch stamp, the registry upserts, the file-missing deletion and the cycle-queue removal are all held back, while the worker-run record is still written (F-M22, F-M287).

**T677:** Der Zustand einer Einreichung (F-M1096). **3 Pruefungen** in `endpoints`: die veroeffentlichte Liste nennt ihre Herkunft, nur sie setzt die Eintrags-Id, und die Zustandspruefung liest weiter das Wort `reject`.

**T678:** Kein Laufzeitdeckel (F-M1097). **3 Pruefungen** in `endpoints`: das Feld ist aus der Konfiguration verschwunden, der Nachlauf laeuft mit `CancellationToken.None`, und die Spec nennt den Deckel nicht mehr als Feld.
