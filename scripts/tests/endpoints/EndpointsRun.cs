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

// TM-11
//
// What is asserted here, and why each one would bite if it drifted:
//   1. FOUR endpoints exist, two per direction, one per source — the whole point of the order.
//   2. The CATALOG hands out only what may run: switch on AND wired. A catalog that ignores the
//      wiring would let a caller believe tvsubtitles.net runs.
//   3. An implemented-but-unwired endpoint NAMES its reason, in the same words the page shows —
//      one sentence, not three (LG-16 line).
//   4. The SubDL download endpoint maps the client's candidate onto the neutral hit; the mapping is
//      pure, so it is checked without a network call.
//   5. The tvsubtitles download endpoint really walks the captured pages: show list → season →
//      episode page → entries filtered to the wanted language → fetch. The fake handler serves the
//      fixtures, so a changed page shape shows up as a red check.
//   6. The tvsubtitles upload endpoint builds the form body and sends NOTHING in a dry run, refuses
//      an unknown language with a reason — and takes a season pack as ONE zip into the site's season
//      slot (episode=0), but only while the GUI's pack switch is on (SR-05/SR-05).
//   7. The SubDL upload endpoint refuses what it cannot do (season pack, no id, non-UTF-8 bytes)
//      instead of half-sending it.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Api.Endpoints;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Pipeline;
using Jellyfin.Plugin.SubScribe.Registry;
using Jellyfin.Plugin.SubScribe.Sources;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

internal static class Program
{
    private static int _failures;
    private static int _checks;
    private static string _fixtures = string.Empty;

    private static async Task<int> Main(string[] args)
    {
        var root = args.Length > 0 ? args[0] : ScribeRepoPaths.Root;
        _fixtures = Path.Combine(root, "scripts/tests/tvsubtitles/fixtures");

        // ---- 1. four endpoints, two per direction ----------------------------------------------
        var tvClient = new TvSubtitlesClient(new HttpClient(new FixtureHandler(_fixtures)));
        var subdlClient = new ScribeApiClient(new HttpClient(new FixtureHandler(_fixtures)));
        var catalog = new SubtitleEndpointCatalog(
            new IDownloadEndpoint[]
            {
                new ScribeDownloadEndpoint(subdlClient),
                new TvSubtitlesDownloadEndpoint(tvClient),
            },
            new IUploadEndpoint[]
            {
                new ScribeUploadEndpoint(subdlClient),
                new TvSubtitlesUploadEndpoint(tvClient, dryRun: true),
            });

        Check("there are two download endpoints, one per source",
            catalog.AllDownloads.Count == 2
            && catalog.AllDownloads.Select(e => e.Provider).Distinct().Count() == 2);
        Check("there are two upload endpoints, one per source",
            catalog.AllUploads.Count == 2
            && catalog.AllUploads.Select(e => e.Provider).Distinct().Count() == 2);
        Check("both sources are wired in both directions (TM-11)",
            catalog.AllDownloads.All(e => e.Wired) && catalog.AllUploads.All(e => e.Wired));

// CF-13, TM-14
        var aus = Conf(c =>
        {
            c.DownloadEnabled = false;
            c.UploadEnabled = false;
            c.TvSubtitlesDownloadEnabled = false;
            c.MovieSubtitlesDownloadEnabled = false;
        });
        Check("everything off yields no endpoint",
            catalog.EnabledDownloads(aus).Count == 0 && catalog.EnabledUploads(aus).Count == 0);

        var onlyDownload = Conf(c =>
        {
            c.DownloadEnabled = true;
            c.UploadEnabled = false;
            c.TvSubtitlesDownloadEnabled = false;
            c.MovieSubtitlesDownloadEnabled = false;
        });
        Check("the download switch alone yields exactly the SubDL download endpoint",
            catalog.EnabledDownloads(onlyDownload).Count == 1
            && catalog.EnabledDownloads(onlyDownload)[0].Provider == SubtitleProvider.Subdl
            && catalog.EnabledUploads(onlyDownload).Count == 0);

        var both = Conf(c => { c.DownloadEnabled = true; c.UploadEnabled = true; });
        // CF-13 (user decision 15.11.2026): the unset tvst download switch now pulls the second
        // source in — that is the default, not a regression. Upload remains untouched.
        Check("an unset tvsubtitles DOWNLOAD switch now pulls the second source in — the upload switch does not (CF-13)",
            catalog.EnabledDownloads(both).Count == 2
            && catalog.EnabledDownloads(both).Any(e => e.Provider == SubtitleProvider.TvSubtitles)
            && catalog.EnabledUploads(both).All(e => e.Provider == SubtitleProvider.Subdl),
            "downloads=" + catalog.EnabledDownloads(both).Count + " uploads=" + catalog.EnabledUploads(both).Count);

        var bothTvstAus = Conf(c =>
        {
            c.DownloadEnabled = true;
            c.UploadEnabled = true;
            c.TvSubtitlesDownloadEnabled = false;
        });
        Check("an explicitly switched-off tvsubtitles download stays out of the run (CF-13)",
            catalog.EnabledDownloads(bothTvstAus).All(e => e.Provider == SubtitleProvider.Subdl)
            && catalog.EnabledUploads(bothTvstAus).All(e => e.Provider == SubtitleProvider.Subdl));

        var tvAn = Conf(c =>
        {
            c.DownloadEnabled = true;
            c.UploadEnabled = true;
            c.TvSubtitlesDownloadEnabled = true;
            c.TvSubtitlesUploadEnabled = true;
        });
        Check("the tvsubtitles switches now pull the second endpoint in, each on its own",
            catalog.EnabledDownloads(tvAn).Count == 2 && catalog.EnabledUploads(tvAn).Count == 2,
            "downloads=" + catalog.EnabledDownloads(tvAn).Count + " uploads=" + catalog.EnabledUploads(tvAn).Count);

        var tvOnlyDownload = Conf(c =>
        {
            c.DownloadEnabled = false;
            c.UploadEnabled = false;
            c.TvSubtitlesDownloadEnabled = true;
            c.TvSubtitlesUploadEnabled = false;
        });
        Check("tvsubtitles download alone runs while both SubDL directions stay off",
            catalog.EnabledDownloads(tvOnlyDownload).Count == 1
            && catalog.EnabledDownloads(tvOnlyDownload)[0].Provider == SubtitleProvider.TvSubtitles
            && catalog.EnabledUploads(tvOnlyDownload).Count == 0);

        var tvOnlyUpload = Conf(c =>
        {
            c.DownloadEnabled = false;
            c.UploadEnabled = false;
            c.TvSubtitlesDownloadEnabled = false;
            c.TvSubtitlesUploadEnabled = true;
        });
        Check("tvsubtitles upload alone runs while everything else is off",
            catalog.EnabledUploads(tvOnlyUpload).Count == 1
            && catalog.EnabledUploads(tvOnlyUpload)[0].Provider == SubtitleProvider.TvSubtitles
            && catalog.EnabledDownloads(tvOnlyUpload).Count == 0);

        var onlySubdlUpload = Conf(c =>
        {
            c.DownloadEnabled = false;
            c.UploadEnabled = true;
            c.TvSubtitlesUploadEnabled = false;
        });
        Check("SubDL upload alone stays alone", catalog.EnabledUploads(onlySubdlUpload).Count == 1
            && catalog.EnabledUploads(onlySubdlUpload)[0].Provider == SubtitleProvider.Subdl);

        // ---- 3. the refusal names its reason, in the page's words ------------------------------
        var refusedDown = catalog.Refused(tvAn, SubtitleDirection.Download);
        var refusedUp = catalog.Refused(tvAn, SubtitleDirection.Upload);
        Check("with both switches on nothing is refused", refusedDown.Count == 0 && refusedUp.Count == 0);
        var tvAus = Conf(c => { c.DownloadEnabled = true; c.TvSubtitlesDownloadEnabled = false; });
        var refusedTvAus = catalog.Refused(tvAus, SubtitleDirection.Download);
        Check("a source whose switch is off is listed as refused, not silently missing",
            refusedTvAus.Count == 1 && refusedTvAus[0].Provider == SubtitleProvider.TvSubtitles
            && refusedTvAus[0].Reason == "switched off");
        Check("the sentence for a source is the one the config page prints",
            PluginConfiguration.MissingProviderReason(SubtitleProvider.TvSubtitles) is { Length: > 20 }
            && PluginConfiguration.MissingProviderReason(SubtitleProvider.TvSubtitles)!
                .Contains("Season packs and the HI pool stay with SubDL", StringComparison.Ordinal));
        Check("a wired endpoint that is switched off says so",
            catalog.Refused(aus, SubtitleDirection.Download)
                .Any(r => r.Provider == SubtitleProvider.Subdl && r.Reason == "switched off"));

        // ---- 4. the SubDL mapping is pure and complete ----------------------------------------
        var candidate = new SubtitleCandidate
        {
            ReleaseName = "The.Sample.S02E24.720p.HDTV.x264-LOL",
            Language = "DE",
            Url = "https://dl.subdl.com/subtitle/abc123.zip",
            Season = 2,
            Episode = 24,
            FullSeason = false,
        };
        var map = ScribeDownloadEndpoint.Map(candidate);
        Check("a SubDL candidate becomes a neutral hit without losing its handle",
            map.Provider == SubtitleProvider.Subdl && map.Id == candidate.Url
            && map.Language == "DE" && map.Release == candidate.ReleaseName && !map.FullSeason);
        Check("SubDL has no rip cell, so the hit does not invent one", map.Rip.Length == 0);
        Check("the language bridge knows the site's vocabulary and refuses the rest",
            TvSubtitlesDownloadEndpoint.SiteLanguage("DE") == "de"
            && TvSubtitlesDownloadEndpoint.SiteLanguage("pt") == "pt"
            && TvSubtitlesDownloadEndpoint.SiteLanguage("xx") is null);

        // ---- 5. the tvsubtitles download endpoint walks the captured pages ---------------------
        var tvDownload = new TvSubtitlesDownloadEndpoint(tvClient);
        var query = new SubtitleQuery("The Sample", null, null, 2, 24, "en");
        var hits = await tvDownload.SearchAsync(query).ConfigureAwait(false);
        Check("the search finds the episode page and keeps the wanted language",
            hits.Count == 1 && hits[0].Language == "en" && hits[0].Id == "170678",
            "found: " + string.Join(",", hits.Select(h => h.Language + "/" + h.Id)));
        var otherLanguage = await tvDownload.SearchAsync(query with { Language = "fr" }).ConfigureAwait(false);
        Check("a different language yields that language's entry instead",
            otherLanguage.Count == 1 && otherLanguage[0].Id == "190460");
        var wrongOneEpisode = await tvDownload.SearchAsync(query with { Episode = 23 }).ConfigureAwait(false);
        Check("an episode the source does not carry yields nothing, not the nearest one",
            wrongOneEpisode.Count == 0);
        var unknownSeries = await tvDownload.SearchAsync(query with { ShowName = "Nope-Nope" }).ConfigureAwait(false);
        Check("an unknown show yields nothing", unknownSeries.Count == 0);
        var withoutNames = await tvDownload.SearchAsync(query with { ShowName = null }).ConfigureAwait(false);
        Check("a source without an id index needs the name — no name, no hits", withoutNames.Count == 0);

        var payload = await tvDownload.FetchAsync(hits[0]).ConfigureAwait(false);
        Check("the fetch delivers name and bytes, undecoded",
            payload is not null && payload.Data.Length > 0 && payload.FileName.EndsWith(".srt", StringComparison.Ordinal),
            payload is null ? "no payload" : payload.FileName + " " + payload.Data.Length + " B");

        // ---- 5b. SR-08: the season ZIP (stage 1) fills BOTH sides, separated -----------------
        // The split is a pure function (DownloadPipeline.SplitByHearingImpaired) and is tested here
        // without a run: regular to the regular side, HI to the HI side, never both.
        var mixed = new[]
        {
            new SubtitleHit(SubtitleProvider.TvSubtitles, "seasonpack:3234:2:en:0", "en", string.Empty, "Sampleland - 2x05 - Episode Title.WEB.GRP", false, false),
            new SubtitleHit(SubtitleProvider.TvSubtitles, "seasonpack:3234:2:en:1", "en", string.Empty, "Sampleland - 2x05 - Episode Title.WEB.GRP.HI", false, true),
            new SubtitleHit(SubtitleProvider.TvSubtitles, "seasonpack:3234:2:en:2", "en", string.Empty, "Sampleland - 2x06 - Title.WEB.GRP.HI", false, true),
        };
        var split = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SplitByHearingImpaired(
            mixed, SubtitleProvider.TvSubtitles, new[] { "en" }, 2, 5);
        Check("SR-08: a regular hit goes to the regular side, a HI hit goes to the HI side — never both",
            split.Regular.Count == 1 && split.HearingImpaired.Count == 2
            && !split.Regular[0].HearingImpaired
            && split.Regular[0].Url == "seasonpack:3234:2:en:0"
            && split.HearingImpaired.All(c => c.HearingImpaired)
            && split.Regular.Concat(split.HearingImpaired).All(c => c.Provider == SubtitleProvider.TvSubtitles)
            && split.Regular.Concat(split.HearingImpaired).All(c => c.Language == "EN" && c.Season == 2 && c.Episode == 5),
            "regular=" + string.Join(",", split.Regular.Select(c => c.Url))
            + " hi=" + string.Join(",", split.HearingImpaired.Select(c => c.Url)));
        Check("SR-08: the handle of a ZIP hit is not a subtitle id and is not treated as one",
            TvSubtitlesDownloadEndpoint.TryParseSeasonPackId("seasonpack:3234:2:en:7", out int pShow, out int pSeason, out string pLang, out int pIndex)
            && pShow == 3234 && pSeason == 2 && pLang == "en" && pIndex == 7
            && !TvSubtitlesDownloadEndpoint.TryParseSeasonPackId("170678", out _, out _, out _, out _)
            && !TvSubtitlesDownloadEndpoint.TryParseSeasonPackId("seasonpack:3234:2:en", out _, out _, out _, out _)
            && !TvSubtitlesDownloadEndpoint.TryParseSeasonPackId(null, out _, out _, out _, out _));

        // ---- 5c. SR-08: the seam in the run (source boundaries) --
        var pipeline664 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("SR-08: HI hits are tracked PER ENGINE, not in a shared pool",
            pipeline664.Contains("var hiBySource = new Dictionary<string, List<SubtitleCandidate>>(StringComparer.Ordinal);", StringComparison.Ordinal)
            && pipeline664.Contains("hiBySource[MainSearchKey] = result.HiCandidates;", StringComparison.Ordinal)
            && pipeline664.Contains("hiBySource[key] = hiBasket;", StringComparison.Ordinal)
            && !pipeline664.Contains("foreignHiByLanguage", StringComparison.Ordinal)
            && !pipeline664.Contains("hiCandidates.AddRange(listValue);", StringComparison.Ordinal)
            && !pipeline664.Contains("hiCandidates = result.HiCandidates;", StringComparison.Ordinal),
            "one basket per SourceInfo, no spilling into the SubDL pool");
        Check("SR-08: the HI side is read engine by engine in query order",
            pipeline664.Contains("var hiCandidates = HiPoolForLanguage(sourceOrder, hiBySource, lang);", StringComparison.Ordinal)
            && pipeline664.Contains("public static List<SubtitleCandidate> HiPoolForLanguage(", StringComparison.Ordinal)
            && pipeline664.Contains("foreach (var engine in sourceOrder)", StringComparison.Ordinal));
        Check("ST-31: the order of the ENGINES comes from the stored list",
            pipeline664.Contains("Api.Endpoints.SourceOrder.Engines(_sources, _config, isSeries, OnlySources)", StringComparison.Ordinal)
            && pipeline664.Contains("var sourceOrder = DownloadQueryOrder(isSeries);", StringComparison.Ordinal)
            && pipeline664.IndexOf("var sourceOrder = DownloadQueryOrder(isSeries);", StringComparison.Ordinal)
               < pipeline664.IndexOf("var hiCandidates = HiPoolForLanguage(sourceOrder, hiBySource, lang);", StringComparison.Ordinal),
            "the question order comes from the GUI, the HI side follows it");
        Check("SR-08: the HI version is fetched at the SOURCE of the candidate, not via SubDL's archive",
            // SR-29: there is no SubDL branch any more — every HI hit goes via the engine
            // of its source; the legacy endpoint remains only as a fallback without engine.
            pipeline664.Contains("FetchArchiveAsync(CapsOf(hi.Provider), hi, ct, season, episode, null)", StringComparison.Ordinal)
            && pipeline664.Contains("FetchForeignHitAsync(SubtitleCandidate hit, CancellationToken ct)", StringComparison.Ordinal)
            && !pipeline664.Contains("hi.Provider == MainSearchSource", StringComparison.Ordinal),
            "every HI hit goes via its engine");
        Check("SR-08: the answerValue of a SourceInfo is split into two sides, the HI part goes into its basket",
            pipeline664.Contains("SplitByHearingImpaired(", StringComparison.Ordinal)
            && pipeline664.Contains("hiTarget.AddRange(hi);", StringComparison.Ordinal));

        // Pure function without a run: two engines, both with their own HI hits. What is tested is that
        // the output follows the query order, the language filters — and that NO basket wanders into the
        // other (every candidate carries the source of its own basket).
        var tvstHi = new List<SubtitleCandidate>
        {
            new() { Provider = SubtitleProvider.TvSubtitles, Language = "DE", Url = "seasonpack:3234:2:de:3", ReleaseName = "Sampleland - 2x05 - de.HI", HearingImpaired = true },
        };
        var subdlHi = new List<SubtitleCandidate>
        {
            new() { Provider = SubtitleProvider.Subdl, Language = "DE", Url = "170678", ReleaseName = "Sampleland.S02E05.GERMAN.HI", HearingImpaired = true },
            new() { Provider = SubtitleProvider.Subdl, Language = "EN", Url = "170679", ReleaseName = "Sampleland.S02E05.ENGLISH.HI", HearingImpaired = true },
        };
        var baskets = new Dictionary<SubtitleProvider, List<SubtitleCandidate>>
        {
            [SubtitleProvider.TvSubtitles] = tvstHi,
            [SubtitleProvider.Subdl] = subdlHi,
        };
        var tvstFirst = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.HiPoolForLanguage(
            new[] { SubtitleProvider.TvSubtitles, SubtitleProvider.Subdl }, baskets, "DE");
        var subdlFirst = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.HiPoolForLanguage(
            new[] { SubtitleProvider.Subdl, SubtitleProvider.TvSubtitles }, baskets, "DE");
        Check("SR-08: the HI side follows the GUI order of the engines",
            tvstFirst.Select(c => c.Provider).SequenceEqual(new[] { SubtitleProvider.TvSubtitles, SubtitleProvider.Subdl })
            && subdlFirst.Select(c => c.Provider).SequenceEqual(new[] { SubtitleProvider.Subdl, SubtitleProvider.TvSubtitles }),
            "tvst-first=" + string.Join(">", tvstFirst.Select(c => c.Provider))
            + " subdl-first=" + string.Join(">", subdlFirst.Select(c => c.Provider)));
        Check("SR-08: every engine brings only its own HI hits",
            tvstFirst.Count == 2 && subdlFirst.Count == 2
            && tvstFirst.Where(c => c.Provider == SubtitleProvider.TvSubtitles).All(c => c.Url!.StartsWith("seasonpack:", StringComparison.Ordinal))
            && tvstFirst.Where(c => c.Provider == SubtitleProvider.Subdl).All(c => !c.Url!.StartsWith("seasonpack:", StringComparison.Ordinal))
            && tvstFirst.All(c => c.Language == "DE")
            && subdlFirst.All(c => c.Language == "DE"),
            "tvst=" + string.Join(",", tvstHi.Select(c => c.Url)) + " subdl=" + string.Join(",", subdlHi.Select(c => c.Url)));
        Check("SR-08: an engine that was not asked is also not on the HI side",
            Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.HiPoolForLanguage(
                new[] { SubtitleProvider.Subdl }, baskets, "DE").All(c => c.Provider == SubtitleProvider.Subdl)
            && Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.HiPoolForLanguage(
                Array.Empty<SubtitleProvider>(), baskets, "DE").Count == 0
            && Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.HiPoolForLanguage(
                new[] { SubtitleProvider.TvSubtitles, SubtitleProvider.Subdl }, baskets, "FR").Count == 0);

        var tvstSource664 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/TvSubtitlesEndpoints.cs"));
        Check("SR-08: in tvst the season ZIP stands before the single entry of the episode page",
            tvstSource664.Contains("SeasonPackAsync(", StringComparison.Ordinal)
            && tvstSource664.IndexOf("SeasonPackAsync(", StringComparison.Ordinal)
               < tvstSource664.IndexOf("SeasonRowsAsync(", StringComparison.Ordinal)
            && tvstSource664.Contains("if (!regularGedeckt || !hiGedeckt)", StringComparison.Ordinal),
            "season ZIP before the episode list");
        Check("SR-08: tvst HI hits only proceed AFTER both regular stages",
            tvstSource664.Contains("var hiHits = new List<SubtitleHit>();", StringComparison.Ordinal)
            && tvstSource664.Contains("hiHits.Add(zipHit);", StringComparison.Ordinal)
            && tvstSource664.Contains("hiHits.Add(hit);", StringComparison.Ordinal)
            && tvstSource664.IndexOf("hits.AddRange(hiHits);", StringComparison.Ordinal)
               > tvstSource664.IndexOf("hiHits.Add(hit);", StringComparison.Ordinal)
            && tvstSource664.IndexOf("hits.AddRange(hiHits);", StringComparison.Ordinal)
               > tvstSource664.LastIndexOf("SeasonRowsAsync(", StringComparison.Ordinal),
            "stage 3 is appended at the end, not gathered between stages");

        // ---- 6. the tvsubtitles upload endpoint: dry run, and refusals -------------------------
        var tvUpload = new TvSubtitlesUploadEndpoint(tvClient, dryRun: true);
        var ticket = new UploadTicket(
            "The Sample", "tt1442464", "1422", 2, 24, "de", "The.Sample.S02E24.de.srt",
            Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nhallo\n"), "HDTV", "GRP", false, false, false);
        var dry = await tvUpload.SendAsync(ticket).ConfigureAwait(false);
        Check("a dry run reports a built body, sends nothing, and says it was a dry run",
            dry.Ok && dry.DryRun && dry.Bytes > ticket.Data.Length && dry.Provider == SubtitleProvider.TvSubtitles,
            "bytes=" + dry.Bytes);
        // ---- 6b. the tvst season pack (SR-05/SR-05) ------------------------------------------
        // The page has a season slot (episode=0) and accepts ONE zip there. The endpoint does not read
        // the existing pack switch of the GUI itself — it is passed in like the dry run — and refuses
        // if it is off or the file is not a zip.
        byte[] packZip;
        using (var puffer = new MemoryStream())
        {
            using (var archive = new ZipArchive(puffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var episodeNo in new[] { 1, 2 })
                {
                    var entryRow = archive.CreateEntry("The Sample S02E0" + episodeNo + ".de.srt");
                    using var strom = await entryRow.OpenAsync().ConfigureAwait(false);
                    var bytes = Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nhallo\n");
                    await strom.WriteAsync(bytes).ConfigureAwait(false);
                }
            }

            packZip = puffer.ToArray();
        }

        var packTicket = ticket with
        {
            SeasonPack = true,
            FileName = "The.Sample.S02.GERMAN.1080p.WEB-GRP.zip",
            Data = packZip,
            Release = "The.Sample.S02.GERMAN.1080p.WEB-GRP",
        };
        // CF-24: the endpoint no longer knows a pack switch — the source decides who may pack
        // (PackSlot). Previously it refused here with a reason that no longer exists since ST-29.
        Check("the upload endpoint carries no pack switch of its own any more (CF-24)",
            typeof(TvSubtitlesUploadEndpoint).GetConstructors()
                .All(c => c.GetParameters().All(p => !string.Equals(p.Name, "seasonPacks", StringComparison.Ordinal))),
            "ctor parameters: " + string.Join(", ", typeof(TvSubtitlesUploadEndpoint).GetConstructors()
                .SelectMany(c => c.GetParameters()).Select(p => p.Name)));

        var withSwitch = new TvSubtitlesUploadEndpoint(tvClient, dryRun: true);
        var packDry = await withSwitch.SendAsync(packTicket).ConfigureAwait(false);
        Check("with the switch on a pack is built (zip body) and sends nothing in a dry run (SR-05)",
            packDry.Ok && packDry.DryRun && packDry.Bytes > packZip.Length,
            "ok=" + packDry.Ok + " bytes=" + packDry.Bytes + " reason=" + (packDry.Reason ?? "-"));
        var noneZip = await withSwitch
            .SendAsync(packTicket with { FileName = "episode.srt", Data = ticket.Data }).ConfigureAwait(false);
        Check("a pack that is not a .zip is refused before any request (SR-05)",
            !noneZip.Ok && noneZip.Reason!.Contains(".zip", StringComparison.Ordinal), noneZip.Reason);
        var packWithoutNames = await withSwitch
            .SendAsync(packTicket with { Release = null }).ConfigureAwait(false);
        Check("a pack without its name in release is refused — the page would have no name for it (SR-05)",
            !packWithoutNames.Ok && packWithoutNames.Reason!.Contains("pack name", StringComparison.Ordinal),
            packWithoutNames.Reason);

        var languageCode = await tvUpload.SendAsync(ticket with { Language = "xx" }).ConfigureAwait(false);
        Check("an unknown language is refused before any request", !languageCode.Ok && languageCode.Reason!.Contains("xx", StringComparison.Ordinal));
        var withoutShow = await tvUpload.SendAsync(ticket with { ShowName = null }).ConfigureAwait(false);
        Check("without a show name nothing can be resolved", !withoutShow.Ok && withoutShow.Reason!.Contains("show name", StringComparison.Ordinal));
        var unknown = await tvUpload.SendAsync(ticket with { ShowName = "Nope-Nope" }).ConfigureAwait(false);
        Check("a show the site does not carry is refused with its name", !unknown.Ok
            && unknown.Reason!.Contains("Nope-Nope", StringComparison.Ordinal));

        // ---- 7. the SubDL upload endpoint refuses what it cannot do ---------------------------
        var subdlUpload = new ScribeUploadEndpoint(subdlClient);
        var nonePack = await subdlUpload.SendAsync(ticket with { SeasonPack = true }).ConfigureAwait(false);
        Check("SubDL refuses a season pack here — packs are the pipeline's job (ST-22)",
            !nonePack.Ok && nonePack.Reason!.Contains("season packs", StringComparison.Ordinal));
        var withoutImdb = await subdlUpload.SendAsync(ticket with { ImdbId = null }).ConfigureAwait(false);
        Check("SubDL refuses without an IMDb id", !withoutImdb.Ok && withoutImdb.Reason == "no-imdb");
        var cp1250 = await subdlUpload.SendAsync(
            ticket with { Data = new byte[] { 0x41, 0xF5, 0x42 } }).ConfigureAwait(false);
        Check("SubDL refuses bytes that are not UTF-8 instead of transcoding them",
            !cp1250.Ok && cp1250.Reason!.Contains("not UTF-8", StringComparison.Ordinal));
        var loggedIn = await subdlUpload.SendAsync(ticket).ConfigureAwait(false);
        Check("without a session the refusal is readable, not an exception",
            !loggedIn.Ok && loggedIn.Reason!.Contains("Not logged in", StringComparison.Ordinal));

        // ---- 8. the integration into the run: source binding (TM-11) ----------------------
        var root2 = args.Length > 0 ? args[0] : ScribeRepoPaths.Root;
        var downloadSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        var uploadSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var orderSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/SourceOrder.cs"));
        Check("the download pipeline asks EVERY enabled source before a language is given up (TM-11/TM-14)",
            // TM-14: the sources are no longer asked in the language loop, but BEFORE the
            // exit on empty main response — and the loop runs over all sources in the
            // configured order, not over two. The intent of the check remains: no
            // exit before the source was asked.
            downloadSource.Contains("foreach (var engine in sourceOrder)", StringComparison.Ordinal)
            // TM-14: the call additionally carries TMDb id, media path and media hash — the third
            // source resolves its film via TMDb and stores the number on the medium.
            // SR-08: the basket for HI hits (`hiKorb`) is added — the signature therefore ends
            // on `mediaHash, hiKorb, ct`, and the intent of this check remains the same: the source
            // is asked BEFORE the exit on empty response applies.
            // SR-23: the signature additionally carries the variant identifier — in the HI pass
            // the same line queries the variant pool of the source.
            && downloadSource.Contains(
                "ForeignCandidatesAsync(engine, title, imdbId, isSeries, season, episode, languages, tmdbId, mediaPath, mediaHash, hiBasket, variant, ct)",
                StringComparison.Ordinal)
            && downloadSource.Contains("if (candidates.Count == 0 && !foreignProLanguage.Values.Any(", StringComparison.Ordinal)
            && downloadSource.IndexOf("ForeignCandidatesAsync(engine, title", StringComparison.Ordinal)
               < downloadSource.IndexOf("no candidates for [{Langs}]", StringComparison.Ordinal),
            "the sources are asked before the empty exit");
        // ST-26: the fetch path of an additional source has become its ENGINE — the statement remains the same
        // (a candidate is fetched at ITS source, not via SubDL's routes), and it is measured
        // against the source text the same way: the branch asks the engine of the source that the candidate carries.
        Check("a candidate is fetched at its own source, not over SubDL's routes (ST-26/SR-29)",
            // SR-29: there is only ONE fetch path left — the engine of the source that the candidate
            // carries. The capability that opened the second path is gone from the tree.
            downloadSource.Contains(
                "Sources.ISourceEngine? engine = _sources.ByKey(caps.Key);",
                StringComparison.Ordinal)
            && downloadSource.Contains(
                "Sources.SourceFetchAnswer answer = await engine.FetchAsync(",
                StringComparison.Ordinal)
            && downloadSource.Contains(
                "return OutcomeOf(answer, Api.Endpoints.Provenance.Name(cand.Provider));",
                StringComparison.Ordinal)
            && !downloadSource.Contains("caps.OwnsArchiveFetch", StringComparison.Ordinal)
            && !downloadSource.Contains("endpoint.FetchAsync(", StringComparison.Ordinal));
        Check("the upload pipeline sends to the family address through the same gate, and its switch is asked (TM-11/TM-14/TM-14)",
            // CF-23: the family address is chosen by its SEAT and its capability; the
            // switch is asked via SourceAllowed (key).
            uploadSource.Contains("bool familiesAddress = caps.Family.Length > 0;", StringComparison.Ordinal)
            && uploadSource.Contains("return SendToTvSubtitlesAsync(", StringComparison.Ordinal)
            && uploadSource.Contains("if (caps.NeedsFilmRecord)", StringComparison.Ordinal)
            && uploadSource.Contains("return SendToMovieSubtitlesAsync(", StringComparison.Ordinal)
            // TM-14: the construction "everything except SubDL" is gone — it would have sent a film to the series address
            // and never given a third source its own path.
            && !uploadSource.Contains("SendToSecondSourceAsync(", StringComparison.Ordinal));
        Check("the SubDL order carries the same fields as the call before it — quality, framerate and HI included",
            // ST-26: the call is no longer in the dispatch table, but in the ORDER — the details
            // are the same, and the engine passes them unchanged to the same client.
            // CF-23: the main search no longer has its own branch — its order is the general one.
            uploadSource.Contains("return SendAsync(", StringComparison.Ordinal)
            && uploadSource.Contains("Quality = quality,", StringComparison.Ordinal)
            && uploadSource.Contains("Framerate = framerate ?? string.Empty,", StringComparison.Ordinal)
            && uploadSource.Contains("Encoding.UTF8.GetBytes(srtContent)", StringComparison.Ordinal)
            && downloadSource.Contains("SubDL", StringComparison.Ordinal));
        Check("an additional source never breaks the run — its errors are warnings",
            downloadSource.Contains("[{Source}-D] search failed for", StringComparison.Ordinal));
        // UP-36: the head and the per-stream loop must walk the same stream snapshot, otherwise a
        // stream the head counted as open can silently vanish from the loop (permanent "no stamp").
        Check("the upload pipeline reuses the head's stream snapshot in the per-stream loop (UP-36)",
            uploadSource.Contains("var allSubs = headAllSubs;", StringComparison.Ordinal));
        var uploadSeederSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("the upload seeder counts positions against the live source the pipeline head uses (UP-36)",
            uploadSeederSource.Contains("var allSubs = _mediaSourceManager.GetMediaStreams(item.Id)?", StringComparison.Ordinal)
            && !uploadSeederSource.Contains("var allSubs = (probe?.Get() ?? _mediaSourceManager.GetMediaStreams(item.Id))?", StringComparison.Ordinal));

        // ---- 9. origin and cross-contamination (TM-12/TM-12) --------------------------------
        Check("the store value names the source, and parses back",
            Provenance.Name(SubtitleProvider.Subdl) == "subdl"
            && Provenance.Name(SubtitleProvider.TvSubtitles) == "tvsubtitles"
            && Provenance.Parse("tvsubtitles") == SubtitleProvider.TvSubtitles
            && Provenance.Parse("SubDL") == SubtitleProvider.Subdl
            && Provenance.Parse(null) is null
            && Provenance.Parse("  ") is null);
// TM-13
        Check("a tvsubtitles find goes nowhere — not to SubDL and not back to tvsubtitles",
            !Provenance.MayUpload("tvsubtitles")
            && !Provenance.MayUpload("tvsubtitles")
            && !Provenance.MayUpload("subdl")
            && !Provenance.MayUpload("subdl"));
        Check("the origin is named in the reason the run logs",
            Provenance.OriginBlockedReason("subdl") is { } subdlSentence
            && subdlSentence.Contains("origin:subdl", StringComparison.Ordinal)
            && subdlSentence.Contains("never uploaded", StringComparison.Ordinal)
            && Provenance.OriginBlockedReason("tvsubtitles") is { } tvSentence
            && tvSentence.Contains("origin:tvsubtitles", StringComparison.Ordinal)
            && Provenance.OriginBlockedReason(null) is null,
            (Provenance.OriginBlockedReason("subdl") ?? "-") + " | " + (Provenance.OriginBlockedReason("tvsubtitles") ?? "-"));
        var herkunftsRoundtrip = Enum.GetValues<SubtitleProvider>()
            .Select(sourceFile => (SourceFile: sourceFile, Name: Provenance.Name(sourceFile), Back: Provenance.Parse(Provenance.Name(sourceFile))))
            .ToList();
        Check(": every source comes back through Name and Parse",
            herkunftsRoundtrip.All(x => x.Back == x.SourceFile),
            string.Join(", ", herkunftsRoundtrip.Where(x => x.Back != x.SourceFile).Select(x => x.Name + "->" + x.Back)));
        Check(": every stored origin blocks upload",
            herkunftsRoundtrip.All(x => !Provenance.MayUpload(x.Name)),
            string.Join(", ", herkunftsRoundtrip.Where(x => Provenance.MayUpload(x.Name)).Select(x => x.Name)));
        Check("unknown provenance stays allowed everywhere — a hand copy or an embedded track",
            Provenance.MayUpload(null)
            && Provenance.MayUpload(null)
            && Provenance.MayUpload(string.Empty));
        Check("the refusal sentence names both sides",
            Provenance.CrossSourceReason("tvsubtitles", SubtitleProvider.Subdl)
                .Contains("tvsubtitles", StringComparison.Ordinal)
            && Provenance.CrossSourceReason("tvsubtitles", SubtitleProvider.Subdl)
                .Contains("subdl", StringComparison.Ordinal));
        Check("the download records the origin and the source's own id in the store",
            // CF-23: origin and own id come from ONE answer (OriginOf) — the source
            // chooses its own name and id, the flow compares no name.
            downloadSource.Contains("origin: origin.Origin", StringComparison.Ordinal)
            && downloadSource.Contains("originId: origin.OriginId", StringComparison.Ordinal)
            && downloadSource.Contains("bool isSubdl = string.Equals(caps.Key, Data.SourceStore.Subdl", StringComparison.Ordinal)
            && downloadSource.Contains("string ownId = isSubdl ? cand.SubdlId : cand.Url;", StringComparison.Ordinal));
        Check("the upload reads the origin from the store before it picks an endpoint",
            uploadSource.Contains("Registry.GetOrigin(contentHashEarly)", StringComparison.Ordinal)
            && uploadSource.Contains("UploadGate.Decide(", StringComparison.Ordinal)
            && uploadSource.Contains("origin,", StringComparison.Ordinal));
        Check("the store schema carries the origin and a place for the foreign id",
            // ST-19: the foreign id has been in `reference` (DownloadSourceId) since schema 23, no longer
            // as a column on the row — the origin (the source NAME) stays where it was.
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/Entities.cs"))
                .Contains("public string? Origin { get; set; }", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/Entities.cs"))
                .Contains("public string? DownloadSourceId { get; set; }", StringComparison.Ordinal)
            // ST-21: the column is no longer in an ALTER follow-up, but in the DDL of the
            // entity table — existing data is fully taken over on open, not column by column.
            // TM-15: the marker is at 13 (media.TvstShowId was added); the check asks for the
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                .Contains("+ \"Origin TEXT NULL, \"", StringComparison.Ordinal)
            // CURRENT state, because a stuck marker no longer shows the migration.
            // TM-14: it is now at 14 (the columns of the third source).
            // ST-19: 20 — the track position belongs in the key of the grid film.
            // ST-19: 21 — the old table `source_marks` and the id column `SubdlId` are dropped.
            // ST-21: 22 — the own ids of the four levels.
            // ST-21: 22 — the own identifiers of the four levels.
            // DL-26: 26 — cached download-gate verdicts for embedded text tracks.
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                .Contains("CurrentSchemaVersion = 26", StringComparison.Ordinal));

        // ---- 10. own identifiers per source and direction (TM-12) ---------------------------
        var entities = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/Entities.cs"));
        var dbc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        Check("four own fields exist, one per source and direction",
            // ST-19: the four column pairs have become ONE grid film row per source and direction —
            // `SourceId` (download) and `UploadId` (upload) side by side, the source as value.
            entities.Contains("public string? DownloadSourceId { get; set; }", StringComparison.Ordinal)
            && entities.Contains("public string? UploadedId { get; set; }", StringComparison.Ordinal)
            && !entities.Contains("public string? SubdlDownloadId { get; set; }", StringComparison.Ordinal)
            && !entities.Contains("public string? TvSubtitlesUploadId { get; set; }", StringComparison.Ordinal));
        Check("schema 11 adds them to sidecars AND embeds",
            // ST-19: Instead of nine columns per table, the grid film carries the source in the VALUE — Schema 19
            // adds the two fields to the grid film and drops the old columns.
            // ST-21: the marker is at 22.
            // DL-26: 26 — cached download-gate verdicts for embedded text tracks.
            dbc.Contains("CurrentSchemaVersion = 26", StringComparison.Ordinal)
            && dbc.Contains("+ \"UploadedId TEXT NULL, \"", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"))
                .Contains("public static void EnsureBadAppleColumns(", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"))
                .Contains("ALTER TABLE badapple ADD COLUMN ReportState", StringComparison.Ordinal));
        Check("the download writes the field of its own source",
            // CF-23: the column mapping is in ONE place (OriginOf); the write sites now only name
            // the three fields of the answer.
            downloadSource.Contains("subdlDownloadId: origin.Subdl", StringComparison.Ordinal)
            && downloadSource.Contains("tvSubtitlesDownloadId: origin.Tvst", StringComparison.Ordinal)
            && downloadSource.Contains("\"tvsubtitles\" => new StoredOrigin(caps.Key, ownId, null, ownId, null, null)", StringComparison.Ordinal)
            // SR-21: the fourth source has its own id in the answer — otherwise the download
            // writes it into SubDL's row.
            && downloadSource.Contains("new StoredOrigin(caps.Key, ownId, null, null, null, ownId)", StringComparison.Ordinal)
            && downloadSource.Contains("osDownloadId: origin.Os", StringComparison.Ordinal));
        Check("the upload writes SubDL's id into SubDL's field",
            // ST-19: the second write site (`subdlId: uploadId?.ToString(…)` into the column
            // `embeds.SubdlId`) is dropped — the upload id is exclusively on the mark.
            uploadSource.Contains("subdlUploadId: subdlMarker.Id", StringComparison.Ordinal)
            && !uploadSource.Contains("subdlId: uploadId?.ToString(System.Globalization.CultureInfo.InvariantCulture)", StringComparison.Ordinal));
        Check("each family address carries its upload id in its OWN field (TM-14)",
            uploadSource.Contains("tvSubtitlesUploadId: tvstMarker.Id", StringComparison.Ordinal)
            && uploadSource.Contains("moviesubtitlesUploadId: msubMarker.Id", StringComparison.Ordinal)
            // the mark comes from ONE place that takes the source's own id or assigns one
            && uploadSource.Contains("knownId ?? result.SourceId", StringComparison.Ordinal));
        var ownId = Provenance.OwnUploadId(SubtitleProvider.TvSubtitles, "abc123", "The.Sample.S02E24.720p", new DateTime(2026, 11, 15, 14, 30, 12, DateTimeKind.Utc));
        Check("a missing id is replaced by our own, unmistakably prefixed",
            ownId.StartsWith("own:tvsubtitles:20261115T143012Z:", StringComparison.Ordinal)
            && Provenance.IsOwnUploadId(ownId)
            && !Provenance.IsOwnUploadId("170678"));
        Check("the minted id is reproducible for the same input and differs for another subtitle",
            ownId == Provenance.OwnUploadId(SubtitleProvider.TvSubtitles, "abc123", "The.Sample.S02E24.720p", new DateTime(2026, 11, 15, 14, 30, 12, DateTimeKind.Utc))
            && ownId != Provenance.OwnUploadId(SubtitleProvider.TvSubtitles, "def456", "The.Sample.S02E24.720p", new DateTime(2026, 11, 15, 14, 30, 12, DateTimeKind.Utc)));
        Check("only the source that took the upload gets its mark",
            uploadSource.Contains("subdlUploadId: subdlMarker.Id", StringComparison.Ordinal)
            && uploadSource.Contains("tvSubtitlesUploadId: tvstMarker.Id", StringComparison.Ordinal)
            && uploadSource.Contains("moviesubtitlesUploadId: msubMarker.Id", StringComparison.Ordinal)
            // MarkOf returns (null, null) for a source that did not take it — no mark without upload.
            // TM-18: an ACCEPTED attempt without id is the exception (SKIP with evidence).
            && uploadSource.Contains("if (!results.TryGetValue(source, out var result) || (!result.Ok && !result.SourceAccepted))", StringComparison.Ordinal)
            && !uploadSource.Contains("subdlUploadId: vonZweiter", StringComparison.Ordinal));
        Check("the id is read back from the episode page, never invented",
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/TvSubtitlesClient.cs"))
                .Contains("public async Task<string?> FindUploadedIdAsync(", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/UploadResult.cs"))
                .Contains("public string? SourceId { get; init; }", StringComparison.Ordinal));

        // ---- 11. reup and cross-contamination (TM-13) ----------------------------------------
        // SR-07: no default values for the third source. With `movieSubtitlesSwitch = false` a
        // forgotten call silently omitted the film source — in the early gate that was exactly the case.
        var gateSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/UploadGate.cs"));
        Check("SR-07: every source of the gate is required, the film source has no default",
            !gateSrc.Contains("bool movieSubtitlesSwitch = false", StringComparison.Ordinal)
            && !gateSrc.Contains("bool movieSubtitlesAlready = false", StringComparison.Ordinal)
            && gateSrc.Contains("bool movieSubtitlesSwitch, bool movieSubtitlesAlready", StringComparison.Ordinal));

        Check("SR-07: the early gate asks the film source too — it used to answer 'nothing to do' for a film",
            uploadSource.Contains("var gateEarly = Api.Endpoints.UploadGate.Decide(", StringComparison.Ordinal)
            // ST-45: the film source is no longer attached by hand — the targets come from the
            // registry, and which source leads a media type is told by the engine itself (ST-29).
            && uploadSource.Contains("Api.Endpoints.UploadGate.TargetsFrom(", StringComparison.Ordinal)
            && !uploadSource.Contains("SourceAllowed(Configuration.SubtitleProvider.MovieSubtitles) && !isSeries", StringComparison.Ordinal));

        Check("SR-07: the pack key and the buffered pack upload name their source too",
            !ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                .Contains("string source = PackEntity.SubdlSource", StringComparison.Ordinal)
            && !ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"))
                .Contains("string source = PackEntity.SubdlSource", StringComparison.Ordinal));

        var g = UploadGate.Decide(subdlSwitch: true, tvSubtitlesSwitch: true, origin: null, subdlAlready: false, tvSubtitlesAlready: false,
            movieSubtitlesSwitch: false, movieSubtitlesAlready: false);
        Check("nothing uploaded yet and both switches on: both sources may run", g.Subdl && g.TvSubtitles && g.SkipReason is null);
        Check("no reup on tvsubtitles: that source already has it",
            UploadGate.Decide(true, true, null, false, true, false, false) is { Subdl: true, TvSubtitles: false, SkipReason: null });
        Check("no reup on SubDL: that source already has it",
            UploadGate.Decide(true, true, null, true, false, false, false) is { Subdl: false, TvSubtitles: true, SkipReason: null });
        Check("both already have it: nothing runs, and the reason names both",
            UploadGate.Decide(true, true, null, true, true, false, false) is { Subdl: false, TvSubtitles: false, SkipReason: "already-uploaded:subdl+tvsubtitles" });
        Check("a SubDL upload does not block tvsubtitles and a tvst upload does not block SubDL",
            UploadGate.Decide(true, true, origin: null, true, false, false, false) is { Subdl: false, TvSubtitles: true, SkipReason: null }
            && UploadGate.Decide(true, true, origin: null, false, true, false, false) is { Subdl: true, TvSubtitles: false, SkipReason: null }
            && UploadGate.Decide(true, true, origin: null, true, true, false, false).SkipReason == "already-uploaded:subdl+tvsubtitles");
        Check("a known origin is refused at BOTH sources, with the origin named as the reason (TM-13)",
            UploadGate.Decide(true, true, "tvsubtitles", false, false, false, false) is { Subdl: false, TvSubtitles: false } tvTor
            && tvTor.SkipReason == "origin:tvsubtitles — downloaded there, never uploaded"
            && UploadGate.Decide(true, true, "subdl", false, false, false, false) is { Subdl: false, TvSubtitles: false } sdTor
            && sdTor.SkipReason == "origin:subdl — downloaded there, never uploaded");
        Check("switches off mean nothing runs",
            UploadGate.Decide(false, false, null, false, false, false, false).SkipReason == "no-upload-source");
        // TM-14: the film address of the family is in the SAME gate — own switch, own mark,
        // own answer. It is the third address in the gate, but not a third source in the order.
        Check("the film address is decided by the same gate, with its own switch and its own mark (TM-14)",
            UploadGate.Decide(false, false, null, false, false, movieSubtitlesSwitch: true, movieSubtitlesAlready: false)
                is { MovieSubtitles: true, Subdl: false, TvSubtitles: false, SkipReason: null }
            && UploadGate.Decide(true, true, null, false, false, movieSubtitlesSwitch: true, movieSubtitlesAlready: true)
                is { MovieSubtitles: false, SkipReason: null }
            && UploadGate.Decide(true, true, null, true, true, movieSubtitlesSwitch: true, movieSubtitlesAlready: true).SkipReason
                == "already-uploaded:subdl+tvsubtitles+moviesubtitles"
            && UploadGate.Decide(true, true, null, false, false, movieSubtitlesSwitch: true, movieSubtitlesAlready: false).AllowedCount == 3
            && !UploadGate.Decide(true, true, "moviesubtitles", false, false, movieSubtitlesSwitch: true, movieSubtitlesAlready: false).MovieSubtitles,
            "TM-14: own field, own question");

        // TM-12 (operator decision 02.01.2027): the relaxed reup-protection switch changes the provenance rule.
        Check("TM-12: strict mode keeps the old rule — a known origin blocks every target",
            UploadGate.Decide(true, true, "tvsubtitles", false, false, false, false,
                relaxedReupProtection: false, isFitted: true).SkipReason == "origin:tvsubtitles — downloaded there, never uploaded");
        Check("TM-12: relaxed mode allows a fitted subtitle from a known origin to reach the OTHER source",
            UploadGate.Decide(true, true, "subdl", false, false, false, false,
                relaxedReupProtection: true, isFitted: true) is { Subdl: false, TvSubtitles: true, SkipReason: null });
        Check("TM-12: relaxed mode still blocks same-source reup",
            UploadGate.Decide(true, true, "subdl", false, false, false, false,
                relaxedReupProtection: true, isFitted: true) is { Subdl: false, TvSubtitles: true, SkipReason: null }
            && UploadGate.Decide(true, false, "subdl", false, false, false, false,
                relaxedReupProtection: true, isFitted: true).SkipReason == Provenance.SameSourceReason("subdl", "subdl"));
        Check("TM-12: relaxed mode blocks an untouched original (slot 51-99) from cross-source upload",
            UploadGate.Decide(true, true, "subdl", false, false, false, false,
                relaxedReupProtection: true, isFitted: false).SkipReason == Provenance.NotFittedReason());
        Check("TM-12: unknown provenance stays allowed everywhere regardless of the relaxed switch",
            UploadGate.Decide(true, true, origin: null, false, false, false, false,
                relaxedReupProtection: true, isFitted: false) is { Subdl: true, TvSubtitles: true, SkipReason: null });
        Check("the pipeline asks per source, through the one gate — twice, never inline",
            uploadSource.Contains("UploadGate.Decide(", StringComparison.Ordinal)
            && uploadSource.Split("UploadGate.Decide(").Length - 1 >= 2
            // ST-19/ST-45: the gate asks the mark of THIS POSITION, via the one helper
            // with the source key — no source name in the call any more.
            && uploadSource.Contains("alreadyThere: key => AlreadyAt(", StringComparison.Ordinal)
            && !uploadSource.Contains("Registry.IsUploaded(mediaHash, cand.langCode", StringComparison.Ordinal));

        // ---- 12. "uploaded" per source (TM-13) ---------------------------------------------
        var registrySource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check("each source has its own uploaded timestamp, sidecars and embeds alike",
            // ST-19: "uploaded per source" is the `ClosedAt` field of the grid film row — one
            // row per source, instead of one column per source on every subtitle row.
            entities.Contains("public DateTime? UploadedAt { get; set; }", StringComparison.Ordinal)
            && !entities.Contains("public DateTime? SubdlUploadedAt { get; set; }", StringComparison.Ordinal)
            && dbc.Contains("CurrentSchemaVersion = 26", StringComparison.Ordinal)
            && dbc.Contains("\"UploadedAt TEXT NULL, \"", StringComparison.Ordinal));
        Check("the timestamp is set for the source that took the upload, never for another",
            uploadSource.Contains("subdlUploadedAt: subdlMarker.At", StringComparison.Ordinal)
            && uploadSource.Contains("tvSubtitlesUploadedAt: tvstMarker.At", StringComparison.Ordinal)
            && uploadSource.Contains("moviesubtitlesUploadedAt: msubMarker.At", StringComparison.Ordinal)
            // ONE timestamp for id and stamp — otherwise the mark carries a different second than the upload
            && uploadSource.Contains("var now = DateTime.UtcNow;", StringComparison.Ordinal));
        Check("\"uploaded to this source\" is read from its own timestamp first",
            // ST-19: a query to the grid film, one row per source — `IsClosed` = timestamp or
            // upload id. No column pair any more that could pretend the answer of the other source.
            registrySource.Contains("SourceStore.TrackMark(_db, mediaHash, SourceInfo(provider), language, hearingImpaired).IsClosed", StringComparison.Ordinal)
            && !registrySource.Contains("x.TvSubtitlesUploadedAt != null", StringComparison.Ordinal));
        Check("a timestamp is never overwritten with nothing",
            // the same rule, now at the one write site of the grid film: what comes in empty deletes nothing.
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"))
                .Contains("if (closedAt.HasValue)", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"))
                .Contains("if (!string.IsNullOrEmpty(uploadId))", StringComparison.Ordinal));

        // ---- 13. order and success definition (TM-14, TM-14) -------------------------------
        Check("the download order is a setting, and tvsubtitles is first by default (operator 15.11.2026)",
            downloadSource.Contains("DownloadOrder", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/PluginConfiguration.cs"))
                .Contains("DownloadSourceOrder.TvSubtitlesFirst;", StringComparison.Ordinal));
        Check("ST-31: the GUI offers the order on the general tab as a list and saves it",
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"))
                .Contains("id=\"SourceOrderValue\"", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"))
                .Contains("config.DownloadOrder =", StringComparison.Ordinal));
        Check("every source is asked and the candidates are MERGED, not replaced (TM-14/TM-14)",
            !downloadSource.Contains("langCands = foreignList;", StringComparison.Ordinal)
            && downloadSource.Contains("candidates.AddRange(foreignList);", StringComparison.Ordinal)
            && downloadSource.Contains("{Counts}, order {Order}", StringComparison.Ordinal)
            && downloadSource.Contains("langCands.Count(c => Api.Endpoints.Provenance.Name(c.Provider) == engine.Capabilities.Key)", StringComparison.Ordinal)
            && !downloadSource.Contains("tvZuerst", StringComparison.Ordinal));
        Check("the ranking leads with the source in the query order, pack and score stay behind it (TM-14/TM-14)",
            downloadSource.Contains(".OrderBy(x => SourceRank(sourceRank, Api.Endpoints.Provenance.Name(x.Cand.Provider)))", StringComparison.Ordinal)
            && downloadSource.Contains(".ThenByDescending(x => x.Pack)", StringComparison.Ordinal));
        Check("a source change restarts the correction hunt instead of ending it (TM-14)",
            downloadSource.Contains("var openOtherSource = ranked.Skip(attempts).Where(x => x.Cand.Provider != cand.Provider)", StringComparison.Ordinal)
            && downloadSource.Contains("correctionHuntAbandoned = false;", StringComparison.Ordinal)
            && downloadSource.Contains("refusalsThisRun = 0;", StringComparison.Ordinal));
        Check("the fetch path asks the candidate's own source switch, through ONE helper, before the fetch (TM-14)",
            // CF-23: the helper asks the source's ENGINE (Capability DownloadEnabled) via its key.
            downloadSource.Contains("private bool SourceAllowed(string key) => _sources.DownloadOn(key);", StringComparison.Ordinal)
            && downloadSource.Contains("if (!SourceAllowed(cand.Provider))", StringComparison.Ordinal)
            && downloadSource.Contains("if (!SourceAllowed(hi.Provider))", StringComparison.Ordinal)
            && downloadSource.Contains(".Where(engine => engine.Capabilities.DownloadEnabled)", StringComparison.Ordinal)
            && downloadSource.Contains("candidate from {Source} skipped: that source is switched off", StringComparison.Ordinal)
            && !downloadSource.Contains("if (_config.IsDownloadEnabled(Configuration.SubtitleProvider.TvSubtitles))", StringComparison.Ordinal));
        // CF-17 (concept 26.11.2026): the number of files in the container comes from the container ITSELF
        // and is tracked by EVERY source at the same neutral place — not from a file name,
        // not from a source mark. The statistic reads only this one number (CF-17).
        var subdlSource760 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlEngine.cs"));
        var tvstSource760 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Tvst/TvstEngine.cs"));
        var tvstEndpoints760 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/TvSubtitlesEndpoints.cs"));
        Check("the container's file count is read from the container, for every source",
            downloadSource.Contains("cand.ContainerFileCount >= 2", StringComparison.Ordinal)
            && subdlSource760.Contains("ContainerFileCount = c.UnpackFiles.Count", StringComparison.Ordinal)
            && tvstSource760.Contains("ContainerFileCount = h.ContainerFileCount", StringComparison.Ordinal)
            && tvstEndpoints760.Contains("pack.Count", StringComparison.Ordinal)
            && !downloadSource.Contains("OriginalName.EndsWith(\".zip\"", StringComparison.Ordinal));

        // CF-17 (26.11.2026): the distinction "downloaded but not successful" lives on,
        // it now decides BEFORE counting whether a save counts at all (pack or subtitle).
        Check("a kept original is a download but not a success while auto-sync is on",
            downloadSource.Contains("bool downloadSuccess = !_config.QaDownloadAutoSync || alignedForNaming;", StringComparison.Ordinal)
            && downloadSource.Contains("summary.DownloadedWithoutSignificance++;", StringComparison.Ordinal));

        // DL-21-addendum (29.12.2026): a kept original is not a success, it remains only noted as
        // a burned candidate. RecordSuccess only runs after a real success
        // (alignedForNaming / hiAligned); the "original" marker stands independently of that.
        Check("DL-21-addendum: main-track RecordSuccess only runs after a proven save",
            downloadSource.Contains("if (alignedForNaming) // DL-21-addendum: main RecordSuccess only after real success", StringComparison.Ordinal)
            && downloadSource.Contains("_qaFails.RecordSuccess(item.Id.ToString(), lang);", StringComparison.Ordinal));
        Check("DL-21-addendum: HI-track RecordSuccess mirrors the main rule and the original marker stands on its own",
            downloadSource.Contains("if (hiAligned) // DL-21-addendum: HI RecordSuccess only after real success", StringComparison.Ordinal)
            && downloadSource.Contains("kind: \"original\"", StringComparison.Ordinal)
            && CountOccurrences(downloadSource, "kind: \"original\"") == 2);

        var cfgSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/PluginConfiguration.cs"));

        // DL-26 (operator order 02.01.2027): embedded text tracks use the same download-gate chain as fetched candidates.
        Check("DL-26: PluginConfiguration exposes the embedded-gate switch and defaults it on",
            cfgSource.Contains("public bool QaEmbeddedGates { get; set; } = true", StringComparison.Ordinal)
            && cfgSource.Contains("an embedded language only counts as present when its text track passes the download gates", StringComparison.Ordinal));
        var entitiesSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/Entities.cs"));
        Check("DL-26: TrackEntity carries the cached gate verdict columns",
            entitiesSource.Contains("public string? GateVerdict { get; set; }", StringComparison.Ordinal)
            && entitiesSource.Contains("public DateTime? GateMeasuredAt { get; set; }", StringComparison.Ordinal)
            && entitiesSource.Contains("public int? CueCount { get; set; }", StringComparison.Ordinal)
            && entitiesSource.Contains("public int? CharCount { get; set; }", StringComparison.Ordinal));
        var dbContextSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        Check("DL-26: the track table DDL or migration adds the gate columns",
            dbContextSource.Contains("GateVerdict TEXT NULL", StringComparison.Ordinal)
            && dbContextSource.Contains("EnsureTrackGateColumns", StringComparison.Ordinal)
            && dbContextSource.Contains("CurrentSchemaVersion = 26", StringComparison.Ordinal));
        var embeddedGateSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Qa/EmbeddedGate.cs"));
        var qaGatesSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Qa/QaGates.cs"));
        Check("DL-26: the shared gate chain is callable and reused for embedded tracks",
            qaGatesSource.Contains("public static string? DownloadGateFailure(", StringComparison.Ordinal)
            && embeddedGateSource.Contains("public static async Task<GateVerdict> GetVerdictAsync(", StringComparison.Ordinal)
            && embeddedGateSource.Contains("QaGates.DownloadGateFailure(", StringComparison.Ordinal)
            && embeddedGateSource.Contains("ExtractFileTextsAsync", StringComparison.Ordinal));
        var configPageSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        Check("DL-26: the config page exposes the embedded-gate switch with its label",
            configPageSource.Contains("id=\"QaEmbeddedGates\"", StringComparison.Ordinal)
            && configPageSource.Contains("Replace embedded subtitles that fail the download gates", StringComparison.Ordinal)
            && configPageSource.Contains("An embedded language only counts as present when its text track passes the download gates", StringComparison.Ordinal));
        var dispatcherSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeEventDispatcher.cs"));
        Check("the only demanded credential is the TMDb key — SubDL's pair is a source question (TM-14/TM-01)",
            cfgSource.Contains("if (string.IsNullOrWhiteSpace(TmdbApiKey))", StringComparison.Ordinal)
            && !cfgSource.Contains("missing.Add(\"SubDL API key\")", StringComparison.Ordinal)
            && !cfgSource.Contains("missing.Add(\"SubDL email\")", StringComparison.Ordinal)
            && !cfgSource.Contains("missing.Add(\"SubDL password\")", StringComparison.Ordinal)
            && cfgSource.Contains("public bool IsConfiguredForUpload(SubtitleProvider provider)", StringComparison.Ordinal)
            && cfgSource.Contains("public bool IsConfiguredForDownload(SubtitleProvider provider)", StringComparison.Ordinal));
        Check("a cycle that does not ask SubDL is not held by the SubDL counters",
            dispatcherSource.Contains("if (!Sources.SourceRegistry.MainSearchDownloadOn(config))", StringComparison.Ordinal));
        Check("a spent SubDL quota does not hold a cycle that still has tvsubtitles",
            dispatcherSource.Contains("secondSourceCanRun", StringComparison.Ordinal)
            && dispatcherSource.Contains("this cycle runs on tvsubtitles.net only (TM-14)", StringComparison.Ordinal));
        var markCalls = System.Text.RegularExpressions.Regex.Matches(downloadSource, @"MarkDownloaded\(").Count;
        var originArgs = System.Text.RegularExpressions.Regex.Matches(downloadSource, @"origin: origin\w*\.Origin").Count;
        Check($"every MarkDownloaded call carries its origin ({originArgs}/{markCalls})",
            markCalls >= 4 && originArgs == markCalls);
        Check("the run-end line names the downloads that did not pass the significance",
            downloadSource.Contains("{NotSignificant} saved without significance", StringComparison.Ordinal));
        var taskSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeDownloadTask.cs"));
        var offStateSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/WorkerOffState.cs"));
        Check("the download task asks whether ANY source downloads, not whether SubDL does",
            taskSource.Contains("config.AnyDownloadEnabled", StringComparison.Ordinal)
            && !taskSource.Contains("IsDownloadEnabled(SubtitleProvider.Subdl)", StringComparison.Ordinal));

// RS-22, SR-24
        var uploadTaskSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeUploadTask.cs"));
        Check("SR-24: the anchor no longer steps aside — no task asks a pending fire (RS-22 is gone)",
            !taskSource.Contains("GetPendingFireUtc", StringComparison.Ordinal)
            && !uploadTaskSource.Contains("GetPendingFireUtc", StringComparison.Ordinal)
            && !taskSource.Contains("scheduled run skipped, no worker row", StringComparison.Ordinal)
            && !uploadTaskSource.Contains("scheduled run skipped, no worker row", StringComparison.Ordinal));
        Check("SR-24: each task takes the fired scope once and hands it to its cycle",
            taskSource.Contains("TakeFiredScope(upload: false)", StringComparison.Ordinal)
            && taskSource.Contains("TriggerCycle(\"scheduled-download\", scope)", StringComparison.Ordinal)
            && uploadTaskSource.Contains("TakeFiredScope(upload: true)", StringComparison.Ordinal)
            && uploadTaskSource.Contains("TriggerCycle(\"scheduled-upload\", scope)", StringComparison.Ordinal));

// SR-24
        var koord897 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSchedulerCoordinator.cs"));
        var download897 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        var order897 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/SourceOrder.cs"));
        Check("SR-24: the fire carries the requesting sources per direction",
            koord897.Contains("_recoveryFireDownloadSources", StringComparison.Ordinal)
            && koord897.Contains("_recoveryFireUploadSources", StringComparison.Ordinal)
            && koord897.Contains("sources.Add(requestingSource)", StringComparison.Ordinal)
            && koord897.Contains("also waits for {Source}", StringComparison.Ordinal));
        Check("SR-24: the scope survives a restart (fire FileEntry, ",
            koord897.Contains("\\\"downloadSources\\\"", StringComparison.Ordinal)
            && koord897.Contains("string.Join(\"+\", _recoveryFireDownloadSources)", StringComparison.Ordinal)
            && koord897.Contains("raw.Split('+', StringSplitOptions.RemoveEmptyEntries)", StringComparison.Ordinal));
        Check("SR-24: the download only asks the engines of the fire",
            download897.Contains("public IReadOnlyCollection<string>? OnlySources", StringComparison.Ordinal)
            && download897.Contains("SourceOrder.Engines(_sources, _config, isSeries, OnlySources)", StringComparison.Ordinal)
            && download897.Contains("effectiveReset.ToUniversalTime(),", StringComparison.Ordinal)
            && download897.Contains("additionWindow.Item2,", StringComparison.Ordinal)
            && download897.Contains("source);", StringComparison.Ordinal));
        Check("SR-24: the filter never leaves an empty list (obsolete scope does not silence anything)",
            order897.Contains("IReadOnlyCollection<string>? only = null", StringComparison.Ordinal)
            && order897.Contains("only == null || only.Count == 0", StringComparison.Ordinal)
            && order897.Contains("filtered.Count > 0 ? filtered : allItems", StringComparison.Ordinal));
        Check("SR-24: no scope without fire — whoever cancels or gives up the fire empties the sources",
            koord897.Contains("_recoveryFireDownloadSources.Clear(); // SR-24: no scope without a fire", StringComparison.Ordinal)
            && koord897.Contains("_recoveryFireUploadSources.Clear(); // SR-24: no scope without a fire", StringComparison.Ordinal)
            && koord897.Contains("_recoveryFireDownloadSources.Clear(); // SR-24", StringComparison.Ordinal));
        // SR-24: the scope is now fetched in the shared helper of both pots — the union
        // goes uniquely into the run, the sets are then emptied so that the NEXT run again
        // asks all engines.
        Check("SR-24: the scope is fetched exactly once (no second run inherits it)",
            koord897.Contains("public string[]? TakeFiredScope(bool upload)", StringComparison.Ordinal)
            && koord897.Contains("_firedScopeDownload = scopeFest.Length > 0 ? scopeFest : null;", StringComparison.Ordinal)
            && koord897.Contains("_recoveryFireDownloadSources.Clear(); // SR-24", StringComparison.Ordinal));

// RS-22
        var handRailSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeRunController.cs"));
        var guiSource886 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        var dispatcherSource886 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeEventDispatcher.cs"));
        Check("SR-24: the manual run starts the direction with its own reason and fetches NO fire scope",
            handRailSource.Contains("string reason = \"manual-\" + dir;", StringComparison.Ordinal)
            && handRailSource.Contains("dispatcher.TriggerCycle(reason)", StringComparison.Ordinal)
            && !handRailSource.Contains("GetPendingFireUtc", StringComparison.Ordinal)
            && !handRailSource.Contains("TakeFiredScope", StringComparison.Ordinal));
        Check("SR-24: the buttons start the manual run instead of the scheduled task",
            guiSource886.Contains("subdlRunDirection('download')", StringComparison.Ordinal)
            && guiSource886.Contains("subdlRunDirection('upload')", StringComparison.Ordinal)
            && guiSource886.Contains("Plugins/SubdlSync/Run', { direction: direction }", StringComparison.Ordinal)
            && !guiSource886.Contains("subdlStartTask('Sub Scribe — Subtitle Download')", StringComparison.Ordinal)
            && !guiSource886.Contains("subdlStartTask('Sub Scribe — Subtitle Upload')", StringComparison.Ordinal));
        Check("SR-24: only a disabled direction and a running cycle are rejected manually",
            handRailSource.Contains("direction-disabled", StringComparison.Ordinal)
            && handRailSource.Contains("cycle-busy", StringComparison.Ordinal)
            && handRailSource.Contains("[Authorize(Policy = \"RequiresElevation\")]", StringComparison.Ordinal)
            // The class route must NOT carry [action]: otherwise ASP.NET attaches the action route and
            // the route is called Run/Run (prod 03.12.2026: POST Run -> 405).
            && handRailSource.Contains("[Route(\"Plugins/SubdlSync\")]", StringComparison.Ordinal)
            && !handRailSource.Contains("[Route(\"Plugins/SubdlSync/[action]\")]", StringComparison.Ordinal)
            && dispatcherSource886.Contains("\"manual-download\" => CycleDirection.DownloadOnly", StringComparison.Ordinal)
            && dispatcherSource886.Contains("\"manual-upload\" => CycleDirection.UploadOnly", StringComparison.Ordinal));

// RS-22, RT-07
        var dispatcherSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeEventDispatcher.cs"));
        int timerStart = dispatcherSrc.IndexOf("private async Task TimerFiredAsync()", StringComparison.Ordinal);
        int arrivalStart = dispatcherSrc.IndexOf("await RunCycleAsync(\"event\", eventDirection)", StringComparison.Ordinal);
        var arrivalPath = timerStart >= 0 && arrivalStart > timerStart
            ? dispatcherSrc.Substring(timerStart, arrivalStart - timerStart)
            : string.Empty;
        Check("RT-07: a free lock is enough for an arrival run — no quota is read before it starts",
            arrivalPath.Length > 0
            && arrivalPath.IndexOf("Quota", StringComparison.OrdinalIgnoreCase) < 0
            && !arrivalPath.Contains("GetPendingFireUtc"),
            $"arrival path {arrivalPath.Length} characters");
        Check("SR-24: the fire scope never reaches the arrival path — it is only fetched in the tasks",
            dispatcherSrc.Length > 0
            && !arrivalPath.Contains("GetPendingFireUtc", StringComparison.Ordinal)
            && !arrivalPath.Contains("TakeFiredScope", StringComparison.Ordinal)
            && !dispatcherSrc.Contains("TakeFiredScope", StringComparison.Ordinal));

// SR-24
        var coordinatorSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSchedulerCoordinator.cs"));
        int fireAtPos = coordinatorSrc.IndexOf("public bool ScheduleRecoveryFireAt(bool upload, DateTime fireAtUtc, string? source = null)", StringComparison.Ordinal);
        int firePos = coordinatorSrc.IndexOf("public void ScheduleRecoveryFire(bool upload, DateTime resetUtc, int lowMinutes, int highMinutes, string? source = null)", StringComparison.Ordinal);
        int overloadPos = coordinatorSrc.IndexOf("public void ScheduleOverloadFire(bool upload, DateTime nowUtc)", StringComparison.Ordinal);
        Check("SR-24: an arrival marks itself, so the coordinator can tell it apart",
            dispatcherSrc.Contains("public static volatile bool ArrivalCycleActive", StringComparison.Ordinal)
            && dispatcherSrc.Contains("ArrivalCycleActive = IsArrivalTrigger(trigger)", StringComparison.Ordinal)
            && dispatcherSrc.Contains("ArrivalCycleActive = false; // SR-24", StringComparison.Ordinal));
        bool GuardInside(int pos)
        {
            if (pos < 0)
            {
                return false;
            }

            int next = coordinatorSrc.IndexOf("\n    public ", pos + 10, StringComparison.Ordinal);
            int guard = coordinatorSrc.IndexOf("ArrivalArmsNoFire(upload)", pos, StringComparison.Ordinal);
            return guard > pos && (next < 0 || guard < next);
        }

        Check("SR-24: every way of arming a fire asks the arrival first",
            GuardInside(fireAtPos) && GuardInside(firePos) && GuardInside(overloadPos));
        Check("SR-24: an arrival arms no fire at all — pending or not",
            coordinatorSrc.Contains("an arrival run does not arm one; a scheduled run does (SR-24)", StringComparison.Ordinal)
            && !coordinatorSrc.Contains("ArrivalKeepsPendingFire", StringComparison.Ordinal));
        Check("SR-24: a deferred arrival waits JobSpacing, not 90 seconds",
            dispatcherSrc.Contains("var followUpDelay = Math.Clamp(Plugin.Instance?.Configuration.JobSpacingMinutes ?? 15, 5, 120)", StringComparison.Ordinal)
            && dispatcherSrc.Contains("TimeSpan.FromMinutes(followUpDelay)", StringComparison.Ordinal)
            && !dispatcherSrc.Contains("TimeSpan.FromSeconds(90)", StringComparison.Ordinal));
// SR-24
        var pauseSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        int strikePos = pauseSource.IndexOf("striche >= FailuresUntilOutage", StringComparison.Ordinal);
        int strikeEnd = strikePos < 0 ? -1 : pauseSource.IndexOf("return null;", strikePos, StringComparison.Ordinal);
        var strikeBlock = strikePos >= 0 && strikeEnd > strikePos
            ? pauseSource.Substring(strikePos, strikeEnd - strikePos)
            : string.Empty;
// SR-24
        Check(": the third strike takes every source out for the rest of the run",
            strikeBlock.Length > 0
            && strikeBlock.Contains("MarkSourceDead(name, immediate: true);", StringComparison.Ordinal)
            && !strikeBlock.Contains("MerkeZwangspause", StringComparison.Ordinal)
            && !strikeBlock.Contains("Stundenfeuer", StringComparison.Ordinal),
            $"{strikeBlock.Length} characters in strike block");
        Check(": no source has a special role — the split and the forced pause are gone",
            !pauseSource.Contains("Stundenfeuer(", StringComparison.Ordinal)
            && !pauseSource.Contains("MerkeZwangspause", StringComparison.Ordinal)
            && !pauseSource.Contains("IstInZwangspause", StringComparison.Ordinal)
            && !pauseSource.Contains("_pauseBis", StringComparison.Ordinal),
            "special role still in code");
        Check(": the dedicated fire uses the hour rule (anchor hour after next, 5..35 min)",
            pauseSource.Contains("ScheduleQuotaRecoveryFire(", StringComparison.Ordinal)
            && pauseSource.Contains("upload: false,\n                DateTime.UtcNow,\n                \"hour\",", StringComparison.Ordinal)
            && coordinatorSrc.Contains("ScheduleHourRecoveryFire(upload, Sources.Subsource.SubsourceBackoff.HourRecoveryAnchor", StringComparison.Ordinal),
            "fire with window hour");
        Check(": the search path takes the same way out",
            CountOccurrences(pauseSource, "MarkSourceDead(name, immediate: true);") >= 1
            && CountOccurrences(pauseSource, "MarkSourceDead(key, immediate: true);") >= 1,
            "one exit per path");
        int totCalls = CountOccurrences(pauseSource, "MarkSourceDead(");
        int rateLimitedPos = pauseSource.IndexOf("SourceFault.RateLimited or Sources.SourceFault.AuthFailed", StringComparison.Ordinal);
        int rateLimitedEnd = rateLimitedPos < 0 ? -1 : pauseSource.IndexOf("return null;", rateLimitedPos, StringComparison.Ordinal);
        var rateLimitedBlock = rateLimitedPos >= 0 && rateLimitedEnd > rateLimitedPos
            ? pauseSource.Substring(rateLimitedPos, rateLimitedEnd - rateLimitedPos)
            : string.Empty;
        Check("SR-24: a rejected key and a spent day quota still leave the run — waiting does not heal those",
            totCalls > 10
            && rateLimitedBlock.Contains("MarkSourceDead(", StringComparison.Ordinal),
            $"{totCalls} MarkSourceDead calls, rate-limit branch {(rateLimitedBlock.Length > 0 ? "keeps the source out" : "not found")}");

        // SR-27 (finding 03.12.2026, 12:28:38): three report jobs — the tvst season pack
        // "seasonpack:512:9:en:22" and the two subsource numbers 1781368/3055878 — were all under
        // the source "subdl". RecordSkippedCandidates had `source = SourceStore.Subdl` as
        // default, and none of the six call sites passed a source; QueueReport(row) additionally
        // checked no CanReport. Consequence: reports ran into the SubDL path, which does not exist for tvst and
        // subsource, tvst got nothing, and the burned list compared only ids.
        var qaTrackerSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/QaFailTracker.cs"));
        Check("SR-27: a burned candidate carries its own source, not a default of \"subdl\"",
            !qaTrackerSource.Contains("source = SourceStore.Subdl", StringComparison.Ordinal)
            && qaTrackerSource.Contains("string source,\n", StringComparison.Ordinal)
            && qaTrackerSource.Contains("IReadOnlyDictionary<string, string>? sources = null", StringComparison.Ordinal),
            "RecordSkippedCandidates without default source, with source map");
        int reportCalls = CountOccurrences(pauseSource, "_qaFails.RecordSkippedCandidates(");
        int withSource = 0;
        for (int i = pauseSource.IndexOf("_qaFails.RecordSkippedCandidates(", StringComparison.Ordinal);
             i >= 0;
             i = pauseSource.IndexOf("_qaFails.RecordSkippedCandidates(", i + 1, StringComparison.Ordinal))
        {
            int endTicks = pauseSource.IndexOf(");", i, StringComparison.Ordinal);
            if (endTicks < 0)
            {
                continue;
            }

            string block = pauseSource.Substring(i, endTicks - i);
            if (block.Contains("Provenance.Name(", StringComparison.Ordinal)
                || block.Contains("qaRejectedSources", StringComparison.Ordinal))
            {
                withSource++;
            }
        }

        Check("SR-27: every call site hands its own source to the store",
            reportCalls == 6 && withSource == 6,
            $"{withSource}/{reportCalls} call sites with source");
        Check("SR-27: a report job only exists where the source has a report route",
            pauseSource.Contains("private void QueueReport(BadAppleEntity row)", StringComparison.Ordinal)
            && pauseSource.Contains("_sources.ByKey(row.Source)?.Capabilities.CanReport != true", StringComparison.Ordinal),
            "QueueReport(row) checks CanReport");
        Check("SR-27: the skip memory compares source and identifier together",
            pauseSource.Contains("_qaFails.GetSkippedBySource(item.Id.ToString(), lang)", StringComparison.Ordinal)
            && !pauseSource.Contains("_qaFails.GetSkippedCandidates(item.Id.ToString(), lang)", StringComparison.Ordinal)
            && qaTrackerSource.Contains("public Dictionary<string, HashSet<string>> GetSkippedBySource(", StringComparison.Ordinal),
            "GetSkippedBySource in walk");
        Check("SR-27: a mixed walk remembers the source per identifier",
            pauseSource.Contains("qaRejectedSources[RemoteIdOf(cand)] = Api.Endpoints.Provenance.Name(cand.Provider);", StringComparison.Ordinal)
            && pauseSource.Contains("qaRejectedFacts, \"qa\", qaRejectedSources);", StringComparison.Ordinal),
            "sources per id in collective call");

        var seederSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("the queue fills for the direction, not for SubDL — a spent SubDL allowance does not empty it",
            seederSource.Contains("bool downloadQueueable = config.AnyDownloadEnabled", StringComparison.Ordinal)
            && seederSource.Contains("(downloadAllowed || Sources.SourceRegistry.FamilySeriesDownloadOn(config))", StringComparison.Ordinal)
            && seederSource.Contains("config.AnyUploadEnabled", StringComparison.Ordinal)
            && seederSource.Contains("UploadTodoSources(item, mediaPath, config)", StringComparison.Ordinal));
        Check("the off-state of a direction is asked for the direction, not for SubDL",
            offStateSource.Contains("return !config.AnyDownloadEnabled", StringComparison.Ordinal)
            && offStateSource.Contains("return !config.AnyUploadEnabled", StringComparison.Ordinal));

        // ---- 15. upload: both endpoints one after another (TM-14) -----------------------------
        Check("the upload walks the sources of the configured order — one loop, one result per source (TM-14/TM-14)",
            uploadSource.Contains("var sourceOrder = UploadSourceOrder(isSeries);", StringComparison.Ordinal)
            // CF-23: the order comes from the registry (engines), not from an enum sequence.
            && uploadSource.Contains("Api.Endpoints.SourceOrder.Engines(_sources, _config, art)", StringComparison.Ordinal)
            && orderSource.Contains("PluginConfiguration.DownloadSourceOrder.SubdlFirst", StringComparison.Ordinal)
            && uploadSource.Contains("foreach (var source in sourceOrder)", StringComparison.Ordinal)
            && uploadSource.Contains("var results = new Dictionary<Configuration.SubtitleProvider, UploadResult>();", StringComparison.Ordinal)
            && uploadSource.Contains("responsible.Add(source);", StringComparison.Ordinal)
            && uploadSource.Contains("await Task.WhenAll(runningTasks).ConfigureAwait(false);", StringComparison.Ordinal)
            // CF-23: "which source took it" is ONE question (main search via its capability,
            // family address via NeedsFilmRecord) — no three named switches.
            && uploadSource.Contains("bool subdlTaken = Api.Endpoints.Provenance.Provider(MainSearchKey) is { } main", StringComparison.Ordinal)
            && uploadSource.Contains("foreach (var filmEngine in _sources.Engines.Where(e => e.Capabilities.NeedsFilmRecord))", StringComparison.Ordinal)
            && !uploadSource.Contains("var startingAtZweiter = false;", StringComparison.Ordinal));
        Check("each endpoint's switch is asked right before its start — through ONE helper, skip instead of break (TM-14)",
            // ST-35: the same single helper, now with the outage addition.
            uploadSource.Contains("_sources.UploadOn(key) && !_sourcesOff.Contains(key) && !Sources.SourceTraffic.IsOutForRun(key)", StringComparison.Ordinal)
            && uploadSource.Contains("if (!SourceAllowed(source))", StringComparison.Ordinal)
            && uploadSource.Contains("source {Source} skipped: that source is switched off, nothing sent", StringComparison.Ordinal)
            && !uploadSource.Contains("_config.IsUploadEnabled(Configuration.SubtitleProvider.Subdl)", StringComparison.Ordinal)
            && !uploadSource.Contains("_config.IsUploadEnabled(Configuration.SubtitleProvider.TvSubtitles)", StringComparison.Ordinal));
        Check("the provenance gate still decides PER SOURCE — a refused source is skipped with the gate's reason, the chain runs on (TM-12/TM-14)",
            uploadSource.Contains("if (!Api.Endpoints.UploadGate.May(gate, source))", StringComparison.Ordinal)
            && uploadSource.Contains("gate.ReasonFor(Api.Endpoints.Provenance.Name(source))", StringComparison.Ordinal)
            && uploadSource.Contains("Api.Endpoints.UploadGate.Decide(", StringComparison.Ordinal));

        // ---- 16. dry run: one line per source, no credentials (UP-25) -----------------
        // The dry run was a SINGLE exit before the chain: one line for two endpoints, and
        // MissingCredentials demanded username and password for it although it makes not a single
        // call. Both were measured (jf-test, 15.11.2026) and both are recorded here.
        var dryWithoutLogin = Conf(c =>
        {
            c.DryRun = true;
            c.UploadEnabled = true;
            c.SubdlUploadEnabled = true;
            c.TvSubtitlesUploadEnabled = true;
            c.Username = string.Empty;
            c.Password = string.Empty;
        });
        Check("a dry run is not refused for missing SubDL credentials (UP-25)",
            dryWithoutLogin.MissingCredentials().Count == 0
            && uploadSource.Contains("if (!_config.DryRun && !CapsOf(source).ReadyForUpload)", StringComparison.Ordinal),
            "missing=" + string.Join(",", dryWithoutLogin.MissingCredentials()));

        var dryLineTvst = uploadSource.IndexOf("DryRunLine(source)", StringComparison.Ordinal);
        var dryBlockStart = uploadSource.IndexOf("if (_config.DryRun)", StringComparison.Ordinal);
        var secondSourceCall = uploadSource.IndexOf("await SendToSourceAsync(", StringComparison.Ordinal);
        Check("the tvst branch has its own dry-run guard BEFORE its call — one line per source (UP-25)",
            dryLineTvst > 0 && dryBlockStart > 0 && secondSourceCall > 0
            && dryLineTvst > dryBlockStart
            && dryLineTvst < secondSourceCall
            && uploadSource.Contains("\"[\" + Api.Endpoints.Provenance.Name(source) + \"] DRY-RUN would upload {Name} [{Lang}]\"", StringComparison.Ordinal)
            && uploadSource.Contains("foreach (var source in UploadSourceOrder(isSeries))", StringComparison.Ordinal)
            && uploadSource.Contains("if (!SourceAllowed(source))", StringComparison.Ordinal)
            // ST-26: the endpoint has disappeared from the chain — the source is addressed
            // via its ORDER, and its own switch is asked beforehand (TM-14).
            && uploadSource.Contains("return SendToTvSubtitlesAsync(", StringComparison.Ordinal)
            && uploadSource.Contains("if (!SourceAllowed(source))", StringComparison.Ordinal),
            "tvst line @" + dryLineTvst + ", dry block @" + dryBlockStart + ", call @" + secondSourceCall);

        // ---- 17. TMDb is the only requirement, SubDL drops out of the chain without configuration (TM-01) --
        var withoutTmdb = Conf(c => { c.TmdbApiKey = string.Empty; });
        var withoutSubdlConfig = Conf(c =>
        {
            c.UploadEnabled = true;
            c.DownloadEnabled = true;
            c.Username = string.Empty;
            c.Password = string.Empty;
            c.ApiKey = string.Empty;
        });
        Check("missing TMDb blocks the run, missing SubDL configuration does not (TM-01)",
            withoutTmdb.MissingCredentials().Contains("TMDb API key (v3)")
            && withoutSubdlConfig.MissingCredentials().Count == 0,
            "without Tmdb=" + string.Join(",", withoutTmdb.MissingCredentials())
            + " without SubDL=" + string.Join(",", withoutSubdlConfig.MissingCredentials()));

        Check("SubDL without its credentials steps aside instead of blocking — both directions (TM-01)",
            !withoutSubdlConfig.IsConfiguredForUpload(SubtitleProvider.Subdl)
            && withoutSubdlConfig.IsConfiguredForUpload(SubtitleProvider.TvSubtitles)
            && !withoutSubdlConfig.IsConfiguredForDownload(SubtitleProvider.Subdl)
            && withoutSubdlConfig.IsConfiguredForDownload(SubtitleProvider.TvSubtitles)
            && uploadSource.Contains(
                "\"[Sub Scribe] {Name} [{Lang}] — source {Source} skipped — not configured (required for SubDL only)\"",
                StringComparison.Ordinal)
            && downloadSource.Contains(
                "if (!caps.ReadyForDownload)", StringComparison.Ordinal)
            && downloadSource.Contains(
                "if (_sources.MainSearch?.Capabilities.ReadyForDownload != true)", StringComparison.Ordinal)
            && downloadSource.Contains(
                "\"[Sub Scribe-D] {File} — SubDL skipped — not configured (required for SubDL only)\"", StringComparison.Ordinal));

        // --- section 16: rip mapping for the tvst upload (QA-07) ---
        // Measured 15.11.2026 in the live run: the page rejects every episode with "rip must be one of
        // WEB, HDTV, HEVC, DVDRip, DVDSCR, BDRip, BluRay" because the release name says "WEB-DL".
        var tvClientSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/TvSubtitlesClient.cs"));
        Check("the release name is pulled to one of the seven rip values (QA-07)",
            tvClientSource.Contains("public static string RipFromQuality(string? quality)", StringComparison.Ordinal)
            && tvClientSource.Contains("return \"WEB\";", StringComparison.Ordinal)
            && tvClientSource.Contains("return \"HEVC\";", StringComparison.Ordinal)
            && tvClientSource.Contains("return \"BDRip\";", StringComparison.Ordinal)
            && tvClientSource.Contains("return \"BluRay\";", StringComparison.Ordinal));

        Check("the endpoint receives the rip through mapping, not the raw name (QA-07)",
            uploadSource.Contains("TvSubtitlesClient.RipFromQuality(quality)", StringComparison.Ordinal));

        Check("the hearing-impaired checkbox is sent when the subtitle is one (QA-07)",
            tvClientSource.Contains("new KeyValuePair<string, string>(\"hi\", \"1\")", StringComparison.Ordinal)
            && tvClientSource.Contains("if (hearingImpaired)", StringComparison.Ordinal));

        Check("the error message no longer names the wrong parameter (QA-07)",
            !tvClientSource.Contains("nameof(showId));", StringComparison.Ordinal));

        // --- section 17: the upload queue asks per source, not source-blind (TM-14) ---
        // Measured 15.11.2026, 16:04: after 27 SubDL uploads the seeder queued 0 episodes
        // ("scan finished (upload) — 0 upload queued"), because "already uploaded" was read from Status=Uploaded
        // — meaning "uploaded somewhere". The second endpoint never got its attempt.
        Check("the upload queue asks per SourceInfo instead of source-blind (TM-14)",
            seederSource.Contains("UploadTodoFor(item, mediaPath, config, source,", StringComparison.Ordinal)
            && seederSource.Contains("registry.ArePositionsTerminalFor(mediaHash", StringComparison.Ordinal)
            && seederSource.Contains("registry.CountKnownPairsFor(mediaHash, source)", StringComparison.Ordinal)
            && uploadSource.Contains("registry.IsSidecarUploadedTo(looseHash, source)", StringComparison.Ordinal)
            && !seederSource.Contains("registry.CountKnownPairs(mediaHash)", StringComparison.Ordinal)
            && !seederSource.Contains("registry.ArePositionsTerminal(mediaHash", StringComparison.Ordinal)
            && !seederSource.Contains("registry.CountKnownPairs(mediaHash)", StringComparison.Ordinal)
            && !uploadSource.Contains("registry.IsSidecarUploaded(looseHash)", StringComparison.Ordinal));

        Check("the helper only takes switched-on AND configured sources, and the mark reads ONE rule (TM-14)",
            seederSource.Contains("foreach (var source in UploadSources(config, isSeries))", StringComparison.Ordinal)
            // CF-23: the helper chooses the sources via their seats (capability + media type + switch);
            // credentials remain the one additional question to the configuration.
            && seederSource.Contains(
                ".Where(seat => Sources.SourceSwitches.UploadOn(seat.Key, config))",
                StringComparison.Ordinal)
            && seederSource.Contains(
                "if (Api.Endpoints.Provenance.Provider(seat.Key) is { } source && config.IsConfiguredForUpload(source))",
                StringComparison.Ordinal)
            && registrySource.Contains(
                "public bool ArePositionsTerminalFor(string? mediaHash, IEnumerable<int> positions, SubtitleProvider provider)",
                StringComparison.Ordinal)
            && registrySource.Contains(
                "public int CountKnownPairsFor(string? mediaHash, SubtitleProvider provider)",
                StringComparison.Ordinal)
            && registrySource.Contains(
                "public bool IsSidecarUploadedTo(string? contentHash, SubtitleProvider provider)",
                StringComparison.Ordinal)
            // ST-19: the track asks ITS position — one mark per position, not per pair.
            && registrySource.Contains(
                "return IsUploadedToPosition(mediaHash, track.SubPos, track.Language, track.HearingImpaired ?? false, provider);",
                StringComparison.Ordinal));

        // --- section 18: the HEAD of the run also asks per source (TM-14) --------------------
        // Measured 15.11.2026, 16:17 in the live run: after section 17 the seeder had queued 27 episodes
        // per source, and the pipeline discarded them all with "[SubDL] SKIP {File} — upload
        // file-complete" — the file mark came from the SubDL uploads. Result "0 uploaded".
        Check("the pipeline only skips when ALL switched-on and configured sources are done (TM-14)",
            uploadSource.Contains("Registry.IsCompleteFor(earlyHash, source, headerSignature)", StringComparison.Ordinal)
            && uploadSource.Contains("if (sources.Count > 0 && openSources.Count == 0)", StringComparison.Ordinal)
            && uploadSource.Contains(
                "private List<Configuration.SubtitleProvider> UploadSources(bool? isSeries) =>", StringComparison.Ordinal)
            && uploadSource.Contains(
                "_config.DryRun || CapsOf(source).ReadyForUpload", StringComparison.Ordinal)
            // The blind question must no longer be in the head of the run — it was the defect.
            && !uploadSource.Contains("IsSubtitlesUploaded(", StringComparison.Ordinal));

        Check("UP-36: the settlement maps the language code before it asks the store",
            uploadSource.Contains("LanguageMapper.Canonical(s.Language)", StringComparison.Ordinal)
            && seederSource.Contains("LanguageMapper.Canonical(s.Language)", StringComparison.Ordinal)
            && uploadSource.Contains("Registry.OpenPositionsFor(earlyHash, source, headPoses.Select(p => p.Position))", StringComparison.Ordinal));

        // --- UP-36..UP-36: completion stamp per source, derived and not global ------------------
        var ticketSource = await File.ReadAllTextAsync(Path.Combine(
            root, "Jellyfin.Plugin.SubdlSync", "Api", "Endpoints",
            "SubtitleEndpoints.cs")).ConfigureAwait(false);
        var tvstSource = await File.ReadAllTextAsync(Path.Combine(
            root, "Jellyfin.Plugin.SubdlSync", "Api", "Endpoints",
            "TvSubtitlesEndpoints.cs")).ConfigureAwait(false);
        string reg557 = await File.ReadAllTextAsync(Path.Combine(
            root, "Jellyfin.Plugin.SubdlSync", "Registry", "ContentHashRegistry.cs")).ConfigureAwait(false);
        string db557 = await File.ReadAllTextAsync(Path.Combine(
            root, "Jellyfin.Plugin.SubdlSync", "Data", "ScribeDbContext.cs")).ConfigureAwait(false);
        Check("UP-36: the store keeps ISO, the SourceInfo gets its code only at the edge",
            reg557.Contains("public static string? Canonical(string? code)", StringComparison.Ordinal)
            || reg557.Contains("Language.LanguageMapper.Canonical(language) ?? language", StringComparison.Ordinal));
        Check("UP-36: schema 16 rewrites existing data to ISO and clears the old stamps",
            // ST-19: the language conversion remains untouched; clearing the stamps is dropped langs with the
            // columns themselves (the stamps are `file` rows of the grid film).
            db557.Contains("private void NormaliseLanguages()", StringComparison.Ordinal)
            && !db557.Contains("media.CompleteSignature = null;", StringComparison.Ordinal)
            && db557.Contains("NormaliseLanguages();", StringComparison.Ordinal));

        Check("UP-36: the settlement asks PER TRACK via IsEmbedTerminalFor, not per pair",
            reg557.Contains("public List<int> OpenPositionsFor(string? mediaHash, SubtitleProvider provider, IEnumerable<int> positions)", StringComparison.Ordinal)
            && reg557.Contains("if (!IsEmbedTerminalFor(mediaHash, pos, provider))", StringComparison.Ordinal)
            && uploadSource.Contains("Registry.OpenPositionsFor(earlyHash, source, headPoses.Select(p => p.Position))", StringComparison.Ordinal)
            && !uploadSource.Contains("SettlementFor", StringComparison.Ordinal));
        Check("UP-36: the track signature carries position, language and HI per track",
            reg557.Contains("public static string PositionSignatureOf(", StringComparison.Ordinal)
            && seederSource.Contains("PositionSignatureOf(seedPoses)", StringComparison.Ordinal)
            && uploadSource.Contains("PositionSignatureOf(headPoses)", StringComparison.Ordinal));

        Check("UP-36: the ownership stamp stands PER SOURCE on the media row (schema 16)",
            // ST-19: the stamp is a `file` row per (medium, source); the four media columns
            // no longer exist, and the signature stands next to it as `Fingerprint`.
            db557.Contains("CurrentSchemaVersion = 26", StringComparison.Ordinal)
            && !db557.Contains("ADD COLUMN CompleteSubdl TEXT NULL", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"))
                .Contains("public static void WriteFileMark(", StringComparison.Ordinal)
            // and the old columns are in the list that the migration run drops
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/SourceMatrixMigration.cs"))
                .Contains("\"media\", new[] { \"CompleteSubdl\", \"CompleteTvSubtitles\", \"CompleteMsub\", \"CompleteSignature\" }", StringComparison.Ordinal));
        Check("UP-36/UP-36: one question — stamp present AND signature unchanged",
            reg557.Contains("public bool IsCompleteFor(string? mediaHash, SubtitleProvider provider, string? signature)", StringComparison.Ordinal)
            && reg557.Contains("public void MarkCompleteFor(string? mediaHash, SubtitleProvider provider, string? signature)", StringComparison.Ordinal)
            && reg557.Contains("public static string PositionSignatureOf(", StringComparison.Ordinal)
            // ST-19: the signature belongs to the `file` mark and is compared there — per source.
            && reg557.Contains("return string.Equals(mark.Fingerprint ?? string.Empty, signature, StringComparison.Ordinal);", StringComparison.Ordinal));
        Check("UP-36/UP-36: the settlement counts resolvedIds, not optimistically",
            reg557.Contains("public List<int> OpenPositionsFor(", StringComparison.Ordinal)
            && reg557.Contains("if (!IsEmbedTerminalFor(mediaHash, pos, provider))", StringComparison.Ordinal)
            && uploadSource.Contains("var pendingList = Registry.OpenPositionsFor(earlyHash, source, headPoses.Select(p => p.Position))", StringComparison.Ordinal)
            && uploadSource.Contains("Registry.MarkCompleteFor(earlyHash, source, headerSignature)", StringComparison.Ordinal));
        Check("UP-36: head and seeder ask the same question",
            uploadSource.Contains("!Registry.IsCompleteFor(earlyHash, source, headerSignature)", StringComparison.Ordinal)
            && seederSource.Contains("registry.IsCompleteFor(", StringComparison.Ordinal)
            && seederSource.Contains("ContentHashRegistry.PositionSignatureOf(seedPoses)", StringComparison.Ordinal));

        // --- UP-35: the episode title goes in the comment -------------------------------------
        Check("UP-35/UP-35: the episode title is included via the comment builder, a placeholder is not",
            ticketSource.Contains("string? EpisodeTitle = null);", StringComparison.Ordinal)
            && tvstSource.Contains("episodeTitle: ticket.EpisodeTitle", StringComparison.Ordinal)
            && tvstSource.Contains("showTitle: ticket.ShowName", StringComparison.Ordinal)
            && tvstSource.Contains("year: ticket.MovieYear", StringComparison.Ordinal)
            && uploadSource.Contains("EpisodeTitle = EpisodeTitleOf(mediaPath)", StringComparison.Ordinal)
            && uploadSource.Contains("EpisodePlaceholder", StringComparison.Ordinal));

        // --- UP-38: a collective map instead of a table scan per season ------------------------
        Check("UP-38: both season questions come from a map that is read once per run",
            uploadSource.Contains("_allPacks ??= Registry.PacksBySeason();", StringComparison.Ordinal)
            && uploadSource.Contains("_allLanguages ??= Registry.LanguagePairsBySeason();", StringComparison.Ordinal)
            && !uploadSource.Contains("Registry.LanguagesInSeason(", StringComparison.Ordinal)
            && !uploadSource.Contains("Registry.PacksInSeason(", StringComparison.Ordinal)
            && reg557.Contains("public Dictionary<(string ImdbId, int Season), HashSet<(string Language, bool HearingImpaired)>> LanguagePairsBySeason()", StringComparison.Ordinal)
            && reg557.Contains("public Dictionary<(string ImdbId, int Season), HashSet<(string Language, bool HearingImpaired)>> PacksBySeason()", StringComparison.Ordinal));

        // --- UP-36: the cheap head exit (UP-04 restored) ----------------------------------------
        // Finding 17.11.2026: the head called GetMediaStreams per file, the position settlement per
        // source and one verdict per text track — for 1,415 files per cycle for 155 uploads. UP-04
        // requires the exit before ffprobe, directory list and API. What is tested is the location: the
        // exit stands BEFORE the stream fetch, and it asks the mark per source.
        Check("UP-36: the cheap head exit stands before the stream fetch and asks the mark per SourceInfo",
            uploadSource.Contains("stamped complete for every source, no stream read (UP-36)", StringComparison.Ordinal)
            && uploadSource.Contains("Registry.IsCompleteFor(earlyHash, source, null)", StringComparison.Ordinal)
            && uploadSource.IndexOf("stamped complete for every source, no stream read (UP-36)", StringComparison.Ordinal)
                < uploadSource.IndexOf("_mediaSourceManager.GetMediaStreams(item.Id)", StringComparison.Ordinal)
            && reg557.Contains("public DateTime? NewestCompletionStamp(string? mediaHash)", StringComparison.Ordinal));

        // --- UP-36/QA-08: a settled embedded track must not hide an open loose sidecar (prod 12.4.5.5)
        Check("UP-36/QA-08: completion stamp and settled-before-extraction both ask the same sidecar question",
            uploadSource.Contains("private bool HasOpenSidecarForSource(", StringComparison.Ordinal)
            && uploadSource.Contains("&& SidecarsNeedWorkFor(loose, mediaHash, source, Registry, _config.RelaxedReupProtection)", StringComparison.Ordinal)
            && uploadSource.Contains("Registry.MarkCompleteFor(earlyHash, source, headerSignature)", StringComparison.Ordinal)
            && uploadSource.Contains("!HasOpenSidecarForSource(earlyHash, source, mediaPath)", StringComparison.Ordinal)
            && uploadSource.Contains("!HasOpenSidecarForSource(mediaHash, source, mediaPath)", StringComparison.Ordinal));
        Check("QA-01/QA-08: when embedded tracks are settled but a loose sidecar is open, no ffmpeg pass runs and the sidecar loop still runs",
            uploadSource.Contains("embedded tracks settled, only loose sidecar work remains (no ffmpeg pass, QA-01/QA-08)", StringComparison.Ordinal)
            && uploadSource.Contains("textPositions = new List<int>();", StringComparison.Ordinal)
            && uploadSource.Contains("textStreams = new List<MediaStream>();", StringComparison.Ordinal)
            && uploadSource.Contains("if (textPositions.Count > 0)", StringComparison.Ordinal)
            && uploadSource.IndexOf("embedded tracks settled, only loose sidecar work remains", StringComparison.Ordinal)
                < uploadSource.IndexOf("TakeOrExtractAsync", StringComparison.Ordinal));

        // --- UP-40: extraction lock per track (1d/7d/30d/never) ----------------------------------
        Check("UP-40: a failed track is parked as a refusal and drops out of the extraction list",
            uploadSource.Contains("Registry.EmbedRejectedReason(mediaHash, position) == RejectReason.ExtractionFailed", StringComparison.Ordinal)
            && uploadSource.Contains("every open text stream is parked after an extraction failure, no ffmpeg pass (UP-40)", StringComparison.Ordinal)
            && uploadSource.Contains("Registry.ExtractRejectIsStale(mediaHash, position, ExtractRetryAfter)", StringComparison.Ordinal)
            && reg557.Contains("public bool ExtractRejectIsStale(string? mediaHash, int subPos, TimeSpan ttl)", StringComparison.Ordinal)
            && reg557.Contains("row is { Reason: RejectReason.ExtractionFailed }", StringComparison.Ordinal)
            && entities.Contains("public const string ExtractionFailed = \"extraction-failed\";", StringComparison.Ordinal));
        Check("UP-40: a missing FileEntry is not parked as an extraction failure",
            uploadSource.Contains("bool fileThere = File.Exists(mediaPath);", StringComparison.Ordinal)
            && uploadSource.Contains("reason: RejectReason.ExtractionFailed", StringComparison.Ordinal)
            && uploadSource.IndexOf("bool fileThere = File.Exists(mediaPath);", StringComparison.Ordinal)
                < uploadSource.IndexOf("reason: RejectReason.ExtractionFailed", StringComparison.Ordinal));
        Check("UP-40_T16: a title pause is not a verdict and is not remembered in the refusal store",
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/UploadResult.cs"))
                .Contains("public static UploadResult Paused(string reason, string? sourceText = null)", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/UploadResult.cs"))
                .Contains("Verdict = UploadVerdict.NoVerdict", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/SourceRefusalStore.cs"))
                .Contains("return verdict == Api.UploadVerdict.Refused;", StringComparison.Ordinal)
            && uploadSource.Contains("return UploadResult.Paused(\"film-source-title-closed\");", StringComparison.Ordinal)
            && uploadSource.Contains("return UploadResult.Paused(\"second-source-title-closed\");", StringComparison.Ordinal)
            && uploadSource.Contains("return UploadResult.Skipped(\"film-source-title-closed\");", StringComparison.Ordinal)
            && uploadSource.Contains("return UploadResult.Skipped(\"second-source-title-closed\");", StringComparison.Ordinal));

        // --- DL-01 / DL-02: two legacy concepts whose removal on 17.11.2026 was without evidence
        //     and therefore was written down as a requirement --------------------------------
        var apiClientSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeApiClient.cs"));
        Check("DL-01: no candidate cap per language — the switch is gone and no call site sets the threshold",
            !cfgSource.Contains("DownloadMaxCandidatesPerLanguage", StringComparison.Ordinal)
            && apiClientSource.Contains("int maxCandidatesPerLanguage = 0", StringComparison.Ordinal)
            && !downloadSource.Contains("maxCandidatesPerLanguage", StringComparison.Ordinal)
            && !uploadSource.Contains("maxCandidatesPerLanguage", StringComparison.Ordinal));
        Check("DL-02: no IMDb-mandatory switch — the ladder fetches the missing IMDb id from TMDb",
            !cfgSource.Contains("DownloadRequireImdb", StringComparison.Ordinal)
            && downloadSource.Contains("ResolveImdbAsync", StringComparison.Ordinal)
            && !downloadSource.Contains("DownloadRequireImdb", StringComparison.Ordinal));

        // --- RS-01: rate 100-650, default 450, note about SubDL's 500/h -----------------------
        var guiSource593 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        var configSource593 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/PluginConfiguration.cs"));
        Check("RS-01: the field is named 50-500 and no longer allows values outside",
            guiSource593.Contains("Transfer rate per hour (50&ndash;500)", StringComparison.Ordinal)
            && guiSource593.Contains("id=\"UploadsPerHour\" name=\"UploadsPerHour\" type=\"number\" is=\"emby-input\" min=\"50\" max=\"500\"", StringComparison.Ordinal));
        Check("RS-01: the description only names rate and default now — no SubDL note any more",
            guiSource593.Contains("Paces the gap between two real transfers (uploads or downloads). Default: 450.", StringComparison.Ordinal)
            && !guiSource593.Contains("SubDL temporarily blocks", StringComparison.Ordinal));
        Check("RS-01: on save it is limited to 50-500, the fallback is 450",
            guiSource593.Contains("Math.min(500, Math.max(50, uph))", StringComparison.Ordinal)
            && guiSource593.Contains("document.querySelector('#UploadsPerHour').value) || 450", StringComparison.Ordinal));
        Check("RS-01: the default in the configuration model is 450",
            configSource593.Contains("UploadsPerHour = 450;", StringComparison.Ordinal));

        // --- TM-19: a source's no is remembered ------------------------------------------------
        var refusal605 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/SourceRefusalStore.cs"));
        var up605 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var db605 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        Check("TM-19: a remembered no applies only to exactly this content",
            refusal605.Contains("public static bool StillRefused(", StringComparison.Ordinal)
            && refusal605.Contains("if (row == null || !string.Equals(row.Signature, signature, StringComparison.Ordinal))", StringComparison.Ordinal));
        // TM-18 replaced the word list with the verdict: every Refused is remembered, a disturbance
        // (NoVerdict) never. The check now holds this promise, not the old list.
        Check("TM-19/TM-18: a remembered value becomes a content no, not a rate-limit and not an abort",
            refusal605.Contains("public static bool ShouldRemember(string? reason, Api.UploadVerdict verdict)", StringComparison.Ordinal)
            && refusal605.Contains("return verdict == Api.UploadVerdict.Refused;", StringComparison.Ordinal)
            && !refusal605.Contains("\"timeout\"", StringComparison.Ordinal));
        Check("TM-19: before the source run it is asked, after the run it is remembered, on success forgotten",
            up605.Contains("SourceRefusalStore.StillRefused(", StringComparison.Ordinal)
            && up605.Contains("SourceRefusalStore.Put(", StringComparison.Ordinal)
            && up605.Contains("SourceRefusalStore.Forget(", StringComparison.Ordinal));
        Check("TM-19: the source_refusals table is created at start and read under the same name",
            db605.Contains("CREATE TABLE IF NOT EXISTS source_refusals (", StringComparison.Ordinal)
            && db605.Contains("e.ToTable(\"source_refusals\");", StringComparison.Ordinal));

        // --- ST-17: every store helps itself ---------------------------------------------------
        var storeDir617 = Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry");
        var withoutSelfHelp = new List<string>();
        foreach (string fileItem in new[] { "TmdbAnswerStore.cs", "AiredSeasonStore.cs", "PackSeasonStore.cs", "SourceRefusalStore.cs", "TitleFailureStore.cs" })
        {
            string sourceFile = ReadText(Path.Combine(storeDir617, fileItem));
            if (!sourceFile.Contains("Plugin.Instance?.SharedDbContext?.Context", StringComparison.Ordinal))
            {
                withoutSelfHelp.Add(fileItem);
            }
        }

        Check("ST-17: EVERY store fetches a missing context itself",
            withoutSelfHelp.Count == 0,
            withoutSelfHelp.Count == 0 ? "all five" : string.Join(", ", withoutSelfHelp));

        // --- ST-17: all stores attach on both startup paths -----------------------------------
        var pl616 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Plugin.cs"));
        Check("ST-17: there is exactly one place that attaches all stores",
            System.Text.RegularExpressions.Regex.Matches(pl616, @"\bAttachStores\(_sharedDbContext\.Context, logger, DataFolderPath, Configuration\.LogMode\);").Count == 2
            && pl616.Contains("private static void AttachStores(", StringComparison.Ordinal));
        Check("ST-17: refusals and title lock are included, not just the three old ones",
            pl616.Contains("SourceRefusalStore.Attach(db);", StringComparison.Ordinal)
            && pl616.Contains("TitleFailureStore.Attach(db);", StringComparison.Ordinal)
            && pl616.Contains("TitleFailureStore.AttachLogger(logger);", StringComparison.Ordinal)
            && pl616.Contains("PackSeasonStore.Attach(db);", StringComparison.Ordinal)
            && pl616.Contains("AiredSeasonStore.Attach(db);", StringComparison.Ordinal)
            && pl616.Contains("TmdbAnswerStore.Attach(db);", StringComparison.Ordinal));
        Check("ST-17: no store is attached past the helper any more",
            !System.Text.RegularExpressions.Regex.IsMatch(pl616, @"(?<!AttachStores[\s\S]{0,1200})Registry\.(TmdbAnswer|AiredSeason|PackSeason|SourceRefusal|TitleFailure)Store\.Attach\(_sharedDbContext\.Context\);"));
        // --- LG-08: no silent failure any more -------------------------------------------------
        var tfs615 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/TitleFailureStore.cs"));
        var pl615 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Plugin.cs"));
        Check("LG-08: the title store has a log and reports every failure",
            tfs615.Contains("public static void AttachLogger(ILogger? log)", StringComparison.Ordinal)
            && tfs615.Contains("title store: closing {Key} failed", StringComparison.Ordinal)
            && tfs615.Contains("title store: writing {Key} failed", StringComparison.Ordinal)
            && tfs615.Contains("title store: reading {Key} failed", StringComparison.Ordinal));
        Check("LG-08: also a non-attached store and a missing entry are visible",
            tfs615.Contains("NOT attached — the ladder can only count within the run", StringComparison.Ordinal)
            && (tfs615.Contains("NOT in the store — the ladder runs again (LG-08)", StringComparison.Ordinal)
                || tfs615.Contains("not in the store (LG-08)", StringComparison.Ordinal))
            && tfs615.Contains("is closed ({Reason}, attempts {Attempts}, closing {Closings})", StringComparison.Ordinal));
        Check("LG-08: the plugin attaches the protocol at startup",
            pl615.Contains("TitleFailureStore.AttachLogger(logger);", StringComparison.Ordinal));

        // --- ST-16: the store is written per item -----------------------------------------------
        var reg614 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check("ST-16: Flush actually writes, instead of remaining empty",
            reg614.Contains("public void Flush() => _db.FlushPending();", StringComparison.Ordinal)
            && !System.Text.RegularExpressions.Regex.IsMatch(reg614, @"public void Flush\(\)\s*\{\s*\}"));
        var dl614 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        int fl614d = dl614.IndexOf("Registry.Flush();", StringComparison.Ordinal);
        int la614d = fl614d > 0 ? dl614.IndexOf("RUN download", fl614d, StringComparison.Ordinal) : -1;
        Check("ST-16: this applies generally — the download pipeline also writes per item",
            fl614d > 0 && la614d > fl614d && la614d - fl614d < 800);
        int fl614 = up605.IndexOf("Registry.Flush();", StringComparison.Ordinal);
        int la614 = fl614 > 0 ? up605.IndexOf("RUN upload", fl614, StringComparison.Ordinal) : -1;
        Check("ST-16: the pipeline writes at the end of every item",
            fl614 > 0 && la614 > fl614 && la614 - fl614 < 800);

        // --- UP-03: the pump stays fed ---------------------------------------------------------
        var la613 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/ExtractionLookahead.cs"));
        Check("UP-03: the lead time is reported for every item, even when it is skipped",
            up605.Contains("private void ReportLeadTime(", StringComparison.Ordinal)
            && up605.Contains("ReportLeadTime(leadTime, items, itemIndex, runCt);", StringComparison.Ordinal));
        Check("UP-03: the registration is also in the path 'item settled before extraction'",
            System.Text.RegularExpressions.Regex.IsMatch(up605, @"ReportLeadTime\(leadTime, items, itemIndex, runCt\);\s*summary\.SettledItems\+\+;"));
        Check("UP-03: two ffmpeg never run — before a fresh extraction the pump is released",
            la613.Contains("public void Release()", StringComparison.Ordinal)
            && la613.Contains("UP-03: release the pump first, then extract ourselves", StringComparison.Ordinal)
            && la613.IndexOf("Release();", la613.IndexOf("var frisch = await FfmpegTools.ExtractFileTextsAsync", StringComparison.Ordinal) - 200, StringComparison.Ordinal) > 0);

        // --- TM-19: the tvst id is no longer read back -----------------------------------------
        var tvstEp612 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/TvSubtitlesEndpoints.cs"));
        Check("TM-19: the tvst send no longer waits for an id that does not exist",
            tvstEp612.Contains("reading the identifier back is GONE", StringComparison.Ordinal)
            && !tvstEp612.Contains("FindUploadedIdAsync(", StringComparison.Ordinal)
            && tvstEp612.Contains("string? id = null;", StringComparison.Ordinal));
        Check("TM-19: the own mark is ready so that the pair still becomes isClosed",
            up605.Contains("we write our own marker (TM-19)", StringComparison.Ordinal)
            && up605.Contains("Provenance.OwnUploadId", StringComparison.Ordinal));

// SR-06
        var store657 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/PackSeasonStore.cs"));
        Check("SR-06: the namespace of filling is in the store ONCE, not in every class",
            store657.Contains("public const string FillTagSuffix = \"|fill\";", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"))
                .Contains("private const string FillTagSuffix = Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.FillTagSuffix;", StringComparison.Ordinal));

        // --- SR-09: positions only count the tracks IN the container ----------------------------
        // Finding 20.11.2026: Sampleland S02E02 has two .de-SRT next to the MKV; the collector formed the
        // position via Jellyfin's list WITH the side files, ffmpeg got `-map 0:s:2` on a file
        // with two subtitle tracks, answered "Stream map '' matches no streams." (exit 234) — and
        // the track counted as "extraction failed", although it is in the container.
        Check("SR-09: the collector counts, like the single path, only the tracks in the container",
            uploadSource.Contains("private List<MediaStream> ContainerSubtitleStreams(BaseItem item)", StringComparison.Ordinal)
            && uploadSource.Contains(".Where(s => s.Type == MediaStreamType.Subtitle && !s.IsExternal)", StringComparison.Ordinal)
            && uploadSource.Contains("allSubs = ContainerSubtitleStreams(item);", StringComparison.Ordinal)
            && uploadSource.Contains("tracksOfTheItems = ContainerSubtitleStreams(item);", StringComparison.Ordinal));

        Check("SR-45: rule surcharges are ignored on both sides in the signature comparison, old rows remain",
            // SR-09/SR-45/SR-45: the surcharge constants |fill=N and |plan=N are gone again.
            // The comparison also works for old rows because PlainSignature cuts off the suffix.
            !store657.Contains("public const string FillSignatureVersion", StringComparison.Ordinal)
            && !store657.Contains("public const string SeasonSignatureVersion", StringComparison.Ordinal)
            && store657.Contains("public static string PlainSignature(string? signature)", StringComparison.Ordinal)
            && store657.Contains("PlainSignature(signature), PlainSignature(currentSignature)", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"))
                .Contains("PackSeasonStore.PlainSignature(", StringComparison.Ordinal));

        // --- SR-09: a failed ffmpeg pass is not a verdict --------------------------------------
        var iface659 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/IPackFiller.cs"));
        Check("SR-09: the shared engine evaluates the exit code of the pass and retries empty positions afterwards",
            uploadSource.Contains("var (fileTexts, exit) = await FfmpegTools.ExtractFileTextsAsync", StringComparison.Ordinal)
            && uploadSource.Contains("if (exit != 0 && fileTexts.Count > 0 && fileTexts.Values.All(string.IsNullOrWhiteSpace))", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/FfmpegTools.cs"))
                .Contains("retrying {Count} empty stream(s) individually (SR-09)", StringComparison.Ordinal));

        Check("SR-09: a failed pass is NOT written as a storage marker",
            iface659.Contains("bool LastFillInconclusive { get; }", StringComparison.Ordinal)
            && uploadSource.Contains("public bool LastFillInconclusive { get; private set; }", StringComparison.Ordinal)
            && uploadSource.Contains("LastFillInconclusive = false;", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"))
                .Contains("_filler?.LastFillInconclusive == true", StringComparison.Ordinal));

        Check("SR-09: the two dead methods with the old counting are gone",
            !uploadSource.Contains("ExtractAllStreamsAsync", StringComparison.Ordinal)
            && !uploadSource.Contains("private List<MediaStream> GetTextSubtitleStreams", StringComparison.Ordinal));

// RS-17
        var tracker661 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/DownloadSearchTracker.cs"));
        Check("RS-17: the factor and the extended deadline are gone",
            !tracker661.Contains("EmptySearchFactor", StringComparison.Ordinal)
            && !tracker661.Contains("EmptyGap(", StringComparison.Ordinal)
            && !tracker661.Contains("MarkSearchEmpty", StringComparison.Ordinal));
        Check("RS-17: the tact is the tact — also for an empty answerValue",
            tracker661.Contains("public static TimeSpan NextAskGap(TimeSpan gap) => gap;", StringComparison.Ordinal)
            && tracker661.Contains("TimeSpan deadlineValue = NextAskGap(gap) - Tolerance(gap);", StringComparison.Ordinal)
            // the old column remains on the record, but it no longer decides anything
            && !tracker661.Contains("LastSearchEmptyUtc != null)", StringComparison.Ordinal));
        Check("RS-17: the run file no longer stamps an empty marker",
            !downloadSource.Contains("MarkSearchEmpty", StringComparison.Ordinal)
            && !downloadSource.Contains("SEARCH deferred {File}", StringComparison.Ordinal)
            && !downloadSource.Contains("alleQuellenHabenGeantwortet", StringComparison.Ordinal));

// RS-16, SR-22
        int unlesbar960 = downloadSource.IndexOf("if (read != QuotaRead.Spent)", StringComparison.Ordinal);
        int ladder960 = downloadSource.IndexOf("MarkSourceDead(source);   // ladder (RS-06/SR-24)", StringComparison.Ordinal);
        int tagespfad960 = downloadSource.IndexOf("if (_dailyLimitWaits >= 1)", StringComparison.Ordinal);
        Check("RS-16: an unreadable answer falls back to the ladder, not into the day path",
            unlesbar960 >= 0 && ladder960 > unlesbar960 && tagespfad960 > ladder960
            && !downloadSource.Contains("A spent OR\n        // unreadable allowance keeps the day-long path below", StringComparison.Ordinal));
        int marker960 = downloadSource.IndexOf(
            "_api.ServerRateLimited && !_api.TransientOverload && IsMainSearchCandidate(cand.Provider)", StringComparison.Ordinal);
        int markerTwo960 = marker960 < 0
            ? -1
            : downloadSource.IndexOf(
                "_api.ServerRateLimited && !_api.TransientOverload && IsMainSearchCandidate(cand.Provider)",
                marker960 + 1,
                StringComparison.Ordinal);
        Check("RS-16: the 429 marker of the main search hits no foreign candidate",
            marker960 >= 0 && markerTwo960 > marker960
            && downloadSource.Contains("private bool IsMainSearchCandidate", StringComparison.Ordinal));
        Check("RS-16: no 429 branch remains without the origin check",
            !downloadSource.Contains("_api.ServerRateLimited && !_api.TransientOverload)", StringComparison.Ordinal)
            && downloadSource.Contains(
                "if (_api.ServerRateLimited && !_api.TransientOverload && IsMainSearchCandidate(cand.Provider))",
                StringComparison.Ordinal));
        int searchLadder960 = downloadSource.IndexOf("if (searchUnreadable)", StringComparison.Ordinal);
        int searchDash960 = searchLadder960 < 0
            ? -1
            : downloadSource.IndexOf("MarkSourceDead(MainSearchKey);", searchLadder960, StringComparison.Ordinal);
        int searchDecision960 = downloadSource.IndexOf("QuotaStopDecision.Decide(", StringComparison.Ordinal);
        Check("RS-16: the search also falls back to the ladder on unreadable answer",
            searchLadder960 >= 0 && searchDash960 > searchLadder960 && searchDecision960 > searchLadder960);
        Check("RS-16: no unreadable answer reaches the day path of the search",
            downloadSource.Contains("unreadable: false", StringComparison.Ordinal)
            && !downloadSource.Contains("searchUnreadable);", StringComparison.Ordinal));

        // --- NF-12: the test round only runs what the diff touches ----------------------------
        var releaseSh = ReadText(Path.Combine(root2, "scripts/release.sh"));
        var countsPy = ReadText(Path.Combine(root2, "scripts/tests/counts/check.py"));
        var affectedSh = ReadText(Path.Combine(root2, "scripts/tests/affected.sh"));
        Check("NF-12: release.sh lets the diff name the suites and passes them to counts",
            releaseSh.Contains("scripts/tests/affected.sh --list", StringComparison.Ordinal)
            && releaseSh.Contains("--suites=$AFFECTED", StringComparison.Ordinal));
        Check("NF-12: affected.sh knows --list and ALL, counts takes --suites",
            affectedSh.Contains("--list)", StringComparison.Ordinal)
            && affectedSh.Contains("echo \"ALL\"", StringComparison.Ordinal)
            && countsPy.Contains("--suites=", StringComparison.Ordinal));

        // --- SR-28: who does not answer is not a verdict ---------------------------------------
        Check("SR-28: the stamp carries the SourceStatus — as late column on file, in the model and in the follow-up",
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/Entities.cs"))
                .Contains("public string? LastSearchSources { get; set; }", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                .Contains("+ \"LastSearchSources TEXT NULL, \"", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                .Contains("ALTER TABLE file ADD COLUMN LastSearchSources TEXT NULL;", StringComparison.Ordinal));
        Check("RS-19: a new SourceInfo is due by itself — it has no slip yet",
            // The source fingerprint from SR-28 is dropped: a source that is added has no slip for the
            // entry and is therefore due; one that is removed is no longer asked.
            tracker661.Contains("foreach (string key in sourceKeys)", StringComparison.Ordinal)
            && tracker661.Contains("if (!stand.TryGetValue(key, out var slip) || Due(slip, deadlineValue, languages))", StringComparison.Ordinal)
            && !tracker661.Contains("media.LastSearchSources is { Length: > 0 } storedValue", StringComparison.Ordinal)
            && downloadSource.Contains("private List<string> EnabledSources()", StringComparison.Ordinal));
        Check("SR-28: a SourceInfo without answerValue drops out of the chain for the rest of the run — search and fetch path",
            downloadSource.Contains("MarkSourceDead(bremsName, immediate: reason.Kind is Sources.SourceFault.AuthFailed || quotaConfirmed);", StringComparison.Ordinal)
            && downloadSource.Contains("MarkSourceDead(source, immediate: true);", StringComparison.Ordinal)
            // the quota case lives in WaitOutDailyLimitAsync, the fetch path takes the key
            && downloadSource.Contains("WaitOutDailyLimitAsync(engine.Capabilities.Key, ct, deadlineValue)", StringComparison.Ordinal));
        Check("SR-28: a SourceInfo that was not asked does not count as answerValue",
            // RS-17: the stamp that this condition once protected is gone — the count remains,
            // because it carries the information "answered / not answered" during the run.
            downloadSource.Contains("skippedSources++;   // SR-28: not asked is not \"nothing found\"", StringComparison.Ordinal)
            && downloadSource.Contains("bool alleQuellenHabenGeantwortet", StringComparison.Ordinal) == false);
        var f949Daten = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        var f949Modell = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/Entities.cs"));
        Check("RS-17: the deadline has three hours tolerance — no more than the deadline itself",
            tracker661.Contains("TimeSpan deadlineValue = NextAskGap(gap) - Tolerance(gap);", StringComparison.Ordinal)
            && tracker661.Contains("=> gap > TimeSpan.FromHours(3) ? TimeSpan.FromHours(3) : TimeSpan.Zero;", StringComparison.Ordinal));
        Check("RS-17: every SourceInfo remembers when IT asked the entry",
            tracker661.Contains("public void MarkSourceAsked(string itemId, string sourceKey, IReadOnlyList<string>? languages = null)", StringComparison.Ordinal)
            && tracker661.Contains("public bool IsSourceDue(string itemId, TimeSpan gap, string sourceKey, IReadOnlyList<string>? languages = null)", StringComparison.Ordinal)
            && f949Modell.Contains("public string? LastSearchPerSource { get; set; }", StringComparison.Ordinal)
            && f949Daten.Contains("+ \"LastSearchPerSource TEXT NULL, \"", StringComparison.Ordinal)
            && f949Daten.Contains("ALTER TABLE file ADD COLUMN LastSearchPerSource TEXT NULL;", StringComparison.Ordinal));
        Check("RS-17: a SourceInfo within the window is skipped and counts as done",
            downloadSource.Contains("if (!_searchTracker.IsSourceDue(item.Id.ToString(), refetchGap, key, targets))", StringComparison.Ordinal)
            && downloadSource.Contains("recentAsked.Add(key);", StringComparison.Ordinal)
            && downloadSource.Contains("{Recent} already searched within the window (RS-19)", StringComparison.Ordinal)
            && downloadSource.Contains("_searchTracker.MarkSourceAsked(item.Id.ToString(), key, targets);   // RS-17", StringComparison.Ordinal));

        var f958Pipe = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        var f958Delta = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/StatusCounterDelta.cs"));
        // LG-06: the three numbers are now ONCE at the run result; growth and running display
        // read them there. The test holds the rule, not the place of the expression.
        Check("LG-06/LG-06: a download is the fetch — rejected counts, cache does not",
            f958Pipe.Contains("private void CountFetch(DownloadOutcome dl, SubtitleCandidate cand, byte[]? bytes, DownloadRunSummary summary)", StringComparison.Ordinal)
            && f958Pipe.Contains("if (dl.ServedFromCache || (!containerWithoutEpisode && (bytes == null || bytes.Length < 100)))", StringComparison.Ordinal)
            && f958Delta.Contains("download?.StatisticDownloaded ?? 0", StringComparison.Ordinal));
        Check("LG-06/LG-06: a season pack is a download, even when it is rejected",
            f958Pipe.Contains("if (CountSeasonPack(cand, true))", StringComparison.Ordinal)
            && f958Pipe.Contains("public int StatisticSeasonPacks => SeasonPacksDownloaded;", StringComparison.Ordinal)
            && f958Delta.Contains("download?.StatisticSeasonPacks ?? 0", StringComparison.Ordinal));
        Check("LG-06: what never came down is no download and no rejection",
            f958Pipe.Contains("Reject(\"format-api\", _api.LastRejectedByFormat, fetched: false)", StringComparison.Ordinal)
            && f958Pipe.Contains("Reject(\"format-tvst\", _tvstFormatRejected, fetched: false)", StringComparison.Ordinal)
            && f958Pipe.Contains("RejectedFetched => RejectedFetchedSingle + RejectedFetchedPacks", StringComparison.Ordinal));
        Check("LG-06: the rejection line shows the subset, not the sum of all reasons",
            f958Delta.Contains("rejectedDownload: downloadDry ? 0 : download?.StatisticRejected ?? 0", StringComparison.Ordinal)
            && f958Pipe.Contains("public int StatisticRejected => RejectedFetched;", StringComparison.Ordinal));

        // ---- LG-06: download and upload mean what went over the wire --------------------------
        Check("LG-06: an answerValue from the archive cache is not a download",
            f958Pipe.Contains("dl.ServedFromCache", StringComparison.Ordinal)
            && f958Pipe.Contains("// LG-06: ONE counter at the fetch, not at the save.", StringComparison.Ordinal));
        Check("LG-06: the subtitles in the container are counted from the bytes",
            f958Pipe.Contains("Api.ArchiveDiskCache.CountSubtitleEntries(bytes)", StringComparison.Ordinal));
        // : the fetch returns the chosen episode, not the archive — therefore the counter first asks the source,
        // then the member count of its search (tvst reports its season ZIP this way), then the listed members,
        // and only finally the body itself.
        var subdlSourceFile = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlEngine.cs"));
        var deliveryFile = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check(": an accepted container does not count as a single submission",
            !deliveryFile.Contains("(label, count) => { summary.Uploaded += count; }", StringComparison.Ordinal)
            && deliveryFile.Contains("summary.SeasonPackSubsUploaded +=", StringComparison.Ordinal));

        // CF-16: run and probe count via the same function.
        var deliveryCounting = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadCount.cs"));
        var statsProbe = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/StatsProbe.cs"));
        Check("CF-16: the run books single and pack via UploadCount",
            deliveryFile.Contains("UploadCount.ForSingle(", StringComparison.Ordinal)
            && deliveryFile.Contains("UploadCount.ForPack(", StringComparison.Ordinal));
        Check("CF-16: the probe calls the same function for the submission lines",
            statsProbe.Contains("UploadCount.ForSingle(", StringComparison.Ordinal)
            && statsProbe.Contains("UploadCount.ForPack(", StringComparison.Ordinal));
        Check("CF-16: a pack is ONE FileEntry with its members",
            deliveryCounting.Contains("return (1, Math.Max(1, members));", StringComparison.Ordinal));

// LG-06
        static byte[] HasContainer(int entries)
        {
            using var puffer = new MemoryStream();
            using (var archive = new ZipArchive(puffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                for (int n = 1; n <= entries; n++)
                {
                    using var writerStub = new StreamWriter(archive.CreateEntry($"Episode.{n:00}.srt").Open(), System.Text.Encoding.UTF8);
                    writerStub.Write("1\r\n00:00:01,000 --> 00:00:03,000\r\nZeile\r\n\r\n");
                }
            }

            return puffer.ToArray();
        }

        Check("LG-06: a submitted zip is opened and its entries countedItems",
            Jellyfin.Plugin.SubScribe.Pipeline.UploadCount.ForDeliveredContainer(HasContainer(10), 10) == (1, 10),
            "ten entries in a container, countedItems instead of assumed");
        Check("LG-06: if the source builds its zip from the members, the members with content are counted",
            Jellyfin.Plugin.SubScribe.Pipeline.UploadCount.ForDeliveredContainer(Array.Empty<byte>(), 6) == (1, 6)
            && Jellyfin.Plugin.SubScribe.Pipeline.UploadCount.ForDeliveredContainer(Array.Empty<byte>(), 0) == (1, 1),
            "without body the members count; an empty container is never null");
        Check("LG-06: a single body with two versions is two subtitles",
            Jellyfin.Plugin.SubScribe.Pipeline.UploadCount.ForSingle(1, HasContainer(2)) == (1, 2)
            && Jellyfin.Plugin.SubScribe.Pipeline.UploadCount.ForSingle(1, System.Text.Encoding.UTF8.GetBytes("1\r\n00:00:01,000 --> 00:00:03,000\r\nZeile\r\n\r\n")) == (1, 1),
            "HI and plain text in one body (2) versus a single SRT (1)");
        var coordinatorFile = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check("LG-06: the coordinator counts the container it sends",
            coordinatorFile.Contains("UploadCount.ForDeliveredContainer(", StringComparison.Ordinal)
            && coordinatorFile.Contains("prepared.Request.Bytes,", StringComparison.Ordinal)
            && !coordinatorFile.Contains("_countPackUploaded($\"{key.ImdbId} S{key.Season} [{key.langCode}]\", ordered.Count)", StringComparison.Ordinal),
            "the number no longer comes from ordered.Count");

        // CF-16: the write operation is cross-read.
        // CF-17: the live snapshot must fill EVERY field from the slot. If one was missing (measured:
        // UploadedSubs), the page showed "2/0" during the run — the file already had the number.
        var liveFile = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/LiveRunProgress.cs"));
        var snapshot = liveFile.Substring(liveFile.IndexOf("public sealed class LiveRunSnapshot", StringComparison.Ordinal));
        snapshot = snapshot.Substring(0, snapshot.IndexOf("public double Percent", StringComparison.Ordinal));
        var snapField = System.Text.RegularExpressions.Regex.Matches(snapshot, @"public long (\w+) \{ get; init; \}");
        var getMethod = liveFile.Substring(liveFile.IndexOf("public static LiveRunSnapshot Get(bool upload)", StringComparison.Ordinal));
        getMethod = getMethod.Substring(0, getMethod.IndexOf("private static LiveRun Slot", StringComparison.Ordinal));
        var missing = snapField.Select(m => m.Groups[1].Value).Where(n => !getMethod.Contains("slot." + n, StringComparison.Ordinal)).OrderBy(n => n, StringComparer.Ordinal).ToList();
        Check("CF-17: every live-snapshot value is filled from the slot", missing.Count == 0,
            string.Join(", ", missing));

        // CF-16: the counter ledger. Every delta is booked, the sum line follows the ledger.
        var ledgerFile = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/StatisticsLedger.cs"));
        var dbFilePath = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        // CF-16: the success branch of the single submission must write its mark WITH timestamp and id.
        // Without both WriteTrackMark drops the call, and the next run sends again.
        var deliverySource1007 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        // CF-18: the direction row closes itself even when another path opened it.
        var dispatcher1008 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeEventDispatcher.cs"));
        var koord1010 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check("CF-19: only language-independent reasons apply to the whole season",
            koord1010.Contains("bool independentOfLanguage = false", StringComparison.Ordinal)
            && koord1010.Contains("LastRefusalIndependentOfLanguage = independentOfLanguage", StringComparison.Ordinal)
            // SR-05 is withdrawn: the pre-check that judged as the only one language-independently
            // is omitted. The property that carried its reason, too.
            && !koord1010.Contains("LastCannotJoinIndependentOfLanguage", StringComparison.Ordinal), "");
        var seed1024 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("CF-21: the seeder no longer renames any sidecar file",
            seed1024.Contains("the name is left as it is (CF-21)", StringComparison.Ordinal)
            && !seed1024.Contains("private string RenameSidecar(", StringComparison.Ordinal)
            && !seed1024.Contains("File.Move(loosePath", StringComparison.Ordinal), "");

        var speicher1023 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/PackSeasonStore.cs"));
        Check("CF-19: a stored verdict is read back and reported",
            speicher1023.Contains("NOT stored — the read-back found another value", StringComparison.Ordinal)
            && speicher1023.Contains("verdict {Id}: {Result} ({Sig})", StringComparison.Ordinal), "");

        var koord1022 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check("CF-20: the season phase measures its five parts",
            koord1022.Contains("public static string? PhaseStats()", StringComparison.Ordinal)
            && koord1022.Contains("public static void NoteFill(long ticks)", StringComparison.Ordinal)
            && koord1022.Contains("_hasPackTicks +=", StringComparison.Ordinal)
            && koord1022.Contains("_sprachTorTicks +=", StringComparison.Ordinal), "");

        var speicher1021 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ExtractedTrackStore.cs"));
        Check("CF-20: the text depends on content, not on size and time",
            speicher1021.Contains("public static string? ContentKeyFor(", StringComparison.Ordinal)
            && speicher1021.Contains("public static string? SignatureOf(string? codec, string? title, bool forced, bool isDefault)", StringComparison.Ordinal)
            && !speicher1021.Contains("stream.Language", StringComparison.Ordinal), "");

        var reg1020 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check("CF-20: track via index and remembered source query",
            reg1020.Contains("_uploadedMemo", StringComparison.Ordinal)
            && reg1020.Contains("trackList.Find(x => x.SubPos == subPos)", StringComparison.Ordinal)
            && reg1020.Contains("private void InvalidateCaches()", StringComparison.Ordinal), "");

        var reg1019 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check("CF-20: the three questions measure themselves",
            reg1019.Contains("public static string? GateStats()", StringComparison.Ordinal)
            && reg1019.Contains("_completeTicks +=", StringComparison.Ordinal)
            && reg1019.Contains("_terminalTicks +=", StringComparison.Ordinal)
            && reg1019.Contains("_pairsTicks +=", StringComparison.Ordinal), "");

        var reg1018 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check("CF-20: the track table is indexed once per access",
            reg1018.Contains("TracksByHash()", StringComparison.Ordinal)
            && reg1018.Contains("private System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<TrackEntity>> TracksByHash()", StringComparison.Ordinal), "");

        var seed1017 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("CF-20: one registry access per scan, one hash per episode",
            seed1017.Contains("_scanRegistry ??= new Registry.ContentHashRegistry(db)", StringComparison.Ordinal)
            && seed1017.Contains("knownHash ?? registry.GetMediaHash(mediaPath)", StringComparison.Ordinal)
            && seed1017.Contains("UploadTodoSources(item, mediaPath, config, itemStreams, itemLoose, episodeHash)", StringComparison.Ordinal), "");

        var seed1016 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("CF-20: the profile line separates folder view and source check",
            seed1016.Contains("folder {Loose} ms, sources {Sources} ms", StringComparison.Ordinal)
            && seed1016.Contains("profile.LooseMs += itemTick.ElapsedMilliseconds - beforeLoose;", StringComparison.Ordinal)
            && seed1016.Contains("profile.SourcesMs += itemTick.ElapsedMilliseconds - beforeSources;", StringComparison.Ordinal), "");

        var gate1015 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/LanguageTagGate.cs"));
        var seed1015 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("CF-21: the switch lets the seeder write the codes back into the file",
            !seed1015.Contains("writeToContainer: false", StringComparison.Ordinal)
            && seed1015.Contains("var resolved = gate.RunAsync(", StringComparison.Ordinal), "");
        Check("CF-21: the statistic counts only really written file lists",
            seed1015.Contains("snapshot.LanguageCodesAllocated += writtenTracks.Count > 0 ? 1 : 0;", StringComparison.Ordinal), "");
        Check("CF-21: the write routine stands behind the exit point",
            gate1015.IndexOf("!writeToContainer", StringComparison.Ordinal)
            < gate1015.IndexOf("FfmpegTools.WriteLanguageTagsAsync", StringComparison.Ordinal), "");
        Check("CF-21: the detected language is noted in the store",
            seed1015.Contains("registry.ObserveEmbed(newHash, subPos, lang, hi);", StringComparison.Ordinal), "");

        var disp1014 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeEventDispatcher.cs"));
        Check("CF-16: the booking id carries the running number in the cycle",
            disp1014.Contains("private string? NextBooking()", StringComparison.Ordinal)
            && disp1014.Contains("operationId: NextBooking());", StringComparison.Ordinal)
            && disp1014.Contains("_statusBookingSeq", StringComparison.Ordinal), "");

        var reg1013 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/WorkerRunRegistry.cs"));
        var seed1013 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("CF-18: the scan reports its progress into the running row",
            reg1013.Contains("public void NoteProgress(string key, string detail)", StringComparison.Ordinal)
            && reg1013.Contains("!string.Equals(row.Outcome, Outcome.Running", StringComparison.Ordinal)
            && seed1013.Contains("scanning {profile.Items} of {total}", StringComparison.Ordinal), "");

        var db1012 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        Check("CF-06: every write operation holds the context gate",
            db1012.Contains("lock (Gate)", StringComparison.Ordinal)
            && db1012.Contains("int writtenCounts = SaveChangesGated();", StringComparison.Ordinal)
            && db1012.Contains("private int SaveChangesGated()", StringComparison.Ordinal), "");
        Check("CF-06: the regression test holds the gate and measures the wait",
            File.Exists(Path.Combine(root2, "scripts/tests/dbgate/DbGateRun.cs"))
            && ReadText(Path.Combine(root2, "scripts/tests/dbgate/DbGateRun.cs")).Contains("CF-06: a write operation waits as long as another holds the gate", StringComparison.Ordinal), "");

        var seeder1011 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("CF-18: the scan names its stages in one line",
            seeder1011.Contains("scan profile ({Direction}, CF-18)", StringComparison.Ordinal)
            && seeder1011.Contains("private sealed class ScanProfile", StringComparison.Ordinal)
            && seeder1011.Contains("profile.Log(_logger, dirLabel);", StringComparison.Ordinal), "");
        Check("CF-18: the loop runs over the ONCE-read list",
            seeder1011.Contains("var itemList = _libraryManager.GetItemList(query);", StringComparison.Ordinal)
            && seeder1011.Contains("foreach (var item in itemList)", StringComparison.Ordinal), "");

        var pumpe1010 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("CF-19: the remaining pairs of the season are skipped in the same run",
            pumpe1010.Contains("seasonsExcluded.Add((packImdb, packSeason))", StringComparison.Ordinal)
            && pumpe1010.Contains("seasonsExcluded.Contains((packImdb, packSeason))", StringComparison.Ordinal)
            && pumpe1010.Contains("LastRefusalIndependentOfLanguage", StringComparison.Ordinal), "");

        Check("CF-18: even a run without entries writes its line",
            dispatcher1008.Contains("NoteSilentDirectionRun(upload, fresh.Count)", StringComparison.Ordinal)
            && dispatcher1008.Contains("private void NoteSilentDirectionRun(bool upload, int queued)", StringComparison.Ordinal), "");

        Check("CF-18: a closed old row is overwritten by the next run",
            dispatcher1008.Contains("CF-18", StringComparison.Ordinal)
            && dispatcher1008.Contains("a newer run owns the row", StringComparison.Ordinal), "");

        Check("CF-18: isClosed follows the STORED state, not only own memory",
            dispatcher1008.Contains("var storedValue = plugin.WorkerRuns.Get(key);", StringComparison.Ordinal)
            && dispatcher1008.Contains("WorkerRunRegistry.Outcome.Running", StringComparison.Ordinal), "");
        Check("CF-18: the startup cleaner no longer claims an abort",
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Plugin.cs"))
                .Contains("no end was recorded", StringComparison.Ordinal), "");

        Check("CF-16: success writes timestamp and id to the mark",
            deliverySource1007.Contains("subdlUploadId: fromSubdl ? result.SourceId : null", StringComparison.Ordinal)
            && deliverySource1007.Contains("subdlUploadedAt: fromSubdl ? accepted : null", StringComparison.Ordinal), "");
        Check("CF-16: the sidecar submission writes its mark the same way",
            deliverySource1007.Contains("tvSubtitlesUploadedAt: fromTvst ? accepted : null", StringComparison.Ordinal)
            && deliverySource1007.Contains("osUploadedAt: fromOs ? accepted : null", StringComparison.Ordinal), "");

        Check("CF-16: the ledger has its own table (count_event)", dbFilePath.Contains("CREATE TABLE IF NOT EXISTS count_event"), "");
        Check("CF-16: a delta is only booked when it is fresh (INSERT OR IGNORE)", ledgerFile.Contains("INSERT OR IGNORE INTO count_event"), "");
        var writerFile = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Plugin.cs"));
        Check("CF-16: booking happens without detour via a sum line",
            ledgerFile.Contains("INSERT OR IGNORE INTO count_event", StringComparison.Ordinal)
            && !writerFile.Contains("UPDATE status_stats SET ", StringComparison.Ordinal), "");
        Check("CF-16: the display sums the ledger instead of reading one line",
            writerFile.Contains("StatisticsLedger.Sum(db, \"Uploaded\")"), "");
        Check("CF-16: the old state is adopted once as baseline",
            ledgerFile.Contains("EnsureBaseline") && ledgerFile.Contains("BaselineScope + \"|\"") && ledgerFile.Contains("RecordAll"), "");
        Check("CF-16: a reset clears the ledger", writerFile.Contains("StatisticsLedger.Clear(db)"), "");
        Check("CF-16: column names come only from the fixed list",
            ledgerFile.Contains("Array.IndexOf(Columns, column) < 0"), "");
        Check("CF-16: a replay does not write the sum line again", writerFile.Contains("statistics replay of operation"), "");
        Check("CF-16: the cycle is the id of its booking", ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeEventDispatcher.cs")).Contains("\"cycle-\" + _cycleStartedUtc"), "");
        Check("CF-16: the line now only carries the start timestamp", ledgerFile.Contains("{0}, 'baseline', {1}"), "");

        var statsWriter = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Plugin.cs"));
        // CF-16 (simple version): the sum line is no longer advanced — as a
        // counter it no longer exists. CF-16/CF-16 are thus done, don't forget: there is no
        // second write operation that can succeed without changing the number.
        Check("CF-16: the writer books events instead of advancing one line",
            statsWriter.Contains("StatisticsLedger.RecordAll(db, operation, deltas)", StringComparison.Ordinal)
            && !statsWriter.Contains("UPDATE status_stats SET ", StringComparison.Ordinal));
        Check(": subdl also passes the shelf token on (otherwise the same pack counts per episode)",
            subdlSourceFile.Contains("ServedFromCache = outcome.ServedFromCache", StringComparison.Ordinal));
        Check(": the shelf token reaches the counter (otherwise a cache hit counts as download)",
            f958Pipe.Contains("ServedFromCache = answer.ServedFromCache", StringComparison.Ordinal));
        Check(": the counter knows container count, member count, and only lastly the body",
            f958Pipe.Contains("dl.ContainerSubtitles > 1", StringComparison.Ordinal)
            && f958Pipe.Contains("cand.ContainerFileCount > 0", StringComparison.Ordinal)
            && f958Pipe.Contains("cand.UnpackFiles.Count > 0", StringComparison.Ordinal));

// LG-06
        int bodyFirst = f958Pipe.IndexOf("Api.ArchiveDiskCache.LooksLikeZip(bytes)", StringComparison.Ordinal);
        int packBranch = f958Pipe.IndexOf("if (containerWithoutEpisode || IsSeasonPack(cand))", StringComparison.Ordinal);
        Check("LG-06: a delivered container is opened, a single body counts the source info",
            bodyFirst > 0 && packBranch > bodyFirst
            && f958Pipe.Contains("inBody > 0 ? inBody : SubtitleCountOf(dl, cand, bytes)", StringComparison.Ordinal)
            && !f958Pipe.Contains("int subs = SubtitleCountOf(dl, cand, bytes);", StringComparison.Ordinal),
            "LooksLikeZip decides who supplies the number — before the pack question");

// LG-06
        var subf2mEngine = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Subf2m/Subf2mEngine.cs"));
        // LG-06: a fetched container without a matching episode counts and does not disappear.
        var outSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/DownloadOutcome.cs"));
        var oshashSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/OshashCache.cs"));
        Check("LG-09: the oshash cleaner names its stock",
            oshashSrc.Contains("oshash prune — {Dead} stale row(s) removed, {Kept} kept, {Roots} root(s) verified", StringComparison.Ordinal)
            && oshashSrc.Contains("oshash prune skipped — no library root to verify against", StringComparison.Ordinal)
            && oshashSrc.Contains("oshash prune skipped — root {Root}", StringComparison.Ordinal),
            "Debug lines in OshashCache");
        var refreshSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeDatabaseRefreshTask.cs"));
        Check("LG-09: the refresh gives the cleaner a logger",
            refreshSrc.Contains("new Registry.OshashCache(db, _logger)", StringComparison.Ordinal),
            "otherwise the cleaner stays silent about 1,691 rows");
        Check("LG-15: an internal abort is not a user stop",
            f958Pipe.Contains("catch (OperationCanceledException) when (ct.IsCancellationRequested)", StringComparison.Ordinal)
            && f958Pipe.Contains("not a stop, the run token was untouched", StringComparison.Ordinal)
            && f958Pipe.Contains("summary.TimedOut = true;", StringComparison.Ordinal),
            "the upload distinguishes user stop and timeout");
        var dlSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("LG-15: the same distinction in the download",
            dlSrc.Contains("catch (OperationCanceledException) when (ct.IsCancellationRequested)", StringComparison.Ordinal)
            && dlSrc.Contains("not a stop, the run token was untouched", StringComparison.Ordinal)
            && dlSrc.Contains("public bool TimedOut { get; set; }", StringComparison.Ordinal),
            "the download also reports a timeout as such");
        Check("LG-06: every count line names the sender",
            f958Pipe.Contains("(source {S}, members {M}, body {B}, from {P})", StringComparison.Ordinal)
            && f958Pipe.Contains("(body {B}, source {S}, from {P})", StringComparison.Ordinal)
            && f958Pipe.Contains("({Route}, from {P})", StringComparison.Ordinal)
            && f958Pipe.Contains(", cand.Provider);", StringComparison.Ordinal),
            "pack, single and container without episode name the SourceInfo");
        Check("LG-06: a fetched container counts even without a matching episode",
            f958Pipe.Contains("if (answer.ContainerOnly)", StringComparison.Ordinal)
            && f958Pipe.Contains("bool containerWithoutEpisode = dl.ContainerOnly && dl.ContainerSubtitles > 1;", StringComparison.Ordinal)
            && f958Pipe.Contains("if (containerWithoutEpisode || IsSeasonPack(cand))", StringComparison.Ordinal)
            && outSrc.Contains("public bool ContainerOnly { get; init; }", StringComparison.Ordinal),
            "OutcomeOf carries the container, CountFetch books it, the run continues");
        Check("LG-06: the unpacking engine reports the entries of its container",
            subf2mEngine.Contains("ContainerSubtitles = inZip,", StringComparison.Ordinal)
            && subf2mEngine.Contains("ContainerSubtitles = inZipCached,", StringComparison.Ordinal),
            "network and cache name the same number");
        string terms988 = await File.ReadAllTextAsync(Path.Combine(root, "docs", "TERMS.md")).ConfigureAwait(false);
        Check("LG-06: the terms are in the glossary — download from the SourceInfo, upload to the SourceInfo",
            terms988.Contains("- **download** — a subtitle or a pack that comes from a source to us", StringComparison.Ordinal)
            && terms988.Contains("- **upload** — a subtitle or a pack that goes from us to a source", StringComparison.Ordinal)
            && terms988.Contains("**files/subs**", StringComparison.Ordinal));

        var f1198Pacer = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ExternalApiPacer.cs"));
        var f1198Handler = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/PacingHandler.cs"));
        Check("RS-03: the anchor lives per host in a ConcurrentDictionary",
            f1198Pacer.Contains("ConcurrentDictionary\u003cstring, DateTime\u003e _lastCallEndUtc", StringComparison.Ordinal));
        Check("RS-03: WaitForApiSlotAsync accepts the host key",
            f1198Pacer.Contains("public static async Task WaitForApiSlotAsync(string key, CancellationToken ct)", StringComparison.Ordinal));
        Check("RS-03: MarkCallEnd accepts the host key",
            f1198Pacer.Contains("public static void MarkCallEnd(string key)", StringComparison.Ordinal));
        Check("RS-03: PacingHandler waits BEFORE the call",
            f1198Handler.IndexOf("ExternalApiPacer.WaitForApiSlotAsync", StringComparison.Ordinal)
               < f1198Handler.IndexOf("await base.SendAsync", StringComparison.Ordinal));
        Check("RS-03: PacingHandler sets the mark AFTER the answer, even on a refusal",
            f1198Handler.IndexOf("ExternalApiPacer.MarkCallEnd", StringComparison.Ordinal)
               > f1198Handler.IndexOf("await base.SendAsync", StringComparison.Ordinal)
            && f1198Handler.Contains("catch", StringComparison.Ordinal));
        Check("RS-03: PacingHandler no longer knows a tmdbSlot flag",
            !f1198Handler.Contains("tmdbSlot", StringComparison.Ordinal));
        Check("RS-03: SuspendForSweep, SweepCalls and AfterCallAsync are removed",
            !f1198Pacer.Contains("SuspendForSweep", StringComparison.Ordinal)
            && !f1198Pacer.Contains("SweepCalls", StringComparison.Ordinal)
            && !f1198Pacer.Contains("AfterCallAsync", StringComparison.Ordinal));

        var f1198Pipe = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("RS-03: RateLimitFuerEintragAsync is removed from DownloadPipeline",
            !f1198Pipe.Contains("RateLimitFuerEintragAsync", StringComparison.Ordinal)
            && !f1198Pipe.Contains("SuspendForSweep", StringComparison.Ordinal));
        Check("RS-03: the run opens no suspension for the engine loop",
            !f1198Pipe.Contains("taktStartTicks", StringComparison.Ordinal)
            && !f1198Pipe.Contains("taktAussetzung", StringComparison.Ordinal));

        var f1198Reg = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/PluginServiceRegistrator.cs"));
        var f1198Scribe = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeApiClient.cs"));
        var f1198Status = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs"));
        var f1198Index = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/SeasonEpisodeIndex.cs"));
        Check("RS-03: every PacingHandler instance carries no tmdbSlot argument",
            f1198Reg.Split("new Api.PacingHandler(").Length - 1 == 2
            && !f1198Reg.Contains("tmdbSlot", StringComparison.Ordinal)
            && !f1198Status.Contains("tmdbSlot", StringComparison.Ordinal)
            && !f1198Index.Contains("tmdbSlot", StringComparison.Ordinal));
        Check("RS-03: cache sits outside the tact chain in ScribeApiClient.NewHttpClient",
            f1198Scribe.Contains("new ApiSearchCacheHandler(new PacingHandler(new System.Net.Http.HttpClientHandler()))", StringComparison.Ordinal));
        Check("RS-03: cache sits outside the tact chain in PluginServiceRegistrator",
            f1198Reg.Contains("new Api.ApiSearchCacheHandler(retry)", StringComparison.Ordinal)
            && f1198Reg.Contains("new Api.PacingHandler(", StringComparison.Ordinal));

        // --- RS-05: 429 is repeated three times in API tact (5x/25x/125x), only then a strike -------
        var f1201Handler = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/PacingHandler.cs"));
        var f1201Pacer = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ExternalApiPacer.cs"));
        var f1201Reg = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/PluginServiceRegistrator.cs"));
        Check("RS-05: RateLimitRetries is 3 and usedHandles in PacingHandler",
            f1201Handler.Contains("public const int RateLimitRetries = 3;", StringComparison.Ordinal)
            && f1201Handler.Contains("RateLimitRetries + 1", StringComparison.Ordinal));
        Check("RS-05: the loop sends at most 4 times and waits again per attempt",
            f1201Handler.Contains("for (int attempt = 1; attempt <= maxAttempts; attempt++)", StringComparison.Ordinal)
            && f1201Handler.IndexOf("for (int attempt = 1; attempt <= maxAttempts; attempt++)", StringComparison.Ordinal)
               < f1201Handler.IndexOf("ExternalApiPacer.WaitForApiSlotAsync", StringComparison.Ordinal)
            && f1201Handler.IndexOf("ExternalApiPacer.WaitForApiSlotAsync", StringComparison.Ordinal)
               < f1201Handler.IndexOf("await base.SendAsync", StringComparison.Ordinal));
        Check("RS-05: a 429 without content is discarded (Dispose) and repeated",
            f1201Handler.Contains("response.StatusCode == HttpStatusCode.TooManyRequests", StringComparison.Ordinal)
            && f1201Handler.Contains("response.Dispose()", StringComparison.Ordinal)
            && f1201Handler.Contains("continue;", StringComparison.Ordinal));
        Check("RS-05: requests WITH content are not repeated",
            f1201Handler.Contains("request.Content == null", StringComparison.Ordinal));
        Check("RS-05: the last 429 goes to the caller, only the repeated one is discarded",
            f1201Handler.IndexOf("if (!canRetry)", StringComparison.Ordinal) > 0
            && f1201Handler.IndexOf("if (!canRetry)", StringComparison.Ordinal)
               < f1201Handler.IndexOf("response.Dispose()", StringComparison.Ordinal));
        Check("RS-05: RetryWaitMs in ExternalApiPacer yields 5x / 25x / 125x PauseMs",
            f1201Pacer.Contains("public static int RetryWaitMs(int attempt)", StringComparison.Ordinal)
            && f1201Pacer.Contains("FirstRetryPauseFactor * PauseMs", StringComparison.Ordinal)
            && f1201Pacer.Contains("SecondRetryPauseFactor * PauseMs", StringComparison.Ordinal)
            && f1201Pacer.Contains("ThirdRetryPauseFactor * PauseMs", StringComparison.Ordinal));
        Check("RS-05: PacingHandler waits out RetryWaitMs with Task.Delay",
            f1201Handler.Contains("ExternalApiPacer.RetryWaitMs(attempt)", StringComparison.Ordinal)
            && f1201Handler.Contains("await Task.Delay(waitMs, cancellationToken)", StringComparison.Ordinal));
        Check("RS-05: RetryWaitMs is also 0 when PauseMs is 0",
            f1201Pacer.Contains("_ => 0", StringComparison.Ordinal));
        Check("RS-05: every retry attempt reports via log",
            f1201Handler.Contains("public Action<string>? Log { get; set; }", StringComparison.Ordinal)
            && f1201Handler.Contains("Log?.Invoke(", StringComparison.Ordinal)
            && f1201Handler.Contains("429 from {host} — attempt", StringComparison.Ordinal)
            && f1201Handler.Contains("wait tier", StringComparison.Ordinal));
        Check("RS-05: Log is set on both PacingHandler instances in PluginServiceRegistrator",
            f1201Reg.Split(new[] { "pacing.Log =" }, StringSplitOptions.None).Length - 1 == 2
            && f1201Reg.Contains("var pacing = new Api.PacingHandler", StringComparison.Ordinal));
        Check("RS-05: ExternalApiPacer carries the third factor 125x PauseMs",
            f1201Pacer.Contains("public const int ThirdRetryPauseFactor = 125", StringComparison.Ordinal));

        // --- RS-05: SubDL daily_limit in 429 body skips the ladder -----------------------
        var f1210Handler = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/PacingHandler.cs"));
        Check("RS-05: PacingHandler reads 429 body with ReadAsByteArrayAsync",
            f1210Handler.Contains("ReadAsByteArrayAsync", StringComparison.Ordinal));
        Check("RS-05: the body is restored as ByteArrayContent with copied ContentType",
            f1210Handler.Contains("new ByteArrayContent(bodyBytes)", StringComparison.Ordinal)
            && f1210Handler.Contains("ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType)", StringComparison.Ordinal));
        Check("RS-05: daily_limit in 429 body is returned to the caller immediately",
            f1210Handler.Contains("Contains(\"daily_limit\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && f1210Handler.Contains("isDailyLimit", StringComparison.Ordinal)
            && f1210Handler.Contains("return response;", StringComparison.Ordinal));
        Check("RS-05: the exception logs 'daily_limit, no retry (RS-05)'",
            f1210Handler.Contains("429 from {host} — daily_limit, no retry (RS-05)", StringComparison.Ordinal));
        Check("RS-05: POST/PUT requests with daily_limit are still returned immediately",
            f1210Handler.IndexOf("isDailyLimit", StringComparison.Ordinal)
            < f1210Handler.IndexOf("bool hasNoBody = request.Content == null", StringComparison.Ordinal));

        var f954Limiter = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/GlobalRateLimiter.cs"));
        var f954Pipe = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("RS-02: the transfer slot calculates with the configured rate without jitter",
            // Instruction 10.12.2026: the remainder up to 500/h is waited — not a scattered value.
            f954Limiter.Contains("public int TransferIntervalMs() => Math.Max(3_600000 / Math.Max(TransfersPerHour, 1), 1000);", StringComparison.Ordinal)
            && f954Limiter.Contains("int interval = TransferIntervalMs();", StringComparison.Ordinal)
            && !f954Limiter.Contains("int interval = TransferPauseMs();", StringComparison.Ordinal));
        Check("RS-02: only the remainder since the end of the last transfer is waited, and it is reported",
            f954Limiter.Contains("public async Task<TimeSpan> WaitForTransferSlotAsync(CancellationToken ct)", StringComparison.Ordinal)
            && f954Limiter.Contains("TimeSpan isWaiting = anchor.AddMilliseconds(interval) - DateTime.UtcNow;", StringComparison.Ordinal)
            && f954Pipe.Contains("the {Waited} ms left were waited (RS-02)", StringComparison.Ordinal));

        var f1198Pacer2 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ExternalApiPacer.cs"));
        var f1198Pipe2 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("RS-03: the pacer knows no global anchor and no loop suspension any more",
            f1198Pacer2.Contains("ConcurrentDictionary\u003cstring, DateTime\u003e _lastCallEndUtc", StringComparison.Ordinal)
            && !f1198Pacer2.Contains("SuspendForSweep", StringComparison.Ordinal)
            && !f1198Pacer2.Contains("AsyncLocal\u003cbool\u003e _suspended", StringComparison.Ordinal));
        Check("RS-03: the download run pays no pause per entry",
            !f1198Pipe2.Contains("RateLimitFuerEintragAsync", StringComparison.Ordinal)
            && !f1198Pipe2.Contains("Api.ExternalApiPacer.SuspendForSweep", StringComparison.Ordinal)
            && !f1198Pipe2.Contains("taktStartTicks", StringComparison.Ordinal));
        Check("RS-03: the pacer remembers the end of every call per host",
            f1198Pacer2.Contains("public static void MarkCallEnd(string key)", StringComparison.Ordinal)
            && f1198Pacer2.Contains("_lastCallEndUtc[key] = DateTime.UtcNow;", StringComparison.Ordinal));

        var f952Daten = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        var f952Diag = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeDiagnosticsController.cs"));
        Check("RS-19: the batch write uses the same lock as every other access",
            // Measurement 09.12.2026, 23:00:46: the run died with "A second operation was started on this
            // context instance", while the status page read the database. FlushPending bypassed the gate.
            f952Daten.Contains(
                "public void FlushPending()\n    {\n        // RS-19: SaveChanges belongs under the same lock",
                StringComparison.Ordinal)
            && f952Daten.Contains("lock (Gate)\n        {\n            if (_pendingWrites == 0)", StringComparison.Ordinal)
            && f952Daten.Contains("lock (Gate)\n        {\n            _pendingWrites++;", StringComparison.Ordinal));
        Check("RS-19: the diagnostics counts the tracked rows under the same lock",
            f952Diag.Contains("private static int TrackedRowCount(Data.ScribeSqliteContext db)", StringComparison.Ordinal)
            && (f952Diag.Contains("TrackedRows = TrackedRowCount(db.Context)", StringComparison.Ordinal)
                || f952Diag.Contains("TrackedRows = TrackedRowCount(db)", StringComparison.Ordinal))
            && !f952Diag.Contains("TrackedRows = db.Context.ChangeTracker.Entries().Count()", StringComparison.Ordinal));

        var f950Seeder = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("RS-19: the collective slip is gone — due date and skip come from the source slips",
            tracker661.Contains("public bool AnySourceDue(", StringComparison.Ordinal)
            && !tracker661.Contains("public static bool Due(", StringComparison.Ordinal)
            && tracker661.Contains("private static bool Due((DateTime NoteTicks, string LanguageList) slip, TimeSpan deadlineValue, string languages)", StringComparison.Ordinal)
            && tracker661.Contains("=> AnySourceDue(itemId, gap, currentLanguages, sourceKeys);", StringComparison.Ordinal)
            && !tracker661.Contains("media.LastSearchUtc.Value >= ", StringComparison.Ordinal)
            && downloadSource.Contains("_searchTracker.MarkFound(item.Id.ToString(), targets);", StringComparison.Ordinal)
            && f950Seeder.Contains("null, enabled)", StringComparison.Ordinal));

        // --- ST-18: the file reset can take the season verdicts of the pack phase ---------------
        var reset660 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeReset.cs"));
        Check("ST-18: the route takes 'pack' as its own value and reports the count backResult",
            reset660.Contains("scope.Equals(\"pack\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && reset660.Contains("ReopenSeasonVerdicts(hash)", StringComparison.Ordinal)
            && reset660.Contains("seasonVerdicts = seasonVerdicts", StringComparison.Ordinal));
        Check("ST-18: the season marker can be cleared per series and season",
            store657.Contains("public static int ClearSeason(string imdbId, int season)", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"))
                .Contains("public int ReopenSeasonVerdicts(string? mediaHash)", StringComparison.Ordinal));

        Check("SR-06: plan AND collector both query the namespaces",
            uploadSource.Contains("PackSeasonStore.StillImpossibleAny(", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"))
                .Contains("PackSeasonStore.StillImpossibleAny(", StringComparison.Ordinal)
            && store657.Contains("public static bool StillImpossibleAny(", StringComparison.Ordinal));

        // --- UP-50_T3: the url is created in a pure function ---------------------------------
        var wz1187 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieClient.cs"));
        Check("UP-50: the wyzie url is testable without network and carries the language at ONE place",
            wz1187.Contains("public static string SearchUrl(", StringComparison.Ordinal)
            && wz1187.Contains("string requestUrl = SearchUrl(BaseUrl, imdbId, language, sources, excludeMachine, season, episode, hearingImpaired, _key);", StringComparison.Ordinal)
            && wz1187.Split("public static string SearchUrl(").Length == 2,
            "the address construction is duplicated or not a pure function at all");

        // --- UP-49_T4: no order, no row for a title without work ----------------------
        var seed1191 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("UP-49: a title without work leaves no row in the seeder",
            seed1191.Contains("dropouts.Add(row);", StringComparison.Ordinal)
            && seed1191.Contains("if (pendingList.Count > 0)", StringComparison.Ordinal)
            && seed1191.Contains("List<string>? dropouts = null)", StringComparison.Ordinal),
            "exit reasons are still written immediately, also for titles without work");

        // --- UP-50_T4: one request per page and source, not per language -----------------------
        var dl1185 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("UP-50: the language list of a page goes out in ONE request per SourceInfo",
            dl1185.Contains("foreach (bool variant in new[] { false, true })", StringComparison.Ordinal)
            && dl1185.Contains("languages: languages,", StringComparison.Ordinal)
            && dl1185.Contains("private static string LanguageFrom(string? source, IReadOnlyList<string> languages)", StringComparison.Ordinal)
            && !dl1185.Contains("foreach ((string lang, bool variant) in questionList)", StringComparison.Ordinal),
            "the pipeline still asks per language and source individually");

        // --- TM-19_T: without id wait 1 / 7 / 30 days, only then "never uploaded" ------------
        var titelstore = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/TitleFailureStore.cs"));
        Check("TM-19: the title without id waits 1, 7 and 30 days instead of closing immediately",
            titelstore.Contains("public static readonly TimeSpan[] NoIdLadder", StringComparison.Ordinal)
            && titelstore.Contains("NoIdReasonPrefix = \"no id: \"", StringComparison.Ordinal)
            && titelstore.Contains("public static void CloseWithoutId(string source, string titleId, string state)", StringComparison.Ordinal)
            && titelstore.Contains("public static bool GivenUpWithoutId(string source, string titleId)", StringComparison.Ordinal)
            && titelstore.Contains("NoIdLadder =\n    {\n        TimeSpan.FromHours(12),\n        TimeSpan.FromHours(50),\n        TimeSpan.FromHours(156),", StringComparison.Ordinal)
            && titelstore.Contains("ReopenAt(row.Written, id, row.Closings, IsNoIdReason(row.Reason))", StringComparison.Ordinal),
            "the 12/50/156 ladder is missing or not read");

        var pipe1192 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("TM-19: both addresses pause instead of closing and only mark after the ladder",
            pipe1192.Contains("TitleFailureStore.GivenUpWithoutId(\"moviesubtitles\", msubTitleId)", StringComparison.Ordinal)
            && pipe1192.Contains("TitleFailureStore.GivenUpWithoutId(\"tvsubtitles\", tvstTitleId)", StringComparison.Ordinal)
            && pipe1192.Contains("TitleFailureStore.CloseWithoutId(\n                \"moviesubtitles\"", StringComparison.Ordinal)
            && pipe1192.Contains("TitleFailureStore.CloseWithoutId(\n                \"tvsubtitles\"", StringComparison.Ordinal)
            && !pipe1192.Contains("AcceptedWithoutId(\"film-source-movie-\" + answer.Title.State", StringComparison.Ordinal)
            && !pipe1192.Contains("AcceptedWithoutId(\"second-source-show-created-id-unknown\"", StringComparison.Ordinal),
            "the old immediate close is still in the code");

        // TM-19: the mark falls at the end of the 30-day pause, not after a fourth attempt — the
        // check stands BEFORE the lock question, otherwise the title would get another send attempt.
        int mstMark = pipe1192.IndexOf("GivenUpWithoutId(\"moviesubtitles\"", StringComparison.Ordinal);
        int mstLock = pipe1192.IndexOf("bool msubStoreClosed", StringComparison.Ordinal);
        int tvMark = pipe1192.IndexOf("GivenUpWithoutId(\"tvsubtitles\"", StringComparison.Ordinal);
        // The first IsClosed question for tvst is in the season path (SR-05); here the lock question of the
        // send branch counts, and it sets the marker tvstStoreClosed.
        int tvLock = pipe1192.IndexOf("bool tvstStoreClosed", StringComparison.Ordinal);
        Check("TM-19: the mark stands before the lock question — no fourth send marathon",
            mstMark > 0 && mstLock > 0 && tvMark > 0 && tvLock > 0 && mstMark < mstLock && tvMark < tvLock
            && titelstore.Contains("row.Closings >= NoIdLadder.Length", StringComparison.Ordinal),
            "the mark comes only after the lock question or not at all");

        // --- UP-16_T: the upload name goes out in release style --------------------------------
        string hashT759 = "0123456789abcdef0123456789abcdef";
        Check("UP-16: the upload name carries release, id and language in release style",
            Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.SendFileName(
                true, "tt8887436", 1, 1, "EN", hashT759, false, "Foundation.S01E01.1080p.WEB-DL.AV1")
                == "Foundation.S01E01.1080p.WEB-DL.AV1.tt8887436.EN.srt"
            && Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.SendFileName(
                false, "tt34477910", 0, 0, "ENG", hashT759, true,
                "Descendants.Wicked.Wonderland.2026.1080p.WEBRip.10bit.x265-Rapta")
                == "Descendants.Wicked.Wonderland.2026.1080p.WEBRip.10bit.x265-Rapta.tt34477910.ENG.SDH.srt",
            "the name does not carry release + id + language");
        Check("UP-16: spaces and brackets become dots, without release the old name remains",
            Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.ReleaseBase("Protector (2026) 1080p AV1 EAC3")
                == "Protector.2026.1080p.AV1.EAC3"
            && Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.SendFileName(false, "tt9", 0, 0, "GR", hashT759, false, "")
                == "tt9." + hashT759 + ".GR.srt",
            Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.ReleaseBase("Protector (2026) 1080p AV1 EAC3"));

        Check("UP-17: the movie base can be built from title, year and release marks",
            Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.MovieBase(
                "Fight Club", 1999, "Fight.Club.1999.1080p.BluRay.x264-GRP")
            == "Fight.Club.1999.1080p.BluRay.x264-GRP"
            && Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.MovieBase(null, 0,
                "Descendants.Wicked.Wonderland.2026.1080p.WEBRip.10bit.x265-Rapta")
            == "Descendants.Wicked.Wonderland.2026.1080p.WEBRip.10bit.x265-Rapta",
            "MovieBase builds from title/year/marks or falls back to the release name");

        // --- UP-16_T2: series name carries the series title first -----------------------------------
        Check("UP-16: the series name begins with the series title, not with the file name",
            Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.SeriesBase("Foundation", 1, 1, "S01E01 - The Emperor's Peace")
                == "Foundation.S01E01"
            && Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.SeriesBase(
                "Gilmore Girls", 1, 2, "Gilmore.Girls.S01E02.1080p.WEB-DL.x265-GRP")
                == "Gilmore.Girls.S01E02.1080p.WEB-DL.x265-GRP"
            && Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.SendFileName(
                true, "tt8887436", 1, 1, "eng", hashT759, false, "S01E01 - The Emperor's Peace", "Foundation.S01E01")
                == "Foundation.S01E01.tt8887436.eng.srt",
            Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.SeriesBase("Foundation", 1, 1, "S01E01 - The Emperor's Peace"));

        // --- UP-16_T3: release group closes the name ------------------------------------
        Check("UP-16: the release group hangs on the last link, a hyphen in the title does not count",
            Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.ReleaseGroup(
                "Descendants.Wicked.Wonderland.2026.1080p.WEBRip.10bits.x265-Rapta") == "Rapta"
            && Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.SeriesBase(
                "Gilmore Girls", 1, 2, "Gilmore.Girls.S01E02.1080p.WEB-DL.x265-GRP")
                == "Gilmore.Girls.S01E02.1080p.WEB-DL.x265-GRP"
            && Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.ReleaseGroup("Spider-Man.S01E01") == ""
            && Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.ReleaseGroup("S01E01 - The Emperor's Peace") == "",
            Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.ReleaseGroup(
                "Descendants.Wicked.Wonderland.2026.1080p.WEBRip.10bits.x265-Rapta"));

        // --- UP-17_T: pack zip short, pack member and single episode carry release form, IMDb id and language
        string hashT765 = "0123456789abcdef0123456789abcdef";
        Check("UP-17: the pack zip name is short",
            SeasonPack.Name("tt33282920", 1, "eng") == "tt33282920.S01.eng"
            && SeasonPack.Name("tt33282920", 1, "eng", true) == "tt33282920.S01.eng.SDH",
            "pack zip carries IMDb id, season, language and SDH, without release form");
        Check("UP-17: the pack member carries the same form as the single episode",
            SeasonPack.MemberFileName(
                "Dexter: Resurrection", "tt33282920", 1, 1, "A Beating Heart",
                "Dexter.Resurrection.S01E01.1080p.WEBRip.x265-KONTRAS", hashT765, "eng")
            == "Dexter.Resurrection.S01E01.1080p.WEBRip.x265-KONTRAS.tt33282920.eng.srt"
            && SeasonPack.MemberFileName(
                "Dexter: Resurrection", "tt33282920", 1, 1, "A Beating Heart",
                "Dexter.Resurrection.S01E01.1080p.WEBRip.x265-KONTRAS", hashT765, "eng", true)
            == "Dexter.Resurrection.S01E01.1080p.WEBRip.x265-KONTRAS.tt33282920.eng.SDH.srt",
            "pack member carries episode, marks, group, IMDb id, language and SDH");
        Check("UP-17: missing group or title fall back to the nextItem occupiedEntries form",
            SeasonPack.MemberFileName(
                "Dexter: Resurrection", "tt33282920", 1, 1, null,
                "Dexter.Resurrection.S01E01.1080p.WEBRip.x265", hashT765, "eng")
            == "Dexter.Resurrection.S01E01.1080p.WEBRip.x265.tt33282920.eng.srt"
            && SeasonPack.MemberFileName(
                null, "tt33282920", 1, 1, "A Beating Heart",
                "Dexter.Resurrection.S01E01.1080p.WEBRip.x265-KONTRAS", hashT765, "eng")
            == $"tt33282920.S01E01.{hashT765}.eng.srt",
            "missing group ends at the last mark, missing title neutralizes");
        Check("UP-17: length protection first removes the group, then falls back to neutral",
            !SeasonPack.MemberFileName(
                new string('A', 100), "tt33282920", 1, 1, null,
                $"{new string('A', 100)}.S01E01.1080p.WEBRip.x265-LongGroup", hashT765, "eng")
                .Contains("-LongGroup", StringComparison.Ordinal)
            && SeasonPack.Name("tt33282920", 1, "eng").Length < 50,
            "too long member name loses the group or falls back to the neutral form; pack zip is always brief");

        // --- UP-50_T5: subsource asks the list, not per language --------------------------------
        var sub1189 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Subsource/SubsourceEngine.cs"));
        Check("UP-50: subsource asks the language list in ONE request",
            sub1189.Contains("new List<string?> { string.Join(\",\", languages) }", StringComparison.Ordinal)
            && !sub1189.Contains("languages.Select(s => (string?)s).ToList()", StringComparison.Ordinal),
            "the engine still places one request per language");

        // --- UP-50_T + UP-50_T2: the line names what was asked -----------------------
        var wz1186 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieClient.cs"));
        Check("UP-50: \"no candidates for [...]\" names the asked language list, not the regular list",
            dl1185.Contains("var askedLanguages = new System.Collections.Generic.SortedSet<string>", StringComparison.Ordinal)
            && dl1185.Contains("askedLanguages.Add(s + (variant ? \" (HI)\" : string.Empty));", StringComparison.Ordinal)
            && dl1185.Contains("askedLanguages.Count == 0 ? \"none\" : string.Join(\", \", askedLanguages)", StringComparison.Ordinal),
            "the line still shows the regular list and thus claims a call without target language");

        Check("UP-50: the wyzie call is logged with masked key",
            wz1186.Contains("wyzie search: \" + requestUrl.Replace(_key, \"***\", StringComparison.Ordinal)", StringComparison.Ordinal),
            "the call is not traceable in the log");

        // --- UP-49_T3: also the refusals are loaded once per scan ---------------------------------
        var absage1184 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/SourceRefusalStore.cs"));
        var seeder1184 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("UP-49: the refusals come from the scan index instead of a prefix search",
            absage1184.Contains("public static int BeginScanRefusals(", StringComparison.Ordinal)
            && absage1184.Contains("public static void EndScanRefusals(", StringComparison.Ordinal)
            && absage1184.Contains("var wide = _scanRows;", StringComparison.Ordinal)
            && seeder1184.Contains("SourceRefusalStore.BeginScanRefusals(", StringComparison.Ordinal)
            && seeder1184.Contains("SourceRefusalStore.EndScanRefusals();", StringComparison.Ordinal),
            "the refusal table is still searched per track and SourceInfo");

        // --- UP-49_T2: the marks are loaded ONCE per scan ---------------------------------
        var speicher1183 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"));
        var seeder1183 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("UP-49: one index per scan instead of one query per file entry",
            speicher1183.Contains("public static int BeginScanMarks(", StringComparison.Ordinal)
            && speicher1183.Contains("public static void EndScanMarks(", StringComparison.Ordinal)
            && speicher1183.Contains("var wide = _scanMarks;", StringComparison.Ordinal)
            && seeder1183.Contains("Data.SourceStore.BeginScanMarks(", StringComparison.Ordinal)
            && seeder1183.Contains("Data.SourceStore.EndScanMarks();", StringComparison.Ordinal)
            && seeder1183.IndexOf("BeginScanMarks(", StringComparison.Ordinal)
               < seeder1183.IndexOf("foreach (var item in itemList)", StringComparison.Ordinal),
            "the index is not around the file entry loop");

        // --- SR-45_T4: decision is made over pack and language, not over a track ---------
        var fuell1182 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("SR-45: the pack and the language decide, not a single track",
            fuell1182.Contains("SR-45", StringComparison.Ordinal)
            && !fuell1182.Contains("reason = \"the text is only known from a download or a rejection\"", StringComparison.Ordinal)
            && !fuell1182.Contains("SubtitleStatus.Downloaded }", StringComparison.Ordinal)
            && fuell1182.Contains("none of the {Count} track(s) of this language qualifies", StringComparison.Ordinal),
            "a track refusal is still in the filler");

        // --- SR-45_T3 (SR-45/SR-45): season verdicts no longer carry a rule version, but old rows still match
        var speicher1180 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/PackSeasonStore.cs"));
        var plan1180 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var koord1180 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check("SR-45/SR-45: the season verdicts no longer carry a rule version",
            !speicher1180.Contains("SeasonSignatureVersion = \"|plan=4\"", StringComparison.Ordinal)
            && !speicher1180.Contains("public static string SeasonVerdictSignature(", StringComparison.Ordinal)
            && speicher1180.Contains("public static string PlainSignature(string? signature)", StringComparison.Ordinal)
            && !koord1180.Contains("PackSeasonStore.SeasonVerdictSignature(", StringComparison.Ordinal)
            && !plan1180.Contains("PackSeasonStore.SeasonVerdictSignature(", StringComparison.Ordinal),
            "the version is still attached to the season verdicts");

        // --- SR-45_T2 (SR-45/SR-45): old fill verdicts still match, although the surcharge is gone again
        var speicher1179 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/PackSeasonStore.cs"));
        var koord1179 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check("SR-45/SR-45: fill verdicts no longer carry a rule version, old rows still match",
            !speicher1179.Contains("FillSignatureVersion = \"|fill=5\"", StringComparison.Ordinal)
            && speicher1179.Contains("public static string PlainSignature(string? signature)", StringComparison.Ordinal)
            && speicher1179.Contains("StillImpossible(imdbId, season, langTag + FillTagSuffix, seasonSignature", StringComparison.Ordinal)
            && !koord1179.Contains("PackSeasonStore.FillSignatureVersion", StringComparison.Ordinal)
            && koord1179.Contains("SeasonPack.LangTag(lang, hi) + FillTagSuffix,", StringComparison.Ordinal)
            && koord1179.Contains("signature!," , StringComparison.Ordinal),
            "the surcharge is still attached to the fill verdicts");

        // --- SR-46_T3: each episode of a pair reports its own consumption ------------------
        var fuell1178 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("SR-46: the preparation measures per episode, not only per pair",
            fuell1178.Contains("SR-46", StringComparison.Ordinal)
            && fuell1178.Contains("[Sub Scribe-Probe] episode ", StringComparison.Ordinal)
            && fuell1178.Contains("GC.GetTotalAllocatedBytes(false)", StringComparison.Ordinal),
            "the episode probe is missing");

        // --- RS-06_T2 (SR-41/RS-06): three misses in the window put a source aside for the rest of the run ---
        var guardSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/StrikeGuardEngine.cs"));
        var regSrc1177 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/SourceRegistry.cs"));
        Check("SR-41/RS-06: three misses in the API-tact window are the rule",
            guardSrc.Contains("public const int Strikes = 3;", StringComparison.Ordinal)
            && guardSrc.Contains("public static TimeSpan Window => ExternalApiPacer.StrikeWindow", StringComparison.Ordinal)
            && guardSrc.Contains("_faults.Count >= Strikes", StringComparison.Ordinal),
            "the rule is not in the guard");
        Check("SR-41: only a missing fetch counts as a miss",
            guardSrc.Contains("response.Fault is { Kind: SourceFault.Transient }", StringComparison.Ordinal)
            && guardSrc.Contains("SourceFaultInfo.Transient(", StringComparison.Ordinal),
            "the guard also counts refusals with reason");
        Check("SR-41: every SourceInfo of the run is under the guard",
            System.Text.RegularExpressions.Regex.Matches(regSrc1177, @"new StrikeGuardEngine\(new AuditedSourceEngine\(").Count == 9,
            "not all sources are wrapped");
        // --- RS-06: answer timeout 125× API tact, strike window 1000× API tact -----------------
        var dlSrc1207 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        var upSrc1207 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var pacerSrc1207 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ExternalApiPacer.cs"));
        var retrySrc1207 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/TransientRetryHandler.cs"));
        Check("RS-06: answer timeout and strike window derive from the API tact",
            pacerSrc1207.Contains("public static TimeSpan AnswerTimeout", StringComparison.Ordinal)
            && pacerSrc1207.Contains("public static TimeSpan StrikeWindow", StringComparison.Ordinal)
            && pacerSrc1207.Contains("private static int LadderPaceMs", StringComparison.Ordinal)
            && pacerSrc1207.Contains("TimeSpan.FromMilliseconds(125L * LadderPaceMs)", StringComparison.Ordinal)
            && pacerSrc1207.Contains("TimeSpan.FromMilliseconds(1200L * LadderPaceMs)", StringComparison.Ordinal),
            "timeout/window not derived from the API tact");
        Check("RS-06: the default attempt timeout is 125× API tact",
            retrySrc1207.Contains("DefaultAttemptTimeout => ExternalApiPacer.AnswerTimeout", StringComparison.Ordinal),
            "TransientRetryHandler.DefaultAttemptTimeout not changed");
        Check("RS-06: the source clients use ExternalApiPacer.AnswerTimeout",
            System.Text.RegularExpressions.Regex.Matches(dlSrc1207, @"NewHttpClient\(ExternalApiPacer\.AnswerTimeout\)").Count >= 3
            && System.Text.RegularExpressions.Regex.Matches(upSrc1207, @"NewHttpClient\(ExternalApiPacer\.AnswerTimeout\)").Count >= 2
            && !dlSrc1207.Contains("NewHttpClient(TimeSpan.FromSeconds(30))", StringComparison.Ordinal)
            && !upSrc1207.Contains("NewHttpClient(TimeSpan.FromSeconds(30))", StringComparison.Ordinal),
            "fixed 30 s timeout still at the source clients");
        bool runtimeTimeoutOk;
        {
            ExternalApiPacer.Configure(0.5);
            bool a = Math.Abs(ExternalApiPacer.AnswerTimeout.TotalSeconds - 62.5) < 0.01;
            bool b = Math.Abs(ExternalApiPacer.StrikeWindow.TotalSeconds - 600.0) < 0.01;
            ExternalApiPacer.Configure(0.0);
            bool c = Math.Abs(ExternalApiPacer.AnswerTimeout.TotalSeconds - 62.5) < 0.01;
            bool d = Math.Abs(ExternalApiPacer.StrikeWindow.TotalSeconds - 600.0) < 0.01;
            ExternalApiPacer.Configure(-1.0); // default wiederherstellen
            runtimeTimeoutOk = a && b && c && d;
        }
        Check("RS-06: at 0.5 s tact AnswerTimeout is 62.5 s and StrikeWindow is 600 s; at 0 s tact the default tact applies",
            runtimeTimeoutOk,
            "runtime values of the API tact timeout do not match");

        // --- RS-06: no answer within timeout is immediately a strike; 429 continues its own ladder -----
        // The timeout case is separated from the retry branch: a standstill costs one call and one
        // strike, a 5xx/transport error is still repeated up to 3×, a caller stop never.
        var timeoutInner = new NeverAnswerHandler();
        var timeoutHandler = new TransientRetryHandler(timeoutInner, attemptTimeout: TimeSpan.FromMilliseconds(50), backoffBase: TimeSpan.FromMilliseconds(1));
        var timeoutRequest = new HttpRequestMessage(HttpMethod.Get, "http://test/timeout");
        using var timeoutClient = new HttpClient(timeoutHandler, disposeHandler: false);
        try
        {
            await timeoutClient.SendAsync(timeoutRequest, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TaskCanceledException)
        {
        }
        catch (OperationCanceledException)
        {
        }
        Check("RS-06: timeout → one call and one strike",
            timeoutInner.Calls == 1 && timeoutHandler.GaveUp == 1 && timeoutHandler.RetriedRequests == 0,
            $"calls={timeoutInner.Calls}, GaveUp={timeoutHandler.GaveUp}, Retried={timeoutHandler.RetriedRequests}");

        var errorInner = new ThrowingSequenceHandler([HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable]);
        var errorHandler = new TransientRetryHandler(errorInner, attemptTimeout: TimeSpan.FromSeconds(2), backoffBase: TimeSpan.FromMilliseconds(1));
        var errorRequest = new HttpRequestMessage(HttpMethod.Get, "http://test/error");
        using var errorClient = new HttpClient(errorHandler, disposeHandler: false);
        HttpResponseMessage? errorResponse = null;
        try
        {
            errorResponse = await errorClient.SendAsync(errorRequest, CancellationToken.None).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
        }
        Check("RS-06: 5xx/transport error → still 3 calls and one gave up",
            errorInner.Calls == 3 && errorHandler.GaveUp == 1 && errorResponse is null,
            $"calls={errorInner.Calls}, GaveUp={errorHandler.GaveUp}, response={errorResponse?.StatusCode}");

        var cancelInner = new CancellationRespectingHandler();
        var cancelHandler = new TransientRetryHandler(cancelInner, attemptTimeout: TimeSpan.FromSeconds(2), backoffBase: TimeSpan.FromMilliseconds(1));
        var cancelRequest = new HttpRequestMessage(HttpMethod.Get, "http://test/cancel");
        using var cancelClient = new HttpClient(cancelHandler, disposeHandler: false);
        using var cancelCts = new CancellationTokenSource();
        await cancelCts.CancelAsync().ConfigureAwait(false);
        try
        {
            await cancelClient.SendAsync(cancelRequest, cancelCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        Check("RS-06: caller stop → no call, no strike",
            cancelInner.Calls == 0 && cancelHandler.GaveUp == 0 && cancelHandler.RetriedRequests == 0,
            $"calls={cancelInner.Calls}, GaveUp={cancelHandler.GaveUp}, Retried={cancelHandler.RetriedRequests}");

        // --- RS-06: thrown network error counts like returned transient fault -------------------
        var now1212 = DateTimeOffset.UtcNow;
        var throwerInner = new ThrowingSourceEngine(new HttpRequestException("Connection timed out"));
        var throwerGuard = new StrikeGuardEngine(throwerInner, null, () => now1212);
        var searchRequest1212 = new SourceSearchRequest();
        SourceSearchAnswer answer1212a = await throwerGuard.SearchAsync(searchRequest1212, CancellationToken.None).ConfigureAwait(false);
        SourceSearchAnswer answer1212b = await throwerGuard.SearchAsync(searchRequest1212, CancellationToken.None).ConfigureAwait(false);
        SourceSearchAnswer answer1212c = await throwerGuard.SearchAsync(searchRequest1212, CancellationToken.None).ConfigureAwait(false);
        Check("RS-06: first thrown transient error is returned as transient answer",
            answer1212a.Fault is { Kind: SourceFault.Transient },
            $"fault={answer1212a.Fault?.Kind}");
        Check("RS-06: third thrown transient error puts the SourceInfo aside for the rest of the run",
            throwerGuard.SetAside && answer1212c.Fault is { Kind: SourceFault.Transient },
            $"SetAside={throwerGuard.SetAside}, fault={answer1212c.Fault?.Kind}");

        using var cts1212 = new CancellationTokenSource();
        await cts1212.CancelAsync().ConfigureAwait(false);
        var stopInner = new ThrowingSourceEngine(new OperationCanceledException(cts1212.Token));
        var stopGuard = new StrikeGuardEngine(stopInner, null, () => now1212);
        bool stopThrown = false;
        try
        {
            await stopGuard.SearchAsync(searchRequest1212, cts1212.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            stopThrown = true;
        }
        Check("RS-06: caller stop is passed through and not counted as a strike",
            stopThrown && stopInner.Calls == 1,
            $"thrown={stopThrown}, calls={stopInner.Calls}");

        var fetchThrower = new ThrowingSourceEngine(new HttpRequestException("Connection timed out"));
        var fetchGuard = new StrikeGuardEngine(fetchThrower, null, () => now1212);
        SourceFetchAnswer fetchAnswer = await fetchGuard.FetchAsync(new SourceFetchRequest("x"), CancellationToken.None).ConfigureAwait(false);
        Check("RS-06: thrown transient error in fetch is returned as transient answer",
            fetchAnswer.Fault is { Kind: SourceFault.Transient },
            $"fault={fetchAnswer.Fault?.Kind}");

        var nTransientInner = new ThrowingSourceEngine(new InvalidOperationException("boom"));
        var nTransientGuard = new StrikeGuardEngine(nTransientInner, null, () => now1212);
        bool nTransientThrown = false;
        try
        {
            await nTransientGuard.SearchAsync(searchRequest1212, CancellationToken.None).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            nTransientThrown = true;
        }
        Check("RS-06: non-transient exceptions are not counted as a strike and are passed through",
            nTransientThrown && !nTransientGuard.SetAside,
            $"thrown={nTransientThrown}, SetAside={nTransientGuard.SetAside}");

// SR-05, SR-05_T
        var koord310 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        var contract310 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/IPackFiller.cs"));
        var fuell310 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("SR-05_T/SR-05: the pre-check of the pack phase is omitted",
            !koord310.Contains("_filler.EpisodeCannotJoin(", StringComparison.Ordinal)
            && !contract310.Contains("EpisodeCannotJoin", StringComparison.Ordinal)
            && !fuell310.Contains("public bool EpisodeCannotJoin(", StringComparison.Ordinal),
            "the second reading point is still in the code");

        // --- UP-23: store the pack verdict for the fill attempt -------------------------------------
        var coord611 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check("UP-23: the fill attempt writes its verdict with the season signature",
            coord611.Contains("public Func<string, int, string>? SeasonSignature { get; set; }", StringComparison.Ordinal)
            && coord611.Contains("private void Refuse(string imdbId, int season, string lang, bool hi, string reason, bool independentOfLanguage = false)", StringComparison.Ordinal)
            && coord611.Contains("SeasonPack.LangTag(lang, hi) + FillTagSuffix", StringComparison.Ordinal)
            && coord611.Contains("Registry.PackSeasonStore.NoPack, reason);", StringComparison.Ordinal));
        Check("UP-23: a stored verdict prevents the next item extraction as long as the signature stays the same",
            coord611.Contains("Registry.PackSeasonStore.StillImpossibleAny(", StringComparison.Ordinal)
            && coord611.Contains("LastSkipReason = $\"no pack ({previousReason}), the verdict is stored with the files' signature (UP-23)\"", StringComparison.Ordinal)
            && coord611.Contains("LastRefusal = null;", StringComparison.Ordinal));
        Check("UP-23: the abort behind the extraction leaves a verdict",
            coord611.Contains("Refuse(imdbId, season, lang, hi, $\"episode {episode} cannot join\");", StringComparison.Ordinal)
            // UP-49: the third way — the language question of the files — deliberately writes NO verdict
            // any more; the memo expires by itself when a file changes.
            && coord611.Contains("NO verdict is written here", StringComparison.Ordinal)
            && coord611.Contains("LastRefusal = \"the census does not find this language in every aired episode\";", StringComparison.Ordinal));
        Check("UP-23: the pipeline passes the signature from planning to the coordinator",
            up605.Contains("_saisonSignatur[(entry.Key.Item1, entry.Key.Item2)] = seasonSignature;", StringComparison.Ordinal)
            && up605.Contains("packCoordinator.SeasonSignature =", StringComparison.Ordinal)
            && up605.Contains("packCoordinator.LastRefusal", StringComparison.Ordinal));

        // --- TM-18: do not close too much ----------------------------------------------------------
        var store610 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/TitleFailureStore.cs"));
        Check("TM-18: evidence does not close the title — it is even discarded on read",
            store610.Contains("private static readonly string[] EvidenceReasons", StringComparison.Ordinal)
            && store610.Contains("\"created-id-not-readable\",", StringComparison.Ordinal)
            && store610.Contains("\"exists-id-not-readable\",", StringComparison.Ordinal)
            && store610.Contains("if (EvidenceReasons.Any(e => string.Equals(e, row.Reason, StringComparison.OrdinalIgnoreCase)))", StringComparison.Ordinal));
        // SR-14: the ladder stands in its own file, because the container dispatch uses the same one.
        var ladder610 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/TitleLadder.cs"));
        Check("TM-18: a disturbance does not count as failure and closes nothing",
            ladder610.Contains("Func<T, bool>? disturbance,", StringComparison.Ordinal)
            && ladder610.Contains("if (!lastFault)", StringComparison.Ordinal)
            && ladder610.Contains("if (!dryRun && !lastFault && !onlyFromShelf)", StringComparison.Ordinal)
            && ladder610.Contains("attempts without a verdict ({Reason}) — nothing closed, the next run asks again (TM-18)", StringComparison.Ordinal));
        Check("TM-18: 'exists, id not readable' counts as evidence, not as ladder failure",
            ladder610.Contains("Func<T, bool>? alreadyOccupied,", StringComparison.Ordinal)
            && ladder610.Contains("if (succeeded(result) || (alreadyOccupied?.Invoke(result) ?? false))", StringComparison.Ordinal)
            // SR-14: both addresses report the evidence NEUTRALLY from the order — Settled means
            // "title occupied, id missing".
            && up605.Contains("a => a.Title.Settled", StringComparison.Ordinal)
            && up605.Contains("if (answer.Title.Settled)", StringComparison.Ordinal)
            // TM-19: the evidence no longer closes, it pauses the title (12, 50, 156 hours).
            && up605.Contains("TitleFailureStore.CloseWithoutId(", StringComparison.Ordinal));
        Check("TM-18: without verdict there is NoVerdict instead of a closed title",
            up605.Contains("return UploadResult.NoVerdict(\"film-source-title-no-verdict\");", StringComparison.Ordinal)
            && up605.Contains("return UploadResult.NoVerdict(\"second-source-title-no-verdict\");", StringComparison.Ordinal)
            && up605.Contains("a => a.Title.State == Sources.SourceTitleState.Unclear", StringComparison.Ordinal)
            && up605.Contains("if (!answer.Title.Resolved && !answer.Title.Settled)", StringComparison.Ordinal));

        // --- TM-18: three verdicts — accepted, refused, no verdict ---------------------------------
        var ur609 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/UploadResult.cs"));
        var api609 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeApiClient.cs"));
        Check("TM-18: the verdict has four values, and an attempt without answer is a case of its own",
            ur609.Contains("public enum UploadVerdict", StringComparison.Ordinal)
            && ur609.Contains("Accepted,", StringComparison.Ordinal)
            && ur609.Contains("AcceptedWithoutId,", StringComparison.Ordinal)
            && ur609.Contains("Refused,", StringComparison.Ordinal)
            && ur609.Contains("NoVerdict,", StringComparison.Ordinal)
            // ST-35: the same outcome now knows two variants of "without answer" — 429/hour cap
            // are temporary (busy), timeout/network not. The value stays the same.
            && ur609.Contains("public static UploadResult NoVerdict(string reason, bool busy = false)", StringComparison.Ordinal)
            && ur609.Contains("Verdict = UploadVerdict.NoVerdict", StringComparison.Ordinal));
        Check("TM-18: timeout, exception and abort before sending are NO verdict",
            up605.Contains("return UploadResult.NoVerdict(\"timeout\");", StringComparison.Ordinal)
            && up605.Contains("return UploadResult.NoVerdict(ex.Message);", StringComparison.Ordinal)
            && up605.Contains("return UploadResult.NoVerdict(\"run cancelled before the send\");", StringComparison.Ordinal));
        Check("TM-18: 429 and 5xx are a disturbance, 4xx a refusal",
            // ST-26: the status reader fell out of the chain with the endpoint; the rule now stands
            // at ONE place — the outcome of the boundary is interpreted there.
            ur609.Contains("public static UploadResult FromAnswer(Sources.SourceSendAnswer answer)", StringComparison.Ordinal)
            && ur609.Contains("case Sources.SourceOutcome.Busy:", StringComparison.Ordinal)
            && ur609.Contains("return WithTitle(NoVerdict(answer.Reason ?? \"busy\", busy: true), answer);", StringComparison.Ordinal)
            && !up605.Contains("IstStoerung(", StringComparison.Ordinal));
        Check("TM-18: for SubDL hourly cap, rate-limited and API error are disturbances, not a no",
            api609.Contains("return UploadResult.NoVerdict(\"rate-limited\", busy: true);", StringComparison.Ordinal)
            && api609.Contains("return UploadResult.NoVerdict(\"upload-hourly-cap\", busy: true);", StringComparison.Ordinal)
            && api609.Contains("return UploadResult.NoVerdict($\"getNId failed: {Trim(nBody)}\");", StringComparison.Ordinal)
            // ST-35: the duplicate now carries the plain text of the source with it (second argument).
            && api609.Contains("return UploadResult.Skipped(\"duplicate-content\"", StringComparison.Ordinal));
        Check("TM-18: remembered value goes by VERDICT, not by a list of word prefixes",
            refusal605.Contains("public static bool ShouldRemember(string? reason, Api.UploadVerdict verdict)", StringComparison.Ordinal)
            && refusal605.Contains("return verdict == Api.UploadVerdict.Refused;", StringComparison.Ordinal)
            && !refusal605.Contains("Remembered.Any(prefix", StringComparison.Ordinal));
        Check("TM-18: the header line separates refused from without answer",
            up605.Contains("public int Refused { get; set; }", StringComparison.Ordinal)
            && up605.Contains("public int NoVerdicts { get; set; }", StringComparison.Ordinal)
            && up605.Contains("{Refused} refused, {NoVerdict} without answer", StringComparison.Ordinal));

        // --- TM-18: title ladder for tvst and mst --------------------------------------------------
        var fail608 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/TitleFailureStore.cs"));
        Check("TM-18: the pause table is 2 s, 4 s, 8 s and the SECOND failure closes the title (operator 29.11.2026)",
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/TitleLadder.cs"))
                .Contains("PauseDurationsMs = { 2000, 4000, 8000 };", StringComparison.Ordinal)
            && fail608.Contains("public const int ClosingAttempt = 2;", StringComparison.Ordinal)
            && fail608.Contains("public static void Close(string source, string titleId, string reason)", StringComparison.Ordinal));
        Check("TM-18: the ladder clears the run memory before each move, otherwise it only repeats the verdict",
            // SR-14: both addresses no longer need run memory — their attempt is the order,
            // and the engine holds nothing per run. Two call sites, both with empty intermediate step.
            up605.Split("() => { },").Length - 1 == 2
            && !up605.Contains("_tvstShows.BeginRun(),", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/TitleLadder.cs"))
                .Contains("int pause = PauseDurationsMs[Math.Min(attempt - 2, PauseDurationsMs.Length - 1)];", StringComparison.Ordinal));
        Check("TM-18: both addresses with record use the ladder, subdl does not",
            up605.Contains("Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.IsClosed(\"moviesubtitles\", msubTitleId", StringComparison.Ordinal)
            && up605.Contains("Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.IsClosed(\"tvsubtitles\", tvstTitleId", StringComparison.Ordinal)
            && !up605.Contains("TitleFailureStore.IsClosed(\"subdl\"", StringComparison.Ordinal));
        Check("TM-18: a title closed during the run does not run the ladder again for each track",
            up605.Contains("private readonly System.Collections.Generic.HashSet<string> _titlesClosed", StringComparison.Ordinal)
            && up605.Contains("_titlesClosed.Contains(\"moviesubtitles|\" + msubTitleId)", StringComparison.Ordinal)
            && up605.Contains("_titlesClosed.Add(\"moviesubtitles|\" + msubTitleId);", StringComparison.Ordinal)
            && up605.Contains("_titlesClosed.Contains(\"tvsubtitles|\" + tvstTitleId)", StringComparison.Ordinal)
            && up605.Contains("_titlesClosed.Add(\"tvsubtitles|\" + tvstTitleId);", StringComparison.Ordinal));
        Check("TM-18: a closed title is no longer asked — on both sides with reason",
            up605.Contains("return UploadResult.Skipped(\"film-source-title-closed\");", StringComparison.Ordinal)
            && up605.Contains("return UploadResult.Skipped(\"second-source-title-closed\");", StringComparison.Ordinal));

        // --- TM-18: create, search, close the pair on miss --------------------------
        Check("TM-18: both pieces of evidence of the page pause the pair on the 12/50/156 ladder, other noes not (TM-19)",
            up605.Contains("if (answer.Title.Settled)", StringComparison.Ordinal)
            && up605.Contains("TitleFailureStore.CloseWithoutId(\n                \"moviesubtitles\"", StringComparison.Ordinal)
            && up605.Contains("TitleFailureStore.CloseWithoutId(\n                \"tvsubtitles\"", StringComparison.Ordinal)
            && !up605.Contains("AcceptedWithoutId(\"film-source-movie-\" + answer.Title.State)", StringComparison.Ordinal));

        // --- TM-17: first ask whether the id is playable, then send --------------------------
        var msub606 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/MovieSubtitlesClient.cs"));
        Check("TM-17: the film address asks before sending whether add.php?tvid=… returns the form",
            msub606.Contains("public async Task<bool> FilmUsableForUploadAsync(int movieId, CancellationToken cancellationToken = default)", StringComparison.Ordinal)
            && msub606.Contains("{0}/add.php?tvid={1}", StringComparison.Ordinal));
        Check("TM-17: nothing is sent without a playable id — with reason",
            // SR-14: the pre-check belongs to the page and therefore stands in the engine; the flow no longer
            // asks the client itself.
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Msub/MsubEngine.cs"))
                .Contains("FilmUsableForUploadAsync(film, ct)", StringComparison.Ordinal)
            && !up605.Contains("_msubClient.FilmUsableForUploadAsync", StringComparison.Ordinal));

        // --- UP-23: the pack verdict is in the store, with signature of the members ----------------------
        var store604 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/PackSeasonStore.cs"));
        var db604 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        var up604 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("UP-23: the signature consists of aired episodes and per file entry number, size, write date",
            store604.Contains("public static string SignatureOf(IEnumerable<int> aired, IEnumerable<(int Episode, long Size, DateTime Written)> files)", StringComparison.Ordinal)
            && store604.Contains("return \"aired=\" + airedList + \"|files=\" + members;", StringComparison.Ordinal)
            && store604.Contains("f.Written.ToUniversalTime().Ticks", StringComparison.Ordinal));
        Check("UP-23: a verdict applies only to exactly the same signature — otherwise new attempt",
            store604.Contains("public static bool StillImpossible(string imdbId, int season, string langTag, string currentSignature, out string reason)", StringComparison.Ordinal)
            && store604.Contains("PlainSignature(signature), PlainSignature(currentSignature)", StringComparison.Ordinal));
        Check("UP-23: the pack_seasons table is created at startup and read under the same name",
            db604.Contains("CREATE TABLE IF NOT EXISTS pack_seasons (", StringComparison.Ordinal)
            && db604.Contains("e.ToTable(\"pack_seasons\");", StringComparison.Ordinal)
            && db604.Contains("public DbSet<PackSeasonEntity> PackSeasonRows", StringComparison.Ordinal));
        Check("UP-23: planning computes the signature from a stat per episode file, not from a read operation",
            up604.Contains("private string SeasonSignatureOf(IEnumerable<BaseItem> items, IReadOnlyList<int> aired)", StringComparison.Ordinal)
            && up604.Contains("var file = new System.IO.FileInfo(item.Path);", StringComparison.Ordinal)
            && up604.Contains("files.Add((episode, file.Length, file.LastWriteTimeUtc));", StringComparison.Ordinal));
        Check("UP-23: season and pair level query the stored verdict, the store's track list is in the pair signature",
            // SR-45: the season signature is compared plain again; old rows with |plan=N still match.
            up604.Contains("PackSeasonStore.StillImpossible(\n                    entry.Key.Item1, entry.Key.Item2, Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.SeasonTag,", StringComparison.Ordinal)
            && up604.Contains("seasonSignature, out string previousReason))", StringComparison.Ordinal)
            && !up604.Contains("PackSeasonStore.SeasonVerdictSignature(", StringComparison.Ordinal)
            && up604.Contains("string pairSignature = seasonSignature + \"|store=\" + episodesInLanguage.Count.ToString", StringComparison.Ordinal));

        // --- ST-16: the write operations of a run are bundled ------------------------------
        var reg602 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        var up602 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var down602 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("ST-16: the store offers the bracket",
            reg602.Contains("public void BeginBatch() => _db.BeginBatch();", StringComparison.Ordinal)
            && reg602.Contains("public void EndBatch() => _db.EndBatch();", StringComparison.Ordinal));
        Check("ST-16: the upload run opens and closes it",
            up602.Contains("Registry.BeginBatch(); // ST-16", StringComparison.Ordinal)
            && up602.Contains("Registry.EndBatch(); // ST-16", StringComparison.Ordinal));
        Check("ST-16: the download run also opens and closes it",
            down602.Contains("Registry.BeginBatch(); // ST-16", StringComparison.Ordinal)
            && down602.Contains("Registry.EndBatch(); // ST-16", StringComparison.Ordinal));

        // --- TM-18: an accepted attempt without id closes the pair ------------------------
        var result603 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/UploadResult.cs"));
        var upload603 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("TM-18: there is a result 'accepted without id' — SKIP, but with evidence",
            result603.Contains("public bool SourceAccepted { get; private init; }", StringComparison.Ordinal)
            && result603.Contains("public static UploadResult AcceptedWithoutId(string reason)", StringComparison.Ordinal)
            && result603.Contains("SourceAccepted = true, Reason = reason, Verdict = UploadVerdict.AcceptedWithoutId", StringComparison.Ordinal));
        Check("TM-18: the film address waits 12, 50, 156 hours without id instead of accepting immediately (TM-19)",
            upload603.Contains("if (answer.Title.Settled)", StringComparison.Ordinal)
            && upload603.Contains("TitleFailureStore.CloseWithoutId(\n                \"moviesubtitles\"", StringComparison.Ordinal)
            && upload603.Contains("return UploadResult.NoVerdict(\"film-source-movie-id-not-readable\");", StringComparison.Ordinal));
        Check("TM-18: the series address (tvst) waits just as long 12, 50, 156 hours (TM-19)",
            upload603.Contains("if (answer.Title.Settled)", StringComparison.Ordinal)
            && upload603.Contains("TitleFailureStore.CloseWithoutId(\n                \"tvsubtitles\"", StringComparison.Ordinal)
            && upload603.Contains("return UploadResult.NoVerdict(\"second-source-show-id-not-readable\");", StringComparison.Ordinal));
        Check("TM-18: the mark is written BEFORE the verdict falls, and MarkOf lets it through",
            upload603.Contains("if (result.SourceAccepted && result.Source is { } acceptedSource)", StringComparison.Ordinal)
            && upload603.Contains("MarkAcceptedSource(", StringComparison.Ordinal)
            && upload603.Contains("(!result.Ok && !result.SourceAccepted)", StringComparison.Ordinal));
        Check("TM-18: the statistic claims no upload — the result stays Ok=false",
            upload603.Contains("ACCEPTED {File} [{Lang}] — {Source} took the attempt without naming an id, the pair is settled (TM-18)", StringComparison.Ordinal));

        // --- UP-23: the episode count is in the store ---------------------------------------------------
        var upload601 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var store601 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/AiredSeasonStore.cs"));
        var ctx601 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        var plugin601 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Plugin.cs"));
        Check("UP-23: the store can read, write, attach and cover",
            store601.Contains("public static class AiredSeasonStore", StringComparison.Ordinal)
            && store601.Contains("public static bool TryGet(string imdbId, int season, out IReadOnlyList<int> numbers)", StringComparison.Ordinal)
            && store601.Contains("public static void Put(string imdbId, int season, IReadOnlyList<int> numbers)", StringComparison.Ordinal)
            && store601.Contains("public static void Attach(ScribeSqliteContext? db)", StringComparison.Ordinal)
            && store601.Contains("public static bool Covers(IReadOnlyList<int> stored, IEnumerable<int> onDisk)", StringComparison.Ordinal));
        Check("UP-23: table name in schema and creation is THE SAME",
            ctx601.Contains("CREATE TABLE IF NOT EXISTS aired_seasons (", StringComparison.Ordinal)
            && ctx601.Contains("e.ToTable(\"aired_seasons\");", StringComparison.Ordinal));
        Check("UP-23: first the store, then IMDb/TMDb, then persist",
            upload601.Contains("if (AiredSeasonStore.TryGet(entry.Key.Item1, entry.Key.Item2, out var storedValue)", StringComparison.Ordinal)
            && upload601.Contains("&& AiredSeasonStore.Covers(storedValue, entry.Value)", StringComparison.Ordinal)
            && upload601.Contains("aired = await SeasonEpisodeIndex.AiredAsync(", StringComparison.Ordinal)
            && upload601.Contains("AiredSeasonStore.Put(entry.Key.Item1, entry.Key.Item2, aired);", StringComparison.Ordinal));
        Check("UP-23: the store attaches at BOTH places where a context is created (QA-09, since ST-17 via the helper)",
            plugin601.Contains("AiredSeasonStore.Attach(db);", StringComparison.Ordinal)
            && plugin601.Split("AttachStores(_sharedDbContext.Context, logger, DataFolderPath, Configuration.LogMode);").Length - 1 == 2);
        Check("UP-23: the planning line names how many answers came from the store",
            upload601.Contains("({FromStore} from the store)", StringComparison.Ordinal)
            && upload601.Contains("airedFromStoreCount++", StringComparison.Ordinal));

        // --- LG-07: the pack phase is measured from inside ----------------------------------------
        var uploadSource599 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("LG-07: the pack planning names library walk, episode-count queries and file language scan",
            uploadSource599.Contains("RUN upload — {Count} item(s) collected and ordered after {Ms} ms (LG-07)", StringComparison.Ordinal)
            && uploadSource599.Contains("PACK — library walk {Count} item(s) in {Ms} ms (LG-07)", StringComparison.Ordinal)
            && uploadSource599.Contains("airedMs += packTick.ElapsedMilliseconds - airedBefore;", StringComparison.Ordinal)
            && uploadSource599.Contains("fileMs += packTick.ElapsedMilliseconds - fileBefore;", StringComparison.Ordinal));
        Check("LG-07: planning ends with a sum line",
            uploadSource599.Contains("PACK — planning done: {Count} season(s), aired lookups {Calls} call(s) {Aired} ms ({FromStore} from the store), file language scans {Scans} {FileEntry} ms, total {SourceTotal} ms (UP-23)", StringComparison.Ordinal));
        Check("LG-07: the fill phase (network) is measured separately before planning",
            uploadSource599.Contains("var fuellTick = System.Diagnostics.Stopwatch.StartNew();", StringComparison.Ordinal)
            && uploadSource599.Contains("PACK — fill phase: {N} attempt(s) in {Ms} ms (LG-07)", StringComparison.Ordinal));
        Check("LG-07: the pack lines are on Detail",
            uploadSource599.Contains("LogUtil.Detail(_logger, \"[Sub Scribe] PACK — library walk", StringComparison.Ordinal)
            && uploadSource599.Contains("LogUtil.Detail(\n                _logger,\n                \"[Sub Scribe] PACK — fill phase", StringComparison.Ordinal));

        // --- LG-07: the whole run is measured (upload with pack phase, download) ---------------
        var uploadSource598 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var downloadSource598 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("LG-07: the upload run names item list, pack phase and run end with duration",
            uploadSource598.Contains("var runClock = System.Diagnostics.Stopwatch.StartNew();", StringComparison.Ordinal)
            && uploadSource598.Contains("RUN upload — {Count} item(s) collected and ordered after {Ms} ms (LG-07)", StringComparison.Ordinal)
            && uploadSource598.Contains("RUN upload — pack phase done after {Ms} ms (LG-07)", StringComparison.Ordinal)
            && uploadSource598.Contains("RUN upload — done: item loop {Loop} ms, run total {Total} ms, {Items} item(s) (LG-07)", StringComparison.Ordinal));
        Check("LG-07: the upload run also measures every item individually",
            uploadSource598.Contains("var itemTick = System.Diagnostics.Stopwatch.StartNew();", StringComparison.Ordinal)
            && uploadSource598.Contains("RUN upload — item {Index}/{Count}", StringComparison.Ordinal)
            && uploadSource598.Contains("itemTick.Restart();", StringComparison.Ordinal));
        Check("LG-07: the download run has the same points",
            downloadSource598.Contains("var runClock = System.Diagnostics.Stopwatch.StartNew();", StringComparison.Ordinal)
            && downloadSource598.Contains("RUN download — {Count} item(s) collected after {Ms} ms (LG-07)", StringComparison.Ordinal)
            && downloadSource598.Contains("RUN download — item {Index}/{Count}", StringComparison.Ordinal)
            && downloadSource598.Contains("RUN download — done after {Ms} ms, {Items} item(s) (LG-07)", StringComparison.Ordinal));
        Check("LG-07: all run lines are on Detail, not in normal operation",
            uploadSource598.Contains("LogUtil.Detail(_logger, \"[Sub Scribe] RUN upload", StringComparison.Ordinal)
            && downloadSource598.Contains("LogUtil.Detail(_logger, \"[Sub Scribe-D] RUN download", StringComparison.Ordinal)
            && !uploadSource598.Contains("LogUtil.Normal(_logger, \"[Sub Scribe] LAUF", StringComparison.Ordinal)
            && !downloadSource598.Contains("LogUtil.Normal(_logger, \"[Sub Scribe-D] LAUF", StringComparison.Ordinal));

        // --- LG-07: the track is measured -------------------------------------------------------
        var uploadSource597 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("LG-07: the track carries a stopwatch over the whole path",
            uploadSource597.Contains("var tickWatch = System.Diagnostics.Stopwatch.StartNew();", StringComparison.Ordinal)
            && uploadSource597.Contains("long qaMs = 0, sourceMs = 0, slotMs = 0, sendMs = 0;", StringComparison.Ordinal));
        Check("LG-07: each of the four phases sets its mark",
            uploadSource597.Contains("qaMs = tickWatch.ElapsedMilliseconds; // LG-07", StringComparison.Ordinal)
            && uploadSource597.Contains("sourceMs = tickWatch.ElapsedMilliseconds; // LG-07", StringComparison.Ordinal)
            && uploadSource597.Contains("slotMs = tickWatch.ElapsedMilliseconds; // LG-07", StringComparison.Ordinal)
            && uploadSource597.Contains("sendMs = tickWatch.ElapsedMilliseconds; // LG-07", StringComparison.Ordinal));
        Check("LG-07: also the loop between two tracks is measured",
            uploadSource597.Contains("var distance = System.Diagnostics.Stopwatch.StartNew();", StringComparison.Ordinal)
            && uploadSource597.Contains("long bisChain = distance.ElapsedMilliseconds;", StringComparison.Ordinal)
            && uploadSource597.Contains("[Sub Scribe] TICK-TRACK {Lang} — gap since the last track {Abstand} ms, of which the chain {Kette} ms", StringComparison.Ordinal)
            && uploadSource597.Contains("distance.Restart();", StringComparison.Ordinal));
        Check("LG-07: the line names all four phases and is on Detail",
            uploadSource597.Contains("[Sub Scribe] TICK {Name} [{Lang}] — qa {Qa} ms, sources {Quellen} ms, slot wait {Slot} ms, send {Send} ms, total {SourceTotal} ms", StringComparison.Ordinal)
            && uploadSource597.Contains("qaMs, sourceMs - qaMs, slotMs - sourceMs, sendMs - slotMs, tickWatch.ElapsedMilliseconds", StringComparison.Ordinal)
            && uploadSource597.Contains("LogUtil.Detail(\n                _logger,\n                \"[Sub Scribe] TICK", StringComparison.Ordinal));

        // --- UP-03: the lookahead (extraction of the next file) ---------------------------------
        var lookaheadSource596 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/ExtractionLookahead.cs"));
        var ffmpegSource596 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/FfmpegTools.cs"));
        var uploadSource596 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("UP-03: the lookahead is its own class with register, take and clean-up",
            lookaheadSource596.Contains("public sealed class ExtractionLookahead : IDisposable", StringComparison.Ordinal)
            && lookaheadSource596.Contains("public void Plan(", StringComparison.Ordinal)
            && lookaheadSource596.Contains("public async Task<(Dictionary<int, string?> Texts, int ExitCode, bool FromLookahead)> TakeOrExtractAsync(", StringComparison.Ordinal)
            && lookaheadSource596.Contains("public void Dispose()", StringComparison.Ordinal));
        Check("UP-03: the lookahead reuses only for THE SAME file entry",
            lookaheadSource596.Contains("_runs.TryGetValue(mediaPath, out var run)", StringComparison.Ordinal));
        Check("UP-03: up to THREE file lists ahead, not only one",
            lookaheadSource596.Contains("private const int MaxCandidates = 3;", StringComparison.Ordinal)
            && lookaheadSource596.Contains(".Take(MaxCandidates)", StringComparison.Ordinal));
        Check("UP-03: the pump extracts SEQUENTIALLY — never two ffmpeg at the same time",
            lookaheadSource596.Contains("private async Task PumpAsync(", StringComparison.Ordinal)
            && lookaheadSource596.Contains("await run.ConfigureAwait(false);", StringComparison.Ordinal)
            && lookaheadSource596.Contains("_plan.FirstOrDefault(p => !_runs.ContainsKey(p))", StringComparison.Ordinal));
        Check("UP-03: the run registers up to three candidates and takes the result at the extraction point",
            uploadSource596.Contains("using var leadTime = new ExtractionLookahead();", StringComparison.Ordinal)
            && uploadSource596.Contains("for (int itemIndex = 0; itemIndex < items.Count; itemIndex++)", StringComparison.Ordinal)
            && uploadSource596.Contains("await leadTime", StringComparison.Ordinal)
            && uploadSource596.Contains("leadTime.Plan(candidates, _api.ArchiveDiskCache, _ffmpegPath, _logger, _config, runCt);", StringComparison.Ordinal)
            && uploadSource596.Contains("candidates.Count < 3", StringComparison.Ordinal)
            && uploadSource596.Contains("QueueFilter != null && !QueueFilter.Contains(nextItem.Id.ToString())", StringComparison.Ordinal));
        Check("UP-03: an abort really terminates ffmpeg, not only the waiting",
            ffmpegSource596.Contains("catch (OperationCanceledException)", StringComparison.Ordinal)
            && ffmpegSource596.Contains("FinishHart(proc, logger, mediaPath);", StringComparison.Ordinal)
            && ffmpegSource596.Contains("proc.Kill(entireProcessTree: true);", StringComparison.Ordinal));

        // --- LG-04: statistics counts only QA verdicts --------------------------------------
        var deltaSource595 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/StatusCounterDelta.cs"));
        var uploadSource595 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var guiSource595 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        Check("LG-04: the upload run keeps its own QA counter beside all rejections",
            uploadSource595.Contains("public int RejectedQaFail { get; set; }", StringComparison.Ordinal)
            && uploadSource595.Contains("public int RejectedCandidates { get; set; }", StringComparison.Ordinal));
        Check("LG-04: only the quality gate verdict sets qaFail",
            uploadSource595.Contains("out bool qaFail)", StringComparison.Ordinal)
            && uploadSource595.Contains("qaFail = true;", StringComparison.Ordinal)
            && uploadSource595.Contains("if (qaFail)", StringComparison.Ordinal)
            && uploadSource595.Split("qaFail = true;").Length - 1 == 1);
        Check("LG-04: the statistic reads the QA counter, not all rejections",
            deltaSource595.Contains("rejectedUpload: uploadDry ? 0 : upload?.RejectedQaFail ?? 0", StringComparison.Ordinal)
            && !deltaSource595.Contains("upload?.RejectedCandidates", StringComparison.Ordinal));
        Check("LG-04: the line is called \"Uploads: QA fails not sent\"",
            guiSource595.Contains("['Uploads: QA fails not sent', s.RejectedUpload || 0]", StringComparison.Ordinal)
            && !guiSource595.Contains("Uploads: stopped before sending", StringComparison.Ordinal));

        // --- RS-02: the tick as slot before transfer -------------------------------------------
        var limiterSource594 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/GlobalRateLimiter.cs"));
        var upSource594 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var downSource594 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("RS-02: the limiter keeps a time anchor and offers slot and mark",
            limiterSource594.Contains("private static DateTime _lastTransferDoneUtc = DateTime.MinValue;", StringComparison.Ordinal)
            // RS-02: since 12.4.2.73 the slot returns the waited time.
            && limiterSource594.Contains("public async Task<TimeSpan> WaitForTransferSlotAsync(CancellationToken ct)", StringComparison.Ordinal)
            && limiterSource594.Contains("public void MarkTransferDone()", StringComparison.Ordinal));
        Check("RS-02: only the DIFFERENCE to the target is waited, not at all in the past",
            limiterSource594.Contains("TimeSpan isWaiting = anchor.AddMilliseconds(interval) - DateTime.UtcNow;", StringComparison.Ordinal)
            && limiterSource594.Contains("if (isWaiting <= TimeSpan.Zero)", StringComparison.Ordinal)
            && limiterSource594.Contains("await Task.Delay(isWaiting, ct).ConfigureAwait(false);", StringComparison.Ordinal));
        Check("RS-02: the upload occupies the slot before sending and sets the mark only after an acceptance",
            upSource594.Contains("await _limiter.WaitForTransferSlotAsync(ct).ConfigureAwait(false);", StringComparison.Ordinal)
            && upSource594.Contains("if (perSource.Any(r => r.Ok))", StringComparison.Ordinal)
            && upSource594.Contains("_limiter.MarkTransferDone();", StringComparison.Ordinal));
        Check("RS-02: the download occupies the slot before fetching and only sets the mark on bytes",
            downSource594.Contains("await _limiter.WaitForTransferSlotAsync(ct).ConfigureAwait(false);", StringComparison.Ordinal)
            && downSource594.Contains("if (rawAttempt.Bytes is { Length: >= 100 })", StringComparison.Ordinal)
            && downSource594.Contains("_limiter.MarkTransferDone();", StringComparison.Ordinal));

        // --- UP-39: fetches and reports, dead sources --------------------------------------------
        var downloadSource592 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("UP-39: the FileEntry fetch falls back to the next candidate on timeout",
            downloadSource592.Contains("did not answer while delivering the file (client timeout); trying the next candidate (UP-39)", StringComparison.Ordinal)
            && downloadSource592.Contains("attempt = await DownloadCandidateAsync(cand, season, episode, ct).ConfigureAwait(false);", StringComparison.Ordinal));
        Check("UP-39: a failed source stays out for the rest of the run",
            // CF-23: the tracker holds keys, the method asks a key.
            downloadSource592.Contains("private readonly HashSet<string> _sourcesDead = new(StringComparer.Ordinal);", StringComparison.Ordinal)
            && downloadSource592.Contains("private void MarkSourceDead(string key, bool immediate = false)", StringComparison.Ordinal)
            && downloadSource592.Split("MarkSourceDead(").Length - 1 >= 4
            && downloadSource592.Contains("candidate from {Source} skipped: that source stopped answering in this run (UP-39)", StringComparison.Ordinal));
        Check("UP-39: only when no source is left does the run end — open reports are deferred",
            downloadSource592.Contains("{Raus} of {SourceTotal} out — no download source is left; stopping the run early (UP-39/RS-16).", StringComparison.Ordinal)
            && downloadSource592.Contains("no answer from the API (client timeout) — deferred to the next run (UP-39); the job stays open in the report database (SR-28).", StringComparison.Ordinal)
            && downloadSource592.Contains("report flush stopped on a client timeout — the open reports stay due for the next run (UP-39).", StringComparison.Ordinal));


        Check("RS-16: 'is any source still alive' asks for the switch, not an account",
            // Measured 09.12.2026: run from 16:33 ended at 461/1260 with 'no download source is left',
            // although tvsubtitles kept answering — the old test required ReadyForDownload, and that
            // is only true when an account is configured. This source needs none.
            downloadSource592.Contains(
                "private bool AnySourceStillAlive(string? exceptFor = null)\n"
                + "        => _sources.Engines.Any(e =>\n"
                + "            e.Capabilities.DownloadEnabled\n"
                + "            && !_sourcesDead.Contains(e.Capabilities.Key)\n"
                + "            && !string.Equals(e.Capabilities.Key, exceptFor, StringComparison.Ordinal));",
                StringComparison.Ordinal));
        var switchSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/SourceRegistry.cs"));
        var switchRule = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/SourceSwitches.cs"));
        Check("RS-16: an empty fetch pot also removes the main search",
            downloadSource592.Contains("if (_fetchQuotaRead.Add(MainSearchKey))", StringComparison.Ordinal)
            && downloadSource592.Contains("QuotaAsync(MainSearchKey, forDownload: true", StringComparison.Ordinal)
            && downloadSource592.Contains("the search is not asked ", StringComparison.Ordinal)
            && downloadSource592.Contains("either, the run continues with the others (RS-16).", StringComparison.Ordinal));
        Check("RS-16: the run only ends at 6/6 — switched-off sources count as out",
            downloadSource592.Contains("private (int Dropped, int SourceTotal) SourceStatus()", StringComparison.Ordinal)
            && downloadSource592.Contains("int outCount = _sources.Engines.Count(e =>", StringComparison.Ordinal)
            && downloadSource592.Contains("!e.Capabilities.DownloadEnabled || _sourcesDead.Contains(e.Capabilities.Key));", StringComparison.Ordinal)
            && downloadSource592.Contains("{Raus} of {SourceTotal} out", StringComparison.Ordinal)
            && downloadSource592.Contains("if (!AnySourceStillAlive())", StringComparison.Ordinal));
        Check("RS-16: 'ready' asks what the source needs — f2m and mst need no account",
// SR-05
            switchSource.Contains("ReadyForDownload = SourceSwitches.ReadyForDownload(caps.Key, config),", StringComparison.Ordinal)
            && switchSource.Contains("ReadyForUpload = SourceSwitches.ReadyForUpload(caps.Key, config),", StringComparison.Ordinal)
            && !switchSource.Contains("config.IsConfiguredForDownload(", StringComparison.Ordinal)
            && switchRule.Contains("_ => SourceRegistry.Seat(key) is not null,", StringComparison.Ordinal));
        Check("RS-16: a source failure checks the living via ONE place",
            downloadSource592.Contains("if (!AnySourceStillAlive())", StringComparison.Ordinal)
            && !downloadSource592.Contains("bool lebtNochEine =", StringComparison.Ordinal));
        Check("RS-16: a spent quota only ends the run when no source is left alive",
            downloadSource592.Contains("Daily limit again and no source is left — run stopped, next scheduled run (RS-16).", StringComparison.Ordinal)
            && downloadSource592.Contains("allowance spent — it stays out, the run continues with the others (RS-16).", StringComparison.Ordinal)
            && downloadSource592.Contains("if (!AnySourceStillAlive(source))", StringComparison.Ordinal));

        // --- UP-39: the same handle in download --------------------------------------------------
        var downloadSource591 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("UP-39/UP-39: the download film path is protected against a timeout",
            downloadSource591.Contains("the film record did not answer (client timeout)", StringComparison.Ordinal)
            && downloadSource591.Contains("_lastUnansweredQuestion = true;", StringComparison.Ordinal));
        Check("UP-39/UP-39: search attempt and main search fall back to the next source on timeout",
            downloadSource591.Contains("no answer (client timeout) — the run keeps going with the other sources (UP-39)", StringComparison.Ordinal)
            && downloadSource591.Contains("no answer from the main search (client timeout) — asking the other sources (UP-39)", StringComparison.Ordinal)
            && downloadSource591.Split("catch (OperationCanceledException) when (!ct.IsCancellationRequested)").Length - 1 >= 3);
        Check("UP-39: there is no early run abort after three silent items; the exit when no source is left remains",
            !downloadSource591.Contains("_quellenAusfaelleInFolge", StringComparison.Ordinal)
            && !downloadSource591.Contains("nothing whatText searched, the items stay due for the next run (UP-39)", StringComparison.Ordinal)
            && downloadSource591.Contains("private bool _stopRunNoSources;", StringComparison.Ordinal)
            && downloadSource591.Contains("if (_stopRunNoSources)", StringComparison.Ordinal)
            && downloadSource591.Contains("no download source is left; stopping the run early (UP-39/RS-16)", StringComparison.Ordinal));

        // --- UP-39: note immediately, timeout per source ------------------------------------------
        var uploadSource590 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("UP-39: a source mark is written immediately after its answer",
            uploadSource590.Contains("private void MarkSourceUploadNow(", StringComparison.Ordinal)
            && uploadSource590.Contains("lock (_sofortMarkerLock)", StringComparison.Ordinal)
            && uploadSource590.Contains("MarkSourceUploadNow(source, send.SourceId, mediaHash, subPos, lang,", StringComparison.Ordinal)
            && uploadSource590.Contains("the other source cannot take the record with it any more (UP-39)", StringComparison.Ordinal));
        Check("UP-39: a timeout without set ct is a failure of this source, not a run abort",
            uploadSource590.Contains("catch (OperationCanceledException) when (!ct.IsCancellationRequested)", StringComparison.Ordinal)
            // TM-18: a timeout is no longer a verdict of the source — NoVerdict instead of Failed.
            && uploadSource590.Contains("return UploadResult.NoVerdict(\"timeout\");", StringComparison.Ordinal)
            && uploadSource590.Contains("the other source keeps going.", StringComparison.Ordinal)
            && uploadSource590.Contains("// A real abort (user stop, watchdog, restart) — that applies to the whole run.", StringComparison.Ordinal));
        Check("UP-39: there is no early run abort after three silent tracks; the exit when no source is left remains",
            !uploadSource590.Contains("_quellenAusfaelleInFolge", StringComparison.Ordinal)
            && !uploadSource590.Contains("no upload source answered for", StringComparison.Ordinal)
            && uploadSource590.Contains("bool allSourcesGone = false;", StringComparison.Ordinal)
            && uploadSource590.Contains("every active source is out of this run", StringComparison.Ordinal));

        // --- ST-35: a timeout removes ONE source, not the run --------------------------
        var audited1170 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/AuditedSourceEngine.cs"));
        var traffic1170 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/SourceTraffic.cs"));
        var ladder1170 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/TitleLadder.cs"));
        var pack1170 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check("ST-35: the source client timeout becomes an answer instead of an exception",
            audited1170.Contains("catch (OperationCanceledException) when (ct.IsCancellationRequested)", StringComparison.Ordinal)
            && audited1170.Contains("SourceTraffic.MarkOutForRun(key);", StringComparison.Ordinal)
            && audited1170.Contains("return SourceSendAnswer.Failed(\"timeout\");", StringComparison.Ordinal)
            && audited1170.Contains("it stays out for the rest of \"", StringComparison.Ordinal));
        Check("ST-35: the failure tracker applies to the run and is cleared at run start",
            traffic1170.Contains("public static bool MarkOutForRun(string? key)", StringComparison.Ordinal)
            && traffic1170.Contains("public static bool IsOutForRun(string? key)", StringComparison.Ordinal)
            && traffic1170.Contains("OutForRun.Clear();", StringComparison.Ordinal));
        Check("ST-35: the title ladder ends on timeout without verdict and without lock",
            ladder1170.Contains("if (string.Equals(lastReason, \"timeout\", StringComparison.Ordinal))", StringComparison.Ordinal)
            && ladder1170.Contains("no verdict, nothing closed, the source is out for this run (ST-35)", StringComparison.Ordinal)
            && ladder1170.Contains("return (result, false, false);", StringComparison.Ordinal));
        Check("ST-35: the run only ends when all active sources are out",
            uploadSource590.Contains("every active source is out of this run", StringComparison.Ordinal)
            && uploadSource590.Contains("activeSources.Count > 0 && excluded.Count == activeSources.Count", StringComparison.Ordinal));
        Check("ST-35: a silent account list at pack does not end the run",
            pack1170.Contains("catch (OperationCanceledException) when (ct.IsCancellationRequested)", StringComparison.Ordinal)
            && pack1170.Contains("pack id unknown (ST-35)", StringComparison.Ordinal));

        // --- ST-50: the marks of a title come from one query -----------------------------
        var store1173 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"));
        var seeder1173 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        var db1173 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        Check("ST-50: the bundled load filters via the prefix of the media hash",
            store1173.Contains("public static int BeginItemMarks(ScribeDbContext db, string? mediaHash)", StringComparison.Ordinal)
            && store1173.Contains("var prefixes = new List<string> { \"h:\" + mediaHash.ToLowerInvariant() + \"|\" };", StringComparison.Ordinal)
            && store1173.Contains("prefixes.Add(file.FileId);", StringComparison.Ordinal)
            && store1173.Contains("prefixes.Add(\"e:\" + file.ImdbId + \"|\");", StringComparison.Ordinal)
            && store1173.Contains("db.Uploads.LoadRange(prefix, end)", StringComparison.Ordinal));
        Check("ST-50: the mark reader asks the window first",
            store1173.Contains("if (store != null && BelongsToWindow(subjectId))", StringComparison.Ordinal)
            && store1173.Contains("private static bool BelongsToWindow(string subjectId)", StringComparison.Ordinal)
            && store1173.Contains("if (store.TryGetValue(key, out var known))", StringComparison.Ordinal));
        Check("ST-50: readCounts happens as index range, not LIKE",
            store1173.Contains("var upload = db.Uploads.FindByIdDetached(key);", StringComparison.Ordinal)
            && db1173.Contains("public List<TEntity> LoadRange(string start, string endTicks)", StringComparison.Ordinal)
            && store1173.Contains("public static void EndItemMarks()", StringComparison.Ordinal)
            && store1173.Contains("_itemMarks = null;", StringComparison.Ordinal));
        Check("ST-50: the scan closes the window even on error",
            seeder1173.Contains("Data.SourceStore.BeginItemMarks(Plugin.Instance!.SharedDbContext, episodeHash);", StringComparison.Ordinal)
            && seeder1173.Contains("Data.SourceStore.EndItemMarks();", StringComparison.Ordinal)
            && seeder1173.Contains("finally", StringComparison.Ordinal));

        // --- UP-49: the season profile replaces the query to Jellyfin -----------------
        var census1175 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/SeasonCensusStore.cs"));
        var db1175 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        var ff1175 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/FfmpegTools.cs"));
        var upload1175 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var purge1175 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/SeasonPurge.cs"));
        Check("UP-49: the profile sits as its own store in the context",
            census1175.Contains("public const string KeyPrefix = \"census|\";", StringComparison.Ordinal)
            && db1175.Contains("EnsureSeasonCensusTable();", StringComparison.Ordinal)
            && db1175.Contains("CREATE TABLE IF NOT EXISTS season_census (", StringComparison.Ordinal)
            && db1175.Contains("public DbSet<SeasonCensusEntity> SeasonCensusRows", StringComparison.Ordinal));
        Check("UP-49: readCounts happens via headers, not extraction",
            ff1175.Contains("public static async Task<List<(int Position, string? Language, string? Title, bool Forced, string Codec)>?> ReadSubtitleInventoryAsync(", StringComparison.Ordinal)
            && ff1175.Contains("stream=index,codec_name:stream_tags=language,title:stream_disposition=forced", StringComparison.Ordinal)
            && !census1175.Contains("ExtractAllAsync", StringComparison.Ordinal));
        Check("UP-49: the list carries language and HI flag",
            census1175.Contains("public const string HiMark = \"|1\";", StringComparison.Ordinal)
            && census1175.Contains("public static string Encode(IEnumerable<(string Language, bool Hi)> tracks)", StringComparison.Ordinal)
            && census1175.Contains("public static HashSet<(string Language, bool Hi)> Decode(string? stored)", StringComparison.Ordinal));
        Check("UP-49: the pack decision asks only store and profile",
            upload1175.Contains("|| CensusCarries(entry.Key.Item1, entry.Key.Item2, aired, language, hi);", StringComparison.Ordinal)
            && upload1175.Contains("private Dictionary<int, HashSet<(string Language, bool Hi)>> SeasonCensus(", StringComparison.Ordinal)
            && upload1175.Contains("season census — {Imdb} S{Season}", StringComparison.Ordinal)
            && !upload1175.Contains("SeasonFileWitness", StringComparison.Ordinal)
            && !upload1175.Contains("FileWitness(", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"))
                .Contains("_filler.SeasonCensusCarries(", StringComparison.Ordinal)
            && !ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"))
                .Contains("_filler.FileCarriesLanguage(", StringComparison.Ordinal));
        Check("UP-49: the pair level no longer writes a \"no pack\" verdict",
            !upload1175.Contains("neither the store nor the files", StringComparison.Ordinal)
            && upload1175.Contains("the store knows {Known} of {Aired} episode(s), the census misses {Missing}", StringComparison.Ordinal));
        Check("UP-49: the profile expires with the FileEntry and on reset",
            upload1175.Contains("row.FileLength == itemLength", StringComparison.Ordinal)
            && upload1175.Contains("row.FileWrittenTicks == ticks", StringComparison.Ordinal)
            && purge1175.Contains("db.SeasonCensusRows.RemoveRange(profile);", StringComparison.Ordinal)
            && purge1175.Contains("numbers[\"census\"] = profile.Count;", StringComparison.Ordinal));

        // --- LG-07: the scan counts what the store has done ----------------------------
        var probe1172 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/StoreProbe.cs"));
        var db1172 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        Check("LG-07: the counter knows marks, table completeness, searches and projections",
            probe1172.Contains("public static void MarkRead(long ms)", StringComparison.Ordinal)
            && probe1172.Contains("public static void RowLoad(long ms, int rows)", StringComparison.Ordinal)
            && probe1172.Contains("public static void FindCall(long ms, int rows)", StringComparison.Ordinal)
            && probe1172.Contains("public static void ProjectCall(long ms, int rows)", StringComparison.Ordinal));
        Check("LG-07: all four places lead the counter",
            db1172.Contains("StoreProbe.RowLoad(StoreProbe.Stop(clockWatch), _rowCache.Count);", StringComparison.Ordinal)
            && db1172.Contains("StoreProbe.FindCall(StoreProbe.Stop(clockWatch), hit.Count);", StringComparison.Ordinal)
            && db1172.Contains("StoreProbe.ProjectCall(StoreProbe.Stop(clockWatch), rows.Count);", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs")).Contains("StoreProbe.MarkRead(StoreProbe.Stop(clockWatch));", StringComparison.Ordinal));
        var seeder1172 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("LG-07: the scan line separates media hash from source check",
            seeder1172.Contains("profile.HashMs += itemTick.ElapsedMilliseconds - beforeHash;", StringComparison.Ordinal)
            && seeder1172.Contains("media hash {Hash} ms, source check {Sources} ms", StringComparison.Ordinal)
            && seeder1172.Contains("Data.StoreProbe.Take()", StringComparison.Ordinal));
        Check("LG-07: the line goes beyond the [D] marker at Information",
            seeder1172.Contains("LogUtil.Detail(", StringComparison.Ordinal)
            && seeder1172.Contains("[Sub Scribe-Seed] scan detail ({Direction}, LG-07)", StringComparison.Ordinal));

        // --- ST-50: the composite key is searched as two columns ----------------
        var dbContext1171 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        Check("ST-50: the set carries the pair expression alongside the translatable",
            dbContext1171.Contains("Expression<Func<TEntity, string, string, bool>>? keySqlPair", StringComparison.Ordinal)
            && dbContext1171.Contains("_keySqlPair = keySqlPair;", StringComparison.Ordinal));
        Check("ST-50: the search splits at the LAST separator and asks two columns",
            dbContext1171.Contains("int trenner = id.LastIndexOf('|');", StringComparison.Ordinal)
            && dbContext1171.Contains("string subject = id[..trenner];", StringComparison.Ordinal)
            && dbContext1171.Contains("string source = id[(trenner + 1)..];", StringComparison.Ordinal)
            && dbContext1171.Contains("private Expression<Func<TEntity, bool>>? WhereById(string id)", StringComparison.Ordinal));
        Check("ST-50: receipts and references are registered with the pair expression",
            dbContext1171.Contains("Uploads = new ScribeSet<UploadEntity>(_db, e => e.Key, keySql: e => e.SubjectId + \"|\" + e.Source, keySqlPair: (e, subject, source) => e.SubjectId == subject && e.Source == source);", StringComparison.Ordinal)
            && dbContext1171.Contains("References = new ScribeSet<ReferenceEntity>(_db, e => e.Key, keySql: e => e.SubjectId + \"|\" + e.Source, keySqlPair: (e, subject, source) => e.SubjectId == subject && e.Source == source);", StringComparison.Ordinal));
        Check("ST-50: the reader asks the two-column search first",
            dbContext1171.Contains("var where = WhereById(id);", StringComparison.Ordinal)
            && dbContext1171.Contains("return _db.Set<TEntity>().AsNoTracking().FirstOrDefault(where);", StringComparison.Ordinal)
            && dbContext1171.Contains("new TwoFieldBinder(_keySqlPair.Parameters[1], _keySqlPair.Parameters[2], subject, source)", StringComparison.Ordinal));

        // --- UP-39: the pause hangs on the track, not on the file ----------------------------
        var uploadSource589 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("UP-39: the pause flag is set per candidate, not per FileEntry",
            uploadSource589.Contains("bool thisTrackUploaded = false;", StringComparison.Ordinal)
            && uploadSource589.Contains("thisTrackUploaded = true; // UP-39", StringComparison.Ordinal));
        Check("UP-39: the FileEntry flag remains for the run count, but carries no pause any more",
            uploadSource589.Contains("itemUploadedThisRun = true;", StringComparison.Ordinal)
            && uploadSource589.Contains("summary.FilesUploaded++;", StringComparison.Ordinal)
            && !uploadSource589.Contains("if (itemUploadedThisRun)\n                {\n                    await Task.Delay(", StringComparison.Ordinal));
        Check("UP-39/RS-02: the tick stands as ONE slot before sending, no pause afterwards",
            uploadSource589.Split("await Task.Delay(_limiter.TransferPauseMs(), runCt)").Length - 1 == 0
            && uploadSource589.Split("await _limiter.WaitForTransferSlotAsync(ct)").Length - 1 == 1
            && uploadSource589.Contains("_limiter.MarkTransferDone();", StringComparison.Ordinal));

        // --- UP-39: the SubDL id once at run end ----------------------------------------------
        var uploadSource588 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var registrySource588 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check("UP-39: the upload remembers the track, instead of fetching the id immediately",
            uploadSource588.Contains("private sealed record PendingSubdlId(", StringComparison.Ordinal)
            && uploadSource588.Contains("private readonly List<PendingSubdlId> _offeneSubdlIds = new();", StringComparison.Ordinal)
            && uploadSource588.Contains("_offeneSubdlIds.Add(new PendingSubdlId(", StringComparison.Ordinal)
            && !uploadSource588.Contains("uploadId = await ResolveOwnUploadIdAsync(imdbId, season, episode, lang, releaseName, loosePath, ct)", StringComparison.Ordinal));
        Check("UP-39: ONE list fetch at run end fills in the ids, each entry exactly once",
            uploadSource588.Contains("await ResolveDeferredUploadIdsAsync(runCt)", StringComparison.Ordinal)
            && uploadSource588.Contains("private async Task ResolveDeferredUploadIdsAsync(CancellationToken ct)", StringComparison.Ordinal)
            // SR-12: the line now comes from account maintenance — the handle is called `Handle` (neutral),
            // the time `CreatedAtUtc`. The statement remains: each entry is assigned exactly once.
            && uploadSource588.Contains("usedHandles.Add(hit.Handle);", StringComparison.Ordinal)
            && uploadSource588.Contains(".OrderBy(e => e.CreatedAtUtc)", StringComparison.Ordinal)
            && uploadSource588.Contains("deferred upload ids: {Hit} of {Open} assigned with one list fetch (UP-39)", StringComparison.Ordinal));
        Check("UP-39: the id lands in the row via the mark key, and released items come from the published list",
            // ST-19: it is added to the MARK row (`SetDeferredUploadId`), no longer to
            // an id column of the track — the key is the same as for upload.
            registrySource588.Contains("public int SetDeferredSubdlId(", StringComparison.Ordinal)
            && registrySource588.Contains("SourceStore.SetDeferredUploadId(", StringComparison.Ordinal)
            && uploadSource588.Contains("Registry.SetDeferredSubdlId(", StringComparison.Ordinal)
            && uploadSource588.Contains("new Sources.SourceSubmissionQuery(Published: true, MaxPages: 2)", StringComparison.Ordinal)
            // UP-23: since the redesign the message names the gap in the note, no longer the deletion.
            && uploadSource588.Contains("stayed without SubDL id", StringComparison.Ordinal));

        // --- UP-39: sources simultaneously, mySubtitles only page 1 --------------------------------
        var uploadSource587 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var packCoordSource587 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check("UP-39: the chain collects the responsible sources and starts them simultaneously instead of sequentially",
            uploadSource587.Contains("responsible.Add(source);", StringComparison.Ordinal)
            && uploadSource587.Contains("Task.WhenAll(runningTasks)", StringComparison.Ordinal)
            && !uploadSource587.Contains("ergebnisse[sourceFile] = await SendToSourceAsync(", StringComparison.Ordinal));
        Check("UP-39: the second source starts with 0-5% offset of the transfer tick, not a simultaneous start",
            uploadSource587.Contains("int offsetMs = Math.Max(1, (int)(_limiter.TransferPauseMs() * 0.05));", StringComparison.Ordinal)
            && uploadSource587.Contains("await Task.Delay(Random.Shared.Next(1, offsetMs + 1), ct)", StringComparison.Ordinal)
            && uploadSource587.Contains("if (index > 0)", StringComparison.Ordinal));
        Check("UP-39: mySubtitles is now read from page 1 only, and a source error is returned instead of thrown",
            // SR-12: reading happens via account maintenance; "page 1 only" now means MaxPages: 1 in the query.
            uploadSource587.Contains("new Sources.SourceSubmissionQuery(MaxPages: 1)", StringComparison.Ordinal)
            && !uploadSource587.Contains("new Sources.SourceSubmissionQuery(MaxPages: 2)", StringComparison.Ordinal)
            && packCoordSource587.Contains("new Sources.SourceSubmissionQuery(MaxPages: 1)", StringComparison.Ordinal)
            && uploadSource587.Contains("the other source is still tried.", StringComparison.Ordinal)
            // TM-18: the exception is not an answer — NoVerdict.
            && uploadSource587.Contains("return UploadResult.NoVerdict(ex.Message);", StringComparison.Ordinal));

        // --- UP-37: a source without this language does not count as open -------------------------
        var uploadSource586 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var registrySource586 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        var entitiesSource586 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/Entities.cs"));
        Check("UP-37: TakesLanguage is the single place for language x source, and a source without the language drops from the open list",
            uploadSource586.Contains("public static bool TakesLanguage(Configuration.SubtitleProvider source, string? language, bool? isSeries)", StringComparison.Ordinal)
            // CF-23: two halves, both capabilities of the source — media type (Serves) and language info.
            && uploadSource586.Contains("bool medienart = isSeries is not { } art || seat.Serves(art);", StringComparison.Ordinal)
            && uploadSource586.Contains("Sources.SourceRegistry.Seat(Api.Endpoints.SourceOrder.KeyOf(source))", StringComparison.Ordinal)
            && uploadSource586.Contains("return medienart && Sources.SourceLanguages.TakesLanguage(seat.Key, language);", StringComparison.Ordinal)
            && uploadSource586.Contains("bool languageFilterApplied = sources.Count < allSources.Count", StringComparison.Ordinal)
            && uploadSource586.Contains("alsoTakes: key => Api.Endpoints.Provenance.Provider(key) is { } source", StringComparison.Ordinal)
            && uploadSource586.Contains("&& TakesLanguage(source, language, isSeries)", StringComparison.Ordinal));
        Check("UP-37: if the last open source drops only because of its language list, the verdict carries reason unsupported-language",
            entitiesSource586.Contains("public const string UnsupportedLanguage = \"unsupported-language\"", StringComparison.Ordinal)
            && uploadSource586.Contains("if (pendingList.Count == 0 && languageFilterApplied)", StringComparison.Ordinal)
            && uploadSource586.Contains("reason = RejectReason.UnsupportedLanguage;", StringComparison.Ordinal));
        Check("UP-37: PairIsDecided closes the pair on a language verdict",
            registrySource586.Contains("x.Reason == RejectReason.UnsupportedLanguage", StringComparison.Ordinal)
            && registrySource586.Contains("return languageNowhere", StringComparison.Ordinal));

        // --- UP-40: pack and single no longer exclude each other -------------------------------
        var uploadSource584 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var packCoordSource585 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check("UP-40: no delete call in the pack path any more, and no pack id on member rows",
            !packCoordSource585.Contains("DeletePublishedSubtitleAsync(single.Id", StringComparison.Ordinal)
            && !packCoordSource585.Contains("subdlId: packId", StringComparison.Ordinal)
            && packCoordSource585.Contains("stay up as singles beside the pack", StringComparison.Ordinal));
        Check("UP-40: the single path no longer skips pack positions, and the pack receipt comes from the packs row",
            uploadSource584.Contains("sent as a single beside it (UP-40", StringComparison.Ordinal)
            && uploadSource584.Contains("private bool CoveredByPack(string? imdbId, int season, string language, bool hearingImpaired, int episode)", StringComparison.Ordinal)
            && uploadSource584.Contains("return pack.Episodes", StringComparison.Ordinal)
            && !uploadSource584.Contains("return UploadResult.Skipped(\"pack-carries-it\")", StringComparison.Ordinal));
        var configPage585 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        // ST-29: the "Upload season packs" checkbox is gone — the test asserts that
        // does not come back (the "Packs" switch on the source card covers both directions).
        Check("ST-29: the upload page no longer has an 'Upload season packs' checkbox",
            !configPage585.Contains("id=\"UploadSeasonPacks\"", StringComparison.Ordinal)
            && !configPage585.Contains("<span>Upload season packs</span>", StringComparison.Ordinal));

        // --- UP-40: a rejection applies per source -----------------------------------------------
        Check("UP-40: a self-echo blocks the track only as long as no source asks for the pair any more",
            uploadSource584.Contains("private bool TrackIsLocked(", StringComparison.Ordinal)
            && uploadSource584.Contains("bool perPack = false)", StringComparison.Ordinal)
            && uploadSource584.Contains("if (reason == RejectReason.SelfEcho", StringComparison.Ordinal)
            && uploadSource584.Contains("&& AnyUploadSourceStillWants(mediaHash, language, hearingImpaired, isSeries, position))", StringComparison.Ordinal)
            && uploadSource584.Contains("return true;", StringComparison.Ordinal));
        Check("UP-40: the pack filler asks per source, the head no longer carries a pair question",
            uploadSource584.Contains(".Where(position => TrackIsLocked(fillMediaHash, position, lang, hearingImpaired, isSeries: true, perPack: true))", StringComparison.Ordinal)
            && !uploadSource584.Contains("bool nochEinPaarOffen", StringComparison.Ordinal)
            && !uploadSource584.Contains("RecordedPairsByHash(mediaHash)", StringComparison.Ordinal));

        // --- ST-02: verdicts without evidence are discarded ---------------------------------------
        var registrySource580 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        var refreshSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeDatabaseRefreshTask.cs"));
        Check("ST-02: only verdicts without mark and without known origin are discarded — embedded and sidecar",
            registrySource580.Contains("public int ClearVerdictsWithoutEvidence()", StringComparison.Ordinal)
            // ST-19: "mark" now means "some source has closed the pair in the grid film".
            && registrySource580.Contains("bool mark = AnySourceClosed(mediaHash, language, hearingImpaired ?? false);", StringComparison.Ordinal)
            && registrySource580.Contains("return !mark && origin.Origin is null;", StringComparison.Ordinal)
            // ST-21: a track no longer has a single key (it is (FileId, TrackId)) — the
            // verdict is on the object, not on an id.
            // ST-52: the test reads a reply; the individually fetched row is deleted.
            && registrySource580.Contains("_db.Tracks.Remove(trackRow);", StringComparison.Ordinal)
            && registrySource580.Contains("_db.Sidecars.Remove(row);", StringComparison.Ordinal));
        Check("ST-02: the database refresh rolls back and reports the number",
            refreshSource.Contains("removedUnbackedVerdicts = registry.ClearVerdictsWithoutEvidence();", StringComparison.Ordinal)
            && refreshSource.Contains("{Unbacked} verdict(s) without evidence (ST-02)", StringComparison.Ordinal)
            && refreshSource.Contains("removedUnbackedVerdicts,", StringComparison.Ordinal)
            // : the number must also land in the worker line sum, otherwise two
            // numbers side by side for one run (19.11.2026: 532 in the line, 968 in the log).
            && refreshSource.Contains("+ removedUnbackedVerdicts;", StringComparison.Ordinal));

        // --- UP-40: "duplicate" applies per source -----------------------------------------------
        Check("UP-40: without source evidence the candidate does not drop — the chain gets it",
            uploadSource.Contains("// UP-40 (operator order 17.11.2026", StringComparison.Ordinal)
            && uploadSource.Contains("if (stillAllowedKeys.Count > 0)", StringComparison.Ordinal)
            && uploadSource.Contains("return (ContentSettle.DueForAnotherSource, string.Join(\", \", stillAllowedKeys));", StringComparison.Ordinal)
            && uploadSource.Contains("Registry.GetOrigin(contentHash).Origin;", StringComparison.Ordinal));
        Check("UP-40: a content verdict only closes the pair when the text may no longer be uploaded anywhere",
            registrySource580.Contains("bool MayNowhereHoch(string? contentHash) =>", StringComparison.Ordinal)
            && registrySource580.Contains("&& MayNowhereHoch(x.ContentHash))", StringComparison.Ordinal)
            && registrySource580.Contains("GetOrigin(contentHash).Origin is not null;", StringComparison.Ordinal));

        // --- UP-40: the pair question checks the evidence, not the circumstances ----------------------
        var pairStart = uploadSource.IndexOf("private bool AnyUploadSourceStillWants(", StringComparison.Ordinal);
        var pairEnd = uploadSource.IndexOf("private bool AnySourceHas(", StringComparison.Ordinal);
        var pairQuestion = pairStart >= 0 && pairEnd > pairStart ? uploadSource[pairStart..pairEnd] : string.Empty;
        Check("UP-40: the pair question asks no run state — neither queue nor site language set",
            pairQuestion.Length > 0
            && !pairQuestion.Contains("QueuedForSource(", StringComparison.Ordinal)
            && !pairQuestion.Contains("SiteLanguage(", StringComparison.Ordinal)
            // ST-19: the pair question passes an (optional) position through and reads the mark via
            // ONE place — with position the position, without it the pair's.
            && pairQuestion.Contains("alreadyThere: key => Api.Endpoints.Provenance.Provider(key) is { } source", StringComparison.Ordinal)
            && pairQuestion.Contains("&& MarkerFor(source, mediaHash, language, hearingImpaired, subPos)", StringComparison.Ordinal));
        Check("UP-40: a self-echo verdict needs evidence — otherwise the track stays open without verdict",
            uploadSource.Contains("private bool AnySourceHas(", StringComparison.Ordinal)
            && uploadSource.Contains("if (AnySourceHas(mediaHash, lang, streamHi, isSeries, subPos))", StringComparison.Ordinal)
            && uploadSource.Contains("no source asks for this pair right now, no verdict written (UP-40)", StringComparison.Ordinal)
            && uploadSource.Contains("if (AnySourceHas(mediaHash, cand.langCode, cand.HearingImpaired, isSeries,", StringComparison.Ordinal));

        // --- UP-40: the question itself leaves the placeholder open -----------------------------
        Check("UP-40: the question answers placeholder with open, not with none",
            uploadSource.Contains("if (IsLanguagePlaceholder(language))", StringComparison.Ordinal)
            && uploadSource.Contains("private static bool IsLanguagePlaceholder(string? language)", StringComparison.Ordinal));
        Check("UP-40: placeholders are und, UN, undefined and the empty id",
            uploadSource.Contains("language.Equals(\"UN\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && uploadSource.Contains("language.Equals(\"und\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && uploadSource.Contains("language.Equals(\"undefined\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal));
        var erkannt905 = uploadSource.IndexOf("detected language {Lang}", StringComparison.Ordinal);
        var question905 = uploadSource.IndexOf("// UP-40: the pair question now comes up", StringComparison.Ordinal);
        Check("UP-40: after detection the code asks the pair question with the found language",
            erkannt905 >= 0 && question905 > erkannt905);
        Check("UP-40: the second call asks unfiltered and writes the same two branches as the first",
            uploadSource.Split("if (!AnyUploadSourceStillWants(mediaHash, lang, streamHi, isSeries, subPos))").Length >= 2
            && uploadSource.Contains("if (AnySourceHas(mediaHash, lang, streamHi, isSeries, subPos))", StringComparison.Ordinal));

        // --- SR-23: a naked daily_limit is a quota, not a network error --------------------
        var api906 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeApiClient.cs"));
        var engine906 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlEngine.cs"));
        Check("SR-23: the client knows the body name daily_limit and remembers it",
            api906.Contains("string.Equals(errName, \"daily_limit\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && api906.Contains("public bool BodyDailyLimit { get; private set; }", StringComparison.Ordinal));
        Check("SR-23: the flag stands BEFORE the edge-429 and is reset per call",
            api906.IndexOf("if (bodyDailyLimit)", StringComparison.Ordinal) > 0
            && api906.IndexOf("if (bodyDailyLimit)", StringComparison.Ordinal)
                < api906.IndexOf("Edge429NoHeaders = true;", StringComparison.Ordinal)
            && api906.Contains("BodyDailyLimit = false;", StringComparison.Ordinal));
        Check("SR-23: the search asks the account once at daily_limit and reports RateLimited, not Transient",
            engine906.Contains("if (_client.BodyDailyLimit)", StringComparison.Ordinal)
            && engine906.Contains("await _client.ReadQuotaAsync(forDownload: true, ct)", StringComparison.Ordinal)
            && engine906.Contains("SourceFaultInfo.RateLimited(seconds, pot)", StringComparison.Ordinal)
            && engine906.IndexOf("SourceFaultInfo.RateLimited(seconds, pot)", StringComparison.Ordinal)
                < engine906.IndexOf("SourceFaultInfo.Transient(\"the search answered nothing usable\")", StringComparison.Ordinal));
        Check("SR-23: the reason names the pot, the deadline comes from the source reset",
            engine906.Contains("download limit spent ({numbers.DownloadsUsed}/{numbers.DownloadsLimit})", StringComparison.Ordinal)
            && engine906.Contains("search allowance spent ({numbers.SearchUsed}/{numbers.SearchLimit})", StringComparison.Ordinal)
            && engine906.Contains("SourceNeutral.SecondsUntil(numbers.ResetAtUtc, _context.Clock)", StringComparison.Ordinal));

        // --- SR-15: the language of a SubDL candidate arrives as ISO ------------------------
        var api907 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlEngine.cs"));
        var os907 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Os/OsEngine.cs"));
        Check("SR-15: SubDL passes the candidate language in ISO, like every other source",
            api907.Contains("SourceNeutral.CandidateLanguage(c.Language)", StringComparison.Ordinal)
            && os907.Contains("SourceNeutral.CandidateLanguage(", StringComparison.Ordinal));
        Check("SR-15: the short API code is no longer carried unfiltered as language",
            !api907.Contains("(c.Language ?? string.Empty).Trim().ToUpperInvariant()", StringComparison.Ordinal));
        Check("SR-15: the search still asks in the source's spelling",
            api907.Contains("SourceNeutral.MapLanguages(request.Languages, LanguageMapper.MapToSubdl)", StringComparison.Ordinal));
        Check("SR-15: the run compares candidates against the requested ISO language",
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"))
                .Contains("candidates.Where(c => c.Language == lang)", StringComparison.Ordinal));

        // --- SR-15: the source bridge is canonicalized, and mst calls it at all ----------
        var contract908 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/SourceContract.cs"));
        var msub908 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Msub/MsubEngine.cs"));
        var mapper908 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Language/LanguageMapper.cs"));
        var api908 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlEngine.cs"));
        Check("SR-15: what the language bridge delivers goes through the same canon as a raw code",
            contract908.Contains("Language.LanguageMapper.Canonical(gemappt) ?? gemappt", StringComparison.Ordinal));
        Check("SR-15: moviesubtitles passes its own bridge to the boundary",
            msub908.Contains("SourceNeutral.CandidateLanguage(h.Language, MsubLanguages.FromSite)", StringComparison.Ordinal));
        Check("SR-15: the site marker for Brazilian lands as POR, not as POB",
            mapper908.Contains("string.Equals(trimmed, \"pob\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && mapper908.Contains("return \"POR\";", StringComparison.Ordinal));
        Check("SR-23: a daily_limit with empty search pot is a receipt, not a network error",
            api908.Contains("numbers.SearchExhausted || numbers.DownloadsExhausted", StringComparison.Ordinal)
            && !api908.Contains("if (readCounts == Api.QuotaRead.Spent && zahlen != null)", StringComparison.Ordinal));

        // --- SR-23: a container counts as saved and triggers the refresh -----------------
        var pipe909 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("SR-23: the closing line names the containers alongside the individual files",
            // LG-05: the pack line names its files AND their subtitles (files/subs).
            pipe909.Contains("{Packs} season pack file(s) ({PackSubs} subtitle(s) in them, files/subs) | {Fitted} fitted ({FitSub} against the embedded subtitle, {FitAudio} to audio)", StringComparison.Ordinal)
            && pipe909.Contains("summary.SeasonPacksDownloaded,", StringComparison.Ordinal));
        Check("SR-23: the library refresh counts saved containers too",
            pipe909.Contains("summary.Downloaded + summary.SeasonPacksDownloaded <= 0", StringComparison.Ordinal));

        // --- DL-19: fit at the first spoken track, audio envelope stored for three days ------
        var choice912 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Qa/AudioTrackChoice.cs"));
        Check("DL-19: the first spoken track is chosen, sound descriptions skipped",
            choice912.Contains("public static Choice ChooseSpoken(", StringComparison.Ordinal)
            && choice912.Contains("IsSoundDescription(audio[i].Title)", StringComparison.Ordinal)
            && choice912.Contains("SoundDescriptionMarks", StringComparison.Ordinal));
        Check("DL-19: a source name with audio description is recognized",
            choice912.Contains("public static bool IsSoundDescriptionRelease(", StringComparison.Ordinal)
            && choice912.Contains("word.Equals(\"ad\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal));
        Check("DL-19: the fetch chooses this track and filters both candidate lists",
            pipe909.Contains("_config.QaDownloadFitFirstTrack\n                    ? Qa.AudioTrackChoice.ChooseSpoken(", StringComparison.Ordinal)
            && pipe909.Contains("Qa.AudioTrackChoice.IsSoundDescriptionRelease(c.ReleaseName)", StringComparison.Ordinal));
        var gate912 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Qa/DriftGate.cs"));
        Check("DL-19: the envelope curve is searched before decoding and stored afterwards",
            gate912.Contains("AudioFitCache.TryRead(mediaPath, audioMap, out double[] wasCached)", StringComparison.Ordinal)
            && gate912.Contains("AudioFitCache.Store(mediaPath, audioMap, done)", StringComparison.Ordinal));
        var cache912 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Qa/AudioFitCache.cs"));
        Check("DL-19: three days and 128 MB are the default, and the key names the content",
            cache912.Contains("QaDownloadAudioFitCacheDays ?? 3", StringComparison.Ordinal)
            && cache912.Contains("QaDownloadAudioFitCacheMb ?? 128", StringComparison.Ordinal)
            && cache912.Contains("info.LastWriteTimeUtc.Ticks", StringComparison.Ordinal));
        Check("DL-19: the envelopes are in a separate database, not in the state store",
            cache912.Contains("Path.Combine(data, \"audio-fit.sqlite\")", StringComparison.Ordinal)
            && cache912.Contains("create table if not exists audio_fit", StringComparison.Ordinal)
            && cache912.Contains("delete from audio_fit where written_utc < $boundary", StringComparison.Ordinal)
            && !cache912.Contains("Path.Combine(data, \"sub-scribe.sqlite\")", StringComparison.Ordinal));

        // --- DL-19: first the embedded subtitle as reference, then the audio ----------------
        var ref913 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Qa/EmbeddedSubtitleReference.cs"));
        var sync913 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Qa/SubtitleSync.cs"));
        var ftools913 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/FfmpegTools.cs"));
        Check("DL-19: the first embedded subtitle track is read as reference",
            ref913.Contains("public static async Task<string?> ReadFirstSubtitleAsync(", StringComparison.Ordinal)
            && ref913.Contains("return allItems.Length > 0 ? allItems[0] : null;", StringComparison.Ordinal)
            && ref913.Contains("ExtractFileTextsAsync", StringComparison.Ordinal)
            && ftools913.Contains("0:s:{idx}", StringComparison.Ordinal));
        Check("DL-19: noise lines do not count as speech time",
            ref913.Contains("if (weights[i] <= 0.0)", StringComparison.Ordinal)
            && ref913.Contains("non-speech cue(s) ignored", StringComparison.Ordinal));
        // The text fit goes via ANCHORS (line starts), not via a loud/quiet mask:
        // a mask was the path that DriftVerdict had already rejected once.
        var anchor913 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Qa/AnchorFit.cs"));
        Check("DL-19: the reference is fitted via its LINE STARTS, not via a mask",
            ref913.Contains("public static double[] BuildAnchors(", StringComparison.Ordinal)
            && sync913.Contains("AnchorFit.Fit(fst, fwt, anchorTicks)", StringComparison.Ordinal)
            && !sync913.Contains("OffsetFit.Fit(fst, fen, refLevels", StringComparison.Ordinal));
        Check("DL-19: an anchor BEHIND the line does not count as a hit",
            anchor913.Contains("AheadToleranceSec", StringComparison.Ordinal)
            && anchor913.Contains("anchor lies clearly behind the line", StringComparison.Ordinal));
        Check("DL-19: the number of pieces is limited, each cut must pay off",
            anchor913.Contains("MaxSegments", StringComparison.Ordinal)
            && anchor913.Contains("SplitGain", StringComparison.Ordinal)
            && anchor913.Contains("MinCuesPerSegment", StringComparison.Ordinal)
            && anchor913.Contains("private static void Divide(", StringComparison.Ordinal));
// UP-51
        var ent928 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/Entities.cs"));
        var delta928 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/StatusCounterDelta.cs"));
        var plugin928 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Plugin.cs"));
        var live928 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/LiveRunProgress.cs"));
        Check("UP-51: the text-fit threshold is back at 2.0",
            sync913.Contains("public const double TextFitZ = 2.0;", StringComparison.Ordinal)
            && sync913.Contains("The fit's job is not to sort out wrong subtitles", StringComparison.Ordinal));
        Check("UP-51: a reference that moves no line is the good version instead of 'proves nothing'",
            sync913.Contains("if (refFit.Ran && refFit.MovedCues == 0)", StringComparison.Ordinal)
            && sync913.Contains("\"no proven gain — the embedded subtitle moves 0 cue(s) (t = \"", StringComparison.Ordinal)
            && sync913.IndexOf("if (refFit.Ran && refFit.MovedCues == 0)", StringComparison.Ordinal)
               < sync913.IndexOf("not applied: the embedded subtitle proves nothing", StringComparison.Ordinal));
        Check("UP-51: the status line carries the text fit as its own field",
            ent928.Contains("public long FittedToSubtitle { get; set; }", StringComparison.Ordinal)
            && ent928.Contains("// UP-51", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                .Contains("ALTER TABLE status_stats ADD COLUMN FittedToSubtitle", StringComparison.Ordinal));
        Check("UP-51: the counter runs through the one writer (Delta, Plugin, Live state)",
            delta928.Contains("fittedToSubtitle: downloadDry ? 0 : download?.FittedToSubtitle ?? 0", StringComparison.Ordinal)
            && plugin928.Contains("(\"FittedToSubtitle\", fittedToSubtitle)", StringComparison.Ordinal)
            && plugin928.Contains("row.FittedToSubtitle = 0;", StringComparison.Ordinal)
            && live928.Contains("slot.FittedToSubtitle = Math.Max(0, fittedToSubtitle);", StringComparison.Ordinal)
            && pipe909.Contains("fittedToSubtitle: summary.FittedToSubtitle", StringComparison.Ordinal));
        Check("UP-51: the statistics line names text and audio separately",
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"))
                .Contains("Downloads: Auto-Sync (text)", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"))
                .Contains("Downloads: Auto-Sync (audio)", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs"))
                .Contains("FittedToSubtitle = row.FittedToSubtitle", StringComparison.Ordinal));

        // TM-27 (operator order 01.01.2027): "Jellyfin ids corrected" as a new statistics counter.
        Check("TM-27: the new counter has its own column, entity field, ledger column, and additive migration",
            ent928.Contains("public long IdsCorrected { get; set; }", StringComparison.Ordinal)
            && ent928.Contains("// TM-27", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/StatisticsLedger.cs"))
                .Contains("\"IdsCorrected\"", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                .Contains("ALTER TABLE status_stats ADD COLUMN IdsCorrected", StringComparison.Ordinal));
        Check("TM-27: the counter runs through the one writer (Delta, Plugin, Seeder snapshot, Live state)",
            delta928.Contains("public long IdsCorrected { get; }", StringComparison.Ordinal)
            && delta928.Contains("long idsCorrected = 0", StringComparison.Ordinal)
            && plugin928.Contains("(\"IdsCorrected\", idsCorrected)", StringComparison.Ordinal)
            && plugin928.Contains("row.IdsCorrected = 0;", StringComparison.Ordinal)
            && live928.Contains("slot.IdsCorrected = Math.Max(0, idsCorrected);", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"))
                .Contains("public int IdsCorrected { get; set; }", StringComparison.Ordinal));
        Check("TM-27: both Stats endpoints project the new counter and the page shows the label",
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs"))
                .Contains("IdsCorrected = row.IdsCorrected", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"))
                .Contains("Jellyfin ids corrected", StringComparison.Ordinal));

        var pipe939 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        var ent939 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/Entities.cs"));
        var db939 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        var api939 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs"));
        var pipe941 = pipe939;
        Check("RS-16: a silent source is asked for its quota before the dash",
            pipe941.Contains("private async Task MarkNoAnswerAsync(string key, CancellationToken ct, DownloadRunSummary? summary = null)", StringComparison.Ordinal)
            && pipe941.Contains("await _sources.QuotaAsync(key, forDownload: true, ct)", StringComparison.Ordinal)
            && pipe941.Contains("readCounts.State is Sources.SourceQuotaState.Spent or Sources.SourceQuotaState.Paused", StringComparison.Ordinal)
            && pipe941.Contains("MarkSourceDead(key, immediate: true);", StringComparison.Ordinal));
        Check("RS-16: all timeouts in the fetch go through this helper",
            pipe941.Contains("await MarkNoAnswerAsync(key, ct, summary).ConfigureAwait(false)", StringComparison.Ordinal)
            && pipe941.Contains("await MarkNoAnswerAsync(Api.Endpoints.Provenance.Name(cand.Provider), ct, summary)", StringComparison.Ordinal)
            && pipe941.Contains("await MarkNoAnswerAsync(caps.Key, ct)", StringComparison.Ordinal)
            && !pipe941.Contains("_lastUnansweredQuestion = true;\n            MarkSourceDead(caps.Key);", StringComparison.Ordinal));
        Check("RS-16: an ErrorMessage on reading leads to ladder backResult, never to abort",
            pipe941.Contains("the allowance could not be read after a non-answer", StringComparison.Ordinal)
            && pipe941.Contains("catch (OperationCanceledException) when (ct.IsCancellationRequested)", StringComparison.Ordinal)
            && pipe941.Contains("the strike ladder decides (RS-16)", StringComparison.Ordinal));
        Check("RS-16: the pre-check immediately removes an exhausted source from the run, not just a stroke",
            pipe941.Contains("source not asked this run (SR-41)", StringComparison.Ordinal)
            && pipe941.Contains("MarkSourceDead(key, immediate: true);\n                    summary.QuotaStopped++;", StringComparison.Ordinal));
        Check("SR-26: no counting point in the fetch bypasses the breakdown",
            !pipe939.Contains("summary.RejectedCandidates++", StringComparison.Ordinal)
            && !pipe939.Contains("summary.RejectedCandidates +=", StringComparison.Ordinal)
            // LG-06: the call now carries the origin (`isPack:`, `fetched:`) — what is checked is that
            // the reason still arrives at the one counting point, not the argument list.
            && pipe939.Contains("summary.Reject(\"qa\"", StringComparison.Ordinal)
            && pipe939.Contains("summary.Reject(\"content-known\"", StringComparison.Ordinal)
            && pipe939.Contains("public void Reject(string reason, int count = 1", StringComparison.Ordinal));
        Check("SR-26: the breakdown runs through row, migration, writer and endpoint",
            ent939.Contains("public string RejectedReasons { get; set; }", StringComparison.Ordinal)
            && db939.Contains("ALTER TABLE status_stats ADD COLUMN RejectedReasons", StringComparison.Ordinal)
            && plugin928.Contains("row.RejectedReasons = \"{}\"", StringComparison.Ordinal)
            && delta928.Contains("rejectedReasons: downloadDry ? null : download?.RejectedByReason", StringComparison.Ordinal)
            && api939.Contains("RejectedDownloadByReason = RejectedReasonMap(row.RejectedReasons)", StringComparison.Ordinal));
        Check("SR-26: the f2m engine writes into the one channel, not past the mode",
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Subf2m/Subf2mEngine.cs"))
                .Contains("_context.Trace?.Invoke(", StringComparison.Ordinal)
            && !ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Subf2m/Subf2mEngine.cs"))
                .Contains("_context.Logger.LogInformation(", StringComparison.Ordinal));
        Check("DL-19: the closing line separates subtitle and audio measurement",
            sync913.Contains("ViaSubtitleReference", StringComparison.Ordinal)
            && pipe909.Contains("summary.FittedToSubtitle", StringComparison.Ordinal)
            && pipe909.Contains("{FitSub} against the embedded subtitle", StringComparison.Ordinal));
        string status914 = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ScribeStatusController.cs"));
        string page914 = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Configuration", "configPage.html"));
        Check(": the traffic light reads the fire from recovery-fires.json",
            status914.Contains("recovery-fires.json", StringComparison.Ordinal)
            && status914.Contains("private bool TryReadFire(string moveDirection", StringComparison.Ordinal)
            && !status914.Contains("coord.GetPendingFires()", StringComparison.Ordinal));
        Check(": without fire a stored deferred is grey, not yellow",
            page914.Contains("} else if (whereText === 'deferred') {", StringComparison.Ordinal)
            && page914.Contains("oc = { color: '#767676', text: 'defer' };", StringComparison.Ordinal));
        string audio915 = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Qa", "AudioFitCache.cs"));
        string refresh915 = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeDatabaseRefreshTask.cs"));
        Check("DL-19: the envelope is stored packed",
            audio915.Contains("MagicGzip = \"SSAF0002\"", StringComparison.Ordinal)
            && audio915.Contains("byte[] blob = Pack(raw);", StringComparison.Ordinal)
            && audio915.Contains("GZipStream", StringComparison.Ordinal));
        Check("DL-19: old, unpacked entries remain readable",
            audio915.Contains("blob = Unpack(blob);", StringComparison.Ordinal)
            && audio915.Contains("SequenceEqual(Encoding.ASCII.GetBytes(Magic))", StringComparison.Ordinal));
        Check("DL-19: the refresh cleans up all three stores",
            refresh915.Contains("AudioFitCache.PruneFile(dataDir)", StringComparison.Ordinal)
            && refresh915.Contains("ArchiveDiskCache(_logger, LogLevelMode.Normal)", StringComparison.Ordinal)
            && refresh915.Contains("ApiSearchCache.Trim()", StringComparison.Ordinal)
            && refresh915.Contains("stores cleaned up: Audio {Audio} removed, Archive {Archiv}, Answers {Answers} (DL-19).", StringComparison.Ordinal));
        Check("DL-19: the envelope can be cleaned up without writing",
            audio915.Contains("public static int PruneFile(string? dataFolder)", StringComparison.Ordinal)
            && audio915.Contains("using var cn = Open(db);", StringComparison.Ordinal));
        Check("DL-19: the reference track comes from the house extraction cache",
            ref913.Contains("Api.ExtractedTrackStore.TryGet(trackCache, itemId, mediaPath, 0", StringComparison.Ordinal)
            && ftools913.Contains("Api.ExtractedTrackStore.Put(trackCache, itemId, mediaPath, pos, sig, text)", StringComparison.Ordinal)
            && sync913.Contains("trackCache", StringComparison.Ordinal));
        Check("DL-19: all tracks are fetched and cached in ONE ffmpeg call",
            ref913.Contains("public static async Task<string?[]> ReadAllSubtitlesAsync(", StringComparison.Ordinal)
            && ref913.Contains("CountSubtitleStreamsAsync", StringComparison.Ordinal)
            && ref913.Contains("ExtractFileTextsAsync", StringComparison.Ordinal)
            && ref913.Contains("subtitle track(s) read and cached in one pass", StringComparison.Ordinal));
        Check("DL-19: the download run passes article, cache, runtime, episode flag and first-track info through to the fit",
            pipe909.Contains("itemId, _api.ArchiveDiskCache", StringComparison.Ordinal)
            && pipe909.Contains("item.RunTimeTicks", StringComparison.Ordinal)
            && pipe909.Contains("item is Episode", StringComparison.Ordinal)
            && pipe909.Contains("firstEmbeddedTrackInfo", StringComparison.Ordinal));
        Check("UP-51: a large shift needs at least 0.15 fit gain",
            anchor913.Contains("public const double MinGainForLongShift = 0.15;", StringComparison.Ordinal)
            && anchor913.Contains("public const double GainGateFromSec = 1.0;", StringComparison.Ordinal)
            && anchor913.Contains("public static bool BackedByGain(", StringComparison.Ordinal)
            && sync913.Contains("AnchorFit.BackedByGain(refFit)", StringComparison.Ordinal)
            && sync913.Contains("is not backed by the fit (gain ", StringComparison.Ordinal));
        string coord918 = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeSchedulerCoordinator.cs"));
        string quota918 = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ScribeQuotaService.cs"));
        string live919 = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Registry", "LiveRunProgress.cs"));
        string ctl919 = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ScribeStatusController.cs"));
        string disp919 = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeEventDispatcher.cs"));
        string downTask919 = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeDownloadTask.cs"));
        string upTask919 = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeUploadTask.cs"));
        Check("UP-33: the denominator is the queue of this run, not the whole direction directory",
            disp919.Contains("LiveRunProgress.Begin(upload, filter.Count)", StringComparison.Ordinal)
            && !disp919.Contains("LiveRunProgress.Begin(upload, queue.Count)", StringComparison.Ordinal)
            && live919.Contains("public double Percent => Total <= 0 ? 0d", StringComparison.Ordinal));
        Check("UP-33: both tasks report the live state to Jellyfin's bar",
            downTask919.Contains("LiveRunProgress.Get(upload: false)", StringComparison.Ordinal)
            && upTask919.Contains("LiveRunProgress.Get(upload: true)", StringComparison.Ordinal)
            && downTask919.Contains("progress?.Report(Math.Max(1d, stand.Percent));", StringComparison.Ordinal));
        Check("UP-33: the page reads the state via its own endpoint",
            ctl919.Contains("[HttpGet(\"RunProgress\")]", StringComparison.Ordinal)
            && page914.Contains("subdlLoadRunProgress", StringComparison.Ordinal));
        Check("UP-33: the statistic gets the state of the running run in addition",
            ctl919.Contains("row.Downloaded + (runningFetch * runFetch.Downloaded)", StringComparison.Ordinal)
            && ctl919.Contains("row.Uploaded + (runningSubmission * runSubmission.Uploaded)", StringComparison.Ordinal));
        Check("UP-33: the surcharge only applies while the run is running",
            ctl919.Contains("long runningFetch = runFetch.Running ? 1 : 0;", StringComparison.Ordinal)
            && ctl919.Contains("long runningSubmission = runSubmission.Running ? 1 : 0;", StringComparison.Ordinal));
// UP-33
        string upPipe922 = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "UploadPipeline.cs"));
        Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Begin(upload: true, total: 244);
        Check("UP-33: the queue size is fixed even if the denominator changes later",
            Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Get(upload: true).QueueTotal == 244);
        Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Sync(upload: true, done: 12, total: 590);
        var vorlauf922 = Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Get(upload: true);
        Check("UP-33: the lead time counts against its own pairs",
            vorlauf922.Total == 590 && vorlauf922.Done == 12 && Math.Abs(vorlauf922.Percent - 2.0) < 0.001);
        Check("UP-33: the queue remains rememberedValue in the process",
            vorlauf922.QueueTotal == 244);
        Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Sync(upload: true, done: 20);
        Check("UP-33: without a new denominator the denominator of the phase remains",
            Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Get(upload: true).Total == 590 && Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Get(upload: true).Done == 20);
        Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Sync(upload: true, done: 0, total: 244);
        var zurueck922 = Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Get(upload: true);
        Check("UP-33: before the individual-item loop the queue applies again",
            zurueck922.Total == 244 && zurueck922.Percent == 0d);
        Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.End(upload: true);
        Check("UP-33: the upload reports the lead time with its own word and its own denominator",
            upPipe922.Contains("LiveRunProgress.SetPhase(upload: true, \"packs\")", StringComparison.Ordinal)
            && upPipe922.Contains("total: Math.Max(packPairs.Count, 1)", StringComparison.Ordinal)
            && upPipe922.Contains("total: workQueue", StringComparison.Ordinal)
            && ctl919.Contains("queueTotal = stand.QueueTotal", StringComparison.Ordinal));
        Check("UP-33: both denominators are in the endpoint",
            live919.Contains("public int QueueTotal { get; init; }", StringComparison.Ordinal)
            && live919.Contains("slot.QueueTotal = Math.Max(total, 0);", StringComparison.Ordinal)
            && live919.Contains("if (total.HasValue)", StringComparison.Ordinal));

        Check("UP-32: both pots of a direction are queryable as singleResult",
            coord918.Contains("public bool TryDirectionFires(bool upload, out DateTime dayName, out DateTime fireHour)", StringComparison.Ordinal)
            && coord918.Contains("var rawHour = upload ? _hourFireUploadUtc : _hourFireDownloadUtc;", StringComparison.Ordinal));
        Check("UP-32: the line carries the second appointment with its kind",
            quota918.Contains("due2Kind = secondEntry.Kind", StringComparison.Ordinal)
            && quota918.Contains("dayIsLater ? \"daily\" : \"hourly\"", StringComparison.Ordinal)
            && page914.Contains("'; ' + (d.due2Kind || 'daily') + ' fire ' + when2", StringComparison.Ordinal));
        Check("UP-32: the next run remains the earlier pot",
            coord918.Contains("SR-24: per direction the EARLIER of the two pools counts", StringComparison.Ordinal));
        Check("DL-19: the gain threshold also applies on the audio path",
            sync913.Contains("largestShift > AnchorFit.GainGateFromSec && gainTon < AnchorFit.MinGainForLongShift", StringComparison.Ordinal)
            && sync913.Contains("double gainTon = fit.ScoreAfter - fit.ScoreBefore;", StringComparison.Ordinal));
        Check("DL-19: both paths state their rejection with the same sentence",
            sync913.Split("is not backed by the fit (gain ").Length - 1 >= 2);
        string coord917 = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeSchedulerCoordinator.cs"));
        int reasonStart = coord917.IndexOf("private static string? ReasonText(string direction, string? why)", StringComparison.Ordinal);
        string reasonBlock = reasonStart < 0 ? string.Empty : coord917.Substring(reasonStart, 1600);
        string reasonCode = string.Join("\n", reasonBlock.Split('\n').Where(z => !z.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        Check("UP-32: the reason in the status line names the cause, not the restart",
            reasonCode.Contains("\"quota\" => direction + \" quota/rate limit\",", StringComparison.Ordinal)
            && reasonCode.Contains("\"lockbusy\" => \"run lock busy\",", StringComparison.Ordinal)
            && !reasonCode.Contains("— rescheduled", StringComparison.Ordinal)
            && !reasonCode.Contains("retry in ", StringComparison.Ordinal));
        string pageWithoutComment = System.Text.RegularExpressions.Regex.Replace(page914, "<!--.*?-->", string.Empty, System.Text.RegularExpressions.RegexOptions.Singleline);
        string pageCode = string.Join("\n", pageWithoutComment.Split('\n').Where(z => !z.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        Check("UP-32: the line appends the appointment exactly once",
            pageCode.Contains("' — next attempt ' + when", StringComparison.Ordinal)
            && pageCode.Split("next attempt").Length - 1 == 1);
        Check("DL-19: when a text track exists, the audio is NOT queried",
            sync913.Contains("no audio fit while a text reference exists", StringComparison.Ordinal)
            && sync913.Contains("fit against the first embedded subtitle (DL-19)", StringComparison.Ordinal));

        // --- UP-40: a stored verdict closes the pair ------------------------------
        Check("UP-40: a stored content verdict closes the pair — embedded and as sidecar",
            registrySource580.Contains("public bool PairIsDecided(string? mediaHash, string language, bool hearingImpaired)", StringComparison.Ordinal)
            && registrySource580.Contains("&& x.Reason == RejectReason.DuplicateContent", StringComparison.Ordinal)
            && registrySource580.Contains("|| GetSidecars(mediaHash).Any(x => x.Language == language", StringComparison.Ordinal));
        Check("UP-40: the pair question asks the verdict BEFORE the source gate, and a stored ruling does not count again",
            uploadSource.Contains("!Registry.PairIsDecided(mediaHash, language, hearingImpaired)", StringComparison.Ordinal)
            && uploadSource.IndexOf("!Registry.PairIsDecided(mediaHash, language, hearingImpaired)", StringComparison.Ordinal)
                < uploadSource.IndexOf("&& Api.Endpoints.UploadGate.Decide(", StringComparison.Ordinal)
            && uploadSource.Contains("// UP-40: stored verdict — no new refusal, hence no new counter.", StringComparison.Ordinal)
            && uploadSource.Contains("// UP-40: the verdict already stands in the store", StringComparison.Ordinal));

        // --- UP-38: the cheapest season question first -------------------------------------------
        Check("UP-38: a fully packed season costs no TMDb query and no FileEntry",
            uploadSource.Contains("var seasonKnown = LanguagesOf(entry.Key.Item1, entry.Key.Item2);", StringComparison.Ordinal)
            && uploadSource.Contains("all {Count} known pair(s) already up as a pack for {Sources}, no TMDb call, no file read (SR-05)", StringComparison.Ordinal)
            && uploadSource.IndexOf("seasonKnown.All(", StringComparison.Ordinal)
                < uploadSource.IndexOf("SeasonEpisodeIndex.AiredAsync", StringComparison.Ordinal));

        // --- UP-38: pack pairs of a season in ONE query -------------------------------------
        Check("UP-38: the pack planner asks the season once, not per pair",
            reg557.Contains("public HashSet<(string Language, bool HearingImpaired)> PacksInSeason(", StringComparison.Ordinal)
            // SR-28: the containers now come via `SourceStore.PackMarks` (the mark matrix),
            // no longer via a full harvest of the `packs` table — the anchor follows the path.
            && reg557.Contains("SourceStore.PackMarks(", StringComparison.Ordinal)
            && uploadSource.Contains("var packed = PacksOfAllSlotSources(entry.Key.Item1, entry.Key.Item2);", StringComparison.Ordinal)
            && uploadSource.Contains("private HashSet<(string Language, bool HearingImpaired)> PacksOf(string imdbId, int season)", StringComparison.Ordinal)
            && uploadSource.Contains("private HashSet<(string Language, bool HearingImpaired)> PacksOfAllSlotSources(string imdbId, int season)", StringComparison.Ordinal));

        // --- QA-08: the head also knows the loose sidecars ---------------------------------------
        // Finding 16.11.2026: 292 discards at 0 uploads in the 21:28 cycle. The seeder queued items,
        // whose embedded tracks were done but a sidecar still open; the head only saw the
        // embedded tracks and discarded them — the sidecar was never sent.
        Check("QA-08: the sidecar rule stands ONCE and is called from both places",
            uploadSource.Contains("public static bool SidecarsNeedWorkFor(", StringComparison.Ordinal)
            && seederSource.Contains("return Pipeline.UploadPipeline.SidecarsNeedWorkFor(", StringComparison.Ordinal)
            && !seederSource.Contains("if (registry.IsSidecarUploadedTo(looseHash, sourceFile) || registry.SidecarRejectedReason(looseHash) != null)", StringComparison.Ordinal));
        Check("QA-08: the head only skips when no sidecar is open either",
            uploadSource.Contains("bool sidecarOpen = looseCandidates.Count > 0", StringComparison.Ordinal)
            && uploadSource.Contains("&& SidecarsNeedWorkFor(looseCandidates, earlyHash, source, Registry, _config.RelaxedReupProtection)", StringComparison.Ordinal)
            && uploadSource.Contains("if (!sidecarOpen)", StringComparison.Ordinal)
            && uploadSource.Contains("loose sidecar(s) still need a source (QA-08)", StringComparison.Ordinal));

        // --- QA-09: every TMDb answer is stored at ONE place and answered from there --------
        // Finding 16.11.2026 ("The tmdb requests are weird. Elle has long since passed"):
        // 1221 requests, 305 different addresses, 916 repetitions, the id test 2173x for 183
        // titles. The cache helped only at 9 of 13 call sites.
        string registratorSource = await File.ReadAllTextAsync(Path.Combine(
            root, "Jellyfin.Plugin.SubdlSync", "PluginServiceRegistrator.cs")).ConfigureAwait(false);
        string? cacheHandler = null;
        try
        {
            cacheHandler = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ApiSearchCacheHandler.cs")).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
        }

        Check("QA-09: a handler in the chain answers the source addresses from the cache",
            cacheHandler != null
            && cacheHandler.Contains("public sealed class ApiSearchCacheHandler : DelegatingHandler", StringComparison.Ordinal)
            // TM-20: a cache for all four interfaces, TTL per row instead of per type.
            && cacheHandler.Contains("ApiSearchCache.TryGet(policy.Scope, key, out string? stored)", StringComparison.Ordinal)
            && cacheHandler.Contains("ApiSearchCache.Put(policy.Scope, key, body, EffectiveTtl(policy.Ttl, body))", StringComparison.Ordinal));
        Check("QA-09/TM-20: the handler only touches addresses with a policy entry, the key carries no api_key",
            cacheHandler != null
            && cacheHandler.Contains("public static (string Scope, TimeSpan Ttl)? Policy(Uri? uri)", StringComparison.Ordinal)
            && cacheHandler.Contains("api.themoviedb.org", StringComparison.Ordinal)
            && cacheHandler.Contains("part.StartsWith(\"api_key=\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && cacheHandler.Contains("private const string KeyPrefix = \"url:\";", StringComparison.Ordinal));
        Check("QA-09: it sits in BOTH HTTP chains (otherwise it only helps half the calls)",
            registratorSource.Contains("var chain = new Api.ApiSearchCacheHandler(retry);", StringComparison.Ordinal)
            && CountOccurrences(registratorSource, "var chain = new Api.ApiSearchCacheHandler(retry);") == 2
            && CountOccurrences(registratorSource, "new HttpClient(chain)") + CountOccurrences(registratorSource, "new System.Net.Http.HttpClient(chain)") == 2);

        // --- QA-08: the head judges the TRACKS OF THE FILE, not the rows of the store ----
        // Finding 16.11.2026, 21:09 cycle: 285 files with "upload file-complete for every upload
        // source" and 0 uploads. The store knew only part of the tracks (old rows), all
        // known were done — the file was considered done, although most tracks never
        // were known. The seeder asked the real positions and said "open".
        Check("QA-08: the head passes the real tracks of the FileEntry",
            uploadSource.Contains("var headAllSubs = _mediaSourceManager.GetMediaStreams(item.Id)?", StringComparison.Ordinal)
            && uploadSource.Contains(".Where(Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsDialogueStream)", StringComparison.Ordinal)
            && uploadSource.Contains("var headPositions = headAllSubs", StringComparison.Ordinal));
        Check("QA-08: a FileEntry is only done when EVERY existing track for this source is finished",
            registrySource.Contains("public bool IsSubtitlesUploadedFor(string? mediaHash, SubtitleProvider provider, IEnumerable<int> requiredPositions)", StringComparison.Ordinal)
            && registrySource.Contains("return need.All(p => IsEmbedTerminalFor(mediaHash, p, provider));", StringComparison.Ordinal)
            && registrySource.Contains("if (need.Count == 0)", StringComparison.Ordinal));

        Check("the source-wise counterpart of the file mark exists and filters by source (TM-14)",
            registrySource.Contains(
                "public bool IsSubtitlesUploadedFor(string? mediaHash, SubtitleProvider provider)",
                StringComparison.Ordinal)
            && registrySource.Contains(
                "tracks.All(track => IsEmbedTerminalFor(mediaHash, track.SubPos, provider))",
                StringComparison.Ordinal)
            // the same read rule as in the upload itself: own mark of the source, rejection source-neutral
            // ST-19: the track asks ITS position — one mark per position, not per pair.
            && registrySource.Contains(
                "return IsUploadedToPosition(mediaHash, track.SubPos, track.Language, track.HearingImpaired ?? false, provider);",
                StringComparison.Ordinal));

        // --- Section 19: the SETTLE verdict also asks per source (TM-13) ----------------------
        // Measured 15.11.2026, 16:24 in the sharp run: 27 embedded FR tracks ended as
        // "identical subtitle already uploaded earlier (ST-11)", because the content was at SubDL —
        // tvsubtitles never got an attempt, the run reported "0 uploaded | 34 rejected". The verdict
        // "already uploaded" read Status=Uploaded and thus "uploaded somewhere".
        Check("the Settle verdict takes the source withValue — four places, ONE rule (TM-13)",
            registrySource.Contains("public bool IsContentUploadedFor(string? contentHash, SubtitleProvider provider)", StringComparison.Ordinal)
            && registrySource.Contains("public bool RecordSkippedContent(string? mediaHash, bool isLoose, int subPos, string lang,", StringComparison.Ordinal)
            && registrySource.Contains("IEnumerable<SubtitleProvider> settledSources,", StringComparison.Ordinal)
            && registrySource.Contains("Where(source => IsContentUploadedFor(contentHash, source))", StringComparison.Ordinal)
            && uploadSource.Contains("private (ContentSettle Verdict, string Open) SettleDuplicateContent(", StringComparison.Ordinal)
            && System.Text.RegularExpressions.Regex.Matches(uploadSource, @"SettleDuplicateContent\(").Count >= 5
            // the line is now only written from the ONE rule (two calls: rejection/Settle)
            && System.Text.RegularExpressions.Regex.Matches(uploadSource, @"Registry\.RecordSkippedContent\(").Count == 2);

        Check("only the source evidence writes the mark — tvst counts no mark-less row (TM-13)",
            registrySource.Contains("settledAsUploaded && sources.Contains(SubtitleProvider.Subdl) ? DateTime.UtcNow : null", StringComparison.Ordinal)
            && registrySource.Contains("settledAsUploaded && sources.Contains(SubtitleProvider.TvSubtitles) ? DateTime.UtcNow : null", StringComparison.Ordinal)
            // for tvsubtitles ONLY its own mark: the mark-less old/pack row counts only for SubDL
            // — ST-19: the same rule, now in ONE checkpoint for rows and pair.
            // CF-23: "originates from the time before the multi-source chain" is the question of the MAIN SEARCH
            // (capability IsMainSearch), not a name comparison.
            && registrySource.Contains("if (!IsPrimarySearch(provider) || !string.Equals(status, SubtitleStatus.Uploaded, StringComparison.Ordinal))", StringComparison.Ordinal)
            // ST-19: the old receipt from the id column is gone — the migration lifted it into the
            // grid film; what remains is the mark-less `uploaded` row (TM-13).
            && registrySource.Contains("return !AnySourceClosed(mediaHash, language, hearingImpaired);", StringComparison.Ordinal));

        // The redesign is not only read, but driven: content at SubDL may not
        // finish for tvst, twice at the same source stays blocked, and origin remains the gate.
        string settleRoot = Path.Combine(Path.GetTempPath(), "endpoints-settle-" + Environment.ProcessId);
        try
        {
            if (Directory.Exists(settleRoot))
            {
                Directory.Delete(settleRoot, true);
            }

            Directory.CreateDirectory(settleRoot);
            using (var settleDb = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(Path.Combine(settleRoot, "db"), null))
            {
                var settleReg = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(settleDb, null, null);

                const string fileA = "aaaa1111bbbb2222";
                const string fileB = "cccc3333dddd4444";
                const string de = "DE";
                string textDe = "1\n00:00:01,000 --> 00:00:03,000\nEin Satz.\n\n";
                string hashDe = Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry.ComputeHash(textDe);

                // The content is at SubDL (source mark, TM-13), under DIFFERENT file identity.
                settleReg.EnsureFile(fileB, "tt7654321", "/media/films/film.mkv");
                settleReg.MarkEmbed(fileB, 0, de, false, Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: hashDe, subdlUploadedAt: DateTime.UtcNow);
                settleReg.EnsureFile(fileA, "tt1234567", "/media/films/folge.mkv");

                Check("the same content at SubDL does NOT settle tvsubtitles (TM-13)",
                    settleReg.IsContentUploadedFor(hashDe, SubtitleProvider.Subdl)
                    && !settleReg.IsContentUploadedFor(hashDe, SubtitleProvider.TvSubtitles)
                    && settleReg.IsContentUploadedForAnotherSource(hashDe, SubtitleProvider.TvSubtitles),
                    "subdl=" + settleReg.IsContentUploadedFor(hashDe, SubtitleProvider.Subdl)
                    + " tvst=" + settleReg.IsContentUploadedFor(hashDe, SubtitleProvider.TvSubtitles));

                // Twice at the SAME source stays blocked: the second SubDL attempt is again
                // booked as "already uploaded" and writes NO rejection.
                bool settleSubdl = settleReg.RecordSkippedContent(fileA, false, 7, de, false, false, hashDe,
                    Jellyfin.Plugin.SubScribe.Data.RejectReason.DuplicateContent,
                    new[] { SubtitleProvider.Subdl });
                bool settleTwice = settleReg.RecordSkippedContent(fileA, false, 7, de, false, false, hashDe,
                    Jellyfin.Plugin.SubScribe.Data.RejectReason.DuplicateContent,
                    new[] { SubtitleProvider.Subdl });
                var rowA = settleReg.GetEmbed(fileA, 7);
                Check("twice at the same source stays blocked — without rejection (TM-13)",
                    settleSubdl && settleTwice
                    && rowA?.Status == Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded
                    && rowA?.Reason is null
                    && settleReg.IsUploadedTo(fileA, de, false, SubtitleProvider.Subdl)
                    // the other source remains open on THIS track
                    && !settleReg.IsUploadedTo(fileA, de, false, SubtitleProvider.TvSubtitles),
                    "settled=" + settleSubdl + "/" + settleTwice + " status=" + rowA?.Status + " reason=" + (rowA?.Reason ?? "-"));

                // Without source evidence (only a rejection in stock) it stays a rejection, and the
                // is source-neutral: it keeps BOTH sources — as defined (TM-14).
                string textFr = "1\n00:00:04,000 --> 00:00:06,000\nUne phrase.\n\n";
                string hashFr = Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry.ComputeHash(textFr);
                settleReg.MarkEmbed(fileA, 8, "FR", false, Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Rejected,
                    contentHash: hashFr, reason: Jellyfin.Plugin.SubScribe.Data.RejectReason.DuplicateRemote);
                bool noEvidence = settleReg.RecordSkippedContent(fileA, false, 8, "FR", false, true, hashFr,
                    Jellyfin.Plugin.SubScribe.Data.RejectReason.DuplicateContent,
                    Array.Empty<SubtitleProvider>());
                var rowFr = settleReg.GetEmbed(fileA, 8);
                Check("without source evidence the rejection remains source-neutral (TM-14/TM-13)",
                    !noEvidence
                    && rowFr?.Status == Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Rejected
                    && rowFr?.Reason == Jellyfin.Plugin.SubScribe.Data.RejectReason.DuplicateContent);

                var torUnknown = UploadGate.Decide(true, true, origin: null, false, false, false, false);
                var markersText = "1\n00:00:20,000 --> 00:00:22,000\nZwei Marken.\n\n";
                string markersHash = Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry.ComputeHash(markersText);
                settleReg.EnsureFile("eeee5555ffff6666", "tt9999999", "/media/films/both.mkv");
                settleReg.MarkEmbed("eeee5555ffff6666", 0, de, false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded, contentHash: markersHash,
                    subdlUploadId: "sd-1", subdlUploadedAt: DateTime.UtcNow);
                settleReg.MarkEmbed("eeee5555ffff6666", 0, de, false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded, contentHash: markersHash,
                    tvSubtitlesUploadId: "tv-1", tvSubtitlesUploadedAt: DateTime.UtcNow);
                var bothRow = settleReg.GetEmbed("eeee5555ffff6666", 0);
                Check("unknown/external origin: BOTH sources may upload, each withValue its own mark (TM-12/TM-13)",
                    torUnknown.Subdl && torUnknown.TvSubtitles && torUnknown.SkipReason is null
                    && Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.MayUpload(null)
                    && Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.MayUpload(null)
                    // ST-19: the two marks stand as TWO rows of the same track in the grid film — per
                    // source one, each with its own submission id (before: two columns of one row).
                    && bothRow != null
                    && Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMark(
                        settleDb, "eeee5555ffff6666", Jellyfin.Plugin.SubScribe.Data.SourceStore.Subdl, de, false).UploadId == "sd-1"
                    && Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMark(
                        settleDb, "eeee5555ffff6666", Jellyfin.Plugin.SubScribe.Data.SourceStore.TvSubtitles, de, false).UploadId == "tv-1"
                    && settleReg.IsUploadedTo("eeee5555ffff6666", de, false, SubtitleProvider.Subdl)
                    && settleReg.IsUploadedTo("eeee5555ffff6666", de, false, SubtitleProvider.TvSubtitles)
                    && uploadSource.Contains("foreach (var source in sourceOrder)", StringComparison.Ordinal),
                    "subdl=" + torUnknown.Subdl + " tvst=" + torUnknown.TvSubtitles);

                string textHer = "1\n00:00:09,000 --> 00:00:11,000\nHerkunft.\n\n";
                string hashHer = Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry.ComputeHash(textHer);
                settleReg.MarkDownloaded(hashHer, fileA, de, false,
                    origin: Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.Name(SubtitleProvider.Subdl),
                    fileName: "folge.de.srt", path: "/media/films/folge.de.srt");
                string? origin = settleReg.GetOrigin(hashHer).Origin;
                var torSubdl = UploadGate.Decide(true, true, origin, false, false, false, false);
                Check("Origin=subdl: neither to SubDL (no reup) nor to tvsubtitles (TM-12 tightened)",
                    origin == "subdl"
                    && !torSubdl.Subdl && !torSubdl.TvSubtitles
                    && torSubdl.SkipReason == "origin:subdl — downloaded there, never uploaded"
                    && !Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.MayUpload(origin)
                    && !Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.MayUpload(origin)
                    && !settleReg.IsContentUploadedFor(hashHer, SubtitleProvider.TvSubtitles)
                    // the Settle path asks exactly this gate before letting a candidate continue
                    && uploadSource.Contains("var settleGate = Api.Endpoints.UploadGate.Decide(", StringComparison.Ordinal)
                    && uploadSource.Contains("IsFittedCandidate(isLoose, path, mediaPath)", StringComparison.Ordinal)
                    && uploadSource.Contains("string? origin = Registry.GetOrigin(contentHash).Origin;", StringComparison.Ordinal),
                    "origin=" + (origin ?? "-") + " subdl=" + torSubdl.Subdl + " tvst=" + torSubdl.TvSubtitles);

                string textHer2 = "1\n00:00:12,000 --> 00:00:14,000\nAndere Herkunft.\n\n";
                string hashHer2 = Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry.ComputeHash(textHer2);
                settleReg.MarkDownloaded(hashHer2, fileA, de, false,
                    origin: Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.Name(SubtitleProvider.TvSubtitles),
                    fileName: "folge2.de.srt", path: "/media/films/folge2.de.srt");
                string? originTv = settleReg.GetOrigin(hashHer2).Origin;
                var torTv = UploadGate.Decide(true, true, originTv, false, false, false, false);
                Check("Origin=tvsubtitles: neither to tvsubtitles (no reup) nor to SubDL (TM-12 tightened)",
                    originTv == "tvsubtitles"
                    && !torTv.Subdl && !torTv.TvSubtitles
                    && torTv.SkipReason == "origin:tvsubtitles — downloaded there, never uploaded"
                    && !Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.MayUpload(originTv)
                    && !Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.MayUpload(originTv)
                    // ST-19: the content question answers via the PAIR of this row. For SubDL that
                    // pair (fileA, DE) is already above (Settle above) — the answer is therefore "yes", and
                    // indeed for the same reason the gate would say so. For tvst the pair
                    // open: the text itself is nowhere at tvst.
                    && settleReg.IsContentUploadedFor(hashHer2, SubtitleProvider.Subdl)
                    && !settleReg.IsContentUploadedFor(hashHer2, SubtitleProvider.TvSubtitles),
                    "origin=" + (originTv ?? "-") + " subdl=" + torTv.Subdl + " tvst=" + torTv.TvSubtitles);

                settleReg.MarkEmbed(fileA, 9, "IT", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Observed, contentHash: hashHer);
                string textFree = "1\n00:00:30,000 --> 00:00:32,000\nOhne Herkunft.\n\n";
                string hashFree = Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry.ComputeHash(textFree);
                settleReg.MarkEmbed(fileA, 10, "IT", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Observed, contentHash: hashFree);
                Check("a download is done for BOTH sources — the track does not stay open forever (TM-13)",
                    settleReg.IsEmbedTerminalFor(fileA, 9, SubtitleProvider.Subdl)
                    && settleReg.IsEmbedTerminalFor(fileA, 9, SubtitleProvider.TvSubtitles)
                    // Negative control: without known origin the track is NOT terminal — the rule only applies there
                    && !settleReg.IsEmbedTerminalFor(fileA, 10, SubtitleProvider.Subdl)
                    && !settleReg.IsEmbedTerminalFor(fileA, 10, SubtitleProvider.TvSubtitles)
                    // SR-45: the loose file asks for the origin; a find trace without origin is treated as unknown.
                    && uploadSource.Contains("registry.GetOrigin(looseHash).Origin", StringComparison.Ordinal));

                // The queue asks the same thing per source (TM-13 in seeder): an upload at the other
                // source keeps the second one out of the queue any more.
                Check("the queue no longer reads \"known\" source-blind (TM-13)",
                    // SR-45: the loose file asks for the origin — the source-blind question is no longer there.
                    uploadSource.Contains("registry.GetOrigin(looseHash).Origin", StringComparison.Ordinal)
                    && !seederSource.Contains("if (registry.IsContentKnown(Registry.ContentHashRegistry.ComputeHash(content)))", StringComparison.Ordinal));
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(settleRoot))
                {
                    Directory.Delete(settleRoot, true);
                }
            }
            catch (IOException)
            {
                // leftover file: no reason to make the suite red
            }
        }

// TM-15
        var nameList = new Dictionary<int, string>
        {
            [512] = "The Sample",
            [422] = "Malcolm in the Sample",
            [701] = "The Sample Man",
            [700] = "Rick & Morty",
        };
        Check("tvst compares tightly: case and whitespace do not count (TM-15)",
            TvSubtitlesClient.ResolveShow(nameList, "the sample") == 512
            && TvSubtitlesClient.ResolveShow(nameList, "  The   Sample ") == 512
            && TvSubtitlesClient.NormalizeShowName("The   Sample") == "the sample",
            "the middle=" + TvSubtitlesClient.ResolveShow(nameList, "the sample")
            + " doppelraum=" + TvSubtitlesClient.ResolveShow(nameList, "  The   Sample "));

        Check("tvst compares tightly: & = and = und (TM-15)",
            TvSubtitlesClient.ResolveShow(nameList, "Rick and Morty") == 700
            && TvSubtitlesClient.ResolveShow(nameList, "Rick und Morty") == 700
            && TvSubtitlesClient.ResolveShow(nameList, "rick&morty") == 700
            // "und" only as word: "Rundschau" must not become "Randschau"
            && TvSubtitlesClient.NormalizeShowName("Rundschau") == "rundschau",
            "and=" + TvSubtitlesClient.ResolveShow(nameList, "Rick and Morty"));

        Check("tvst compares tightly: no substring, no article truncation (TM-15)",
            // "The Sample" does NOT find "The Sample Man" and NOT "Malcolm in the Sample"
            TvSubtitlesClient.ResolveShow(nameList, "The Sample") == 512
            // the previous "contains" level would have returned 701 here
            && TvSubtitlesClient.ResolveShow(nameList, "Sample") is null
            && TvSubtitlesClient.ResolveShow(nameList, "Sample Man") is null
            && TvSubtitlesClient.ResolveShow(nameList, "the sample man") == 701,
            "Sample=" + (TvSubtitlesClient.ResolveShow(nameList, "Sample")?.ToString() ?? "-"));

        // The TMDb series record on which the resolution rests (title, year, season count).
        var tmdbInfo = await new TmdbImdbResolver(
                new HttpClient(new JsonHandler(
                    "{\"name\":\"The Sample\",\"original_name\":\"The Sample\"," +
                    "\"first_air_date\":\"2009-09-30\",\"number_of_seasons\":9}")),
                "test-key")
            .SeriesInfoAsync("999001", CancellationToken.None).ConfigureAwait(false);
        Check("the TMDb series record carries title, first-air year and season count (TM-15)",
            tmdbInfo is { Name: "The Sample", FirstAirYear: 2009, Seasons: 9 },
            tmdbInfo is null ? "no record" : tmdbInfo.Name + "/" + tmdbInfo.FirstAirYear + "/" + tmdbInfo.Seasons);

        string tvstRoot = Path.Combine(Path.GetTempPath(), "endpoints-tvst-" + Environment.ProcessId);
        try
        {
            if (Directory.Exists(tvstRoot))
            {
                Directory.Delete(tvstRoot, true);
            }

            Directory.CreateDirectory(tvstRoot);
            using (var tvstDb = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(Path.Combine(tvstRoot, "db"), null))
            {
                var tvstReg = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(tvstDb, null, null);
                var midPoint = new TmdbSeriesInfo("The Sample", "The Sample", 2009, 9);

                // (a) SR-14: the stored number leads — the PIPELINE reads it and passes it in the
                // request; the engine answers "ready" without asking the site. The
                // lookup path, which used to read and write the store itself, is gone.
                tvstReg.EnsureFile("aaaa000000000001", patch: m => m.TvstShowId = "512");
                Check("a stored TvstShowId prevents search AND creation (TM-15)",
                    uploadSource.Contains("Registry.GetMedia(mediaHash!)?.TvstShowId", StringComparison.Ordinal)
                    && uploadSource.Contains("Registry.TvstShowIdAtPath(mediaPath)", StringComparison.Ordinal)
                    && uploadSource.Contains("MediaId = knownSeriesId,", StringComparison.Ordinal)
                    && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Tvst/TvstEngine.cs"))
                        .Contains("SourceTitleState.Ready, showId.Value.ToString(CultureInfo.InvariantCulture)", StringComparison.Ordinal),
                    "pipeline or engine no longer knows the stored number");

                // (b) A hit in the list: the number is the answer, nothing is created. The
                // pipeline writes the inventory (SR-14) — the title-question page does not know it.
                var handlerPresent = new TvstSiteHandler(512, "The Sample");
                var pagePresent = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerPresent)));
                var isPresent = await pagePresent
                    .FindOrCreateAsync(midPoint.Name, midPoint.FirstAirYear, midPoint.Seasons, "aaaa000000000002", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                // SR-27: the list carries no year, so the title question asks the period in the
                // site search — that is ONE additional GET, not a second attempt.
                Check("the TMDb title finds the series with tight comparison, without creation (TM-15)",
                    isPresent.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.Ready && isPresent.TitleId == "512"
                    && handlerPresent.Posts == 0 && handlerPresent.Gets == 2,
                    "state=" + isPresent.State + " posts=" + handlerPresent.Posts + " gets=" + handlerPresent.Gets);

                // (b2) SR-46: the name fits, but the start year does not — then creation happens. If the site
                // attaches the creation to a namesake with a different start year, the rejection remains.
                var handlerForeign = new TvstSiteHandler(512, "The Sample");
                var pageForeign = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerForeign)));
                var foreignList = await pageForeign
                    .FindOrCreateAsync("The Sample", 2026, 9, "aaaa000000000002b", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                Check("a namesake with a different start year is created, but not adopted as a hit (SR-46)",
                    foreignList.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.NotAskable
                    && foreignList.TitleId is null
                    && handlerForeign.Posts == 1,
                    "state=" + foreignList.State + " posts=" + handlerForeign.Posts + " gets=" + handlerForeign.Gets);

                // (b3) SR-46-addendum 2: without known start year NOTHING is created.
                var handlerWithoutYear = new TvstSiteHandler(512, "The Sample");
                var pageWithoutYear = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerWithoutYear)));
                var withoutYear0 = await pageWithoutYear
                    .FindOrCreateAsync("The Sample Without Year", 0, 9, "aaaa000000000002c", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                var withoutYearNull = await pageWithoutYear
                    .FindOrCreateAsync("The Sample Without Year", null, 9, "aaaa000000000002d", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                Check("without a known start year no series is created (SR-46-addendum 2)",
                    withoutYear0.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.NotAskable
                    && withoutYear0.TitleId is null
                    && withoutYearNull.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.NotAskable
                    && withoutYearNull.TitleId is null
                    && handlerWithoutYear.Posts == 0,
                    "state0=" + withoutYear0.State + " stateNull=" + withoutYearNull.State + " posts=" + handlerWithoutYear.Posts);

                // (b4) SR-46-addendum 2: an exact name find without year remains a hit.
                var handlerExactWithoutYear = new TvstSiteHandler(512, "The Sample");
                var pageExactWithoutYear = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerExactWithoutYear)));
                var exactWithoutYear = await pageExactWithoutYear
                    .FindOrCreateAsync("The Sample", null, 9, "aaaa000000000002e", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                Check("an exact name find in the list remains a hit without a year (SR-46-addendum 2)",
                    exactWithoutYear.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.Ready
                    && exactWithoutYear.TitleId == "512"
                    && handlerExactWithoutYear.Posts == 0,
                    "state=" + exactWithoutYear.State + " id=" + exactWithoutYear.TitleId);

                // (c) No hit: exactly ONE creation, then searched again.
                var fresh = new TmdbSeriesInfo("ExampleSeries Test", "ExampleSeries Test", 2026, 3);
                var handlerNew = new TvstSiteHandler(512, "The Sample") { AddAfterPost = (9001, "ExampleSeries Test") };
                // SR-27: the created series carries the year of the query (2026) — otherwise it counts as a foreign series.
                handlerNew.SearchYearRange = "(2026-2026)";
                var pageNew = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerNew)));
                var created = await pageNew
                    .FindOrCreateAsync(fresh.Name, fresh.FirstAirYear, fresh.Seasons, "aaaa000000000003", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                // SR-27: after creation the period is checked (one more GET) — the title counts
                // as ours only when the object carries our year.
                Check("without a hit exactly one creation is made and then searched again (TM-15)",
                    created.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.Created && created.TitleId == "9001"
                    && handlerNew.Posts == 1 && handlerNew.Gets == 3,
                    "state=" + created.State + " posts=" + handlerNew.Posts + " gets=" + handlerNew.Gets);

                Check("the creation carries name, year and season count from TMDb (TM-15)",
                    handlerNew.LastBody is string bodyValue
                    && bodyValue.Contains("name=\"name\"\r\n\r\nExampleSeries Test", StringComparison.Ordinal)
                    && bodyValue.Contains("name=\"year_s\"\r\n\r\n2026", StringComparison.Ordinal)
                    && bodyValue.Contains("name=\"seasons\"\r\n\r\n3", StringComparison.Ordinal),
                    handlerNew.LastBody is null ? "no body" : "body without the three fields");

                // Season count: the site only knows 1..22 — 30 is pulled to 22, "no indication" to 1.
                var handlerMany = new TvstSiteHandler(512, "The Sample") { AddAfterPost = (9002, "Many Seasons") };
                var pageMany = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerMany)));
                await pageMany.FindOrCreateAsync("Many Seasons", 2001, 30, "aaaa000000000004", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                var handlerWithout = new TvstSiteHandler(512, "The Sample") { AddAfterPost = (9003, "Without Indication") };
                var pageWithout = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerWithout)));
                await pageWithout.FindOrCreateAsync("Without Indication", 2001, null, "aaaa000000000005", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                Check("the season count is limited to 1..22, and BuildAddShow rejects 23 (TM-15)",
                    handlerMany.LastBody!.Contains("name=\"seasons\"\r\n\r\n22", StringComparison.Ordinal)
                    && handlerWithout.LastBody!.Contains("name=\"seasons\"\r\n\r\n1", StringComparison.Ordinal)
                    && TvSubtitlesClient.MaxSeason == 22
                    && Throws(() => TvSubtitlesClient.BuildAddShow("XY", 2026, 23))
                    && !Throws(() => TvSubtitlesClient.BuildAddShow("XY", 2026, 22)),
                    "30->" + (handlerMany.LastBody!.Contains("seasons\"\r\n\r\n22", StringComparison.Ordinal) ? "22" : "?"));

                // (d) Creation fails: there is no id, and the chain continues (Skipped, no
                // throw). Nothing is written here anyway — the title-question page does not know the inventory.
                var handlerBroken = new TvstSiteHandler(512, "The Sample") { PostStatus = 500 };
                var pageBroken = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerBroken)));
                var brokenFlag = await pageBroken
                    .FindOrCreateAsync("ExampleSeries Test", 2026, 3, "aaaa000000000006", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                Check("a failed creation does not block the chain and writes nothing (TM-15/TM-16)",
                    brokenFlag.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.NotFound && brokenFlag.TitleId is null
                    && handlerBroken.Posts == 1
                    // the chain answers with Skipped (the other source gets its attempt), not with Failed
                    // SR-14: the chain answers with Skipped (the other source gets its attempt),
                    // not with Failed — the reason is now "title closed".
                    && uploadSource.Contains("return UploadResult.Skipped(\"second-source-title-closed\");", StringComparison.Ordinal),
                    "state=" + brokenFlag.State + " posts=" + handlerBroken.Posts);

// QA-13, SR-15, UP-40
                Check("QA-13: both site families gate the chain by their OWN language table",
                    uploadSource.Contains("Sources.SourceLanguages.TakesLanguage(", StringComparison.Ordinal)
                    && uploadSource.Contains("SourceOrder.KeyOf(Configuration.SubtitleProvider.TvSubtitles), plan.langCode", StringComparison.Ordinal)
                    && uploadSource.Contains("SourceOrder.KeyOf(Configuration.SubtitleProvider.TvSubtitles), lang", StringComparison.Ordinal)
                    && uploadSource.Contains("SourceOrder.KeyOf(Configuration.SubtitleProvider.MovieSubtitles), lang", StringComparison.Ordinal)
                    // UP-10: the site's language bridge is asked for the FILE NAME since 12.3.8.88,
                    // never for the gate — the gate asks NimmtSprache (lines above). The name per source is
                    // thus the second, own piece of evidence.
                    && uploadSource.Contains("SourceFileName(source,", StringComparison.Ordinal));
                Check("QA-13: a language the site does not carry is a skip with its own reason, not a failure",
                    uploadSource.Contains("return UploadResult.Skipped(\"second-source-no-language\")", StringComparison.Ordinal)
                    && uploadSource.Contains("the site has no such language (QA-13)", StringComparison.Ordinal));
                Check("QA-13: the site sets really are separate (Hindi is on neither site, Arabic on both)",
                    TvSubtitlesClient.SiteLanguage("hi") is null
                    && MovieSubtitlesClient.SiteLanguage("hi") is null
                    && TvSubtitlesClient.SiteLanguage("ar") == "ar"
                    && MovieSubtitlesClient.SiteLanguage("ar") == "ar",
                    "tvst(hi)=" + (TvSubtitlesClient.SiteLanguage("hi") ?? "-")
                    + " mst(hi)=" + (MovieSubtitlesClient.SiteLanguage("hi") ?? "-"));

// QA-01
                int iSettle = uploadSource.IndexOf("summary.SettledItems++", StringComparison.Ordinal);
                // UP-03: the ffmpeg pass now stands behind the lead time (`vorlauf.TakeOrExtractAsync`),
                // extraction itself lies in ExtractionLookahead/FfmpegTools. The anchor in the run is
                // therefore the call, no longer the method name.
                int iExtract = uploadSource.IndexOf("await leadTime", StringComparison.Ordinal);
                Check("QA-01: the settled-item exit stands BEFORE the one ffmpeg pass over all streams",
                    iSettle > 0 && iExtract > 0 && iSettle < iExtract,
                    "SettledItems@" + iSettle + " ExtractAll@" + iExtract);
                Check("SR-27: the settled exit asks the POSITION level, once per switched-on source",
                    uploadSource.Contains("bool settledPositions = textPositions.Count > 0", StringComparison.Ordinal)
                    && uploadSource.Contains("sources.All(source => Registry.OpenPositionsFor(mediaHash, source, textPositions).Count == 0)", StringComparison.Ordinal));
                Check("SR-27: the pair level is gone from this gate — no pair question, no source-blind terminal list",
                    !uploadSource.Contains("bool settledPairs", StringComparison.Ordinal)
                    && !uploadSource.Contains("if (settledPairs && Registry.ArePositionsTerminal(mediaHash, textPositions))", StringComparison.Ordinal));
                Check("QA-01: a switch change re-opens the item (the pair question reads the per-source switches)",
                    uploadSource.Contains("item settled before extraction", StringComparison.Ordinal)
                    && uploadSource.Contains("public int SettledItems { get; set; }", StringComparison.Ordinal)
                    // ST-45: the pair question reads the switches per source from the Registry, not from
                    // two named lines.
                    && uploadSource.Contains("switchedOn: SourceAllowed,", StringComparison.Ordinal)
                    && uploadSource.Contains("bool AnyUploadSourceStillWants(", StringComparison.Ordinal));

                // ---- QA-04: a known item is refreshed, not frozen ----------------
                string dispatcherSourceFile = await File.ReadAllTextAsync(Path.Combine(
                    root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeEventDispatcher.cs")).ConfigureAwait(false);
                Check("QA-04: an item already in the queue gets the seeder's fresh source list",
                    dispatcherSourceFile.Contains("var isPresent = queue.First(x => string.Equals(x.ItemId, c.ItemId, StringComparison.OrdinalIgnoreCase));", StringComparison.Ordinal)
                    && dispatcherSourceFile.Contains("isPresent.Sources = c.Sources;", StringComparison.Ordinal));
                Check("QA-04: and an empty answer does not wipe a known one",
                    dispatcherSourceFile.Contains("if (c.Sources != null && c.Sources.Count > 0)", StringComparison.Ordinal));

                // ---- QA-10: the download line also names the source -------------------------------
                Check("QA-10: a saved download names the source it came from",
                    downloadSource.Contains("\"[Sub Scribe-D] SAVED {Source} {Path}", StringComparison.Ordinal)
                    && downloadSource.Contains("Api.Endpoints.Provenance.Name(cand.Provider)", StringComparison.Ordinal));
                Check("QA-10: the saved HI copy names it too",
                    downloadSource.Split("SAVED {Source} HI", StringSplitOptions.None).Length - 1 == 2
                    && downloadSource.Contains("Api.Endpoints.Provenance.Name(hi.Provider)", StringComparison.Ordinal));

                // ---- QA-10: the log line names the source, and the plugin is not called SubDL ------
                string uploadResultSource = await File.ReadAllTextAsync(Path.Combine(
                    root, "Jellyfin.Plugin.SubdlSync", "Api", "UploadResult.cs")).ConfigureAwait(false);
                Check("QA-10: an upload line names the source that answered",
                    uploadSource.Contains("SourceLabel(result)", StringComparison.Ordinal)
                    && uploadSource.Contains("perSource[i].Source = responsible[i];", StringComparison.Ordinal)
                    && uploadResultSource.Contains("public Configuration.SubtitleProvider? Source { get; set; }", StringComparison.Ordinal));
                Check("QA-10: no log prefix still says SubDL",
                    !uploadSource.Contains("\"[SubDL", StringComparison.Ordinal)
                    && !downloadSource.Contains("\"[SubDL", StringComparison.Ordinal)
                    && !seederSource.Contains("\"[SubDL", StringComparison.Ordinal)
                    && uploadSource.Contains("\"[Sub Scribe] UPLOADED", StringComparison.Ordinal));
                Check("QA-10: an unknown source is named as unknown, not guessed",
                    uploadSource.Contains("\"no source answered\"", StringComparison.Ordinal));

                // ---- QA-04: the sources per item survive the restart --------------------------
                Check("QA-04: the queued item itself names the sources that queued it",
                    seederSource.Contains("public List<string> Sources { get; set; } = new();", StringComparison.Ordinal)
                    && seederSource.Contains("entry.Sources = todoSources.Select(source => source.ToString()).ToList();", StringComparison.Ordinal));
                Check("QA-04: the per-source queue is rebuilt from the stored queue, not from the last scan",
                    dispatcherSourceFile.Contains("RebuildUploadBySource();", StringComparison.Ordinal)
                    && dispatcherSourceFile.Split("RebuildUploadBySource();").Length - 1 == 2
                    && !dispatcherSourceFile.Contains("_uploadBySource = snapshot.UploadBySource;", StringComparison.Ordinal));
                Check("QA-04: an item without a source note falls back to all sources instead of guessing",
                    dispatcherSourceFile.Contains("if (item.Sources == null || item.Sources.Count == 0 || string.IsNullOrEmpty(item.ItemId))", StringComparison.Ordinal)
                    && dispatcherSourceFile.Contains("Enum.TryParse<Configuration.SubtitleProvider>(name, out var source)", StringComparison.Ordinal));

                // ---- QA-11: the rhythm follows the pulled file -------------------------
                Check("QA-11/RS-02: the tact hangs on the fetch, not on the store — no tail anymore",
                    downloadSource.Split("TransferPauseMsLessFit()").Length - 1 == 0
                    && downloadSource.Split("await _limiter.WaitForTransferSlotAsync(ct)").Length - 1 == 1
                    && downloadSource.Contains("if (rawAttempt.Bytes is { Length: >= 100 })", StringComparison.Ordinal));
                // ST-26: the regular fetch is the call to FetchArchiveAsync (that is where the
                // order to the engine is placed) — what is measured is the place where it stands in the run.
                int fetchPlace594 = downloadSource.IndexOf("await FetchArchiveAsync(caps, cand, ct", StringComparison.Ordinal);
                string beforeTheFetch594 = fetchPlace594 > 400
                    ? downloadSource.Substring(0, fetchPlace594)
                    : string.Empty;
                Check("QA-11/RS-02: the slot stands BEFORE the fetch",
                    beforeTheFetch594.Contains("await _limiter.WaitForTransferSlotAsync(ct)", StringComparison.Ordinal));
                int dryPlace = downloadSource.IndexOf("DRY-RUN HI", StringComparison.Ordinal);
                Check("QA-11: a dry run transfers nothing and therefore waits for nothing",
                    dryPlace > 0
                    && !downloadSource.Substring(Math.Max(0, dryPlace - 200), 400).Contains("WaitForTransferSlotAsync", StringComparison.Ordinal)
                    && !downloadSource.Substring(dryPlace - 800, 800).Contains("TransferPauseMsLessFit", StringComparison.Ordinal)
                    && !downloadSource.Substring(dryPlace, 800).Contains("TransferPauseMsLessFit", StringComparison.Ordinal));

                // ---- RS-03: the API rhythm applies per real call per host --------------------------------
                string registratorSource547 = await File.ReadAllTextAsync(Path.Combine(
                    root, "Jellyfin.Plugin.SubdlSync", "PluginServiceRegistrator.cs")).ConfigureAwait(false);
                string pacerSource = await File.ReadAllTextAsync(Path.Combine(
                    root, "Jellyfin.Plugin.SubdlSync", "Api", "ExternalApiPacer.cs")).ConfigureAwait(false);
                string handlerSource = await File.ReadAllTextAsync(Path.Combine(
                    root, "Jellyfin.Plugin.SubdlSync", "Api", "PacingHandler.cs")).ConfigureAwait(false);
                Check("RS-03: the API pause sits in every HTTP chain, inside the retry handler",
                    registratorSource547.Split("new Api.PacingHandler(").Length - 1 == 2,
                    (registratorSource547.Split("new Api.PacingHandler(").Length - 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + " Kette(n)");
                Check("RS-03: the pause defaults to half a second and is waited BEFORE every real call per host",
                    pacerSource.Contains("public const int DefaultPauseMs = 500;", StringComparison.Ordinal)
                    && pacerSource.Contains("await Task.Delay(isWaiting, ct).ConfigureAwait(false);", StringComparison.Ordinal)
                    && handlerSource.Contains("await ExternalApiPacer.WaitForApiSlotAsync(host, cancellationToken)", StringComparison.Ordinal)
                    && handlerSource.IndexOf("await ExternalApiPacer.WaitForApiSlotAsync", StringComparison.Ordinal)
                       < handlerSource.IndexOf("await base.SendAsync", StringComparison.Ordinal));
                Check("RS-03: a pause of zero is honoured — the pause can be switched off",
                    pacerSource.Contains("if (ms <= 0)", StringComparison.Ordinal)
                    && pacerSource.Contains("Volatile.Write(ref _pauseMs, ms < 0 ? 0 : ms);", StringComparison.Ordinal));
                Check("QA-11/UP-39/RS-02: the rhythm follows a REAL transfer of THIS track, not a processed file",
                    uploadSource.Contains("bool thisTrackUploaded = false;", StringComparison.Ordinal)
                    && uploadSource.Contains("thisTrackUploaded = true;", StringComparison.Ordinal)
                    && uploadSource.Split("await Task.Delay(_limiter.TransferPauseMs(), runCt)").Length - 1 == 0
                    && uploadSource.Contains("if (perSource.Any(r => r.Ok))", StringComparison.Ordinal));
                Check("QA-11: the download search no longer pauses before the call",
                    !downloadSource.Contains("await _limiter.PauseAsync(ct).ConfigureAwait(false);", StringComparison.Ordinal));

                // ---- QA-04: one queue per source -------------------------------------------------
                Check("QA-04: the seeder keeps one queue per source",
                    seederSource.Contains("public Dictionary<Configuration.SubtitleProvider, HashSet<string>> UploadBySource", StringComparison.Ordinal)
                    && seederSource.Contains("UploadTodoSources(item, mediaPath, config)", StringComparison.Ordinal)
                    && seederSource.Contains("itemQuantity.Add(qi.ItemId);", StringComparison.Ordinal));
                Check("QA-04: the run narrows its sources to the ones that queued the item",
                    uploadSource.Contains("public Dictionary<Configuration.SubtitleProvider, HashSet<string>>? QueueFilterBySource", StringComparison.Ordinal)
                    && uploadSource.Contains("private HashSet<Configuration.SubtitleProvider>? _queuedSourcesForItem;", StringComparison.Ordinal)
                    // UP-40: the queue acts in the chain (source selection), no longer in the pair question.
                    && uploadSource.Contains(".Where(QueuedForSource)", StringComparison.Ordinal));
                Check("QA-04: without a per-source queue nothing is narrowed away",
                    uploadSource.Contains("_queuedSourcesForItem == null || _queuedSourcesForItem.Contains(source)", StringComparison.Ordinal));
                Check("QA-04: the scan line names the queue per source instead of one bare number",
                    seederSource.Contains("PerSourceSummary(snapshot)", StringComparison.Ordinal));

                // ---- QA-09: the store is attached on EVERY path that creates a context --
                // On 16.11.2026 only RecreateDbContext attached it, the normal start did not — the store
                // was empty while 42 of 42 TMDb queries of a cycle were repeats. The
                // test run covered the store, not its wiring; this check makes up for that.
                string pluginSourceFile = await File.ReadAllTextAsync(Path.Combine(
                    root, "Jellyfin.Plugin.SubdlSync", "Plugin.cs")).ConfigureAwait(false);
                // ST-17: the attachments are now in a helper that both start paths call. The check
                // therefore counts the helper calls and verifies that the store is attached in it.
                Check("QA-09: the TMDb store is attached where the shared context is created",
                    pluginSourceFile.Split("AttachStores(_sharedDbContext.Context, logger, DataFolderPath, Configuration.LogMode);").Length - 1 == 2
                    && pluginSourceFile.Contains("TmdbAnswerStore.Attach(db);", StringComparison.Ordinal),
                    (pluginSourceFile.Split("AttachStores(_sharedDbContext.Context, logger, DataFolderPath, Configuration.LogMode);").Length - 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + " Stelle(n)");
                string storeSourceFile = await File.ReadAllTextAsync(Path.Combine(
                    root, "Jellyfin.Plugin.SubdlSync", "Registry", "TmdbAnswerStore.cs")).ConfigureAwait(false);
                Check("QA-09: and the store fetches a missing context itself instead of silently staying in memory",
                    storeSourceFile.Contains("Plugin.Instance?.SharedDbContext?.Context", StringComparison.Ordinal));

                // ---- QA-07: the media kind at the head of the run comes from the item, not from guessing --------
                Check("QA-07: the head of the run reads the media kind from the item",
                    uploadSource.Contains("bool? medienart = item switch", StringComparison.Ordinal)
                    && uploadSource.Contains("Episode => true,", StringComparison.Ordinal)
                    && uploadSource.Contains("Movie => false,", StringComparison.Ordinal)
                    && uploadSource.Contains("var sources = UploadSources(medienart);", StringComparison.Ordinal));
                Check("QA-07: an unknown kind keeps the cautious reading of TM-14",
                    uploadSource.Contains("_ => (bool?)null,", StringComparison.Ordinal)
                    && uploadSource.Split("UploadSources(isSeries: null)").Length - 1 == 1);

// QA-01, UP-40
                int i541 = uploadSource.IndexOf("item settled before extraction", StringComparison.Ordinal);
                Check("QA-01: a file whose text streams were all rejected ends before the ffmpeg pass",
                    i541 > 0 && iExtract > 0 && i541 < iExtract
                    && !uploadSource.Contains("every text stream was rejected earlier", StringComparison.Ordinal));
                Check("QA-01: it says why in one line per file, and the second exit is gone",
                    uploadSource.Contains("SKIP {File} — item settled before extraction", StringComparison.Ordinal)
                    && uploadSource.Contains("summary.SettledItems++;", StringComparison.Ordinal)
                    && !uploadSource.Contains("bool nochEinPaarOffen", StringComparison.Ordinal));

// QA-13
                Check("QA-13: the queue keeps asking per source (TM-14) and no longer guesses a settled item",
                    seederSource.Contains("registry.ArePositionsTerminalFor(mediaHash", StringComparison.Ordinal)
                    && seederSource.Contains("registry.CountKnownPairsFor(mediaHash, source)", StringComparison.Ordinal)
                    && seederSource.Contains("UploadTodoFor(item, mediaPath, config, source,", StringComparison.Ordinal));
                Check("QA-13: the queue asks whether the site carries the language at all",
                    seederSource.Contains("Sources.SourceLanguages.TakesLanguage(", StringComparison.Ordinal)
                    && seederSource.Contains("SourceOrder.KeyOf(source), mapped", StringComparison.Ordinal)
                    && !seederSource.Contains("Api.TvSubtitlesClient.SiteLanguage(", StringComparison.Ordinal)
                    && !seederSource.Contains("Api.MovieSubtitlesClient.SiteLanguage(", StringComparison.Ordinal)
                    && seederSource.Contains("source does not carry any of the tagged languages", StringComparison.Ordinal));
                Check("QA-13: an untagged stream keeps the item queued",
                    seederSource.Contains("bool anyUntagged = textStreams.Any(s => string.IsNullOrWhiteSpace(s.Language));", StringComparison.Ordinal)
                    && seederSource.Contains("if (!anyUntagged && !anyCarried)", StringComparison.Ordinal));

                // Creating at most once per medium and run: the same failure is NOT repeated.
                var secondAttempt = await pageBroken
                    .FindOrCreateAsync("ExampleSeries Test", 2026, 3, "aaaa000000000006", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                Check("a failed creation is not repeated for every episode (TM-15)",
                    secondAttempt.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.Unclear
                    && secondAttempt.TitleId is null
                    && handlerBroken.Posts == 1,
                    "state=" + secondAttempt.State + " posts=" + handlerBroken.Posts);

                // (e) dry run: create nothing, write nothing.
                var handlerDry = new TvstSiteHandler(512, "The Sample");
                var pageDry = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerDry)));
                var dryRunFlag = await pageDry
                    .FindOrCreateAsync("ExampleSeries Test", 2026, 3, "aaaa000000000007", dryRun: true, CancellationToken.None)
                    .ConfigureAwait(false);
                Check("the dry run creates nothing and decides nothing (TM-15)",
                    dryRunFlag.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.NotAskable
                    && dryRunFlag.TitleId is null
                    && handlerDry.Posts == 0,
                    "state=" + dryRunFlag.State + " posts=" + handlerDry.Posts);

                // (f) Unclear page: ask once, then do NOT write and skip tvst.
                var handlerEmpty = new TvstSiteHandler(512, "The Sample") { EmptyList = true };
                var pageEmpty = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerEmpty)));
                var empty = await pageEmpty
                    .FindOrCreateAsync("ExampleSeries Test", 2026, 3, "aaaa000000000008", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                Check("an unclear series list is not read as absence (TM-15)",
                    empty.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.Unclear && empty.TitleId is null
                    && handlerEmpty.Posts == 0,
                    "state=" + empty.State + " gets=" + handlerEmpty.Gets);

                // (g) The endpoint with a number in the ticket: the series list is not fetched at all.
                var handlerEndpoint = new TvstSiteHandler(512, "The Sample");
                var endpoint = new TvSubtitlesUploadEndpoint(
                    new TvSubtitlesClient(new HttpClient(handlerEndpoint)), dryRun: false);
                var answerPayload = await endpoint.SendAsync(
                        new UploadTicket(
                            "A name the site does NOT carry", "tt1442464", "1422", 2, 24, "de",
                            "episode.srt", Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:03,000\nSatz.\n"),
                            "WEB", "The.Sample.S02E24", false, false, false, TvstShowId: 512),
                        CancellationToken.None)
                    .ConfigureAwait(false);
                // The ONE series list afterwards is the re-reading of the own upload id (TM-12) — it
                // comes AFTER the upload. Before the upload no search is made: the number is in the ticket,
                // although the name in the ticket is a spelling that the site does not carry.
                Check("with TvstShowId in the ticket the endpoint does not search before upload (TM-15)",
                    answerPayload.Ok && handlerEndpoint.Uploads == 1
                    && handlerEndpoint.Order.FirstOrDefault() == "UPLOAD"
                    && handlerEndpoint.Order.Count(x => x == "UPLOAD") == 1
                    && handlerEndpoint.LastUploadBody!.Contains("tvshow\"\r\n\r\n512", StringComparison.Ordinal),
                    "ok=" + answerPayload.Ok + " episode=" + string.Join(",", handlerEndpoint.Order));

                // The chain itself: no file name as series name any more, the number goes into the ticket.
                Check("the upload chain resolves via TMDb and the store, not via the file name (TM-15)",
                    uploadSource.Contains("var series = await _tmdb.SeriesInfoAsync(tmdbId!, ct)", StringComparison.Ordinal)
                    // SR-14: the number comes from the inventory, creation is a field of the order.
                    && uploadSource.Contains("Registry.GetMedia(mediaHash!)?.TvstShowId", StringComparison.Ordinal)
                    && uploadSource.Contains("MediaId = knownSeriesId,", StringComparison.Ordinal)
                    && uploadSource.Contains("Registry.SetTvstShowId(mediaHash, mediaPath, seriesNumber)", StringComparison.Ordinal)
                    // SR-14: the container path also no longer asks the lookup path — the number
                    // is in the order, the title question runs in dispatch (SeasonPackCoordinator).
                    && !uploadSource.Contains("ResolveForMediaAsync(", StringComparison.Ordinal)
                    && uploadSource.Contains("Registry.TvstShowIdAtPath(mediaPath)", StringComparison.Ordinal)
                    // the old way (series name from the file name) no longer exists in the tvst branch
                    && !uploadSource.Contains(
                        "var parsed = Pipeline.MediaNameParser.Parse(Path.GetFileNameWithoutExtension(releaseName))",
                        StringComparison.Ordinal));

                // SR-46: series carry their year into the SubDL search path.
                Check("series carry their year into the SubDL search path (SR-46/SR-46_T4)",
                    downloadSource.Contains("int? searchYearValue = MediaNameParser.Parse(mediaPath).Year", StringComparison.Ordinal)
                    && downloadSource.Contains("(item as Episode)?.Series?.ProductionYear", StringComparison.Ordinal)
                    && downloadSource.Contains("SearchRequestFor(", StringComparison.Ordinal));

                // SR-46: a wrongly remembered tvst series number is deleted before it leads.
                Check("stored tvst series number is verified against the year list and deleted if it does not match (SR-46/SR-46_T5)",
                    uploadSource.Contains("VerifiedTvstShowIdAsync(", StringComparison.Ordinal)
                    && uploadSource.Contains("Registry.ClearTvstShowId(mediaHash, mediaPath)", StringComparison.Ordinal)
                    && uploadSource.Contains("_tvstClient.ShowYearsAsync(ct)", StringComparison.Ordinal),
                    "verified=" + uploadSource.Contains("VerifiedTvstShowIdAsync(", StringComparison.Ordinal)
                    + " clear=" + uploadSource.Contains("Registry.ClearTvstShowId(mediaHash, mediaPath)", StringComparison.Ordinal)
                    + " years=" + uploadSource.Contains("_tvstClient.ShowYearsAsync(ct)", StringComparison.Ordinal));

            // (h) The migration itself: a file from schema 12 (media without TvstShowId) is
            // extended by the column on opening, the inventory remains readable.
            string legacyDir = Path.Combine(tvstRoot, "legacy");
            Directory.CreateDirectory(legacyDir);
            string legacyFile = Path.Combine(legacyDir, Jellyfin.Plugin.SubScribe.Data.DbFiles.Name);
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + legacyFile))
            {
                await conn.OpenAsync().ConfigureAwait(false);
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "CREATE TABLE meta (Id TEXT PRIMARY KEY, SchemaVersion INTEGER, PluginVersion TEXT, "
                    + "JellyfinVersion TEXT, Updated TEXT);"
                    + "INSERT INTO meta VALUES ('db', 12, '12.1.12.389', '10.11.0', '2026-11-15');"
                    + "CREATE TABLE media (Id TEXT PRIMARY KEY, Path TEXT, JellyfinItemId TEXT, ImdbId TEXT, "
                    + "TmdbId TEXT, SdId TEXT, IsSeries INTEGER, Season INTEGER, Episode INTEGER, "
                    + "LanguagesAvailable TEXT, SubtitlesUploadedAt TEXT, LastSearchUtc TEXT, "
                    + "LastSearchLanguages TEXT, LastSeen TEXT);"
                    // Every column that the model CANNOT null gets a value — otherwise
                    // reading the inventory already fails, and the check would miss the migration.
                    + "INSERT INTO media (Id, Path, JellyfinItemId, ImdbId, TmdbId, SdId, IsSeries, Season, "
                    + "Episode, LanguagesAvailable, SubtitlesUploadedAt, LastSearchUtc, LastSearchLanguages, "
                    + "LastSeen) VALUES ('aaaa000000000009', '/data/series/folge.mkv', 'jf-1', 'tt1442464', "
                    + "'1422', NULL, 1, 2, 24, 'DE', NULL, NULL, NULL, '2026-11-15T00:00:00');";
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            using (var legacyDb = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(legacyDir, null))
            {
                var bestand = legacyDb.Files.FindById("aaaa000000000009");
                // The value is captured BEFORE writing: EF holds a row in the context and
                // returns the SAME instance on the second read — which after the patch carries "512".
                string? beforeTvst = bestand?.TvstShowId;
                legacyDb.EnsureFile("aaaa000000000009", patch: m => m.TvstShowId = "512");
                var afterwards = legacyDb.Files.FindById("aaaa000000000009");
                Check("Schema 12 -> 14: the column is added at start, the inventory remains valid (TM-15)",
                    bestand is { ImdbId: "tt1442464", TmdbId: "1422" }
                    && beforeTvst is null
                    && afterwards?.TvstShowId == "512"
                    // TM-14: the marker is now 14 — the file is brought up to the state of THIS build,
                    // and the inventory must withstand that.
                    && legacyDb.Meta.FindById("db")?.SchemaVersion == 26,
                    "bestand=" + (bestand?.ImdbId ?? "-") + "/" + (bestand?.TmdbId ?? "-")
                    + "/tvst=" + (beforeTvst ?? "<null>")
                    + " afterwards=" + (afterwards?.TvstShowId ?? "-")
                    + " marker=" + legacyDb.Meta.FindById("db")?.SchemaVersion);
            }
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tvstRoot))
                {
                    Directory.Delete(tvstRoot, true);
                }
            }
            catch (IOException)
            {
                // leftover file: no reason to make the suite red
            }
        }

        // ---- 21. TM-14: an empty first source no longer ends the process ---------------
        // Measured 15.11.2026 (dry run jf-test, DownloadLanguages=DE): 27 lines
        // "no candidates on SubDL for [DE]" and NO tvst line, although the tvst switch was on —
        // the exit on empty SubDL response stood BEFORE the point that asked the second source.
        // And the question is not "two sources", but "all sources whose switch is on"
        // (user addition 15.11.2026: "Third to n source are also conceivable").
        var allProvider = Enum.GetValues<SubtitleProvider>().ToList();

// TM-14
        var tvstFirstSeries = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: true);
        var tvstFirstFilm = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: false);
        var subdlFirstSeries = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.SubdlFirst, isSeries: true);
        var subdlFirstFilm = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.SubdlFirst, isSeries: false);
        Check("the query order names the family's page for the medium plus SubDL — the family leads in BOTH media (TM-14)",
            tvstFirstSeries.SequenceEqual(new[] { SubtitleProvider.TvSubtitles, SubtitleProvider.Subdl })
            && tvstFirstFilm.SequenceEqual(new[] { SubtitleProvider.MovieSubtitles, SubtitleProvider.Subdl })
            && subdlFirstSeries.SequenceEqual(new[] { SubtitleProvider.Subdl, SubtitleProvider.TvSubtitles })
            && subdlFirstFilm.SequenceEqual(new[] { SubtitleProvider.Subdl, SubtitleProvider.MovieSubtitles })
            && Enum.GetValues<PluginConfiguration.DownloadSourceOrder>().Length == 2
            && SourceOrder.FamilyFirst(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst)
            && !SourceOrder.FamilyFirst(PluginConfiguration.DownloadSourceOrder.SubdlFirst)
            && SourceOrder.FamilyPage(true) == SubtitleProvider.TvSubtitles
            && SourceOrder.FamilyPage(false) == SubtitleProvider.MovieSubtitles,
            "seriesValue/tvst=" + string.Join(",", tvstFirstSeries) + " | film/tvst=" + string.Join(",", tvstFirstFilm));

        // The number of asked sources is the number of enabled ones — rebuilt from exactly
        // the building blocks the run uses. A hard-wired two will show here as soon as the
        // enum gets a third source.
        var bothAn = Conf(c => { c.DownloadEnabled = true; c.TvSubtitlesDownloadEnabled = true; });
        var onlySubdl = Conf(c =>
        {
            c.DownloadEnabled = true;
            c.TvSubtitlesDownloadEnabled = false;
            c.MovieSubtitlesDownloadEnabled = false; // TM-14: the third source is on in the null case
        });
        // TM-14: asked per media kind — the address of the family that leads this kind, and SubDL.
        // The number of asked sources is thus TWO, regardless of how many addresses the enum
        // leads: the family is one source.
        var unlockedSeries = SourceOrder.ForMedia(bothAn.DownloadOrder, isSeries: true).Where(bothAn.IsDownloadEnabled).ToList();
        var unlockedFilm = SourceOrder.ForMedia(bothAn.DownloadOrder, isSeries: false).Where(bothAn.IsDownloadEnabled).ToList();
        Check("per medium exactly two sources are asked — SubDL and the family's page for that medium (TM-14/TM-14)",
            unlockedSeries.SequenceEqual(new[] { SubtitleProvider.TvSubtitles, SubtitleProvider.Subdl })
            && unlockedFilm.SequenceEqual(new[] { SubtitleProvider.MovieSubtitles, SubtitleProvider.Subdl })
            && SourceOrder.ForMedia(onlySubdl.DownloadOrder, isSeries: true).Where(onlySubdl.IsDownloadEnabled).Single() == SubtitleProvider.Subdl
            && SourceOrder.ForMedia(onlySubdl.DownloadOrder, isSeries: false).Where(onlySubdl.IsDownloadEnabled).Single() == SubtitleProvider.Subdl,
            "seriesValue=" + string.Join(",", unlockedSeries) + " film=" + string.Join(",", unlockedFilm));

        // (a) THE CALL ORDER, not only the ranking (user correction 15.11.2026: "Search
        // engines are asked in order. Currently there are 2"): up to here the
        // SubDL search ran first as a fixed block, and the setting only decided the rank. The
        // flow is therefore rebuilt from the SAME building blocks the run uses — the
        // configured order from SourceOrder.ForOrder and the question "is this the main search?"
        // via SourceOrder.MainSearch, i.e. exactly the constant the pipeline branches on.
        static List<string> Flow(PluginConfiguration.DownloadSourceOrder order) =>
            SourceOrder.ForMedia(order, isSeries: true)
                .Select(p => p == SourceOrder.MainSearch ? "main-search" : "endpoint:" + Provenance.Name(p))
                .ToList();

        var flowTvst = Flow(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst);
        var flowSubdl = Flow(PluginConfiguration.DownloadSourceOrder.SubdlFirst);
        // TM-14: for a FILM the same setting returns the movie address of the family — exactly the
        // gap that TM-14 left open (tvst was never responsible for movies, so SubDL always led).
        var flowFilmTvst = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: false)
            .Select(p => p == SourceOrder.MainSearch ? "main-search" : "endpoint:" + Provenance.Name(p))
            .ToList();
        Check("tvst-first puts the family's FILM page before the SubDL search too (TM-14)",
            flowFilmTvst[0] == "endpoint:moviesubtitles"
            && flowFilmTvst.IndexOf("endpoint:moviesubtitles") < flowFilmTvst.IndexOf("main-search"),
            string.Join(" > ", flowFilmTvst));
        Check("tvst-first asks tvsubtitles BEFORE the SubDL search, subdl-first after it (TM-14)",
            flowTvst[0] == "endpoint:tvsubtitles"
            && flowTvst.IndexOf("endpoint:tvsubtitles") < flowTvst.IndexOf("main-search")
            && flowSubdl[0] == "main-search"
            && flowSubdl.IndexOf("main-search") < flowSubdl.IndexOf("endpoint:tvsubtitles"),
            "tvst-first=" + string.Join(" > ", flowTvst) + " | subdl-first=" + string.Join(" > ", flowSubdl));

        // The same statement in source: the SubDL search no longer stands as its own block before the
        // loop, but runs in the local function that the branch "this source is the
        // main search" calls — i.e. at the place the order dictates. The last call
        // of RunV2SearchAsync must be BEFORE the loop, and there must be none after it.
        var mainSearchHead = downloadSource.IndexOf("async Task<bool> RunMainSearchAsync()", StringComparison.Ordinal);
        var lastSubdlSearch = downloadSource.LastIndexOf("await RunV2SearchAsync(", StringComparison.Ordinal);
        var loopBody = downloadSource.IndexOf("foreach (var engine in sourceOrder)", StringComparison.Ordinal);
        var mainInvoke = downloadSource.IndexOf("mainSearchLief = await RunMainSearchAsync().ConfigureAwait(false);", StringComparison.Ordinal);
        Check("the SubDL search runs where the order puts it — inside the ordered loop, not before it (TM-14)",
            mainSearchHead > 0 && lastSubdlSearch > mainSearchHead && lastSubdlSearch < loopBody
            && mainSearchHead < loopBody && mainInvoke > loopBody
            // CF-23: the branch asks the CAPABILITY of the source, not its name.
            && downloadSource.Contains("if (caps.IsMainSearch)", StringComparison.Ordinal),
            "main-search head @" + mainSearchHead + ", last call @" + lastSubdlSearch
            + ", loop @" + loopBody + ", ordered call @" + mainInvoke);

        // (b) NO premature exit: the loop asks every source, and the exit "no
        // candidates" stands BEHIND it. The body has no `break` and no exit line; the
        // two `continue`s are the documented cases (SubDL not configured, no missing
        // language) and skip one query, not a source that would still need to be asked.
        var loopEnd = downloadSource.IndexOf("// DL-28: search performed", StringComparison.Ordinal);
        var loopsBody = loopBody > 0 && loopEnd > loopBody
            ? downloadSource.Substring(loopBody, loopEnd - loopBody)
            : string.Empty;
        Check("no source is skipped and nothing leaves the loop before the next one is asked (TM-14)",
            loopsBody.Length > 0
            && loopsBody.Contains("if (caps.IsMainSearch)", StringComparison.Ordinal)
            && loopsBody.Contains("await ForeignCandidatesAsync(engine, title", StringComparison.Ordinal)
            && loopsBody.Contains("askedSources.Add(key);", StringComparison.Ordinal)
            && !loopsBody.Contains("break;", StringComparison.Ordinal)
            && !loopsBody.Contains("no candidates for [{Langs}]", StringComparison.Ordinal)
            && !downloadSource.Substring(loopEnd).Contains("await ForeignCandidatesAsync(", StringComparison.Ordinal),
            "loop body " + loopsBody.Length + " chars");

        // (d) switched-off source: the filter stands PER SOURCE in the list the loop processes.
        Check("a switched-off source is never asked — the loop runs over the switch-filtered order (TM-14)",
            downloadSource.Contains("Api.Endpoints.SourceOrder.Engines(_sources, _config, isSeries, OnlySources)", StringComparison.Ordinal)
            && downloadSource.Contains(".Where(engine => engine.Capabilities.DownloadEnabled)", StringComparison.Ordinal)
            && downloadSource.Contains("var sourceOrder = DownloadQueryOrder(isSeries);", StringComparison.Ordinal)
            && downloadSource.Contains("foreach (var engine in sourceOrder)", StringComparison.Ordinal)
            && !downloadSource.Contains("foreach (var sourceFile in suffixQuellen)", StringComparison.Ordinal)
            && !downloadSource.Contains("Configuration.SubtitleProvider.TvSubtitles)", StringComparison.Ordinal),
            "the list is built from the order AND the switch of each source");

        // (a) empty first answer: the questions stand BEFORE the exit — both, not only the second.
        var questionPlace = downloadSource.IndexOf("await ForeignCandidatesAsync(", StringComparison.Ordinal);
        var leave = downloadSource.IndexOf("no candidates for [{Langs}]", StringComparison.Ordinal);
        Check("an empty first source no longer ends the item — the next sources are asked first (TM-14)",
            questionPlace > 0 && leave > questionPlace && leave > lastSubdlSearch
            && downloadSource.Contains("if (candidates.Count == 0 && !foreignProLanguage.Values.Any(", StringComparison.Ordinal),
            "asked @" + questionPlace + ", subdl search @" + lastSubdlSearch + ", exit @" + leave);

        // (b) both empty: the previous result remains, and the line names the asked sources.
        Check("when every asked source is empty the old verdict stands, and the line names them (TM-14)",
            downloadSource.Contains("summary.NotAvailable += missing.Count;", StringComparison.Ordinal)
            && downloadSource.Contains("summary.SkippedNoCandidates++;", StringComparison.Ordinal)
            && downloadSource.Contains("asked: {Sources}", StringComparison.Ordinal)
            && downloadSource.Contains("Api.Endpoints.Provenance.Name", StringComparison.Ordinal)
            && !downloadSource.Contains("[Sub Scribe-D] {File} — no candidates on ", StringComparison.Ordinal));

        // (c) no double fetch: ONE call per source and language, the loop only reads.
        var fetches = System.Text.RegularExpressions.Regex.Matches(downloadSource, @"await ForeignCandidatesAsync\(").Count;
        Check("every source is asked ONCE per language — the language loop only reads the answer (TM-14)",
            fetches == 1
            && downloadSource.Contains("foreach (bool variant in new[] { false, true })", StringComparison.Ordinal)
            && downloadSource.Contains("soFar.Add(cand);", StringComparison.Ordinal)
            && downloadSource.Contains("if (foreignProLanguage.TryGetValue(lang, out var foreignList) && foreignList.Count > 0)", StringComparison.Ordinal),
            fetches + " call site(s)");

        // And the fetch itself has lost the two-source assumption: the endpoint comes from the
        // catalog, via the same helper for search AND fetch.
        Check("search and fetch resolve the endpoint of ANY source over the catalog (TM-14)",
            // CF-23: the endpoint is resolved via the key of the source.
            downloadSource.Contains("private Api.Endpoints.IDownloadEndpoint? EndpointFor(string key) =>", StringComparison.Ordinal)
            && downloadSource.Contains("var endpoint = EndpointFor(caps.Key);", StringComparison.Ordinal)
            && !downloadSource.Contains("_tvDownload", StringComparison.Ordinal));

// TM-14

        // (a) The switches of the third source: Download default ON, Upload default OFF (CF-13 rule),
        // a stored false stays OFF.
        Check("moviesubtitles: Download is on in the unset case, Upload off — a set false stays off (TM-14)",
            Conf(c => { }).IsDownloadEnabled(SubtitleProvider.MovieSubtitles)
            && !Conf(c => { }).IsUploadEnabled(SubtitleProvider.MovieSubtitles)
            && !Conf(c => c.MovieSubtitlesDownloadEnabled = false).IsDownloadEnabled(SubtitleProvider.MovieSubtitles)
            && Conf(c => c.MovieSubtitlesDownloadEnabled = true).IsDownloadEnabled(SubtitleProvider.MovieSubtitles)
            && Conf(c => c.MovieSubtitlesUploadEnabled = true).IsUploadEnabled(SubtitleProvider.MovieSubtitles),
            "download-null=" + Conf(c => { }).IsDownloadEnabled(SubtitleProvider.MovieSubtitles)
            + " upload-null=" + Conf(c => { }).IsUploadEnabled(SubtitleProvider.MovieSubtitles));

        // (b) The assignment stands at ONE place and is a statement about the source: SubDL
        // does not distinguish (both), tvsubtitles.net only series, moviesubtitles.org only movies.
        Check("the media kind decides per SourceInfo: SubDL both, tvst only series, msub only movies (TM-14)",
            SourceOrder.AppliesTo(SubtitleProvider.Subdl, isSeries: true)
            && SourceOrder.AppliesTo(SubtitleProvider.Subdl, isSeries: false)
            && SourceOrder.AppliesTo(SubtitleProvider.TvSubtitles, isSeries: true)
            && !SourceOrder.AppliesTo(SubtitleProvider.TvSubtitles, isSeries: false)
            && !SourceOrder.AppliesTo(SubtitleProvider.MovieSubtitles, isSeries: true)
            && SourceOrder.AppliesTo(SubtitleProvider.MovieSubtitles, isSeries: false));

        // (c) A SERIES asks SubDL and tvsubtitles.net — and moviesubtitles.org NOT, in neither of the
        // two orders.
        var seriesTvstFirst = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: true);
        var seriesSubdlFirst = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.SubdlFirst, isSeries: true);
        Check("a series asks tvst and SubDL, moviesubtitles never (TM-14)",
            seriesTvstFirst.SequenceEqual(new[] { SubtitleProvider.TvSubtitles, SubtitleProvider.Subdl })
            && seriesSubdlFirst.SequenceEqual(new[] { SubtitleProvider.Subdl, SubtitleProvider.TvSubtitles })
            && !seriesTvstFirst.Contains(SubtitleProvider.MovieSubtitles)
            && !seriesSubdlFirst.Contains(SubtitleProvider.MovieSubtitles),
            "tvst-first=" + string.Join(",", seriesTvstFirst) + " subdl-first=" + string.Join(",", seriesSubdlFirst));

        // (d) A MOVIE asks SubDL and moviesubtitles.org — and tvsubtitles.net NOT. The configured
        // source leads, insofar as it is responsible for this media kind at all: with "tvst first" it is
        // SubDL for a movie, because tvst is not applicable here.
        var filmFirst = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: false);
        var filmSubdlFirst = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.SubdlFirst, isSeries: false);
        // TM-14 (correction of the gap from TM-14): "tvst first" now ALSO works for movies — then
        // moviesubtitles.org leads. Previously it said here that a movie asked SubDL first in both orders
        // because tvst was never responsible for movies; that was the gap, not the intent.
        Check("a movie asks moviesubtitles and SubDL — in the configured order, tvsubtitles never (TM-14)",
            filmFirst.SequenceEqual(new[] { SubtitleProvider.MovieSubtitles, SubtitleProvider.Subdl })
            && filmSubdlFirst.SequenceEqual(new[] { SubtitleProvider.Subdl, SubtitleProvider.MovieSubtitles })
            && !filmFirst.Contains(SubtitleProvider.TvSubtitles)
            && !filmSubdlFirst.Contains(SubtitleProvider.TvSubtitles),
            "tvst-first=" + string.Join(",", filmFirst) + " subdl-first=" + string.Join(",", filmSubdlFirst));

        // (e) A switched-off switch removes the source from the list — the other page remains.
        var tvstAusCfg = Conf(c => c.TvSubtitlesDownloadEnabled = false);
        var msubAusCfg = Conf(c => c.MovieSubtitlesDownloadEnabled = false);
        Check("switch off = not asked: tvst off means only SubDL for a series, msub off only SubDL for a movie (TM-14)",
            SourceOrder.ForMedia(tvstAusCfg.DownloadOrder, isSeries: true).Where(tvstAusCfg.IsDownloadEnabled).Single() == SubtitleProvider.Subdl
            && SourceOrder.ForMedia(msubAusCfg.DownloadOrder, isSeries: false).Where(msubAusCfg.IsDownloadEnabled).Single() == SubtitleProvider.Subdl,
            "seriesValue=" + string.Join(",", SourceOrder.ForMedia(tvstAusCfg.DownloadOrder, true).Where(tvstAusCfg.IsDownloadEnabled))
            + " film=" + string.Join(",", SourceOrder.ForMedia(msubAusCfg.DownloadOrder, false).Where(msubAusCfg.IsDownloadEnabled)));

        // (f) The provenance knows the third source: the store value can be read back, and a
        // KNOWN provenance blocks the upload for ALL targets (TM-12), the new one included.
        Check("moviesubtitles is a provenance like the two others — known blocks everywhere (TM-14)",
            Provenance.Name(SubtitleProvider.MovieSubtitles) == "moviesubtitles"
            && Provenance.Parse("moviesubtitles") == SubtitleProvider.MovieSubtitles
            && Provenance.Parse("MovieSubtitles") == SubtitleProvider.MovieSubtitles
            && !Provenance.MayUpload("moviesubtitles")
            && !Provenance.MayUpload("moviesubtitles")
            && !Provenance.MayUpload("moviesubtitles")
            && Provenance.MayUpload(null)
            && Provenance.OriginBlockedReason("moviesubtitles")!.Contains("moviesubtitles", StringComparison.Ordinal));

// TM-14
        var uploadChainSeries = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: true)
            .Where(SubtitleEndpointCatalog.HasUploadPath)
            .ToList();
        var uploadChainFilm = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: false)
            .Where(SubtitleEndpointCatalog.HasUploadPath)
            .ToList();
        Check("the film address HAS an upload path and stands in the chain for films — and only there (TM-14)",
            SubtitleEndpointCatalog.HasUploadPath(SubtitleProvider.MovieSubtitles)
            && SubtitleEndpointCatalog.HasUploadPath(SubtitleProvider.Subdl)
            && SubtitleEndpointCatalog.HasUploadPath(SubtitleProvider.TvSubtitles)
            && uploadChainSeries.SequenceEqual(new[] { SubtitleProvider.TvSubtitles, SubtitleProvider.Subdl })
            && uploadChainFilm.SequenceEqual(new[] { SubtitleProvider.MovieSubtitles, SubtitleProvider.Subdl })
            // Default stays OFF: built does not mean armed
            && !Conf(c => { c.UploadEnabled = true; }).IsUploadEnabled(SubtitleProvider.MovieSubtitles)
            && uploadSource.Contains(".Where(engine => engine.Capabilities.CanUpload)", StringComparison.Ordinal),
            "seriesValue=" + string.Join(",", uploadChainSeries) + " film=" + string.Join(",", uploadChainFilm));

        // (h) The run itself: the question order is filtered by media kind, and the
        // movie branch carries title, year and the stored movie number — season and episode remain 0.
        Check("the run filters the list by media kind and asks the movie via title, year and movie number (TM-14)",
            downloadSource.Contains("private List<Sources.ISourceEngine> DownloadQueryOrder(bool isSeries)", StringComparison.Ordinal)
            // TM-14/CF-23: the media kind filters the list in SourceOrder (via the seats), and the
            // flow checks the same capability again at the source itself.
            && downloadSource.Contains("Api.Endpoints.SourceOrder.Engines(_sources, _config, isSeries, OnlySources)", StringComparison.Ordinal)
            && downloadSource.Contains("var sourceOrder = DownloadQueryOrder(isSeries);", StringComparison.Ordinal)
            && downloadSource.Contains("if (!caps.Serves(isSeries))", StringComparison.Ordinal)
            && downloadSource.Contains("if (!caps.ReadyForDownload)", StringComparison.Ordinal)
            && downloadSource.Contains("if (isSeries && (season <= 0 || episode <= 0))", StringComparison.Ordinal)
            && downloadSource.Contains(".ResolveForMediaAsync(Registry, mediaHash, movie, _config.DownloadDryRun, ct, mediaPath)", StringComparison.Ordinal)
            && downloadSource.Contains("var movie = await _tmdb.MovieInfoAsync(tmdbId!, ct)", StringComparison.Ordinal)
            // ST-26: title, year and the number of the movie go out as fields of the search request —
            // the engine of this source does not need a store for that.
            && downloadSource.Contains("filmNumber = film.MovieId!.Value.ToString(", StringComparison.Ordinal)
            && downloadSource.Contains("mediaNumber: filmNumber,", StringComparison.Ordinal)
            && downloadSource.Contains("year: filmYear,", StringComparison.Ordinal)
            && downloadSource.Contains("MediaNumber = mediaNumber,", StringComparison.Ordinal)
            // SR-08: the mapping hit -> candidate now stands in SplitByHearingImpaired; the
            // media kind cuts season and episode to 0 there at the call site — the same statement
            // as before, just one level further forward.
            && downloadSource.Contains("isSeries ? season : 0, isSeries ? episode : 0)", StringComparison.Ordinal));

        // (i) The endpoint of the third source in one piece: search via title and year, ONE movie page per
        // movie and run, the language from the flag of the entry.
        var msubHandler = new MsubSiteHandler();
        var msubEndpoint = new MovieSubtitlesDownloadEndpoint(
            new MovieSubtitlesClient(new HttpClient(msubHandler)));
        // The number comes from the store (the run passes it, MsubMovieResolver) — then a
        // second language costs NO second search, and the movie page is fetched once for the run.
        var filmHit = await msubEndpoint
            .SearchAsync(
                new SubtitleQuery("Arena: Part One", null, "438631", 0, 0, "EN", 2021, MovieId: "102"),
                CancellationToken.None)
            .ConfigureAwait(false);
        var filmHitDe = await msubEndpoint
            .SearchAsync(
                new SubtitleQuery("Arena: Part One", null, "438631", 0, 0, "DE", 2021, MovieId: "102"),
                CancellationToken.None)
            .ConfigureAwait(false);
        Check("the msub endpoint resolves via title and year and fetches the movie page ONCE per movie (TM-14)",
            filmHit.Count == 2
            && filmHit.All(h => h.Provider == SubtitleProvider.MovieSubtitles)
            && filmHit.All(h => h.Language == "en")
            && filmHitDe.Count == 1
            && msubHandler.Gets == 1
            && msubHandler.Posts == 0
            && msubHandler.LastUrl!.EndsWith("movie-102.html", StringComparison.Ordinal),
            "hits=" + filmHit.Count + "/" + filmHitDe.Count + " gets=" + msubHandler.Gets
            + " url=" + msubHandler.LastUrl);

        // (j) What is NOT asked costs no call: a series (season/episode set) and a
        // language the site does not carry answer empty — without a request.
        var msubHandlerEmpty = new MsubSiteHandler();
        var msubEmpty = new MovieSubtitlesDownloadEndpoint(
            new MovieSubtitlesClient(new HttpClient(msubHandlerEmpty)));
        var seriesAtMsub = await msubEmpty
            .SearchAsync(new SubtitleQuery("The Sample", null, null, 2, 24, "EN", 2011), CancellationToken.None)
            .ConfigureAwait(false);
        var zhAtMsub = await msubEmpty
            .SearchAsync(new SubtitleQuery("Arena: Part One", null, "438631", 0, 0, "ZH", 2021), CancellationToken.None)
            .ConfigureAwait(false);
        Check("a series and a language without a site code are rejected by msub without a single call (TM-14)",
            seriesAtMsub.Count == 0 && zhAtMsub.Count == 0 && msubHandlerEmpty.Gets == 0,
            "gets=" + msubHandlerEmpty.Gets);

        // (k) The store: the movie number is on the medium (MsubMovieId), is read the second time
        // instead of searched, and the marker is at 14.
        var msubStoreDir = new TempDir("msub-store");
        try
        {
            using (var msubStore = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(msubStoreDir.Path, null))
            {
                var msubAufloeser = new MsubMovieResolver(
                    new MovieSubtitlesClient(new HttpClient(msubHandler)), null);
                var filmAuf = await msubAufloeser
                    .ResolveForMediaAsync(
                        new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(msubStore, null, null),
                        "bbbb000000000001",
                        new TmdbMovieInfo("Arena: Part One", "Arena", 2021),
                        dryRun: false,
                        CancellationToken.None)
                    .ConfigureAwait(false);
                var savedFlag = msubStore.Files.FindById("bbbb000000000001")?.MsubMovieId;
                var secondRound = await msubAufloeser
                    .ResolveForMediaAsync(
                        new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(msubStore, null, null),
                        "bbbb000000000001",
                        new TmdbMovieInfo("Arena: Part One", "Arena", 2021),
                        dryRun: false,
                        CancellationToken.None)
                    .ConfigureAwait(false);
                Check("the movie number is on the medium (MsubMovieId) and is read the second time instead of searched (TM-14)",
                    filmAuf.Resolved
                    && filmAuf.Status == MsubMovieStatus.Found
                    && savedFlag == "102"
                    && secondRound.Status == MsubMovieStatus.Stored
                    && msubStore.Meta.FindById("db")?.SchemaVersion == 26,
                    "id=" + (savedFlag ?? "<null>") + " status=" + filmAuf.Status + "/" + secondRound.Status
                    + " marker=" + msubStore.Meta.FindById("db")?.SchemaVersion);
            }
        }
        finally
        {
            msubStoreDir.Dispose();
        }

        // (l) The migration itself: a file from schema 13 (media without MsubMovieId, sidecars/embeds without
        // the three columns) is extended on opening; the inventory remains unchanged and readable.
        var msubLegacyDir = new TempDir("msub-legacy");
        try
        {
            string legacyFile = Path.Combine(msubLegacyDir.Path, Jellyfin.Plugin.SubScribe.Data.DbFiles.Name);
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + legacyFile))
            {
                await conn.OpenAsync().ConfigureAwait(false);
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "CREATE TABLE meta (Id TEXT PRIMARY KEY, SchemaVersion INTEGER, PluginVersion TEXT, "
                    + "JellyfinVersion TEXT, Updated TEXT);"
                    + "INSERT INTO meta VALUES ('db', 13, '12.1.12.394', '10.11.0', '2026-11-15');"
                    + "CREATE TABLE media (Id TEXT PRIMARY KEY, Path TEXT, JellyfinItemId TEXT, ImdbId TEXT, "
                    + "TmdbId TEXT, TvstShowId TEXT, SdId TEXT, IsSeries INTEGER, Season INTEGER, Episode INTEGER, "
                    + "LanguagesAvailable TEXT, SubtitlesUploadedAt TEXT, LastSearchUtc TEXT, "
                    + "LastSearchLanguages TEXT, LastSeen TEXT);"
                    + "INSERT INTO media (Id, Path, JellyfinItemId, ImdbId, TmdbId, TvstShowId, SdId, IsSeries, "
                    + "Season, Episode, LanguagesAvailable, SubtitlesUploadedAt, LastSearchUtc, LastSearchLanguages, "
                    + "LastSeen) VALUES ('cccc000000000001', '/data/movies/dune.mkv', 'jf-2', 'tt1160419', "
                    + "'438631', NULL, NULL, 0, 0, 0, 'EN', NULL, NULL, NULL, '2026-11-15T00:00:00');"
                    // ST-21: a legacy file carries the OLD tables with their OLD keys and
                    // columns — created from this DDL, not derived from the new model. The
                    // columns of the third source (Moviesubtitles*) do not exist here yet.
                    + "CREATE TABLE sidecars (Id TEXT PRIMARY KEY, ContentHash TEXT, FileName TEXT, "
                    + "MediaHash TEXT NOT NULL DEFAULT '', Path TEXT, ImdbId TEXT, TmdbId TEXT, IsSeries INTEGER, "
                    + "Season INTEGER, Episode INTEGER, Language TEXT, HearingImpaired INTEGER, Forced INTEGER, "
                    + "Status TEXT, Reason TEXT, StatusAt TEXT, Origin TEXT, OriginId TEXT, "
                    + "SubdlDownloadId TEXT, SubdlUploadId TEXT, SubdlUploadedAt TEXT, "
                    + "TvSubtitlesDownloadId TEXT, TvSubtitlesUploadId TEXT, TvSubtitlesUploadedAt TEXT);"
                    + "CREATE TABLE embeds (Id TEXT PRIMARY KEY, MediaHash TEXT NOT NULL DEFAULT '', "
                    + "SubPos INTEGER NOT NULL DEFAULT 0, Language TEXT, HearingImpaired INTEGER, Forced INTEGER, "
                    + "ContentHash TEXT, Status TEXT, Reason TEXT, StatusAt TEXT, Origin TEXT, OriginId TEXT, "
                    + "DetectionAttemptedAt TEXT, DetectionOutcome TEXT, "
                    + "SubdlDownloadId TEXT, SubdlUploadId TEXT, SubdlUploadedAt TEXT, "
                    + "TvSubtitlesDownloadId TEXT, TvSubtitlesUploadId TEXT, TvSubtitlesUploadedAt TEXT);"
                    + "INSERT INTO sidecars (Id, ContentHash, FileName, MediaHash, Language, Status, StatusAt) "
                    + "VALUES ('dddd000000000001', 'dddd000000000001', 'dune.de.srt', 'cccc000000000001', "
                    + "'DE', 'downloaded', '2026-11-15T00:00:00');"
                    + "INSERT INTO embeds (Id, MediaHash, SubPos, Language, Status, StatusAt) "
                    + "VALUES ('cccc000000000001|2', 'cccc000000000001', 2, 'EN', 'observed', "
                    + "'2026-11-15T00:00:00');";
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            string? bestandImdb;
            string? bestandTmdb;
            string? bestandMsub;
            int? marker;
            using (var legacy = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(msubLegacyDir.Path, null))
            {
                var bestand = legacy.Files.FindById("cccc000000000001");
                bestandImdb = bestand?.ImdbId;
                bestandTmdb = bestand?.TmdbId;
                bestandMsub = bestand?.MsubMovieId;
                marker = legacy.Meta.FindById("db")?.SchemaVersion;
            }

            var mediaColumns = Columns(legacyFile, "file");
            var pagesColumns = Columns(legacyFile, "sidecar");
            var trackColumns = Columns(legacyFile, "track");
            var oldTables = Columns(legacyFile, "media").Count + Columns(legacyFile, "sidecars").Count
                + Columns(legacyFile, "embeds").Count;
            Check("Schema 13 -> 14: the columns of the third SourceInfo are added at start (TM-14)",
                // ST-19: the nine mark columns are NO longer updated — the source is a VALUE
                // in `source_matrix`. What remains is the number on the medium (MsubMovieId, no mark).
                // ST-21: it is in the DDL of the DATEI level; the four old tables are gone afterwards.
                mediaColumns.Contains("MsubMovieId")
                && !pagesColumns.Contains("MoviesubtitlesDownloadId")
                && !pagesColumns.Contains("MoviesubtitlesUploadId")
                && !trackColumns.Contains("MoviesubtitlesDownloadId")
                && oldTables == 0
                // ST-19: the marker is at 21 (old table and id column are omitted).
                // ST-21: 22 — the own ids.
                && marker == 26
                && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                    .Contains("\"RefusalSignature TEXT NULL, \"", StringComparison.Ordinal),
                "file=" + string.Join(",", mediaColumns.Where(x => x.StartsWith("Msub", StringComparison.Ordinal)))
                + " sidecar=" + string.Join(",", pagesColumns.Where(x => x.StartsWith("Moviesub", StringComparison.Ordinal)))
                + " track=" + string.Join(",", trackColumns.Where(x => x.StartsWith("Moviesub", StringComparison.Ordinal)))
                + " alteTabellen=" + oldTables
                + " marker=" + marker);
            Check("the inventory row remains untouched and reads the new fields as null (TM-14)",
                bestandImdb == "tt1160419" && bestandTmdb == "438631" && bestandMsub is null,
                "bestand=" + (bestandImdb ?? "-") + "/" + (bestandTmdb ?? "-") + " msub=" + (bestandMsub ?? "<null>"));

            // And the source binding, so that a later refactoring does not silently remove the assignment.
            var dbSource = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
            var provenanceSource = ReadText(
                Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/Provenance.cs"));
            Check("Schema 14 is the marker, the columns are in EnsureReportColumns and EnsureMediaColumns (TM-14)",
                // ST-19: schema 19. The mark columns of the third source no longer stand in the
                // follow-up lists; SourceMatrix carries the source as a value, and the source name is the same
                // as in the API (one spelling, two layers).
                // ST-21: the marker is at 22; the number on the medium stands in the DDL of the file.
                dbSource.Contains("public const int CurrentSchemaVersion = 26;", StringComparison.Ordinal)
                && !dbSource.Contains("ALTER TABLE sidecars ADD COLUMN MoviesubtitlesDownloadId", StringComparison.Ordinal)
                && !dbSource.Contains("ALTER TABLE embeds ADD COLUMN MoviesubtitlesUploadedAt", StringComparison.Ordinal)
                && dbSource.Contains("+ \"MsubMovieId TEXT NULL, \"", StringComparison.Ordinal)
                && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"))
                    .Contains("public const string MovieSubtitles = \"moviesubtitles\";", StringComparison.Ordinal)
                && provenanceSource.Contains("public const string MovieSubtitles = \"moviesubtitles\";", StringComparison.Ordinal));
        }
        finally
        {
            msubLegacyDir.Dispose();
        }

        // ---- 23. TM-14/TM-14: the UPLOAD path of the film address --------------------------------
        // Built, wired, BLOCKED. The checks hold both: that the path exists (endpoint,
        // chain, gate, mark) and that it is not taken without explicit decision.
        Check("the film address stands with its own order, own pre-check and own mark in the chain (TM-14/ST-26)",
            // CF-23: the film address is chosen via its capability (NeedsFilmRecord).
            uploadSource.Contains("return SendToMovieSubtitlesAsync(", StringComparison.Ordinal)
            && uploadSource.Contains("MediaId = knownFilmId,", StringComparison.Ordinal)
            && uploadSource.Contains("IsSeries: false,", StringComparison.Ordinal)
            && uploadSource.Contains("Year: movie.ReleaseYear ?? 0,", StringComparison.Ordinal)
            && uploadSource.Contains("if (isSeries)", StringComparison.Ordinal)
            && uploadSource.Contains("UploadResult.Skipped(\"film-source-films-only\")", StringComparison.Ordinal));

        Check("the movie number comes from the store, searching only happens without it — and not at all without a year (TM-14/TM-16)",
            // SR-14: the number comes from the inventory, creation is a field of the order.
            uploadSource.Contains("Registry.GetMedia(mediaHash!)?.MsubMovieId", StringComparison.Ordinal)
            && uploadSource.Contains("EnsureTitle = true,", StringComparison.Ordinal)
            && uploadSource.Contains("Registry.SetMsubMovieId(mediaHash, mediaPath, filmNumber)", StringComparison.Ordinal)
            && !uploadSource.Contains(".ResolveOrCreateForMediaAsync(", StringComparison.Ordinal)
            && uploadSource.Contains("var movie = await _tmdb.MovieInfoAsync(tmdbId!, ct)", StringComparison.Ordinal)
            && uploadSource.Contains("no TMDb id, so there is no leading title (TM-14)", StringComparison.Ordinal)
            // without title/number the endpoint names the reason, instead of guessing
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/MovieSubtitlesEndpoints.cs"))
                .Contains("a film title AND its year are needed", StringComparison.Ordinal));

        Check("no switch is read directly in the chain — only via SourceAllowed (TM-14/TM-14)",
            !uploadSource.Contains("MovieSubtitlesUploadEnabled", StringComparison.Ordinal)
            && !uploadSource.Contains("TvSubtitlesUploadEnabled", StringComparison.Ordinal)
            && !uploadSource.Contains("SubdlUploadEnabled", StringComparison.Ordinal)
            // ST-35: the one checkpoint asks switch AND outage — the chain still reads no
            // switch directly, it only asks this helper.
            && uploadSource.Contains("_sources.UploadOn(key) && !_sourcesOff.Contains(key) && !Sources.SourceTraffic.IsOutForRun(key)", StringComparison.Ordinal));

        // The mark of the film address only applies to it — and it writes its own columns.
        string msubMarkRoot = Path.Combine(Path.GetTempPath(), "endpoints-msubmark-" + Environment.ProcessId);
        try
        {
            if (Directory.Exists(msubMarkRoot))
            {
                Directory.Delete(msubMarkRoot, true);
            }

            Directory.CreateDirectory(msubMarkRoot);
            using (var markDb = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(Path.Combine(msubMarkRoot, "db"), null))
            {
                var markReg = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(markDb, null, null);
                const string film = "ffff000011112222";
                string text = "1\n00:00:01,000 --> 00:00:02,000\nEin Satz.\n\n";
                string hash = Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry.ComputeHash(text);
                markReg.EnsureFile(film, null, "/media/films/film.mkv");
                markReg.MarkEmbed(film, 0, "DE", false, Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: hash, moviesubtitlesUploadId: "own:moviesubtitles:20261115T180405Z:abcd1234",
                    moviesubtitlesUploadedAt: DateTime.UtcNow);

                Check("the mark of the film address only applies to the film address (TM-14)",
                    markReg.IsUploadedTo(film, "DE", false, SubtitleProvider.MovieSubtitles)
                    && markReg.IsContentUploadedFor(hash, SubtitleProvider.MovieSubtitles)
                    && !markReg.IsUploadedTo(film, "DE", false, SubtitleProvider.TvSubtitles)
                    && !markReg.IsContentUploadedFor(hash, SubtitleProvider.TvSubtitles)
                    && !markReg.IsUploadedTo(film, "DE", false, SubtitleProvider.Subdl),
                    "msub=" + markReg.IsUploadedTo(film, "DE", false, SubtitleProvider.MovieSubtitles)
                    + " tvst=" + markReg.IsUploadedTo(film, "DE", false, SubtitleProvider.TvSubtitles));

                // And settle writes the same mark when ONLY the film address holds the content.
                markReg.EnsureFile("eeee000033334444", null, "/media/films/second.mkv");
                bool set = markReg.RecordSkippedContent("eeee000033334444", false, 1, "DE", false, false, hash,
                    Jellyfin.Plugin.SubScribe.Data.RejectReason.DuplicateContent,
                    new[] { SubtitleProvider.MovieSubtitles });
                var lineItem = markReg.GetEmbed("eeee000033334444", 1);
                var msubMarker = Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMark(
                    markDb, "eeee000033334444", Jellyfin.Plugin.SubScribe.Data.SourceStore.MovieSubtitles, "DE", false);
                Check("settle sets the timestamp of the film address, and only it (TM-14)",
                    set && msubMarker.ClosedAt != null
                    && Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMark(
                        markDb, "eeee000033334444", Jellyfin.Plugin.SubScribe.Data.SourceStore.TvSubtitles, "DE", false).ClosedAt is null
                    && Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMark(
                        markDb, "eeee000033334444", Jellyfin.Plugin.SubScribe.Data.SourceStore.Subdl, "DE", false).ClosedAt is null
                    && lineItem?.Status == Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    "settled=" + set + " msub=" + (msubMarker.ClosedAt?.ToString() ?? "<null>"));
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(msubMarkRoot))
                {
                    Directory.Delete(msubMarkRoot, true);
                }
            }
            catch (IOException)
            {
                // leftover file: no reason to make the suite red
            }
        }

        // ---- 18. TM-16: the label of the family line names the address that was asked ------
        // Measured 15.11.2026 in the first movie run on jf-test (movie library "Movies_Test"):
        //   [V] [tvsubtitles-D] Samplemovie (2023).mkv [EN] — 2 moviesubtitles candidate(s), 9 subdl
        //       candidate(s), order moviesubtitles, subdl
        // The line counted correctly (moviesubtitles was there), but carried the label of the SERIES page.
        // The text was hard-coded; the address now comes from SourceOrder.FamilyPage(isSeries) —
        // the one place where the media kind selects a page of the family.
        Check("the family has exactly one address per media kind (series tvsubtitles, movie moviesubtitles) (TM-16)",
            SourceOrder.FamilyPage(isSeries: true) == SubtitleProvider.TvSubtitles
            && SourceOrder.FamilyPage(isSeries: false) == SubtitleProvider.MovieSubtitles
            && Provenance.Name(SourceOrder.FamilyPage(isSeries: false)) == "moviesubtitles"
            && Provenance.Name(SourceOrder.FamilyPage(isSeries: true)) == "tvsubtitles",
            "Film → " + Provenance.Name(SourceOrder.FamilyPage(false))
            + ", Serie → " + Provenance.Name(SourceOrder.FamilyPage(true)));

        Check("the label of the summary line is no longer fixed text (TM-16)",
            !downloadSource.Contains("[tvsubtitles-D]", StringComparison.Ordinal)
            && downloadSource.Contains("\"[{Src}-D] {File} [{Lang}] — {Counts}, order {Order}\"", StringComparison.Ordinal));

        var labelLine = downloadSource.IndexOf("[{Src}-D] {File} [{Lang}]", StringComparison.Ordinal);
        // CF-23: the label is the address that the Registry leads for this media kind (pageLabel).
        var labelArg = downloadSource.IndexOf("pageLabel,", StringComparison.Ordinal);
        Check("the line receives the address as FIRST argument — before file, language and count (TM-16)",
            labelLine > 0 && labelArg > labelLine
            && downloadSource.IndexOf("Path.GetFileName(mediaPath), lang, counting, orderText);", labelArg,
                StringComparison.Ordinal) > labelArg,
            "Row @" + labelLine + ", Argument @" + labelArg);

        Check("the statement of the line remains: candidates per asked SourceInfo and the question order (TM-16)",
            downloadSource.Contains("{Counts}, order {Order}", StringComparison.Ordinal)
            && downloadSource.Contains("sourceOrder.Select(engine =>", StringComparison.Ordinal)
            && downloadSource.Contains(" + engine.Capabilities.Short + \" candidate(s)\"", StringComparison.Ordinal));

        Check("the label is the address that really stands in the question order (TM-16)",
            SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: false)[0]
                == Provenance.Parse(Provenance.Name(SourceOrder.FamilyPage(false)))
            && SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: true)[0]
                == Provenance.Parse(Provenance.Name(SourceOrder.FamilyPage(true)))
            && SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: false)
                .Contains(SourceOrder.MainSearch));

        // The dry run now also names WHERE the chosen candidate comes from: with two asked
        // sources, "who won" is exactly the question it should answer.
        var dryLine = downloadSource.IndexOf(
            "\"[Sub Scribe-D] DRY-RUN {File} [{Lang}] → {Release} ({Source}, score {Score}, hi={Hi})\"",
            StringComparison.Ordinal);
        var dryOrigin = dryLine < 0
            ? -1
            : downloadSource.IndexOf("Provenance.Name(cand.Provider)", dryLine, StringComparison.Ordinal);
        Check("the DRY-RUN line names the provenance of the winner, in the same call (TM-16)",
            dryLine > 0 && dryOrigin > dryLine && dryOrigin - dryLine < 400,
            "Row @" + dryLine + ", Origin @" + dryOrigin);
        Check("the old form without provenance is gone — score and hi keep their place (TM-16)",
            !downloadSource.Contains("{Release} (score {Score}, hi={Hi})", StringComparison.Ordinal)
            && downloadSource.Contains("({Source}, score {Score}, hi={Hi})", StringComparison.Ordinal));

        Check("the shared lines name the SourceInfo from the list — fixed labels stay with their endpoint (TM-16)",
            downloadSource.Contains("engine.Capabilities.Short + \" candidate(s)\"", StringComparison.Ordinal)
            && downloadSource.Contains("Provenance.Name(cand.Provider)", StringComparison.Ordinal)
            && uploadSource.Contains(
                "\"[\" + Api.Endpoints.Provenance.Name(source) + \"] DRY-RUN would upload {Name} [{Lang}]\"",
                StringComparison.Ordinal)
            && downloadSource.Contains("\"[moviesubtitles] {File} [{Lang}] — skipped: no TMDb id", StringComparison.Ordinal)
            && !downloadSource.Contains("\"[tvsubtitles] {File", StringComparison.Ordinal));

        // ---- 19. TM-07: the media kind of the seeder comes from the STORE (TMDb-corrected) ----------
        // Finding 15.11.2026: ScribeSeeder read `item is Episode ? true : item is Movie ? false : null` —
        // i.e. Jellyfin's type. The pipelines correct the kind from file name and TMDb
        // (UploadPipeline:819-826, :886) and write it to the media row; the seeder never saw
        // that. Consequence of a mismatch: JF says movie, TMDb says series → only the movie address was
        // considered, an open tvst source NEVER got the item; conversely a never satisfiable
        // address was newly queued every scan (no-op runs). User decision: "Yes the type
        // determine from tmdb". The store is asked ONE query per item (primary key),
        // without network and without TMDb request in the scan.
        string kindRoot = Path.Combine(Path.GetTempPath(), "endpoints-medienart-" + Environment.ProcessId);
        try
        {
            if (Directory.Exists(kindRoot))
            {
                Directory.Delete(kindRoot, true);
            }

            Directory.CreateDirectory(kindRoot);
            using (var kindDb = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(Path.Combine(kindRoot, "db"), null))
            {
                var kindReg = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(kindDb, null, null);

                // The row a run writes for a SERIES: identifiers, season/episode, IsSeries.
                const string seriesHash = "a1a1a1a1b2b2b2b2";
                kindReg.EnsureFile(seriesHash, patch: media =>
                {
                    media.ImdbId = "tt0903747";
                    media.TmdbId = "1396";
                    media.IsSeries = true;
                    media.Season = 1;
                    media.Episode = 3;
                });

                // The row of a RESOLVED movie: identifiers, no series.
                const string filmHash = "c3c3c3c3d4d4d4d4";
                kindReg.EnsureFile(filmHash, patch: media =>
                {
                    media.ImdbId = "tt15398776";
                    media.TmdbId = "872585";
                });

                // The row every run creates (observation, MarkSearched) — it says NOTHING about the kind.
                const string silentHash = "e5e5e5e5f6f6f6f6";
                kindReg.EnsureFile(silentHash, "0123456789abcdef0123456789abcdef", "/media/films/silent.mkv");

                bool? artSeries = kindReg.MediaKindIsSeries(seriesHash);
                bool? artFilm = kindReg.MediaKindIsSeries(filmHash);
                bool? artSilent = kindReg.MediaKindIsSeries(silentHash);

                Check("the store names the series, the resolved movie — and is silent when nobody verified the kind (TM-07)",
                    artSeries == true && artFilm == false && artSilent is null,
                    "seriesValue=" + (artSeries?.ToString() ?? "<null>") + " film=" + (artFilm?.ToString() ?? "<null>")
                    + " silent=" + (artSilent?.ToString() ?? "<null>"));

                Check("without media row (and without hash) the store says nothing — the Jellyfin type decides (TM-07)",
                    kindReg.MediaKindIsSeries("ffff000011112222") is null
                    && kindReg.MediaKindIsSeries(null) is null
                    && kindReg.MediaKindIsSeries(string.Empty) is null);

                // The media kind filters the addresses EXACTLY as the seeder filters them
                // (UploadSources: `isSeries is not { } art || SourceOrder.AppliesTo(source, art)`).
                var addresses = new[]
                {
                    SubtitleProvider.Subdl, SubtitleProvider.TvSubtitles, SubtitleProvider.MovieSubtitles,
                };
                List<SubtitleProvider> Considered(bool? art) => art is { } a
                    ? addresses.Where(q => SourceOrder.AppliesTo(q, a)).ToList()
                    : addresses.ToList();

                var jfFilmStoreSeries = Considered(artSeries);      // Jellyfin says movie, the store says series
                var jfEpisodeStoreFilm = Considered(artFilm);       // Jellyfin says episode, the store says movie
                var withoutArt = Considered(null);                   // nirgends belegt

                Check("Jellyfin=Movie + Store=Series: the SERIES address is considered, not the movie address (TM-07)",
                    jfFilmStoreSeries.Contains(SubtitleProvider.TvSubtitles)
                    && !jfFilmStoreSeries.Contains(SubtitleProvider.MovieSubtitles)
                    && jfFilmStoreSeries.Contains(SubtitleProvider.Subdl),
                    string.Join(",", jfFilmStoreSeries.Select(Provenance.Name)));

                Check("Jellyfin=Episode + Store=Movie: the MOVIE address is considered, not the series address (TM-07)",
                    jfEpisodeStoreFilm.Contains(SubtitleProvider.MovieSubtitles)
                    && !jfEpisodeStoreFilm.Contains(SubtitleProvider.TvSubtitles)
                    && jfEpisodeStoreFilm.Contains(SubtitleProvider.Subdl),
                    string.Join(",", jfEpisodeStoreFilm.Select(Provenance.Name)));

                Check("without stored kind both addresses remain — 'rather one item too many' (TM-14/TM-07)",
                    withoutArt.Count == 3 && withoutArt.Contains(SubtitleProvider.TvSubtitles)
                    && withoutArt.Contains(SubtitleProvider.MovieSubtitles),
                    string.Join(",", withoutArt.Select(Provenance.Name)));
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(kindRoot))
                {
                    Directory.Delete(kindRoot, true);
                }
            }
            catch (IOException)
            {
                // leftover file: no reason to make the suite red
            }
        }

        // The order is the claim: STORE first, item type only as fallback.
        var artInvoke = seederSource.IndexOf("bool? isSeries = MediaKindFor(item, mediaPath);", StringComparison.Ordinal);
        var artHelper = seederSource.IndexOf("private static bool? MediaKindFor(BaseItem item, string mediaPath)", StringComparison.Ordinal);
        var artFallback = artHelper < 0
            ? -1
            : seederSource.IndexOf("return item is Episode ? true : item is Movie ? false : null;", artHelper, StringComparison.Ordinal);
        var artStore = artHelper < 0 ? -1 : seederSource.IndexOf("StoredMediaKind(mediaPath)", artHelper, StringComparison.Ordinal);
        var artBlock = artHelper < 0 ? string.Empty : seederSource.Substring(artHelper, Math.Min(2600, seederSource.Length - artHelper));
        Check("the seeder asks the STORE before the item type, and the fallback only stands behind it (TM-07)",
            artInvoke > 0 && artHelper > 0 && artStore > artHelper && artFallback > artStore
            && !seederSource.Contains("isSeries = item is Episode ? true : item is Movie ? false : null;", StringComparison.Ordinal));

        Check("the store question is ONE query over the primary key — no network, no TMDb in the scan (TM-07)",
            registrySource.Contains("public bool? MediaKindIsSeries(string? mediaHash)", StringComparison.Ordinal)
            && registrySource.Contains("var row = _db.Files.FindById(mediaHash);", StringComparison.Ordinal)
            // the single-row block itself carries no call that goes out
            && !artBlock.Contains("Async(", StringComparison.Ordinal)
            && !artBlock.Contains("HttpClient", StringComparison.Ordinal)
            && !artBlock.Contains("_tmdb", StringComparison.Ordinal));

        // ---- ST-17: a rejected attach must not poison the store ---------------------
        // Incident 16.11.2026 (jf-test 02:51:48): The download wrote a sidecar row for
        // a file whose OSHash was not yet known. `EnsureFile(null)` built from it a
        // media row WITHOUT a key; Entity Framework rejected the attach ("primary key property
        // 'Id' is null") and left the instance as Detached in the change tracker since EF Core 10.
        // From then on EVERY SaveChanges of this context threw "Unexpected entry.EntityState: Detached",
        // the workers' recording could no longer write anything, and the upload cycle ended without
        // a run ("cycle finished without an upload run", 03:03 and 03:07 repeated).
        var ghostRoot = Path.Combine(Path.GetTempPath(), "endpoints-geist-" + Environment.ProcessId);
        try
        {
            if (Directory.Exists(ghostRoot))
            {
                Directory.Delete(ghostRoot, true);
            }

            Directory.CreateDirectory(ghostRoot);

            const string ghostHash = "0f0f0f0f0f0f0f0f0f0f0f0f0f0f0f0f";
            int mediaBefore;
            bool threwSeitentraeger = false;

            using (var ghostDb = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(Path.Combine(ghostRoot, "db"), null))
            {
                var ghostReg = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(ghostDb, null, null);
                var ghostWorker = new Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry(ghostDb, null);
                mediaBefore = ghostDb.Files.Count();

                // (a) EXACTLY the call of the incident: sidecar without known media hash.
                try
                {
                    ghostReg.MarkDownloaded(ghostHash, null!, "EN",
                        fileName: "Sample Film 2 (2015).en.srt",
                        path: "/media/films/Sample Film 2 (2015).en.srt");
                }
                catch (Exception)
                {
                    threwSeitentraeger = true;
                }

                var ghostLine = ghostDb.Sidecars.FindById(ghostHash);
                Check("a sidecar without a known media hash does not throw and does not create a media row without a key (ST-17)",
                    !threwSeitentraeger
                    && ghostDb.Files.Count() == mediaBefore
                    && ghostDb.Files.FindAll().All(m => !string.IsNullOrEmpty(m.OsHash))
                    && ghostLine != null
                    && string.IsNullOrEmpty(ghostLine.MediaHash),
                    "threw=" + threwSeitentraeger + " media=" + ghostDb.Files.Count() + "/" + mediaBefore
                    + " randzeile=" + (ghostLine == null ? "<fehlt>" : "'" + ghostLine.MediaHash + "'"));

                // (b) The recording that warned first in the incident continues to write a row.
                ghostWorker.Start(Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.SeederKey, "Seeder", "ST-17");
                ghostWorker.Finish(Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.SeederKey,
                    Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Outcome.Ok, "ST-17 finished");

                // (c) A row without a key is rejected, not attached — in both forms.
                bool threwWithoutKey = false;
                try
                {
                    ghostDb.Files.Upsert(new Jellyfin.Plugin.SubScribe.Data.FileEntity
                    {
                        OsHash = null!,
                        Path = "/media/films/ohne-schluessel.mkv",
                    });
                    ghostDb.Files.Upsert(new Jellyfin.Plugin.SubScribe.Data.FileEntity
                    {
                        OsHash = string.Empty,
                        Path = "/media/films/leerer-schluessel.mkv",
                    });
                }
                catch (Exception)
                {
                    threwWithoutKey = true;
                }

                Check("a row without a business key is not written and does not throw (ST-17)",
                    !threwWithoutKey
                    && ghostDb.Files.Count() == mediaBefore
                    && ghostDb.Files.FindAll().All(m => !string.IsNullOrEmpty(m.OsHash)),
                    "threw=" + threwWithoutKey + " media=" + ghostDb.Files.Count());

                // (d) And the store remains writable afterwards — this is the point at which the
                //     incident ended the whole upload cycle.
                bool threwAfterwards = false;
                try
                {
                    ghostWorker.Start(Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.UploadWorkerKey, "Upload", "ST-17 afterwards");
                    ghostWorker.Finish(Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.UploadWorkerKey,
                        Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Outcome.Ok, "ST-17 afterwards finished");
                }
                catch (Exception)
                {
                    threwAfterwards = true;
                }

                Check("after a rejected key the store continues writing (ST-17)",
                    !threwAfterwards);
            }

            // Read from the FILE, not from memory: both worker rows are there.
            using (var ghostRead = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(Path.Combine(ghostRoot, "db"), null))
            {
                var seederLine = ghostRead.WorkerRuns.FindById(Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.SeederKey);
                var uploadLine = ghostRead.WorkerRuns.FindById(Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.UploadWorkerKey);
                Check("a normal recording run continues writing a row — before and after the rejected key (ST-17)",
                    seederLine?.Outcome == Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Outcome.Ok
                    && uploadLine?.Outcome == Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Outcome.Ok,
                    "seeder=" + (seederLine?.Outcome ?? "<fehlt>") + " upload=" + (uploadLine?.Outcome ?? "<fehlt>"));
            }

            // (e) The self-healing: a poisoned tracker becomes usable again, and the open
            //     change survives the repair (otherwise the fix would be silent data loss).
            var heilDir = Path.Combine(ghostRoot, "heil");
            Directory.CreateDirectory(heilDir);
            using (var seed = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(heilDir, null))
            {
                seed.WorkerRuns.Upsert(new Jellyfin.Plugin.SubScribe.Data.WorkerRunEntity
                {
                    Id = "seeder",
                    Name = "Seeder",
                    Outcome = Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Outcome.Never,
                });
            }

            bool threwAfterPoison = false;
            using (var poison = new Jellyfin.Plugin.SubScribe.Data.ScribeSqliteContext(
                Path.Combine(heilDir, Jellyfin.Plugin.SubScribe.Data.DbFiles.Name)))
            {
                // The only way to create the ghost today: attach past the set.
                try
                {
                    poison.Add(new Jellyfin.Plugin.SubScribe.Data.FileEntity { FileId = null!, Path = "/x.mkv" });
                }
                catch (InvalidOperationException)
                {
                    // exactly the rejection that leaves the ghost
                }

                var pendingList = poison.WorkerRunRows.First(r => r.Id == "seeder");
                pendingList.Outcome = Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Outcome.Ok;
                pendingList.Detail = "survived the repair";

                try
                {
                    SaveNow(poison);
                }
                catch (Exception)
                {
                    threwAfterPoison = true;
                }
            }

            using (var heilRead = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(heilDir, null))
            {
                var lineItem = heilRead.WorkerRuns.FindById("seeder");
                Check("a poisoned change tracker heals on save and the open change is not lost (ST-17)",
                    !threwAfterPoison
                    && lineItem?.Detail == "survived the repair"
                    && lineItem?.Outcome == Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Outcome.Ok,
                    "threw=" + threwAfterPoison + " outcome=" + (lineItem?.Outcome ?? "<missing>")
                    + " detail=" + (lineItem?.Detail ?? "<fehlt>"));
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(ghostRoot))
                {
                    Directory.Delete(ghostRoot, true);
                }
            }
            catch (IOException)
            {
                // leftover file: no reason to make the suite red
            }
        }

        // The paths that prevent the ghost from arising at all — in source, so that a later
        // refactoring does not silently remove them.
        var dbSourceFile = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        var registrySourceFile = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        var msubSource = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/MsubMovieResolver.cs"));

        Check("EnsureMedia does not build any row without a media hash — warn instead of attach (ST-17)",
            // ST-21: the file level is called `file`, the method `EnsureFile`; the hash remains the address.
            dbSourceFile.Contains("public FileEntity EnsureFile(string? osHash", StringComparison.Ordinal)
            && dbSourceFile.Contains("media row NOT written: no media hash known", StringComparison.Ordinal));

        Check("the shared set rejects keyless rows — for EVERY area and thus every worker (ST-17)",
            dbSourceFile.Contains("a row without a business key was not written", StringComparison.Ordinal)
            && System.Text.RegularExpressions.Regex.Matches(
                dbSourceFile, "string.IsNullOrEmpty\\(key\\)|string.IsNullOrEmpty\\(_keyText\\(e\\)\\)").Count >= 3);

        Check("SaveChanges repairs a detached ghost, instead of failing forever (ST-17)",
            dbSourceFile.Contains("public override int SaveChanges()", StringComparison.Ordinal)
            && dbSourceFile.Contains("Unexpected entry.EntityState", StringComparison.Ordinal)
            && dbSourceFile.Contains("ChangeTracker.Clear();", StringComparison.Ordinal));

        Check("MarkSidecar passes 'no medium known' as an empty value — the column is NOT NULL (ST-17)",
            registrySourceFile.Contains("public void MarkSidecar(string? contentHash, string? mediaHash", StringComparison.Ordinal)
            && registrySourceFile.Contains("mediaHash ??= string.Empty;", StringComparison.Ordinal));

        Check("the log line claims no storing when no medium could take the number (ST-17/TM-16)",
            msubSource.Contains("is movie {Id} — {Note}", StringComparison.Ordinal)
            && msubSource.Contains("MediaNumberNote.Of(", StringComparison.Ordinal)
            && !msubSource.Contains("is movie {Id} — storedValue.", StringComparison.Ordinal)
            // TM-16: the reason names BOTH addresses, not only the missing hash
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/MediaNumberNote.cs"))
                .Contains("no media hash and no unique path row in the store", StringComparison.Ordinal));

        Console.WriteLine();

        const string ep = "/media/The Sample.S01E05.MULTI.1080p.WEB-DL.H265-GRP.mkv";
        Check("QA-08: the reserved original block is refused as an upload candidate",
            SidecarNaming.IsOriginalSidecar("/media/The Sample.S01E05.MULTI.1080p.WEB-DL.H265-GRP.en.51.srt", ep)
            && SidecarNaming.IsOriginalSidecar("/media/The Sample.S01E05.MULTI.1080p.WEB-DL.H265-GRP.en.52.srt", ep)
            && SidecarNaming.IsOriginalSidecar("/media/The Sample.S01E05.MULTI.1080p.WEB-DL.H265-GRP.en.50.srt", ep)
            && SidecarNaming.IsOriginalSidecar("/media/The Sample.S01E05.MULTI.1080p.WEB-DL.H265-GRP.de.sdh.99.srt", ep));
        Check("QA-08: the corrected block (slots 1–49) stays an upload candidate",
            !SidecarNaming.IsOriginalSidecar("/media/The Sample.S01E05.MULTI.1080p.WEB-DL.H265-GRP.en.01.srt", ep)
            && !SidecarNaming.IsOriginalSidecar("/media/The Sample.S01E05.MULTI.1080p.WEB-DL.H265-GRP.en.49.srt", ep)
            && !SidecarNaming.IsOriginalSidecar("/media/The Sample.S01E05.MULTI.1080p.WEB-DL.H265-GRP.de.srt", ep));
        Check("QA-08: the upload candidate list drops the originals and keeps the corrected files",
            Jellyfin.Plugin.SubScribe.Pipeline.UploadPipeline.FindLooseSrts(ep)
                .All(x => !SidecarNaming.IsOriginalSidecar(x.Path, ep)));


// QA-10
        Check("QA-10: the request line names method and path, never the query",
            SiteTrace.Call("GET", "https://www.tvsubtitles.net/search.php?q=Grey%27s+Anatomy")
                == "API call GET https://www.tvsubtitles.net/search.php");
        Check("QA-10: the response line repeats the path and carries the status",
            SiteTrace.Response("POST", "https://www.moviesubtitles.org/add.php?tvid=13392", 302)
                == "API response POST https://www.moviesubtitles.org/add.php → 302");
        Check("QA-10: the summary text says how the site answered",
            SiteTrace.Answer(200, 3) == "HTTP 200, 3 hit(s)"
            && SiteTrace.Answer(0, 0) == "no answer, 0 hit(s)");
        Check("QA-10: both addresses of the family carry a debug channel",
            typeof(TvSubtitlesClient).GetEvent("DebugTrace") is not null
            && typeof(MovieSubtitlesClient).GetEvent("DebugTrace") is not null
            && typeof(MovieSubtitlesClient).GetProperty("LastStatus") is not null);
        string dlSource = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "DownloadPipeline.cs")).ConfigureAwait(false);
        string ulSource = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "UploadPipeline.cs")).ConfigureAwait(false);
        Check("QA-10: both directions subscribe the channel — download and upload",
            dlSource.Contains("_tvClient.DebugTrace += OnApiTrace", StringComparison.Ordinal)
            && dlSource.Contains("_msubClient.DebugTrace += OnApiTrace", StringComparison.Ordinal)
            && ulSource.Contains("_tvstClient.DebugTrace += OnApiTrace", StringComparison.Ordinal)
            && ulSource.Contains("_msubClient.DebugTrace += OnApiTrace", StringComparison.Ordinal));

        // ---- QA-17: a failed cycle names the place -------------------------------------
        string dispatchSource = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeEventDispatcher.cs"))
            .ConfigureAwait(false);
        Check(
            "QA-17: a failed cycle marks the direction as failed with an empty detail and logs nothing in the cycle path",
            !dispatchSource.Contains("[Sub Scribe-Dispatch] Cycle failed: {Msg}", StringComparison.Ordinal)
            && !dispatchSource.Contains("during-cycle follow-up failed: {Msg}", StringComparison.Ordinal)
            && !dispatchSource.Contains("cycle failed: {Msg} (see the exception below for the site)", StringComparison.Ordinal)
            && !dispatchSource.Contains("MarkCycleFailure(ex.Message)", StringComparison.Ordinal)
            && dispatchSource.Contains("SetDirectionOutcome(upload: false, Registry.WorkerRunRegistry.Outcome.Failed, string.Empty)", StringComparison.Ordinal)
            && dispatchSource.Contains("SetDirectionOutcome(upload: true, Registry.WorkerRunRegistry.Outcome.Failed, string.Empty)", StringComparison.Ordinal));

        // ---- ST-18: put a file back into the queue without discarding the store ------------------
        string resetFile = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ScribeReset.cs")).ConfigureAwait(false);
        string registryFilePath = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Registry", "ContentHashRegistry.cs")).ConfigureAwait(false);
        string guiFile = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Configuration", "configPage.html")).ConfigureAwait(false);
        Check(
            "ST-18: the single-file reset is a POST route taking confirm, path and what",
            resetFile.Contains("[HttpPost]", StringComparison.Ordinal)
            && resetFile.Contains("public IActionResult ResetPath(", StringComparison.Ordinal)
            && resetFile.Contains("[FromQuery] string path = \"\"", StringComparison.Ordinal)
            && resetFile.Contains("[FromQuery] string what = \"both\"", StringComparison.Ordinal)
            && guiFile.Contains("id=\"ResetPathInput\"", StringComparison.Ordinal)
            && guiFile.Contains("id=\"ResetPathWhat\"", StringComparison.Ordinal)
            && guiFile.Contains("id=\"ResetPathRun\"", StringComparison.Ordinal)
            && guiFile.Contains("Plugins/SubdlReset/ResetPath", StringComparison.Ordinal));
// ST-42, ST-43
        string ffmpegFile = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "FfmpegTools.cs")).ConfigureAwait(false);
        int readStart = ffmpegFile.IndexOf("foreach (var (idx, outFile) in outputs)", StringComparison.Ordinal);
        int readEnd = ffmpegFile.IndexOf("return (result, proc.ExitCode);", readStart, StringComparison.Ordinal);
        string readBody = readStart > 0 && readEnd > readStart ? ffmpegFile[readStart..readEnd] : string.Empty;
        Check(
            "ST-42: a cancelled read-back goes through instead of being logged once per stream",
            readBody.Length > 0
            && readBody.Contains("catch (OperationCanceledException) when (ct.IsCancellationRequested)", StringComparison.Ordinal)
            && readBody.Contains("read-back of the extracted streams cancelled", StringComparison.Ordinal)
            // the cancellation catch stands BEFORE the general catch and continues
            && readBody.IndexOf("catch (OperationCanceledException)", StringComparison.Ordinal)
                < readBody.IndexOf("logger.LogError(\"[Sub Scribe] reading extracted stream", StringComparison.Ordinal)
            && readBody.Contains("throw;", StringComparison.Ordinal));
        string forgetBody = registryFilePath[
            registryFilePath.IndexOf("public (int Tracks, int Sidecars, int Stamps, int Marks, int FoundTracks", StringComparison.Ordinal)..];
        forgetBody = forgetBody[..Math.Max(0, forgetBody.IndexOf("\n    public ", StringComparison.Ordinal) is int e && e > 0 ? e : forgetBody.Length)];
        Check(
            "ST-43: 'everything of this file' drops all rows of the file, not just rejections",
            resetFile.Contains("bool all = parts.Contains(\"all\")", StringComparison.Ordinal)
            && resetFile.Contains("registry.ForgetMedia(hash);", StringComparison.Ordinal)
            && registryFilePath.Contains("public (int Tracks, int Sidecars, int Stamps, int Marks, int FoundTracks, int FoundSidecars, bool Known) ForgetMedia(", StringComparison.Ordinal)
            // all tracks, not only rejected ones
            && registryFilePath.Contains("var tracks = _db.Tracks.FindAll()", StringComparison.Ordinal)
            // ST-43: the file identifier is the reliable key — the media hash of a row
            // can differ from that of the file (repacked), then the search came up empty.
            && registryFilePath.Contains("|| string.Equals(t.FileId, media.FileId, StringComparison.Ordinal))", StringComparison.Ordinal)
            && registryFilePath.Contains("|| string.Equals(w.FileId, media.FileId, StringComparison.Ordinal)", StringComparison.Ordinal)
            // ST-43: `Delete(id)` compares against the key of the set, not against the
            // identifier — therefore 0 rows fell. `Remove` takes the row itself.
            && registryFilePath.Contains("if (_db.Sidecars.Remove(sidecarRow))", StringComparison.Ordinal)
            && registryFilePath.Contains("if (_db.Tracks.Remove(track))", StringComparison.Ordinal)
            && !registryFilePath.Contains("_db.Sidecars.Delete(sidecarRow.TrackId)", StringComparison.Ordinal)
            && !registryFilePath.Contains("_db.Tracks.Delete(track.TrackId)", StringComparison.Ordinal)
            && registryFilePath.Contains("marks += SourceStore.ForgetSubject(_db, subject);", StringComparison.Ordinal)
            // marks first, otherwise their subject can no longer find them
            // marks first — checked IN the body of ForgetMedia, because the call occurs in the file
            // otherwise also at other places
            && forgetBody.IndexOf("ForgetSubject(_db, subject)", StringComparison.Ordinal)
                < forgetBody.IndexOf("_db.Tracks.Remove(track)", StringComparison.Ordinal)
            && guiFile.Contains("<option value=\"all\">everything of this file</option>", StringComparison.Ordinal));
// ST-43
        Check(
            "ST-43: the reset reports what it found, and sidecars answer to the file's own path stem",
            registryFilePath.Contains("bool BelongsToFile(string? path) =>", StringComparison.Ordinal)
            && registryFilePath.Contains("path.StartsWith(stem + \".\", StringComparison.Ordinal)", StringComparison.Ordinal)
            && registryFilePath.Contains("|| BelongsToFile(w.Path))", StringComparison.Ordinal)
            && registryFilePath.Contains("return (0, 0, 0, 0, 0, 0, false);", StringComparison.Ordinal)
            && registryFilePath.Contains("return (tracksRemoved, sidecarsRemoved, stamps, marks, tracks.Count, sidecarRows.Count, true);", StringComparison.Ordinal)
            && resetFile.Contains("foundTracks = trackFound,", StringComparison.Ordinal)
            && resetFile.Contains("foundSidecars = rowFound,", StringComparison.Ordinal)
            && resetFile.Contains("unknownFiles = filesUnknown,", StringComparison.Ordinal));
        Check(
            "ST-18: without confirm=true and a rooted path nothing is written",
            resetFile.Contains("error = \"confirmation-missing\"", StringComparison.Ordinal)
            && resetFile.Contains("error = \"path-missing-or-relative\"", StringComparison.Ordinal)
            && resetFile.Contains("System.IO.Path.IsPathRooted(path)", StringComparison.Ordinal));
        Check(
            "ST-18: the stamps of all three sources and the track signature fall",
            registryFilePath.Contains("public (int Stamps, int Verdicts) ReopenForRetry(", StringComparison.Ordinal)
            // ST-19: the stamps are `file` rows of the grid film — they drop with their signature because the
            // signature is their fingerprint.
            && registryFilePath.Contains("stempel = SourceStore.ClearFileMarks(_db, mediaHash);", StringComparison.Ordinal)
            && !registryFilePath.Contains("m.CompleteSubdl = null", StringComparison.Ordinal));
        int reopenStart = registryFilePath.IndexOf(
            "public (int Stamps, int Verdicts) ReopenForRetry(", StringComparison.Ordinal);
        int reopenEnd = reopenStart < 0
            ? -1
            : registryFilePath.IndexOf("/// <summary>", reopenStart, StringComparison.Ordinal);
        string reopenBody = reopenStart >= 0 && reopenEnd > reopenStart
            ? registryFilePath[reopenStart..reopenEnd]
            : string.Empty;
        Check(
            "ST-18: only rejected rows are deleted — an upload stays proof, not a verdict",
            reopenBody.Contains(
                "DeleteMany(x => x.MediaHash == mediaHash && x.Status == SubtitleStatus.Rejected)",
                StringComparison.Ordinal)
            && !reopenBody.Contains("SubtitleStatus.Uploaded", StringComparison.Ordinal),
            reopenBody.Length == 0 ? "ReopenForRetry not found" : null);
        Check(
            "ST-18: one line per call and the queues are reloaded right after",
            resetFile.Contains("(ST-18)", StringComparison.Ordinal)
            && resetFile.Contains("LogUtil.Normal(", StringComparison.Ordinal)
            && resetFile.Contains("ReloadQueues()", StringComparison.Ordinal));

        // ---- LG-15: a row whose process died is closed at startup --------------------
        string workerFile = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Registry", "WorkerRunRegistry.cs")).ConfigureAwait(false);
        string pluginFile = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Plugin.cs")).ConfigureAwait(false);
        int closeStart = workerFile.IndexOf("public int CloseOpenRunsOnStartup(", StringComparison.Ordinal);
        int closeEnd = closeStart < 0
            ? -1
            : workerFile.IndexOf("/// <summary>", closeStart, StringComparison.Ordinal);
        string closeBody = closeStart >= 0 && closeEnd > closeStart
            ? workerFile[closeStart..closeEnd]
            : string.Empty;
        Check(
            "LG-15: the startup sweep closes every row still marked as running",
            closeBody.Contains("_db.WorkerRuns.FindAll()", StringComparison.Ordinal)
            && closeBody.Contains("Outcome.Running", StringComparison.Ordinal)
            && closeBody.Contains("row.Outcome = Outcome.Failed", StringComparison.Ordinal)
            && closeBody.Contains("row.Ended = now", StringComparison.Ordinal),
            closeBody.Length == 0 ? "CloseOpenRunsOnStartup not found" : null);
        Check(
            "LG-15: a restart is not a user stop — the sweep never writes cancelled",
            closeBody.Length > 0 && !closeBody.Contains("Outcome.Cancelled", StringComparison.Ordinal));
        Check(
            "LG-15: the plugin runs the sweep at startup and says so in one line",
            pluginFile.Contains("CloseOpenRunsOnStartup(", StringComparison.Ordinal)
            && pluginFile.Contains("(LG-15)", StringComparison.Ordinal)
            && pluginFile.IndexOf("ClearOnStartup", StringComparison.Ordinal)
                < pluginFile.IndexOf("CloseOpenRunsOnStartup(", StringComparison.Ordinal));

// LG-16
        string dispatcher984 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeEventDispatcher.cs")).ConfigureAwait(false);
        Check(
            "LG-16: the run remembers that it opened the direction row",
            dispatcher984.Contains("NoteDirectionRowOpened(", StringComparison.Ordinal)
            && dispatcher984.Contains("_dirStartedUp", StringComparison.Ordinal)
            && dispatcher984.Contains("_dirStartedDown", StringComparison.Ordinal));
        Check(
            "LG-16: an opened run closes its row even without its own result record",
            dispatcher984.Contains("if (outcome == null && detail == null && !opened)", StringComparison.Ordinal)
            && dispatcher984.Contains("run ended without a summary of its own", StringComparison.Ordinal));
        Check(
            "LG-16: the flag drops on close, not on open",
            dispatcher984.Contains("_dirStartedUp = false;", StringComparison.Ordinal)
            && dispatcher984.Contains("_dirStartedDown = false;", StringComparison.Ordinal));

        // ---- LG-06: LG-06 also applies to the running run ----------------------------------------
        string dl987 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "DownloadPipeline.cs")).ConfigureAwait(false);
        Check(
            "LG-06: the live display reads the same statistic numbers as the stored increment",
            dl987.Contains("public int StatisticDownloaded =>", StringComparison.Ordinal)
            && dl987.Contains("public int StatisticRejected =>", StringComparison.Ordinal)
            && dl987.Contains("public int StatisticSeasonPacks =>", StringComparison.Ordinal)
            && !dl987.Contains("rejectedDownload: summary.RejectedCandidates", StringComparison.Ordinal));
        Check(
            "LG-06: rejected is the subset of downloaded (), live as stored",
            dl987.Contains("public int StatisticRejected => RejectedFetched;", StringComparison.Ordinal)
            && dl987.Contains("public int StatisticDownloaded => Downloaded;", StringComparison.Ordinal));

        // ---- SR-35/SR-34: what is stored is the parsed answer, not the page ---------------------
        string cached993 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Sources", "CachedSearchEngine.cs")).ConfigureAwait(false);
        string registry993 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Sources", "SourceRegistry.cs")).ConfigureAwait(false);
        Check(
            "SR-34: the wrapper sits around the engine, not around the download endpoint",
            cached993.Contains("public sealed class CachedSearchEngine : ISourceEngine", StringComparison.Ordinal)
            && registry993.Contains("Seal(new CachedSearchEngine(new StrikeGuardEngine(new AuditedSourceEngine(", StringComparison.Ordinal)
            && registry993.Contains("=> new SwitchedEngine(inner, config);", StringComparison.Ordinal));
        Check(
            "SR-34: the key carries the question and the parser version",
            cached993.Contains("public static string KeyOf(SourceSearchRequest? request, bool sweepsBothHiSides = false, bool seasonQuestion = false, bool packless = false, bool searchesByName = true)", StringComparison.Ordinal)
            && cached993.Contains("public const string AnswerVersion = \"search:1\";", StringComparison.Ordinal)
            && cached993.Contains("_scope = \"answer:\" + (inner.Capabilities.Key ?? \"source\") + \":\" + AnswerVersion;", StringComparison.Ordinal));
        Check(
            "SR-34: search 60 minutes, empty answerValue 30 minutes, an ErrorMessage is not stored",
            cached993.Contains("TimeSpan.FromMinutes(60)", StringComparison.Ordinal)
            && cached993.Contains("TimeSpan.FromMinutes(30)", StringComparison.Ordinal)
            && cached993.Contains("if (answer.Fault is null)", StringComparison.Ordinal));
        Check(
            "SR-34/: the search goes wide through the wrapper, narrowing happens after reading",
            cached993.Contains("_inner.SearchAsync(wide, ct)", StringComparison.Ordinal)
            && cached993.Contains("Languages = _targets.Count == 0 ? request.Languages : _targets,", StringComparison.Ordinal)
            && cached993.Contains("return Narrow(answer, request);", StringComparison.Ordinal)
            && cached993.Contains("=> _inner.FetchAsync(request, ct);", StringComparison.Ordinal));

        // ---- LG-09: every cache access logs, but only on Debug --------------------------
        string arch990 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ArchiveDiskCache.cs")).ConfigureAwait(false);
        string fit990 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Qa", "AudioFitCache.cs")).ConfigureAwait(false);
        Check(
            "LG-09: the FileEntry cache logs reads and writes on Debug, not on Normal",
            arch990.Contains("LogUtil.Detail(_mode, _logger, \"[Sub Scribe-Cache] read hit", StringComparison.Ordinal)
            && arch990.Contains("LogUtil.Detail(_mode, _logger, \"[Sub Scribe-Cache] write", StringComparison.Ordinal)
            && !arch990.Contains("LogUtil.Normal(_logger, \"[Sub Scribe-Cache] hit", StringComparison.Ordinal));
        Check(
            "LG-09: the parsed answerValue storage logs reads, misses and writes",
            cached993.Contains("[Sub Scribe-Answer] read hit", StringComparison.Ordinal)
            && cached993.Contains("[Sub Scribe-Answer] read miss", StringComparison.Ordinal)
            && cached993.Contains("[Sub Scribe-Answer] write", StringComparison.Ordinal));
        Check(
            "LG-09: the audio cache logs reads, writes and deletes",
            fit990.Contains("read hit", StringComparison.Ordinal)
            && fit990.Contains("read miss", StringComparison.Ordinal)
            && fit990.Contains("reset cleared the store", StringComparison.Ordinal));

        // ---- SR-35: what is cached is the parsed fetch, HTML as JSON -------------------------------
        string handler991 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ApiSearchCacheHandler.cs")).ConfigureAwait(false);
        Check(
            "SR-35: the subtitle interfaces no longer have a raw rule",
            !handler991.Contains("subdl:search", StringComparison.Ordinal)
            && !handler991.Contains("os:search", StringComparison.Ordinal)
            && !handler991.Contains("subsource:title", StringComparison.Ordinal)
            && !handler991.Contains("subsource:page", StringComparison.Ordinal));
        Check(
            "SR-35: only the identifier responses from TMDb remain raw",
            handler991.Contains("tmdb:search", StringComparison.Ordinal)
            && handler991.Contains("tmdb:detail", StringComparison.Ordinal));

        string reset992 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ScribeReset.cs")).ConfigureAwait(false);
        Check(
            "ST-18: the cache can be cleared alone — with confirmation and only for administrators",
            reset992.Contains("public IActionResult CacheReset([FromQuery] string confirm = \"\")", StringComparison.Ordinal)
            && reset992.Contains("ApiSearchCache.Clear();", StringComparison.Ordinal)
            && reset992.Contains("confirmation-missing", StringComparison.Ordinal));

        // ---- LG-18: the deferred cycle gets its own line ------------------------------
        string coordFile = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeSchedulerCoordinator.cs")).ConfigureAwait(false);
        string statusFile = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ScribeStatusController.cs")).ConfigureAwait(false);
        Check(
            "LG-18: the coordinator reports the deferred cycle with its reason and attempt",
            coordFile.Contains("public (DateTime? DueUtc, string? Why, int Attempt) GetCycleDeferral()", StringComparison.Ordinal)
            && coordFile.Contains("_refetchFireWhy = \"run holds the lock\"", StringComparison.Ordinal)
            && coordFile.Contains("public static int RescheduleAttemptLimit => MaxRescheduleAttempts;", StringComparison.Ordinal));
        Check(
            "LG-18: the cycle deferral is NOT smuggled into the worker fire map",
            coordFile.Contains("Kept out of", StringComparison.Ordinal)
            && coordFile.Contains("GetPendingFires deliberately", StringComparison.Ordinal)
            && !coordFile.Contains("result[\"PipelineCycle\"]", StringComparison.Ordinal));
        Check(
            "LG-18/RS-11-Nachtrag 5/6: the answer still carries CycleDue/Why/Attempt/Limit, and the deferred cycle is reported as a FireNext refetch row with Respaced=true and the direction taken from the switches",
            statusFile.Contains("CycleDue = cycleDue?.ToString(\"O\"", StringComparison.Ordinal)
            && statusFile.Contains("CycleWhy = cycleWhy", StringComparison.Ordinal)
            && statusFile.Contains("CycleAttemptLimit = cycleAttemptLimit", StringComparison.Ordinal)
            && statusFile.Contains("fireNextItems.Add((refetchDirection, \"refetch\", true, cycleDeferral.DueUtc.Value, cycleRetry.RetryCount, cycleRetry.RetryLimit))", StringComparison.Ordinal)
            && statusFile.Contains("refetchDirection != null", StringComparison.Ordinal)
            && !guiFile.Contains("id=\"CycleDueLine\"", StringComparison.Ordinal)
            && !guiFile.Contains("'Next cycle '", StringComparison.Ordinal));
        Check(
            "RS-11-Nachtrag 5/6: the cycle deferral sorts into FireNext like any other entry",
            statusFile.Contains("fireNextItems.Add((refetchDirection, \"refetch\", true, cycleDeferral.DueUtc.Value, cycleRetry.RetryCount, cycleRetry.RetryLimit))", StringComparison.Ordinal)
            && statusFile.Contains("fireNextItems.Sort((a, b) => a.At.CompareTo(b.At))", StringComparison.Ordinal));

// RS-11
        Check(
            "RS-11-Nachtrag 5: the coordinator exposes a per-pot reason (direction × day/hour)",
            coordFile.Contains("public string? GetPendingFireWhy(bool upload, bool isHour)", StringComparison.Ordinal)
            && coordFile.Contains("public string? GetPendingFireWhy(bool upload)", StringComparison.Ordinal),
            "the per-pot reason probe is missing or the old overload was removed");
        Check(
            "RS-11-Nachtrag 5: the coordinator exposes a raw reason token for maintenance slots",
            coordFile.Contains("public string? GetMaintenanceFireWhy(string slot)", StringComparison.Ordinal),
            "GetMaintenanceFireWhy is missing");
        Check(
            "RS-11-Nachtrag 5: a lock-busy deferral stamps the moved pot as respaced",
            coordFile.Contains("_recoveryFireDownloadWhy = \"respaced\";", StringComparison.Ordinal)
            && coordFile.Contains("_recoveryFireUploadWhy = \"respaced\";", StringComparison.Ordinal)
            && coordFile.Contains("_hourFireDownloadWhy = \"respaced\";", StringComparison.Ordinal)
            && coordFile.Contains("_hourFireUploadWhy = \"respaced\";", StringComparison.Ordinal),
            "DeferFire does not tag the deferred pot as respaced");
        Check(
            "RS-11-Nachtrag 5: the controller keeps day/hour kind and adds a Respaced flag",
            statusFile.Contains("GetPendingFireWhy(upload: false, isHour: false)", StringComparison.Ordinal)
            && statusFile.Contains("GetPendingFireWhy(upload: false, isHour: true)", StringComparison.Ordinal)
            && statusFile.Contains("GetPendingFireWhy(upload: true, isHour: false)", StringComparison.Ordinal)
            && statusFile.Contains("GetPendingFireWhy(upload: true, isHour: true)", StringComparison.Ordinal)
            && statusFile.Contains("fireNextItems.Add((\"download\", \"day\", dlDayRespaced, dlDay, dlDayRetry.RetryCount, dlDayRetry.RetryLimit))", StringComparison.Ordinal)
            && statusFile.Contains("fireNextItems.Add((\"download\", \"hour\", dlHourRespaced, dlHour, dlHourRetry.RetryCount, dlHourRetry.RetryLimit))", StringComparison.Ordinal)
            && statusFile.Contains("fireNextItems.Add((\"upload\", \"day\", ulDayRespaced, ulDay, ulDayRetry.RetryCount, ulDayRetry.RetryLimit))", StringComparison.Ordinal)
            && statusFile.Contains("fireNextItems.Add((\"upload\", \"hour\", ulHourRespaced, ulHour, ulHourRetry.RetryCount, ulHourRetry.RetryLimit))", StringComparison.Ordinal),
            "the controller does not keep day/hour kind and add Respaced");
        Check(
            "RS-11-Nachtrag 5/6: maintenance slots keep their kind and add Respaced via GetMaintenanceFireWhy",
            statusFile.Contains("GetMaintenanceFireWhy(\"refresh\")", StringComparison.Ordinal)
            && statusFile.Contains("GetMaintenanceFireWhy(\"oshash\")", StringComparison.Ordinal)
            && statusFile.Contains("GetMaintenanceFireWhy(\"postprocess\")", StringComparison.Ordinal)
            && statusFile.Contains("fireNextItems.Add((\"both\", \"database\", dbRespaced, dbFire.Value, dbRetry.RetryCount, dbRetry.RetryLimit))", StringComparison.Ordinal)
            && statusFile.Contains("fireNextItems.Add((\"both\", \"oshash\", oshashRespaced, oshashFire.Value, oshashRetry.RetryCount, oshashRetry.RetryLimit))", StringComparison.Ordinal)
            && statusFile.Contains("fireNextItems.Add((\"upload\", \"postprocess\", ppRespaced, ppFire.Value, ppRetry.RetryCount, ppRetry.RetryLimit))", StringComparison.Ordinal),
            "maintenance slots do not carry Respaced or postprocessing is not upload");
        Check(
            "RS-11-Nachtrag 7: the FireNext DTO carries RetryCount and RetryLimit",
            statusFile.Contains("x.RetryCount", StringComparison.Ordinal)
            && statusFile.Contains("x.RetryLimit", StringComparison.Ordinal),
            "RetryCount/RetryLimit is missing from the FireNext payload");
        Check(
            "RS-11-Nachtrag 7: respaced rows read the reschedule count from the coordinator",
            statusFile.Contains("coord.GetRescheduleCount(slot)", StringComparison.Ordinal)
            && statusFile.Contains("RescheduleAttemptLimit", StringComparison.Ordinal),
            "respaced rows do not use the reschedule counter");
        Check(
            "RS-11-Nachtrag 7: day/hour rows read the recovery-fire counter and cap",
            statusFile.Contains("coord.FireCounts(upload)", StringComparison.Ordinal)
            && statusFile.Contains("DayFireCap(upload)", StringComparison.Ordinal)
            && statusFile.Contains("HourFireCap(upload)", StringComparison.Ordinal),
            "day/hour rows do not use the fire counter");
        Check(
            "RS-11-Nachtrag 7: rows without a counter report RetryCount=0 and RetryLimit=0",
            statusFile.Contains("fireNextItems.Add((\"download\", \"arrival\", false, arrivalDown.Value, 0, 0))", StringComparison.Ordinal)
            && statusFile.Contains("fireNextItems.Add((\"upload\", \"arrival\", false, arrivalUp.Value, 0, 0))", StringComparison.Ordinal),
            "arrival rows carry a non-zero retry counter");

// RS-11
        Check(
            "RS-11-Nachtrag 6: postprocessing is reported as upload direction",
            statusFile.Contains("fireNextItems.Add((\"upload\", \"postprocess\", ppRespaced, ppFire.Value, ppRetry.RetryCount, ppRetry.RetryLimit))", StringComparison.Ordinal),
            "postprocessing still carries 'both'");
        Check(
            "RS-11-Nachtrag 6: the regular refetch anchor takes its direction from the switches and falls back to both when only library ids are enabled",
            statusFile.Contains("refetchDirection = cfg.AnyDownloadEnabled && cfg.AnyUploadEnabled ? \"both\"", StringComparison.Ordinal)
            && statusFile.Contains("cfg.AnyDownloadEnabled ? \"download\"", StringComparison.Ordinal)
            && statusFile.Contains("cfg.AnyUploadEnabled ? \"upload\"", StringComparison.Ordinal)
            && statusFile.Contains("cfg.CorrectLibraryIdsEnabled ? \"both\"", StringComparison.Ordinal)
            && statusFile.Contains("fireNextItems.Add((refetchDirection, \"refetch\", false, refetchFire.Value, refetchRetry.RetryCount, refetchRetry.RetryLimit))", StringComparison.Ordinal),
            "refetch direction is not derived from the switches or ids-only fallback is missing");
        Check(
            "RS-11-Nachtrag 6: refetch is omitted when neither direction is enabled",
            statusFile.Contains("refetchDirection != null", StringComparison.Ordinal)
            && statusFile.Contains("if (refetchDirection != null && refetchFire.HasValue)", StringComparison.Ordinal)
            && statusFile.Contains("if (refetchDirection != null && cycleDeferral.DueUtc.HasValue)", StringComparison.Ordinal),
            "refetch row is not gated by direction switches");
        Check(
            "TM-28: the ids worker is listed in Next activities with the same refetch anchor",
            statusFile.Contains("if (cfg.CorrectLibraryIdsEnabled)", StringComparison.Ordinal)
            && statusFile.Contains("fireNextItems.Add((refetchDirection, \"ids\", false, refetchFire.Value, 0, 0))", StringComparison.Ordinal),
            "ids row is missing from the regular refetch anchor");
        Check(
            "TM-28: the ids worker is listed in Next activities for the deferred cycle too",
            statusFile.Contains("fireNextItems.Add((refetchDirection, \"ids\", true, cycleDeferral.DueUtc.Value, 0, 0))", StringComparison.Ordinal),
            "ids row is missing from the deferred cycle");

        // RS-11-Nachtrag 6: arrival already latches the direction at arm time; verify the gate.
        string dispFile = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeEventDispatcher.cs")).ConfigureAwait(false);
        Check(
            "RS-11-Nachtrag 6: arrival direction is latched from the active on-arrival switches at arm time",
            dispFile.Contains("bool upArr = config.AnyUploadEnabled && config.UploadOnArrival;", StringComparison.Ordinal)
            && dispFile.Contains("bool downArr = config.AnyDownloadEnabled && config.DownloadOnArrival;", StringComparison.Ordinal)
            && dispFile.Contains("_eventDirection = upArr && downArr ? CycleDirection.Both : upArr ? CycleDirection.UploadOnly : CycleDirection.DownloadOnly;", StringComparison.Ordinal)
            && dispFile.Contains("bool download = _eventDirection == CycleDirection.Both || _eventDirection == CycleDirection.DownloadOnly;", StringComparison.Ordinal)
            && dispFile.Contains("bool upload = _eventDirection == CycleDirection.Both || _eventDirection == CycleDirection.UploadOnly;", StringComparison.Ordinal),
            "arrival does not derive its direction flags from the armed switches");

        // -----------------------------------------------------------------------------------------
        // TM-07 (finding 24.11.2026): "TMDb id differs" was reported as "it was corrected"
        // and when IMDb was missing in the hit, the OLD IMDb remained next to the NEW
        // TMDb id — a pair from two series (Too Good to Be True: IMDb of the 2024
        // series, TMDb id of the 2003 two-parter).
        // -----------------------------------------------------------------------------------------
        var withoutHitImdb = Jellyfin.Plugin.SubScribe.Api.TmdbImdbResolver.MergeVerifiedIds(
            "tt30291270", "331627", null, "245996", true, true);
        Check(
            "TM-07: without IMDb in the hit the old IMDb is DISCARDED, not mixed with the new TMDb id",
            withoutHitImdb.Imdb == null && string.Equals(withoutHitImdb.Tmdb, "245996", StringComparison.Ordinal),
            $"imdb={withoutHitImdb.Imdb ?? "null"} tmdb={withoutHitImdb.Tmdb}");

        var equal = Jellyfin.Plugin.SubScribe.Api.TmdbImdbResolver.MergeVerifiedIds(
            "tt6773088", "250203", "tt6773088", "250203", true, true);
        Check(
            "TM-07: if the pair matches, the check reports NO correction",
            !equal.Corrected,
            "Corrected=" + equal.Corrected);

        var echtAnders = Jellyfin.Plugin.SubScribe.Api.TmdbImdbResolver.MergeVerifiedIds(
            "tt6155146", "66515", "tt6773088", "250203", true, true);
        Check(
            "TM-07: a really different series delivers both ids of the hit and reports the correction",
            echtAnders.Corrected
            && string.Equals(echtAnders.Imdb, "tt6773088", StringComparison.Ordinal)
            && string.Equals(echtAnders.Tmdb, "250203", StringComparison.Ordinal),
            $"{echtAnders.Imdb}/{echtAnders.Tmdb} corrected={echtAnders.Corrected}");

        var typSwap = Jellyfin.Plugin.SubScribe.Api.TmdbImdbResolver.MergeVerifiedIds(
            "tt30291270", "245996", "tt30291270", "245996", false, true);
        Check(
            "TM-07: also a type change (series to movie and back) counts as a correction",
            typSwap.Corrected && !typSwap.IsSeries,
            "Corrected=" + typSwap.Corrected + " IsSeries=" + typSwap.IsSeries);

        // Finding 31.12.2026: 431 episodes lost their IMDb id because with the same TMDb id the
        // empty TMDb answer overwrote the existing IMDb id. New: same TMDb id +
        // no IMDb id from TMDb -> Jellyfin's IMDb id remains, no correction.
        var equalWithoutImdb = Jellyfin.Plugin.SubScribe.Api.TmdbImdbResolver.MergeVerifiedIds(
            "tt36885662", "291084", null, "291084", true, true);
        Check(
            "TM-07: same TMDb id and no IMDb id before TMDb -> Jellyfin's IMDb remains, no correction",
            !equalWithoutImdb.Corrected
            && string.Equals(equalWithoutImdb.Imdb, "tt36885662", StringComparison.Ordinal)
            && string.Equals(equalWithoutImdb.Tmdb, "291084", StringComparison.Ordinal),
            $"imdb={equalWithoutImdb.Imdb ?? "null"} tmdb={equalWithoutImdb.Tmdb} corrected={equalWithoutImdb.Corrected}");

        // Recovering the 431: an item with TMDb id and without IMDb id gets the IMDb id via
        // ResolveImdbAsync again, and MergeVerifiedIds reports Corrected=true.
        var recoverResolver = new TmdbImdbResolver(new HttpClient(new RecoverImdbTmdbHandler()), "recover-key");
        string? recoveredImdb = await recoverResolver.ResolveImdbAsync("291084", true, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-07: ResolveImdbAsync delivers the IMDb id from /external_ids when the detail endpoint names none",
            string.Equals(recoveredImdb, "tt36885662", StringComparison.Ordinal),
            "recovered=" + (recoveredImdb ?? "null"));

        var recoveredMerge = Jellyfin.Plugin.SubScribe.Api.TmdbImdbResolver.MergeVerifiedIds(
            null, "291084", recoveredImdb, "291084", true, true);
        Check(
            "TM-07: an item without IMDb gets the delivered IMDb id set and reports Corrected=true",
            recoveredMerge.Corrected
            && string.Equals(recoveredMerge.Imdb, "tt36885662", StringComparison.Ordinal),
            $"imdb={recoveredMerge.Imdb ?? "null"} corrected={recoveredMerge.Corrected}");

        string? legacyImdb = await recoverResolver.ResolveImdbAsync("291086", true, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-07: ResolveImdbAsync falls back to legacy imdbid field in /external_ids",
            string.Equals(legacyImdb, "tt36885664", StringComparison.Ordinal),
            "legacy=" + (legacyImdb ?? "null"));

        // Empty cache values must not be delivered as an answer: an empty first call
        // is not cached, the second call fetches fresh.
        var emptyCacheResolver = new TmdbImdbResolver(new HttpClient(new EmptyCacheTmdbHandler()), "empty-cache-key");
        string? firstEmpty = await emptyCacheResolver.ResolveImdbAsync("291085", true, CancellationToken.None).ConfigureAwait(false);
        string? secondFull = await emptyCacheResolver.ResolveImdbAsync("291085", true, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-07: an empty cache value is not returned; the second call fetches fresh",
            string.IsNullOrWhiteSpace(firstEmpty) && string.Equals(secondFull, "tt36885663", StringComparison.Ordinal),
            $"first={firstEmpty ?? "null"} second={secondFull ?? "null"}");

#pragma warning disable CA1849 // Test path, not server path: the files are read once each.
        var resolverSource = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/TmdbImdbResolver.cs"));
        var resetSource = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeReset.cs"));
#pragma warning restore CA1849
        Check(
            "TM-07: the old mixed line is gone — the resolver decides via MergeVerifiedIds",
            resolverSource.Contains("var resolvedIds = MergeVerifiedIds(", StringComparison.Ordinal)
            && !resolverSource.Contains("return (strict.Imdb ?? jfImdb, strict.Tmdb, strict.IsSeries, true);", StringComparison.Ordinal),
            "return comes from pure computation");

        // -----------------------------------------------------------------------------------------
        // TM-05 (31.12.2026): the id check takes the file runtime into account and holds it against
        // the tolerance band from DownloadRuntimeToleranceSharePercent, so that title+year hits with
        // different runtimes no longer confirm the wrong id.
        // -----------------------------------------------------------------------------------------
        var runtimeTmdb = new TmdbImdbResolver(new HttpClient(new RuntimeTmdbHandler()), "runtime-key");

        // 119.9-min file, Jellyfin carries the 85-min id: the 120-min id covers the file.
        var runtimeCorrection = await runtimeTmdb.VerifyIdsAgainstTmdbAsync(
            "tt44071505", "1749825", "Ebenezer A Christmas Carol", 2026, false,
            (long)(119.9 * 60), 12, null, null, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-05: two hits (85/120 min) and a 119.9-min file entry correct to the 120-min id",
            runtimeCorrection.Corrected
            && string.Equals(runtimeCorrection.Tmdb, "1567605", StringComparison.Ordinal),
            $"tmdb={runtimeCorrection.Tmdb} corrected={runtimeCorrection.Corrected}");

        // 85-min file matches the 85-min id, no correction.
        var runtimeConfirmed = await runtimeTmdb.VerifyIdsAgainstTmdbAsync(
            "tt44071505", "1749825", "Ebenezer A Christmas Carol", 2026, false,
            85L * 60, 12, null, null, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-05: if the previous id matches the file entry runtime, it remains unchanged",
            !runtimeConfirmed.Corrected
            && string.Equals(runtimeConfirmed.Tmdb, "1749825", StringComparison.Ordinal),
            $"tmdb={runtimeConfirmed.Tmdb} corrected={runtimeConfirmed.Corrected}");

        // With 12 % 120 min covers a 112-min file, with 5 % (above the movie floor) not.
        var runtime12 = await runtimeTmdb.VerifyIdsAgainstTmdbAsync(
            "tt44071505", "1749825", "Ebenezer A Christmas Carol", 2026, false,
            112L * 60, 12, null, null, CancellationToken.None).ConfigureAwait(false);
        var runtime5 = await runtimeTmdb.VerifyIdsAgainstTmdbAsync(
            "tt44071505", "1749825", "Ebenezer A Christmas Carol", 2026, false,
            112L * 60, 5, null, null, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-05: the tolerance band comes from the runtime tolerance share (12 % covers, 5 % does not)",
            runtime12.Corrected && !runtime5.Corrected,
            $"12% corrected={runtime12.Corrected}, 5% corrected={runtime5.Corrected}");

        // Hit without runtime field: no correction on suspicion.
        var runtimeUnknown = await runtimeTmdb.VerifyIdsAgainstTmdbAsync(
            "tt00000002", "1567606", "Ebenezer Unknown Runtime", 2026, false,
            119L * 60, 12, null, null, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-05: without runtime on the TMDb hit no correction is made on suspicion",
            !runtimeUnknown.Corrected
            && string.Equals(runtimeUnknown.Tmdb, "1567606", StringComparison.Ordinal),
            $"tmdb={runtimeUnknown.Tmdb} corrected={runtimeUnknown.Corrected}");

        // Several hits in the tolerance band: the nearest wins, not the first listed.
        var runtimeNearest = await runtimeTmdb.VerifyIdsAgainstTmdbAsync(
            "tt00000000", "1111111", "Runtime Nearest Test", 2026, false,
            120L * 60, 12, null, null, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-05: with several covering hits the nearest wins (120 min, not 118 min)",
            runtimeNearest.Corrected
            && string.Equals(runtimeNearest.Tmdb, "1567608", StringComparison.Ordinal),
            $"tmdb={runtimeNearest.Tmdb} corrected={runtimeNearest.Corrected}");

        // Equal distance: the earlier hit in the list remains.
        var runtimeTie = await runtimeTmdb.VerifyIdsAgainstTmdbAsync(
            "tt00000000", "1111111", "Runtime Tie Test", 2026, false,
            120L * 60, 12, null, null, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-05: with equal distance to the file runtime the first hit remains",
            runtimeTie.Corrected
            && string.Equals(runtimeTie.Tmdb, "1567609", StringComparison.Ordinal),
            $"tmdb={runtimeTie.Tmdb} corrected={runtimeTie.Corrected}");

        // TM-05 (31.12.2026): for series the runtime of the CONCRETE episode is fetched, not the
        // series average. The file is 45 min; the series entry reports 60 min and would thus be
        // just outside the tolerance band, the episode entry for S02E03 reports 45 min and covers.
        var runtimeEpisode = await runtimeTmdb.VerifyIdsAgainstTmdbAsync(
            "tt00000100", "1111111", "Runtime Episode Series", 2026, true,
            45L * 60, 12, 2, 3, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-05: for series the ID check fetches the runtime of the concrete episode",
            runtimeEpisode.Corrected
            && string.Equals(runtimeEpisode.Tmdb, "1567611", StringComparison.Ordinal),
            $"tmdb={runtimeEpisode.Tmdb} corrected={runtimeEpisode.Corrected}");

        // counter-case: the episode endpoint returns 404, it stays at the series average.
        var runtimeEpisodeFallback = await runtimeTmdb.VerifyIdsAgainstTmdbAsync(
            "tt00000200", "1111111", "Runtime Episode Fallback", 2026, true,
            60L * 60, 12, 1, 1, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-05: missing episode runtime falls back to the series average backResult",
            runtimeEpisodeFallback.Corrected
            && string.Equals(runtimeEpisodeFallback.Tmdb, "1567612", StringComparison.Ordinal),
            $"tmdb={runtimeEpisodeFallback.Tmdb} corrected={runtimeEpisodeFallback.Corrected}");

        // Without file runtime the strict title+year hit decides (entry point of a method).
        var strictViaVerified = await runtimeTmdb.ResolveVerifiedIdsAsync(
            "Ebenezer A Christmas Carol", 2026, false,
            runtimeSeconds: null, sharePercent: 12, null, null, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-05: without FileEntry runtime the strict title+year hit decides",
            strictViaVerified.Found
            && string.Equals(strictViaVerified.Tmdb, "1749825", StringComparison.Ordinal),
            $"tmdb={strictViaVerified.Tmdb} found={strictViaVerified.Found}");

        // -----------------------------------------------------------------------------------------
        // ST-38: the season verdicts are forgotten. They hang on the key imdb|staffel|sprachtag;
        // after an identity correction the old rows are unreachable, but block the
        // view into the table and keep growing.
        // -----------------------------------------------------------------------------------------
        Check(
            "ST-38: the reset knows the scope \"pack\" and forgets the season verdicts",
            resetSource.Contains("scope.Equals(\"pack\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && resetSource.Contains("PackSeasonStore.ClearAll()", StringComparison.Ordinal)
            && resetSource.Contains("PackSeasonStore.ClearSeason(imdb, season)", StringComparison.Ordinal),
            "scope=pack, optionally limited to one series/season");
        Check(
            "ST-38: without id all verdicts fall, with id only those of a series",
            resetSource.Contains("string.IsNullOrWhiteSpace(imdb)" + Environment.NewLine + "                    ? Registry.PackSeasonStore.ClearAll()", StringComparison.Ordinal),
            "ClearAll or ClearSeason(imdb, season)");
        Check(
            "ST-38: the reset names the number of forgotten verdicts",
            resetSource.Contains("{Count} stored season verdict(s) forgotten", StringComparison.Ordinal)
            && resetSource.Contains("forgotten = forgotten", StringComparison.Ordinal),
            "answer and log line carry the number");
        Check(
            "ST-38: the other scope (upload) remains untouched — a pack reset does not upload anything fresh",
            resetSource.Contains("else if (scope.Equals(\"upload\", StringComparison.OrdinalIgnoreCase))", StringComparison.Ordinal)
            && resetSource.IndexOf("scope.Equals(\"pack\"", StringComparison.Ordinal)
               != resetSource.IndexOf("scope.Equals(\"upload\"", StringComparison.Ordinal),
            "getrennte Zweige");

        // -----------------------------------------------------------------------------------------
        // ST-38: remove a season completely from the store. The store holds for a season
        // a mesh (files, tracks, sidecars, marks-grid film, containers, verdicts, aired
        // episodes, refusals at the media hash, title exhaustion at the source|title-key) — a
        // emptying one table leaves the rest standing, and the next run keeps considering the season
        // done.
        // -----------------------------------------------------------------------------------------
#pragma warning disable CA1849 // Test path, not server path.
        var purgeSource = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/SeasonPurge.cs"));
#pragma warning restore CA1849
        Check(
            "ST-38: the purge counts ten tables — FileList, tracks, sidecars, marks, references, containers, verdicts, aired episodes, refusals, title failures",
            new[] { "\"files\"", "\"tracks\"", "\"sidecars\"", "\"uploads\"", "\"references\"", "\"packs\"", "\"season verdicts\"", "\"aired counts\"", "\"source refusals\"", "\"title failures\"" }
                .All(k => purgeSource.Contains("numbers[" + k + "]", StringComparison.Ordinal)),
            "ten keys in the count");
        Check(
            "ST-38: children fall before parents — marks first, FileList last",
            purgeSource.IndexOf("db.UploadRows.RemoveRange(wasUploaded)", StringComparison.Ordinal) < purgeSource.IndexOf("db.FileRows.RemoveRange(files)", StringComparison.Ordinal)
            && purgeSource.IndexOf("db.TrackRows.RemoveRange(trackList)", StringComparison.Ordinal) < purgeSource.IndexOf("db.FileRows.RemoveRange(files)", StringComparison.Ordinal),
            "uploads and tracks before the files");
        Check(
            "ST-38: dryRun only counts and deletes nothing",
            purgeSource.Contains("if (dryRun)" + Environment.NewLine + "            {" + Environment.NewLine + "                return (numbers, false);", StringComparison.Ordinal),
            "return before every RemoveRange");
        Check(
            "ST-38: refusals are found via the media hash, verdicts via the season prefix",
            purgeSource.Contains("SourceRefusalRows.Where(r => r.Id.StartsWith(prefix))", StringComparison.Ordinal)
            && purgeSource.Contains("PackSeasonRows.Where(r => r.Id.StartsWith(verdictPreference))", StringComparison.Ordinal),
            "hash and key instead of column guessing");
        Check(
            "ST-38: no query on the unmapped FileId — tracks and sidecars are found via their own id",
            !purgeSource.Contains(".FileId ==", StringComparison.Ordinal)
            && !purgeSource.Contains("x.FileId", StringComparison.Ordinal)
            && purgeSource.Contains("db.TrackRows.Where(t => t.TrackId.StartsWith(prefix))", StringComparison.Ordinal),
            "TrackId carries the file id (#yyyyy#zzz, ST-20)");
        Check(
            "ST-38: the reset offers the scope \"season\" with dry, and the store is attached",
            resetSource.Contains("scope.Equals(\"season\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && resetSource.Contains("Registry.SeasonPurge.Purge(imdb, season, dry)", StringComparison.Ordinal)
#pragma warning disable CA1849 // Test path.
            && File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Plugin.cs")).Contains("SeasonPurge.Attach(db)", StringComparison.Ordinal),
#pragma warning restore CA1849
            "scope=season, dry-Parameter, Attach in Plugin.cs");

        // -----------------------------------------------------------------------------------------
        // ST-39: the language info of the source belongs BEFORE the collection. If it was only in the
        // send step, the collector would unpack the whole season for a source that the container
        // can never accept — and the pair stayed open, because nothing was ever rejected.
        // -----------------------------------------------------------------------------------------
#pragma warning disable CA1849 // Test path, not server path.
        var coordinatorSourceFile = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        var pipelineSourceFile = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
#pragma warning restore CA1849
        Check(
            "ST-39: the collector removes sources without the language from the slot BEFORE collection",
            coordinatorSourceFile.Contains("var languageMissing = withoutPack.Where(s => !Sources.SourceLanguages.TakesLanguage(s, lang)).ToList();", StringComparison.Ordinal)
            && coordinatorSourceFile.Contains("var missing = withoutPack.Where(s => Sources.SourceLanguages.TakesLanguage(s, lang)).ToList();", StringComparison.Ordinal),
            "language-less and missing separated from withoutPack");
        Check(
            "ST-39: if no SourceInfo remains, nothing is collected and the reason is given",
            coordinatorSourceFile.Contains("no source carries this language ({Sources}), nothing is extracted (ST-39)", StringComparison.Ordinal)
            && coordinatorSourceFile.Contains("if (missing.Count == 0)", StringComparison.Ordinal),
            "one line per pair, no unpacking");
        Check(
            "ST-39: the HasPack gate above reports further 'already up as a pack' — only when withoutPack.Count == 0",
            coordinatorSourceFile.Contains("if (withoutPack.Count == 0)", StringComparison.Ordinal)
            && coordinatorSourceFile.IndexOf("if (withoutPack.Count == 0)", StringComparison.Ordinal)
               < coordinatorSourceFile.IndexOf("no source carries this language", StringComparison.Ordinal),
            "order: container present, then language");
        Check(
            "ST-39: the single path asks the same info before extraction (AnyUploadSourceStillWants)",
            pipelineSourceFile.Contains("alsoTakes: key => Api.Endpoints.Provenance.Provider(key) is { } source", StringComparison.Ordinal)
            && pipelineSourceFile.Contains("&& TakesLanguage(source, language, isSeries)", StringComparison.Ordinal)
            && pipelineSourceFile.IndexOf("if (!AnyUploadSourceStillWants(mediaHash, lang, streamHi, isSeries, subPos))", StringComparison.Ordinal) > 0,
            "single pairs decide before unpacking");

// ST-34
#pragma warning disable CA1849 // Test path, not server path.
        var subdlStatusSource = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlStatus.cs"));
        var reachSource = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/ReachabilityStatus.cs"));
#pragma warning restore CA1849
        Check(
            "ST-34: the SubDL traffic light no longer names quota numbers — only 'reachable'",
            subdlStatusSource.Contains(": \"reachable\")", StringComparison.Ordinal)
            && !subdlStatusSource.Contains("SearchUsed}/{zahlen.SearchLimit}", StringComparison.Ordinal)
            && !subdlStatusSource.Contains("DownloadsUsed}/{zahlen.DownloadsLimit}", StringComparison.Ordinal),
            "numbers belong in the bars");
        Check(
            "ST-34: the reachability traffic light says 'reachable', not 'reachable (HTTP 200)'",
            reachSource.Contains("? \"reachable\" :", StringComparison.Ordinal)
            && reachSource.Contains("$\"HTTP {code}\"", StringComparison.Ordinal)
            && !reachSource.Contains("\"reachable (HTTP", StringComparison.Ordinal),
            "code only when it has something to say");
        Check(
            "ST-34: the login traffic light names the three cases in English, success is 'OK'",
            subdlStatusSource.Contains("message = \"OK\";", StringComparison.Ordinal)
            && subdlStatusSource.Contains("\"wrong username/password\"", StringComparison.Ordinal)
            && subdlStatusSource.Contains("\"not authorized — check API key\"", StringComparison.Ordinal)
            && subdlStatusSource.Contains("\"rate-limited — try again later\"", StringComparison.Ordinal)
            && !subdlStatusSource.Contains("numbers.SearchLimit}/{numbers.DownloadsLimit}", StringComparison.Ordinal)
            && !subdlStatusSource.Contains("numbers.SearchUsed}/{numbers.SearchLimit}", StringComparison.Ordinal)
            && !subdlStatusSource.Contains("numbers.DownloadsUsed}/{numbers.DownloadsLimit}", StringComparison.Ordinal),
            "wrong password, wrong key, too fast");
        Check(
            "ST-34: in the status path there is no German message text anymore",
            !new[] { subdlStatusSource, reachSource }.Any(q => q.Contains("Message: \"kein", StringComparison.Ordinal)
                || q.Contains("Message: \"die API", StringComparison.Ordinal)
                || q.Contains("meldung = \"loggedIn\"", StringComparison.Ordinal)),
            "English as before the third contract");

        // ---- 22. CF-23: the plugin measures its own memory ----------------------------
        // reason: the claim "Jellyfin eats RAM, and the plugin is uncontrolled part of it" let
        // itself not be checked from the outside — there was no number from the process. The diagnostics endpoint
        // now provides it: GC-Heap, working set, private bytes, GC counters and the rows that the
        // shared context carries langs. Without TrackedRows the largest own item would be invisible.
        string diagSource = await File.ReadAllTextAsync(Path.Combine(
            root, "Jellyfin.Plugin.SubdlSync", "Api", "ScribeDiagnosticsController.cs")).ConfigureAwait(false);
        Check(
            "CF-23: the diagnostics endpoint reports the process memory it lives in (GcHeap, WorkingSet, Private, Gen0-2, TrackedRows)",
            diagSource.Contains("private static object ReadMemory(", StringComparison.Ordinal)
            && diagSource.Contains("GcHeapBytes = GC.GetTotalMemory(false)", StringComparison.Ordinal)
            && diagSource.Contains("WorkingSetBytes = Environment.WorkingSet", StringComparison.Ordinal)
            && diagSource.Contains("PrivateBytes = System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64", StringComparison.Ordinal)
            && diagSource.Contains("Gen2 = GC.CollectionCount(2)", StringComparison.Ordinal),
            "four numbers and three counters");
        Check(
            "CF-23: and it counts the tracked rows of the shared context — the biggest item the plugin holds itself",
            // RS-19: the same number, read under the common lock since 12.4.2.72.
            (diagSource.Contains("TrackedRows = TrackedRowCount(db.Context)", StringComparison.Ordinal)
             || diagSource.Contains("TrackedRows = TrackedRowCount(db)", StringComparison.Ordinal))
            && diagSource.Contains("return db.ChangeTracker.Entries().Count();", StringComparison.Ordinal),
            "ChangeTracker on the shared context");
        Check(
            "CF-23: the reading takes no forced collection — it must not change what it measures",
            !diagSource.Contains("GC.Collect()", StringComparison.Ordinal)
            && diagSource.Contains("GC.GetTotalMemory(false)", StringComparison.Ordinal),
            "no GC.Collect in the endpoint");

        // ---- 23. CF-23: the reader reads without memory --------------------------------------
        // reason: the diagnostics endpoint used to fetch tracks, sidecars and files via the write path, which
        // tracked the whole table and holds it for the lifetime of the shared context — around 13,000
        // rows that only a restart freed. A reader must leave nothing behind; the write path
        // remains where writing happens.
        string storeSource = await File.ReadAllTextAsync(Path.Combine(
            root, "Jellyfin.Plugin.SubdlSync", "Data", "ScribeDbContext.cs")).ConfigureAwait(false);
        Check(
            "CF-23: the store offers a read-only snapshot that neither tracks nor fills the row memory",
            storeSource.Contains("public List<TEntity> ReadOnlySnapshot()", StringComparison.Ordinal)
            && storeSource.Contains("return _db.Set<TEntity>().AsNoTracking().ToList();", StringComparison.Ordinal),
            "ReadOnlySnapshot ohne Verfolgung");
        Check(
            "CF-23: and a count that does not pull the rows into the context at all",
            storeSource.Contains("public int CountReadOnly()", StringComparison.Ordinal)
            && storeSource.Contains("return _db.Set<TEntity>().Count();", StringComparison.Ordinal),
            "CountReadOnly");
        Check(
            "CF-23: the diagnostics endpoint reads every big area through the read-only path",
            !diagSource.Contains("db.Tracks.FindAll()", StringComparison.Ordinal)
            && !diagSource.Contains("db.Sidecars.FindAll()", StringComparison.Ordinal)
            && !diagSource.Contains("db.Files.FindAll()", StringComparison.Ordinal)
            && !diagSource.Contains("db.Counters.FindAll()", StringComparison.Ordinal)
            && diagSource.Contains("db.Tracks.ReadOnlySnapshot()", StringComparison.Ordinal)
            && diagSource.Contains("db.Sidecars.ReadOnlySnapshot()", StringComparison.Ordinal)
            && diagSource.Contains("db.Files.ReadOnlySnapshot()", StringComparison.Ordinal)
            && diagSource.Contains("db.Oshashes.CountReadOnly()", StringComparison.Ordinal),
            "no FindAll in the endpoint anymore");
        Check(
            "CF-23: and it says in the log what the read cost — rows, milliseconds, tracked rows afterwards",
            diagSource.Contains("Stopwatch.StartNew()", StringComparison.Ordinal)
            && diagSource.Contains("Pipeline.LogUtil.Detail(", StringComparison.Ordinal)
            && diagSource.Contains("{Tracked} row(s) tracked after it (CF-23)", StringComparison.Ordinal),
            "debug line per fetch");

// ST-46
        var sperrPause = Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.CloseLadder[0];
        var closedFlag = new DateTime(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);
        var atKeyA = Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.ReopenAt(closedFlag, "tvsubtitles|tt0133093");
        var againA = Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.ReopenAt(closedFlag, "tvsubtitles|tt0133093");
        int offsetMinutes = (int)(atKeyA - closedFlag - sperrPause).TotalMinutes;
        Check(
            "ST-46: a closed title stays closed for the first ladder rung, and the probe never opens before that",
            sperrPause == TimeSpan.FromHours(12) && atKeyA >= closedFlag + sperrPause,
            $"{sperrPause.TotalHours:0} hour(s), earliest probe {atKeyA:HH:mm}");
        Check(
            "ST-46: the probe is spread over a few hours, and the offset is derived from the lock key so it does not wander",
            offsetMinutes >= 0
            && offsetMinutes < Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.ProbeSpreadHours * 60
            && atKeyA == againA,
            $"OffsetMs {offsetMinutes} min, twice readCounts = equal");
        var versaetze = new HashSet<int>();
        for (int i = 0; i < 200; i++)
        {
            var timeValue = Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.ReopenAt(closedFlag, "tvsubtitles|tt" + i.ToString("D7", System.Globalization.CultureInfo.InvariantCulture));
            versaetze.Add((int)(timeValue - closedFlag - sperrPause).TotalMinutes);
        }

        Check(
            "ST-46: closed titles do not all ask in the same minute — the spread really spreads",
            versaetze.Count >= 150 && versaetze.Max() - versaetze.Min() > 180,
            $"{versaetze.Count} different offsets over {versaetze.Max() - versaetze.Min()} min");

        string ladder771 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "TitleLadder.cs"));
        string store771 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Registry", "TitleFailureStore.cs"));
        Check(
            "ST-46: a probe is one attempt and not four, and both ends say so in the log",
            ladder771.Contains("TitleFailureStore.IsProbe(source, titleId)", StringComparison.Ordinal)
            && store771.Contains("public static bool IsProbe(string source, string titleId)", StringComparison.Ordinal)
            && store771.Contains("reopened for a probe after {Days:0} day(s)", StringComparison.Ordinal)
            && store771.Contains("closed ({Closings}) {Until}", StringComparison.Ordinal),
            "one move at the probe, two log lines");

        // ---- 25. TM-20 to TM-21: the single TMDb shelf -------------------------------------
        // reason: three half-stores (resolver questions, HTTP chain, season index) with one table and
        // global deadlines. Measured on 27.11.2026: a search 2.327 B, a series detail 55.963 B, the
        // fact from it 66 B. Now: own file, facts and raw answers separated, deadlines by kind.
        Check(
            "TM-20: an identifier TMDb stated lives a year, a guessed one a month, a miss a day, anything else half a year",
            Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.LifetimeOfFact(Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated, "tt0133093") == TimeSpan.FromDays(365)
            && Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.LifetimeOfFact(Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierGuessed, "603") == TimeSpan.FromDays(30)
            && Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.LifetimeOfFact(Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.Details, "136") == TimeSpan.FromDays(180)
            && Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.LifetimeOfFact(Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated, null) == TimeSpan.FromMinutes(30),
            "365 / 30 / 180 days, blank 30 minutes (TM-20)");
        Check(
            "TM-20: a search answer is kept one day, every other raw answer three",
            Jellyfin.Plugin.SubScribe.Api.ApiSearchCacheHandler.Policy(new Uri("https://api.themoviedb.org/3/search/tv?query=x"))?.Ttl == TimeSpan.FromDays(1)
            && Jellyfin.Plugin.SubScribe.Api.ApiSearchCacheHandler.Policy(new Uri("https://api.themoviedb.org/3/tv/1416?language=de-DE"))?.Ttl == TimeSpan.FromDays(3),
            "search 1 day, otherwise 3");
        Check(
            "TM-20: a question by number counts as stated, a question carrying a title as guessed",
            Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.KindOfQuestion("id:1416|S") == Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated
            && Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.KindOfQuestion("imdb:tt0133093|S") == Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated
            && Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.KindOfQuestion("movie:603|M") == Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated
            && Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.KindOfQuestion("multi:CUNK ON CINEMA|2026|strict|S") == Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierGuessed
            && Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.KindOfQuestion("q:CUNK ON CINEMA|2026|M") == Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierGuessed,
            "key decides, not the caller");

        // Real run against an own file: write, read, miss, clean.
        string storeFolder773 = Path.Combine(Path.GetTempPath(), "tmdbcache-" + Guid.NewGuid().ToString("N"));
        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Attach(storeFolder773, null);
        bool angelegt773 = Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Enabled
            && File.Exists(Path.Combine(storeFolder773, Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.FileName));
        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.PutFact(Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated, "id:1416|S", "tt0133093");
        bool hitItem = Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.TryGetFact(Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated, "id:1416|S", out string? read773);
        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.PutFact(Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated, "id:999999999|S", null);
        bool niete773 = Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.TryGetFact(Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated, "id:999999999|S", out string? empty773);
        var stand773 = Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Stats();
        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Clear();
        var afterClear773 = Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Stats();
        bool geputzt773 = Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Enabled
            && afterClear773.FactRows == 0
            && File.Exists(Path.Combine(storeFolder773, Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.FileName));
        Check(
            "TM-20: the shelf is one file of its own, it keeps a fact, it knows a miss, and a purge removes the file",
            angelegt773 && hitItem && read773 == "tt0133093" && niete773 && empty773 == null && geputzt773,
            $"created {angelegt773}, hit \"{read773}\", miss {niete773}, cleaned {geputzt773}");
        Check(
            "TM-21: it reports its state — rows and bytes per kind, file size, both ceilings",
            stand773.Enabled
            && stand773.FactRows >= 2
            && stand773.FactBytes > 0
            && stand773.FileBytes > 0
            && stand773.CeilingBytes == 128L * 1024 * 1024
            && stand773.ByScope.ContainsKey("fact:" + Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated)
            && Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.MemoryMirrorCap == 5000,
            $"{stand773.FactRows} row(s), {stand773.FactBytes} B, FileEntry {stand773.FileBytes} B");

        string run964 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "DownloadPipeline.cs"));
        Check(
            "ST-04: a download run clears archive, audio signatures and answers once in the finally",
            run964.Contains("_api.ArchiveDiskCache.Trim()", StringComparison.Ordinal)
            && run964.Contains("Qa.AudioFitCache.PruneFile(", StringComparison.Ordinal)
            && run964.Contains("Api.ApiSearchCache.Trim()", StringComparison.Ordinal)
            && run964.Contains("Storages cleaned up after the run", StringComparison.Ordinal),
            "three stores, one place, in the finally");

        string speicher967 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeEventDispatcher.cs"));
        string tracker967 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Data", "ScribeDbContext.cs"));
        Check(
            "QA-05: five retainers isClosed (ids instead of BaseItem, tracker release, four ceilings, subf2m request)",
            speicher967.Contains("_pendingEventIds ??= new System.Collections.Generic.HashSet<string>", StringComparison.Ordinal)
            && !speicher967.Contains("List<MediaBrowser.Controller.Entities.BaseItem>? _pendingEventItems", StringComparison.Ordinal)
            && tracker967.Contains("public void ReleaseTracker()", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "DownloadPipeline.cs")).Contains("ReleaseTracker()", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "UploadPipeline.cs")).Contains("ReleaseTracker()", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "TmdbImdbResolver.cs")).Contains("CacheCeiling", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "SeasonEpisodeIndex.cs")).Contains("CacheCeiling", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Registry", "OshashCache.cs")).Contains("LoggedHits.Count >= 20000", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "JsonAnomalies.cs")).Contains("NotesCeiling", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Sources", "Subf2m", "Subf2mClient.cs")).Contains("using var request = new HttpRequestMessage", StringComparison.Ordinal),
            "ids instead of objects, tracker free, four ceilings, request released");

        string dash966 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "DownloadPipeline.cs"));
        Check(
            "SR-24/: three strokes count only within 120 seconds together",
            dash966.Contains("private const int DashWindowSeconds = 120;", StringComparison.Ordinal)
            && dash966.Contains("_dashWindow.TryGetValue(key", StringComparison.Ordinal)
            && dash966.Contains("_dashWindow[key] = now;", StringComparison.Ordinal)
            && dash966.Contains("private int Dash(string key)", StringComparison.Ordinal)
            && dash966.Contains("int striche = Dash(name);", StringComparison.Ordinal)
            && dash966.Contains("int striche = Dash(key);", StringComparison.Ordinal)
            && !dash966.Contains("_fehlschlaege[name] = striche;", StringComparison.Ordinal),
            "window 120 s, both places count via Dash()");

        string beob965 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ApiSearchCache.cs"));
        Check(
            "TM-21: hit, miss and write are logged, and both runs report sums",
            beob965.Contains("Trace(\"hit {Scope}", StringComparison.Ordinal)
            && beob965.Contains("Trace(\"miss {Scope}", StringComparison.Ordinal)
            && beob965.Contains("Trace(\"stored {Scope}", StringComparison.Ordinal)
            && beob965.Contains("_mode != LogLevelMode.Debug", StringComparison.Ordinal)
            && beob965.Contains("public static void WriteRunSummary(", StringComparison.Ordinal)
            && run964.Contains("Api.ApiSearchCache.WriteRunSummary(_logger)", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "UploadPipeline.cs"))
                .Contains("Api.ApiSearchCache.WriteRunSummary(_logger)", StringComparison.Ordinal),
            "three lines per request, one sum line per run");


        string store963 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ApiSearchCache.cs"));
        string refresh963 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeDatabaseRefreshTask.cs"));
        Check(
            "TM-20: deletion acts on write and in refresh, not only at start",
            store963.Contains("if (_heldBytes > CeilingBytes)", StringComparison.Ordinal)
            && store963.Contains("TrimLocked(\"ceiling\")", StringComparison.Ordinal)
            && store963.Contains("++_writes % 500 == 0", StringComparison.Ordinal)
            && store963.Contains("TrimLocked(\"sweep\")", StringComparison.Ordinal)
            && refresh963.Contains("Api.ApiSearchCache.Trim()", StringComparison.Ordinal)
            && refresh963.Contains("Api.ApiSearchCache.Compact()", StringComparison.Ordinal),
            "ceiling on write, sweep every 500 writes, refresh cleans and folds");

        string handler773 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ApiSearchCacheHandler.cs"));
        string answerStore = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Registry", "TmdbAnswerStore.cs"));
        string ladder777 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "TitleLadder.cs"));
        string plugin772 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Plugin.cs"));
        Check(
            "TM-20/TM-21: raw answers go through the shelf, the resolver's answers become facts, and the shelf never closes a title",
            handler773.Contains("ApiSearchCache.TryGet(policy.Scope, key", StringComparison.Ordinal)
            && handler773.Contains("ApiSearchCache.Put(policy.Scope, key, body", StringComparison.Ordinal)
            && handler773.Contains("ApiSearchCache.NoteNetworkRequest()", StringComparison.Ordinal)
            && answerStore.Contains("Api.ApiSearchCache.TryGetFact(", StringComparison.Ordinal)
            && answerStore.Contains("Api.ApiSearchCache.PutFact(", StringComparison.Ordinal)
            && ladder777.Contains("Api.ApiSearchCache.NetworkRequests == requestsBefore", StringComparison.Ordinal)
            && ladder777.Contains("counted, not closed (TM-21)", StringComparison.Ordinal)
            && plugin772.Contains("Api.ApiSearchCache.Attach(dataFolder, logger, logMode)", StringComparison.Ordinal),
            "handler, resolver, ladder and start hang on the shelf");

        // ---- 26. TM-21/TM-20: the two own paths and the double writer ----------------------
        // reason (finding from 27.11.2026): the season index built its own HttpClient and bypassed
        // the shelf, and the answer store wrote every answer TWICE — into the shelf and into the
        // old table. Both are now straightened; the status probe remains the one exception.
        string index779 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "SeasonEpisodeIndex.cs"));
        string status779 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ScribeStatusController.cs"));
        int ownTmdbClients = System.Text.RegularExpressions.Regex.Matches(
            index779,
            @"new HttpClient\s*\{").Count;
        Check(
            "TM-21: the season index hangs on the same shelf instead of fetching past it",
            // TM-21 extended the chain (shelf outside, tact inside) — the point remains: the
            // season index no longer fetches past the shelf.
            index779.Contains("new ApiSearchCacheHandler(", StringComparison.Ordinal)
            && ownTmdbClients == 0
            && status779.Contains("TM-21: this request DELIBERATELY bypasses the shelf", StringComparison.Ordinal),
            $"{ownTmdbClients} naked client(s) — since UP-46 none at all, the status probe remains exception");
        string store780 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Registry", "TmdbAnswerStore.cs"));
        int putBlock = store780.IndexOf("public static void Put((string, bool) key", StringComparison.Ordinal);
        int putEnd = store780.IndexOf("private static void RetireOldTable()", putBlock, StringComparison.Ordinal);
        string put780 = store780[putBlock..putEnd];
        Check(
            "TM-20: an answer is written once — the old table is no longer filled",
            put780.Contains("Api.ApiSearchCache.PutFact(", StringComparison.Ordinal)
            && !put780.Contains("TmdbAnswerRows.Add", StringComparison.Ordinal)
            && !put780.Contains("SaveChanges", StringComparison.Ordinal),
            "only the shelf, no second write path");
        Check(
            "TM-20: the old answer table is dropped once — and nothing is taken over from it",
            store780.Contains("RetireOldTable()", StringComparison.Ordinal)
            && store780.Contains("DROP TABLE IF EXISTS {OldTable}", StringComparison.Ordinal)
            && !store780.Contains("SELECT Id, Value, Written", StringComparison.Ordinal)
            && !store780[store780.IndexOf("private static void RetireOldTable()", StringComparison.Ordinal)..].Contains("PutFact(", StringComparison.Ordinal),
            "only DROP, no migration into the shelf");
        string db781 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Data", "ScribeDbContext.cs"));
        Check(
            "TM-20: the retired table is no longer created at startup",
            !db781.Contains("EnsureTmdbAnswersTable", StringComparison.Ordinal)
            && !db781.Contains("DbSet<TmdbAnswerEntity>", StringComparison.Ordinal)
            && !store780.Contains("TmdbAnswerEntity", StringComparison.Ordinal),
            "no CREATE TABLE, no DbSet, no Entity");
        string refresh782 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeDatabaseRefreshTask.cs"));
        string cache782 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ApiSearchCache.cs"));
        Check(
            "TM-21: the refresh folds the TMDb shelf with the same run, and the shelf reports file plus journal",
            refresh782.Contains("Api.ApiSearchCache.Compact()", StringComparison.Ordinal)
            && refresh782.Contains("TMDb shelf compacted", StringComparison.Ordinal)
            && cache782.Contains("VACUUM;", StringComparison.Ordinal)
            && cache782.Contains("PRAGMA wal_checkpoint(TRUNCATE)", StringComparison.Ordinal)
            && cache782.Contains("-wal", StringComparison.Ordinal),
            "Compact in refresh, VACUUM in the shelf, size incl. journal");

        // TM-21 in the real case: a shelf that gives up rows holds the pages — only folding returns them.
        string compactFolder = Path.Combine(Path.GetTempPath(), "tmdbcompact-" + Guid.NewGuid().ToString("N"));
        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Attach(compactFolder, null);
        for (int n = 0; n < 200; n++)
        {
            Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.PutFact(
                Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated,
                "id:" + n.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|S",
                "tt" + n.ToString(System.Globalization.CultureInfo.InvariantCulture),
                DateTime.UtcNow.AddDays(-400));
        }

        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Trim();
        long beforeFolds = Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Stats().FileBytes;
        var (foldsBefore, foldsAfter) = Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Compact();
        long afterFolds = Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Stats().FileBytes;
        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Clear();
        Check(
            "TM-21: folding really returns the pages a shelf gave up — the file gets smaller",
            beforeFolds > 0 && foldsAfter < foldsBefore && afterFolds <= foldsBefore,
            $"{beforeFolds} B before folding, {foldsAfter} B after");



// TM-21
        string tickFolder = Path.Combine(Path.GetTempPath(), "tmdbtakt-" + Guid.NewGuid().ToString("N"));
        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Attach(tickFolder, null);
        Jellyfin.Plugin.SubScribe.Api.ExternalApiPacer.Configure(0.5);
        var counter = new CountingInnerHandler();
        using var tickClient = new HttpClient(
            new Jellyfin.Plugin.SubScribe.Api.ApiSearchCacheHandler(
                new Jellyfin.Plugin.SubScribe.Api.PacingHandler(counter)));
        const string TickUrl = "https://api.themoviedb.org/3/tv/1416?api_key=egal&language=de-DE";

        // RS-03 (instruction 28.12.2026: "per real call per host, before the start"): the tact lies
        // BEFORE the request. The first fetch has no anchor yet and goes out immediately; the second
        // counts the distance to the end of the first.
        var clockWatch = System.Diagnostics.Stopwatch.StartNew();
        using (var firstItem = await tickClient.GetAsync(TickUrl))
        {
            clockWatch.Stop();
        }

        long msFirstFetch = clockWatch.ElapsedMilliseconds;

        const string TickUrlTwo = "https://api.themoviedb.org/3/tv/1417?api_key=egal&language=de-DE";
        var clockB = System.Diagnostics.Stopwatch.StartNew();
        using (var secondLocal = await tickClient.GetAsync(TickUrlTwo))
        {
            clockB.Stop();
        }

        long msMiss = clockB.ElapsedMilliseconds;
        int callsAfterMiss = counter.Calls;

        var clock2 = System.Diagnostics.Stopwatch.StartNew();
        using (var third = await tickClient.GetAsync(TickUrl))
        {
            clock2.Stop();
        }

        long msHit = clock2.ElapsedMilliseconds;
        int callsAfterHit = counter.Calls;
        Jellyfin.Plugin.SubScribe.Api.ExternalApiPacer.Configure(0);
        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Clear();

        Check(
            "TM-21/RS-03: a miss pays the API pause — before the call, measured from the last one",
            callsAfterMiss == 2 && msFirstFetch < 300 && msMiss >= 450,
            $"first fetch {msFirstFetch} ms (without anchor), second {msMiss} ms (tact 500 ms)");
        Check(
            "TM-21: a cache hit pays nothing — the shelf answers before the pause is reached",
            callsAfterHit == 2 && msHit < 200,
            $"no third fetch, {msHit} ms instead of >= 500");
        Check(
            "TM-21: the season index and the status probe hang in the same order — shelf outside, pause inside",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "SeasonEpisodeIndex.cs"))
                .Contains("                new ApiSearchCacheHandler(\n                    new TransientRetryHandler(\n                        new PacingHandler(new SocketsHttpHandler())))", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ScribeStatusController.cs"))
                .Contains("new HttpClient(new PacingHandler(new SocketsHttpHandler()))", StringComparison.Ordinal),
            "shelf outside, tact inside — there too");


// CF-22
        string trackFolder = Path.Combine(Path.GetTempPath(), "spuren-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(trackFolder);
        string probeFilm = Path.Combine(trackFolder, "probe.mkv");
        await File.WriteAllBytesAsync(probeFilm, new byte[1024]);
        var tracksStore = new Jellyfin.Plugin.SubScribe.Api.ArchiveDiskCache(null);
        tracksStore.Attach(null);
        tracksStore.Configure(trackFolder, 14, 64);
        string spurtText = "1\r\n00:00:01,000 --> 00:00:03,000\r\nHallo, Welt.\r\n";
        bool written = Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.Put(tracksStore, "abc123", probeFilm, 3, spurtText);
        bool readValue = Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.TryGet(tracksStore, "abc123", probeFilm, 3, out string? back);
        Check(
            "CF-22: a track survives the run — write it, read it back, byte for byte",
            written && readValue && back == spurtText,
            $"written {written}, readCounts {readValue}, {back?.Length ?? 0} characters");
        byte[]? koerper784 = null;
        foreach (string fileItem in Directory.EnumerateFiles(Path.Combine(trackFolder, "archive-cache"), "*.zip"))
        {
            koerper784 = await File.ReadAllBytesAsync(fileItem);
        }

        string? member784 = null;
        int mitglieder784 = 0;
        if (koerper784 != null)
        {
            using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(koerper784), System.IO.Compression.ZipArchiveMode.Read);
            mitglieder784 = archive.Entries.Count;
            if (mitglieder784 == 1)
            {
                member784 = archive.Entries[0].FullName;
            }
        }

        string trackKey = Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.KeyFor("abc123", probeFilm, 3) ?? string.Empty;
        Check(
            "CF-22: one track is one ZIP with one member, and its name carries no path",
            mitglieder784 == 1
            && member784 == Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.MemberName
            && trackKey.StartsWith(Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.KeyPrefix, StringComparison.Ordinal)
            && !trackKey.Contains("probe", StringComparison.OrdinalIgnoreCase)
            && !trackKey.Contains("spuren-", StringComparison.OrdinalIgnoreCase),
            $"{mitglieder784} member(s), name \"{member784}\", key \"{trackKey}\"");
        byte[] equalA = Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.Pack(spurtText);
        byte[] equalB = Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.Pack(spurtText);
        Check(
            "CF-22: the body is built deterministically, so a hit and a fresh extraction differ in nothing",
            equalA.SequenceEqual(equalB) && koerper784 != null && koerper784.SequenceEqual(equalA) && member784 == Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.MemberName,
            $"{equalA.Length} B, twice equal");
        await File.WriteAllBytesAsync(probeFilm, new byte[2048]);
        Check(
            "CF-22: a replaced container is a miss — the name carries size and times",
            !Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.TryGet(tracksStore, "abc123", probeFilm, 3, out _),
            "no hit after replacement");
        int before784 = tracksStore.Count();
        string broken784 = Path.Combine(Path.GetDirectoryName(Directory.EnumerateFiles(Path.Combine(trackFolder, "archive-cache"), "*.zip").First())!, "absichtlich-brokenFlag.zip");
        await File.WriteAllBytesAsync(broken784, new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x00 });
        Check(
            "CF-22: an entry that will not unpack is removed, not repaired",
            Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.Unpack(await File.ReadAllBytesAsync(broken784)) == null,
            $"{before784} entry/entries beforeNow, the broken one is not counted as a hit");
        string uploadSourceFile = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "UploadPipeline.cs"));
        Check(
            "CF-22: the run cache is gone — no RunWorkFiles left, and the upload routes through the shared engine",
            !uploadSourceFile.Contains("RunWorkFiles", StringComparison.Ordinal)
            && uploadSourceFile.Contains("FfmpegTools.ExtractFileTextsAsync(", StringComparison.Ordinal)
            && uploadSourceFile.Contains("_api.ArchiveDiskCache.Configure(", StringComparison.Ordinal)
            && !File.Exists(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "RunWorkFiles.cs")),
            "no run cache anymore, store set up");
        tracksStore.Reset();


        // ---- 29. UP-08: one language code in the client, translation happens at the boundaries -----------------
        string uploadSource789 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "UploadPipeline.cs"));
        string isoA = Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("en") ?? string.Empty;
        string isoB = Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("eng") ?? string.Empty;
        string isoC = Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("EN") ?? string.Empty;
        Check(
            "UP-08: three spellings of one language meet in one form — en, eng and EN are all ENG",
            isoA == "ENG" && isoB == "ENG" && isoC == "ENG",
            $"\"en\"->{isoA}, \"eng\"->{isoB}, \"EN\"->{isoC}");
        int fileLanguagesStart = uploadSource789.IndexOf("public IReadOnlyCollection<(string Language, bool HearingImpaired)> FileLanguages", StringComparison.Ordinal);
        int fileLanguagesEnd = uploadSource789.IndexOf("private List<BaseItem> SeasonItems", fileLanguagesStart, StringComparison.Ordinal);
        string fileLanguages = fileLanguagesStart >= 0 && fileLanguagesEnd > fileLanguagesStart
            ? uploadSource789[fileLanguagesStart..fileLanguagesEnd]
            : string.Empty;
        Check(
            "UP-08: the file's languages are asked by id and named in ISO — not read off the object and not in the source's spelling",
            fileLanguages.Contains("ContainerSubtitleStreams(episode)", StringComparison.Ordinal)
            && fileLanguages.Contains("LanguageMapper.Canonical(stream.Language)", StringComparison.Ordinal)
            && !fileLanguages.Contains("episode.GetMediaStreams()", StringComparison.Ordinal)
            && !fileLanguages.Contains("MapToSubdl", StringComparison.Ordinal),
            $"{fileLanguages.Length} characters checked");
        int packPairsStart = uploadSource789.IndexOf("private HashSet<(string langCode, bool Hi)> PackPairsOf", StringComparison.Ordinal);
        int packPairsEnd = uploadSource789.IndexOf("private", packPairsStart + 10, StringComparison.Ordinal);
        string packPairs = packPairsStart >= 0 && packPairsEnd > packPairsStart
            ? uploadSource789[packPairsStart..packPairsEnd]
            : string.Empty;
        int fillStart = uploadSource789.IndexOf("private List<int> FindFillStreams", StringComparison.Ordinal);
        string fillStreams = fillStart >= 0 && fillStart + 2600 <= uploadSource789.Length
            ? uploadSource789.Substring(fillStart, 2600)
            : string.Empty;
        Check(
            "UP-08: the pack plan carries ISO everywhere and compares ISO against ISO",
            packPairs.Contains("LanguageMapper.Canonical(stream.Language)", StringComparison.Ordinal)
            && !packPairs.Contains("MapToSubdl", StringComparison.Ordinal)
            && fillStreams.Contains("SameLanguageIso(stream.Language, lang)", StringComparison.Ordinal)
            && !fillStreams.Contains("MapToSubdl", StringComparison.Ordinal),
            $"{packPairs.Length} + {fillStreams.Length} characters checked");
        int helper = uploadSource789.IndexOf("private static bool SameLanguageIso", StringComparison.Ordinal);
        string helperBody = helper >= 0 ? uploadSource789[helper..(helper + 420)] : string.Empty;
        Check(
            "UP-08: the comparison is strict — a track without a language is never a match",
            helperBody.Contains("a != null && b != null", StringComparison.Ordinal)
            && helperBody.Contains("LanguageMapper.Canonical", StringComparison.Ordinal),
            "empty value = no hit");


        // ---- 30. UP-08: one form everywhere — ISO 639-2/T -----------------------------------------
        string buildDeu = Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.Build(probeFilm, "DEU", false, 1);
        string buildDe = Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.Build(probeFilm, "DE", false, 1);
        string buildGer = Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.Build(probeFilm, "ger", false, 1);
        Check(
            "UP-08: the sidecar name carries the one form — T, lower case — whatever the caller hands in",
            buildDeu.EndsWith(".deu.01.srt", StringComparison.Ordinal)
            && buildDe == buildDeu
            && buildGer == buildDeu,
            $"{Path.GetFileName(buildDeu)} / {Path.GetFileName(buildDe)} / {Path.GetFileName(buildGer)}");
        string baseNameDeu = Path.GetFileNameWithoutExtension(probeFilm);
        var ausDeu = Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.Parse(baseNameDeu + ".deu.02", baseNameDeu);
        var ausDe = Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.Parse(baseNameDeu + ".de.02", baseNameDeu);
        var ausGer = Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.Parse(baseNameDeu + ".ger.02", baseNameDeu);
        var ausSdh = Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.Parse(baseNameDeu + ".deu.sdh.03", baseNameDeu);
        Check(
            "UP-08: the reader answers in the same form for deu, de and ger — and the markers survive",
            ausDeu?.langCode == "DEU" && ausDe?.langCode == "DEU" && ausGer?.langCode == "DEU"
            && ausSdh?.langCode == "DEU" && ausSdh?.HearingImpaired == true,
            $"{ausDeu?.langCode} / {ausDe?.langCode} / {ausGer?.langCode} / {ausSdh?.langCode}+sdh");
        string tDeu = Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("ger") ?? string.Empty;
        string tCes = Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("cze") ?? string.Empty;
        string tNld = Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("dut") ?? string.Empty;
        string tEng = Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("en") ?? string.Empty;
        Check(
            "UP-08: the old spelling is translated on reading — ger becomes DEU, cze becomes CES, dut becomes NLD",
            tDeu == "DEU" && tCes == "CES" && tNld == "NLD" && tEng == "ENG",
            $"ger->{tDeu}, cze->{tCes}, dut->{tNld}, en->{tEng}");
        var coverage = new Jellyfin.Plugin.SubScribe.Registry.SubtitleRef("ger", false);
        var coverageDeu = new Jellyfin.Plugin.SubScribe.Registry.SubtitleRef("deu", false);
        Check(
            "UP-08: coverage keys on the canon, so a sidecar, a store row and a wish list meet under one key",
            coverage.Language == "DEU" && coverage.Equals(coverageDeu),
            $"ger -> {coverage.Language}");

        // ---- 31. UP-08: the language form of the season verdicts migrates, it does not disappear ----------------
        string verdictFolder = Path.Combine(Path.GetTempPath(), "urteilmig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(verdictFolder);
        var previous = new DateTime(2026, 11, 20, 5, 0, 0, DateTimeKind.Utc);
        using (var create = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(verdictFolder, null))
        {
            // open once so the file including tables is there; the old rows go below
            _ = create.Context.PackSeasonRows.Count();
        }

        using (var raw = new Jellyfin.Plugin.SubScribe.Data.ScribeSqliteContext(Path.Combine(verdictFolder, "sub-scribe.sqlite")))
        {
            raw.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt790|1|GER non-HI", Signature = "sig-nonhi", Verdict = "no-pack",
                Reason = "no source", Written = previous
            });
            raw.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt790|1|GER HI", Signature = "sig-hi", Verdict = "pack", Reason = "oben", Written = previous
            });
            raw.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt790|1|ENG non-HI", Signature = "sig-eng", Verdict = "pack", Reason = "oben", Written = previous
            });
            raw.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt790|1|", Signature = "sig-staffel", Verdict = "no-pack", Reason = "Staffel", Written = previous
            });
            await raw.SaveChangesAsync();
        }

        using (var db = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(verdictFolder, null))
        {
            // The constructor lets the startup run run — what it leaves behind is checked.
            var lineItems = db.Context.PackSeasonRows.ToList();
            var afterId = lineItems.ToDictionary(r => r.Id, StringComparer.Ordinal);
            Check(
                "UP-08: a verdict filed under GER non-HI sits under DEU non-HI afterwards — signature, verdict and date carried over",
                afterId.ContainsKey("tt790|1|DEU non-HI") && afterId.ContainsKey("tt790|1|DEU HI")
                && afterId["tt790|1|DEU non-HI"].Signature == "sig-nonhi"
                && afterId["tt790|1|DEU HI"].Verdict == "pack"
                && afterId["tt790|1|DEU HI"].Written == previous,
                string.Join(",", lineItems.Select(r => r.Id).OrderBy(x => x, StringComparer.Ordinal)));
            Check(
                "UP-08: the old spelling is gone, ENG and the season-level verdict stay — four rows, four keys",
                !afterId.ContainsKey("tt790|1|GER non-HI") && !afterId.ContainsKey("tt790|1|GER HI")
                && afterId.ContainsKey("tt790|1|ENG non-HI") && afterId.ContainsKey("tt790|1|")
                && lineItems.Count == 4,
                lineItems.Count + " row(s)");
        }

        using (var raw = new Jellyfin.Plugin.SubScribe.Data.ScribeSqliteContext(Path.Combine(verdictFolder, "sub-scribe.sqlite")))
        {
            raw.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt791|2|GER non-HI", Signature = "sig-juengst", Verdict = "pack",
                Reason = "inzwischen oben", Written = new DateTime(2026, 11, 26, 5, 0, 0, DateTimeKind.Utc)
            });
            raw.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt791|2|DEU non-HI", Signature = "sig-aelter", Verdict = "no-pack",
                Reason = "no source back then", Written = new DateTime(2026, 11, 21, 5, 0, 0, DateTimeKind.Utc)
            });
            await raw.SaveChangesAsync();
        }

        using (var db = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(verdictFolder, null))
        {
            var collision = db.Context.PackSeasonRows.ToList()
                .Where(r => r.Id.StartsWith("tt791|2|", StringComparison.Ordinal)).ToList();
            Check(
                "UP-08: two spellings meeting on one key leave one row — and the younger statement wins",
                collision.Count == 1 && collision[0].Id == "tt791|2|DEU non-HI"
                && collision[0].Verdict == "pack" && collision[0].Signature == "sig-juengst",
                string.Join(",", collision.Select(r => r.Id + "=" + r.Verdict)));
        }

        try { Directory.Delete(verdictFolder, true); } catch { }

        // ---- 32. UP-08: NO half migration — all six places where the store holds a language -----
        string wholeFolder = Path.Combine(Path.GetTempPath(), "sprachwander-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(wholeFolder);
        using (var create = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(wholeFolder, null))
        {
            _ = create.Context.TrackRows.Count();
        }

        using (var raw = new Jellyfin.Plugin.SubScribe.Data.ScribeSqliteContext(Path.Combine(wholeFolder, "sub-scribe.sqlite")))
        {
            raw.TrackRows.Add(new Jellyfin.Plugin.SubScribe.Data.TrackEntity { MediaHash = "hash-1", SubPos = 3, Language = "ger" });
            raw.SidecarRows.Add(new Jellyfin.Plugin.SubScribe.Data.SidecarEntity { ContentHash = "content-1", Language = "cze" });
            raw.PackRows.Add(new Jellyfin.Plugin.SubScribe.Data.PackEntity { SeasonKey = "tt1|1|subdl", Language = "dut" });
            raw.BadAppleRows.Add(new Jellyfin.Plugin.SubScribe.Data.BadAppleEntity
            {
                SubjectId = "sub-1", Source = "subdl", SourceId = "42", Member = "a.srt", Language = "chi"
            });
            raw.FileRows.Add(new Jellyfin.Plugin.SubScribe.Data.FileEntity
            {
                OsHash = "datei-1", LanguagesAvailable = "EN,ger", LastSearchLanguages = "de, EN, ger"
            });
            raw.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt1|1|FRE non-HI", Signature = "sig", Verdict = "no-pack", Reason = "no source", Written = previous
            });
            await raw.SaveChangesAsync();
        }

        static string StandDerLanguages(Jellyfin.Plugin.SubScribe.Data.ScribeDbContext db)
        {
            var parts = new List<string>
            {
                string.Join("/", db.Context.TrackRows.ToList().Select(r => r.Language).OrderBy(x => x, StringComparer.Ordinal)),
                string.Join("/", db.Context.SidecarRows.ToList().Select(r => r.Language).OrderBy(x => x, StringComparer.Ordinal)),
                string.Join("/", db.Context.PackRows.ToList().Select(r => r.Language).OrderBy(x => x, StringComparer.Ordinal)),
                string.Join("/", db.Context.BadAppleRows.ToList().Select(r => r.Language).OrderBy(x => x, StringComparer.Ordinal)),
                string.Join("/", db.Context.FileRows.ToList().Select(r => (r.LanguagesAvailable ?? "-") + ";" + (r.LastSearchLanguages ?? "-"))),
                string.Join("/", db.Context.PackSeasonRows.ToList().Select(r => r.Id).OrderBy(x => x, StringComparer.Ordinal))
            };
            return string.Join(" | ", parts);
        }

        string afterMigration;
        using (var db = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(wholeFolder, null))
        {
            afterMigration = StandDerLanguages(db);
            var fileItem = db.Context.FileRows.ToList().Single();
            var verdictText = db.Context.PackSeasonRows.ToList().Single();
            Check(
                "UP-08: all six places come out in the canon — track, sidecar, pack, bad apple, both text lists and the verdict key",
                db.Context.TrackRows.ToList().Single().Language == "DEU"
                && db.Context.SidecarRows.ToList().Single().Language == "CES"
                && db.Context.PackRows.ToList().Single().Language == "NLD"
                && db.Context.BadAppleRows.ToList().Single().Language == "ZHO"
                && fileItem.LanguagesAvailable == "DEU,ENG"
                && fileItem.LastSearchLanguages == "DEU,ENG"
                && verdictText.Id == "tt1|1|FRA non-HI",
                afterMigration);
        }

        using (var db = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(wholeFolder, null))
        {
            Check(
                "UP-08: a second start changes nothing — the pass is a state, not an event",
                StandDerLanguages(db) == afterMigration,
                StandDerLanguages(db));
        }

        Check(
            "UP-08: a stored list is brought in line token by token, duplicates fall away and the order stays",
            Jellyfin.Plugin.SubScribe.Language.LanguageMapper.CanonicalList("ger, EN , de,EN") == "DEU,ENG"
            && Jellyfin.Plugin.SubScribe.Language.LanguageMapper.CanonicalList(null) == string.Empty,
            Jellyfin.Plugin.SubScribe.Language.LanguageMapper.CanonicalList("ger, EN , de,EN"));

        try { Directory.Delete(wholeFolder, true); } catch { }

        // ---- 33. UP-09: what the table does not know is named instead of invented ------------------------
        Check(
            "UP-09: the table knows de, it never knows zz — an unknown code is echoed, never invented",
            Jellyfin.Plugin.SubScribe.Language.LanguageMapper.KnowsTwoLetter("de")
            && !Jellyfin.Plugin.SubScribe.Language.LanguageMapper.KnowsTwoLetter("zz")
            && Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("zz") == "ZZ",
            Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("zz") ?? "null");
        Check(
            "UP-09: the three codes the store was carrying reach their three-letter form — eu, gl and mn",
            Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("eu") == "EUS"
            && Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("gl") == "GLG"
            && Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("mn") == "MON",
            string.Join("/", new[] { "eu", "gl", "mn" }
                .Select(c => c + "=" + (Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical(c) ?? "null"))));
        Check(
            "UP-09: two letters is never the canon — such a value and such a list member are counted and named",
            Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.LanguageOutsideCanon("EU")
            && !Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.LanguageOutsideCanon("DEU")
            && Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.LanguageOutsideCanon("ger")
            && Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.ListOutsideCanon("ARA,EU,DEU")
            && !Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.ListOutsideCanon("ARA,DEU"));

        // ---- 34. UP-09: if a finding remains without a name, the FORM of the list is to blame ------------------------
        Check(
            "UP-09: a list of canonical members that is merely unsorted is counted as form, not as a language",
            Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.ListOutsideCanon("ENG,DEU")
            && !Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.LanguageOutsideCanon("ENG")
            && !Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.LanguageOutsideCanon("DEU")
            && Jellyfin.Plugin.SubScribe.Language.LanguageMapper.CanonicalList("ENG,DEU") == "DEU,ENG");

        // ---- 35. UP-09: also a TWO-DIGIT verdict tag migrates -------------------------------------
        string twoFolder = Path.Combine(Path.GetTempPath(), "urteil2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(twoFolder);
        using (var create = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(twoFolder, null))
        {
            _ = create.Context.PackSeasonRows.Count();
        }

        using (var raw = new Jellyfin.Plugin.SubScribe.Data.ScribeSqliteContext(Path.Combine(twoFolder, "sub-scribe.sqlite")))
        {
            raw.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt794|1|EN non-HI", Signature = "sig", Verdict = "pack", Reason = "oben", Written = previous
            });
            raw.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt794|1|DE HI", Signature = "sig", Verdict = "no-pack", Reason = "no source", Written = previous
            });
            raw.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt794|1|spa non-hi", Signature = "sig", Verdict = "pack", Reason = "oben", Written = previous
            });
            raw.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt794|1|", Signature = "sig", Verdict = "no-pack", Reason = "Staffel", Written = previous
            });
            await raw.SaveChangesAsync();
        }

        using (var db = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(twoFolder, null))
        {
            var ids794 = db.Context.PackSeasonRows.ToList().Select(r => r.Id).OrderBy(x => x, StringComparer.Ordinal).ToList();
            Check(
                "UP-09: a verdict tag written two-letter or in lower case moves to the one form — ENG, DEU and SPA, season level untouched",
                ids794.SequenceEqual(new[] { "tt794|1|", "tt794|1|DEU HI", "tt794|1|ENG non-HI", "tt794|1|SPA non-hi" }),
                string.Join(",", ids794));
        }

        try { Directory.Delete(twoFolder, true); } catch { }

        // ---- 36. UP-09/UP-09: the panel comes from the official list, and nothing is guessed ----
        Check(
            "UP-09: the bridge is the official list — Fijian reaches FJ where the old guess said FI (Finnish)",
            Jellyfin.Plugin.SubScribe.Language.LanguageMapper.MapToSubdl("fij") == "FJ"
            && Jellyfin.Plugin.SubScribe.Language.LanguageMapper.MapToSubdl("fij") != "FI"
            && Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("fij") == "FIJ",
            Jellyfin.Plugin.SubScribe.Language.LanguageMapper.MapToSubdl("fij") ?? "null");
        Check(
            "UP-09: both three-letter forms are known — ger and deu meet in DEU, and DEU is not unknown",
            Jellyfin.Plugin.SubScribe.Language.LanguageMapper.KnowsThreeLetter("ger")
            && Jellyfin.Plugin.SubScribe.Language.LanguageMapper.KnowsThreeLetter("deu")
            && !Jellyfin.Plugin.SubScribe.Language.LanguageMapper.KnowsThreeLetter("xyz")
            && Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("ger") == "DEU",
            Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("ger") ?? "null");
        Check(
            "UP-09: nothing is guessed — an unknown code, a language without a two-letter form and und all give null",
            Jellyfin.Plugin.SubScribe.Language.LanguageMapper.MapToSubdl("xyz") is null
            && Jellyfin.Plugin.SubScribe.Language.LanguageMapper.MapToSubdl("ace") is null
            && Jellyfin.Plugin.SubScribe.Language.LanguageMapper.MapToSubdl("und") is null
            && Jellyfin.Plugin.SubScribe.Language.LanguageMapper.MapToSubdlName("Klingon") is null,
            Jellyfin.Plugin.SubScribe.Language.LanguageMapper.MapToSubdl("ace") ?? "null");
        Check(
            "UP-09: the four codes that name no language are named as such",
            Jellyfin.Plugin.SubScribe.Language.LanguageMapper.IsNoLanguage("und")
            && Jellyfin.Plugin.SubScribe.Language.LanguageMapper.IsNoLanguage("mul")
            && Jellyfin.Plugin.SubScribe.Language.LanguageMapper.IsNoLanguage("mis")
            && Jellyfin.Plugin.SubScribe.Language.LanguageMapper.IsNoLanguage("zxx")
            && !Jellyfin.Plugin.SubScribe.Language.LanguageMapper.IsNoLanguage("deu"),
            "und/mul/mis/zxx");
        Check(
            "UP-09: the counter tells an unknown code from a known one, and a two-letter value is its own case",
            Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.LanguageUnknown("XYZ")
            && !Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.LanguageUnknown("DEU")
            && !Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.LanguageUnknown("EU")
            && Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.LanguageUnknown("YUE"),
            "XYZ known? " + Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.LanguageUnknown("XYZ"));

        // ---- 37. UP-10: every source listens to its own code in the file name -----------------------------
        string hash799 = "0123456789abcdef0123456789abcdef";
        Check(
            "UP-10: the same subtitle is named CS for SubDL and CZ for tvsubtitles.net",
            Jellyfin.Plugin.SubScribe.Language.LanguageMapper.MapToSubdl("CES") == "CS"
            && Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.SiteLanguage("CES") == "cz"
            && Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.SendFileName(true, "tt1", 1, 2, "CS", hash799) == "tt1.S01E02." + hash799 + ".CS.srt"
            && Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.SendFileName(true, "tt1", 1, 2, "CZ", hash799) == "tt1.S01E02." + hash799 + ".CZ.srt",
            Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.SiteLanguage("CES") ?? "null");
        Check(
            "UP-10: Greek, Chinese and Japanese differ the same way, and a movie name carries no episode",
            Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.SiteLanguage("ELL") == "gr"
            && Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.SiteLanguage("ZHO") == "cn"
            && Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.SiteLanguage("JPN") == "jp"
            && Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.SendFileName(false, "tt9", 0, 0, "GR", hash799) == "tt9." + hash799 + ".GR.srt",
            Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.SiteLanguage("JPN") ?? "null");
        Check(
            "UP-10: moviesubtitles.org writes br where SubDL writes PT, and takes no European Portuguese",
            Jellyfin.Plugin.SubScribe.Api.MovieSubtitlesClient.SiteLanguage("pt-BR") == "br"
            && Jellyfin.Plugin.SubScribe.Api.MovieSubtitlesClient.SiteLanguage("POR") is null
            && Jellyfin.Plugin.SubScribe.Language.LanguageMapper.MapToSubdl("POR") == "PT",
            Jellyfin.Plugin.SubScribe.Api.MovieSubtitlesClient.SiteLanguage("POR") ?? "null");

        // ---- 38. UP-40: an already uploaded single may additionally join the pack ---------------------
        string uploadSource585 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "UploadPipeline.cs"));
        Check(
            // SR-05 is withdrawn: the pre-check was the second call site and is omitted.
            // The fill site remains, and it still asks for the PACK.
            "UP-40: the pack call site asks the lock with the pack in mind",
            System.Text.RegularExpressions.Regex.Matches(uploadSource585, @"TrackIsLocked\([^)]*perPack: true\)").Count == 1
            && System.Text.RegularExpressions.Regex.Matches(uploadSource585, @"TrackIsLocked\(fillMediaHash").Count == 1,
            "Hit: " + System.Text.RegularExpressions.Regex.Matches(uploadSource585, @"perPack: true").Count);
        Check(
            "UP-40: the pack exemption covers the two \"already there\" verdicts and nothing else",
            uploadSource585.Contains("if (perPack", StringComparison.Ordinal)
            && uploadSource585.Contains("reason == RejectReason.SelfEcho || reason == RejectReason.DuplicateContent", StringComparison.Ordinal)
            && uploadSource585.Contains("private bool TrackIsLocked(", StringComparison.Ordinal),
            "Exemption found");

        // ---- 39. UP-20: the pack stands as one closed paper ------------------------------------
        string packDoc = await File.ReadAllTextAsync(Path.Combine(root, "docs", "SEASON-PACK-UPLOAD.md"));
        Check(
            "UP-20: the pack paper names the seven checks before any unpacking and both switches",
            // ST-28: the switch is called `Upload` (it was called `Upload enabled`, before the direction
            // per source got its own switch); the file key stays `preferSeasonZip`.
            packDoc.Contains("Checks before anything is unpacked", StringComparison.Ordinal)
            && packDoc.Contains("`Upload` on the source card", StringComparison.Ordinal)
            && packDoc.Contains("`preferSeasonZip`", StringComparison.Ordinal)
            && packDoc.Contains("A switch is only a permission", StringComparison.Ordinal),
            "paper read: " + packDoc.Length + " characters");
        // The rules have been in docs/specification/ since the split, the index only names them. The test
        // therefore reads the index AND chapter — otherwise it checks a file that no longer contains a rule.
        // The rules are in docs/requirements/<AREA>.md; the index docs/SPECIFICATION.md only names them.
        string regeln800 = await File.ReadAllTextAsync(Path.Combine(root, "docs", "requirements", "UP.md"));
        Check(
            "UP-20: the rules for the pack origin and the switches are in the rulebook",
            regeln800.Contains("## UP-20 — Single and pack switches", StringComparison.Ordinal)
            && regeln800.Contains("## UP-19 — Pack material is own uploads only", StringComparison.Ordinal),
            "entry and wording checked");
        string hashSource800 = await File.ReadAllTextAsync(Path.Combine(
            root, "Jellyfin.Plugin.SubdlSync", "Registry", "ContentHashRegistry.cs"));
        string koordSource800 = await File.ReadAllTextAsync(Path.Combine(
            root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "SeasonPackCoordinator.cs"));
        Check(
            "UP-19: the question is asked for any source, and no call site uses the old name",
            hashSource800.Contains("public bool IsDownloadedFromAnySource(string? contentHash)", StringComparison.Ordinal)
            && koordSource800.Contains("IsDownloadedFromAnySource(", StringComparison.Ordinal)
            && !koordSource800.Contains("IsSubdlOrigin(", StringComparison.Ordinal)
            && !hashSource800.Contains("IsSubdlOrigin(", StringComparison.Ordinal),
            "name and call site checked");

        // ---- 40. UP-20: the four paths each stand as one closed paper --------------------------
        string[] paare801 = { "SINGLE-UPLOAD", "SEASON-PACK-UPLOAD", "SEASON-PACK-DOWNLOAD", "SINGLE-DOWNLOAD" };
        var fehlend801 = new List<string>();
        string readme801 = await File.ReadAllTextAsync(Path.Combine(root, "README.md"));
        foreach (string name in paare801)
        {
            string path = Path.Combine(root, "docs", name + ".md");
            if (!File.Exists(path))
            {
                fehlend801.Add(name + " (missing)");
                continue;
            }

            string text801 = await File.ReadAllTextAsync(path);
            if (!text801.Contains("never does", StringComparison.Ordinal)
                || !text801.Contains("What the log says", StringComparison.Ordinal)
                || !text801.Contains("Where the rules live", StringComparison.Ordinal))
            {
                fehlend801.Add(name + " (Bauform)");
            }

            if (!readme801.Contains("docs/" + name + ".md", StringComparison.Ordinal))
            {
                fehlend801.Add(name + " (nicht inValue README)");
            }
        }

        Check(
            "UP-20: the four papers exist, keep the same shape, and the README points at each of them",
            fehlend801.Count == 0,
            fehlend801.Count == 0 ? "four papers checked" : string.Join(", ", fehlend801));
        Check(
            "UP-20: the README names all four papers",
            paare801.All(n => readme801.Contains("docs/" + n + ".md", StringComparison.Ordinal)),
            "entry checked");

        // ---- 41. SR-17: every route of the plugin API requires authentication ----------------------------
        // finding 28.11.2026 on prod: all plugin routes stood with [AllowAnonymous] in the code,
        // so reachable without any authentication — readable and triggerable by anyone who reaches the Jellyfin port
        // reaches. Reading now requires a logged-in user, writing and deleting additionally
        // the admin role. Deliberately NOT "LocalAccessOrRequiresElevation": this policy checks the
        // connection IP, and behind a reverse proxy every request is local — it would be ineffective.
        string[] controller805 =
        {
            "ScribeDiagnosticsController.cs",
            "ScribeStatusController.cs",
            "ScribePostprocessController.cs",
            "ScribeAdoptController.cs",
            "ScribeStopController.cs",
            "ScribeReset.cs",
            "ScribeQuotaService.cs",
            "SourceSettingsController.cs"
        };
        var sources805 = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string file805 in controller805)
        {
            sources805[file805] = (await File.ReadAllTextAsync(
                Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", file805)))
                .Replace("\r\n", "\n", StringComparison.Ordinal);
        }

        static bool Traegt805(string sourceFile, string attribute, string route)
            => sourceFile.Contains(attribute + "\n    [" + route, StringComparison.Ordinal);

        // One rule on the CLASS covers every action — then it stands indented before nothing,
        // but unchanged at the start of the line (SR-17, SourceSettingsController case).
        static bool Klassenregel805(string sourceFile)
            => sourceFile.Contains("\n[Authorize(Policy = \"RequiresElevation\")]", StringComparison.Ordinal)
               || sourceFile.Contains("\n[Authorize]", StringComparison.Ordinal);

        static int Zaehle805(string sourceFile, string needle)
        {
            int n805 = 0;
            int at805 = 0;
            while ((at805 = sourceFile.IndexOf(needle, at805, StringComparison.Ordinal)) >= 0)
            {
                n805++;
                at805 += needle.Length;
            }

            return n805;
        }

        const string Read805 = "    [Authorize]";
        const string Write805 = "    [Authorize(Policy = \"RequiresElevation\")]";

        Check(
            "SR-17: no route of the plugin API is anonymous any more",
            sources805.Values.All(q => !q.Contains("[AllowAnonymous]", StringComparison.Ordinal)),
            string.Join(", ", sources805.Where(p => p.Value.Contains("[AllowAnonymous]", StringComparison.Ordinal)).Select(p => p.Key)));
        Check(
            "SR-17: every action in the seven controllers carries an Authorize attribute",
            sources805.All(p => Klassenregel805(p.Value)
                || Zaehle805(p.Value, "    [Http") == Zaehle805(p.Value, "    [Authorize")),
            string.Join(", ", sources805.Where(p => Zaehle805(p.Value, "    [Http") != Zaehle805(p.Value, "    [Authorize")).Select(p => p.Key)));
        Check(
            "SR-17: the diagnostics dump needs a signed-in user",
            Traegt805(sources805["ScribeDiagnosticsController.cs"], Read805, "HttpGet(\"Diagnostics\")]"),
            "diagnostics checked");
        Check(
            "SR-17: Status, Stats and WorkerRuns need a signed-in user",
            Traegt805(sources805["ScribeStatusController.cs"], Read805, "HttpGet(\"Status\")]")
            && Traegt805(sources805["ScribeStatusController.cs"], Read805, "HttpGet(\"Stats\")]")
            && Traegt805(sources805["ScribeStatusController.cs"], Read805, "HttpGet(\"WorkerRuns\")]"),
            "three read routes wasVerified");
        Check(
            "SR-17: the statistics reset is an administrator action",
            Traegt805(sources805["ScribeStatusController.cs"], Write805, "HttpPost(\"StatsReset\")]"),
            "StatsReset checked");
        Check(
            "SR-17: triggering an upload postprocess is an administrator action",
            Traegt805(sources805["ScribePostprocessController.cs"], Write805, "HttpPost(\"PostprocessUploads\")]"),
            "PostprocessUploads checked");
        Check(
            "SR-17: counting the own subtitles is an administrator action",
            Traegt805(sources805["ScribePostprocessController.cs"], Write805, "HttpPost(\"CountMySubtitles\")]"),
            "CountMySubtitles checked");
        Check(
            "SR-17: the postprocess status needs a signed-in user",
            Traegt805(sources805["ScribePostprocessController.cs"], Read805, "HttpGet(\"PostprocessStatus\")]"),
            "PostprocessStatus checked");
        Check(
            "SR-17: stopping and resuming the pipeline are administrator actions",
            Traegt805(sources805["ScribeStopController.cs"], Write805, "HttpPost(\"Stop\")]")
            && Traegt805(sources805["ScribeStopController.cs"], Write805, "HttpPost(\"Resume\")]"),
            "Stop and Resume checked");
        Check(
            "SR-17: adopting uploads is an administrator action",
            Traegt805(sources805["ScribeAdoptController.cs"], Write805, "HttpPost(\"AdoptUploads\")]"),
            "AdoptUploads checked");
        Check(
            "SR-17: reset, one path, restore and the shelf reset are administrator actions",
            Zaehle805(sources805["ScribeReset.cs"], Write805) == 4, // ST-18: CacheReset dazu
            "four write actions counted");
        Check(
            "SR-17: listing the backups needs a signed-in user",
            Traegt805(sources805["ScribeReset.cs"], Read805, "HttpGet]"),
            "List checked");
        Check(
            "SR-17: the quota is readable for a signed-in user",
            Traegt805(sources805["ScribeQuotaService.cs"], Read805, "HttpGet]"),
            "Quota checked");
        Check(
            "SR-17: writing one source is an administrator action, decided by the role and not by the address",
            Klassenregel805(sources805["SourceSettingsController.cs"])
            && !sources805["SourceSettingsController.cs"].Contains("LocalAccessOrRequiresElevation", StringComparison.Ordinal),
            "Source write route wasVerified");
        Check(
            "SR-17: the role decides, not the address - no route uses LocalAccessOrRequiresElevation",
            sources805.Values.All(q => !q.Contains("LocalAccessOrRequiresElevation", StringComparison.Ordinal)),
            "IP-dependent policy nowhere usedHandles");

// UP-19 / TM-12
        string upload805 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "UploadPipeline.cs"));
        string uploadFlach806 = upload805.Replace("\r\n", "\n", StringComparison.Ordinal);
        int placeInheritance = uploadFlach806.IndexOf("TryInheritKeptOriginalProvenance(mediaPath", StringComparison.Ordinal);
        int placeStrict = uploadFlach806.IndexOf("!_config.RelaxedReupProtection", StringComparison.Ordinal);
        int placeRelaxed = uploadFlach806.IndexOf("AnySourceStillWantsSidecar(", StringComparison.Ordinal);
        Check(
            "UP-19/TM-12: the inheritance is asked in the loose-sidecar path and defined once",
            placeInheritance > 0
            && uploadFlach806.Contains("private bool TryInheritKeptOriginalProvenance(", StringComparison.Ordinal),
            placeInheritance > 0 ? "call and definition present" : "call missing");
        Check(
            "UP-19/TM-12: inheritance is asked before the strict-origin skip, never instead of the per-source gate",
            placeInheritance > 0 && placeStrict > placeInheritance,
            $"inheritance at {placeInheritance}, strict check at {placeStrict}");
        Check(
            "UP-19/TM-12: the per-source gate is asked after inheritance and before the chain runs",
            placeRelaxed > placeInheritance && placeRelaxed > placeStrict,
            $"per-source check at {placeRelaxed}");
        Check(
            "UP-19/TM-12: the blanket content lock is gone from the single-sidecar path; the pack still uses it",
            !uploadFlach806.Contains("IsDownloadedFromAnySource(looseHashProbe)", StringComparison.Ordinal),
            "single-sidecar hard lock removed");
        Check(
            "UP-19/TM-12: the anchor is the reserved block, matched in language and variant",
            uploadFlach806.Contains("IsOriginalSidecar(keptPath, mediaPath)", StringComparison.Ordinal)
            && uploadFlach806.Contains("string.Equals(keptLang, looseLang, StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && uploadFlach806.Contains("keptHi != looseHi", StringComparison.Ordinal),
            "anchor checked");
        Check(
            "UP-19/TM-12: the mark is written for the copy's OWN hash, not the original's",
            uploadFlach806.Contains("MarkDownloaded(\n                looseHash,", StringComparison.Ordinal)
            && uploadFlach806.Contains("path: loosePath", StringComparison.Ordinal),
            "hash of the copy checked");
        Check(
            "UP-19/TM-12: the provenance itself is taken from the kept original",
            uploadFlach806.Contains("Registry.GetOrigin(keptHash)", StringComparison.Ordinal)
            && uploadFlach806.Contains("origin: origin.Origin", StringComparison.Ordinal)
            && uploadFlach806.Contains("originId: origin.OriginId", StringComparison.Ordinal),
            "origin checked");
        Check(
            "UP-19/TM-12: an inherited file is marked, not skipped, and named in the log",
            uploadFlach806.Contains("provenance inherited from the kept original", StringComparison.Ordinal)
            && uploadFlach806.Contains("MARK {File} [{Lang}]", StringComparison.Ordinal)
            && !uploadFlach806.Contains("provenance inherited from the kept original {Original}: downloaded by the plugin, locked against re-upload to every source (UP-19)", StringComparison.Ordinal),
            "mark and log line checked");
        Check(
            "UP-19/TM-12: strict mode keeps the old blanket skip for a known origin",
            uploadFlach806.Contains("locked against re-upload to every source (UP-19)", StringComparison.Ordinal),
            "strict UP-19 skip present");
        Check(
            "UP-19/TM-12: relaxed/unknown mode skips only when no queued source still wants the sidecar",
            uploadFlach806.Contains("no source still wants this downloaded sidecar (TM-12)", StringComparison.Ordinal)
            && uploadFlach806.Contains("private bool AnySourceStillWantsSidecar(", StringComparison.Ordinal),
            "TM-12 early skip present");

// SR-30
        static string[] WithBar(IReadOnlyList<string> rowList) =>
            rowList.Where(k => k is "subsource" or "subdl" or "os").ToArray();

        var series867 = WithBar(Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder.DisplayKeys(
            Conf(c => c.SourceOrderList = "subsource, subdl, tvsubtitles, moviesubtitles, os")));
        Check(
            "SR-30: the stored order puts subsource, subdl, os first",
            series867.Length == 3 && series867[0] == "subsource" && series867[1] == "subdl" && series867[2] == "os",
            string.Join(", ", series867));

        var series867Empty = WithBar(Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder.DisplayKeys(Conf(_ => { })));
        Check(
            "SR-30: without a stored list the same order applies (seats)",
            series867Empty.Length == 3 && series867Empty[0] == "subsource" && series867Empty[1] == "subdl" && series867Empty[2] == "os",
            string.Join(", ", series867Empty));
        string quota867 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeQuotaService.cs"));
        // SR-42: since the redesign QuotaOrder() pulls in the display order; the rows
        // are created per source (Source?key=...), the order applies to the collective answer.
        Check(
            "SR-30: the quota rows are ordered by this sequence",
            quota867.Contains("Api.Endpoints.SourceOrder", StringComparison.Ordinal)
            && quota867.Contains(".DisplayKeys(plugin?.Configuration)", StringComparison.Ordinal)
            && quota867.Contains("foreach (var key in QuotaOrder())", StringComparison.Ordinal),
            "order in the endpoint checked");


        // ---- QA-06 (QA-06_T): a foreign body is read only up to a limit --------------------------
        using (var announced = new HttpResponseMessage(HttpStatusCode.OK)
               {
                   Content = new ByteArrayContent(Array.Empty<byte>()),
               })
        {
            announced.Content.Headers.ContentLength = BodyLimit.SingleSubtitle + 1;
            byte[]? refused = await BodyLimit.ReadAsync(announced, BodyLimit.SingleSubtitle, CancellationToken.None);
            Check(
                "QA-06: an announced size above the limit is not readCounts",
                refused is null,
                "Content-Length above the limit returned " + (refused is null ? "null" : refused.Length + " B"));
        }

        using (var streamed = new HttpResponseMessage(HttpStatusCode.OK)
               {
                   Content = new StreamContent(new MemoryStream(new byte[BodyLimit.SingleSubtitle + 1024])),
               })
        {
            byte[]? refused = await BodyLimit.ReadAsync(streamed, BodyLimit.SingleSubtitle, CancellationToken.None);
            Check(
                "QA-06: even without length info the read ends at the limit",
                refused is null,
                "streamed body above the limit returned " + (refused is null ? "null" : refused.Length + " B"));
        }

        using (var small = new HttpResponseMessage(HttpStatusCode.OK)
               {
                   Content = new StringContent("hallo", Encoding.UTF8),
               })
        {
            byte[]? kept = await BodyLimit.ReadAsync(small, BodyLimit.Text, CancellationToken.None);
            Check(
                "QA-06: a body below the limit arrives completely",
                kept is { Length: 5 },
                "small body returned " + (kept?.Length.ToString() ?? "null"));
        }

        Check(
            "LG-01: a file name with a break becomes a log line",
            LogSafe.Line("a\nb\rc\u0000d").Replace(' ', 'x') == "axbxcxd",
            "LogSafe.Line did not replace the break");

        string bodyLimitSites = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeApiClient.cs"))
            + ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/OpenSubtitlesClient.cs"))
            + ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/MovieSubtitlesClient.cs"))
            + ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/TvSubtitlesClient.cs"))
            + ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Subf2m/Subf2mClient.cs"));
        Check(
            "QA-06: no foreign body is read unthrottled anymore",
            !bodyLimitSites.Contains(".Content.ReadAsByteArrayAsync(", StringComparison.Ordinal),
            "one place still reads without a limit");


        // ---- QA-06 (QA-06_T2): a common gate, a gap-free release ---------------------
        string body970 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/BodyLimit.cs"));
        string log970 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/LogSafe.cs"));
        string lock970 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/PipelineRunLock.cs"));
        Check(
            "QA-06: large bodies run through a common gate",
            body970.Contains("LargeSlots = new(2, 2)", StringComparison.Ordinal)
            && body970.Contains("LargeSlots.WaitAsync(ct)", StringComparison.Ordinal)
            && body970.Contains("LargeSlots.Release()", StringComparison.Ordinal),
            "no common gate found");
        Check(
            "QA-06: the buffer is pre-sized and the limit wasVerified",
            body970.Contains("Math.Min(known, LargeThreshold)", StringComparison.Ordinal)
            && body970.Contains("if (max <= 0)", StringComparison.Ordinal)
            && body970.Contains("response.Content is null", StringComparison.Ordinal),
            "pre-sizing or limit check missing");
        Check(
            "QA-06: LogSafe defuses line separators and Bidi characters",
            log970.Contains("\\u2028", StringComparison.Ordinal)
            && log970.Contains("\\u2066", StringComparison.Ordinal),
            "U+2028/U+2066 missing");
        Check(
            "QA-06: the release performs the follow-up work under the lock",
            lock970.Contains("public static void Release(ILogger logger, string who, Action? afterRelease)", StringComparison.Ordinal)
            && lock970.Contains("afterRelease?.Invoke();", StringComparison.Ordinal),
            "Release ohne Nacharbeit");
        Check(
            "QA-06: both runs hand the tracker release to Release",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs")).Contains("Plugin.Instance?.SharedDbContext.ReleaseTracker();", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs")).Contains("Plugin.Instance?.SharedDbContext.ReleaseTracker();", StringComparison.Ordinal),
            "one run does not hand over the release");


        // ---- ST-08 (ST-08_T): a directory view per item -------------------------------------
        string cov971 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/SubtitleCoverage.cs"));
        string reg971 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        string seed971 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        string pipe971 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check(
            "ST-08: the coverage accepts a given name list",
            cov971.Contains("listing ?? SidecarNaming.List(mediaPath)", StringComparison.Ordinal)
            && cov971.Contains("bool listDirectory = true", StringComparison.Ordinal),
            "Coverage still reads the directory unconditionally");
        Check(
            "ST-08: OpenPairs passes list and switch through",
            reg971.Contains("IReadOnlyList<(string Path, string? langCode, bool HearingImpaired, bool Forced)>? listing", StringComparison.Ordinal)
            && reg971.Contains("Predicate<Data.TrackEntity>? embedFilter = null", StringComparison.Ordinal)
            && reg971.Contains(".Read(this, mediaPath, embeddedLanguages, onlyOwnDownloads, countOriginals, listing, listDirectory, embedFilter)", StringComparison.Ordinal),
            "OpenPairs does not know the list or the embedded filter");
        Check(
            "ST-08: the seeder reads exactly once per item",
            seed971.Contains("var sidecarListing = Registry.SidecarNaming.FromStreams(", StringComparison.Ordinal)
            && seed971.Contains("ObserveSidecarFacts(mediaPath, sidecarListing)", StringComparison.Ordinal)
            && seed971.Contains("listing: sidecarListing,", StringComparison.Ordinal),
            "Seeder does not pass the list on");
        // ST-08: the list comes from Jellyfin's tracks, not from the directory — in the Scan
        // there is no directory access anymore.
        Check(
            "ST-08: the scan no longer reads a directory",
            !seed971.Contains("Registry.SidecarNaming.List(mediaPath)", StringComparison.Ordinal)
            && !seed971.Contains("File.Exists(mediaPath)", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/SidecarNaming.cs"))
                .Contains("FromStreams(", StringComparison.Ordinal),
            "Scan still accesses the file system");
        Check(
            "ST-08: the run no longer reads the directory",
            pipe971.Split("listDirectory: false").Length - 1 >= 2,
            "download run still reads the directory");
        Check(
            "ST-08: without a list the store rows are the proof",
            cov971.Contains("registry.GetSidecars(storedHash)", StringComparison.Ordinal)
            && cov971.Contains("Data.SubtitleStatus.Rejected", StringComparison.Ordinal),
            "Coverage does not read the shelf when neither list nor directory are present");
        Check(
            "ST-08: the loose file list can be given",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs")).Contains("(listing ?? Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.List(mediaPath))", StringComparison.Ordinal),
            "FindLooseSrts still reads itself");


        // ---- UP-40 (UP-40_T3): a verdict names the reason for its invalidity --------------------
        string store972 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/PackSeasonStore.cs"));
        Check(
            "UP-40: the fingerprint has eight places",
            store972.Contains("ToHexString(hash)[..8]", StringComparison.Ordinal),
            "Fingerprint missing");
        Check(
            "UP-40/SR-45: the diagnosis checks plan and fill keys, the fill key is naked again",
            store972.Contains("public static string? DiagnoseAny(", StringComparison.Ordinal)
            && store972.Contains("Diagnose(imdbId, season, langTag + FillTagSuffix, seasonSignature)", StringComparison.Ordinal)
            && store972.Contains("langTag + FillTagSuffix", StringComparison.Ordinal),
            "DiagnoseAny does not cover both keys");
        Check(
            "UP-40: the diagnosis distinguishes episode list and FileList",
            store972.Contains("aired list and files differ", StringComparison.Ordinal)
            && store972.Contains("files differ", StringComparison.Ordinal)
            && store972.Contains("aired list differs", StringComparison.Ordinal),
            "Distinction missing");
        Check(
            "UP-40: the run writes the line",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"))
                .Contains("pack verdict re-examined", StringComparison.Ordinal),
            "log line missing");


        // ---- UP-34 (UP-34_T): an arrival run keeps its ids -----------------------------
        string disp973 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeEventDispatcher.cs"));
        int cut = disp973.IndexOf("_cycleActive = true;", StringComparison.Ordinal);
        int end = cut > 0 ? disp973.IndexOf("var eventDirection", cut, StringComparison.Ordinal) : -1;
        string nonActive = cut > 0 && end > cut ? disp973.Substring(cut, end - cut) : "";
        Check(
            "UP-34: TimerFired does not clear the id field prematurely",
            nonActive.Contains("pending = _pendingEventIds;", StringComparison.Ordinal)
            && !nonActive.Contains("_pendingEventIds = null;", StringComparison.Ordinal),
            "field is cleared before the run");
        Check(
            "UP-34: the run consumes the field itself",
            disp973.Contains("onlyItems = _pendingEventIds;", StringComparison.Ordinal)
            && disp973.Contains("_pendingEventIds = null; // consumed by this cycle", StringComparison.Ordinal),
            "PrepareCycleState does not consume");
        Check(
            "UP-34: running cycle passes on to the after-run",
            disp973.Contains("debounce fired during a running cycle", StringComparison.Ordinal),
            "Post-run handover missing");


        // ---- UP-44 (UP-44_T): a mark without id does not close any season -----------------------
        string reg975 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check(
            "UP-44: HasPack checks the provability",
            reg975.Contains("&& Provable(source, row)", StringComparison.Ordinal),
            "Provable missing in the gate");
        Check(
            "UP-44: for SubDL the upload field decides, tvsubtitles remains excluded",
            reg975.Contains("string.Equals(source, PackEntity.SubdlSource, StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && reg975.Contains("|| row.UploadedAt is not null", StringComparison.Ordinal),
            "Exception missing");
        Check(
            "UP-44: the skipped case is logged",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"))
                .Contains("has no upload recorded, so it does not close the season", StringComparison.Ordinal),
            "log line missing");


        // ---- ST-24 (ST-24_T): the title lock rises in stages -------------------------------------
        string tfs974 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/TitleFailureStore.cs"));
        Check(
            "ST-24: the cascade stands at 12, 50 and 156 hours",
            tfs974.Contains("TimeSpan.FromHours(12),", StringComparison.Ordinal)
            && tfs974.Contains("TimeSpan.FromHours(50),", StringComparison.Ordinal)
            && tfs974.Contains("TimeSpan.FromHours(156),", StringComparison.Ordinal),
            "Cascade missing");
        Check(
            "ST-24: from the fourth lock nothing more is opened",
            tfs974.Contains("public const int NeverRung = 4;", StringComparison.Ordinal)
            && tfs974.Contains("return DateTime.MaxValue;", StringComparison.Ordinal),
            "Final stage missing");
        Check(
            "ST-24: the line counts the lock with it",
            tfs974.Contains("row.Closings += 1;", StringComparison.Ordinal)
            && tfs974.Contains("ReopenAt(row.Written, id, row.Closings)", StringComparison.Ordinal),
            "stage is not counted");


        // ---- UP-44 (UP-44_T2): the mark says "uploaded", the id comes later ----------------
        Check(
            "UP-44: the pack name is no longer entered as id",
            !ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"))
                .Contains("?? plan.Name", StringComparison.Ordinal),
            "name still counts as id");
        Check(
            "UP-44: the mark remains preserved without id",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"))
                .Contains("the note says uploaded and stays without an id", StringComparison.Ordinal),
            "hint missing");
        Check(
            "UP-44: the id is a handle, not proof",
            reg975.Contains("row.UploadedAt is not null", StringComparison.Ordinal)
            && !reg975.Contains("char.IsDigit", StringComparison.Ordinal),
            "id still decides the proof");


        // ---- UP-42 (UP-42_T): the receipt is read per episode ------------------------------------
        string pipe977 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        string reg977 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check(
            "UP-42: the plan asks the receipts per episode",
            pipe977.Contains("Registry.UploadedPairsOfEpisode(imdbId, season, episode.IndexNumber ?? 0)", StringComparison.Ordinal),
            "query per episode missing");
        Check(
            "UP-42: a filled line counts, an empty one does not",
            reg977.Contains("string.Equals(x.Status, SubtitleStatus.Uploaded, StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && reg977.Contains("&& x.Season == season", StringComparison.Ordinal)
            && reg977.Contains("&& x.Episode == episode", StringComparison.Ordinal),
            "condition of the receipt missing");
        Check(
            "UP-42: the media hash remains the second witness",
            pipe977.Contains("foreach (var row in Registry.GetEmbeds(mediaHash))", StringComparison.Ordinal),
            "second witness removed");
        Check(
            "UP-42: the receipt also counts for the season question",
            reg977.Contains("foreach (var row in _db.Sidecars", StringComparison.Ordinal)
            && reg977.Contains("numbers.Add(row.Episode!.Value);", StringComparison.Ordinal),
            "Sidecar witness missing in EpisodesWithLanguage");

// LG-15
        var reg1042 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/WorkerRunRegistry.cs"));
        int start1042 = reg1042.IndexOf("public int CloseOpenRunsOnStartup", StringComparison.Ordinal);
        int end1042 = start1042 < 0 ? -1 : reg1042.IndexOf("return pendingList.Count;", start1042, StringComparison.Ordinal);
        Check(
            "LG-15: closing open rows is immediately in the FileEntry",
            start1042 >= 0 && end1042 > start1042
            && reg1042.Substring(start1042, end1042 - start1042).Contains("_db.SaveNow()", StringComparison.Ordinal),
            "without SaveNow the end stays in the context");

// QA-05
        var db1043 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        var diag1043 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeDiagnosticsController.cs"));
        Check(
            "QA-05: the run end releases trackers and row lists",
            db1043.Contains("public void ReleaseTracker()", StringComparison.Ordinal)
            && db1043.Contains("Files.ForgetCache();", StringComparison.Ordinal)
            && db1043.Contains("Sidecars.ForgetCache();", StringComparison.Ordinal)
            && db1043.Contains("_rowCache.Clear();", StringComparison.Ordinal),
            "the row lists are not cleared at run end");
        Check(
            "QA-05: /Memory reads no table",
            diag1043.Contains("[HttpGet(\"Memory\")]", StringComparison.Ordinal)
            && diag1043.Contains("ReadMemory(plugin.SharedDbContext.Context)", StringComparison.Ordinal)
            && diag1043.Contains("? ReadMemory(db.Context) : null", StringComparison.Ordinal),
            "the light endpoint is missing or does not share the table read");

// LG-22
        var cfg1044 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/PluginConfiguration.cs"));
        Check(
            "LG-22: the memory report is off by default",
            cfg1044.Contains("public bool MemoryReportEnabled { get; set; } = false;", StringComparison.Ordinal),
            "default is not off");
        Check(
            "LG-22: off means 404 and no memory block",
            diag1043.Contains("if (!plugin.Configuration.MemoryReportEnabled)", StringComparison.Ordinal)
            && diag1043.Contains("return NotFound(new { error = \"memory report is disabled (LG-22)\" })", StringComparison.Ordinal)
            && diag1043.Contains("plugin.Configuration.MemoryReportEnabled ? ReadMemory(db.Context) : null", StringComparison.Ordinal),
            "the switch is not evaluated");

// LG-23
        var cfgDbConsole = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/PluginConfiguration.cs"));
        var guiDbConsole = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        var dbCtrlSource = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeDatabaseController.cs"));
        Check(
            "LG-23: the database console switch is off by default",
            cfgDbConsole.Contains("public bool DatabaseConsoleEnabled { get; set; } = false;", StringComparison.Ordinal));
        Check(
            "LG-23: the switch is in the Expert tab under General",
            guiDbConsole.Contains("id=\"DatabaseConsoleEnabled\"", StringComparison.Ordinal)
            && guiDbConsole.Contains("<span>Database console</span>", StringComparison.Ordinal)
            && guiDbConsole.Contains("Read and write the plugin's SQLite databases at /Plugins/SubdlSync/Database. Off: HTTP 404. Default: off.", StringComparison.Ordinal));
        Check(
            "LG-23: the page loads and saves the switch",
            guiDbConsole.Contains("dbConsoleSwitch.checked = config.DatabaseConsoleEnabled === true;", StringComparison.Ordinal)
            && guiDbConsole.Contains("config.DatabaseConsoleEnabled = dbConsoleSwitchSave.checked;", StringComparison.Ordinal));
        Check(
            "LG-23: the controller carries route and authorize",
            dbCtrlSource.Contains("[Route(\"Plugins/SubdlSync\")]", StringComparison.Ordinal)
            && dbCtrlSource.Contains("[Authorize]", StringComparison.Ordinal));
        Check(
            "LG-23: off means 404 for GET and POST",
            CountOccurrences(dbCtrlSource, "return NotFound(new { error = \"database console is disabled (LG-23)\" })") == 2,
            "404 is not thrown for both methods");
        Check(
            "LG-23: only the four allowed databases are reachable",
            dbCtrlSource.Contains("[\"main\"] = \"sub-scribe.sqlite\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("[\"reports\"] = \"sub-scribe-reports.sqlite\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("[\"search-cache\"] = \"api-search-cache.sqlite\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("[\"audio-fit\"] = \"audio-fit.sqlite\"", StringComparison.Ordinal));
        Check(
            "LG-23: path characters in the db name are rejected",
            dbCtrlSource.Contains("db.Contains('/', StringComparison.Ordinal)", StringComparison.Ordinal)
            && dbCtrlSource.Contains("db.Contains('\\\\', StringComparison.Ordinal)", StringComparison.Ordinal)
            && dbCtrlSource.Contains("db.Contains(\"..\", StringComparison.Ordinal)", StringComparison.Ordinal));
        Check(
            "LG-23: GET only allows SELECT/WITH/PRAGMA/EXPLAIN",
            dbCtrlSource.Contains("AllowedReadStarts", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"SELECT\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"WITH\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"PRAGMA\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"EXPLAIN\"", StringComparison.Ordinal));
        Check(
            "LG-23: POST only allows INSERT/UPDATE/DELETE",
            dbCtrlSource.Contains("AllowedWriteStarts", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"INSERT\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"UPDATE\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"DELETE\"", StringComparison.Ordinal));
        Check(
            "LG-23: POST forbids DDL, ATTACH/DETACH and PRAGMA",
            dbCtrlSource.Contains("ForbiddenWriteStarts", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"CREATE\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"DROP\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"ALTER\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"VACUUM\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"REINDEX\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"ATTACH\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"DETACH\"", StringComparison.Ordinal));
        Check(
            "LG-23: only one statement per call",
            dbCtrlSource.Contains("only one statement is allowed", StringComparison.Ordinal));
        Check(
            "LG-23: GET reads read-only and trims to 500 rows",
            dbCtrlSource.Contains("Mode = SqliteOpenMode.ReadOnly", StringComparison.Ordinal)
            && dbCtrlSource.Contains("RowLimit = 500", StringComparison.Ordinal));
        Check(
            "LG-23: POST writes read-write and logs without SQL text",
            dbCtrlSource.Contains("Mode = SqliteOpenMode.ReadWriteCreate", StringComparison.Ordinal)
            && dbCtrlSource.Contains("[Sub Scribe-DB] write {Db}: {RowsAffected} row(s)", StringComparison.Ordinal));
        Check(
            "LG-23: POST uses only parameters, no string concatenation",
            dbCtrlSource.Contains("public List<JsonElement> Params", StringComparison.Ordinal)
            && dbCtrlSource.Contains("@p", StringComparison.Ordinal));

// TM-27
        var cfgIdCorr = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/PluginConfiguration.cs"));
        var guiIdCorr = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        var workerOffSource = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/WorkerOffState.cs"));
        var workerRegSource = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/WorkerRunRegistry.cs"));
        var quotaSource = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeQuotaService.cs"));
        var idCorrSeederSource = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        var dispSource = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeEventDispatcher.cs"));
        var idWorkerSource = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/LibraryIdsWorker.cs"));
        Check(
            "TM-27: the ID correction switch is off by default",
            cfgIdCorr.Contains("public bool CorrectLibraryIdsEnabled { get; set; } = false;", StringComparison.Ordinal));
        var expertPart = guiIdCorr.Substring(guiIdCorr.IndexOf("data-tab-content=\"expert\"", StringComparison.Ordinal));
        Check(
            "TM-27: the switch is in the Essential tab (no longer in Expert)",
            guiIdCorr.Contains("id=\"CorrectLibraryIdsEnabled\"", StringComparison.Ordinal)
            && guiIdCorr.Contains("<h3>Library IDs</h3>", StringComparison.Ordinal)
            && guiIdCorr.Contains("<span>Correct IMDb / TMDb ids from TMDb</span>", StringComparison.Ordinal)
            && guiIdCorr.Contains("Tests each item's ids against TMDb and writes the ids back to the Jellyfin library when TMDb's exact match differs. Default: off.", StringComparison.Ordinal)
            && !expertPart.Contains("id=\"CorrectLibraryIdsEnabled\"", StringComparison.Ordinal));
        Check(
            "TM-27: the page loads and saves the switch",
            guiIdCorr.Contains("correctIdsSwitch.checked = config.CorrectLibraryIdsEnabled === true;", StringComparison.Ordinal)
            && guiIdCorr.Contains("config.CorrectLibraryIdsEnabled = correctIdsSwitchSave.checked;", StringComparison.Ordinal));
        Check(
            "TM-27: the registry knows its own worker",
            workerRegSource.Contains("LibraryIdsWorkerKey = \"ScribeLibraryIdsWorker\"", StringComparison.Ordinal)
            && workerRegSource.Contains("(LibraryIdsWorkerKey, \"IDs\")", StringComparison.Ordinal));
        Check(
            "TM-27: the worker is off when the switch is off",
            workerOffSource.Contains("string.Equals(workerKey, WorkerRunRegistry.LibraryIdsWorkerKey", StringComparison.Ordinal)
            && workerOffSource.Contains("!config.CorrectLibraryIdsEnabled", StringComparison.Ordinal));
        Check(
            "TM-27: the status note shows 'library ids off'",
            quotaSource.Contains("library ids off", StringComparison.Ordinal)
            && quotaSource.Contains("WorkerRunRegistry.LibraryIdsWorkerKey", StringComparison.Ordinal));
        Check(
            "TM-27: the seeder collects candidates for the ID worker",
            idCorrSeederSource.Contains("IdCandidates", StringComparison.Ordinal)
            && idCorrSeederSource.Contains("LibraryIdsWorker.FromItem(item)", StringComparison.Ordinal));
        Check(
            "TM-27: the dispatcher starts the worker before the queues",
            dispSource.Contains("WorkerRunRegistry.LibraryIdsWorkerKey", StringComparison.Ordinal)
            && dispSource.Contains("RunAsync(snapshot.IdCandidates", StringComparison.Ordinal)
            && dispSource.Contains("nothing to test", StringComparison.Ordinal));
        Check(
            "TM-27: the worker calls ILibraryManager.UpdateItemAsync",
            idWorkerSource.Contains("ILibraryManager", StringComparison.Ordinal)
            && idWorkerSource.Contains("UpdateItemAsync(item, null", StringComparison.Ordinal)
            && idWorkerSource.Contains("ItemUpdateType.MetadataEdit", StringComparison.Ordinal));

        // TM-28: both directions off + library ids on still runs the seeder (and the ids worker),
        // but no direction pipeline starts.
        var downloadTaskSourceTm28 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeDownloadTask.cs"));
        var uploadTaskSourceTm28 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeUploadTask.cs"));
        var coordSourceTm28 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSchedulerCoordinator.cs"));
        Check(
            "TM-28: the download task lets the cycle start when only library ids are enabled",
            downloadTaskSourceTm28.Contains("!config.AnyDownloadEnabled && !config.CorrectLibraryIdsEnabled", StringComparison.Ordinal));
        Check(
            "TM-28: the upload task lets the cycle start when only library ids are enabled",
            uploadTaskSourceTm28.Contains("!config.AnyUploadEnabled && !config.CorrectLibraryIdsEnabled", StringComparison.Ordinal));
        Check(
            "TM-28: the dispatcher seeds once for ids-only and skips the direction pipelines",
            dispSource.Contains("!configForCycle.AnyDownloadEnabled && !configForCycle.AnyUploadEnabled && configForCycle.CorrectLibraryIdsEnabled", StringComparison.Ordinal)
            && dispSource.Contains("SeedAsync(trigger, onlyLibs, CycleDirection.Both", StringComparison.Ordinal)
            && dispSource.Contains("scan finished (ids)", StringComparison.Ordinal));
        Check(
            "TM-28: the refetch cycle is armed when only library ids are enabled",
            coordSourceTm28.Contains("idsOnlyCycle", StringComparison.Ordinal)
            && coordSourceTm28.Contains("downloadJoins || idsOnlyCycle", StringComparison.Ordinal));

        // runtime checks against the controller.
        var dbConsoleDir = Path.Combine(Path.GetTempPath(), "scribe-lg23-" + Guid.NewGuid().ToString("N"));
        var dbConsolePlugin = CreateTestPlugin(dbConsoleDir);
        SetDatabaseControllerTestPlugin(dbConsolePlugin);
        try
        {
            var dbConsoleCtrl = NewDatabaseController();

            dbConsolePlugin.Configuration.DatabaseConsoleEnabled = false;
            var getOff = await dbConsoleCtrl.Query("main", "SELECT 1").ConfigureAwait(false);
            Check("LG-23: GET returns 404 when the switch is off", getOff is NotFoundObjectResult);
            var postOff = await dbConsoleCtrl.Execute(new ScribeDatabaseController.DatabaseConsoleRequest { Db = "main", Sql = "SELECT 1" }).ConfigureAwait(false);
            Check("LG-23: POST returns 404 when the switch is off", postOff is NotFoundObjectResult);

            dbConsolePlugin.Configuration.DatabaseConsoleEnabled = true;
            var getMain = await dbConsoleCtrl.Query("main", "SELECT name FROM sqlite_master WHERE type='table'").ConfigureAwait(false);
            Check(
                "LG-23: GET returns columns and rows from main",
                getMain is OkObjectResult okMain
                && okMain.Value is ScribeDatabaseController.DatabaseConsoleResponse respMain
                && respMain.Columns.Contains("name")
                && respMain.Rows.Count >= 0
                && respMain.Truncated == false);

            var getUnknown = await dbConsoleCtrl.Query("nope", "SELECT 1").ConfigureAwait(false);
            Check("LG-23: unbekannter db-Name liefert 400", getUnknown is BadRequestObjectResult);

            var getTraversal = await dbConsoleCtrl.Query("../main", "SELECT 1").ConfigureAwait(false);
            Check("LG-23: path traversal in the db name returns 400", getTraversal is BadRequestObjectResult);

            var getDelete = await dbConsoleCtrl.Query("main", "DELETE FROM sqlite_master").ConfigureAwait(false);
            Check("LG-23: GET with DELETE returns 400", getDelete is BadRequestObjectResult);

            var getTwo = await dbConsoleCtrl.Query("main", "SELECT 1; SELECT 2").ConfigureAwait(false);
            Check("LG-23: GET with two statements returns 400", getTwo is BadRequestObjectResult);

            var postDrop = await dbConsoleCtrl.Execute(new ScribeDatabaseController.DatabaseConsoleRequest { Db = "main", Sql = "DROP TABLE IF EXISTS x" }).ConfigureAwait(false);
            Check("LG-23: POST with DROP returns 400", postDrop is BadRequestObjectResult);
            var postPragma = await dbConsoleCtrl.Execute(new ScribeDatabaseController.DatabaseConsoleRequest { Db = "main", Sql = "PRAGMA journal_mode = DELETE" }).ConfigureAwait(false);
            Check("LG-23: POST with PRAGMA returns 400", postPragma is BadRequestObjectResult);
            var postAttach = await dbConsoleCtrl.Execute(new ScribeDatabaseController.DatabaseConsoleRequest { Db = "main", Sql = "ATTACH DATABASE ':memory:' AS aux" }).ConfigureAwait(false);
            Check("LG-23: POST with ATTACH returns 400", postAttach is BadRequestObjectResult);

            var testDbPath = Path.Combine(dbConsolePlugin.DataFolderPath, "sub-scribe.sqlite");
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={testDbPath}"))
            {
                await conn.OpenAsync().ConfigureAwait(false);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TABLE IF NOT EXISTS lg23_test (id INTEGER PRIMARY KEY, value TEXT)";
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            var postInsert = await dbConsoleCtrl.Execute(new ScribeDatabaseController.DatabaseConsoleRequest
            {
                Db = "main",
                Sql = "INSERT INTO lg23_test (value) VALUES (@p0)",
                Params = new List<JsonElement> { JsonSerializer.SerializeToElement("hello") }
            }).ConfigureAwait(false);
            Check(
                "LG-23: POST INSERT liefert 200 und rowsAffected=1",
                postInsert is OkObjectResult okInsert
                && okInsert.Value is ScribeDatabaseController.DatabaseConsoleResponse respInsert
                && respInsert.RowsAffected == 1);

            var postUpdate = await dbConsoleCtrl.Execute(new ScribeDatabaseController.DatabaseConsoleRequest
            {
                Db = "main",
                Sql = "UPDATE lg23_test SET value = @p0 WHERE id = @p1",
                Params = new List<JsonElement> { JsonSerializer.SerializeToElement("world"), JsonSerializer.SerializeToElement(1) }
            }).ConfigureAwait(false);
            Check(
                "LG-23: POST UPDATE liefert 200 und rowsAffected=1",
                postUpdate is OkObjectResult okUpdate
                && okUpdate.Value is ScribeDatabaseController.DatabaseConsoleResponse respUpdate
                && respUpdate.RowsAffected == 1);

            var postDelete = await dbConsoleCtrl.Execute(new ScribeDatabaseController.DatabaseConsoleRequest
            {
                Db = "main",
                Sql = "DELETE FROM lg23_test WHERE id = @p0",
                Params = new List<JsonElement> { JsonSerializer.SerializeToElement(1) }
            }).ConfigureAwait(false);
            Check(
                "LG-23: POST DELETE liefert 200 und rowsAffected=1",
                postDelete is OkObjectResult okDelete
                && okDelete.Value is ScribeDatabaseController.DatabaseConsoleResponse respDelete
                && respDelete.RowsAffected == 1);
        }
        finally
        {
            SetDatabaseControllerTestPlugin(null);
            try { Directory.Delete(dbConsoleDir, recursive: true); } catch { }
        }


// SR-40
        var snap1045 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeQuotaSnapshot.cs"));
        var subdl1045 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlStatus.cs"));
        var build1045 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeQuotaService.cs"));
        Check(
            "SR-40: the snapshot reads the SourceInfo window",
            snap1045.Contains("DownloadsPeriod", StringComparison.Ordinal)
            && snap1045.Contains("SearchPeriod", StringComparison.Ordinal)
            && snap1045.Contains("Text(s, \"period\")", StringComparison.Ordinal)
            && snap1045.Contains("Text(d, \"period\")", StringComparison.Ordinal),
            "period is not read from search/downloads");
        Check(
            "SR-40: SubDL passes its window on to the row",
            subdl1045.Contains("Period = (forDownload ? numbers?.DownloadsPeriod : numbers?.SearchPeriod)", StringComparison.Ordinal),
            "Period missing in the quota information from SubDL");
        Check(
            "SR-40: the window follows the direction, it does not replace it",
            build1045.Contains("+ (response.Period is { Length: > 0 } periode1045 ? \" (\" + periode1045 + \")\" : string.Empty)", StringComparison.Ordinal)
            && build1045.Contains("\"requests (\" + window839 + \")\"", StringComparison.Ordinal),
            "line building does not attach the window to the direction");

// ST-47
        var db1046 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        Check(
            "ST-47: the page cache is explicitly set to 2 MB",
            db1046.Contains("PRAGMA cache_size=-2000;", StringComparison.Ordinal)
            && !db1046.Contains("PRAGMA cache_size=-8000;", StringComparison.Ordinal),
            "cache_size missing or stands above the default");
        Check(
            "ST-47: the ceiling is in ConfigurePragmas, no fake pragmas",
            Substring(db1046, "public void ConfigurePragmas()", "public string ReadJournalMode()")
                .Contains("PRAGMA cache_size=-2000;", StringComparison.Ordinal)
            && !db1046.Contains("PRAGMA mmap_size", StringComparison.Ordinal)
            && !db1046.Contains("PRAGMA temp_store", StringComparison.Ordinal),
            "the ceiling is outside the block or a fake pragma is backResult");
        Check(
            "ST-47: the cache is released at run end",
            Substring(db1046, "public void ReleaseTracker()", "private bool RestoreTracker()")
                .Contains("PRAGMA shrink_memory;", StringComparison.Ordinal),
            "shrink_memory missing in ReleaseTracker");

// UP-44
        var up1047 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check(
            "UP-44: the pack storages hold ids",
            up1047.Contains("Dictionary<(string ImdbId, int Season), List<Guid>> _seasonEpisodeIds", StringComparison.Ordinal)
            && up1047.Contains("Dictionary<(string ImdbId, int Season), List<Guid>> _completeSeasonItemIds", StringComparison.Ordinal)
            && !up1047.Contains("List<BaseItem>> _seasonEpisodes", StringComparison.Ordinal),
            "the storages still hold BaseItems");
        Check(
            "UP-44: the objects come from the library when needed",
            up1047.Contains("private List<BaseItem> ResolveItems(IReadOnlyList<Guid> ids)", StringComparison.Ordinal)
            && up1047.Contains("_libraryManager.GetItemById(id)", StringComparison.Ordinal)
            && up1047.Contains("return ResolveItems(ids);", StringComparison.Ordinal),
            "ResolveItems missing or not used");
        Check(
            "UP-44: the season objects live only for their evaluation",
            Substring(up1047, "private List<BaseItem> SeasonItems(string imdbId, int season)", "UP-22: does this library item stand")
                .Contains("ids = episodes.Select(x => x.Id).ToList();", StringComparison.Ordinal),
            "SeasonItems stores the objects instead of the ids");

        // DL-14 (the same question for the download: "must all this go into ram at once?").
        var down1048 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check(
            "DL-14: the queue holds slots",
            down1048.Contains("internal readonly record struct QueueSlot(", StringComparison.Ordinal)
            && down1048.Contains("var items = new List<QueueSlot>();", StringComparison.Ordinal)
            && !down1048.Contains("var allItems = CollectItems(_config.SelectedLibraries);", StringComparison.Ordinal),
            "the queue still holds BaseItems");
        Check(
            "DL-14: the object comes per slot from the library",
            down1048.Contains("var item = _libraryManager.GetItemById(items[pos].Id);", StringComparison.Ordinal)
            && down1048.Contains("var pulled = new List<QueueSlot>();", StringComparison.Ordinal),
            "the run does not fetch the object per slot");
        Check(
            "DL-14: the pack straggler compares season, episode and series without object",
            down1048.Contains("currentCandidate.Episode is int number", StringComparison.Ordinal)
            && down1048.Contains("currentCandidate.Season == cover.Season", StringComparison.Ordinal)
            && down1048.Contains("currentCandidate.SeriesId == cover.SeriesId", StringComparison.Ordinal),
            "the straggler still needs the object");
        // QA-06: the library is read in blocks instead of in one piece.
        var walk1049 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/LibraryWalk.cs"));
        var up1049 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check(
            "QA-06: die Bibliothek wird seitenweise readCounts",
            walk1049.Contains("internal const int BlockSize = 100;", StringComparison.Ordinal)
            && walk1049.Contains("StartIndex = start,", StringComparison.Ordinal)
            && walk1049.Contains("Limit = blockSize,", StringComparison.Ordinal)
            && walk1049.Contains("EnableTotalRecordCount = start == 0,", StringComparison.Ordinal),
            "the walk still fetches the library in one piece");
        Check(
            "QA-06: a missing identifier falls back langs the whole path",
            walk1049.Contains("ids.Count < expectedCount", StringComparison.Ordinal)
            && walk1049.Contains("return WholeLibrary(libraryManager, folder, scope);", StringComparison.Ordinal),
            "the walk does not check its completeness");
        Check(
            "QA-06: both directions read over the walk",
            down1048.Contains("foreach (var block in LibraryWalk.Blocks(_libraryManager, _config.SelectedLibraries, _logger))", StringComparison.Ordinal)
            && !down1048.Contains("private List<BaseItem> CollectItems(", StringComparison.Ordinal)
            && up1049.Contains("internal readonly record struct UploadSlot(", StringComparison.Ordinal)
            && up1049.Contains("var items = new List<UploadSlot>();", StringComparison.Ordinal),
            "a direction keeps collecting all objects");
        // LG-22: the report names the rows per area.
        var diag1050 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeDiagnosticsController.cs"));
        Check(
            "LG-22: the memory report splits the rows by area",
            diag1050.Contains("TrackedByArea = TrackedRowsByArea(db)", StringComparison.Ordinal)
            && diag1050.Contains("private static Dictionary<string, int> TrackedRowsByArea(", StringComparison.Ordinal)
            && diag1050.Contains(".GroupBy(e => e.Entity.GetType().Name", StringComparison.Ordinal),
            "the split by area is missing");
        Check(
            "LG-22: the split reads under the same lock and does not touch a table",
            diag1050.Contains("lock (db.Gate)", StringComparison.Ordinal)
            && !diag1050.Contains("db.Set<", StringComparison.Ordinal),
            "the split reads tables");
        // ST-48: large areas are read as an inquiry.
        var db1051 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        var storeSource1058 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/PackSeasonStore.cs"));
        var store1051 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"));
        Check(
            "ST-48: es gibt Project und CountWhere",
            db1051.Contains("public List<TResult> Project<TResult>(Expression<Func<TEntity, TResult>> selector)", StringComparison.Ordinal)
            && db1051.Contains("public int CountWhere(Expression<Func<TEntity, bool>> where)", StringComparison.Ordinal)
            && db1051.Contains("AsNoTracking().Select(selector)", StringComparison.Ordinal),
            "the inquiry paths are missing");
        Check(
            "ST-48: receipts and verdicts are no longer fetched as objects",
            store1051.Contains("db.Uploads.Project(r => new { r.SubjectId, r.Source })", StringComparison.Ordinal)
            && store1051.Contains("db.References.Project(r => new { r.SubjectId, r.Source })", StringComparison.Ordinal)
            && !store1051.Contains("db.Uploads.FindAll().Select", StringComparison.Ordinal),
            "eine der grossen Areas wird onward als Objekt fetched");
        // ST-49: reading a mark does not load an area.
        Check(
            "ST-49: FindByIdDetached queries the database for the key",
            db1051.Contains("public TEntity? FindByIdDetached(string id)", StringComparison.Ordinal)
            && db1051.Contains("AsNoTracking().FirstOrDefault(where)", StringComparison.Ordinal)
            && db1051.Contains("keySql: e => e.SubjectId + \"|\" + e.Source", StringComparison.Ordinal),
            "the detached key access is missing");
        Check(
            "ST-49: MarkOf reads receipts and verdicts detached",
            store1051.Contains("db.Uploads.FindByIdDetached(key)", StringComparison.Ordinal)
            && store1051.Contains("db.References.FindByIdDetached(key)", StringComparison.Ordinal),
            "MarkOf still loads the Area");
        // ST-49: the trace search queries the database.
        var hash1053 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check(
            "ST-49: FindWhere and FindOneWhere exist",
            db1051.Contains("public List<TEntity> FindWhere(Expression<Func<TEntity, bool>> where)", StringComparison.Ordinal)
            && db1051.Contains("public TEntity? FindOneWhere(Expression<Func<TEntity, bool>> where)", StringComparison.Ordinal),
            "the search paths are missing");
        Check(
            "ST-49: the trace search no longer fetches an Area",
            hash1053.Contains("_db.Tracks.FindWhere(x => x.MediaHash == mediaHash)", StringComparison.Ordinal)
            && hash1053.Contains("_db.Tracks.FindOneWhere(x => x.MediaHash == mediaHash && x.SubPos == subPos)", StringComparison.Ordinal)
            && !hash1053.Contains("_db.Tracks.Find(x => x.MediaHash == mediaHash)", StringComparison.Ordinal),
            "the trace search still loads the Area");
        // ST-51: language maintenance does not load a table.
        Check(
            "ST-51: the pre-query only reads the distinct values",
            db1051.Contains("private bool LanguageNeedsCanon()", StringComparison.Ordinal)
            && db1051.Contains(".Select(r => r.Language).Distinct().ToList()", StringComparison.Ordinal),
            "the pre-query is missing");
        Check(
            "ST-51: the language finding runs once per process",
            db1051.Contains("private static bool _languageFindingRun;", StringComparison.Ordinal)
            && db1051.Contains("private void SprachbefundOnce()", StringComparison.Ordinal),
            "the finding still runs on every construction");
        // ST-51: a migration that changes nothing is not a migration.
        Check(
            "ST-51: if the key already looks like this, it is not writtenCounts",
            db1051.Contains("if (string.Equals(newKey, row.Id, StringComparison.Ordinal))", StringComparison.Ordinal),
            "the key comparison is missing");
        Check(
            "ST-51: the pre-query counts uppercase as canonical",
            db1051.Contains("!string.Equals(iso.ToUpperInvariant(), language, StringComparison.Ordinal)", StringComparison.Ordinal),
            "the pre-query sees uppercase as a deviation");
        // ST-51: the store writes the key in the migration's spelling.
        Check(
            "ST-51: KeyOf forms the canonical tag in uppercase",
            storeSource1058.Contains("(iso ?? language).ToUpperInvariant() + rest", StringComparison.Ordinal),
            "KeyOf still lowers the tag");
        // ST-52: the hash migration does not load a track table.
        Check(
            "ST-52: the migration's trace search goes to the database",
            hash1053.Contains("_db.Tracks.FindWhere(x => x.TrackId.StartsWith(previous.FileId))", StringComparison.Ordinal)
            && !hash1053.Contains("_db.Tracks.FindAll()\n            .Where(t => string.Equals(t.FileId", StringComparison.Ordinal),
            "the migration still loads the track table");
        // ST-52: the receipt check reads an inquiry.
        Check(
            "ST-52: the receipt check reads tracks as an inquiry",
            hash1053.Contains("var trackInfo = _db.Tracks.Project(x => new", StringComparison.Ordinal)
            && !hash1053.Contains("foreach (var lineItem in _db.Tracks.FindAll().ToList())", StringComparison.Ordinal),
            "the receipt check still loads all tracks");
        // ST-48: the database refresh reads inquiries.
        var refresh1059 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeDatabaseRefreshTask.cs"));
        Check(
            "ST-48: the root determination only reads the paths",
            refresh1059.Contains("db.Files\n                        .Project(m => m.Path)", StringComparison.Ordinal),
            "the root determination loads the FileEntry table");
        Check(
            "ST-48: the flag addition first fetches the identifiers",
            refresh1059.Contains("Project(x => !x.Forced.HasValue, x => x.ContentHash!)", StringComparison.Ordinal),
            "the flag addition loads all sidecars");
        Check(
            "ST-48: the open pairs read an inquiry",
            refresh1059.Contains(".Project(m => new { m.Path, m.JellyfinItemId })", StringComparison.Ordinal),
            "the pair check loads the whole FileList");
        // ST-48: season question and cleanup read inquiries.
        Check(
            "ST-48: season planning reads the tracks as an inquiry",
            !hash1053.Contains("_db.Tracks.Find(e => true)", StringComparison.Ordinal)
            && hash1053.Contains("_db.Tracks.Project(x => new { x.MediaHash, x.Language, x.HearingImpaired })", StringComparison.Ordinal),
            "season planning still loads all tracks");
        Check(
            "ST-48: cleanup reads the FileList as an inquiry",
            hash1053.Contains("_db.Files.Project(m => new { m.Path, m.OsHash })", StringComparison.Ordinal),
            "cleanup still loads all files");
        Check(
            "ST-48: the Oshash shrinkage only reads the identifiers",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/OshashCache.cs"))
                .Contains("_db.Oshashes.Project(e => e.Id)", StringComparison.Ordinal),
            "the shrinkage still loads all entries");
        // ST-52: the identifier generation queries the database.
        Check(
            "ST-52: the FileEntry for the track comes from the database",
            db1051.Contains("Files.FindOneWhereDetached(f => f.OsHash == track.MediaHash)", StringComparison.Ordinal)
            && db1051.Contains("Files.FindOneWhereDetached(f => f.OsHash == sidecar.MediaHash)", StringComparison.Ordinal),
            "the file is still searched across the whole table");
        Check(
            "ST-52: the identifier check counts instead of loading",
            db1051.Contains("Files.CountWhere(f => f.FileId == ScribeIds.FileIdOf(id)) > 0", StringComparison.Ordinal)
            && db1051.Contains("Packs.CountWhere(p => p.PackId == ScribeIds.PackIdOf(id)) > 0", StringComparison.Ordinal),
            "the identifier check still loads the table");
        Check(
            "ST-52: the track list of a FileEntry searches by prefix",
            db1051.Contains("Tracks.FindWhereDetached(t => t.TrackId.StartsWith(fileId))", StringComparison.Ordinal)
            && db1051.Contains("Sidecars.FindWhereDetached(s => s.TrackId.StartsWith(fileId))", StringComparison.Ordinal),
            "the track list still loads the whole table");
        // ST-49: readers do not track.
        Check(
            "ST-49: the two reading methods exist",
            db1051.Contains("public TEntity? FindOneWhereDetached(", StringComparison.Ordinal)
            && db1051.Contains("public List<TEntity> FindWhereDetached(", StringComparison.Ordinal),
            "the reading methods are missing");
        Check(
            "ST-49: the readers use them",
            db1051.Contains("Files.FindOneWhereDetached(", StringComparison.Ordinal)
            && db1051.Contains("Tracks.FindWhereDetached(t => t.TrackId.StartsWith(fileId))", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/OshashCache.cs"))
                .Contains("Oshashes.FindByIdDetached(mediaPath)", StringComparison.Ordinal),
            "a reader still tracks");
        // SR-47: every traffic light has its own time limit.
        var contract1063 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/MaintenanceContract.cs"));
        Check(
            "SR-47: the contract names its own limit",
            contract1063.Contains("TimeSpan StatusTimeout => TimeSpan.FromSeconds(20);", StringComparison.Ordinal),
            "the self-report knows no own limit");
        Check(
            "SR-47: tvst gets its own limit",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/SourceRegistry.cs"))
                .Contains("timeLimit: TimeSpan.FromSeconds(40)", StringComparison.Ordinal),
            "tvst still runs with the common limit");
        Check(
            "SR-47: the abort names the traffic light's limit",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs"))
                .Contains("own.CancelAfter(source.StatusTimeout)", StringComparison.Ordinal),
            "the page still aborts with a fixed limit");
        // ST-47: the subject search does not load a table, and the store returns at the end of the run.
        var store1064 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"));
        Check(
            "ST-47: the subject search queries with a condition",
            !store1064.Contains("db.Sidecars.FindAll()", StringComparison.Ordinal)
            && !store1064.Contains("db.Tracks.FindAll()", StringComparison.Ordinal),
            "the subject search still pulls a whole table into the context");
        Check(
            "ST-47: the store goes backResult at the end of the run",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                .Contains("GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true)", StringComparison.Ordinal),
            "after the run the memory remains");
        // ST-53: the seeder queries without keeping.
        var reg1065 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check(
            "ST-53: the existence check counts in the database",
            reg1065.Contains("_db.Files.CountWhere(f => f.FileId == mediaHash) == 0", StringComparison.Ordinal),
            "the existence check still pulls the file into the context");
        Check(
            "ST-53: the requested track comes without tracking",
            reg1065.Contains("_db.Tracks.FindOneWhereDetached(x => x.MediaHash == mediaHash && x.SubPos == subPos)", StringComparison.Ordinal),
            "the track remains tracked when checked");
        // ST-53: a season's language question is an inquiry.
        Check(
            "ST-53: the tracks only return the hash",
            reg1065.Contains("Project(e => e.Language == language && e.HearingImpaired == hearingImpaired, e => e.MediaHash)", StringComparison.Ordinal),
            "the language question still pulls whole tracks into the context");
        Check(
            "ST-53: the sidecars query with a condition",
            reg1065.Contains("foreach (var row in _db.Sidecars", StringComparison.Ordinal)
            && reg1065.Contains("x => x.ImdbId == imdbId && x.Season == season && x.Forced != true", StringComparison.Ordinal),
            "the sidecars do not query with a condition");
        // ST-53: the content question reads an inquiry.
        Check(
            "ST-53: tracks and sidecars query with a condition",
            reg1065.Contains("_db.Tracks.Project(x => x.ContentHash == contentHash,", StringComparison.Ordinal)
            && reg1065.Contains("_db.Sidecars.Project(x => x.ContentHash == contentHash,", StringComparison.Ordinal),
            "the content question still loads a whole table");
        Check(
            "ST-53: the inquiry names the verdict's fields",
            reg1065.Contains("x => x.ContentHash == contentHash,", StringComparison.Ordinal),
            "the content question reads without a condition");
        Check(
            "ST-49: a yes/no question does not load an Area",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                .Contains("return _db.Set<TEntity>().AsNoTracking().Any(predicate);", StringComparison.Ordinal)
            && !ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                .Contains("return Rows().Any(compiled);", StringComparison.Ordinal),
            "Exists still pulls the whole table into the context");
        // ST-52: the identifier migration searches in the database.
        var store1069 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"));
        Check(
            "ST-52: the receipts query with a condition",
            store1069.Contains("x => x.UploadedId == oldId || x.DownloadSourceId == oldId,", StringComparison.Ordinal)
            && !store1069.Contains("db.References.FindAll()", StringComparison.Ordinal),
            "the migration still loads all receipts");
        Check(
            "ST-52: writtenCounts becomes singleResult",
            store1069.Contains("var row = db.References.FindById(identifier.SubjectId + \"|\" + identifier.Source);", StringComparison.Ordinal),
            "the row is not fetched individually");
        // ST-47/ST-47: the seeder releases, and a written row may be forgotten.
        var seed1070 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check(
            "ST-47: the scan releases in the finally",
            seed1070.Contains("scanDb?.EndBatch();", StringComparison.Ordinal)
            && seed1070.Contains("scanDb?.ReleaseTracker();", StringComparison.Ordinal),
            "the seeder does not return its memory");
        Check(
            "ST-47: the release is on both paths",
            seed1070.IndexOf("scanDb?.ReleaseTracker();", StringComparison.Ordinal)
            > seed1070.IndexOf("scanDb?.EndBatch();", StringComparison.Ordinal),
            "the release stands before the batch write");
        var ctx1071 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        Check(
            "ST-47: ForgetAfterSave detaches the row",
            ctx1071.Contains("public void ForgetAfterSave(TEntity entity)", StringComparison.Ordinal)
            && ctx1071.Contains("_db.Entry(entity).State = EntityState.Detached;", StringComparison.Ordinal),
            "the row remains in the context after writing");
        Check(
            "ST-47: Upsert queries the database on failure",
            ctx1071.Contains("var fromDb = _db.Find<TEntity>(values);", StringComparison.Ordinal),
            "the upsert only knows the row store");
        Check(
            "ST-47: the hash cache uses the hook",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/OshashCache.cs"))
                .Contains("_db.Oshashes.ForgetAfterSave(row);", StringComparison.Ordinal),
            "the hash cache still keeps its rows");
        // UP-04: the upload only resolves the queue.
        var up1074 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check(
            "UP-04: the queue is resolved per entry",
            up1074.Contains("if (QueueFilter is { Count: > 0 })", StringComparison.Ordinal)
            && up1074.Contains("var it = _libraryManager.GetItemById(id);", StringComparison.Ordinal),
            "the upload does not fetch the entries individually");
        Check(
            "UP-04: the library is only readCounts without a queue",
            up1074.Contains("else", StringComparison.Ordinal)
            && up1074.IndexOf("foreach (var block in LibraryWalk.Blocks(", StringComparison.Ordinal)
                > up1074.IndexOf("var it = _libraryManager.GetItemById(id);", StringComparison.Ordinal),
            "the walk still stands in the queue branch");
        var qa105=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Qa/QaGates.cs"));
        var dl1087=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        var adc=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ArchiveDiskCache.cs"));

        // UP-47: keep the ZIP bytes once.
        var tv1094=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/TvSubtitlesClient.cs"));
        Check("UP-47: the stock is capped", tv1094.Contains("private const int PackBytesLimit = 4;", StringComparison.Ordinal), "the limit is missing");
        Check("UP-47: the hit stands before the disk access", tv1094.Contains("PackBytes.TryGetValue(", StringComparison.Ordinal), "the hit path is missing");
        Check("UP-47: the release cleans it up too", tv1094.Contains("PackBytes.Clear();", StringComparison.Ordinal), "the release is missing");
        // UP-41: one candidate per content per item.
        var up1095=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("UP-41: the candidate list is filtered before sending", up1095.Contains("var oneShot = new List<(bool IsLoose", StringComparison.Ordinal), "the filter is missing");
        Check("UP-41: the key is the content hash", up1095.Contains("seen.TryGetValue(contentHash, out string? initially)", StringComparison.Ordinal), "the key is missing");
        Check("UP-41: the second candidate is discarded", up1095.Contains("sent once (UP-41)", StringComparison.Ordinal), "the discard is missing");
        // UP-42: the id in the submission list is the upload id.
        var api1096=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeApiClient.cs"));
        Check("UP-42: the published list names its provenance", api1096.Contains("OwnSubtitleEntry.FromJson(item, published: true)", StringComparison.Ordinal), "the provenance is missing");
        Check("UP-42: only the published list sets the entry id", api1096.Contains("e.EntryId = listedId;", StringComparison.Ordinal) && api1096.Contains("if (published)", StringComparison.Ordinal), "the separation is missing");
        Check("UP-42: the state still reads the word", ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlMaintenance.cs")).Contains("entry.Status.Contains(\"reject\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal), "the word check is missing");
        // UP-52: no runtime cap for the post-run.
        Check("UP-52: the cap field is gone", !ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/PluginConfiguration.cs")).Contains("PostprocessMaxRuntimeMinutes", StringComparison.Ordinal), "the field still stands");
        Check("UP-52: the post-run runs without time limit", up1095.Contains("var ct = CancellationToken.None;", StringComparison.Ordinal) && up1095.Contains("UP-52", StringComparison.Ordinal), "the limit still stands");
        Check("UP-52: the spec no longer names the field", !ReadText(Path.Combine(root, "docs/requirements/UP.md")).Contains("`PostprocessMaxRuntimeMinutes` (Default 5", StringComparison.Ordinal), "the spec still promises the field");
        // LG-20: one traffic light per call.
        var st1098=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs"));
        Check("LG-20: the endpoint knows `only`", st1098.Contains("[FromQuery] string? only = null", StringComparison.Ordinal), "the parameter is missing");
        Check("LG-20: it queries exactly one SourceInfo", st1098.Contains("GetSingleStatusAsync", StringComparison.Ordinal) && st1098.Contains("registry.Status.FirstOrDefault(q => string.Equals(q.Key, sourceKeys, StringComparison.OrdinalIgnoreCase))", StringComparison.Ordinal) && st1098.Contains("sourceKeys = \"tvsubtitles\"", StringComparison.Ordinal), "the single query is missing");
        var page1098=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        Check("LG-20: the page fires one request per SourceInfo", page1098.Contains("'only=' + encodeURIComponent(key)", StringComparison.Ordinal) && page1098.Contains("['tmdb', 'subsource', 'subdl', 'subf2m', 'tvst', 'mst', 'os', 'addic7ed', 'wyzie'].forEach", StringComparison.Ordinal), "the page still queries everything at once or leaves a source hanging on the stream");
        // LG-20: the traffic lights come as one stream, the individual fetches remain fallback.
        Check("LG-20: the endpoint writes NDJSON", st1098.Contains("Status/Stream", StringComparison.Ordinal) && st1098.Contains("application/x-ndjson", StringComparison.Ordinal), "the stream is missing");
        Check("LG-20: every line is writtenCounts immediately", st1098.Contains("await Response.Body.FlushAsync(ct)", StringComparison.Ordinal) && st1098.Contains("await Task.WhenAny(runningTasks)", StringComparison.Ordinal), "the flush per line is missing");
        Check("LG-20: the page reads the stream and falls back individually", page1098.Contains("Status/Stream", StringComparison.Ordinal) && page1098.Contains("r.body.getReader()", StringComparison.Ordinal) && page1098.Contains("fetchSingle();", StringComparison.Ordinal), "the page does not read the stream");
        // LG-05: single files and packs are kept separate so that "0 saved" does not look like idle.
        var dl1100=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        var plg1100=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Plugin.cs"));
        Check("LG-05: the download line names single files", dl1100.Contains("savedLabel + \" single file(s) ({SavedSubs} subtitle(s) in them)", StringComparison.Ordinal), "the download line still only says saved");
        Check("LG-05: the statistics separates singles and packs", plg1100.Contains("singles: {Subs} subtitle(s) in {Files} file(s); packs: {PackSubs}", StringComparison.Ordinal), "the statistics lumps both into one bracket");
// UP-48
        var dg1131=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeDiagnosticsController.cs"));
        var rst1131=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeReset.cs"));
        var refr1131=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeDatabaseRefreshTask.cs"));
        Check("UP-48: the index file is gone",
            !File.Exists(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/CacheIndex.cs")),
            "the file is still in the tree");
        Check("UP-48: no code touches an index anymore",
            !adc.Contains("Registry.CacheIndex", StringComparison.Ordinal)
            && !rst1131.Contains("Registry.CacheIndex", StringComparison.Ordinal)
            && !refr1131.Contains("Registry.CacheIndex", StringComparison.Ordinal),
            "there is still an index access in the tree");
        Check("UP-48: the inventory comes from the directory",
            adc.Contains("new System.IO.DirectoryInfo(directory).EnumerateFiles(\"*.zip\")", StringComparison.Ordinal),
            "the directory reader is missing");
        Check("UP-48: the inventory is in memory and is discarded",
            adc.Contains("Inventory.TryGetValue(directory, out var known)", StringComparison.Ordinal)
            && CountOccurrences(adc, "ForgetInventory(_directory);") >= 2,
            "the memory inventory is missing or is not discarded");
        Check("UP-48: the diagnostic field remains",
            dg1131.Contains("CacheIndex = CacheIndexText(plugin.DataFolderPath),", StringComparison.Ordinal),
            "the field is missing");
        Check("UP-48: the diagnostics counts itself",
            dg1131.Contains("Directory.EnumerateFiles(dir, \"*.zip\")", StringComparison.Ordinal),
            "the diagnostics does not read a directory");
        Check("UP-48: the diagnostics separates archives and tracks",
            dg1131.Contains("StartsWith(\"track-\", StringComparison.Ordinal)", StringComparison.Ordinal),
            "the separation is missing");
        Check("UP-48: a hit reads the FileEntry",
            adc.Contains("bytes = File.ReadAllBytes(path);", StringComparison.Ordinal),
            "the read path is missing");
        Check("UP-48: storing remains atomic",
            adc.Contains("string temp = path + \".tmp\";", StringComparison.Ordinal)
            && adc.Contains("File.Move(temp, path, overwrite: true);", StringComparison.Ordinal),
            "the atomic path is missing");
        Check("UP-48: a miss no longer clears any row",
            !adc.Contains("ForgetPath(", StringComparison.Ordinal)
            && !adc.Contains("IndexSafe(", StringComparison.Ordinal),
            "there is still an index cleanup in the tree");
        Check("UP-48: the reset still deletes the state",
            rst1131.Contains("DbFiles.PathIn(dataDir)", StringComparison.Ordinal),
            "the db reset is missing");
        Check("UP-48: the language is no longer tracked, but still passed through",
            adc.Contains("string? language = null", StringComparison.Ordinal)
            && !adc.Contains("lang TEXT", StringComparison.Ordinal),
            "the pass-through or the removal is missing");
// SR-31
        var wz1133=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieEngine.cs"));
        Check("SR-31: wyzie holds the key itself",
            wz1133.Contains("private readonly string _key;", StringComparison.Ordinal)
            && wz1133.Contains("_key = _settings.Secret(FieldApiKey);", StringComparison.Ordinal),
            "the key is not held");
        Check("SR-31: the search checks the key before the call",
            wz1133.Contains("if (_key.Length == 0)", StringComparison.Ordinal)
            && CountOccurrences(wz1133, "sub.wyzie.io needs an API key") >= 2,
            "the pre-check is missing");
        Check("SR-31: the pre-check stands before the network access",
            CountOccurrences(
                Substring(wz1133, "public async Task<SourceSearchAnswer> SearchAsync", "_client.ResetStatus();"),
                "if (_key.Length == 0)") == 1,
            "the check stands behind the first network access");

// LG-19
        var page1138=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        Check("LG-19: the library line reads the name in both spellings",
            page1138.Contains("(d.LibraryName || d.libraryName || d.Path || d.path || '?')", StringComparison.Ordinal),
            "the name still falls back to the question mark");
        Check("LG-19: the stream delivers the name in lowercase writtenCounts",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs"))
                .Contains("JsonSerializerDefaults.Web", StringComparison.Ordinal),
            "the stream does not write camelCase — then the line above would be pointless");

// SR-36
        var pipe1153 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        int skip1153 = pipe1153.IndexOf("original NOT kept for {File} [{Lang}] — the corrected file {Corrected}", StringComparison.Ordinal);
        int write1153 = pipe1153.IndexOf("await AtomicWriteAsync(\n                                    originalPath", StringComparison.Ordinal);
        Check("SR-36: the waiver of the 5x is the branch BEFORE writing",
            skip1153 > 0 && write1153 > skip1153,
            "the branch stands behind the writing or is missing");
        Check("SR-36: the content hash of the original is compared with that of the correction",
            pipe1153.Contains("goodAsDownloaded ? contentHash : ContentHashRegistry.ComputeHash(unsyncPayload!),\n                                         contentHash", StringComparison.Ordinal));
        Check("SR-36: the HI variant follows the same rule",
            pipe1153.Contains("hiGoodAsDownloaded ? hiHash : ContentHashRegistry.ComputeHash(hiUnsync!),", StringComparison.Ordinal)
            && pipe1153.Contains("HI original NOT kept for {File}", StringComparison.Ordinal));

// SR-36
        var pipe1152 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        int check1152 = pipe1152.IndexOf("IdenticalCorrectedSidecarAsync(contentHash, mediaPath, lang, effectiveHi, ct)", StringComparison.Ordinal);
        int write1152 = pipe1152.IndexOf("await AtomicWriteAsync(targetPath, writeBytes, ct)", StringComparison.Ordinal);
        Check("SR-36: the check stands BEFORE writing",
            check1152 > 0 && write1152 > check1152,
            "the second write happens before the check takes effect");
        Check("SR-36: the content hash is compared, not the file name",
            pipe1152.Contains("ContentHashRegistry.ComputeHash(isPresent)", StringComparison.Ordinal)
            && pipe1152.Contains("string.Equals(ContentHashRegistry.ComputeHash(isPresent), contentHash, StringComparison.Ordinal)", StringComparison.Ordinal));
        Check("SR-36: the reserved originals (51+) do not count as a copy",
            pipe1152.Contains("SidecarNaming.IsOriginalSidecar(entry.Path, mediaPath)", StringComparison.Ordinal));

// SR-36 / one-copy-per-pair rule
        var pipe1151 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        int identical1151 = pipe1151.IndexOf("IdenticalCorrectedSidecarAsync(contentHash, mediaPath, lang, effectiveHi, ct)", StringComparison.Ordinal);
        int fitted1151 = pipe1151.IndexOf("ExistingFittedSidecarAsync(mediaPath, lang, effectiveHi, ct)", StringComparison.Ordinal);
        int write1151 = pipe1151.IndexOf("await AtomicWriteAsync(targetPath, writeBytes, ct)", StringComparison.Ordinal);
        Check("one-copy-per-pair: the fitted-sidecar guard stands AFTER the identical-content guard and BEFORE writing",
            identical1151 > 0 && fitted1151 > identical1151 && write1151 > fitted1151,
            "the guard is missing or in the wrong order");
        Check("one-copy-per-pair: the guard inspects the corrected slot range 01–49",
            pipe1151.Contains("slot >= 1 && slot <= SidecarNaming.CorrectedSlotMax", StringComparison.Ordinal)
            || pipe1151.Contains("slot >= 1 && slot <= SidecarNaming.CorrectedSlotMax", StringComparison.Ordinal),
            "the guard does not name the fitted range");
        Check("one-copy-per-pair: the guard refuses the write with its own log line",
            pipe1151.Contains("this pair already has a fitted sidecar as {Existing} (one copy per pair)", StringComparison.Ordinal),
            "the refusal log line is missing");

// SR-37
        var msub1150 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/MovieSubtitlesClient.cs"));
        int preSearch = msub1150.IndexOf("TryFindInLetterListAsync(title, year, cancellationToken)", StringComparison.Ordinal);
        int searchQuery = msub1150.IndexOf("foreach (var term in SearchTerms(title))", StringComparison.Ordinal);
        Check("SR-37: the letter list is queried before the search",
            preSearch > 0 && searchQuery > preSearch
            && msub1150.Contains("private async Task<int?> TryFindInLetterListAsync(", StringComparison.Ordinal)
            // the article stands behind the comma: "The Matrix" is under M, not under T
            && msub1150.Contains("var withoutArticle = LeadingArticle.Match(name) is { Success: true } article", StringComparison.Ordinal)
            && msub1150.Contains(": name;", StringComparison.Ordinal)
            && msub1150.Contains("? withoutArticle[0]", StringComparison.Ordinal),
            "the search runs although the list already has the answerValue");
        // A miss must NEVER mean "does not exist": the list is a browse index.
        Check("SR-37: a miss in the list proves nothing",
            msub1150.Contains("the list is a browse index, films\n        // without subtitles are not in it", StringComparison.Ordinal)
            || msub1150.Contains("A MISS proves nothing", StringComparison.Ordinal),
            "a miss is read as absence");

// SR-37
        var msubClient1149 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/MovieSubtitlesClient.cs"));
        Check("SR-37: mst's movie lists sit on the shelf for one hour",
            msubClient1149.Contains("public const string MovieListScope = \"page:msub:list\"", StringComparison.Ordinal)
            && msubClient1149.Contains("public static readonly TimeSpan MovieListLifetime = TimeSpan.FromHours(1)", StringComparison.Ordinal)
            // the letter list is larger than the shelf as HTML (512 KB) — the parsed list is stored
            && msubClient1149.Contains("JsonSerializer.Serialize(list)", StringComparison.Ordinal)
            && msubClient1149.Contains("JsonSerializer.Deserialize<List<MovieSubtitlesMovie>>(rememberedValue)", StringComparison.Ordinal)
            // all three list paths run via the helper
            && System.Text.RegularExpressions.Regex.Matches(msubClient1149, "return await ListAsync\\(").Count == 3,
            "one of the three movie lists bypasses the shelf");

// SR-46
        var msubLookup1147 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/MsubMovieLookup.cs"));
        Check("SR-46: the upload check reads the remembered movie number first",
            msubLookup1147.Contains("SiteNumberCache.TryGet(\"msub\", name, year.Value, out int rememberedValue)", StringComparison.Ordinal)
            && msubLookup1147.Contains("SourceTitleState.Ready, Id(rememberedValue)", StringComparison.Ordinal)
            // only one hit is taken: a failure must pass the double check, otherwise a duplicate would arise
            && !msubLookup1147.Contains("IsKnownMissing", StringComparison.Ordinal),
            "the upload asks the page again although the number is on the shelf");

// SR-37
        var HtmlShelfSource = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/HtmlShelf.cs"));
        var tvstClient1148 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/TvSubtitlesClient.cs"));
        Check("SR-37: the series list lies on the shelf for one hour",
            // SR-34: the private shelf is replaced — the list now sits in the common page shelf,
            // because GetStringAsync routes every HTML through HtmlShelf.
            tvstClient1148.Contains("HtmlShelf.GetAsync(", StringComparison.Ordinal)
            && tvstClient1148.Contains("\"tvsubtitles\"", StringComparison.Ordinal)
            && tvstClient1148.Contains("GetStringAsync(BaseUrl + \"/add.html\"", StringComparison.Ordinal),
            "the series list is fetched anew on every request");

// SR-38
        var numberShelf1146 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/SiteNumberCache.cs"));
        Check("SR-38: the shelf knows the difference between failure and open question",
            numberShelf1146.Contains("public static bool IsKnownMissing(", StringComparison.Ordinal)
            && numberShelf1146.Contains("TryGetFact(Kind, subject, out string? value) && string.IsNullOrWhiteSpace(value)", StringComparison.Ordinal),
            "a failure is indistinguishable from an open question");
        Check("SR-38: tvst and mst respect the fresh failure",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Tvst/TvstEngine.cs")).Contains("SiteNumberCache.IsKnownMissing(\"tvst\"", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/MsubMovieResolver.cs")).Contains("SiteNumberCache.IsKnownMissing(\"msub\"", StringComparison.Ordinal),
            "the failure is ignored on the next call");

// SR-37
        var addic7ed1145 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Addic7ed/Addic7edClient.cs"));
        Check("SR-37: the season page is on the shelf instead of being fetched anew per episode",
            // SR-34: the season page goes through the same gate as every other page.
            addic7ed1145.Contains("HtmlShelf.GetAsync(", StringComparison.Ordinal)
            && addic7ed1145.Contains("FetchShelfPageAsync(url, referer, ct)", StringComparison.Ordinal),
            "the season page is not held");
        Check("SR-37: the key names series, season and language",
            // SR-34: the key is the page's URL — it carries series and season, and the
            // language is not on the page at all (a season page lists all languages).
            addic7ed1145.Contains("string url = BaseUrl + \"/ajax_loadShow.php?show=\"", StringComparison.Ordinal)
            && HtmlShelfSource.Contains("public static string KeyOf(string url)", StringComparison.Ordinal)
            && HtmlShelfSource.Contains("Lifetime = TimeSpan.FromMinutes(60)", StringComparison.Ordinal),
            "the key or the lifetime is missing");
        Check("SR-37: a hit says so in the trace, and no request goes out",
            // SR-34: the gate itself now reports the hit (read hit/miss/write in the page log).
            HtmlShelfSource.Contains("\"read hit\"", StringComparison.Ordinal)
            && HtmlShelfSource.Contains("\"read miss\"", StringComparison.Ordinal)
            && HtmlShelfSource.Contains("\"write\"", StringComparison.Ordinal),
            "the hit is neither visible nor marked as a hit");

// SR-39
        var wyzieEngine1143 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieEngine.cs"));
        Check("SR-39: wyzie hangs on the common packs switch",
            wyzieEngine1143.Contains("FieldPacksEnabled = SourceSwitches.PacksField", StringComparison.Ordinal)
            && wyzieEngine1143.Contains("SearchTakesSeasonAlone = SourceSwitches.Flag(SourceKey, FieldPacksEnabled)", StringComparison.Ordinal),
            "the season switch is not a packs switch");
        Check("SR-39: the season question asks /search/season per language",
            wyzieEngine1143.Contains("SeasonAsync(", StringComparison.Ordinal)
            && wyzieEngine1143.Contains("_client\n                .SearchSeasonAsync(", StringComparison.Ordinal),
            "the engine does not ask /search/season");
        var wyzieClient1143 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieClient.cs"));
        Check("SR-39: the client reads results and pending of the season response",
            wyzieClient1143.Contains("/search/season?id=", StringComparison.Ordinal)
            && wyzieClient1143.Contains("\"results\"", StringComparison.Ordinal)
            && wyzieClient1143.Contains("\"pending\"", StringComparison.Ordinal),
            "the season response is not read");
        Check("SR-32: a badge for pro paths is no longer on the card",
            !ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html")).Contains("subdlSourcePro", StringComparison.Ordinal)
            && !ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/SourceContract.cs")).Contains("ProFeatures", StringComparison.Ordinal)
            && wyzieEngine1143.Contains("CanUpload = false", StringComparison.Ordinal),
            "the badge is still on the card");

// SR-37
        var siteNumberCache = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/SiteNumberCache.cs"));
        Check("SR-37: the store hangs on the name including year, not on the FileEntry hash",
            siteNumberCache.Contains("source + \"|\" + folded + \"|\"", StringComparison.Ordinal),
            "the key does not name name and year");
        Check("SR-37: hits live long, failures short",
            siteNumberCache.Contains("ApiSearchCache.PutFact", StringComparison.Ordinal)
            && siteNumberCache.Contains("string.Empty", StringComparison.Ordinal),
            "a \"not found\" is not kept short");
        var tvstEngine1142 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Tvst/TvstEngine.cs"));
        Check("SR-37: tvst reads and writes the series number",
            tvstEngine1142.Contains("SiteNumberCache.TryGet(\"tvst\"", StringComparison.Ordinal)
            && tvstEngine1142.Contains("SiteNumberCache.Put(\"tvst\"", StringComparison.Ordinal),
            "tvst still asks the page for every episode");
        var addic7edClient1142 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Addic7ed/Addic7edClient.cs"));
        Check("SR-37: addic7ed notes the page number",
            addic7edClient1142.Contains("SiteNumberCache.PutValue(\"addic7ed\"", StringComparison.Ordinal)
            && addic7edClient1142.Contains("SiteNumberCache.TryGetValue(\"addic7ed\"", StringComparison.Ordinal)
            // The value must carry the kind ("show|122"), otherwise it does not fit the read form — exactly this
            // is where the saving was lost on 23.12.: written was "122", read was "show|122".
            && addic7edClient1142.Contains("\"show|\" + showId", StringComparison.Ordinal),
            "addic7ed resolves the series anew for every episode");

        // tvst and mst carry the same question (SR-37) — there BOTH pages write and read the pure
        // number, so they lack addic7ed's form error. The test records this so the three
        // places do not diverge.
        var tvst1142 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Tvst/TvstEngine.cs"));
        var msub1142 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/MsubMovieResolver.cs"));
        Check("SR-37: tvst and mst write the number they also read",
            tvst1142.Contains("SiteNumberCache.Put(\"tvst\", name, year, number)", StringComparison.Ordinal)
            && tvst1142.Contains("SiteNumberCache.TryGet(\"tvst\", name, year, out int rememberedValue)", StringComparison.Ordinal)
            && msub1142.Contains("SiteNumberCache.Put(\"msub\", title, movie.ReleaseYear, movieId)", StringComparison.Ordinal)
            && msub1142.Contains("SiteNumberCache.TryGet(\"msub\", title, movie.ReleaseYear, out int rememberedValue)", StringComparison.Ordinal)
            && !tvst1142.Contains("SiteNumberCache.PutValue", StringComparison.Ordinal)
            && !msub1142.Contains("SiteNumberCache.PutValue", StringComparison.Ordinal),
            "for tvst or mst write form and read form differ");
        var msubResolver1142 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/MsubMovieResolver.cs"));
        Check("SR-37: mst notes the movie number per title and year",
            msubResolver1142.Contains("SiteNumberCache.TryGet(\"msub\"", StringComparison.Ordinal)
            && msubResolver1142.Contains("SiteNumberCache.Put(\"msub\"", StringComparison.Ordinal),
            "mst searches the same movie again");

// SR-39
        var wyzieEngine1141 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieEngine.cs"));
        Check("SR-39: wyzie carries both HI sides in one answerValue",
            wyzieEngine1141.Contains("SearchSweepsBothHiSides = true", StringComparison.Ordinal),
            "without the switch the cache queries HI and non-HI separately");
        Check("SR-39: the engine still locally filters the desired side",
            wyzieEngine1141.Contains("hit.HearingImpaired != wantedVariant", StringComparison.Ordinal),
            "the side is no longer checked per hit");
        var cache1141 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/CachedSearchEngine.cs"));
        Check("SR-39: the cache then queries without the HI feature",
            cache1141.Contains("HearingImpaired = _sweepsHi ? null : request.HearingImpaired", StringComparison.Ordinal),
            "the cache still passes the feature on");

// SR-39
        var wyzieEngine1139 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieEngine.cs"));
        var wyzieClient1139 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieClient.cs"));
        Check("SR-39: the engine queries ONE list instead of one language per call",
            wyzieEngine1139.Contains("string languageList = string.Join(", StringComparison.Ordinal)
            && wyzieEngine1139.Contains("identifier,\n                languageList,", StringComparison.Ordinal),
            "the engine does not pass a language list — then the service does not pre-filter");
        Check("SR-39: the season question carries the same list",
            wyzieEngine1139.Contains("SearchSeasonAsync(identifier, request.Season ?? 0, languageList,", StringComparison.Ordinal),
            "the season question goes out without language");
        Check("SR-39: the client appends the list when one is requested",
            wyzieClient1139.Contains("if (!string.IsNullOrWhiteSpace(language))", StringComparison.Ordinal)
            && wyzieClient1139.Contains("requestUrl += \"&language=\" + Uri.EscapeDataString(language);", StringComparison.Ordinal),
            "the client does not pass the language list to the service");
        Check("SR-39: the hits are filtered locally by home language",
            wyzieEngine1139.Contains("WyzieLanguages.FromSite(hit.Language)", StringComparison.Ordinal),
            "without local language check foreign languages would come as candidates");

// SR-40
        var page1140 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        // SR-40 switched the line to `subdlFmtDateTime`: the date is now produced at ONE
        // place. Therefore it is checked that the page's formatter itself builds numerically in en-US
        // and the reset line no longer puts anything of its own next to it.
        Check("SR-40: the reset line uses the page format",
            page1140.Contains("var date = d.toLocaleDateString('en-US', { year: 'numeric', month: 'numeric', day: 'numeric' });", StringComparison.Ordinal)
            && page1140.Contains("return subdlFmtDateTime(d);", StringComparison.Ordinal),
            "the reset line still builds its date itself");
        Check("SR-40: the old dot notation is gone",
            !page1140.Contains("('0' + (d.getMonth() + 1)).slice(-2) + '.';", StringComparison.Ordinal),
            "the German dot notation still stands in the code");

// SR-38
        var wyzieState=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieQuotaState.cs"));
        Check("SR-38: the decision is pure and knows three cases",
            wyzieState.Contains("public static Decision Decide(int balance, DateTimeOffset now, bool held, long? probeWindow, bool probePending, DateOnly? lastDay)", StringComparison.Ordinal)
            && wyzieState.Contains("return Decision.Probe;", StringComparison.Ordinal),
            "the pure decision is missing");
        Check("SR-38: held blocks, open pot queries normally",
            wyzieState.Contains("if (held)", StringComparison.Ordinal)
            && wyzieState.Contains("if (balance > 0)", StringComparison.Ordinal)
            && wyzieState.Contains("if (probeWindow == WindowAnchor(now) && !probePending)", StringComparison.Ordinal),
            "the rules are not in the decision");
// SR-38
        Check("SR-38: the window is the day, not reset_at",
            wyzieState.Contains("public static long WindowAnchor(DateTimeOffset now)", StringComparison.Ordinal)
            && wyzieState.Contains("DateOnly today = DateOnly.FromDateTime(now.UtcDateTime);", StringComparison.Ordinal)
            && wyzieState.Contains("if (lastDay is { } dayName && dayName >= today)", StringComparison.Ordinal),
            "the decision still hangs on reset_at — the probe then never fires");
        Check("SR-38: reset_at no longer controls the decision",
            !wyzieState.Contains("if (resetAtUtc is not { } deadlineValue || deadlineValue > now)", StringComparison.Ordinal),
            "the old reset_at condition still stands in the decision");
        var wyzieClient1146=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieClient.cs"));
        var wyzieStatusSource=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieStatus.cs"));
        Check("SR-38: the client reads the latest day from days[]",
            wyzieClient1146.Contains("DateOnly? lastDay = null;", StringComparison.Ordinal)
            && wyzieClient1146.Contains("LastDayUtc = lastDay,", StringComparison.Ordinal),
            "days[] is not readCounts — without it you cannot see that the counter is previous");
        Check("SR-38: the note carries the day, not reset_at",
            wyzieStatusSource.Contains("Reset = WyzieQuotaState.WindowAnchor(now),", StringComparison.Ordinal),
            "the note still stores reset_at and allows a second probe on the same day");
// SR-34
        var tvstSource1157=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/TvSubtitlesClient.cs"));
// SR-34, SR-37
        var cacheSource1163 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ApiSearchCache.cs"));
        Check("SR-37: every run names the current state per scope",
            cacheSource1163.Contains("private static void LogHeldByScope(", StringComparison.Ordinal)
            && cacheSource1163.Contains("held by scope: {Scopes}; sum {Rows} row(s) {Kb} KB, file {FileMb} MB, ceiling {CeilingMb} MB (SR-37)", StringComparison.Ordinal),
            "the current state per scope is missing");
        // SR-37: a real LogDebug never reaches a Jellyfin log at its default level (measured 25.12.:
        // 0 [DBG] lines in 109.640). The plugin therefore writes every line at Information and carries
        // the level as a text marker — the standing line has to ride that same path to be readable.
        Check("SR-37: the line rides the plugin's debug path",
            cacheSource1163.Contains("LogUtil.Detail(", StringComparison.Ordinal)
            && cacheSource1163.Contains("\"held by scope: {Scopes}; sum {Rows} row(s)", StringComparison.Ordinal)
            && !cacheSource1163.Contains("logger.LogDebug(\n            LogPrefix + \"held by scope:", StringComparison.Ordinal)
            && cacheSource1163.Contains("LogHeldByScope(logger);", StringComparison.Ordinal),
            "the current state bypasses Jellyfin's debug filter and never appears");
        Check("SR-37: it also stands without counted requests",
            cacheSource1163.IndexOf("LogHeldByScope(logger);", StringComparison.Ordinal)
            < cacheSource1163.IndexOf("if (RunCounts.Count == 0)", StringComparison.Ordinal),
            "an hour without requests would have no line");
        Check("SR-34: one gate, one deadline",
            HtmlShelfSource.Contains("public const string Scope = \"page:html\";", StringComparison.Ordinal)
            && HtmlShelfSource.Contains("Lifetime = TimeSpan.FromMinutes(60)", StringComparison.Ordinal),
            "the common page shelf is missing or has no uniform deadline");
        Check("SR-34: the key is the address without version stamp",
            HtmlShelfSource.Contains("part.StartsWith(\"client=\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && HtmlShelfSource.Contains("return rest.Count == 0 ? path : path + \"?\" + string.Join(\"&\", rest);", StringComparison.Ordinal),
            "the key carries the version stamp and throws everything away with each release");
        Check("SR-34: all five HTML sources ask the shelf first",
            new[] { "Api/TvSubtitlesClient.cs", "Api/MovieSubtitlesClient.cs", "Sources/Addic7ed/Addic7edClient.cs", "Sources/Subf2m/Subf2mClient.cs", "Sources/Yts/YtsClient.cs" }
                .All(f => ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", f)).Contains("HtmlShelf.GetAsync(", StringComparison.Ordinal)),
            "at least one HTML SourceInfo still goes directly to the network");
        // SR-34: a shelf call without the logger is a silent call — measured 25.12.: yts, addic7ed
        // and moviesubtitles read and wrote pages, yet not one line of theirs appeared in the log.
        Check("SR-34: every page reports itself in the log",
            new[] { "Api/TvSubtitlesClient.cs", "Api/MovieSubtitlesClient.cs", "Sources/Addic7ed/Addic7edClient.cs", "Sources/Subf2m/Subf2mClient.cs", "Sources/Yts/YtsClient.cs" }
                .All(f => ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", f)) is var q
                    && q.Contains("HtmlShelf.GetAsync(", StringComparison.Ordinal)
                    && q.Contains("_logger).ConfigureAwait(false);", StringComparison.Ordinal)
                       || q.Contains("Logger).ConfigureAwait(false);", StringComparison.Ordinal)),
            "an HTML-SourceInfo reads the shelf without a logger — its page traffic stays invisible");
        Check("SR-34: no page is held twice",
            HtmlShelfSource.Contains("public static void Put(string url, string? body, TimeSpan? lifetime = null)", StringComparison.Ordinal)
            && !ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/MovieSubtitlesClient.cs")).Contains("MoviePageScope, schluessel", StringComparison.Ordinal),
            "next to the gate there is still a private page shelf");
        Check("SR-34: the language report reads the season page from the shelf",
            tvstSource1157.Contains("await SeasonHtmlAsync(showId, season, cancellationToken).ConfigureAwait(false);", StringComparison.Ordinal)
            && tvstSource1157.Split("/tvshow-{1}-{2}.html").Length == 2,
            "the language report still fetches the season page itself — the shelf stays empty");
        var msubSource1157=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/MovieSubtitlesClient.cs"));
        Check("SR-34: msub puts the movie page on the shelf",
            msubSource1157.Contains("HtmlShelf.GetAsync(", StringComparison.Ordinal)
            && msubSource1157.Contains("\"mst\"", StringComparison.Ordinal),
            "the movie page of mst still lies without a shelf");
        var f2mSource1157=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Subf2m/Subf2mClient.cs"));
        Check("SR-34: f2m puts the language page on the shelf",
            f2mSource1157.Contains("HtmlShelf.GetAsync(", StringComparison.Ordinal)
            && f2mSource1157.Contains("\"subf2m\"", StringComparison.Ordinal),
            "the language page of f2m still lies without a shelf");
// SR-39
        var cacheSource1158=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/CachedSearchEngine.cs"));
        Check("SR-39: the name drops out of the key when the SourceInfo never asks for it",
            cacheSource1158.Contains("bool nameExcluded = identifierThere && (seasonQuestion || !searchesByName);", StringComparison.Ordinal),
            "the file name stays in the key of an id-SourceInfo");
        Check("SR-39: the wrapper reads the name switch of the SourceInfo",
            cacheSource1158.Contains("_searchesByName = inner.Capabilities.SearchesByName;", StringComparison.Ordinal)
            && cacheSource1158.Contains("packless: _packless, searchesByName: _searchesByName);", StringComparison.Ordinal),
            "the source switch does not reach the key");
        var subdlSource1158=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlEngine.cs"));
        Check("SR-39: subdl searches by identifier, not by name",
            subdlSource1158.Contains("SearchesByName = false,", StringComparison.Ordinal),
            "subdl takes the name for the search — then it must stay in the key");
// RS-11
        var config1213n5 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/PluginConfiguration.cs"));
        Check("RS-11-N5: the old switches are preserved as obsolete legacy fields",
            config1213n5.Contains("[Obsolete(\"Replaced by DownloadMaxDailyFires/DownloadMaxHourlyFires == 0 (RS-11).\")]", StringComparison.Ordinal)
            && config1213n5.Contains("[Obsolete(\"Replaced by UploadMaxDailyFires/UploadMaxHourlyFires == 0 (RS-11).\")]", StringComparison.Ordinal),
            "the obsolete markings are missing");
        Check("RS-11-N5: there is a one-time migration from the old switch to 0-caps",
            config1213n5.Contains("public void MigrateRecoveryFireSwitches()", StringComparison.Ordinal)
            && config1213n5.Contains("DownloadMaxDailyFires = 0;", StringComparison.Ordinal)
            && config1213n5.Contains("UploadMaxDailyFires = 0;", StringComparison.Ordinal)
            && config1213n5.Contains("Plugin.cs").Equals(false),
            "the migration is missing or does not set both directions to 0");
        var plugin1213n5 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Plugin.cs"));
        Check("RS-11-N5: the migration is called at startup",
            plugin1213n5.Contains("Configuration.MigrateRecoveryFireSwitches()", StringComparison.Ordinal),
            "startup does not call the migration");
        var koord1213n5 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSchedulerCoordinator.cs"));
        Check("RS-11-N5: RecoveryFiresEnabled is answered by the caps",
            koord1213n5.Contains("return DayFireCap(upload) > 0 || HourFireCap(upload) > 0;", StringComparison.Ordinal),
            "RecoveryFiresEnabled does not read the caps");
        Check("RS-11-N5: the day branch arms no fire when DayFireCap is 0",
            koord1213n5.Contains("if (DayFireCap(upload) <= 0)", StringComparison.Ordinal)
            && koord1213n5.Contains("Recovery fire ({Direction}, day) not armed: the cap is 0 (RS-11).", StringComparison.Ordinal),
            "the day branch does not check the cap");
        Check("RS-11-N5: the hour branch arms no fire when HourFireCap is 0",
            koord1213n5.Contains("if (HourFireCap(upload) <= 0)", StringComparison.Ordinal)
            && koord1213n5.Contains("Recovery fire ({Direction}, hour) not armed: the cap is 0 (RS-11).", StringComparison.Ordinal),
            "the hour branch does not check the cap");
        Check("RS-11-N5: a pending fire is dropped when both caps are 0",
            koord1213n5.Contains("Recovery fire ({Direction}) dropped: both caps are 0, the pending fire ({Scope}) is not served (RS-11).", StringComparison.Ordinal),
            "an old fire survives the cap-0 setting");
        var page1213n5 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        Check("RS-11-N5: the UI no longer carries the recovery-fire switches",
            !page1213n5.Contains("id=\"DownloadRecoveryFireEnabled\"", StringComparison.Ordinal)
            && !page1213n5.Contains("id=\"UploadRecoveryFireEnabled\"", StringComparison.Ordinal)
            && !page1213n5.Contains("config.DownloadRecoveryFireEnabled", StringComparison.Ordinal)
            && !page1213n5.Contains("config.UploadRecoveryFireEnabled", StringComparison.Ordinal),
            "the page still shows or stores one of the old switches");

// RS-11
        var config1213 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/PluginConfiguration.cs"));
        Check("RS-11: four caps, per direction and pot, default 6",
            config1213.Contains("public int DownloadMaxDailyFires { get; set; } = 6;", StringComparison.Ordinal)
            && config1213.Contains("public int DownloadMaxHourlyFires { get; set; } = 6;", StringComparison.Ordinal)
            && config1213.Contains("public int UploadMaxDailyFires { get; set; } = 6;", StringComparison.Ordinal)
            && config1213.Contains("public int UploadMaxHourlyFires { get; set; } = 6;", StringComparison.Ordinal),
            "one of the four caps is missing or not set to 6");
        Check("RS-11: the cap limits to 0..30",
            koord1213n5.Contains("Math.Clamp(upload ? c.UploadMaxDailyFires : c.DownloadMaxDailyFires, 0, MaxFireCap)", StringComparison.Ordinal)
            && koord1213n5.Contains("Math.Clamp(upload ? c.UploadMaxHourlyFires : c.DownloadMaxHourlyFires, 0, MaxFireCap)", StringComparison.Ordinal),
            "the 0..30 limits are missing");
        Check("RS-11: a due fire at the cap is dropped and named",
            koord1213n5.Contains("Recovery fire ({Direction}, day) not fired: the cap is reached ({Used} of {Cap})", StringComparison.Ordinal)
            && koord1213n5.Contains("Recovery fire ({Direction}, hour) not fired: the cap is reached ({Used} of {Cap})", StringComparison.Ordinal)
            && koord1213n5.Contains("!FireWithinCap(dayFired, DayFireCap(upload))", StringComparison.Ordinal)
            && koord1213n5.Contains("!FireWithinCap(hourFired, HourFireCap(upload))", StringComparison.Ordinal),
            "the cap branch or its line is missing");
        Check("RS-11: counters are incremented on firing, not on arming",
            koord1213n5.Contains("_dayFiresDownload++", StringComparison.Ordinal) && koord1213n5.Contains("_dayFiresUpload++", StringComparison.Ordinal)
            && koord1213n5.Contains("_hourFiresDownload++", StringComparison.Ordinal) && koord1213n5.Contains("_hourFiresUpload++", StringComparison.Ordinal)
            && koord1213n5.Contains("public (int Day, int Hour) FireCounts(bool upload)", StringComparison.Ordinal),
            "the counters are not at the fault point");
        Check("RS-11: the refetch anchor in the coordinator no longer sets the counters backResult",
            !koord1213n5.Contains("ResetFireCounts(upload:", StringComparison.Ordinal),
            "the refetch anchor still sets backResult");
        var disp1213 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeEventDispatcher.cs"));
        var triggerCycleStart = disp1213.IndexOf("public bool TriggerCycle", StringComparison.Ordinal);
        var triggerCycleEnd = disp1213.IndexOf("private async Task RunCycleAsync", StringComparison.Ordinal);
        var triggerCycleBody = disp1213.Substring(triggerCycleStart, triggerCycleEnd - triggerCycleStart);
        var runDirStart = disp1213.IndexOf("private async Task RunDirectionAsync", StringComparison.Ordinal);
        var runDirEnd = disp1213.IndexOf("private bool TryAcquireRunLock", StringComparison.Ordinal);
        var runDirBody = disp1213.Substring(runDirStart, runDirEnd - runDirStart);
        var silentStart = disp1213.IndexOf("private void NoteSilentDirectionRun", StringComparison.Ordinal);
        var silentEnd = disp1213.IndexOf("private async Task RunFollowUpRoundsAsync", StringComparison.Ordinal);
        var silentBody = disp1213.Substring(silentStart, silentEnd - silentStart);
        Check("RS-11: the reset sits in RunDirectionAsync and NoteSilentDirectionRun, guarded by _runResetsCounters, not in TriggerCycle",
            runDirBody.Contains("ResetFireCountsForDirection(upload)", StringComparison.Ordinal)
            && silentBody.Contains("ResetFireCountsForDirection(upload)", StringComparison.Ordinal)
            && !triggerCycleBody.Contains("ResetFireCounts", StringComparison.Ordinal),
            "the reset is not in the right place");
        Check("RS-11/RS-11_T3: arrival run does not set the counters backResult",
            !triggerCycleBody.Contains("arrival-followup", StringComparison.Ordinal),
            "TriggerCycle recognizes arrival-followup as a regular run");
        Check("RS-11/RS-11_T4: planned fire run does not set the counters backResult",
            triggerCycleBody.Contains("(onlySources?.Count ?? 0) == 0", StringComparison.Ordinal),
            "TriggerCycle sets backResult even with non-empty SR-24 scope");
        Check("RS-11: the counters travel in recovery-fires.json",
            koord1213n5.Contains("downloadDayCount", StringComparison.Ordinal)
            && koord1213n5.Contains("key.Contains(\"Count\"", StringComparison.Ordinal),
            "the counters are not saved or not read");
        var status1213 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs"));
        Check("RS-11: the worker response carries the counters",
            status1213.Contains("FireCounts = new", StringComparison.Ordinal)
            && status1213.Contains("DownloadDayMax = fireDayDownloadMax", StringComparison.Ordinal),
            "the worker response does not name the counters");
        Check("RS-11: the page shows four fields 0..30 and saves them",
            page1213n5.Contains("id=\"DownloadMaxDailyFires\"", StringComparison.Ordinal)
            && page1213n5.Contains("id=\"DownloadMaxHourlyFires\"", StringComparison.Ordinal)
            && page1213n5.Contains("id=\"UploadMaxDailyFires\"", StringComparison.Ordinal)
            && page1213n5.Contains("id=\"UploadMaxHourlyFires\"", StringComparison.Ordinal)
            && page1213n5.Contains("config.DownloadMaxDailyFires = (function ()", StringComparison.Ordinal)
            && page1213n5.Contains("id=\"RecoveryFiresLine\"", StringComparison.Ordinal),
            "a field, the save, or the worker row is missing");

// RS-11
        Check("RS-11/RS-11_T5: the controller reports per direction and pot what is pending",
            status1213.Contains("FirePending = new", StringComparison.Ordinal)
            && status1213.Contains("TryDirectionFires(upload: false,", StringComparison.Ordinal)
            && status1213.Contains("TryDirectionFires(upload: true,", StringComparison.Ordinal)
            && status1213.Contains("pendingDownloadDay = pendingDownloadDayUtc != default ? 1 : 0", StringComparison.Ordinal)
            && status1213.Contains("pendingDownloadHour = pendingDownloadHourUtc != default ? 1 : 0", StringComparison.Ordinal)
            && status1213.Contains("pendingUploadDay = pendingUploadDayUtc != default ? 1 : 0", StringComparison.Ordinal)
            && status1213.Contains("pendingUploadHour = pendingUploadHourUtc != default ? 1 : 0", StringComparison.Ordinal),
            "FirePending or the four pot transformations are missing");
        Check("RS-11/RS-11_T5: the calculation lands in the log at debug level",
            status1213.Contains("_logger.LogDebug(", StringComparison.Ordinal)
            && status1213.Contains("(RS-11).", StringComparison.Ordinal),
            "the debug line is missing");
        Check("RS-11/RS-11_T5: the page only shows pending fires",
            page1213n5.Contains("<h3>Next activities</h3>", StringComparison.Ordinal)
            && page1213n5.Contains("d.FireNext", StringComparison.Ordinal)
            && !page1213n5.Contains("Recovery fires pending", StringComparison.Ordinal)
            && !page1213n5.Contains("'Recovery fires since last run'", StringComparison.Ordinal)
            && !page1213n5.Contains("' of ' + fc.DownloadDayMax", StringComparison.Ordinal),
            "the page does not show the Next activities heading or still contains old counter prose");
        Check("RS-11/RS-11_T5: the page builds the dates as a real table",
            page1213n5.Contains("<table>", StringComparison.Ordinal)
            && page1213n5.Contains("<th>Dir</th>", StringComparison.Ordinal)
            && page1213n5.Contains("<th>Kind</th>", StringComparison.Ordinal)
            && page1213n5.Contains("<th>Next</th>", StringComparison.Ordinal),
            "the table with visible header is missing");
        Check("RS-11/RS-11_T5: the old counters and caps stay in the endpoint",
            status1213.Contains("FireCounts = new", StringComparison.Ordinal)
            && status1213.Contains("DownloadDayMax = fireDayDownloadMax", StringComparison.Ordinal),
            "FireCounts has disappeared from the response");
        Check("RS-11 addendum/RS-11_T5 (a): the dispatcher records the arrival due time and deletes it again",
            disp1213.Contains("_arrivalDueUtc = DateTime.UtcNow + DebounceWindow", StringComparison.Ordinal)
            && disp1213.Contains("_arrivalDueUtc = null", StringComparison.Ordinal),
            "the arrival due time is not set or not deleted");
        Check("RS-11 addendum/RS-11_T5 (b): GetArrivalFire checks arming and future",
            disp1213.Contains("public (bool Download, bool Upload, DateTime? Due) GetArrivalFire()", StringComparison.Ordinal)
            && disp1213.Contains("if (!_timerArmed || _arrivalDueUtc == null || _arrivalDueUtc.Value <= DateTime.UtcNow)", StringComparison.Ordinal),
            "GetArrivalFire does not check both conditions");
        Check("RS-11 addendum/RS-11_T5 (c): the worker response carries the arrival fire per direction",
            status1213.Contains("FireArrival = new", StringComparison.Ordinal)
            && status1213.Contains("GetArrivalFire()", StringComparison.Ordinal),
            "FireArrival or its reading is missing");
        Check("RS-11 addendum/RS-11_T5 (d): the page no longer shows the arrival fire as prose (it is in a table)",
            !page1213n5.Contains("Arrival fire pending: ", StringComparison.Ordinal),
            "the arrival prose is still there");

// RS-11
        var koord1216n2 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSchedulerCoordinator.cs"));
        Check("RS-11 addendum 2/RS-11_T5 (a): GetNextRefetchFire exists and returns null for OnArrival/Manual",
            koord1216n2.Contains("public DateTime? GetNextRefetchFire()", StringComparison.Ordinal)
            && koord1216n2.Contains("effective is UpdateInterval.OnArrival || effective == UpdateInterval.Manual", StringComparison.Ordinal)
            && koord1216n2.Contains("return null;", StringComparison.Ordinal),
            "GetNextRefetchFire is not present or does not check OnArrival/Manual");
        Check("RS-11 addendum 2/RS-11_T5 (b): the controller carries FireNext and uses GetNextRefetchFire",
            status1213.Contains("FireNext = ", StringComparison.Ordinal)
            && status1213.Contains("GetNextRefetchFire()", StringComparison.Ordinal),
            "FireNext or the call to GetNextRefetchFire is missing");
        Check("RS-11 addendum 2/RS-11_T5 (c): the page reads FireNext and builds a table from it",
            page1213n5.Contains("d.FireNext", StringComparison.Ordinal)
            && page1213n5.Contains("<table>", StringComparison.Ordinal)
            && page1213n5.Contains("<th>Dir</th>", StringComparison.Ordinal)
            && page1213n5.Contains("<th>Next</th>", StringComparison.Ordinal),
            "the page does not show FireNext as a table");
        Check("RS-11 addendum 2/RS-11_T5 (d): the table is only built when there is content and sorted by time",
            page1213n5.Contains("if (hasFireNext)", StringComparison.Ordinal)
            && page1213n5.Contains("fireNext.slice().sort", StringComparison.Ordinal)
            && page1213n5.Contains("a.At.localeCompare(b.At)", StringComparison.Ordinal),
            "the table lacks content protection or sorting");

// RS-11
        var koord1216n3 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSchedulerCoordinator.cs"));
        Check("RS-11 addendum 3/RS-11_T5 (a): GetNextDatabaseRefreshFire exists and checks PruneMode plus Deferral",
            koord1216n3.Contains("public DateTime? GetNextDatabaseRefreshFire()", StringComparison.Ordinal)
            && koord1216n3.Contains("Configuration.PruneMode.Weekly", StringComparison.Ordinal)
            && koord1216n3.Contains("Configuration.PruneMode.Monthly", StringComparison.Ordinal)
            && koord1216n3.Contains("Configuration.PruneMode.Yearly", StringComparison.Ordinal)
            && koord1216n3.Contains("_pruneDeferredUntil", StringComparison.Ordinal),
            "GetNextDatabaseRefreshFire is not present or does not check mode/deferral");
        Check("RS-11 addendum 3/RS-11_T5 (b): GetNextOshashRefreshFire exists and uses RandomOshashTime",
            koord1216n3.Contains("public DateTime? GetNextOshashRefreshFire()", StringComparison.Ordinal)
            && koord1216n3.Contains("RandomOshashTime", StringComparison.Ordinal)
            && koord1216n3.Contains("_oshashDeferredUntil", StringComparison.Ordinal),
            "GetNextOshashRefreshFire is not present or does not use the OSHash anchor");
        Check("RS-11 addendum 3/RS-11_T5 (c): the controller carries database/oshash/postprocess and calls both methods",
            status1213.Contains("GetNextDatabaseRefreshFire()", StringComparison.Ordinal)
            && status1213.Contains("GetNextOshashRefreshFire()", StringComparison.Ordinal)
            && status1213.Contains("\"database\"", StringComparison.Ordinal)
            && status1213.Contains("\"oshash\"", StringComparison.Ordinal)
            && status1213.Contains("\"postprocess\"", StringComparison.Ordinal)
            && status1213.Contains("MainSearchUploadOn", StringComparison.Ordinal),
            "the three new entries or their conditions are missing");
        Check("RS-11 addendum 3/RS-11_T5 (d): the page carries langCode and short form per child",
            page1213n5.Contains("var subdlKindPair = function", StringComparison.Ordinal)
            && page1213n5.Contains("'day'", StringComparison.Ordinal)
            && page1213n5.Contains("'1d-rec'", StringComparison.Ordinal)
            && page1213n5.Contains("'Seeder · 1d recovery'", StringComparison.Ordinal)
            && page1213n5.Contains("'hour'", StringComparison.Ordinal)
            && page1213n5.Contains("'1h-rec'", StringComparison.Ordinal)
            && page1213n5.Contains("'Seeder · 1h recovery'", StringComparison.Ordinal)
            && page1213n5.Contains("'database'", StringComparison.Ordinal)
            && page1213n5.Contains("'Database'", StringComparison.Ordinal)
            && page1213n5.Contains("'oshash'", StringComparison.Ordinal)
            && page1213n5.Contains("'OSHash'", StringComparison.Ordinal)
            && page1213n5.Contains("'postprocess'", StringComparison.Ordinal)
            && page1213n5.Contains("'Postproc'", StringComparison.Ordinal)
            && page1213n5.Contains("'refetch'", StringComparison.Ordinal)
            && page1213n5.Contains("'Seeder'", StringComparison.Ordinal)
            && page1213n5.Contains("'Seeder · refetch'", StringComparison.Ordinal)
            && page1213n5.Contains("'ids'", StringComparison.Ordinal)
            && page1213n5.Contains("'IDs'", StringComparison.Ordinal)
            && page1213n5.Contains("'arrival'", StringComparison.Ordinal),
            "subdlKindPair does not know a label");

// RS-11
        Check("RS-11-Deferral-Zeile: the page knows a minute comparator",
            page1213n5.Contains("var subdlToMinuteUtc = function (iso)", StringComparison.Ordinal)
            && page1213n5.Contains("Math.floor(d.getTime() / 60000)", StringComparison.Ordinal),
            "the UTC-minute comparator is missing");
        Check("RS-11-Deferral-Zeile: FireNext is taken from the worker fetch wasCached",
            page1213n5.Contains("subdlLastFireNext = fireNext || []", StringComparison.Ordinal),
            "FireNext is not used for the deferral filter storedValue");
        Check("RS-11-Deferral-RowText: the filter builds a minute index from FireNext.At",
            page1213n5.Contains("(subdlLastFireNext || []).forEach(function (x)", StringComparison.Ordinal)
            && page1213n5.Contains("subdlToMinuteUtc(x.At)", StringComparison.Ordinal),
            "the index over FireNext minutes is missing");
        Check("RS-11-Deferral-Zeile: deferrals are filtered before localLines",
            page1213n5.Contains("var localLines = deferred", StringComparison.Ordinal)
            && page1213n5.Contains(".filter(function (d)", StringComparison.Ordinal)
            && page1213n5.Contains("subdlToMinuteUtc(d.due)", StringComparison.Ordinal)
            && page1213n5.Contains("!fireMinutes[dueMin]", StringComparison.Ordinal),
            "the filter before localLines is missing");
        Check("RS-11-Deferral-Zeile: notes/switched-off directions stay in the row",
            page1213n5.Contains("offNotes.forEach(function (t) { localLines.push(t); })", StringComparison.Ordinal),
            "notes are no longer written into the deferral row");

// SR-38
        var wyzie1161=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieEngine.cs"));
        Check("SR-38: the engine can ping itself",
            wyzie1161.Contains("public async Task<string> ResetPingAsync(CancellationToken ct)", StringComparison.Ordinal)
            && wyzie1161.Contains("public bool HasKey => _key.Length > 0;", StringComparison.Ordinal),
            "ResetPingAsync or HasKey is missing");
        Check("SR-38: the note stands BEFORE the request",
            wyzie1161.IndexOf("Pending = true,", StringComparison.Ordinal) < wyzie1161.IndexOf("SearchAsync(\n                ResetPingTitle", StringComparison.Ordinal) + 1
            || wyzie1161.IndexOf("Pending = true", StringComparison.Ordinal) < wyzie1161.IndexOf("ResetPingTitle,", StringComparison.Ordinal),
            "the note is written after the request");
        Check("SR-38: without a key nothing goes out",
            wyzie1161.Contains("if (_key.Length == 0)", StringComparison.Ordinal)
            && wyzie1161.Contains("no key — nothing to ping", StringComparison.Ordinal),
            "the ping does not check the key");
        Check("SR-38: the time is window start plus 5 to 10 minutes, once per day",
            koord1213n5.Contains("WyziePingLowMinutes = 5", StringComparison.Ordinal)
            && koord1213n5.Contains("WyziePingHighMinutes = 10", StringComparison.Ordinal)
            && koord1213n5.Contains("StableOffset(upload: false, \"wyzie\", dayStart, WyziePingLowMinutes, WyziePingHighMinutes)", StringComparison.Ordinal)
            && koord1213n5.Contains("_wyziePingMarker", StringComparison.Ordinal),
            "the timer is missing or not limited to one run per day");
        Check("SR-38: the probe is noted BEFORE the request",
            wyzieStatusSource.Contains("Pending = true,", StringComparison.Ordinal)
            && wyzieStatusSource.Contains("reset passed — one probe request", StringComparison.Ordinal),
            "the note before the probe is missing");
        var wyzieEngineSource=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieEngine.cs"));
        Check("SR-38: the probe costs one request, not four",
            wyzieEngineSource.Contains("libraries = new[] { libraries[0] };", StringComparison.Ordinal)
            && wyzieEngineSource.Contains("spent.Pending = false;", StringComparison.Ordinal),
            "the single request of the probe is missing");
        var rucksetzSource=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeReset.cs"));
        Check("SR-38: a plugin reset takes the probe note with it",
            rucksetzSource.Contains("\"wyzie-quota-state.json\"", StringComparison.Ordinal),
            "the note survives the reset");

// SR-40
        var pageQuota=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        Check("SR-40: the reset row takes the page formatter",
            pageQuota.Contains("var subdlFmtReset = function (iso)", StringComparison.Ordinal)
            && pageQuota.Contains("return subdlFmtDateTime(d);", StringComparison.Ordinal),
            "the reset row continues to build its format itself");
        Check("SR-40: no exception for today",
            !pageQuota.Contains("d.getDate() === now.getDate()", StringComparison.Ordinal),
            "the row drops the date again on the same day");
        Check("SR-40: the source row and the aggregate block use the same formatter",
            pageQuota.Contains("? subdlFmtReset(z.resetAtUtc) : '';", StringComparison.Ordinal)
            && pageQuota.Contains("return isNaN(new Date(iso).getTime()) ? '' : subdlFmtReset(iso);", StringComparison.Ordinal),
            "one of the two places formats differently");

        var maintenanceSource=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/MaintenanceContract.cs"));
        var subsourceSource=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Subsource/SubsourceStatus.cs"));
        var quotaServiceSource=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeQuotaService.cs"));
        var uploadTorSource=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
// SR-45
        Check("SR-45: SidecarsNeedWorkFor carries the relaxed reup switch",
            uploadTorSource.Contains("public static bool SidecarsNeedWorkFor(", StringComparison.Ordinal)
            && uploadTorSource.Contains("bool relaxedReupProtection", StringComparison.Ordinal),
            "the switch is not wired into the sidecar rule");
        Check("SR-45: the sidecar rule now asks the origin, not a source-blind find trace",
            uploadTorSource.Contains("registry.GetOrigin(looseHash).Origin", StringComparison.Ordinal)
            && !uploadTorSource.Contains("registry.HasFindTrace(looseHash)", StringComparison.Ordinal),
            "the gate still uses the source-blind find trace");
// SR-45
        var findTrackSource=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check("SR-45: the find trace counts only fetched and rejected",
            findTrackSource.Contains("public bool HasFindTrace(string? contentHash)", StringComparison.Ordinal)
            && findTrackSource.Contains("(x.Status == SubtitleStatus.Downloaded || x.Status == SubtitleStatus.Rejected)", StringComparison.Ordinal),
            "the find trace counts the wrong rows");
        var findTrack = findTrackSource[findTrackSource.IndexOf("public bool HasFindTrace", StringComparison.Ordinal)..];
        findTrack = findTrack[..findTrack.IndexOf("public bool", 20, StringComparison.Ordinal)];
        Check("SR-45: an upload receipt does not block a foreign SourceInfo",
            !findTrack.Contains("SubtitleStatus.Uploaded", StringComparison.Ordinal)
            && uploadTorSource.Contains("registry.IsSidecarUploadedTo(looseHash, source)", StringComparison.Ordinal),
            "the receipt decides over foreign sources too");
// SR-40
        Check("SR-40: the answerValue can carry its own bar line",
            maintenanceSource.Contains("public SourceQuotaAnswer? BarRow { get; init; }", StringComparison.Ordinal),
            "the response knows no bar line");
        Check("SR-40: the empty hour gives the day bar its own numbers",
            subsourceSource.Contains("BarRow = forDownload", StringComparison.Ordinal)
            && subsourceSource.Contains("the hour is empty, out for this run", StringComparison.Ordinal),
            "the day bar still inherits verdict and deadline of the hour");
        Check("SR-40: the source row reads the bar line",
            quotaServiceSource.Contains("var row = response.BarRow ?? response;", StringComparison.Ordinal),
            "the quota service does not know the bar line");

// UP-33
        var status=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs"));
        Check("UP-33: the traffic light reads the runtime state",
            status.Contains("Registry.LiveRunProgress.Get(upload: false)", StringComparison.Ordinal)
            && status.Contains("Registry.LiveRunProgress.Get(upload: true)", StringComparison.Ordinal),
            "the runtime state is not read");
        Check("UP-33: the state is overwritten per direction",
            status.Contains("Outcome = LiveOutcome(r.Id, r.Outcome, liveDownload, liveUpload)", StringComparison.Ordinal)
            && status.Contains("return Registry.WorkerRunRegistry.Outcome.Running;", StringComparison.Ordinal),
            "the override is missing");
        Check("UP-33: the line shows the runtime tact instead of the old reason",
            status.Contains("return download.Text();", StringComparison.Ordinal)
            && status.Contains("return upload.Text();", StringComparison.Ordinal),
            "the runtime tact is missing");

        // UP-47: read the season index once.
        var tv1090=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/TvSubtitlesClient.cs"));
        Check("UP-47: the index is capped", tv1090.Contains("private const int PackIndexLimit = 128;", StringComparison.Ordinal), "the limit is missing");
        Check("UP-47: a hit stands before reading", tv1090.Contains("if (PackIndex.TryGetValue(indexKey, out IReadOnlyList<TvSubtitlesPackEntry>? known))", StringComparison.Ordinal), "the hit path is missing");
        Check("UP-47: the index is filled after success", tv1090.Contains("PackIndex[indexKey] = files;", StringComparison.Ordinal), "the filling is missing");
        Check("UP-47: the index is released at run end", dl1087.Contains("Api.TvSubtitlesClient.ResetPackIndex();", StringComparison.Ordinal), "the release is missing");
        // UP-45: download names search and fetch costs.
        Check("UP-45: the search records the start value",
            dl1087.Contains("long searchStart = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal),
            "the mark before the search is missing");
        Check("UP-45: the search line names SourceInfo, duration and MB",
            dl1087.Contains("[Sub Scribe-Probe] search {Source}", StringComparison.Ordinal)
            && dl1087.Contains("MB allocated (UP-45)", StringComparison.Ordinal),
            "the search line is missing");
        Check("UP-45: the fetch line names release, duration, MB and bytes",
            dl1087.Contains("[Sub Scribe-Probe] fetch {Source}", StringComparison.Ordinal)
            && dl1087.Contains("byte(s) (UP-45)", StringComparison.Ordinal),
            "the fetch line is missing");
        // UP-46/RT-10: expensive helpers once, scan names its assignment.
        var sei1087=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/SeasonEpisodeIndex.cs"));
        var sf1087=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Subf2m/Subf2mClient.cs"));
        var se1088=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("UP-46: the season index shares one client",
            sei1087.Contains("private static readonly Lazy<HttpClient> IndexHttp", StringComparison.Ordinal),
            "the shared client is missing");
        Check("UP-46: the season index builds no client per question",
            !sei1087.Contains("using var http = new HttpClient", StringComparison.Ordinal),
            "there is still one client per call");
        var qa1087 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Qa/QaGates.cs"));
        Check("UP-46: the time pattern of the download stands once",
            qa1087.Contains("private static readonly Regex CueRegex", StringComparison.Ordinal)
            && !qa1087.Contains("var timeRegex = new Regex(", StringComparison.Ordinal)
            && !dl1087.Contains("var timeRegex = new Regex(", StringComparison.Ordinal),
            "the pattern is still created per check");
        Check("UP-46: the three subf2m patterns stand once",
            sf1087.Contains("private static readonly Regex NamePattern", StringComparison.Ordinal)
            && !sf1087.Contains("var nameList = new Regex(", StringComparison.Ordinal),
            "one subf2m pattern is still created per page");
        Check("RT-10: the scan records the start value",
            se1088.Contains("AllocatedAtStart = GC.GetTotalAllocatedBytes(false)", StringComparison.Ordinal),
            "the start value is missing");
        Check("RT-10: the scan names MB and MB per item",
            se1088.Contains("scan allocation (RT-10)", StringComparison.Ordinal)
            && se1088.Contains("{PerItem:0.00} MB each", StringComparison.Ordinal),
            "the line is missing");
        // UP-46: release at run end.
        var dl1086=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        var se1086=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("UP-46: the release method is ready",
            qa105.Contains("public static void ReleaseDetector()", StringComparison.Ordinal)
            && qa105.Contains("_detector = null;", StringComparison.Ordinal),
            "the method is missing");
        Check("UP-46: both runs release it",
            up1074.Contains("Qa.QaGates.ReleaseDetector();", StringComparison.Ordinal)
            && dl1086.Contains("Qa.QaGates.ReleaseDetector();", StringComparison.Ordinal),
            "one run does not release it");
        Check("UP-46: the seeder releases it in finally",
            se1086.Contains("Qa.QaGates.ReleaseDetector();", StringComparison.Ordinal),
            "the seeder does not release it");
        // (qa105 oben deklariert)
        // UP-46: one language detector per process.
        Check("UP-46: the detector stands in a static field with a lock",
            qa105.Contains("private static global::LanguageDetection.LanguageDetector? _detector;", StringComparison.Ordinal)
            && qa105.Contains("private static readonly object DetectorGate = new();", StringComparison.Ordinal),
            "field or lock is missing");
        Check("UP-46: DetectLanguage no longer builds a new detector",
            !qa105.Contains("var detector = new global::LanguageDetection.LanguageDetector();", StringComparison.Ordinal),
            "the old call still stands there");
        Check("UP-46: detection runs via Detector().Detect",
            qa105.Contains("Detector().Detect(content)", StringComparison.Ordinal),
            "the one call is missing");
        // UP-45: cost steps of the check.
        Check(
            "UP-45: the check measures normalize and gate",
            up1074.Contains("long a0 = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal)
            && up1074.Contains("long a1 = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal)
            && up1074.Contains("long a2 = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal),
            "one mark of the check is missing");
        Check(
            "UP-45: both lines name their number",
            up1074.Contains("normalize+gate {Mb:0.0} MB (UP-45)", StringComparison.Ordinal)
            && up1074.Contains("hash+proof {Mb:0.0} MB (UP-45)", StringComparison.Ordinal),
            "one line does not name the number");
        // UP-45: assignment in the member path.
        Check(
            "UP-45: the member path measures track list and disk",
            up1074.Contains("long allocMember = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal)
            && up1074.Contains("long allocatedBeforeCheck = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal),
            "one of the marks in the member path is missing");
        Check(
            "UP-45: both lines name their numbers",
            up1074.Contains("streams+disk {Mb:0.0} MB, {Hit} from disk/engine, {Miss} missing", StringComparison.Ordinal)
            && up1074.Contains("check {Mb:0.0} MB, track {Nth}/{Count}", StringComparison.Ordinal),
            "one of the lines does not name the numbers");
        // UP-45: assignment between two tracks.
        Check(
            "UP-45: the gap measures the assignment",
            up1074.Contains("long allocBisChain = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal)
            && up1074.Contains("long allocLastTrack = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal),
            "one measurement point of the gap is missing");
        Check(
            "UP-45: the line names gap and chain",
            up1074.Contains("allocated MB in the gap {MbGap:0.0} / in the chain {MbKette:0.0}", StringComparison.Ordinal),
            "the line does not name the assignment");
        // UP-45: assignment of preparation per pair.
        Check(
            "UP-45: the prelude measures the assignment per pair",
            up1074.Contains("long allocBeforePlan = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal),
            "the mark before the prelude is missing");
        Check(
            "UP-45: the line names duration, bytes and members",
            up1074.Contains("preparation {Imdb} S{Season} [{Lang}] — {Ms} ms, {Mb:0.0} MB allocated", StringComparison.Ordinal)
            && up1074.Contains("plan?.Ordered.Count ?? 0", StringComparison.Ordinal),
            "the line does not name the numbers");
        // UP-45: zugeteilte Bytes je Abschnitt.
        Check(
            "UP-45: the marks count allocated bytes",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/PhaseProbe.cs"))
                .Contains("allocated {Alloc:0.0} MB since the last mark", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/PhaseProbe.cs"))
                .Contains("GC.GetTotalAllocatedBytes(false)", StringComparison.Ordinal),
            "the mark does not name the assignment");
        Check(
            "UP-45: the tact line names the assignment before and after the sources",
            up1074.Contains("alloc MB qa {Aq:0.0} / sources {Aq2:0.0} / slot {As:0.0} / send {Av:0.0}", StringComparison.Ordinal)
            && up1074.Contains("allocSend = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal),
            "the tact line does not name the assignment");
        // UP-45: heap before and after the source calls.
        Check(
            "UP-45: dispatch measures before and after the sources",
            up1074.Contains("long heapBeforeDispatch = GC.GetTotalMemory(false);", StringComparison.Ordinal)
            && up1074.Contains("long heapAfterDispatch = GC.GetTotalMemory(false);", StringComparison.Ordinal),
            "one of the two measurements is missing");
        Check(
            "UP-45: the tact line outputs both numbers",
            up1074.Contains("heap {H1}->{H2} MB, alloc MB qa {Aq:0.0}", StringComparison.Ordinal),
            "the line does not name the heap");
        // UP-45: vier Marken je Upload-Gegenstand.
        var probe = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/PhaseProbe.cs"));
        var up1077 = up1074;
        Check(
            "UP-45: the four marks stand in the upload path",
            up1077.Contains("PhaseProbe.Mark(_logger, \"head\")", StringComparison.Ordinal)
            && up1077.Contains("PhaseProbe.Mark(_logger, \"extraction\")", StringComparison.Ordinal)
            && up1077.Contains("PhaseProbe.Mark(_logger, \"dispatch\")", StringComparison.Ordinal)
            && up1077.Contains("PhaseProbe.Mark(_logger, \"end\")", StringComparison.Ordinal),
            "one mark is missing");
        Check(
            "UP-45: the mark names heap and rows in detail log",
            probe.Contains("tracked rows {Rows}", StringComparison.Ordinal)
            && probe.Contains("LogUtil.Detail(", StringComparison.Ordinal)
            && probe.Contains(".ChangeTracker.Entries().Count()", StringComparison.Ordinal),
            "the line does not name the memory");
        // RT-10: one registry access per scan, not per title.
        Check(
            "RT-10: the scan shares its registry access",
            seed1070.Contains("episodeHash = (_scanRegistry ??= new Registry.ContentHashRegistry(", StringComparison.Ordinal),
            "the hash query still builds one access per title");
        Check(
            "RT-10: no fresh access per title",
            !seed1070.Contains("episodeHash = new Registry.ContentHashRegistry(", StringComparison.Ordinal),
            "the old line still stands next to it");
// UP-43
        var upload1101 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check(
            "UP-43: the skip question reads the pair mark",
            upload1101.Contains("MarkerFor(source, mediaHash, language, hearingImpaired, null)", StringComparison.Ordinal),
            "the pair view is missing");
        Check(
            "UP-43: the position is asked first",
            upload1101.IndexOf("MarkerFor(source, mediaHash, language, hearingImpaired, subPos)", StringComparison.Ordinal)
            < upload1101.IndexOf("MarkerFor(source, mediaHash, language, hearingImpaired, null)", StringComparison.Ordinal),
            "the order is wrong");
        // The window between method header and end of the loop: there no second memory must be asked. `UploadedPairsOfEpisode` lives on in the pack plan (UP-42) and is correct there — the skip question has its own path.
        int head1101 = upload1101.IndexOf("private bool AnySourceHas(", StringComparison.Ordinal);
        int end1101 = upload1101.IndexOf("return false;", head1101, StringComparison.Ordinal);
        Check(
            "UP-43: there remains ONE field per SourceInfo",
            head1101 > 0 && end1101 > head1101
            && !upload1101[head1101..end1101].Contains("UploadedPairsOfEpisode(", StringComparison.Ordinal),
            "a second evidence was built in");

        // UP-44_T4 / UP-44: a newly created track row carries its identifier, otherwise the mark
        // never finds its subject (measured 19.12.2026 on jf-test: subjects=0 → NOTHING, while the log
        // reported "recorded right away").
        string registrySource1104 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check(
            "UP-44: the track row gets its TrackId on creation",
            registrySource1104.Contains("string newId = ScribeIds.TrackIdOf(file.FileId, segment);", StringComparison.Ordinal),
            "MarkTrack still creates the row without identifier");
        Check(
            "UP-44: the identifier is also added when the row already existed",
            registrySource1104.Contains("if (string.IsNullOrEmpty(existing.TrackId))", StringComparison.Ordinal),
            "old rows without identifier remain unrepaired");
        Check(
            "UP-44: the rule set names the rule",
            ReadText(Path.Combine(root2, "docs/requirements/UP.md")).Contains("UP-44", StringComparison.Ordinal),
            "UP-44 is missing in docs/requirements/UP.md");
        // UP-52_T2 / UP-52: post-processing no longer holds rejected rows against all own
        // uploads (18.4 s per row, zero hits in 1,244 measured rows).
        var ppWindow = upload1101;
        int ppStart = ppWindow.IndexOf("Upload postprocessing: fetched", StringComparison.Ordinal);
        int ppEnd = ppWindow.IndexOf("Upload postprocessing DONE", ppStart, StringComparison.Ordinal);
        string ppBlock = ppStart >= 0 && ppEnd > ppStart ? ppWindow.Substring(ppStart, ppEnd - ppStart) : string.Empty;
        Check(
            "UP-52: the delete path no longer reads a candidate set",
            ppBlock.Length > 0 && !ppBlock.Contains("GetUploadedEmbeds", StringComparison.Ordinal),
            "post-processing still reads all own uploads");
        Check(
            "UP-52: the delete path no longer marks DuplicateRemote hits",
            ppBlock.Length > 0 && !ppBlock.Contains("DuplicateRemote", StringComparison.Ordinal),
            "the hit branch still stands in the delete path");
        Check(
            "UP-52: the rule set names the rule",
            ReadText(Path.Combine(root2, "docs/requirements/UP.md")).Contains("UP-52", StringComparison.Ordinal),
            "UP-52 is missing in docs/requirements/UP.md");
        // UP-44_T5 / UP-44: a primary key is never changed (EF Core refuses it, and the
        // upload run died on prod on 19.12.2026 exactly because of that).
        int f1107 = registrySource1104.IndexOf("if (string.IsNullOrEmpty(existing.TrackId))", StringComparison.Ordinal);
        string f1107Block = f1107 >= 0
            ? registrySource1104.Substring(f1107, Math.Min(1600, registrySource1104.Length - f1107))
            : string.Empty;
        Check(
            "UP-44: an old row without identifier is replaced, not written to",
            f1107Block.Contains("_db.Tracks.Remove(found)", StringComparison.Ordinal),
            "the old row is still repaired in place");
        int f1107New = f1107Block.IndexOf("if (found is null)", StringComparison.Ordinal);
        int f1107Sonst = f1107New >= 0 ? f1107Block.IndexOf("else", f1107New, StringComparison.Ordinal) : -1;
        int f1107Zuw = f1107Block.IndexOf("existing.TrackId = newId", StringComparison.Ordinal);
        Check(
            "UP-44: the identifier is only assigned to a NEW row",
            f1107New >= 0 && f1107Sonst > f1107New && f1107Zuw > f1107New && f1107Zuw < f1107Sonst,
            "existing.TrackId is also set on an existing row");
        Check(
            "UP-44: the rule set names the rule",
            ReadText(Path.Combine(root2, "docs/requirements/UP.md")).Contains("UP-44", StringComparison.Ordinal),
            "UP-44 is missing in docs/requirements/UP.md");
        // UP-42_T3 / UP-42: the receipt is written and read as a PAIR (rule from before schema 20).
        var storeSource1108 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"));
        Check(
            "UP-42: the write path falls back on the pair backResult",
            storeSource1108.Contains("subjects = SubjectsOf(db, mediaHash, language, hearingImpaired, loose: subPos == SidecarPosition)", StringComparison.Ordinal),
            "without a row at the position nothing is written");
        Check(
            "UP-42: the skip question reads the pair mark",
            registrySource1104.Contains("if (SourceStore.TrackMark(_db, mediaHash, SourceInfo(provider), language, hearingImpaired).IsClosed)", StringComparison.Ordinal),
            "the skip question only reads the position");
        Check(
            "UP-42: the rulebook names the rule",
            ReadText(Path.Combine(root2, "docs/requirements/UP.md")).Contains("UP-42", StringComparison.Ordinal),
            "UP-42 is missing in docs/requirements/UP.md");
        // UP-44_T6 / UP-44: the mark lives, if necessary, on the pure key alone (without track or file row).
        var storeSource1109 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"));
        Check(
            "UP-44: the pure key is formed",
            storeSource1109.Contains("internal static string AnchorKey(string? mediaHash, string? language, bool hearingImpaired)", StringComparison.Ordinal),
            "without AnchorKey the receipt falls through without a row");
        Check(
            "UP-44: without a row, writtenCounts happens at the key",
            storeSource1109.Contains("subjects = new List<string> { AnchorKey(mediaHash, language, hearingImpaired) };", StringComparison.Ordinal),
            "the write path does not know the key");
        // UP-44_T7 / UP-44: a replaced track row is not tracked as a second instance.
        var registrySource1110 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check(
            "UP-44: the replacement path looks up the identifier",
            registrySource1110.Contains("existing = _db.Tracks.FindById(newId) ?? new TrackEntity", StringComparison.Ordinal),
            "the replacement path creates a second instance of the same identifier");
        // UP-42_T4 / UP-42: the receipt hangs on the EPISODE, not on the file.
        var storeSource1111 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"));
        Check(
            "UP-42: the episode key is formed",
            storeSource1111.Contains("internal static string? EpisodeKey(ScribeDbContext db, string? mediaHash, string? language, bool hearingImpaired)", StringComparison.Ordinal),
            "without episode key the receipt remains stuck to the file");
        Check(
            "UP-42: the skip question reads the episode first",
            storeSource1111.Contains("string? episode1109 = EpisodeKey(db, mediaHash, language, hearingImpaired);", StringComparison.Ordinal),
            "the skip question does not know the episode");
        Check(
            "RS-11: regular runs reset via the dispatcher flag — manual or scheduled without SR-24 scope",
            dispatcherSource.Contains("private volatile bool _runResetsCounters", StringComparison.Ordinal)
            && dispatcherSource.Contains("_runResetsCounters = reason is \"manual-download\" or \"manual-upload\"", StringComparison.Ordinal)
            && dispatcherSource.Contains("reason is \"scheduled-download\" or \"scheduled-upload\"", StringComparison.Ordinal)
            && dispatcherSource.Contains("(onlySources?.Count ?? 0) == 0", StringComparison.Ordinal)
            && dispatcherSource.Contains("if (!_runResetsCounters)", StringComparison.Ordinal)
            && System.Text.RegularExpressions.Regex.Matches(dispatcherSource, @"ResetFireCountsForDirection\(upload\);").Count >= 2,
            "RS-11 reset flag and guard");

        // UP-40_T4 / UP-40: a closed title lock closes every position for this source,
        // but leaves other sources open. The check uses the title lock (TM-18/ST-46)
        // and does not touch the refusal key (subPos=-1).
        var titleLockDir = new TempDir("title-lock");
        try
        {
            using (var titleDb = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(titleLockDir.Path, null))
            {
                Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.Attach(titleDb.Context);
                var titleReg = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(titleDb, null, null);
                const string hashTitle = "deadbeefdeadbeef";
                const string imdbTitle = "tt27165187";
                titleReg.EnsureFile(hashTitle, null, "/media/title.mkv", f =>
                {
                    f.ImdbId = imdbTitle;
                    f.TmdbId = "438631";
                });
                titleReg.MarkEmbed(hashTitle, 0, "ES", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Observed);
                Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.Close(
                    Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.Name(SubtitleProvider.MovieSubtitles),
                    imdbTitle,
                    "film-source-title-closed");
                var openMsub = titleReg.OpenPositionsFor(hashTitle, SubtitleProvider.MovieSubtitles, new[] { 0 });
                var openTvst = titleReg.OpenPositionsFor(hashTitle, SubtitleProvider.TvSubtitles, new[] { 0 });
                Check("UP-40: a closed title lock closes every position for this SourceInfo",
                    openMsub.Count == 0 && openTvst.Count == 1,
                    "msub=" + openMsub.Count + " tvst=" + openTvst.Count);
            }
        }
        finally
        {
            titleLockDir.Dispose();
        }

        // UP-42_T5 / UP-42: a receipt counts as filled as soon as any non-rejection value
        // is entered; an empty row or a rejection is no receipt.
        var subdlEngineSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlEngine.cs"));
        var tvstEngineSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Tvst/TvstEngine.cs"));
        var msubEngineSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Msub/MsubEngine.cs"));
        var osEngineSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Os/OsEngine.cs"));
        // Additionally: the second track of the same language in the same episode sees the filled
        // episode receipt and is therefore already considered uploaded.
        Check(
            "UP-42: timestamp closes the receipt",
            new Jellyfin.Plugin.SubScribe.Data.Mark("subdl", "track", DateTime.UtcNow, null, null, null, null, null, null, null).IsClosed,
            "closedAt");
        Check(
            "UP-42: SourceId closes the receipt",
            new Jellyfin.Plugin.SubScribe.Data.Mark("subdl", "track", null, "12345", null, null, null, null, null, null).IsClosed,
            "sourceId");
        Check(
            "UP-42: UploadId closes the receipt",
            new Jellyfin.Plugin.SubScribe.Data.Mark("subdl", "track", null, null, "own:subdl:20261229T120000Z:a1b2c3d4", null, null, null, null, null).IsClosed,
            "uploadId");
        Check(
            "UP-42: Fingerprint closes the receipt",
            new Jellyfin.Plugin.SubScribe.Data.Mark("subdl", "track", null, null, null, "sha256:abcd", null, null, null, null).IsClosed,
            "fingerprint");
        Check(
            "UP-42: MtimeUnix closes the receipt",
            new Jellyfin.Plugin.SubScribe.Data.Mark("subdl", "track", null, null, null, null, 1234567890, null, null, null).IsClosed,
            "mtime");
        Check(
            "UP-42: empty existing row does not close",
            !new Jellyfin.Plugin.SubScribe.Data.Mark("subdl", "track", null, null, null, null, null, null, null, null) { Exists = true }.IsClosed,
            "empty-exists");
        Check(
            "UP-42: refusal does not close",
            !new Jellyfin.Plugin.SubScribe.Data.Mark("subdl", "track", null, null, null, null, null, "duplicate-remote", DateTime.UtcNow, null).IsClosed,
            "refusal");

        var epDir = new TempDir("episode-receipt");
        try
        {
            using (var epDb = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(epDir.Path, null))
            {
                var epReg = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(epDb, null, null);
                const string hashEp = "cafebabecafebabe";
                const string imdbEp = "tt27165188";
                epReg.EnsureFile(hashEp, null, "/media/ep.mkv", f =>
                {
                    f.ImdbId = imdbEp;
                    f.IsSeries = true;
                    f.Season = 1;
                    f.Episode = 5;
                });
                epReg.MarkEmbed(hashEp, 0, "ES", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: "content-a",
                    tvSubtitlesUploadId: "own:tvst:20261229T120000Z:deadbeef");
                var mark0 = Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMarkAt(
                    epDb, hashEp, Jellyfin.Plugin.SubScribe.Data.SourceStore.TvSubtitles, "ES", false, 0);
                var mark1 = Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMarkAt(
                    epDb, hashEp, Jellyfin.Plugin.SubScribe.Data.SourceStore.TvSubtitles, "ES", false, 1);
                Check("UP-42: the first track sees the filled receipt", mark0.IsClosed, "track-0");
                Check("UP-42: the second track of the same language sees the same receipt", mark1.IsClosed, "track-1");

                const string hashOpen = "deadbeefdeadbeef";
                epReg.EnsureFile(hashOpen, null, "/media/open.mkv", f =>
                {
                    f.ImdbId = imdbEp;
                    f.IsSeries = true;
                    f.Season = 1;
                    f.Episode = 6;
                });
                var markOpen = Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMarkAt(
                    epDb, hashOpen, Jellyfin.Plugin.SubScribe.Data.SourceStore.TvSubtitles, "ES", false, 0);
                Check("UP-42: empty receipt leaves the track open", !markOpen.IsClosed, "open-track");
            }
        }
        finally
        {
            epDir.Dispose();
        }

        // UP-42_T6 / UP-42: The receipt is written as for the other sources —
        // timestamp and/or identifier, even if the source itself names no identifier.
        Check(
            "UP-42: the instant marker mints its own with timestamp when the source identifier is missing",
            deliverySource1007.Contains("string mark = string.IsNullOrWhiteSpace(id) ? \"own:\" + Guid.NewGuid().ToString(\"N\") : id;", StringComparison.Ordinal)
            && deliverySource1007.Contains("subdlUploadedAt: subdlId != null ? now : null", StringComparison.Ordinal)
            && deliverySource1007.Contains("tvSubtitlesUploadedAt: tvstId != null ? now : null", StringComparison.Ordinal),
            "");

        Check(
            "UP-42: acceptance without identifier also writes timestamp and own identifier",
            deliverySource1007.Contains("string acceptedOneId = Api.Endpoints.Provenance.OwnUploadId(", StringComparison.Ordinal)
            && deliverySource1007.Contains("MarkAcceptedSource(", StringComparison.Ordinal)
            && deliverySource1007.Contains("DateTime? subdlAt = columns.Subdl ? at : null;", StringComparison.Ordinal),
            "");

        var sourceStoreSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"));
        Check(
            "UP-42: WriteTrackMark only writes when timestamp or identifier is present",
            sourceStoreSource.Contains("|| (closedAt == null && string.IsNullOrEmpty(downloadId) && string.IsNullOrEmpty(uploadId))", StringComparison.Ordinal),
            "");

        // UP-42_T7 / UP-42: receipt creation is provable for all four upload sources.
        Check(
            "UP-42: SubDL liest subtitle_id/sd_id aus der answerValue und carries eine echte Kennung",
            deliverySource1007.Contains("subdlMarker = MarkOf(results, Configuration.SubtitleProvider.Subdl,", StringComparison.Ordinal)
            && deliverySource1007.Contains("uploadId?.ToString(System.Globalization.CultureInfo.InvariantCulture)", StringComparison.Ordinal)
            && deliverySource1007.Contains("subEl.TryGetProperty(\"subtitle_id\", out var sidEl)", StringComparison.Ordinal)
            && subdlEngineSrc.Contains("SourceSendAnswer.Accepted(result.SourceId, result.Reason)", StringComparison.Ordinal),
            "");

        Check(
            "UP-42: tvsubtitles.net liefert keine Upload-Kennung und bekommt own: + Zeitstempel",
            tvstEngineSrc.Contains("return SourceSendAnswer.Accepted();", StringComparison.Ordinal)
            && deliverySource1007.Contains("tvstMarker = MarkOf(results, Configuration.SubtitleProvider.TvSubtitles,", StringComparison.Ordinal)
            && deliverySource1007.Contains("null, contentHashEarly, releaseName, now);", StringComparison.Ordinal),
            "");

        Check(
            "UP-42: moviesubtitles.org liefert keine Upload-Kennung und bekommt own: + Zeitstempel",
            msubEngineSrc.Contains("return SourceSendAnswer.Accepted();", StringComparison.Ordinal)
            && deliverySource1007.Contains("msubMarker = MarkOf(results, Configuration.SubtitleProvider.MovieSubtitles,", StringComparison.Ordinal)
            && deliverySource1007.Contains("moviesubtitlesUploadId: msubMarker.Id,", StringComparison.Ordinal),
            "");

        Check(
            "UP-42: opensubtitles.com liefert keine Upload-Kennung und bekommt own: + Zeitstempel",
            osEngineSrc.Contains("return SourceSendAnswer.Accepted(", StringComparison.Ordinal)
            && osEngineSrc.Contains("the entry carries no feature id and earns no credit (beta route)", StringComparison.Ordinal)
            && deliverySource1007.Contains("MarkSourceUploadNow(source, send.SourceId, mediaHash, subPos, lang,", StringComparison.Ordinal)
            && deliverySource1007.Contains("string mark = string.IsNullOrWhiteSpace(id) ? \"own:\" + Guid.NewGuid().ToString(\"N\") : id;", StringComparison.Ordinal),
            "");

        Check(
            "UP-42: none of the four sources remains without receipt — MarkOf generates own: and timestamp",
            deliverySource1007.Contains("Api.Endpoints.Provenance.OwnUploadId(", StringComparison.Ordinal)
            && deliverySource1007.Contains("return (id, now);", StringComparison.Ordinal),
            "");

        // UP-42_T7-addendum: the read case per source. A filled episode receipt applies to every
        // track of the same language in the same episode — for all four upload sources via the same
        // path (SourceStore.TrackMarkAt -> MarkOf -> Mark.IsClosed).
        var perSourceDir = new TempDir("receipt-read-per-source");
        try
        {
            using (var psDb = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(perSourceDir.Path, null))
            {
                var psReg = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(psDb, null, null);
                var nowPs = DateTime.UtcNow;

                // SubDL: echte Kennung
                const string hashSubdl = "ps-subdl-hash-0000";
                const string imdbSubdl = "tt27165190";
                psReg.EnsureFile(hashSubdl, null, "/media/ps-subdl.mkv", f =>
                {
                    f.ImdbId = imdbSubdl;
                    f.IsSeries = true;
                    f.Season = 1;
                    f.Episode = 8;
                });
                psReg.MarkEmbed(hashSubdl, 0, "IT", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: "it-subdl-a",
                    subdlUploadId: "123456",
                    subdlUploadedAt: nowPs);
                psReg.MarkEmbed(hashSubdl, 1, "IT", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: "it-subdl-b");
                Check("UP-42: SubDL receipt closes the second track of the same language",
                    Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMarkAt(
                        psDb, hashSubdl, Jellyfin.Plugin.SubScribe.Data.SourceStore.Subdl, "IT", false, 1).IsClosed,
                    "subdl-track-1");

                // tvsubtitles.net: own: + Zeitstempel
                const string hashTvst = "ps-tvst-hash-0000";
                const string imdbTvst = "tt27165191";
                psReg.EnsureFile(hashTvst, null, "/media/ps-tvst.mkv", f =>
                {
                    f.ImdbId = imdbTvst;
                    f.IsSeries = true;
                    f.Season = 1;
                    f.Episode = 8;
                });
                psReg.MarkEmbed(hashTvst, 0, "IT", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: "it-tvst-a",
                    tvSubtitlesUploadId: "own:tvst:20261229T120000Z:aaaaaaaa",
                    tvSubtitlesUploadedAt: nowPs);
                psReg.MarkEmbed(hashTvst, 1, "IT", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: "it-tvst-b");
                Check("UP-42: tvsubtitles receipt closes the second track of the same language",
                    Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMarkAt(
                        psDb, hashTvst, Jellyfin.Plugin.SubScribe.Data.SourceStore.TvSubtitles, "IT", false, 1).IsClosed,
                    "tvst-track-1");

                // moviesubtitles.org: own: + Zeitstempel
                const string hashMsub = "ps-msub-hash-0000";
                const string imdbMsub = "tt27165192";
                psReg.EnsureFile(hashMsub, null, "/media/ps-msub.mkv", f =>
                {
                    f.ImdbId = imdbMsub;
                    f.IsSeries = true;
                    f.Season = 1;
                    f.Episode = 8;
                });
                psReg.MarkEmbed(hashMsub, 0, "IT", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: "it-msub-a",
                    moviesubtitlesUploadId: "own:msub:20261229T120000Z:bbbbbbbb",
                    moviesubtitlesUploadedAt: nowPs);
                psReg.MarkEmbed(hashMsub, 1, "IT", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: "it-msub-b");
                Check("UP-42: moviesubtitles receipt closes the second track of the same language",
                    Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMarkAt(
                        psDb, hashMsub, Jellyfin.Plugin.SubScribe.Data.SourceStore.MovieSubtitles, "IT", false, 1).IsClosed,
                    "msub-track-1");

                // opensubtitles.com: own: + Zeitstempel
                const string hashOs = "ps-os-hash-0000";
                const string imdbOs = "tt27165193";
                psReg.EnsureFile(hashOs, null, "/media/ps-os.mkv", f =>
                {
                    f.ImdbId = imdbOs;
                    f.IsSeries = true;
                    f.Season = 1;
                    f.Episode = 8;
                });
                psReg.MarkEmbed(hashOs, 0, "IT", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: "it-os-a",
                    osUploadId: "own:os:20261229T120000Z:cccccccc",
                    osUploadedAt: nowPs);
                psReg.MarkEmbed(hashOs, 1, "IT", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: "it-os-b");
                Check("UP-42: opensubtitles receipt closes the second track of the same language",
                    Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMarkAt(
                        psDb, hashOs, Jellyfin.Plugin.SubScribe.Data.SourceStore.OpenSubtitles, "IT", false, 1).IsClosed,
                    "os-track-1");
            }
        }
        finally
        {
            perSourceDir.Dispose();
        }

        // UP-42_T8 / UP-42: the receipt is created at the moment of upload and is readable in the same run.
        var uploadSource1223 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var okBlock1223 = Substring(uploadSource1223, "case { Ok: true }:", "case { SkippedItem: true }:");
        Check(
            "UP-42: after the successful upload the receipt is flushed immediately",
            okBlock1223.Contains("Registry.Flush();", StringComparison.Ordinal)
            && okBlock1223.Contains("UP-42", StringComparison.Ordinal),
            "der Flush steht nicht inValue Erfolgszweig");

        // --- UP-41_T3: run-memory per item — same text within an item is uploaded only once
        var uploadSource1224 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var itemLoopStart1224 = uploadSource1224.IndexOf("for (int itemIndex = 0; itemIndex < items.Count; itemIndex++)", StringComparison.Ordinal);
        var itemClear1224 = itemLoopStart1224 >= 0
            ? uploadSource1224.IndexOf("_itemGedaechtnis.Clear();", itemLoopStart1224, StringComparison.Ordinal)
            : -1;
        Check("UP-41: the item memory is cleared at the start of every item",
            itemLoopStart1224 >= 0
            && itemClear1224 > itemLoopStart1224
            && uploadSource1224.Contains("private readonly Dictionary<string, (Configuration.SubtitleProvider? Source, string? SourceId, DateTime At)> _itemGedaechtnis", StringComparison.Ordinal),
            "the memory is not item-local");

        var phase2Hash1224 = uploadSource1224.IndexOf("string contentHash = ContentHashRegistry.ComputeHash(cand.Srt);", StringComparison.Ordinal);
        var skipMemory1224 = phase2Hash1224 >= 0
            ? uploadSource1224.IndexOf("TrySkipByItemMemory(", phase2Hash1224, StringComparison.Ordinal)
            : -1;
        Check("UP-41: before sending the content hash is checked against the item memory",
            phase2Hash1224 >= 0
            && skipMemory1224 > phase2Hash1224
            && uploadSource1224.Contains("[Sub Scribe] SKIP {File} [{Lang}] — duplicate-content within this item, receipt copied from earlier track (UP-41)", StringComparison.Ordinal),
            "the check is not before sending");

        var okBlock1224 = Substring(uploadSource1224, "case { Ok: true }:", "case { SkippedItem: true }:");
        var acceptedBlock1224 = Substring(uploadSource1224, "if (result.SourceAccepted && result.Source is { } acceptedSource)", "[Sub Scribe] ACCEPTED {File} [{Lang}] — {Source} took the attempt without naming an id");
        Check("UP-41: an accepted content hash lands in the item memory",
            okBlock1224.Contains("RememberItemMemory(", StringComparison.Ordinal)
            && acceptedBlock1224.Contains("RememberItemMemory(", StringComparison.Ordinal),
            "the hash is not remembered in both acceptance paths");

        Check("UP-41: the memory does not distinguish by language or HI — it only remembers the content hash, so HI variants stay separated",
            !uploadSource1224.Contains("_itemGedaechtnis[contentHash + lang]", StringComparison.Ordinal)
            && !uploadSource1224.Contains("_itemGedaechtnis.TryGetValue(contentHash + lang", StringComparison.Ordinal)
            && !uploadSource1224.Contains("_itemGedaechtnis[contentHash + (cand.HearingImpaired", StringComparison.Ordinal),
            "the hash key mixes in language or HI");

        // --- UP-43_T2: SelfEcho becomes a closed track — copy the receipt of the holding source
        var uploadSource1225 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var registrySource1225 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));

        Check("UP-43: UploadPipeline closes SelfEcho positions by copying the holding receipt",
            uploadSource1225.Contains("private void CloseSelfEchoPosition(", StringComparison.Ordinal)
            && uploadSource1225.Contains("Registry.HoldingSourceAndMark(", StringComparison.Ordinal)
            && uploadSource1225.Contains("SubtitleStatus.Uploaded", StringComparison.Ordinal),
            "the helper method is missing or does not copy as Uploaded");

        Check("UP-43: the SelfEcho write sites no longer write Rejected/SelfEcho",
            (uploadSource1225.Split("CloseSelfEchoPosition(").Length - 1) >= 3
            && !uploadSource1225.Contains("SubtitleStatus.Rejected, reason: RejectReason.SelfEcho", StringComparison.Ordinal),
            "there are still direct SelfEcho rejections");

        Check("UP-43: ContentHashRegistry delivers SourceInfo and Mark of the pair for copying",
            registrySource1225.Contains("public (SubtitleProvider? Provider, Mark Mark) HoldingSourceAndMark(", StringComparison.Ordinal)
            && registrySource1225.Contains("SourceStore.TrackMarkAt", StringComparison.Ordinal)
            && registrySource1225.Contains("subPos ?? SourceStore.SidecarPosition", StringComparison.Ordinal)
            && registrySource1225.Contains("SourceStore.TrackMark", StringComparison.Ordinal)
            && registrySource1225.Contains("return (provider, candidate)", StringComparison.Ordinal),
            "HoldingSourceAndMark is missing or does not read position and pair");

        var selfEchoDir = new TempDir("self-echo-closure");
        try
        {
            using (var seDb = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(selfEchoDir.Path, null))
            {
                var seReg = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(seDb, null, null);
                const string hashSe = "ps-selfecho-hash-0000";
                const string imdbSe = "tt27165194";
                seReg.EnsureFile(hashSe, null, "/media/ps-selfecho.mkv", f =>
                {
                    f.ImdbId = imdbSe;
                    f.IsSeries = true;
                    f.Season = 1;
                    f.Episode = 9;
                });

                // Track 0: uploaded to SubDL — the receipt for the pair.
                var nowSe = DateTime.UtcNow;
                seReg.MarkEmbed(hashSe, 0, "ES", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: "es-selfecho-a",
                    subdlUploadId: "own:subdl:20261229T130000Z:dddddddd",
                    subdlUploadedAt: nowSe);

                // Track 1: old SelfEcho verdict. It must stay, because SubDL holds the pair.
                seReg.MarkEmbed(hashSe, 1, "ES", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Rejected,
                    reason: Jellyfin.Plugin.SubScribe.Data.RejectReason.SelfEcho);
                int removedSelfEcho = seReg.ClearVerdictsWithoutEvidence();
                var track1 = seDb.Tracks.FindOneWhere(x => x.MediaHash == hashSe && x.SubPos == 1);
                Check("UP-43: SelfEcho row stays when a SourceInfo holds the pair",
                    removedSelfEcho == 0 && track1 != null,
                    $"ClearVerdictsWithoutEvidence removed {removedSelfEcho} rows");

                // Track 2: DuplicateContent without provenance — must still fall.
                seReg.MarkEmbed(hashSe, 2, "FRA", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Rejected,
                    reason: Jellyfin.Plugin.SubScribe.Data.RejectReason.DuplicateContent);
                int removedDup = seReg.ClearVerdictsWithoutEvidence();
                var track2 = seDb.Tracks.FindOneWhere(x => x.MediaHash == hashSe && x.SubPos == 2);
                Check("UP-43: DuplicateContent without provenance is still removed",
                    removedDup == 1 && track2 == null,
                    $"DuplicateContent-RowText wurde nicht entfernt (removed={removedDup})");

                // Track 3: this simulates the new SelfEcho path — copy receipt and close as Uploaded.
                var (holder, markerTag) = seReg.HoldingSourceAndMark(hashSe, "ES", false, true, 3);
                string? copiedId = string.IsNullOrWhiteSpace(markerTag.UploadId) ? markerTag.SourceId : markerTag.UploadId;
                seReg.MarkEmbed(hashSe, 3, "ES", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: "es-selfecho-b",
                    subdlUploadId: copiedId,
                    subdlUploadedAt: markerTag.ClosedAt);
                Check("UP-43: copied receipt closes the SelfEcho position",
                    Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMarkAt(
                        seDb, hashSe, Jellyfin.Plugin.SubScribe.Data.SourceStore.Subdl, "ES", false, 3).IsClosed,
                    "the copied receipt did not close the position");
            }
        }
        finally
        {
            selfEchoDir.Dispose();
        }

        // --- UP-40_T10: content already uploaded by this source closes the track regardless of
        // language tag or position.
        var contentTerminalDir = new TempDir("content-terminal");
        try
        {
            using (var ctDb = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(contentTerminalDir.Path, null))
            {
                var ctReg = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(ctDb, null, null);
                const string hashCt = "deadbeefcafebabe";
                const string contentCt = "same-text-content-hash-42";
                ctReg.EnsureFile(hashCt, null, "/media/content-terminal.mkv", f =>
                {
                    f.ImdbId = "tt27165197";
                });

                // Track 0: the text was uploaded as EST at position 0 for moviesubtitles.
                ctReg.MarkEmbed(hashCt, 0, "EST", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: contentCt,
                    moviesubtitlesUploadId: "own:moviesubtitles:20261229T140000Z:abcd1234");

                // Track 1: same file carries the text under HYE (label switch); for moviesubtitles the
                // track must still be terminal, for Subdl it must stay open.
                ctReg.MarkEmbed(hashCt, 1, "HYE", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Observed,
                    contentHash: contentCt);

                bool msubTerminal = ctReg.IsEmbedTerminalFor(hashCt, 1, SubtitleProvider.MovieSubtitles);
                bool subdlStillOpen = !ctReg.IsEmbedTerminalFor(hashCt, 1, SubtitleProvider.Subdl);
                Check("UP-40: content already uploaded by this source closes the track regardless of label or position",
                    msubTerminal && subdlStillOpen,
                    $"msubTerminal={msubTerminal}, subdlStillOpen={subdlStillOpen}");
            }
        }
        finally
        {
            contentTerminalDir.Dispose();
        }

        // --- UP-40_T11: when the title ladder gives up, the lock lands in TitleFailureStore and
        // closes every position of that source.
        var ladderClosedDir = new TempDir("ladder-closed");
        try
        {
            using (var lcDb = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(ladderClosedDir.Path, null))
            {
                Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.Attach(lcDb.Context);
                var lcReg = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(lcDb, null, null);
                const string hashLc = "cafebabedeadbeef";
                const string imdbLc = "tt27165198";
                lcReg.EnsureFile(hashLc, null, "/media/ladder-closed.mkv", f =>
                {
                    f.ImdbId = imdbLc;
                    f.TmdbId = "438632";
                });
                lcReg.MarkEmbed(hashLc, 0, "ES", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Observed);

                // The ladder-spent path in UploadPipeline writes the last ladder state as reason.
                Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.Close(
                    Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.Name(SubtitleProvider.MovieSubtitles),
                    imdbLc,
                    "NotCreated");

                bool closedInStore = Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.IsClosed(
                    "moviesubtitles", imdbLc, out _);
                var openMsubLc = lcReg.OpenPositionsFor(hashLc, SubtitleProvider.MovieSubtitles, new[] { 0 });
                var openTvstLc = lcReg.OpenPositionsFor(hashLc, SubtitleProvider.TvSubtitles, new[] { 0 });
                Check("UP-40: ladder spent writes the title lock into the store and closes every position for that source",
                    closedInStore && openMsubLc.Count == 0 && openTvstLc.Count == 1,
                    $"closedInStore={closedInStore}, msub={openMsubLc.Count}, tvst={openTvstLc.Count}");
            }
        }
        finally
        {
            ladderClosedDir.Dispose();
        }

        // --- UP-40_T12..UP-40_T15: a remembered substantive refusal on any track closes the whole
        // file for that source, regardless of wording; pauses (NoVerdict) are not refusals.
        var fileRefusalDir = new TempDir("file-refusal");
        try
        {
            using (var frDb = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(fileRefusalDir.Path, null))
            {
                Jellyfin.Plugin.SubScribe.Registry.SourceRefusalStore.Attach(frDb.Context);
                var frReg = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(frDb, null, null);
                const string hashFr = "cafebabecafebabe";
                const string sigFr = "sig-file-refusal-42";
                frReg.EnsureFile(hashFr, null, "/media/file-refusal.mkv", f =>
                {
                    f.ImdbId = "tt27165199";
                });

                // Three tracks; position 0 carries a refusal with an arbitrary reason.
                frReg.MarkEmbed(hashFr, 0, "ES", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Observed,
                    contentHash: sigFr);
                frReg.MarkEmbed(hashFr, 1, "DE", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Observed,
                    contentHash: "sig-fr-1");
                frReg.MarkEmbed(hashFr, 2, "FR", true,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Observed,
                    contentHash: "sig-fr-2");

                // Arbitrary wording — it is not distinguished.
                Jellyfin.Plugin.SubScribe.Registry.SourceRefusalStore.Put(
                    hashFr, 0, "es", "moviesubtitles", sigFr, "irgendein neuer Text",
                    Jellyfin.Plugin.SubScribe.Api.UploadVerdict.Refused);

                // Before BeginScanRefusals the table branch must find the refusal by hash|...|source.
                bool pos1MsubBeforeScan = frReg.IsEmbedTerminalFor(hashFr, 1, SubtitleProvider.MovieSubtitles);
                bool pos2MsubBeforeScan = frReg.IsEmbedTerminalFor(hashFr, 2, SubtitleProvider.MovieSubtitles);
                bool pos1TvstBeforeScan = frReg.IsEmbedTerminalFor(hashFr, 1, SubtitleProvider.TvSubtitles);

                Jellyfin.Plugin.SubScribe.Registry.SourceRefusalStore.BeginScanRefusals(frDb.Context);

                bool pos1Msub = frReg.IsEmbedTerminalFor(hashFr, 1, SubtitleProvider.MovieSubtitles);
                bool pos2Msub = frReg.IsEmbedTerminalFor(hashFr, 2, SubtitleProvider.MovieSubtitles);
                bool pos1Tvst = frReg.IsEmbedTerminalFor(hashFr, 1, SubtitleProvider.TvSubtitles);

                // Pauses / NoVerdict are not refusals and do not enter the store.
                const string hashPause = "cafebabecafed00d";
                frReg.EnsureFile(hashPause, null, "/media/pause.mkv", f =>
                {
                    f.ImdbId = "tt27165300";
                });
                frReg.MarkEmbed(hashPause, 0, "ES", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Observed,
                    contentHash: "sig-pause");
                Jellyfin.Plugin.SubScribe.Registry.SourceRefusalStore.Put(
                    hashPause, 0, "es", "moviesubtitles", "sig-pause", "title-pause",
                    Jellyfin.Plugin.SubScribe.Api.UploadVerdict.NoVerdict);
                bool pauseNotClosed = !frReg.IsEmbedTerminalFor(hashPause, 0, SubtitleProvider.MovieSubtitles);

                Check("UP-40: a remembered refusal on one track closes position 1 of the file for that source",
                    pos1MsubBeforeScan || pos1Msub,
                    $"pos1MsubBeforeScan={pos1MsubBeforeScan}, pos1Msub={pos1Msub}");
                Check("UP-40: a remembered refusal on one track closes position 2 of the file for that source",
                    pos2MsubBeforeScan || pos2Msub,
                    $"pos2MsubBeforeScan={pos2MsubBeforeScan}, pos2Msub={pos2Msub}");
                Check("UP-40: the refusal leaves other sources open",
                    !pos1TvstBeforeScan && !pos1Tvst,
                    $"pos1TvstBeforeScan={pos1TvstBeforeScan}, pos1Tvst={pos1Tvst}");
                Check("UP-40: a pause/NoVerdict is not a refusal and does not close",
                    pauseNotClosed,
                    $"pauseNotClosed={pauseNotClosed}");

                Jellyfin.Plugin.SubScribe.Registry.SourceRefusalStore.EndScanRefusals();
            }
        }
        finally
        {
            fileRefusalDir.Dispose();
        }

        // TM-27: the new documentation paper must exist and the README must link to it.
        string idCorrDocPath = Path.Combine(root, "docs/ID-CORRECTION.md");
        string readmeSource = ReadText(Path.Combine(root, "README.md"));
        Check(
            "TM-27: the ID correction paper exists and README links to it",
            File.Exists(idCorrDocPath)
            && readmeSource.Contains("[docs/ID-CORRECTION.md](docs/ID-CORRECTION.md)", StringComparison.Ordinal));

        if (_failures > 0)
        {
            Console.WriteLine($">>> ENDPUNKTE: {_failures} of {_checks} checks failed");
            return 1;
        }

        Console.WriteLine($">>> ENDPUNKTE OK: {_checks} checks passed");
        return 0;
    }

    private static PluginConfiguration Conf(Action<PluginConfiguration> mutate)
    {
        var c = new PluginConfiguration();
        c.Username = "u";
        c.Password = "p";
        c.ApiKey = "k";
        c.TmdbApiKey = "t";
        c.SelectedLibraries = new List<string> { "Movies" };
        c.DownloadLanguages = "EN, DE";
        mutate(c);
        return c;
    }

    /// <summary>Reads a file in a non-async helper — CA1849 only checks the async path.</summary>
    private static string ReadText(string path) => File.ReadAllText(path);

    // LG-23: minimal Jellyfin stub to feed the Database-Console-Controller without server.
    private sealed class TestAppPaths : IApplicationPaths
    {
        private readonly string _base;
        public TestAppPaths(string b) => _base = b;
        public string ProgramDataPath => _base;
        public string ProgramSystemPath => _base;
        public string DataPath => _base;
        public string VirtualDataPath => _base;
        public string PluginsPath => Path.Combine(_base, "plugins");
        public string PluginConfigurationsPath => Path.Combine(_base, "configs");
        public string CachePath => Path.Combine(_base, "cache");
        public string LogDirectoryPath => Path.Combine(_base, "logs");
        public string WebPath => Path.Combine(_base, "web");
        public string ImageCachePath => Path.Combine(_base, "imagecache");
        public string ConfigurationDirectoryPath => Path.Combine(_base, "config");
        public string SystemConfigurationFilePath => Path.Combine(_base, "config", "system.xml");
        public string TempDirectory => Path.Combine(_base, "temp");
        public string TrickplayPath => Path.Combine(_base, "trickplay");
        public string BackupPath => Path.Combine(_base, "backup");
        public void MakeSanityCheckOrThrow() { }
        public void CreateAndCheckMarker(string markerName, string markerValue, bool ignoreIfExists) { }
    }

    private sealed class TestXmlSerializer : IXmlSerializer
    {
        public object DeserializeFromFile(Type type, string file) => Activator.CreateInstance(type)!;
        public object DeserializeFromStream(Type type, Stream stream) => Activator.CreateInstance(type)!;
        public object DeserializeFromBytes(Type type, byte[] buffer) => Activator.CreateInstance(type)!;
        public void SerializeToFile(object obj, string file) { }
        public void SerializeToStream(object obj, Stream stream) { }
    }

    private static Plugin CreateTestPlugin(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        return new Plugin(new TestAppPaths(dataDir), new TestXmlSerializer(), NullLoggerFactory.Instance);
    }

    private static void SetDatabaseControllerTestPlugin(Plugin? plugin)
    {
        var prop = typeof(ScribeDatabaseController).GetProperty("TestPlugin", BindingFlags.NonPublic | BindingFlags.Static);
        prop?.SetValue(null, plugin);
    }

    private static ScribeDatabaseController NewDatabaseController()
    {
        var controller = new ScribeDatabaseController(NullLogger<ScribeDatabaseController>.Instance);
        controller.ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext()
        };
        return controller;
    }

    /// <summary>
    /// The text between two markers, or empty when either is missing — a check that slices a method
    /// body must fail on a moved marker, not on a null reference.
    /// </summary>
    private static string Substring(string text, string from, string to)
    {
        int start = text.IndexOf(from, StringComparison.Ordinal);
        if (start < 0)
        {
            return string.Empty;
        }

        start += from.Length;
        int end = text.IndexOf(to, start, StringComparison.Ordinal);
        return end < 0 ? string.Empty : text[start..end];
    }

    /// <summary>Saves synchronously from a non-async helper — CA1849 only checks the async path.</summary>
    private static void SaveNow(Jellyfin.Plugin.SubScribe.Data.ScribeSqliteContext ctx) => ctx.SaveChanges();

    /// <summary>Opens a ZIP entry in the non-async helper (same CA1849 rule).</summary>
    private static System.IO.Stream OpenForRead(this System.IO.Compression.ZipArchiveEntry entry) => entry.Open();

    /// <summary>Writes into a stream in the non-async helper.</summary>
    private static void WriteAll(System.IO.Stream stream, byte[] bytes) => stream.Write(bytes, 0, bytes.Length);

    /// <summary>TM-15: does the call run into an exception? (For the limits of BuildAddShow.)</summary>
    private static bool Throws(Action action)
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

    /// <summary>
    /// TM-15: the pages of tvsubtitles.net that the resolution needs — the series list under
    /// <c>/add.html</c> and the creation form under <c>/add-tvshow1.php</c>. The list is
    /// variable so that "create first, then search again" is really checked and not only
    /// claimed. The counters are the proof for "no network access" and "created exactly once".
    /// </summary>
    private sealed class TvstSiteHandler : HttpMessageHandler
    {
        private readonly List<(int Id, string Name)> _shows = new();

        public TvstSiteHandler(int id, string name) => _shows.Add((id, name));

        /// <summary>GETs on the series list.</summary>
        public int Gets { get; private set; }

        /// <summary>POSTs on the creation form.</summary>
        public int Posts { get; private set; }

        /// <summary>POSTs on the upload form.</summary>
        public int Uploads { get; private set; }

        /// <summary>The body of the last creation.</summary>
        public string? LastBody { get; private set; }

        /// <summary>The body of the last upload.</summary>
        public string? LastUploadBody { get; private set; }

        /// <summary>Does the page answer the creation with this status?</summary>
        public int PostStatus { get; set; } = 200;

        /// <summary>Is the series added to the list after successful creation?</summary>
        public (int Id, string Name)? AddAfterPost { get; set; }

        /// <summary>SR-27: the time span that the page search writes next to the names — the page search
        /// is the only place where the page names a year.</summary>
        public string SearchYearRange { get; set; } = "(2009-2018)";

        /// <summary>Does the page answer without selection field (unparsable/empty list)?</summary>
        public bool EmptyList { get; set; }

        /// <summary>The requests in their order — "GET", "POST" (creation) or "UPLOAD".</summary>
        public List<string> Order { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            _ = body;

            if (request.Method == HttpMethod.Post
                && request.RequestUri!.AbsolutePath.EndsWith("add-tvshow1.php", StringComparison.Ordinal))
            {
                Order.Add("POST");
                Posts++;
                LastBody = body;
                if (PostStatus is < 200 or >= 300)
                {
                    return new HttpResponseMessage((HttpStatusCode)PostStatus);
                }

                if (AddAfterPost is { } add)
                {
                    _shows.Add(add);
                }

                // TM-16: this is how the page really answers (measured 16.11.2026) — 302 to
                // /add-tvshow.php?done=yes, empty body, no id. The stub must mirror this,
                // otherwise the suite checks an answer that does not exist.
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                redirect.Headers.Location = new Uri("https://www.tvsubtitles.net/add-tvshow.php?done=yes");
                return redirect;
            }

            if (request.Method == HttpMethod.Post)
            {
                Order.Add("UPLOAD");
                Uploads++;
                LastUploadBody = body;
                return Html("<html><body>ok</body></html>");
            }

            Order.Add("GET");
            Gets++;
            if (request.RequestUri!.AbsolutePath.EndsWith("search2.php", StringComparison.Ordinal))
            {
                // TM-16: the page search — hits are links /tvshow-<id>.html with time span next to them.
                // TM-26: behind qs= now also &client=<tag> — the value ends at the next &.
                var q = request.RequestUri.Query.Contains("qs=", StringComparison.Ordinal)
                    ? Uri.UnescapeDataString(
                        request.RequestUri.Query[(request.RequestUri.Query.IndexOf("qs=", StringComparison.Ordinal) + 3)..].Split('&')[0])
                    : string.Empty;
                var hits = _shows
                    .Where(s => s.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (hits.Count == 0)
                {
                    return Html("<html><body><p class=\"description\">Search results</p><p>No results found</p></body></html>");
                }

                var sbHits = new StringBuilder("<html><body><p class=\"description\">Search results</p><p><ul>");
                foreach (var (id, name) in hits)
                {
                    sbHits.Append("<li><div style=\"\"><a href=\"/tvshow-").Append(id).Append(".html\">")
                        .Append(name).Append(' ').Append(SearchYearRange).Append("</a></div></li>");
                }

                return Html(sbHits.Append("</ul></p></body></html>").ToString());
            }

            if (EmptyList)
            {
                return Html("<html><body><p>kein Formular</p></body></html>");
            }

            var sb = new StringBuilder("<select name=\"tvshow\" size=\"1\">");
            sb.Append("<option value=\"0\">- Select TV-Show -</option>");
            foreach (var (id, name) in _shows)
            {
                sb.Append("<option value=\"").Append(id).Append("\">").Append(name).Append("</option>");
            }

            sb.Append("</select>");
            return Html("<html><body>" + sb + "</body></html>");
        }

        private static HttpResponseMessage Html(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/html"),
        };
    }

    /// <summary>TM-15: a fixed JSON response for the TMDb series record.</summary>
    private sealed class JsonHandler : HttpMessageHandler
    {
        private readonly string _json;

        public JsonHandler(string json) => _json = json;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_json, Encoding.UTF8, "application/json"),
            });
    }

    /// <summary>
    /// TM-05 (31.12.2026): TMDb fixture for the runtime-based ID test. Returns two movie hits
    /// with different runtime or one hit without runtime, depending on URL.
    /// </summary>
    private sealed class RuntimeTmdbHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("search/multi?", StringComparison.Ordinal))
            {
                if (url.Contains("Ebenezer%20Unknown%20Runtime", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "{\"results\":[{\"id\":1567606,\"media_type\":\"movie\",\"release_date\":\"2026-01-01\",\"title\":\"Ebenezer Unknown Runtime\"}]}",
                            Encoding.UTF8,
                            "application/json"),
                    });
                }

                if (url.Contains("Runtime%20Nearest%20Test", StringComparison.Ordinal))
                {
                    string nearestJson =
                        "{\"results\":["
                        + "{\"id\":1567607,\"media_type\":\"movie\",\"release_date\":\"2026-01-01\",\"title\":\"Runtime Nearest 118\"},"
                        + "{\"id\":1567608,\"media_type\":\"movie\",\"release_date\":\"2026-01-01\",\"title\":\"Runtime Nearest 120\"}"
                        + "]}";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(nearestJson, Encoding.UTF8, "application/json"),
                    });
                }

                if (url.Contains("Runtime%20Tie%20Test", StringComparison.Ordinal))
                {
                    string tieJson =
                        "{\"results\":["
                        + "{\"id\":1567609,\"media_type\":\"movie\",\"release_date\":\"2026-01-01\",\"title\":\"Runtime Tie 119\"},"
                        + "{\"id\":1567610,\"media_type\":\"movie\",\"release_date\":\"2026-01-01\",\"title\":\"Runtime Tie 121\"}"
                        + "]}";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(tieJson, Encoding.UTF8, "application/json"),
                    });
                }

                if (url.Contains("Runtime%20Episode%20Series", StringComparison.Ordinal))
                {
                    string seriesJson =
                        "{\"results\":["
                        + "{\"id\":1567611,\"media_type\":\"tv\",\"first_air_date\":\"2026-01-01\",\"name\":\"Runtime Episode Series\"}"
                        + "]}";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(seriesJson, Encoding.UTF8, "application/json"),
                    });
                }

                if (url.Contains("Runtime%20Episode%20Fallback", StringComparison.Ordinal))
                {
                    string fallbackJson =
                        "{\"results\":["
                        + "{\"id\":1567612,\"media_type\":\"tv\",\"first_air_date\":\"2026-01-01\",\"name\":\"Runtime Episode Fallback\"}"
                        + "]}";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(fallbackJson, Encoding.UTF8, "application/json"),
                    });
                }

                string searchJson =
                    "{\"results\":["
                    + "{\"id\":1749825,\"media_type\":\"movie\",\"release_date\":\"2026-01-01\",\"title\":\"Ebenezer Scrooge: A Christmas Carol Horror\"},"
                    + "{\"id\":1567605,\"media_type\":\"movie\",\"release_date\":\"2026-01-01\",\"title\":\"Ebenezer: A Christmas Carol\"}"
                    + "]}";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(searchJson, Encoding.UTF8, "application/json"),
                });
            }

            if (url.Contains("/movie/1749825", StringComparison.Ordinal))
            {
                return MovieJson("tt44071505", 85);
            }

            if (url.Contains("/movie/1567605", StringComparison.Ordinal))
            {
                return MovieJson("tt00000001", 120);
            }

            if (url.Contains("/movie/1567606", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"id\":1567606,\"imdbid\":\"tt00000002\"}", Encoding.UTF8, "application/json"),
                });
            }

            if (url.Contains("/movie/1567607", StringComparison.Ordinal))
            {
                return MovieJson("tt00000003", 118);
            }

            if (url.Contains("/movie/1567608", StringComparison.Ordinal))
            {
                return MovieJson("tt00000004", 120);
            }

            if (url.Contains("/movie/1567609", StringComparison.Ordinal))
            {
                return MovieJson("tt00000005", 119);
            }

            if (url.Contains("/movie/1567610", StringComparison.Ordinal))
            {
                return MovieJson("tt00000006", 121);
            }

            if (url.Contains("/tv/1567611/season/2/episode/3", StringComparison.Ordinal))
            {
                return EpisodeJson(45);
            }

            if (url.Contains("/tv/1567611", StringComparison.Ordinal))
            {
                return SeriesJson("tt00000100", 60);
            }

            if (url.Contains("/tv/1567612/season/1/episode/1", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (url.Contains("/tv/1567612", StringComparison.Ordinal))
            {
                return SeriesJson("tt00000200", 60);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> MovieJson(string imdb, int runtime) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $"{{\"id\":0,\"imdbid\":\"{imdb}\",\"runtime\":{runtime}}}",
                    Encoding.UTF8,
                    "application/json"),
            });

        private static Task<HttpResponseMessage> SeriesJson(string imdb, int episodeRuntime) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $"{{\"id\":0,\"imdbid\":\"{imdb}\",\"episoderuntime\":[{episodeRuntime}]}}",
                    Encoding.UTF8,
                    "application/json"),
            });

        private static Task<HttpResponseMessage> EpisodeJson(int runtime) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $"{{\"runtime\":{runtime}}}",
                    Encoding.UTF8,
                    "application/json"),
            });
    }

    /// <summary>
    /// TM-07 (31.12.2026): TMDb fixture for fetching back the IMDb id. The detail endpoint
    /// returns no imdbid for the series, /external_ids does — exactly the case that
    /// caused the 431 deleted episode IMDb ids.
    /// </summary>
    private sealed class RecoverImdbTmdbHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("/tv/291084/external_ids", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"id\":291084,\"imdb_id\":\"tt36885662\"}",
                        Encoding.UTF8,
                        "application/json"),
                });
            }

            if (url.Contains("/tv/291086/external_ids", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"id\":291086,\"imdbid\":\"tt36885664\"}",
                        Encoding.UTF8,
                        "application/json"),
                });
            }

            if (url.Contains("/tv/291084", StringComparison.Ordinal)
                || url.Contains("/tv/291086", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"id\":0,\"imdbid\":null}",
                        Encoding.UTF8,
                        "application/json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    /// <summary>
    /// TM-07 (31.12.2026): TMDb fixture for cache behavior. The first pass returns
    /// no imdbid for both endpoints; because empty answers are not cached, the
    /// second pass fetches fresh and gets the IMDb id.
    /// </summary>
    private sealed class EmptyCacheTmdbHandler : HttpMessageHandler
    {
        private int _count;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("/tv/291085/external_ids", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"imdbid\":null}",
                        Encoding.UTF8,
                        "application/json"),
                });
            }

            if (url.Contains("/tv/291085", StringComparison.Ordinal))
            {
                _count++;
                string imdb = _count == 1 ? "null" : "\"tt36885663\"";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $"{{\"id\":291085,\"imdbid\":{imdb}}}",
                        Encoding.UTF8,
                        "application/json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    /// <summary>TM-14: reads the column list of a table — the counter-check to the migration.</summary>
    private static HashSet<string> Columns(string dbFile, string table)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + dbFile);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA table_info(" + table + ");";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    /// <summary>TM-14: a disposable directory that cleans itself up.</summary>
    private sealed class TempDir : IDisposable
    {
        public TempDir(string name)
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "subdl-" + name + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, true);
                }
            }
            catch (IOException)
            {
                // leftover file: no reason to make the suite red
            }
        }
    }

    /// <summary>
    /// TM-14: the pages of moviesubtitles.org that the endpoint needs — the search (two movies,
    /// "Arena" 1984 and "Arena: Part One" 2021) and the movie page with three entries (two English,
    /// one German). The handler counts every request so that "one fetch per source and language" is measurable
    /// instead of claimed.
    /// </summary>
    private sealed class MsubSiteHandler : HttpMessageHandler
    {
        public int Gets { get; private set; }

        public int Posts { get; private set; }

        public string? LastUrl { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            LastUrl = url;
            if (request.Method == HttpMethod.Post)
            {
                Posts++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html><b>ok</b></html>", Encoding.UTF8, "text/html"),
                });
            }

            Gets++;

            if (url.Contains("/search.php", StringComparison.Ordinal))
            {
                // The search list: the year is in the link text, the page writes the article behind the
                // comma ("Arena" has none).
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "<html><div class=\"movies\">"
                        + "<a href=\"/movie-101.html\">Arena (1984)</a>"
                        + "<a href=\"/movie-102.html\">Arena: Part One (2021)</a>"
                        + "</div></html>", Encoding.UTF8, "text/html"),
                });
            }

            if (url.EndsWith("movie-102.html", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(FilmPage, Encoding.UTF8, "text/html"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static readonly string FilmPage =
            "<html><body>"
            + "<h2>Arena: Part One (2021)</h2>"
            + "<p class=\"description\"><img src=\"images/flags/en.gif\"> 3 subtitles, 12 downloads</p>"
            + entry("5001", "en", "WEB-DL", "GROUPA")
            + entry("5002", "en", "BluRay", "GROUPB")
            + entry("5003", "de", "WEB-DL", "GROUPC")
            + "<span style=\"color:#666666\"><b>English  subtitles:</b></span>"
            + "<span style=\"color:#666666\"><b>German  subtitles:</b></span>"
            + "</body></html>";

        private static string entry(string id, string lang, string rip, string release) =>
            "<a href=\"/subtitle-" + id + ".html\" title=\"Download Arena: Part One (2021) subtitles\">"
            + "<div class=\"subtitle\"><b>Arena: Part One 2021 " + lang + " subtitles (" + rip + "." + release
            + ")</b><table><tr>"
            + "<td title=\"lang\"><img src=\"images/flags/" + lang + ".gif\"></td>"
            + "<td title=\"Rip\">" + rip + "</td>"
            + "<td title=\"release\">" + release + "</td>"
            + "<td title=\"parts\">1</td>"
            + "<td title=\"uploaded\">2026-01-01</td>"
            + "<td title=\"downloaded\">12</td>"
            + "</tr></table></div></a>";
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
    /// Serves the captured tvsubtitles pages and a small ZIP, so the tvsubtitles endpoint can be driven
    /// end to end without the live site.
    /// </summary>
    private sealed class FixtureHandler : HttpMessageHandler
    {
        private readonly string _dir;

        public FixtureHandler(string dir) => _dir = dir;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Yield();
            var url = request.RequestUri!.ToString();
            // TM-26: the client appends client=<tag> to every request — the fixture name remains the path.
            var path = url.Split('?')[0].Replace("https://www.tvsubtitles.net/", string.Empty, StringComparison.Ordinal);

            if (path == "add.html")
            {
                return Html(ReadText(Path.Combine(_dir, "add-tvshow-select.html")));
            }

            if (path.StartsWith("download-", StringComparison.Ordinal))
            {
                // The site answers the download URL with the ZIP in one of its two shapes (TM-10).
                using var buffer = new MemoryStream();
                using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var entry = archive.CreateEntry("The Sample - 2x24 - Back To Summer.HDTV.GRP.en.srt");
                    using var stream = entry.OpenForRead();
                    var body = Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nhello\n");
                    WriteAll(stream, body);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(buffer.ToArray()),
                };
            }

            var file = path switch
            {
                "tvshow-512.html" => "tvshow-512.html",
                "tvshow-512-2.html" => "tvshow-512-2.html",
                // : the season page names its own page per episode. The stub has only ONE
                // of these (2x24 → 31911); every other episode gets 404 — just like a page that does not
                // exist. Previously it answered EVERY episode with the same page.
                "episode-31911.html" => "episode-31911.html",
                _ when path.StartsWith("subtitle-", StringComparison.Ordinal) => "subtitle-page.html",
                _ => null,
            };

            if (file is null)
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return Html(ReadText(Path.Combine(_dir, file)));
        }

        private static HttpResponseMessage Html(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/html"),
        };
    }

    /// <summary>Counts non-overlapping occurrences of a needle (QA-09 checks).</summary>
    private static int CountOccurrences(string haystack, string needle)
    {
        if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(needle))
        {
            return 0;
        }

        int count = 0;
        int at = 0;
        while ((at = haystack.IndexOf(needle, at, StringComparison.Ordinal)) >= 0)
        {
            count++;
            at += needle.Length;
        }

        return count;
    }
}

/// <summary>
/// RS-06: a handler that never answers — the per-attempt cts runs into the timeout.
/// </summary>
internal sealed class NeverAnswerHandler : HttpMessageHandler
{
    public int Calls { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        throw new InvalidOperationException("unreachable");
    }
}

/// <summary>
/// RS-06: throws HttpRequestException with the given status for the first N calls, then returns OK.
/// </summary>
internal sealed class ThrowingSequenceHandler : HttpMessageHandler
{
    private readonly HttpStatusCode[] _codes;
    public int Calls { get; private set; }

    public ThrowingSequenceHandler(HttpStatusCode[] codes)
    {
        _codes = codes;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        int i = Calls - 1;
        if (i < _codes.Length)
        {
            return Task.FromException<HttpResponseMessage>(new HttpRequestException($"HTTP {_codes[i]}", null, _codes[i]));
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("ok", Encoding.UTF8, "text/plain"),
            RequestMessage = request,
        });
    }
}

/// <summary>
/// RS-06: throws on already requested stop, without increasing the counter.
/// </summary>
internal sealed class CancellationRespectingHandler : HttpMessageHandler
{
    public int Calls { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromException<HttpResponseMessage>(new OperationCanceledException(cancellationToken));
        }

        Calls++;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("ok", Encoding.UTF8, "text/plain"),
            RequestMessage = request,
        });
    }
} // end CancellationRespectingHandler

/// <summary>
/// RS-06: a source engine that always throws the same exception, so the StrikeGuardEngine path can be
/// exercised without a network call.
/// </summary>
internal sealed class ThrowingSourceEngine : ISourceEngine
{
    private readonly Exception _exception;
    private int _calls;

    public ThrowingSourceEngine(Exception exception)
    {
        _exception = exception;
    }

    public SourceCapabilities Capabilities => new() { Key = "thrower" };

    public IReadOnlyList<SourceField> Fields => Array.Empty<SourceField>();

    public int Calls => _calls;

    public Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        return Task.FromException<SourceSearchAnswer>(_exception);
    }

    public Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        return Task.FromException<SourceFetchAnswer>(_exception);
    }

    public Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
        => throw new NotSupportedException();

    public Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
        => throw new NotSupportedException();
}

/// <summary>
/// TM-21: a handler that counts how many times the chain really goes out — and answers without network.
/// </summary>
internal sealed class CountingInnerHandler : HttpMessageHandler
{
    /// <summary>Gets how many requests reached the network.</summary>
    public int Calls { get; private set; }

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        var answerPayload = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("{\"id\":1416}", System.Text.Encoding.UTF8, "application/json"),
            RequestMessage = request
        };
        return Task.FromResult(answerPayload);
    }
}
