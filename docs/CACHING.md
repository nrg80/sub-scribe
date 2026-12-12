# Caching

Four things are kept between runs so that nothing is paid for twice: the answers TMDb gave, the subtitle texts that
were cut out of a media file, the archives the sources handed out, and the loudness envelope of a spoken track. Three
stores carry them, and none of them carries a decision — anything in them may be deleted, and the plugin then simply
asks, extracts or decodes again. The normative rules stand in §7, §14 and §4.3 of `SPECIFICATION.md`; the words are
those of `TERMS.md`.

## Chapters

- [What a store is, and the answer shelf](caching/01-the-answer-shelf.md) — 68 lines
- [The envelope store](caching/02-the-envelope-store.md) — 28 lines
- [The archive store, its ledger and its checks](caching/03-the-archive-store.md) — 122 lines

The rules stand in the chapter files beside this one, one topic per file. This page names them and
keeps the entry point stable; a rule has exactly one home.
