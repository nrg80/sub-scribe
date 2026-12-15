## 11. Content Registry and Identity

**F-M17z [B2]:** **Upload dedup respects the stored outcome:** a stored verdict — uploaded, or rejected with any reason — counts as "known"; an observation row does not.

**F-M298 [D]:** **A `duplicate-content` skip never overwrites an `uploaded` row — the state follows the CONTENT, not the reason.**

The content-known check deliberately counts a **rejected** row as known just as much as an uploaded one, so a skip raised on that answer fires routinely over content that is **demonstrably up** — most visibly after a pack tag write. There the language-tag gate gives the file a NEW media hash and the identity move carries the accepted rows across (F-M61).

The rule: when a skip carries the reason `duplicate-content` **and** the same content hash already holds an `uploaded` row anywhere — embedded or loose subtitle, under this media hash or under another — the row is written as `uploaded` (reason cleared). The stream is **not** counted as rejected. In every other case the reject is recorded exactly as before, so a skip over content that is genuinely NOT up still says so.

The decision lives in ONE registry method that every skip path calls — the embedded reject-replay, the loose subtitle reject-replay, the phase-1 QA gate and the phase-3 upload skip.

**F-M243 [D]:** **The HI variant counts as present whether it is a file or an embedded track.** Both evidence sources answer the same question, and Jellyfin's own the hearing-impaired flag decides a stream — read through ONE detector (the hearing-impaired predicate) used by uploader and downloader alike.

A target language counts as having its HI variant when EITHER `<base>.<lang>.sdh.srt` exists on disk OR the item carries an embedded subtitle stream of that language whose the hearing-impaired flag is true. Only when both are absent is the language queued for an HI download.

The detector reads the flag first and falls back to the stream title (`sdh`, `hearing impaired`) — the same two sources F-M71 uses on the upload side, so both directions agree on what HI means. A title-only rule misses flagged-but-untitled streams; a flag-only rule misses libraries where MediaElch/TinyMediaManager set the title alone.

The verdict is stored once and read from there (F-M254). The detector still runs on the upload side, where the stream is in hand; the download side does not re-derive it.

**F-M254 [D]:** **The HI switch is answered from the registry, not from the streams.** Whether a target language still needs its hearing-impaired variant is read from the stored verdict (the hearing-impaired rows), which joins the embedded rows the uploader wrote (the embedded mark) and the loose subtitle rows the downloader wrote (the download mark). Jellyfin's live stream list and the on-disk file names are not consulted.

A language counts as having its HI variant when the registry holds a hearing-impaired row for it — embedded or loose subtitle. Only when no such row exists is it queued. The seeder's queue gate and both download-pipeline branches read the same answer.

The marker list gains `cc`: closed captions serve the same audience as SDH and carry the same non-dialogue cues (`[ BEEPING ]`, `[ GRUNTING ]`, musical notes). Matched on a word boundary (`(?<![a-z])cc(?![a-z])`), never as a substring — `cc` sits inside real language names, and reading that as hearing-impaired would repeat the `hi`/Hindi mistake.

**F-M256 [D]:** **A registry lookup takes the media PATH and resolves the hash itself.** the hearing-impaired reader receives the media file path, resolves the media hash internally (the media-hash lookup), then reads the embedded and loose subtitle rows. No caller passes a hash for this question.

The resolution lives inside the method, once.

 The reader finds a stored HI row for a media path and finds nothing for the same call with the hash.

**F-M257 [D]:** **The embedded area is written by whoever reads the streams, not only by the uploader.**

The seeder's scan and the download pipeline record each embedded, non-forced, mappable subtitle track as an observation row (position, language, hearing-impaired) carrying `Status = observed` and no verdict. The uploader keeps writing verdicts (`uploaded`/`rejected`) on the same key, and an observation never overwrites them.

The position is the index into the UNFILTERED subtitle list: ffmpeg's `0:s:N` counts bitmap and forced tracks as well (F-M246), so a position taken from the filtered list names a different stream.

A failure to observe is swallowed and logged at Debug. An observation is an improvement, never a precondition: a scan whose streams cannot be read still queues its items normally.

**F-M246:** **A forced subtitle track does not make its language present — a hearing-impaired track does.**

When the download side asks which target languages are covered (the coverage question), an embedded subtitle stream counts as evidence only when Jellyfin's forced flag is NOT true. A forced track carries only the lines of foreign-language scenes, so counting it as coverage leaves the language without a real subtitle and the item marked complete.

A hearing-impaired track DOES count: SDH is the same dialogue with annotations. A bitmap track does NOT (F-M257). The rule is "any non-forced TEXT subtitle stream", and the HI switch is answered separately from the registry (F-M254).

**F-M367:** **`forced` is read from the track TITLE as well as from the flag** — a track titled `Forced` with `DISPOSITION:forced=0` is forced. Matched on a word boundary, so `enforced` is no marker.

**F-M368:** **A deferral re-arms its job, and deadlines live in one clock.** The anchor blocks folded the deadline into "due" (`… || now < until`) and tested it again in the same `if` (`now >= until`). The two cancel each other once the day marker has been consumed by the earlier fire. A run that deferred itself on a busy lock never came back (measured: refresh deferred 16:25 with "re-fire scheduled at 15:40 UTC", no refresh line for the rest of the day).

Deadlines are now written and compared in UTC only — the tasks passed UTC while the anchor blocks passed local time and every comparison used local — anchors stay local, and the parser normalises a pre-fix state file. The decision lies in the anchor check.

The refresh also carried a SECOND reschedule budget ("dbrefresh") that the fire never reset, so after 16 task-side deferrals the arming call refused silently. One slot per job now. The refetch slot printed a retry time and stored nothing: it re-probed every 30-s tick, burnt its 16× budget in about eight minutes and then went silent. The spacing is a stored UTC deadline now (gated, cleared on fire, persisted).

Third: an already elapsed deadline is not reported as an open one — the row read "defer, next attempt Wed 4:40 PM" six hours after that moment while the run had finished green. A task on Jellyfin's own trigger never tells the coordinator.

The upload side follows the same rule: a forced track is removed from the upload set, through the same predicate the pipeline's collector and the seeder's upload-todo prefilter use.

**F-M369:** **One download unit per archive, not per extraction.** An archive is fetched once and its body is kept for later calls, keyed by the archive segment of its download URL, so the same pack yields every episode without a second quota unit. Until the body lived in a run-scoped memory cache in front of the disk cache; F-M386 removed that layer.

**F-M370:** **Packs are cached across runs; single files are not.** Only a ZIP body enters a cache. A cached archive that does not contain the entry a call wants is fetched again, and the call is not rejected. On disk the plugin keeps archives for a configurable number of days (default 15, F-M428) in its data folder. A configurable ceiling bounds them (default 256 MB, oldest first), trimmed at the start of every run; 0 in either setting switches the disk cache off. A hit on disk restarts the retention. The run summary reports the number of archive hits and how many of them came from disk; both settings sit in the Download tab.
**F-M386 [D]:** **There is ONE archive cache, and it is the disk cache.** The run-scoped layer (F-M369) is removed, not merely bypassed: a pack is fetched once, written to disk, and every further episode of it — in this run and on the following days — is a read from that one entry. Two layers meant two code paths for the same rule, and the second number of the run summary (`N archive hit(s) (M from disk)`) was 0 on every measured run; the summary now reports a single count.

The consequence is deliberate: with `days = 0` or `megabytes = 0` nothing is cached at all, not even within a run. The cap per archive is its own constant (16 MB). 

**F-M372:** **A season pack is earned, never assumed.** SubDL builds the pack itself: ein Einzelaufruf je episode, dann ein Aufruf mit the array `file_n_ids`, `is_full_season=true`, the episode range in `ef`/`ee`, and a `name` that becomes the zip name on download. The switch sends a season that way only when the season is complete — the episodes on disk are exactly the episodes that aired, asked at IMDb with TMDB as the fallback — and every episode passed the gates the single upload passes. Incomplete seasons, a failed gate, mixed sources, loose subtitles and forced tracks stay single uploads. The switch sits directly above the upload gates and is on by default. One pack is one language, one HI flag and one source. Its name is `{imdb}.S{ss}.{pack hash}.{LANG}`, the pack hash being the MD5 over the episodes' content hashes in episode order, and every episode of the pack carries the pack's id in its own registry row.

**F-M373:** **A pack needs the whole season in the same run.** The run plans its packable seasons before the first item: a season is packable only when the episodes queued for this run are exactly the episodes that aired — an episode that is already up individually cannot join a pack. A season that is only partly queued is uploaded as singles immediately instead of waiting for the end of the run. The plan is worked first and consecutively, per series then per season then per episode, so a season closes in one go and no buffer outlives it; queued work outside the plan keeps the order the queue gave it.

**F-M374:** **A pack carries season release names, and the first one titles it.** SubDL lists a full-season upload under the first element of `releases` and ignores the `name` field, and the packs of other uploaders carry exactly that: one season release (`Sample.Show.2021.S03.COMPLETE.GRP.WEB-DL…`, `Sample Show, SEASON 8 4K x265`), never the episode releases. This plugin therefore reduces each episode's release name to its season form (`…S01E05…` → `…S01…`, `3x04` → `S03`) and names that release only when **every** episode of the season reduces to the same one. Release names are never mixed: episodes from different groups, and release names without an episode marker, name no release at all. The neutral label (`<series> S<nn> - complete season [(SDH)] [<lang>]`, IMDb id standing in for an unknown series name) takes its place, so the pack never claims a source it does not have.

**F-M378:** **A pack's members name their season and episode.** SubDL reads both out of each member's own file name and stores what it finds. `S01E05 - Episode Title.en.srt` becomes (season 1, episode 5), a member named `01 Episode Title.en.srt` becomes (season 0, episode 1) and every episode of the pack is listed under season zero (`S00E01` …). Pack members are therefore named `S<season>E<episode> - <episode title>.<lang>.srt`; the pack's own `season` field is not enough to place them.

**F-M377:** **A pack states no episode range.** SubDL files a full-season upload by `ef`/`ee` when those fields arrive: the entry comes back as `episode: 1, episode_from: 1, episode_end: 10, full_season: false` — one episode with a range note, which is not a season pack. A real full-season entry carries `episode: null, episode_from: null, episode_end: 0, full_season: true`. The file set is the range, so the pack upload sends `is_full_season=true` and `season` and nothing else about episodes.

**F-M376:** **When no file name carries a release, the file's own facts name the season.** Resolution and codec come from the video stream, the source from the documented quality code, the series name from Jellyfin (the IMDb id when Jellyfin knows none), assembled as `<Series>.S<nn>.<res>.<source>.<codec>` with unknown parts simply left out. No group is appended unless a file name carries one, and when the file says nothing at all the neutral label stands in — the pack never invents a source.

The plan names each season it takes and each season it leaves behind, and a dry run names the pack it would send instead of the episodes — the plan is part of what the run decides.
**F-M371:** **Norwegian is one language.** SubDL offers no split between Bokmål and Nynorsk, so a track tagged `nob`, `nno`, `nb` or `nn` counts as `NO` present — a file that already carries one written form is not given a second Norwegian subtitle.

**F-M240 [B1]:** **The hearing-impaired variant is its own subtitle datum, and completeness is derived rather than marked.**

It answered the HI question with LANGUAGES and carried the variant as a `:hi` token inside the download mark's language list. Both halves are withdrawn: the token with the vocabulary that could not express the datum (14.2a), the mark with the duplicated answer (14.2b). The pipeline trusted a stored mark while the seeder queued from the disk and the refresh judged from the stored rows, so one file could be simultaneously complete, due and stale. Every component asks the same reader (the subtitle coverage), so a vanished `.sdh.srt` is simply an open pair.

**F-M193a:** **No construct the database cannot translate may cross into a query.** A string-comparison overload, a helper-method call or any predicate without a database expression must be applied **outside** the query lambda: keep the indexed equality inside and move the rest to LINQ-to-objects afterwards.

 ```
 // wrong — the ItemId index stays unused and the query fails at execution
 Find(x => x.ItemId == itemId && string.Equals(x.Language, language, StringComparison.OrdinalIgnoreCase))
 // right
 Find(x => x.ItemId == itemId).Where(x => string.Equals(x.Language, language, StringComparison.OrdinalIgnoreCase))
 ```
**F-M194b:** every content area is keyed by a **computed business key stored in the record's own `_id`**, never by a database-assigned auto id. The counters area and the pipeline-run area use a database-assigned id and are addressed by a separate key field.

**F-M185:** **Canonical SRT form — one normalization for hash AND payload.** Every extracted or loose SRT is normalized once on arrival, before any QA gate, hashing or upload: strip a leading UTF-8 BOM, CRLF → LF, lone CR → LF, trim trailing whitespace. The same string feeds both the hash function and the upload body, so hash input and uploaded bytes are identical by construction. The normalization is **idempotent** and runs at extraction, at loose-file read, and again in the upload path (reachable via the retry path).

**F-M186:** **The registry content hash uses SubDL's own function** — the hash function returns the MD5 of the canonical payload from F-M185, lowercase hex, 32 characters, equal to the `md5` SubDL stores in `raw_files[].md5` for our uploads. Changing the function invalidates the existing registry; the database reset (F-M90) is the intended path, no migration. The media hash (F-M61) is unaffected — it is the OpenSubtitles OSHash over size + first/last 64 KiB.

**F-M61:** **Path-independent dedup key (OSHash):** upload dedup keyed on the media content hash, persisted across restarts, moves and renames.

**F-M39 [B2]:** **No double work across directions:** every subtitle the system uploads or downloads is registered under its normalized content hash, so a subtitle that already arrived from either direction is neither fetched nor sent again. The two directions answer it at different points: the **upload** side asks the content-known check on the candidate itself, right before sending. The **download** side does not ask it during the fetch of a regular candidate — the seeder asks it before the item enters the queue and keeps a file out whose loose subtitle content is already known. The hearing-impaired variant does ask it during the fetch. The download records the hash it saved.

**F-M249b:** **The date rule needs text after the date.** A date at the end of the name is not a date but part of a title.

**F-M971 [S]:** **Der Sprachstand wird einmal je Item gelesen, im Lauf aus der Ablage.** Gemessen am 11.12.2026: `SubtitleCoverage.Read` listete den Medienordner, obwohl die Zeilen in der Ablage stehen — und zwar viermal je Item (Beobachtung, Tor, zwei Pipeline-Stellen), rund 6.000 Verzeichnis-Abfragen je Lauf. Es gilt drei Punkte. **(a)** Der Seeder liest die Namensliste **einmal** je Item und reicht sie an die Beobachtung und an das Tor weiter. **(b)** Der Download-Lauf liest das Verzeichnis **gar nicht** mehr, sondern nimmt die Zeilen, die der Seeder kurz zuvor geschrieben hat. **(c)** Steht keine Liste bereit, liest die Abdeckung wie bisher selbst. Der wöchentliche Refresh behält damit sein eigenes Bild. Der Preis ist bewusst: eine von Hand dazwischengelegte Datei wird erst im nächsten Scan gesehen (Betreiberentscheidung 11.12.2026: „Jf überwacht die libs"). Gemessen in T593.

**F-M1040 [S]:** **Der Scan liest Jellyfins Spuren statt des Verzeichnisses.** Jellyfin fuehrt lose Seitenwagen als **externe Untertitelspuren** — mit Pfad, Sprache und, seit dieser Fassung geprueft, auch mit HI- und Forced-Kennzeichen. Am 15.12.2026 an prod nachgemessen (*Punisher* S02E01): elf Seitenwagen in der Spurenliste, `deu` und `eng` korrekt, `eng.sdh.01` mit `IsHearingImpaired=True`, die 51er-Originale ebenso. Damit ist der Verzeichnisblick im Scan entbehrlich (Betreiberentscheidung 15.12.2026: „Ich will aber keinen filesystem Zugriff wo er nicht noetig ist"). Es gilt: **(a)** Der Seeder baut seine Namensliste aus den Spuren des Items (`SidecarNaming.FromStreams`), nicht aus `Directory.EnumerateFiles`; Beobachtung. Tor und Lauf arbeiten mit derselben Liste. **(b)** Eine Spur ohne Pfad ist keine Datei, `und` ist keine Sprache — beides wird zu `null`, nicht geraten. **(c)** Einen Namen, den Jellyfin nicht als Untertitel erkennt, sieht der Scan nicht; dann bleibt die Sprache offen und wird erneut gesucht. Das ist die sichere Richtung (nachfragen statt faelschlich schliessen), und der Preis ist eine zusaetzliche Suche, kein falscher Abschluss. **(d)** Der Scan greift **gar nicht** aufs Dateisystem zu: kein `File.Exists` auf die Mediendatei (Betreiberentscheidung 15.12.2026: „Dafuer gibt es doch die jf datenbank"), kein `Directory.EnumerateFiles`. Ob ein Item existiert, sagt Jellyfin. Einzige verbleibende Stelle ist das Waehlen eines freien Schreibplatzes beim Speichern (F-M315) — sie laeuft nur fuer Dateien, die wirklich geschrieben werden, und schuetzt davor, eine von Hand abgelegte Datei zu ueberschreiben. Gemessen in T593.

**F-M974 [S]:** **Die Titelsperre wächst in Stufen.** Betreiber-Anweisung 11.12.2026: „Kaskade 5 Tage, 30 Tage, 90 Tage, nie einführen". Bisher galt nach jeder Sperre dieselben fünf Tage (F-M771) — derselbe falsche Titeltreffer wurde also beliebig oft erneut gesucht. Es gilt: **(a)** Erste Sperre fünf Tage, zweite dreißig, dritte neunzig. **(b)** Ab der vierten Sperre wird nicht mehr geöffnet. **(c)** Die Staffelung zählt an der Zeile mit (`Closings`), bestehende Zeilen beginnen bei eins. **(d)** Die Protokollzeile nennt die Stufe; ein endgültiger Verschluss steht als „for good" darin. Gemessen in T597.
