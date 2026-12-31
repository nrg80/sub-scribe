// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version.
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

// TM-14_T7 / TM-14 (Etappe 1, 15.11.2026): the moviesubtitles.org client is driven with the pages the
// site actually served (fixtures/, captured 15.11.2026), never with the live site — a suite that
// touches the network cannot tell a broken parser from a broken day on their side.
//
// Four halves:
//   1. the SITE'S OWN TABLES: 13 languages, nine rips — and the proof that neither table is the
//      tvsubtitles one;
//   2. the RESOLVER: inverted titles, the year, and no guessing when two films match;
//   3. the PARSERS against real HTML: three list shapes, the film page (language from the flag),
//      the entry page, the relative redirect target;
//   4. the UPLOAD: which inputs are refused, in which ORDER the parts go out, that the author field is
//      absent when empty, that `release` carries the group and not the file name, and that a dry run
//      builds a body and sends nothing.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Api.Endpoints;
using Jellyfin.Plugin.SubScribe.Configuration;

internal static class Program
{
    private static int _failures;
    private static int _checks;

    private static string _fixtures = string.Empty;

    private static async Task<int> Main(string[] args)
    {
        var root = args.Length > 0 ? args[0] : ScribeRepoPaths.Root;
        _fixtures = Path.Combine(root, "scripts/tests/moviesubtitles/fixtures");

        // ---- 1. the two tables are the SITE's, and neither is the sister's -----------------------
        Check("13 languages are offered, as many as the form's select carries",
            MovieSubtitlesClient.Languages.Count == 13,
            "counted " + MovieSubtitlesClient.Languages.Count);
        Check("the display names keep the site's own spelling",
            MovieSubtitlesClient.Languages["br"].Name == "portugese(br)"
            && MovieSubtitlesClient.Languages["ua"].Name == "ukrainian"
            && MovieSubtitlesClient.Languages["gr"].Name == "greek"
            && MovieSubtitlesClient.Languages["en"].Name == "english",
            "found br=" + MovieSubtitlesClient.Languages["br"].Name);
        Check("the table is NOT the tvsubtitles one (13 against 24, no pt, no cz/cn/jp)",
            TvSubtitlesClient.Languages.Count == 24
            && !MovieSubtitlesClient.Languages.ContainsKey("pt")
            && !MovieSubtitlesClient.Languages.ContainsKey("cz")
            && !MovieSubtitlesClient.Languages.ContainsKey("cn")
            && !MovieSubtitlesClient.Languages.ContainsKey("jp")
            && MovieSubtitlesClient.Languages["br"].FileCode == "br"
            && TvSubtitlesClient.Languages["br"].Iso3 == "pob",
            "the sister carries 24 codes and an ISO3 column; this site carries 13 and a two-letter one");
        // The selection field carries EIGHT named values and the empty one twice (first and last entry) —
        // nine different values if you count the empty one. The protocol speaks of "nine values,
        // plus the empty case"; the site counts the empty one. The table follows the site.
        Check("the rip list is the select's nine distinct values (eight names plus the empty), in form order",
            MovieSubtitlesClient.Rips.Count == 9
            && MovieSubtitlesClient.Rips.Take(8).SequenceEqual(new[]
            {
                "DVDRip", "BluRay", "BrRip", "BDRip", "HDRip", "WEB", "WEBRip", "WEB-DL",
            })
            && MovieSubtitlesClient.Rips[8] == string.Empty,
            "found " + MovieSubtitlesClient.Rips.Count + ": " + string.Join(",", MovieSubtitlesClient.Rips));
        Check("the rip list is NOT the tvsubtitles one (HDTV/HEVC/DVDSCR exist only there)",
            TvSubtitlesClient.Rips.Contains("HDTV") && TvSubtitlesClient.Rips.Contains("HEVC")
            && !MovieSubtitlesClient.Rips.Contains("HDTV") && !MovieSubtitlesClient.Rips.Contains("HEVC")
            && MovieSubtitlesClient.Rips.Contains("WEB-DL") && !TvSubtitlesClient.Rips.Contains("WEB-DL"));

        // ---- 1b. ISO -> the site's codes, and only what the 13 know (TM-14) ---------------------
        Check("the site's own codes stay what they are",
            MovieSubtitlesClient.Languages.Keys.All(k => MovieSubtitlesClient.SiteLanguage(k) == k),
            "a code the page carries must not be rewritten");
        Check("the ISO-639 forms the 13 know are mapped",
            MovieSubtitlesClient.SiteLanguage("eng") == "en"
            && MovieSubtitlesClient.SiteLanguage("spa") == "es"
            && MovieSubtitlesClient.SiteLanguage("fra") == "fr" && MovieSubtitlesClient.SiteLanguage("fre") == "fr"
            && MovieSubtitlesClient.SiteLanguage("deu") == "de" && MovieSubtitlesClient.SiteLanguage("ger") == "de"
            && MovieSubtitlesClient.SiteLanguage("pob") == "br"
            && MovieSubtitlesClient.SiteLanguage("rus") == "ru"
            && MovieSubtitlesClient.SiteLanguage("uk") == "ua" && MovieSubtitlesClient.SiteLanguage("ukr") == "ua"
            && MovieSubtitlesClient.SiteLanguage("ita") == "it"
            && MovieSubtitlesClient.SiteLanguage("el") == "gr" && MovieSubtitlesClient.SiteLanguage("ell") == "gr"
            && MovieSubtitlesClient.SiteLanguage("gre") == "gr"
            && MovieSubtitlesClient.SiteLanguage("ara") == "ar"
            && MovieSubtitlesClient.SiteLanguage("hun") == "hu"
            && MovieSubtitlesClient.SiteLanguage("pol") == "pl"
            && MovieSubtitlesClient.SiteLanguage("tur") == "tr",
            "found: ukr→" + MovieSubtitlesClient.SiteLanguage("ukr")
            + ", gre→" + MovieSubtitlesClient.SiteLanguage("gre")
            + ", ger→" + MovieSubtitlesClient.SiteLanguage("ger"));
        Check("pt-BR is the one region that is a language of its own — pt-PT is refused, not guessed",
            MovieSubtitlesClient.SiteLanguage("pt-BR") == "br"
            && MovieSubtitlesClient.SiteLanguage("pt_BR") == "br"
            && MovieSubtitlesClient.SiteLanguage("pt-PT") is null
            && MovieSubtitlesClient.SiteLanguage("pt") is null
            && MovieSubtitlesClient.SiteLanguage("por") is null,
            "the site carries ONE Portuguese (the Brazilian one); por→" + (MovieSubtitlesClient.SiteLanguage("por") ?? "<null>"));
        Check("a language the 13 do not carry is refused instead of falling back to English",
            MovieSubtitlesClient.SiteLanguage("nl") is null && MovieSubtitlesClient.SiteLanguage("dut") is null
            && MovieSubtitlesClient.SiteLanguage("sv") is null && MovieSubtitlesClient.SiteLanguage("da") is null
            && MovieSubtitlesClient.SiteLanguage("fi") is null && MovieSubtitlesClient.SiteLanguage("ko") is null
            && MovieSubtitlesClient.SiteLanguage("zh") is null && MovieSubtitlesClient.SiteLanguage("zho") is null
            && MovieSubtitlesClient.SiteLanguage("chi") is null
            && MovieSubtitlesClient.SiteLanguage("ja") is null && MovieSubtitlesClient.SiteLanguage("jpn") is null
            && MovieSubtitlesClient.SiteLanguage("bg") is null
            && MovieSubtitlesClient.SiteLanguage("cs") is null && MovieSubtitlesClient.SiteLanguage("ces") is null
            && MovieSubtitlesClient.SiteLanguage("cze") is null
            && MovieSubtitlesClient.SiteLanguage("ro") is null && MovieSubtitlesClient.SiteLanguage("rum") is null
            && MovieSubtitlesClient.SiteLanguage("xx") is null && MovieSubtitlesClient.SiteLanguage("   ") is null
            && MovieSubtitlesClient.SiteLanguage(string.Empty) is null && MovieSubtitlesClient.SiteLanguage(null) is null,
            "found: zh→" + (MovieSubtitlesClient.SiteLanguage("zh") ?? "<null>")
            + ", cs→" + (MovieSubtitlesClient.SiteLanguage("cs") ?? "<null>")
            + ", xx→" + (MovieSubtitlesClient.SiteLanguage("xx") ?? "<null>"));
        Check("case, whitespace and a script suffix do not matter",
            MovieSubtitlesClient.SiteLanguage("DE") == "de"
            && MovieSubtitlesClient.SiteLanguage("DeU") == "de"
            && MovieSubtitlesClient.SiteLanguage("  GRE  ") == "gr"
            && MovieSubtitlesClient.SiteLanguage("Pt-Br") == "br"
            && MovieSubtitlesClient.SiteLanguage("zh-Hans") is null
            && MovieSubtitlesClient.SiteLanguage("uk-UA") == "ua");

        // ---- 1c. the rip bridge ------------------------------------------------------------------
        Check("every value of the form maps from its own spelling",
            MovieSubtitlesClient.Rips.Where(r => r.Length > 0)
                .All(r => MovieSubtitlesClient.RipFromQuality(r) == r),
            "found: " + string.Join(",", MovieSubtitlesClient.Rips.Take(9)
                .Select(r => r + "→" + MovieSubtitlesClient.RipFromQuality(r))));
        Check("WEB-DL stays WEB-DL and does not collapse into WEB",
            MovieSubtitlesClient.RipFromQuality("Samplemovie.2023.WEB-DL.x265") == "WEB-DL"
            && MovieSubtitlesClient.RipFromQuality("WEBRip") == "WEBRip"
            && MovieSubtitlesClient.RipFromQuality("WEB") == "WEB"
            && MovieSubtitlesClient.RipFromQuality("BluRay.x265-GROUP") == "BluRay",
            "source before codec: found " + MovieSubtitlesClient.RipFromQuality("Samplemovie.2023.WEB-DL.x265"));
        // THE RIP QUESTION: the site knows NO codec. tvst maps x265 to HEVC because its selection field
        // lists HEVC; here this value does not exist, and a codec as rip would be a claim about
        // the source that the site does not make. A codec alone therefore leaves the field EMPTY (the
        // site then stores no rip — an allowed value), while the SOURCE in the same name
        // still applies ("BluRay.x265" → BluRay).
        Check("a codec alone is NO rip here (x265 is not HEVC — the site has no codec)",
            MovieSubtitlesClient.RipFromQuality("x265") == string.Empty
            && MovieSubtitlesClient.RipFromQuality("1080p.x265.GRP") == string.Empty
            && MovieSubtitlesClient.RipFromQuality("HEVC") == string.Empty
            && MovieSubtitlesClient.RipFromQuality("H.265") == string.Empty,
            "found x265→'" + MovieSubtitlesClient.RipFromQuality("x265") + "'");
        Check("a source the site does not carry stays empty instead of borrowing another value",
            MovieSubtitlesClient.RipFromQuality("HDTV") == string.Empty
            && MovieSubtitlesClient.RipFromQuality("DVDSCR") == string.Empty
            && MovieSubtitlesClient.RipFromQuality("1080p") == string.Empty
            && MovieSubtitlesClient.RipFromQuality(null) == string.Empty
            && MovieSubtitlesClient.RipFromQuality("  ") == string.Empty,
            "HDTV→'" + MovieSubtitlesClient.RipFromQuality("HDTV") + "'");

        // ---- 2. the resolver: inverted titles, the year, no guessing ------------------------------
        Check("the title key undoes the article inversion of the site",
            MovieSubtitlesClient.TitleKey("Gridfilm, The") == MovieSubtitlesClient.TitleKey("The Gridfilm")
            && MovieSubtitlesClient.TitleKey("Old Man and the Sea, The")
                == MovieSubtitlesClient.TitleKey("The Old Man and the Sea")
            && MovieSubtitlesClient.TitleKey("Ocean's Thirteen") == "ocean's thirteen",
            "found: " + MovieSubtitlesClient.TitleKey("Gridfilm, The"));
        Check("the title key uses the same three adjustments as the series resolver (case, &/and/und, space)",
            MovieSubtitlesClient.TitleKey("Fast  &   Furious") == MovieSubtitlesClient.TitleKey("Fast and Furious")
            && MovieSubtitlesClient.TitleKey("Fast und Furious") == MovieSubtitlesClient.TitleKey("Fast and Furious")
            && MovieSubtitlesClient.TitleKey("  THE   GRIDFILM ") == MovieSubtitlesClient.TitleKey("The Gridfilm")
            && MovieSubtitlesClient.TitleKey(string.Empty).Length == 0,
            "found: " + MovieSubtitlesClient.TitleKey("Fast  &   Furious"));

        var oList = MovieSubtitlesClient.ParseMovieList(Fixture("movies-O.html"));
        Check("the film list of letter O parses into 487 rows (the download view counts only films with entries)",
            oList.Count == 487,
            "parsed " + oList.Count);
        Check("a row carries id, name, year and its flags",
            oList[0].Id == 21254 && oList[0].Name == "O Amor no Divã" && oList[0].Year == 2016
            && oList.First(f => f.Id == 239).Languages.Contains("ua"),
            "first row: " + oList[0]);
        Check("a year repeated inside the name is the year, not part of the name",
            oList.First(f => f.Id == 16856).Name == "Fine Beauty"
            && oList.First(f => f.Id == 16856).Year == 2002,
            "found: " + oList.First(f => f.Id == 16856).Name);
        Check("the inverted spelling of the site is kept in the name (the key undoes it)",
            oList.Any(f => f.Id == 15994 && f.Name == "Object of My Affection, The" && f.Year == 1998),
            "an entry ending in ', The' did not survive the parse");

        var dune = MovieSubtitlesClient.ParseMovieList(Fixture("search-arena.html"));
        Check("the 500-answer of search.php still parses into its five films",
            dune.Count == 5 && dune[0].Id == 607 && dune[0].Name == "Arena" && dune[0].Year == 1984,
            "parsed " + dune.Count + ": " + string.Join(" | ", dune.Select(d => d.Name + " (" + d.Year + ")")));
        Check("a bracketed part of a search title is not mistaken for the year",
            dune[4].Name == "Suna no onna (Woman of the Arenas AKA Woman in the Arenas)" && dune[4].Year == 1964,
            "found: " + dune[4].Name + " / " + dune[4].Year);

        var addList = MovieSubtitlesClient.ParseMovieList(Fixture("add-let-O.html"));
        var filtered = MovieSubtitlesClient.ParseMovieList(Fixture("add-filter-samplemovie.html"));
        Check("the upload view of the same letter parses too — and it is the longer list (492)",
            addList.Count == 492 && addList.Any(f => f.Id == 24811 && f.Name == "Samplemovie" && f.Year == 2023),
            "parsed " + addList.Count);
        Check("the filter view answers exactly one film",
            filtered.Count == 1 && filtered[0].Id == 24811 && filtered[0].Year == 2023,
            "parsed " + filtered.Count);
        Check("a page that lists nothing yields an empty list instead of throwing",
            MovieSubtitlesClient.ParseMovieList(string.Empty).Count == 0
            && MovieSubtitlesClient.ParseMovieList("<html><body>nope</body></html>").Count == 0);

        Check("Arena by year: 1984 and 2021 are two different films",
            MovieSubtitlesClient.ResolveMovie(dune, "Arena", 1984) == 607
            && MovieSubtitlesClient.ResolveMovie(dune, "Arena: Part One", 2021) == 24043,
            "1984→" + MovieSubtitlesClient.ResolveMovie(dune, "Arena", 1984)
            + ", 2021→" + MovieSubtitlesClient.ResolveMovie(dune, "Arena: Part One", 2021));
        Check("a wrong year is no hit — the year is not a hint",
            MovieSubtitlesClient.ResolveMovie(dune, "Arena", 2022) is null
            && MovieSubtitlesClient.ResolveMovie(dune, "Arena", 1999) is null,
            "2022→" + (MovieSubtitlesClient.ResolveMovie(dune, "Arena", 2022)?.ToString() ?? "<null>"));
        Check("the TMDb spelling finds the site's inverted title",
            MovieSubtitlesClient.ResolveMovie(oList, "The Opposite of Sex", 1998) == 9830
            && MovieSubtitlesClient.ResolveMovie(oList, "The Object of My Affection", 1998) == 15994,
            "The Opposite of Sex→" + (MovieSubtitlesClient.ResolveMovie(oList, "The Opposite of Sex", 1998)?.ToString() ?? "<null>"));
        Check("the comparison is narrow: no substring, no dropped article",
            MovieSubtitlesClient.ResolveMovie(oList, "Object of My Affection", 1998) is null
            && MovieSubtitlesClient.ResolveMovie(dune, "Dun", 1984) is null
            && MovieSubtitlesClient.ResolveMovie(oList, "Obey", 2018) == 21443,
            "an article-less spelling must not match an inverted title");
        var ambiguous = new[]
        {
            new MovieSubtitlesMovie(11, "Arena", 1984, Array.Empty<string>()),
            new MovieSubtitlesMovie(12, "Arena", 1984, Array.Empty<string>()),
        };
        Check("two candidates with the same name and year are NOT guessed",
            MovieSubtitlesClient.ResolveMovie(ambiguous, "Arena", 1984) is null
            && MovieSubtitlesClient.ResolveMovie(ambiguous, "Arena", null) is null
            && MovieSubtitlesClient.ResolveMovie(ambiguous, string.Empty, 1984) is null,
            "a guesshere would put a wrong id into the store");

        // ---- 3. the parsers against the pages the site served -------------------------------------
        var small = MovieSubtitlesClient.ParseMoviePage(Fixture("movie-24811.html"));
        Check("a film page yields its heading and its entries grouped by language",
            small.Name == "Samplemovie" && small.Year == 2023 && small.Entries.Count == 3
            && small.Sections.SequenceEqual(new[] { "en", "br" }),
            "found " + small.Name + " (" + small.Year + "), " + small.Entries.Count + " entries, sections "
            + string.Join(",", small.Sections));
        var first = small.Entries[0];
        Check("an entry carries the language of its FLAG plus rip, release, parts and id",
            first.SubtitleId == "132989" && first.Language == "en" && first.Rip == "WEB-DL"
            && first.Release == "MA" && first.Parts == 1 && first.Downloads == 315
            && first.Title == "Samplemovie 2023 english subtitles (WEB-DL.GRP)",
            "found: " + first);
        Check("an entry without rip or release in its cells keeps them empty instead of inventing them",
            small.Entries[2].Release == string.Empty && small.Entries[2].Rip == "BluRay"
            && small.Entries[2].Language == "br",
            "found: " + small.Entries[2]);

        var matrix = MovieSubtitlesClient.ParseMoviePage(Fixture("movie-4.html"));
        Check("the biggest film page yields 54 entries in 12 sections (no Ukrainian there)",
            matrix.Entries.Count == 54 && matrix.Sections.Count == 12 && !matrix.Sections.Contains("ua"),
            "found " + matrix.Entries.Count + " entries, " + matrix.Sections.Count + " sections");
        Check("free rip values of old entries survive as written (the nine are a WRITE list only)",
            matrix.Entries.Any(e => e.Rip == "1080p") && matrix.Entries.Any(e => e.Rip == "720p.BlueRay")
            && matrix.Entries.Any(e => e.Rip.Length == 0),
            "found: " + string.Join(",", matrix.Entries.Select(e => e.Rip).Distinct().Take(8)));

        var thirteen = MovieSubtitlesClient.ParseMoviePage(Fixture("movie-239.html"));
        Check("the page with all thirteen languages shows thirteen sections",
            thirteen.Sections.Count == 13 && thirteen.Sections.Contains("ua") && thirteen.Entries.Count == 51,
            "found " + thirteen.Sections.Count + " sections, " + thirteen.Entries.Count + " entries");
        Check("every entry names a language the page actually offers, and every id is unique",
            matrix.Entries.All(e => MovieSubtitlesClient.Languages.ContainsKey(e.Language))
            && thirteen.Entries.All(e => MovieSubtitlesClient.Languages.ContainsKey(e.Language))
            && matrix.Entries.Select(e => e.SubtitleId).Distinct().Count() == matrix.Entries.Count,
            "an entry whose language is unknown must be skipped, not guessed");
        Check("the section heading and the flag of the entry agree — the redundancy is a cross-check",
            thirteen.Entries.All(e => thirteen.Sections.Contains(e.Language)),
            "an entry names a language its section does not");

        var doubleYear = MovieSubtitlesClient.ParseMoviePage(Fixture("movie-16856.html"));
        Check("a year written twice in the heading is read once (Fine Beauty (2002) (2002))",
            doubleYear.Name == "Fine Beauty" && doubleYear.Year == 2002,
            "found: " + doubleYear.Name + " / " + doubleYear.Year);
        var emptyFilm = MovieSubtitlesClient.ParseMoviePage(Fixture("movie-6928.html"));
        Check("a film without subtitles is a page with no entries, not an error",
            emptyFilm.Entries.Count == 0 && emptyFilm.Sections.Count == 0 && emptyFilm.Year == 1999
            && emptyFilm.Downloads == 0,
            "found " + emptyFilm.Entries.Count + " entries, " + emptyFilm.Downloads + " downloads");

        var entryPage = MovieSubtitlesClient.ParseSubtitlePage(Fixture("subtitle-132989.html"));
        Check("an entry page parses film id, language, rip, release and file name",
            entryPage is not null && entryPage.IsUsable
            && entryPage.MovieId == 24811 && entryPage.MovieName == "Samplemovie" && entryPage.Year == 2023
            && entryPage.Language == "en" && entryPage.Rip == "WEB-DL" && entryPage.Release == "MA"
            && entryPage.FileNames.SequenceEqual(new[] { "Samplemovie.WEB-DL.GRP.en.srt" })
            && entryPage.Parts == 0 && entryPage.DownloadId == "132989",
            "found: " + entryPage);
        var partsEntry = MovieSubtitlesClient.ParseSubtitlePage(Fixture("subtitle-2058.html"));
        Check("an entry that states parts=2 lists its candidate names — a hint, not the archive",
            partsEntry is not null && partsEntry.Parts == 2 && partsEntry.Language == "ru"
            && partsEntry.FileNames.Count == 4
            && partsEntry.FileNames[0] == "Gridfilm The.part1.ru.srt"
            && partsEntry.FileNames[1] == "Gridfilm The.part2.ru.srt"
            && partsEntry.MovieId == 4 && partsEntry.Rip == string.Empty,
            "the page names five, one of them twice: " + string.Join(" | ", partsEntry?.FileNames ?? Array.Empty<string>()));
        Check("an unknown entry id is not an entry — HTTP 200 with garbage parses to null",
            MovieSubtitlesClient.ParseSubtitlePage(Fixture("subtitle-unknown.html")) is null
            && MovieSubtitlesClient.ParseSubtitlePage(string.Empty) is null,
            "the page states 'Download () subtitles' and 'size: 9140 kb'; nothing of it is a subtitle");

        // ---- 3b. the redirect target ---------------------------------------------------------------
        Check("the relative Location of the download survives, brackets and all",
            MovieSubtitlesClient.ParseDownloadTarget("files/Samplemovie_2023.WEB-DL.GRP.en.zip")
                == "files/Samplemovie_2023.WEB-DL.GRP.en.zip"
            && MovieSubtitlesClient.ParseDownloadTarget("files/Gridfilm_The_1999.ru(2).zip")
                == "files/Gridfilm_The_1999.ru(2).zip",
            "found: " + MovieSubtitlesClient.ParseDownloadTarget("files/Gridfilm_The_1999.ru(2).zip"));
        Check("the target becomes an absolute address without escaping the brackets away",
            MovieSubtitlesClient.DownloadUrl("files/Gridfilm_The_1999.ru(2).zip")
                == "https://www.moviesubtitles.org/files/Gridfilm_The_1999.ru(2).zip"
            && MovieSubtitlesClient.DownloadUrl("/files/Ocean´s Rising.zip")
                == "https://www.moviesubtitles.org/files/Ocean%C2%B4s%20Rising.zip",
            "found: " + MovieSubtitlesClient.DownloadUrl("files/Gridfilm_The_1999.ru(2).zip")
            + " / " + MovieSubtitlesClient.DownloadUrl("/files/Ocean´s Rising.zip"));
        Check("an unknown id redirects to 'files/' — that is the error signature, not a target",
            MovieSubtitlesClient.ParseDownloadTarget("files/") is null
            && MovieSubtitlesClient.ParseDownloadTarget("files") is null
            && MovieSubtitlesClient.ParseDownloadTarget(string.Empty) is null
            && MovieSubtitlesClient.ParseDownloadTarget(null) is null
            && MovieSubtitlesClient.ParseDownloadTarget("https://www.moviesubtitles.org/files/A.zip")
                == "https://www.moviesubtitles.org/files/A.zip",
            "found: " + (MovieSubtitlesClient.ParseDownloadTarget("files/") ?? "<null>"));
        Check("a ZIP is recognised from its own bytes, a page is not",
            MovieSubtitlesClient.IsZip(new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00 })
            && !MovieSubtitlesClient.IsZip(Encoding.UTF8.GetBytes("<html>kein zip</html>"))
            && !MovieSubtitlesClient.IsZip(Array.Empty<byte>()));

        // ---- 4. the upload ------------------------------------------------------------------------
        var data = Encoding.UTF8.GetBytes("1\r\n00:00:01,000 --> 00:00:02,000\r\nhello\r\n");
        Check("a valid upload is accepted",
            BuildOk(data) is { } ok && ok.Fields.Count == 6,
            "a build without author has six text fields");
        var upload = BuildOk(data)!;
        Check("the parts leave in the form's own order",
            upload.Fields.Select(f => f.Key)
                .SequenceEqual(new[] { "tvid", "lang", "rip", "release", "comments", "go" })
            && upload.Parts.Select(p => p.Name)
                .SequenceEqual(new[] { "tvid", "lang", "rip", "release", "UFile", "comments", "go" }),
            "found: " + string.Join(",", upload.Parts.Select(p => p.Name)));
        Check("go is 1, tvid is the film id, and lang is the SITE's code — even from an ISO code",
            upload.Fields.Single(f => f.Key == "go").Value == "1"
            && upload.Fields.Single(f => f.Key == "tvid").Value == "24811"
            && upload.Fields.Single(f => f.Key == "lang").Value == "gr"
            && upload.LanguageName == "greek" && upload.SiteCode == "gr",
            "an ISO code (gre) must be sent as the select value (gr)");
        Check("the author field is NOT sent when it is empty, and is sent when it is set",
            !upload.Fields.Any(f => f.Key == "author")
            && BuildOk(data, author: "Hermes")!.Fields.Single(f => f.Key == "author").Value == "Hermes",
            "an absent part is the only way to keep whatever the page pre-fills");
        Check("release carries the release GROUP, never the file name",
            upload.Fields.Single(f => f.Key == "release").Value == "GRP"
            && upload.ReleaseGroup == "GRP",
            "found: '" + upload.Fields.Single(f => f.Key == "release").Value + "'");
        Check("a release name that states no group sends an empty release field",
            BuildOk(data, releaseName: "Samplemovie (2023)")!.ReleaseGroup == string.Empty
            && BuildOk(data, releaseName: null)!.ReleaseGroup == string.Empty,
            "found: '" + BuildOk(data, releaseName: "Samplemovie (2023)")!.ReleaseGroup + "'");
        Check("comments carries ids, film title, year and release (UP-35, UP-17)",
            upload.Fields.Single(f => f.Key == "comments").Value
                == Jellyfin.Plugin.SubScribe.Api.Endpoints.UploadComment.Movie(
                    "tt15398776", "872585", "Samplemovie", 2023,
                    "Samplemovie.2023.1080p.WEB-DL.DDP5.1.Atmos.H.264-GRP")
            && MovieSubtitlesClient.Comment(872585, "tt15398776")
                == TvSubtitlesClient.Comment(872585, "tt15398776")
            && MovieSubtitlesClient.Comment(872585, null) == "TMDb: 872585"
            && !MovieSubtitlesClient.Comment(872585, "tt15398776").Contains("Sub Scribe", StringComparison.Ordinal),
            "found: " + MovieSubtitlesClient.Comment(872585, "tt15398776"));
        Check("UFile2 and UFile3 are sent only when given, and then in their slots",
            upload.Files.Count == 1 && upload.Parts.Single(p => p.Name == "UFile").FileName == "Samplemovie.WEB-DL.GRP.gr.srt",
            "found " + upload.Files.Count + " file parts");
        var twoCds = BuildOk(
            data,
            extraFiles: new[]
            {
                new MovieSubtitlesUploadFile("Samplemovie.CD2.srt", data),
                new MovieSubtitlesUploadFile("Samplemovie.CD3.srt", data),
            })!;
        Check("a multi-CD upload puts the extra files behind UFile, before the comments",
            twoCds.Parts.Select(p => p.Name).SequenceEqual(new[]
            {
                "tvid", "lang", "rip", "release", "UFile", "UFile2", "UFile3", "comments", "go",
            }),
            "found: " + string.Join(",", twoCds.Parts.Select(p => p.Name)));

        var (body, boundary) = MovieSubtitlesClient.BuildUploadBody(upload);
        var text = Encoding.UTF8.GetString(body);
        Check("the body carries the file part with its name and octet-stream type",
            text.Contains("name=\"UFile\"; filename=\"Samplemovie.WEB-DL.GRP.gr.srt\"", StringComparison.Ordinal)
            && text.Contains("Content-Type: application/octet-stream", StringComparison.Ordinal));
        Check("every text field is a part of its own",
            upload.Fields.All(f => text.Contains("name=\"" + f.Key + "\"\r\n\r\n" + f.Value, StringComparison.Ordinal)));
        Check("the body opens with the boundary and closes with the double one",
            text.StartsWith("--" + boundary + "\r\n", StringComparison.Ordinal)
            && text.EndsWith("--" + boundary + "--\r\n", StringComparison.Ordinal));
        Check("the subtitle bytes are inside the body unchanged",
            body.AsSpan().IndexOf(data) >= 0);

        // ---- 4b. refusals — none of them touches the network --------------------------------------
        var handler = new CountingHandler();
        var client = new MovieSubtitlesClient(new HttpClient(handler));
        Check("movie id 0 is refused (the form would file it under no film)",
            Refused(() => Build(movieId: 0, data: data)));
        Check("an unknown language is refused, an ISO code is not",
            Refused(() => Build(lang: "xx", data: data))
            && Refused(() => Build(lang: string.Empty, data: data))
            && Refused(() => Build(lang: null, data: data))
            && !Refused(() => Build(lang: "gre", data: data)));
        Check("the refusal names the site's own thirteen codes in one line",
            Refusal(() => Build(lang: "xx", data: data)) is { } message
            && message.Contains("language must be one of the site's codes", StringComparison.Ordinal)
            && message.Contains("br", StringComparison.Ordinal)
            && message.Contains("ua", StringComparison.Ordinal)
            && !message.Contains("'xx'", StringComparison.Ordinal),
            "found: " + (Refusal(() => Build(lang: "xx", data: data)) ?? "<no refusal>"));
        Check("a rip outside the nine is refused — HDTV is tvst, not this site",
            Refused(() => Build(rip: "HDTV", data: data))
            && Refused(() => Build(rip: "HEVC", data: data))
            && !Refused(() => Build(rip: string.Empty, data: data))
            && !Refused(() => Build(rip: "WEB-DL", data: data)));
        Check("an upload without any id is refused — the comments field would carry only us",
            Refused(() => MovieSubtitlesClient.BuildUpload(
                24811, "en", null, "x.srt", data, "WEB-DL", null, null, null)));
        Check("an empty file, a wrong extension and a third extra file are refused",
            Refused(() => Build(data: Array.Empty<byte>()))
            && Refused(() => Build(fileName: "x.ass", data: data))
            && Refused(() => Build(data: data, extraFiles: new[]
            {
                new MovieSubtitlesUploadFile("a.srt", data),
                new MovieSubtitlesUploadFile("b.srt", data),
                new MovieSubtitlesUploadFile("c.srt", data),
            })));
        Check("a refused upload built no request at all",
            handler.Requests == 0);

        // ---- 4c. dry run against a counting handler ----------------------------------------------
        var dry = await client.UploadAsync(upload).ConfigureAwait(false);
        Check("a dry run says it sent nothing and still reports the body size",
            !dry.Sent && dry.Status is null && handler.Requests == 0 && dry.BodyBytes == body.Length,
            "requests=" + handler.Requests + ", bytes=" + dry.BodyBytes);
        var real = await client.UploadAsync(upload, dryRun: false).ConfigureAwait(false);
        Check("a real run posts multipart to add.php with the form page as referer",
            real.Sent && handler.Requests == 1
            && handler.LastUrl == "https://www.moviesubtitles.org/add.php"
            && handler.LastReferer == "https://www.moviesubtitles.org/add.php?tvid=24811"
            && handler.LastContentType!.StartsWith("multipart/form-data; boundary=", StringComparison.Ordinal),
            "url=" + handler.LastUrl + ", referer=" + handler.LastReferer);
        Check("the answer is stripped of tags and collapsed",
            real.Response == "ok" && handler.RepliedWith == 200,
            "found: " + (real.Response ?? "<null>"));

        // ---- 4e. TM-14: the UPLOAD ENDPOINT — built against fixtures, sent to nobody ------------
        // In this stage no POST goes to the site. The endpoint is driven here exclusively with
        // a counting handler: what it builds, what it refuses, and what it reports for a response without
        // an id. Dry run is the default, so a wrongly wired caller cannot send anything.
        var endpointHandler = new CountingHandler();
        var endpointClient = new MovieSubtitlesClient(new HttpClient(endpointHandler));
        var endpoint = new MovieSubtitlesUploadEndpoint(endpointClient);

        static UploadTicket FilmTicket(
            string lang = "gre", int season = 0, int episode = 0, bool seasonPack = false,
            int? movieId = 24811, int year = 2023, string title = "Samplemovie", string tmdb = "872585",
            string imdb = "tt15398776", string? release = "Samplemovie.2023.1080p.WEB-DL.DDP5.1.Atmos.H.264-GRP",
            byte[]? data = null, string? rip = "WEB-DL") =>
            new(title, imdb, tmdb, season, episode, lang, "Samplemovie.WEB-DL.GRP.gr.srt",
                data ?? Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:03,000\nEin Satz.\n\n"),
                rip, release, HearingImpaired: false, DoubleEpisode: false, SeasonPack: seasonPack,
                TvstShowId: null, MsubMovieId: movieId, MovieYear: year);

        Check("the film address is wired and names itself",
            endpoint.Provider == SubtitleProvider.MovieSubtitles && endpoint.Wired,
            "provider=" + endpoint.Provider);

        var serieAmFilmEndpunkt = await endpoint.SendAsync(FilmTicket(season: 2, episode: 5)).ConfigureAwait(false);
        Check("a ticket with season and episode is refused — a film has neither (TM-14)",
            !serieAmFilmEndpunkt.Ok && endpointHandler.Requests == 0
            && serieAmFilmEndpunkt.Reason!.Contains("no season and no episode", StringComparison.Ordinal),
            "found: " + serieAmFilmEndpunkt.Reason);

        var packAmFilmEndpunkt = await endpoint.SendAsync(FilmTicket(seasonPack: true)).ConfigureAwait(false);
        Check("a season pack is refused — this source uploads one film file (TM-14)",
            !packAmFilmEndpunkt.Ok && packAmFilmEndpunkt.Reason!.Contains("no season packs", StringComparison.Ordinal),
            "found: " + packAmFilmEndpunkt.Reason);

        var fremdeSprache = await endpoint.SendAsync(FilmTicket(lang: "xx")).ConfigureAwait(false);
        Check("a language the site does not carry is refused, before anything is built (TM-14)",
            !fremdeSprache.Ok && fremdeSprache.Reason!.Contains("has no language 'xx'", StringComparison.Ordinal),
            "found: " + fremdeSprache.Reason);

        var ohneNummer = await endpoint.SendAsync(FilmTicket(movieId: null, year: 0)).ConfigureAwait(false);
        Check("without the film number AND without a year nothing is guessed — refused (TM-14)",
            !ohneNummer.Ok && ohneNummer.Reason!.Contains("title AND its year", StringComparison.Ordinal),
            "found: " + ohneNummer.Reason);
        Check("a refused ticket built no request at all — not even a search",
            endpointHandler.Requests == 0, "requests=" + endpointHandler.Requests);

        // The dry run is the default: it builds the same payload and sends nothing.
        var trocken = await endpoint.SendAsync(FilmTicket()).ConfigureAwait(false);
        Check("a dry run reports the body it WOULD send and sends nothing (TM-14)",
            trocken.Ok && trocken.DryRun && trocken.Id is null && trocken.Answer is null
            && trocken.Bytes > 0 && endpointHandler.Requests == 0,
            "bytes=" + trocken.Bytes + ", requests=" + endpointHandler.Requests);

        // The sharp path — against the count handler, NOT against the site. It proves that the endpoint
        // sends the form fields in the site's order and passes the response through.
        var scharf = new MovieSubtitlesUploadEndpoint(new MovieSubtitlesClient(new HttpClient(endpointHandler)), dryRun: false);
        var angenommen = await scharf.SendAsync(FilmTicket()).ConfigureAwait(false);
        var gesendeterRumpf = endpointHandler.LastBody == null ? string.Empty : Encoding.UTF8.GetString(endpointHandler.LastBody);
        Check("a real send posts the form's fields in the form's order, release field carries the group only and the full release moves to the comment (TM-14, UP-17)",
            endpointHandler.Requests == 1
            && gesendeterRumpf.Contains("name=\"tvid\"\r\n\r\n24811", StringComparison.Ordinal)
            && gesendeterRumpf.Contains("name=\"lang\"\r\n\r\ngr", StringComparison.Ordinal)
            && gesendeterRumpf.Contains("name=\"rip\"\r\n\r\nWEB-DL", StringComparison.Ordinal)
            && gesendeterRumpf.Contains("name=\"release\"\r\n\r\nGRP", StringComparison.Ordinal)
            && gesendeterRumpf.Contains("name=\"comments\"\r\n\r\nIMDb: tt15398776 / TMDb: 872585 — Samplemovie — 2023 — Release: Samplemovie.2023.1080p.WEB-DL.DDP5.1.Atmos.H.264-GRP", StringComparison.Ordinal)
            // author is omitted as long as the plugin names none — a missing part overwrites nothing
            && !gesendeterRumpf.Contains("name=\"author\"", StringComparison.Ordinal)
            && gesendeterRumpf.Contains("name=\"UFile\"; filename=\"Samplemovie.WEB-DL.GRP.gr.srt\"", StringComparison.Ordinal)
            && gesendeterRumpf.IndexOf("name=\"tvid\"", StringComparison.Ordinal)
               < gesendeterRumpf.IndexOf("name=\"comments\"", StringComparison.Ordinal)
            && gesendeterRumpf.IndexOf("name=\"comments\"", StringComparison.Ordinal)
               < gesendeterRumpf.LastIndexOf("name=\"go\"", StringComparison.Ordinal),
            "body: " + (gesendeterRumpf.Length > 400 ? gesendeterRumpf[..400] : gesendeterRumpf));

        Check("an answer with 2xx is reported as ACCEPTED with NO id — never an invented one (TM-14)",
            angenommen.Ok && !angenommen.DryRun && angenommen.Id is null
            && angenommen.Answer == "ok" && angenommen.Reason is null,
            "ok=" + angenommen.Ok + " id=" + (angenommen.Id ?? "<null>") + " answer=" + angenommen.Answer);

        var eigeneKennung = Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.OwnUploadId(
            SubtitleProvider.MovieSubtitles, "abc123", "Samplemovie.2023.1080p.WEB-DL", new DateTime(2026, 11, 15, 18, 4, 5, DateTimeKind.Utc));
        var kennungTeile = eigeneKennung.Split(':');
        Check("the mark for an id-less upload is ours, prefixed with the source (TM-12/TM-14)",
            kennungTeile.Length == 4
            && kennungTeile[0] == "own" && kennungTeile[1] == "moviesubtitles"
            && kennungTeile[2] == "20261115T180405Z"
            && kennungTeile[3].Length == 8
            && kennungTeile[3].All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))
            && Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.IsOwnUploadId(eigeneKennung)
            && eigeneKennung != Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.OwnUploadId(
                SubtitleProvider.MovieSubtitles, "abc124", "Samplemovie.2023.1080p.WEB-DL", new DateTime(2026, 11, 15, 18, 4, 5, DateTimeKind.Utc)),
            "found: " + eigeneKennung);

        endpointHandler.Status = HttpStatusCode.InternalServerError;
        endpointHandler.Body = "<html><b>error:</b> no such film</html>";
        var abgelehnt = await scharf.SendAsync(FilmTicket(movieId: 999999)).ConfigureAwait(false);
        Check("a non-2xx answer is a refusal that quotes the status and passes the site's text through (TM-14)",
            !abgelehnt.Ok && abgelehnt.Reason == "HTTP 500"
            // the site text is passed through (only tags/whitespace collapsed) — not interpreted
            && abgelehnt.Answer!.StartsWith("error:", StringComparison.Ordinal)
            && abgelehnt.Answer!.Contains("no such film", StringComparison.Ordinal)
            && abgelehnt.Id is null,
            "reason=" + abgelehnt.Reason + " answer=" + abgelehnt.Answer);
        endpointHandler.Status = HttpStatusCode.OK;
        endpointHandler.Body = "<html><b>ok</b>\n</html>";

        // ---- 4g. TM-16: the quality goes through the mapping of the movie page, NOT raw into the form --
        // Measured 2026-11-15 on jf-test: the chain passed the quality of the release name raw into the
        // ticket (measured "web"), BuildUpload rejected it — "rip must be empty or one of: DVDRip,
        // BluRay, BrRip, BDRip, HDRip, WEB, WEBRip, WEB-DL (Parameter 'upload')" —, and the endpoint
        // turned that into Ok=false. Only the EMPTY value got through, so EVERY movie upload failed.
        // The mapping now sits ONCE in the endpoint (MovieSubtitlesClient.RipFromQuality), before the
        // dry-run switch; the chain still passes the raw quality through.
        var ripFaelle = new (string Roh, string Erwartet)[]
        {
            ("web", "WEB"),
            ("1080p BluRay x264", "BluRay"),
            ("WEB-DL", "WEB-DL"),      // this site knows it — the tvst mapping turns it into "WEB"
            ("HDTV", string.Empty),    // this site does NOT know it (that is tvst)
            ("x265", string.Empty),    // a codec alone is no source
            (string.Empty, string.Empty),
        };

        var rohAngenommen = new List<string>();
        var rumpfGleich = new List<string>();
        var rumpfAbweichend = new List<string>();
        var rohBytes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var fall in ripFaelle)
        {
            var roh = await endpoint.SendAsync(FilmTicket(rip: fall.Roh)).ConfigureAwait(false);
            var ziel = await endpoint.SendAsync(FilmTicket(rip: fall.Erwartet)).ConfigureAwait(false);
            rohBytes[fall.Roh] = roh.Bytes;
            if (roh.Ok && roh.DryRun && roh.Reason is null)
            {
                rohAngenommen.Add(fall.Roh);
            }
            else
            {
                rumpfAbweichend.Add("\"" + fall.Roh + "\" REFUSED: " + roh.Reason);
            }

            if (roh.Bytes == ziel.Bytes)
            {
                rumpfGleich.Add(fall.Roh);
            }
            else
            {
                rumpfAbweichend.Add("\"" + fall.Roh + "\" " + roh.Bytes + " != \"" + fall.Erwartet + "\" " + ziel.Bytes);
            }
        }

        Check("a raw quality passes through the movie endpoint — the measured Ok=false case is gone (TM-16)",
            rohAngenommen.Count == ripFaelle.Length,
            "angenommen: " + string.Join(", ", rohAngenommen) + " | " + string.Join("; ", rumpfAbweichend));

        Check("the payload of the raw value is byte-identical to the payload of its mapped value — dry run as well as live (TM-16)",
            rumpfGleich.Count == ripFaelle.Length,
            "gleich: " + string.Join(", ", rumpfGleich) + " | " + string.Join("; ", rumpfAbweichend));

        // The sharp path goes against a count handler, NOT against the site: it proves what is in the payload.
        var ripHandler = new CountingHandler();
        var ripScharf = new MovieSubtitlesUploadEndpoint(new MovieSubtitlesClient(new HttpClient(ripHandler)), dryRun: false);
        var webScharf = await ripScharf.SendAsync(FilmTicket(rip: "web")).ConfigureAwait(false);
        var webRumpf = ripHandler.LastBody == null ? string.Empty : Encoding.UTF8.GetString(ripHandler.LastBody);
        Check("'web' goes out as 'WEB', and the dry run names the same length (TM-16)",
            webScharf.Ok && ripHandler.Requests == 1
            && webRumpf.Contains("name=\"rip\"\r\n\r\nWEB\r\n", StringComparison.Ordinal)
            && !webRumpf.Contains("name=\"rip\"\r\n\r\nWEB-", StringComparison.Ordinal)
            && ripHandler.LastBody!.Length == rohBytes["web"],
            "requests=" + ripHandler.Requests + ", trocken=" + rohBytes["web"]
            + ", ernst=" + (ripHandler.LastBody?.Length ?? 0)
            + ", rumpf=" + (webRumpf.Length > 300 ? webRumpf[..300] : webRumpf));

        var hdtvScharf = await ripScharf.SendAsync(FilmTicket(rip: "HDTV")).ConfigureAwait(false);
        var hdtvRumpf = ripHandler.LastBody == null ? string.Empty : Encoding.UTF8.GetString(ripHandler.LastBody);
        var x265Trocken = await endpoint.SendAsync(FilmTicket(rip: "x265")).ConfigureAwait(false);
        Check("HDTV and x265 send the EMPTY rip field — allowed, nothing invented (TM-16)",
            hdtvScharf.Ok && ripHandler.Requests == 2
            && hdtvRumpf.Contains("name=\"rip\"\r\n\r\n\r\n", StringComparison.Ordinal)
            && x265Trocken.Ok && rohBytes["x265"] == rohBytes[string.Empty],
            "hdtv-requests=" + ripHandler.Requests
            + ", x265-Bytes=" + rohBytes["x265"] + ", leer-Bytes=" + rohBytes[string.Empty]);

        var webdlScharf = await ripScharf.SendAsync(FilmTicket(rip: "WEB-DL")).ConfigureAwait(false);
        var webdlRumpf = ripHandler.LastBody == null ? string.Empty : Encoding.UTF8.GetString(ripHandler.LastBody);
        Check("WEB-DL stays WEB-DL — the tvst mapping ('WEB-DL' -> 'WEB') is NOT borrowed (TM-16)",
            webdlScharf.Ok && ripHandler.Requests == 3
            && webdlRumpf.Contains("name=\"rip\"\r\n\r\nWEB-DL\r\n", StringComparison.Ordinal)
            && TvSubtitlesClient.RipFromQuality("WEB-DL") == "WEB",
            "rumpf=" + (webdlRumpf.Length > 300 ? webdlRumpf[..300] : webdlRumpf));

        // ---- 4h. TM-16: CREATE A MOVIE — with duplicate protection and honest id ------------
        // User request 2026-11-16: "Then test creating a new one once". A movie that the site does NOT
        // list should be created on upload. Only the form is covered (name, year, go); what the
        // site ANSWERS to the POST is not covered. Therefore the id is looked up, not guessed —
        // and the duplicate protection decides beforehand. No POST against the site: everything against
        // count handlers.
        var anlage = MovieSubtitlesClient.BuildAddMovie("  Sample Film  ", 2026);
        Check("the creation form carries name, year, go in the order of the page (TM-16)",
            anlage.Fields.Count == 3
            && anlage.Fields[0].Key == "name" && anlage.Fields[0].Value == "Sample Film"
            && anlage.Fields[1].Key == "year" && anlage.Fields[1].Value == "2026"
            && anlage.Fields[2].Key == "go" && anlage.Fields[2].Value == "1"
            && anlage.Name == "Sample Film" && anlage.Year == 2026,
            "fields: " + string.Join(",", anlage.Fields.Select(f => f.Key + "=" + f.Value)));

        var (anlageRumpf, _) = MovieSubtitlesClient.BuildAddMovieBody(anlage);
        var anlageText = Encoding.UTF8.GetString(anlageRumpf);
        Check("the body carries exactly these three fields, in this order — and nothing else (TM-16)",
            anlageText.Contains("name=\"name\"\r\n\r\nSample Film\r\n", StringComparison.Ordinal)
            && anlageText.Contains("name=\"year\"\r\n\r\n2026\r\n", StringComparison.Ordinal)
            && anlageText.Contains("name=\"go\"\r\n\r\n1\r\n", StringComparison.Ordinal)
            && anlageText.IndexOf("name=\"name\"", StringComparison.Ordinal)
               < anlageText.IndexOf("name=\"year\"", StringComparison.Ordinal)
            && anlageText.IndexOf("name=\"year\"", StringComparison.Ordinal)
               < anlageText.IndexOf("name=\"go\"", StringComparison.Ordinal)
            && !anlageText.Contains("filename=", StringComparison.Ordinal)
            && !anlageText.Contains("tvid", StringComparison.Ordinal),
            "body: " + anlageText);

        var anlageLeer = new AddMovieSiteHandler();
        var anlageLeerClient = new MovieSubtitlesClient(new HttpClient(anlageLeer));
        var jahrGrenze = MovieSubtitlesClient.MaxAddMovieYear;
        Check("an empty name and an implausible year are refused BEFORE sending — without a request (TM-16)",
            Refused(() => MovieSubtitlesClient.BuildAddMovie("   ", 2026))
            && Refused(() => MovieSubtitlesClient.BuildAddMovie(string.Empty, 2026))
            && Refused(() => MovieSubtitlesClient.BuildAddMovie("X", 1887))
            && Refused(() => MovieSubtitlesClient.BuildAddMovie("X", jahrGrenze + 1))
            // the limits themselves are allowed — and a one-letter title too (there is the movie "X")
            && !Refused(() => MovieSubtitlesClient.BuildAddMovie("X", 1888))
            && !Refused(() => MovieSubtitlesClient.BuildAddMovie("X", jahrGrenze))
            && anlageLeer.Posts == 0 && anlageLeer.Gets == 0,
            "grenze=" + jahrGrenze + ", posts=" + anlageLeer.Posts);

        // Dry run: the same body, no byte on the wire. The length is that of the live case,
        // because the payload is built BEFORE the switch — as with the upload (TM-16).
        var anlageTrocken = await anlageLeerClient.AddMovieAsync(anlage).ConfigureAwait(false);
        Check("the dry run builds the same body and sends nothing (TM-16)",
            anlageTrocken.Outcome == MovieSubtitlesAddOutcome.DryRun && !anlageTrocken.Ok
            && anlageTrocken.Status is null && anlageTrocken.MovieId is null
            && anlageTrocken.BodyBytes == anlageRumpf.Length
            && anlageLeer.Posts == 0 && anlageLeer.Gets == 0,
            "bytes=" + anlageTrocken.BodyBytes + " expectedCount=" + anlageRumpf.Length
            + " posts=" + anlageLeer.Posts + " gets=" + anlageLeer.Gets);

        // The real case against a count handler: POST to /add-movie.php, then the follow-up search.
        var anlageSeite = new AddMovieSiteHandler();
        anlageSeite.Films.Add((4242, "Sample Film", 2026));
        var anlageClient = new MovieSubtitlesClient(new HttpClient(anlageSeite));
        var anlageErnst = await anlageClient.AddMovieAsync(anlage, dryRun: false).ConfigureAwait(false);
        var gesendeteAnlage = anlageSeite.LastPostBody == null
            ? string.Empty
            : Encoding.UTF8.GetString(anlageSeite.LastPostBody);
        Check("the live case posts multipart to /add-movie.php and reads the id from the follow-up search (TM-16)",
            anlageErnst.Ok && anlageErnst.Outcome == MovieSubtitlesAddOutcome.Created
            && anlageErnst.MovieId == 4242 && anlageSeite.Posts == 1 && anlageSeite.Gets >= 1
            && anlageSeite.LastPostUrl == "https://www.moviesubtitles.org/add-movie.php"
            && anlageSeite.LastReferer == "https://www.moviesubtitles.org/add-movie.php"
            && anlageSeite.LastContentType!.StartsWith("multipart/form-data; boundary=", StringComparison.Ordinal)
            && gesendeteAnlage.Contains("name=\"name\"\r\n\r\nSample Film\r\n", StringComparison.Ordinal)
            && anlageErnst.BodyBytes == anlageRumpf.Length,
            "outcome=" + anlageErnst.Outcome + " id=" + (anlageErnst.MovieId?.ToString() ?? "<null>")
            + " posts=" + anlageSeite.Posts + " gets=" + anlageSeite.Gets
            + " url=" + (anlageSeite.LastPostUrl ?? "<null>")
            + " bytes=" + anlageErnst.BodyBytes + "/" + anlageRumpf.Length);

        // An HTTP error is NOT an acceptance: Ok=false, the status is the reason, no follow-up search.
        var fehlerSeite = new AddMovieSiteHandler
        {
            PostStatus = HttpStatusCode.InternalServerError,
            PostBody = "<html><b>error:</b> could not add movie</html>",
        };
        var anlageFehler = await new MovieSubtitlesClient(new HttpClient(fehlerSeite))
            .AddMovieAsync(anlage, dryRun: false).ConfigureAwait(false);
        Check("an HTTP error on creation is Ok=false with the status as reason (TM-16)",
            !anlageFehler.Ok && anlageFehler.Outcome == MovieSubtitlesAddOutcome.HttpError
            && anlageFehler.Reason == "HTTP 500" && anlageFehler.Status == 500
            && anlageFehler.MovieId is null
            && anlageFehler.Response!.Contains("could not add movie", StringComparison.Ordinal)
            && fehlerSeite.Posts == 1 && fehlerSeite.Gets == 0,
            "ok=" + anlageFehler.Ok + " reason=" + anlageFehler.Reason
            + " gets=" + fehlerSeite.Gets + " answer=" + anlageFehler.Response);

        // CREATED, ID NOT READABLE: the POST is accepted, the follow-up search finds nothing. Then
        // NO number is invented — and all spellings are queried before that is decided. The body
        // is the REAL response of the site from 2026-11-16 (8467 bytes, "Movie has been added. Thank you.").
        var stummSeite = new AddMovieSiteHandler { PostBody = Fixture("add-movie-added.html") };
        var stumm = await new MovieSubtitlesClient(new HttpClient(stummSeite))
            .AddMovieAsync(MovieSubtitlesClient.BuildAddMovie("The Gridfilm", 2026), dryRun: false)
            .ConfigureAwait(false);
        Check("created without readable id: honest result with the text of the answer, no invented number (TM-16)",
            stumm.Ok && stumm.Outcome == MovieSubtitlesAddOutcome.CreatedIdUnknown
            && stumm.MovieId is null && stumm.Status == 200
            && stumm.Response!.Contains("Movie has been added", StringComparison.Ordinal)
            && stumm.Response!.Contains("Thank you", StringComparison.Ordinal)
            && stummSeite.Posts == 1 && stummSeite.Gets == 12
            && stummSeite.Queries.Take(3).SequenceEqual(new[] { "The Gridfilm", "Gridfilm", "Gridfilm, The" })
            && stummSeite.Queries.Count == 12,
            "outcome=" + stumm.Outcome + " gets=" + stummSeite.Gets
            + " queries=" + string.Join(" | ", stummSeite.Queries));

        // SR-46-Nachtrag 2: MsubMovieLookup refuses creation when no year is known.
        var lookupOhneJahr = new AddMovieSiteHandler();
        var clientOhneJahr = new MovieSubtitlesClient(new HttpClient(lookupOhneJahr));
        var ohneJahr0 = await new MsubMovieLookup(clientOhneJahr)
            .FindOrCreateAsync("Mystery Film", 0, dryRun: false, CancellationToken.None)
            .ConfigureAwait(false);
        var ohneJahrNull = await new MsubMovieLookup(clientOhneJahr)
            .FindOrCreateAsync("Mystery Film", null, dryRun: false, CancellationToken.None)
            .ConfigureAwait(false);
        Check("without a known year no movie is created (SR-46-addendum 2)",
            ohneJahr0.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.NotAskable
            && ohneJahr0.TitleId is null
            && ohneJahrNull.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.NotAskable
            && ohneJahrNull.TitleId is null
            && lookupOhneJahr.Posts == 0 && lookupOhneJahr.Gets == 0,
            "state0=" + ohneJahr0.State + " stateNull=" + ohneJahrNull.State
            + " posts=" + lookupOhneJahr.Posts + " gets=" + lookupOhneJahr.Gets);

        // ---- 4h2. TM-16: the ANSWER to add-movie.php is read — at the real bytes ----------
        // Live measured on 2026-11-16 with two real POSTs (multipart, go=1): success = HTTP 200, 8467
        // bytes, "Movie has been added. Thank you."; refused = HTTP 200, 8459 bytes, "This Movie
        // already exist". Both fixtures are these responses, unchanged. A third sentence is NOT
        // measured — and the unchanged form (8399 bytes) is the live response to a POST that
        // creates nothing: it carries no marker.
        var clientQuelle = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/MovieSubtitlesClient.cs"));
        Check("the two measured responses are recognized by their marker, everything else is NOT a creation (TM-16)",
            MovieSubtitlesClient.ClassifyAddMovieAnswer("Movie has been added. Thank you.")
                == MovieSubtitlesAddOutcome.Created
            && MovieSubtitlesClient.ClassifyAddMovieAnswer("This Movie already exist")
                == MovieSubtitlesAddOutcome.Exists
            && MovieSubtitlesClient.ClassifyAddMovieAnswer(Fixture("add-movie.html"))
                == MovieSubtitlesAddOutcome.Rejected
            && MovieSubtitlesClient.ClassifyAddMovieAnswer(string.Empty) == MovieSubtitlesAddOutcome.Rejected
            && MovieSubtitlesClient.AddMovieCreatedMarker == "Movie has been added"
            && MovieSubtitlesClient.AddMovieExistsMarker == "This Movie already exist",
            "created='" + MovieSubtitlesClient.AddMovieCreatedMarker + "' exists='"
            + MovieSubtitlesClient.AddMovieExistsMarker + "'");

        // Success + follow-up search names the movie: the number comes from the follow-up search, not from the response.
        var echtErfolgSeite = new AddMovieSiteHandler { PostBody = Fixture("add-movie-added.html") };
        echtErfolgSeite.Films.Add((26230, "The Little Rascals", 1994));
        var echtErfolg = await new MovieSubtitlesClient(new HttpClient(echtErfolgSeite))
            .AddMovieAsync(MovieSubtitlesClient.BuildAddMovie("The Little Rascals", 1994), dryRun: false)
            .ConfigureAwait(false);
        Check("the real success answer yields 'created' with the number from the follow-up search — exactly one POST (TM-16)",
            echtErfolg.Ok && echtErfolg.Outcome == MovieSubtitlesAddOutcome.Created
            && echtErfolg.MovieId == 26230 && echtErfolg.Reason is null && echtErfolg.Status == 200
            && echtErfolg.Response!.Contains("Movie has been added", StringComparison.Ordinal)
            && echtErfolgSeite.Posts == 1,
            "outcome=" + echtErfolg.Outcome + " id=" + (echtErfolg.MovieId?.ToString() ?? "<null>")
            + " posts=" + echtErfolgSeite.Posts);

        // "already exists" + follow-up search names the movie: Ok=false (NOTHING created), the number is
        // adopted, and NO second POST happens.
        var besitzSeite = new AddMovieSiteHandler { PostBody = Fixture("add-movie-exists.html") };
        besitzSeite.Films.Add((23716, "Sample Film 2", 2017));
        var besitz = await new MovieSubtitlesClient(new HttpClient(besitzSeite))
            .AddMovieAsync(MovieSubtitlesClient.BuildAddMovie("Sample Film 2", 2017), dryRun: false)
            .ConfigureAwait(false);
        Check("'This Movie already exist' leads to the follow-up search and the existing number — no second POST (TM-16)",
            !besitz.Ok && besitz.Outcome == MovieSubtitlesAddOutcome.Exists && besitz.MovieId == 23716
            && besitz.Reason == "This Movie already exist" && besitz.Status == 200
            && besitzSeite.Posts == 1 && besitzSeite.Gets >= 1,
            "ok=" + besitz.Ok + " outcome=" + besitz.Outcome
            + " id=" + (besitz.MovieId?.ToString() ?? "<null>")
            + " posts=" + besitzSeite.Posts + " gets=" + besitzSeite.Gets);

        // "already exists" WITHOUT a hit in the follow-up search — the live measured rule case: the site
        // refuses, but does not list the movie anywhere. No id, no second POST, no error.
        var geisterSeite = new AddMovieSiteHandler { PostBody = Fixture("add-movie-exists.html") };
        var geist = await new MovieSubtitlesClient(new HttpClient(geisterSeite))
            .AddMovieAsync(MovieSubtitlesClient.BuildAddMovie("The Little Rascals", 1994), dryRun: false)
            .ConfigureAwait(false);
        Check("'already exists' without a hit is 'exists-id-not-readable' — no id, no second POST (TM-16)",
            !geist.Ok && geist.Outcome == MovieSubtitlesAddOutcome.ExistsUnknownId && geist.MovieId is null
            && geisterSeite.Posts == 1 && geisterSeite.Gets == 12
            && geist.Response!.Contains("This Movie already exist", StringComparison.Ordinal),
            "ok=" + geist.Ok + " outcome=" + geist.Outcome + " posts=" + geisterSeite.Posts
            + " gets=" + geisterSeite.Gets);

        // The unchanged form is the live response to a POST that creates nothing. It carries
        // no marker — therefore no search, no storage and no claim.
        var formularSeite = new AddMovieSiteHandler { PostBody = Fixture("add-movie.html") };
        var formular = await new MovieSubtitlesClient(new HttpClient(formularSeite))
            .AddMovieAsync(MovieSubtitlesClient.BuildAddMovie("The Little Rascals", 1994), dryRun: false)
            .ConfigureAwait(false);
        Check("the unchanged form is NOT a creation: 'rejected', no GET, no id (TM-16)",
            !formular.Ok && formular.Outcome == MovieSubtitlesAddOutcome.Rejected
            && formular.MovieId is null && formular.Status == 200
            && formular.Reason!.StartsWith("no creation marker", StringComparison.Ordinal)
            && formular.Response!.Contains("Add Movie", StringComparison.Ordinal)
            && formularSeite.Posts == 1 && formularSeite.Gets == 0,
            "outcome=" + formular.Outcome + " reason=" + formular.Reason
            + " gets=" + formularSeite.Gets);

        Check("the client classifies the answer, the resolver leads it into three branches (TM-16)",
            clientQuelle.Contains("ClassifyAddMovieAnswer(plain)", StringComparison.Ordinal)
            && clientQuelle.Contains("MovieSubtitlesAddOutcome.Rejected", StringComparison.Ordinal)
            && clientQuelle.Contains("MovieSubtitlesAddOutcome.ExistsUnknownId", StringComparison.Ordinal)
            // SR-14: the three branches are now led by the title-question side (the lookup path only resolves).
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/MsubMovieLookup.cs"))
                .Contains("MovieSubtitlesAddStatus.Take", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/MsubMovieLookup.cs"))
                .Contains("MovieSubtitlesAddOutcome.ExistsUnknownId", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/MsubMovieLookup.cs"))
                .Contains("SourceTitleState.ExistsWithoutId", StringComparison.Ordinal),
            "client/aufloeser-Bindung");

        // ---- 4h3. TM-16: follow-up search after creation — several attempts, fresh, with waiting time -----
        // The operator measured that the id is ready immediately, but the search can be empty at that moment.
        // Therefore after the POST it is queried up to four times, always fresh (without
        // shelf), with 1 s / 2 s / 4 s pause. As soon as the site delivers the id or unambiguously
        // refuses, the leader stops.
        var retrySeite = new AddMovieSiteHandler
        {
            PostBody = "<html><b>Movie has been added.</b> Thank you.</html>",
            RevealAfterGets = 3,
        };
        retrySeite.FilmsAfter.Add((5555, "Retry Film", 2026));
        var retryClient = new MovieSubtitlesClient(new HttpClient(retrySeite));
        var retryStopwatch = System.Diagnostics.Stopwatch.StartNew();
        var retryErnst = await retryClient.AddMovieAsync(
            MovieSubtitlesClient.BuildAddMovie("Retry Film", 2026), dryRun: false).ConfigureAwait(false);
        retryStopwatch.Stop();
        Check("the follow-up search finds the id only after several attempts — result Created with id",
            retryErnst.Ok && retryErnst.Outcome == MovieSubtitlesAddOutcome.Created && retryErnst.MovieId == 5555
            && retrySeite.Posts == 1 && retrySeite.Gets >= 2 && retrySeite.Gets <= 12
            && retryStopwatch.ElapsedMilliseconds >= 1000,
            "outcome=" + retryErnst.Outcome + " id=" + (retryErnst.MovieId?.ToString() ?? "<null>")
            + " posts=" + retrySeite.Posts + " gets=" + retrySeite.Gets
            + " ms=" + retryStopwatch.ElapsedMilliseconds);

        // Shelf case: a one-hour-old search list for the title is on the shelf and does not contain the new movie.
        // The follow-up search must still ask the site freshly and find it.
        var regalRoot = Path.Combine(Path.GetTempPath(), "mst-regal-" + Environment.ProcessId);
        string regalKey = "search:" + "Regal Film".ToUpperInvariant();
        try
        {
            if (Directory.Exists(regalRoot))
            {
                Directory.Delete(regalRoot, true);
            }

            Directory.CreateDirectory(regalRoot);
            ApiSearchCache.Attach(regalRoot, null, LogLevelMode.Debug);
            var alteListe = new List<MovieSubtitlesMovie>
            {
                new(1111, "Alter Regal Film", 2025, Array.Empty<string>()),
            };
            ApiSearchCache.Put(
                MovieSubtitlesClient.MovieListScope,
                regalKey,
                System.Text.Json.JsonSerializer.Serialize(alteListe),
                MovieSubtitlesClient.MovieListLifetime);

            var regalSeite = new AddMovieSiteHandler
            {
                PostBody = "<html><b>Movie has been added.</b> Thank you.</html>",
            };
            regalSeite.Films.Add((2222, "Regal Film", 2026));
            var regalClient = new MovieSubtitlesClient(new HttpClient(regalSeite));
            var regalErnst = await regalClient.AddMovieAsync(
                MovieSubtitlesClient.BuildAddMovie("Regal Film", 2026), dryRun: false).ConfigureAwait(false);
            Check("the follow-up search asks the site freshly, even if the shelf holds an old list — Created with id",
                regalErnst.Ok && regalErnst.Outcome == MovieSubtitlesAddOutcome.Created && regalErnst.MovieId == 2222
                && regalSeite.Posts == 1 && regalSeite.Gets >= 1 && regalSeite.Gets <= 12,
                "outcome=" + regalErnst.Outcome + " id=" + (regalErnst.MovieId?.ToString() ?? "<null>")
                + " posts=" + regalSeite.Posts + " gets=" + regalSeite.Gets);
        }
        finally
        {
            ApiSearchCache.Attach(null, null, LogLevelMode.Debug);
            try
            {
                if (Directory.Exists(regalRoot))
                {
                    Directory.Delete(regalRoot, true);
                }
            }
            catch (IOException)
            {
            }
        }

        // No hit after all attempts: unchanged CreatedIdUnknown.
        var nieSeite = new AddMovieSiteHandler
        {
            PostBody = "<html><b>Movie has been added.</b> Thank you.</html>",
        };
        var nieErnst = await new MovieSubtitlesClient(new HttpClient(nieSeite))
            .AddMovieAsync(MovieSubtitlesClient.BuildAddMovie("Nie Film", 2026), dryRun: false)
            .ConfigureAwait(false);
        Check("if the search stays empty after all attempts, CreatedIdUnknown remains unchanged",
            nieErnst.Ok && nieErnst.Outcome == MovieSubtitlesAddOutcome.CreatedIdUnknown && nieErnst.MovieId is null
            && nieSeite.Posts == 1 && nieSeite.Gets == 4,
            "outcome=" + nieErnst.Outcome + " gets=" + nieSeite.Gets);

        // ---- the duplicate protection: three cases, one decision each --------------------------
        var isPresent = new[] { new MovieSubtitlesMovie(4, "Gridfilm, The", 1999, Array.Empty<string>()) };
        var gleichesJahr = MovieSubtitlesClient.ResolveForAdd(isPresent, "The Gridfilm", 1999);
        Check("duplicate, same year: the existing number is taken, nothing created (TM-16)",
            gleichesJahr.Status == MovieSubtitlesAddStatus.Take && gleichesJahr.MovieId == 4
            && gleichesJahr.Hits == 1 && gleichesJahr.Answers == 1,
            "status=" + gleichesJahr.Status + " id=" + (gleichesJahr.MovieId?.ToString() ?? "<null>"));

        var anderesJahr = MovieSubtitlesClient.ResolveForAdd(isPresent, "The Gridfilm", 2026);
        Check("SR-46: a namesake with a different year is not a duplicate — it is created, the found year appears only in the result",
            anderesJahr.Status == MovieSubtitlesAddStatus.Create && anderesJahr.MovieId is null
            && anderesJahr.FoundYear == 1999 && anderesJahr.Hits == 1,
            "status=" + anderesJahr.Status + " foundYear=" + anderesJahr.FoundYear);

        var keinTreffer = MovieSubtitlesClient.ResolveForAdd(
            Array.Empty<MovieSubtitlesMovie>(), "The Gridfilm", 1999);
        Check("duplicate, no hit: create (TM-16)",
            keinTreffer.Status == MovieSubtitlesAddStatus.Create && keinTreffer.MovieId is null
            && keinTreffer.Hits == 0);

        var zweimal = new[]
        {
            new MovieSubtitlesMovie(4, "Gridfilm, The", 1999, Array.Empty<string>()),
            new MovieSubtitlesMovie(77, "The Gridfilm", 1999, Array.Empty<string>()),
        };
        var mehrdeutig = MovieSubtitlesClient.ResolveForAdd(zweimal, "The Gridfilm", 1999);
        Check("two rows with the same title and year are not a hit, but a reason to create nothing (TM-16)",
            mehrdeutig.Status == MovieSubtitlesAddStatus.Refuse && mehrdeutig.MovieId is null
            && mehrdeutig.Hits == 2,
            "status=" + mehrdeutig.Status + " hits=" + mehrdeutig.Hits);

        // The one search round on the net: the site's substring filter does NOT find "The Gridfilm", the
        // core it does — and after the first hit with this year no further query is made.
        var suchSeite = new AddMovieSiteHandler();
        suchSeite.Films.Add((4, "Gridfilm, The", 1999));
        var such = await new MovieSubtitlesClient(new HttpClient(suchSeite))
            .CheckForAddAsync("The Gridfilm", 1999).ConfigureAwait(false);
        Check("the one search round takes the spelling the site understands — and stops at the hit (TM-16)",
            such.Status == MovieSubtitlesAddStatus.Take && such.MovieId == 4
            && suchSeite.Gets == 2 && suchSeite.Queries[0] == "The Gridfilm"
            && suchSeite.Posts == 0,
            "status=" + such.Status + " gets=" + suchSeite.Gets
            + " queries=" + string.Join(" | ", suchSeite.Queries));

        var namensvetter = new AddMovieSiteHandler();
        namensvetter.Films.Add((4, "Gridfilm, The", 1999));
        var namensvetterCheck = await new MovieSubtitlesClient(new HttpClient(namensvetter))
            .CheckForAddAsync("The Gridfilm", 2026).ConfigureAwait(false);
        Check("SR-46: the search round via the site reports 'create' for only a different year, not 'refuse'",
            namensvetterCheck.Status == MovieSubtitlesAddStatus.Create && namensvetterCheck.MovieId is null
            && namensvetterCheck.FoundYear == 1999 && namensvetterCheck.Hits == 1
            && namensvetter.Posts == 0,
            "status=" + namensvetterCheck.Status + " foundYear=" + namensvetterCheck.FoundYear
            + " posts=" + namensvetter.Posts);

        var blindSeite = new AddMovieSiteHandler { ThrowOnSearch = true };
        var blind = await new MovieSubtitlesClient(new HttpClient(blindSeite))
            .CheckForAddAsync("Sample Film", 2026).ConfigureAwait(false);
        Check("an unreadable search does NOT mean the film does not exist — nothing is created (TM-16)",
            blind.Status == MovieSubtitlesAddStatus.Unclear && blind.MovieId is null && blind.Answers == 0
            && blindSeite.Posts == 0,
            "status=" + blind.Status + " answers=" + blind.Answers);

        // SR-14: creation sits in the SEND JOB and nowhere else — the workflow still reads and writes
        // the stock itself, the site of the movie query does not know it. The new number goes into
        // the same column as the resolution.
        var anlageUploadQuelle = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var anlageDownloadQuelle = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        var anlageSendeAuftrag = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Msub/MsubEngine.cs"));
        var anlageLookup = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/MsubMovieLookup.cs"));
        Check("creation happens only in the send job — no workflow calls a creating lookup path (TM-16, SR-14)",
            anlageSendeAuftrag.Contains("FindOrCreateAsync(", StringComparison.Ordinal)
            && !anlageUploadQuelle.Contains("ResolveOrCreateForMediaAsync", StringComparison.Ordinal)
            && !anlageDownloadQuelle.Contains("ResolveOrCreateForMediaAsync", StringComparison.Ordinal)
            && anlageDownloadQuelle.Contains(
                "ResolveForMediaAsync(Registry, mediaHash, movie, _config.DownloadDryRun, ct, mediaPath)", StringComparison.Ordinal));

        Check("creation decides the duplicate, and the new number goes into MsubMovieId (TM-16)",
            // the one search round that answers resolution AND duplicate protection
            anlageLookup.Contains("MovieSubtitlesAddStatus.Refuse", StringComparison.Ordinal)
            // "created, number not readable" is its own state and not an invented number
            && anlageLookup.Contains("SourceTitleState.CreatedWithoutId", StringComparison.Ordinal)
            // the RUN writes the new number into the same column as the resolution
            && anlageUploadQuelle.Contains("Registry.SetMsubMovieId(mediaHash, mediaPath, filmNummer)", StringComparison.Ordinal)
            // TM-16: the column is written in the store (hash OR path), not in the site
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"))
                .Contains("media.MsubMovieId = movieId.ToString(", StringComparison.Ordinal));

        // ---- TM-16: the number ALSO goes into the line addressed by its PATH without a media hash ----
        // Measured 16.11.2026, 04:13 on jf-test: `[moviesubtitles] ?: 'Sample Film 2' (2015) is
        // movie 13392 — not stored: no media hash known`. The file is a symlink without a target,
        // so `GetMediaHash` returns null — but the media row existed (from a run that had created it
        // via its hash) and carries the path. Exactly this line is now written;
        // without hash AND without row it stays at the honest "not stored".
        const string fm517Pfad =
            "/opt/data/jf-test/media/films-test/Sample Film 2 (2015)/Sample Film 2 (2015).mkv";
        const string fm517Hash = "a1b2c3d4e5f60718";
        string fm517Root = Path.Combine(Path.GetTempPath(), "msub-fm517-" + Environment.ProcessId);
        try
        {
            if (Directory.Exists(fm517Root))
            {
                Directory.Delete(fm517Root, true);
            }

            Directory.CreateDirectory(fm517Root);

            // (a) row present, hash missing: write via the path, row count unchanged.
            var pfadSeite = new AddMovieSiteHandler();
            pfadSeite.Films.Add((13392, "Sample Film 2", 2015));
            using (var db = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(
                Path.Combine(fm517Root, "mit-zeile"), null))
            {
                var reg = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(db, null, null);
                reg.EnsureFile(fm517Hash, jellyfinItemId: null, path: fm517Pfad);
                int beforeNow = db.Files.Count();

                var aufloeser = new MsubMovieResolver(new MovieSubtitlesClient(new HttpClient(pfadSeite)), null);
                var ohneHash = await aufloeser
                    .ResolveForMediaAsync(
                        reg,
                        mediaHash: null,
                        new TmdbMovieInfo("Sample Film 2", "Sample Film 2", 2015),
                        dryRun: false,
                        CancellationToken.None,
                        mediaPath: fm517Pfad)
                    .ConfigureAwait(false);

                int afterwards = db.Files.Count();
                Check("without media hash, but with path row: the found movie number is then in the row (TM-16)",
                    ohneHash.Resolved && ohneHash.MovieId == 13392 && ohneHash.Status == MsubMovieStatus.Found
                    && db.Files.FindById(fm517Hash)?.MsubMovieId == "13392"
                    && reg.MsubMovieIdAtPath(fm517Pfad) == "13392"
                    && afterwards == beforeNow && beforeNow == 1,
                    "id=" + (db.Files.FindById(fm517Hash)?.MsubMovieId ?? "<null>")
                    + " rows=" + beforeNow + "->" + afterwards);

                // The path is afterwards also the READ address: the second call no longer searches.
                var zweite = await aufloeser
                    .ResolveForMediaAsync(
                        reg,
                        mediaHash: null,
                        new TmdbMovieInfo("Sample Film 2", "Sample Film 2", 2015),
                        dryRun: false,
                        CancellationToken.None,
                        mediaPath: fm517Pfad)
                    .ConfigureAwait(false);
                Check("the number stored via the path is read next time by readCounts, not newly wasSearched (TM-16)",
                    zweite.Status == MsubMovieStatus.Stored && zweite.MovieId == 13392 && pfadSeite.Gets == 1,
                    "status=" + zweite.Status + " gets=" + pfadSeite.Gets);
            }

            // (b) No row, no hash: nothing is written, and the message says why.
            var leereSeite = new AddMovieSiteHandler();
            leereSeite.Films.Add((13392, "Sample Film 2", 2015));
            using (var dbLeer = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(
                Path.Combine(fm517Root, "ohne-zeile"), null))
            {
                var regLeer = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(dbLeer, null, null);
                var ohneZeile = await new MsubMovieResolver(new MovieSubtitlesClient(new HttpClient(leereSeite)), null)
                    .ResolveForMediaAsync(
                        regLeer,
                        mediaHash: null,
                        new TmdbMovieInfo("Sample Film 2", "Sample Film 2", 2015),
                        dryRun: false,
                        CancellationToken.None,
                        mediaPath: "/opt/data/jf-test/media/films-test/Ohne Zeile (2000)/Ohne Zeile (2000).mkv")
                    .ConfigureAwait(false);
                Check("without hash AND without path row: nothing written, the number counts only for this run (TM-16)",
                    ohneZeile.Resolved && ohneZeile.MovieId == 13392
                    && dbLeer.Files.Count() == 0
                    && MediaNumberNote.Of(Jellyfin.Plugin.SubScribe.Registry.MediaNumberWrite.None) == MediaNumberNote.NotStored
                    && MediaNumberNote.NotStored.Contains("applies to this run only", StringComparison.Ordinal)
                    && MediaNumberNote.Of(Jellyfin.Plugin.SubScribe.Registry.MediaNumberWrite.ByPath)
                        == MediaNumberNote.ByPath,
                    "rows=" + dbLeer.Files.Count());
            }

            // (c) Two rows with the same path: the path is then NO address — none is chosen.
            using (var dbViel = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(
                Path.Combine(fm517Root, "mehrdeutig"), null))
            {
                var regViel = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(dbViel, null, null);
                regViel.EnsureFile("1111222233334444", jellyfinItemId: null, path: fm517Pfad);
                regViel.EnsureFile("5555666677778888", jellyfinItemId: null, path: fm517Pfad);
                var written = regViel.SetMsubMovieId(null, fm517Pfad, 13392);
                Check("a path carried by MULTIPLE rows is not an address — nothing written, nothing guessed (TM-16)",
                    written == Jellyfin.Plugin.SubScribe.Registry.MediaNumberWrite.None
                    && regViel.GetMedia("1111222233334444")?.MsubMovieId is null
                    && regViel.GetMedia("5555666677778888")?.MsubMovieId is null
                    && regViel.MsubMovieIdAtPath(fm517Pfad) is null,
                    "writtenCounts=" + written + " rows=" + regViel.MediaAtPath(fm517Pfad).Count);
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(fm517Root))
                {
                    Directory.Delete(fm517Root, true);
                }
            }
            catch (IOException)
            {
                // A dangling SQLite handle must not kill the suite; the directory is in Temp.
            }
        }

        // ---- 4d. the download path, driven by a handler that serves a real redirect ---------------
        var downloadHandler = new RedirectHandler();
        var downloadClient = new MovieSubtitlesClient(new HttpClient(downloadHandler));
        var download = await downloadClient.DownloadAsync(2058, "ru").ConfigureAwait(false);
        Check("the client follows the 302 and hands back the member the language names",
            download.Name == "Gridfilm The.part1.ru.srt" && download.Data.Length == 2
            && download.Members.Count == 2 && download.PickedByLanguage && download.IsMultiPart,
            "both segments carry '.ru', so the first one wins: " + download.Name
            + ", members=" + string.Join(",", download.Members));
        downloadHandler.Target = "files/";
        downloadHandler.Payload = Array.Empty<byte>();
        var emptyTargetRefused = await ThrowsAsync<InvalidOperationException>(
            () => downloadClient.DownloadAsync(999999, null)).ConfigureAwait(false);
        Check("a redirect to 'files/' is refused as the unknown-id signature",
            emptyTargetRefused,
            "an empty target must not become a download");
        downloadHandler.Target = "files/Gridfilm_The_1999.ru(2).srt";
        downloadHandler.Payload = Encoding.UTF8.GetBytes("1\r\n00:00:01,000 --> 00:00:02,000\r\n");
        var bare = await downloadClient.DownloadAsync(2058, "ru").ConfigureAwait(false);
        Check("bare .srt bytes are returned as they are, without unpacking",
            bare.Members.Count == 1 && bare.Name == "Gridfilm_The_1999.ru(2).srt" && !bare.IsMultiPart
            && bare.Data.Length == downloadHandler.Payload.Length,
            "the site serves the archive and the bare file; found " + bare.Name + " with " + bare.Members.Count + " member(s)");

        // ---- 4f. TM-16: the title-year comparison against TMDb --------------------------------
        // Measured 2026-11-15 in the first movie run on jf-test: the item is called "Samplemovie (2023)",
        // TMDb was asked with exactly this text and answered without a hit —
        //   [TMDB] strict title+year test found no hit for "Samplemovie (2023)" (2023) — not confirming
        // —, even though the film under "Samplemovie" with release_date 2023-07-19 is the right answer.
        // The handler below reproduces the measured response: the version WITH bracket finds nothing,
        // the pure version finds the movie. Only a TRAILING bracket-year is stripped.
        var tmdbHandler = new TmdbHandler();
        var tmdb = new TmdbImdbResolver(new HttpClient(tmdbHandler), "test-key");

        Check("a trailing (year) is stripped for the comparison — the measured film case",
            TmdbImdbResolver.ComparisonTitle("Samplemovie (2023)") == "Samplemovie",
            "got \"" + TmdbImdbResolver.ComparisonTitle("Samplemovie (2023)") + "\"");
        Check("a year SPAN in brackets is stripped as well",
            TmdbImdbResolver.ComparisonTitle("The Office (2019–2023)") == "The Office"
            && TmdbImdbResolver.ComparisonTitle("The Office (2019-2023)") == "The Office",
            "got \"" + TmdbImdbResolver.ComparisonTitle("The Office (2019–2023)") + "\"");
        Check("a year in square brackets is stripped",
            TmdbImdbResolver.ComparisonTitle("Arena [2023]") == "Arena",
            "got \"" + TmdbImdbResolver.ComparisonTitle("Arena [2023]") + "\"");
        Check("a real bracket title stays untouched — only a TRAILING year counts",
            TmdbImdbResolver.ComparisonTitle("(Ghost) Riders In the Sky (American Outlaws_ Live …)")
                == "(Ghost) Riders In the Sky (American Outlaws_ Live …)",
            "got \"" + TmdbImdbResolver.ComparisonTitle("(Ghost) Riders In the Sky (American Outlaws_ Live …)") + "\"");
        Check("a year in the title without brackets stays",
            TmdbImdbResolver.ComparisonTitle("Blade Runner 2049") == "Blade Runner 2049");
        Check("only ONE trailing year goes — a double one leaves the first standing",
            TmdbImdbResolver.ComparisonTitle("Fine Beauty (2002) (2002)") == "Fine Beauty (2002)",
            "got \"" + TmdbImdbResolver.ComparisonTitle("Fine Beauty (2002) (2002)") + "\"");

        var strictFilm = await tmdb.ResolveVerifiedIdsAsync("Samplemovie (2023)", 2023, preferSeries: false, runtimeSeconds: null, sharePercent: 12, season: null, episode: null, ct: CancellationToken.None)
            .ConfigureAwait(false);
        Check("the strict title+year test finds the film for a name that carries its year",
            strictFilm.Found && strictFilm.Tmdb == "872585" && strictFilm.Imdb == "tt15398776"
            && !strictFilm.IsSeries,
            "found=" + strictFilm.Found + " tmdb=" + (strictFilm.Tmdb ?? "<null>") + " imdb=" + (strictFilm.Imdb ?? "<null>"));

        var suchUrls = tmdbHandler.Urls.Where(u => u.Contains("search/", StringComparison.Ordinal)).ToList();
        Check("the search request carried the pure title — the bracket-year never went to TMDb",
            suchUrls.Count == 1
            && suchUrls[0].Contains("query=Samplemovie&", StringComparison.Ordinal)
            && !tmdbHandler.Urls.Any(u => u.Contains("2023", StringComparison.Ordinal)),
            "gefragt: " + string.Join(" | ", suchUrls));

        // The measured store state: the movie entry carried tmdb=1422 (from the series metadata template),
        // and the log line read "keeping Jellyfin's ids". With the pure title the response is
        // a correction, not a tolerance.
        var pruefung = await tmdb.VerifyIdsAgainstTmdbAsync(
            "tt1442464", "1422", "Samplemovie (2023)", 2023, isSeries: false, runtimeSeconds: null, sharePercent: 0, season: null, episode: null, ct: CancellationToken.None).ConfigureAwait(false);
        Check("the measured store state (tmdb 1422) is now corrected instead of tolerated",
            pruefung.Corrected && pruefung.Tmdb == "872585",
            "corrected=" + pruefung.Corrected + " tmdb=" + (pruefung.Tmdb ?? "<null>"));

        // ---- 5. opt-in live run: the only part that touches the site — and it only READS ----------
        if (args.Contains("--live"))
        {
            Console.WriteLine();
            Console.WriteLine("--- live probe against moviesubtitles.org (GET only) ---");
            var liveHttp = ScribeApiClient.NewHttpClient(TimeSpan.FromSeconds(60));
            var live = new MovieSubtitlesClient(liveHttp);
            var hits = await live.SearchAsync("oppenheimer").ConfigureAwait(false);
            Console.WriteLine("  search 'oppenheimer': " + hits.Count + " film(s)"
                + (hits.Count > 0 ? ", first " + hits[0].Id + " " + hits[0].Name + " (" + hits[0].Year + ")" : string.Empty));
            foreach (var hit in hits.Take(5))
            {
                Console.WriteLine("    " + hit.Id + "  " + hit.Name + " (" + hit.Year + ")");
            }

            var id = MovieSubtitlesClient.ResolveMovie(hits, "Samplemovie", 2023);
            Console.WriteLine("  resolves to: " + (id?.ToString() ?? "<nothing>"));
            if (id is int movieId)
            {
                var page = await live.MovieAsync(movieId).ConfigureAwait(false);
                Console.WriteLine("  movie " + movieId + ": " + page.Name + " (" + page.Year + "), "
                    + page.Entries.Count + " entries, sections " + string.Join(",", page.Sections));
                foreach (var e in page.Entries.Take(5))
                {
                    Console.WriteLine("    " + e.SubtitleId + " " + e.Language + " " + e.Rip + " " + e.Release + " parts " + e.Parts);
                }

                var pick = page.Entries.FirstOrDefault(e => e.Language == "en");
                if (pick is not null)
                {
                    var detail = await live.SubtitleAsync(int.Parse(pick.SubtitleId, System.Globalization.CultureInfo.InvariantCulture))
                        .ConfigureAwait(false);
                    Console.WriteLine("  entry " + pick.SubtitleId + ": " + (detail is null ? "<unparsable>" : detail.FileNames.FirstOrDefault()));
                    try
                    {
                        var file = await live.DownloadAsync(
                            int.Parse(pick.SubtitleId, System.Globalization.CultureInfo.InvariantCulture),
                            pick.Language).ConfigureAwait(false);
                        Console.WriteLine("  download: " + file.Name + ", " + file.Data.Length + " bytes, "
                            + file.Members.Count + " member(s), by language: " + file.PickedByLanguage);
                    }
                    catch (InvalidOperationException ex)
                    {
                        Console.WriteLine("  download refused: " + ex.Message);
                    }
                }
            }
        }

        // ---- TM-17_T2 / TM-17: the pre-check asks the form itself --------------------------
        // With entry: the number is in the request -> add.php?tvid=<number> is queried, and the
        // answer is only a yes when the language selector is present. Without entry: no
        // number -> the question remains tvid=, only with the number that the search returns.
        var formHandler = new FormPageHandler(Fixture("add-tvid-24811.html"));
        var formClient = new MovieSubtitlesClient(new HttpClient(formHandler));
        Check("TM-17: a playable number is wasVerified at the form",
            await formClient.FilmUsableForUploadAsync(24811).ConfigureAwait(false)
            && formHandler.LastUrl == "https://www.moviesubtitles.org/add.php?tvid=24811",
            "url=" + formHandler.LastUrl);

        var letterHandler = new FormPageHandler(Fixture("add-let-O.html"));
        var letterClient = new MovieSubtitlesClient(new HttpClient(letterHandler));
        ApiSearchCache.Remove(
            HtmlShelf.Scope,
            HtmlShelf.KeyOf("https://www.moviesubtitles.org/add.php?tvid=24811"));
        Check("TM-17: the letter page does not count as a form",
            !await letterClient.FilmUsableForUploadAsync(24811).ConfigureAwait(false)
            && letterHandler.LastUrl!.Contains("tvid=24811", StringComparison.Ordinal),
            "url=" + letterHandler.LastUrl);

        // ---- TM-17_T / TM-17 (measured 2026-12-19): the pre-check can never be fulfilled ---------
        // The code queries add.php?let=<number> and requires name="lang", tvid AND "movie-". The site
        // uses "let" as a letter list and does not know "movie-" on the form page. Both
        // fixtures come from the real site; here only counting happens, nothing is changed.
        var briefSeite = Fixture("add-let-O.html");
        var formSeite = Fixture("add-tvid-24811.html");
        Check("TM-17: the letter page carries no upload form",
            !briefSeite.Contains("name=\"lang\"", StringComparison.OrdinalIgnoreCase),
            "name=\"lang\" is on add-let-O.html");
        Check("TM-17: the form page carries the language selector, but no 'movie-'",
            formSeite.Contains("name=\"lang\"", StringComparison.OrdinalIgnoreCase)
            && !formSeite.Contains("movie-", StringComparison.Ordinal),
            "form page without language selector or with 'movie-'");

        Console.WriteLine();
        if (_failures > 0)
        {
            Console.WriteLine($">>> MOVIESUBTITLES: {_failures} of {_checks} checks failed");
            return 1;
        }

        Console.WriteLine($">>> MOVIESUBTITLES OK: {_checks} Pruefungen bestanden");
        return 0;
    }

    private static string Fixture(string name)
    {
        var path = Path.Combine(_fixtures, name);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("fixture missing: " + path);
        }

        return File.ReadAllText(path);
    }

    /// <summary>TM-16: read a source of the repo — for the source-code bindings (as in the `endpoints` suite).</summary>
    private static string ReadText(string path) =>
        File.Exists(path) ? File.ReadAllText(path) : throw new FileNotFoundException("source missing: " + path);

    /// <summary>
    /// TM-16: the page for CREATION — <c>/add-movie.php</c> accepts the POST (or not), and
    /// <c>/search.php</c> answers like its substring filter: only films whose title carries the search term.
    /// The follow-up search for the new number depends on exactly this, and that is why „The Gridfilm"
    /// is the interesting case: the site finds it only via the core or the inverted form.
    /// </summary>
    private sealed class AddMovieSiteHandler : HttpMessageHandler
    {
        /// <summary>The films the search knows.</summary>
        public List<(int Id, string Name, int Year)> Films { get; } = new();

        /// <summary>The films the search knows only after a certain number of GETs (retry test).</summary>
        public List<(int Id, string Name, int Year)> FilmsAfter { get; } = new();

        /// <summary>How many GETs it takes before the <see cref="FilmsAfter"> are delivered additionally; 0 = immediately.</summary>
        public int RevealAfterGets { get; set; } = 0;

        /// <summary>The status with which <c>add-movie.php</c> answers.</summary>
        public HttpStatusCode PostStatus { get; set; } = HttpStatusCode.OK;

        /// <summary>The text with which <c>add-movie.php</c> answers.</summary>
        public string PostBody { get; set; } = "<html><b>Thank you.</b> Your movie has been added.</html>";

        /// <summary>True: the search does not answer at all (exception) — the unreadable answer.</summary>
        public bool ThrowOnSearch { get; set; }

        public int Posts { get; private set; }

        public int Gets { get; private set; }

        /// <summary>The search terms in the order they were asked.</summary>
        public List<string> Queries { get; } = new();

        public string? LastUrl { get; private set; }

        /// <summary>The address of the POST — the follow-up search overwrites <see cref="LastUrl"/> afterwards.</summary>
        public string? LastPostUrl { get; private set; }

        public string? LastReferer { get; private set; }

        public string? LastContentType { get; private set; }

        public byte[]? LastPostBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUrl = request.RequestUri?.ToString();

            if (request.Method == HttpMethod.Post)
            {
                Posts++;
                LastPostUrl = LastUrl;
                LastReferer = request.Headers.Referrer?.ToString();
                LastContentType = request.Content?.Headers.ContentType?.ToString();
                LastPostBody = request.Content is null
                    ? null
                    : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                await Task.Yield();
                return new HttpResponseMessage(PostStatus)
                {
                    Content = new StringContent(PostBody, Encoding.UTF8, "text/html"),
                };
            }

            Gets++;
            if (ThrowOnSearch)
            {
                throw new HttpRequestException("the site did not answer");
            }

            var uri = request.RequestUri!;
            var marker = uri.Query.IndexOf("q=", StringComparison.Ordinal);
            var query = marker < 0 ? string.Empty : Uri.UnescapeDataString(uri.Query[(marker + 2)..]);
            Queries.Add(query);

            var rows = Films
                .Where(f => f.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Select(f => "<a href=\"/movie-" + f.Id + ".html\">" + f.Name + " (" + f.Year + ")</a>")
                .ToList();
            if (Gets > RevealAfterGets)
            {
                rows.AddRange(FilmsAfter
                    .Where(f => f.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .Select(f => "<a href=\"/movie-" + f.Id + ".html\">" + f.Name + " (" + f.Year + ")</a>"));
            }

            var html = rows.Count == 0
                ? "<html><div class=\"left_articles\">nothing found</div></html>"
                : "<html>" + string.Join("\n", rows) + "</html>";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(html, Encoding.UTF8, "text/html"),
            };
        }
    }

    /// <summary>TM-17_T2: answers every request with ONE page — for the form question.</summary>
    private sealed class FormPageHandler : HttpMessageHandler
    {
        private readonly string _html;

        public FormPageHandler(string html) => _html = html;

        public string? LastUrl { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUrl = request.RequestUri?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_html, Encoding.UTF8, "text/html"),
            });
        }
    }

    private static MovieSubtitlesUpload? BuildOk(
        byte[] data,
        string? author = null,
        string? releaseName = "Samplemovie.2023.1080p.WEB-DL.DDP5.1.Atmos.H.264-GRP",
        IReadOnlyList<MovieSubtitlesUploadFile>? extraFiles = null) =>
        MovieSubtitlesClient.BuildUpload(
            24811, "gre", releaseName, "Samplemovie.WEB-DL.GRP.gr.srt", data,
            "WEB-DL", author, 872585, "tt15398776", null, extraFiles,
            // UP-35: Movie title and year go into the comment.
            movieTitle: "Samplemovie", year: 2023);

    private static MovieSubtitlesUpload? Build(
        int movieId = 24811,
        string? lang = "en",
        string fileName = "x.srt",
        byte[]? data = null,
        string? rip = "WEB-DL",
        IReadOnlyList<MovieSubtitlesUploadFile>? extraFiles = null) =>
        MovieSubtitlesClient.BuildUpload(
            movieId, lang, "Samplemovie.2023.1080p.WEB-DL.x265-GRP", fileName,
            data ?? Encoding.UTF8.GetBytes("1\n"), rip, null, 872585, "tt15398776", null, extraFiles);

    private static bool Refused(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static string? Refusal(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (ArgumentException ex)
        {
            return ex.Message;
        }
    }

    private static async Task<bool> ThrowsAsync<T>(Func<Task> action)
        where T : Exception
    {
        try
        {
            await action().ConfigureAwait(false);
            return false;
        }
        catch (T)
        {
            return true;
        }
    }

    private static void Check(string what, bool ok, string? detail = null)
    {
        _checks++;
        if (ok)
        {
            Console.WriteLine("  [PASS] " + what);
            return;
        }

        _failures++;
        Console.WriteLine("  [FAIL] " + what + (detail is null ? string.Empty : " — " + detail));
    }

    /// <summary>
    /// TM-16: TMDb, as it answered on 2026-11-15 — the version WITH bracket-year finds nothing,
    /// the pure version finds "Samplemovie" (2023, tmdb 872585, tt15398776). Every request is
    /// recorded so that a test can prove WHICH question went out.
    /// </summary>
    private sealed class TmdbHandler : HttpMessageHandler
    {
        public List<string> Urls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Urls.Add(url);

            string body;
            if (url.Contains("/search/", StringComparison.Ordinal))
            {
                // Exactly the measured answer: the pure title hits, the bracket text does not.
                body = url.Contains("query=Samplemovie&", StringComparison.Ordinal)
                    ? "{\"page\":1,\"results\":[{\"media_type\":\"movie\",\"id\":872585,\"title\":\"Samplemovie\",\"release_date\":\"2023-07-19\"}]}"
                    : "{\"page\":1,\"results\":[]}";
            }
            else
            {
                body = "{\"id\":872585,\"imdb_id\":\"tt15398776\",\"title\":\"Samplemovie\",\"release_date\":\"2023-07-19\"}";
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    /// <summary>An HTTP handler that answers "ok" and remembers what it was handed.</summary>
    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        public string? LastUrl { get; private set; }

        /// <summary>The address of the POST — the follow-up search overwrites <see cref="LastUrl"/> afterwards.</summary>
        public string? LastPostUrl { get; private set; }

        public string? LastReferer { get; private set; }

        public string? LastContentType { get; private set; }

        /// <summary>The request body, so a suite can assert the form's fields without a network call.</summary>
        public byte[]? LastBody { get; private set; }

        public int RepliedWith { get; private set; } = 200;

        /// <summary>The status the fake site answers with — a refusal is a status, not an exception.</summary>
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        /// <summary>The body the fake site answers with — the endpoint must pass it through unchanged.</summary>
        public string Body { get; set; } = "<html><b>ok</b>\n</html>";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            LastUrl = request.RequestUri?.ToString();
            LastReferer = request.Headers.Referrer?.ToString();
            LastContentType = request.Content?.Headers.ContentType?.ToString();
            LastBody = request.Content == null
                ? null
                : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            await Task.Yield();
            RepliedWith = (int)Status;
            return new HttpResponseMessage(Status)
            {
                Content = new StringContent(Body, Encoding.UTF8, "text/html"),
            };
        }
    }

    /// <summary>
    /// Serves the download chain without the site: the entry page as a page, the download page as the
    /// 302 the site really sends, and <c>files/…</c> as a small ZIP with two language members.
    /// </summary>
    private sealed class RedirectHandler : HttpMessageHandler
    {
        public string Target { get; set; } = "files/Gridfilm_The_1999.ru(2).zip";

        public byte[] Payload { get; set; } = ZipOf(
            ("Gridfilm The.part1.ru.srt", Encoding.UTF8.GetBytes("ab")),
            ("Gridfilm The.part2.ru.srt", Encoding.UTF8.GetBytes("xyz")));

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.EndsWith("download-2058.html", StringComparison.Ordinal)
                || url.EndsWith("download-999999.html", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri(Target, UriKind.RelativeOrAbsolute);
                return Task.FromResult(redirect);
            }

            if (url.Contains("/files/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Payload),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><div class=\"left_articles\"></div></html>", Encoding.UTF8, "text/html"),
            });
        }

        private static byte[] ZipOf(params (string Name, byte[] Data)[] members)
        {
            using var stream = new MemoryStream();
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (name, data) in members)
                {
                    var entry = archive.CreateEntry(name);
                    using var entryStream = entry.Open();
                    entryStream.Write(data, 0, data.Length);
                }
            }

            return stream.ToArray();
        }
    }
}
