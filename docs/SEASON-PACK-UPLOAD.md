# Season pack upload

A pack is one season, one language and one variant, gathered from the episode files on disk. The plugin hands
those files to a site and leaves the archive to it; only tvsubtitles.net takes a finished ZIP from us.

## The switches

`Upload` on the source card lets a single go up, and `Packs` puts the source into the pack slot,
which is what allows a season to go up as one pack. The two are independent: a subtitle that is already up
as a single may go into a pack afterwards. `Prefer season pack` (`preferSeasonZip`) is not an upload
switch, it belongs to the download side, makes a run ask for an archive before a single, and only counts
while `Packs` is on.
A switch is only a permission, and the checks below decide whether it happens.

## Checks before anything is unpacked

Seven checks, and none of them starts ffmpeg. Is the season complete on disk? Does a counted site
already hold the pack, where only sites with the pack switch on are counted? Does a stored refusal
still hold for the same files, with the signature being the aired episode numbers plus size and write
time of each episode file? Is any site still open? Can every episode join, where a content refusal stops
the pack and an already uploaded track does not? Is it one release with one quality and one frame rate?
And is there a text track of that language that was not already refused?

Any no ends the run. Most reasons are stored with that signature, but three of them are not: a quality or
frame-rate spread across the episodes, a season whose episodes do not share one source, and a member that came
from a download of our own sources. Those three leave the pair open. An episode that names neither quality nor
frame rate leaves the early uniformity check out rather than failing it; what the members carry is compared
again after the fill.

## Checks after unpacking

Every track of the language is tried in file order. The gates are a 2 KB floor that is always on, at least
30 cues, the SRT structure and the sync check — the last three switchable and on by default.
Timings must parse and run forward, and every cue must last between 0.1 seconds and 10 minutes. The
last cue may not end more than 5 minutes after the runtime, and the cues must cover at least a tenth of
it. The text also has to speak the language, and in a pack a correction is a refusal. Then the season as
a whole: all members share one quality and one frame rate, and not one member comes from a download of
any source. Forced tracks and loose subtitle files never become a candidate.

The pack filler does not extract on its own. It calls the same `FfmpegTools.ExtractFileTextsAsync` engine as
the single upload path, passing the episode's container stream list and the pre-computed content signatures.
The engine reads the persistent track cache first and, on a miss, sweeps every non-external text stream of
the episode once. The filler then takes the tracks of the wanted language from the engine result.

## Where the receipt of an episode is read

A season is packable in a language when every aired episode carries a receipt for it, and the receipt is
the row itself: filled means uploaded, empty means not uploaded, and an id is a handle only. The row is
found by series, season and episode. It is never found by a hash, because the row hangs on the hash of the
subtitle file while the plan knows the hash of the video file — the two never meet. Measured on the test
instance on 11.12.2026: ten episodes stood with status `uploaded` and language `DEU`, and the plan still
reported no receipt for any of them. The media hash stays as a second witness, not as the first. The same row answers which episodes carry a
language, so a season that went up as sidecars is not refused for having no track in its video file.
See UP-42.

## How it is built and sent

Member names are built per site, because each site reads its own language code in the file name. One pack is
one season, one language and one variant. Sending is an order to that site's engine: tvsubtitles.net takes a
ZIP the plugin built, while SubDL takes the episode files and builds the archive itself. An id in the answer
is stored, and none is invented.

## What a pack never does

It deletes nothing at a site, re-sends nothing that a site already holds, and carries no downloaded
text, no mixed release, no forced track, no loose file and no language the file does not speak. It also
never runs just because a switch is on.

## What the log says

`season pack candidate`, `season pack skipped before any extraction`, `season pack filler`,
`season pack built`, `season pack sent`.

## Where the rules live

[SPECIFICATION.md](SPECIFICATION.md), mainly ST-22, UP-19, UP-21, UP-12, UP-40, SR-05, UP-23,
SR-05, SR-06, ST-26, UP-10 and UP-20. Guarded by `endpoints`, `seasonpack` and `packretry`.
