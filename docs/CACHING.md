# Caching

Four things are kept between runs so that nothing is paid for twice: the answers TMDb gave, the subtitle texts that
were cut out of a media file, the archives the sources handed out, and the loudness envelope of a spoken track. Three
stores carry them, and none of them carries a decision — anything in them may be deleted, and the plugin then simply
asks, extracts or decodes again. The normative rules stand in §7, §14 and §4.3 of `SPECIFICATION.md`; the words are
those of `TERMS.md`.

## Chapters

- [What a store is, and the answer shelf](caching/01-the-answer-shelf.md) — 93 lines
- [The envelope store](caching/02-the-envelope-store.md) — 28 lines
- [The archive store, its ledger and its checks](caching/03-the-archive-store.md) — 122 lines

The rules stand in the chapter files beside this one, one topic per file. This page names them and
keeps the entry point stable; a rule has exactly one home.

## 2026-12-12 — every download goes through the store (F-M980, F-M981)

Until 12.12.2026 only containers were written, and two sources (opensubtitles.com, moviesubtitles.org) never
touched the store at all. Now every fetched body is stored: a body that is not a ZIP is wrapped into a one-entry
container first (`PutBody`/`WrapSingle`) and unwrapped again on the way out (`TryGetBody`). The key names the FILE
(`os-<file_id>`, `msub-<entry>`, `subsource-<entry>`, `subf2m-<slug>-<site>-<entry>`, `wyzie-<id>.srt`, `yts-<slug>.srt`), never a shared page — the
archive keys of SubDL/tvsubtitles stay as they are. A hit costs neither a request nor a quota unit; the response
carries `ServedFromCache` (F-M845).

File names are made portable (F-M981): only letters, digits, `-`, `_` and `.` survive, everything else becomes `_`,
and a short hash of the original key is appended when anything was replaced. A colon — Windows drive separator and
alternate data stream, refused by many SMB shares — therefore never reaches the disk.

## 2026-12-12 — the parsed answer is what is kept (F-M989)

The shelf used to hold raw responses only, which meant a page with menus, graphics, scripts and a session marker
had to be stored whole if a source had no interface — and its charset had to survive the round trip. That question
is gone: a decorator around the download endpoints keeps the **parsed** answer (the offer list, `SubtitleHit`) for
every source, API and HTML alike, under the key of the question plus the parser version. The page is never stored;
a hit is a few kilobytes and costs no request, so it does not appear in a source's light either.

One lifetime per kind instead of one per source: search 60 minutes, page or detail 120 minutes, empty answer
30 minutes, stated identifier 30 days, guessed identifier 7 days. Quota and rate limits are never stored — they
change with every request (see `caching/01-the-answer-shelf.md`).

## 2026-12-12 — one rule for HTML and JSON (F-M991)

The shelf kept raw responses for SubDL, OpenSubtitles and subsource.net beside the parsed answers, which was the
same fact twice: two lifetimes, two keys, two ages that could disagree. Since 12.12.2026 the raw body of a subtitle
interface is no longer stored — the parsed answer is the entry, for HTML and JSON alike. Only TMDb's identifier
answers stay raw, because they are read as a fact rather than as a list of offers.

