# Sub Scribe

Sub Scribe keeps your Jellyfin library subtitled. It works with nine subtitle sites —
[SubDL.com](https://subdl.com), [tvsubtitles.net](https://www.tvsubtitles.net),
[yts-subs.com](https://yts-subs.com), [moviesubtitles.org](https://www.moviesubtitles.org),
[opensubtitles.com](https://www.opensubtitles.com),
[subsource.net](https://subsource.net),
[subf2m.co](https://subf2m.co),
[addic7ed.com](https://www.addic7ed.com) and
[wyzie.io](https://sub.wyzie.io). The default order they are asked in is subsource.net, subf2m.co,
addic7ed.com, tvsubtitles.net, yts-subs.com, moviesubtitles.org, SubDL.com, opensubtitles.com, wyzie.io. It **downloads** the subtitles that are missing for
the languages and libraries you pick, **synchronizes them against the file's own embedded subtitle**, and **uploads** the
subtitle tracks that already sit inside your own media files. The audio track is read only when a file carries no subtitle of its own. Every source has a download switch of its own and,
where the site accepts an upload, an upload switch; you decide in which order the sources are asked.

Written by an **AI agent** under the maintainer's direction.

Licensed under **GPL-3.0-or-later** — see [LICENSE](LICENSE).

## Key features

- **Auto-Sync** — the feature the rest is built around: a subtitle that arrives is fitted to the
  media file's own audio, so it sits on the right line instead of a few seconds beside it. The file's
  embedded subtitle is the reference; the audio track is read only when the file carries none.
  Every download reports whether the fit was significant, and a subtitle that could not be fitted keeps
  its original and stays open. How it works: [docs/AUTOSYNC.md](docs/AUTOSYNC.md).
- **Download** — the missing subtitle, in the languages and for the libraries you pick, from nine
  sites in the order you set.
- **Upload** — the subtitle tracks that already sit inside your own media files, sent to the sites
  that accept them, with the quality gates and duplicate protection of the download side.

## What it looks like

The page has five tabs, and the three run buttons stand below the tab strip, above the tab content. **Essential** is the red
one: the setup (libraries, target languages, TMDb key), the endpoints with the order in which the
sources are asked, one card per source, the refetch interval and the media-file switch.

![Essential settings](docs/images/config-essential.png?v=12.4.4.28)

**Status** is read-only: quota bars per source, the connection lights, the library directories, the
last run of every worker and the statistics.

![Status](docs/images/config-status.png?v=12.4.4.28)

The **download** tab says what gets fetched, when a run happens, and which quality gates a subtitle has
to pass before it is saved.

![Download settings](docs/images/config-download.png?v=12.4.4.28)

The **upload** tab has the same shape, with its own gates. It is off by default.

![Upload settings](docs/images/config-upload.png?v=12.4.4.28)

## Requirements

- Jellyfin **12.1.x** (targetAbi `12.1.0.0`)
- A **TMDb API key** — the only mandatory credential
- Optional, per source: a [SubDL](https://subdl.com) account (API key for downloads, email and
  password for uploads), a [subsource.net](https://subsource.net) key
  (`Free API key after registration at subsource.net.`) for downloads from that source, and an
  [opensubtitles.com](https://www.opensubtitles.com) consumer key
  (`Key from your opensubtitles.com account page.`) with an optional account login — without the
  login that source fetches five subtitles a day instead of twenty. [subf2m.co](https://subf2m.co)
  needs no credential at all, [yts-subs.com](https://yts-subs.com) needs none either, and
  [wyzie.io](https://sub.wyzie.io) takes one (`Key at sub.wyzie.io/redeem.`), which carries four
  libraries at a thousand requests a day.
  A source without its credentials is skipped and the remaining sources
  keep running.

## Installation

### Via the plugin catalog

1. In Jellyfin, open **Dashboard → Plugins → Repositories**.
2. Add this repository URL:

   ```
   https://raw.githubusercontent.com/nrg80/sub-scribe/main/manifest.json
   ```

3. Open **Dashboard → Plugins → All**, find **Sub Scribe** and install it.
4. Restart Jellyfin.

### Manual

1. Download the ZIP of the latest release from the [releases page](https://github.com/nrg80/sub-scribe/releases).
2. Create a folder for the plugin under your Jellyfin `plugins/` directory and extract the ZIP into it:

   ```
   /var/lib/jellyfin/plugins/Sub Scribe/
   ├── Jellyfin.Plugin.SubdlSync.dll
   ├── LanguageDetection.dll
   ├── build.yaml
   └── licenses/
       ├── THIRD-PARTY.txt
       ├── LanguageDetection-Apache-2.0.txt
       └── Sub-Scribe-GPL-3.0.txt
   ```

3. Restart Jellyfin.

## Quick start

Open **Dashboard → Plugins → Sub Scribe** and fill in:

1. **TMDb API key** — required, everything else is optional.
2. **Libraries** to scan.
3. **Target languages** for the download side.
4. **Source switches** — a download switch per source and an upload switch wherever the site takes one.
5. **Download order** — which source is asked first; every source below it is asked in turn, in that order.
6. **SubDL API key** and **SubDL email/password** — *required for SubDL only*. Without them that
   source simply drops out of the chain.
7. **subsource.net key** — *required for subsource.net only*; a free key is enough
   (`Free API key after registration at subsource.net.`). Without it that source stays out of the chain.
8. **yts-subs.com** — films only and *no credential at all*; the source drops out of a series search
   by itself.
9. **wyzie.io key** — *required for wyzie.io only*; the key from `sub.wyzie.io/redeem` is enough.
   Without it that source stays out of the chain.
10. **opensubtitles.com key** and, if you have an account, its **login** — both optional. The key alone
   fetches five subtitles a day, the login raises that to twenty.

Save.

## Upload (off by default)

The upload side sends the subtitle tracks that are embedded in your media files. You turn it on in the source's own card under
**Essential → Endpoint configuration**: each card carries an `Upload` switch, except subsource.net,
subf2m.co, addic7ed.com, yts-subs.com and wyzie.io, which have no upload route.
Every source whose upload switch is on is then tried, in the source order you configured. opensubtitles.com is the exception in practice: its
consumer key is not allowed to upload (`403 uploads_not_enabled`), so its upload switch is off by
default and the site leaves the chain. A source is skipped — and the next one still runs — when it is
switched off, not configured, already holding that subtitle, or not allowed to take it. A subtitle that
came out of a download never travels to another source. The quality gates and the duplicate protection
work here exactly as they do on the download side.

## Build

```bash
./build.sh    # reads the version from build.yaml, writes out/*.zip
```

Releasing is a single command. It builds, verifies the artifact, tags, creates the release and checks
that exactly one asset was uploaded:

```bash
scripts/release.sh --dry-run   # build + verify, touch nothing
scripts/release.sh             # the real thing
```

Releases come from `main`, and the repository URL above serves that line. So what the catalog offers is
always what is on `main`.

Do not release by tagging and pushing alone: a release must carry exactly one asset. See
[docs/RELEASE.md](docs/RELEASE.md).

## Documentation

- The parts of the plugin and how they fit: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)
- How the documentation is written: [docs/STYLE.md](docs/STYLE.md)
- Specification and acceptance criteria: [docs/SPECIFICATION.md](docs/SPECIFICATION.md)
- The rules, one file per area: [docs/requirements/](docs/requirements/README.md) — the index is [docs/SPECIFICATION.md](docs/SPECIFICATION.md)
- The old chapters and the old test catalogue, kept as history: [docs/archive/](docs/archive/)
- What is kept between runs, and what is never kept: [docs/CACHING.md](docs/CACHING.md)
- The tables, their keys and the file itself: [docs/DATABASE.md](docs/DATABASE.md)
- The gates a subtitle has to pass, in order: [docs/GATES.md](docs/GATES.md)
- The names written to disk: [docs/NAMING.md](docs/NAMING.md)
- How a file becomes a title identity: [docs/TITLE-RESOLUTION.md](docs/TITLE-RESOLUTION.md)
- How the library ids are corrected against TMDb: [docs/ID-CORRECTION.md](docs/ID-CORRECTION.md)
- How a subtitle is cut out of a media file: [docs/EXTRACTION.md](docs/EXTRACTION.md)
- The waiting queue and its states: [docs/QUEUE.md](docs/QUEUE.md)
- The daily allowance of a source: [docs/QUOTA.md](docs/QUOTA.md)
- The settings page as the operator meets it: [docs/GUI.md](docs/GUI.md)
- How a season pack is formed, and when it may be formed: [docs/SEASON-PACK-UPLOAD.md](docs/SEASON-PACK-UPLOAD.md)
- The nine sites, one paper each: [docs/SUBDL.md](docs/SUBDL.md),
  [docs/TVSUBTITLES.md](docs/TVSUBTITLES.md), [docs/YTS.md](docs/YTS.md),
  [docs/MOVIESUBTITLES.md](docs/MOVIESUBTITLES.md),
  [docs/OPENSUBTITLES.md](docs/OPENSUBTITLES.md), [docs/SUBSOURCE.md](docs/SUBSOURCE.md),
  [docs/SUBF2M.md](docs/SUBF2M.md), [docs/ADDIC7ED.md](docs/ADDIC7ED.md),
  [docs/WYZIE.md](docs/WYZIE.md). How a new source is wired stands as a checklist in
  [the specification, §21](docs/SPECIFICATION.md#21-adding-another-source-checklist-and-pitfalls)
- How a single upload is formed: [docs/SINGLE-UPLOAD.md](docs/SINGLE-UPLOAD.md)
- How a season pack download runs: [docs/SEASON-PACK-DOWNLOAD.md](docs/SEASON-PACK-DOWNLOAD.md)
- How a single download runs: [docs/SINGLE-DOWNLOAD.md](docs/SINGLE-DOWNLOAD.md)
- Who owns the times, the five triggers, arrivals and the one lock: [docs/RUNS.md](docs/RUNS.md)
- The four maintenance jobs, the reset and its five scopes: [docs/MAINTENANCE.md](docs/MAINTENANCE.md)
- How the sources play together, and where the boundary runs: [docs/CONTRACTS.md](docs/CONTRACTS.md)
- Release process: [docs/RELEASE.md](docs/RELEASE.md)
- The plugin on one page, written for a person or an assistant answering one:
  [docs/briefings/short.md](docs/briefings/short.md).
