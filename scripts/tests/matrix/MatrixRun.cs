// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it under the terms of the GNU
// General Public License as published by the Free Software Foundation, either version 3 of the License,
// or (at your option) any later version. Sub Scribe is distributed WITHOUT ANY WARRANTY; without even
// the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the GNU General
// Public License for more details.
//
// ST-36_T2 / ST-36 — THE MATRIX "SOURCE x FORM x LANGUAGE x DIRECTION".
//
// Operator order 22.11.2026, verbatim: "Please set up a test program for all sources:
// single sub (non-hi), single sub (hi), pack non-hi, pack hi, each in various languages,
// upload and download. With metadata (ids, imdb, tmdb, comment fields) etc"
//
// The matrix has 3 sources x 4 forms x 4 languages x 2 directions = 96 cells. Every cell is
// RUN (not skipped) and covered by the same set of metadata checks; the cell count
// itself is a check, and a cell key that appears twice is a failure.
//
// WHAT IS REAL HERE — AND WHAT IS NOT (honest, because a suite that fakes coverage is worse
// than none):
//
//   * THE STORE IS REAL. Every cell writes through the production writers
//     (ContentHashRegistry.MarkEmbed / RecordPack / RecordPackRefusal, SourceStore.WriteTrackMark /
//     AddMember / RecordBadApple) into a ScribeDbContext under a fresh temporary
//     directory. No mock, no stub, no hand-written row in any table.
//   * THE COMMENT IS REAL BUILT: TvSubtitlesClient.BuildUpload / BuildSeasonPack and
//     MovieSubtitlesClient.BuildUpload build the payload, the field is read from the finished body
//     and held against UploadComment.Series/Season/Movie.
//   * THE HTTP PATH IS ONLY COVERED WHERE THIS TREE HAS FIXTURES — and only for the languages
//     that are in those fixtures:
//       - tvsubtitles.net: episode page fixtures/episode-31911.html (entries en, fr, hu),
//         season handle via the real builder TvSubtitlesDownloadEndpoint.SeasonPackId;
//       - moviesubtitles.org: movie page fixtures/movie-24811.html (entries en, br).
//     DE and ES are in NO fixture. For these cells the storage and
//     comment path run, but NO HTTP — the id form comes from the fixture (number or
//     season-pack handle), the value is new per cell.
//   * SubDL HAS NO FIXTURE PATH IN THIS TREE (the API needs token/login; the transport is covered
//     separately by the `apiclient` suite). For SubDL this suite checks the STORE write path, the
//     id form (numeric release id) and the comment contract — NOT the HTTP response and
//     not the unpacking of a response. That is a gap and is reported as such.
//   * UPLOADS TO tvst/msub RUN WITHOUT NETWORK: the payload is built and measured, nothing is
//     sent.
//   * moviesubtitles.org HAS NO SEASONS. The 16 pack cells of this source cannot
//     be run like the others; they check the SOURCE ITSELF (the site's season search is
//     empty, the upload endpoint rejects a season-pack ticket) and write nothing. That is the
//     honest answer to "pack for all sources", not a skipped field.
//
// Usage: matrixrun <workdir> [repo-root]
//        The working directory MUST be fresh; a repository is rejected (as in storex).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Api.Endpoints;
using Jellyfin.Plugin.SubScribe.Data;
using Jellyfin.Plugin.SubScribe.Registry;

namespace MatrixRun;

internal static class Program
{
    /// <summary>The three sources — the VALUE in the <c>Source</c> column, no table per source.</summary>
    private static readonly string[] Sources =
    {
        SourceStore.Subdl, SourceStore.TvSubtitles, SourceStore.MovieSubtitles,
    };

    /// <summary>The four forms of the order.</summary>
    private static readonly string[] Forms =
    {
        "sub-singleResult-non-hi", "sub-singleResult-hi", "pack-non-hi", "pack-hi",
    };

    /// <summary>
    /// The languages of the order: source code (two letters) and the form the STORE keeps.
    /// The store form comes from the real mapper (not from a second table): EN→ENG, DE→GER,
    /// FR→FRE, ES→SPA — the bibliographic codes the store has written since UP-36.
    /// </summary>
    private static readonly (string Code, string Iso)[] Languages =
    {
        ("EN", Canonical("EN")), ("DE", Canonical("DE")), ("FR", Canonical("FR")), ("ES", Canonical("ES")),
    };

    /// <summary>The two directions.</summary>
    private static readonly string[] Directions = { "download", "upload" };

    private static readonly Dictionary<string, int> Groups = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Visited = new(StringComparer.Ordinal);
    private static readonly HashSet<string> OwnIds = new(StringComparer.Ordinal);
    private static readonly List<string> Failures = new();

    private static int _checks;
    private static string _workdir = string.Empty;
    private static string _root = string.Empty;
    private static string _pluginVersion = string.Empty;
    private static bool _fileCarriesLanguageOrHi;

    private static void Check(bool ok, string what, string? detail = null)
    {
        _checks++;
        if (!ok)
        {
            Failures.Add(what);
            Console.WriteLine("  FAIL  " + what + (string.IsNullOrEmpty(detail) ? string.Empty : "  [" + detail + "]"));
        }
        else if (Environment.GetEnvironmentVariable("MATRIX_QUIET") != "1")
        {
            Console.WriteLine("  OK    " + what + (string.IsNullOrEmpty(detail) ? string.Empty : "  [" + detail + "]"));
        }
    }

    private static void Block(string title) => Console.WriteLine("\n--- " + title + " ---");

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.WriteLine(">>> ERROR: workdir missing. Usage: matrixrun <fresh working directory> [repo-root]");
            return 2;
        }

        _workdir = args[0];
        if (File.Exists(Path.Combine(_workdir, "build.yaml"))
            || File.Exists(Path.Combine(_workdir, "manifest.json"))
            || Directory.Exists(Path.Combine(_workdir, ".git"))
            || File.Exists(Path.Combine(_workdir, ".gitignore")))
        {
            Console.WriteLine($">>> ERROR: '{_workdir}' is a repository, not a working directory.");
            return 3;
        }

        Directory.CreateDirectory(_workdir);
        foreach (string f in Directory.GetFiles(_workdir))
        {
            File.Delete(f);
        }

        _root = args.Length > 1 && !string.IsNullOrWhiteSpace(args[1]) ? args[1] : ScribeRepoPaths.Root;
        _pluginVersion = typeof(TvSubtitlesClient).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
        _fileCarriesLanguageOrHi = HasLanguageOrHiOnFile();

        Console.WriteLine("matrix: Sources=" + Sources.Length + " Forms=" + Forms.Length
            + " Languages=" + Languages.Length + " Directions=" + Directions.Length);
        Console.WriteLine("matrix: working directory " + _workdir + ", tree " + _root + ", plugin " + _pluginVersion);

        // -------------------------------------------------------------------------------------
        // 0. The cell count is a check, not a footnote.
        // -------------------------------------------------------------------------------------
        Block("Zellenzahl");
        int cells = Sources.Length * Forms.Length * Languages.Length * Directions.Length;
        int singles;
        int storedPacks;
        Check(Sources.Length == 3, "three sources (subdl, tvsubtitles, moviesubtitles)", string.Join(",", Sources));
        Check(Forms.Length == 4, "four forms (sub-singleResult-non-hi, sub-singleResult-hi, pack-non-hi, pack-hi)",
            string.Join(",", Forms));
        Check(Languages.Length == 4, "four languages per run", string.Join(",", Languages.Select(l => l.Code)));
        // UP-08: the canon is ISO 639-2/T, i.e. DEU and FRA. The old form (GER, FRE) is only
        // input now and is translated on read — here the output is checked, not the input.
        Check(Languages.Select(l => l.Iso).SequenceEqual(new[] { "ENG", "DEU", "FRA", "SPA" }),
            "the canon of the four languages comes from the mapper (ENG/DEU/FRA/SPA, no longer GER/FRE)",
            string.Join("/", Languages.Select(l => l.Code + "=" + l.Iso)));
        Check(Directions.Length == 2, "both directions (download, upload)", string.Join(",", Directions));
        Check(cells == 96, "3 x 4 x 4 x 2 = 96 cells", cells.ToString(CultureInfo.InvariantCulture));

        // The numbers held against the store at the end — computed, not guessed.
        singles = Sources.Length * 2 * Languages.Length * Directions.Length;              // 48
        int packCells = Sources.Length * 2 * Languages.Length * Directions.Length;        // 48
        int moviePackCells = Languages.Length * 2 * Directions.Length;                      // 16
        storedPacks = packCells - moviePackCells;                                          // 32
        Check(singles == 48 && storedPacks == 32 && singles + packCells == cells,
            "48 single cells, 48 pack cells (16 without store path) — sum = 96",
            singles + " + " + packCells + " = " + (singles + packCells));

        // -------------------------------------------------------------------------------------
        // 1. The sources themselves: what the fixture pages really carry (no network).
        // -------------------------------------------------------------------------------------
        Block("Sources against fixtures (tvsubtitles.net, moviesubtitles.org)");
        await SourceRunAsync().ConfigureAwait(false);

        // -------------------------------------------------------------------------------------
        // 2. The 96 cells.
        // -------------------------------------------------------------------------------------
        using (var db = new ScribeDbContext(_workdir, null))
        {
            var registry = new ContentHashRegistry(db, null, null);
            int beforeCells = _checks;
            int n = 0;
            foreach (string source in Sources)
            {
                Block("Source " + source);
                foreach (string form in Forms)
                {
                    foreach (var lang in Languages)
                    {
                        foreach (string direction in Directions)
                        {
                            n++;
                            await CellAsync(db, registry, source, form, lang, direction, n).ConfigureAwait(false);
                        }
                    }
                }
            }

            // ---------------------------------------------------------------------------------
            // 3. The matrix is fully run, and its ids are unique.
            // ---------------------------------------------------------------------------------
            Block("Vollstaendigkeit");
            int blockChecks = beforeCells;
            Check(Groups.Values.Sum() == _checks - blockChecks,
                "the cell checks are fully distributed across the groups (no check without a cell)",
                Groups.Values.Sum() + " Zellpruefungen + " + blockChecks + " Blockpruefungen = " + _checks);
            Check(Visited.Count == cells, "each of the 96 cells was run exactly once",
                Visited.Count.ToString(CultureInfo.InvariantCulture) + " cells");
            Check(OwnIds.Count == db.Files.Count() + db.Tracks.Count() + db.Packs.Count(),
                "the ids in the store are exactly those of the cells (file + track + pack), none duplicated",
                OwnIds.Count.ToString(CultureInfo.InvariantCulture) + " ids, store: "
                + db.Files.Count() + " file / " + db.Tracks.Count() + " track / " + db.Packs.Count() + " pack");

            Check(db.Files.Count() == singles + storedPacks,
                "every cell with a store path has exactly one file entry written",
                db.Files.Count() + " FileList (expectedCount " + (singles + storedPacks) + ": " + singles
                + " single cells + " + storedPacks + " pack cells)");
            Check(db.Tracks.Count() == (singles * 2) + storedPacks,
                "the tracks are those of the cells: one per track, two per single cell (sub + rejection position)",
                db.Tracks.Count() + " Spuren (expectedCount " + ((singles * 2) + storedPacks) + ")");
            Check(db.Packs.Count() == storedPacks,
                "the pack rows are those of the pack cells (without the 16 moviesubtitles pack cells)",
                db.Packs.Count() + " Packs (expectedCount " + storedPacks + ")");
            Check(db.Files.FindAll().Select(f => f.FileId).Distinct().Count() == db.Files.Count()
                  && db.Tracks.FindAll().Select(t => t.TrackId).Distinct().Count() == db.Tracks.Count()
                  && db.Packs.FindAll().Select(p => p.PackId).Distinct().Count() == db.Packs.Count(),
                "no id stands twice (file, track, pack — counted distinct per table)",
                db.Files.Count() + "/" + db.Tracks.Count() + "/" + db.Packs.Count());

            // The SubDL comment contract: the site has no comment field, and the code sends
            // the empty placeholder — on BOTH upload paths. That is the only place where
            // SubDL can be covered without a fixture in this suite; it reads the shipped code.
            string api = await File.ReadAllTextAsync(
                Path.Combine(_root, "Jellyfin.Plugin.SubdlSync", "Api", "ScribeApiClient.cs")).ConfigureAwait(false);
            Check(api.Contains("[\"comment\"] = \"\",", StringComparison.Ordinal)
                  && api.Contains("[\"comment\"] = string.Empty,", StringComparison.Ordinal),
                "SubDL: both upload paths send the empty comment (single + pack, read from the code)");
        }

        // -------------------------------------------------------------------------------------
        // 4. Bericht.
        // -------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("checks per source/form/direction:");
        foreach (var g in Groups.OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            Console.WriteLine("   " + g.Key.Replace("|", " / ", StringComparison.Ordinal).PadRight(48) + g.Value);
        }

        Console.WriteLine();
        Console.WriteLine("matrix: " + _checks + " checks (ST-36_T2, ST-36)");
        if (Failures.Count == 0)
        {
            Console.WriteLine(">>> MATRIX OK: " + _checks + " checks passed");
            return 0;
        }

        Console.WriteLine(">>> MATRIX ERROR: " + Failures.Count + " of " + _checks + " checks failed");
        foreach (string f in Failures)
        {
            Console.WriteLine("   - " + f);
        }

        return 1;
    }

    /// <summary>
    /// The sources themselves: the id form the parser reads from the REAL page, and the
    /// fact that moviesubtitles.org has no seasons. All against fixtures/, never against the network.
    /// </summary>
    private static async Task SourceRunAsync()
    {
        string tvstFixtures = Path.Combine(_root, "scripts/tests/tvsubtitles/fixtures");
        string msubFixtures = Path.Combine(_root, "scripts/tests/moviesubtitles/fixtures");
        bool fixturesThere = File.Exists(Path.Combine(tvstFixtures, "episode-31911.html"))
                             && File.Exists(Path.Combine(msubFixtures, "movie-24811.html"));
        Check(fixturesThere, "the fixture pages are in the tree (this suite makes no network calls)",
            tvstFixtures + " / " + msubFixtures);
        if (!fixturesThere)
        {
            return;
        }

        // ---- tvsubtitles.net: entries of an episode page, one id per language ------------------
        string episode = await File.ReadAllTextAsync(Path.Combine(tvstFixtures, "episode-31911.html"))
            .ConfigureAwait(false);
        var tvst = new TvSubtitlesClient(new HttpClient(FixtureHandler(u => u.AbsolutePath.EndsWith(
            "/episode-31911.html", StringComparison.Ordinal), episode)));
        var entries = await tvst.EntriesAsync(31911).ConfigureAwait(false);
        Check(entries.Count >= 2, "tvst: the episode page carries entries", entries.Count + " entries");

        var spoken = entries.Select(e => e.Language).Distinct().OrderBy(l => l, StringComparer.Ordinal).ToList();
        foreach (string code in new[] { "en", "fr" })
        {
            var entry = entries.FirstOrDefault(e => string.Equals(e.Language, code, StringComparison.Ordinal));
            Check(entry != null && entry.SubtitleId.Length > 0 && entry.SubtitleId.All(char.IsDigit),
                "tvst " + code + ": the id of a single entry is a number",
                entry is null ? "no entry" : entry.SubtitleId);
        }

        Check(!spoken.Contains("de") && !spoken.Contains("es"),
            "tvst: the fixture does NOT carry de/es — these cells run without HTTP (honestly named)",
            "belegt: " + string.Join(",", spoken));

        // The season handle is the form tvst has for a pack — for every language of the matrix.
        foreach (var lang in Languages)
        {
            string site = TvSubtitlesClient.SiteLanguage(lang.Code) ?? string.Empty;
            string handle = TvSubtitlesDownloadEndpoint.SeasonPackId(512, 3, site, 0);
            bool ok = handle == "seasonpack:512:3:" + site + ":0"
                      && TvSubtitlesDownloadEndpoint.TryParseSeasonPackId(
                          handle, out int show, out int season, out string parsed, out int index)
                      && show == 512 && season == 3 && parsed == site && index == 0;
            Check(ok, "tvst " + lang.Code + ": the season handle carries series, season, language and number",
                handle);
        }

        // ---- moviesubtitles.org: movie page, id, and absence of seasons ----------------
        string movie = await File.ReadAllTextAsync(Path.Combine(msubFixtures, "movie-24811.html"))
            .ConfigureAwait(false);
        var msubClient = new MovieSubtitlesClient(new HttpClient(FixtureHandler(
            u => u.AbsolutePath.Contains("movie-24811", StringComparison.Ordinal), movie)));
        var msub = new MovieSubtitlesDownloadEndpoint(msubClient, null);
        var hits = await msub.SearchAsync(new SubtitleQuery(null, null, null, 0, 0, "EN", 0, "24811"))
            .ConfigureAwait(false);
        Check(hits.Count >= 1 && hits.All(h => h.Id.All(char.IsDigit)),
            "msub: the movie page yields entries, the id is a number",
            hits.Count + " Treffer: " + string.Join(",", hits.Select(h => h.Id)));
        Check(hits.All(h => string.Equals(h.Language, "en", StringComparison.Ordinal)),
            "msub: the language of an entry comes from ITS flag (en)", string.Join(",", hits.Select(h => h.Language)));

        var seasonQuery = await msub.SearchAsync(new SubtitleQuery("Samplemovie", null, null, 1, 1, "EN", 2023, "24811"))
            .ConfigureAwait(false);
        Check(seasonQuery.Count == 0, "msub: a season search yields NOTHING — the source has no seasons",
            seasonQuery.Count.ToString(CultureInfo.InvariantCulture) + " Treffer");

        var msubUpload = new MovieSubtitlesUploadEndpoint(msubClient, dryRun: true, null);
        byte[] srt = SrtBytes();
        var answer = await msubUpload.SendAsync(new UploadTicket(
            "Samplemovie", "tt15398776", "872585", 1, 1, "EN", "Samplemovie.2023.en.srt", srt,
            null, "Samplemovie.2023.1080p.WEB-DL", false, false, true, null, 24811, 2023, null)).ConfigureAwait(false);
        Check(!answer.Ok
              && ((answer.Reason ?? string.Empty).Contains("no season packs", StringComparison.Ordinal)
                  || (answer.Reason ?? string.Empty).Contains("no season and no episode", StringComparison.Ordinal)),
            "msub: the upload endpoint rejects a season-pack ticket (there is no season there)",
            answer.Reason ?? "no reason");
        Check(answer.DryRun && answer.Bytes == 0, "msub: the rejection sends nothing", "bytes=" + answer.Bytes);

        // ---- SubDL: no fixture path in this tree — named, not glossed over -------------
        Check(!Directory.Exists(Path.Combine(_root, "scripts/tests/subdl/fixtures")),
            "SubDL: there is no fixture directory in this tree — the HTTP path of this source is NOT covered here");
    }

    /// <summary>A cell of the matrix.</summary>
    private static async Task CellAsync(
        ScribeDbContext db, ContentHashRegistry registry, string source, string form,
        (string Code, string Iso) lang, string direction, int n)
    {
        bool pack = form.StartsWith("pack", StringComparison.Ordinal);
        // "non-hi" ENDS with "-hi" — the form alone decides, not the suffix.
        bool hi = !form.Contains("non-hi", StringComparison.Ordinal);
        string cell = source + " " + form + " " + lang.Code + " " + direction;
        string group = source + "|" + form + "|" + direction;
        int before = _checks;

        if (!Visited.Add("|" + source + "|" + form + "|" + lang.Code + "|" + direction))
        {
            Check(false, "cell run twice: " + cell);
        }

        // moviesubtitles.org has no seasons: the cell checks the SOURCE, not the store.
        if (pack && string.Equals(source, SourceStore.MovieSubtitles, StringComparison.Ordinal))
        {
            await MovieSubPackCellAsync(db, source, form, lang, direction).ConfigureAwait(false);
            Groups[group] = Groups.GetValueOrDefault(group) + (_checks - before);
            return;
        }

        string osHash = "matrix" + n.ToString("D3", CultureInfo.InvariantCulture);
        string imdb = "tt" + (7000000 + n).ToString(CultureInfo.InvariantCulture);
        string tmdb = (900000 + n).ToString(CultureInfo.InvariantCulture);
        int season = 3;
        int episode = 7;
        string showTitle = "Matrix " + lang.Code;
        bool isSeries = !string.Equals(source, SourceStore.MovieSubtitles, StringComparison.Ordinal);
        string release = "Matrix.S03." + lang.Iso + "." + (hi ? "HI." : string.Empty) + "WEB-GRP";
        string siteLang = SiteLanguageOf(source, lang.Code);
        string downloadId = ForeignId(source, pack, n, siteLang);
        string ownUploadId = OwnUploadId(source, n);

        var file = registry.EnsureFile(
            osHash,
            "matrix-item-" + n.ToString(CultureInfo.InvariantCulture),
            "/lib/matrix/" + osHash + ".mkv",
            f =>
            {
                f.FileName = osHash + ".mkv";
                f.ImdbId = imdb;
                f.TmdbId = tmdb;
                f.IsSeries = isSeries;
                if (isSeries)
                {
                    f.Season = season;
                    f.Episode = episode;
                }
            });
        AddOwnId(file.FileId, cell);

        // The track exists in EVERY cell: for a pack it is the MEMBER, otherwise the sub itself.
        if (string.Equals(direction, "download", StringComparison.Ordinal))
        {
            if (pack)
            {
                registry.MarkEmbed(osHash, 0, lang.Code, hi, SubtitleStatus.Observed);
            }
            else
            {
                registry.MarkEmbed(
                    osHash, 0, lang.Code, hi, SubtitleStatus.Downloaded,
                    subdlDownloadId: Is(source, SourceStore.Subdl) ? downloadId : null,
                    tvSubtitlesDownloadId: Is(source, SourceStore.TvSubtitles) ? downloadId : null,
                    moviesubtitlesDownloadId: Is(source, SourceStore.MovieSubtitles) ? downloadId : null);
            }
        }
        else
        {
            if (pack)
            {
                registry.MarkEmbed(osHash, 0, lang.Code, hi, SubtitleStatus.Observed);
            }
            else
            {
                DateTime now = DateTime.UtcNow;
                registry.MarkEmbed(
                    osHash, 0, lang.Code, hi, SubtitleStatus.Uploaded,
                    subdlUploadId: Is(source, SourceStore.Subdl) ? ownUploadId : null,
                    tvSubtitlesUploadId: source == SourceStore.TvSubtitles ? ownUploadId : null,
                    subdlDownloadId: null,
                    tvSubtitlesDownloadId: null,
                    subdlUploadedAt: Is(source, SourceStore.Subdl) ? now : null,
                    tvSubtitlesUploadedAt: source == SourceStore.TvSubtitles ? now : null,
                    moviesubtitlesUploadId: Is(source, SourceStore.MovieSubtitles) ? ownUploadId : null,
                    moviesubtitlesUploadedAt: Is(source, SourceStore.MovieSubtitles) ? now : null);
            }
        }

        var track = db.Tracks.FindById(osHash + "|0")!;
        AddOwnId(track.TrackId, cell);
        string trackId = track.TrackId;

        // ---- Pack cells: the container, its verdict and its membership -----------------------
        string? packId = null;
        PackEntity? packRow = null;
        if (pack)
        {
            string? containerId = string.Equals(direction, "download", StringComparison.Ordinal)
                || Is(source, SourceStore.Subdl)
                    ? downloadId
                    : ownUploadId;

            // ST-36: the TMDb id belongs on the row (it was missing on EVERY pack before this
            // matrix showed it) — therefore it is explicitly passed along here.
            registry.RecordPack(
                imdb, season, lang.Iso, hi, release, containerId,
                new[] { episode }, source,
                absorbedIds: null,
                fingerprint: "matrix-fp-" + n.ToString(CultureInfo.InvariantCulture));

            // ST-36: the TMDb id belongs on the row (it was missing on EVERY pack before this
            // matrix showed it) — the catch-up runs through the own writer.
            registry.SetPackTmdbId(imdb, season, lang.Iso, hi, source, tmdb);

            packRow = db.Packs.FindById(ScribeDbContext.PackKey(imdb, season, lang.Iso, hi, source));
            packId = packRow?.PackId;
            if (packId != null)
            {
                AddOwnId(packId, cell);
                SourceStore.AddMember(db, packId, trackId);
            }
        }

        file = db.Files.FindById(osHash)!;
        track = db.Tracks.FindById(osHash + "|0")!;

        // ---- 1. The own ids in the right form, no doubled mark ---------------------
        string sidecarId = ScribeIds.SidecarIdOf(file.FileId, trackId);
        bool idsOk = ScribeIds.IsFileId(file.FileId)
                     && ScribeIds.IsTrackId(trackId)
                     && ScribeIds.FileOf(trackId) == file.FileId
                     && ScribeIds.IsSidecarId(sidecarId)
                     && (!pack || ScribeIds.IsPackId(packId))
                     && NoDoubledMark(file.FileId + trackId + sidecarId + (packId ?? string.Empty));
        Check(idsOk, cell + ": ids in form (#yyyyy / #yyyyy#zzz / #yyyyy&zzz" + (pack ? " / [xxxx])" : ")"),
            file.FileId + " " + trackId + " " + sidecarId + (pack ? " " + packId : string.Empty));

        // ---- 2. Language and HI sit at the right level ----------------------------------------
        bool ebene = string.Equals(track.Language, lang.Iso, StringComparison.Ordinal)
                     && track.HearingImpaired == hi
                     && !_fileCarriesLanguageOrHi
                     && !db.PackTracks.FindAll().Any(m => string.Equals(m.PackId, file.FileId, StringComparison.Ordinal))
                     && (!pack
                         || (string.Equals(packRow!.Language, lang.Iso, StringComparison.Ordinal)
                             && packRow.HearingImpaired == hi));
        Check(ebene, cell + ": language/HI on pack and track, the file entry carries neither",
            "track " + track.Language + (track.HearingImpaired == true ? "+HI" : string.Empty)
            + (pack ? ", pack " + packRow!.Language + (packRow.HearingImpaired == true ? "+HI" : string.Empty) : ", no pack"));

        // ---- 3. Title ids sit on the entities (file and pack), not only on the verdict ---------------
        bool titel = string.Equals(file.ImdbId, imdb, StringComparison.Ordinal)
                     && string.Equals(file.TmdbId, tmdb, StringComparison.Ordinal)
                     && (!pack
                         || (string.Equals(packRow!.ImdbId, imdb, StringComparison.Ordinal)
                             && string.Equals(packRow.TmdbId, tmdb, StringComparison.Ordinal)));
        Check(titel, cell + ": IMDb and TMDb sit on the file" + (pack ? " AND on the pack" : string.Empty),
            "file " + file.ImdbId + "/" + file.TmdbId
            + (pack ? ", pack " + packRow!.ImdbId + "/" + packRow.TmdbId : string.Empty));

        string subject = pack ? packId! : trackId;
        var upload = db.Uploads.FindById(subject + "|" + source);
        var reference = db.References.FindById(subject + "|" + source);

        if (string.Equals(direction, "download", StringComparison.Ordinal))
        {
            // ---- 4. The reference: the foreign id, in the form of the engine --------------------------
            bool beleg = reference != null
                         && string.Equals(reference.DownloadSourceId, downloadId, StringComparison.Ordinal)
                         && IdFormOk(source, pack, downloadId, siteLang);
            Check(beleg, cell + ": reference.DownloadSourceId carries the foreign id in the form of the source",
                (reference?.DownloadSourceId ?? "none") + " (expectedCount " + downloadId + ")");

            // ---- 5. Membership: yes in the pack (with language/HI), no as single ----------------------
            if (pack)
            {
                var member = db.PackTracks.FindById(packId + "|" + trackId);
                Check(member != null
                      && string.Equals(SourceStore.PackOfTrack(db, trackId), packId, StringComparison.Ordinal)
                      && SourceStore.TracksOfPack(db, packId).Count == 1,
                    cell + ": the track stands as a member in pack_track, with language and HI on the pack",
                    (member == null ? "no row" : packId + "|" + trackId) + ", pack "
                    + (packRow!.Language) + (packRow.HearingImpaired == true ? "+HI" : string.Empty));
            }
            else
            {
                Check(SourceStore.PackOfTrack(db, trackId) is null
                      && !db.PackTracks.FindAll().Any(m => string.Equals(m.TrackId, trackId, StringComparison.Ordinal)),
                    cell + ": a single sub without a pack does NOT stand in pack_track",
                    SourceStore.PackOfTrack(db, trackId) ?? "no membership");
            }
        }
        else
        {
            // ---- 4. The verdict: source and timestamp ------------------------------------------------
            Check(upload != null
                  && string.Equals(upload.Source, source, StringComparison.Ordinal)
                  && upload.UploadedAt.HasValue,
                cell + ": the verdict sits in upload with Source = " + source + " and UploadedAt set",
                upload == null ? "no row" : upload.Source + " @" + upload.UploadedAt?.ToString("O", CultureInfo.InvariantCulture));

            // ---- 5. The own upload id --------------------------------------------------
            if (pack)
            {
                // WritePackMark has no UploadedId parameter for the pack: the container id
                // lands in the id column of the reference. tvst gives NO id back for the upload
                // (TM-19), so the reference is absent there.
                bool kennung = Is(source, SourceStore.Subdl)
                    ? reference != null
                      && string.Equals(reference.DownloadSourceId, downloadId, StringComparison.Ordinal)
                      && IdFormOk(source, true, downloadId, siteLang)
                      && reference.UploadedId is null
                    : reference == null;
                Check(kennung, cell + ": the container id sits on the reference"
                               + (Is(source, SourceStore.Subdl) ? " (upload.UploadedId stays empty for packs)" : " (the source gives none back)"),
                    "reference=" + (reference?.DownloadSourceId ?? "none") + ", uploadedId=" + (reference?.UploadedId ?? "empty"));
            }
            else
            {
                // SubDL names the upload id (n_id); tvst/msub give none back.
                bool kennung = Is(source, SourceStore.Subdl)
                    ? reference != null
                      && string.Equals(reference.UploadedId, ownUploadId, StringComparison.Ordinal)
                      && ownUploadId.Length == 10
                    : reference == null;
                Check(kennung, cell + ": " + (Is(source, SourceStore.Subdl)
                        ? "reference.UploadedId carries the own upload id"
                        : "the source gives no upload id back — UploadedId stays empty"),
                    "uploadedId=" + (reference?.UploadedId ?? "empty"));
            }

            // ---- 6. The comment the source really sends along -------------------------------
            (string comment, string expected, string rule) = BuildComment(source, pack, lang, hi, imdb, tmdb, showTitle, season, episode);
            bool kommentar = string.Equals(comment, expected, StringComparison.Ordinal)
                             && !comment.Contains(_pluginVersion, StringComparison.Ordinal)
                             && !comment.Contains("Sub Scribe", StringComparison.OrdinalIgnoreCase)
                             && !comment.Contains("sub-scribe", StringComparison.OrdinalIgnoreCase);
            Check(kommentar, cell + ": the comment field matches " + rule + " and carries NO plugin version",
                comment.Length == 0 ? "(empty)" : comment);
        }

        // ---- 7. Rejection and bad download: open, or with source, id and member -----------
        if (pack)
        {
            registry.RecordPackRefusal(
                imdb, season, lang.Iso, hi, "duplicate on the source",
                "matrix-fp-" + n.ToString(CultureInfo.InvariantCulture), source,
                "matrix-sig-" + n.ToString(CultureInfo.InvariantCulture));
            var after = db.Uploads.FindById(packId + "|" + source);
            var beleg = db.References.FindById(packId + "|" + source);
            // SubDL names a container id — the reference STAYS, even if the source later
            // rejects the container. tvst gives no id back for the upload (TM-19),
            // so there was never a reference there; the rejection still stands open.
            bool belegBleibt = !Is(source, SourceStore.Subdl) && !string.Equals(direction, "download", StringComparison.Ordinal)
                ? beleg == null
                : beleg != null && string.Equals(beleg.DownloadSourceId, downloadId, StringComparison.Ordinal);
            Check(after != null
                  && after.RefusedAt.HasValue
                  && !after.UploadedAt.HasValue
                  && string.Equals(after.RefusedReason, "duplicate on the source", StringComparison.Ordinal)
                  && belegBleibt,
                cell + ": a rejection stands as an OPEN verdict (RefusedAt, no UploadedAt)"
                       + (beleg != null ? ", the reference stays (" + beleg.DownloadSourceId + ")" : " (the source had no id)"),
                after == null ? "no row" : "refused " + after.RefusedAt?.ToString("O", CultureInfo.InvariantCulture));

            string member = "Matrix.S03E07." + siteLang + ".srt";
            var bad = SourceStore.RecordBadApple(
                db, trackId, source, downloadId, lang.Code, RejectReason.CandidateRejected, member: member);
            Check(bad != null
                  && string.Equals(bad.Source, source, StringComparison.Ordinal)
                  && string.Equals(bad.SourceId, downloadId, StringComparison.Ordinal)
                  && string.Equals(bad.Member, member, StringComparison.Ordinal)
                  && db.BadApples.FindById(trackId + "|" + source + "|" + downloadId + "|" + member) != null,
                cell + ": the bad download stands in badapple — source, foreign id, member (pack member)",
                bad?.Member ?? "no row");
        }
        else
        {
            // A single sub that was rejected: the track carries the verdict "rejected", the source
            // stays OPEN (no UploadedAt, no upload id) — at a second position so that
            // the direction of this cell stays untouched.
            registry.MarkEmbed(osHash, 1, lang.Iso, hi, SubtitleStatus.Rejected, reason: RejectReason.DuplicateRemote);
            var rejected = db.Tracks.FindById(osHash + "|1")!;
            AddOwnId(rejected.TrackId, cell);
            var mark = SourceStore.MarkOf(db, rejected.TrackId, source);
            Check(string.Equals(rejected.Status, SubtitleStatus.Rejected, StringComparison.Ordinal) && !mark.IsClosed,
                cell + ": a rejection is an OPEN verdict (track rejected, source not isClosed)",
                rejected.Status + ", closed=" + mark.IsClosed);

            var bad = SourceStore.RecordBadApple(
                db, rejected.TrackId, source, downloadId, lang.Code, RejectReason.CandidateRejected);
            Check(bad != null
                  && string.Equals(bad.Source, source, StringComparison.Ordinal)
                  && string.Equals(bad.SourceId, downloadId, StringComparison.Ordinal)
                  && bad.Member.Length == 0,
                cell + ": the bad download stands in badapple — source and id, member EMPTY for single download",
                bad == null ? "no row" : "member='" + bad.Member + "'");
        }

        Groups[group] = Groups.GetValueOrDefault(group) + (_checks - before);
    }

    /// <summary>
    /// The 16 pack cells of moviesubtitles.org: the source has no seasons. Exactly that is checked
    /// — against the real page (fixture) and the real upload endpoint. Nothing is written.
    /// </summary>
    private static async Task MovieSubPackCellAsync(
        ScribeDbContext db, string source, string form, (string Code, string Iso) lang, string direction)
    {
        bool hi = !form.Contains("non-hi", StringComparison.Ordinal);
        string cell = source + " " + form + " " + lang.Code + " " + direction;
        string group = source + "|" + form + "|" + direction;
        int before = _checks;

        string fixture = Path.Combine(_root, "scripts/tests/moviesubtitles/fixtures/movie-24811.html");
        string page = await File.ReadAllTextAsync(fixture).ConfigureAwait(false);
        var client = new MovieSubtitlesClient(new HttpClient(FixtureHandler(
            u => u.AbsolutePath.Contains("movie-24811", StringComparison.Ordinal), page)));

        var endpoint = new MovieSubtitlesDownloadEndpoint(client, null);
        var hits = await endpoint.SearchAsync(
            new SubtitleQuery("Samplemovie", null, null, 3, 7, lang.Code, 2023, "24811")).ConfigureAwait(false);
        Check(hits.Count == 0,
            cell + ": the season search of the source is empty — moviesubtitles.org has no season",
            hits.Count.ToString(CultureInfo.InvariantCulture) + " Treffer");

        // The same finding also as a rule of the source: its upload endpoint rejects a pack.
        var upload = new MovieSubtitlesUploadEndpoint(client, dryRun: true, null);
        var answer = await upload.SendAsync(new UploadTicket(
            "Samplemovie", "tt15398776", "872585", 3, 7, lang.Code,
            "Matrix.S03." + lang.Iso + (hi ? ".HI" : string.Empty) + ".zip",
            ZipBytes(), null, "Samplemovie.2023.1080p.WEB-DL", hi, false, true, null, 24811, 2023, null))
            .ConfigureAwait(false);
        Check(!answer.Ok
              && ((answer.Reason ?? string.Empty).Contains("no season packs", StringComparison.Ordinal)
                  || (answer.Reason ?? string.Empty).Contains("no season and no episode", StringComparison.Ordinal)),
            cell + ": the upload endpoint rejects the season-pack ticket (there is no season there)",
            answer.Reason ?? "no reason");

        // nothing written: no pack, no reference, no verdict for this source
        Check(db.Packs.FindAll().All(p => !Is(p.Source, source)
                || !string.Equals(p.Language, lang.Iso, StringComparison.Ordinal)),
            cell + ": the cell writes NO pack row (the source cannot fill it)",
            db.Packs.Count() + " pack rows in store");
    }

    /// <summary>Builds the comment the source really sends for this form, and the rule behind it.</summary>
    private static (string Comment, string Expected, string Rule) BuildComment(
        string source, bool pack, (string Code, string Iso) lang, bool hi,
        string imdb, string tmdb, string showTitle, int season, int episode)
    {
        long? tmdbId = long.Parse(tmdb, CultureInfo.InvariantCulture);
        byte[] srt = SrtBytes();

        if (Is(source, SourceStore.TvSubtitles))
        {
            TvSubtitlesUpload payload = pack
                ? TvSubtitlesClient.BuildSeasonPack(
                    512, season, lang.Code, "Matrix.S03." + lang.Iso + (hi ? ".HI" : string.Empty) + ".zip",
                    ZipBytes(), release: "Matrix.S03." + lang.Iso + "-GRP", tmdbId: tmdbId, imdbId: imdb,
                    hearingImpaired: hi, showTitle: showTitle, year: 2021)
                : TvSubtitlesClient.BuildUpload(
                    512, season, episode, lang.Code, "Matrix.S03E07." + lang.Iso + ".srt", srt,
                    release: "Matrix.S03E07." + lang.Iso + "-GRP", tmdbId: tmdbId, imdbId: imdb,
                    showTitle: showTitle, episodeTitle: "Pilot", year: 2021);
            string comment = Field(payload.Fields, "comment");
            string release = pack
                ? "Matrix.S03." + lang.Iso + "-GRP"
                : "Matrix.S03E07." + lang.Iso + "-GRP";
            string expected = pack
                ? UploadComment.Season(imdb, tmdb, season, showTitle, 2021, release)
                : UploadComment.Series(imdb, tmdb, season, episode, showTitle, "Pilot", 2021, release);
            return (comment, expected, pack ? "UploadComment.Season (season row)" : "UploadComment.Series (episode row)");
        }

        if (Is(source, SourceStore.MovieSubtitles))
        {
            var payload = MovieSubtitlesClient.BuildUpload(
                24811, lang.Code, "Samplemovie.2023.1080p.WEB-DL", "Samplemovie.2023." + lang.Iso + ".srt", srt,
                rip: null, author: null, tmdbId: tmdbId, imdbId: imdb,
                movieTitle: "Samplemovie", year: 2023);
            string comment = Field(payload.Fields, "comments");
            string expected = UploadComment.Movie(imdb, tmdb, "Samplemovie", 2023, "Samplemovie.2023.1080p.WEB-DL");
            return (comment, expected, "UploadComment.Movie (movie row)");
        }

        // SubDL: the API has no comment field — the code sends the empty placeholder on BOTH paths
        // here the contract is checked, not an HTTP response (the `apiclient` suite
        // covers the transport).
        return (string.Empty, string.Empty, "the SubDL contract (no comment field, empty placeholder)");
    }

    private static string Field(IReadOnlyList<KeyValuePair<string, string>> fields, string name)
        => fields.FirstOrDefault(f => string.Equals(f.Key, name, StringComparison.Ordinal)).Value ?? string.Empty;

    /// <summary>The foreign id, as the engine keeps it — by form and source.</summary>
    private static string ForeignId(string source, bool pack, int n, string siteLang)
    {
        if (Is(source, SourceStore.TvSubtitles) && pack)
        {
            // The site has no single entry for a season: its handle names series, season,
            // language and the number in the archive (SR-08).
            return TvSubtitlesDownloadEndpoint.SeasonPackId(512, 3, siteLang, n % 3);
        }

        // All three sources keep a number for ONE entry; the values are new per cell, the
        // FORM is that of the source.
        return Is(source, SourceStore.TvSubtitles)
            ? (170000 + n).ToString(CultureInfo.InvariantCulture)
            : Is(source, SourceStore.MovieSubtitles)
                ? (132000 + n).ToString(CultureInfo.InvariantCulture)
                : (5000000 + n).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The form a foreign id MUST have — by source and form.</summary>
    private static bool IdFormOk(string source, bool pack, string id, string siteLang)
    {
        if (Is(source, SourceStore.TvSubtitles) && pack)
        {
            return TvSubtitlesDownloadEndpoint.TryParseSeasonPackId(
                       id, out int show, out int season, out string language, out int index)
                   && show == 512 && season == 3
                   && string.Equals(language, siteLang, StringComparison.Ordinal) && index >= 0;
        }

        return id.Length > 0 && id.All(char.IsDigit);
    }

    /// <summary>The own upload id: only SubDL gives one back.</summary>
    private static string OwnUploadId(string source, int n)
        => Is(source, SourceStore.Subdl)
            ? "N" + n.ToString("D8", CultureInfo.InvariantCulture) + "Q"
            : string.Empty;

    private static string SiteLanguageOf(string source, string code)
        => Is(source, SourceStore.TvSubtitles)
            ? TvSubtitlesClient.SiteLanguage(code) ?? code.ToLowerInvariant()
            : Is(source, SourceStore.MovieSubtitles)
                ? MovieSubtitlesClient.SiteLanguage(code) ?? code.ToLowerInvariant()
                : code;

    private static bool Is(string a, string b) => string.Equals(a, b, StringComparison.Ordinal);

    private static string Canonical(string code)
        => Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical(code) ?? code;

    private static bool NoDoubledMark(string ids)
        => !ids.Contains("[[", StringComparison.Ordinal)
           && !ids.Contains("##", StringComparison.Ordinal)
           && !ids.Contains("&&", StringComparison.Ordinal);

    private static bool HasLanguageOrHiOnFile()
    {
        // ST-20: the FILE carries no language and no HI — the membership is that of the track.
        return typeof(FileEntity).GetProperty("Language", BindingFlags.Public | BindingFlags.Instance) != null
               || typeof(FileEntity).GetProperty("HearingImpaired", BindingFlags.Public | BindingFlags.Instance) != null
               || typeof(FileEntity).GetProperty("PackId", BindingFlags.Public | BindingFlags.Instance) != null;
    }

    private static void AddOwnId(string id, string cell)
    {
        if (!OwnIds.Add(id))
        {
            Check(false, cell + ": the id " + id + " was assigned a second time");
        }
    }

    private static byte[] SrtBytes()
        => Encoding.UTF8.GetBytes(
            "1\n00:00:01,000 --> 00:00:02,000\nMatrix line one\n\n"
            + "2\n00:00:03,000 --> 00:00:04,000\nMatrix line two\n");

    private static byte[] ZipBytes()
    {
        using var buffer = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(
                   buffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("Matrix.S03E07.ENG.srt");
            using var stream = entry.Open();
            byte[] srt = SrtBytes();
            stream.Write(srt, 0, srt.Length);
        }

        return buffer.ToArray();
    }

    /// <summary>A stub that answers exactly one page from fixtures/ — else 404. No network.</summary>
    private static HttpMessageHandler FixtureHandler(Func<Uri, bool> match, string body)
        => new DelegateHandler(uri => match(uri) ? body : null);

    private sealed class DelegateHandler : HttpMessageHandler
    {
        private readonly Func<Uri, string?> _body;

        public DelegateHandler(Func<Uri, string?> body) => _body = body;

        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            string? body = _body(request.RequestUri!);
            var response = body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(string.Empty) }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "text/html"),
                };
            return Task.FromResult(response);
        }
    }
}
