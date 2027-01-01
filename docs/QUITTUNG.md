# The Receipt — one rule, one field

Central overview of both directions: [MARKEN.md](MARKEN.md). This page is the binding version
for the upload. Where older numbers (ST-19, UP-42, UP-43, UP-44,
UP-52, UP-44, UP-42, UP-44, UP-44) say something different, this page applies; the numbers remain only as history.

## The rule

**One receipt per episode, language and source.** Not per file, not per track, not per hash.

- **Empty** — not uploaded.
- **Filled** (timestamp or id) — uploaded.

Writing is like the other sources: **timestamp and/or identifier** — no special form, no own marker, no substitute
value just so something is in it. If the source delivers no identifier, the plugin's own identifier `own:` is written
with the timestamp, as before (TM-12/TM-13).
**Reading is relaxed:** any non-refusal value qualifies (UP-42/UP-42).
**The order:** the acceptance timestamp is written to the store directly after the successful mark
(`Registry.Flush()` in `UploadPipeline.cs:3069`). Until 12.4.4.30 the running batch of the pipeline (ST-16) held the
row until the end of the run. A second track of the same language in the same item did not find the receipt and
uploaded again. The real SubDL id and other subsequent identifiers are still filled in once at the end of the run.

Read with the same key as written: episode (series, season, number) +
language (+ HI variant) + source. There is exactly **one** field for it, no second proof.

## What follows from it

1. **Ask before upload, write after upload.** Both via the episode key. No lookup by media hash, file hash or track
   position.
2. **No hit means: upload.** A missing entry is not a refusal.
3. **Two tracks of the same language in one episode are ONE receipt.** Whoever has EN in two tracks uploads EN once
   — the second track asks the same receipt and finds it filled.
4. **If the row is missing, it is created** — the receipt is not discarded. A receipt that cannot be written is the
   error, not the normal case.
5. **Position is not part of the key.** It blew the key on 21.11.2026 (schema 20): one receipt per track instead of per
   episode and language, plus rows without identifier that were never found. That is reversed.
6. **Writing stays normal, reading stays relaxed.** The receipt is written like the other sources — timestamp and/or
   identifier, the timestamp at acceptance, the identifier filled in later (UP-42). Only reading is relaxed: a recorded
   value counts, an empty row or a refusal is not a receipt (UP-42/UP-42).

## Per source (UP-42)

| Source | What the source returns | What is in the receipt | Location | Read |
| --- | --- | --- | --- | --- |
| SubDL | `subtitle_id` / `sd_id` from the upload response, if present; otherwise no identifier | real identifier or `own:` + timestamp | `ScribeApiClient.UploadSubtitleAsync`/`PackIdOf` → `SubdlEngine.Translate` → `UploadPipeline.MarkOf` | relaxed |
| tvsubtitles.net | HTTP 200 + text, but **no** upload identifier | `own:` + timestamp | `TvSubtitlesUploadResult` → `TvstEngine.Translate` → `UploadPipeline.MarkOf` | relaxed |
| moviesubtitles.org | HTTP 200 + text, but **no** upload identifier | `own:` + timestamp | `MovieSubtitlesUploadResult` → `MsubEngine.Translate` → `UploadPipeline.MarkOf` | relaxed |
| opensubtitles.com | HTTP 200/201/409 + reason text, but **no** upload identifier | `own:` + timestamp | `OsUploadResult` → `OsEngine.Translate` → `UploadPipeline.MarkSourceUploadNow` | relaxed |

All four sources therefore write a receipt; when no identifier is returned the plugin's own `own:` identifier is used
with the same timestamp (TM-12/TM-13). SubDL is the only case that regularly returns a real identifier.

**Reading is the same for all four sources:** `Mark.IsClosed` in `Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs:1837`.
Every recorded non-refusal value (timestamp, SourceId, UploadId, Fingerprint or MtimeUnix) qualifies; an empty row or a
refusal is not a receipt. There is no special path per engine and no format check that would read one source differently
from the others — the upload gate and every reading position go via `SourceStore.TrackMarkAt`/`TrackMark` → `MarkOf` →
`Mark.IsClosed`.

**UP-41:** Within a run the pipeline remembers per item (per media file) the content hashes it has already accepted. A
later track of the same item with identical text gets the same receipt copied and skips the network call. For the next
run the store remains the only truth; the item memory is only a shortcut within a run.
Evidence: bench 12.4.4.32 on `Buddy.2026`: 6 uploads, 1 `SKIP` (`already-uploaded:moviesubtitles+subdl … FR (registry
gate)`); on the other side 3 open submissions = 1× French, 2× English — each text exactly once.

**UP-43:** SelfEcho is not a rejection. When the same (language, variant) is already held by a source, its receipt is
copied to the current position and written as `uploaded` — the position is therefore terminal and has a verifiable proof.
Old `duplicate-self-echo` rows remain only as long as a source holds the pair; otherwise they fall under ST-02 as before.

## Three states per source — uploaded, rejected, paused

For every source there are three states, and they live in three stores with different reach:

- **uploaded** — the receipt (this field), per episode, language and source.
- **rejected** — `SourceRefusalStore`, key media hash + position + language + source; lasts forever, until a success or
  changed text lifts it. Every substantial refusal closes the whole file for this source, reason irrelevant (UP-40).
- **paused** — `TitleFailureStore`, key source + title, with stage and due date (5/30/90 days; 12/50/156 hours when the
  site created the title without identifier).

The pause hangs on the title (all tracks, all languages), receipt and refusal on the track. **A pause writes no
rejection:** in this pass it is only a skip, the file stays open for this source and comes back onto the list after the
pause expires, where the run asks again. If the pause was wrongly in the refusal store, the file was closed for good and
the wait ran empty (UP-40).

## What does NOT belong

- No comparison against all our own uploads (cost 18 s per row and never found anything).
- No second proof at another place (file hash, track row, pack).
- No rejection as a receipt: a rejection is deleted, not remembered.
