# Specification — Jellyfin Plugin "Sub Scribe" (Upload + Download)

This is the master document: every other paper is derived from it and cites its `F-M` tags. The contract boundaries stand in `CONTRACTS.md`, the vocabulary in `TERMS.md`.
**Project:** Native Jellyfin plugin: automatic upload of embedded subtitles to SubDL.com + download pipeline for missing external subtitles — both in ONE plugin
**Version:** 2.147
**Status:** Implementation — v12.4.4.33. Die Suite `storex` ist stillgelegt; ihre 119 Pruefungen bleiben im Katalog, laufen aber nicht mehr.

**A rule stands here with its ground: the decision behind it in one sentence, under `Concept decision`, and the
check that proves it. The detailed measurement archive — what was measured, which run showed it, what happened —
does not live here. It lives locally, sorted by chapter and marked with the requirement number. This document
states the rule, its constants, its ground and its test.**

**The vocabulary is `docs/TERMS.md` — one word per concept, and English is the master.** This document uses it without repeating it.

**Counting convention of the contents counters.** A section counter is the **number of definition lines in its block, sub-headings included, retired entries included** — a plain count that says nothing about what is in force. A section counter that excludes its sub-sections is not the convention. Checked by T115.

## Contents

- [1. Objective and Scope](specification/01-objective-and-scope.md) — 2 requirements
- [2. Seeder — what enters the queue](specification/02-seeder-what-enters-the-queue.md) — 16 requirements
- [3. Upload Pipeline](specification/03-upload-pipeline.md) — 211 requirements
 - [3.1 Quality Gates — Upload](specification/03-upload-pipeline.md) — 19 requirements
 - [3.2 Dry Run — Upload](specification/03-upload-pipeline.md) — 3 requirements
 - [3.3 Season Packs — Upload](specification/03-upload-pipeline.md) — cross-cutting, cites F-M379–F-M448 and F-M475, F-M476
 - [3.4 Upload completion criteria](specification/03-upload-pipeline.md) — 36 requirements (F-M557–F-M563, F-M571–F-M577, F-M580–F-M592, F-M905, F-M1200, F-M1215, F-M1218, F-M1220–F-M1225)
 - [3.5 The ffmpeg handle — one pass, one count, one exit code](specification/03-upload-pipeline.md) — cross-cutting
- [4. Download Pipeline](specification/04-download-pipeline.md) — 103 requirements
 - [4.1 Quality Gates — Download](specification/04-download-pipeline.md) — 33 requirements
 - [4.2 Dry Run — Download](specification/04-download-pipeline.md) — 1 requirements
 - [4.3 Auto-Sync — Download](specification/04-download-pipeline.md) — 27 requirements

 - [4.4 Season Packs — Download](specification/04-download-pipeline.md) — Querschnitt, zitiert F-M334, F-M384, F-M397, F-M454
 - [4.5 Download completion criteria](specification/04-download-pipeline.md) — 7 requirements (F-M565–F-M570, F-M1048)
- [5. Upload Postprocessing](specification/05-upload-postprocessing.md) — 19 requirements
- [6. Database Refresh](specification/06-database-refresh.md) — 11 requirements
- [7. OSHash Refresh](specification/07-oshash-refresh.md) — 3 requirements
- [8. Rules Shared by Both Directions](specification/08-rules-shared-by-both-directions.md) — 10 requirements

- [9. SubDL/TMDb API, IDs and Credentials](specification/09-subdl-tmdb-api-ids-and-credentials.md) — 91 requirements
- [10. Scheduler, Quota and Timing](specification/10-scheduler-quota-and-timing.md) — 57 requirements
- [11. Content Registry and Identity](specification/11-content-registry-and-identity.md) — 30 requirements
- [12. Library Scope and Skip Filters](specification/12-library-scope-and-skip-filters.md) — 8 requirements
- [13. Configuration and Settings Page](specification/13-configuration-and-settings-page.md) — 77
- [14. Data Model and Persistence](specification/14-data-model-and-persistence.md) — 120 requirements
- [15. Logging, Status and Transparency](specification/15-logging-status-and-transparency.md) — 93 requirements
- [16. Non-Goals](specification/16-non-goals.md)
- [17. Non-Functional Requirements](specification/17-non-functional-requirements.md) — 10 non-functional entries
- [18. Acceptance Criteria](specification/18-acceptance-criteria.md) — 7 acceptance entries
- [19. Test Library](specification/19-test-library.md) — 40 requirements
- [21. Adding another source — checklist and pitfalls](specification/21-adding-another-source-checklist-and-pitfalls.md) — 1 requirement (F-M564) + checklist
 - [21.1 The steps](specification/21-adding-another-source-checklist-and-pitfalls.md) — checklist
 - [21.2 What goes wrong (measured)](specification/21-adding-another-source-checklist-and-pitfalls.md) — pitfalls
 - [21.3 What stays off limits](specification/21-adding-another-source-checklist-and-pitfalls.md) — taboos

- [22. Subtitle Sources — one contract](specification/22-subtitle-sources-one-contract.md) — 220 requirements
- [20. References](specification/20-references.md) — 4 requirements


## How this document is organised

The rules stand in `specification/`, one file per chapter, numbered like the contents above. This file is
the entry point: it names the chapters, the status and the counting convention. A rule has exactly one
home — the chapter file — and its `F-M` number never moves, even when a chapter is renamed or split.

The body of a chapter is never copied here. A reader follows the contents, a script reads the chapter
files in numeric order. Both see the same text.

Die Marken beider Richtungen (Quittung, Download-Marke, verbrannt, Striche, Feuer-Umfang, Licht)
stehen zentral in [MARKEN.md](MARKEN.md).
