# Single download

A single download is one subtitle for one file, in one language and one variant, taken from one site
and written beside the video.

## The switches

`Download enabled` on the source card decides whether that site is asked at all. The target languages
are typed two-letter in the settings page and translated to the one internal form at the boundary.

## The order of a run

The run collects the candidate files, asks each switched-on site, picks one candidate, writes the
file and books the result. A file whose pairs are all settled is skipped with one line, and when
nothing is open any more the entry ends. A candidate is fetched by the **handle its own site handed
out** in the search, never by the address it lies under (SR-18): the two are different values. A
fetch addressed with the address of OpenSubtitles.com's record delivered another film (647 cues,
Croatian, for a German request whose correct fetch has 1861 cues).

## Checks before the fetch

The language has to be carried by the site; the pair must not be settled already; a stored refusal
counts; and a site that answered with a quota error is not asked again in that run.

A candidate whose stated frame rate misses the file's by more than the tolerance is normally dropped
before any request. Where the site can convert, it is not dropped but marked: the two rates travel with
the fetch and the site delivers the subtitle already stretched onto the file's rate (SR-19, measured on
OpenSubtitles.com at a factor of exactly 25/23.976).

## Checks after the fetch

An archive is unpacked, then the text is judged: at least 100 bytes, the SRT has to parse and to run
forward, at least 30 cues while `Minimum cue count (≥30)` stands on, and the detected language has to be
the wanted one. That last gate hangs on `Reject wrong language (content vs. tag)`
(`QaDownloadVerifyLanguage`, on by default) and lets a text through when the detector has no verdict. A
wrong language is refused here and never corrected, because the file would otherwise lie on disk under the
wrong name. The last cue must also fit the runtime.

## The name and the place

The subtitle is written next to the video as `<name>.<language>.<slot>.srt`, with the language in three
lower-case letters. Slots 01 to 49 are free places, and 51 to 99 keep an original that a correction is
working from. Such an original is locked against upload twice over: it is booked like any other
download, so its origin bars it from every site, and its content hash makes the uploader refuse it as a
duplicate. The database then carries one row per site with the language, the slot and the origin.

A fitted sidecar in slots `01–49` closes its `(language, hearing-impaired)` pair: the pair is not searched
any more and no second slot is opened for it. This applies regardless of the sidecar's stored status
(even `rejected` names a file that exists) and regardless of the `Only missing languages` switch; a
forced sidecar is a different datum (ST-07) and does not count. Originals in slots `51–99` do not close
the pair. If a second candidate for the same pair still reaches the writer, it is refused with the log
line `NOT WRITTEN ... this pair already has a fitted sidecar ... (DL-33, SR-36)`.

## What a single download never does

It overwrites nothing. It writes no language it did not verify while `Reject wrong language` stands on.
It never saves a duplicate. It never uploads what it downloaded. And it never writes or searches a
second sidecar for a pair that already holds one in slots `01–49` (DL-33).

## What the log says

`SKIP {File} — nothing open`, `{File} [{Lang}] — not available`,
`{File} [{Lang}] — download reject {Release}: {Reason}`,
`{File} [{Lang}] — QA reject {Release}: {Reason} (no usable file left in this archive)`,
and the two frame-rate lines `FPS reject` (dropped before the fetch) and `FPS convert` (kept, still before
the fetch — the two rates travel with it and the site stretches the subtitle).

The run closes with `download: finished — lock released.`, which names the singles saved and, in
parentheses, the archives counted. A run that wrote only episodes out of packs reports `0 saved` there
and its archive count, and that count still earns the library refresh (SR-23).

## Where the rules live

[SPECIFICATION.md](SPECIFICATION.md), mainly UP-11, UP-12, DL-03, DL-03, ST-06, DL-20, DL-33,
UP-11, UP-41, TM-14, UP-08, SR-18 and SR-19. Guarded by `endpoints`, `sources` and `statefile`.
