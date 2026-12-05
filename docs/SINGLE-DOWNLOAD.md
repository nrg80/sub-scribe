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
out** in the search, never by the address it lies under (F-M808): the two are different values. A
fetch addressed with the address of OpenSubtitles.com's record delivered another film (647 cues,
Croatian, for a German request whose correct fetch has 1861 cues).

## Checks before the fetch

The language has to be carried by the site; the pair must not be settled already; a stored refusal
counts; and a site that answered with a quota error is not asked again in that run.

A candidate whose stated frame rate misses the file's by more than the tolerance is normally dropped
before any request. Where the site can convert, it is not dropped but marked: the two rates travel with
the fetch and the site delivers the subtitle already stretched onto the file's rate (F-M809, measured on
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
duplicate. The
database then carries one row per site with the language, the slot and the origin.

## What a single download never does

It overwrites nothing, it writes no language it did not verify while `Reject wrong language` stands on, it
never saves a duplicate, and it never uploads what it downloaded.

## What the log says

`SKIP {File} — nothing open`, `{File} [{Lang}] — not available`,
`{File} [{Lang}] — download reject {Release}: {Reason}`,
`{File} [{Lang}] — QA reject {Release}: {Reason} (no usable file left in this archive)`,
and the two frame-rate lines `FPS reject` (dropped before the fetch) and `FPS convert` (kept, still before
the fetch — the two rates travel with it and the site stretches the subtitle).

The run closes with `download: finished — lock released.`, which names the singles saved and, in
parentheses, the archives counted. A run that wrote only episodes out of packs reports `0 saved` there
and its archive count, and that count still earns the library refresh (F-M910).

## Where the rules live

[SPECIFICATION.md](SPECIFICATION.md), mainly F-M15, F-M16, F-M43, F-M44, F-M282, F-M316, F-M375,
F-M476, F-M504, F-M790, F-M808 and F-M809. Guarded by `endpoints`, `sources` and `statefile`.
