# Specification — Jellyfin Plugin "Sub Scribe"

**Project:** Native Jellyfin plugin: automatic upload of embedded subtitles to SubDL.com and download of
missing external subtitles from several sources.
**Version:** 12.4.4.38
**Status:** Implementation — the rules below are the current state, kept level with the code.

The rules live in `docs/requirements/`, one file per area. A rule is a heading
`## XX-NN — Title`, its rule text in the present tense, a `**Why**` paragraph carrying the decision behind
it, and where useful `**Details**` with the concrete values, names and tables. A rule without a test says so
itself with `**Ohne Test** — <reason>`.

Tests are not numbered separately. A test is named after the rule it proves: `<RULE>_T` for the first,
`<RULE>_T2`, `<RULE>_T3` … for the following ones, and it is bound to its rule in
`scripts/tests/counts.json`. Twelve tests still carry an old `T` number: they belong to retired suites.

## The ten areas

| Area | Paper | Rules | Scope |
|---|---|---|---|
| UP | `requirements/UP.md` | 52 | Upload pipeline: what is sent, in which name, with which receipt |
| DL | `requirements/DL.md` | 30 | Download of missing external subtitles and their alignment |
| SR | `requirements/SR.md` | 47 | Subtitle sources: the one contract and the per-source quirks |
| ST | `requirements/ST.md` | 53 | State and store: tables, migrations, what is remembered |
| TM | `requirements/TM.md` | 26 | TMDb, SubDL and tvst identifiers and endpoints |
| LG | `requirements/LG.md` | 22 | Logging and status lamps |
| CF | `requirements/CF.md` | 25 | Core configuration, counters and cache |
| RS | `requirements/RS.md` | 22 | Scheduler, quota and timing |
| RT | `requirements/RT.md` | 11 | Run time: queue, run kinds, dry run |
| QA | `requirements/QA.md` | 18 | Subtitle quality assurance |

## History

The consolidated rules replace the `F-M` numbering. `docs/archive/F-M-mapping.md` maps every old number to
its rule (or names the rule that carries the matter today). The old chapters stay readable in
`docs/archive/specification/`, the old test catalogue in `docs/archive/tests/` and `docs/archive/TESTS.md`;
both describe what the project looked like before the consolidation and are not the current state.

## Checks

- `python3 scripts/tests/spec-doc/check.py` — numbers gapless per area, no duplicates, every rule with text
  and `Why`, no old references, every test bound to an existing rule, every rule with a test or a stated
  reason, and no credential, address or operator path in any document.
- `python3 scripts/tests/counts/check.py` — the binding in `counts.json` against the suites that run it.
