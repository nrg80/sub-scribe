# Test Library — every requirement carries a test

This paper is derived from the rules in the rule stands in §19 of `SPECIFICATION.md`: a functional requirement carries at
least one automated test, a unit test where possible and an integration test where the behaviour needs
one. This paper is the catalogue itself: one entry per test, grouped by the chapter of the
specification the entry proves. Every entry is verbatim, because its number is its identity and a
number is never reused.*

The tests and what each one proves; the rule that every requirement needs one
stands in §19 of `SPECIFICATION.md`, and the binding of a test to its suite in `scripts/tests/counts.json`.

## Contents

- [1. Tests of the seeder (§2)](tests/01-tests-of-the-seeder-2.md) — 6 tests
- [2. Tests of the upload pipeline (§3)](tests/02-tests-of-the-upload-pipeline-3.md) — 58 tests
- [3. Tests of the download pipeline (§4)](tests/03-tests-of-the-download-pipeline-4.md) — 67 tests
- [4. Tests of upload postprocessing (§5)](tests/04-tests-of-upload-postprocessing-5.md) — 9 tests
- [5. Tests of the database refresh (§6)](tests/05-tests-of-the-database-refresh-6.md) — 5 tests
- [6. Tests of the rules shared by both directions (§8)](tests/06-tests-of-the-rules-shared-by-both-directions-8.md) — 2 tests
- [7. Tests of the API, the identifiers and the credentials (§9)](tests/07-tests-of-the-api-the-identifiers-and-the-credentials-9.md) — 41 tests
- [8. Tests of the scheduler, the quota and the timing (§10)](tests/08-tests-of-the-scheduler-the-quota-and-the-timing-10.md) — 20 tests
- [9. Tests of the content registry and identity (§11)](tests/09-tests-of-the-content-registry-and-identity-11.md) — 11 tests
- [10. Tests of the library scope and the skip filters (§12)](tests/10-tests-of-the-library-scope-and-the-skip-filters-12.md) — 3 tests
- [11. Tests of the configuration and the settings page (§13)](tests/11-tests-of-the-configuration-and-the-settings-page-13.md) — 34 tests
- [12. Tests of the data model and persistence (§14)](tests/12-tests-of-the-data-model-and-persistence-14.md) — 75 tests
- [13. Tests of logging, status and transparency (§15)](tests/13-tests-of-logging-status-and-transparency-15.md) — 37 tests
- [14. Tests of the test discipline itself (§19)](tests/14-tests-of-the-test-discipline-itself-19.md) — 33 tests
- [15. Tests of the source contracts (§22)](tests/15-tests-of-the-source-contracts-22.md) — 27 tests
- [16. Tests of the rules from the test bench (F-M927–F-M932, F-M941–F-M945)](tests/16-tests-of-the-rules-from-the-test-bench-f-m927-f-m932-f-m941.md) — 234 tests

||**734 tests** in 16 chapters. The number is the identity: a test keeps its
number when it moves to another chapter, and a number is never reused.

## How this catalogue is organised

The entries stand in `tests/`, one file per chapter, numbered like the contents above. This file names the
chapters and the counting convention; a test entry has exactly one home. A test keeps its number when it
moves, and a number is never reused.
