# Auto-Sync — the file's own subtitle first, the audio only when there is none

A downloaded subtitle is aligned to the file it belongs to (DL-18). The first reference is the
file's **own first non-forced embedded text track** (DL-19), but only when that track passes the same
download-gate chain as a fetched candidate (DL-26). A forced first track is never a valid dialogue
reference; it is skipped immediately and the audio is used directly. If the first non-forced text track
fails the gates or is untestable (PGS/VobSub), the audio is used directly and **no second text track is
tried** (DL-19/DL-26). Both ways are **one routine with two kinds of measurement**: `SubtitleSync`
picks the way, both return the same shift per section, and the same code writes the cues. The words
are those of `TERMS.md`, and §4.3 of `SPECIFICATION.md` states the rules normatively.

## 1. The reference order

The reference is the first non-forced embedded subtitle text track (`0:s:0` when that track is not
forced), read as text, **provided it passes the download-gate chain** (DL-26): language check (when
enabled), structure, minimum cue count and runtime span. A forced first track is skipped immediately
and the audio reference is used. A non-forced track that fails any of these gates, or is not
measurable (PGS, VobSub, missing), is treated as if no text track existed and the audio reference is
used immediately. **No second text track is tried.** The language, runtime and media type the fit
path passes to the gate are the same ones the seeder path uses, so the stored verdict is identical
regardless of which path measures first.

Its music and sound lines carry weight 0 and do not vote on where an offset goes. Which line counts
as a sound line depends on the file's writing system (DL-27): `♪`/`♫` and pure bracket groups always
do, while "only capitals is a sound word" applies only in files that use lowercase at all. A
candidate is measured against that text, line start against line start.

When the file has no usable text track — including a failing or untestable first text track — the
envelope of the first **spoken** audio track is measured instead. A track named as an audio
description, a hearing-film version, a commentary or a sound-only track is never used: it speaks
over the picture and yields a different speech curve than the dialogue.

A text reference that proves nothing is a refusal, not a reason to fall back to the audio. The
message says so in one sentence: `no audio fit while a text reference exists`. DL-26 changed the
condition for "a text reference exists": the first text track must pass the download gates; until
that verdict is known, the audio path is not attempted.

## 2. The text fit

Both sides are read with the file's own character set — byte order mark first, then strict UTF-8,
then the code page of the language (DL-09). A cp1251 or cp932 file therefore keeps its dialogue:
read as UTF-8, every line would be a replacement character and the sound rule would throw all of it
away. On a Russian file of 1,547 lines the count of usable speech lines fell from 1,539 to 31 that
way.

For every candidate cue the fit asks which reference line start lies **before** it. That is the
anchor. An anchor that sits clearly behind the cue (`AheadToleranceSec = 0.45` s) is no hit at all;
one that ends just after the cue counts at `BehindDecaySec = 0.90` of its weight. The score peaks at
distance 0 and falls off linearly on both sides. A plateau would let the fit settle half a second
next to the truth, which is why there is none.

| Constant | What it is for |
| --- | --- |
| `MaxOffsetSec = 20.0` | the search range of a single offset, both directions |
| `GridSec = 0.05` | the step of the offset search |
| `AheadToleranceSec = 0.45`, `BehindDecaySec = 0.90` | an anchor behind the cue is no hit; just after it counts less |
| `SplitGain = 0.03` | a section is only cut where it gains at least this much |
| `MaxSegments = 8` | at most eight sections, so a file with several ad breaks still fits |
| `MinCuesPerSegment = 20` | a section must carry this many cues |
| `TextFitZ = 2.0` | below this the text reference proves nothing and the file is refused; back from 3.0 on 07.12.2026, because ad breaks produce offsets and sections too (UP-51) |
| `GainGateFromSec = 1.0`, `MinGainForLongShift = 0.15` | a shift above one second must raise the score by at least this; lowered from 0.30 on 07.12.2026 (UP-51) |

The shift is a staircase: the file is split recursively, and every section is measured again. A
constant offset is the same fit with one section, so the two cases cannot disagree. Measured on the
test bench with known truth: single shifts land on 0.00 s, a two-step ad break gives −1.00 and
−3.00 s, and a file with four blocks matches 351 of 352 cues.

A shift above one second carries a second question: does the fit really earn it? Under 0.15 the file
is refused with `the shift of 19.90s is not backed by the fit (gain 0.11 < 0.15)`.

The hurdle stood at 0.30 until 07.12.2026 and turned out to be a wrong-subtitle filter in disguise
(UP-51). Measured in the run 10:50–11:58 that day: 29 files were refused at it, their shifts lay
between 4.1 and 16.7 s and their gains between 0.01 and 0.30, median 0.20. An ad break explains an
offset of five to thirteen seconds and still leaves the score below 0.30, so the hurdle refused
files the fit itself had no doubt about.

## 3. The audio fit

Only when the file has no text track. The audio is decoded to a mono signal at `SampleRate = 16 000`
Hz, band-passed 300–3400 Hz and cut into frames of `FrameSec = 0.020` s (DL-18). The level of a
frame is `20·log10(sqrt(mean(v²)))`; the levels are clipped at the 10th and 90th percentiles, so one
loud effect cannot set the scale. The offset is a piecewise-constant function fitted by exact
dynamic programming over `BlockCues = 40` cues, with `StateSec = 0.25` and `SlackSec = 0.30`, and a
segment pays a charge of `Z·σ·√(cues)` with `Z = 1.0`.

The audio way keeps its own proof: a correction is written only when the moved cues gain over
`DeployZ = 2.0` standard errors, the file does not score worse, and the largest shift reaches
`MinShiftSec = 0.7` s. The worker statuses and the gap and order guard (`MinGapSec = 0.04` s,
`MaxShiftSec = 20.0` s, a cue below zero clamped to 0) are the same on both ways, because they
belong to writing, not to measuring.

The envelope is a consumable, so it is cached: one value per 20 ms frame, packed with GZip and kept
in `audio-fit.sqlite` under a key of path, size, modification time and track (DL-19, DL-19).
Validity is three days and the ceiling is 128 MB, measured on the packed size. The cache is
fail-open — any read or write error is a miss — and it never touches the state database.

## 4. Where the reference track comes from

Both references come out of the house caches, so a candidate does not pay for them twice (DL-19).
The subtitle track is read through `ExtractedTrackStore`; on a miss, **all non-external text subtitle tracks**
are read in one ffmpeg pass and every one is stored. A single extraction used to cost 14.9 to 30.2 s. In
a measured run of eleven titles the fit fell from 268.9 s to 120.5 s, and the whole run from 424.9 s
to 286.4 s.

ST-02/QA-02: when the seeder writes a missing language code into the container, the cached stream list
is patched in the same scan. Jellyfin would otherwise keep reporting the old tag until the next scan,
so the fit and the download gate would make their decision from stale language evidence.

## 5. Gap, order and slots

The correction may not push cues through each other and may not close a gap a player would render as
stacked text. The guard runs against the previous cue's end (DL-18) with `MinGapSec = 0.04` s; a gap
already below the floor carries the previous shift forward unchanged, because demanding the floor
everywhere would flatten the staircase into one constant shift. Times move, text stays byte for
byte, and cue count and order stay as they were.

Slots 51–99 are reserved for kept originals, and corrected files stop at 49 (DL-20). The slot
encodes the kind (DL-20): `01` upward for an aligned file, `51` upward for an unprocessed one. A
refused file with `no proven gain` is neither, so it keeps `01` and a byte-identical copy at `51`
(DL-21). Originals in the reserved block are locked against upload (DL-21).

## 6. The worker and its six statuses

The auto-sync is a worker of its own: it is handed the subtitle and hands back a status and its
output, while the download run keeps writing the files and counting (DL-22). Six per-file statuses
replace the per-run vocabulary of LG-17. `ok` means moved. `already-good` means measured and
declined, so the file as downloaded is the best version of that language (DL-21). `disabled` means
the switch is off, and `failed` means the worker was unable to measure. `refused-file` is a verdict
on this file, so another candidate may align. `refused-audio` is a verdict on the audio or the
tooling, so every candidate would be refused identically. The worker makes that split itself through
`RefusalMeansAlreadyGood`, `RefusalIsCandidateSpecific` and `IsMeasurementFailure`.

Its status is its own row in the Workers list, `Auto-Sync` (`AutoSyncWorker.Name`), and it reports
only its own result (DL-25, DL-22). The statistics count only alignments that really happened, and
every number in an Auto-Sync log line is written culture-invariantly with a point (LG-07). The
closing line of a run separates the two ways: `N fitted (X against the embedded subtitle, Y to
audio)`.

## 7. Where it refuses

Each refusal names its cause, and no refusal replaces a fitted value. A text reference with
`t < 2.00` refuses the file and never asks the audio. A reference that moves NOT a single cue is the
other way round: nothing is to correct, so the file counts as the good version (`no proven gain`, DL-21). A shift beyond `MaxShiftSec` or too few cues
gives `refused-file`. No ffmpeg, unreadable audio, no speech or an empty frame set gives
`refused-audio`. On the audio way, a largest shift below `MinShiftSec` gives `already-good` with `no
proven gain (below floor)` and the file stays as it is (DL-21). A cue below zero is not a refusal:
the shift is applied and the cue clamped (DL-18).

## 8. Where the rules live

§4.3 of `SPECIFICATION.md` carries the normative text. 4.3.1 is the text fit (DL-19), 4.3.2 the
audio fit and its cache (DL-19, DL-19), and 4.3.5 how the text is read and which lines count as
sound (DL-09, DL-27). Older rules stay in force: ST-09, DL-09, DL-18, DL-19, DL-18, DL-24,
DL-24, DL-18, DL-20, DL-20, DL-20, DL-21, DL-25, DL-22, DL-22, DL-24, LG-07, LG-11,
LG-11, DL-21, and the per-run vocabulary of LG-17.

Guarded by `fit`, `speechfit`, `aifilter`, `staircase`, `framerate`, `autosync` and `culture`. Tests
of the older rules: T111 the sign, T114 the staircase, T131 the QA retry limit, T148 the Auto-Sync
row, T149 the numbers with a point, T199 the dry run against the queue. Tests of the order: T546 the
audio track and its database, T547 the reference order and the text fit, T548 the packed cache and
the refresh that prunes every cache. Tests of the reading: T562 the character set fallback and its
code pages per language, T563 the writing profile of the sound rule.

## The local residual pass (UP-51)

A whole-file fit cannot see an error that lasts a couple of minutes: its smallest segment is a twelfth of the cues, which is six minutes in a 675-cue episode. So when the fit refuses the file, a second, bounded pass looks for one. It walks windows of 120 s with a 60 s step and tries shifts between 0.7 s and 2.0 s. A window counts only with a paired t of at least 2.0, and only where a second, overlapping window agrees within 0.5 s. It runs after the verdict, never before it — a file the main path corrects is left exactly as the reference has it — and its 2 s ceiling is what keeps it from producing the runaway shifts the gain hurdle exists for. Measured on Better Call Saul S05E10: 28 cues from 42:19 by −1.00 s, t = +2.84, score 0.5286 -> 0.5303.
