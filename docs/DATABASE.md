# The database

§14 of `SPECIFICATION.md` states the rules; this paper describes the shape they produce — the tables, their keys,
what each one carries and what it never carries. The words are those of `TERMS.md`. Where a table name and a level
name are the same word, that is the rule and not a coincidence (ST-21).

## Chapters

- [Schema — levels, tables, keys](database/01-schema.md) — 126 lines
- [Marks — verdicts, matrix, caches, writers](database/02-marks-and-writes.md) — 39 lines
- [Migration — ascent, foreign files, checks](database/03-migration-and-checks.md) — 71 lines

The rules stand in the chapter files beside this one, one topic per file. This page names them and
keeps the entry point stable; a rule has exactly one home.

## Console access

A browser-accessible SQLite console is available at `Plugins/SubdlSync/Database`. It is gated by the
`DatabaseConsoleEnabled` switch in Expert → General and defaults to off; when disabled the endpoint
returns 404. See [ENDPOINTS.md](ENDPOINTS.md) for the exact paths, allowed statements and the list
of exposed databases. The switch is documented as LG-23.
