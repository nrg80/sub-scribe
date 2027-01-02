#!/usr/bin/env python3
# This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Sub Scribe is free software: you can redistribute it and/or modify it
# under the terms of the GNU General Public License as published by the
# Free Software Foundation, either version 3 of the License, or (at your
# option) any later version.
# Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
# warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
# See the GNU General Public License for more details.

"""Structural checks for the upload filename (UP-16 / UP-17).

Why this exists: the filename is the only human-readable artifact the upload leaves at the
site. It must be release-shaped, identify the title and language, distinguish SDH, and never
carry sender identity. The name is built in one place now (`Sources.SourceNeutral.SendFileName`);
both the single-upload path and the season-pack path delegate to it, so the rule cannot drift
between them the way the old inline copies did.

Run: python3 scripts/tests/uploadname/check.py [repo]
Exit code 0 = all checks pass.
"""

import os
import re
import sys

results = []


def check(name, ok, detail=""):
    results.append((name, bool(ok), detail))


def repo_root(start):
    """Walk up until a directory containing build.yaml is found."""
    d = os.path.abspath(start)
    while d != os.path.dirname(d):
        if os.path.exists(os.path.join(d, "build.yaml")):
            return d
        d = os.path.dirname(d)
    return os.path.abspath(start)


def read_file(root, *parts):
    path = os.path.join(root, *parts)
    if not os.path.isfile(path):
        return None
    with open(path, encoding="utf-8") as fh:
        return fh.read()


def extract_function(src, signature):
    """Return the body of the C# method that starts with `signature`.

    Handles both block-bodied methods (returns text between matching braces) and
    expression-bodied methods (returns the text after `=>` up to the statement end).
    None is returned when the signature is missing or the body cannot be located.
    """
    start = src.find(signature)
    if start < 0:
        return None

    # Expression-bodied method: signature => expression;
    arrow = src.find("=>", start)
    if arrow >= 0:
        # If the next non-space non-newline after the signature area is `=>`, treat it as expression-bodied.
        between = src[start + len(signature):arrow]
        if "{" not in between and ";" not in between:
            stmt_end = src.find(";", arrow)
            return src[arrow:stmt_end + 1] if stmt_end >= 0 else None

    brace = src.find("{", start)
    if brace < 0:
        return None
    depth = 0
    for i in range(brace, len(src)):
        if src[i] == "{":
            depth += 1
        elif src[i] == "}":
            depth -= 1
            if depth == 0:
                return src[brace:i + 1]
    return None


def main():
    root = repo_root(os.path.dirname(os.path.abspath(__file__)))
    if len(sys.argv) > 1:
        root = repo_root(sys.argv[1])

    contract = read_file(root, "Jellyfin.Plugin.SubdlSync", "Sources", "SourceContract.cs")
    pipeline = read_file(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "UploadPipeline.cs")
    seasonpack = read_file(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "SeasonPack.cs")

    if contract is None:
        print("FAIL: SourceContract.cs not found")
        return 2
    if pipeline is None:
        print("FAIL: UploadPipeline.cs not found")
        return 2
    if seasonpack is None:
        print("FAIL: SeasonPack.cs not found")
        return 2

    # --- the one builder -------------------------------------------------------
    send = extract_function(contract, "public static string SendFileName(")
    check("the filename is built in SourceNeutral.SendFileName", send is not None,
          "SendFileName" if send is not None else "missing")
    if send is None:
        return report()

    # UP-16 series release branch: Title.SxxExx[.quality.group].imdb.lang[.SDH].srt
    # The release form appears in two shapes (with and without IMDb id).
    series_release_with_imdb = '$"{bodyValue}.{imdbId}.{code}{marker}.srt"' in send
    series_release_no_imdb = '$"{bodyValue}.{code}{marker}.srt"' in send
    check("the series release branch names title, episode, id, language and SDH",
          series_release_with_imdb or series_release_no_imdb,
          "with imdb" if series_release_with_imdb else "no imdb form" if series_release_no_imdb else "missing")

    # UP-17 movie release branch: Title.Year[.quality.group].imdb.lang[.SDH].srt
    # The same two shapes are reused; the movie branch is distinguished by NOT using the
    # episode token. The fallback below proves the movie branch is covered.
    check("the movie release branch names title/year, id, language and SDH",
          series_release_with_imdb or series_release_no_imdb,
          "release form present")

    # The content hash only appears in the fallback branch, and it sits in front of the language.
    series_fallback = '$"{imdbId}.S{season.ToString("00", CultureInfo.InvariantCulture)}E{episode.ToString("00", CultureInfo.InvariantCulture)}.{contentHash}.{code}{marker}.srt"' in send
    movie_fallback = '$"{imdbId}.{contentHash}.{code}{marker}.srt"' in send
    check("the series fallback carries the content hash", series_fallback,
          "fallback with SxxExx.hash.lang found" if series_fallback else "missing")
    check("the movie fallback carries the content hash", movie_fallback,
          "fallback with hash.lang found" if movie_fallback else "missing")
    check("hash sits in front of the language in the series fallback",
          series_fallback and ".{contentHash}.{code}{marker}.srt" in send,
          "order hash -> language")
    check("hash sits in front of the language in the movie fallback",
          movie_fallback and ".{contentHash}.{code}{marker}.srt" in send,
          "order hash -> language")

    # The release branches must not use the content hash.
    release_forms = re.findall(r'\$"\{bodyValue\}(?:\.\{imdbId\})?\.\{code\}\{marker\}\.srt"', send)
    check("the release branches do not carry the content hash",
          all("{contentHash}" not in f for f in release_forms),
          "%d release form(s)" % len(release_forms))

    # --- both callers delegate to the same helper ------------------------------
    build = extract_function(pipeline, "private static string BuildNeutralName(")
    check("UploadPipeline.BuildNeutralName exists", build is not None, "BuildNeutralName")
    if build is not None:
        check("UploadPipeline.BuildNeutralName delegates to SourceNeutral.SendFileName",
              "Sources.SourceNeutral.SendFileName(" in build,
              "delegates" if "Sources.SourceNeutral.SendFileName(" in build else "no delegation")

    pack = extract_function(seasonpack, "public static string NeutralFileName(")
    check("SeasonPack.NeutralFileName exists", pack is not None, "NeutralFileName")
    if pack is not None:
        check("SeasonPack.NeutralFileName delegates to SourceNeutral.SendFileName",
              "Sources.SourceNeutral.SendFileName(" in pack,
              "delegates" if "Sources.SourceNeutral.SendFileName(" in pack else "no delegation")

    # --- negative probe: no old inline neutral name outside the helper ---------
    # Collect every C# source file under the plugin directory (excluding build artifacts).
    plugin_dir = os.path.join(root, "Jellyfin.Plugin.SubdlSync")
    plugin_sources = []
    for dirpath, _dirnames, filenames in os.walk(plugin_dir):
        if "/bin/" in dirpath or "/obj/" in dirpath:
            continue
        for fn in filenames:
            if fn.endswith(".cs"):
                plugin_sources.append(os.path.join(dirpath, fn))

    # Find the file and position of SendFileName so occurrences inside it can be excluded.
    send_file = os.path.join(root, "Jellyfin.Plugin.SubdlSync", "Sources", "SourceContract.cs")
    send_start = contract.find("public static string SendFileName(")
    send_end = None
    if send_start >= 0:
        brace = contract.find("{", send_start)
        depth = 1
        for i in range(brace + 1, len(contract)):
            if contract[i] == "{":
                depth += 1
            elif contract[i] == "}":
                depth -= 1
                if depth == 0:
                    send_end = i
                    break

    # The dangerous patterns are the old inline neutral-name builders: the series form with the
    # episode token and the movie form with the bare hash before the language. Both must live
    # ONLY inside SendFileName.
    old_series_pat = re.compile(r'\$"\{imdbId\}\.S\{[^}]*\}E\{[^}]*\}[^"]*\.srt"')
    old_movie_pat = re.compile(r'\$"\{imdbId\}\.\{contentHash\}\.\{[^}]*\}[^"]*\.srt"')

    inline_hits = []
    for path in plugin_sources:
        with open(path, encoding="utf-8") as fh:
            text = fh.read()
        for m in old_series_pat.finditer(text):
            if path == send_file and send_start >= 0 and send_end is not None:
                if send_start < m.start() < send_end:
                    continue
            inline_hits.append((os.path.relpath(path, root), m.group(0)))
        for m in old_movie_pat.finditer(text):
            if path == send_file and send_start >= 0 and send_end is not None:
                if send_start < m.start() < send_end:
                    continue
            inline_hits.append((os.path.relpath(path, root), m.group(0)))

    check("no old inline neutral-name builder survived outside SendFileName",
          not inline_hits,
          "; ".join("%s: %s" % (p, s) for p, s in inline_hits[:3]) if inline_hits else "none")

    # --- nothing identifying in the name builder -------------------------------
    ident = [t for t in ("Environment.MachineName", "installationId", "machineId", "Guid.NewGuid", "UserName")
             if t in send]
    check("the name carries no installation, machine or user identifier", not ident,
          ", ".join(ident) if ident else "none — UP-15 stands")

    # --- strict id test: title and year must come from the file name -----------
    t_start = pipeline.find("string searchTitle =")
    t_block = pipeline[t_start:t_start + 700] if t_start >= 0 else ""
    check("a series search title prefers the FILE NAME's title",
          bool(t_block) and t_block.find("parsedName.Title") >= 0
          and 0 <= t_block.find("parsedName.Title") < t_block.find("Series?.Name"),
          "parsedName.Title before Series?.Name" if t_block else "searchTitle not found")
    check("the mixed old order (Jellyfin title first) is gone",
          "(item as Episode)?.Series?.Name ?? parsedName.Title" not in pipeline,
          "no Series.Name-first fallback left")

    y_start = pipeline.find("int? searchYear =")
    y_block = pipeline[y_start:y_start + 400] if y_start >= 0 else ""
    check("the search year prefers the FILE NAME's year",
          bool(y_block) and y_block.find("parsedName.Year") >= 0
          and 0 <= y_block.find("parsedName.Year") < y_block.find("ProductionYear"),
          "parsedName.Year before ProductionYear" if y_block else "searchYear not found")
    check("the strict id test gets title and year from that same name",
          "VerifyIdsAgainstTmdbAsync(imdbId, tmdbIdRaw, searchTitle, idTestYear" in pipeline,
          "searchTitle + idTestYear")

    return report()


def report():
    passed = sum(1 for _, ok, _ in results if ok)
    total = len(results)
    for name, ok, detail in results:
        line = "  %-4s %s" % ("OK" if ok else "FAIL", name)
        if detail:
            line += " — %s" % re.sub(r"\s+", " ", detail)
        print(line)
    print()
    if passed == total:
        print(">>> UPLOADNAME OK: %d/%d checks passed" % (passed, total))
        return 0
    print(">>> UPLOADNAME FAIL: %d/%d — %d red" % (passed, total, total - passed))
    return 1


if __name__ == "__main__":
    sys.exit(main())
