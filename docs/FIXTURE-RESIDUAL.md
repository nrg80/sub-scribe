# Residual fit fixture

A constant shift over a whole file is the easy case. This fixture asks the harder question: does the
audio fit find a small error that sits in one stretch of an episode, when the material is as
imperfect as real subtitle pairs are? It exists because the first generation of plants was wrong in
three ways: it shifted a pristine window, it kept the cue count, and it compared segment boundaries
instead of the finished timing.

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

## The ten cases

- **kontrolle** — nothing planted. Proves a corrected file is left alone.
- **konstant** — −1.00 s across three minutes at 40 % of the runtime. The old baseline, for comparison.
- **jitter 0.08 / 0.15 / 0.25** — the same window plus gaussian noise per cue. Models two sources that agree only approximately.
- **frame** — shifts rounded to 1/23.976 s. Real subtitle files sit on frame boundaries.
- **struktur** — the window carries two blocks, −1.00 s then −1.30 s. A cut inside the stretch.
- **teilmenge8** — every twelfth cue dropped, so the subtitle has about 8 % fewer lines. This is the realistic gap between two adaptations; a third fewer lines describes a different subtitle, not a pair.
- **paare** — every fifth and sixth line joined into one, with the start of the first and the end of the second.
- **startsplus** — each line enters a little differently from the template, 0 to +0.20 s of lead-in, on top of the plant.
- **startsbds** — the same with a random sign, ±0.20 s. This is what two translations of the same scene really look like.
- **treppe** — the truth is a four-step staircase over the whole file.
- **drift** — the truth is a linear ramp to −5 s. Quantifies what a missing slope model costs.

The window always starts at 40 % of the runtime and lasts 180 s.

## How to run it

Prerequisites are a built plugin, ffmpeg, and one sample audio file with one sidecar per episode.

    dotnet run -c Release -- <audio> <srt> [tag]

The envelope is decoded once per file and reused for all ten cases, which is what keeps a thirteen
file series under ten minutes. Output is one TSV line per case.

    fall  zeilen  gepflanzt  bewegt  segmente  zurueck  restabgleich  median_gepflanzt  p95_gepflanzt  median_sonst  p95_sonst

A series is a loop over the files that prefixes each line with the tag. `zurueck = ja` means the fit
refused the file, which for a planted case is a miss and for the control is the correct answer.

## Measured on thirteen episodes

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
a file, in any case.

## Three findings

1. **Different starts are not the problem.** When every line enters 0 to 0.20 s differently from
   the template, the result still lands within 0.11 s median. The alarm about unequal cues points at
   the wrong thing.
2. **The cue structure is the problem.** Eight percent fewer lines drop detection from 7 of 13 to
   **1 of 13**, joined lines to **0 of 13**. Seven of those refusals are not a gate turning down a
   measured shift but the measurement itself, which reports `NothingMoved` or `BelowFloor`. Two
   adaptations that segment the same scene differently can hide a one second error completely.
3. **The 95th percentile of the detected cases is mostly noise from the plant itself.** Once found,
   the shift is exact: 0.00 s median for the plain case and 0.10 s for random lead-ins.
4. **A slope model would buy at most 0.6 s.** The staircase corrects a linear ramp of −5 s to 0.23 s
   median error and 0.62 s at the 95th percentile. Until a stretch is steeper than that, a linear
   segment adds a parameter for very little.
5. **The binding gate is significance, not the floor.** Where a gate did refuse a measured shift,
   the recorded cause was `NotSignificant` (t below 2.0) far more often than `BelowFloor` (shift
   under 0.70 s).

## Limits

- The window sits at 40 % of the runtime. Another position changes the speech evidence, and a plant
  in a quiet stretch must be declined rather than found.
- The measured episodes are one comedy season. Dense drama dialogue will shift the jitter threshold.
- No text-path anchor case is covered here. That needs two subtitle texts in different languages,
  which this fixture does not build.
- The ideal state comes from the algorithm under test, so a systematic bias in it is inherited.
