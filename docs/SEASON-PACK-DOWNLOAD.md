# Season pack download

A season pack is one archive from a site that carries many episodes of one season in one language. The
plugin takes it once, unpacks what it needs and books the result.

## The switches

`Download enabled` decides whether the site is asked. `Packs` (`packsEnabled`) says whether a source
may offer archives at all, and `Prefer season pack` (`preferSeasonZip`) decides whether a site that
offers archives is asked for one. On the tvsubtitles side the preference switches the season page
on, the SubDL side is ordered by the run itself, and on the subsource.net side both switches
together decide whether an archive becomes a candidate at all (F-M831).

## The order of a run

The run collects candidates, asks the sites, and ranks what comes back. The source's place in the question
order comes first, so a hit of the first source is not displaced by a better hit of the second. Inside one
source the order is: an archive that carries the wanted episode and already lies in the cache, then a
cached single, then an archive not yet cached, then a plain single. The chosen archive is fetched, one
member is unpacked, the subtitle is written beside the video and the result is booked.

## Checks before the fetch

The site has to carry the language, the archive has to belong to the wanted season, the file must not
be present already, and a site that has spent its daily quota is not asked.

## Checks after the fetch

The member is unpacked, named like any other subtitle, and judged: 100 bytes, parseable SRT, 30 cues while
`Minimum cue count` stands on, the language as verification and not as correction, and a last cue that
fits the runtime. A failed gate saves nothing, and a later member of the same archive can still pass.

## What is counted

A saved file always lands in exactly one bucket (F-M832): without the audio significance in *saved without
significance*, with it as *Season packs downloaded* (one archive counts once, F-M759) or as *Downloaded*
for a plain single. An archive is recognised from the engine's own `FullSeason` flag, not only from a
member count — subsource.net names `files: null` on a season archive that holds twenty episodes.

One archive counts once, in the pack bucket; the further episodes that come out of it count nothing.
Since F-M1031 the panel carries one row per direction, so that bucket reaches the operator inside
*Subtitles downloaded (files/subs)* instead of a row of its own. The archive itself stays in the cache, which [CACHING.md](CACHING.md)
describes.

The closing line names both pots as `N saved (M as season pack)`. A run that wrote only episodes out of
packs reports `0 saved` there and names its archives, and the library refresh counts both numbers
together (F-M910).

## Two things worth knowing

The preference works differently on the two sides. tvsubtitles asks for the season archive itself, so the
archive is fetched before the episode page in the automatic run too. On the SubDL side the preference only
sorts packs to the front when the run asks for an archive, and the automatic run never does; there the
order comes from the ranking above. And the counter rises only after a save succeeded: a refused save adds
nothing to it. The archive is remembered on the first attempt either way, so it counts at most once per
run (F-M759).

## What a pack download never does

It never invents a language, it never fetches the same archive twice in one run, it never overwrites a
file, and it never uploads anything it downloaded.

## What the log says

`unpack pick S{Season}E{Episode} from pack {Release} → {File}`,
`pack {Release} did not resolve S{Season}E{Episode} from the archive — nothing saved`,
`pack {Release} has {N} files but none for S{Season}E{Episode} — candidate skipped instead of saving the
wrong episode`, `{File} [{Lang}] — QA reject {Release}: {Reason} (no usable file left in this archive)`,
`{File} [{Lang}] — next file of the same archive accepted: {Sibling}`.

## Where the rules live

[SPECIFICATION.md](SPECIFICATION.md), mainly F-M15, F-M16, F-M277, F-M387, F-M450, F-M474, F-M488,
F-M504, F-M663 and F-M759. Guarded by `endpoints`, `seasonpack` and `archivecache`.
