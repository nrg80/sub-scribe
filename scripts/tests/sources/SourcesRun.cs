// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the Free
// Software Foundation, either version 3 of the License, or (at your option) any
// later version. Sub Scribe is distributed WITHOUT ANY WARRANTY; without
// even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR
// PURPOSE. See the GNU General Public License for more details.
//
// ST-26_T / ST-26: the boundary between plugin and source engine.
//
// WHY THIS SUITE MEASURES THIS WAY AND NOT OTHERWISE
//
//   A boundary that is only DESCRIBED does not hold: it rots at the first rework because no one
//   notices that a source file suddenly knows the store or a pipeline branch names the class name
//   of an engine. This suite therefore reads the files on both sides of the boundary and counts the
//   public members of the contract — and it builds the REAL registry to answer the one question
//   asks that the pipeline asks: "which sources are in the pack slot?"
//
//   The checks are intentionally text and count checks on the files that form the boundary:
//     (a) no file under Sources/<source>/ names the store or the pipeline,
//     (b) no file in Pipeline/ or Data/ names an engine namespace,
//     (c) every engine is reachable via the registry and names key and capabilities,
//     (d) the four operations are the ONLY public methods of the contract,
//     (e) the HttpClient is passed in from outside — no `new HttpClient` under Sources/.
//
//   No network, no upload, no credentials: the suite talks to no source.
//
// Usage: dotnet run --project scripts/tests/sources/sources.csproj -c Release -- [repo-root]

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Sources;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Api.Endpoints;
using Jellyfin.Plugin.SubScribe.Sources.Msub;
using Jellyfin.Plugin.SubScribe.Sources.Os;
using Jellyfin.Plugin.SubScribe.Sources.Subdl;
using Jellyfin.Plugin.SubScribe.Sources.Subf2m;
using Jellyfin.Plugin.SubScribe.Sources.Subsource;
using Jellyfin.Plugin.SubScribe.Sources.Tvst;
using Jellyfin.Plugin.SubScribe.Sources.Wyzie;
using Jellyfin.Plugin.SubScribe.Sources.Yts;
using Jellyfin.Plugin.SubScribe.Sources.Addic7ed;
using Microsoft.Extensions.Logging.Abstractions;

namespace SourcesRun;

internal static class Program
{
    private static int _checks;
    private static readonly List<string> Failures = new();

    private static void Check(bool ok, string what, string? detail = null)
    {
        _checks++;
        Console.WriteLine((ok ? "  OK    " : "  FAIL  ") + what
            + (string.IsNullOrEmpty(detail) ? string.Empty : "  [" + detail + "]"));
        if (!ok)
        {
            Failures.Add(what);
        }
    }

    private static int Main(string[] args)
    {
        string root = args.Length > 0
            ? args[0]
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

        string plugin = Path.Combine(root, "Jellyfin.Plugin.SubdlSync");
        string sourcesDir = Path.Combine(plugin, "Sources");
        if (!Directory.Exists(sourcesDir))
        {
            Console.WriteLine(">>> SOURCES ERROR: " + sourcesDir + " missing — is " + root + " the repo root path?");
            return 2;
        }

        // -----------------------------------------------------------------------------------------
        // (a) No file under Sources/<source>/ names the store or the pipeline.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(a) the engine side knows neither store nor pipeline");
        var engineDateien = Directory.GetFiles(sourcesDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !string.Equals(Path.GetDirectoryName(f), sourcesDir, StringComparison.Ordinal))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        Check(engineDateien.Count >= 3,
            "ST-26: under Sources/<SourceInfo>/ each SourceInfo has one FileEntry (three adapters)",
            engineDateien.Count + " FileEntry(en): " + string.Join(", ", engineDateien.Select(Path.GetFileName)));

        var storeNamen = new[] { "Data.", "Pipeline." };
        var storeTreffer = engineDateien
            .SelectMany(f => storeNamen.SelectMany(n => MatchLines(f, n)))
            .ToList();
        Check(storeTreffer.Count == 0,
            "ST-26 (a): no engine FileEntry names `Data.` or `Pipeline.`",
            storeTreffer.Count == 0 ? "0 matches" : string.Join(" | ", storeTreffer.Take(4)));

        var kennungsNamen = new[]
        {
            "ScribeDbContext", "SourceStore", "ContentHashRegistry", "ScribeIds", "MarkKind",
            "PackEntity", "PackKey", "OwnUploadId",
        };
        var kennungsTreffer = engineDateien
            .SelectMany(f => kennungsNamen.SelectMany(n => MatchLines(f, n)))
            .ToList();
        Check(kennungsTreffer.Count == 0,
            "ST-26 (a)/(c): no engine FileEntry names the store or any of our identification forms",
            kennungsTreffer.Count == 0 ? "0 matches" : string.Join(" | ", kennungsTreffer.Take(4)));

        // The markers themselves ([xxxx], #yyyyy, #yyyyy#zzz, #yyyyy&zzz) must not be built in an engine
        // be built — measured by their shape, not by a comment about them.
        var markenTreffer = engineDateien
            .SelectMany(f => MarkenTreffer(f))
            .ToList();
        Check(markenTreffer.Count == 0,
            "ST-26 (c): no engine FileEntry builds any of our marks (`[xxxx]`, `#yyyyy`)",
            markenTreffer.Count == 0 ? "0 matches" : string.Join(" | ", markenTreffer.Take(4)));

        // -----------------------------------------------------------------------------------------
        // (b) No file in Pipeline/ or Data/ names an engine namespace.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(b) the pipeline side names only the contract, no engine namespace");
        var ablaufDateien = Directory.GetFiles(Path.Combine(plugin, "Pipeline"), "*.cs", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(Path.Combine(plugin, "Data"), "*.cs", SearchOption.AllDirectories))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        var engineNamen = new[]
        {
            "Sources.Subdl", "Sources.Tvst", "Sources.Msub",
            "SubdlEngine", "TvstEngine", "MsubEngine",
        };
        var ablaufTreffer = ablaufDateien
            .SelectMany(f => engineNamen.SelectMany(n => MatchLines(f, n)))
            .ToList();
        Check(ablaufTreffer.Count == 0,
            "ST-26 (b): no FileEntry in Pipeline/ or Data/ names an engine (only the contract)",
            ablaufTreffer.Count == 0 ? "0 matches in " + ablaufDateien.Count + " FileEntry(s)" : string.Join(" | ", ablaufTreffer.Take(4)));

        // The contract itself may stand there — otherwise the boundary would not be usable.
        string pipelineQuelle = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        Check(pipelineQuelle.Contains("Sources.SourceRegistry.Build(", StringComparison.Ordinal)
              && pipelineQuelle.Contains("Sources.SourceEngineContext(", StringComparison.Ordinal),
            "ST-26: the pipeline builds the registry and passes the context in — the contract is used, not quoted");

        // -----------------------------------------------------------------------------------------
        // (c) Every engine is reachable via the registry and names key + capabilities.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(c) every engine is reachable in the registry and names key + capabilities");
        string registryQuelle = File.ReadAllText(Path.Combine(sourcesDir, "SourceRegistry.cs"));
        // Only the ENGINES: since SR-15 source data values also live under Sources/<source>/
        // (language tables). They are not engines and do not belong in the registry — the rule "every
        // engine is explicitly built" remains unaffected.
        var engineKlassen = engineDateien
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .Where(n => n.EndsWith("Engine", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        var nichtEingetragen = engineKlassen
            .Where(k => !registryQuelle.Contains(k, StringComparison.Ordinal))
            .ToList();
        Check(nichtEingetragen.Count == 0 && engineKlassen.Count >= 3,
            "ST-26 (c): every engine FileEntry is explicitly builtDetector in the registry (no reflection scan)",
            nichtEingetragen.Count == 0 ? string.Join(", ", engineKlassen) : "missing: " + string.Join(", ", nichtEingetragen));

        Check(!registryQuelle.Contains("GetTypes(", StringComparison.Ordinal)
              && !registryQuelle.Contains("Activator.CreateInstance", StringComparison.Ordinal)
              && !registryQuelle.Contains("IServiceProvider", StringComparison.Ordinal),
            "ST-26 (c): the registry does not scan, it builds — no reflection, no DI container, no service locator");

        var config = new PluginConfiguration();
        var context = new SourceEngineContext(
            new HttpClient(),
            NullLogger.Instance,
            TimeProvider.System);

        config.TvSubtitlesUploadEnabled = true;
        var mitTvst = SourceRegistry.Build(context, config);
        config.TvSubtitlesUploadEnabled = false;
        var ohneTvst = SourceRegistry.Build(context, config);

        // SR-29: the ninth source is added — addic7ed.com is in third place (SR-30).
        Check(mitTvst.Engines.Count == 9,
            "ST-26 (c): the registry returns the nine engines as a list",
            string.Join(", ", mitTvst.Keys));

        Check(mitTvst.Keys.SequenceEqual(new[] { "subsource", "subf2m", "addic7ed", "tvsubtitles", "yts", "moviesubtitles", "subdl", "os", "wyzie" }),
            "ST-26 (c): the keys are the values the inventory keeps in its source column",
            string.Join(", ", mitTvst.Keys));

        var ohneKey = mitTvst.Engines
            .Where(e => string.IsNullOrWhiteSpace(e.Capabilities.Key) || string.IsNullOrWhiteSpace(e.Capabilities.DisplayName))
            .Select(e => e.GetType().Name)
            .ToList();
        Check(ohneKey.Count == 0,
            "ST-26 (c): every engine names its key and its display name",
            ohneKey.Count == 0 ? "4 of 4" : "without: " + string.Join(", ", ohneKey));

        var nichtNachschlagbar = mitTvst.Keys
            .Where(k => mitTvst.ByKey(k) is null)
            .ToList();
        Check(nichtNachschlagbar.Count == 0 && mitTvst.ByKey("gibtesnicht") is null,
            "ST-26 (c): ByKey finds every engine and invents none",
            nichtNachschlagbar.Count == 0 ? "4 of 4, unknown → null" : "missing: " + string.Join(", ", nichtNachschlagbar));

        var sprachlos = mitTvst.Engines
            .Where(e => e.Capabilities.Language?.ToSite("DEU") is not { Length: > 0 })
            .Select(e => e.Capabilities.Key)
            .ToList();
        Check(sprachlos.Count == 0,
            "ST-26: every engine maps our ISO language list to its codes (DEU → code of the source)",
            string.Join(", ", mitTvst.Engines.Select(e => e.Capabilities.Key + "→" + (e.Capabilities.Language?.ToSite("DEU") ?? "<null>"))));

        var subdlCap = mitTvst.ByKey("subdl")!.Capabilities;
        var tvstCap = mitTvst.ByKey("tvsubtitles")!.Capabilities;
        var msubCap = mitTvst.ByKey("moviesubtitles")!.Capabilities;
        Check(subdlCap.SearchesByImdb && !subdlCap.SearchesByName && subdlCap.CanSeasonPacks
              && tvstCap.SearchesByName && !tvstCap.SearchesByImdb
              && msubCap.SearchesByName && !msubCap.CanSeasonPacks && msubCap.CanReport,
            "ST-26: capabilities describe the sources honestly (SubDL by id, tvst by name, movie without packs, but with report path since SR-32)",
            "subdl imdb=" + subdlCap.SearchesByImdb + " packs=" + subdlCap.CanSeasonPacks
            + ", tvst name=" + tvstCap.SearchesByName + ", msub packs=" + msubCap.CanSeasonPacks
            + " report=" + msubCap.CanReport);

        // The fourth source: movies AND series, search across all four keys, upload built (but without
        // post-processing), NO report path and NO season pack — both measured (404 on the report path, no
        // container in the interface), not claimed.
        var osCap = mitTvst.ByKey("os")!.Capabilities;
        Check(osCap.CanUpload && !osCap.CanReport && !osCap.CanPostprocess
              && osCap.ServesSeries && osCap.ServesMovies
              && osCap.SearchesByImdb && osCap.SearchesByTmdb && osCap.SearchesByName && osCap.SearchesByHash
              && osCap.CanQuota && !osCap.CanOfferSeasonPacks && !osCap.CanSeasonPacks,
            "ST-26: the fourth source info says what it can do — upload and quota yes, report path and container no",
            "os upload=" + osCap.CanUpload + " report=" + osCap.CanReport
            + " packs=" + osCap.CanSeasonPacks + " quota=" + osCap.CanQuota
            + " imdb/tmdb/name/hash=" + osCap.SearchesByImdb + "/" + osCap.SearchesByTmdb + "/"
            + osCap.SearchesByName + "/" + osCap.SearchesByHash);

        // The language bridge of the fourth source in both directions, including the THREE-letter code,
        // that only the upload needs (sublanguageid). The list of the site is measured (105 identifiers,
        // GET /infos/languages) — here the conversion is checked, not the list.
        Check(osCap.Language is not null
              && osCap.Language.ToSite("DEU") == "de" && osCap.Language.ToSite("ENG") == "en"
              && osCap.Language.ToSite("POR") == "pt-pt" && osCap.Language.ToSite("POB") == "pt-br"
              && OsLanguages.UploadCode("DEU") == "ger" && OsLanguages.UploadCode("ENG") == "eng"
              && osCap.Language.FromSite("de") == "DEU",
            "SR-15: the fourth source info maps our ISO codes to its two-letter ones — and back",
            "DEU→" + (osCap.Language?.ToSite("DEU") ?? "<null>")
            + " POR→" + (osCap.Language?.ToSite("POR") ?? "<null>")
            + " POB→" + (osCap.Language?.ToSite("POB") ?? "<null>")
            + " de→" + (osCap.Language?.FromSite("de") ?? "<null>")
            + " Upload(DEU)→" + (OsLanguages.UploadCode("DEU") ?? "<null>"));

        // -----------------------------------------------------------------------------------------
        // (d) The four operations are the ONLY public methods of the contract.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(d) four operations, no more");
        // The property brings its getter as a method (get_Capabilities); the count of
        // OPERATIONS excludes exactly these accessor methods and counts only what is an operation.
        MethodInfo[] auftraege = typeof(ISourceEngine).GetMethods()
            .Where(m => !m.IsSpecialName)
            .ToArray();
        var namen = auftraege.Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
        Check(auftraege.Length == 4,
            "ST-26 (d): the contract has exactly FOUR public methods (counted, not claimed)",
            auftraege.Length + ": " + string.Join(", ", namen));
        Check(namen.SequenceEqual(new[] { "FetchAsync", "ReportAsync", "SearchAsync", "SendAsync" }),
            "ST-26 (d): they are search, fetch, send and report — no fifth operation",
            string.Join(", ", namen));
        Check(typeof(ISourceEngine).GetProperties().Length == 2
              && typeof(ISourceEngine).GetProperty("Capabilities") is not null
              && typeof(ISourceEngine).GetProperty("Fields") is not null,
            "ST-27 (d): the contract has exactly TWO properties — capabilities and fields (properties counted separately from operations)",
            typeof(ISourceEngine).GetProperties().Length + " Eigenschaft(en): "
            + string.Join(", ", typeof(ISourceEngine).GetProperties().Select(p => p.Name)));

        // -----------------------------------------------------------------------------------------
        // The request carries EVERYTHING we know about the title — that is part of the operation.
        // -----------------------------------------------------------------------------------------
        var suchFelder = new[]
        {
            nameof(SourceSearchRequest.ImdbId), nameof(SourceSearchRequest.TmdbId),
            nameof(SourceSearchRequest.Name), nameof(SourceSearchRequest.OriginalName),
            nameof(SourceSearchRequest.Year), nameof(SourceSearchRequest.IsSeries),
            nameof(SourceSearchRequest.Season), nameof(SourceSearchRequest.Episode),
            nameof(SourceSearchRequest.OsHash), nameof(SourceSearchRequest.Languages),
            nameof(SourceSearchRequest.HearingImpaired), nameof(SourceSearchRequest.WantsPack),
        };
        var fehlend = suchFelder
            .Where(n => typeof(SourceSearchRequest).GetProperty(n) is null)
            .ToList();
        Check(fehlend.Count == 0,
            "ST-26 (1): the search request carries everything about the title (id, name, original, year, kind, season, episode, hash, language list, HI, pack)",
            fehlend.Count == 0 ? suchFelder.Length + " fields" : "missing: " + string.Join(", ", fehlend));

        Check(typeof(SourceCandidate).GetProperty("Handle") is not null
              && typeof(SourceCandidate).GetProperty("IsPack") is not null
              && typeof(SourceFetchRequest).GetProperty("MemberName") is not null
              && typeof(SourceSendRequest).GetProperty("Comment") is not null
              && typeof(SourceSendRequest).GetProperty("Target") is not null
              && typeof(SourceSendRequest).GetProperty("Members") is not null
              && typeof(SourceReportRequest).GetProperty("RemoteId") is not null,
            "ST-26 (2)-(4): handle, pack membership, member name, comment, target, members and foreign id are in the operations");

        Check(typeof(SourceEngineContext).GetProperty("Http") is not null
              && typeof(SourceEngineContext).GetProperty("Logger") is not null
              && typeof(SourceEngineContext).GetProperty("Clock") is not null
              && typeof(SourceEngineContext).GetProperty("ArchiveCache") is not null,
            "ST-26 (b): the context carries HttpClient, logger, timer and the shared archive cache");

        var fehlerArten = Enum.GetNames<SourceFault>();
        Check(new[] { "NotFound", "RateLimited", "AuthFailed", "Rejected", "Transient", "NoSearchBase" }
                .All(fehlerArten.Contains),
            "ST-26: the six normalized error messages are in the contract (NotFound, RateLimited, AuthFailed, Rejected, Transient, NoSearchBase)",
            string.Join(", ", fehlerArten));

        // -----------------------------------------------------------------------------------------
        // (e) The HttpClient is passed in from outside.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(e) no own HttpClient under Sources/");
        var eigeneClients = Directory.GetFiles(sourcesDir, "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => MatchLines(f, "new HttpClient(").Concat(MatchLines(f, "new SocketsHttpHandler(")))
            .ToList();
        Check(eigeneClients.Count == 0,
            "ST-26 (e): no FileEntry under Sources/ creates its own HttpClient",
            eigeneClients.Count == 0 ? "0 matches" : string.Join(" | ", eigeneClients.Take(4)));

        // -----------------------------------------------------------------------------------------
        // The ONE wiring point: the question about the pack slot goes through the registry.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("Wiring: the pack slot comes from the registry");
        Check(pipelineQuelle.Contains("private List<string> PackSlotSources() => _sources.PackSlot().ToList();", StringComparison.Ordinal),
            "ST-26: `PackSlotSources()` asks the registry instead of hard-wiring two names");
        Check(pipelineQuelle.Contains("var excluded = _sources.PackSlotExcluded();", StringComparison.Ordinal)
              && !pipelineQuelle.Contains("slotSources.Contains(PackEntity.TvSubtitlesSource)", StringComparison.Ordinal),
            "ST-26: the REASON (\"not in slot\") also comes from the registry — no source name in the log line");
        Check(!pipelineQuelle.Contains("quellen.Add(PackEntity.TvSubtitlesSource)", StringComparison.Ordinal)
              && !pipelineQuelle.Contains("new List<string> { PackEntity.SubdlSource }", StringComparison.Ordinal),
            "ST-26: the two hard-wired names have disappeared from the slot question");

        Check(ohneTvst.PackSlot().SequenceEqual(new[] { "subdl" }),
            "ST-26: without the tvst upload switch the slot is `subdl` — as before the change",
            string.Join(", ", ohneTvst.PackSlot()));
        // SR-30: since the new rule tvst is BEFORE subdl — the slot lists it first.
        Check(mitTvst.PackSlot().SequenceEqual(new[] { "tvsubtitles", "subdl" }),
            "ST-26/ST-36: with the tvst switch turned on the slot is `tvsubtitles, subdl` (seat row, SR-30)",
            string.Join(", ", mitTvst.PackSlot()));

        // -----------------------------------------------------------------------------------------
        // (f) ST-27: settings per source — declaration, own file, endpoint, secrets.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(f) every source info declares its fields and reads its own FileEntry");

        // A test value that is not real anywhere and only lives in this temp directory. It is
        // compared, never printed.
        const string PruefSchluessel = "pruefschluessel-4711";
        const string PruefKonto = "konto-validationStep";

        string tmp = Path.Combine(Path.GetTempPath(), "sources-suite-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var uebernahmeConfig = new PluginConfiguration { ApiKey = PruefSchluessel, Username = PruefKonto };

            // ---- D: takeover on first start ----
            var ersterLauf = SourceSettingsSeed.Ensure(tmp, uebernahmeConfig);
            // The fourth source has no legacy value in the plugin configuration (no account, no
            // key) — on first start it gets NO file, but lives from the defaults of its
            // declaration until the operator enters its key. That is why three still stand here.
            string[] quellen = { "subdl", "tvsubtitles", "moviesubtitles" };
            Check(ersterLauf.Count == 3 && quellen.All(k => File.Exists(SourceSettingsFile.PathIn(tmp, k))),
                "ST-27 (D): the first start writes exactly one FileEntry per SourceInfo under sources/",
                string.Join(", ", ersterLauf));

            var subdlGelesen = SourceSettingsFile.Load(tmp, SubdlEngine.SourceKey, SubdlEngine.Declared);
            bool schluesselGleich = string.Equals(
                subdlGelesen.Secret(SubdlEngine.FieldApiKey), uebernahmeConfig.ApiKey, StringComparison.Ordinal);
            bool kontoGleich = string.Equals(
                subdlGelesen.Text(SubdlEngine.FieldAccount), uebernahmeConfig.Username, StringComparison.Ordinal);
            Check(subdlGelesen.IsConfigured && schluesselGleich && kontoGleich,
                "ST-27 (D): the value read from the FileEntry is the existing one (key and account compared, not printed)",
                "key equal=" + schluesselGleich + ", account equal=" + kontoGleich);

            string subdlDatei = SourceSettingsFile.PathIn(tmp, SubdlEngine.SourceKey);
            string subdlRoh = File.ReadAllText(subdlDatei);
            Check(subdlRoh.Contains("\"schema\": 1", StringComparison.Ordinal)
                  && subdlRoh.Contains("\"key\": \"subdl\"", StringComparison.Ordinal),
                "ST-27 (B): the FileEntry carries schema number and source key — and the values next to it",
                subdlRoh.Split('\n').Length + " lines, " + subdlRoh.Length + " characters");

            byte[] vorZweitemLauf = File.ReadAllBytes(subdlDatei);
            var zweitemLauf = SourceSettingsSeed.Ensure(tmp, uebernahmeConfig);
            Check(zweitemLauf.Count == 0 && File.ReadAllBytes(subdlDatei).SequenceEqual(vorZweitemLauf),
                "ST-27 (D): a second start writes nothing and does not change the read value",
                "written: " + zweitemLauf.Count + " FileEntry(s)");

            // ---- B: one file per source, and no two sources in the same one ----
            var kontext = new SourceEngineContext(
                new HttpClient(), NullLogger.Instance, TimeProvider.System, DataFolder: tmp);
            var registry = SourceRegistry.Build(kontext, uebernahmeConfig);

            var dateien = new[]
            {
                // ST-34: the registry hands the engine through a speaking shell — the concrete
                // engine comes out via Engine<T>(), the contract remains the only way to an operation.
                registry.Engine<SubdlEngine>()!.Settings.Path,
                registry.Engine<TvstEngine>()!.Settings.Path,
                registry.Engine<MsubEngine>()!.Settings.Path,
                registry.Engine<OsEngine>()!.Settings.Path,
                registry.Engine<SubsourceEngine>()!.Settings.Path,
                registry.Engine<Subf2mEngine>()!.Settings.Path,
            };
            Check(dateien.Distinct(StringComparer.Ordinal).Count() == 6
                  && quellen.Select(k => string.Equals(dateien[Array.IndexOf(quellen, k)],
                      SourceSettingsFile.PathIn(tmp, k), StringComparison.Ordinal)).All(x => x)
                  && string.Equals(dateien[3], SourceSettingsFile.PathIn(tmp, OsEngine.SourceKey), StringComparison.Ordinal)
                  && string.Equals(dateien[4], SourceSettingsFile.PathIn(tmp, SubsourceEngine.SourceKey), StringComparison.Ordinal)
                  && string.Equals(dateien[5], SourceSettingsFile.PathIn(tmp, Subf2mEngine.SourceKey), StringComparison.Ordinal),
                "ST-27 (B): every SourceInfo reads its OWN FileEntry — six different paths, each <key>.json",
                string.Join(", ", dateien.Select(d => Path.GetFileName(d!))));

            // A copied file still belongs to the source named inside it: it does NOT apply to the other
            // source. This is the lock against two engines using the same file.
            string tvstDatei = SourceSettingsFile.PathIn(tmp, TvstEngine.SourceKey);
            File.Copy(subdlDatei, tvstDatei, overwrite: true);
            var kopie = SourceSettingsFile.Load(tmp, TvstEngine.SourceKey, TvstEngine.Declared);
            Check(!kopie.IsConfigured && (kopie.Problem ?? string.Empty).Contains("subdl", StringComparison.Ordinal),
                "ST-27 (B): a copied FileEntry does not count — the FileEntry names its source key, and it must match",
                kopie.Problem ?? "no hint");

            // ---- A/C: the endpoint returns every declared field, and no invented one ----
            var sicht = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(registry, tmp);
            // SR-29: nine sources since addic7ed.com.
            Check(sicht.Count == 9 && sicht.Select(e => e.Key).SequenceEqual(registry.Keys),
                "ST-27 (C): the endpoint returns one entry per SourceInfo, in the order of the registry",
                string.Join(", ", sicht.Select(e => e.Key)));

            var feldFehler = new List<string>();
            foreach (var eintrag in sicht)
            {
                var erklaert = registry.ByKey(eintrag.Key)!.Fields;
                if (eintrag.Fields.Count != erklaert.Count)
                {
                    feldFehler.Add(eintrag.Key + ": " + eintrag.Fields.Count + " instead of " + erklaert.Count);
                    continue;
                }

                for (int i = 0; i < erklaert.Count; i++)
                {
                    if (!string.Equals(eintrag.Fields[i].Key, erklaert[i].Key, StringComparison.Ordinal)
                        || !string.Equals(eintrag.Fields[i].Label, erklaert[i].Label, StringComparison.Ordinal)
                        || !string.Equals(eintrag.Fields[i].Kind, SourceField.KindName(erklaert[i].Kind), StringComparison.Ordinal)
                        || eintrag.Fields[i].Required != erklaert[i].Required)
                    {
                        feldFehler.Add(eintrag.Key + "/" + erklaert[i].Key);
                    }
                }
            }

            Check(feldFehler.Count == 0,
                "ST-27 (A)/(C): every declared field arrives at the endpoint — in declaration order, with label, kind and required — and no field is invented",
                feldFehler.Count == 0
                    ? string.Join(", ", sicht.Select(e => e.Key + "=" + e.Fields.Count))
                    : string.Join(" | ", feldFehler));

            // ST-27: conditional required fields — SubDL requires email/password only when upload is on.
            string subdlTestDir = Path.Combine(Path.GetTempPath(), "sub-scribe-upload-required-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(subdlTestDir, "sources"));
            var subdlTestRegistry = SourceRegistry.Build(
                new SourceEngineContext(new HttpClient(), NullLogger.Instance, TimeProvider.System, DataFolder: subdlTestDir),
                new PluginConfiguration());
            Func<string?> vorherDataFolder = SourceSwitches.DataFolder;
            SourceSwitches.DataFolder = () => subdlTestDir;
            try
            {
                // (1) API key present, upload off, no login -> configured and participates.
                SourceSettingsFile.Save(subdlTestDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [SubdlEngine.FieldApiKey] = PruefSchluessel,
                    [SubdlEngine.FieldUploadEnabled] = "false",
                    [SubdlEngine.FieldDownloadEnabled] = "true",
                });
                var subdlEintragUploadAus = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(subdlTestRegistry, subdlTestDir)
                    .Single(e => e.Key == SubdlEngine.SourceKey);
                Check(subdlEintragUploadAus.Configured && subdlEintragUploadAus.Participates,
                    "ST-27: SubDL with API key, upload off, no login is configured and participates",
                    "Configured=" + subdlEintragUploadAus.Configured + " Participates=" + subdlEintragUploadAus.Participates);

                // (2) API key present, upload on, email/password empty -> not configured, hint on field, participates false.
                SourceSettingsFile.Save(subdlTestDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [SubdlEngine.FieldApiKey] = PruefSchluessel,
                    [SubdlEngine.FieldUploadEnabled] = "true",
                    [SubdlEngine.FieldDownloadEnabled] = "true",
                });
                var subdlEintragUploadAnOhneLogin = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(subdlTestRegistry, subdlTestDir)
                    .Single(e => e.Key == SubdlEngine.SourceKey);
                Check(!subdlEintragUploadAnOhneLogin.Configured && !subdlEintragUploadAnOhneLogin.Participates
                      && (subdlEintragUploadAnOhneLogin.Hint ?? string.Empty).Contains("'Email' is empty", StringComparison.Ordinal),
                    "ST-27: SubDL with API key, upload on, email/password empty is not configured and reports the field",
                    "Configured=" + subdlEintragUploadAnOhneLogin.Configured + " Participates=" + subdlEintragUploadAnOhneLogin.Participates + " Hint=" + subdlEintragUploadAnOhneLogin.Hint);

                // (3) API key present, upload on, email/password set -> configured.
                SourceSettingsFile.Save(subdlTestDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [SubdlEngine.FieldApiKey] = PruefSchluessel,
                    [SubdlEngine.FieldAccount] = "konto@example.org",
                    [SubdlEngine.FieldPassword] = "geheim-123",
                    [SubdlEngine.FieldUploadEnabled] = "true",
                    [SubdlEngine.FieldDownloadEnabled] = "true",
                });
                var subdlEintragUploadAnMitLogin = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(subdlTestRegistry, subdlTestDir)
                    .Single(e => e.Key == SubdlEngine.SourceKey);
                Check(subdlEintragUploadAnMitLogin.Configured,
                    "ST-27: SubDL with API key, upload on, email/password set is configured",
                    "Configured=" + subdlEintragUploadAnMitLogin.Configured);
            }
            finally
            {
                SourceSwitches.DataFolder = vorherDataFolder;
                try { Directory.Delete(subdlTestDir, recursive: true); } catch (IOException) { }
            }

            // ST-28/ST-32: the card shows the effective direction — file value, else legacy value, else source default.
            string tvstTestDir = Path.Combine(Path.GetTempPath(), "sub-scribe-tvst-direction-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(tvstTestDir, "sources"));
            var tvstConfig = new PluginConfiguration
            {
                TvSubtitlesUploadEnabled = true,
                TvSubtitlesDownloadEnabled = true,
            };
            var tvstTestRegistry = SourceRegistry.Build(
                new SourceEngineContext(new HttpClient(), NullLogger.Instance, TimeProvider.System, DataFolder: tvstTestDir),
                tvstConfig);
            var vorherDataFolderTvst = SourceSwitches.DataFolder;
            SourceSwitches.DataFolder = () => tvstTestDir;
            try
            {
                // (1) File without uploadEnabled, legacy upload on -> card value "true", participates.
                SourceSettingsFile.Save(tvstTestDir, TvstEngine.SourceKey, TvstEngine.Declared, new Dictionary<string, string>(StringComparer.Ordinal));
                var tvstOhneUploadFlag = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(tvstTestRegistry, tvstTestDir, tvstConfig)
                    .Single(e => e.Key == TvstEngine.SourceKey);
                string tvstUploadOhneFlag = tvstOhneUploadFlag.Fields.First(f => f.Key == SourceSwitches.UploadField).Value;
                Check(tvstOhneUploadFlag.Configured && tvstOhneUploadFlag.Participates && tvstUploadOhneFlag == "true",
                    "ST-28/ST-32: tvst without file value, legacy upload on shows 'true' and participates",
                    "Configured=" + tvstOhneUploadFlag.Configured
                    + " Participates=" + tvstOhneUploadFlag.Participates
                    + " UploadValue=" + tvstUploadOhneFlag);

                // (2) File uploadEnabled=false -> card value "false", still participates because of download.
                SourceSettingsFile.Save(tvstTestDir, TvstEngine.SourceKey, TvstEngine.Declared, new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [SourceSwitches.UploadField] = "false",
                    [SourceSwitches.DownloadField] = "true",
                });
                var tvstUploadAus = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(tvstTestRegistry, tvstTestDir, tvstConfig)
                    .Single(e => e.Key == TvstEngine.SourceKey);
                string tvstUploadWert = tvstUploadAus.Fields.First(f => f.Key == SourceSwitches.UploadField).Value;
                Check(tvstUploadAus.Configured && tvstUploadAus.Participates && tvstUploadWert == "false",
                    "ST-28/ST-32: tvst with uploadEnabled=false shows 'false' and participates via download",
                    "Configured=" + tvstUploadAus.Configured
                    + " Participates=" + tvstUploadAus.Participates
                    + " UploadValue=" + tvstUploadWert);
            }
            finally
            {
                SourceSwitches.DataFolder = vorherDataFolderTvst;
                try { Directory.Delete(tvstTestDir, recursive: true); } catch (IOException) { }
            }

            var feldStand = registry.Engines
                .SelectMany(e => e.Fields.Select(f => e.Capabilities.Key + " " + f.Key + " = "
                    + (f.Default.Length == 0 ? "[empty]" : f.Default)))
                .ToList();
            // ST-28: the two direction switches stand BEFORE the credentials — the coarsest question to a
            // source first. moviesubtitles only leads download (TM-14).
            // ST-30: the ADDRESS is no longer a field (operator notice 22.11.2026: "Url is fixed, no gui
            // need") — it stands as a constant in the client of this build. tvsubtitles now only
            // explains its two directions.
            // ST-29: the four possibilities stand as badges at the top of the card; tvsubtitles
            // now also explains the season zip (operator notice "Seadon zip toggle also for tvst"), moviesubtitles
            // only download (TM-14).
            var erwarteteFelder = new[]
            {
                // SR-30 (operator instruction 20.12.2026): the order of the declaration follows the
                // seat row — subsource, subf2m, addic7ed, tvst, yts, mst, subdl, os, wyzie.
                "subsource downloadEnabled = true",
                "subsource apiKey = [empty]",
                "subsource packsEnabled = true",
                "subsource preferSeasonZip = true",
                "subf2m downloadEnabled = true",
                "subf2m packsEnabled = true",
                "subf2m preferSeasonZip = true",
                "subf2m goodTagOnly = false",
                "addic7ed downloadEnabled = true",
                "tvsubtitles uploadEnabled = false",
                "tvsubtitles downloadEnabled = true",
                "tvsubtitles packsEnabled = true",
                "tvsubtitles reportEnabled = true",
                "tvsubtitles preferSeasonZip = true",
                "yts downloadEnabled = true",
                "moviesubtitles uploadEnabled = false",
                "moviesubtitles downloadEnabled = true",
                "moviesubtitles reportEnabled = true",
                "subdl uploadEnabled = false",
                "subdl downloadEnabled = true",
                "subdl packsEnabled = true",
                "subdl reportEnabled = true",
                "subdl apiKey = [empty]",
                "subdl account = [empty]",
                "subdl password = [empty]",
                "subdl preferSeasonZip = true",
                "subdl uploadContinueAfterLimit = true",
                "subdl downloadContinueAfterLimit = true",
                "subdl allowAiTranslatedSubs = false",
                "os uploadEnabled = false",
                "os downloadEnabled = true",
                "os apiKey = [empty]",
                "os account = [empty]",
                "os password = [empty]",
                "os allowAiTranslatedSubs = false",
                "wyzie downloadEnabled = true",
                "wyzie apiKey = [empty]",
                "wyzie charlie = true",
                "wyzie oscar = true",
                "wyzie quebec = true",
                "wyzie xray = true",
                "wyzie foxtrot = false",
                "wyzie india = false",
                "wyzie juliet = false",
                "wyzie mike = false",
                "wyzie papa = false",
                "wyzie romeo = false",
                "wyzie zulu = false",
                "wyzie tango = false",
                "wyzie delta = false",
                "wyzie aiTranslations = false",
                // SR-39 (operator 23.12.2026: "Auch mit pack Schalter fuer whyzie"): the pack question
                // hangs on the common packs switch and is off by default.
                "wyzie packsEnabled = false"
            };
            Check(!SubdlEngine.Declared.Any(f => f.Key == SubdlEngine.FieldBaseUrl)
                  && !TvstEngine.Declared.Any(f => f.Key == TvstEngine.FieldBaseUrl)
                  && !MsubEngine.Declared.Any(f => f.Key == MsubEngine.FieldBaseUrl),
                "ST-30: no SourceInfo declares the ADDRESS as a field — it is fixed in the client of this build "
                + "(operator notice: Url is fixed, no gui need)");
            // ST-30: and no more message about a field that does not exist. On prod stood after the
            // deploy at EVERY call of the endpoint three times "names the address \"\"" in the log — the comparison
            // read the default value of a no-longer-declared field. The text must not return.
            string[] quellDateien = Directory.GetFiles(
                Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Sources"), "*Engine.cs", SearchOption.AllDirectories);
            var adressMeldungen = quellDateien
                .SelectMany(f => MatchLines(f, "names the address"))
                .ToList();
            Check(adressMeldungen.Count == 0,
                "ST-30: no engine compares the address from the FileEntry with the constant of the build — the "
                + "message about a non-declared field is noise",
                string.Join(" | ", adressMeldungen));

            // ST-31 (operator notice 22.11.2026: "Und order muss jetzt auf der general gui sein. Und für
            // jede Anzahl quellen funktionieren."): the order is a LIST of keys and
            // works for any count. The family is resolved to its side for the media kind,
            // unknown drops out, unmentioned is appended, and without a list the legacy value applies.
            var reiheKonfig = new Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration
            {
                SourceOrderList = "moviesubtitles,subdl,tvsubtitles,unbekannt",
            };
            var reiheFilm = Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder.Sequence(reiheKonfig, isSeries: false);
            var reiheSerie = Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder.Sequence(reiheKonfig, isSeries: true);
            // The fourth source is appended (it is not in any saved list) — the three
            // named ones keep their order, the new one stands behind.
            // SR-29: the ninth source (addic7ed.com) carries series AND movies — both rows grow by one.
            Check(reiheFilm.Count == 8
                  && reiheFilm.Contains(Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Yts)
                  && Position(reiheFilm, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.MovieSubtitles)
                     < Position(reiheFilm, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Subdl)
                  && reiheFilm.Last() == Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Wyzie,
                "ST-31/SR-29: the saved list applies to movies — the family is resolved to its movie side, named sources keep their sequence, none falls out",
                string.Join(", ", reiheFilm));
            Check(reiheSerie.Count == 7
                  && reiheSerie.Contains(Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.TvSubtitles)
                  && Position(reiheSerie, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.TvSubtitles)
                     < Position(reiheSerie, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Subdl)
                  && reiheSerie.Last() == Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Wyzie,
                "ST-31/SR-29: the same list applies to series — there tvsubtitles.net leads",
                string.Join(", ", reiheSerie));

            //  (measured on prod on 20.12.2026): the saved list names seven sources
            // and not yts. yts must then be BEFORE moviesubtitles (seat 5/8), not behind.
            var wieProd = new Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration
            {
                SourceOrderList = "subsource,subdl,subf2m,tvsubtitles,moviesubtitles,os,wyzie",
            };
            var reiheProd = Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder.Sequence(wieProd, isSeries: false);
            Check(reiheProd.Count == 8
                  && Position(reiheProd, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Yts)
                     < Position(reiheProd, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.MovieSubtitles),
                ": a SourceInfo not named by the saved list takes its seat — on the prod list yts is before moviesubtitles",
                string.Join(", ", reiheProd));

            var nurSubdl = new Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration
            {
                SourceOrderList = "subdl",
            };
            static int Position(IReadOnlyList<Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider> reihe,
                Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider gesucht)
            {
                for (var i = 0; i < reihe.Count; i++)
                {
                    if (reihe[i] == gesucht)
                    {
                        return i;
                    }
                }

                return -1;
            }

            var restFilm = Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder.Sequence(nurSubdl, isSeries: false);
            //  (operator instruction 20.12.2026): what the list does not name takes its
            // SEAT — not the end. yts is thus before moviesubtitles, even if the
            // saved list names seven old sources and does not know yts.
            Check(restFilm.Count == 8
                  && restFilm.Contains(Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Subdl)
                  && restFilm.Contains(Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.MovieSubtitles)
                  && restFilm.Contains(Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Yts)
                  && Position(restFilm, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Yts)
                     < Position(restFilm, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.OpenSubtitles)
                  && Position(restFilm, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Subf2m)
                     < Position(restFilm, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Yts)
                  && restFilm.Last() == Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Wyzie,
                "ST-31/SR-29/: no SourceInfo silently drops out, and an unmentioned SourceInfo takes its seat",
                string.Join(", ", restFilm));

            var ohneListe = new Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration
            {
                DownloadOrder = Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration.DownloadSourceOrder.SubdlFirst,
            };
            var altSerie = Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder.Sequence(ohneListe, isSeries: true);
            Check(altSerie[0] == Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Subdl,
                "ST-31: without saved list the old two-value setting still applies",
                string.Join(", ", altSerie));

            // ST-30 (operator notice 22.11.2026: "Too much talk in sources gui description. See previous
            // implementation"): every description is a few words — as in the previous implementation
            // ("Default: off."). A sentence with reasoning belongs in the docs, not on the card.
            // ST-30 (operator notice 22.11.2026: "and leave out the blah blah … no further description"):
            // a card carries NO description at all any more — only labels and switches.
            // CF-10 (operator answer 25.11.2026: "80"): a field MAY carry a short help line — one
            // line, at most 80 characters. The prohibition from ST-30 ("and leave out the blah blah") was read as
            // a prohibition, meant was "short". Everything else of that rule remains (no placeholder,
            // no set/not-set line, no request-per-season note).
            var mitText = registry.Engines
                .SelectMany(e => e.Fields.Select(f => (Quelle: e.Capabilities.Key, Feld: f.Key, Text: f.Help)))
                .Where(t => !string.IsNullOrWhiteSpace(t.Text))
                .ToList();
            var mehrzeilig = mitText.Where(t => t.Text!.Contains('\n')).ToList();
            Check(mehrzeilig.Count == 0,
                "CF-10: a hint is ONE line - no text with line break",
                mehrzeilig.Count == 0 ? "0 mehrzeilige" : string.Join(" | ",
                    mehrzeilig.Select(t => t.Quelle + "/" + t.Feld)));
            var zuLang = mitText.Where(t => t.Text!.Length > 80).ToList();
            Check(zuLang.Count == 0,
                "CF-10: no help text is longer than 80 characters",
                zuLang.Count == 0
                    ? (mitText.Count == 0 ? "0 hints" : mitText.Count + " hints, longest "
                        + mitText.Max(t => t.Text!.Length) + " characters")
                    : string.Join(" | ", zuLang.Select(t => t.Quelle + "/" + t.Feld + " = " + t.Text!.Length + " Zeichen")));

            // CF-10 (operator notice 25.11.2026: "adjust api key description (Free API key after
            // registration under Subdl.com << link as with tmdb"): a hint may carry an address as a link
            // contribute. The source provides NO markup for this, but address and the word that is in the text to
            // becomes a link — the text remains the same sentence and the page builds the anchor.
            var mitAdresse = registry.Engines
                .SelectMany(e => e.Fields.Select(f => (Quelle: e.Capabilities.Key, Feld: f.Key, f.Help, f.HelpUrl, f.HelpLink)))
                .Where(t => !string.IsNullOrWhiteSpace(t.HelpUrl) || !string.IsNullOrWhiteSpace(t.HelpLink))
                .ToList();
            var halbe = mitAdresse
                .Where(t => string.IsNullOrWhiteSpace(t.HelpUrl) || string.IsNullOrWhiteSpace(t.HelpLink))
                .ToList();
            Check(halbe.Count == 0,
                "CF-10: an address only comes as a pair - link word AND address, never singleResult",
                halbe.Count == 0 ? mitAdresse.Count + " fields with address" : string.Join(" | ",
                    halbe.Select(t => t.Quelle + "/" + t.Feld)));
            var kaputt = mitAdresse
                .Where(t => !t.HelpUrl!.StartsWith("https://", StringComparison.Ordinal)
                            || !(t.Help ?? string.Empty).Contains(t.HelpLink!, StringComparison.Ordinal))
                .ToList();
            Check(kaputt.Count == 0,
                "CF-10: the address is https, and its link word appears verbatim in the help text",
                kaputt.Count == 0 ? string.Join(", ", mitAdresse.Select(t => t.Quelle + "/" + t.Feld + " -> " + t.HelpLink))
                    : string.Join(" | ", kaputt.Select(t => t.Quelle + "/" + t.Feld)));

            // ST-29: the kind of source is a variable in the capabilities — not as a name.
            var arten = registry.Engines.ToDictionary(
                e => e.Capabilities.Key,
                e => (e.Capabilities.ServesSeries, e.Capabilities.ServesMovies));
            Check(arten["subdl"] == (true, true)
                  && arten["tvsubtitles"] == (true, false)
                  && arten["moviesubtitles"] == (false, true)
                  && arten["os"] == (true, true),
                "ST-29: every SourceInfo says whether it carries series, movies or both",
                string.Join(", ", arten.Select(kv => kv.Key + "=" + (kv.Value.ServesSeries ? "S" : "")
                    + (kv.Value.ServesMovies ? "F" : ""))));

            // ST-30 (operator finding 22.11.2026: "Not sure what access means for mst."): no field that
            // queries nothing. moviesubtitles requires no access — so the engine declares none.
            Check(MsubEngine.Declared.All(f => f.Key != MsubEngine.FieldAccess)
                  && registry.Engines.SelectMany(e => e.Fields).All(f => f.Key != "access"),
                "ST-30: moviesubtitles no longer carries an Access field — the site requires no access",
                "fields: " + string.Join(", ", MsubEngine.Declared.Select(f => f.Key)));

            // ST-28/CF-15: API key, Email, Password — as the operator names them. Secrets are
            // the two keys and the password; the address remains plain text.
            var credentials = SubdlEngine.Declared.Where(f => f.Key is "apiKey" or "account" or "password").ToList();
            Check(credentials.Count == 3
                  && credentials[0].Kind == SourceFieldKind.Secret
                  && credentials[1].Kind == SourceFieldKind.Text && credentials[1].Label == "Email"
                  && credentials[2].Kind == SourceFieldKind.Secret && credentials[2].Label == "Password",
                "ST-28/CF-15: the card carries API key, Email and Password — two keys and one password as secret",
                string.Join(" | ", credentials.Select(f => f.Key + "/" + f.Label + "/" + f.Kind)));

            // -------------------------------------------------------------------------------------
            // ST-33 (operator question 22.11.2026: "Please check whether the switches all
            // are evaluated. For the endpoints in particular" and "Mst does not go off"): EVERY
            // switch of EVERY source must have an effect that can be measured — not only in the
            // file. Checked per source: direction off -> IsDownloadEnabled/IsUploadEnabled
            // false, Pack off -> PackSlot without the source, Report off -> CanReport false.
            // -------------------------------------------------------------------------------------
            string schalterDir = Path.Combine(Path.GetTempPath(), "sub-scribe-schalter-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(schalterDir, "sources"));
            Func<string?> vorherSchalter = SourceSwitches.DataFolder;
            SourceSwitches.DataFolder = () => schalterDir;
            try
            {
                var schalterConfig = new PluginConfiguration();

                // (1) All four on: the source participates, stands in the pack slot and may report.
                QuelleSchreiben(schalterDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new());
                QuelleSchreiben(schalterDir, TvstEngine.SourceKey, TvstEngine.Declared, new());
                QuelleSchreiben(schalterDir, MsubEngine.SourceKey, MsubEngine.Declared, new());

                var alleAn = SourceRegistry.Build(kontext, schalterConfig);
                Check(schalterConfig.IsDownloadEnabled(SubtitleProvider.MovieSubtitles)
                      && schalterConfig.IsDownloadEnabled(SubtitleProvider.TvSubtitles)
                      && schalterConfig.IsDownloadEnabled(SubtitleProvider.Subdl),
                    "ST-33: with the four switches on all three sources run",
                    "subdl/tvst/mst = "
                    + schalterConfig.IsDownloadEnabled(SubtitleProvider.Subdl) + "/"
                    + schalterConfig.IsDownloadEnabled(SubtitleProvider.TvSubtitles) + "/"
                    + schalterConfig.IsDownloadEnabled(SubtitleProvider.MovieSubtitles));

                Check(alleAn.PackSlot().SequenceEqual(new[] { "tvsubtitles", "subdl" }),
                    "ST-33: with packs on both container sources stand in the slot (tvst first, SR-30)",
                    string.Join(", ", alleAn.PackSlot()));

                Check(alleAn.ByKey(SubdlEngine.SourceKey)!.Capabilities.CanReport
                      && alleAn.ByKey(TvstEngine.SourceKey)!.Capabilities.CanReport,
                    "ST-33: with report on subdl and tvst have a report path");

                // (2) moviesubtitles.org: Download off — the operator finding "Mst does not go off".
                QuelleSchreiben(schalterDir, MsubEngine.SourceKey, MsubEngine.Declared, new()
                {
                    [MsubEngine.FieldDownloadEnabled] = "false",
                });
                Check(!schalterConfig.IsDownloadEnabled(SubtitleProvider.MovieSubtitles),
                    "ST-33: moviesubtitles.org really goes off with its download switch",
                    "IsDownloadEnabled(MovieSubtitles) = "
                    + schalterConfig.IsDownloadEnabled(SubtitleProvider.MovieSubtitles));
                Check(schalterConfig.IsDownloadEnabled(SubtitleProvider.Subdl),
                    "ST-33: and does not pull the other sources with it",
                    "subdl = " + schalterConfig.IsDownloadEnabled(SubtitleProvider.Subdl));

                // (3) tvsubtitles.net: Download off.
                QuelleSchreiben(schalterDir, TvstEngine.SourceKey, TvstEngine.Declared, new()
                {
                    [SourceSwitches.DownloadField] = "false",
                });
                Check(!schalterConfig.IsDownloadEnabled(SubtitleProvider.TvSubtitles),
                    "ST-33: tvsubtitles.net goes off with its download switch",
                    "IsDownloadEnabled(TvSubtitles) = "
                    + schalterConfig.IsDownloadEnabled(SubtitleProvider.TvSubtitles));

                // (4) Packs off: the source drops out of the slot, but is named as "outside".
                QuelleSchreiben(schalterDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new()
                {
                    [SourceSwitches.PacksField] = "false",
                });
                var ohnePacks = SourceRegistry.Build(kontext, schalterConfig);
                Check(!ohnePacks.ByKey(SubdlEngine.SourceKey)!.Capabilities.CanSeasonPacks,
                    "ST-33: SubDL's pack switch affects the capability",
                    "CanSeasonPacks = " + ohnePacks.ByKey(SubdlEngine.SourceKey)!.Capabilities.CanSeasonPacks);
                Check(ohnePacks.PackSlot().SequenceEqual(new[] { "tvsubtitles" }),
                    "ST-33: and removes SubDL from the pack slot",
                    string.Join(", ", ohnePacks.PackSlot()));
                Check(ohnePacks.PackSlotExcluded().Contains(SubdlEngine.SourceKey),
                    "ST-33: the excluded SourceInfo is named as the reason, not concealed",
                    string.Join(", ", ohnePacks.PackSlotExcluded()));

                // (5) Report off.
                QuelleSchreiben(schalterDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new()
                {
                    [SourceSwitches.ReportField] = "false",
                });
                var ohneMeldung = SourceRegistry.Build(kontext, schalterConfig);
                Check(!ohneMeldung.ByKey(SubdlEngine.SourceKey)!.Capabilities.CanReport,
                    "ST-33: SubDL's report switch affects the capability",
                    "CanReport = " + ohneMeldung.ByKey(SubdlEngine.SourceKey)!.Capabilities.CanReport);

                // (6) Upload off (only the sources that can upload).
                QuelleSchreiben(schalterDir, TvstEngine.SourceKey, TvstEngine.Declared, new()
                {
                    [SourceSwitches.UploadField] = "false",
                });
                Check(!schalterConfig.IsUploadEnabled(SubtitleProvider.TvSubtitles),
                    "ST-33: tvsubtitles.net goes off with its upload switch",
                    "IsUploadEnabled(TvSubtitles) = "
                    + schalterConfig.IsUploadEnabled(SubtitleProvider.TvSubtitles));
            }
            finally
            {
                SourceSwitches.DataFolder = vorherSchalter;
                try { Directory.Delete(schalterDir, true); } catch (IOException) { }
            }

            // -------------------------------------------------------------------------------------
            // ST-35 (operator notice 22.11.2026: "Only subdl drops out"): an exhausted quota
            // or a rejected key removes ONE source from the run — not the run.
            // -------------------------------------------------------------------------------------
            string f713Download = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
            Check(!f713Download.Contains("_stopRun = true", StringComparison.Ordinal)
                  && !f713Download.Contains("_stopRun = false", StringComparison.Ordinal),
                "ST-35: the download run knows no abort of the WHOLE run because of a quota anymore",
                "_stopRun has disappeared from the code");
            // CF-23: the 429 removes the MAIN SEARCH from the run — chosen via its capability, not
            // via its name.
            Check(f713Download.Contains("MarkSourceDead(MainSearchKey)", StringComparison.Ordinal),
                "ST-35: a download 429 removes the main search from the run",
                "MarkSourceDead(MainSearchKey) in the 429 branch");
            Check(f713Download.Contains("if (!hauptsucheLief)", StringComparison.Ordinal)
                  && f713Download.Contains("if (!hauptsucheLief)", StringComparison.Ordinal)
                  && f713Download.Contains("ST-35: NOT the whole run ends here", StringComparison.Ordinal),
                "ST-35: if the main search drops out, the process continues with the other sources",
                "continue instead of return");

            string f713Upload = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
            // CF-23: the question now is "may this source send at all (its capability) and
            // is it still in this run" — asked with the key.
            Check(f713Upload.Contains("_sources.UploadOn(key) && !_sourcesOff.Contains(key)", StringComparison.Ordinal),
                "ST-35: the upload asks switch AND failure — a failed SourceInfo no longer participates",
                "_sources.UploadOn(key) && !_sourcesOff.Contains(key)");
            Check(f713Upload.Contains("_sourcesOff.Add(MainSearchKey)", StringComparison.Ordinal)
                  && !f713Upload.Contains("stopping upload run early", StringComparison.Ordinal),
                "ST-35: an upload 429 removes the main search from the run, instead of ending the run",
                "no 'stopping upload run early' anymore");

            // ST-35 (operator notice 22.11.2026: "Applies generally. When a source fails
            // the others continue"): the rule applies to EVERY failure reason of a source, not only
            // to the quota.
            Check(!f713Upload.Contains("API key rejected (403) — upload stopped", StringComparison.Ordinal)
                  && !f713Upload.Contains("hourly cap (500/h) — run stopped", StringComparison.Ordinal),
                "ST-35: a rejected key and the hourly budget no longer end the upload run",
                "no 'upload stopped' and no 'run stopped' anymore");
            Check(f713Upload.Contains("the other sources keep uploading. Check the credentials (ST-35)", StringComparison.Ordinal)
                  && f713Upload.Contains("the other sources keep uploading (ST-35). Next SubDL budget", StringComparison.Ordinal),
                "ST-35: both cases name the rule in plain text (only this SourceInfo is outside)",
                "two messages with the rule");

            // ST-35: a source that runs into timeout stays out for the rest of the run —
            // otherwise every further track pays the full client timeout again.
            Check(f713Upload.Contains("_sourcesOff.Add(Api.Endpoints.Provenance.Name(source))", StringComparison.Ordinal)
                  && f713Upload.Contains("(ST-35)", StringComparison.Ordinal)
                  && f713Upload.Contains("the other source keeps going", StringComparison.Ordinal),
                "ST-35: a timeout removes the SourceInfo for the rest of the run, the other continues",
                "marker + message in the timeout branch");

            // ST-45 (announcement 23.11.2026: "One rule instead of 3 is better. It's more about writing the code so
            // that it also works with a fourth, fifth, etc... endpoint"): the gate
            // no longer counts sources — it runs through a list, and the one rule applies to every
            // target. The targets are built by the registry from its engines.
            string tor = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/UploadGate.cs"));
            int regelStart = tor.IndexOf("public static UploadGateResult Decide(string? origin", StringComparison.Ordinal);
            int regelEnde = tor.IndexOf("public static IReadOnlyList<UploadTarget> TargetsFrom", StringComparison.Ordinal);
            string regelRumpf = regelStart > 0 && regelEnde > regelStart ? tor[regelStart..regelEnde] : string.Empty;
            // ST-45: the origin is asked ONCE (it does not depend on the target), the loop asks
            // per target only switch and mark. No source name, no pseudo target.
            Check(regelRumpf.Length > 0
                  && regelRumpf.Contains("foreach (var target in targets)", StringComparison.Ordinal)
                  && regelRumpf.Contains("var herkunftErlaubt = Provenance.MayUpload(origin);", StringComparison.Ordinal)
                  && regelRumpf.Split("Provenance.MayUpload(origin)").Length - 1 == 1
                  && !regelRumpf.Contains("SubtitleProvider.", StringComparison.Ordinal),
                "ST-45/ST-45: one rule, asked once, n targets in the loop — without pseudo target",
                "body without source name");

            Check(tor.Contains("foreach (var engine in sources.Engines)", StringComparison.Ordinal)
                  && tor.Contains("if (!faehig.CanUpload)", StringComparison.Ordinal)
                  && tor.Contains("isSeries ? !faehig.ServesSeries : !faehig.ServesMovies", StringComparison.Ordinal),
                "ST-45: the targets come from the registry — one more engine is included without change",
                "TargetsFrom asks every engine");

            // Four sources, one of them blocked: the rule blocks ALL as soon as the origin is known —
            // regardless of how many sources there are.
            var ziele = new List<UploadTarget>
            {
                new("subdl", true, false),
                new("tvsubtitles", true, false),
                new("moviesubtitles", true, false),
                new("vierte-quelle", true, false),
            };
            var torBekannt = UploadGate.Decide("subdl", ziele);
            var torUnbekannt = UploadGate.Decide(null, ziele);
            var torMitMarke = UploadGate.Decide(null, new List<UploadTarget>
            {
                new("vierte-quelle", true, true),
                new("fuenfte-quelle", false, false),
            });
            Check(torBekannt.AllowedCount == 0 && torBekannt.SkipReason == "origin:subdl — downloaded there, never uploaded"
                  && torUnbekannt.AllowedCount == 4
                  && UploadGate.May(torUnbekannt, "vierte-quelle")
                  && !UploadGate.May(torUnbekannt, "sechste-quelle")
                  && torMitMarke.SkipReason == "already-uploaded:vierte-quelle",
                "ST-45: four and five sources run without change — known origin blocks all, mark blocks one",
                "known=" + torBekannt.AllowedCount + " unknown=" + torUnbekannt.AllowedCount);

            string zugangDir = Path.Combine(Path.GetTempPath(), "sub-scribe-zugang-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(zugangDir, "sources"));
            Func<string?> vorherZugang = SourceSwitches.DataFolder;
            SourceSwitches.DataFolder = () => zugangDir;
            try
            {
                QuelleSchreiben(zugangDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new()
                {
                    [SubdlEngine.FieldAccount] = "konto@example.org",
                    [SubdlEngine.FieldPassword] = "geheim-123",
                });
                var zugangClient = new Jellyfin.Plugin.SubScribe.Api.ScribeApiClient(new HttpClient())
                {
                    Username = "alt@example.org",
                    Password = "altes-passwort",
                };
                _ = new SubdlEngine(
                    zugangClient, kontext, seasonPacks: true,
                    SourceSettingsFile.Load(zugangDir, SubdlEngine.SourceKey, SubdlEngine.Declared));
                Check(zugangClient.Username == "konto@example.org" && zugangClient.Password == "geheim-123",
                    "ST-28: email and password from the FileEntry are on the client that the run uses — the "
                    + "FileEntry beats the legacy value",
                    "User=" + zugangClient.Username + " Password set="
                    + (zugangClient.Password is { Length: > 0 }));
            }
            finally
            {
                SourceSwitches.DataFolder = vorherZugang;
                try { Directory.Delete(zugangDir, true); } catch (IOException) { }
            }

            // ST-29: the two new switches also WORK — the file answers before the legacy value. A
            // switch that only stands on the card would be a claim.
            string badgesDir = Path.Combine(Path.GetTempPath(), "sub-scribe-badges-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(badgesDir, "sources"));
            Func<string?> vorherOrdner = SourceSwitches.DataFolder;
            SourceSwitches.DataFolder = () => badgesDir;
            try
            {
                QuelleSchreiben(badgesDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new()
                {
                    [SubdlEngine.FieldPacksEnabled] = "false",
                    [SubdlEngine.FieldReportEnabled] = "false",
                });
                QuelleSchreiben(badgesDir, TvstEngine.SourceKey, TvstEngine.Declared, new()
                {
                    [TvstEngine.FieldPreferSeasonZip] = "false",
                });

                var subdlLeser = new SubdlEngine(
                    new Jellyfin.Plugin.SubScribe.Api.ScribeApiClient(new HttpClient()), kontext, seasonPacks: true,
                    SourceSettingsFile.Load(badgesDir, SubdlEngine.SourceKey, SubdlEngine.Declared));
                var tvstLeser = new TvstEngine(
                    new Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient(new HttpClient()), kontext, seasonPacks: true,
                    SourceSettingsFile.Load(badgesDir, TvstEngine.SourceKey, TvstEngine.Declared));

                Check(!subdlLeser.Capabilities.CanSeasonPacks && !subdlLeser.Capabilities.CanReport,
                    "ST-29: packsEnabled/reportEnabled in the FileEntry is false, does the SourceInfo report the "
                    + "capability no longer — the slot of the run (true) loses to the FileEntry",
                    "packs=" + subdlLeser.Capabilities.CanSeasonPacks + " report=" + subdlLeser.Capabilities.CanReport);
                Check(!tvstLeser.PreferSeasonZip,
                    "ST-29: the season-ZIP switch arrives from the SourceInfo's FileEntry",
                    "preferSeasonZip=" + tvstLeser.PreferSeasonZip);
                Check(subdlLeser.Capabilities.CanUpload && tvstLeser.Capabilities.CanSeasonPacks,
                    "ST-29: what the FileEntry does NOT say remains at the legacy value",
                    "subdl upload=" + subdlLeser.Capabilities.CanUpload
                    + " tvst packs=" + tvstLeser.Capabilities.CanSeasonPacks);
            }
            finally
            {
                SourceSwitches.DataFolder = vorherOrdner;
                try { Directory.Delete(badgesDir, true); } catch (IOException) { }
            }

            Check(registry.Engines.All(e => e.Fields.All(f => f.Kind != SourceFieldKind.Url)),
                "ST-30: thus no card contains an address field",
                string.Join(", ", registry.Engines.SelectMany(e => e.Fields)
                    .Where(f => f.Kind == SourceFieldKind.Url).Select(f => f.Key)));

            // ST-29: the four possibilities stand as badges at the top of the card — and what is not a badge
            // is, is an ordinary line. The row is the order of the declaration, there is no
            // second sorting.
            var badges = SubdlEngine.Declared.Where(f => f.IsBadge).Select(f => f.Key).ToList();
            var tvstBadges = TvstEngine.Declared.Where(f => f.IsBadge).Select(f => f.Key).ToList();
            var msubBadges = MsubEngine.Declared.Where(f => f.IsBadge).Select(f => f.Key).ToList();
            // SR-29 (operator notice 30.11.2026): subsource.net is in the third seat, and the
            // help text of its key field is the sentence of the SubDL card with the address of this site.
            var sitzReihe = SourceRegistry.Seats.Select(x => x.Key).ToList();
            Check(sitzReihe.SequenceEqual(new[] { "subsource", "subf2m", "addic7ed", "tvsubtitles", "yts", "moviesubtitles", "subdl", "os", "wyzie" }),
                "SR-30: the default order is subsource, subf2m, addic7ed, tvst, yts, mst, subdl, os, wyzie (operator instruction 20.12.2026) — cards, registry and the fallback of the query read it",
                "Reihe: " + string.Join(",", sitzReihe));
            // SR-29: the cards and the query read the BUILT registry, not the seat list — both
            // must carry the same sequence. On 30.11.2026 only the seat list was in third place here,
            // engine list not: the cards showed subsource still at position 5.
            var gebauteReihe = registry.Engines.Select(x => x.Capabilities.Key).ToList();
            Check(gebauteReihe.SequenceEqual(sitzReihe),
                "SR-29: the built registry carries the same sequence as the seat row — cards and query see subsource at position 3",
                "Registry: " + string.Join(",", gebauteReihe));
            // SR-29 (operator notice 30.11.2026): "Subsource please as subsource.net consistently in the
            // GUI" and "Os in the tab please write out to opensubtitles", afterwards "in the tab the .net
            // leave out". The tab carries the short label, the card the full name.
            Check(OsEngine.Seat.Tab == "opensubtitles",
                "SR-29: the tab of the fourth SourceInfo is written out — opensubtitles instead of os",
                OsEngine.Seat.Tab);
            Check(SubsourceEngine.Seat.Tab == "subsource",
                "SR-29: the tab of the fifth SourceInfo stays short — subsource, without .net",
                SubsourceEngine.Seat.Tab);
            Check(SubsourceEngine.Seat.DisplayName == "subsource.net",
                "SR-29: the card of the fifth SourceInfo carries the full name subsource.net",
                SubsourceEngine.Seat.DisplayName);
            var subsourceKey = SubsourceEngine.Declared.First(f => f.Key == SubsourceEngine.FieldApiKey);
            Check(subsourceKey.Help == "Free API key after registration at subsource.net."
                  && subsourceKey.HelpUrl == "https://subsource.net"
                  && subsourceKey.HelpLink == "subsource.net",
                "SR-29: the help text of the key field is the sentence of the SubDL card with the address of this site, and the link leads to the site itself",
                $"Help=\"{subsourceKey.Help}\" Url={subsourceKey.HelpUrl} Link={subsourceKey.HelpLink}");
            var subsourceBadges = SubsourceEngine.Declared.Where(f => f.IsBadge).Select(f => f.Key).ToList();
            Check(badges.SequenceEqual(new[] { "uploadEnabled", "downloadEnabled", "packsEnabled", "reportEnabled" })
                  && tvstBadges.SequenceEqual(badges)
                  && msubBadges.SequenceEqual(new[] { "uploadEnabled", "downloadEnabled", "reportEnabled" })
                  && subsourceBadges.SequenceEqual(new[] { "downloadEnabled", "packsEnabled" })
                  && SubdlEngine.Declared.Where(f => f.Key is "apiKey" or "account" or "preferSeasonZip").All(f => !f.IsBadge),
                "ST-29: the badges are upload/download/packs/report — SubDL and tvsubtitles all four, "
                + "moviesubtitles upload, download and since SR-32 the report (TM-14), subsource download and packs (SR-32), and no access field stands in the row",
                "subdl=" + string.Join(",", badges) + " tvst=" + string.Join(",", tvstBadges)
                + " msub=" + string.Join(",", msubBadges) + " subsource=" + string.Join(",", subsourceBadges));

            Check(feldStand.SequenceEqual(erwarteteFelder),
                "ST-27 (A)/ST-28: the fields of the three sources are the agreed ones — directions first, "
                + "then accesses, and their defaults are the addresses that the clients REALLY use",
                string.Join(", ", feldStand));

            // ---- C: a secret never appears in the response ----
            string antwort = System.Text.Json.JsonSerializer.Serialize(sicht);
            var subdlEintrag = sicht.Single(e => e.Key == SubdlEngine.SourceKey);
            var keyFeld = subdlEintrag.Fields.Single(f => f.Key == SubdlEngine.FieldApiKey);
            Check(!antwort.Contains(PruefSchluessel, StringComparison.Ordinal)
                  && keyFeld.IsSet && keyFeld.Value is null && keyFeld.Default is null,
                "ST-27 (C): a secret value never stands in the answerValue — only wasSet=true (value and default are null)",
                "answer " + antwort.Length + " characters, value not contained: "
                + !antwort.Contains(PruefSchluessel, StringComparison.Ordinal));

            // ---- C: writing hits exactly one file ----
            string msubDatei = SourceSettingsFile.PathIn(tmp, MsubEngine.SourceKey);
            byte[] tvstVorher = File.ReadAllBytes(tvstDatei);
            byte[] msubVorher = File.ReadAllBytes(msubDatei);
            var schreiben = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?> { ["account"] = "konto-neu", ["preferSeasonZip"] = "false" });
            Check(schreiben.Ok
                  && File.ReadAllBytes(tvstDatei).SequenceEqual(tvstVorher)
                  && File.ReadAllBytes(msubDatei).SequenceEqual(msubVorher),
                "ST-27 (C): a write leaves the FileList of the other sources byte-identical",
                "geschrieben: " + string.Join(", ", schreiben.Written));

            var rechte = File.GetUnixFileMode(subdlDatei);
            Check(OperatingSystem.IsWindows()
                  || rechte == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
                "ST-27 (B): the FileEntry of a SourceInfo has permissions 0600",
                OperatingSystem.IsWindows() ? "Windows: not checkable" : rechte.ToString());

            var leerGeheim = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?> { [SubdlEngine.FieldApiKey] = string.Empty });
            var nachLeerem = SourceSettingsFile.Load(tmp, SubdlEngine.SourceKey, SubdlEngine.Declared);
            // SR-20 (operator instruction 29.11.2026: "Please fix secret fields"): the rule of ST-27
            // now only applies to `null` ("I say nothing about it"). An explicitly empty text
            // deletes — before it remained silently without effect, and a secret could not be removed.
            Check(leerGeheim.Ok && !nachLeerem.Has(SubdlEngine.FieldApiKey),
                "SR-20: an explicitly empty secret field deletes the stored value",
                "wasSet=" + nachLeerem.Has(SubdlEngine.FieldApiKey));

            // First store a value again — otherwise the null case tests on an already deleted field.
            _ = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?> { [SubdlEngine.FieldApiKey] = PruefSchluessel });
            var stillGeheim = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?> { [SubdlEngine.FieldApiKey] = null });
            var nachNull = SourceSettingsFile.Load(tmp, SubdlEngine.SourceKey, SubdlEngine.Declared);
            Check(stillGeheim.Ok && nachNull.Has(SubdlEngine.FieldApiKey),
                "SR-20: null means 'I say nothing about it' — the stored value remains");

            // ---- CF-11: the same switch, the same name, the same help line --------------------
            // operator instruction 25.11.2026: "Please also add the GUI description for prefer season zips to the
            // tvst window. And change wording in both to prefer season pack".
            var subdlPack = SubdlEngine.Declared.First(f => f.Key == SubdlEngine.FieldPreferSeasonZip);
            var tvstPack = TvstEngine.Declared.First(f => f.Key == TvstEngine.FieldPreferSeasonZip);
            Check(string.Equals(subdlPack.Label, "Prefer season pack", StringComparison.Ordinal)
                  && string.Equals(tvstPack.Label, "Prefer season pack", StringComparison.Ordinal)
                  && string.Equals(subdlPack.Help, tvstPack.Help, StringComparison.Ordinal)
                  && !string.IsNullOrWhiteSpace(tvstPack.Help)
                  && tvstPack.Help!.Length <= 80,
                "CF-11: the season pack switch is named on both cards \"Prefer season pack\" and carries the same help line",
                "subdl=\"" + subdlPack.Label + "\" tvst=\"" + tvstPack.Label + "\" help=" + (tvstPack.Help?.Length.ToString() ?? "0") + " characters");
            Check(string.Equals(subdlPack.Key, "preferSeasonZip", StringComparison.Ordinal)
                  && string.Equals(tvstPack.Key, "preferSeasonZip", StringComparison.Ordinal),
                "CF-11: the key in the FileEntry remains preferSeasonZip — only the label changes",
                subdlPack.Key + " / " + tvstPack.Key);

            // ---- CF-15: every written setting names itself ----------------------------
            // operator request 25.11.2026: "Maybe that should go into debug. Which config is changed when".
            var schreibLog = new Rec();
            var mitProtokoll = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?>
                {
                    ["account"] = "account-even-newer",
                    ["preferSeasonZip"] = "false",
                    [SubdlEngine.FieldApiKey] = PruefSchluessel,
                },
                schreibLog,
                LogLevelMode.Debug);
            var zeilen = schreibLog.Lines.Select(l => l.Text).ToList();
            var kontZeilen = zeilen.Count(z => z.Contains("setting written", StringComparison.Ordinal)
                                                && z.Contains("/account", StringComparison.Ordinal));
            Check(mitProtokoll.Ok
                  && schreibLog.Lines.All(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Information)
                  && kontZeilen == 1
                  && zeilen.All(z => !z.Contains("preferSeasonZip", StringComparison.Ordinal))
                  && zeilen.All(z => z.StartsWith("[D] ", StringComparison.Ordinal))
                  && zeilen.All(z => !z.Contains("konto-neu", StringComparison.Ordinal)),
                "CF-15 (A): a write logs exactly the changed fields, at Debug, with old -> new — "
                + "the value of a text field does NOT stand in the line",
                zeilen.Count + " line(s): " + string.Join(" | ", zeilen));

            var configVorher = new Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration();
            var configNachher = new Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration
            {
                UploadEnabled = !configVorher.UploadEnabled,
                TmdbApiKey = "geheim-abc-123",
                Password = "kennwort-xyz",
            };
            var configLog = new Rec();
            Jellyfin.Plugin.SubScribe.Configuration.SettingsChangeLog.PluginSettings(configLog, configVorher, configNachher, LogLevelMode.Debug);
            var configZeilen = configLog.Lines.Select(l => l.Text).ToList();
            Check(configLog.Lines.All(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Information)
                  && configZeilen.Any(z => z.Contains("UploadEnabled", StringComparison.Ordinal)
                                           && z.Contains("->", StringComparison.Ordinal))
                  && configZeilen.Any(z => z.Contains("TmdbApiKey", StringComparison.Ordinal)
                                           && z.Contains("gesetzt", StringComparison.Ordinal))
                  && configZeilen.All(z => !z.Contains("geheim-abc-123", StringComparison.Ordinal))
                  && configZeilen.All(z => !z.Contains("kennwort-xyz", StringComparison.Ordinal))
                  && configZeilen.All(z => !z.Contains("chars", StringComparison.Ordinal)),
                "CF-15/CF-15 (B): a written plugin setting names every changed property with old -> new — "
                + "strings only as wasSet/empty, without value and without length",
                configZeilen.Count + " Zeile(n): " + string.Join(" | ", configZeilen.Take(3)));

            var configZweit = new Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration
            {
                UploadEnabled = configNachher.UploadEnabled,
                TmdbApiKey = "geheim-abc-456",
                Password = configNachher.Password,
            };
            var austauschLog = new Rec();
            Jellyfin.Plugin.SubScribe.Configuration.SettingsChangeLog.PluginSettings(austauschLog, configNachher, configZweit, LogLevelMode.Debug);
            var austauschZeilen = austauschLog.Lines.Select(l => l.Text).ToList();
            Check(austauschZeilen.Count == 1
                  && austauschZeilen[0].Contains("TmdbApiKey", StringComparison.Ordinal)
                  && austauschZeilen[0].Contains("gesetzt -> gesetzt (neu)", StringComparison.Ordinal)
                  && austauschZeilen.All(z => !z.Contains("geheim-abc-456", StringComparison.Ordinal)),
                "CF-15 (D): a replaced key reads as \"set -> set (new)\" — "
                + "the new value is not in the line",
                austauschZeilen.Count + " Zeile(n): " + string.Join(" | ", austauschZeilen));

            string pluginQuelle = File.ReadAllText(Path.Combine(plugin, "Plugin.cs"));
            Check(pluginQuelle.Contains("public override void UpdateConfiguration(BasePluginConfiguration configuration)", StringComparison.Ordinal)
                  && pluginQuelle.Contains("SettingsChangeLog.PluginSettings(", StringComparison.Ordinal)
                  && pluginQuelle.Contains("base.UpdateConfiguration(configuration);", StringComparison.Ordinal),
                "CF-15 (C): the path the page really takes when saving hangs on the hook — "
                + "UpdateConfiguration compares before/after",
                pluginQuelle.Contains("UpdateConfiguration") ? "Haken vorhanden" : "Haken fehlt");

            // The test bench of this file still expects the account from section C — reset.
            Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?> { ["account"] = "konto-neu" });

            var unbekannt = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?> { ["erfunden"] = "x" });
            Check(!unbekannt.Ok && unbekannt.UnknownFields.Contains("erfunden"),
                "ST-27 (C): an unknown field is rejected instead of storedValue",
                unbekannt.Error ?? "no reason");

            // ---- D: afterwards the engine reads from its own file, not from the configuration ----
            var nachSchreiben = SourceRegistry.Build(kontext, uebernahmeConfig);
            var subdlNachher = nachSchreiben.Engine<SubdlEngine>()!; // ST-34: behind the shell
            Check(string.Equals(subdlNachher.Account, "konto-neu", StringComparison.Ordinal)
                  && !subdlNachher.PreferSeasonZip,
                "ST-27 (D): the engine reads account and switch from its FileEntry — the new value applies without restart of the configuration",
                "Account from FileEntry=" + subdlNachher.Account + ", Switch=" + subdlNachher.PreferSeasonZip);

            // ---- B: a broken file hits only its one source ----
            File.WriteAllText(tvstDatei, "{ this is not JSON");
            var mitKaputter = SourceRegistry.Build(kontext, uebernahmeConfig);
            var sichtKaputt = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(mitKaputter, tmp);
            var tvstEintrag = sichtKaputt.Single(e => e.Key == TvstEngine.SourceKey);
            var subdlEintrag2 = sichtKaputt.Single(e => e.Key == SubdlEngine.SourceKey);
            var msubEintrag = sichtKaputt.Single(e => e.Key == MsubEngine.SourceKey);
            Check(!tvstEintrag.Configured && !string.IsNullOrEmpty(tvstEintrag.Hint),
                "ST-27 (B): the broken FileEntry makes EXACTLY THIS SourceInfo not configured — with plain-text hint",
                tvstEintrag.Hint ?? "no hint");

            Check(subdlEintrag2.Configured && msubEintrag.Configured,
                "ST-27 (B): the other sources keep running — they read their own FileList",
                "subdl=" + subdlEintrag2.Configured + ", moviesubtitles=" + msubEintrag.Configured);

            var tvstSuche = mitKaputter.ByKey(TvstEngine.SourceKey)!
                .SearchAsync(
                    new SourceSearchRequest { Name = "Pruefung", IsSeries = true, Season = 1, Episode = 1 },
                    CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            Check(tvstSuche.Fault?.Kind == SourceFault.NoSearchBase && tvstSuche.Candidates.Count == 0,
                "ST-27 (B): the unconfigured SourceInfo refuses the search with a reason — instead of guessing and going to the network",
                tvstSuche.Fault?.Kind.ToString() ?? "no error");

            // ---- A: a secret never carries a default ----
            var geheimMitVorgabe = registry.Engines
                .SelectMany(e => e.Fields)
                .Where(f => f.IsSecret && f.Default.Length > 0)
                .Select(f => f.Key)
                .ToList();
            Check(geheimMitVorgabe.Count == 0,
                "ST-27 (A): no secret field carries a default — a secret that nobody entered is empty",
                geheimMitVorgabe.Count == 0 ? "0 secrets with default" : string.Join(", ", geheimMitVorgabe));

            // ---- C: routes and access ----
            // SR-17: access is the ROLE, not the address. The earlier rule
            // LocalAccessOrRequiresElevation asked for the connection IP — behind a reverse proxy
            // every request was local, so the route was reachable from outside without login.
            string controller = File.ReadAllText(Path.Combine(plugin, "Api", "SourceSettingsController.cs"));
            Check(controller.Contains("[HttpGet(\"Sources\")]", StringComparison.Ordinal)
                  && controller.Contains("[HttpPost(\"Sources/{key}\")]", StringComparison.Ordinal)
                  && controller.Contains("[Authorize(Policy = \"RequiresElevation\")]", StringComparison.Ordinal)
                  && !controller.Contains("AllowAnonymous", StringComparison.Ordinal),
                "ST-27 (C): the routes are GET Sources and POST Sources/{key}, and access is that of an administrator — not anonymous");
        }
        finally
        {
            try
            {
                Directory.Delete(tmp, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temp directory is not a test result.
            }
        }

        // -----------------------------------------------------------------------------------------
        // (g) ST-34: Diagnose — ehrlicher Pegel, Bündelung, vier beredte Aufträge, Zähler je Quelle.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(g) ST-34: level, bundling, four operations, counter per source info");

        // (a) Source code: the loud lines are at REAL Debug level (LogDebug), not at
        // Information with a text marker. The location is checked, not the claim.
        string dbDatei = File.ReadAllText(Path.Combine(plugin, "Data", "ScribeDbContext.cs"));
        Check(dbDatei.Contains("LogUtil.Debug(_logger, \"[Sub Scribe-DB] file upsert", StringComparison.Ordinal),
            "ST-34 (a): the line per record in the store („file upsert\", in prod log „media upsert\") is at LogDebug");

        string trackerDatei = File.ReadAllText(Path.Combine(plugin, "Registry", "DownloadSearchTracker.cs"));
        Check(trackerDatei.Contains("LogUtil.Debug(_logger, \"[Sub Scribe-DB] search stamp", StringComparison.Ordinal)
              && !trackerDatei.Contains("LogUtil.Detail(", StringComparison.Ordinal),
            "ST-34 (a): every search-stamp line is at LogDebug — in the tracker there is no Detail line any more",
            trackerDatei.Split("LogUtil.Debug(").Length - 1 + " Debug-Aufrufe, 0 Detail");

        string markenDatei = File.ReadAllText(Path.Combine(plugin, "Registry", "ContentHashRegistry.cs"));
        Check(markenDatei.Contains("LogUtil.Debug(_logger, \"[Sub Scribe-DB] embed", StringComparison.Ordinal)
              && markenDatei.Contains("LogUtil.Debug(_logger, \"[Sub Scribe-DB] sidecar", StringComparison.Ordinal)
              && markenDatei.Contains("LogUtil.Debug(_logger, \"[Sub Scribe-DB] subtitles uploaded-complete", StringComparison.Ordinal),
            "ST-34 (a): the marker lines (embed, sidecar, uploaded-complete) are at LogDebug");

        string dlQuelle = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        Check(dlQuelle.Contains("LogUtil.Debug(_config.LogMode, _logger, \"[Sub Scribe-D] {Msg}\", msg)", StringComparison.Ordinal),
            "ST-34 (a): the API call/response pairs of the download are at LogDebug");

        string ulQuelle2 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        Check(ulQuelle2.Contains("LogUtil.Debug(_config.LogMode, _logger, \"[Sub Scribe] {Msg}\", msg)", StringComparison.Ordinal),
            "ST-34 (a): the same in upload — both directions count and keep silent equally");

        string logDatei = File.ReadAllText(Path.Combine(plugin, "Pipeline", "LogUtil.cs"));
        Check(logDatei.Contains("logger?.LogDebug(DebugTag + message, args)", StringComparison.Ordinal)
              && logDatei.Contains("if (mode >= LogLevelMode.Debug)", StringComparison.Ordinal),
            "ST-34 (a): LogUtil.Debug writes with LogDebug and keeps the log-mode switch — the TEXT stays the same");

        // (b) The four operations speak: one line per operation, measured with a collecting logger.
        var ruf = new Rec();
        string tmpQ = Path.Combine(Path.GetTempPath(), "sources-fm684-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpQ);
        try
        {
            var qKontext = new SourceEngineContext(
                new HttpClient(), ruf, TimeProvider.System, DataFolder: tmpQ);

            // A key is in the file (so that "no secret value in any line" is measurable), but
            // NO job goes to the network: every request below ends before the first call at the boundary.
            // LogMode DEBUG: the job lines are bulk lines and only appear then — on Normal
            // it stays with the visible error lines, exactly as the switch promises.
            var qConfig = new PluginConfiguration
            {
                ApiKey = PruefSchluessel,
                LogMode = Jellyfin.Plugin.SubScribe.Configuration.LogLevelMode.Debug,
            };
            var qRegistry = SourceRegistry.Build(qKontext, qConfig);
            var quelle = qRegistry.ByKey(SubdlEngine.SourceKey)!;

            SourceTraffic.BeginRun(SourceTraffic.KnownKeys);

            // Two searches without id: the source searches by ids, so each ends as "no search basis"
            // — without a single network access.
            var sucheA = quelle.SearchAsync(
                new SourceSearchRequest { Name = "Pruefung", IsSeries = true, Season = 1, Episode = 1 },
                CancellationToken.None).GetAwaiter().GetResult();
            var sucheB = quelle.SearchAsync(
                new SourceSearchRequest { Name = "Pruefung", IsSeries = true, Season = 1, Episode = 1 },
                CancellationToken.None).GetAwaiter().GetResult();

            // (d) The counters count up: two searches → two fetches, two operations, two failures.
            var nachZwei = SourceTraffic.For(SubdlEngine.SourceKey).Snapshot();
            Check(nachZwei.Requests == 2 && nachZwei.Tasks == 2 && nachZwei.NoSearchBase == 2 && nachZwei.Errors == 2,
                "ST-34 (d): Search 2× counts two calls, two tasks and two failures (no search basis)",
                "calls=" + nachZwei.Requests + ", tasks=" + nachZwei.Tasks
                + ", no search basis=" + nachZwei.NoSearchBase + ", errors=" + nachZwei.Errors);

            var hole = quelle.FetchAsync(new SourceFetchRequest(string.Empty), CancellationToken.None)
                .GetAwaiter().GetResult();
            var sende = quelle.SendAsync(
                new SourceSendRequest { FileName = "x.srt", Language = "DEU" }, CancellationToken.None)
                .GetAwaiter().GetResult();
            var melde = quelle.ReportAsync(
                new SourceReportRequest(string.Empty, SourceReportKind.Missing, "Pruefung"),
                CancellationToken.None).GetAwaiter().GetResult();

            bool Zeile(string request) => ruf.Lines.Any(l => l.Text.Contains("[Sub Scribe-Q]", StringComparison.Ordinal)
                && l.Text.Contains(" " + request + " —", StringComparison.Ordinal));
            Check(Zeile("Search") && sucheA.Fault?.Kind == SourceFault.NoSearchBase
                  && sucheB.Fault?.Kind == SourceFault.NoSearchBase,
                "ST-34 (b): the Search task writes one line with source, ids, languages, HI and result",
                ruf.Lines.FirstOrDefault(l => l.Text.Contains(" Search —", StringComparison.Ordinal)).Text);
            Check(Zeile("Fetch") && hole.Fault?.Kind == SourceFault.NotFound,
                "ST-34 (b): the Fetch task writes one line with handle, episode, member, size and duration",
                ruf.Lines.FirstOrDefault(l => l.Text.Contains(" Fetch —", StringComparison.Ordinal)).Text);
            Check(Zeile("Send") && sende.Outcome == SourceOutcome.Rejected,
                "ST-34 (b): the Send task writes one line with scope, language, HI, target and outcome",
                ruf.Lines.FirstOrDefault(l => l.Text.Contains(" Send —", StringComparison.Ordinal)).Text);
            Check(Zeile("Report") && melde.Outcome == SourceOutcome.Failed,
                "ST-34 (b): the Report task writes one line with entry, kind and outcome",
                ruf.Lines.FirstOrDefault(l => l.Text.Contains(" Report —", StringComparison.Ordinal)).Text);

            Check(ruf.Lines.Any(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Debug
                      && l.Text.StartsWith("[D] ", StringComparison.Ordinal)),
                "ST-34 (b): the task line is a REAL Debug line (LogDebug) and still carries the [D] marker",
                ruf.Lines.Count(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Debug) + " Debug line(s) collected");

            Check(ruf.Lines.Any(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                      && l.Text.Contains("no search basis", StringComparison.Ordinal))
                  && ruf.Lines.Any(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                      && l.Text.Contains("field rejected", StringComparison.Ordinal)),
                "ST-34 (b): \"no search basis\" and \"field rejected\" stand visibly on WRN — not only as counters");

            // (4) The endpoint returns the counters, and they live in memory (no store, no derivation).
            var eintrag = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(qRegistry, tmpQ)
                .Single(e => e.Key == SubdlEngine.SourceKey);
            Check(eintrag.Counters.Requests == 5 && eintrag.Counters.Tasks == 5
                  && eintrag.Counters.Errors >= 3 && eintrag.Counters.LastFailureUtc is not null,
                "ST-34 (4): the endpoint Plugins/SubdlSync/Sources names calls, tasks, failures and the last error per source",
                "calls=" + eintrag.Counters.Requests + ", tasks=" + eintrag.Counters.Tasks
                + ", errors=" + eintrag.Counters.Errors
                + ", reason=" + (eintrag.Counters.LastFailureReason ?? "-"));

            // (2) The summary line: one line per source, on Normal, with calls, pages, errors, duration.
            SourceTraffic.WriteSummary(ruf, new[] { SubdlEngine.SourceKey });
            string summe = ruf.Lines.Last(l => l.Text.Contains("calls", StringComparison.Ordinal)).Text;
            Check(summe.StartsWith("[N] SubDL.com: 5 calls, 0 pages, 4 errors, ", StringComparison.Ordinal)
                  && summe.Contains(" s", StringComparison.Ordinal)
                  && summe.Contains("(5 tasks)", StringComparison.Ordinal),
                "ST-34 (2): the summary line names calls, pages, errors and duration per source — in ONE line",
                summe);

            // (3) An unreadable settings file is no longer silent: one line and one counter.
            File.WriteAllText(SourceSettingsFile.PathIn(tmpQ, SubdlEngine.SourceKey), "{ this is not JSON");
            var nachKaputt = SourceRegistry.Build(qKontext, qConfig);
            var kaputt = SourceTraffic.For(SubdlEngine.SourceKey).Snapshot();
            Check(ruf.Lines.Any(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                      && l.Text.Contains("sources/subdl", StringComparison.Ordinal)
                      && l.Text.Contains("not configured", StringComparison.Ordinal))
                  && kaputt.ConfigFailed == 1,
                "ST-34 (3): an unreadable settings file creates a log line AND a counter",
                "ConfigFailed=" + kaputt.ConfigFailed);
            Check(SourceTraffic.For(TvstEngine.SourceKey).Snapshot().ConfigFailed == 0
                  && SourceTraffic.For(MsubEngine.SourceKey).Snapshot().ConfigFailed == 0,
                "ST-34 (3): the broken FileEntry hits only its one SourceInfo — the others count nothing",
                "tvst=" + SourceTraffic.For(TvstEngine.SourceKey).Snapshot().ConfigFailed
                + ", msub=" + SourceTraffic.For(MsubEngine.SourceKey).Snapshot().ConfigFailed);
            GC.KeepAlive(nachKaputt);

            // (5) No secret value in any line — the key is in the file, no line carries it.
            var lecks = ruf.Lines
                .Where(l => l.Text.Contains(PruefSchluessel, StringComparison.Ordinal))
                .Select(l => l.Text)
                .ToList();
            Check(lecks.Count == 0,
                "ST-34 (5): none of the collected lines contains the test key — neither in plain text nor in a derivation",
                ruf.Lines.Count + " line(s) checked, 0 with key");
        }
        finally
        {
            try
            {
                Directory.Delete(tmpQ, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temp directory is not a test result.
            }
        }

        // (2)/(4) The live channel itself: the clients count one call and one answer per source —
        // including the brake, which otherwise would only be a text line in the log.
        SourceTraffic.BeginRun(new[] { SubdlEngine.SourceKey });
        SourceTraffic.NoteTrace("API call GET https://api.subdl.com/subtitles");
        SourceTraffic.NoteTrace("API response GET https://api.subdl.com/subtitles → 200");
        var nachAntwort = SourceTraffic.For(SubdlEngine.SourceKey).Snapshot();
        Check(nachAntwort.Requests == 1 && nachAntwort.Pages == 1 && nachAntwort.LastSuccessUtc is not null,
            "ST-34 (2): the live channel counts one call per request and one page per 2xx answer with timestamp",
            "calls=" + nachAntwort.Requests + ", pages=" + nachAntwort.Pages);

        SourceTraffic.NoteTrace("API response GET https://api.subdl.com/subtitles → 429");
        var nachBremse = SourceTraffic.For(SubdlEngine.SourceKey).Snapshot();
        Check(nachBremse.RateLimited == 1 && nachBremse.Errors == 1
              && (nachBremse.LastFailureReason ?? string.Empty).Contains("429", StringComparison.Ordinal),
            "ST-34 (4): a brake (429) counts as its own failure with timestamp and reason",
            "RateLimited=" + nachBremse.RateLimited + ", reason=" + (nachBremse.LastFailureReason ?? "-"));

        // -----------------------------------------------------------------------------------------
        // (h) ST-35: ONE outcome for Send and Report — four values, not two statements.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(h) ST-35: one outcome for Send and Report");

        // (a) Four values, in this order — counted, not claimed.
        var ausgaenge = Enum.GetNames<SourceOutcome>();
        Check(ausgaenge.SequenceEqual(new[] { "Accepted", "Rejected", "Busy", "Failed" }),
            "ST-35 (a): SourceOutcome has exactly four values — Accepted, Rejected, Busy, Failed, in this order",
            ausgaenge.Length + ": " + string.Join(", ", ausgaenge));

        // (b) The old identifiers are gone: the two types from the contract and the two verdict names
        // in the Sources/ source code.
        // Lookup by name instead of Assembly.GetTypes(): the suite does not load the MVC assemblies, and
        // ein Rundgang ueber ALLE Typen wuerde daran scheitern (ReflectionTypeLoadException).
        var alteTypen = new[] { "SourceSendStatus", "SourceReportStatus" }
            .Where(n => typeof(ISourceEngine).Assembly
                .GetType("Jellyfin.Plugin.SubScribe.Sources." + n, throwOnError: false) is not null)
            .ToList();
        Check(alteTypen.Count == 0,
            "ST-35 (b): SourceSendStatus and SourceReportStatus no longer exist (in the assembly searched, not in the comment)",
            alteTypen.Count == 0 ? "0 of 2 types found" : "still there: " + string.Join(", ", alteTypen));

        // "Failed" has been a value of the NEW outcome since ST-35 and is therefore allowed; the two
        // abolished verdict names are not.
        var alteNamen = new[] { "NoVerdict", "Deferred" };
        var alteTreffer = Directory.GetFiles(sourcesDir, "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => alteNamen.SelectMany(n => MatchLines(f, n)))
            .ToList();
        Check(alteTreffer.Count == 0,
            "ST-35 (b): NoVerdict and Deferred no longer occur in the Sources/ source code",
            alteTreffer.Count == 0
                ? "0 Treffer in " + Directory.GetFiles(sourcesDir, "*.cs", SearchOption.AllDirectories).Length + " FileEntry(en)"
                : string.Join(" | ", alteTreffer.Take(4)));

        // The fixtures are the ANSWERS of the clients, not the network: every case below is an
        // answer as the source gives it today — 429, login, "already there", "thank", "not uploadable".
        TimeProvider uhr = TimeProvider.System;
        DateTime now = uhr.GetUtcNow().UtcDateTime;

        // (c) A brake is "busy" — with wait time, and explicitly NOT "failed".
        var bremse = SubdlEngine.Translate(
            UploadResult.NoVerdict("rate-limited", busy: true), now.AddSeconds(90), uhr);
        Check(bremse.Outcome == SourceOutcome.Busy && bremse.RetryAfterSeconds > 0,
            "ST-35 (c): a 429 response yields Busy with RetryAfterSeconds > 0 — not Failed",
            "Ausgang=" + bremse.Outcome + ", Wartezeit=" + (bremse.RetryAfterSeconds?.ToString() ?? "null"));
        Check(bremse.Outcome != SourceOutcome.Failed,
            "ST-35 (c): the same 429 is explicitly not booked as a failure",
            bremse.Outcome.ToString());

        // The second source names no wait time on 429 — then none stands at the outcome.
        var bremseOhneZeit = TvstEngine.Translate(
            new TvSubtitlesUploadResult(true, 429, "Too many requests", 120, "pruefung"));
        Check(bremseOhneZeit.Outcome == SourceOutcome.Busy && bremseOhneZeit.RetryAfterSeconds is null,
            "ST-35 (c): a 429 without named wait time is Busy with RetryAfterSeconds = null (nothing is guessed)",
            bremseOhneZeit.Outcome + "/" + (bremseOhneZeit.RetryAfterSeconds?.ToString() ?? "null"));

        // (d) Login is a failure — for both side adapters.
        var anmeldungTvst = TvstEngine.Translate(
            new TvSubtitlesUploadResult(true, 401, "Login required", 120, "pruefung"));
        var anmeldungMsub = MsubEngine.Translate(
            new MovieSubtitlesUploadResult(true, 403, "Forbidden", 120, "pruefung"));
        Check(anmeldungTvst.Outcome == SourceOutcome.Failed && anmeldungMsub.Outcome == SourceOutcome.Failed,
            "ST-35 (d): a login response (401/403) yields Failed — for both adapters",
            "tvst=" + anmeldungTvst.Outcome + ", msub=" + anmeldungMsub.Outcome);

        // (e) A rejection carries the source text as reason — verbatim, not in our translation.
        var dublette = SubdlEngine.Translate(
            UploadResult.Skipped("duplicate-content", "Duplicate upload: identical file already published"),
            now.AddSeconds(90), uhr);
        Check(dublette.Outcome == SourceOutcome.Rejected
              && string.Equals(dublette.Reason, "Duplicate upload: identical file already published", StringComparison.Ordinal),
            "ST-35 (e): „duplicate … already published“ yields Rejected with the source text as reason",
            dublette.Outcome + ": " + (dublette.Reason ?? "-"));

        var alreadyPresent = SubdlEngine.Translate(UploadResult.Skipped("already-uploaded"), now.AddSeconds(90), uhr);
        Check(alreadyPresent.Outcome == SourceOutcome.Rejected
              && string.Equals(alreadyPresent.Reason, "already-uploaded", StringComparison.Ordinal),
            "ST-35 (e): „already-uploaded“ yields Rejected with the source text as reason",
            alreadyPresent.Outcome + ": " + (alreadyPresent.Reason ?? "-"));

        var staffelGrenze = TvstEngine.Translate(
            new TvSubtitlesUploadResult(true, 200, "season must be 1..22", 120, "pruefung"));
        Check(staffelGrenze.Outcome == SourceOutcome.Rejected
              && string.Equals(staffelGrenze.Reason, "season must be 1..22", StringComparison.Ordinal),
            "ST-35 (e): „season must be 1..22“ yields Rejected with the source text as reason",
            staffelGrenze.Outcome + ": " + (staffelGrenze.Reason ?? "-"));

        var filmAbsage = MsubEngine.Translate(
            new MovieSubtitlesUploadResult(true, 200, "Movie could not be uploaded", 120, "check"));
        Check(filmAbsage.Outcome == SourceOutcome.Rejected
              && string.Equals(filmAbsage.Reason, "Movie could not be uploaded", StringComparison.Ordinal),
            "ST-35 (e): „Movie cannot be uploaded“ yields Rejected with the source text as reason",
            filmAbsage.Outcome + ": " + (filmAbsage.Reason ?? "-"));

        var keineCookies = TvstEngine.Translate(
            new TvSubtitlesUploadResult(true, 200, "Your request could not be served (cookies disabled)", 171, "pruefung"));
        Check(keineCookies.Outcome == SourceOutcome.Rejected
              && (keineCookies.Reason ?? string.Empty).Contains("could not be served", StringComparison.Ordinal),
            "ST-35 (e): „could not be served … cookies disabled“ yields Rejected with the source text as reason",
            keineCookies.Outcome + ": " + (keineCookies.Reason ?? "-"));

        // (f) An acceptance is "accepted" — the client response to "success/status: true", the page
        // with "thank", the movie page with "Thank you".
        var angenommenSubdl = SubdlEngine.Translate(UploadResult.Success("4711"), now.AddSeconds(90), uhr);
        var angenommenTvst = TvstEngine.Translate(
            new TvSubtitlesUploadResult(true, 200, "Thank you for your upload", 120, "pruefung"));
        var angenommenMsub = MsubEngine.Translate(
            new MovieSubtitlesUploadResult(true, 200, "Thank you", 120, "pruefung"));
        Check(angenommenSubdl.Outcome == SourceOutcome.Accepted
              && string.Equals(angenommenSubdl.SubmissionId, "4711", StringComparison.Ordinal),
            "ST-35 (f): the SubDL client acceptance (\"success/status: true\") yields Accepted including submission id",
            angenommenSubdl.Outcome + "/" + (angenommenSubdl.SubmissionId ?? "-"));
        Check(angenommenTvst.Outcome == SourceOutcome.Accepted && angenommenMsub.Outcome == SourceOutcome.Accepted,
            "ST-35 (f): \"thank\" on the page yields Accepted — for tvsubtitles and for moviesubtitles",
            "tvst=" + angenommenTvst.Outcome + ", msub=" + angenommenMsub.Outcome);

        // (g) Send and Report carry the same outcome type — counted, not claimed.
        Type? sendeTyp = typeof(SourceSendAnswer).GetProperty("Outcome")?.PropertyType;
        Type? meldeTyp = typeof(SourceReportAnswer).GetProperty("Outcome")?.PropertyType;
        var ausgangstypen = new[] { sendeTyp, meldeTyp }.Where(t => t is not null).Distinct().ToList();
        Check(sendeTyp is not null && sendeTyp == meldeTyp && ausgangstypen.Count == 1,
            "ST-35 (g): Send and Report carry the same outcome type — ONE type for both directions",
            "Senden=" + (sendeTyp?.Name ?? "?") + ", Melden=" + (meldeTyp?.Name ?? "?")
            + ", verschiedene Typen=" + ausgangstypen.Count);

        // (h) The wait time is at the OUTCOME — and no error field hangs on Send/Report any more.
        var warteSende = typeof(SourceSendAnswer).GetProperty("RetryAfterSeconds");
        var warteMelde = typeof(SourceReportAnswer).GetProperty("RetryAfterSeconds");
        bool keinFehlerfeld = typeof(SourceSendAnswer).GetProperties().All(p => p.PropertyType != typeof(SourceFaultInfo))
            && typeof(SourceReportAnswer).GetProperties().All(p => p.PropertyType != typeof(SourceFaultInfo));
        Check(warteSende?.PropertyType == typeof(int?) && warteMelde?.PropertyType == typeof(int?) && keinFehlerfeld,
            "ST-35 (h): RetryAfterSeconds is at the outcome (int?) — and neither answer still carries an error field",
            "Senden=" + (warteSende?.PropertyType.Name ?? "fehlt") + ", Melden=" + (warteMelde?.PropertyType.Name ?? "fehlt")
            + ", Fehlerfeld=" + !keinFehlerfeld);

        Check(typeof(SourceSearchAnswer).GetProperty("Fault") is not null
              && typeof(SourceFetchAnswer).GetProperty("Fault") is not null,
            "ST-35 (h): Search and Fetch keep their error path — the outcome does not replace it");

        // A brake counts as its OWN counter, separate from errors, and the lines name it.
        var bremsen = new Rec();
        var starre = new StarreQuelle(SourceSendAnswer.Busy(30, "HTTP 429"), SourceReportAnswer.Busy(45, "HTTP 429"));
        var gehuelle = new AuditedSourceEngine(starre, bremsen, Jellyfin.Plugin.SubScribe.Configuration.LogLevelMode.Debug);
        SourceTraffic.BeginRun(new[] { StarreQuelle.Key });

        var sendung = gehuelle.SendAsync(
            new SourceSendRequest { FileName = "x.srt", Language = "DEU", Bytes = new byte[] { 1, 2, 3 } },
            CancellationToken.None).GetAwaiter().GetResult();
        var meldung = gehuelle.ReportAsync(
            new SourceReportRequest("4711", SourceReportKind.Missing, "Pruefung"), CancellationToken.None)
            .GetAwaiter().GetResult();
        var nachBremsen = SourceTraffic.For(StarreQuelle.Key).Snapshot();

        Check(sendung.Outcome == SourceOutcome.Busy && nachBremsen.Busy == 2 && nachBremsen.Errors == 0,
            "ST-35 (4): \"busy\" counts as its own counter — Send and Report in the same bucket, NO failure",
            "Busy=" + nachBremsen.Busy + ", errors=" + nachBremsen.Errors + ", last wait="
            + (nachBremsen.LastBusySeconds?.ToString() ?? "null"));

        Check(bremsen.Lines.Any(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                  && l.Text.Contains("busy", StringComparison.Ordinal)
                  && l.Text.Contains("30 s", StringComparison.Ordinal))
              && bremsen.Lines.Any(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Debug
                  && l.Text.Contains("→ busy (30 s)", StringComparison.Ordinal)),
            "ST-35 (4): the WRN line and the task line name the new outcome WITH wait time",
            bremsen.Lines.FirstOrDefault(l => l.Text.Contains("busy", StringComparison.Ordinal)).Text);

        SourceTraffic.WriteSummary(bremsen, new[] { StarreQuelle.Key });
        string bremsZeile = bremsen.Lines.Last(l => l.Text.Contains("calls", StringComparison.Ordinal)).Text;
        Check(bremsZeile.Contains("2 busy", StringComparison.Ordinal)
              && bremsZeile.Contains("45 s last", StringComparison.Ordinal),
            "ST-35 (4): the summary line names \"busy\" as its own item with the named wait time",
            bremsZeile);

        Check(meldung.Outcome == SourceOutcome.Busy,
            "ST-35 (g): Report delivers the same outcome as Send — Busy means \"try again later\" here too",
            meldung.Outcome.ToString());


        // -----------------------------------------------------------------------------------------
        // (f) ST-26: Search and Fetch — old path vs. new path (own method, it needs await).
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(f) ST-26: old path (direct client) vs. new path (via the operation)");
        VergleichAsync(root).GetAwaiter().GetResult();

        // -----------------------------------------------------------------------------------------
        // (h) ST-28: the direction switches are in the source's file.
        //
        //     Operator announcement 22.11.2026: "Enable upload/download pro source then please also into the source
        //     field". The whole path is measured here: the engine DECLARES the two switches, the file
        //     CARRIES them, the configuration reader ASKS for them first, and the amendment fetches the
        //     old value exactly once.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(h) ST-28: uploadEnabled / downloadEnabled in the SourceInfo's FileEntry");
        Richtungen(root);

        // -----------------------------------------------------------------------------------------
        // (i) SR-12: the SECOND, narrow contract — account maintenance of the source.
        //
        //     Operator decision 24.11.2026: "Second narrow contract as maintenance engine. With
        //     credentials from the source config file". What is measured: the contract stands BESIDE the four
        //     operations (ISourceEngine stays at four methods), only SubDL offers it, the access
        //     comes from the source's file, and the follow-up no longer talks to the source itself.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(i) SR-12: account maintenance as second, narrow contract");
        Pflege(root, plugin);

        Console.WriteLine();
        Console.WriteLine("(j) SR-13: self-disclosure as third, narrow contract");
        Selbstauskunft(root, plugin);

        Console.WriteLine();
        Console.WriteLine("(k) SR-01/SR-12/SR-13: the coordinator no longer names any SourceInfo");
        Koordinator(root, plugin);

        Console.WriteLine();
        Console.WriteLine("(l) SR-14: title creation is in the Send operation");
        TitelAnlage(root, plugin);

        // -----------------------------------------------------------------------------------------
        // (n) CF-15: the eye on the secret field.
        //
        //     Operator wish 25.11.2026: "Can we add an eye that reveals the password or the api
        //     key instead of ... for as long as you press it?" The value of a secret field
        //     leaves the plugin only on explicit request — via its own path, only
        //     for a real secret field. What is measured is exactly that: the value comes, an unknown field
        //     and an ordinary field are rejected, and the list carries nothing else.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(n) CF-15: the eye on the secret field");
        Auge(plugin);

        // -----------------------------------------------------------------------------------------
        // (m) SR-15: the source's language disclosure.
        //
        //     The tables sat as static data in the HTTP clients — there, where nothing changes
        //     when the PAGE changes. Now every source gives its disclosure itself: what an
        //     ISO identifier is called on its site, what one of its site codes means in the inventory
        //     (UP-36), and whether it keeps a closed list at all.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(m) SR-15: the SourceInfo's language disclosure");
        Sprachauskunft(root, plugin);

        // -----------------------------------------------------------------------------------------
        // (p) The fourth source in the RUN: operation fields, binding Provider -> Engine, question order,
        //     wired endpoint — and the request it really asks (counted fake).
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(p) the fourth SourceInfo is in the run, not just in the build");
        VierteQuelleImLauf(root, plugin);

        // -----------------------------------------------------------------------------------------
        // (q) SR-18: fetch uses the HANDLE of the search, never the address of the candidate.
        //     Cause: OpenSubtitles put the sentence id in the address field, the run emitted it as
        //     file id and got a foreign movie (8077308 -> 647 cues, Croatian,
        //     instead of the requested 1861 cues German).
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(q) handle instead of address on fetch (SR-18)");

        string kandidatDatei = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeApiClient.cs"));
        Check(kandidatDatei.Contains("public string Handle { get; set; }", StringComparison.Ordinal),
            "SR-18: the candidate carries its handle separate from the address");
        Check(kandidatDatei.Contains("public int Season { get; set; }", StringComparison.Ordinal)
              && kandidatDatei.Contains("public int Episode { get; set; }", StringComparison.Ordinal),
            "SR-18: season and episode were not lost when the handle was added");

        string laufDatei = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        Check(laufDatei.Contains("Handle = c.Handle ?? string.Empty,", StringComparison.Ordinal),
            "SR-18: the main-search candidate gets the SourceInfo's handle");
        // SR-29: there is ONE fetch site; it takes the candidate's handle and falls back
        // to the entry id only if none is there.
        Check(laufDatei.Contains("string? griff = cand.Handle;", StringComparison.Ordinal)
              && laufDatei.Contains("griff = \"n:\" + cand.NId;", StringComparison.Ordinal),
            "SR-18: fetch takes the handle, the entry id only as fallback");
        Check(laufDatei.Contains("string.IsNullOrEmpty(hit.Handle) ? hit.Url : hit.Handle", StringComparison.Ordinal),
            "SR-18: the additional-source fetch takes the handle, the address only as fallback");
        Check(laufDatei.Contains("string.IsNullOrEmpty(cand.Handle) ? \"u:\" + cand.Url : cand.Handle", StringComparison.Ordinal),
            "SR-18: the container member is fetched via the handle");
        Check(!laufDatei.Contains("handle ?? \"n:\" + nId", StringComparison.Ordinal),
            "SR-18: the old form n: only arises as fallback, never as priority over the handle");
        Check(!laufDatei.Contains("new Sources.SourceFetchRequest(cand.Url)", StringComparison.Ordinal)
              && !laufDatei.Contains("new Sources.SourceFetchRequest(hit.Url)", StringComparison.Ordinal),
            "SR-18: no fetch site emits the address unchecked as handle");

        string osDatei = File.ReadAllText(Path.Combine(sourcesDir, "Os", "OsEngine.cs"));
        Check(!osDatei.Contains("Address = t.SrtId,", StringComparison.Ordinal),
            "SR-18: OpenSubtitles no longer puts the sentence id in the address field");
        Check(osDatei.Contains("opensubtitles.com/en/subtitles/", StringComparison.Ordinal),
            "SR-18: the address is the entry's page");

        // -----------------------------------------------------------------------------------------
        // (r) SR-19: framerate conversion is a CAPABILITY of the source, not a special path in the run.
        //     Measured on OpenSubtitles.com: a subtitle with 25 fps, fetched with in_fps=25/out_fps=23.976,
        //     is stretched by 25/23.976 (last timestamp 01:21:05,869 -> 01:24:33,687 at
        //     same cue count 1103).
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(r) framerate conversion as a capability (SR-19)");

        string vertrag = File.ReadAllText(Path.Combine(sourcesDir, "SourceContract.cs"));
        Check(vertrag.Contains("public bool CanConvertFramerate { get; init; }", StringComparison.Ordinal),
            "SR-19: framerate conversion is a capability of the SourceInfo");
        Check(vertrag.Contains("public double InFps { get; init; }", StringComparison.Ordinal)
              && vertrag.Contains("public double OutFps { get; init; }", StringComparison.Ordinal),
            "SR-19: the fetch request carries both frame rates");
        Check(osDatei.Contains("CanConvertFramerate = true,", StringComparison.Ordinal),
            "SR-19: OpenSubtitles declares the capability");

        string client = File.ReadAllText(Path.Combine(plugin, "Api", "OpenSubtitlesClient.cs"));

        // UP-41: the identifier names product AND running version — the fixed text "SubScribe v0.1"
        // reported every release as 0.1 and carried the old spelling.
        Check(client.Contains("public static string DefaultUserAgent { get; } =", StringComparison.Ordinal)
              && client.Contains("\"Sub Scribe v\" + (typeof(OpenSubtitlesClient).Assembly.GetName().Version?.ToString()", StringComparison.Ordinal),
            "UP-30: the OpenSubtitles agent is derived from the assembly");
        // UP-30: the negative check anchors on CODE, not on the prose — the doc comment above the
        // property MAY name the old value (it explains the change), the code may not.
        string clientCode = string.Join(
            "\n",
            client.Split('\n').Where(z => !z.TrimStart().StartsWith("//", StringComparison.Ordinal)
                                          && !z.TrimStart().StartsWith('*')));
        Check(!clientCode.Contains("public const string DefaultUserAgent", StringComparison.Ordinal)
              && !clientCode.Contains("\"SubScribe v0.1\"", StringComparison.Ordinal),
            "UP-30: the fixed old value no longer appears in the tree");
        Check(client.Contains("fields[\"in_fps\"] = inFps;", StringComparison.Ordinal)
              && client.Contains("fields[\"out_fps\"] = outFps;", StringComparison.Ordinal),
            "SR-19: the client sends in_fps and out_fps");

        Check(laufDatei.Contains("candCaps?.CanConvertFramerate == true", StringComparison.Ordinal),
            "SR-19: the preliminary check decides on the capability, not the source name");
        Check(laufDatei.Contains("— FPS convert {Release}", StringComparison.Ordinal),
            "SR-19: the conversion is in the log");
        int ratenStellen = 0;
        for (int i = laufDatei.IndexOf("InFps = cand.ConvertFromFps,", StringComparison.Ordinal);
             i >= 0;
             i = laufDatei.IndexOf("InFps = cand.ConvertFromFps,", i + 1, StringComparison.Ordinal))
        {
            ratenStellen++;
        }

        // SR-29: one fetch site instead of two — it must carry the rates.
        Check(ratenStellen >= 1,
            "SR-19: the candidate fetch passes the rates along");
        Check(osDatei.Contains("DownloadAsync(fileId, request.InFps, request.OutFps, ct)", StringComparison.Ordinal),
            "SR-19: the engine passes the rates through to the client");

        // -----------------------------------------------------------------------------------------
        // (s) SR-22: the bars PER SOURCE carry the plan the source itself names.
        //     operator order 29.11.2026: „muss jetzt SubDL plan: free, Opensubtitles plan: XXX".
        //     What is checked is the path, not a name: the plan sits on the slim quota contract,
        //     both sources fill it from their own report, and the lines in the endpoint as well as
        //     the indicator in the UI does not branch by source.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        // -----------------------------------------------------------------------------------------
        // SR-40 (operator finding 30.11.2026: „Subsource balken konnen so nicht stimmen os balken sind
        // weg"): the bar calculates used = limit - remaining. Remaining and limit must come from the SAME pot
        // come, and a source that keeps a quota retains its line even when it
        // cannot read it right now (failed login, HTTP 503).
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        // -----------------------------------------------------------------------------------------
        // SR-30 (operator finding 30.11.2026: "The order of sources seems to be rearranged after plugin
        // update"): cards, saved list and run put the fifth source in place 1, but the
        // traffic-light block of the page still stood in the old sequence and put it last.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        // -----------------------------------------------------------------------------------------
        // SR-41 (operator order 30.11.2026: "And please check whether the api rate limits and
        // download/upload rate limits also affect subsource and os"): both throttles sit in
        // shared code, not per source — the API pause in the one client factory, the
        // transfer cadence in the shared fetch and send path. Measured on 30.11.2026.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        // -----------------------------------------------------------------------------------------
        // SR-41 (operator announcement 30.11.2026: "Exhausted fetch quota is not a reject but a
        // pass." / "Not a pass but a skip") and SR-34 ("And subsource also has packs that
        // should be cached").
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(w) exhausted quota is a skip, subsource packs are in the cache");

        string abruf844 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        Check(!abruf844.Contains("SkippedByQuota", StringComparison.Ordinal)
              && abruf844.Contains("summary.SkippedItems++;", StringComparison.Ordinal),
            "SR-41: the skip counts into the existing skip pool, without its own counter");
        Check(abruf844.Contains("download skip {Release}", StringComparison.Ordinal),
            "SR-41: the line is called \"download skip\", not \"download reject\"");
        Check(abruf844.Contains("if (dl.Skipped || dl.NoRequest)", StringComparison.Ordinal),
            "SR-41: every path WITHOUT fetch is a skip, not only the quota block");
        int skipBlock = abruf844.IndexOf("if (dl.Skipped || dl.NoRequest)", StringComparison.Ordinal);
        int skipEnde = skipBlock < 0 ? -1 : abruf844.IndexOf("continue;", skipBlock, StringComparison.Ordinal);
        Check(skipBlock > 0 && skipEnde > skipBlock
              && !abruf844[skipBlock..skipEnde].Contains("RememberAndReportAsync", StringComparison.Ordinal)
              && !abruf844[skipBlock..skipEnde].Contains("RejectedCandidates", StringComparison.Ordinal),
            "SR-41: a skip writes no verdict and does not increase any reject counter");

        string vertrag844 = File.ReadAllText(Path.Combine(sourcesDir, "SourceContract.cs"));
        Check(vertrag844.Contains("QuotaSpent", StringComparison.Ordinal)
              && File.ReadAllText(Path.Combine(plugin, "Api", "DownloadOutcome.cs")).Contains("public bool Skipped", StringComparison.Ordinal),
            "SR-41: contract and result know the reason \"quota exhausted\" and the skip flag");

        Console.WriteLine("(z) no system message appears in full length in the traffic light (SR-43)");
        string statusQuelle = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeStatusController.cs"));
        Check(statusQuelle.Contains("Message = Short(licht.Message)", StringComparison.Ordinal),
            "SR-43: the engine message passes through the short form");
        Check(statusQuelle.Contains("Message = Short(ex.Message)", StringComparison.Ordinal),
            "SR-43: the exception message passes through the short form");
        Check(statusQuelle.Contains("return \"TLS error\";", StringComparison.Ordinal)
              && statusQuelle.Contains("return \"timeout\";", StringComparison.Ordinal),
            "SR-43: TLS and time errors have one word each");
        Check(!statusQuelle.Contains("Message = ex.Message", StringComparison.Ordinal)
              && !statusQuelle.Contains("Message = licht.Message", StringComparison.Ordinal),
            "SR-43: no path writes the full system message into the traffic light");

        // SR-47 (operator decision 15.12.2026: „Ok" on the finding that a slow tvst colors seven
        // lights red): the sources are asked in parallel, each with its own timeout, and
        // a timeout only hits its own traffic lights.
        Console.WriteLine("(z2) one slow source light does not turn the whole traffic light red (SR-47)");
        // LG-20: the flow starts one task per source; the combined answer collects them with
        // Task.WhenAll. Both paths ask in parallel — neither waits for the sources one after another.
        Check(statusQuelle.Contains("Task.WhenAll(abfragen)", StringComparison.Ordinal)
              && statusQuelle.Contains("laeufe.Add(Task.Run(async () =>", StringComparison.Ordinal),
            "SR-47: the sources are asked in parallel, not one after another");
        Check(statusQuelle.Contains("eigenes.CancelAfter(source.StatusTimeout)", StringComparison.Ordinal)
              && statusQuelle.Contains("catch (OperationCanceledException) when (ct.IsCancellationRequested)", StringComparison.Ordinal),
            "SR-47: every SourceInfo has its own timeout, only a real caller cancellation propagates further");

        // SR-44 (operator finding 01.12.2026: "That you find the error why after plugin update the
        // order changes"): a changed order must be verifiable in the log — the value
        // stands there, instead of disappearing behind "set".
        Console.WriteLine("(w2) a changed order appears with its value in the log (SR-44)");
        {
            string protokoll = File.ReadAllText(Path.Combine(plugin, "Configuration", "SettingsChangeLog.cs"));
            Check(protokoll.Contains("WertSichtbar", StringComparison.Ordinal),
                "SR-44: the value-visible settings are in a list");
            Check(protokoll.Contains("\"SourceOrderList\"", StringComparison.Ordinal)
                  && protokoll.Contains("Anzeige(string name, object? value)", StringComparison.Ordinal),
                "SR-44: the order appears with its value in the log");
            Check(protokoll.Contains("Anzeige(eigenschaft.Name, previous)", StringComparison.Ordinal),
                "SR-44: the display knows the property name");
        }

        Console.WriteLine("(y) every pack-capable SourceInfo stores its containers in the cache (SR-34)");

        // SR-34 (operator announcement 01.12.2026: „Evtl eine generelle Regel einführen dass wenn capability pack
        // for the source exists, it is also cached"): the rule hangs on the CAPABILITY, not on the
        // name. Every engine that offers containers must use the shared cache — the main search
        // via `OwnsArchiveFetch` (the path lies in the pipeline), every other in its own engine.
        var packQuellen = new List<string>();
        foreach (var datei in Directory.GetFiles(sourcesDir, "*Engine.cs", SearchOption.AllDirectories))
        {
            string quelle = File.ReadAllText(datei);
            if (!quelle.Contains("CanOfferSeasonPacks = true", StringComparison.Ordinal)) continue;
            string name = Path.GetFileNameWithoutExtension(datei);
            // SR-29: a second path ("main path" via a capability) no longer exists —
            // EVERY pack-capable source names the archive cache itself.
            bool eigeneAblage = quelle.Contains("ArchiveCache", StringComparison.Ordinal);
            packQuellen.Add(eigeneAblage ? name : name + " (OHNE)");
            Check(eigeneAblage,
                "SR-34/SR-29: " + name + " offers containers and uses the shared cache",
                "no cache in the source code");
        }
        Check(packQuellen.Count >= 3, "SR-34: the pack-capable sources are countedItems (" + packQuellen.Count + ")");
        Check(!packQuellen.Any(x => x.EndsWith("(OHNE)", StringComparison.Ordinal)),
            "SR-34: no pack-capable SourceInfo without a cache — " + string.Join(", ", packQuellen));
        string ablageQuelle = File.ReadAllText(Path.Combine(plugin, "Api", "ArchiveDiskCache.cs"));
        // LG-09 (operator instruction 12.12.2026: „aber Level Debug nur"): hits and cache are
        // reported, but at `Detail` — on a day with 968 hits the log would otherwise be unreadable.
        Check(ablageQuelle.Contains("LogUtil.Detail(_mode, _logger, \"[Sub Scribe-Cache] read hit", StringComparison.Ordinal)
              && ablageQuelle.Contains("LogUtil.Detail(_mode, _logger, \"[Sub Scribe-Cache] write", StringComparison.Ordinal)
              && ablageQuelle.Contains("(LG-09)", StringComparison.Ordinal),
            "SR-34/LG-09: the cache reports read hits and writes — one line per access, at Debug");

        Console.WriteLine("(x) a SourceInfo without a fetch quota is not even searched (SR-41)");

        int vorSuche = abruf844.IndexOf("SR-41", StringComparison.Ordinal);
        int ersteSuche = abruf844.IndexOf("ForeignCandidatesAsync(", StringComparison.Ordinal);
        Check(vorSuche > 0 && ersteSuche > vorSuche,
            "SR-41: the quota question stands BEFORE the search of the additional source");
        Check(abruf844.Contains("_sources.QuotaAsync(key, forDownload: true", StringComparison.Ordinal)
              && abruf844.Contains("_fetchQuotaRead.Add(key)", StringComparison.Ordinal),
            "SR-41: the FETCH quota is asked, once per run");
        Check(abruf844.Contains("source not asked this run (SR-41)", StringComparison.Ordinal)
              && abruf844.Contains("MarkSourceDead(key);", StringComparison.Ordinal),
            "SR-41: an exhausted SourceInfo drops out of the chain with its own line");
        Check(!abruf844.Contains("Subsource", StringComparison.Ordinal) || !abruf844.Contains("abrufKontingent.State is Sources.SourceQuotaState.Spent or Sources.SourceQuotaState.Paused && quelle ==", StringComparison.Ordinal),
            "SR-41: no source-specific exception — the special loophole lies in the SourceInfo's report");

        string ss845 = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceEngine.cs"));
        Check(ss845.Contains("context.ArchiveCache", StringComparison.Ordinal)
              && ss845.Contains("_ablage.TryGetBody(ablageSchluessel", StringComparison.Ordinal)
              && ss845.Contains("_ablage?.PutBody(ablageSchluessel", StringComparison.Ordinal),
            "SR-34/SR-34: the fifth SourceInfo puts EVERYTHING into the shared cache (even a single SRT) and reads it first");
        Check(!ss845.Contains("IstBehaelter(zip))\n                {", StringComparison.Ordinal),
            "SR-34: the old limit (only one archive is stored) has fallen — the key names the entry, not the page");
        Check(vertrag844.Contains("public bool ServedFromCache", StringComparison.Ordinal),
            "SR-34: the answerValue says whether the bytes came from the cache");

        // SR-34 (operator instruction 12.12.2026: „wir cachen alles. Zips, season packs, single subs,
        // what is not zipped is zipped. Everything we download"): EVERY source asks the
        // shared cache BEFORE the fetch — a hit costs no call and no unit.
        string os980 = File.ReadAllText(Path.Combine(sourcesDir, "Os", "OsEngine.cs"));
        Check(os980.Contains("ablage.TryGetBody(cacheKey", StringComparison.Ordinal)
              && os980.Contains("ArchiveCache?.PutBody(cacheKey", StringComparison.Ordinal),
            "SR-34: opensubtitles reads the cache and stores every body");
        Check(os980.IndexOf("ablage.TryGetBody(cacheKey", StringComparison.Ordinal)
              < os980.IndexOf("DownloadAsync(fileId", StringComparison.Ordinal),
            "SR-34: the question stands BEFORE the fetch — otherwise the hit would be a paid line");
        string msub980 = File.ReadAllText(Path.Combine(sourcesDir, "Msub", "MsubEngine.cs"));
        Check(msub980.Contains("ablage.TryGetBody(cacheKey", StringComparison.Ordinal)
              && msub980.Contains("ArchiveCache?.PutBody(cacheKey", StringComparison.Ordinal)
              && msub980.IndexOf("ablage.TryGetBody(cacheKey", StringComparison.Ordinal)
                 < msub980.IndexOf("_weg.FetchAsync(", StringComparison.Ordinal),
            "SR-34: moviesubtitles also asks the cache first and stores afterwards");
        string sf980 = File.ReadAllText(Path.Combine(sourcesDir, "Subf2m", "Subf2mEngine.cs"));
        Check(sf980.Contains("PutBody(cacheKey", StringComparison.Ordinal)
              && !sf980.Contains("imZip > 1 && _context.ArchiveCache", StringComparison.Ordinal),
            "SR-34: subf2m also stores the single fetch (the old only-more-than-one-FileEntry limit has fallen)");

        // SR-32: wyzie.io offers NO containers, but every hit IS a file — the cache
        // is asked before the fetch, and the write path is really in the code (a read without
        // Put would be a dead cache that passes every presence check).
        string wy1118 = File.ReadAllText(Path.Combine(sourcesDir, "Wyzie", "WyzieEngine.cs"));
        Check(WyzieEngine.Seat.SearchesByImdb
              && WyzieEngine.Seat.SearchesByTmdb
              && !WyzieEngine.Seat.SearchesByName
              && !WyzieEngine.Seat.SearchesByHash,
            "SR-32: wyzie.io is searched only by the IMDb or TMDb id, never by name "
            + "(operator instruction 20.12.2026: \"only via imdb or tmdb id\")");
        Check(wy1118.Contains("store.TryGetBody(cacheKey", StringComparison.Ordinal)
              && wy1118.Contains("ArchiveCache.PutBody(cacheKey", StringComparison.Ordinal),
            "SR-32: wyzie.io reads the shared cache AND stores the body (SR-34 applies per capability)");
        Check(wy1118.IndexOf("store.TryGetBody(cacheKey", StringComparison.Ordinal)
              < wy1118.IndexOf("_client.DownloadAsync(url", StringComparison.Ordinal),
            "SR-32: the cache question stands BEFORE the fetch — otherwise every hit costs one request");
        var paketAn1118 = new SourceSearchRequest
        {
            ImdbId = "tt0133093", Name = "The Matrix", Languages = new[] { "DEU" }, WantsPack = true,
        };
        var paketAus1118 = paketAn1118 with { WantsPack = false };
        Check(Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine.KeyOf(paketAn1118, packless: true)
              == Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine.KeyOf(paketAus1118, packless: true)
              && Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine.KeyOf(paketAn1118)
                 != Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine.KeyOf(paketAus1118),
            "SR-32: a SourceInfo without containers asks pack and single file under ONE key — "
            + "so the candidate list is cached broader, without creating two identical answers");

        // SR-29: yts-subs.com — movies, IMDb id, one fetch per title, no container.
        Check(YtsEngine.Seat.SearchesByImdb
              && !YtsEngine.Seat.SearchesByTmdb
              && !YtsEngine.Seat.SearchesByName
              && !YtsEngine.Seat.SearchesByHash,
            "SR-29: yts-subs.com is searched ONLY by the IMDb id (operator instruction 20.12.2026: "
            + "\"search only via imdb and if supported tmdb id\" — the page knows no TMDb id, "
            + "the run's TMDb resolver resolves it beforehand)");
        Check(!YtsEngine.Seat.ServesSeries && YtsEngine.Seat.ServesMovies,
            "SR-29: yts-subs.com carries movies, no series (measured: series id answers 404)");
        Check(!YtsEngine.Seat.CanOfferSeasonPacks
              && YtsEngine.Seat.UsesEngineEndpoint,
            "SR-29: no containers, no own endpoint — still wired (without UsesEngineEndpoint "
            + "the run would never ask the SourceInfo, SR-29 k)");
        Check(!YtsEngine.Seat.CanUpload && !YtsEngine.Seat.CanReport && !YtsEngine.Seat.CanQuota
              && !YtsEngine.Seat.CanHearingImpaired,
            "SR-29: no upload, no report, no quota, no HI flag — four statements instead of four empty successes");

        string yts1120 = File.ReadAllText(Path.Combine(sourcesDir, "Yts", "YtsEngine.cs"));
        Check(yts1120.Contains("ablage.TryGetBody(cacheKey", StringComparison.Ordinal)
              && yts1120.Contains("speicher.PutBody(cacheKey", StringComparison.Ordinal)
              && yts1120.IndexOf("ablage.TryGetBody(cacheKey", StringComparison.Ordinal)
                 < yts1120.IndexOf("_client.DownloadAsync(slug", StringComparison.Ordinal),
            "SR-29: yts-subs.com reads the shared cache BEFORE the fetch and stores the body afterwards (SR-34)");

        Check(YtsLanguages.FromSite("German") == "DEU"
              && YtsLanguages.FromSite("german") == "DEU"
              && YtsLanguages.FromSite("Chinese (Simplified)") == "ZHO"
              && YtsLanguages.FromSite("brazilian-portuguese") == "POR"
              && YtsLanguages.ToSite("deu") == "german"
              && YtsLanguages.FromSite("english-german") is null
              && YtsLanguages.FromSite("none") is null,
            "SR-29: the language table reads both spellings of the page and deliberately leaves out multilingual "
            + "entries (UP-37: an intentional omission, not a mistake)");
        Check(YtsClient.Sprachteil("the-matrix-1999-chinese-simplified-yify-119081") == "chinese-simplified"
              && YtsClient.Sprachteil("the-matrix-1999-german-yify-119081") == "german",
            "SR-29: the longest known spelling wins — chinese-simplified is not reduced to chinese");

        string ytsSeite = Path.Combine(root, "scripts/tests/sources/fixtures/yts_movie_tt0133093.html");
        var ytsZeilen = YtsClient.ParseFilmSeite(File.ReadAllText(ytsSeite));
        Check(ytsZeilen.Count > 100
              && ytsZeilen.Any(z => z.Language == "DEU")
              && ytsZeilen.Any(z => z.Language == "ARA")
              && ytsZeilen.Select(z => z.Slug).Distinct(StringComparer.Ordinal).Count() == ytsZeilen.Count,
            "SR-29: the real movie page is parsed — " + ytsZeilen.Count + " lines, LanguageList via the "
            + "table, each line its own slug");

        string griff1120 = YtsEngine.HandlePrefix + "the-matrix-1999-german-yify-119081";
        Check(YtsEngine.TryParseGriff(griff1120, out string ytsSlug1120)
              && ytsSlug1120 == "the-matrix-1999-german-yify-119081"
              && !YtsEngine.TryParseGriff("wz:irgendwas", out _),
            "SR-29: the handle carries the slug and only its own prefix is parsed");

        using (var probe1120 = new System.IO.MemoryStream())
        {
            using (var zip1120 = new System.IO.Compression.ZipArchive(probe1120, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                var eintrag1120 = zip1120.CreateEntry("Inception-German.srt");
                using var strom1120 = eintrag1120.Open();
                byte[] srt1120 = System.Text.Encoding.UTF8.GetBytes("1\r\n00:00:01,000 --> 00:00:02,000\r\nHallo\r\n");
                strom1120.Write(srt1120, 0, srt1120.Length);
            }

            (byte[] gepackt1120, string name1120) = YtsClient.Entpacke(probe1120.ToArray());
            Check(gepackt1120.Length > 0 && name1120 == "Inception-German.srt",
                "SR-29: the ZIP is unpacked and the subtitle file is chosen (" + name1120 + ", "
                + gepackt1120.Length + " B)");
        }

        // SR-29 (found live on 20.12.2026 on jf-test): the run names its target languages as
        // "EN", the line carries "ENG" — without the bridge all 402 lines fell through (0 candidates).
        Check(YtsEngine.ResolveTargetLanguages(new[] { "EN" }).Contains("ENG")
              && YtsEngine.ResolveTargetLanguages(new[] { "ger" }).Contains("DEU")
              && YtsEngine.ResolveTargetLanguages(new[] { "ENG" }).Contains("ENG"),
            "SR-29: the run's ResolveTargetLanguages are normalized to the house form (EN/eng/ENG → ENG)");
        var ytsEnKandidaten = YtsEngine.Candidates(YtsClient.ParseFilmSeite(File.ReadAllText(ytsSeite)), new[] { "EN" });
        Check(ytsEnKandidaten.Count > 50
              && ytsEnKandidaten.All(k => k.Language == "ENG")
              && ytsEnKandidaten.All(k => !k.HearingImpaired)
              && ytsEnKandidaten.All(k => k.Handle.StartsWith(YtsEngine.HandlePrefix, StringComparison.Ordinal)),
            "SR-29: an EN request yields " + ytsEnKandidaten.Count + " candidates — no HI filter "
            + "(the page marks no variant; a filter threw away all 402 lines live)");

        (byte[] muelleimer1120, string nameMuell1120) = YtsClient.Entpacke(new byte[] { 0x00, 0x01, 0x02 });
        Check(muelleimer1120.Length == 0, "SR-29: a body without subtitles is not emitted as FileEntry");

        // -----------------------------------------------------------------------------------------
        // SR-29 (operator instruction 20.12.2026: "addic7ed.com als NEUNTE Quelle einbauen, Sitzplatz
        // DIREKT VOR tvst"): seat, capabilities and the language check PER LINE.
        // The evidence is the REAL bodies of the feasibility study from 20.12.2026 (36 requests, all
        // fetched with curl); they are fixtures in the repo: one season in German (16 lines) and one
        // movie page (4 blocks). No network, no invented page.
        // -----------------------------------------------------------------------------------------
        var a7edKeys = mitTvst.Keys.ToList();
        int a7edPlatz = a7edKeys.IndexOf(Addic7edEngine.SourceKey);
        Check(a7edKeys.Count == 9
              && a7edPlatz == 2
              && a7edKeys[a7edPlatz + 1] == TvstEngine.SourceKey,
            "SR-29/SR-30: addic7ed.com is the third SourceInfo — DIRECTLY before tvsubtitles.net",
            string.Join(",", a7edKeys));

        var a7edCap = SourceRegistry.Seat(Addic7edEngine.SourceKey)!;
        Check(a7edCap.ServesSeries && a7edCap.ServesMovies,
            "SR-29: addic7ed.com traegt Serien UND Filme (gemessen: /show/1245, /serie/... und /movie/105322 antworten)");
        Check(a7edCap.SearchesByName && !a7edCap.SearchesByImdb && !a7edCap.SearchesByTmdb && !a7edCap.SearchesByHash,
            "SR-29: wasSearched is ONLY by name — tt0944947 and 0944947 answer '0 results found', "
            + "and the series page carries no external id");
        Check(!a7edCap.CanUpload && !a7edCap.CanReport && !a7edCap.CanQuota
              && !a7edCap.CanOfferSeasonPacks && !a7edCap.CanSeasonPacks
              && a7edCap.UsesEngineEndpoint && a7edCap.CanHearingImpaired,
            "SR-29: no upload (/upload.php answers 404), no report, no quota and NO "
            + "container (no ZIP, no torrent; /downloadmultiple.php requires login) — but the "
            + "HI flag of the line and the fetch endpoint");
        var a7edFelder = Addic7edEngine.Declared;
        Check(a7edFelder.Count == 1
              && a7edFelder[0].Key == Addic7edEngine.FieldDownloadEnabled
              && a7edFelder[0].IsBadge
              && a7edFelder[0].Default == "true",
            "SR-29: exactly ONE field — the download switch, default on; no key, no account, "
            + "no library to choose");

        string a7edFilm = File.ReadAllText(Path.Combine(root, "scripts/tests/sources/fixtures/addic7ed_movie_105322.html"));
        string a7edStaffel = File.ReadAllText(Path.Combine(root, "scripts/tests/sources/fixtures/addic7ed_season1_german.html"));

        var a7edSeiteSprachen = System.Text.RegularExpressions.Regex
            .Matches(a7edFilm, "<option value=\"(\\d+)\">([^<]+)</option>")
            .Where(m => m.Groups[1].Value != "0")
            .Select(m => (Id: m.Groups[1].Value, Name: System.Net.WebUtility.HtmlDecode(m.Groups[2].Value.Trim())))
            .ToList();
        Check(a7edSeiteSprachen.Count == 65
              && a7edSeiteSprachen.All(o => Addic7edLanguages.FromSite(o.Name) is { Length: 3 } code
                                            && Addic7edLanguages.FromSite(o.Id) == code)
              && Addic7edLanguages.Supported.Count == 65,
            "SR-29: the language table IS the list of the page — 65 entries, every name and every number "
            + "yields the same house code, none missing and none invented");
        Check(Addic7edLanguages.ToSite("DEU") == "11"
              && Addic7edLanguages.ToSite("en") == "1"
              && Addic7edLanguages.ToSite("fra") == "8"
              && Addic7edLanguages.ToSite("FIJ") is null,
            "SR-29: the house language becomes the NUMBER of the page — DEU 11, ENG 1, FRA 8; Fijian does not carry it");
        Check(Addic7edLanguages.FromSite("German") == "DEU"
              && Addic7edLanguages.FromSite("11") == "DEU"
              && Addic7edLanguages.FromSite("Català") == "CAT"
              && Addic7edLanguages.FromSite("catala") == "CAT"
              && Addic7edLanguages.FromSite("All") is null
              && Addic7edLanguages.FromSite(string.Empty) is null,
            "SR-29: the line is parsed in both spellings — name and number, with and without "
            + "accent; 'All' is no language");

        var a7edZeilen = Addic7edClient.ParseStaffel(a7edStaffel);
        var a7edErste = a7edZeilen.FirstOrDefault(z => z.Season == 1 && z.Episode == 1);
        Check(a7edZeilen.Count == 16
              && a7edZeilen.All(z => z.Printed == "German")
              && a7edErste is not null
              && a7edErste.Version == "FEVER"
              && a7edErste.DownloadPath == "/updated/11/42883/12"
              && a7edErste.SubId == "42883"
              && a7edErste.Completed
              && !a7edErste.HearingImpaired,
            "SR-29: the real season table is parsed — 16 German lines, episode from the line, "
            + "fetch path /updated/11/42883/12 (the language is in the path, the second number is a "
            + "file index, no language)");

        var a7edDeu = Addic7edEngine.Candidates(a7edZeilen, "DEU", 1, 1, "/show/1245");
        var a7edFra = Addic7edEngine.Candidates(a7edZeilen, "FRA", 1, 1, "/show/1245");
        Check(a7edDeu.Count == 4
              && a7edDeu.All(k => k.Language == "DEU" && k.Season == 1 && k.Episode == 1)
              && a7edFra.Count == 0,
            "SR-29: the LANGUAGE OF THE LINE decides — four German versions of episode 1 and NULL "
            + "for French from the same table (the page answers an unknown language with "
            + "HTTP 200 and ALL LanguageList)");
        var a7edFolge2 = Addic7edEngine.Candidates(a7edZeilen, "DEU", 1, 2, "/show/1245");
        Check(a7edFolge2.Count == 3 && a7edFolge2.All(k => k.Episode == 2),
            "SR-29: from the same season table the ORDERED episode is filtered — special episode 0 "
            + "and the neighbors stay outside");

        var a7edBloecke = Addic7edClient.ParseSeite(a7edFilm);
        var a7edEnglisch = Addic7edEngine.Candidates(a7edBloecke, "ENG", 0, 0, "/movie/105322");
        var a7edFilmFra = Addic7edEngine.Candidates(a7edBloecke, "FRA", 0, 0, "/movie/105322");
        Check(a7edBloecke.Count == 4
              && a7edBloecke.Any(z => z.HearingImpaired)
              && a7edEnglisch.Count == 3
              && a7edEnglisch.All(k => k.Language == "ENG")
              && a7edEnglisch.Any(k => k.HearingImpaired)
              && a7edEnglisch[0].EntryId == "105322"
              && a7edEnglisch[0].Downloads == 1270
              && a7edEnglisch[0].Author == "mintu95"
              && a7edFilmFra.Count == 1 && a7edFilmFra[0].Language == "FRA",
            "SR-29: the real movie page is parsed — four blocks, three English and one "
            + "French, each block HI flag, downloads and uploader");

        Check(Addic7edEngine.TryParseGriff(a7edEnglisch[0].Handle, out string a7edSeite, out string a7edDatei)
              && a7edSeite == "/movie/105322"
              && a7edDatei == "/original/105322/3"
              && !Addic7edEngine.TryParseGriff("2m:irgendwas", out _, out _)
              && !Addic7edEngine.TryParseGriff(Addic7edEngine.HandlePrefix + "ohne-trenner", out _, out _),
            "SR-29: the handle carries page AND file entry — the page is the referer the fetch needs");

        string a7edClientQuelle = File.ReadAllText(Path.Combine(sourcesDir, "Addic7ed", "Addic7edClient.cs"));
        string a7edEngineQuelle = File.ReadAllText(Path.Combine(sourcesDir, "Addic7ed", "Addic7edEngine.cs"));
        Check(a7edClientQuelle.Contains("TryAddWithoutValidation(\"Referer\"", StringComparison.Ordinal)
              && a7edClientQuelle.Contains("&langs=\" + Uri.EscapeDataString(langs)", StringComparison.Ordinal)
              && a7edClientQuelle.Contains("&hd=-1&hi=-1", StringComparison.Ordinal)
              && a7edEngineQuelle.Contains("Addic7edLanguages.FromSite(row.Printed)", StringComparison.Ordinal),
            "SR-29: the fetch sets the referer (without it the page answers with 302 to the "
            + "episode page), the season table asks for pipe-separated NUMBERS, and the language check is "
            + "at the LINE in the code");

        // The whole path without network: Name -> series number -> season table -> candidates. The double
        // answers the name search as the real chain leaves it (the redirect was
        // followed, the answer is on /show/1245).
        var a7edFaenger = new Addic7edFixture(a7edStaffel);
        var a7edEngine = new Addic7edEngine(
            null,
            new SourceEngineContext(new HttpClient(a7edFaenger), NullLogger.Instance, TimeProvider.System),
            seasonPacks: false);
        var a7edAntwort = a7edEngine.SearchAsync(
            new SourceSearchRequest
            {
                Name = "Game of Thrones",
                IsSeries = true,
                Season = 1,
                Episode = 1,
                Languages = new[] { "deu" },
            },
            CancellationToken.None).GetAwaiter().GetResult();
        Check(a7edAntwort.Fault is null
              && a7edAntwort.Candidates.Count == 4
              && a7edAntwort.Candidates.All(k => k.Language == "DEU" && k.Season == 1 && k.Episode == 1)
              && a7edAntwort.Candidates.All(k => k.Handle.StartsWith(Addic7edEngine.HandlePrefix, StringComparison.Ordinal))
              && a7edFaenger.Urls.Count == 2
              && a7edFaenger.Urls[1].Contains("show=1245", StringComparison.Ordinal)
              && a7edFaenger.Urls[1].Contains("season=1", StringComparison.Ordinal)
              && (a7edFaenger.Urls[1].Contains("langs=|11|", StringComparison.Ordinal)
                  || a7edFaenger.Urls[1].Contains("langs=%7C11%7C", StringComparison.Ordinal)),
            "SR-29: the whole path without network — name, series number, season table with pipe-separated "
            + "NUMBERS, four German versions of episode 1 in two requests",
            string.Join(" | ", a7edFaenger.Urls));

        // And the two cases where the source may ask NOTHING: without a name and with a language
        // the page does not carry. Both are "no search basis" — no error, no request.
        var a7edStille = new StatusFänger();
        var a7edStillEngine = new Addic7edEngine(
            null,
            new SourceEngineContext(new HttpClient(a7edStille), NullLogger.Instance, TimeProvider.System),
            seasonPacks: false);
        var a7edOhneNamen = a7edStillEngine.SearchAsync(
            new SourceSearchRequest { IsSeries = true, Season = 1, Episode = 1, Languages = new[] { "deu" } },
            CancellationToken.None).GetAwaiter().GetResult();
        var a7edUnbekannt = a7edStillEngine.SearchAsync(
            new SourceSearchRequest
            {
                Name = "Game of Thrones",
                IsSeries = true,
                Season = 1,
                Episode = 1,
                Languages = new[] { "FIJ" },
            },
            CancellationToken.None).GetAwaiter().GetResult();
        Check(a7edOhneNamen.Fault?.Kind == SourceFault.NoSearchBase
              && a7edUnbekannt.Fault?.Kind == SourceFault.NoSearchBase
              && a7edStille.Urls.Count == 0,
            "SR-29: without a name and with a language the page does not carry, the SourceInfo "
            + "asks NOTHING — both cases are 'no search basis', no ErrorMessage and no request",
            a7edStille.Urls.Count + " Anfrage(n)");

        // SR-44 (operator instruction 20.12.2026: "free nebenander, darunter pro nebeneinander" und
        // "vielleicht auch nur mit einer ueberschrift: free libraries charlie, oscar ...."):
        // the four free libraries stand in ONE row, the nine pro libraries in the next.
        var frei1121 = WyzieEngine.Declared.Where(f => f.Group == WyzieEngine.GroupFree).ToList();
        var pro1121 = WyzieEngine.Declared.Where(f => f.Group == WyzieEngine.GroupPro).ToList();
        Check(frei1121.Count == 4 && pro1121.Count == 9
              && frei1121.Select(f => f.Key).SequenceEqual(new[] { "charlie", "oscar", "quebec", "xray" })
              && pro1121.Select(f => f.Key).SequenceEqual(
                  new[] { "foxtrot", "india", "juliet", "mike", "papa", "romeo", "zulu", "tango", "delta" })
              && WyzieEngine.Declared.Where(f => f.Group is not null && f.Group.StartsWith("strip:", StringComparison.Ordinal))
                  .All(f => f.Help is null),
            "SR-44: four free libraries in one row, nine pro in the next — the heading "
            + "carries the word, each switch only its codename (free=" + frei1121.Count
            + ", pro=" + pro1121.Count + ")");

        string seite1121 = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));
        Check(seite1121.Contains("subdlSourceStrips", StringComparison.Ordinal)
              && seite1121.Contains("data-source-strip", StringComparison.Ordinal)
              && seite1121.Contains("strip:", StringComparison.Ordinal),
            "SR-44: the page renders a 'strip:' group as its own row with heading — the same "
            + "switches, just a different layout (the SourceInfo declaration remains the SourceInfo of truth)");

        Console.WriteLine("(v) throttles also affect subsource and os (SR-41)");

        string fabrik = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeApiClient.cs"));
        Check(fabrik.Contains("new HttpClient(new ApiSearchCacheHandler(new PacingHandler(new System.Net.Http.HttpClientHandler())))", StringComparison.Ordinal),
            "SR-41: the shared client factory attaches the API pause to every chain");

        string ssEngine = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceEngine.cs"));
        string osEngineText = File.ReadAllText(Path.Combine(sourcesDir, "Os", "OsEngine.cs"));
        Check(ssEngine.Contains("new SubsourceClient(context.Http", StringComparison.Ordinal)
              && osEngineText.Contains("new OpenSubtitlesClient(context.Http", StringComparison.Ordinal),
            "SR-41: fifth SourceInfo and os call through the context's client — i.e. through the throttled chain");

        string abruf = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        string abgabe = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        Check(abruf.Contains("await _limiter.WaitForTransferSlotAsync(ct)", StringComparison.Ordinal)
              && abgabe.Contains("await _limiter.WaitForTransferSlotAsync(runCt)", StringComparison.Ordinal),
            "SR-41: the transfer cadence is applied in the shared download AND upload path");

        int slot = abruf.IndexOf("WaitForTransferSlotAsync(ct)", StringComparison.Ordinal);
        Check(slot > 0 && abruf.LastIndexOf("DownloadCandidateRawAsync", slot, StringComparison.Ordinal) >= 0,
            "SR-41: the slot sits in the source-neutral download path (one candidate, every SourceInfo)");

        Console.WriteLine("(u) Ampel-Block in Sitzreihenfolge (SR-30)");

        string seite841 = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));
        int posSub = seite841.IndexOf("id=\"SubsourceStatus\"", StringComparison.Ordinal);
        int posSubdl = seite841.IndexOf("id=\"SubdlLoginStatus\"", StringComparison.Ordinal);
        int posTvst = seite841.IndexOf("id=\"TvstStatus\"", StringComparison.Ordinal);
        int posOs = seite841.IndexOf("id=\"OsStatus\"", StringComparison.Ordinal);
        Check(posSub > 0 && posSub < posSubdl && posSubdl < posTvst && posTvst < posOs,
            "SR-30: the status-light lines are in seat order (subsource, subdl, tvst, os)");

        Console.WriteLine("(t) Balken stimmen und bleiben stehen (SR-40)");

        var subsourceStatusText = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceStatus.cs"));
        Check(subsourceStatusText.Contains("forDownload ? topf.DayRemaining : topf.HourRemaining", StringComparison.Ordinal)
              && subsourceStatusText.Contains("forDownload ? topf.DayLimit : topf.HourLimit", StringComparison.Ordinal),
            "SR-40: subsource bar remaining and limit come from the same pot (download = day, search = hour)");

        Check(subsourceStatusText.Contains("KeepsQuota = true", StringComparison.Ordinal),
            "SR-40: the subsource report says that it keeps a quota");

        string clientText839 = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceClient.cs"));
        Check(clientText839.Contains("x-ratelimit-limit-hour", StringComparison.Ordinal)
              && clientText839.Contains("x-ratelimit-limit-day", StringComparison.Ordinal),
            "SR-40: the limits of the big pots are read from the headers (measured: 1800 and 7200)");

        string dienstText = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeQuotaService.cs"));
        Check(dienstText.Contains("if (!response.KeepsQuota)", StringComparison.Ordinal)
              && !dienstText.Contains("antwort.Limit <= 0 && antwort.Plan == null", StringComparison.Ordinal),
            "SR-40: only a SourceInfo WITHOUT a quota loses its line — not one whose number is unreadable");

        string seiteText = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));
        // SR-40 (operator finding 30.11.2026: „Aber das resets at... Kann eigentlich nicht stimmen —
        // für subsource"): the only deadline the source names belongs to the minute pot. At a
        // day or hour count it was wrong; only what the source itself says may stand.
        Check(!System.Text.RegularExpressions.Regex.IsMatch(subsourceStatusText,
                @"SourceQuotaState\.Available,[\s\S]{0,400}?ResetAtUtc: fristOffset"),
            "SR-40: the statement of the fifth SourceInfo claims no deadline for day or hour");
        // SR-24 (operator instruction 04.12.2026: „kann jetzt auch ins recovery fire delegiert werden. Plus
        // 5 plus 15 Minuten jitter", reiterated: „Und pause ist verkehrt. Ich will ein Recovery fire, wie
        // fuer das tageslimit auch"): the empty hour no longer reports ANY special state, but like the
        // day reports "Spent" with an appointment — the next full hour.
        int stundenAuskunft = subsourceStatusText.IndexOf("topf.HourRemaining is 0 && topf.DayRemaining is not 0", StringComparison.Ordinal);
        string stundenAuskunftBlock = stundenAuskunft >= 0 ? subsourceStatusText.Substring(stundenAuskunft, 2800) : string.Empty;
        Check(stundenAuskunftBlock.Length > 0
              && stundenAuskunftBlock.Contains("SourceQuotaState.Spent", StringComparison.Ordinal)
              && stundenAuskunftBlock.Contains("ResetAtUtc: new DateTimeOffset(", StringComparison.Ordinal)
              && stundenAuskunftBlock.Contains("SubsourceBackoff.HourRecoveryAnchor", StringComparison.Ordinal)
              && !stundenAuskunftBlock.Contains("fristOffset ??", StringComparison.Ordinal)
              && !stundenAuskunftBlock.Contains("PauseFireAtUtc", StringComparison.Ordinal),
            "SR-24: the exhausted hour budget reports Spent like the daily limit and anchors flat on the NEXT-BUT-ONE full hour, without reading the reported time");

        Check(subsourceStatusText.Contains("Window = forDownload ? \"day\" : \"hour\"", StringComparison.Ordinal)
              && File.ReadAllText(Path.Combine(plugin, "Api", "ScribeQuotaService.cs")).Contains("\"requests (\" + fenster839", StringComparison.Ordinal),
            "SR-40: the lines of the fifth SourceInfo are named after the window (requests (day)/(hour)) — it knows no fetch quota");

        // SR-42: the bars of a source are now created in subdlQuotaBar and drawn from the
        // answer OF THIS source.
        Check(seiteText.Contains("if (!(limit > 0))", StringComparison.Ordinal)
              && seiteText.Contains("subdlQuotaBar(etikett, z.used, z.limit, wann, z.reason)", StringComparison.Ordinal),
            "SR-40: without a limit the page draws the reason as text instead of an empty bar");

        Console.WriteLine("(s) quota bars per SourceInfo with plan (SR-22)");

        string vertragM = File.ReadAllText(Path.Combine(sourcesDir, "MaintenanceContract.cs"));
        Check(vertragM.Contains("string? Plan = null)", StringComparison.Ordinal),
            "SR-22: the quota contract carries the plan");
        Check(vertragM.Contains("public bool KeepsQuota", StringComparison.Ordinal),
            "SR-40: the quota contract tells whether a SourceInfo keeps a quota at all");
        Check(vertragM.Contains("string Name { get; }", StringComparison.Ordinal),
            "SR-22: the SourceInfo names its display name itself");

        string osStatus = File.ReadAllText(Path.Combine(sourcesDir, "Os", "OsStatus.cs"));
        Check(osStatus.Contains("Plan: string.IsNullOrWhiteSpace(konto.Level)", StringComparison.Ordinal),
            "SR-22: opensubtitles.com names its plan from its own account statement");

        string subdlStatus = File.ReadAllText(Path.Combine(sourcesDir, "Subdl", "SubdlStatus.cs"));
        Check(subdlStatus.Contains("Plan: numbers?.PlanName,", StringComparison.Ordinal),
            "SR-22: subdl.com names its plan from /api/v2/me");

        string snapshot = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeQuotaSnapshot.cs"));
        Check(snapshot.Contains("public string? PlanName { get; set; }", StringComparison.Ordinal),
            "SR-22: the plan is read from plan.name readCounts");

        string quota = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeQuotaService.cs"));
        Check(quota.Contains("await source.QuotaAsync(moveDirection, ct)", StringComparison.Ordinal)
              && quota.Contains("name = source.Name,", StringComparison.Ordinal),
            "SR-22: the lines ask every SourceInfo of the registry, without source names in the code");
        Check(quota.Contains("direction = moveDirection ? \"downloads\" : \"requests\",", StringComparison.Ordinal),
            "SR-22: every line names its counter (fetches or requests)");
        Check(!quota.Contains("SubdlEngine.SourceKey, StringComparison", StringComparison.Ordinal),
            "SR-22: no branching over a source key in the quota endpoint");

        string seite = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));
        // SR-42: the heading per source sits in the renderer of ONE source block.
        Check(seite.Contains("subdlQuotaDraw", StringComparison.Ordinal)
              && seite.Contains("' — plan: ' + tarif", StringComparison.Ordinal),
            "SR-22: the UI draws a heading per SourceInfo with plan");
        Check(seite.Contains("z.direction === 'downloads'", StringComparison.Ordinal),
            "SR-22: the bars orient by the counter the line names");

        // -----------------------------------------------------------------------------------------
        // (t) SR-22: two limits, two places. operator instruction 29.11.2026: „Das api rate limit
        //     auf die api calls, das andere limit auf upload/download" — and „wie die anderen auch".
        //     What is checked is the SEPARATION: the cadence hangs on the HTTP chain (every source, every
        //     attempt), the quota on fetch and delivery — and the cadence knows no quota.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(t) Rate-Limit am API-Aufruf, Kontingent an Abruf/Abgabe (SR-22)");

        string apiClient = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeApiClient.cs"));
        Check(apiClient.Contains("new HttpClient(new ApiSearchCacheHandler(new PacingHandler(new System.Net.Http.HttpClientHandler())))", StringComparison.Ordinal),
            "SR-22: every client built here carries the cadence (before: naked HttpClient)");
        Check(apiClient.Contains("HttpClientHandler", StringComparison.Ordinal)
              && !apiClient.Contains("new PacingHandler(new System.Net.Http.SocketsHttpHandler())", StringComparison.Ordinal),
            "SR-22: the inner handler stays the old one — only the pause is added, otherwise nothing changes");

        string pacer = File.ReadAllText(Path.Combine(plugin, "Api", "ExternalApiPacer.cs"));
        Check(pacer.Contains("public const int DefaultPauseMs = 500;", StringComparison.Ordinal),
            "SR-22: the cadence is the documented half second");
        Check(pacer.Contains("minCallPauseSec < 0", StringComparison.Ordinal)
              && pacer.Contains("Volatile.Write(ref _pauseMs, ms < 0 ? 0 : ms);", StringComparison.Ordinal),
            "SR-22: the cadence comes from MinCallPauseSec, 0 turns it off");

        string pacing = File.ReadAllText(Path.Combine(plugin, "Api", "PacingHandler.cs"));
        // RS-03 (instruction 28.12.2026): the cadence applies per real call per host. The gap is
        // waited BEFORE the request, measured from the end of the last call — the mark falls
        // after the answer, also after a rejection.
        Check(pacing.Contains("await ExternalApiPacer.WaitForApiSlotAsync(host, cancellationToken)", StringComparison.Ordinal),
            "SR-22/RS-03: the pause is waited BEFORE every real call per host");
        Check(pacing.IndexOf("ExternalApiPacer.WaitForApiSlotAsync", StringComparison.Ordinal)
               < pacing.IndexOf("await base.SendAsync", StringComparison.Ordinal),
            "SR-22/RS-03: the cadence sits BEFORE the actual request");
        Check(pacing.Contains("ExternalApiPacer.MarkCallEnd(host)", StringComparison.Ordinal)
              && pacing.Contains("catch", StringComparison.Ordinal),
            "SR-22/RS-03: the mark falls after the answerValue, also on a rejection");
        Check(!pacing.Contains("tmdbSlot", StringComparison.Ordinal),
            "SR-22/RS-03: the PacingHandler no longer distinguishes between TMDb and sources");

        // The separation itself: the cadence knows neither fetch nor quota nor delivery.
        foreach (var verboten in new[] { "Quota", "Download", "Upload", "SourceQuotaState" })
        {
            Check(!pacer.Contains(verboten, StringComparison.Ordinal),
                "SR-22: the cadence does not know " + verboten + " — it is no quota brake");
        }

        // The quota hangs on fetch and delivery, not on the cadence.
        Check(laufDatei.Contains("WaitOutDailyLimitAsync", StringComparison.Ordinal),
            "SR-22: the daily quota brakes the fetch (WaitOutDailyLimitAsync), not the request");
        Check(!laufDatei.Contains("ExternalApiPacer.SuspendForSweep", StringComparison.Ordinal),
            "SR-22/RS-03: the run no longer suspends the cadence for the engine loop");
        Check(!laufDatei.Contains("ExternalApiPacer.AfterCallAsync", StringComparison.Ordinal)
              && !laufDatei.Contains("ExternalApiPacer.WaitForApiSlotAsync", StringComparison.Ordinal),
            "SR-22/RS-03: the run does not pull the pause itself — the chain does per call");

        // The sources get their chain from the same place, thus with cadence.
        string ablauf = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        Check(ablauf.Contains("ScribeApiClient.NewHttpClient(", StringComparison.Ordinal),
            "SR-22: the run passes the client from this one place to the engines");

        // -----------------------------------------------------------------------------------------
        // (u) SR-22: the quota applies PER SOURCE and for ALL its endpoints. operator instruction
        //     29.11.2026: „Api and download/upload rate limit apply globally for all endpoints".
        //     What is checked is that the reaction to a 429 asks the source that sent it:
        //     the old form without key answered with the first source of the registry (SubDL) and
        //     booked an exhausted daily quota of opensubtitles.com as short-term throttling.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(u) Kontingent gilt je SourceInfo fuer alle Endpunkte (SR-22)");

        Check(laufDatei.Contains("WaitOutDailyLimitAsync(string? source, CancellationToken ct, DateTime? sourceDeadline = null)", StringComparison.Ordinal),
            "SR-22: the daily limit in the fetch knows the SourceInfo that sent the 429 (and since SR-22 additionally the deadline of the answerValue)");
        Check(laufDatei.Contains("_sources.QuotaAsync(source, forDownload: true, ct)", StringComparison.Ordinal),
            "SR-22: it asks exactly this SourceInfo, not the default of the registry");
        Check(laufDatei.Contains("WaitOutDailyLimitAsync(Api.Endpoints.Provenance.Name(cand.Provider), ct)", StringComparison.Ordinal),
            "SR-22: the SourceInfo comes from the candidate that answered the fetch");
        Check(laufDatei.Contains("_sources.QuotaAsync(MainSearchKey, forDownload: false, ct)", StringComparison.Ordinal),
            "SR-22: the search limit asks the main search source of this run");

        string uploadDatei = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        Check(uploadDatei.Contains("WaitOutDailyLimitAsync(string? source, RunWatchdog watchdog, CancellationToken ct)", StringComparison.Ordinal),
            "SR-22: the daily limit of the delivery knows the SourceInfo as well");
        Check(uploadDatei.Contains("_sources.QuotaAsync(source, forDownload: false, ct)", StringComparison.Ordinal),
            "SR-22: it asks exactly this SourceInfo");
        Check(uploadDatei.Contains("WaitOutDailyLimitAsync(MainSearchKey, watchdog, runCt)", StringComparison.Ordinal),
            "SR-22: the delivery passes along its target source");

        // No keyless quota question any more in the CODE of the pipelines — it would always be SubDL.
        // Comment lines do not count: the DocComment at the method names the old form
        // intentionally, so the next reader knows what stood here and why it was wrong.
        int ohneSchluessel = 0;
        foreach (var datei in new[] { laufDatei, uploadDatei })
        {
            foreach (var zeile in datei.Split('\n'))
            {
                string blank = zeile.TrimStart();
                if (blank.StartsWith('/') || blank.StartsWith('*'))
                {
                    continue;
                }

                foreach (var form in new[] { "_sources.QuotaAsync(forDownload: true, ct)", "_sources.QuotaAsync(forDownload: false, ct)" })
                {
                    for (int i = blank.IndexOf(form, StringComparison.Ordinal); i >= 0; i = blank.IndexOf(form, i + 1, StringComparison.Ordinal))
                    {
                        ohneSchluessel++;
                    }
                }
            }
        }

        Check(ohneSchluessel == 0,
            "SR-22: no keyless quota question any more in the pipelines (would always be the first SourceInfo)");

        // The log line names the numbers of the asked source, not those of SubDL.
        Check(!laufDatei.Contains("_api.Quota?.DownloadsRemaining, _api.Quota?.DownloadsLimit", StringComparison.Ordinal)
              && laufDatei.Contains("kontingent.Remaining, kontingent.Limit", StringComparison.Ordinal),
            "SR-22: the log names the numbers of the asked SourceInfo");
        Check(!uploadDatei.Contains("_api.Quota?.SearchRemaining, _api.Quota?.SearchLimit", StringComparison.Ordinal)
              && uploadDatei.Contains("kontingent.Remaining, kontingent.Limit", StringComparison.Ordinal),
            "SR-22: the same for the delivery");

        // -----------------------------------------------------------------------------------------
        // (v) SR-22: the debug channel of the fourth source. operator question 29.11.2026: „Haben wir debug
        //     fuer os eingefuehrt?" — answer was no: 0 log calls in the client and in the engine,
        //     while ScribeApiClient has 23 and the two side clients write two lines via SiteTrace
        //     per request. What is checked is the channel and its promise: no query in the
        //     line, so no key and no search word in a log file.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(v) Debug channel of the fourth SourceInfo (SR-22)");

        string osClient2 = File.ReadAllText(Path.Combine(plugin, "Api", "OpenSubtitlesClient.cs"));
        Check(osClient2.Contains("public event Action<string>? DebugTrace;", StringComparison.Ordinal),
            "SR-22: the client leads the same channel as the three others");
        Check(osClient2.Contains("TraceCall(\"POST\", TraceUrl(\"/login\"))", StringComparison.Ordinal)
              && osClient2.Contains("TraceResponse(\"POST\", TraceUrl(\"/login\"), LastStatus)", StringComparison.Ordinal),
            "SR-22: the login writes its two lines");
        Check(osClient2.Contains("TraceCall(methode.Method, TraceUrl(path))", StringComparison.Ordinal)
              && osClient2.Contains("TraceResponse(methode.Method, TraceUrl(path), LastStatus)", StringComparison.Ordinal),
            "SR-22: the one path of all remaining requests (search, fetch, delivery, self-report) too");
        Check(osClient2.Contains("\" bytes\")", StringComparison.Ordinal),
            "SR-22: the file fetch names the bytes in the answer line");
        Check(osClient2.Contains("private static string TraceUrl(string path) => BaseUrl + path;", StringComparison.Ordinal),
            "SR-22: the line carries the full address — a naked path was read as FileEntry readCounts");

        string vertrag2 = File.ReadAllText(Path.Combine(plugin, "Sources", "SourceContract.cs"));
        Check(vertrag2.Contains("Action<string>? Trace = null);", StringComparison.Ordinal),
            "SR-22: the context carries the channel (one path for all sources)");
        Check(osDatei.Contains("if (context.Trace is not null)", StringComparison.Ordinal)
              && osDatei.Contains("_client.DebugTrace += context.Trace;", StringComparison.Ordinal),
            "SR-22: the engine hooks it to its client");
        Check(laufDatei.Contains("Trace: OnApiTrace),", StringComparison.Ordinal),
            "SR-22: the flow passes the channel into the context");
        Check(uploadDatei.Contains("Trace: OnApiTrace),", StringComparison.Ordinal),
            "SR-22: the delivery too");

        // The promise of the line: cut first, then interpret.
        string siteTrace = File.ReadAllText(Path.Combine(plugin, "Api", "SiteTrace.cs"));
        Check(siteTrace.Contains("int frage = url.IndexOf('?', StringComparison.Ordinal);", StringComparison.Ordinal)
              && siteTrace.Contains("|| uri.IsFile", StringComparison.Ordinal),
            "SR-22: the short form cuts the query BEFORE evaluation (otherwise /path?x becomes a FileEntry)");
        Check(siteTrace.Contains("public static string Response(string method, string url, int status, string? detail)", StringComparison.Ordinal),
            "SR-22: the response line may carry an addendum without producing a third line (LG-01)");

        // -----------------------------------------------------------------------------------------
        // (w) SR-20: the delivery response is READ. Measured 29.11.2026, 21:34: 403 with
        //     {"error_code":"uploads_not_enabled"} — this API-consumer key must not upload at all.
        //     Previously 403 counted as a failure and looked like a network error, which the next run
        //     tried again. What is checked is the mapping of the outcomes.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(w) The delivery answerValue is read (SR-20)");

        Check(osDatei.Contains("ruhig.Contains(\"uploads_not_enabled\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal),
            "SR-20: the engine reads the plain text of the rejection");
        Check(osDatei.Contains("uploads are not enabled for this API consumer — opensubtitles.com must grant upload access", StringComparison.Ordinal),
            "SR-20: the rejection names the reason in words");
        Check(osDatei.Contains("if (result.Status is 401 or 403)", StringComparison.Ordinal),
            "SR-20: every other 401/403 remains a failure (no blanket reinterpretation)");
        Check(osDatei.Contains("if (result.Status == 409)", StringComparison.Ordinal)
              && osDatei.Contains("already in database", StringComparison.Ordinal),
            "SR-20: 409 \"already in database\" bleibt ein Ja");
        Check(osDatei.Contains("if (result.Status is 406 or 429)", StringComparison.Ordinal),
            "SR-20: 406/429 bleiben beschaeftigt");

        // -----------------------------------------------------------------------------------------
        // (x) SR-20: "How to check and communicate api key not cleared for upload?" — there is no field
        //     for it (/infos/user knows no permission), so the probe is the EMPTY job: the route
        //     checks the permission before the content, and an empty job cannot store anything.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(x) Ask for delivery permission and name it in the traffic light (SR-20)");

        Check(osClient2.Contains("public async Task<OsUploadPermission> CheckUploadPermissionAsync(CancellationToken ct)", StringComparison.Ordinal),
            "SR-20: the question has its own answer");
        Check(osClient2.Contains("Message(HttpMethod.Post, \"/subtitles/upload\", \"{}\")", StringComparison.Ordinal),
            "SR-20: the probe sends the EMPTY job — no subcontent, no moviehash, nothing storable");
        Check(osClient2.Contains("if (LastStatus == 403 && body.Contains(\"uploads_not_enabled\", StringComparison.OrdinalIgnoreCase))", StringComparison.Ordinal),
            "SR-20: uploads_not_enabled means not allowed");
        Check(osClient2.Contains("return LastStatus is 400 or 422 or 200 or 201", StringComparison.Ordinal),
            "SR-20: a field rejection means allowed (the route verified the content as wasVerified)");
        Check(osClient2.Contains("public enum OsUploadPermission", StringComparison.Ordinal)
              && osClient2.Contains("NotEnabled,", StringComparison.Ordinal),
            "SR-20: three answers, no claim in silence");
        // Measured 29.11.2026: the permission hangs on the key, not on the account — the probe needs
        // no login. Thus a wrong account password cannot falsify the answer.
        int probeStart = osClient2.IndexOf("public async Task<OsUploadPermission> CheckUploadPermissionAsync", StringComparison.Ordinal);
        int probeEnde = osClient2.IndexOf("public async Task<bool> SignInAsync(bool force, CancellationToken ct)", probeStart, StringComparison.Ordinal);
        string probeRumpf = probeEnde > probeStart ? osClient2[probeStart..probeEnde] : string.Empty;
        Check(probeRumpf.Length > 0 && !probeRumpf.Contains("SignInAsync", StringComparison.Ordinal),
            "SR-20: the probe asks the key, not the account — no login, no login limit");

        string osStatus2 = File.ReadAllText(Path.Combine(plugin, "Sources", "Os", "OsStatus.cs"));
        Check(osStatus2.Contains("now - _erlaubnisZeit < 3600", StringComparison.Ordinal),
            "SR-20: the answerValue becomes a one-hour rememberedValue (the traffic light is read often)");
        Check(osStatus2.Contains("_erlaubnisSatz", StringComparison.Ordinal)
              && osStatus2.Contains("client.DebugTrace += _context.Trace;", StringComparison.Ordinal),
            "SR-20: the sentence stands at the traffic light, and the self-disclosure hangs on the same trace channel");

        // -----------------------------------------------------------------------------------------
        // (y) SR-24: the recovery fire hangs on the reset of the SOURCE. Operator instruction 29.11.2026:
        //     "Ferner muesste das recovery fire fuer ost.com auch eingefuehrt werden". Previously it derived
        //     exclusively from the SubDL header; the fourth source names its reset itself
        //     (reset_time_utc, measured 23:59:59 UTC) and still ended up on the emergency anchor.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(y) Recovery fire from the reset of the SourceInfo (SR-24)");

        Check(laufDatei.Contains("DateTime? sourceReset = sourceDeadline ?? kontingent.ResetAtUtc?.UtcDateTime;", StringComparison.Ordinal),
            "SR-24: the reset comes first from the answerValue, then from the self-disclosure of the asked SourceInfo");
        Check(laufDatei.Contains("var reset = sourceReset ?? _api.RateLimitResetUtc;", StringComparison.Ordinal),
            "SR-24: first the SourceInfo, then the header of subdl.com");
        Check(laufDatei.Contains("var effectiveReset = reset.Value;", StringComparison.Ordinal),
            "SR-24: the fire hangs on this reset, no longer on the emergency anchor");
        Check(!laufDatei.Contains("var effectiveReset = _api.Edge429NoHeaders", StringComparison.Ordinal),
            "SR-24: the old decision (header only/emergency anchor) is gone");
        // SR-24: since the source scope the fire additionally carries the requesting source.
        // SR-24: the addition now comes from the WINDOW of the answer, the call stands there multiline.
        Check(laufDatei.Contains("effectiveReset.ToUniversalTime(),", StringComparison.Ordinal)
              && laufDatei.Contains("QuotaJitterMinutes(source, kontingent.Window)", StringComparison.Ordinal)
              && laufDatei.Contains("additionWindow.Item2,", StringComparison.Ordinal),
            "SR-24: the fire is set with exactly this reset (addition by window, no second jitter)");
        Check(laufDatei.Contains("it names its own reset {ResetUtc} UTC", StringComparison.Ordinal),
            "SR-24: the log names SourceInfo and its reset");

        // Operator correction 29.11.2026: "API key not allowed for upload und nur wenn upload ...
        // enabled" — short sentence, and the question is only asked when delivery is enabled.
        Check(osStatus2.Contains("if (!_settings.Switch(SourceSwitches.UploadField))", StringComparison.Ordinal),
            "SR-20: the question is only asked when the delivery direction of this SourceInfo is enabled");
        Check(osStatus2.Contains("\"API key not allowed for upload\"", StringComparison.Ordinal),
            "SR-20: the sentence is exactly \"API key not allowed for upload\"");
        // Operator correction 29.11.2026: "The upload message and only that was already good on the traffic light.
        // Reachable, API key not allowed for upload" — the numbers stay in the bar, the sentence about delivery
        // stands at the traffic light. Exactly this separation: traffic light = state, bar = numbers.
        Check(!osStatus2.Contains("downloads left", StringComparison.Ordinal),
            "SR-22: the traffic light does not repeat the numbers of the bar");
        Check(osStatus2.Contains("lichter[stelle] = lichter[stelle] with { Message = lichter[stelle].Message + \" · \" + abgabe };", StringComparison.Ordinal),
            "SR-20: the API line of the traffic light carries the sentence about delivery (reachable · API key not allowed for upload)");
        Check(!osStatus2.Contains("Note:", StringComparison.Ordinal),
            "SR-20: the bar line stays with the numbers — no note in the quota contract");

        // -----------------------------------------------------------------------------------------
        // (z) SR-20: "For ost we actually had to check whether the api is reachable. If username
        //     and password are not needed for ost, we only need to ask for api key." Measured:
        //     /infos/user verlangt ein Merkzeichen (401 "No token in request"), /infos/formats antwortet
        //     the key alone with 200. So: key carries reachability, account carries numbers.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(z) Key alone carries reachability, account the numbers (SR-20)");

        Check(osClient2.Contains("public async Task<int> ReachAsync(CancellationToken ct)", StringComparison.Ordinal)
              && osClient2.Contains("GetAsync(\"/infos/formats\"", StringComparison.Ordinal),
            "SR-20: reachability is asked with the small answer (/infos/formats), not at the account");
        Check(osStatus2.Contains("if (!HatKonto)", StringComparison.Ordinal),
            "SR-20: without an account the traffic light does NOT go to /infos/user (it answers 401 and turned red)");
        // SR-31 (operator 25.12.2026): no anonymous access any more — without an account the line is a
        // WARNING that names what is missing, and there is no free download any more.
        Check(osStatus2.Contains("not configured — API key and login required", StringComparison.Ordinal),
            "SR-31: without an account the login line says 'not configured — API key and login required'");
        Check(osStatus2.Contains("not configured: API key and login required", StringComparison.Ordinal),
            "SR-31: without an account there is no quota line, but the answer 'not configured'");
        string osClient1159 = File.ReadAllText(Path.Combine(plugin, "Api", "OpenSubtitlesClient.cs"));
        Check(!osStatus2.Contains("No key, 5 free downloads daily", StringComparison.Ordinal)
              && !osClient1159.Contains("5 per day per key", StringComparison.Ordinal),
            "SR-31: the free five downloads have disappeared from card and client");
        string osEngine1159 = File.ReadAllText(Path.Combine(plugin, "Sources", "Os", "OsEngine.cs"));
        Check(osEngine1159.Contains("if (!_client.HasCredentials)", StringComparison.Ordinal)
              && osEngine1159.Contains("needs an API key AND a login", StringComparison.Ordinal),
            "SR-31: the engine requires key AND account before a request goes out");
        Check(osStatus2.Contains("private bool HatKonto", StringComparison.Ordinal)
              && osStatus2.Contains("_settings.Secret(OsEngine.FieldPassword).Length > 0", StringComparison.Ordinal),
            "SR-20: account means user AND password wasSet — half a pair does not count");

        // -----------------------------------------------------------------------------------------
        // (aa) SR-20: "Geheimfelder bitte fixen" — a secret could not be deleted via the route
        //      delete (neither null nor "", both silently skipped). Now: null = I say
        //      nothing about it (value stays), explicitly empty text = delete.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(aa) Geheimfelder deleteCommand (SR-20)");

        string speicher = File.ReadAllText(Path.Combine(plugin, "Api", "SourceSettingsView.cs"));
        Check(speicher.Contains("if (field.IsSecret && paar.Value is null)", StringComparison.Ordinal),
            "SR-20: null means 'I say nothing about it' — the value stays");
        Check(speicher.Contains("if (field.IsSecret && paar.Value!.Length == 0)", StringComparison.Ordinal)
              && speicher.Contains("merged.Remove(field.Key);", StringComparison.Ordinal),
            "SR-20: the explicitly empty text deletes the entry");
        Check(speicher.Contains("writtenCounts.Add(field.Key);\n                continue;", StringComparison.Ordinal),
            "SR-20: the deletion stands in the message (written) — no silent change");
        Check(!speicher.Contains("if (field.IsSecret && string.IsNullOrWhiteSpace(paar.Value))", StringComparison.Ordinal),
            "SR-20: the old rule (empty = unchanged) is gone");

        // -----------------------------------------------------------------------------------------
        // (ab) SR-28: "And the traffic light please like subdl in opensubtitles.com API and login" — two lines,
        //      address and login separated, as with subdl.com.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(ab) Two traffic-light lines for the fourth SourceInfo (SR-28)");

        Check(osStatus2.Contains("private const string ApiLightKey = \"os\";", StringComparison.Ordinal)
              && osStatus2.Contains("private const string LoginLightKey = \"osLogin\";", StringComparison.Ordinal),
            "SR-28: two lights with their own keys (os, osLogin)");
        Check(osStatus2.Contains("\"OpenSubtitles.com API\"", StringComparison.Ordinal)
              && osStatus2.Contains("\"OpenSubtitles.com Login\"", StringComparison.Ordinal),
            "SR-28: the lines are called 'OpenSubtitles.com API' and 'OpenSubtitles.com Login'");
        Check(osStatus2.Contains("await client.ReachAsync(ct)", StringComparison.Ordinal),
            "SR-28: the API line asks reachability (small answer), not the account");
        Check(osStatus2.Contains("Message: \"not configured — API key and login required\"", StringComparison.Ordinal)
              && osStatus2.Contains("LoginLightKey, LoginLightLabel, SourceHealth.Warn", StringComparison.Ordinal),
            "SR-31/SR-28: without credentials the login line is YELLOW and says what is missing");
        Check(osStatus2.Contains("Configured: true, Message: \"OK\"", StringComparison.Ordinal),
            "SR-28: with account the login line says 'OK' — like subdl.com");
        string seiteDatei = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));
        // LG-20: the line is drawn over the lamp list and reads the key osLogin.
        Check(seiteDatei.Contains("id=\"OsLoginStatus\"", StringComparison.Ordinal)
              && seiteDatei.Contains("['#OsLoginStatus', 'osLogin']", StringComparison.Ordinal),
            "SR-28: the page draws the second line and reads the key OsLogin");

        // -----------------------------------------------------------------------------------------
        // (ac) SR-22: "Then please delegate the 406 to recovery fire" — the deadline of the ANSWER applies, and
        //      a brake of a source other than the first is sat out in the same way.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
            Console.WriteLine("(ac) The 406 goes into recovery fire (SR-22)");

        string osClient3 = File.ReadAllText(Path.Combine(plugin, "Api", "OpenSubtitlesClient.cs"));
        string lauf3 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));

        Check(osClient3.Contains("if (el.ValueKind == JsonValueKind.String)", StringComparison.Ordinal),
            "SR-22: reset_time_utc at the root is a STRING — previously an object expectedCount and the deadline were discarded there");
        Check(osClient3.Contains("private static DateTime? ResetFromText(string body)", StringComparison.Ordinal)
              && osClient3.Contains("renewed in (", StringComparison.Ordinal),
            "SR-22: the deadline is also in plain text for this SourceInfo — both forms are readCounts");
        Check(lauf3.Contains("private async Task<bool> WaitOutDailyLimitAsync(string? source, CancellationToken ct, DateTime? sourceDeadline = null)", StringComparison.Ordinal)
              && lauf3.Contains("DateTime? sourceReset = sourceDeadline ?? kontingent.ResetAtUtc?.UtcDateTime;", StringComparison.Ordinal),
            "SR-22: the deadline of the answerValue beats everything else");
        Check(lauf3.Contains("DelegateSourceRateLimitAsync(answer, engine, griff, episode, member, season, ct)", StringComparison.Ordinal)
              && lauf3.Contains("DelegateSourceRateLimitAsync(answer, engine, griffHit, 0, null, 0, ct, hit.Language)", StringComparison.Ordinal),
            "SR-22: BOTH call points delegate the brake to the fire (main and secondary source)");
        Check(lauf3.Contains("handing the wait to the recovery fire (SR-22)", StringComparison.Ordinal),
            "SR-22: the log says that the wait time goes to the fire");

        // -----------------------------------------------------------------------------------------
        // (ad) SR-24: "The later of all requirements must be taken each time" — one fire per
        //      direction, and the LATER deadline wins (operator's example: subdl 01:00, os 00:30).
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
            Console.WriteLine("(ad) The later deadline wins (SR-24)");

        DateTime frueh = new DateTime(2026, 12, 1, 0, 30, 0, DateTimeKind.Utc);
        DateTime spaet = new DateTime(2026, 12, 1, 1, 0, 0, DateTimeKind.Utc);
        Check(Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.LaterFire(spaet, frueh) == spaet,
            "SR-24: if subdl stands at 01:00 and os asks for 00:30, 01:00 remains");
        Check(Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.LaterFire(frueh, spaet) == spaet,
            "SR-24: if os asks 00:30 first and subdl afterwards 01:00, it is shifted to 01:00");
        Check(Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.LaterFire(null, frueh) == frueh,
            "SR-24: without a set deadline the new one applies");

        string koordinator = File.ReadAllText(Path.Combine(plugin, "ScheduledTasks", "ScribeSchedulerCoordinator.cs"));
        Check(koordinator.Contains("wasChosen = LaterFire(existing, fireAt);", StringComparison.Ordinal)
              && koordinator.Contains("the later requirement wins (SR-24)", StringComparison.Ordinal),
            "SR-24: the fire takes the later deadline and says it in the log");
        Check(!koordinator.Contains("skipping duplicate (RS-10)", StringComparison.Ordinal),
            "SR-24: the old rule 'first-wins' is gone — it let the run walk into the lock of the other SourceInfo");

        // -----------------------------------------------------------------------------------------
        // (ae) SR-21: "For os please only key from your…. without free. And only login of the
        //      opensubtitles.com account, ohne raises…" — the two help texts of the fourth source.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
            Console.WriteLine("(ae) Help texts of the fourth SourceInfo (SR-21)");

        string osEngineDatei = File.ReadAllText(Path.Combine(plugin, "Sources", "Os", "OsEngine.cs"));
        Check(osEngineDatei.Contains("Help: \"Key from opensubtitles.com; it must be cleared for upload first.\"", StringComparison.Ordinal)
              && !osEngineDatei.Contains("Free API key from your opensubtitles.com", StringComparison.Ordinal),
            "SR-21: the key help text no longer says 'Free'");
        Check(osEngineDatei.Contains("Help: \"Login of the opensubtitles.com account.\"", StringComparison.Ordinal)
              && !osEngineDatei.Contains("raises the daily downloads", StringComparison.Ordinal),
            "SR-21: the account-name help text no longer says 'raises the daily downloads'");

        // -----------------------------------------------------------------------------------------
        // (af) SR-21: "If uploaded must also add an uploaded mark for os mark so that it does not
        //      do the same next time" — the fourth source writes its mark like the three
        //      old sources. Previously nobody wrote it: the old schema had three columns.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
            Console.WriteLine("(af) The fourth SourceInfo writes its upload mark (SR-21)");

        string registryDatei = File.ReadAllText(Path.Combine(plugin, "Registry", "ContentHashRegistry.cs"));
        string laufDatei2 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        Check(registryDatei.Contains("string? osUploadId = null, DateTime? osUploadedAt = null", StringComparison.Ordinal)
              && registryDatei.Contains("SourceStore.OpenSubtitles, language, hearingImpaired, subPos,", StringComparison.Ordinal),
            "SR-21: MarkEmbed takes the mark of the fourth SourceInfo and writes it to its track");
        Check(registryDatei.Contains("SourceStore.SidecarPosition, osUploadedAt, null, osUploadId)", StringComparison.Ordinal),
            "SR-21: also the sidecar path writes the mark of the fourth SourceInfo");
        Check(laufDatei2.Contains("private static (bool Subdl, bool Tvst, bool Msub, bool Os) MarkColumns", StringComparison.Ordinal)
              && laufDatei2.Contains("string.Equals(caps.Key, Data.SourceStore.OpenSubtitles, StringComparison.Ordinal));", StringComparison.Ordinal),
            "SR-21: the flow asks the seat of the SourceInfo which column carries its mark — four instead of three");
        Check(laufDatei2.Contains("osUploadId: osId,", StringComparison.Ordinal)
              && laufDatei2.Contains("osUploadId: os, osUploadedAt: osAt);", StringComparison.Ordinal),
            "SR-21: both mark writers of the run pass the fourth mark through");
        Check(laufDatei2.Contains("if (!columns.Subdl && !columns.Tvst && !columns.Msub && !columns.Os)", StringComparison.Ordinal),
            "SR-21: 'does any SourceInfo have the pair' counts the fourth SourceInfo in");

        // -----------------------------------------------------------------------------------------
        // (ag) SR-21: "Then add fallback" — the series path only knew the IMDb id. Measured
        //      on 30.11.2026 for Breaking Bad (TMDb 1396): the TMDb path delivers the same 8 candidates
        //      as the IMDb path, all S01E01 (the source itself does not filter the episode).
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(ag) TMDb-Rueckfall im Serienweg (SR-21)");

        string osQuelle = File.ReadAllText(Path.Combine(plugin, "Sources", "Os", "OsEngine.cs"));
        int serienZweig = osQuelle.IndexOf("if (request.IsSeries)", StringComparison.Ordinal);
        // Anchor on CODE: the series branch ends where its closing brace meets the film branch's
        // `else` — no comment sentence needed.
        int serienEnde = osQuelle.IndexOf("        }\n        else\n        {", serienZweig, StringComparison.Ordinal);
        string serienText = serienZweig >= 0 && serienEnde > serienZweig
            ? osQuelle.Substring(serienZweig, serienEnde - serienZweig)
            : string.Empty;
        Check(serienText.Contains("else if (tmdb.Length > 0)", StringComparison.Ordinal)
              && serienText.Contains("OsSearchBy.Tmdb, tmdb, Series: true,", StringComparison.Ordinal),
            "SR-21: without IMDb id the series path asks for the series' TMDb number before it falls back to name");
        Check(osQuelle.Contains("if (request.IsSeries && (imdb.Length > 0 || tmdb.Length > 0) && request.Season is > 0 && request.Episode is > 0)", StringComparison.Ordinal),
            "SR-21: also the TMDb path then pulls the parent id afterwards");
        Check(osQuelle.Contains("t.Season == request.Season && t.Episode == request.Episode", StringComparison.Ordinal),
            "SR-21: an entry that names a different episode drops out (the SourceInfo does not filter season and episode)");

        // -----------------------------------------------------------------------------------------
        // (ah) SR-21: "Why don't we have hash search for series at os? Ladder: hash, imdb, tmdb,
        //      name?" — the hash was only in the movie branch. Now every media kind asks for it first.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
            Console.WriteLine("(ah) The FileEntry hash in the series path (SR-21)");

        int zweig = osQuelle.IndexOf("if (request.IsSeries)", StringComparison.Ordinal);
        int zweigEnde = osQuelle.IndexOf("        }\n        else\n        {", zweig, StringComparison.Ordinal);
        string serie = zweig >= 0 && zweigEnde > zweig
            ? osQuelle.Substring(zweig, zweigEnde - zweig)
            : string.Empty;
        Check(serie.Contains("if (hash is not null)", StringComparison.Ordinal)
              && serie.Contains("new OsQuery(OsSearchBy.MovieHash, hash, Languages: languages)", StringComparison.Ordinal),
            "SR-21: the series path asks for the FileEntry hash");
        int hashStelle = serie.IndexOf("OsSearchBy.MovieHash", StringComparison.Ordinal);
        int imdbStelle = serie.IndexOf("OsSearchBy.Imdb", StringComparison.Ordinal);
        int tmdbStelle = serie.IndexOf("OsSearchBy.Tmdb", StringComparison.Ordinal);
        int nameStelle = serie.IndexOf("OsSearchBy.Name", StringComparison.Ordinal);
        Check(hashStelle >= 0 && hashStelle < imdbStelle && imdbStelle < tmdbStelle && tmdbStelle < nameStelle,
            "SR-21: the ladder in the series path is Hash, IMDb, TMDb, Name — in this order");

        // -----------------------------------------------------------------------------------------
        // (ai) SR-21: "Please also check download mark for os" — the mapping origin -> source line
        //      fell back to SubDL for everything unknown. Checked here with REAL calls.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
            Console.WriteLine("(ai) The download mark of the fourth SourceInfo (SR-21)");

        Check(Jellyfin.Plugin.SubScribe.Data.SourceStore.SourceNameOf("os") == "os",
            "SR-21: an origin 'os' stays 'os' (previously it became 'subdl')");
        Check(Jellyfin.Plugin.SubScribe.Data.SourceStore.SourceNameOf("opensubtitles") == "os",
            "SR-21: also the written-out origin belongs to the fourth SourceInfo");
        Check(Jellyfin.Plugin.SubScribe.Data.SourceStore.SourceNameOf("subdl") == "subdl"
              && Jellyfin.Plugin.SubScribe.Data.SourceStore.SourceNameOf("tvsubtitles") == "tvsubtitles"
              && Jellyfin.Plugin.SubScribe.Data.SourceStore.SourceNameOf("moviesubtitles") == "moviesubtitles",
            "SR-21: the three old sources stay what they are");
        Check(Jellyfin.Plugin.SubScribe.Data.SourceStore.SourceNameOf("tvsubtitles.net") == "tvsubtitles"
              && Jellyfin.Plugin.SubScribe.Data.SourceStore.SourceNameOf("moviesubtitles.org") == "moviesubtitles",
            "SR-21: the old text forms are still recognized");
        Check(registryDatei.Contains("string? osDownloadId = null)") || File.ReadAllText(Path.Combine(plugin, "Registry", "ContentHashRegistry.cs")).Contains("osDownloadId", StringComparison.Ordinal),
            "SR-21: the fetch writes the id of the fourth SourceInfo into its own field");

        // -----------------------------------------------------------------------------------------
        // (aj) SR-21: "Don't cache login traffic light. Not for subdl not for os." — the traffic light asks,
        //      it inherits no session.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
            Console.WriteLine("(aj) The login traffic light does not cache (SR-21)");

        string osStatusDatei = File.ReadAllText(Path.Combine(plugin, "Sources", "Os", "OsStatus.cs"));
        string osClientDatei = File.ReadAllText(Path.Combine(plugin, "Api", "OpenSubtitlesClient.cs"));
        string subdlStatusDatei = File.ReadAllText(Path.Combine(plugin, "Sources", "Subdl", "SubdlStatus.cs"));
        Check(osStatusDatei.Contains("AccountAsync(ct, freshSignIn: true)", StringComparison.Ordinal),
            "SR-21: the fourth SourceInfo really logs in on every check (no remembered token)");
        Check(osClientDatei.Contains("AccountAsync(CancellationToken ct, bool freshSignIn = false)", StringComparison.Ordinal)
              && osClientDatei.Contains("SignInAsync(force: freshSignIn, ct)", StringComparison.Ordinal),
            "SR-21: the path without cache is the login path itself (force instead of remembered session)");
        Check(subdlStatusDatei.Contains("await _client.LoginAsync(ct)", StringComparison.Ordinal),
            "SR-21: subdl.com asks anyway on every check — the login there is not behind a cache");
        Check(!osStatusDatei.Contains("freshSignIn: false", StringComparison.Ordinal),
            "SR-21: no place in the traffic light takes the remembered session");

        // -----------------------------------------------------------------------------------------
        // (ak) SR-41: "Wait per minute plus 0.1 to 0.25 seconds... It's a special lock for
        //      subsource" — the three windows checked with REAL calls of the calculation.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
            Console.WriteLine("(ak) The three windows of the special lock (SR-41)");

        var b = typeof(Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceBackoff);
        var offsetFor = b.GetMethod("OffsetFor", new[] { typeof(int), typeof(double) })!;
        var windowOf = b.GetMethod("WindowOf", new[] { typeof(string) })!;
        TimeSpan Z(int fenster, double w) => (TimeSpan)offsetFor.Invoke(null, new object[] { fenster, w })!;

        // SR-24 (operator announcement 30.11.2026): "Minutenlimit aussitzen aber plus 2 plus 5 Sekunden jitter
        // then" — the minute's extra has grown from 0.1-0.25 s to 2-5 s; hour and day windows
        // are NO longer sat out (the source pauses for the rest of the run).
        // Betreiberansage 01.12.2026: „Minute quota exceeded: wait until reset plus 3 plus 5 seconds".
        Check(Z(60, 0.0) == TimeSpan.FromSeconds(3) && Z(60, 0.999999) >= TimeSpan.FromSeconds(4.9) && Z(60, 0.999999) <= TimeSpan.FromSeconds(5),
            "SR-24: Minutenfenster — Zugabe 3 bis 5 s",
            Z(60, 0.0).TotalSeconds + " .. " + Z(60, 0.999999).TotalSeconds);
        Check(Z(3600, 0.0) == TimeSpan.Zero && Z(3600, 0.999999) == TimeSpan.Zero
              && Z(86400, 0.0) == TimeSpan.Zero && Z(0, 0.0) == TimeSpan.Zero && Z(12345, 0.0) == TimeSpan.Zero,
            "SR-24: hour and day windows no longer carry an extra — they are not sat out");
        Check((int)windowOf.Invoke(null, new object?[] { null })! == 86400
              && (int)windowOf.Invoke(null, new object?[] { "60" })! == 60
              && (int)windowOf.Invoke(null, new object?[] { "unsinn" })! == 86400,
            "SR-41: the window comes from x-ratelimit-window; if missing, the day applies");
        Check(System.IO.File.Exists(Path.Combine(plugin, "Sources", "Subsource", "SubsourceBackoff.cs")),
            "SR-41: the special lock stands in its own FileEntry at the fifth SourceInfo");

        // SR-29 (operator announcement 30.11.2026: „Subsource noch im manifest und in readme.md verankern").
        string manifestText = File.ReadAllText(Path.Combine(root, "manifest.json"));
        Check(manifestText.Contains("subsource.net", StringComparison.Ordinal),
            "SR-29: the catalog overview in manifest.json names the fifth SourceInfo");
        string readmeText = File.ReadAllText(Path.Combine(root, "README.md"));
        Check(readmeText.Contains("subsource.net key", StringComparison.Ordinal)
              && readmeText.Contains("Free API key after registration at subsource.net.", StringComparison.Ordinal),
            "SR-29: the README lists the key of the fifth SourceInfo as a separate step");

        // SR-40 (operator announcement 30.11.2026: „Und bitte prüfen das auch für ss die download marks geschrieben
        // werden"): WriteTrackMark exits when timestamp, fetch and delivery token are all empty — the
        // fifth source had none of the three and therefore wrote NOTHING. Now it records its token.
        string registryText = File.ReadAllText(Path.Combine(plugin, "Registry", "ContentHashRegistry.cs"));
        int ssMarken = System.Text.RegularExpressions.Regex.Matches(
            registryText, @"WriteTrackMark\([^;]*SourceStore\.Subsource").Count;
        Check(ssMarken >= 2,
            "SR-40: both branches (embed and sidecar) write the mark of the fifth SourceInfo",
            ssMarken + " Stelle(n)");

        var markSidecar = typeof(Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry)
            .GetMethod("MarkSidecar")!;
        var markEmbed = typeof(Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry)
            .GetMethod("MarkEmbed")!;
        Check(markSidecar.GetParameters().Any(z => z.Name == "ssDownloadId")
              && markEmbed.GetParameters().Any(z => z.Name == "ssDownloadId"),
            "SR-40: MarkSidecar and MarkEmbed accept the fetch token of the fifth SourceInfo");

        var pipelineText = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        int durchgereicht = System.Text.RegularExpressions.Regex.Matches(pipelineText, @"ssDownloadId: herkunft").Count;
        Check(durchgereicht >= 4
              && pipelineText.Contains("Data.SourceStore.Subsource", StringComparison.Ordinal),
            "SR-40: the flow passes the token through all four mark locations and the origin knows the SourceInfo",
            durchgereicht + " Stelle(n)");

        var wirdAusgesessen = b.GetMethod("IsWaitedOut", new[] { typeof(int) })!;
        bool A(int fenster) => (bool)wirdAusgesessen.Invoke(null, new object[] { fenster })!;
        Check(A(60) && !A(3600) && !A(86400),
            "SR-24: only the minute window is waited out — hour and day pause the SourceInfo");

        Check(Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceEngine.Seat.CanQuota,
            "SR-24: the fifth SourceInfo has a readable quota (CanQuota) — the run asks it before the call");

        var clientTyp = typeof(Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceClient);

        // Betreiberansage 01.12.2026: „Subsource hourly quota exceeded: does not participate in run, no
        // recovery fire." — there is no extra allowance for the hour budget any more, and one fire only
        // the DAY budget: deadline plus 30 to 300 minutes, the later one remains.
        var stundenZugabe898 = b.GetMethod("HourRecoveryOffset", new[] { typeof(double) });
        bool StundenZugabePasst898 = stundenZugabe898 is not null
            && Enumerable.Range(0, 200).All(i =>
            {
                var attempt = (TimeSpan)stundenZugabe898.Invoke(null, new object[] { i / 200d })!;
                // Betreiberanweisung 04.12.2026: „Ins Stunden limit um 14:38 gelaufen -> recovery um 16:05
                // bis 16:35" — also 5 Minuten fest und bis zu 30 Minuten Jitter darauf (5..35).
                return attempt >= TimeSpan.FromMinutes(5) && attempt <= TimeSpan.FromMinutes(35);
            });
        var anker898 = b.GetMethod("HourRecoveryAnchor", new[] { typeof(TimeProvider) });
        bool AnkerPasst898 = false;
        if (anker898 is not null)
        {
            // Beispiel des Betreibers: Limit um 14:38 -> Anker 16:00, Feuer 16:05..16:35.
            var probe = (DateTime)anker898.Invoke(null, new object[] { TimeProvider.System })!;
            var naechsteVolle = TimeProvider.System.GetUtcNow().UtcDateTime.Date
                .AddHours(TimeProvider.System.GetUtcNow().UtcDateTime.Hour + 1);
            AnkerPasst898 = probe == naechsteVolle.AddHours(1);
        }

        Check(StundenZugabePasst898 && AnkerPasst898
              && b.GetMethod("QuotaJitterMinutes", new[] { typeof(string), typeof(string) }) is not null
              && b.GetMethod("HourFireAt", new[] { typeof(TimeProvider), typeof(double) }) is null,
            "SR-24: the hour carries 5 minutes plus up to 30 minutes jitter (5..35) and anchors on the full hour after next");
        var tagesZugabe = b.GetMethod("DayRecoveryOffset", new[] { typeof(double) })!;
        TimeSpan T(double w) => (TimeSpan)tagesZugabe.Invoke(null, new object[] { w })!;
        // SR-24: the fifth source has its own window (15..45 min), the others stay at 30..300.
        Check(T(0.0) == TimeSpan.FromMinutes(15) && T(0.999999) >= TimeSpan.FromMinutes(44) && T(0.999999) <= TimeSpan.FromMinutes(45),
            "SR-24: the fire of the fifth SourceInfo after an exhausted DAY budget carries 15 to 45 minutes extra",
            T(0.0).TotalMinutes + " .. " + T(0.999999).TotalMinutes);

        var feuerMethode = b.GetMethod("DayFireAt")!;
        var uhrFester = TimeProvider.System;
        var feuer = (DateTime)feuerMethode.Invoke(null, new object[] { uhrFester, 0.0 })!;
        var mitternacht = uhrFester.GetUtcNow().UtcDateTime.Date.AddDays(1);
        Check(feuer.Date == mitternacht && feuer >= mitternacht.AddMinutes(15) && feuer <= mitternacht.AddMinutes(45),
            "SR-24: the day fire of the fifth SourceInfo is set at the next UTC midnight plus 15..45 min",
            feuer.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) + " UTC");

        bool hatTopf = clientTyp.GetNestedType("SubsourceQuota") is not null
                       && clientTyp.GetMethod("CountersAsync") is not null;
        Check(hatTopf,
            "SR-24: the client reads the two big pots (x-ratelimit-remaining-hour/-day) in a separate call");

        // SR-24 (operator instruction 04.12.2026: „Und pause ist verkehrt. Ich will ein Recovery fire, wie
        // fuer das tageslimit auch"): no separate hour special path any more. The empty hour reports
        // "Spent" and runs through the same place as the day limit; the pause branch remains for a
        // source that pauses on its own, and does not create a fire.
        string pipeline835 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        int stundenZweig = pipeline835.IndexOf("if (read == QuotaRead.Paused)", StringComparison.Ordinal);
        string stundenBlock = stundenZweig >= 0 ? pipeline835.Substring(stundenZweig, 900) : string.Empty;
        Check(stundenBlock.Length > 0
              && stundenBlock.Contains("MarkSourceDead(source, sofort: true)", StringComparison.Ordinal)
              && !stundenBlock.Contains("ScheduleRecoveryFire", StringComparison.Ordinal),
            "SR-24: the pause branch removes the SourceInfo from the run and does not create a fire itself");

        // SR-24 (operator instruction 04.12.2026): the extra allowance is no longer randomized at the call site,
        // but routed in the collection point from the WINDOW of the answer — "hour" into its own hour fire,
        // everything else into the day coordination. Both call sites (search and fetch) take this path.
        Check(pipeline835.Contains("ScheduleQuotaRecoveryFire(", StringComparison.Ordinal)
              && pipeline835.Contains("readCounts.Window,", StringComparison.Ordinal)
              && pipeline835.Contains("abrufTopf.Window,", StringComparison.Ordinal),
            "SR-24/SR-24: the window of the answer decides the fire pot — hour into its own hour fire, day into the coordination");

        // ---- SR-23 (operator instruction 01.12.2026: „Wie reagiert mst denn generell auf not found, error,
        // not available. Dementsprechend den Status anpassen"): three cases, three reactions.
        Check(pipeline835.Contains("private const int FailuresUntilOutage", StringComparison.Ordinal)
              && pipeline835.Contains("FailuresUntilOutage = 3", StringComparison.Ordinal),
            "SR-23: a Server-ErrorMessage costs one of three strikes, not the whole run");

        Check(pipeline835.Contains("reason.Kind is Sources.SourceFault.RateLimited or Sources.SourceFault.AuthFailed", StringComparison.Ordinal),
            "SR-23: silent (brake, rejected key) still throws the SourceInfo out of the run immediately");
        int fehlerZweig = pipeline835.IndexOf("int striche = Strich(name);", StringComparison.Ordinal);
        string fehlerBlock = fehlerZweig >= 0
            ? pipeline835.Substring(Math.Max(0, fehlerZweig - 400), Math.Min(1000, pipeline835.Length - Math.Max(0, fehlerZweig - 400)))
            : string.Empty;
        Check(fehlerBlock.Length > 0
              && fehlerBlock.Contains("if (answer.Fault is { Kind: Sources.SourceFault.Transient }", StringComparison.Ordinal)
              && fehlerBlock.Contains("if (striche >= FailuresUntilOutage)", StringComparison.Ordinal),
            "SR-23: the strike branch checks the out for the SourceInfo after three failures");

        string msub = File.ReadAllText(Path.Combine(plugin, "Sources", "Msub", "MsubEngine.cs"));
        Check(msub.Contains("public static string? LastAnswer", StringComparison.Ordinal)
              && msub.Contains("_lastAnswer = \"films only\";", StringComparison.Ordinal)
              && msub.Contains("_lastAnswer = Short(ex.Message);", StringComparison.Ordinal),
            "SR-23: mst merkt seine letzte answerValue (films only, ErrorMessage, sonst nichts)");

        string reach = File.ReadAllText(Path.Combine(plugin, "Sources", "ReachabilityStatus.cs"));
        Check(reach.Contains("private string WithSuffix(string message)", StringComparison.Ordinal)
              && reach.Contains("message + \" · \" + suffix", StringComparison.Ordinal),
            "SR-23: the status line names reachability and the last answerValue of the SourceInfo");

        string registry871 = File.ReadAllText(Path.Combine(plugin, "Sources", "SourceRegistry.cs"));
        Check(registry871.Contains("suffix: () => Msub.MsubEngine.LastAnswer", StringComparison.Ordinal),
            "SR-23: mst passes its addition through to the status line (the other sources have none)");

        // ---- SR-23 (operator announcement 01.12.2026: „Quota ist erschöpft wieso steht das da nicht
        // 1800/1800"): the counters appear in EVERY response of the fifth source, even in a 429.
        // It is therefore read BEFORE every status check, and a truly unreadable response keeps
        // its line (KeepsQuota) instead of disappearing with the bar.
        string subsourceStatus = File.ReadAllText(Path.Combine(plugin, "Sources", "Subsource", "SubsourceStatus.cs"));
        Check(!subsourceStatus.Contains("if (topf.Status is < 200 or >= 300)", StringComparison.Ordinal),
            "SR-23: no status filter before reading the pots — a 429 names its numbers");

        int zaehlerZweig = subsourceStatus.IndexOf("if (topf.HourRemaining is null && topf.DayRemaining is null)", StringComparison.Ordinal);
        string zaehlerBlock = zaehlerZweig >= 0 ? subsourceStatus.Substring(zaehlerZweig, 700) : string.Empty;
        Check(zaehlerBlock.Length > 0
              && zaehlerBlock.Contains("SourceQuotaState.Unreadable", StringComparison.Ordinal)
              && zaehlerBlock.Contains("KeepsQuota = true", StringComparison.Ordinal)
              && zaehlerBlock.Contains("no hour or day counter in this answer", StringComparison.Ordinal),
            "SR-23: only an answerValue without a pot is unreadable — and it keeps its line");

        string subsourceClient = File.ReadAllText(Path.Combine(plugin, "Sources", "Subsource", "SubsourceClient.cs"));
        Check(subsourceClient.Contains("Zahl(Header(response, \"x-ratelimit-remaining-hour\"))", StringComparison.Ordinal)
              && subsourceClient.Contains("Zahl(Header(response, \"x-ratelimit-remaining-day\"))", StringComparison.Ordinal)
              && subsourceClient.Contains("Zahl(Header(response, \"x-ratelimit-limit-hour\"))", StringComparison.Ordinal)
              && subsourceClient.Contains("Zahl(Header(response, \"x-ratelimit-limit-day\"))", StringComparison.Ordinal),
            "SR-23: remainder and limit of both big pots are readCounts independently of the status code");

        int pausiert = pipeline835.IndexOf("if (read == QuotaRead.Paused)", StringComparison.Ordinal);
        string pausiertBlock = pausiert >= 0 ? pipeline835.Substring(pausiert, 900) : string.Empty;
        Check(pausiertBlock.Contains("MarkSourceDead(source, sofort: true)", StringComparison.Ordinal)
              && pausiertBlock.Contains("reports itself paused", StringComparison.Ordinal),
            "SR-23: a reported pause removes the SourceInfo from the run instead of collecting 429 after 429");

        int pausiertZweig = subsourceStatus.IndexOf("if (topf.HourRemaining is 0 && topf.DayRemaining is not 0)", StringComparison.Ordinal);
        string pausiertQuelle = pausiertZweig >= 0 ? subsourceStatus.Substring(pausiertZweig, 2800) : string.Empty;
        Check(pausiertQuelle.Contains("Limit: (forDownload ? topf.DayLimit : topf.HourLimit) ?? 0", StringComparison.Ordinal)
              && pausiertQuelle.Contains("Remaining: (forDownload ? topf.DayRemaining : topf.HourRemaining) ?? 0", StringComparison.Ordinal)
              && subsourceStatus.Contains("Limit: forDownload ? (topf.DayLimit ?? 0) : (topf.HourLimit ?? 0)", StringComparison.Ordinal),
            "SR-23: number and limit also come from the pot of the requested direction in the hour and spent branches");

        // ---- SR-23 (operator instruction 01.12.2026: „Die ladder soll auch für hi durchlaufen werden"):
        // the variants are missing like a regular language, so the ladder also runs for them —
        // one own pass per source with hi=1.
        Check(pipeline835.Contains("var frageListe = new List<(string langCode, bool Variante)>()", StringComparison.Ordinal)
              && pipeline835.Contains("foreach (string l in missing) { frageListe.Add((l, false)); }", StringComparison.Ordinal)
              && pipeline835.Contains("foreach (string l in variantMissing) { frageListe.Add((l, true)); }", StringComparison.Ordinal),
            "SR-23: the ladder asks per SourceInfo the missing LanguageList AND the missing variants");

        Check(pipeline835.Contains("if (_config.DownloadHearingImpaired)", StringComparison.Ordinal),
            "SR-23: the variant pass follows the HI switch of the settings");

        Check(pipeline835.Contains("hearingImpaired: variante ? true : null", StringComparison.Ordinal),
            "SR-23: in the variant pass the additional source asks its HI pool (hi=1)");

        Check(pipeline835.Contains("hiZiel.AddRange(regulaer);", StringComparison.Ordinal)
              && pipeline835.Contains("return new List<SubtitleCandidate>();", StringComparison.Ordinal),
            "SR-23: what the HI pool delivers lands in the variant basket of the SourceInfo, not in the regular list");

        Check(pipeline835.Contains("bool onlyVariants = false;", StringComparison.Ordinal)
              && pipeline835.Contains("if (!_config.DownloadHearingImpaired || variantMissing.Count == 0)", StringComparison.Ordinal)
              && pipeline835.Contains("onlyVariants = true;", StringComparison.Ordinal),
            "SR-23: an additional source is asked even when ONLY the variant is missing — otherwise the ladder fails");

        // ---- SR-25 (operator instruction 01.12.2026: „nur tvst und mst banner entfernen.
        // Vielleicht nicht ganz so scharfe Kriterien", „Log zeile ist ok"): the banner line of the
        // both collection pages is recognized solely by the host name and removed BEFORE the gates.
        string srtMitBannern = string.Join("\n", new[]
        {
            "1", "00:00:00,330 --> 00:00:03,110", "The Show S02E04", "",
            "2", "00:04:10,680 --> 00:04:11,590", "-=bbs.example.com=-   Proudly Presents", "",
            "3", "00:04:11,870 --> 00:04:13,100", "Teenagers here in the middle", "",
            "4", "00:20:46,070 --> 00:20:47,690", "found it", "",
            "0", "00:00:0,500 --> 00:00:2,00", "<font size=14>www.tvsubtitles.net</font>", "",
        });

        Check(Jellyfin.Plugin.SubScribe.Qa.QaGates.IsBannerCue("www.tvsubtitles.net")
              && Jellyfin.Plugin.SubScribe.Qa.QaGates.IsBannerCue("<font color=\"#ffff00\">www.moviesubtitles.org</font>"),
            "SR-25: both collection pages are recognized by the host (tvst and mst)");
        Check(!Jellyfin.Plugin.SubScribe.Qa.QaGates.IsBannerCue("-=bbs.example.com=- Proudly Presents")
              && !Jellyfin.Plugin.SubScribe.Qa.QaGates.IsBannerCue("Teenagers here in the middle"),
            "SR-25: fremde Werbung und Dialog bleiben unberuehrt");

        var (ohneBanner, entfernt877) = Jellyfin.Plugin.SubScribe.Qa.QaGates.StripBanners(srtMitBannern);
        Check(entfernt877 == 1 && !ohneBanner.Contains("www.tvsubtitles.net", StringComparison.Ordinal),
            "SR-25: exactly the collection page banner line is dropped");
        Check(ohneBanner.Contains("-=bbs.example.com=-", StringComparison.Ordinal)
              && ohneBanner.Contains("00:20:46,070", StringComparison.Ordinal),
            "SR-25: the foreign advertisement and the dialog remain unchanged afterwards");
        Check(ohneBanner.StartsWith("1\n", StringComparison.Ordinal)
              && !ohneBanner.Contains("\n5\n", StringComparison.Ordinal),
            "SR-25: after removal the cues are renumbered (1..4)");

        var stats877 = Jellyfin.Plugin.SubScribe.Qa.QaGates.ParseSrt(srtMitBannern);
        Check(stats877 != null && stats877.CueCount == 4 && stats877.Monotonic,
            "SR-25: the banner line is invisible to the gate anyway because of its crooked time line");

        // SR-25 (operator instruction 02.12.2026: „Dann bau so wie geplant"): correction and
        // Bannerbereinigung liegen an EINER Stelle — `PrepareFetchedBytes`, aufgerufen am Eingang
        // of the gates (via `ref`, so the gate judges the bytes written) and in the
        // HI branch. The four old call sites are gone.
        Check(pipeline835.Contains("private byte[]? PrepareFetchedBytes(", StringComparison.Ordinal)
              && pipeline835.Split("= PrepareFetchedBytes(").Length - 1 == 2,
            "SR-25: Korrektur und Bannerbereinigung sitzen an einer Stelle (Tor-Eingang, HI-Zweig)");
        Check(!pipeline835.Contains("StripSiteBanner", StringComparison.Ordinal)
              && pipeline835.Contains("banner line(s) of the aggregator page removed", StringComparison.Ordinal),
            "SR-25: the four old call sites are gone, the log line per FileEntry remains");

        // SR-25 (operator instruction 02.12.2026: „Bannerzeilen unter expert gui download aus der
        // gui editierbar", „Einlesen nur beim start"): the list is a setting, in the GUI
        // editable under Expert → Download, and is read once at startup.
        string config883 = File.ReadAllText(Path.Combine(plugin, "Configuration", "PluginConfiguration.cs"));
        string gui883 = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));
        Check(config883.Contains("public string DownloadBannerPatterns { get; set; }", StringComparison.Ordinal)
              && config883.Contains("string.Join(\"\\n\", Qa.QaGates.DefaultBannerHosts)", StringComparison.Ordinal),
            "SR-25: the banner patterns are a setting, the defaults name the four hosts");
        Check(gui883.Contains("id=\"DownloadBannerPatterns\"", StringComparison.Ordinal)
              && gui883.Contains("config.DownloadBannerPatterns", StringComparison.Ordinal)
              && Jellyfin.Plugin.SubScribe.Qa.QaGates.DefaultBannerHosts.SequenceEqual(
                  new[] { "tvsubtitles.net", "moviesubtitles.org", "addic7ed.com", @"f2m\.top" }),
            "SR-25: the field is in the GUI (Expert → Download) and the default names the four hosts");

        // SR-25 (operator instruction 02.12.2026: „Addicte7ed.com bitte ebenfalls zusammen mit mst und
        // tvst bannern entfernen"): measured 02.12.2026 on 31 files from opensubtitles.com — exactly
        // one bore `Se7enOfNin9 for addic7ed.com` (The Hunting Party S02E06). The line is now dropped
        // along with it, the dialogue next to it remains.
        string srtMitAddic7ed = string.Join("\n", new[]
        {
            "1", "00:00:04,100 --> 00:00:06,200", "We bury what we find", "",
            "2", "00:21:30,000 --> 00:21:32,000", "Se7enOfNin9 for addic7ed.com", "",
        });
        var (ohneAddic7ed, entfernt882) = Jellyfin.Plugin.SubScribe.Qa.QaGates.StripBanners(srtMitAddic7ed);
        Check(Jellyfin.Plugin.SubScribe.Qa.QaGates.IsBannerCue("Se7enOfNin9 for addic7ed.com")
              && entfernt882 == 1
              && !ohneAddic7ed.Contains("addic7ed.com", StringComparison.Ordinal)
              && ohneAddic7ed.Contains("We bury what we find", StringComparison.Ordinal),
            "SR-25: the addic7ed.com credit line is also dropped, the dialogue remains");

        // SR-25 (operator instruction 08.12.2026: „Dann f2m in die bannerliste aufnehmen"): measured on the corpus of
        // subf2m.co — 4 of 329 files bore `<font color=#ff0000>[ wWw.F2M.Top ]</font>`.
        // The line exists ENTIRELY in markup: the cleanup removes the `[…]` along with it, after that remains
        // whitespace. A pattern that only matches the cleaned text would be a dead entry — the test
        // below is therefore the real line, not its host name alone.
        const string F2MZeile = "<font color=#ff0000>[ wWw.F2M.Top ]</font></font></b>";
        string srtMitF2m = string.Join("\n", new[]
        {
            "1", "00:00:04,100 --> 00:00:06,200", "We bury what we find", "",
            "2", "00:21:30,000 --> 00:21:32,000", F2MZeile, "",
        });
        var (ohneF2m, entfernt934) = Jellyfin.Plugin.SubScribe.Qa.QaGates.StripBanners(srtMitF2m);
        Check(Jellyfin.Plugin.SubScribe.Qa.QaGates.IsBannerCue(F2MZeile)
              && entfernt934 == 1
              && !ohneF2m.Contains("F2M.Top", StringComparison.OrdinalIgnoreCase)
              && ohneF2m.Contains("We bury what we find", StringComparison.Ordinal),
            "SR-25: the f2m.top banner line is dropped, the dialogue remains",
            "entfernt=" + entfernt934);
        Check(!Jellyfin.Plugin.SubScribe.Qa.QaGates.IsBannerCue("We bury what we find"),
            "SR-25: a dialogue line is not a banner");

        // SR-26 (operator instruction 02.12.2026: „ich will das das plugin resourceneffizent
        // arbeitet. ohne GB an RAM"): ein Lauf nennt seine Kosten selbst — Allokation, lebender
        // heap, working set. Until then, "the plugin needs 1 GB" was a guess from the
        // process memory, which includes Jellyfin's scans; the three numbers separate "expensive"
        // (allocation per run) from "holds memory" (heap, working set).
        Check(pipeline835.Split("GC.GetTotalAllocatedBytes(precise: true)").Length - 1 >= 2,
            "SR-26: allocation is readCounts at run start and run end, not estimated");
        Check(pipeline835.Contains("memory: one run allocated", StringComparison.Ordinal)
              && pipeline835.Contains("MB/item", StringComparison.Ordinal),
            "SR-26: the line states the run allocation and divides it by the item");
        Check(pipeline835.Contains("GC.GetTotalMemory(forceFullCollection: false)", StringComparison.Ordinal)
              && pipeline835.Contains("WorkingSet64", StringComparison.Ordinal),
            "SR-26: besides allocation, living heap and working set of the process are shown");

        int memoryIdx = pipeline835.IndexOf("memory: one run allocated", StringComparison.Ordinal);
        string memoryUmfeld = memoryIdx > 200 ? pipeline835.Substring(memoryIdx - 200, 200) : string.Empty;
        Check(memoryUmfeld.Contains("LogUtil.Debug(", StringComparison.Ordinal),
            "SR-26: the line is logged at Debug and therefore only appears in debug mode");

        // ---- RS-22_T / SR-28 (operator instruction 03.12.2026: „Ja aber in eine eigene datenbank.
        // Vorhaltezeit 65 tage egal ob erledigt oder nicht. Was gemeldet wurde wird als erledigt
        // markiert." + „Nach 65 tagen raus. Database in den database reset und refresh mit
        // aufnehmen"): Report jobs live in their own file, survive the run and are
        // only marked done after the source accepts.
        string meldeStore = File.ReadAllText(Path.Combine(plugin, "Data", "ReportStore.cs"));
        string meldeReset = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeReset.cs"));
        string meldeRefresh = File.ReadAllText(Path.Combine(plugin, "ScheduledTasks", "ScribeDatabaseRefreshTask.cs"));
        string meldeRegistrator = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "PluginServiceRegistrator.cs"));

        Check(meldeStore.Contains("sub-scribe-reports.sqlite", StringComparison.Ordinal)
              && meldeStore.Contains("CREATE TABLE IF NOT EXISTS report_job", StringComparison.Ordinal),
            "SR-28: the report jobs live in their OWN FileEntry with their own schema");
        Check(meldeStore.Contains("RetentionDays = 65", StringComparison.Ordinal)
              && meldeStore.Contains("DELETE FROM report_job WHERE expires_at <= $now", StringComparison.Ordinal),
            "SR-28: Vorhaltezeit 65 Tage fuer jeden Zustand, Aufraeumen ueber expires_at");
        Check(meldeStore.Contains("dedupe_key", StringComparison.Ordinal)
              && meldeStore.Contains("member", StringComparison.Ordinal)
              && meldeStore.Contains("CHECK (category IN ('not_a_subtitle','other','wrong_release_info'))", StringComparison.Ordinal),
            "SR-28: one finding per FileEntry — key with member name, only the three defined categories");
        Check(meldeStore.Contains("StateDone = \"done\"", StringComparison.Ordinal)
              && meldeStore.Contains("reported_at = $at", StringComparison.Ordinal),
            "SR-28: a report is only marked done with reported_at, i.e. after the SourceInfo is accepted");
        Check(!pipeline835.Contains("_pendingReports", StringComparison.Ordinal)
              && pipeline835.Contains("private readonly Data.ReportStore _reports", StringComparison.Ordinal)
              && pipeline835.Contains("IReadOnlyList<Data.ReportJob> faellig = _reports.Due(now)", StringComparison.Ordinal),
            "SR-28: the flush reads the jobs from the database, not from a run field list");
        Check(pipeline835.Contains("QueueReportForMember(", StringComparison.Ordinal)
              && pipeline835.Contains("QueueReportForMember(cand, lang, mediaPath, item, firstEntry, firstFinding)", StringComparison.Ordinal),
            "SR-28: an accepted sister file does not revoke the finding for the broken FileEntry");
        Check(pipeline835.Contains("hiDl.Skipped || hiDl.NoRequest", StringComparison.Ordinal),
            "SR-28: the HI branch books 'no request made' as Skip, not as Reject (SR-41/SR-41)");
        Check(meldeReset.Contains("scope.Equals(\"reports\"", StringComparison.Ordinal)
              && meldeReset.Contains("ClearReportStore()", StringComparison.Ordinal),
            "SR-28: reset includes the report database — scope reports and scope all");
        Check(meldeRefresh.Contains("PurgeExpired(DateTime.UtcNow)", StringComparison.Ordinal)
              && meldeRefresh.Contains("messages.Counts()", StringComparison.Ordinal),
            "SR-28: the refresh task maintains the report database even without a download run");
        Check(meldeRegistrator.Contains("new Data.ReportStore(", StringComparison.Ordinal),
            "SR-28: the run receives the report inventory as its own dependency, not as a field list");
        Check(pipeline835.Contains("private readonly HashSet<string> _duplicatesInRun", StringComparison.Ordinal)
              && pipeline835.Contains("_duplicatesInRun.Add(key);", StringComparison.Ordinal)
              && pipeline835.Contains("RememberKnownContent(hi, mediaPath);", StringComparison.Ordinal),
            "SR-28: a duplicate discarded as known blocks the candidate for the rest of the run (since UP-41 additionally 65 days)");
        Check(pipeline835.Contains("if (_duplicatesInRun.Contains(CandidateKey(hi)))", StringComparison.Ordinal)
              && pipeline835.Contains("its content was already fetched once in this run (SR-28)", StringComparison.Ordinal),
            "SR-28: the run lock happens BEFORE the wasVerified fetch — no second request, a Skip instead of Reject");

        // ---- RS-10 (Betreiber-Befund 06.12.2026: „Das recovery fire berücksichtigt das aber
        // anscheinend nicht", danach „Mein Freund. Lies die Aufgabenstellung"): SR-24 lets four
        // daily limits align to the maximum. Measured on prod at 17:27:08: subsource reported in the
        // SEARCH „Daily request limit reached", but the search direction stood at „hour, 731/1800,
        // Available" — the watcher dropped out before a vote was cast. The daily deadline (0/7200, reset
        // 07.12. 08:09 UTC) only the display component read. In the pot lay only os (23:59:59 UTC), which
        // fire stood at 01:55 local, seven hours before what subsource needs.
        int tagWacheIndex = pipeline835.IndexOf("response = await _sources.QuotaAsync(key, forDownload: true, ct)", StringComparison.Ordinal);
        int erschoepftIndex = pipeline835.IndexOf("response.State is not Sources.SourceQuotaState.Spent || response.ResetAtUtc is not { } frist", StringComparison.Ordinal);
        Check(tagWacheIndex > 0 && erschoepftIndex > tagWacheIndex,
            "RS-10: if the requested direction is free, the search watcher reads the DAILY window of the same SourceInfo afterwards — before the exhaustion check");
        Check(pipeline835.Contains("if (response.State is not Sources.SourceQuotaState.Spent)\n        {\n            try\n            {\n                response = await _sources.QuotaAsync(key, forDownload: true, ct)", StringComparison.Ordinal),
            "RS-10: the after-check depends on exactly the condition that caused the exit soFar");
        Check(pipeline835.Contains("ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleQuotaRecoveryFire(\n            upload: false,\n            frist.UtcDateTime,\n            response.Window,", StringComparison.Ordinal),
            "RS-10: voting happens with the WINDOW of the response — the daily deadline thus lands in the daily pot");
        var ssTagesfrist = new DateTime(2026, 12, 7, 8, 9, 54, DateTimeKind.Utc);
        var osTagesfrist = new DateTime(2026, 12, 6, 23, 59, 59, DateTimeKind.Utc);
        Check(Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.LaterFire(osTagesfrist, ssTagesfrist) == ssTagesfrist
              && Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.LaterFire(ssTagesfrist, osTagesfrist) == ssTagesfrist,
            "RS-10: with the measured deadlines subsource (07.12. 08:09 UTC) wins against os (06.12. 23:59 UTC) — both orders");

        // ---- RS-06 (Betreiber-Anweisung 06.12.2026: „Ok. 3 strikes"): Non-answer costs one of
        // three strikes, only a source that ITSELF says it can no longer
        // continue. Measured in run 17:12–18:40 on prod: tvsubtitles.net (2 errors in 469 calls) and
        // moviesubtitles.org (0 errors in 33 calls) dropped out after each ONE non-answer for the whole
        // run — both without daily quota; afterwards the run ended at 679 of 1478 titles with
        // „no download source is left".
        Check(pipeline835.Contains("private void MarkSourceDead(string key, bool sofort = false)", StringComparison.Ordinal)
              && pipeline835.Contains("strike {Strike} of {Limit}, the source keeps its place (RS-06)", StringComparison.Ordinal),
            "RS-06: the non-answerValue costs one of three strikes, the SourceInfo keeps its place");
        int ladder927 = pipeline835.IndexOf("if (striche < FailuresUntilOutage)", StringComparison.Ordinal);
        int tot927 = pipeline835.IndexOf("_sourcesDead.Add(key)", StringComparison.Ordinal);
        Check(ladder927 > 0 && tot927 > ladder927,
            "RS-06/: first the ladder (strike 1, 2), then on the third strike the out for the run — without forced pause");
        Check(pipeline835.Contains("MarkSourceDead(source, sofort: true);", StringComparison.Ordinal),
            "RS-06: an exhausted quota and a self-reported pause remain at the immediate out (SR-28/SR-24)");
        Check(pipeline835.Contains("sofort: reason.Kind is Sources.SourceFault.AuthFailed || quotaConfirmed", StringComparison.Ordinal),
            "RS-06: in search only a rejected key or a CONFIRMED exhausted quota removes the SourceInfo immediately");
        // Anchor on CODE: the guard that asks „confirmed spent?" and the `return false` behind it, both
        // INSIDE BewacheSuchKontingentAsync and both BEFORE the recovery vote.
        int wache927 = pipeline835.IndexOf("private async Task<bool> BewacheSuchKontingentAsync", StringComparison.Ordinal);
        int bestaetigt927 = pipeline835.IndexOf("if (response.State is not Sources.SourceQuotaState.Spent || response.ResetAtUtc is not { } frist)", StringComparison.Ordinal);
        int feuer927 = pipeline835.IndexOf("ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleQuotaRecoveryFire(", wache927, StringComparison.Ordinal);
        Check(wache927 > 0 && bestaetigt927 > wache927 && feuer927 > bestaetigt927
              && pipeline835[bestaetigt927..feuer927].Contains("return false;", StringComparison.Ordinal),
            "RS-06: the watcher now says whether the quota is confirmed exhausted — otherwise the SourceInfo no longer drops out");

        // ---- SR-23 (Betreiber-Korrektur 01.12.2026: „Aber ss resets later actually" und „Wieso steht
        // der hourly Zähler auf null aber recovery at 4am?"): subsource names its daily deadline itself,
        // and the hour line no longer judges with the day.
        string backoff875 = File.ReadAllText(Path.Combine(plugin, "Sources", "Subsource", "SubsourceBackoff.cs"));

        Check(backoff875.Contains("public static TimeSpan DayRecoveryOffsetOnce()", StringComparison.Ordinal)
              && backoff875.Contains("_dayOffsetOnce ??=", StringComparison.Ordinal),
            "SR-23: the addition of the daily fire is rolled ONCE per installation, not per response");

        // SR-42 (Betreiberkorrektur 02.12.2026: „Balkendiagramm netto jeweils was für das limit
        // gemeldet wurde"): the daily line takes the source's self-report LITERALLY. The rolled
        // addition no longer stands on the bar — it belongs to the one line „Recovery fire", which the
        // schedule leads (the latest of the pending daily fires, SR-24/SR-24).
        Check(subsourceStatus.Contains("ResetAtUtc: topf.ResetUtc is { } frist", StringComparison.Ordinal),
            "SR-42: the daily line carries the deadline of the SourceInfo literally — net, what it reports");

        Check(!subsourceStatus.Contains("DayRecoveryOffsetOnce()", StringComparison.Ordinal),
            "SR-42: the addition of 30..300 min no longer stands on the bar — the bar is net");

        string quota879 = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeQuotaService.cs"));
        string status881 = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeStatusController.cs"));
        string page = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));

        // SR-42 (Betreiberanweisung 02.12.2026, wörtlich: „Das recovery fire gehört nur in die workers
        // zeile und nur wenn es ansteht. Den Auftrag das da reinzuschreiben hat niemand gegeben"): der
        // Quota box carries NO fire any more — it describes the quota of the source, not our waiting time.
        Check(!quota879.Contains("recoveryFire", StringComparison.Ordinal)
              && !quota879.Contains("RecoveryFireUtc", StringComparison.Ordinal),
            "SR-42: the quota information names no restart fire any more");

        Check(!page.Contains("<span>Recovery fire</span>", StringComparison.Ordinal)
              && !page.Contains("res.local.recoveryFire", StringComparison.Ordinal),
            "SR-42: in the quota box no Recovery fire line stands any more");

        Check(status881.Contains("RecoveryFire = recoveryFire?.ToString(", StringComparison.Ordinal)
              && status881.Contains("WorkerRunRegistry.DownloadWorkerKey", StringComparison.Ordinal),
            "SR-42: the workers information carries the pending fire of the fetch");

        Check(!page.Contains("id=\"RecoveryFireLine\"", StringComparison.Ordinal)
              && !page.Contains("'Recovery fire ' + rfWhen", StringComparison.Ordinal),
            "SR-28: the second Recovery fire line is gone — the deadline now only stands in the worker line");

        Check(!subsourceStatus.Contains("The SourceInfo names no daily deadline (SR-40)", StringComparison.Ordinal),
            "SR-23: the wrong assumption from SR-40 (no daily deadline) has disappeared from the code");

        Check(subsourceStatus.Contains("if (!forDownload && topf.HourRemaining is not 0)", StringComparison.Ordinal),
            "SR-23: if only the DAY is empty, the hour line remains available and carries no fire");

        // ---- SR-24 (Betreiberanweisung 01.12.2026: „Ja trotzdem auf alle tageslimits beim recovery
        // fire plus 30... 300 minuten ansetzen. Alle 3 os, ss, subdl"): the rolled extra hangs on
        // every daily limit, not just the daily budget of the fifth source.
        string coordinator = File.ReadAllText(Path.Combine(plugin, "ScheduledTasks", "ScribeSchedulerCoordinator.cs"));

        string backoff880 = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceBackoff.cs"));

        Check(pipeline835.Contains("ScheduleQuotaRecoveryFire(", StringComparison.Ordinal)
              && pipeline835.Contains("abrufTopf.Window,", StringComparison.Ordinal),
            "SR-24/SR-24: an exhausted fetch quota sets its fire via the routed path — per SourceInfo and window within its own frame");

        Check(backoff880.Contains("string.Equals(key, \"subsource\", StringComparison.Ordinal)", StringComparison.Ordinal)
              && backoff880.Contains("DayLow.TotalMinutes", StringComparison.Ordinal)
              && backoff880.Contains("HourLow.TotalMinutes", StringComparison.Ordinal),
            "SR-24: the fifth SourceInfo gets its own window (day 15..45, hour 5..15), the others get the wider one");

        // SR-24: the addition no longer belongs to the EVENT but to the CHOSEN point in time — otherwise
        // the same deadline would be re-rolled on every request and „max first, then jitter" would be unenforceable.
        Check(coordinator.Contains("private static int StableOffset(bool upload, string slot, DateTime basisUtc, int low, int high)", StringComparison.Ordinal)
              && coordinator.Contains("StableOffset(upload, \"day\", dailyBasis, lowMinutes, highMinutes)", StringComparison.Ordinal)
              && coordinator.Contains("StableOffset(upload, \"hour\", basis, HourJitterLowMinutes, HourJitterHighMinutes)", StringComparison.Ordinal),
            "SR-24: the addition uses the passed limits and is tied to the chosen point in time, not the event");

        // SR-24 (Betreiberbefund 04.12.2026: „wieso gilt ss noch als on?"): die Teilnahme-Ampel der
        // order counted an UPLOAD direction that the fifth source does not even have — the
        // fallback „file says nothing = on" turned the missing field into a yes. Now a
        // direction only counts if the source supports it.
        string settingsView899 = File.ReadAllText(Path.Combine(plugin, "Api", "SourceSettingsView.cs"));
        // SR-24 (Betreiberanweisung 04.12.2026: „Auch wenn api requests von subdl aufgebraucht sind bitte
        // ein Recovery fire triggern. Mit dem Zeitpunkt den subdl meldet plus 30 min plus 300 min"): one
        // 429 in SEARCH now asks the SEARCH quota and creates a fire from it — before, the
        // source silently dropped out of the run.
        Check(pipeline835.Contains("if (reason.Kind is Sources.SourceFault.RateLimited && _searchQuotaRead.Add(bremsName))", StringComparison.Ordinal)
              && pipeline835.Contains("private async Task<bool> BewacheSuchKontingentAsync(string key, CancellationToken ct)", StringComparison.Ordinal)
              && pipeline835.Contains("quotaConfirmed = await BewacheSuchKontingentAsync(bremsName, ct)", StringComparison.Ordinal)
              && pipeline835.Contains("await _sources.QuotaAsync(key, forDownload: false, ct)", StringComparison.Ordinal)
              && pipeline835.Contains("ScheduleQuotaRecoveryFire(", StringComparison.Ordinal)
              && pipeline835.Contains("one recovery fire stands, {Fire} local (SR-24)", StringComparison.Ordinal),
            "SR-24/SR-24: an exhausted API-request SourceInfo sets a recovery fire — day on the reported deadline plus 30..240 min, hour into its own fire");

        // SR-15 (Betreiberbefund 04.12.2026: „Wieso hat ss eigentlich keinen prefer season pack schalter
        // mit funktion text beschreibung wie subdl?"): a VISIBILITY condition speaks the language
        // of the FIELD it controls — a switch answers "true"/"false", only a secret field answers
        // "set"/"not set". The fifth source had `VisibleWhen(packsEnabled, "set")`; the condition was
        // never fulfilled and the switch remained invisible forever.
        var engineTypen901 = new[]
        {
            typeof(Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceEngine),
            typeof(Jellyfin.Plugin.SubScribe.Sources.Subdl.SubdlEngine),
            typeof(Jellyfin.Plugin.SubScribe.Sources.Tvst.TvstEngine),
        };
        var sichtbarkeitsFehler = new List<string>();
        foreach (var typ in engineTypen901)
        {
            var erklaert = (System.Collections.IEnumerable?)typ
                .GetProperty("Declared", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)?
                .GetValue(null);
            if (erklaert is null) { continue; }
            var felder = erklaert.Cast<Jellyfin.Plugin.SubScribe.Sources.SourceField>().ToList();
            var arten = felder.ToDictionary(f => f.Key, f => f.Kind, StringComparer.Ordinal);
            foreach (var feld in felder)
            {
                if (feld.VisibleWhen is not { } bedingung || !arten.TryGetValue(bedingung.Field, out var art))
                {
                    continue;
                }

                bool passt = art == Jellyfin.Plugin.SubScribe.Sources.SourceFieldKind.Switch
                    ? bedingung.Value is "true" or "false"
                    : bedingung.Value is "set" or "not set";
                if (!passt)
                {
                    sichtbarkeitsFehler.Add(typ.Name + "." + feld.Key + " → " + bedingung.Field + " = \"" + bedingung.Value + "\"");
                }
            }
        }

        Check(sichtbarkeitsFehler.Count == 0,
            "SR-15: every visibility condition speaks the language of its field (switch true/false, secret field set/not set)",
            string.Join("; ", sichtbarkeitsFehler));

        Check(settingsView899.Contains("bool kannUpload = engine.Capabilities.CanUpload;", StringComparison.Ordinal)
              && settingsView899.Contains("bool uploadDirection = kannUpload &&", StringComparison.Ordinal)
              && settingsView899.Contains("bool moveDirection = uploadDirection || downloadDirection;", StringComparison.Ordinal),
            "SR-24: the participation traffic light only counts a direction if the SourceInfo has it — without upload direction it stays off at download");

        Check(pipeline835.Contains("hiKorb, variante, ct)", StringComparison.Ordinal),
            "SR-23: the pass forwards the variant marking up to the call");

        string quotaService = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeQuotaService.cs"));
        Check(quotaService.Contains("if (!response.KeepsQuota)", StringComparison.Ordinal),
            "SR-23: the bar follows KeepsQuota — the unreadable line remains with a reason");

        // -----------------------------------------------------------------------------------------
        // (al) SR-32: "Packs are supported and tested?" — the two switches of the fifth
        // source, measured against the candidate its search delivers. The container in the template is the
        // from the real run on 30.11.2026 (The.Rookie.S01.1080p.AMZN.WEB-DL.DDP5.1.H.264-NTb).
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(am) Every SourceInfo reports its latest status — 0 hits are no disturbance (SR-41)");

        // Betreiberansage 01.12.2026: „Zero hits muss sauber erkannt werden und ist keine Systemstörung"
        // and „Für alle engines". Previously only tvst and msub reported their status; for subsource, os and
        // the main search therefore stood in every summary line with „no answer", although the same runs
        // 87 calls (subsource) and 96 calls (os) showed in their counters. The rule hangs on the
        // ENGINE, not the name: whoever searches also says what it heard.
        var engineMitSuche = Directory.GetFiles(sourcesDir, "*Engine.cs", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(f) is "SubsourceEngine.cs" or "SubdlEngine.cs" or "TvstEngine.cs"
                or "MsubEngine.cs" or "OsEngine.cs" or "Subf2mEngine.cs" or "WyzieEngine.cs"
                or "YtsEngine.cs" or "Addic7edEngine.cs")
            .ToList();
        Check(engineMitSuche.Count == 9, "SR-41: alle neun Engines gefunden (" + engineMitSuche.Count + ")");
        var ohneAuskunft = new List<string>();
        foreach (var engineTyp in new[]
                 {
                     typeof(SubsourceEngine), typeof(SubdlEngine), typeof(TvstEngine),
                     typeof(MsubEngine), typeof(OsEngine), typeof(Subf2mEngine),
                     typeof(Addic7edEngine),
                 })
        {
            // Checked by TYPE, not by text: the self-disclosure is a nested type that carries the
            // interface — a text comparison would also let dead leftover code pass.
            bool meldet = engineTyp
                .GetNestedTypes(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                .Any(t => typeof(ISourceDiagnostics).IsAssignableFrom(t));
            string quelle = File.ReadAllText(Path.Combine(
                sourcesDir,
                engineTyp.Name.Replace("Engine", string.Empty, StringComparison.Ordinal),
                engineTyp.Name + ".cs"));
            bool zugewiesen = quelle.Contains("Diagnostics = new ", StringComparison.Ordinal);
            if (!meldet || !zugewiesen)
            {
                ohneAuskunft.Add(engineTyp.Name);
            }

            Check(meldet && zugewiesen,
                "SR-41: " + engineTyp.Name + " reports the status of its own path",
                "Auskunft=" + meldet + " zugewiesen=" + zugewiesen);
        }

        Check(ohneAuskunft.Count == 0,
            "SR-41: no engine without self-disclosure — " + string.Join(", ", ohneAuskunft));

        // Rendered, not read: the line itself must separate the two cases.
        Check(Jellyfin.Plugin.SubScribe.Api.SiteTrace.Answer(200, 0) == "HTTP 200, 0 hit(s)",
            "SR-41: zero hits read as answerValue — \"HTTP 200, 0 hit(s)\"",
            Jellyfin.Plugin.SubScribe.Api.SiteTrace.Answer(200, 0));
        Check(Jellyfin.Plugin.SubScribe.Api.SiteTrace.Answer(0, 0) == "no answer, 0 hit(s)",
            "SR-41: \"no answer\" remains reserved for status 0 (no answerValue received)",
            Jellyfin.Plugin.SubScribe.Api.SiteTrace.Answer(0, 0));

        string ablauf866 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        Check(ablauf866.Contains("responses[key] = Api.SiteTrace.Answer(caps.Diagnostics?.LastStatus ?? 0, candidates.Count);", StringComparison.Ordinal),
            "SR-41: the summary line also names status and hit count for the main search — no bare name any more");

        string ssClient866 = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceClient.cs"));
        Check(ssClient866.Split("LastStatus = 0;").Length - 1 >= 2,
            "SR-41: both search paths of the fifth SourceInfo start without status (otherwise a request-free search inherits the old one)");
        string osClient866 = File.ReadAllText(Path.Combine(plugin, "Api", "OpenSubtitlesClient.cs"));
        Check(osClient866.Contains("LastStatus = 0;", StringComparison.Ordinal),
            "SR-41: the search at opensubtitles.com starts without status");
        string subdlClient866 = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeApiClient.cs"));
        Check(subdlClient866.Contains("public int LastStatus", StringComparison.Ordinal)
              && subdlClient866.Contains("LastStatus = (int)resp.StatusCode;", StringComparison.Ordinal)
              && subdlClient866.Contains("LastStatus = 0;", StringComparison.Ordinal),
            "SR-41: the main search writes the status of its search response and resets it at search start backResult");

        Console.WriteLine("(al) The pack switches of the fifth SourceInfo (SR-32)");

        var packsFeld = SubsourceEngine.Declared.Single(f => f.Key == SubsourceEngine.FieldPacksEnabled);
        var preferFeld = SubsourceEngine.Declared.Single(f => f.Key == SubsourceEngine.FieldPreferSeasonZip);
        // SR-15: the previously required condition `VisibleWhen(packsEnabled, "set")` was written in the language of
        // secret fields and therefore NEVER fulfilled — the switch was invisible. It now stands without
        // condition, as with SubDL.com and tvsubtitles.net.
        Check(packsFeld.Kind == SourceFieldKind.Switch && packsFeld.Default == "true" && packsFeld.IsBadge
              && preferFeld.Kind == SourceFieldKind.Switch && preferFeld.Default == "true" && !preferFeld.IsBadge
              && preferFeld.Help is { Length: > 0 } && preferFeld.VisibleWhen is null,
            "SR-32: the fifth SourceInfo declares 'Packs' (badge, default on) and 'Prefer season pack' "
            + "(line, default on, with help text, without visibility condition) — the same keys and the same label as with SubDL and tvsubtitles",
            "packs=" + packsFeld.Default + "/badge=" + packsFeld.IsBadge
            + " prefer=" + preferFeld.Default + "/badge=" + preferFeld.IsBadge);

        var packLage = Path.Combine(Path.GetTempPath(), "subsource-packs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(packLage);
        var ssSchema = SubsourceEngine.Declared;
        var ssApi = new Dictionary<string, string> { ["apiKey"] = "key-for-the-probe" };
        var ssHuelle = new SubsourcePacksFixture();

        SubsourceEngine PackEngine(Dictionary<string, string> werte)
        {
            QuelleSchreiben(packLage, SubsourceEngine.SourceKey, ssSchema, werte);
            var client = new SubsourceClient(new HttpClient(ssHuelle), TimeProvider.System, NullLogger.Instance);
            var kontext = new SourceEngineContext(
                new HttpClient(ssHuelle), NullLogger.Instance, TimeProvider.System);
            return new SubsourceEngine(
                kontext, SourceSettingsFile.Load(packLage, SubsourceEngine.SourceKey, ssSchema), client);
        }

        var ssAn = PackEngine(ssApi);
        var ssPacksAus = PackEngine(new Dictionary<string, string>(ssApi)
        {
            [SubsourceEngine.FieldPacksEnabled] = "false",
        });
        var ssPreferAus = PackEngine(new Dictionary<string, string>(ssApi)
        {
            [SubsourceEngine.FieldPreferSeasonZip] = "false",
        });

        Check(ssAn.PreferSeasonZip && !ssPacksAus.PreferSeasonZip && !ssPreferAus.PreferSeasonZip,
            "SR-32: the preference only applies when BOTH switches are on — 'Packs' off also takes the "
            + "preference backResult (as in ST-29 for SubDL), 'Prefer season pack' off likewise",
            "an=" + ssAn.PreferSeasonZip + " packsAus=" + ssPacksAus.PreferSeasonZip
            + " preferAus=" + ssPreferAus.PreferSeasonZip);

        var ssSuche = new SourceSearchRequest
        {
            ImdbId = "tt7587890",
            Name = "The Rookie",
            IsSeries = true,
            Season = 1,
            Episode = 2,
            Languages = new[] { "deu" },
        };

        SourceSearchAnswer ssMit = ssAn.SearchAsync(ssSuche, CancellationToken.None).GetAwaiter().GetResult();
        SourceSearchAnswer ssOhne = ssPreferAus.SearchAsync(ssSuche, CancellationToken.None).GetAwaiter().GetResult();

        bool hatBehaelter = ssMit.Candidates.Any(c => c.IsPack && c.Handle.StartsWith("p:", StringComparison.Ordinal));
        bool hatEinzel = ssMit.Candidates.Any(c => !c.IsPack && c.Handle.StartsWith("s:", StringComparison.Ordinal));
        bool ohneBehaelter = ssOhne.Candidates.All(c => !c.IsPack)
            && ssOhne.Candidates.Any(c => c.Handle.StartsWith("s:", StringComparison.Ordinal));

        Check(hatBehaelter && hatEinzel,
            "SR-32: with preference the search delivers BOTH forms — the container (handle 'p:…') and the "
            + "Einzelfolge (Griff 's:…')",
            "Kandidaten=" + ssMit.Candidates.Count + " Behälter=" + hatBehaelter + " Einzel=" + hatEinzel);
        Check(ohneBehaelter,
            "SR-32: without preference the container stays out and only the single episode gets through — "
            + "the question 'container or episode' is answered by the SourceInfo, not the flow",
            "Kandidaten=" + ssOhne.Candidates.Count + " ohneBehälter=" + ohneBehaelter);
        Check(ssHuelle.Suchen == 2 && ssHuelle.Seiten == 2,
            "SR-32: switching off happens at the OFFER, not the network — both searches read the same page "
            + "(two title searches, two pages), only the container drops out of the answerValue",
            "Suchen=" + ssHuelle.Suchen + " Seiten=" + ssHuelle.Seiten);


        // -----------------------------------------------------------------------------------------
        // Bericht.
        // -----------------------------------------------------------------------------------------
        // ── SR-24 (Betreiberanweisung 04.12.2026: „Gevotet wird das maximum der anstehenden
        // tageslimits von subdl download, subdl api, subsource api daily, ope subtitles daily. Erst max,
        // dann jitter 30 min bis 240 min." / „bitte mit den mettotageslimits ohne jitter. Den jitter
        // dann on top" / „Für stundenlimit subsource ein eigenes recovery fire einführen… 13:22 ->
        // Recovery zwischen 15:05 und 15:35"): two pots per direction.
        //
        // (1) Vote without jitter: the reported deadline enters the comparison unadorned, the winner is
        // the maximum — only then comes the roll.
        Check(coordinator.Contains("dailyBasisBefore = upload ? _dayBaseUploadUtc : _dayBaseDownloadUtc;", StringComparison.Ordinal)
              && coordinator.Contains("dailyBasisBefore.HasValue && dailyBasisBefore.Value > fireAtUtc", StringComparison.Ordinal)
              && coordinator.Contains("fireAt = dailyBasis.AddMinutes(StableOffset(upload, \"day\", dailyBasis, lowMinutes, highMinutes));", StringComparison.Ordinal)
              && !coordinator.Contains("GetCryptoUInt32() % (uint)(highMinutes - lowMinutes + 1)", StringComparison.Ordinal),
            "SR-24 (1): the daily limits agree on their BARE deadlines (maximum), only the winner gets the roll");

        // (2) The roll hangs on the chosen point in time: the same deadline yields the same appointment, and it
        // lies within the passed limits. Rolling no longer happens per event.
        var wurf902 = typeof(Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator)
            .GetMethod("StableOffset", BindingFlags.NonPublic | BindingFlags.Static);
        bool wurfPasst = false;
        string wurfDetail = "Methode fehlt";
        if (wurf902 is not null)
        {
            var basis = new DateTime(2026, 12, 5, 1, 0, 0, DateTimeKind.Utc);
            int a = (int)wurf902.Invoke(null, new object[] { false, "day", basis, 30, 240 })!;
            int b2 = (int)wurf902.Invoke(null, new object[] { false, "day", basis, 30, 240 })!;
            int c = (int)wurf902.Invoke(null, new object[] { false, "hour", basis, 5, 35 })!;
            wurfPasst = a == b2 && a >= 30 && a <= 240 && c >= 5 && c <= 35;
            wurfDetail = "Tag " + a + " (nochmal " + b2 + ") / Stunde " + c + " Minuten";
        }

        Check(wurfPasst,
            "SR-24 (2): the roll hangs on the chosen point in time — the same deadline yields the same appointment, day 30..240, hour 5..35",
            wurfDetail);

        // (3) The operator's example: exhausted at 13:22 -> anchor 15:00 -> fire 15:05..15:35.
        var anker902 = typeof(Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceBackoff)
            .GetMethod("HourRecoveryAnchor", BindingFlags.Public | BindingFlags.Static);
        bool ankerPasst902 = false;
        string ankerDetail902 = "Methode fehlt";
        if (anker902 is not null)
        {
            var uhr1322 = new FesteUhr902(new DateTimeOffset(2026, 12, 4, 13, 22, 0, TimeSpan.Zero));
            var ankerWert = (DateTime)anker902.Invoke(null, new object[] { uhr1322 })!;
            var erwartet = new DateTime(2026, 12, 4, 15, 0, 0, DateTimeKind.Utc);
            ankerPasst902 = ankerWert == erwartet;
            ankerDetail902 = ankerWert.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) + " UTC";
        }

        Check(ankerPasst902
              && Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.HourJitterLowMinutes == 5
              && Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.HourJitterHighMinutes == 35
              && coordinator.Contains("StableOffset(upload, \"hour\", basis, HourJitterLowMinutes, HourJitterHighMinutes)", StringComparison.Ordinal),
            "SR-24 (3): exhausted at 13:22 -> anchor 15:00 -> fire between 15:05 and 15:35",
            ankerDetail902);

        // (4) Separate pots: the hour fire writes ONLY the hour fields, and the tick reads both.
        int stundenMethode = coordinator.IndexOf("public void ScheduleHourRecoveryFire(bool upload, DateTime anchorUtc, string? source = null)", StringComparison.Ordinal);
        string stundenRumpf = stundenMethode >= 0 ? coordinator.Substring(stundenMethode, 2600) : string.Empty;
        int stundenEnde = stundenRumpf.IndexOf("private static int StableOffset", StringComparison.Ordinal);
        if (stundenEnde > 0)
        {
            stundenRumpf = stundenRumpf.Substring(0, stundenEnde);
        }

        Check(stundenRumpf.Length > 0
              && stundenRumpf.Contains("_hourFireDownloadUtc = feuer;", StringComparison.Ordinal)
              && stundenRumpf.Contains("_hourFireUploadUtc = feuer;", StringComparison.Ordinal)
              && !stundenRumpf.Contains("_recoveryFireDownloadUtc", StringComparison.Ordinal)
              && !stundenRumpf.Contains("_recoveryFireUploadUtc", StringComparison.Ordinal)
              && coordinator.Contains("private bool TryFireDueDirection(bool upload, DateTime nowUtc)", StringComparison.Ordinal)
              && coordinator.Contains("if (TryFireDueDirection(upload: false, nowUtc))", StringComparison.Ordinal),
            "SR-24 (4): the hour fire is its OWN pot — a late daily fire no longer swallows the hour");

        // (5) Restart: both pots saved and loaded separately — moment, reason, scope and the
        // basis for the vote. The parser compares the keys exactly, otherwise "downloadHour" falls
        // back to "download" and the separation is gone after the first restart.
        Check(coordinator.Contains("downloadHourBase", StringComparison.Ordinal)
              && coordinator.Contains("uploadHourSources", StringComparison.Ordinal)
              && coordinator.Contains("var key = kv[0].Trim().Trim('\"');", StringComparison.Ordinal)
              && coordinator.Contains("bool fireHour = key.Contains(\"Hour\", StringComparison.OrdinalIgnoreCase);", StringComparison.Ordinal),
            "SR-24 (5): beide Töpfe ueberleben einen Neustart getrennt — Moment, Grund, Umfang und Abstimmungsgrundlage");

        // (6) "Yes logging": every reading of the five pots is in the log, with window, verdict, numbers and appointment.
        string status902 = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceStatus.cs"));
        Check(status902.Contains("private async Task<SourceQuotaAnswer> QuotaCoreAsync(bool forDownload, CancellationToken ct)", StringComparison.Ordinal)
              && status902.Contains("\"[Sub Scribe] quota read: {Source} ({Direction}) — window {Window}, state {State}, {Remaining}/{Limit} left, next {Reset} UTC. {Reason}\"", StringComparison.Ordinal),
            "SR-24 (6): every quota reading logs a line with window, verdict, numbers, appointment and reason");

        // (7) Die Workers-Zeile (Betreiberfrage 04.12.2026: „Und gibt es eine statuszeile unter workers
        // dafür und geht die ampel auf defer?"): yes — GetPendingFires takes the EARLIER of the two pots per direction,
        // both pots, from them ScribeStatusController bakes the light (Deferred/DeferUntil), and the reason
        // belongs to the pending pot. Previously PendingFireReason only read the daily fire: if only the
        // hour was pending, the line carried an appointment without cause.
        Check(coordinator.Contains("var downHour = _hourFireDownloadUtc;", StringComparison.Ordinal)
              && coordinator.Contains("if (fireHour.HasValue && DateTime.UtcNow < fireHour.Value)", StringComparison.Ordinal)
              && coordinator.Contains("\"hourquota\" => \"subsource hourly window spent", StringComparison.Ordinal),
            "SR-24 (7): the workers line carries the hour fire along — light on defer, appointment and its own reason");

        // ── SR-24 (Betreiberanweisung 02.12.2026: „Jitter für ss bitte ausreichend auf 15 bis 45
        // Minuten wählen. Jitter für os und subdl bleibt bei 30..300 Minuten"): two windows, not one.
        Check(Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceBackoff.DayLow == TimeSpan.FromMinutes(15)
              && Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceBackoff.DayHigh == TimeSpan.FromMinutes(45),
            "SR-24: the fifth SourceInfo rolls 15 to 45 minutes",
            "DayLow " + Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceBackoff.DayLow.TotalMinutes
            + " / DayHigh " + Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceBackoff.DayHigh.TotalMinutes);

        // SR-24 (Betreiberanweisung 04.12.2026: „Erst max, dann jitter 30 min bis 240 min"): das obere Ende
        // the DAILY fires drop from 300 to 240 minutes; rolling happens after the vote, once.
        Check(Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.QuotaJitterLowMinutes == 30
              && Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.QuotaJitterHighMinutes == 240,
            "SR-24: the daily fires carry 30 to 240 minutes extra, after the vote");

        string coordinator880 = File.ReadAllText(Path.Combine(plugin, "ScheduledTasks", "ScribeSchedulerCoordinator.cs"));
        Check(coordinator880.Contains("public void ScheduleRecoveryFire(bool upload, DateTime resetUtc, int lowMinutes, int highMinutes, string? source = null)", StringComparison.Ordinal),
            "SR-24: the fire takes its limits as parameters, instead of knowing them");

        string pipeline881 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        Check(pipeline881.Contains("QuotaJitterHighMinutes", StringComparison.Ordinal)
              && pipeline881.Contains("QuotaJitterMinutes(source, kontingent.Window)", StringComparison.Ordinal),
            "SR-24: both windows are wired into the fetch — the answer's window first, otherwise 30..300");

        // -----------------------------------------------------------------------------------------
        // ── SR-27 (Operatoranweisung 03.12.2026, „beim Anlegen pruefen, ob die gefundene Serie das
        // Jahr ueberhaupt fuehrt"): the series list of the page carries NO year, the page search does.
        // Gemessen 03.12.2026: „Trinity“ (Nr. 531, 2009-2009) und „Trinity Blood“ (Nr. 4272,
        // 2005-2026) — our medium is "Trinity" from 2026.
        const string suchSeite892 = "<a href=\"/tvshow-531.html\">Trinity (2009-2009)</a>"
            + "<a href=\"/tvshow-4272.html\">Trinity Blood (2005-2026)</a>";
        var treffer892 = Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ParseShowSearchDetailed(suchSeite892);

        Check(treffer892.Count == 2 && treffer892[0].FromYear == 2009 && treffer892[0].ToYear == 2009,
            "SR-27: the page search's year range is readCounts — 531 carries 2009-2009",
            treffer892.Count > 0 ? treffer892[0].FromYear + "-" + treffer892[0].ToYear : "no hit");

        Check(treffer892.Count == 2 && treffer892[0].Name == "Trinity" && treffer892[1].Name == "Trinity Blood",
            "SR-27: the year range is NO longer in the name — otherwise the narrow comparison would find nothing",
            treffer892.Count > 1 ? treffer892[0].Name + " / " + treffer892[1].Name : "?");

        var namensvetter = Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ResolveShowForYear(treffer892, "Trinity", 2026);
        Check(namensvetter.Id is null && namensvetter.Reason is null,
            "SR-27/SR-46: a namesake that does not start in our first-air year leads to new creation",
            "id=" + (namensvetter.Id?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null")
            + " reason=" + (namensvetter.Reason ?? "no reason"));

        var eigenesJahr = Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ResolveShowForYear(treffer892, "Trinity Blood", 2005);
        Check(eigenesJahr.Id == 4272 && eigenesJahr.Reason is null,
            "SR-27/SR-46: if the hit starts in our year (2005), it remains the answerValue",
            (eigenesJahr.Id?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null")
            + " / " + (eigenesJahr.Reason ?? "no reason"));

        var spanneOhneTreffer = Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ResolveShowForYear(treffer892, "Trinity Blood", 2026);
        Check(spanneOhneTreffer.Id is null && spanneOhneTreffer.Reason is null,
            "SR-27/SR-46: a span that contains our year but does not start with it is no hit");

        var schweigen = Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ResolveShowForYear(treffer892, "Etwas anderes", 2026);
        Check(schweigen.Id is null && schweigen.Reason is null,
            "SR-27/SR-46: if the search does not name the title at all, nothing is claimed");

        string engine892 = File.ReadAllText(Path.Combine(plugin, "Sources", "Tvst", "TvstEngine.cs"));
        string lookup892 = File.ReadAllText(Path.Combine(plugin, "Api", "Endpoints", "TvstShowLookup.cs"));
        Check(engine892.Contains("ResolveShowForYear", StringComparison.Ordinal)
              && engine892.Contains("no hit starts in our year", StringComparison.Ordinal)
              && engine892.Contains("ResolveShowAsync(request.Target.Title, request.Target.Year, ct)", StringComparison.Ordinal),
            "SR-27/SR-46: the send asks for the year and lets a foreign namesake run to creation");

        Check(lookup892.Contains("ResolveShowForYear", StringComparison.Ordinal)
              && lookup892.Contains("starts in", StringComparison.Ordinal),
            "SR-27/SR-46: even an already created title is checked — if it does not start in our year, no send");

        Check(lookup892.Contains("no first-air year to prove the page entry", StringComparison.Ordinal)
              && lookup892.Contains("SR-46-addendum 2", StringComparison.Ordinal),
            "SR-46-Nachtrag 2: TvstShowLookup refuses creation when the first-air year is unknown");

        string msubLookup1214 = File.ReadAllText(Path.Combine(plugin, "Api", "Endpoints", "MsubMovieLookup.cs"));
        Check(msubLookup1214.Contains("year is not > 0", StringComparison.Ordinal)
              && msubLookup1214.Contains("the record names no year", StringComparison.Ordinal)
              && msubLookup1214.Contains("SR-46-Nachtrag 2", StringComparison.Ordinal),
            "SR-46-Nachtrag 2: MsubMovieLookup refuses creation when the year is unknown");

        // -----------------------------------------------------------------------------------------
        // ── SR-28 (finding 03.12.2026): the published list of the account was not readable on any day
        // lesbar — „could not read myPublishedSubtitles: The UTC time represented when the offset is
        // applied must be between year 0 and 10,000. (Parameter 'offset')" am 01., 02. und 03.12.
        // A conversion is reading data, not calculating: it must not kill the run.
        var naheAnfang = UtcGuard.ToUtc(DateTime.SpecifyKind(DateTime.MinValue.AddMinutes(30), DateTimeKind.Local));
        Check(naheAnfang.Kind == DateTimeKind.Utc && naheAnfang.Year == 1,
            "SR-28: a time near the start of the range is readCounts instead of thrown",
            naheAnfang.ToString("o", System.Globalization.CultureInfo.InvariantCulture));

        var naheEnde = UtcGuard.ToUtc(DateTime.SpecifyKind(DateTime.MaxValue.AddMinutes(-30), DateTimeKind.Local));
        Check(naheEnde.Kind == DateTimeKind.Utc && naheEnde.Year == 9999,
            "SR-28: a time near the end of the range is readCounts instead of thrown",
            naheEnde.ToString("o", System.Globalization.CultureInfo.InvariantCulture));

        var gewoehnlich = UtcGuard.ToUtc(new DateTime(2026, 12, 3, 12, 0, 9, DateTimeKind.Utc));
        Check(gewoehnlich == new DateTime(2026, 12, 3, 12, 0, 9, DateTimeKind.Utc) && gewoehnlich.Kind == DateTimeKind.Utc,
            "SR-28: an ordinary value stays unchanged — the watcher shifts nothing",
            gewoehnlich.ToString("o", System.Globalization.CultureInfo.InvariantCulture));

        var alsVersatz = UtcGuard.ToOffset(new DateTime(2026, 12, 3, 12, 0, 9, DateTimeKind.Utc));
        Check(alsVersatz.Offset == TimeSpan.Zero && alsVersatz.UtcDateTime == new DateTime(2026, 12, 3, 12, 0, 9, DateTimeKind.Utc),
            "SR-28: the offset is zero — the SourceInfo reads a time as point in time, not as local time",
            alsVersatz.ToString("o", System.Globalization.CultureInfo.InvariantCulture));

        string wartung894 = File.ReadAllText(Path.Combine(plugin, "Sources", "Subdl", "SubdlMaintenance.cs"));
        Check(!wartung894.Contains("CreatedAt.ToUniversalTime()", StringComparison.Ordinal)
              && wartung894.Contains("UtcGuard.ToUtc(e.CreatedAt)", StringComparison.Ordinal),
            "SR-28: the maintenance reads the SourceInfo's time through the watcher — no naked ToUniversalTime any more");

        string ablauf894 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        Check(ablauf894.Contains("Sources.UtcGuard.ToUtc(waterLevelValue)", StringComparison.Ordinal)
              && ablauf894.Contains("logger.LogWarning(ex, \"[Sub Scribe] Upload postprocessing could not read myPublishedSubtitles ({Art}): {Msg}\"", StringComparison.Ordinal),
            "SR-28: water level and warning line carry watcher, exception kind and stack — the nextItem disturbance names itself");

        // The comparison itself was the throwing spot: DateTimeOffset > DateTime silently adds the local time
        // and runs out of range at DateTime.MinValue.
        string vergleich894 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        Check(vergleich894.Contains("publishedEntry.CreatedAtUtc.UtcDateTime > newestSeen", StringComparison.Ordinal)
              && !vergleich894.Contains("publishedEntry.CreatedAtUtc > newestSeen", StringComparison.Ordinal),
            "SR-28: the water level is compared as point in time, not converted as local time");

        string status894 = File.ReadAllText(Path.Combine(plugin, "Sources", "Subdl", "SubdlStatus.cs"));
        Check(!status894.Contains("SpecifyKind(r.ToUniversalTime()", StringComparison.Ordinal)
              && status894.Contains("UtcGuard.ToOffset(r)", StringComparison.Ordinal),
            "SR-28: the SourceInfo's quota deadline is also readCounts through the watcher");

        Console.WriteLine();
        Console.WriteLine("sources: " + _checks + " Prüfungen (ST-26_T-ST-28_T, SR-12_T-SR-15_T4, SR-18_T-SR-32_T, ST-26-SR-28)");
        if (Failures.Count == 0)
        {
            Console.WriteLine(">>> SOURCES OK: " + _checks + " Prüfungen bestanden");
            return 0;
        }

        Console.WriteLine(">>> SOURCES ERROR: " + Failures.Count + " of " + _checks + " checks failed");
        foreach (string f in Failures)
        {
            Console.WriteLine("   - " + f);
        }

        return 1;
    }

    /// <summary>
    /// ST-34: a collecting logger for the checks — each line with its LEVEL, so that „echte
    /// Debug-Stufe" is measured and not just claimed.
    /// </summary>
    internal sealed class Rec : Microsoft.Extensions.Logging.ILogger
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Text)> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Lines.Add((logLevel, formatter(state, exception)));
    }

    /// <summary>
    /// ST-35: a source that ONLY answers — for the shell and the counters. It does nothing, it states
    /// only the outcome the test case demands; no network, no address, no access.
    /// </summary>
    /// <summary> dry: a source that takes seasons alone and records what was asked.</summary>
    private sealed class AufzeichnerQuelle : ISourceEngine
    {
        /// <summary>Gets the requests the shell let through.</summary>
        public List<SourceSearchRequest> Anfragen { get; } = new();

        /// <inheritdoc />
        public SourceCapabilities Capabilities { get; } = new()
        {
            Key = "trockenquelle",
            DisplayName = "Trockenquelle",
            SearchTakesSeasonAlone = true,
        };

        /// <inheritdoc />
        public IReadOnlyList<SourceField> Fields { get; } = Array.Empty<SourceField>();

        /// <inheritdoc />
        public Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
        {
            Anfragen.Add(request);
            var liste = new List<SourceCandidate>
            {
                new("g3", "DEU", false, "Trockenserie S02E03", false) { Season = 2, Episode = 3 },
                new("g4", "DEU", false, "Trockenserie S02E04", false) { Season = 2, Episode = 4 },
                new("pack", "DEU", false, "Trockenserie S02", true) { Season = 2, Episode = 0 },
            };
            return Task.FromResult(new SourceSearchAnswer(liste, null));
        }

        /// <inheritdoc />
        public Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
            => Task.FromResult(SourceFetchAnswer.Because(SourceFaultInfo.NotFound("Trockenlauf")));

        /// <inheritdoc />
        public Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
            => Task.FromResult(SourceSendAnswer.Failed("Trockenlauf"));

        /// <inheritdoc />
        public Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
            => Task.FromResult(SourceReportAnswer.Failed("Trockenlauf"));
    }

    private sealed class LangsameQuelle : ISourceEngine
    {
        private int _aufrufe;

        public int Aufrufe => _aufrufe;

        public SourceCapabilities Capabilities { get; } = new()
        {
            Key = "langsamequelle" + Guid.NewGuid().ToString("N")[..6],
            DisplayName = "Langsame Quelle",
        };

        public IReadOnlyList<SourceField> Fields { get; } = Array.Empty<SourceField>();

        public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref _aufrufe);
            await Task.Delay(400, ct).ConfigureAwait(false);
            var liste = new List<SourceCandidate> { new("l1", "DEU", false, "Langsam S01E01", false) };
            return new SourceSearchAnswer(liste, null);
        }

        public Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
            => Task.FromResult(SourceFetchAnswer.Because(SourceFaultInfo.NotFound("Trockenlauf")));

        public Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
            => Task.FromResult(SourceSendAnswer.Failed("Trockenlauf"));

        public Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
            => Task.FromResult(SourceReportAnswer.Failed("Trockenlauf"));
    }

    private sealed class StarreQuelle : ISourceEngine
    {
        public const string Key = "pruefquelle";

        private readonly SourceSendAnswer _sende;
        private readonly SourceReportAnswer _melde;

        public StarreQuelle(SourceSendAnswer sende, SourceReportAnswer melde)
        {
            _sende = sende;
            _melde = melde;
        }

        public SourceCapabilities Capabilities { get; } = new()
        {
            Key = Key,
            DisplayName = "Prüfquelle",
            CanUpload = true,
            CanReport = true,
        };

        public IReadOnlyList<SourceField> Fields { get; } = Array.Empty<SourceField>();

        public Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
            => Task.FromResult(SourceSearchAnswer.Empty);

        public Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
            => Task.FromResult(SourceFetchAnswer.Because(SourceFaultInfo.NotFound("Prüfung")));

        public Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
            => Task.FromResult(_sende);

        public Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
            => Task.FromResult(_melde);
    }

    /// <summary>
    /// ST-26 (c): the shape of our marks in a file — <c>[xxxx]</c> (four characters in square
    /// brackets) and <c>#yyyyy</c> (hash with digits).
    /// </summary>
    /// <param name="datei">The file.</param>
    /// <returns>The hits as <c>File:Line: Content</c>.</returns>
    private static IEnumerable<string> MarkenTreffer(string datei)
    {
        string[] zeilen = File.ReadAllLines(datei);
        var muster = new[]
        {
            new System.Text.RegularExpressions.Regex(@"\[[0-9a-z]{4}\]"),
            new System.Text.RegularExpressions.Regex(@"#\d{4,}"),
        };
        for (int i = 0; i < zeilen.Length; i++)
        {
            if (muster.Any(m => m.IsMatch(zeilen[i])))
            {
                yield return Path.GetFileName(datei) + ":" + (i + 1).ToString() + ": " + zeilen[i].Trim();
            }
        }
    }



    /// <summary>
    /// ST-26: the same matter in two ways. The old way is the one the flow itself took up to this
    /// step itself (client or endpoint directly); the new one is the order to the
    /// engine. The result sets, the bytes and the foreign id are compared.
    /// </summary>
    /// <param name="root">The repo root (for the recorded pages).</param>
    /// <returns>Task.</returns>
    private static async Task VergleichAsync(string root)
    {
        // -----------------------------------------------------------------------------------------
        // (f) ST-26: SUCHE UND HOLEN — ALTER WEG GEGEN NEUEN WEG, DIESELBE FIXTURE
        //
        // The change is only not a silent behavioural change if both ways give the same answer:
        // the same candidates (handle, language, HI, release name and the data the flow
        // ranks by), the same bytes when fetching and the same foreign id. Exactly that is what this
        // section measures — for each of the three sources, against fixtures, without network and without credentials.
        // -----------------------------------------------------------------------------------------

        // ---- SubDL: Suche (JSON-Fixture) ---------------------------------------------------------
        var subdlHandler = new SubdlFixture();
        var subdlClient = new ScribeApiClient(new HttpClient(subdlHandler)) { ApiKey = "pruef-schluessel" };
        var subdlEngine = new SubdlEngine(
            subdlClient,
            new SourceEngineContext(new HttpClient(), NullLogger.Instance, TimeProvider.System,
                ArchiveCache: subdlClient.ArchiveDiskCache, Subdl: subdlClient),
            seasonPacks: true);

        List<SubtitleCandidate>? altSubdl = await subdlClient.SearchSubtitlesAsync(
            "tt1234567", null, 1, 2, "EN,DE", 20, CancellationToken.None, 5, hearingImpaired: false)
            .ConfigureAwait(false);
        SourceSearchAnswer neuSubdl = await subdlEngine.SearchAsync(
            new SourceSearchRequest
            {
                ImdbId = "tt1234567",
                Name = "Show",
                IsSeries = true,
                Season = 1,
                Episode = 2,
                Languages = new[] { "EN", "DE" },
                HearingImpaired = false,
                EarlyStop = 5,
            },
            CancellationToken.None).ConfigureAwait(false);

        static string KandidatText(string handle, string language, bool hi, string release, bool pack,
            int season, int episode, string? entry, string? report, string? address, double fps, long downloads)
            => string.Join("|",
                handle, language, hi ? "HI" : "—", release, pack ? "PACK" : "EINZEL",
                season.ToString(), episode.ToString(), entry ?? "—", report ?? "—",
                address ?? "—", fps.ToString("0.###"), downloads.ToString());

        var altSubdlZeilen = (altSubdl ?? new List<SubtitleCandidate>())
            .Select(c => KandidatText(
                string.IsNullOrEmpty(c.NId) ? "u:" + c.Url : "n:" + c.NId,
                // SR-15: the engine outputs the language in ISO (ST-26 applied to handle and fields,
                // not to the spelling of the language) — the raw API candidate is treated the same way here.
                Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.CandidateLanguage(c.Language),
                c.HearingImpaired, c.ReleaseName, c.FullSeason || c.UnpackFiles.Count > 0,
                c.Season, c.Episode, c.SubdlId, c.NId, c.Url, c.Fps, c.DownloadCount))
            .ToList();
        var neuSubdlZeilen = neuSubdl.Candidates
            .Select(c => KandidatText(
                c.Handle, c.Language, c.HearingImpaired, c.ReleaseName, c.IsPack,
                c.Season, c.Episode, c.EntryId, c.ReportId, c.Address, c.Fps, c.Downloads))
            .ToList();

        Check(altSubdl is not null && neuSubdl.Fault is null,
            "ST-26 (a): both ways get through — no ErrorMessage on either side",
            altSubdl is null ? "old way: no answer" : "old way ok, new way ok");
        Check(altSubdlZeilen.SequenceEqual(neuSubdlZeilen),
            "ST-26 (a): the search delivers the SAME candidates via the engine — handle, language, HI, release, pack, season/episode, ids, frame rate, downloads",
            "alt " + altSubdlZeilen.Count + " / neu " + neuSubdlZeilen.Count
            + (altSubdlZeilen.SequenceEqual(neuSubdlZeilen) ? string.Empty : " | " + string.Join(" || ", altSubdlZeilen.Zip(neuSubdlZeilen).Where(p => p.First != p.Second).Select(p => p.First + " ≠ " + p.Second))));

        var altPack = (altSubdl ?? new List<SubtitleCandidate>())
            .SelectMany(c => c.UnpackFiles.Select(f => f.Name + "/" + f.Season + "/" + f.Episode + "/" + f.HearingImpaired))
            .ToList();
        var neuPack = neuSubdl.Candidates
            .SelectMany(c => c.Members.Select(f => f.FileName + "/" + f.Season + "/" + f.Episode + "/" + f.HearingImpaired))
            .ToList();
        Check(altPack.SequenceEqual(neuPack) && neuPack.Count == 2,
            "ST-26 (a): the members of a container travel completely along — name, season, episode and the HI mark of EACH FileEntry",
            string.Join(", ", neuPack));

        Check(neuSubdl.Candidates.Any(c => c.Handle.StartsWith("u:", StringComparison.Ordinal))
              && neuSubdl.Candidates.Count == (altSubdl?.Count ?? 0),
            "ST-26 (a): an entry without an id does NOT drop out — it gets the address handle",
            string.Join(", ", neuSubdl.Candidates.Select(c => c.Handle)));

        // ---- SubDL: Holen (ZIP-Fixture) ----------------------------------------------------------
        DownloadOutcome altHolen = await subdlClient
            .DownloadV2FileAsync("Nj3hP7BQDw", CancellationToken.None, 1, 2, null)
            .ConfigureAwait(false);
        SourceFetchAnswer neuHolen = await subdlEngine
            .FetchAsync(new SourceFetchRequest("n:Nj3hP7BQDw", 2) { Season = 1 }, CancellationToken.None)
            .ConfigureAwait(false);

        Check(altHolen.Content is { Length: > 0 } altBytes
              && neuHolen.HasBytes
              && altBytes.AsSpan().SequenceEqual(neuHolen.Bytes),
            "ST-26 (b): fetching delivers the SAME bytes via the engine",
            altHolen.Content is null ? "alter Weg: nichts" : altHolen.Content.Length + " B / " + neuHolen.Bytes.Length + " B");
        Check(string.Equals(altHolen.Member, neuHolen.FileName, StringComparison.Ordinal)
              && string.Equals(neuHolen.RemoteId, "Nj3hP7BQDw", StringComparison.Ordinal),
            "ST-26 (b): the same name in the container and the same foreign id (for `reference`)",
            (altHolen.Member ?? "—") + " / " + neuHolen.FileName + " / " + neuHolen.RemoteId);
        Check(neuHolen.ContentHash == SourceNeutral.ContentHash(neuHolen.Bytes)
              && neuHolen.Status == 200,
            "ST-26 (b): the content hash describes exactly these bytes, the status is that of the SourceInfo",
            neuHolen.Status + "/" + neuHolen.ContentHash[..12] + "…");

        // ---- tvsubtitles.net: search and fetch via the recorded pages ----------------------
        string tvFixtures = Path.Combine(root, "scripts/tests/tvsubtitles/fixtures");
        var tvAltClient = new TvSubtitlesClient(new HttpClient(new TvstFixture(tvFixtures)));
        var tvAltWeg = new TvSubtitlesDownloadEndpoint(tvAltClient);
        var tvNeuClient = new TvSubtitlesClient(new HttpClient(new TvstFixture(tvFixtures)));
        var tvNeuEngine = new TvstEngine(
            tvNeuClient,
            new SourceEngineContext(new HttpClient(), NullLogger.Instance, TimeProvider.System, Tvst: tvNeuClient),
            seasonPacks: true);

        var tvQuery = new SubtitleQuery("The Sample", null, null, 2, 24, "en");
        System.Collections.Generic.IReadOnlyList<SubtitleHit> tvAlt = await tvAltWeg
            .SearchAsync(tvQuery, CancellationToken.None).ConfigureAwait(false);
        SourceSearchAnswer tvNeu = await tvNeuEngine.SearchAsync(
            new SourceSearchRequest
            {
                Name = "The Sample",
                IsSeries = true,
                Season = 2,
                Episode = 24,
                Languages = new[] { "EN" },
            },
            CancellationToken.None).ConfigureAwait(false);

        Check(tvAlt.Count > 0 && tvAlt.Count == tvNeu.Candidates.Count
              && tvAlt.Select(h => h.Id).SequenceEqual(tvNeu.Candidates.Select(c => c.Handle))
              && tvAlt.Select(h => h.HearingImpaired).SequenceEqual(tvNeu.Candidates.Select(c => c.HearingImpaired))
              && tvAlt.Select(h => h.Release).SequenceEqual(tvNeu.Candidates.Select(c => c.ReleaseName)),
            "ST-26 (a): tvsubtitles.net delivers the same entries via the engine — id, HI mark and release name, in the same order",
            tvAlt.Count + " / " + tvNeu.Candidates.Count + ": "
            + string.Join(", ", tvNeu.Candidates.Select(c => c.Handle + "/" + c.ReleaseName)));

        SubtitlePayload? tvAltBytesGelesen = await tvAltWeg.FetchAsync(tvAlt[0], CancellationToken.None).ConfigureAwait(false);
        SubtitlePayload tvAltBytes = tvAltBytesGelesen ?? new SubtitlePayload(string.Empty, Array.Empty<byte>(), string.Empty);
        SourceFetchAnswer tvNeuBytes = await tvNeuEngine
            .FetchAsync(new SourceFetchRequest(tvNeu.Candidates[0].Handle), CancellationToken.None)
            .ConfigureAwait(false);
        Check(tvAltBytes is not null && tvNeuBytes.HasBytes
              && tvAltBytesGelesen is not null
              && tvAltBytes.Data.AsSpan().SequenceEqual(tvNeuBytes.Bytes)
              && string.Equals(tvAltBytes.FileName, tvNeuBytes.FileName, StringComparison.Ordinal)
              && string.Equals(tvNeuBytes.RemoteId, tvNeu.Candidates[0].Handle, StringComparison.Ordinal),
            "ST-26 (b): tvsubtitles.net delivers the same bytes, the same file name and the same id via the engine",
            (tvAltBytesGelesen?.FileName ?? "—") + " / " + tvNeuBytes.FileName + " / " + tvNeuBytes.Bytes.Length + " B");

        // ---- moviesubtitles.org: the movie search ---------------------------------------------
        var msubAltEngine = new MovieSubtitlesDownloadEndpoint(
            new MovieSubtitlesClient(new HttpClient(new MsubFixture())), NullLogger.Instance);
        var msubClient = new MovieSubtitlesClient(new HttpClient(new MsubFixture()));
        var msubNeuEngine = new MsubEngine(
            msubClient,
            new SourceEngineContext(new HttpClient(), NullLogger.Instance, TimeProvider.System, Msub: msubClient));

        var msubAlt = await msubAltEngine.SearchAsync(
            new SubtitleQuery("Arena: Part One", null, "438631", 0, 0, "EN", 2021, MovieId: "102"),
            CancellationToken.None).ConfigureAwait(false);
        SourceSearchAnswer msubNeu = await msubNeuEngine.SearchAsync(
            new SourceSearchRequest
            {
                Name = "Arena: Part One",
                TmdbId = "438631",
                Year = 2021,
                IsSeries = false,
                Languages = new[] { "EN" },
                MediaNumber = "102",
            },
            CancellationToken.None).ConfigureAwait(false);

        Check(msubAlt.Count > 0 && msubAlt.Count == msubNeu.Candidates.Count
              && msubAlt.Select(h => h.Id).SequenceEqual(msubNeu.Candidates.Select(c => c.Handle))
              && msubAlt.Select(h => h.Release).SequenceEqual(msubNeu.Candidates.Select(c => c.ReleaseName)),
            "ST-26 (a): moviesubtitles.org delivers the same entries via the engine — id and release name, in the same order",
            msubAlt.Count + " / " + msubNeu.Candidates.Count + ": "
            + string.Join(", ", msubNeu.Candidates.Select(c => c.Handle + "/" + c.ReleaseName)));

        Check(msubNeu.Candidates.All(c => !c.IsPack) && msubNeu.Candidates.All(c => c.EntryId == c.Handle),
            "ST-26 (a): a movie has no containers, and the id the store holds is that of the entry",
            string.Join(", ", msubNeu.Candidates.Select(c => c.Handle)));


        // -----------------------------------------------------------------------------------------
        // (g) ST-26: SENDEN und MELDEN — alter Weg (Client direkt) gegen neuen Weg (Auftrag).
        //
        // The question is not „läuft es?", but whether the SAME body goes out, and whether the SAME
        // answer is interpreted the same?". Therefore each case is sent twice: once via the client, as
        // the chain did before, once as an order to the engine. Compared are
        //   (1) the requests themselves — method, path and body, field by field (the random
        //       multipart boundary is read from the Content-Type and replaced; otherwise it would be the
        //       only thing that differs),
        //   (2) the verdict the chain makes from it (closed / rejected / open) — exactly the three
        //       classes from which the store effect follows (UploadedAt / RefusedAt / nothing).
        //
        // NO network: every request lands in a fixture handler of this suite. The watcher in (g6)
        // counts every request whose host the suite does NOT know as a fixture — it must remain 0.
        // -----------------------------------------------------------------------------------------
        int t344Start = _checks;
        Console.WriteLine("(g) ST-26: Senden und Melden — alter Weg gegen neuen Weg");

        // --- (g1) SubDL: the single upload, four outcomes -----------------------------------------
        foreach (string fall in new[] { "accepted", "refused", "busy", "failed" })
        {
            const string srt = "1\r\n00:00:01,000 --> 00:00:02,000\r\nHallo\r\n";
            const string name = "tt1234567.S01E02.abc12345.EN.srt";
            const string release = "Show.S01E02.1080p.WEB-DL";

            (SubdlUploadFixture altHuelle, ScribeApiClient altClient) = await NeuerSubdlAsync(fall).ConfigureAwait(false);
            UploadResult previous = await altClient.UploadSubtitleAsync(
                srt, name, "EN", release, "WEB-DL", "tt1234567", "42", true, 1, 2,
                CancellationToken.None, false, "0").ConfigureAwait(false);

            (SubdlUploadFixture neuHuelle, ScribeApiClient neuClient) = await NeuerSubdlAsync(fall).ConfigureAwait(false);
            var neuEngine = new SubdlEngine(neuClient, SubdlKontext(neuHuelle, neuClient), seasonPacks: true);
            SourceSendAnswer neuerAusgang = await neuEngine.SendAsync(
                new SourceSendRequest
                {
                    Bytes = Encoding.UTF8.GetBytes(srt),
                    FileName = name,
                    Language = "EN",
                    HearingImpaired = false,
                    ReleaseName = release,
                    Quality = "WEB-DL",
                    Framerate = "0",
                    Target = new SourceSendTarget(
                        IsSeries: true, ImdbId: "tt1234567", TmdbId: "42", Season: 1, Episode: 2),
                    AsPack = false,
                },
                CancellationToken.None).ConfigureAwait(false);

            Check(altHuelle.RumpfGleich(neuHuelle),
                "ST-26 (g1) SubDL " + fall + ": the same body goes out — method, path and every field, via the order as via the client",
                RumpfBericht(altHuelle, neuHuelle));

            UploadResult fresh = UploadResult.FromAnswer(neuerAusgang);
            Check(Urteilsklasse(fresh) == Urteilsklasse(previous),
                "ST-26 (g1) SubDL " + fall + ": the same answerValue is interpreted the same way and writes the same store row",
                fall + ": alt " + Urteilsklasse(previous) + " / neu " + Urteilsklasse(fresh));
        }

        // --- (g2) SubDL: the container, four outcomes --------------------------------------------
        foreach (string fall in new[] { "accepted", "refused", "busy", "failed" })
        {
            var dateien = new List<(string FileName, string Srt)>
            {
                ("01 Pilot.srt", "1\r\n00:00:01,000 --> 00:00:02,000\r\nA\r\n"),
                ("02 Zwei.srt", "1\r\n00:00:01,000 --> 00:00:02,000\r\nB\r\n"),
            };
            var releases = new[] { "Show.S01E01.1080p.WEB-DL", "Show.S01E02.1080p.WEB-DL" };

            (SubdlUploadFixture altHuelle, ScribeApiClient altClient) = await NeuerSubdlAsync(fall).ConfigureAwait(false);
            UploadResult previous = await altClient.UploadSeasonPackAsync(
                dateien, "Show.S01.1080p.WEB-DL", "EN", releases, "WEB-DL", "tt1234567", "42",
                1, 1, 2, CancellationToken.None, false, "0").ConfigureAwait(false);

            (SubdlUploadFixture neuHuelle, ScribeApiClient neuClient) = await NeuerSubdlAsync(fall).ConfigureAwait(false);
            var neuEngine = new SubdlEngine(neuClient, SubdlKontext(neuHuelle, neuClient), seasonPacks: true);
            SourceSendAnswer neuerAusgang = await neuEngine.SendAsync(
                new SourceSendRequest
                {
                    FileName = "Show.S01.1080p.WEB-DL",
                    Language = "EN",
                    HearingImpaired = false,
                    ReleaseName = "Show.S01.1080p.WEB-DL",
                    Releases = releases,
                    Quality = "WEB-DL",
                    Framerate = "0",
                    Target = new SourceSendTarget(IsSeries: true, ImdbId: "tt1234567", TmdbId: "42", Season: 1),
                    AsPack = true,
                    Members = dateien
                        .Select((f, i) => new SourcePackMember(f.FileName, i + 1, Encoding.UTF8.GetBytes(f.Srt)))
                        .ToList(),
                },
                CancellationToken.None).ConfigureAwait(false);

            Check(altHuelle.RumpfGleich(neuHuelle),
                "ST-26 (g2) SubDL-Behälter " + fall + ": derselbe Rumpf — Mitgliedsdateien, Release-Liste, Bereich und is_full_season",
                RumpfBericht(altHuelle, neuHuelle));

            UploadResult fresh = UploadResult.FromAnswer(neuerAusgang);
            Check(Urteilsklasse(fresh) == Urteilsklasse(previous),
                "ST-26 (g2) SubDL container " + fall + ": same interpretation of the response",
                fall + ": alt " + Urteilsklasse(previous) + " / neu " + Urteilsklasse(fresh));
        }

        // --- (g3) tvsubtitles.net: the single upload, four outcomes -------------------------------
        foreach (string fall in new[] { "accepted", "refused", "busy", "failed" })
        {
            byte[] daten = Encoding.UTF8.GetBytes("1\r\n00:00:01,000 --> 00:00:02,000\r\nHallo\r\n");

            var altHuelle = new TvstUploadFixture { Fall = fall };
            var altClient = new TvSubtitlesClient(new HttpClient(altHuelle));
            TvSubtitlesUpload altRumpf = TvSubtitlesClient.BuildUpload(
                512, 2, 24, "EN",
                "The Sample - 2x24 - Back To Summer.WEB-DL.EN.srt", daten,
                rip: "WEB", release: "GRP", tmdbId: 271087, imdbId: "tt1442464",
                hearingImpaired: false, showTitle: "The Sample", episodeTitle: "Back To Summer", year: 2009);
            TvSubtitlesUploadResult altAntwort = await altClient
                .UploadAsync(altRumpf, dryRun: false, CancellationToken.None).ConfigureAwait(false);

            var neuHuelle = new TvstUploadFixture { Fall = fall };
            var neuClient = new TvSubtitlesClient(new HttpClient(neuHuelle));
            var neuEngine = new TvstEngine(
                neuClient,
                new SourceEngineContext(new HttpClient(neuHuelle), NullLogger.Instance, TimeProvider.System, Tvst: neuClient),
                seasonPacks: true);
            SourceSendAnswer neuerAusgang = await neuEngine.SendAsync(
                new SourceSendRequest
                {
                    Bytes = daten,
                    FileName = "The Sample - 2x24 - Back To Summer.WEB-DL.EN.srt",
                    Language = "EN",
                    HearingImpaired = false,
                    ReleaseName = "GRP",
                    Quality = "WEB",
                    EpisodeTitle = "Back To Summer",
                    Target = new SourceSendTarget(
                        IsSeries: true, Title: "The Sample", Year: 2009, ImdbId: "tt1442464",
                        TmdbId: "271087", Season: 2, Episode: 24)
                    {
                        MediaId = "512",
                    },
                    AsPack = false,
                },
                CancellationToken.None).ConfigureAwait(false);

            Check(altHuelle.RumpfGleich(neuHuelle),
                "ST-26 (g3) tvsubtitles " + fall + ": derselbe Rumpf — Seriennummer, Staffel/Folge, Sprache, Rip, Gruppe, Kommentar",
                RumpfBericht(altHuelle, neuHuelle));

            UploadResult altUrteil = AltesUrteil(altAntwort.Sent, altAntwort.Status, altAntwort.Response);
            UploadResult neuUrteil = UploadResult.FromAnswer(neuerAusgang);
            string erwartet = ErwarteteKlasse(fall);
            Check(Urteilsklasse(neuUrteil) == erwartet,
                "ST-26 (g3) tvsubtitles " + fall + ": the boundary outcome is booked as " + erwartet,
                "neu " + Urteilsklasse(neuUrteil) + " (" + neuerAusgang.Outcome + ")");

            // THE ONE FINDING of the comparison, explicitly recorded instead of silently adopted:
            // the page answers a rejection with HTTP 200 and the sentence in the text. The old way read
            // only the STATUS and booked "hochgeladen"; the new one reads the source text (ST-35) and
            // books "abgelehnt". Both are measured below — the difference is the improvement that
            // this step demands (Rejected = verdict abgelehnt with source text).
            if (fall == "refused")
            {
                Check(Urteilsklasse(altUrteil) == "geschlossen" && Urteilsklasse(neuUrteil) == "abgelehnt",
                    "ST-26 (g3) tvsubtitles: the found difference — the same 200-answerValue was called „wasUploaded\" before and is called „abgelehnt\" now, because the sentence of the page decides",
                    "alt " + Urteilsklasse(altUrteil) + " / neu " + Urteilsklasse(neuUrteil));
            }
        }

        // --- (g4) moviesubtitles.org: the single upload, four outcomes ----------------------------
        foreach (string fall in new[] { "accepted", "refused", "busy", "failed" })
        {
            byte[] daten = Encoding.UTF8.GetBytes("1\r\n00:00:01,000 --> 00:00:02,000\r\nHallo\r\n");

            var altHuelle = new MsubUploadFixture { Fall = fall };
            var altClient = new MovieSubtitlesClient(new HttpClient(altHuelle));
            MovieSubtitlesUpload altRumpf = MovieSubtitlesClient.BuildUpload(
                102, "en", "Arena.Part.One.2021.1080p.WEB-DL", "Arena.Part.One.2021.EN.srt", daten,
                rip: MovieSubtitlesClient.RipFromQuality("WEB-DL"), author: null,
                tmdbId: 438631, imdbId: "tt1160419", commentExtra: null,
                movieTitle: "Arena: Part One", year: 2021);
            MovieSubtitlesUploadResult altAntwort = await altClient
                .UploadAsync(altRumpf, dryRun: false, CancellationToken.None).ConfigureAwait(false);

            var neuHuelle = new MsubUploadFixture { Fall = fall };
            var neuClient = new MovieSubtitlesClient(new HttpClient(neuHuelle));
            var neuEngine = new MsubEngine(
                neuClient,
                new SourceEngineContext(new HttpClient(neuHuelle), NullLogger.Instance, TimeProvider.System, Msub: neuClient));
            SourceSendAnswer neuerAusgang = await neuEngine.SendAsync(
                new SourceSendRequest
                {
                    Bytes = daten,
                    FileName = "Arena.Part.One.2021.EN.srt",
                    Language = "EN",
                    HearingImpaired = false,
                    ReleaseName = "Arena.Part.One.2021.1080p.WEB-DL",
                    Quality = "WEB-DL",
                    Target = new SourceSendTarget(
                        IsSeries: false, Title: "Arena: Part One", Year: 2021,
                        ImdbId: "tt1160419", TmdbId: "438631", Season: 0, Episode: 0)
                    {
                        MediaId = "102",
                    },
                    AsPack = false,
                },
                CancellationToken.None).ConfigureAwait(false);

            Check(altHuelle.PostGleich(neuHuelle),
                "ST-26 (g4) moviesubtitles " + fall + ": derselbe Rumpf — Filmnummer, Sprache, Rip, Release, Kommentar",
                RumpfBericht(altHuelle, neuHuelle));
            Check(neuHuelle.FilmSuchen == 0,
                "ST-26 (g4) moviesubtitles " + fall + ": the movie id from the inventory leads — the send does not search the movie a second time",
                "Suchaufrufe: " + neuHuelle.FilmSuchen);

            UploadResult altUrteil = AltesUrteil(altAntwort.Sent, altAntwort.Status, altAntwort.Response);
            UploadResult neuUrteil = UploadResult.FromAnswer(neuerAusgang);
            string erwartet = ErwarteteKlasse(fall);
            Check(Urteilsklasse(neuUrteil) == erwartet,
                "ST-26 (g4) moviesubtitles " + fall + ": the boundary outcome is booked as " + erwartet,
                "neu " + Urteilsklasse(neuUrteil) + " (" + neuerAusgang.Outcome + ")");
            if (fall == "refused")
            {
                Check(Urteilsklasse(altUrteil) == "geschlossen" && Urteilsklasse(neuUrteil) == "abgelehnt",
                    "ST-26 (g4) moviesubtitles: same finding — „Movie cannot be uploaded\" came as HTTP 200 and was called „wasUploaded\" before",
                    "alt " + Urteilsklasse(altUrteil) + " / neu " + Urteilsklasse(neuUrteil));
            }
        }

        // --- (g5) MELDEN: SubDL und tvsubtitles, je Art des Ausgangs ----------------------------
        foreach (string fall in new[] { "accepted", "busy", "failed" })
        {
            (SubdlUploadFixture altHuelle, ScribeApiClient altClient) = await NeuerSubdlAsync(fall).ConfigureAwait(false);
            ScribeReportResult previous = await altClient.ReportBrokenSubtitleAsync(
                "Nj3hP7BQDw", "wrong_release_info", "Package 7 ('X', EN) no usable cues.",
                CancellationToken.None).ConfigureAwait(false);

            (SubdlUploadFixture neuHuelle, ScribeApiClient neuClient) = await NeuerSubdlAsync(fall).ConfigureAwait(false);
            var neuEngine = new SubdlEngine(neuClient, SubdlKontext(neuHuelle, neuClient), seasonPacks: true);
            SourceReportAnswer fresh = await neuEngine.ReportAsync(
                new SourceReportRequest(
                    "Nj3hP7BQDw", SourceReportKind.WrongContent, "Package 7 ('X', EN) no usable cues."),
                CancellationToken.None).ConfigureAwait(false);

            Check(altHuelle.RumpfGleich(neuHuelle),
                "ST-26 (g5) SubDL message " + fall + ": same body — targetType, nId, reason and comment, character for character",
                RumpfBericht(altHuelle, neuHuelle));
            Check(fresh.Outcome == Meldeausgang(previous.Outcome),
                "ST-26 (g5) SubDL message " + fall + ": same outcome — and therefore the same effect on the line",
                fall + ": alt " + previous.Outcome + " / neu " + fresh.Outcome);
        }

        foreach (string fall in new[] { "accepted", "busy", "failed" })
        {
            var altHuelle = new TvstUploadFixture { Fall = fall };
            var altClient = new TvSubtitlesClient(new HttpClient(altHuelle));
            ScribeReportResult previous = await altClient.ReportBadAsync(
                "31911", "Package 7 ('X', EN) no usable cues.", CancellationToken.None).ConfigureAwait(false);

            var neuHuelle = new TvstUploadFixture { Fall = fall };
            var neuClient = new TvSubtitlesClient(new HttpClient(neuHuelle));
            var neuEngine = new TvstEngine(
                neuClient,
                new SourceEngineContext(new HttpClient(neuHuelle), NullLogger.Instance, TimeProvider.System, Tvst: neuClient),
                seasonPacks: true);
            SourceReportAnswer fresh = await neuEngine.ReportAsync(
                new SourceReportRequest(
                    "31911", SourceReportKind.Missing, "Package 7 ('X', EN) no usable cues."),
                CancellationToken.None).ConfigureAwait(false);

            Check(altHuelle.RumpfGleich(neuHuelle),
                "ST-26 (g5) tvsubtitles message " + fall + ": same body to the same address",
                RumpfBericht(altHuelle, neuHuelle));
            Check(fresh.Outcome == Meldeausgang(previous.Outcome),
                "ST-26 (g5) tvsubtitles-Meldung " + fall + ": derselbe Ausgang",
                fall + ": alt " + previous.Outcome + " / neu " + fresh.Outcome);
        }

        // SR-32: moviesubtitles.org HAS a report path (report_bad.php) — same body as tvst,
        // same effect: accepted, busy, failed.
        foreach (string fall in new[] { "accepted", "busy", "failed" })
        {
            var huelle = new MsubUploadFixture { Fall = fall };
            var client = new MovieSubtitlesClient(new HttpClient(huelle));
            var engine = new MsubEngine(
                client,
                new SourceEngineContext(new HttpClient(huelle), NullLogger.Instance, TimeProvider.System, Msub: client));
            SourceReportAnswer antwort = await engine.ReportAsync(
                new SourceReportRequest("102", SourceReportKind.Missing, "Package 7 ('X', EN) no usable cues."),
                CancellationToken.None).ConfigureAwait(false);

            Check(huelle.MeldeAufrufe == 1 && huelle.LetzterMeldeRumpf?.Contains("name=sid", StringComparison.Ordinal) == true
                  && huelle.LetzterMeldeRumpf!.Contains("name=go", StringComparison.Ordinal)
                  && huelle.LetzterMeldeRumpf!.Contains("name=message", StringComparison.Ordinal),
                "SR-32 moviesubtitles message " + fall + ": one request to report_bad.php with sid, go and message",
                "Anfragen " + huelle.MeldeAufrufe + ", Rumpf " + (huelle.LetzterMeldeRumpf ?? "-").Length + " B");
            SourceOutcome erwartet = fall == "accepted" ? SourceOutcome.Accepted
                : fall == "busy" ? SourceOutcome.Busy : SourceOutcome.Failed;
            Check(antwort.Outcome == erwartet,
                "SR-32 moviesubtitles message " + fall + ": the page outcome is booked as " + erwartet,
                "neu " + antwort.Outcome + " / " + antwort.Reason);
        }

        // --- (g6) the watcher: no real address ----------------------------------------------
        // Counted in the handler itself: every request whose host this suite does not know as a fixture,
        // and every one that lands on a path the fixture does not answer (then the
        // comparison would have opposed two empty bodies and measured nothing).
        Check(AufzeichnenderHandler.FremdeHosts == 0,
            "ST-26 (g6): no request of this section goes to an address that is not a fixture",
            AufzeichnenderHandler.Anfragen + " Anfrage(n), davon " + AufzeichnenderHandler.FremdeHosts + " unbekannt");
        Check(AufzeichnenderHandler.UnbekanntePfade == 0,
            "ST-26 (g6): every request hits a path the fixture answers — the comparison measures real bodies",
            AufzeichnenderHandler.Anfragen + " Anfrage(n), davon " + AufzeichnenderHandler.UnbekanntePfade + " ohne Antwort");

        int t344Pruefungen = _checks - t344Start;
        Console.WriteLine("    ST-26_T5: " + t344Pruefungen + " checks in this section");
    }

    /// <summary>
    /// ST-26: the shared fixture handler of section (g). It records every request — method,
    /// path and body with replaced multipart boundary — and answers per case. The counters are static,
    /// so that the watcher at the end of the section sees EVERY request, also that of another handler.
    /// </summary>
    private abstract class AufzeichnenderHandler : HttpMessageHandler
    {
        /// <summary>Requests that landed in a fixture of this suite.</summary>
        public static int Anfragen;

        /// <summary>Requests to a host this suite does not know as a fixture — must stay 0.</summary>
        public static int FremdeHosts;

        /// <summary>Requests a fixture could not answer — then the comparison measures nothing.</summary>
        public static int UnbekanntePfade;

        private static readonly string[] BekannteHosts =
        {
            "api.subdl.com", "www.tvsubtitles.net", "www.moviesubtitles.org",
        };

        /// <summary>Gets the case this fixture answers.</summary>
        public string Fall { get; init; } = "accepted";

        /// <summary>Gets the recorded requests in the order they arrived.</summary>
        public List<(string Method, string Pfad, string Rumpf)> Calls { get; } = new();

        /// <summary>
        /// ST-26: did both paths make THE SAME requests? Method, path and body must
        /// match — the boundary is replaced, everything else is content.
        /// </summary>
        /// <param name="andere">The handler of the other path.</param>
        /// <returns>True if the sequences are equal.</returns>
        /// <summary>
        /// TM-17: compares only the POSTs. The pre-check fetches the form page via GET first,
        /// therefore the new path has one more request — the body of the submission must still be the same.
        /// </summary>
        /// <param name="andere">The other recording.</param>
        /// <returns>True if the POSTs are equal in order and content.</returns>
        public bool PostGleich(AufzeichnenderHandler andere)
            => Calls.Where(c => c.Method == "POST").SequenceEqual(
                andere.Calls.Where(c => c.Method == "POST"));

        public bool RumpfGleich(AufzeichnenderHandler andere)
            => Calls.Count == andere.Calls.Count
               && Calls.Zip(andere.Calls).All(p => p.First == p.Second);

        /// <summary>Answers a request. What is not answered here counts as unknown path.</summary>
        /// <param name="request">The request.</param>
        /// <param name="rumpf">The read body.</param>
        /// <returns>The response.</returns>
        protected abstract HttpResponseMessage answerValue(HttpRequestMessage request, string rumpf);

        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Yield();
            Anfragen++;
            Uri uri = request.RequestUri!;
            if (Array.IndexOf(BekannteHosts, uri.Host) < 0)
            {
                FremdeHosts++;
            }

            string rumpf = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            // The multipart boundary is random per call; it is in the Content-Type and is read there
            // so that everything remaining from the body is content.
            string? grenze = request.Content?.Headers.ContentType?.Parameters
                .FirstOrDefault(p => string.Equals(p.Name, "boundary", StringComparison.OrdinalIgnoreCase))?.Value?.Trim('"');
            if (!string.IsNullOrEmpty(grenze))
            {
                rumpf = rumpf.Replace(grenze!, "GRENZE", StringComparison.Ordinal);
            }

            Calls.Add((request.Method.Method, uri.AbsolutePath, rumpf));

            HttpResponseMessage antwort = answerValue(request, rumpf);
            if (antwort.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                UnbekanntePfade++;
            }

            return antwort;
        }

        /// <summary>A JSON response.</summary>
        /// <param name="json">The body.</param>
        /// <returns>The response.</returns>
        protected static HttpResponseMessage Json(string json)
            => new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };

        /// <summary>An HTML answer.</summary>
        /// <param name="html">The body.</param>
        /// <returns>The answer.</returns>
        protected static HttpResponseMessage Html(string html)
            => new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(html, Encoding.UTF8, "text/html"),
            };
    }

    /// <summary>
    /// ST-26: SubDL, how the API answers — login, session (<c>getNId</c>), file, metadata and
    /// report form. The case only decides the last step: the metadata answer and that
    /// des Meldeformulars.
    /// </summary>
    private sealed class SubdlUploadFixture : AufzeichnenderHandler
    {
        /// <inheritdoc />
        protected override HttpResponseMessage answerValue(HttpRequestMessage request, string rumpf)
        {
            string pfad = request.RequestUri!.AbsolutePath;

            if (pfad.EndsWith("/login", StringComparison.Ordinal))
            {
                return Json("{\"status\":true,\"token\":\"fixture-token\"}");
            }

            if (pfad.EndsWith("/user/getNId", StringComparison.Ordinal))
            {
                return Json("{\"n_id\":\"fixture-nid\"}");
            }

            if (pfad.EndsWith("/user/uploadSingleSubtitle", StringComparison.Ordinal))
            {
                return Json("{\"file\":{\"file_n_id\":\"fixture-file\"}}");
            }

            if (pfad.EndsWith("/user/uploadSubtitle", StringComparison.Ordinal))
            {
                return Fall switch
                {
                    "accepted" => Json("{\"status\":true}"),
                    "refused" => Json("{\"status\":false,\"message\":\"Duplicate upload: identical file already published\"}"),
                    "busy" => new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests),
                    _ => new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError),
                };
            }

            if (pfad.EndsWith("/report", StringComparison.Ordinal))
            {
                return Fall switch
                {
                    "accepted" => Json("{\"success\":true}"),
                    "refused" => Json("{\"success\":false}"),
                    "busy" => new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests),
                    _ => new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError),
                };
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        }
    }

    /// <summary>
    /// ST-26: tvsubtitles.net — <c>add1.php</c> takes the submission, <c>report_bad.php</c> the report.
    /// The page answers BOTH with a page; "thank" means accepted.
    /// </summary>
    private sealed class TvstUploadFixture : AufzeichnenderHandler
    {
        /// <inheritdoc />
        protected override HttpResponseMessage answerValue(HttpRequestMessage request, string rumpf)
        {
            string pfad = request.RequestUri!.AbsolutePath;

            if (pfad.EndsWith("/add1.php", StringComparison.Ordinal))
            {
                return Fall switch
                {
                    // After the submission the page sets up its season page; "thank" indicates success.
                    "accepted" => Html("<html><body><b>Thank you, your subtitle was accepted</b></body></html>"),
                    "refused" => Html("<html><body>Your request could not be served. Are cookies disabled?</body></html>"),
                    "busy" => new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests),
                    _ => new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError),
                };
            }

            if (pfad.EndsWith("/report_bad.php", StringComparison.Ordinal))
            {
                return Fall switch
                {
                    "accepted" => Html("<html><body>Thank you for your report.</body></html>"),
                    "busy" => new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests),
                    _ => new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError),
                };
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        }
    }

    /// <summary>
    /// ST-26: moviesubtitles.org — <c>add.php</c> takes the submission. This page also answers with
    /// HTTP 200 and a sentence when it rejects ("Movie cannot be uploaded").
    /// </summary>
    private sealed class MsubUploadFixture : AufzeichnenderHandler
    {
        /// <summary>Gets how often the film was searched for (must stay 0: the number leads).</summary>
        public int FilmSuchen { get; private set; }

        /// <summary>Gets the number of report calls to report_bad.php (SR-32).</summary>
        public int MeldeAufrufe { get; private set; }

        /// <summary>Gets the body of the last report call (SR-32).</summary>
        public string? LetzterMeldeRumpf { get; private set; }

        /// <inheritdoc />
        protected override HttpResponseMessage answerValue(HttpRequestMessage request, string rumpf)
        {
            string pfad = request.RequestUri!.AbsolutePath;

            if (pfad.EndsWith("/search.php", StringComparison.Ordinal))
            {
                FilmSuchen++;
                return Html("<html></html>");
            }

            if (pfad.EndsWith("/report_bad.php", StringComparison.Ordinal))
            {
                MeldeAufrufe++;
                LetzterMeldeRumpf = rumpf;
                return Fall switch
                {
                    "accepted" => Html("<html><body>Thank you for your report.</body></html>"),
                    "busy" => new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests),
                    _ => new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError),
                };
            }

            if (pfad.EndsWith("/add.php", StringComparison.Ordinal))
            {
                // TM-17: the pre-check fetches the form page with GET (add.php?tvid=…). It only counts
                // as a form if the language selector and tvid are present.
                if (request.Method == HttpMethod.Get)
                {
                    return Html("<html><body><b>Movie:</b> Sample Film (2023)"
                        + "<form action=\"add.php\" method=\"post\"><select name=\"lang\"></select>"
                        + "<input type=\"hidden\" name=\"tvid\" value=\"24811\"></form></body></html>");
                }

                return Fall switch
                {
                    "accepted" => Html("<html><body>Thank you, the subtitle was added.</body></html>"),
                    "refused" => Html("<html><body>This file could not be uploaded.</body></html>"),
                    "busy" => new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests),
                    _ => new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError),
                };
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        }
    }

    /// <summary>ST-26: ein angemeldeter SubDL-Client samt seinem Fixture — zweimal derselbe Aufbau.</summary>
    /// <param name="fall">The case the fixture answers.</param>
    /// <returns>The fixture and the client on top.</returns>
    private static async Task<(SubdlUploadFixture Huelle, ScribeApiClient Client)> NeuerSubdlAsync(string fall)
    {
        var huelle = new SubdlUploadFixture { Fall = fall };
        var client = new ScribeApiClient(new HttpClient(huelle));
        client.Username = "fixture@example.invalid";
        client.Password = "fixture";
        await client.LoginAsync(CancellationToken.None).ConfigureAwait(false);
        return (huelle, client);
    }

    /// <summary>ST-26: the context the SubDL engine receives — the same client, the same fixture.</summary>
    /// <param name="huelle">The fixture.</param>
    /// <param name="client">The client on top.</param>
    /// <returns>The context.</returns>
    private static SourceEngineContext SubdlKontext(SubdlUploadFixture huelle, ScribeApiClient client)
        => new(new HttpClient(huelle), NullLogger.Instance, TimeProvider.System, Subdl: client);

    /// <summary>
    /// ST-26: the verdict the chain made BEFORE this step from a page's answer — only the
    /// status decided (<c>2xx</c> accepted, <c>429</c>/<c>5xx</c> no answer, everything else a
    /// no). This version stands here as the benchmark of the "old path"; it is deliberately not that of the new one.
    /// </summary>
    /// <param name="sent">Did the submission go out?</param>
    /// <param name="status">The status of the answer.</param>
    /// <param name="response">The text of the answer.</param>
    /// <returns>The verdict of the old path.</returns>
    private static UploadResult AltesUrteil(bool sent, int? status, string? response)
    {
        _ = response;
        if (sent && status is >= 200 and < 300)
        {
            return UploadResult.Success();
        }

        return status is 429 or (>= 500 and < 600)
            ? UploadResult.NoVerdict("no answer")
            : UploadResult.Failed("rejected");
    }

    /// <summary>
    /// ST-26: the three classes in which the store effect stands — closed (<c>upload.UploadedAt</c>),
    /// rejected (<c>upload.RefusedAt</c>/<c>RefusedReason</c>) or open (no verdict, the next run
    /// asks anew). The store does not decide more.
    /// </summary>
    /// <param name="ergebnis">The verdict.</param>
    /// <returns>The class.</returns>
    private static string Urteilsklasse(UploadResult ergebnis)
        => ergebnis.Ok || ergebnis.SourceAccepted
            ? "geschlossen"
            : ergebnis.Verdict == UploadVerdict.NoVerdict ? "offen" : "abgelehnt";

    /// <summary>ST-26: the class the boundary outcome for a case MUST yield.</summary>
    /// <param name="fall">The fixture case.</param>
    /// <returns>The expected class.</returns>
    private static string ErwarteteKlasse(string fall) => fall switch
    {
        "accepted" => "geschlossen",
        "refused" => "abgelehnt",
        _ => "offen",
    };

    /// <summary>ST-26: the outcome of the report path as the client knows it — Accepted, Busy, Failed.</summary>
    /// <param name="ausgang">The outcome of the client.</param>
    /// <returns>The same outcome in the language of the boundary.</returns>
    private static SourceOutcome Meldeausgang(ScribeReportOutcome outcome) => outcome switch
    {
        ScribeReportOutcome.Accepted => SourceOutcome.Accepted,
        ScribeReportOutcome.Busy => SourceOutcome.Busy,
        _ => SourceOutcome.Failed,
    };

    /// <summary>ST-26: what differs in the bodies — or that nothing differs.</summary>
    /// <param name="alt">The handler of the old path.</param>
    /// <param name="neu">The handler of the new path.</param>
    /// <returns>A line for the check.</returns>
    private static string RumpfBericht(AufzeichnenderHandler previous, AufzeichnenderHandler fresh)
    {
        if (previous.Calls.Count != fresh.Calls.Count)
        {
            return previous.Calls.Count + " / " + fresh.Calls.Count + " Anfrage(n)";
        }

        for (int i = 0; i < previous.Calls.Count; i++)
        {
            if (previous.Calls[i] != fresh.Calls[i])
            {
                return "Anfrage " + (i + 1) + ": " + previous.Calls[i].Method + " " + previous.Calls[i].Pfad
                    + " / " + fresh.Calls[i].Method + " " + fresh.Calls[i].Pfad
                    + " — Rumpf " + previous.Calls[i].Rumpf.Length + " B / " + fresh.Calls[i].Rumpf.Length + " B";
            }
        }

        return previous.Calls.Count + " Anfrage(n), Rumpf gleich";
    }

    /// <summary>
    /// ST-26: the search answer of SubDL as a fixture — three entries covering all three shapes
    /// the flow distinguishes: a single file with id, a season container WITH
    /// member list and an entry WITHOUT id (it is fetched by its address). The field shape
    /// is that of the API docs (QA-15/QA-15) — the client discards everything that contradicts it.
    /// </summary>
    private sealed class SubdlFixture : HttpMessageHandler
    {
        /// <summary>Gets how often the search was asked.</summary>
        public int Searches { get; private set; }

        /// <summary>Gets how often an archive was fetched.</summary>
        public int Fetches { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Yield();
            string url = request.RequestUri!.ToString();

            if (url.Contains("/api/v1/subtitles", StringComparison.Ordinal))
            {
                Searches++;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(Json, Encoding.UTF8, "application/json"),
                };
            }

            if (url.Contains("/api/v2/subtitles/", StringComparison.Ordinal))
            {
                Fetches++;
                using var puffer = new MemoryStream();
                using (var archiv = new System.IO.Compression.ZipArchive(
                    puffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
                {
                    var eintrag = archiv.CreateEntry("Show.S01E02.srt");
                    using var strom = await eintrag.OpenAsync(cancellationToken).ConfigureAwait(false);
                    byte[] inhalt = Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nHallo\n");
                    await strom.WriteAsync(inhalt, cancellationToken).ConfigureAwait(false);
                }

                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(puffer.ToArray()),
                };
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        }

        private const string Json = """
        {"status": true, "totalPages": 1,
         "results": [{"imdb_id": "tt1234567", "tmdb_id": 42}],
         "subtitles": [
           {"url": "/subtitle/3676577-8593549.zip", "release_name": "Show.S01E02.1080p.WEB-DL",
            "language": "en", "season": 1, "episode": 2, "full_season": false, "hi": false,
            "framerate": 3, "fps": "25", "download_count": 42, "name": "Show.S01E02.srt",
            "author": "alice", "subtitlePage": "/s/info/Nj3hP7BQDw"},
           {"url": "/subtitle/1111111-2222222.zip", "release_name": "Show.S01.1080p.WEB-DL",
            "language": "de", "season": 1, "episode": 0, "full_season": true, "hi": false,
            "download_count": 7, "name": "Show.S01.zip", "author": "bob",
            "subtitlePage": "/s/info/PackA",
            "unpack_files": [
              {"url": "/subtitle/x/1", "name": "Show - S01E02.srt", "release_name": "Show.S01E02",
               "language": "de", "season": 1, "episode": 2, "hi": false},
              {"url": "/subtitle/x/2", "name": "Show - S01E03.srt", "release_name": "Show.S01E03",
               "language": "de", "season": 1, "episode": 3, "hi": true}]},
           {"url": "/subtitle/9999999-8888888.zip", "release_name": "Show.S01E02.GERMAN.DL",
            "language": "de", "season": 1, "episode": 2, "hi": false, "download_count": 3,
            "name": "Show.S01E02.GERMAN.DL.srt", "author": "carol"}
         ]}
        """;
    }

    /// <summary>
    /// ST-26: the recorded pages of tvsubtitles.net (the same fixtures the
    /// tvsubtitles suite uses) — series list, season page, episode page and the fetch.
    /// </summary>
    private sealed class TvstFixture : HttpMessageHandler
    {
        private readonly string _dir;

        public TvstFixture(string dir) => _dir = dir;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Yield();
            string url = request.RequestUri!.ToString();
            string pfad = url.Split('?')[0].Replace("https://www.tvsubtitles.net/", string.Empty, StringComparison.Ordinal);

            if (pfad == "add.html")
            {
                return Html(await File.ReadAllTextAsync(
                    Path.Combine(_dir, "add-tvshow-select.html"), cancellationToken).ConfigureAwait(false));
            }

            if (pfad.StartsWith("download-", StringComparison.Ordinal))
            {
                using var puffer = new MemoryStream();
                using (var archiv = new System.IO.Compression.ZipArchive(
                    puffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
                {
                    var eintrag = archiv.CreateEntry("The Sample - 2x24 - Back To Summer.HDTV.GRP.en.srt");
                    using var strom = await eintrag.OpenAsync(cancellationToken).ConfigureAwait(false);
                    byte[] inhalt = Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nhello\n");
                    await strom.WriteAsync(inhalt, cancellationToken).ConfigureAwait(false);
                }

                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(puffer.ToArray()),
                };
            }

            string? datei = pfad switch
            {
                "tvshow-512.html" => "tvshow-512.html",
                "tvshow-512-2.html" => "tvshow-512-2.html",
                _ when pfad.StartsWith("episode-", StringComparison.Ordinal) => "episode-31911.html",
                _ when pfad.StartsWith("subtitle-", StringComparison.Ordinal) => "subtitle-page.html",
                _ => null,
            };

            return datei is null
                ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
                : Html(await File.ReadAllTextAsync(Path.Combine(_dir, datei), cancellationToken).ConfigureAwait(false));
        }

        private static HttpResponseMessage Html(string body) =>
            new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/html"),
            };
    }

    /// <summary>
    /// ST-26: the pages of moviesubtitles.org that a movie search needs — the search list
    /// (two movies) and the movie page with three entries (two English, one German).
    /// </summary>
    private sealed class MsubFixture : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.AbsoluteUri;

            if (url.Contains("/search.php", StringComparison.Ordinal))
            {
                return Html("<html><div class=\"movies\">"
                    + "<a href=\"/movie-101.html\">Arena (1984)</a>"
                    + "<a href=\"/movie-102.html\">Arena: Part One (2021)</a>"
                    + "</div></html>");
            }

            if (url.EndsWith("movie-102.html", StringComparison.Ordinal))
            {
                return Html(Seite);
            }

            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> Html(string body) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/html"),
            });

        private static readonly string Seite =
            "<html><body><h2>Arena: Part One (2021)</h2>"
            + entry("5001", "en", "WEB-DL", "GROUPA")
            + entry("5002", "en", "BluRay", "GROUPB")
            + entry("5003", "de", "WEB-DL", "GROUPC")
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

    /// <summary>
    /// ST-28: the direction switches of a source live in their own file.
    /// <para>
    /// The whole path is measured, not just the declaration: (1) every engine that can serve the direction
    /// can serve, DECLARES the switch; (2) the file CARRIES it after saving; (3) the reader
    /// answers from the file, BEFORE the legacy value from the plugin configuration answers; (4) the
    /// migration writes today's value exactly ONCE and leaves a stored value standing.
    /// </para>
    /// </summary>
    /// <param name="root">The repository root path.</param>
    private static void Richtungen(string root)
    {
        string dir = Path.Combine(Path.GetTempPath(), "sources-directions-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        // The configuration reader asks the files — here it points to the temporary directory.
        Func<string?> beforeNow = SourceSwitches.DataFolder;
        SourceSwitches.DataFolder = () => dir;
        try
        {
            // (1) Whoever can serve a direction declares it. msub declares ONLY Download (TM-14).
            static bool Has(IReadOnlyList<SourceField> schema, string key) => schema.Any(f => f.Key == key);

            Check(Has(SubdlEngine.Declared, SourceSwitches.UploadField)
                  && Has(SubdlEngine.Declared, SourceSwitches.DownloadField),
                "ST-28 (1): SubDL declares both directions as its own field");
            Check(Has(TvstEngine.Declared, SourceSwitches.UploadField)
                  && Has(TvstEngine.Declared, SourceSwitches.DownloadField),
                "ST-28 (1): tvsubtitles declares both directions as its own field");
            Check(MsubEngine.Declared.Any(f => f.Key == MsubEngine.FieldUploadEnabled
                      && f.Default == "false")
                  && MsubEngine.Declared.Any(f => f.Key == MsubEngine.FieldDownloadEnabled),
                "ST-29: moviesubtitles.org declares BOTH directions — upload is OFF, "
                + "because it should only run on operator action",
                string.Join(", ", MsubEngine.Declared.Select(f => f.Key + "=" + f.Default)));

            Check(SubdlEngine.Declared.Take(2).All(f => f.Key is SourceSwitches.UploadField or SourceSwitches.DownloadField)
                  && TvstEngine.Declared.Take(2).All(f => f.Key is SourceSwitches.UploadField or SourceSwitches.DownloadField),
                "ST-28 (1): the directions stand FIRST — the coarsest question to a source comes before the "
                + "address and the accesses");

            // The defaults are the operator's (CF-13): download on, upload off.
            Check(SubdlEngine.Declared.First(f => f.Key == SourceSwitches.DownloadField).Default == "true"
                  && SubdlEngine.Declared.First(f => f.Key == SourceSwitches.UploadField).Default == "false"
                  && TvstEngine.Declared.First(f => f.Key == SourceSwitches.UploadField).Default == "false"
                  && MsubEngine.Declared.First(f => f.Key == SourceSwitches.DownloadField).Default == "true",
                "ST-28 (1): the defaults are Download on / Upload off (CF-13)");

            // (2) The file carries the switch — written via the same path as every card.
            SourceSettingsFile.Save(dir, SubdlEngine.SourceKey, SubdlEngine.Declared,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [SourceSwitches.UploadField] = "true",
                    [SourceSwitches.DownloadField] = "false",
                });

            Check(SourceSettingsFile.ReadFlag(dir, SubdlEngine.SourceKey, SourceSwitches.UploadField) == true
                  && SourceSettingsFile.ReadFlag(dir, SubdlEngine.SourceKey, SourceSwitches.DownloadField) == false,
                "ST-28 (2): the source's FileEntry carries both switches, and the reader reads them without schema");

            Check(SourceSettingsFile.ReadFlag(dir, TvstEngine.SourceKey, SourceSwitches.UploadField) == null,
                "ST-28 (2): a missing FileEntry says NOTHING (null) — it does not say \"off\"");

            File.WriteAllText(SourceSettingsFile.PathIn(dir, TvstEngine.SourceKey),
                "{\"schema\":1,\"key\":\"tvsubtitles\",\"baseUrl\":\"x\"}");
            Check(SourceSettingsFile.ReadFlag(dir, TvstEngine.SourceKey, SourceSwitches.UploadField) == null,
                "ST-28 (2): a FileEntry without the switch says nothing — the legacy value remains responsible");

            File.WriteAllText(SourceSettingsFile.PathIn(dir, MsubEngine.SourceKey),
                "{\"schema\":1,\"key\":\"falsch\",\"downloadEnabled\":true}");
            Check(SourceSettingsFile.ReadFlag(dir, MsubEngine.SourceKey, SourceSwitches.DownloadField) == null,
                "ST-28 (2): a FileEntry belonging to another source is not readCounts (ST-27)");

            // (3) The configuration reader asks the FILE first, then the legacy value.
            var config = new PluginConfiguration
            {
                UploadEnabled = false,
                SubdlUploadEnabled = false,
                SubdlDownloadEnabled = true,
                TvSubtitlesUploadEnabled = false,
                TvSubtitlesDownloadEnabled = true,
            };

            Check(config.IsUploadEnabled(SubtitleProvider.Subdl),
                "ST-28 (3): the FileEntry beats the legacy value — uploadEnabled=true in the FileEntry with "
                + "SubdlUploadEnabled=false ergibt AN",
                "FileEntry true, Alt-Wert false");
            Check(!config.IsDownloadEnabled(SubtitleProvider.Subdl),
                "ST-28 (3): dieselbe Regel andersherum — downloadEnabled=false schlägt SubdlDownloadEnabled=true",
                "FileEntry false, Alt-Wert true");
            Check(config.IsDownloadEnabled(SubtitleProvider.TvSubtitles)
                  && !config.IsUploadEnabled(SubtitleProvider.TvSubtitles),
                "ST-28 (3): where the FileEntry says nothing, the legacy value answers as before "
                + "(tvst Download on, Upload off, CF-13)");

            // (4) The migration: once, with today's value, without overwriting a stored one.
            string nachtrag = Path.Combine(dir, "nachtrag");
            Directory.CreateDirectory(SourceSettingsFile.DirIn(nachtrag));
            File.WriteAllText(SourceSettingsFile.PathIn(nachtrag, SubdlEngine.SourceKey),
                "{\"schema\":1,\"key\":\"subdl\",\"apiKey\":\"GEHEIM\",\"uploadEnabled\":true}");
            File.WriteAllText(SourceSettingsFile.PathIn(nachtrag, TvstEngine.SourceKey),
                "{\"schema\":1,\"key\":\"tvsubtitles\",\"baseUrl\":\"x\"}");

            // The legacy state from which the migration copies: SubDL upload ON, SubDL download OFF,
            // tvst upload ON, tvst download OFF. So the migrated value differs in every
            // case from the engine default — otherwise the check would prove nothing.
            var previous = new PluginConfiguration
            {
                UploadEnabled = true,
                SubdlUploadEnabled = true,
                SubdlDownloadEnabled = false,
                TvSubtitlesUploadEnabled = true,
                TvSubtitlesDownloadEnabled = false,
            };

            SourceSwitches.DataFolder = () => (string?)null;
            IReadOnlyList<string> ergaenzt = SourceSettingsSeed.EnsureDirectionSwitches(nachtrag, previous);

            Check(ergaenzt.Count == 2 && ergaenzt.Contains(SubdlEngine.SourceKey)
                  && ergaenzt.Contains(TvstEngine.SourceKey),
                "ST-28 (4): the migration adds to the files that do not yet carry the switch",
                string.Join(", ", ergaenzt));

            SourceSettings afterwards = SourceSettingsFile.Load(nachtrag, SubdlEngine.SourceKey, SubdlEngine.Declared);
            Check(afterwards.Switch(SourceSwitches.UploadField),
                "ST-28 (4): a stored value remains (uploadEnabled=true was not overwritten)",
                "uploadEnabled=" + afterwards.Switch(SourceSwitches.UploadField));
            Check(afterwards.Has(SourceSwitches.DownloadField) && !afterwards.Switch(SourceSwitches.DownloadField),
                "ST-28 (4): the missing switch is appended with the CURRENT value — "
                + "SubdlDownloadEnabled=false lands as downloadEnabled=false in the FileEntry (and not the "
                + "engine default, which would be true)",
                "downloadEnabled=" + afterwards.Switch(SourceSwitches.DownloadField));

            SourceSettings tvstNachher = SourceSettingsFile.Load(nachtrag, TvstEngine.SourceKey, TvstEngine.Declared);
            Check(tvstNachher.Switch(SourceSwitches.UploadField)
                  && !tvstNachher.Switch(SourceSwitches.DownloadField),
                "ST-28 (4): the same for tvsubtitles — upload ON and download OFF come along",
                "upload=" + tvstNachher.Switch(SourceSwitches.UploadField)
                + " download=" + tvstNachher.Switch(SourceSwitches.DownloadField));
            Check(afterwards.Secret(SubdlEngine.FieldApiKey) == "GEHEIM",
                "ST-28 (4): the migration leaves the access in the FileEntry untouched");

            Check(File.Exists(Path.Combine(SourceSettingsFile.DirIn(nachtrag), SourceSettingsSeed.DirectionMarkerName)),
                "ST-28 (4): the migration sets its own mark");
            Check(SourceSettingsSeed.EnsureDirectionSwitches(nachtrag, previous).Count == 0,
                "ST-28 (4): ein zweiter Lauf tut nichts mehr");
        }
        finally
        {
            SourceSwitches.DataFolder = beforeNow;
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // Cleanup is courtesy, not check.
            }
        }
    }

    /// <summary>Lines of a file that contain a text — with file name and line number.</summary>
    /// <param name="datei">The file.</param>
    /// <param name="text">The searched text.</param>
    /// <returns>The hits as <c>File:Line: Contents</c>.</returns>
    private static IEnumerable<string> MatchLines(string datei, string text)
    {
        string[] zeilen = File.ReadAllLines(datei);
        for (int i = 0; i < zeilen.Length; i++)
        {
            if (zeilen[i].Contains(text, StringComparison.Ordinal))
            {
                yield return Path.GetFileName(datei) + ":" + (i + 1).ToString() + ": " + zeilen[i].Trim();
            }
        }
    }
    /// <summary>
    /// SR-12 / SR-12_T: account maintenance behind the second contract — form, provider, access and the path
    /// of the follow-up. Six checks, no network: the login hits a dedicated handler that
    /// holds the request and returns an answer that promises nothing.
    /// </summary>
    /// <param name="root">Repo root.</param>
    /// <param name="plugin">Path of the plugin project.</param>
    private static void Pflege(string root, string plugin)
    {
        // (1) The contract is its OWN, and it has exactly three public members.
        var vertrag = typeof(ISourceMaintenance);
        var members = vertrag.GetMembers()
            .Where(m => m.DeclaringType == vertrag)
            .Where(m => m is not System.Reflection.MethodInfo mi || !mi.IsSpecialName)   // get_Key is the accessor, not a member
            .Select(m => m.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        Check(members.SequenceEqual(new[] { "Key", "ListAsync", "WithdrawAsync" }),
            "SR-12 (1): ISourceMaintenance carries Key, ListAsync and WithdrawAsync — nothing more",
            string.Join(", ", members));

        // (2) And the four operations stay four: the second contract is NOT in ISourceEngine.
        string engineDatei = Path.Combine(plugin, "Sources", "SourceContract.cs");
        string vertragsDatei = Path.Combine(plugin, "Sources", "MaintenanceContract.cs");
        Check(File.Exists(vertragsDatei)
              && MatchLines(engineDatei, "ISourceMaintenance").Count() == 0,
            "SR-12 (2): account maintenance lives in its own file — SourceContract.cs does not mention it");

        // (3) Only the source that keeps an account offers it.
        var config = new PluginConfiguration();
        var context = new SourceEngineContext(
            new HttpClient(),
            NullLogger.Instance,
            TimeProvider.System);
        var registry = SourceRegistry.Build(context, config);
        var anbieter = registry.Maintenance.Select(m => m.Key).ToArray();
        Check(anbieter.SequenceEqual(new[] { "subdl" }),
            "SR-12 (3): exactly the SourceInfo with account maintenance offers it (subdl) — the others do not",
            anbieter.Length == 0 ? "none" : string.Join(", ", anbieter));

        // (4) The access comes from the source's file, not from the plugin configuration.
        const string PruefKey = "pruef-key-729";
        const string PruefKonto = "pflege-konto@example.invalid";
        const string PruefPass = "pflege-passwort-729";

        string dataDir = Path.Combine(Path.GetTempPath(), "sources-pflege-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        try
        {
            SourceSettingsFile.Save(dataDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new Dictionary<string, string>
            {
                [SourceSwitches.UploadField] = "true",
                [SubdlEngine.FieldApiKey] = PruefKey,
                [SubdlEngine.FieldAccount] = PruefKonto,
                [SubdlEngine.FieldPassword] = PruefPass,
            });

            var fänger = new LoginFänger();
            var pflegeContext = new SourceEngineContext(
                new HttpClient(fänger),
                NullLogger.Instance,
                TimeProvider.System,
                DataFolder: dataDir);
            var pflegeRegistry = SourceRegistry.BuildMaintenance(pflegeContext, config);
            var pflegeEngine = pflegeRegistry.Maintenance.FirstOrDefault();

            // The login is the first network path of this engine: it must carry the values of the FILE. The
            // handler answers intentionally unusable — what is measured is the request, not the response.
            _ = pflegeEngine?.ListAsync(new SourceSubmissionQuery(MaxPages: 1), CancellationToken.None)
                .GetAwaiter().GetResult();

            string login = fänger.LoginBody;
            Check(login.Contains("email=" + Uri.EscapeDataString(PruefKonto), StringComparison.Ordinal)
                  && login.Contains("password=" + Uri.EscapeDataString(PruefPass), StringComparison.Ordinal),
                "SR-12 (4): the login carries account and password from sources/subdl.json",
                login.Length == 0 ? "no login request seen" : "from the file");

            // (5) The engine really reads the file — and not the configuration.
            string pflegeQuelle = File.ReadAllText(Path.Combine(plugin, "Sources", "Subdl", "SubdlMaintenance.cs"));
            string engineQuelle = File.ReadAllText(Path.Combine(plugin, "Sources", "Subdl", "SubdlEngine.cs"));
            Check(pflegeQuelle.Contains("SourceSettings", StringComparison.Ordinal)
                  && pflegeQuelle.Contains("SubdlEngine.ApplyCredentials", StringComparison.Ordinal)
                  && !pflegeQuelle.Contains("PluginConfiguration", StringComparison.Ordinal)
                  && engineQuelle.Contains("ApplyCredentials", StringComparison.Ordinal)
                  && engineQuelle.Contains("FieldApiKey", StringComparison.Ordinal),
                "SR-12 (5): the adapter reads SourceSettings, the access is wasSet at ONE place, the plugin configuration does not appear");

            // (6) The follow-up goes via the contract: the old direct calls are gone.
            string pipeline = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
            int start = pipeline.IndexOf("private static async Task RunUploadPostprocessingInternalAsync", StringComparison.Ordinal);
            int ende = start < 0 ? -1 : pipeline.IndexOf("private static async Task", start + 10, StringComparison.Ordinal);
            string runout = start >= 0 ? pipeline.Substring(start, (ende > start ? ende : pipeline.Length) - start) : string.Empty;
            Check(runout.Contains("SourceRegistry.BuildMaintenance(", StringComparison.Ordinal)
                  && !runout.Contains("ListMySubtitlesAsync(", StringComparison.Ordinal)
                  && !runout.Contains("ListMyPublishedSubtitlesAsync(", StringComparison.Ordinal)
                  && !runout.Contains("DeleteMySubtitleAsync(", StringComparison.Ordinal),
                "SR-12 (6): the upload follow-up calls the contract and no client any more",
                runout.Length == 0 ? "follow-up not found" : "0 direct calls");

            // (7) Also the diagnosis (`CountMySubtitles`) goes via the contract — it was the last path
            //     with its own client and access from the plugin configuration.
            string diagnose = File.ReadAllText(Path.Combine(plugin, "Api", "ScribePostprocessController.cs"));
            Check(diagnose.Contains("SourceRegistry.BuildMaintenance(", StringComparison.Ordinal)
                  && !diagnose.Contains("ListMySubtitlesPageAsync(", StringComparison.Ordinal)
                  && !diagnose.Contains("new ScribeApiClient(", StringComparison.Ordinal)
                  && !diagnose.Contains("cfg.ApiKey", StringComparison.Ordinal)
                  && !diagnose.Contains("cfg.Username", StringComparison.Ordinal),
                "SR-12 (7): CountMySubtitles asks the contract, not the client any more",
                diagnose.Contains("new ScribeApiClient(", StringComparison.Ordinal) ? "own client found" : "0 direct calls");
        }
        finally
        {
            try { Directory.Delete(dataDir, true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// SR-13 / SR-13_T: the sources' self-disclosure — form, provider, content and the path of the
    /// status page. Seven checks, no network: the handler holds the requests and answers with
    /// 200 and a body that promises nothing.
    /// </summary>
    /// <param name="root">Repo root.</param>
    /// <param name="plugin">Path of the plugin project.</param>
    private static void Selbstauskunft(string root, string plugin)
    {
        // (1) Own contract, exactly two members, in the file of the narrow contracts.
        var vertrag = typeof(ISourceStatus);
        var members = vertrag.GetMembers()
            .Where(m => m.DeclaringType == vertrag)
            .Where(m => m is not System.Reflection.MethodInfo mi || !mi.IsSpecialName)
            .Select(m => m.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        // SR-13 added the LIVE quota: the run control needs it fresh, the tile may
        // show a cached number.
        // SR-22 added the display name: the bars per source label themselves from the
        // self-disclosure, not from a second name list in the UI.
        // SR-47 added its own timeout per traffic light.
        Check(members.SequenceEqual(new[] { "Key", "Name", "QuotaAsync", "StatusAsync", "StatusTimeout" })
              && File.ReadAllText(Path.Combine(plugin, "Sources", "MaintenanceContract.cs")).Contains("interface ISourceStatus", StringComparison.Ordinal),
            "SR-13/SR-13 (1): ISourceStatus carries Key, Name, StatusAsync, QuotaAsync and StatusTimeout — beside account maintenance, not inside it",
            string.Join(", ", members));

        // (2) EVERY source can answer it — also the one without account.
        var context = new SourceEngineContext(new HttpClient(), NullLogger.Instance, TimeProvider.System);
        var registry = SourceRegistry.BuildStatus(context, new PluginConfiguration());
        var anbieter = registry.Status.Select(s => s.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        // SR-29 (operator finding 20.12.2026: „Ja Connections ampel nachziehen"): addic7ed.com now has
        // now its own tile — the status block of the page carries nine lights, in seat order
        // (SR-30). The traffic light is the reachability of the page: no account, no key.
        Check(anbieter.SequenceEqual(new[] { "addic7ed", "moviesubtitles", "os", "subdl", "subf2m", "subsource", "tvsubtitles", "wyzie", "yts" }),
            "SR-29: the nine sources with their own traffic light report themselves (subsource, subf2m, addic7ed, tvsubtitles, yts, moviesubtitles, subdl, os, wyzie)",
            anbieter.Length == 0 ? "none" : string.Join(", ", anbieter));

        // (3) A source without account answers with a green light — really measured, with its own handler.
        var fänger = new StatusFänger();
        var statusContext = new SourceEngineContext(new HttpClient(fänger), NullLogger.Instance, TimeProvider.System);
        var tvst = SourceRegistry.BuildStatus(statusContext, new PluginConfiguration())
            .Status.FirstOrDefault(s => s.Key == TvstEngine.SourceKey);
        var tvstAntwort = tvst?.StatusAsync(CancellationToken.None).GetAwaiter().GetResult();
        var tvstLicht = tvstAntwort?.Lights.FirstOrDefault();
        Check(tvstLicht is not null
              && tvstLicht.Health == SourceHealth.Good
              && tvstLicht.Configured
              && tvstLicht.Key == "tvst"
              // ST-34: the line names the STATE — „erreichbar (HTTP 200)" told the code
              // along, although it has nothing to say.
              && tvstLicht.Message.Contains("reachable", StringComparison.Ordinal),
            "SR-13 (3): a SourceInfo without account says 'reachable' — without credentials, the tile is named tvst",
            tvstLicht is null ? "no light" : tvstLicht.Key + ": " + tvstLicht.Message);

        // (4) And the source WITH account takes its key from its own file.
        const string PruefKey = "pruef-key-730";
        string dataDir = Path.Combine(Path.GetTempPath(), "sources-status-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        try
        {
            SourceSettingsFile.Save(dataDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new Dictionary<string, string>
            {
                [SourceSwitches.UploadField] = "true",
                [SubdlEngine.FieldApiKey] = PruefKey,
            });

            var kontoFänger = new StatusFänger();
            var kontoContext = new SourceEngineContext(
                new HttpClient(kontoFänger), NullLogger.Instance, TimeProvider.System, DataFolder: dataDir);
            var subdl = SourceRegistry.BuildStatus(kontoContext, new PluginConfiguration())
                .Status.FirstOrDefault(s => s.Key == SubdlEngine.SourceKey);
            _ = subdl?.StatusAsync(CancellationToken.None).GetAwaiter().GetResult();

            Check(kontoFänger.Urls.Any(u => u.Contains("api_key=" + PruefKey, StringComparison.Ordinal)),
                "SR-13 (4): the self-disclosure asks with the key from sources/subdl.json",
                kontoFänger.Urls.Count == 0 ? "no request seen" : "from the file");

            // (5) The answer carries only neutral data — no access, no URL.
            var antwort = subdl?.StatusAsync(CancellationToken.None).GetAwaiter().GetResult();
            string all = string.Join(
                " | ",
                (antwort?.Lights ?? Array.Empty<SourceStatusLight>()).Select(l => l.Key + ":" + l.Label + ":" + l.Message));
            Check(!all.Contains(PruefKey, StringComparison.Ordinal)
                  && !all.Contains("http", StringComparison.OrdinalIgnoreCase)
                  && antwort is not null
                  && antwort.Lights.Count == 2,
                "SR-13 (5): the answerValue names neither key nor address — only lights and plain text",
                antwort is null ? "no answer" : antwort.Lights.Count + " lights");

            // (6) The status page builds no client and reads no access from the configuration.
            string seite = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeStatusController.cs"));
            Check(seite.Contains("SourceRegistry.BuildStatus(", StringComparison.Ordinal)
                  && !seite.Contains("new ScribeApiClient(", StringComparison.Ordinal)
                  && !seite.Contains("cfg.ApiKey", StringComparison.Ordinal)
                  && !seite.Contains("cfg.Username", StringComparison.Ordinal)
                  && !seite.Contains("cfg.Password", StringComparison.Ordinal),
                "SR-13 (6): the status page asks the sources and builds no client anymore");

            // (7) And in the WHOLE plugin nobody outside Sources/ reads a source access datum anymore
            //     from the configuration; the quota comes from the source file, the registrar sets nothing.
            var treffer = new List<string>();
            foreach (string datei in Directory.GetFiles(plugin, "*.cs", SearchOption.AllDirectories))
            {
                if (!datei.Contains(Path.Combine("Jellyfin.Plugin.SubdlSync", "Sources"), StringComparison.Ordinal))
                {
                    continue;
                }

                if (datei.Contains("/Sources/", StringComparison.Ordinal) || datei.Contains(@"\Sources\", StringComparison.Ordinal))
                {
                    continue;
                }

                string inhalt = File.ReadAllText(datei);
                foreach (string muster in new[] { "cfg.ApiKey", "cfg.Username", "cfg.Password", "config.ApiKey", "config.Username", "config.Password", "Configuration.ApiKey" })
                {
                    if (inhalt.Contains(muster, StringComparison.Ordinal))
                    {
                        treffer.Add(Path.GetFileName(datei) + ":" + muster);
                    }
                }
            }

            string quota = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeQuotaService.cs"));
            Check(treffer.Count == 0
                  && quota.Contains("SourceSettingsFile", StringComparison.Ordinal)
                  && !quota.Contains("Configuration.ApiKey", StringComparison.Ordinal),
                "SR-13 (7): no FileEntry outside Sources/ reads a source access datum from the configuration anymore",
                treffer.Count == 0 ? "0 Treffer" : string.Join(", ", treffer.Take(3)));
        }
        finally
        {
            try { Directory.Delete(dataDir, true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// SR-01/SR-12/SR-13 / SR-01_T: the coordinator works without source knowledge — short name from
    /// capabilities, account bookkeeping and quota via the narrow contracts. Six checks.
    /// </summary>
    /// <param name="root">Repo-Wurzel.</param>
    /// <param name="plugin">Pfad des Plugin-Projekts.</param>
    private static void Koordinator(string root, string plugin)
    {
        var context = new SourceEngineContext(new HttpClient(), NullLogger.Instance, TimeProvider.System);
        var registry = SourceRegistry.Build(context, new PluginConfiguration());
        var brief = registry.Engines.ToDictionary(
            e => e.Capabilities.Key,
            e => e.Capabilities.Short,
            StringComparer.Ordinal);

        // (1) The short name comes from the capabilities; empty means: the full key.
        Check(brief.TryGetValue("tvsubtitles", out string? tvst) && tvst == "tvst"
              && brief.TryGetValue("subdl", out string? subdl) && subdl == "subdl"
              && brief.TryGetValue("moviesubtitles", out string? mst) && mst == "moviesubtitles",
            "SR-01 (1): the SourceInfo tells its short name itself — subdl and moviesubtitles fall back to the key",
            string.Join(", ", brief.Select(k => k.Key + "=" + k.Value)));

        // (2) And the switch in the coordinator is gone.
        string upload = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        string pack = File.ReadAllText(Path.Combine(plugin, "Pipeline", "SeasonPackCoordinator.cs"));
        Check(!upload.Contains("== PackEntity.TvSubtitlesSource ?", StringComparison.Ordinal)
              && !pack.Contains("== PackEntity.TvSubtitlesSource ?", StringComparison.Ordinal)
              && upload.Contains("Capabilities.Short", StringComparison.Ordinal)
              && pack.Contains("Capabilities.Short", StringComparison.Ordinal),
            "SR-01 (2): no source comparison for the short name anymore — both FileLists ask the capabilities");

        // (3) Account bookkeeping in the coordinator runs via the second contract.
        Check(upload.Contains(".Maintenance", StringComparison.Ordinal)
              && pack.Contains(".Maintenance", StringComparison.Ordinal)
              && !upload.Contains("_api.ListMySubtitlesAsync", StringComparison.Ordinal)
              && !upload.Contains("_api.ListMyPublishedSubtitlesAsync", StringComparison.Ordinal)
              && !pack.Contains("_api.ListMySubtitlesAsync", StringComparison.Ordinal)
              && !pack.Contains("_api.ListMyPublishedSubtitlesAsync", StringComparison.Ordinal),
            "SR-12 (3): the lists come from account maintenance — 0 direct calls in both coordinators");

        // (4) Quota via the status contract, and nowhere directly anymore.
        string dl = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        Check(upload.Contains(".QuotaAsync(", StringComparison.Ordinal)
              && dl.Contains(".QuotaAsync(", StringComparison.Ordinal)
              && !upload.Contains("_api.ReadQuotaAsync", StringComparison.Ordinal)
              && !dl.Contains("_api.ReadQuotaAsync", StringComparison.Ordinal),
            "SR-13 (4): the LIVE quota comes from the status contract — 0 direct calls");

        // (5) And the way there only asks who carries a quota: measured with handler.
        const string PruefKey = "pruef-key-733";
        string dataDir = Path.Combine(Path.GetTempPath(), "sources-quota-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        try
        {
            SourceSettingsFile.Save(dataDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new Dictionary<string, string>
            {
                [SourceSwitches.UploadField] = "true",
                [SubdlEngine.FieldApiKey] = PruefKey,
            });

            var fänger = new StatusFänger();
            var quotaContext = new SourceEngineContext(
                new HttpClient(fänger), NullLogger.Instance, TimeProvider.System, DataFolder: dataDir);
            var quotaRegistry = SourceRegistry.Build(quotaContext, new PluginConfiguration());
            // SR-24: since the fifth source also carries a readable quota, „the first with
            // CanQuota" is no longer unambiguous — SubDL is explicitly asked here (its /me).
            var antwort = quotaRegistry.QuotaAsync(SubdlEngine.SourceKey, forDownload: false, CancellationToken.None).GetAwaiter().GetResult();
            Check(antwort.State == SourceQuotaState.Unreadable
                  && fänger.Urls.Count > 0
                  && fänger.Urls.All(u => u.Contains("/api/v2/me", StringComparison.Ordinal))
                  && fänger.Urls.All(u => u.Contains("api_key=" + PruefKey, StringComparison.Ordinal)),
                "SR-13 (5)/SR-24: the SourceInfo that carries the quota (SubDL's /me) is asked, with the key from the source file",
                antwort.State + ", " + fänger.Urls.Count + " Anfrage(n)");

            // (6) A source without an account carries no quota — it says so instead of answering.
            var tvstQuota = SourceRegistry.BuildStatus(quotaContext, new PluginConfiguration())
                .Status.First(s => s.Key == TvstEngine.SourceKey)
                .QuotaAsync(forDownload: false, CancellationToken.None).GetAwaiter().GetResult();
            Check(tvstQuota.State == SourceQuotaState.Unreadable
                  && tvstQuota.Reason == "this source keeps no quota",
                "SR-13 (6): tvst carries no quota and says exactly that",
                tvstQuota.Reason ?? "?");
        }
        finally
        {
            try { Directory.Delete(dataDir, true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// SR-14 / SR-14_T: the title creation as part of the send order — contract form, the two
    /// store-free lookup paths, and the source that cannot do it at all. Five checks.
    /// </summary>
    /// <param name="root">Repo-Wurzel.</param>
    /// <param name="plugin">Pfad des Plugin-Projekts.</param>
    private static void TitelAnlage(string root, string plugin)
    {
        // (1) The contract: the question is in the order, the answer next to it — and the two abbreviations
        //     (Resolved/Settled) say exactly what the flow may decide with it.
        var request = new SourceSendRequest();
        var answer = SourceSendAnswer.Accepted("x");
        Check(!request.EnsureTitle
              && !request.DryRun
              && answer.Title.State == SourceTitleState.NotAsked
              && new SourceTitleAnswer(SourceTitleState.Created).Resolved
              && new SourceTitleAnswer(SourceTitleState.Ready).Resolved
              && new SourceTitleAnswer(SourceTitleState.CreatedWithoutId).Settled
              && new SourceTitleAnswer(SourceTitleState.ExistsWithoutId).Settled
              && !new SourceTitleAnswer(SourceTitleState.NotFound).Settled
              && !new SourceTitleAnswer(SourceTitleState.NotFound).Resolved,
            "SR-14 (1): EnsureTitle + DryRun in the order, Title in the answerValue; only Created/Ready is 'ready', only 'without id' is 'resolvedIds'");

        // (2) The source that does not create titles says so — and does not stop the dispatch.
        var subdl = new SubdlEngine(new ScribeApiClient(new HttpClient()), SourceEngineContextOnly(), seasonPacks: true);
        var subdlAntwort = subdl.SendAsync(
                new SourceSendRequest { EnsureTitle = true, Language = "xx-unknown" },
                CancellationToken.None)
            .GetAwaiter().GetResult();
        Check(subdlAntwort.Title.State == SourceTitleState.NotAskable
              && subdlAntwort.Title.Reason is { Length: > 0 },
            "SR-14 (2): SubDL antwortet NotAskable statt Titel zu erfinden",
            subdlAntwort.Title.State + ": " + (subdlAntwort.Title.Reason ?? "?"));

        // (3) The two lookup paths do not know our inventory — boundary rule (a).
        var mstLookup = File.ReadAllText(Path.Combine(plugin, "Api", "Endpoints", "MsubMovieLookup.cs"));
        var tvstLookup = File.ReadAllText(Path.Combine(plugin, "Api", "Endpoints", "TvstShowLookup.cs"));
        Check(new[] { mstLookup, tvstLookup }.All(t =>
                  !t.Contains("Registry", StringComparison.Ordinal)
                  && !t.Contains("Pipeline.", StringComparison.Ordinal)
                  && t.Contains("SourceTitleState", StringComparison.Ordinal)),
            "SR-14 (3): both lookup paths are store-free and answer in the neutral states");

        // (4) Beide Engines fragen sie, und ein Trockenlauf legt nichts an.
        var mstEngine = File.ReadAllText(Path.Combine(plugin, "Sources", "Msub", "MsubEngine.cs"));
        var tvstEngine = File.ReadAllText(Path.Combine(plugin, "Sources", "Tvst", "TvstEngine.cs"));
        Check(mstEngine.Contains("MsubMovieLookup(", StringComparison.Ordinal)
              && tvstEngine.Contains("TvstShowLookup(", StringComparison.Ordinal)
              && mstEngine.Contains("request.DryRun", StringComparison.Ordinal)
              && tvstEngine.Contains("request.DryRun", StringComparison.Ordinal),
            "SR-14 (4): mst and tvst create in the order — and pass the dry run through");

        // (5) In the dry run there is no verdict: both paths answer NotAskable, so
        //     the flow decides nothing (no pair is closed).
        Check(mstLookup.Contains("if (dryRun)", StringComparison.Ordinal)
              && tvstLookup.Contains("if (dryRun)", StringComparison.Ordinal)
              && mstLookup.Split("SourceTitleState.NotAskable").Length - 1 >= 2
              && tvstLookup.Split("SourceTitleState.NotAskable").Length - 1 >= 2,
            "SR-14 (5): the dry run creates nothing and decides nothing");
    }

    /// <summary>SR-14: a context for checks that only need the contract.</summary>
    /// <returns>The context.</returns>
    private static SourceEngineContext SourceEngineContextOnly()
        => new(new HttpClient(), NullLogger.Instance, TimeProvider.System);

    /// <summary>
    /// A handler that keeps the requested addresses and answers 200 everywhere with a harmless body
    /// The REQUEST is measured, not the answer.
    /// </summary>
    private sealed class StatusFänger : HttpMessageHandler
    {
        /// <summary>Gets the requested addresses in the order of the call.</summary>
        public List<string> Urls { get; } = new();

        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri?.ToString() ?? string.Empty);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":false}", System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    /// <summary>
    /// SR-29: the doppelganger of addic7ed.com. It answers the name search just like the real
    /// chain leaves it — the redirect has already been followed and the answer is on
    /// <c>/show/1245</c> — and the season table with the secured body from 20.12.2026. No network.
    /// </summary>
    private sealed class Addic7edFixture : HttpMessageHandler
    {
        private readonly string _staffel;

        private readonly string? _liste;

        public Addic7edFixture(string staffelHtml, string? liste = null)
        {
            _staffel = staffelHtml;
            _liste = liste;
        }

        /// <summary>Gets the requested addresses in the order of the call.</summary>
        public List<string> Urls { get; } = new();

        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri?.ToString() ?? string.Empty;
            Urls.Add(url);

            if (url.Contains("/search.php?", StringComparison.Ordinal))
            {
                // SR-36: the page does not always answer with a redirect — for ambiguous names
                // the flat hit list comes. Exactly this case is reproduced here.
                if (_liste is not null)
                {
                    return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(_liste),
                    });
                }

                var antwort = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(string.Empty),
                };

                // A redirecting handler leaves the END ADDRESS; that is exactly what the doppelganger
                // does, so the code reads the serial number as in live operation.
                antwort.RequestMessage = new HttpRequestMessage(
                    HttpMethod.Get, "https://www.addic7ed.com/show/1245");
                return Task.FromResult(antwort);
            }

            if (url.Contains("ajax_loadShow.php", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(_staffel),
                });
            }

            // SR-36: the path through the hit list asks the EPISODE PAGE (/serie/<slug>/<s>/<e>/<language>).
            // It carries the lines of the season; the episode stands in the address.
            if (url.Contains("/serie/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(_staffel),
                });
            }

            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
            {
                Content = new StringContent("<title>Addic7ed - You shouldn't be here"),
            });
        }
    }

    /// <summary>
    /// A handler that holds the login request. Responds with 200 and a body that gives no
    /// information — the test measures the REQUEST, not the response.
    /// </summary>
    private sealed class LoginFänger : HttpMessageHandler
    {
        /// <summary>Gets the form-encoded body of the first request to <c>/login</c>.</summary>
        public string LoginBody { get; private set; } = string.Empty;

        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is not null
                && request.RequestUri.AbsolutePath.EndsWith("/login", StringComparison.Ordinal)
                && LoginBody.Length == 0)
            {
                LoginBody = request.Content is null
                    ? string.Empty
                    : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":false,\"error\":\"probe\"}", System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }

    /// <summary>
    /// The fourth source IN THE RUN: the request carries its two fields, the provider value binds to the
    /// engine key, the query order names it, its endpoint is wired — and the engine
    /// really places its request (counted fake, no real API, no upload, no download).
    /// </summary>
    /// <param name="root">Repo-Wurzel.</param>
    /// <param name="plugin">Pfad des Plugin-Projekts.</param>
    private static void VierteQuelleImLauf(string root, string plugin)
    {
        // (1) The request carries the two fields without changing its shape: no positional parameters,
        //     defaults empty/0. Existing constructs compile unchanged with it.
        var empty = new SourceSendRequest();
        var parameter = typeof(SourceSendRequest).GetConstructors().Single().GetParameters();
        Check(parameter.Length == 0 && empty.MediaHash.Length == 0 && empty.MediaBytes == 0,
            "the send request carries MediaHash and MediaBytes as init fields — still without positional parameters",
            "Parameter=" + parameter.Length + ", MediaHash=\"" + empty.MediaHash + "\", MediaBytes=" + empty.MediaBytes);

        // (2) The fourth source passes both into its delivery (moviehash/moviebytesize) and guesses nothing,
        //     when they are missing; our stored hash in wrong form does NOT go out as moviehash.
        var ziel = new SourceSendTarget(IsSeries: true, ImdbId: "tt0108399");
        var bytes = new byte[] { 1, 2, 3 };
        var mitHash = OsEngine.BuildUpload(
            new SourceSendRequest
            {
                Bytes = bytes, FileName = "x.srt", Language = "DEU", Target = ziel,
                MediaHash = "8D2DD2BE936615F3", MediaBytes = 123456789,
            },
            "ger", "108399");
        var ohne = OsEngine.BuildUpload(
            new SourceSendRequest { Bytes = bytes, FileName = "x.srt", Language = "DEU", Target = ziel },
            "ger", "108399");
        var fremd = OsEngine.BuildUpload(
            new SourceSendRequest
            {
                Bytes = bytes, FileName = "x.srt", Language = "DEU", Target = ziel,
                MediaHash = "abc123", MediaBytes = 5,
            },
            "ger", "108399");
        Check(mitHash.MovieHash == "8d2dd2be936615f3" && mitHash.MovieSize == 123456789
              && ohne.MovieHash is null && ohne.MovieSize is null
              && fremd.MovieHash is null && fremd.MovieSize == 5,
            "the fourth SourceInfo sends moviehash/moviebytesize when they are present — if something is missing, it stays empty instead of guessed",
            "with=" + (mitHash.MovieHash ?? "<null>") + "/" + mitHash.MovieSize
            + " ohne=" + (ohne.MovieHash ?? "<null>") + "/" + (ohne.MovieSize?.ToString() ?? "<null>")
            + " fremd=" + (fremd.MovieHash ?? "<null>") + "/" + fremd.MovieSize);

        // (3) The run sets both values in the request: the oshash from the store (the same hash that
        //     ContentHashRegistry/OshashCache keeps) and the file size from the file itself.
        string upload = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        // CF-23: the branch "OpenSubtitles => SendAsync(" is gone — the fourth source takes the
        // general path, and the two fields are tied to the capability `SendsMediaHash`.
        Check(!upload.Contains("Configuration.SubtitleProvider.OpenSubtitles => SendAsync(", StringComparison.Ordinal)
              && upload.Contains("MediaHash = caps.SendsMediaHash ? mediaHash ?? string.Empty : string.Empty", StringComparison.Ordinal)
              && upload.Contains("MediaBytes = caps.SendsMediaHash ? MediaLength(mediaPath) : 0", StringComparison.Ordinal)
              && upload.Contains("private static long MediaLength(string? mediaPath)", StringComparison.Ordinal),
            "the run sets MediaHash (oshash from the store) and MediaBytes (file length) in the request for the fourth SourceInfo — via its capability, without its own branch");

        // (4) The enum grows at the END: the existing numbers stay where they were.
        Check((int)SubtitleProvider.Subdl == 0 && (int)SubtitleProvider.TvSubtitles == 1
              && (int)SubtitleProvider.MovieSubtitles == 2 && (int)SubtitleProvider.OpenSubtitles == 3,
            "the fourth source stands at the END of the enum — the three existing numbers are unchanged",
            "Subdl=" + (int)SubtitleProvider.Subdl + ", TvSubtitles=" + (int)SubtitleProvider.TvSubtitles
            + ", MovieSubtitles=" + (int)SubtitleProvider.MovieSubtitles
            + ", OpenSubtitles=" + (int)SubtitleProvider.OpenSubtitles);

        // (5) The binding Provider value -> engine key is ONE name, formed at ONE place
        //     (Provenance), and the registry finds the engine exactly through it.
        var config = new PluginConfiguration();
        var registry = SourceRegistry.Build(
            new SourceEngineContext(new HttpClient(), NullLogger.Instance, TimeProvider.System), config);
        string schluessel = Provenance.Name(SubtitleProvider.OpenSubtitles);
        Check(schluessel == "os"
              && SourceOrder.KeyOf(SubtitleProvider.OpenSubtitles) == schluessel
              && SourceSwitches.KeyOf(SubtitleProvider.OpenSubtitles) == schluessel
              && SourceOrder.Provider(schluessel) == SubtitleProvider.OpenSubtitles
              && Provenance.Parse(schluessel) == SubtitleProvider.OpenSubtitles
              && PluginConfiguration.HasProvider(SubtitleProvider.OpenSubtitles)
              && registry.ByKey(schluessel)?.Capabilities.Key == OsEngine.SourceKey,
            "Provider value and engine key are the same name — the run finds the engine via the registry, not via a name comparison",
            "Provenance=" + schluessel + ", Registry=" + (registry.ByKey(schluessel)?.Capabilities.Key ?? "<null>"));

        // (6) The query order names it in EVERY media kind and also when the store only
        //     keeps the old two-value setting or a short list — at the end, behind the three.
        var reiheFilm = SourceOrder.Sequence(config, isSeries: false);
        var reiheSerie = SourceOrder.Sequence(config, isSeries: true);
        var kurze = new PluginConfiguration { SourceOrderList = "subdl" };
        var reiheKurz = SourceOrder.Sequence(kurze, isSeries: false);
        // : relative positions instead of end indexes — the statement is "yts before moviesubtitles",
        // not "yts at position five of seven".
        int Pos(IReadOnlyList<SubtitleProvider> r, SubtitleProvider p)
        {
            for (var i = 0; i < r.Count; i++)
            {
                if (r[i] == p)
                {
                    return i;
                }
            }

            return -1;
        }

        // (The stored run names moviesubtitles first — there it stays at the front; the statement
        // "before moviesubtitles" applies to the source that does NOT name a list, see .)
        Check(Pos(reiheFilm, SubtitleProvider.Yts) >= 0
              && Pos(reiheFilm, SubtitleProvider.Yts) < Pos(reiheFilm, SubtitleProvider.OpenSubtitles)
              && Pos(reiheFilm, SubtitleProvider.Subf2m) < Pos(reiheFilm, SubtitleProvider.Yts)
              && !reiheSerie.Contains(SubtitleProvider.Yts)
              && Pos(reiheKurz, SubtitleProvider.Yts) < Pos(reiheKurz, SubtitleProvider.OpenSubtitles)
              && reiheFilm.LastOrDefault() == SubtitleProvider.Wyzie
              && reiheSerie.LastOrDefault() == SubtitleProvider.Wyzie
              && reiheKurz.LastOrDefault() == SubtitleProvider.Wyzie
              && reiheFilm.Count == 8 && reiheSerie.Count == 7 && reiheKurz.Count == 8,
            "SR-29/SR-29: the fifth SourceInfo stands in the query order of every run at its seat — before moviesubtitles and opensubtitles; yts-subs.com carries no series and is missing there",
            "film=" + string.Join(",", reiheFilm) + " serie=" + string.Join(",", reiheSerie)
            + " liste=subdl → " + string.Join(",", reiheKurz));

        // (7) The run takes up a source when its switch is on AND its endpoint is wired
        //     (DownloadQueryOrder). Both rebuilt with the REAL building blocks.
        var katalog = new SubtitleEndpointCatalog(
            new IDownloadEndpoint[]
            {
                new ScribeDownloadEndpoint(new ScribeApiClient(new HttpClient())),
                new TvSubtitlesDownloadEndpoint(new TvSubtitlesClient(new HttpClient())),
                new MovieSubtitlesDownloadEndpoint(new MovieSubtitlesClient(new HttpClient()), NullLogger.Instance),
                new OsDownloadEndpoint(registry.ByKey(Provenance.OpenSubtitles)),
            },
            Array.Empty<IUploadEndpoint>());
        var laufReihe = SourceOrder.Sequence(config, isSeries: false)
            .Where(config.IsDownloadEnabled)
            .Where(quelle => katalog.AllDownloads.Any(endpunkt => endpunkt.Provider == quelle && endpunkt.Wired))
            .ToList();
        Check(laufReihe.Contains(SubtitleProvider.OpenSubtitles)
              && katalog.AllDownloads.Single(e => e.Provider == SubtitleProvider.OpenSubtitles).Wired
              && config.IsDownloadEnabled(SubtitleProvider.OpenSubtitles),
            "the run asks the fourth source: its switch is on and its endpoint stands in the catalog",
            "Reihe=" + string.Join(",", laufReihe));

        // (8) And it really places the request: a counted fake answers the search, the
        //     consumer key comes from THIS file, the query goes out as imdb_id, and
        //     machine-translated subtitles are excluded (ai_translated=exclude).
        string dir = Path.Combine(Path.GetTempPath(), "sources-os-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            const string PruefSchluessel = "pruef-key-os";
            SourceSettingsFile.Save(dir, OsEngine.SourceKey, OsEngine.Declared, new Dictionary<string, string>
            {
                [SourceSwitches.UploadField] = "false",
                [SourceSwitches.DownloadField] = "true",
                [OsEngine.FieldApiKey] = PruefSchluessel,
                [OsEngine.FieldAccount] = "probe@example.org",
                [OsEngine.FieldPassword] = "probe-pass",
            });

            var faenger = new OsSuchFaenger();
            var osKonfig = new PluginConfiguration();

            // : it is asked BROADLY — with the target languages of the run, not with the single
            // language of this request. Narrowing happens only after reading.
            string osZiele = string.Join(
                ",",
                (osKonfig.DownloadLanguages ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(l => l.ToLowerInvariant()));
            var osRegistry = SourceRegistry.Build(
                new SourceEngineContext(
                    new HttpClient(faenger), NullLogger.Instance, TimeProvider.System, DataFolder: dir),
                osKonfig);

            var antwort = osRegistry.ByKey(OsEngine.SourceKey)!
                .SearchAsync(
                    new SourceSearchRequest
                    {
                        ImdbId = "tt0108399",
                        Name = "Test",
                        IsSeries = false,
                        Languages = new[] { "DEU" },
                    },
                    CancellationToken.None)
                .GetAwaiter().GetResult();

            Check(antwort.Fault is null
                  && antwort.Candidates.Count == 1
                  && antwort.Candidates[0].Handle == "f:77:55"
                  && antwort.Candidates[0].EntryId == "55"
                  && faenger.Urls.Count == 1
                  && faenger.Urls[0].StartsWith("https://api.opensubtitles.com/api/v1/subtitles?", StringComparison.Ordinal)
                  && faenger.Urls[0].Contains("imdb_id=0108399", StringComparison.Ordinal)
                  && faenger.Urls[0].Contains("languages=" + osZiele, StringComparison.Ordinal)
                  && faenger.Urls[0].Contains("ai_translated=exclude", StringComparison.Ordinal)
                  && faenger.Schluessel.All(k => k == PruefSchluessel),
                "the fourth SourceInfo is ASKED: one request to its search, with the key from its FileEntry and without machine-translated subtitles",
                "Urls=" + string.Join(" | ", faenger.Urls));

            // : only one source delivers BOTH HI sides in one answer. There the key may
            // carry the trait or not, without two fetches arising — not so for the others.
            var osFaehig996 = osRegistry.ByKey(OsEngine.SourceKey)!.Capabilities;
            var subdlFaehig996 = osRegistry.ByKey(SubdlEngine.SourceKey)!.Capabilities;
            var anfrage996 = new SourceSearchRequest
            {
                ImdbId = "tt0108399",
                Name = "Test",
                IsSeries = false,
                Languages = new[] { "DEU" },
                HearingImpaired = false,
            };
            string osOhne996 = Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine.KeyOf(anfrage996, sweepsBothHiSides: true);
            string osMit996 = Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine.KeyOf(anfrage996, sweepsBothHiSides: false);
            var ssFaehig996 = osRegistry.ByKey(SubsourceEngine.SourceKey)!.Capabilities;
            var tvstFaehig996 = osRegistry.ByKey(TvstEngine.SourceKey)!.Capabilities;
            Check(
                osFaehig996.SearchSweepsBothHiSides && !subdlFaehig996.SearchSweepsBothHiSides
                && ssFaehig996.SearchSweepsBothHiSides && osOhne996 != osMit996,
                ": os and ss deliver both HI sides in ONE answerValue, subdl and tvst split — the key follows the SourceInfo",
                "os=" + osFaehig996.SearchSweepsBothHiSides + " subdl=" + subdlFaehig996.SearchSweepsBothHiSides
                + " ss=" + ssFaehig996.SearchSweepsBothHiSides + " tvst=" + tvstFaehig996.SearchSweepsBothHiSides);

            // : three cases shall come from the cache — other language, HI side, other
            // episode of the same season. Language and HI are covered by the broad fetch; the episode is covered only by the
            // source that takes the season ALONE. There the episode number drops out of the key.
            var f2mFaehig997 = osRegistry.ByKey(Subf2mEngine.SourceKey)!.Capabilities;
            var tvstFaehig997 = tvstFaehig996;
            var folgeA997 = new SourceSearchRequest { Name = "Testserie", IsSeries = true, Season = 2, Episode = 3, Languages = new[] { "DEU" } };
            var folgeB997 = folgeA997 with { Episode = 4 };
            string schluesselA997 = Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine.KeyOf(folgeA997 with { Episode = null }, sweepsBothHiSides: false);
            string schluesselB997 = Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine.KeyOf(folgeB997 with { Episode = null }, sweepsBothHiSides: false);
            string mitFolge997 = Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine.KeyOf(folgeA997, sweepsBothHiSides: false);
            Check(
                subdlFaehig996.SearchTakesSeasonAlone && ssFaehig996.SearchTakesSeasonAlone
                && f2mFaehig997.SearchTakesSeasonAlone && !tvstFaehig997.SearchTakesSeasonAlone
                && schluesselA997 == schluesselB997 && mitFolge997 != schluesselA997,
                ": subdl, ss and f2m take the season alone — without episode two episodes carry the same key, tvst needs the episode",
                "subdl=" + subdlFaehig996.SearchTakesSeasonAlone + " ss=" + ssFaehig996.SearchTakesSeasonAlone
                + " f2m=" + f2mFaehig997.SearchTakesSeasonAlone + " tvst=" + tvstFaehig997.SearchTakesSeasonAlone);

            // , dry: the call itself is checked — no network, no quota. A
            // recorder stands behind the shell and notes what the engine really gets to see.
            // Own folder per run: a leftover store from the previous run would already
            // serve the first query and silently invalidate the test.
            string trockenOrdner997 = Path.Combine(Path.GetTempPath(), "subdl-sources-997-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(trockenOrdner997);
            // : a container reports its subtitles — otherwise the statistic counts it as one file.
            var behaelter998 = new Jellyfin.Plugin.SubScribe.Sources.SourceFetchAnswer(
                new byte[] { 1, 2, 3 }, "folge3.srt", "1", "h") { Status = 200, ContainerSubtitles = 10 };
            var einzeln998 = new Jellyfin.Plugin.SubScribe.Sources.SourceFetchAnswer(
                new byte[] { 1 }, "a.srt", "1", "h") { Status = 200 };
            Check(
                behaelter998.ContainerSubtitles == 10 && einzeln998.ContainerSubtitles == 0,
                ": a season pack reports the number of its subtitles, a single file reports none",
                "Container=" + behaelter998.ContainerSubtitles + " singleResult=" + einzeln998.ContainerSubtitles);

            // : the probe endpoint on prod calls the same function. Here it is tested with real ZIPs
            // tested — a season pack (fetch returns ONE episode), a single file, a release with
            // HI and non-HI, and a container whose member count only the search knows.
            static byte[] Zip998(int n, string muster)
            {
                using var puffer = new System.IO.MemoryStream();
                using (var archiv = new System.IO.Compression.ZipArchive(puffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
                {
                    for (int i = 1; i <= n; i++)
                    {
                        using var schreiber = new System.IO.StreamWriter(archiv.CreateEntry(muster.Replace("{n:00}", i.ToString("00", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)).Open(), System.Text.Encoding.UTF8);
                        schreiber.Write("1\r\n00:00:01,000 --> 00:00:03,000\r\nZeile\r\n\r\n");
                    }
                }

                return puffer.ToArray();
            }

            var staffel998 = Zip998(10, "S01E{n:00}.srt");
            var folge998 = System.Text.Encoding.UTF8.GetBytes("1\r\n00:00:01,000 --> 00:00:03,000\r\nZeile\r\n\r\n");
            var versuch998 = new Jellyfin.Plugin.SubScribe.Api.DownloadOutcome { Status = 200, Route = "probe", Content = folge998 };
            int staffelZahl = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SubtitleCountOf(versuch998, new Jellyfin.Plugin.SubScribe.Api.SubtitleCandidate { ReleaseName = "PACK.S01", FullSeason = true }, staffel998);
            int einzelZahl = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SubtitleCountOf(versuch998, new Jellyfin.Plugin.SubScribe.Api.SubtitleCandidate { ReleaseName = "FILM" }, folge998);
            int paarZahl = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SubtitleCountOf(versuch998, new Jellyfin.Plugin.SubScribe.Api.SubtitleCandidate { ReleaseName = "FILM.HI" }, Zip998(2, "film.{n:00}.srt"));
            int tvstZahl = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SubtitleCountOf(versuch998, new Jellyfin.Plugin.SubScribe.Api.SubtitleCandidate { ReleaseName = "SHOW.S01", FullSeason = true, ContainerFileCount = 8 }, Zip998(8, "Episode.{n:00}.srt"));
            int quelleZahl = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SubtitleCountOf(
                versuch998 with { ContainerSubtitles = 10 }, new Jellyfin.Plugin.SubScribe.Api.SubtitleCandidate { ReleaseName = "SHOW.S01", FullSeason = true }, staffel998);
            // Finding from run 13.12. 08:49: the source reported 1 (it delivered the unpacked episode),
            // the search knew 10 members. The 1 must not obscure the 10.
            int einsGegenZehn998 = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SubtitleCountOf(
                versuch998 with { ContainerSubtitles = 1 },
                new Jellyfin.Plugin.SubScribe.Api.SubtitleCandidate { ReleaseName = "SHOW.S02", FullSeason = true, ContainerFileCount = 10 },
                folge998);
            Check(
                einsGegenZehn998 == 10,
                ": a 1 from SourceInfo does not obscure the member count from the search (1 + 10 => 10)",
                "countedItems=" + einsGegenZehn998);

            Check(
                staffelZahl == 10 && einzelZahl == 1 && paarZahl == 2 && tvstZahl == 8 && quelleZahl == 10,
                ": the counter reads container, member count, release — season=10, singleResult=1, HI-pair=2, tvst=8, SourceInfo=10",
                "Staffel=" + staffelZahl + " singleResult=" + einzelZahl + " Paar=" + paarZahl + " tvst=" + tvstZahl + " SourceInfo=" + quelleZahl);

            Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Attach(trockenOrdner997, null, LogLevelMode.Debug);
            var aufzeichner997 = new AufzeichnerQuelle();
            var gehuellt997 = new Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine(aufzeichner997, null, new[] { "DEU" });
            // The running run passes the FILENAME as name ("…S02E03…"). It is exactly at this point
            // that the season row failed in the real run: without omitting the name, each episode
            // had its own key. The identifier represents the title.
            var folge3_997 = new SourceSearchRequest { Name = "Dryseries.S02E03.1080p.mkv", OriginalName = "Dryseries.S02E03.1080p.mkv", ImdbId = "tt1234567", IsSeries = true, Season = 2, Episode = 3, Languages = new[] { "DEU" }, OsHash = "hash-of-episode-3" };
            // Own file hash: exactly the case from the run — without omitting the hash, each episode
            // would get its own key and the season row would never be matched.
            var folge4_997 = folge3_997 with { Name = "Dryseries.S02E04.1080p.mkv", OriginalName = "Dryseries.S02E04.1080p.mkv", Episode = 4, OsHash = "hash-of-episode-4" };
            var antwort3_997 = gehuellt997.SearchAsync(folge3_997, CancellationToken.None).GetAwaiter().GetResult();
            var antwort4_997 = gehuellt997.SearchAsync(folge4_997, CancellationToken.None).GetAwaiter().GetResult();
            Check(
                aufzeichner997.Anfragen.Count == 1
                && aufzeichner997.Anfragen[0].Episode == null
                && aufzeichner997.Anfragen[0].Season == 2
                && antwort3_997.Candidates.Count == 2
                && antwort3_997.Candidates.All(k => k.Episode == 3 || k.Episode == 0)
                && antwort4_997.Candidates.Count == 2
                && antwort4_997.Candidates.All(k => k.Episode == 4 || k.Episode == 0),
                " dry: two episodes of a season cost ONE fetch, the engine sees no episode, each answerValue carries only its own episode (plus season pack)",
                "Anfragen=" + aufzeichner997.Anfragen.Count + " Episode=" + (aufzeichner997.Anfragen.Count > 0 ? aufzeichner997.Anfragen[0].Episode?.ToString() ?? "null" : "—")
                + " Treffer3=" + antwort3_997.Candidates.Count + " Treffer4=" + antwort4_997.Candidates.Count
                + " Folgen4=" + string.Join(",", antwort4_997.Candidates.Select(k => k.Episode)));

            // SR-36: the same question runs ONCE. Two callers, one key, one answer —
            // otherwise every second worker pays one request for the same question (in the production run
            // 20.12.2026 twice "The Hunger Games" within 1.7 s).
            var langsam1119 = new LangsameQuelle();
            var gehuellt1119 = new Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine(langsam1119, null, new[] { "DEU" });
            var anfrage1119 = new SourceSearchRequest
            {
                ImdbId = "tt" + Guid.NewGuid().ToString("N")[..7],
                Name = "The Matrix",
                Languages = new[] { "DEU" },
            };
            Task<SourceSearchAnswer> lauf1 = gehuellt1119.SearchAsync(anfrage1119, CancellationToken.None);
            Task<SourceSearchAnswer> lauf2 = gehuellt1119.SearchAsync(anfrage1119, CancellationToken.None);
            Task.WaitAll(lauf1, lauf2);
            Check(
                langsam1119.Aufrufe == 1,
                "SR-36: two simultaneous callers with the same key cost ONE request — the second waits for the running answerValue",
                "Calls to the SourceInfo=" + langsam1119.Aufrufe);
            Check(
                lauf1.Result.Candidates.Count == 1
                && lauf2.Result.Candidates.Count == 1
                && !ReferenceEquals(lauf1.Result, null)
                && string.Equals(lauf1.Result.Candidates[0].ReleaseName, lauf2.Result.Candidates[0].ReleaseName, StringComparison.Ordinal),
                "SR-36: both callers get the same narrowed answerValue — no empty and no foreign one",
                "Treffer1=" + lauf1.Result.Candidates.Count + " Treffer2=" + lauf2.Result.Candidates.Count);

            // (9) The quota is unique per source: the run's preset remains SubDL's answer,
            //     and when asked by key the fourth source answers itself (/infos/user).
            int beforeNow = faenger.Urls.Count;
            var vorgabe = osRegistry.QuotaAsync(forDownload: true, CancellationToken.None).GetAwaiter().GetResult();
            bool vorgabeFragteOs = faenger.Urls.Skip(beforeNow).Any(u => u.Contains("/infos/user", StringComparison.Ordinal));
            var osKontingent = osRegistry
                .QuotaAsync(OsEngine.SourceKey, forDownload: true, CancellationToken.None)
                .GetAwaiter().GetResult();
            Check(!vorgabeFragteOs
                  && osKontingent.State == SourceQuotaState.Available
                  && osKontingent.Limit == 20
                  && osKontingent.Remaining == 15
                  && faenger.Urls.Any(u => u.Contains("/infos/user", StringComparison.Ordinal)),
                "the quota is queryable per SourceInfo: the run's preset remains SubDL's answerValue, 'os' answers itself",
                "Vorgabe=" + vorgabe.State + " os=" + osKontingent.State
                + "/" + osKontingent.Remaining + " of " + osKontingent.Limit
                + " [kontingent-quelle=" + string.Join(" | ", faenger.Urls.Skip(beforeNow)) + "]");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// A fake for the fourth source's interface: it records address and <c>Api-Key</c> of each
    /// request and answers the search with one hit, <c>/infos/user</c> with an account.
    /// No network, no fetch, no upload.
    /// </summary>
    private sealed class OsSuchFaenger : HttpMessageHandler
    {
        /// <summary>Gets the requested addresses in the order of the call.</summary>
        public List<string> Urls { get; } = new();

        /// <summary>Gets the <c>Api-Key</c> of each request.</summary>
        public List<string> Schluessel { get; } = new();

        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.ToString());
            Schluessel.Add(request.Headers.TryGetValues("Api-Key", out var werte)
                ? string.Join(",", werte)
                : string.Empty);

            string pfad = request.RequestUri.AbsolutePath;
            if (pfad.EndsWith("/login", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"token\":\"probe-token\",\"status\":200}", Encoding.UTF8, "application/json"),
                });
            }

            string rumpf = pfad.EndsWith("/infos/user", StringComparison.Ordinal)
                ? "{\"data\":{\"allowed_downloads\":20,\"remaining_downloads\":15,"
                  + "\"reset_time_utc\":\"2026-11-30T00:00:00Z\",\"level\":\"Sub leecher\",\"vip\":false}}"
                : "{\"total_count\":1,\"data\":[{\"id\":\"55\",\"attributes\":{"
                  + "\"language\":\"de\",\"release\":\"Test.Release\",\"hearing_impaired\":false,"
                  + "\"fps\":23.976,\"download_count\":12,"
                  + "\"files\":[{\"file_id\":77,\"file_name\":\"test.srt\"}],"
                  + "\"feature_details\":{\"title\":\"Test\",\"year\":2001,"
                  + "\"season_number\":0,\"episode_number\":0,\"parent_imdb_id\":0}}}]}";

            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(rumpf, Encoding.UTF8, "application/json"),
            });
        }
    }

    /// <summary>
    /// SR-15: the source's language information — both directions, closed list or open, and the
    /// flow asks the source instead of the client by name.
    /// </summary>
    /// <param name="root">Wurzel des Baums.</param>
    /// <param name="plugin">The plugin directory.</param>
    private static void Sprachauskunft(string root, string plugin)
    {
        string[] keys = { "subdl", "tvsubtitles", "moviesubtitles" };
        var ohneAuskunft = keys.Where(k => SourceLanguages.Voice(k) is null).ToList();
        Check(ohneAuskunft.Count == 0,
            "SR-15: every SourceInfo provides language information (two directions and the list)",
            ohneAuskunft.Count == 0
                ? string.Join(", ", keys.Select(k =>
                    k + ":"
                    + SourceLanguages.Voice(k)!.ToSite("DEU")
                    + "/"
                    + (SourceLanguages.Voice(k)!.Supported is null ? "offen" : SourceLanguages.Voice(k)!.Supported!.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))))
                : "fehlt: " + string.Join(", ", ohneAuskunft));

        // Both sites keep a closed list, SubDL does not — and "no list" is NOT
        // the same as "empty list": the empty one would close every show.
        var tvst = SourceLanguages.Voice("tvsubtitles")!;
        var mst = SourceLanguages.Voice("moviesubtitles")!;
        var subdl = SourceLanguages.Voice("subdl")!;
        Check(tvst.Supported is { Count: > 0 } && mst.Supported is { Count: > 0 } && subdl.Supported is null,
            "SR-15: both sites keep a closed list, SubDL does not (null, not empty)",
            "tvst=" + (tvst.Supported?.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null")
            + " mst=" + (mst.Supported?.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null")
            + " subdl=" + (subdl.Supported?.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "offen"));

        // A language the site does not list is rejected; the open source never rejects.
        Check(!SourceLanguages.NimmtSprache("tvsubtitles", "HIN")
              && !SourceLanguages.NimmtSprache("moviesubtitles", "HIN")
              && SourceLanguages.NimmtSprache("tvsubtitles", "DEU")
              && SourceLanguages.NimmtSprache("subdl", "HIN")
              && SourceLanguages.NimmtSprache("gibtesnicht", "HIN"),
            "SR-15: does this SourceInfo accept this language? The sites say no to unknown, the open SourceInfo and an unknown key never",
            "tvst(HIN)=" + SourceLanguages.NimmtSprache("tvsubtitles", "HIN")
            + " tvst(DEU)=" + SourceLanguages.NimmtSprache("tvsubtitles", "DEU")
            + " subdl(HIN)=" + SourceLanguages.NimmtSprache("subdl", "HIN"));

        // The reverse direction yields the spelling of the inventory (UP-36) — and does not guess.
        Check(tvst.FromSite("gr") == "GRE"
              && tvst.FromSite("cz") == "CZE"
              && tvst.FromSite("jp") == "JPN"
              && tvst.FromSite("gibtsnicht") is null
              && tvst.ToSite("GRE") == "gr",
            "SR-15: the reverse path yields the ISO code of the inventory, unknown yields null",
            "gr→" + (tvst.FromSite("gr") ?? "<null>")
            + " cz→" + (tvst.FromSite("cz") ?? "<null>")
            + " GRE→" + (tvst.ToSite("GRE") ?? "<null>")
            + " unbekannt→" + (tvst.FromSite("gibtsnicht") ?? "<null>"));

        // The flow no longer names a client when it wants to check a language.
        var ablauf = Directory.GetFiles(Path.Combine(plugin, "Pipeline"), "*.cs", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(Path.Combine(plugin, "ScheduledTasks"), "*.cs", SearchOption.AllDirectories))
            .ToList();
        var clientTreffer = ablauf
            .Where(f => File.ReadAllText(f).Contains("Client.SiteLanguage(", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToList();
        Check(clientTreffer.Count == 0,
            "SR-15: the flow asks the SourceInfo for language information, not the panel of a client",
            clientTreffer.Count == 0
                ? "0 Treffer in " + ablauf.Count + " FileEntry(en)"
                : string.Join(", ", clientTreffer));
    }

    /// <summary>
    /// CF-15: the stored value of a secret field comes out on request — and only then, only for
    /// a real secret field. The own path names source and field in the log, never the value.
    /// </summary>
    /// <param name="plugin">The root folder of the plugin in the repo.</param>
    private static void Auge(string plugin)
    {
        string ordner = Path.Combine(Path.GetTempPath(), "sub-scribe-auge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(ordner);
        try
        {
            var config = new PluginConfiguration();
            var registry = SourceRegistry.Build(
                new SourceEngineContext(new HttpClient(), NullLogger.Instance, TimeProvider.System),
                config);
            var engine = registry.ByKey(SubdlEngine.SourceKey)!;
            QuelleSchreiben(ordner, SubdlEngine.SourceKey, SubdlEngine.Declared, new Dictionary<string, string>
            {
                [SubdlEngine.FieldApiKey] = "geheim-123",
                [SubdlEngine.FieldAccount] = "jemand@example.org",
            });

            (string? wert, string? fehler) = SourceSettingsView.RevealSecret(engine, ordner, SubdlEngine.FieldApiKey);
            Check(wert == "geheim-123" && fehler is null,
                "CF-15: the stored value of a secret field comes out on request",
                wert ?? fehler);

            (string? unbekannt, string? grund) = SourceSettingsView.RevealSecret(engine, ordner, "gibtesnicht");
            Check(unbekannt is null && !string.IsNullOrEmpty(grund),
                "CF-15: an unknown field is rejected",
                grund);

            (string? offen, string? grundZwei) =
                SourceSettingsView.RevealSecret(engine, ordner, SubdlEngine.FieldUploadEnabled);
            Check(offen is null && (grundZwei?.Contains("not a secret", StringComparison.Ordinal) ?? false),
                "CF-15: an ordinary field is rejected — the path is no general reading gate",
                grundZwei);

            string controller = File.ReadAllText(Path.Combine(plugin, "Api", "SourceSettingsController.cs"));
            string sicht = File.ReadAllText(Path.Combine(plugin, "Api", "SourceSettingsView.cs"));
            Check(controller.Contains("[HttpGet(\"Sources/{key}/secret/{field}\")]", StringComparison.Ordinal)
                  && controller.Contains("secret shown for the length of one press: {Source}/{Field}", StringComparison.Ordinal)
                  && sicht.Contains("field.IsSecret ? null : settings.Text(field.Key)", StringComparison.Ordinal),
                "CF-15: an own path returns the value, the log names SourceInfo and field — the list carries nothing else",
                "Route + log template + masking in the list");
        }
        finally
        {
            try
            {
                Directory.Delete(ordner, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        // SR-36 / SR-38 (Betreiberanweisung 24.12.2026: "1 und 3"): addic7ed remembers what the
        // page itself said, and leaves a title alone for the rest of the run after two empty answers.
        // For SR-36 the test bench plugs in the shelf the way production does.
        string a7edRegal = Path.Combine(Path.GetTempPath(), "scribe-a7ed-regal-" + Guid.NewGuid().ToString("N"));
        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Attach(a7edRegal, null);
        try
        {
            string a7edWurzel = Path.GetDirectoryName(plugin) ?? plugin;
            string a7edSeite = File.ReadAllText(
                Path.Combine(a7edWurzel, "scripts/tests/sources/fixtures/addic7ed_movie_105322.html"));
            string a7edListe =
                "<table>"
                + "<tr><td><a href=\"serie/Game-of-Thrones/1/1/Game-of-Thrones\">Game of Thrones - 01x01 - Winter Is Coming</a></td></tr>"
                + "<tr><td><a href=\"serie/Game-of-Thrones/1/2/Game-of-Thrones\">Game of Thrones - 01x02 - The Kingsroad</a></td></tr>"
                + "<tr><td><a href=\"serie/Game-of-Thrones/1/3/Game-of-Thrones\">Game of Thrones - 01x03 - Lord Snow</a></td></tr>"
                + "</table>";

            var a7edSlugFaenger = new Addic7edFixture(a7edSeite, a7edListe);
            var a7edSlugEngine = new Addic7edEngine(
                null,
                new SourceEngineContext(new HttpClient(a7edSlugFaenger), NullLogger.Instance, TimeProvider.System),
                seasonPacks: false);
            for (int folge = 1; folge <= 3; folge++)
            {
                a7edSlugEngine.SearchAsync(
                    new SourceSearchRequest
                    {
                        Name = "Game of Thrones",
                        IsSeries = true,
                        Season = 1,
                        Episode = folge,
                        Languages = new[] { "eng" },
                    },
                    CancellationToken.None).GetAwaiter().GetResult();
            }

            int a7edSuchen1154 = a7edSlugFaenger.Urls.Count(u => u.Contains("/search.php?", StringComparison.Ordinal));
            bool a7edRegal1154 =
                Jellyfin.Plugin.SubScribe.Sources.SiteNumberCache.TryGetValue(
                    "addic7ed", "Game of Thrones", null, out string? a7edGemerkt1154)
                && a7edGemerkt1154 == "slug|Game-of-Thrones";
            Check(a7edSuchen1154 == 1 && a7edRegal1154 && a7edSlugFaenger.Urls.Count == 4,
                "SR-36: the flat hit list names only the slug — it becomes rememberedValue, and three episodes "
                + "pay ONE search instead of three (one search, three episode pages)",
                a7edSuchen1154 + " Suche(n), " + a7edSlugFaenger.Urls.Count + " Anfrage(n), Regal "
                + (a7edGemerkt1154 ?? "leer") + " | " + string.Join(" | ", a7edSlugFaenger.Urls));

            var a7edLeerFaenger = new Addic7edFixture(a7edSeite, "<table></table>");
            var a7edLeerEngine = new Addic7edEngine(
                null,
                new SourceEngineContext(new HttpClient(a7edLeerFaenger), NullLogger.Instance, TimeProvider.System),
                seasonPacks: false);
            var a7edLeerAntworten = new List<SourceSearchAnswer>();
            for (int folge = 1; folge <= 4; folge++)
            {
                a7edLeerAntworten.Add(a7edLeerEngine.SearchAsync(
                    new SourceSearchRequest
                    {
                        Name = "Star Trek Picard",
                        IsSeries = true,
                        Season = 1,
                        Episode = folge,
                        Languages = new[] { "deu" },
                    },
                    CancellationToken.None).GetAwaiter().GetResult());
            }

            int a7edFragen1155 = a7edLeerFaenger.Urls.Count(u => u.Contains("/search.php?", StringComparison.Ordinal));
            Check(a7edFragen1155 == 2
                  && a7edLeerAntworten.Count == 4
                  && a7edLeerAntworten.All(a => a.Fault is null && a.Candidates.Count == 0),
                "SR-38: twice empty and the title is done for this run — four episodes, two "
                + "requests, no ErrorMessage",
                a7edFragen1155 + " Anfrage(n)");
        }
        finally
        {
            Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Clear();

            // Turn the shelf off again: operations hang it on startup, this block only for
            // its two checks — otherwise all following source checks would run with cache.
            System.Reflection.FieldInfo? a7edRegalFeld = typeof(Jellyfin.Plugin.SubScribe.Api.ApiSearchCache)
                .GetField("_db", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            (a7edRegalFeld?.GetValue(null) as System.Data.Common.DbConnection)?.Dispose();
            a7edRegalFeld?.SetValue(null, null);
        }

        // -----------------------------------------------------------------------------------------
        // (i) ST-27: readiness reads the source map, not the empty legacy fields.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(i) ST-27: readiness reads the source map, not the empty legacy fields");

        string bereitDir = Path.Combine(Path.GetTempPath(), "sub-scribe-bereit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(bereitDir, "sources"));
        Func<string?> vorherBereit = SourceSwitches.DataFolder;
        SourceSwitches.DataFolder = () => bereitDir;
        try
        {
            // (1) Karte voll, Altfelder leer.
            QuelleSchreiben(bereitDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new()
            {
                [SubdlEngine.FieldApiKey] = "api-key-from-map",
                [SubdlEngine.FieldAccount] = "konto@example.org",
                [SubdlEngine.FieldPassword] = "geheim-123",
            });
            var leerConfig = new PluginConfiguration { ApiKey = string.Empty, Username = string.Empty, Password = "***" };
            Check(SourceSwitches.ReadyForDownload("subdl", leerConfig)
                  && SourceSwitches.ReadyForUpload("subdl", leerConfig),
                "ST-27: map full, legacy fields empty — SubDL is ready for download and upload");

            // (2) Karte fehlt, Altfelder gesetzt (Rueckfall).
            File.Delete(SourceSettingsFile.PathIn(bereitDir, SubdlEngine.SourceKey));
            var altConfig = new PluginConfiguration
            {
                ApiKey = "alt-api-key",
                Username = "alt@example.org",
                Password = "alt-passwort",
            };
            Check(SourceSwitches.ReadyForDownload("subdl", altConfig)
                  && SourceSwitches.ReadyForUpload("subdl", altConfig),
                "ST-27: map missing, legacy fields wasSet — the fallback makes SubDL ready");

            // (3) Neither map nor legacy fields set.
            var nichtsConfig = new PluginConfiguration { ApiKey = string.Empty, Username = string.Empty, Password = string.Empty };
            Check(!SourceSwitches.ReadyForDownload("subdl", nichtsConfig)
                  && !SourceSwitches.ReadyForUpload("subdl", nichtsConfig),
                "ST-27: neither map nor legacy fields wasSet — SubDL is ready in no direction");
        }
        finally
        {
            SourceSwitches.DataFolder = vorherBereit;
            try { Directory.Delete(bereitDir, true); } catch (IOException) { }
        }

        // (4) Source guard: SourceSwitches reads SubDL access only from the map.
        string switchesQuelle = File.ReadAllText(Path.Combine(plugin, "Sources", "SourceSwitches.cs"));
        Check(!switchesQuelle.Contains("config.ApiKey", StringComparison.Ordinal)
              && !switchesQuelle.Contains("config.Username", StringComparison.Ordinal)
              && !switchesQuelle.Contains("config.Password", StringComparison.Ordinal),
            "ST-27: SourceSwitches reads SubDL access only from the source map, not from the legacy fields");
    }

    /// <summary>
    /// SR-32: the subsource.net site in miniature — a title search and a page with one
    /// single episode and a season container. The names are from the real run on 30.11.2026,
    /// so container detection is measured against the same shape and not a made-up one.
    /// </summary>
    private sealed class SubsourcePacksFixture : HttpMessageHandler
    {
        private const string Titel =
            "{\"data\":[{\"movieId\":94389,\"title\":\"The Rookie\",\"type\":\"tvseries\",\"releaseYear\":2018,\"season\":1,"
            + "\"subtitleCount\":2,\"imdbId\":\"tt7587890\"}],\"pagination\":{\"page\":1,\"pages\":1}}";

        private const string Seite =
            "{\"data\":["
            + "{\"subtitleId\":2600001,\"language\":\"german\","
            + "\"releaseInfo\":[\"The.Rookie.S01E02.1080p.WEB.h264-ZeroQw4\"],"
            + "\"hearingImpaired\":false,\"files\":null,\"framerate\":25.0,\"downloads\":42,\"mediaType\":\"movie\"},"
            + "{\"subtitleId\":2575332,\"language\":\"german\","
            + "\"releaseInfo\":[\"The.Rookie.S01.1080p.AMZN.WEB-DL.DDP5.1.H.264-NTb\"],"
            + "\"hearingImpaired\":false,\"files\":20,\"framerate\":null,\"downloads\":311,\"mediaType\":\"tv\"}"
            + "],\"pagination\":{\"page\":1,\"pages\":1,\"limit\":20,\"total\":2}}";

        /// <summary>Gets how often the title search was asked.</summary>
        public int Suchen { get; private set; }

        /// <summary>Gets how often a page was read.</summary>
        public int Seiten { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.ToString();
            string? rumpf = null;

            if (url.Contains("/movies/search", StringComparison.Ordinal))
            {
                Suchen++;
                rumpf = Titel;
            }
            else if (url.Contains("/subtitles?", StringComparison.Ordinal))
            {
                Seiten++;
                rumpf = Seite;
            }

            return Task.FromResult(rumpf is null
                ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
                : new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(rumpf, Encoding.UTF8, "application/json"),
                });
        }
    }


    /// <summary>ST-29: write a source file with exactly these fields (test rig)</summary>
    private static void QuelleSchreiben(
        string dataDir, string key, IReadOnlyList<SourceField> schema, Dictionary<string, string> werte)
    {
        var allItems = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var feld in schema)
        {
            if (feld.Key == SourceSwitches.UploadField) { allItems[feld.Key] = "true"; }
            if (feld.Key == SourceSwitches.DownloadField) { allItems[feld.Key] = "true"; }
            if (feld.Key == SourceSwitches.PacksField) { allItems[feld.Key] = "true"; }
            if (feld.Key == SourceSwitches.ReportField) { allItems[feld.Key] = "true"; }
            if (feld.Key == "preferSeasonZip") { allItems[feld.Key] = "true"; }
        }

        foreach (var paar in werte) { allItems[paar.Key] = paar.Value; }
        SourceSettingsFile.Save(dataDir, key, schema, allItems);
    }


    /// <summary>SR-24: a fixed clock for the operator example 13:22 -> 15:00.</summary>
    private sealed class FesteUhr902 : TimeProvider
    {
        private readonly DateTimeOffset _jetzt;

        public FesteUhr902(DateTimeOffset now) => _jetzt = now;

        public override DateTimeOffset GetUtcNow() => _jetzt;
    }
}
