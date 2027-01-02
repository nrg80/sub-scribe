# Extracting the text out of a media file

The plugin keeps no subtitle text: what it sends is read out of the media container first. The store of
extracted tracks stands in [CACHING.md](CACHING.md) and is shared between upload and download. All paths —
upload, embedded-gate QA and subtitle-fit reference — call the same helper, `FfmpegTools.ExtractFileTextsAsync`.

## One pass, every text stream

One ffmpeg process reads a file and writes one `.srt` per text stream: `-map 0:s:N -c:s srt -f srt <output>`
repeated on one input. The old shape opened the container per stream — 83 reads of one gigabyte on an
83-stream episode, and the only items above ten minutes in a run with an 11 s median (QA-01).

## What ffmpeg is asked for

`0:s:N` counts the subtitle streams inside the container, bitmap and forced ones included, and never a loose
subtitle beside it, so the position comes from the unfiltered list (SR-09). The call carries no `?`: with
three streams, `-map 0:s:9?` wrote the first subtitle stream into position 9, exited 0 and said nothing.

## What comes back

Each output file is read back as text, and whitespace alone counts as no text for that stream. A read that a
cancellation interrupts is rethrown, not booked as an error per stream (ST-42). The temporary folder holding
the outputs is deleted on every exit, after a success, a failure and an abort (UP-02); the persistent extracted-
track cache in `ExtractedTrackStore` survives the run and is described in [CACHING.md](CACHING.md).

## The form, and why it is the identity

One form comes first: UTF-8 without a byte order mark, LF line endings, no trailing whitespace, no cue of a
tenth of a second or shorter (ST-09). ffmpeg writes CRLF for some streams and LF for others, so the same
subtitle arrives in two byte shapes. The hash is the MD5 of exactly the bytes that go up (ST-09); the body
and the written file are the UTF-8 of that same string, so written and hashed bytes agree by construction, and
the fetched style would hash bytes that exist nowhere.

## The fit reads the same way

The alignment needs the file's own subtitle as its reference (DL-19). It asks for the **first** embedded
text track, `0:s:0`, and it asks the store first: a hit costs no ffmpeg at all, a miss reads **every** text
track in the one pass described above and stores each of them. A single extraction used to cost 14.9 to
30.2 s, and the fit was asked for one reference per candidate and per language. Measured over eleven titles,
the fit fell from 268.9 s to 120.5 s and the whole run from 424.9 s to 286.4 s.

The reference track is chosen by position, not by the flags: `0:s:0` is the first subtitle stream the
container carries, and the fit does not weigh dispositions or titles. A file whose first track is a forced
one would therefore be aligned against scene lines rather than dialogue; no such file has been seen in the
runs so far, and the position rule stays because it is the one a player would read.

## What makes an extraction fail

Four things end a pass without text: no ffmpeg found, which the lookup reports and the system fails; a
position the file lacks, or one on video or audio; a container gone, locked or unreadable; a spawn or a
read-back that throws. An empty output under a clean exit is none of these: the stream says it has no text.

## A failed pass is not a refusal

The exit code decides what a null means. After exit 0 an empty stream is a verdict about content and costs no
second read; after any other exit it is a suspicion, retried once per empty stream by the engine itself and
cached if text is found (SR-09). Only what stays empty after the internal fallback counts, and it is then
parked as `extraction-failed`, retried after seven days if the file exists (UP-40).

## What the two flags do to the selection

A forced track is never asked for: it carries foreign-language scene lines, not the dialogue, so it leaves the
selection before the call, judged by the disposition and the title (ST-07, ST-07). A hearing-impaired track
stays in, holding its own place in the pair: an SDH text never counts as a duplicate (UP-16), and Jellyfin's
flag decides before the title (ST-07).

## What it costs

One read of the media container per file identity, whatever it carries: three languages cost one process, and
the persistent cache means a later run may cost zero. The pack filler uses the same engine and the same cache,
so a track extracted for one language or one upload path is available to all others. In the measured run 449,
139 passes read 94 GB for 155 uploads, about 0.7 GB a pass, and not a byte of it crosses the network. The
look-ahead runs the next file's pass while the current one sends, never two ffmpeg at once (UP-03, UP-03).

## The requirements it needs

QA-01, UP-02, UP-16, ST-09, ST-09, ST-07, ST-07, ST-07, UP-05, UP-02, UP-40, UP-03, UP-03, SR-09,
SR-09, ST-42 and DL-19. Guarded by `endpoints` and by the cases T287, T306, T323 and T547.
