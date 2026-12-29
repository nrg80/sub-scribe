# Requirements — one file per area

The rules of Sub Scribe: 306 rules in ten files, the current state, kept level with the code.

- [UP](UP.md) — Upload pipeline (52)
- [DL](DL.md) — Subtitle download and alignment (30)
- [SR](SR.md) — Subtitle sources (47)
- [ST](ST.md) — State and store (53)
- [TM](TM.md) — TMDb, SubDL and tvst identifiers and endpoints (26)
- [LG](LG.md) — Logging and status (22)
- [CF](CF.md) — Core configuration, counters and cache (25)
- [RS](RS.md) — Scheduler, quota and timing (22)
- [RT](RT.md) — Run time (11)
- [QA](QA.md) — Subtitle quality assurance (18)

A rule is `## XX-NN — Title`, its text, a `**Why**` paragraph, where useful `**Details**`, and
`**Ohne Test** — <reason>` when no test binds to it. A test is named `<RULE>_T` (`_T2`, `_T3` … for further
tests of the same rule) and bound in `scripts/tests/counts.json`. The index is [../SPECIFICATION.md](../SPECIFICATION.md);
the old `F-M` numbering maps through [../archive/F-M-mapping.md](../archive/F-M-mapping.md).
