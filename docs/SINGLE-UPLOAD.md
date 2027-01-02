# Single upload

A single upload is one subtitle of one file, in one language and one variant, going up to one site on
its own.

## Which file counts

A text track inside the media file counts, and so does a loose subtitle beside it. Bitmap tracks never
count, because they carry no text, and a forced track never goes up at all.

## The switches

`Upload` on the source card lets a single go up. The pack switch is separate and does not
depend on it, and both may be on at once. A switch is only a permission, and the checks below decide.

## Checks before anything is unpacked

None of these starts ffmpeg. Is the file already settled for every source? Was this track refused
before? Does a loose subtitle beside it still need work? And is the language one that this site carries
at all?

## Checks after unpacking

The extracted text has to clear a 2 KB floor that is always on, and to carry at least 30 cues while that gate
is switched on. Its timings have to parse and run forward, with every cue between 0.1 seconds and 10 minutes.
Its last cue must not end more than 5 minutes after the runtime. The duplicate question is asked here and not
earlier, because it hangs on the content hash of the extracted text. A tag that lies is corrected here, and
the text goes up under the language that was detected.

The extraction itself is delegated to `FfmpegTools.ExtractFileTextsAsync`: it reads the persistent track cache
first and, on a miss, runs exactly one ffmpeg sweep over every non-external text stream of the file. The
upload loop takes only the dialogue positions it needs from the engine result; the per-stream fallback for a
failed sweep lives inside the engine (SR-09).

## What is sent, and what comes back

The file name is built per site, because each site reads its own language code in the name. The request
carries the text and the language the site expects; the answer either carries an id, which is stored, or it
does not, and then the plugin mints its own marker prefixed `own:` rather than pretend to know the site's id.
What is stored is the track, its language, the site and the id.

## What a single upload never does

It deletes nothing, it never passes a minted marker off as an id of the site, and it never sends a forced
track. With `Relaxed reup protection` off, a subtitle that was downloaded from any site never goes up at all:
not back to where it came from, and not to any other site either. With the switch on, a fitted subtitle
(slot 01–49 or an embedded/already-good track) from a known origin may be uploaded to other sources, while
the same source and untouched originals (slots 51–99) stay blocked. The pack path keeps the strict rule
regardless of the switch: a downloaded subtitle never joins a season pack (UP-19). What a site already holds
of our own texts is a second and separate question, read from that site's own submission id rather than
from a shared flag, and it holds for an embedded track and for a loose sidecar alike.

A loose subtitle beside the media file follows the same provenance rule as an embedded track. With `Relaxed
reup protection` off, a known find (fetched or refused while fetching) blocks every source. With the switch
on, a fitted sidecar from a known origin may still be uploaded to other sources; the same source and
untouched originals (slots 51–99) stay blocked. A receipt at one site closes that site only, and the other
sites stay open, because that text is our own and may travel further. A bare sighting with no origin is no
verdict, and a file without a single row stays allowed — that file is the hand copy (SR-45, TM-12). If no
queued source still wants a downloaded sidecar under this rule, the run skips it early with a single line.

A corrected copy inherits that lock from the original it was formed from (UP-19/TM-12). The copy beside
the kept original (slots 51–99) carries different bytes, so the content hash alone cannot recognize
it; the reserved block proves the file was fetched. The origin is carried over to the copy's own
hash — once written, every later run asks the content and nothing else. A fitted sidecar in slots
`01–49` is enough evidence that its `(language, hearing-impaired)` pair is settled; no second copy is
written or searched for (DL-33).

## When an item counts as done

A file is finished only when every text track and every eligible loose sidecar has its verdict for every switched-on site. The gate stands before the extraction and asks the tracks and the sidecars, once per site (SR-27, QA-08). It does not ask in languages: a language that is settled says nothing about a second track of the same language.

The question is the one the send path asks — uploaded, rejected, origin known, or refused by that site. An
item that answers yes for all of them is skipped and costs no ffmpeg pass. Anything else is read and worked
through, even when one site already holds the language.

## The mark is the receipt

A mark is the receipt of one send, and the receipt is the field itself: filled means uploaded there, empty
means not uploaded. What stands in it is secondary — a minted `own:` marker and a source id count the same.
A mark without an id is a finished upload, not half an upload, and nothing may read it as missing because
the id has not come back yet. The id is a handle for later edits; it replaces the minted marker once the
source hands it over (UP-44, UP-44, UP-42).

The mark is kept once per site, language, variant and medium. A subtitle that came from a loose file has no
track position, so its mark is written as a pair mark, and the skip question asks the same field both ways:
position first, then the pair (UP-43). Asking only the position finds no receipt for a loose file and sends
the same bytes again, which the source then refuses as a duplicate.

### Setting the mark

Five rules govern how the receipt is written and read today (UP-42–UP-41):

1. **One receipt per episode, language and source** — not per track, not per position, not per content hash.
   Two text tracks of the same language in one file share the same receipt, because the source decides on the
   text, not on where it sits in the container.
2. **Write normally, read relaxed.** The write path records the acceptance timestamp and/or the source id, just
   like the other sources; when the source returns no id the plugin mints `own:` plus the timestamp
   (TM-12/TM-13). The read path (`Mark.IsClosed` in `SourceStore.cs:1837`) treats any non-refusal value as
   proof of upload; only an empty row or a refusal means "not uploaded" (UP-42/UP-42).
3. **The timestamp is written at acceptance, the id is filled in later.** The run flushes the receipt to the
   store immediately after the successful `MarkEmbed` call (`Registry.Flush()` in `UploadPipeline.cs:3069`).
   Until 12.4.4.30 the receipt was held back in the per-run batch and only written at the end, so a second
   track of the same language found an empty field and uploaded again.
4. **Per-item memory for content hashes.** At the start of each item the pipeline clears a small in-memory
   dictionary (`_itemGedaechtnis` in `UploadPipeline.cs`). After a text is accepted, its content hash is
   remembered for that item; a later track with identical text reuses the same receipt and is logged as a
   `SKIP` instead of making another network call (UP-41). Two different translations of the same
   language remain two separate receipts — the key is the text hash, not the language.
5. **The receipt path now works end to end.** Bench 12.4.4.32 on `Buddy.2026` produced 6 uploads and 1 `SKIP`
   (`already-uploaded:moviesubtitles+subdl … FR (registry gate)`); on the site side the open submissions were
   1× French and 2× English — each text exactly once.
6. **SelfEcho is closed with the holding source's receipt (UP-43).** When the same (language, variant) pair is
   already uploaded by another position, the run does not write a rejection. It reads the source that holds the
   pair, copies its timestamp and id to the current position, and records the position as `uploaded`. The
   position is therefore terminal by evidence, and old `duplicate-self-echo` rows are kept only while a
   source still holds the pair.


## What the log says

`SKIP {File} — item settled before extraction`, `SKIP {File} — every open text stream is parked after an
extraction failure`, `LANGUAGE {File} — tagged {Tag}, detected {Lang}`, `UPLOADED {File} [{Lang}] → {Source}`,
`origin:subdl — downloaded there, never uploaded`,
`no source still wants this downloaded sidecar (TM-12)`.

## Where the rules live

[SPECIFICATION.md](SPECIFICATION.md), mainly ST-06, UP-11, UP-20, QA-01, QA-08, UP-36, UP-40,
UP-40, UP-39, TM-19, UP-10, SR-27, UP-43, SR-45 and SR-45. Guarded by `endpoints`, `sources` and `packretry`.
