# Residual fit fixture

A constant shift over a whole file is the easy case. This fixture asks the harder question: does the
fit find an error that sits inside an episode, when the material is as imperfect as real subtitle
pairs are? It exists because the first generation of plants was wrong in three ways: it shifted a
pristine window, it kept the cue count, and it compared segment boundaries instead of the finished
timing.

Everything here runs on a copy of the shipped algorithm. It changes nothing in the plugin.

## What the fixture scores

The score is the **time error of the result against the ideal**, per cue, in seconds. Reported are
the median and the 95th percentile over the planted cues, and the same two numbers over the cues
that were not planted. That second pair is the collateral damage, and it must stay at zero.

The old metric asked whether the fit cut the file where the plant started. That answer says nothing
about whether the output is watchable, and it punishes a correct answer that splits one step into
two. The per-cue error does not care how the fit got there.

## The base is the corrected sidecar, not the library copy

A downloaded sidecar is not the truth. It carries its own residual: measured on one episode, the fit
moved 526 cues by 2.75 s in the median with nothing planted at all. Planting on that base measures
the old defect, not the plant.

So the fixture runs the shipped fit once per file and takes the result as the ideal state. Every
plant goes on top of that. This introduces one circular element, because the ideal state is itself a
product of the algorithm under test. The control case keeps it honest: with nothing planted, the fit
must move nothing.

## Where a plant sits follows the speech, not a percentage

Planting at a fixed fraction of the runtime measures the fraction, not the algorithm. Measured on one
file with one plant, where only the window moved:

- Better Call Saul S05E10, 618 cues: found at 20 % of the runtime, **not found at 40 %**, found at
  60 %, **not found at 80 %**. The recorded cause was `NothingMoved` — that stretch carries no speech
  to measure against.
- The Middle S05E10, 528 cues: nothing at 20 %, most cases at 60 %, mixed at 80 %, cause
  `NotSignificant`, a t below 2.0.

A quiet stretch is a plant that **must** be declined; finding it would mean the fit invents evidence.
So every plant runs twice: once anchored to a stretch with speech, where it must be found, and once
in the quietest stretch of the episode, where it must be declined. Both outcomes are counted, and the
`ursache` column tells them apart.

## The cases

The series run uses four cases per episode, each one a shape that occurred in production:

- **rest** — the error starts at a scene cut and continues to the end of the file. This is the shape
  the log shows most often, with shifts between 5 and 17 s.
- **treppe** — a staircase over the whole file, as when two releases cut the episode differently.
- **halb** — the second half only, as when a recap or an intro differs in length.
- **stille** — a plant in the quietest stretch. The correct answer is a refusal.

A wider stress block stays available for a finer picture and is not part of the series:

- **konstant** — −1.00 s across three minutes only. A stress test, not a production shape.
- **jitter 0.08 / 0.15 / 0.25** — the same window plus gaussian noise per cue.
- **frame** — shifts rounded to 1/23.976 s. Real subtitle files sit on frame boundaries.
- **struktur** — two blocks inside the window, −1.00 s then −1.30 s.
- **teilmenge8** — every twelfth cue dropped, about 8 % fewer lines.
- **paare** — every fifth and sixth line joined into one.
- **startsplus / startsbds** — each line enters 0 to 0.20 s differently, once one-sided and once with
  a random sign. What two translations really look like.
- **drift** — a linear ramp to −5 s. Quantifies what a missing slope model costs.

## Real disturbances from a real corpus

A fixture that builds its own cue lists tests the builder. Sixteen downloads from SubDL produced 106
subtitle files and a measured picture of what real pairs look like.

- **Game of Thrones S01**, four English season packs from different releases, several with SDH, US
  and plain variants, plus four German single episodes.
- **Attack on Titan S01**, two English packs from different sources.
- **The Matrix**, three English and three German files.
- **Two episodes with local audio**, Better Call Saul S05E10 in English and German and The Middle
  S05E10 in English, which is what makes a plant against the audio possible.

The cue count of one episode in one language spans **1.19× to 1.44×** across releases. Better Call
Saul S05E10 ranges 618 to 699 lines, The Matrix 1279 to 1834. An eight percent difference, which
already breaks detection in the stress block below, is at the tame end of reality.

How far apart real pairs sit, as the share of lines within ±0.25 s after the global offset:

- **Same language, different release**, 97 pairs: 51 pairs at 90 % or better, but **19 pairs below
  30 %**. Two regimes — the same subtitle re-timed, or a different source.
- **Different language**, 33 pairs: one pair above 90 %, 15 pairs between 60 and 90 %, median
  deviation **0.21 s**. Language is not the driver.
- **Variants inside one pack**, SDH against plain, 105 pairs: **59 pairs below 30 %**, median 0.46 s.

So the fixture plants into **real cue lists** from this corpus, and the spread above is the bar a
change has to clear.

## What the fixture must expect

- A plant in a stretch **with speech** must be found, with a median error of 0.25 s or less.
- A plant in the **quietest** stretch must be declined. That is a pass, not a failure.
- A file with **too few lines**, a forced subtitle for example, must be declined.
- A **clean genuine subtitle** must not be touched at all.
- Two uploads with **identical timing** count as one case, not as two.

## How to run it

Prerequisites are a built plugin, ffmpeg, and one sample audio file with one sidecar per episode.

    dotnet run -c Release -- <audio> <srt> [tag] [produktion|stress]

The envelope is decoded once per file and reused for every case. The fourth argument names the block,
`produktion` by default. Output is one TSV line per case. A `stille` line reads `n/a` when the episode
carries no genuinely quiet three minute stretch, so it is not counted as a miss.

    fall  zeilen  gepflanzt  bewegt  segmente  zurueck  restabgleich  median_gepflanzt
    p95_gepflanzt  median_sonst  p95_sonst  ursache  t_roh  score_roh  versatz_roh

A series is a loop over the files that prefixes each line with the tag. `zurueck = ja` means the fit
refused the file, which for a plant with speech is a miss and for the quiet stretch is the correct
answer. `ursache` names the gate that refused.

## Measured on the production shapes

Sixteen files — thirteen episodes plus three real third-party subtitles — with four cases each:

- **rest** — 14 of 16 found, median error **0.00 s**. Both misses sit on one episode, cause
  `NotSignificant`.
- **treppe** — 15 of 16 found, median error 0.00 s and 0.25 s at the 95th percentile.
- **halb** — applied in 16 of 16, correct in **15**. One episode lands 1.50 s off, which is a wrong
  correction the gate let through.
- **stille** — only **2 of 16** files carry a genuinely quiet three minute stretch. One is declined
  as it should be, the other still holds enough speech and is corrected.

The quiet case teaches its own lesson: a stretch with 15 % speech frames is already enough evidence.
A negative case has to name the measured speech share, not an assumption about silence.

## Measured on the stress block

This table comes from the wide stress block at one fixed window, 40 % of the runtime. It measures the
stress block, not the production shapes, and its window position limits it.

- **kontrolle** — 13 of 13 left alone, 0 cues moved.
- **konstant** — 7 of 13 found, error 0.00 s median and 0.00 s at the 95th percentile.
- **jitter 0.08** — 7 of 13, error 0.06 s median and 0.87 s at the 95th percentile.
- **jitter 0.15** — 5 of 13, error 0.11 s.
- **jitter 0.25** — 3 of 13, error 0.14 s.
- **frame** — 6 of 13, error 0.17 s.
- **struktur** — 4 of 13, error 0.15 s median and 0.80 s at the 95th percentile.
- **teilmenge8** — **1 of 13** found.
- **paare** — **0 of 13** found.
- **startsplus** — 6 of 13, error 0.11 s median and 0.40 s at the 95th percentile.
- **startsbds** — 6 of 13, error 0.10 s median and 0.19 s at the 95th percentile.
- **treppe** — 12 of 13, error 0.00 s median and 0.12 s at the 95th percentile.
- **drift** — 12 of 13, error 0.23 s median and 0.62 s at the 95th percentile.

Collateral error on the unplanted cues was 0.00 s in all 130 runs. The fit never damaged the rest of
a file.

The same cases on real third-party subtitles of two episodes, all six clean files left untouched:
whole-file staircase and ramp found in 8 of 8, the three-minute plant only where the window landed on
speech.

## Findings

1. **Different starts are not the problem.** When every line enters 0 to 0.20 s differently from
   the template, the result still lands within 0.11 s median.
2. **The cue structure is the problem.** Eight percent fewer lines drop detection from 7 of 13 to
   **1 of 13**, joined lines to **0 of 13**. Most of those refusals are not a gate turning down a
   measured shift but the measurement itself, which reports `NothingMoved` or `BelowFloor`.
3. **Language is not the driver, the source is.** German against English sits at 0.21 s median,
   closer than two English releases from different sources.
4. **A slope model would buy at most 0.6 s.** The staircase corrects a linear ramp of −5 s to 0.23 s
   median error and 0.62 s at the 95th percentile.
5. **The binding gate is significance, not the floor.** Where a gate refused a measured shift, the
   cause was `NotSignificant` far more often than `BelowFloor`.
6. **The production shapes are the friendly ones.** An error from a cut to the end of the file, a
   second half, or a staircase is corrected to 0.00 s in the median. The three minute plant inside a
   single window, which the first fixture used, is the hardest case and not the typical one.
7. **A wrong correction is worse than a refusal.** One episode is corrected by 1.50 s in the `halb`
   case where 0.00 s was right, and the gate let it through. Detection alone is not the measure; the
   error of the result is.

## Limits

- No text-path anchor case is covered here. That needs two subtitle texts compared against each
  other, which the real corpus makes possible but this fixture does not build yet.
- The measured episodes are one comedy season and one drama. Dialogue density moves the jitter
  threshold, so a second season has to be measured rather than assumed.
- The ideal state comes from the algorithm under test, so a systematic bias in it is inherited.
