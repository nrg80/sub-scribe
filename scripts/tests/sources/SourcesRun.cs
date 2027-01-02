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
        var engineFiles = Directory.GetFiles(sourcesDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !string.Equals(Path.GetDirectoryName(f), sourcesDir, StringComparison.Ordinal))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        Check(engineFiles.Count >= 3,
            "ST-26: under Sources/<SourceInfo>/ each SourceInfo has one FileEntry (three adapters)",
            engineFiles.Count + " file(s): " + string.Join(", ", engineFiles.Select(Path.GetFileName)));

        var storeNames = new[] { "Data.", "Pipeline." };
        var storeHit = engineFiles
            .SelectMany(f => storeNames.SelectMany(n => MatchLines(f, n)))
            .ToList();
        Check(storeHit.Count == 0,
            "ST-26 (a): no engine FileEntry names `Data.` or `Pipeline.`",
            storeHit.Count == 0 ? "0 matches" : string.Join(" | ", storeHit.Take(4)));

        var kennungsNames = new[]
        {
            "ScribeDbContext", "SourceStore", "ContentHashRegistry", "ScribeIds", "MarkKind",
            "PackEntity", "PackKey", "OwnUploadId",
        };
        var kennungsHit = engineFiles
            .SelectMany(f => kennungsNames.SelectMany(n => MatchLines(f, n)))
            .ToList();
        Check(kennungsHit.Count == 0,
            "ST-26 (a)/(c): no engine FileEntry names the store or any of our identification forms",
            kennungsHit.Count == 0 ? "0 matches" : string.Join(" | ", kennungsHit.Take(4)));

        // The markers themselves ([xxxx], #yyyyy, #yyyyy#zzz, #yyyyy&zzz) must not be built in an engine
        // be built — measured by their shape, not by a comment about them.
        var markersHit = engineFiles
            .SelectMany(f => MarkersHit(f))
            .ToList();
        Check(markersHit.Count == 0,
            "ST-26 (c): no engine FileEntry builds any of our marks (`[xxxx]`, `#yyyyy`)",
            markersHit.Count == 0 ? "0 matches" : string.Join(" | ", markersHit.Take(4)));

        // -----------------------------------------------------------------------------------------
        // (b) No file in Pipeline/ or Data/ names an engine namespace.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(b) the pipeline side names only the contract, no engine namespace");
        var flowFiles = Directory.GetFiles(Path.Combine(plugin, "Pipeline"), "*.cs", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(Path.Combine(plugin, "Data"), "*.cs", SearchOption.AllDirectories))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        var engineNames = new[]
        {
            "Sources.Subdl", "Sources.Tvst", "Sources.Msub",
            "SubdlEngine", "TvstEngine", "MsubEngine",
        };
        var flowHit = flowFiles
            .SelectMany(f => engineNames.SelectMany(n => MatchLines(f, n)))
            .ToList();
        Check(flowHit.Count == 0,
            "ST-26 (b): no FileEntry in Pipeline/ or Data/ names an engine (only the contract)",
            flowHit.Count == 0 ? "0 matches in " + flowFiles.Count + " FileEntry(s)" : string.Join(" | ", flowHit.Take(4)));

        // The contract itself may stand there — otherwise the boundary would not be usable.
        string pipelineSource = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        Check(pipelineSource.Contains("Sources.SourceRegistry.Build(", StringComparison.Ordinal)
              && pipelineSource.Contains("Sources.SourceEngineContext(", StringComparison.Ordinal),
            "ST-26: the pipeline builds the registry and passes the context in — the contract is used, not quoted");

        // -----------------------------------------------------------------------------------------
        // (c) Every engine is reachable via the registry and names key + capabilities.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(c) every engine is reachable in the registry and names key + capabilities");
        string registrySource = File.ReadAllText(Path.Combine(sourcesDir, "SourceRegistry.cs"));
        // Only the ENGINES: since SR-15 source data values also live under Sources/<source>/
        // (language tables). They are not engines and do not belong in the registry — the rule "every
        // engine is explicitly built" remains unaffected.
        var engineClasses = engineFiles
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .Where(n => n.EndsWith("Engine", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        var nichtEntered = engineClasses
            .Where(k => !registrySource.Contains(k, StringComparison.Ordinal))
            .ToList();
        Check(nichtEntered.Count == 0 && engineClasses.Count >= 3,
            "ST-26 (c): every engine FileEntry is explicitly builtDetector in the registry (no reflection scan)",
            nichtEntered.Count == 0 ? string.Join(", ", engineClasses) : "missing: " + string.Join(", ", nichtEntered));

        Check(!registrySource.Contains("GetTypes(", StringComparison.Ordinal)
              && !registrySource.Contains("Activator.CreateInstance", StringComparison.Ordinal)
              && !registrySource.Contains("IServiceProvider", StringComparison.Ordinal),
            "ST-26 (c): the registry does not scan, it builds — no reflection, no DI container, no service locator");

        var config = new PluginConfiguration();
        var context = new SourceEngineContext(
            new HttpClient(),
            NullLogger.Instance,
            TimeProvider.System);

        config.TvSubtitlesUploadEnabled = true;
        var withTvst = SourceRegistry.Build(context, config);
        config.TvSubtitlesUploadEnabled = false;
        var withoutTvst = SourceRegistry.Build(context, config);

        // SR-29: the ninth source is added — addic7ed.com is in third place (SR-30).
        Check(withTvst.Engines.Count == 9,
            "ST-26 (c): the registry returns the nine engines as a list",
            string.Join(", ", withTvst.Keys));

        Check(withTvst.Keys.SequenceEqual(new[] { "subsource", "subf2m", "addic7ed", "tvsubtitles", "yts", "moviesubtitles", "subdl", "os", "wyzie" }),
            "ST-26 (c): the keys are the values the inventory keeps in its source column",
            string.Join(", ", withTvst.Keys));

        var withoutKey = withTvst.Engines
            .Where(e => string.IsNullOrWhiteSpace(e.Capabilities.Key) || string.IsNullOrWhiteSpace(e.Capabilities.DisplayName))
            .Select(e => e.GetType().Name)
            .ToList();
        Check(withoutKey.Count == 0,
            "ST-26 (c): every engine names its key and its display name",
            withoutKey.Count == 0 ? "4 of 4" : "without: " + string.Join(", ", withoutKey));

        var nichtNachschlagbar = withTvst.Keys
            .Where(k => withTvst.ByKey(k) is null)
            .ToList();
        Check(nichtNachschlagbar.Count == 0 && withTvst.ByKey("gibtesnicht") is null,
            "ST-26 (c): ByKey finds every engine and invents none",
            nichtNachschlagbar.Count == 0 ? "4 of 4, unknown → null" : "missing: " + string.Join(", ", nichtNachschlagbar));

        var speechless = withTvst.Engines
            .Where(e => e.Capabilities.Language?.ToSite("DEU") is not { Length: > 0 })
            .Select(e => e.Capabilities.Key)
            .ToList();
        Check(speechless.Count == 0,
            "ST-26: every engine maps our ISO language list to its codes (DEU → code of the source)",
            string.Join(", ", withTvst.Engines.Select(e => e.Capabilities.Key + "→" + (e.Capabilities.Language?.ToSite("DEU") ?? "<null>"))));

        var subdlCap = withTvst.ByKey("subdl")!.Capabilities;
        var tvstCap = withTvst.ByKey("tvsubtitles")!.Capabilities;
        var msubCap = withTvst.ByKey("moviesubtitles")!.Capabilities;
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
        var osCap = withTvst.ByKey("os")!.Capabilities;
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
        MethodInfo[] jobs = typeof(ISourceEngine).GetMethods()
            .Where(m => !m.IsSpecialName)
            .ToArray();
        var names = jobs.Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
        Check(jobs.Length == 4,
            "ST-26 (d): the contract has exactly FOUR public methods (counted, not claimed)",
            jobs.Length + ": " + string.Join(", ", names));
        Check(names.SequenceEqual(new[] { "FetchAsync", "ReportAsync", "SearchAsync", "SendAsync" }),
            "ST-26 (d): they are search, fetch, send and report — no fifth operation",
            string.Join(", ", names));
        Check(typeof(ISourceEngine).GetProperties().Length == 2
              && typeof(ISourceEngine).GetProperty("Capabilities") is not null
              && typeof(ISourceEngine).GetProperty("Fields") is not null,
            "ST-27 (d): the contract has exactly TWO properties — capabilities and fields (properties counted separately from operations)",
            typeof(ISourceEngine).GetProperties().Length + " property(ies): "
            + string.Join(", ", typeof(ISourceEngine).GetProperties().Select(p => p.Name)));

        // -----------------------------------------------------------------------------------------
        // The request carries EVERYTHING we know about the title — that is part of the operation.
        // -----------------------------------------------------------------------------------------
        var searchFields = new[]
        {
            nameof(SourceSearchRequest.ImdbId), nameof(SourceSearchRequest.TmdbId),
            nameof(SourceSearchRequest.Name), nameof(SourceSearchRequest.OriginalName),
            nameof(SourceSearchRequest.Year), nameof(SourceSearchRequest.IsSeries),
            nameof(SourceSearchRequest.Season), nameof(SourceSearchRequest.Episode),
            nameof(SourceSearchRequest.OsHash), nameof(SourceSearchRequest.Languages),
            nameof(SourceSearchRequest.HearingImpaired), nameof(SourceSearchRequest.WantsPack),
        };
        var missing = searchFields
            .Where(n => typeof(SourceSearchRequest).GetProperty(n) is null)
            .ToList();
        Check(missing.Count == 0,
            "ST-26 (1): the search request carries everything about the title (id, name, original, year, kind, season, episode, hash, language list, HI, pack)",
            missing.Count == 0 ? searchFields.Length + " fields" : "missing: " + string.Join(", ", missing));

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

        var errorKinds = Enum.GetNames<SourceFault>();
        Check(new[] { "NotFound", "RateLimited", "AuthFailed", "Rejected", "Transient", "NoSearchBase" }
                .All(errorKinds.Contains),
            "ST-26: the six normalized error messages are in the contract (NotFound, RateLimited, AuthFailed, Rejected, Transient, NoSearchBase)",
            string.Join(", ", errorKinds));

        // -----------------------------------------------------------------------------------------
        // (e) The HttpClient is passed in from outside.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(e) no own HttpClient under Sources/");
        var ownClients = Directory.GetFiles(sourcesDir, "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => MatchLines(f, "new HttpClient(").Concat(MatchLines(f, "new SocketsHttpHandler(")))
            .ToList();
        Check(ownClients.Count == 0,
            "ST-26 (e): no FileEntry under Sources/ creates its own HttpClient",
            ownClients.Count == 0 ? "0 matches" : string.Join(" | ", ownClients.Take(4)));

        // -----------------------------------------------------------------------------------------
        // The ONE wiring point: the question about the pack slot goes through the registry.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("Wiring: the pack slot comes from the registry");
        Check(pipelineSource.Contains("private List<string> PackSlotSources() => _sources.PackSlot().ToList();", StringComparison.Ordinal),
            "ST-26: `PackSlotSources()` asks the registry instead of hard-wiring two names");
        Check(pipelineSource.Contains("var excluded = _sources.PackSlotExcluded();", StringComparison.Ordinal)
              && !pipelineSource.Contains("slotSources.Contains(PackEntity.TvSubtitlesSource)", StringComparison.Ordinal),
            "ST-26: the REASON (\"not in slot\") also comes from the registry — no source name in the log line");
        Check(!pipelineSource.Contains("sourceList.Add(PackEntity.TvSubtitlesSource)", StringComparison.Ordinal)
              && !pipelineSource.Contains("new List<string> { PackEntity.SubdlSource }", StringComparison.Ordinal),
            "ST-26: the two hard-wired names have disappeared from the slot question");

        Check(withoutTvst.PackSlot().SequenceEqual(new[] { "subdl" }),
            "ST-26: without the tvst upload switch the slot is `subdl` — as before the change",
            string.Join(", ", withoutTvst.PackSlot()));
        // SR-30: since the new rule tvst is BEFORE subdl — the slot lists it first.
        Check(withTvst.PackSlot().SequenceEqual(new[] { "tvsubtitles", "subdl" }),
            "ST-26/ST-36: with the tvst switch turned on the slot is `tvsubtitles, subdl` (seat row, SR-30)",
            string.Join(", ", withTvst.PackSlot()));

        // -----------------------------------------------------------------------------------------
        // (f) ST-27: settings per source — declaration, own file, endpoint, secrets.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(f) every source info declares its fields and reads its own FileEntry");

        // A test value that is not real anywhere and only lives in this temp directory. It is
        // compared, never printed.
        const string CheckKey = "pruefschluessel-4711";
        const string CheckAccount = "konto-validationStep";

        string tmp = Path.Combine(Path.GetTempPath(), "sources-suite-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var adoptionConfig = new PluginConfiguration { ApiKey = CheckKey, Username = CheckAccount };

            // ---- D: takeover on first start ----
            var firstRun = SourceSettingsSeed.Ensure(tmp, adoptionConfig);
            string[] sources = { "subdl", "tvsubtitles", "moviesubtitles" };
            Check(firstRun.Count == 3 && sources.All(k => File.Exists(SourceSettingsFile.PathIn(tmp, k))),
                "ST-27 (D): the first start writes exactly one FileEntry per SourceInfo under sources/",
                string.Join(", ", firstRun));

            var subdlRead = SourceSettingsFile.Load(tmp, SubdlEngine.SourceKey, SubdlEngine.Declared);
            bool keyEqual = string.Equals(
                subdlRead.Secret(SubdlEngine.FieldApiKey), adoptionConfig.ApiKey, StringComparison.Ordinal);
            bool accountEqual = string.Equals(
                subdlRead.Text(SubdlEngine.FieldAccount), adoptionConfig.Username, StringComparison.Ordinal);
            Check(subdlRead.IsConfigured && keyEqual && accountEqual,
                "ST-27 (D): the value read from the FileEntry is the existing one (key and account compared, not printed)",
                "key equal=" + keyEqual + ", account equal=" + accountEqual);

            string subdlFile = SourceSettingsFile.PathIn(tmp, SubdlEngine.SourceKey);
            string subdlRaw = File.ReadAllText(subdlFile);
            Check(subdlRaw.Contains("\"schema\": 1", StringComparison.Ordinal)
                  && subdlRaw.Contains("\"key\": \"subdl\"", StringComparison.Ordinal),
                "ST-27 (B): the FileEntry carries schema number and source key — and the values next to it",
                subdlRaw.Split('\n').Length + " lines, " + subdlRaw.Length + " characters");

            byte[] beforeSecondOneRun = File.ReadAllBytes(subdlFile);
            var secondOneRun = SourceSettingsSeed.Ensure(tmp, adoptionConfig);
            Check(secondOneRun.Count == 0 && File.ReadAllBytes(subdlFile).SequenceEqual(beforeSecondOneRun),
                "ST-27 (D): a second start writes nothing and does not change the read value",
                "written: " + secondOneRun.Count + " FileEntry(s)");

            // ---- B: one file per source, and no two sources in the same one ----
            var engineContext = new SourceEngineContext(
                new HttpClient(), NullLogger.Instance, TimeProvider.System, DataFolder: tmp);
            var registry = SourceRegistry.Build(engineContext, adoptionConfig);

            var files = new[]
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
            Check(files.Distinct(StringComparer.Ordinal).Count() == 6
                  && sources.Select(k => string.Equals(files[Array.IndexOf(sources, k)],
                      SourceSettingsFile.PathIn(tmp, k), StringComparison.Ordinal)).All(x => x)
                  && string.Equals(files[3], SourceSettingsFile.PathIn(tmp, OsEngine.SourceKey), StringComparison.Ordinal)
                  && string.Equals(files[4], SourceSettingsFile.PathIn(tmp, SubsourceEngine.SourceKey), StringComparison.Ordinal)
                  && string.Equals(files[5], SourceSettingsFile.PathIn(tmp, Subf2mEngine.SourceKey), StringComparison.Ordinal),
                "ST-27 (B): every SourceInfo reads its OWN FileEntry — six different paths, each <key>.json",
                string.Join(", ", files.Select(d => Path.GetFileName(d!))));

            // A copied file still belongs to the source named inside it: it does NOT apply to the other
            // source. This is the lock against two engines using the same file.
            string tvstFile = SourceSettingsFile.PathIn(tmp, TvstEngine.SourceKey);
            File.Copy(subdlFile, tvstFile, overwrite: true);
            var copy = SourceSettingsFile.Load(tmp, TvstEngine.SourceKey, TvstEngine.Declared);
            Check(!copy.IsConfigured && (copy.Problem ?? string.Empty).Contains("subdl", StringComparison.Ordinal),
                "ST-27 (B): a copied FileEntry does not count — the FileEntry names its source key, and it must match",
                copy.Problem ?? "no hint");

            // ---- A/C: the endpoint returns every declared field, and no invented one ----
            var sicht = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(registry, tmp);
            // SR-29: nine sources since addic7ed.com.
            Check(sicht.Count == 9 && sicht.Select(e => e.Key).SequenceEqual(registry.Keys),
                "ST-27 (C): the endpoint returns one entry per SourceInfo, in the order of the registry",
                string.Join(", ", sicht.Select(e => e.Key)));

            var fieldError = new List<string>();
            foreach (var entry in sicht)
            {
                var explained = registry.ByKey(entry.Key)!.Fields;
                if (entry.Fields.Count != explained.Count)
                {
                    fieldError.Add(entry.Key + ": " + entry.Fields.Count + " instead of " + explained.Count);
                    continue;
                }

                for (int i = 0; i < explained.Count; i++)
                {
                    if (!string.Equals(entry.Fields[i].Key, explained[i].Key, StringComparison.Ordinal)
                        || !string.Equals(entry.Fields[i].Label, explained[i].Label, StringComparison.Ordinal)
                        || !string.Equals(entry.Fields[i].Kind, SourceField.KindName(explained[i].Kind), StringComparison.Ordinal)
                        || entry.Fields[i].Required != explained[i].Required)
                    {
                        fieldError.Add(entry.Key + "/" + explained[i].Key);
                    }
                }
            }

            Check(fieldError.Count == 0,
                "ST-27 (A)/(C): every declared field arrives at the endpoint — in declaration order, with label, kind and required — and no field is invented",
                fieldError.Count == 0
                    ? string.Join(", ", sicht.Select(e => e.Key + "=" + e.Fields.Count))
                    : string.Join(" | ", fieldError));

            // ST-27: conditional required fields — SubDL requires email/password only when upload is on.
            string subdlTestDir = Path.Combine(Path.GetTempPath(), "sub-scribe-upload-required-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(subdlTestDir, "sources"));
            var subdlTestRegistry = SourceRegistry.Build(
                new SourceEngineContext(new HttpClient(), NullLogger.Instance, TimeProvider.System, DataFolder: subdlTestDir),
                new PluginConfiguration());
            Func<string?> beforeDataFolder = SourceSwitches.DataFolder;
            SourceSwitches.DataFolder = () => subdlTestDir;
            try
            {
                // (1) API key present, upload off, no login -> configured and participates.
                SourceSettingsFile.Save(subdlTestDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [SubdlEngine.FieldApiKey] = CheckKey,
                    [SubdlEngine.FieldUploadEnabled] = "false",
                    [SubdlEngine.FieldDownloadEnabled] = "true",
                });
                var subdlEntryUploadAus = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(subdlTestRegistry, subdlTestDir)
                    .Single(e => e.Key == SubdlEngine.SourceKey);
                Check(subdlEntryUploadAus.Configured && subdlEntryUploadAus.Participates,
                    "ST-27: SubDL with API key, upload off, no login is configured and participates",
                    "Configured=" + subdlEntryUploadAus.Configured + " Participates=" + subdlEntryUploadAus.Participates);

                // (2) API key present, upload on, email/password empty -> not configured, hint on field, participates false.
                SourceSettingsFile.Save(subdlTestDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [SubdlEngine.FieldApiKey] = CheckKey,
                    [SubdlEngine.FieldUploadEnabled] = "true",
                    [SubdlEngine.FieldDownloadEnabled] = "true",
                });
                var subdlEntryUploadAnWithoutLogin = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(subdlTestRegistry, subdlTestDir)
                    .Single(e => e.Key == SubdlEngine.SourceKey);
                Check(!subdlEntryUploadAnWithoutLogin.Configured && !subdlEntryUploadAnWithoutLogin.Participates
                      && (subdlEntryUploadAnWithoutLogin.Hint ?? string.Empty).Contains("'Email' is empty", StringComparison.Ordinal),
                    "ST-27: SubDL with API key, upload on, email/password empty is not configured and reports the field",
                    "Configured=" + subdlEntryUploadAnWithoutLogin.Configured + " Participates=" + subdlEntryUploadAnWithoutLogin.Participates + " Hint=" + subdlEntryUploadAnWithoutLogin.Hint);

                // (3) API key present, upload on, email/password set -> configured.
                SourceSettingsFile.Save(subdlTestDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [SubdlEngine.FieldApiKey] = CheckKey,
                    [SubdlEngine.FieldAccount] = "accountId@example.org",
                    [SubdlEngine.FieldPassword] = "geheim-123",
                    [SubdlEngine.FieldUploadEnabled] = "true",
                    [SubdlEngine.FieldDownloadEnabled] = "true",
                });
                var subdlEntryUploadAnWithLogin = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(subdlTestRegistry, subdlTestDir)
                    .Single(e => e.Key == SubdlEngine.SourceKey);
                Check(subdlEntryUploadAnWithLogin.Configured,
                    "ST-27: SubDL with API key, upload on, email/password set is configured",
                    "Configured=" + subdlEntryUploadAnWithLogin.Configured);
            }
            finally
            {
                SourceSwitches.DataFolder = beforeDataFolder;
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
            var beforeDataFolderTvst = SourceSwitches.DataFolder;
            SourceSwitches.DataFolder = () => tvstTestDir;
            try
            {
                // (1) File without uploadEnabled, legacy upload on -> card value "true", participates.
                SourceSettingsFile.Save(tvstTestDir, TvstEngine.SourceKey, TvstEngine.Declared, new Dictionary<string, string>(StringComparer.Ordinal));
                var tvstWithoutUploadFlag = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(tvstTestRegistry, tvstTestDir, tvstConfig)
                    .Single(e => e.Key == TvstEngine.SourceKey);
                string tvstUploadWithoutFlag = tvstWithoutUploadFlag.Fields.First(f => f.Key == SourceSwitches.UploadField).Value;
                Check(tvstWithoutUploadFlag.Configured && tvstWithoutUploadFlag.Participates && tvstUploadWithoutFlag == "true",
                    "ST-28/ST-32: tvst without file value, legacy upload on shows 'true' and participates",
                    "Configured=" + tvstWithoutUploadFlag.Configured
                    + " Participates=" + tvstWithoutUploadFlag.Participates
                    + " UploadValue=" + tvstUploadWithoutFlag);

                // (2) File uploadEnabled=false -> card value "false", still participates because of download.
                SourceSettingsFile.Save(tvstTestDir, TvstEngine.SourceKey, TvstEngine.Declared, new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [SourceSwitches.UploadField] = "false",
                    [SourceSwitches.DownloadField] = "true",
                });
                var tvstUploadAus = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(tvstTestRegistry, tvstTestDir, tvstConfig)
                    .Single(e => e.Key == TvstEngine.SourceKey);
                string tvstUploadValue = tvstUploadAus.Fields.First(f => f.Key == SourceSwitches.UploadField).Value;
                Check(tvstUploadAus.Configured && tvstUploadAus.Participates && tvstUploadValue == "false",
                    "ST-28/ST-32: tvst with uploadEnabled=false shows 'false' and participates via download",
                    "Configured=" + tvstUploadAus.Configured
                    + " Participates=" + tvstUploadAus.Participates
                    + " UploadValue=" + tvstUploadValue);
            }
            finally
            {
                SourceSwitches.DataFolder = beforeDataFolderTvst;
                try { Directory.Delete(tvstTestDir, recursive: true); } catch (IOException) { }
            }

            var fieldStand = registry.Engines
                .SelectMany(e => e.Fields.Select(f => e.Capabilities.Key + " " + f.Key + " = "
                    + (f.Default.Length == 0 ? "[empty]" : f.Default)))
                .ToList();
// ST-28, ST-29, ST-30, TM-14
            var expectedOneFields = new[]
            {
// SR-30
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
// SR-39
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
            string[] sourceFiles = Directory.GetFiles(
                Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Sources"), "*Engine.cs", SearchOption.AllDirectories);
            var adressMessages = sourceFiles
                .SelectMany(f => MatchLines(f, "names the address"))
                .ToList();
            Check(adressMessages.Count == 0,
                "ST-30: no engine compares the address from the FileEntry with the constant of the build — the "
                + "message about a non-declared field is noise",
                string.Join(" | ", adressMessages));

// ST-31
            var seriesConfig = new Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration
            {
                SourceOrderList = "moviesubtitles,subdl,tvsubtitles,unknown",
            };
            var seriesFilm = Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder.Sequence(seriesConfig, isSeries: false);
            var seriesSeries = Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder.Sequence(seriesConfig, isSeries: true);
            // The fourth source is appended (it is not in any saved list) — the three
            // named ones keep their order, the new one stands behind.
            // SR-29: the ninth source (addic7ed.com) carries series AND movies — both rows grow by one.
            Check(seriesFilm.Count == 8
                  && seriesFilm.Contains(Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Yts)
                  && Position(seriesFilm, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.MovieSubtitles)
                     < Position(seriesFilm, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Subdl)
                  && seriesFilm.Last() == Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Wyzie,
                "ST-31/SR-29: the saved list applies to movies — the family is resolved to its movie side, named sources keep their sequence, none falls out",
                string.Join(", ", seriesFilm));
            Check(seriesSeries.Count == 7
                  && seriesSeries.Contains(Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.TvSubtitles)
                  && Position(seriesSeries, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.TvSubtitles)
                     < Position(seriesSeries, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Subdl)
                  && seriesSeries.Last() == Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Wyzie,
                "ST-31/SR-29: the same list applies to series — there tvsubtitles.net leads",
                string.Join(", ", seriesSeries));

            //  (measured on prod on 20.12.2026): the saved list names seven sources
            // and not yts. yts must then be BEFORE moviesubtitles (seat 5/8), not behind.
            var howProd = new Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration
            {
                SourceOrderList = "subsource,subdl,subf2m,tvsubtitles,moviesubtitles,os,wyzie",
            };
            var seriesProd = Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder.Sequence(howProd, isSeries: false);
            Check(seriesProd.Count == 8
                  && Position(seriesProd, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Yts)
                     < Position(seriesProd, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.MovieSubtitles),
                ": a SourceInfo not named by the saved list takes its seat — on the prod list yts is before moviesubtitles",
                string.Join(", ", seriesProd));

            var onlySubdl = new Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration
            {
                SourceOrderList = "subdl",
            };
            static int Position(IReadOnlyList<Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider> rows,
                Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider searched)
            {
                for (var i = 0; i < rows.Count; i++)
                {
                    if (rows[i] == searched)
                    {
                        return i;
                    }
                }

                return -1;
            }

            var restFilm = Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder.Sequence(onlySubdl, isSeries: false);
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

            var withoutList = new Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration
            {
                DownloadOrder = Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration.DownloadSourceOrder.SubdlFirst,
            };
            var oldSeries = Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder.Sequence(withoutList, isSeries: true);
            Check(oldSeries[0] == Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Subdl,
                "ST-31: without saved list the old two-value setting still applies",
                string.Join(", ", oldSeries));

// CF-10, ST-30
            var withText = registry.Engines
                .SelectMany(e => e.Fields.Select(f => (SourceFile: e.Capabilities.Key, Field: f.Key, Text: f.Help)))
                .Where(t => !string.IsNullOrWhiteSpace(t.Text))
                .ToList();
            var multiline = withText.Where(t => t.Text!.Contains('\n')).ToList();
            Check(multiline.Count == 0,
                "CF-10: a hint is ONE line - no text with line break",
                multiline.Count == 0 ? "0 multiline" : string.Join(" | ",
                    multiline.Select(t => t.SourceFile + "/" + t.Field)));
            var zuLang = withText.Where(t => t.Text!.Length > 80).ToList();
            Check(zuLang.Count == 0,
                "CF-10: no help text is longer than 80 characters",
                zuLang.Count == 0
                    ? (withText.Count == 0 ? "0 hints" : withText.Count + " hints, longest "
                        + withText.Max(t => t.Text!.Length) + " characters")
                    : string.Join(" | ", zuLang.Select(t => t.SourceFile + "/" + t.Field + " = " + t.Text!.Length + " characters")));

// CF-10
            var withAddress = registry.Engines
                .SelectMany(e => e.Fields.Select(f => (SourceFile: e.Capabilities.Key, Field: f.Key, f.Help, f.HelpUrl, f.HelpLink)))
                .Where(t => !string.IsNullOrWhiteSpace(t.HelpUrl) || !string.IsNullOrWhiteSpace(t.HelpLink))
                .ToList();
            var half = withAddress
                .Where(t => string.IsNullOrWhiteSpace(t.HelpUrl) || string.IsNullOrWhiteSpace(t.HelpLink))
                .ToList();
            Check(half.Count == 0,
                "CF-10: an address only comes as a pair - link word AND address, never singleResult",
                half.Count == 0 ? withAddress.Count + " fields with address" : string.Join(" | ",
                    half.Select(t => t.SourceFile + "/" + t.Field)));
            var broken = withAddress
                .Where(t => !t.HelpUrl!.StartsWith("https://", StringComparison.Ordinal)
                            || !(t.Help ?? string.Empty).Contains(t.HelpLink!, StringComparison.Ordinal))
                .ToList();
            Check(broken.Count == 0,
                "CF-10: the address is https, and its link word appears verbatim in the help text",
                broken.Count == 0 ? string.Join(", ", withAddress.Select(t => t.SourceFile + "/" + t.Field + " -> " + t.HelpLink))
                    : string.Join(" | ", broken.Select(t => t.SourceFile + "/" + t.Field)));

            // ST-29: the kind of source is a variable in the capabilities — not as a name.
            var kinds = registry.Engines.ToDictionary(
                e => e.Capabilities.Key,
                e => (e.Capabilities.ServesSeries, e.Capabilities.ServesMovies));
            Check(kinds["subdl"] == (true, true)
                  && kinds["tvsubtitles"] == (true, false)
                  && kinds["moviesubtitles"] == (false, true)
                  && kinds["os"] == (true, true),
                "ST-29: every SourceInfo says whether it carries series, movies or both",
                string.Join(", ", kinds.Select(kv => kv.Key + "=" + (kv.Value.ServesSeries ? "S" : "")
                    + (kv.Value.ServesMovies ? "F" : ""))));

// ST-30
            Check(MsubEngine.Declared.All(f => f.Key != MsubEngine.FieldAccess)
                  && registry.Engines.SelectMany(e => e.Fields).All(f => f.Key != "access"),
                "ST-30: moviesubtitles no longer carries an Access field — the site requires no access",
                "fields: " + string.Join(", ", MsubEngine.Declared.Select(f => f.Key)));

// CF-15, ST-28
            var credentials = SubdlEngine.Declared.Where(f => f.Key is "apiKey" or "account" or "password").ToList();
            Check(credentials.Count == 3
                  && credentials[0].Kind == SourceFieldKind.Secret
                  && credentials[1].Kind == SourceFieldKind.Text && credentials[1].Label == "Email"
                  && credentials[2].Kind == SourceFieldKind.Secret && credentials[2].Label == "Password",
                "ST-28/CF-15: the card carries API key, Email and Password — two keys and one password as secret",
                string.Join(" | ", credentials.Select(f => f.Key + "/" + f.Label + "/" + f.Kind)));

// ST-33
            string switchDir = Path.Combine(Path.GetTempPath(), "sub-scribe-schalter-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(switchDir, "sources"));
            Func<string?> beforeSwitch = SourceSwitches.DataFolder;
            SourceSwitches.DataFolder = () => switchDir;
            try
            {
                var switchConfig = new PluginConfiguration();

                // (1) All four on: the source participates, stands in the pack slot and may report.
                SourceWrite(switchDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new());
                SourceWrite(switchDir, TvstEngine.SourceKey, TvstEngine.Declared, new());
                SourceWrite(switchDir, MsubEngine.SourceKey, MsubEngine.Declared, new());

                var allAn = SourceRegistry.Build(engineContext, switchConfig);
                Check(switchConfig.IsDownloadEnabled(SubtitleProvider.MovieSubtitles)
                      && switchConfig.IsDownloadEnabled(SubtitleProvider.TvSubtitles)
                      && switchConfig.IsDownloadEnabled(SubtitleProvider.Subdl),
                    "ST-33: with the four switches on all three sources run",
                    "subdl/tvst/mst = "
                    + switchConfig.IsDownloadEnabled(SubtitleProvider.Subdl) + "/"
                    + switchConfig.IsDownloadEnabled(SubtitleProvider.TvSubtitles) + "/"
                    + switchConfig.IsDownloadEnabled(SubtitleProvider.MovieSubtitles));

                Check(allAn.PackSlot().SequenceEqual(new[] { "tvsubtitles", "subdl" }),
                    "ST-33: with packs on both container sources stand in the slot (tvst first, SR-30)",
                    string.Join(", ", allAn.PackSlot()));

                Check(allAn.ByKey(SubdlEngine.SourceKey)!.Capabilities.CanReport
                      && allAn.ByKey(TvstEngine.SourceKey)!.Capabilities.CanReport,
                    "ST-33: with report on subdl and tvst have a report path");

                SourceWrite(switchDir, MsubEngine.SourceKey, MsubEngine.Declared, new()
                {
                    [MsubEngine.FieldDownloadEnabled] = "false",
                });
                Check(!switchConfig.IsDownloadEnabled(SubtitleProvider.MovieSubtitles),
                    "ST-33: moviesubtitles.org really goes off with its download switch",
                    "IsDownloadEnabled(MovieSubtitles) = "
                    + switchConfig.IsDownloadEnabled(SubtitleProvider.MovieSubtitles));
                Check(switchConfig.IsDownloadEnabled(SubtitleProvider.Subdl),
                    "ST-33: and does not pull the other sources with it",
                    "subdl = " + switchConfig.IsDownloadEnabled(SubtitleProvider.Subdl));

                // (3) tvsubtitles.net: Download off.
                SourceWrite(switchDir, TvstEngine.SourceKey, TvstEngine.Declared, new()
                {
                    [SourceSwitches.DownloadField] = "false",
                });
                Check(!switchConfig.IsDownloadEnabled(SubtitleProvider.TvSubtitles),
                    "ST-33: tvsubtitles.net goes off with its download switch",
                    "IsDownloadEnabled(TvSubtitles) = "
                    + switchConfig.IsDownloadEnabled(SubtitleProvider.TvSubtitles));

                // (4) Packs off: the source drops out of the slot, but is named as "outside".
                SourceWrite(switchDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new()
                {
                    [SourceSwitches.PacksField] = "false",
                });
                var withoutPacks = SourceRegistry.Build(engineContext, switchConfig);
                Check(!withoutPacks.ByKey(SubdlEngine.SourceKey)!.Capabilities.CanSeasonPacks,
                    "ST-33: SubDL's pack switch affects the capability",
                    "CanSeasonPacks = " + withoutPacks.ByKey(SubdlEngine.SourceKey)!.Capabilities.CanSeasonPacks);
                Check(withoutPacks.PackSlot().SequenceEqual(new[] { "tvsubtitles" }),
                    "ST-33: and removes SubDL from the pack slot",
                    string.Join(", ", withoutPacks.PackSlot()));
                Check(withoutPacks.PackSlotExcluded().Contains(SubdlEngine.SourceKey),
                    "ST-33: the excluded SourceInfo is named as the reason, not concealed",
                    string.Join(", ", withoutPacks.PackSlotExcluded()));

                // (5) Report off.
                SourceWrite(switchDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new()
                {
                    [SourceSwitches.ReportField] = "false",
                });
                var withoutMessage = SourceRegistry.Build(engineContext, switchConfig);
                Check(!withoutMessage.ByKey(SubdlEngine.SourceKey)!.Capabilities.CanReport,
                    "ST-33: SubDL's report switch affects the capability",
                    "CanReport = " + withoutMessage.ByKey(SubdlEngine.SourceKey)!.Capabilities.CanReport);

                // (6) Upload off (only the sources that can upload).
                SourceWrite(switchDir, TvstEngine.SourceKey, TvstEngine.Declared, new()
                {
                    [SourceSwitches.UploadField] = "false",
                });
                Check(!switchConfig.IsUploadEnabled(SubtitleProvider.TvSubtitles),
                    "ST-33: tvsubtitles.net goes off with its upload switch",
                    "IsUploadEnabled(TvSubtitles) = "
                    + switchConfig.IsUploadEnabled(SubtitleProvider.TvSubtitles));
            }
            finally
            {
                SourceSwitches.DataFolder = beforeSwitch;
                try { Directory.Delete(switchDir, true); } catch (IOException) { }
            }

// ST-35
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
            Check(f713Download.Contains("if (!mainSearchLief)", StringComparison.Ordinal)
                  && f713Download.Contains("if (!mainSearchLief)", StringComparison.Ordinal)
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

// ST-35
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
            int regelStart = tor.IndexOf("public static UploadGateResult Decide(", StringComparison.Ordinal);
            int regelEnd = tor.IndexOf("public static IReadOnlyList<UploadTarget> TargetsFrom", StringComparison.Ordinal);
            string regelBody = regelStart >= 0 && regelEnd > regelStart ? tor[regelStart..regelEnd] : string.Empty;
            // ST-45: the origin is asked ONCE (it does not depend on the target), the loop asks
            // per target only switch and mark. No source name, no pseudo target.
            Check(regelBody.Length > 0
                  && regelBody.Contains("foreach (var target in targets)", StringComparison.Ordinal)
                  && regelBody.Contains("MayUploadToTarget(", StringComparison.Ordinal)
                  && regelBody.Contains("Provenance.OriginBlockedReason(origin)", StringComparison.Ordinal)
                  && regelBody.Contains("relaxedReupProtection", StringComparison.Ordinal)
                  && !regelBody.Contains("SubtitleProvider.", StringComparison.Ordinal),
                "ST-45/TM-12: one rule per target in the loop, asked through UploadGate — without pseudo target",
                "body without source name");

            Check(tor.Contains("foreach (var engine in sources.Engines)", StringComparison.Ordinal)
                  && tor.Contains("if (!capable.CanUpload)", StringComparison.Ordinal)
                  && tor.Contains("isSeries ? !capable.ServesSeries : !capable.ServesMovies", StringComparison.Ordinal),
                "ST-45: the targets come from the registry — one more engine is included without change",
                "TargetsFrom asks every engine");

            // Four sources, one of them blocked: the rule blocks ALL as soon as the origin is known —
            // regardless of how many sources there are.
            var targets = new List<UploadTarget>
            {
                new("subdl", true, false),
                new("tvsubtitles", true, false),
                new("moviesubtitles", true, false),
                new("vierte-quelle", true, false),
            };
            var torKnown = UploadGate.Decide("subdl", targets);
            var torUnknown = UploadGate.Decide(null, targets);
            var torWithMarker = UploadGate.Decide(null, new List<UploadTarget>
            {
                new("vierte-quelle", true, true),
                new("fuenfte-quelle", false, false),
            });
            Check(torKnown.AllowedCount == 0 && torKnown.SkipReason == "origin:subdl — downloaded there, never uploaded"
                  && torUnknown.AllowedCount == 4
                  && UploadGate.May(torUnknown, "vierte-quelle")
                  && !UploadGate.May(torUnknown, "sechste-quelle")
                  && torWithMarker.SkipReason == "already-uploaded:vierte-quelle",
                "ST-45: four and five sources run without change — known origin blocks all, mark blocks one",
                "known=" + torKnown.AllowedCount + " unknown=" + torUnknown.AllowedCount);

            // TM-12 (operator decision 02.01.2027): strict vs relaxed reup protection.
            var strictKnown = UploadGate.Decide("subdl", targets, relaxedReupProtection: false, isFitted: true);
            var relaxedKnownFitted = UploadGate.Decide("subdl", targets, relaxedReupProtection: true, isFitted: true);
            var relaxedKnownOriginal = UploadGate.Decide("subdl", targets, relaxedReupProtection: true, isFitted: false);
            var relaxedUnknown = UploadGate.Decide(null, targets, relaxedReupProtection: true, isFitted: false);
            var relaxedMarkedSame = UploadGate.Decide("subdl", new List<UploadTarget>
            {
                new("subdl", true, true),
                new("tvsubtitles", true, false),
            }, relaxedReupProtection: true, isFitted: true);
            Check(strictKnown.AllowedCount == 0 && strictKnown.SkipReason == "origin:subdl — downloaded there, never uploaded",
                "TM-12: strict mode keeps the old rule — a known origin blocks every target");
            Check(relaxedKnownFitted.AllowedCount == 3
                && relaxedKnownFitted.Allowed.Contains("tvsubtitles", StringComparer.Ordinal)
                && relaxedKnownFitted.Allowed.Contains("moviesubtitles", StringComparer.Ordinal)
                && relaxedKnownFitted.Allowed.Contains("vierte-quelle", StringComparer.Ordinal)
                && !relaxedKnownFitted.Allowed.Contains("subdl", StringComparer.Ordinal)
                && relaxedKnownFitted.SkipReason is null,
                "TM-12: relaxed mode allows a FITTED subtitle from a known origin to reach other sources");
            Check(!UploadGate.May(relaxedKnownFitted, SubtitleProvider.Subdl),
                "TM-12: relaxed mode still forbids same-source reup");
            Check(relaxedKnownOriginal.AllowedCount == 0
                && relaxedKnownOriginal.SkipReason == Provenance.NotFittedReason(),
                "TM-12: relaxed mode blocks an untouched original (slot 51-99) even from other sources");
            Check(relaxedUnknown.AllowedCount == 4 && relaxedUnknown.SkipReason is null,
                "TM-12: unknown provenance stays allowed everywhere, even with originals treated as not fitted");
            Check(relaxedMarkedSame.AllowedCount == 1
                && relaxedMarkedSame.Allowed.Contains("tvsubtitles", StringComparer.Ordinal)
                && relaxedMarkedSame.SkipReason is null,
                "TM-12: relaxed mode still respects an existing mark at the other source");

            string accessDir = Path.Combine(Path.GetTempPath(), "sub-scribe-zugang-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(accessDir, "sources"));
            Func<string?> beforeAccess = SourceSwitches.DataFolder;
            SourceSwitches.DataFolder = () => accessDir;
            try
            {
                SourceWrite(accessDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new()
                {
                    [SubdlEngine.FieldAccount] = "accountId@example.org",
                    [SubdlEngine.FieldPassword] = "geheim-123",
                });
                var accessClient = new Jellyfin.Plugin.SubScribe.Api.ScribeApiClient(new HttpClient())
                {
                    Username = "alt@example.org",
                    Password = "altes-passwort",
                };
                _ = new SubdlEngine(
                    accessClient, engineContext, seasonPacks: true,
                    SourceSettingsFile.Load(accessDir, SubdlEngine.SourceKey, SubdlEngine.Declared));
                Check(accessClient.Username == "accountId@example.org" && accessClient.Password == "geheim-123",
                    "ST-28: email and password from the FileEntry are on the client that the run uses — the "
                    + "FileEntry beats the legacy value",
                    "User=" + accessClient.Username + " Password set="
                    + (accessClient.Password is { Length: > 0 }));
            }
            finally
            {
                SourceSwitches.DataFolder = beforeAccess;
                try { Directory.Delete(accessDir, true); } catch (IOException) { }
            }

            // ST-29: the two new switches also WORK — the file answers before the legacy value. A
            // switch that only stands on the card would be a claim.
            string badgesDir = Path.Combine(Path.GetTempPath(), "sub-scribe-badges-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(badgesDir, "sources"));
            Func<string?> beforeFolder = SourceSwitches.DataFolder;
            SourceSwitches.DataFolder = () => badgesDir;
            try
            {
                SourceWrite(badgesDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new()
                {
                    [SubdlEngine.FieldPacksEnabled] = "false",
                    [SubdlEngine.FieldReportEnabled] = "false",
                });
                SourceWrite(badgesDir, TvstEngine.SourceKey, TvstEngine.Declared, new()
                {
                    [TvstEngine.FieldPreferSeasonZip] = "false",
                });

                var subdlReader = new SubdlEngine(
                    new Jellyfin.Plugin.SubScribe.Api.ScribeApiClient(new HttpClient()), engineContext, seasonPacks: true,
                    SourceSettingsFile.Load(badgesDir, SubdlEngine.SourceKey, SubdlEngine.Declared));
                var tvstReader = new TvstEngine(
                    new Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient(new HttpClient()), engineContext, seasonPacks: true,
                    SourceSettingsFile.Load(badgesDir, TvstEngine.SourceKey, TvstEngine.Declared));

                Check(!subdlReader.Capabilities.CanSeasonPacks && !subdlReader.Capabilities.CanReport,
                    "ST-29: packsEnabled/reportEnabled in the FileEntry is false, does the SourceInfo report the "
                    + "capability no longer — the slot of the run (true) loses to the FileEntry",
                    "packs=" + subdlReader.Capabilities.CanSeasonPacks + " report=" + subdlReader.Capabilities.CanReport);
                Check(!tvstReader.PreferSeasonZip,
                    "ST-29: the season-ZIP switch arrives from the SourceInfo's FileEntry",
                    "preferSeasonZip=" + tvstReader.PreferSeasonZip);
                Check(subdlReader.Capabilities.CanUpload && tvstReader.Capabilities.CanSeasonPacks,
                    "ST-29: what the FileEntry does NOT say remains at the legacy value",
                    "subdl upload=" + subdlReader.Capabilities.CanUpload
                    + " tvst packs=" + tvstReader.Capabilities.CanSeasonPacks);
            }
            finally
            {
                SourceSwitches.DataFolder = beforeFolder;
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
// SR-29
            var sitzSeries = SourceRegistry.Seats.Select(x => x.Key).ToList();
            Check(sitzSeries.SequenceEqual(new[] { "subsource", "subf2m", "addic7ed", "tvsubtitles", "yts", "moviesubtitles", "subdl", "os", "wyzie" }),
                "SR-30: the default order is subsource, subf2m, addic7ed, tvst, yts, mst, subdl, os, wyzie (operator instruction 20.12.2026) — cards, registry and the fallback of the query read it",
                "sequence: " + string.Join(",", sitzSeries));
            // SR-29: the cards and the query read the BUILT registry, not the seat list — both
            // must carry the same sequence. On 30.11.2026 only the seat list was in third place here,
            // engine list not: the cards showed subsource still at position 5.
            var builtSeries = registry.Engines.Select(x => x.Capabilities.Key).ToList();
            Check(builtSeries.SequenceEqual(sitzSeries),
                "SR-29: the built registry carries the same sequence as the seat row — cards and query see subsource at position 3",
                "Registry: " + string.Join(",", builtSeries));
// SR-29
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

            Check(fieldStand.SequenceEqual(expectedOneFields),
                "ST-27 (A)/ST-28: the fields of the three sources are the agreed ones — directions first, "
                + "then accesses, and their defaults are the addresses that the clients REALLY use",
                string.Join(", ", fieldStand));

            // ---- C: a secret never appears in the response ----
            string answer = System.Text.Json.JsonSerializer.Serialize(sicht);
            var subdlEntry = sicht.Single(e => e.Key == SubdlEngine.SourceKey);
            var keyField = subdlEntry.Fields.Single(f => f.Key == SubdlEngine.FieldApiKey);
            Check(!answer.Contains(CheckKey, StringComparison.Ordinal)
                  && keyField.IsSet && keyField.Value is null && keyField.Default is null,
                "ST-27 (C): a secret value never stands in the answerValue — only wasSet=true (value and default are null)",
                "answer " + answer.Length + " characters, value not contained: "
                + !answer.Contains(CheckKey, StringComparison.Ordinal));

            // ---- C: writing hits exactly one file ----
            string msubFile = SourceSettingsFile.PathIn(tmp, MsubEngine.SourceKey);
            byte[] tvstBefore = File.ReadAllBytes(tvstFile);
            byte[] msubBefore = File.ReadAllBytes(msubFile);
            var write = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?> { ["account"] = "konto-neu", ["preferSeasonZip"] = "false" });
            Check(write.Ok
                  && File.ReadAllBytes(tvstFile).SequenceEqual(tvstBefore)
                  && File.ReadAllBytes(msubFile).SequenceEqual(msubBefore),
                "ST-27 (C): a write leaves the FileList of the other sources byte-identical",
                "written: " + string.Join(", ", write.Written));

            var rights = File.GetUnixFileMode(subdlFile);
            Check(OperatingSystem.IsWindows()
                  || rights == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
                "ST-27 (B): the FileEntry of a SourceInfo has permissions 0600",
                OperatingSystem.IsWindows() ? "Windows: not checkable" : rights.ToString());

            var emptySecret = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?> { [SubdlEngine.FieldApiKey] = string.Empty });
            var afterEmpty = SourceSettingsFile.Load(tmp, SubdlEngine.SourceKey, SubdlEngine.Declared);
// SR-20, ST-27
            Check(emptySecret.Ok && !afterEmpty.Has(SubdlEngine.FieldApiKey),
                "SR-20: an explicitly empty secret field deletes the stored value",
                "wasSet=" + afterEmpty.Has(SubdlEngine.FieldApiKey));

            // First store a value again — otherwise the null case tests on an already deleted field.
            _ = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?> { [SubdlEngine.FieldApiKey] = CheckKey });
            var stillSecret = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?> { [SubdlEngine.FieldApiKey] = null });
            var afterNull = SourceSettingsFile.Load(tmp, SubdlEngine.SourceKey, SubdlEngine.Declared);
            Check(stillSecret.Ok && afterNull.Has(SubdlEngine.FieldApiKey),
                "SR-20: null means 'I say nothing about it' — the stored value remains");

// CF-11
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

// CF-15
            var schreibLog = new Rec();
            var withProtocol = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?>
                {
                    ["account"] = "account-even-newer",
                    ["preferSeasonZip"] = "false",
                    [SubdlEngine.FieldApiKey] = CheckKey,
                },
                schreibLog,
                LogLevelMode.Debug);
            var lines = schreibLog.Lines.Select(l => l.Text).ToList();
            var accountLines = lines.Count(z => z.Contains("setting written", StringComparison.Ordinal)
                                                && z.Contains("/account", StringComparison.Ordinal));
            Check(withProtocol.Ok
                  && schreibLog.Lines.All(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Information)
                  && accountLines == 1
                  && lines.All(z => !z.Contains("preferSeasonZip", StringComparison.Ordinal))
                  && lines.All(z => z.StartsWith("[D] ", StringComparison.Ordinal))
                  && lines.All(z => !z.Contains("konto-neu", StringComparison.Ordinal)),
                "CF-15 (A): a write logs exactly the changed fields, at Debug, with old -> new — "
                + "the value of a text field does NOT stand in the line",
                lines.Count + " line(s): " + string.Join(" | ", lines));

            var configBefore = new Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration();
            var configAfter = new Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration
            {
                UploadEnabled = !configBefore.UploadEnabled,
                TmdbApiKey = "geheim-abc-123",
                Password = "kennwort-xyz",
            };
            var configLog = new Rec();
            Jellyfin.Plugin.SubScribe.Configuration.SettingsChangeLog.PluginSettings(configLog, configBefore, configAfter, LogLevelMode.Debug);
            var configLines = configLog.Lines.Select(l => l.Text).ToList();
            Check(configLog.Lines.All(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Information)
                  && configLines.Any(z => z.Contains("UploadEnabled", StringComparison.Ordinal)
                                           && z.Contains("->", StringComparison.Ordinal))
                  && configLines.Any(z => z.Contains("TmdbApiKey", StringComparison.Ordinal)
                                           && z.Contains("set", StringComparison.Ordinal))
                  && configLines.All(z => !z.Contains("geheim-abc-123", StringComparison.Ordinal))
                  && configLines.All(z => !z.Contains("kennwort-xyz", StringComparison.Ordinal))
                  && configLines.All(z => !z.Contains("chars", StringComparison.Ordinal)),
                "CF-15/CF-15 (B): a written plugin setting names every changed property with old -> new — "
                + "strings only as wasSet/empty, without value and without length",
                configLines.Count + " RowText(n): " + string.Join(" | ", configLines.Take(3)));

            var configSecond = new Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration
            {
                UploadEnabled = configAfter.UploadEnabled,
                TmdbApiKey = "geheim-abc-456",
                Password = configAfter.Password,
            };
            var austauschLog = new Rec();
            Jellyfin.Plugin.SubScribe.Configuration.SettingsChangeLog.PluginSettings(austauschLog, configAfter, configSecond, LogLevelMode.Debug);
            var austauschLines = austauschLog.Lines.Select(l => l.Text).ToList();
            Check(austauschLines.Count == 1
                  && austauschLines[0].Contains("TmdbApiKey", StringComparison.Ordinal)
                  && austauschLines[0].Contains("set -> set (new)", StringComparison.Ordinal)
                  && austauschLines.All(z => !z.Contains("geheim-abc-456", StringComparison.Ordinal)),
                "CF-15 (D): a replaced key reads as \"set -> set (new)\" — "
                + "the new value is not in the line",
                austauschLines.Count + " RowText(n): " + string.Join(" | ", austauschLines));

            string pluginSource = File.ReadAllText(Path.Combine(plugin, "Plugin.cs"));
            Check(pluginSource.Contains("public override void UpdateConfiguration(BasePluginConfiguration configuration)", StringComparison.Ordinal)
                  && pluginSource.Contains("SettingsChangeLog.PluginSettings(", StringComparison.Ordinal)
                  && pluginSource.Contains("base.UpdateConfiguration(configuration);", StringComparison.Ordinal),
                "CF-15 (C): the path the page really takes when saving hangs on the hook — "
                + "UpdateConfiguration compares before/after",
                pluginSource.Contains("UpdateConfiguration") ? "Hook vorhanden" : "Hook fehlt");

            // The test bench of this file still expects the account from section C — reset.
            Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?> { ["account"] = "konto-neu" });

            var unknown = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?> { ["erfunden"] = "x" });
            Check(!unknown.Ok && unknown.UnknownFields.Contains("erfunden"),
                "ST-27 (C): an unknown field is rejected instead of storedValue",
                unknown.Error ?? "no reason");

            // ---- D: afterwards the engine reads from its own file, not from the configuration ----
            var afterWrite = SourceRegistry.Build(engineContext, adoptionConfig);
            var subdlAfter = afterWrite.Engine<SubdlEngine>()!; // ST-34: behind the shell
            Check(string.Equals(subdlAfter.Account, "konto-neu", StringComparison.Ordinal)
                  && !subdlAfter.PreferSeasonZip,
                "ST-27 (D): the engine reads account and switch from its FileEntry — the new value applies without restart of the configuration",
                "Account from FileEntry=" + subdlAfter.Account + ", Switch=" + subdlAfter.PreferSeasonZip);

            // ---- B: a broken file hits only its one source ----
            File.WriteAllText(tvstFile, "{ this is not JSON");
            var withBroken = SourceRegistry.Build(engineContext, adoptionConfig);
            var sichtBroken = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(withBroken, tmp);
            var tvstEntry = sichtBroken.Single(e => e.Key == TvstEngine.SourceKey);
            var subdlEntry2 = sichtBroken.Single(e => e.Key == SubdlEngine.SourceKey);
            var msubEntry = sichtBroken.Single(e => e.Key == MsubEngine.SourceKey);
            Check(!tvstEntry.Configured && !string.IsNullOrEmpty(tvstEntry.Hint),
                "ST-27 (B): the broken FileEntry makes EXACTLY THIS SourceInfo not configured — with plain-text hint",
                tvstEntry.Hint ?? "no hint");

            Check(subdlEntry2.Configured && msubEntry.Configured,
                "ST-27 (B): the other sources keep running — they read their own FileList",
                "subdl=" + subdlEntry2.Configured + ", moviesubtitles=" + msubEntry.Configured);

            var tvstSearch = withBroken.ByKey(TvstEngine.SourceKey)!
                .SearchAsync(
                    new SourceSearchRequest { Name = "Pruefung", IsSeries = true, Season = 1, Episode = 1 },
                    CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            Check(tvstSearch.Fault?.Kind == SourceFault.NoSearchBase && tvstSearch.Candidates.Count == 0,
                "ST-27 (B): the unconfigured SourceInfo refuses the search with a reason — instead of guessing and going to the network",
                tvstSearch.Fault?.Kind.ToString() ?? "no error");

            // ---- A: a secret never carries a default ----
            var secretWithDefault = registry.Engines
                .SelectMany(e => e.Fields)
                .Where(f => f.IsSecret && f.Default.Length > 0)
                .Select(f => f.Key)
                .ToList();
            Check(secretWithDefault.Count == 0,
                "ST-27 (A): no secret field carries a default — a secret that nobody entered is empty",
                secretWithDefault.Count == 0 ? "0 secrets with default" : string.Join(", ", secretWithDefault));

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
        // (g) ST-34: diagnostics — truthful level, bundling, four speaking rows, count per source.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(g) ST-34: level, bundling, four operations, counter per source info");

        // (a) Source code: the loud lines are at REAL Debug level (LogDebug), not at
        // Information with a text marker. The location is checked, not the claim.
        string dbFile = File.ReadAllText(Path.Combine(plugin, "Data", "ScribeDbContext.cs"));
        Check(dbFile.Contains("LogUtil.Debug(_logger, \"[Sub Scribe-DB] file upsert", StringComparison.Ordinal),
            "ST-34 (a): the line per record in the store („file upsert\", in prod log „media upsert\") is at LogDebug");

        string trackerFile = File.ReadAllText(Path.Combine(plugin, "Registry", "DownloadSearchTracker.cs"));
        Check(trackerFile.Contains("LogUtil.Debug(_logger, \"[Sub Scribe-DB] search stamp", StringComparison.Ordinal)
              && !trackerFile.Contains("LogUtil.Detail(", StringComparison.Ordinal),
            "ST-34 (a): every search-stamp line is at LogDebug — in the tracker there is no Detail line any more",
            trackerFile.Split("LogUtil.Debug(").Length - 1 + " Debug-Aufrufe, 0 Detail");

        string markersFile = File.ReadAllText(Path.Combine(plugin, "Registry", "ContentHashRegistry.cs"));
        Check(markersFile.Contains("LogUtil.Debug(_logger, \"[Sub Scribe-DB] embed", StringComparison.Ordinal)
              && markersFile.Contains("LogUtil.Debug(_logger, \"[Sub Scribe-DB] sidecar", StringComparison.Ordinal)
              && markersFile.Contains("LogUtil.Debug(_logger, \"[Sub Scribe-DB] subtitles uploaded-complete", StringComparison.Ordinal),
            "ST-34 (a): the marker lines (embed, sidecar, uploaded-complete) are at LogDebug");

        string dlSource = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        Check(dlSource.Contains("LogUtil.Debug(_config.LogMode, _logger, \"[Sub Scribe-D] {Msg}\", msg)", StringComparison.Ordinal),
            "ST-34 (a): the API call/response pairs of the download are at LogDebug");

        string ulSource2 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        Check(ulSource2.Contains("LogUtil.Debug(_config.LogMode, _logger, \"[Sub Scribe] {Msg}\", msg)", StringComparison.Ordinal),
            "ST-34 (a): the same in upload — both directions count and keep silent equally");

        string logFile = File.ReadAllText(Path.Combine(plugin, "Pipeline", "LogUtil.cs"));
        Check(logFile.Contains("logger?.LogDebug(DebugTag + message, args)", StringComparison.Ordinal)
              && logFile.Contains("if (mode >= LogLevelMode.Debug)", StringComparison.Ordinal),
            "ST-34 (a): LogUtil.Debug writes with LogDebug and keeps the log-mode switch — the TEXT stays the same");

        // (b) The four operations speak: one line per operation, measured with a collecting logger.
        var call = new Rec();
        string tmpQ = Path.Combine(Path.GetTempPath(), "sources-fm684-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpQ);
        try
        {
            var qContext = new SourceEngineContext(
                new HttpClient(), call, TimeProvider.System, DataFolder: tmpQ);

            // A key is in the file (so that "no secret value in any line" is measurable), but
            // NO job goes to the network: every request below ends before the first call at the boundary.
            // LogMode DEBUG: the job lines are bulk lines and only appear then — on Normal
            // it stays with the visible error lines, exactly as the switch promises.
            var qConfig = new PluginConfiguration
            {
                ApiKey = CheckKey,
                LogMode = Jellyfin.Plugin.SubScribe.Configuration.LogLevelMode.Debug,
            };
            var qRegistry = SourceRegistry.Build(qContext, qConfig);
            var source = qRegistry.ByKey(SubdlEngine.SourceKey)!;

            SourceTraffic.BeginRun(SourceTraffic.KnownKeys);

            // Two searches without id: the source searches by ids, so each ends as "no search basis"
            // — without a single network access.
            var searchA = source.SearchAsync(
                new SourceSearchRequest { Name = "Pruefung", IsSeries = true, Season = 1, Episode = 1 },
                CancellationToken.None).GetAwaiter().GetResult();
            var searchB = source.SearchAsync(
                new SourceSearchRequest { Name = "Pruefung", IsSeries = true, Season = 1, Episode = 1 },
                CancellationToken.None).GetAwaiter().GetResult();

            // (d) The counters count up: two searches → two fetches, two operations, two failures.
            var afterTwo = SourceTraffic.For(SubdlEngine.SourceKey).Snapshot();
            Check(afterTwo.Requests == 2 && afterTwo.Tasks == 2 && afterTwo.NoSearchBase == 2 && afterTwo.Errors == 2,
                "ST-34 (d): Search 2× counts two calls, two tasks and two failures (no search basis)",
                "calls=" + afterTwo.Requests + ", tasks=" + afterTwo.Tasks
                + ", no search basis=" + afterTwo.NoSearchBase + ", errors=" + afterTwo.Errors);

            var hole = source.FetchAsync(new SourceFetchRequest(string.Empty), CancellationToken.None)
                .GetAwaiter().GetResult();
            var send = source.SendAsync(
                new SourceSendRequest { FileName = "x.srt", Language = "DEU" }, CancellationToken.None)
                .GetAwaiter().GetResult();
            var report = source.ReportAsync(
                new SourceReportRequest(string.Empty, SourceReportKind.Missing, "Pruefung"),
                CancellationToken.None).GetAwaiter().GetResult();

            bool RowText(string request) => call.Lines.Any(l => l.Text.Contains("[Sub Scribe-Q]", StringComparison.Ordinal)
                && l.Text.Contains(" " + request + " —", StringComparison.Ordinal));
            Check(RowText("Search") && searchA.Fault?.Kind == SourceFault.NoSearchBase
                  && searchB.Fault?.Kind == SourceFault.NoSearchBase,
                "ST-34 (b): the Search task writes one line with source, ids, languages, HI and result",
                call.Lines.FirstOrDefault(l => l.Text.Contains(" Search —", StringComparison.Ordinal)).Text);
            Check(RowText("Fetch") && hole.Fault?.Kind == SourceFault.NotFound,
                "ST-34 (b): the Fetch task writes one line with handle, episode, member, size and duration",
                call.Lines.FirstOrDefault(l => l.Text.Contains(" Fetch —", StringComparison.Ordinal)).Text);
            Check(RowText("Send") && send.Outcome == SourceOutcome.Rejected,
                "ST-34 (b): the Send task writes one line with scope, language, HI, target and outcome",
                call.Lines.FirstOrDefault(l => l.Text.Contains(" Send —", StringComparison.Ordinal)).Text);
            Check(RowText("Report") && report.Outcome == SourceOutcome.Failed,
                "ST-34 (b): the Report task writes one line with entry, kind and outcome",
                call.Lines.FirstOrDefault(l => l.Text.Contains(" Report —", StringComparison.Ordinal)).Text);

            Check(call.Lines.Any(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Debug
                      && l.Text.StartsWith("[D] ", StringComparison.Ordinal)),
                "ST-34 (b): the task line is a REAL Debug line (LogDebug) and still carries the [D] marker",
                call.Lines.Count(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Debug) + " Debug line(s) collected");

            Check(call.Lines.Any(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                      && l.Text.Contains("no search basis", StringComparison.Ordinal))
                  && call.Lines.Any(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                      && l.Text.Contains("field rejected", StringComparison.Ordinal)),
                "ST-34 (b): \"no search basis\" and \"field rejected\" stand visibly on WRN — not only as counters");

            // (4) The endpoint returns the counters, and they live in memory (no store, no derivation).
            var entry = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(qRegistry, tmpQ)
                .Single(e => e.Key == SubdlEngine.SourceKey);
            Check(entry.Counters.Requests == 5 && entry.Counters.Tasks == 5
                  && entry.Counters.Errors >= 3 && entry.Counters.LastFailureUtc is not null,
                "ST-34 (4): the endpoint Plugins/SubdlSync/Sources names calls, tasks, failures and the last error per source",
                "calls=" + entry.Counters.Requests + ", tasks=" + entry.Counters.Tasks
                + ", errors=" + entry.Counters.Errors
                + ", reason=" + (entry.Counters.LastFailureReason ?? "-"));

            // (2) The summary line: one line per source, on Normal, with calls, pages, errors, duration.
            SourceTraffic.WriteSummary(call, new[] { SubdlEngine.SourceKey });
            string sum = call.Lines.Last(l => l.Text.Contains("calls", StringComparison.Ordinal)).Text;
            Check(sum.StartsWith("[N] SubDL.com: 5 calls, 0 pages, 4 errors, ", StringComparison.Ordinal)
                  && sum.Contains(" s", StringComparison.Ordinal)
                  && sum.Contains("(5 tasks)", StringComparison.Ordinal),
                "ST-34 (2): the summary line names calls, pages, errors and duration per source — in ONE line",
                sum);

            // (3) An unreadable settings file is no longer silent: one line and one counter.
            File.WriteAllText(SourceSettingsFile.PathIn(tmpQ, SubdlEngine.SourceKey), "{ this is not JSON");
            var afterBroken = SourceRegistry.Build(qContext, qConfig);
            var broken = SourceTraffic.For(SubdlEngine.SourceKey).Snapshot();
            Check(call.Lines.Any(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                      && l.Text.Contains("sources/subdl", StringComparison.Ordinal)
                      && l.Text.Contains("not configured", StringComparison.Ordinal))
                  && broken.ConfigFailed == 1,
                "ST-34 (3): an unreadable settings file creates a log line AND a counter",
                "ConfigFailed=" + broken.ConfigFailed);
            Check(SourceTraffic.For(TvstEngine.SourceKey).Snapshot().ConfigFailed == 0
                  && SourceTraffic.For(MsubEngine.SourceKey).Snapshot().ConfigFailed == 0,
                "ST-34 (3): the broken FileEntry hits only its one SourceInfo — the others count nothing",
                "tvst=" + SourceTraffic.For(TvstEngine.SourceKey).Snapshot().ConfigFailed
                + ", msub=" + SourceTraffic.For(MsubEngine.SourceKey).Snapshot().ConfigFailed);
            GC.KeepAlive(afterBroken);

            // (5) No secret value in any line — the key is in the file, no line carries it.
            var leaks = call.Lines
                .Where(l => l.Text.Contains(CheckKey, StringComparison.Ordinal))
                .Select(l => l.Text)
                .ToList();
            Check(leaks.Count == 0,
                "ST-34 (5): none of the collected lines contains the test key — neither in plain text nor in a derivation",
                call.Lines.Count + " line(s) checked, 0 with key");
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
        var afterAnswer = SourceTraffic.For(SubdlEngine.SourceKey).Snapshot();
        Check(afterAnswer.Requests == 1 && afterAnswer.Pages == 1 && afterAnswer.LastSuccessUtc is not null,
            "ST-34 (2): the live channel counts one call per request and one page per 2xx answer with timestamp",
            "calls=" + afterAnswer.Requests + ", pages=" + afterAnswer.Pages);

        SourceTraffic.NoteTrace("API response GET https://api.subdl.com/subtitles → 429");
        var afterBrake = SourceTraffic.For(SubdlEngine.SourceKey).Snapshot();
        Check(afterBrake.RateLimited == 1 && afterBrake.Errors == 1
              && (afterBrake.LastFailureReason ?? string.Empty).Contains("429", StringComparison.Ordinal),
            "ST-34 (4): a brake (429) counts as its own failure with timestamp and reason",
            "RateLimited=" + afterBrake.RateLimited + ", reason=" + (afterBrake.LastFailureReason ?? "-"));

        // -----------------------------------------------------------------------------------------
        // (h) ST-35: ONE outcome for Send and Report — four values, not two statements.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(h) ST-35: one outcome for Send and Report");

        // (a) Four values, in this order — counted, not claimed.
        var outputs = Enum.GetNames<SourceOutcome>();
        Check(outputs.SequenceEqual(new[] { "Accepted", "Rejected", "Busy", "Failed" }),
            "ST-35 (a): SourceOutcome has exactly four values — Accepted, Rejected, Busy, Failed, in this order",
            outputs.Length + ": " + string.Join(", ", outputs));

        // (b) The old identifiers are gone: the two types from the contract and the two verdict names
        // in the Sources/ source code.
        // Lookup by name instead of Assembly.GetTypes(): the suite does not load the MVC assemblies, and
        // ein Rundgang ueber ALLE Typen wuerde daran scheitern (ReflectionTypeLoadException).
        var oldTypes = new[] { "SourceSendStatus", "SourceReportStatus" }
            .Where(n => typeof(ISourceEngine).Assembly
                .GetType("Jellyfin.Plugin.SubScribe.Sources." + n, throwOnError: false) is not null)
            .ToList();
        Check(oldTypes.Count == 0,
            "ST-35 (b): SourceSendStatus and SourceReportStatus no longer exist (in the assembly searched, not in the comment)",
            oldTypes.Count == 0 ? "0 of 2 types found" : "still there: " + string.Join(", ", oldTypes));

        // "Failed" has been a value of the NEW outcome since ST-35 and is therefore allowed; the two
        // abolished verdict names are not.
        var oldNames = new[] { "NoVerdict", "Deferred" };
        var oldHit = Directory.GetFiles(sourcesDir, "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => oldNames.SelectMany(n => MatchLines(f, n)))
            .ToList();
        Check(oldHit.Count == 0,
            "ST-35 (b): NoVerdict and Deferred no longer occur in the Sources/ source code",
            oldHit.Count == 0
                ? "0 hits in " + Directory.GetFiles(sourcesDir, "*.cs", SearchOption.AllDirectories).Length + " file(s)"
                : string.Join(" | ", oldHit.Take(4)));

        // The fixtures are the ANSWERS of the clients, not the network: every case below is an
        // answer as the source gives it today — 429, login, "already there", "thank", "not uploadable".
        TimeProvider clockWatch = TimeProvider.System;
        DateTime now = clockWatch.GetUtcNow().UtcDateTime;

        // (c) A brake is "busy" — with wait time, and explicitly NOT "failed".
        var brakeReason = SubdlEngine.Translate(
            UploadResult.NoVerdict("rate-limited", busy: true), now.AddSeconds(90), clockWatch);
        Check(brakeReason.Outcome == SourceOutcome.Busy && brakeReason.RetryAfterSeconds > 0,
            "ST-35 (c): a 429 response yields Busy with RetryAfterSeconds > 0 — not Failed",
            "outcome=" + brakeReason.Outcome + ", wait=" + (brakeReason.RetryAfterSeconds?.ToString() ?? "null"));
        Check(brakeReason.Outcome != SourceOutcome.Failed,
            "ST-35 (c): the same 429 is explicitly not booked as a failure",
            brakeReason.Outcome.ToString());

        // The second source names no wait time on 429 — then none stands at the outcome.
        var brakeWithoutTime = TvstEngine.Translate(
            new TvSubtitlesUploadResult(true, 429, "Too many requests", 120, "pruefung"));
        Check(brakeWithoutTime.Outcome == SourceOutcome.Busy && brakeWithoutTime.RetryAfterSeconds is null,
            "ST-35 (c): a 429 without named wait time is Busy with RetryAfterSeconds = null (nothing is guessed)",
            brakeWithoutTime.Outcome + "/" + (brakeWithoutTime.RetryAfterSeconds?.ToString() ?? "null"));

        // (d) Login is a failure — for both side adapters.
        var loginTvst = TvstEngine.Translate(
            new TvSubtitlesUploadResult(true, 401, "Login required", 120, "pruefung"));
        var loginMsub = MsubEngine.Translate(
            new MovieSubtitlesUploadResult(true, 403, "Forbidden", 120, "pruefung"));
        Check(loginTvst.Outcome == SourceOutcome.Failed && loginMsub.Outcome == SourceOutcome.Failed,
            "ST-35 (d): a login response (401/403) yields Failed — for both adapters",
            "tvst=" + loginTvst.Outcome + ", msub=" + loginMsub.Outcome);

        // (e) A rejection carries the source text as reason — verbatim, not in our translation.
        var duplicate = SubdlEngine.Translate(
            UploadResult.Skipped("duplicate-content", "Duplicate upload: identical file already published"),
            now.AddSeconds(90), clockWatch);
        Check(duplicate.Outcome == SourceOutcome.Rejected
              && string.Equals(duplicate.Reason, "Duplicate upload: identical file already published", StringComparison.Ordinal),
            "ST-35 (e): „duplicate … already published“ yields Rejected with the source text as reason",
            duplicate.Outcome + ": " + (duplicate.Reason ?? "-"));

        var alreadyPresent = SubdlEngine.Translate(UploadResult.Skipped("already-uploaded"), now.AddSeconds(90), clockWatch);
        Check(alreadyPresent.Outcome == SourceOutcome.Rejected
              && string.Equals(alreadyPresent.Reason, "already-uploaded", StringComparison.Ordinal),
            "ST-35 (e): „already-uploaded“ yields Rejected with the source text as reason",
            alreadyPresent.Outcome + ": " + (alreadyPresent.Reason ?? "-"));

        var seasonLimit = TvstEngine.Translate(
            new TvSubtitlesUploadResult(true, 200, "season must be 1..22", 120, "pruefung"));
        Check(seasonLimit.Outcome == SourceOutcome.Rejected
              && string.Equals(seasonLimit.Reason, "season must be 1..22", StringComparison.Ordinal),
            "ST-35 (e): „season must be 1..22“ yields Rejected with the source text as reason",
            seasonLimit.Outcome + ": " + (seasonLimit.Reason ?? "-"));

        var filmReject = MsubEngine.Translate(
            new MovieSubtitlesUploadResult(true, 200, "Movie could not be uploaded", 120, "check"));
        Check(filmReject.Outcome == SourceOutcome.Rejected
              && string.Equals(filmReject.Reason, "Movie could not be uploaded", StringComparison.Ordinal),
            "ST-35 (e): „Movie cannot be uploaded“ yields Rejected with the source text as reason",
            filmReject.Outcome + ": " + (filmReject.Reason ?? "-"));

        var noneAtAllCookies = TvstEngine.Translate(
            new TvSubtitlesUploadResult(true, 200, "Your request could not be served (cookies disabled)", 171, "pruefung"));
        Check(noneAtAllCookies.Outcome == SourceOutcome.Rejected
              && (noneAtAllCookies.Reason ?? string.Empty).Contains("could not be served", StringComparison.Ordinal),
            "ST-35 (e): „could not be served … cookies disabled“ yields Rejected with the source text as reason",
            noneAtAllCookies.Outcome + ": " + (noneAtAllCookies.Reason ?? "-"));

        // (f) An acceptance is "accepted" — the client response to "success/status: true", the page
        // with "thank", the movie page with "Thank you".
        var acceptedSubdl = SubdlEngine.Translate(UploadResult.Success("4711"), now.AddSeconds(90), clockWatch);
        var acceptedTvst = TvstEngine.Translate(
            new TvSubtitlesUploadResult(true, 200, "Thank you for your upload", 120, "pruefung"));
        var acceptedMsub = MsubEngine.Translate(
            new MovieSubtitlesUploadResult(true, 200, "Thank you", 120, "pruefung"));
        Check(acceptedSubdl.Outcome == SourceOutcome.Accepted
              && string.Equals(acceptedSubdl.SubmissionId, "4711", StringComparison.Ordinal),
            "ST-35 (f): the SubDL client acceptance (\"success/status: true\") yields Accepted including submission id",
            acceptedSubdl.Outcome + "/" + (acceptedSubdl.SubmissionId ?? "-"));
        Check(acceptedTvst.Outcome == SourceOutcome.Accepted && acceptedMsub.Outcome == SourceOutcome.Accepted,
            "ST-35 (f): \"thank\" on the page yields Accepted — for tvsubtitles and for moviesubtitles",
            "tvst=" + acceptedTvst.Outcome + ", msub=" + acceptedMsub.Outcome);

        // (g) Send and Report carry the same outcome type — counted, not claimed.
        Type? sendTyp = typeof(SourceSendAnswer).GetProperty("Outcome")?.PropertyType;
        Type? reportTyp = typeof(SourceReportAnswer).GetProperty("Outcome")?.PropertyType;
        var ausgangstypen = new[] { sendTyp, reportTyp }.Where(t => t is not null).Distinct().ToList();
        Check(sendTyp is not null && sendTyp == reportTyp && ausgangstypen.Count == 1,
            "ST-35 (g): Send and Report carry the same outcome type — ONE type for both directions",
            "Senden=" + (sendTyp?.Name ?? "?") + ", Melden=" + (reportTyp?.Name ?? "?")
            + ", verschiedene Typen=" + ausgangstypen.Count);

        // (h) The wait time is at the OUTCOME — and no error field hangs on Send/Report any more.
        var waitSend = typeof(SourceSendAnswer).GetProperty("RetryAfterSeconds");
        var waitReport = typeof(SourceReportAnswer).GetProperty("RetryAfterSeconds");
        bool noneFehlerfeld = typeof(SourceSendAnswer).GetProperties().All(p => p.PropertyType != typeof(SourceFaultInfo))
            && typeof(SourceReportAnswer).GetProperties().All(p => p.PropertyType != typeof(SourceFaultInfo));
        Check(waitSend?.PropertyType == typeof(int?) && waitReport?.PropertyType == typeof(int?) && noneFehlerfeld,
            "ST-35 (h): RetryAfterSeconds is at the outcome (int?) — and neither answer still carries an error field",
            "Senden=" + (waitSend?.PropertyType.Name ?? "fehlt") + ", Melden=" + (waitReport?.PropertyType.Name ?? "fehlt")
            + ", Fehlerfeld=" + !noneFehlerfeld);

        Check(typeof(SourceSearchAnswer).GetProperty("Fault") is not null
              && typeof(SourceFetchAnswer).GetProperty("Fault") is not null,
            "ST-35 (h): Search and Fetch keep their error path — the outcome does not replace it");

        // A brake counts as its OWN counter, separate from errors, and the lines name it.
        var brakes = new Rec();
        var rigid = new RigidSource(SourceSendAnswer.Busy(30, "HTTP 429"), SourceReportAnswer.Busy(45, "HTTP 429"));
        var auditedEngine = new AuditedSourceEngine(rigid, brakes, Jellyfin.Plugin.SubScribe.Configuration.LogLevelMode.Debug);
        SourceTraffic.BeginRun(new[] { RigidSource.Key });

        var broadcast = auditedEngine.SendAsync(
            new SourceSendRequest { FileName = "x.srt", Language = "DEU", Bytes = new byte[] { 1, 2, 3 } },
            CancellationToken.None).GetAwaiter().GetResult();
        var message = auditedEngine.ReportAsync(
            new SourceReportRequest("4711", SourceReportKind.Missing, "Pruefung"), CancellationToken.None)
            .GetAwaiter().GetResult();
        var afterBrakes = SourceTraffic.For(RigidSource.Key).Snapshot();

        Check(broadcast.Outcome == SourceOutcome.Busy && afterBrakes.Busy == 2 && afterBrakes.Errors == 0,
            "ST-35 (4): \"busy\" counts as its own counter — Send and Report in the same bucket, NO failure",
            "Busy=" + afterBrakes.Busy + ", errors=" + afterBrakes.Errors + ", last wait="
            + (afterBrakes.LastBusySeconds?.ToString() ?? "null"));

        Check(brakes.Lines.Any(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                  && l.Text.Contains("busy", StringComparison.Ordinal)
                  && l.Text.Contains("30 s", StringComparison.Ordinal))
              && brakes.Lines.Any(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Debug
                  && l.Text.Contains("→ busy (30 s)", StringComparison.Ordinal)),
            "ST-35 (4): the WRN line and the task line name the new outcome WITH wait time",
            brakes.Lines.FirstOrDefault(l => l.Text.Contains("busy", StringComparison.Ordinal)).Text);

        SourceTraffic.WriteSummary(brakes, new[] { RigidSource.Key });
        string bremsLine = brakes.Lines.Last(l => l.Text.Contains("calls", StringComparison.Ordinal)).Text;
        Check(bremsLine.Contains("2 busy", StringComparison.Ordinal)
              && bremsLine.Contains("45 s last", StringComparison.Ordinal),
            "ST-35 (4): the summary line names \"busy\" as its own item with the named wait time",
            bremsLine);

        Check(message.Outcome == SourceOutcome.Busy,
            "ST-35 (g): Report delivers the same outcome as Send — Busy means \"try again later\" here too",
            message.Outcome.ToString());


        // -----------------------------------------------------------------------------------------
        // (f) ST-26: Search and Fetch — old path vs. new path (own method, it needs await).
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(f) ST-26: old path (direct client) vs. new path (via the operation)");
        CompareAsync(root).GetAwaiter().GetResult();

        // -----------------------------------------------------------------------------------------
        // (h) ST-28: the direction switches are in the source's file.
        //
        Console.WriteLine();
        Console.WriteLine("(h) ST-28: uploadEnabled / downloadEnabled in the SourceInfo's FileEntry");
        Directions(root);

        // -----------------------------------------------------------------------------------------
        // (i) SR-12: the SECOND, narrow contract — account maintenance of the source.
        //
        Console.WriteLine();
        Console.WriteLine("(i) SR-12: account maintenance as second, narrow contract");
        Care(root, plugin);

        Console.WriteLine();
        Console.WriteLine("(j) SR-13: self-disclosure as third, narrow contract");
        SelfReport(root, plugin);

        Console.WriteLine();
        Console.WriteLine("(k) SR-01/SR-12/SR-13: the coordinator no longer names any SourceInfo");
        Coordinator(root, plugin);

        Console.WriteLine();
        Console.WriteLine("(l) SR-14: title creation is in the Send operation");
        TitleAnlage(root, plugin);

        // -----------------------------------------------------------------------------------------
        // (n) CF-15: the eye on the secret field.
        //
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
        FourthSourceInRun(root, plugin);

        // -----------------------------------------------------------------------------------------
        // (q) SR-18: fetch uses the HANDLE of the search, never the address of the candidate.
        //     Cause: OpenSubtitles put the sentence id in the address field, the run emitted it as
        //     file id and got a foreign movie (8077308 -> 647 cues, Croatian,
        //     instead of the requested 1861 cues German).
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(q) handle instead of address on fetch (SR-18)");

        string candidateFile = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeApiClient.cs"));
        Check(candidateFile.Contains("public string Handle { get; set; }", StringComparison.Ordinal),
            "SR-18: the candidate carries its handle separate from the address");
        Check(candidateFile.Contains("public int Season { get; set; }", StringComparison.Ordinal)
              && candidateFile.Contains("public int Episode { get; set; }", StringComparison.Ordinal),
            "SR-18: season and episode were not lost when the handle was added");

        string runFile = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        Check(runFile.Contains("Handle = c.Handle ?? string.Empty,", StringComparison.Ordinal),
            "SR-18: the main-search candidate gets the SourceInfo's handle");
        // SR-29: there is ONE fetch site; it takes the candidate's handle and falls back
        // to the entry id only if none is there.
        Check(runFile.Contains("string? griff = cand.Handle;", StringComparison.Ordinal)
              && runFile.Contains("griff = \"n:\" + cand.NId;", StringComparison.Ordinal),
            "SR-18: fetch takes the handle, the entry id only as fallback");
        Check(runFile.Contains("string.IsNullOrEmpty(hit.Handle) ? hit.Url : hit.Handle", StringComparison.Ordinal),
            "SR-18: the additional-source fetch takes the handle, the address only as fallback");
        Check(runFile.Contains("string.IsNullOrEmpty(cand.Handle) ? \"u:\" + cand.Url : cand.Handle", StringComparison.Ordinal),
            "SR-18: the container member is fetched via the handle");
        Check(!runFile.Contains("handle ?? \"n:\" + nId", StringComparison.Ordinal),
            "SR-18: the old form n: only arises as fallback, never as priority over the handle");
        Check(!runFile.Contains("new Sources.SourceFetchRequest(cand.Url)", StringComparison.Ordinal)
              && !runFile.Contains("new Sources.SourceFetchRequest(hit.Url)", StringComparison.Ordinal),
            "SR-18: no fetch site emits the address unchecked as handle");

        string osFile = File.ReadAllText(Path.Combine(sourcesDir, "Os", "OsEngine.cs"));
        Check(!osFile.Contains("Address = t.SrtId,", StringComparison.Ordinal),
            "SR-18: OpenSubtitles no longer puts the sentence id in the address field");
        Check(osFile.Contains("opensubtitles.com/en/subtitles/", StringComparison.Ordinal),
            "SR-18: the address is the entry's page");

        // -----------------------------------------------------------------------------------------
        // (r) SR-19: framerate conversion is a CAPABILITY of the source, not a special path in the run.
        //     Measured on OpenSubtitles.com: a subtitle with 25 fps, fetched with in_fps=25/out_fps=23.976,
        //     is stretched by 25/23.976 (last timestamp 01:21:05,869 -> 01:24:33,687 at
        //     same cue count 1103).
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(r) framerate conversion as a capability (SR-19)");

        string contract = File.ReadAllText(Path.Combine(sourcesDir, "SourceContract.cs"));
        Check(contract.Contains("public bool CanConvertFramerate { get; init; }", StringComparison.Ordinal),
            "SR-19: framerate conversion is a capability of the SourceInfo");
        Check(contract.Contains("public double InFps { get; init; }", StringComparison.Ordinal)
              && contract.Contains("public double OutFps { get; init; }", StringComparison.Ordinal),
            "SR-19: the fetch request carries both frame rates");
        Check(osFile.Contains("CanConvertFramerate = true,", StringComparison.Ordinal),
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

        Check(runFile.Contains("candCaps?.CanConvertFramerate == true", StringComparison.Ordinal),
            "SR-19: the preliminary check decides on the capability, not the source name");
        Check(runFile.Contains("— FPS convert {Release}", StringComparison.Ordinal),
            "SR-19: the conversion is in the log");
        int guessPlaces = 0;
        for (int i = runFile.IndexOf("InFps = cand.ConvertFromFps,", StringComparison.Ordinal);
             i >= 0;
             i = runFile.IndexOf("InFps = cand.ConvertFromFps,", i + 1, StringComparison.Ordinal))
        {
            guessPlaces++;
        }

        // SR-29: one fetch site instead of two — it must carry the rates.
        Check(guessPlaces >= 1,
            "SR-19: the candidate fetch passes the rates langs");
        Check(osFile.Contains("DownloadAsync(fileId, request.InFps, request.OutFps, ct)", StringComparison.Ordinal),
            "SR-19: the engine passes the rates through to the client");

// SR-22
        Console.WriteLine();
// SR-40
        Console.WriteLine();
// SR-30
        Console.WriteLine();
// SR-41
        Console.WriteLine();
// SR-34, SR-41
        Console.WriteLine();
        Console.WriteLine("(w) exhausted quota is a skip, subsource packs are in the cache");

        string fetch844 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        Check(!fetch844.Contains("SkippedByQuota", StringComparison.Ordinal)
              && fetch844.Contains("summary.SkippedItems++;", StringComparison.Ordinal),
            "SR-41: the skip counts into the existing skip pool, without its own counter");
        Check(fetch844.Contains("download skip {Release}", StringComparison.Ordinal),
            "SR-41: the line is called \"download skip\", not \"download reject\"");
        Check(fetch844.Contains("if (dl.Skipped || dl.NoRequest)", StringComparison.Ordinal),
            "SR-41: every path WITHOUT fetch is a skip, not only the quota block");
        int skipBlock = fetch844.IndexOf("if (dl.Skipped || dl.NoRequest)", StringComparison.Ordinal);
        int skipEnd = skipBlock < 0 ? -1 : fetch844.IndexOf("continue;", skipBlock, StringComparison.Ordinal);
        Check(skipBlock > 0 && skipEnd > skipBlock
              && !fetch844[skipBlock..skipEnd].Contains("RememberAndReportAsync", StringComparison.Ordinal)
              && !fetch844[skipBlock..skipEnd].Contains("RejectedCandidates", StringComparison.Ordinal),
            "SR-41: a skip writes no verdict and does not increase any reject counter");

        string contract844 = File.ReadAllText(Path.Combine(sourcesDir, "SourceContract.cs"));
        Check(contract844.Contains("QuotaSpent", StringComparison.Ordinal)
              && File.ReadAllText(Path.Combine(plugin, "Api", "DownloadOutcome.cs")).Contains("public bool Skipped", StringComparison.Ordinal),
            "SR-41: contract and result know the reason \"quota exhausted\" and the skip flag");

        Console.WriteLine("(z) no system message appears in full length in the traffic light (SR-43)");
        string statusSource = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeStatusController.cs"));
        Check(statusSource.Contains("Message = Short(lightState.Message)", StringComparison.Ordinal),
            "SR-43: the engine message passes through the short form");
        Check(statusSource.Contains("Message = Short(ex.Message)", StringComparison.Ordinal),
            "SR-43: the exception message passes through the short form");
        Check(statusSource.Contains("return \"TLS error\";", StringComparison.Ordinal)
              && statusSource.Contains("return \"timeout\";", StringComparison.Ordinal),
            "SR-43: TLS and time errors have one word each");
        Check(!statusSource.Contains("Message = ex.Message", StringComparison.Ordinal)
              && !statusSource.Contains("Message = lightState.Message", StringComparison.Ordinal),
            "SR-43: no path writes the full system message into the traffic light");

// SR-47
        Console.WriteLine("(z2) one slow source light does not turn the whole traffic light red (SR-47)");
        // LG-20: the flow starts one task per source; the combined answer collects them with
        // Task.WhenAll. Both paths ask in parallel — neither waits for the sources one after another.
        Check(statusSource.Contains("Task.WhenAll(queries)", StringComparison.Ordinal)
              && statusSource.Contains("runningTasks.Add(Task.Run(async () =>", StringComparison.Ordinal),
            "SR-47: the sources are asked in parallel, not one after another");
        Check(statusSource.Contains("own.CancelAfter(source.StatusTimeout)", StringComparison.Ordinal)
              && statusSource.Contains("catch (OperationCanceledException) when (ct.IsCancellationRequested)", StringComparison.Ordinal),
            "SR-47: every SourceInfo has its own timeout, only a real caller cancellation propagates further");

// SR-44
        Console.WriteLine("(w2) a changed order appears with its value in the log (SR-44)");
        {
            string protocol = File.ReadAllText(Path.Combine(plugin, "Configuration", "SettingsChangeLog.cs"));
            Check(protocol.Contains("ValueVisible", StringComparison.Ordinal),
                "SR-44: the value-visible settings are in a list");
            Check(protocol.Contains("\"SourceOrderList\"", StringComparison.Ordinal)
                  && protocol.Contains("Display(string name, object? value)", StringComparison.Ordinal),
                "SR-44: the order appears with its value in the log");
            Check(protocol.Contains("Display(property.Name, previous)", StringComparison.Ordinal),
                "SR-44: the display knows the property name");
        }

        Console.WriteLine("(y) every pack-capable SourceInfo stores its containers in the cache (SR-34)");

// SR-34
        var packSources = new List<string>();
        foreach (var file in Directory.GetFiles(sourcesDir, "*Engine.cs", SearchOption.AllDirectories))
        {
            string source = File.ReadAllText(file);
            if (!source.Contains("CanOfferSeasonPacks = true", StringComparison.Ordinal)) continue;
            string name = Path.GetFileNameWithoutExtension(file);
            // SR-29: a second path ("main path" via a capability) no longer exists —
            // EVERY pack-capable source names the archive cache itself.
            bool ownStore = source.Contains("ArchiveCache", StringComparison.Ordinal);
            packSources.Add(ownStore ? name : name + " (OHNE)");
            Check(ownStore,
                "SR-34/SR-29: " + name + " offers containers and uses the shared cache",
                "no cache in the source code");
        }
        Check(packSources.Count >= 3, "SR-34: the pack-capable sources are countedItems (" + packSources.Count + ")");
        Check(!packSources.Any(x => x.EndsWith("(OHNE)", StringComparison.Ordinal)),
            "SR-34: no pack-capable SourceInfo without a cache — " + string.Join(", ", packSources));
        string storeSource = File.ReadAllText(Path.Combine(plugin, "Api", "ArchiveDiskCache.cs"));
// LG-09
        Check(storeSource.Contains("LogUtil.Detail(_mode, _logger, \"[Sub Scribe-Cache] read hit", StringComparison.Ordinal)
              && storeSource.Contains("LogUtil.Detail(_mode, _logger, \"[Sub Scribe-Cache] write", StringComparison.Ordinal)
              && storeSource.Contains("(LG-09)", StringComparison.Ordinal),
            "SR-34/LG-09: the cache reports read hits and writes — one line per access, at Debug");

        Console.WriteLine("(x) a SourceInfo without a fetch quota is not even searched (SR-41)");

        int beforeSearch = fetch844.IndexOf("SR-41", StringComparison.Ordinal);
        int firstSearch = fetch844.IndexOf("ForeignCandidatesAsync(", StringComparison.Ordinal);
        Check(beforeSearch > 0 && firstSearch > beforeSearch,
            "SR-41: the quota question stands BEFORE the search of the additional source");
        Check(fetch844.Contains("_sources.QuotaAsync(key, forDownload: true", StringComparison.Ordinal)
              && fetch844.Contains("_fetchQuotaRead.Add(key)", StringComparison.Ordinal),
            "SR-41: the FETCH quota is asked, once per run");
        Check(fetch844.Contains("source not asked this run (SR-41)", StringComparison.Ordinal)
              && fetch844.Contains("MarkSourceDead(key);", StringComparison.Ordinal),
            "SR-41: an exhausted SourceInfo drops out of the chain with its own line");
        Check(!fetch844.Contains("Subsource", StringComparison.Ordinal) || !fetch844.Contains("fetchQuota.State is Sources.SourceQuotaState.Spent or Sources.SourceQuotaState.Paused && sourceFile ==", StringComparison.Ordinal),
            "SR-41: no source-specific exception — the special loophole lies in the SourceInfo's report");

        string ss845 = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceEngine.cs"));
        Check(ss845.Contains("context.ArchiveCache", StringComparison.Ordinal)
              && ss845.Contains("_store.TryGetBody(storeKey", StringComparison.Ordinal)
              && ss845.Contains("_store?.PutBody(storeKey", StringComparison.Ordinal),
            "SR-34/SR-34: the fifth SourceInfo puts EVERYTHING into the shared cache (even a single SRT) and reads it first");
        Check(!ss845.Contains("IsContainer(zip))\n                {", StringComparison.Ordinal),
            "SR-34: the old limit (only one archive is stored) has fallen — the key names the entry, not the page");
        Check(contract844.Contains("public bool ServedFromCache", StringComparison.Ordinal),
            "SR-34: the answerValue says whether the bytes came from the cache");

// SR-34
        string os980 = File.ReadAllText(Path.Combine(sourcesDir, "Os", "OsEngine.cs"));
        Check(os980.Contains("cacheStore.TryGetBody(cacheKey", StringComparison.Ordinal)
              && os980.Contains("ArchiveCache?.PutBody(cacheKey", StringComparison.Ordinal),
            "SR-34: opensubtitles reads the cache and stores every body");
        Check(os980.IndexOf("cacheStore.TryGetBody(cacheKey", StringComparison.Ordinal)
              < os980.IndexOf("DownloadAsync(fileId", StringComparison.Ordinal),
            "SR-34: the question stands BEFORE the fetch — otherwise the hit would be a paid line");
        string msub980 = File.ReadAllText(Path.Combine(sourcesDir, "Msub", "MsubEngine.cs"));
        Check(msub980.Contains("cacheStore.TryGetBody(cacheKey", StringComparison.Ordinal)
              && msub980.Contains("ArchiveCache?.PutBody(cacheKey", StringComparison.Ordinal)
              && msub980.IndexOf("cacheStore.TryGetBody(cacheKey", StringComparison.Ordinal)
                 < msub980.IndexOf("_target.FetchAsync(", StringComparison.Ordinal),
            "SR-34: moviesubtitles also asks the cache first and stores afterwards");
        string sf980 = File.ReadAllText(Path.Combine(sourcesDir, "Subf2m", "Subf2mEngine.cs"));
        Check(sf980.Contains("PutBody(cacheKey", StringComparison.Ordinal)
              && !sf980.Contains("inZipCount > 1 && _context.ArchiveCache", StringComparison.Ordinal),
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
        Check(yts1120.Contains("cacheStore.TryGetBody(cacheKey", StringComparison.Ordinal)
              && yts1120.Contains("store.PutBody(cacheKey", StringComparison.Ordinal)
              && yts1120.IndexOf("cacheStore.TryGetBody(cacheKey", StringComparison.Ordinal)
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
        Check(YtsClient.LanguagePart("the-matrix-1999-chinese-simplified-yify-119081") == "chinese-simplified"
              && YtsClient.LanguagePart("the-matrix-1999-german-yify-119081") == "german",
            "SR-29: the longest known spelling wins — chinese-simplified is not reduced to chinese");

        string ytsPage = Path.Combine(root, "scripts/tests/sources/fixtures/yts_movie_tt0133093.html");
        var ytsLines = YtsClient.ParseFilmPage(File.ReadAllText(ytsPage));
        Check(ytsLines.Count > 100
              && ytsLines.Any(z => z.Language == "DEU")
              && ytsLines.Any(z => z.Language == "ARA")
              && ytsLines.Select(z => z.Slug).Distinct(StringComparer.Ordinal).Count() == ytsLines.Count,
            "SR-29: the real movie page is parsed — " + ytsLines.Count + " lines, LanguageList via the "
            + "table, each line its own slug");

        string griff1120 = YtsEngine.HandlePrefix + "the-matrix-1999-german-yify-119081";
        Check(YtsEngine.TryParseGriff(griff1120, out string ytsSlug1120)
              && ytsSlug1120 == "the-matrix-1999-german-yify-119081"
              && !YtsEngine.TryParseGriff("wz:anything", out _),
            "SR-29: the handle carries the slug and only its own prefix is parsed");

        using (var probe1120 = new System.IO.MemoryStream())
        {
            using (var zip1120 = new System.IO.Compression.ZipArchive(probe1120, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry1120 = zip1120.CreateEntry("Inception-German.srt");
                using var strom1120 = entry1120.Open();
                byte[] srt1120 = System.Text.Encoding.UTF8.GetBytes("1\r\n00:00:01,000 --> 00:00:02,000\r\nHallo\r\n");
                strom1120.Write(srt1120, 0, srt1120.Length);
            }

            (byte[] packed1120, string name1120) = YtsClient.Unpack(probe1120.ToArray());
            Check(packed1120.Length > 0 && name1120 == "Inception-German.srt",
                "SR-29: the ZIP is unpacked and the subtitle file is chosen (" + name1120 + ", "
                + packed1120.Length + " B)");
        }

        // SR-29 (found live on 20.12.2026 on jf-test): the run names its target languages as
        // "EN", the line carries "ENG" — without the bridge all 402 lines fell through (0 candidates).
        Check(YtsEngine.ResolveTargetLanguages(new[] { "EN" }).Contains("ENG")
              && YtsEngine.ResolveTargetLanguages(new[] { "ger" }).Contains("DEU")
              && YtsEngine.ResolveTargetLanguages(new[] { "ENG" }).Contains("ENG"),
            "SR-29: the run's ResolveTargetLanguages are normalized to the house form (EN/eng/ENG → ENG)");
        var ytsEnCandidates = YtsEngine.Candidates(YtsClient.ParseFilmPage(File.ReadAllText(ytsPage)), new[] { "EN" });
        Check(ytsEnCandidates.Count > 50
              && ytsEnCandidates.All(k => k.Language == "ENG")
              && ytsEnCandidates.All(k => !k.HearingImpaired)
              && ytsEnCandidates.All(k => k.Handle.StartsWith(YtsEngine.HandlePrefix, StringComparison.Ordinal)),
            "SR-29: an EN request yields " + ytsEnCandidates.Count + " candidates — no HI filter "
            + "(the page marks no variant; a filter threw away all 402 lines live)");

        (byte[] trash1120, string nameTrash1120) = YtsClient.Unpack(new byte[] { 0x00, 0x01, 0x02 });
        Check(trash1120.Length == 0, "SR-29: a body without subtitles is not emitted as FileEntry");

// SR-29
        var a7edKeys = withTvst.Keys.ToList();
        int a7edPlatz = a7edKeys.IndexOf(Addic7edEngine.SourceKey);
        Check(a7edKeys.Count == 9
              && a7edPlatz == 2
              && a7edKeys[a7edPlatz + 1] == TvstEngine.SourceKey,
            "SR-29/SR-30: addic7ed.com is the third SourceInfo — DIRECTLY before tvsubtitles.net",
            string.Join(",", a7edKeys));

        var a7edCap = SourceRegistry.Seat(Addic7edEngine.SourceKey)!;
        Check(a7edCap.ServesSeries && a7edCap.ServesMovies,
            "SR-29: addic7ed.com carries Serien UND Filme (gemessen: /show/1245, /seriesValue/... und /movie/105322 antworten)");
        Check(a7edCap.SearchesByName && !a7edCap.SearchesByImdb && !a7edCap.SearchesByTmdb && !a7edCap.SearchesByHash,
            "SR-29: wasSearched is ONLY by name — tt0944947 and 0944947 answer '0 results found', "
            + "and the series page carries no external id");
        Check(!a7edCap.CanUpload && !a7edCap.CanReport && !a7edCap.CanQuota
              && !a7edCap.CanOfferSeasonPacks && !a7edCap.CanSeasonPacks
              && a7edCap.UsesEngineEndpoint && a7edCap.CanHearingImpaired,
            "SR-29: no upload (/upload.php answers 404), no report, no quota and NO "
            + "container (no ZIP, no torrent; /downloadmultiple.php requires login) — but the "
            + "HI flag of the line and the fetch endpoint");
        var a7edFields = Addic7edEngine.Declared;
        Check(a7edFields.Count == 1
              && a7edFields[0].Key == Addic7edEngine.FieldDownloadEnabled
              && a7edFields[0].IsBadge
              && a7edFields[0].Default == "true",
            "SR-29: exactly ONE field — the download switch, default on; no key, no account, "
            + "no library to choose");

        string a7edFilm = File.ReadAllText(Path.Combine(root, "scripts/tests/sources/fixtures/addic7ed_movie_105322.html"));
        string a7edSeason = File.ReadAllText(Path.Combine(root, "scripts/tests/sources/fixtures/addic7ed_season1_german.html"));

        var a7edPageLanguages = System.Text.RegularExpressions.Regex
            .Matches(a7edFilm, "<option value=\"(\\d+)\">([^<]+)</option>")
            .Where(m => m.Groups[1].Value != "0")
            .Select(m => (Id: m.Groups[1].Value, Name: System.Net.WebUtility.HtmlDecode(m.Groups[2].Value.Trim())))
            .ToList();
        Check(a7edPageLanguages.Count == 65
              && a7edPageLanguages.All(o => Addic7edLanguages.FromSite(o.Name) is { Length: 3 } code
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

        var a7edLines = Addic7edClient.ParseSeasonPage(a7edSeason);
        var a7edFirst = a7edLines.FirstOrDefault(z => z.Season == 1 && z.Episode == 1);
        Check(a7edLines.Count == 16
              && a7edLines.All(z => z.Printed == "German")
              && a7edFirst is not null
              && a7edFirst.Version == "FEVER"
              && a7edFirst.DownloadPath == "/updated/11/42883/12"
              && a7edFirst.SubId == "42883"
              && a7edFirst.Completed
              && !a7edFirst.HearingImpaired,
            "SR-29: the real season table is parsed — 16 German lines, episode from the line, "
            + "fetch path /updated/11/42883/12 (the language is in the path, the second number is a "
            + "file index, no language)");

        var a7edDeu = Addic7edEngine.Candidates(a7edLines, "DEU", 1, 1, "/show/1245");
        var a7edFra = Addic7edEngine.Candidates(a7edLines, "FRA", 1, 1, "/show/1245");
        Check(a7edDeu.Count == 4
              && a7edDeu.All(k => k.Language == "DEU" && k.Season == 1 && k.Episode == 1)
              && a7edFra.Count == 0,
            "SR-29: the LANGUAGE OF THE LINE decides — four German versions of episode 1 and NULL "
            + "for French from the same table (the page answers an unknown language with "
            + "HTTP 200 and ALL LanguageList)");
        var a7edEpisode2 = Addic7edEngine.Candidates(a7edLines, "DEU", 1, 2, "/show/1245");
        Check(a7edEpisode2.Count == 3 && a7edEpisode2.All(k => k.Episode == 2),
            "SR-29: from the same season table the ORDERED episode is filtered — special episode 0 "
            + "and the neighbors stay outside");

        var a7edBloecke = Addic7edClient.ParsePage(a7edFilm);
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

        Check(Addic7edEngine.TryParseGriff(a7edEnglisch[0].Handle, out string a7edPage, out string a7edFile)
              && a7edPage == "/movie/105322"
              && a7edFile == "/original/105322/3"
              && !Addic7edEngine.TryParseGriff("2m:anything", out _, out _)
              && !Addic7edEngine.TryParseGriff(Addic7edEngine.HandlePrefix + "ohne-trenner", out _, out _),
            "SR-29: the handle carries page AND file entry — the page is the referer the fetch needs");

        string a7edClientSource = File.ReadAllText(Path.Combine(sourcesDir, "Addic7ed", "Addic7edClient.cs"));
        string a7edEngineSource = File.ReadAllText(Path.Combine(sourcesDir, "Addic7ed", "Addic7edEngine.cs"));
        Check(a7edClientSource.Contains("TryAddWithoutValidation(\"Referer\"", StringComparison.Ordinal)
              && a7edClientSource.Contains("&langs=\" + Uri.EscapeDataString(langs)", StringComparison.Ordinal)
              && a7edClientSource.Contains("&hd=-1&hi=-1", StringComparison.Ordinal)
              && a7edEngineSource.Contains("Addic7edLanguages.FromSite(row.Printed)", StringComparison.Ordinal),
            "SR-29: the fetch sets the referer (without it the page answers with 302 to the "
            + "episode page), the season table asks for pipe-separated NUMBERS, and the language check is "
            + "at the LINE in the code");

        // The whole path without network: Name -> series number -> season table -> candidates. The double
        // answers the name search as the real chain leaves it (the redirect was
        // followed, the answer is on /show/1245).
        var a7edCatcher = new Addic7edFixture(a7edSeason);
        var a7edEngine = new Addic7edEngine(
            null,
            new SourceEngineContext(new HttpClient(a7edCatcher), NullLogger.Instance, TimeProvider.System),
            seasonPacks: false);
        var a7edAnswer = a7edEngine.SearchAsync(
            new SourceSearchRequest
            {
                Name = "Game of Thrones",
                IsSeries = true,
                Season = 1,
                Episode = 1,
                Languages = new[] { "deu" },
            },
            CancellationToken.None).GetAwaiter().GetResult();
        Check(a7edAnswer.Fault is null
              && a7edAnswer.Candidates.Count == 4
              && a7edAnswer.Candidates.All(k => k.Language == "DEU" && k.Season == 1 && k.Episode == 1)
              && a7edAnswer.Candidates.All(k => k.Handle.StartsWith(Addic7edEngine.HandlePrefix, StringComparison.Ordinal))
              && a7edCatcher.Urls.Count == 2
              && a7edCatcher.Urls[1].Contains("show=1245", StringComparison.Ordinal)
              && a7edCatcher.Urls[1].Contains("season=1", StringComparison.Ordinal)
              && (a7edCatcher.Urls[1].Contains("langs=|11|", StringComparison.Ordinal)
                  || a7edCatcher.Urls[1].Contains("langs=%7C11%7C", StringComparison.Ordinal)),
            "SR-29: the whole path without network — name, series number, season table with pipe-separated "
            + "NUMBERS, four German versions of episode 1 in two requests",
            string.Join(" | ", a7edCatcher.Urls));

        // And the two cases where the source may ask NOTHING: without a name and with a language
        // the page does not carry. Both are "no search basis" — no error, no request.
        var a7edSilent = new StatusCatcher();
        var a7edSilentEngine = new Addic7edEngine(
            null,
            new SourceEngineContext(new HttpClient(a7edSilent), NullLogger.Instance, TimeProvider.System),
            seasonPacks: false);
        var a7edWithoutNames = a7edSilentEngine.SearchAsync(
            new SourceSearchRequest { IsSeries = true, Season = 1, Episode = 1, Languages = new[] { "deu" } },
            CancellationToken.None).GetAwaiter().GetResult();
        var a7edUnknown = a7edSilentEngine.SearchAsync(
            new SourceSearchRequest
            {
                Name = "Game of Thrones",
                IsSeries = true,
                Season = 1,
                Episode = 1,
                Languages = new[] { "FIJ" },
            },
            CancellationToken.None).GetAwaiter().GetResult();
        Check(a7edWithoutNames.Fault?.Kind == SourceFault.NoSearchBase
              && a7edUnknown.Fault?.Kind == SourceFault.NoSearchBase
              && a7edSilent.Urls.Count == 0,
            "SR-29: without a name and with a language the page does not carry, the SourceInfo "
            + "asks NOTHING — both cases are 'no search basis', no ErrorMessage and no request",
            a7edSilent.Urls.Count + " request(s)");

// SR-44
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

        string page1121 = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));
        Check(page1121.Contains("subdlSourceStrips", StringComparison.Ordinal)
              && page1121.Contains("data-source-strip", StringComparison.Ordinal)
              && page1121.Contains("strip:", StringComparison.Ordinal),
            "SR-44: the page renders a 'strip:' group as its own row with heading — the same "
            + "switches, just a different layout (the SourceInfo declaration remains the SourceInfo of truth)");

        Console.WriteLine("(v) throttles also affect subsource and os (SR-41)");

        string factory = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeApiClient.cs"));
        Check(factory.Contains("new HttpClient(new ApiSearchCacheHandler(new PacingHandler(new System.Net.Http.HttpClientHandler())))", StringComparison.Ordinal),
            "SR-41: the shared client factory attaches the API pause to every chain");

        string ssEngine = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceEngine.cs"));
        string osEngineText = File.ReadAllText(Path.Combine(sourcesDir, "Os", "OsEngine.cs"));
        Check(ssEngine.Contains("new SubsourceClient(context.Http", StringComparison.Ordinal)
              && osEngineText.Contains("new OpenSubtitlesClient(context.Http", StringComparison.Ordinal),
            "SR-41: fifth SourceInfo and os call through the context's client — i.e. through the throttled chain");

        string fetch = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        string delivery = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        Check(fetch.Contains("await _limiter.WaitForTransferSlotAsync(ct)", StringComparison.Ordinal)
              && delivery.Contains("await _limiter.WaitForTransferSlotAsync(runCt)", StringComparison.Ordinal),
            "SR-41: the transfer cadence is applied in the shared download AND upload path");

        int slot = fetch.IndexOf("WaitForTransferSlotAsync(ct)", StringComparison.Ordinal);
        Check(slot > 0 && fetch.LastIndexOf("DownloadCandidateRawAsync", slot, StringComparison.Ordinal) >= 0,
            "SR-41: the slot sits in the source-neutral download path (one candidate, every SourceInfo)");

        Console.WriteLine("(u) Ampel-Block in Sitzreihenfolge (SR-30)");

        string page841 = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));
        int posSub = page841.IndexOf("id=\"SubsourceStatus\"", StringComparison.Ordinal);
        int posSubdl = page841.IndexOf("id=\"SubdlLoginStatus\"", StringComparison.Ordinal);
        int posTvst = page841.IndexOf("id=\"TvstStatus\"", StringComparison.Ordinal);
        int posOs = page841.IndexOf("id=\"OsStatus\"", StringComparison.Ordinal);
        Check(posSub > 0 && posSub < posSubdl && posSubdl < posTvst && posTvst < posOs,
            "SR-30: the status-light lines are in seat order (subsource, subdl, tvst, os)");

        Console.WriteLine("(t) Balken stimmen und bleiben stehen (SR-40)");

        var subsourceStatusText = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceStatus.cs"));
        Check(subsourceStatusText.Contains("forDownload ? pot.DayRemaining : pot.HourRemaining", StringComparison.Ordinal)
              && subsourceStatusText.Contains("forDownload ? pot.DayLimit : pot.HourLimit", StringComparison.Ordinal),
            "SR-40: subsource bar remaining and limit come from the same pot (download = day, search = hour)");

        Check(subsourceStatusText.Contains("KeepsQuota = true", StringComparison.Ordinal),
            "SR-40: the subsource report says that it keeps a quota");

        string clientText839 = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceClient.cs"));
        Check(clientText839.Contains("x-ratelimit-limit-hour", StringComparison.Ordinal)
              && clientText839.Contains("x-ratelimit-limit-day", StringComparison.Ordinal),
            "SR-40: the limits of the big pots are read from the headers (measured: 1800 and 7200)");

        string serviceText = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeQuotaService.cs"));
        Check(serviceText.Contains("if (!response.KeepsQuota)", StringComparison.Ordinal)
              && !serviceText.Contains("answerPayload.Limit <= 0 && answerPayload.Plan == null", StringComparison.Ordinal),
            "SR-40: only a SourceInfo WITHOUT a quota loses its line — not one whose number is unreadable");

        string pageText = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));
// SR-40
        Check(!System.Text.RegularExpressions.Regex.IsMatch(subsourceStatusText,
                @"SourceQuotaState\.Available,[\s\S]{0,400}?ResetAtUtc: deadlineOffset"),
            "SR-40: the statement of the fifth SourceInfo claims no deadline for day or hour");
// SR-24
        int hoursReport = subsourceStatusText.IndexOf("pot.HourRemaining is 0 && pot.DayRemaining is not 0", StringComparison.Ordinal);
        string hoursReportBlock = hoursReport >= 0 ? subsourceStatusText.Substring(hoursReport, 2800) : string.Empty;
        Check(hoursReportBlock.Length > 0
              && hoursReportBlock.Contains("SourceQuotaState.Spent", StringComparison.Ordinal)
              && hoursReportBlock.Contains("ResetAtUtc: new DateTimeOffset(", StringComparison.Ordinal)
              && hoursReportBlock.Contains("SubsourceBackoff.HourRecoveryAnchor", StringComparison.Ordinal)
              && !hoursReportBlock.Contains("deadlineOffset ??", StringComparison.Ordinal)
              && !hoursReportBlock.Contains("PauseFireAtUtc", StringComparison.Ordinal),
            "SR-24: the exhausted hour budget reports Spent like the daily limit and anchors flat on the NEXT-BUT-ONE full hour, without reading the reported time");

        Check(subsourceStatusText.Contains("Window = forDownload ? \"day\" : \"hour\"", StringComparison.Ordinal)
              && File.ReadAllText(Path.Combine(plugin, "Api", "ScribeQuotaService.cs")).Contains("\"requests (\" + window839", StringComparison.Ordinal),
            "SR-40: the lines of the fifth SourceInfo are named after the window (requests (day)/(hour)) — it knows no fetch quota");

        // SR-42: the bars of a source are now created in subdlQuotaBar and drawn from the
        // answer OF THIS source.
        Check(pageText.Contains("if (!(limit > 0))", StringComparison.Ordinal)
              && pageText.Contains("subdlQuotaBar(tagLabel, z.used, z.limit, whenText, z.reason)", StringComparison.Ordinal),
            "SR-40: without a limit the page draws the reason as text instead of an empty bar");

        Console.WriteLine("(s) quota bars per SourceInfo with plan (SR-22)");

        string contractM = File.ReadAllText(Path.Combine(sourcesDir, "MaintenanceContract.cs"));
        Check(contractM.Contains("string? Plan = null)", StringComparison.Ordinal),
            "SR-22: the quota contract carries the plan");
        Check(contractM.Contains("public bool KeepsQuota", StringComparison.Ordinal),
            "SR-40: the quota contract tells whether a SourceInfo keeps a quota at all");
        Check(contractM.Contains("string Name { get; }", StringComparison.Ordinal),
            "SR-22: the SourceInfo names its display name itself");

        string osStatus = File.ReadAllText(Path.Combine(sourcesDir, "Os", "OsStatus.cs"));
        Check(osStatus.Contains("Plan: string.IsNullOrWhiteSpace(accountId.Level)", StringComparison.Ordinal),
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

        string pageHtml = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));
        // SR-42: the heading per source sits in the renderer of ONE source block.
        Check(pageHtml.Contains("subdlQuotaDraw", StringComparison.Ordinal)
              && pageHtml.Contains("' — plan: ' + rate", StringComparison.Ordinal),
            "SR-22: the UI draws a heading per SourceInfo with plan");
        Check(pageHtml.Contains("z.direction === 'downloads'", StringComparison.Ordinal),
            "SR-22: the bars orient by the counter the line names");

// SR-22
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
        Check(runFile.Contains("WaitOutDailyLimitAsync", StringComparison.Ordinal),
            "SR-22: the daily quota brakes the fetch (WaitOutDailyLimitAsync), not the request");
        Check(!runFile.Contains("ExternalApiPacer.SuspendForSweep", StringComparison.Ordinal),
            "SR-22/RS-03: the run no longer suspends the cadence for the engine loop");
        Check(!runFile.Contains("ExternalApiPacer.AfterCallAsync", StringComparison.Ordinal)
              && !runFile.Contains("ExternalApiPacer.WaitForApiSlotAsync", StringComparison.Ordinal),
            "SR-22/RS-03: the run does not pull the pause itself — the chain does per call");

        // The sources get their chain from the same place, thus with cadence.
        string flow = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        Check(flow.Contains("ScribeApiClient.NewHttpClient(", StringComparison.Ordinal),
            "SR-22: the run passes the client from this one place to the engines");

// SR-22
        Console.WriteLine();
        Console.WriteLine("(u) Kontingent gilt je SourceInfo fuer alle Endpunkte (SR-22)");

        Check(runFile.Contains("WaitOutDailyLimitAsync(string? source, CancellationToken ct, DateTime? sourceDeadline = null)", StringComparison.Ordinal),
            "SR-22: the daily limit in the fetch knows the SourceInfo that sent the 429 (and since SR-22 additionally the deadline of the answerValue)");
        Check(runFile.Contains("_sources.QuotaAsync(source, forDownload: true, ct)", StringComparison.Ordinal),
            "SR-22: it asks exactly this SourceInfo, not the default of the registry");
        Check(runFile.Contains("WaitOutDailyLimitAsync(Api.Endpoints.Provenance.Name(cand.Provider), ct)", StringComparison.Ordinal),
            "SR-22: the SourceInfo comes from the candidate that answered the fetch");
        Check(runFile.Contains("_sources.QuotaAsync(MainSearchKey, forDownload: false, ct)", StringComparison.Ordinal),
            "SR-22: the search limit asks the main search source of this run");

        string uploadFile = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        Check(uploadFile.Contains("WaitOutDailyLimitAsync(string? source, RunWatchdog watchdog, CancellationToken ct)", StringComparison.Ordinal),
            "SR-22: the daily limit of the delivery knows the SourceInfo as well");
        Check(uploadFile.Contains("_sources.QuotaAsync(source, forDownload: false, ct)", StringComparison.Ordinal),
            "SR-22: it asks exactly this SourceInfo");
        Check(uploadFile.Contains("WaitOutDailyLimitAsync(MainSearchKey, watchdog, runCt)", StringComparison.Ordinal),
            "SR-22: the delivery passes langs its target source");

        // No keyless quota question any more in the CODE of the pipelines — it would always be SubDL.
        // Comment lines do not count: the DocComment at the method names the old form
        // intentionally, so the next reader knows what stood here and why it was wrong.
        int withoutKeyCount = 0;
        foreach (var file in new[] { runFile, uploadFile })
        {
            foreach (var line in file.Split('\n'))
            {
                string blank = line.TrimStart();
                if (blank.StartsWith('/') || blank.StartsWith('*'))
                {
                    continue;
                }

                foreach (var form in new[] { "_sources.QuotaAsync(forDownload: true, ct)", "_sources.QuotaAsync(forDownload: false, ct)" })
                {
                    for (int i = blank.IndexOf(form, StringComparison.Ordinal); i >= 0; i = blank.IndexOf(form, i + 1, StringComparison.Ordinal))
                    {
                        withoutKeyCount++;
                    }
                }
            }
        }

        Check(withoutKeyCount == 0,
            "SR-22: no keyless quota question any more in the pipelines (would always be the first SourceInfo)");

        // The log line names the numbers of the asked source, not those of SubDL.
        Check(!runFile.Contains("_api.Quota?.DownloadsRemaining, _api.Quota?.DownloadsLimit", StringComparison.Ordinal)
              && runFile.Contains("quotaState.Remaining, quotaState.Limit", StringComparison.Ordinal),
            "SR-22: the log names the numbers of the asked SourceInfo");
        Check(!uploadFile.Contains("_api.Quota?.SearchRemaining, _api.Quota?.SearchLimit", StringComparison.Ordinal)
              && uploadFile.Contains("quotaState.Remaining, quotaState.Limit", StringComparison.Ordinal),
            "SR-22: the same for the delivery");

// SR-22
        Console.WriteLine();
        Console.WriteLine("(v) Debug channel of the fourth SourceInfo (SR-22)");

        string osClient2 = File.ReadAllText(Path.Combine(plugin, "Api", "OpenSubtitlesClient.cs"));
        Check(osClient2.Contains("public event Action<string>? DebugTrace;", StringComparison.Ordinal),
            "SR-22: the client leads the same channel as the three others");
        Check(osClient2.Contains("TraceCall(\"POST\", TraceUrl(\"/login\"))", StringComparison.Ordinal)
              && osClient2.Contains("TraceResponse(\"POST\", TraceUrl(\"/login\"), LastStatus)", StringComparison.Ordinal),
            "SR-22: the login writes its two lines");
        Check(osClient2.Contains("TraceCall(method.Method, TraceUrl(path))", StringComparison.Ordinal)
              && osClient2.Contains("TraceResponse(method.Method, TraceUrl(path), LastStatus)", StringComparison.Ordinal),
            "SR-22: the one path of all remaining requests (search, fetch, delivery, self-report) too");
        Check(osClient2.Contains("\" bytes\")", StringComparison.Ordinal),
            "SR-22: the file fetch names the bytes in the answer line");
        Check(osClient2.Contains("private static string TraceUrl(string path) => BaseUrl + path;", StringComparison.Ordinal),
            "SR-22: the line carries the full address — a naked path was read as FileEntry readCounts");

        string contract2 = File.ReadAllText(Path.Combine(plugin, "Sources", "SourceContract.cs"));
        Check(contract2.Contains("Action<string>? Trace = null);", StringComparison.Ordinal),
            "SR-22: the context carries the channel (one path for all sources)");
        Check(osFile.Contains("if (context.Trace is not null)", StringComparison.Ordinal)
              && osFile.Contains("_client.DebugTrace += context.Trace;", StringComparison.Ordinal),
            "SR-22: the engine hooks it to its client");
        Check(runFile.Contains("Trace: OnApiTrace),", StringComparison.Ordinal),
            "SR-22: the flow passes the channel into the context");
        Check(uploadFile.Contains("Trace: OnApiTrace),", StringComparison.Ordinal),
            "SR-22: the delivery too");

        // The promise of the line: cut first, then interpret.
        string siteTrace = File.ReadAllText(Path.Combine(plugin, "Api", "SiteTrace.cs"));
        Check(siteTrace.Contains("int question = url.IndexOf('?', StringComparison.Ordinal);", StringComparison.Ordinal)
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

        Check(osFile.Contains("calm.Contains(\"uploads_not_enabled\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal),
            "SR-20: the engine reads the plain text of the rejection");
        Check(osFile.Contains("uploads are not enabled for this API consumer — opensubtitles.com must grant upload access", StringComparison.Ordinal),
            "SR-20: the rejection names the reason in words");
        Check(osFile.Contains("if (result.Status is 401 or 403)", StringComparison.Ordinal),
            "SR-20: every other 401/403 remains a failure (no blanket reinterpretation)");
        Check(osFile.Contains("if (result.Status == 409)", StringComparison.Ordinal)
              && osFile.Contains("already in database", StringComparison.Ordinal),
            "SR-20: 409 \"already in database\" stays ein Ja");
        Check(osFile.Contains("if (result.Status is 406 or 429)", StringComparison.Ordinal),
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
        int probeEnd = osClient2.IndexOf("public async Task<bool> SignInAsync(bool force, CancellationToken ct)", probeStart, StringComparison.Ordinal);
        string probeBody = probeEnd > probeStart ? osClient2[probeStart..probeEnd] : string.Empty;
        Check(probeBody.Length > 0 && !probeBody.Contains("SignInAsync", StringComparison.Ordinal),
            "SR-20: the probe asks the key, not the account — no login, no login limit");

        string osStatus2 = File.ReadAllText(Path.Combine(plugin, "Sources", "Os", "OsStatus.cs"));
        Check(osStatus2.Contains("now - _permissionTime < 3600", StringComparison.Ordinal),
            "SR-20: the answerValue becomes a one-hour rememberedValue (the traffic light is read often)");
        Check(osStatus2.Contains("_permissionSentence", StringComparison.Ordinal)
              && osStatus2.Contains("client.DebugTrace += _context.Trace;", StringComparison.Ordinal),
            "SR-20: the sentence stands at the traffic light, and the self-disclosure hangs on the same trace channel");

// SR-24
        Console.WriteLine();
        Console.WriteLine("(y) Recovery fire from the reset of the SourceInfo (SR-24)");

        Check(runFile.Contains("DateTime? sourceReset = sourceDeadline ?? quotaState.ResetAtUtc?.UtcDateTime;", StringComparison.Ordinal),
            "SR-24: the reset comes first from the answerValue, then from the self-disclosure of the asked SourceInfo");
        Check(runFile.Contains("var reset = sourceReset ?? _api.RateLimitResetUtc;", StringComparison.Ordinal),
            "SR-24: first the SourceInfo, then the header of subdl.com");
        Check(runFile.Contains("var effectiveReset = reset.Value;", StringComparison.Ordinal),
            "SR-24: the fire hangs on this reset, no longer on the emergency anchor");
        Check(!runFile.Contains("var effectiveReset = _api.Edge429NoHeaders", StringComparison.Ordinal),
            "SR-24: the old decision (header only/emergency anchor) is gone");
        // SR-24: since the source scope the fire additionally carries the requesting source.
        // SR-24: the addition now comes from the WINDOW of the answer, the call stands there multiline.
        Check(runFile.Contains("effectiveReset.ToUniversalTime(),", StringComparison.Ordinal)
              && runFile.Contains("QuotaJitterMinutes(source, quotaState.Window)", StringComparison.Ordinal)
              && runFile.Contains("additionWindow.Item2,", StringComparison.Ordinal),
            "SR-24: the fire is set with exactly this reset (addition by window, no second jitter)");
        Check(runFile.Contains("it names its own reset {ResetUtc} UTC", StringComparison.Ordinal),
            "SR-24: the log names SourceInfo and its reset");

        Check(osStatus2.Contains("if (!_settings.Switch(SourceSwitches.UploadField))", StringComparison.Ordinal),
            "SR-20: the question is only asked when the delivery direction of this SourceInfo is enabled");
        Check(osStatus2.Contains("\"API key not allowed for upload\"", StringComparison.Ordinal),
            "SR-20: the sentence is exactly \"API key not allowed for upload\"");
        Check(!osStatus2.Contains("downloads left", StringComparison.Ordinal),
            "SR-22: the traffic light does not repeat the numbers of the bar");
        Check(osStatus2.Contains("lights[place] = lights[place] with { Message = lights[place].Message + \" · \" + delivery };", StringComparison.Ordinal),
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
        Check(osStatus2.Contains("if (!HasAccount)", StringComparison.Ordinal),
            "SR-20: without an account the traffic light does NOT go to /infos/user (it answers 401 and turned red)");
// SR-31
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
        Check(osStatus2.Contains("private bool HasAccount", StringComparison.Ordinal)
              && osStatus2.Contains("_settings.Secret(OsEngine.FieldPassword).Length > 0", StringComparison.Ordinal),
            "SR-20: account means user AND password wasSet — half a pair does not count");

        // -----------------------------------------------------------------------------------------
        // (aa) SR-20: "Geheimfelder bitte fixen" — a secret could not be deleted via the route
        //      delete (neither null nor "", both silently skipped). Now: null = I say
        //      nothing about it (value stays), explicitly empty text = delete.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(aa) Geheimfelder deleteCommand (SR-20)");

        string store = File.ReadAllText(Path.Combine(plugin, "Api", "SourceSettingsView.cs"));
        Check(store.Contains("if (field.IsSecret && pairItem.Value is null)", StringComparison.Ordinal),
            "SR-20: null means 'I say nothing about it' — the value stays");
        Check(store.Contains("if (field.IsSecret && pairItem.Value!.Length == 0)", StringComparison.Ordinal)
              && store.Contains("merged.Remove(field.Key);", StringComparison.Ordinal),
            "SR-20: the explicitly empty text deletes the entry");
        Check(store.Contains("writtenCounts.Add(field.Key);\n                continue;", StringComparison.Ordinal),
            "SR-20: the deletion stands in the message (written) — no silent change");
        Check(!store.Contains("if (field.IsSecret && string.IsNullOrWhiteSpace(pairItem.Value))", StringComparison.Ordinal),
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
        string pageFile = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));
        // LG-20: the line is drawn over the lamp list and reads the key osLogin.
        Check(pageFile.Contains("id=\"OsLoginStatus\"", StringComparison.Ordinal)
              && pageFile.Contains("['#OsLoginStatus', 'osLogin']", StringComparison.Ordinal),
            "SR-28: the page draws the second line and reads the key OsLogin");

        // -----------------------------------------------------------------------------------------
        // (ac) SR-22: "Then please delegate the 406 to recovery fire" — the deadline of the ANSWER applies, and
        //      a brake of a source other than the first is sat out in the same way.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
            Console.WriteLine("(ac) The 406 goes into recovery fire (SR-22)");

        string osClient3 = File.ReadAllText(Path.Combine(plugin, "Api", "OpenSubtitlesClient.cs"));
        string run3 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));

        Check(osClient3.Contains("if (el.ValueKind == JsonValueKind.String)", StringComparison.Ordinal),
            "SR-22: reset_time_utc at the root is a STRING — previously an object expectedCount and the deadline were discarded there");
        Check(osClient3.Contains("private static DateTime? ResetFromText(string body)", StringComparison.Ordinal)
              && osClient3.Contains("renewed in (", StringComparison.Ordinal),
            "SR-22: the deadline is also in plain text for this SourceInfo — both forms are readCounts");
        Check(run3.Contains("private async Task<bool> WaitOutDailyLimitAsync(string? source, CancellationToken ct, DateTime? sourceDeadline = null)", StringComparison.Ordinal)
              && run3.Contains("DateTime? sourceReset = sourceDeadline ?? quotaState.ResetAtUtc?.UtcDateTime;", StringComparison.Ordinal),
            "SR-22: the deadline of the answerValue beats everything else");
        Check(run3.Contains("DelegateSourceRateLimitAsync(answer, engine, griff, episode, member, season, ct)", StringComparison.Ordinal)
              && run3.Contains("DelegateSourceRateLimitAsync(answer, engine, griffHit, 0, null, 0, ct, hit.Language)", StringComparison.Ordinal),
            "SR-22: BOTH call points delegate the brake to the fire (main and secondary source)");
        Check(run3.Contains("handing the wait to the recovery fire (SR-22)", StringComparison.Ordinal),
            "SR-22: the log says that the wait time goes to the fire");

// SR-24
        Console.WriteLine();
            Console.WriteLine("(ad) The later deadline wins (SR-24)");

        DateTime early = new DateTime(2026, 12, 1, 0, 30, 0, DateTimeKind.Utc);
        DateTime late = new DateTime(2026, 12, 1, 1, 0, 0, DateTimeKind.Utc);
        Check(Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.LaterFire(late, early) == late,
            "SR-24: if subdl stands at 01:00 and os asks for 00:30, 01:00 remains");
        Check(Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.LaterFire(early, late) == late,
            "SR-24: if os asks 00:30 first and subdl afterwards 01:00, it is shifted to 01:00");
        Check(Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.LaterFire(null, early) == early,
            "SR-24: without a set deadline the new one applies");

        string coordinatorSource = File.ReadAllText(Path.Combine(plugin, "ScheduledTasks", "ScribeSchedulerCoordinator.cs"));
        Check(coordinatorSource.Contains("wasChosen = LaterFire(existing, fireAt);", StringComparison.Ordinal)
              && coordinatorSource.Contains("the later requirement wins (SR-24)", StringComparison.Ordinal),
            "SR-24: the fire takes the later deadline and says it in the log");
        Check(!coordinatorSource.Contains("skipping duplicate (RS-10)", StringComparison.Ordinal),
            "SR-24: the old rule 'first-wins' is gone — it let the run walk into the lock of the other SourceInfo");

        // -----------------------------------------------------------------------------------------
        // (ae) SR-21: "For os please only key from your…. without free. And only login of the
        //      opensubtitles.com account, ohne raises…" — the two help texts of the fourth source.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
            Console.WriteLine("(ae) Help texts of the fourth SourceInfo (SR-21)");

        string osEngineFile = File.ReadAllText(Path.Combine(plugin, "Sources", "Os", "OsEngine.cs"));
        Check(osEngineFile.Contains("Help: \"Key from opensubtitles.com; it must be cleared for upload first.\"", StringComparison.Ordinal)
              && !osEngineFile.Contains("Free API key from your opensubtitles.com", StringComparison.Ordinal),
            "SR-21: the key help text no longer says 'Free'");
        Check(osEngineFile.Contains("Help: \"Login of the opensubtitles.com account.\"", StringComparison.Ordinal)
              && !osEngineFile.Contains("raises the daily downloads", StringComparison.Ordinal),
            "SR-21: the account-name help text no longer says 'raises the daily downloads'");

        // -----------------------------------------------------------------------------------------
        // (af) SR-21: "If uploaded must also add an uploaded mark for os mark so that it does not
        //      do the same next time" — the fourth source writes its mark like the three
        //      old sources. Previously nobody wrote it: the old schema had three columns.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
            Console.WriteLine("(af) The fourth SourceInfo writes its upload mark (SR-21)");

        string registryFile = File.ReadAllText(Path.Combine(plugin, "Registry", "ContentHashRegistry.cs"));
        string runFile2 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        Check(registryFile.Contains("string? osUploadId = null, DateTime? osUploadedAt = null", StringComparison.Ordinal)
              && registryFile.Contains("SourceStore.OpenSubtitles, language, hearingImpaired, subPos,", StringComparison.Ordinal),
            "SR-21: MarkEmbed takes the mark of the fourth SourceInfo and writes it to its track");
        Check(registryFile.Contains("SourceStore.SidecarPosition, osUploadedAt, null, osUploadId)", StringComparison.Ordinal),
            "SR-21: also the sidecar path writes the mark of the fourth SourceInfo");
        Check(runFile2.Contains("private static (bool Subdl, bool Tvst, bool Msub, bool Os) MarkColumns", StringComparison.Ordinal)
              && runFile2.Contains("string.Equals(caps.Key, Data.SourceStore.OpenSubtitles, StringComparison.Ordinal));", StringComparison.Ordinal),
            "SR-21: the flow asks the seat of the SourceInfo which column carries its mark — four instead of three");
        Check(runFile2.Contains("osUploadId: osId,", StringComparison.Ordinal)
              && runFile2.Contains("osUploadId: os, osUploadedAt: osAt);", StringComparison.Ordinal),
            "SR-21: both mark writers of the run pass the fourth mark through");
        Check(runFile2.Contains("if (!columns.Subdl && !columns.Tvst && !columns.Msub && !columns.Os)", StringComparison.Ordinal),
            "SR-21: 'does any SourceInfo have the pair' counts the fourth SourceInfo in");

        // -----------------------------------------------------------------------------------------
        // (ag) SR-21: "Then add fallback" — the series path only knew the IMDb id. Measured
        //      on 30.11.2026 for Breaking Bad (TMDb 1396): the TMDb path delivers the same 8 candidates
        //      as the IMDb path, all S01E01 (the source itself does not filter the episode).
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(ag) TMDb-Rueckfall inValue Serienweg (SR-21)");

        string osSource = File.ReadAllText(Path.Combine(plugin, "Sources", "Os", "OsEngine.cs"));
        int seriesBranch = osSource.IndexOf("if (request.IsSeries)", StringComparison.Ordinal);
        // Anchor on CODE: the series branch ends where its closing brace meets the film branch's
        // `else` — no comment sentence needed.
        int seriesEnd = osSource.IndexOf("        }\n        else\n        {", seriesBranch, StringComparison.Ordinal);
        string seriesText = seriesBranch >= 0 && seriesEnd > seriesBranch
            ? osSource.Substring(seriesBranch, seriesEnd - seriesBranch)
            : string.Empty;
        Check(seriesText.Contains("else if (tmdb.Length > 0)", StringComparison.Ordinal)
              && seriesText.Contains("OsSearchBy.Tmdb, tmdb, Series: true,", StringComparison.Ordinal),
            "SR-21: without IMDb id the series path asks for the series' TMDb number before it falls back to name");
        Check(osSource.Contains("if (request.IsSeries && (imdb.Length > 0 || tmdb.Length > 0) && request.Season is > 0 && request.Episode is > 0)", StringComparison.Ordinal),
            "SR-21: also the TMDb path then pulls the parent id afterwards");
        Check(osSource.Contains("t.Season == request.Season && t.Episode == request.Episode", StringComparison.Ordinal),
            "SR-21: an entry that names a different episode drops out (the SourceInfo does not filter season and episode)");

        // -----------------------------------------------------------------------------------------
        // (ah) SR-21: "Why don't we have hash search for series at os? Ladder: hash, imdb, tmdb,
        //      name?" — the hash was only in the movie branch. Now every media kind asks for it first.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
            Console.WriteLine("(ah) The FileEntry hash in the series path (SR-21)");

        int branch = osSource.IndexOf("if (request.IsSeries)", StringComparison.Ordinal);
        int branchEnd = osSource.IndexOf("        }\n        else\n        {", branch, StringComparison.Ordinal);
        string seriesValue = branch >= 0 && branchEnd > branch
            ? osSource.Substring(branch, branchEnd - branch)
            : string.Empty;
        Check(seriesValue.Contains("if (hash is not null)", StringComparison.Ordinal)
              && seriesValue.Contains("new OsQuery(OsSearchBy.MovieHash, hash, Languages: languages)", StringComparison.Ordinal),
            "SR-21: the series path asks for the FileEntry hash");
        int hashPlace = seriesValue.IndexOf("OsSearchBy.MovieHash", StringComparison.Ordinal);
        int imdbPlace = seriesValue.IndexOf("OsSearchBy.Imdb", StringComparison.Ordinal);
        int tmdbPlace = seriesValue.IndexOf("OsSearchBy.Tmdb", StringComparison.Ordinal);
        int namePlace = seriesValue.IndexOf("OsSearchBy.Name", StringComparison.Ordinal);
        Check(hashPlace >= 0 && hashPlace < imdbPlace && imdbPlace < tmdbPlace && tmdbPlace < namePlace,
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
        Check(registryFile.Contains("string? osDownloadId = null)") || File.ReadAllText(Path.Combine(plugin, "Registry", "ContentHashRegistry.cs")).Contains("osDownloadId", StringComparison.Ordinal),
            "SR-21: the fetch writes the id of the fourth SourceInfo into its own field");

        // -----------------------------------------------------------------------------------------
        // (aj) SR-21: "Don't cache login traffic light. Not for subdl not for os." — the traffic light asks,
        //      it inherits no session.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
            Console.WriteLine("(aj) The login traffic light does not cache (SR-21)");

        string osStatusFile = File.ReadAllText(Path.Combine(plugin, "Sources", "Os", "OsStatus.cs"));
        string osClientFile = File.ReadAllText(Path.Combine(plugin, "Api", "OpenSubtitlesClient.cs"));
        string subdlStatusFile = File.ReadAllText(Path.Combine(plugin, "Sources", "Subdl", "SubdlStatus.cs"));
        Check(osStatusFile.Contains("AccountAsync(ct, freshSignIn: true)", StringComparison.Ordinal),
            "SR-21: the fourth SourceInfo really logs in on every check (no remembered token)");
        Check(osClientFile.Contains("AccountAsync(CancellationToken ct, bool freshSignIn = false)", StringComparison.Ordinal)
              && osClientFile.Contains("SignInAsync(force: freshSignIn, ct)", StringComparison.Ordinal),
            "SR-21: the path without cache is the login path itself (force instead of remembered session)");
        Check(subdlStatusFile.Contains("await _client.LoginAsync(ct)", StringComparison.Ordinal),
            "SR-21: subdl.com asks anyway on every check — the login there is not behind a cache");
        Check(!osStatusFile.Contains("freshSignIn: false", StringComparison.Ordinal),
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
        TimeSpan Z(int windowList, double w) => (TimeSpan)offsetFor.Invoke(null, new object[] { windowList, w })!;

// SR-24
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

// SR-29
        string manifestText = File.ReadAllText(Path.Combine(root, "manifest.json"));
        Check(manifestText.Contains("subsource.net", StringComparison.Ordinal),
            "SR-29: the catalog overview in manifest.json names the fifth SourceInfo");
        string readmeText = File.ReadAllText(Path.Combine(root, "README.md"));
        Check(readmeText.Contains("subsource.net key", StringComparison.Ordinal)
              && readmeText.Contains("Free API key after registration at subsource.net.", StringComparison.Ordinal),
            "SR-29: the README lists the key of the fifth SourceInfo as a separate step");

// SR-40
        string registryText = File.ReadAllText(Path.Combine(plugin, "Registry", "ContentHashRegistry.cs"));
        int ssMarkers = System.Text.RegularExpressions.Regex.Matches(
            registryText, @"WriteTrackMark\([^;]*SourceStore\.Subsource").Count;
        Check(ssMarkers >= 2,
            "SR-40: both branches (embed and sidecar) write the mark of the fifth SourceInfo",
            ssMarkers + " Stelle(n)");

        var markSidecar = typeof(Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry)
            .GetMethod("MarkSidecar")!;
        var markEmbed = typeof(Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry)
            .GetMethod("MarkEmbed")!;
        Check(markSidecar.GetParameters().Any(z => z.Name == "ssDownloadId")
              && markEmbed.GetParameters().Any(z => z.Name == "ssDownloadId"),
            "SR-40: MarkSidecar and MarkEmbed accept the fetch token of the fifth SourceInfo");

        var pipelineText = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        int passedThrough = System.Text.RegularExpressions.Regex.Matches(pipelineText, @"ssDownloadId: origin").Count;
        Check(passedThrough >= 4
              && pipelineText.Contains("Data.SourceStore.Subsource", StringComparison.Ordinal),
            "SR-40: the flow passes the token through all four mark locations and the origin knows the SourceInfo",
            passedThrough + " Stelle(n)");

        var wirdAusgesessen = b.GetMethod("IsWaitedOut", new[] { typeof(int) })!;
        bool A(int windowList) => (bool)wirdAusgesessen.Invoke(null, new object[] { windowList })!;
        Check(A(60) && !A(3600) && !A(86400),
            "SR-24: only the minute window is waited out — hour and day pause the SourceInfo");

        Check(Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceEngine.Seat.CanQuota,
            "SR-24: the fifth SourceInfo has a readable quota (CanQuota) — the run asks it before the call");

        var clientTyp = typeof(Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceClient);

        var hoursGrace898 = b.GetMethod("HourRecoveryOffset", new[] { typeof(double) });
        bool HoursGraceFits898 = hoursGrace898 is not null
            && Enumerable.Range(0, 200).All(i =>
            {
                var attempt = (TimeSpan)hoursGrace898.Invoke(null, new object[] { i / 200d })!;
                return attempt >= TimeSpan.FromMinutes(5) && attempt <= TimeSpan.FromMinutes(35);
            });
        var anchor898 = b.GetMethod("HourRecoveryAnchor", new[] { typeof(TimeProvider) });
        bool AnchorFits898 = false;
        if (anchor898 is not null)
        {
            var probe = (DateTime)anchor898.Invoke(null, new object[] { TimeProvider.System })!;
            var nextOneFull = TimeProvider.System.GetUtcNow().UtcDateTime.Date
                .AddHours(TimeProvider.System.GetUtcNow().UtcDateTime.Hour + 1);
            AnchorFits898 = probe == nextOneFull.AddHours(1);
        }

        Check(HoursGraceFits898 && AnchorFits898
              && b.GetMethod("QuotaJitterMinutes", new[] { typeof(string), typeof(string) }) is not null
              && b.GetMethod("HourFireAt", new[] { typeof(TimeProvider), typeof(double) }) is null,
            "SR-24: the hour carries 5 minutes plus up to 30 minutes jitter (5..35) and anchors on the full hour after next");
        var dayGrace = b.GetMethod("DayRecoveryOffset", new[] { typeof(double) })!;
        TimeSpan T(double w) => (TimeSpan)dayGrace.Invoke(null, new object[] { w })!;
        // SR-24: the fifth source has its own window (15..45 min), the others stay at 30..300.
        Check(T(0.0) == TimeSpan.FromMinutes(15) && T(0.999999) >= TimeSpan.FromMinutes(44) && T(0.999999) <= TimeSpan.FromMinutes(45),
            "SR-24: the fire of the fifth SourceInfo after an exhausted DAY budget carries 15 to 45 minutes extra",
            T(0.0).TotalMinutes + " .. " + T(0.999999).TotalMinutes);

        var fireMethod = b.GetMethod("DayFireAt")!;
        var clockFester = TimeProvider.System;
        var fireUtc = (DateTime)fireMethod.Invoke(null, new object[] { clockFester, 0.0 })!;
        var midnight = clockFester.GetUtcNow().UtcDateTime.Date.AddDays(1);
        Check(fireUtc.Date == midnight && fireUtc >= midnight.AddMinutes(15) && fireUtc <= midnight.AddMinutes(45),
            "SR-24: the day fire of the fifth SourceInfo is set at the next UTC midnight plus 15..45 min",
            fireUtc.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) + " UTC");

        bool hasPot = clientTyp.GetNestedType("SubsourceQuota") is not null
                       && clientTyp.GetMethod("CountersAsync") is not null;
        Check(hasPot,
            "SR-24: the client reads the two big pots (x-ratelimit-remaining-hour/-day) in a separate call");

// SR-24
        string pipeline835 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        int hoursBranch = pipeline835.IndexOf("if (read == QuotaRead.Paused)", StringComparison.Ordinal);
        string hoursBlock = hoursBranch >= 0 ? pipeline835.Substring(hoursBranch, 900) : string.Empty;
        Check(hoursBlock.Length > 0
              && hoursBlock.Contains("MarkSourceDead(source, immediate: true)", StringComparison.Ordinal)
              && !hoursBlock.Contains("ScheduleRecoveryFire", StringComparison.Ordinal),
            "SR-24: the pause branch removes the SourceInfo from the run and does not create a fire itself");

// SR-24
        Check(pipeline835.Contains("ScheduleQuotaRecoveryFire(", StringComparison.Ordinal)
              && pipeline835.Contains("readCounts.Window,", StringComparison.Ordinal)
              && pipeline835.Contains("fetchPot.Window,", StringComparison.Ordinal),
            "SR-24/SR-24: the window of the answer decides the fire pot — hour into its own hour fire, day into the coordination");

// SR-23
        Check(pipeline835.Contains("private const int FailuresUntilOutage", StringComparison.Ordinal)
              && pipeline835.Contains("FailuresUntilOutage = 3", StringComparison.Ordinal),
            "SR-23: a Server-ErrorMessage costs one of three strikes, not the whole run");

        Check(pipeline835.Contains("reason.Kind is Sources.SourceFault.RateLimited or Sources.SourceFault.AuthFailed", StringComparison.Ordinal),
            "SR-23: silent (brake, rejected key) still throws the SourceInfo out of the run immediately");
        int errorBranch = pipeline835.IndexOf("int striche = Dash(name);", StringComparison.Ordinal);
        string errorBlock = errorBranch >= 0
            ? pipeline835.Substring(Math.Max(0, errorBranch - 400), Math.Min(1000, pipeline835.Length - Math.Max(0, errorBranch - 400)))
            : string.Empty;
        Check(errorBlock.Length > 0
              && errorBlock.Contains("if (answer.Fault is { Kind: Sources.SourceFault.Transient }", StringComparison.Ordinal)
              && errorBlock.Contains("if (striche >= FailuresUntilOutage)", StringComparison.Ordinal),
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

// SR-23
        string subsourceStatus = File.ReadAllText(Path.Combine(plugin, "Sources", "Subsource", "SubsourceStatus.cs"));
        Check(!subsourceStatus.Contains("if (pot.Status is < 200 or >= 300)", StringComparison.Ordinal),
            "SR-23: no status filter before reading the pots — a 429 names its numbers");

        int counterBranch = subsourceStatus.IndexOf("if (pot.HourRemaining is null && pot.DayRemaining is null)", StringComparison.Ordinal);
        string counterBlock = counterBranch >= 0 ? subsourceStatus.Substring(counterBranch, 700) : string.Empty;
        Check(counterBlock.Length > 0
              && counterBlock.Contains("SourceQuotaState.Unreadable", StringComparison.Ordinal)
              && counterBlock.Contains("KeepsQuota = true", StringComparison.Ordinal)
              && counterBlock.Contains("no hour or day counter in this answer", StringComparison.Ordinal),
            "SR-23: only an answerValue without a pot is unreadable — and it keeps its line");

        string subsourceClient = File.ReadAllText(Path.Combine(plugin, "Sources", "Subsource", "SubsourceClient.cs"));
        Check(subsourceClient.Contains("NumberOf(Header(response, \"x-ratelimit-remaining-hour\"))", StringComparison.Ordinal)
              && subsourceClient.Contains("NumberOf(Header(response, \"x-ratelimit-remaining-day\"))", StringComparison.Ordinal)
              && subsourceClient.Contains("NumberOf(Header(response, \"x-ratelimit-limit-hour\"))", StringComparison.Ordinal)
              && subsourceClient.Contains("NumberOf(Header(response, \"x-ratelimit-limit-day\"))", StringComparison.Ordinal),
            "SR-23: remainder and limit of both big pots are readCounts independently of the status code");

        int paused = pipeline835.IndexOf("if (read == QuotaRead.Paused)", StringComparison.Ordinal);
        string pausedBlock = paused >= 0 ? pipeline835.Substring(paused, 900) : string.Empty;
        Check(pausedBlock.Contains("MarkSourceDead(source, immediate: true)", StringComparison.Ordinal)
              && pausedBlock.Contains("reports itself paused", StringComparison.Ordinal),
            "SR-23: a reported pause removes the SourceInfo from the run instead of collecting 429 after 429");

        int pausedBranch = subsourceStatus.IndexOf("if (pot.HourRemaining is 0 && pot.DayRemaining is not 0)", StringComparison.Ordinal);
        string pausedSource = pausedBranch >= 0 ? subsourceStatus.Substring(pausedBranch, 2800) : string.Empty;
        Check(pausedSource.Contains("Limit: (forDownload ? pot.DayLimit : pot.HourLimit) ?? 0", StringComparison.Ordinal)
              && pausedSource.Contains("Remaining: (forDownload ? pot.DayRemaining : pot.HourRemaining) ?? 0", StringComparison.Ordinal)
              && subsourceStatus.Contains("Limit: forDownload ? (pot.DayLimit ?? 0) : (pot.HourLimit ?? 0)", StringComparison.Ordinal),
            "SR-23: number and limit also come from the pot of the requested direction in the hour and spent branches");

// SR-23
        Check(pipeline835.Contains("var questionList = new List<(string langCode, bool Variant)>()", StringComparison.Ordinal)
              && pipeline835.Contains("foreach (string l in missing) { questionList.Add((l, false)); }", StringComparison.Ordinal)
              && pipeline835.Contains("foreach (string l in variantMissing) { questionList.Add((l, true)); }", StringComparison.Ordinal),
            "SR-23: the ladder asks per SourceInfo the missing LanguageList AND the missing variants");

        Check(pipeline835.Contains("if (_config.DownloadHearingImpaired)", StringComparison.Ordinal),
            "SR-23: the variant pass follows the HI switch of the settings");

        Check(pipeline835.Contains("hearingImpaired: variant ? true : null", StringComparison.Ordinal),
            "SR-23: in the variant pass the additional source asks its HI pool (hi=1)");

        Check(pipeline835.Contains("hiTarget.AddRange(regular);", StringComparison.Ordinal)
              && pipeline835.Contains("return new List<SubtitleCandidate>();", StringComparison.Ordinal),
            "SR-23: what the HI pool delivers lands in the variant basket of the SourceInfo, not in the regular list");

        Check(pipeline835.Contains("bool onlyVariants = false;", StringComparison.Ordinal)
              && pipeline835.Contains("if (!_config.DownloadHearingImpaired || variantMissing.Count == 0)", StringComparison.Ordinal)
              && pipeline835.Contains("onlyVariants = true;", StringComparison.Ordinal),
            "SR-23: an additional source is asked even when ONLY the variant is missing — otherwise the ladder fails");

// SR-25
        string srtWithBannern = string.Join("\n", new[]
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

        var (withoutBanner, entfernt877) = Jellyfin.Plugin.SubScribe.Qa.QaGates.StripBanners(srtWithBannern);
        Check(entfernt877 == 1 && !withoutBanner.Contains("www.tvsubtitles.net", StringComparison.Ordinal),
            "SR-25: exactly the collection page banner line is dropped");
        Check(withoutBanner.Contains("-=bbs.example.com=-", StringComparison.Ordinal)
              && withoutBanner.Contains("00:20:46,070", StringComparison.Ordinal),
            "SR-25: the foreign advertisement and the dialog remain unchanged afterwards");
        Check(withoutBanner.StartsWith("1\n", StringComparison.Ordinal)
              && !withoutBanner.Contains("\n5\n", StringComparison.Ordinal),
            "SR-25: after removal the cues are renumbered (1..4)");

        var stats877 = Jellyfin.Plugin.SubScribe.Qa.QaGates.ParseSrt(srtWithBannern);
        Check(stats877 != null && stats877.CueCount == 4 && stats877.Monotonic,
            "SR-25: the banner line is invisible to the gate anyway because of its crooked time line");

// SR-25
        Check(pipeline835.Contains("private byte[]? PrepareFetchedBytes(", StringComparison.Ordinal)
              && pipeline835.Split("= PrepareFetchedBytes(").Length - 1 == 2,
            "SR-25: Korrektur und Bannerbereinigung sitzen an einer Stelle (Tor-Eingang, HI-Zweig)");
        Check(!pipeline835.Contains("StripSiteBanner", StringComparison.Ordinal)
              && pipeline835.Contains("banner line(s) of the aggregator page removed", StringComparison.Ordinal),
            "SR-25: the four old call sites are gone, the log line per FileEntry remains");

// SR-25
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

// SR-25
        string srtWithAddic7ed = string.Join("\n", new[]
        {
            "1", "00:00:04,100 --> 00:00:06,200", "We bury what we find", "",
            "2", "00:21:30,000 --> 00:21:32,000", "Se7enOfNin9 for addic7ed.com", "",
        });
        var (withoutAddic7ed, entfernt882) = Jellyfin.Plugin.SubScribe.Qa.QaGates.StripBanners(srtWithAddic7ed);
        Check(Jellyfin.Plugin.SubScribe.Qa.QaGates.IsBannerCue("Se7enOfNin9 for addic7ed.com")
              && entfernt882 == 1
              && !withoutAddic7ed.Contains("addic7ed.com", StringComparison.Ordinal)
              && withoutAddic7ed.Contains("We bury what we find", StringComparison.Ordinal),
            "SR-25: the addic7ed.com credit line is also dropped, the dialogue remains");

// SR-25
        const string F2MLine = "<font color=#ff0000>[ wWw.F2M.Top ]</font></font></b>";
        string srtWithF2m = string.Join("\n", new[]
        {
            "1", "00:00:04,100 --> 00:00:06,200", "We bury what we find", "",
            "2", "00:21:30,000 --> 00:21:32,000", F2MLine, "",
        });
        var (withoutF2m, entfernt934) = Jellyfin.Plugin.SubScribe.Qa.QaGates.StripBanners(srtWithF2m);
        Check(Jellyfin.Plugin.SubScribe.Qa.QaGates.IsBannerCue(F2MLine)
              && entfernt934 == 1
              && !withoutF2m.Contains("F2M.Top", StringComparison.OrdinalIgnoreCase)
              && withoutF2m.Contains("We bury what we find", StringComparison.Ordinal),
            "SR-25: the f2m.top banner line is dropped, the dialogue remains",
            "entfernt=" + entfernt934);
        Check(!Jellyfin.Plugin.SubScribe.Qa.QaGates.IsBannerCue("We bury what we find"),
            "SR-25: a dialogue line is not a banner");

// SR-26
        Check(pipeline835.Split("GC.GetTotalAllocatedBytes(precise: true)").Length - 1 >= 2,
            "SR-26: allocation is readCounts at run start and run end, not estimated");
        Check(pipeline835.Contains("memory: one run allocated", StringComparison.Ordinal)
              && pipeline835.Contains("MB/item", StringComparison.Ordinal),
            "SR-26: the line states the run allocation and divides it by the item");
        Check(pipeline835.Contains("GC.GetTotalMemory(forceFullCollection: false)", StringComparison.Ordinal)
              && pipeline835.Contains("WorkingSet64", StringComparison.Ordinal),
            "SR-26: besides allocation, living heap and working set of the process are shown");

        int memoryIdx = pipeline835.IndexOf("memory: one run allocated", StringComparison.Ordinal);
        string memorySurroundings = memoryIdx > 200 ? pipeline835.Substring(memoryIdx - 200, 200) : string.Empty;
        Check(memorySurroundings.Contains("LogUtil.Debug(", StringComparison.Ordinal),
            "SR-26: the line is logged at Debug and therefore only appears in debug mode");

// RS-22_T, SR-28
        string reportStore = File.ReadAllText(Path.Combine(plugin, "Data", "ReportStore.cs"));
        string reportReset = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeReset.cs"));
        string reportRefresh = File.ReadAllText(Path.Combine(plugin, "ScheduledTasks", "ScribeDatabaseRefreshTask.cs"));
        string reportRegistrator = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "PluginServiceRegistrator.cs"));

        Check(reportStore.Contains("sub-scribe-reports.sqlite", StringComparison.Ordinal)
              && reportStore.Contains("CREATE TABLE IF NOT EXISTS report_job", StringComparison.Ordinal),
            "SR-28: the report jobs live in their OWN FileEntry with their own schema");
        Check(reportStore.Contains("RetentionDays = 65", StringComparison.Ordinal)
              && reportStore.Contains("DELETE FROM report_job WHERE expires_at <= $now", StringComparison.Ordinal),
            "SR-28: Vorhaltezeit 65 Tage fuer jeden Zustand, Aufraeumen ueber expires_at");
        Check(reportStore.Contains("dedupe_key", StringComparison.Ordinal)
              && reportStore.Contains("member", StringComparison.Ordinal)
              && reportStore.Contains("CHECK (category IN ('not_a_subtitle','other','wrong_release_info'))", StringComparison.Ordinal),
            "SR-28: one finding per FileEntry — key with member name, only the three defined categories");
        Check(reportStore.Contains("StateDone = \"done\"", StringComparison.Ordinal)
              && reportStore.Contains("reported_at = $at", StringComparison.Ordinal),
            "SR-28: a report is only marked done with reported_at, i.e. after the SourceInfo is accepted");
        Check(!pipeline835.Contains("_pendingReports", StringComparison.Ordinal)
              && pipeline835.Contains("private readonly Data.ReportStore _reports", StringComparison.Ordinal)
              && pipeline835.Contains("IReadOnlyList<Data.ReportJob> due = _reports.Due(now)", StringComparison.Ordinal),
            "SR-28: the flush reads the jobs from the database, not from a run field list");
        Check(pipeline835.Contains("QueueReportForMember(", StringComparison.Ordinal)
              && pipeline835.Contains("QueueReportForMember(cand, lang, mediaPath, item, firstEntry, firstFinding)", StringComparison.Ordinal),
            "SR-28: an accepted sister file does not revoke the finding for the broken FileEntry");
        Check(pipeline835.Contains("hiDl.Skipped || hiDl.NoRequest", StringComparison.Ordinal),
            "SR-28: the HI branch books 'no request made' as Skip, not as Reject (SR-41/SR-41)");
        Check(reportReset.Contains("scope.Equals(\"reports\"", StringComparison.Ordinal)
              && reportReset.Contains("ClearReportStore()", StringComparison.Ordinal),
            "SR-28: reset includes the report database — scope reports and scope all");
        Check(reportRefresh.Contains("PurgeExpired(DateTime.UtcNow)", StringComparison.Ordinal)
              && reportRefresh.Contains("messages.Counts()", StringComparison.Ordinal),
            "SR-28: the refresh task maintains the report database even without a download run");
        Check(reportRegistrator.Contains("new Data.ReportStore(", StringComparison.Ordinal),
            "SR-28: the run receives the report inventory as its own dependency, not as a field list");
        Check(pipeline835.Contains("private readonly HashSet<string> _duplicatesInRun", StringComparison.Ordinal)
              && pipeline835.Contains("_duplicatesInRun.Add(key);", StringComparison.Ordinal)
              && pipeline835.Contains("RememberKnownContent(hi, mediaPath);", StringComparison.Ordinal),
            "SR-28: a duplicate discarded as known blocks the candidate for the rest of the run (since UP-41 additionally 65 days)");
        Check(pipeline835.Contains("if (_duplicatesInRun.Contains(CandidateKey(hi)))", StringComparison.Ordinal)
              && pipeline835.Contains("its content was already fetched once in this run (SR-28)", StringComparison.Ordinal),
            "SR-28: the run lock happens BEFORE the wasVerified fetch — no second request, a Skip instead of Reject");

// RS-10, SR-24
        int dayGuardIndex = pipeline835.IndexOf("response = await _sources.QuotaAsync(key, forDownload: true, ct)", StringComparison.Ordinal);
        int exhaustedIndex = pipeline835.IndexOf("response.State is not Sources.SourceQuotaState.Spent || response.ResetAtUtc is not { } deadlineValue", StringComparison.Ordinal);
        Check(dayGuardIndex > 0 && exhaustedIndex > dayGuardIndex,
            "RS-10: if the requested direction is free, the search watcher reads the DAILY window of the same SourceInfo afterwards — before the exhaustion check");
        Check(pipeline835.Contains("if (response.State is not Sources.SourceQuotaState.Spent)\n        {\n            try\n            {\n                response = await _sources.QuotaAsync(key, forDownload: true, ct)", StringComparison.Ordinal),
            "RS-10: the after-check depends on exactly the condition that caused the exit soFar");
        Check(pipeline835.Contains("ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleQuotaRecoveryFire(\n            upload: false,\n            deadlineValue.UtcDateTime,\n            response.Window,", StringComparison.Ordinal),
            "RS-10: voting happens with the WINDOW of the response — the daily deadline thus lands in the daily pot");
        var ssTagesfrist = new DateTime(2026, 12, 7, 8, 9, 54, DateTimeKind.Utc);
        var osTagesfrist = new DateTime(2026, 12, 6, 23, 59, 59, DateTimeKind.Utc);
        Check(Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.LaterFire(osTagesfrist, ssTagesfrist) == ssTagesfrist
              && Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.LaterFire(ssTagesfrist, osTagesfrist) == ssTagesfrist,
            "RS-10: with the measured deadlines subsource (07.12. 08:09 UTC) wins against os (06.12. 23:59 UTC) — both orders");

// RS-06
        Check(pipeline835.Contains("private void MarkSourceDead(string key, bool immediate = false)", StringComparison.Ordinal)
              && pipeline835.Contains("strike {Strike} of {Limit}, the source keeps its place (RS-06)", StringComparison.Ordinal),
            "RS-06: the non-answerValue costs one of three strikes, the SourceInfo keeps its place");
        int ladder927 = pipeline835.IndexOf("if (striche < FailuresUntilOutage)", StringComparison.Ordinal);
        int tot927 = pipeline835.IndexOf("_sourcesDead.Add(key)", StringComparison.Ordinal);
        Check(ladder927 > 0 && tot927 > ladder927,
            "RS-06/: first the ladder (strike 1, 2), then on the third strike the out for the run — without forced pause");
        Check(pipeline835.Contains("MarkSourceDead(source, immediate: true);", StringComparison.Ordinal),
            "RS-06: an exhausted quota and a self-reported pause remain at the immediate out (SR-28/SR-24)");
        Check(pipeline835.Contains("immediate: reason.Kind is Sources.SourceFault.AuthFailed || quotaConfirmed", StringComparison.Ordinal),
            "RS-06: in search only a rejected key or a CONFIRMED exhausted quota removes the SourceInfo immediately");
        // Anchor on CODE: the guard that asks „confirmed spent?" and the `return false` behind it, both
        // INSIDE GuardSearchQuotaAsync and both BEFORE the recovery vote.
        int wache927 = pipeline835.IndexOf("private async Task<bool> GuardSearchQuotaAsync", StringComparison.Ordinal);
        int bestaetigt927 = pipeline835.IndexOf("if (response.State is not Sources.SourceQuotaState.Spent || response.ResetAtUtc is not { } deadlineValue)", StringComparison.Ordinal);
        int fire927 = pipeline835.IndexOf("ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleQuotaRecoveryFire(", wache927, StringComparison.Ordinal);
        Check(wache927 > 0 && bestaetigt927 > wache927 && fire927 > bestaetigt927
              && pipeline835[bestaetigt927..fire927].Contains("return false;", StringComparison.Ordinal),
            "RS-06: the watcher now says whether the quota is confirmed exhausted — otherwise the SourceInfo no longer drops out");

// SR-23
        string backoff875 = File.ReadAllText(Path.Combine(plugin, "Sources", "Subsource", "SubsourceBackoff.cs"));

        Check(backoff875.Contains("public static TimeSpan DayRecoveryOffsetOnce()", StringComparison.Ordinal)
              && backoff875.Contains("_dayOffsetOnce ??=", StringComparison.Ordinal),
            "SR-23: the addition of the daily fire is rolled ONCE per installation, not per response");

// SR-24, SR-42
        Check(subsourceStatus.Contains("ResetAtUtc: pot.ResetUtc is { } deadlineValue", StringComparison.Ordinal),
            "SR-42: the daily line carries the deadline of the SourceInfo literally — net, what it reports");

        Check(!subsourceStatus.Contains("DayRecoveryOffsetOnce()", StringComparison.Ordinal),
            "SR-42: the addition of 30..300 min no longer stands on the bar — the bar is net");

        string quota879 = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeQuotaService.cs"));
        string status881 = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeStatusController.cs"));
        string page = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));

// SR-42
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

        Check(subsourceStatus.Contains("if (!forDownload && pot.HourRemaining is not 0)", StringComparison.Ordinal),
            "SR-23: if only the DAY is empty, the hour line remains available and carries no fire");

// SR-24
        string coordinator = File.ReadAllText(Path.Combine(plugin, "ScheduledTasks", "ScribeSchedulerCoordinator.cs"));

        string backoff880 = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceBackoff.cs"));

        Check(pipeline835.Contains("ScheduleQuotaRecoveryFire(", StringComparison.Ordinal)
              && pipeline835.Contains("fetchPot.Window,", StringComparison.Ordinal),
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

// SR-24
        string settingsView899 = File.ReadAllText(Path.Combine(plugin, "Api", "SourceSettingsView.cs"));
// SR-24
        Check(pipeline835.Contains("if (reason.Kind is Sources.SourceFault.RateLimited && _searchQuotaRead.Add(bremsName))", StringComparison.Ordinal)
              && pipeline835.Contains("private async Task<bool> GuardSearchQuotaAsync(string key, CancellationToken ct)", StringComparison.Ordinal)
              && pipeline835.Contains("quotaConfirmed = await GuardSearchQuotaAsync(bremsName, ct)", StringComparison.Ordinal)
              && pipeline835.Contains("await _sources.QuotaAsync(key, forDownload: false, ct)", StringComparison.Ordinal)
              && pipeline835.Contains("ScheduleQuotaRecoveryFire(", StringComparison.Ordinal)
              && pipeline835.Contains("one recovery fire stands, {Fire} local (SR-24)", StringComparison.Ordinal),
            "SR-24/SR-24: an exhausted API-request SourceInfo sets a recovery fire — day on the reported deadline plus 30..240 min, hour into its own fire");

// SR-15
        var engineTypen901 = new[]
        {
            typeof(Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceEngine),
            typeof(Jellyfin.Plugin.SubScribe.Sources.Subdl.SubdlEngine),
            typeof(Jellyfin.Plugin.SubScribe.Sources.Tvst.TvstEngine),
        };
        var visibilityError = new List<string>();
        foreach (var typ in engineTypen901)
        {
            var explained = (System.Collections.IEnumerable?)typ
                .GetProperty("Declared", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)?
                .GetValue(null);
            if (explained is null) { continue; }
            var fieldList = explained.Cast<Jellyfin.Plugin.SubScribe.Sources.SourceField>().ToList();
            var kinds = fieldList.ToDictionary(f => f.Key, f => f.Kind, StringComparer.Ordinal);
            foreach (var field in fieldList)
            {
                if (field.VisibleWhen is not { } condition || !kinds.TryGetValue(condition.Field, out var art))
                {
                    continue;
                }

                bool fits = art == Jellyfin.Plugin.SubScribe.Sources.SourceFieldKind.Switch
                    ? condition.Value is "true" or "false"
                    : condition.Value is "set" or "not set";
                if (!fits)
                {
                    visibilityError.Add(typ.Name + "." + field.Key + " → " + condition.Field + " = \"" + condition.Value + "\"");
                }
            }
        }

        Check(visibilityError.Count == 0,
            "SR-15: every visibility condition speaks the language of its field (switch true/false, secret field set/not set)",
            string.Join("; ", visibilityError));

        Check(settingsView899.Contains("bool canUpload = engine.Capabilities.CanUpload;", StringComparison.Ordinal)
              && settingsView899.Contains("bool uploadDirection = canUpload &&", StringComparison.Ordinal)
              && settingsView899.Contains("bool moveDirection = uploadDirection || downloadDirection;", StringComparison.Ordinal),
            "SR-24: the participation traffic light only counts a direction if the SourceInfo has it — without upload direction it stays off at download");

        Check(pipeline835.Contains("hiBasket, variant, ct)", StringComparison.Ordinal),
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

        var engineWithSearch = Directory.GetFiles(sourcesDir, "*Engine.cs", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(f) is "SubsourceEngine.cs" or "SubdlEngine.cs" or "TvstEngine.cs"
                or "MsubEngine.cs" or "OsEngine.cs" or "Subf2mEngine.cs" or "WyzieEngine.cs"
                or "YtsEngine.cs" or "Addic7edEngine.cs")
            .ToList();
        Check(engineWithSearch.Count == 9, "SR-41: alle neun Engines gefunden (" + engineWithSearch.Count + ")");
        var withoutReport = new List<string>();
        foreach (var engineTyp in new[]
                 {
                     typeof(SubsourceEngine), typeof(SubdlEngine), typeof(TvstEngine),
                     typeof(MsubEngine), typeof(OsEngine), typeof(Subf2mEngine),
                     typeof(Addic7edEngine),
                 })
        {
            // Checked by TYPE, not by text: the self-disclosure is a nested type that carries the
            // interface — a text comparison would also let dead leftover code pass.
            bool reports = engineTyp
                .GetNestedTypes(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                .Any(t => typeof(ISourceDiagnostics).IsAssignableFrom(t));
            string source = File.ReadAllText(Path.Combine(
                sourcesDir,
                engineTyp.Name.Replace("Engine", string.Empty, StringComparison.Ordinal),
                engineTyp.Name + ".cs"));
            bool assignedOne = source.Contains("Diagnostics = new ", StringComparison.Ordinal);
            if (!reports || !assignedOne)
            {
                withoutReport.Add(engineTyp.Name);
            }

            Check(reports && assignedOne,
                "SR-41: " + engineTyp.Name + " reports the status of its own path",
                "Auskunft=" + reports + " assignedOne=" + assignedOne);
        }

        Check(withoutReport.Count == 0,
            "SR-41: no engine without self-disclosure — " + string.Join(", ", withoutReport));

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

        var packsField = SubsourceEngine.Declared.Single(f => f.Key == SubsourceEngine.FieldPacksEnabled);
        var preferField = SubsourceEngine.Declared.Single(f => f.Key == SubsourceEngine.FieldPreferSeasonZip);
        // SR-15: the previously required condition `VisibleWhen(packsEnabled, "set")` was written in the language of
        // secret fields and therefore NEVER fulfilled — the switch was invisible. It now stands without
        // condition, as with SubDL.com and tvsubtitles.net.
        Check(packsField.Kind == SourceFieldKind.Switch && packsField.Default == "true" && packsField.IsBadge
              && preferField.Kind == SourceFieldKind.Switch && preferField.Default == "true" && !preferField.IsBadge
              && preferField.Help is { Length: > 0 } && preferField.VisibleWhen is null,
            "SR-32: the fifth SourceInfo declares 'Packs' (badge, default on) and 'Prefer season pack' "
            + "(line, default on, with help text, without visibility condition) — the same keys and the same label as with SubDL and tvsubtitles",
            "packs=" + packsField.Default + "/badge=" + packsField.IsBadge
            + " prefer=" + preferField.Default + "/badge=" + preferField.IsBadge);

        var packSituation = Path.Combine(Path.GetTempPath(), "subsource-packs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(packSituation);
        var ssSchema = SubsourceEngine.Declared;
        var ssApi = new Dictionary<string, string> { ["apiKey"] = "key-for-the-probe" };
        var ssEnvelope = new SubsourcePacksFixture();

        SubsourceEngine PackEngine(Dictionary<string, string> values)
        {
            SourceWrite(packSituation, SubsourceEngine.SourceKey, ssSchema, values);
            var client = new SubsourceClient(new HttpClient(ssEnvelope), TimeProvider.System, NullLogger.Instance);
            var context = new SourceEngineContext(
                new HttpClient(ssEnvelope), NullLogger.Instance, TimeProvider.System);
            return new SubsourceEngine(
                context, SourceSettingsFile.Load(packSituation, SubsourceEngine.SourceKey, ssSchema), client);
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

        var ssSearch = new SourceSearchRequest
        {
            ImdbId = "tt7587890",
            Name = "The Rookie",
            IsSeries = true,
            Season = 1,
            Episode = 2,
            Languages = new[] { "deu" },
        };

        SourceSearchAnswer ssWith = ssAn.SearchAsync(ssSearch, CancellationToken.None).GetAwaiter().GetResult();
        SourceSearchAnswer ssWithout = ssPreferAus.SearchAsync(ssSearch, CancellationToken.None).GetAwaiter().GetResult();

        bool hasContainer = ssWith.Candidates.Any(c => c.IsPack && c.Handle.StartsWith("p:", StringComparison.Ordinal));
        bool hasSingle = ssWith.Candidates.Any(c => !c.IsPack && c.Handle.StartsWith("s:", StringComparison.Ordinal));
        bool withoutContainer = ssWithout.Candidates.All(c => !c.IsPack)
            && ssWithout.Candidates.Any(c => c.Handle.StartsWith("s:", StringComparison.Ordinal));

        Check(hasContainer && hasSingle,
            "SR-32: with preference the search delivers BOTH forms — the container (handle 'p:…') and the "
            + "Einzelfolge (Griff 's:…')",
            "candidates=" + ssWith.Candidates.Count + " containers=" + hasContainer + " single=" + hasSingle);
        Check(withoutContainer,
            "SR-32: without preference the container stays out and only the single episode gets through — "
            + "the question 'container or episode' is answered by the SourceInfo, not the flow",
            "candidates=" + ssWithout.Candidates.Count + " ohnecontainers=" + withoutContainer);
        Check(ssEnvelope.Searches == 2 && ssEnvelope.Pages == 2,
            "SR-32: switching off happens at the OFFER, not the network — both searches read the same page "
            + "(two title searches, two pages), only the container drops out of the answerValue",
            "Suchen=" + ssEnvelope.Searches + " Seiten=" + ssEnvelope.Pages);


// SR-24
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
        var roll902 = typeof(Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator)
            .GetMethod("StableOffset", BindingFlags.NonPublic | BindingFlags.Static);
        bool rollFits = false;
        string rollDetail = "Methode fehlt";
        if (roll902 is not null)
        {
            var basis = new DateTime(2026, 12, 5, 1, 0, 0, DateTimeKind.Utc);
            int a = (int)roll902.Invoke(null, new object[] { false, "day", basis, 30, 240 })!;
            int b2 = (int)roll902.Invoke(null, new object[] { false, "day", basis, 30, 240 })!;
            int c = (int)roll902.Invoke(null, new object[] { false, "hour", basis, 5, 35 })!;
            rollFits = a == b2 && a >= 30 && a <= 240 && c >= 5 && c <= 35;
            rollDetail = "Tag " + a + " (again " + b2 + ") / Stunde " + c + " Minuten";
        }

        Check(rollFits,
            "SR-24 (2): the roll hangs on the chosen point in time — the same deadline yields the same appointment, day 30..240, hour 5..35",
            rollDetail);

        var anchor902 = typeof(Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceBackoff)
            .GetMethod("HourRecoveryAnchor", BindingFlags.Public | BindingFlags.Static);
        bool anchorFits902 = false;
        string anchorDetail902 = "Methode fehlt";
        if (anchor902 is not null)
        {
            var clock1322 = new FesteClock902(new DateTimeOffset(2026, 12, 4, 13, 22, 0, TimeSpan.Zero));
            var anchorValue = (DateTime)anchor902.Invoke(null, new object[] { clock1322 })!;
            var expected = new DateTime(2026, 12, 4, 15, 0, 0, DateTimeKind.Utc);
            anchorFits902 = anchorValue == expected;
            anchorDetail902 = anchorValue.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) + " UTC";
        }

        Check(anchorFits902
              && Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.HourJitterLowMinutes == 5
              && Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.HourJitterHighMinutes == 35
              && coordinator.Contains("StableOffset(upload, \"hour\", basis, HourJitterLowMinutes, HourJitterHighMinutes)", StringComparison.Ordinal),
            "SR-24 (3): exhausted at 13:22 -> anchor 15:00 -> fire between 15:05 and 15:35",
            anchorDetail902);

        // (4) Separate pots: the hour fire writes ONLY the hour fields, and the tick reads both.
        int hoursMethod = coordinator.IndexOf("public void ScheduleHourRecoveryFire(bool upload, DateTime anchorUtc, string? source = null)", StringComparison.Ordinal);
        string hoursBody = hoursMethod >= 0 ? coordinator.Substring(hoursMethod, 2600) : string.Empty;
        int hoursEnd = hoursBody.IndexOf("private static int StableOffset", StringComparison.Ordinal);
        if (hoursEnd > 0)
        {
            hoursBody = hoursBody.Substring(0, hoursEnd);
        }

        Check(hoursBody.Length > 0
              && hoursBody.Contains("_hourFireDownloadUtc = fireUtc;", StringComparison.Ordinal)
              && hoursBody.Contains("_hourFireUploadUtc = fireUtc;", StringComparison.Ordinal)
              && !hoursBody.Contains("_recoveryFireDownloadUtc", StringComparison.Ordinal)
              && !hoursBody.Contains("_recoveryFireUploadUtc", StringComparison.Ordinal)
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
            "SR-24 (5): both pots survive a restart split — moment, reason, extent and vote basis");

        // (6) "Yes logging": every reading of the five pots is in the log, with window, verdict, numbers and appointment.
        string status902 = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceStatus.cs"));
        Check(status902.Contains("private async Task<SourceQuotaAnswer> QuotaCoreAsync(bool forDownload, CancellationToken ct)", StringComparison.Ordinal)
              && status902.Contains("\"[Sub Scribe] quota read: {Source} ({Direction}) — window {Window}, state {State}, {Remaining}/{Limit} left, next {Reset} UTC. {Reason}\"", StringComparison.Ordinal),
            "SR-24 (6): every quota reading logs a line with window, verdict, numbers, appointment and reason");

        Check(coordinator.Contains("var downHour = _hourFireDownloadUtc;", StringComparison.Ordinal)
              && coordinator.Contains("if (fireHour.HasValue && DateTime.UtcNow < fireHour.Value)", StringComparison.Ordinal)
              && coordinator.Contains("\"hourquota\" => \"subsource hourly window spent", StringComparison.Ordinal),
            "SR-24 (7): the workers line carries the hour fire langs — light on defer, appointment and its own reason");

// SR-24
        Check(Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceBackoff.DayLow == TimeSpan.FromMinutes(15)
              && Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceBackoff.DayHigh == TimeSpan.FromMinutes(45),
            "SR-24: the fifth SourceInfo rolls 15 to 45 minutes",
            "DayLow " + Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceBackoff.DayLow.TotalMinutes
            + " / DayHigh " + Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceBackoff.DayHigh.TotalMinutes);

// SR-24
        Check(Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.QuotaJitterLowMinutes == 30
              && Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.QuotaJitterHighMinutes == 240,
            "SR-24: the daily fires carry 30 to 240 minutes extra, after the vote");

        string coordinator880 = File.ReadAllText(Path.Combine(plugin, "ScheduledTasks", "ScribeSchedulerCoordinator.cs"));
        Check(coordinator880.Contains("public void ScheduleRecoveryFire(bool upload, DateTime resetUtc, int lowMinutes, int highMinutes, string? source = null)", StringComparison.Ordinal),
            "SR-24: the fire takes its limits as parameters, instead of knowing them");

        string pipeline881 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        Check(pipeline881.Contains("QuotaJitterHighMinutes", StringComparison.Ordinal)
              && pipeline881.Contains("QuotaJitterMinutes(source, quotaState.Window)", StringComparison.Ordinal),
            "SR-24: both windows are wired into the fetch — the answer's window first, otherwise 30..300");

// SR-27
        const string searchPage892 = "<a href=\"/tvshow-531.html\">Trinity (2009-2009)</a>"
            + "<a href=\"/tvshow-4272.html\">Trinity Blood (2005-2026)</a>";
        var hit892 = Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ParseShowSearchDetailed(searchPage892);

        Check(hit892.Count == 2 && hit892[0].FromYear == 2009 && hit892[0].ToYear == 2009,
            "SR-27: the page search's year range is readCounts — 531 carries 2009-2009",
            hit892.Count > 0 ? hit892[0].FromYear + "-" + hit892[0].ToYear : "no hit");

        Check(hit892.Count == 2 && hit892[0].Name == "Trinity" && hit892[1].Name == "Trinity Blood",
            "SR-27: the year range is NO longer in the name — otherwise the narrow comparison would find nothing",
            hit892.Count > 1 ? hit892[0].Name + " / " + hit892[1].Name : "?");

        var namesake = Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ResolveShowForYear(hit892, "Trinity", 2026);
        Check(namesake.Id is null && namesake.Reason is null,
            "SR-27/SR-46: a namesake that does not start in our first-air year leads to new creation",
            "id=" + (namesake.Id?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null")
            + " reason=" + (namesake.Reason ?? "no reason"));

        var ownYear = Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ResolveShowForYear(hit892, "Trinity Blood", 2005);
        Check(ownYear.Id == 4272 && ownYear.Reason is null,
            "SR-27/SR-46: if the hit starts in our year (2005), it remains the answerValue",
            (ownYear.Id?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null")
            + " / " + (ownYear.Reason ?? "no reason"));

        var spanWithoutHit = Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ResolveShowForYear(hit892, "Trinity Blood", 2026);
        Check(spanWithoutHit.Id is null && spanWithoutHit.Reason is null,
            "SR-27/SR-46: a span that contains our year but does not start with it is no hit");

        var silence = Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ResolveShowForYear(hit892, "Etwas anderes", 2026);
        Check(silence.Id is null && silence.Reason is null,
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
        var nearStart = UtcGuard.ToUtc(DateTime.SpecifyKind(DateTime.MinValue.AddMinutes(30), DateTimeKind.Local));
        Check(nearStart.Kind == DateTimeKind.Utc && nearStart.Year == 1,
            "SR-28: a time near the start of the range is readCounts instead of thrown",
            nearStart.ToString("o", System.Globalization.CultureInfo.InvariantCulture));

        var nearEnd = UtcGuard.ToUtc(DateTime.SpecifyKind(DateTime.MaxValue.AddMinutes(-30), DateTimeKind.Local));
        Check(nearEnd.Kind == DateTimeKind.Utc && nearEnd.Year == 9999,
            "SR-28: a time near the end of the range is readCounts instead of thrown",
            nearEnd.ToString("o", System.Globalization.CultureInfo.InvariantCulture));

        var usually = UtcGuard.ToUtc(new DateTime(2026, 12, 3, 12, 0, 9, DateTimeKind.Utc));
        Check(usually == new DateTime(2026, 12, 3, 12, 0, 9, DateTimeKind.Utc) && usually.Kind == DateTimeKind.Utc,
            "SR-28: an ordinary value stays unchanged — the watcher shifts nothing",
            usually.ToString("o", System.Globalization.CultureInfo.InvariantCulture));

        var alsOffset = UtcGuard.ToOffset(new DateTime(2026, 12, 3, 12, 0, 9, DateTimeKind.Utc));
        Check(alsOffset.Offset == TimeSpan.Zero && alsOffset.UtcDateTime == new DateTime(2026, 12, 3, 12, 0, 9, DateTimeKind.Utc),
            "SR-28: the offset is zero — the SourceInfo reads a time as point in time, not as local time",
            alsOffset.ToString("o", System.Globalization.CultureInfo.InvariantCulture));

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
        Console.WriteLine("sources: " + _checks + " CheckRunen (ST-26_T-ST-28_T, SR-12_T-SR-15_T4, SR-18_T-SR-32_T, ST-26-SR-28)");
        if (Failures.Count == 0)
        {
            Console.WriteLine(">>> SOURCES OK: " + _checks + " CheckRunen bestanden");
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
    /// debug stage" is measured and not just claimed.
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
    private sealed class AufzeichnerSource : ISourceEngine
    {
        /// <summary>Gets the requests the shell let through.</summary>
        public List<SourceSearchRequest> Requests { get; } = new();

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
            Requests.Add(request);
            var list = new List<SourceCandidate>
            {
                new("g3", "DEU", false, "Trockenserie S02E03", false) { Season = 2, Episode = 3 },
                new("g4", "DEU", false, "Trockenserie S02E04", false) { Season = 2, Episode = 4 },
                new("pack", "DEU", false, "Trockenserie S02", true) { Season = 2, Episode = 0 },
            };
            return Task.FromResult(new SourceSearchAnswer(list, null));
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

    private sealed class SlowSource : ISourceEngine
    {
        private int _calls;

        public int Calls => _calls;

        public SourceCapabilities Capabilities { get; } = new()
        {
            Key = "langsamequelle" + Guid.NewGuid().ToString("N")[..6],
            DisplayName = "Langsame Quelle",
        };

        public IReadOnlyList<SourceField> Fields { get; } = Array.Empty<SourceField>();

        public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            await Task.Delay(400, ct).ConfigureAwait(false);
            var list = new List<SourceCandidate> { new("l1", "DEU", false, "Langsam S01E01", false) };
            return new SourceSearchAnswer(list, null);
        }

        public Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
            => Task.FromResult(SourceFetchAnswer.Because(SourceFaultInfo.NotFound("Trockenlauf")));

        public Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
            => Task.FromResult(SourceSendAnswer.Failed("Trockenlauf"));

        public Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
            => Task.FromResult(SourceReportAnswer.Failed("Trockenlauf"));
    }

    private sealed class RigidSource : ISourceEngine
    {
        public const string Key = "pruefquelle";

        private readonly SourceSendAnswer _send;
        private readonly SourceReportAnswer _report;

        public RigidSource(SourceSendAnswer send, SourceReportAnswer report)
        {
            _send = send;
            _report = report;
        }

        public SourceCapabilities Capabilities { get; } = new()
        {
            Key = Key,
            DisplayName = "TestSource",
            CanUpload = true,
            CanReport = true,
        };

        public IReadOnlyList<SourceField> Fields { get; } = Array.Empty<SourceField>();

        public Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
            => Task.FromResult(SourceSearchAnswer.Empty);

        public Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
            => Task.FromResult(SourceFetchAnswer.Because(SourceFaultInfo.NotFound("CheckRun")));

        public Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
            => Task.FromResult(_send);

        public Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
            => Task.FromResult(_report);
    }

    /// <summary>
    /// ST-26 (c): the shape of our marks in a file — <c>[xxxx]</c> (four characters in square
    /// brackets) and <c>#yyyyy</c> (hash with digits).
    /// </summary>
    /// <param name="datei">The file.</param>
    /// <returns>The hits as <c>File:Line: Content</c>.</returns>
    private static IEnumerable<string> MarkersHit(string file)
    {
        string[] lines = File.ReadAllLines(file);
        var muster = new[]
        {
            new System.Text.RegularExpressions.Regex(@"\[[0-9a-z]{4}\]"),
            new System.Text.RegularExpressions.Regex(@"#\d{4,}"),
        };
        for (int i = 0; i < lines.Length; i++)
        {
            if (muster.Any(m => m.IsMatch(lines[i])))
            {
                yield return Path.GetFileName(file) + ":" + (i + 1).ToString() + ": " + lines[i].Trim();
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
    private static async Task CompareAsync(string root)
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

        List<SubtitleCandidate>? oldSubdl = await subdlClient.SearchSubtitlesAsync(
            "tt1234567", null, 1, 2, "EN,DE", 20, CancellationToken.None, 5, hearingImpaired: false)
            .ConfigureAwait(false);
        SourceSearchAnswer newSubdl = await subdlEngine.SearchAsync(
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

        static string CandidateText(string handle, string language, bool hi, string release, bool pack,
            int season, int episode, string? entry, string? report, string? address, double fps, long downloads)
            => string.Join("|",
                handle, language, hi ? "HI" : "—", release, pack ? "PACK" : "EINZEL",
                season.ToString(), episode.ToString(), entry ?? "—", report ?? "—",
                address ?? "—", fps.ToString("0.###"), downloads.ToString());

        var oldSubdlLines = (oldSubdl ?? new List<SubtitleCandidate>())
            .Select(c => CandidateText(
                string.IsNullOrEmpty(c.NId) ? "u:" + c.Url : "n:" + c.NId,
                // SR-15: the engine outputs the language in ISO (ST-26 applied to handle and fields,
                // not to the spelling of the language) — the raw API candidate is treated the same way here.
                Jellyfin.Plugin.SubScribe.Sources.SourceNeutral.CandidateLanguage(c.Language),
                c.HearingImpaired, c.ReleaseName, c.FullSeason || c.UnpackFiles.Count > 0,
                c.Season, c.Episode, c.SubdlId, c.NId, c.Url, c.Fps, c.DownloadCount))
            .ToList();
        var newSubdlLines = newSubdl.Candidates
            .Select(c => CandidateText(
                c.Handle, c.Language, c.HearingImpaired, c.ReleaseName, c.IsPack,
                c.Season, c.Episode, c.EntryId, c.ReportId, c.Address, c.Fps, c.Downloads))
            .ToList();

        Check(oldSubdl is not null && newSubdl.Fault is null,
            "ST-26 (a): both ways get through — no ErrorMessage on either side",
            oldSubdl is null ? "old way: no answer" : "old way ok, new way ok");
        Check(oldSubdlLines.SequenceEqual(newSubdlLines),
            "ST-26 (a): the search delivers the SAME candidates via the engine — handle, language, HI, release, pack, season/episode, ids, frame rate, downloads",
            "alt " + oldSubdlLines.Count + " / neu " + newSubdlLines.Count
            + (oldSubdlLines.SequenceEqual(newSubdlLines) ? string.Empty : " | " + string.Join(" || ", oldSubdlLines.Zip(newSubdlLines).Where(p => p.First != p.Second).Select(p => p.First + " ≠ " + p.Second))));

        var oldPack = (oldSubdl ?? new List<SubtitleCandidate>())
            .SelectMany(c => c.UnpackFiles.Select(f => f.Name + "/" + f.Season + "/" + f.Episode + "/" + f.HearingImpaired))
            .ToList();
        var newPack = newSubdl.Candidates
            .SelectMany(c => c.Members.Select(f => f.FileName + "/" + f.Season + "/" + f.Episode + "/" + f.HearingImpaired))
            .ToList();
        Check(oldPack.SequenceEqual(newPack) && newPack.Count == 2,
            "ST-26 (a): the members of a container travel completely langs — name, season, episode and the HI mark of EACH FileEntry",
            string.Join(", ", newPack));

        Check(newSubdl.Candidates.Any(c => c.Handle.StartsWith("u:", StringComparison.Ordinal))
              && newSubdl.Candidates.Count == (oldSubdl?.Count ?? 0),
            "ST-26 (a): an entry without an id does NOT drop out — it gets the address handle",
            string.Join(", ", newSubdl.Candidates.Select(c => c.Handle)));

        // ---- SubDL: Holen (ZIP-Fixture) ----------------------------------------------------------
        DownloadOutcome oldFetch = await subdlClient
            .DownloadV2FileAsync("Nj3hP7BQDw", CancellationToken.None, 1, 2, null)
            .ConfigureAwait(false);
        SourceFetchAnswer newFetch = await subdlEngine
            .FetchAsync(new SourceFetchRequest("n:Nj3hP7BQDw", 2) { Season = 1 }, CancellationToken.None)
            .ConfigureAwait(false);

        Check(oldFetch.Content is { Length: > 0 } oldBytes
              && newFetch.HasBytes
              && oldBytes.AsSpan().SequenceEqual(newFetch.Bytes),
            "ST-26 (b): fetching delivers the SAME bytes via the engine",
            oldFetch.Content is null ? "alter Weg: nichts" : oldFetch.Content.Length + " B / " + newFetch.Bytes.Length + " B");
        Check(string.Equals(oldFetch.Member, newFetch.FileName, StringComparison.Ordinal)
              && string.Equals(newFetch.RemoteId, "Nj3hP7BQDw", StringComparison.Ordinal),
            "ST-26 (b): the same name in the container and the same foreign id (for `reference`)",
            (oldFetch.Member ?? "—") + " / " + newFetch.FileName + " / " + newFetch.RemoteId);
        Check(newFetch.ContentHash == SourceNeutral.ContentHash(newFetch.Bytes)
              && newFetch.Status == 200,
            "ST-26 (b): the content hash describes exactly these bytes, the status is that of the SourceInfo",
            newFetch.Status + "/" + newFetch.ContentHash[..12] + "…");

        // ---- tvsubtitles.net: search and fetch via the recorded pages ----------------------
        string tvFixtures = Path.Combine(root, "scripts/tests/tvsubtitles/fixtures");
        var tvOldClient = new TvSubtitlesClient(new HttpClient(new TvstFixture(tvFixtures)));
        var tvOldPath = new TvSubtitlesDownloadEndpoint(tvOldClient);
        var tvNewClient = new TvSubtitlesClient(new HttpClient(new TvstFixture(tvFixtures)));
        var tvNewEngine = new TvstEngine(
            tvNewClient,
            new SourceEngineContext(new HttpClient(), NullLogger.Instance, TimeProvider.System, Tvst: tvNewClient),
            seasonPacks: true);

        var tvQuery = new SubtitleQuery("The Sample", null, null, 2, 24, "en");
        System.Collections.Generic.IReadOnlyList<SubtitleHit> tvOld = await tvOldPath
            .SearchAsync(tvQuery, CancellationToken.None).ConfigureAwait(false);
        SourceSearchAnswer tvNew = await tvNewEngine.SearchAsync(
            new SourceSearchRequest
            {
                Name = "The Sample",
                IsSeries = true,
                Season = 2,
                Episode = 24,
                Languages = new[] { "EN" },
            },
            CancellationToken.None).ConfigureAwait(false);

        Check(tvOld.Count > 0 && tvOld.Count == tvNew.Candidates.Count
              && tvOld.Select(h => h.Id).SequenceEqual(tvNew.Candidates.Select(c => c.Handle))
              && tvOld.Select(h => h.HearingImpaired).SequenceEqual(tvNew.Candidates.Select(c => c.HearingImpaired))
              && tvOld.Select(h => h.Release).SequenceEqual(tvNew.Candidates.Select(c => c.ReleaseName)),
            "ST-26 (a): tvsubtitles.net delivers the same entries via the engine — id, HI mark and release name, in the same order",
            tvOld.Count + " / " + tvNew.Candidates.Count + ": "
            + string.Join(", ", tvNew.Candidates.Select(c => c.Handle + "/" + c.ReleaseName)));

        SubtitlePayload? tvOldBytesRead = await tvOldPath.FetchAsync(tvOld[0], CancellationToken.None).ConfigureAwait(false);
        SubtitlePayload tvOldBytes = tvOldBytesRead ?? new SubtitlePayload(string.Empty, Array.Empty<byte>(), string.Empty);
        SourceFetchAnswer tvNewBytes = await tvNewEngine
            .FetchAsync(new SourceFetchRequest(tvNew.Candidates[0].Handle), CancellationToken.None)
            .ConfigureAwait(false);
        Check(tvOldBytes is not null && tvNewBytes.HasBytes
              && tvOldBytesRead is not null
              && tvOldBytes.Data.AsSpan().SequenceEqual(tvNewBytes.Bytes)
              && string.Equals(tvOldBytes.FileName, tvNewBytes.FileName, StringComparison.Ordinal)
              && string.Equals(tvNewBytes.RemoteId, tvNew.Candidates[0].Handle, StringComparison.Ordinal),
            "ST-26 (b): tvsubtitles.net delivers the same bytes, the same file name and the same id via the engine",
            (tvOldBytesRead?.FileName ?? "—") + " / " + tvNewBytes.FileName + " / " + tvNewBytes.Bytes.Length + " B");

        // ---- moviesubtitles.org: the movie search ---------------------------------------------
        var msubOldEngine = new MovieSubtitlesDownloadEndpoint(
            new MovieSubtitlesClient(new HttpClient(new MsubFixture())), NullLogger.Instance);
        var msubClient = new MovieSubtitlesClient(new HttpClient(new MsubFixture()));
        var msubNewEngine = new MsubEngine(
            msubClient,
            new SourceEngineContext(new HttpClient(), NullLogger.Instance, TimeProvider.System, Msub: msubClient));

        var msubOld = await msubOldEngine.SearchAsync(
            new SubtitleQuery("Arena: Part One", null, "438631", 0, 0, "EN", 2021, MovieId: "102"),
            CancellationToken.None).ConfigureAwait(false);
        SourceSearchAnswer msubNew = await msubNewEngine.SearchAsync(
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

        Check(msubOld.Count > 0 && msubOld.Count == msubNew.Candidates.Count
              && msubOld.Select(h => h.Id).SequenceEqual(msubNew.Candidates.Select(c => c.Handle))
              && msubOld.Select(h => h.Release).SequenceEqual(msubNew.Candidates.Select(c => c.ReleaseName)),
            "ST-26 (a): moviesubtitles.org delivers the same entries via the engine — id and release name, in the same order",
            msubOld.Count + " / " + msubNew.Candidates.Count + ": "
            + string.Join(", ", msubNew.Candidates.Select(c => c.Handle + "/" + c.ReleaseName)));

        Check(msubNew.Candidates.All(c => !c.IsPack) && msubNew.Candidates.All(c => c.EntryId == c.Handle),
            "ST-26 (a): a movie has no containers, and the id the store holds is that of the entry",
            string.Join(", ", msubNew.Candidates.Select(c => c.Handle)));


        // -----------------------------------------------------------------------------------------
        // (g) ST-26: SENDEN und MELDEN — alter Weg (Client direkt) gegen neuen Weg (Auftrag).
        //
        // The question is not 'does it run?', but whether the SAME body goes out, and whether the SAME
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

            (SubdlUploadFixture oldEnvelope, ScribeApiClient oldClient) = await NewSubdlAsync(fall).ConfigureAwait(false);
            UploadResult previous = await oldClient.UploadSubtitleAsync(
                srt, name, "EN", release, "WEB-DL", "tt1234567", "42", true, 1, 2,
                CancellationToken.None, false, "0").ConfigureAwait(false);

            (SubdlUploadFixture newEnvelope, ScribeApiClient newClient) = await NewSubdlAsync(fall).ConfigureAwait(false);
            var newEngine = new SubdlEngine(newClient, SubdlContext(newEnvelope, newClient), seasonPacks: true);
            SourceSendAnswer newExit = await newEngine.SendAsync(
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

            Check(oldEnvelope.BodyEqual(newEnvelope),
                "ST-26 (g1) SubDL " + fall + ": the same body goes out — method, path and every field, via the order as via the client",
                BodyReport(oldEnvelope, newEnvelope));

            UploadResult fresh = UploadResult.FromAnswer(newExit);
            Check(Urteilsklasse(fresh) == Urteilsklasse(previous),
                "ST-26 (g1) SubDL " + fall + ": the same answerValue is interpreted the same way and writes the same store row",
                fall + ": alt " + Urteilsklasse(previous) + " / neu " + Urteilsklasse(fresh));
        }

        // --- (g2) SubDL: the container, four outcomes --------------------------------------------
        foreach (string fall in new[] { "accepted", "refused", "busy", "failed" })
        {
            var files = new List<(string FileName, string Srt)>
            {
                ("01 Pilot.srt", "1\r\n00:00:01,000 --> 00:00:02,000\r\nA\r\n"),
                ("02 Zwei.srt", "1\r\n00:00:01,000 --> 00:00:02,000\r\nB\r\n"),
            };
            var releases = new[] { "Show.S01E01.1080p.WEB-DL", "Show.S01E02.1080p.WEB-DL" };

            (SubdlUploadFixture oldEnvelope, ScribeApiClient oldClient) = await NewSubdlAsync(fall).ConfigureAwait(false);
            UploadResult previous = await oldClient.UploadSeasonPackAsync(
                files, "Show.S01.1080p.WEB-DL", "EN", releases, "WEB-DL", "tt1234567", "42",
                1, 1, 2, CancellationToken.None, false, "0").ConfigureAwait(false);

            (SubdlUploadFixture newEnvelope, ScribeApiClient newClient) = await NewSubdlAsync(fall).ConfigureAwait(false);
            var newEngine = new SubdlEngine(newClient, SubdlContext(newEnvelope, newClient), seasonPacks: true);
            SourceSendAnswer newExit = await newEngine.SendAsync(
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
                    Members = files
                        .Select((f, i) => new SourcePackMember(f.FileName, i + 1, Encoding.UTF8.GetBytes(f.Srt)))
                        .ToList(),
                },
                CancellationToken.None).ConfigureAwait(false);

            Check(oldEnvelope.BodyEqual(newEnvelope),
                "ST-26 (g2) SubDL container " + fall + ": the same body — member files, release list, area and is_full_season",
                BodyReport(oldEnvelope, newEnvelope));

            UploadResult fresh = UploadResult.FromAnswer(newExit);
            Check(Urteilsklasse(fresh) == Urteilsklasse(previous),
                "ST-26 (g2) SubDL container " + fall + ": same interpretation of the response",
                fall + ": alt " + Urteilsklasse(previous) + " / neu " + Urteilsklasse(fresh));
        }

        // --- (g3) tvsubtitles.net: the single upload, four outcomes -------------------------------
        foreach (string fall in new[] { "accepted", "refused", "busy", "failed" })
        {
            byte[] data = Encoding.UTF8.GetBytes("1\r\n00:00:01,000 --> 00:00:02,000\r\nHallo\r\n");

            var oldEnvelope = new TvstUploadFixture { Fall = fall };
            var oldClient = new TvSubtitlesClient(new HttpClient(oldEnvelope));
            TvSubtitlesUpload oldBody = TvSubtitlesClient.BuildUpload(
                512, 2, 24, "EN",
                "The Sample - 2x24 - Back To Summer.WEB-DL.EN.srt", data,
                rip: "WEB", release: "GRP", tmdbId: 271087, imdbId: "tt1442464",
                hearingImpaired: false, showTitle: "The Sample", episodeTitle: "Back To Summer", year: 2009);
            TvSubtitlesUploadResult oldAnswer = await oldClient
                .UploadAsync(oldBody, dryRun: false, CancellationToken.None).ConfigureAwait(false);

            var newEnvelope = new TvstUploadFixture { Fall = fall };
            var newClient = new TvSubtitlesClient(new HttpClient(newEnvelope));
            var newEngine = new TvstEngine(
                newClient,
                new SourceEngineContext(new HttpClient(newEnvelope), NullLogger.Instance, TimeProvider.System, Tvst: newClient),
                seasonPacks: true);
            SourceSendAnswer newExit = await newEngine.SendAsync(
                new SourceSendRequest
                {
                    Bytes = data,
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

            Check(oldEnvelope.BodyEqual(newEnvelope),
                "ST-26 (g3) tvsubtitles " + fall + ": derselbe body — Seriennummer, Staffel/Folge, Sprache, Rip, Gruppe, Kommentar",
                BodyReport(oldEnvelope, newEnvelope));

            UploadResult oldVerdict = OldVerdict(oldAnswer.Sent, oldAnswer.Status, oldAnswer.Response);
            UploadResult newVerdict = UploadResult.FromAnswer(newExit);
            string expected = ExpectedOneKind(fall);
            Check(Urteilsklasse(newVerdict) == expected,
                "ST-26 (g3) tvsubtitles " + fall + ": the boundary outcome is booked as " + expected,
                "neu " + Urteilsklasse(newVerdict) + " (" + newExit.Outcome + ")");

            // THE ONE FINDING of the comparison, explicitly recorded instead of silently adopted:
            // the page answers a rejection with HTTP 200 and the sentence in the text. The old way read
            // only the STATUS and booked "hochgeladen"; the new one reads the source text (ST-35) and
            // books "abgelehnt". Both are measured below — the difference is the improvement that
            // this step demands (Rejected = verdict abgelehnt with source text).
            if (fall == "refused")
            {
                Check(Urteilsklasse(oldVerdict) == "geschlossen" && Urteilsklasse(newVerdict) == "rejected",
                    "ST-26 (g3) tvsubtitles: the found difference — the same 200-answerValue whatText called „wasUploaded\" before and is called „rejected\" now, because the sentence of the page decides",
                    "alt " + Urteilsklasse(oldVerdict) + " / neu " + Urteilsklasse(newVerdict));
            }
        }

        // --- (g4) moviesubtitles.org: the single upload, four outcomes ----------------------------
        foreach (string fall in new[] { "accepted", "refused", "busy", "failed" })
        {
            byte[] data = Encoding.UTF8.GetBytes("1\r\n00:00:01,000 --> 00:00:02,000\r\nHallo\r\n");

            var oldEnvelope = new MsubUploadFixture { Fall = fall };
            var oldClient = new MovieSubtitlesClient(new HttpClient(oldEnvelope));
            MovieSubtitlesUpload oldBody = MovieSubtitlesClient.BuildUpload(
                102, "en", "Arena.Part.One.2021.1080p.WEB-DL", "Arena.Part.One.2021.EN.srt", data,
                rip: MovieSubtitlesClient.RipFromQuality("WEB-DL"), author: null,
                tmdbId: 438631, imdbId: "tt1160419", commentExtra: null,
                movieTitle: "Arena: Part One", year: 2021);
            MovieSubtitlesUploadResult oldAnswer = await oldClient
                .UploadAsync(oldBody, dryRun: false, CancellationToken.None).ConfigureAwait(false);

            var newEnvelope = new MsubUploadFixture { Fall = fall };
            var newClient = new MovieSubtitlesClient(new HttpClient(newEnvelope));
            var newEngine = new MsubEngine(
                newClient,
                new SourceEngineContext(new HttpClient(newEnvelope), NullLogger.Instance, TimeProvider.System, Msub: newClient));
            SourceSendAnswer newExit = await newEngine.SendAsync(
                new SourceSendRequest
                {
                    Bytes = data,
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

            Check(oldEnvelope.PostEqual(newEnvelope),
                "ST-26 (g4) moviesubtitles " + fall + ": derselbe body — Filmnummer, Sprache, Rip, Release, Kommentar",
                BodyReport(oldEnvelope, newEnvelope));
            Check(newEnvelope.FilmSearches == 0,
                "ST-26 (g4) moviesubtitles " + fall + ": the movie id from the inventory leads — the send does not search the movie a second time",
                "Suchaufrufe: " + newEnvelope.FilmSearches);

            UploadResult oldVerdict = OldVerdict(oldAnswer.Sent, oldAnswer.Status, oldAnswer.Response);
            UploadResult newVerdict = UploadResult.FromAnswer(newExit);
            string expected = ExpectedOneKind(fall);
            Check(Urteilsklasse(newVerdict) == expected,
                "ST-26 (g4) moviesubtitles " + fall + ": the boundary outcome is booked as " + expected,
                "neu " + Urteilsklasse(newVerdict) + " (" + newExit.Outcome + ")");
            if (fall == "refused")
            {
                Check(Urteilsklasse(oldVerdict) == "geschlossen" && Urteilsklasse(newVerdict) == "rejected",
                    "ST-26 (g4) moviesubtitles: same finding — „Movie cannot be uploaded\" came as HTTP 200 and whatText called „wasUploaded\" before",
                    "alt " + Urteilsklasse(oldVerdict) + " / neu " + Urteilsklasse(newVerdict));
            }
        }

        // --- (g5) MELDEN: SubDL und tvsubtitles, je Art des outcomes ----------------------------
        foreach (string fall in new[] { "accepted", "busy", "failed" })
        {
            (SubdlUploadFixture oldEnvelope, ScribeApiClient oldClient) = await NewSubdlAsync(fall).ConfigureAwait(false);
            ScribeReportResult previous = await oldClient.ReportBrokenSubtitleAsync(
                "Nj3hP7BQDw", "wrong_release_info", "Package 7 ('X', EN) no usable cues.",
                CancellationToken.None).ConfigureAwait(false);

            (SubdlUploadFixture newEnvelope, ScribeApiClient newClient) = await NewSubdlAsync(fall).ConfigureAwait(false);
            var newEngine = new SubdlEngine(newClient, SubdlContext(newEnvelope, newClient), seasonPacks: true);
            SourceReportAnswer fresh = await newEngine.ReportAsync(
                new SourceReportRequest(
                    "Nj3hP7BQDw", SourceReportKind.WrongContent, "Package 7 ('X', EN) no usable cues."),
                CancellationToken.None).ConfigureAwait(false);

            Check(oldEnvelope.BodyEqual(newEnvelope),
                "ST-26 (g5) SubDL message " + fall + ": same body — targetType, nId, reason and comment, character for character",
                BodyReport(oldEnvelope, newEnvelope));
            Check(fresh.Outcome == Meldeausgang(previous.Outcome),
                "ST-26 (g5) SubDL message " + fall + ": same outcome — and therefore the same effect on the line",
                fall + ": alt " + previous.Outcome + " / neu " + fresh.Outcome);
        }

        foreach (string fall in new[] { "accepted", "busy", "failed" })
        {
            var oldEnvelope = new TvstUploadFixture { Fall = fall };
            var oldClient = new TvSubtitlesClient(new HttpClient(oldEnvelope));
            ScribeReportResult previous = await oldClient.ReportBadAsync(
                "31911", "Package 7 ('X', EN) no usable cues.", CancellationToken.None).ConfigureAwait(false);

            var newEnvelope = new TvstUploadFixture { Fall = fall };
            var newClient = new TvSubtitlesClient(new HttpClient(newEnvelope));
            var newEngine = new TvstEngine(
                newClient,
                new SourceEngineContext(new HttpClient(newEnvelope), NullLogger.Instance, TimeProvider.System, Tvst: newClient),
                seasonPacks: true);
            SourceReportAnswer fresh = await newEngine.ReportAsync(
                new SourceReportRequest(
                    "31911", SourceReportKind.Missing, "Package 7 ('X', EN) no usable cues."),
                CancellationToken.None).ConfigureAwait(false);

            Check(oldEnvelope.BodyEqual(newEnvelope),
                "ST-26 (g5) tvsubtitles message " + fall + ": same body to the same address",
                BodyReport(oldEnvelope, newEnvelope));
            Check(fresh.Outcome == Meldeausgang(previous.Outcome),
                "ST-26 (g5) tvsubtitles-Meldung " + fall + ": derselbe outcome",
                fall + ": alt " + previous.Outcome + " / neu " + fresh.Outcome);
        }

        // SR-32: moviesubtitles.org HAS a report path (report_bad.php) — same body as tvst,
        // same effect: accepted, busy, failed.
        foreach (string fall in new[] { "accepted", "busy", "failed" })
        {
            var handlerStub = new MsubUploadFixture { Fall = fall };
            var client = new MovieSubtitlesClient(new HttpClient(handlerStub));
            var engine = new MsubEngine(
                client,
                new SourceEngineContext(new HttpClient(handlerStub), NullLogger.Instance, TimeProvider.System, Msub: client));
            SourceReportAnswer answer = await engine.ReportAsync(
                new SourceReportRequest("102", SourceReportKind.Missing, "Package 7 ('X', EN) no usable cues."),
                CancellationToken.None).ConfigureAwait(false);

            Check(handlerStub.ReportCalls == 1 && handlerStub.LastReportBody?.Contains("name=sid", StringComparison.Ordinal) == true
                  && handlerStub.LastReportBody!.Contains("name=go", StringComparison.Ordinal)
                  && handlerStub.LastReportBody!.Contains("name=message", StringComparison.Ordinal),
                "SR-32 moviesubtitles message " + fall + ": one request to report_bad.php with sid, go and message",
                "requests " + handlerStub.ReportCalls + ", body " + (handlerStub.LastReportBody ?? "-").Length + " B");
            SourceOutcome expected = fall == "accepted" ? SourceOutcome.Accepted
                : fall == "busy" ? SourceOutcome.Busy : SourceOutcome.Failed;
            Check(answer.Outcome == expected,
                "SR-32 moviesubtitles message " + fall + ": the page outcome is booked as " + expected,
                "neu " + answer.Outcome + " / " + answer.Reason);
        }

        // --- (g6) the watcher: no real address ----------------------------------------------
        // Counted in the handler itself: every request whose host this suite does not know as a fixture,
        // and every one that lands on a path the fixture does not answer (then the
        // comparison would have opposed two empty bodies and measured nothing).
        Check(RecordingHandler.ForeignHosts == 0,
            "ST-26 (g6): no request of this section goes to an address that is not a fixture",
            RecordingHandler.Requests + " request(s), davon " + RecordingHandler.ForeignHosts + " unknown");
        Check(RecordingHandler.UnknownPaths == 0,
            "ST-26 (g6): every request hits a path the fixture answers — the comparison measures real bodies",
            RecordingHandler.Requests + " request(s), davon " + RecordingHandler.UnknownPaths + " ohne Antwort");

        int t344Checks = _checks - t344Start;
        Console.WriteLine("    ST-26_T5: " + t344Checks + " checks in this section");
    }

    /// <summary>
    /// ST-26: the shared fixture handler of section (g). It records every request — method,
    /// path and body with replaced multipart boundary — and answers per case. The counters are static,
    /// so that the watcher at the end of the section sees EVERY request, also that of another handler.
    /// </summary>
    private abstract class RecordingHandler : HttpMessageHandler
    {
        /// <summary>Requests that landed in a fixture of this suite.</summary>
        public static int Requests;

        /// <summary>Requests to a host this suite does not know as a fixture — must stay 0.</summary>
        public static int ForeignHosts;

        /// <summary>Requests a fixture could not answer — then the comparison measures nothing.</summary>
        public static int UnknownPaths;

        private static readonly string[] KnownHosts =
        {
            "api.subdl.com", "www.tvsubtitles.net", "www.moviesubtitles.org",
        };

        /// <summary>Gets the case this fixture answers.</summary>
        public string Fall { get; init; } = "accepted";

        /// <summary>Gets the recorded requests in the order they arrived.</summary>
        public List<(string Method, string Path, string Body)> Calls { get; } = new();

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
        public bool PostEqual(RecordingHandler other)
            => Calls.Where(c => c.Method == "POST").SequenceEqual(
                other.Calls.Where(c => c.Method == "POST"));

        public bool BodyEqual(RecordingHandler other)
            => Calls.Count == other.Calls.Count
               && Calls.Zip(other.Calls).All(p => p.First == p.Second);

        /// <summary>Answers a request. What is not answered here counts as unknown path.</summary>
        /// <param name="request">The request.</param>
        /// <param name="rumpf">The read body.</param>
        /// <returns>The response.</returns>
        protected abstract HttpResponseMessage answerValue(HttpRequestMessage request, string bodyValue);

        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Yield();
            Requests++;
            Uri uri = request.RequestUri!;
            if (Array.IndexOf(KnownHosts, uri.Host) < 0)
            {
                ForeignHosts++;
            }

            string bodyValue = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            // The multipart boundary is random per call; it is in the Content-Type and is read there
            // so that everything remaining from the body is content.
            string? boundaryValue = request.Content?.Headers.ContentType?.Parameters
                .FirstOrDefault(p => string.Equals(p.Name, "boundary", StringComparison.OrdinalIgnoreCase))?.Value?.Trim('"');
            if (!string.IsNullOrEmpty(boundaryValue))
            {
                bodyValue = bodyValue.Replace(boundaryValue!, "GRENZE", StringComparison.Ordinal);
            }

            Calls.Add((request.Method.Method, uri.AbsolutePath, bodyValue));

            HttpResponseMessage answer = answerValue(request, bodyValue);
            if (answer.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                UnknownPaths++;
            }

            return answer;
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
    private sealed class SubdlUploadFixture : RecordingHandler
    {
        /// <inheritdoc />
        protected override HttpResponseMessage answerValue(HttpRequestMessage request, string bodyValue)
        {
            string path = request.RequestUri!.AbsolutePath;

            if (path.EndsWith("/login", StringComparison.Ordinal))
            {
                return Json("{\"status\":true,\"token\":\"fixture-token\"}");
            }

            if (path.EndsWith("/user/getNId", StringComparison.Ordinal))
            {
                return Json("{\"n_id\":\"fixture-nid\"}");
            }

            if (path.EndsWith("/user/uploadSingleSubtitle", StringComparison.Ordinal))
            {
                return Json("{\"file\":{\"file_n_id\":\"fixture-file\"}}");
            }

            if (path.EndsWith("/user/uploadSubtitle", StringComparison.Ordinal))
            {
                return Fall switch
                {
                    "accepted" => Json("{\"status\":true}"),
                    "refused" => Json("{\"status\":false,\"message\":\"Duplicate upload: identical file already published\"}"),
                    "busy" => new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests),
                    _ => new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError),
                };
            }

            if (path.EndsWith("/report", StringComparison.Ordinal))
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
    private sealed class TvstUploadFixture : RecordingHandler
    {
        /// <inheritdoc />
        protected override HttpResponseMessage answerValue(HttpRequestMessage request, string bodyValue)
        {
            string path = request.RequestUri!.AbsolutePath;

            if (path.EndsWith("/add1.php", StringComparison.Ordinal))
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

            if (path.EndsWith("/report_bad.php", StringComparison.Ordinal))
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
    private sealed class MsubUploadFixture : RecordingHandler
    {
        /// <summary>Gets how often the film was searched for (must stay 0: the number leads).</summary>
        public int FilmSearches { get; private set; }

        /// <summary>Gets the number of report calls to report_bad.php (SR-32).</summary>
        public int ReportCalls { get; private set; }

        /// <summary>Gets the body of the last report call (SR-32).</summary>
        public string? LastReportBody { get; private set; }

        /// <inheritdoc />
        protected override HttpResponseMessage answerValue(HttpRequestMessage request, string bodyValue)
        {
            string path = request.RequestUri!.AbsolutePath;

            if (path.EndsWith("/search.php", StringComparison.Ordinal))
            {
                FilmSearches++;
                return Html("<html></html>");
            }

            if (path.EndsWith("/report_bad.php", StringComparison.Ordinal))
            {
                ReportCalls++;
                LastReportBody = bodyValue;
                return Fall switch
                {
                    "accepted" => Html("<html><body>Thank you for your report.</body></html>"),
                    "busy" => new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests),
                    _ => new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError),
                };
            }

            if (path.EndsWith("/add.php", StringComparison.Ordinal))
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
    private static async Task<(SubdlUploadFixture Envelope, ScribeApiClient Client)> NewSubdlAsync(string fall)
    {
        var handlerStub = new SubdlUploadFixture { Fall = fall };
        var client = new ScribeApiClient(new HttpClient(handlerStub));
        client.Username = "fixture@example.invalid";
        client.Password = "fixture";
        await client.LoginAsync(CancellationToken.None).ConfigureAwait(false);
        return (handlerStub, client);
    }

    /// <summary>ST-26: the context the SubDL engine receives — the same client, the same fixture.</summary>
    /// <param name="handlerStub">The fixture.</param>
    /// <param name="client">The client on top.</param>
    /// <returns>The context.</returns>
    private static SourceEngineContext SubdlContext(SubdlUploadFixture handlerStub, ScribeApiClient client)
        => new(new HttpClient(handlerStub), NullLogger.Instance, TimeProvider.System, Subdl: client);

    /// <summary>
    /// ST-26: the verdict the chain made BEFORE this step from a page's answer — only the
    /// status decided (<c>2xx</c> accepted, <c>429</c>/<c>5xx</c> no answer, everything else a
    /// no). This version stands here as the benchmark of the "old path"; it is deliberately not that of the new one.
    /// </summary>
    /// <param name="sent">Did the submission go out?</param>
    /// <param name="status">The status of the answer.</param>
    /// <param name="response">The text of the answer.</param>
    /// <returns>The verdict of the old path.</returns>
    private static UploadResult OldVerdict(bool sent, int? status, string? response)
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
    private static string Urteilsklasse(UploadResult result)
        => result.Ok || result.SourceAccepted
            ? "geschlossen"
            : result.Verdict == UploadVerdict.NoVerdict ? "offen" : "rejected";

    /// <summary>ST-26: the class the boundary outcome for a case MUST yield.</summary>
    /// <param name="fall">The fixture case.</param>
    /// <returns>The expected class.</returns>
    private static string ExpectedOneKind(string fall) => fall switch
    {
        "accepted" => "geschlossen",
        "refused" => "rejected",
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
    private static string BodyReport(RecordingHandler previous, RecordingHandler fresh)
    {
        if (previous.Calls.Count != fresh.Calls.Count)
        {
            return previous.Calls.Count + " / " + fresh.Calls.Count + " request(s)";
        }

        for (int i = 0; i < previous.Calls.Count; i++)
        {
            if (previous.Calls[i] != fresh.Calls[i])
            {
                return "Anfrage " + (i + 1) + ": " + previous.Calls[i].Method + " " + previous.Calls[i].Path
                    + " / " + fresh.Calls[i].Method + " " + fresh.Calls[i].Path
                    + " — body " + previous.Calls[i].Body.Length + " B / " + fresh.Calls[i].Body.Length + " B";
            }
        }

        return previous.Calls.Count + " request(s), body equal";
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
                using (var archive = new System.IO.Compression.ZipArchive(
                    puffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
                {
                    var entry = archive.CreateEntry("Show.S01E02.srt");
                    using var strom = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);
                    byte[] content = Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nHallo\n");
                    await strom.WriteAsync(content, cancellationToken).ConfigureAwait(false);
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
         "results": [{"imdbid": "tt1234567", "tmdb_id": 42}],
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
            string path = url.Split('?')[0].Replace("https://www.tvsubtitles.net/", string.Empty, StringComparison.Ordinal);

            if (path == "add.html")
            {
                return Html(await File.ReadAllTextAsync(
                    Path.Combine(_dir, "add-tvshow-select.html"), cancellationToken).ConfigureAwait(false));
            }

            if (path.StartsWith("download-", StringComparison.Ordinal))
            {
                using var puffer = new MemoryStream();
                using (var archive = new System.IO.Compression.ZipArchive(
                    puffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
                {
                    var entry = archive.CreateEntry("The Sample - 2x24 - Back To Summer.HDTV.GRP.en.srt");
                    using var strom = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);
                    byte[] content = Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nhello\n");
                    await strom.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                }

                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(puffer.ToArray()),
                };
            }

            string? file = path switch
            {
                "tvshow-512.html" => "tvshow-512.html",
                "tvshow-512-2.html" => "tvshow-512-2.html",
                _ when path.StartsWith("episode-", StringComparison.Ordinal) => "episode-31911.html",
                _ when path.StartsWith("subtitle-", StringComparison.Ordinal) => "subtitle-page.html",
                _ => null,
            };

            return file is null
                ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
                : Html(await File.ReadAllTextAsync(Path.Combine(_dir, file), cancellationToken).ConfigureAwait(false));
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
                return Html(PageRef);
            }

            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> Html(string body) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/html"),
            });

        private static readonly string PageRef =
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
    private static void Directions(string root)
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

// CF-13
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
                "{\"schema\":1,\"key\":\"wrong\",\"downloadEnabled\":true}");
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
                "ST-28 (3): the same rule the other way round — downloadEnabled=false beats SubdlDownloadEnabled=true",
                "FileEntry false, Alt-Wert true");
            Check(config.IsDownloadEnabled(SubtitleProvider.TvSubtitles)
                  && !config.IsUploadEnabled(SubtitleProvider.TvSubtitles),
                "ST-28 (3): where the FileEntry says nothing, the legacy value answers as before "
                + "(tvst Download on, Upload off, CF-13)");

            // (4) The migration: once, with today's value, without overwriting a stored one.
            string addendum = Path.Combine(dir, "addendum");
            Directory.CreateDirectory(SourceSettingsFile.DirIn(addendum));
            File.WriteAllText(SourceSettingsFile.PathIn(addendum, SubdlEngine.SourceKey),
                "{\"schema\":1,\"key\":\"subdl\",\"apiKey\":\"GEHEIM\",\"uploadEnabled\":true}");
            File.WriteAllText(SourceSettingsFile.PathIn(addendum, TvstEngine.SourceKey),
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
            IReadOnlyList<string> added = SourceSettingsSeed.EnsureDirectionSwitches(addendum, previous);

            Check(added.Count == 2 && added.Contains(SubdlEngine.SourceKey)
                  && added.Contains(TvstEngine.SourceKey),
                "ST-28 (4): the migration adds to the files that do not yet carry the switch",
                string.Join(", ", added));

            SourceSettings afterwards = SourceSettingsFile.Load(addendum, SubdlEngine.SourceKey, SubdlEngine.Declared);
            Check(afterwards.Switch(SourceSwitches.UploadField),
                "ST-28 (4): a stored value remains (uploadEnabled=true whatText not overwritten)",
                "uploadEnabled=" + afterwards.Switch(SourceSwitches.UploadField));
            Check(afterwards.Has(SourceSwitches.DownloadField) && !afterwards.Switch(SourceSwitches.DownloadField),
                "ST-28 (4): the missing switch is appended with the CURRENT value — "
                + "SubdlDownloadEnabled=false lands as downloadEnabled=false in the FileEntry (and not the "
                + "engine default, which would be true)",
                "downloadEnabled=" + afterwards.Switch(SourceSwitches.DownloadField));

            SourceSettings tvstAfter = SourceSettingsFile.Load(addendum, TvstEngine.SourceKey, TvstEngine.Declared);
            Check(tvstAfter.Switch(SourceSwitches.UploadField)
                  && !tvstAfter.Switch(SourceSwitches.DownloadField),
                "ST-28 (4): the same for tvsubtitles — upload ON and download OFF come langs",
                "upload=" + tvstAfter.Switch(SourceSwitches.UploadField)
                + " download=" + tvstAfter.Switch(SourceSwitches.DownloadField));
            Check(afterwards.Secret(SubdlEngine.FieldApiKey) == "GEHEIM",
                "ST-28 (4): the migration leaves the access in the FileEntry untouched");

            Check(File.Exists(Path.Combine(SourceSettingsFile.DirIn(addendum), SourceSettingsSeed.DirectionMarkerName)),
                "ST-28 (4): the migration sets its own mark");
            Check(SourceSettingsSeed.EnsureDirectionSwitches(addendum, previous).Count == 0,
                "ST-28 (4): one secondItem Lauf tut nichts mehr");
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
    private static IEnumerable<string> MatchLines(string file, string text)
    {
        string[] lines = File.ReadAllLines(file);
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Contains(text, StringComparison.Ordinal))
            {
                yield return Path.GetFileName(file) + ":" + (i + 1).ToString() + ": " + lines[i].Trim();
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
    private static void Care(string root, string plugin)
    {
        // (1) The contract is its OWN, and it has exactly three public members.
        var contract = typeof(ISourceMaintenance);
        var members = contract.GetMembers()
            .Where(m => m.DeclaringType == contract)
            .Where(m => m is not System.Reflection.MethodInfo mi || !mi.IsSpecialName)   // get_Key is the accessor, not a member
            .Select(m => m.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        Check(members.SequenceEqual(new[] { "Key", "ListAsync", "WithdrawAsync" }),
            "SR-12 (1): ISourceMaintenance carries Key, ListAsync and WithdrawAsync — nothing more",
            string.Join(", ", members));

        // (2) And the four operations stay four: the second contract is NOT in ISourceEngine.
        string engineFile = Path.Combine(plugin, "Sources", "SourceContract.cs");
        string contractFile = Path.Combine(plugin, "Sources", "MaintenanceContract.cs");
        Check(File.Exists(contractFile)
              && MatchLines(engineFile, "ISourceMaintenance").Count() == 0,
            "SR-12 (2): account maintenance lives in its own file — SourceContract.cs does not mention it");

        // (3) Only the source that keeps an account offers it.
        var config = new PluginConfiguration();
        var context = new SourceEngineContext(
            new HttpClient(),
            NullLogger.Instance,
            TimeProvider.System);
        var registry = SourceRegistry.Build(context, config);
        var provider = registry.Maintenance.Select(m => m.Key).ToArray();
        Check(provider.SequenceEqual(new[] { "subdl" }),
            "SR-12 (3): exactly the SourceInfo with account maintenance offers it (subdl) — the others do not",
            provider.Length == 0 ? "none" : string.Join(", ", provider));

        // (4) The access comes from the source's file, not from the plugin configuration.
        const string checkApiKey = "pruef-key-729";
        const string CheckAccount = "care-accountId@example.invalid";
        const string CheckPass = "pflege-passwort-729";

        string dataDir = Path.Combine(Path.GetTempPath(), "sources-pflege-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        try
        {
            SourceSettingsFile.Save(dataDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new Dictionary<string, string>
            {
                [SourceSwitches.UploadField] = "true",
                [SubdlEngine.FieldApiKey] = checkApiKey,
                [SubdlEngine.FieldAccount] = CheckAccount,
                [SubdlEngine.FieldPassword] = CheckPass,
            });

            var catcher = new LoginCatcher();
            var careContext = new SourceEngineContext(
                new HttpClient(catcher),
                NullLogger.Instance,
                TimeProvider.System,
                DataFolder: dataDir);
            var careRegistry = SourceRegistry.BuildMaintenance(careContext, config);
            var careEngine = careRegistry.Maintenance.FirstOrDefault();

            // The login is the first network path of this engine: it must carry the values of the FILE. The
            // handler answers intentionally unusable — what is measured is the request, not the response.
            _ = careEngine?.ListAsync(new SourceSubmissionQuery(MaxPages: 1), CancellationToken.None)
                .GetAwaiter().GetResult();

            string login = catcher.LoginBody;
            Check(login.Contains("email=" + Uri.EscapeDataString(CheckAccount), StringComparison.Ordinal)
                  && login.Contains("password=" + Uri.EscapeDataString(CheckPass), StringComparison.Ordinal),
                "SR-12 (4): the login carries account and password from sources/subdl.json",
                login.Length == 0 ? "no login request seen" : "from the file");

            // (5) The engine really reads the file — and not the configuration.
            string careSource = File.ReadAllText(Path.Combine(plugin, "Sources", "Subdl", "SubdlMaintenance.cs"));
            string engineSource = File.ReadAllText(Path.Combine(plugin, "Sources", "Subdl", "SubdlEngine.cs"));
            Check(careSource.Contains("SourceSettings", StringComparison.Ordinal)
                  && careSource.Contains("SubdlEngine.ApplyCredentials", StringComparison.Ordinal)
                  && !careSource.Contains("PluginConfiguration", StringComparison.Ordinal)
                  && engineSource.Contains("ApplyCredentials", StringComparison.Ordinal)
                  && engineSource.Contains("FieldApiKey", StringComparison.Ordinal),
                "SR-12 (5): the adapter reads SourceSettings, the access is wasSet at ONE place, the plugin configuration does not appear");

            // (6) The follow-up goes via the contract: the old direct calls are gone.
            string pipeline = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
            int start = pipeline.IndexOf("private static async Task RunUploadPostprocessingInternalAsync", StringComparison.Ordinal);
            int endTicks = start < 0 ? -1 : pipeline.IndexOf("private static async Task", start + 10, StringComparison.Ordinal);
            string runout = start >= 0 ? pipeline.Substring(start, (endTicks > start ? endTicks : pipeline.Length) - start) : string.Empty;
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
    private static void SelfReport(string root, string plugin)
    {
        // (1) Own contract, exactly two members, in the file of the narrow contracts.
        var contract = typeof(ISourceStatus);
        var members = contract.GetMembers()
            .Where(m => m.DeclaringType == contract)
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
        var provider = registry.Status.Select(s => s.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray();
// SR-29, SR-30
        Check(provider.SequenceEqual(new[] { "addic7ed", "moviesubtitles", "os", "subdl", "subf2m", "subsource", "tvsubtitles", "wyzie", "yts" }),
            "SR-29: the nine sources with their own traffic light report themselves (subsource, subf2m, addic7ed, tvsubtitles, yts, moviesubtitles, subdl, os, wyzie)",
            provider.Length == 0 ? "none" : string.Join(", ", provider));

        // (3) A source without account answers with a green light — really measured, with its own handler.
        var catcher = new StatusCatcher();
        var statusContext = new SourceEngineContext(new HttpClient(catcher), NullLogger.Instance, TimeProvider.System);
        var tvst = SourceRegistry.BuildStatus(statusContext, new PluginConfiguration())
            .Status.FirstOrDefault(s => s.Key == TvstEngine.SourceKey);
        var tvstAnswer = tvst?.StatusAsync(CancellationToken.None).GetAwaiter().GetResult();
        var tvstLicht = tvstAnswer?.Lights.FirstOrDefault();
        Check(tvstLicht is not null
              && tvstLicht.Health == SourceHealth.Good
              && tvstLicht.Configured
              && tvstLicht.Key == "tvst"
              // ST-34: the line names the STATE — „erreichbar (HTTP 200)" told the code
              // langs, although it has nothing to say.
              && tvstLicht.Message.Contains("reachable", StringComparison.Ordinal),
            "SR-13 (3): a SourceInfo without account says 'reachable' — without credentials, the tile is named tvst",
            tvstLicht is null ? "no light" : tvstLicht.Key + ": " + tvstLicht.Message);

        // (4) And the source WITH account takes its key from its own file.
        const string checkApiKey = "pruef-key-730";
        string dataDir = Path.Combine(Path.GetTempPath(), "sources-status-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        try
        {
            SourceSettingsFile.Save(dataDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new Dictionary<string, string>
            {
                [SourceSwitches.UploadField] = "true",
                [SubdlEngine.FieldApiKey] = checkApiKey,
            });

            var accountCatcher = new StatusCatcher();
            var accountContext = new SourceEngineContext(
                new HttpClient(accountCatcher), NullLogger.Instance, TimeProvider.System, DataFolder: dataDir);
            var subdl = SourceRegistry.BuildStatus(accountContext, new PluginConfiguration())
                .Status.FirstOrDefault(s => s.Key == SubdlEngine.SourceKey);
            _ = subdl?.StatusAsync(CancellationToken.None).GetAwaiter().GetResult();

            Check(accountCatcher.Urls.Any(u => u.Contains("api_key=" + checkApiKey, StringComparison.Ordinal)),
                "SR-13 (4): the self-disclosure asks with the key from sources/subdl.json",
                accountCatcher.Urls.Count == 0 ? "no request seen" : "from the file");

            // (5) The answer carries only neutral data — no access, no URL.
            var answer = subdl?.StatusAsync(CancellationToken.None).GetAwaiter().GetResult();
            string all = string.Join(
                " | ",
                (answer?.Lights ?? Array.Empty<SourceStatusLight>()).Select(l => l.Key + ":" + l.Label + ":" + l.Message));
            Check(!all.Contains(checkApiKey, StringComparison.Ordinal)
                  && !all.Contains("http", StringComparison.OrdinalIgnoreCase)
                  && answer is not null
                  && answer.Lights.Count == 2,
                "SR-13 (5): the answerValue names neither key nor address — only lights and plain text",
                answer is null ? "no answer" : answer.Lights.Count + " lights");

            // (6) The status page builds no client and reads no access from the configuration.
            string pageHtml = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeStatusController.cs"));
            Check(pageHtml.Contains("SourceRegistry.BuildStatus(", StringComparison.Ordinal)
                  && !pageHtml.Contains("new ScribeApiClient(", StringComparison.Ordinal)
                  && !pageHtml.Contains("cfg.ApiKey", StringComparison.Ordinal)
                  && !pageHtml.Contains("cfg.Username", StringComparison.Ordinal)
                  && !pageHtml.Contains("cfg.Password", StringComparison.Ordinal),
                "SR-13 (6): the status page asks the sources and builds no client anymore");

            // (7) And in the WHOLE plugin nobody outside Sources/ reads a source access datum anymore
            //     from the configuration; the quota comes from the source file, the registrar sets nothing.
            var hit = new List<string>();
            foreach (string file in Directory.GetFiles(plugin, "*.cs", SearchOption.AllDirectories))
            {
                if (!file.Contains(Path.Combine("Jellyfin.Plugin.SubdlSync", "Sources"), StringComparison.Ordinal))
                {
                    continue;
                }

                if (file.Contains("/Sources/", StringComparison.Ordinal) || file.Contains(@"\Sources\", StringComparison.Ordinal))
                {
                    continue;
                }

                string content = File.ReadAllText(file);
                foreach (string muster in new[] { "cfg.ApiKey", "cfg.Username", "cfg.Password", "config.ApiKey", "config.Username", "config.Password", "Configuration.ApiKey" })
                {
                    if (content.Contains(muster, StringComparison.Ordinal))
                    {
                        hit.Add(Path.GetFileName(file) + ":" + muster);
                    }
                }
            }

            string quota = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeQuotaService.cs"));
            Check(hit.Count == 0
                  && quota.Contains("SourceSettingsFile", StringComparison.Ordinal)
                  && !quota.Contains("Configuration.ApiKey", StringComparison.Ordinal),
                "SR-13 (7): no FileEntry outside Sources/ reads a source access datum from the configuration anymore",
                hit.Count == 0 ? "0 hits" : string.Join(", ", hit.Take(3)));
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
    private static void Coordinator(string root, string plugin)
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
        const string checkApiKey = "pruef-key-733";
        string dataDir = Path.Combine(Path.GetTempPath(), "sources-quota-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        try
        {
            SourceSettingsFile.Save(dataDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new Dictionary<string, string>
            {
                [SourceSwitches.UploadField] = "true",
                [SubdlEngine.FieldApiKey] = checkApiKey,
            });

            var catcher = new StatusCatcher();
            var quotaContext = new SourceEngineContext(
                new HttpClient(catcher), NullLogger.Instance, TimeProvider.System, DataFolder: dataDir);
            var quotaRegistry = SourceRegistry.Build(quotaContext, new PluginConfiguration());
            // SR-24: since the fifth source also carries a readable quota, „the first with
            // CanQuota" is no longer unambiguous — SubDL is explicitly asked here (its /me).
            var answer = quotaRegistry.QuotaAsync(SubdlEngine.SourceKey, forDownload: false, CancellationToken.None).GetAwaiter().GetResult();
            Check(answer.State == SourceQuotaState.Unreadable
                  && catcher.Urls.Count > 0
                  && catcher.Urls.All(u => u.Contains("/api/v2/me", StringComparison.Ordinal))
                  && catcher.Urls.All(u => u.Contains("api_key=" + checkApiKey, StringComparison.Ordinal)),
                "SR-13 (5)/SR-24: the SourceInfo that carries the quota (SubDL's /me) is asked, with the key from the source file",
                answer.State + ", " + catcher.Urls.Count + " request(s)");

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
    private static void TitleAnlage(string root, string plugin)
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
        var subdlAnswer = subdl.SendAsync(
                new SourceSendRequest { EnsureTitle = true, Language = "xx-unknown" },
                CancellationToken.None)
            .GetAwaiter().GetResult();
        Check(subdlAnswer.Title.State == SourceTitleState.NotAskable
              && subdlAnswer.Title.Reason is { Length: > 0 },
            "SR-14 (2): SubDL antwortet NotAskable statt Title zu erfinden",
            subdlAnswer.Title.State + ": " + (subdlAnswer.Title.Reason ?? "?"));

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
    private sealed class StatusCatcher : HttpMessageHandler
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
        private readonly string _season;

        private readonly string? _list;

        public Addic7edFixture(string seasonHtml, string? list = null)
        {
            _season = seasonHtml;
            _list = list;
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
                if (_list is not null)
                {
                    return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(_list),
                    });
                }

                var answer = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(string.Empty),
                };

                // A redirecting handler leaves the END ADDRESS; that is exactly what the doppelganger
                // does, so the code reads the serial number as in live operation.
                answer.RequestMessage = new HttpRequestMessage(
                    HttpMethod.Get, "https://www.addic7ed.com/show/1245");
                return Task.FromResult(answer);
            }

            if (url.Contains("ajax_loadShow.php", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(_season),
                });
            }

            // SR-36: the path through the hit list asks the EPISODE PAGE (/serie/<slug>/<s>/<e>/<language>).
            // It carries the lines of the season; the episode stands in the address.
            if (url.Contains("/serie/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(_season),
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
    private sealed class LoginCatcher : HttpMessageHandler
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
    private static void FourthSourceInRun(string root, string plugin)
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
        var target = new SourceSendTarget(IsSeries: true, ImdbId: "tt0108399");
        var bytes = new byte[] { 1, 2, 3 };
        var withHash = OsEngine.BuildUpload(
            new SourceSendRequest
            {
                Bytes = bytes, FileName = "x.srt", Language = "DEU", Target = target,
                MediaHash = "8D2DD2BE936615F3", MediaBytes = 123456789,
            },
            "ger", "108399");
        var withoutFlag = OsEngine.BuildUpload(
            new SourceSendRequest { Bytes = bytes, FileName = "x.srt", Language = "DEU", Target = target },
            "ger", "108399");
        var foreignList = OsEngine.BuildUpload(
            new SourceSendRequest
            {
                Bytes = bytes, FileName = "x.srt", Language = "DEU", Target = target,
                MediaHash = "abc123", MediaBytes = 5,
            },
            "ger", "108399");
        Check(withHash.MovieHash == "8d2dd2be936615f3" && withHash.MovieSize == 123456789
              && withoutFlag.MovieHash is null && withoutFlag.MovieSize is null
              && foreignList.MovieHash is null && foreignList.MovieSize == 5,
            "the fourth SourceInfo sends moviehash/moviebytesize when they are present — if something is missing, it stays empty instead of guessed",
            "with=" + (withHash.MovieHash ?? "<null>") + "/" + withHash.MovieSize
            + " withoutFlag=" + (withoutFlag.MovieHash ?? "<null>") + "/" + (withoutFlag.MovieSize?.ToString() ?? "<null>")
            + " foreignList=" + (foreignList.MovieHash ?? "<null>") + "/" + foreignList.MovieSize);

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
        string key = Provenance.Name(SubtitleProvider.OpenSubtitles);
        Check(key == "os"
              && SourceOrder.KeyOf(SubtitleProvider.OpenSubtitles) == key
              && SourceSwitches.KeyOf(SubtitleProvider.OpenSubtitles) == key
              && SourceOrder.Provider(key) == SubtitleProvider.OpenSubtitles
              && Provenance.Parse(key) == SubtitleProvider.OpenSubtitles
              && PluginConfiguration.HasProvider(SubtitleProvider.OpenSubtitles)
              && registry.ByKey(key)?.Capabilities.Key == OsEngine.SourceKey,
            "Provider value and engine key are the same name — the run finds the engine via the registry, not via a name comparison",
            "Provenance=" + key + ", Registry=" + (registry.ByKey(key)?.Capabilities.Key ?? "<null>"));

        // (6) The query order names it in EVERY media kind and also when the store only
        //     keeps the old two-value setting or a short list — at the end, behind the three.
        var seriesFilm = SourceOrder.Sequence(config, isSeries: false);
        var seriesSeries = SourceOrder.Sequence(config, isSeries: true);
        var briefText = new PluginConfiguration { SourceOrderList = "subdl" };
        var seriesShortForm = SourceOrder.Sequence(briefText, isSeries: false);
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
        Check(Pos(seriesFilm, SubtitleProvider.Yts) >= 0
              && Pos(seriesFilm, SubtitleProvider.Yts) < Pos(seriesFilm, SubtitleProvider.OpenSubtitles)
              && Pos(seriesFilm, SubtitleProvider.Subf2m) < Pos(seriesFilm, SubtitleProvider.Yts)
              && !seriesSeries.Contains(SubtitleProvider.Yts)
              && Pos(seriesShortForm, SubtitleProvider.Yts) < Pos(seriesShortForm, SubtitleProvider.OpenSubtitles)
              && seriesFilm.LastOrDefault() == SubtitleProvider.Wyzie
              && seriesSeries.LastOrDefault() == SubtitleProvider.Wyzie
              && seriesShortForm.LastOrDefault() == SubtitleProvider.Wyzie
              && seriesFilm.Count == 8 && seriesSeries.Count == 7 && seriesShortForm.Count == 8,
            "SR-29/SR-29: the fifth SourceInfo stands in the query order of every run at its seat — before moviesubtitles and opensubtitles; yts-subs.com carries no series and is missing there",
            "film=" + string.Join(",", seriesFilm) + " seriesValue=" + string.Join(",", seriesSeries)
            + " listValue=subdl → " + string.Join(",", seriesShortForm));

        // (7) The run takes up a source when its switch is on AND its endpoint is wired
        //     (DownloadQueryOrder). Both rebuilt with the REAL building blocks.
        var catalog = new SubtitleEndpointCatalog(
            new IDownloadEndpoint[]
            {
                new ScribeDownloadEndpoint(new ScribeApiClient(new HttpClient())),
                new TvSubtitlesDownloadEndpoint(new TvSubtitlesClient(new HttpClient())),
                new MovieSubtitlesDownloadEndpoint(new MovieSubtitlesClient(new HttpClient()), NullLogger.Instance),
                new OsDownloadEndpoint(registry.ByKey(Provenance.OpenSubtitles)),
            },
            Array.Empty<IUploadEndpoint>());
        var runSeries = SourceOrder.Sequence(config, isSeries: false)
            .Where(config.IsDownloadEnabled)
            .Where(source => catalog.AllDownloads.Any(endpoint => endpoint.Provider == source && endpoint.Wired))
            .ToList();
        Check(runSeries.Contains(SubtitleProvider.OpenSubtitles)
              && catalog.AllDownloads.Single(e => e.Provider == SubtitleProvider.OpenSubtitles).Wired
              && config.IsDownloadEnabled(SubtitleProvider.OpenSubtitles),
            "the run asks the fourth source: its switch is on and its endpoint stands in the catalog",
            "sequence=" + string.Join(",", runSeries));

        // (8) And it really places the request: a counted fake answers the search, the
        //     consumer key comes from THIS file, the query goes out as imdbid, and
        //     machine-translated subtitles are excluded (ai_translated=exclude).
        string dir = Path.Combine(Path.GetTempPath(), "sources-os-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            const string CheckKey = "pruef-key-os";
            SourceSettingsFile.Save(dir, OsEngine.SourceKey, OsEngine.Declared, new Dictionary<string, string>
            {
                [SourceSwitches.UploadField] = "false",
                [SourceSwitches.DownloadField] = "true",
                [OsEngine.FieldApiKey] = CheckKey,
                [OsEngine.FieldAccount] = "probe@example.org",
                [OsEngine.FieldPassword] = "probe-pass",
            });

            var catcher = new OsSearchCatcher();
            var osConfig = new PluginConfiguration();

            // : it is asked BROADLY — with the target languages of the run, not with the single
            // language of this request. Narrowing happens only after reading.
            string osTargets = string.Join(
                ",",
                (osConfig.DownloadLanguages ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(l => l.ToLowerInvariant()));
            var osRegistry = SourceRegistry.Build(
                new SourceEngineContext(
                    new HttpClient(catcher), NullLogger.Instance, TimeProvider.System, DataFolder: dir),
                osConfig);

            var answer = osRegistry.ByKey(OsEngine.SourceKey)!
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

            Check(answer.Fault is null
                  && answer.Candidates.Count == 1
                  && answer.Candidates[0].Handle == "f:77:55"
                  && answer.Candidates[0].EntryId == "55"
                  && catcher.Urls.Count == 1
                  && catcher.Urls[0].StartsWith("https://api.opensubtitles.com/api/v1/subtitles?", StringComparison.Ordinal)
                  && catcher.Urls[0].Contains("imdbid=0108399", StringComparison.Ordinal)
                  && catcher.Urls[0].Contains("languages=" + osTargets, StringComparison.Ordinal)
                  && catcher.Urls[0].Contains("ai_translated=exclude", StringComparison.Ordinal)
                  && catcher.Key.All(k => k == CheckKey),
                "the fourth SourceInfo is ASKED: one request to its search, with the key from its FileEntry and without machine-translated subtitles",
                "Urls=" + string.Join(" | ", catcher.Urls));

            // : only one source delivers BOTH HI sides in one answer. There the key may
            // carry the trait or not, without two fetches arising — not so for the others.
            var osFaehig996 = osRegistry.ByKey(OsEngine.SourceKey)!.Capabilities;
            var subdlFaehig996 = osRegistry.ByKey(SubdlEngine.SourceKey)!.Capabilities;
            var request996 = new SourceSearchRequest
            {
                ImdbId = "tt0108399",
                Name = "Test",
                IsSeries = false,
                Languages = new[] { "DEU" },
                HearingImpaired = false,
            };
            string osWithout996 = Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine.KeyOf(request996, sweepsBothHiSides: true);
            string osWith996 = Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine.KeyOf(request996, sweepsBothHiSides: false);
            var ssFaehig996 = osRegistry.ByKey(SubsourceEngine.SourceKey)!.Capabilities;
            var tvstFaehig996 = osRegistry.ByKey(TvstEngine.SourceKey)!.Capabilities;
            Check(
                osFaehig996.SearchSweepsBothHiSides && !subdlFaehig996.SearchSweepsBothHiSides
                && ssFaehig996.SearchSweepsBothHiSides && osWithout996 != osWith996,
                ": os and ss deliver both HI sides in ONE answerValue, subdl and tvst split — the key follows the SourceInfo",
                "os=" + osFaehig996.SearchSweepsBothHiSides + " subdl=" + subdlFaehig996.SearchSweepsBothHiSides
                + " ss=" + ssFaehig996.SearchSweepsBothHiSides + " tvst=" + tvstFaehig996.SearchSweepsBothHiSides);

            // : three cases shall come from the cache — other language, HI side, other
            // episode of the same season. Language and HI are covered by the broad fetch; the episode is covered only by the
            // source that takes the season ALONE. There the episode number drops out of the key.
            var f2mFaehig997 = osRegistry.ByKey(Subf2mEngine.SourceKey)!.Capabilities;
            var tvstFaehig997 = tvstFaehig996;
            var episodeA997 = new SourceSearchRequest { Name = "Testserie", IsSeries = true, Season = 2, Episode = 3, Languages = new[] { "DEU" } };
            var episodeB997 = episodeA997 with { Episode = 4 };
            string keyA997 = Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine.KeyOf(episodeA997 with { Episode = null }, sweepsBothHiSides: false);
            string keyB997 = Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine.KeyOf(episodeB997 with { Episode = null }, sweepsBothHiSides: false);
            string withEpisode997 = Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine.KeyOf(episodeA997, sweepsBothHiSides: false);
            Check(
                subdlFaehig996.SearchTakesSeasonAlone && ssFaehig996.SearchTakesSeasonAlone
                && f2mFaehig997.SearchTakesSeasonAlone && !tvstFaehig997.SearchTakesSeasonAlone
                && keyA997 == keyB997 && withEpisode997 != keyA997,
                ": subdl, ss and f2m take the season alone — without episode two episodes carry the same key, tvst needs the episode",
                "subdl=" + subdlFaehig996.SearchTakesSeasonAlone + " ss=" + ssFaehig996.SearchTakesSeasonAlone
                + " f2m=" + f2mFaehig997.SearchTakesSeasonAlone + " tvst=" + tvstFaehig997.SearchTakesSeasonAlone);

            // , dry: the call itself is checked — no network, no quota. A
            // recorder stands behind the shell and notes what the engine really gets to see.
            // Own folder per run: a leftover store from the previous run would already
            // serve the first query and silently invalidate the test.
            string dryFolder997 = Path.Combine(Path.GetTempPath(), "subdl-sources-997-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dryFolder997);
            // : a container reports its subtitles — otherwise the statistic counts it as one file.
            var container998 = new Jellyfin.Plugin.SubScribe.Sources.SourceFetchAnswer(
                new byte[] { 1, 2, 3 }, "folge3.srt", "1", "h") { Status = 200, ContainerSubtitles = 10 };
            var single998 = new Jellyfin.Plugin.SubScribe.Sources.SourceFetchAnswer(
                new byte[] { 1 }, "a.srt", "1", "h") { Status = 200 };
            Check(
                container998.ContainerSubtitles == 10 && single998.ContainerSubtitles == 0,
                ": a season pack reports the number of its subtitles, a single file reports none",
                "Container=" + container998.ContainerSubtitles + " singleResult=" + single998.ContainerSubtitles);

            // : the probe endpoint on prod calls the same function. Here it is tested with real ZIPs
            // tested — a season pack (fetch returns ONE episode), a single file, a release with
            // HI and non-HI, and a container whose member count only the search knows.
            static byte[] Zip998(int n, string muster)
            {
                using var puffer = new System.IO.MemoryStream();
                using (var archive = new System.IO.Compression.ZipArchive(puffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
                {
                    for (int i = 1; i <= n; i++)
                    {
                        using var writer = new System.IO.StreamWriter(archive.CreateEntry(muster.Replace("{n:00}", i.ToString("00", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)).Open(), System.Text.Encoding.UTF8);
                        writer.Write("1\r\n00:00:01,000 --> 00:00:03,000\r\nZeile\r\n\r\n");
                    }
                }

                return puffer.ToArray();
            }

            var season998 = Zip998(10, "S01E{n:00}.srt");
            var episode998 = System.Text.Encoding.UTF8.GetBytes("1\r\n00:00:01,000 --> 00:00:03,000\r\nZeile\r\n\r\n");
            var attempt998 = new Jellyfin.Plugin.SubScribe.Api.DownloadOutcome { Status = 200, Route = "probe", Content = episode998 };
            int seasonCount = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SubtitleCountOf(attempt998, new Jellyfin.Plugin.SubScribe.Api.SubtitleCandidate { ReleaseName = "PACK.S01", FullSeason = true }, season998);
            int singleCount = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SubtitleCountOf(attempt998, new Jellyfin.Plugin.SubScribe.Api.SubtitleCandidate { ReleaseName = "FILM" }, episode998);
            int pairCount = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SubtitleCountOf(attempt998, new Jellyfin.Plugin.SubScribe.Api.SubtitleCandidate { ReleaseName = "FILM.HI" }, Zip998(2, "film.{n:00}.srt"));
            int tvstCount = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SubtitleCountOf(attempt998, new Jellyfin.Plugin.SubScribe.Api.SubtitleCandidate { ReleaseName = "SHOW.S01", FullSeason = true, ContainerFileCount = 8 }, Zip998(8, "Episode.{n:00}.srt"));
            int sourceCount = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SubtitleCountOf(
                attempt998 with { ContainerSubtitles = 10 }, new Jellyfin.Plugin.SubScribe.Api.SubtitleCandidate { ReleaseName = "SHOW.S01", FullSeason = true }, season998);
            // Finding from run 13.12. 08:49: the source reported 1 (it delivered the unpacked episode),
            // the search knew 10 members. The 1 must not obscure the 10.
            int einsGegenZehn998 = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SubtitleCountOf(
                attempt998 with { ContainerSubtitles = 1 },
                new Jellyfin.Plugin.SubScribe.Api.SubtitleCandidate { ReleaseName = "SHOW.S02", FullSeason = true, ContainerFileCount = 10 },
                episode998);
            Check(
                einsGegenZehn998 == 10,
                ": a 1 from SourceInfo does not obscure the member count from the search (1 + 10 => 10)",
                "countedItems=" + einsGegenZehn998);

            Check(
                seasonCount == 10 && singleCount == 1 && pairCount == 2 && tvstCount == 8 && sourceCount == 10,
                ": the counter reads container, member count, release — season=10, singleResult=1, HI-pair=2, tvst=8, SourceInfo=10",
                "SeasonNo=" + seasonCount + " singleResult=" + singleCount + " Paar=" + pairCount + " tvst=" + tvstCount + " SourceInfo=" + sourceCount);

            Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Attach(dryFolder997, null, LogLevelMode.Debug);
            var recorder997 = new AufzeichnerSource();
            var gehuellt997 = new Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine(recorder997, null, new[] { "DEU" });
            // The running run passes the FILENAME as name ("…S02E03…"). It is exactly at this point
            // that the season row failed in the real run: without omitting the name, each episode
            // had its own key. The identifier represents the title.
            var episode3997 = new SourceSearchRequest { Name = "Dryseries.S02E03.1080p.mkv", OriginalName = "Dryseries.S02E03.1080p.mkv", ImdbId = "tt1234567", IsSeries = true, Season = 2, Episode = 3, Languages = new[] { "DEU" }, OsHash = "hash-of-episode-3" };
            // Own file hash: exactly the case from the run — without omitting the hash, each episode
            // would get its own key and the season row would never be matched.
            var episode4997 = episode3997 with { Name = "Dryseries.S02E04.1080p.mkv", OriginalName = "Dryseries.S02E04.1080p.mkv", Episode = 4, OsHash = "hash-of-episode-4" };
            var answer3997 = gehuellt997.SearchAsync(episode3997, CancellationToken.None).GetAwaiter().GetResult();
            var answer4997 = gehuellt997.SearchAsync(episode4997, CancellationToken.None).GetAwaiter().GetResult();
            Check(
                recorder997.Requests.Count == 1
                && recorder997.Requests[0].Episode == null
                && recorder997.Requests[0].Season == 2
                && answer3997.Candidates.Count == 2
                && answer3997.Candidates.All(k => k.Episode == 3 || k.Episode == 0)
                && answer4997.Candidates.Count == 2
                && answer4997.Candidates.All(k => k.Episode == 4 || k.Episode == 0),
                " dry: two episodes of a season cost ONE fetch, the engine sees no episode, each answerValue carries only its own episode (plus season pack)",
                "requests=" + recorder997.Requests.Count + " Episode=" + (recorder997.Requests.Count > 0 ? recorder997.Requests[0].Episode?.ToString() ?? "null" : "—")
                + " hits3=" + answer3997.Candidates.Count + " hits4=" + answer4997.Candidates.Count
                + " Folgen4=" + string.Join(",", answer4997.Candidates.Select(k => k.Episode)));

            // SR-36: the same question runs ONCE. Two callers, one key, one answer —
            // otherwise every second worker pays one request for the same question (in the production run
            // 20.12.2026 twice "The Hunger Games" within 1.7 s).
            var slow1119 = new SlowSource();
            var gehuellt1119 = new Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine(slow1119, null, new[] { "DEU" });
            var request1119 = new SourceSearchRequest
            {
                ImdbId = "tt" + Guid.NewGuid().ToString("N")[..7],
                Name = "The Matrix",
                Languages = new[] { "DEU" },
            };
            Task<SourceSearchAnswer> run1 = gehuellt1119.SearchAsync(request1119, CancellationToken.None);
            Task<SourceSearchAnswer> run2 = gehuellt1119.SearchAsync(request1119, CancellationToken.None);
            Task.WaitAll(run1, run2);
            Check(
                slow1119.Calls == 1,
                "SR-36: two simultaneous callers with the same key cost ONE request — the second waits for the running answerValue",
                "Calls to the SourceInfo=" + slow1119.Calls);
            Check(
                run1.Result.Candidates.Count == 1
                && run2.Result.Candidates.Count == 1
                && !ReferenceEquals(run1.Result, null)
                && string.Equals(run1.Result.Candidates[0].ReleaseName, run2.Result.Candidates[0].ReleaseName, StringComparison.Ordinal),
                "SR-36: both callers get the same narrowed answerValue — no empty and no foreign one",
                "hits1=" + run1.Result.Candidates.Count + " hits2=" + run2.Result.Candidates.Count);

            // (9) The quota is unique per source: the run's preset remains SubDL's answer,
            //     and when asked by key the fourth source answers itself (/infos/user).
            int beforeNow = catcher.Urls.Count;
            var preset = osRegistry.QuotaAsync(forDownload: true, CancellationToken.None).GetAwaiter().GetResult();
            bool defaultAskedOs = catcher.Urls.Skip(beforeNow).Any(u => u.Contains("/infos/user", StringComparison.Ordinal));
            var osQuota = osRegistry
                .QuotaAsync(OsEngine.SourceKey, forDownload: true, CancellationToken.None)
                .GetAwaiter().GetResult();
            Check(!defaultAskedOs
                  && osQuota.State == SourceQuotaState.Available
                  && osQuota.Limit == 20
                  && osQuota.Remaining == 15
                  && catcher.Urls.Any(u => u.Contains("/infos/user", StringComparison.Ordinal)),
                "the quota is queryable per SourceInfo: the run's preset remains SubDL's answerValue, 'os' answers itself",
                "Vorgabe=" + preset.State + " os=" + osQuota.State
                + "/" + osQuota.Remaining + " of " + osQuota.Limit
                + " [quotaState-sourceFile=" + string.Join(" | ", catcher.Urls.Skip(beforeNow)) + "]");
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
    private sealed class OsSearchCatcher : HttpMessageHandler
    {
        /// <summary>Gets the requested addresses in the order of the call.</summary>
        public List<string> Urls { get; } = new();

        /// <summary>Gets the <c>Api-Key</c> of each request.</summary>
        public List<string> Key { get; } = new();

        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.ToString());
            Key.Add(request.Headers.TryGetValues("Api-Key", out var values)
                ? string.Join(",", values)
                : string.Empty);

            string path = request.RequestUri.AbsolutePath;
            if (path.EndsWith("/login", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"token\":\"probe-token\",\"status\":200}", Encoding.UTF8, "application/json"),
                });
            }

            string bodyValue = path.EndsWith("/infos/user", StringComparison.Ordinal)
                ? "{\"data\":{\"allowed_downloads\":20,\"remaining_downloads\":15,"
                  + "\"reset_time_utc\":\"2026-11-30T00:00:00Z\",\"level\":\"Sub leecher\",\"vip\":false}}"
                : "{\"total_count\":1,\"data\":[{\"id\":\"55\",\"attributes\":{"
                  + "\"language\":\"de\",\"release\":\"Test.Release\",\"hearing_impaired\":false,"
                  + "\"fps\":23.976,\"download_count\":12,"
                  + "\"files\":[{\"file_id\":77,\"file_name\":\"test.srt\"}],"
                  + "\"feature_details\":{\"title\":\"Test\",\"year\":2001,"
                  + "\"season_number\":0,\"episode_number\":0,\"parent_imdbid\":0}}}]}";

            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(bodyValue, Encoding.UTF8, "application/json"),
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
        var withoutReport = keys.Where(k => SourceLanguages.Voice(k) is null).ToList();
        Check(withoutReport.Count == 0,
            "SR-15: every SourceInfo provides language information (two directions and the list)",
            withoutReport.Count == 0
                ? string.Join(", ", keys.Select(k =>
                    k + ":"
                    + SourceLanguages.Voice(k)!.ToSite("DEU")
                    + "/"
                    + (SourceLanguages.Voice(k)!.Supported is null ? "offen" : SourceLanguages.Voice(k)!.Supported!.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))))
                : "fehlt: " + string.Join(", ", withoutReport));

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
        Check(!SourceLanguages.TakesLanguage("tvsubtitles", "HIN")
              && !SourceLanguages.TakesLanguage("moviesubtitles", "HIN")
              && SourceLanguages.TakesLanguage("tvsubtitles", "DEU")
              && SourceLanguages.TakesLanguage("subdl", "HIN")
              && SourceLanguages.TakesLanguage("gibtesnicht", "HIN"),
            "SR-15: does this SourceInfo accept this language? The sites say no to unknown, the open SourceInfo and an unknown key never",
            "tvst(HIN)=" + SourceLanguages.TakesLanguage("tvsubtitles", "HIN")
            + " tvst(DEU)=" + SourceLanguages.TakesLanguage("tvsubtitles", "DEU")
            + " subdl(HIN)=" + SourceLanguages.TakesLanguage("subdl", "HIN"));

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
            + " unknown→" + (tvst.FromSite("gibtsnicht") ?? "<null>"));

        // The flow no longer names a client when it wants to check a language.
        var flow = Directory.GetFiles(Path.Combine(plugin, "Pipeline"), "*.cs", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(Path.Combine(plugin, "ScheduledTasks"), "*.cs", SearchOption.AllDirectories))
            .ToList();
        var clientHit = flow
            .Where(f => File.ReadAllText(f).Contains("Client.SiteLanguage(", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToList();
        Check(clientHit.Count == 0,
            "SR-15: the flow asks the SourceInfo for language information, not the panel of a client",
            clientHit.Count == 0
                ? "0 hits in " + flow.Count + " file(s)"
                : string.Join(", ", clientHit));
    }

    /// <summary>
    /// CF-15: the stored value of a secret field comes out on request — and only then, only for
    /// a real secret field. The own path names source and field in the log, never the value.
    /// </summary>
    /// <param name="plugin">The root folder of the plugin in the repo.</param>
    private static void Auge(string plugin)
    {
        string folder = Path.Combine(Path.GetTempPath(), "sub-scribe-auge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var config = new PluginConfiguration();
            var registry = SourceRegistry.Build(
                new SourceEngineContext(new HttpClient(), NullLogger.Instance, TimeProvider.System),
                config);
            var engine = registry.ByKey(SubdlEngine.SourceKey)!;
            SourceWrite(folder, SubdlEngine.SourceKey, SubdlEngine.Declared, new Dictionary<string, string>
            {
                [SubdlEngine.FieldApiKey] = "geheim-123",
                [SubdlEngine.FieldAccount] = "jemand@example.org",
            });

            (string? value, string? error) = SourceSettingsView.RevealSecret(engine, folder, SubdlEngine.FieldApiKey);
            Check(value == "geheim-123" && error is null,
                "CF-15: the stored value of a secret field comes out on request",
                value ?? error);

            (string? unknown, string? reason) = SourceSettingsView.RevealSecret(engine, folder, "gibtesnicht");
            Check(unknown is null && !string.IsNullOrEmpty(reason),
                "CF-15: an unknown field is rejected",
                reason);

            (string? pendingList, string? reasonTwo) =
                SourceSettingsView.RevealSecret(engine, folder, SubdlEngine.FieldUploadEnabled);
            Check(pendingList is null && (reasonTwo?.Contains("not a secret", StringComparison.Ordinal) ?? false),
                "CF-15: an ordinary field is rejected — the path is no general reading gate",
                reasonTwo);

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
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
            }
        }

// SR-36, SR-38
        string a7edShelf = Path.Combine(Path.GetTempPath(), "scribe-a7ed-regal-" + Guid.NewGuid().ToString("N"));
        Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Attach(a7edShelf, null);
        try
        {
            string a7edRoot = Path.GetDirectoryName(plugin) ?? plugin;
            string a7edPage = File.ReadAllText(
                Path.Combine(a7edRoot, "scripts/tests/sources/fixtures/addic7ed_movie_105322.html"));
            string a7edList =
                "<table>"
                + "<tr><td><a href=\"serie/Game-of-Thrones/1/1/Game-of-Thrones\">Game of Thrones - 01x01 - Winter Is Coming</a></td></tr>"
                + "<tr><td><a href=\"serie/Game-of-Thrones/1/2/Game-of-Thrones\">Game of Thrones - 01x02 - The Kingsroad</a></td></tr>"
                + "<tr><td><a href=\"serie/Game-of-Thrones/1/3/Game-of-Thrones\">Game of Thrones - 01x03 - Lord Snow</a></td></tr>"
                + "</table>";

            var a7edSlugCatcher = new Addic7edFixture(a7edPage, a7edList);
            var a7edSlugEngine = new Addic7edEngine(
                null,
                new SourceEngineContext(new HttpClient(a7edSlugCatcher), NullLogger.Instance, TimeProvider.System),
                seasonPacks: false);
            for (int episode = 1; episode <= 3; episode++)
            {
                a7edSlugEngine.SearchAsync(
                    new SourceSearchRequest
                    {
                        Name = "Game of Thrones",
                        IsSeries = true,
                        Season = 1,
                        Episode = episode,
                        Languages = new[] { "eng" },
                    },
                    CancellationToken.None).GetAwaiter().GetResult();
            }

            int a7edSearches1154 = a7edSlugCatcher.Urls.Count(u => u.Contains("/search.php?", StringComparison.Ordinal));
            bool a7edShelf1154 =
                Jellyfin.Plugin.SubScribe.Sources.SiteNumberCache.TryGetValue(
                    "addic7ed", "Game of Thrones", null, out string? a7edGemerkt1154)
                && a7edGemerkt1154 == "slug|Game-of-Thrones";
            Check(a7edSearches1154 == 1 && a7edShelf1154 && a7edSlugCatcher.Urls.Count == 4,
                "SR-36: the flat hit list names only the slug — it becomes rememberedValue, and three episodes "
                + "pay ONE search instead of three (one search, three episode pages)",
                a7edSearches1154 + " Suche(n), " + a7edSlugCatcher.Urls.Count + " request(s), Regal "
                + (a7edGemerkt1154 ?? "leer") + " | " + string.Join(" | ", a7edSlugCatcher.Urls));

            var a7edEmptyCatcher = new Addic7edFixture(a7edPage, "<table></table>");
            var a7edEmptyEngine = new Addic7edEngine(
                null,
                new SourceEngineContext(new HttpClient(a7edEmptyCatcher), NullLogger.Instance, TimeProvider.System),
                seasonPacks: false);
            var a7edEmptyAnswers = new List<SourceSearchAnswer>();
            for (int episode = 1; episode <= 4; episode++)
            {
                a7edEmptyAnswers.Add(a7edEmptyEngine.SearchAsync(
                    new SourceSearchRequest
                    {
                        Name = "Star Trek Picard",
                        IsSeries = true,
                        Season = 1,
                        Episode = episode,
                        Languages = new[] { "deu" },
                    },
                    CancellationToken.None).GetAwaiter().GetResult());
            }

            int a7edQuestions1155 = a7edEmptyCatcher.Urls.Count(u => u.Contains("/search.php?", StringComparison.Ordinal));
            Check(a7edQuestions1155 == 2
                  && a7edEmptyAnswers.Count == 4
                  && a7edEmptyAnswers.All(a => a.Fault is null && a.Candidates.Count == 0),
                "SR-38: twice empty and the title is done for this run — four episodes, two "
                + "requests, no ErrorMessage",
                a7edQuestions1155 + " request(s)");
        }
        finally
        {
            Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Clear();

            // Turn the shelf off again: operations hang it on startup, this block only for
            // its two checks — otherwise all following source checks would run with cache.
            System.Reflection.FieldInfo? a7edShelfFeld = typeof(Jellyfin.Plugin.SubScribe.Api.ApiSearchCache)
                .GetField("_db", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            (a7edShelfFeld?.GetValue(null) as System.Data.Common.DbConnection)?.Dispose();
            a7edShelfFeld?.SetValue(null, null);
        }

        // -----------------------------------------------------------------------------------------
        // (i) ST-27: readiness reads the source map, not the empty legacy fields.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(i) ST-27: readiness reads the source map, not the empty legacy fields");

        string readyDir = Path.Combine(Path.GetTempPath(), "sub-scribe-bereit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(readyDir, "sources"));
        Func<string?> beforeReady = SourceSwitches.DataFolder;
        SourceSwitches.DataFolder = () => readyDir;
        try
        {
            // (1) Karte voll, Altfelder leer.
            SourceWrite(readyDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new()
            {
                [SubdlEngine.FieldApiKey] = "api-key-from-map",
                [SubdlEngine.FieldAccount] = "accountId@example.org",
                [SubdlEngine.FieldPassword] = "geheim-123",
            });
            var emptyConfig = new PluginConfiguration { ApiKey = string.Empty, Username = string.Empty, Password = "***" };
            Check(SourceSwitches.ReadyForDownload("subdl", emptyConfig)
                  && SourceSwitches.ReadyForUpload("subdl", emptyConfig),
                "ST-27: map full, legacy fields empty — SubDL is ready for download and upload");

            // (2) Karte fehlt, Altfelder gesetzt (Rueckfall).
            File.Delete(SourceSettingsFile.PathIn(readyDir, SubdlEngine.SourceKey));
            var oldConfig = new PluginConfiguration
            {
                ApiKey = "alt-api-key",
                Username = "alt@example.org",
                Password = "alt-passwort",
            };
            Check(SourceSwitches.ReadyForDownload("subdl", oldConfig)
                  && SourceSwitches.ReadyForUpload("subdl", oldConfig),
                "ST-27: map missing, legacy fields wasSet — the fallback makes SubDL ready");

            // (3) Neither map nor legacy fields set.
            var nichtsConfig = new PluginConfiguration { ApiKey = string.Empty, Username = string.Empty, Password = string.Empty };
            Check(!SourceSwitches.ReadyForDownload("subdl", nichtsConfig)
                  && !SourceSwitches.ReadyForUpload("subdl", nichtsConfig),
                "ST-27: neither map nor legacy fields wasSet — SubDL is ready in no direction");
        }
        finally
        {
            SourceSwitches.DataFolder = beforeReady;
            try { Directory.Delete(readyDir, true); } catch (IOException) { }
        }

        // (4) Source guard: SourceSwitches reads SubDL access only from the map.
        string switchesSource = File.ReadAllText(Path.Combine(plugin, "Sources", "SourceSwitches.cs"));
        Check(!switchesSource.Contains("config.ApiKey", StringComparison.Ordinal)
              && !switchesSource.Contains("config.Username", StringComparison.Ordinal)
              && !switchesSource.Contains("config.Password", StringComparison.Ordinal),
            "ST-27: SourceSwitches reads SubDL access only from the source map, not from the legacy fields");

        // -----------------------------------------------------------------------------------------
        // DL-31 (operator decision 01.01.2027): release names carrying the component ".forced"
        // are discarded as candidates, while ordinary candidates of the same language remain.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("DL-31: .forced release names are rejected");

        Check(Jellyfin.Plugin.SubScribe.Qa.AudioTrackChoice.IsForcedRelease("Movie.2020.forced.srt"),
            "DL-31: a release name with the .forced component is a forced release");
        Check(Jellyfin.Plugin.SubScribe.Qa.AudioTrackChoice.IsForcedRelease("Movie.2020.Forced.srt"),
            "DL-31: matching is case-insensitive");
        Check(!Jellyfin.Plugin.SubScribe.Qa.AudioTrackChoice.IsForcedRelease("Movie.2020.Unforced.srt"),
            "DL-31: Unforced is not treated as forced");
        Check(!Jellyfin.Plugin.SubScribe.Qa.AudioTrackChoice.IsForcedRelease("forced"),
            "DL-31: the word forced alone, without a separator, is not a forced release");
        Check(!Jellyfin.Plugin.SubScribe.Qa.AudioTrackChoice.IsForcedRelease("Movie.2020.forcedsubtitle.srt"),
            "DL-31: forced embedded in a larger word is not a component");
        Check(!Jellyfin.Plugin.SubScribe.Qa.AudioTrackChoice.IsForcedRelease("Movie.2020.deu.srt"),
            "DL-31: a normal release name is not forced");
        Check(!Jellyfin.Plugin.SubScribe.Qa.AudioTrackChoice.IsForcedRelease(null),
            "DL-31: a null release name is not forced");
    }

    /// <summary>
    /// SR-32: the subsource.net site in miniature — a title search and a page with one
    /// single episode and a season container. The names are from the real run on 30.11.2026,
    /// so container detection is measured against the same shape and not a made-up one.
    /// </summary>
    private sealed class SubsourcePacksFixture : HttpMessageHandler
    {
        private const string Title =
            "{\"data\":[{\"movieId\":94389,\"title\":\"The Rookie\",\"type\":\"tvseries\",\"releaseYear\":2018,\"season\":1,"
            + "\"subtitleCount\":2,\"imdbId\":\"tt7587890\"}],\"pagination\":{\"page\":1,\"pages\":1}}";

        private const string PageRef =
            "{\"data\":["
            + "{\"subtitleId\":2600001,\"language\":\"german\","
            + "\"releaseInfo\":[\"The.Rookie.S01E02.1080p.WEB.h264-ZeroQw4\"],"
            + "\"hearingImpaired\":false,\"files\":null,\"framerate\":25.0,\"downloads\":42,\"mediaType\":\"movie\"},"
            + "{\"subtitleId\":2575332,\"language\":\"german\","
            + "\"releaseInfo\":[\"The.Rookie.S01.1080p.AMZN.WEB-DL.DDP5.1.H.264-NTb\"],"
            + "\"hearingImpaired\":false,\"files\":20,\"framerate\":null,\"downloads\":311,\"mediaType\":\"tv\"}"
            + "],\"pagination\":{\"page\":1,\"pages\":1,\"limit\":20,\"total\":2}}";

        /// <summary>Gets how often the title search was asked.</summary>
        public int Searches { get; private set; }

        /// <summary>Gets how often a page was read.</summary>
        public int Pages { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.ToString();
            string? bodyValue = null;

            if (url.Contains("/movies/search", StringComparison.Ordinal))
            {
                Searches++;
                bodyValue = Title;
            }
            else if (url.Contains("/subtitles?", StringComparison.Ordinal))
            {
                Pages++;
                bodyValue = PageRef;
            }

            return Task.FromResult(bodyValue is null
                ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
                : new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(bodyValue, Encoding.UTF8, "application/json"),
                });
        }
    }


    /// <summary>ST-29: write a source file with exactly these fields (test rig)</summary>
    private static void SourceWrite(
        string dataDir, string key, IReadOnlyList<SourceField> schema, Dictionary<string, string> values)
    {
        var allItems = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in schema)
        {
            if (field.Key == SourceSwitches.UploadField) { allItems[field.Key] = "true"; }
            if (field.Key == SourceSwitches.DownloadField) { allItems[field.Key] = "true"; }
            if (field.Key == SourceSwitches.PacksField) { allItems[field.Key] = "true"; }
            if (field.Key == SourceSwitches.ReportField) { allItems[field.Key] = "true"; }
            if (field.Key == "preferSeasonZip") { allItems[field.Key] = "true"; }
        }

        foreach (var pairItem in values) { allItems[pairItem.Key] = pairItem.Value; }
        SourceSettingsFile.Save(dataDir, key, schema, allItems);
    }


    /// <summary>SR-24: a fixed clock for the operator example 13:22 -> 15:00.</summary>
    private sealed class FesteClock902 : TimeProvider
    {
        private readonly DateTimeOffset _now;

        public FesteClock902(DateTimeOffset now) => _now = now;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
