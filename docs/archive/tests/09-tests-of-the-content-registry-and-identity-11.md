## 9. Tests of the content registry and identity (§11)

**T13:** The same text as LF, CRLF, BOM or lone CR yields one content hash and one payload (F-M185)

**T14:** The content hash is lowercase 32-character hex of the canonical payload (F-M186)

**T16:** Writing the same track, loose subtitle or candidate twice leaves one row (F-M194b)

**T29:** No predicate reaches the database that it cannot translate (F-M193a)

**T60:** The HI answer comes from the registry, and `cc` counts as a marker (F-M243/F-M254)

**T64:** A forced track does not count as present, SDH does (F-M246)

**T73:** A registry lookup takes the media path and resolves the hash itself (F-M256)

**T74:** The embedded area is written with the uploader switched off (F-M257)

**T78:** The database is exercised without a Jellyfin host (F-M257/F-M259/F-M260)

**T159:** A forced track is recognized by its title when the flag is unset (F-M367).

**T160:** A deferred anchor job comes back, and deadlines are read in the clock they were written in (F-M368).

