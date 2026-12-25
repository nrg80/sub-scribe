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

## What is sent, and what comes back

The file name is built per site, because each site reads its own language code in the name. The request
carries the text and the language the site expects; the answer either carries an id, which is stored, or it
does not, and then the plugin mints its own marker prefixed `own:` rather than pretend to know the site's id.
What is stored is the track, its language, the site and the id.

## What a single upload never does

It deletes nothing, it never passes a minted marker off as an id of the site, and it never sends a forced
track. A subtitle that was downloaded from any site never goes up at all: not back to where it came from, and
not to any other site either. The store answers that once per file, before any site is looked at. What
a site already holds of our own texts is a second and separate question, read from that site's own submission
id rather than from a shared flag, and it holds for an embedded track and for a loose sidecar alike.

A loose subtitle beside the media file is no candidate at all as soon as the store knows one own act about it:
fetched, refused while fetching, or uploaded to any site. A receipt at one site closes the file for every site,
because a text that went up once is no longer the operator's own. A bare sighting is no verdict, and a file
without a single row stays allowed — that file is the hand copy (F-M1167, F-M1168).

A corrected copy inherits that lock from the original it was formed from (F-M806). The copy beside
the kept original (slots 51–99) carries different bytes, so the content hash alone cannot recognize
it; the reserved block proves the file was fetched. The origin is carried over to the copy's own
hash — once written, every later run asks the content and nothing else.

## When an item counts as done

A file is finished only when every text track has its verdict for every switched-on site. The gate stands
before the extraction and asks the tracks, once per site (F-M904). It does not ask in languages: a language
that is settled says nothing about a second track of the same language.

The question is the one the send path asks — uploaded, rejected, origin known, or refused by that site. An
item that answers yes for all of them is skipped and costs no ffmpeg pass. Anything else is read and worked
through, even when one site already holds the language.

## The mark is the receipt

A mark is the receipt of one send, and the receipt is the field itself: filled means uploaded there, empty
means not uploaded. What stands in it is secondary — a minted `own:` marker and a source id count the same.
A mark without an id is a finished upload, not half an upload, and nothing may read it as missing because
the id has not come back yet. The id is a handle for later edits; it replaces the minted marker once the
source hands it over (F-M975, F-M976, F-M977).

The mark is kept once per site, language, variant and medium. A subtitle that came from a loose file has no
track position, so its mark is written as a pair mark, and the skip question asks the same field both ways:
position first, then the pair (F-M1101). Asking only the position finds no receipt for a loose file and sends
the same bytes again, which the source then refuses as a duplicate.


## What the log says

`SKIP {File} — item settled before extraction`, `SKIP {File} — every open text stream is parked after an
extraction failure`, `LANGUAGE {File} — tagged {Tag}, detected {Lang}`, `UPLOADED {File} [{Lang}] → {Source}`,
`origin:subdl — downloaded there, never uploaded`.

## Where the rules live

[SPECIFICATION.md](SPECIFICATION.md), mainly F-M284, F-M375, F-M429, F-M539, F-M556, F-M576, F-M581,
F-M585, F-M588, F-M605, F-M799, F-M904, F-M1101, F-M1167 and F-M1168. Guarded by `endpoints`, `sources` and `packretry`.
