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

// T204 / TM-11-TM-11 (operator order 15.11.2026): two download endpoints and two upload endpoints,
// the rest of the plugin unchanged.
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

        // ---- 2. the catalog obeys switches AND wiring ------------------------------------------
        // CF-13: der tvst-Download ist im null-Fall AN. „alles aus" heisst deshalb seit dem
        // Operator-Entscheid vom 15.11.2026: BEIDE Download-Schalter aus — der Alt-Schalter allein
        // traegt die Quelle nicht mehr.
        // TM-14: „alles aus" verlangt jetzt DREI Download-Schalter, weil die dritte Quelle im
        // ungesetzten Fall an ist.
        var aus = Conf(c =>
        {
            c.DownloadEnabled = false;
            c.UploadEnabled = false;
            c.TvSubtitlesDownloadEnabled = false;
            c.MovieSubtitlesDownloadEnabled = false;
        });
        Check("everything off yields no endpoint",
            catalog.EnabledDownloads(aus).Count == 0 && catalog.EnabledUploads(aus).Count == 0);

        var nurDownload = Conf(c =>
        {
            c.DownloadEnabled = true;
            c.UploadEnabled = false;
            c.TvSubtitlesDownloadEnabled = false;
            c.MovieSubtitlesDownloadEnabled = false;
        });
        Check("the download switch alone yields exactly the SubDL download endpoint",
            catalog.EnabledDownloads(nurDownload).Count == 1
            && catalog.EnabledDownloads(nurDownload)[0].Provider == SubtitleProvider.Subdl
            && catalog.EnabledUploads(nurDownload).Count == 0);

        var beide = Conf(c => { c.DownloadEnabled = true; c.UploadEnabled = true; });
        // CF-13 (Nutzerentscheid 15.11.2026): der ungesetzte tvst-Download-Schalter zieht die zweite
        // Quelle jetzt herein — das ist der Default, keine Regression. Der Upload bleibt unberuehrt.
        Check("an unset tvsubtitles DOWNLOAD switch now pulls the second source in — the upload switch does not (CF-13)",
            catalog.EnabledDownloads(beide).Count == 2
            && catalog.EnabledDownloads(beide).Any(e => e.Provider == SubtitleProvider.TvSubtitles)
            && catalog.EnabledUploads(beide).All(e => e.Provider == SubtitleProvider.Subdl),
            "downloads=" + catalog.EnabledDownloads(beide).Count + " uploads=" + catalog.EnabledUploads(beide).Count);

        var beideTvstAus = Conf(c =>
        {
            c.DownloadEnabled = true;
            c.UploadEnabled = true;
            c.TvSubtitlesDownloadEnabled = false;
        });
        Check("an explicitly switched-off tvsubtitles download stays out of the run (CF-13)",
            catalog.EnabledDownloads(beideTvstAus).All(e => e.Provider == SubtitleProvider.Subdl)
            && catalog.EnabledUploads(beideTvstAus).All(e => e.Provider == SubtitleProvider.Subdl));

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

        var tvNurDownload = Conf(c =>
        {
            c.DownloadEnabled = false;
            c.UploadEnabled = false;
            c.TvSubtitlesDownloadEnabled = true;
            c.TvSubtitlesUploadEnabled = false;
        });
        Check("tvsubtitles download alone runs while both SubDL directions stay off",
            catalog.EnabledDownloads(tvNurDownload).Count == 1
            && catalog.EnabledDownloads(tvNurDownload)[0].Provider == SubtitleProvider.TvSubtitles
            && catalog.EnabledUploads(tvNurDownload).Count == 0);

        var tvNurUpload = Conf(c =>
        {
            c.DownloadEnabled = false;
            c.UploadEnabled = false;
            c.TvSubtitlesDownloadEnabled = false;
            c.TvSubtitlesUploadEnabled = true;
        });
        Check("tvsubtitles upload alone runs while everything else is off",
            catalog.EnabledUploads(tvNurUpload).Count == 1
            && catalog.EnabledUploads(tvNurUpload)[0].Provider == SubtitleProvider.TvSubtitles
            && catalog.EnabledDownloads(tvNurUpload).Count == 0);

        var nurSubdlUpload = Conf(c =>
        {
            c.DownloadEnabled = false;
            c.UploadEnabled = true;
            c.TvSubtitlesUploadEnabled = false;
        });
        Check("SubDL upload alone stays alone", catalog.EnabledUploads(nurSubdlUpload).Count == 1
            && catalog.EnabledUploads(nurSubdlUpload)[0].Provider == SubtitleProvider.Subdl);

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
        var andereSprache = await tvDownload.SearchAsync(query with { Language = "fr" }).ConfigureAwait(false);
        Check("a different language yields that language's entry instead",
            andereSprache.Count == 1 && andereSprache[0].Id == "190460");
        var falscheFolge = await tvDownload.SearchAsync(query with { Episode = 23 }).ConfigureAwait(false);
        Check("an episode the source does not carry yields nothing, not the nearest one",
            falscheFolge.Count == 0);
        var unbekannteSerie = await tvDownload.SearchAsync(query with { ShowName = "Nope-Nope" }).ConfigureAwait(false);
        Check("an unknown show yields nothing", unbekannteSerie.Count == 0);
        var ohneNamen = await tvDownload.SearchAsync(query with { ShowName = null }).ConfigureAwait(false);
        Check("a source without an id index needs the name — no name, no hits", ohneNamen.Count == 0);

        var payload = await tvDownload.FetchAsync(hits[0]).ConfigureAwait(false);
        Check("the fetch delivers name and bytes, undecoded",
            payload is not null && payload.Data.Length > 0 && payload.FileName.EndsWith(".srt", StringComparison.Ordinal),
            payload is null ? "no payload" : payload.FileName + " " + payload.Data.Length + " B");

        // ---- 5b. SR-08: die Staffel-ZIP (Stufe 1) fuellt BEIDE Seiten, getrennt ----------------
        // Die Trennung ist eine reine Funktion (DownloadPipeline.SplitByHearingImpaired) und wird hier
        // ohne Lauf geprueft: regulaer auf die regulaere Seite, HI auf die HI-Seite, nie beide.
        var gemischt = new[]
        {
            new SubtitleHit(SubtitleProvider.TvSubtitles, "seasonpack:3234:2:en:0", "en", string.Empty, "Sampleland - 2x05 - Episode Title.WEB.GRP", false, false),
            new SubtitleHit(SubtitleProvider.TvSubtitles, "seasonpack:3234:2:en:1", "en", string.Empty, "Sampleland - 2x05 - Episode Title.WEB.GRP.HI", false, true),
            new SubtitleHit(SubtitleProvider.TvSubtitles, "seasonpack:3234:2:en:2", "en", string.Empty, "Sampleland - 2x06 - Titel.WEB.GRP.HI", false, true),
        };
        var getrennt = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SplitByHearingImpaired(
            gemischt, SubtitleProvider.TvSubtitles, new[] { "en" }, 2, 5);
        Check("SR-08: ein regulaerer Treffer geht auf die regulaere Seite, ein HI-Treffer auf die HI-Seite — nie beide",
            getrennt.Regular.Count == 1 && getrennt.HearingImpaired.Count == 2
            && !getrennt.Regular[0].HearingImpaired
            && getrennt.Regular[0].Url == "seasonpack:3234:2:en:0"
            && getrennt.HearingImpaired.All(c => c.HearingImpaired)
            && getrennt.Regular.Concat(getrennt.HearingImpaired).All(c => c.Provider == SubtitleProvider.TvSubtitles)
            && getrennt.Regular.Concat(getrennt.HearingImpaired).All(c => c.Language == "EN" && c.Season == 2 && c.Episode == 5),
            "regular=" + string.Join(",", getrennt.Regular.Select(c => c.Url))
            + " hi=" + string.Join(",", getrennt.HearingImpaired.Select(c => c.Url)));
        Check("SR-08: der Griff eines ZIP-Treffers ist kein Subtitle-id und wird auch nicht dafuer gehalten",
            TvSubtitlesDownloadEndpoint.TryParseSeasonPackId("seasonpack:3234:2:en:7", out int pShow, out int pSeason, out string pLang, out int pIndex)
            && pShow == 3234 && pSeason == 2 && pLang == "en" && pIndex == 7
            && !TvSubtitlesDownloadEndpoint.TryParseSeasonPackId("170678", out _, out _, out _, out _)
            && !TvSubtitlesDownloadEndpoint.TryParseSeasonPackId("seasonpack:3234:2:en", out _, out _, out _, out _)
            && !TvSubtitlesDownloadEndpoint.TryParseSeasonPackId(null, out _, out _, out _, out _));

        // ---- 5c. SR-08: die Naht im Lauf (Quelltext-Grenzen) --
        var pipeline664 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("SR-08: die HI-Treffer werden JE ENGINE gefuehrt, nicht in einem gemeinsamen Topf",
            pipeline664.Contains("var hiProQuelle = new Dictionary<string, List<SubtitleCandidate>>(StringComparer.Ordinal);", StringComparison.Ordinal)
            && pipeline664.Contains("hiProQuelle[MainSearchKey] = ergebnis.HiCandidates;", StringComparison.Ordinal)
            && pipeline664.Contains("hiProQuelle[key] = hiKorb;", StringComparison.Ordinal)
            && !pipeline664.Contains("fremdHiProSprache", StringComparison.Ordinal)
            && !pipeline664.Contains("hiCandidates.AddRange(liste);", StringComparison.Ordinal)
            && !pipeline664.Contains("hiCandidates = ergebnis.HiCandidates;", StringComparison.Ordinal),
            "ein Korb je Quelle, kein Zusammenkippen in den SubDL-Pool");
        Check("SR-08: die HI-Seite wird Engine fuer Engine in Frage-Reihenfolge gelesen",
            pipeline664.Contains("var hiCandidates = HiPoolForLanguage(quellenReihenfolge, hiProQuelle, lang);", StringComparison.Ordinal)
            && pipeline664.Contains("public static List<SubtitleCandidate> HiPoolForLanguage(", StringComparison.Ordinal)
            && pipeline664.Contains("foreach (var engine in quellenReihenfolge)", StringComparison.Ordinal));
        Check("ST-31: die Reihenfolge der ENGINES kommt aus der gespeicherten Liste",
            pipeline664.Contains("Api.Endpoints.SourceOrder.Engines(_sources, _config, isSeries, OnlySources)", StringComparison.Ordinal)
            && pipeline664.Contains("var quellenReihenfolge = DownloadQueryOrder(isSeries);", StringComparison.Ordinal)
            && pipeline664.IndexOf("var quellenReihenfolge = DownloadQueryOrder(isSeries);", StringComparison.Ordinal)
               < pipeline664.IndexOf("var hiCandidates = HiPoolForLanguage(quellenReihenfolge, hiProQuelle, lang);", StringComparison.Ordinal),
            "die Fragen-Reihenfolge kommt aus der GUI, die HI-Seite folgt ihr");
        Check("SR-08: die HI-Fassung wird bei der QUELLE des Kandidaten geholt, nicht ueber SubDLs Archiv",
            // SR-29: es gibt keinen SubDL-Zweig mehr — jeder HI-Treffer geht ueber die Engine
            // seiner Quelle; der Alt-Endpunkt bleibt nur als Rueckfall ohne Engine.
            pipeline664.Contains("FetchArchiveAsync(CapsOf(hi.Provider), hi, ct, season, episode, null)", StringComparison.Ordinal)
            && pipeline664.Contains("FetchForeignHitAsync(SubtitleCandidate hit, CancellationToken ct)", StringComparison.Ordinal)
            && !pipeline664.Contains("hi.Provider == MainSearchSource", StringComparison.Ordinal),
            "jeder HI-Treffer geht ueber seine Engine");
        Check("SR-08: die Antwort einer Quelle wird in zwei Seiten geteilt, der HI-Teil geht in ihren Korb",
            pipeline664.Contains("SplitByHearingImpaired(", StringComparison.Ordinal)
            && pipeline664.Contains("hiZiel.AddRange(hi);", StringComparison.Ordinal));

        // Die reine Funktion ohne Lauf: zwei Engines, beide mit eigenen HI-Treffern. Geprueft wird, dass
        // die Ausgabe der Frage-Reihenfolge folgt, die Sprache filtert — und dass KEIN Korb in den
        // anderen wandert (jeder Kandidat traegt die Quelle seines eigenen Korbs).
        var tvstHi = new List<SubtitleCandidate>
        {
            new() { Provider = SubtitleProvider.TvSubtitles, Language = "DE", Url = "seasonpack:3234:2:de:3", ReleaseName = "Sampleland - 2x05 - de.HI", HearingImpaired = true },
        };
        var subdlHi = new List<SubtitleCandidate>
        {
            new() { Provider = SubtitleProvider.Subdl, Language = "DE", Url = "170678", ReleaseName = "Sampleland.S02E05.GERMAN.HI", HearingImpaired = true },
            new() { Provider = SubtitleProvider.Subdl, Language = "EN", Url = "170679", ReleaseName = "Sampleland.S02E05.ENGLISH.HI", HearingImpaired = true },
        };
        var koerbe = new Dictionary<SubtitleProvider, List<SubtitleCandidate>>
        {
            [SubtitleProvider.TvSubtitles] = tvstHi,
            [SubtitleProvider.Subdl] = subdlHi,
        };
        var tvstZuerst = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.HiPoolForLanguage(
            new[] { SubtitleProvider.TvSubtitles, SubtitleProvider.Subdl }, koerbe, "DE");
        var subdlZuerst = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.HiPoolForLanguage(
            new[] { SubtitleProvider.Subdl, SubtitleProvider.TvSubtitles }, koerbe, "DE");
        Check("SR-08: die HI-Seite folgt der GUI-Reihenfolge der Engines",
            tvstZuerst.Select(c => c.Provider).SequenceEqual(new[] { SubtitleProvider.TvSubtitles, SubtitleProvider.Subdl })
            && subdlZuerst.Select(c => c.Provider).SequenceEqual(new[] { SubtitleProvider.Subdl, SubtitleProvider.TvSubtitles }),
            "tvst-first=" + string.Join(">", tvstZuerst.Select(c => c.Provider))
            + " subdl-first=" + string.Join(">", subdlZuerst.Select(c => c.Provider)));
        Check("SR-08: jede Engine bringt nur ihre eigenen HI-Treffer mit",
            tvstZuerst.Count == 2 && subdlZuerst.Count == 2
            && tvstZuerst.Where(c => c.Provider == SubtitleProvider.TvSubtitles).All(c => c.Url!.StartsWith("seasonpack:", StringComparison.Ordinal))
            && tvstZuerst.Where(c => c.Provider == SubtitleProvider.Subdl).All(c => !c.Url!.StartsWith("seasonpack:", StringComparison.Ordinal))
            && tvstZuerst.All(c => c.Language == "DE")
            && subdlZuerst.All(c => c.Language == "DE"),
            "tvst=" + string.Join(",", tvstHi.Select(c => c.Url)) + " subdl=" + string.Join(",", subdlHi.Select(c => c.Url)));
        Check("SR-08: eine Engine, die nicht gefragt wurde, steht auch nicht auf der HI-Seite",
            Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.HiPoolForLanguage(
                new[] { SubtitleProvider.Subdl }, koerbe, "DE").All(c => c.Provider == SubtitleProvider.Subdl)
            && Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.HiPoolForLanguage(
                Array.Empty<SubtitleProvider>(), koerbe, "DE").Count == 0
            && Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.HiPoolForLanguage(
                new[] { SubtitleProvider.TvSubtitles, SubtitleProvider.Subdl }, koerbe, "FR").Count == 0);

        var tvstSource664 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/TvSubtitlesEndpoints.cs"));
        Check("SR-08: in tvst steht die Staffel-ZIP vor dem Einzeleintrag der Folgenseite",
            tvstSource664.Contains("SeasonPackAsync(", StringComparison.Ordinal)
            && tvstSource664.IndexOf("SeasonPackAsync(", StringComparison.Ordinal)
               < tvstSource664.IndexOf("SeasonRowsAsync(", StringComparison.Ordinal)
            && tvstSource664.Contains("if (!regulaerGedeckt || !hiGedeckt)", StringComparison.Ordinal),
            "Staffel-ZIP vor der Folgenliste");
        Check("SR-08: die HI-Treffer von tvst gehen erst NACH beiden regulaeren Stufen weiter",
            tvstSource664.Contains("var hiTreffer = new List<SubtitleHit>();", StringComparison.Ordinal)
            && tvstSource664.Contains("hiTreffer.Add(zipTreffer);", StringComparison.Ordinal)
            && tvstSource664.Contains("hiTreffer.Add(treffer);", StringComparison.Ordinal)
            && tvstSource664.IndexOf("hits.AddRange(hiTreffer);", StringComparison.Ordinal)
               > tvstSource664.IndexOf("hiTreffer.Add(treffer);", StringComparison.Ordinal)
            && tvstSource664.IndexOf("hits.AddRange(hiTreffer);", StringComparison.Ordinal)
               > tvstSource664.LastIndexOf("SeasonRowsAsync(", StringComparison.Ordinal),
            "Stufe 3 wird am Ende angehaengt, nicht zwischen den Stufen gesammelt");

        // ---- 6. the tvsubtitles upload endpoint: dry run, and refusals -------------------------
        var tvUpload = new TvSubtitlesUploadEndpoint(tvClient, dryRun: true);
        var ticket = new UploadTicket(
            "The Sample", "tt1442464", "1422", 2, 24, "de", "The.Sample.S02E24.de.srt",
            Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nhallo\n"), "HDTV", "GRP", false, false, false);
        var dry = await tvUpload.SendAsync(ticket).ConfigureAwait(false);
        Check("a dry run reports a built body, sends nothing, and says it was a dry run",
            dry.Ok && dry.DryRun && dry.Bytes > ticket.Data.Length && dry.Provider == SubtitleProvider.TvSubtitles,
            "bytes=" + dry.Bytes);
        // ---- 6b. der tvst-Staffel-Pack (SR-05/SR-05) -----------------------------------------
        // Die Seite hat einen Staffel-Slot (episode=0) und nimmt dort EIN Zip. Der Endpunkt liest den
        // vorhandenen Pack-Schalter der GUI nicht selbst — er bekommt ihn uebergeben wie den
        // Trockenlauf — und lehnt ab, wenn er aus ist oder die Datei kein Zip ist.
        byte[] packZip;
        using (var puffer = new MemoryStream())
        {
            using (var archiv = new ZipArchive(puffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var folge in new[] { 1, 2 })
                {
                    var eintrag = archiv.CreateEntry("The Sample S02E0" + folge + ".de.srt");
                    using var strom = await eintrag.OpenAsync().ConfigureAwait(false);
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
        // CF-24: der Endpunkt kennt keinen Pack-Schalter mehr — wer packen darf, entscheidet die Quelle
        // (PackSlot). Frueher lehnte er hier mit einem Grund ab, den es seit ST-29 nicht mehr gibt.
        Check("the upload endpoint carries no pack switch of its own any more (CF-24)",
            typeof(TvSubtitlesUploadEndpoint).GetConstructors()
                .All(c => c.GetParameters().All(p => !string.Equals(p.Name, "seasonPacks", StringComparison.Ordinal))),
            "ctor parameters: " + string.Join(", ", typeof(TvSubtitlesUploadEndpoint).GetConstructors()
                .SelectMany(c => c.GetParameters()).Select(p => p.Name)));

        var mitSchalter = new TvSubtitlesUploadEndpoint(tvClient, dryRun: true);
        var packTrocken = await mitSchalter.SendAsync(packTicket).ConfigureAwait(false);
        Check("with the switch on a pack is built (zip body) and sends nothing in a dry run (SR-05)",
            packTrocken.Ok && packTrocken.DryRun && packTrocken.Bytes > packZip.Length,
            "ok=" + packTrocken.Ok + " bytes=" + packTrocken.Bytes + " reason=" + (packTrocken.Reason ?? "-"));
        var keinZip = await mitSchalter
            .SendAsync(packTicket with { FileName = "folge.srt", Data = ticket.Data }).ConfigureAwait(false);
        Check("a pack that is not a .zip is refused before any request (SR-05)",
            !keinZip.Ok && keinZip.Reason!.Contains(".zip", StringComparison.Ordinal), keinZip.Reason);
        var packOhneNamen = await mitSchalter
            .SendAsync(packTicket with { Release = null }).ConfigureAwait(false);
        Check("a pack without its name in release is refused — the page would have no name for it (SR-05)",
            !packOhneNamen.Ok && packOhneNamen.Reason!.Contains("pack name", StringComparison.Ordinal),
            packOhneNamen.Reason);

        var sprache = await tvUpload.SendAsync(ticket with { Language = "xx" }).ConfigureAwait(false);
        Check("an unknown language is refused before any request", !sprache.Ok && sprache.Reason!.Contains("xx", StringComparison.Ordinal));
        var ohneShow = await tvUpload.SendAsync(ticket with { ShowName = null }).ConfigureAwait(false);
        Check("without a show name nothing can be resolved", !ohneShow.Ok && ohneShow.Reason!.Contains("show name", StringComparison.Ordinal));
        var unbekannt = await tvUpload.SendAsync(ticket with { ShowName = "Nope-Nope" }).ConfigureAwait(false);
        Check("a show the site does not carry is refused with its name", !unbekannt.Ok
            && unbekannt.Reason!.Contains("Nope-Nope", StringComparison.Ordinal));

        // ---- 7. the SubDL upload endpoint refuses what it cannot do ---------------------------
        var subdlUpload = new ScribeUploadEndpoint(subdlClient);
        var keinPack = await subdlUpload.SendAsync(ticket with { SeasonPack = true }).ConfigureAwait(false);
        Check("SubDL refuses a season pack here — packs are the pipeline's job (ST-22)",
            !keinPack.Ok && keinPack.Reason!.Contains("season packs", StringComparison.Ordinal));
        var ohneImdb = await subdlUpload.SendAsync(ticket with { ImdbId = null }).ConfigureAwait(false);
        Check("SubDL refuses without an IMDb id", !ohneImdb.Ok && ohneImdb.Reason == "no-imdb");
        var cp1250 = await subdlUpload.SendAsync(
            ticket with { Data = new byte[] { 0x41, 0xF5, 0x42 } }).ConfigureAwait(false);
        Check("SubDL refuses bytes that are not UTF-8 instead of transcoding them",
            !cp1250.Ok && cp1250.Reason!.Contains("not UTF-8", StringComparison.Ordinal));
        var angemeldet = await subdlUpload.SendAsync(ticket).ConfigureAwait(false);
        Check("without a session the refusal is readable, not an exception",
            !angemeldet.Ok && angemeldet.Reason!.Contains("Not logged in", StringComparison.Ordinal));

        // ---- 8. die Einbindung in den Lauf: Quelltext-Bindung (TM-11) -----------------------
        var root2 = args.Length > 0 ? args[0] : ScribeRepoPaths.Root;
        var downloadSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        var uploadSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var orderSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/SourceOrder.cs"));
        Check("the download pipeline asks EVERY enabled source before a language is given up (TM-11/TM-14)",
            // TM-14: die Quellen werden nicht mehr in der Sprachschleife gefragt, sondern VOR dem
            // Ausstieg bei leerer Hauptantwort — und die Schleife laeuft ueber alle Quellen in der
            // eingestellten Reihenfolge, nicht ueber zwei. Die Absicht der Pruefung bleibt: kein
            // Ausstieg, bevor die Quelle gefragt wurde.
            downloadSource.Contains("foreach (var engine in quellenReihenfolge)", StringComparison.Ordinal)
            // TM-14: der Aufruf traegt zusaetzlich TMDb-Id, Medienpfad und Medien-Hash — die dritte
            // Quelle loest ihren Film ueber TMDb auf und legt die Nummer am Medium ab.
            // SR-08: dazu kommt der Korb fuer die HI-Treffer (`hiKorb`) — die Signatur endet deshalb
            // auf `mediaHash, hiKorb, ct`, und die Absicht dieser Pruefung bleibt dieselbe: die Quelle
            // wird gefragt, BEVOR der Ausstieg bei leerer Antwort greift.
            // SR-23: die Signatur traegt zusaetzlich die Varianten-Kennzeichnung — im HI-Durchgang
            // fragt dieselbe Zeile den Varianten-Pool der Quelle.
            && downloadSource.Contains(
                "ForeignCandidatesAsync(engine, title, imdbId, isSeries, season, episode, sprachen, tmdbId, mediaPath, mediaHash, hiKorb, variante, ct)",
                StringComparison.Ordinal)
            && downloadSource.Contains("if (candidates.Count == 0 && !fremdProSprache.Values.Any(", StringComparison.Ordinal)
            && downloadSource.IndexOf("ForeignCandidatesAsync(engine, title", StringComparison.Ordinal)
               < downloadSource.IndexOf("no candidates for [{Langs}]", StringComparison.Ordinal),
            "the sources are asked before the empty exit");
        // ST-26: der Holweg einer Zusatzquelle ist ihre ENGINE geworden — die Aussage bleibt dieselbe
        // (ein Kandidat wird bei SEINER Quelle geholt, nicht über SubDLs Routen), und sie wird genauso
        // am Quelltext gemessen: der Zweig fragt die Engine der Quelle, die der Kandidat trägt.
        Check("a candidate is fetched at its own source, not over SubDL's routes (ST-26/SR-29)",
            // SR-29: es gibt nur noch EINEN Holweg — die Engine der Quelle, die der Kandidat
            // traegt. Die Faehigkeit, die den zweiten Weg oeffnete, ist aus dem Baum verschwunden.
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
            // CF-23: die Familien-Adresse wird ueber ihren SITZ und ihre Faehigkeit gewaehlt; der
            // Schalter wird ueber SourceAllowed (Schluessel) gefragt.
            uploadSource.Contains("bool familienAdresse = caps.Family.Length > 0;", StringComparison.Ordinal)
            && uploadSource.Contains("return SendToTvSubtitlesAsync(", StringComparison.Ordinal)
            && uploadSource.Contains("if (caps.NeedsFilmRecord)", StringComparison.Ordinal)
            && uploadSource.Contains("return SendToMovieSubtitlesAsync(", StringComparison.Ordinal)
            // TM-14: die Bauform „alles ausser SubDL" ist weg — sie haette einen Film zur Serien-Adresse
            // geschickt und keiner dritten Quelle je einen eigenen Weg gelassen.
            && !uploadSource.Contains("SendToSecondSourceAsync(", StringComparison.Ordinal));
        Check("the SubDL order carries the same fields as the call before it — quality, framerate and HI included",
            // ST-26: der Aufruf steht nicht mehr in der Versandtabelle, sondern im AUFTRAG — die Angaben
            // sind dieselben, und die Engine reicht sie unverändert an denselben Client.
            // CF-23: die Hauptsuche hat keinen eigenen Zweig mehr — ihr Auftrag ist der allgemeine.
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
            uploadSource.Contains("var allSubs = kopfAlleSubs;", StringComparison.Ordinal));
        var uploadSeederSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("the upload seeder counts positions against the live source the pipeline head uses (UP-36)",
            uploadSeederSource.Contains("var allSubs = _mediaSourceManager.GetMediaStreams(item.Id)?", StringComparison.Ordinal)
            && !uploadSeederSource.Contains("var allSubs = (probe?.Get() ?? _mediaSourceManager.GetMediaStreams(item.Id))?", StringComparison.Ordinal));

        // ---- 9. Herkunft und Kreuzkontamination (TM-12/TM-12) -------------------------------
        Check("the store value names the source, and parses back",
            Provenance.Name(SubtitleProvider.Subdl) == "subdl"
            && Provenance.Name(SubtitleProvider.TvSubtitles) == "tvsubtitles"
            && Provenance.Parse("tvsubtitles") == SubtitleProvider.TvSubtitles
            && Provenance.Parse("SubDL") == SubtitleProvider.Subdl
            && Provenance.Parse(null) is null
            && Provenance.Parse("  ") is null);
        // TM-13 (Operator-Anweisung 15.11.2026, verschaerft): eine BEKANNTE Herkunft geht NIRGENDS hoch —
        // nicht zurueck zur eigenen Quelle (Reup) und nicht zur anderen (Kreuzkontamination). Vorher galt
        // "bekannt = nur zur eigenen Quelle"; das ist aufgehoben.
        Check("a tvsubtitles find goes nowhere — not to SubDL and not back to tvsubtitles",
            !Provenance.MayUpload("tvsubtitles")
            && !Provenance.MayUpload("tvsubtitles")
            && !Provenance.MayUpload("subdl")
            && !Provenance.MayUpload("subdl"));
        Check("the origin is named in the reason the run logs",
            Provenance.OriginBlockedReason("subdl") is { } subdlSatz
            && subdlSatz.Contains("origin:subdl", StringComparison.Ordinal)
            && subdlSatz.Contains("never uploaded", StringComparison.Ordinal)
            && Provenance.OriginBlockedReason("tvsubtitles") is { } tvSatz
            && tvSatz.Contains("origin:tvsubtitles", StringComparison.Ordinal)
            && Provenance.OriginBlockedReason(null) is null,
            (Provenance.OriginBlockedReason("subdl") ?? "-") + " | " + (Provenance.OriginBlockedReason("tvsubtitles") ?? "-"));
        //  (operator 25.12.2026: "Der punkt ist die Querkontaminationslogik funktioniert
        // vermutlich für die hinzugefügten Quellen nicht, obwohl ich um eine allgemeine
        // Berücksichtigung gebeten habe"): die Herkunftspruefung ist nur dann allgemein, wenn JEDE
        // Quelle den Rundlauf schafft — Name(Quelle) muss sich wieder zu derselben Quelle parsen
        // lassen, und der Name muss den Upload sperren. Bis hier standen in dieser Pruefung nur
        // subdl und tvsubtitles; die sieben hinzugefuegten Quellen waren ungeprueft.
        var herkunftsRundlauf = Enum.GetValues<SubtitleProvider>()
            .Select(quelle => (Quelle: quelle, Name: Provenance.Name(quelle), Zurueck: Provenance.Parse(Provenance.Name(quelle))))
            .ToList();
        Check(": jede Quelle kommt durch Name und Parse zurueck",
            herkunftsRundlauf.All(x => x.Zurueck == x.Quelle),
            string.Join(", ", herkunftsRundlauf.Where(x => x.Zurueck != x.Quelle).Select(x => x.Name + "->" + x.Zurueck)));
        Check(": jede gespeicherte Herkunft sperrt den Upload",
            herkunftsRundlauf.All(x => !Provenance.MayUpload(x.Name)),
            string.Join(", ", herkunftsRundlauf.Where(x => Provenance.MayUpload(x.Name)).Select(x => x.Name)));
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
            // CF-23: Herkunft und eigene Kennung kommen aus EINER Auskunft (OriginOf) — die Quelle
            // waehlt ihren Namen und ihre Kennung selbst, der Ablauf vergleicht keinen Namen.
            downloadSource.Contains("origin: herkunft.Origin", StringComparison.Ordinal)
            && downloadSource.Contains("originId: herkunft.OriginId", StringComparison.Ordinal)
            && downloadSource.Contains("bool istSubdl = string.Equals(caps.Key, Data.SourceStore.Subdl", StringComparison.Ordinal)
            && downloadSource.Contains("string eigeneId = istSubdl ? cand.SubdlId : cand.Url;", StringComparison.Ordinal));
        Check("the upload reads the origin from the store before it picks an endpoint",
            uploadSource.Contains("Registry.GetOrigin(contentHashEarly)", StringComparison.Ordinal)
            && uploadSource.Contains("UploadGate.Decide(", StringComparison.Ordinal)
            && uploadSource.Contains("herkunft,", StringComparison.Ordinal));
        Check("the store schema carries the origin and a place for the foreign id",
            // ST-19: die fremde Id steht seit Schema 23 in `reference` (DownloadSourceId), nicht mehr
            // als Spalte an der Zeile — die Herkunft (der Quellen-NAME) bleibt, wo sie war.
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/Entities.cs"))
                .Contains("public string? Origin { get; set; }", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/Entities.cs"))
                .Contains("public string? DownloadSourceId { get; set; }", StringComparison.Ordinal)
            // ST-21: die Spalte steht nicht mehr in einem ALTER-Nachzug, sondern in der DDL der
            // Entity-Tabelle — ein Bestand wird beim Öffnen vollständig übernommen, nicht Spalte für
            // Spalte nachgezogen.
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                .Contains("+ \"Origin TEXT NULL, \"", StringComparison.Ordinal)
            // TM-15: der Marker steht auf 13 (media.TvstShowId kam dazu); die Pruefung fragt den
            // AKTUELLEN Stand, weil ein stehengebliebener Marker die Migration nicht mehr anzeigt.
            // TM-14: er steht inzwischen auf 14 (die Spalten der dritten Quelle).
            // ST-19: 20 — die Spur-Position gehoert in den Schluessel der Gridfilm.
            // ST-19: 21 — die Alt-Tabelle `source_marks` und die Id-Spalte `SubdlId` sind entfallen.
            // ST-21: 22 — die eigenen Kennungen der vier Ebenen.
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                .Contains("CurrentSchemaVersion = 25", StringComparison.Ordinal));

        // ---- 10. eigene Kennzeichen je Quelle und Richtung (TM-12) ---------------------------
        var entities = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/Entities.cs"));
        var dbc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        Check("four own fields exist, one per source and direction",
            // ST-19: die vier Spaltenpaare sind EINE Gridfilm-Zeile je Quelle und Richtung geworden —
            // `SourceId` (Abruf) und `UploadId` (Einsendung) nebeneinander, die Quelle als Wert.
            entities.Contains("public string? DownloadSourceId { get; set; }", StringComparison.Ordinal)
            && entities.Contains("public string? UploadedId { get; set; }", StringComparison.Ordinal)
            && !entities.Contains("public string? SubdlDownloadId { get; set; }", StringComparison.Ordinal)
            && !entities.Contains("public string? TvSubtitlesUploadId { get; set; }", StringComparison.Ordinal));
        Check("schema 11 adds them to sidecars AND embeds",
            // ST-19: Statt neun Spalten je Tabelle trägt die Gridfilm die Quelle im WERT — Schema 19
            // zieht die zwei Felder der Gridfilm nach und legt die Altspalten nieder.
            // ST-21: der Marker steht auf 22.
            dbc.Contains("CurrentSchemaVersion = 25", StringComparison.Ordinal)
            && dbc.Contains("+ \"UploadedId TEXT NULL, \"", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"))
                .Contains("public static void EnsureBadAppleColumns(", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"))
                .Contains("ALTER TABLE badapple ADD COLUMN ReportState", StringComparison.Ordinal));
        Check("the download writes the field of its own source",
            // CF-23: die Spaltenzuordnung steht EINMAL (OriginOf); die Schreibstellen nennen nur noch
            // die drei Felder der Auskunft.
            downloadSource.Contains("subdlDownloadId: herkunft.Subdl", StringComparison.Ordinal)
            && downloadSource.Contains("tvSubtitlesDownloadId: herkunft.Tvst", StringComparison.Ordinal)
            && downloadSource.Contains("\"tvsubtitles\" => new StoredOrigin(caps.Key, eigeneId, null, eigeneId, null, null)", StringComparison.Ordinal)
            // SR-21: die vierte Quelle hat ihre eigene Kennung in der Auskunft — sonst schreibt der Abruf
            // sie in die Zeile von SubDL.
            && downloadSource.Contains("new StoredOrigin(caps.Key, eigeneId, null, null, null, eigeneId)", StringComparison.Ordinal)
            && downloadSource.Contains("osDownloadId: herkunft.Os", StringComparison.Ordinal));
        Check("the upload writes SubDL's id into SubDL's field",
            // ST-19: die zweite Schreibstelle (`subdlId: uploadId?.ToString(…)` in die Spalte
            // `embeds.SubdlId`) ist entfallen — die Einsende-Id steht ausschliesslich an der Marke.
            uploadSource.Contains("subdlUploadId: subdlMarke.Id", StringComparison.Ordinal)
            && !uploadSource.Contains("subdlId: uploadId?.ToString(System.Globalization.CultureInfo.InvariantCulture)", StringComparison.Ordinal));
        Check("each family address carries its upload id in its OWN field (TM-14)",
            uploadSource.Contains("tvSubtitlesUploadId: tvstMarke.Id", StringComparison.Ordinal)
            && uploadSource.Contains("moviesubtitlesUploadId: msubMarke.Id", StringComparison.Ordinal)
            // die Marke kommt aus EINER Stelle, die die eigene Id der Quelle nimmt oder eine vergibt
            && uploadSource.Contains("knownId ?? ergebnis.SourceId", StringComparison.Ordinal));
        var ownId = Provenance.OwnUploadId(SubtitleProvider.TvSubtitles, "abc123", "The.Sample.S02E24.720p", new DateTime(2026, 11, 15, 14, 30, 12, DateTimeKind.Utc));
        Check("a missing id is replaced by our own, unmistakably prefixed",
            ownId.StartsWith("own:tvsubtitles:20261115T143012Z:", StringComparison.Ordinal)
            && Provenance.IsOwnUploadId(ownId)
            && !Provenance.IsOwnUploadId("170678"));
        Check("the minted id is reproducible for the same input and differs for another subtitle",
            ownId == Provenance.OwnUploadId(SubtitleProvider.TvSubtitles, "abc123", "The.Sample.S02E24.720p", new DateTime(2026, 11, 15, 14, 30, 12, DateTimeKind.Utc))
            && ownId != Provenance.OwnUploadId(SubtitleProvider.TvSubtitles, "def456", "The.Sample.S02E24.720p", new DateTime(2026, 11, 15, 14, 30, 12, DateTimeKind.Utc)));
        Check("only the source that took the upload gets its mark",
            uploadSource.Contains("subdlUploadId: subdlMarke.Id", StringComparison.Ordinal)
            && uploadSource.Contains("tvSubtitlesUploadId: tvstMarke.Id", StringComparison.Ordinal)
            && uploadSource.Contains("moviesubtitlesUploadId: msubMarke.Id", StringComparison.Ordinal)
            // MarkOf gibt (null, null) fuer eine Quelle, die nicht genommen hat — keine Marke ohne Upload.
            // TM-18: ein ANGENOMMENER Versuch ohne Kennung ist die Ausnahme (SKIP mit Beleg).
            && uploadSource.Contains("if (!ergebnisse.TryGetValue(quelle, out var ergebnis) || (!ergebnis.Ok && !ergebnis.SourceAccepted))", StringComparison.Ordinal)
            && !uploadSource.Contains("subdlUploadId: vonZweiter", StringComparison.Ordinal));
        Check("the id is read back from the episode page, never invented",
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/TvSubtitlesClient.cs"))
                .Contains("public async Task<string?> FindUploadedIdAsync(", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/UploadResult.cs"))
                .Contains("public string? SourceId { get; init; }", StringComparison.Ordinal));

        // ---- 11. Reup und Kreuzkontamination (TM-13) -----------------------------------------
        // SR-07: keine Vorgabewerte fuer die dritte Quelle. Mit `movieSubtitlesSwitch = false` liess ein
        // vergessener Aufruf die Filmquelle still aus — im fruehen Tor war genau das der Fall.
        var gateSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/UploadGate.cs"));
        Check("SR-07: every source of the gate is required, the film source has no default",
            !gateSrc.Contains("bool movieSubtitlesSwitch = false", StringComparison.Ordinal)
            && !gateSrc.Contains("bool movieSubtitlesAlready = false", StringComparison.Ordinal)
            && gateSrc.Contains("bool movieSubtitlesSwitch, bool movieSubtitlesAlready)", StringComparison.Ordinal));

        Check("SR-07: the early gate asks the film source too — it used to answer 'nothing to do' for a film",
            uploadSource.Contains("var gateFrueh = Api.Endpoints.UploadGate.Decide(", StringComparison.Ordinal)
            // ST-45: die Filmquelle wird nicht mehr von Hand angehaengt — die Ziele kommen aus der
            // Registry, und welche Quelle eine Medienart fuehrt, sagt die Engine selbst (ST-29).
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
        // TM-14: die Film-Adresse der Familie steht im SELBEN Tor — eigener Schalter, eigene Marke,
        // eigene Antwort. Sie ist die dritte Adresse im Tor, aber keine dritte Quelle in der Reihenfolge.
        Check("the film address is decided by the same gate, with its own switch and its own mark (TM-14)",
            UploadGate.Decide(false, false, null, false, false, movieSubtitlesSwitch: true, movieSubtitlesAlready: false)
                is { MovieSubtitles: true, Subdl: false, TvSubtitles: false, SkipReason: null }
            && UploadGate.Decide(true, true, null, false, false, movieSubtitlesSwitch: true, movieSubtitlesAlready: true)
                is { MovieSubtitles: false, SkipReason: null }
            && UploadGate.Decide(true, true, null, true, true, movieSubtitlesSwitch: true, movieSubtitlesAlready: true).SkipReason
                == "already-uploaded:subdl+tvsubtitles+moviesubtitles"
            && UploadGate.Decide(true, true, null, false, false, movieSubtitlesSwitch: true, movieSubtitlesAlready: false).AllowedCount == 3
            && !UploadGate.Decide(true, true, "moviesubtitles", false, false, movieSubtitlesSwitch: true, movieSubtitlesAlready: false).MovieSubtitles,
            "TM-14: eigenes Feld, eigene Frage");
        Check("the pipeline asks per source, through the one gate — twice, never inline",
            uploadSource.Contains("UploadGate.Decide(", StringComparison.Ordinal)
            && uploadSource.Split("UploadGate.Decide(").Length - 1 >= 2
            // ST-19/ST-45: das Tor fragt die Marke DIESER POSITION, und zwar ueber den einen Helfer
            // mit dem Quellenschluessel — kein Quellenname mehr im Aufruf.
            && uploadSource.Contains("alreadyThere: key => AlreadyAt(", StringComparison.Ordinal)
            && !uploadSource.Contains("Registry.IsUploaded(mediaHash, cand.Lang", StringComparison.Ordinal));

        // ---- 12. "hochgeladen" je Quelle (TM-13) ---------------------------------------------
        var registrySource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check("each source has its own uploaded timestamp, sidecars and embeds alike",
            // ST-19: „hochgeladen je Quelle" ist das Feld `ClosedAt` der Gridfilm-Zeile — je Quelle eine
            // Zeile, statt einer Spalte je Quelle an jeder Untertitel-Zeile.
            entities.Contains("public DateTime? UploadedAt { get; set; }", StringComparison.Ordinal)
            && !entities.Contains("public DateTime? SubdlUploadedAt { get; set; }", StringComparison.Ordinal)
            && dbc.Contains("CurrentSchemaVersion = 25", StringComparison.Ordinal)
            && dbc.Contains("\"UploadedAt TEXT NULL, \"", StringComparison.Ordinal));
        Check("the timestamp is set for the source that took the upload, never for another",
            uploadSource.Contains("subdlUploadedAt: subdlMarke.At", StringComparison.Ordinal)
            && uploadSource.Contains("tvSubtitlesUploadedAt: tvstMarke.At", StringComparison.Ordinal)
            && uploadSource.Contains("moviesubtitlesUploadedAt: msubMarke.At", StringComparison.Ordinal)
            // EIN Zeitpunkt fuer Id und Stempel — sonst traegt die Marke eine andere Sekunde als der Upload
            && uploadSource.Contains("var jetzt = DateTime.UtcNow;", StringComparison.Ordinal));
        Check("\"uploaded to this source\" is read from its own timestamp first",
            // ST-19: eine Frage an die Gridfilm, je Quelle eine Zeile — `IsClosed` = Zeitpunkt oder
            // Einsende-Id. Kein Spaltenpaar mehr, das die Antwort der anderen Quelle vortäuschen könnte.
            registrySource.Contains("SourceStore.TrackMark(_db, mediaHash, Quelle(provider), language, hearingImpaired).IsClosed", StringComparison.Ordinal)
            && !registrySource.Contains("x.TvSubtitlesUploadedAt != null", StringComparison.Ordinal));
        Check("a timestamp is never overwritten with nothing",
            // dieselbe Regel, jetzt an der einen Schreibstelle der Gridfilm: was leer hereinkommt, löscht nichts.
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"))
                .Contains("if (closedAt.HasValue)", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"))
                .Contains("if (!string.IsNullOrEmpty(uploadId))", StringComparison.Ordinal));

        // ---- 13. Reihenfolge und Erfolgsbegriff (TM-14, TM-14) -----------------------------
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
            !downloadSource.Contains("langCands = fremd;", StringComparison.Ordinal)
            && downloadSource.Contains("candidates.AddRange(fremd);", StringComparison.Ordinal)
            && downloadSource.Contains("{Counts}, order {Order}", StringComparison.Ordinal)
            && downloadSource.Contains("langCands.Count(c => Api.Endpoints.Provenance.Name(c.Provider) == engine.Capabilities.Key)", StringComparison.Ordinal)
            && !downloadSource.Contains("tvZuerst", StringComparison.Ordinal));
        Check("the ranking leads with the source in the query order, pack and score stay behind it (TM-14/TM-14)",
            downloadSource.Contains(".OrderBy(x => QuellenRang(quellenRang, Api.Endpoints.Provenance.Name(x.Cand.Provider)))", StringComparison.Ordinal)
            && downloadSource.Contains(".ThenByDescending(x => x.Pack)", StringComparison.Ordinal));
        Check("a source change restarts the correction hunt instead of ending it (TM-14)",
            downloadSource.Contains("var offeneAndereQuelle = ranked.Skip(attempts).Where(x => x.Cand.Provider != cand.Provider)", StringComparison.Ordinal)
            && downloadSource.Contains("correctionHuntAbandoned = false;", StringComparison.Ordinal)
            && downloadSource.Contains("refusalsThisRun = 0;", StringComparison.Ordinal));
        Check("the fetch path asks the candidate's own source switch, through ONE helper, before the fetch (TM-14)",
            // CF-23: der Helfer fragt die ENGINE der Quelle (Capability DownloadEnabled) ueber ihren Schluessel.
            downloadSource.Contains("private bool SourceAllowed(string key) => _sources.DownloadOn(key);", StringComparison.Ordinal)
            && downloadSource.Contains("if (!SourceAllowed(cand.Provider))", StringComparison.Ordinal)
            && downloadSource.Contains("if (!SourceAllowed(hi.Provider))", StringComparison.Ordinal)
            && downloadSource.Contains(".Where(engine => engine.Capabilities.DownloadEnabled)", StringComparison.Ordinal)
            && downloadSource.Contains("candidate from {Source} skipped: that source is switched off", StringComparison.Ordinal)
            && !downloadSource.Contains("if (_config.IsDownloadEnabled(Configuration.SubtitleProvider.TvSubtitles))", StringComparison.Ordinal));
        // CF-17 (Konzept 26.11.2026): die Zahl der Dateien im Behaelter kommt aus dem Behaelter SELBST
        // und wird von JEDER Quelle an derselben neutralen Stelle gefuehrt — nicht aus einem Dateinamen,
        // nicht aus einer Quellen-Marke. Die Statistik liest nur diese eine Zahl (CF-17).
        var subdlSource760 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlEngine.cs"));
        var tvstSource760 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Tvst/TvstEngine.cs"));
        var tvstEndpoints760 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/TvSubtitlesEndpoints.cs"));
        Check("the container's file count is read from the container, for every source",
            downloadSource.Contains("cand.ContainerFileCount >= 2", StringComparison.Ordinal)
            && subdlSource760.Contains("ContainerFileCount = c.UnpackFiles.Count", StringComparison.Ordinal)
            && tvstSource760.Contains("ContainerFileCount = h.ContainerFileCount", StringComparison.Ordinal)
            && tvstEndpoints760.Contains("pack.Count", StringComparison.Ordinal)
            && !downloadSource.Contains("OriginalName.EndsWith(\".zip\"", StringComparison.Ordinal));

        // CF-17 (26.11.2026): die Unterscheidung "heruntergeladen, aber nicht erfolgreich" lebt weiter,
        // sie entscheidet jetzt VOR der Zaehlung, ob ein Save ueberhaupt zaehlt (Pack oder Untertitel).
        Check("a kept original is a download but not a success while auto-sync is on",
            downloadSource.Contains("bool erfolg = !_config.QaDownloadAutoSync || alignedForNaming;", StringComparison.Ordinal)
            && downloadSource.Contains("summary.DownloadedWithoutSignificance++;", StringComparison.Ordinal));

        // DL-21-Nachtrag (29.12.2026): ein behaltenes Original ist kein Erfolg, es bleibt nur als
        // verbrannter Kandidat vorgemerkt. RecordSuccess laeuft nur nach einem echten Erfolg
        // (alignedForNaming / hiAligned); der "original"-Marker steht davon unabhaengig.
        Check("DL-21-Nachtrag: main-track RecordSuccess only runs after a proven save",
            downloadSource.Contains("if (alignedForNaming) // DL-21-Nachtrag: main RecordSuccess only after real success", StringComparison.Ordinal)
            && downloadSource.Contains("_qaFails.RecordSuccess(item.Id.ToString(), lang);", StringComparison.Ordinal));
        Check("DL-21-Nachtrag: HI-track RecordSuccess mirrors the main rule and the original marker stands on its own",
            downloadSource.Contains("if (hiAligned) // DL-21-Nachtrag: HI RecordSuccess only after real success", StringComparison.Ordinal)
            && downloadSource.Contains("kind: \"original\"", StringComparison.Ordinal)
            && CountOccurrences(downloadSource, "kind: \"original\"") == 2);

        // ---- 14. Quellenabhaengige Vorpruefungen und Herkunft an jeder Ablage (TM-14/TM-12) -----
        var cfgSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/PluginConfiguration.cs"));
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
        var originArgs = System.Text.RegularExpressions.Regex.Matches(downloadSource, @"origin: herkunft\w*\.Origin").Count;
        Check($"every MarkDownloaded call carries its origin ({originArgs}/{markCalls})",
            markCalls >= 4 && originArgs == markCalls);
        Check("the run-end line names the downloads that did not pass the significance",
            downloadSource.Contains("{NotSignificant} saved without significance", StringComparison.Ordinal));
        var taskSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeDownloadTask.cs"));
        var offStateSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/WorkerOffState.cs"));
        Check("the download task asks whether ANY source downloads, not whether SubDL does",
            taskSource.Contains("config.AnyDownloadEnabled", StringComparison.Ordinal)
            && !taskSource.Contains("IsDownloadEnabled(SubtitleProvider.Subdl)", StringComparison.Ordinal));

        // SR-24 (Betreiber-Entscheid 30.11.2026: „nur diejenigen engines refiren die ins quota gelaufen
        // sind" — und auf die Rueckfrage, ob der Ruecktritt des Ankers bleibt: „Dann geht die Funktion mit
        // weg"): RS-22 ist gestrichen. Die Aufgaben fragen kein anstehendes Feuer mehr; dafuer holt jede
        // genau einmal den Umfang des Feuers ab und gibt ihn dem Lauf mit.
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

        // SR-24 (Betreiber-Entscheid 30.11.2026): das Feuer traegt die Quellen mit, die ins Kontingent
        // gelaufen sind, und der Abruf schneidet seine Engine-Liste darauf zu. Die uebrigen Laeufe
        // (Anker, Ankunft, Handlauf, Aufschub) setzen den Umfang nie — sie fragen alle Engines.
        var koord897 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSchedulerCoordinator.cs"));
        var download897 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        var order897 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/SourceOrder.cs"));
        Check("SR-24: das Feuer fuehrt die anfordernden Quellen je Richtung",
            koord897.Contains("_recoveryFireDownloadSources", StringComparison.Ordinal)
            && koord897.Contains("_recoveryFireUploadSources", StringComparison.Ordinal)
            && koord897.Contains("quellen.Add(quelle)", StringComparison.Ordinal)
            && koord897.Contains("also waits for {Source}", StringComparison.Ordinal));
        Check("SR-24: der Umfang ueberlebt einen Neustart (Feuer-Datei, '+'-getrennt)",
            koord897.Contains("\\\"downloadSources\\\"", StringComparison.Ordinal)
            && koord897.Contains("string.Join(\"+\", _recoveryFireDownloadSources)", StringComparison.Ordinal)
            && koord897.Contains("raw.Split('+', StringSplitOptions.RemoveEmptyEntries)", StringComparison.Ordinal));
        Check("SR-24: der Abruf fragt nur die Engines des Feuers",
            download897.Contains("public IReadOnlyCollection<string>? OnlySources", StringComparison.Ordinal)
            && download897.Contains("SourceOrder.Engines(_sources, _config, isSeries, OnlySources)", StringComparison.Ordinal)
            && download897.Contains("effectiveReset.ToUniversalTime(),", StringComparison.Ordinal)
            && download897.Contains("zugabeFenster.Item2,", StringComparison.Ordinal)
            && download897.Contains("quelle);", StringComparison.Ordinal));
        Check("SR-24: der Filter laesst nie eine leere Liste stehen (veralteter Umfang schaltet nichts stumm)",
            order897.Contains("IReadOnlyCollection<string>? only = null", StringComparison.Ordinal)
            && order897.Contains("only == null || only.Count == 0", StringComparison.Ordinal)
            && order897.Contains("gefiltert.Count > 0 ? gefiltert : alle", StringComparison.Ordinal));
        Check("SR-24: kein Umfang ohne Feuer — wer das Feuer abbestellt oder aufgibt, leert die Quellen",
            koord897.Contains("_recoveryFireDownloadSources.Clear(); // SR-24: no scope without a fire", StringComparison.Ordinal)
            && koord897.Contains("_recoveryFireUploadSources.Clear(); // SR-24: no scope without a fire", StringComparison.Ordinal)
            && koord897.Contains("_recoveryFireDownloadSources.Clear(); // SR-24", StringComparison.Ordinal));
        // SR-24: der Umfang wird jetzt im gemeinsamen Helfer beider Töpfe abgeholt — die Vereinigung
        // geht einmalig in den Lauf, die Mengen werden danach geleert, damit der NAECHSTE Lauf wieder
        // alle Engines fragt.
        Check("SR-24: der Umfang wird einmalig abgeholt (kein zweiter Lauf erbt ihn)",
            koord897.Contains("public string[]? TakeFiredScope(bool upload)", StringComparison.Ordinal)
            && koord897.Contains("_firedScopeDownload = umfangFest.Length > 0 ? umfangFest : null;", StringComparison.Ordinal)
            && koord897.Contains("_recoveryFireDownloadSources.Clear(); // SR-24", StringComparison.Ordinal));

        // RS-22 (Betreiber-Korrektur 03.12.2026: „Nur den scheduled upload/download unterbinden bei
        // anliegendem recovery fire in die Richtung. Nicht manual. Das ist ein Unterschied und war
        // deutlich kommuniziert"): der Ruecktritt gehoert dem ZEITPLAN. Der Handlauf aus der
        // Oberflaeche startet die Richtung direkt und fragt das Feuer nicht.
        var handlaufQuelle = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeRunController.cs"));
        var guiQuelle886 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        var verteilerQuelle886 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeEventDispatcher.cs"));
        Check("SR-24: der Handlauf startet die Richtung mit eigenem Grund und holt KEINEN Feuer-Umfang ab",
            handlaufQuelle.Contains("string grund = \"manual-\" + dir;", StringComparison.Ordinal)
            && handlaufQuelle.Contains("dispatcher.TriggerCycle(grund)", StringComparison.Ordinal)
            && !handlaufQuelle.Contains("GetPendingFireUtc", StringComparison.Ordinal)
            && !handlaufQuelle.Contains("TakeFiredScope", StringComparison.Ordinal));
        Check("SR-24: die Knoepfe starten den Handlauf statt der geplanten Aufgabe",
            guiQuelle886.Contains("subdlRunDirection('download')", StringComparison.Ordinal)
            && guiQuelle886.Contains("subdlRunDirection('upload')", StringComparison.Ordinal)
            && guiQuelle886.Contains("Plugins/SubdlSync/Run', { direction: direction }", StringComparison.Ordinal)
            && !guiQuelle886.Contains("subdlStartTask('Sub Scribe — Subtitle Download')", StringComparison.Ordinal)
            && !guiQuelle886.Contains("subdlStartTask('Sub Scribe — Subtitle Upload')", StringComparison.Ordinal));
        Check("SR-24: von Hand abgelehnt werden nur eine abgeschaltete Richtung und ein laufender Zyklus",
            handlaufQuelle.Contains("direction-disabled", StringComparison.Ordinal)
            && handlaufQuelle.Contains("cycle-busy", StringComparison.Ordinal)
            && handlaufQuelle.Contains("[Authorize(Policy = \"RequiresElevation\")]", StringComparison.Ordinal)
            // Der Klassenweg darf KEIN [action] tragen: sonst haengt ASP.NET den Aktionsweg an und
            // die Route heisst Run/Run (prod 03.12.2026: POST Run -> 405).
            && handlaufQuelle.Contains("[Route(\"Plugins/SubdlSync\")]", StringComparison.Ordinal)
            && !handlaufQuelle.Contains("[Route(\"Plugins/SubdlSync/[action]\")]", StringComparison.Ordinal)
            && verteilerQuelle886.Contains("\"manual-download\" => CycleDirection.DownloadOnly", StringComparison.Ordinal)
            && verteilerQuelle886.Contains("\"manual-upload\" => CycleDirection.UploadOnly", StringComparison.Ordinal));

        // RT-07 (Betreiberanweisung 02.12.2026: „Arrival downloads und uploads bei freiem lock bitte immer
        // anstoßen. Egal ob quota irgendwo besetzt oder nicht."): eine Ankunft startet, sobald kein Zyklus
        // läuft. Der Ankunftspfad fragt vorher WEDER ein Kontingent NOCH ein anstehendes Feuer — die
        // Wartelogik aus RS-22 lebt nur in den beiden Aufgaben und darf hier nie ankommen.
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
            $"Ankunftspfad {arrivalPath.Length} Zeichen");
        Check("SR-24: der Feuer-Umfang erreicht den Ankunftspfad nie — er wird nur in den Aufgaben abgeholt",
            dispatcherSrc.Length > 0
            && !arrivalPath.Contains("GetPendingFireUtc", StringComparison.Ordinal)
            && !arrivalPath.Contains("TakeFiredScope", StringComparison.Ordinal)
            && !dispatcherSrc.Contains("TakeFiredScope", StringComparison.Ordinal));

        // SR-24 (Betreiberanweisung 02.12.2026, woertlich: "Arrivals loesen auch keine Recovery runs aus. Sie
        // laufen bei freiem lock einfach, sonst verzoegert um job spacing. Ein bereits anstehendes recovery
        // bleibt unberuehrt. Das einzige was einen Recovery run triggert bei erschoepftem tagesquota ist damit
        // ein scheduled run."): der Ankunfts-Zyklus stellt nie ein Feuer, und der Nachlauf wartet JobSpacing.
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
        // SR-24 (Betreiberanweisung 03.12.2026: „Evtl statt 3 strikes eine Zwangspause von jobspacing
        // minutes einführen dann darf die jeweilige engine wieder starten? Entweder es klappt.. dann
        // weiter oder es klappt nicht dann wieder strike 1, strike 2, strike 3... Jobspacing minutes
        // Zwangspause"): der dritte Strich nimmt eine Quelle nicht mehr aus dem Lauf, er stellt sie für
        // JobSpacingMinutes zur Seite — danach wird sie erneut gefragt, und die Leiter beginnt von vorn.
        var pauseSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        int strikePos = pauseSource.IndexOf("striche >= FehlschlaegeBisAusfall", StringComparison.Ordinal);
        int strikeEnd = strikePos < 0 ? -1 : pauseSource.IndexOf("return null;", strikePos, StringComparison.Ordinal);
        var strikeBlock = strikePos >= 0 && strikeEnd > strikePos
            ? pauseSource.Substring(strikePos, strikeEnd - strikePos)
            : string.Empty;
        //  (Betreiberanweisung 28.12.2026: „Keine Sonderrolle für subdl"): die Trennung nach
        // Kontingent (SR-24) und die Zwangspause (SR-24) sind gefallen. Der dritte Strich nimmt
        // JEDE Quelle fuer den Rest des Laufs heraus und setzt ein Feuer nach der Stundenregel.
        Check(": the third strike takes every source out for the rest of the run",
            strikeBlock.Length > 0
            && strikeBlock.Contains("MerkeQuelleTot(name, sofort: true);", StringComparison.Ordinal)
            && !strikeBlock.Contains("MerkeZwangspause", StringComparison.Ordinal)
            && !strikeBlock.Contains("Stundenfeuer", StringComparison.Ordinal),
            $"{strikeBlock.Length} Zeichen im Strike-Block");
        Check(": no source has a special role — the split and the forced pause are gone",
            !pauseSource.Contains("Stundenfeuer(", StringComparison.Ordinal)
            && !pauseSource.Contains("MerkeZwangspause", StringComparison.Ordinal)
            && !pauseSource.Contains("IstInZwangspause", StringComparison.Ordinal)
            && !pauseSource.Contains("_pauseBis", StringComparison.Ordinal),
            "Sonderrolle steht noch im Code");
        Check(": the dedicated fire uses the hour rule (anchor hour after next, 5..35 min)",
            pauseSource.Contains("ScheduleQuotaRecoveryFire(", StringComparison.Ordinal)
            && pauseSource.Contains("upload: false,\n                DateTime.UtcNow,\n                \"hour\",", StringComparison.Ordinal)
            && coordinatorSrc.Contains("ScheduleHourRecoveryFire(upload, Sources.Subsource.SubsourceBackoff.HourRecoveryAnchor", StringComparison.Ordinal),
            "Feuer mit Fenster hour");
        Check(": the search path takes the same way out",
            CountOccurrences(pauseSource, "MerkeQuelleTot(name, sofort: true);") >= 1
            && CountOccurrences(pauseSource, "MerkeQuelleTot(key, sofort: true);") >= 1,
            "ein Aus-Weg je Pfad");
        int totAufrufe = CountOccurrences(pauseSource, "MerkeQuelleTot(");
        int rateLimitedPos = pauseSource.IndexOf("SourceFault.RateLimited or Sources.SourceFault.AuthFailed", StringComparison.Ordinal);
        int rateLimitedEnd = rateLimitedPos < 0 ? -1 : pauseSource.IndexOf("return null;", rateLimitedPos, StringComparison.Ordinal);
        var rateLimitedBlock = rateLimitedPos >= 0 && rateLimitedEnd > rateLimitedPos
            ? pauseSource.Substring(rateLimitedPos, rateLimitedEnd - rateLimitedPos)
            : string.Empty;
        Check("SR-24: a rejected key and a spent day quota still leave the run — waiting does not heal those",
            totAufrufe > 10
            && rateLimitedBlock.Contains("MerkeQuelleTot(", StringComparison.Ordinal),
            $"{totAufrufe} MerkeQuelleTot-Aufrufe, RateLimit-Zweig {(rateLimitedBlock.Length > 0 ? "haelt die Quelle draussen" : "nicht gefunden")}");

        // SR-27 (Befund 03.12.2026, 12:28:38): drei Meldeauftraege — der tvst-Staffelpack
        // "seasonpack:512:9:en:22" und die beiden subsource-Nummern 1781368/3055878 — lagen alle unter
        // der Quelle "subdl". RecordSkippedCandidates hatte `source = SourceStore.Subdl` als
        // Standardwert, und keine der sechs Aufrufstellen gab eine Quelle mit; QueueReport(row) prueft
        // zusaetzlich kein CanReport. Folge: Meldungen liefen in den SubDL-Weg, den es fuer tvst und
        // subsource nicht gibt, tvst bekam nichts, und die Verbrannt-Liste verglich nur Kennungen.
        var qaTrackerSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/QaFailTracker.cs"));
        Check("SR-27: a burned candidate carries its own source, not a default of \"subdl\"",
            !qaTrackerSource.Contains("source = SourceStore.Subdl", StringComparison.Ordinal)
            && qaTrackerSource.Contains("string source,\n", StringComparison.Ordinal)
            && qaTrackerSource.Contains("IReadOnlyDictionary<string, string>? sources = null", StringComparison.Ordinal),
            "RecordSkippedCandidates ohne Standardquelle, mit Quellen-Karte");
        int meldeAufrufe = CountOccurrences(pauseSource, "_qaFails.RecordSkippedCandidates(");
        int mitQuelle = 0;
        for (int i = pauseSource.IndexOf("_qaFails.RecordSkippedCandidates(", StringComparison.Ordinal);
             i >= 0;
             i = pauseSource.IndexOf("_qaFails.RecordSkippedCandidates(", i + 1, StringComparison.Ordinal))
        {
            int ende = pauseSource.IndexOf(");", i, StringComparison.Ordinal);
            if (ende < 0)
            {
                continue;
            }

            string block = pauseSource.Substring(i, ende - i);
            if (block.Contains("Provenance.Name(", StringComparison.Ordinal)
                || block.Contains("qaRejectedSources", StringComparison.Ordinal))
            {
                mitQuelle++;
            }
        }

        Check("SR-27: every call site hands its own source to the store",
            meldeAufrufe == 6 && mitQuelle == 6,
            $"{mitQuelle}/{meldeAufrufe} Aufrufstellen mit Quelle");
        Check("SR-27: a report job only exists where the source has a report route",
            pauseSource.Contains("private void QueueReport(BadAppleEntity row)", StringComparison.Ordinal)
            && pauseSource.Contains("_sources.ByKey(row.Source)?.Capabilities.CanReport != true", StringComparison.Ordinal),
            "QueueReport(row) prueft CanReport");
        Check("SR-27: the skip memory compares source and identifier together",
            pauseSource.Contains("_qaFails.GetSkippedBySource(item.Id.ToString(), lang)", StringComparison.Ordinal)
            && !pauseSource.Contains("_qaFails.GetSkippedCandidates(item.Id.ToString(), lang)", StringComparison.Ordinal)
            && qaTrackerSource.Contains("public Dictionary<string, HashSet<string>> GetSkippedBySource(", StringComparison.Ordinal),
            "GetSkippedBySource im Walk");
        Check("SR-27: a mixed walk remembers the source per identifier",
            pauseSource.Contains("qaRejectedSources[RemoteIdOf(cand)] = Api.Endpoints.Provenance.Name(cand.Provider);", StringComparison.Ordinal)
            && pauseSource.Contains("qaRejectedFacts, \"qa\", qaRejectedSources);", StringComparison.Ordinal),
            "Quellen je Kennung im Sammelaufruf");

        var seederSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("the queue fills for the direction, not for SubDL — a spent SubDL allowance does not empty it",
            seederSource.Contains("bool downloadQueueable = config.AnyDownloadEnabled", StringComparison.Ordinal)
            && seederSource.Contains("(downloadAllowed || Sources.SourceRegistry.FamilySeriesDownloadOn(config))", StringComparison.Ordinal)
            && seederSource.Contains("config.AnyUploadEnabled", StringComparison.Ordinal)
            && seederSource.Contains("UploadTodoSources(item, mediaPath, config)", StringComparison.Ordinal));
        Check("the off-state of a direction is asked for the direction, not for SubDL",
            offStateSource.Contains("return !config.AnyDownloadEnabled", StringComparison.Ordinal)
            && offStateSource.Contains("return !config.AnyUploadEnabled", StringComparison.Ordinal));

        // ---- 15. Upload: beide Endpunkte hintereinander (TM-14) --------------------------------
        Check("the upload walks the sources of the configured order — one loop, one result per source (TM-14/TM-14)",
            uploadSource.Contains("var quellenReihenfolge = UploadSourceOrder(isSeries);", StringComparison.Ordinal)
            // CF-23: die Reihenfolge kommt aus der Registry (Engines), nicht aus einer Enum-Folge.
            && uploadSource.Contains("Api.Endpoints.SourceOrder.Engines(_sources, _config, art)", StringComparison.Ordinal)
            && orderSource.Contains("PluginConfiguration.DownloadSourceOrder.SubdlFirst", StringComparison.Ordinal)
            && uploadSource.Contains("foreach (var quelle in quellenReihenfolge)", StringComparison.Ordinal)
            && uploadSource.Contains("var ergebnisse = new Dictionary<Configuration.SubtitleProvider, UploadResult>();", StringComparison.Ordinal)
            && uploadSource.Contains("zustaendig.Add(quelle);", StringComparison.Ordinal)
            && uploadSource.Contains("await Task.WhenAll(laeufe).ConfigureAwait(false);", StringComparison.Ordinal)
            // CF-23: „welche Quelle hat genommen" ist EINE Frage (die Hauptsuche ueber ihre Faehigkeit,
            // die Familien-Adresse ueber NeedsFilmRecord) — keine drei benannten Schalter.
            && uploadSource.Contains("bool subdlGenommen = Api.Endpoints.Provenance.Provider(MainSearchKey) is { } haupt", StringComparison.Ordinal)
            && uploadSource.Contains("foreach (var filmEngine in _sources.Engines.Where(e => e.Capabilities.NeedsFilmRecord))", StringComparison.Ordinal)
            && !uploadSource.Contains("var vonZweiter = false;", StringComparison.Ordinal));
        Check("each endpoint's switch is asked right before its start — through ONE helper, skip instead of break (TM-14)",
            // ST-35: derselbe eine Helfer, jetzt mit dem Ausfall-Zusatz.
            uploadSource.Contains("_sources.UploadOn(key) && !_quellenAus.Contains(key) && !Sources.SourceTraffic.IsOutForRun(key)", StringComparison.Ordinal)
            && uploadSource.Contains("if (!SourceAllowed(quelle))", StringComparison.Ordinal)
            && uploadSource.Contains("source {Source} skipped: that source is switched off, nothing sent", StringComparison.Ordinal)
            && !uploadSource.Contains("_config.IsUploadEnabled(Configuration.SubtitleProvider.Subdl)", StringComparison.Ordinal)
            && !uploadSource.Contains("_config.IsUploadEnabled(Configuration.SubtitleProvider.TvSubtitles)", StringComparison.Ordinal));
        Check("the provenance gate still decides PER SOURCE — a refused source is skipped, the chain runs on (TM-14/TM-14)",
            uploadSource.Contains("if (!Api.Endpoints.UploadGate.May(gate, quelle))", StringComparison.Ordinal)
            && uploadSource.Contains("Api.Endpoints.Provenance.OriginBlockedReason(herkunft)", StringComparison.Ordinal)
            && uploadSource.Contains("Api.Endpoints.Provenance.MayUpload(herkunft)", StringComparison.Ordinal)
            && uploadSource.Contains("Api.Endpoints.UploadGate.Decide(", StringComparison.Ordinal));

        // ---- 16. Trockenlauf: eine Zeile je Quelle, keine Zugangsdaten (UP-25) -----------------
        // Der Trockenlauf stand als EIN Ausstieg vor der Kette: eine Zeile fuer zwei Endpunkte, und
        // MissingCredentials verlangte fuer ihn Benutzername und Passwort, obwohl er keinen einzigen
        // Aufruf macht. Beides ist gemessen (jf-test, 15.11.2026) und beides wird hier festgehalten.
        var trockenOhneLogin = Conf(c =>
        {
            c.DryRun = true;
            c.UploadEnabled = true;
            c.SubdlUploadEnabled = true;
            c.TvSubtitlesUploadEnabled = true;
            c.Username = string.Empty;
            c.Password = string.Empty;
        });
        Check("a dry run is not refused for missing SubDL credentials (UP-25)",
            trockenOhneLogin.MissingCredentials().Count == 0
            && uploadSource.Contains("if (!_config.DryRun && !CapsOf(quelle).ReadyForUpload)", StringComparison.Ordinal),
            "missing=" + string.Join(",", trockenOhneLogin.MissingCredentials()));

        var dryLineTvst = uploadSource.IndexOf("DryRunLine(quelle)", StringComparison.Ordinal);
        var dryBlockStart = uploadSource.IndexOf("if (_config.DryRun)", StringComparison.Ordinal);
        var secondSourceCall = uploadSource.IndexOf("await SendToSourceAsync(", StringComparison.Ordinal);
        Check("the tvst branch has its own dry-run guard BEFORE its call — one line per source (UP-25)",
            dryLineTvst > 0 && dryBlockStart > 0 && secondSourceCall > 0
            && dryLineTvst > dryBlockStart
            && dryLineTvst < secondSourceCall
            && uploadSource.Contains("\"[\" + Api.Endpoints.Provenance.Name(quelle) + \"] DRY-RUN would upload {Name} [{Lang}]\"", StringComparison.Ordinal)
            && uploadSource.Contains("foreach (var quelle in UploadSourceOrder(isSeries))", StringComparison.Ordinal)
            && uploadSource.Contains("if (!SourceAllowed(quelle))", StringComparison.Ordinal)
            // ST-26: der Endpunkt ist aus der Kette verschwunden — die Quelle wird ueber ihren AUFTRAG
            // angesprochen, und ihr eigener Schalter wird vorher gefragt (TM-14).
            && uploadSource.Contains("return SendToTvSubtitlesAsync(", StringComparison.Ordinal)
            && uploadSource.Contains("if (!SourceAllowed(quelle))", StringComparison.Ordinal),
            "tvst line @" + dryLineTvst + ", dry block @" + dryBlockStart + ", call @" + secondSourceCall);

        // ---- 17. TMDb ist die einzige Pflicht, SubDL faellt ohne Konfiguration aus der Kette (TM-01) --
        var ohneTmdb = Conf(c => { c.TmdbApiKey = string.Empty; });
        var ohneSubdlKonfig = Conf(c =>
        {
            c.UploadEnabled = true;
            c.DownloadEnabled = true;
            c.Username = string.Empty;
            c.Password = string.Empty;
            c.ApiKey = string.Empty;
        });
        Check("missing TMDb blocks the run, missing SubDL configuration does not (TM-01)",
            ohneTmdb.MissingCredentials().Contains("TMDb API key (v3)")
            && ohneSubdlKonfig.MissingCredentials().Count == 0,
            "ohne Tmdb=" + string.Join(",", ohneTmdb.MissingCredentials())
            + " ohne SubDL=" + string.Join(",", ohneSubdlKonfig.MissingCredentials()));

        Check("SubDL without its credentials steps aside instead of blocking — both directions (TM-01)",
            !ohneSubdlKonfig.IsConfiguredForUpload(SubtitleProvider.Subdl)
            && ohneSubdlKonfig.IsConfiguredForUpload(SubtitleProvider.TvSubtitles)
            && !ohneSubdlKonfig.IsConfiguredForDownload(SubtitleProvider.Subdl)
            && ohneSubdlKonfig.IsConfiguredForDownload(SubtitleProvider.TvSubtitles)
            && uploadSource.Contains(
                "\"[Sub Scribe] {Name} [{Lang}] — source {Source} skipped — not configured (required for SubDL only)\"",
                StringComparison.Ordinal)
            && downloadSource.Contains(
                "if (!caps.ReadyForDownload)", StringComparison.Ordinal)
            && downloadSource.Contains(
                "if (_sources.MainSearch?.Capabilities.ReadyForDownload != true)", StringComparison.Ordinal)
            && downloadSource.Contains(
                "\"[Sub Scribe-D] {File} — SubDL skipped — not configured (required for SubDL only)\"", StringComparison.Ordinal));

        // --- Abschnitt 16: Rip-Zuordnung fuer den tvst-Upload (QA-07) ---
        // Gemessen 15.11.2026 im scharfen Lauf: die Seite lehnt jede Folge mit "rip must be one of
        // WEB, HDTV, HEVC, DVDRip, DVDSCR, BDRip, BluRay" ab, weil der Release-Name "WEB-DL" sagt.
        var tvClientSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/TvSubtitlesClient.cs"));
        Check("der Release-Name wird auf einen der sieben Rip-Werte gezogen (QA-07)",
            tvClientSource.Contains("public static string RipFromQuality(string? quality)", StringComparison.Ordinal)
            && tvClientSource.Contains("return \"WEB\";", StringComparison.Ordinal)
            && tvClientSource.Contains("return \"HEVC\";", StringComparison.Ordinal)
            && tvClientSource.Contains("return \"BDRip\";", StringComparison.Ordinal)
            && tvClientSource.Contains("return \"BluRay\";", StringComparison.Ordinal));

        Check("der Endpunkt bekommt den Rip durch die Zuordnung, nicht den rohen N amen (QA-07)",
            uploadSource.Contains("TvSubtitlesClient.RipFromQuality(quality)", StringComparison.Ordinal));

        Check("das Hearing-impaired-Kaestchen wird gesendet, wenn der Untertitel es ist (QA-07)",
            tvClientSource.Contains("new KeyValuePair<string, string>(\"hi\", \"1\")", StringComparison.Ordinal)
            && tvClientSource.Contains("if (hearingImpaired)", StringComparison.Ordinal));

        Check("die Fehlermeldung nennt nicht mehr den falschen Parameter (QA-07)",
            !tvClientSource.Contains("nameof(showId));", StringComparison.Ordinal));

        // --- Abschnitt 17: die Upload-Queue fragt je Quelle, nicht quellenblind (TM-14) ---
        // Gemessen 15.11.2026, 16:04: nach 27 SubDL-Uploads reihte der Seeder 0 Folgen ein
        // ("scan finished (upload) — 0 upload queued"), weil "schon hochgeladen" aus Status=Uploaded
        // gelesen wurde — also "irgendwo hochgeladen". Der zweite Endpunkt bekam nie seinen Versuch.
        Check("die Upload-Queue fragt je Quelle statt quellenblind (TM-14)",
            seederSource.Contains("UploadTodoFor(item, mediaPath, config, quelle,", StringComparison.Ordinal)
            && seederSource.Contains("registry.ArePositionsTerminalFor(mediaHash", StringComparison.Ordinal)
            && seederSource.Contains("registry.CountKnownPairsFor(mediaHash, quelle)", StringComparison.Ordinal)
            && uploadSource.Contains("registry.IsSidecarUploadedTo(looseHash, quelle)", StringComparison.Ordinal)
            && !seederSource.Contains("registry.CountKnownPairs(mediaHash)", StringComparison.Ordinal)
            && !seederSource.Contains("registry.ArePositionsTerminal(mediaHash", StringComparison.Ordinal)
            && !seederSource.Contains("registry.CountKnownPairs(mediaHash)", StringComparison.Ordinal)
            && !uploadSource.Contains("registry.IsSidecarUploaded(looseHash)", StringComparison.Ordinal));

        Check("der Helfer nimmt nur eingeschaltete UND konfigurierte Quellen, und die Marke liest EINE Regel (TM-14)",
            seederSource.Contains("foreach (var quelle in UploadSources(config, isSeries))", StringComparison.Ordinal)
            // CF-23: der Helfer waehlt die Quellen ueber ihre Sitze (Faehigkeit + Medienart + Schalter);
            // die Zugangsdaten bleiben die eine zusaetzliche Frage an die Konfiguration.
            && seederSource.Contains(
                ".Where(seat => Sources.SourceSwitches.UploadOn(seat.Key, config))",
                StringComparison.Ordinal)
            && seederSource.Contains(
                "if (Api.Endpoints.Provenance.Provider(seat.Key) is { } quelle && config.IsConfiguredForUpload(quelle))",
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
            // ST-19: die Spur fragt IHRE Position — eine Marke je Position, nicht je Paar.
            && registrySource.Contains(
                "return IsUploadedToPosition(mediaHash, track.SubPos, track.Language, track.HearingImpaired ?? false, provider);",
                StringComparison.Ordinal));

        // --- Abschnitt 18: auch der KOPF des Laufs fragt je Quelle (TM-14) ---------------------
        // Gemessen 15.11.2026, 16:17 im scharfen Lauf: der Seeder hatte nach Abschnitt 17 27 Folgen
        // quellenweise eingereiht, und die Pipeline warf sie alle mit "[SubDL] SKIP {File} — upload
        // file-complete" wieder weg — die Dateimarke stand von den SubDL-Uploads. Ergebnis "0 uploaded".
        Check("die Pipeline ueberspringt nur, wenn ALLE eingeschalteten und konfigurierten Quellen fertig sind (TM-14)",
            uploadSource.Contains("Registry.IsCompleteFor(earlyHash, quelle, kopfSignatur)", StringComparison.Ordinal)
            && uploadSource.Contains("if (quellen.Count > 0 && offeneQuellen.Count == 0)", StringComparison.Ordinal)
            && uploadSource.Contains(
                "private List<Configuration.SubtitleProvider> UploadSources(bool? isSeries) =>", StringComparison.Ordinal)
            && uploadSource.Contains(
                "_config.DryRun || CapsOf(quelle).ReadyForUpload", StringComparison.Ordinal)
            // Die blinde Frage darf im Kopf des Laufs nicht mehr stehen — sie war der Defekt.
            && !uploadSource.Contains("IsSubtitlesUploaded(", StringComparison.Ordinal));

        Check("UP-36: die Abrechnung bildet das Sprachkennzeichen ab, bevor sie den Store fragt",
            uploadSource.Contains("LanguageMapper.Canonical(s.Language)", StringComparison.Ordinal)
            && seederSource.Contains("LanguageMapper.Canonical(s.Language)", StringComparison.Ordinal)
            && uploadSource.Contains("Registry.OpenPositionsFor(earlyHash, quelle, kopfPosen.Select(p => p.Position))", StringComparison.Ordinal));

        // --- UP-36..UP-36: Zugeh-Stempel je Quelle, abgeleitet und nicht global -----------------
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
        Check("UP-36: der Store fuehrt ISO, die Quelle bekommt ihren Code erst an der Kante",
            reg557.Contains("public static string? Canonical(string? code)", StringComparison.Ordinal)
            || reg557.Contains("Language.LanguageMapper.Canonical(language) ?? language", StringComparison.Ordinal));
        Check("UP-36: Schema 16 schreibt den Bestand auf ISO um und leert die alten Stempel",
            // ST-19: die Sprachumstellung bleibt unangetastet; das Leeren der Stempel ist mit den
            // Spalten selbst entfallen (die Stempel sind `file`-Zeilen der Gridfilm).
            db557.Contains("private void NormaliseLanguages()", StringComparison.Ordinal)
            && !db557.Contains("media.CompleteSignature = null;", StringComparison.Ordinal)
            && db557.Contains("NormaliseLanguages();", StringComparison.Ordinal));

        Check("UP-36: die Abrechnung fragt JE SPUR ueber IsEmbedTerminalFor, nicht je Paar",
            reg557.Contains("public List<int> OpenPositionsFor(string? mediaHash, SubtitleProvider provider, IEnumerable<int> positions)", StringComparison.Ordinal)
            && reg557.Contains("if (!IsEmbedTerminalFor(mediaHash, pos, provider))", StringComparison.Ordinal)
            && uploadSource.Contains("Registry.OpenPositionsFor(earlyHash, quelle, kopfPosen.Select(p => p.Position))", StringComparison.Ordinal)
            && !uploadSource.Contains("SettlementFor", StringComparison.Ordinal));
        Check("UP-36: die Spursignatur traegt Position, Sprache und HI je Spur",
            reg557.Contains("public static string PositionSignatureOf(", StringComparison.Ordinal)
            && seederSource.Contains("PositionSignatureOf(seedPosen)", StringComparison.Ordinal)
            && uploadSource.Contains("PositionSignatureOf(kopfPosen)", StringComparison.Ordinal));

        Check("UP-36: der Zugeh-Stempel steht JE QUELLE auf der Medienzeile (Schema 16)",
            // ST-19: der Stempel ist eine `file`-Zeile je (Medium, Quelle); die vier Medien-Spalten
            // gibt es nicht mehr, und die Signatur steht als `Fingerprint` daneben.
            db557.Contains("CurrentSchemaVersion = 25", StringComparison.Ordinal)
            && !db557.Contains("ADD COLUMN CompleteSubdl TEXT NULL", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"))
                .Contains("public static void WriteFileMark(", StringComparison.Ordinal)
            // und die Altspalten stehen in der Liste, die der Übernahmelauf niederlegt
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/SourceMatrixMigration.cs"))
                .Contains("\"media\", new[] { \"CompleteSubdl\", \"CompleteTvSubtitles\", \"CompleteMsub\", \"CompleteSignature\" }", StringComparison.Ordinal));
        Check("UP-36/UP-36: eine Frage — Stempel da UND Signatur unveraendert",
            reg557.Contains("public bool IsCompleteFor(string? mediaHash, SubtitleProvider provider, string? signature)", StringComparison.Ordinal)
            && reg557.Contains("public void MarkCompleteFor(string? mediaHash, SubtitleProvider provider, string? signature)", StringComparison.Ordinal)
            && reg557.Contains("public static string PositionSignatureOf(", StringComparison.Ordinal)
            // ST-19: die Signatur gehört zur `file`-Marke und wird dort verglichen — je Quelle.
            && reg557.Contains("return string.Equals(marke.Fingerprint ?? string.Empty, signature, StringComparison.Ordinal);", StringComparison.Ordinal));
        Check("UP-36/UP-36: die Abrechnung zaehlt entschieden, nicht hoffnungsvoll",
            reg557.Contains("public List<int> OpenPositionsFor(", StringComparison.Ordinal)
            && reg557.Contains("if (!IsEmbedTerminalFor(mediaHash, pos, provider))", StringComparison.Ordinal)
            && uploadSource.Contains("var offen = Registry.OpenPositionsFor(earlyHash, quelle, kopfPosen.Select(p => p.Position))", StringComparison.Ordinal)
            && uploadSource.Contains("Registry.MarkCompleteFor(earlyHash, quelle, kopfSignatur)", StringComparison.Ordinal));
        Check("UP-36: Kopf und Einreiher stellen dieselbe Frage",
            uploadSource.Contains("!Registry.IsCompleteFor(earlyHash, quelle, kopfSignatur)", StringComparison.Ordinal)
            && seederSource.Contains("registry.IsCompleteFor(", StringComparison.Ordinal)
            && seederSource.Contains("ContentHashRegistry.PositionSignatureOf(seedPosen)", StringComparison.Ordinal));

        // --- UP-35: der Folgentitel steht im Kommentar ------------------------------------------
        Check("UP-35/UP-35: der Folgentitel geht ueber den Kommentar-Bauer mit, ein Platzhalter nicht",
            ticketSource.Contains("string? EpisodeTitle = null);", StringComparison.Ordinal)
            && tvstSource.Contains("episodeTitle: ticket.EpisodeTitle", StringComparison.Ordinal)
            && tvstSource.Contains("showTitle: ticket.ShowName", StringComparison.Ordinal)
            && tvstSource.Contains("year: ticket.MovieYear", StringComparison.Ordinal)
            && uploadSource.Contains("EpisodeTitle = EpisodeTitleOf(mediaPath)", StringComparison.Ordinal)
            && uploadSource.Contains("EpisodenPlatzhalter", StringComparison.Ordinal));

        // --- UP-38: eine Sammel-Karte statt eines Tabellendurchlaufs je Staffel -------------------
        Check("UP-38: beide Staffelfragen kommen aus einer Karte, die einmal je Lauf gelesen wird",
            uploadSource.Contains("_allePacks ??= Registry.PacksBySeason();", StringComparison.Ordinal)
            && uploadSource.Contains("_alleSprachen ??= Registry.LanguagePairsBySeason();", StringComparison.Ordinal)
            && !uploadSource.Contains("Registry.LanguagesInSeason(", StringComparison.Ordinal)
            && !uploadSource.Contains("Registry.PacksInSeason(", StringComparison.Ordinal)
            && reg557.Contains("public Dictionary<(string ImdbId, int Season), HashSet<(string Language, bool HearingImpaired)>> LanguagePairsBySeason()", StringComparison.Ordinal)
            && reg557.Contains("public Dictionary<(string ImdbId, int Season), HashSet<(string Language, bool HearingImpaired)>> PacksBySeason()", StringComparison.Ordinal));

        // --- UP-36: der billige Kopf-Ausstieg (UP-04 wiederhergestellt) -------------------------
        // Befund 17.11.2026: der Kopf fragte je Datei GetMediaStreams, die Positions-Abrechnung je
        // Quelle und ein Urteil je Textspur — bei 1.415 Dateien pro Zyklus fuer 155 Uploads. UP-04
        // verlangt den Ausstieg vor ffprobe, Verzeichnisliste und API. Geprueft wird der Ort: der
        // Ausstieg steht VOR dem Stream-Abruf, und er fragt die Marke je Quelle.
        Check("UP-36: der billige Kopf-Ausstieg steht vor dem Stream-Abruf und fragt die Marke je Quelle",
            uploadSource.Contains("stamped complete for every source, no stream read (UP-36)", StringComparison.Ordinal)
            && uploadSource.Contains("Registry.IsCompleteFor(earlyHash, quelle, null)", StringComparison.Ordinal)
            && uploadSource.IndexOf("stamped complete for every source, no stream read (UP-36)", StringComparison.Ordinal)
                < uploadSource.IndexOf("_mediaSourceManager.GetMediaStreams(item.Id)", StringComparison.Ordinal)
            && reg557.Contains("public DateTime? NewestCompletionStamp(string? mediaHash)", StringComparison.Ordinal));

        // --- UP-40: Extraktions-Sperre je Spur (1d/7d/30d/nie) -----------------------------------
        Check("UP-40: eine gescheiterte Spur wird als Ablehnung geparkt und faellt aus der Extraktionsliste",
            uploadSource.Contains("Registry.EmbedRejectedReason(mediaHash, position) == RejectReason.ExtractionFailed", StringComparison.Ordinal)
            && uploadSource.Contains("every open text stream is parked after an extraction failure, no ffmpeg pass (UP-40)", StringComparison.Ordinal)
            && uploadSource.Contains("Registry.ExtractRejectIsStale(mediaHash, position, ExtractRetryAfter)", StringComparison.Ordinal)
            && reg557.Contains("public bool ExtractRejectIsStale(string? mediaHash, int subPos, TimeSpan ttl)", StringComparison.Ordinal)
            && reg557.Contains("zeile is { Reason: RejectReason.ExtractionFailed }", StringComparison.Ordinal)
            && entities.Contains("public const string ExtractionFailed = \"extraction-failed\";", StringComparison.Ordinal));
        Check("UP-40: eine fehlende Datei wird nicht als Extraktionsfehler geparkt",
            uploadSource.Contains("bool dateiDa = File.Exists(mediaPath);", StringComparison.Ordinal)
            && uploadSource.Contains("reason: RejectReason.ExtractionFailed", StringComparison.Ordinal)
            && uploadSource.IndexOf("bool dateiDa = File.Exists(mediaPath);", StringComparison.Ordinal)
                < uploadSource.IndexOf("reason: RejectReason.ExtractionFailed", StringComparison.Ordinal));
        Check("UP-40_T16: eine Titel-Pause ist kein Urteil und wird nicht im Absage-Speicher gemerkt",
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

        // --- DL-01 / DL-02: zwei Bestandskonzepte, deren Wegfall am 17.11.2026 ohne Beleg war
        //     und deshalb als Anforderung festgeschrieben wurde --------------------------------
        var apiClientSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeApiClient.cs"));
        Check("DL-01: kein Kandidaten-Deckel je Sprache — der Schalter ist weg und keine Aufrufstelle setzt die Schwelle",
            !cfgSource.Contains("DownloadMaxCandidatesPerLanguage", StringComparison.Ordinal)
            && apiClientSource.Contains("int maxCandidatesPerLanguage = 0", StringComparison.Ordinal)
            && !downloadSource.Contains("maxCandidatesPerLanguage", StringComparison.Ordinal)
            && !uploadSource.Contains("maxCandidatesPerLanguage", StringComparison.Ordinal));
        Check("DL-02: kein IMDb-Pflicht-Schalter — die Leiter holt die fehlende IMDb-Id aus TMDb",
            !cfgSource.Contains("DownloadRequireImdb", StringComparison.Ordinal)
            && downloadSource.Contains("ResolveImdbAsync", StringComparison.Ordinal)
            && !downloadSource.Contains("DownloadRequireImdb", StringComparison.Ordinal));

        // --- RS-01: Takt 100-650, Vorgabe 450, Hinweis auf SubDLs 500/h ---------------------------
        var guiSource593 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        var configSource593 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/PluginConfiguration.cs"));
        Check("RS-01: das Feld heisst 50-500 und laesst nicht mehr zu",
            guiSource593.Contains("Transfer rate per hour (50&ndash;500)", StringComparison.Ordinal)
            && guiSource593.Contains("id=\"UploadsPerHour\" name=\"UploadsPerHour\" type=\"number\" is=\"emby-input\" min=\"50\" max=\"500\"", StringComparison.Ordinal));
        Check("RS-01: die Beschreibung nennt nur noch Takt und Vorgabe — kein SubDL-Hinweis mehr",
            guiSource593.Contains("Paces the gap between two real transfers (uploads or downloads). Default: 450.", StringComparison.Ordinal)
            && !guiSource593.Contains("SubDL temporarily blocks", StringComparison.Ordinal));
        Check("RS-01: beim Speichern wird auf 50-500 begrenzt, der Rueckfall ist 450",
            guiSource593.Contains("Math.min(500, Math.max(50, uph))", StringComparison.Ordinal)
            && guiSource593.Contains("document.querySelector('#UploadsPerHour').value) || 450", StringComparison.Ordinal));
        Check("RS-01: die Vorgabe im Konfigurationsmodell ist 450",
            configSource593.Contains("UploadsPerHour = 450;", StringComparison.Ordinal));

        // --- TM-19: das Nein einer Quelle wird gemerkt -----------------------------------------------
        var refusal605 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/SourceRefusalStore.cs"));
        var up605 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var db605 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        Check("TM-19: ein gemerktes Nein gilt nur fuer genau diesen Inhalt",
            refusal605.Contains("public static bool StillRefused(", StringComparison.Ordinal)
            && refusal605.Contains("if (row == null || !string.Equals(row.Signature, signature, StringComparison.Ordinal))", StringComparison.Ordinal));
        // TM-18 hat die Wortliste durch das Urteil ersetzt: gemerkt wird jedes Refused, eine Stoerung
        // (NoVerdict) nie. Die Pruefung haelt jetzt diese Zusage fest, nicht mehr die alte Liste.
        Check("TM-19/TM-18: gemerkt wird ein inhaltliches Nein, kein Rate-Limit und kein Abbruch",
            refusal605.Contains("public static bool ShouldRemember(string? reason, Api.UploadVerdict verdict)", StringComparison.Ordinal)
            && refusal605.Contains("return verdict == Api.UploadVerdict.Refused;", StringComparison.Ordinal)
            && !refusal605.Contains("\"timeout\"", StringComparison.Ordinal));
        Check("TM-19: vor dem Quellen-Lauf wird gefragt, nach dem Lauf gemerkt, bei Erfolg vergessen",
            up605.Contains("SourceRefusalStore.StillRefused(", StringComparison.Ordinal)
            && up605.Contains("SourceRefusalStore.Put(", StringComparison.Ordinal)
            && up605.Contains("SourceRefusalStore.Forget(", StringComparison.Ordinal));
        Check("TM-19: die Tabelle source_refusals entsteht beim Start und wird unter demselben Namen gelesen",
            db605.Contains("CREATE TABLE IF NOT EXISTS source_refusals (", StringComparison.Ordinal)
            && db605.Contains("e.ToTable(\"source_refusals\");", StringComparison.Ordinal));

        // --- ST-17: jeder Store hilft sich selbst -----------------------------------------------
        var storeDir617 = Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry");
        var ohneSelbsthilfe = new List<string>();
        foreach (string datei in new[] { "TmdbAnswerStore.cs", "AiredSeasonStore.cs", "PackSeasonStore.cs", "SourceRefusalStore.cs", "TitleFailureStore.cs" })
        {
            string quelle = ReadText(Path.Combine(storeDir617, datei));
            if (!quelle.Contains("Plugin.Instance?.SharedDbContext?.Context", StringComparison.Ordinal))
            {
                ohneSelbsthilfe.Add(datei);
            }
        }

        Check("ST-17: JEDER Store holt sich einen fehlenden Kontext selbst",
            ohneSelbsthilfe.Count == 0,
            ohneSelbsthilfe.Count == 0 ? "alle fünf" : string.Join(", ", ohneSelbsthilfe));

        // --- ST-17: alle Stores haengen an beiden Startwegen -----------------------------------------
        var pl616 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Plugin.cs"));
        Check("ST-17: es gibt genau eine Stelle, die alle Stores anhaengt",
            System.Text.RegularExpressions.Regex.Matches(pl616, @"\bAttachStores\(_sharedDbContext\.Context, logger, DataFolderPath, Configuration\.LogMode\);").Count == 2
            && pl616.Contains("private static void AttachStores(", StringComparison.Ordinal));
        Check("ST-17: Verweigerungen und Titelsperre sind dabei, nicht nur die drei alten",
            pl616.Contains("SourceRefusalStore.Attach(db);", StringComparison.Ordinal)
            && pl616.Contains("TitleFailureStore.Attach(db);", StringComparison.Ordinal)
            && pl616.Contains("TitleFailureStore.AttachLogger(logger);", StringComparison.Ordinal)
            && pl616.Contains("PackSeasonStore.Attach(db);", StringComparison.Ordinal)
            && pl616.Contains("AiredSeasonStore.Attach(db);", StringComparison.Ordinal)
            && pl616.Contains("TmdbAnswerStore.Attach(db);", StringComparison.Ordinal));
        Check("ST-17: kein Store wird mehr am Helfer vorbei angehaengt",
            !System.Text.RegularExpressions.Regex.IsMatch(pl616, @"(?<!AttachStores[\s\S]{0,1200})Registry\.(TmdbAnswer|AiredSeason|PackSeason|SourceRefusal|TitleFailure)Store\.Attach\(_sharedDbContext\.Context\);"));
        // --- LG-08: kein stiller Fehlschlag mehr ----------------------------------------------------
        var tfs615 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/TitleFailureStore.cs"));
        var pl615 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Plugin.cs"));
        Check("LG-08: der Titelspeicher hat ein Protokoll und meldet jeden Fehlschlag",
            tfs615.Contains("public static void AttachLogger(ILogger? log)", StringComparison.Ordinal)
            && tfs615.Contains("title store: closing {Key} failed", StringComparison.Ordinal)
            && tfs615.Contains("title store: writing {Key} failed", StringComparison.Ordinal)
            && tfs615.Contains("title store: reading {Key} failed", StringComparison.Ordinal));
        Check("LG-08: auch ein nicht angehaengter Store und ein fehlender Eintrag sind sichtbar",
            tfs615.Contains("NOT attached — the ladder can only count within the run", StringComparison.Ordinal)
            && (tfs615.Contains("NOT in the store — the ladder runs again (LG-08)", StringComparison.Ordinal)
                || tfs615.Contains("not in the store (LG-08)", StringComparison.Ordinal))
            && tfs615.Contains("is closed ({Reason}, attempts {Attempts}, closing {Closings})", StringComparison.Ordinal));
        Check("LG-08: das Plugin haengt das Protokoll beim Start an",
            pl615.Contains("TitleFailureStore.AttachLogger(logger);", StringComparison.Ordinal));

        // --- ST-16: der Store wird je Gegenstand geschrieben -----------------------------------------
        var reg614 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check("ST-16: Flush schreibt wirklich, statt leer zu bleiben",
            reg614.Contains("public void Flush() => _db.FlushPending();", StringComparison.Ordinal)
            && !System.Text.RegularExpressions.Regex.IsMatch(reg614, @"public void Flush\(\)\s*\{\s*\}"));
        var dl614 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        int fl614d = dl614.IndexOf("Registry.Flush();", StringComparison.Ordinal);
        int la614d = fl614d > 0 ? dl614.IndexOf("LAUF download", fl614d, StringComparison.Ordinal) : -1;
        Check("ST-16: das gilt generell — auch die Download-Pipeline schreibt je Gegenstand",
            fl614d > 0 && la614d > fl614d && la614d - fl614d < 800);
        int fl614 = up605.IndexOf("Registry.Flush();", StringComparison.Ordinal);
        int la614 = fl614 > 0 ? up605.IndexOf("LAUF upload", fl614, StringComparison.Ordinal) : -1;
        Check("ST-16: die Pipeline schreibt am Ende jedes Gegenstands",
            fl614 > 0 && la614 > fl614 && la614 - fl614 < 800);

        // --- UP-03: die Pumpe bleibt gefuettert ------------------------------------------------------
        var la613 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/ExtractionLookahead.cs"));
        Check("UP-03: der Vorlauf wird an jedem Gegenstand angemeldet, auch wenn er uebersprungen wird",
            up605.Contains("private void MeldeVorlauf(", StringComparison.Ordinal)
            && up605.Contains("MeldeVorlauf(vorlauf, items, itemIndex, runCt);", StringComparison.Ordinal));
        Check("UP-03: die Anmeldung steht auch im Pfad 'item settled before extraction'",
            System.Text.RegularExpressions.Regex.IsMatch(up605, @"MeldeVorlauf\(vorlauf, items, itemIndex, runCt\);\s*summary\.SettledItems\+\+;"));
        Check("UP-03: es laufen nie zwei ffmpeg — vor einer frischen Extraktion wird die Pumpe freigegeben",
            la613.Contains("public void Freigeben()", StringComparison.Ordinal)
            && la613.Contains("UP-03: release the pump first, then extract ourselves", StringComparison.Ordinal)
            && la613.IndexOf("Freigeben();", la613.IndexOf("var frisch = await FfmpegTools.ExtractAllAsync", StringComparison.Ordinal) - 200, StringComparison.Ordinal) > 0);

        // --- TM-19: die tvst-Kennung wird nicht mehr nachgelesen -------------------------------------
        var tvstEp612 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/TvSubtitlesEndpoints.cs"));
        Check("TM-19: der tvst-Versand wartet nicht mehr auf eine Kennung, die es nicht gibt",
            tvstEp612.Contains("reading the identifier back is GONE", StringComparison.Ordinal)
            && !tvstEp612.Contains("FindUploadedIdAsync(", StringComparison.Ordinal)
            && tvstEp612.Contains("string? id = null;", StringComparison.Ordinal));
        Check("TM-19: die eigene Marke steht bereit, damit das Paar trotzdem geschlossen wird",
            up605.Contains("we write our own marker (TM-19)", StringComparison.Ordinal)
            && up605.Contains("Provenance.OwnUploadId", StringComparison.Ordinal));

        // --- SR-06: EIN Namensraum fuer Plan und Sammler --------------------------------------------
        // Befund 20.11.2026 (Operator: „Wichtiger waere dass der Speichermerker gesetzt ist … damit er
        // das naechste Mal nicht nochmal so lange braucht"): 522 Urteile wurden geschrieben, der Plan
        // fragte aber einen anderen Namensraum und sah keines davon.
        var store657 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/PackSeasonStore.cs"));
        Check("SR-06: der Namensraum des Fuellens steht EINMAL im Store, nicht in jeder Klasse",
            store657.Contains("public const string FillTagSuffix = \"|fill\";", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"))
                .Contains("private const string FillTagSuffix = Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.FillTagSuffix;", StringComparison.Ordinal));

        // --- SR-09: Positionen zaehlen nur die Spuren IM Container ---------------------------------
        // Befund 20.11.2026: Sampleland S02E02 hat zwei .de-SRT neben dem MKV; der Sammler bildete die
        // Position ueber Jellyfins Liste MIT den Beidateien, ffmpeg bekam `-map 0:s:2` auf einer Datei
        // mit zwei Untertitelspuren, antwortete „Stream map '' matches no streams." (exit 234) — und
        // die Spur galt als „extraction failed", obwohl sie im Container liegt.
        Check("SR-09: der Sammler zaehlt wie der Einzelpfad nur die Spuren im Container",
            uploadSource.Contains("private List<MediaStream> ContainerSubtitleStreams(BaseItem item)", StringComparison.Ordinal)
            && uploadSource.Contains(".Where(s => s.Type == MediaStreamType.Subtitle && !s.IsExternal)", StringComparison.Ordinal)
            && uploadSource.Contains("allSubs = ContainerSubtitleStreams(item);", StringComparison.Ordinal)
            && uploadSource.Contains("var spurenDesItems = ContainerSubtitleStreams(item);", StringComparison.Ordinal));

        Check("SR-45: Regel-Zuschlaege werden beim Signatur-Vergleich beidseitig ignoriert, alte Zeilen bleiben",
            // SR-09/SR-45/SR-45: die Zuschlagskonstanten |fill=N und |plan=N sind wieder weg.
            // Der Vergleich klappt auch fuer alte Zeilen, weil PlainSignature den Suffix abschneidet.
            !store657.Contains("public const string FillSignatureVersion", StringComparison.Ordinal)
            && !store657.Contains("public const string SeasonSignatureVersion", StringComparison.Ordinal)
            && store657.Contains("public static string PlainSignature(string? signature)", StringComparison.Ordinal)
            && store657.Contains("PlainSignature(signature), PlainSignature(currentSignature)", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"))
                .Contains("PackSeasonStore.PlainSignature(", StringComparison.Ordinal));

        // --- SR-09: ein gescheiterter ffmpeg-Durchlauf ist kein Urteil ---------------------------------
        var iface659 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/IPackFiller.cs"));
        Check("SR-09: der Sammler wertet den Exit-Code des Durchlaufs aus und faesst einzeln nach",
            uploadSource.Contains("var (extracted, exit) = await FfmpegTools", StringComparison.Ordinal)
            && uploadSource.Contains("if (exit != 0)", StringComparison.Ordinal)
            && uploadSource.Contains("retried one by one", StringComparison.Ordinal));

        Check("SR-09: ein gescheiterter Durchlauf wird NICHT als Speichermerker geschrieben",
            iface659.Contains("bool LastFillInconclusive { get; }", StringComparison.Ordinal)
            && uploadSource.Contains("public bool LastFillInconclusive { get; private set; }", StringComparison.Ordinal)
            && uploadSource.Contains("LastFillInconclusive = false;", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"))
                .Contains("_filler?.LastFillInconclusive == true", StringComparison.Ordinal));

        Check("SR-09: die zwei toten Methoden mit der alten Zaehlweise sind weg",
            !uploadSource.Contains("ExtractAllStreamsAsync", StringComparison.Ordinal)
            && !uploadSource.Contains("private List<MediaStream> GetTextSubtitleStreams", StringComparison.Ordinal));

        // --- RS-17: es gibt keinen Lang-Stempel ------------------------------------------------
        // Betreiber-Klarstellung 10.12.2026, woertlich: „Wir haben gar keinen lang stempel mehr" —
        // der Takt je Eintrag kommt seit RS-17 aus den Quellen-Zetteln, ein Stempel ueber den ganzen
        // Eintrag haette diese Entscheidung ueberschrieben.
        var tracker661 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/DownloadSearchTracker.cs"));
        Check("RS-17: der Faktor und die verlaengerte Frist sind weg",
            !tracker661.Contains("EmptySearchFactor", StringComparison.Ordinal)
            && !tracker661.Contains("EmptyGap(", StringComparison.Ordinal)
            && !tracker661.Contains("MarkSearchEmpty", StringComparison.Ordinal));
        Check("RS-17: der Takt ist der Takt — auch fuer eine leere Antwort",
            tracker661.Contains("public static TimeSpan NextAskGap(TimeSpan gap) => gap;", StringComparison.Ordinal)
            && tracker661.Contains("TimeSpan frist = NextAskGap(gap) - Tolerance(gap);", StringComparison.Ordinal)
            // die alte Spalte bleibt am Datensatz stehen, sie entscheidet aber nichts mehr
            && !tracker661.Contains("LastSearchEmptyUtc != null)", StringComparison.Ordinal));
        Check("RS-17: die Laufdatei stempelt keinen Leer-Merker mehr",
            !downloadSource.Contains("MarkSearchEmpty", StringComparison.Ordinal)
            && !downloadSource.Contains("SEARCH deferred {File}", StringComparison.Ordinal)
            && !downloadSource.Contains("alleQuellenHabenGeantwortet", StringComparison.Ordinal));

        // --- RS-16: ein unbekanntes Kontingent nimmt keine Quelle aus dem Lauf ---------------------
        // Betreiber-Korrektur 10.12.2026, woertlich: „Das ist aber ein Bug". RS-16 (c)/(d) verlangt
        // die Rueckkehr zur Leiter, nie den Ausschluss; SR-22 verlangt, die 429 der Quelle
        // zuzurechnen, die sie geschickt hat.
        int unlesbar960 = downloadSource.IndexOf("if (read != QuotaRead.Spent)", StringComparison.Ordinal);
        int leiter960 = downloadSource.IndexOf("MerkeQuelleTot(quelle);   // ladder (RS-06/SR-24)", StringComparison.Ordinal);
        int tagespfad960 = downloadSource.IndexOf("if (_dailyLimitWaits >= 1)", StringComparison.Ordinal);
        Check("RS-16: eine unlesbare Auskunft faellt auf die Leiter zurueck, nicht in den Tagespfad",
            unlesbar960 >= 0 && leiter960 > unlesbar960 && tagespfad960 > leiter960
            && !downloadSource.Contains("A spent OR\n        // unreadable allowance keeps the day-long path below", StringComparison.Ordinal));
        int marker960 = downloadSource.IndexOf(
            "_api.ServerRateLimited && !_api.TransientOverload && IsMainSearchCandidate(cand.Provider)", StringComparison.Ordinal);
        int markerZwei960 = marker960 < 0
            ? -1
            : downloadSource.IndexOf(
                "_api.ServerRateLimited && !_api.TransientOverload && IsMainSearchCandidate(cand.Provider)",
                marker960 + 1,
                StringComparison.Ordinal);
        Check("RS-16: der 429-Marker der Hauptsuche trifft keinen fremden Kandidaten",
            marker960 >= 0 && markerZwei960 > marker960
            && downloadSource.Contains("private bool IsMainSearchCandidate", StringComparison.Ordinal));
        Check("RS-16: kein 429-Zweig bleibt ohne die Herkunftspruefung",
            !downloadSource.Contains("_api.ServerRateLimited && !_api.TransientOverload)", StringComparison.Ordinal)
            && downloadSource.Contains(
                "if (_api.ServerRateLimited && !_api.TransientOverload && IsMainSearchCandidate(cand.Provider))",
                StringComparison.Ordinal));
        int suchLeiter960 = downloadSource.IndexOf("if (searchUnreadable)", StringComparison.Ordinal);
        int suchStrich960 = suchLeiter960 < 0
            ? -1
            : downloadSource.IndexOf("MerkeQuelleTot(MainSearchKey);", suchLeiter960, StringComparison.Ordinal);
        int suchEntscheid960 = downloadSource.IndexOf("QuotaStopDecision.Decide(", StringComparison.Ordinal);
        Check("RS-16: auch die Suche faellt bei unlesbarer Auskunft auf die Leiter zurueck",
            suchLeiter960 >= 0 && suchStrich960 > suchLeiter960 && suchEntscheid960 > suchLeiter960);
        Check("RS-16: keine unlesbare Auskunft erreicht den Tagespfad der Suche",
            downloadSource.Contains("unreadable: false", StringComparison.Ordinal)
            && !downloadSource.Contains("searchUnreadable);", StringComparison.Ordinal));

        // --- NF-12: die Pruefrunde faehrt nur, was der Diff beruehrt -------------------------------
        var releaseSh = ReadText(Path.Combine(root2, "scripts/release.sh"));
        var countsPy = ReadText(Path.Combine(root2, "scripts/tests/counts/check.py"));
        var affectedSh = ReadText(Path.Combine(root2, "scripts/tests/affected.sh"));
        Check("NF-12: release.sh laesst den Diff die Suiten nennen und reicht sie an counts weiter",
            releaseSh.Contains("scripts/tests/affected.sh --list", StringComparison.Ordinal)
            && releaseSh.Contains("--suites=$AFFECTED", StringComparison.Ordinal));
        Check("NF-12: affected.sh kennt --list und ALL, counts nimmt --suites",
            affectedSh.Contains("--list)", StringComparison.Ordinal)
            && affectedSh.Contains("echo \"ALL\"", StringComparison.Ordinal)
            && countsPy.Contains("--suites=", StringComparison.Ordinal));

        // --- SR-28: wer nicht antwortet, ist kein Urteil --------------------------------------------
        Check("SR-28: der Stempel fuehrt die Quellenlage mit — als spaete Spalte an file, im Modell und im Nachzug",
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/Entities.cs"))
                .Contains("public string? LastSearchSources { get; set; }", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                .Contains("+ \"LastSearchSources TEXT NULL, \"", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                .Contains("ALTER TABLE file ADD COLUMN LastSearchSources TEXT NULL;", StringComparison.Ordinal));
        Check("RS-19: eine neue Quelle ist von selbst faellig — sie hat noch keinen Zettel",
            // Der Quellen-Fingerabdruck aus SR-28 faellt weg: eine Quelle, die dazukommt, hat fuer den
            // Eintrag keinen Zettel und ist damit faellig; eine, die wegfaellt, fragt niemand mehr.
            tracker661.Contains("foreach (string key in sourceKeys)", StringComparison.Ordinal)
            && tracker661.Contains("if (!stand.TryGetValue(key, out var zettel) || Faellig(zettel, frist, sprachen))", StringComparison.Ordinal)
            && !tracker661.Contains("media.LastSearchSources is { Length: > 0 } gespeichert", StringComparison.Ordinal)
            && downloadSource.Contains("private List<string> EingeschalteteQuellen()", StringComparison.Ordinal));
        Check("SR-28: eine Quelle ohne Antwort faellt fuer den Rest des Laufs aus der Kette — Such- wie Abholweg",
            downloadSource.Contains("MerkeQuelleTot(bremsName, sofort: grund.Kind is Sources.SourceFault.AuthFailed || kontingentBestaetigt);", StringComparison.Ordinal)
            && downloadSource.Contains("MerkeQuelleTot(quelle, sofort: true);", StringComparison.Ordinal)
            // der Kontingent-Fall sitzt in WaitOutDailyLimitAsync, der Abholweg nimmt den Schluessel
            && downloadSource.Contains("WaitOutDailyLimitAsync(engine.Capabilities.Key, ct, frist)", StringComparison.Ordinal));
        Check("SR-28: eine nicht gefragte Quelle zaehlt nicht als Antwort",
            // RS-17: der Stempel, den diese Bedingung einst schuetzte, ist weg — die Zaehlung bleibt,
            // weil sie im Lauf die Auskunft „geantwortet / nicht geantwortet" traegt.
            downloadSource.Contains("uebersprungeneQuellen++;   // SR-28: not asked is not \"nothing found\"", StringComparison.Ordinal)
            && downloadSource.Contains("bool alleQuellenHabenGeantwortet", StringComparison.Ordinal) == false);
        var f949Daten = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        var f949Modell = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/Entities.cs"));
        Check("RS-17: die Frist hat drei Stunden Toleranz — nicht mehr als die Frist selbst",
            // Betreiber-Anweisung 09.12.2026: „Die refetch frist sollte ferner eine Toleranz haben 3
            // stunden vor ablauf darf wieder gesucht werden".
            tracker661.Contains("TimeSpan frist = NextAskGap(gap) - Tolerance(gap);", StringComparison.Ordinal)
            && tracker661.Contains("=> gap > TimeSpan.FromHours(3) ? TimeSpan.FromHours(3) : TimeSpan.Zero;", StringComparison.Ordinal));
        Check("RS-17: jede Quelle merkt sich, wann SIE den Eintrag gefragt hat",
            // Betreiber-Anweisung 09.12.2026: „Evtl kann man die gesuchten quellen die innerhalb der
            // refetch frist erfolgreich waren ja überspringen".
            tracker661.Contains("public void MarkSourceAsked(string itemId, string sourceKey, IReadOnlyList<string>? languages = null)", StringComparison.Ordinal)
            && tracker661.Contains("public bool IsSourceDue(string itemId, TimeSpan gap, string sourceKey, IReadOnlyList<string>? languages = null)", StringComparison.Ordinal)
            && f949Modell.Contains("public string? LastSearchPerSource { get; set; }", StringComparison.Ordinal)
            && f949Daten.Contains("+ \"LastSearchPerSource TEXT NULL, \"", StringComparison.Ordinal)
            && f949Daten.Contains("ALTER TABLE file ADD COLUMN LastSearchPerSource TEXT NULL;", StringComparison.Ordinal));
        Check("RS-17: eine Quelle innerhalb des Fensters wird uebersprungen und gilt als erledigt",
            downloadSource.Contains("if (!_searchTracker.IsSourceDue(item.Id.ToString(), refetchGap, key, targets))", StringComparison.Ordinal)
            && downloadSource.Contains("kuerzlichGefragt.Add(key);", StringComparison.Ordinal)
            && downloadSource.Contains("{Recent} already searched within the window (RS-19)", StringComparison.Ordinal)
            && downloadSource.Contains("_searchTracker.MarkSourceAsked(item.Id.ToString(), key, targets);   // RS-17", StringComparison.Ordinal));

        var f958Pipe = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        var f958Delta = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/StatusCounterDelta.cs"));
        // LG-06: die drei Zahlen stehen jetzt EINMAL am Lauf-Ergebnis; Zuwachs und laufende Anzeige
        // lesen sie dort. Der Test haelt die Regel, nicht den Ort des Ausdrucks.
        Check("LG-06/LG-06: ein Download ist der Abruf — verworfen zaehlt mit, Cache nicht",
            f958Pipe.Contains("private void ZaehleAbruf(DownloadOutcome dl, SubtitleCandidate cand, byte[]? bytes, DownloadRunSummary summary)", StringComparison.Ordinal)
            && f958Pipe.Contains("if (dl.ServedFromCache || (!behaelterOhneFolge && (bytes == null || bytes.Length < 100)))", StringComparison.Ordinal)
            && f958Delta.Contains("download?.StatisticDownloaded ?? 0", StringComparison.Ordinal));
        Check("LG-06/LG-06: ein Staffelpack ist ein Download, auch wenn er verworfen wird",
            f958Pipe.Contains("if (ZaehleSeasonPack(cand, true))", StringComparison.Ordinal)
            && f958Pipe.Contains("public int StatisticSeasonPacks => SeasonPacksDownloaded;", StringComparison.Ordinal)
            && f958Delta.Contains("download?.StatisticSeasonPacks ?? 0", StringComparison.Ordinal));
        Check("LG-06: was nie herunterkam, ist kein Download und kein Verwurf",
            f958Pipe.Contains("Reject(\"format-api\", _api.LastRejectedByFormat, fetched: false)", StringComparison.Ordinal)
            && f958Pipe.Contains("Reject(\"format-tvst\", _tvstFormatRejected, fetched: false)", StringComparison.Ordinal)
            && f958Pipe.Contains("RejectedFetched => RejectedFetchedSingle + RejectedFetchedPacks", StringComparison.Ordinal));
        Check("LG-06: die Verwurf-Zeile zeigt die Teilmenge, nicht die Summe aller Gruende",
            f958Delta.Contains("rejectedDownload: downloadDry ? 0 : download?.StatisticRejected ?? 0", StringComparison.Ordinal)
            && f958Pipe.Contains("public int StatisticRejected => RejectedFetched;", StringComparison.Ordinal));

        // ---- LG-06: Download und Upload heissen, was ueber die Leitung ging ------------------------
        Check("LG-06: eine Antwort aus dem Archiv-Cache ist kein Download",
            f958Pipe.Contains("dl.ServedFromCache", StringComparison.Ordinal)
            && f958Pipe.Contains("// LG-06: ONE counter at the fetch, not at the save.", StringComparison.Ordinal));
        Check("LG-06: die Untertitel im Behaelter werden aus den Bytes gezaehlt",
            f958Pipe.Contains("Api.ArchiveDiskCache.CountSubtitleEntries(bytes)", StringComparison.Ordinal));
        // : der Abruf gibt die gewaehlte Folge zurueck, nicht das Archiv — deshalb fragt der
        // Zaehler zuerst die Quelle, dann die Mitgliederzahl ihrer Suche (tvst meldet sein Staffel-ZIP
        // so), dann die aufgelisteten Mitglieder, und erst zuletzt den Koerper selbst.
        var subdlQuelle = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlEngine.cs"));
        var abgabeDatei = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check(": ein angenommener Behälter zaehlt nicht als Einzelabgabe",
            !abgabeDatei.Contains("(label, count) => { summary.Uploaded += count; }", StringComparison.Ordinal)
            && abgabeDatei.Contains("summary.SeasonPackSubsUploaded +=", StringComparison.Ordinal));

        // CF-16: Lauf und Pruefstand zaehlen ueber dieselbe Funktion.
        var abgabeZaehlung = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadCount.cs"));
        var statistikProbe = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/StatsProbe.cs"));
        Check("CF-16: der Lauf bucht Einzel und Pack ueber UploadCount",
            abgabeDatei.Contains("UploadCount.ForSingle(", StringComparison.Ordinal)
            && abgabeDatei.Contains("UploadCount.ForPack(", StringComparison.Ordinal));
        Check("CF-16: der Pruefstand ruft dieselbe Funktion fuer die Abgabe-Zeilen",
            statistikProbe.Contains("UploadCount.ForSingle(", StringComparison.Ordinal)
            && statistikProbe.Contains("UploadCount.ForPack(", StringComparison.Ordinal));
        Check("CF-16: ein Pack ist EINE Datei mit seinen Mitgliedern",
            abgabeZaehlung.Contains("return (1, Math.Max(1, members));", StringComparison.Ordinal));

        // LG-06 (Betreiber, 14.12.2026: „Zip datei nehmen inhalte zählen"): die Zahl kommt aus dem
        // Behaelter, der rausgeht. Drei Formen mit echten Zahlen — ein Zip mit zehn Eintraegen, ein
        // Auftrag ohne Koerper (die Quelle baut ihren Zip aus den Mitgliedern) und ein leerer Behaelter.
        static byte[] Behaelter(int eintraege)
        {
            using var puffer = new MemoryStream();
            using (var archiv = new ZipArchive(puffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                for (int n = 1; n <= eintraege; n++)
                {
                    using var schreiber = new StreamWriter(archiv.CreateEntry($"Episode.{n:00}.srt").Open(), System.Text.Encoding.UTF8);
                    schreiber.Write("1\r\n00:00:01,000 --> 00:00:03,000\r\nZeile\r\n\r\n");
                }
            }

            return puffer.ToArray();
        }

        Check("LG-06: ein abgegebener Zip wird geoeffnet und seine Eintraege gezaehlt",
            Jellyfin.Plugin.SubScribe.Pipeline.UploadCount.ForDeliveredContainer(Behaelter(10), 10) == (1, 10),
            "zehn Eintraege in einem Behaelter, gezaehlt statt angenommen");
        Check("LG-06: baut die Quelle ihren Zip aus den Mitgliedern, zaehlen die Mitglieder mit Inhalt",
            Jellyfin.Plugin.SubScribe.Pipeline.UploadCount.ForDeliveredContainer(Array.Empty<byte>(), 6) == (1, 6)
            && Jellyfin.Plugin.SubScribe.Pipeline.UploadCount.ForDeliveredContainer(Array.Empty<byte>(), 0) == (1, 1),
            "ohne Koerper zaehlen die Mitglieder; ein leerer Behaelter ist nie null");
        Check("LG-06: ein Einzelkoerper mit zwei Fassungen ist zwei Untertitel",
            Jellyfin.Plugin.SubScribe.Pipeline.UploadCount.ForSingle(1, Behaelter(2)) == (1, 2)
            && Jellyfin.Plugin.SubScribe.Pipeline.UploadCount.ForSingle(1, System.Text.Encoding.UTF8.GetBytes("1\r\n00:00:01,000 --> 00:00:03,000\r\nZeile\r\n\r\n")) == (1, 1),
            "HI und Klartext in einem Koerper (2) gegen ein einzelnes SRT (1)");
        var koordinatorDatei = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check("LG-06: der Koordinator zaehlt den Behaelter, den er sendet",
            koordinatorDatei.Contains("UploadCount.ForDeliveredContainer(", StringComparison.Ordinal)
            && koordinatorDatei.Contains("vorbereitet.Request.Bytes,", StringComparison.Ordinal)
            && !koordinatorDatei.Contains("_countPackUploaded($\"{key.ImdbId} S{key.Season} [{key.Lang}]\", ordered.Count)", StringComparison.Ordinal),
            "die Zahl kommt nicht mehr aus ordered.Count");

        // CF-16: der Schreibvorgang wird gegengelesen.
        // CF-17: der Live-Schnappschuss muss JEDES Feld aus dem Platz fuellen. Fehlte eines (gemessen:
        // UploadedSubs), zeigte die Seite waehrend des Laufs "2/0" — die Datei hatte die Zahl schon.
        var liveDatei = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/LiveRunProgress.cs"));
        var schnappschuss = liveDatei.Substring(liveDatei.IndexOf("public sealed class LiveRunSnapshot", StringComparison.Ordinal));
        schnappschuss = schnappschuss.Substring(0, schnappschuss.IndexOf("public double Percent", StringComparison.Ordinal));
        var schnappFeld = System.Text.RegularExpressions.Regex.Matches(schnappschuss, @"public long (\w+) \{ get; init; \}");
        var getMethode = liveDatei.Substring(liveDatei.IndexOf("public static LiveRunSnapshot Get(bool upload)", StringComparison.Ordinal));
        getMethode = getMethode.Substring(0, getMethode.IndexOf("private static LiveRun Slot", StringComparison.Ordinal));
        var fehlend = schnappFeld.Select(m => m.Groups[1].Value).Where(n => !getMethode.Contains("slot." + n, StringComparison.Ordinal)).OrderBy(n => n, StringComparer.Ordinal).ToList();
        Check("CF-17: jeder Wert des Live-Schnappschusses wird aus dem Platz gefuellt", fehlend.Count == 0,
            string.Join(", ", fehlend));

        // CF-16: das Zaehler-Journal. Jedes Delta wird gebucht, die Summenzeile folgt dem Journal.
        var ledgerDatei = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/StatisticsLedger.cs"));
        var dbDatei = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        // CF-16: der Erfolgszweig der Einzelabgabe muss seine Marke MIT Zeitpunkt und Kennung schreiben.
        // Ohne beides laesst WriteTrackMark den Aufruf fallen, und der naechste Lauf sendet erneut.
        var abgabeQuelle1007 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        // CF-18: die Richtungszeile schliesst sich auch dann, wenn ein anderer Pfad sie geoeffnet hat.
        var verteiler1008 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeEventDispatcher.cs"));
        var koord1010 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check("CF-19: nur sprachunabhaengige Gruende gelten fuer die ganze Staffel",
            koord1010.Contains("bool independentOfLanguage = false", StringComparison.Ordinal)
            && koord1010.Contains("LastRefusalIndependentOfLanguage = independentOfLanguage", StringComparison.Ordinal)
            // SR-05 ist zurueckgezogen: die Vorpruefung, die als einzige sprachunabhaengig urteilte,
            // ist entfallen. Die Eigenschaft, die ihren Grund trug, ebenfalls.
            && !koord1010.Contains("LastCannotJoinIndependentOfLanguage", StringComparison.Ordinal), "");
        var seed1024 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("CF-21: der Seeder benennt keine Beidatei mehr um",
            seed1024.Contains("the name is left as it is (CF-21)", StringComparison.Ordinal)
            && !seed1024.Contains("private string RenameSidecar(", StringComparison.Ordinal)
            && !seed1024.Contains("File.Move(loosePath", StringComparison.Ordinal), "");

        var speicher1023 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/PackSeasonStore.cs"));
        Check("CF-19: ein gespeichertes Urteil wird zurueckgelesen und gemeldet",
            speicher1023.Contains("NOT stored — the read-back found another value", StringComparison.Ordinal)
            && speicher1023.Contains("verdict {Id}: {Ergebnis} ({Sig})", StringComparison.Ordinal), "");

        var koord1022 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check("CF-20: die Staffel-Phase misst ihre fuenf Teile",
            koord1022.Contains("public static string? PhaseStats()", StringComparison.Ordinal)
            && koord1022.Contains("public static void NoteFill(long ticks)", StringComparison.Ordinal)
            && koord1022.Contains("_hasPackTicks +=", StringComparison.Ordinal)
            && koord1022.Contains("_sprachTorTicks +=", StringComparison.Ordinal), "");

        var speicher1021 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ExtractedTrackStore.cs"));
        Check("CF-20: der Text haengt am Inhalt, nicht an Groesse und Zeit",
            speicher1021.Contains("public static string? ContentKeyFor(", StringComparison.Ordinal)
            && speicher1021.Contains("public static string? SignatureOf(string? codec, string? title, bool forced, bool isDefault)", StringComparison.Ordinal)
            && !speicher1021.Contains("stream.Language", StringComparison.Ordinal), "");

        var reg1020 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check("CF-20: Spur ueber den Index und gemerkte Quellenfrage",
            reg1020.Contains("_uploadedMemo", StringComparison.Ordinal)
            && reg1020.Contains("spuren.Find(x => x.SubPos == subPos)", StringComparison.Ordinal)
            && reg1020.Contains("private void InvalidateCaches()", StringComparison.Ordinal), "");

        var reg1019 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check("CF-20: die drei Fragen messen sich selbst",
            reg1019.Contains("public static string? GateStats()", StringComparison.Ordinal)
            && reg1019.Contains("_completeTicks +=", StringComparison.Ordinal)
            && reg1019.Contains("_terminalTicks +=", StringComparison.Ordinal)
            && reg1019.Contains("_pairsTicks +=", StringComparison.Ordinal), "");

        var reg1018 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check("CF-20: die Spurentabelle wird einmal je Zugriff indiziert",
            reg1018.Contains("TracksByHash()", StringComparison.Ordinal)
            && reg1018.Contains("private System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<TrackEntity>> TracksByHash()", StringComparison.Ordinal), "");

        var seed1017 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("CF-20: ein Registry-Zugriff je Scan, ein Hash je Folge",
            seed1017.Contains("_scanRegistry ??= new Registry.ContentHashRegistry(db)", StringComparison.Ordinal)
            && seed1017.Contains("knownHash ?? registry.GetMediaHash(mediaPath)", StringComparison.Ordinal)
            && seed1017.Contains("UploadTodoSources(item, mediaPath, config, itemStreams, itemLoose, hashDerFolge)", StringComparison.Ordinal), "");

        var seed1016 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("CF-20: die Profilzeile trennt Ordnerblick und Quellenpruefung",
            seed1016.Contains("folder {Loose} ms, sources {Quellen} ms", StringComparison.Ordinal)
            && seed1016.Contains("profil.LooseMs += itemTakt.ElapsedMilliseconds - vorLoose;", StringComparison.Ordinal)
            && seed1016.Contains("profil.QuellenMs += itemTakt.ElapsedMilliseconds - vorQuellen;", StringComparison.Ordinal), "");

        var gate1015 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/LanguageTagGate.cs"));
        var seed1015 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("CF-21: der Schalter laesst den Seeder die Codes wieder ins File schreiben",
            !seed1015.Contains("writeToContainer: false", StringComparison.Ordinal)
            && seed1015.Contains("var resolved = gate.RunAsync(", StringComparison.Ordinal), "");
        Check("CF-21: die Statistik zaehlt nur wirklich geschriebene Dateien",
            seed1015.Contains("return resolved.Written > 0 ? 1 : 0;", StringComparison.Ordinal), "");
        Check("CF-21: die Schreibroutine steht hinter der Ausstiegsstelle",
            gate1015.IndexOf("!writeToContainer", StringComparison.Ordinal)
            < gate1015.IndexOf("FfmpegTools.WriteLanguageTagsAsync", StringComparison.Ordinal), "");
        Check("CF-21: die erkannte Sprache wird im Store notiert",
            seed1015.Contains("registry.ObserveEmbed(newHash, subPos, lang, hi);", StringComparison.Ordinal), "");

        var disp1014 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeEventDispatcher.cs"));
        Check("CF-16: die Buchungskennung traegt die laufende Nummer im Zyklus",
            disp1014.Contains("private string? NaechsteBuchung()", StringComparison.Ordinal)
            && disp1014.Contains("operationId: NaechsteBuchung());", StringComparison.Ordinal)
            && disp1014.Contains("_statusBookingSeq", StringComparison.Ordinal), "");

        var reg1013 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/WorkerRunRegistry.cs"));
        var seed1013 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("CF-18: der Scan meldet seinen Fortschritt in die laufende Zeile",
            reg1013.Contains("public void NoteProgress(string key, string detail)", StringComparison.Ordinal)
            && reg1013.Contains("!string.Equals(row.Outcome, Outcome.Running", StringComparison.Ordinal)
            && seed1013.Contains("scanning {profil.Items} of {gesamt}", StringComparison.Ordinal), "");

        var db1012 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        Check("CF-06: jeder Schreibvorgang haelt das Gate des Kontexts",
            db1012.Contains("lock (Gate)", StringComparison.Ordinal)
            && db1012.Contains("int geschrieben = SaveChangesGated();", StringComparison.Ordinal)
            && db1012.Contains("private int SaveChangesGated()", StringComparison.Ordinal), "");
        Check("CF-06: der Regressionstest haelt das Gate und misst das Warten",
            File.Exists(Path.Combine(root2, "scripts/tests/dbgate/DbGateRun.cs"))
            && ReadText(Path.Combine(root2, "scripts/tests/dbgate/DbGateRun.cs")).Contains("ein Schreibvorgang wartet, solange ein anderer das Gate haelt", StringComparison.Ordinal), "");

        var seeder1011 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("CF-18: der Scan nennt seine Stufen in einer Zeile",
            seeder1011.Contains("scan profile ({Direction}, CF-18)", StringComparison.Ordinal)
            && seeder1011.Contains("private sealed class ScanProfile", StringComparison.Ordinal)
            && seeder1011.Contains("profil.Log(_logger, dirLabel);", StringComparison.Ordinal), "");
        Check("CF-18: die Schleife laeuft ueber die EINMAL gelesene Liste",
            seeder1011.Contains("var itemListe = _libraryManager.GetItemList(query);", StringComparison.Ordinal)
            && seeder1011.Contains("foreach (var item in itemListe)", StringComparison.Ordinal), "");

        var pumpe1010 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("CF-19: die uebrigen Paare der Staffel werden im selben Lauf uebersprungen",
            pumpe1010.Contains("staffelnAusgeschlossen.Add((packImdb, packSeason))", StringComparison.Ordinal)
            && pumpe1010.Contains("staffelnAusgeschlossen.Contains((packImdb, packSeason))", StringComparison.Ordinal)
            && pumpe1010.Contains("LastRefusalIndependentOfLanguage", StringComparison.Ordinal), "");

        Check("CF-18: auch ein Lauf ohne Eintraege schreibt seine Zeile",
            verteiler1008.Contains("NoteSilentDirectionRun(upload, fresh.Count)", StringComparison.Ordinal)
            && verteiler1008.Contains("private void NoteSilentDirectionRun(bool upload, int queued)", StringComparison.Ordinal), "");

        Check("CF-18: eine geschlossene alte Zeile wird vom naechsten Lauf ueberschrieben",
            verteiler1008.Contains("CF-18", StringComparison.Ordinal)
            && verteiler1008.Contains("a newer run owns the row", StringComparison.Ordinal), "");

        Check("CF-18: geschlossen wird nach dem GESPEICHERTEN Zustand, nicht nur nach der eigenen Merkung",
            verteiler1008.Contains("var gespeichert = plugin.WorkerRuns.Get(schluessel);", StringComparison.Ordinal)
            && verteiler1008.Contains("WorkerRunRegistry.Outcome.Running", StringComparison.Ordinal), "");
        Check("CF-18: der Startaufraeumer behauptet keinen Abbruch mehr",
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Plugin.cs"))
                .Contains("no end was recorded", StringComparison.Ordinal), "");

        Check("CF-16: der Erfolg schreibt Zeitpunkt und Kennung an die Marke",
            abgabeQuelle1007.Contains("subdlUploadId: vonSubdl ? result.SourceId : null", StringComparison.Ordinal)
            && abgabeQuelle1007.Contains("subdlUploadedAt: vonSubdl ? angenommen : null", StringComparison.Ordinal), "");
        Check("CF-16: die Seitenwagen-Abgabe schreibt ihre Marke genauso",
            abgabeQuelle1007.Contains("tvSubtitlesUploadedAt: vonTvst ? angenommen : null", StringComparison.Ordinal)
            && abgabeQuelle1007.Contains("osUploadedAt: vonOs ? angenommen : null", StringComparison.Ordinal), "");

        Check("CF-16: das Journal hat eine eigene Tabelle (count_event)", dbDatei.Contains("CREATE TABLE IF NOT EXISTS count_event"), "");
        Check("CF-16: ein Delta wird nur gebucht, wenn es neu ist (INSERT OR IGNORE)", ledgerDatei.Contains("INSERT OR IGNORE INTO count_event"), "");
        var schreiberDatei = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Plugin.cs"));
        Check("CF-16: gebucht wird ohne Umweg ueber eine Summenzeile",
            ledgerDatei.Contains("INSERT OR IGNORE INTO count_event", StringComparison.Ordinal)
            && !schreiberDatei.Contains("UPDATE status_stats SET ", StringComparison.Ordinal), "");
        Check("CF-16: die Anzeige summiert das Journal statt eine Zeile zu lesen",
            schreiberDatei.Contains("StatisticsLedger.Sum(db, \"Uploaded\")"), "");
        Check("CF-16: der alte Stand wird einmalig als Baseline uebernommen",
            ledgerDatei.Contains("EnsureBaseline") && ledgerDatei.Contains("BaselineScope + \"|\"") && ledgerDatei.Contains("RecordAll"), "");
        Check("CF-16: ein Reset leert das Journal", schreiberDatei.Contains("StatisticsLedger.Clear(db)"), "");
        Check("CF-16: Spaltennamen kommen nur aus der festen Liste",
            ledgerDatei.Contains("Array.IndexOf(Columns, column) < 0"), "");
        Check("CF-16: eine Wiederholung schreibt die Summenzeile nicht erneut", schreiberDatei.Contains("statistics replay of operation"), "");
        Check("CF-16: der Zyklus ist die Kennung seiner Buchung", ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeEventDispatcher.cs")).Contains("\"cycle-\" + _cycleStartedUtc"), "");
        Check("CF-16: die Zeile traegt nur noch den Startzeitpunkt", ledgerDatei.Contains("{0}, 'baseline', {1}"), "");

        var statistikSchreiber = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Plugin.cs"));
        // CF-16 (einfache Fassung): die Summenzeile wird nicht mehr fortgeschrieben — es gibt sie als
        // Zaehler nicht mehr. CF-16/CF-16 sind damit erledigt, nicht vergessen: es gibt keinen
        // zweiten Schreibvorgang, der gelingen kann, ohne die Zahl zu aendern.
        Check("CF-16: der Schreiber bucht Ereignisse statt eine Zeile fortzuschreiben",
            statistikSchreiber.Contains("StatisticsLedger.RecordAll(db, vorgang, deltas)", StringComparison.Ordinal)
            && !statistikSchreiber.Contains("UPDATE status_stats SET ", StringComparison.Ordinal));
        Check(": auch subdl reicht das Kennzeichen der Ablage weiter (sonst zaehlt dasselbe Pack je Folge)",
            subdlQuelle.Contains("ServedFromCache = outcome.ServedFromCache", StringComparison.Ordinal));
        Check(": das Kennzeichen der Ablage erreicht den Zaehler (sonst zaehlt ein Cache-Treffer als Download)",
            f958Pipe.Contains("ServedFromCache = answer.ServedFromCache", StringComparison.Ordinal));
        Check(": der Zaehler kennt Behaelterzahl, Mitgliederzahl und erst zuletzt den Koerper",
            f958Pipe.Contains("dl.ContainerSubtitles > 1", StringComparison.Ordinal)
            && f958Pipe.Contains("cand.ContainerFileCount > 0", StringComparison.Ordinal)
            && f958Pipe.Contains("cand.UnpackFiles.Count > 0", StringComparison.Ordinal));

        // LG-06 (Betreiber, 14.12.2026: „Immer reinschauen, immer zaaehlen bitte"): der Koerper wird
        // IMMER geoeffnet und gezaehlt; die Quellenangabe ist nur der Rueckfall, wenn er kein lesbares
        // Archiv ist. Vorher entschied die Quelle, OB gezaehlt wird.
        int koerperZuerst = f958Pipe.IndexOf("Api.ArchiveDiskCache.LooksLikeZip(bytes)", StringComparison.Ordinal);
        int packZweig = f958Pipe.IndexOf("if (behaelterOhneFolge || IstSeasonPack(cand))", StringComparison.Ordinal);
        Check("LG-06: ein gelieferter Behaelter wird geoeffnet, ein Einzelkoerper zaehlt die Quelle",
            koerperZuerst > 0 && packZweig > koerperZuerst
            && f958Pipe.Contains("imKoerper > 0 ? imKoerper : SubtitleCountOf(dl, cand, bytes)", StringComparison.Ordinal)
            && !f958Pipe.Contains("int subs = SubtitleCountOf(dl, cand, bytes);", StringComparison.Ordinal),
            "LooksLikeZip entscheidet, wer die Zahl liefert — vor der Pack-Frage");

        // LG-06 (Betreiber, 14.12.2026: „Die zip file Zählung klappt immer noch nicht"): eine
        // Engine, die den Behaelter oeffnet und EINE Folge liefert, nennt seine Eintraege. Ohne die
        // Zahl sieht der Zaehler nur eine Datei mit einem Untertitel.
        var subf2mEngine = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Subf2m/Subf2mEngine.cs"));
        // LG-06: ein geholter Behaelter ohne passende Folge zaehlt und verschwindet nicht.
        var outSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/DownloadOutcome.cs"));
        var oshashSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/OshashCache.cs"));
        Check("LG-09: der oshash-Aufraeumer nennt seinen Bestand",
            oshashSrc.Contains("oshash prune — {Dead} stale row(s) removed, {Kept} kept, {Roots} root(s) verified", StringComparison.Ordinal)
            && oshashSrc.Contains("oshash prune skipped — no library root to verify against", StringComparison.Ordinal)
            && oshashSrc.Contains("oshash prune skipped — root {Root}", StringComparison.Ordinal),
            "Debug-Zeilen in OshashCache");
        var refreshSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeDatabaseRefreshTask.cs"));
        Check("LG-09: der Refresh gibt dem Aufraeumer einen Logger",
            refreshSrc.Contains("new Registry.OshashCache(db, _logger)", StringComparison.Ordinal),
            "sonst schweigt der Aufraeumer ueber 1.691 Saetze");
        Check("LG-15: ein Abbruch von innen ist kein Nutzer-Stopp",
            f958Pipe.Contains("catch (OperationCanceledException) when (ct.IsCancellationRequested)", StringComparison.Ordinal)
            && f958Pipe.Contains("not a stop, the run token was untouched", StringComparison.Ordinal)
            && f958Pipe.Contains("summary.TimedOut = true;", StringComparison.Ordinal),
            "der Upload unterscheidet Nutzer-Stopp und Timeout");
        var dlSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("LG-15: dieselbe Unterscheidung im Download",
            dlSrc.Contains("catch (OperationCanceledException) when (ct.IsCancellationRequested)", StringComparison.Ordinal)
            && dlSrc.Contains("not a stop, the run token was untouched", StringComparison.Ordinal)
            && dlSrc.Contains("public bool TimedOut { get; set; }", StringComparison.Ordinal),
            "der Download meldet einen Timeout ebenfalls als solchen");
        Check("LG-06: jede Zaehlzeile nennt den Absender",
            f958Pipe.Contains("(source {S}, members {M}, body {B}, from {P})", StringComparison.Ordinal)
            && f958Pipe.Contains("(body {B}, source {S}, from {P})", StringComparison.Ordinal)
            && f958Pipe.Contains("({Route}, from {P})", StringComparison.Ordinal)
            && f958Pipe.Contains(", cand.Provider);", StringComparison.Ordinal),
            "pack, single und Behaelter ohne Folge nennen die Quelle");
        Check("LG-06: ein geholter Behaelter zaehlt auch ohne passende Folge",
            f958Pipe.Contains("if (answer.ContainerOnly)", StringComparison.Ordinal)
            && f958Pipe.Contains("bool behaelterOhneFolge = dl.ContainerOnly && dl.ContainerSubtitles > 1;", StringComparison.Ordinal)
            && f958Pipe.Contains("if (behaelterOhneFolge || IstSeasonPack(cand))", StringComparison.Ordinal)
            && outSrc.Contains("public bool ContainerOnly { get; init; }", StringComparison.Ordinal),
            "OutcomeOf traegt den Behaelter, ZaehleAbruf bucht ihn, der Lauf macht weiter");
        Check("LG-06: die entpackende Engine meldet die Eintraege ihres Behaelters",
            subf2mEngine.Contains("ContainerSubtitles = imZip,", StringComparison.Ordinal)
            && subf2mEngine.Contains("ContainerSubtitles = imZipGecacht,", StringComparison.Ordinal),
            "Netz und Ablage nennen dieselbe Zahl");
        string terms988 = await File.ReadAllTextAsync(Path.Combine(root, "docs", "TERMS.md")).ConfigureAwait(false);
        Check("LG-06: die Begriffe stehen im Glossar — download von der Quelle, upload zur Quelle",
            terms988.Contains("- **download** — a subtitle or a pack that comes from a source to us", StringComparison.Ordinal)
            && terms988.Contains("- **upload** — a subtitle or a pack that goes from us to a source", StringComparison.Ordinal)
            && terms988.Contains("**files/subs**", StringComparison.Ordinal));

        var f1198Pacer = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ExternalApiPacer.cs"));
        var f1198Handler = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/PacingHandler.cs"));
        Check("RS-03: der Anker liegt je Host in einem ConcurrentDictionary",
            f1198Pacer.Contains("ConcurrentDictionary\u003cstring, DateTime\u003e _lastCallEndUtc", StringComparison.Ordinal));
        Check("RS-03: WaitForApiSlotAsync nimmt den Host-Schluessel entgegen",
            f1198Pacer.Contains("public static async Task WaitForApiSlotAsync(string key, CancellationToken ct)", StringComparison.Ordinal));
        Check("RS-03: MarkCallEnd nimmt den Host-Schluessel entgegen",
            f1198Pacer.Contains("public static void MarkCallEnd(string key)", StringComparison.Ordinal));
        Check("RS-03: PacingHandler wartet VOR dem Aufruf",
            f1198Handler.IndexOf("ExternalApiPacer.WaitForApiSlotAsync", StringComparison.Ordinal)
               < f1198Handler.IndexOf("await base.SendAsync", StringComparison.Ordinal));
        Check("RS-03: PacingHandler setzt die Marke NACH der Antwort, auch bei einer Absage",
            f1198Handler.IndexOf("ExternalApiPacer.MarkCallEnd", StringComparison.Ordinal)
               > f1198Handler.IndexOf("await base.SendAsync", StringComparison.Ordinal)
            && f1198Handler.Contains("catch", StringComparison.Ordinal));
        Check("RS-03: PacingHandler kennt kein tmdbSlot-Flag mehr",
            !f1198Handler.Contains("tmdbSlot", StringComparison.Ordinal));
        Check("RS-03: SuspendForSweep, SweepCalls und AfterCallAsync sind entfernt",
            !f1198Pacer.Contains("SuspendForSweep", StringComparison.Ordinal)
            && !f1198Pacer.Contains("SweepCalls", StringComparison.Ordinal)
            && !f1198Pacer.Contains("AfterCallAsync", StringComparison.Ordinal));

        var f1198Pipe = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("RS-03: RateLimitFuerEintragAsync ist aus DownloadPipeline entfernt",
            !f1198Pipe.Contains("RateLimitFuerEintragAsync", StringComparison.Ordinal)
            && !f1198Pipe.Contains("SuspendForSweep", StringComparison.Ordinal));
        Check("RS-03: der Lauf oeffnet keine Aussetzung fuer die Engine-Schleife",
            !f1198Pipe.Contains("taktStartTicks", StringComparison.Ordinal)
            && !f1198Pipe.Contains("taktAussetzung", StringComparison.Ordinal));

        var f1198Reg = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/PluginServiceRegistrator.cs"));
        var f1198Scribe = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeApiClient.cs"));
        var f1198Status = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs"));
        var f1198Index = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/SeasonEpisodeIndex.cs"));
        Check("RS-03: jede PacingHandler-Instanz traegt kein tmdbSlot-Argument",
            f1198Reg.Split("new Api.PacingHandler(").Length - 1 == 2
            && !f1198Reg.Contains("tmdbSlot", StringComparison.Ordinal)
            && !f1198Status.Contains("tmdbSlot", StringComparison.Ordinal)
            && !f1198Index.Contains("tmdbSlot", StringComparison.Ordinal));
        Check("RS-03: Cache sitzt ausserhalb der Takt-Kette in ScribeApiClient.NewHttpClient",
            f1198Scribe.Contains("new ApiSearchCacheHandler(new PacingHandler(new System.Net.Http.HttpClientHandler()))", StringComparison.Ordinal));
        Check("RS-03: Cache sitzt ausserhalb der Takt-Kette in PluginServiceRegistrator",
            f1198Reg.Contains("new Api.ApiSearchCacheHandler(retry)", StringComparison.Ordinal)
            && f1198Reg.Contains("new Api.PacingHandler(", StringComparison.Ordinal));

        // --- RS-05: 429 wird dreimal im API-Takt wiederholt (5x/25x/125x), erst dann ein Strich -------
        var f1201Handler = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/PacingHandler.cs"));
        var f1201Pacer = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ExternalApiPacer.cs"));
        var f1201Reg = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/PluginServiceRegistrator.cs"));
        Check("RS-05: RateLimitRetries ist 3 und im PacingHandler benutzt",
            f1201Handler.Contains("public const int RateLimitRetries = 3;", StringComparison.Ordinal)
            && f1201Handler.Contains("RateLimitRetries + 1", StringComparison.Ordinal));
        Check("RS-05: die Schleife sendet hoechstens 4-mal und wartet je Versuch erneut",
            f1201Handler.Contains("for (int attempt = 1; attempt <= maxAttempts; attempt++)", StringComparison.Ordinal)
            && f1201Handler.IndexOf("for (int attempt = 1; attempt <= maxAttempts; attempt++)", StringComparison.Ordinal)
               < f1201Handler.IndexOf("ExternalApiPacer.WaitForApiSlotAsync", StringComparison.Ordinal)
            && f1201Handler.IndexOf("ExternalApiPacer.WaitForApiSlotAsync", StringComparison.Ordinal)
               < f1201Handler.IndexOf("await base.SendAsync", StringComparison.Ordinal));
        Check("RS-05: eine 429 ohne Inhalt wird verworfen (Dispose) und wiederholt",
            f1201Handler.Contains("response.StatusCode == HttpStatusCode.TooManyRequests", StringComparison.Ordinal)
            && f1201Handler.Contains("response.Dispose()", StringComparison.Ordinal)
            && f1201Handler.Contains("continue;", StringComparison.Ordinal));
        Check("RS-05: Anfragen MIT Inhalt werden nicht wiederholt",
            f1201Handler.Contains("request.Content == null", StringComparison.Ordinal));
        Check("RS-05: die letzte 429 geht an den Aufrufer, verworfen wird nur die wiederholte",
            f1201Handler.IndexOf("if (!canRetry)", StringComparison.Ordinal) > 0
            && f1201Handler.IndexOf("if (!canRetry)", StringComparison.Ordinal)
               < f1201Handler.IndexOf("response.Dispose()", StringComparison.Ordinal));
        Check("RS-05: RetryWaitMs in ExternalApiPacer liefert 5x bzw. 25x bzw. 125x PauseMs",
            f1201Pacer.Contains("public static int RetryWaitMs(int attempt)", StringComparison.Ordinal)
            && f1201Pacer.Contains("FirstRetryPauseFactor * PauseMs", StringComparison.Ordinal)
            && f1201Pacer.Contains("SecondRetryPauseFactor * PauseMs", StringComparison.Ordinal)
            && f1201Pacer.Contains("ThirdRetryPauseFactor * PauseMs", StringComparison.Ordinal));
        Check("RS-05: PacingHandler wartet RetryWaitMs mit Task.Delay ab",
            f1201Handler.Contains("ExternalApiPacer.RetryWaitMs(attempt)", StringComparison.Ordinal)
            && f1201Handler.Contains("await Task.Delay(waitMs, cancellationToken)", StringComparison.Ordinal));
        Check("RS-05: RetryWaitMs ist bei PauseMs 0 ebenfalls 0",
            f1201Pacer.Contains("_ => 0", StringComparison.Ordinal));
        Check("RS-05: jeder Wiederholversuch meldet sich ueber Log",
            f1201Handler.Contains("public Action<string>? Log { get; set; }", StringComparison.Ordinal)
            && f1201Handler.Contains("Log?.Invoke(", StringComparison.Ordinal)
            && f1201Handler.Contains("429 von {host} — Versuch", StringComparison.Ordinal)
            && f1201Handler.Contains("Warte-Staffel", StringComparison.Ordinal));
        Check("RS-05: Log wird in PluginServiceRegistrator an beiden PacingHandler-Instanzen gesetzt",
            f1201Reg.Split(new[] { "pacing.Log =" }, StringSplitOptions.None).Length - 1 == 2
            && f1201Reg.Contains("var pacing = new Api.PacingHandler", StringComparison.Ordinal));
        Check("RS-05: ExternalApiPacer traegt den dritten Faktor 125x PauseMs",
            f1201Pacer.Contains("public const int ThirdRetryPauseFactor = 125", StringComparison.Ordinal));

        // --- RS-05: SubDL daily_limit im 429-Body überspringt die Leiter -----------------------
        var f1210Handler = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/PacingHandler.cs"));
        Check("RS-05: PacingHandler liest 429-Body mit ReadAsByteArrayAsync",
            f1210Handler.Contains("ReadAsByteArrayAsync", StringComparison.Ordinal));
        Check("RS-05: der Body wird als ByteArrayContent mit kopiertem ContentType wiederhergestellt",
            f1210Handler.Contains("new ByteArrayContent(bodyBytes)", StringComparison.Ordinal)
            && f1210Handler.Contains("ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType)", StringComparison.Ordinal));
        Check("RS-05: daily_limit im 429-Body wird sofort an den Aufrufer zurueckgegeben",
            f1210Handler.Contains("Contains(\"daily_limit\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && f1210Handler.Contains("isDailyLimit", StringComparison.Ordinal)
            && f1210Handler.Contains("return response;", StringComparison.Ordinal));
        Check("RS-05: die Ausnahme loggt 'daily_limit, keine Wiederholung (RS-05)'",
            f1210Handler.Contains("429 von {host} — daily_limit, keine Wiederholung (RS-05)", StringComparison.Ordinal));
        Check("RS-05: POST/PUT-Anfragen mit daily_limit werden trotzdem sofort zurueckgegeben",
            f1210Handler.IndexOf("isDailyLimit", StringComparison.Ordinal)
            < f1210Handler.IndexOf("bool hasNoBody = request.Content == null", StringComparison.Ordinal));

        var f954Limiter = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/GlobalRateLimiter.cs"));
        var f954Pipe = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("RS-02: der Transferslot rechnet mit der eingestellten Rate ohne Jitter",
            // Anweisung 10.12.2026: der Rest bis 500/h wird gewartet — nicht ein gestreuter Wert.
            f954Limiter.Contains("public int TransferIntervalMs() => Math.Max(3_600_000 / Math.Max(TransfersPerHour, 1), 1000);", StringComparison.Ordinal)
            && f954Limiter.Contains("int interval = TransferIntervalMs();", StringComparison.Ordinal)
            && !f954Limiter.Contains("int interval = TransferPauseMs();", StringComparison.Ordinal));
        Check("RS-02: gewartet wird nur der Rest seit dem Ende des letzten Transfers, und er wird gemeldet",
            f954Limiter.Contains("public async Task<TimeSpan> WaitForTransferSlotAsync(CancellationToken ct)", StringComparison.Ordinal)
            && f954Limiter.Contains("TimeSpan warten = anchor.AddMilliseconds(interval) - DateTime.UtcNow;", StringComparison.Ordinal)
            && f954Pipe.Contains("the {Waited} ms left were waited (RS-02)", StringComparison.Ordinal));

        var f1198Pacer2 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ExternalApiPacer.cs"));
        var f1198Pipe2 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("RS-03: der Pacer kennt keinen globalen Anker und keine Schleifen-Aussetzung mehr",
            f1198Pacer2.Contains("ConcurrentDictionary\u003cstring, DateTime\u003e _lastCallEndUtc", StringComparison.Ordinal)
            && !f1198Pacer2.Contains("SuspendForSweep", StringComparison.Ordinal)
            && !f1198Pacer2.Contains("AsyncLocal\u003cbool\u003e _suspended", StringComparison.Ordinal));
        Check("RS-03: der Download-Lauf bezahlt keine Pause pro Eintrag",
            !f1198Pipe2.Contains("RateLimitFuerEintragAsync", StringComparison.Ordinal)
            && !f1198Pipe2.Contains("Api.ExternalApiPacer.SuspendForSweep", StringComparison.Ordinal)
            && !f1198Pipe2.Contains("taktStartTicks", StringComparison.Ordinal));
        Check("RS-03: der Pacer merkt das Ende jedes Aufrufs je Host",
            f1198Pacer2.Contains("public static void MarkCallEnd(string key)", StringComparison.Ordinal)
            && f1198Pacer2.Contains("_lastCallEndUtc[key] = DateTime.UtcNow;", StringComparison.Ordinal));

        var f952Daten = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        var f952Diag = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeDiagnosticsController.cs"));
        Check("RS-19: das Sammelschreiben nimmt dasselbe Schloss wie jeder andere Zugriff",
            // Messung 09.12.2026, 23:00:46: der Lauf starb mit "A second operation was started on this
            // context instance", waehrend die Statusseite die Datenbank las. FlushPending lief am Gate vorbei.
            f952Daten.Contains(
                "public void FlushPending()\n    {\n        // RS-19: SaveChanges belongs under the same lock",
                StringComparison.Ordinal)
            && f952Daten.Contains("lock (Gate)\n        {\n            if (_pendingWrites == 0)", StringComparison.Ordinal)
            && f952Daten.Contains("lock (Gate)\n        {\n            _pendingWrites++;", StringComparison.Ordinal));
        Check("RS-19: die Diagnose zaehlt die gefuehrten Zeilen unter demselben Schloss",
            f952Diag.Contains("private static int TrackedRowCount(Data.ScribeSqliteContext db)", StringComparison.Ordinal)
            && (f952Diag.Contains("TrackedRows = TrackedRowCount(db.Context)", StringComparison.Ordinal)
                || f952Diag.Contains("TrackedRows = TrackedRowCount(db)", StringComparison.Ordinal))
            && !f952Diag.Contains("TrackedRows = db.Context.ChangeTracker.Entries().Count()", StringComparison.Ordinal));

        var f950Seeder = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("RS-19: der Sammelzettel ist weg — Faelligkeit und Skip kommen aus den Quellen-Zetteln",
            // Betreiber-Entscheidung 09.12.2026: „Wir brauchen den sammelzettel noch?" — „Ja", er soll weg.
            // Der Zettel führt Zeitpunkt UND Sprachliste; ein Sprachwechsel macht den Eintrag faellig.
            tracker661.Contains("public bool AnySourceDue(", StringComparison.Ordinal)
            && !tracker661.Contains("public static bool Faellig(", StringComparison.Ordinal)
            && tracker661.Contains("private static bool Faellig((DateTime Wann, string Sprachen) zettel, TimeSpan frist, string sprachen)", StringComparison.Ordinal)
            && tracker661.Contains("=> AnySourceDue(itemId, gap, currentLanguages, sourceKeys);", StringComparison.Ordinal)
            && !tracker661.Contains("media.LastSearchUtc.Value >= ", StringComparison.Ordinal)
            && downloadSource.Contains("_searchTracker.MarkFound(item.Id.ToString(), targets);", StringComparison.Ordinal)
            && f950Seeder.Contains("null, eingeschaltet)", StringComparison.Ordinal));

        // --- ST-18: der Datei-Reset kann die Staffel-Urteile der Pack-Phase mitnehmen ---------------
        var reset660 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeReset.cs"));
        Check("ST-18: die Route nimmt 'pack' als eigenen Wert und meldet die Zahl zurueck",
            reset660.Contains("bool staffel = teile.Contains(\"pack\");", StringComparison.Ordinal)
            && reset660.Contains("ReopenSeasonVerdicts(hash)", StringComparison.Ordinal)
            && reset660.Contains("seasonVerdicts = staffelUrteile", StringComparison.Ordinal));
        Check("ST-18: der Staffel-Merker laesst sich je Serie und Staffel raeumen",
            store657.Contains("public static int ClearSeason(string imdbId, int season)", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"))
                .Contains("public int ReopenSeasonVerdicts(string? mediaHash)", StringComparison.Ordinal));

        Check("SR-06: Plan UND Sammler fragen beide Namensraeume",
            uploadSource.Contains("PackSeasonStore.StillImpossibleAny(", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"))
                .Contains("PackSeasonStore.StillImpossibleAny(", StringComparison.Ordinal)
            && store657.Contains("public static bool StillImpossibleAny(", StringComparison.Ordinal));

        // --- UP-50_T3: die Adresse entsteht in einer reinen Funktion ---------------------------------
        var wz1187 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieClient.cs"));
        Check("UP-50: die wyzie-Adresse ist ohne Netz pruefbar und traegt die Sprache an EINER Stelle",
            wz1187.Contains("public static string SearchUrl(", StringComparison.Ordinal)
            && wz1187.Contains("string adresse = SearchUrl(BaseUrl, imdbId, language, sources, excludeMachine, season, episode, hearingImpaired, _key);", StringComparison.Ordinal)
            && wz1187.Split("public static string SearchUrl(").Length == 2,
            "der Aufbau der Adresse steht doppelt oder gar nicht als reine Funktion");

        // --- UP-49_T4: kein Auftrag, keine Zeile fuer einen Titel ohne Arbeit ----------------------
        var seed1191 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("UP-49: ein Titel ohne Arbeit hinterlaesst im Seeder keine Zeile",
            seed1191.Contains("ausstiege.Add(zeile);", StringComparison.Ordinal)
            && seed1191.Contains("if (offen.Count > 0)", StringComparison.Ordinal)
            && seed1191.Contains("List<string>? ausstiege = null)", StringComparison.Ordinal),
            "die Ausstiegsgruende werden weiter sofort geschrieben, auch fuer Titel ohne Arbeit");

        // --- UP-50_T4: eine Anfrage je Seite und Quelle, nicht je Sprache -----------------------
        var dl1185 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("UP-50: die Sprachen einer Seite gehen in EINER Anfrage je Quelle hinaus",
            dl1185.Contains("foreach (bool variante in new[] { false, true })", StringComparison.Ordinal)
            && dl1185.Contains("languages: sprachen,", StringComparison.Ordinal)
            && dl1185.Contains("private static string SpracheVon(string? quelle, IReadOnlyList<string> sprachen)", StringComparison.Ordinal)
            && !dl1185.Contains("foreach ((string lang, bool variante) in frageListe)", StringComparison.Ordinal),
            "die Pipeline fragt weiter je Sprache und Quelle einzeln");

        // --- TM-19_T: ohne Kennung 1 / 7 / 30 Tage warten, dann erst "nie hochgeladen" ------------
        var titelstore = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/TitleFailureStore.cs"));
        Check("TM-19: der Titel ohne Kennung wartet 1, 7 und 30 Tage statt sofort zu schliessen",
            titelstore.Contains("public static readonly TimeSpan[] NoIdLadder", StringComparison.Ordinal)
            && titelstore.Contains("NoIdReasonPrefix = \"no id: \"", StringComparison.Ordinal)
            && titelstore.Contains("public static void CloseWithoutId(string source, string titleId, string state)", StringComparison.Ordinal)
            && titelstore.Contains("public static bool GivenUpWithoutId(string source, string titleId)", StringComparison.Ordinal)
            && titelstore.Contains("NoIdLadder =\n    {\n        TimeSpan.FromHours(12),\n        TimeSpan.FromHours(50),\n        TimeSpan.FromHours(156),", StringComparison.Ordinal)
            && titelstore.Contains("ReopenAt(row.Written, id, row.Closings, IsNoIdReason(row.Reason))", StringComparison.Ordinal),
            "die Leiter 12/50/156 fehlt oder wird nicht gelesen");

        var pipe1192 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("TM-19: beide Adressen pausieren statt zu schliessen und markieren erst nach der Leiter",
            pipe1192.Contains("TitleFailureStore.GivenUpWithoutId(\"moviesubtitles\", msubTitelId)", StringComparison.Ordinal)
            && pipe1192.Contains("TitleFailureStore.GivenUpWithoutId(\"tvsubtitles\", tvstTitelId)", StringComparison.Ordinal)
            && pipe1192.Contains("TitleFailureStore.CloseWithoutId(\n                \"moviesubtitles\"", StringComparison.Ordinal)
            && pipe1192.Contains("TitleFailureStore.CloseWithoutId(\n                \"tvsubtitles\"", StringComparison.Ordinal)
            && !pipe1192.Contains("AcceptedWithoutId(\"film-source-movie-\" + answer.Title.State", StringComparison.Ordinal)
            && !pipe1192.Contains("AcceptedWithoutId(\"second-source-show-created-id-unknown\"", StringComparison.Ordinal),
            "die alte Sofort-Schliessung steht noch im Code");

        // TM-19: die Marke faellt am Ende der 30-Tage-Pause, nicht nach einem vierten Versuch — die
        // Pruefung steht deshalb VOR der Sperrfrage, sonst bekaeme der Titel noch einen Sendeversuch.
        int mstMark = pipe1192.IndexOf("GivenUpWithoutId(\"moviesubtitles\"", StringComparison.Ordinal);
        int mstSperre = pipe1192.IndexOf("bool msubAusStore", StringComparison.Ordinal);
        int tvMark = pipe1192.IndexOf("GivenUpWithoutId(\"tvsubtitles\"", StringComparison.Ordinal);
        // Die erste IsClosed-Frage bei tvst steht im Staffelpfad (SR-05); hier zaehlt die Sperrfrage des
        // Sendezweigs, und die setzt das Kennzeichen tvstAusStore.
        int tvSperre = pipe1192.IndexOf("bool tvstAusStore", StringComparison.Ordinal);
        Check("TM-19: die Marke steht vor der Sperrfrage — kein vierter Sendemarathon",
            mstMark > 0 && mstSperre > 0 && tvMark > 0 && tvSperre > 0 && mstMark < mstSperre && tvMark < tvSperre
            && titelstore.Contains("row.Closings >= NoIdLadder.Length", StringComparison.Ordinal),
            "die Marke kommt erst nach der Sperrfrage oder gar nicht");

        // --- UP-16_T: der Upload-Name geht im Release-Stil raus --------------------------------
        string hashT759 = "0123456789abcdef0123456789abcdef";
        Check("UP-16: der Upload-Name traegt Release, Kennung und Sprache im Release-Stil",
            Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.SendFileName(
                true, "tt8887436", 1, 1, "EN", hashT759, false, "Foundation.S01E01.1080p.WEB-DL.AV1")
                == "Foundation.S01E01.1080p.WEB-DL.AV1.tt8887436.EN.srt"
            && Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.SendFileName(
                false, "tt34477910", 0, 0, "ENG", hashT759, true,
                "Descendants.Wicked.Wonderland.2026.1080p.WEBRip.10bit.x265-Rapta")
                == "Descendants.Wicked.Wonderland.2026.1080p.WEBRip.10bit.x265-Rapta.tt34477910.ENG.SDH.srt",
            "der Name traegt nicht Release + Kennung + Sprache");
        Check("UP-16: Leerzeichen und Klammern werden zu Punkten, ohne Release bleibt der alte Name",
            Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.ReleaseBase("Protector (2026) 1080p AV1 EAC3")
                == "Protector.2026.1080p.AV1.EAC3"
            && Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.SendFileName(false, "tt9", 0, 0, "GR", hashT759, false, "")
                == "tt9." + hashT759 + ".GR.srt",
            Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.ReleaseBase("Protector (2026) 1080p AV1 EAC3"));

        Check("UP-17: die Filmbasis kann aus Titel, Jahr und Release-Marks gebaut werden",
            Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.MovieBase(
                "Fight Club", 1999, "Fight.Club.1999.1080p.BluRay.x264-GRP")
            == "Fight.Club.1999.1080p.BluRay.x264-GRP"
            && Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.MovieBase(null, 0,
                "Descendants.Wicked.Wonderland.2026.1080p.WEBRip.10bit.x265-Rapta")
            == "Descendants.Wicked.Wonderland.2026.1080p.WEBRip.10bit.x265-Rapta",
            "MovieBase baut aus Titel/Jahr/Marks oder faellt auf den Release-Namen zurueck");

        // --- UP-16_T2: Serienname traegt den Serientitel vorn -----------------------------------
        Check("UP-16: der Serienname beginnt mit dem Serientitel, nicht mit dem Dateinamen",
            Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.SeriesBase("Foundation", 1, 1, "S01E01 - The Emperor's Peace")
                == "Foundation.S01E01"
            && Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.SeriesBase(
                "Gilmore Girls", 1, 2, "Gilmore.Girls.S01E02.1080p.WEB-DL.x265-GRP")
                == "Gilmore.Girls.S01E02.1080p.WEB-DL.x265-GRP"
            && Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.SendFileName(
                true, "tt8887436", 1, 1, "eng", hashT759, false, "S01E01 - The Emperor's Peace", "Foundation.S01E01")
                == "Foundation.S01E01.tt8887436.eng.srt",
            Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.SeriesBase("Foundation", 1, 1, "S01E01 - The Emperor's Peace"));

        // --- UP-16_T3: Release-Gruppe schliesst den Namen ab ------------------------------------
        Check("UP-16: die Release-Gruppe haengt am letzten Glied, ein Bindestrich im Titel zaehlt nicht",
            Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.ReleaseGroup(
                "Descendants.Wicked.Wonderland.2026.1080p.WEBRip.10bits.x265-Rapta") == "Rapta"
            && Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.SeriesBase(
                "Gilmore Girls", 1, 2, "Gilmore.Girls.S01E02.1080p.WEB-DL.x265-GRP")
                == "Gilmore.Girls.S01E02.1080p.WEB-DL.x265-GRP"
            && Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.ReleaseGroup("Spider-Man.S01E01") == ""
            && Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.ReleaseGroup("S01E01 - The Emperor's Peace") == "",
            Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.ReleaseGroup(
                "Descendants.Wicked.Wonderland.2026.1080p.WEBRip.10bits.x265-Rapta"));

        // --- UP-17_T: Pack-ZIP kurz, Pack-Mitglied und Einzelfolge tragen Release-Form, IMDb id und Sprache
        string hashT765 = "0123456789abcdef0123456789abcdef";
        Check("UP-17: der Pack-ZIP-Name ist kurz",
            SeasonPack.Name("tt33282920", 1, "eng") == "tt33282920.S01.eng"
            && SeasonPack.Name("tt33282920", 1, "eng", true) == "tt33282920.S01.eng.SDH",
            "Pack-ZIP traegt IMDb id, Staffel, Sprache und SDH, ohne Release-Form");
        Check("UP-17: das Pack-Mitglied traegt die gleiche Form wie die Einzelfolge",
            SeasonPack.MemberFileName(
                "Dexter: Resurrection", "tt33282920", 1, 1, "A Beating Heart",
                "Dexter.Resurrection.S01E01.1080p.WEBRip.x265-KONTRAS", hashT765, "eng")
            == "Dexter.Resurrection.S01E01.1080p.WEBRip.x265-KONTRAS.tt33282920.eng.srt"
            && SeasonPack.MemberFileName(
                "Dexter: Resurrection", "tt33282920", 1, 1, "A Beating Heart",
                "Dexter.Resurrection.S01E01.1080p.WEBRip.x265-KONTRAS", hashT765, "eng", true)
            == "Dexter.Resurrection.S01E01.1080p.WEBRip.x265-KONTRAS.tt33282920.eng.SDH.srt",
            "Pack-Mitglied traegt Episode, Marks, Gruppe, IMDb id, Sprache und SDH");
        Check("UP-17: fehlende Gruppe oder Titel fallen auf die naechste belegte Form zurueck",
            SeasonPack.MemberFileName(
                "Dexter: Resurrection", "tt33282920", 1, 1, null,
                "Dexter.Resurrection.S01E01.1080p.WEBRip.x265", hashT765, "eng")
            == "Dexter.Resurrection.S01E01.1080p.WEBRip.x265.tt33282920.eng.srt"
            && SeasonPack.MemberFileName(
                null, "tt33282920", 1, 1, "A Beating Heart",
                "Dexter.Resurrection.S01E01.1080p.WEBRip.x265-KONTRAS", hashT765, "eng")
            == $"tt33282920.S01E01.{hashT765}.eng.srt",
            "fehlende Gruppe endet am letzten Mark, fehlender Titel neutralisiert");
        Check("UP-17: Laengenschutz entfernt zuerst die Gruppe, dann faellt auf neutral zurueck",
            !SeasonPack.MemberFileName(
                new string('A', 100), "tt33282920", 1, 1, null,
                $"{new string('A', 100)}.S01E01.1080p.WEBRip.x265-LongGroup", hashT765, "eng")
                .Contains("-LongGroup", StringComparison.Ordinal)
            && SeasonPack.Name("tt33282920", 1, "eng").Length < 50,
            "zu langer Mitglieds-Name verliert die Gruppe oder faellt auf die neutrale Form zurueck; Pack-ZIP ist immer kurz");

        // --- UP-50_T5: subsource fragt die Liste, nicht je Sprache --------------------------------
        var sub1189 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Subsource/SubsourceEngine.cs"));
        Check("UP-50: subsource fragt die Sprachliste in EINER Anfrage",
            sub1189.Contains("new List<string?> { string.Join(\",\", sprachen) }", StringComparison.Ordinal)
            && !sub1189.Contains("sprachen.Select(s => (string?)s).ToList()", StringComparison.Ordinal),
            "der Motor legt weiter eine Anfrage je Sprache an");

        // --- UP-50_T + UP-50_T2: die Zeile nennt, was gefragt wurde -----------------------
        var wz1186 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieClient.cs"));
        Check("UP-50: \"no candidates for [...]\" nennt die gefragten Sprachen, nicht die regulaere Liste",
            dl1185.Contains("var gefragtSprachen = new System.Collections.Generic.SortedSet<string>", StringComparison.Ordinal)
            && dl1185.Contains("gefragtSprachen.Add(s + (variante ? \" (HI)\" : string.Empty));", StringComparison.Ordinal)
            && dl1185.Contains("gefragtSprachen.Count == 0 ? \"none\" : string.Join(\", \", gefragtSprachen)", StringComparison.Ordinal),
            "die Zeile zeigt weiter die regulaere Liste und behauptet damit einen Aufruf ohne Zielsprache");

        Check("UP-50: der wyzie-Aufruf steht mit maskiertem Schluessel im Log",
            wz1186.Contains("wyzie search: \" + adresse.Replace(_key, \"***\", StringComparison.Ordinal)", StringComparison.Ordinal),
            "der Aufruf ist im Log nicht nachlesbar");

        // --- UP-49_T3: auch die Absagen werden einmal je Scan geladen ---------------------------------
        var absage1184 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/SourceRefusalStore.cs"));
        var seeder1184 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("UP-49: die Absagen kommen aus dem Scan-Index statt aus einer Praefix-Suche",
            absage1184.Contains("public static int BeginScanRefusals(", StringComparison.Ordinal)
            && absage1184.Contains("public static void EndScanRefusals(", StringComparison.Ordinal)
            && absage1184.Contains("var weit = _scanRows;", StringComparison.Ordinal)
            && seeder1184.Contains("SourceRefusalStore.BeginScanRefusals(", StringComparison.Ordinal)
            && seeder1184.Contains("SourceRefusalStore.EndScanRefusals();", StringComparison.Ordinal),
            "die Absage-Tabelle wird weiter je Spur und Quelle durchsucht");

        // --- UP-49_T2: die Marken werden EINMAL je Scan geladen ---------------------------------
        var speicher1183 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"));
        var seeder1183 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("UP-49: ein Index je Scan statt einer Abfrage je Datei",
            speicher1183.Contains("public static int BeginScanMarks(", StringComparison.Ordinal)
            && speicher1183.Contains("public static void EndScanMarks(", StringComparison.Ordinal)
            && speicher1183.Contains("var weit = _scanMarks;", StringComparison.Ordinal)
            && seeder1183.Contains("Data.SourceStore.BeginScanMarks(", StringComparison.Ordinal)
            && seeder1183.Contains("Data.SourceStore.EndScanMarks();", StringComparison.Ordinal)
            && seeder1183.IndexOf("BeginScanMarks(", StringComparison.Ordinal)
               < seeder1183.IndexOf("foreach (var item in itemListe)", StringComparison.Ordinal),
            "der Index steht nicht um die Datei-Schleife");

        // --- SR-45_T4: entschieden wird ueber Pack und Sprache, nicht ueber eine Spur ---------
        var fuell1182 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("SR-45: das Pack und die Sprache entscheiden, nicht eine einzelne Spur",
            fuell1182.Contains("SR-45", StringComparison.Ordinal)
            && !fuell1182.Contains("reason = \"the text is only known from a download or a rejection\"", StringComparison.Ordinal)
            && !fuell1182.Contains("SubtitleStatus.Downloaded }", StringComparison.Ordinal)
            && fuell1182.Contains("none of the {Count} track(s) of this language qualifies", StringComparison.Ordinal),
            "eine Spur-Absage steht noch im Fueller");

        // --- SR-45_T3 (SR-45/SR-45): Staffel-Urteile tragen keine Regel-Fassung mehr, aber alte Zeilen passen weiter
        var speicher1180 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/PackSeasonStore.cs"));
        var plan1180 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var koord1180 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check("SR-45/SR-45: die Staffel-Urteile tragen keine Regel-Fassung mehr",
            !speicher1180.Contains("SeasonSignatureVersion = \"|plan=4\"", StringComparison.Ordinal)
            && !speicher1180.Contains("public static string SeasonVerdictSignature(", StringComparison.Ordinal)
            && speicher1180.Contains("public static string PlainSignature(string? signature)", StringComparison.Ordinal)
            && !koord1180.Contains("PackSeasonStore.SeasonVerdictSignature(", StringComparison.Ordinal)
            && !plan1180.Contains("PackSeasonStore.SeasonVerdictSignature(", StringComparison.Ordinal),
            "die Fassung haengt noch an den Staffel-Urteilen");

        // --- SR-45_T2 (SR-45/SR-45): alte Fuell-Urteile passen weiter, obwohl der Zuschlag wieder weg ist
        var speicher1179 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/PackSeasonStore.cs"));
        var koord1179 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check("SR-45/SR-45: Fuell-Urteile tragen keine Regel-Fassung mehr, alte Zeilen passen trotzdem",
            !speicher1179.Contains("FillSignatureVersion = \"|fill=5\"", StringComparison.Ordinal)
            && speicher1179.Contains("public static string PlainSignature(string? signature)", StringComparison.Ordinal)
            && speicher1179.Contains("StillImpossible(imdbId, season, langTag + FillTagSuffix, seasonSignature", StringComparison.Ordinal)
            && !koord1179.Contains("PackSeasonStore.FillSignatureVersion", StringComparison.Ordinal)
            && koord1179.Contains("SeasonPack.LangTag(lang, hi) + FillTagSuffix,", StringComparison.Ordinal)
            && koord1179.Contains("signatur!,", StringComparison.Ordinal),
            "der Zuschlag haengt noch an den Fuell-Urteilen");

        // --- SR-46_T3: jede Folge eines Paares meldet ihren eigenen Verbrauch ------------------
        var fuell1178 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("SR-46: die Vorbereitung misst je Folge, nicht nur je Paar",
            fuell1178.Contains("SR-46", StringComparison.Ordinal)
            && fuell1178.Contains("[Sub Scribe-Probe] folge ", StringComparison.Ordinal)
            && fuell1178.Contains("GC.GetTotalAllocatedBytes(false)", StringComparison.Ordinal),
            "die Folgen-Probe fehlt");

        // --- RS-06_T2 (SR-41/RS-06): drei Aussetzer im Fenster legen eine Quelle fuer den Rest des Laufs still ---
        var wacheSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/StrikeGuardEngine.cs"));
        var regSrc1177 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/SourceRegistry.cs"));
        Check("SR-41/RS-06: drei Aussetzer im API-Takt-Fenster sind die Regel",
            wacheSrc.Contains("public const int Strikes = 3;", StringComparison.Ordinal)
            && wacheSrc.Contains("public static TimeSpan Window => ExternalApiPacer.StrikeWindow", StringComparison.Ordinal)
            && wacheSrc.Contains("_faults.Count >= Strikes", StringComparison.Ordinal),
            "die Regel steht nicht im Waechter");
        Check("SR-41: nur ein ausbleibender Abruf zaehlt als Aussetzer",
            wacheSrc.Contains("antwort.Fault is { Kind: SourceFault.Transient }", StringComparison.Ordinal)
            && wacheSrc.Contains("SourceFaultInfo.Transient(", StringComparison.Ordinal),
            "der Waechter zaehlt auch Absagen mit Grund");
        Check("SR-41: jede Quelle des Laufs steht unter dem Waechter",
            System.Text.RegularExpressions.Regex.Matches(regSrc1177, @"new StrikeGuardEngine\(new AuditedSourceEngine\(").Count == 9,
            "nicht alle Quellen sind umschlossen");
        // --- RS-06: Antwort-Timeout 125× API-Takt, Strike-Fenster 1000× API-Takt -----------------
        var dlSrc1207 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        var upSrc1207 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var pacerSrc1207 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ExternalApiPacer.cs"));
        var retrySrc1207 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/TransientRetryHandler.cs"));
        Check("RS-06: Antwort-Timeout und Strike-Fenster leiten sich vom API-Takt ab",
            pacerSrc1207.Contains("public static TimeSpan AnswerTimeout", StringComparison.Ordinal)
            && pacerSrc1207.Contains("public static TimeSpan StrikeWindow", StringComparison.Ordinal)
            && pacerSrc1207.Contains("private static int LadderPaceMs", StringComparison.Ordinal)
            && pacerSrc1207.Contains("TimeSpan.FromMilliseconds(125L * LadderPaceMs)", StringComparison.Ordinal)
            && pacerSrc1207.Contains("TimeSpan.FromMilliseconds(1200L * LadderPaceMs)", StringComparison.Ordinal),
            "Timeout/Fenster nicht aus dem API-Takt abgeleitet");
        Check("RS-06: der Default-Attempt-Timeout ist 125× API-Takt",
            retrySrc1207.Contains("DefaultAttemptTimeout => ExternalApiPacer.AnswerTimeout", StringComparison.Ordinal),
            "TransientRetryHandler.DefaultAttemptTimeout nicht umgestellt");
        Check("RS-06: die Quellen-Clients verwenden ExternalApiPacer.AnswerTimeout",
            System.Text.RegularExpressions.Regex.Matches(dlSrc1207, @"NewHttpClient\(ExternalApiPacer\.AnswerTimeout\)").Count >= 3
            && System.Text.RegularExpressions.Regex.Matches(upSrc1207, @"NewHttpClient\(ExternalApiPacer\.AnswerTimeout\)").Count >= 2
            && !dlSrc1207.Contains("NewHttpClient(TimeSpan.FromSeconds(30))", StringComparison.Ordinal)
            && !upSrc1207.Contains("NewHttpClient(TimeSpan.FromSeconds(30))", StringComparison.Ordinal),
            "fest 30 s-Timeout noch an den Quellen-Clients");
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
        Check("RS-06: bei 0.5 s Takt sind AnswerTimeout 62.5 s und StrikeWindow 600 s; bei 0 s Takt gilt der Standardtakt",
            runtimeTimeoutOk,
            "Laufzeitwerte des API-Takt-Timeouts passen nicht");

        // --- RS-06: keine Antwort im Timeout ist sofort ein Strich; 429 läuft weiter ihre Leiter -----
        // Der Timeout-Fall wird vom Retry-Zweig getrennt: ein Stillhalten kostet einen Aufruf und einen
        // Strich, ein 5xx/Transportfehler wird weiter bis zu 3× wiederholt, ein Aufrufer-Stopp nie.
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
        Check("RS-06: Timeout → ein Aufruf und ein Strich",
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
        Check("RS-06: 5xx/Transportfehler → weiter 3 Aufrufe und ein GaveUp",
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
        Check("RS-06: Aufrufer-Stopp → kein Aufruf, kein Strich",
            cancelInner.Calls == 0 && cancelHandler.GaveUp == 0 && cancelHandler.RetriedRequests == 0,
            $"calls={cancelInner.Calls}, GaveUp={cancelHandler.GaveUp}, Retried={cancelHandler.RetriedRequests}");

        // --- RS-06: geworfener Netzfehler zählt wie zurückgegebener Transient-Fault -------------------
        var jetzt1212 = DateTimeOffset.UtcNow;
        var werferInner = new ThrowingSourceEngine(new HttpRequestException("Connection timed out"));
        var werferWache = new StrikeGuardEngine(werferInner, null, () => jetzt1212);
        var suchBitte1212 = new SourceSearchRequest();
        SourceSearchAnswer antwort1212a = await werferWache.SearchAsync(suchBitte1212, CancellationToken.None).ConfigureAwait(false);
        SourceSearchAnswer antwort1212b = await werferWache.SearchAsync(suchBitte1212, CancellationToken.None).ConfigureAwait(false);
        SourceSearchAnswer antwort1212c = await werferWache.SearchAsync(suchBitte1212, CancellationToken.None).ConfigureAwait(false);
        Check("RS-06: erster geworfener transienter Fehler wird als Transient-Antwort zurückgegeben",
            antwort1212a.Fault is { Kind: SourceFault.Transient },
            $"fault={antwort1212a.Fault?.Kind}");
        Check("RS-06: dritter geworfener transienter Fehler legt die Quelle für den Rest des Laufs still",
            werferWache.SetAside && antwort1212c.Fault is { Kind: SourceFault.Transient },
            $"SetAside={werferWache.SetAside}, fault={antwort1212c.Fault?.Kind}");

        using var cts1212 = new CancellationTokenSource();
        await cts1212.CancelAsync().ConfigureAwait(false);
        var stoppInner = new ThrowingSourceEngine(new OperationCanceledException(cts1212.Token));
        var stoppWache = new StrikeGuardEngine(stoppInner, null, () => jetzt1212);
        bool stoppGeworfen = false;
        try
        {
            await stoppWache.SearchAsync(suchBitte1212, cts1212.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            stoppGeworfen = true;
        }
        Check("RS-06: Aufrufer-Stopp wird weitergeworfen und nicht als Strich gezählt",
            stoppGeworfen && stoppInner.Calls == 1,
            $"thrown={stoppGeworfen}, calls={stoppInner.Calls}");

        var fetchWerfer = new ThrowingSourceEngine(new HttpRequestException("Connection timed out"));
        var fetchWache = new StrikeGuardEngine(fetchWerfer, null, () => jetzt1212);
        SourceFetchAnswer fetchAntwort = await fetchWache.FetchAsync(new SourceFetchRequest("x"), CancellationToken.None).ConfigureAwait(false);
        Check("RS-06: geworfener transienter Fehler im Abruf wird als Transient-Antwort zurückgegeben",
            fetchAntwort.Fault is { Kind: SourceFault.Transient },
            $"fault={fetchAntwort.Fault?.Kind}");

        var nTransientInner = new ThrowingSourceEngine(new InvalidOperationException("boom"));
        var nTransientWache = new StrikeGuardEngine(nTransientInner, null, () => jetzt1212);
        bool nTransientGeworfen = false;
        try
        {
            await nTransientWache.SearchAsync(suchBitte1212, CancellationToken.None).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            nTransientGeworfen = true;
        }
        Check("RS-06: nicht-transiente Exceptions werden nicht als Strich gezählt und weitergegeben",
            nTransientGeworfen && !nTransientWache.SetAside,
            $"thrown={nTransientGeworfen}, SetAside={nTransientWache.SetAside}");

        // --- SR-05_T (SR-05, zurueckgezogen am 26.12.2026, Betreiber: "Punkt 5 ok") ----------------
        // Die billige Vorpruefung der Pack-Phase ist entfallen: der Steckbrief sagt vorher, welche
        // Sprache in welcher Datei steckt, und die Fuellschleife meldet eine Folge, die nicht
        // beitreten kann, mit ihrem Grund. Geprueft wird, dass die zweite Lesestelle nicht
        // zurueckkommt.
        var koord310 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        var vertrag310 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/IPackFiller.cs"));
        var fuell310 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("SR-05_T/SR-05: die Vorpruefung der Pack-Phase ist entfallen",
            !koord310.Contains("_filler.EpisodeCannotJoin(", StringComparison.Ordinal)
            && !vertrag310.Contains("EpisodeCannotJoin", StringComparison.Ordinal)
            && !fuell310.Contains("public bool EpisodeCannotJoin(", StringComparison.Ordinal),
            "die zweite Lesestelle steht noch im Code");

        // --- UP-23: das Pack-Urteil zum Fuellversuch speichern -------------------------------------
        var coord611 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check("UP-23: der Fuellversuch schreibt sein Urteil mit der Signatur der Staffel",
            coord611.Contains("public Func<string, int, string>? SeasonSignature { get; set; }", StringComparison.Ordinal)
            && coord611.Contains("private void Refuse(string imdbId, int season, string lang, bool hi, string reason, bool independentOfLanguage = false)", StringComparison.Ordinal)
            && coord611.Contains("SeasonPack.LangTag(lang, hi) + FillTagSuffix", StringComparison.Ordinal)
            && coord611.Contains("Registry.PackSeasonStore.NoPack, reason);", StringComparison.Ordinal));
        Check("UP-23: ein gespeichertes Urteil verhindert die naechste Extraktion, solange die Signatur gleich bleibt",
            coord611.Contains("Registry.PackSeasonStore.StillImpossibleAny(", StringComparison.Ordinal)
            && coord611.Contains("LastSkipReason = $\"no pack ({altGrund}), the verdict is stored with the files' signature (UP-23)\"", StringComparison.Ordinal)
            && coord611.Contains("LastRefusal = null;", StringComparison.Ordinal));
        Check("UP-23: der Abbruch hinter der Extraktion hinterlaesst ein Urteil",
            coord611.Contains("Refuse(imdbId, season, lang, hi, $\"episode {episode} cannot join\");", StringComparison.Ordinal)
            // UP-49: der dritte Weg — die Sprachfrage der Dateien — schreibt bewusst KEIN Urteil
            // mehr; der Steckbrief verfaellt von selbst, wenn sich eine Datei aendert.
            && coord611.Contains("NO verdict is written here", StringComparison.Ordinal)
            && coord611.Contains("LastRefusal = \"the census does not find this language in every aired episode\";", StringComparison.Ordinal));
        Check("UP-23: die Pipeline reicht die Signatur aus der Planung an den Koordinator",
            up605.Contains("_saisonSignatur[(entry.Key.Item1, entry.Key.Item2)] = saisonSignatur;", StringComparison.Ordinal)
            && up605.Contains("packCoordinator.SeasonSignature =", StringComparison.Ordinal)
            && up605.Contains("packCoordinator.LastRefusal", StringComparison.Ordinal));

        // --- TM-18: nicht zu viel schliessen ----------------------------------------------------------
        var store610 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/TitleFailureStore.cs"));
        Check("TM-18: ein Beleg schliesst den Titel nicht — er wird beim Lesen sogar verworfen",
            store610.Contains("private static readonly string[] EvidenceReasons", StringComparison.Ordinal)
            && store610.Contains("\"created-id-not-readable\",", StringComparison.Ordinal)
            && store610.Contains("\"exists-id-not-readable\",", StringComparison.Ordinal)
            && store610.Contains("if (EvidenceReasons.Any(e => string.Equals(e, row.Reason, StringComparison.OrdinalIgnoreCase)))", StringComparison.Ordinal));
        // SR-14: die Leiter steht in eigener Datei, weil der Behaelter-Versand dieselbe faehrt.
        var leiter610 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/TitleLadder.cs"));
        Check("TM-18: eine Stoerung zaehlt nicht als Fehlschlag und schliesst nichts",
            leiter610.Contains("Func<T, bool>? stoerung,", StringComparison.Ordinal)
            && leiter610.Contains("if (!letzteStoerung)", StringComparison.Ordinal)
            && leiter610.Contains("if (!trockenlauf && !letzteStoerung && !nurAusDerAblage)", StringComparison.Ordinal)
            && leiter610.Contains("attempts without a verdict ({Reason}) — nothing closed, the next run asks again (TM-18)", StringComparison.Ordinal));
        Check("TM-18: 'existiert, Kennung nicht lesbar' gilt als Beleg, nicht als Fehlschlag der Leiter",
            leiter610.Contains("Func<T, bool>? schonBelegt,", StringComparison.Ordinal)
            && leiter610.Contains("if (gelungen(ergebnis) || (schonBelegt?.Invoke(ergebnis) ?? false))", StringComparison.Ordinal)
            // SR-14: beide Adressen melden den Beleg NEUTRAL aus dem Auftrag — Settled heisst
            // "Titel belegt, Kennung fehlt".
            && up605.Contains("a => a.Title.Settled", StringComparison.Ordinal)
            && up605.Contains("if (answer.Title.Settled)", StringComparison.Ordinal)
            // TM-19: der Beleg schliesst nicht mehr, er pausiert den Titel (12, 50, 156 Stunden).
            && up605.Contains("TitleFailureStore.CloseWithoutId(", StringComparison.Ordinal));
        Check("TM-18: ohne Urteil gibt es NoVerdict statt eines geschlossenen Titels",
            up605.Contains("return UploadResult.NoVerdict(\"film-source-title-no-verdict\");", StringComparison.Ordinal)
            && up605.Contains("return UploadResult.NoVerdict(\"second-source-title-no-verdict\");", StringComparison.Ordinal)
            && up605.Contains("a => a.Title.State == Sources.SourceTitleState.Unclear", StringComparison.Ordinal)
            && up605.Contains("if (!answer.Title.Resolved && !answer.Title.Settled)", StringComparison.Ordinal));

        // --- TM-18: drei Urteile — angenommen, abgelehnt, kein Urteil ---------------------------------
        var ur609 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/UploadResult.cs"));
        var api609 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeApiClient.cs"));
        Check("TM-18: das Urteil hat vier Werte, und ein Versuch ohne Antwort ist ein eigener Fall",
            ur609.Contains("public enum UploadVerdict", StringComparison.Ordinal)
            && ur609.Contains("Accepted,", StringComparison.Ordinal)
            && ur609.Contains("AcceptedWithoutId,", StringComparison.Ordinal)
            && ur609.Contains("Refused,", StringComparison.Ordinal)
            && ur609.Contains("NoVerdict,", StringComparison.Ordinal)
            // ST-35: derselbe Ausgang kennt jetzt zwei Spielarten des "ohne Antwort" — 429/Stundendeckel
            // sind voruebergehend (busy), Timeout/Netz nicht. Der Wert bleibt derselbe.
            && ur609.Contains("public static UploadResult NoVerdict(string reason, bool busy = false)", StringComparison.Ordinal)
            && ur609.Contains("Verdict = UploadVerdict.NoVerdict", StringComparison.Ordinal));
        Check("TM-18: Timeout, Ausnahme und Abbruch vor dem Senden sind KEIN Urteil",
            up605.Contains("return UploadResult.NoVerdict(\"timeout\");", StringComparison.Ordinal)
            && up605.Contains("return UploadResult.NoVerdict(ex.Message);", StringComparison.Ordinal)
            && up605.Contains("return UploadResult.NoVerdict(\"run cancelled before the send\");", StringComparison.Ordinal));
        Check("TM-18: 429 und 5xx sind eine Stoerung, 4xx eine Ablehnung",
            // ST-26: der Statusleser ist mit dem Endpunkt aus der Kette gefallen; die Regel steht jetzt
            // an EINER Stelle — der Ausgang der Grenze wird dort gedeutet.
            ur609.Contains("public static UploadResult FromAnswer(Sources.SourceSendAnswer answer)", StringComparison.Ordinal)
            && ur609.Contains("case Sources.SourceOutcome.Busy:", StringComparison.Ordinal)
            && ur609.Contains("return MitTitel(NoVerdict(answer.Reason ?? \"busy\", busy: true), answer);", StringComparison.Ordinal)
            && !up605.Contains("IstStoerung(", StringComparison.Ordinal));
        Check("TM-18: bei SubDL sind Stundendeckel, rate-limited und API-Fehler Stoerungen, kein Nein",
            api609.Contains("return UploadResult.NoVerdict(\"rate-limited\", busy: true);", StringComparison.Ordinal)
            && api609.Contains("return UploadResult.NoVerdict(\"upload-hourly-cap\", busy: true);", StringComparison.Ordinal)
            && api609.Contains("return UploadResult.NoVerdict($\"getNId failed: {Trim(nBody)}\");", StringComparison.Ordinal)
            // ST-35: die Dublette traegt jetzt den Klartext der Quelle mit (zweites Argument).
            && api609.Contains("return UploadResult.Skipped(\"duplicate-content\"", StringComparison.Ordinal));
        Check("TM-18: gemerkt wird nach URTEIL, nicht nach einer Liste von Wortanfaengen",
            refusal605.Contains("public static bool ShouldRemember(string? reason, Api.UploadVerdict verdict)", StringComparison.Ordinal)
            && refusal605.Contains("return verdict == Api.UploadVerdict.Refused;", StringComparison.Ordinal)
            && !refusal605.Contains("Remembered.Any(prefix", StringComparison.Ordinal));
        Check("TM-18: die Kopfzeile trennt abgelehnt von ohne Antwort",
            up605.Contains("public int Refused { get; set; }", StringComparison.Ordinal)
            && up605.Contains("public int NoVerdicts { get; set; }", StringComparison.Ordinal)
            && up605.Contains("{Refused} refused, {NoVerdict} without answer", StringComparison.Ordinal));

        // --- TM-18: Titel-Leiter fuer tvst und mst --------------------------------------------------
        var fail608 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/TitleFailureStore.cs"));
        Check("TM-18: die Pausentabelle ist 2 s, 4 s, 8 s und der ZWEITE Fehlschlag schliesst den Titel (Bediener 29.11.2026)",
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/TitleLadder.cs"))
                .Contains("PausenMs = { 2000, 4000, 8000 };", StringComparison.Ordinal)
            && fail608.Contains("public const int ClosingAttempt = 2;", StringComparison.Ordinal)
            && fail608.Contains("public static void Close(string source, string titleId, string reason)", StringComparison.Ordinal));
        Check("TM-18: die Leiter leert vor jedem Zug den Speicher des Laufs, sonst wiederholt sie nur das Urteil",
            // SR-14: beide Adressen brauchen keinen Lauf-Speicher mehr — ihr Versuch ist der Auftrag,
            // und die Engine haelt nichts je Lauf. Zwei Aufrufstellen, beide mit leerem Zwischenschritt.
            up605.Split("() => { },").Length - 1 == 2
            && !up605.Contains("_tvstShows.BeginRun(),", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/TitleLadder.cs"))
                .Contains("int pause = PausenMs[Math.Min(zug - 2, PausenMs.Length - 1)];", StringComparison.Ordinal));
        Check("TM-18: beide Adressen mit Anlage fahren die Leiter, subdl nicht",
            up605.Contains("Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.IsClosed(\"moviesubtitles\", msubTitelId", StringComparison.Ordinal)
            && up605.Contains("Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.IsClosed(\"tvsubtitles\", tvstTitelId", StringComparison.Ordinal)
            && !up605.Contains("TitleFailureStore.IsClosed(\"subdl\"", StringComparison.Ordinal));
        Check("TM-18: ein im Lauf geschlossener Titel laeuft die Leiter nicht fuer jede Spur erneut",
            up605.Contains("private readonly System.Collections.Generic.HashSet<string> _titelGeschlossen", StringComparison.Ordinal)
            && up605.Contains("_titelGeschlossen.Contains(\"moviesubtitles|\" + msubTitelId)", StringComparison.Ordinal)
            && up605.Contains("_titelGeschlossen.Add(\"moviesubtitles|\" + msubTitelId);", StringComparison.Ordinal)
            && up605.Contains("_titelGeschlossen.Contains(\"tvsubtitles|\" + tvstTitelId)", StringComparison.Ordinal)
            && up605.Contains("_titelGeschlossen.Add(\"tvsubtitles|\" + tvstTitelId);", StringComparison.Ordinal));
        Check("TM-18: ein geschlossener Titel wird gar nicht mehr gefragt — auf beiden Seiten mit Grund",
            up605.Contains("return UploadResult.Skipped(\"film-source-title-closed\");", StringComparison.Ordinal)
            && up605.Contains("return UploadResult.Skipped(\"second-source-title-closed\");", StringComparison.Ordinal));

        // --- TM-18: anlegen, nachsuchen, bei Nichtfund das Paar schliessen --------------------------
        Check("TM-18: beide Belege der Seite pausieren das Paar auf der 12/50/156-Leiter, andere Neins nicht (TM-19)",
            up605.Contains("if (answer.Title.Settled)", StringComparison.Ordinal)
            && up605.Contains("TitleFailureStore.CloseWithoutId(\n                \"moviesubtitles\"", StringComparison.Ordinal)
            && up605.Contains("TitleFailureStore.CloseWithoutId(\n                \"tvsubtitles\"", StringComparison.Ordinal)
            && !up605.Contains("AcceptedWithoutId(\"film-source-movie-\" + answer.Title.State)", StringComparison.Ordinal));

        // --- TM-17: erst fragen, ob die Kennung bespielbar ist, dann senden --------------------------
        var msub606 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/MovieSubtitlesClient.cs"));
        Check("TM-17: die Film-Adresse fragt vor dem Senden, ob add.php?tvid=… das Formular liefert",
            msub606.Contains("public async Task<bool> FilmUsableForUploadAsync(int movieId, CancellationToken cancellationToken = default)", StringComparison.Ordinal)
            && msub606.Contains("{0}/add.php?tvid={1}", StringComparison.Ordinal));
        Check("TM-17: ohne bespielbare Kennung wird nichts gesendet — mit Grund",
            // SR-14: die Vorpruefung gehoert zur Seite und steht deshalb in der Engine; der Ablauf fragt
            // den Client nicht mehr selbst.
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Msub/MsubEngine.cs"))
                .Contains("FilmUsableForUploadAsync(film, ct)", StringComparison.Ordinal)
            && !up605.Contains("_msubClient.FilmUsableForUploadAsync", StringComparison.Ordinal));

        // --- UP-23: das Pack-Urteil liegt im Store, mit Signatur der Mitglieder ----------------------
        var store604 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/PackSeasonStore.cs"));
        var db604 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        var up604 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("UP-23: die Signatur besteht aus gelaufenen Folgen und je Datei Nummer, Groesse, Speicherdatum",
            store604.Contains("public static string SignatureOf(IEnumerable<int> aired, IEnumerable<(int Episode, long Size, DateTime Written)> files)", StringComparison.Ordinal)
            && store604.Contains("return \"aired=\" + gelaufen + \"|files=\" + mitglieder;", StringComparison.Ordinal)
            && store604.Contains("f.Written.ToUniversalTime().Ticks", StringComparison.Ordinal));
        Check("UP-23: ein Urteil gilt nur fuer genau dieselbe Signatur — sonst neuer Versuch",
            store604.Contains("public static bool StillImpossible(string imdbId, int season, string langTag, string currentSignature, out string reason)", StringComparison.Ordinal)
            && store604.Contains("PlainSignature(signature), PlainSignature(currentSignature)", StringComparison.Ordinal));
        Check("UP-23: die Tabelle pack_seasons entsteht beim Start und wird unter demselben Namen gelesen",
            db604.Contains("CREATE TABLE IF NOT EXISTS pack_seasons (", StringComparison.Ordinal)
            && db604.Contains("e.ToTable(\"pack_seasons\");", StringComparison.Ordinal)
            && db604.Contains("public DbSet<PackSeasonEntity> PackSeasonRows", StringComparison.Ordinal));
        Check("UP-23: die Planung rechnet die Signatur aus einem stat je Folgendatei, nicht aus einem Lesevorgang",
            up604.Contains("private string SeasonSignatureOf(IEnumerable<BaseItem> items, IReadOnlyList<int> aired)", StringComparison.Ordinal)
            && up604.Contains("var datei = new System.IO.FileInfo(item.Path);", StringComparison.Ordinal)
            && up604.Contains("dateien.Add((folge, datei.Length, datei.LastWriteTimeUtc));", StringComparison.Ordinal));
        Check("UP-23: Staffel- und Paar-Ebene fragen das gespeicherte Urteil, die Spur-Liste des Stores steckt in der Paar-Signatur",
            // SR-45: die Staffel-Signatur wird wieder nackt verglichen; alte Zeilen mit |plan=N passen trotzdem.
            up604.Contains("PackSeasonStore.StillImpossible(\n                    entry.Key.Item1, entry.Key.Item2, Jellyfin.Plugin.SubScribe.Registry.PackSeasonStore.SeasonTag,", StringComparison.Ordinal)
            && up604.Contains("saisonSignatur, out string altGrund))", StringComparison.Ordinal)
            && !up604.Contains("PackSeasonStore.SeasonVerdictSignature(", StringComparison.Ordinal)
            && up604.Contains("string paarSignatur = saisonSignatur + \"|store=\" + mitSprache.Count.ToString", StringComparison.Ordinal));

        // --- ST-16: die Schreibvorgaenge eines Laufs werden gebuendelt ------------------------------
        var reg602 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        var up602 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var down602 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("ST-16: der Store bietet die Klammer an",
            reg602.Contains("public void BeginBatch() => _db.BeginBatch();", StringComparison.Ordinal)
            && reg602.Contains("public void EndBatch() => _db.EndBatch();", StringComparison.Ordinal));
        Check("ST-16: der Upload-Lauf oeffnet und schliesst sie",
            up602.Contains("Registry.BeginBatch(); // ST-16", StringComparison.Ordinal)
            && up602.Contains("Registry.EndBatch(); // ST-16", StringComparison.Ordinal));
        Check("ST-16: der Download-Lauf oeffnet und schliesst sie ebenfalls",
            down602.Contains("Registry.BeginBatch(); // ST-16", StringComparison.Ordinal)
            && down602.Contains("Registry.EndBatch(); // ST-16", StringComparison.Ordinal));

        // --- TM-18: ein angenommener Versuch ohne Kennung schliesst das Paar ------------------------
        var result603 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/UploadResult.cs"));
        var upload603 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("TM-18: es gibt ein Ergebnis 'angenommen ohne Kennung' — SKIP, aber mit Beleg",
            result603.Contains("public bool SourceAccepted { get; private init; }", StringComparison.Ordinal)
            && result603.Contains("public static UploadResult AcceptedWithoutId(string reason)", StringComparison.Ordinal)
            && result603.Contains("SourceAccepted = true, Reason = reason, Verdict = UploadVerdict.AcceptedWithoutId", StringComparison.Ordinal));
        Check("TM-18: die Film-Adresse wartet ohne Kennung 12, 50, 156 Stunden statt sofort anzunehmen (TM-19)",
            upload603.Contains("if (answer.Title.Settled)", StringComparison.Ordinal)
            && upload603.Contains("TitleFailureStore.CloseWithoutId(\n                \"moviesubtitles\"", StringComparison.Ordinal)
            && upload603.Contains("return UploadResult.NoVerdict(\"film-source-movie-id-not-readable\");", StringComparison.Ordinal));
        Check("TM-18: die Serien-Adresse (tvst) wartet genauso 12, 50, 156 Stunden (TM-19)",
            upload603.Contains("if (answer.Title.Settled)", StringComparison.Ordinal)
            && upload603.Contains("TitleFailureStore.CloseWithoutId(\n                \"tvsubtitles\"", StringComparison.Ordinal)
            && upload603.Contains("return UploadResult.NoVerdict(\"second-source-show-id-not-readable\");", StringComparison.Ordinal));
        Check("TM-18: die Marke wird geschrieben, BEVOR das Urteil faellt, und MarkOf laesst sie durch",
            upload603.Contains("if (result.SourceAccepted && result.Source is { } angenommeneQuelle)", StringComparison.Ordinal)
            && upload603.Contains("MarkAcceptedSource(", StringComparison.Ordinal)
            && upload603.Contains("(!ergebnis.Ok && !ergebnis.SourceAccepted)", StringComparison.Ordinal));
        Check("TM-18: die Statistik behauptet keinen Upload — das Ergebnis bleibt Ok=false",
            upload603.Contains("ACCEPTED {File} [{Lang}] — {Source} took the attempt without naming an id, the pair is settled (TM-18)", StringComparison.Ordinal));

        // --- UP-23: die Folgenzahl liegt im Store ---------------------------------------------------
        var upload601 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var store601 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/AiredSeasonStore.cs"));
        var ctx601 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        var plugin601 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Plugin.cs"));
        Check("UP-23: der Store kann lesen, schreiben, anhaengen und decken",
            store601.Contains("public static class AiredSeasonStore", StringComparison.Ordinal)
            && store601.Contains("public static bool TryGet(string imdbId, int season, out IReadOnlyList<int> numbers)", StringComparison.Ordinal)
            && store601.Contains("public static void Put(string imdbId, int season, IReadOnlyList<int> numbers)", StringComparison.Ordinal)
            && store601.Contains("public static void Attach(ScribeSqliteContext? db)", StringComparison.Ordinal)
            && store601.Contains("public static bool Covers(IReadOnlyList<int> stored, IEnumerable<int> onDisk)", StringComparison.Ordinal));
        Check("UP-23: Tabellenname in Schema und Anlage ist DERSELBE",
            ctx601.Contains("CREATE TABLE IF NOT EXISTS aired_seasons (", StringComparison.Ordinal)
            && ctx601.Contains("e.ToTable(\"aired_seasons\");", StringComparison.Ordinal));
        Check("UP-23: erst der Store, dann IMDb/TMDb, dann einspeichern",
            upload601.Contains("if (AiredSeasonStore.TryGet(entry.Key.Item1, entry.Key.Item2, out var gespeichert)", StringComparison.Ordinal)
            && upload601.Contains("&& AiredSeasonStore.Covers(gespeichert, entry.Value)", StringComparison.Ordinal)
            && upload601.Contains("aired = await SeasonEpisodeIndex.AiredAsync(", StringComparison.Ordinal)
            && upload601.Contains("AiredSeasonStore.Put(entry.Key.Item1, entry.Key.Item2, aired);", StringComparison.Ordinal));
        Check("UP-23: der Store haengt an BEIDEN Stellen, an denen ein Kontext entsteht (QA-09, seit ST-17 ueber den Helfer)",
            plugin601.Contains("AiredSeasonStore.Attach(db);", StringComparison.Ordinal)
            && plugin601.Split("AttachStores(_sharedDbContext.Context, logger, DataFolderPath, Configuration.LogMode);").Length - 1 == 2);
        Check("UP-23: die Planungszeile nennt, wie viele Antworten aus dem Store kamen",
            upload601.Contains("({FromStore} from the store)", StringComparison.Ordinal)
            && upload601.Contains("airedAusStore++", StringComparison.Ordinal));

        // --- LG-07: die Pack-Phase wird von innen vermessen ----------------------------------------
        var uploadSource599 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("LG-07: die Pack-Planung nennt Bibliotheks-Walk, Folgenzahl-Abfragen und Datei-Sprachscan",
            uploadSource599.Contains("LAUF upload — {Count} item(s) collected and ordered after {Ms} ms (LG-07)", StringComparison.Ordinal)
            && uploadSource599.Contains("PACK — library walk {Count} item(s) in {Ms} ms (LG-07)", StringComparison.Ordinal)
            && uploadSource599.Contains("airedMs += paketTakt.ElapsedMilliseconds - airedVorher;", StringComparison.Ordinal)
            && uploadSource599.Contains("dateiMs += paketTakt.ElapsedMilliseconds - dateiVorher;", StringComparison.Ordinal));
        Check("LG-07: die Planung schliesst mit einer Summenzeile ab",
            uploadSource599.Contains("PACK — planning done: {Count} season(s), aired lookups {Calls} call(s) {Aired} ms ({FromStore} from the store), file language scans {Scans} {Datei} ms, total {Gesamt} ms (UP-23)", StringComparison.Ordinal));
        Check("LG-07: die Fuell-Phase (Netz) ist von der Planung getrennt gemessen",
            uploadSource599.Contains("var fuellTakt = System.Diagnostics.Stopwatch.StartNew();", StringComparison.Ordinal)
            && uploadSource599.Contains("PACK — fill phase: {N} attempt(s) in {Ms} ms (LG-07)", StringComparison.Ordinal));
        Check("LG-07: die Pack-Zeilen liegen auf Detail",
            uploadSource599.Contains("LogUtil.Detail(_logger, \"[Sub Scribe] PACK — library walk", StringComparison.Ordinal)
            && uploadSource599.Contains("LogUtil.Detail(\n                _logger,\n                \"[Sub Scribe] PACK — fill phase", StringComparison.Ordinal));

        // --- LG-07: der ganze Lauf wird vermessen (Upload mit Pack-Phase, Download) ---------------
        var uploadSource598 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var downloadSource598 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("LG-07: der Upload-Lauf nennt Item-Liste, Pack-Phase und Lauf-Ende mit Dauer",
            uploadSource598.Contains("var laufTakt = System.Diagnostics.Stopwatch.StartNew();", StringComparison.Ordinal)
            && uploadSource598.Contains("LAUF upload — {Count} item(s) collected and ordered after {Ms} ms (LG-07)", StringComparison.Ordinal)
            && uploadSource598.Contains("LAUF upload — pack phase done after {Ms} ms (LG-07)", StringComparison.Ordinal)
            && uploadSource598.Contains("LAUF upload — done: item loop {Loop} ms, run total {Total} ms, {Items} item(s) (LG-07)", StringComparison.Ordinal));
        Check("LG-07: der Upload-Lauf vermisst auch jedes Item einzeln",
            uploadSource598.Contains("var itemTakt = System.Diagnostics.Stopwatch.StartNew();", StringComparison.Ordinal)
            && uploadSource598.Contains("LAUF upload — item {Index}/{Count}", StringComparison.Ordinal)
            && uploadSource598.Contains("itemTakt.Restart();", StringComparison.Ordinal));
        Check("LG-07: der Download-Lauf hat dieselben Punkte",
            downloadSource598.Contains("var laufTakt = System.Diagnostics.Stopwatch.StartNew();", StringComparison.Ordinal)
            && downloadSource598.Contains("LAUF download — {Count} item(s) collected after {Ms} ms (LG-07)", StringComparison.Ordinal)
            && downloadSource598.Contains("LAUF download — item {Index}/{Count}", StringComparison.Ordinal)
            && downloadSource598.Contains("LAUF download — done after {Ms} ms, {Items} item(s) (LG-07)", StringComparison.Ordinal));
        Check("LG-07: alle Lauf-Zeilen liegen auf Detail, nicht im Normalbetrieb",
            uploadSource598.Contains("LogUtil.Detail(_logger, \"[Sub Scribe] LAUF upload", StringComparison.Ordinal)
            && downloadSource598.Contains("LogUtil.Detail(_logger, \"[Sub Scribe-D] LAUF download", StringComparison.Ordinal)
            && !uploadSource598.Contains("LogUtil.Normal(_logger, \"[Sub Scribe] LAUF", StringComparison.Ordinal)
            && !downloadSource598.Contains("LogUtil.Normal(_logger, \"[Sub Scribe-D] LAUF", StringComparison.Ordinal));

        // --- LG-07: die Spur wird vermessen -------------------------------------------------------
        var uploadSource597 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("LG-07: die Spur traegt eine Stoppuhr ueber den ganzen Weg",
            uploadSource597.Contains("var takt = System.Diagnostics.Stopwatch.StartNew();", StringComparison.Ordinal)
            && uploadSource597.Contains("long qaMs = 0, quellenMs = 0, slotMs = 0, versandMs = 0;", StringComparison.Ordinal));
        Check("LG-07: jede der vier Phasen setzt ihre Marke",
            uploadSource597.Contains("qaMs = takt.ElapsedMilliseconds; // LG-07", StringComparison.Ordinal)
            && uploadSource597.Contains("quellenMs = takt.ElapsedMilliseconds; // LG-07", StringComparison.Ordinal)
            && uploadSource597.Contains("slotMs = takt.ElapsedMilliseconds; // LG-07", StringComparison.Ordinal)
            && uploadSource597.Contains("versandMs = takt.ElapsedMilliseconds; // LG-07", StringComparison.Ordinal));
        Check("LG-07: auch die Schleife zwischen zwei Spuren wird vermessen",
            uploadSource597.Contains("var abstand = System.Diagnostics.Stopwatch.StartNew();", StringComparison.Ordinal)
            && uploadSource597.Contains("long bisKette = abstand.ElapsedMilliseconds;", StringComparison.Ordinal)
            && uploadSource597.Contains("[Sub Scribe] TAKT-SPUR {Lang} — gap since the last track {Abstand} ms, of which the chain {Kette} ms", StringComparison.Ordinal)
            && uploadSource597.Contains("abstand.Restart();", StringComparison.Ordinal));
        Check("LG-07: die Zeile nennt alle vier Phasen und liegt auf Detail",
            uploadSource597.Contains("[Sub Scribe] TAKT {Name} [{Lang}] — qa {Qa} ms, sources {Quellen} ms, slot wait {Slot} ms, send {Versand} ms, total {Gesamt} ms", StringComparison.Ordinal)
            && uploadSource597.Contains("qaMs, quellenMs - qaMs, slotMs - quellenMs, versandMs - slotMs, takt.ElapsedMilliseconds", StringComparison.Ordinal)
            && uploadSource597.Contains("LogUtil.Detail(\n                _logger,\n                \"[Sub Scribe] TAKT", StringComparison.Ordinal));

        // --- UP-03: der Vorlauf (Extraktion der naechsten Datei) ---------------------------------
        var lookaheadSource596 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/ExtractionLookahead.cs"));
        var ffmpegSource596 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/FfmpegTools.cs"));
        var uploadSource596 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("UP-03: der Vorlauf ist eine eigene Klasse mit Anmelden, Nehmen und Abraeumen",
            lookaheadSource596.Contains("public sealed class ExtractionLookahead : IDisposable", StringComparison.Ordinal)
            && lookaheadSource596.Contains("public void Plan(", StringComparison.Ordinal)
            && lookaheadSource596.Contains("public async Task<(Dictionary<int, string?> Texts, int ExitCode, bool FromLookahead)> TakeOrExtractAsync(", StringComparison.Ordinal)
            && lookaheadSource596.Contains("public void Dispose()", StringComparison.Ordinal));
        Check("UP-03: benutzt wird der Vorlauf nur bei DERSELBEN Datei und ALLEN Positionen",
            lookaheadSource596.Contains("_laeufe.TryGetValue(mediaPath, out var lauf)", StringComparison.Ordinal)
            && lookaheadSource596.Contains("positions.All(p => vorbereitetPositionen.Contains(p))", StringComparison.Ordinal));
        Check("UP-03: bis zu DREI Dateien im Voraus, nicht nur eine",
            lookaheadSource596.Contains("private const int MaxKandidaten = 3;", StringComparison.Ordinal)
            && lookaheadSource596.Contains(".Take(MaxKandidaten)", StringComparison.Ordinal));
        Check("UP-03: die Pumpe extrahiert NACHEINANDER — nie zwei ffmpeg gleichzeitig",
            lookaheadSource596.Contains("private async Task PumpeAsync(", StringComparison.Ordinal)
            && lookaheadSource596.Contains("await lauf.ConfigureAwait(false);", StringComparison.Ordinal)
            && lookaheadSource596.Contains("_plan.FirstOrDefault(p => !_laeufe.ContainsKey(p))", StringComparison.Ordinal));
        Check("UP-03: der Lauf meldet bis zu drei Kandidaten an und nimmt das Ergebnis am Extraktionsplatz",
            uploadSource596.Contains("using var vorlauf = new ExtractionLookahead();", StringComparison.Ordinal)
            && uploadSource596.Contains("for (int itemIndex = 0; itemIndex < items.Count; itemIndex++)", StringComparison.Ordinal)
            && uploadSource596.Contains("await vorlauf", StringComparison.Ordinal)
            && uploadSource596.Contains("vorlauf.Plan(kandidaten, _ffmpegPath, _logger, _config, runCt);", StringComparison.Ordinal)
            && uploadSource596.Contains("kandidaten.Count < 3", StringComparison.Ordinal)
            && uploadSource596.Contains("QueueFilter != null && !QueueFilter.Contains(naechste.Id.ToString())", StringComparison.Ordinal));
        Check("UP-03: ein Abbruch beendet ffmpeg wirklich, nicht nur das Warten",
            ffmpegSource596.Contains("catch (OperationCanceledException)", StringComparison.Ordinal)
            && ffmpegSource596.Contains("BeendeHart(proc, logger, mediaPath);", StringComparison.Ordinal)
            && ffmpegSource596.Contains("proc.Kill(entireProcessTree: true);", StringComparison.Ordinal));

        // --- LG-04: die Statistik zaehlt nur die QA-Urteile --------------------------------------
        var deltaSource595 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/StatusCounterDelta.cs"));
        var uploadSource595 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var guiSource595 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        Check("LG-04: der Upload-Lauf fuehrt einen eigenen QA-Zaehler neben allen Ablehnungen",
            uploadSource595.Contains("public int RejectedQaFail { get; set; }", StringComparison.Ordinal)
            && uploadSource595.Contains("public int RejectedCandidates { get; set; }", StringComparison.Ordinal));
        Check("LG-04: nur das Urteil der Qualitaets-Gates setzt qaFail",
            uploadSource595.Contains("out bool qaFail)", StringComparison.Ordinal)
            && uploadSource595.Contains("qaFail = true;", StringComparison.Ordinal)
            && uploadSource595.Contains("if (qaFail)", StringComparison.Ordinal)
            && uploadSource595.Split("qaFail = true;").Length - 1 == 1);
        Check("LG-04: die Statistik liest den QA-Zaehler, nicht alle Ablehnungen",
            deltaSource595.Contains("rejectedUpload: uploadDry ? 0 : upload?.RejectedQaFail ?? 0", StringComparison.Ordinal)
            && !deltaSource595.Contains("upload?.RejectedCandidates", StringComparison.Ordinal));
        Check("LG-04: die Zeile heisst \"Uploads: QA fails not sent\"",
            guiSource595.Contains("['Uploads: QA fails not sent', s.RejectedUpload || 0]", StringComparison.Ordinal)
            && !guiSource595.Contains("Uploads: stopped before sending", StringComparison.Ordinal));

        // --- RS-02: der Takt als Slot vor dem Transfer -------------------------------------------
        var limiterSource594 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/GlobalRateLimiter.cs"));
        var upSource594 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var downSource594 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("RS-02: der Limiter haelt einen Zeitanker und bietet Slot und Marke an",
            limiterSource594.Contains("private static DateTime _lastTransferDoneUtc = DateTime.MinValue;", StringComparison.Ordinal)
            // RS-02: der Slot gibt seit 12.4.2.73 die gewartete Zeit zurueck.
            && limiterSource594.Contains("public async Task<TimeSpan> WaitForTransferSlotAsync(CancellationToken ct)", StringComparison.Ordinal)
            && limiterSource594.Contains("public void MarkTransferDone()", StringComparison.Ordinal));
        Check("RS-02: gewartet wird nur die DIFFERENZ zum Ziel, in der Vergangenheit gar nicht",
            limiterSource594.Contains("TimeSpan warten = anchor.AddMilliseconds(interval) - DateTime.UtcNow;", StringComparison.Ordinal)
            && limiterSource594.Contains("if (warten <= TimeSpan.Zero)", StringComparison.Ordinal)
            && limiterSource594.Contains("await Task.Delay(warten, ct).ConfigureAwait(false);", StringComparison.Ordinal));
        Check("RS-02: der Upload belegt den Slot vor dem Versand und setzt die Marke nur nach einer Annahme",
            upSource594.Contains("await _limiter.WaitForTransferSlotAsync(ct).ConfigureAwait(false);", StringComparison.Ordinal)
            && upSource594.Contains("if (jeQuelle.Any(r => r.Ok))", StringComparison.Ordinal)
            && upSource594.Contains("_limiter.MarkTransferDone();", StringComparison.Ordinal));
        Check("RS-02: der Download belegt den Slot vor dem Abruf und setzt die Marke erst bei Bytes",
            downSource594.Contains("await _limiter.WaitForTransferSlotAsync(ct).ConfigureAwait(false);", StringComparison.Ordinal)
            && downSource594.Contains("if (rawAttempt.Bytes is { Length: >= 100 })", StringComparison.Ordinal)
            && downSource594.Contains("_limiter.MarkTransferDone();", StringComparison.Ordinal));

        // --- UP-39: Abruf und Meldungen, tote Quellen --------------------------------------------
        var downloadSource592 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("UP-39: der Datei-Abruf faellt bei Timeout auf den naechsten Kandidaten zurueck",
            downloadSource592.Contains("did not answer while delivering the file (client timeout); trying the next candidate (UP-39)", StringComparison.Ordinal)
            && downloadSource592.Contains("attempt = await DownloadCandidateAsync(cand, season, episode, ct).ConfigureAwait(false);", StringComparison.Ordinal));
        Check("UP-39: eine ausgefallene Quelle bleibt fuer den Rest des Laufs draussen",
            // CF-23: der Merker fuehrt Schluessel, die Methode fragt einen Schluessel.
            downloadSource592.Contains("private readonly HashSet<string> _quellenTot = new(StringComparer.Ordinal);", StringComparison.Ordinal)
            && downloadSource592.Contains("private void MerkeQuelleTot(string key, bool sofort = false)", StringComparison.Ordinal)
            && downloadSource592.Split("MerkeQuelleTot(").Length - 1 >= 4
            && downloadSource592.Contains("candidate from {Source} skipped: that source stopped answering in this run (UP-39)", StringComparison.Ordinal));
        Check("UP-39: erst wenn keine Quelle mehr uebrig ist, endet der Lauf — offene Meldungen werden zurueckgestellt",
            downloadSource592.Contains("raus — no download source is left; stopping the run early (UP-39/RS-16).", StringComparison.Ordinal)
            && downloadSource592.Contains("no answer from the API (client timeout) — deferred to the next run (UP-39)", StringComparison.Ordinal)
            && downloadSource592.Contains("report flush stopped on a client timeout — the open reports stay due for the next run (UP-39)", StringComparison.Ordinal));


        Check("RS-16: 'lebt noch eine Quelle' fragt nach dem Schalter, nicht nach einem Konto",
            // Gemessen 09.12.2026: Lauf ab 16:33 endete bei 461/1260 mit 'no download source is left',
            // obwohl tvsubtitles weiter antwortete — der alte Test verlangte ReadyForDownload, und das
            // ist nur wahr, wenn ein Konto eingerichtet ist. Diese Quelle braucht keines.
            downloadSource592.Contains(
                "private bool LebtNochEineQuelle(string? ausser = null)\n"
                + "        => _sources.Engines.Any(e =>\n"
                + "            e.Capabilities.DownloadEnabled\n"
                + "            && !_quellenTot.Contains(e.Capabilities.Key)\n"
                + "            && !string.Equals(e.Capabilities.Key, ausser, StringComparison.Ordinal));",
                StringComparison.Ordinal));
        var switchSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/SourceRegistry.cs"));
        var switchRule = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/SourceSwitches.cs"));
        Check("RS-16: ein leerer Abruf-Topf nimmt auch die Hauptsuche raus",
            // Betreiber-Anweisung 09.12.2026: „Es sind aber 3 Quellen draußen" und „Sehr gut. Wir suchen
            // bei subdl was, was wir dann nicht runterladen können". Gemessen: SubDL stand bei 50/50
            // Downloads mit 1.882/2.000 freien Suchen und wurde weiter gefragt.
            downloadSource592.Contains("if (_abrufKontingentGelesen.Add(MainSearchKey))", StringComparison.Ordinal)
            && downloadSource592.Contains("QuotaAsync(MainSearchKey, forDownload: true", StringComparison.Ordinal)
            && downloadSource592.Contains("the search is not asked ", StringComparison.Ordinal)
            && downloadSource592.Contains("either, the run continues with the others (RS-16).", StringComparison.Ordinal));
        Check("RS-16: der Lauf endet erst bei 6/6 — abgeschaltete Quellen zaehlen als raus",
            // Betreiber-Anweisung 09.12.2026: „Erst wenn 6/6 raus oder laufende ist finito" und
            // „Abgeschaltete quellen gelten als raus, egal wie sie heißen".
            downloadSource592.Contains("private (int Raus, int Gesamt) Quellenlage()", StringComparison.Ordinal)
            && downloadSource592.Contains("!e.Capabilities.DownloadEnabled || _quellenTot.Contains(e.Capabilities.Key));", StringComparison.Ordinal)
            && downloadSource592.Contains("{Raus} von {Gesamt} raus", StringComparison.Ordinal)
            && downloadSource592.Contains("if (!LebtNochEineQuelle())", StringComparison.Ordinal));
        Check("RS-16: 'bereit' fragt nach dem, was die Quelle braucht — f2m und mst brauchen kein Konto",
            // Betreiber-Anweisung 09.12.2026: „Auch f2m Und mst brauchen keins". Die Regel stand seit
            // SR-05 in SourceSwitches, die Huelle rechnete aber über IsConfiguredForDownload(provider)
            // und damit gegen ein Konto, das diese Quellen gar nicht führen.
            switchSource.Contains("ReadyForDownload = SourceSwitches.ReadyForDownload(caps.Key, config),", StringComparison.Ordinal)
            && switchSource.Contains("ReadyForUpload = SourceSwitches.ReadyForUpload(caps.Key, config),", StringComparison.Ordinal)
            && !switchSource.Contains("config.IsConfiguredForDownload(", StringComparison.Ordinal)
            && switchRule.Contains("_ => SourceRegistry.Seat(key) is not null,", StringComparison.Ordinal));
        Check("RS-16: der Ausfall einer Quelle prueft die Lebenden ueber EINE Stelle",
            downloadSource592.Contains("if (!LebtNochEineQuelle())", StringComparison.Ordinal)
            && !downloadSource592.Contains("bool lebtNochEine =", StringComparison.Ordinal));
        Check("RS-16: ein aufgebrauchtes Kontingent beendet den Lauf nur, wenn keine Quelle mehr lebt",
            downloadSource592.Contains("Daily limit again and no source is left — run stopped, next scheduled run (RS-16).", StringComparison.Ordinal)
            && downloadSource592.Contains("allowance spent — it stays out, the run continues with the others (RS-16).", StringComparison.Ordinal)
            && downloadSource592.Contains("if (!LebtNochEineQuelle(quelle))", StringComparison.Ordinal));

        // --- UP-39: derselbe Griff im Download --------------------------------------------------
        var downloadSource591 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("UP-39/UP-39: der Filmweg des Downloads ist gegen einen Timeout abgesichert",
            downloadSource591.Contains("the film record did not answer (client timeout)", StringComparison.Ordinal)
            && downloadSource591.Contains("_letzteFrageOhneAntwort = true;", StringComparison.Ordinal));
        Check("UP-39/UP-39: Suchversuch und Hauptsuche fallen bei Timeout auf die naechste Quelle zurueck",
            downloadSource591.Contains("no answer (client timeout) — the run keeps going with the other sources (UP-39)", StringComparison.Ordinal)
            && downloadSource591.Contains("no answer from the main search (client timeout) — asking the other sources (UP-39)", StringComparison.Ordinal)
            && downloadSource591.Split("catch (OperationCanceledException) when (!ct.IsCancellationRequested)").Length - 1 >= 3);
        Check("UP-39: es gibt keinen fruehen Lauf-Abbruch nach drei stillen Items; der Ausstieg bei keiner Quelle bleibt",
            !downloadSource591.Contains("_quellenAusfaelleInFolge", StringComparison.Ordinal)
            && !downloadSource591.Contains("nothing was searched, the items stay due for the next run (UP-39)", StringComparison.Ordinal)
            && downloadSource591.Contains("private bool _stopRunNoSources;", StringComparison.Ordinal)
            && downloadSource591.Contains("if (_stopRunNoSources)", StringComparison.Ordinal)
            && downloadSource591.Contains("no download source is left; stopping the run early (UP-39/RS-16)", StringComparison.Ordinal));

        // --- UP-39: sofort notieren, Timeout je Quelle ------------------------------------------
        var uploadSource590 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("UP-39: die Marke einer Quelle wird unmittelbar nach ihrer Antwort geschrieben",
            uploadSource590.Contains("private void MarkSourceUploadNow(", StringComparison.Ordinal)
            && uploadSource590.Contains("lock (_sofortMarkeLock)", StringComparison.Ordinal)
            && uploadSource590.Contains("MarkSourceUploadNow(quelle, versand.SourceId, mediaHash, subPos, lang,", StringComparison.Ordinal)
            && uploadSource590.Contains("the other source cannot take the record with it any more (UP-39)", StringComparison.Ordinal));
        Check("UP-39: ein Timeout ohne gesetztes ct ist ein Fehlschlag dieser Quelle, kein Lauf-Abbruch",
            uploadSource590.Contains("catch (OperationCanceledException) when (!ct.IsCancellationRequested)", StringComparison.Ordinal)
            // TM-18: ein Timeout ist kein Urteil der Quelle mehr — NoVerdict statt Failed.
            && uploadSource590.Contains("return UploadResult.NoVerdict(\"timeout\");", StringComparison.Ordinal)
            && uploadSource590.Contains("the other source keeps going.", StringComparison.Ordinal)
            && uploadSource590.Contains("// A real abort (user stop, watchdog, restart) — that applies to the whole run.", StringComparison.Ordinal));
        Check("UP-39: es gibt keinen fruehen Lauf-Abbruch nach drei stillen Tracks; der Ausstieg bei keiner Quelle bleibt",
            !uploadSource590.Contains("_quellenAusfaelleInFolge", StringComparison.Ordinal)
            && !uploadSource590.Contains("no upload source answered for", StringComparison.Ordinal)
            && uploadSource590.Contains("bool alleQuellenWeg = false;", StringComparison.Ordinal)
            && uploadSource590.Contains("every active source is out of this run", StringComparison.Ordinal));

        // --- ST-35: ein Timeout nimmt EINE Quelle raus, nicht den Lauf --------------------------
        var audited1170 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/AuditedSourceEngine.cs"));
        var traffic1170 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/SourceTraffic.cs"));
        var ladder1170 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/TitleLadder.cs"));
        var pack1170 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check("ST-35: der Client-Timeout der Quelle wird zur Antwort statt zur Ausnahme",
            audited1170.Contains("catch (OperationCanceledException) when (ct.IsCancellationRequested)", StringComparison.Ordinal)
            && audited1170.Contains("SourceTraffic.MarkOutForRun(key);", StringComparison.Ordinal)
            && audited1170.Contains("return SourceSendAnswer.Failed(\"timeout\");", StringComparison.Ordinal)
            && audited1170.Contains("it stays out for the rest of \"", StringComparison.Ordinal));
        Check("ST-35: der Ausfall-Merker gilt fuer den Lauf und wird am Laufanfang geleert",
            traffic1170.Contains("public static bool MarkOutForRun(string? key)", StringComparison.Ordinal)
            && traffic1170.Contains("public static bool IsOutForRun(string? key)", StringComparison.Ordinal)
            && traffic1170.Contains("OutForRun.Clear();", StringComparison.Ordinal));
        Check("ST-35: die Titel-Leiter beendet sich bei Timeout ohne Urteil und ohne Sperre",
            ladder1170.Contains("if (string.Equals(letzterGrund, \"timeout\", StringComparison.Ordinal))", StringComparison.Ordinal)
            && ladder1170.Contains("no verdict, nothing closed, the source is out for this run (ST-35)", StringComparison.Ordinal)
            && ladder1170.Contains("return (ergebnis, false, false);", StringComparison.Ordinal));
        Check("ST-35: der Lauf endet erst, wenn alle aktiven Quellen draussen sind",
            uploadSource590.Contains("every active source is out of this run", StringComparison.Ordinal)
            && uploadSource590.Contains("aktiveQuellen.Count > 0 && draussen.Count == aktiveQuellen.Count", StringComparison.Ordinal));
        Check("ST-35: eine stumme Kontoliste beim Pack beendet den Lauf nicht",
            pack1170.Contains("catch (OperationCanceledException) when (ct.IsCancellationRequested)", StringComparison.Ordinal)
            && pack1170.Contains("pack id unknown (ST-35)", StringComparison.Ordinal));

        // --- ST-50: die Marken eines Titels kommen aus einer Abfrage -----------------------------
        var store1173 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"));
        var seeder1173 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        var db1173 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        Check("ST-50: die gebuendelte Ladung filtert ueber den Praefix des Medien-Hash",
            store1173.Contains("public static int BeginItemMarks(ScribeDbContext db, string? mediaHash)", StringComparison.Ordinal)
            && store1173.Contains("var praefixe = new List<string> { \"h:\" + mediaHash.ToLowerInvariant() + \"|\" };", StringComparison.Ordinal)
            && store1173.Contains("praefixe.Add(datei.FileId);", StringComparison.Ordinal)
            && store1173.Contains("praefixe.Add(\"e:\" + datei.ImdbId + \"|\");", StringComparison.Ordinal)
            && store1173.Contains("db.Uploads.LoadRange(praefix, ende)", StringComparison.Ordinal));
        Check("ST-50: der Markenleser fragt zuerst das Fenster",
            store1173.Contains("if (lager != null && GehoertZumFenster(subjectId))", StringComparison.Ordinal)
            && store1173.Contains("private static bool GehoertZumFenster(string subjectId)", StringComparison.Ordinal)
            && store1173.Contains("if (lager.TryGetValue(schluessel, out var bekannt))", StringComparison.Ordinal));
        Check("ST-50: gelesen wird als Index-Range, nicht als LIKE",
            store1173.Contains("var upload = db.Uploads.FindByIdDetached(schluessel);", StringComparison.Ordinal)
            && db1173.Contains("public List<TEntity> LoadRange(string anfang, string ende)", StringComparison.Ordinal)
            && store1173.Contains("public static void EndItemMarks()", StringComparison.Ordinal)
            && store1173.Contains("_itemMarks = null;", StringComparison.Ordinal));
        Check("ST-50: der Scan schliesst das Fenster auch im Fehlerfall",
            seeder1173.Contains("Data.SourceStore.BeginItemMarks(Plugin.Instance!.SharedDbContext, hashDerFolge);", StringComparison.Ordinal)
            && seeder1173.Contains("Data.SourceStore.EndItemMarks();", StringComparison.Ordinal)
            && seeder1173.Contains("finally", StringComparison.Ordinal));

        // --- UP-49: der Steckbrief einer Staffel ersetzt die Frage an Jellyfin -----------------
        var census1175 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/SeasonCensusStore.cs"));
        var db1175 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        var ff1175 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/FfmpegTools.cs"));
        var upload1175 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var purge1175 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/SeasonPurge.cs"));
        Check("UP-49: der Steckbrief steht als eigene Ablage im Kontext",
            census1175.Contains("public const string KeyPrefix = \"census|\";", StringComparison.Ordinal)
            && db1175.Contains("EnsureSeasonCensusTable();", StringComparison.Ordinal)
            && db1175.Contains("CREATE TABLE IF NOT EXISTS season_census (", StringComparison.Ordinal)
            && db1175.Contains("public DbSet<SeasonCensusEntity> SeasonCensusRows", StringComparison.Ordinal));
        Check("UP-49: gelesen wird mit Kopfzeilen, nicht mit Extraktion",
            ff1175.Contains("public static async Task<List<(int Position, string? Language, string? Title, bool Forced, string Codec)>?> ReadSubtitleInventoryAsync(", StringComparison.Ordinal)
            && ff1175.Contains("stream=index,codec_name:stream_tags=language,title:stream_disposition=forced", StringComparison.Ordinal)
            && !census1175.Contains("ExtractAllAsync", StringComparison.Ordinal));
        Check("UP-49: die Liste traegt Sprache und HI-Merkmal",
            census1175.Contains("public const string HiMark = \"|1\";", StringComparison.Ordinal)
            && census1175.Contains("public static string Encode(IEnumerable<(string Language, bool Hi)> tracks)", StringComparison.Ordinal)
            && census1175.Contains("public static HashSet<(string Language, bool Hi)> Decode(string? stored)", StringComparison.Ordinal));
        Check("UP-49: die Pack-Entscheidung fragt nur Store und Steckbrief",
            upload1175.Contains("|| CensusCarries(entry.Key.Item1, entry.Key.Item2, aired, language, hi);", StringComparison.Ordinal)
            && upload1175.Contains("private Dictionary<int, HashSet<(string Language, bool Hi)>> SeasonCensus(", StringComparison.Ordinal)
            && upload1175.Contains("season census — {Imdb} S{Season}", StringComparison.Ordinal)
            && !upload1175.Contains("SeasonFileWitness", StringComparison.Ordinal)
            && !upload1175.Contains("FileWitness(", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"))
                .Contains("_filler.SeasonCensusCarries(", StringComparison.Ordinal)
            && !ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"))
                .Contains("_filler.FileCarriesLanguage(", StringComparison.Ordinal));
        Check("UP-49: die Paar-Ebene schreibt kein \"kein Pack\"-Urteil mehr",
            !upload1175.Contains("neither the store nor the files", StringComparison.Ordinal)
            && upload1175.Contains("the store knows {Known} of {Aired} episode(s), the census misses {Missing}", StringComparison.Ordinal));
        Check("UP-49: der Steckbrief verfaellt mit der Datei und beim Reset",
            upload1175.Contains("zeile.FileLength == laenge", StringComparison.Ordinal)
            && upload1175.Contains("zeile.FileWrittenTicks == ticks", StringComparison.Ordinal)
            && purge1175.Contains("db.SeasonCensusRows.RemoveRange(steckbrief);", StringComparison.Ordinal)
            && purge1175.Contains("zahlen[\"census\"] = steckbrief.Count;", StringComparison.Ordinal));

        // --- LG-07: der Scan zaehlt nach, was der Speicher getan hat ----------------------------
        var probe1172 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/StoreProbe.cs"));
        var db1172 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        Check("LG-07: der Zaehler kennt Marken, Tabellen-Vollstaende, Suchen und Projektionen",
            probe1172.Contains("public static void MarkRead(long ms)", StringComparison.Ordinal)
            && probe1172.Contains("public static void RowLoad(long ms, int rows)", StringComparison.Ordinal)
            && probe1172.Contains("public static void FindCall(long ms, int rows)", StringComparison.Ordinal)
            && probe1172.Contains("public static void ProjectCall(long ms, int rows)", StringComparison.Ordinal));
        Check("LG-07: alle vier Stellen fuehren den Zaehler",
            db1172.Contains("StoreProbe.RowLoad(StoreProbe.Stop(uhr), _rowCache.Count);", StringComparison.Ordinal)
            && db1172.Contains("StoreProbe.FindCall(StoreProbe.Stop(uhr), treffer.Count);", StringComparison.Ordinal)
            && db1172.Contains("StoreProbe.ProjectCall(StoreProbe.Stop(uhr), zeilen.Count);", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs")).Contains("StoreProbe.MarkRead(StoreProbe.Stop(uhr));", StringComparison.Ordinal));
        var seeder1172 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("LG-07: die Scan-Zeile trennt Medienhash von der Quellenpruefung",
            seeder1172.Contains("profil.HashMs += itemTakt.ElapsedMilliseconds - vorHash;", StringComparison.Ordinal)
            && seeder1172.Contains("media hash {Hash} ms, source check {Quellen} ms", StringComparison.Ordinal)
            && seeder1172.Contains("Data.StoreProbe.Take()", StringComparison.Ordinal));
        Check("LG-07: die Zeile geht mit [D]-Marker bei Information hinaus",
            seeder1172.Contains("LogUtil.Detail(", StringComparison.Ordinal)
            && seeder1172.Contains("[Sub Scribe-Seed] scan detail ({Direction}, LG-07)", StringComparison.Ordinal));

        // --- ST-50: der zusammengesetzte Schluessel wird als zwei Spalten gesucht ----------------
        var dbContext1171 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        Check("ST-50: der Satz traegt den Paar-Ausdruck neben dem uebersetzbaren",
            dbContext1171.Contains("Expression<Func<TEntity, string, string, bool>>? keySqlPair", StringComparison.Ordinal)
            && dbContext1171.Contains("_keySqlPair = keySqlPair;", StringComparison.Ordinal));
        Check("ST-50: die Suche trennt am LETZTEN Trenner und fragt zwei Spalten",
            dbContext1171.Contains("int trenner = id.LastIndexOf('|');", StringComparison.Ordinal)
            && dbContext1171.Contains("string subject = id[..trenner];", StringComparison.Ordinal)
            && dbContext1171.Contains("string source = id[(trenner + 1)..];", StringComparison.Ordinal)
            && dbContext1171.Contains("private Expression<Func<TEntity, bool>>? WhereById(string id)", StringComparison.Ordinal));
        Check("ST-50: Belege und Referenzen sind mit dem Paar-Ausdruck angemeldet",
            dbContext1171.Contains("Uploads = new ScribeSet<UploadEntity>(_db, e => e.Key, keySql: e => e.SubjectId + \"|\" + e.Source, keySqlPair: (e, subject, source) => e.SubjectId == subject && e.Source == source);", StringComparison.Ordinal)
            && dbContext1171.Contains("References = new ScribeSet<ReferenceEntity>(_db, e => e.Key, keySql: e => e.SubjectId + \"|\" + e.Source, keySqlPair: (e, subject, source) => e.SubjectId == subject && e.Source == source);", StringComparison.Ordinal));
        Check("ST-50: der Leser fragt die Zwei-Spalten-Suche zuerst",
            dbContext1171.Contains("var where = WhereById(id);", StringComparison.Ordinal)
            && dbContext1171.Contains("return _db.Set<TEntity>().AsNoTracking().FirstOrDefault(where);", StringComparison.Ordinal)
            && dbContext1171.Contains("new ZweiFeldBinder(_keySqlPair.Parameters[1], _keySqlPair.Parameters[2], subject, source)", StringComparison.Ordinal));

        // --- UP-39: die Pause haengt an der Spur, nicht an der Datei ----------------------------
        var uploadSource589 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("UP-39: das Pausen-Flag wird je Kandidat gesetzt, nicht je Datei",
            uploadSource589.Contains("bool dieseSpurHochgeladen = false;", StringComparison.Ordinal)
            && uploadSource589.Contains("dieseSpurHochgeladen = true; // UP-39", StringComparison.Ordinal));
        Check("UP-39: das Datei-Flag bleibt fuer die Laufzaehlung erhalten, traegt aber keine Pause mehr",
            uploadSource589.Contains("itemUploadedThisRun = true;", StringComparison.Ordinal)
            && uploadSource589.Contains("summary.FilesUploaded++;", StringComparison.Ordinal)
            && !uploadSource589.Contains("if (itemUploadedThisRun)\n                {\n                    await Task.Delay(", StringComparison.Ordinal));
        Check("UP-39/RS-02: der Takt steht als EIN Slot vor dem Versand, keine Pause mehr danach",
            uploadSource589.Split("await Task.Delay(_limiter.TransferPauseMs(), runCt)").Length - 1 == 0
            && uploadSource589.Split("await _limiter.WaitForTransferSlotAsync(ct)").Length - 1 == 1
            && uploadSource589.Contains("_limiter.MarkTransferDone();", StringComparison.Ordinal));

        // --- UP-39: die SubDL-Id einmal am Laufende ----------------------------------------------
        var uploadSource588 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var registrySource588 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check("UP-39: der Upload merkt die Spur vor, statt die Id sofort zu holen",
            uploadSource588.Contains("private sealed record PendingSubdlId(", StringComparison.Ordinal)
            && uploadSource588.Contains("private readonly List<PendingSubdlId> _offeneSubdlIds = new();", StringComparison.Ordinal)
            && uploadSource588.Contains("_offeneSubdlIds.Add(new PendingSubdlId(", StringComparison.Ordinal)
            && !uploadSource588.Contains("uploadId = await ResolveOwnUploadIdAsync(imdbId, season, episode, lang, releaseName, loosePath, ct)", StringComparison.Ordinal));
        Check("UP-39: EIN Listenabruf am Laufende traegt die Ids nach, jeden Eintrag genau einmal",
            uploadSource588.Contains("await ResolveDeferredUploadIdsAsync(runCt)", StringComparison.Ordinal)
            && uploadSource588.Contains("private async Task ResolveDeferredUploadIdsAsync(CancellationToken ct)", StringComparison.Ordinal)
            // SR-12: die Zeile kommt jetzt aus der Konto-Pflege — der Griff heisst `Handle` (neutral),
            // die Zeit `CreatedAtUtc`. Die Aussage bleibt: jeder Eintrag wird genau einmal vergeben.
            && uploadSource588.Contains("benutzt.Add(treffer.Handle);", StringComparison.Ordinal)
            && uploadSource588.Contains(".OrderBy(e => e.CreatedAtUtc)", StringComparison.Ordinal)
            && uploadSource588.Contains("deferred upload ids: {Hit} of {Open} assigned with one list fetch (UP-39)", StringComparison.Ordinal));
        Check("UP-39: die Id landet ueber den Marken-Schluessel in der Zeile, und Freigegebenes kommt aus der veroeffentlichten Liste",
            // ST-19: nachgetragen wird sie an der MARKEN-Zeile (`SetDeferredUploadId`), nicht mehr an
            // einer Id-Spalte der Spur — der Schluessel ist derselbe wie beim Upload.
            registrySource588.Contains("public int SetDeferredSubdlId(", StringComparison.Ordinal)
            && registrySource588.Contains("SourceStore.SetDeferredUploadId(", StringComparison.Ordinal)
            && uploadSource588.Contains("Registry.SetDeferredSubdlId(", StringComparison.Ordinal)
            && uploadSource588.Contains("new Sources.SourceSubmissionQuery(Published: true, MaxPages: 2)", StringComparison.Ordinal)
            // UP-23: die Meldung nennt seit dem Rueckbau die Luecke im Vermerk, nicht mehr das Loeschen.
            && uploadSource588.Contains("stayed without SubDL id", StringComparison.Ordinal));

        // --- UP-39: Quellen gleichzeitig, mySubtitles nur Seite 1 --------------------------------
        var uploadSource587 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var packCoordSource587 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check("UP-39: die Kette sammelt die zustaendigen Quellen und startet sie gleichzeitig statt nacheinander",
            uploadSource587.Contains("zustaendig.Add(quelle);", StringComparison.Ordinal)
            && uploadSource587.Contains("Task.WhenAll(laeufe)", StringComparison.Ordinal)
            && !uploadSource587.Contains("ergebnisse[quelle] = await SendToSourceAsync(", StringComparison.Ordinal));
        Check("UP-39: die zweite Quelle startet mit 0-5 % Versatz des Transfertakts, kein Gleichstart",
            uploadSource587.Contains("int versatzMs = Math.Max(1, (int)(_limiter.TransferPauseMs() * 0.05));", StringComparison.Ordinal)
            && uploadSource587.Contains("await Task.Delay(Random.Shared.Next(1, versatzMs + 1), ct)", StringComparison.Ordinal)
            && uploadSource587.Contains("if (index > 0)", StringComparison.Ordinal));
        Check("UP-39: mySubtitles wird nur noch von Seite 1 gelesen, und ein Quellenfehler wird zurueckgegeben statt geworfen",
            // SR-12: gelesen wird ueber die Konto-Pflege; „nur Seite 1" heisst jetzt MaxPages: 1 in der Frage.
            uploadSource587.Contains("new Sources.SourceSubmissionQuery(MaxPages: 1)", StringComparison.Ordinal)
            && !uploadSource587.Contains("new Sources.SourceSubmissionQuery(MaxPages: 2)", StringComparison.Ordinal)
            && packCoordSource587.Contains("new Sources.SourceSubmissionQuery(MaxPages: 1)", StringComparison.Ordinal)
            && uploadSource587.Contains("the other source is still tried.", StringComparison.Ordinal)
            // TM-18: die Ausnahme ist keine Antwort — NoVerdict.
            && uploadSource587.Contains("return UploadResult.NoVerdict(ex.Message);", StringComparison.Ordinal));

        // --- UP-37: eine Quelle ohne diese Sprache zaehlt nicht als offen -------------------------
        var uploadSource586 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var registrySource586 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        var entitiesSource586 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/Entities.cs"));
        Check("UP-37: NimmtSprache ist die eine Stelle fuer Sprache x Quelle, und die Quelle ohne Sprache faellt aus der offenen Liste",
            uploadSource586.Contains("public static bool NimmtSprache(Configuration.SubtitleProvider quelle, string? language, bool? isSeries)", StringComparison.Ordinal)
            // CF-23: zwei Haelften, beide Faehigkeiten der Quelle — Medienart (Serves) und Sprachauskunft.
            && uploadSource586.Contains("bool medienart = isSeries is not { } art || seat.Serves(art);", StringComparison.Ordinal)
            && uploadSource586.Contains("Sources.SourceRegistry.Seat(Api.Endpoints.SourceOrder.KeyOf(quelle))", StringComparison.Ordinal)
            && uploadSource586.Contains("return medienart && Sources.SourceLanguages.NimmtSprache(seat.Key, language);", StringComparison.Ordinal)
            && uploadSource586.Contains("bool nurSpracheAusgeschlossen = quellen.Count < alleQuellen.Count", StringComparison.Ordinal)
            && uploadSource586.Contains("alsoTakes: key => Api.Endpoints.Provenance.Provider(key) is { } quelle", StringComparison.Ordinal)
            && uploadSource586.Contains("&& NimmtSprache(quelle, language, isSeries)", StringComparison.Ordinal));
        Check("UP-37: faellt die letzte offene Quelle nur wegen ihrer Sprachliste weg, traegt das Urteil den Grund unsupported-language",
            entitiesSource586.Contains("public const string UnsupportedLanguage = \"unsupported-language\"", StringComparison.Ordinal)
            && uploadSource586.Contains("if (offen.Count == 0 && nurSpracheAusgeschlossen)", StringComparison.Ordinal)
            && uploadSource586.Contains("reason = RejectReason.UnsupportedLanguage;", StringComparison.Ordinal));
        Check("UP-37: PairIsDecided schliesst das Paar auf ein Sprachurteil",
            registrySource586.Contains("x.Reason == RejectReason.UnsupportedLanguage", StringComparison.Ordinal)
            && registrySource586.Contains("return spracheNirgends", StringComparison.Ordinal));

        // --- UP-40: Pack und Einzel schliessen sich nicht mehr aus -------------------------------
        var uploadSource584 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var packCoordSource585 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        Check("UP-40: kein Loeschaufruf mehr im Pack-Pfad, und keine Pack-Id auf den Mitgliedszeilen",
            !packCoordSource585.Contains("DeletePublishedSubtitleAsync(single.Id", StringComparison.Ordinal)
            && !packCoordSource585.Contains("subdlId: packId", StringComparison.Ordinal)
            && packCoordSource585.Contains("stay up as singles beside the pack", StringComparison.Ordinal));
        Check("UP-40: der Einzelpfad ueberspringt keine Pack-Position mehr, und der Pack-Beleg kommt aus der packs-Zeile",
            uploadSource584.Contains("sent as a single beside it (UP-40", StringComparison.Ordinal)
            && uploadSource584.Contains("private bool CoveredByPack(string? imdbId, int season, string language, bool hearingImpaired, int episode)", StringComparison.Ordinal)
            && uploadSource584.Contains("return pack.Episodes", StringComparison.Ordinal)
            && !uploadSource584.Contains("return UploadResult.Skipped(\"pack-carries-it\")", StringComparison.Ordinal));
        var configPage585 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        // ST-29: das Kaestchen "Upload season packs" ist entfallen — die Pruefung haelt fest, dass es
        // nicht zurueckkommt (der Schalter "Packs" der Quellenkarte deckt beide Richtungen ab).
        Check("ST-29: die Upload-Seite fuehrt kein Kaestchen 'Upload season packs' mehr",
            !configPage585.Contains("id=\"UploadSeasonPacks\"", StringComparison.Ordinal)
            && !configPage585.Contains("<span>Upload season packs</span>", StringComparison.Ordinal));

        // --- UP-40: eine Ablehnung gilt je Quelle -----------------------------------------------
        Check("UP-40: ein Selbst-Echo sperrt die Spur nur, solange keine Quelle das Paar mehr verlangt",
            uploadSource584.Contains("private bool SpurIstGesperrt(", StringComparison.Ordinal)
            && uploadSource584.Contains("bool fuerPack = false)", StringComparison.Ordinal)
            && uploadSource584.Contains("if (reason == RejectReason.SelfEcho", StringComparison.Ordinal)
            && uploadSource584.Contains("&& AnyUploadSourceStillWants(mediaHash, language, hearingImpaired, isSeries, position))", StringComparison.Ordinal)
            && uploadSource584.Contains("return true;", StringComparison.Ordinal));
        Check("UP-40: der Pack-Fueller fragt je Quelle, der Kopf traegt keine Paar-Frage mehr",
            uploadSource584.Contains(".Where(position => SpurIstGesperrt(fillMediaHash, position, lang, hearingImpaired, isSeries: true, fuerPack: true))", StringComparison.Ordinal)
            && !uploadSource584.Contains("bool nochEinPaarOffen", StringComparison.Ordinal)
            && !uploadSource584.Contains("RecordedPairsByHash(mediaHash)", StringComparison.Ordinal));

        // --- ST-02: Urteile ohne Beleg werden verworfen ---------------------------------------
        var registrySource580 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        var refreshSource = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeDatabaseRefreshTask.cs"));
        Check("ST-02: nur Urteile ohne Marke und ohne bekannte Herkunft werden verworfen — eingebettet und Sidecar",
            registrySource580.Contains("public int ClearVerdictsWithoutEvidence()", StringComparison.Ordinal)
            // ST-19: „Marke" heißt jetzt „irgendeine Quelle hat das Paar in der Gridfilm geschlossen".
            && registrySource580.Contains("bool marke = AnySourceClosed(mediaHash, language, hearingImpaired ?? false);", StringComparison.Ordinal)
            && registrySource580.Contains("return !marke && herkunft.Origin is null;", StringComparison.Ordinal)
            // ST-21: eine Spur hat keinen Einzelschluessel mehr (er ist (FileId, TrackId)) — das
            // Urteil faellt ueber das Objekt, nicht ueber eine Id.
            // ST-52: die Pruefung liest eine Auskunft; geloescht wird die einzeln geholte Zeile.
            && registrySource580.Contains("_db.Tracks.Remove(spur);", StringComparison.Ordinal)
            && registrySource580.Contains("_db.Sidecars.Remove(wagen);", StringComparison.Ordinal));
        Check("ST-02: der Database Refresh setzt zurueck und meldet die Zahl",
            refreshSource.Contains("removedUnbackedVerdicts = registry.ClearVerdictsWithoutEvidence();", StringComparison.Ordinal)
            && refreshSource.Contains("{Unbacked} verdict(s) without evidence (ST-02)", StringComparison.Ordinal)
            && refreshSource.Contains("removedUnbackedVerdicts,", StringComparison.Ordinal)
            // : die Zahl muss auch in der Summe der Worker-Zeile landen, sonst stehen zwei
            // Zahlen fuer einen Lauf nebeneinander (19.11.2026: 532 in der Zeile, 968 im Log).
            && refreshSource.Contains("+ removedUnbackedVerdicts;", StringComparison.Ordinal));

        // --- UP-40: "duplicate" gilt je Quelle -----------------------------------------------
        Check("UP-40: ohne Quellenbeleg faellt der Kandidat nicht weg — die Kette bekommt ihn",
            uploadSource.Contains("// UP-40 (operator order 17.11.2026", StringComparison.Ordinal)
            && uploadSource.Contains("if (darfNoch.Count > 0)", StringComparison.Ordinal)
            && uploadSource.Contains("return (ContentSettle.DueForAnotherSource, string.Join(\", \", darfNoch.Select(Api.Endpoints.Provenance.Name)));", StringComparison.Ordinal)
            && uploadSource.Contains("Registry.GetOrigin(contentHash).Origin;", StringComparison.Ordinal));
        Check("UP-40: ein Inhalts-Urteil schliesst das Paar nur, wenn der Text nirgends mehr hoch darf",
            registrySource580.Contains("bool DarfNirgendsHoch(string? contentHash) =>", StringComparison.Ordinal)
            && registrySource580.Contains("&& DarfNirgendsHoch(x.ContentHash))", StringComparison.Ordinal)
            && registrySource580.Contains("GetOrigin(contentHash).Origin is not null;", StringComparison.Ordinal));

        // --- UP-40: die Paar-Frage prueft den Beleg, nicht die Umstaende ----------------------
        var paarStart = uploadSource.IndexOf("private bool AnyUploadSourceStillWants(", StringComparison.Ordinal);
        var paarEnde = uploadSource.IndexOf("private bool IrgendeineQuelleHat(", StringComparison.Ordinal);
        var paarFrage = paarStart >= 0 && paarEnde > paarStart ? uploadSource[paarStart..paarEnde] : string.Empty;
        Check("UP-40: die Paar-Frage fragt keinen Zustand des Laufs — weder Queue noch Sprachset der Seite",
            paarFrage.Length > 0
            && !paarFrage.Contains("QueuedForSource(", StringComparison.Ordinal)
            && !paarFrage.Contains("SiteLanguage(", StringComparison.Ordinal)
            // ST-19: die Paar-Frage reicht eine (optionale) Position durch und liest die Marke ueber
            // EINE Stelle — mit Position die Position, ohne die des Paares.
            && paarFrage.Contains("alreadyThere: key => Api.Endpoints.Provenance.Provider(key) is { } quelle", StringComparison.Ordinal)
            && paarFrage.Contains("&& Marke(quelle, mediaHash, language, hearingImpaired, subPos)", StringComparison.Ordinal));
        Check("UP-40: ein Selbst-Echo-Urteil braucht einen Beleg — sonst bleibt die Spur ohne Urteil offen",
            uploadSource.Contains("private bool IrgendeineQuelleHat(", StringComparison.Ordinal)
            && uploadSource.Contains("if (IrgendeineQuelleHat(mediaHash, lang, streamHi, isSeries, subPos))", StringComparison.Ordinal)
            && uploadSource.Contains("no source asks for this pair right now, no verdict written (UP-40)", StringComparison.Ordinal)
            && uploadSource.Contains("if (IrgendeineQuelleHat(mediaHash, cand.Lang, cand.HearingImpaired, isSeries,", StringComparison.Ordinal));

        // --- UP-40: die Frage selbst laesst den Platzhalter offen -----------------------------
        Check("UP-40: die Frage antwortet fuer einen Platzhalter mit offen, nicht mit keiner",
            uploadSource.Contains("if (IstSprachPlatzhalter(language))", StringComparison.Ordinal)
            && uploadSource.Contains("private static bool IstSprachPlatzhalter(string? language)", StringComparison.Ordinal));
        Check("UP-40: Platzhalter sind und, UN, undefined und die leere Kennung",
            uploadSource.Contains("language.Equals(\"UN\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && uploadSource.Contains("language.Equals(\"und\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && uploadSource.Contains("language.Equals(\"undefined\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal));
        var erkannt905 = uploadSource.IndexOf("detected language {Lang}", StringComparison.Ordinal);
        var frage905 = uploadSource.IndexOf("// UP-40: the pair question now comes up", StringComparison.Ordinal);
        Check("UP-40: nach der Erkennung stellt der Code die Paar-Frage mit der gefundenen Sprache",
            erkannt905 >= 0 && frage905 > erkannt905);
        Check("UP-40: der zweite Aufruf fragt ungefiltert und schreibt dieselben zwei Zweige wie der erste",
            uploadSource.Split("if (!AnyUploadSourceStillWants(mediaHash, lang, streamHi, isSeries, subPos))").Length >= 2
            && uploadSource.Contains("if (IrgendeineQuelleHat(mediaHash, lang, streamHi, isSeries, subPos))", StringComparison.Ordinal));

        // --- SR-23: ein nacktes daily_limit ist eine Quota, kein Netzfehler --------------------
        var api906 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeApiClient.cs"));
        var engine906 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlEngine.cs"));
        Check("SR-23: der Client kennt den Rumpfnamen daily_limit und merkt ihn sich",
            api906.Contains("string.Equals(errName, \"daily_limit\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && api906.Contains("public bool BodyDailyLimit { get; private set; }", StringComparison.Ordinal));
        Check("SR-23: das Merkmal steht VOR dem Rand-429 und wird je Aufruf zurueckgesetzt",
            api906.IndexOf("if (bodyDailyLimit)", StringComparison.Ordinal) > 0
            && api906.IndexOf("if (bodyDailyLimit)", StringComparison.Ordinal)
                < api906.IndexOf("Edge429NoHeaders = true;", StringComparison.Ordinal)
            && api906.Contains("BodyDailyLimit = false;", StringComparison.Ordinal));
        Check("SR-23: die Suche fragt bei daily_limit einmal das Konto und meldet RateLimited, nicht Transient",
            engine906.Contains("if (_client.BodyDailyLimit)", StringComparison.Ordinal)
            && engine906.Contains("await _client.ReadQuotaAsync(forDownload: true, ct)", StringComparison.Ordinal)
            && engine906.Contains("SourceFaultInfo.RateLimited(sekunden, topf)", StringComparison.Ordinal)
            && engine906.IndexOf("SourceFaultInfo.RateLimited(sekunden, topf)", StringComparison.Ordinal)
                < engine906.IndexOf("SourceFaultInfo.Transient(\"the search answered nothing usable\")", StringComparison.Ordinal));
        Check("SR-23: der Grund nennt den Topf, die Frist kommt aus dem Reset der Quelle",
            engine906.Contains("download limit spent ({zahlen.DownloadsUsed}/{zahlen.DownloadsLimit})", StringComparison.Ordinal)
            && engine906.Contains("search allowance spent ({zahlen.SearchUsed}/{zahlen.SearchLimit})", StringComparison.Ordinal)
            && engine906.Contains("SourceNeutral.SecondsUntil(zahlen.ResetAtUtc, _context.Clock)", StringComparison.Ordinal));

        // --- SR-15: die Sprache eines SubDL-Kandidaten kommt als ISO an ------------------------
        var api907 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlEngine.cs"));
        var os907 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Os/OsEngine.cs"));
        Check("SR-15: SubDL gibt die Kandidaten-Sprache in ISO weiter, wie jede andere Quelle",
            api907.Contains("SourceNeutral.CandidateLanguage(c.Language)", StringComparison.Ordinal)
            && os907.Contains("SourceNeutral.CandidateLanguage(", StringComparison.Ordinal));
        Check("SR-15: der kurze API-Code wird nicht mehr ungefiltert als Sprache gefuehrt",
            !api907.Contains("(c.Language ?? string.Empty).Trim().ToUpperInvariant()", StringComparison.Ordinal));
        Check("SR-15: die Suche fragt weiter in der Schreibweise der Quelle",
            api907.Contains("SourceNeutral.MapLanguages(request.Languages, LanguageMapper.MapToSubdl)", StringComparison.Ordinal));
        Check("SR-15: der Lauf vergleicht Kandidaten gegen die gefragte ISO-Sprache",
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"))
                .Contains("candidates.Where(c => c.Language == lang)", StringComparison.Ordinal));

        // --- SR-15: die Bruecke der Quelle wird kanonisiert, und mst ruft sie ueberhaupt ----------
        var contract908 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/SourceContract.cs"));
        var msub908 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Msub/MsubEngine.cs"));
        var mapper908 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Language/LanguageMapper.cs"));
        var api908 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlEngine.cs"));
        Check("SR-15: was die Sprachbruecke liefert, geht durch denselben Kanon wie ein roher Code",
            contract908.Contains("Language.LanguageMapper.Canonical(gemappt) ?? gemappt", StringComparison.Ordinal));
        Check("SR-15: moviesubtitles reicht seine eigene Bruecke an die Grenze weiter",
            msub908.Contains("SourceNeutral.CandidateLanguage(h.Language, MsubLanguages.FromSite)", StringComparison.Ordinal));
        Check("SR-15: das Kennzeichen der Seiten fuer Brasilianisch landet als POR, nicht als POB",
            mapper908.Contains("string.Equals(trimmed, \"pob\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && mapper908.Contains("return \"POR\";", StringComparison.Ordinal));
        Check("SR-23: ein daily_limit bei leerem SUCHtopf ist eine Quittung, kein Netzfehler",
            api908.Contains("zahlen.SearchExhausted || zahlen.DownloadsExhausted", StringComparison.Ordinal)
            && !api908.Contains("if (gelesen == Api.QuotaRead.Spent && zahlen != null)", StringComparison.Ordinal));

        // --- SR-23: ein Behälter zaehlt als gespeichert und loest den Refresh aus -----------------
        var pipe909 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check("SR-23: die Schlusszeile nennt die Behälter neben den Einzeldateien",
            // LG-05: die Pack-Zeile nennt ihre Dateien UND deren Untertitel (files/subs).
            pipe909.Contains("{Packs} season pack file(s) ({PackSubs} subtitle(s) in them, files/subs) | {Fitted} fitted ({FitSub} against the embedded subtitle, {FitAudio} to audio)", StringComparison.Ordinal)
            && pipe909.Contains("summary.SeasonPacksDownloaded,", StringComparison.Ordinal));
        Check("SR-23: der Bibliotheks-Refresh zaehlt gespeicherte Behälter mit",
            pipe909.Contains("summary.Downloaded + summary.SeasonPacksDownloaded <= 0", StringComparison.Ordinal));

        // --- DL-19: Fit an der ersten gesprochenen Spur, Tonhuellkurve drei Tage abgelegt ------
        var choice912 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Qa/AudioTrackChoice.cs"));
        Check("DL-19: die erste gesprochene Spur wird gewaehlt, Tonbeschreibungen uebersprungen",
            choice912.Contains("public static Choice ChooseSpoken(", StringComparison.Ordinal)
            && choice912.Contains("IsSoundDescription(audio[i].Title)", StringComparison.Ordinal)
            && choice912.Contains("SoundDescriptionMarks", StringComparison.Ordinal));
        Check("DL-19: ein Quellenname mit Tonbeschreibung wird erkannt",
            choice912.Contains("public static bool IsSoundDescriptionRelease(", StringComparison.Ordinal)
            && choice912.Contains("wort.Equals(\"ad\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal));
        Check("DL-19: der Abruf waehlt diese Spur und filtert beide Kandidatenlisten",
            pipe909.Contains("_config.QaDownloadFitFirstTrack\n                    ? Qa.AudioTrackChoice.ChooseSpoken(", StringComparison.Ordinal)
            && pipe909.Contains("Qa.AudioTrackChoice.IsSoundDescriptionRelease(c.ReleaseName)", StringComparison.Ordinal));
        var gate912 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Qa/DriftGate.cs"));
        Check("DL-19: die Huellkurve wird vor dem Dekodieren gesucht und danach abgelegt",
            gate912.Contains("AudioFitCache.TryRead(mediaPath, audioMap, out double[] zwischengespeichert)", StringComparison.Ordinal)
            && gate912.Contains("AudioFitCache.Store(mediaPath, audioMap, fertig)", StringComparison.Ordinal));
        var cache912 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Qa/AudioFitCache.cs"));
        Check("DL-19: drei Tage und 128 MB sind die Vorgabe, und der Schluessel nennt den Inhalt",
            cache912.Contains("QaDownloadAudioFitCacheDays ?? 3", StringComparison.Ordinal)
            && cache912.Contains("QaDownloadAudioFitCacheMb ?? 128", StringComparison.Ordinal)
            && cache912.Contains("info.LastWriteTimeUtc.Ticks", StringComparison.Ordinal));
        Check("DL-19: die Huellkurven liegen in einer EIGENEN Datenbank, nicht im Zustandsbestand",
            cache912.Contains("Path.Combine(data, \"audio-fit.sqlite\")", StringComparison.Ordinal)
            && cache912.Contains("create table if not exists audio_fit", StringComparison.Ordinal)
            && cache912.Contains("delete from audio_fit where written_utc < $grenze", StringComparison.Ordinal)
            && !cache912.Contains("Path.Combine(data, \"sub-scribe.sqlite\")", StringComparison.Ordinal));

        // --- DL-19: erst der eingebettete Untertitel als Referenz, dann der Ton ----------------
        var ref913 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Qa/EmbeddedSubtitleReference.cs"));
        var sync913 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Qa/SubtitleSync.cs"));
        Check("DL-19: die erste eingebettete Untertitelspur wird als Referenz gelesen",
            ref913.Contains("public static async Task<string?> ReadFirstSubtitleAsync(", StringComparison.Ordinal)
            && ref913.Contains("return alle.Length > 0 ? alle[0] : null;", StringComparison.Ordinal)
            && ref913.Contains("\"0:s:\" + i.ToString(", StringComparison.Ordinal));
        Check("DL-19: Geraeuschzeilen zaehlen nicht als Sprechzeit",
            ref913.Contains("if (weights[i] <= 0.0)", StringComparison.Ordinal)
            && ref913.Contains("non-speech cue(s) ignored", StringComparison.Ordinal));
        // Der Textfit geht ueber ANKER (Zeilenanfaenge), nicht ueber eine laut/leise-Maske:
        // eine Maske war der Weg, der laut DriftVerdict schon einmal verworfen wurde.
        var anchor913 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Qa/AnchorFit.cs"));
        Check("DL-19: die Referenz wird ueber ihre ZEILENANFAENGE gefittet, nicht ueber eine Maske",
            ref913.Contains("public static double[] BuildAnchors(", StringComparison.Ordinal)
            && sync913.Contains("AnchorFit.Fit(fst, fwt, anker)", StringComparison.Ordinal)
            && !sync913.Contains("OffsetFit.Fit(fst, fen, refLevels", StringComparison.Ordinal));
        Check("DL-19: ein Anker HINTER der Zeile zaehlt nicht als Treffer",
            anchor913.Contains("AheadToleranceSec", StringComparison.Ordinal)
            && anchor913.Contains("anchor lies clearly behind the line", StringComparison.Ordinal));
        Check("DL-19: die Zahl der Stuecke ist begrenzt, jeder Schnitt muss sich lohnen",
            anchor913.Contains("MaxSegments", StringComparison.Ordinal)
            && anchor913.Contains("SplitGain", StringComparison.Ordinal)
            && anchor913.Contains("MinCuesPerSegment", StringComparison.Ordinal)
            && anchor913.Contains("private static void Teilen(", StringComparison.Ordinal));
        // --- UP-51 (Betreiber-Entscheidung 07.12.2026): der Fit sortiert keine falschen Untertitel
        // aus, und die Statistik zaehlt BEIDE Messarten ------------------------------------------
        var ent928 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/Entities.cs"));
        var delta928 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/StatusCounterDelta.cs"));
        var plugin928 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Plugin.cs"));
        var live928 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/LiveRunProgress.cs"));
        Check("UP-51: die Textfit-Huerde steht wieder bei 2,0",
            sync913.Contains("public const double TextFitZ = 2.0;", StringComparison.Ordinal)
            && sync913.Contains("The fit's job is not to sort out wrong subtitles", StringComparison.Ordinal));
        Check("UP-51: eine Referenz, die keine Zeile bewegt, ist die gute Fassung statt 'beweist nichts'",
            sync913.Contains("if (refFit.Ran && refFit.MovedCues == 0)", StringComparison.Ordinal)
            && sync913.Contains("\"no proven gain — the embedded subtitle moves 0 cue(s) (t = \"", StringComparison.Ordinal)
            && sync913.IndexOf("if (refFit.Ran && refFit.MovedCues == 0)", StringComparison.Ordinal)
               < sync913.IndexOf("not applied: the embedded subtitle proves nothing", StringComparison.Ordinal));
        Check("UP-51: die Status-Zeile fuehrt den Textfit als eigenes Feld",
            ent928.Contains("public long FittedToSubtitle { get; set; }", StringComparison.Ordinal)
            && ent928.Contains("// UP-51", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                .Contains("ALTER TABLE status_stats ADD COLUMN FittedToSubtitle", StringComparison.Ordinal));
        Check("UP-51: der Zaehler laeuft durch den einen Schreiber (Delta, Plugin, Live-Stand)",
            delta928.Contains("fittedToSubtitle: downloadDry ? 0 : download?.FittedToSubtitle ?? 0", StringComparison.Ordinal)
            && plugin928.Contains("(\"FittedToSubtitle\", fittedToSubtitle)", StringComparison.Ordinal)
            && plugin928.Contains("row.FittedToSubtitle = 0;", StringComparison.Ordinal)
            && live928.Contains("slot.FittedToSubtitle = Math.Max(0, fittedToSubtitle);", StringComparison.Ordinal)
            && pipe909.Contains("fittedToSubtitle: summary.FittedToSubtitle", StringComparison.Ordinal));
        Check("UP-51: die Statistik-Zeile nennt Text und Ton getrennt",
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"))
                .Contains("Downloads: Auto-Sync (text)", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"))
                .Contains("Downloads: Auto-Sync (audio)", StringComparison.Ordinal)
            && ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs"))
                .Contains("FittedToSubtitle = row.FittedToSubtitle", StringComparison.Ordinal));
        var pipe939 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        var ent939 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/Entities.cs"));
        var db939 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        var api939 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs"));
        var pipe941 = pipe939;
        Check("RS-16: eine stumme Quelle wird vor dem Strich nach ihrem Kontingent gefragt",
            pipe941.Contains("private async Task MerkeNichtantwortAsync(string key, CancellationToken ct, DownloadRunSummary? summary = null)", StringComparison.Ordinal)
            && pipe941.Contains("await _sources.QuotaAsync(key, forDownload: true, ct)", StringComparison.Ordinal)
            && pipe941.Contains("gelesen.State is Sources.SourceQuotaState.Spent or Sources.SourceQuotaState.Paused", StringComparison.Ordinal)
            && pipe941.Contains("MerkeQuelleTot(key, sofort: true);", StringComparison.Ordinal));
        Check("RS-16: alle Zeitueberschreitungen im Abruf laufen durch diesen Helfer",
            pipe941.Contains("await MerkeNichtantwortAsync(key, ct, summary).ConfigureAwait(false)", StringComparison.Ordinal)
            && pipe941.Contains("await MerkeNichtantwortAsync(Api.Endpoints.Provenance.Name(cand.Provider), ct, summary)", StringComparison.Ordinal)
            && pipe941.Contains("await MerkeNichtantwortAsync(caps.Key, ct)", StringComparison.Ordinal)
            && !pipe941.Contains("_letzteFrageOhneAntwort = true;\n            MerkeQuelleTot(caps.Key);", StringComparison.Ordinal));
        Check("RS-16: ein Fehler beim Lesen fuehrt zur Leiter zurueck, nie zum Abbruch",
            pipe941.Contains("the allowance could not be read after a non-answer", StringComparison.Ordinal)
            && pipe941.Contains("catch (OperationCanceledException) when (ct.IsCancellationRequested)", StringComparison.Ordinal)
            && pipe941.Contains("the strike ladder decides (RS-16)", StringComparison.Ordinal));
        Check("RS-16: die Vorpruefung nimmt eine erschoepfte Quelle sofort aus dem Lauf, nicht nur einen Strich",
            pipe941.Contains("source not asked this run (SR-41)", StringComparison.Ordinal)
            && pipe941.Contains("MerkeQuelleTot(key, sofort: true);\n                    summary.QuotaStopped++;", StringComparison.Ordinal));
        Check("SR-26: keine Zaehlstelle im Abruf zaehlt an der Aufschluesselung vorbei",
            !pipe939.Contains("summary.RejectedCandidates++", StringComparison.Ordinal)
            && !pipe939.Contains("summary.RejectedCandidates +=", StringComparison.Ordinal)
            // LG-06: der Aufruf traegt jetzt die Herkunft (`isPack:`, `fetched:`) — geprüft wird, dass
            // der Grund weiterhin an der einen Zaehlstelle ankommt, nicht die Argumentliste.
            && pipe939.Contains("summary.Reject(\"qa\"", StringComparison.Ordinal)
            && pipe939.Contains("summary.Reject(\"content-known\"", StringComparison.Ordinal)
            && pipe939.Contains("public void Reject(string reason, int count = 1", StringComparison.Ordinal));
        Check("SR-26: die Aufschluesselung laeuft durch Zeile, Migration, Schreiber und Endpunkt",
            ent939.Contains("public string RejectedReasons { get; set; }", StringComparison.Ordinal)
            && db939.Contains("ALTER TABLE status_stats ADD COLUMN RejectedReasons", StringComparison.Ordinal)
            && plugin928.Contains("row.RejectedReasons = \"{}\"", StringComparison.Ordinal)
            && delta928.Contains("rejectedReasons: downloadDry ? null : download?.RejectedByReason", StringComparison.Ordinal)
            && api939.Contains("RejectedDownloadByReason = RejectedReasonMap(row.RejectedReasons)", StringComparison.Ordinal));
        Check("SR-26: der f2m-Engine schreibt in den einen Kanal, nicht am Modus vorbei",
            ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Subf2m/Subf2mEngine.cs"))
                .Contains("_context.Trace?.Invoke(", StringComparison.Ordinal)
            && !ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Subf2m/Subf2mEngine.cs"))
                .Contains("_context.Logger.LogInformation(", StringComparison.Ordinal));
        Check("DL-19: die Schlusszeile trennt Untertitel- und Tonmessung",
            sync913.Contains("ViaSubtitleReference", StringComparison.Ordinal)
            && pipe909.Contains("summary.FittedToSubtitle", StringComparison.Ordinal)
            && pipe909.Contains("{FitSub} against the embedded subtitle", StringComparison.Ordinal));
        string status914 = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ScribeStatusController.cs"));
        string page914 = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Configuration", "configPage.html"));
        Check(": die Ampel liest das Feuer aus recovery-fires.json",
            status914.Contains("recovery-fires.json", StringComparison.Ordinal)
            && status914.Contains("private bool TryReadFire(string richtung", StringComparison.Ordinal)
            && !status914.Contains("coord.GetPendingFires()", StringComparison.Ordinal));
        Check(": ohne Feuer ist ein gespeichertes deferred grau, nicht gelb",
            page914.Contains("} else if (wo === 'deferred') {", StringComparison.Ordinal)
            && page914.Contains("oc = { color: '#767676', text: 'defer' };", StringComparison.Ordinal));
        string audio915 = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Qa", "AudioFitCache.cs"));
        string refresh915 = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeDatabaseRefreshTask.cs"));
        Check("DL-19: die Huellkurve wird gepackt abgelegt",
            audio915.Contains("MagicGzip = \"SSAF0002\"", StringComparison.Ordinal)
            && audio915.Contains("byte[] blob = Packen(roh);", StringComparison.Ordinal)
            && audio915.Contains("GZipStream", StringComparison.Ordinal));
        Check("DL-19: alte, ungepackte Eintraege bleiben lesbar",
            audio915.Contains("blob = Entpacken(blob);", StringComparison.Ordinal)
            && audio915.Contains("SequenceEqual(Encoding.ASCII.GetBytes(Magic))", StringComparison.Ordinal));
        Check("DL-19: der Refresh raeumt alle drei Ablagen auf",
            refresh915.Contains("AudioFitCache.PruneFile(dataDir)", StringComparison.Ordinal)
            && refresh915.Contains("ArchiveDiskCache(_logger, LogLevelMode.Normal)", StringComparison.Ordinal)
            && refresh915.Contains("ApiSearchCache.Trim()", StringComparison.Ordinal)
            && refresh915.Contains("Ablagen aufgeräumt", StringComparison.Ordinal));
        Check("DL-19: die Huellkurve laesst sich ohne Schreiben aufraeumen",
            audio915.Contains("public static int PruneFile(string? dataFolder)", StringComparison.Ordinal)
            && audio915.Contains("using var cn = Open(db);", StringComparison.Ordinal));
        Check("DL-19: die Referenzspur kommt aus dem Extraktions-Cache des Hauses",
            ref913.Contains("Api.ExtractedTrackStore.TryGet(trackCache, itemId, mediaPath, 0", StringComparison.Ordinal)
            && ref913.Contains("Api.ExtractedTrackStore.Put(trackCache, itemId, mediaPath, i, inhalt)", StringComparison.Ordinal)
            && sync913.Contains("trackCache", StringComparison.Ordinal));
        Check("DL-19: alle Spuren werden in EINEM ffmpeg-Aufruf geholt und gecacht",
            ref913.Contains("public static async Task<string?[]> ReadAllSubtitlesAsync(", StringComparison.Ordinal)
            && ref913.Contains("CountSubtitleStreamsAsync", StringComparison.Ordinal)
            && ref913.Contains("subtitle track(s) read and cached in one pass", StringComparison.Ordinal));
        Check("DL-19: der Download-Lauf reicht Artikel und Cache bis zum Fit durch",
            pipe909.Contains("itemId, _api.ArchiveDiskCache", StringComparison.Ordinal)
            && pipe909.Contains("item.Id.ToString(\"N\", System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);", StringComparison.Ordinal));
        Check("UP-51: eine grosse Verschiebung braucht mindestens 0,15 Passungsgewinn",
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
        Check("UP-33: der Nenner ist die Warteschlange dieses Laufs, nicht das ganze Richtungsverzeichnis",
            disp919.Contains("LiveRunProgress.Begin(upload, filter.Count)", StringComparison.Ordinal)
            && !disp919.Contains("LiveRunProgress.Begin(upload, queue.Count)", StringComparison.Ordinal)
            && live919.Contains("public double Percent => Total <= 0 ? 0d", StringComparison.Ordinal));
        Check("UP-33: beide Aufgaben melden den Live-Stand an Jellyfins Balken",
            downTask919.Contains("LiveRunProgress.Get(upload: false)", StringComparison.Ordinal)
            && upTask919.Contains("LiveRunProgress.Get(upload: true)", StringComparison.Ordinal)
            && downTask919.Contains("progress?.Report(Math.Max(1d, stand.Percent));", StringComparison.Ordinal));
        Check("UP-33: die Seite liest den Stand ueber einen eigenen Endpunkt",
            ctl919.Contains("[HttpGet(\"RunProgress\")]", StringComparison.Ordinal)
            && page914.Contains("subdlLoadRunProgress", StringComparison.Ordinal));
        Check("UP-33: die Statistik bekommt den Stand des laufenden Laufs dazu",
            ctl919.Contains("row.Downloaded + (laufendAbruf * laufAbruf.Downloaded)", StringComparison.Ordinal)
            && ctl919.Contains("row.Uploaded + (laufendAbgabe * laufAbgabe.Uploaded)", StringComparison.Ordinal));
        Check("UP-33: der Zuschlag gilt nur, solange der Lauf laeuft",
            ctl919.Contains("long laufendAbruf = laufAbruf.Running ? 1 : 0;", StringComparison.Ordinal)
            && ctl919.Contains("long laufendAbgabe = laufAbgabe.Running ? 1 : 0;", StringComparison.Ordinal));
        // --- UP-33: der Vorlauf der Staffel-Packs meldet seinen eigenen Stand ------------------
        // Betreiber-Befund 06.12.2026: „Der Upload zeigt komische prozente". Gemessen auf prod: der
        // Lauf startete 13:04:26, `Begin` setzte 13:07:52 „0 of 244 (0.0 %)", und bis 13:11 standen
        // 2.687 Vorlauf-Zeilen im Log, ohne dass der Zaehler sich ruehrte.
        string upPipe922 = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "UploadPipeline.cs"));
        Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Begin(upload: true, total: 244);
        Check("UP-33: die Warteschlangengroesse steht fest, auch wenn der Nenner spaeter wechselt",
            Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Get(upload: true).QueueTotal == 244);
        Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Sync(upload: true, done: 12, total: 590);
        var vorlauf922 = Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Get(upload: true);
        Check("UP-33: der Vorlauf zaehlt gegen seine eigenen Paare",
            vorlauf922.Total == 590 && vorlauf922.Done == 12 && Math.Abs(vorlauf922.Percent - 2.0) < 0.001);
        Check("UP-33: die Warteschlange bleibt dabei gemerkt",
            vorlauf922.QueueTotal == 244);
        Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Sync(upload: true, done: 20);
        Check("UP-33: ohne neuen Nenner bleibt der Nenner der Phase stehen",
            Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Get(upload: true).Total == 590 && Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Get(upload: true).Done == 20);
        Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Sync(upload: true, done: 0, total: 244);
        var zurueck922 = Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.Get(upload: true);
        Check("UP-33: vor der Einzelposten-Schleife gilt wieder die Warteschlange",
            zurueck922.Total == 244 && zurueck922.Percent == 0d);
        Jellyfin.Plugin.SubScribe.Registry.LiveRunProgress.End(upload: true);
        Check("UP-33: der Upload meldet den Vorlauf mit eigenem Wort und eigenem Nenner",
            upPipe922.Contains("LiveRunProgress.SetPhase(upload: true, \"packs\")", StringComparison.Ordinal)
            && upPipe922.Contains("total: Math.Max(packPaare.Count, 1)", StringComparison.Ordinal)
            && upPipe922.Contains("total: warteschlange", StringComparison.Ordinal)
            && ctl919.Contains("queueTotal = stand.QueueTotal", StringComparison.Ordinal));
        Check("UP-33: beide Nenner stehen im Endpunkt",
            live919.Contains("public int QueueTotal { get; init; }", StringComparison.Ordinal)
            && live919.Contains("slot.QueueTotal = Math.Max(total, 0);", StringComparison.Ordinal)
            && live919.Contains("if (total.HasValue)", StringComparison.Ordinal));

        Check("UP-32: beide Toepfe einer Richtung sind einzeln abfragbar",
            coord918.Contains("public bool TryDirectionFires(bool upload, out DateTime tag, out DateTime stunde)", StringComparison.Ordinal)
            && coord918.Contains("var stundeRoh = upload ? _hourFireUploadUtc : _hourFireDownloadUtc;", StringComparison.Ordinal));
        Check("UP-32: die Zeile traegt den zweiten Termin mit seiner Art",
            quota918.Contains("due2Kind = zweites.Kind", StringComparison.Ordinal)
            && quota918.Contains("tagIstSpaeter ? \"daily\" : \"hourly\"", StringComparison.Ordinal)
            && page914.Contains("'; ' + (d.due2Kind || 'daily') + ' fire ' + when2", StringComparison.Ordinal));
        Check("UP-32: der naechste Lauf bleibt der fruehere Topf",
            coord918.Contains("SR-24: per direction the EARLIER of the two pools counts", StringComparison.Ordinal));
        Check("DL-19: die Gewinn-Huerde gilt auch auf dem Tonweg",
            sync913.Contains("largestShift > AnchorFit.GainGateFromSec && gewinnTon < AnchorFit.MinGainForLongShift", StringComparison.Ordinal)
            && sync913.Contains("double gewinnTon = fit.ScoreAfter - fit.ScoreBefore;", StringComparison.Ordinal));
        Check("DL-19: beide Wege sagen ihre Ablehnung mit demselben Satz",
            sync913.Split("is not backed by the fit (gain ").Length - 1 >= 2);
        string coord917 = await File.ReadAllTextAsync(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeSchedulerCoordinator.cs"));
        int reasonStart = coord917.IndexOf("private static string? ReasonText(string direction, string? why)", StringComparison.Ordinal);
        string reasonBlock = reasonStart < 0 ? string.Empty : coord917.Substring(reasonStart, 1600);
        string reasonCode = string.Join("\n", reasonBlock.Split('\n').Where(z => !z.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        Check("UP-32: der Grund der Statuszeile nennt die Ursache, nicht den Wiederanlauf",
            reasonCode.Contains("\"quota\" => direction + \" quota/rate limit\",", StringComparison.Ordinal)
            && reasonCode.Contains("\"lockbusy\" => \"run lock busy\",", StringComparison.Ordinal)
            && !reasonCode.Contains("— rescheduled", StringComparison.Ordinal)
            && !reasonCode.Contains("retry in ", StringComparison.Ordinal));
        string pageOhneKommentar = System.Text.RegularExpressions.Regex.Replace(page914, "<!--.*?-->", string.Empty, System.Text.RegularExpressions.RegexOptions.Singleline);
        string pageCode = string.Join("\n", pageOhneKommentar.Split('\n').Where(z => !z.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        Check("UP-32: die Zeile haengt den Termin genau einmal an",
            pageCode.Contains("' — next attempt ' + when", StringComparison.Ordinal)
            && pageCode.Split("next attempt").Length - 1 == 1);
        Check("DL-19: bei vorhandener Textspur wird der Ton NICHT befragt",
            sync913.Contains("no audio fit while a text reference exists", StringComparison.Ordinal)
            && sync913.Contains("fit against the first embedded subtitle (DL-19)", StringComparison.Ordinal));

        // --- UP-40: ein gespeichertes Urteil schliesst das Paar ------------------------------
        Check("UP-40: ein gespeichertes Inhalts-Urteil schliesst das Paar — eingebettet und als Sidecar",
            registrySource580.Contains("public bool PairIsDecided(string? mediaHash, string language, bool hearingImpaired)", StringComparison.Ordinal)
            && registrySource580.Contains("&& x.Reason == RejectReason.DuplicateContent", StringComparison.Ordinal)
            && registrySource580.Contains("|| GetSidecars(mediaHash).Any(x => x.Language == language", StringComparison.Ordinal));
        Check("UP-40: die Paar-Frage fragt das Urteil VOR dem Quellentor, und ein gespeicherter Spruch zaehlt nicht erneut",
            uploadSource.Contains("!Registry.PairIsDecided(mediaHash, language, hearingImpaired)", StringComparison.Ordinal)
            && uploadSource.IndexOf("!Registry.PairIsDecided(mediaHash, language, hearingImpaired)", StringComparison.Ordinal)
                < uploadSource.IndexOf("&& Api.Endpoints.UploadGate.Decide(", StringComparison.Ordinal)
            && uploadSource.Contains("// UP-40: stored verdict — no new refusal, hence no new counter.", StringComparison.Ordinal)
            && uploadSource.Contains("// UP-40: the verdict already stands in the store", StringComparison.Ordinal));

        // --- UP-38: die billigste Staffelfrage zuerst -------------------------------------------
        Check("UP-38: eine vollstaendig gepackte Staffel kostet keine TMDb-Frage und keine Datei",
            uploadSource.Contains("var staffelBekannt = LanguagesOf(entry.Key.Item1, entry.Key.Item2);", StringComparison.Ordinal)
            && uploadSource.Contains("all {Count} known pair(s) already up as a pack for {Sources}, no TMDb call, no file read (SR-05)", StringComparison.Ordinal)
            && uploadSource.IndexOf("staffelBekannt.All(", StringComparison.Ordinal)
                < uploadSource.IndexOf("SeasonEpisodeIndex.AiredAsync", StringComparison.Ordinal));

        // --- UP-38: Pack-Paare einer Staffel in EINER Frage -------------------------------------
        Check("UP-38: der Pack-Planer fragt die Staffel einmal, nicht je Paar",
            reg557.Contains("public HashSet<(string Language, bool HearingImpaired)> PacksInSeason(", StringComparison.Ordinal)
            // SR-28: die Behälter kommen jetzt über `SourceStore.PackMarks` (die Marken-Matrix),
            // nicht mehr über eine Vollernte der `packs`-Tabelle — der Anker folgt dem Weg.
            && reg557.Contains("SourceStore.PackMarks(", StringComparison.Ordinal)
            && uploadSource.Contains("var gepackt = PacksOfAllSlotSources(entry.Key.Item1, entry.Key.Item2);", StringComparison.Ordinal)
            && uploadSource.Contains("private HashSet<(string Language, bool HearingImpaired)> PacksOf(string imdbId, int season)", StringComparison.Ordinal)
            && uploadSource.Contains("private HashSet<(string Language, bool HearingImpaired)> PacksOfAllSlotSources(string imdbId, int season)", StringComparison.Ordinal));

        // --- QA-08: der Kopf kennt auch die losen Seitenwagen ---------------------------------------
        // Befund 16.11.2026: 292 Wegwuerfe bei 0 Uploads im 21:28-Zyklus. Der Einreiher reihte Items ein,
        // deren eingebettete Spuren fertig waren, aber ein Seitenwagen noch offen; der Kopf sah nur die
        // eingebetteten Spuren und warf sie weg — der Seitenwagen wurde nie gesendet.
        Check("QA-08: die Seitenwagen-Regel steht EINMAL und wird von beiden Stellen gerufen",
            uploadSource.Contains("public static bool SidecarsNeedWorkFor(", StringComparison.Ordinal)
            && seederSource.Contains("return Pipeline.UploadPipeline.SidecarsNeedWorkFor(", StringComparison.Ordinal)
            && !seederSource.Contains("if (registry.IsSidecarUploadedTo(looseHash, quelle) || registry.SidecarRejectedReason(looseHash) != null)", StringComparison.Ordinal));
        Check("QA-08: der Kopf ueberspringt nur, wenn auch kein Seitenwagen offen ist",
            uploadSource.Contains("bool seitenwagenOffen = loseKandidaten.Count > 0", StringComparison.Ordinal)
            && uploadSource.Contains("&& SidecarsNeedWorkFor(loseKandidaten, earlyHash, quelle, Registry)", StringComparison.Ordinal)
            && uploadSource.Contains("if (!seitenwagenOffen)", StringComparison.Ordinal)
            && uploadSource.Contains("loose sidecar(s) still need a source (QA-08)", StringComparison.Ordinal));

        // --- QA-09: jede TMDb-Antwort wird an EINER Stelle abgelegt und von dort beantwortet --------
        // Befund 16.11.2026 ("Die tmdb requests sind komisch. Elle ist laengst durchgelaufen"):
        // 1221 Anfragen, 305 verschiedene Adressen, 916 Wiederholungen, der id test 2173x fuer 183
        // Titel. Der Speicher half nur an 9 von 13 Sendestellen.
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

        Check("QA-09: ein Handler in der Kette beantwortet die Adressen der Quellen aus der Ablage",
            cacheHandler != null
            && cacheHandler.Contains("public sealed class ApiSearchCacheHandler : DelegatingHandler", StringComparison.Ordinal)
            // TM-20: eine Ablage fuer alle vier Schnittstellen, Frist je Zeile statt je Art.
            && cacheHandler.Contains("ApiSearchCache.TryGet(policy.Scope, key, out string? stored)", StringComparison.Ordinal)
            && cacheHandler.Contains("ApiSearchCache.Put(policy.Scope, key, body, EffectiveTtl(policy.Ttl, body))", StringComparison.Ordinal));
        Check("QA-09/TM-20: der Handler fasst nur Adressen mit Eintrag in der Richtlinie an, der Schluessel traegt keinen api_key",
            cacheHandler != null
            && cacheHandler.Contains("public static (string Scope, TimeSpan Ttl)? Policy(Uri? uri)", StringComparison.Ordinal)
            && cacheHandler.Contains("api.themoviedb.org", StringComparison.Ordinal)
            && cacheHandler.Contains("part.StartsWith(\"api_key=\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && cacheHandler.Contains("private const string KeyPrefix = \"url:\";", StringComparison.Ordinal));
        Check("QA-09: er sitzt in BEIDEN HTTP-Ketten (sonst hilft er nur der Haelfte der Aufrufe)",
            registratorSource.Contains("var chain = new Api.ApiSearchCacheHandler(retry);", StringComparison.Ordinal)
            && CountOccurrences(registratorSource, "var chain = new Api.ApiSearchCacheHandler(retry);") == 2
            && CountOccurrences(registratorSource, "new HttpClient(chain)") + CountOccurrences(registratorSource, "new System.Net.Http.HttpClient(chain)") == 2);

        // --- QA-08: der Kopf urteilt ueber die SPUREN DER DATEI, nicht ueber die Zeilen des Stores ----
        // Befund 16.11.2026, 21:09-Zyklus: 285 Dateien mit "upload file-complete for every upload
        // source" und 0 Uploads. Der Store kannte nur einen Teil der Spuren (alte Zeilen), alle
        // bekannten waren erledigt — die Datei galt als fertig, obwohl die meisten Spuren nie
        // angesehen wurden. Der Einreiher fragte die echten Positionen und sagte "offen".
        Check("QA-08: der Kopf gibt die echten Spuren der Datei mit",
            uploadSource.Contains("var kopfAlleSubs = _mediaSourceManager.GetMediaStreams(item.Id)?", StringComparison.Ordinal)
            && uploadSource.Contains(".Where(Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.IsDialogueStream)", StringComparison.Ordinal)
            && uploadSource.Contains("var kopfPositionen = kopfAlleSubs", StringComparison.Ordinal));
        Check("QA-08: eine Datei gilt nur als fertig, wenn JEDE vorhandene Spur fuer diese Quelle erledigt ist",
            registrySource.Contains("public bool IsSubtitlesUploadedFor(string? mediaHash, SubtitleProvider provider, IEnumerable<int> requiredPositions)", StringComparison.Ordinal)
            && registrySource.Contains("return need.All(p => IsEmbedTerminalFor(mediaHash, p, provider));", StringComparison.Ordinal)
            && registrySource.Contains("if (need.Count == 0)", StringComparison.Ordinal));

        Check("das quellenweise Gegenstueck der Dateimarke existiert und filtert auf die Quelle (TM-14)",
            registrySource.Contains(
                "public bool IsSubtitlesUploadedFor(string? mediaHash, SubtitleProvider provider)",
                StringComparison.Ordinal)
            && registrySource.Contains(
                "tracks.All(track => IsEmbedTerminalFor(mediaHash, track.SubPos, provider))",
                StringComparison.Ordinal)
            // dieselbe Leseregel wie im Upload selbst: eigene Marke der Quelle, Ablehnung quellenneutral
            // ST-19: die Spur fragt IHRE Position — eine Marke je Position, nicht je Paar.
            && registrySource.Contains(
                "return IsUploadedToPosition(mediaHash, track.SubPos, track.Language, track.HearingImpaired ?? false, provider);",
                StringComparison.Ordinal));

        // --- Abschnitt 19: auch das SETTLE-Urteil fragt je Quelle (TM-13) ----------------------
        // Gemessen 15.11.2026, 16:24 im scharfen Lauf: 27 eingebettete FR-Spuren endeten als
        // "identical subtitle already uploaded earlier (ST-11)", weil der Inhalt bei SubDL lag —
        // tvsubtitles bekam nie einen Versuch, der Lauf meldete "0 uploaded | 34 rejected". Das Urteil
        // "schon hochgeladen" las Status=Uploaded und damit "irgendwo hochgeladen".
        Check("das Settle-Urteil nimmt die Quelle mit — vier Stellen, EINE Regel (TM-13)",
            registrySource.Contains("public bool IsContentUploadedFor(string? contentHash, SubtitleProvider provider)", StringComparison.Ordinal)
            && registrySource.Contains("public bool RecordSkippedContent(string? mediaHash, bool isLoose, int subPos, string lang,", StringComparison.Ordinal)
            && registrySource.Contains("IEnumerable<SubtitleProvider> settledSources,", StringComparison.Ordinal)
            && registrySource.Contains("Where(quelle => IsContentUploadedFor(contentHash, quelle))", StringComparison.Ordinal)
            && uploadSource.Contains("private (ContentSettle Verdict, string Open) SettleDuplicateContent(", StringComparison.Ordinal)
            && System.Text.RegularExpressions.Regex.Matches(uploadSource, @"SettleDuplicateContent\(").Count >= 5
            // die Zeile wird nur noch aus der EINEN Regel heraus geschrieben (zwei Aufrufe: Ablehnung/Settle)
            && System.Text.RegularExpressions.Regex.Matches(uploadSource, @"Registry\.RecordSkippedContent\(").Count == 2);

        Check("nur der Quellenbeleg schreibt die Marke — tvst zaehlt keine markenlose Zeile (TM-13)",
            registrySource.Contains("settledAsUploaded && quellen.Contains(SubtitleProvider.Subdl) ? DateTime.UtcNow : null", StringComparison.Ordinal)
            && registrySource.Contains("settledAsUploaded && quellen.Contains(SubtitleProvider.TvSubtitles) ? DateTime.UtcNow : null", StringComparison.Ordinal)
            // fuer tvsubtitles NUR seine eigene Marke: die markenlose Alt-/Pack-Zeile zaehlt nur bei SubDL
            // — ST-19: dieselbe Regel, jetzt in EINER Prüfstelle für Zeilen und Paar.
            // CF-23: „stammt aus der Zeit vor der Mehrquellen-Kette" ist die Frage nach der HAUPTSUCHE
            // (Faehigkeit IsMainSearch), nicht ein Namensvergleich.
            && registrySource.Contains("if (!IstHauptsuche(provider) || !string.Equals(status, SubtitleStatus.Uploaded, StringComparison.Ordinal))", StringComparison.Ordinal)
            // ST-19: der Altbeleg aus der Id-Spalte ist entfallen — die Uebernahme hat ihn in die
            // Gridfilm gehoben; geblieben ist die markenlose `uploaded`-Zeile (TM-13).
            && registrySource.Contains("return !AnySourceClosed(mediaHash, language, hearingImpaired);", StringComparison.Ordinal));

        // Der Umbau wird nicht nur gelesen, sondern gefahren: ein Inhalt bei SubDL darf tvst nicht
        // erledigen, zweimal bei derselben Quelle bleibt blockiert, und die Herkunft bleibt das Tor.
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

                // Der Inhalt liegt bei SubDL (Marke der Quelle, TM-13), unter ANDERER Dateiidentitaet.
                settleReg.EnsureFile(fileB, "tt7654321", "/media/films/film.mkv");
                settleReg.MarkEmbed(fileB, 0, de, false, Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: hashDe, subdlUploadedAt: DateTime.UtcNow);
                settleReg.EnsureFile(fileA, "tt1234567", "/media/films/folge.mkv");

                Check("derselbe Inhalt bei SubDL erledigt tvsubtitles NICHT (TM-13)",
                    settleReg.IsContentUploadedFor(hashDe, SubtitleProvider.Subdl)
                    && !settleReg.IsContentUploadedFor(hashDe, SubtitleProvider.TvSubtitles)
                    && settleReg.IsContentUploadedForAnotherSource(hashDe, SubtitleProvider.TvSubtitles),
                    "subdl=" + settleReg.IsContentUploadedFor(hashDe, SubtitleProvider.Subdl)
                    + " tvst=" + settleReg.IsContentUploadedFor(hashDe, SubtitleProvider.TvSubtitles));

                // Zweimal bei DERSELBEN Quelle bleibt blockiert: der zweite SubDL-Versuch wird wieder
                // als "schon hochgeladen" verbucht und schreibt KEINE Ablehnung.
                bool settleSubdl = settleReg.RecordSkippedContent(fileA, false, 7, de, false, false, hashDe,
                    Jellyfin.Plugin.SubScribe.Data.RejectReason.DuplicateContent,
                    new[] { SubtitleProvider.Subdl });
                bool settleTwice = settleReg.RecordSkippedContent(fileA, false, 7, de, false, false, hashDe,
                    Jellyfin.Plugin.SubScribe.Data.RejectReason.DuplicateContent,
                    new[] { SubtitleProvider.Subdl });
                var rowA = settleReg.GetEmbed(fileA, 7);
                Check("zweimal bei derselben Quelle bleibt blockiert — ohne Ablehnung (TM-13)",
                    settleSubdl && settleTwice
                    && rowA?.Status == Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded
                    && rowA?.Reason is null
                    && settleReg.IsUploadedTo(fileA, de, false, SubtitleProvider.Subdl)
                    // die andere Quelle ist auf DIESER Spur weiterhin offen
                    && !settleReg.IsUploadedTo(fileA, de, false, SubtitleProvider.TvSubtitles),
                    "settled=" + settleSubdl + "/" + settleTwice + " status=" + rowA?.Status + " grund=" + (rowA?.Reason ?? "-"));

                // Ohne Quellenbeleg (nur eine Ablehnung im Bestand) bleibt es bei der Ablehnung, und die
                // ist quellenneutral: sie haelt BEIDE Quellen — wie festgelegt (TM-14).
                string textFr = "1\n00:00:04,000 --> 00:00:06,000\nUne phrase.\n\n";
                string hashFr = Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry.ComputeHash(textFr);
                settleReg.MarkEmbed(fileA, 8, "FR", false, Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Rejected,
                    contentHash: hashFr, reason: Jellyfin.Plugin.SubScribe.Data.RejectReason.DuplicateRemote);
                bool noEvidence = settleReg.RecordSkippedContent(fileA, false, 8, "FR", false, true, hashFr,
                    Jellyfin.Plugin.SubScribe.Data.RejectReason.DuplicateContent,
                    Array.Empty<SubtitleProvider>());
                var rowFr = settleReg.GetEmbed(fileA, 8);
                Check("ohne Quellenbeleg bleibt die Ablehnung quellenneutral (TM-14/TM-13)",
                    !noEvidence
                    && rowFr?.Status == Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Rejected
                    && rowFr?.Reason == Jellyfin.Plugin.SubScribe.Data.RejectReason.DuplicateContent);

                // Das Herkunftstor steht VOR diesem Weg und wird hier nicht weicher. Drei Faelle, wie
                // festgelegt (Operator 15.11.2026: "externe Quellen duerfen zu beiden hochgeladen werden"):
                // unbekannt/extern -> beide, subdl -> nur SubDL, tvsubtitles -> nur tvsubtitles.
                var torUnbekannt = UploadGate.Decide(true, true, origin: null, false, false, false, false);
                var markenText = "1\n00:00:20,000 --> 00:00:22,000\nZwei Marken.\n\n";
                string markenHash = Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry.ComputeHash(markenText);
                settleReg.EnsureFile("eeee5555ffff6666", "tt9999999", "/media/films/beide.mkv");
                settleReg.MarkEmbed("eeee5555ffff6666", 0, de, false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded, contentHash: markenHash,
                    subdlUploadId: "sd-1", subdlUploadedAt: DateTime.UtcNow);
                settleReg.MarkEmbed("eeee5555ffff6666", 0, de, false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded, contentHash: markenHash,
                    tvSubtitlesUploadId: "tv-1", tvSubtitlesUploadedAt: DateTime.UtcNow);
                var beideRow = settleReg.GetEmbed("eeee5555ffff6666", 0);
                Check("unbekannte/externe Herkunft: BEIDE Quellen duerfen hochladen, jede mit eigener Marke (TM-12/TM-13)",
                    torUnbekannt.Subdl && torUnbekannt.TvSubtitles && torUnbekannt.SkipReason is null
                    && Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.MayUpload(null)
                    && Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.MayUpload(null)
                    // ST-19: die zwei Marken stehen als ZWEI Zeilen derselben Spur in der Gridfilm — je
                    // Quelle eine, jede mit ihrer eigenen Einsende-Id (vorher: zwei Spalten einer Zeile).
                    && beideRow != null
                    && Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMark(
                        settleDb, "eeee5555ffff6666", Jellyfin.Plugin.SubScribe.Data.SourceStore.Subdl, de, false).UploadId == "sd-1"
                    && Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMark(
                        settleDb, "eeee5555ffff6666", Jellyfin.Plugin.SubScribe.Data.SourceStore.TvSubtitles, de, false).UploadId == "tv-1"
                    && settleReg.IsUploadedTo("eeee5555ffff6666", de, false, SubtitleProvider.Subdl)
                    && settleReg.IsUploadedTo("eeee5555ffff6666", de, false, SubtitleProvider.TvSubtitles)
                    && uploadSource.Contains("foreach (var quelle in quellenReihenfolge)", StringComparison.Ordinal),
                    "subdl=" + torUnbekannt.Subdl + " tvst=" + torUnbekannt.TvSubtitles);

                // Gesperrte Herkuenfte: ein Download ist ein Fund, kein eigener Kandidat — er geht NIRGENDS
                // hoch (Operator 15.11.2026: "Herkunft subdl: nie zurueck zu subdl, nie zu tvst").
                string textHer = "1\n00:00:09,000 --> 00:00:11,000\nHerkunft.\n\n";
                string hashHer = Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry.ComputeHash(textHer);
                settleReg.MarkDownloaded(hashHer, fileA, de, false,
                    origin: Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.Name(SubtitleProvider.Subdl),
                    fileName: "folge.de.srt", path: "/media/films/folge.de.srt");
                string? herkunft = settleReg.GetOrigin(hashHer).Origin;
                var torSubdl = UploadGate.Decide(true, true, herkunft, false, false, false, false);
                Check("Herkunft=subdl: weder zu SubDL (kein Reup) noch zu tvsubtitles (TM-12 verschaerft)",
                    herkunft == "subdl"
                    && !torSubdl.Subdl && !torSubdl.TvSubtitles
                    && torSubdl.SkipReason == "origin:subdl — downloaded there, never uploaded"
                    && !Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.MayUpload(herkunft)
                    && !Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.MayUpload(herkunft)
                    && !settleReg.IsContentUploadedFor(hashHer, SubtitleProvider.TvSubtitles)
                    // der Settle-Weg fragt genau dieses Tor, bevor er einen Kandidaten weiterlaufen laesst
                    && uploadSource.Contains("Api.Endpoints.Provenance.MayUpload(herkunft)", StringComparison.Ordinal)
                    && uploadSource.Contains("string? herkunft = Registry.GetOrigin(contentHash).Origin;", StringComparison.Ordinal),
                    "herkunft=" + (herkunft ?? "-") + " subdl=" + torSubdl.Subdl + " tvst=" + torSubdl.TvSubtitles);

                string textHer2 = "1\n00:00:12,000 --> 00:00:14,000\nAndere Herkunft.\n\n";
                string hashHer2 = Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry.ComputeHash(textHer2);
                settleReg.MarkDownloaded(hashHer2, fileA, de, false,
                    origin: Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.Name(SubtitleProvider.TvSubtitles),
                    fileName: "folge2.de.srt", path: "/media/films/folge2.de.srt");
                string? herkunftTv = settleReg.GetOrigin(hashHer2).Origin;
                var torTv = UploadGate.Decide(true, true, herkunftTv, false, false, false, false);
                Check("Herkunft=tvsubtitles: weder zu tvsubtitles (kein Reup) noch zu SubDL (TM-12 verschaerft)",
                    herkunftTv == "tvsubtitles"
                    && !torTv.Subdl && !torTv.TvSubtitles
                    && torTv.SkipReason == "origin:tvsubtitles — downloaded there, never uploaded"
                    && !Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.MayUpload(herkunftTv)
                    && !Jellyfin.Plugin.SubScribe.Api.Endpoints.Provenance.MayUpload(herkunftTv)
                    // ST-19: die Inhaltsfrage antwortet über das PAAR dieser Zeile. Für SubDL ist das
                    // Paar (fileA, DE) bereits oben (Settle oben) — die Antwort ist deshalb „ja", und
                    // zwar aus demselben Grund, aus dem das Tor es sagen würde. Für tvst ist das Paar
                    // offen: der Text selbst liegt nirgends bei tvst.
                    && settleReg.IsContentUploadedFor(hashHer2, SubtitleProvider.Subdl)
                    && !settleReg.IsContentUploadedFor(hashHer2, SubtitleProvider.TvSubtitles),
                    "herkunft=" + (herkunftTv ?? "-") + " subdl=" + torTv.Subdl + " tvst=" + torTv.TvSubtitles);

                // Ein bekannter Fund ist keine Upload-Arbeit mehr: die Spur ist fuer JEDE Quelle erledigt,
                // sonst reihte der Seeder sie in jedem Lauf erneut ein (Operator: nie zurueck, nie hinueber).
                settleReg.MarkEmbed(fileA, 9, "IT", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Observed, contentHash: hashHer);
                string textFrei = "1\n00:00:30,000 --> 00:00:32,000\nOhne Herkunft.\n\n";
                string hashFrei = Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry.ComputeHash(textFrei);
                settleReg.MarkEmbed(fileA, 10, "IT", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Observed, contentHash: hashFrei);
                Check("ein Download ist fuer BEIDE Quellen erledigt — die Spur bleibt nicht ewig offen (TM-13)",
                    settleReg.IsEmbedTerminalFor(fileA, 9, SubtitleProvider.Subdl)
                    && settleReg.IsEmbedTerminalFor(fileA, 9, SubtitleProvider.TvSubtitles)
                    // Negativkontrolle: ohne bekannte Herkunft ist die Spur NICHT terminal — die Regel greift nur dort
                    && !settleReg.IsEmbedTerminalFor(fileA, 10, SubtitleProvider.Subdl)
                    && !settleReg.IsEmbedTerminalFor(fileA, 10, SubtitleProvider.TvSubtitles)
                    // SR-45: die lose Datei fragt jetzt nach JEDER Spur, nicht mehr nach der Herkunft allein.
                    && uploadSource.Contains("registry.HasFindTrace(looseHash)", StringComparison.Ordinal));

                // Die Queue fragt dieselbe Sache je Quelle (TM-13 im Seeder): ein Upload bei der anderen
                // Quelle haelt die zweite nicht mehr aus der Queue.
                Check("die Queue liest \"bekannt\" nicht mehr quellenblind (TM-13)",
                    // SR-45: die lose Datei fragt nach jeder Spur — die quellenblinde Frage steht dort nicht mehr.
                    uploadSource.Contains("registry.HasFindTrace(looseHash)", StringComparison.Ordinal)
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
                // liegen gebliebene Datei: kein Grund, die Suite rot zu machen
            }
        }

        // --- Abschnitt 20: die tvst-Seriennummer im Store und die Anlage fehlender Serien (TM-15) ---
        // Operator-Anweisung 15.11.2026: "Tmdb titel fuehrt.", "Tmdb titel fuehrt auch fuer
        // Doppeleintraege.", nachgeschaerft "Doch Aehnlichkeitssuche. Aber gross/Kleinschreibung. And =
        // und. Leerzeichen mehr oder weniger. Aehnlichkeit eng halten". Also: Name normalisieren und
        // dann auf GLEICHHEIT vergleichen — kein Teilstring, kein Aehnlichkeitsmass, kein
        // Artikel-Abschneiden.
        var namen = new Dictionary<int, string>
        {
            [512] = "The Sample",
            [422] = "Malcolm in the Sample",
            [701] = "The Sample Man",
            [700] = "Rick & Morty",
        };
        Check("tvst vergleicht eng: Gross/Kleinschreibung und Leerraum zaehlen nicht (TM-15)",
            TvSubtitlesClient.ResolveShow(namen, "the sample") == 512
            && TvSubtitlesClient.ResolveShow(namen, "  The   Sample ") == 512
            && TvSubtitlesClient.NormalizeShowName("The   Sample") == "the sample",
            "the middle=" + TvSubtitlesClient.ResolveShow(namen, "the sample")
            + " doppelraum=" + TvSubtitlesClient.ResolveShow(namen, "  The   Sample "));

        Check("tvst vergleicht eng: & = and = und (TM-15)",
            TvSubtitlesClient.ResolveShow(namen, "Rick and Morty") == 700
            && TvSubtitlesClient.ResolveShow(namen, "Rick und Morty") == 700
            && TvSubtitlesClient.ResolveShow(namen, "rick&morty") == 700
            // "und" nur als Wort: aus "Rundschau" darf kein "Randschau" werden
            && TvSubtitlesClient.NormalizeShowName("Rundschau") == "rundschau",
            "and=" + TvSubtitlesClient.ResolveShow(namen, "Rick and Morty"));

        Check("tvst vergleicht eng: kein Teilstring, kein Artikel-Abschneiden (TM-15)",
            // "The Sample" findet NICHT "The Sample Man" und NICHT "Malcolm in the Sample"
            TvSubtitlesClient.ResolveShow(namen, "The Sample") == 512
            // die fruehere "enthaelt"-Stufe haette hier 701 geliefert
            && TvSubtitlesClient.ResolveShow(namen, "Sample") is null
            && TvSubtitlesClient.ResolveShow(namen, "Sample Man") is null
            && TvSubtitlesClient.ResolveShow(namen, "the sample man") == 701,
            "Sample=" + (TvSubtitlesClient.ResolveShow(namen, "Sample")?.ToString() ?? "-"));

        // Der TMDb-Serien-Datensatz, auf dem die Aufloesung beruht (Titel, Jahr, Staffelzahl).
        var tmdbInfo = await new TmdbImdbResolver(
                new HttpClient(new JsonHandler(
                    "{\"name\":\"The Sample\",\"original_name\":\"The Sample\"," +
                    "\"first_air_date\":\"2009-09-30\",\"number_of_seasons\":9}")),
                "test-key")
            .SeriesInfoAsync("999001", CancellationToken.None).ConfigureAwait(false);
        Check("der TMDb-Serien-Datensatz traegt Titel, Erstausstrahlungsjahr und Staffelzahl (TM-15)",
            tmdbInfo is { Name: "The Sample", FirstAirYear: 2009, Seasons: 9 },
            tmdbInfo is null ? "kein Datensatz" : tmdbInfo.Name + "/" + tmdbInfo.FirstAirYear + "/" + tmdbInfo.Seasons);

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
                var mitte = new TmdbSeriesInfo("The Sample", "The Sample", 2009, 9);

                // (a) SR-14: die gespeicherte Nummer fuehrt — der ABLAUF liest sie und gibt sie im
                // Auftrag mit; die Engine antwortet darauf „bereit", ohne die Seite zu fragen. Der
                // Nachschlageweg, der früher selbst in den Store sah und schrieb, ist entfallen.
                tvstReg.EnsureFile("aaaa000000000001", patch: m => m.TvstShowId = "512");
                Check("eine gespeicherte TvstShowId verhindert Suche UND Anlage (TM-15)",
                    uploadSource.Contains("Registry.GetMedia(mediaHash!)?.TvstShowId", StringComparison.Ordinal)
                    && uploadSource.Contains("Registry.TvstShowIdAtPath(mediaPath)", StringComparison.Ordinal)
                    && uploadSource.Contains("MediaId = bekannteSerienId,", StringComparison.Ordinal)
                    && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Tvst/TvstEngine.cs"))
                        .Contains("SourceTitleState.Ready, showId.Value.ToString(CultureInfo.InvariantCulture)", StringComparison.Ordinal),
                    "Ablauf oder Engine kennt die gespeicherte Nummer nicht mehr");

                // (b) Ein Treffer in der Liste: die Nummer ist die Antwort, angelegt wird nichts. Den
                // Bestand schreibt der Ablauf (SR-14) — die Seite der Titel-Frage kennt ihn nicht.
                var handlerVorhanden = new TvstSiteHandler(512, "The Sample");
                var seiteVorhanden = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerVorhanden)));
                var vorhanden = await seiteVorhanden
                    .FindOrCreateAsync(mitte.Name, mitte.FirstAirYear, mitte.Seasons, "aaaa000000000002", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                // SR-27: die Liste traegt kein Jahr, deshalb fragt die Titel-Frage den Zeitraum in der
                // Seitensuche nach — das ist EIN zusaetzlicher GET, kein zweiter Versuch.
                Check("der TMDb-Titel findet die Serie eng verglichen, ohne Anlage (TM-15)",
                    vorhanden.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.Ready && vorhanden.TitleId == "512"
                    && handlerVorhanden.Posts == 0 && handlerVorhanden.Gets == 2,
                    "state=" + vorhanden.State + " posts=" + handlerVorhanden.Posts + " gets=" + handlerVorhanden.Gets);

                // (b2) SR-46: der Name passt, aber das Anfangsjahr nicht — dann wird angelegt. Hängt die Seite
                // die Anlage an einen Namensvetter mit anderem Anfangsjahr, bleibt die Ablehnung erhalten.
                var handlerFremd = new TvstSiteHandler(512, "The Sample");
                var seiteFremd = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerFremd)));
                var fremd = await seiteFremd
                    .FindOrCreateAsync("The Sample", 2026, 9, "aaaa000000000002b", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                Check("ein Namensvetter mit fremdem Anfangsjahr wird angelegt, aber nicht als Treffer uebernommen (SR-46)",
                    fremd.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.NotAskable
                    && fremd.TitleId is null
                    && handlerFremd.Posts == 1,
                    "state=" + fremd.State + " posts=" + handlerFremd.Posts + " gets=" + handlerFremd.Gets);

                // (b3) SR-46-Nachtrag 2: ohne bekanntes Anfangsjahr wird NICHTS angelegt.
                var handlerOhneJahr = new TvstSiteHandler(512, "The Sample");
                var seiteOhneJahr = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerOhneJahr)));
                var ohneJahr0 = await seiteOhneJahr
                    .FindOrCreateAsync("The Sample Ohne Jahr", 0, 9, "aaaa000000000002c", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                var ohneJahrNull = await seiteOhneJahr
                    .FindOrCreateAsync("The Sample Ohne Jahr", null, 9, "aaaa000000000002d", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                Check("ohne bekanntes Anfangsjahr wird keine Serie angelegt (SR-46-Nachtrag 2)",
                    ohneJahr0.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.NotAskable
                    && ohneJahr0.TitleId is null
                    && ohneJahrNull.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.NotAskable
                    && ohneJahrNull.TitleId is null
                    && handlerOhneJahr.Posts == 0,
                    "state0=" + ohneJahr0.State + " stateNull=" + ohneJahrNull.State + " posts=" + handlerOhneJahr.Posts);

                // (b4) SR-46-Nachtrag 2: ein exakter Namensfund ohne Jahr bleibt ein Treffer.
                var handlerExactOhneJahr = new TvstSiteHandler(512, "The Sample");
                var seiteExactOhneJahr = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerExactOhneJahr)));
                var exactOhneJahr = await seiteExactOhneJahr
                    .FindOrCreateAsync("The Sample", null, 9, "aaaa000000000002e", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                Check("ein exakter Namensfund in der Liste bleibt ohne Jahr ein Treffer (SR-46-Nachtrag 2)",
                    exactOhneJahr.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.Ready
                    && exactOhneJahr.TitleId == "512"
                    && handlerExactOhneJahr.Posts == 0,
                    "state=" + exactOhneJahr.State + " id=" + exactOhneJahr.TitleId);

                // (c) Kein Treffer: genau EINE Anlage, danach wird erneut gesucht.
                var neu = new TmdbSeriesInfo("Beispielserie Test", "Beispielserie Test", 2026, 3);
                var handlerNeu = new TvstSiteHandler(512, "The Sample") { AddAfterPost = (9001, "Beispielserie Test") };
                // SR-27: die angelegte Serie fuehrt das Jahr der Frage (2026) — sonst gilt sie als fremde Serie.
                handlerNeu.SearchYearRange = "(2026-2026)";
                var seiteNeu = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerNeu)));
                var angelegt = await seiteNeu
                    .FindOrCreateAsync(neu.Name, neu.FirstAirYear, neu.Seasons, "aaaa000000000003", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                // SR-27: nach der Anlage wird der Zeitraum nachgesehen (ein GET mehr) — der Titel gilt
                // erst als der unsere, wenn das Objekt unser Jahr fuehrt.
                Check("ohne Treffer wird genau einmal angelegt und danach erneut gesucht (TM-15)",
                    angelegt.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.Created && angelegt.TitleId == "9001"
                    && handlerNeu.Posts == 1 && handlerNeu.Gets == 3,
                    "state=" + angelegt.State + " posts=" + handlerNeu.Posts + " gets=" + handlerNeu.Gets);

                Check("die Anlage traegt Name, Jahr und Staffelzahl aus TMDb (TM-15)",
                    handlerNeu.LastBody is string rumpf
                    && rumpf.Contains("name=\"name\"\r\n\r\nBeispielserie Test", StringComparison.Ordinal)
                    && rumpf.Contains("name=\"year_s\"\r\n\r\n2026", StringComparison.Ordinal)
                    && rumpf.Contains("name=\"seasons\"\r\n\r\n3", StringComparison.Ordinal),
                    handlerNeu.LastBody is null ? "kein Rumpf" : "Rumpf ohne die drei Felder");

                // Staffelzahl: die Seite kennt nur 1..22 — 30 wird auf 22 gezogen, "keine Angabe" auf 1.
                var handlerViele = new TvstSiteHandler(512, "The Sample") { AddAfterPost = (9002, "Viele Staffeln") };
                var seiteViele = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerViele)));
                await seiteViele.FindOrCreateAsync("Viele Staffeln", 2001, 30, "aaaa000000000004", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                var handlerOhne = new TvstSiteHandler(512, "The Sample") { AddAfterPost = (9003, "Ohne Angabe") };
                var seiteOhne = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerOhne)));
                await seiteOhne.FindOrCreateAsync("Ohne Angabe", 2001, null, "aaaa000000000005", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                Check("die Staffelzahl wird auf 1..22 begrenzt, und BuildAddShow weist 23 ab (TM-15)",
                    handlerViele.LastBody!.Contains("name=\"seasons\"\r\n\r\n22", StringComparison.Ordinal)
                    && handlerOhne.LastBody!.Contains("name=\"seasons\"\r\n\r\n1", StringComparison.Ordinal)
                    && TvSubtitlesClient.MaxSeason == 22
                    && Throws(() => TvSubtitlesClient.BuildAddShow("XY", 2026, 23))
                    && !Throws(() => TvSubtitlesClient.BuildAddShow("XY", 2026, 22)),
                    "30->" + (handlerViele.LastBody!.Contains("seasons\"\r\n\r\n22", StringComparison.Ordinal) ? "22" : "?"));

                // (d) Die Anlage scheitert: es gibt keine Kennung, und die Kette laeuft weiter (Skipped, kein
                // Wurf). Geschrieben wird hier ohnehin nichts — die Seite der Titel-Frage kennt den Bestand nicht.
                var handlerKaputt = new TvstSiteHandler(512, "The Sample") { PostStatus = 500 };
                var seiteKaputt = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerKaputt)));
                var kaputt = await seiteKaputt
                    .FindOrCreateAsync("Beispielserie Test", 2026, 3, "aaaa000000000006", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                Check("eine gescheiterte Anlage blockiert die Kette nicht und schreibt nichts (TM-15/TM-16)",
                    kaputt.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.NotFound && kaputt.TitleId is null
                    && handlerKaputt.Posts == 1
                    // die Kette antwortet mit Skipped (die andere Quelle bekommt ihren Versuch), nicht mit Failed
                    // SR-14: die Kette antwortet mit Skipped (die andere Quelle bekommt ihren Versuch),
                    // nicht mit Failed — der Grund heisst jetzt "Titel zu".
                    && uploadSource.Contains("return UploadResult.Skipped(\"second-source-title-closed\");", StringComparison.Ordinal),
                    "state=" + kaputt.State + " posts=" + handlerKaputt.Posts);

                // ---- QA-13: jede Seite fuehrt ihr eigenes Sprachset --------------------------
                // Operator-Anweisung 16.11.2026: „Sprachen die tvst nicht unterstuetzt, nicht mehr in
                // die Kette fuer tvst. Fuer subdl gilt ein anderes sprachset."
                // UP-40: die Sprachtafel wird in der KETTE geprueft, nicht mehr in der Paar-Frage.
                // SR-15: die Kette fragt nicht mehr den HTTP-Client beim Namen, sondern die QUELLE über
                // ihre Sprachauskunft — je Adresse ihre eigene, weil der Schlüssel aus dem Anbieter kommt.
                Check("QA-13: both site families gate the chain by their OWN language table",
                    uploadSource.Contains("Sources.SourceLanguages.NimmtSprache(", StringComparison.Ordinal)
                    && uploadSource.Contains("SourceOrder.KeyOf(Configuration.SubtitleProvider.TvSubtitles), plan.Lang", StringComparison.Ordinal)
                    && uploadSource.Contains("SourceOrder.KeyOf(Configuration.SubtitleProvider.TvSubtitles), lang", StringComparison.Ordinal)
                    && uploadSource.Contains("SourceOrder.KeyOf(Configuration.SubtitleProvider.MovieSubtitles), lang", StringComparison.Ordinal)
                    // UP-10: die Sprachbruecke der Seite wird seit 12.3.8.88 fuer den DATEINAMEN gefragt,
                    // nie fuer das Tor — das Tor fragt NimmtSprache (Zeilen oben). Der Name je Quelle ist
                    // damit der zweite, eigene Beleg.
                    && uploadSource.Contains("SourceFileName(quelle,", StringComparison.Ordinal));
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

                // ---- QA-01: erledigte Eintraege enden VOR dem ffmpeg-Durchgang ---------------
                // Operator-Anweisung 16.11.2026: „Das kann man doch sofort skippen, ohne weitere Pruefung."
                int iSettle = uploadSource.IndexOf("summary.SettledItems++", StringComparison.Ordinal);
                // UP-03: der ffmpeg-Durchlauf steht jetzt hinter dem Vorlauf (`vorlauf.TakeOrExtractAsync`),
                // die Extraktion selbst liegt in ExtractionLookahead/FfmpegTools. Der Anker im Lauf ist
                // also der Aufruf, nicht mehr der Methodenname.
                int iExtract = uploadSource.IndexOf("await vorlauf", StringComparison.Ordinal);
                Check("QA-01: the settled-item exit stands BEFORE the one ffmpeg pass over all streams",
                    iSettle > 0 && iExtract > 0 && iSettle < iExtract,
                    "SettledItems@" + iSettle + " ExtractAll@" + iExtract);
                Check("SR-27: the settled exit asks the POSITION level, once per switched-on source",
                    uploadSource.Contains("bool settledPositions = textPositions.Count > 0", StringComparison.Ordinal)
                    && uploadSource.Contains("quellen.All(quelle => Registry.OpenPositionsFor(mediaHash, quelle, textPositions).Count == 0)", StringComparison.Ordinal));
                Check("SR-27: the pair level is gone from this gate — no pair question, no source-blind terminal list",
                    !uploadSource.Contains("bool settledPairs", StringComparison.Ordinal)
                    && !uploadSource.Contains("if (settledPairs && Registry.ArePositionsTerminal(mediaHash, textPositions))", StringComparison.Ordinal));
                Check("QA-01: a switch change re-opens the item (the pair question reads the per-source switches)",
                    uploadSource.Contains("item settled before extraction", StringComparison.Ordinal)
                    && uploadSource.Contains("public int SettledItems { get; set; }", StringComparison.Ordinal)
                    // ST-45: die Paar-Frage liest die Schalter je Quelle aus der Registry, nicht aus
                    // zwei benannten Zeilen.
                    && uploadSource.Contains("switchedOn: SourceAllowed,", StringComparison.Ordinal)
                    && uploadSource.Contains("bool AnyUploadSourceStillWants(", StringComparison.Ordinal));

                // ---- QA-04: ein bekanntes Item wird aufgefrischt, nicht eingefroren ----------------
                string verteilerQuelle = await File.ReadAllTextAsync(Path.Combine(
                    root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeEventDispatcher.cs")).ConfigureAwait(false);
                Check("QA-04: an item already in the queue gets the seeder's fresh source list",
                    verteilerQuelle.Contains("var vorhanden = queue.First(x => string.Equals(x.ItemId, c.ItemId, StringComparison.OrdinalIgnoreCase));", StringComparison.Ordinal)
                    && verteilerQuelle.Contains("vorhanden.Sources = c.Sources;", StringComparison.Ordinal));
                Check("QA-04: and an empty answer does not wipe a known one",
                    verteilerQuelle.Contains("if (c.Sources != null && c.Sources.Count > 0)", StringComparison.Ordinal));

                // ---- QA-10: auch die Download-Zeile nennt die Quelle -------------------------------
                Check("QA-10: a saved download names the source it came from",
                    downloadSource.Contains("\"[Sub Scribe-D] SAVED {Source} {Path}", StringComparison.Ordinal)
                    && downloadSource.Contains("Api.Endpoints.Provenance.Name(cand.Provider)", StringComparison.Ordinal));
                Check("QA-10: the saved HI copy names it too",
                    downloadSource.Split("SAVED {Source} HI", StringSplitOptions.None).Length - 1 == 2
                    && downloadSource.Contains("Api.Endpoints.Provenance.Name(hi.Provider)", StringComparison.Ordinal));

                // ---- QA-10: die Log-Zeile nennt die Quelle, und das Plugin heisst nicht SubDL ------
                string uploadResultSource = await File.ReadAllTextAsync(Path.Combine(
                    root, "Jellyfin.Plugin.SubdlSync", "Api", "UploadResult.cs")).ConfigureAwait(false);
                Check("QA-10: an upload line names the source that answered",
                    uploadSource.Contains("QuellName(result)", StringComparison.Ordinal)
                    && uploadSource.Contains("jeQuelle[i].Source = zustaendig[i];", StringComparison.Ordinal)
                    && uploadResultSource.Contains("public Configuration.SubtitleProvider? Source { get; set; }", StringComparison.Ordinal));
                Check("QA-10: no log prefix still says SubDL",
                    !uploadSource.Contains("\"[SubDL", StringComparison.Ordinal)
                    && !downloadSource.Contains("\"[SubDL", StringComparison.Ordinal)
                    && !seederSource.Contains("\"[SubDL", StringComparison.Ordinal)
                    && uploadSource.Contains("\"[Sub Scribe] UPLOADED", StringComparison.Ordinal));
                Check("QA-10: an unknown source is named as unknown, not guessed",
                    uploadSource.Contains("\"no source answered\"", StringComparison.Ordinal));

                // ---- QA-04: die Quellen je Item ueberleben den Neustart --------------------------
                Check("QA-04: the queued item itself names the sources that queued it",
                    seederSource.Contains("public List<string> Sources { get; set; } = new();", StringComparison.Ordinal)
                    && seederSource.Contains("eintrag.Sources = todoQuellen.Select(quelle => quelle.ToString()).ToList();", StringComparison.Ordinal));
                Check("QA-04: the per-source queue is rebuilt from the stored queue, not from the last scan",
                    verteilerQuelle.Contains("RebuildUploadBySource();", StringComparison.Ordinal)
                    && verteilerQuelle.Split("RebuildUploadBySource();").Length - 1 == 2
                    && !verteilerQuelle.Contains("_uploadBySource = snapshot.UploadBySource;", StringComparison.Ordinal));
                Check("QA-04: an item without a source note falls back to all sources instead of guessing",
                    verteilerQuelle.Contains("if (item.Sources == null || item.Sources.Count == 0 || string.IsNullOrEmpty(item.ItemId))", StringComparison.Ordinal)
                    && verteilerQuelle.Contains("Enum.TryParse<Configuration.SubtitleProvider>(name, out var quelle)", StringComparison.Ordinal));

                // ---- QA-11: der Rhythmus haengt hinter der gezogenen Datei -------------------------
                Check("QA-11/RS-02: der Takt haengt am Abruf, nicht am Ablegen — kein Nachlauf mehr",
                    downloadSource.Split("TransferPauseMsLessFit()").Length - 1 == 0
                    && downloadSource.Split("await _limiter.WaitForTransferSlotAsync(ct)").Length - 1 == 1
                    && downloadSource.Contains("if (rawAttempt.Bytes is { Length: >= 100 })", StringComparison.Ordinal));
                // ST-26: der regulaere Abruf ist der Aufruf von FetchArchiveAsync (dort steht der
                // Auftrag an die Engine) — gemessen wird die Stelle, an der er im Lauf steht.
                int abrufStelle594 = downloadSource.IndexOf("await FetchArchiveAsync(caps, cand, ct", StringComparison.Ordinal);
                string vorDemAbruf594 = abrufStelle594 > 400
                    ? downloadSource.Substring(0, abrufStelle594)
                    : string.Empty;
                Check("QA-11/RS-02: der Slot steht VOR dem Abruf",
                    vorDemAbruf594.Contains("await _limiter.WaitForTransferSlotAsync(ct)", StringComparison.Ordinal));
                int dryStelle = downloadSource.IndexOf("DRY-RUN HI", StringComparison.Ordinal);
                Check("QA-11: a dry run transfers nothing and therefore waits for nothing",
                    dryStelle > 0
                    && !downloadSource.Substring(Math.Max(0, dryStelle - 200), 400).Contains("WaitForTransferSlotAsync", StringComparison.Ordinal)
                    && !downloadSource.Substring(dryStelle - 800, 800).Contains("TransferPauseMsLessFit", StringComparison.Ordinal)
                    && !downloadSource.Substring(dryStelle, 800).Contains("TransferPauseMsLessFit", StringComparison.Ordinal));

                // ---- RS-03: der API-Takt gilt je echtem Aufruf je Host --------------------------------
                string registratorQuelle547 = await File.ReadAllTextAsync(Path.Combine(
                    root, "Jellyfin.Plugin.SubdlSync", "PluginServiceRegistrator.cs")).ConfigureAwait(false);
                string pacerQuelle = await File.ReadAllTextAsync(Path.Combine(
                    root, "Jellyfin.Plugin.SubdlSync", "Api", "ExternalApiPacer.cs")).ConfigureAwait(false);
                string handlerQuelle = await File.ReadAllTextAsync(Path.Combine(
                    root, "Jellyfin.Plugin.SubdlSync", "Api", "PacingHandler.cs")).ConfigureAwait(false);
                Check("RS-03: the API pause sits in every HTTP chain, inside the retry handler",
                    registratorQuelle547.Split("new Api.PacingHandler(").Length - 1 == 2,
                    (registratorQuelle547.Split("new Api.PacingHandler(").Length - 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + " Kette(n)");
                Check("RS-03: the pause defaults to half a second and is waited BEFORE every real call per host",
                    pacerQuelle.Contains("public const int DefaultPauseMs = 500;", StringComparison.Ordinal)
                    && pacerQuelle.Contains("await Task.Delay(warten, ct).ConfigureAwait(false);", StringComparison.Ordinal)
                    && handlerQuelle.Contains("await ExternalApiPacer.WaitForApiSlotAsync(host, cancellationToken)", StringComparison.Ordinal)
                    && handlerQuelle.IndexOf("await ExternalApiPacer.WaitForApiSlotAsync", StringComparison.Ordinal)
                       < handlerQuelle.IndexOf("await base.SendAsync", StringComparison.Ordinal));
                Check("RS-03: a pause of zero is honoured — the pause can be switched off",
                    pacerQuelle.Contains("if (ms <= 0)", StringComparison.Ordinal)
                    && pacerQuelle.Contains("Volatile.Write(ref _pauseMs, ms < 0 ? 0 : ms);", StringComparison.Ordinal));
                Check("QA-11/UP-39/RS-02: the rhythm follows a REAL transfer of THIS track, not a processed file",
                    uploadSource.Contains("bool dieseSpurHochgeladen = false;", StringComparison.Ordinal)
                    && uploadSource.Contains("dieseSpurHochgeladen = true;", StringComparison.Ordinal)
                    && uploadSource.Split("await Task.Delay(_limiter.TransferPauseMs(), runCt)").Length - 1 == 0
                    && uploadSource.Contains("if (jeQuelle.Any(r => r.Ok))", StringComparison.Ordinal));
                Check("QA-11: the download search no longer pauses before the call",
                    !downloadSource.Contains("await _limiter.PauseAsync(ct).ConfigureAwait(false);", StringComparison.Ordinal));

                // ---- QA-04: eine Queue je Quelle -------------------------------------------------
                Check("QA-04: the seeder keeps one queue per source",
                    seederSource.Contains("public Dictionary<Configuration.SubtitleProvider, HashSet<string>> UploadBySource", StringComparison.Ordinal)
                    && seederSource.Contains("UploadTodoSources(item, mediaPath, config)", StringComparison.Ordinal)
                    && seederSource.Contains("menge.Add(qi.ItemId);", StringComparison.Ordinal));
                Check("QA-04: the run narrows its sources to the ones that queued the item",
                    uploadSource.Contains("public Dictionary<Configuration.SubtitleProvider, HashSet<string>>? QueueFilterBySource", StringComparison.Ordinal)
                    && uploadSource.Contains("private HashSet<Configuration.SubtitleProvider>? _queuedSourcesForItem;", StringComparison.Ordinal)
                    // UP-40: die Queue wirkt in der Kette (Quellenauswahl), nicht mehr in der Paar-Frage.
                    && uploadSource.Contains(".Where(QueuedForSource)", StringComparison.Ordinal));
                Check("QA-04: without a per-source queue nothing is narrowed away",
                    uploadSource.Contains("_queuedSourcesForItem == null || _queuedSourcesForItem.Contains(quelle)", StringComparison.Ordinal));
                Check("QA-04: the scan line names the queue per source instead of one bare number",
                    seederSource.Contains("PerSourceSummary(snapshot)", StringComparison.Ordinal));

                // ---- QA-09: der Store wird auf JEDEM Weg angehaengt, auf dem ein Kontext entsteht --
                // Am 16.11.2026 haengte nur RecreateDbContext an, der normale Start nicht — der Store
                // war leer, waehrend 42 von 42 TMDb-Fragen eines Zyklus Wiederholungen waren. Der
                // Prueflauf deckte den Store ab, nicht seine Verdrahtung; das holt dieser Check nach.
                string pluginQuelle = await File.ReadAllTextAsync(Path.Combine(
                    root, "Jellyfin.Plugin.SubdlSync", "Plugin.cs")).ConfigureAwait(false);
                // ST-17: die Anhaenge stehen jetzt in einem Helfer, den beide Startwege rufen. Der Check
                // zaehlt deshalb die Aufrufe des Helfers und prueft, dass der Store darin haengt.
                Check("QA-09: the TMDb store is attached where the shared context is created",
                    pluginQuelle.Split("AttachStores(_sharedDbContext.Context, logger, DataFolderPath, Configuration.LogMode);").Length - 1 == 2
                    && pluginQuelle.Contains("TmdbAnswerStore.Attach(db);", StringComparison.Ordinal),
                    (pluginQuelle.Split("AttachStores(_sharedDbContext.Context, logger, DataFolderPath, Configuration.LogMode);").Length - 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + " Stelle(n)");
                string storeQuelle = await File.ReadAllTextAsync(Path.Combine(
                    root, "Jellyfin.Plugin.SubdlSync", "Registry", "TmdbAnswerStore.cs")).ConfigureAwait(false);
                Check("QA-09: and the store fetches a missing context itself instead of silently staying in memory",
                    storeQuelle.Contains("Plugin.Instance?.SharedDbContext?.Context", StringComparison.Ordinal));

                // ---- QA-07: die Medienart am Dateikopf kommt vom Item, nicht aus dem Raten --------
                Check("QA-07: the head of the run reads the media kind from the item",
                    uploadSource.Contains("bool? medienart = item switch", StringComparison.Ordinal)
                    && uploadSource.Contains("Episode => true,", StringComparison.Ordinal)
                    && uploadSource.Contains("Movie => false,", StringComparison.Ordinal)
                    && uploadSource.Contains("var quellen = UploadSources(medienart);", StringComparison.Ordinal));
                Check("QA-07: an unknown kind keeps the cautious reading of TM-14",
                    uploadSource.Contains("_ => (bool?)null,", StringComparison.Ordinal)
                    && uploadSource.Split("UploadSources(isSeries: null)").Length - 1 == 1);

                // ---- QA-01/UP-40: die Lage „alles verworfen" faengt das Erledigt-Tor ab -------------
                // Operator-Anweisung 06.12.2026: der zweite Ausstieg fiel weg, weil eine verworfene Spur
                // fuer jede Quelle ein Endzustand ist — das Tor davor fragt genau das.
                int i541 = uploadSource.IndexOf("item settled before extraction", StringComparison.Ordinal);
                Check("QA-01: a file whose text streams were all rejected ends before the ffmpeg pass",
                    i541 > 0 && iExtract > 0 && i541 < iExtract
                    && !uploadSource.Contains("every text stream was rejected earlier", StringComparison.Ordinal));
                Check("QA-01: it says why in one line per file, and the second exit is gone",
                    uploadSource.Contains("SKIP {File} — item settled before extraction", StringComparison.Ordinal)
                    && uploadSource.Contains("summary.SettledItems++;", StringComparison.Ordinal)
                    && !uploadSource.Contains("bool nochEinPaarOffen", StringComparison.Ordinal));

                // ---- QA-13: die Queue fragt den Store je Paar, je Quelle ----------------------
                // Operator-Anweisung 16.11.2026: „Prüfung bereits im seeder ob sprache / sub bereits als
                // hochgeladen markiert ist. Wenn ja skip. Prüfung für subdl und tvst, jeweils eine eigene queue"
                Check("QA-13: the queue keeps asking per source (TM-14) and no longer guesses a settled item",
                    seederSource.Contains("registry.ArePositionsTerminalFor(mediaHash", StringComparison.Ordinal)
                    && seederSource.Contains("registry.CountKnownPairsFor(mediaHash, quelle)", StringComparison.Ordinal)
                    && seederSource.Contains("UploadTodoFor(item, mediaPath, config, quelle,", StringComparison.Ordinal));
                Check("QA-13: the queue asks whether the site carries the language at all",
                    seederSource.Contains("Sources.SourceLanguages.NimmtSprache(", StringComparison.Ordinal)
                    && seederSource.Contains("SourceOrder.KeyOf(quelle), mapped", StringComparison.Ordinal)
                    && !seederSource.Contains("Api.TvSubtitlesClient.SiteLanguage(", StringComparison.Ordinal)
                    && !seederSource.Contains("Api.MovieSubtitlesClient.SiteLanguage(", StringComparison.Ordinal)
                    && seederSource.Contains("source does not carry any of the tagged languages", StringComparison.Ordinal));
                Check("QA-13: an untagged stream keeps the item queued",
                    seederSource.Contains("bool anyUntagged = textStreams.Any(s => string.IsNullOrWhiteSpace(s.Language));", StringComparison.Ordinal)
                    && seederSource.Contains("if (!anyUntagged && !anyCarried)", StringComparison.Ordinal));

                // Anlegen hoechstens einmal je Medium und Lauf: derselbe Fehlschlag wird NICHT wiederholt.
                var zweiterVersuch = await seiteKaputt
                    .FindOrCreateAsync("Beispielserie Test", 2026, 3, "aaaa000000000006", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                Check("ein Fehlschlag legt nicht bei jeder Folge erneut an (TM-15)",
                    zweiterVersuch.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.Unclear
                    && zweiterVersuch.TitleId is null
                    && handlerKaputt.Posts == 1,
                    "state=" + zweiterVersuch.State + " posts=" + handlerKaputt.Posts);

                // (e) Trockenlauf: nichts anlegen, nichts schreiben.
                var handlerTrocken = new TvstSiteHandler(512, "The Sample");
                var seiteTrocken = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerTrocken)));
                var trocken = await seiteTrocken
                    .FindOrCreateAsync("Beispielserie Test", 2026, 3, "aaaa000000000007", dryRun: true, CancellationToken.None)
                    .ConfigureAwait(false);
                Check("der Trockenlauf legt nichts an und entscheidet nichts (TM-15)",
                    trocken.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.NotAskable
                    && trocken.TitleId is null
                    && handlerTrocken.Posts == 0,
                    "state=" + trocken.State + " posts=" + handlerTrocken.Posts);

                // (f) Unklare Seite: einmal nachfragen, dann NICHT schreiben und tvst ueberspringen.
                var handlerLeer = new TvstSiteHandler(512, "The Sample") { EmptyList = true };
                var seiteLeer = new TvstShowLookup(new TvSubtitlesClient(new HttpClient(handlerLeer)));
                var leer = await seiteLeer
                    .FindOrCreateAsync("Beispielserie Test", 2026, 3, "aaaa000000000008", dryRun: false, CancellationToken.None)
                    .ConfigureAwait(false);
                Check("eine unklare Serienliste wird nicht als Abwesenheit gelesen (TM-15)",
                    leer.State == Jellyfin.Plugin.SubScribe.Sources.SourceTitleState.Unclear && leer.TitleId is null
                    && handlerLeer.Posts == 0,
                    "state=" + leer.State + " gets=" + handlerLeer.Gets);

                // (g) Der Endpunkt mit Nummer im Ticket: die Serienliste wird gar nicht erst geholt.
                var handlerEndpunkt = new TvstSiteHandler(512, "The Sample");
                var endpunkt = new TvSubtitlesUploadEndpoint(
                    new TvSubtitlesClient(new HttpClient(handlerEndpunkt)), dryRun: false);
                var antwort = await endpunkt.SendAsync(
                        new UploadTicket(
                            "Ein Name, den die Seite NICHT fuehrt", "tt1442464", "1422", 2, 24, "de",
                            "folge.srt", Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:03,000\nSatz.\n"),
                            "WEB", "The.Sample.S02E24", false, false, false, TvstShowId: 512),
                        CancellationToken.None)
                    .ConfigureAwait(false);
                // Die EINE Serienliste danach ist die Ruecklesung der eigenen Upload-Id (TM-12) — sie
                // kommt NACH dem Upload. Vor dem Upload wird nicht gesucht: die Nummer steht im Ticket,
                // obwohl der Name im Ticket eine Schreibweise ist, die die Seite nicht fuehrt.
                Check("mit TvstShowId im Ticket sucht der Endpunkt vor dem Upload nicht (TM-15)",
                    antwort.Ok && handlerEndpunkt.Uploads == 1
                    && handlerEndpunkt.Order.FirstOrDefault() == "UPLOAD"
                    && handlerEndpunkt.Order.Count(x => x == "UPLOAD") == 1
                    && handlerEndpunkt.LastUploadBody!.Contains("tvshow\"\r\n\r\n512", StringComparison.Ordinal),
                    "ok=" + antwort.Ok + " folge=" + string.Join(",", handlerEndpunkt.Order));

                // Die Kette selbst: kein Dateiname mehr als Serienname, die Nummer geht ins Ticket.
                Check("die Upload-Kette loest ueber TMDb und den Store auf, nicht ueber den Dateinamen (TM-15)",
                    uploadSource.Contains("var series = await _tmdb.SeriesInfoAsync(tmdbId!, ct)", StringComparison.Ordinal)
                    // SR-14: die Nummer kommt aus dem Bestand, das Anlegen ist ein Feld des Auftrags.
                    && uploadSource.Contains("Registry.GetMedia(mediaHash!)?.TvstShowId", StringComparison.Ordinal)
                    && uploadSource.Contains("MediaId = bekannteSerienId,", StringComparison.Ordinal)
                    && uploadSource.Contains("Registry.SetTvstShowId(mediaHash, mediaPath, serienNummer)", StringComparison.Ordinal)
                    // SR-14: auch der Behaelter-Weg fragt den Nachschlageweg nicht mehr — die Nummer
                    // steht im Auftrag, die Titel-Frage faehrt im Versand (SeasonPackCoordinator).
                    && !uploadSource.Contains("ResolveForMediaAsync(", StringComparison.Ordinal)
                    && uploadSource.Contains("Registry.TvstShowIdAtPath(mediaPath)", StringComparison.Ordinal)
                    // der alte Weg (Serienname aus dem Dateinamen) steht im tvst-Zweig nicht mehr
                    && !uploadSource.Contains(
                        "var parsed = Pipeline.MediaNameParser.Parse(Path.GetFileNameWithoutExtension(releaseName))",
                        StringComparison.Ordinal));

                // SR-46: Serien tragen ihr Jahr in den SubDL-Suchweg.
                Check("Serien tragen ihr Jahr in den SubDL-Suchweg (SR-46/SR-46_T4)",
                    downloadSource.Contains("int? suchJahr = MediaNameParser.Parse(mediaPath).Year", StringComparison.Ordinal)
                    && downloadSource.Contains("(item as Episode)?.Series?.ProductionYear", StringComparison.Ordinal)
                    && downloadSource.Contains("SearchRequestFor(", StringComparison.Ordinal));

                // SR-46: eine falsch gemerkte tvst-Seriennummer wird geloescht, bevor sie fuehrt.
                Check("gespeicherte tvst-Seriennummer wird gegen die Jahresliste geprueft und bei Nicht-Passung geloescht (SR-46/SR-46_T5)",
                    uploadSource.Contains("VerifiedTvstShowIdAsync(", StringComparison.Ordinal)
                    && uploadSource.Contains("Registry.ClearTvstShowId(mediaHash, mediaPath)", StringComparison.Ordinal)
                    && uploadSource.Contains("_tvstClient.ShowYearsAsync(ct)", StringComparison.Ordinal),
                    "verified=" + uploadSource.Contains("VerifiedTvstShowIdAsync(", StringComparison.Ordinal)
                    + " clear=" + uploadSource.Contains("Registry.ClearTvstShowId(mediaHash, mediaPath)", StringComparison.Ordinal)
                    + " years=" + uploadSource.Contains("_tvstClient.ShowYearsAsync(ct)", StringComparison.Ordinal));

            // (h) Die Migration selbst: eine Datei aus Schema 12 (media ohne TvstShowId) wird beim
            // Oeffnen um die Spalte erweitert, der Bestand bleibt lesbar.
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
                    // Jede Spalte, die das Modell NICHT nullen kann, bekommt einen Wert — sonst
                    // scheitert schon das Lesen des Bestands, und die Pruefung misse die Migration.
                    + "INSERT INTO media (Id, Path, JellyfinItemId, ImdbId, TmdbId, SdId, IsSeries, Season, "
                    + "Episode, LanguagesAvailable, SubtitlesUploadedAt, LastSearchUtc, LastSearchLanguages, "
                    + "LastSeen) VALUES ('aaaa000000000009', '/data/serien/folge.mkv', 'jf-1', 'tt1442464', "
                    + "'1422', NULL, 1, 2, 24, 'DE', NULL, NULL, NULL, '2026-11-15T00:00:00');";
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            using (var legacyDb = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(legacyDir, null))
            {
                var bestand = legacyDb.Files.FindById("aaaa000000000009");
                // Der Wert wird VOR dem Schreiben festgehalten: EF haelt eine Zeile im Kontext und
                // liefert beim zweiten Lesen DIESELBE Instanz — die nach dem Patch "512" traegt.
                string? vorherTvst = bestand?.TvstShowId;
                legacyDb.EnsureFile("aaaa000000000009", patch: m => m.TvstShowId = "512");
                var nachher = legacyDb.Files.FindById("aaaa000000000009");
                Check("Schema 12 -> 14: die Spalte wird beim Start nachgezogen, der Bestand bleibt gueltig (TM-15)",
                    bestand is { ImdbId: "tt1442464", TmdbId: "1422" }
                    && vorherTvst is null
                    && nachher?.TvstShowId == "512"
                    // TM-14: der Marker ist inzwischen 14 — die Datei wird auf den Stand DIESES Builds
                    // gehoben, und der Bestand muss das aushalten.
                    && legacyDb.Meta.FindById("db")?.SchemaVersion == 25,
                    "bestand=" + (bestand?.ImdbId ?? "-") + "/" + (bestand?.TmdbId ?? "-")
                    + "/tvst=" + (vorherTvst ?? "<null>")
                    + " nachher=" + (nachher?.TvstShowId ?? "-")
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
                // liegen gebliebene Datei: kein Grund, die Suite rot zu machen
            }
        }

        // ---- 21. TM-14: eine leere erste Quelle beendet den Vorgang nicht mehr ---------------
        // Gemessen 15.11.2026 (Probelauf jf-test, DownloadLanguages=DE): 27 Zeilen
        // "no candidates on SubDL for [DE]" und KEINE tvst-Zeile, obwohl der tvst-Schalter an war —
        // der Ausstieg bei leerer SubDL-Antwort stand VOR der Stelle, die die zweite Quelle fragte.
        // Und die Frage lautet nicht "zwei Quellen", sondern "alle Quellen, deren Schalter an ist"
        // (Nutzerergaenzung 15.11.2026: "Dritte bis n quelle sind ebenfalls denkbar").
        var alleAnbieter = Enum.GetValues<SubtitleProvider>().ToList();

        // (a) TM-14 (Operator-Klarstellung 15.11.2026: „Seperate into subdl and tvst. Tvst is splitted
        // into tvst and moviesub itself"): die Reihenfolge ordnet ZWEI Quellen — SubDL und die tvst-
        // Familie. Die Familie erscheint in jeder Medienart mit der Adresse, die sie fuehrt: Serie
        // tvsubtitles.net, Film moviesubtitles.org. Deshalb steht in jeder Liste genau ZWEI Eintraege,
        // und die Einstellung hat weiterhin zwei Werte (keine dritte Position).
        var tvstZuerstSerie = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: true);
        var tvstZuerstFilm = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: false);
        var subdlZuerstSerie = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.SubdlFirst, isSeries: true);
        var subdlZuerstFilm = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.SubdlFirst, isSeries: false);
        Check("the query order names the family's page for the medium plus SubDL — the family leads in BOTH media (TM-14)",
            tvstZuerstSerie.SequenceEqual(new[] { SubtitleProvider.TvSubtitles, SubtitleProvider.Subdl })
            && tvstZuerstFilm.SequenceEqual(new[] { SubtitleProvider.MovieSubtitles, SubtitleProvider.Subdl })
            && subdlZuerstSerie.SequenceEqual(new[] { SubtitleProvider.Subdl, SubtitleProvider.TvSubtitles })
            && subdlZuerstFilm.SequenceEqual(new[] { SubtitleProvider.Subdl, SubtitleProvider.MovieSubtitles })
            && Enum.GetValues<PluginConfiguration.DownloadSourceOrder>().Length == 2
            && SourceOrder.FamilyFirst(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst)
            && !SourceOrder.FamilyFirst(PluginConfiguration.DownloadSourceOrder.SubdlFirst)
            && SourceOrder.FamilyPage(true) == SubtitleProvider.TvSubtitles
            && SourceOrder.FamilyPage(false) == SubtitleProvider.MovieSubtitles,
            "serie/tvst=" + string.Join(",", tvstZuerstSerie) + " | film/tvst=" + string.Join(",", tvstZuerstFilm));

        // Die Anzahl der befragten Quellen ist die Anzahl der freigeschalteten — nachgebaut aus genau
        // den Bausteinen, die der Lauf benutzt. Eine fest verdrahtete Zwei faellt hier auf, sobald das
        // Enum eine dritte Quelle bekommt.
        var beideAn = Conf(c => { c.DownloadEnabled = true; c.TvSubtitlesDownloadEnabled = true; });
        var nurSubdl = Conf(c =>
        {
            c.DownloadEnabled = true;
            c.TvSubtitlesDownloadEnabled = false;
            c.MovieSubtitlesDownloadEnabled = false; // TM-14: die dritte Quelle ist im null-Fall an
        });
        // TM-14: gefragt wird je Medienart — die Adresse der Familie, die diese Art fuehrt, und SubDL.
        // Die Zahl der befragten Quellen ist damit ZWEI, unabhaengig davon, wie viele Adressen das Enum
        // fuehrt: die Familie ist eine Quelle.
        var freigeschaltetSerie = SourceOrder.ForMedia(beideAn.DownloadOrder, isSeries: true).Where(beideAn.IsDownloadEnabled).ToList();
        var freigeschaltetFilm = SourceOrder.ForMedia(beideAn.DownloadOrder, isSeries: false).Where(beideAn.IsDownloadEnabled).ToList();
        Check("per medium exactly two sources are asked — SubDL and the family's page for that medium (TM-14/TM-14)",
            freigeschaltetSerie.SequenceEqual(new[] { SubtitleProvider.TvSubtitles, SubtitleProvider.Subdl })
            && freigeschaltetFilm.SequenceEqual(new[] { SubtitleProvider.MovieSubtitles, SubtitleProvider.Subdl })
            && SourceOrder.ForMedia(nurSubdl.DownloadOrder, isSeries: true).Where(nurSubdl.IsDownloadEnabled).Single() == SubtitleProvider.Subdl
            && SourceOrder.ForMedia(nurSubdl.DownloadOrder, isSeries: false).Where(nurSubdl.IsDownloadEnabled).Single() == SubtitleProvider.Subdl,
            "serie=" + string.Join(",", freigeschaltetSerie) + " film=" + string.Join(",", freigeschaltetFilm));

        // (a) DIE AUFRUFREIHENFOLGE, nicht nur die Rangfolge (Nutzerkorrektur 15.11.2026: „Suchen
        // engines werden der Reihenfolge nach befragt. Zur zeit sind es 2"): bis hierher lief die
        // SubDL-Suche als fester Block zuerst, und die Einstellung entschied nur ueber den Rang. Der
        // Ablauf wird deshalb aus DENSELBEN Bausteinen nachgebaut, die der Lauf benutzt — die
        // eingestellte Reihenfolge aus SourceOrder.ForOrder und die Frage „ist das die Hauptsuche?"
        // ueber SourceOrder.MainSearch, also genau die Konstante, auf die die Pipeline verzweigt.
        static List<string> Ablauf(PluginConfiguration.DownloadSourceOrder order) =>
            SourceOrder.ForMedia(order, isSeries: true)
                .Select(p => p == SourceOrder.MainSearch ? "main-search" : "endpoint:" + Provenance.Name(p))
                .ToList();

        var ablaufTvst = Ablauf(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst);
        var ablaufSubdl = Ablauf(PluginConfiguration.DownloadSourceOrder.SubdlFirst);
        // TM-14: bei einem FILM fuehrt dieselbe Einstellung die Film-Adresse der Familie an — genau die
        // Luecke, die TM-14 offen liess (tvst war fuer Filme nie zustaendig, also fuehrte immer SubDL).
        var ablaufFilmTvst = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: false)
            .Select(p => p == SourceOrder.MainSearch ? "main-search" : "endpoint:" + Provenance.Name(p))
            .ToList();
        Check("tvst-first puts the family's FILM page before the SubDL search too (TM-14)",
            ablaufFilmTvst[0] == "endpoint:moviesubtitles"
            && ablaufFilmTvst.IndexOf("endpoint:moviesubtitles") < ablaufFilmTvst.IndexOf("main-search"),
            string.Join(" > ", ablaufFilmTvst));
        Check("tvst-first asks tvsubtitles BEFORE the SubDL search, subdl-first after it (TM-14)",
            ablaufTvst[0] == "endpoint:tvsubtitles"
            && ablaufTvst.IndexOf("endpoint:tvsubtitles") < ablaufTvst.IndexOf("main-search")
            && ablaufSubdl[0] == "main-search"
            && ablaufSubdl.IndexOf("main-search") < ablaufSubdl.IndexOf("endpoint:tvsubtitles"),
            "tvst-first=" + string.Join(" > ", ablaufTvst) + " | subdl-first=" + string.Join(" > ", ablaufSubdl));

        // Dieselbe Aussage am Quelltext: die SubDL-Suche steht NICHT mehr als eigener Block vor der
        // Schleife, sondern laeuft in der lokalen Funktion, die der Zweig „diese Quelle ist die
        // Hauptsuche" aufruft — also an der Stelle, die die Reihenfolge vorgibt. Der letzte Aufruf
        // von RunV2SearchAsync muss VOR der Schleife liegen, und es darf keinen danach geben.
        var mainSearchKopf = downloadSource.IndexOf("async Task<bool> RunMainSearchAsync()", StringComparison.Ordinal);
        var letzteSubdlSuche = downloadSource.LastIndexOf("await RunV2SearchAsync(", StringComparison.Ordinal);
        var schleife = downloadSource.IndexOf("foreach (var engine in quellenReihenfolge)", StringComparison.Ordinal);
        var hauptAufruf = downloadSource.IndexOf("hauptsucheLief = await RunMainSearchAsync().ConfigureAwait(false);", StringComparison.Ordinal);
        Check("the SubDL search runs where the order puts it — inside the ordered loop, not before it (TM-14)",
            mainSearchKopf > 0 && letzteSubdlSuche > mainSearchKopf && letzteSubdlSuche < schleife
            && mainSearchKopf < schleife && hauptAufruf > schleife
            // CF-23: der Zweig fragt die FAEHIGKEIT der Quelle, nicht ihren Namen.
            && downloadSource.Contains("if (caps.IsMainSearch)", StringComparison.Ordinal),
            "main-search head @" + mainSearchKopf + ", last call @" + letzteSubdlSuche
            + ", loop @" + schleife + ", ordered call @" + hauptAufruf);

        // (b) KEIN vorzeitiger Ausstieg: die Schleife fragt jede Quelle, und der Ausstieg „keine
        // Kandidaten" steht HINTER ihr. Im Rumpf gibt es kein `break` und keine Ausstiegszeile; die
        // beiden `continue` sind die dokumentierten Faelle (SubDL nicht konfiguriert, keine fehlende
        // Sprache) und ueberspringen eine Abfrage, nicht eine Quelle, die noch zu fragen waere.
        var schleifeEnde = downloadSource.IndexOf("// DL-28: search performed", StringComparison.Ordinal);
        var schleifenRumpf = schleife > 0 && schleifeEnde > schleife
            ? downloadSource.Substring(schleife, schleifeEnde - schleife)
            : string.Empty;
        Check("no source is skipped and nothing leaves the loop before the next one is asked (TM-14)",
            schleifenRumpf.Length > 0
            && schleifenRumpf.Contains("if (caps.IsMainSearch)", StringComparison.Ordinal)
            && schleifenRumpf.Contains("await ForeignCandidatesAsync(engine, title", StringComparison.Ordinal)
            && schleifenRumpf.Contains("gefragteQuellen.Add(key);", StringComparison.Ordinal)
            && !schleifenRumpf.Contains("break;", StringComparison.Ordinal)
            && !schleifenRumpf.Contains("no candidates for [{Langs}]", StringComparison.Ordinal)
            && !downloadSource.Substring(schleifeEnde).Contains("await ForeignCandidatesAsync(", StringComparison.Ordinal),
            "loop body " + schleifenRumpf.Length + " chars");

        // (d) ausgeschaltete Quelle: der Filter steht JE QUELLE in der Liste, die die Schleife abarbeitet.
        Check("a switched-off source is never asked — the loop runs over the switch-filtered order (TM-14)",
            downloadSource.Contains("Api.Endpoints.SourceOrder.Engines(_sources, _config, isSeries, OnlySources)", StringComparison.Ordinal)
            && downloadSource.Contains(".Where(engine => engine.Capabilities.DownloadEnabled)", StringComparison.Ordinal)
            && downloadSource.Contains("var quellenReihenfolge = DownloadQueryOrder(isSeries);", StringComparison.Ordinal)
            && downloadSource.Contains("foreach (var engine in quellenReihenfolge)", StringComparison.Ordinal)
            && !downloadSource.Contains("foreach (var quelle in zusatzQuellen)", StringComparison.Ordinal)
            && !downloadSource.Contains("Configuration.SubtitleProvider.TvSubtitles)", StringComparison.Ordinal),
            "the list is built from the order AND the switch of each source");

        // (a) leere erste Antwort: die Fragen stehen VOR dem Ausstieg — beide, nicht nur die zweite.
        var frageStelle = downloadSource.IndexOf("await ForeignCandidatesAsync(", StringComparison.Ordinal);
        var ausstieg = downloadSource.IndexOf("no candidates for [{Langs}]", StringComparison.Ordinal);
        Check("an empty first source no longer ends the item — the next sources are asked first (TM-14)",
            frageStelle > 0 && ausstieg > frageStelle && ausstieg > letzteSubdlSuche
            && downloadSource.Contains("if (candidates.Count == 0 && !fremdProSprache.Values.Any(", StringComparison.Ordinal),
            "asked @" + frageStelle + ", subdl search @" + letzteSubdlSuche + ", exit @" + ausstieg);

        // (b) beide leer: das bisherige Ergebnis bleibt, und die Zeile nennt die gefragten Quellen.
        Check("when every asked source is empty the old verdict stands, and the line names them (TM-14)",
            downloadSource.Contains("summary.NotAvailable += missing.Count;", StringComparison.Ordinal)
            && downloadSource.Contains("summary.SkippedNoCandidates++;", StringComparison.Ordinal)
            && downloadSource.Contains("asked: {Sources}", StringComparison.Ordinal)
            && downloadSource.Contains("Api.Endpoints.Provenance.Name", StringComparison.Ordinal)
            && !downloadSource.Contains("[Sub Scribe-D] {File} — no candidates on ", StringComparison.Ordinal));

        // (c) kein Doppelabruf: EIN Aufruf je Quelle und Sprache, die Schleife liest nur noch.
        var abrufe = System.Text.RegularExpressions.Regex.Matches(downloadSource, @"await ForeignCandidatesAsync\(").Count;
        Check("every source is asked ONCE per language — the language loop only reads the answer (TM-14)",
            abrufe == 1
            && downloadSource.Contains("foreach (bool variante in new[] { false, true })", StringComparison.Ordinal)
            && downloadSource.Contains("bisher.Add(cand);", StringComparison.Ordinal)
            && downloadSource.Contains("if (fremdProSprache.TryGetValue(lang, out var fremd) && fremd.Count > 0)", StringComparison.Ordinal),
            abrufe + " call site(s)");

        // Und der Abruf selbst hat die Zwei-Quellen-Annahme verloren: der Endpunkt kommt aus dem
        // Katalog, ueber denselben Helfer fuer Suche UND Abruf.
        Check("search and fetch resolve the endpoint of ANY source over the catalog (TM-14)",
            // CF-23: der Endpunkt wird ueber den Schluessel der Quelle aufgeloest.
            downloadSource.Contains("private Api.Endpoints.IDownloadEndpoint? EndpointFor(string key) =>", StringComparison.Ordinal)
            && downloadSource.Contains("var endpoint = EndpointFor(caps.Key);", StringComparison.Ordinal)
            && !downloadSource.Contains("_tvDownload", StringComparison.Ordinal));

        // ---- 22. TM-14: die dritte Quelle — Zuordnung nach Medienart, Download-Pfad -------------
        // Nutzerauftrag 15.11.2026: „Nur das series halt nach tv show und movies nach moviesubtitels
        // gehen. Als upload und download" und „Was was ist, Aufloesung per tmdb". Geprueft wird die
        // Zuordnung selbst (nicht ihre Absicht): welche Quelle fuer welche Medienart zustaendig ist, dass
        // die jeweils andere Seite NICHT gefragt wird, dass ein ausgeschalteter Schalter die Quelle aus
        // der Liste nimmt, dass die Reihenfolge erhalten bleibt — und dass der UPLOAD die neue Quelle
        // nicht kennt (Operator-Auflage: „Bevor wir falsche Sprachen hochladen, laden wir nix hoch.").

        // (a) Die Schalter der dritten Quelle: Download default AN, Upload default AUS (CF-13-Regel),
        // ein gespeichertes false bleibt AUS.
        Check("moviesubtitles: Download ist im ungesetzten Fall an, Upload aus — ein gesetztes false bleibt aus (TM-14)",
            Conf(c => { }).IsDownloadEnabled(SubtitleProvider.MovieSubtitles)
            && !Conf(c => { }).IsUploadEnabled(SubtitleProvider.MovieSubtitles)
            && !Conf(c => c.MovieSubtitlesDownloadEnabled = false).IsDownloadEnabled(SubtitleProvider.MovieSubtitles)
            && Conf(c => c.MovieSubtitlesDownloadEnabled = true).IsDownloadEnabled(SubtitleProvider.MovieSubtitles)
            && Conf(c => c.MovieSubtitlesUploadEnabled = true).IsUploadEnabled(SubtitleProvider.MovieSubtitles),
            "download-null=" + Conf(c => { }).IsDownloadEnabled(SubtitleProvider.MovieSubtitles)
            + " upload-null=" + Conf(c => { }).IsUploadEnabled(SubtitleProvider.MovieSubtitles));

        // (b) Die Zuordnung steht an EINER Stelle und ist eine Aussage ueber die Quelle: SubDL
        // unterscheidet nicht (beides), tvsubtitles.net nur Serien, moviesubtitles.org nur Filme.
        Check("die Medienart entscheidet je Quelle: SubDL beides, tvst nur Serien, msub nur Filme (TM-14)",
            SourceOrder.AppliesTo(SubtitleProvider.Subdl, isSeries: true)
            && SourceOrder.AppliesTo(SubtitleProvider.Subdl, isSeries: false)
            && SourceOrder.AppliesTo(SubtitleProvider.TvSubtitles, isSeries: true)
            && !SourceOrder.AppliesTo(SubtitleProvider.TvSubtitles, isSeries: false)
            && !SourceOrder.AppliesTo(SubtitleProvider.MovieSubtitles, isSeries: true)
            && SourceOrder.AppliesTo(SubtitleProvider.MovieSubtitles, isSeries: false));

        // (c) Eine SERIE fragt SubDL und tvsubtitles.net — und moviesubtitles.org NICHT, in keiner der
        // beiden Reihenfolgen.
        var serieTvstZuerst = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: true);
        var serieSubdlZuerst = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.SubdlFirst, isSeries: true);
        Check("eine Serie fragt tvst und SubDL, moviesubtitles nie (TM-14)",
            serieTvstZuerst.SequenceEqual(new[] { SubtitleProvider.TvSubtitles, SubtitleProvider.Subdl })
            && serieSubdlZuerst.SequenceEqual(new[] { SubtitleProvider.Subdl, SubtitleProvider.TvSubtitles })
            && !serieTvstZuerst.Contains(SubtitleProvider.MovieSubtitles)
            && !serieSubdlZuerst.Contains(SubtitleProvider.MovieSubtitles),
            "tvst-first=" + string.Join(",", serieTvstZuerst) + " subdl-first=" + string.Join(",", serieSubdlZuerst));

        // (d) Ein FILM fragt SubDL und moviesubtitles.org — und tvsubtitles.net NICHT. Die konfigurierte
        // Quelle fuehrt, soweit sie fuer diese Medienart ueberhaupt zustaendig ist: bei „tvst zuerst" ist
        // das fuer einen Film SubDL, weil tvst hier nicht anwendbar ist.
        var filmZuerst = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: false);
        var filmSubdlZuerst = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.SubdlFirst, isSeries: false);
        // TM-14 (Korrektur der Luecke aus TM-14): „tvst zuerst" wirkt jetzt AUCH bei Filmen — dann
        // fuehrt moviesubtitles.org. Vorher stand hier, ein Film frage in beiden Reihenfolgen SubDL
        // zuerst, weil tvst fuer Filme nie zustaendig ist; das war die Luecke, nicht die Absicht.
        Check("ein Film fragt moviesubtitles und SubDL — in der eingestellten Reihenfolge, tvsubtitles nie (TM-14)",
            filmZuerst.SequenceEqual(new[] { SubtitleProvider.MovieSubtitles, SubtitleProvider.Subdl })
            && filmSubdlZuerst.SequenceEqual(new[] { SubtitleProvider.Subdl, SubtitleProvider.MovieSubtitles })
            && !filmZuerst.Contains(SubtitleProvider.TvSubtitles)
            && !filmSubdlZuerst.Contains(SubtitleProvider.TvSubtitles),
            "tvst-first=" + string.Join(",", filmZuerst) + " subdl-first=" + string.Join(",", filmSubdlZuerst));

        // (e) Ein ausgeschalteter Schalter nimmt die Quelle aus der Liste — die andere Seite bleibt.
        var tvstAusCfg = Conf(c => c.TvSubtitlesDownloadEnabled = false);
        var msubAusCfg = Conf(c => c.MovieSubtitlesDownloadEnabled = false);
        Check("Schalter aus = nicht gefragt: tvst aus heisst nur SubDL fuer eine Serie, msub aus nur SubDL fuer einen Film (TM-14)",
            SourceOrder.ForMedia(tvstAusCfg.DownloadOrder, isSeries: true).Where(tvstAusCfg.IsDownloadEnabled).Single() == SubtitleProvider.Subdl
            && SourceOrder.ForMedia(msubAusCfg.DownloadOrder, isSeries: false).Where(msubAusCfg.IsDownloadEnabled).Single() == SubtitleProvider.Subdl,
            "serie=" + string.Join(",", SourceOrder.ForMedia(tvstAusCfg.DownloadOrder, true).Where(tvstAusCfg.IsDownloadEnabled))
            + " film=" + string.Join(",", SourceOrder.ForMedia(msubAusCfg.DownloadOrder, false).Where(msubAusCfg.IsDownloadEnabled)));

        // (f) Die Herkunft kennt die dritte Quelle: der Store-Wert laesst sich zuruecklesen, und eine
        // BEKANNTE Herkunft sperrt den Upload bei ALLEN Zielen (TM-12), die neue eingeschlossen.
        Check("moviesubtitles ist eine Herkunft wie die beiden anderen — bekannt sperrt ueberall (TM-14)",
            Provenance.Name(SubtitleProvider.MovieSubtitles) == "moviesubtitles"
            && Provenance.Parse("moviesubtitles") == SubtitleProvider.MovieSubtitles
            && Provenance.Parse("MovieSubtitles") == SubtitleProvider.MovieSubtitles
            && !Provenance.MayUpload("moviesubtitles")
            && !Provenance.MayUpload("moviesubtitles")
            && !Provenance.MayUpload("moviesubtitles")
            && Provenance.MayUpload(null)
            && Provenance.OriginBlockedReason("moviesubtitles")!.Contains("moviesubtitles", StringComparison.Ordinal));

        // (g) Operator-Auflage 15.11.2026 („Bevor wir falsche Sprachen hochladen, laden wir nix hoch."):
        // die neue Quelle steht NICHT in der Quellenliste des Uploads — auch nicht als toter Eintrag,
        // denn die Kette hat fuer „alles ausser SubDL" genau einen Zweig (tvst).
        // TM-14 (Etappe 2b): der Upload-Weg der Film-Adresse EXISTIERT jetzt. Er steht deshalb in der
        // Kette — aber nur fuer Filme, und nur wenn sein Schalter an ist (Vorgabe: aus). Fuer Serien bleibt
        // er draussen: die Medienart schneidet ihn heraus, nicht eine Fallunterscheidung im Code.
        var uploadKetteSerie = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: true)
            .Where(SubtitleEndpointCatalog.HasUploadPath)
            .ToList();
        var uploadKetteFilm = SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: false)
            .Where(SubtitleEndpointCatalog.HasUploadPath)
            .ToList();
        Check("the film address HAS an upload path and stands in the chain for films — and only there (TM-14)",
            SubtitleEndpointCatalog.HasUploadPath(SubtitleProvider.MovieSubtitles)
            && SubtitleEndpointCatalog.HasUploadPath(SubtitleProvider.Subdl)
            && SubtitleEndpointCatalog.HasUploadPath(SubtitleProvider.TvSubtitles)
            && uploadKetteSerie.SequenceEqual(new[] { SubtitleProvider.TvSubtitles, SubtitleProvider.Subdl })
            && uploadKetteFilm.SequenceEqual(new[] { SubtitleProvider.MovieSubtitles, SubtitleProvider.Subdl })
            // Vorgabe bleibt AUS: gebaut heisst nicht scharf
            && !Conf(c => { c.UploadEnabled = true; }).IsUploadEnabled(SubtitleProvider.MovieSubtitles)
            && uploadSource.Contains(".Where(engine => engine.Capabilities.CanUpload)", StringComparison.Ordinal),
            "serie=" + string.Join(",", uploadKetteSerie) + " film=" + string.Join(",", uploadKetteFilm));

        // (h) Der Lauf selbst: die Frage-Reihenfolge wird ueber die Medienart geschnitten, und der
        // Filmzweig bringt Titel, Jahr und die gespeicherte Filmnummer mit — Staffel und Folge bleiben 0.
        Check("der Lauf schneidet die Liste ueber die Medienart und fragt den Film ueber Titel, Jahr und Filmnummer (TM-14)",
            downloadSource.Contains("private List<Sources.ISourceEngine> DownloadQueryOrder(bool isSeries)", StringComparison.Ordinal)
            // TM-14/CF-23: die Medienart schneidet die Liste in SourceOrder (ueber die SITZE), und der
            // Ablauf prueft dieselbe Faehigkeit noch einmal an der Quelle selbst.
            && downloadSource.Contains("Api.Endpoints.SourceOrder.Engines(_sources, _config, isSeries, OnlySources)", StringComparison.Ordinal)
            && downloadSource.Contains("var quellenReihenfolge = DownloadQueryOrder(isSeries);", StringComparison.Ordinal)
            && downloadSource.Contains("if (!caps.Serves(isSeries))", StringComparison.Ordinal)
            && downloadSource.Contains("if (!caps.ReadyForDownload)", StringComparison.Ordinal)
            && downloadSource.Contains("if (isSeries && (season <= 0 || episode <= 0))", StringComparison.Ordinal)
            && downloadSource.Contains(".ResolveForMediaAsync(Registry, mediaHash, movie, _config.DownloadDryRun, ct, mediaPath)", StringComparison.Ordinal)
            && downloadSource.Contains("var movie = await _tmdb.MovieInfoAsync(tmdbId!, ct)", StringComparison.Ordinal)
            // ST-26: Titel, Jahr und die Nummer des Films gehen als Felder der Suchanfrage hinaus —
            // die Engine dieser Quelle braucht dafür keinen Store.
            && downloadSource.Contains("filmNummer = film.MovieId!.Value.ToString(", StringComparison.Ordinal)
            && downloadSource.Contains("mediaNumber: filmNummer,", StringComparison.Ordinal)
            && downloadSource.Contains("year: filmYear,", StringComparison.Ordinal)
            && downloadSource.Contains("MediaNumber = mediaNumber,", StringComparison.Ordinal)
            // SR-08: die Abbildung Treffer -> Kandidat steht jetzt in SplitByHearingImpaired; die
            // Medienart schneidet Staffel und Folge dort an der Aufrufstelle auf 0 — dieselbe Aussage
            // wie vorher, nur eine Ebene weiter vorn.
            && downloadSource.Contains("isSeries ? season : 0, isSeries ? episode : 0)", StringComparison.Ordinal));

        // (i) Der Endpunkt der dritten Quelle am Stueck: Suche ueber Titel und Jahr, EINE Filmseite je
        // Film und Lauf, die Sprache aus der Flagge des Eintrags.
        var msubHandler = new MsubSiteHandler();
        var msubEndpoint = new MovieSubtitlesDownloadEndpoint(
            new MovieSubtitlesClient(new HttpClient(msubHandler)));
        // Die Nummer kommt aus dem Store (der Lauf uebergibt sie, MsubMovieResolver) — dann kostet eine
        // zweite Sprache KEINE zweite Suche, und die Filmseite wird fuer den Lauf einmal geholt.
        var filmTreffer = await msubEndpoint
            .SearchAsync(
                new SubtitleQuery("Arena: Part One", null, "438631", 0, 0, "EN", 2021, MovieId: "102"),
                CancellationToken.None)
            .ConfigureAwait(false);
        var filmTrefferDe = await msubEndpoint
            .SearchAsync(
                new SubtitleQuery("Arena: Part One", null, "438631", 0, 0, "DE", 2021, MovieId: "102"),
                CancellationToken.None)
            .ConfigureAwait(false);
        Check("der msub-Endpunkt loest ueber Titel und Jahr und holt die Filmseite EINMAL je Film (TM-14)",
            filmTreffer.Count == 2
            && filmTreffer.All(h => h.Provider == SubtitleProvider.MovieSubtitles)
            && filmTreffer.All(h => h.Language == "en")
            && filmTrefferDe.Count == 1
            && msubHandler.Gets == 1
            && msubHandler.Posts == 0
            && msubHandler.LastUrl!.EndsWith("movie-102.html", StringComparison.Ordinal),
            "hits=" + filmTreffer.Count + "/" + filmTrefferDe.Count + " gets=" + msubHandler.Gets
            + " url=" + msubHandler.LastUrl);

        // (j) Was NICHT gefragt wird, kostet keinen Aufruf: eine Serie (Staffel/Folge gesetzt) und eine
        // Sprache, die die Seite nicht fuehrt, antworten leer — ohne Anfrage.
        var msubHandlerLeer = new MsubSiteHandler();
        var msubLeer = new MovieSubtitlesDownloadEndpoint(
            new MovieSubtitlesClient(new HttpClient(msubHandlerLeer)));
        var serieBeiMsub = await msubLeer
            .SearchAsync(new SubtitleQuery("The Sample", null, null, 2, 24, "EN", 2011), CancellationToken.None)
            .ConfigureAwait(false);
        var zhBeiMsub = await msubLeer
            .SearchAsync(new SubtitleQuery("Arena: Part One", null, "438631", 0, 0, "ZH", 2021), CancellationToken.None)
            .ConfigureAwait(false);
        Check("eine Serie und eine Sprache ohne Seitenkuerzel werden bei msub ohne einen einzigen Aufruf verneint (TM-14)",
            serieBeiMsub.Count == 0 && zhBeiMsub.Count == 0 && msubHandlerLeer.Gets == 0,
            "gets=" + msubHandlerLeer.Gets);

        // (k) Der Store: die Filmnummer steht am Medium (MsubMovieId), wird beim zweiten Mal gelesen
        // statt gesucht, und der Marker steht auf 14.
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
                var gespeichert = msubStore.Files.FindById("bbbb000000000001")?.MsubMovieId;
                var zweiteRunde = await msubAufloeser
                    .ResolveForMediaAsync(
                        new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(msubStore, null, null),
                        "bbbb000000000001",
                        new TmdbMovieInfo("Arena: Part One", "Arena", 2021),
                        dryRun: false,
                        CancellationToken.None)
                    .ConfigureAwait(false);
                Check("die Filmnummer steht am Medium (MsubMovieId) und wird beim zweiten Mal gelesen statt gesucht (TM-14)",
                    filmAuf.Resolved
                    && filmAuf.Status == MsubMovieStatus.Found
                    && gespeichert == "102"
                    && zweiteRunde.Status == MsubMovieStatus.Stored
                    && msubStore.Meta.FindById("db")?.SchemaVersion == 25,
                    "id=" + (gespeichert ?? "<null>") + " status=" + filmAuf.Status + "/" + zweiteRunde.Status
                    + " marker=" + msubStore.Meta.FindById("db")?.SchemaVersion);
            }
        }
        finally
        {
            msubStoreDir.Dispose();
        }

        // (l) Die Migration selbst: eine Datei aus Schema 13 (media ohne MsubMovieId, sidecars/embeds ohne
        // die drei Spalten) wird beim Oeffnen erweitert; der Bestand bleibt unveraendert lesbar.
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
                    + "LastSeen) VALUES ('cccc000000000001', '/data/filme/dune.mkv', 'jf-2', 'tt1160419', "
                    + "'438631', NULL, NULL, 0, 0, 0, 'EN', NULL, NULL, NULL, '2026-11-15T00:00:00');"
                    // ST-21: eine Altdatei traegt die ALTEN Tabellen mit ihren ALTEN Schluesseln und
                    // Spalten — angelegt aus diesem DDL, nicht aus dem neuen Modell abgeleitet. Die
                    // Spalten der dritten Quelle (Moviesubtitles*) gibt es hier noch nicht.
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

            var medienSpalten = Spalten(legacyFile, "file");
            var seitenSpalten = Spalten(legacyFile, "sidecar");
            var spurSpalten = Spalten(legacyFile, "track");
            var alteTabellen = Spalten(legacyFile, "media").Count + Spalten(legacyFile, "sidecars").Count
                + Spalten(legacyFile, "embeds").Count;
            Check("Schema 13 -> 14: die Spalten der dritten Quelle werden beim Start nachgezogen (TM-14)",
                // ST-19: die neun Marken-Spalten werden NICHT mehr nachgezogen — die Quelle ist ein WERT
                // in `source_matrix`. Was bleibt, ist die Nummer am Medium (MsubMovieId, keine Marke).
                // ST-21: sie steht in der DDL der DATEI-Ebene; die vier Alt-Tabellen sind danach weg.
                medienSpalten.Contains("MsubMovieId")
                && !seitenSpalten.Contains("MoviesubtitlesDownloadId")
                && !seitenSpalten.Contains("MoviesubtitlesUploadId")
                && !spurSpalten.Contains("MoviesubtitlesDownloadId")
                && alteTabellen == 0
                // ST-19: der Marker steht auf 21 (Alt-Tabelle und Id-Spalte sind entfallen).
                // ST-21: 22 — die eigenen Kennungen.
                && marker == 25
                && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                    .Contains("\"RefusalSignature TEXT NULL, \"", StringComparison.Ordinal),
                "file=" + string.Join(",", medienSpalten.Where(x => x.StartsWith("Msub", StringComparison.Ordinal)))
                + " sidecar=" + string.Join(",", seitenSpalten.Where(x => x.StartsWith("Moviesub", StringComparison.Ordinal)))
                + " track=" + string.Join(",", spurSpalten.Where(x => x.StartsWith("Moviesub", StringComparison.Ordinal)))
                + " alteTabellen=" + alteTabellen
                + " marker=" + marker);
            Check("die Bestandszeile bleibt unangetastet und liest die neuen Felder als null (TM-14)",
                bestandImdb == "tt1160419" && bestandTmdb == "438631" && bestandMsub is null,
                "bestand=" + (bestandImdb ?? "-") + "/" + (bestandTmdb ?? "-") + " msub=" + (bestandMsub ?? "<null>"));

            // Und die Quellen-Bindung, damit ein spaeterer Umbau die Zuordnung nicht still entfernt.
            var dbSource = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
            var provenanceSource = ReadText(
                Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/Provenance.cs"));
            Check("Schema 14 ist der Marker, die Spalten stehen in EnsureReportColumns und EnsureMediaColumns (TM-14)",
                // ST-19: Schema 19. Die Marken-Spalten der dritten Quelle stehen NICHT mehr in den
                // Nachzieh-Listen; die Gridfilm führt die Quelle als Wert, und der Quellenname ist derselbe
                // wie in der API (eine Schreibweise, zwei Schichten).
                // ST-21: der Marker steht auf 22; die Nummer am Medium steht in der DDL der Datei.
                dbSource.Contains("public const int CurrentSchemaVersion = 25;", StringComparison.Ordinal)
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

        // ---- 23. TM-14/TM-14: der UPLOAD-Weg der Film-Adresse --------------------------------
        // Gebaut, verdrahtet, GESPERRT. Die Pruefungen halten beides fest: dass der Weg da ist (Endpunkt,
        // Kette, Tor, Marke) und dass er ohne ausdrueckliche Entscheidung nicht angetreten wird.
        Check("die Film-Adresse steht mit eigenem Auftrag, eigener Vorpruefung und eigener Marke in der Kette (TM-14/ST-26)",
            // CF-23: die Film-Adresse wird ueber ihre Faehigkeit (NeedsFilmRecord) gewaehlt.
            uploadSource.Contains("return SendToMovieSubtitlesAsync(", StringComparison.Ordinal)
            && uploadSource.Contains("MediaId = bekannteFilmId,", StringComparison.Ordinal)
            && uploadSource.Contains("IsSeries: false,", StringComparison.Ordinal)
            && uploadSource.Contains("Year: movie.ReleaseYear ?? 0,", StringComparison.Ordinal)
            && uploadSource.Contains("if (isSeries)", StringComparison.Ordinal)
            && uploadSource.Contains("UploadResult.Skipped(\"film-source-films-only\")", StringComparison.Ordinal));

        Check("die Filmnummer kommt aus dem Store, gesucht wird nur ohne sie — und ohne Jahr gar nicht (TM-14/TM-16)",
            // SR-14: die Nummer kommt aus dem Bestand, das Anlegen ist ein Feld des Auftrags.
            uploadSource.Contains("Registry.GetMedia(mediaHash!)?.MsubMovieId", StringComparison.Ordinal)
            && uploadSource.Contains("EnsureTitle = true,", StringComparison.Ordinal)
            && uploadSource.Contains("Registry.SetMsubMovieId(mediaHash, mediaPath, filmNummer)", StringComparison.Ordinal)
            && !uploadSource.Contains(".ResolveOrCreateForMediaAsync(", StringComparison.Ordinal)
            && uploadSource.Contains("var movie = await _tmdb.MovieInfoAsync(tmdbId!, ct)", StringComparison.Ordinal)
            && uploadSource.Contains("no TMDb id, so there is no leading title (TM-14)", StringComparison.Ordinal)
            // ohne Titel/Nummer nennt der Endpunkt den Grund, statt zu raten
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/MovieSubtitlesEndpoints.cs"))
                .Contains("a film title AND its year are needed", StringComparison.Ordinal));

        Check("kein Schalter wird in der Kette direkt gelesen — nur ueber SourceAllowed (TM-14/TM-14)",
            !uploadSource.Contains("MovieSubtitlesUploadEnabled", StringComparison.Ordinal)
            && !uploadSource.Contains("TvSubtitlesUploadEnabled", StringComparison.Ordinal)
            && !uploadSource.Contains("SubdlUploadEnabled", StringComparison.Ordinal)
            // ST-35: der eine Prüfpunkt fragt Schalter UND Ausfall — die Kette liest weiterhin keinen
            // Schalter direkt, sie fragt nur diesen Helfer.
            && uploadSource.Contains("_sources.UploadOn(key) && !_quellenAus.Contains(key) && !Sources.SourceTraffic.IsOutForRun(key)", StringComparison.Ordinal));

        // Die Marke der Film-Adresse haelt nur fuer sie — und sie schreibt ihre eigenen Spalten.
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

                Check("die Marke der Film-Adresse haelt nur fuer die Film-Adresse (TM-14)",
                    markReg.IsUploadedTo(film, "DE", false, SubtitleProvider.MovieSubtitles)
                    && markReg.IsContentUploadedFor(hash, SubtitleProvider.MovieSubtitles)
                    && !markReg.IsUploadedTo(film, "DE", false, SubtitleProvider.TvSubtitles)
                    && !markReg.IsContentUploadedFor(hash, SubtitleProvider.TvSubtitles)
                    && !markReg.IsUploadedTo(film, "DE", false, SubtitleProvider.Subdl),
                    "msub=" + markReg.IsUploadedTo(film, "DE", false, SubtitleProvider.MovieSubtitles)
                    + " tvst=" + markReg.IsUploadedTo(film, "DE", false, SubtitleProvider.TvSubtitles));

                // Und das Settle schreibt dieselbe Marke, wenn NUR die Film-Adresse den Inhalt haelt.
                markReg.EnsureFile("eeee000033334444", null, "/media/films/zweiter.mkv");
                bool gesetzt = markReg.RecordSkippedContent("eeee000033334444", false, 1, "DE", false, false, hash,
                    Jellyfin.Plugin.SubScribe.Data.RejectReason.DuplicateContent,
                    new[] { SubtitleProvider.MovieSubtitles });
                var zeile = markReg.GetEmbed("eeee000033334444", 1);
                var msubMarke = Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMark(
                    markDb, "eeee000033334444", Jellyfin.Plugin.SubScribe.Data.SourceStore.MovieSubtitles, "DE", false);
                Check("das Settle setzt den Zeitstempel der Film-Adresse, und nur ihn (TM-14)",
                    gesetzt && msubMarke.ClosedAt != null
                    && Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMark(
                        markDb, "eeee000033334444", Jellyfin.Plugin.SubScribe.Data.SourceStore.TvSubtitles, "DE", false).ClosedAt is null
                    && Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMark(
                        markDb, "eeee000033334444", Jellyfin.Plugin.SubScribe.Data.SourceStore.Subdl, "DE", false).ClosedAt is null
                    && zeile?.Status == Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    "settled=" + gesetzt + " msub=" + (msubMarke.ClosedAt?.ToString() ?? "<null>"));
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
                // liegen gebliebene Datei: kein Grund, die Suite rot zu machen
            }
        }

        // ---- 18. TM-16: das Etikett der Familien-Zeile nennt die Adresse, die gefragt wurde ------
        // Gemessen 15.11.2026 im ersten Film-Lauf auf jf-test (Filmbibliothek "Movies_Test"):
        //   [V] [tvsubtitles-D] Samplemovie (2023).mkv [EN] — 2 moviesubtitles candidate(s), 9 subdl
        //       candidate(s), order moviesubtitles, subdl
        // Die Zeile zaehlte richtig (moviesubtitles stand da), trug aber das Etikett der SERIEN-Seite.
        // Der Text stand fest im Code; die Adresse kommt jetzt aus SourceOrder.FamilyPage(isSeries) —
        // der einen Stelle, an der die Medienart eine Seite der Familie auswaehlt.
        Check("die Familie hat je Medienart genau eine Adresse (Serie tvsubtitles, Film moviesubtitles) (TM-16)",
            SourceOrder.FamilyPage(isSeries: true) == SubtitleProvider.TvSubtitles
            && SourceOrder.FamilyPage(isSeries: false) == SubtitleProvider.MovieSubtitles
            && Provenance.Name(SourceOrder.FamilyPage(isSeries: false)) == "moviesubtitles"
            && Provenance.Name(SourceOrder.FamilyPage(isSeries: true)) == "tvsubtitles",
            "Film → " + Provenance.Name(SourceOrder.FamilyPage(false))
            + ", Serie → " + Provenance.Name(SourceOrder.FamilyPage(true)));

        Check("das Etikett der Sammelzeile ist kein fester Text mehr (TM-16)",
            !downloadSource.Contains("[tvsubtitles-D]", StringComparison.Ordinal)
            && downloadSource.Contains("\"[{Src}-D] {File} [{Lang}] — {Counts}, order {Order}\"", StringComparison.Ordinal));

        var etikettZeile = downloadSource.IndexOf("[{Src}-D] {File} [{Lang}]", StringComparison.Ordinal);
        // CF-23: das Etikett ist die Adresse, die die Registry fuer diese Medienart fuehrt (seitenLabel).
        var etikettArg = downloadSource.IndexOf("seitenLabel,", StringComparison.Ordinal);
        Check("die Zeile bekommt die Adresse als ERSTES Argument — vor Datei, Sprache und Zaehlung (TM-16)",
            etikettZeile > 0 && etikettArg > etikettZeile
            && downloadSource.IndexOf("Path.GetFileName(mediaPath), lang, zaehlung, orderText);", etikettArg,
                StringComparison.Ordinal) > etikettArg,
            "Zeile @" + etikettZeile + ", Argument @" + etikettArg);

        Check("die Aussage der Zeile bleibt: Kandidaten JE gefragter Quelle und die Frage-Reihenfolge (TM-16)",
            downloadSource.Contains("{Counts}, order {Order}", StringComparison.Ordinal)
            && downloadSource.Contains("quellenReihenfolge.Select(engine =>", StringComparison.Ordinal)
            && downloadSource.Contains(" + engine.Capabilities.Short + \" candidate(s)\"", StringComparison.Ordinal));

        Check("das Etikett ist die Adresse, die in der Frage-Reihenfolge auch wirklich steht (TM-16)",
            SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: false)[0]
                == Provenance.Parse(Provenance.Name(SourceOrder.FamilyPage(false)))
            && SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: true)[0]
                == Provenance.Parse(Provenance.Name(SourceOrder.FamilyPage(true)))
            && SourceOrder.ForMedia(PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst, isSeries: false)
                .Contains(SourceOrder.MainSearch));

        // Der Trockenlauf nennt jetzt auch, WOHER der gewaehlte Kandidat kommt: bei zwei gefragten
        // Quellen ist "wer hat gewonnen" genau die Frage, die er beantworten soll.
        var dryZeile = downloadSource.IndexOf(
            "\"[Sub Scribe-D] DRY-RUN {File} [{Lang}] → {Release} ({Source}, score {Score}, hi={Hi})\"",
            StringComparison.Ordinal);
        var dryHerkunft = dryZeile < 0
            ? -1
            : downloadSource.IndexOf("Provenance.Name(cand.Provider)", dryZeile, StringComparison.Ordinal);
        Check("die DRY-RUN-Zeile nennt die Herkunft des Gewinners, im selben Aufruf (TM-16)",
            dryZeile > 0 && dryHerkunft > dryZeile && dryHerkunft - dryZeile < 400,
            "Zeile @" + dryZeile + ", Herkunft @" + dryHerkunft);
        Check("die alte Form ohne Herkunft ist verschwunden — score und hi behalten ihren Platz (TM-16)",
            !downloadSource.Contains("{Release} (score {Score}, hi={Hi})", StringComparison.Ordinal)
            && downloadSource.Contains("({Source}, score {Score}, hi={Hi})", StringComparison.Ordinal));

        Check("die geteilten Zeilen nennen die Quelle aus der Liste — feste Etiketten bleiben bei ihrem Endpunkt (TM-16)",
            downloadSource.Contains("engine.Capabilities.Short + \" candidate(s)\"", StringComparison.Ordinal)
            && downloadSource.Contains("Provenance.Name(cand.Provider)", StringComparison.Ordinal)
            && uploadSource.Contains(
                "\"[\" + Api.Endpoints.Provenance.Name(quelle) + \"] DRY-RUN would upload {Name} [{Lang}]\"",
                StringComparison.Ordinal)
            && downloadSource.Contains("\"[moviesubtitles] {File} [{Lang}] — skipped: no TMDb id", StringComparison.Ordinal)
            && !downloadSource.Contains("\"[tvsubtitles] {File", StringComparison.Ordinal));

        // ---- 19. TM-07: die Medienart des Einreihers kommt aus dem STORE (TMDb-korrigiert) ----------
        // Befund 15.11.2026: ScribeSeeder las `item is Episode ? true : item is Movie ? false : null` —
        // also Jellyfins Typ. Die Pipelines korrigieren die Art aber aus Dateiname und TMDb
        // (UploadPipeline:819-826, :886) und schreiben sie in die Medienzeile; der Einreiher sah das
        // nie. Folge bei Abweichung: JF sagt Film, TMDb sagt Serie → nur die Filmadresse wurde
        // erwogen, eine offene tvst-Quelle bekam das Item NIE; umgekehrt wurde eine nie erfuellbare
        // Adresse in jedem Scan neu eingereiht (No-op-Laeufe). Nutzerentscheidung: "Ja den typ
        // augrund tmdb bestimmen". Der Store wird EINE Abfrage je Item gefragt (Primaerschluessel),
        // ohne Netz und ohne TMDb-Request im Scan.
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

                // Die Zeile, die ein Lauf fuer eine SERIE schreibt: Kennungen, Staffel/Folge, IsSeries.
                const string serieHash = "a1a1a1a1b2b2b2b2";
                kindReg.EnsureFile(serieHash, patch: media =>
                {
                    media.ImdbId = "tt0903747";
                    media.TmdbId = "1396";
                    media.IsSeries = true;
                    media.Season = 1;
                    media.Episode = 3;
                });

                // Die Zeile eines AUFGELOESTEN Films: Kennungen, keine Serie.
                const string filmHash = "c3c3c3c3d4d4d4d4";
                kindReg.EnsureFile(filmHash, patch: media =>
                {
                    media.ImdbId = "tt15398776";
                    media.TmdbId = "872585";
                });

                // Die Zeile, die JEDER Lauf anlegt (Beobachtung, MarkSearched) — sie sagt NICHTS ueber die Art.
                const string stummHash = "e5e5e5e5f6f6f6f6";
                kindReg.EnsureFile(stummHash, "0123456789abcdef0123456789abcdef", "/media/films/stumm.mkv");

                bool? artSerie = kindReg.MediaKindIsSeries(serieHash);
                bool? artFilm = kindReg.MediaKindIsSeries(filmHash);
                bool? artStumm = kindReg.MediaKindIsSeries(stummHash);

                Check("der Store nennt die Serie, den aufgeloesten Film — und schweigt, wenn niemand die Art geprueft hat (TM-07)",
                    artSerie == true && artFilm == false && artStumm is null,
                    "serie=" + (artSerie?.ToString() ?? "<null>") + " film=" + (artFilm?.ToString() ?? "<null>")
                    + " stumm=" + (artStumm?.ToString() ?? "<null>"));

                Check("ohne Medienzeile (und ohne Hash) sagt der Store nichts — der Jellyfin-Typ entscheidet (TM-07)",
                    kindReg.MediaKindIsSeries("ffff000011112222") is null
                    && kindReg.MediaKindIsSeries(null) is null
                    && kindReg.MediaKindIsSeries(string.Empty) is null);

                // Die Medienart schneidet die Adressen GENAU so, wie der Einreiher sie schneidet
                // (UploadSources: `isSeries is not { } art || SourceOrder.AppliesTo(quelle, art)`).
                var adressen = new[]
                {
                    SubtitleProvider.Subdl, SubtitleProvider.TvSubtitles, SubtitleProvider.MovieSubtitles,
                };
                List<SubtitleProvider> Erwogen(bool? art) => art is { } a
                    ? adressen.Where(q => SourceOrder.AppliesTo(q, a)).ToList()
                    : adressen.ToList();

                var jfFilmStoreSerie = Erwogen(artSerie);      // Jellyfin sagt Film, der Store sagt Serie
                var jfFolgeStoreFilm = Erwogen(artFilm);       // Jellyfin sagt Folge, der Store sagt Film
                var ohneArt = Erwogen(null);                   // nirgends belegt

                Check("Jellyfin=Movie + Store=Serie: erwogen wird die SERIEN-Adresse, nicht die Film-Adresse (TM-07)",
                    jfFilmStoreSerie.Contains(SubtitleProvider.TvSubtitles)
                    && !jfFilmStoreSerie.Contains(SubtitleProvider.MovieSubtitles)
                    && jfFilmStoreSerie.Contains(SubtitleProvider.Subdl),
                    string.Join(",", jfFilmStoreSerie.Select(Provenance.Name)));

                Check("Jellyfin=Episode + Store=Film: erwogen wird die FILM-Adresse, nicht die Serien-Adresse (TM-07)",
                    jfFolgeStoreFilm.Contains(SubtitleProvider.MovieSubtitles)
                    && !jfFolgeStoreFilm.Contains(SubtitleProvider.TvSubtitles)
                    && jfFolgeStoreFilm.Contains(SubtitleProvider.Subdl),
                    string.Join(",", jfFolgeStoreFilm.Select(Provenance.Name)));

                Check("ohne belegte Art bleiben BEIDE Adressen stehen — 'lieber ein Item zu viel' (TM-14/TM-07)",
                    ohneArt.Count == 3 && ohneArt.Contains(SubtitleProvider.TvSubtitles)
                    && ohneArt.Contains(SubtitleProvider.MovieSubtitles),
                    string.Join(",", ohneArt.Select(Provenance.Name)));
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
                // liegen gebliebene Datei: kein Grund, die Suite rot zu machen
            }
        }

        // Die Reihenfolge ist die Behauptung: STORE zuerst, Item-Typ nur als Rueckfall.
        var artAufruf = seederSource.IndexOf("bool? isSeries = MediaKindFor(item, mediaPath);", StringComparison.Ordinal);
        var artHelfer = seederSource.IndexOf("private static bool? MediaKindFor(BaseItem item, string mediaPath)", StringComparison.Ordinal);
        var artRueckfall = artHelfer < 0
            ? -1
            : seederSource.IndexOf("return item is Episode ? true : item is Movie ? false : null;", artHelfer, StringComparison.Ordinal);
        var artStore = artHelfer < 0 ? -1 : seederSource.IndexOf("StoredMediaKind(mediaPath)", artHelfer, StringComparison.Ordinal);
        var artBlock = artHelfer < 0 ? string.Empty : seederSource.Substring(artHelfer, Math.Min(2600, seederSource.Length - artHelfer));
        Check("der Einreiher fragt den STORE vor dem Item-Typ, und der Rueckfall steht nur dahinter (TM-07)",
            artAufruf > 0 && artHelfer > 0 && artStore > artHelfer && artRueckfall > artStore
            && !seederSource.Contains("isSeries = item is Episode ? true : item is Movie ? false : null;", StringComparison.Ordinal));

        Check("die Store-Frage ist EINE Abfrage ueber den Primaerschluessel — kein Netz, kein TMDb im Scan (TM-07)",
            registrySource.Contains("public bool? MediaKindIsSeries(string? mediaHash)", StringComparison.Ordinal)
            && registrySource.Contains("var row = _db.Files.FindById(mediaHash);", StringComparison.Ordinal)
            // der Einreiher-Block selbst traegt keinen Aufruf, der hinausgeht
            && !artBlock.Contains("Async(", StringComparison.Ordinal)
            && !artBlock.Contains("HttpClient", StringComparison.Ordinal)
            && !artBlock.Contains("_tmdb", StringComparison.Ordinal));

        // ---- ST-17: ein abgewiesenes Anhaengen darf den Store nicht vergiften ---------------------
        // Vorfall 16.11.2026 (jf-test 02:51:48): Der Download schrieb eine Seitentraeger-Zeile fuer
        // eine Datei, deren OSHash noch nicht bekannt war. `EnsureFile(null)` baute daraus eine
        // Medienzeile OHNE Schluessel; Entity Framework wies das Anhaengen ab ("primary key property
        // 'Id' is null") und liess die Instanz seit EF Core 10 als Detached im Change Tracker stehen.
        // Von da an warf JEDES SaveChanges dieses Kontexts "Unexpected entry.EntityState: Detached",
        // die Aufzeichnung der Worker konnte nichts mehr schreiben, und der Upload-Zyklus endete ohne
        // Lauf ("cycle finished without an upload run", 03:03 und 03:07 wiederholt).
        var ghostRoot = Path.Combine(Path.GetTempPath(), "endpoints-geist-" + Environment.ProcessId);
        try
        {
            if (Directory.Exists(ghostRoot))
            {
                Directory.Delete(ghostRoot, true);
            }

            Directory.CreateDirectory(ghostRoot);

            const string geisterHash = "0f0f0f0f0f0f0f0f0f0f0f0f0f0f0f0f";
            int medienVorher;
            bool warfSeitentraeger = false;

            using (var ghostDb = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(Path.Combine(ghostRoot, "db"), null))
            {
                var ghostReg = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(ghostDb, null, null);
                var ghostWorker = new Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry(ghostDb, null);
                medienVorher = ghostDb.Files.Count();

                // (a) GENAU der Aufruf des Vorfalls: Seitentraeger ohne bekannten Medien-Hash.
                try
                {
                    ghostReg.MarkDownloaded(geisterHash, null!, "EN",
                        fileName: "Sample Film 2 (2015).en.srt",
                        path: "/media/films/Sample Film 2 (2015).en.srt");
                }
                catch (Exception)
                {
                    warfSeitentraeger = true;
                }

                var geisterZeile = ghostDb.Sidecars.FindById(geisterHash);
                Check("ein Seitentraeger ohne bekannten Medien-Hash wirft nicht und legt keine Medienzeile ohne Schluessel an (ST-17)",
                    !warfSeitentraeger
                    && ghostDb.Files.Count() == medienVorher
                    && ghostDb.Files.FindAll().All(m => !string.IsNullOrEmpty(m.OsHash))
                    && geisterZeile != null
                    && string.IsNullOrEmpty(geisterZeile.MediaHash),
                    "warf=" + warfSeitentraeger + " medien=" + ghostDb.Files.Count() + "/" + medienVorher
                    + " randzeile=" + (geisterZeile == null ? "<fehlt>" : "'" + geisterZeile.MediaHash + "'"));

                // (b) Die Aufzeichnung, die im Vorfall zuerst warnte, schreibt weiter eine Zeile.
                ghostWorker.Start(Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.SeederKey, "Seeder", "ST-17");
                ghostWorker.Finish(Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.SeederKey,
                    Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Outcome.Ok, "ST-17 fertig");

                // (c) Eine Zeile ohne Schluessel wird abgewiesen, nicht angehaengt — in beiden Formen.
                bool warfOhneSchluessel = false;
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
                    warfOhneSchluessel = true;
                }

                Check("eine Zeile ohne Geschaeftsschluessel wird nicht geschrieben und wirft nicht (ST-17)",
                    !warfOhneSchluessel
                    && ghostDb.Files.Count() == medienVorher
                    && ghostDb.Files.FindAll().All(m => !string.IsNullOrEmpty(m.OsHash)),
                    "warf=" + warfOhneSchluessel + " medien=" + ghostDb.Files.Count());

                // (d) Und der Store bleibt danach schreibfaehig — das ist der Punkt, an dem der
                //     Vorfall den ganzen Upload-Zyklus beendet hat.
                bool warfDanach = false;
                try
                {
                    ghostWorker.Start(Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.UploadWorkerKey, "Upload", "ST-17 danach");
                    ghostWorker.Finish(Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.UploadWorkerKey,
                        Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Outcome.Ok, "ST-17 danach fertig");
                }
                catch (Exception)
                {
                    warfDanach = true;
                }

                Check("nach einem abgewiesenen Schluessel schreibt der Store weiter (ST-17)",
                    !warfDanach);
            }

            // Aus der DATEI gelesen, nicht aus dem Speicher: beide Worker-Zeilen stehen da.
            using (var ghostRead = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(Path.Combine(ghostRoot, "db"), null))
            {
                var seederZeile = ghostRead.WorkerRuns.FindById(Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.SeederKey);
                var uploadZeile = ghostRead.WorkerRuns.FindById(Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.UploadWorkerKey);
                Check("ein normaler Aufzeichnungslauf schreibt weiter eine Zeile — vor und nach dem abgewiesenen Schluessel (ST-17)",
                    seederZeile?.Outcome == Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Outcome.Ok
                    && uploadZeile?.Outcome == Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Outcome.Ok,
                    "seeder=" + (seederZeile?.Outcome ?? "<fehlt>") + " upload=" + (uploadZeile?.Outcome ?? "<fehlt>"));
            }

            // (e) Die Selbstheilung: ein vergifteter Tracker wird wieder benutzbar, und die offene
            //     Aenderung ueberlebt die Reparatur (sonst waere der Fix ein stiller Datenverlust).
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

            bool warfNachGift = false;
            using (var gift = new Jellyfin.Plugin.SubScribe.Data.ScribeSqliteContext(
                Path.Combine(heilDir, Jellyfin.Plugin.SubScribe.Data.DbFiles.Name)))
            {
                // Der einzige Weg, den Geist heute noch zu erzeugen: am Set vorbei anhaengen.
                try
                {
                    gift.Add(new Jellyfin.Plugin.SubScribe.Data.FileEntity { FileId = null!, Path = "/x.mkv" });
                }
                catch (InvalidOperationException)
                {
                    // genau die Abweisung, die den Geist hinterlaesst
                }

                var offen = gift.WorkerRunRows.First(r => r.Id == "seeder");
                offen.Outcome = Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Outcome.Ok;
                offen.Detail = "ueberlebte die Reparatur";

                try
                {
                    SaveNow(gift);
                }
                catch (Exception)
                {
                    warfNachGift = true;
                }
            }

            using (var heilRead = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(heilDir, null))
            {
                var zeile = heilRead.WorkerRuns.FindById("seeder");
                Check("ein vergifteter Change Tracker heilt beim Speichern und die offene Aenderung geht nicht verloren (ST-17)",
                    !warfNachGift
                    && zeile?.Detail == "ueberlebte die Reparatur"
                    && zeile?.Outcome == Jellyfin.Plugin.SubScribe.Registry.WorkerRunRegistry.Outcome.Ok,
                    "warf=" + warfNachGift + " outcome=" + (zeile?.Outcome ?? "<fehlt>")
                    + " detail=" + (zeile?.Detail ?? "<fehlt>"));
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
                // liegen gebliebene Datei: kein Grund, die Suite rot zu machen
            }
        }

        // Die Wege, die den Geist gar nicht erst entstehen lassen — am Quelltext, damit ein spaeterer
        // Umbau sie nicht still entfernt.
        var dbQuelle = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        var registryQuelle = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        var msubQuelle = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/MsubMovieResolver.cs"));

        Check("EnsureMedia baut ohne Medien-Hash gar keine Zeile — warnen statt anhaengen (ST-17)",
            // ST-21: die Datei-Ebene heisst `file`, die Methode `EnsureFile`; der Hash bleibt die Adresse.
            dbQuelle.Contains("public FileEntity EnsureFile(string? osHash", StringComparison.Ordinal)
            && dbQuelle.Contains("media row NOT written: no media hash known", StringComparison.Ordinal));

        Check("das gemeinsame Set weist Schluessellose Zeilen ab — fuer JEDE Area und damit jeden Worker (ST-17)",
            dbQuelle.Contains("a row without a business key was not written", StringComparison.Ordinal)
            && System.Text.RegularExpressions.Regex.Matches(
                dbQuelle, "string.IsNullOrEmpty\\(key\\)|string.IsNullOrEmpty\\(_keyText\\(e\\)\\)").Count >= 3);

        Check("SaveChanges repariert einen Detached-Geist, statt fuer immer zu scheitern (ST-17)",
            dbQuelle.Contains("public override int SaveChanges()", StringComparison.Ordinal)
            && dbQuelle.Contains("Unexpected entry.EntityState", StringComparison.Ordinal)
            && dbQuelle.Contains("ChangeTracker.Clear();", StringComparison.Ordinal));

        Check("MarkSidecar reicht 'kein Medium bekannt' als leeren Wert durch — die Spalte ist NOT NULL (ST-17)",
            registryQuelle.Contains("public void MarkSidecar(string? contentHash, string? mediaHash", StringComparison.Ordinal)
            && registryQuelle.Contains("mediaHash ??= string.Empty;", StringComparison.Ordinal));

        Check("die Logzeile behauptet kein Speichern, wenn kein Medium die Nummer aufnehmen konnte (ST-17/TM-16)",
            msubQuelle.Contains("ist Film {Id} — {Note}", StringComparison.Ordinal)
            && msubQuelle.Contains("MediaNumberNote.Of(", StringComparison.Ordinal)
            && !msubQuelle.Contains("ist Film {Id} — gespeichert.", StringComparison.Ordinal)
            // TM-16: der Grund nennt BEIDE Adressen, nicht mehr nur den fehlenden Hash
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/MediaNumberNote.cs"))
                .Contains("no media hash and no unique path row in the store", StringComparison.Ordinal));

        Console.WriteLine();

        // ---- 5xer sidecars never go up (operator order 17.11.2026) -------------------------------
        // The original block (slot 50–99) holds the unsynchronized copies a correction keeps beside
        // its result. They are working files: uploading them would put the raw take next to the
        // corrected one under the same episode. The answer comes from the name alone.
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


        // ---- QA-10: die tvst-Familie schreibt ihre Anfragen mit (Operator 17.11.2026) -------------
        // Vorher schwieg beide Adressen: „0 tvsubtitles candidate(s)" sah aus wie ein Lauf, der die
        // Seite nie gefragt hat. Zwei Zeilen je Anfrage auf Debug, die Kennung in der Sammelzeile.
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

        // ---- QA-17: ein gescheiterter Zyklus nennt die Stelle -------------------------------------
        string dispatchQuelle = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeEventDispatcher.cs"))
            .ConfigureAwait(false);
        Check(
            "QA-17: a failed cycle marks the direction as failed with an empty detail and logs nothing in the cycle path",
            !dispatchQuelle.Contains("[Sub Scribe-Dispatch] Cycle failed: {Msg}", StringComparison.Ordinal)
            && !dispatchQuelle.Contains("during-cycle follow-up failed: {Msg}", StringComparison.Ordinal)
            && !dispatchQuelle.Contains("cycle failed: {Msg} (see the exception below for the site)", StringComparison.Ordinal)
            && !dispatchQuelle.Contains("MarkCycleFailure(ex.Message)", StringComparison.Ordinal)
            && dispatchQuelle.Contains("SetDirectionOutcome(upload: false, Registry.WorkerRunRegistry.Outcome.Failed, string.Empty)", StringComparison.Ordinal)
            && dispatchQuelle.Contains("SetDirectionOutcome(upload: true, Registry.WorkerRunRegistry.Outcome.Failed, string.Empty)", StringComparison.Ordinal));

        // ---- ST-18: eine Datei zurueck in die Queue, ohne den Store zu verwerfen ------------------
        string resetDatei = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ScribeReset.cs")).ConfigureAwait(false);
        string registryDatei = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Registry", "ContentHashRegistry.cs")).ConfigureAwait(false);
        string guiDatei = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Configuration", "configPage.html")).ConfigureAwait(false);
        Check(
            "ST-18: the single-file reset is a POST route taking confirm, path and what",
            resetDatei.Contains("[HttpPost]", StringComparison.Ordinal)
            && resetDatei.Contains("public IActionResult ResetPath(", StringComparison.Ordinal)
            && resetDatei.Contains("[FromQuery] string path = \"\"", StringComparison.Ordinal)
            && resetDatei.Contains("[FromQuery] string what = \"both\"", StringComparison.Ordinal)
            // Der Bediener bedient ihn aus der GUI (Expert -> Plugin database), nicht per curl:
            // Eingabefeld, Auswahl und Knopf muessen die Route auch wirklich aufrufen.
            && guiDatei.Contains("id=\"ResetPathInput\"", StringComparison.Ordinal)
            && guiDatei.Contains("id=\"ResetPathWhat\"", StringComparison.Ordinal)
            && guiDatei.Contains("id=\"ResetPathRun\"", StringComparison.Ordinal)
            && guiDatei.Contains("Plugins/SubdlReset/ResetPath", StringComparison.Ordinal));
        // ST-43 (Betreiberanweisung 24.11.2026): ein Weg, der ALLES zu einer Datei nimmt — Spur-Zeilen
        // jeden Status, ihre Seitenwagen, Stempel und die Marken der Subjekte. Das ist bewusst NICHT der
        // Retry-Pfad (der laesst echte Urteile stehen), sondern der ausdrueckliche Wunsch des Bedieners.
        // ST-42 (Befund 24.11.2026 an "Yaga.S01E01"): ein Abbruch beim Zuruecklesen ist kein Fehler.
        // Vorher schrieb der allgemeine catch je Spur eine ERR-Zeile (24 fuer einen abgebrochenen
        // Vorlauf) und die Schleife lief weiter; die Methode gab danach ExitCode 0 plus lauter nulls
        // zurueck — von "diese Spur hat keinen Text" nicht zu unterscheiden.
        string ffmpegDatei = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "FfmpegTools.cs")).ConfigureAwait(false);
        int leseStart = ffmpegDatei.IndexOf("foreach (var (idx, outFile) in outputs)", StringComparison.Ordinal);
        int leseEnde = ffmpegDatei.IndexOf("return (result, proc.ExitCode);", leseStart, StringComparison.Ordinal);
        string leseRumpf = leseStart > 0 && leseEnde > leseStart ? ffmpegDatei[leseStart..leseEnde] : string.Empty;
        Check(
            "ST-42: a cancelled read-back goes through instead of being logged once per stream",
            leseRumpf.Length > 0
            && leseRumpf.Contains("catch (OperationCanceledException) when (ct.IsCancellationRequested)", StringComparison.Ordinal)
            && leseRumpf.Contains("read-back of the extracted streams cancelled", StringComparison.Ordinal)
            // der Abbruch-Fang steht VOR dem allgemeinen Fang und reicht weiter
            && leseRumpf.IndexOf("catch (OperationCanceledException)", StringComparison.Ordinal)
                < leseRumpf.IndexOf("logger.LogError(\"[Sub Scribe] reading extracted stream", StringComparison.Ordinal)
            && leseRumpf.Contains("throw;", StringComparison.Ordinal));
        string forgetRumpf = registryDatei[
            registryDatei.IndexOf("public (int Tracks, int Sidecars, int Stamps, int Marks, int FoundTracks", StringComparison.Ordinal)..];
        forgetRumpf = forgetRumpf[..Math.Max(0, forgetRumpf.IndexOf("\n    public ", StringComparison.Ordinal) is int e && e > 0 ? e : forgetRumpf.Length)];
        Check(
            "ST-43: 'everything of this file' drops all rows of the file, not just rejections",
            resetDatei.Contains("bool alles = teile.Contains(\"all\")", StringComparison.Ordinal)
            && resetDatei.Contains("registry.ForgetMedia(hash);", StringComparison.Ordinal)
            && registryDatei.Contains("public (int Tracks, int Sidecars, int Stamps, int Marks, int FoundTracks, int FoundSidecars, bool Known) ForgetMedia(", StringComparison.Ordinal)
            // alle Spuren, nicht nur die abgelehnten
            && registryDatei.Contains("var spuren = _db.Tracks.FindAll()", StringComparison.Ordinal)
            // ST-43: die Datei-Kennung ist der verlaessliche Schluessel — der Medienhash einer Zeile
            // kann von dem der Datei abweichen (neu gepackt), dann lief die Suche leer.
            && registryDatei.Contains("|| string.Equals(t.FileId, media.FileId, StringComparison.Ordinal))", StringComparison.Ordinal)
            && registryDatei.Contains("|| string.Equals(w.FileId, media.FileId, StringComparison.Ordinal)", StringComparison.Ordinal)
            // ST-43: `Delete(kennung)` vergleicht gegen den Schluessel der Menge, nicht gegen die
            // Kennung — damit fielen 0 Zeilen. `Remove` nimmt die Zeile selbst.
            && registryDatei.Contains("if (_db.Sidecars.Remove(wagenZeile))", StringComparison.Ordinal)
            && registryDatei.Contains("if (_db.Tracks.Remove(spur))", StringComparison.Ordinal)
            && !registryDatei.Contains("_db.Sidecars.Delete(wagenZeile.TrackId)", StringComparison.Ordinal)
            && !registryDatei.Contains("_db.Tracks.Delete(spur.TrackId)", StringComparison.Ordinal)
            && registryDatei.Contains("marken += SourceStore.ForgetSubject(_db, subjekt);", StringComparison.Ordinal)
            // die Marken zuerst, sonst findet sie ihr Subjekt nicht mehr
            // die Marken zuerst — geprüft IM Rumpf von ForgetMedia, denn der Aufruf kommt in der Datei
            // sonst auch an anderen Stellen vor
            && forgetRumpf.IndexOf("ForgetSubject(_db, subjekt)", StringComparison.Ordinal)
                < forgetRumpf.IndexOf("_db.Tracks.Remove(spur)", StringComparison.Ordinal)
            && guiDatei.Contains("<option value=\"all\">everything of this file</option>", StringComparison.Ordinal));
        // ST-43 (Betreiber-Anweisung 24.11.2026 „Alle 4"): „0 geloescht" war keine Auskunft. Der Reset
        // meldet jetzt, wie viele Zeilen er VORHER gefunden hat und ob ihm die Datei ueberhaupt bekannt
        // war; Seitenwagen werden zusaetzlich ueber den Pfad-Stamm der Mediendatei gefunden.
        Check(
            "ST-43: the reset reports what it found, and sidecars answer to the file's own path stem",
            registryDatei.Contains("bool GehoertZurDatei(string? pfad) =>", StringComparison.Ordinal)
            && registryDatei.Contains("pfad.StartsWith(stamm + \".\", StringComparison.Ordinal)", StringComparison.Ordinal)
            && registryDatei.Contains("|| GehoertZurDatei(w.Path))", StringComparison.Ordinal)
            && registryDatei.Contains("return (0, 0, 0, 0, 0, 0, false);", StringComparison.Ordinal)
            && registryDatei.Contains("return (spurWeg, wagenWeg, stempel, marken, spuren.Count, wagen.Count, true);", StringComparison.Ordinal)
            && resetDatei.Contains("foundTracks = spurGefunden,", StringComparison.Ordinal)
            && resetDatei.Contains("foundSidecars = wagenGefunden,", StringComparison.Ordinal)
            && resetDatei.Contains("unknownFiles = dateienUnbekannt,", StringComparison.Ordinal));
        Check(
            "ST-18: without confirm=true and a rooted path nothing is written",
            resetDatei.Contains("error = \"confirmation-missing\"", StringComparison.Ordinal)
            && resetDatei.Contains("error = \"path-missing-or-relative\"", StringComparison.Ordinal)
            && resetDatei.Contains("System.IO.Path.IsPathRooted(path)", StringComparison.Ordinal));
        Check(
            "ST-18: the stamps of all three sources and the track signature fall",
            registryDatei.Contains("public (int Stamps, int Verdicts) ReopenForRetry(", StringComparison.Ordinal)
            // ST-19: die Stempel sind `file`-Zeilen der Gridfilm — sie fallen mit ihrer Signatur, weil die
            // Signatur ihr Fingerabdruck ist.
            && registryDatei.Contains("stempel = SourceStore.ClearFileMarks(_db, mediaHash);", StringComparison.Ordinal)
            && !registryDatei.Contains("m.CompleteSubdl = null", StringComparison.Ordinal));
        int reopenStart = registryDatei.IndexOf(
            "public (int Stamps, int Verdicts) ReopenForRetry(", StringComparison.Ordinal);
        int reopenEnd = reopenStart < 0
            ? -1
            : registryDatei.IndexOf("/// <summary>", reopenStart, StringComparison.Ordinal);
        string reopenBody = reopenStart >= 0 && reopenEnd > reopenStart
            ? registryDatei[reopenStart..reopenEnd]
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
            resetDatei.Contains("(ST-18)", StringComparison.Ordinal)
            && resetDatei.Contains("LogUtil.Normal(", StringComparison.Ordinal)
            && resetDatei.Contains("ReloadQueues()", StringComparison.Ordinal));

        // ---- LG-15: eine Zeile, deren Prozess starb, wird beim Start geschlossen --------------------
        string workerDatei = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Registry", "WorkerRunRegistry.cs")).ConfigureAwait(false);
        string pluginDatei = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Plugin.cs")).ConfigureAwait(false);
        int closeStart = workerDatei.IndexOf("public int CloseOpenRunsOnStartup(", StringComparison.Ordinal);
        int closeEnd = closeStart < 0
            ? -1
            : workerDatei.IndexOf("/// <summary>", closeStart, StringComparison.Ordinal);
        string closeBody = closeStart >= 0 && closeEnd > closeStart
            ? workerDatei[closeStart..closeEnd]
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
            pluginDatei.Contains("CloseOpenRunsOnStartup(", StringComparison.Ordinal)
            && pluginDatei.Contains("(LG-15)", StringComparison.Ordinal)
            && pluginDatei.IndexOf("ClearOnStartup", StringComparison.Ordinal)
                < pluginDatei.IndexOf("CloseOpenRunsOnStartup(", StringComparison.Ordinal));

        // ---- LG-16: wer die Richtungszeile oeffnet, schliesst sie auch -------------------------------
        // Gemessen auf prod am 12.12.2026: die Upload-Zeile stand von 20:08 bis 05:29 auf "run", obwohl
        // der Lauf um 20:16 mit "upload: finished" endete — der Prozessstart schrieb dann "process
        // ended mid-run" darueber, und der Betreiber las einen Fehlschlag, der keiner war.
        string dispatcher984 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeEventDispatcher.cs")).ConfigureAwait(false);
        Check(
            "LG-16: der Lauf merkt sich, dass er die Richtungszeile geoeffnet hat",
            dispatcher984.Contains("NoteDirectionRowOpened(", StringComparison.Ordinal)
            && dispatcher984.Contains("_dirStartedUp", StringComparison.Ordinal)
            && dispatcher984.Contains("_dirStartedDown", StringComparison.Ordinal));
        Check(
            "LG-16: ein geoeffneter Lauf schliesst seine Zeile auch ohne eigenen Ergebnis-Satz",
            dispatcher984.Contains("if (outcome == null && detail == null && !geoeffnet)", StringComparison.Ordinal)
            && dispatcher984.Contains("run ended without a summary of its own", StringComparison.Ordinal));
        Check(
            "LG-16: der Merker faellt beim Schliessen, nicht beim Oeffnen",
            dispatcher984.Contains("_dirStartedUp = false;", StringComparison.Ordinal)
            && dispatcher984.Contains("_dirStartedDown = false;", StringComparison.Ordinal));

        // ---- LG-06: LG-06 gilt auch fuer den laufenden Lauf ----------------------------------------
        string dl987 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "DownloadPipeline.cs")).ConfigureAwait(false);
        Check(
            "LG-06: die laufende Anzeige liest dieselben Statistik-Zahlen wie der gespeicherte Zuwachs",
            dl987.Contains("public int StatisticDownloaded =>", StringComparison.Ordinal)
            && dl987.Contains("public int StatisticRejected =>", StringComparison.Ordinal)
            && dl987.Contains("public int StatisticSeasonPacks =>", StringComparison.Ordinal)
            && !dl987.Contains("rejectedDownload: summary.RejectedCandidates", StringComparison.Ordinal));
        Check(
            "LG-06: verworfen ist die Teilmenge der geladenen (), laufend wie gespeichert",
            dl987.Contains("public int StatisticRejected => RejectedFetched;", StringComparison.Ordinal)
            && dl987.Contains("public int StatisticDownloaded => Downloaded;", StringComparison.Ordinal));

        // ---- SR-35/SR-34: abgelegt wird die geparste Antwort, nicht die Seite ---------------------
        string cached993 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Sources", "CachedSearchEngine.cs")).ConfigureAwait(false);
        string registry993 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Sources", "SourceRegistry.cs")).ConfigureAwait(false);
        Check(
            "SR-34: die Huelle sitzt um die Engine, nicht um den Download-Endpunkt",
            cached993.Contains("public sealed class CachedSearchEngine : ISourceEngine", StringComparison.Ordinal)
            && registry993.Contains("Seal(new CachedSearchEngine(new StrikeGuardEngine(new AuditedSourceEngine(", StringComparison.Ordinal)
            && registry993.Contains("=> new SwitchedEngine(inner, config);", StringComparison.Ordinal));
        Check(
            "SR-34: der Schluessel traegt die Frage und die Parser-Fassung",
            cached993.Contains("public static string KeyOf(SourceSearchRequest? request, bool sweepsBothHiSides = false, bool seasonQuestion = false, bool packless = false, bool searchesByName = true)", StringComparison.Ordinal)
            && cached993.Contains("public const string AnswerVersion = \"search:1\";", StringComparison.Ordinal)
            && cached993.Contains("_scope = \"answer:\" + (inner.Capabilities.Key ?? \"source\") + \":\" + AnswerVersion;", StringComparison.Ordinal));
        Check(
            "SR-34: Suche 60 Minuten, leere Antwort 30 Minuten, ein Fehler wird nicht abgelegt",
            cached993.Contains("TimeSpan.FromMinutes(60)", StringComparison.Ordinal)
            && cached993.Contains("TimeSpan.FromMinutes(30)", StringComparison.Ordinal)
            && cached993.Contains("if (answer.Fault is null)", StringComparison.Ordinal));
        Check(
            "SR-34/: die Suche geht breit durch die Huelle, verengt wird nach dem Lesen",
            cached993.Contains("_inner.SearchAsync(wide, ct)", StringComparison.Ordinal)
            && cached993.Contains("Languages = _targets.Count == 0 ? request.Languages : _targets,", StringComparison.Ordinal)
            && cached993.Contains("return Narrow(answer, request);", StringComparison.Ordinal)
            && cached993.Contains("=> _inner.FetchAsync(request, ct);", StringComparison.Ordinal));

        // ---- LG-09: jeder Cache-Zugriff protokolliert, aber nur auf Debug --------------------------
        string arch990 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ArchiveDiskCache.cs")).ConfigureAwait(false);
        string fit990 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Qa", "AudioFitCache.cs")).ConfigureAwait(false);
        Check(
            "LG-09: der Datei-Cache protokolliert Lesen und Schreiben auf Debug, nicht auf Normal",
            arch990.Contains("LogUtil.Detail(_mode, _logger, \"[Sub Scribe-Cache] read hit", StringComparison.Ordinal)
            && arch990.Contains("LogUtil.Detail(_mode, _logger, \"[Sub Scribe-Cache] write", StringComparison.Ordinal)
            && !arch990.Contains("LogUtil.Normal(_logger, \"[Sub Scribe-Cache] hit", StringComparison.Ordinal));
        Check(
            "LG-09: die Ablage der geparsten Antwort protokolliert Lesen, Fehltreffer und Schreiben",
            cached993.Contains("[Sub Scribe-Answer] read hit", StringComparison.Ordinal)
            && cached993.Contains("[Sub Scribe-Answer] read miss", StringComparison.Ordinal)
            && cached993.Contains("[Sub Scribe-Answer] write", StringComparison.Ordinal));
        Check(
            "LG-09: der Klang-Speicher protokolliert Lesen, Schreiben und Loeschen",
            fit990.Contains("read hit", StringComparison.Ordinal)
            && fit990.Contains("read miss", StringComparison.Ordinal)
            && fit990.Contains("reset cleared the store", StringComparison.Ordinal));

        // ---- SR-35: gecacht wird der geparste Abruf, HTML wie JSON -------------------------------
        string handler991 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ApiSearchCacheHandler.cs")).ConfigureAwait(false);
        Check(
            "SR-35: die Untertitel-Schnittstellen haben keine Roh-Regel mehr",
            !handler991.Contains("subdl:search", StringComparison.Ordinal)
            && !handler991.Contains("os:search", StringComparison.Ordinal)
            && !handler991.Contains("subsource:title", StringComparison.Ordinal)
            && !handler991.Contains("subsource:page", StringComparison.Ordinal));
        Check(
            "SR-35: nur die Kennungs-Antworten von TMDb bleiben roh",
            handler991.Contains("tmdb:search", StringComparison.Ordinal)
            && handler991.Contains("tmdb:detail", StringComparison.Ordinal));

        string reset992 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ScribeReset.cs")).ConfigureAwait(false);
        Check(
            "ST-18: die Ablage laesst sich allein leeren — mit Bestaetigung und nur fuer Verwalter",
            reset992.Contains("public IActionResult CacheReset([FromQuery] string confirm = \"\")", StringComparison.Ordinal)
            && reset992.Contains("ApiSearchCache.Clear();", StringComparison.Ordinal)
            && reset992.Contains("confirmation-missing", StringComparison.Ordinal));

        // ---- LG-18: der aufgeschobene Zyklus bekommt eine eigene Zeile ------------------------------
        string coordDatei = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeSchedulerCoordinator.cs")).ConfigureAwait(false);
        string statusDatei = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ScribeStatusController.cs")).ConfigureAwait(false);
        Check(
            "LG-18: the coordinator reports the deferred cycle with its reason and attempt",
            coordDatei.Contains("public (DateTime? DueUtc, string? Why, int Attempt) GetCycleDeferral()", StringComparison.Ordinal)
            && coordDatei.Contains("_refetchFireWhy = \"run holds the lock\"", StringComparison.Ordinal)
            && coordDatei.Contains("public static int RescheduleAttemptLimit => MaxRescheduleAttempts;", StringComparison.Ordinal));
        Check(
            "LG-18: the cycle deferral is NOT smuggled into the worker fire map",
            coordDatei.Contains("Kept out of", StringComparison.Ordinal)
            && coordDatei.Contains("GetPendingFires deliberately", StringComparison.Ordinal)
            && !coordDatei.Contains("result[\"PipelineCycle\"]", StringComparison.Ordinal));
        Check(
            "LG-18/RS-11-Nachtrag 5/6: the answer still carries CycleDue/Why/Attempt/Limit, and the deferred cycle is reported as a FireNext refetch row with Respaced=true and the direction taken from the switches",
            statusDatei.Contains("CycleDue = cycleDue?.ToString(\"O\"", StringComparison.Ordinal)
            && statusDatei.Contains("CycleWhy = cycleWhy", StringComparison.Ordinal)
            && statusDatei.Contains("CycleAttemptLimit = cycleAttemptLimit", StringComparison.Ordinal)
            && statusDatei.Contains("fireNextItems.Add((refetchDirection, \"refetch\", true, cycleDeferral.DueUtc.Value, cycleRetry.RetryCount, cycleRetry.RetryLimit))", StringComparison.Ordinal)
            && statusDatei.Contains("refetchDirection != null", StringComparison.Ordinal)
            && !guiDatei.Contains("id=\"CycleDueLine\"", StringComparison.Ordinal)
            && !guiDatei.Contains("'Next cycle '", StringComparison.Ordinal));
        Check(
            "RS-11-Nachtrag 5/6: the cycle deferral sorts into FireNext like any other entry",
            statusDatei.Contains("fireNextItems.Add((refetchDirection, \"refetch\", true, cycleDeferral.DueUtc.Value, cycleRetry.RetryCount, cycleRetry.RetryLimit))", StringComparison.Ordinal)
            && statusDatei.Contains("fireNextItems.Sort((a, b) => a.At.CompareTo(b.At))", StringComparison.Ordinal));

        // RS-11-Nachtrag 5 (Betreiber 29.12.2026): Kind bleibt die echte Art (day/hour/...);
        // Respaced=true markiert vom Lock verschobene Termine; die Seite haengt " respaced" an.
        Check(
            "RS-11-Nachtrag 5: the coordinator exposes a per-pot reason (direction × day/hour)",
            coordDatei.Contains("public string? GetPendingFireWhy(bool upload, bool isHour)", StringComparison.Ordinal)
            && coordDatei.Contains("public string? GetPendingFireWhy(bool upload)", StringComparison.Ordinal),
            "the per-pot reason probe is missing or the old overload was removed");
        Check(
            "RS-11-Nachtrag 5: the coordinator exposes a raw reason token for maintenance slots",
            coordDatei.Contains("public string? GetMaintenanceFireWhy(string slot)", StringComparison.Ordinal),
            "GetMaintenanceFireWhy is missing");
        Check(
            "RS-11-Nachtrag 5: a lock-busy deferral stamps the moved pot as respaced",
            coordDatei.Contains("_recoveryFireDownloadWhy = \"respaced\";", StringComparison.Ordinal)
            && coordDatei.Contains("_recoveryFireUploadWhy = \"respaced\";", StringComparison.Ordinal)
            && coordDatei.Contains("_hourFireDownloadWhy = \"respaced\";", StringComparison.Ordinal)
            && coordDatei.Contains("_hourFireUploadWhy = \"respaced\";", StringComparison.Ordinal),
            "DeferFire does not tag the deferred pot as respaced");
        Check(
            "RS-11-Nachtrag 5: the controller keeps day/hour kind and adds a Respaced flag",
            statusDatei.Contains("GetPendingFireWhy(upload: false, isHour: false)", StringComparison.Ordinal)
            && statusDatei.Contains("GetPendingFireWhy(upload: false, isHour: true)", StringComparison.Ordinal)
            && statusDatei.Contains("GetPendingFireWhy(upload: true, isHour: false)", StringComparison.Ordinal)
            && statusDatei.Contains("GetPendingFireWhy(upload: true, isHour: true)", StringComparison.Ordinal)
            && statusDatei.Contains("fireNextItems.Add((\"download\", \"day\", dlDayRespaced, dlDay, dlDayRetry.RetryCount, dlDayRetry.RetryLimit))", StringComparison.Ordinal)
            && statusDatei.Contains("fireNextItems.Add((\"download\", \"hour\", dlHourRespaced, dlHour, dlHourRetry.RetryCount, dlHourRetry.RetryLimit))", StringComparison.Ordinal)
            && statusDatei.Contains("fireNextItems.Add((\"upload\", \"day\", ulDayRespaced, ulDay, ulDayRetry.RetryCount, ulDayRetry.RetryLimit))", StringComparison.Ordinal)
            && statusDatei.Contains("fireNextItems.Add((\"upload\", \"hour\", ulHourRespaced, ulHour, ulHourRetry.RetryCount, ulHourRetry.RetryLimit))", StringComparison.Ordinal),
            "the controller does not keep day/hour kind and add Respaced");
        Check(
            "RS-11-Nachtrag 5/6: maintenance slots keep their kind and add Respaced via GetMaintenanceFireWhy",
            statusDatei.Contains("GetMaintenanceFireWhy(\"refresh\")", StringComparison.Ordinal)
            && statusDatei.Contains("GetMaintenanceFireWhy(\"oshash\")", StringComparison.Ordinal)
            && statusDatei.Contains("GetMaintenanceFireWhy(\"postprocess\")", StringComparison.Ordinal)
            && statusDatei.Contains("fireNextItems.Add((\"both\", \"database\", dbRespaced, dbFire.Value, dbRetry.RetryCount, dbRetry.RetryLimit))", StringComparison.Ordinal)
            && statusDatei.Contains("fireNextItems.Add((\"both\", \"oshash\", oshashRespaced, oshashFire.Value, oshashRetry.RetryCount, oshashRetry.RetryLimit))", StringComparison.Ordinal)
            && statusDatei.Contains("fireNextItems.Add((\"upload\", \"postprocess\", ppRespaced, ppFire.Value, ppRetry.RetryCount, ppRetry.RetryLimit))", StringComparison.Ordinal),
            "maintenance slots do not carry Respaced or postprocessing is not upload");
        Check(
            "RS-11-Nachtrag 7: the FireNext DTO carries RetryCount and RetryLimit",
            statusDatei.Contains("x.RetryCount", StringComparison.Ordinal)
            && statusDatei.Contains("x.RetryLimit", StringComparison.Ordinal),
            "RetryCount/RetryLimit is missing from the FireNext payload");
        Check(
            "RS-11-Nachtrag 7: respaced rows read the reschedule count from the coordinator",
            statusDatei.Contains("coord.GetRescheduleCount(slot)", StringComparison.Ordinal)
            && statusDatei.Contains("RescheduleAttemptLimit", StringComparison.Ordinal),
            "respaced rows do not use the reschedule counter");
        Check(
            "RS-11-Nachtrag 7: day/hour rows read the recovery-fire counter and cap",
            statusDatei.Contains("coord.FireCounts(upload)", StringComparison.Ordinal)
            && statusDatei.Contains("DayFireCap(upload)", StringComparison.Ordinal)
            && statusDatei.Contains("HourFireCap(upload)", StringComparison.Ordinal),
            "day/hour rows do not use the fire counter");
        Check(
            "RS-11-Nachtrag 7: rows without a counter report RetryCount=0 and RetryLimit=0",
            statusDatei.Contains("fireNextItems.Add((\"download\", \"arrival\", false, arrivalDown.Value, 0, 0))", StringComparison.Ordinal)
            && statusDatei.Contains("fireNextItems.Add((\"upload\", \"arrival\", false, arrivalUp.Value, 0, 0))", StringComparison.Ordinal),
            "arrival rows carry a non-zero retry counter");

        // RS-11-Nachtrag 6 (operator instruction 29.12.2026): direction in the FireNext table must
        // follow the direction switches, not be hard-wired to "both".
        Check(
            "RS-11-Nachtrag 6: postprocessing is reported as upload direction",
            statusDatei.Contains("fireNextItems.Add((\"upload\", \"postprocess\", ppRespaced, ppFire.Value, ppRetry.RetryCount, ppRetry.RetryLimit))", StringComparison.Ordinal),
            "postprocessing still carries 'both'");
        Check(
            "RS-11-Nachtrag 6: the regular refetch anchor takes its direction from the switches and falls back to both when only library ids are enabled",
            statusDatei.Contains("refetchDirection = cfg.AnyDownloadEnabled && cfg.AnyUploadEnabled ? \"both\"", StringComparison.Ordinal)
            && statusDatei.Contains("cfg.AnyDownloadEnabled ? \"download\"", StringComparison.Ordinal)
            && statusDatei.Contains("cfg.AnyUploadEnabled ? \"upload\"", StringComparison.Ordinal)
            && statusDatei.Contains("cfg.CorrectLibraryIdsEnabled ? \"both\"", StringComparison.Ordinal)
            && statusDatei.Contains("fireNextItems.Add((refetchDirection, \"refetch\", false, refetchFire.Value, refetchRetry.RetryCount, refetchRetry.RetryLimit))", StringComparison.Ordinal),
            "refetch direction is not derived from the switches or ids-only fallback is missing");
        Check(
            "RS-11-Nachtrag 6: refetch is omitted when neither direction is enabled",
            statusDatei.Contains("refetchDirection != null", StringComparison.Ordinal)
            && statusDatei.Contains("if (refetchDirection != null && refetchFire.HasValue)", StringComparison.Ordinal)
            && statusDatei.Contains("if (refetchDirection != null && cycleDeferral.DueUtc.HasValue)", StringComparison.Ordinal),
            "refetch row is not gated by direction switches");
        Check(
            "TM-28: the ids worker is listed in Next activities with the same refetch anchor",
            statusDatei.Contains("if (cfg.CorrectLibraryIdsEnabled)", StringComparison.Ordinal)
            && statusDatei.Contains("fireNextItems.Add((refetchDirection, \"ids\", false, refetchFire.Value, 0, 0))", StringComparison.Ordinal),
            "ids row is missing from the regular refetch anchor");
        Check(
            "TM-28: the ids worker is listed in Next activities for the deferred cycle too",
            statusDatei.Contains("fireNextItems.Add((refetchDirection, \"ids\", true, cycleDeferral.DueUtc.Value, 0, 0))", StringComparison.Ordinal),
            "ids row is missing from the deferred cycle");

        // RS-11-Nachtrag 6: arrival already latches the direction at arm time; verify the gate.
        string dispDatei = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeEventDispatcher.cs")).ConfigureAwait(false);
        Check(
            "RS-11-Nachtrag 6: arrival direction is latched from the active on-arrival switches at arm time",
            dispDatei.Contains("bool upArr = config.AnyUploadEnabled && config.UploadOnArrival;", StringComparison.Ordinal)
            && dispDatei.Contains("bool downArr = config.AnyDownloadEnabled && config.DownloadOnArrival;", StringComparison.Ordinal)
            && dispDatei.Contains("_eventDirection = upArr && downArr ? CycleDirection.Both : upArr ? CycleDirection.UploadOnly : CycleDirection.DownloadOnly;", StringComparison.Ordinal)
            && dispDatei.Contains("bool download = _eventDirection == CycleDirection.Both || _eventDirection == CycleDirection.DownloadOnly;", StringComparison.Ordinal)
            && dispDatei.Contains("bool upload = _eventDirection == CycleDirection.Both || _eventDirection == CycleDirection.UploadOnly;", StringComparison.Ordinal),
            "arrival does not derive its direction flags from the armed switches");

        // -----------------------------------------------------------------------------------------
        // TM-07 (Befund 24.11.2026): "TMDb-Kennung weicht ab" wurde als "es wurde korrigiert"
        // gemeldet, und bei fehlender IMDb im Treffer blieb die ALTE IMDb neben der NEUEN
        // TMDb-Kennung stehen — ein Paar aus zwei Serien (Too Good to Be True: IMDb der 2024er
        // Serie, TMDb-Kennung des 2003er Zweiteilers).
        // -----------------------------------------------------------------------------------------
        var ohneTrefferImdb = Jellyfin.Plugin.SubScribe.Api.TmdbImdbResolver.MergeVerifiedIds(
            "tt30291270", "331627", null, "245996", true, true);
        Check(
            "TM-07: ohne IMDb im Treffer wird die alte IMDb VERWORFEN, nicht mit der neuen TMDb-Kennung gemischt",
            ohneTrefferImdb.Imdb == null && string.Equals(ohneTrefferImdb.Tmdb, "245996", StringComparison.Ordinal),
            $"imdb={ohneTrefferImdb.Imdb ?? "null"} tmdb={ohneTrefferImdb.Tmdb}");

        var gleich = Jellyfin.Plugin.SubScribe.Api.TmdbImdbResolver.MergeVerifiedIds(
            "tt6773088", "250203", "tt6773088", "250203", true, true);
        Check(
            "TM-07: stimmt das Paar ueberein, meldet die Pruefung KEINE Korrektur",
            !gleich.Corrected,
            "Corrected=" + gleich.Corrected);

        var echtAnders = Jellyfin.Plugin.SubScribe.Api.TmdbImdbResolver.MergeVerifiedIds(
            "tt6155146", "66515", "tt6773088", "250203", true, true);
        Check(
            "TM-07: eine wirklich andere Serie liefert beide Kennungen des Treffers und meldet die Korrektur",
            echtAnders.Corrected
            && string.Equals(echtAnders.Imdb, "tt6773088", StringComparison.Ordinal)
            && string.Equals(echtAnders.Tmdb, "250203", StringComparison.Ordinal),
            $"{echtAnders.Imdb}/{echtAnders.Tmdb} corrected={echtAnders.Corrected}");

        var typWechsel = Jellyfin.Plugin.SubScribe.Api.TmdbImdbResolver.MergeVerifiedIds(
            "tt30291270", "245996", "tt30291270", "245996", false, true);
        Check(
            "TM-07: auch ein Typwechsel (Serie zu Film und zurueck) gilt als Korrektur",
            typWechsel.Corrected && !typWechsel.IsSeries,
            "Corrected=" + typWechsel.Corrected + " IsSeries=" + typWechsel.IsSeries);

        // Befund 31.12.2026: 431 Episoden verloren ihre IMDb-Id, weil bei gleicher TMDb-Id die
        // leere TMDb-Antwort die bestehende IMDb-Id ueberschrieben hat. Neu: gleiche TMDb-Id +
        // keine IMDb-Id von TMDb -> Jellyfins IMDb-Id bleibt, keine Korrektur.
        var gleichOhneImdb = Jellyfin.Plugin.SubScribe.Api.TmdbImdbResolver.MergeVerifiedIds(
            "tt36885662", "291084", null, "291084", true, true);
        Check(
            "TM-07: gleiche TMDb-Id und keine IMDb-Id von TMDb -> Jellyfins IMDb bleibt stehen, keine Korrektur",
            !gleichOhneImdb.Corrected
            && string.Equals(gleichOhneImdb.Imdb, "tt36885662", StringComparison.Ordinal)
            && string.Equals(gleichOhneImdb.Tmdb, "291084", StringComparison.Ordinal),
            $"imdb={gleichOhneImdb.Imdb ?? "null"} tmdb={gleichOhneImdb.Tmdb} corrected={gleichOhneImdb.Corrected}");

        // Rueckholen der 431: ein Item mit TMDb-Id und ohne IMDb-Id bekommt die IMDb-Id ueber
        // ResolveImdbAsync wieder, und MergeVerifiedIds meldet Corrected=true.
        var recoverResolver = new TmdbImdbResolver(new HttpClient(new RecoverImdbTmdbHandler()), "recover-key");
        string? recoveredImdb = await recoverResolver.ResolveImdbAsync("291084", true, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-07: ResolveImdbAsync liefert die IMDb-Id aus /external_ids, wenn das Detail-Endpoint keine nennt",
            string.Equals(recoveredImdb, "tt36885662", StringComparison.Ordinal),
            "recovered=" + (recoveredImdb ?? "null"));

        var recoveredMerge = Jellyfin.Plugin.SubScribe.Api.TmdbImdbResolver.MergeVerifiedIds(
            null, "291084", recoveredImdb, "291084", true, true);
        Check(
            "TM-07: Item ohne IMDb bekommt die gelieferte IMDb-Id gesetzt und meldet Corrected=true",
            recoveredMerge.Corrected
            && string.Equals(recoveredMerge.Imdb, "tt36885662", StringComparison.Ordinal),
            $"imdb={recoveredMerge.Imdb ?? "null"} corrected={recoveredMerge.Corrected}");

        // Leere Cache-Werte duerfen nicht als Antwort geliefert werden: ein leerer erster Aufruf
        // wird nicht gecacht, der zweite Aufruf holt frisch.
        var emptyCacheResolver = new TmdbImdbResolver(new HttpClient(new EmptyCacheTmdbHandler()), "empty-cache-key");
        string? firstEmpty = await emptyCacheResolver.ResolveImdbAsync("291085", true, CancellationToken.None).ConfigureAwait(false);
        string? secondFull = await emptyCacheResolver.ResolveImdbAsync("291085", true, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-07: ein leerer Cache-Wert wird nicht zurueckgegeben; der zweite Aufruf holt frisch",
            string.IsNullOrWhiteSpace(firstEmpty) && string.Equals(secondFull, "tt36885663", StringComparison.Ordinal),
            $"first={firstEmpty ?? "null"} second={secondFull ?? "null"}");

#pragma warning disable CA1849 // Pruefpfad, kein Serverpfad: die Dateien werden je einmal gelesen.
        var resolverQuelle = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/TmdbImdbResolver.cs"));
        var resetQuelle = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeReset.cs"));
#pragma warning restore CA1849
        Check(
            "TM-07: die alte Mischzeile ist weg — der Resolver entscheidet ueber MergeVerifiedIds",
            resolverQuelle.Contains("var entschieden = MergeVerifiedIds(", StringComparison.Ordinal)
            && !resolverQuelle.Contains("return (strict.Imdb ?? jfImdb, strict.Tmdb, strict.IsSeries, true);", StringComparison.Ordinal),
            "Rueckgabe kommt aus der reinen Rechnung");

        // -----------------------------------------------------------------------------------------
        // TM-05 (31.12.2026): die ID-Pruefung nimmt die Datei-Laufzeit mit und haelt sie gegen
        // das Toleranzband aus DownloadRuntimeToleranceSharePercent, damit Titel+Jahr-Treffer mit
        // unterschiedlicher Laufzeit nicht mehr die falsche Kennung bestaetigen.
        // -----------------------------------------------------------------------------------------
        var runtimeTmdb = new TmdbImdbResolver(new HttpClient(new RuntimeTmdbHandler()), "runtime-key");

        // 119,9-min-Datei, Jellyfin traegt die 85-min-Kennung: die 120-min-Kennung deckt die Datei.
        var runtimeKorrektur = await runtimeTmdb.VerifyIdsAgainstTmdbAsync(
            "tt44071505", "1749825", "Ebenezer A Christmas Carol", 2026, false,
            (long)(119.9 * 60), 12, null, null, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-05: zwei Treffer (85/120 min) und eine 119,9-min-Datei korrigieren auf die 120-min-Kennung",
            runtimeKorrektur.Corrected
            && string.Equals(runtimeKorrektur.Tmdb, "1567605", StringComparison.Ordinal),
            $"tmdb={runtimeKorrektur.Tmdb} corrected={runtimeKorrektur.Corrected}");

        // 85-min-Datei passt zur 85-min-Kennung, keine Korrektur.
        var runtimeBestaetigt = await runtimeTmdb.VerifyIdsAgainstTmdbAsync(
            "tt44071505", "1749825", "Ebenezer A Christmas Carol", 2026, false,
            85L * 60, 12, null, null, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-05: passt die bisherige Kennung zur Datei-Laufzeit, bleibt sie unveraendert",
            !runtimeBestaetigt.Corrected
            && string.Equals(runtimeBestaetigt.Tmdb, "1749825", StringComparison.Ordinal),
            $"tmdb={runtimeBestaetigt.Tmdb} corrected={runtimeBestaetigt.Corrected}");

        // Mit 12 % deckt 120 min eine 112-min-Datei, mit 5 % (ueber dem Film-Floor) nicht.
        var runtime12 = await runtimeTmdb.VerifyIdsAgainstTmdbAsync(
            "tt44071505", "1749825", "Ebenezer A Christmas Carol", 2026, false,
            112L * 60, 12, null, null, CancellationToken.None).ConfigureAwait(false);
        var runtime5 = await runtimeTmdb.VerifyIdsAgainstTmdbAsync(
            "tt44071505", "1749825", "Ebenezer A Christmas Carol", 2026, false,
            112L * 60, 5, null, null, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-05: das Toleranzband kommt aus der Runtime tolerance share (12 % deckt, 5 % nicht)",
            runtime12.Corrected && !runtime5.Corrected,
            $"12% corrected={runtime12.Corrected}, 5% corrected={runtime5.Corrected}");

        // Treffer ohne runtime-Feld: keine Korrektur auf Verdacht.
        var runtimeUnbekannt = await runtimeTmdb.VerifyIdsAgainstTmdbAsync(
            "tt00000002", "1567606", "Ebenezer Unknown Runtime", 2026, false,
            119L * 60, 12, null, null, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-05: ohne runtime beim TMDb-Treffer wird nicht auf Verdacht korrigiert",
            !runtimeUnbekannt.Corrected
            && string.Equals(runtimeUnbekannt.Tmdb, "1567606", StringComparison.Ordinal),
            $"tmdb={runtimeUnbekannt.Tmdb} corrected={runtimeUnbekannt.Corrected}");

        // Mehrere Treffer im Toleranzband: der naechstgelegene gewinnt, nicht der zuerst gelistete.
        var runtimeNearest = await runtimeTmdb.VerifyIdsAgainstTmdbAsync(
            "tt00000000", "1111111", "Runtime Nearest Test", 2026, false,
            120L * 60, 12, null, null, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-05: bei mehreren deckenden Treffern gewinnt der naechstgelegene (120 min, nicht 118 min)",
            runtimeNearest.Corrected
            && string.Equals(runtimeNearest.Tmdb, "1567608", StringComparison.Ordinal),
            $"tmdb={runtimeNearest.Tmdb} corrected={runtimeNearest.Corrected}");

        // Gleicher Abstand: der fruehere Treffer in der Liste bleibt.
        var runtimeTie = await runtimeTmdb.VerifyIdsAgainstTmdbAsync(
            "tt00000000", "1111111", "Runtime Tie Test", 2026, false,
            120L * 60, 12, null, null, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-05: bei gleichem Abstand zur Dateilaufzeit bleibt der erste Treffer",
            runtimeTie.Corrected
            && string.Equals(runtimeTie.Tmdb, "1567609", StringComparison.Ordinal),
            $"tmdb={runtimeTie.Tmdb} corrected={runtimeTie.Corrected}");

        // TM-05 (31.12.2026): bei Serien wird die Laufzeit der KONKRETEN Episode geholt, nicht der
        // Serien-Mittelwert. Die Datei ist 45 min; die Serienangabe meldet 60 min und waere damit
        // knapp ausserhalb des Toleranzbands, die Episodenangabe fuer S02E03 meldet 45 min und deckt.
        var runtimeEpisode = await runtimeTmdb.VerifyIdsAgainstTmdbAsync(
            "tt00000100", "1111111", "Runtime Episode Series", 2026, true,
            45L * 60, 12, 2, 3, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-05: bei Serien holt die ID-Pruefung die Laufzeit der konkreten Episode",
            runtimeEpisode.Corrected
            && string.Equals(runtimeEpisode.Tmdb, "1567611", StringComparison.Ordinal),
            $"tmdb={runtimeEpisode.Tmdb} corrected={runtimeEpisode.Corrected}");

        // Gegenfall: das Episoden-Endpunkt liefert 404, es bleibt beim Serien-Mittelwert.
        var runtimeEpisodeFallback = await runtimeTmdb.VerifyIdsAgainstTmdbAsync(
            "tt00000200", "1111111", "Runtime Episode Fallback", 2026, true,
            60L * 60, 12, 1, 1, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-05: fehlende Episoden-Laufzeit faellt auf den Serien-Mittelwert zurueck",
            runtimeEpisodeFallback.Corrected
            && string.Equals(runtimeEpisodeFallback.Tmdb, "1567612", StringComparison.Ordinal),
            $"tmdb={runtimeEpisodeFallback.Tmdb} corrected={runtimeEpisodeFallback.Corrected}");

        // Ohne Datei-Laufzeit entscheidet der strenge Titel+Jahr-Treffer (Einstieg einer Methode).
        var strictViaVerified = await runtimeTmdb.ResolveVerifiedIdsAsync(
            "Ebenezer A Christmas Carol", 2026, false,
            runtimeSeconds: null, sharePercent: 12, null, null, CancellationToken.None).ConfigureAwait(false);
        Check(
            "TM-05: ohne Datei-Laufzeit entscheidet der strenge Titel+Jahr-Treffer",
            strictViaVerified.Found
            && string.Equals(strictViaVerified.Tmdb, "1749825", StringComparison.Ordinal),
            $"tmdb={strictViaVerified.Tmdb} found={strictViaVerified.Found}");

        // -----------------------------------------------------------------------------------------
        // ST-38: die Staffelurteile vergessen. Sie haengen am Schluessel imdb|staffel|sprachtag;
        // nach einer Identitaetskorrektur sind die alten Zeilen unerreichbar, blockieren aber den
        // Blick in die Tabelle und wachsen weiter.
        // -----------------------------------------------------------------------------------------
        Check(
            "ST-38: der Reset kennt den Bereich \"pack\" und vergisst die Staffelurteile",
            resetQuelle.Contains("scope.Equals(\"pack\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && resetQuelle.Contains("PackSeasonStore.ClearAll()", StringComparison.Ordinal)
            && resetQuelle.Contains("PackSeasonStore.ClearSeason(imdb, season)", StringComparison.Ordinal),
            "scope=pack, wahlweise auf eine Serie/Staffel begrenzt");
        Check(
            "ST-38: ohne Kennung fallen alle Urteile, mit Kennung nur die einer Serie",
            resetQuelle.Contains("string.IsNullOrWhiteSpace(imdb)" + Environment.NewLine + "                    ? Registry.PackSeasonStore.ClearAll()", StringComparison.Ordinal),
            "ClearAll oder ClearSeason(imdb, season)");
        Check(
            "ST-38: der Reset nennt die Zahl der vergessenen Urteile",
            resetQuelle.Contains("{Count} stored season verdict(s) forgotten", StringComparison.Ordinal)
            && resetQuelle.Contains("forgotten = vergessen", StringComparison.Ordinal),
            "Antwort und Logzeile tragen die Zahl");
        Check(
            "ST-38: der andere Bereich (upload) bleibt unberuehrt — ein Pack-Reset laedt nichts neu hoch",
            resetQuelle.Contains("else if (scope.Equals(\"upload\", StringComparison.OrdinalIgnoreCase))", StringComparison.Ordinal)
            && resetQuelle.IndexOf("scope.Equals(\"pack\"", StringComparison.Ordinal)
               != resetQuelle.IndexOf("scope.Equals(\"upload\"", StringComparison.Ordinal),
            "getrennte Zweige");

        // -----------------------------------------------------------------------------------------
        // ST-38: eine Staffel vollstaendig aus dem Store nehmen. Der Store fuehrt zu einer Staffel
        // ein Geflecht (Dateien, Spuren, Beiwerk, Marken-Gridfilm, Behaelter, Urteile, ausgestrahlte
        // Folgen, Absagen am Medienhash, Titel-Erschoepfung am quelle|titel-Schluessel) — eine
        // Tabelle zu leeren laesst den Rest stehen, und der naechste Lauf haelt die Staffel weiter
        // fuer erledigt.
        // -----------------------------------------------------------------------------------------
#pragma warning disable CA1849 // Pruefpfad, kein Serverpfad.
        var purgeQuelle = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/SeasonPurge.cs"));
#pragma warning restore CA1849
        Check(
            "ST-38: der Purge zaehlt zehn Tabellen — Dateien, Spuren, Beiwerk, Marken, Verweise, Behaelter, Urteile, ausgestrahlte Folgen, Absagen, Titelfehler",
            new[] { "\"files\"", "\"tracks\"", "\"sidecars\"", "\"uploads\"", "\"references\"", "\"packs\"", "\"season verdicts\"", "\"aired counts\"", "\"source refusals\"", "\"title failures\"" }
                .All(k => purgeQuelle.Contains("zahlen[" + k + "]", StringComparison.Ordinal)),
            "zehn Schluessel in der Zaehlung");
        Check(
            "ST-38: die Kinder fallen vor den Eltern — Marken zuerst, Dateien zuletzt",
            purgeQuelle.IndexOf("db.UploadRows.RemoveRange(hochgeladen)", StringComparison.Ordinal) < purgeQuelle.IndexOf("db.FileRows.RemoveRange(dateien)", StringComparison.Ordinal)
            && purgeQuelle.IndexOf("db.TrackRows.RemoveRange(spuren)", StringComparison.Ordinal) < purgeQuelle.IndexOf("db.FileRows.RemoveRange(dateien)", StringComparison.Ordinal),
            "Uploads und Spuren vor den Dateien");
        Check(
            "ST-38: dryRun zaehlt nur und loescht nichts",
            purgeQuelle.Contains("if (dryRun)" + Environment.NewLine + "            {" + Environment.NewLine + "                return (zahlen, false);", StringComparison.Ordinal),
            "Rueckkehr vor jedem RemoveRange");
        Check(
            "ST-38: Absagen werden ueber den Medienhash gefunden, Urteile ueber den Staffelprafix",
            purgeQuelle.Contains("SourceRefusalRows.Where(r => r.Id.StartsWith(praefix))", StringComparison.Ordinal)
            && purgeQuelle.Contains("PackSeasonRows.Where(r => r.Id.StartsWith(urteilPraeferenz))", StringComparison.Ordinal),
            "Hash und Schluessel statt Spaltenraten");
        Check(
            "ST-38: keine Abfrage auf das ungemappte FileId — Spuren und Beiwerk werden ueber ihre eigene Kennung gefunden",
            !purgeQuelle.Contains(".FileId ==", StringComparison.Ordinal)
            && !purgeQuelle.Contains("x.FileId", StringComparison.Ordinal)
            && purgeQuelle.Contains("db.TrackRows.Where(t => t.TrackId.StartsWith(praefix))", StringComparison.Ordinal),
            "TrackId traegt die Dateikennung (#yyyyy#zzz, ST-20)");
        Check(
            "ST-38: der Reset bietet den Bereich \"season\" mit dry an, und der Store wird angehaengt",
            resetQuelle.Contains("scope.Equals(\"season\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && resetQuelle.Contains("Registry.SeasonPurge.Purge(imdb, season, dry)", StringComparison.Ordinal)
#pragma warning disable CA1849 // Pruefpfad.
            && File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Plugin.cs")).Contains("SeasonPurge.Attach(db)", StringComparison.Ordinal),
#pragma warning restore CA1849
            "scope=season, dry-Parameter, Attach in Plugin.cs");

        // -----------------------------------------------------------------------------------------
        // ST-39: die Sprachauskunft der Quelle gehoert VOR das Sammeln. Stand sie nur im
        // Sende-Schritt, entpackte der Sammler die ganze Staffel fuer eine Quelle, die den Behaelter
        // nie annehmen kann — und das Paar blieb offen, weil nie etwas abgelehnt wurde.
        // -----------------------------------------------------------------------------------------
#pragma warning disable CA1849 // Pruefpfad, kein Serverpfad.
        var koordinatorQuelle = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"));
        var pipelineQuelle = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
#pragma warning restore CA1849
        Check(
            "ST-39: der Sammler nimmt Quellen ohne die Sprache VOR dem Sammeln aus dem Slot",
            koordinatorQuelle.Contains("var sprachLos = ohnePack.Where(s => !Sources.SourceLanguages.NimmtSprache(s, lang)).ToList();", StringComparison.Ordinal)
            && koordinatorQuelle.Contains("var fehlt = ohnePack.Where(s => Sources.SourceLanguages.NimmtSprache(s, lang)).ToList();", StringComparison.Ordinal),
            "sprachLos und fehlt getrennt aus ohnePack");
        Check(
            "ST-39: bleibt keine Quelle, wird nichts gesammelt und der Grund genannt",
            koordinatorQuelle.Contains("no source carries this language ({Sources}), nothing is extracted (ST-39)", StringComparison.Ordinal)
            && koordinatorQuelle.Contains("if (fehlt.Count == 0)", StringComparison.Ordinal),
            "eine Zeile je Paar, kein Entpacken");
        Check(
            "ST-39: das HasPack-Tor darueber meldet weiter 'already up as a pack' — erst ohnePack.Count == 0",
            koordinatorQuelle.Contains("if (ohnePack.Count == 0)", StringComparison.Ordinal)
            && koordinatorQuelle.IndexOf("if (ohnePack.Count == 0)", StringComparison.Ordinal)
               < koordinatorQuelle.IndexOf("no source carries this language", StringComparison.Ordinal),
            "Reihenfolge: Behaelter vorhanden, dann Sprache");
        Check(
            "ST-39: der Einzelweg fragt dieselbe Auskunft schon vor der Extraktion (AnyUploadSourceStillWants)",
            pipelineQuelle.Contains("alsoTakes: key => Api.Endpoints.Provenance.Provider(key) is { } quelle", StringComparison.Ordinal)
            && pipelineQuelle.Contains("&& NimmtSprache(quelle, language, isSeries)", StringComparison.Ordinal)
            && pipelineQuelle.IndexOf("if (!AnyUploadSourceStillWants(mediaHash, lang, streamHi, isSeries, subPos))", StringComparison.Ordinal) > 0,
            "Einzelpaare entscheiden vor dem Entpacken");

        // -----------------------------------------------------------------------------------------
        // ST-34 (Betreiber 24.11.2026: "Ampel bitte auf die alten Texte zurueck. English. Keine
        // thematische Ueberschneidungen mit den Balken"): die Selbstauskunft der Quellen spricht
        // wieder Englisch wie vor dem dritten Vertrag, und die SubDL-Ampel wiederholt NICHT die
        // Kontingentzahlen — die stehen in den Balken darueber.
        // -----------------------------------------------------------------------------------------
#pragma warning disable CA1849 // Pruefpfad, kein Serverpfad.
        var subdlStatusQuelle = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlStatus.cs"));
        var reachQuelle = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/ReachabilityStatus.cs"));
#pragma warning restore CA1849
        Check(
            "ST-34: die SubDL-Ampel nennt keine Kontingentzahlen mehr — nur 'reachable'",
            subdlStatusQuelle.Contains(": \"reachable\")", StringComparison.Ordinal)
            && !subdlStatusQuelle.Contains("SearchUsed}/{zahlen.SearchLimit}", StringComparison.Ordinal)
            && !subdlStatusQuelle.Contains("DownloadsUsed}/{zahlen.DownloadsLimit}", StringComparison.Ordinal),
            "Zahlen gehoeren in die Balken");
        Check(
            "ST-34: die Erreichbarkeits-Ampel sagt 'reachable', nicht 'erreichbar (HTTP 200)'",
            reachQuelle.Contains("? \"reachable\" :", StringComparison.Ordinal)
            && reachQuelle.Contains("$\"HTTP {code}\"", StringComparison.Ordinal)
            && !reachQuelle.Contains("\"erreichbar", StringComparison.Ordinal),
            "Code nur, wenn er etwas zu sagen hat");
        Check(
            "ST-34: die Login-Ampel nennt die drei Faelle englisch, Erfolg ist 'OK'",
            subdlStatusQuelle.Contains("meldung = \"OK\";", StringComparison.Ordinal)
            && subdlStatusQuelle.Contains("\"wrong username/password\"", StringComparison.Ordinal)
            && subdlStatusQuelle.Contains("\"not authorized — check API key\"", StringComparison.Ordinal)
            && subdlStatusQuelle.Contains("\"rate-limited — try again later\"", StringComparison.Ordinal),
            "falsches Passwort, falscher Schluessel, zu schnell");
        Check(
            "ST-34: im Statusweg steht kein deutscher Meldungstext mehr",
            !new[] { subdlStatusQuelle, reachQuelle }.Any(q => q.Contains("Message: \"kein", StringComparison.Ordinal)
                || q.Contains("Message: \"die API", StringComparison.Ordinal)
                || q.Contains("meldung = \"angemeldet\"", StringComparison.Ordinal)),
            "Englisch wie vor dem dritten Vertrag");

        // ---- 22. CF-23: das Plugin misst seinen eigenen Speicher ----------------------------
        // Anlass: die Behauptung "Jellyfin frisst RAM, und davon das Plugin unkontrolliert" liess
        // sich von aussen nicht pruefen — es gab keine Zahl aus dem Prozess. Der Diagnose-Endpunkt
        // fuehrt sie jetzt: GC-Heap, Arbeitsseite, private Bytes, GC-Zaehler und die Zeilen, die der
        // geteilte Kontext mitfuehrt. Ohne TrackedRows waere der groesste eigene Posten unsichtbar.
        string diagQuelle = await File.ReadAllTextAsync(Path.Combine(
            root, "Jellyfin.Plugin.SubdlSync", "Api", "ScribeDiagnosticsController.cs")).ConfigureAwait(false);
        Check(
            "CF-23: the diagnostics endpoint reports the process memory it lives in (GcHeap, WorkingSet, Private, Gen0-2, TrackedRows)",
            diagQuelle.Contains("private static object ReadMemory(", StringComparison.Ordinal)
            && diagQuelle.Contains("GcHeapBytes = GC.GetTotalMemory(false)", StringComparison.Ordinal)
            && diagQuelle.Contains("WorkingSetBytes = Environment.WorkingSet", StringComparison.Ordinal)
            && diagQuelle.Contains("PrivateBytes = System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64", StringComparison.Ordinal)
            && diagQuelle.Contains("Gen2 = GC.CollectionCount(2)", StringComparison.Ordinal),
            "vier Zahlen und drei Zaehler");
        Check(
            "CF-23: and it counts the tracked rows of the shared context — the biggest item the plugin holds itself",
            // RS-19: dieselbe Zahl, seit 12.4.2.72 unter dem gemeinsamen Schloss gelesen.
            (diagQuelle.Contains("TrackedRows = TrackedRowCount(db.Context)", StringComparison.Ordinal)
             || diagQuelle.Contains("TrackedRows = TrackedRowCount(db)", StringComparison.Ordinal))
            && diagQuelle.Contains("return db.ChangeTracker.Entries().Count();", StringComparison.Ordinal),
            "ChangeTracker am geteilten Kontext");
        Check(
            "CF-23: the reading takes no forced collection — it must not change what it measures",
            !diagQuelle.Contains("GC.Collect()", StringComparison.Ordinal)
            && diagQuelle.Contains("GC.GetTotalMemory(false)", StringComparison.Ordinal),
            "kein GC.Collect im Endpunkt");

        // ---- 23. CF-23: der Leser liest ohne Gedaechtnis --------------------------------------
        // Anlass: der Diagnose-Endpunkt holte Tracks, Sidecars und Files ueber den Schreibweg, der die
        // ganze Tabelle tracked und fuer die Lebensdauer des geteilten Kontexts haelt — rund 13.000
        // Zeilen, die erst ein Neustart freigab. Ein Leser darf nichts hinterlassen; der Schreibweg
        // bleibt, wo geschrieben wird.
        string speicherQuelle = await File.ReadAllTextAsync(Path.Combine(
            root, "Jellyfin.Plugin.SubdlSync", "Data", "ScribeDbContext.cs")).ConfigureAwait(false);
        Check(
            "CF-23: the store offers a read-only snapshot that neither tracks nor fills the row memory",
            speicherQuelle.Contains("public List<TEntity> ReadOnlySnapshot()", StringComparison.Ordinal)
            && speicherQuelle.Contains("return _db.Set<TEntity>().AsNoTracking().ToList();", StringComparison.Ordinal),
            "ReadOnlySnapshot ohne Verfolgung");
        Check(
            "CF-23: and a count that does not pull the rows into the context at all",
            speicherQuelle.Contains("public int CountReadOnly()", StringComparison.Ordinal)
            && speicherQuelle.Contains("return _db.Set<TEntity>().Count();", StringComparison.Ordinal),
            "CountReadOnly");
        Check(
            "CF-23: the diagnostics endpoint reads every big area through the read-only path",
            !diagQuelle.Contains("db.Tracks.FindAll()", StringComparison.Ordinal)
            && !diagQuelle.Contains("db.Sidecars.FindAll()", StringComparison.Ordinal)
            && !diagQuelle.Contains("db.Files.FindAll()", StringComparison.Ordinal)
            && !diagQuelle.Contains("db.Counters.FindAll()", StringComparison.Ordinal)
            && diagQuelle.Contains("db.Tracks.ReadOnlySnapshot()", StringComparison.Ordinal)
            && diagQuelle.Contains("db.Sidecars.ReadOnlySnapshot()", StringComparison.Ordinal)
            && diagQuelle.Contains("db.Files.ReadOnlySnapshot()", StringComparison.Ordinal)
            && diagQuelle.Contains("db.Oshashes.CountReadOnly()", StringComparison.Ordinal),
            "kein FindAll mehr im Endpunkt");
        Check(
            "CF-23: and it says in the log what the read cost — rows, milliseconds, tracked rows afterwards",
            diagQuelle.Contains("Stopwatch.StartNew()", StringComparison.Ordinal)
            && diagQuelle.Contains("Pipeline.LogUtil.Detail(", StringComparison.Ordinal)
            && diagQuelle.Contains("{Tracked} row(s) tracked after it (CF-23)", StringComparison.Ordinal),
            "Debug-Zeile je Abruf");

        // ---- 24. ST-46: die Sperre ist eine Pause, kein Ende --------------------------------
        // Anlass: der Bediener sagte am 27.11.2026 „Naja, nach 7 Tagen könnte man erneut schauen." Bis
        // dahin hielt eine Titelsperre fuer immer, und weil ein geschlossener Titel die Leiter
        // ueberspringt, konnte ihn ausser einem Reset nichts mehr oeffnen. Die Pause wird gerechnet,
        // nicht geplant: kein Timer, keine zweite Tabelle. Operator 31.12.2026: erste Stufe 12 Stunden.
        var sperrPause = Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.CloseLadder[0];
        var geschlossen = new DateTime(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);
        var beiSchluesselA = Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.ReopenAt(geschlossen, "tvsubtitles|tt0133093");
        var nochmalA = Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.ReopenAt(geschlossen, "tvsubtitles|tt0133093");
        int versatzMinuten = (int)(beiSchluesselA - geschlossen - sperrPause).TotalMinutes;
        Check(
            "ST-46: a closed title stays closed for the first ladder rung, and the probe never opens before that",
            sperrPause == TimeSpan.FromHours(12) && beiSchluesselA >= geschlossen + sperrPause,
            $"{sperrPause.TotalHours:0} Stunde(n), frueheste Probe {beiSchluesselA:HH:mm}");
        Check(
            "ST-46: the probe is spread over a few hours, and the offset is derived from the lock key so it does not wander",
            versatzMinuten >= 0
            && versatzMinuten < Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.ProbeSpreadHours * 60
            && beiSchluesselA == nochmalA,
            $"Versatz {versatzMinuten} min, zweimal gelesen = gleich");
        var versaetze = new HashSet<int>();
        for (int i = 0; i < 200; i++)
        {
            var zeit = Jellyfin.Plugin.SubScribe.Registry.TitleFailureStore.ReopenAt(geschlossen, "tvsubtitles|tt" + i.ToString("D7", System.Globalization.CultureInfo.InvariantCulture));
            versaetze.Add((int)(zeit - geschlossen - sperrPause).TotalMinutes);
        }

        Check(
            "ST-46: closed titles do not all ask in the same minute — the spread really spreads",
            versaetze.Count >= 150 && versaetze.Max() - versaetze.Min() > 180,
            $"{versaetze.Count} verschiedene Versaetze ueber {versaetze.Max() - versaetze.Min()} min");

        string leiter771 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "TitleLadder.cs"));
        string store771 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Registry", "TitleFailureStore.cs"));
        Check(
            "ST-46: a probe is one attempt and not four, and both ends say so in the log",
            leiter771.Contains("TitleFailureStore.IsProbe(quelle, titelId)", StringComparison.Ordinal)
            && store771.Contains("public static bool IsProbe(string source, string titleId)", StringComparison.Ordinal)
            && store771.Contains("reopened for a probe after {Days:0} day(s)", StringComparison.Ordinal)
            && store771.Contains("closed ({Closings}) {Until}", StringComparison.Ordinal),
            "ein Zug bei der Probe, zwei Logzeilen");

        // ---- 25. TM-20 bis TM-21: die eine TMDb-Ablage -------------------------------------
        // Anlass: drei halbe Speicher (Resolver-Fragen, HTTP-Kette, Staffel-Index) mit einer Tabelle und
        // globalen Fristen. Gemessen am 27.11.2026: eine Suche 2.327 B, ein Serien-Detail 55.963 B, die
        // Tatsache daraus 66 B. Jetzt: eigene Datei, Tatsachen und Rohantworten getrennt, Fristen nach Art.
        Check(
            "TM-20: an identifier TMDb stated lives a year, a guessed one a month, a miss a day, anything else half a year",
            Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.LifetimeOfFact(Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated, "tt0133093") == TimeSpan.FromDays(365)
            && Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.LifetimeOfFact(Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierGuessed, "603") == TimeSpan.FromDays(30)
            && Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.LifetimeOfFact(Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.Details, "136") == TimeSpan.FromDays(180)
            && Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.LifetimeOfFact(Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated, null) == TimeSpan.FromMinutes(30),
            "365 / 30 / 180 Tage, Niete 30 Minuten (TM-20)");
        Check(
            "TM-20: a search answer is kept one day, every other raw answer three",
            Jellyfin.Plugin.SubScribe.Api.ApiSearchCacheHandler.Policy(new Uri("https://api.themoviedb.org/3/search/tv?query=x"))?.Ttl == TimeSpan.FromDays(1)
            && Jellyfin.Plugin.SubScribe.Api.ApiSearchCacheHandler.Policy(new Uri("https://api.themoviedb.org/3/tv/1416?language=de-DE"))?.Ttl == TimeSpan.FromDays(3),
            "Suche 1 Tag, sonst 3");
        Check(
            "TM-20: a question by number counts as stated, a question carrying a title as guessed",
            Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.KindOfQuestion("id:1416|S") == Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated
            && Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.KindOfQuestion("imdb:tt0133093|S") == Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated
            && Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.KindOfQuestion("movie:603|M") == Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated
            && Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.KindOfQuestion("multi:CUNK ON CINEMA|2026|strict|S") == Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierGuessed
            && Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.KindOfQuestion("q:CUNK ON CINEMA|2026|M") == Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierGuessed,
            "Schluessel entscheidet, nicht der Aufrufer");

        // Echter Durchlauf gegen eine eigene Datei: schreiben, lesen, Niete, putzen.
        string ablageOrdner773 = Path.Combine(Path.GetTempPath(), "tmdbcache-" + Guid.NewGuid().ToString("N"));
        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Attach(ablageOrdner773, null);
        bool angelegt773 = Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Enabled
            && File.Exists(Path.Combine(ablageOrdner773, Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.FileName));
        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.PutFact(Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated, "id:1416|S", "tt0133093");
        bool treffer = Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.TryGetFact(Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated, "id:1416|S", out string? gelesen773);
        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.PutFact(Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated, "id:999999999|S", null);
        bool niete773 = Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.TryGetFact(Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated, "id:999999999|S", out string? leer773);
        var stand773 = Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Stats();
        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Clear();
        var nachClear773 = Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Stats();
        bool geputzt773 = Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Enabled
            && nachClear773.FactRows == 0
            && File.Exists(Path.Combine(ablageOrdner773, Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.FileName));
        Check(
            "TM-20: the shelf is one file of its own, it keeps a fact, it knows a miss, and a purge removes the file",
            angelegt773 && treffer && gelesen773 == "tt0133093" && niete773 && leer773 == null && geputzt773,
            $"angelegt {angelegt773}, Treffer \"{gelesen773}\", Niete {niete773}, geputzt {geputzt773}");
        Check(
            "TM-21: it reports its state — rows and bytes per kind, file size, both ceilings",
            stand773.Enabled
            && stand773.FactRows >= 2
            && stand773.FactBytes > 0
            && stand773.FileBytes > 0
            && stand773.CeilingBytes == 128L * 1024 * 1024
            && stand773.ByScope.ContainsKey("fact:" + Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated)
            && Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.MemoryMirrorCap == 5000,
            $"{stand773.FactRows} Zeile(n), {stand773.FactBytes} B, Datei {stand773.FileBytes} B");

        string lauf964 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "DownloadPipeline.cs"));
        Check(
            "ST-04: ein Download-Lauf raeumt Archiv, Klang-Signaturen und Antworten einmal im finally",
            lauf964.Contains("_api.ArchiveDiskCache.Trim()", StringComparison.Ordinal)
            && lauf964.Contains("Qa.AudioFitCache.PruneFile(", StringComparison.Ordinal)
            && lauf964.Contains("Api.ApiSearchCache.Trim()", StringComparison.Ordinal)
            && lauf964.Contains("Ablagen nach dem Lauf geraeumt", StringComparison.Ordinal),
            "drei Ablagen, eine Stelle, im finally");

        string speicher967 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeEventDispatcher.cs"));
        string tracker967 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Data", "ScribeDbContext.cs"));
        Check(
            "QA-05: fuenf Retainer geschlossen (Kennungen statt BaseItem, Tracker-Freigabe, vier Deckel, subf2m-Anfrage)",
            speicher967.Contains("_pendingEventIds ??= new System.Collections.Generic.HashSet<string>", StringComparison.Ordinal)
            && !speicher967.Contains("List<MediaBrowser.Controller.Entities.BaseItem>? _pendingEventItems", StringComparison.Ordinal)
            && tracker967.Contains("public void ReleaseTracker()", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "DownloadPipeline.cs")).Contains("ReleaseTracker()", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "UploadPipeline.cs")).Contains("ReleaseTracker()", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "TmdbImdbResolver.cs")).Contains("CacheCeiling", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "SeasonEpisodeIndex.cs")).Contains("CacheCeiling", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Registry", "OshashCache.cs")).Contains("LoggedHits.Count >= 20000", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "JsonAnomalies.cs")).Contains("NotesCeiling", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Sources", "Subf2m", "Subf2mClient.cs")).Contains("using var anfrage = new HttpRequestMessage", StringComparison.Ordinal),
            "Kennungen statt Objekte, Tracker frei, vier Deckel, Anfrage freigegeben");

        string strich966 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "DownloadPipeline.cs"));
        Check(
            "SR-24/: drei Striche zaehlen nur innerhalb von 120 Sekunden zusammen",
            strich966.Contains("private const int StrichFensterSekunden = 120;", StringComparison.Ordinal)
            && strich966.Contains("_strichFenster.TryGetValue(key", StringComparison.Ordinal)
            && strich966.Contains("_strichFenster[key] = jetzt;", StringComparison.Ordinal)
            && strich966.Contains("private int Strich(string key)", StringComparison.Ordinal)
            && strich966.Contains("int striche = Strich(name);", StringComparison.Ordinal)
            && strich966.Contains("int striche = Strich(key);", StringComparison.Ordinal)
            && !strich966.Contains("_fehlschlaege[name] = striche;", StringComparison.Ordinal),
            "Fenster 120 s, beide Stellen zaehlen ueber Strich()");

        string beob965 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ApiSearchCache.cs"));
        Check(
            "TM-21: Treffer, Niete und Schreibvorgang werden protokolliert, und beide Laeufe melden Summen",
            beob965.Contains("Trace(\"hit {Scope}", StringComparison.Ordinal)
            && beob965.Contains("Trace(\"miss {Scope}", StringComparison.Ordinal)
            && beob965.Contains("Trace(\"stored {Scope}", StringComparison.Ordinal)
            && beob965.Contains("_mode != LogLevelMode.Debug", StringComparison.Ordinal)
            && beob965.Contains("public static void WriteRunSummary(", StringComparison.Ordinal)
            && lauf964.Contains("Api.ApiSearchCache.WriteRunSummary(_logger)", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "UploadPipeline.cs"))
                .Contains("Api.ApiSearchCache.WriteRunSummary(_logger)", StringComparison.Ordinal),
            "drei Zeilen je Anfrage, eine Summenzeile je Lauf");


        string ablage963 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ApiSearchCache.cs"));
        string refresh963 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeDatabaseRefreshTask.cs"));
        Check(
            "TM-20: das Loeschen greift beim Schreiben und im Refresh, nicht nur beim Start",
            ablage963.Contains("if (_heldBytes > CeilingBytes)", StringComparison.Ordinal)
            && ablage963.Contains("TrimLocked(\"ceiling\")", StringComparison.Ordinal)
            && ablage963.Contains("++_writes % 500 == 0", StringComparison.Ordinal)
            && ablage963.Contains("TrimLocked(\"sweep\")", StringComparison.Ordinal)
            && refresh963.Contains("Api.ApiSearchCache.Trim()", StringComparison.Ordinal)
            && refresh963.Contains("Api.ApiSearchCache.Compact()", StringComparison.Ordinal),
            "Deckel beim Schreiben, Fegen alle 500 Schreibvorgaenge, Refresh raeumt und faltet");

        string handler773 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ApiSearchCacheHandler.cs"));
        string antwortStore = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Registry", "TmdbAnswerStore.cs"));
        string leiter777 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "TitleLadder.cs"));
        string plugin772 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Plugin.cs"));
        Check(
            "TM-20/TM-21: raw answers go through the shelf, the resolver's answers become facts, and the shelf never closes a title",
            handler773.Contains("ApiSearchCache.TryGet(policy.Scope, key", StringComparison.Ordinal)
            && handler773.Contains("ApiSearchCache.Put(policy.Scope, key, body", StringComparison.Ordinal)
            && handler773.Contains("ApiSearchCache.NoteNetworkRequest()", StringComparison.Ordinal)
            && antwortStore.Contains("Api.ApiSearchCache.TryGetFact(", StringComparison.Ordinal)
            && antwortStore.Contains("Api.ApiSearchCache.PutFact(", StringComparison.Ordinal)
            && leiter777.Contains("Api.ApiSearchCache.NetworkRequests == anfragenVorher", StringComparison.Ordinal)
            && leiter777.Contains("counted, not closed (TM-21)", StringComparison.Ordinal)
            && plugin772.Contains("Api.ApiSearchCache.Attach(dataFolder, logger, logMode)", StringComparison.Ordinal),
            "Handler, Resolver, Leiter und Start haengen an der Ablage");

        // ---- 26. TM-21/TM-20: die zwei Eigenwege und der Doppelschreiber ----------------------
        // Anlass (Befund vom 27.11.2026): der Staffel-Index baute sich einen eigenen HttpClient und ging an
        // der Ablage vorbei, und der Antwort-Store schrieb jede Auskunft ZWEIMAL — in die Ablage und in die
        // alte Tabelle. Beides ist jetzt gerade gezogen; die Statusprobe bleibt die eine Ausnahme.
        string index779 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "SeasonEpisodeIndex.cs"));
        string status779 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ScribeStatusController.cs"));
        int eigeneTmdbClients = System.Text.RegularExpressions.Regex.Matches(
            index779,
            @"new HttpClient\s*\{").Count;
        Check(
            "TM-21: the season index hangs on the same shelf instead of fetching past it",
            // TM-21 hat die Kette erweitert (Ablage aussen, Takt innen) — der Punkt bleibt: der
            // Staffel-Index holt nicht mehr am Regal vorbei.
            index779.Contains("new ApiSearchCacheHandler(", StringComparison.Ordinal)
            && eigeneTmdbClients == 0
            && status779.Contains("TM-21: this request DELIBERATELY bypasses the shelf", StringComparison.Ordinal),
            $"{eigeneTmdbClients} nackte(r) Client(s) — seit UP-46 gar keiner mehr, die Statusprobe bleibt Ausnahme");
        string store780 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Registry", "TmdbAnswerStore.cs"));
        int putBlock = store780.IndexOf("public static void Put((string, bool) key", StringComparison.Ordinal);
        int putEnde = store780.IndexOf("private static void RetireOldTable()", putBlock, StringComparison.Ordinal);
        string put780 = store780[putBlock..putEnde];
        Check(
            "TM-20: an answer is written once — the old table is no longer filled",
            put780.Contains("Api.ApiSearchCache.PutFact(", StringComparison.Ordinal)
            && !put780.Contains("TmdbAnswerRows.Add", StringComparison.Ordinal)
            && !put780.Contains("SaveChanges", StringComparison.Ordinal),
            "nur noch die Ablage, kein zweiter Schreibweg");
        Check(
            "TM-20: the old answer table is dropped once — and nothing is taken over from it",
            store780.Contains("RetireOldTable()", StringComparison.Ordinal)
            && store780.Contains("DROP TABLE IF EXISTS {OldTable}", StringComparison.Ordinal)
            && !store780.Contains("SELECT Id, Value, Written", StringComparison.Ordinal)
            && !store780[store780.IndexOf("private static void RetireOldTable()", StringComparison.Ordinal)..].Contains("PutFact(", StringComparison.Ordinal),
            "nur DROP, keine Uebernahme in die Ablage");
        string db781 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Data", "ScribeDbContext.cs"));
        Check(
            "TM-20: the retired table is no longer created at startup",
            !db781.Contains("EnsureTmdbAnswersTable", StringComparison.Ordinal)
            && !db781.Contains("DbSet<TmdbAnswerEntity>", StringComparison.Ordinal)
            && !store780.Contains("TmdbAnswerEntity", StringComparison.Ordinal),
            "kein CREATE TABLE, kein DbSet, keine Entity");
        string refresh782 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "ScheduledTasks", "ScribeDatabaseRefreshTask.cs"));
        string cache782 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ApiSearchCache.cs"));
        Check(
            "TM-21: the refresh folds the TMDb shelf with the same run, and the shelf reports file plus journal",
            refresh782.Contains("Api.ApiSearchCache.Compact()", StringComparison.Ordinal)
            && refresh782.Contains("TMDb shelf compacted", StringComparison.Ordinal)
            && cache782.Contains("VACUUM;", StringComparison.Ordinal)
            && cache782.Contains("PRAGMA wal_checkpoint(TRUNCATE)", StringComparison.Ordinal)
            && cache782.Contains("-wal", StringComparison.Ordinal),
            "Compact im Refresh, VACUUM in der Ablage, Groesse inkl. Journal");

        // TM-21 am echten Fall: eine Ablage, die Zeilen abgibt, haelt die Seiten — erst das Falten gibt sie zurueck.
        string kompaktOrdner = Path.Combine(Path.GetTempPath(), "tmdbcompact-" + Guid.NewGuid().ToString("N"));
        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Attach(kompaktOrdner, null);
        for (int n = 0; n < 200; n++)
        {
            Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.PutFact(
                Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Kinds.IdentifierStated,
                "id:" + n.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|S",
                "tt" + n.ToString(System.Globalization.CultureInfo.InvariantCulture),
                DateTime.UtcNow.AddDays(-400));
        }

        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Trim();
        long vorFalten = Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Stats().FileBytes;
        var (faltenVor, faltenNach) = Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Compact();
        long nachFalten = Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Stats().FileBytes;
        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Clear();
        Check(
            "TM-21: folding really returns the pages a shelf gave up — the file gets smaller",
            vorFalten > 0 && faltenNach < faltenVor && nachFalten <= faltenVor,
            $"{vorFalten} B vor dem Falten, {faltenNach} B danach");



        // ---- 27. TM-21: der Takt haengt an der ECHTEN Anfrage, nicht am Nachschlagen ---------------
        // Anlass (Operator-Anweisung 27.11.2026): „Aehnlich wie beim upload/download soll fuer tmdb das
        // rate limit nur gelten, wenn tmdb tatsaechlich angefragt wird, nicht wenn der cache benutzt
        // wird." Die Kette ist Ablage -> Retry -> Takt -> Netz, also beantwortet ein Treffer die Anfrage,
        // BEVOR der Takt ueberhaupt erreicht wird. Gemessen statt behauptet.
        string taktOrdner = Path.Combine(Path.GetTempPath(), "tmdbtakt-" + Guid.NewGuid().ToString("N"));
        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Attach(taktOrdner, null);
        Jellyfin.Plugin.SubScribe.Api.ExternalApiPacer.Configure(0.5);
        var zaehler = new CountingInnerHandler();
        using var taktClient = new HttpClient(
            new Jellyfin.Plugin.SubScribe.Api.ApiSearchCacheHandler(
                new Jellyfin.Plugin.SubScribe.Api.PacingHandler(zaehler)));
        const string TaktUrl = "https://api.themoviedb.org/3/tv/1416?api_key=egal&language=de-DE";

        // RS-03 (Anweisung 28.12.2026: „je echtem Aufruf je Host, vor dem Start"): der Takt liegt
        // VOR der Anfrage. Der erste Abruf hat noch keinen Anker und geht sofort raus; der zweite
        // zahlt den Abstand zum Ende des ersten.
        var uhr = System.Diagnostics.Stopwatch.StartNew();
        using (var erste = await taktClient.GetAsync(TaktUrl))
        {
            uhr.Stop();
        }

        long msErsterAbruf = uhr.ElapsedMilliseconds;

        const string TaktUrlZwei = "https://api.themoviedb.org/3/tv/1417?api_key=egal&language=de-DE";
        var uhrB = System.Diagnostics.Stopwatch.StartNew();
        using (var zweite = await taktClient.GetAsync(TaktUrlZwei))
        {
            uhrB.Stop();
        }

        long msFehltreffer = uhrB.ElapsedMilliseconds;
        int aufrufeNachFehltreffer = zaehler.Calls;

        var uhr2 = System.Diagnostics.Stopwatch.StartNew();
        using (var dritte = await taktClient.GetAsync(TaktUrl))
        {
            uhr2.Stop();
        }

        long msTreffer = uhr2.ElapsedMilliseconds;
        int aufrufeNachTreffer = zaehler.Calls;
        Jellyfin.Plugin.SubScribe.Api.ExternalApiPacer.Configure(0);
        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Clear();

        Check(
            "TM-21/RS-03: a miss pays the API pause — before the call, measured from the last one",
            aufrufeNachFehltreffer == 2 && msErsterAbruf < 300 && msFehltreffer >= 450,
            $"erster Abruf {msErsterAbruf} ms (ohne Anker), zweiter {msFehltreffer} ms (Takt 500 ms)");
        Check(
            "TM-21: a cache hit pays nothing — the shelf answers before the pause is reached",
            aufrufeNachTreffer == 2 && msTreffer < 200,
            $"kein dritter Abruf, {msTreffer} ms statt >= 500");
        Check(
            "TM-21: the season index and the status probe hang in the same order — shelf outside, pause inside",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "SeasonEpisodeIndex.cs"))
                .Contains("                new ApiSearchCacheHandler(\n                    new TransientRetryHandler(\n                        new PacingHandler(new SocketsHttpHandler())))", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ScribeStatusController.cs"))
                .Contains("new HttpClient(new PacingHandler(new SocketsHttpHandler()))", StringComparison.Ordinal),
            "Ablage aussen, Takt innen — auch dort");


        // ---- 28. CF-22 bis CF-22: der Extraktions-Speicher ---------------------------------------
        // Anlass (Operator-Auftrag 27.11.2026): „Bau den extraktionscache. Kann der laufcache dann weg und
        // durch den extraktionscache ersetzt werden?" — ja: was ein Lauf auspackt, liegt jetzt im
        // gemeinsamen Speicher und ueberlebt den Lauf; der Lauf-Cache ist geloescht.
        string spurOrdner = Path.Combine(Path.GetTempPath(), "spuren-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(spurOrdner);
        string probeFilm = Path.Combine(spurOrdner, "probe.mkv");
        await File.WriteAllBytesAsync(probeFilm, new byte[1024]);
        var spurenSpeicher = new Jellyfin.Plugin.SubScribe.Api.ArchiveDiskCache(null);
        spurenSpeicher.Attach(null);
        spurenSpeicher.Configure(spurOrdner, 14, 64);
        string spurtText = "1\r\n00:00:01,000 --> 00:00:03,000\r\nHallo, Welt.\r\n";
        bool geschrieben = Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.Put(spurenSpeicher, "abc123", probeFilm, 3, spurtText);
        bool gelesen = Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.TryGet(spurenSpeicher, "abc123", probeFilm, 3, out string? zurueck);
        Check(
            "CF-22: a track survives the run — write it, read it back, byte for byte",
            geschrieben && gelesen && zurueck == spurtText,
            $"geschrieben {geschrieben}, gelesen {gelesen}, {zurueck?.Length ?? 0} Zeichen");
        byte[]? koerper784 = null;
        foreach (string datei in Directory.EnumerateFiles(Path.Combine(spurOrdner, "archive-cache"), "*.zip"))
        {
            koerper784 = await File.ReadAllBytesAsync(datei);
        }

        string? mitglied784 = null;
        int mitglieder784 = 0;
        if (koerper784 != null)
        {
            using var archiv = new System.IO.Compression.ZipArchive(new MemoryStream(koerper784), System.IO.Compression.ZipArchiveMode.Read);
            mitglieder784 = archiv.Entries.Count;
            if (mitglieder784 == 1)
            {
                mitglied784 = archiv.Entries[0].FullName;
            }
        }

        string spurSchluessel = Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.KeyFor("abc123", probeFilm, 3) ?? string.Empty;
        Check(
            "CF-22: one track is one ZIP with one member, and its name carries no path",
            mitglieder784 == 1
            && mitglied784 == Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.MemberName
            && spurSchluessel.StartsWith(Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.KeyPrefix, StringComparison.Ordinal)
            && !spurSchluessel.Contains("probe", StringComparison.OrdinalIgnoreCase)
            && !spurSchluessel.Contains("spuren-", StringComparison.OrdinalIgnoreCase),
            $"{mitglieder784} Mitglied(er), Name \"{mitglied784}\", Schluessel \"{spurSchluessel}\"");
        byte[] gleichA = Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.Pack(spurtText);
        byte[] gleichB = Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.Pack(spurtText);
        Check(
            "CF-22: the body is built deterministically, so a hit and a fresh extraction differ in nothing",
            gleichA.SequenceEqual(gleichB) && koerper784 != null && koerper784.SequenceEqual(gleichA) && mitglied784 == Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.MemberName,
            $"{gleichA.Length} B, zweimal gleich");
        await File.WriteAllBytesAsync(probeFilm, new byte[2048]);
        Check(
            "CF-22: a replaced container is a miss — the name carries size and times",
            !Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.TryGet(spurenSpeicher, "abc123", probeFilm, 3, out _),
            "nach dem Ersetzen kein Treffer");
        int vorher784 = spurenSpeicher.Count();
        string kaputt784 = Path.Combine(Path.GetDirectoryName(Directory.EnumerateFiles(Path.Combine(spurOrdner, "archive-cache"), "*.zip").First())!, "absichtlich-kaputt.zip");
        await File.WriteAllBytesAsync(kaputt784, new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x00 });
        Check(
            "CF-22: an entry that will not unpack is removed, not repaired",
            Jellyfin.Plugin.SubScribe.Api.ExtractedTrackStore.Unpack(await File.ReadAllBytesAsync(kaputt784)) == null,
            $"{vorher784} Eintrag/Einträge vorher, der kaputte wird nicht als Treffer gewertet");
        string uploadQuelle = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "UploadPipeline.cs"));
        Check(
            "CF-22: the run cache is gone — no RunWorkFiles left, and the upload configures the shared store",
            !uploadQuelle.Contains("RunWorkFiles", StringComparison.Ordinal)
            && uploadQuelle.Contains("Api.ExtractedTrackStore.TryGet(", StringComparison.Ordinal)
            && uploadQuelle.Contains("Api.ExtractedTrackStore.Put(", StringComparison.Ordinal)
            && uploadQuelle.Contains("_api.ArchiveDiskCache.Configure(", StringComparison.Ordinal)
            && !File.Exists(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "RunWorkFiles.cs")),
            "kein Laufcache mehr, Ablage eingerichtet");
        spurenSpeicher.Reset();


        // ---- 29. UP-08: ein Sprachcode im Client, uebersetzt wird an den Grenzen -----------------
        string uploadQuelle789 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "UploadPipeline.cs"));
        string isoA = Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("en") ?? string.Empty;
        string isoB = Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("eng") ?? string.Empty;
        string isoC = Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("EN") ?? string.Empty;
        Check(
            "UP-08: three spellings of one language meet in one form — en, eng and EN are all ENG",
            isoA == "ENG" && isoB == "ENG" && isoC == "ENG",
            $"\"en\"->{isoA}, \"eng\"->{isoB}, \"EN\"->{isoC}");
        int fileLanguagesStart = uploadQuelle789.IndexOf("public IReadOnlyCollection<(string Language, bool HearingImpaired)> FileLanguages", StringComparison.Ordinal);
        int fileLanguagesEnd = uploadQuelle789.IndexOf("private List<BaseItem> SeasonItems", fileLanguagesStart, StringComparison.Ordinal);
        string fileLanguages = fileLanguagesStart >= 0 && fileLanguagesEnd > fileLanguagesStart
            ? uploadQuelle789[fileLanguagesStart..fileLanguagesEnd]
            : string.Empty;
        Check(
            "UP-08: the file's languages are asked by id and named in ISO — not read off the object and not in the source's spelling",
            fileLanguages.Contains("ContainerSubtitleStreams(episode)", StringComparison.Ordinal)
            && fileLanguages.Contains("LanguageMapper.Canonical(stream.Language)", StringComparison.Ordinal)
            && !fileLanguages.Contains("episode.GetMediaStreams()", StringComparison.Ordinal)
            && !fileLanguages.Contains("MapToSubdl", StringComparison.Ordinal),
            $"{fileLanguages.Length} Zeichen geprüft");
        int packPairsStart = uploadQuelle789.IndexOf("private HashSet<(string Lang, bool Hi)> PackPairsOf", StringComparison.Ordinal);
        int packPairsEnd = uploadQuelle789.IndexOf("private", packPairsStart + 10, StringComparison.Ordinal);
        string packPairs = packPairsStart >= 0 && packPairsEnd > packPairsStart
            ? uploadQuelle789[packPairsStart..packPairsEnd]
            : string.Empty;
        int fillStart = uploadQuelle789.IndexOf("private List<int> FindFillStreams", StringComparison.Ordinal);
        string fillStreams = fillStart >= 0 && fillStart + 2600 <= uploadQuelle789.Length
            ? uploadQuelle789.Substring(fillStart, 2600)
            : string.Empty;
        Check(
            "UP-08: the pack plan carries ISO everywhere and compares ISO against ISO",
            packPairs.Contains("LanguageMapper.Canonical(stream.Language)", StringComparison.Ordinal)
            && !packPairs.Contains("MapToSubdl", StringComparison.Ordinal)
            && fillStreams.Contains("SameLanguageIso(stream.Language, lang)", StringComparison.Ordinal)
            && !fillStreams.Contains("MapToSubdl", StringComparison.Ordinal),
            $"{packPairs.Length} + {fillStreams.Length} Zeichen geprüft");
        int helper = uploadQuelle789.IndexOf("private static bool SameLanguageIso", StringComparison.Ordinal);
        string helperBody = helper >= 0 ? uploadQuelle789[helper..(helper + 420)] : string.Empty;
        Check(
            "UP-08: the comparison is strict — a track without a language is never a match",
            helperBody.Contains("a != null && b != null", StringComparison.Ordinal)
            && helperBody.Contains("LanguageMapper.Canonical", StringComparison.Ordinal),
            "leere Angabe = kein Treffer");


        // ---- 30. UP-08: eine Form ueberall — ISO 639-2/T -----------------------------------------
        string bauDeu = Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.Build(probeFilm, "DEU", false, 1);
        string bauDe = Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.Build(probeFilm, "DE", false, 1);
        string bauGer = Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.Build(probeFilm, "ger", false, 1);
        Check(
            "UP-08: the sidecar name carries the one form — T, lower case — whatever the caller hands in",
            bauDeu.EndsWith(".deu.01.srt", StringComparison.Ordinal)
            && bauDe == bauDeu
            && bauGer == bauDeu,
            $"{Path.GetFileName(bauDeu)} / {Path.GetFileName(bauDe)} / {Path.GetFileName(bauGer)}");
        string baseNameDeu = Path.GetFileNameWithoutExtension(probeFilm);
        var ausDeu = Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.Parse(baseNameDeu + ".deu.02", baseNameDeu);
        var ausDe = Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.Parse(baseNameDeu + ".de.02", baseNameDeu);
        var ausGer = Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.Parse(baseNameDeu + ".ger.02", baseNameDeu);
        var ausSdh = Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.Parse(baseNameDeu + ".deu.sdh.03", baseNameDeu);
        Check(
            "UP-08: the reader answers in the same form for deu, de and ger — and the markers survive",
            ausDeu?.Lang == "DEU" && ausDe?.Lang == "DEU" && ausGer?.Lang == "DEU"
            && ausSdh?.Lang == "DEU" && ausSdh?.HearingImpaired == true,
            $"{ausDeu?.Lang} / {ausDe?.Lang} / {ausGer?.Lang} / {ausSdh?.Lang}+sdh");
        string tDeu = Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("ger") ?? string.Empty;
        string tCes = Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("cze") ?? string.Empty;
        string tNld = Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("dut") ?? string.Empty;
        string tEng = Jellyfin.Plugin.SubScribe.Language.LanguageMapper.Canonical("en") ?? string.Empty;
        Check(
            "UP-08: the old spelling is translated on reading — ger becomes DEU, cze becomes CES, dut becomes NLD",
            tDeu == "DEU" && tCes == "CES" && tNld == "NLD" && tEng == "ENG",
            $"ger->{tDeu}, cze->{tCes}, dut->{tNld}, en->{tEng}");
        var abdeckung = new Jellyfin.Plugin.SubScribe.Registry.SubtitleRef("ger", false);
        var abdeckungDeu = new Jellyfin.Plugin.SubScribe.Registry.SubtitleRef("deu", false);
        Check(
            "UP-08: coverage keys on the canon, so a sidecar, a store row and a wish list meet under one key",
            abdeckung.Language == "DEU" && abdeckung.Equals(abdeckungDeu),
            $"ger -> {abdeckung.Language}");

        // ---- 31. UP-08: die Sprachform der Staffelurteile wandert, sie verschwindet nicht ----------------
        string urteilOrdner = Path.Combine(Path.GetTempPath(), "urteilmig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(urteilOrdner);
        var alt = new DateTime(2026, 11, 20, 5, 0, 0, DateTimeKind.Utc);
        using (var anlegen = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(urteilOrdner, null))
        {
            // einmal oeffnen, damit die Datei samt Tabellen da ist; die alten Zeilen kommen darunter rein
            _ = anlegen.Context.PackSeasonRows.Count();
        }

        using (var roh = new Jellyfin.Plugin.SubScribe.Data.ScribeSqliteContext(Path.Combine(urteilOrdner, "sub-scribe.sqlite")))
        {
            roh.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt790|1|GER non-HI", Signature = "sig-nonhi", Verdict = "no-pack",
                Reason = "keine Quelle", Written = alt
            });
            roh.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt790|1|GER HI", Signature = "sig-hi", Verdict = "pack", Reason = "oben", Written = alt
            });
            roh.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt790|1|ENG non-HI", Signature = "sig-eng", Verdict = "pack", Reason = "oben", Written = alt
            });
            roh.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt790|1|", Signature = "sig-staffel", Verdict = "no-pack", Reason = "Staffel", Written = alt
            });
            await roh.SaveChangesAsync();
        }

        using (var db = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(urteilOrdner, null))
        {
            // Der Konstruktor laesst den Startlauf laufen — geprueft wird, was er hinterlaesst.
            var zeilen = db.Context.PackSeasonRows.ToList();
            var nachId = zeilen.ToDictionary(r => r.Id, StringComparer.Ordinal);
            Check(
                "UP-08: a verdict filed under GER non-HI sits under DEU non-HI afterwards — signature, verdict and date carried over",
                nachId.ContainsKey("tt790|1|DEU non-HI") && nachId.ContainsKey("tt790|1|DEU HI")
                && nachId["tt790|1|DEU non-HI"].Signature == "sig-nonhi"
                && nachId["tt790|1|DEU HI"].Verdict == "pack"
                && nachId["tt790|1|DEU HI"].Written == alt,
                string.Join(",", zeilen.Select(r => r.Id).OrderBy(x => x, StringComparer.Ordinal)));
            Check(
                "UP-08: the old spelling is gone, ENG and the season-level verdict stay — four rows, four keys",
                !nachId.ContainsKey("tt790|1|GER non-HI") && !nachId.ContainsKey("tt790|1|GER HI")
                && nachId.ContainsKey("tt790|1|ENG non-HI") && nachId.ContainsKey("tt790|1|")
                && zeilen.Count == 4,
                zeilen.Count + " row(s)");
        }

        using (var roh = new Jellyfin.Plugin.SubScribe.Data.ScribeSqliteContext(Path.Combine(urteilOrdner, "sub-scribe.sqlite")))
        {
            roh.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt791|2|GER non-HI", Signature = "sig-juengst", Verdict = "pack",
                Reason = "inzwischen oben", Written = new DateTime(2026, 11, 26, 5, 0, 0, DateTimeKind.Utc)
            });
            roh.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt791|2|DEU non-HI", Signature = "sig-aelter", Verdict = "no-pack",
                Reason = "damals keine Quelle", Written = new DateTime(2026, 11, 21, 5, 0, 0, DateTimeKind.Utc)
            });
            await roh.SaveChangesAsync();
        }

        using (var db = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(urteilOrdner, null))
        {
            var kollision = db.Context.PackSeasonRows.ToList()
                .Where(r => r.Id.StartsWith("tt791|2|", StringComparison.Ordinal)).ToList();
            Check(
                "UP-08: two spellings meeting on one key leave one row — and the younger statement wins",
                kollision.Count == 1 && kollision[0].Id == "tt791|2|DEU non-HI"
                && kollision[0].Verdict == "pack" && kollision[0].Signature == "sig-juengst",
                string.Join(",", kollision.Select(r => r.Id + "=" + r.Verdict)));
        }

        try { Directory.Delete(urteilOrdner, true); } catch { }

        // ---- 32. UP-08: KEINE halbe Wanderung — alle sechs Stellen, an denen der Store eine Sprache haelt -----
        string ganzOrdner = Path.Combine(Path.GetTempPath(), "sprachwander-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(ganzOrdner);
        using (var anlegen = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(ganzOrdner, null))
        {
            _ = anlegen.Context.TrackRows.Count();
        }

        using (var roh = new Jellyfin.Plugin.SubScribe.Data.ScribeSqliteContext(Path.Combine(ganzOrdner, "sub-scribe.sqlite")))
        {
            roh.TrackRows.Add(new Jellyfin.Plugin.SubScribe.Data.TrackEntity { MediaHash = "hash-1", SubPos = 3, Language = "ger" });
            roh.SidecarRows.Add(new Jellyfin.Plugin.SubScribe.Data.SidecarEntity { ContentHash = "inhalt-1", Language = "cze" });
            roh.PackRows.Add(new Jellyfin.Plugin.SubScribe.Data.PackEntity { SeasonKey = "tt1|1|subdl", Language = "dut" });
            roh.BadAppleRows.Add(new Jellyfin.Plugin.SubScribe.Data.BadAppleEntity
            {
                SubjectId = "sub-1", Source = "subdl", SourceId = "42", Member = "a.srt", Language = "chi"
            });
            roh.FileRows.Add(new Jellyfin.Plugin.SubScribe.Data.FileEntity
            {
                OsHash = "datei-1", LanguagesAvailable = "EN,ger", LastSearchLanguages = "de, EN, ger"
            });
            roh.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt1|1|FRE non-HI", Signature = "sig", Verdict = "no-pack", Reason = "keine Quelle", Written = alt
            });
            await roh.SaveChangesAsync();
        }

        static string StandDerSprachen(Jellyfin.Plugin.SubScribe.Data.ScribeDbContext db)
        {
            var teile = new List<string>
            {
                string.Join("/", db.Context.TrackRows.ToList().Select(r => r.Language).OrderBy(x => x, StringComparer.Ordinal)),
                string.Join("/", db.Context.SidecarRows.ToList().Select(r => r.Language).OrderBy(x => x, StringComparer.Ordinal)),
                string.Join("/", db.Context.PackRows.ToList().Select(r => r.Language).OrderBy(x => x, StringComparer.Ordinal)),
                string.Join("/", db.Context.BadAppleRows.ToList().Select(r => r.Language).OrderBy(x => x, StringComparer.Ordinal)),
                string.Join("/", db.Context.FileRows.ToList().Select(r => (r.LanguagesAvailable ?? "-") + ";" + (r.LastSearchLanguages ?? "-"))),
                string.Join("/", db.Context.PackSeasonRows.ToList().Select(r => r.Id).OrderBy(x => x, StringComparer.Ordinal))
            };
            return string.Join(" | ", teile);
        }

        string nachWanderung;
        using (var db = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(ganzOrdner, null))
        {
            nachWanderung = StandDerSprachen(db);
            var datei = db.Context.FileRows.ToList().Single();
            var urteil = db.Context.PackSeasonRows.ToList().Single();
            Check(
                "UP-08: all six places come out in the canon — track, sidecar, pack, bad apple, both text lists and the verdict key",
                db.Context.TrackRows.ToList().Single().Language == "DEU"
                && db.Context.SidecarRows.ToList().Single().Language == "CES"
                && db.Context.PackRows.ToList().Single().Language == "NLD"
                && db.Context.BadAppleRows.ToList().Single().Language == "ZHO"
                && datei.LanguagesAvailable == "DEU,ENG"
                && datei.LastSearchLanguages == "DEU,ENG"
                && urteil.Id == "tt1|1|FRA non-HI",
                nachWanderung);
        }

        using (var db = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(ganzOrdner, null))
        {
            Check(
                "UP-08: a second start changes nothing — the pass is a state, not an event",
                StandDerSprachen(db) == nachWanderung,
                StandDerSprachen(db));
        }

        Check(
            "UP-08: a stored list is brought in line token by token, duplicates fall away and the order stays",
            Jellyfin.Plugin.SubScribe.Language.LanguageMapper.CanonicalList("ger, EN , de,EN") == "DEU,ENG"
            && Jellyfin.Plugin.SubScribe.Language.LanguageMapper.CanonicalList(null) == string.Empty,
            Jellyfin.Plugin.SubScribe.Language.LanguageMapper.CanonicalList("ger, EN , de,EN"));

        try { Directory.Delete(ganzOrdner, true); } catch { }

        // ---- 33. UP-09: was die Tabelle nicht kennt, wird benannt statt erfunden ------------------------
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
            Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.SpracheAusserKanon("EU")
            && !Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.SpracheAusserKanon("DEU")
            && Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.SpracheAusserKanon("ger")
            && Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.ListeAusserKanon("ARA,EU,DEU")
            && !Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.ListeAusserKanon("ARA,DEU"));

        // ---- 34. UP-09: bleibt ein Befund ohne Namen, ist die FORM der Liste schuld ------------------------
        Check(
            "UP-09: a list of canonical members that is merely unsorted is counted as form, not as a language",
            Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.ListeAusserKanon("ENG,DEU")
            && !Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.SpracheAusserKanon("ENG")
            && !Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.SpracheAusserKanon("DEU")
            && Jellyfin.Plugin.SubScribe.Language.LanguageMapper.CanonicalList("ENG,DEU") == "DEU,ENG");

        // ---- 35. UP-09: auch ein ZWEISTELLIGER Urteils-Tag wandert -------------------------------------
        string zweiOrdner = Path.Combine(Path.GetTempPath(), "urteil2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(zweiOrdner);
        using (var anlegen = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(zweiOrdner, null))
        {
            _ = anlegen.Context.PackSeasonRows.Count();
        }

        using (var roh = new Jellyfin.Plugin.SubScribe.Data.ScribeSqliteContext(Path.Combine(zweiOrdner, "sub-scribe.sqlite")))
        {
            roh.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt794|1|EN non-HI", Signature = "sig", Verdict = "pack", Reason = "oben", Written = alt
            });
            roh.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt794|1|DE HI", Signature = "sig", Verdict = "no-pack", Reason = "keine Quelle", Written = alt
            });
            roh.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt794|1|spa non-hi", Signature = "sig", Verdict = "pack", Reason = "oben", Written = alt
            });
            roh.PackSeasonRows.Add(new Jellyfin.Plugin.SubScribe.Registry.PackSeasonEntity
            {
                Id = "tt794|1|", Signature = "sig", Verdict = "no-pack", Reason = "Staffel", Written = alt
            });
            await roh.SaveChangesAsync();
        }

        using (var db = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(zweiOrdner, null))
        {
            var ids794 = db.Context.PackSeasonRows.ToList().Select(r => r.Id).OrderBy(x => x, StringComparer.Ordinal).ToList();
            Check(
                "UP-09: a verdict tag written two-letter or in lower case moves to the one form — ENG, DEU and SPA, season level untouched",
                ids794.SequenceEqual(new[] { "tt794|1|", "tt794|1|DEU HI", "tt794|1|ENG non-HI", "tt794|1|SPA non-hi" }),
                string.Join(",", ids794));
        }

        try { Directory.Delete(zweiOrdner, true); } catch { }

        // ---- 36. UP-09/UP-09: die Tafel kommt aus der amtlichen Liste, und geraten wird nichts ----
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
            Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.SpracheUnbekannt("XYZ")
            && !Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.SpracheUnbekannt("DEU")
            && !Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.SpracheUnbekannt("EU")
            && Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.SpracheUnbekannt("YUE"),
            "XYZ known? " + Jellyfin.Plugin.SubScribe.Data.ScribeDbContext.SpracheUnbekannt("XYZ"));

        // ---- 37. UP-10: jede Quelle hört ihren eigenen Code im Dateinamen -----------------------------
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

        // ---- 38. UP-40: ein schon hochgeladener Einzel darf zusaetzlich in den Pack ---------------------
        string uploadQuelle585 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "UploadPipeline.cs"));
        Check(
            // SR-05 ist zurueckgezogen: die Vorpruefung war die zweite Aufrufstelle und ist entfallen.
            // Es bleibt die Fuellstelle, und sie fragt weiter fuer den PACK.
            "UP-40: the pack call site asks the lock with the pack in mind",
            System.Text.RegularExpressions.Regex.Matches(uploadQuelle585, @"SpurIstGesperrt\([^)]*fuerPack: true\)").Count == 1
            && System.Text.RegularExpressions.Regex.Matches(uploadQuelle585, @"SpurIstGesperrt\(fillMediaHash").Count == 1,
            "Treffer: " + System.Text.RegularExpressions.Regex.Matches(uploadQuelle585, @"fuerPack: true").Count);
        Check(
            "UP-40: the pack exemption covers the two \"already there\" verdicts and nothing else",
            uploadQuelle585.Contains("if (fuerPack", StringComparison.Ordinal)
            && uploadQuelle585.Contains("reason == RejectReason.SelfEcho || reason == RejectReason.DuplicateContent", StringComparison.Ordinal)
            && uploadQuelle585.Contains("private bool SpurIstGesperrt(", StringComparison.Ordinal),
            "Exemption gefunden");

        // ---- 39. UP-20: der Pack steht als ein geschlossenes Papier ------------------------------------
        string packDoc = await File.ReadAllTextAsync(Path.Combine(root, "docs", "SEASON-PACK-UPLOAD.md"));
        Check(
            "UP-20: the pack paper names the seven checks before any unpacking and both switches",
            // ST-28: der Schalter heisst `Upload` (er hiess `Upload enabled`, bevor die Richtung
            // je Quelle ihren eigenen Schalter bekam); der Dateischluessel bleibt `preferSeasonZip`.
            packDoc.Contains("Checks before anything is unpacked", StringComparison.Ordinal)
            && packDoc.Contains("`Upload` on the source card", StringComparison.Ordinal)
            && packDoc.Contains("`preferSeasonZip`", StringComparison.Ordinal)
            && packDoc.Contains("A switch is only a permission", StringComparison.Ordinal),
            "Papier gelesen: " + packDoc.Length + " Zeichen");
        // Die Regeln stehen seit dem Split in docs/specification/, der Index nennt sie nur. Der Test
        // liest deshalb Index UND Kapitel — sonst prueft er eine Datei, die keine Regel mehr enthaelt.
        // Die Regeln stehen in docs/requirements/<AREA>.md; der Index docs/SPECIFICATION.md nennt sie nur.
        string regeln800 = await File.ReadAllTextAsync(Path.Combine(root, "docs", "requirements", "UP.md"));
        Check(
            "UP-20: die Regeln zum Pack-Ursprung und zu den Schaltern stehen im Regelwerk",
            regeln800.Contains("## UP-20 — Single and pack switches", StringComparison.Ordinal)
            && regeln800.Contains("## UP-19 — Pack material is own uploads only", StringComparison.Ordinal),
            "Eintrag und Wortlaut geprueft");
        string hashQuelle800 = await File.ReadAllTextAsync(Path.Combine(
            root, "Jellyfin.Plugin.SubdlSync", "Registry", "ContentHashRegistry.cs"));
        string koordQuelle800 = await File.ReadAllTextAsync(Path.Combine(
            root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "SeasonPackCoordinator.cs"));
        Check(
            "UP-19: the question is asked for any source, and no call site uses the old name",
            hashQuelle800.Contains("public bool IsDownloadedFromAnySource(string? contentHash)", StringComparison.Ordinal)
            && koordQuelle800.Contains("IsDownloadedFromAnySource(", StringComparison.Ordinal)
            && !koordQuelle800.Contains("IsSubdlOrigin(", StringComparison.Ordinal)
            && !hashQuelle800.Contains("IsSubdlOrigin(", StringComparison.Ordinal),
            "Name und Aufrufstelle geprueft");

        // ---- 40. UP-20: die vier Wege stehen je als ein geschlossenes Papier --------------------------
        string[] paare801 = { "SINGLE-UPLOAD", "SEASON-PACK-UPLOAD", "SEASON-PACK-DOWNLOAD", "SINGLE-DOWNLOAD" };
        var fehlend801 = new List<string>();
        string readme801 = await File.ReadAllTextAsync(Path.Combine(root, "README.md"));
        foreach (string name in paare801)
        {
            string pfad = Path.Combine(root, "docs", name + ".md");
            if (!File.Exists(pfad))
            {
                fehlend801.Add(name + " (fehlt)");
                continue;
            }

            string text801 = await File.ReadAllTextAsync(pfad);
            if (!text801.Contains("never does", StringComparison.Ordinal)
                || !text801.Contains("What the log says", StringComparison.Ordinal)
                || !text801.Contains("Where the rules live", StringComparison.Ordinal))
            {
                fehlend801.Add(name + " (Bauform)");
            }

            if (!readme801.Contains("docs/" + name + ".md", StringComparison.Ordinal))
            {
                fehlend801.Add(name + " (nicht im README)");
            }
        }

        Check(
            "UP-20: the four papers exist, keep the same shape, and the README points at each of them",
            fehlend801.Count == 0,
            fehlend801.Count == 0 ? "vier Papiere geprueft" : string.Join(", ", fehlend801));
        Check(
            "UP-20: die README nennt alle vier Papiere",
            paare801.All(n => readme801.Contains("docs/" + n + ".md", StringComparison.Ordinal)),
            "Eintrag geprueft");

        // ---- 41. SR-17: jede Route der Plugin-API verlangt eine Anmeldung ----------------------------
        // Befund 28.11.2026 auf prod: saemtliche Plugin-Routen standen mit [AllowAnonymous] im Code,
        // also ohne jede Anmeldung erreichbar — lesbar und ausloesbar von jedem, der den Jellyfin-Port
        // erreicht. Lesen verlangt jetzt einen angemeldeten Nutzer, Schreiben und Loeschen zusaetzlich
        // die Admin-Rolle. Bewusst NICHT "LocalAccessOrRequiresElevation": diese Policy prueft die
        // Verbindungs-IP, und hinter einem Reverse-Proxy ist jede Anfrage lokal — sie waere wirkungslos.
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
        var quellen805 = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string datei805 in controller805)
        {
            quellen805[datei805] = (await File.ReadAllTextAsync(
                Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", datei805)))
                .Replace("\r\n", "\n", StringComparison.Ordinal);
        }

        static bool Traegt805(string quelle, string attribut, string route)
            => quelle.Contains(attribut + "\n    [" + route, StringComparison.Ordinal);

        // Eine Regel an der KLASSE deckt jede Aktion — dann steht sie eingerueckt vor nichts,
        // sondern unveraendert am Zeilenanfang (SR-17, Fall SourceSettingsController).
        static bool Klassenregel805(string quelle)
            => quelle.Contains("\n[Authorize(Policy = \"RequiresElevation\")]", StringComparison.Ordinal)
               || quelle.Contains("\n[Authorize]", StringComparison.Ordinal);

        static int Zaehle805(string quelle, string nadel)
        {
            int n805 = 0;
            int at805 = 0;
            while ((at805 = quelle.IndexOf(nadel, at805, StringComparison.Ordinal)) >= 0)
            {
                n805++;
                at805 += nadel.Length;
            }

            return n805;
        }

        const string Lesen805 = "    [Authorize]";
        const string Schreiben805 = "    [Authorize(Policy = \"RequiresElevation\")]";

        Check(
            "SR-17: no route of the plugin API is anonymous any more",
            quellen805.Values.All(q => !q.Contains("[AllowAnonymous]", StringComparison.Ordinal)),
            string.Join(", ", quellen805.Where(p => p.Value.Contains("[AllowAnonymous]", StringComparison.Ordinal)).Select(p => p.Key)));
        Check(
            "SR-17: every action in the seven controllers carries an Authorize attribute",
            quellen805.All(p => Klassenregel805(p.Value)
                || Zaehle805(p.Value, "    [Http") == Zaehle805(p.Value, "    [Authorize")),
            string.Join(", ", quellen805.Where(p => Zaehle805(p.Value, "    [Http") != Zaehle805(p.Value, "    [Authorize")).Select(p => p.Key)));
        Check(
            "SR-17: the diagnostics dump needs a signed-in user",
            Traegt805(quellen805["ScribeDiagnosticsController.cs"], Lesen805, "HttpGet(\"Diagnostics\")]"),
            "Diagnostics geprueft");
        Check(
            "SR-17: Status, Stats and WorkerRuns need a signed-in user",
            Traegt805(quellen805["ScribeStatusController.cs"], Lesen805, "HttpGet(\"Status\")]")
            && Traegt805(quellen805["ScribeStatusController.cs"], Lesen805, "HttpGet(\"Stats\")]")
            && Traegt805(quellen805["ScribeStatusController.cs"], Lesen805, "HttpGet(\"WorkerRuns\")]"),
            "drei Lese-Routen geprueft");
        Check(
            "SR-17: the statistics reset is an administrator action",
            Traegt805(quellen805["ScribeStatusController.cs"], Schreiben805, "HttpPost(\"StatsReset\")]"),
            "StatsReset geprueft");
        Check(
            "SR-17: triggering an upload postprocess is an administrator action",
            Traegt805(quellen805["ScribePostprocessController.cs"], Schreiben805, "HttpPost(\"PostprocessUploads\")]"),
            "PostprocessUploads geprueft");
        Check(
            "SR-17: counting the own subtitles is an administrator action",
            Traegt805(quellen805["ScribePostprocessController.cs"], Schreiben805, "HttpPost(\"CountMySubtitles\")]"),
            "CountMySubtitles geprueft");
        Check(
            "SR-17: the postprocess status needs a signed-in user",
            Traegt805(quellen805["ScribePostprocessController.cs"], Lesen805, "HttpGet(\"PostprocessStatus\")]"),
            "PostprocessStatus geprueft");
        Check(
            "SR-17: stopping and resuming the pipeline are administrator actions",
            Traegt805(quellen805["ScribeStopController.cs"], Schreiben805, "HttpPost(\"Stop\")]")
            && Traegt805(quellen805["ScribeStopController.cs"], Schreiben805, "HttpPost(\"Resume\")]"),
            "Stop und Resume geprueft");
        Check(
            "SR-17: adopting uploads is an administrator action",
            Traegt805(quellen805["ScribeAdoptController.cs"], Schreiben805, "HttpPost(\"AdoptUploads\")]"),
            "AdoptUploads geprueft");
        Check(
            "SR-17: reset, one path, restore and the shelf reset are administrator actions",
            Zaehle805(quellen805["ScribeReset.cs"], Schreiben805) == 4, // ST-18: CacheReset dazu
            "vier schreibende Aktionen gezaehlt");
        Check(
            "SR-17: listing the backups needs a signed-in user",
            Traegt805(quellen805["ScribeReset.cs"], Lesen805, "HttpGet]"),
            "List geprueft");
        Check(
            "SR-17: the quota is readable for a signed-in user",
            Traegt805(quellen805["ScribeQuotaService.cs"], Lesen805, "HttpGet]"),
            "Quota geprueft");
        Check(
            "SR-17: writing one source is an administrator action, decided by the role and not by the address",
            Klassenregel805(quellen805["SourceSettingsController.cs"])
            && !quellen805["SourceSettingsController.cs"].Contains("LocalAccessOrRequiresElevation", StringComparison.Ordinal),
            "Quellen-Schreibroute geprueft");
        Check(
            "SR-17: the role decides, not the address - no route uses LocalAccessOrRequiresElevation",
            quellen805.Values.All(q => !q.Contains("LocalAccessOrRequiresElevation", StringComparison.Ordinal)),
            "IP-abhaengige Policy nirgends benutzt");

        // ---- 42. UP-19: die Herkunft wird MITVERERBT ------------------------------------------------
        // Betreiberanweisung 28.11.2026: „Natuerlich mitvererben". Eine korrigierte Kopie traegt andere
        // Bytes als das behaltene Original und darum eine andere Inhaltssumme — die Frage nach dem
        // Inhalt (UP-19) kann sie allein nicht fangen. Der Bereich 51–99 entsteht ausschliesslich fuer
        // ein geholtes Original, also erbt die Kopie daneben dessen Herkunft.
        string upload805 = await File.ReadAllTextAsync(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Pipeline", "UploadPipeline.cs"));
        string uploadFlach806 = upload805.Replace("\r\n", "\n", StringComparison.Ordinal);
        int stelleFrage = uploadFlach806.IndexOf("IsDownloadedFromAnySource(looseHashProbe)", StringComparison.Ordinal);
        int stelleErbe = uploadFlach806.IndexOf("TryInheritKeptOriginalProvenance(mediaPath", StringComparison.Ordinal);
        Check(
            "UP-19: the inheritance is asked in the loose-sidecar path and defined once",
            stelleErbe > 0
            && uploadFlach806.Contains("private bool TryInheritKeptOriginalProvenance(", StringComparison.Ordinal),
            stelleErbe > 0 ? "Aufruf und Definition vorhanden" : "Aufruf fehlt");
        Check(
            "UP-19: it is asked AFTER the content question of UP-19, never instead of it",
            stelleFrage > 0 && stelleErbe > stelleFrage,
            $"UP-19 an {stelleFrage}, UP-19 an {stelleErbe}");
        Check(
            "UP-19: the anchor is the reserved block, matched in language and variant",
            uploadFlach806.Contains("IsOriginalSidecar(keptPath, mediaPath)", StringComparison.Ordinal)
            && uploadFlach806.Contains("string.Equals(keptLang, looseLang, StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && uploadFlach806.Contains("keptHi != looseHi", StringComparison.Ordinal),
            "Anker geprueft");
        Check(
            "UP-19: the mark is written for the copy's OWN hash, not the original's",
            uploadFlach806.Contains("MarkDownloaded(\n                looseHash,", StringComparison.Ordinal)
            && uploadFlach806.Contains("path: loosePath", StringComparison.Ordinal),
            "Hash der Kopie geprueft");
        Check(
            "UP-19: the provenance itself is taken from the kept original",
            uploadFlach806.Contains("Registry.GetOrigin(keptHash)", StringComparison.Ordinal)
            && uploadFlach806.Contains("origin: herkunft.Origin", StringComparison.Ordinal)
            && uploadFlach806.Contains("originId: herkunft.OriginId", StringComparison.Ordinal),
            "Herkunft geprueft");
        Check(
            "UP-19: an inherited file is skipped and named in the log",
            uploadFlach806.Contains("provenance inherited from the kept original", StringComparison.Ordinal)
            && uploadFlach806.Contains("summary.SkippedStreams++", StringComparison.Ordinal),
            "Skip und Logzeile geprueft");

        // SR-30 (Betreiberanweisung 01.12.2026: „Die qouta balken auf gui status bitte auch in die
        // Reihenfolge subsouce, subdl, os bringen"): die Balken folgen der Anzeigereihenfolge der Seite,
        // nicht der Reihenfolge der Selbstauskunft (die führt SubDL zuerst, weil dort das Konto sitzt).
        // Nur die Quellen MIT Balken zählen: tvsubtitles und moviesubtitles führen kein Kontingent und
        // stehen deshalb zwischen den Zeilen, nicht als Zeile.
        static string[] MitBalken(IReadOnlyList<string> reihe) =>
            reihe.Where(k => k is "subsource" or "subdl" or "os").ToArray();

        var reihe867 = MitBalken(Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder.DisplayKeys(
            Conf(c => c.SourceOrderList = "subsource, subdl, tvsubtitles, moviesubtitles, os")));
        Check(
            "SR-30: die gespeicherte Reihenfolge stellt subsource, subdl, os voran",
            reihe867.Length == 3 && reihe867[0] == "subsource" && reihe867[1] == "subdl" && reihe867[2] == "os",
            string.Join(", ", reihe867));

        var reihe867Leer = MitBalken(Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder.DisplayKeys(Conf(_ => { })));
        Check(
            "SR-30: ohne gespeicherte Liste gilt dieselbe Reihenfolge (Sitze)",
            reihe867Leer.Length == 3 && reihe867Leer[0] == "subsource" && reihe867Leer[1] == "subdl" && reihe867Leer[2] == "os",
            string.Join(", ", reihe867Leer));
        string quota867 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeQuotaService.cs"));
        // SR-42: seit dem Umbau zieht QuotaOrder() die Anzeige-Reihenfolge heran; die Zeilen
        // entstehen je Quelle (Source?key=...), die Reihenfolge gilt fuer die Sammelantwort.
        Check(
            "SR-30: die Kontingent-Zeilen werden nach dieser Reihenfolge geordnet",
            quota867.Contains("Api.Endpoints.SourceOrder", StringComparison.Ordinal)
            && quota867.Contains(".DisplayKeys(plugin?.Configuration)", StringComparison.Ordinal)
            && quota867.Contains("foreach (var key in QuotaOrder())", StringComparison.Ordinal),
            "Ordnung im Endpunkt geprueft");


        // ---- QA-06 (QA-06_T): a foreign body is read only up to a limit --------------------------
        using (var announced = new HttpResponseMessage(HttpStatusCode.OK)
               {
                   Content = new ByteArrayContent(Array.Empty<byte>()),
               })
        {
            announced.Content.Headers.ContentLength = BodyLimit.SingleSubtitle + 1;
            byte[]? refused = await BodyLimit.ReadAsync(announced, BodyLimit.SingleSubtitle, CancellationToken.None);
            Check(
                "QA-06: eine angekuendigte Groesse ueber der Grenze wird nicht gelesen",
                refused is null,
                "Content-Length ueber der Grenze lieferte " + (refused is null ? "null" : refused.Length + " B"));
        }

        using (var streamed = new HttpResponseMessage(HttpStatusCode.OK)
               {
                   Content = new StreamContent(new MemoryStream(new byte[BodyLimit.SingleSubtitle + 1024])),
               })
        {
            byte[]? refused = await BodyLimit.ReadAsync(streamed, BodyLimit.SingleSubtitle, CancellationToken.None);
            Check(
                "QA-06: auch ohne Laengenangabe endet das Lesen an der Grenze",
                refused is null,
                "gestreamter Rumpf ueber der Grenze lieferte " + (refused is null ? "null" : refused.Length + " B"));
        }

        using (var small = new HttpResponseMessage(HttpStatusCode.OK)
               {
                   Content = new StringContent("hallo", Encoding.UTF8),
               })
        {
            byte[]? kept = await BodyLimit.ReadAsync(small, BodyLimit.Text, CancellationToken.None);
            Check(
                "QA-06: ein Rumpf unter der Grenze kommt vollstaendig an",
                kept is { Length: 5 },
                "kleiner Rumpf lieferte " + (kept?.Length.ToString() ?? "null"));
        }

        Check(
            "LG-01: ein Dateiname mit Umbruch wird zu einer Protokollzeile",
            LogSafe.Line("a\nb\rc\u0000d").Replace(' ', 'x') == "axbxcxd",
            "LogSafe.Line hat den Umbruch nicht ersetzt");

        string bodyLimitSites = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeApiClient.cs"))
            + ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/OpenSubtitlesClient.cs"))
            + ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/MovieSubtitlesClient.cs"))
            + ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/TvSubtitlesClient.cs"))
            + ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Subf2m/Subf2mClient.cs"));
        Check(
            "QA-06: kein fremder Rumpf wird mehr ungebremst gelesen",
            !bodyLimitSites.Contains(".Content.ReadAsByteArrayAsync(", StringComparison.Ordinal),
            "eine Stelle liest noch ohne Grenze");


        // ---- QA-06 (QA-06_T2): ein gemeinsames Tor, eine lueckenlose Freigabe ---------------------
        string body970 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/BodyLimit.cs"));
        string log970 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/LogSafe.cs"));
        string lock970 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/PipelineRunLock.cs"));
        Check(
            "QA-06: grosse Rumpfe laufen durch ein gemeinsames Tor",
            body970.Contains("LargeSlots = new(2, 2)", StringComparison.Ordinal)
            && body970.Contains("LargeSlots.WaitAsync(ct)", StringComparison.Ordinal)
            && body970.Contains("LargeSlots.Release()", StringComparison.Ordinal),
            "kein gemeinsames Tor gefunden");
        Check(
            "QA-06: der Puffer wird vorbemessen und die Grenze geprueft",
            body970.Contains("Math.Min(known, LargeThreshold)", StringComparison.Ordinal)
            && body970.Contains("if (max <= 0)", StringComparison.Ordinal)
            && body970.Contains("response.Content is null", StringComparison.Ordinal),
            "Vorbemessung oder Grenzpruefung fehlt");
        Check(
            "QA-06: LogSafe entschaerft Zeilentrenner und Bidi-Zeichen",
            log970.Contains("\\u2028", StringComparison.Ordinal)
            && log970.Contains("\\u2066", StringComparison.Ordinal),
            "U+2028/U+2066 fehlen");
        Check(
            "QA-06: die Freigabe fuehrt die Nacharbeit unter dem Schloss aus",
            lock970.Contains("public static void Release(ILogger logger, string who, Action? afterRelease)", StringComparison.Ordinal)
            && lock970.Contains("afterRelease?.Invoke();", StringComparison.Ordinal),
            "Release ohne Nacharbeit");
        Check(
            "QA-06: beide Laeufe uebergeben die Tracker-Freigabe an Release",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs")).Contains("Plugin.Instance?.SharedDbContext.ReleaseTracker();", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs")).Contains("Plugin.Instance?.SharedDbContext.ReleaseTracker();", StringComparison.Ordinal),
            "ein Lauf uebergibt die Freigabe nicht");


        // ---- ST-08 (ST-08_T): ein Verzeichnis-Blick je Item -------------------------------------
        string cov971 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/SubtitleCoverage.cs"));
        string reg971 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        string seed971 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        string pipe971 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check(
            "ST-08: die Abdeckung nimmt eine vorgegebene Namensliste an",
            cov971.Contains("listing ?? SidecarNaming.List(mediaPath)", StringComparison.Ordinal)
            && cov971.Contains("bool listDirectory = true", StringComparison.Ordinal),
            "Coverage liest weiterhin unbedingt das Verzeichnis");
        Check(
            "ST-08: OpenPairs reicht Liste und Schalter durch",
            reg971.Contains("listing, listDirectory)", StringComparison.Ordinal)
            && reg971.Contains("IReadOnlyList<(string Path, string? Lang, bool HearingImpaired, bool Forced)>? listing", StringComparison.Ordinal),
            "OpenPairs kennt die Liste nicht");
        Check(
            "ST-08: der Seeder liest genau einmal je Item",
            seed971.Contains("var sidecarListing = Registry.SidecarNaming.FromStreams(", StringComparison.Ordinal)
            && seed971.Contains("ObserveSidecarFacts(mediaPath, sidecarListing)", StringComparison.Ordinal)
            && seed971.Contains("listing: sidecarListing,", StringComparison.Ordinal),
            "Seeder reicht die Liste nicht weiter");
        // ST-08: die Liste kommt aus Jellyfins Spuren, nicht aus dem Verzeichnis — im Scan
        // steht kein Verzeichniszugriff mehr.
        Check(
            "ST-08: der Scan liest kein Verzeichnis mehr",
            !seed971.Contains("Registry.SidecarNaming.List(mediaPath)", StringComparison.Ordinal)
            && !seed971.Contains("File.Exists(mediaPath)", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/SidecarNaming.cs"))
                .Contains("FromStreams(", StringComparison.Ordinal),
            "Scan greift weiterhin aufs Dateisystem zu");
        Check(
            "ST-08: der Lauf liest das Verzeichnis nicht mehr",
            pipe971.Split("listDirectory: false").Length - 1 >= 2,
            "Download-Lauf liest weiterhin das Verzeichnis");
        Check(
            "ST-08: ohne Liste sind die Zeilen des Stores der Beweis",
            cov971.Contains("registry.GetSidecars(storedHash)", StringComparison.Ordinal)
            && cov971.Contains("Data.SubtitleStatus.Rejected", StringComparison.Ordinal),
            "Coverage liest die Ablage nicht, wenn weder Liste noch Verzeichnis da sind");
        Check(
            "ST-08: die lose Dateiliste kann vorgegeben werden",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs")).Contains("(listing ?? Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.List(mediaPath))", StringComparison.Ordinal),
            "FindLooseSrts liest weiterhin selbst");


        // ---- UP-40 (UP-40_T3): ein Urteil nennt den Grund seiner Ungueltigkeit --------------------
        string store972 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/PackSeasonStore.cs"));
        Check(
            "UP-40: der Fingerabdruck hat acht Stellen",
            store972.Contains("ToHexString(hash)[..8]", StringComparison.Ordinal),
            "Fingerprint fehlt");
        Check(
            "UP-40/SR-45: die Diagnose prueft Plan- und Fuellschluessel, der Fuell-Schluessel ist wieder nackt",
            store972.Contains("public static string? DiagnoseAny(", StringComparison.Ordinal)
            && store972.Contains("Diagnose(imdbId, season, langTag + FillTagSuffix, seasonSignature)", StringComparison.Ordinal)
            && store972.Contains("langTag + FillTagSuffix", StringComparison.Ordinal),
            "DiagnoseAny deckt beide Schluessel nicht ab");
        Check(
            "UP-40: die Diagnose unterscheidet Folgenliste und Dateien",
            store972.Contains("aired list and files differ", StringComparison.Ordinal)
            && store972.Contains("files differ", StringComparison.Ordinal)
            && store972.Contains("aired list differs", StringComparison.Ordinal),
            "Unterscheidung fehlt");
        Check(
            "UP-40: der Lauf schreibt die Zeile",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"))
                .Contains("pack verdict re-examined", StringComparison.Ordinal),
            "Log-Zeile fehlt");


        // ---- UP-34 (UP-34_T): ein Ankunftslauf behaelt seine Kennungen -----------------------------
        string disp973 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeEventDispatcher.cs"));
        int cut = disp973.IndexOf("_cycleActive = true;", StringComparison.Ordinal);
        int end = cut > 0 ? disp973.IndexOf("var eventDirection", cut, StringComparison.Ordinal) : -1;
        string nonActive = cut > 0 && end > cut ? disp973.Substring(cut, end - cut) : "";
        Check(
            "UP-34: TimerFired leert das Kennungsfeld nicht vorzeitig",
            nonActive.Contains("pending = _pendingEventIds;", StringComparison.Ordinal)
            && !nonActive.Contains("_pendingEventIds = null;", StringComparison.Ordinal),
            "Feld wird vor dem Lauf geleert");
        Check(
            "UP-34: der Lauf verbraucht das Feld selbst",
            disp973.Contains("onlyItems = _pendingEventIds;", StringComparison.Ordinal)
            && disp973.Contains("_pendingEventIds = null; // consumed by this cycle", StringComparison.Ordinal),
            "PrepareCycleState verbraucht nicht");
        Check(
            "UP-34: laufender Zyklus uebergibt weiter an den Nachlauf",
            disp973.Contains("debounce fired during a running cycle", StringComparison.Ordinal),
            "Nachlauf-Uebergabe fehlt");


        // ---- UP-44 (UP-44_T): eine Marke ohne Kennung schliesst keine Staffel -----------------------
        string reg975 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check(
            "UP-44: HasPack prueft die Belegbarkeit",
            reg975.Contains("&& Belegbar(source, row)", StringComparison.Ordinal),
            "Belegbar fehlt im Tor");
        Check(
            "UP-44: bei SubDL entscheidet das Hochlade-Feld, tvsubtitles bleibt ausgenommen",
            reg975.Contains("string.Equals(source, PackEntity.SubdlSource, StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && reg975.Contains("|| row.UploadedAt is not null", StringComparison.Ordinal),
            "Ausnahme fehlt");
        Check(
            "UP-44: der uebergangene Fall wird protokolliert",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"))
                .Contains("has no upload recorded, so it does not close the season", StringComparison.Ordinal),
            "Log-Zeile fehlt");


        // ---- ST-24 (ST-24_T): die Titelsperre steigt in Stufen -------------------------------------
        string tfs974 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/TitleFailureStore.cs"));
        Check(
            "ST-24: die Kaskade steht bei 12, 50 und 156 Stunden",
            tfs974.Contains("TimeSpan.FromHours(12),", StringComparison.Ordinal)
            && tfs974.Contains("TimeSpan.FromHours(50),", StringComparison.Ordinal)
            && tfs974.Contains("TimeSpan.FromHours(156),", StringComparison.Ordinal),
            "Kaskade fehlt");
        Check(
            "ST-24: ab der vierten Sperre wird nicht mehr geoeffnet",
            tfs974.Contains("public const int NeverRung = 4;", StringComparison.Ordinal)
            && tfs974.Contains("return DateTime.MaxValue;", StringComparison.Ordinal),
            "Endstufe fehlt");
        Check(
            "ST-24: die Zeile zaehlt die Sperre mit",
            tfs974.Contains("row.Closings += 1;", StringComparison.Ordinal)
            && tfs974.Contains("ReopenAt(row.Written, id, row.Closings)", StringComparison.Ordinal),
            "Stufe wird nicht gezaehlt");


        // ---- UP-44 (UP-44_T2): die Marke sagt "hochgeladen", die Kennung kommt spaeter ----------------
        Check(
            "UP-44: der Pack-Name wird nicht mehr als Kennung eingetragen",
            !ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"))
                .Contains("?? plan.Name", StringComparison.Ordinal),
            "Name faellt weiterhin als Kennung ein");
        Check(
            "UP-44: die Marke bleibt ohne Kennung erhalten",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/SeasonPackCoordinator.cs"))
                .Contains("the note says uploaded and stays without an id", StringComparison.Ordinal),
            "Hinweis fehlt");
        Check(
            "UP-44: die Kennung ist ein Griff, kein Beleg",
            reg975.Contains("row.UploadedAt is not null", StringComparison.Ordinal)
            && !reg975.Contains("char.IsDigit", StringComparison.Ordinal),
            "Kennung entscheidet weiterhin ueber den Beleg");


        // ---- UP-42 (UP-42_T): die Quittung wird je Folge gelesen ------------------------------------
        string pipe977 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        string reg977 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check(
            "UP-42: der Plan fragt die Quittungen je Folge",
            pipe977.Contains("Registry.UploadedPairsOfEpisode(imdbId, season, episode.IndexNumber ?? 0)", StringComparison.Ordinal),
            "Abfrage je Folge fehlt");
        Check(
            "UP-42: eine gefuellte Zeile zaehlt, eine leere nicht",
            reg977.Contains("string.Equals(x.Status, SubtitleStatus.Uploaded, StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && reg977.Contains("&& x.Season == season", StringComparison.Ordinal)
            && reg977.Contains("&& x.Episode == episode", StringComparison.Ordinal),
            "Bedingung der Quittung fehlt");
        Check(
            "UP-42: der Medien-Hash bleibt der zweite Zeuge",
            pipe977.Contains("foreach (var row in Registry.GetEmbeds(mediaHash))", StringComparison.Ordinal),
            "zweiter Zeuge entfernt");
        Check(
            "UP-42: die Quittung zaehlt auch bei der Staffelfrage",
            reg977.Contains("foreach (var wagen in _db.Sidecars", StringComparison.Ordinal)
            && reg977.Contains("numbers.Add(wagen.Episode!.Value);", StringComparison.Ordinal),
            "Seitenwagen-Zeuge fehlt in EpisodesWithLanguage");

        // LG-15 (Betreiberbefund 15.12.2026: „Der run end state wird weiterhin nicht so persistiert,
        // dass er den Neustart überlebt"): das Aufraeumen offener Zeilen muss SOFORT schreiben.
        var reg1042 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/WorkerRunRegistry.cs"));
        int start1042 = reg1042.IndexOf("public int CloseOpenRunsOnStartup", StringComparison.Ordinal);
        int ende1042 = start1042 < 0 ? -1 : reg1042.IndexOf("return offen.Count;", start1042, StringComparison.Ordinal);
        Check(
            "LG-15: das Schliessen offener Zeilen steht sofort in der Datei",
            start1042 >= 0 && ende1042 > start1042
            && reg1042.Substring(start1042, ende1042 - start1042).Contains("_db.SaveNow()", StringComparison.Ordinal),
            "ohne SaveNow bleibt das Ende im Kontext stehen");

        // QA-05 (Betreiberauftrag 15.12.2026: „Wie kann man den Speicherbedarf bei run optimieren?"):
        // am Laufende fallen Tracker UND Zeilenlisten; die Beobachtung hat einen leichten Endpunkt.
        var db1043 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        var diag1043 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeDiagnosticsController.cs"));
        Check(
            "QA-05: das Laufende gibt Tracker und Zeilenlisten frei",
            db1043.Contains("public void ReleaseTracker()", StringComparison.Ordinal)
            && db1043.Contains("Files.ForgetCache();", StringComparison.Ordinal)
            && db1043.Contains("Sidecars.ForgetCache();", StringComparison.Ordinal)
            && db1043.Contains("_rowCache.Clear();", StringComparison.Ordinal),
            "die Zeilenlisten werden am Laufende nicht geleert");
        Check(
            "QA-05: /Memory liest keine Tabelle",
            diag1043.Contains("[HttpGet(\"Memory\")]", StringComparison.Ordinal)
            && diag1043.Contains("ReadMemory(plugin.SharedDbContext.Context)", StringComparison.Ordinal)
            && diag1043.Contains("? ReadMemory(db.Context) : null", StringComparison.Ordinal),
            "der leichte Endpunkt fehlt oder teilt sich die Tabellenlesung nicht");

        // LG-22 (Betreiberanweisung 15.12.2026: „Ram diagnosepunkt bitte unter expert gui ein
        // ausschaltbar unter general gestalten. Default off.").
        var cfg1044 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/PluginConfiguration.cs"));
        Check(
            "LG-22: der Speicherbericht ist standardmaessig aus",
            cfg1044.Contains("public bool MemoryReportEnabled { get; set; } = false;", StringComparison.Ordinal),
            "Default ist nicht off");
        Check(
            "LG-22: aus heisst 404 und kein Memory-Block",
            diag1043.Contains("if (!plugin.Configuration.MemoryReportEnabled)", StringComparison.Ordinal)
            && diag1043.Contains("return NotFound(new { error = \"memory report is disabled (LG-22)\" })", StringComparison.Ordinal)
            && diag1043.Contains("plugin.Configuration.MemoryReportEnabled ? ReadMemory(db.Context) : null", StringComparison.Ordinal),
            "der Schalter wird nicht ausgewertet");

        // LG-23 (Betreiberanweisung 31.12.2026: Lese-/Schreib-Endpunkt fuer die SQLite-Datenbanken).
        var cfgDbConsole = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/PluginConfiguration.cs"));
        var guiDbConsole = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        var dbCtrlSource = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeDatabaseController.cs"));
        Check(
            "LG-23: der Database-Console-Schalter ist standardmaessig aus",
            cfgDbConsole.Contains("public bool DatabaseConsoleEnabled { get; set; } = false;", StringComparison.Ordinal));
        Check(
            "LG-23: der Schalter steht im Expert-Reiter unter General",
            guiDbConsole.Contains("id=\"DatabaseConsoleEnabled\"", StringComparison.Ordinal)
            && guiDbConsole.Contains("<span>Database console</span>", StringComparison.Ordinal)
            && guiDbConsole.Contains("Read and write the plugin's SQLite databases at /Plugins/SubdlSync/Database. Off: HTTP 404. Default: off.", StringComparison.Ordinal));
        Check(
            "LG-23: die Seite laedt und speichert den Schalter",
            guiDbConsole.Contains("dbConsoleSwitch.checked = config.DatabaseConsoleEnabled === true;", StringComparison.Ordinal)
            && guiDbConsole.Contains("config.DatabaseConsoleEnabled = dbConsoleSwitchSave.checked;", StringComparison.Ordinal));
        Check(
            "LG-23: der Controller traegt Route und Authorize",
            dbCtrlSource.Contains("[Route(\"Plugins/SubdlSync\")]", StringComparison.Ordinal)
            && dbCtrlSource.Contains("[Authorize]", StringComparison.Ordinal));
        Check(
            "LG-23: aus heisst 404 fuer GET und POST",
            CountOccurrences(dbCtrlSource, "return NotFound(new { error = \"database console is disabled (LG-23)\" })") == 2,
            "404 wird nicht fuer beide Methoden ausgeworfen");
        Check(
            "LG-23: nur die vier erlaubten Datenbanken sind erreichbar",
            dbCtrlSource.Contains("[\"main\"] = \"sub-scribe.sqlite\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("[\"reports\"] = \"sub-scribe-reports.sqlite\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("[\"search-cache\"] = \"api-search-cache.sqlite\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("[\"audio-fit\"] = \"audio-fit.sqlite\"", StringComparison.Ordinal));
        Check(
            "LG-23: Pfadzeichen im db-Namen werden zurueckgewiesen",
            dbCtrlSource.Contains("db.Contains('/', StringComparison.Ordinal)", StringComparison.Ordinal)
            && dbCtrlSource.Contains("db.Contains('\\\\', StringComparison.Ordinal)", StringComparison.Ordinal)
            && dbCtrlSource.Contains("db.Contains(\"..\", StringComparison.Ordinal)", StringComparison.Ordinal));
        Check(
            "LG-23: GET erlaubt nur SELECT/WITH/PRAGMA/EXPLAIN",
            dbCtrlSource.Contains("AllowedReadStarts", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"SELECT\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"WITH\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"PRAGMA\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"EXPLAIN\"", StringComparison.Ordinal));
        Check(
            "LG-23: POST erlaubt nur INSERT/UPDATE/DELETE",
            dbCtrlSource.Contains("AllowedWriteStarts", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"INSERT\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"UPDATE\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"DELETE\"", StringComparison.Ordinal));
        Check(
            "LG-23: POST verbietet DDL, ATTACH/DETACH und PRAGMA",
            dbCtrlSource.Contains("ForbiddenWriteStarts", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"CREATE\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"DROP\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"ALTER\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"VACUUM\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"REINDEX\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"ATTACH\"", StringComparison.Ordinal)
            && dbCtrlSource.Contains("\"DETACH\"", StringComparison.Ordinal));
        Check(
            "LG-23: nur ein Statement pro Aufruf",
            dbCtrlSource.Contains("only one statement is allowed", StringComparison.Ordinal));
        Check(
            "LG-23: GET liest read-only und beschneidet auf 500 Zeilen",
            dbCtrlSource.Contains("Mode = SqliteOpenMode.ReadOnly", StringComparison.Ordinal)
            && dbCtrlSource.Contains("RowLimit = 500", StringComparison.Ordinal));
        Check(
            "LG-23: POST schreibt read-write und loggt ohne SQL-Text",
            dbCtrlSource.Contains("Mode = SqliteOpenMode.ReadWriteCreate", StringComparison.Ordinal)
            && dbCtrlSource.Contains("[Sub Scribe-DB] write {Db}: {RowsAffected} row(s)", StringComparison.Ordinal));
        Check(
            "LG-23: POST verwendet nur Parameter, kein String-Kleben",
            dbCtrlSource.Contains("public List<JsonElement> Params", StringComparison.Ordinal)
            && dbCtrlSource.Contains("@p", StringComparison.Ordinal));

        // TM-27 (Betreiberanweisung 31.12.2026: IMDb/TMDb-IDs gegen TMDb pruefen und zurueckschreiben).
        var cfgIdCorr = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/PluginConfiguration.cs"));
        var guiIdCorr = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        var workerOffSource = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/WorkerOffState.cs"));
        var workerRegSource = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/WorkerRunRegistry.cs"));
        var quotaSource = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeQuotaService.cs"));
        var idCorrSeederSource = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        var dispSource = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeEventDispatcher.cs"));
        var idWorkerSource = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/LibraryIdsWorker.cs"));
        Check(
            "TM-27: der ID-Korrektur-Schalter ist standardmaessig aus",
            cfgIdCorr.Contains("public bool CorrectLibraryIdsEnabled { get; set; } = false;", StringComparison.Ordinal));
        var expertPart = guiIdCorr.Substring(guiIdCorr.IndexOf("data-tab-content=\"expert\"", StringComparison.Ordinal));
        Check(
            "TM-27: der Schalter steht im Essential-Reiter (nicht mehr im Expert)",
            guiIdCorr.Contains("id=\"CorrectLibraryIdsEnabled\"", StringComparison.Ordinal)
            && guiIdCorr.Contains("<h3>Library IDs</h3>", StringComparison.Ordinal)
            && guiIdCorr.Contains("<span>Correct IMDb / TMDb ids from TMDb</span>", StringComparison.Ordinal)
            && guiIdCorr.Contains("Tests each item's ids against TMDb by title and year and writes the ids back to the Jellyfin library when TMDb's exact match differs. Default: off.", StringComparison.Ordinal)
            && !expertPart.Contains("id=\"CorrectLibraryIdsEnabled\"", StringComparison.Ordinal));
        Check(
            "TM-27: die Seite laedt und speichert den Schalter",
            guiIdCorr.Contains("correctIdsSwitch.checked = config.CorrectLibraryIdsEnabled === true;", StringComparison.Ordinal)
            && guiIdCorr.Contains("config.CorrectLibraryIdsEnabled = correctIdsSwitchSave.checked;", StringComparison.Ordinal));
        Check(
            "TM-27: die Registry kennt den eigenen Worker",
            workerRegSource.Contains("LibraryIdsWorkerKey = \"ScribeLibraryIdsWorker\"", StringComparison.Ordinal)
            && workerRegSource.Contains("(LibraryIdsWorkerKey, \"IDs\")", StringComparison.Ordinal));
        Check(
            "TM-27: der Worker ist off wenn der Schalter aus ist",
            workerOffSource.Contains("string.Equals(workerKey, WorkerRunRegistry.LibraryIdsWorkerKey", StringComparison.Ordinal)
            && workerOffSource.Contains("!config.CorrectLibraryIdsEnabled", StringComparison.Ordinal));
        Check(
            "TM-27: die Statusnotiz zeigt 'library ids off' an",
            quotaSource.Contains("library ids off", StringComparison.Ordinal)
            && quotaSource.Contains("WorkerRunRegistry.LibraryIdsWorkerKey", StringComparison.Ordinal));
        Check(
            "TM-27: der Seeder sammelt Kandidaten fuer den ID-Worker",
            idCorrSeederSource.Contains("IdCandidates", StringComparison.Ordinal)
            && idCorrSeederSource.Contains("LibraryIdsWorker.FromItem(item)", StringComparison.Ordinal));
        Check(
            "TM-27: der Dispatcher startet den Worker vor den Queues",
            dispSource.Contains("WorkerRunRegistry.LibraryIdsWorkerKey", StringComparison.Ordinal)
            && dispSource.Contains("RunAsync(snapshot.IdCandidates", StringComparison.Ordinal)
            && dispSource.Contains("nothing to test", StringComparison.Ordinal));
        Check(
            "TM-27: der Worker ruft ILibraryManager.UpdateItemAsync auf",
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

        // Laufzeit-Checks gegen den Controller.
        var dbConsoleDir = Path.Combine(Path.GetTempPath(), "scribe-lg23-" + Guid.NewGuid().ToString("N"));
        var dbConsolePlugin = CreateTestPlugin(dbConsoleDir);
        SetDatabaseControllerTestPlugin(dbConsolePlugin);
        try
        {
            var dbConsoleCtrl = NewDatabaseController();

            dbConsolePlugin.Configuration.DatabaseConsoleEnabled = false;
            var getOff = await dbConsoleCtrl.Query("main", "SELECT 1").ConfigureAwait(false);
            Check("LG-23: GET liefert 404 wenn der Schalter aus ist", getOff is NotFoundObjectResult);
            var postOff = await dbConsoleCtrl.Execute(new ScribeDatabaseController.DatabaseConsoleRequest { Db = "main", Sql = "SELECT 1" }).ConfigureAwait(false);
            Check("LG-23: POST liefert 404 wenn der Schalter aus ist", postOff is NotFoundObjectResult);

            dbConsolePlugin.Configuration.DatabaseConsoleEnabled = true;
            var getMain = await dbConsoleCtrl.Query("main", "SELECT name FROM sqlite_master WHERE type='table'").ConfigureAwait(false);
            Check(
                "LG-23: GET liefert Spalten und Zeilen aus main",
                getMain is OkObjectResult okMain
                && okMain.Value is ScribeDatabaseController.DatabaseConsoleResponse respMain
                && respMain.Columns.Contains("name")
                && respMain.Rows.Count >= 0
                && respMain.Truncated == false);

            var getUnknown = await dbConsoleCtrl.Query("nope", "SELECT 1").ConfigureAwait(false);
            Check("LG-23: unbekannter db-Name liefert 400", getUnknown is BadRequestObjectResult);

            var getTraversal = await dbConsoleCtrl.Query("../main", "SELECT 1").ConfigureAwait(false);
            Check("LG-23: Pfad-Traversal im db-Namen liefert 400", getTraversal is BadRequestObjectResult);

            var getDelete = await dbConsoleCtrl.Query("main", "DELETE FROM sqlite_master").ConfigureAwait(false);
            Check("LG-23: GET mit DELETE liefert 400", getDelete is BadRequestObjectResult);

            var getTwo = await dbConsoleCtrl.Query("main", "SELECT 1; SELECT 2").ConfigureAwait(false);
            Check("LG-23: GET mit zwei Statements liefert 400", getTwo is BadRequestObjectResult);

            var postDrop = await dbConsoleCtrl.Execute(new ScribeDatabaseController.DatabaseConsoleRequest { Db = "main", Sql = "DROP TABLE IF EXISTS x" }).ConfigureAwait(false);
            Check("LG-23: POST mit DROP liefert 400", postDrop is BadRequestObjectResult);
            var postPragma = await dbConsoleCtrl.Execute(new ScribeDatabaseController.DatabaseConsoleRequest { Db = "main", Sql = "PRAGMA journal_mode = DELETE" }).ConfigureAwait(false);
            Check("LG-23: POST mit PRAGMA liefert 400", postPragma is BadRequestObjectResult);
            var postAttach = await dbConsoleCtrl.Execute(new ScribeDatabaseController.DatabaseConsoleRequest { Db = "main", Sql = "ATTACH DATABASE ':memory:' AS aux" }).ConfigureAwait(false);
            Check("LG-23: POST mit ATTACH liefert 400", postAttach is BadRequestObjectResult);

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


        // SR-40 (Betreiberbefund 15.12.2026: „no hour or day..... wtf soll das sein?"): die Zeile
        // eines echten Kontingents nennt das Fenster, das die Quelle selbst mitliefert.
        var snap1045 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeQuotaSnapshot.cs"));
        var subdl1045 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlStatus.cs"));
        var bau1045 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeQuotaService.cs"));
        Check(
            "SR-40: der Schnappschuss liest das Fenster der Quelle",
            snap1045.Contains("DownloadsPeriod", StringComparison.Ordinal)
            && snap1045.Contains("SearchPeriod", StringComparison.Ordinal)
            && snap1045.Contains("Text(s, \"period\")", StringComparison.Ordinal)
            && snap1045.Contains("Text(d, \"period\")", StringComparison.Ordinal),
            "period wird nicht aus search/downloads gelesen");
        Check(
            "SR-40: SubDL gibt sein Fenster an die Zeile weiter",
            subdl1045.Contains("Period = (forDownload ? zahlen?.DownloadsPeriod : zahlen?.SearchPeriod)", StringComparison.Ordinal),
            "Period fehlt in der Kontingent-Auskunft von SubDL");
        Check(
            "SR-40: das Fenster haengt hinter der Richtung, es ersetzt sie nicht",
            bau1045.Contains("+ (antwort.Period is { Length: > 0 } periode1045 ? \" (\" + periode1045 + \")\" : string.Empty)", StringComparison.Ordinal)
            && bau1045.Contains("\"requests (\" + fenster839 + \")\"", StringComparison.Ordinal),
            "der Zeilenbau haengt das Fenster nicht an die Richtung an");

        // ST-47 (Betreiberfrage 15.12.2026: „Are there generell recommendations how to handle a
        // sqllite db to optimise pace and ram at the same time?"): drei Grenzen und eine Rueckgabe.
        var db1046 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        Check(
            "ST-47: der Seitencache steht ausdruecklich auf 2 MB",
            db1046.Contains("PRAGMA cache_size=-2000;", StringComparison.Ordinal)
            && !db1046.Contains("PRAGMA cache_size=-8000;", StringComparison.Ordinal),
            "cache_size fehlt oder steht ueber dem Vorgabewert");
        Check(
            "ST-47: der Deckel steht in ConfigurePragmas, keine Schein-Pragmas",
            Substring(db1046, "public void ConfigurePragmas()", "public string ReadJournalMode()")
                .Contains("PRAGMA cache_size=-2000;", StringComparison.Ordinal)
            && !db1046.Contains("PRAGMA mmap_size", StringComparison.Ordinal)
            && !db1046.Contains("PRAGMA temp_store", StringComparison.Ordinal),
            "der Deckel steht ausserhalb des Blocks oder ein Schein-Pragma ist zurueck");
        Check(
            "ST-47: der Cache wird am Laufende freigegeben",
            Substring(db1046, "public void ReleaseTracker()", "private bool RestoreTracker()")
                .Contains("PRAGMA shrink_memory;", StringComparison.Ordinal),
            "shrink_memory fehlt in ReleaseTracker");

        // UP-44 (Betreiberfrage 15.12.2026: „Kann man nicht stueckweise auf das jf Objekt zugreifen wenn
        // man es braucht, muss das alles auf einmal in den ram?"): Kennungen statt Objekte.
        var up1047 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check(
            "UP-44: die Pack-Ablagen fuehren Kennungen",
            up1047.Contains("Dictionary<(string ImdbId, int Season), List<Guid>> _seasonEpisodeIds", StringComparison.Ordinal)
            && up1047.Contains("Dictionary<(string ImdbId, int Season), List<Guid>> _completeSeasonItemIds", StringComparison.Ordinal)
            && !up1047.Contains("List<BaseItem>> _seasonEpisodes", StringComparison.Ordinal),
            "die Ablagen halten weiter BaseItems");
        Check(
            "UP-44: die Objekte kommen beim Bedarf aus der Bibliothek",
            up1047.Contains("private List<BaseItem> ResolveItems(IReadOnlyList<Guid> ids)", StringComparison.Ordinal)
            && up1047.Contains("_libraryManager.GetItemById(id)", StringComparison.Ordinal)
            && up1047.Contains("return ResolveItems(ids);", StringComparison.Ordinal),
            "ResolveItems fehlt oder wird nicht benutzt");
        Check(
            "UP-44: die Staffelobjekte leben nur fuer ihre Auswertung",
            Substring(up1047, "private List<BaseItem> SeasonItems(string imdbId, int season)", "UP-22: does this library item stand")
                .Contains("ids = episodes.Select(x => x.Id).ToList();", StringComparison.Ordinal),
            "SeasonItems legt die Objekte statt der Kennungen ab");

        // DL-14 (dieselbe Frage fuer den Download: „muss das alles auf einmal in den ram?").
        var down1048 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        Check(
            "DL-14: die Warteschlange fuehrt Plaetze",
            down1048.Contains("internal readonly record struct QueueSlot(", StringComparison.Ordinal)
            && down1048.Contains("var items = new List<QueueSlot>();", StringComparison.Ordinal)
            && !down1048.Contains("var alle = CollectItems(_config.SelectedLibraries);", StringComparison.Ordinal),
            "die Warteschlange haelt weiter BaseItems");
        Check(
            "DL-14: das Objekt kommt je Platz aus der Bibliothek",
            down1048.Contains("var item = _libraryManager.GetItemById(items[pos].Id);", StringComparison.Ordinal)
            && down1048.Contains("var pulled = new List<QueueSlot>();", StringComparison.Ordinal),
            "der Durchlauf holt das Objekt nicht je Platz");
        Check(
            "DL-14: der Pack-Nachzuegler vergleicht Staffel, Folge und Serie ohne Objekt",
            down1048.Contains("kandidat.Episode is int number", StringComparison.Ordinal)
            && down1048.Contains("kandidat.Season == cover.Season", StringComparison.Ordinal)
            && down1048.Contains("kandidat.SeriesId == cover.SeriesId", StringComparison.Ordinal),
            "der Nachzuegler braucht noch das Objekt");
        // QA-06: die Bibliothek wird blockweise gelesen statt am Stueck.
        var walk1049 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/LibraryWalk.cs"));
        var up1049 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check(
            "QA-06: die Bibliothek wird seitenweise gelesen",
            walk1049.Contains("internal const int BlockSize = 100;", StringComparison.Ordinal)
            && walk1049.Contains("StartIndex = start,", StringComparison.Ordinal)
            && walk1049.Contains("Limit = blockSize,", StringComparison.Ordinal)
            && walk1049.Contains("EnableTotalRecordCount = start == 0,", StringComparison.Ordinal),
            "der Walk holt die Bibliothek weiter am Stueck");
        Check(
            "QA-06: eine fehlende Kennung faellt auf den ganzen Weg zurueck",
            walk1049.Contains("ids.Count < erwartet", StringComparison.Ordinal)
            && walk1049.Contains("return WholeLibrary(libraryManager, folder, scope);", StringComparison.Ordinal),
            "der Walk prueft seine Vollstaendigkeit nicht");
        Check(
            "QA-06: beide Richtungen lesen ueber den Walk",
            down1048.Contains("foreach (var block in LibraryWalk.Blocks(_libraryManager, _config.SelectedLibraries, _logger))", StringComparison.Ordinal)
            && !down1048.Contains("private List<BaseItem> CollectItems(", StringComparison.Ordinal)
            && up1049.Contains("internal readonly record struct UploadSlot(", StringComparison.Ordinal)
            && up1049.Contains("var items = new List<UploadSlot>();", StringComparison.Ordinal),
            "eine Richtung sammelt weiter alle Objekte");
        // LG-22: der Bericht nennt die Zeilen je Area.
        var diag1050 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeDiagnosticsController.cs"));
        Check(
            "LG-22: der Speicherbericht teilt die Zeilen nach Area auf",
            diag1050.Contains("TrackedByArea = TrackedRowsByArea(db)", StringComparison.Ordinal)
            && diag1050.Contains("private static Dictionary<string, int> TrackedRowsByArea(", StringComparison.Ordinal)
            && diag1050.Contains(".GroupBy(e => e.Entity.GetType().Name", StringComparison.Ordinal),
            "die Aufteilung nach Area fehlt");
        Check(
            "LG-22: die Aufteilung liest unter demselben Schloss und fasst keine Tabelle an",
            diag1050.Contains("lock (db.Gate)", StringComparison.Ordinal)
            && !diag1050.Contains("db.Set<", StringComparison.Ordinal),
            "die Aufteilung liest Tabellen");
        // ST-48: grosse Areas werden als Auskunft gelesen.
        var db1051 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        var storeSource1058 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/PackSeasonStore.cs"));
        var store1051 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"));
        Check(
            "ST-48: es gibt Project und CountWhere",
            db1051.Contains("public List<TResult> Project<TResult>(Expression<Func<TEntity, TResult>> selector)", StringComparison.Ordinal)
            && db1051.Contains("public int CountWhere(Expression<Func<TEntity, bool>> where)", StringComparison.Ordinal)
            && db1051.Contains("AsNoTracking().Select(selector)", StringComparison.Ordinal),
            "die Auskunftswege fehlen");
        Check(
            "ST-48: Belege und Urteile werden nicht mehr als Objekte geholt",
            store1051.Contains("db.Uploads.Project(r => new { r.SubjectId, r.Source })", StringComparison.Ordinal)
            && store1051.Contains("db.References.Project(r => new { r.SubjectId, r.Source })", StringComparison.Ordinal)
            && !store1051.Contains("db.Uploads.FindAll().Select", StringComparison.Ordinal),
            "eine der grossen Areas wird weiter als Objekt geholt");
        // ST-49: eine Marke zu lesen laedt keine Area.
        Check(
            "ST-49: FindByIdDetached fragt die Datenbank nach dem Schluessel",
            db1051.Contains("public TEntity? FindByIdDetached(string id)", StringComparison.Ordinal)
            && db1051.Contains("AsNoTracking().FirstOrDefault(where)", StringComparison.Ordinal)
            && db1051.Contains("keySql: e => e.SubjectId + \"|\" + e.Source", StringComparison.Ordinal),
            "der losgeloeste Schluesselzugriff fehlt");
        Check(
            "ST-49: MarkOf liest Belege und Urteile losgeloest",
            store1051.Contains("db.Uploads.FindByIdDetached(schluessel)", StringComparison.Ordinal)
            && store1051.Contains("db.References.FindByIdDetached(schluessel)", StringComparison.Ordinal),
            "MarkOf laedt weiter die Area");
        // ST-49: die Spurensuche fragt die Datenbank.
        var hash1053 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check(
            "ST-49: es gibt FindWhere und FindOneWhere",
            db1051.Contains("public List<TEntity> FindWhere(Expression<Func<TEntity, bool>> where)", StringComparison.Ordinal)
            && db1051.Contains("public TEntity? FindOneWhere(Expression<Func<TEntity, bool>> where)", StringComparison.Ordinal),
            "die Suchwege fehlen");
        Check(
            "ST-49: die Spurensuche holt keine Area mehr",
            hash1053.Contains("_db.Tracks.FindWhere(x => x.MediaHash == mediaHash)", StringComparison.Ordinal)
            && hash1053.Contains("_db.Tracks.FindOneWhere(x => x.MediaHash == mediaHash && x.SubPos == subPos)", StringComparison.Ordinal)
            && !hash1053.Contains("_db.Tracks.Find(x => x.MediaHash == mediaHash)", StringComparison.Ordinal),
            "die Spurensuche laedt weiter die Area");
        // ST-51: die Sprachpflege laedt keine Tabelle.
        Check(
            "ST-51: die Vorabfrage liest nur die verschiedenen Werte",
            db1051.Contains("private bool SpracheBrauchtKanon()", StringComparison.Ordinal)
            && db1051.Contains(".Select(r => r.Language).Distinct().ToList()", StringComparison.Ordinal),
            "die Vorabfrage fehlt");
        Check(
            "ST-51: der Sprachbefund laeuft einmal je Prozess",
            db1051.Contains("private static bool _sprachbefundGelaufen;", StringComparison.Ordinal)
            && db1051.Contains("private void SprachbefundEinmal()", StringComparison.Ordinal),
            "der Befund laeuft weiter bei jeder Konstruktion");
        // ST-51: eine Wanderung, die nichts aendert, ist keine.
        Check(
            "ST-51: steht der Schluessel schon so da, wird nicht geschrieben",
            db1051.Contains("if (string.Equals(neuerSchluessel, row.Id, StringComparison.Ordinal))", StringComparison.Ordinal),
            "der Schluesselvergleich fehlt");
        Check(
            "ST-51: die Vorabfrage zaehlt Grossschreibung als Kanon",
            db1051.Contains("!string.Equals(iso.ToUpperInvariant(), sprache, StringComparison.Ordinal)", StringComparison.Ordinal),
            "die Vorabfrage sieht Grossschreibung als Abweichung");
        // ST-51: der Speicher schreibt den Schluessel in der Schreibweise der Wanderung.
        Check(
            "ST-51: KeyOf bildet den kanonischen Tag in Grossbuchstaben",
            storeSource1058.Contains("(iso ?? sprache).ToUpperInvariant() + rest", StringComparison.Ordinal),
            "KeyOf senkt den Tag weiter");
        // ST-52: die Hash-Wanderung laedt keine Spur-Tabelle.
        Check(
            "ST-52: die Spurensuche der Wanderung geht in die Datenbank",
            hash1053.Contains("_db.Tracks.FindWhere(x => x.TrackId.StartsWith(alt.FileId))", StringComparison.Ordinal)
            && !hash1053.Contains("_db.Tracks.FindAll()\n            .Where(t => string.Equals(t.FileId", StringComparison.Ordinal),
            "die Wanderung laedt weiter die Spur-Tabelle");
        // ST-52: die Beleg-Pruefung liest eine Auskunft.
        Check(
            "ST-52: die Beleg-Pruefung liest Spuren als Auskunft",
            hash1053.Contains("var spurAuskunft = _db.Tracks.Project(x => new", StringComparison.Ordinal)
            && !hash1053.Contains("foreach (var zeile in _db.Tracks.FindAll().ToList())", StringComparison.Ordinal),
            "die Beleg-Pruefung laedt weiter alle Spuren");
        // ST-48: die Datenbank-Auffrischung liest Auskuenfte.
        var refresh1059 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeDatabaseRefreshTask.cs"));
        Check(
            "ST-48: die Wurzelbestimmung liest nur die Pfade",
            refresh1059.Contains("db.Files\n                        .Project(m => m.Path)", StringComparison.Ordinal),
            "die Wurzelbestimmung laedt die Datei-Tabelle");
        Check(
            "ST-48: der Flag-Nachtrag holt erst die Kennungen",
            refresh1059.Contains("Project(x => !x.Forced.HasValue, x => x.ContentHash!)", StringComparison.Ordinal),
            "der Flag-Nachtrag laedt alle Beistellungen");
        Check(
            "ST-48: die offenen Paare lesen eine Auskunft",
            refresh1059.Contains(".Project(m => new { m.Path, m.JellyfinItemId })", StringComparison.Ordinal),
            "die Paar-Pruefung laedt ganze Dateien");
        // ST-48: Staffelfrage und Aufraeumarbeit lesen Auskuenfte.
        Check(
            "ST-48: die Staffelplanung liest die Spuren als Auskunft",
            !hash1053.Contains("_db.Tracks.Find(e => true)", StringComparison.Ordinal)
            && hash1053.Contains("_db.Tracks.Project(x => new { x.MediaHash, x.Language, x.HearingImpaired })", StringComparison.Ordinal),
            "die Staffelplanung laedt weiter alle Spuren");
        Check(
            "ST-48: das Aufraeumen liest die Dateien als Auskunft",
            hash1053.Contains("_db.Files.Project(m => new { m.Path, m.OsHash })", StringComparison.Ordinal),
            "das Aufraeumen laedt weiter alle Dateien");
        Check(
            "ST-48: der Oshash-Schwund liest nur die Kennungen",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/OshashCache.cs"))
                .Contains("_db.Oshashes.Project(e => e.Id)", StringComparison.Ordinal),
            "der Schwund laedt weiter alle Eintraege");
        // ST-52: die Kennungsbildung fragt die Datenbank.
        Check(
            "ST-52: die Datei zur Spur kommt aus der Datenbank",
            db1051.Contains("Files.FindOneWhereDetached(f => f.OsHash == track.MediaHash)", StringComparison.Ordinal)
            && db1051.Contains("Files.FindOneWhereDetached(f => f.OsHash == sidecar.MediaHash)", StringComparison.Ordinal),
            "die Datei wird weiter ueber die ganze Tabelle gesucht");
        Check(
            "ST-52: die Kennungspruefung zaehlt statt zu laden",
            db1051.Contains("Files.CountWhere(f => f.FileId == ScribeIds.FileIdOf(id)) > 0", StringComparison.Ordinal)
            && db1051.Contains("Packs.CountWhere(p => p.PackId == ScribeIds.PackIdOf(id)) > 0", StringComparison.Ordinal),
            "die Kennungspruefung laedt weiter die Tabelle");
        Check(
            "ST-52: die Spurliste einer Datei sucht ueber den Praefix",
            db1051.Contains("Tracks.FindWhereDetached(t => t.TrackId.StartsWith(fileId))", StringComparison.Ordinal)
            && db1051.Contains("Sidecars.FindWhereDetached(s => s.TrackId.StartsWith(fileId))", StringComparison.Ordinal),
            "die Spurliste laedt weiter die ganze Tabelle");
        // ST-49: Leser verfolgen nicht.
        Check(
            "ST-49: es gibt die beiden lesenden Methoden",
            db1051.Contains("public TEntity? FindOneWhereDetached(", StringComparison.Ordinal)
            && db1051.Contains("public List<TEntity> FindWhereDetached(", StringComparison.Ordinal),
            "die lesenden Methoden fehlen");
        Check(
            "ST-49: die Leser benutzen sie",
            db1051.Contains("Files.FindOneWhereDetached(", StringComparison.Ordinal)
            && db1051.Contains("Tracks.FindWhereDetached(t => t.TrackId.StartsWith(fileId))", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/OshashCache.cs"))
                .Contains("Oshashes.FindByIdDetached(mediaPath)", StringComparison.Ordinal),
            "ein Leser verfolgt weiter");
        // SR-47: jede Ampel hat ihr eigenes Zeitlimit.
        var contract1063 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/MaintenanceContract.cs"));
        Check(
            "SR-47: der Vertrag nennt ein eigenes Limit",
            contract1063.Contains("TimeSpan StatusTimeout => TimeSpan.FromSeconds(20);", StringComparison.Ordinal),
            "die Selbstauskunft kennt kein eigenes Limit");
        Check(
            "SR-47: tvst bekommt sein eigenes Limit",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/SourceRegistry.cs"))
                .Contains("zeitlimit: TimeSpan.FromSeconds(40)", StringComparison.Ordinal),
            "tvst laeuft weiter mit dem gemeinsamen Limit");
        Check(
            "SR-47: der Abbruch nennt das Limit der Ampel",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs"))
                .Contains("eigenes.CancelAfter(quelle.StatusTimeout)", StringComparison.Ordinal),
            "die Seite bricht weiter mit einem festen Limit ab");
        // ST-47: die Subjektsuche laedt keine Tabelle, und der Speicher geht am Laufende zurueck.
        var store1064 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"));
        Check(
            "ST-47: die Subjektsuche fragt mit Bedingung",
            !store1064.Contains("db.Sidecars.FindAll()", StringComparison.Ordinal)
            && !store1064.Contains("db.Tracks.FindAll()", StringComparison.Ordinal),
            "die Subjektsuche zieht weiter eine ganze Tabelle in den Kontext");
        Check(
            "ST-47: der Speicher geht am Laufende zurueck",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                .Contains("GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true)", StringComparison.Ordinal),
            "nach dem Lauf bleibt der Speicher liegen");
        // ST-53: der Seeder fragt, ohne zu behalten.
        var reg1065 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check(
            "ST-53: die Existenzpruefung zaehlt in der Datenbank",
            reg1065.Contains("_db.Files.CountWhere(f => f.FileId == mediaHash) == 0", StringComparison.Ordinal),
            "die Existenzpruefung zieht weiter die Datei in den Kontext");
        Check(
            "ST-53: die gesuchte Spur kommt ohne Verfolgung",
            reg1065.Contains("_db.Tracks.FindOneWhereDetached(x => x.MediaHash == mediaHash && x.SubPos == subPos)", StringComparison.Ordinal),
            "die Spur bleibt beim Nachsehen verfolgt");
        // ST-53: die Sprachfrage einer Staffel ist eine Auskunft.
        Check(
            "ST-53: die Spuren liefern nur den Hash",
            reg1065.Contains("Project(e => e.Language == language && e.HearingImpaired == hearingImpaired, e => e.MediaHash)", StringComparison.Ordinal),
            "die Sprachfrage zieht weiter ganze Spuren in den Kontext");
        Check(
            "ST-53: die Beistellungen fragen mit Bedingung",
            reg1065.Contains("foreach (var wagen in _db.Sidecars", StringComparison.Ordinal)
            && reg1065.Contains("x => x.ImdbId == imdbId && x.Season == season && x.Forced != true", StringComparison.Ordinal),
            "die Beistellungen fragen nicht mit Bedingung");
        // ST-53: die Inhaltsfrage liest eine Auskunft.
        Check(
            "ST-53: Spuren und Beistellungen fragen mit Bedingung",
            reg1065.Contains("_db.Tracks.Project(x => x.ContentHash == contentHash,", StringComparison.Ordinal)
            && reg1065.Contains("_db.Sidecars.Project(x => x.ContentHash == contentHash,", StringComparison.Ordinal),
            "die Inhaltsfrage laedt weiter eine ganze Tabelle");
        Check(
            "ST-53: die Auskunft nennt die Felder des Urteils",
            reg1065.Contains("x => x.ContentHash == contentHash,", StringComparison.Ordinal),
            "die Inhaltsfrage liest ohne Bedingung");
        Check(
            "ST-49: eine Ja/Nein-Frage laedt keine Area",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                .Contains("return _db.Set<TEntity>().AsNoTracking().Any(predicate);", StringComparison.Ordinal)
            && !ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"))
                .Contains("return Rows().Any(compiled);", StringComparison.Ordinal),
            "Exists zieht weiter die ganze Tabelle in den Kontext");
        // ST-52: die Kennungs-Wanderung sucht in der Datenbank.
        var store1069 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"));
        Check(
            "ST-52: die Belege fragen mit Bedingung",
            store1069.Contains("x => x.UploadedId == oldId || x.DownloadSourceId == oldId,", StringComparison.Ordinal)
            && !store1069.Contains("db.References.FindAll()", StringComparison.Ordinal),
            "die Wanderung laedt weiter alle Belege");
        Check(
            "ST-52: geschrieben wird einzeln",
            store1069.Contains("var row = db.References.FindById(kennung.SubjectId + \"|\" + kennung.Source);", StringComparison.Ordinal),
            "die Zeile wird nicht einzeln geholt");
        // ST-47/ST-47: der Seeder gibt frei, und eine geschriebene Zeile darf vergessen werden.
        var seed1070 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check(
            "ST-47: der Scan gibt im finally frei",
            seed1070.Contains("scanDb?.EndBatch();", StringComparison.Ordinal)
            && seed1070.Contains("scanDb?.ReleaseTracker();", StringComparison.Ordinal),
            "der Seeder gibt seinen Speicher nicht zurueck");
        Check(
            "ST-47: die Freigabe steht auf beiden Wegen",
            seed1070.IndexOf("scanDb?.ReleaseTracker();", StringComparison.Ordinal)
            > seed1070.IndexOf("scanDb?.EndBatch();", StringComparison.Ordinal),
            "die Freigabe steht vor dem Sammelschreiben");
        var ctx1071 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Data/ScribeDbContext.cs"));
        Check(
            "ST-47: ForgetAfterSave haengt die Zeile ab",
            ctx1071.Contains("public void ForgetAfterSave(TEntity entity)", StringComparison.Ordinal)
            && ctx1071.Contains("_db.Entry(entity).State = EntityState.Detached;", StringComparison.Ordinal),
            "die Zeile bleibt nach dem Schreiben im Kontext");
        Check(
            "ST-47: Upsert fragt bei einem Fehlschlag die Datenbank",
            ctx1071.Contains("var ausDb = _db.Find<TEntity>(werte);", StringComparison.Ordinal),
            "der Upsert kennt nur den Zeilenspeicher");
        Check(
            "ST-47: der Hash-Cache nutzt den Haken",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/OshashCache.cs"))
                .Contains("_db.Oshashes.ForgetAfterSave(zeile);", StringComparison.Ordinal),
            "der Hash-Cache haelt seine Zeilen weiter");
        // UP-04: der Upload loest nur die Warteschlange auf.
        var up1074 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check(
            "UP-04: die Warteschlange wird je Eintrag aufgeloest",
            up1074.Contains("if (QueueFilter is { Count: > 0 })", StringComparison.Ordinal)
            && up1074.Contains("var it = _libraryManager.GetItemById(id);", StringComparison.Ordinal),
            "der Upload holt die Eintraege nicht einzeln");
        Check(
            "UP-04: die Bibliothek wird nur ohne Warteschlange gelesen",
            up1074.Contains("else", StringComparison.Ordinal)
            && up1074.IndexOf("foreach (var block in LibraryWalk.Blocks(", StringComparison.Ordinal)
                > up1074.IndexOf("var it = _libraryManager.GetItemById(id);", StringComparison.Ordinal),
            "der Walk steht weiter im Warteschlangen-Zweig");
        var qa105=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Qa/QaGates.cs"));
        var dl1087=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        var adc=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ArchiveDiskCache.cs"));

        // UP-47: die ZIP-Bytes einmal halten.
        var tv1094=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/TvSubtitlesClient.cs"));
        Check("UP-47: der Vorrat ist gedeckelt", tv1094.Contains("private const int PackBytesLimit = 4;", StringComparison.Ordinal), "die Grenze fehlt");
        Check("UP-47: der Treffer steht vor dem Plattenzugriff", tv1094.Contains("PackBytes.TryGetValue(", StringComparison.Ordinal), "der Trefferpfad fehlt");
        Check("UP-47: die Freigabe raeumt ihn mit ab", tv1094.Contains("PackBytes.Clear();", StringComparison.Ordinal), "die Freigabe fehlt");
        // UP-41: je Inhalt ein Kandidat je Item.
        var up1095=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check("UP-41: die Kandidatenliste wird vor dem Senden gefiltert", up1095.Contains("var einmalig = new List<(bool IsLoose", StringComparison.Ordinal), "der Filter fehlt");
        Check("UP-41: der Schluessel ist der Inhalts-Hash", up1095.Contains("gesehen.TryGetValue(inhaltsHash, out string? zuerst)", StringComparison.Ordinal), "der Schluessel fehlt");
        Check("UP-41: der zweite Kandidat wird verworfen", up1095.Contains("einmal gesendet (UP-41)", StringComparison.Ordinal), "die Verwerfung fehlt");
        // UP-42: `id` in der Einreichungsliste ist die Upload-Id.
        var api1096=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeApiClient.cs"));
        Check("UP-42: die veroeffentlichte Liste nennt ihre Herkunft", api1096.Contains("OwnSubtitleEntry.FromJson(item, published: true)", StringComparison.Ordinal), "die Herkunft fehlt");
        Check("UP-42: nur die veroeffentlichte Liste setzt die Eintrags-Id", api1096.Contains("e.EntryId = listedId;", StringComparison.Ordinal) && api1096.Contains("if (published)", StringComparison.Ordinal), "die Trennung fehlt");
        Check("UP-42: der Zustand liest weiter das Wort", ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlMaintenance.cs")).Contains("entry.Status.Contains(\"reject\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal), "die Wortpruefung fehlt");
        // UP-52: kein Laufzeitdeckel fuer den Nachlauf.
        Check("UP-52: das Deckelfeld ist weg", !ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/PluginConfiguration.cs")).Contains("PostprocessMaxRuntimeMinutes", StringComparison.Ordinal), "das Feld steht noch");
        Check("UP-52: der Nachlauf laeuft ohne Zeitlimit", up1095.Contains("var ct = CancellationToken.None;", StringComparison.Ordinal) && up1095.Contains("UP-52", StringComparison.Ordinal), "das Limit steht noch");
        Check("UP-52: die Spec nennt das Feld nicht mehr", !ReadText(Path.Combine(root, "docs/requirements/UP.md")).Contains("`PostprocessMaxRuntimeMinutes` (Default 5", StringComparison.Ordinal), "die Spec verspricht das Feld noch");
        // LG-20: eine Ampel je Aufruf.
        var st1098=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs"));
        Check("LG-20: der Endpunkt kennt `only`", st1098.Contains("[FromQuery] string? only = null", StringComparison.Ordinal), "der Parameter fehlt");
        Check("LG-20: er fragt genau eine Quelle", st1098.Contains("GetSingleStatusAsync", StringComparison.Ordinal) && st1098.Contains("registry.Status.FirstOrDefault(q => string.Equals(q.Key, quellenSchluessel, StringComparison.OrdinalIgnoreCase))", StringComparison.Ordinal) && st1098.Contains("quellenSchluessel = \"tvsubtitles\"", StringComparison.Ordinal), "die Einzelabfrage fehlt");
        var page1098=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        Check("LG-20: die Seite feuert einen Abruf je Quelle", page1098.Contains("'only=' + encodeURIComponent(key)", StringComparison.Ordinal) && page1098.Contains("['tmdb', 'subsource', 'subdl', 'subf2m', 'tvst', 'mst', 'os', 'addic7ed', 'wyzie'].forEach", StringComparison.Ordinal), "die Seite fragt noch alles auf einmal oder laesst eine Quelle am Strom haengen");
        // LG-20: die Ampeln kommen als ein Strom, die Einzelabrufe bleiben Rueckfall.
        Check("LG-20: der Endpunkt schreibt NDJSON", st1098.Contains("Status/Stream", StringComparison.Ordinal) && st1098.Contains("application/x-ndjson", StringComparison.Ordinal), "der Strom fehlt");
        Check("LG-20: jede Zeile wird sofort geschrieben", st1098.Contains("await Response.Body.FlushAsync(ct)", StringComparison.Ordinal) && st1098.Contains("await Task.WhenAny(laeufe)", StringComparison.Ordinal), "der Flush je Zeile fehlt");
        Check("LG-20: die Seite liest den Strom und faellt zurueck", page1098.Contains("Status/Stream", StringComparison.Ordinal) && page1098.Contains("r.body.getReader()", StringComparison.Ordinal) && page1098.Contains("einzeln();", StringComparison.Ordinal), "die Seite liest den Strom nicht");
        // LG-05: Einzeldateien und Pakete stehen getrennt, damit "0 saved" nicht wie Leerlauf aussieht.
        var dl1100=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        var plg1100=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Plugin.cs"));
        Check("LG-05: die Download-Zeile nennt Einzeldateien", dl1100.Contains("savedLabel + \" single file(s) ({SavedSubs} subtitle(s) in them)", StringComparison.Ordinal), "die Download-Zeile sagt weiter nur saved");
        Check("LG-05: die Statistik trennt singles und packs", plg1100.Contains("singles: {Subs} subtitle(s) in {Files} file(s); packs: {PackSubs}", StringComparison.Ordinal), "die Statistik fasst beides in eine Klammer");
        // UP-48 (Betreiberanweisung 20.12.2026: „Ich seh den sinn nicht"): der Cache-Index ist
        // zurueckgenommen. Die Platte ist die Wahrheit, der Bestand kommt aus dem Verzeichnis.
        var dg1131=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeDiagnosticsController.cs"));
        var rst1131=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeReset.cs"));
        var refr1131=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeDatabaseRefreshTask.cs"));
        Check("UP-48: die Indexdatei ist weg",
            !File.Exists(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/CacheIndex.cs")),
            "die Datei liegt noch im Baum");
        Check("UP-48: kein Code fasst noch einen Index an",
            !adc.Contains("Registry.CacheIndex", StringComparison.Ordinal)
            && !rst1131.Contains("Registry.CacheIndex", StringComparison.Ordinal)
            && !refr1131.Contains("Registry.CacheIndex", StringComparison.Ordinal),
            "es steht noch ein Index-Zugriff im Baum");
        Check("UP-48: der Bestand kommt aus dem Verzeichnis",
            adc.Contains("new System.IO.DirectoryInfo(directory).EnumerateFiles(\"*.zip\")", StringComparison.Ordinal),
            "der Verzeichnisleser fehlt");
        Check("UP-48: der Bestand liegt im Speicher und wird verworfen",
            adc.Contains("Inventory.TryGetValue(directory, out var bekannt)", StringComparison.Ordinal)
            && CountOccurrences(adc, "ForgetInventory(_directory);") >= 2,
            "der Speicher-Bestand fehlt oder wird nicht verworfen");
        Check("UP-48: das Feld der Diagnose bleibt",
            dg1131.Contains("CacheIndex = CacheIndexText(plugin.DataFolderPath),", StringComparison.Ordinal),
            "das Feld fehlt");
        Check("UP-48: die Diagnose zaehlt selbst",
            dg1131.Contains("Directory.EnumerateFiles(dir, \"*.zip\")", StringComparison.Ordinal),
            "die Diagnose liest kein Verzeichnis");
        Check("UP-48: die Diagnose trennt Archive und Tracks",
            dg1131.Contains("StartsWith(\"track-\", StringComparison.Ordinal)", StringComparison.Ordinal),
            "die Trennung fehlt");
        Check("UP-48: ein Treffer liest die Datei",
            adc.Contains("bytes = File.ReadAllBytes(path);", StringComparison.Ordinal),
            "der Leseweg fehlt");
        Check("UP-48: Ablegen bleibt atomar",
            adc.Contains("string temp = path + \".tmp\";", StringComparison.Ordinal)
            && adc.Contains("File.Move(temp, path, overwrite: true);", StringComparison.Ordinal),
            "der atomare Weg fehlt");
        Check("UP-48: ein Fehlgriff raeumt keine Zeile mehr ab",
            !adc.Contains("ForgetPath(", StringComparison.Ordinal)
            && !adc.Contains("IndexSafe(", StringComparison.Ordinal),
            "es steht noch ein Index-Aufraeumen im Baum");
        Check("UP-48: der Reset loescht weiter den Zustand",
            rst1131.Contains("DbFiles.PathIn(dataDir)", StringComparison.Ordinal),
            "der Db-Reset fehlt");
        Check("UP-48: die Sprache wird nicht mehr gefuehrt, aber weiter durchgereicht",
            adc.Contains("string? language = null", StringComparison.Ordinal)
            && !adc.Contains("lang TEXT", StringComparison.Ordinal),
            "das Durchreichen oder das Entfernen fehlt");
        // SR-31 (Betreiber-Hinweis 20.12.2026: "sind ja mehr quellen die einen api key haben moechten"):
        // wyzie sagt NEIN, bevor es anklopft — wie opensubtitles und subsource.
        var wz1133=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieEngine.cs"));
        Check("SR-31: wyzie haelt den Schluessel selbst",
            wz1133.Contains("private readonly string _key;", StringComparison.Ordinal)
            && wz1133.Contains("_key = _settings.Secret(FieldApiKey);", StringComparison.Ordinal),
            "der Schluessel wird nicht gehalten");
        Check("SR-31: die Suche prueft den Schluessel vor dem Aufruf",
            wz1133.Contains("if (_key.Length == 0)", StringComparison.Ordinal)
            && CountOccurrences(wz1133, "sub.wyzie.io needs an API key") >= 2,
            "die Vorpruefung fehlt");
        Check("SR-31: die Vorpruefung steht vor dem Netzzugriff",
            CountOccurrences(
                Substring(wz1133, "public async Task<SourceSearchAnswer> SearchAsync", "_client.ResetStatus();"),
                "if (_key.Length == 0)") == 1,
            "die Pruefung steht hinter dem ersten Netzzugriff");

        // LG-19 (Betreiber 22.12.2026: "Bei libary dirs steht in letzter Zeit ein Fragezeichen"):
        // der Strom schreibt camelCase, die Seite las nur PascalCase — der Name fiel auf "?" zurueck.
        var seite1138=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        Check("LG-19: die Bibliothekszeile liest den Namen in beiden Schreibweisen",
            seite1138.Contains("(d.LibraryName || d.libraryName || d.Path || d.path || '?')", StringComparison.Ordinal),
            "der Name faellt weiter auf das Fragezeichen zurueck");
        Check("LG-19: der Strom liefert den Namen klein geschrieben",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs"))
                .Contains("JsonSerializerDefaults.Web", StringComparison.Ordinal),
            "der Strom schreibt nicht camelCase — dann waere die Zeile oben grundlos");

        // SR-36 (Betreiber 23.12.2026): das 5xer wird nicht mehr geschrieben, wenn es dem
        // 0xer byte-gleich waere.
        var pipe1153 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        int skip1153 = pipe1153.IndexOf("original NOT kept for {File} [{Lang}] — the corrected file {Corrected}", StringComparison.Ordinal);
        int write1153 = pipe1153.IndexOf("await AtomicWriteAsync(\n                                    originalPath", StringComparison.Ordinal);
        Check("SR-36: der Verzicht auf das 5xer ist der Zweig VOR dem Schreiben",
            skip1153 > 0 && write1153 > skip1153,
            "der Zweig steht hinter dem Schreiben oder fehlt");
        Check("SR-36: verglichen wird der Inhalts-Hash des Originals mit dem der Korrektur",
            pipe1153.Contains("goodAsDownloaded ? contentHash : ContentHashRegistry.ComputeHash(unsyncPayload!),\n                                         contentHash", StringComparison.Ordinal));
        Check("SR-36: die HI-Variante folgt derselben Regel",
            pipe1153.Contains("hiGoodAsDownloaded ? hiHash : ContentHashRegistry.ComputeHash(hiUnsync!),", StringComparison.Ordinal)
            && pipe1153.Contains("HI original NOT kept for {File}", StringComparison.Ordinal));

        // SR-36 (Betreiber 23.12.2026): ein Fund, dessen Inhalt byte-gleich schon im
        // Korrekturblock liegt, wird nicht ein zweites Mal geschrieben.
        var pipe1152 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        int pruefung1152 = pipe1152.IndexOf("IdenticalCorrectedSidecarAsync(contentHash, mediaPath, lang, effectiveHi, ct)", StringComparison.Ordinal);
        int schreiben1152 = pipe1152.IndexOf("await AtomicWriteAsync(targetPath, writeBytes, ct)", StringComparison.Ordinal);
        Check("SR-36: die Pruefung steht VOR dem Schreiben",
            pruefung1152 > 0 && schreiben1152 > pruefung1152,
            "das zweite Schreiben passiert, bevor die Pruefung greift");
        Check("SR-36: verglichen wird der Inhalts-Hash, nicht der Dateiname",
            pipe1152.Contains("ContentHashRegistry.ComputeHash(vorhanden)", StringComparison.Ordinal)
            && pipe1152.Contains("string.Equals(ContentHashRegistry.ComputeHash(vorhanden), contentHash, StringComparison.Ordinal)", StringComparison.Ordinal));
        Check("SR-36: die reservierten Originale (51+) zaehlen nicht als Kopie",
            pipe1152.Contains("SidecarNaming.IsOriginalSidecar(eintrag.Path, mediaPath)", StringComparison.Ordinal));

        // SR-37 (Betreiber 23.12.2026: "Ok"): die Buchstabenliste geht der Suche VORAN — ein
        // Treffer dort ist die ganze Antwort, ein Nichttreffer beweist nichts und faellt in die Suche.
        var msub1150 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/MovieSubtitlesClient.cs"));
        int vorSuche = msub1150.IndexOf("TryFindInLetterListAsync(title, year, cancellationToken)", StringComparison.Ordinal);
        int suche = msub1150.IndexOf("foreach (var term in SearchTerms(title))", StringComparison.Ordinal);
        Check("SR-37: die Buchstabenliste wird vor der Suche gefragt",
            vorSuche > 0 && suche > vorSuche
            && msub1150.Contains("private async Task<int?> TryFindInLetterListAsync(", StringComparison.Ordinal)
            // der Artikel steht hinter dem Komma: "The Matrix" steht unter M, nicht unter T
            && msub1150.Contains("var ohneArtikel = LeadingArticle.Match(name) is { Success: true } artikel", StringComparison.Ordinal)
            && msub1150.Contains(": name;", StringComparison.Ordinal)
            && msub1150.Contains("? ohneArtikel[0]", StringComparison.Ordinal),
            "die Suche laeuft, obwohl die Liste die Antwort schon hat");
        // Ein Nichttreffer darf NIE "gibt es nicht" heissen: die Liste ist ein Stoeberverzeichnis.
        Check("SR-37: ein Nichttreffer in der Liste beweist nichts",
            msub1150.Contains("the list is a browse index, films\n        // without subtitles are not in it", StringComparison.Ordinal)
            || msub1150.Contains("A MISS proves nothing", StringComparison.Ordinal),
            "ein Nichttreffer wird als Abwesenheit gelesen");

        // SR-37 (Betreiber 23.12.2026: "Auch die movieliste mst 1h ins regal"): alle drei
        // Filmlisten (Buchstabenliste, Suche, Upload-Filter) gehen durch EINEN Weg ins Regal.
        var msubClient1149 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/MovieSubtitlesClient.cs"));
        Check("SR-37: die Filmlisten von mst liegen eine Stunde im Regal",
            msubClient1149.Contains("public const string MovieListScope = \"page:msub:list\"", StringComparison.Ordinal)
            && msubClient1149.Contains("public static readonly TimeSpan MovieListLifetime = TimeSpan.FromHours(1)", StringComparison.Ordinal)
            // die Buchstabenliste ist als HTML groesser als das Regal (512 KB) — abgelegt wird die geparste Liste
            && msubClient1149.Contains("JsonSerializer.Serialize(liste)", StringComparison.Ordinal)
            && msubClient1149.Contains("JsonSerializer.Deserialize<List<MovieSubtitlesMovie>>(gemerkt)", StringComparison.Ordinal)
            // alle drei Listenwege laufen ueber den Helfer
            && System.Text.RegularExpressions.Regex.Matches(msubClient1149, "return await ListAsync\\(").Count == 3,
            "eine der drei Filmlisten geht am Regal vorbei");

        // SR-46 (Betreiber 23.12.2026: "Mst Upload-Pruefung einfuehren"): der Upload liest die
        // Antwort des Downloads aus dem Regal, statt die 5,3-s-Suche erneut zu stellen.
        var msubLookup1147 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/MsubMovieLookup.cs"));
        Check("SR-46: die Upload-Pruefung liest die gemerkte Filmnummer zuerst",
            msubLookup1147.Contains("SiteNumberCache.TryGet(\"msub\", name, year.Value, out int gemerkt)", StringComparison.Ordinal)
            && msubLookup1147.Contains("SourceTitleState.Ready, Id(gemerkt)", StringComparison.Ordinal)
            // nur ein Treffer wird genommen: ein Fehlschlag muss durch die Doppelpruefung, sonst entstuende ein Duplikat
            && !msubLookup1147.Contains("IsKnownMissing", StringComparison.Ordinal),
            "der Upload fragt die Seite erneut, obwohl die Nummer im Regal steht");

        // SR-37 (Betreiber 23.12.2026: "Serienliste 1 h ins regal"): die 210 KB / 11,3 s teure
        // Serienliste liegt eine Stunde im Regal und wird von beiden Richtungen gelesen.
        var HtmlShelfQuelle = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/HtmlShelf.cs"));
        var tvstClient1148 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/TvSubtitlesClient.cs"));
        Check("SR-37: die Serienliste liegt eine Stunde im Regal",
            // SR-34: das private Regal ist abgeloest — die Liste liegt jetzt im gemeinsamen Seitenregal,
            // weil GetStringAsync jedes HTML durch HtmlShelf schickt.
            tvstClient1148.Contains("HtmlShelf.GetAsync(", StringComparison.Ordinal)
            && tvstClient1148.Contains("\"tvsubtitles\"", StringComparison.Ordinal)
            && tvstClient1148.Contains("GetStringAsync(BaseUrl + \"/add.html\"", StringComparison.Ordinal),
            "die Serienliste wird bei jedem Abruf neu geholt");

        // SR-38 (Betreiber 23.12.2026: "Ja"): ein frisches "gefragt und nichts gefunden" wird von
        // "noch nie gefragt" unterschieden — sonst fragt jede weitere Folge dieselbe Serie erneut.
        var nummerRegal1146 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/SiteNumberCache.cs"));
        Check("SR-38: das Regal kennt den Unterschied zwischen Fehlschlag und offener Frage",
            nummerRegal1146.Contains("public static bool IsKnownMissing(", StringComparison.Ordinal)
            && nummerRegal1146.Contains("TryGetFact(Kind, subject, out string? wert) && string.IsNullOrWhiteSpace(wert)", StringComparison.Ordinal),
            "ein Fehlschlag ist von einer offenen Frage nicht zu unterscheiden");
        Check("SR-38: tvst und mst respektieren den frischen Fehlschlag",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Tvst/TvstEngine.cs")).Contains("SiteNumberCache.IsKnownMissing(\"tvst\"", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/MsubMovieResolver.cs")).Contains("SiteNumberCache.IsKnownMissing(\"msub\"", StringComparison.Ordinal),
            "der Fehlschlag wird beim naechsten Aufruf ignoriert");

        // SR-37 (Betreiber 23.12.2026: "Dann addicted verbessern"): die Staffelseite von addic7ed
        // wird je Serie, Staffel und Sprache EINMAL geholt und ins Regal gelegt.
        var addic7ed1145 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Addic7ed/Addic7edClient.cs"));
        Check("SR-37: die Staffelseite liegt im Regal statt je Folge neu",
            // SR-34: die Staffelseite geht durch dasselbe Tor wie jede andere Seite.
            addic7ed1145.Contains("HtmlShelf.GetAsync(", StringComparison.Ordinal)
            && addic7ed1145.Contains("SeiteMitRegalAsync(adresse, referer, ct)", StringComparison.Ordinal),
            "die Staffelseite wird nicht gehalten");
        Check("SR-37: der Schluessel nennt Serie, Staffel und Sprache",
            // SR-34: der Schluessel ist die URL der Seite — sie traegt Serie und Staffel, und die
            // Sprache steht gar nicht auf der Seite (eine Staffelseite fuehrt alle Sprachen).
            addic7ed1145.Contains("string adresse = BaseUrl + \"/ajax_loadShow.php?show=\"", StringComparison.Ordinal)
            && HtmlShelfQuelle.Contains("public static string KeyOf(string url)", StringComparison.Ordinal)
            && HtmlShelfQuelle.Contains("Lifetime = TimeSpan.FromMinutes(60)", StringComparison.Ordinal),
            "der Schluessel oder die Lebensdauer fehlt");
        Check("SR-37: ein Treffer sagt es im Trace, und keine Anfrage geht hinaus",
            // SR-34: den Treffer meldet jetzt das Tor selbst (read hit/miss/write im Seitenlog).
            HtmlShelfQuelle.Contains("\"read hit\"", StringComparison.Ordinal)
            && HtmlShelfQuelle.Contains("\"read miss\"", StringComparison.Ordinal)
            && HtmlShelfQuelle.Contains("\"write\"", StringComparison.Ordinal),
            "der Treffer ist weder sichtbar noch als Treffer gekennzeichnet");

        // SR-39 (Betreiber 23.12.2026: "Bau ein bitte" / "Auch mit pack Schalter fuer whyzie"):
        // die Staffelfrage von wyzie und das Pro-Kennzeichen.
        var wyzieEngine1143 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieEngine.cs"));
        Check("SR-39: wyzie haengt am gemeinsamen Packs-Schalter",
            wyzieEngine1143.Contains("FieldPacksEnabled = SourceSwitches.PacksField", StringComparison.Ordinal)
            && wyzieEngine1143.Contains("SearchTakesSeasonAlone = SourceSwitches.Flag(SourceKey, FieldPacksEnabled)", StringComparison.Ordinal),
            "der Staffelschalter ist kein Packs-Schalter");
        Check("SR-39: die Staffelfrage fragt /search/season je Sprache",
            wyzieEngine1143.Contains("StaffelAsync(", StringComparison.Ordinal)
            && wyzieEngine1143.Contains("_client\n                .SearchSeasonAsync(", StringComparison.Ordinal),
            "die Engine fragt /search/season nicht");
        var wyzieClient1143 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieClient.cs"));
        Check("SR-39: der Client liest results und pending der Staffelantwort",
            wyzieClient1143.Contains("/search/season?id=", StringComparison.Ordinal)
            && wyzieClient1143.Contains("\"results\"", StringComparison.Ordinal)
            && wyzieClient1143.Contains("\"pending\"", StringComparison.Ordinal),
            "die Staffelantwort wird nicht gelesen");
        Check("SR-32: ein Kennzeichen fuer Pro-Wege steht nicht mehr an der Karte",
            !ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html")).Contains("subdlSourcePro", StringComparison.Ordinal)
            && !ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/SourceContract.cs")).Contains("ProFeatures", StringComparison.Ordinal)
            && wyzieEngine1143.Contains("CanUpload = false", StringComparison.Ordinal),
            "das Kennzeichen steht noch an der Karte");

        // SR-37 (Betreiber 23.12.2026: "Laesst sich das cachen?"): die Nummer einer Serie wird je
        // SERIE gemerkt, nicht je Datei — sonst zahlt jede Folge die Suche erneut.
        var siteNumberCache = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/SiteNumberCache.cs"));
        Check("SR-37: der Speicher haengt am Namen samt Jahr, nicht am Datei-Hash",
            siteNumberCache.Contains("source + \"|\" + gefaltet + \"|\"", StringComparison.Ordinal),
            "der Schluessel nennt Name und Jahr nicht");
        Check("SR-37: Treffer leben lang, Fehlschlaege kurz",
            siteNumberCache.Contains("ApiSearchCache.PutFact", StringComparison.Ordinal)
            && siteNumberCache.Contains("string.Empty", StringComparison.Ordinal),
            "ein \"nicht gefunden\" wird nicht kurz gehalten");
        var tvstEngine1142 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Tvst/TvstEngine.cs"));
        Check("SR-37: tvst liest und schreibt die Seriennummer",
            tvstEngine1142.Contains("SiteNumberCache.TryGet(\"tvst\"", StringComparison.Ordinal)
            && tvstEngine1142.Contains("SiteNumberCache.Put(\"tvst\"", StringComparison.Ordinal),
            "tvst fragt die Seite weiter bei jeder Folge");
        var addic7edClient1142 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Addic7ed/Addic7edClient.cs"));
        Check("SR-37: addic7ed merkt die Nummer der Seite",
            addic7edClient1142.Contains("SiteNumberCache.PutValue(\"addic7ed\"", StringComparison.Ordinal)
            && addic7edClient1142.Contains("SiteNumberCache.TryGetValue(\"addic7ed\"", StringComparison.Ordinal)
            // Der Wert muss die Art tragen ("show|122"), sonst passt er nicht zur Leseform — genau daran
            // ging die Ersparnis am 23.12. verloren: geschrieben wurde "122", gelesen wurde "show|122".
            && addic7edClient1142.Contains("\"show|\" + showId", StringComparison.Ordinal),
            "addic7ed loest die Serie bei jeder Folge neu auf");

        // tvst und mst tragen dieselbe Frage (SR-37) — dort schreiben und lesen BEIDE Seiten die reine
        // Zahl, deshalb fehlt ihnen der Formfehler von addic7ed. Der Test haelt das fest, damit die drei
        // Stellen nicht auseinanderlaufen.
        var tvst1142 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Tvst/TvstEngine.cs"));
        var msub1142 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/MsubMovieResolver.cs"));
        Check("SR-37: tvst und mst schreiben die Zahl, die sie auch lesen",
            tvst1142.Contains("SiteNumberCache.Put(\"tvst\", name, jahr, nummer)", StringComparison.Ordinal)
            && tvst1142.Contains("SiteNumberCache.TryGet(\"tvst\", name, jahr, out int gemerkt)", StringComparison.Ordinal)
            && msub1142.Contains("SiteNumberCache.Put(\"msub\", title, movie.ReleaseYear, movieId)", StringComparison.Ordinal)
            && msub1142.Contains("SiteNumberCache.TryGet(\"msub\", title, movie.ReleaseYear, out int gemerkt)", StringComparison.Ordinal)
            && !tvst1142.Contains("SiteNumberCache.PutValue", StringComparison.Ordinal)
            && !msub1142.Contains("SiteNumberCache.PutValue", StringComparison.Ordinal),
            "bei tvst oder mst weichen Schreibform und Leseform ab");
        var msubResolver1142 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/MsubMovieResolver.cs"));
        Check("SR-37: mst merkt die Filmnummer je Titel und Jahr",
            msubResolver1142.Contains("SiteNumberCache.TryGet(\"msub\"", StringComparison.Ordinal)
            && msubResolver1142.Contains("SiteNumberCache.Put(\"msub\"", StringComparison.Ordinal),
            "mst sucht denselben Film erneut");

        // SR-39 (Betreiber 23.12.2026: "Laesst sich hi und non hi nicht auch in einer suche
        // zusammenfassen?"): die offene Antwort traegt beide HI-Seiten, also EINE Anfrage.
        var wyzieEngine1141 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieEngine.cs"));
        Check("SR-39: wyzie traegt beide HI-Seiten in einer Antwort",
            wyzieEngine1141.Contains("SearchSweepsBothHiSides = true", StringComparison.Ordinal),
            "ohne den Schalter fragt der Cache HI und Nicht-HI getrennt");
        Check("SR-39: der Motor siebt die gewuenschte Seite weiter lokal heraus",
            wyzieEngine1141.Contains("treffer.HearingImpaired != variante", StringComparison.Ordinal),
            "die Seite wird nicht mehr je Treffer geprueft");
        var cache1141 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/CachedSearchEngine.cs"));
        Check("SR-39: der Cache fragt dann ohne HI-Merkmal",
            cache1141.Contains("HearingImpaired = _sweepsHi ? null : request.HearingImpaired", StringComparison.Ordinal),
            "der Cache gibt das Merkmal trotzdem weiter");

        // SR-39 (Betreiber 23.12.2026: "Season plus sprachen alle hits und die Kandidatenliste in den
        // api cache?"): wyzie rechnet je Unterquelle ab, deshalb EIN Aufruf ohne Sprachfilter statt
        // einem Aufruf je Sprache.
        var wyzieEngine1139 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieEngine.cs"));
        var wyzieClient1139 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieClient.cs"));
        Check("SR-39: der Motor fragt EINE Liste statt einer Sprache je Aufruf",
            wyzieEngine1139.Contains("string sprachListe = string.Join(", StringComparison.Ordinal)
            && wyzieEngine1139.Contains("kennung,\n                sprachListe,", StringComparison.Ordinal),
            "der Motor uebergibt keine Sprachliste — dann siebt der Dienst nicht vor");
        Check("SR-39: die Staffelfrage traegt dieselbe Liste",
            wyzieEngine1139.Contains("SearchSeasonAsync(kennung, request.Season ?? 0, sprachListe,", StringComparison.Ordinal),
            "die Staffelfrage geht ohne Sprache raus");
        Check("SR-39: der Client haengt die Liste an, wenn eine gefragt ist",
            wyzieClient1139.Contains("if (!string.IsNullOrWhiteSpace(language))", StringComparison.Ordinal)
            && wyzieClient1139.Contains("adresse += \"&language=\" + Uri.EscapeDataString(language);", StringComparison.Ordinal),
            "der Client reicht die Sprachliste nicht an den Dienst");
        Check("SR-39: die Treffer werden lokal nach Haussprache gesiebt",
            wyzieEngine1139.Contains("WyzieLanguages.FromSite(treffer.Language)", StringComparison.Ordinal),
            "ohne lokale Sprachpruefung kaemen fremde Sprachen als Kandidaten");

        // SR-40 (Betreiber 23.12.2026): die Reset-Zeile am Kontingentbalken traegt dasselbe Datum wie
        // der Rest der Seite (en-US, 12/24/2026), nicht die deutsche Punktform.
        var seite1140 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        // SR-40 hat die Zeile auf `subdlFmtDateTime` umgestellt: das Datum entsteht jetzt an EINER
        // Stelle. Geprueft wird deshalb, dass der Formatierer der Seite selbst numerisch en-US baut
        // und die Reset-Zeile nichts Eigenes mehr danebenstellt.
        Check("SR-40: die Reset-Zeile nutzt das Seitenformat",
            seite1140.Contains("var date = d.toLocaleDateString('en-US', { year: 'numeric', month: 'numeric', day: 'numeric' });", StringComparison.Ordinal)
            && seite1140.Contains("return subdlFmtDateTime(d);", StringComparison.Ordinal),
            "die Reset-Zeile baut ihr Datum weiter selbst");
        Check("SR-40: die alte Punktform ist weg",
            !seite1140.Contains("('0' + (d.getMonth() + 1)).slice(-2) + '.';", StringComparison.Ordinal),
            "die deutsche Punktform steht noch im Code");

        // SR-38 (Betreiber 22.12.2026: "Klingt nicht nach einmal"): der Tageszaehler von /usage
        // springt erst beim naechsten bezahlten Aufruf um — also genau eine Probe je Fenster.
        var wyzieZustand=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieQuotaState.cs"));
        Check("SR-38: der Entscheid ist rein und kennt drei Faelle",
            wyzieZustand.Contains("public static Entscheid Entscheide(int balance, DateTimeOffset jetzt, bool held, long? probeFenster, bool probePending, DateOnly? letzterTag)", StringComparison.Ordinal)
            && wyzieZustand.Contains("return Entscheid.Probe;", StringComparison.Ordinal),
            "der reine Entscheid fehlt");
        Check("SR-38: gehalten sperrt, offener Topf fragt normal",
            wyzieZustand.Contains("if (held)", StringComparison.Ordinal)
            && wyzieZustand.Contains("if (balance > 0)", StringComparison.Ordinal)
            && wyzieZustand.Contains("if (probeFenster == Fenster(jetzt) && !probePending)", StringComparison.Ordinal),
            "die Regeln stehen nicht im Entscheid");
        // SR-38 (Betreiber 24.12.2026: "man muesste wyzie irgendwie anstossen damit es zum reset auch
        // wirklich das frei api quota anzeigt"): das Fenster ist der TAG, nicht reset_at — der Anbieter
        // schiebt reset_at schon auf die naechste Mitternacht, waehrend days[] noch den erschoepften Tag
        // traegt. Ein Entscheid, der auf reset_at wartet, feuert nie.
        Check("SR-38: das Fenster ist der Tag, nicht reset_at",
            wyzieZustand.Contains("public static long Fenster(DateTimeOffset jetzt)", StringComparison.Ordinal)
            && wyzieZustand.Contains("DateOnly heute = DateOnly.FromDateTime(jetzt.UtcDateTime);", StringComparison.Ordinal)
            && wyzieZustand.Contains("if (letzterTag is { } tag && tag >= heute)", StringComparison.Ordinal),
            "der Entscheid haengt weiter an reset_at — die Probe feuert dann nie");
        Check("SR-38: reset_at steuert den Entscheid nicht mehr",
            !wyzieZustand.Contains("if (resetAtUtc is not { } frist || frist > jetzt)", StringComparison.Ordinal),
            "die alte reset_at-Bedingung steht noch im Entscheid");
        var wyzieClient1146=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieClient.cs"));
        var wyzieStatusQuelle=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieStatus.cs"));
        Check("SR-38: der Client liest den neuesten Tag aus days[]",
            wyzieClient1146.Contains("DateOnly? letzterTag = null;", StringComparison.Ordinal)
            && wyzieClient1146.Contains("LetzterTagUtc = letzterTag,", StringComparison.Ordinal),
            "days[] wird nicht gelesen — ohne ihn ist nicht zu sehen, dass der Zaehler alt ist");
        Check("SR-38: der Vermerk traegt den Tag, nicht reset_at",
            wyzieStatusQuelle.Contains("Reset = WyzieQuotaState.Fenster(jetzt),", StringComparison.Ordinal),
            "der Vermerk speichert weiter reset_at und erlaubt am selben Tag eine zweite Probe");
        // SR-34 (Betreiber 24.12.2026: "Umgehungen schliessen und mst f2m nachziehen"): ein Regal
        // greift nur, wenn JEDER Leser denselben Weg nimmt; gemessen am 24.12.2026: 87 tvst-Staffelabrufe
        // bei 52 Seiten und keine einzige Zeile von page:tvst:season:1.
        var tvstQuelle1157=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/TvSubtitlesClient.cs"));
        // SR-34 (Betreiber 25.12.2026: "Vorteil wäre dass alles erstmal den cache anfragen müsste"):
        // EIN Tor fuer jede HTML-Seite; kein Abrufweg darf daran vorbei.
        // SR-37 (Betreiber 25.12.2026: "Ok. Aber als debug. Und die api caches auch einbeziehen"):
        // der Ist-Stand je Bereich steht ab jetzt in jeder Debug-Zeile eines Laufs.
        var cacheQuelle1163 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ApiSearchCache.cs"));
        Check("SR-37: jeder Lauf nennt den Ist-Stand je Bereich",
            cacheQuelle1163.Contains("private static void LogHeldByScope(", StringComparison.Ordinal)
            && cacheQuelle1163.Contains("held by scope: {Scopes}; sum {Rows} row(s) {Kb} KB, file {FileMb} MB, ceiling {CeilingMb} MB (SR-37)", StringComparison.Ordinal),
            "der Ist-Stand je Bereich fehlt");
        // SR-37: a real LogDebug never reaches a Jellyfin log at its default level (measured 25.12.:
        // 0 [DBG] lines in 109.640). The plugin therefore writes every line at Information and carries
        // the level as a text marker — the standing line has to ride that same path to be readable.
        Check("SR-37: die Zeile faehrt den Debug-Weg des Plugins",
            cacheQuelle1163.Contains("LogUtil.Detail(", StringComparison.Ordinal)
            && cacheQuelle1163.Contains("\"held by scope: {Scopes}; sum {Rows} row(s)", StringComparison.Ordinal)
            && !cacheQuelle1163.Contains("logger.LogDebug(\n            LogPrefix + \"held by scope:", StringComparison.Ordinal)
            && cacheQuelle1163.Contains("LogHeldByScope(logger);", StringComparison.Ordinal),
            "der Ist-Stand geht an Jellyfins Debug-Filter vorbei und erscheint nie");
        Check("SR-37: sie steht auch ohne gezaehlte Anfragen",
            cacheQuelle1163.IndexOf("LogHeldByScope(logger);", StringComparison.Ordinal)
            < cacheQuelle1163.IndexOf("if (RunCounts.Count == 0)", StringComparison.Ordinal),
            "eine Stunde ohne Anfragen haette keine Zeile");
        Check("SR-34: ein Tor, eine Frist",
            HtmlShelfQuelle.Contains("public const string Scope = \"page:html\";", StringComparison.Ordinal)
            && HtmlShelfQuelle.Contains("Lifetime = TimeSpan.FromMinutes(60)", StringComparison.Ordinal),
            "das gemeinsame Seitenregal fehlt oder hat keine einheitliche Frist");
        Check("SR-34: der Schluessel ist die Adresse ohne Versionsstempel",
            HtmlShelfQuelle.Contains("teil.StartsWith(\"client=\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
            && HtmlShelfQuelle.Contains("return rest.Count == 0 ? pfad : pfad + \"?\" + string.Join(\"&\", rest);", StringComparison.Ordinal),
            "der Schluessel traegt den Versionsstempel und wirft bei jedem Release alles weg");
        Check("SR-34: alle fuenf HTML-Quellen fragen zuerst das Regal",
            new[] { "Api/TvSubtitlesClient.cs", "Api/MovieSubtitlesClient.cs", "Sources/Addic7ed/Addic7edClient.cs", "Sources/Subf2m/Subf2mClient.cs", "Sources/Yts/YtsClient.cs" }
                .All(f => ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", f)).Contains("HtmlShelf.GetAsync(", StringComparison.Ordinal)),
            "mindestens eine HTML-Quelle geht weiter direkt ans Netz");
        // SR-34: a shelf call without the logger is a silent call — measured 25.12.: yts, addic7ed
        // and moviesubtitles read and wrote pages, yet not one line of theirs appeared in the log.
        Check("SR-34: jede Seite meldet sich im Log",
            new[] { "Api/TvSubtitlesClient.cs", "Api/MovieSubtitlesClient.cs", "Sources/Addic7ed/Addic7edClient.cs", "Sources/Subf2m/Subf2mClient.cs", "Sources/Yts/YtsClient.cs" }
                .All(f => ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", f)) is var q
                    && q.Contains("HtmlShelf.GetAsync(", StringComparison.Ordinal)
                    && q.Contains("_logger).ConfigureAwait(false);", StringComparison.Ordinal)
                       || q.Contains("Logger).ConfigureAwait(false);", StringComparison.Ordinal)),
            "eine HTML-Quelle liest das Regal ohne Logger — ihr Seitenverkehr bleibt unsichtbar");
        Check("SR-34: keine Seite wird zweimal gehalten",
            HtmlShelfQuelle.Contains("public static void Put(string url, string? body, TimeSpan? lifetime = null)", StringComparison.Ordinal)
            && !ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/MovieSubtitlesClient.cs")).Contains("MoviePageScope, schluessel", StringComparison.Ordinal),
            "neben dem Tor steht noch ein privates Seitenregal");
        Check("SR-34: der Sprachbericht liest die Staffelseite aus dem Regal",
            tvstQuelle1157.Contains("await SeasonHtmlAsync(showId, season, cancellationToken).ConfigureAwait(false);", StringComparison.Ordinal)
            && tvstQuelle1157.Split("/tvshow-{1}-{2}.html").Length == 2,
            "der Sprachbericht holt die Staffelseite weiter selbst — das Regal bleibt leer");
        var msubQuelle1157=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/MovieSubtitlesClient.cs"));
        Check("SR-34: mst legt die Filmseite ins Regal",
            msubQuelle1157.Contains("HtmlShelf.GetAsync(", StringComparison.Ordinal)
            && msubQuelle1157.Contains("\"mst\"", StringComparison.Ordinal),
            "die Filmseite von mst liegt weiter ohne Regal");
        var f2mQuelle1157=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Subf2m/Subf2mClient.cs"));
        Check("SR-34: f2m legt die Sprachseite ins Regal",
            f2mQuelle1157.Contains("HtmlShelf.GetAsync(", StringComparison.Ordinal)
            && f2mQuelle1157.Contains("\"subf2m\"", StringComparison.Ordinal),
            "die Sprachseite von f2m liegt weiter ohne Regal");
        // SR-39 (Betreiber 25.12.2026: "Die hi non hi Diskussion bei subdl hatten wir schon fuer
        // serien. Bitte fuer movies genauso handeln"): eine Quelle, die NIE ueber einen Namen sucht,
        // sieht den Dateinamen nicht — er gehoert dann auch nicht in den Schluessel.
        var cacheQuelle1158=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/CachedSearchEngine.cs"));
        Check("SR-39: der Name faellt aus dem Schluessel, wenn die Quelle ihn nie anfragt",
            cacheQuelle1158.Contains("bool nameDraussen = kennungDa && (seasonQuestion || !searchesByName);", StringComparison.Ordinal),
            "der Dateiname bleibt im Schluessel einer id-Quelle");
        Check("SR-39: die Huelle liest den Namensschalter der Quelle",
            cacheQuelle1158.Contains("_searchesByName = inner.Capabilities.SearchesByName;", StringComparison.Ordinal)
            && cacheQuelle1158.Contains("packless: _packless, searchesByName: _searchesByName);", StringComparison.Ordinal),
            "der Schalter der Quelle erreicht den Schluessel nicht");
        var subdlQuelle1158=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlEngine.cs"));
        Check("SR-39: subdl sucht nach Kennung, nicht nach Namen",
            subdlQuelle1158.Contains("SearchesByName = false,", StringComparison.Ordinal),
            "subdl nimmt den Namen fuer die Suche — dann muss er im Schluessel bleiben");
        // RS-11 Nachtrag 5 (Betreiber am 28.12.2026): die Recovery-Fire-Schalter () entfallen;
        // ein Deckel von 0 bedeutet "kein Feuer dieses Topfes".
        var konfig1213n5 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/PluginConfiguration.cs"));
        Check("RS-11-N5: die alten Schalter sind als Obsolete-Altfelder erhalten",
            konfig1213n5.Contains("[Obsolete(\"Replaced by DownloadMaxDailyFires/DownloadMaxHourlyFires == 0 (RS-11).\")]", StringComparison.Ordinal)
            && konfig1213n5.Contains("[Obsolete(\"Replaced by UploadMaxDailyFires/UploadMaxHourlyFires == 0 (RS-11).\")]", StringComparison.Ordinal),
            "die Obsolete-Markierungen fehlen");
        Check("RS-11-N5: es gibt eine einmalige Migration vom alten Schalter zu 0-Deckeln",
            konfig1213n5.Contains("public void MigrateRecoveryFireSwitches()", StringComparison.Ordinal)
            && konfig1213n5.Contains("DownloadMaxDailyFires = 0;", StringComparison.Ordinal)
            && konfig1213n5.Contains("UploadMaxDailyFires = 0;", StringComparison.Ordinal)
            && konfig1213n5.Contains("Plugin.cs").Equals(false),
            "die Migration fehlt oder setzt nicht beide Richtungen auf 0");
        var plugin1213n5 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Plugin.cs"));
        Check("RS-11-N5: die Migration wird beim Start aufgerufen",
            plugin1213n5.Contains("Configuration.MigrateRecoveryFireSwitches()", StringComparison.Ordinal),
            "der Start ruft die Migration nicht");
        var koord1213n5 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSchedulerCoordinator.cs"));
        Check("RS-11-N5: RecoveryFiresEnabled beantwortet sich aus den Deckeln",
            koord1213n5.Contains("return DayFireCap(upload) > 0 || HourFireCap(upload) > 0;", StringComparison.Ordinal),
            "RecoveryFiresEnabled liest nicht die Deckel");
        Check("RS-11-N5: der Tageszweig stellt bei DayFireCap 0 kein Feuer",
            koord1213n5.Contains("if (DayFireCap(upload) <= 0)", StringComparison.Ordinal)
            && koord1213n5.Contains("Recovery fire ({Direction}, day) not armed: the cap is 0 (RS-11).", StringComparison.Ordinal),
            "der Tageszweig prueft den Deckel nicht");
        Check("RS-11-N5: der Stundenzweig stellt bei HourFireCap 0 kein Feuer",
            koord1213n5.Contains("if (HourFireCap(upload) <= 0)", StringComparison.Ordinal)
            && koord1213n5.Contains("Recovery fire ({Direction}, hour) not armed: the cap is 0 (RS-11).", StringComparison.Ordinal),
            "der Stundenzweig prueft den Deckel nicht");
        Check("RS-11-N5: ein noch gestelltes Feuer wird verworfen, wenn beide Deckel 0 sind",
            koord1213n5.Contains("Recovery fire ({Direction}) dropped: both caps are 0, the pending fire ({Scope}) is not served (RS-11).", StringComparison.Ordinal),
            "ein altes Feuer ueberlebt die Deckel-0-Einstellung");
        var seite1213n5 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        Check("RS-11-N5: die Oberflaeche traegt die Recovery-Fire-Schalter nicht mehr",
            !seite1213n5.Contains("id=\"DownloadRecoveryFireEnabled\"", StringComparison.Ordinal)
            && !seite1213n5.Contains("id=\"UploadRecoveryFireEnabled\"", StringComparison.Ordinal)
            && !seite1213n5.Contains("config.DownloadRecoveryFireEnabled", StringComparison.Ordinal)
            && !seite1213n5.Contains("config.UploadRecoveryFireEnabled", StringComparison.Ordinal),
            "die Seite zeigt oder speichert noch einen der alten Schalter");

        // RS-11 (Betreiber 28.12.2026: "Pls build a maximum number of hourly and daily recovery
        // fires ... Default for each is 6", nachgeschoben: "Counter shall reset on each on arrival,
        // manual or refetch run of the direction. Range 0..30 each"): ein Deckel je Richtung und
        // Topf, Zaehler in der Worker-Zeile, Ruecksetzung durch den regulaeren Lauf.
        var konfig1213 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/PluginConfiguration.cs"));
        Check("RS-11: vier Deckel, je Richtung und Topf, Vorgabe 6",
            konfig1213.Contains("public int DownloadMaxDailyFires { get; set; } = 6;", StringComparison.Ordinal)
            && konfig1213.Contains("public int DownloadMaxHourlyFires { get; set; } = 6;", StringComparison.Ordinal)
            && konfig1213.Contains("public int UploadMaxDailyFires { get; set; } = 6;", StringComparison.Ordinal)
            && konfig1213.Contains("public int UploadMaxHourlyFires { get; set; } = 6;", StringComparison.Ordinal),
            "einer der vier Deckel fehlt oder steht nicht auf 6");
        Check("RS-11: der Deckel begrenzt auf 0..30",
            koord1213n5.Contains("Math.Clamp(upload ? c.UploadMaxDailyFires : c.DownloadMaxDailyFires, 0, MaxFireCap)", StringComparison.Ordinal)
            && koord1213n5.Contains("Math.Clamp(upload ? c.UploadMaxHourlyFires : c.DownloadMaxHourlyFires, 0, MaxFireCap)", StringComparison.Ordinal),
            "die Grenzen 0..30 fehlen");
        Check("RS-11: ein faelliges Feuer am Deckel wird verworfen und benannt",
            koord1213n5.Contains("Recovery fire ({Direction}, day) not fired: the cap is reached ({Used} of {Cap})", StringComparison.Ordinal)
            && koord1213n5.Contains("Recovery fire ({Direction}, hour) not fired: the cap is reached ({Used} of {Cap})", StringComparison.Ordinal)
            && koord1213n5.Contains("!FireWithinCap(tagGefeuert, DayFireCap(upload))", StringComparison.Ordinal)
            && koord1213n5.Contains("!FireWithinCap(stundeGefeuert, HourFireCap(upload))", StringComparison.Ordinal),
            "der Deckel-Zweig oder seine Zeile fehlt");
        Check("RS-11: gezaehlt wird beim Feuern, nicht beim Stellen",
            koord1213n5.Contains("_dayFiresDownload++", StringComparison.Ordinal) && koord1213n5.Contains("_dayFiresUpload++", StringComparison.Ordinal)
            && koord1213n5.Contains("_hourFiresDownload++", StringComparison.Ordinal) && koord1213n5.Contains("_hourFiresUpload++", StringComparison.Ordinal)
            && koord1213n5.Contains("public (int Day, int Hour) FireCounts(bool upload)", StringComparison.Ordinal),
            "die Zaehler stehen nicht an der Fehlerstelle");
        Check("RS-11: der Refetch-Anker im Koordinator setzt die Zaehler nicht mehr zurueck",
            !koord1213n5.Contains("ResetFireCounts(upload:", StringComparison.Ordinal),
            "der Refetch-Anker setzt noch zurueck");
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
        Check("RS-11: der Reset sitzt in RunDirectionAsync und NoteSilentDirectionRun, geschuetzt durch _runResetsCounters, nicht in TriggerCycle",
            runDirBody.Contains("ResetFireCountsForDirection(upload)", StringComparison.Ordinal)
            && silentBody.Contains("ResetFireCountsForDirection(upload)", StringComparison.Ordinal)
            && !triggerCycleBody.Contains("ResetFireCounts", StringComparison.Ordinal),
            "der Reset sitzt nicht am richtigen Ort");
        Check("RS-11/RS-11_T3: Ankunftslauf setzt die Zaehler nicht zurueck",
            !triggerCycleBody.Contains("arrival-followup", StringComparison.Ordinal),
            "TriggerCycle erkennt arrival-followup als regulaeren Lauf");
        Check("RS-11/RS-11_T4: geplanter Feuerlauf setzt die Zaehler nicht zurueck",
            triggerCycleBody.Contains("(onlySources?.Count ?? 0) == 0", StringComparison.Ordinal),
            "TriggerCycle setzt auch bei nicht-leerem SR-24-Scope zurueck");
        Check("RS-11: die Zaehler reisen in recovery-fires.json",
            koord1213n5.Contains("downloadDayCount", StringComparison.Ordinal)
            && koord1213n5.Contains("schluessel.Contains(\"Count\"", StringComparison.Ordinal),
            "die Zaehler werden nicht gespeichert oder nicht gelesen");
        var status1213 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs"));
        Check("RS-11: die Worker-Antwort traegt die Zaehler",
            status1213.Contains("FireCounts = new", StringComparison.Ordinal)
            && status1213.Contains("DownloadDayMax = fireDayDownloadMax", StringComparison.Ordinal),
            "die Worker-Antwort nennt die Zaehler nicht");
        Check("RS-11: die Seite zeigt vier Felder 0..30 und speichert sie",
            seite1213n5.Contains("id=\"DownloadMaxDailyFires\"", StringComparison.Ordinal)
            && seite1213n5.Contains("id=\"DownloadMaxHourlyFires\"", StringComparison.Ordinal)
            && seite1213n5.Contains("id=\"UploadMaxDailyFires\"", StringComparison.Ordinal)
            && seite1213n5.Contains("id=\"UploadMaxHourlyFires\"", StringComparison.Ordinal)
            && seite1213n5.Contains("config.DownloadMaxDailyFires = (function ()", StringComparison.Ordinal)
            && seite1213n5.Contains("id=\"RecoveryFiresLine\"", StringComparison.Ordinal),
            "ein Feld, das Speichern oder die Worker-Zeile fehlt");

        // RS-11 (Betreiber 29.12.2026: "Nur anstehende zaehlen" und "Alles loggen, debug level").
        Check("RS-11/RS-11_T5: der Controller meldet je Richtung und Topf, was ansteht",
            status1213.Contains("FirePending = new", StringComparison.Ordinal)
            && status1213.Contains("TryDirectionFires(upload: false,", StringComparison.Ordinal)
            && status1213.Contains("TryDirectionFires(upload: true,", StringComparison.Ordinal)
            && status1213.Contains("pendingDownloadDay = pendingDownloadDayUtc != default ? 1 : 0", StringComparison.Ordinal)
            && status1213.Contains("pendingDownloadHour = pendingDownloadHourUtc != default ? 1 : 0", StringComparison.Ordinal)
            && status1213.Contains("pendingUploadDay = pendingUploadDayUtc != default ? 1 : 0", StringComparison.Ordinal)
            && status1213.Contains("pendingUploadHour = pendingUploadHourUtc != default ? 1 : 0", StringComparison.Ordinal),
            "FirePending oder die vier Topf-Umformungen fehlen");
        Check("RS-11/RS-11_T5: die Berechnung landet auf Debug im Log",
            status1213.Contains("_logger.LogDebug(", StringComparison.Ordinal)
            && status1213.Contains("(RS-11).", StringComparison.Ordinal),
            "die Debug-Zeile fehlt");
        Check("RS-11/RS-11_T5: die Seite zeigt nur anstehende Feuer",
            seite1213n5.Contains("<h3>Next activities</h3>", StringComparison.Ordinal)
            && seite1213n5.Contains("d.FireNext", StringComparison.Ordinal)
            && !seite1213n5.Contains("Recovery fires pending", StringComparison.Ordinal)
            && !seite1213n5.Contains("'Recovery fires since last run'", StringComparison.Ordinal)
            && !seite1213n5.Contains("' of ' + fc.DownloadDayMax", StringComparison.Ordinal),
            "die Seite zeigt nicht die Next-activities-Ueberschrift oder enthaelt noch alte Zaehler-Prosa");
        Check("RS-11/RS-11_T5: die Seite baut die Termine als echte Tabelle",
            seite1213n5.Contains("<table>", StringComparison.Ordinal)
            && seite1213n5.Contains("<th>Dir</th>", StringComparison.Ordinal)
            && seite1213n5.Contains("<th>Kind</th>", StringComparison.Ordinal)
            && seite1213n5.Contains("<th>Next</th>", StringComparison.Ordinal),
            "die Tabelle mit sichtbarem Kopf fehlt");
        Check("RS-11/RS-11_T5: die alten Zaehler und Deckel bleiben im Endpunkt",
            status1213.Contains("FireCounts = new", StringComparison.Ordinal)
            && status1213.Contains("DownloadDayMax = fireDayDownloadMax", StringComparison.Ordinal),
            "FireCounts ist aus der Antwort verschwunden");
        Check("RS-11-Nachtrag/RS-11_T5 (a): der Dispatcher merkt die Ankunfts-Faelligigkeit und loescht sie wieder",
            disp1213.Contains("_arrivalDueUtc = DateTime.UtcNow + DebounceWindow", StringComparison.Ordinal)
            && disp1213.Contains("_arrivalDueUtc = null", StringComparison.Ordinal),
            "die Ankunfts-Faelligigkeit wird nicht gesetzt oder nicht geloescht");
        Check("RS-11-Nachtrag/RS-11_T5 (b): GetArrivalFire prueft Armierung und Zukunft",
            disp1213.Contains("public (bool Download, bool Upload, DateTime? Due) GetArrivalFire()", StringComparison.Ordinal)
            && disp1213.Contains("if (!_timerArmed || _arrivalDueUtc == null || _arrivalDueUtc.Value <= DateTime.UtcNow)", StringComparison.Ordinal),
            "GetArrivalFire prueft nicht beide Bedingungen");
        Check("RS-11-Nachtrag/RS-11_T5 (c): die Worker-Antwort traegt das Ankunftsfeuer je Richtung",
            status1213.Contains("FireArrival = new", StringComparison.Ordinal)
            && status1213.Contains("GetArrivalFire()", StringComparison.Ordinal),
            "FireArrival oder sein Auslesen fehlt");
        Check("RS-11-Nachtrag/RS-11_T5 (d): die Seite zeigt das Ankunftsfeuer NICHT mehr als Prosa (steht als Tabelle)",
            !seite1213n5.Contains("Arrival fire pending: ", StringComparison.Ordinal),
            "die Ankunfts-Prosa ist noch da");

        // RS-11-Nachtrag 2 (Betreiber 29.12.2026: "Scheduled/refetch fire ... mit Datum ... Listen").
        var koord1216n2 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSchedulerCoordinator.cs"));
        Check("RS-11-Nachtrag 2/RS-11_T5 (a): GetNextRefetchFire existiert und liefert bei OnArrival/Manual null",
            koord1216n2.Contains("public DateTime? GetNextRefetchFire()", StringComparison.Ordinal)
            && koord1216n2.Contains("effective is UpdateInterval.OnArrival || effective == UpdateInterval.Manual", StringComparison.Ordinal)
            && koord1216n2.Contains("return null;", StringComparison.Ordinal),
            "GetNextRefetchFire ist nicht vorhanden oder prueft OnArrival/Manual nicht");
        Check("RS-11-Nachtrag 2/RS-11_T5 (b): der Controller traegt FireNext und nutzt GetNextRefetchFire",
            status1213.Contains("FireNext = ", StringComparison.Ordinal)
            && status1213.Contains("GetNextRefetchFire()", StringComparison.Ordinal),
            "FireNext oder der Aufruf von GetNextRefetchFire fehlen");
        Check("RS-11-Nachtrag 2/RS-11_T5 (c): die Seite liest FireNext und baut daraus eine Tabelle",
            seite1213n5.Contains("d.FireNext", StringComparison.Ordinal)
            && seite1213n5.Contains("<table>", StringComparison.Ordinal)
            && seite1213n5.Contains("<th>Dir</th>", StringComparison.Ordinal)
            && seite1213n5.Contains("<th>Next</th>", StringComparison.Ordinal),
            "die Seite zeigt FireNext nicht als Tabelle");
        Check("RS-11-Nachtrag 2/RS-11_T5 (d): die Tabelle wird nur bei Inhalt aufgebaut und sortiert nach Zeit",
            seite1213n5.Contains("if (hasFireNext)", StringComparison.Ordinal)
            && seite1213n5.Contains("fireNext.slice().sort", StringComparison.Ordinal)
            && seite1213n5.Contains("a.At.localeCompare(b.At)", StringComparison.Ordinal),
            "die Tabelle fehlt der Inhaltsschutz oder die Sortierung");

        // RS-11-Nachtrag 3 (Betreiber 29.12.2026: "die restlichen Jobs ... in die Tabelle einpflegen").
        var koord1216n3 = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSchedulerCoordinator.cs"));
        Check("RS-11-Nachtrag 3/RS-11_T5 (a): GetNextDatabaseRefreshFire existiert und prueft PruneMode plus Deferral",
            koord1216n3.Contains("public DateTime? GetNextDatabaseRefreshFire()", StringComparison.Ordinal)
            && koord1216n3.Contains("Configuration.PruneMode.Weekly", StringComparison.Ordinal)
            && koord1216n3.Contains("Configuration.PruneMode.Monthly", StringComparison.Ordinal)
            && koord1216n3.Contains("Configuration.PruneMode.Yearly", StringComparison.Ordinal)
            && koord1216n3.Contains("_pruneDeferredUntil", StringComparison.Ordinal),
            "GetNextDatabaseRefreshFire ist nicht vorhanden oder prueft Modus/Deferral nicht");
        Check("RS-11-Nachtrag 3/RS-11_T5 (b): GetNextOshashRefreshFire existiert und nutzt RandomOshashTime",
            koord1216n3.Contains("public DateTime? GetNextOshashRefreshFire()", StringComparison.Ordinal)
            && koord1216n3.Contains("RandomOshashTime", StringComparison.Ordinal)
            && koord1216n3.Contains("_oshashDeferredUntil", StringComparison.Ordinal),
            "GetNextOshashRefreshFire ist nicht vorhanden oder nutzt nicht den OSHash-Anker");
        Check("RS-11-Nachtrag 3/RS-11_T5 (c): der Controller traegt database/oshash/postprocess und ruft beide Methoden",
            status1213.Contains("GetNextDatabaseRefreshFire()", StringComparison.Ordinal)
            && status1213.Contains("GetNextOshashRefreshFire()", StringComparison.Ordinal)
            && status1213.Contains("\"database\"", StringComparison.Ordinal)
            && status1213.Contains("\"oshash\"", StringComparison.Ordinal)
            && status1213.Contains("\"postprocess\"", StringComparison.Ordinal)
            && status1213.Contains("MainSearchUploadOn", StringComparison.Ordinal),
            "die drei neuen Eintraege oder ihre Bedingungen fehlen");
        Check("RS-11-Nachtrag 3/RS-11_T5 (d): die Seite führt je Kind Lang- und Kurzform",
            seite1213n5.Contains("var subdlKindPair = function", StringComparison.Ordinal)
            && seite1213n5.Contains("'day'", StringComparison.Ordinal)
            && seite1213n5.Contains("'1d-rec'", StringComparison.Ordinal)
            && seite1213n5.Contains("'Seeder · 1d recovery'", StringComparison.Ordinal)
            && seite1213n5.Contains("'hour'", StringComparison.Ordinal)
            && seite1213n5.Contains("'1h-rec'", StringComparison.Ordinal)
            && seite1213n5.Contains("'Seeder · 1h recovery'", StringComparison.Ordinal)
            && seite1213n5.Contains("'database'", StringComparison.Ordinal)
            && seite1213n5.Contains("'Database'", StringComparison.Ordinal)
            && seite1213n5.Contains("'oshash'", StringComparison.Ordinal)
            && seite1213n5.Contains("'OSHash'", StringComparison.Ordinal)
            && seite1213n5.Contains("'postprocess'", StringComparison.Ordinal)
            && seite1213n5.Contains("'Postproc'", StringComparison.Ordinal)
            && seite1213n5.Contains("'refetch'", StringComparison.Ordinal)
            && seite1213n5.Contains("'Seeder'", StringComparison.Ordinal)
            && seite1213n5.Contains("'Seeder · refetch'", StringComparison.Ordinal)
            && seite1213n5.Contains("'ids'", StringComparison.Ordinal)
            && seite1213n5.Contains("'IDs'", StringComparison.Ordinal)
            && seite1213n5.Contains("'arrival'", StringComparison.Ordinal),
            "subdlKindPair kennt ein Label nicht");

        // RS-11-Deferral-Zeile (Betreiber 29.12.2026): lokale Deferral-Eintraege werden unterdrueckt,
        // wenn ihr Termin (auf die Minute gerundet) bereits als Zeile in FireNext steht — unabhaengig
        // von der Richtung. Server-Antwort (local.deferred) bleibt unveraendert.
        Check("RS-11-Deferral-Zeile: die Seite kennt einen Minuten-Vergleicher",
            seite1213n5.Contains("var subdlToMinuteUtc = function (iso)", StringComparison.Ordinal)
            && seite1213n5.Contains("Math.floor(d.getTime() / 60000)", StringComparison.Ordinal),
            "der UTC-Minuten-Vergleicher fehlt");
        Check("RS-11-Deferral-Zeile: FireNext wird aus dem Worker-Abruf zwischengespeichert",
            seite1213n5.Contains("subdlLastFireNext = fireNext || []", StringComparison.Ordinal),
            "FireNext wird nicht fuer den Deferral-Filter gespeichert");
        Check("RS-11-Deferral-Zeile: der Filter baut einen Minuten-Index aus FireNext.At",
            seite1213n5.Contains("(subdlLastFireNext || []).forEach(function (x)", StringComparison.Ordinal)
            && seite1213n5.Contains("subdlToMinuteUtc(x.At)", StringComparison.Ordinal),
            "der Index ueber FireNext-Minuten fehlt");
        Check("RS-11-Deferral-Zeile: Deferrals werden vor localLines gefiltert",
            seite1213n5.Contains("var localLines = deferred", StringComparison.Ordinal)
            && seite1213n5.Contains(".filter(function (d)", StringComparison.Ordinal)
            && seite1213n5.Contains("subdlToMinuteUtc(d.due)", StringComparison.Ordinal)
            && seite1213n5.Contains("!fireMinutes[dueMin]", StringComparison.Ordinal),
            "der Filter vor localLines fehlt");
        Check("RS-11-Deferral-Zeile: Notizen/abgeschaltete Richtungen bleiben in der Zeile",
            seite1213n5.Contains("offNotes.forEach(function (t) { localLines.push(t); })", StringComparison.Ordinal),
            "die Notizen werden nicht mehr in die Deferral-Zeile geschrieben");

        // SR-38 (Betreiber 25.12.2026: "Den api ping hätte ich gerne zum reset Zeitpunkt plus 5 plus
        // 20 Minuten, falls wyzie konfiguriert ist").
        var wyzie1161=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieEngine.cs"));
        Check("SR-38: die Engine kann den Ping selbst",
            wyzie1161.Contains("public async Task<string> ResetPingAsync(CancellationToken ct)", StringComparison.Ordinal)
            && wyzie1161.Contains("public bool HasKey => _key.Length > 0;", StringComparison.Ordinal),
            "ResetPingAsync oder HasKey fehlt");
        Check("SR-38: der Vermerk steht VOR der Anfrage",
            wyzie1161.IndexOf("Pending = true,", StringComparison.Ordinal) < wyzie1161.IndexOf("SearchAsync(\n                ResetPingTitle", StringComparison.Ordinal) + 1
            || wyzie1161.IndexOf("Pending = true", StringComparison.Ordinal) < wyzie1161.IndexOf("ResetPingTitle,", StringComparison.Ordinal),
            "der Vermerk wird nach der Anfrage geschrieben");
        Check("SR-38: ohne Schluessel geht nichts hinaus",
            wyzie1161.Contains("if (_key.Length == 0)", StringComparison.Ordinal)
            && wyzie1161.Contains("no key — nothing to ping", StringComparison.Ordinal),
            "der Ping prueft den Schluessel nicht");
        Check("SR-38: der Termin ist Fensterbeginn plus 5 bis 10 Minuten, einmal je Tag",
            koord1213n5.Contains("WyziePingLowMinutes = 5", StringComparison.Ordinal)
            && koord1213n5.Contains("WyziePingHighMinutes = 10", StringComparison.Ordinal)
            && koord1213n5.Contains("StableOffset(upload: false, \"wyzie\", tagBeginn, WyziePingLowMinutes, WyziePingHighMinutes)", StringComparison.Ordinal)
            && koord1213n5.Contains("_wyziePingMarker", StringComparison.Ordinal),
            "der Zeitgeber fehlt oder ist nicht auf einen Lauf je Tag begrenzt");
        Check("SR-38: die Probe wird VOR der Anfrage vermerkt",
            wyzieStatusQuelle.Contains("Pending = true,", StringComparison.Ordinal)
            && wyzieStatusQuelle.Contains("reset passed — one probe request", StringComparison.Ordinal),
            "der Vermerk vor der Probe fehlt");
        var wyzieEngineQuelle=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Wyzie/WyzieEngine.cs"));
        Check("SR-38: die Probe kostet eine Anfrage, nicht vier",
            wyzieEngineQuelle.Contains("bibliotheken = new[] { bibliotheken[0] };", StringComparison.Ordinal)
            && wyzieEngineQuelle.Contains("verbraucht.Pending = false;", StringComparison.Ordinal),
            "die Einzelanfrage der Probe fehlt");
        var rucksetzQuelle=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeReset.cs"));
        Check("SR-38: ein Plugin-Reset nimmt den Probe-Vermerk mit",
            rucksetzQuelle.Contains("\"wyzie-quota-state.json\"", StringComparison.Ordinal),
            "der Vermerk ueberlebt den Reset");

        // SR-40 (Betreiber 25.12.2026, an der subsource-Zeile "resets 7:00:00 AM": "Und das
        // Datumsformat?", auf den Vorschlag: "Ok"): die Reset-Zeile traegt das Datum IMMER und sieht
        // aus wie der Rest der Seite -- eine Form, keine Ausnahme. SR-40 haengte den Tag nur bei
        // einem anderen Tag an, SR-40 richtete nur seine Schreibweise; die Sekunden blieben.
        var seiteQuota=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html"));
        Check("SR-40: die Reset-Zeile nimmt den Formatierer der Seite",
            seiteQuota.Contains("var subdlFmtReset = function (iso)", StringComparison.Ordinal)
            && seiteQuota.Contains("return subdlFmtDateTime(d);", StringComparison.Ordinal),
            "die Reset-Zeile baut ihr Format weiter selbst");
        Check("SR-40: keine Ausnahme fuer den heutigen Tag",
            !seiteQuota.Contains("d.getDate() === jetzt.getDate()", StringComparison.Ordinal),
            "die Zeile laesst das Datum am selben Tag wieder weg");
        Check("SR-40: die Quellenzeile und der Sammelblock nutzen denselben Formatierer",
            seiteQuota.Contains("? subdlFmtReset(z.resetAtUtc) : '';", StringComparison.Ordinal)
            && seiteQuota.Contains("return isNaN(new Date(iso).getTime()) ? '' : subdlFmtReset(iso);", StringComparison.Ordinal),
            "eine der beiden Stellen formatiert anders");

        var maintenanceQuelle=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/MaintenanceContract.cs"));
        var subsourceQuelle=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Subsource/SubsourceStatus.cs"));
        var quotaDienstQuelle=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeQuotaService.cs"));
        var uploadTorQuelle=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        // SR-45 (Betreiber 25.12.2026: "Irgendeine Herkunft reicht ja" — nach "Es koennten ja
        // Handkopien sein"): fuer eine LOSE Datei genuegt JEDE Spur; nur ohne jede Zeile geht sie hoch.
        Check("SR-45: die lose Datei fragt nach jeder Spur, nicht nur nach der Herkunft",
            uploadTorQuelle.Contains("if (registry.GetOrigin(looseHash).Origin is not null || registry.HasFindTrace(looseHash))", StringComparison.Ordinal),
            "das Tor prueft weiter nur die Herkunft");
        Check("SR-45: die alte Herkunft-only-Abfrage ist weg",
            !uploadTorQuelle.Contains("if (registry.GetOrigin(looseHash).Origin is not null)", StringComparison.Ordinal),
            "die alte Abfrage steht noch im Code");
        // SR-45 (Betreiber 25.12.2026: "Hochgeladen ja eigentlich pro source"): die Fund-Spur sperrt
        // ueberall, die Upload-Quittung nur bei ihrer Quelle.
        var fundSpurQuelle=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check("SR-45: die Fund-Spur zaehlt nur geholt und abgelehnt",
            fundSpurQuelle.Contains("public bool HasFindTrace(string? contentHash)", StringComparison.Ordinal)
            && fundSpurQuelle.Contains("(x.Status == SubtitleStatus.Downloaded || x.Status == SubtitleStatus.Rejected)", StringComparison.Ordinal),
            "die Fund-Spur zaehlt die falschen Zeilen");
        var fundSpur = fundSpurQuelle[fundSpurQuelle.IndexOf("public bool HasFindTrace", StringComparison.Ordinal)..];
        fundSpur = fundSpur[..fundSpur.IndexOf("public bool", 20, StringComparison.Ordinal)];
        Check("SR-45: eine Upload-Quittung sperrt keine fremde Quelle",
            !fundSpur.Contains("SubtitleStatus.Uploaded", StringComparison.Ordinal)
            && uploadTorQuelle.Contains("registry.IsSidecarUploadedTo(looseHash, quelle)", StringComparison.Ordinal),
            "die Quittung entscheidet ueber fremde Quellen mit");
        // SR-40 (Betreiber 25.12.2026: "Nur fuer subsource ist das so", nachdem die Tageszeile
        // "state Spent, 5186/7200 left, next 2026-12-25 06:00" meldete): der Balken zeigt die Wahrheit
        // SEINES Topfes, auch wenn das Urteil am anderen Topf haengt.
        Check("SR-40: die Antwort kann eine eigene Balkenzeile tragen",
            maintenanceQuelle.Contains("public SourceQuotaAnswer? BarRow { get; init; }", StringComparison.Ordinal),
            "die Antwort kennt keine Balkenzeile");
        Check("SR-40: die leere Stunde gibt dem Tagesbalken seine eigenen Zahlen",
            subsourceQuelle.Contains("BarRow = forDownload", StringComparison.Ordinal)
            && subsourceQuelle.Contains("the hour is empty, out for this run", StringComparison.Ordinal),
            "der Tagesbalken erbt weiter Urteil und Frist der Stunde");
        Check("SR-40: die Quellenzeile liest die Balkenzeile",
            quotaDienstQuelle.Contains("var reihe = antwort.BarRow ?? antwort;", StringComparison.Ordinal),
            "der Quotendienst kennt die Balkenzeile nicht");

        // UP-33 (Betreiber 21.12.2026: "beides sollte reflektieren was gerade passiert"):
        // waehrend eine Richtung laeuft, ist der Laufzeitzustand die Wahrheit fuer die Ampel.
        var status=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/ScribeStatusController.cs"));
        Check("UP-33: die Ampel liest den Laufzeitzustand",
            status.Contains("Registry.LiveRunProgress.Get(upload: false)", StringComparison.Ordinal)
            && status.Contains("Registry.LiveRunProgress.Get(upload: true)", StringComparison.Ordinal),
            "der Laufzeitzustand wird nicht gelesen");
        Check("UP-33: der Zustand wird je Richtung ueberschrieben",
            status.Contains("Outcome = LiveOutcome(r.Id, r.Outcome, liveDownload, liveUpload)", StringComparison.Ordinal)
            && status.Contains("return Registry.WorkerRunRegistry.Outcome.Running;", StringComparison.Ordinal),
            "die Ueberschreibung fehlt");
        Check("UP-33: die Zeile zeigt den Laufzeittakt statt des alten Grundes",
            status.Contains("return download.Text();", StringComparison.Ordinal)
            && status.Contains("return upload.Text();", StringComparison.Ordinal),
            "der Laufzeittakt fehlt");

        // UP-47: Staffel-Index einmal lesen.
        var tv1090=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/TvSubtitlesClient.cs"));
        Check("UP-47: der Index ist gedeckelt", tv1090.Contains("private const int PackIndexLimit = 128;", StringComparison.Ordinal), "die Grenze fehlt");
        Check("UP-47: ein Treffer steht vor dem Lesen", tv1090.Contains("if (PackIndex.TryGetValue(indexKey, out IReadOnlyList<TvSubtitlesPackEntry>? bekannt))", StringComparison.Ordinal), "der Trefferpfad fehlt");
        Check("UP-47: nach Erfolg wird der Index gefuellt", tv1090.Contains("PackIndex[indexKey] = files;", StringComparison.Ordinal), "das Fuellen fehlt");
        Check("UP-47: der Index wird am Laufende freigegeben", dl1087.Contains("Api.TvSubtitlesClient.ResetPackIndex();", StringComparison.Ordinal), "die Freigabe fehlt");
        // UP-45: Download nennt Such- und Abrufkosten.
        Check("UP-45: die Suche merkt sich den Startwert",
            dl1087.Contains("long suchStart = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal),
            "die Marke vor der Suche fehlt");
        Check("UP-45: die Suchzeile nennt Quelle, Dauer und MB",
            dl1087.Contains("[Sub Scribe-Probe] search {Source}", StringComparison.Ordinal)
            && dl1087.Contains("MB allocated (UP-45)", StringComparison.Ordinal),
            "die Suchzeile fehlt");
        Check("UP-45: die Abrufzeile nennt Release, Dauer, MB und Bytes",
            dl1087.Contains("[Sub Scribe-Probe] fetch {Source}", StringComparison.Ordinal)
            && dl1087.Contains("byte(s) (UP-45)", StringComparison.Ordinal),
            "die Abrufzeile fehlt");
        // UP-46/RT-10: teure Hilfsmittel einmal, Scan nennt seine Zuordnung.
        var sei1087=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/SeasonEpisodeIndex.cs"));
        var sf1087=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Sources/Subf2m/Subf2mClient.cs"));
        var se1088=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("UP-46: der Staffel-Index teilt einen Client",
            sei1087.Contains("private static readonly Lazy<HttpClient> IndexHttp", StringComparison.Ordinal),
            "der geteilte Client fehlt");
        Check("UP-46: der Staffel-Index baut keinen Client je Frage",
            !sei1087.Contains("using var http = new HttpClient", StringComparison.Ordinal),
            "es steht noch ein Client je Aufruf");
        Check("UP-46: das Zeitmuster des Downloads steht einmal",
            dl1087.Contains("private static readonly Regex CueTimeRegex", StringComparison.Ordinal)
            && !dl1087.Contains("var timeRegex = new Regex(", StringComparison.Ordinal),
            "das Muster entsteht noch je Pruefung");
        Check("UP-46: die drei subf2m-Muster stehen einmal",
            sf1087.Contains("private static readonly Regex NamenMuster", StringComparison.Ordinal)
            && !sf1087.Contains("var namen = new Regex(", StringComparison.Ordinal),
            "ein subf2m-Muster entsteht noch je Seite");
        Check("RT-10: der Scan merkt sich den Startwert",
            se1088.Contains("AllocatedAtStart = GC.GetTotalAllocatedBytes(false)", StringComparison.Ordinal),
            "der Startwert fehlt");
        Check("RT-10: der Scan nennt MB und MB je Item",
            se1088.Contains("scan allocation (RT-10)", StringComparison.Ordinal)
            && se1088.Contains("{PerItem:0.00} MB each", StringComparison.Ordinal),
            "die Zeile fehlt");
        // UP-46: Freigabe am Laufende.
        var dl1086=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/DownloadPipeline.cs"));
        var se1086=ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/ScheduledTasks/ScribeSeeder.cs"));
        Check("UP-46: die Freigabe-Methode steht bereit",
            qa105.Contains("public static void ReleaseDetector()", StringComparison.Ordinal)
            && qa105.Contains("_detector = null;", StringComparison.Ordinal),
            "die Methode fehlt");
        Check("UP-46: beide Laeufe geben ihn frei",
            up1074.Contains("Qa.QaGates.ReleaseDetector();", StringComparison.Ordinal)
            && dl1086.Contains("Qa.QaGates.ReleaseDetector();", StringComparison.Ordinal),
            "ein Lauf gibt ihn nicht frei");
        Check("UP-46: der Seeder gibt ihn im finally frei",
            se1086.Contains("Qa.QaGates.ReleaseDetector();", StringComparison.Ordinal),
            "der Seeder gibt ihn nicht frei");
        // (qa105 oben deklariert)
        // UP-46: ein Spracherkenner je Prozess.
        Check("UP-46: der Erkenner steht in einem statischen Feld mit Schloss",
            qa105.Contains("private static global::LanguageDetection.LanguageDetector? _detector;", StringComparison.Ordinal)
            && qa105.Contains("private static readonly object DetectorGate = new();", StringComparison.Ordinal),
            "Feld oder Schloss fehlt");
        Check("UP-46: DetectLanguage baut keinen neuen Erkenner mehr",
            !qa105.Contains("var detector = new global::LanguageDetection.LanguageDetector();", StringComparison.Ordinal),
            "der alte Aufruf steht noch da");
        Check("UP-46: die Erkennung laeuft ueber Detector().Detect",
            qa105.Contains("Detector().Detect(content)", StringComparison.Ordinal),
            "der eine Aufruf fehlt");
        // UP-45: Kostenschritte der Pruefung.
        Check(
            "UP-45: die Pruefung misst Normalisieren und Tor",
            up1074.Contains("long a0 = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal)
            && up1074.Contains("long a1 = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal)
            && up1074.Contains("long a2 = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal),
            "eine Marke der Pruefung fehlt");
        Check(
            "UP-45: beide Zeilen nennen ihre Zahl",
            up1074.Contains("normalize+gate {Mb:0.0} MB (UP-45)", StringComparison.Ordinal)
            && up1074.Contains("hash+nachweis {Mb:0.0} MB (UP-45)", StringComparison.Ordinal),
            "eine Zeile nennt die Zahl nicht");
        // UP-45: Zuordnung im Mitgliedspfad.
        Check(
            "UP-45: der Mitgliedspfad misst Spurenliste und Platte",
            up1074.Contains("long allocMitglied = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal)
            && up1074.Contains("long allocVorPruefung = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal),
            "eine der Marken im Mitgliedspfad fehlt");
        Check(
            "UP-45: beide Zeilen nennen ihre Zahlen",
            up1074.Contains("streams+platte {Mb:0.0} MB, {Hit} from disk, {Miss} missing", StringComparison.Ordinal)
            && up1074.Contains("prüfung {Mb:0.0} MB, track {Nth}/{Count}", StringComparison.Ordinal),
            "eine der Zeilen nennt die Zahlen nicht");
        // UP-45: Zuordnung zwischen zwei Spuren.
        Check(
            "UP-45: die Luecke misst die Zuordnung",
            up1074.Contains("long allocBisKette = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal)
            && up1074.Contains("long allocLetzteSpur = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal),
            "ein Messpunkt der Luecke fehlt");
        Check(
            "UP-45: die Zeile nennt Luecke und Kette",
            up1074.Contains("allocated MB in the gap {MbGap:0.0} / in the chain {MbKette:0.0}", StringComparison.Ordinal),
            "die Zeile nennt die Zuordnung nicht");
        // UP-45: Zuordnung der Vorbereitung je Paar.
        Check(
            "UP-45: der Vorlauf misst die Zuordnung je Paar",
            up1074.Contains("long allocVorPlan = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal),
            "die Marke vor dem Vorlauf fehlt");
        Check(
            "UP-45: die Zeile nennt Dauer, Bytes und Mitglieder",
            up1074.Contains("vorbereitung {Imdb} S{Season} [{Lang}] — {Ms} ms, {Mb:0.0} MB allocated", StringComparison.Ordinal)
            && up1074.Contains("plan?.Ordered.Count ?? 0", StringComparison.Ordinal),
            "die Zeile nennt die Zahlen nicht");
        // UP-45: zugeteilte Bytes je Abschnitt.
        Check(
            "UP-45: die Marken zaehlen zugeteilte Bytes",
            ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/PhaseProbe.cs"))
                .Contains("allocated {Alloc:0.0} MB since the last mark", StringComparison.Ordinal)
            && ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/PhaseProbe.cs"))
                .Contains("GC.GetTotalAllocatedBytes(false)", StringComparison.Ordinal),
            "die Marke nennt die Zuordnung nicht");
        Check(
            "UP-45: die Taktzeile nennt die Zuordnung vor und nach den Quellen",
            up1074.Contains("alloc MB qa {Aq:0.0} / sources {Aq2:0.0} / slot {As:0.0} / send {Av:0.0}", StringComparison.Ordinal)
            && up1074.Contains("allocVersand = GC.GetTotalAllocatedBytes(false);", StringComparison.Ordinal),
            "die Taktzeile nennt die Zuordnung nicht");
        // UP-45: Heap vor und nach den Quellenaufrufen.
        Check(
            "UP-45: der Versand misst vor und nach den Quellen",
            up1074.Contains("long heapVorVersand = GC.GetTotalMemory(false);", StringComparison.Ordinal)
            && up1074.Contains("long heapNachVersand = GC.GetTotalMemory(false);", StringComparison.Ordinal),
            "eine der beiden Messungen fehlt");
        Check(
            "UP-45: die Taktzeile gibt beide Zahlen aus",
            up1074.Contains("heap {H1}->{H2} MB, alloc MB qa {Aq:0.0}", StringComparison.Ordinal),
            "die Zeile nennt den Heap nicht");
        // UP-45: vier Marken je Upload-Gegenstand.
        var probe = ReadText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/PhaseProbe.cs"));
        var up1077 = up1074;
        Check(
            "UP-45: die vier Marken stehen im Upload-Pfad",
            up1077.Contains("PhaseProbe.Mark(_logger, \"kopf\")", StringComparison.Ordinal)
            && up1077.Contains("PhaseProbe.Mark(_logger, \"extraktion\")", StringComparison.Ordinal)
            && up1077.Contains("PhaseProbe.Mark(_logger, \"versand\")", StringComparison.Ordinal)
            && up1077.Contains("PhaseProbe.Mark(_logger, \"ende\")", StringComparison.Ordinal),
            "eine Marke fehlt");
        Check(
            "UP-45: die Marke nennt Heap und Zeilen im Detail-Log",
            probe.Contains("tracked rows {Rows}", StringComparison.Ordinal)
            && probe.Contains("LogUtil.Detail(", StringComparison.Ordinal)
            && probe.Contains(".ChangeTracker.Entries().Count()", StringComparison.Ordinal),
            "die Zeile nennt den Speicher nicht");
        // RT-10: ein Registry-Zugriff je Scan, nicht je Titel.
        Check(
            "RT-10: der Scan teilt seinen Registry-Zugriff",
            seed1070.Contains("hashDerFolge = (_scanRegistry ??= new Registry.ContentHashRegistry(", StringComparison.Ordinal),
            "die Hash-Abfrage baut weiter je Titel einen Zugriff");
        Check(
            "RT-10: kein frischer Zugriff je Titel",
            !seed1070.Contains("hashDerFolge = new Registry.ContentHashRegistry(", StringComparison.Ordinal),
            "die alte Zeile steht noch daneben");
        // UP-43 (Betreiber 19.12.2026: "Wir haben doch ein datenfeld pro track pro quelle"):
        // der Beleg wird je Quelle in der Marken-Matrix gefuehrt. Eine lose Untertiteldatei hat
        // keine Position — die Skip-Frage muss dasselbe Feld auch als Paar-Marke lesen, sonst
        // schickt der naechste Lauf denselben Inhalt noch einmal (Frisco.King.S01E01, 19.12.2026).
        var upload1101 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        Check(
            "UP-43: die Skip-Frage liest die Paar-Marke",
            upload1101.Contains("Marke(quelle, mediaHash, language, hearingImpaired, null)", StringComparison.Ordinal),
            "die Paar-Sicht fehlt");
        Check(
            "UP-43: die Position wird zuerst gefragt",
            upload1101.IndexOf("Marke(quelle, mediaHash, language, hearingImpaired, subPos)", StringComparison.Ordinal)
            < upload1101.IndexOf("Marke(quelle, mediaHash, language, hearingImpaired, null)", StringComparison.Ordinal),
            "die Reihenfolge steht verkehrt");
        // Das Fenster zwischen Methodenkopf und Ende der Schleife: dort darf kein zweiter Speicher
        // gefragt werden. `UploadedPairsOfEpisode` lebt weiter im Pack-Plan (UP-42) und ist dort
        // richtig — die Skip-Frage hat ihren eigenen Weg.
        int kopf1101 = upload1101.IndexOf("private bool IrgendeineQuelleHat(", StringComparison.Ordinal);
        int ende1101 = upload1101.IndexOf("return false;", kopf1101, StringComparison.Ordinal);
        Check(
            "UP-43: es bleibt EIN Feld je Quelle",
            kopf1101 > 0 && ende1101 > kopf1101
            && !upload1101[kopf1101..ende1101].Contains("UploadedPairsOfEpisode(", StringComparison.Ordinal),
            "ein zweiter Beleg wurde eingebaut");

        // UP-44_T4 / UP-44: eine neu angelegte Spurzeile traegt ihre Kennung, sonst findet die Marke
        // ihr Subjekt nie (gemessen 19.12.2026 auf jf-test: subjects=0 → NOTHING, waehrend das Log
        // "recorded right away" meldete).
        string registryQuelle1104 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check(
            "UP-44: die Spurzeile bekommt ihre TrackId beim Anlegen",
            registryQuelle1104.Contains("string neueId = ScribeIds.TrackIdOf(datei.FileId, segment);", StringComparison.Ordinal),
            "MarkTrack legt die Zeile weiter ohne Kennung an");
        Check(
            "UP-44: die Kennung wird auch nachgetragen, wenn die Zeile schon da war",
            registryQuelle1104.Contains("if (string.IsNullOrEmpty(existing.TrackId))", StringComparison.Ordinal),
            "alte Zeilen ohne Kennung bleiben unrepariert");
        Check(
            "UP-44: das Regelwerk nennt die Regel",
            ReadText(Path.Combine(root2, "docs/requirements/UP.md")).Contains("UP-44", StringComparison.Ordinal),
            "UP-44 fehlt in docs/requirements/UP.md");
        // UP-52_T2 / UP-52: der Nachlauf haelt abgelehnte Zeilen nicht mehr gegen alle eigenen
        // Uploads (18,4 s je Zeile, null Treffer in 1.244 gemessenen Zeilen).
        var ppFenster = upload1101;
        int ppStart = ppFenster.IndexOf("Upload postprocessing: fetched", StringComparison.Ordinal);
        int ppEnde = ppFenster.IndexOf("Upload postprocessing DONE", ppStart, StringComparison.Ordinal);
        string ppBlock = ppStart >= 0 && ppEnde > ppStart ? ppFenster.Substring(ppStart, ppEnde - ppStart) : string.Empty;
        Check(
            "UP-52: der Loeschpfad liest keine Kandidatenmenge mehr",
            ppBlock.Length > 0 && !ppBlock.Contains("GetUploadedEmbeds", StringComparison.Ordinal),
            "der Nachlauf liest weiter alle eigenen Uploads");
        Check(
            "UP-52: der Loeschpfad markiert keine DuplicateRemote-Treffer mehr",
            ppBlock.Length > 0 && !ppBlock.Contains("DuplicateRemote", StringComparison.Ordinal),
            "der Treffer-Zweig steht noch im Loeschpfad");
        Check(
            "UP-52: das Regelwerk nennt die Regel",
            ReadText(Path.Combine(root2, "docs/requirements/UP.md")).Contains("UP-52", StringComparison.Ordinal),
            "UP-52 fehlt in docs/requirements/UP.md");
        // UP-44_T5 / UP-44: ein Primaerschluessel wird nie geaendert (EF Core verweigert es, und der
        // Upload-Lauf ist am 19.12.2026 auf prod genau daran gestorben).
        int f1107 = registryQuelle1104.IndexOf("if (string.IsNullOrEmpty(existing.TrackId))", StringComparison.Ordinal);
        string f1107Block = f1107 >= 0
            ? registryQuelle1104.Substring(f1107, Math.Min(1600, registryQuelle1104.Length - f1107))
            : string.Empty;
        Check(
            "UP-44: eine Altzeile ohne Kennung wird ersetzt, nicht beschrieben",
            f1107Block.Contains("_db.Tracks.Remove(gefunden)", StringComparison.Ordinal),
            "die Altzeile wird weiter in place repariert");
        int f1107Neu = f1107Block.IndexOf("if (gefunden is null)", StringComparison.Ordinal);
        int f1107Sonst = f1107Neu >= 0 ? f1107Block.IndexOf("else", f1107Neu, StringComparison.Ordinal) : -1;
        int f1107Zuw = f1107Block.IndexOf("existing.TrackId = neueId", StringComparison.Ordinal);
        Check(
            "UP-44: die Kennung wird nur einer NEUEN Zeile zugewiesen",
            f1107Neu >= 0 && f1107Sonst > f1107Neu && f1107Zuw > f1107Neu && f1107Zuw < f1107Sonst,
            "existing.TrackId wird auch an einer vorhandenen Zeile gesetzt");
        Check(
            "UP-44: das Regelwerk nennt die Regel",
            ReadText(Path.Combine(root2, "docs/requirements/UP.md")).Contains("UP-44", StringComparison.Ordinal),
            "UP-44 fehlt in docs/requirements/UP.md");
        // UP-42_T3 / UP-42: die Quittung wird als PAAR geschrieben und gelesen (Regel von vor Schema 20).
        var storeQuelle1108 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"));
        Check(
            "UP-42: der Schreibpfad faellt auf das Paar zurueck",
            storeQuelle1108.Contains("subjects = SubjectsOf(db, mediaHash, language, hearingImpaired, loose: subPos == SidecarPosition)", StringComparison.Ordinal),
            "ohne Zeile an der Position wird nichts geschrieben");
        Check(
            "UP-42: die Skip-Frage liest die Paar-Marke",
            registryQuelle1104.Contains("if (SourceStore.TrackMark(_db, mediaHash, Quelle(provider), language, hearingImpaired).IsClosed)", StringComparison.Ordinal),
            "die Skip-Frage liest nur die Position");
        Check(
            "UP-42: das Regelwerk nennt die Regel",
            ReadText(Path.Combine(root2, "docs/requirements/UP.md")).Contains("UP-42", StringComparison.Ordinal),
            "UP-42 fehlt in docs/requirements/UP.md");
        // UP-44_T6 / UP-44: die Marke lebt notfalls am reinen Schluessel (ohne Spur- oder Dateizeile).
        var storeQuelle1109 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"));
        Check(
            "UP-44: der reine Schluessel wird gebildet",
            storeQuelle1109.Contains("internal static string AnchorKey(string? mediaHash, string? language, bool hearingImpaired)", StringComparison.Ordinal),
            "ohne AnchorKey faellt die Quittung ohne Zeile aus");
        Check(
            "UP-44: ohne Zeile wird am Schluessel geschrieben",
            storeQuelle1109.Contains("subjects = new List<string> { AnchorKey(mediaHash, language, hearingImpaired) };", StringComparison.Ordinal),
            "der Schreibpfad kennt den Schluessel nicht");
        // UP-44_T7 / UP-44: eine ersetzte Spurzeile wird nicht als zweite Instanz verfolgt.
        var registryQuelle1110 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));
        Check(
            "UP-44: der Ersatzpfad schlaegt die Kennung nach",
            registryQuelle1110.Contains("existing = _db.Tracks.FindById(neueId) ?? new TrackEntity", StringComparison.Ordinal),
            "der Ersatzpfad legt eine zweite Instanz derselben Kennung an");
        // UP-42_T4 / UP-42: die Quittung haengt an der FOLGE, nicht an der Datei.
        var storeQuelle1111 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"));
        Check(
            "UP-42: der Folgenschluessel wird gebildet",
            storeQuelle1111.Contains("internal static string? EpisodeKey(ScribeDbContext db, string? mediaHash, string? language, bool hearingImpaired)", StringComparison.Ordinal),
            "ohne Folgenschluessel bleibt die Quittung an der Datei haengen");
        Check(
            "UP-42: die Skip-Frage liest die Folge zuerst",
            storeQuelle1111.Contains("string? folge1109 = EpisodeKey(db, mediaHash, language, hearingImpaired);", StringComparison.Ordinal),
            "die Skip-Frage kennt die Folge nicht");
        Check(
            "RS-11: regular runs reset via the dispatcher flag — manual or scheduled without SR-24 scope",
            dispatcherSource.Contains("private volatile bool _runResetsCounters", StringComparison.Ordinal)
            && dispatcherSource.Contains("_runResetsCounters = reason is \"manual-download\" or \"manual-upload\"", StringComparison.Ordinal)
            && dispatcherSource.Contains("reason is \"scheduled-download\" or \"scheduled-upload\"", StringComparison.Ordinal)
            && dispatcherSource.Contains("(onlySources?.Count ?? 0) == 0", StringComparison.Ordinal)
            && dispatcherSource.Contains("if (!_runResetsCounters)", StringComparison.Ordinal)
            && System.Text.RegularExpressions.Regex.Matches(dispatcherSource, @"ResetFireCountsForDirection\(upload\);").Count >= 2,
            "RS-11 reset flag and guard");

        // UP-40_T4 / UP-40: eine geschlossene Titel-Sperre schliesst jede Position fuer diese Quelle,
        // aber sie laesst andere Quellen offen. Der Check nutzt dabei den Titel-Lock (TM-18/ST-46)
        // und fasst den Absage-Key (subPos=-1) nicht an.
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
                var offenMsub = titleReg.OpenPositionsFor(hashTitle, SubtitleProvider.MovieSubtitles, new[] { 0 });
                var offenTvst = titleReg.OpenPositionsFor(hashTitle, SubtitleProvider.TvSubtitles, new[] { 0 });
                Check("UP-40: eine geschlossene Titel-Sperre schliesst jede Position fuer diese Quelle",
                    offenMsub.Count == 0 && offenTvst.Count == 1,
                    "msub=" + offenMsub.Count + " tvst=" + offenTvst.Count);
            }
        }
        finally
        {
            titleLockDir.Dispose();
        }

        // UP-42_T5 / UP-42: eine Quittung gilt als gefuellt, sobald irgendein Nicht-Ablehnungs-Wert
        // eingetragen ist; eine leere Zeile oder eine Ablehnung ist keine Quittung.
        var subdlEngineSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Subdl/SubdlEngine.cs"));
        var tvstEngineSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Tvst/TvstEngine.cs"));
        var msubEngineSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Msub/MsubEngine.cs"));
        var osEngineSrc = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Sources/Os/OsEngine.cs"));
        // Zusaetzlich: die zweite Spur derselben Sprache in derselben Folge sieht die gefuellte
        // Episode-Quittung und gilt damit als bereits hochgeladen.
        Check(
            "UP-42: Zeitstempel schliesst die Quittung",
            new Jellyfin.Plugin.SubScribe.Data.Mark("subdl", "track", DateTime.UtcNow, null, null, null, null, null, null, null).IsClosed,
            "closedAt");
        Check(
            "UP-42: SourceId schliesst die Quittung",
            new Jellyfin.Plugin.SubScribe.Data.Mark("subdl", "track", null, "12345", null, null, null, null, null, null).IsClosed,
            "sourceId");
        Check(
            "UP-42: UploadId schliesst die Quittung",
            new Jellyfin.Plugin.SubScribe.Data.Mark("subdl", "track", null, null, "own:subdl:20261229T120000Z:a1b2c3d4", null, null, null, null, null).IsClosed,
            "uploadId");
        Check(
            "UP-42: Fingerprint schliesst die Quittung",
            new Jellyfin.Plugin.SubScribe.Data.Mark("subdl", "track", null, null, null, "sha256:abcd", null, null, null, null).IsClosed,
            "fingerprint");
        Check(
            "UP-42: MtimeUnix schliesst die Quittung",
            new Jellyfin.Plugin.SubScribe.Data.Mark("subdl", "track", null, null, null, null, 1234567890, null, null, null).IsClosed,
            "mtime");
        Check(
            "UP-42: leere existierende Zeile schliesst nicht",
            !new Jellyfin.Plugin.SubScribe.Data.Mark("subdl", "track", null, null, null, null, null, null, null, null) { Exists = true }.IsClosed,
            "empty-exists");
        Check(
            "UP-42: Ablehnung schliesst nicht",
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
                Check("UP-42: die erste Spur sieht die gefuellte Quittung", mark0.IsClosed, "track-0");
                Check("UP-42: die zweite Spur derselben Sprache sieht dieselbe Quittung", mark1.IsClosed, "track-1");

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
                Check("UP-42: leere Quittung laesst die Spur offen", !markOpen.IsClosed, "open-track");
            }
        }
        finally
        {
            epDir.Dispose();
        }

        // UP-42_T6 / UP-42: Die Quittung wird geschrieben wie bei den anderen Quellen —
        // Zeitpunkt und/oder Kennung, auch wenn die Quelle selbst keine Kennung nennt.
        Check(
            "UP-42: der Sofort-Markierer praegt bei fehlender Quellen-Kennung eine eigene mit Zeitpunkt",
            abgabeQuelle1007.Contains("string marke = string.IsNullOrWhiteSpace(id) ? \"own:\" + Guid.NewGuid().ToString(\"N\") : id;", StringComparison.Ordinal)
            && abgabeQuelle1007.Contains("subdlUploadedAt: subdlId != null ? jetzt : null", StringComparison.Ordinal)
            && abgabeQuelle1007.Contains("tvSubtitlesUploadedAt: tvstId != null ? jetzt : null", StringComparison.Ordinal),
            "");

        Check(
            "UP-42: die Annahme ohne Kennung schreibt ebenfalls Zeitpunkt und eigene Kennung",
            abgabeQuelle1007.Contains("string angenommeneId = Api.Endpoints.Provenance.OwnUploadId(", StringComparison.Ordinal)
            && abgabeQuelle1007.Contains("MarkAcceptedSource(", StringComparison.Ordinal)
            && abgabeQuelle1007.Contains("DateTime? subdlAt = spalten.Subdl ? at : null;", StringComparison.Ordinal),
            "");

        var sourceStoreQuelle = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Data/SourceStore.cs"));
        Check(
            "UP-42: WriteTrackMark schreibt nur, wenn Zeitpunkt oder Kennung vorhanden ist",
            sourceStoreQuelle.Contains("|| (closedAt == null && string.IsNullOrEmpty(downloadId) && string.IsNullOrEmpty(uploadId))", StringComparison.Ordinal),
            "");

        // UP-42_T7 / UP-42: die Quittungsbildung ist fuer alle vier Upload-Quellen nachweisbar.
        Check(
            "UP-42: SubDL liest subtitle_id/sd_id aus der Antwort und traegt eine echte Kennung",
            abgabeQuelle1007.Contains("subdlMarke = MarkOf(ergebnisse, Configuration.SubtitleProvider.Subdl,", StringComparison.Ordinal)
            && abgabeQuelle1007.Contains("uploadId?.ToString(System.Globalization.CultureInfo.InvariantCulture)", StringComparison.Ordinal)
            && abgabeQuelle1007.Contains("subEl.TryGetProperty(\"subtitle_id\", out var sidEl)", StringComparison.Ordinal)
            && subdlEngineSrc.Contains("SourceSendAnswer.Accepted(ergebnis.SourceId, ergebnis.Reason)", StringComparison.Ordinal),
            "");

        Check(
            "UP-42: tvsubtitles.net liefert keine Upload-Kennung und bekommt own: + Zeitstempel",
            tvstEngineSrc.Contains("return SourceSendAnswer.Accepted();", StringComparison.Ordinal)
            && abgabeQuelle1007.Contains("tvstMarke = MarkOf(ergebnisse, Configuration.SubtitleProvider.TvSubtitles,", StringComparison.Ordinal)
            && abgabeQuelle1007.Contains("null, contentHashEarly, releaseName, jetzt);", StringComparison.Ordinal),
            "");

        Check(
            "UP-42: moviesubtitles.org liefert keine Upload-Kennung und bekommt own: + Zeitstempel",
            msubEngineSrc.Contains("return SourceSendAnswer.Accepted();", StringComparison.Ordinal)
            && abgabeQuelle1007.Contains("msubMarke = MarkOf(ergebnisse, Configuration.SubtitleProvider.MovieSubtitles,", StringComparison.Ordinal)
            && abgabeQuelle1007.Contains("moviesubtitlesUploadId: msubMarke.Id,", StringComparison.Ordinal),
            "");

        Check(
            "UP-42: opensubtitles.com liefert keine Upload-Kennung und bekommt own: + Zeitstempel",
            osEngineSrc.Contains("return SourceSendAnswer.Accepted(", StringComparison.Ordinal)
            && osEngineSrc.Contains("the entry carries no feature id and earns no credit (beta route)", StringComparison.Ordinal)
            && abgabeQuelle1007.Contains("MarkSourceUploadNow(quelle, versand.SourceId, mediaHash, subPos, lang,", StringComparison.Ordinal)
            && abgabeQuelle1007.Contains("string marke = string.IsNullOrWhiteSpace(id) ? \"own:\" + Guid.NewGuid().ToString(\"N\") : id;", StringComparison.Ordinal),
            "");

        Check(
            "UP-42: keine der vier Quellen bleibt ohne Quittung — MarkOf erzeugt own: und Zeitstempel",
            abgabeQuelle1007.Contains("Api.Endpoints.Provenance.OwnUploadId(", StringComparison.Ordinal)
            && abgabeQuelle1007.Contains("return (id, jetzt);", StringComparison.Ordinal),
            "");

        // UP-42_T7-Ergaenzung: der Lesefall je Quelle. Eine gefuellte Episode-Quittung gilt fuer jede
        // Spur derselben Sprache in derselben Folge — bei allen vier Upload-Quellen ueber denselben
        // Pfad (SourceStore.TrackMarkAt -> MarkOf -> Mark.IsClosed).
        var perSourceDir = new TempDir("receipt-read-per-source");
        try
        {
            using (var psDb = new Jellyfin.Plugin.SubScribe.Data.ScribeDbContext(perSourceDir.Path, null))
            {
                var psReg = new Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry(psDb, null, null);
                var jetztPs = DateTime.UtcNow;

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
                    subdlUploadedAt: jetztPs);
                psReg.MarkEmbed(hashSubdl, 1, "IT", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: "it-subdl-b");
                Check("UP-42: SubDL-Quittung schliesst die zweite Spur derselben Sprache",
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
                    tvSubtitlesUploadedAt: jetztPs);
                psReg.MarkEmbed(hashTvst, 1, "IT", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: "it-tvst-b");
                Check("UP-42: tvsubtitles-Quittung schliesst die zweite Spur derselben Sprache",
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
                    moviesubtitlesUploadedAt: jetztPs);
                psReg.MarkEmbed(hashMsub, 1, "IT", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: "it-msub-b");
                Check("UP-42: moviesubtitles-Quittung schliesst die zweite Spur derselben Sprache",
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
                    osUploadedAt: jetztPs);
                psReg.MarkEmbed(hashOs, 1, "IT", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: "it-os-b");
                Check("UP-42: opensubtitles-Quittung schliesst die zweite Spur derselben Sprache",
                    Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMarkAt(
                        psDb, hashOs, Jellyfin.Plugin.SubScribe.Data.SourceStore.OpenSubtitles, "IT", false, 1).IsClosed,
                    "os-track-1");
            }
        }
        finally
        {
            perSourceDir.Dispose();
        }

        // UP-42_T8 / UP-42: die Quittung entsteht im Moment des Uploads und ist im selben Lauf lesbar.
        var uploadSource1223 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var okBlock1223 = Substring(uploadSource1223, "case { Ok: true }:", "case { SkippedItem: true }:");
        Check(
            "UP-42: nach dem erfolgreichen Upload wird die Quittung sofort geflusht",
            okBlock1223.Contains("Registry.Flush();", StringComparison.Ordinal)
            && okBlock1223.Contains("UP-42", StringComparison.Ordinal),
            "der Flush steht nicht im Erfolgszweig");

        // --- UP-41_T3: Lauf-Gedaechtnis je Item — gleicher Text innerhalb eines Items wird nur einmal hochgeladen
        var uploadSource1224 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var itemLoopStart1224 = uploadSource1224.IndexOf("for (int itemIndex = 0; itemIndex < items.Count; itemIndex++)", StringComparison.Ordinal);
        var itemClear1224 = itemLoopStart1224 >= 0
            ? uploadSource1224.IndexOf("_itemGedaechtnis.Clear();", itemLoopStart1224, StringComparison.Ordinal)
            : -1;
        Check("UP-41: das Item-Gedaechtnis wird am Anfang jedes Items geleert",
            itemLoopStart1224 >= 0
            && itemClear1224 > itemLoopStart1224
            && uploadSource1224.Contains("private readonly Dictionary<string, (Configuration.SubtitleProvider? Source, string? SourceId, DateTime At)> _itemGedaechtnis", StringComparison.Ordinal),
            "das Gedaechtnis ist nicht item-lokal");

        var phase2Hash1224 = uploadSource1224.IndexOf("string contentHash = ContentHashRegistry.ComputeHash(cand.Srt);", StringComparison.Ordinal);
        var skipMemory1224 = phase2Hash1224 >= 0
            ? uploadSource1224.IndexOf("TrySkipByItemMemory(", phase2Hash1224, StringComparison.Ordinal)
            : -1;
        Check("UP-41: vor dem Senden wird der Content-Hash gegen das Item-Gedaechtnis geprüft",
            phase2Hash1224 >= 0
            && skipMemory1224 > phase2Hash1224
            && uploadSource1224.Contains("[Sub Scribe] SKIP {File} [{Lang}] — duplicate-content within this item, receipt copied from earlier track (UP-41)", StringComparison.Ordinal),
            "die Prüfung steht nicht vor dem Senden");

        var okBlock1224 = Substring(uploadSource1224, "case { Ok: true }:", "case { SkippedItem: true }:");
        var acceptedBlock1224 = Substring(uploadSource1224, "if (result.SourceAccepted && result.Source is { } angenommeneQuelle)", "[Sub Scribe] ACCEPTED {File} [{Lang}] — {Source} took the attempt without naming an id");
        Check("UP-41: ein akzeptierter Content-Hash landet im Item-Gedaechtnis",
            okBlock1224.Contains("RememberItemMemory(", StringComparison.Ordinal)
            && acceptedBlock1224.Contains("RememberItemMemory(", StringComparison.Ordinal),
            "der Hash wird nicht in beiden Annahmepfaden gemerkt");

        Check("UP-41: das Gedaechtnis unterscheidet nicht nach Sprache oder HI — es merkt nur den Content-Hash, so bleiben HI-Varianten getrennt",
            !uploadSource1224.Contains("_itemGedaechtnis[contentHash + lang]", StringComparison.Ordinal)
            && !uploadSource1224.Contains("_itemGedaechtnis.TryGetValue(contentHash + lang", StringComparison.Ordinal)
            && !uploadSource1224.Contains("_itemGedaechtnis[contentHash + (cand.HearingImpaired", StringComparison.Ordinal),
            "der Hash-Schluessel mischt Sprache oder HI ein");

        // --- UP-43_T2: SelfEcho wird zur geschlossenen Spur — Quittung der haltenden Quelle kopieren
        var uploadSource1225 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs"));
        var registrySource1225 = ReadText(Path.Combine(root2, "Jellyfin.Plugin.SubdlSync/Registry/ContentHashRegistry.cs"));

        Check("UP-43: UploadPipeline schliesst SelfEcho-Positionen durch Kopiieren der haltenden Quittung",
            uploadSource1225.Contains("private void SchliesseSelfEchoPosition(", StringComparison.Ordinal)
            && uploadSource1225.Contains("Registry.HoldingSourceAndMark(", StringComparison.Ordinal)
            && uploadSource1225.Contains("SubtitleStatus.Uploaded", StringComparison.Ordinal),
            "die Hilfsmethode fehlt oder kopiert nicht als Uploaded");

        Check("UP-43: die SelfEcho-Schreibstellen schreiben kein Rejected/SelfEcho mehr",
            (uploadSource1225.Split("SchliesseSelfEchoPosition(").Length - 1) >= 3
            && !uploadSource1225.Contains("SubtitleStatus.Rejected, reason: RejectReason.SelfEcho", StringComparison.Ordinal),
            "es gibt noch direkte SelfEcho-Ablehnungen");

        Check("UP-43: ContentHashRegistry liefert Quelle und Mark des Paares fuer das Kopieren",
            registrySource1225.Contains("public (SubtitleProvider? Provider, Mark Mark) HoldingSourceAndMark(", StringComparison.Ordinal)
            && registrySource1225.Contains("SourceStore.TrackMarkAt", StringComparison.Ordinal)
            && registrySource1225.Contains("subPos ?? SourceStore.SidecarPosition", StringComparison.Ordinal)
            && registrySource1225.Contains("SourceStore.TrackMark", StringComparison.Ordinal)
            && registrySource1225.Contains("return (provider, candidate)", StringComparison.Ordinal),
            "HoldingSourceAndMark fehlt oder liest nicht Position und Paar");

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

                // Spur 0: bei SubDL hochgeladen — der Beleg fuer das Paar.
                var jetztSe = DateTime.UtcNow;
                seReg.MarkEmbed(hashSe, 0, "ES", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: "es-selfecho-a",
                    subdlUploadId: "own:subdl:20261229T130000Z:dddddddd",
                    subdlUploadedAt: jetztSe);

                // Spur 1: altes SelfEcho-Verdict. Es muss stehen bleiben, weil SubDL das Paar haelt.
                seReg.MarkEmbed(hashSe, 1, "ES", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Rejected,
                    reason: Jellyfin.Plugin.SubScribe.Data.RejectReason.SelfEcho);
                int removedSelfEcho = seReg.ClearVerdictsWithoutEvidence();
                var spur1 = seDb.Tracks.FindOneWhere(x => x.MediaHash == hashSe && x.SubPos == 1);
                Check("UP-43: SelfEcho-Zeile bleibt stehen, wenn eine Quelle das Paar haelt",
                    removedSelfEcho == 0 && spur1 != null,
                    $"ClearVerdictsWithoutEvidence entfernte {removedSelfEcho} Zeilen");

                // Spur 2: DuplicateContent ohne Herkunft — muss weiter fallen.
                seReg.MarkEmbed(hashSe, 2, "FRA", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Rejected,
                    reason: Jellyfin.Plugin.SubScribe.Data.RejectReason.DuplicateContent);
                int removedDup = seReg.ClearVerdictsWithoutEvidence();
                var spur2 = seDb.Tracks.FindOneWhere(x => x.MediaHash == hashSe && x.SubPos == 2);
                Check("UP-43: DuplicateContent ohne Herkunft wird weiter entfernt",
                    removedDup == 1 && spur2 == null,
                    $"DuplicateContent-Zeile wurde nicht entfernt (removed={removedDup})");

                // Spur 3: das simuliert den neuen SelfEcho-Pfad — Quittung kopieren und als Uploaded schliessen.
                var (halter, marke) = seReg.HoldingSourceAndMark(hashSe, "ES", false, true, 3);
                string? copiedId = string.IsNullOrWhiteSpace(marke.UploadId) ? marke.SourceId : marke.UploadId;
                seReg.MarkEmbed(hashSe, 3, "ES", false,
                    Jellyfin.Plugin.SubScribe.Data.SubtitleStatus.Uploaded,
                    contentHash: "es-selfecho-b",
                    subdlUploadId: copiedId,
                    subdlUploadedAt: marke.ClosedAt);
                Check("UP-43: kopierte Quittung schliesst die SelfEcho-Position",
                    Jellyfin.Plugin.SubScribe.Data.SourceStore.TrackMarkAt(
                        seDb, hashSe, Jellyfin.Plugin.SubScribe.Data.SourceStore.Subdl, "ES", false, 3).IsClosed,
                    "die kopierte Quittung hat die Position nicht geschlossen");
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
                var offenMsubLc = lcReg.OpenPositionsFor(hashLc, SubtitleProvider.MovieSubtitles, new[] { 0 });
                var offenTvstLc = lcReg.OpenPositionsFor(hashLc, SubtitleProvider.TvSubtitles, new[] { 0 });
                Check("UP-40: ladder spent writes the title lock into the store and closes every position for that source",
                    closedInStore && offenMsubLc.Count == 0 && offenTvstLc.Count == 1,
                    $"closedInStore={closedInStore}, msub={offenMsubLc.Count}, tvst={offenTvstLc.Count}");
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
            Console.WriteLine($">>> ENDPUNKTE: {_failures} von {_checks} Pruefungen fehlgeschlagen");
            return 1;
        }

        Console.WriteLine($">>> ENDPUNKTE OK: {_checks} Pruefungen bestanden");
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

    /// <summary>Liest eine Datei in einem nicht-async Helfer — CA1849 prueft nur den async-Pfad.</summary>
    private static string ReadText(string path) => File.ReadAllText(path);

    // LG-23: minimaler Jellyfin-Stub, um den Database-Console-Controller ohne Server zu fuettern.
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

    /// <summary>Speichert synchron aus einem nicht-async Helfer — CA1849 prueft nur den async-Pfad.</summary>
    private static void SaveNow(Jellyfin.Plugin.SubScribe.Data.ScribeSqliteContext ctx) => ctx.SaveChanges();

    /// <summary>Oeffnet einen ZIP-Eintrag im nicht-async Helfer (dieselbe CA1849-Regel).</summary>
    private static System.IO.Stream OpenForRead(this System.IO.Compression.ZipArchiveEntry entry) => entry.Open();

    /// <summary>Schreibt in einen Strom im nicht-async Helfer.</summary>
    private static void WriteAll(System.IO.Stream stream, byte[] bytes) => stream.Write(bytes, 0, bytes.Length);

    /// <summary>TM-15: laeuft der Aufruf in eine Ausnahme? (Fuer die Grenzen von BuildAddShow.)</summary>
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
    /// TM-15: die Seiten von tvsubtitles.net, die die Aufloesung braucht — die Serienliste unter
    /// <c>/add.html</c> und das Anlege-Formular unter <c>/add-tvshow1.php</c>. Die Liste ist
    /// veraenderlich, damit "erst anlegen, dann erneut suchen" wirklich geprueft wird und nicht nur
    /// behauptet. Die Zaehler sind der Beweis fuer "kein Netzzugriff" bzw. "genau einmal angelegt".
    /// </summary>
    private sealed class TvstSiteHandler : HttpMessageHandler
    {
        private readonly List<(int Id, string Name)> _shows = new();

        public TvstSiteHandler(int id, string name) => _shows.Add((id, name));

        /// <summary>GETs auf die Serienliste.</summary>
        public int Gets { get; private set; }

        /// <summary>POSTs auf das Anlege-Formular.</summary>
        public int Posts { get; private set; }

        /// <summary>POSTs auf das Upload-Formular.</summary>
        public int Uploads { get; private set; }

        /// <summary>Der Rumpf der letzten Anlage.</summary>
        public string? LastBody { get; private set; }

        /// <summary>Der Rumpf des letzten Uploads.</summary>
        public string? LastUploadBody { get; private set; }

        /// <summary>Antwortet die Seite auf die Anlage mit diesem Status?</summary>
        public int PostStatus { get; set; } = 200;

        /// <summary>Wird die Serie nach erfolgreicher Anlage in die Liste aufgenommen?</summary>
        public (int Id, string Name)? AddAfterPost { get; set; }

        /// <summary>SR-27: der Zeitraum, den die Seitensuche neben den Namen schreibt — die Seitensuche
        /// ist der einzige Ort, an dem die Seite ein Jahr nennt.</summary>
        public string SearchYearRange { get; set; } = "(2009-2018)";

        /// <summary>Antwortet die Seite ohne Auswahlfeld (unparsbare/leere Liste)?</summary>
        public bool EmptyList { get; set; }

        /// <summary>Die Anfragen in ihrer Reihenfolge — "GET", "POST" (Anlage) oder "UPLOAD".</summary>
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

                // TM-16: so antwortet die Seite wirklich (gemessen 16.11.2026) — 302 auf
                // /add-tvshow.php?done=yes, leerer Rumpf, keine Id. Der Stub muss das spiegeln,
                // sonst prueft die Suite eine Antwort, die es nicht gibt.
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
                // TM-16: die Seitensuche — Treffer sind Links /tvshow-<id>.html mit Zeitraum daneben.
                // TM-26: hinter qs= steht jetzt noch &client=<tag> — der Wert endet am naechsten &.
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

    /// <summary>TM-15: eine feste JSON-Antwort fuer den TMDb-Serien-Datensatz.</summary>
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
    /// TM-05 (31.12.2026): TMDb-Fixture fuer den laufzeitbasierten ID-Test. Liefert zwei Film-Treffer
    /// mit unterschiedlicher Laufzeit oder einen Treffer ohne runtime, je nach URL.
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
                    Content = new StringContent("{\"id\":1567606,\"imdb_id\":\"tt00000002\"}", Encoding.UTF8, "application/json"),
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
                    $"{{\"id\":0,\"imdb_id\":\"{imdb}\",\"runtime\":{runtime}}}",
                    Encoding.UTF8,
                    "application/json"),
            });

        private static Task<HttpResponseMessage> SeriesJson(string imdb, int episodeRuntime) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $"{{\"id\":0,\"imdb_id\":\"{imdb}\",\"episode_run_time\":[{episodeRuntime}]}}",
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
    /// TM-07 (31.12.2026): TMDb-Fixture fuer das Rueckholen der IMDb-Id. Das Detail-Endpoint
    /// liefert fuer die Serie keine imdb_id, /external_ids dagegen schon — genau der Fall, der
    /// die 431 geloeschten Episoden-IMDb-Ids verursacht hat.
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
                        "{\"imdb_id\":\"tt36885662\"}",
                        Encoding.UTF8,
                        "application/json"),
                });
            }

            if (url.Contains("/tv/291084", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"id\":291084,\"imdb_id\":null}",
                        Encoding.UTF8,
                        "application/json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    /// <summary>
    /// TM-07 (31.12.2026): TMDb-Fixture fuer das Cache-Verhalten. Der erste Durchlauf liefert
    /// fuer beide Endpunkte keine imdb_id; weil leere Antworten nicht gecacht werden, holt der
    /// zweite Durchlauf frisch und bekommt die IMDb-Id.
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
                        "{\"imdb_id\":null}",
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
                        $"{{\"id\":291085,\"imdb_id\":{imdb}}}",
                        Encoding.UTF8,
                        "application/json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    /// <summary>TM-14: liest die Spaltenliste einer Tabelle — die Gegenprobe zur Migration.</summary>
    private static HashSet<string> Spalten(string dbFile, string table)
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

    /// <summary>TM-14: ein Wegwerf-Verzeichnis, das sich selbst wieder wegraeumt.</summary>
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
                // liegen gebliebene Datei: kein Grund, die Suite rot zu machen
            }
        }
    }

    /// <summary>
    /// TM-14: die Seiten von moviesubtitles.org, die der Endpunkt braucht — die Suche (zwei Filme,
    /// „Arena" 1984 und „Arena: Part One" 2021) und die Filmseite mit drei Eintraegen (zwei englische,
    /// ein deutscher). Der Handler zaehlt jede Anfrage, damit „ein Abruf je Quelle und Sprache" messbar
    /// ist statt behauptet.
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
                // Die Suchliste: das Jahr steht im Linktext, die Seite schreibt den Artikel hinter den
                // Komma ("Arena" hat keinen).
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
                    Content = new StringContent(FilmSeite, Encoding.UTF8, "text/html"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static readonly string FilmSeite =
            "<html><body>"
            + "<h2>Arena: Part One (2021)</h2>"
            + "<p class=\"description\"><img src=\"images/flags/en.gif\"> 3 subtitles, 12 downloads</p>"
            + Eintrag("5001", "en", "WEB-DL", "GROUPA")
            + Eintrag("5002", "en", "BluRay", "GROUPB")
            + Eintrag("5003", "de", "WEB-DL", "GROUPC")
            + "<span style=\"color:#666666\"><b>English  subtitles:</b></span>"
            + "<span style=\"color:#666666\"><b>German  subtitles:</b></span>"
            + "</body></html>";

        private static string Eintrag(string id, string lang, string rip, string release) =>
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
            // TM-26: der Client haengt client=<tag> an jede Anfrage — der Fixture-Name bleibt der Pfad.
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
                // : die Staffelseite nennt je Folge ihre eigene Seite. Die Attrappe hat nur EINE
                // davon (2x24 → 31911); jede andere Folge bekommt 404 — so wie eine Seite, die es nicht
                // gibt. Vorher antwortete sie auf JEDE Folge mit derselben Seite.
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
/// RS-06: ein Handler, der nie antwortet — die per-Versuch-Cts läuft in den Timeout.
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
/// RS-06: wirft für die ersten N Aufrufe HttpRequestException mit dem gegebenen Status, liefert danach OK.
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
/// RS-06: wirft bei bereits angefordertem Stopp, ohne den Zähler zu erhöhen.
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
/// TM-21: ein Handler, der zaehlt, wie oft die Kette wirklich hinausgeht — und der ohne Netz antwortet.
/// </summary>
internal sealed class CountingInnerHandler : HttpMessageHandler
{
    /// <summary>Gets how many requests reached the network.</summary>
    public int Calls { get; private set; }

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        var antwort = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("{\"id\":1416}", System.Text.Encoding.UTF8, "application/json"),
            RequestMessage = request
        };
        return Task.FromResult(antwort);
    }
}
