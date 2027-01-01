# The Marks — one place for both directions

This page is the central version of the question "what does the plugin remember, and what does it do with it on the
next run". It applies to **download and upload**. Where an older number says something different, this page applies;
the numbers remain only as history.

## 1. The upload receipt

**One receipt per episode, language and source.** Empty = not uploaded, filled = uploaded.
**Writing is like the other sources** — timestamp and/or identifier; if the source delivers no identifier, the plugin's
own identifier `own:` is written with the timestamp (TM-12/TM-13).
**Reading is relaxed** — any non-refusal value qualifies; an empty row or a refusal is not a receipt (UP-42/UP-42).
**The timestamp is written at acceptance, the real identifier is filled in later** — the receipt is flushed immediately
after the successful mark, before the next candidate is checked (UP-42). **Within an item the run remembers the already
accepted content hashes;** a later track with identical text gets the same receipt copied and skips the network call
(UP-41). Two different translations of the same language remain two legitimate entries — the key is the text hash, not
the language.

Read with the same key as written: `e:<IMDb>|<Season>x<Episode>|<Variant>|<Language>`.
Details: [QUITTUNG.md](QUITTUNG.md) and the single upload in [SINGLE-UPLOAD.md](SINGLE-UPLOAD.md).

## 2. The download mark

A fetch that has been written is a **sidecar row** with status `downloaded`, keyed on the **content hash** of the
subtitle (`ContentHashRegistry.MarkDownloaded`). It says: this text exists on disk.

- **Read** through the same content hash — before every fetch, and during upload (what we fetched ourselves counts as
  known and is not sent back).
- **A hit means: do not fetch again.** It is not a verdict about the episode, only about the text.
- It does not disappear when the file is deleted — the text stays known (ST-12).

## 3. When a candidate is burned

A candidate is **checked first, then counted**:

1. It is fetched (one fetch, one budget item) and run through the gates: fit, quality, language check.
2. If it fails, it costs one of **three** fit attempts (`DownloadQaRetryLimit`, default 3; DL-21).
3. Once the limit is reached, it is remembered as **burned** — keyed on file + source + candidate identifier
   (`QaFailTracker`, ST-12). It is **never fetched again**, not in the next run either.
4. A pack whose files all fail is burned as a whole (DL-17).

Burned does **not** mean: the episode is done. The pair stays due, the next run looks for a **different** candidate.

## 4. How often it is asked, when it pauses

- **Per candidate:** at most three fit attempts, then burned (see 3).
- **Per source and run:** three **strikes** when it does not answer (RS-06). Strike 1 and 2: it keeps its place. Strike 3:
  it leaves the run and sets an hour fire (SR-24). The three strikes must lie inside the strike window — the window is
  **1200 × API tick**, with the default of 0.5 s therefore **600 s** (RS-06). If the window start is further back, the
  ladder starts over.
- **Out of the run immediately** goes only a source that has confirmed its quota spent, reports itself paused, or whose
  key is rejected — without a strike (UP-39, SR-28, SR-24).
- **No quota, but silence:** before strikes are handed out, the download allowance is read. If it says `Spent` or
  `Paused`, the source is out for the rest of the run, without a strike, and a given time becomes the recovery fire
  (RS-16).

## 5. The recovery fire asks only the engines that caused it

A fire that a source requests because of its quota carries **its identifier** (SR-24). The run that then starts asks
**only these sources** — in the log: `run scope: {Sources} only — the engines that ran into their quota (SR-24)`. The
scope applies to exactly one run and is consumed afterwards. A fire without an identifier (e.g. after a pure lock) is
direction-wide.

## 6. The lights in the interface

The rows in the Status tab are called **lights** (formerly "traffic light"):

- **Every row paints its own answer.** It asks itself and colours itself; the running stream only follows (LG-20). A
  hanging stream leaves no row on "Checking…".
- **Asking is parallel**, each source with its own time limit — a slow one does not turn the others red (SR-47).
- **One row, one state, one word.** No system message in full length; long messages go through the short form (SR-43).
- **Colour:** green = reachable, yellow = temporary (e.g. `defer`), red = error. Red is reserved for destructive and failed
  states (CF-09).

## What does NOT belong

- No second proof elsewhere (file hash, track position, pack) for the same question.
- No comparison against all our own uploads.
- No rejection as a receipt: a rejection is deleted, not remembered.
