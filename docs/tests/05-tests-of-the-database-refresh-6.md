## 5. Tests of the database refresh (§6)

**T33:** Compaction covers data file plus journal (F-M214)

**T51:** A failed compaction leaves the database answering (F-M236)

**T54:** A rebuild that cannot release the pages is replaced by one built from the rows (F-M237)

**T75:** The refresh drops embedded rows whose stream is gone (F-M258)

**T293:** Verdicts without evidence (F-M583): `ClearVerdictsWithoutEvidence` checks both reasons, demands missing marks and unknown origin, deletes embedded **and** loose subtitle rows, and the database refresh calls it in its run. **2 checks** in `endpoints` (256 → 258).

