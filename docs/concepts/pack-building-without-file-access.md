# Pack building without file access

Concept paper. Order of the operator 13.12.2026: "Erarbeite ein neues Konzept für Packbildung mit GPT zusammen.
Effizienz, wenig bis keine IO Zugriffe."

## Why

The pack phase of one run took 599 seconds for 104 seasons. The run opened a media file 26 times, and every one of
those openings was a repeat: the same texts had been extracted an hour earlier and stored.

Two faults produced that.

The first is the decision path. Roughly 1,300 single decisions ran one after another, each about 0.8 seconds. Every
decision asked the store its own questions, and every question cost a lookup.

The second is the text store. Its key contains the file size and the modification time. Writing a language tag into the
container changes both. The stored text stays on disk and is never found again. The same write also moves the media hash,
so the store reports "0 of 16" for a season that was uploaded an hour before.

## Principle

Decide from metadata. Touch the file only when the pack is certain.

The text of a subtitle is needed at exactly one moment: when the pack is assembled and sent. Everything before that is a
question about facts that live in the store or in a stream list.

## Data model

Three tables.

* `pack_state` — one row per `(imdb, season)`. Holds the member list, the fingerprint, the computed season verdicts, a rule
  version and a timestamp.
* `pack_verdict` — one row per `(imdb, season, language, hi, source)`. Holds the verdict, a reason code, the fingerprint it
  was reached on and a rule version.
* `track_text` — the extracted text. Key is `itemId + position + stream signature`. The signature carries type, codec,
  language tag, title, forced and default.

No key contains size, modification time or creation time.

## Validity

A state is valid while its fingerprint matches. The fingerprint is built from the metadata that the decisions read:
member items, their stream lists and the decision relevant stream fields.

File size and file time are not part of it. A re-tag inside the container therefore keeps the verdicts, and it keeps the
stored text.

A changed stream list, a changed language tag or a new episode changes the fingerprint. Only the affected season is
recomputed.

Every rule carries a version. A changed rule raises the version, and verdicts below the current version are recomputed.

## One run

1. One query loads the states of all seasons that have open work.
2. A valid state answers without reading anything else.
3. An invalid or missing state is rebuilt from the stream lists and the store.
4. The decision runs in memory and produces, per season and language, either "build this pack" or a stored verdict.
5. Only for "build this pack" are the members opened, and only for positions whose text is not already stored under the
   current signature.
6. Before the pack is written, the member fingerprint is checked again. A mismatch discards the pack and repeats the
   decision.
7. The new state and the new verdicts are written in one transaction.

A run over an unchanged library therefore performs no file opening at all.

## Traps and answers

A container tag can be wrong or missing. Treat it as metadata, never as content identity. A tag change invalidates the
verdict, not the text.

A Jellyfin id can change on a re-import. The state is keyed by the series and season, not by the id, so a changed id
rebuilds one state. Stored texts of the old id become a miss, which costs one extraction and nothing else.

Two tracks at the same position can carry different content after a re-import. The stream signature covers the available
stream fields. What it cannot see is a replaced subtitle with identical metadata. A deliberate re-import invalidator
covers that case.

A pack can change between decision and write. The fingerprint check before writing is the guard.

## Stages

Stage 1 changes the text store key to the stream signature, and adds a fallback that finds an older entry for the same
item and position. This alone removes the repeat extraction, and it is small.

Stage 2 adds `pack_state` and `pack_verdict` and moves the decisions onto them. This removes the thousand lookups.

Stage 3 connects Jellyfin events to dirty marks, so an unchanged library is answered without a rebuild.

## Acceptance

Measured on the same library as the 599 seconds above.

* pack phase under 30 seconds,
* zero media file openings when nothing changed since the last run,
* zero repeat extractions of a text that is already stored,
* the pack verdicts of a control run identical to today's.

## Note

The design was reviewed with a language model (GPT via pollinations). Points taken from that review are the separation of
decision store and text store, the rule version, the fingerprint over metadata only, and the guard against a changed id.
