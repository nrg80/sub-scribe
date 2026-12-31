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
// ST-26_T / ST-26: die Grenze zwischen Plugin und Quellen-Engine.
//
// WARUM DIESE SUITE SO MISST UND NICHT ANDERS
//
//   Eine Grenze, die nur BESCHRIEBEN ist, hält nicht: sie verrottet beim ersten Umbau, weil niemand
//   merkt, dass eine Quelldatei plötzlich den Store kennt oder ein Pipeline-Zweig den Klassennamen
//   einer Engine. Diese Suite liest deshalb die Dateien auf beiden Seiten der Grenze und zählt die
//   öffentlichen Mitglieder des Kontrakts — und sie baut die ECHTE Registry, um die eine Frage zu
//   stellen, die der Ablauf stellt: „welche Quellen stehen im Pack-Slot?"
//
//   Die Prüfungen sind absichtlich Text- und Zählprüfungen an den Dateien, die die Grenze bilden:
//     (a) keine Datei unter Sources/<Quelle>/ nennt den Store oder die Pipeline,
//     (b) keine Datei in Pipeline/ oder Data/ nennt einen Engine-Namensraum,
//     (c) jede Engine ist über die Registry erreichbar und nennt Key und Capabilities,
//     (d) die vier Aufträge sind die EINZIGEN öffentlichen Methoden des Kontrakts,
//     (e) der HttpClient wird von außen gereicht — kein `new HttpClient` unter Sources/.
//
//   Kein Netz, kein Upload, keine Zugangsdaten: die Suite spricht mit keiner Quelle.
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
            Console.WriteLine(">>> SOURCES FEHLER: " + sourcesDir + " fehlt — ist " + root + " der Repo-Wurzelpfad?");
            return 2;
        }

        // -----------------------------------------------------------------------------------------
        // (a) Keine Datei unter Sources/<Quelle>/ nennt den Store oder die Pipeline.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(a) die Engine-Seite kennt weder Store noch Pipeline");
        var engineDateien = Directory.GetFiles(sourcesDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !string.Equals(Path.GetDirectoryName(f), sourcesDir, StringComparison.Ordinal))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        Check(engineDateien.Count >= 3,
            "ST-26: unter Sources/<Quelle>/ liegt je Quelle eine Datei (drei Adapter)",
            engineDateien.Count + " Datei(en): " + string.Join(", ", engineDateien.Select(Path.GetFileName)));

        var storeNamen = new[] { "Data.", "Pipeline." };
        var storeTreffer = engineDateien
            .SelectMany(f => storeNamen.SelectMany(n => TrefferZeilen(f, n)))
            .ToList();
        Check(storeTreffer.Count == 0,
            "ST-26 (a): keine Engine-Datei nennt `Data.` oder `Pipeline.`",
            storeTreffer.Count == 0 ? "0 Treffer" : string.Join(" | ", storeTreffer.Take(4)));

        var kennungsNamen = new[]
        {
            "ScribeDbContext", "SourceStore", "ContentHashRegistry", "ScribeIds", "MarkKind",
            "PackEntity", "PackKey", "OwnUploadId",
        };
        var kennungsTreffer = engineDateien
            .SelectMany(f => kennungsNamen.SelectMany(n => TrefferZeilen(f, n)))
            .ToList();
        Check(kennungsTreffer.Count == 0,
            "ST-26 (a)/(c): keine Engine-Datei nennt den Store oder eine unserer Kennungsformen",
            kennungsTreffer.Count == 0 ? "0 Treffer" : string.Join(" | ", kennungsTreffer.Take(4)));

        // Die Marken selbst ([xxxx], #yyyyy, #yyyyy#zzz, #yyyyy&zzz) dürfen in einer Engine nicht
        // gebaut werden — gemessen an ihrer Gestalt, nicht an einem Kommentar darüber.
        var markenTreffer = engineDateien
            .SelectMany(f => MarkenTreffer(f))
            .ToList();
        Check(markenTreffer.Count == 0,
            "ST-26 (c): keine Engine-Datei baut eine unserer Marken (`[xxxx]`, `#yyyyy`)",
            markenTreffer.Count == 0 ? "0 Treffer" : string.Join(" | ", markenTreffer.Take(4)));

        // -----------------------------------------------------------------------------------------
        // (b) Keine Datei in Pipeline/ oder Data/ nennt einen Engine-Namensraum.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(b) die Ablauf-Seite nennt nur den Kontrakt, keinen Engine-Namensraum");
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
            .SelectMany(f => engineNamen.SelectMany(n => TrefferZeilen(f, n)))
            .ToList();
        Check(ablaufTreffer.Count == 0,
            "ST-26 (b): keine Datei in Pipeline/ oder Data/ nennt eine Engine (nur den Kontrakt)",
            ablaufTreffer.Count == 0 ? "0 Treffer in " + ablaufDateien.Count + " Datei(en)" : string.Join(" | ", ablaufTreffer.Take(4)));

        // Der Kontrakt selbst darf dort stehen — sonst wäre die Grenze nicht benutzbar.
        string pipelineQuelle = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        Check(pipelineQuelle.Contains("Sources.SourceRegistry.Build(", StringComparison.Ordinal)
              && pipelineQuelle.Contains("Sources.SourceEngineContext(", StringComparison.Ordinal),
            "ST-26: der Ablauf baut die Registry und reicht den Kontext hinein — der Kontrakt ist benutzt, nicht zitiert");

        // -----------------------------------------------------------------------------------------
        // (c) Jede Engine ist über die Registry erreichbar und nennt Key + Capabilities.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(c) jede Engine ist in der Registry erreichbar und nennt Key + Capabilities");
        string registryQuelle = File.ReadAllText(Path.Combine(sourcesDir, "SourceRegistry.cs"));
        // Nur die ENGINES: seit SR-15 liegen auch Datenwerte der Quelle unter Sources/<Quelle>/
        // (Sprachtafeln). Die sind keine Engines und gehören nicht in die Registry — die Regel „jede
        // Engine wird ausdrücklich gebaut" bleibt davon unberührt.
        var engineKlassen = engineDateien
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .Where(n => n.EndsWith("Engine", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        var nichtEingetragen = engineKlassen
            .Where(k => !registryQuelle.Contains(k, StringComparison.Ordinal))
            .ToList();
        Check(nichtEingetragen.Count == 0 && engineKlassen.Count >= 3,
            "ST-26 (c): jede Engine-Datei wird in der Registry ausdrücklich gebaut (kein Reflection-Scan)",
            nichtEingetragen.Count == 0 ? string.Join(", ", engineKlassen) : "fehlt: " + string.Join(", ", nichtEingetragen));

        Check(!registryQuelle.Contains("GetTypes(", StringComparison.Ordinal)
              && !registryQuelle.Contains("Activator.CreateInstance", StringComparison.Ordinal)
              && !registryQuelle.Contains("IServiceProvider", StringComparison.Ordinal),
            "ST-26 (c): die Registry scannt nicht, sie baut — kein Reflection, kein DI-Container, kein Service-Locator");

        var config = new PluginConfiguration();
        var context = new SourceEngineContext(
            new HttpClient(),
            NullLogger.Instance,
            TimeProvider.System);

        config.TvSubtitlesUploadEnabled = true;
        var mitTvst = SourceRegistry.Build(context, config);
        config.TvSubtitlesUploadEnabled = false;
        var ohneTvst = SourceRegistry.Build(context, config);

        // SR-29: die neunte Quelle kommt dazu — addic7ed.com steht an dritter Stelle (SR-30).
        Check(mitTvst.Engines.Count == 9,
            "ST-26 (c): die Registry gibt die neun Engines als Liste heraus",
            string.Join(", ", mitTvst.Keys));

        Check(mitTvst.Keys.SequenceEqual(new[] { "subsource", "subf2m", "addic7ed", "tvsubtitles", "yts", "moviesubtitles", "subdl", "os", "wyzie" }),
            "ST-26 (c): die Schlüssel sind die Werte, die der Bestand in seiner Quellen-Spalte führt",
            string.Join(", ", mitTvst.Keys));

        var ohneKey = mitTvst.Engines
            .Where(e => string.IsNullOrWhiteSpace(e.Capabilities.Key) || string.IsNullOrWhiteSpace(e.Capabilities.DisplayName))
            .Select(e => e.GetType().Name)
            .ToList();
        Check(ohneKey.Count == 0,
            "ST-26 (c): jede Engine nennt ihren Key und ihren Anzeigenamen",
            ohneKey.Count == 0 ? "4 von 4" : "ohne: " + string.Join(", ", ohneKey));

        var nichtNachschlagbar = mitTvst.Keys
            .Where(k => mitTvst.ByKey(k) is null)
            .ToList();
        Check(nichtNachschlagbar.Count == 0 && mitTvst.ByKey("gibtesnicht") is null,
            "ST-26 (c): ByKey findet jede Engine und erfindet keine",
            nichtNachschlagbar.Count == 0 ? "4 von 4, unbekannt → null" : "fehlt: " + string.Join(", ", nichtNachschlagbar));

        var sprachlos = mitTvst.Engines
            .Where(e => e.Capabilities.Language?.ToSite("DEU") is not { Length: > 0 })
            .Select(e => e.Capabilities.Key)
            .ToList();
        Check(sprachlos.Count == 0,
            "ST-26: jede Engine bildet unsere ISO-Sprachen auf ihre Codes ab (DEU → Code der Quelle)",
            string.Join(", ", mitTvst.Engines.Select(e => e.Capabilities.Key + "→" + (e.Capabilities.Language?.ToSite("DEU") ?? "<null>"))));

        var subdlCap = mitTvst.ByKey("subdl")!.Capabilities;
        var tvstCap = mitTvst.ByKey("tvsubtitles")!.Capabilities;
        var msubCap = mitTvst.ByKey("moviesubtitles")!.Capabilities;
        Check(subdlCap.SearchesByImdb && !subdlCap.SearchesByName && subdlCap.CanSeasonPacks
              && tvstCap.SearchesByName && !tvstCap.SearchesByImdb
              && msubCap.SearchesByName && !msubCap.CanSeasonPacks && msubCap.CanReport,
            "ST-26: die Fähigkeiten beschreiben die Quellen ehrlich (SubDL über Id, tvst über Namen, Film ohne Packs, aber mit Meldeweg seit SR-32)",
            "subdl imdb=" + subdlCap.SearchesByImdb + " packs=" + subdlCap.CanSeasonPacks
            + ", tvst name=" + tvstCap.SearchesByName + ", msub packs=" + msubCap.CanSeasonPacks
            + " report=" + msubCap.CanReport);

        // Die vierte Quelle: Filme UND Serien, Suche über alle vier Schlüssel, Abgabe gebaut (aber ohne
        // Nachlauf), KEIN Meldeweg und KEIN Staffelpack — beides gemessen (404 auf den Melde-Pfad, kein
        // Behälter in der Schnittstelle), nicht behauptet.
        var osCap = mitTvst.ByKey("os")!.Capabilities;
        Check(osCap.CanUpload && !osCap.CanReport && !osCap.CanPostprocess
              && osCap.ServesSeries && osCap.ServesMovies
              && osCap.SearchesByImdb && osCap.SearchesByTmdb && osCap.SearchesByName && osCap.SearchesByHash
              && osCap.CanQuota && !osCap.CanOfferSeasonPacks && !osCap.CanSeasonPacks,
            "ST-26: die vierte Quelle sagt, was sie kann — Abgabe und Kontingent ja, Meldeweg und Behälter nein",
            "os upload=" + osCap.CanUpload + " report=" + osCap.CanReport
            + " packs=" + osCap.CanSeasonPacks + " quota=" + osCap.CanQuota
            + " imdb/tmdb/name/hash=" + osCap.SearchesByImdb + "/" + osCap.SearchesByTmdb + "/"
            + osCap.SearchesByName + "/" + osCap.SearchesByHash);

        // Die Sprachbrücke der vierten Quelle in beide Richtungen, samt dem DREI-buchstabigen Kennzeichen,
        // das nur die Abgabe braucht (sublanguageid). Gemessen ist die Liste der Seite (105 Kennzeichen,
        // GET /infos/languages) — hier wird die Umrechnung geprüft, nicht die Liste.
        Check(osCap.Language is not null
              && osCap.Language.ToSite("DEU") == "de" && osCap.Language.ToSite("ENG") == "en"
              && osCap.Language.ToSite("POR") == "pt-pt" && osCap.Language.ToSite("POB") == "pt-br"
              && OsLanguages.UploadCode("DEU") == "ger" && OsLanguages.UploadCode("ENG") == "eng"
              && osCap.Language.FromSite("de") == "DEU",
            "SR-15: die vierte Quelle rechnet unsere ISO-Kennzeichen auf ihre Zweisteller um — und zurück",
            "DEU→" + (osCap.Language?.ToSite("DEU") ?? "<null>")
            + " POR→" + (osCap.Language?.ToSite("POR") ?? "<null>")
            + " POB→" + (osCap.Language?.ToSite("POB") ?? "<null>")
            + " de→" + (osCap.Language?.FromSite("de") ?? "<null>")
            + " Upload(DEU)→" + (OsLanguages.UploadCode("DEU") ?? "<null>"));

        // -----------------------------------------------------------------------------------------
        // (d) Die vier Aufträge sind die EINZIGEN öffentlichen Methoden des Kontrakts.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(d) vier Aufträge, nicht mehr");
        // Die Eigenschaft bringt ihren Getter als Methode mit (get_Capabilities); die Zählung der
        // AUFTRÄGE lässt genau diese Zugriffsmethoden weg und zählt nur, was ein Auftrag ist.
        MethodInfo[] auftraege = typeof(ISourceEngine).GetMethods()
            .Where(m => !m.IsSpecialName)
            .ToArray();
        var namen = auftraege.Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
        Check(auftraege.Length == 4,
            "ST-26 (d): der Kontrakt hat genau VIER öffentliche Methoden (gezählt, nicht behauptet)",
            auftraege.Length + ": " + string.Join(", ", namen));
        Check(namen.SequenceEqual(new[] { "FetchAsync", "ReportAsync", "SearchAsync", "SendAsync" }),
            "ST-26 (d): es sind Suche, Hole, Sende und Melde — kein fünfter Auftrag",
            string.Join(", ", namen));
        Check(typeof(ISourceEngine).GetProperties().Length == 2
              && typeof(ISourceEngine).GetProperty("Capabilities") is not null
              && typeof(ISourceEngine).GetProperty("Fields") is not null,
            "ST-27 (d): der Kontrakt hat genau ZWEI Eigenschaften — die Fähigkeiten und die Felder (Eigenschaften getrennt von Aufträgen gezählt)",
            typeof(ISourceEngine).GetProperties().Length + " Eigenschaft(en): "
            + string.Join(", ", typeof(ISourceEngine).GetProperties().Select(p => p.Name)));

        // -----------------------------------------------------------------------------------------
        // Die Anfrage trägt ALLES, was wir über den Titel wissen — das ist Teil des Auftrags.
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
            "ST-26 (1): die Suchanfrage trägt alles über den Titel (Id, Name, Original, Jahr, Art, Staffel, Folge, Hash, Sprachen, HI, Pack)",
            fehlend.Count == 0 ? suchFelder.Length + " Felder" : "fehlt: " + string.Join(", ", fehlend));

        Check(typeof(SourceCandidate).GetProperty("Handle") is not null
              && typeof(SourceCandidate).GetProperty("IsPack") is not null
              && typeof(SourceFetchRequest).GetProperty("MemberName") is not null
              && typeof(SourceSendRequest).GetProperty("Comment") is not null
              && typeof(SourceSendRequest).GetProperty("Target") is not null
              && typeof(SourceSendRequest).GetProperty("Members") is not null
              && typeof(SourceReportRequest).GetProperty("RemoteId") is not null,
            "ST-26 (2)-(4): Griff, Pack-Zugehörigkeit, Mitgliedsname, Kommentar, Ziel, Mitglieder und fremde Kennung stehen in den Aufträgen");

        Check(typeof(SourceEngineContext).GetProperty("Http") is not null
              && typeof(SourceEngineContext).GetProperty("Logger") is not null
              && typeof(SourceEngineContext).GetProperty("Clock") is not null
              && typeof(SourceEngineContext).GetProperty("ArchiveCache") is not null,
            "ST-26 (b): der Kontext trägt HttpClient, Logger, Zeitgeber und den gemeinsamen Archiv-Cache");

        var fehlerArten = Enum.GetNames<SourceFault>();
        Check(new[] { "NotFound", "RateLimited", "AuthFailed", "Rejected", "Transient", "NoSearchBase" }
                .All(fehlerArten.Contains),
            "ST-26: die sechs normalisierten Fehler stehen im Kontrakt (NotFound, RateLimited, AuthFailed, Rejected, Transient, NoSearchBase)",
            string.Join(", ", fehlerArten));

        // -----------------------------------------------------------------------------------------
        // (e) Der HttpClient wird von außen gereicht.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(e) kein eigener HttpClient unter Sources/");
        var eigeneClients = Directory.GetFiles(sourcesDir, "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => TrefferZeilen(f, "new HttpClient(").Concat(TrefferZeilen(f, "new SocketsHttpHandler(")))
            .ToList();
        Check(eigeneClients.Count == 0,
            "ST-26 (e): keine Datei unter Sources/ legt einen eigenen HttpClient an",
            eigeneClients.Count == 0 ? "0 Treffer" : string.Join(" | ", eigeneClients.Take(4)));

        // -----------------------------------------------------------------------------------------
        // Der EINE Verdrahtungspunkt: die Frage nach dem Pack-Slot läuft über die Registry.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("Verdrahtung: der Pack-Slot kommt aus der Registry");
        Check(pipelineQuelle.Contains("private List<string> PackSlotSources() => _sources.PackSlot().ToList();", StringComparison.Ordinal),
            "ST-26: `PackSlotSources()` fragt die Registry statt zwei Namen zu verdrahten");
        Check(pipelineQuelle.Contains("var draussen = _sources.PackSlotExcluded();", StringComparison.Ordinal)
              && !pipelineQuelle.Contains("slotQuellen.Contains(PackEntity.TvSubtitlesSource)", StringComparison.Ordinal),
            "ST-26: auch der GRUND („nicht im Slot“) kommt aus der Registry — kein Quellenname in der Log-Zeile");
        Check(!pipelineQuelle.Contains("quellen.Add(PackEntity.TvSubtitlesSource)", StringComparison.Ordinal)
              && !pipelineQuelle.Contains("new List<string> { PackEntity.SubdlSource }", StringComparison.Ordinal),
            "ST-26: die beiden fest verdrahteten Namen sind aus der Slot-Frage verschwunden");

        Check(ohneTvst.PackSlot().SequenceEqual(new[] { "subdl" }),
            "ST-26: ohne tvst-Upload-Schalter ist der Slot `subdl` — wie vor der Umstellung",
            string.Join(", ", ohneTvst.PackSlot()));
        // SR-30: seit der neuen Vorgabe steht tvst VOR subdl — der Slot fuehrt ihn zuerst.
        Check(mitTvst.PackSlot().SequenceEqual(new[] { "tvsubtitles", "subdl" }),
            "ST-26/ST-36: mit eingeschaltetem tvst-Schalter ist der Slot `tvsubtitles, subdl` (Sitzreihe, SR-30)",
            string.Join(", ", mitTvst.PackSlot()));

        // -----------------------------------------------------------------------------------------
        // (f) ST-27: Einstellungen je Quelle — Erklärung, eigene Datei, Endpunkt, Geheimnisse.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(f) jede Quelle erklärt ihre Felder und liest ihre eigene Datei");

        // Ein Prüfwert, der nirgends echt ist und nur in diesem Temp-Verzeichnis steht. Er wird
        // verglichen, nie ausgegeben.
        const string PruefSchluessel = "pruefschluessel-4711";
        const string PruefKonto = "konto-pruefung";

        string tmp = Path.Combine(Path.GetTempPath(), "sources-suite-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var uebernahmeConfig = new PluginConfiguration { ApiKey = PruefSchluessel, Username = PruefKonto };

            // ---- D: die Übernahme beim ersten Start ----
            var ersterLauf = SourceSettingsSeed.Ensure(tmp, uebernahmeConfig);
            // Die vierte Quelle hat keinen Alt-Wert in der Plugin-Konfiguration (kein Konto, kein
            // Schlüssel) — sie bekommt beim ersten Start KEINE Datei, sondern lebt von den Vorgaben ihrer
            // Erklärung, bis der Betreiber ihren Schlüssel einträgt. Deshalb stehen hier weiter drei.
            string[] quellen = { "subdl", "tvsubtitles", "moviesubtitles" };
            Check(ersterLauf.Count == 3 && quellen.All(k => File.Exists(SourceSettingsFile.PathIn(tmp, k))),
                "ST-27 (D): der erste Start schreibt je Quelle GENAU EINE Datei unter sources/",
                string.Join(", ", ersterLauf));

            var subdlGelesen = SourceSettingsFile.Load(tmp, SubdlEngine.SourceKey, SubdlEngine.Declared);
            bool schluesselGleich = string.Equals(
                subdlGelesen.Secret(SubdlEngine.FieldApiKey), uebernahmeConfig.ApiKey, StringComparison.Ordinal);
            bool kontoGleich = string.Equals(
                subdlGelesen.Text(SubdlEngine.FieldAccount), uebernahmeConfig.Username, StringComparison.Ordinal);
            Check(subdlGelesen.IsConfigured && schluesselGleich && kontoGleich,
                "ST-27 (D): der aus der Datei gelesene Wert ist der bisherige (Schlüssel und Konto verglichen, nicht ausgegeben)",
                "Schlüssel gleich=" + schluesselGleich + ", Konto gleich=" + kontoGleich);

            string subdlDatei = SourceSettingsFile.PathIn(tmp, SubdlEngine.SourceKey);
            string subdlRoh = File.ReadAllText(subdlDatei);
            Check(subdlRoh.Contains("\"schema\": 1", StringComparison.Ordinal)
                  && subdlRoh.Contains("\"key\": \"subdl\"", StringComparison.Ordinal),
                "ST-27 (B): die Datei trägt Schema-Zahl und Quellenschlüssel — und die Werte daneben",
                subdlRoh.Split('\n').Length + " Zeilen, " + subdlRoh.Length + " Zeichen");

            byte[] vorZweitemLauf = File.ReadAllBytes(subdlDatei);
            var zweitemLauf = SourceSettingsSeed.Ensure(tmp, uebernahmeConfig);
            Check(zweitemLauf.Count == 0 && File.ReadAllBytes(subdlDatei).SequenceEqual(vorZweitemLauf),
                "ST-27 (D): ein zweiter Start schreibt nichts und ändert den gelesenen Wert nicht",
                "geschrieben: " + zweitemLauf.Count + " Datei(en)");

            // ---- B: eine Datei je Quelle, und keine zwei Quellen in derselben ----
            var kontext = new SourceEngineContext(
                new HttpClient(), NullLogger.Instance, TimeProvider.System, DataFolder: tmp);
            var registry = SourceRegistry.Build(kontext, uebernahmeConfig);

            var dateien = new[]
            {
                // ST-34: die Registry reicht die Engine durch eine sprechende Hülle — die konkrete
                // Engine kommt über Engine<T>() heraus, der Kontrakt bleibt der einzige Weg zum Auftrag.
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
                "ST-27 (B): jede Quelle liest ihre EIGENE Datei — sechs verschiedene Pfade, je <key>.json",
                string.Join(", ", dateien.Select(d => Path.GetFileName(d!))));

            // Eine kopierte Datei gehört weiter der Quelle, die in ihr steht: sie gilt für die andere
            // Quelle NICHT. Das ist die Sperre dagegen, dass zwei Engines dieselbe Datei benutzen.
            string tvstDatei = SourceSettingsFile.PathIn(tmp, TvstEngine.SourceKey);
            File.Copy(subdlDatei, tvstDatei, overwrite: true);
            var kopie = SourceSettingsFile.Load(tmp, TvstEngine.SourceKey, TvstEngine.Declared);
            Check(!kopie.IsConfigured && (kopie.Problem ?? string.Empty).Contains("subdl", StringComparison.Ordinal),
                "ST-27 (B): eine kopierte Datei gilt nicht — die Datei nennt ihren Quellenschlüssel, und der muss passen",
                kopie.Problem ?? "kein Hinweis");

            // ---- A/C: der Endpunkt liefert jedes erklärte Feld, und kein erfundenes ----
            var sicht = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(registry, tmp);
            // SR-29: neun Quellen seit addic7ed.com.
            Check(sicht.Count == 9 && sicht.Select(e => e.Key).SequenceEqual(registry.Keys),
                "ST-27 (C): der Endpunkt liefert je Quelle einen Eintrag, in der Reihenfolge der Registry",
                string.Join(", ", sicht.Select(e => e.Key)));

            var feldFehler = new List<string>();
            foreach (var eintrag in sicht)
            {
                var erklaert = registry.ByKey(eintrag.Key)!.Fields;
                if (eintrag.Fields.Count != erklaert.Count)
                {
                    feldFehler.Add(eintrag.Key + ": " + eintrag.Fields.Count + " statt " + erklaert.Count);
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
                "ST-27 (A)/(C): jedes erklärte Feld kommt im Endpunkt an — in Erklärungsreihenfolge, mit Beschriftung, Art und Pflicht —, und kein Feld wird erfunden",
                feldFehler.Count == 0
                    ? string.Join(", ", sicht.Select(e => e.Key + "=" + e.Fields.Count))
                    : string.Join(" | ", feldFehler));

            // ST-27: bedingte Pflichtfelder — SubDL verlangt Email/Passwort nur, wenn Upload an ist.
            string subdlTestDir = Path.Combine(Path.GetTempPath(), "sub-scribe-upload-required-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(subdlTestDir, "sources"));
            var subdlTestRegistry = SourceRegistry.Build(
                new SourceEngineContext(new HttpClient(), NullLogger.Instance, TimeProvider.System, DataFolder: subdlTestDir),
                new PluginConfiguration());
            Func<string?> vorherDataFolder = SourceSwitches.DataFolder;
            SourceSwitches.DataFolder = () => subdlTestDir;
            try
            {
                // (1) API-Key da, Upload aus, kein Login -> configured und nimmt teil.
                SourceSettingsFile.Save(subdlTestDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [SubdlEngine.FieldApiKey] = PruefSchluessel,
                    [SubdlEngine.FieldUploadEnabled] = "false",
                    [SubdlEngine.FieldDownloadEnabled] = "true",
                });
                var subdlEintragUploadAus = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(subdlTestRegistry, subdlTestDir)
                    .Single(e => e.Key == SubdlEngine.SourceKey);
                Check(subdlEintragUploadAus.Configured && subdlEintragUploadAus.Participates,
                    "ST-27: SubDL mit API-Key, Upload aus, kein Login ist configured und nimmt teil",
                    "Configured=" + subdlEintragUploadAus.Configured + " Participates=" + subdlEintragUploadAus.Participates);

                // (2) API-Key da, Upload an, Email/Passwort leer -> not configured, Hinweis auf Feld, participates false.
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
                    "ST-27: SubDL mit API-Key, Upload an, Email/Passwort leer ist nicht configured und meldet das Feld",
                    "Configured=" + subdlEintragUploadAnOhneLogin.Configured + " Participates=" + subdlEintragUploadAnOhneLogin.Participates + " Hint=" + subdlEintragUploadAnOhneLogin.Hint);

                // (3) API-Key da, Upload an, Email/Passwort gesetzt -> configured.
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
                    "ST-27: SubDL mit API-Key, Upload an, Email/Passwort gesetzt ist configured",
                    "Configured=" + subdlEintragUploadAnMitLogin.Configured);
            }
            finally
            {
                SourceSwitches.DataFolder = vorherDataFolder;
                try { Directory.Delete(subdlTestDir, recursive: true); } catch (IOException) { }
            }

            // ST-28/ST-32: die Karte zeigt die wirksame Richtung — Dateiwert, sonst Altwert, sonst Quellenstandard.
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
                // (1) Datei ohne uploadEnabled, Altwert Upload an -> Kartenwert "true", macht mit.
                SourceSettingsFile.Save(tvstTestDir, TvstEngine.SourceKey, TvstEngine.Declared, new Dictionary<string, string>(StringComparer.Ordinal));
                var tvstOhneUploadFlag = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(tvstTestRegistry, tvstTestDir, tvstConfig)
                    .Single(e => e.Key == TvstEngine.SourceKey);
                string tvstUploadOhneFlag = tvstOhneUploadFlag.Fields.First(f => f.Key == SourceSwitches.UploadField).Value;
                Check(tvstOhneUploadFlag.Configured && tvstOhneUploadFlag.Participates && tvstUploadOhneFlag == "true",
                    "ST-28/ST-32: tvst ohne Dateiwert, Altwert Upload an zeigt 'true' und nimmt teil",
                    "Configured=" + tvstOhneUploadFlag.Configured
                    + " Participates=" + tvstOhneUploadFlag.Participates
                    + " UploadValue=" + tvstUploadOhneFlag);

                // (2) Datei uploadEnabled=false -> Kartenwert "false", nimmt wegen Download noch teil.
                SourceSettingsFile.Save(tvstTestDir, TvstEngine.SourceKey, TvstEngine.Declared, new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [SourceSwitches.UploadField] = "false",
                    [SourceSwitches.DownloadField] = "true",
                });
                var tvstUploadAus = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(tvstTestRegistry, tvstTestDir, tvstConfig)
                    .Single(e => e.Key == TvstEngine.SourceKey);
                string tvstUploadWert = tvstUploadAus.Fields.First(f => f.Key == SourceSwitches.UploadField).Value;
                Check(tvstUploadAus.Configured && tvstUploadAus.Participates && tvstUploadWert == "false",
                    "ST-28/ST-32: tvst mit uploadEnabled=false zeigt 'false' und nimmt ueber Download teil",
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
                    + (f.Default.Length == 0 ? "[leer]" : f.Default)))
                .ToList();
            // ST-28: die beiden Richtungsschalter stehen VOR den Zugängen — die gröbste Frage an eine
            // Quelle zuerst. moviesubtitles führt nur den Download (TM-14).
            // ST-30: die ADRESSE ist kein Feld mehr (Betreiberansage 22.11.2026: „Url is fixed, no gui
            // need") — sie steht als Konstante im Client dieses Builds. tvsubtitles erklärt damit nur noch
            // seine beiden Richtungen.
            // ST-29: die vier Moeglichkeiten stehen als Badges oben auf der Karte; tvsubtitles erklaert
            // jetzt auch die Staffel-ZIP (Betreiberansage "Seadon zip toggle also for tvst"), moviesubtitles
            // nur den Download (TM-14).
            var erwarteteFelder = new[]
            {
                // SR-30 (Bedieneranweisung 20.12.2026): die Reihenfolge der Erklaerung folgt der
                // Sitzreihe — subsource, subf2m, addic7ed, tvst, yts, mst, subdl, os, wyzie.
                "subsource downloadEnabled = true",
                "subsource apiKey = [leer]",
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
                "subdl apiKey = [leer]",
                "subdl account = [leer]",
                "subdl password = [leer]",
                "subdl preferSeasonZip = true",
                "subdl uploadContinueAfterLimit = true",
                "subdl downloadContinueAfterLimit = true",
                "subdl allowAiTranslatedSubs = false",
                "os uploadEnabled = false",
                "os downloadEnabled = true",
                "os apiKey = [leer]",
                "os account = [leer]",
                "os password = [leer]",
                "os allowAiTranslatedSubs = false",
                "wyzie downloadEnabled = true",
                "wyzie apiKey = [leer]",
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
                // SR-39 (Betreiber 23.12.2026: "Auch mit pack Schalter fuer whyzie"): die Staffelfrage
                // haengt am gemeinsamen Packs-Schalter und ist standardmaessig aus.
                "wyzie packsEnabled = false"
            };
            Check(!SubdlEngine.Declared.Any(f => f.Key == SubdlEngine.FieldBaseUrl)
                  && !TvstEngine.Declared.Any(f => f.Key == TvstEngine.FieldBaseUrl)
                  && !MsubEngine.Declared.Any(f => f.Key == MsubEngine.FieldBaseUrl),
                "ST-30: keine Quelle erklärt die ADRESSE als Feld — sie ist fest im Client dieses Builds "
                + "(Betreiberansage: Url is fixed, no gui need)");
            // ST-30: und keine Meldung mehr ueber ein Feld, das es nicht gibt. Auf prod stand nach dem
            // Deploy bei JEDEM Aufruf des Endpunkts dreimal "names the address \"\"" im Log — der Vergleich
            // las den Vorgabewert eines nicht mehr erklaerten Feldes. Der Text darf nicht zurueckkommen.
            string[] quellDateien = Directory.GetFiles(
                Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Sources"), "*Engine.cs", SearchOption.AllDirectories);
            var adressMeldungen = quellDateien
                .SelectMany(f => TrefferZeilen(f, "names the address"))
                .ToList();
            Check(adressMeldungen.Count == 0,
                "ST-30: keine Engine vergleicht die Adresse aus der Datei mit der Konstante des Builds — die "
                + "Meldung ueber ein nicht erklartes Feld ist Rauschen",
                string.Join(" | ", adressMeldungen));

            // ST-31 (Betreiberansage 22.11.2026: „Und order muss jetzt auf der general gui sein. Und für
            // jede Anzahl quellen funktionieren."): die Reihenfolge ist eine LISTE von Schluesseln und
            // wirkt fuer jede Anzahl. Die Familie wird auf ihre Seite fuer die Medienart aufgeloest,
            // Unbekanntes faellt weg, Ungenanntes wird angehaengt, und ohne Liste gilt der Alt-Wert.
            var reiheKonfig = new Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration
            {
                SourceOrderList = "moviesubtitles,subdl,tvsubtitles,unbekannt",
            };
            var reiheFilm = Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder.Sequence(reiheKonfig, isSeries: false);
            var reiheSerie = Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder.Sequence(reiheKonfig, isSeries: true);
            // Die vierte Quelle wird angehaengt (sie steht in keiner gespeicherten Liste) — die drei
            // genannten behalten ihre Reihenfolge, die neue steht dahinter.
            // SR-29: die neunte Quelle (addic7ed.com) traegt Serien UND Filme — beide Reihen wachsen um eins.
            Check(reiheFilm.Count == 8
                  && reiheFilm.Contains(Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Yts)
                  && Position(reiheFilm, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.MovieSubtitles)
                     < Position(reiheFilm, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Subdl)
                  && reiheFilm.Last() == Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Wyzie,
                "ST-31/SR-29: die gespeicherte Liste gilt fuer Filme — die Familie wird auf ihre Filmseite aufgeloest, genannte Quellen behalten ihre Folge, keine faellt heraus",
                string.Join(", ", reiheFilm));
            Check(reiheSerie.Count == 7
                  && reiheSerie.Contains(Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.TvSubtitles)
                  && Position(reiheSerie, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.TvSubtitles)
                     < Position(reiheSerie, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Subdl)
                  && reiheSerie.Last() == Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Wyzie,
                "ST-31/SR-29: dieselbe Liste gilt fuer Serien — dort fuehrt tvsubtitles.net",
                string.Join(", ", reiheSerie));

            //  (gemessen auf prod am 20.12.2026): die gespeicherte Liste nennt sieben Quellen
            // und yts nicht. yts muss dann VOR moviesubtitles stehen (Sitz 5/8), nicht dahinter.
            var wieProd = new Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration
            {
                SourceOrderList = "subsource,subdl,subf2m,tvsubtitles,moviesubtitles,os,wyzie",
            };
            var reiheProd = Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder.Sequence(wieProd, isSeries: false);
            Check(reiheProd.Count == 8
                  && Position(reiheProd, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Yts)
                     < Position(reiheProd, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.MovieSubtitles),
                ": eine Quelle, die die gespeicherte Liste nicht nennt, nimmt ihren Sitzplatz ein — auf der Prod-Liste steht yts vor moviesubtitles",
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
            //  (Betreiberanweisung 20.12.2026): was die Liste nicht nennt, nimmt seinen
            // SITZPLATZ ein — nicht das Ende. yts steht damit vor moviesubtitles, auch wenn die
            // gespeicherte Liste sieben alte Quellen nennt und yts nicht kennt.
            Check(restFilm.Count == 8
                  && restFilm.Contains(Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Subdl)
                  && restFilm.Contains(Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.MovieSubtitles)
                  && restFilm.Contains(Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Yts)
                  && Position(restFilm, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Yts)
                     < Position(restFilm, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.OpenSubtitles)
                  && Position(restFilm, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Subf2m)
                     < Position(restFilm, Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Yts)
                  && restFilm.Last() == Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Wyzie,
                "ST-31/SR-29/: keine Quelle faellt still heraus, und eine ungenannte Quelle nimmt ihren Sitzplatz ein",
                string.Join(", ", restFilm));

            var ohneListe = new Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration
            {
                DownloadOrder = Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration.DownloadSourceOrder.SubdlFirst,
            };
            var altSerie = Jellyfin.Plugin.SubScribe.Api.Endpoints.SourceOrder.Sequence(ohneListe, isSeries: true);
            Check(altSerie[0] == Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Subdl,
                "ST-31: ohne gespeicherte Liste gilt weiter die alte Zwei-Werte-Einstellung",
                string.Join(", ", altSerie));

            // ST-30 (Betreiberansage 22.11.2026: „Too much talk in sources gui description. See previous
            // implementation"): jede Beschreibung ist ein paar Woerter — wie in der vorherigen Umsetzung
            // („Default: off."). Ein Satz mit Begruendung gehoert in die Doku, nicht auf die Karte.
            // ST-30 (Betreiberansage 22.11.2026: „und das bla blah weglassen … keine weitere Beschreibung"):
            // eine Karte traegt GAR KEINE Beschreibung mehr — nur Beschriftungen und Schalter.
            // CF-10 (Betreiberantwort 25.11.2026: "80"): ein Feld DARF eine kurze Zeile Hilfe tragen — eine
            // Zeile, hoechstens 80 Zeichen. Das Verbot aus ST-30 ("und das bla blah weglassen") war als
            // Verbot gelesen, gemeint war "kurz". Alles andere jener Regel gilt weiter (kein Platzhalter,
            // keine set/not-set-Zeile, keine Anfrage-pro-Staffel-Notiz).
            var mitText = registry.Engines
                .SelectMany(e => e.Fields.Select(f => (Quelle: e.Capabilities.Key, Feld: f.Key, Text: f.Help)))
                .Where(t => !string.IsNullOrWhiteSpace(t.Text))
                .ToList();
            var mehrzeilig = mitText.Where(t => t.Text!.Contains('\n')).ToList();
            Check(mehrzeilig.Count == 0,
                "CF-10: ein Hinweis ist EINE Zeile - kein Text mit Zeilenumbruch",
                mehrzeilig.Count == 0 ? "0 mehrzeilige" : string.Join(" | ",
                    mehrzeilig.Select(t => t.Quelle + "/" + t.Feld)));
            var zuLang = mitText.Where(t => t.Text!.Length > 80).ToList();
            Check(zuLang.Count == 0,
                "CF-10: kein Hinweistext ist laenger als 80 Zeichen",
                zuLang.Count == 0
                    ? (mitText.Count == 0 ? "0 Hinweise" : mitText.Count + " Hinweise, laengster "
                        + mitText.Max(t => t.Text!.Length) + " Zeichen")
                    : string.Join(" | ", zuLang.Select(t => t.Quelle + "/" + t.Feld + " = " + t.Text!.Length + " Zeichen")));

            // CF-10 (Betreiberansage 25.11.2026: „Beschreibung api key anpassen (Free API key after
            // registration under Subdl.com << link wie bei tmdb"): ein Hinweis darf eine Adresse als Link
            // tragen. Die Quelle liefert dafür KEIN Markup, sondern Adresse und das Wort, das im Text zum
            // Link wird — der Text bleibt damit derselbe Satz und die Seite baut den Anker.
            var mitAdresse = registry.Engines
                .SelectMany(e => e.Fields.Select(f => (Quelle: e.Capabilities.Key, Feld: f.Key, f.Help, f.HelpUrl, f.HelpLink)))
                .Where(t => !string.IsNullOrWhiteSpace(t.HelpUrl) || !string.IsNullOrWhiteSpace(t.HelpLink))
                .ToList();
            var halbe = mitAdresse
                .Where(t => string.IsNullOrWhiteSpace(t.HelpUrl) || string.IsNullOrWhiteSpace(t.HelpLink))
                .ToList();
            Check(halbe.Count == 0,
                "CF-10: eine Adresse kommt nur als Paar - Linkwort UND Adresse, nie einzeln",
                halbe.Count == 0 ? mitAdresse.Count + " Felder mit Adresse" : string.Join(" | ",
                    halbe.Select(t => t.Quelle + "/" + t.Feld)));
            var kaputt = mitAdresse
                .Where(t => !t.HelpUrl!.StartsWith("https://", StringComparison.Ordinal)
                            || !(t.Help ?? string.Empty).Contains(t.HelpLink!, StringComparison.Ordinal))
                .ToList();
            Check(kaputt.Count == 0,
                "CF-10: die Adresse ist https, und ihr Linkwort steht woertlich im Hilfetext",
                kaputt.Count == 0 ? string.Join(", ", mitAdresse.Select(t => t.Quelle + "/" + t.Feld + " -> " + t.HelpLink))
                    : string.Join(" | ", kaputt.Select(t => t.Quelle + "/" + t.Feld)));

            // ST-29: die Art der Quelle steht als Variable in den Faehigkeiten — nicht als Name.
            var arten = registry.Engines.ToDictionary(
                e => e.Capabilities.Key,
                e => (e.Capabilities.ServesSeries, e.Capabilities.ServesMovies));
            Check(arten["subdl"] == (true, true)
                  && arten["tvsubtitles"] == (true, false)
                  && arten["moviesubtitles"] == (false, true)
                  && arten["os"] == (true, true),
                "ST-29: jede Quelle sagt, ob sie Serien, Filme oder beides fuehrt",
                string.Join(", ", arten.Select(kv => kv.Key + "=" + (kv.Value.ServesSeries ? "S" : "")
                    + (kv.Value.ServesMovies ? "F" : ""))));

            // ST-30 (Betreiberbefund 22.11.2026: „Not sure what access means for mst."): kein Feld, das
            // nichts abfragt. moviesubtitles verlangt keinen Zugang — also erklaert die Engine keinen.
            Check(MsubEngine.Declared.All(f => f.Key != MsubEngine.FieldAccess)
                  && registry.Engines.SelectMany(e => e.Fields).All(f => f.Key != "access"),
                "ST-30: moviesubtitles fuehrt kein Feld Access mehr — die Seite verlangt keinen Zugang",
                "Felder: " + string.Join(", ", MsubEngine.Declared.Select(f => f.Key)));

            // ST-28/CF-15: API key, Email, Password — so, wie der Betreiber sie nennt. Geheimnisse sind
            // die beiden Schluessel und das Passwort; die Adresse bleibt gewoehnlicher Text.
            var zugang = SubdlEngine.Declared.Where(f => f.Key is "apiKey" or "account" or "password").ToList();
            Check(zugang.Count == 3
                  && zugang[0].Kind == SourceFieldKind.Secret
                  && zugang[1].Kind == SourceFieldKind.Text && zugang[1].Label == "Email"
                  && zugang[2].Kind == SourceFieldKind.Secret && zugang[2].Label == "Password",
                "ST-28/CF-15: die Karte fuehrt API key, Email und Password — zwei Schluessel und ein Passwort als Geheimnis",
                string.Join(" | ", zugang.Select(f => f.Key + "/" + f.Label + "/" + f.Kind)));

            // -------------------------------------------------------------------------------------
            // ST-33 (Betreiberfrage 22.11.2026: "Bitte einmal schauen ob die schalter auch alle
            // ausgewertet werden. Fuer die endpoints insbesondere" und "Mst geht nicht off"): JEDER
            // Schalter JEDER Quelle muss eine Wirkung haben, die man messen kann — nicht nur in der
            // Datei stehen. Geprueft wird je Quelle: Richtung aus -> IsDownloadEnabled/IsUploadEnabled
            // falsch, Pack aus -> PackSlot ohne die Quelle, Meldung aus -> CanReport falsch.
            // -------------------------------------------------------------------------------------
            string schalterDir = Path.Combine(Path.GetTempPath(), "sub-scribe-schalter-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(schalterDir, "sources"));
            Func<string?> vorherSchalter = SourceSwitches.DataFolder;
            SourceSwitches.DataFolder = () => schalterDir;
            try
            {
                var schalterConfig = new PluginConfiguration();

                // (1) Alle vier an: die Quelle nimmt teil, steht im Pack-Slot und darf melden.
                QuelleSchreiben(schalterDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new());
                QuelleSchreiben(schalterDir, TvstEngine.SourceKey, TvstEngine.Declared, new());
                QuelleSchreiben(schalterDir, MsubEngine.SourceKey, MsubEngine.Declared, new());

                var alleAn = SourceRegistry.Build(kontext, schalterConfig);
                Check(schalterConfig.IsDownloadEnabled(SubtitleProvider.MovieSubtitles)
                      && schalterConfig.IsDownloadEnabled(SubtitleProvider.TvSubtitles)
                      && schalterConfig.IsDownloadEnabled(SubtitleProvider.Subdl),
                    "ST-33: mit den vier Schaltern an laufen alle drei Quellen",
                    "subdl/tvst/mst = "
                    + schalterConfig.IsDownloadEnabled(SubtitleProvider.Subdl) + "/"
                    + schalterConfig.IsDownloadEnabled(SubtitleProvider.TvSubtitles) + "/"
                    + schalterConfig.IsDownloadEnabled(SubtitleProvider.MovieSubtitles));

                Check(alleAn.PackSlot().SequenceEqual(new[] { "tvsubtitles", "subdl" }),
                    "ST-33: mit Packs an stehen beide Behaelter-Quellen im Slot (tvst zuerst, SR-30)",
                    string.Join(", ", alleAn.PackSlot()));

                Check(alleAn.ByKey(SubdlEngine.SourceKey)!.Capabilities.CanReport
                      && alleAn.ByKey(TvstEngine.SourceKey)!.Capabilities.CanReport,
                    "ST-33: mit Meldung an haben subdl und tvst einen Meldeweg");

                // (2) moviesubtitles.org: Download aus — der Betreiberbefund "Mst geht nicht off".
                QuelleSchreiben(schalterDir, MsubEngine.SourceKey, MsubEngine.Declared, new()
                {
                    [MsubEngine.FieldDownloadEnabled] = "false",
                });
                Check(!schalterConfig.IsDownloadEnabled(SubtitleProvider.MovieSubtitles),
                    "ST-33: moviesubtitles.org geht mit seinem Download-Schalter WIRKLICH aus",
                    "IsDownloadEnabled(MovieSubtitles) = "
                    + schalterConfig.IsDownloadEnabled(SubtitleProvider.MovieSubtitles));
                Check(schalterConfig.IsDownloadEnabled(SubtitleProvider.Subdl),
                    "ST-33: und reisst die anderen Quellen nicht mit",
                    "subdl = " + schalterConfig.IsDownloadEnabled(SubtitleProvider.Subdl));

                // (3) tvsubtitles.net: Download aus.
                QuelleSchreiben(schalterDir, TvstEngine.SourceKey, TvstEngine.Declared, new()
                {
                    [SourceSwitches.DownloadField] = "false",
                });
                Check(!schalterConfig.IsDownloadEnabled(SubtitleProvider.TvSubtitles),
                    "ST-33: tvsubtitles.net geht mit seinem Download-Schalter aus",
                    "IsDownloadEnabled(TvSubtitles) = "
                    + schalterConfig.IsDownloadEnabled(SubtitleProvider.TvSubtitles));

                // (4) Packs aus: die Quelle faellt aus dem Slot, wird aber als "draussen" genannt.
                QuelleSchreiben(schalterDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new()
                {
                    [SourceSwitches.PacksField] = "false",
                });
                var ohnePacks = SourceRegistry.Build(kontext, schalterConfig);
                Check(!ohnePacks.ByKey(SubdlEngine.SourceKey)!.Capabilities.CanSeasonPacks,
                    "ST-33: der Pack-Schalter von SubDL wirkt auf die Faehigkeit",
                    "CanSeasonPacks = " + ohnePacks.ByKey(SubdlEngine.SourceKey)!.Capabilities.CanSeasonPacks);
                Check(ohnePacks.PackSlot().SequenceEqual(new[] { "tvsubtitles" }),
                    "ST-33: und nimmt SubDL aus dem Pack-Slot",
                    string.Join(", ", ohnePacks.PackSlot()));
                Check(ohnePacks.PackSlotExcluded().Contains(SubdlEngine.SourceKey),
                    "ST-33: die ausgeschlossene Quelle wird als Grund genannt, nicht verschwiegen",
                    string.Join(", ", ohnePacks.PackSlotExcluded()));

                // (5) Meldung aus.
                QuelleSchreiben(schalterDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new()
                {
                    [SourceSwitches.ReportField] = "false",
                });
                var ohneMeldung = SourceRegistry.Build(kontext, schalterConfig);
                Check(!ohneMeldung.ByKey(SubdlEngine.SourceKey)!.Capabilities.CanReport,
                    "ST-33: der Melde-Schalter von SubDL wirkt auf die Faehigkeit",
                    "CanReport = " + ohneMeldung.ByKey(SubdlEngine.SourceKey)!.Capabilities.CanReport);

                // (6) Upload aus (nur die Quellen, die hochladen koennen).
                QuelleSchreiben(schalterDir, TvstEngine.SourceKey, TvstEngine.Declared, new()
                {
                    [SourceSwitches.UploadField] = "false",
                });
                Check(!schalterConfig.IsUploadEnabled(SubtitleProvider.TvSubtitles),
                    "ST-33: tvsubtitles.net geht mit seinem Upload-Schalter aus",
                    "IsUploadEnabled(TvSubtitles) = "
                    + schalterConfig.IsUploadEnabled(SubtitleProvider.TvSubtitles));
            }
            finally
            {
                SourceSwitches.DataFolder = vorherSchalter;
                try { Directory.Delete(schalterDir, true); } catch (IOException) { }
            }

            // -------------------------------------------------------------------------------------
            // ST-35 (Betreiberansage 22.11.2026: „Nur subdl fällt aus"): ein erschöpftes Kontingent
            // oder ein abgelehnter Schlüssel nimmt EINE Quelle aus dem Lauf — nicht den Lauf.
            // -------------------------------------------------------------------------------------
            string f713Download = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
            Check(!f713Download.Contains("_stopRun = true", StringComparison.Ordinal)
                  && !f713Download.Contains("_stopRun = false", StringComparison.Ordinal),
                "ST-35: der Download-Lauf kennt keinen Abbruch des GANZEN Laufs wegen eines Kontingents mehr",
                "_stopRun ist aus dem Code verschwunden");
            // CF-23: der 429 nimmt die HAUPTSUCHE aus dem Lauf — gewaehlt ueber ihre Faehigkeit, nicht
            // ueber ihren Namen.
            Check(f713Download.Contains("MerkeQuelleTot(MainSearchKey)", StringComparison.Ordinal),
                "ST-35: ein Download-429 nimmt die Hauptsuche aus dem Lauf",
                "MerkeQuelleTot(MainSearchKey) im 429-Zweig");
            Check(f713Download.Contains("if (!hauptsucheLief)", StringComparison.Ordinal)
                  && f713Download.Contains("if (!hauptsucheLief)", StringComparison.Ordinal)
                  && f713Download.Contains("ST-35: NOT the whole run ends here", StringComparison.Ordinal),
                "ST-35: faellt die Hauptsuche aus, arbeitet der Vorgang mit den anderen Quellen weiter",
                "continue statt return");

            string f713Upload = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
            // CF-23: die Frage lautet jetzt „darf diese Quelle ueberhaupt senden (ihre Faehigkeit) und
            // ist sie in diesem Lauf noch dabei" — gefragt mit dem Schluessel.
            Check(f713Upload.Contains("_sources.UploadOn(key) && !_quellenAus.Contains(key)", StringComparison.Ordinal),
                "ST-35: der Upload fragt Schalter UND Ausfall — eine ausgefallene Quelle tritt nicht mehr an",
                "_sources.UploadOn(key) && !_quellenAus.Contains(key)");
            Check(f713Upload.Contains("_quellenAus.Add(MainSearchKey)", StringComparison.Ordinal)
                  && !f713Upload.Contains("stopping upload run early", StringComparison.Ordinal),
                "ST-35: ein Upload-429 nimmt die Hauptsuche aus dem Lauf, statt den Lauf zu beenden",
                "kein 'stopping upload run early' mehr");

            // ST-35 (Betreiberansage 22.11.2026: „Gilt eigentlich generell. Wenn eine Quelle ausfällt
            // machen die anderen weiter"): die Regel gilt für JEDEN Ausfallgrund einer Quelle, nicht nur
            // für das Kontingent.
            Check(!f713Upload.Contains("API key rejected (403) — upload stopped", StringComparison.Ordinal)
                  && !f713Upload.Contains("hourly cap (500/h) — run stopped", StringComparison.Ordinal),
                "ST-35: auch ein abgelehnter Schlüssel und das Stundenbudget beenden den Upload-Lauf nicht mehr",
                "kein 'upload stopped' und kein 'run stopped' mehr");
            Check(f713Upload.Contains("the other sources keep uploading. Check the credentials (ST-35)", StringComparison.Ordinal)
                  && f713Upload.Contains("the other sources keep uploading (ST-35). Next SubDL budget", StringComparison.Ordinal),
                "ST-35: beide Faelle nennen die Regel im Klartext (nur diese Quelle ist draussen)",
                "zwei Meldungen mit der Regel");

            // ST-35: eine Quelle, die in den Timeout laeuft, bleibt fuer den Rest des Laufs draussen —
            // sonst zahlt jede weitere Spur erneut den vollen Client-Timeout.
            Check(f713Upload.Contains("_quellenAus.Add(Api.Endpoints.Provenance.Name(quelle))", StringComparison.Ordinal)
                  && f713Upload.Contains("(ST-35)", StringComparison.Ordinal)
                  && f713Upload.Contains("the other source keeps going", StringComparison.Ordinal),
                "ST-35: ein Timeout nimmt die Quelle fuer den Rest des Laufs heraus, die andere macht weiter",
                "Merker + Meldung im Timeout-Zweig");

            // ST-45 (Ansage 23.11.2026: "Eine regel statt 3 ist besser. Geht mehr darum den code so zu
            // formulieren, das er auch mit einer vierten, fuenften, etc... Endpoint funktioniert"): das Tor
            // zaehlt keine Quellen mehr auf — es laeuft eine Liste durch, und die eine Regel gilt fuer jedes
            // Ziel. Die Ziele baut die Registry aus ihren Engines.
            string tor = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Api/Endpoints/UploadGate.cs"));
            int regelStart = tor.IndexOf("public static UploadGateResult Decide(string? origin", StringComparison.Ordinal);
            int regelEnde = tor.IndexOf("public static IReadOnlyList<UploadTarget> TargetsFrom", StringComparison.Ordinal);
            string regelRumpf = regelStart > 0 && regelEnde > regelStart ? tor[regelStart..regelEnde] : string.Empty;
            // ST-45: die Herkunft wird EINMAL gefragt (sie haengt nicht vom Ziel ab), die Schleife fragt
            // je Ziel nur noch Schalter und Marke. Kein Quellenname, kein Scheinziel.
            Check(regelRumpf.Length > 0
                  && regelRumpf.Contains("foreach (var ziel in targets)", StringComparison.Ordinal)
                  && regelRumpf.Contains("var herkunftErlaubt = Provenance.MayUpload(origin);", StringComparison.Ordinal)
                  && regelRumpf.Split("Provenance.MayUpload(origin)").Length - 1 == 1
                  && !regelRumpf.Contains("SubtitleProvider.", StringComparison.Ordinal),
                "ST-45/ST-45: eine Regel, einmal gefragt, n Ziele in der Schleife — ohne Scheinziel",
                "Rumpf ohne Quellenname");

            Check(tor.Contains("foreach (var engine in sources.Engines)", StringComparison.Ordinal)
                  && tor.Contains("if (!faehig.CanUpload)", StringComparison.Ordinal)
                  && tor.Contains("isSeries ? !faehig.ServesSeries : !faehig.ServesMovies", StringComparison.Ordinal),
                "ST-45: die Ziele kommen aus der Registry — eine weitere Engine ist ohne Aenderung dabei",
                "TargetsFrom fragt jede Engine");

            // Vier Quellen, davon eine gesperrt: die Regel sperrt ALLE, sobald die Herkunft bekannt ist —
            // unabhaengig davon, wie viele Quellen es gibt.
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
                "ST-45: vier und fuenf Quellen laufen ohne Aenderung — bekannte Herkunft sperrt alle, Marke sperrt eine",
                "bekannt=" + torBekannt.AllowedCount + " unbekannt=" + torUnbekannt.AllowedCount);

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
                    "ST-28: Email und Passwort aus der Datei stehen am Client, den der Lauf benutzt — die "
                    + "Datei schlaegt den Alt-Wert",
                    "Benutzer=" + zugangClient.Username + " Passwort gesetzt="
                    + (zugangClient.Password is { Length: > 0 }));
            }
            finally
            {
                SourceSwitches.DataFolder = vorherZugang;
                try { Directory.Delete(zugangDir, true); } catch (IOException) { }
            }

            // ST-29: die beiden neuen Schalter WIRKEN auch — die Datei antwortet vor dem Alt-Wert. Ein
            // Schalter, der nur auf der Karte steht, waere eine Behauptung.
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
                    "ST-29: steht packsEnabled/reportEnabled in der Datei auf false, meldet die Quelle die "
                    + "Faehigkeit nicht mehr — der Slot des Laufs (true) verliert gegen die Datei",
                    "packs=" + subdlLeser.Capabilities.CanSeasonPacks + " report=" + subdlLeser.Capabilities.CanReport);
                Check(!tvstLeser.PreferSeasonZip,
                    "ST-29: der Staffel-ZIP-Schalter kommt aus der Datei der Quelle an",
                    "preferSeasonZip=" + tvstLeser.PreferSeasonZip);
                Check(subdlLeser.Capabilities.CanUpload && tvstLeser.Capabilities.CanSeasonPacks,
                    "ST-29: was die Datei NICHT sagt, bleibt beim Alt-Wert",
                    "subdl upload=" + subdlLeser.Capabilities.CanUpload
                    + " tvst packs=" + tvstLeser.Capabilities.CanSeasonPacks);
            }
            finally
            {
                SourceSwitches.DataFolder = vorherOrdner;
                try { Directory.Delete(badgesDir, true); } catch (IOException) { }
            }

            Check(registry.Engines.All(e => e.Fields.All(f => f.Kind != SourceFieldKind.Url)),
                "ST-30: damit steht in keiner Karte ein Adressfeld",
                string.Join(", ", registry.Engines.SelectMany(e => e.Fields)
                    .Where(f => f.Kind == SourceFieldKind.Url).Select(f => f.Key)));

            // ST-29: die vier Moeglichkeiten stehen als Badges oben auf der Karte — und was kein Badge
            // ist, ist eine gewoehnliche Zeile. Die Reihe ist die Reihenfolge der Erklaerung, es gibt keine
            // zweite Sortierung.
            var badges = SubdlEngine.Declared.Where(f => f.IsBadge).Select(f => f.Key).ToList();
            var tvstBadges = TvstEngine.Declared.Where(f => f.IsBadge).Select(f => f.Key).ToList();
            var msubBadges = MsubEngine.Declared.Where(f => f.IsBadge).Select(f => f.Key).ToList();
            // SR-29 (Betreiberansage 30.11.2026): subsource.net steht auf dem dritten Sitz, und der
            // Hilfetext seines Schluesselfelds ist der Satz der SubDL-Karte mit der Adresse dieser Seite.
            var sitzReihe = SourceRegistry.Seats.Select(x => x.Key).ToList();
            Check(sitzReihe.SequenceEqual(new[] { "subsource", "subf2m", "addic7ed", "tvsubtitles", "yts", "moviesubtitles", "subdl", "os", "wyzie" }),
                "SR-30: die Standardreihenfolge ist subsource, subf2m, addic7ed, tvst, yts, mst, subdl, os, wyzie (Bedieneranweisung 20.12.2026) — Karten, Register und der Rueckfall der Abfrage lesen sie",
                "Reihe: " + string.Join(",", sitzReihe));
            // SR-29: die Karten und die Abfrage lesen die GEBAUTE Registry, nicht die Sitzliste — beide
            // müssen dieselbe Folge tragen. Am 30.11.2026 stand hier nur die Sitzliste auf Platz 3, die
            // Engine-Liste nicht: die Karten zeigten subsource weiter auf Platz 5.
            var gebauteReihe = registry.Engines.Select(x => x.Capabilities.Key).ToList();
            Check(gebauteReihe.SequenceEqual(sitzReihe),
                "SR-29: die gebaute Registry traegt dieselbe Folge wie die Sitzreihe — Karten und Abfrage sehen subsource auf Platz 3",
                "Registry: " + string.Join(",", gebauteReihe));
            // SR-29 (Betreiberansage 30.11.2026): „Subsource bitte als subsource.net durchgängig in der
            // GUI" und „Os im reiter bitte zu opensubtitles ausschreiben", danach „im reiter das .net
            // weglassen". Der Reiter trägt die kurze Beschriftung, die Karte den vollen Namen.
            Check(OsEngine.Seat.Tab == "opensubtitles",
                "SR-29: der Reiter der vierten Quelle ist ausgeschrieben — opensubtitles statt os",
                OsEngine.Seat.Tab);
            Check(SubsourceEngine.Seat.Tab == "subsource",
                "SR-29: der Reiter der fuenften Quelle bleibt kurz — subsource, ohne .net",
                SubsourceEngine.Seat.Tab);
            Check(SubsourceEngine.Seat.DisplayName == "subsource.net",
                "SR-29: die Karte der fuenften Quelle traegt den vollen Namen subsource.net",
                SubsourceEngine.Seat.DisplayName);
            var subsourceKey = SubsourceEngine.Declared.First(f => f.Key == SubsourceEngine.FieldApiKey);
            Check(subsourceKey.Help == "Free API key after registration at subsource.net."
                  && subsourceKey.HelpUrl == "https://subsource.net"
                  && subsourceKey.HelpLink == "subsource.net",
                "SR-29: der Hilfetext des Schluesselfelds ist der Satz der SubDL-Karte mit der Adresse dieser Seite, und der Link fuehrt auf die Seite selbst",
                $"Help=\"{subsourceKey.Help}\" Url={subsourceKey.HelpUrl} Link={subsourceKey.HelpLink}");
            var subsourceBadges = SubsourceEngine.Declared.Where(f => f.IsBadge).Select(f => f.Key).ToList();
            Check(badges.SequenceEqual(new[] { "uploadEnabled", "downloadEnabled", "packsEnabled", "reportEnabled" })
                  && tvstBadges.SequenceEqual(badges)
                  && msubBadges.SequenceEqual(new[] { "uploadEnabled", "downloadEnabled", "reportEnabled" })
                  && subsourceBadges.SequenceEqual(new[] { "downloadEnabled", "packsEnabled" })
                  && SubdlEngine.Declared.Where(f => f.Key is "apiKey" or "account" or "preferSeasonZip").All(f => !f.IsBadge),
                "ST-29: die Badges sind upload/download/packs/report — SubDL und tvsubtitles alle vier, "
                + "moviesubtitles Abgabe, Download und seit SR-32 den Report (TM-14), subsource Download und Packs (SR-32), und kein Zugangsfeld steht in der Reihe",
                "subdl=" + string.Join(",", badges) + " tvst=" + string.Join(",", tvstBadges)
                + " msub=" + string.Join(",", msubBadges) + " subsource=" + string.Join(",", subsourceBadges));

            Check(feldStand.SequenceEqual(erwarteteFelder),
                "ST-27 (A)/ST-28: die Felder der drei Quellen sind die vereinbarten — Richtungen zuerst, "
                + "dann Zugänge, und ihre Vorgaben sind die Adressen, die die Clients WIRKLICH benutzen",
                string.Join(", ", feldStand));

            // ---- C: ein Geheimnis steht nie in der Antwort ----
            string antwort = System.Text.Json.JsonSerializer.Serialize(sicht);
            var subdlEintrag = sicht.Single(e => e.Key == SubdlEngine.SourceKey);
            var keyFeld = subdlEintrag.Fields.Single(f => f.Key == SubdlEngine.FieldApiKey);
            Check(!antwort.Contains(PruefSchluessel, StringComparison.Ordinal)
                  && keyFeld.Gesetzt && keyFeld.Value is null && keyFeld.Default is null,
                "ST-27 (C): ein Geheimwert steht NIE in der Antwort — nur gesetzt=true (Wert und Vorgabe sind null)",
                "Antwort " + antwort.Length + " Zeichen, Wert nicht enthalten: "
                + !antwort.Contains(PruefSchluessel, StringComparison.Ordinal));

            // ---- C: Schreiben trifft genau eine Datei ----
            string msubDatei = SourceSettingsFile.PathIn(tmp, MsubEngine.SourceKey);
            byte[] tvstVorher = File.ReadAllBytes(tvstDatei);
            byte[] msubVorher = File.ReadAllBytes(msubDatei);
            var schreiben = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?> { ["account"] = "konto-neu", ["preferSeasonZip"] = "false" });
            Check(schreiben.Ok
                  && File.ReadAllBytes(tvstDatei).SequenceEqual(tvstVorher)
                  && File.ReadAllBytes(msubDatei).SequenceEqual(msubVorher),
                "ST-27 (C): ein Schreibvorgang lässt die Dateien der anderen Quellen byte-gleich",
                "geschrieben: " + string.Join(", ", schreiben.Written));

            var rechte = File.GetUnixFileMode(subdlDatei);
            Check(OperatingSystem.IsWindows()
                  || rechte == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
                "ST-27 (B): die Datei einer Quelle hat die Rechte 0600",
                OperatingSystem.IsWindows() ? "Windows: nicht prüfbar" : rechte.ToString());

            var leerGeheim = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?> { [SubdlEngine.FieldApiKey] = string.Empty });
            var nachLeerem = SourceSettingsFile.Load(tmp, SubdlEngine.SourceKey, SubdlEngine.Declared);
            // SR-20 (Betreiber-Anweisung 29.11.2026: „Geheimfelder bitte fixen"): die Regel von ST-27
            // gilt jetzt nur noch fuer `null` („ich sage nichts dazu"). Der ausdruecklich leere Text
            // loescht — vorher blieb er stillschweigend folgenlos, und ein Geheimnis war nicht zu entfernen.
            Check(leerGeheim.Ok && !nachLeerem.Has(SubdlEngine.FieldApiKey),
                "SR-20: ein ausdruecklich leeres Geheimfeld loescht den abgelegten Wert",
                "gesetzt=" + nachLeerem.Has(SubdlEngine.FieldApiKey));

            // Erst wieder einen Wert ablegen — sonst prueft der null-Fall an einem bereits geloeschten Feld.
            _ = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?> { [SubdlEngine.FieldApiKey] = PruefSchluessel });
            var stillGeheim = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?> { [SubdlEngine.FieldApiKey] = null });
            var nachNull = SourceSettingsFile.Load(tmp, SubdlEngine.SourceKey, SubdlEngine.Declared);
            Check(stillGeheim.Ok && nachNull.Has(SubdlEngine.FieldApiKey),
                "SR-20: null heisst 'ich sage nichts dazu' — der abgelegte Wert bleibt stehen");

            // ---- CF-11: derselbe Schalter, derselbe Name, dieselbe Zeile Hilfe --------------------
            // Betreiberanweisung 25.11.2026: "Die gui Beschreibung zu prefer season zips bitte auch zum
            // tvst fenster. Und wording in beiden zu prefer season pack aendern".
            var subdlPack = SubdlEngine.Declared.First(f => f.Key == SubdlEngine.FieldPreferSeasonZip);
            var tvstPack = TvstEngine.Declared.First(f => f.Key == TvstEngine.FieldPreferSeasonZip);
            Check(string.Equals(subdlPack.Label, "Prefer season pack", StringComparison.Ordinal)
                  && string.Equals(tvstPack.Label, "Prefer season pack", StringComparison.Ordinal)
                  && string.Equals(subdlPack.Help, tvstPack.Help, StringComparison.Ordinal)
                  && !string.IsNullOrWhiteSpace(tvstPack.Help)
                  && tvstPack.Help!.Length <= 80,
                "CF-11: der Staffelpack-Schalter heisst auf beiden Karten \"Prefer season pack\" und traegt dieselbe Zeile Hilfe",
                "subdl=\"" + subdlPack.Label + "\" tvst=\"" + tvstPack.Label + "\" help=" + (tvstPack.Help?.Length.ToString() ?? "0") + " Zeichen");
            Check(string.Equals(subdlPack.Key, "preferSeasonZip", StringComparison.Ordinal)
                  && string.Equals(tvstPack.Key, "preferSeasonZip", StringComparison.Ordinal),
                "CF-11: der Schluessel in der Datei bleibt preferSeasonZip — nur das Etikett aendert sich",
                subdlPack.Key + " / " + tvstPack.Key);

            // ---- CF-15: jede geschriebene Einstellung nennt sich selbst ----------------------------
            // Betreiberwunsch 25.11.2026: „Evtl sollte das ins debug. Welche konfi wann geändert wird".
            var schreibLog = new Rec();
            var mitProtokoll = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?>
                {
                    ["account"] = "konto-noch-neuer",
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
                "CF-15 (A): eine Schreibung protokolliert genau die geänderten Felder, auf Debug, mit alt -> neu — "
                + "der Wert eines Textfelds steht NICHT in der Zeile",
                zeilen.Count + " Zeile(n): " + string.Join(" | ", zeilen));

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
                "CF-15/CF-15 (B): eine geschriebene Plugin-Einstellung nennt jede geänderte Eigenschaft mit alt -> neu — "
                + "Zeichenketten nur als gesetzt/leer, ohne Wert und ohne Länge",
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
                "CF-15 (D): ein ausgetauschter Schlüssel liest sich als \"gesetzt -> gesetzt (neu)\" — "
                + "der neue Wert steht nicht in der Zeile",
                austauschZeilen.Count + " Zeile(n): " + string.Join(" | ", austauschZeilen));

            string pluginQuelle = File.ReadAllText(Path.Combine(plugin, "Plugin.cs"));
            Check(pluginQuelle.Contains("public override void UpdateConfiguration(BasePluginConfiguration configuration)", StringComparison.Ordinal)
                  && pluginQuelle.Contains("SettingsChangeLog.PluginSettings(", StringComparison.Ordinal)
                  && pluginQuelle.Contains("base.UpdateConfiguration(configuration);", StringComparison.Ordinal),
                "CF-15 (C): der Weg, den die Seite beim Speichern wirklich nimmt, hängt am Haken — "
                + "UpdateConfiguration vergleicht vorher/nachher",
                pluginQuelle.Contains("UpdateConfiguration") ? "Haken vorhanden" : "Haken fehlt");

            // Der Prüfstand dieser Datei erwartet weiter das Konto aus Abschnitt C — zurückstellen.
            Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?> { ["account"] = "konto-neu" });

            var unbekannt = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Save(
                registry, tmp, SubdlEngine.SourceKey,
                new Dictionary<string, string?> { ["erfunden"] = "x" });
            Check(!unbekannt.Ok && unbekannt.UnknownFields.Contains("erfunden"),
                "ST-27 (C): ein unbekanntes Feld wird abgewiesen statt gespeichert",
                unbekannt.Error ?? "kein Grund");

            // ---- D: danach liest die Engine aus ihrer Datei, nicht aus der Konfiguration ----
            var nachSchreiben = SourceRegistry.Build(kontext, uebernahmeConfig);
            var subdlNachher = nachSchreiben.Engine<SubdlEngine>()!; // ST-34: hinter der Hülle
            Check(string.Equals(subdlNachher.Account, "konto-neu", StringComparison.Ordinal)
                  && !subdlNachher.PreferSeasonZip,
                "ST-27 (D): die Engine liest Konto und Schalter aus ihrer Datei — der neue Wert gilt ohne Neustart der Konfiguration",
                "Konto aus der Datei=" + subdlNachher.Account + ", Schalter=" + subdlNachher.PreferSeasonZip);

            // ---- B: eine kaputte Datei trifft nur ihre eine Quelle ----
            File.WriteAllText(tvstDatei, "{ das ist kein JSON");
            var mitKaputter = SourceRegistry.Build(kontext, uebernahmeConfig);
            var sichtKaputt = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(mitKaputter, tmp);
            var tvstEintrag = sichtKaputt.Single(e => e.Key == TvstEngine.SourceKey);
            var subdlEintrag2 = sichtKaputt.Single(e => e.Key == SubdlEngine.SourceKey);
            var msubEintrag = sichtKaputt.Single(e => e.Key == MsubEngine.SourceKey);
            Check(!tvstEintrag.Configured && !string.IsNullOrEmpty(tvstEintrag.Hint),
                "ST-27 (B): die kaputte Datei macht GENAU DIESE Quelle nicht eingerichtet — mit Klartext-Hinweis",
                tvstEintrag.Hint ?? "kein Hinweis");

            Check(subdlEintrag2.Configured && msubEintrag.Configured,
                "ST-27 (B): die anderen Quellen laufen weiter — sie lesen ihre eigenen Dateien",
                "subdl=" + subdlEintrag2.Configured + ", moviesubtitles=" + msubEintrag.Configured);

            var tvstSuche = mitKaputter.ByKey(TvstEngine.SourceKey)!
                .SearchAsync(
                    new SourceSearchRequest { Name = "Pruefung", IsSeries = true, Season = 1, Episode = 1 },
                    CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            Check(tvstSuche.Fault?.Kind == SourceFault.NoSearchBase && tvstSuche.Candidates.Count == 0,
                "ST-27 (B): die nicht eingerichtete Quelle verweigert die Suche mit einem Grund — statt zu raten und ins Netz zu gehen",
                tvstSuche.Fault?.Kind.ToString() ?? "kein Fehler");

            // ---- A: ein Geheimnis trägt nie eine Vorgabe ----
            var geheimMitVorgabe = registry.Engines
                .SelectMany(e => e.Fields)
                .Where(f => f.IsSecret && f.Default.Length > 0)
                .Select(f => f.Key)
                .ToList();
            Check(geheimMitVorgabe.Count == 0,
                "ST-27 (A): kein Geheimfeld trägt eine Vorgabe — ein Geheimnis, das niemand eingetragen hat, ist leer",
                geheimMitVorgabe.Count == 0 ? "0 Geheimnisse mit Vorgabe" : string.Join(", ", geheimMitVorgabe));

            // ---- C: die Routen und der Zugang ----
            // SR-17: der Zugang ist die ROLLE, nicht die Adresse. Die frühere Regel
            // LocalAccessOrRequiresElevation fragt die Verbindungs-IP — hinter einem Reverse-Proxy
            // ist jede Anfrage lokal, damit war die Route von außen ohne Anmeldung erreichbar.
            string controller = File.ReadAllText(Path.Combine(plugin, "Api", "SourceSettingsController.cs"));
            Check(controller.Contains("[HttpGet(\"Sources\")]", StringComparison.Ordinal)
                  && controller.Contains("[HttpPost(\"Sources/{key}\")]", StringComparison.Ordinal)
                  && controller.Contains("[Authorize(Policy = \"RequiresElevation\")]", StringComparison.Ordinal)
                  && !controller.Contains("AllowAnonymous", StringComparison.Ordinal),
                "ST-27 (C): die Routen stehen als GET Sources und POST Sources/{key}, und der Zugang ist der eines Administrators — nicht anonym");
        }
        finally
        {
            try
            {
                Directory.Delete(tmp, recursive: true);
            }
            catch (IOException)
            {
                // Ein liegengebliebenes Temp-Verzeichnis ist kein Prüfergebnis.
            }
        }

        // -----------------------------------------------------------------------------------------
        // (g) ST-34: Diagnose — ehrlicher Pegel, Bündelung, vier beredte Aufträge, Zähler je Quelle.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(g) ST-34: Pegel, Bündelung, vier Aufträge, Zähler je Quelle");

        // (a) Der Quelltext: die lauten Zeilen stehen auf ECHTEM Debug-Pegel (LogDebug), nicht auf
        // Information mit einem Textmarker. Geprüft wird die Stelle, nicht die Behauptung.
        string dbDatei = File.ReadAllText(Path.Combine(plugin, "Data", "ScribeDbContext.cs"));
        Check(dbDatei.Contains("LogUtil.Debug(_logger, \"[Sub Scribe-DB] file upsert", StringComparison.Ordinal),
            "ST-34 (a): die Zeile je Datensatz im Store („file upsert\", im Prod-Log „media upsert\") steht auf LogDebug");

        string trackerDatei = File.ReadAllText(Path.Combine(plugin, "Registry", "DownloadSearchTracker.cs"));
        Check(trackerDatei.Contains("LogUtil.Debug(_logger, \"[Sub Scribe-DB] search stamp", StringComparison.Ordinal)
              && !trackerDatei.Contains("LogUtil.Detail(", StringComparison.Ordinal),
            "ST-34 (a): jede Suchstempel-Zeile steht auf LogDebug — im Tracker gibt es keine Detail-Zeile mehr",
            trackerDatei.Split("LogUtil.Debug(").Length - 1 + " Debug-Aufrufe, 0 Detail");

        string markenDatei = File.ReadAllText(Path.Combine(plugin, "Registry", "ContentHashRegistry.cs"));
        Check(markenDatei.Contains("LogUtil.Debug(_logger, \"[Sub Scribe-DB] embed", StringComparison.Ordinal)
              && markenDatei.Contains("LogUtil.Debug(_logger, \"[Sub Scribe-DB] sidecar", StringComparison.Ordinal)
              && markenDatei.Contains("LogUtil.Debug(_logger, \"[Sub Scribe-DB] subtitles uploaded-complete", StringComparison.Ordinal),
            "ST-34 (a): die Markenzeilen (embed, sidecar, uploaded-complete) stehen auf LogDebug");

        string dlQuelle = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        Check(dlQuelle.Contains("LogUtil.Debug(_config.LogMode, _logger, \"[Sub Scribe-D] {Msg}\", msg)", StringComparison.Ordinal),
            "ST-34 (a): die API-Aufruf/Antwort-Paare des Downloads stehen auf LogDebug");

        string ulQuelle2 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        Check(ulQuelle2.Contains("LogUtil.Debug(_config.LogMode, _logger, \"[Sub Scribe] {Msg}\", msg)", StringComparison.Ordinal),
            "ST-34 (a): dasselbe im Upload — beide Richtungen zählen und schweigen gleich");

        string logDatei = File.ReadAllText(Path.Combine(plugin, "Pipeline", "LogUtil.cs"));
        Check(logDatei.Contains("logger?.LogDebug(DebugTag + message, args)", StringComparison.Ordinal)
              && logDatei.Contains("if (mode >= LogLevelMode.Debug)", StringComparison.Ordinal),
            "ST-34 (a): LogUtil.Debug schreibt mit LogDebug und hält den LogMode-Schalter — der TEXT bleibt gleich");

        // (b) Die vier Aufträge sprechen: je Auftrag eine Zeile, mit einem sammelnden Logger gemessen.
        var ruf = new Rec();
        string tmpQ = Path.Combine(Path.GetTempPath(), "sources-fm684-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpQ);
        try
        {
            var qKontext = new SourceEngineContext(
                new HttpClient(), ruf, TimeProvider.System, DataFolder: tmpQ);

            // Ein Schlüssel steht in der Datei (damit „kein Geheimwert in einer Zeile" messbar ist), aber
            // KEIN Auftrag geht ins Netz: jede Anfrage unten endet vor dem ersten Aufruf an der Grenze.
            // LogMode DEBUG: die Auftragszeilen sind Massenzeilen und erscheinen nur dann — bei Normal
            // bleibt es bei den sichtbaren Fehlerzeilen, genau wie der Schalter es verspricht.
            var qConfig = new PluginConfiguration
            {
                ApiKey = PruefSchluessel,
                LogMode = Jellyfin.Plugin.SubScribe.Configuration.LogLevelMode.Debug,
            };
            var qRegistry = SourceRegistry.Build(qKontext, qConfig);
            var quelle = qRegistry.ByKey(SubdlEngine.SourceKey)!;

            SourceTraffic.BeginRun(SourceTraffic.KnownKeys);

            // Zwei Suchen ohne Kennung: die Quelle sucht über Ids, also endet jede als „keine Suchgrundlage"
            // — ohne einen einzigen Netzzugriff.
            var sucheA = quelle.SearchAsync(
                new SourceSearchRequest { Name = "Pruefung", IsSeries = true, Season = 1, Episode = 1 },
                CancellationToken.None).GetAwaiter().GetResult();
            var sucheB = quelle.SearchAsync(
                new SourceSearchRequest { Name = "Pruefung", IsSeries = true, Season = 1, Episode = 1 },
                CancellationToken.None).GetAwaiter().GetResult();

            // (d) Die Zähler zählen hoch: zwei Suchen → zwei Abrufe, zwei Aufträge, zwei Fehlschläge.
            var nachZwei = SourceTraffic.For(SubdlEngine.SourceKey).Snapshot();
            Check(nachZwei.Requests == 2 && nachZwei.Tasks == 2 && nachZwei.NoSearchBase == 2,
                "ST-34 (d): Suche 2× zählt zwei Abrufe, zwei Aufträge und zwei Fehlschläge (keine Suchgrundlage)",
                "Abrufe=" + nachZwei.Requests + ", Aufträge=" + nachZwei.Tasks
                + ", keine Suchgrundlage=" + nachZwei.NoSearchBase + ", Fehler=" + nachZwei.Errors);

            var hole = quelle.FetchAsync(new SourceFetchRequest(string.Empty), CancellationToken.None)
                .GetAwaiter().GetResult();
            var sende = quelle.SendAsync(
                new SourceSendRequest { FileName = "x.srt", Language = "DEU" }, CancellationToken.None)
                .GetAwaiter().GetResult();
            var melde = quelle.ReportAsync(
                new SourceReportRequest(string.Empty, SourceReportKind.Missing, "Pruefung"),
                CancellationToken.None).GetAwaiter().GetResult();

            bool Zeile(string auftrag) => ruf.Lines.Any(l => l.Text.Contains("[Sub Scribe-Q]", StringComparison.Ordinal)
                && l.Text.Contains(" " + auftrag + " —", StringComparison.Ordinal));
            Check(Zeile("Suche") && sucheA.Fault?.Kind == SourceFault.NoSearchBase
                  && sucheB.Fault?.Kind == SourceFault.NoSearchBase,
                "ST-34 (b): der Auftrag Suche erzeugt eine Zeile mit Quelle, Kennungen, Sprachen, HI und Ergebnis",
                ruf.Lines.FirstOrDefault(l => l.Text.Contains(" Suche —", StringComparison.Ordinal)).Text);
            Check(Zeile("Hole") && hole.Fault?.Kind == SourceFault.NotFound,
                "ST-34 (b): der Auftrag Hole erzeugt eine Zeile mit Griff, Folge, Mitglied, Größe und Dauer",
                ruf.Lines.FirstOrDefault(l => l.Text.Contains(" Hole —", StringComparison.Ordinal)).Text);
            Check(Zeile("Sende") && sende.Outcome == SourceOutcome.Rejected,
                "ST-34 (b): der Auftrag Sende erzeugt eine Zeile mit Umfang, Sprache, HI, Ziel und Ausgang",
                ruf.Lines.FirstOrDefault(l => l.Text.Contains(" Sende —", StringComparison.Ordinal)).Text);
            Check(Zeile("Melde") && melde.Outcome == SourceOutcome.Failed,
                "ST-34 (b): der Auftrag Melde erzeugt eine Zeile mit Eintrag, Art und Ausgang",
                ruf.Lines.FirstOrDefault(l => l.Text.Contains(" Melde —", StringComparison.Ordinal)).Text);

            Check(ruf.Lines.Any(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Debug
                      && l.Text.StartsWith("[D] ", StringComparison.Ordinal)),
                "ST-34 (b): die Auftragszeile ist eine ECHTE Debug-Zeile (LogDebug) und trägt weiter den [D]-Marker",
                ruf.Lines.Count(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Debug) + " Debug-Zeile(n) gesammelt");

            Check(ruf.Lines.Any(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                      && l.Text.Contains("keine Suchgrundlage", StringComparison.Ordinal))
                  && ruf.Lines.Any(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                      && l.Text.Contains("Feld abgewiesen", StringComparison.Ordinal)),
                "ST-34 (b): „keine Suchgrundlage\" und „Feld abgewiesen\" stehen sichtbar auf WRN — nicht nur als Zähler");

            // (4) Der Endpunkt liefert die Zähler, und sie leben im Speicher (kein Store, keine Ableitung).
            var eintrag = Jellyfin.Plugin.SubScribe.Api.SourceSettingsView.Build(qRegistry, tmpQ)
                .Single(e => e.Key == SubdlEngine.SourceKey);
            Check(eintrag.Counters.Requests == 5 && eintrag.Counters.Tasks == 5
                  && eintrag.Counters.Errors >= 3 && eintrag.Counters.LastFailureUtc is not null,
                "ST-34 (4): der Endpunkt Plugins/SubdlSync/Sources nennt je Quelle Abrufe, Aufträge, Fehlschläge und den letzten Fehler",
                "Abrufe=" + eintrag.Counters.Requests + ", Aufträge=" + eintrag.Counters.Tasks
                + ", Fehler=" + eintrag.Counters.Errors
                + ", Grund=" + (eintrag.Counters.LastFailureReason ?? "-"));

            // (2) Die Summenzeile: eine Zeile je Quelle, auf Normal, mit Aufrufen, Seiten, Fehlern, Dauer.
            SourceTraffic.WriteSummary(ruf, new[] { SubdlEngine.SourceKey });
            string summe = ruf.Lines.Last(l => l.Text.Contains("Aufrufe", StringComparison.Ordinal)).Text;
            Check(summe.StartsWith("[N] SubDL.com: 5 Aufrufe, 0 Seiten, 4 Fehler, ", StringComparison.Ordinal)
                  && summe.Contains(" s", StringComparison.Ordinal)
                  && summe.Contains("(5 Aufträge)", StringComparison.Ordinal),
                "ST-34 (2): die Summenzeile nennt je Quelle Abrufe, Seiten, Fehler und Dauer — in EINER Zeile",
                summe);

            // (3) Ein unlesbares Einstellungsfile ist nicht mehr still: eine Zeile und ein Zähler.
            File.WriteAllText(SourceSettingsFile.PathIn(tmpQ, SubdlEngine.SourceKey), "{ das ist kein JSON");
            var nachKaputt = SourceRegistry.Build(qKontext, qConfig);
            var kaputt = SourceTraffic.For(SubdlEngine.SourceKey).Snapshot();
            Check(ruf.Lines.Any(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                      && l.Text.Contains("sources/subdl", StringComparison.Ordinal)
                      && l.Text.Contains("nicht eingerichtet", StringComparison.Ordinal))
                  && kaputt.ConfigFailed == 1,
                "ST-34 (3): ein unlesbares Einstellungsfile erzeugt eine Logzeile UND einen Zähler",
                "ConfigFailed=" + kaputt.ConfigFailed);
            Check(SourceTraffic.For(TvstEngine.SourceKey).Snapshot().ConfigFailed == 0
                  && SourceTraffic.For(MsubEngine.SourceKey).Snapshot().ConfigFailed == 0,
                "ST-34 (3): die kaputte Datei trifft nur ihre eine Quelle — die anderen zählen nichts",
                "tvst=" + SourceTraffic.For(TvstEngine.SourceKey).Snapshot().ConfigFailed
                + ", msub=" + SourceTraffic.For(MsubEngine.SourceKey).Snapshot().ConfigFailed);
            GC.KeepAlive(nachKaputt);

            // (5) Kein Geheimwert in irgendeiner Zeile — Schlüssel steht in der Datei, keine Zeile trägt ihn.
            var lecks = ruf.Lines
                .Where(l => l.Text.Contains(PruefSchluessel, StringComparison.Ordinal))
                .Select(l => l.Text)
                .ToList();
            Check(lecks.Count == 0,
                "ST-34 (5): keine der gesammelten Zeilen enthält den Prüfschlüssel — weder im Klartext noch in einer Ableitung",
                ruf.Lines.Count + " Zeile(n) geprüft, 0 mit Schlüssel");
        }
        finally
        {
            try
            {
                Directory.Delete(tmpQ, recursive: true);
            }
            catch (IOException)
            {
                // Ein liegengebliebenes Temp-Verzeichnis ist kein Prüfergebnis.
            }
        }

        // (2)/(4) Die Netzarbeit selbst: der Live-Kanal der Clients zählt Abruf und Antwort je Quelle —
        // inklusive der Bremse, die sonst nur als Textzeile im Log stünde.
        SourceTraffic.BeginRun(new[] { SubdlEngine.SourceKey });
        SourceTraffic.NoteTrace("API call GET https://api.subdl.com/subtitles");
        SourceTraffic.NoteTrace("API response GET https://api.subdl.com/subtitles → 200");
        var nachAntwort = SourceTraffic.For(SubdlEngine.SourceKey).Snapshot();
        Check(nachAntwort.Requests == 1 && nachAntwort.Pages == 1 && nachAntwort.LastSuccessUtc is not null,
            "ST-34 (2): der Live-Kanal zählt je Anfrage einen Abruf und je 2xx-Antwort eine Seite mit Zeitpunkt",
            "Abrufe=" + nachAntwort.Requests + ", Seiten=" + nachAntwort.Pages);

        SourceTraffic.NoteTrace("API response GET https://api.subdl.com/subtitles → 429");
        var nachBremse = SourceTraffic.For(SubdlEngine.SourceKey).Snapshot();
        Check(nachBremse.RateLimited == 1 && nachBremse.Errors == 1
              && (nachBremse.LastFailureReason ?? string.Empty).Contains("429", StringComparison.Ordinal),
            "ST-34 (4): eine Bremse (429) zählt als eigener Fehlschlag mit Zeitpunkt und Grund",
            "RateLimited=" + nachBremse.RateLimited + ", Grund=" + (nachBremse.LastFailureReason ?? "-"));

        // -----------------------------------------------------------------------------------------
        // (h) ST-35: EIN Ausgang für Senden und Melden — vier Werte, keine zwei Aussagen.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(h) ST-35: ein Ausgang für Senden und Melden");

        // (a) Vier Werte, in dieser Reihenfolge — gezählt, nicht behauptet.
        var ausgaenge = Enum.GetNames<SourceOutcome>();
        Check(ausgaenge.SequenceEqual(new[] { "Accepted", "Rejected", "Busy", "Failed" }),
            "ST-35 (a): SourceOutcome hat genau vier Werte — Accepted, Rejected, Busy, Failed, in dieser Reihenfolge",
            ausgaenge.Length + ": " + string.Join(", ", ausgaenge));

        // (b) Die alten Bezeichner sind fort: die zwei Typen aus dem Kontrakt und die zwei Urteilsnamen
        // im Quelltext von Sources/.
        // Nachschlag per Namen statt Assembly.GetTypes(): die Suite laedt die MVC-Assemblies nicht, und
        // ein Rundgang ueber ALLE Typen wuerde daran scheitern (ReflectionTypeLoadException).
        var alteTypen = new[] { "SourceSendStatus", "SourceReportStatus" }
            .Where(n => typeof(ISourceEngine).Assembly
                .GetType("Jellyfin.Plugin.SubScribe.Sources." + n, throwOnError: false) is not null)
            .ToList();
        Check(alteTypen.Count == 0,
            "ST-35 (b): SourceSendStatus und SourceReportStatus existieren nicht mehr (in der Assembly gesucht, nicht im Kommentar)",
            alteTypen.Count == 0 ? "0 von 2 Typen gefunden" : "noch da: " + string.Join(", ", alteTypen));

        // „Failed“ ist seit ST-35 ein Wert des NEUEN Ausgangs und darf deshalb stehen; die zwei
        // abgeschafften Urteilsnamen dürfen es nicht.
        var alteNamen = new[] { "NoVerdict", "Deferred" };
        var alteTreffer = Directory.GetFiles(sourcesDir, "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => alteNamen.SelectMany(n => TrefferZeilen(f, n)))
            .ToList();
        Check(alteTreffer.Count == 0,
            "ST-35 (b): NoVerdict und Deferred kommen im Quelltext von Sources/ nicht mehr vor",
            alteTreffer.Count == 0
                ? "0 Treffer in " + Directory.GetFiles(sourcesDir, "*.cs", SearchOption.AllDirectories).Length + " Datei(en)"
                : string.Join(" | ", alteTreffer.Take(4)));

        // Die Fixtures sind die ANTWORTEN der Clients, nicht das Netz: jeder Fall unten ist eine
        // Antwort, wie sie die Quelle heute gibt — 429, Anmeldung, „schon da“, „thank“, „nicht hochladbar“.
        TimeProvider uhr = TimeProvider.System;
        DateTime jetzt = uhr.GetUtcNow().UtcDateTime;

        // (c) Eine Bremse ist „beschäftigt“ — mit Wartezeit, und ausdrücklich NICHT „fehlgeschlagen“.
        var bremse = SubdlEngine.Translate(
            UploadResult.NoVerdict("rate-limited", busy: true), jetzt.AddSeconds(90), uhr);
        Check(bremse.Outcome == SourceOutcome.Busy && bremse.RetryAfterSeconds > 0,
            "ST-35 (c): eine 429-Antwort ergibt Busy mit RetryAfterSeconds > 0 — kein Failed",
            "Ausgang=" + bremse.Outcome + ", Wartezeit=" + (bremse.RetryAfterSeconds?.ToString() ?? "null"));
        Check(bremse.Outcome != SourceOutcome.Failed,
            "ST-35 (c): derselbe 429 ist ausdrücklich nicht als Fehlschlag gebucht",
            bremse.Outcome.ToString());

        // Die zweite Quelle nennt bei 429 keine Wartezeit — dann steht am Ausgang keine.
        var bremseOhneZeit = TvstEngine.Translate(
            new TvSubtitlesUploadResult(true, 429, "Too many requests", 120, "pruefung"));
        Check(bremseOhneZeit.Outcome == SourceOutcome.Busy && bremseOhneZeit.RetryAfterSeconds is null,
            "ST-35 (c): ein 429 ohne genannte Wartezeit ist Busy mit RetryAfterSeconds = null (nichts wird geraten)",
            bremseOhneZeit.Outcome + "/" + (bremseOhneZeit.RetryAfterSeconds?.ToString() ?? "null"));

        // (d) Anmeldung ist ein Fehlschlag — bei beiden Seiten-Adaptern.
        var anmeldungTvst = TvstEngine.Translate(
            new TvSubtitlesUploadResult(true, 401, "Login required", 120, "pruefung"));
        var anmeldungMsub = MsubEngine.Translate(
            new MovieSubtitlesUploadResult(true, 403, "Forbidden", 120, "pruefung"));
        Check(anmeldungTvst.Outcome == SourceOutcome.Failed && anmeldungMsub.Outcome == SourceOutcome.Failed,
            "ST-35 (d): eine Anmelde-Antwort (401/403) ergibt Failed — bei beiden Adaptern",
            "tvst=" + anmeldungTvst.Outcome + ", msub=" + anmeldungMsub.Outcome);

        // (e) Eine Absage trägt den Quelltext als Grund — im Wortlaut, nicht in unserer Übersetzung.
        var dublette = SubdlEngine.Translate(
            UploadResult.Skipped("duplicate-content", "Duplicate upload: identical file already published"),
            jetzt.AddSeconds(90), uhr);
        Check(dublette.Outcome == SourceOutcome.Rejected
              && string.Equals(dublette.Reason, "Duplicate upload: identical file already published", StringComparison.Ordinal),
            "ST-35 (e): „duplicate … already published“ ergibt Rejected mit dem Quelltext als Grund",
            dublette.Outcome + ": " + (dublette.Reason ?? "-"));

        var schonDa = SubdlEngine.Translate(UploadResult.Skipped("already-uploaded"), jetzt.AddSeconds(90), uhr);
        Check(schonDa.Outcome == SourceOutcome.Rejected
              && string.Equals(schonDa.Reason, "already-uploaded", StringComparison.Ordinal),
            "ST-35 (e): „already-uploaded“ ergibt Rejected mit dem Quelltext als Grund",
            schonDa.Outcome + ": " + (schonDa.Reason ?? "-"));

        var staffelGrenze = TvstEngine.Translate(
            new TvSubtitlesUploadResult(true, 200, "season must be 1..22", 120, "pruefung"));
        Check(staffelGrenze.Outcome == SourceOutcome.Rejected
              && string.Equals(staffelGrenze.Reason, "season must be 1..22", StringComparison.Ordinal),
            "ST-35 (e): „season must be 1..22“ ergibt Rejected mit dem Quelltext als Grund",
            staffelGrenze.Outcome + ": " + (staffelGrenze.Reason ?? "-"));

        var filmAbsage = MsubEngine.Translate(
            new MovieSubtitlesUploadResult(true, 200, "Film nicht hochladbar", 120, "pruefung"));
        Check(filmAbsage.Outcome == SourceOutcome.Rejected
              && string.Equals(filmAbsage.Reason, "Film nicht hochladbar", StringComparison.Ordinal),
            "ST-35 (e): „Film nicht hochladbar“ ergibt Rejected mit dem Quelltext als Grund",
            filmAbsage.Outcome + ": " + (filmAbsage.Reason ?? "-"));

        var keineCookies = TvstEngine.Translate(
            new TvSubtitlesUploadResult(true, 200, "Your request could not be served (cookies disabled)", 171, "pruefung"));
        Check(keineCookies.Outcome == SourceOutcome.Rejected
              && (keineCookies.Reason ?? string.Empty).Contains("could not be served", StringComparison.Ordinal),
            "ST-35 (e): „could not be served … cookies disabled“ ergibt Rejected mit dem Quelltext als Grund",
            keineCookies.Outcome + ": " + (keineCookies.Reason ?? "-"));

        // (f) Eine Annahme ist „angenommen“ — die Client-Antwort auf „success/status: true“, die Seite
        // mit „thank“, die Filmseite mit „Thank you“.
        var angenommenSubdl = SubdlEngine.Translate(UploadResult.Success("4711"), jetzt.AddSeconds(90), uhr);
        var angenommenTvst = TvstEngine.Translate(
            new TvSubtitlesUploadResult(true, 200, "Thank you for your upload", 120, "pruefung"));
        var angenommenMsub = MsubEngine.Translate(
            new MovieSubtitlesUploadResult(true, 200, "Thank you", 120, "pruefung"));
        Check(angenommenSubdl.Outcome == SourceOutcome.Accepted
              && string.Equals(angenommenSubdl.SubmissionId, "4711", StringComparison.Ordinal),
            "ST-35 (f): die Annahme des SubDL-Clients („success/status: true“) ergibt Accepted samt Einsendungs-Kennung",
            angenommenSubdl.Outcome + "/" + (angenommenSubdl.SubmissionId ?? "-"));
        Check(angenommenTvst.Outcome == SourceOutcome.Accepted && angenommenMsub.Outcome == SourceOutcome.Accepted,
            "ST-35 (f): „thank“ auf der Seite ergibt Accepted — bei tvsubtitles und bei moviesubtitles",
            "tvst=" + angenommenTvst.Outcome + ", msub=" + angenommenMsub.Outcome);

        // (g) Senden und Melden tragen denselben Ausgangstyp — gezählt, nicht behauptet.
        Type? sendeTyp = typeof(SourceSendAnswer).GetProperty("Outcome")?.PropertyType;
        Type? meldeTyp = typeof(SourceReportAnswer).GetProperty("Outcome")?.PropertyType;
        var ausgangstypen = new[] { sendeTyp, meldeTyp }.Where(t => t is not null).Distinct().ToList();
        Check(sendeTyp is not null && sendeTyp == meldeTyp && ausgangstypen.Count == 1,
            "ST-35 (g): Sende und Melden tragen denselben Ausgangstyp — EIN Typ für beide Richtungen",
            "Senden=" + (sendeTyp?.Name ?? "?") + ", Melden=" + (meldeTyp?.Name ?? "?")
            + ", verschiedene Typen=" + ausgangstypen.Count);

        // (h) Die Wartezeit steht am AUSGANG — und an Senden/Melden hängt kein Fehlerfeld mehr.
        var warteSende = typeof(SourceSendAnswer).GetProperty("RetryAfterSeconds");
        var warteMelde = typeof(SourceReportAnswer).GetProperty("RetryAfterSeconds");
        bool keinFehlerfeld = typeof(SourceSendAnswer).GetProperties().All(p => p.PropertyType != typeof(SourceFaultInfo))
            && typeof(SourceReportAnswer).GetProperties().All(p => p.PropertyType != typeof(SourceFaultInfo));
        Check(warteSende?.PropertyType == typeof(int?) && warteMelde?.PropertyType == typeof(int?) && keinFehlerfeld,
            "ST-35 (h): RetryAfterSeconds steht am Ausgang (int?) — und keine der beiden Antworten trägt noch ein Fehlerfeld",
            "Senden=" + (warteSende?.PropertyType.Name ?? "fehlt") + ", Melden=" + (warteMelde?.PropertyType.Name ?? "fehlt")
            + ", Fehlerfeld=" + !keinFehlerfeld);

        Check(typeof(SourceSearchAnswer).GetProperty("Fault") is not null
              && typeof(SourceFetchAnswer).GetProperty("Fault") is not null,
            "ST-35 (h): Suche und Hole behalten ihren Fehlerweg — der Ausgang ersetzt ihn nicht");

        // Eine Bremse zählt als EIGENER Zähler, getrennt von den Fehlern, und die Zeilen nennen sie.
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
            "ST-35 (4): „beschäftigt“ zählt als eigener Zähler — Senden und Melden in denselben Topf, KEIN Fehlschlag",
            "Busy=" + nachBremsen.Busy + ", Fehler=" + nachBremsen.Errors + ", letzte Wartezeit="
            + (nachBremsen.LastBusySeconds?.ToString() ?? "null"));

        Check(bremsen.Lines.Any(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                  && l.Text.Contains("beschäftigt", StringComparison.Ordinal)
                  && l.Text.Contains("30 s", StringComparison.Ordinal))
              && bremsen.Lines.Any(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Debug
                  && l.Text.Contains("→ beschäftigt (30 s)", StringComparison.Ordinal)),
            "ST-35 (4): die WRN-Zeile und die Auftragszeile nennen den neuen Ausgang MIT Wartezeit",
            bremsen.Lines.FirstOrDefault(l => l.Text.Contains("beschäftigt", StringComparison.Ordinal)).Text);

        SourceTraffic.WriteSummary(bremsen, new[] { StarreQuelle.Key });
        string bremsZeile = bremsen.Lines.Last(l => l.Text.Contains("Aufrufe", StringComparison.Ordinal)).Text;
        Check(bremsZeile.Contains("2 beschäftigt", StringComparison.Ordinal)
              && bremsZeile.Contains("45 s zuletzt", StringComparison.Ordinal),
            "ST-35 (4): die Summenzeile nennt „beschäftigt“ als eigenen Posten mit der genannten Wartezeit",
            bremsZeile);

        Check(meldung.Outcome == SourceOutcome.Busy,
            "ST-35 (g): Melden liefert denselben Ausgang wie Senden — Busy heißt hier wie dort „später nochmal“",
            meldung.Outcome.ToString());


        // -----------------------------------------------------------------------------------------
        // (f) ST-26: Suche und Holen — alter Weg gegen neuen Weg (eigene Methode, sie braucht await).
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(f) ST-26: der alte Weg (direkter Client) gegen den neuen (über den Auftrag)");
        VergleichAsync(root).GetAwaiter().GetResult();

        // -----------------------------------------------------------------------------------------
        // (h) ST-28: die Richtungsschalter liegen in der Datei der Quelle.
        //
        //     Betreiberansage 22.11.2026: "Enable upload/download pro source dann bitte auch ins source
        //     feld". Gemessen wird hier der ganze Weg: die Engine ERKLAERT die beiden Schalter, die Datei
        //     TRÄGT sie, der Leser der Konfiguration FRAGT sie zuerst, und der Nachtrag holt den Alt-Wert
        //     genau einmal ab.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(h) ST-28: uploadEnabled / downloadEnabled in der Datei der Quelle");
        Richtungen(root);

        // -----------------------------------------------------------------------------------------
        // (i) SR-12: der ZWEITE, schmale Vertrag — die Konto-Pflege der Quelle.
        //
        //     Betreiber-Entscheidung 24.11.2026: "Zweiter schmaler Vertrag als maintenance engine. Mit
        //     Zugangsdaten aus dem source konfi file". Gemessen wird: der Vertrag steht NEBEN den vier
        //     Auftraegen (ISourceEngine bleibt bei vier Methoden), nur SubDL bietet ihn an, der Zugang
        //     kommt aus der Datei der Quelle, und der Nachlauf spricht nicht mehr selbst mit der Quelle.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(i) SR-12: Konto-Pflege als zweiter, schmaler Vertrag");
        Pflege(root, plugin);

        Console.WriteLine();
        Console.WriteLine("(j) SR-13: Selbstauskunft als dritter, schmaler Vertrag");
        Selbstauskunft(root, plugin);

        Console.WriteLine();
        Console.WriteLine("(k) SR-01/SR-12/SR-13: der Koordinator nennt keine Quelle mehr");
        Koordinator(root, plugin);

        Console.WriteLine();
        Console.WriteLine("(l) SR-14: die Titel-Anlage steht im Sende-Auftrag");
        TitelAnlage(root, plugin);

        // -----------------------------------------------------------------------------------------
        // (n) CF-15: das Auge am Geheimfeld.
        //
        //     Betreiberwunsch 25.11.2026: „Können wir noch so ein auge machen das das passwort den api
        //     key statt ... einblendet für die Dauer die man draufdrückt?" Der Wert eines Geheimfelds
        //     verlaesst das Plugin nur noch auf ausdrueckliches Verlangen — ueber einen eigenen Weg, nur
        //     fuer ein echtes Geheimfeld. Gemessen wird genau das: der Wert kommt, ein unbekanntes Feld
        //     und ein gewoehnliches Feld werden abgewiesen, und die Liste traegt weiter nichts.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(n) CF-15: das Auge am Geheimfeld");
        Auge(plugin);

        // -----------------------------------------------------------------------------------------
        // (m) SR-15: die Sprachauskunft der Quelle.
        //
        //     Die Tafeln lagen als statische Daten in den HTTP-Clients — dort, wo sich nichts aendert,
        //     wenn die SEITE sich aendert. Jetzt gibt jede Quelle ihre Auskunft selbst her: wie ein
        //     ISO-Kennzeichen auf ihrer Seite heisst, was ein Kuerzel ihrer Seite im Bestand bedeutet
        //     (UP-36), und ob sie ueberhaupt eine geschlossene Liste fuehrt.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(m) SR-15: die Sprachauskunft der Quelle");
        Sprachauskunft(root, plugin);

        // -----------------------------------------------------------------------------------------
        // (p) Die vierte Quelle im LAUF: Auftragsfelder, Bindung Provider -> Engine, Frage-Reihenfolge,
        //     verdrahteter Endpunkt — und die Anfrage, die sie wirklich stellt (gezählter Fake).
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(p) die vierte Quelle steht im Lauf, nicht nur im Build");
        VierteQuelleImLauf(root, plugin);

        // -----------------------------------------------------------------------------------------
        // (q) SR-18: geholt wird mit dem GRIFF der Suche, nie mit der Adresse des Kandidaten.
        //     Anlass: OpenSubtitles fuehrte die Satz-Kennung im Adressfeld, der Lauf gab sie als
        //     Datei-Kennung aus und bekam einen fremden Film (8077308 -> 647 Cues, kroatisch,
        //     statt der angefragten 1861 Cues deutsch).
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(q) Griff statt Adresse beim Abruf (SR-18)");

        string kandidatDatei = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeApiClient.cs"));
        Check(kandidatDatei.Contains("public string Handle { get; set; }", StringComparison.Ordinal),
            "SR-18: der Kandidat traegt seinen Griff getrennt von der Adresse");
        Check(kandidatDatei.Contains("public int Season { get; set; }", StringComparison.Ordinal)
              && kandidatDatei.Contains("public int Episode { get; set; }", StringComparison.Ordinal),
            "SR-18: Staffel und Folge sind beim Einbau des Griffs nicht verloren gegangen");

        string laufDatei = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        Check(laufDatei.Contains("Handle = c.Handle ?? string.Empty,", StringComparison.Ordinal),
            "SR-18: der Kandidat der Hauptsuche bekommt den Griff der Quelle");
        // SR-29: es gibt EINE Abrufstelle; sie nimmt den Griff des Kandidaten und faellt nur
        // dann auf die Eintrags-Kennung zurueck, wenn keiner da ist.
        Check(laufDatei.Contains("string? griff = cand.Handle;", StringComparison.Ordinal)
              && laufDatei.Contains("griff = \"n:\" + cand.NId;", StringComparison.Ordinal),
            "SR-18: der Abruf nimmt den Griff, die Kennung nur als Rueckfall");
        Check(laufDatei.Contains("string.IsNullOrEmpty(hit.Handle) ? hit.Url : hit.Handle", StringComparison.Ordinal),
            "SR-18: der Zusatzquellen-Abruf nimmt den Griff, die Adresse nur als Rueckfall");
        Check(laufDatei.Contains("string.IsNullOrEmpty(cand.Handle) ? \"u:\" + cand.Url : cand.Handle", StringComparison.Ordinal),
            "SR-18: das Behaelter-Mitglied wird ueber den Griff geholt");
        Check(!laufDatei.Contains("handle ?? \"n:\" + nId", StringComparison.Ordinal),
            "SR-18: die Altform n: entsteht nur als Rueckfall, nie als Vorrang vor dem Griff");
        Check(!laufDatei.Contains("new Sources.SourceFetchRequest(cand.Url)", StringComparison.Ordinal)
              && !laufDatei.Contains("new Sources.SourceFetchRequest(hit.Url)", StringComparison.Ordinal),
            "SR-18: keine Abrufstelle gibt die Adresse ungeprueft als Griff aus");

        string osDatei = File.ReadAllText(Path.Combine(sourcesDir, "Os", "OsEngine.cs"));
        Check(!osDatei.Contains("Address = t.SrtId,", StringComparison.Ordinal),
            "SR-18: OpenSubtitles legt die Satz-Kennung nicht mehr ins Adressfeld");
        Check(osDatei.Contains("opensubtitles.com/en/subtitles/", StringComparison.Ordinal),
            "SR-18: die Adresse ist die Seite des Eintrags");

        // -----------------------------------------------------------------------------------------
        // (r) SR-19: die Bildraten-Umrechnung ist eine FAEHIGKEIT der Quelle, kein Sonderweg im Lauf.
        //     Gemessen an OpenSubtitles.com: ein Untertitel mit 25 fps, mit in_fps=25/out_fps=23.976
        //     geholt, wird um 25/23.976 gestreckt (letzte Zeitmarke 01:21:05,869 -> 01:24:33,687 bei
        //     gleicher Cue-Zahl 1103).
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(r) Bildraten-Umrechnung als Faehigkeit (SR-19)");

        string vertrag = File.ReadAllText(Path.Combine(sourcesDir, "SourceContract.cs"));
        Check(vertrag.Contains("public bool CanConvertFramerate { get; init; }", StringComparison.Ordinal),
            "SR-19: die Umrechnung ist eine Faehigkeit der Quelle");
        Check(vertrag.Contains("public double InFps { get; init; }", StringComparison.Ordinal)
              && vertrag.Contains("public double OutFps { get; init; }", StringComparison.Ordinal),
            "SR-19: der Abrufauftrag traegt beide Bildraten");
        Check(osDatei.Contains("CanConvertFramerate = true,", StringComparison.Ordinal),
            "SR-19: OpenSubtitles.deklariert die Faehigkeit");

        string client = File.ReadAllText(Path.Combine(plugin, "Api", "OpenSubtitlesClient.cs"));

        // UP-41: die Kennung nennt Produkt UND laufende Version — der feste Text "SubScribe v0.1"
        // meldete jede Release als 0.1 und trug die alte Schreibweise.
        Check(client.Contains("public static string DefaultUserAgent { get; } =", StringComparison.Ordinal)
              && client.Contains("\"Sub Scribe v\" + (typeof(OpenSubtitlesClient).Assembly.GetName().Version?.ToString()", StringComparison.Ordinal),
            "UP-30: der OpenSubtitles-Agent wird aus dem Assembly gebaut");
        // UP-30: the negative check anchors on CODE, not on the prose — the doc comment above the
        // property MAY name the old value (it explains the change), the code may not.
        string clientCode = string.Join(
            "\n",
            client.Split('\n').Where(z => !z.TrimStart().StartsWith("//", StringComparison.Ordinal)
                                          && !z.TrimStart().StartsWith('*')));
        Check(!clientCode.Contains("public const string DefaultUserAgent", StringComparison.Ordinal)
              && !clientCode.Contains("\"SubScribe v0.1\"", StringComparison.Ordinal),
            "UP-30: der feste alte Wert steht nicht mehr im Baum");
        Check(client.Contains("felder[\"in_fps\"] = inFps;", StringComparison.Ordinal)
              && client.Contains("felder[\"out_fps\"] = outFps;", StringComparison.Ordinal),
            "SR-19: der Client schickt in_fps und out_fps");

        Check(laufDatei.Contains("candCaps?.CanConvertFramerate == true", StringComparison.Ordinal),
            "SR-19: die Vorpruefung entscheidet ueber die Faehigkeit, nicht ueber den Quellennamen");
        Check(laufDatei.Contains("— FPS convert {Release}", StringComparison.Ordinal),
            "SR-19: die Umrechnung steht im Protokoll");
        int ratenStellen = 0;
        for (int i = laufDatei.IndexOf("InFps = cand.ConvertFromFps,", StringComparison.Ordinal);
             i >= 0;
             i = laufDatei.IndexOf("InFps = cand.ConvertFromFps,", i + 1, StringComparison.Ordinal))
        {
            ratenStellen++;
        }

        // SR-29: eine Abrufstelle statt zwei — sie muss die Raten tragen.
        Check(ratenStellen >= 1,
            "SR-19: der Kandidaten-Abruf gibt die Raten mit");
        Check(osDatei.Contains("DownloadAsync(dateiId, request.InFps, request.OutFps, ct)", StringComparison.Ordinal),
            "SR-19: die Engine reicht die Raten an den Client durch");

        // -----------------------------------------------------------------------------------------
        // (s) SR-22: die Balken JE QUELLE tragen den Tarif, den die Quelle SELBST nennt.
        //     Betreiber-Auftrag 29.11.2026: „muss jetzt SubDL plan: free, Opensubtitles plan: XXX".
        //     Geprueft wird der Weg, nicht ein Name: der Tarif steht am schmalen Kontingent-Vertrag,
        //     beide Quellen fuellen ihn aus ihrer eigenen Auskunft, und die Zeilen im Endpunkt sowie
        //     die Zeichnung in der Oberflaeche verzweigen ueber keine Quelle.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        // -----------------------------------------------------------------------------------------
        // SR-40 (Betreiberbefund 30.11.2026: „Subsource balken konnen so nicht stimmen os balken sind
        // weg"): der Balken rechnet used = Grenze - Rest. Rest und Grenze muessen aus DEMSELBEN Topf
        // kommen, und eine Quelle, die ein Kontingent fuehrt, behaelt ihre Zeile auch dann, wenn sie
        // es gerade nicht lesen kann (gescheiterte Anmeldung, HTTP 503).
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        // -----------------------------------------------------------------------------------------
        // SR-30 (Betreiberbefund 30.11.2026: "The order of sources seems to be rearranged after plugin
        // update"): Karten, gespeicherte Liste und Lauf fuehren die fuenfte Quelle auf Platz 1, der
        // Ampel-Block der Seite stand aber noch in der alten Folge und fuehrte sie zuletzt.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        // -----------------------------------------------------------------------------------------
        // SR-41 (Betreiberauftrag 30.11.2026: "Und bitte einmal pruefen ob die api rate limits und
        // download/upload rate limits auch auf subsource und os wirken"): beide Drosseln sitzen in
        // gemeinsamem Code, nicht je Quelle — die API-Pause in der einen Client-Fabrik, der
        // Uebertragungs-Takt im gemeinsamen Abruf- und Abgabeweg. Gemessen am 30.11.2026.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        // -----------------------------------------------------------------------------------------
        // SR-41 (Betreiberansage 30.11.2026: "Abrufkontingent erschöpft ist kein reject sondern ein
        // pass." / "Kein pass sondern ein skip") und SR-34 ("Und auch subsource hat packs die
        // gechacht werden sollten").
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(w) Erschoepftes Kontingent ist ein Skip, subsource-Packs liegen in der Ablage");

        string abruf844 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        Check(!abruf844.Contains("SkippedByQuota", StringComparison.Ordinal)
              && abruf844.Contains("summary.SkippedItems++;", StringComparison.Ordinal),
            "SR-41: der Skip zaehlt in den vorhandenen Skip-Topf, ohne eigenen Zaehler");
        Check(abruf844.Contains("download skip {Release}", StringComparison.Ordinal),
            "SR-41: die Zeile heisst \"download skip\", nicht \"download reject\"");
        Check(abruf844.Contains("if (dl.Skipped || dl.NoRequest)", StringComparison.Ordinal),
            "SR-41: jeder Weg OHNE Abruf ist ein Skip, nicht nur die Kontingent-Sperre");
        int skipBlock = abruf844.IndexOf("if (dl.Skipped || dl.NoRequest)", StringComparison.Ordinal);
        int skipEnde = skipBlock < 0 ? -1 : abruf844.IndexOf("continue;", skipBlock, StringComparison.Ordinal);
        Check(skipBlock > 0 && skipEnde > skipBlock
              && !abruf844[skipBlock..skipEnde].Contains("RememberAndReportAsync", StringComparison.Ordinal)
              && !abruf844[skipBlock..skipEnde].Contains("RejectedCandidates", StringComparison.Ordinal),
            "SR-41: ein Skip schreibt kein Urteil und erhoeht keinen Reject-Zaehler");

        string vertrag844 = File.ReadAllText(Path.Combine(sourcesDir, "SourceContract.cs"));
        Check(vertrag844.Contains("QuotaSpent", StringComparison.Ordinal)
              && File.ReadAllText(Path.Combine(plugin, "Api", "DownloadOutcome.cs")).Contains("public bool Skipped", StringComparison.Ordinal),
            "SR-41: Vertrag und Ergebnis kennen den Grund \"Kontingent erschoepft\" und das Skip-Kennzeichen");

        Console.WriteLine("(z) Keine Systemmeldung steht in voller Laenge in der Ampel (SR-43)");
        string statusQuelle = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeStatusController.cs"));
        Check(statusQuelle.Contains("Message = Kurz(licht.Message)", StringComparison.Ordinal),
            "SR-43: die Meldung der Engine geht durch die Kurzform");
        Check(statusQuelle.Contains("Message = Kurz(ex.Message)", StringComparison.Ordinal),
            "SR-43: die Meldung einer Ausnahme geht durch die Kurzform");
        Check(statusQuelle.Contains("return \"TLS error\";", StringComparison.Ordinal)
              && statusQuelle.Contains("return \"timeout\";", StringComparison.Ordinal),
            "SR-43: TLS- und Zeitfehler haben je ein Wort");
        Check(!statusQuelle.Contains("Message = ex.Message", StringComparison.Ordinal)
              && !statusQuelle.Contains("Message = licht.Message", StringComparison.Ordinal),
            "SR-43: kein Weg schreibt die volle Systemmeldung in die Ampel");

        // SR-47 (Betreiberentscheidung 15.12.2026: „Ok" auf den Befund, dass ein lahmes tvst sieben
        // Lichter rot faerbt): die Quellen werden parallel gefragt, jede mit eigenem Zeitlimit, und
        // eine Zeitueberschreitung trifft nur ihre eigene Ampeln.
        Console.WriteLine("(z2) Ein lahmes Quellenlicht faerbt nicht die ganze Ampel rot (SR-47)");
        // LG-20: der Strom startet je Quelle eine eigene Aufgabe; die Sammelantwort sammelt sie mit
        // Task.WhenAll. Beide Wege fragen parallel — keiner wartet die Quellen nacheinander ab.
        Check(statusQuelle.Contains("Task.WhenAll(abfragen)", StringComparison.Ordinal)
              && statusQuelle.Contains("laeufe.Add(Task.Run(async () =>", StringComparison.Ordinal),
            "SR-47: die Quellen werden parallel gefragt, nicht nacheinander");
        Check(statusQuelle.Contains("eigenes.CancelAfter(quelle.StatusTimeout)", StringComparison.Ordinal)
              && statusQuelle.Contains("catch (OperationCanceledException) when (ct.IsCancellationRequested)", StringComparison.Ordinal),
            "SR-47: jede Quelle hat ihr eigenes Zeitlimit, nur ein echter Abbruch des Aufrufers fliegt weiter");

        // SR-44 (Betreiberbefund 01.12.2026: "Das du den fehler findest wieso nach update des plugins die
        // Reihenfolge ändert"): eine geaenderte Reihenfolge muss im Protokoll nachweisbar sein — der Wert
        // steht dort, statt hinter "gesetzt" zu verschwinden.
        Console.WriteLine("(w2) Eine geaenderte Reihenfolge steht mit ihrem Wert im Protokoll (SR-44)");
        {
            string protokoll = File.ReadAllText(Path.Combine(plugin, "Configuration", "SettingsChangeLog.cs"));
            Check(protokoll.Contains("WertSichtbar", StringComparison.Ordinal),
                "SR-44: die wertsichtbaren Einstellungen stehen in einer Liste");
            Check(protokoll.Contains("\"SourceOrderList\"", StringComparison.Ordinal)
                  && protokoll.Contains("Anzeige(string name, object? wert)", StringComparison.Ordinal),
                "SR-44: die Reihenfolge steht mit ihrem Wert im Protokoll");
            Check(protokoll.Contains("Anzeige(eigenschaft.Name, alt)", StringComparison.Ordinal),
                "SR-44: die Anzeige kennt den Namen der Eigenschaft");
        }

        Console.WriteLine("(y) Jede pack-faehige Quelle legt ihre Behaelter in die Ablage (SR-34)");

        // SR-34 (Betreiberansage 01.12.2026: „Evtl eine generelle Regel einführen dass wenn capability pack
        // für die source da ist, diese auch gecacht werden"): die Regel haengt an der FAEHIGKEIT, nicht am
        // Namen. Jede Engine, die Behaelter anbietet, muss die gemeinsame Ablage benutzen — die Hauptsuche
        // ueber `OwnsArchiveFetch` (der Weg liegt in der Pipeline), jede andere in ihrer eigenen Engine.
        var packQuellen = new List<string>();
        foreach (var datei in Directory.GetFiles(sourcesDir, "*Engine.cs", SearchOption.AllDirectories))
        {
            string quelle = File.ReadAllText(datei);
            if (!quelle.Contains("CanOfferSeasonPacks = true", StringComparison.Ordinal)) continue;
            string name = Path.GetFileNameWithoutExtension(datei);
            // SR-29: einen zweiten Weg ("Hauptweg" ueber eine Faehigkeit) gibt es nicht mehr —
            // JEDE pack-faehige Quelle nennt den Archiv-Cache selbst.
            bool eigeneAblage = quelle.Contains("ArchiveCache", StringComparison.Ordinal);
            packQuellen.Add(eigeneAblage ? name : name + " (OHNE)");
            Check(eigeneAblage,
                "SR-34/SR-29: " + name + " bietet Behaelter an und benutzt die gemeinsame Ablage",
                "keine Ablage im Quelltext");
        }
        Check(packQuellen.Count >= 3, "SR-34: die pack-faehigen Quellen sind gezaehlt (" + packQuellen.Count + ")");
        Check(!packQuellen.Any(x => x.EndsWith("(OHNE)", StringComparison.Ordinal)),
            "SR-34: keine pack-faehige Quelle ohne Ablage — " + string.Join(", ", packQuellen));
        string ablageQuelle = File.ReadAllText(Path.Combine(plugin, "Api", "ArchiveDiskCache.cs"));
        // LG-09 (Betreiber-Anweisung 12.12.2026: „aber Level Debug nur"): Treffer und Ablage werden
        // gemeldet, aber auf `Detail` — an einem Tag mit 968 Treffern waere das Protokoll sonst unlesbar.
        Check(ablageQuelle.Contains("LogUtil.Detail(_mode, _logger, \"[Sub Scribe-Cache] read hit", StringComparison.Ordinal)
              && ablageQuelle.Contains("LogUtil.Detail(_mode, _logger, \"[Sub Scribe-Cache] write", StringComparison.Ordinal)
              && ablageQuelle.Contains("(LG-09)", StringComparison.Ordinal),
            "SR-34/LG-09: die Ablage meldet Treffer und Ablage — eine Zeile je Zugriff, auf Debug");

        Console.WriteLine("(x) Eine Quelle ohne Abruf-Kontingent wird gar nicht erst gesucht (SR-41)");

        int vorSuche = abruf844.IndexOf("SR-41", StringComparison.Ordinal);
        int ersteSuche = abruf844.IndexOf("ForeignCandidatesAsync(", StringComparison.Ordinal);
        Check(vorSuche > 0 && ersteSuche > vorSuche,
            "SR-41: die Kontingent-Frage steht VOR der Suche der Zusatzquelle");
        Check(abruf844.Contains("_sources.QuotaAsync(key, forDownload: true", StringComparison.Ordinal)
              && abruf844.Contains("_abrufKontingentGelesen.Add(key)", StringComparison.Ordinal),
            "SR-41: gefragt wird das ABRUF-Kontingent, einmal je Lauf");
        Check(abruf844.Contains("source not asked this run (SR-41)", StringComparison.Ordinal)
              && abruf844.Contains("MerkeQuelleTot(key);", StringComparison.Ordinal),
            "SR-41: eine erschoepfte Quelle faellt mit eigener Zeile aus der Kette");
        Check(!abruf844.Contains("Subsource", StringComparison.Ordinal) || !abruf844.Contains("abrufKontingent.State is Sources.SourceQuotaState.Spent or Sources.SourceQuotaState.Paused && quelle ==", StringComparison.Ordinal),
            "SR-41: keine quellenspezifische Ausnahme — die Sonderlocke liegt in der Auskunft der Quelle");

        string ss845 = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceEngine.cs"));
        Check(ss845.Contains("context.ArchiveCache", StringComparison.Ordinal)
              && ss845.Contains("_ablage.TryGetBody(ablageSchluessel", StringComparison.Ordinal)
              && ss845.Contains("_ablage?.PutBody(ablageSchluessel", StringComparison.Ordinal),
            "SR-34/SR-34: die fuenfte Quelle legt ALLES in die gemeinsame Ablage (auch eine einzelne SRT) und liest sie zuerst");
        Check(!ss845.Contains("IstBehaelter(zip))\n                {", StringComparison.Ordinal),
            "SR-34: die alte Grenze (nur ein Archiv wird abgelegt) ist gefallen — der Schluessel nennt den Eintrag, nicht die Seite");
        Check(vertrag844.Contains("public bool ServedFromCache", StringComparison.Ordinal),
            "SR-34: die Antwort sagt, ob die Bytes aus der Ablage kamen");

        // SR-34 (Betreiber-Anweisung 12.12.2026: „wir cachen alles. Zips, season packs, single subs,
        // was nicht gezippt ist wird gezippt. Alles was wir runterladen"): JEDE Quelle fragt die
        // gemeinsame Ablage VOR dem Abruf — ein Treffer kostet keinen Aufruf und keine Einheit.
        string os980 = File.ReadAllText(Path.Combine(sourcesDir, "Os", "OsEngine.cs"));
        Check(os980.Contains("ablage.TryGetBody(cacheKey", StringComparison.Ordinal)
              && os980.Contains("ArchiveCache?.PutBody(cacheKey", StringComparison.Ordinal),
            "SR-34: opensubtitles liest die Ablage und legt jeden Koerper ab");
        Check(os980.IndexOf("ablage.TryGetBody(cacheKey", StringComparison.Ordinal)
              < os980.IndexOf("DownloadAsync(dateiId", StringComparison.Ordinal),
            "SR-34: die Frage steht VOR dem Abruf — sonst waere der Treffer eine bezahlte Zeile");
        string msub980 = File.ReadAllText(Path.Combine(sourcesDir, "Msub", "MsubEngine.cs"));
        Check(msub980.Contains("ablage.TryGetBody(cacheKey", StringComparison.Ordinal)
              && msub980.Contains("ArchiveCache?.PutBody(cacheKey", StringComparison.Ordinal)
              && msub980.IndexOf("ablage.TryGetBody(cacheKey", StringComparison.Ordinal)
                 < msub980.IndexOf("_weg.FetchAsync(", StringComparison.Ordinal),
            "SR-34: moviesubtitles fragt die Ablage ebenfalls zuerst und legt danach ab");
        string sf980 = File.ReadAllText(Path.Combine(sourcesDir, "Subf2m", "Subf2mEngine.cs"));
        Check(sf980.Contains("PutBody(cacheSchluessel", StringComparison.Ordinal)
              && !sf980.Contains("imZip > 1 && _context.ArchiveCache", StringComparison.Ordinal),
            "SR-34: subf2m legt auch den Einzelabruf ab (die alte Grenze nur-mehr-als-eine-Datei ist gefallen)");

        // SR-32: wyzie.io traegt KEINE Behälter, aber jeder Treffer IST eine Datei — die Ablage
        // fragt vor dem Abruf, und der Schreibpfad steht wirklich im Code (ein Lese-Aufruf ohne
        // Put waere eine tote Ablage, die jede Vorhandenheitspruefung besteht).
        string wy1118 = File.ReadAllText(Path.Combine(sourcesDir, "Wyzie", "WyzieEngine.cs"));
        Check(WyzieEngine.Seat.SearchesByImdb
              && WyzieEngine.Seat.SearchesByTmdb
              && !WyzieEngine.Seat.SearchesByName
              && !WyzieEngine.Seat.SearchesByHash,
            "SR-32: wyzie.io wird nur ueber die IMDb- oder TMDb-Kennung gesucht, nie ueber den Namen "
            + "(Betreiberanweisung 20.12.2026: \"nur ueber imdb oder tmdb id\")");
        Check(wy1118.Contains("ablage.TryGetBody(cacheSchluessel", StringComparison.Ordinal)
              && wy1118.Contains("speicher.PutBody(cacheSchluessel", StringComparison.Ordinal),
            "SR-32: wyzie.io liest die gemeinsame Ablage UND legt den Koerper ab (SR-34 gilt je Faehigkeit)");
        Check(wy1118.IndexOf("ablage.TryGetBody(cacheSchluessel", StringComparison.Ordinal)
              < wy1118.IndexOf("_client.DownloadAsync(url", StringComparison.Ordinal),
            "SR-32: die Ablage-Frage steht VOR dem Abruf — sonst kostet jeder Treffer eine Anfrage");
        var paketAn1118 = new SourceSearchRequest
        {
            ImdbId = "tt0133093", Name = "The Matrix", Languages = new[] { "DEU" }, WantsPack = true,
        };
        var paketAus1118 = paketAn1118 with { WantsPack = false };
        Check(Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine.KeyOf(paketAn1118, packless: true)
              == Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine.KeyOf(paketAus1118, packless: true)
              && Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine.KeyOf(paketAn1118)
                 != Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine.KeyOf(paketAus1118),
            "SR-32: eine Quelle ohne Behälter fragt Pack und Einzeldatei unter EINEM Schluessel — "
            + "die Kandidatenliste wird damit breiter gecacht, ohne dass zwei gleiche Antworten entstehen");

        // SR-29: yts-subs.com — Filme, IMDb-Kennung, ein Abruf je Titel, kein Behaelter.
        Check(YtsEngine.Seat.SearchesByImdb
              && !YtsEngine.Seat.SearchesByTmdb
              && !YtsEngine.Seat.SearchesByName
              && !YtsEngine.Seat.SearchesByHash,
            "SR-29: yts-subs.com wird NUR ueber die IMDb-Kennung gesucht (Betreiberanweisung 20.12.2026: "
            + "\"suche nur ueber imdb und falls unterstuetzt tmdb id\" — die Seite kennt keine TMDb-Kennung, "
            + "die TMDb-Leiter des Laufs loest sie vorher auf)");
        Check(!YtsEngine.Seat.ServesSeries && YtsEngine.Seat.ServesMovies,
            "SR-29: yts-subs.com traegt Filme, keine Serien (gemessen: Serien-Kennung antwortet 404)");
        Check(!YtsEngine.Seat.CanOfferSeasonPacks
              && YtsEngine.Seat.UsesEngineEndpoint,
            "SR-29: keine Behaelter, kein eigener Endpunkt — trotzdem verdrahtet (ohne UsesEngineEndpoint "
            + "wuerde der Lauf die Quelle nie fragen, SR-29 k)");
        Check(!YtsEngine.Seat.CanUpload && !YtsEngine.Seat.CanReport && !YtsEngine.Seat.CanQuota
              && !YtsEngine.Seat.CanHearingImpaired,
            "SR-29: kein Upload, keine Meldung, kein Kontingent, keine HI-Marke — vier Aussagen statt vier leerer Erfolge");

        string yts1120 = File.ReadAllText(Path.Combine(sourcesDir, "Yts", "YtsEngine.cs"));
        Check(yts1120.Contains("ablage.TryGetBody(cacheSchluessel", StringComparison.Ordinal)
              && yts1120.Contains("speicher.PutBody(cacheSchluessel", StringComparison.Ordinal)
              && yts1120.IndexOf("ablage.TryGetBody(cacheSchluessel", StringComparison.Ordinal)
                 < yts1120.IndexOf("_client.DownloadAsync(slug", StringComparison.Ordinal),
            "SR-29: yts-subs.com liest die gemeinsame Ablage VOR dem Abruf und legt den Koerper danach ab (SR-34)");

        Check(YtsLanguages.FromSite("German") == "DEU"
              && YtsLanguages.FromSite("german") == "DEU"
              && YtsLanguages.FromSite("Chinese (Simplified)") == "ZHO"
              && YtsLanguages.FromSite("brazilian-portuguese") == "POR"
              && YtsLanguages.ToSite("deu") == "german"
              && YtsLanguages.FromSite("english-german") is null
              && YtsLanguages.FromSite("none") is null,
            "SR-29: die Sprachtafel liest beide Schreibweisen der Seite und laesst die Mehrsprachigen "
            + "bewusst aus (UP-37: ein absichtliches Auslassen, kein Versehen)");
        Check(YtsClient.Sprachteil("the-matrix-1999-chinese-simplified-yify-119081") == "chinese-simplified"
              && YtsClient.Sprachteil("the-matrix-1999-german-yify-119081") == "german",
            "SR-29: die laengste bekannte Schreibweise gewinnt — chinese-simplified wird nicht zu chinese");

        string ytsSeite = Path.Combine(root, "scripts/tests/sources/fixtures/yts_movie_tt0133093.html");
        var ytsZeilen = YtsClient.ParseFilmSeite(File.ReadAllText(ytsSeite));
        Check(ytsZeilen.Count > 100
              && ytsZeilen.Any(z => z.Language == "DEU")
              && ytsZeilen.Any(z => z.Language == "ARA")
              && ytsZeilen.Select(z => z.Slug).Distinct(StringComparer.Ordinal).Count() == ytsZeilen.Count,
            "SR-29: die echte Filmseite wird gelesen — " + ytsZeilen.Count + " Zeilen, Sprachen ueber die "
            + "Tafel, jede Zeile ein eigener Slug");

        string griff1120 = YtsEngine.HandlePrefix + "the-matrix-1999-german-yify-119081";
        Check(YtsEngine.TryParseGriff(griff1120, out string ytsSlug1120)
              && ytsSlug1120 == "the-matrix-1999-german-yify-119081"
              && !YtsEngine.TryParseGriff("wz:irgendwas", out _),
            "SR-29: der Griff traegt den Slug und nur der eigene Praefix wird gelesen");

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
                "SR-29: das ZIP wird entpackt und die Untertiteldatei gewaehlt (" + name1120 + ", "
                + gepackt1120.Length + " B)");
        }

        // SR-29 (live gefunden am 20.12.2026 auf jf-test): der Lauf nennt seine Zielsprachen als
        // "EN", die Zeile traegt "ENG" — ohne Bruecke fielen alle 402 Zeilen durch (0 Kandidaten).
        Check(YtsEngine.Zielsprachen(new[] { "EN" }).Contains("ENG")
              && YtsEngine.Zielsprachen(new[] { "ger" }).Contains("DEU")
              && YtsEngine.Zielsprachen(new[] { "ENG" }).Contains("ENG"),
            "SR-29: die Zielsprachen des Laufs werden auf die Hausform gebracht (EN/eng/ENG → ENG)");
        var ytsEnKandidaten = YtsEngine.Kandidaten(YtsClient.ParseFilmSeite(File.ReadAllText(ytsSeite)), new[] { "EN" });
        Check(ytsEnKandidaten.Count > 50
              && ytsEnKandidaten.All(k => k.Language == "ENG")
              && ytsEnKandidaten.All(k => !k.HearingImpaired)
              && ytsEnKandidaten.All(k => k.Handle.StartsWith(YtsEngine.HandlePrefix, StringComparison.Ordinal)),
            "SR-29: eine EN-Anfrage ergibt " + ytsEnKandidaten.Count + " Kandidaten — kein HI-Filter "
            + "(die Seite markiert keine Variante, ein Filter warf live alle 402 Zeilen weg)");

        (byte[] muelleimer1120, string nameMuell1120) = YtsClient.Entpacke(new byte[] { 0x00, 0x01, 0x02 });
        Check(muelleimer1120.Length == 0, "SR-29: ein Koerper ohne Untertitel wird nicht als Datei ausgegeben");

        // -----------------------------------------------------------------------------------------
        // SR-29 (Betreiberanweisung 20.12.2026: "addic7ed.com als NEUNTE Quelle einbauen, Sitzplatz
        // DIREKT VOR tvst"): Sitzplatz, Faehigkeiten und die Sprachpruefung JE ZEILE.
        // Die Belege sind die ECHTEN Koerper der Machbarkeitsstudie vom 20.12.2026 (36 Anfragen, alle
        // mit curl geholt); sie liegen als Fixture im Repo: eine Staffel in Deutsch (16 Zeilen) und eine
        // Filmseite (4 Bloecke). Kein Netz, keine erfundene Seite.
        // -----------------------------------------------------------------------------------------
        var a7edKeys = mitTvst.Keys.ToList();
        int a7edPlatz = a7edKeys.IndexOf(Addic7edEngine.SourceKey);
        Check(a7edKeys.Count == 9
              && a7edPlatz == 2
              && a7edKeys[a7edPlatz + 1] == TvstEngine.SourceKey,
            "SR-29/SR-30: addic7ed.com steht als dritte Quelle — DIREKT vor tvsubtitles.net",
            string.Join(",", a7edKeys));

        var a7edCap = SourceRegistry.Seat(Addic7edEngine.SourceKey)!;
        Check(a7edCap.ServesSeries && a7edCap.ServesMovies,
            "SR-29: addic7ed.com traegt Serien UND Filme (gemessen: /show/1245, /serie/... und /movie/105322 antworten)");
        Check(a7edCap.SearchesByName && !a7edCap.SearchesByImdb && !a7edCap.SearchesByTmdb && !a7edCap.SearchesByHash,
            "SR-29: gesucht wird NUR ueber den Namen — tt0944947 und 0944947 antworten '0 results found', "
            + "und die Serienseite traegt keine externe Kennung");
        Check(!a7edCap.CanUpload && !a7edCap.CanReport && !a7edCap.CanQuota
              && !a7edCap.CanOfferSeasonPacks && !a7edCap.CanSeasonPacks
              && a7edCap.UsesEngineEndpoint && a7edCap.CanHearingImpaired,
            "SR-29: kein Upload (/upload.php antwortet 404), keine Meldung, kein Kontingent und KEIN "
            + "Behaelter (kein ZIP, kein Torrent; /downloadmultiple.php verlangt Login) — aber die "
            + "HI-Marke der Zeile und der Abruf-Endpunkt");
        var a7edFelder = Addic7edEngine.Declared;
        Check(a7edFelder.Count == 1
              && a7edFelder[0].Key == Addic7edEngine.FieldDownloadEnabled
              && a7edFelder[0].IsBadge
              && a7edFelder[0].Default == "true",
            "SR-29: genau EIN Feld — der Download-Schalter, Vorgabe an; kein Schluessel, kein Konto, "
            + "keine Bibliothek zu waehlen");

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
            "SR-29: die Sprachtafel IST die Liste der Seite — 65 Eintraege, jeder Name und jede Nummer "
            + "ergibt denselben Hauscode, keiner fehlt und keiner ist erfunden");
        Check(Addic7edLanguages.ToSite("DEU") == "11"
              && Addic7edLanguages.ToSite("en") == "1"
              && Addic7edLanguages.ToSite("fra") == "8"
              && Addic7edLanguages.ToSite("FIJ") is null,
            "SR-29: die Haussprache wird zur NUMMER der Seite — DEU 11, ENG 1, FRA 8; Fidschi fuehrt sie nicht");
        Check(Addic7edLanguages.FromSite("German") == "DEU"
              && Addic7edLanguages.FromSite("11") == "DEU"
              && Addic7edLanguages.FromSite("Català") == "CAT"
              && Addic7edLanguages.FromSite("catala") == "CAT"
              && Addic7edLanguages.FromSite("All") is null
              && Addic7edLanguages.FromSite(string.Empty) is null,
            "SR-29: die Zeile wird in beiden Schreibweisen gelesen — Name und Nummer, mit und ohne "
            + "Akzent; 'All' ist keine Sprache");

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
            "SR-29: die echte Staffeltafel wird gelesen — 16 deutsche Zeilen, Folge aus der Zeile, "
            + "Abrufpfad /updated/11/42883/12 (die Sprache steckt im Pfad, die zweite Zahl ist ein "
            + "Dateiindex, keine Sprache)");

        var a7edDeu = Addic7edEngine.Kandidaten(a7edZeilen, "DEU", 1, 1, "/show/1245");
        var a7edFra = Addic7edEngine.Kandidaten(a7edZeilen, "FRA", 1, 1, "/show/1245");
        Check(a7edDeu.Count == 4
              && a7edDeu.All(k => k.Language == "DEU" && k.Season == 1 && k.Episode == 1)
              && a7edFra.Count == 0,
            "SR-29: die SPRACHE DER ZEILE entscheidet — vier deutsche Fassungen der Folge 1 und NULL "
            + "fuer Franzoesisch aus derselben Tafel (die Seite antwortet auf eine unbekannte Sprache mit "
            + "HTTP 200 und ALLEN Sprachen)");
        var a7edFolge2 = Addic7edEngine.Kandidaten(a7edZeilen, "DEU", 1, 2, "/show/1245");
        Check(a7edFolge2.Count == 3 && a7edFolge2.All(k => k.Episode == 2),
            "SR-29: aus derselben Staffeltafel wird die BESTELLTE Folge gesiebt — die Sonderfolge 0 "
            + "und die Nachbarn bleiben draussen");

        var a7edBloecke = Addic7edClient.ParseSeite(a7edFilm);
        var a7edEnglisch = Addic7edEngine.Kandidaten(a7edBloecke, "ENG", 0, 0, "/movie/105322");
        var a7edFilmFra = Addic7edEngine.Kandidaten(a7edBloecke, "FRA", 0, 0, "/movie/105322");
        Check(a7edBloecke.Count == 4
              && a7edBloecke.Any(z => z.HearingImpaired)
              && a7edEnglisch.Count == 3
              && a7edEnglisch.All(k => k.Language == "ENG")
              && a7edEnglisch.Any(k => k.HearingImpaired)
              && a7edEnglisch[0].EntryId == "105322"
              && a7edEnglisch[0].Downloads == 1270
              && a7edEnglisch[0].Author == "mintu95"
              && a7edFilmFra.Count == 1 && a7edFilmFra[0].Language == "FRA",
            "SR-29: die echte Filmseite wird gelesen — vier Bloecke, drei englische und einer "
            + "franzoesischer, je Block HI-Marke, Abrufe und Uploader");

        Check(Addic7edEngine.TryParseGriff(a7edEnglisch[0].Handle, out string a7edSeite, out string a7edDatei)
              && a7edSeite == "/movie/105322"
              && a7edDatei == "/original/105322/3"
              && !Addic7edEngine.TryParseGriff("2m:irgendwas", out _, out _)
              && !Addic7edEngine.TryParseGriff(Addic7edEngine.HandlePrefix + "ohne-trenner", out _, out _),
            "SR-29: der Griff traegt Seite UND Datei — die Seite ist der Referer, den der Abruf braucht");

        string a7edClientQuelle = File.ReadAllText(Path.Combine(sourcesDir, "Addic7ed", "Addic7edClient.cs"));
        string a7edEngineQuelle = File.ReadAllText(Path.Combine(sourcesDir, "Addic7ed", "Addic7edEngine.cs"));
        Check(a7edClientQuelle.Contains("TryAddWithoutValidation(\"Referer\"", StringComparison.Ordinal)
              && a7edClientQuelle.Contains("&langs=\" + Uri.EscapeDataString(langs)", StringComparison.Ordinal)
              && a7edClientQuelle.Contains("&hd=-1&hi=-1", StringComparison.Ordinal)
              && a7edEngineQuelle.Contains("Addic7edLanguages.FromSite(zeile.Printed)", StringComparison.Ordinal),
            "SR-29: der Abruf setzt den Referer (ohne ihn antwortet die Seite mit 302 auf die "
            + "Folgenseite), die Staffeltafel fragt pipe-getrennte NUMMERN, und die Sprachpruefung steht "
            + "an der ZEILE im Code");

        // Der ganze Weg ohne Netz: Name -> Seriennummer -> Staffeltafel -> Kandidaten. Der Doppelgaenger
        // beantwortet die Namenssuche so, wie die echte Kette sie hinterlaesst (die Umleitung ist
        // gefolgt, die Antwort steht auf /show/1245).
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
            "SR-29: der ganze Weg ohne Netz — Name, Seriennummer, Staffeltafel mit pipe-getrennten "
            + "NUMMERN, vier deutsche Fassungen der Folge 1 in zwei Anfragen",
            string.Join(" | ", a7edFaenger.Urls));

        // Und die zwei Faelle, in denen die Quelle NICHTS fragen darf: ohne Namen und mit einer Sprache,
        // die die Seite nicht fuehrt. Beide sind "keine Suchgrundlage" — kein Fehler, keine Anfrage.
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
            "SR-29: ohne Namen und mit einer Sprache, die die Seite nicht fuehrt, fragt die Quelle "
            + "NICHTS — beide Faelle sind 'keine Suchgrundlage', kein Fehler und keine Anfrage",
            a7edStille.Urls.Count + " Anfrage(n)");

        // SR-44 (Betreiberanweisung 20.12.2026: "free nebenander, darunter pro nebeneinander" und
        // "vielleicht auch nur mit einer ueberschrift: free libraries charlie, oscar ...."):
        // die vier freien Bibliotheken stehen in EINER Reihe, die neun Pro-Bibliotheken in der naechsten.
        var frei1121 = WyzieEngine.Declared.Where(f => f.Group == WyzieEngine.GroupFree).ToList();
        var pro1121 = WyzieEngine.Declared.Where(f => f.Group == WyzieEngine.GroupPro).ToList();
        Check(frei1121.Count == 4 && pro1121.Count == 9
              && frei1121.Select(f => f.Key).SequenceEqual(new[] { "charlie", "oscar", "quebec", "xray" })
              && pro1121.Select(f => f.Key).SequenceEqual(
                  new[] { "foxtrot", "india", "juliet", "mike", "papa", "romeo", "zulu", "tango", "delta" })
              && WyzieEngine.Declared.Where(f => f.Group is not null && f.Group.StartsWith("strip:", StringComparison.Ordinal))
                  .All(f => f.Help is null),
            "SR-44: vier freie Bibliotheken in einer Reihe, neun Pro in der naechsten — die Ueberschrift "
            + "traegt das Wort, der einzelne Schalter nur seinen Codenamen (frei=" + frei1121.Count
            + ", pro=" + pro1121.Count + ")");

        string seite1121 = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));
        Check(seite1121.Contains("subdlSourceStrips", StringComparison.Ordinal)
              && seite1121.Contains("data-source-strip", StringComparison.Ordinal)
              && seite1121.Contains("strip:", StringComparison.Ordinal),
            "SR-44: die Seite rendert eine 'strip:'-Gruppe als eigene Reihe mit Ueberschrift — dieselben "
            + "Schalter, nur eine andere Anordnung (die Deklaration der Quelle bleibt die Quelle der Wahrheit)");

        Console.WriteLine("(v) Drosseln wirken auch fuer subsource und os (SR-41)");

        string fabrik = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeApiClient.cs"));
        Check(fabrik.Contains("new HttpClient(new ApiSearchCacheHandler(new PacingHandler(new System.Net.Http.HttpClientHandler())))", StringComparison.Ordinal),
            "SR-41: die gemeinsame Client-Fabrik haengt die API-Pause an jede Kette");

        string ssEngine = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceEngine.cs"));
        string osEngineText = File.ReadAllText(Path.Combine(sourcesDir, "Os", "OsEngine.cs"));
        Check(ssEngine.Contains("new SubsourceClient(context.Http", StringComparison.Ordinal)
              && osEngineText.Contains("new OpenSubtitlesClient(context.Http", StringComparison.Ordinal),
            "SR-41: fuenfte Quelle und os rufen ueber den Client des Kontexts ab — also ueber die gedrosselte Kette");

        string abruf = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        string abgabe = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        Check(abruf.Contains("await _limiter.WaitForTransferSlotAsync(ct)", StringComparison.Ordinal)
              && abgabe.Contains("await _limiter.WaitForTransferSlotAsync(runCt)", StringComparison.Ordinal),
            "SR-41: der Uebertragungs-Takt wird im gemeinsamen Abruf- UND Abgabeweg genommen");

        int slot = abruf.IndexOf("WaitForTransferSlotAsync(ct)", StringComparison.Ordinal);
        Check(slot > 0 && abruf.LastIndexOf("DownloadCandidateRawAsync", slot, StringComparison.Ordinal) >= 0,
            "SR-41: der Slot steht im quellenneutralen Abrufweg (ein Kandidat, jede Quelle)");

        Console.WriteLine("(u) Ampel-Block in Sitzreihenfolge (SR-30)");

        string seite841 = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));
        int posSub = seite841.IndexOf("id=\"SubsourceStatus\"", StringComparison.Ordinal);
        int posSubdl = seite841.IndexOf("id=\"SubdlLoginStatus\"", StringComparison.Ordinal);
        int posTvst = seite841.IndexOf("id=\"TvstStatus\"", StringComparison.Ordinal);
        int posOs = seite841.IndexOf("id=\"OsStatus\"", StringComparison.Ordinal);
        Check(posSub > 0 && posSub < posSubdl && posSubdl < posTvst && posTvst < posOs,
            "SR-30: die Ampel-Zeilen stehen in der Sitzreihenfolge (subsource, subdl, tvst, os)");

        Console.WriteLine("(t) Balken stimmen und bleiben stehen (SR-40)");

        var subsourceStatusText = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceStatus.cs"));
        Check(subsourceStatusText.Contains("forDownload ? topf.DayRemaining : topf.HourRemaining", StringComparison.Ordinal)
              && subsourceStatusText.Contains("forDownload ? topf.DayLimit : topf.HourLimit", StringComparison.Ordinal),
            "SR-40: Rest und Grenze des subsource-Balkens kommen aus demselben Topf (Abruf = Tag, Suche = Stunde)");

        Check(subsourceStatusText.Contains("KeepsQuota = true", StringComparison.Ordinal),
            "SR-40: die subsource-Auskunft meldet, dass sie ein Kontingent fuehrt");

        string clientText839 = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceClient.cs"));
        Check(clientText839.Contains("x-ratelimit-limit-hour", StringComparison.Ordinal)
              && clientText839.Contains("x-ratelimit-limit-day", StringComparison.Ordinal),
            "SR-40: die Grenzen der grossen Toepfe werden aus den Kopfzeilen gelesen (gemessen: 1800 und 7200)");

        string dienstText = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeQuotaService.cs"));
        Check(dienstText.Contains("if (!antwort.KeepsQuota)", StringComparison.Ordinal)
              && !dienstText.Contains("antwort.Limit <= 0 && antwort.Plan == null", StringComparison.Ordinal),
            "SR-40: nur eine Quelle OHNE Kontingent verliert ihre Zeile — nicht eine, deren Zahl unlesbar ist");

        string seiteText = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));
        // SR-40 (Betreiberbefund 30.11.2026: „Aber das resets at... Kann eigentlich nicht stimmen —
        // für subsource"): die einzige Frist, die die Quelle nennt, gehört dem Minutentopf. An einer
        // Tages- oder Stundenzahl war sie falsch; stehen darf nur, was die Quelle selbst sagt.
        Check(!System.Text.RegularExpressions.Regex.IsMatch(subsourceStatusText,
                @"SourceQuotaState\.Available,[\s\S]{0,400}?ResetAtUtc: fristOffset"),
            "SR-40: die Auskunft der fuenften Quelle behauptet keine Frist fuer Tag oder Stunde");
        // SR-24 (Betreiberanweisung 04.12.2026: „kann jetzt auch ins recovery fire delegiert werden. Plus
        // 5 plus 15 Minuten jitter", nachgefasst: „Und pause ist verkehrt. Ich will ein Recovery fire, wie
        // fuer das tageslimit auch"): die leere Stunde meldet KEINEN Sonderzustand mehr, sondern wie der
        // Tag „Spent" mit einem Termin — der naechsten vollen Stunde.
        int stundenAuskunft = subsourceStatusText.IndexOf("topf.HourRemaining is 0 && topf.DayRemaining is not 0", StringComparison.Ordinal);
        string stundenAuskunftBlock = stundenAuskunft >= 0 ? subsourceStatusText.Substring(stundenAuskunft, 2800) : string.Empty;
        Check(stundenAuskunftBlock.Length > 0
              && stundenAuskunftBlock.Contains("SourceQuotaState.Spent", StringComparison.Ordinal)
              && stundenAuskunftBlock.Contains("ResetAtUtc: new DateTimeOffset(", StringComparison.Ordinal)
              && stundenAuskunftBlock.Contains("SubsourceBackoff.HourRecoveryAnchor", StringComparison.Ordinal)
              && !stundenAuskunftBlock.Contains("fristOffset ??", StringComparison.Ordinal)
              && !stundenAuskunftBlock.Contains("PauseFireAtUtc", StringComparison.Ordinal),
            "SR-24: das erschoepfte Stunden-Budget meldet Spent wie das Tageslimit und ankert pauschal auf der UEBERNAECHSTEN vollen Stunde, ohne die gemeldete Zeit zu lesen");

        Check(subsourceStatusText.Contains("Window = forDownload ? \"day\" : \"hour\"", StringComparison.Ordinal)
              && File.ReadAllText(Path.Combine(plugin, "Api", "ScribeQuotaService.cs")).Contains("\"requests (\" + fenster839", StringComparison.Ordinal),
            "SR-40: die Zeilen der fuenften Quelle heissen nach dem Fenster (requests (day)/(hour)) — sie kennt kein Abruf-Kontingent");

        // SR-42: die Balken einer Quelle entstehen jetzt in subdlQuotaBar und werden aus der
        // Antwort DIESER Quelle gezeichnet.
        Check(seiteText.Contains("if (!(limit > 0))", StringComparison.Ordinal)
              && seiteText.Contains("subdlQuotaBar(etikett, z.used, z.limit, wann, z.reason)", StringComparison.Ordinal),
            "SR-40: ohne Grenze zeichnet die Seite den Grund als Text statt eines leeren Balkens");

        Console.WriteLine("(s) Balken je Quelle mit Tarif (SR-22)");

        string vertragM = File.ReadAllText(Path.Combine(sourcesDir, "MaintenanceContract.cs"));
        Check(vertragM.Contains("string? Plan = null)", StringComparison.Ordinal),
            "SR-22: der Kontingent-Vertrag traegt den Tarif");
        Check(vertragM.Contains("public bool KeepsQuota", StringComparison.Ordinal),
            "SR-40: der Kontingent-Vertrag sagt, ob eine Quelle ueberhaupt ein Kontingent fuehrt");
        Check(vertragM.Contains("string Name { get; }", StringComparison.Ordinal),
            "SR-22: die Quelle nennt ihren Anzeigenamen selbst");

        string osStatus = File.ReadAllText(Path.Combine(sourcesDir, "Os", "OsStatus.cs"));
        Check(osStatus.Contains("Plan: string.IsNullOrWhiteSpace(konto.Level)", StringComparison.Ordinal),
            "SR-22: opensubtitles.com nennt seinen Tarif aus der eigenen Kontoauskunft");

        string subdlStatus = File.ReadAllText(Path.Combine(sourcesDir, "Subdl", "SubdlStatus.cs"));
        Check(subdlStatus.Contains("Plan: zahlen?.PlanName,", StringComparison.Ordinal),
            "SR-22: subdl.com nennt seinen Tarif aus /api/v2/me");

        string snapshot = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeQuotaSnapshot.cs"));
        Check(snapshot.Contains("public string? PlanName { get; set; }", StringComparison.Ordinal),
            "SR-22: der Tarif wird aus plan.name gelesen");

        string quota = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeQuotaService.cs"));
        Check(quota.Contains("await quelle.QuotaAsync(richtung, ct)", StringComparison.Ordinal)
              && quota.Contains("name = quelle.Name,", StringComparison.Ordinal),
            "SR-22: die Zeilen fragen jede Quelle der Registrierung, ohne Quellennamen im Code");
        Check(quota.Contains("direction = richtung ? \"downloads\" : \"requests\",", StringComparison.Ordinal),
            "SR-22: jede Zeile nennt ihren Zaehler (Abrufe oder Anfragen)");
        Check(!quota.Contains("SubdlEngine.SourceKey, StringComparison", StringComparison.Ordinal),
            "SR-22: keine Verzweigung ueber einen Quellenschluessel im Kontingent-Endpunkt");

        string seite = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));
        // SR-42: die Ueberschrift je Quelle steht im Renderer EINES Quellenblocks.
        Check(seite.Contains("subdlQuotaDraw", StringComparison.Ordinal)
              && seite.Contains("' — plan: ' + tarif", StringComparison.Ordinal),
            "SR-22: die Oberflaeche zeichnet eine Ueberschrift je Quelle mit Tarif");
        Check(seite.Contains("z.direction === 'downloads'", StringComparison.Ordinal),
            "SR-22: die Balken richten sich nach dem Zaehler, den die Zeile nennt");

        // -----------------------------------------------------------------------------------------
        // (t) SR-22: zwei Grenzen, zwei Stellen. Betreiber-Anweisung 29.11.2026: „Das api rate limit
        //     auf die api calls, das andere limit auf upload/download" — und „wie die anderen auch".
        //     Geprueft wird die TRENNUNG: der Takt haengt an der HTTP-Kette (jede Quelle, jeder
        //     Versuch), das Kontingent an Abruf und Abgabe — und der Takt kennt kein Kontingent.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(t) Rate-Limit am API-Aufruf, Kontingent an Abruf/Abgabe (SR-22)");

        string apiClient = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeApiClient.cs"));
        Check(apiClient.Contains("new HttpClient(new ApiSearchCacheHandler(new PacingHandler(new System.Net.Http.HttpClientHandler())))", StringComparison.Ordinal),
            "SR-22: jeder hier gebaute Client traegt den Takt (vorher: nackter HttpClient)");
        Check(apiClient.Contains("HttpClientHandler", StringComparison.Ordinal)
              && !apiClient.Contains("new PacingHandler(new System.Net.Http.SocketsHttpHandler())", StringComparison.Ordinal),
            "SR-22: der innere Handler bleibt der alte — nur die Pause kommt hinzu, sonst aendert sich nichts");

        string pacer = File.ReadAllText(Path.Combine(plugin, "Api", "ExternalApiPacer.cs"));
        Check(pacer.Contains("public const int DefaultPauseMs = 500;", StringComparison.Ordinal),
            "SR-22: der Takt ist die dokumentierte halbe Sekunde");
        Check(pacer.Contains("minCallPauseSec < 0", StringComparison.Ordinal)
              && pacer.Contains("Volatile.Write(ref _pauseMs, ms < 0 ? 0 : ms);", StringComparison.Ordinal),
            "SR-22: der Takt kommt aus MinCallPauseSec, 0 schaltet ihn ab");

        string pacing = File.ReadAllText(Path.Combine(plugin, "Api", "PacingHandler.cs"));
        // RS-03 (Anweisung 28.12.2026): der Takt gilt je echtem Aufruf je Host. Der Abstand wird
        // VOR der Anfrage gewartet, gemessen ab dem Ende des letzten Aufrufs — die Marke faellt
        // nach der Antwort, auch nach einer Absage.
        Check(pacing.Contains("await ExternalApiPacer.WaitForApiSlotAsync(host, cancellationToken)", StringComparison.Ordinal),
            "SR-22/RS-03: die Pause wird VOR jedem echten Aufruf je Host gewartet");
        Check(pacing.IndexOf("ExternalApiPacer.WaitForApiSlotAsync", StringComparison.Ordinal)
               < pacing.IndexOf("await base.SendAsync", StringComparison.Ordinal),
            "SR-22/RS-03: der Takt sitzt VOR dem eigentlichen Request");
        Check(pacing.Contains("ExternalApiPacer.MarkCallEnd(host)", StringComparison.Ordinal)
              && pacing.Contains("catch", StringComparison.Ordinal),
            "SR-22/RS-03: die Marke faellt nach der Antwort, auch bei einer Absage");
        Check(!pacing.Contains("tmdbSlot", StringComparison.Ordinal),
            "SR-22/RS-03: der PacingHandler unterscheidet nicht mehr zwischen TMDb und Quellen");

        // Die Trennung selbst: der Takt kennt weder Abruf noch Kontingent noch Abgabe.
        foreach (var verboten in new[] { "Quota", "Download", "Upload", "SourceQuotaState" })
        {
            Check(!pacer.Contains(verboten, StringComparison.Ordinal),
                "SR-22: der Takt kennt " + verboten + " nicht — er ist keine Kontingent-Bremse");
        }

        // Das Kontingent haengt an Abruf und Abgabe, nicht am Takt.
        Check(laufDatei.Contains("WaitOutDailyLimitAsync", StringComparison.Ordinal),
            "SR-22: das Tageskontingent bremst den Abruf (WaitOutDailyLimitAsync), nicht die Anfrage");
        Check(!laufDatei.Contains("ExternalApiPacer.SuspendForSweep", StringComparison.Ordinal),
            "SR-22/RS-03: der Lauf setzt den Takt nicht mehr fuer die Engine-Schleife aus");
        Check(!laufDatei.Contains("ExternalApiPacer.AfterCallAsync", StringComparison.Ordinal)
              && !laufDatei.Contains("ExternalApiPacer.WaitForApiSlotAsync", StringComparison.Ordinal),
            "SR-22/RS-03: der Lauf zieht die Pause nicht selbst — das tut die Kette je Aufruf");

        // Die Quellen bekommen ihre Kette aus derselben Stelle, also mit Takt.
        string ablauf = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        Check(ablauf.Contains("ScribeApiClient.NewHttpClient(", StringComparison.Ordinal),
            "SR-22: der Lauf reicht den Client dieser einen Stelle an die Engines");

        // -----------------------------------------------------------------------------------------
        // (u) SR-22: das Kontingent gilt JE QUELLE und fuer ALLE ihre Endpunkte. Betreiber-Anweisung
        //     29.11.2026: „Api und download/upload rate limit gelten global fuer alle endpoints".
        //     Geprueft wird, dass die Reaktion auf eine 429 die Quelle fragt, die sie geschickt hat:
        //     die alte Form ohne Schluessel antwortete mit der ersten Quelle der Registry (SubDL) und
        //     verbuchte eine erschoepfte Tagesquote von opensubtitles.com als kurzfristige Drosselung.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(u) Kontingent gilt je Quelle fuer alle Endpunkte (SR-22)");

        Check(laufDatei.Contains("WaitOutDailyLimitAsync(string? quelle, CancellationToken ct, DateTime? quelleFrist = null)", StringComparison.Ordinal),
            "SR-22: die Tagesgrenze im Abruf kennt die Quelle, die die 429 schickte (und seit SR-22 zusaetzlich die Frist der Antwort)");
        Check(laufDatei.Contains("_sources.QuotaAsync(quelle, forDownload: true, ct)", StringComparison.Ordinal),
            "SR-22: sie fragt genau diese Quelle, nicht die Vorgabe der Registry");
        Check(laufDatei.Contains("WaitOutDailyLimitAsync(Api.Endpoints.Provenance.Name(cand.Provider), ct)", StringComparison.Ordinal),
            "SR-22: die Quelle kommt vom Kandidaten, der den Abruf beantwortet hat");
        Check(laufDatei.Contains("_sources.QuotaAsync(MainSearchKey, forDownload: false, ct)", StringComparison.Ordinal),
            "SR-22: die Suchgrenze fragt die Hauptsuchquelle dieses Laufs");

        string uploadDatei = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        Check(uploadDatei.Contains("WaitOutDailyLimitAsync(string? quelle, RunWatchdog watchdog, CancellationToken ct)", StringComparison.Ordinal),
            "SR-22: die Tagesgrenze der Abgabe kennt die Quelle ebenfalls");
        Check(uploadDatei.Contains("_sources.QuotaAsync(quelle, forDownload: false, ct)", StringComparison.Ordinal),
            "SR-22: sie fragt genau diese Quelle");
        Check(uploadDatei.Contains("WaitOutDailyLimitAsync(MainSearchKey, watchdog, runCt)", StringComparison.Ordinal),
            "SR-22: die Abgabe reicht ihre Zielquelle mit");

        // Keine schluessellose Kontingentfrage mehr im CODE der Pipelines — sie waere immer SubDL.
        // Kommentarzeilen zaehlen nicht mit: der DocComment an der Methode nennt die alte Form
        // absichtlich, damit der naechste Leser weiss, was hier stand und warum es falsch war.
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
            "SR-22: keine schluessellose Kontingentfrage mehr in den Pipelines (waere immer die erste Quelle)");

        // Die Protokollzeile nennt die Zahlen der gefragten Quelle, nicht die von SubDL.
        Check(!laufDatei.Contains("_api.Quota?.DownloadsRemaining, _api.Quota?.DownloadsLimit", StringComparison.Ordinal)
              && laufDatei.Contains("kontingent.Remaining, kontingent.Limit", StringComparison.Ordinal),
            "SR-22: das Protokoll nennt die Zahlen der gefragten Quelle");
        Check(!uploadDatei.Contains("_api.Quota?.SearchRemaining, _api.Quota?.SearchLimit", StringComparison.Ordinal)
              && uploadDatei.Contains("kontingent.Remaining, kontingent.Limit", StringComparison.Ordinal),
            "SR-22: dasselbe bei der Abgabe");

        // -----------------------------------------------------------------------------------------
        // (v) SR-22: der Debug-Kanal der vierten Quelle. Betreiber-Frage 29.11.2026: „Haben wir debug
        //     fuer os eingefuehrt?" — Antwort war nein: 0 Protokollaufrufe im Client und in der Engine,
        //     waehrend ScribeApiClient 23 hat und die beiden Seiten-Clients ueber SiteTrace zwei Zeilen
        //     je Anfrage schreiben. Geprueft wird der Kanal und sein Versprechen: keine Abfrage in der
        //     Zeile, also kein Schluessel und kein Suchwort in einer Protokolldatei.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(v) Debug-Kanal der vierten Quelle (SR-22)");

        string osClient2 = File.ReadAllText(Path.Combine(plugin, "Api", "OpenSubtitlesClient.cs"));
        Check(osClient2.Contains("public event Action<string>? DebugTrace;", StringComparison.Ordinal),
            "SR-22: der Client fuehrt denselben Kanal wie die drei anderen");
        Check(osClient2.Contains("TraceCall(\"POST\", TraceUrl(\"/login\"))", StringComparison.Ordinal)
              && osClient2.Contains("TraceResponse(\"POST\", TraceUrl(\"/login\"), LastStatus)", StringComparison.Ordinal),
            "SR-22: die Anmeldung schreibt ihre zwei Zeilen");
        Check(osClient2.Contains("TraceCall(methode.Method, TraceUrl(pfad))", StringComparison.Ordinal)
              && osClient2.Contains("TraceResponse(methode.Method, TraceUrl(pfad), LastStatus)", StringComparison.Ordinal),
            "SR-22: der eine Weg aller uebrigen Anfragen (Suche, Abruf, Abgabe, Selbstauskunft) auch");
        Check(osClient2.Contains("\" bytes\")", StringComparison.Ordinal),
            "SR-22: der Dateiabruf nennt die Bytes in der Antwortzeile");
        Check(osClient2.Contains("private static string TraceUrl(string pfad) => BaseUrl + pfad;", StringComparison.Ordinal),
            "SR-22: die Zeile traegt die volle Adresse — ein nackter Pfad wurde als Datei gelesen");

        string vertrag2 = File.ReadAllText(Path.Combine(plugin, "Sources", "SourceContract.cs"));
        Check(vertrag2.Contains("Action<string>? Trace = null);", StringComparison.Ordinal),
            "SR-22: der Kontext traegt den Kanal (ein Weg fuer alle Quellen)");
        Check(osDatei.Contains("if (context.Trace is not null)", StringComparison.Ordinal)
              && osDatei.Contains("_client.DebugTrace += context.Trace;", StringComparison.Ordinal),
            "SR-22: die Engine haengt ihn an ihren Client");
        Check(laufDatei.Contains("Trace: OnApiTrace),", StringComparison.Ordinal),
            "SR-22: der Ablauf reicht den Kanal in den Kontext");
        Check(uploadDatei.Contains("Trace: OnApiTrace),", StringComparison.Ordinal),
            "SR-22: die Abgabe auch");

        // Das Versprechen der Zeile: erst schneiden, dann deuten.
        string siteTrace = File.ReadAllText(Path.Combine(plugin, "Api", "SiteTrace.cs"));
        Check(siteTrace.Contains("int frage = url.IndexOf('?', StringComparison.Ordinal);", StringComparison.Ordinal)
              && siteTrace.Contains("|| uri.IsFile", StringComparison.Ordinal),
            "SR-22: die Kurzform schneidet die Abfrage VOR dem Auswerten (sonst wird /pfad?x zur Datei)");
        Check(siteTrace.Contains("public static string Response(string method, string url, int status, string? detail)", StringComparison.Ordinal),
            "SR-22: die Antwortzeile kann einen Nachtrag tragen, ohne eine dritte Zeile zu erzeugen (LG-01)");

        // -----------------------------------------------------------------------------------------
        // (w) SR-20: die Abgabe-Antwort wird GELESEN. Gemessen 29.11.2026, 21:34: 403 mit
        //     {"error_code":"uploads_not_enabled"} — dieser Verbraucherschluessel darf gar nicht abgeben.
        //     Vorher galt 403 als Fehlschlag und sah wie ein Netzfehler aus, den der naechste Lauf
        //     wieder versucht. Geprueft wird die Zuordnung der Ausgaenge.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(w) Die Abgabe-Antwort wird gelesen (SR-20)");

        Check(osDatei.Contains("ruhig.Contains(\"uploads_not_enabled\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal),
            "SR-20: die Engine liest den Klartext der Absage");
        Check(osDatei.Contains("uploads are not enabled for this API consumer — opensubtitles.com must grant upload access", StringComparison.Ordinal),
            "SR-20: die Absage nennt den Grund in Worten");
        Check(osDatei.Contains("if (ergebnis.Status is 401 or 403)", StringComparison.Ordinal),
            "SR-20: jeder andere 401/403 bleibt ein Fehlschlag (keine pauschale Umdeutung)");
        Check(osDatei.Contains("if (ergebnis.Status == 409)", StringComparison.Ordinal)
              && osDatei.Contains("already in database", StringComparison.Ordinal),
            "SR-20: 409 \"already in database\" bleibt ein Ja");
        Check(osDatei.Contains("if (ergebnis.Status is 406 or 429)", StringComparison.Ordinal),
            "SR-20: 406/429 bleiben beschaeftigt");

        // -----------------------------------------------------------------------------------------
        // (x) SR-20: „How to check and communicate api key not cleared for upload?" — es gibt kein Feld
        //     dafuer (/infos/user kennt keine Erlaubnis), also ist die Sonde der LEERE Auftrag: die Route
        //     prueft die Erlaubnis vor dem Inhalt, und ein leerer Auftrag kann nichts speichern.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(x) Abgabe-Erlaubnis erfragen und in der Ampel nennen (SR-20)");

        Check(osClient2.Contains("public async Task<OsUploadPermission> CheckUploadPermissionAsync(CancellationToken ct)", StringComparison.Ordinal),
            "SR-20: die Frage hat eine eigene Auskunft");
        Check(osClient2.Contains("Message(HttpMethod.Post, \"/subtitles/upload\", \"{}\")", StringComparison.Ordinal),
            "SR-20: die Sonde schickt den LEEREN Auftrag — kein subcontent, kein moviehash, nichts speicherbar");
        Check(osClient2.Contains("if (LastStatus == 403 && body.Contains(\"uploads_not_enabled\", StringComparison.OrdinalIgnoreCase))", StringComparison.Ordinal),
            "SR-20: uploads_not_enabled heisst nicht erlaubt");
        Check(osClient2.Contains("return LastStatus is 400 or 422 or 200 or 201", StringComparison.Ordinal),
            "SR-20: eine Feld-Absage heisst erlaubt (die Route hat den Inhalt geprueft)");
        Check(osClient2.Contains("public enum OsUploadPermission", StringComparison.Ordinal)
              && osClient2.Contains("NotEnabled,", StringComparison.Ordinal),
            "SR-20: drei Auskuenfte, keine Behauptung bei Schweigen");
        // Gemessen 29.11.2026: die Erlaubnis haengt am Schluessel, nicht am Konto — die Sonde braucht
        // keine Anmeldung. Damit kann ein falsches Kontokennwort die Auskunft nicht verfaelschen.
        int probeStart = osClient2.IndexOf("public async Task<OsUploadPermission> CheckUploadPermissionAsync", StringComparison.Ordinal);
        int probeEnde = osClient2.IndexOf("public async Task<bool> SignInAsync(bool force, CancellationToken ct)", probeStart, StringComparison.Ordinal);
        string probeRumpf = probeEnde > probeStart ? osClient2[probeStart..probeEnde] : string.Empty;
        Check(probeRumpf.Length > 0 && !probeRumpf.Contains("SignInAsync", StringComparison.Ordinal),
            "SR-20: die Sonde fragt den Schluessel, nicht das Konto — keine Anmeldung, keine Anmeldegrenze");

        string osStatus2 = File.ReadAllText(Path.Combine(plugin, "Sources", "Os", "OsStatus.cs"));
        Check(osStatus2.Contains("jetzt - _erlaubnisZeit < 3600", StringComparison.Ordinal),
            "SR-20: die Antwort wird eine Stunde gemerkt (die Ampel wird oft gelesen)");
        Check(osStatus2.Contains("_erlaubnisSatz", StringComparison.Ordinal)
              && osStatus2.Contains("client.DebugTrace += _context.Trace;", StringComparison.Ordinal),
            "SR-20: der Satz steht an der Ampel, und die Selbstauskunft haengt am selben Trace-Kanal");

        // -----------------------------------------------------------------------------------------
        // (y) SR-24: das Recovery-Feuer haengt am Reset der QUELLE. Betreiber-Anweisung 29.11.2026:
        //     „Ferner muesste das recovery fire fuer ost.com auch eingefuehrt werden". Vorher zog es
        //     ausschliesslich die SubDL-Kopfzeile; die vierte Quelle nennt ihren Reset selbst
        //     (reset_time_utc, gemessen 23:59:59 UTC) und landete trotzdem auf dem Notanker.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(y) Recovery-Feuer aus dem Reset der Quelle (SR-24)");

        Check(laufDatei.Contains("DateTime? quelleReset = quelleFrist ?? kontingent.ResetAtUtc?.UtcDateTime;", StringComparison.Ordinal),
            "SR-24: der Reset kommt zuerst aus der Antwort, dann aus der Selbstauskunft der gefragten Quelle");
        Check(laufDatei.Contains("var reset = quelleReset ?? _api.RateLimitResetUtc;", StringComparison.Ordinal),
            "SR-24: erst die Quelle, dann die Kopfzeile von subdl.com");
        Check(laufDatei.Contains("var effectiveReset = reset.Value;", StringComparison.Ordinal),
            "SR-24: das Feuer haengt an diesem Reset, nicht mehr am Notanker");
        Check(!laufDatei.Contains("var effectiveReset = _api.Edge429NoHeaders", StringComparison.Ordinal),
            "SR-24: die alte Entscheidung (nur Kopfzeile/Notanker) ist weg");
        // SR-24: das Feuer traegt seit dem Quellen-Umfang zusaetzlich die anfordernde Quelle mit.
        // SR-24: die Zugabe kommt jetzt aus dem FENSTER der Auskunft, der Aufruf steht mehrzeilig da.
        Check(laufDatei.Contains("effectiveReset.ToUniversalTime(),", StringComparison.Ordinal)
              && laufDatei.Contains("QuotaJitterMinutes(quelle, kontingent.Window)", StringComparison.Ordinal)
              && laufDatei.Contains("zugabeFenster.Item2,", StringComparison.Ordinal),
            "SR-24: das Feuer wird mit genau diesem Reset gestellt (Zugabe nach Fenster, kein zweiter Jitter)");
        Check(laufDatei.Contains("it names its own reset {ResetUtc} UTC", StringComparison.Ordinal),
            "SR-24: das Protokoll nennt Quelle und ihren Reset");

        // Betreiber-Korrektur 29.11.2026: „API key not allowed for upload und nur wenn upload ...
        // eingeschaltet" — kurzer Satz, und die Frage steht nur bei eingeschalteter Abgabe an.
        Check(osStatus2.Contains("if (!_settings.Switch(SourceSwitches.UploadField))", StringComparison.Ordinal),
            "SR-20: die Frage steht nur an, wenn die Abgabe-Richtung dieser Quelle eingeschaltet ist");
        Check(osStatus2.Contains("\"API key not allowed for upload\"", StringComparison.Ordinal),
            "SR-20: der Satz lautet genau \"API key not allowed for upload\"");
        // Betreiber-Korrektur 29.11.2026: „Die upload nachricht und nur die war an der ampel schon gut.
        // Reachable, API key not allowed for upload" — die Zahlen bleiben im Balken, der Satz zur Abgabe
        // steht an der Ampel. Genau diese Trennung: Ampel = Zustand, Balken = Zahlen.
        Check(!osStatus2.Contains("downloads left", StringComparison.Ordinal),
            "SR-22: die Ampel wiederholt die Zahlen des Balkens nicht");
        Check(osStatus2.Contains("lichter[stelle] = lichter[stelle] with { Message = lichter[stelle].Message + \" · \" + abgabe };", StringComparison.Ordinal),
            "SR-20: die API-Zeile der Ampel traegt den Satz zur Abgabe (reachable · API key not allowed for upload)");
        Check(!osStatus2.Contains("Note:", StringComparison.Ordinal),
            "SR-20: die Balkenzeile bleibt bei den Zahlen — keine Notiz im Kontingent-Vertrag");

        // -----------------------------------------------------------------------------------------
        // (z) SR-20: „Fuer ost mussten wir eigentlich schauen ob die api erreichbar ist. Wenn username
        //     und PW fuer ost nicht benoetigt werden, brauchen wir auch nur api key abfragen." Gemessen:
        //     /infos/user verlangt ein Merkzeichen (401 "No token in request"), /infos/formats antwortet
        //     dem Schluessel allein mit 200. Also: Schluessel traegt Erreichbarkeit, Konto traegt Zahlen.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(z) Schluessel allein traegt die Erreichbarkeit, Konto die Zahlen (SR-20)");

        Check(osClient2.Contains("public async Task<int> ReachAsync(CancellationToken ct)", StringComparison.Ordinal)
              && osClient2.Contains("GetAsync(\"/infos/formats\"", StringComparison.Ordinal),
            "SR-20: die Erreichbarkeit wird mit der kleinen Auskunft gefragt (/infos/formats), nicht am Konto");
        Check(osStatus2.Contains("if (!HatKonto)", StringComparison.Ordinal),
            "SR-20: ohne Konto geht die Ampel NICHT an /infos/user (das antwortet 401 und faerbte rot)");
        // SR-31 (Betreiber 25.12.2026): kein anonymer Zugriff mehr — ohne Konto ist die Zeile eine
        // WARNUNG, die nennt was fehlt, und es gibt auch keinen kostenlosen Abruf mehr.
        Check(osStatus2.Contains("not configured — API key and login required", StringComparison.Ordinal),
            "SR-31: ohne Konto sagt die Login-Zeile 'not configured — API key and login required'");
        Check(osStatus2.Contains("not configured: API key and login required", StringComparison.Ordinal),
            "SR-31: ohne Konto gibt es keine Kontingent-Zeile, sondern die Auskunft 'not configured'");
        string osClient1159 = File.ReadAllText(Path.Combine(plugin, "Api", "OpenSubtitlesClient.cs"));
        Check(!osStatus2.Contains("No key, 5 free downloads daily", StringComparison.Ordinal)
              && !osClient1159.Contains("5 per day per key", StringComparison.Ordinal),
            "SR-31: die kostenlosen fuenf Abrufe sind aus Karte und Client verschwunden");
        string osEngine1159 = File.ReadAllText(Path.Combine(plugin, "Sources", "Os", "OsEngine.cs"));
        Check(osEngine1159.Contains("if (!_client.HasCredentials)", StringComparison.Ordinal)
              && osEngine1159.Contains("needs an API key AND a login", StringComparison.Ordinal),
            "SR-31: die Engine verlangt Kennung UND Konto, bevor eine Anfrage hinausgeht");
        Check(osStatus2.Contains("private bool HatKonto", StringComparison.Ordinal)
              && osStatus2.Contains("_settings.Secret(OsEngine.FieldPassword).Length > 0", StringComparison.Ordinal),
            "SR-20: Konto heisst Benutzer UND Kennwort gesetzt — ein halbes Paar zaehlt nicht");

        // -----------------------------------------------------------------------------------------
        // (aa) SR-20: „Geheimfelder bitte fixen" — ein Geheimnis liess sich ueber die Route nicht
        //      loeschen (weder null noch "", beide stillschweigend uebergangen). Jetzt: null = ich sage
        //      nichts dazu (Wert bleibt), ausdruecklich leerer Text = loeschen.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(aa) Geheimfelder loeschen (SR-20)");

        string speicher = File.ReadAllText(Path.Combine(plugin, "Api", "SourceSettingsView.cs"));
        Check(speicher.Contains("if (feld.IsSecret && paar.Value is null)", StringComparison.Ordinal),
            "SR-20: null heisst 'ich sage nichts dazu' — der Wert bleibt stehen");
        Check(speicher.Contains("if (feld.IsSecret && paar.Value!.Length == 0)", StringComparison.Ordinal)
              && speicher.Contains("merged.Remove(feld.Key);", StringComparison.Ordinal),
            "SR-20: der ausdruecklich leere Text loescht den Eintrag");
        Check(speicher.Contains("geschrieben.Add(feld.Key);\n                continue;", StringComparison.Ordinal),
            "SR-20: das Loeschen steht in der Meldung (written) — keine stille Aenderung");
        Check(!speicher.Contains("if (feld.IsSecret && string.IsNullOrWhiteSpace(paar.Value))", StringComparison.Ordinal),
            "SR-20: die alte Regel (leer = unveraendert) ist weg");

        // -----------------------------------------------------------------------------------------
        // (ab) SR-28: „Und die ampel bitte wie subdl in opensubtitles.com API und Login" — zwei Zeilen,
        //      Adresse und Anmeldung getrennt, wie bei subdl.com.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(ab) Zwei Ampel-Zeilen fuer die vierte Quelle (SR-28)");

        Check(osStatus2.Contains("private const string ApiLightKey = \"os\";", StringComparison.Ordinal)
              && osStatus2.Contains("private const string LoginLightKey = \"osLogin\";", StringComparison.Ordinal),
            "SR-28: zwei Lichter mit eigenen Schluesseln (os, osLogin)");
        Check(osStatus2.Contains("\"OpenSubtitles.com API\"", StringComparison.Ordinal)
              && osStatus2.Contains("\"OpenSubtitles.com Login\"", StringComparison.Ordinal),
            "SR-28: die Zeilen heissen 'OpenSubtitles.com API' und 'OpenSubtitles.com Login'");
        Check(osStatus2.Contains("await client.ReachAsync(ct)", StringComparison.Ordinal),
            "SR-28: die API-Zeile fragt die Erreichbarkeit (kleine Auskunft), nicht das Konto");
        Check(osStatus2.Contains("Message: \"not configured — API key and login required\"", StringComparison.Ordinal)
              && osStatus2.Contains("LoginLightKey, LoginLightLabel, SourceHealth.Warn", StringComparison.Ordinal),
            "SR-31/SR-28: ohne Zugangsdaten ist die Login-Zeile GELB und sagt, was fehlt");
        Check(osStatus2.Contains("Configured: true, Message: \"OK\"", StringComparison.Ordinal),
            "SR-28: mit Konto sagt die Login-Zeile 'OK' — wie subdl.com");
        string seiteDatei = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));
        // LG-20: die Zeile wird ueber die Lampenliste gezeichnet und liest den Schluessel osLogin.
        Check(seiteDatei.Contains("id=\"OsLoginStatus\"", StringComparison.Ordinal)
              && seiteDatei.Contains("['#OsLoginStatus', 'osLogin']", StringComparison.Ordinal),
            "SR-28: die Seite zeichnet die zweite Zeile und liest den Schluessel OsLogin");

        // -----------------------------------------------------------------------------------------
        // (ac) SR-22: „Den 406 dann bitte ins recovery fire delegieren" — die Frist der ANTWORT gilt, und
        //      eine Bremse einer Quelle ausser der ersten wird genauso ausgesessen.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(ac) Der 406 geht ins Recovery-Feuer (SR-22)");

        string osClient3 = File.ReadAllText(Path.Combine(plugin, "Api", "OpenSubtitlesClient.cs"));
        string lauf3 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));

        Check(osClient3.Contains("if (el.ValueKind == JsonValueKind.String)", StringComparison.Ordinal),
            "SR-22: reset_time_utc an der Wurzel ist eine ZEICHENKETTE — vorher wurde dort ein Objekt erwartet und die Frist verworfen");
        Check(osClient3.Contains("private static DateTime? ResetFromText(string body)", StringComparison.Ordinal)
              && osClient3.Contains("renewed in (", StringComparison.Ordinal),
            "SR-22: die Frist steht bei dieser Quelle auch im Klartext — beide Formen werden gelesen");
        Check(lauf3.Contains("private async Task<bool> WaitOutDailyLimitAsync(string? quelle, CancellationToken ct, DateTime? quelleFrist = null)", StringComparison.Ordinal)
              && lauf3.Contains("DateTime? quelleReset = quelleFrist ?? kontingent.ResetAtUtc?.UtcDateTime;", StringComparison.Ordinal),
            "SR-22: die Frist der Antwort schlaegt alles andere");
        Check(lauf3.Contains("DelegateSourceRateLimitAsync(answer, engine, griff, episode, member, season, ct)", StringComparison.Ordinal)
              && lauf3.Contains("DelegateSourceRateLimitAsync(answer, engine, griffHit, 0, null, 0, ct, hit.Language)", StringComparison.Ordinal),
            "SR-22: BEIDE Abrufstellen delegieren die Bremse an das Feuer (Haupt- und Nebenquelle)");
        Check(lauf3.Contains("handing the wait to the recovery fire (SR-22)", StringComparison.Ordinal),
            "SR-22: das Protokoll sagt, dass die Wartezeit ans Feuer geht");

        // -----------------------------------------------------------------------------------------
        // (ad) SR-24: „Es muss jeweils der spätere aller Anforderungen genommen werden" — ein Feuer je
        //      Richtung, und der SPÄTE Termin gewinnt (Beispiel des Betreibers: subdl 01:00, os 00:30).
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(ad) Der spaetere Termin gewinnt (SR-24)");

        DateTime frueh = new DateTime(2026, 12, 1, 0, 30, 0, DateTimeKind.Utc);
        DateTime spaet = new DateTime(2026, 12, 1, 1, 0, 0, DateTimeKind.Utc);
        Check(Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.LaterFire(spaet, frueh) == spaet,
            "SR-24: steht subdl auf 01:00 und os fragt fuer 00:30, bleibt 01:00");
        Check(Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.LaterFire(frueh, spaet) == spaet,
            "SR-24: fragt os zuerst 00:30 und subdl danach 01:00, wird auf 01:00 verschoben");
        Check(Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.LaterFire(null, frueh) == frueh,
            "SR-24: ohne gestellten Termin gilt der neue");

        string koordinator = File.ReadAllText(Path.Combine(plugin, "ScheduledTasks", "ScribeSchedulerCoordinator.cs"));
        Check(koordinator.Contains("gewaehlt = LaterFire(existing, fireAt);", StringComparison.Ordinal)
              && koordinator.Contains("the later requirement wins (SR-24)", StringComparison.Ordinal),
            "SR-24: das Feuer nimmt den spaeteren Termin und sagt es im Protokoll");
        Check(!koordinator.Contains("skipping duplicate (RS-10)", StringComparison.Ordinal),
            "SR-24: die alte Regel 'first-wins' ist fort — sie liess den Lauf in die Sperre der anderen Quelle laufen");

        // -----------------------------------------------------------------------------------------
        // (ae) SR-21: „Für os bitte nur Key from your…. ohne free. Und nur login of the
        //      opensubtitles.com account, ohne raises…" — die zwei Hilfetexte der vierten Quelle.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(ae) Hilfetexte der vierten Quelle (SR-21)");

        string osEngineDatei = File.ReadAllText(Path.Combine(plugin, "Sources", "Os", "OsEngine.cs"));
        Check(osEngineDatei.Contains("Help: \"Key from opensubtitles.com; it must be cleared for upload first.\"", StringComparison.Ordinal)
              && !osEngineDatei.Contains("Free API key from your opensubtitles.com", StringComparison.Ordinal),
            "SR-21: der Schluessel-Hilfetext sagt nicht mehr 'Free'");
        Check(osEngineDatei.Contains("Help: \"Login of the opensubtitles.com account.\"", StringComparison.Ordinal)
              && !osEngineDatei.Contains("raises the daily downloads", StringComparison.Ordinal),
            "SR-21: der Kontoname-Hilfetext sagt nicht mehr 'raises the daily downloads'");

        // -----------------------------------------------------------------------------------------
        // (af) SR-21: "Wenn zu hochgeladen muss auch fuer os mark ein uploaded mark rein damit er beim
        //      naechsten Mal nicht das gleiche macht" — die vierte Quelle schreibt ihre Marke wie die drei
        //      Altquellen. Vorher schrieb sie niemand: das Alt-Schema hatte drei Spalten.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(af) Die vierte Quelle schreibt ihre Upload-Marke (SR-21)");

        string registryDatei = File.ReadAllText(Path.Combine(plugin, "Registry", "ContentHashRegistry.cs"));
        string laufDatei2 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        Check(registryDatei.Contains("string? osUploadId = null, DateTime? osUploadedAt = null", StringComparison.Ordinal)
              && registryDatei.Contains("SourceStore.OpenSubtitles, language, hearingImpaired, subPos,", StringComparison.Ordinal),
            "SR-21: MarkEmbed nimmt die Marke der vierten Quelle und schreibt sie an ihre Spur");
        Check(registryDatei.Contains("SourceStore.SidecarPosition, osUploadedAt, null, osUploadId)", StringComparison.Ordinal),
            "SR-21: auch der Seitenwagen-Weg schreibt die Marke der vierten Quelle");
        Check(laufDatei2.Contains("private static (bool Subdl, bool Tvst, bool Msub, bool Os) MarkColumns", StringComparison.Ordinal)
              && laufDatei2.Contains("string.Equals(caps.Key, Data.SourceStore.OpenSubtitles, StringComparison.Ordinal));", StringComparison.Ordinal),
            "SR-21: der Ablauf fragt den Sitz der Quelle, welche Spalte ihre Marke traegt — vier statt drei");
        Check(laufDatei2.Contains("osUploadId: osId,", StringComparison.Ordinal)
              && laufDatei2.Contains("osUploadId: os, osUploadedAt: osAt);", StringComparison.Ordinal),
            "SR-21: beide Marken-Schreiber des Laufs reichen die vierte Marke durch");
        Check(laufDatei2.Contains("if (!spalten.Subdl && !spalten.Tvst && !spalten.Msub && !spalten.Os)", StringComparison.Ordinal),
            "SR-21: 'hat irgendeine Quelle das Paar' zaehlt die vierte Quelle mit");

        // -----------------------------------------------------------------------------------------
        // (ag) SR-21: "Dann Rueckfall einbauen" — der Serienweg kannte nur die IMDb-Kennung. Gemessen
        //      am 30.11.2026 an Breaking Bad (TMDb 1396): der TMDb-Weg liefert dieselben 8 Kandidaten
        //      wie der IMDb-Weg, alle S01E01 (die Quelle selbst filtert die Folge nicht mit).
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
            "SR-21: ohne IMDb-Kennung fragt der Serienweg die TMDb-Nummer der Serie, bevor er auf den Namen faellt");
        Check(osQuelle.Contains("if (request.IsSeries && (imdb.Length > 0 || tmdb.Length > 0) && request.Season is > 0 && request.Episode is > 0)", StringComparison.Ordinal),
            "SR-21: auch der TMDb-Weg zieht danach die Eltern-Kennung nach");
        Check(osQuelle.Contains("t.Season == request.Season && t.Episode == request.Episode", StringComparison.Ordinal),
            "SR-21: ein Eintrag, der eine andere Folge nennt, faellt heraus (die Quelle filtert Staffel und Folge nicht mit)");

        // -----------------------------------------------------------------------------------------
        // (ah) SR-21: "Wieso haben wir keine hash suche fuer Serien bei os? Ladder: hash, imdb, tmdb,
        //      name?" — der Hash stand nur im Film-Zweig. Jetzt fragt ihn jede Medienart zuerst.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(ah) Der Datei-Hash im Serienweg (SR-21)");

        int zweig = osQuelle.IndexOf("if (request.IsSeries)", StringComparison.Ordinal);
        int zweigEnde = osQuelle.IndexOf("        }\n        else\n        {", zweig, StringComparison.Ordinal);
        string serie = zweig >= 0 && zweigEnde > zweig
            ? osQuelle.Substring(zweig, zweigEnde - zweig)
            : string.Empty;
        Check(serie.Contains("if (hash is not null)", StringComparison.Ordinal)
              && serie.Contains("new OsQuery(OsSearchBy.MovieHash, hash, Languages: sprachen)", StringComparison.Ordinal),
            "SR-21: der Serienweg fragt den Datei-Hash");
        int hashStelle = serie.IndexOf("OsSearchBy.MovieHash", StringComparison.Ordinal);
        int imdbStelle = serie.IndexOf("OsSearchBy.Imdb", StringComparison.Ordinal);
        int tmdbStelle = serie.IndexOf("OsSearchBy.Tmdb", StringComparison.Ordinal);
        int nameStelle = serie.IndexOf("OsSearchBy.Name", StringComparison.Ordinal);
        Check(hashStelle >= 0 && hashStelle < imdbStelle && imdbStelle < tmdbStelle && tmdbStelle < nameStelle,
            "SR-21: die Leiter im Serienweg lautet Hash, IMDb, TMDb, Name — in dieser Reihenfolge");

        // -----------------------------------------------------------------------------------------
        // (ai) SR-21: "Download mark fuer os bitte auch pruefen" — die Zuordnung Herkunft -> Quellzeile
        //      fiel fuer alles Unbekannte auf SubDL zurueck. Hier mit ECHTEN Aufrufen geprueft.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(ai) Die Abruf-Marke der vierten Quelle (SR-21)");

        Check(Jellyfin.Plugin.SubScribe.Data.SourceStore.SourceNameOf("os") == "os",
            "SR-21: eine Herkunft 'os' bleibt 'os' (vorher wurde daraus 'subdl')");
        Check(Jellyfin.Plugin.SubScribe.Data.SourceStore.SourceNameOf("opensubtitles") == "os",
            "SR-21: auch die ausgeschriebene Herkunft gehoert zur vierten Quelle");
        Check(Jellyfin.Plugin.SubScribe.Data.SourceStore.SourceNameOf("subdl") == "subdl"
              && Jellyfin.Plugin.SubScribe.Data.SourceStore.SourceNameOf("tvsubtitles") == "tvsubtitles"
              && Jellyfin.Plugin.SubScribe.Data.SourceStore.SourceNameOf("moviesubtitles") == "moviesubtitles",
            "SR-21: die drei Altquellen bleiben, was sie sind");
        Check(Jellyfin.Plugin.SubScribe.Data.SourceStore.SourceNameOf("tvsubtitles.net") == "tvsubtitles"
              && Jellyfin.Plugin.SubScribe.Data.SourceStore.SourceNameOf("moviesubtitles.org") == "moviesubtitles",
            "SR-21: die alten Textformen werden weiter erkannt");
        Check(registryDatei.Contains("string? osDownloadId = null)") || File.ReadAllText(Path.Combine(plugin, "Registry", "ContentHashRegistry.cs")).Contains("osDownloadId", StringComparison.Ordinal),
            "SR-21: der Abruf schreibt die Kennung der vierten Quelle in ihr eigenes Feld");

        // -----------------------------------------------------------------------------------------
        // (aj) SR-21: "Login Ampel nicht cachen. Nicht fuer subdl nicht fuer os." — die Ampel fragt,
        //      sie erbt keine Sitzung.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(aj) Die Login-Ampel cacht nicht (SR-21)");

        string osStatusDatei = File.ReadAllText(Path.Combine(plugin, "Sources", "Os", "OsStatus.cs"));
        string osClientDatei = File.ReadAllText(Path.Combine(plugin, "Api", "OpenSubtitlesClient.cs"));
        string subdlStatusDatei = File.ReadAllText(Path.Combine(plugin, "Sources", "Subdl", "SubdlStatus.cs"));
        Check(osStatusDatei.Contains("AccountAsync(ct, freshSignIn: true)", StringComparison.Ordinal),
            "SR-21: die vierte Quelle meldet sich bei jeder Pruefung wirklich an (kein gemerktes Merkzeichen)");
        Check(osClientDatei.Contains("AccountAsync(CancellationToken ct, bool freshSignIn = false)", StringComparison.Ordinal)
              && osClientDatei.Contains("SignInAsync(force: freshSignIn, ct)", StringComparison.Ordinal),
            "SR-21: der Weg ohne Cache ist der Anmeldeweg selbst (force statt gemerkter Sitzung)");
        Check(subdlStatusDatei.Contains("await _client.LoginAsync(ct)", StringComparison.Ordinal),
            "SR-21: subdl.com fragt ohnehin bei jeder Pruefung an — der Login steht dort nicht hinter einem Cache");
        Check(!osStatusDatei.Contains("freshSignIn: false", StringComparison.Ordinal),
            "SR-21: keine Stelle der Ampel nimmt die gemerkte Sitzung");

        // -----------------------------------------------------------------------------------------
        // (ak) SR-41: "per minute abwarten plus 0.1 bis 0.25 Sekunden... Ist ne sonderlocke fuer
        //      subsource" — die drei Fenster mit ECHTEN Aufrufen der Rechnung geprueft.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("(ak) Die drei Fenster der Sonderlocke (SR-41)");

        var b = typeof(Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceBackoff);
        var offsetFor = b.GetMethod("OffsetFor", new[] { typeof(int), typeof(double) })!;
        var windowOf = b.GetMethod("WindowOf", new[] { typeof(string) })!;
        TimeSpan Z(int fenster, double w) => (TimeSpan)offsetFor.Invoke(null, new object[] { fenster, w })!;

        // SR-24 (Betreiberansage 30.11.2026): "Minutenlimit aussitzen aber plus 2 plus 5 Sekunden jitter
        // dann" — die Zugabe der Minute ist von 0,1-0,25 s auf 2-5 s gewachsen; Stunden- und Tagesfenster
        // werden NICHT mehr ausgesessen (die Quelle pausiert fuer den Rest des Laufs).
        // Betreiberansage 01.12.2026: „Minute quota exceeded: wait until reset plus 3 plus 5 seconds".
        Check(Z(60, 0.0) == TimeSpan.FromSeconds(3) && Z(60, 0.999999) >= TimeSpan.FromSeconds(4.9) && Z(60, 0.999999) <= TimeSpan.FromSeconds(5),
            "SR-24: Minutenfenster — Zugabe 3 bis 5 s",
            Z(60, 0.0).TotalSeconds + " .. " + Z(60, 0.999999).TotalSeconds);
        Check(Z(3600, 0.0) == TimeSpan.Zero && Z(3600, 0.999999) == TimeSpan.Zero
              && Z(86400, 0.0) == TimeSpan.Zero && Z(0, 0.0) == TimeSpan.Zero && Z(12345, 0.0) == TimeSpan.Zero,
            "SR-24: Stunden- und Tagesfenster tragen keine Zugabe mehr — sie werden nicht ausgesessen");
        Check((int)windowOf.Invoke(null, new object?[] { null })! == 86400
              && (int)windowOf.Invoke(null, new object?[] { "60" })! == 60
              && (int)windowOf.Invoke(null, new object?[] { "unsinn" })! == 86400,
            "SR-41: das Fenster kommt aus x-ratelimit-window; fehlt es, gilt der Tag");
        Check(System.IO.File.Exists(Path.Combine(plugin, "Sources", "Subsource", "SubsourceBackoff.cs")),
            "SR-41: die Sonderlocke steht in ihrer eigenen Datei bei der fuenften Quelle");

        // SR-29 (Betreiberansage 30.11.2026: „Subsource noch im manifest und in readme.md verankern").
        string manifestText = File.ReadAllText(Path.Combine(root, "manifest.json"));
        Check(manifestText.Contains("subsource.net", StringComparison.Ordinal),
            "SR-29: der Katalog-Ueberblick in manifest.json nennt die fuenfte Quelle");
        string readmeText = File.ReadAllText(Path.Combine(root, "README.md"));
        Check(readmeText.Contains("subsource.net key", StringComparison.Ordinal)
              && readmeText.Contains("Free API key after registration at subsource.net.", StringComparison.Ordinal),
            "SR-29: die README fuehrt den Schluessel der fuenften Quelle als eigenen Schritt");

        // SR-40 (Betreiberansage 30.11.2026: „Und bitte prüfen das auch für ss die download marks geschrieben
        // werden"): WriteTrackMark steigt aus, wenn Zeitpunkt, Abruf- und Abgabe-Kennung alle leer sind — die
        // fuenfte Quelle hatte keine der drei und schrieb deshalb NICHTS. Jetzt traegt sie ihre Kennung.
        string registryText = File.ReadAllText(Path.Combine(plugin, "Registry", "ContentHashRegistry.cs"));
        int ssMarken = System.Text.RegularExpressions.Regex.Matches(
            registryText, @"WriteTrackMark\([^;]*SourceStore\.Subsource").Count;
        Check(ssMarken >= 2,
            "SR-40: beide Zweige (Einbettung und Seitenwagen) schreiben die Marke der fuenften Quelle",
            ssMarken + " Stelle(n)");

        var markSidecar = typeof(Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry)
            .GetMethod("MarkSidecar")!;
        var markEmbed = typeof(Jellyfin.Plugin.SubScribe.Registry.ContentHashRegistry)
            .GetMethod("MarkEmbed")!;
        Check(markSidecar.GetParameters().Any(z => z.Name == "ssDownloadId")
              && markEmbed.GetParameters().Any(z => z.Name == "ssDownloadId"),
            "SR-40: MarkSidecar und MarkEmbed nehmen die Abruf-Kennung der fuenften Quelle an");

        var pipelineText = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        int durchgereicht = System.Text.RegularExpressions.Regex.Matches(pipelineText, @"ssDownloadId: herkunft").Count;
        Check(durchgereicht >= 4
              && pipelineText.Contains("Data.SourceStore.Subsource", StringComparison.Ordinal),
            "SR-40: der Ablauf reicht die Kennung an allen vier Marken-Stellen durch und die Herkunft kennt die Quelle",
            durchgereicht + " Stelle(n)");

        var wirdAusgesessen = b.GetMethod("WirdAusgesessen", new[] { typeof(int) })!;
        bool A(int fenster) => (bool)wirdAusgesessen.Invoke(null, new object[] { fenster })!;
        Check(A(60) && !A(3600) && !A(86400),
            "SR-24: nur das Minutenfenster wird ausgesessen — Stunde und Tag pausieren die Quelle");

        Check(Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceEngine.Seat.CanQuota,
            "SR-24: die fuenfte Quelle fuehrt ein lesbares Kontingent (CanQuota) — der Lauf fragt sie vor dem Aufruf");

        var clientTyp = typeof(Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceClient);

        // Betreiberansage 01.12.2026: „Subsource hourly quota exceeded: does not participate in run, no
        // recovery fire." — für das Stunden-Budget gibt es keine Zugabe mehr, und ein Feuer stellt nur
        // das TAGES-Budget: Frist plus 30 bis 300 Minuten, spätestens das spätere bleibt stehen.
        var stundenZugabe898 = b.GetMethod("HourRecoveryOffset", new[] { typeof(double) });
        bool StundenZugabePasst898 = stundenZugabe898 is not null
            && Enumerable.Range(0, 200).All(i =>
            {
                var zug = (TimeSpan)stundenZugabe898.Invoke(null, new object[] { i / 200d })!;
                // Betreiberanweisung 04.12.2026: „Ins Stunden limit um 14:38 gelaufen -> recovery um 16:05
                // bis 16:35" — also 5 Minuten fest und bis zu 30 Minuten Jitter darauf (5..35).
                return zug >= TimeSpan.FromMinutes(5) && zug <= TimeSpan.FromMinutes(35);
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
            "SR-24: die Stunde traegt 5 Minuten plus bis zu 30 Minuten Jitter (5..35) und ankert auf der UEBERNAECHSTEN vollen Stunde");
        var tagesZugabe = b.GetMethod("DayRecoveryOffset", new[] { typeof(double) })!;
        TimeSpan T(double w) => (TimeSpan)tagesZugabe.Invoke(null, new object[] { w })!;
        // SR-24: die fuenfte Quelle hat ein eigenes Fenster (15..45 min), die anderen bleiben bei 30..300.
        Check(T(0.0) == TimeSpan.FromMinutes(15) && T(0.999999) >= TimeSpan.FromMinutes(44) && T(0.999999) <= TimeSpan.FromMinutes(45),
            "SR-24: das Feuer der fuenften Quelle nach einem erschoepften TAGES-Budget traegt 15 bis 45 Minuten Zugabe",
            T(0.0).TotalMinutes + " .. " + T(0.999999).TotalMinutes);

        var feuerMethode = b.GetMethod("DayFireAt")!;
        var uhrFester = TimeProvider.System;
        var feuer = (DateTime)feuerMethode.Invoke(null, new object[] { uhrFester, 0.0 })!;
        var mitternacht = uhrFester.GetUtcNow().UtcDateTime.Date.AddDays(1);
        Check(feuer.Date == mitternacht && feuer >= mitternacht.AddMinutes(15) && feuer <= mitternacht.AddMinutes(45),
            "SR-24: das Tages-Feuer der fuenften Quelle steht auf der naechsten UTC-Mitternacht plus 15..45 min",
            feuer.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) + " UTC");

        bool hatTopf = clientTyp.GetNestedType("SubsourceQuota") is not null
                       && clientTyp.GetMethod("CountersAsync") is not null;
        Check(hatTopf,
            "SR-24: der Client liest die beiden grossen Toepfe (x-ratelimit-remaining-hour/-day) in einem eigenen Aufruf");

        // SR-24 (Betreiberanweisung 04.12.2026: „Und pause ist verkehrt. Ich will ein Recovery fire, wie
        // fuer das tageslimit auch"): kein eigener Stunden-Sonderweg mehr. Die leere Stunde meldet
        // „Spent" und laeuft durch dieselbe Stelle wie das Tageslimit; der Pausen-Zweig bleibt fuer eine
        // Quelle, die von sich aus pausiert, und stellt kein Feuer.
        string pipeline835 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        int stundenZweig = pipeline835.IndexOf("if (read == QuotaRead.Paused)", StringComparison.Ordinal);
        string stundenBlock = stundenZweig >= 0 ? pipeline835.Substring(stundenZweig, 900) : string.Empty;
        Check(stundenBlock.Length > 0
              && stundenBlock.Contains("MerkeQuelleTot(quelle, sofort: true)", StringComparison.Ordinal)
              && !stundenBlock.Contains("ScheduleRecoveryFire", StringComparison.Ordinal),
            "SR-24: der Pausen-Zweig nimmt die Quelle aus dem Lauf und stellt selbst kein Feuer");

        // SR-24 (Betreiberanweisung 04.12.2026): die Zugabe wird nicht mehr an der Aufrufstelle gewuerfelt,
        // sondern in der Sammelstelle aus dem FENSTER der Auskunft geroutet — „hour" ins eigene Stundenfeuer,
        // alles andere in die Tages-Abstimmung. Beide Aufrufstellen (Suche und Abruf) gehen diesen Weg.
        Check(pipeline835.Contains("ScheduleQuotaRecoveryFire(", StringComparison.Ordinal)
              && pipeline835.Contains("antwort.Window,", StringComparison.Ordinal)
              && pipeline835.Contains("abrufKontingent.Window,", StringComparison.Ordinal),
            "SR-24/SR-24: das Fenster der Auskunft entscheidet den Feuertopf — Stunde ins eigene Stundenfeuer, Tag in die Abstimmung");

        // ---- SR-23 (Betreiberanweisung 01.12.2026: „Wie reagiert mst denn generell auf not found, error,
        // not available. Dementsprechend den Status anpassen"): drei Faelle, drei Reaktionen.
        Check(pipeline835.Contains("private const int FehlschlaegeBisAusfall", StringComparison.Ordinal)
              && pipeline835.Contains("FehlschlaegeBisAusfall = 3", StringComparison.Ordinal),
            "SR-23: ein Server-Fehler kostet einen von drei Streichen, nicht den ganzen Lauf");

        Check(pipeline835.Contains("grund.Kind is Sources.SourceFault.RateLimited or Sources.SourceFault.AuthFailed", StringComparison.Ordinal),
            "SR-23: stumm (Bremse, abgelehnter Schluessel) wirft die Quelle weiterhin sofort aus dem Lauf");
        int fehlerZweig = pipeline835.IndexOf("int striche = Strich(name);", StringComparison.Ordinal);
        string fehlerBlock = fehlerZweig >= 0
            ? pipeline835.Substring(Math.Max(0, fehlerZweig - 400), Math.Min(1000, pipeline835.Length - Math.Max(0, fehlerZweig - 400)))
            : string.Empty;
        Check(fehlerBlock.Length > 0
              && fehlerBlock.Contains("if (answer.Fault is { Kind: Sources.SourceFault.Transient }", StringComparison.Ordinal)
              && fehlerBlock.Contains("if (striche >= FehlschlaegeBisAusfall)", StringComparison.Ordinal),
            "SR-23: der Streich-Zweig prueft nach drei Fehlschlaegen das Aus fuer die Quelle");

        string msub = File.ReadAllText(Path.Combine(plugin, "Sources", "Msub", "MsubEngine.cs"));
        Check(msub.Contains("public static string? LetzteAntwort", StringComparison.Ordinal)
              && msub.Contains("_letzteAntwort = \"films only\";", StringComparison.Ordinal)
              && msub.Contains("_letzteAntwort = Kurz(ex.Message);", StringComparison.Ordinal),
            "SR-23: mst merkt seine letzte Antwort (films only, Fehler, sonst nichts)");

        string reach = File.ReadAllText(Path.Combine(plugin, "Sources", "ReachabilityStatus.cs"));
        Check(reach.Contains("private string MitZusatz(string meldung)", StringComparison.Ordinal)
              && reach.Contains("meldung + \" · \" + zusatz", StringComparison.Ordinal),
            "SR-23: die Statuszeile nennt Erreichbarkeit und die letzte Antwort der Quelle");

        string registry871 = File.ReadAllText(Path.Combine(plugin, "Sources", "SourceRegistry.cs"));
        Check(registry871.Contains("zusatz: () => Msub.MsubEngine.LetzteAntwort", StringComparison.Ordinal),
            "SR-23: mst reicht seinen Zusatz an die Statuszeile durch (die anderen Quellen haben keinen)");

        // ---- SR-23 (Betreiberansage 01.12.2026: „Quota ist erschöpft wieso steht das da nicht
        // 1800/1800"): die Zaehler stehen in JEDER Antwort der fuenften Quelle, auch in einer 429.
        // Gelesen wird deshalb VOR jeder Statuspruefung, und eine wirklich unlesbare Antwort behaelt
        // ihre Zeile (KeepsQuota) statt mit dem Balken zu verschwinden.
        string subsourceStatus = File.ReadAllText(Path.Combine(plugin, "Sources", "Subsource", "SubsourceStatus.cs"));
        Check(!subsourceStatus.Contains("if (topf.Status is < 200 or >= 300)", StringComparison.Ordinal),
            "SR-23: kein Statusfilter mehr vor dem Lesen der Toepfe — eine 429 nennt ihre Zahlen");

        int zaehlerZweig = subsourceStatus.IndexOf("if (topf.HourRemaining is null && topf.DayRemaining is null)", StringComparison.Ordinal);
        string zaehlerBlock = zaehlerZweig >= 0 ? subsourceStatus.Substring(zaehlerZweig, 700) : string.Empty;
        Check(zaehlerBlock.Length > 0
              && zaehlerBlock.Contains("SourceQuotaState.Unreadable", StringComparison.Ordinal)
              && zaehlerBlock.Contains("KeepsQuota = true", StringComparison.Ordinal)
              && zaehlerBlock.Contains("no hour or day counter in this answer", StringComparison.Ordinal),
            "SR-23: nur eine Antwort ohne Topf ist unlesbar — und sie behaelt ihre Zeile");

        string subsourceClient = File.ReadAllText(Path.Combine(plugin, "Sources", "Subsource", "SubsourceClient.cs"));
        Check(subsourceClient.Contains("Zahl(Header(response, \"x-ratelimit-remaining-hour\"))", StringComparison.Ordinal)
              && subsourceClient.Contains("Zahl(Header(response, \"x-ratelimit-remaining-day\"))", StringComparison.Ordinal)
              && subsourceClient.Contains("Zahl(Header(response, \"x-ratelimit-limit-hour\"))", StringComparison.Ordinal)
              && subsourceClient.Contains("Zahl(Header(response, \"x-ratelimit-limit-day\"))", StringComparison.Ordinal),
            "SR-23: Rest und Grenze beider grossen Toepfe werden unabhaengig vom Statuscode gelesen");

        int pausiert = pipeline835.IndexOf("if (read == QuotaRead.Paused)", StringComparison.Ordinal);
        string pausiertBlock = pausiert >= 0 ? pipeline835.Substring(pausiert, 900) : string.Empty;
        Check(pausiertBlock.Contains("MerkeQuelleTot(quelle, sofort: true)", StringComparison.Ordinal)
              && pausiertBlock.Contains("reports itself paused", StringComparison.Ordinal),
            "SR-23: eine gemeldete Pause nimmt die Quelle aus dem Lauf statt 429 um 429 zu kassieren");

        int pausiertZweig = subsourceStatus.IndexOf("if (topf.HourRemaining is 0 && topf.DayRemaining is not 0)", StringComparison.Ordinal);
        string pausiertQuelle = pausiertZweig >= 0 ? subsourceStatus.Substring(pausiertZweig, 2800) : string.Empty;
        Check(pausiertQuelle.Contains("Limit: (forDownload ? topf.DayLimit : topf.HourLimit) ?? 0", StringComparison.Ordinal)
              && pausiertQuelle.Contains("Remaining: (forDownload ? topf.DayRemaining : topf.HourRemaining) ?? 0", StringComparison.Ordinal)
              && subsourceStatus.Contains("Limit: forDownload ? (topf.DayLimit ?? 0) : (topf.HourLimit ?? 0)", StringComparison.Ordinal),
            "SR-23: Zahl und Grenze kommen auch im Stunden- und im Spent-Zweig aus dem Topf der angefragten Richtung");

        // ---- SR-23 (Betreiberanweisung 01.12.2026: „Die ladder soll auch für hi durchlaufen werden"):
        // die Varianten fehlen wie eine regulaere Sprache, also geht die Leiter auch fuer sie durch —
        // je Quelle ein eigener Durchgang mit hi=1.
        Check(pipeline835.Contains("var frageListe = new List<(string Lang, bool Variante)>()", StringComparison.Ordinal)
              && pipeline835.Contains("foreach (string l in missing) { frageListe.Add((l, false)); }", StringComparison.Ordinal)
              && pipeline835.Contains("foreach (string l in variantMissing) { frageListe.Add((l, true)); }", StringComparison.Ordinal),
            "SR-23: die Leiter fragt je Quelle die fehlenden Sprachen UND die fehlenden Varianten");

        Check(pipeline835.Contains("if (_config.DownloadHearingImpaired)", StringComparison.Ordinal),
            "SR-23: der Varianten-Durchgang folgt dem HI-Schalter der Einstellungen");

        Check(pipeline835.Contains("hearingImpaired: variante ? true : null", StringComparison.Ordinal),
            "SR-23: im Varianten-Durchgang fragt die Zusatzquelle ihren HI-Pool (hi=1)");

        Check(pipeline835.Contains("hiZiel.AddRange(regulaer);", StringComparison.Ordinal)
              && pipeline835.Contains("return new List<SubtitleCandidate>();", StringComparison.Ordinal),
            "SR-23: was der HI-Pool liefert, landet im Varianten-Korb der Quelle, nicht in der regulaeren Liste");

        Check(pipeline835.Contains("bool nurVarianten = false;", StringComparison.Ordinal)
              && pipeline835.Contains("if (!_config.DownloadHearingImpaired || variantMissing.Count == 0)", StringComparison.Ordinal)
              && pipeline835.Contains("nurVarianten = true;", StringComparison.Ordinal),
            "SR-23: eine Zusatzquelle wird auch dann gefragt, wenn NUR die Variante fehlt — sonst faellt die Leiter aus");

        // ---- SR-25 (Betreiber-Anweisung 01.12.2026: „nur tvst und mst banner entfernen.
        // Vielleicht nicht ganz so scharfe Kriterien", „Log zeile ist ok"): die Bannerzeile der
        // beiden Sammelseiten wird allein am Gastgeber-Namen erkannt und VOR den Toren entfernt.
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
            "SR-25: beide Sammelseiten werden am Gastgeber erkannt (tvst und mst)");
        Check(!Jellyfin.Plugin.SubScribe.Qa.QaGates.IsBannerCue("-=bbs.example.com=- Proudly Presents")
              && !Jellyfin.Plugin.SubScribe.Qa.QaGates.IsBannerCue("Teenagers here in the middle"),
            "SR-25: fremde Werbung und Dialog bleiben unberuehrt");

        var (ohneBanner, entfernt877) = Jellyfin.Plugin.SubScribe.Qa.QaGates.StripBanners(srtMitBannern);
        Check(entfernt877 == 1 && !ohneBanner.Contains("www.tvsubtitles.net", StringComparison.Ordinal),
            "SR-25: genau die Sammelseiten-Bannerzeile faellt weg");
        Check(ohneBanner.Contains("-=bbs.example.com=-", StringComparison.Ordinal)
              && ohneBanner.Contains("00:20:46,070", StringComparison.Ordinal),
            "SR-25: die fremde Werbung und der Dialog stehen danach unveraendert da");
        Check(ohneBanner.StartsWith("1\n", StringComparison.Ordinal)
              && !ohneBanner.Contains("\n5\n", StringComparison.Ordinal),
            "SR-25: nach dem Entfernen sind die Cues neu durchnummeriert (1..4)");

        var stats877 = Jellyfin.Plugin.SubScribe.Qa.QaGates.ParseSrt(srtMitBannern);
        Check(stats877 != null && stats877.CueCount == 4 && stats877.Monotonic,
            "SR-25: die Bannerzeile ist mit ihrer krummen Zeitzeile fuer das Tor ohnehin unsichtbar");

        // SR-25 (Betreiber-Anweisung 02.12.2026: „Dann bau so wie geplant"): Korrektur und
        // Bannerbereinigung liegen an EINER Stelle — `PrepareFetchedBytes`, aufgerufen am Eingang
        // der Tore (per `ref`, damit das Tor die Bytes beurteilt, die geschrieben werden) und im
        // HI-Zweig. Die vier alten Aufrufstellen sind verschwunden.
        Check(pipeline835.Contains("private byte[]? PrepareFetchedBytes(", StringComparison.Ordinal)
              && pipeline835.Split("= PrepareFetchedBytes(").Length - 1 == 2,
            "SR-25: Korrektur und Bannerbereinigung sitzen an einer Stelle (Tor-Eingang, HI-Zweig)");
        Check(!pipeline835.Contains("StripSiteBanner", StringComparison.Ordinal)
              && pipeline835.Contains("Bannerzeile(n) der Sammelseite entfernt", StringComparison.Ordinal),
            "SR-25: die vier alten Aufrufstellen sind weg, die Log-Zeile je Datei bleibt");

        // SR-25 (Betreiber-Anweisung 02.12.2026: „Bannerzeilen unter expert gui download aus der
        // gui editierbar", „Einlesen nur beim start"): die Liste ist eine Einstellung, in der GUI
        // unter Expert → Download editierbar, und wird einmal beim Start gelesen.
        string config883 = File.ReadAllText(Path.Combine(plugin, "Configuration", "PluginConfiguration.cs"));
        string gui883 = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));
        Check(config883.Contains("public string DownloadBannerPatterns { get; set; }", StringComparison.Ordinal)
              && config883.Contains("string.Join(\"\\n\", Qa.QaGates.DefaultBannerHosts)", StringComparison.Ordinal),
            "SR-25: die Banner-Muster sind eine Einstellung, Vorgabe sind die vier Gastgeber");
        Check(gui883.Contains("id=\"DownloadBannerPatterns\"", StringComparison.Ordinal)
              && gui883.Contains("config.DownloadBannerPatterns", StringComparison.Ordinal)
              && Jellyfin.Plugin.SubScribe.Qa.QaGates.DefaultBannerHosts.SequenceEqual(
                  new[] { "tvsubtitles.net", "moviesubtitles.org", "addic7ed.com", @"f2m\.top" }),
            "SR-25: das Feld steht in der GUI (Expert → Download) und die Vorgabe nennt die vier Gastgeber");

        // SR-25 (Betreiber-Anweisung 02.12.2026: „Addicte7ed.com bitte ebenfalls zusammen mit mst und
        // tvst bannern entfernen"): gemessen 02.12.2026 an 31 Dateien von opensubtitles.com — genau
        // eine trug `Se7enOfNin9 for addic7ed.com` (The Hunting Party S02E06). Die Zeile faellt jetzt
        // mit weg, der Dialog daneben bleibt.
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
            "SR-25: auch die Gutschriftzeile von addic7ed.com faellt weg, der Dialog bleibt");

        // SR-25 (Betreiber-Anweisung 08.12.2026: „Dann f2m in die bannerliste aufnehmen"): am Korpus von
        // subf2m.co gemessen — 4 von 329 Dateien trugen `<font color=#ff0000>[ wWw.F2M.Top ]</font>`.
        // Die Zeile steht VOLLSTAENDIG in Markup: die Bereinigung nimmt das `[…]` mit weg, danach bleibt
        // Leerraum. Ein Muster, das nur am bereinigten Text greift, waere ein toter Eintrag — die Probe
        // unten ist deshalb die echte Zeile, nicht ihr Gastgebername allein.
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
            "SR-25: die f2m.top-Bannerzeile faellt weg, der Dialog bleibt",
            "entfernt=" + entfernt934);
        Check(!Jellyfin.Plugin.SubScribe.Qa.QaGates.IsBannerCue("We bury what we find"),
            "SR-25: eine Dialogzeile ist kein Banner");

        // SR-26 (Betreiberanweisung 02.12.2026: „ich will das das plugin resourceneffizent
        // arbeitet. ohne GB an RAM"): ein Lauf nennt seine Kosten selbst — Allokation, lebender
        // Heap, Arbeitssatz. Bis dahin war „das Plugin braucht 1 GB" eine Vermutung aus dem
        // Prozessspeicher, in dem Jellyfins Scans mitzaehlen; die drei Zahlen trennen „teuer"
        // (Allokation je Lauf) von „haelt Speicher" (Heap, Arbeitssatz).
        Check(pipeline835.Split("GC.GetTotalAllocatedBytes(precise: true)").Length - 1 >= 2,
            "SR-26: die Allokation wird am Lauf-Anfang und am Lauf-Ende gelesen, nicht geschaetzt");
        Check(pipeline835.Contains("memory: one run allocated", StringComparison.Ordinal)
              && pipeline835.Contains("MB/item", StringComparison.Ordinal),
            "SR-26: die Zeile nennt die Allokation des Laufs und rechnet sie auf das Item um");
        Check(pipeline835.Contains("GC.GetTotalMemory(forceFullCollection: false)", StringComparison.Ordinal)
              && pipeline835.Contains("WorkingSet64", StringComparison.Ordinal),
            "SR-26: neben der Allokation stehen lebender Heap und Arbeitssatz des Prozesses");

        int memoryIdx = pipeline835.IndexOf("memory: one run allocated", StringComparison.Ordinal);
        string memoryUmfeld = memoryIdx > 200 ? pipeline835.Substring(memoryIdx - 200, 200) : string.Empty;
        Check(memoryUmfeld.Contains("LogUtil.Debug(", StringComparison.Ordinal),
            "SR-26: die Zeile steht auf Debug und erscheint damit nur im Debug-Modus");

        // ---- RS-22_T / SR-28 (Betreiberanweisung 03.12.2026: „Ja aber in eine eigene datenbank.
        // Vorhaltezeit 65 tage egal ob erledigt oder nicht. Was gemeldet wurde wird als erledigt
        // markiert." + „Nach 65 tagen raus. Database in den database reset und refresh mit
        // aufnehmen"): Meldeaufträge liegen in einer eigenen Datei, überleben den Lauf und werden
        // erst nach der Annahme der Quelle als erledigt markiert.
        string meldeStore = File.ReadAllText(Path.Combine(plugin, "Data", "ReportStore.cs"));
        string meldeReset = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeReset.cs"));
        string meldeRefresh = File.ReadAllText(Path.Combine(plugin, "ScheduledTasks", "ScribeDatabaseRefreshTask.cs"));
        string meldeRegistrator = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "PluginServiceRegistrator.cs"));

        Check(meldeStore.Contains("sub-scribe-reports.sqlite", StringComparison.Ordinal)
              && meldeStore.Contains("CREATE TABLE IF NOT EXISTS report_job", StringComparison.Ordinal),
            "SR-28: die Meldeauftraege liegen in einer EIGENEN Datei mit eigenem Schema");
        Check(meldeStore.Contains("RetentionDays = 65", StringComparison.Ordinal)
              && meldeStore.Contains("DELETE FROM report_job WHERE expires_at <= $now", StringComparison.Ordinal),
            "SR-28: Vorhaltezeit 65 Tage fuer jeden Zustand, Aufraeumen ueber expires_at");
        Check(meldeStore.Contains("dedupe_key", StringComparison.Ordinal)
              && meldeStore.Contains("member", StringComparison.Ordinal)
              && meldeStore.Contains("CHECK (category IN ('not_a_subtitle','other','wrong_release_info'))", StringComparison.Ordinal),
            "SR-28: ein Finding je Datei — Schluessel mit Mitgliedsname, nur die drei definierten Kategorien");
        Check(meldeStore.Contains("StateDone = \"done\"", StringComparison.Ordinal)
              && meldeStore.Contains("reported_at = $at", StringComparison.Ordinal),
            "SR-28: erledigt wird eine Meldung erst mit reported_at, also nach der Annahme der Quelle");
        Check(!pipeline835.Contains("_pendingReports", StringComparison.Ordinal)
              && pipeline835.Contains("private readonly Data.ReportStore _reports", StringComparison.Ordinal)
              && pipeline835.Contains("IReadOnlyList<Data.ReportJob> faellig = _reports.Due(jetzt)", StringComparison.Ordinal),
            "SR-28: der Flush liest die Auftraege aus der Datenbank, nicht aus einer Feldliste des Laufs");
        Check(pipeline835.Contains("QueueReportForMember(", StringComparison.Ordinal)
              && pipeline835.Contains("QueueReportForMember(cand, lang, mediaPath, item, ersterName, ersterBefund)", StringComparison.Ordinal),
            "SR-28: eine angenommene Schwesterdatei widerruft den Befund zur kaputten Datei nicht");
        Check(pipeline835.Contains("hiDl.Skipped || hiDl.NoRequest", StringComparison.Ordinal),
            "SR-28: der HI-Zweig bucht 'no request made' als Skip, nicht als Reject (SR-41/SR-41)");
        Check(meldeReset.Contains("scope.Equals(\"reports\"", StringComparison.Ordinal)
              && meldeReset.Contains("ClearReportStore()", StringComparison.Ordinal),
            "SR-28: Reset nimmt die Meldedatenbank mit — Scope reports und Scope all");
        Check(meldeRefresh.Contains("PurgeExpired(DateTime.UtcNow)", StringComparison.Ordinal)
              && meldeRefresh.Contains("meldungen.Counts()", StringComparison.Ordinal),
            "SR-28: der Refresh-Task pflegt die Meldedatenbank, auch ohne Download-Lauf");
        Check(meldeRegistrator.Contains("new Data.ReportStore(", StringComparison.Ordinal),
            "SR-28: der Lauf bekommt den Meldebestand als eigene Abhaengigkeit, nicht als Feldliste");
        Check(pipeline835.Contains("private readonly HashSet<string> _duplikateImLauf", StringComparison.Ordinal)
              && pipeline835.Contains("_duplikateImLauf.Add(schluessel);", StringComparison.Ordinal)
              && pipeline835.Contains("MerkeBekanntenInhalt(hi, mediaPath);", StringComparison.Ordinal),
            "SR-28: ein als bekannt verworfenes Duplikat sperrt den Kandidaten fuer den Rest des Laufs (seit UP-41 zusaetzlich 65 Tage)");
        Check(pipeline835.Contains("if (_duplikateImLauf.Contains(KandidatSchluessel(hi)))", StringComparison.Ordinal)
              && pipeline835.Contains("its content was already fetched once in this run (SR-28)", StringComparison.Ordinal),
            "SR-28: die Laufsperre wird VOR dem Abruf geprueft — kein zweiter Request, ein Skip statt Reject");

        // ---- RS-10 (Betreiber-Befund 06.12.2026: „Das recovery fire berücksichtigt das aber
        // anscheinend nicht", danach „Mein Freund. Lies die Aufgabenstellung"): SR-24 lässt vier
        // Tageslimits um das Maximum abstimmen. Gemessen auf prod um 17:27:08: subsource meldete in der
        // SUCHE „Daily request limit reached", die Such-Richtung stand aber auf „hour, 731/1800,
        // Available" — die Wache stieg aus, bevor gevotet wurde. Die Tagesfrist (0/7200, reset
        // 07.12. 08:09 UTC) las nur der Anzeige-Baustein. Im Topf lag allein os (23:59:59 UTC), das
        // Feuer stand auf 01:55 local, sieben Stunden vor dem, was subsource braucht.
        int tagWacheIndex = pipeline835.IndexOf("antwort = await _sources.QuotaAsync(key, forDownload: true, ct)", StringComparison.Ordinal);
        int erschoepftIndex = pipeline835.IndexOf("antwort.State is not Sources.SourceQuotaState.Spent || antwort.ResetAtUtc is not { } frist", StringComparison.Ordinal);
        Check(tagWacheIndex > 0 && erschoepftIndex > tagWacheIndex,
            "RS-10: ist die gefragte Richtung frei, liest die Such-Wache das TAGESfenster derselben Quelle nach — vor der Erschoepft-Pruefung");
        Check(pipeline835.Contains("if (antwort.State is not Sources.SourceQuotaState.Spent)\n        {\n            try\n            {\n                antwort = await _sources.QuotaAsync(key, forDownload: true, ct)", StringComparison.Ordinal),
            "RS-10: die Nachlese haengt an genau der Bedingung, die den Ausstieg bisher verursachte");
        Check(pipeline835.Contains("ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleQuotaRecoveryFire(\n            upload: false,\n            frist.UtcDateTime,\n            antwort.Window,", StringComparison.Ordinal),
            "RS-10: gevotet wird mit dem FENSTER der Auskunft — die Tagesfrist landet damit im Tages-Topf");
        var ssTagesfrist = new DateTime(2026, 12, 7, 8, 9, 54, DateTimeKind.Utc);
        var osTagesfrist = new DateTime(2026, 12, 6, 23, 59, 59, DateTimeKind.Utc);
        Check(Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.LaterFire(osTagesfrist, ssTagesfrist) == ssTagesfrist
              && Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.LaterFire(ssTagesfrist, osTagesfrist) == ssTagesfrist,
            "RS-10: mit den gemessenen Fristen gewinnt subsource (07.12. 08:09 UTC) gegen os (06.12. 23:59 UTC) — beide Reihenfolgen");

        // ---- RS-06 (Betreiber-Anweisung 06.12.2026: „Ok. 3 strikes"): Nicht-Antwort kostet einen von
        // drei Streichen, sofort aus dem Lauf nimmt nur eine Quelle, die SELBST sagt, dass sie nicht mehr
        // kann. Gemessen im Lauf 17:12–18:40 auf prod: tvsubtitles.net (2 Fehler bei 469 Aufrufen) und
        // moviesubtitles.org (0 Fehler bei 33 Aufrufen) fielen nach je EINER Nicht-Antwort für den ganzen
        // Lauf aus — beide ohne Tageskontingent; danach endete der Lauf bei 679 von 1478 Titeln mit
        // „no download source is left".
        Check(pipeline835.Contains("private void MerkeQuelleTot(string key, bool sofort = false)", StringComparison.Ordinal)
              && pipeline835.Contains("strike {Strike} of {Limit}, the source keeps its place (RS-06)", StringComparison.Ordinal),
            "RS-06: die Nicht-Antwort kostet einen von drei Streichen, die Quelle behaelt ihren Platz");
        int ladder927 = pipeline835.IndexOf("if (striche < FehlschlaegeBisAusfall)", StringComparison.Ordinal);
        int tot927 = pipeline835.IndexOf("_quellenTot.Add(key)", StringComparison.Ordinal);
        Check(ladder927 > 0 && tot927 > ladder927,
            "RS-06/: erst die Leiter (Strich 1, 2), dann am dritten Strich das Aus fuer den Lauf — ohne Zwangspause");
        Check(pipeline835.Contains("MerkeQuelleTot(quelle, sofort: true);", StringComparison.Ordinal),
            "RS-06: ein aufgebrauchtes Kontingent und eine selbst gemeldete Pause bleiben beim sofortigen Aus (SR-28/SR-24)");
        Check(pipeline835.Contains("sofort: grund.Kind is Sources.SourceFault.AuthFailed || kontingentBestaetigt", StringComparison.Ordinal),
            "RS-06: in der Suche nimmt nur ein abgelehnter Schluessel oder ein BESTAETIGT aufgebrauchtes Kontingent die Quelle sofort heraus");
        // Anchor on CODE: the guard that asks „confirmed spent?" and the `return false` behind it, both
        // INSIDE BewacheSuchKontingentAsync and both BEFORE the recovery vote.
        int wache927 = pipeline835.IndexOf("private async Task<bool> BewacheSuchKontingentAsync", StringComparison.Ordinal);
        int bestaetigt927 = pipeline835.IndexOf("if (antwort.State is not Sources.SourceQuotaState.Spent || antwort.ResetAtUtc is not { } frist)", StringComparison.Ordinal);
        int feuer927 = pipeline835.IndexOf("ScheduledTasks.ScribeSchedulerCoordinator.Instance?.ScheduleQuotaRecoveryFire(", wache927, StringComparison.Ordinal);
        Check(wache927 > 0 && bestaetigt927 > wache927 && feuer927 > bestaetigt927
              && pipeline835[bestaetigt927..feuer927].Contains("return false;", StringComparison.Ordinal),
            "RS-06: die Wache sagt jetzt, ob das Kontingent bestaetigt aufgebraucht ist — sonst faellt die Quelle nicht mehr aus");

        // ---- SR-23 (Betreiber-Korrektur 01.12.2026: „Aber ss resets later actually" und „Wieso steht
        // der hourly Zähler auf null aber recovery at 4am?"): subsource nennt seinen Tages-Termin selbst,
        // und die Stundenzeile urteilt nicht mehr mit dem Tag.
        string backoff875 = File.ReadAllText(Path.Combine(plugin, "Sources", "Subsource", "SubsourceBackoff.cs"));

        Check(backoff875.Contains("public static TimeSpan DayRecoveryOffsetOnce()", StringComparison.Ordinal)
              && backoff875.Contains("_dayOffsetOnce ??=", StringComparison.Ordinal),
            "SR-23: die Zugabe des Tagesfeuers wird EINMAL je Installation gewürfelt, nicht je Auskunft");

        // SR-42 (Betreiberkorrektur 02.12.2026: „Balkendiagramm netto jeweils was für das limit
        // gemeldet wurde"): die Tageszeile nimmt die Selbstauskunft der Quelle WOERTLICH. Die gewuerfelte
        // Zugabe steht nicht mehr am Balken — sie gehoert an die eine Zeile „Recovery fire", die der
        // Zeitplan fuehrt (der spaeteste der anstehenden Tagesfeuer, SR-24/SR-24).
        Check(subsourceStatus.Contains("ResetAtUtc: topf.ResetUtc is { } frist", StringComparison.Ordinal),
            "SR-42: die Tageszeile traegt die Frist der Quelle woertlich — netto, was sie meldet");

        Check(!subsourceStatus.Contains("DayRecoveryOffsetOnce()", StringComparison.Ordinal),
            "SR-42: die Zugabe von 30..300 min steht nicht mehr am Balken — der Balken ist netto");

        string quota879 = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeQuotaService.cs"));
        string status881 = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeStatusController.cs"));
        string page = File.ReadAllText(Path.Combine(plugin, "Configuration", "configPage.html"));

        // SR-42 (Betreiberanweisung 02.12.2026, wörtlich: „Das recovery fire gehört nur in die workers
        // zeile und nur wenn es ansteht. Den Auftrag das da reinzuschreiben hat niemand gegeben"): der
        // Quota-Kasten traegt KEIN Feuer mehr — er beschreibt das Kontingent der Quelle, nicht unsere Wartezeit.
        Check(!quota879.Contains("recoveryFire", StringComparison.Ordinal)
              && !quota879.Contains("RecoveryFireUtc", StringComparison.Ordinal),
            "SR-42: die Quota-Auskunft nennt kein Wiederanlauf-Feuer mehr");

        Check(!page.Contains("<span>Recovery fire</span>", StringComparison.Ordinal)
              && !page.Contains("res.local.recoveryFire", StringComparison.Ordinal),
            "SR-42: im Quota-Kasten steht keine Zeile Recovery fire mehr");

        Check(status881.Contains("RecoveryFire = recoveryFire?.ToString(", StringComparison.Ordinal)
              && status881.Contains("WorkerRunRegistry.DownloadWorkerKey", StringComparison.Ordinal),
            "SR-42: die Workers-Auskunft traegt das anstehende Feuer des Abrufs");

        Check(!page.Contains("id=\"RecoveryFireLine\"", StringComparison.Ordinal)
              && !page.Contains("'Recovery fire ' + rfWhen", StringComparison.Ordinal),
            "SR-28: die zweite Zeile Recovery fire ist weg — der Termin steht nur noch in der Worker-Zeile");

        Check(!subsourceStatus.Contains("Die Quelle nennt keinen Tages-Termin (SR-40)", StringComparison.Ordinal),
            "SR-23: die falsche Annahme aus SR-40 (kein Tages-Termin) ist aus dem Code verschwunden");

        Check(subsourceStatus.Contains("if (!forDownload && topf.HourRemaining is not 0)", StringComparison.Ordinal),
            "SR-23: ist nur der TAG leer, bleibt die Stundenzeile verfuegbar und traegt kein Feuer");

        // ---- SR-24 (Betreiberanweisung 01.12.2026: „Ja trotzdem auf alle tageslimits beim recovery
        // fire plus 30... 300 minuten ansetzen. Alle 3 os, ss, subdl"): die gewürfelte Zugabe haengt an
        // jedem Tageslimit, nicht nur am Tagesbudget der fünften Quelle.
        string coordinator = File.ReadAllText(Path.Combine(plugin, "ScheduledTasks", "ScribeSchedulerCoordinator.cs"));

        string backoff880 = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceBackoff.cs"));

        Check(pipeline835.Contains("ScheduleQuotaRecoveryFire(", StringComparison.Ordinal)
              && pipeline835.Contains("abrufKontingent.Window,", StringComparison.Ordinal),
            "SR-24/SR-24: ein erschoepftes Abruf-Kontingent setzt sein Feuer ueber den gerouteten Weg — je Quelle und Fenster im eigenen Rahmen");

        Check(backoff880.Contains("string.Equals(key, \"subsource\", StringComparison.Ordinal)", StringComparison.Ordinal)
              && backoff880.Contains("DayLow.TotalMinutes", StringComparison.Ordinal)
              && backoff880.Contains("HourLow.TotalMinutes", StringComparison.Ordinal),
            "SR-24: die fuenfte Quelle bekommt ihr eigenes Fenster (Tag 15..45, Stunde 5..15), die anderen das weitere");

        // SR-24: der Wurf gehoert nicht mehr zum EREIGNIS, sondern zum GEWAEHLTEN Zeitpunkt — sonst wuerde
        // dieselbe Frist bei jeder Anfrage neu wuerfeln und „erst max, dann Jitter" waere nicht einhaltbar.
        Check(coordinator.Contains("private static int StableOffset(bool upload, string slot, DateTime basisUtc, int low, int high)", StringComparison.Ordinal)
              && coordinator.Contains("StableOffset(upload, \"day\", tagesBasis, lowMinutes, highMinutes)", StringComparison.Ordinal)
              && coordinator.Contains("StableOffset(upload, \"hour\", basis, HourJitterLowMinutes, HourJitterHighMinutes)", StringComparison.Ordinal),
            "SR-24: die Zugabe rechnet mit den uebergebenen Grenzen und haengt am gewaehlten Zeitpunkt, nicht am Ereignis");

        // SR-24 (Betreiberbefund 04.12.2026: „wieso gilt ss noch als on?"): die Teilnahme-Ampel der
        // Reihenfolge zaehlte eine UPLOAD-Richtung mit, die die fuenfte Quelle gar nicht hat — der
        // Rueckfall „Datei sagt nichts = an" machte aus dem fehlenden Feld ein Ja. Jetzt zaehlt eine
        // Richtung nur, wenn die Quelle sie fuehrt.
        string settingsView899 = File.ReadAllText(Path.Combine(plugin, "Api", "SourceSettingsView.cs"));
        // SR-24 (Betreiberanweisung 04.12.2026: „Auch wenn api requests von subdl aufgebraucht sind bitte
        // ein Recovery fire triggern. Mit dem Zeitpunkt den subdl meldet plus 30 min plus 300 min"): eine
        // 429 in der SUCHE fragt jetzt das SUCH-Kontingent und stellt daraus ein Feuer — vorher fiel die
        // Quelle still aus dem Lauf.
        Check(pipeline835.Contains("if (grund.Kind is Sources.SourceFault.RateLimited && _suchKontingentGelesen.Add(bremsName))", StringComparison.Ordinal)
              && pipeline835.Contains("private async Task<bool> BewacheSuchKontingentAsync(string key, CancellationToken ct)", StringComparison.Ordinal)
              && pipeline835.Contains("kontingentBestaetigt = await BewacheSuchKontingentAsync(bremsName, ct)", StringComparison.Ordinal)
              && pipeline835.Contains("await _sources.QuotaAsync(key, forDownload: false, ct)", StringComparison.Ordinal)
              && pipeline835.Contains("ScheduleQuotaRecoveryFire(", StringComparison.Ordinal)
              && pipeline835.Contains("one recovery fire stands, {Fire} local (SR-24)", StringComparison.Ordinal),
            "SR-24/SR-24: eine erschoepfte API-Request-Quelle stellt ein Recovery fire — Tag auf den gemeldeten Termin plus 30..240 min, Stunde ins eigene Feuer");

        // SR-15 (Betreiberbefund 04.12.2026: „Wieso hat ss eigentlich keinen prefer season pack schalter
        // mit funktion text beschreibung wie subdl?"): eine SICHTBARKEITS-Bedingung spricht die Sprache
        // des FELDES, das sie steuert — ein Schalter antwortet "true"/"false", nur ein Geheimfeld antwortet
        // "set"/"not set". Die fuenfte Quelle hatte `VisibleWhen(packsEnabled, "set")`; die Bedingung war
        // nie erfuellt und der Schalter blieb fuer immer unsichtbar.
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
            "SR-15: jede Sichtbarkeits-Bedingung spricht die Sprache ihres Feldes (Schalter true/false, Geheimfeld set/not set)",
            string.Join("; ", sichtbarkeitsFehler));

        Check(settingsView899.Contains("bool kannUpload = engine.Capabilities.CanUpload;", StringComparison.Ordinal)
              && settingsView899.Contains("bool uploadRichtung = kannUpload &&", StringComparison.Ordinal)
              && settingsView899.Contains("bool richtung = uploadRichtung || downloadRichtung;", StringComparison.Ordinal),
            "SR-24: die Teilnahme-Ampel zaehlt eine Richtung nur, wenn die Quelle sie hat — ohne Upload-Richtung bleibt sie bei Download off auf off");

        Check(pipeline835.Contains("hiKorb, variante, ct)", StringComparison.Ordinal),
            "SR-23: der Durchgang reicht die Varianten-Kennzeichnung bis zum Aufruf durch");

        string quotaService = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeQuotaService.cs"));
        Check(quotaService.Contains("if (!antwort.KeepsQuota)", StringComparison.Ordinal),
            "SR-23: der Balken folgt KeepsQuota — die unlesbare Zeile bleibt mit Begruendung stehen");

        // -----------------------------------------------------------------------------------------
        // (al) SR-32: "Packs werden unterstuetzt und sind getestet?" — die zwei Schalter der fuenften
        // Quelle, gemessen am Kandidaten, den ihre Suche liefert. Der Behälter in der Vorlage ist der
        // aus dem echten Lauf vom 30.11.2026 (The.Rookie.S01.1080p.AMZN.WEB-DL.DDP5.1.H.264-NTb).
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(am) Jede Quelle meldet ihren letzten Status — 0 Treffer sind keine Stoerung (SR-41)");

        // Betreiberansage 01.12.2026: „Zero hits muss sauber erkannt werden und ist keine Systemstörung"
        // und „Für alle engines". Vorher meldeten nur tvst und msub ihren Status; fuer subsource, os und
        // die Hauptsuche stand deshalb in jeder Verdichtungszeile „no answer", obwohl dieselben Laeufe
        // 87 Aufrufe (subsource) und 96 Aufrufe (os) in ihren Zaehlern zeigten. Die Regel haengt an der
        // ENGINE, nicht am Namen: wer sucht, sagt auch, was er gehoert hat.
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
            // Nachgesehen am TYP, nicht im Text: die Selbstauskunft ist ein geschachtelter Typ, der die
            // Schnittstelle traegt — ein Textvergleich wuerde auch einen toten Restcode durchlassen.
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
                "SR-41: " + engineTyp.Name + " meldet den Status ihres eigenen Weges",
                "Auskunft=" + meldet + " zugewiesen=" + zugewiesen);
        }

        Check(ohneAuskunft.Count == 0,
            "SR-41: keine Engine ohne Selbstauskunft — " + string.Join(", ", ohneAuskunft));

        // Gerendert, nicht gelesen: die Zeile selbst muss die beiden Faelle auseinanderhalten.
        Check(Jellyfin.Plugin.SubScribe.Api.SiteTrace.Answer(200, 0) == "HTTP 200, 0 hit(s)",
            "SR-41: null Treffer lesen sich als Antwort — \"HTTP 200, 0 hit(s)\"",
            Jellyfin.Plugin.SubScribe.Api.SiteTrace.Answer(200, 0));
        Check(Jellyfin.Plugin.SubScribe.Api.SiteTrace.Answer(0, 0) == "no answer, 0 hit(s)",
            "SR-41: \"no answer\" bleibt dem Status 0 vorbehalten (keine Antwort erhalten)",
            Jellyfin.Plugin.SubScribe.Api.SiteTrace.Answer(0, 0));

        string ablauf866 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        Check(ablauf866.Contains("antworten[key] = Api.SiteTrace.Answer(caps.Diagnostics?.LastStatus ?? 0, candidates.Count);", StringComparison.Ordinal),
            "SR-41: die Verdichtungszeile nennt auch fuer die Hauptsuche Status und Trefferzahl — kein nackter Name mehr");

        string ssClient866 = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceClient.cs"));
        Check(ssClient866.Split("LastStatus = 0;").Length - 1 >= 2,
            "SR-41: beide Suchwege der fuenften Quelle beginnen ohne Status (sonst erbt eine Anfrage-freie Suche den alten)");
        string osClient866 = File.ReadAllText(Path.Combine(plugin, "Api", "OpenSubtitlesClient.cs"));
        Check(osClient866.Contains("LastStatus = 0;", StringComparison.Ordinal),
            "SR-41: die Suche bei opensubtitles.com beginnt ohne Status");
        string subdlClient866 = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeApiClient.cs"));
        Check(subdlClient866.Contains("public int LastStatus", StringComparison.Ordinal)
              && subdlClient866.Contains("LastStatus = (int)resp.StatusCode;", StringComparison.Ordinal)
              && subdlClient866.Contains("LastStatus = 0;", StringComparison.Ordinal),
            "SR-41: die Hauptsuche schreibt den Status ihrer Suchantwort auf und setzt ihn am Suchbeginn zurueck");

        Console.WriteLine("(al) Die Packs-Schalter der fuenften Quelle (SR-32)");

        var packsFeld = SubsourceEngine.Declared.Single(f => f.Key == SubsourceEngine.FieldPacksEnabled);
        var preferFeld = SubsourceEngine.Declared.Single(f => f.Key == SubsourceEngine.FieldPreferSeasonZip);
        // SR-15: die frueher geforderte Bedingung `VisibleWhen(packsEnabled, "set")` war in der Sprache der
        // Geheimfelder geschrieben und darum NIE erfuellt — der Schalter war unsichtbar. Er steht jetzt ohne
        // Bedingung da, wie bei SubDL.com und tvsubtitles.net.
        Check(packsFeld.Kind == SourceFieldKind.Switch && packsFeld.Default == "true" && packsFeld.IsBadge
              && preferFeld.Kind == SourceFieldKind.Switch && preferFeld.Default == "true" && !preferFeld.IsBadge
              && preferFeld.Help is { Length: > 0 } && preferFeld.VisibleWhen is null,
            "SR-32: die fuenfte Quelle erklaert 'Packs' (Badge, Vorgabe an) und 'Prefer season pack' "
            + "(Zeile, Vorgabe an, mit Hilfetext, ohne Sichtbarkeits-Bedingung) — dieselben Schluessel und dieselbe Beschriftung wie bei SubDL und tvsubtitles",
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
            "SR-32: die Vorliebe gilt nur, wenn BEIDE Schalter an sind — 'Packs' aus nimmt auch die "
            + "Vorliebe zurueck (wie ST-29 bei SubDL), 'Prefer season pack' aus ebenso",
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
            "SR-32: mit Vorliebe liefert die Suche BEIDE Formen — den Behälter (Griff 'p:…') und die "
            + "Einzelfolge (Griff 's:…')",
            "Kandidaten=" + ssMit.Candidates.Count + " Behälter=" + hatBehaelter + " Einzel=" + hatEinzel);
        Check(ohneBehaelter,
            "SR-32: ohne Vorliebe bleibt der Behälter draussen und nur die Einzelfolge kommt an — "
            + "die Frage 'Behälter oder Folge' beantwortet die Quelle, nicht der Ablauf",
            "Kandidaten=" + ssOhne.Candidates.Count + " ohneBehälter=" + ohneBehaelter);
        Check(ssHuelle.Suchen == 2 && ssHuelle.Seiten == 2,
            "SR-32: abgeschaltet wird am ANGEBOT, nicht am Netz — beide Suchen lesen dieselbe Seite "
            + "(zwei Titelsuchen, zwei Seiten), nur der Behälter faellt aus der Antwort",
            "Suchen=" + ssHuelle.Suchen + " Seiten=" + ssHuelle.Seiten);


        // -----------------------------------------------------------------------------------------
        // Bericht.
        // -----------------------------------------------------------------------------------------
        // ── SR-24 (Betreiberanweisung 04.12.2026: „Gevotet wird das maximum der anstehenden
        // tageslimits von subdl download, subdl api, subsource api daily, ope subtitles daily. Erst max,
        // dann jitter 30 min bis 240 min." / „bitte mit den mettotageslimits ohne jitter. Den jitter
        // dann on top" / „Für stundenlimit subsource ein eigenes recovery fire einführen… 13:22 ->
        // Recovery zwischen 15:05 und 15:35"): zwei Töpfe je Richtung.
        //
        // (1) Abstimmung ohne Jitter: die gemeldete Frist geht nackt in den Vergleich, der Gewinner ist
        // das Maximum — danach erst kommt der Wurf.
        Check(coordinator.Contains("tagesBasisVorher = upload ? _dayBaseUploadUtc : _dayBaseDownloadUtc;", StringComparison.Ordinal)
              && coordinator.Contains("tagesBasisVorher.HasValue && tagesBasisVorher.Value > fireAtUtc", StringComparison.Ordinal)
              && coordinator.Contains("fireAt = tagesBasis.AddMinutes(StableOffset(upload, \"day\", tagesBasis, lowMinutes, highMinutes));", StringComparison.Ordinal)
              && !coordinator.Contains("GetCryptoUInt32() % (uint)(highMinutes - lowMinutes + 1)", StringComparison.Ordinal),
            "SR-24 (1): die Tageslimits stimmen mit ihren NACKTEN Fristen ab (Maximum), erst der Gewinner bekommt den Wurf");

        // (2) Der Wurf haengt am gewaehlten Zeitpunkt: dieselbe Frist ergibt denselben Termin, und er
        // liegt in den uebergebenen Grenzen. Gewuerfelt wird nicht mehr je Ereignis.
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
            "SR-24 (2): der Wurf haengt am gewaehlten Zeitpunkt — dieselbe Frist ergibt denselben Termin, Tag 30..240, Stunde 5..35",
            wurfDetail);

        // (3) Das Beispiel des Betreibers: erschoepft um 13:22 -> Anker 15:00 -> Feuer 15:05..15:35.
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
            "SR-24 (3): erschoepft um 13:22 -> Anker 15:00 -> Feuer zwischen 15:05 und 15:35",
            ankerDetail902);

        // (4) Getrennte Töpfe: das Stundenfeuer schreibt NUR die Stundenfelder, und der Tick liest beide.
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
            "SR-24 (4): das Stundenfeuer ist ein EIGENER Topf — ein spaetes Tagesfeuer verschluckt die Stunde nicht mehr");

        // (5) Neustart: beide Töpfe getrennt gespeichert und geladen — Moment, Grund, Umfang und die
        // Abstimmungsgrundlage. Der Parser vergleicht die Schluessel exakt, sonst faellt „downloadHour"
        // auf „download" zurueck und die Trennung ist nach dem ersten Neustart wieder weg.
        Check(coordinator.Contains("downloadHourBase", StringComparison.Ordinal)
              && coordinator.Contains("uploadHourSources", StringComparison.Ordinal)
              && coordinator.Contains("var schluessel = kv[0].Trim().Trim('\"');", StringComparison.Ordinal)
              && coordinator.Contains("bool stunde = schluessel.Contains(\"Hour\", StringComparison.OrdinalIgnoreCase);", StringComparison.Ordinal),
            "SR-24 (5): beide Töpfe ueberleben einen Neustart getrennt — Moment, Grund, Umfang und Abstimmungsgrundlage");

        // (6) „Ja loggen": jede Lesung der fünf Töpfe steht im Log, mit Fenster, Urteil, Zahlen und Termin.
        string status902 = File.ReadAllText(Path.Combine(sourcesDir, "Subsource", "SubsourceStatus.cs"));
        Check(status902.Contains("private async Task<SourceQuotaAnswer> QuotaCoreAsync(bool forDownload, CancellationToken ct)", StringComparison.Ordinal)
              && status902.Contains("\"[Sub Scribe] quota read: {Source} ({Direction}) — window {Window}, state {State}, {Remaining}/{Limit} left, next {Reset} UTC. {Reason}\"", StringComparison.Ordinal),
            "SR-24 (6): bei jeder Kontingent-Lesung steht eine Zeile mit Fenster, Urteil, Zahlen, Termin und Grund im Log");

        // (7) Die Workers-Zeile (Betreiberfrage 04.12.2026: „Und gibt es eine statuszeile unter workers
        // dafür und geht die ampel auf defer?"): ja — GetPendingFires nimmt je Richtung den FRÜHEREN der
        // beiden Töpfe, daraus backt ScribeStatusController die Ampel (Deferred/DeferUntil), und der Grund
        // gehört zum anstehenden Topf. Vorher las PendingFireReason nur das Tagesfeuer: stand allein die
        // Stunde an, trug die Zeile einen Termin ohne Ursache.
        Check(coordinator.Contains("var downStunde = _hourFireDownloadUtc;", StringComparison.Ordinal)
              && coordinator.Contains("if (stunde.HasValue && DateTime.UtcNow < stunde.Value)", StringComparison.Ordinal)
              && coordinator.Contains("\"hourquota\" => \"subsource hourly window spent", StringComparison.Ordinal),
            "SR-24 (7): die Workers-Zeile traegt das Stundenfeuer mit — Ampel auf defer, Termin und eigener Grund");

        // ── SR-24 (Betreiberanweisung 02.12.2026: „Jitter für ss bitte ausreichend auf 15 bis 45
        // Minuten wählen. Jitter für os und subdl bleibt bei 30..300 Minuten"): zwei Fenster, nicht eins.
        Check(Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceBackoff.DayLow == TimeSpan.FromMinutes(15)
              && Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceBackoff.DayHigh == TimeSpan.FromMinutes(45),
            "SR-24: die fuenfte Quelle wuerfelt 15 bis 45 Minuten",
            "DayLow " + Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceBackoff.DayLow.TotalMinutes
            + " / DayHigh " + Jellyfin.Plugin.SubScribe.Sources.Subsource.SubsourceBackoff.DayHigh.TotalMinutes);

        // SR-24 (Betreiberanweisung 04.12.2026: „Erst max, dann jitter 30 min bis 240 min"): das obere Ende
        // der TAGES-Feuer sinkt von 300 auf 240 Minuten; gewuerfelt wird nach der Abstimmung, einmal.
        Check(Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.QuotaJitterLowMinutes == 30
              && Jellyfin.Plugin.SubScribe.ScheduledTasks.ScribeSchedulerCoordinator.QuotaJitterHighMinutes == 240,
            "SR-24: die Tages-Feuer tragen 30 bis 240 Minuten Zugabe, nach der Abstimmung");

        string coordinator880 = File.ReadAllText(Path.Combine(plugin, "ScheduledTasks", "ScribeSchedulerCoordinator.cs"));
        Check(coordinator880.Contains("public void ScheduleRecoveryFire(bool upload, DateTime resetUtc, int lowMinutes, int highMinutes, string? source = null)", StringComparison.Ordinal),
            "SR-24: das Feuer nimmt seine Grenzen als Parameter, statt sie zu kennen");

        string pipeline881 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        Check(pipeline881.Contains("QuotaJitterHighMinutes", StringComparison.Ordinal)
              && pipeline881.Contains("QuotaJitterMinutes(quelle, kontingent.Window)", StringComparison.Ordinal),
            "SR-24: beide Fenster sind im Abruf verdrahtet — das Fenster der Auskunft zuerst, sonst 30..300");

        // -----------------------------------------------------------------------------------------
        // ── SR-27 (Operatoranweisung 03.12.2026, „beim Anlegen pruefen, ob die gefundene Serie das
        // Jahr ueberhaupt fuehrt“): die Serienliste der Seite fuehrt KEIN Jahr, die Seitensuche schon.
        // Gemessen 03.12.2026: „Trinity“ (Nr. 531, 2009-2009) und „Trinity Blood“ (Nr. 4272,
        // 2005-2026) — unser Medium ist „Trinity“ von 2026.
        const string suchSeite892 = "<a href=\"/tvshow-531.html\">Trinity (2009-2009)</a>"
            + "<a href=\"/tvshow-4272.html\">Trinity Blood (2005-2026)</a>";
        var treffer892 = Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ParseShowSearchDetailed(suchSeite892);

        Check(treffer892.Count == 2 && treffer892[0].FromYear == 2009 && treffer892[0].ToYear == 2009,
            "SR-27: der Zeitraum der Seitensuche wird gelesen — 531 fuehrt 2009-2009",
            treffer892.Count > 0 ? treffer892[0].FromYear + "-" + treffer892[0].ToYear : "kein Treffer");

        Check(treffer892.Count == 2 && treffer892[0].Name == "Trinity" && treffer892[1].Name == "Trinity Blood",
            "SR-27: der Zeitraum steht NICHT mehr im Namen — sonst faende der enge Vergleich nichts",
            treffer892.Count > 1 ? treffer892[0].Name + " / " + treffer892[1].Name : "?");

        var namensvetter = Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ResolveShowForYear(treffer892, "Trinity", 2026);
        Check(namensvetter.Id is null && namensvetter.Reason is null,
            "SR-27/SR-46: ein Namensvetter, der nicht in unserem Anfangsjahr startet, fuehrt zur Neuanlage",
            "id=" + (namensvetter.Id?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null")
            + " reason=" + (namensvetter.Reason ?? "kein Grund"));

        var eigenesJahr = Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ResolveShowForYear(treffer892, "Trinity Blood", 2005);
        Check(eigenesJahr.Id == 4272 && eigenesJahr.Reason is null,
            "SR-27/SR-46: startet der Treffer in unserem Jahr (2005), bleibt er die Antwort",
            (eigenesJahr.Id?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null")
            + " / " + (eigenesJahr.Reason ?? "kein Grund"));

        var spanneOhneTreffer = Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ResolveShowForYear(treffer892, "Trinity Blood", 2026);
        Check(spanneOhneTreffer.Id is null && spanneOhneTreffer.Reason is null,
            "SR-27/SR-46: eine Spanne, die unser Jahr enthaelt, aber nicht damit startet, ist kein Treffer");

        var schweigen = Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.ResolveShowForYear(treffer892, "Etwas anderes", 2026);
        Check(schweigen.Id is null && schweigen.Reason is null,
            "SR-27/SR-46: nennt die Suche den Namen gar nicht, wird nichts behauptet");

        string engine892 = File.ReadAllText(Path.Combine(plugin, "Sources", "Tvst", "TvstEngine.cs"));
        string lookup892 = File.ReadAllText(Path.Combine(plugin, "Api", "Endpoints", "TvstShowLookup.cs"));
        Check(engine892.Contains("ResolveShowForYear", StringComparison.Ordinal)
              && engine892.Contains("no hit starts in our year", StringComparison.Ordinal)
              && engine892.Contains("ResolveShowAsync(request.Target.Title, request.Target.Year, ct)", StringComparison.Ordinal),
            "SR-27/SR-46: der Versand fragt das Jahr mit und laesst einen fremden Namensvetter zur Anlage laufen");

        Check(lookup892.Contains("ResolveShowForYear", StringComparison.Ordinal)
              && lookup892.Contains("starts in", StringComparison.Ordinal),
            "SR-27/SR-46: auch ein angelegter Titel wird nachgesehen — startet er nicht in unserem Jahr, kein Versand");

        Check(lookup892.Contains("no first-air year to prove the page entry", StringComparison.Ordinal)
              && lookup892.Contains("SR-46-Nachtrag 2", StringComparison.Ordinal),
            "SR-46-Nachtrag 2: TvstShowLookup refuses creation when the first-air year is unknown");

        string msubLookup1214 = File.ReadAllText(Path.Combine(plugin, "Api", "Endpoints", "MsubMovieLookup.cs"));
        Check(msubLookup1214.Contains("year is not > 0", StringComparison.Ordinal)
              && msubLookup1214.Contains("the record names no year", StringComparison.Ordinal)
              && msubLookup1214.Contains("SR-46-Nachtrag 2", StringComparison.Ordinal),
            "SR-46-Nachtrag 2: MsubMovieLookup refuses creation when the year is unknown");

        // -----------------------------------------------------------------------------------------
        // ── SR-28 (Befund 03.12.2026): die veroeffentlichte Liste des Kontos war an keinem Tag
        // lesbar — „could not read myPublishedSubtitles: The UTC time represented when the offset is
        // applied must be between year 0 and 10,000. (Parameter 'offset')" am 01., 02. und 03.12.
        // Eine Umrechnung ist Datenlesen, kein Rechnen: sie darf den Lauf nicht toeten.
        var naheAnfang = UtcGuard.ToUtc(DateTime.SpecifyKind(DateTime.MinValue.AddMinutes(30), DateTimeKind.Local));
        Check(naheAnfang.Kind == DateTimeKind.Utc && naheAnfang.Year == 1,
            "SR-28: eine Zeit nahe dem Anfang des Bereichs wird gelesen statt geworfen",
            naheAnfang.ToString("o", System.Globalization.CultureInfo.InvariantCulture));

        var naheEnde = UtcGuard.ToUtc(DateTime.SpecifyKind(DateTime.MaxValue.AddMinutes(-30), DateTimeKind.Local));
        Check(naheEnde.Kind == DateTimeKind.Utc && naheEnde.Year == 9999,
            "SR-28: eine Zeit nahe dem Ende des Bereichs wird gelesen statt geworfen",
            naheEnde.ToString("o", System.Globalization.CultureInfo.InvariantCulture));

        var gewoehnlich = UtcGuard.ToUtc(new DateTime(2026, 12, 3, 12, 0, 9, DateTimeKind.Utc));
        Check(gewoehnlich == new DateTime(2026, 12, 3, 12, 0, 9, DateTimeKind.Utc) && gewoehnlich.Kind == DateTimeKind.Utc,
            "SR-28: ein gewoehnlicher Wert bleibt unveraendert — der Waechter verschiebt nichts",
            gewoehnlich.ToString("o", System.Globalization.CultureInfo.InvariantCulture));

        var alsVersatz = UtcGuard.ToOffset(new DateTime(2026, 12, 3, 12, 0, 9, DateTimeKind.Utc));
        Check(alsVersatz.Offset == TimeSpan.Zero && alsVersatz.UtcDateTime == new DateTime(2026, 12, 3, 12, 0, 9, DateTimeKind.Utc),
            "SR-28: der Versatz ist null — die Quelle liest eine Zeit als Zeitpunkt, nicht als Ortszeit",
            alsVersatz.ToString("o", System.Globalization.CultureInfo.InvariantCulture));

        string wartung894 = File.ReadAllText(Path.Combine(plugin, "Sources", "Subdl", "SubdlMaintenance.cs"));
        Check(!wartung894.Contains("CreatedAt.ToUniversalTime()", StringComparison.Ordinal)
              && wartung894.Contains("UtcGuard.ToUtc(e.CreatedAt)", StringComparison.Ordinal),
            "SR-28: die Wartung liest die Zeit der Quelle ueber den Waechter — kein nacktes ToUniversalTime mehr");

        string ablauf894 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        Check(ablauf894.Contains("Sources.UtcGuard.ToUtc(wasserstandWert)", StringComparison.Ordinal)
              && ablauf894.Contains("logger.LogWarning(ex, \"[Sub Scribe] Upload postprocessing could not read myPublishedSubtitles ({Art})", StringComparison.Ordinal),
            "SR-28: Wasserstand und Warnzeile tragen Waechter, Ausnahmeart und Stapel — die naechste Stoerung nennt sich selbst");

        // Der Vergleich selbst war die Wurfstelle: DateTimeOffset > DateTime rechnet die Ortszeit
        // still dazu und laeuft bei DateTime.MinValue aus dem Bereich.
        string vergleich894 = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        Check(vergleich894.Contains("publishedEntry.CreatedAtUtc.UtcDateTime > newestSeen", StringComparison.Ordinal)
              && !vergleich894.Contains("publishedEntry.CreatedAtUtc > newestSeen", StringComparison.Ordinal),
            "SR-28: der Wasserstand wird als Zeitpunkt verglichen, nicht als Ortszeit umgerechnet");

        string status894 = File.ReadAllText(Path.Combine(plugin, "Sources", "Subdl", "SubdlStatus.cs"));
        Check(!status894.Contains("SpecifyKind(r.ToUniversalTime()", StringComparison.Ordinal)
              && status894.Contains("UtcGuard.ToOffset(r)", StringComparison.Ordinal),
            "SR-28: auch die Quota-Frist der Quelle wird ueber den Waechter gelesen");

        Console.WriteLine();
        Console.WriteLine("sources: " + _checks + " Prüfungen (ST-26_T-ST-28_T, SR-12_T-SR-15_T4, SR-18_T-SR-32_T, ST-26-SR-28)");
        if (Failures.Count == 0)
        {
            Console.WriteLine(">>> SOURCES OK: " + _checks + " Prüfungen bestanden");
            return 0;
        }

        Console.WriteLine(">>> SOURCES FEHLER: " + Failures.Count + " von " + _checks + " Prüfungen fehlgeschlagen");
        foreach (string f in Failures)
        {
            Console.WriteLine("   - " + f);
        }

        return 1;
    }

    /// <summary>
    /// ST-34: ein sammelnder Logger für die Prüfung — jede Zeile mit ihrem PEGEL, damit „echte
    /// Debug-Stufe" gemessen und nicht behauptet wird.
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
    /// ST-35: eine Quelle, die NUR antwortet — für die Hülle und die Zähler. Sie tut nichts, sie sagt
    /// nur den Ausgang, den der Prüffall verlangt; kein Netz, keine Adresse, kein Zugang.
    /// </summary>
    /// <summary> trocken: eine Quelle, die Staffeln allein nimmt und mitschreibt, was gefragt wurde.</summary>
    private sealed class AufzeichnerQuelle : ISourceEngine
    {
        /// <summary>Gets die Anfragen, die die Hülle durchgelassen hat.</summary>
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
    /// ST-26 (c): die Gestalt unserer Marken in einer Datei — <c>[xxxx]</c> (vier Zeichen in eckigen
    /// Klammern) und <c>#yyyyy</c> (Raute mit Ziffern).
    /// </summary>
    /// <param name="datei">Die Datei.</param>
    /// <returns>Die Treffer als <c>Datei:Zeile: Inhalt</c>.</returns>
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
    /// ST-26: derselbe Sachverhalt auf zwei Wegen. Der alte Weg ist der, den der Ablauf bis zu diesem
    /// Schritt selbst gegangen ist (Client bzw. Endpunkt direkt); der neue ist der Auftrag an die
    /// Engine. Verglichen werden die Ergebnismengen, die Bytes und die fremde Kennung.
    /// </summary>
    /// <param name="root">Die Repo-Wurzel (für die aufgenommenen Seiten).</param>
    /// <returns>Task.</returns>
    private static async Task VergleichAsync(string root)
    {
        // -----------------------------------------------------------------------------------------
        // (f) ST-26: SUCHE UND HOLEN — ALTER WEG GEGEN NEUEN WEG, DIESELBE FIXTURE
        //
        // Die Umstellung ist nur dann keine stille Verhaltensänderung, wenn beide Wege dieselbe Antwort
        // geben: dieselben Kandidaten (Griff, Sprache, HI, Releasename und die Angaben, an denen der
        // Ablauf rankt), dieselben Bytes beim Holen und dieselbe fremde Kennung. Genau das misst dieser
        // Abschnitt — für jede der drei Quellen, gegen Fixtures, ohne Netz und ohne Zugangsdaten.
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
                // SR-15: die Engine gibt die Sprache in ISO heraus (ST-26 galt fuer Griff und Felder,
                // nicht fuer die Schreibweise der Sprache) — der rohe API-Kandidat wird hier gleich behandelt.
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
            "ST-26 (a): beide Wege kommen durch — kein Fehler auf einer Seite",
            altSubdl is null ? "alter Weg: keine Antwort" : "alter Weg ok, neuer Weg ok");
        Check(altSubdlZeilen.SequenceEqual(neuSubdlZeilen),
            "ST-26 (a): die Suche liefert über die Engine DIESELBEN Kandidaten — Griff, Sprache, HI, Release, Pack, Staffel/Folge, Kennungen, Bildrate, Abrufe",
            "alt " + altSubdlZeilen.Count + " / neu " + neuSubdlZeilen.Count
            + (altSubdlZeilen.SequenceEqual(neuSubdlZeilen) ? string.Empty : " | " + string.Join(" || ", altSubdlZeilen.Zip(neuSubdlZeilen).Where(p => p.First != p.Second).Select(p => p.First + " ≠ " + p.Second))));

        var altPack = (altSubdl ?? new List<SubtitleCandidate>())
            .SelectMany(c => c.UnpackFiles.Select(f => f.Name + "/" + f.Season + "/" + f.Episode + "/" + f.HearingImpaired))
            .ToList();
        var neuPack = neuSubdl.Candidates
            .SelectMany(c => c.Members.Select(f => f.FileName + "/" + f.Season + "/" + f.Episode + "/" + f.HearingImpaired))
            .ToList();
        Check(altPack.SequenceEqual(neuPack) && neuPack.Count == 2,
            "ST-26 (a): die Mitglieder eines Behälters reisen vollständig mit — Name, Staffel, Folge und die HI-Marke der EINZELNEN Datei",
            string.Join(", ", neuPack));

        Check(neuSubdl.Candidates.Any(c => c.Handle.StartsWith("u:", StringComparison.Ordinal))
              && neuSubdl.Candidates.Count == (altSubdl?.Count ?? 0),
            "ST-26 (a): ein Eintrag ohne Kennung fällt NICHT weg — er bekommt den Adress-Griff",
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
            "ST-26 (b): das Holen liefert über die Engine DIESELBEN Bytes",
            altHolen.Content is null ? "alter Weg: nichts" : altHolen.Content.Length + " B / " + neuHolen.Bytes.Length + " B");
        Check(string.Equals(altHolen.Member, neuHolen.FileName, StringComparison.Ordinal)
              && string.Equals(neuHolen.RemoteId, "Nj3hP7BQDw", StringComparison.Ordinal),
            "ST-26 (b): derselbe Name im Behälter und dieselbe fremde Kennung (für `reference`)",
            (altHolen.Member ?? "—") + " / " + neuHolen.FileName + " / " + neuHolen.RemoteId);
        Check(neuHolen.ContentHash == SourceNeutral.ContentHash(neuHolen.Bytes)
              && neuHolen.Status == 200,
            "ST-26 (b): der Inhalts-Hash beschreibt genau diese Bytes, der Status ist der der Quelle",
            neuHolen.Status + "/" + neuHolen.ContentHash[..12] + "…");

        // ---- tvsubtitles.net: Suche und Holen über die aufgenommenen Seiten ----------------------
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
            "ST-26 (a): tvsubtitles.net liefert über die Engine dieselben Einträge — Kennung, HI-Marke und Releasename, in derselben Reihenfolge",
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
            "ST-26 (b): tvsubtitles.net liefert über die Engine dieselben Bytes, denselben Dateinamen und dieselbe Kennung",
            (tvAltBytesGelesen?.FileName ?? "—") + " / " + tvNeuBytes.FileName + " / " + tvNeuBytes.Bytes.Length + " B");

        // ---- moviesubtitles.org: die Suche des Films ---------------------------------------------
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
            "ST-26 (a): moviesubtitles.org liefert über die Engine dieselben Einträge — Kennung und Releasename, in derselben Reihenfolge",
            msubAlt.Count + " / " + msubNeu.Candidates.Count + ": "
            + string.Join(", ", msubNeu.Candidates.Select(c => c.Handle + "/" + c.ReleaseName)));

        Check(msubNeu.Candidates.All(c => !c.IsPack) && msubNeu.Candidates.All(c => c.EntryId == c.Handle),
            "ST-26 (a): ein Film hat keine Behälter, und die Kennung, die der Bestand führt, ist die des Eintrags",
            string.Join(", ", msubNeu.Candidates.Select(c => c.Handle)));


        // -----------------------------------------------------------------------------------------
        // (g) ST-26: SENDEN und MELDEN — alter Weg (Client direkt) gegen neuen Weg (Auftrag).
        //
        // Die Frage ist nicht „läuft es?", sondern „geht DERSELBE Rumpf hinaus, und wird DIESELBE
        // Antwort gleich gedeutet?". Deshalb wird je Fall zweimal gesendet: einmal über den Client, wie
        // die Kette es vorher tat, einmal als Auftrag an die Engine. Verglichen werden
        //   (1) die Anfragen selbst — Methode, Pfad und Rumpf, Feld für Feld (die zufällige
        //       Multipart-Grenze wird aus dem Content-Type gelesen und ersetzt; sonst wäre sie das
        //       Einzige, was sich unterscheidet),
        //   (2) das Urteil, das die Kette daraus macht (geschlossen / abgelehnt / offen) — genau die drei
        //       Klassen, aus denen die Store-Wirkung folgt (UploadedAt / RefusedAt / nichts).
        //
        // KEIN Netz: jede Anfrage landet in einem Fixture-Handler dieser Suite. Der Wächter in (g6)
        // zählt jede Anfrage, deren Host die Suite NICHT als Fixture kennt — er muss 0 bleiben.
        // -----------------------------------------------------------------------------------------
        int t344Start = _checks;
        Console.WriteLine("(g) ST-26: Senden und Melden — alter Weg gegen neuen Weg");

        // --- (g1) SubDL: der Einzelupload, vier Ausgänge -----------------------------------------
        foreach (string fall in new[] { "accepted", "refused", "busy", "failed" })
        {
            const string srt = "1\r\n00:00:01,000 --> 00:00:02,000\r\nHallo\r\n";
            const string name = "tt1234567.S01E02.abc12345.EN.srt";
            const string release = "Show.S01E02.1080p.WEB-DL";

            (SubdlUploadFixture altHuelle, ScribeApiClient altClient) = await NeuerSubdlAsync(fall).ConfigureAwait(false);
            UploadResult alt = await altClient.UploadSubtitleAsync(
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
                "ST-26 (g1) SubDL " + fall + ": derselbe Rumpf geht hinaus — Methode, Pfad und jedes Feld, über den Auftrag wie über den Client",
                RumpfBericht(altHuelle, neuHuelle));

            UploadResult neu = UploadResult.FromAnswer(neuerAusgang);
            Check(Urteilsklasse(neu) == Urteilsklasse(alt),
                "ST-26 (g1) SubDL " + fall + ": dieselbe Antwort wird gleich gedeutet und schreibt dieselbe Store-Zeile",
                fall + ": alt " + Urteilsklasse(alt) + " / neu " + Urteilsklasse(neu));
        }

        // --- (g2) SubDL: der Behälter, vier Ausgänge --------------------------------------------
        foreach (string fall in new[] { "accepted", "refused", "busy", "failed" })
        {
            var dateien = new List<(string FileName, string Srt)>
            {
                ("01 Pilot.srt", "1\r\n00:00:01,000 --> 00:00:02,000\r\nA\r\n"),
                ("02 Zwei.srt", "1\r\n00:00:01,000 --> 00:00:02,000\r\nB\r\n"),
            };
            var releases = new[] { "Show.S01E01.1080p.WEB-DL", "Show.S01E02.1080p.WEB-DL" };

            (SubdlUploadFixture altHuelle, ScribeApiClient altClient) = await NeuerSubdlAsync(fall).ConfigureAwait(false);
            UploadResult alt = await altClient.UploadSeasonPackAsync(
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

            UploadResult neu = UploadResult.FromAnswer(neuerAusgang);
            Check(Urteilsklasse(neu) == Urteilsklasse(alt),
                "ST-26 (g2) SubDL-Behälter " + fall + ": dieselbe Deutung der Antwort",
                fall + ": alt " + Urteilsklasse(alt) + " / neu " + Urteilsklasse(neu));
        }

        // --- (g3) tvsubtitles.net: der Einzelupload, vier Ausgänge -------------------------------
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
                "ST-26 (g3) tvsubtitles " + fall + ": der Ausgang der Grenze wird als " + erwartet + " gebucht",
                "neu " + Urteilsklasse(neuUrteil) + " (" + neuerAusgang.Outcome + ")");

            // DER EINE BEFUND des Vergleichs, ausdrücklich festgehalten statt stillschweigend übernommen:
            // die Seite antwortet auf eine Ablehnung mit HTTP 200 und dem Satz im Text. Der alte Weg las
            // nur den STATUS und buchte „hochgeladen"; der neue liest den Text der Quelle (ST-35) und
            // bucht „abgelehnt". Beides ist unten gemessen — der Unterschied ist die Verbesserung, die
            // dieser Schritt verlangt (Rejected = Urteil abgelehnt mit Quelltext).
            if (fall == "refused")
            {
                Check(Urteilsklasse(altUrteil) == "geschlossen" && Urteilsklasse(neuUrteil) == "abgelehnt",
                    "ST-26 (g3) tvsubtitles: der gefundene Unterschied — dieselbe 200-Antwort hieß vorher „hochgeladen\" und heißt jetzt „abgelehnt\", weil der Satz der Seite entscheidet",
                    "alt " + Urteilsklasse(altUrteil) + " / neu " + Urteilsklasse(neuUrteil));
            }
        }

        // --- (g4) moviesubtitles.org: der Einzelupload, vier Ausgänge ----------------------------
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
                "ST-26 (g4) moviesubtitles " + fall + ": die Filmnummer aus dem Bestand führt — der Versand sucht den Film nicht ein zweites Mal",
                "Suchaufrufe: " + neuHuelle.FilmSuchen);

            UploadResult altUrteil = AltesUrteil(altAntwort.Sent, altAntwort.Status, altAntwort.Response);
            UploadResult neuUrteil = UploadResult.FromAnswer(neuerAusgang);
            string erwartet = ErwarteteKlasse(fall);
            Check(Urteilsklasse(neuUrteil) == erwartet,
                "ST-26 (g4) moviesubtitles " + fall + ": der Ausgang der Grenze wird als " + erwartet + " gebucht",
                "neu " + Urteilsklasse(neuUrteil) + " (" + neuerAusgang.Outcome + ")");
            if (fall == "refused")
            {
                Check(Urteilsklasse(altUrteil) == "geschlossen" && Urteilsklasse(neuUrteil) == "abgelehnt",
                    "ST-26 (g4) moviesubtitles: derselbe Befund — „Film nicht hochladbar\" kam als HTTP 200 und hieß vorher „hochgeladen\"",
                    "alt " + Urteilsklasse(altUrteil) + " / neu " + Urteilsklasse(neuUrteil));
            }
        }

        // --- (g5) MELDEN: SubDL und tvsubtitles, je Art des Ausgangs ----------------------------
        foreach (string fall in new[] { "accepted", "busy", "failed" })
        {
            (SubdlUploadFixture altHuelle, ScribeApiClient altClient) = await NeuerSubdlAsync(fall).ConfigureAwait(false);
            ScribeReportResult alt = await altClient.ReportBrokenSubtitleAsync(
                "Nj3hP7BQDw", "wrong_release_info", "Package 7 ('X', EN) no usable cues.",
                CancellationToken.None).ConfigureAwait(false);

            (SubdlUploadFixture neuHuelle, ScribeApiClient neuClient) = await NeuerSubdlAsync(fall).ConfigureAwait(false);
            var neuEngine = new SubdlEngine(neuClient, SubdlKontext(neuHuelle, neuClient), seasonPacks: true);
            SourceReportAnswer neu = await neuEngine.ReportAsync(
                new SourceReportRequest(
                    "Nj3hP7BQDw", SourceReportKind.WrongContent, "Package 7 ('X', EN) no usable cues."),
                CancellationToken.None).ConfigureAwait(false);

            Check(altHuelle.RumpfGleich(neuHuelle),
                "ST-26 (g5) SubDL-Meldung " + fall + ": derselbe Rumpf — targetType, nId, reason und Kommentar, Zeichen für Zeichen",
                RumpfBericht(altHuelle, neuHuelle));
            Check(neu.Outcome == Meldeausgang(alt.Outcome),
                "ST-26 (g5) SubDL-Meldung " + fall + ": derselbe Ausgang — und damit dieselbe Wirkung auf die Zeile",
                fall + ": alt " + alt.Outcome + " / neu " + neu.Outcome);
        }

        foreach (string fall in new[] { "accepted", "busy", "failed" })
        {
            var altHuelle = new TvstUploadFixture { Fall = fall };
            var altClient = new TvSubtitlesClient(new HttpClient(altHuelle));
            ScribeReportResult alt = await altClient.ReportBadAsync(
                "31911", "Package 7 ('X', EN) no usable cues.", CancellationToken.None).ConfigureAwait(false);

            var neuHuelle = new TvstUploadFixture { Fall = fall };
            var neuClient = new TvSubtitlesClient(new HttpClient(neuHuelle));
            var neuEngine = new TvstEngine(
                neuClient,
                new SourceEngineContext(new HttpClient(neuHuelle), NullLogger.Instance, TimeProvider.System, Tvst: neuClient),
                seasonPacks: true);
            SourceReportAnswer neu = await neuEngine.ReportAsync(
                new SourceReportRequest(
                    "31911", SourceReportKind.Missing, "Package 7 ('X', EN) no usable cues."),
                CancellationToken.None).ConfigureAwait(false);

            Check(altHuelle.RumpfGleich(neuHuelle),
                "ST-26 (g5) tvsubtitles-Meldung " + fall + ": derselbe Rumpf an dieselbe Adresse",
                RumpfBericht(altHuelle, neuHuelle));
            Check(neu.Outcome == Meldeausgang(alt.Outcome),
                "ST-26 (g5) tvsubtitles-Meldung " + fall + ": derselbe Ausgang",
                fall + ": alt " + alt.Outcome + " / neu " + neu.Outcome);
        }

        // SR-32: moviesubtitles.org HAT einen Meldeweg (report_bad.php) — derselbe Rumpf wie tvst,
        // dieselbe Wirkung: angenommen, beschäftigt, fehlgeschlagen.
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
                "SR-32 moviesubtitles-Meldung " + fall + ": eine Anfrage an report_bad.php mit sid, go und message",
                "Anfragen " + huelle.MeldeAufrufe + ", Rumpf " + (huelle.LetzterMeldeRumpf ?? "-").Length + " B");
            SourceOutcome erwartet = fall == "accepted" ? SourceOutcome.Accepted
                : fall == "busy" ? SourceOutcome.Busy : SourceOutcome.Failed;
            Check(antwort.Outcome == erwartet,
                "SR-32 moviesubtitles-Meldung " + fall + ": der Ausgang der Seite wird als " + erwartet + " gebucht",
                "neu " + antwort.Outcome + " / " + antwort.Reason);
        }

        // --- (g6) der Wächter: keine echte Adresse ----------------------------------------------
        // Gezählt wird im Handler selbst: jede Anfrage, deren Host diese Suite nicht als Fixture kennt,
        // und jede, die auf einem Pfad landet, den das Fixture nicht beantwortet (dann hätte der
        // Vergleich zwei leere Rümpfe gegenübergestellt und nichts gemessen).
        Check(AufzeichnenderHandler.FremdeHosts == 0,
            "ST-26 (g6): keine Anfrage dieser Abteilung geht an eine Adresse, die kein Fixture ist",
            AufzeichnenderHandler.Anfragen + " Anfrage(n), davon " + AufzeichnenderHandler.FremdeHosts + " unbekannt");
        Check(AufzeichnenderHandler.UnbekanntePfade == 0,
            "ST-26 (g6): jede Anfrage trifft einen Pfad, den das Fixture beantwortet — der Vergleich misst echte Rümpfe",
            AufzeichnenderHandler.Anfragen + " Anfrage(n), davon " + AufzeichnenderHandler.UnbekanntePfade + " ohne Antwort");

        int t344Pruefungen = _checks - t344Start;
        Console.WriteLine("    ST-26_T5: " + t344Pruefungen + " Prüfungen in dieser Abteilung");
    }

    /// <summary>
    /// ST-26: der gemeinsame Fixture-Handler der Abteilung (g). Er zeichnet jede Anfrage auf — Methode,
    /// Pfad und Rumpf mit ersetzter Multipart-Grenze — und antwortet je Fall. Die Zähler sind statisch,
    /// damit der Wächter am Ende der Abteilung JEDE Anfrage sieht, auch die eines anderen Handlers.
    /// </summary>
    private abstract class AufzeichnenderHandler : HttpMessageHandler
    {
        /// <summary>Anfragen, die in einem Fixture dieser Suite gelandet sind.</summary>
        public static int Anfragen;

        /// <summary>Anfragen an einen Host, den diese Suite nicht als Fixture kennt — muss 0 bleiben.</summary>
        public static int FremdeHosts;

        /// <summary>Anfragen, die ein Fixture nicht beantworten konnte — dann misst der Vergleich nichts.</summary>
        public static int UnbekanntePfade;

        private static readonly string[] BekannteHosts =
        {
            "api.subdl.com", "www.tvsubtitles.net", "www.moviesubtitles.org",
        };

        /// <summary>Gets der Fall, auf den dieses Fixture antwortet.</summary>
        public string Fall { get; init; } = "accepted";

        /// <summary>Gets die aufgezeichneten Anfragen in der Reihenfolge, in der sie ankamen.</summary>
        public List<(string Method, string Pfad, string Rumpf)> Calls { get; } = new();

        /// <summary>
        /// ST-26: haben beide Wege DIESELBEN Anfragen gestellt? Methode, Pfad und Rumpf müssen
        /// übereinstimmen — die Grenze ist ersetzt, alles andere ist Inhalt.
        /// </summary>
        /// <param name="andere">Der Handler des anderen Wegs.</param>
        /// <returns>Wahr, wenn die Folgen gleich sind.</returns>
        /// <summary>
        /// TM-17: vergleicht nur die POSTs. Die Vorpruefung holt vorher die Formularseite per GET,
        /// deshalb steht im neuen Weg eine Anfrage mehr — der Rumpf der Abgabe muss trotzdem gleich sein.
        /// </summary>
        /// <param name="andere">Die andere Aufzeichnung.</param>
        /// <returns>True, wenn die POSTs in Reihenfolge und Inhalt gleich sind.</returns>
        public bool PostGleich(AufzeichnenderHandler andere)
            => Calls.Where(c => c.Method == "POST").SequenceEqual(
                andere.Calls.Where(c => c.Method == "POST"));

        public bool RumpfGleich(AufzeichnenderHandler andere)
            => Calls.Count == andere.Calls.Count
               && Calls.Zip(andere.Calls).All(p => p.First == p.Second);

        /// <summary>Antwortet auf eine Anfrage. Was hier nicht beantwortet wird, zählt als unbekannter Pfad.</summary>
        /// <param name="request">Die Anfrage.</param>
        /// <param name="rumpf">Der gelesene Rumpf.</param>
        /// <returns>Die Antwort.</returns>
        protected abstract HttpResponseMessage Antwort(HttpRequestMessage request, string rumpf);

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

            // Die Multipart-Grenze ist je Aufruf zufällig; sie steht im Content-Type und wird dort
            // gelesen — so bleibt vom Rumpf alles übrig, was Inhalt ist.
            string? grenze = request.Content?.Headers.ContentType?.Parameters
                .FirstOrDefault(p => string.Equals(p.Name, "boundary", StringComparison.OrdinalIgnoreCase))?.Value?.Trim('"');
            if (!string.IsNullOrEmpty(grenze))
            {
                rumpf = rumpf.Replace(grenze!, "GRENZE", StringComparison.Ordinal);
            }

            Calls.Add((request.Method.Method, uri.AbsolutePath, rumpf));

            HttpResponseMessage antwort = Antwort(request, rumpf);
            if (antwort.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                UnbekanntePfade++;
            }

            return antwort;
        }

        /// <summary>Eine JSON-Antwort.</summary>
        /// <param name="json">Der Rumpf.</param>
        /// <returns>Die Antwort.</returns>
        protected static HttpResponseMessage Json(string json)
            => new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };

        /// <summary>Eine HTML-Antwort.</summary>
        /// <param name="html">Der Rumpf.</param>
        /// <returns>Die Antwort.</returns>
        protected static HttpResponseMessage Html(string html)
            => new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(html, Encoding.UTF8, "text/html"),
            };
    }

    /// <summary>
    /// ST-26: SubDL, wie die API antwortet — Anmeldung, Sitzung (<c>getNId</c>), Datei, Metadaten und
    /// Meldeformular. Der Fall entscheidet nur über den letzten Schritt: die Metadaten-Antwort und die
    /// des Meldeformulars.
    /// </summary>
    private sealed class SubdlUploadFixture : AufzeichnenderHandler
    {
        /// <inheritdoc />
        protected override HttpResponseMessage Antwort(HttpRequestMessage request, string rumpf)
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
    /// ST-26: tvsubtitles.net — <c>add1.php</c> nimmt die Abgabe, <c>report_bad.php</c> die Meldung.
    /// Die Seite antwortet auf BEIDES mit einer Seite; „thank" heißt angenommen.
    /// </summary>
    private sealed class TvstUploadFixture : AufzeichnenderHandler
    {
        /// <inheritdoc />
        protected override HttpResponseMessage Antwort(HttpRequestMessage request, string rumpf)
        {
            string pfad = request.RequestUri!.AbsolutePath;

            if (pfad.EndsWith("/add1.php", StringComparison.Ordinal))
            {
                return Fall switch
                {
                    // Die Seite legt nach der Abgabe ihre Staffelseite auf; „thank" steht im Erfolgsfall.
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
    /// ST-26: moviesubtitles.org — <c>add.php</c> nimmt die Abgabe. Auch diese Seite antwortet mit
    /// HTTP 200 und einem Satz, wenn sie ablehnt („Film nicht hochladbar").
    /// </summary>
    private sealed class MsubUploadFixture : AufzeichnenderHandler
    {
        /// <summary>Gets wie oft der Film über die Suche gesucht wurde (muss 0 bleiben: die Nummer führt).</summary>
        public int FilmSuchen { get; private set; }

        /// <summary>Gets die Zahl der Meldeaufrufe an report_bad.php (SR-32).</summary>
        public int MeldeAufrufe { get; private set; }

        /// <summary>Gets der Rumpf des letzten Meldeaufrufs (SR-32).</summary>
        public string? LetzterMeldeRumpf { get; private set; }

        /// <inheritdoc />
        protected override HttpResponseMessage Antwort(HttpRequestMessage request, string rumpf)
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
                // TM-17: die Vorpruefung holt die Formularseite mit GET (add.php?tvid=…). Sie gilt
                // nur dann als Formular, wenn der Sprachwaehler und tvid darin stehen.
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
    /// <param name="fall">Der Fall, auf den das Fixture antwortet.</param>
    /// <returns>Das Fixture und der Client darüber.</returns>
    private static async Task<(SubdlUploadFixture Huelle, ScribeApiClient Client)> NeuerSubdlAsync(string fall)
    {
        var huelle = new SubdlUploadFixture { Fall = fall };
        var client = new ScribeApiClient(new HttpClient(huelle));
        client.Username = "fixture@example.invalid";
        client.Password = "fixture";
        await client.LoginAsync(CancellationToken.None).ConfigureAwait(false);
        return (huelle, client);
    }

    /// <summary>ST-26: der Kontext, den die SubDL-Engine bekommt — derselbe Client, dasselbe Fixture.</summary>
    /// <param name="huelle">Das Fixture.</param>
    /// <param name="client">Der Client darüber.</param>
    /// <returns>Der Kontext.</returns>
    private static SourceEngineContext SubdlKontext(SubdlUploadFixture huelle, ScribeApiClient client)
        => new(new HttpClient(huelle), NullLogger.Instance, TimeProvider.System, Subdl: client);

    /// <summary>
    /// ST-26: das Urteil, das die Kette VOR diesem Schritt aus der Antwort einer Seite machte — nur der
    /// Status entschied (<c>2xx</c> angenommen, <c>429</c>/<c>5xx</c> keine Antwort, alles andere ein
    /// Nein). Diese Fassung steht hier als Maßstab des „alten Wegs"; sie ist bewusst nicht die des neuen.
    /// </summary>
    /// <param name="sent">Ist die Abgabe hinausgegangen?</param>
    /// <param name="status">Der Status der Antwort.</param>
    /// <param name="response">Der Text der Antwort.</param>
    /// <returns>Das Urteil des alten Wegs.</returns>
    private static UploadResult AltesUrteil(bool sent, int? status, string? response)
    {
        _ = response;
        if (sent && status is >= 200 and < 300)
        {
            return UploadResult.Success();
        }

        return status is 429 or (>= 500 and < 600)
            ? UploadResult.NoVerdict("keine Antwort")
            : UploadResult.Failed("abgelehnt");
    }

    /// <summary>
    /// ST-26: die drei Klassen, in denen die Store-Wirkung steht — geschlossen (<c>upload.UploadedAt</c>),
    /// abgelehnt (<c>upload.RefusedAt</c>/<c>RefusedReason</c>) oder offen (kein Urteil, der nächste Lauf
    /// fragt neu). Mehr entscheidet der Bestand nicht.
    /// </summary>
    /// <param name="ergebnis">Das Urteil.</param>
    /// <returns>Die Klasse.</returns>
    private static string Urteilsklasse(UploadResult ergebnis)
        => ergebnis.Ok || ergebnis.SourceAccepted
            ? "geschlossen"
            : ergebnis.Verdict == UploadVerdict.NoVerdict ? "offen" : "abgelehnt";

    /// <summary>ST-26: die Klasse, die der Ausgang der Grenze für einen Fall ergeben MUSS.</summary>
    /// <param name="fall">Der Fixture-Fall.</param>
    /// <returns>Die erwartete Klasse.</returns>
    private static string ErwarteteKlasse(string fall) => fall switch
    {
        "accepted" => "geschlossen",
        "refused" => "abgelehnt",
        _ => "offen",
    };

    /// <summary>ST-26: der Ausgang des Meldewegs, wie ihn der Client kennt — Accepted, Busy, Failed.</summary>
    /// <param name="ausgang">Der Ausgang des Clients.</param>
    /// <returns>Derselbe Ausgang in der Sprache der Grenze.</returns>
    private static SourceOutcome Meldeausgang(ScribeReportOutcome ausgang) => ausgang switch
    {
        ScribeReportOutcome.Accepted => SourceOutcome.Accepted,
        ScribeReportOutcome.Busy => SourceOutcome.Busy,
        _ => SourceOutcome.Failed,
    };

    /// <summary>ST-26: was sich an den Rümpfen unterscheidet — oder dass nichts sich unterscheidet.</summary>
    /// <param name="alt">Der Handler des alten Wegs.</param>
    /// <param name="neu">Der Handler des neuen Wegs.</param>
    /// <returns>Eine Zeile für die Prüfung.</returns>
    private static string RumpfBericht(AufzeichnenderHandler alt, AufzeichnenderHandler neu)
    {
        if (alt.Calls.Count != neu.Calls.Count)
        {
            return alt.Calls.Count + " / " + neu.Calls.Count + " Anfrage(n)";
        }

        for (int i = 0; i < alt.Calls.Count; i++)
        {
            if (alt.Calls[i] != neu.Calls[i])
            {
                return "Anfrage " + (i + 1) + ": " + alt.Calls[i].Method + " " + alt.Calls[i].Pfad
                    + " / " + neu.Calls[i].Method + " " + neu.Calls[i].Pfad
                    + " — Rumpf " + alt.Calls[i].Rumpf.Length + " B / " + neu.Calls[i].Rumpf.Length + " B";
            }
        }

        return alt.Calls.Count + " Anfrage(n), Rumpf gleich";
    }

    /// <summary>
    /// ST-26: die Suchantwort von SubDL als Fixture — drei Einträge, die alle drei Gestalten abdecken,
    /// die der Ablauf unterscheidet: eine Einzeldatei mit Kennung, ein Staffel-Behälter MIT
    /// Mitgliedsliste und ein Eintrag OHNE Kennung (er wird an seiner Adresse geholt). Die Feldgestalt
    /// ist die der API-Doku (QA-15/QA-15) — der Client verwirft alles, was ihr widerspricht.
    /// </summary>
    private sealed class SubdlFixture : HttpMessageHandler
    {
        /// <summary>Gets wie oft die Suche gefragt wurde.</summary>
        public int Searches { get; private set; }

        /// <summary>Gets wie oft ein Archiv geholt wurde.</summary>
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
    /// ST-26: die aufgenommenen Seiten von tvsubtitles.net (dieselben Fixtures, die die
    /// tvsubtitles-Suite benutzt) — Serienliste, Staffelseite, Folgenseite und der Abruf.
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
    /// ST-26: die Seiten von moviesubtitles.org, die die Suche eines Films braucht — die Suchliste
    /// (zwei Filme) und die Filmseite mit drei Einträgen (zwei englische, ein deutscher).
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
            + Eintrag("5001", "en", "WEB-DL", "GROUPA")
            + Eintrag("5002", "en", "BluRay", "GROUPB")
            + Eintrag("5003", "de", "WEB-DL", "GROUPC")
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

    /// <summary>
    /// ST-28: die Richtungsschalter einer Quelle stehen in ihrer eigenen Datei.
    /// <para>
    /// Gemessen wird der ganze Weg und nicht nur die Erklärung: (1) jede Engine, die die Richtung
    /// bedienen kann, ERKLÄRT den Schalter; (2) die Datei TRÄGT ihn nach dem Speichern; (3) der Leser
    /// antwortet aus der Datei, BEVOR der Alt-Wert aus der Plugin-Konfiguration antwortet; (4) der
    /// Nachtrag schreibt den heutigen Wert genau EINMAL und lässt einen gespeicherten Wert stehen.
    /// </para>
    /// </summary>
    /// <param name="root">Der Repo-Wurzelpfad.</param>
    private static void Richtungen(string root)
    {
        string dir = Path.Combine(Path.GetTempPath(), "sources-directions-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        // Der Leser der Konfiguration fragt die Dateien — hier zeigt er auf das temporäre Verzeichnis.
        Func<string?> vorher = SourceSwitches.DataFolder;
        SourceSwitches.DataFolder = () => dir;
        try
        {
            // (1) Wer eine Richtung bedienen kann, erklärt sie. msub erklärt NUR den Download (TM-14).
            static bool Hat(IReadOnlyList<SourceField> schema, string key) => schema.Any(f => f.Key == key);

            Check(Hat(SubdlEngine.Declared, SourceSwitches.UploadField)
                  && Hat(SubdlEngine.Declared, SourceSwitches.DownloadField),
                "ST-28 (1): SubDL erklärt beide Richtungen als eigenes Feld");
            Check(Hat(TvstEngine.Declared, SourceSwitches.UploadField)
                  && Hat(TvstEngine.Declared, SourceSwitches.DownloadField),
                "ST-28 (1): tvsubtitles erklärt beide Richtungen als eigenes Feld");
            Check(MsubEngine.Declared.Any(f => f.Key == MsubEngine.FieldUploadEnabled
                      && f.Default == "false")
                  && MsubEngine.Declared.Any(f => f.Key == MsubEngine.FieldDownloadEnabled),
                "ST-29: moviesubtitles.org erklaert BEIDE Richtungen — der Upload steht auf AUS, "
                + "weil er nur auf Zutun des Betreibers laufen soll",
                string.Join(", ", MsubEngine.Declared.Select(f => f.Key + "=" + f.Default)));

            Check(SubdlEngine.Declared.Take(2).All(f => f.Key is SourceSwitches.UploadField or SourceSwitches.DownloadField)
                  && TvstEngine.Declared.Take(2).All(f => f.Key is SourceSwitches.UploadField or SourceSwitches.DownloadField),
                "ST-28 (1): die Richtungen stehen ZUERST — die gröbste Frage an eine Quelle kommt vor der "
                + "Adresse und den Zugängen");

            // Die Vorgaben sind die des Betreibers (CF-13): Download an, Upload aus.
            Check(SubdlEngine.Declared.First(f => f.Key == SourceSwitches.DownloadField).Default == "true"
                  && SubdlEngine.Declared.First(f => f.Key == SourceSwitches.UploadField).Default == "false"
                  && TvstEngine.Declared.First(f => f.Key == SourceSwitches.UploadField).Default == "false"
                  && MsubEngine.Declared.First(f => f.Key == SourceSwitches.DownloadField).Default == "true",
                "ST-28 (1): die Vorgaben sind Download an / Upload aus (CF-13)");

            // (2) Die Datei trägt den Schalter — geschrieben über denselben Weg wie jede Karte.
            SourceSettingsFile.Save(dir, SubdlEngine.SourceKey, SubdlEngine.Declared,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [SourceSwitches.UploadField] = "true",
                    [SourceSwitches.DownloadField] = "false",
                });

            Check(SourceSettingsFile.ReadFlag(dir, SubdlEngine.SourceKey, SourceSwitches.UploadField) == true
                  && SourceSettingsFile.ReadFlag(dir, SubdlEngine.SourceKey, SourceSwitches.DownloadField) == false,
                "ST-28 (2): die Datei der Quelle trägt beide Schalter, und der Leser liest sie ohne Schema");

            Check(SourceSettingsFile.ReadFlag(dir, TvstEngine.SourceKey, SourceSwitches.UploadField) == null,
                "ST-28 (2): eine fehlende Datei sagt NICHTS (null) — sie sagt nicht „aus“");

            File.WriteAllText(SourceSettingsFile.PathIn(dir, TvstEngine.SourceKey),
                "{\"schema\":1,\"key\":\"tvsubtitles\",\"baseUrl\":\"x\"}");
            Check(SourceSettingsFile.ReadFlag(dir, TvstEngine.SourceKey, SourceSwitches.UploadField) == null,
                "ST-28 (2): eine Datei ohne den Schalter sagt nichts — der Alt-Wert bleibt zuständig");

            File.WriteAllText(SourceSettingsFile.PathIn(dir, MsubEngine.SourceKey),
                "{\"schema\":1,\"key\":\"falsch\",\"downloadEnabled\":true}");
            Check(SourceSettingsFile.ReadFlag(dir, MsubEngine.SourceKey, SourceSwitches.DownloadField) == null,
                "ST-28 (2): eine Datei, die einer anderen Quelle gehört, wird nicht gelesen (ST-27)");

            // (3) Der Leser der Konfiguration fragt die DATEI zuerst, dann den Alt-Wert.
            var config = new PluginConfiguration
            {
                UploadEnabled = false,
                SubdlUploadEnabled = false,
                SubdlDownloadEnabled = true,
                TvSubtitlesUploadEnabled = false,
                TvSubtitlesDownloadEnabled = true,
            };

            Check(config.IsUploadEnabled(SubtitleProvider.Subdl),
                "ST-28 (3): die Datei schlägt den Alt-Wert — uploadEnabled=true in der Datei bei "
                + "SubdlUploadEnabled=false ergibt AN",
                "Datei true, Alt-Wert false");
            Check(!config.IsDownloadEnabled(SubtitleProvider.Subdl),
                "ST-28 (3): dieselbe Regel andersherum — downloadEnabled=false schlägt SubdlDownloadEnabled=true",
                "Datei false, Alt-Wert true");
            Check(config.IsDownloadEnabled(SubtitleProvider.TvSubtitles)
                  && !config.IsUploadEnabled(SubtitleProvider.TvSubtitles),
                "ST-28 (3): wo die Datei nichts sagt, antwortet der Alt-Wert wie bisher "
                + "(tvst Download an, Upload aus, CF-13)");

            // (4) Der Nachtrag: einmal, mit dem heutigen Wert, ohne einen gespeicherten zu überschreiben.
            string nachtrag = Path.Combine(dir, "nachtrag");
            Directory.CreateDirectory(SourceSettingsFile.DirIn(nachtrag));
            File.WriteAllText(SourceSettingsFile.PathIn(nachtrag, SubdlEngine.SourceKey),
                "{\"schema\":1,\"key\":\"subdl\",\"apiKey\":\"GEHEIM\",\"uploadEnabled\":true}");
            File.WriteAllText(SourceSettingsFile.PathIn(nachtrag, TvstEngine.SourceKey),
                "{\"schema\":1,\"key\":\"tvsubtitles\",\"baseUrl\":\"x\"}");

            // Der Alt-Stand, aus dem der Nachtrag abschreibt: SubDL-Upload AN, SubDL-Download AUS,
            // tvst-Upload AN, tvst-Download AUS. Damit unterscheidet sich der nachgetragene Wert in jedem
            // Fall von der Vorgabe der Engine — sonst bewiese die Prüfung nichts.
            var alt = new PluginConfiguration
            {
                UploadEnabled = true,
                SubdlUploadEnabled = true,
                SubdlDownloadEnabled = false,
                TvSubtitlesUploadEnabled = true,
                TvSubtitlesDownloadEnabled = false,
            };

            SourceSwitches.DataFolder = () => (string?)null;
            IReadOnlyList<string> ergaenzt = SourceSettingsSeed.EnsureDirectionSwitches(nachtrag, alt);

            Check(ergaenzt.Count == 2 && ergaenzt.Contains(SubdlEngine.SourceKey)
                  && ergaenzt.Contains(TvstEngine.SourceKey),
                "ST-28 (4): der Nachtrag ergänzt die Dateien, die den Schalter noch nicht führen",
                string.Join(", ", ergaenzt));

            SourceSettings nachher = SourceSettingsFile.Load(nachtrag, SubdlEngine.SourceKey, SubdlEngine.Declared);
            Check(nachher.Switch(SourceSwitches.UploadField),
                "ST-28 (4): ein gespeicherter Wert bleibt stehen (uploadEnabled=true wurde nicht überschrieben)",
                "uploadEnabled=" + nachher.Switch(SourceSwitches.UploadField));
            Check(nachher.Has(SourceSwitches.DownloadField) && !nachher.Switch(SourceSwitches.DownloadField),
                "ST-28 (4): der fehlende Schalter wird mit dem HEUTIGEN Wert nachgetragen — "
                + "SubdlDownloadEnabled=false landet als downloadEnabled=false in der Datei (und nicht die "
                + "Vorgabe der Engine, die true wäre)",
                "downloadEnabled=" + nachher.Switch(SourceSwitches.DownloadField));

            SourceSettings tvstNachher = SourceSettingsFile.Load(nachtrag, TvstEngine.SourceKey, TvstEngine.Declared);
            Check(tvstNachher.Switch(SourceSwitches.UploadField)
                  && !tvstNachher.Switch(SourceSwitches.DownloadField),
                "ST-28 (4): dasselbe für tvsubtitles — Upload AN und Download AUS kommen mit",
                "upload=" + tvstNachher.Switch(SourceSwitches.UploadField)
                + " download=" + tvstNachher.Switch(SourceSwitches.DownloadField));
            Check(nachher.Secret(SubdlEngine.FieldApiKey) == "GEHEIM",
                "ST-28 (4): der Nachtrag lässt den Zugang in der Datei unangetastet");

            Check(File.Exists(Path.Combine(SourceSettingsFile.DirIn(nachtrag), SourceSettingsSeed.DirectionMarkerName)),
                "ST-28 (4): der Nachtrag setzt seine eigene Marke");
            Check(SourceSettingsSeed.EnsureDirectionSwitches(nachtrag, alt).Count == 0,
                "ST-28 (4): ein zweiter Lauf tut nichts mehr");
        }
        finally
        {
            SourceSwitches.DataFolder = vorher;
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // Aufräumen ist Kür, nicht Prüfung.
            }
        }
    }

    /// <summary>Zeilen einer Datei, die einen Text enthalten — mit Dateiname und Zeilennummer.</summary>
    /// <param name="datei">Die Datei.</param>
    /// <param name="text">Der gesuchte Text.</param>
    /// <returns>Die Treffer als <c>Datei:Zeile: Inhalte</c>.</returns>
    private static IEnumerable<string> TrefferZeilen(string datei, string text)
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
    /// SR-12 / SR-12_T: die Konto-Pflege hinter dem zweiten Vertrag — Form, Anbieter, Zugang und der Weg
    /// des Nachlaufs. Sechs Pruefungen, kein Netz: der Login geht gegen einen eigenen Handler, der die
    /// Anfrage festhaelt und eine Antwort gibt, die niemandem etwas verspricht.
    /// </summary>
    /// <param name="root">Repo-Wurzel.</param>
    /// <param name="plugin">Pfad des Plugin-Projekts.</param>
    private static void Pflege(string root, string plugin)
    {
        // (1) Der Vertrag ist ein EIGENER, und er hat genau drei oeffentliche Mitglieder.
        var vertrag = typeof(ISourceMaintenance);
        var mitglieder = vertrag.GetMembers()
            .Where(m => m.DeclaringType == vertrag)
            .Where(m => m is not System.Reflection.MethodInfo mi || !mi.IsSpecialName)   // get_Key ist der Zugriff, kein Mitglied
            .Select(m => m.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        Check(mitglieder.SequenceEqual(new[] { "Key", "ListAsync", "WithdrawAsync" }),
            "SR-12 (1): ISourceMaintenance traegt Key, ListAsync und WithdrawAsync — mehr nicht",
            string.Join(", ", mitglieder));

        // (2) Und die vier Auftraege bleiben vier: der zweite Vertrag ist NICHT in ISourceEngine.
        string engineDatei = Path.Combine(plugin, "Sources", "SourceContract.cs");
        string vertragsDatei = Path.Combine(plugin, "Sources", "MaintenanceContract.cs");
        Check(File.Exists(vertragsDatei)
              && TrefferZeilen(engineDatei, "ISourceMaintenance").Count() == 0,
            "SR-12 (2): die Konto-Pflege steht in eigener Datei — SourceContract.cs nennt sie nicht");

        // (3) Nur die Quelle, die ein Konto fuehrt, bietet sie an.
        var config = new PluginConfiguration();
        var context = new SourceEngineContext(
            new HttpClient(),
            NullLogger.Instance,
            TimeProvider.System);
        var registry = SourceRegistry.Build(context, config);
        var anbieter = registry.Maintenance.Select(m => m.Key).ToArray();
        Check(anbieter.SequenceEqual(new[] { "subdl" }),
            "SR-12 (3): genau die Quelle mit Konto-Pflege bietet sie an (subdl) — die anderen nicht",
            anbieter.Length == 0 ? "keine" : string.Join(", ", anbieter));

        // (4) Der Zugang kommt aus der Datei der Quelle, nicht aus der Plugin-Konfiguration.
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

            // Der Login ist der erste Netzweg dieser Engine: er muss die Werte der DATEI tragen. Der
            // Handler antwortet mit Absicht unbrauchbar — gemessen wird die Anfrage, nicht die Antwort.
            _ = pflegeEngine?.ListAsync(new SourceSubmissionQuery(MaxPages: 1), CancellationToken.None)
                .GetAwaiter().GetResult();

            string login = fänger.LoginBody;
            Check(login.Contains("email=" + Uri.EscapeDataString(PruefKonto), StringComparison.Ordinal)
                  && login.Contains("password=" + Uri.EscapeDataString(PruefPass), StringComparison.Ordinal),
                "SR-12 (4): die Anmeldung traegt Konto und Passwort aus sources/subdl.json",
                login.Length == 0 ? "keine Login-Anfrage gesehen" : "aus der Datei");

            // (5) Die Engine liest die Datei wirklich — und die Konfiguration nicht.
            string pflegeQuelle = File.ReadAllText(Path.Combine(plugin, "Sources", "Subdl", "SubdlMaintenance.cs"));
            string engineQuelle = File.ReadAllText(Path.Combine(plugin, "Sources", "Subdl", "SubdlEngine.cs"));
            Check(pflegeQuelle.Contains("SourceSettings", StringComparison.Ordinal)
                  && pflegeQuelle.Contains("SubdlEngine.ApplyCredentials", StringComparison.Ordinal)
                  && !pflegeQuelle.Contains("PluginConfiguration", StringComparison.Ordinal)
                  && engineQuelle.Contains("ApplyCredentials", StringComparison.Ordinal)
                  && engineQuelle.Contains("FieldApiKey", StringComparison.Ordinal),
                "SR-12 (5): der Adapter liest SourceSettings, der Zugang wird an EINER Stelle gesetzt, die Plugin-Konfiguration kommt nicht vor");

            // (6) Der Nachlauf geht ueber den Vertrag: die alten Direktaufrufe sind weg.
            string pipeline = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
            int start = pipeline.IndexOf("private static async Task RunUploadPostprocessingInternalAsync", StringComparison.Ordinal);
            int ende = start < 0 ? -1 : pipeline.IndexOf("private static async Task", start + 10, StringComparison.Ordinal);
            string nachlauf = start >= 0 ? pipeline.Substring(start, (ende > start ? ende : pipeline.Length) - start) : string.Empty;
            Check(nachlauf.Contains("SourceRegistry.BuildMaintenance(", StringComparison.Ordinal)
                  && !nachlauf.Contains("ListMySubtitlesAsync(", StringComparison.Ordinal)
                  && !nachlauf.Contains("ListMyPublishedSubtitlesAsync(", StringComparison.Ordinal)
                  && !nachlauf.Contains("DeleteMySubtitleAsync(", StringComparison.Ordinal),
                "SR-12 (6): der Upload-Nachlauf ruft den Vertrag und keinen Client mehr",
                nachlauf.Length == 0 ? "Nachlauf nicht gefunden" : "0 Direktaufrufe");

            // (7) Auch die Diagnose (`CountMySubtitles`) geht ueber den Vertrag — sie war der letzte Weg
            //     mit eigenem Client und Zugang aus der Plugin-Konfiguration.
            string diagnose = File.ReadAllText(Path.Combine(plugin, "Api", "ScribePostprocessController.cs"));
            Check(diagnose.Contains("SourceRegistry.BuildMaintenance(", StringComparison.Ordinal)
                  && !diagnose.Contains("ListMySubtitlesPageAsync(", StringComparison.Ordinal)
                  && !diagnose.Contains("new ScribeApiClient(", StringComparison.Ordinal)
                  && !diagnose.Contains("cfg.ApiKey", StringComparison.Ordinal)
                  && !diagnose.Contains("cfg.Username", StringComparison.Ordinal),
                "SR-12 (7): CountMySubtitles fragt den Vertrag, nicht mehr den Client",
                diagnose.Contains("new ScribeApiClient(", StringComparison.Ordinal) ? "eigener Client gefunden" : "0 Direktaufrufe");
        }
        finally
        {
            try { Directory.Delete(dataDir, true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// SR-13 / SR-13_T: die Selbstauskunft der Quellen — Form, Anbieter, Inhalt und der Weg der
    /// Statusseite. Sieben Pruefungen, kein Netz: der Handler haelt die Anfragen fest und antwortet mit
    /// 200 und einem Rumpf, der niemandem etwas verspricht.
    /// </summary>
    /// <param name="root">Repo-Wurzel.</param>
    /// <param name="plugin">Pfad des Plugin-Projekts.</param>
    private static void Selbstauskunft(string root, string plugin)
    {
        // (1) Eigener Vertrag, genau zwei Mitglieder, in der Datei der schmalen Vertraege.
        var vertrag = typeof(ISourceStatus);
        var mitglieder = vertrag.GetMembers()
            .Where(m => m.DeclaringType == vertrag)
            .Where(m => m is not System.Reflection.MethodInfo mi || !mi.IsSpecialName)
            .Select(m => m.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        // SR-13 hat das LIVE-Kontingent dazugetan: die Laufsteuerung braucht es frisch, die Kachel darf
        // eine zwischengespeicherte Zahl zeigen.
        // SR-22 hat den Anzeigenamen dazugetan: die Balken je Quelle beschriften sich aus der
        // Selbstauskunft, nicht aus einer zweiten Namensliste in der Oberflaeche.
        // SR-47 hat das eigene Zeitlimit je Ampel dazugetan.
        Check(mitglieder.SequenceEqual(new[] { "Key", "Name", "QuotaAsync", "StatusAsync", "StatusTimeout" })
              && File.ReadAllText(Path.Combine(plugin, "Sources", "MaintenanceContract.cs")).Contains("interface ISourceStatus", StringComparison.Ordinal),
            "SR-13/SR-13 (1): ISourceStatus traegt Key, Name, StatusAsync, QuotaAsync und StatusTimeout — neben der Konto-Pflege, nicht darin",
            string.Join(", ", mitglieder));

        // (2) JEDE Quelle kann sie beantworten — auch die ohne Konto.
        var context = new SourceEngineContext(new HttpClient(), NullLogger.Instance, TimeProvider.System);
        var registry = SourceRegistry.BuildStatus(context, new PluginConfiguration());
        var anbieter = registry.Status.Select(s => s.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        // SR-29 (Betreiberbefund 20.12.2026: „Ja Connections ampel nachziehen"): addic7ed.com hat
        // jetzt seine eigene Kachel — der Statusblock der Seite fuehrt neun Lichter, in Sitzreihenfolge
        // (SR-30). Die Ampel ist die Erreichbarkeit der Seite: kein Konto, kein Schluessel.
        Check(anbieter.SequenceEqual(new[] { "addic7ed", "moviesubtitles", "os", "subdl", "subf2m", "subsource", "tvsubtitles", "wyzie", "yts" }),
            "SR-29: die neun Quellen mit eigener Ampel melden sich selbst (subsource, subf2m, addic7ed, tvsubtitles, yts, moviesubtitles, subdl, os, wyzie)",
            anbieter.Length == 0 ? "keine" : string.Join(", ", anbieter));

        // (3) Eine Quelle ohne Konto antwortet mit einem gruenen Licht — echt gemessen, mit eigenem Handler.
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
              // ST-34: die Zeile nennt den ZUSTAND — „erreichbar (HTTP 200)" sagte den Code
              // mit, obwohl er nichts zu sagen hat.
              && tvstLicht.Message.Contains("reachable", StringComparison.Ordinal),
            "SR-13 (3): eine Quelle ohne Konto sagt 'reachable' — ohne Zugangsdaten, Kachel heisst tvst",
            tvstLicht is null ? "kein Licht" : tvstLicht.Key + ": " + tvstLicht.Message);

        // (4) Und die Quelle MIT Konto nimmt ihren Schluessel aus der eigenen Datei.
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
                "SR-13 (4): die Selbstauskunft fragt mit dem Schluessel aus sources/subdl.json",
                kontoFänger.Urls.Count == 0 ? "keine Anfrage gesehen" : "aus der Datei");

            // (5) Die Antwort traegt nur neutrale Daten — kein Zugang, keine URL.
            var antwort = subdl?.StatusAsync(CancellationToken.None).GetAwaiter().GetResult();
            string alles = string.Join(
                " | ",
                (antwort?.Lights ?? Array.Empty<SourceStatusLight>()).Select(l => l.Key + ":" + l.Label + ":" + l.Message));
            Check(!alles.Contains(PruefKey, StringComparison.Ordinal)
                  && !alles.Contains("http", StringComparison.OrdinalIgnoreCase)
                  && antwort is not null
                  && antwort.Lights.Count == 2,
                "SR-13 (5): die Antwort nennt weder Schluessel noch Adresse — nur Lichter und Klartext",
                antwort is null ? "keine Antwort" : antwort.Lights.Count + " Lichter");

            // (6) Die Statusseite baut keinen Client und liest keinen Zugang aus der Konfiguration.
            string seite = File.ReadAllText(Path.Combine(plugin, "Api", "ScribeStatusController.cs"));
            Check(seite.Contains("SourceRegistry.BuildStatus(", StringComparison.Ordinal)
                  && !seite.Contains("new ScribeApiClient(", StringComparison.Ordinal)
                  && !seite.Contains("cfg.ApiKey", StringComparison.Ordinal)
                  && !seite.Contains("cfg.Username", StringComparison.Ordinal)
                  && !seite.Contains("cfg.Password", StringComparison.Ordinal),
                "SR-13 (6): die Statusseite fragt die Quellen und baut keinen Client mehr");

            // (7) Und im GANZEN Plugin liest ausserhalb von Sources/ niemand mehr ein Quellen-Zugangsdatum
            //     aus der Konfiguration; das Kontingent kommt aus der Quelldatei, der Registrator setzt nichts.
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
                "SR-13 (7): ausserhalb von Sources/ liest keine Datei mehr ein Quellen-Zugangsdatum aus der Konfiguration",
                treffer.Count == 0 ? "0 Treffer" : string.Join(", ", treffer.Take(3)));
        }
        finally
        {
            try { Directory.Delete(dataDir, true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// SR-01/SR-12/SR-13 / SR-01_T: der Koordinator arbeitet ohne Quellenwissen — Kurzname aus den
    /// Faehigkeiten, Kontobuchhaltung und Kontingent ueber die schmalen Vertraege. Sechs Pruefungen.
    /// </summary>
    /// <param name="root">Repo-Wurzel.</param>
    /// <param name="plugin">Pfad des Plugin-Projekts.</param>
    private static void Koordinator(string root, string plugin)
    {
        var context = new SourceEngineContext(new HttpClient(), NullLogger.Instance, TimeProvider.System);
        var registry = SourceRegistry.Build(context, new PluginConfiguration());
        var kurz = registry.Engines.ToDictionary(
            e => e.Capabilities.Key,
            e => e.Capabilities.Short,
            StringComparer.Ordinal);

        // (1) Der Kurzname kommt aus den Faehigkeiten; leer heisst: der volle Schluessel.
        Check(kurz.TryGetValue("tvsubtitles", out string? tvst) && tvst == "tvst"
              && kurz.TryGetValue("subdl", out string? subdl) && subdl == "subdl"
              && kurz.TryGetValue("moviesubtitles", out string? mst) && mst == "moviesubtitles",
            "SR-01 (1): die Quelle sagt ihren Kurznamen selbst — subdl und moviesubtitles fallen auf den Schluessel zurueck",
            string.Join(", ", kurz.Select(k => k.Key + "=" + k.Value)));

        // (2) Und die Weiche im Koordinator ist weg.
        string upload = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        string pack = File.ReadAllText(Path.Combine(plugin, "Pipeline", "SeasonPackCoordinator.cs"));
        Check(!upload.Contains("== PackEntity.TvSubtitlesSource ?", StringComparison.Ordinal)
              && !pack.Contains("== PackEntity.TvSubtitlesSource ?", StringComparison.Ordinal)
              && upload.Contains("Capabilities.Short", StringComparison.Ordinal)
              && pack.Contains("Capabilities.Short", StringComparison.Ordinal),
            "SR-01 (2): kein Quellenvergleich fuer den Kurznamen mehr — beide Dateien fragen die Faehigkeiten");

        // (3) Kontobuchhaltung im Koordinator laeuft ueber den zweiten Vertrag.
        Check(upload.Contains(".Maintenance", StringComparison.Ordinal)
              && pack.Contains(".Maintenance", StringComparison.Ordinal)
              && !upload.Contains("_api.ListMySubtitlesAsync", StringComparison.Ordinal)
              && !upload.Contains("_api.ListMyPublishedSubtitlesAsync", StringComparison.Ordinal)
              && !pack.Contains("_api.ListMySubtitlesAsync", StringComparison.Ordinal)
              && !pack.Contains("_api.ListMyPublishedSubtitlesAsync", StringComparison.Ordinal),
            "SR-12 (3): die Listen kommen aus der Konto-Pflege — 0 Direktaufrufe in beiden Koordinatoren");

        // (4) Kontingent ueber den Status-Vertrag, und nirgends mehr direkt.
        string dl = File.ReadAllText(Path.Combine(plugin, "Pipeline", "DownloadPipeline.cs"));
        Check(upload.Contains(".QuotaAsync(", StringComparison.Ordinal)
              && dl.Contains(".QuotaAsync(", StringComparison.Ordinal)
              && !upload.Contains("_api.ReadQuotaAsync", StringComparison.Ordinal)
              && !dl.Contains("_api.ReadQuotaAsync", StringComparison.Ordinal),
            "SR-13 (4): das LIVE-Kontingent kommt aus dem Status-Vertrag — 0 Direktaufrufe");

        // (5) Und der Weg dorthin fragt nur, wer ein Kontingent fuehrt: mit Handler gemessen.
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
            // SR-24: seit die fuenfte Quelle ebenfalls ein lesbares Kontingent fuehrt, ist „die erste mit
            // CanQuota" nicht mehr eindeutig — hier wird ausdruecklich SubDL gefragt (sein /me).
            var antwort = quotaRegistry.QuotaAsync(SubdlEngine.SourceKey, forDownload: false, CancellationToken.None).GetAwaiter().GetResult();
            Check(antwort.State == SourceQuotaState.Unreadable
                  && fänger.Urls.Count > 0
                  && fänger.Urls.All(u => u.Contains("/api/v2/me", StringComparison.Ordinal))
                  && fänger.Urls.All(u => u.Contains("api_key=" + PruefKey, StringComparison.Ordinal)),
                "SR-13 (5)/SR-24: gefragt wird die Quelle, die das Kontingent fuehrt (SubDLs /me), mit dem Schluessel aus der Quelldatei",
                antwort.State + ", " + fänger.Urls.Count + " Anfrage(n)");

            // (6) Eine Quelle ohne Konto fuehrt kein Kontingent — sie sagt das, statt zu antworten.
            var tvstQuota = SourceRegistry.BuildStatus(quotaContext, new PluginConfiguration())
                .Status.First(s => s.Key == TvstEngine.SourceKey)
                .QuotaAsync(forDownload: false, CancellationToken.None).GetAwaiter().GetResult();
            Check(tvstQuota.State == SourceQuotaState.Unreadable
                  && tvstQuota.Reason == "this source keeps no quota",
                "SR-13 (6): tvst fuehrt kein Kontingent und sagt genau das",
                tvstQuota.Reason ?? "?");
        }
        finally
        {
            try { Directory.Delete(dataDir, true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// SR-14 / SR-14_T: die Titel-Anlage als Teil des Sende-Auftrags — Vertragsform, die beiden
    /// store-freien Nachschlagewege, und die Quelle, die das gar nicht kann. Fuenf Pruefungen.
    /// </summary>
    /// <param name="root">Repo-Wurzel.</param>
    /// <param name="plugin">Pfad des Plugin-Projekts.</param>
    private static void TitelAnlage(string root, string plugin)
    {
        // (1) Der Vertrag: die Frage steht im Auftrag, die Antwort daneben — und die beiden Abkuerzungen
        //     (Resolved/Settled) sagen genau, was der Ablauf damit entscheiden darf.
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
            "SR-14 (1): EnsureTitle + DryRun im Auftrag, Title in der Antwort; nur Angelegt/Bereit ist 'bereit', nur 'ohne Kennung' ist 'entschieden'");

        // (2) Die Quelle, die keine Titel anlegt, sagt das — und haelt den Versand nicht auf.
        var subdl = new SubdlEngine(new ScribeApiClient(new HttpClient()), SourceEngineContextOnly(), seasonPacks: true);
        var subdlAntwort = subdl.SendAsync(
                new SourceSendRequest { EnsureTitle = true, Language = "xx-unknown" },
                CancellationToken.None)
            .GetAwaiter().GetResult();
        Check(subdlAntwort.Title.State == SourceTitleState.NotAskable
              && subdlAntwort.Title.Reason is { Length: > 0 },
            "SR-14 (2): SubDL antwortet NotAskable statt Titel zu erfinden",
            subdlAntwort.Title.State + ": " + (subdlAntwort.Title.Reason ?? "?"));

        // (3) Die beiden Nachschlagewege kennen unseren Bestand nicht — Grenzregel (a).
        var mstLookup = File.ReadAllText(Path.Combine(plugin, "Api", "Endpoints", "MsubMovieLookup.cs"));
        var tvstLookup = File.ReadAllText(Path.Combine(plugin, "Api", "Endpoints", "TvstShowLookup.cs"));
        Check(new[] { mstLookup, tvstLookup }.All(t =>
                  !t.Contains("Registry", StringComparison.Ordinal)
                  && !t.Contains("Pipeline.", StringComparison.Ordinal)
                  && t.Contains("SourceTitleState", StringComparison.Ordinal)),
            "SR-14 (3): beide Nachschlagewege sind store-frei und antworten in den neutralen Zustaenden");

        // (4) Beide Engines fragen sie, und ein Trockenlauf legt nichts an.
        var mstEngine = File.ReadAllText(Path.Combine(plugin, "Sources", "Msub", "MsubEngine.cs"));
        var tvstEngine = File.ReadAllText(Path.Combine(plugin, "Sources", "Tvst", "TvstEngine.cs"));
        Check(mstEngine.Contains("MsubMovieLookup(", StringComparison.Ordinal)
              && tvstEngine.Contains("TvstShowLookup(", StringComparison.Ordinal)
              && mstEngine.Contains("request.DryRun", StringComparison.Ordinal)
              && tvstEngine.Contains("request.DryRun", StringComparison.Ordinal),
            "SR-14 (4): mst und tvst legen im Auftrag an — und reichen den Trockenlauf durch");

        // (5) Im Trockenlauf gibt es kein Urteil: beide Wege antworten NotAskable, also entscheidet
        //     der Ablauf nichts (kein Paar wird geschlossen).
        Check(mstLookup.Contains("if (dryRun)", StringComparison.Ordinal)
              && tvstLookup.Contains("if (dryRun)", StringComparison.Ordinal)
              && mstLookup.Split("SourceTitleState.NotAskable").Length - 1 >= 2
              && tvstLookup.Split("SourceTitleState.NotAskable").Length - 1 >= 2,
            "SR-14 (5): der Trockenlauf legt nichts an und entscheidet nichts");
    }

    /// <summary>SR-14: ein Kontext fuer Pruefungen, die nur den Vertrag brauchen.</summary>
    /// <returns>Der Kontext.</returns>
    private static SourceEngineContext SourceEngineContextOnly()
        => new(new HttpClient(), NullLogger.Instance, TimeProvider.System);

    /// <summary>
    /// Ein Handler, der die angefragten Adressen festhaelt und ueberall 200 mit einem harmlosen Rumpf
    /// antwortet. Gemessen wird die ANFRAGE, nicht die Antwort.
    /// </summary>
    private sealed class StatusFänger : HttpMessageHandler
    {
        /// <summary>Gets die angefragten Adressen in der Reihenfolge des Aufrufs.</summary>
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
    /// SR-29: der Doppelgaenger von addic7ed.com. Er beantwortet die Namenssuche so, wie die echte
    /// Kette sie hinterlaesst — die Umleitung ist bereits gefolgt und die Antwort steht auf
    /// <c>/show/1245</c> — und die Staffeltafel mit dem gesicherten Koerper vom 20.12.2026. Kein Netz.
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

        /// <summary>Gets die angefragten Adressen in der Reihenfolge des Aufrufs.</summary>
        public List<string> Urls { get; } = new();

        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri?.ToString() ?? string.Empty;
            Urls.Add(url);

            if (url.Contains("/search.php?", StringComparison.Ordinal))
            {
                // SR-36: die Seite antwortet nicht immer mit einer Umleitung — bei mehrdeutigen Namen
                // kommt die flache Trefferliste. Genau dieser Fall wird hier nachgebildet.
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

                // Ein umleitender Handler hinterlaesst die ENDADRESSE; genau das bildet der Doppelgaenger
                // nach, damit der Code die Seriennummer so liest wie live.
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

            // SR-36: der Weg ueber die Trefferliste fragt die FOLGENSEITE (/serie/<slug>/<s>/<e>/<sprache>).
            // Sie traegt die Zeilen der Staffel; die Folge steht in der Adresse.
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
    /// Ein Handler, der die Login-Anfrage festhaelt. Antwortet mit 200 und einem Rumpf, der keine
    /// Auskunft gibt — die Pruefung misst die ANFRAGE, nicht die Antwort.
    /// </summary>
    private sealed class LoginFänger : HttpMessageHandler
    {
        /// <summary>Gets der formkodierte Rumpf der ersten Anfrage an <c>/login</c>.</summary>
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
    /// Die vierte Quelle IM LAUF: der Auftrag trägt ihre zwei Felder, der Provider-Wert bindet an den
    /// Engine-Schlüssel, die Frage-Reihenfolge nennt sie, ihr Endpunkt ist verdrahtet — und die Engine
    /// stellt ihre Anfrage wirklich (gezählter Fake, keine echte API, kein Upload, kein Abruf).
    /// </summary>
    /// <param name="root">Repo-Wurzel.</param>
    /// <param name="plugin">Pfad des Plugin-Projekts.</param>
    private static void VierteQuelleImLauf(string root, string plugin)
    {
        // (1) Der Auftrag trägt die zwei Felder, ohne seine Form zu ändern: keine Positionsparameter,
        //     Vorgaben leer/0. Bestehende Konstruktionen kompilieren damit unverändert.
        var leer = new SourceSendRequest();
        var parameter = typeof(SourceSendRequest).GetConstructors().Single().GetParameters();
        Check(parameter.Length == 0 && leer.MediaHash.Length == 0 && leer.MediaBytes == 0,
            "der Sende-Auftrag trägt MediaHash und MediaBytes als init-Felder — weiter ohne Positionsparameter",
            "Parameter=" + parameter.Length + ", MediaHash=\"" + leer.MediaHash + "\", MediaBytes=" + leer.MediaBytes);

        // (2) Die vierte Quelle reicht beide in ihre Abgabe (moviehash/moviebytesize) und rät nichts,
        //     wenn sie fehlen; unser Bestands-Hash in falscher Form geht NICHT als moviehash hinaus.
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
            "die vierte Quelle schickt moviehash/moviebytesize, wenn sie da sind — fehlt etwas, bleibt es leer statt geraten",
            "mit=" + (mitHash.MovieHash ?? "<null>") + "/" + mitHash.MovieSize
            + " ohne=" + (ohne.MovieHash ?? "<null>") + "/" + (ohne.MovieSize?.ToString() ?? "<null>")
            + " fremd=" + (fremd.MovieHash ?? "<null>") + "/" + fremd.MovieSize);

        // (3) Der Lauf setzt beide Werte im Auftrag: den oshash aus dem Bestand (derselbe Hash, den
        //     ContentHashRegistry/OshashCache führt) und die Dateigröße aus der Datei selbst.
        string upload = File.ReadAllText(Path.Combine(plugin, "Pipeline", "UploadPipeline.cs"));
        // CF-23: der Zweig „OpenSubtitles => SendAsync(" ist weg — die vierte Quelle nimmt den
        // allgemeinen Weg, und die beiden Felder haengen an der Faehigkeit `SendsMediaHash`.
        Check(!upload.Contains("Configuration.SubtitleProvider.OpenSubtitles => SendAsync(", StringComparison.Ordinal)
              && upload.Contains("MediaHash = caps.SendsMediaHash ? mediaHash ?? string.Empty : string.Empty", StringComparison.Ordinal)
              && upload.Contains("MediaBytes = caps.SendsMediaHash ? MediaLength(mediaPath) : 0", StringComparison.Ordinal)
              && upload.Contains("private static long MediaLength(string? mediaPath)", StringComparison.Ordinal),
            "der Lauf setzt MediaHash (oshash aus dem Bestand) und MediaBytes (Dateilänge) im Auftrag an die vierte Quelle — über ihre Faehigkeit, ohne eigenen Zweig");

        // (4) Das Enum wächst am ENDE: die bestehenden Zahlen bleiben, wo sie waren.
        Check((int)SubtitleProvider.Subdl == 0 && (int)SubtitleProvider.TvSubtitles == 1
              && (int)SubtitleProvider.MovieSubtitles == 2 && (int)SubtitleProvider.OpenSubtitles == 3,
            "die vierte Quelle steht am ENDE des Enums — die drei bestehenden Zahlen sind unverändert",
            "Subdl=" + (int)SubtitleProvider.Subdl + ", TvSubtitles=" + (int)SubtitleProvider.TvSubtitles
            + ", MovieSubtitles=" + (int)SubtitleProvider.MovieSubtitles
            + ", OpenSubtitles=" + (int)SubtitleProvider.OpenSubtitles);

        // (5) Die Bindung Provider-Wert -> Engine-Schlüssel ist EIN Name, an EINER Stelle gebildet
        //     (Provenance), und die Registry findet die Engine genau darüber.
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
            "Provider-Wert und Engine-Schlüssel sind derselbe Name — der Lauf findet die Engine über die Registry, nicht über einen Namensvergleich",
            "Provenance=" + schluessel + ", Registry=" + (registry.ByKey(schluessel)?.Capabilities.Key ?? "<null>"));

        // (6) Die Frage-Reihenfolge nennt sie in JEDER Medienart und auch dann, wenn der Bestand nur
        //     die alte Zwei-Werte-Einstellung oder eine kurze Liste führt — am Ende, hinter den drei.
        var reiheFilm = SourceOrder.Sequence(config, isSeries: false);
        var reiheSerie = SourceOrder.Sequence(config, isSeries: true);
        var kurze = new PluginConfiguration { SourceOrderList = "subdl" };
        var reiheKurz = SourceOrder.Sequence(kurze, isSeries: false);
        // : relative Plätze statt End-Indizes — die Aussage ist „yts vor moviesubtitles",
        // nicht „yts auf Platz fünf von sieben".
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

        // (Der gespeicherte Lauf nennt moviesubtitles zuerst — dort bleibt es vorn; die Aussage
        // „vor moviesubtitles" gilt fuer die Quelle, die eine Liste NICHT nennt, siehe .)
        Check(Pos(reiheFilm, SubtitleProvider.Yts) >= 0
              && Pos(reiheFilm, SubtitleProvider.Yts) < Pos(reiheFilm, SubtitleProvider.OpenSubtitles)
              && Pos(reiheFilm, SubtitleProvider.Subf2m) < Pos(reiheFilm, SubtitleProvider.Yts)
              && !reiheSerie.Contains(SubtitleProvider.Yts)
              && Pos(reiheKurz, SubtitleProvider.Yts) < Pos(reiheKurz, SubtitleProvider.OpenSubtitles)
              && reiheFilm.LastOrDefault() == SubtitleProvider.Wyzie
              && reiheSerie.LastOrDefault() == SubtitleProvider.Wyzie
              && reiheKurz.LastOrDefault() == SubtitleProvider.Wyzie
              && reiheFilm.Count == 8 && reiheSerie.Count == 7 && reiheKurz.Count == 8,
            "SR-29/SR-29: die fuenfte Quelle steht in der Frage-Reihenfolge jedes Laufs auf ihrem Sitz — vor moviesubtitles und opensubtitles; yts-subs.com traegt keine Serien und fehlt dort",
            "film=" + string.Join(",", reiheFilm) + " serie=" + string.Join(",", reiheSerie)
            + " liste=subdl → " + string.Join(",", reiheKurz));

        // (7) Der Lauf nimmt eine Quelle auf, wenn ihr Schalter an ist UND ihr Endpunkt verdrahtet ist
        //     (DownloadQueryOrder). Beides mit den ECHTEN Bausteinen nachgebaut.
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
            "der Lauf fragt die vierte Quelle: ihr Schalter ist an und ihr Endpunkt steht im Katalog",
            "Reihe=" + string.Join(",", laufReihe));

        // (8) Und sie stellt die Anfrage wirklich: ein gezählter Fake beantwortet die Suche, der
        //     Verbraucher-Schlüssel kommt aus DIESER Datei, die Frage geht als imdb_id hinaus, und
        //     maschinenübersetzte Untertitel sind ausgeschlossen (ai_translated=exclude).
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

            // : gefragt wird BREIT — mit den Zielsprachen des Laufs, nicht mit der einen
            // Sprache dieser Anfrage. Verengt wird erst nach dem Lesen.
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
                "die vierte Quelle wird GEFRAGT: eine Anfrage an ihre Suche, mit dem Schlüssel aus ihrer Datei und ohne maschinenübersetzte Untertitel",
                "Urls=" + string.Join(" | ", faenger.Urls));

            // : nur eine Quelle liefert BEIDE HI-Seiten in einer Antwort. Dort darf der Schluessel
            // das Merkmal tragen oder nicht, ohne dass zwei Abrufe entstehen — bei den anderen nicht.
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
                ": os und ss fuehren beide HI-Seiten in EINER Antwort, subdl und tvst trennen — der Schluessel folgt der Quelle",
                "os=" + osFaehig996.SearchSweepsBothHiSides + " subdl=" + subdlFaehig996.SearchSweepsBothHiSides
                + " ss=" + ssFaehig996.SearchSweepsBothHiSides + " tvst=" + tvstFaehig996.SearchSweepsBothHiSides);

            // : drei Faelle sollen aus dem Cache kommen — andere Sprache, HI-Seite, andere
            // Folge derselben Staffel. Sprache und HI deckt der breite Abruf; die Folge deckt nur die
            // Quelle ab, die die Staffel ALLEIN nimmt. Dort faellt die Folgennummer aus dem Schluessel.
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
                ": subdl, ss und f2m nehmen die Staffel allein — ohne Folge tragen zwei Folgen denselben Schluessel, tvst braucht die Folge",
                "subdl=" + subdlFaehig996.SearchTakesSeasonAlone + " ss=" + ssFaehig996.SearchTakesSeasonAlone
                + " f2m=" + f2mFaehig997.SearchTakesSeasonAlone + " tvst=" + tvstFaehig997.SearchTakesSeasonAlone);

            // , trocken: der Aufruf selbst wird geprüft — kein Netz, kein Kontingent. Ein
            // Aufzeichner steht hinter der Hülle und notiert, was die Engine wirklich zu sehen bekommt.
            // Eigener Ordner je Lauf: eine liegen gebliebene Ablage aus dem vorigen Lauf würde die
            // erste Frage schon bedienen und den Test stillschweigend entwerten.
            string trockenOrdner997 = Path.Combine(Path.GetTempPath(), "subdl-sources-997-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(trockenOrdner997);
            // : ein Behälter meldet seine Untertitel mit — sonst zählt die Statistik ihn als eine Datei.
            var behaelter998 = new Jellyfin.Plugin.SubScribe.Sources.SourceFetchAnswer(
                new byte[] { 1, 2, 3 }, "folge3.srt", "1", "h") { Status = 200, ContainerSubtitles = 10 };
            var einzeln998 = new Jellyfin.Plugin.SubScribe.Sources.SourceFetchAnswer(
                new byte[] { 1 }, "a.srt", "1", "h") { Status = 200 };
            Check(
                behaelter998.ContainerSubtitles == 10 && einzeln998.ContainerSubtitles == 0,
                ": ein Staffelpack meldet die Zahl seiner Untertitel mit, eine Einzeldatei meldet keine",
                "Behälter=" + behaelter998.ContainerSubtitles + " einzeln=" + einzeln998.ContainerSubtitles);

            // : der Probe-Endpunkt auf prod ruft dieselbe Funktion. Hier wird sie mit echten ZIPs
            // geprueft — ein Staffelpack (Abruf liefert EINE Folge), eine Einzeldatei, ein Koerper mit
            // HI und non-HI, und ein Behaelter, dessen Mitgliederzahl nur die Suche kennt.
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
            // Befund aus dem Lauf 13.12. 08:49: die Quelle meldete 1 (sie lieferte die entpackte Folge),
            // die Suche kannte 10 Mitglieder. Die 1 darf die 10 nicht verdecken.
            int einsGegenZehn998 = Jellyfin.Plugin.SubScribe.Pipeline.DownloadPipeline.SubtitleCountOf(
                versuch998 with { ContainerSubtitles = 1 },
                new Jellyfin.Plugin.SubScribe.Api.SubtitleCandidate { ReleaseName = "SHOW.S02", FullSeason = true, ContainerFileCount = 10 },
                folge998);
            Check(
                einsGegenZehn998 == 10,
                ": eine 1 aus der Quelle verdeckt die Mitgliederzahl aus der Suche nicht (1 + 10 => 10)",
                "gezaehlt=" + einsGegenZehn998);

            Check(
                staffelZahl == 10 && einzelZahl == 1 && paarZahl == 2 && tvstZahl == 8 && quelleZahl == 10,
                ": der Zaehler liest Behälter, Mitgliederzahl, Koerper — Staffel=10, einzeln=1, HI-Paar=2, tvst=8, Quelle=10",
                "Staffel=" + staffelZahl + " einzeln=" + einzelZahl + " Paar=" + paarZahl + " tvst=" + tvstZahl + " Quelle=" + quelleZahl);

            Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Attach(trockenOrdner997, null, LogLevelMode.Debug);
            var aufzeichner997 = new AufzeichnerQuelle();
            var gehuellt997 = new Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine(aufzeichner997, null, new[] { "DEU" });
            // Der ablaufende Lauf reicht den DATEINAMEN als Namen durch ("…S02E03…"). Genau daran
            // scheiterte die Staffelzeile im echten Lauf: ohne Weglassen des Namens trug jede Folge
            // einen eigenen Schluessel. Die Kennung vertritt den Titel.
            var folge3_997 = new SourceSearchRequest { Name = "Trockenserie.S02E03.1080p.mkv", OriginalName = "Trockenserie.S02E03.1080p.mkv", ImdbId = "tt1234567", IsSeries = true, Season = 2, Episode = 3, Languages = new[] { "DEU" }, OsHash = "hash-der-folge-3" };
            // Eigener Datei-Hash: genau der Fall aus dem Lauf — ohne das Weglassen des Hashes truege
            // jede Folge einen eigenen Schluessel und die Staffelzeile wuerde nie getroffen.
            var folge4_997 = folge3_997 with { Name = "Trockenserie.S02E04.1080p.mkv", OriginalName = "Trockenserie.S02E04.1080p.mkv", Episode = 4, OsHash = "hash-der-folge-4" };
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
                " trocken: zwei Folgen einer Staffel kosten EINEN Abruf, die Engine sieht keine Folge, jede Antwort trägt nur ihre eigene Folge (plus Staffelpack)",
                "Anfragen=" + aufzeichner997.Anfragen.Count + " Episode=" + (aufzeichner997.Anfragen.Count > 0 ? aufzeichner997.Anfragen[0].Episode?.ToString() ?? "null" : "—")
                + " Treffer3=" + antwort3_997.Candidates.Count + " Treffer4=" + antwort4_997.Candidates.Count
                + " Folgen4=" + string.Join(",", antwort4_997.Candidates.Select(k => k.Episode)));

            // SR-36: dieselbe Frage laeuft EINMAL. Zwei Aufrufer, ein Schluessel, eine Antwort —
            // sonst zahlt jeder zweite Arbeiter eine Anfrage fuer dieselbe Frage (im Produktionslauf
            // 20.12.2026 zweimal "The Hunger Games" innerhalb von 1,7 s).
            var langsam1119 = new LangsameQuelle();
            var gehuellt1119 = new Jellyfin.Plugin.SubScribe.Sources.CachedSearchEngine(langsam1119, null, new[] { "DEU" });
            var anfrage1119 = new SourceSearchRequest
            {
                ImdbId = "tt" + Guid.NewGuid().ToString("N")[..7],
                Name = "Die Matrix",
                Languages = new[] { "DEU" },
            };
            Task<SourceSearchAnswer> lauf1 = gehuellt1119.SearchAsync(anfrage1119, CancellationToken.None);
            Task<SourceSearchAnswer> lauf2 = gehuellt1119.SearchAsync(anfrage1119, CancellationToken.None);
            Task.WaitAll(lauf1, lauf2);
            Check(
                langsam1119.Aufrufe == 1,
                "SR-36: zwei gleichzeitige Aufrufer mit demselben Schluessel kosten EINE Anfrage — der zweite wartet auf die laufende Antwort",
                "Aufrufe der Quelle=" + langsam1119.Aufrufe);
            Check(
                lauf1.Result.Candidates.Count == 1
                && lauf2.Result.Candidates.Count == 1
                && !ReferenceEquals(lauf1.Result, null)
                && string.Equals(lauf1.Result.Candidates[0].ReleaseName, lauf2.Result.Candidates[0].ReleaseName, StringComparison.Ordinal),
                "SR-36: beide Aufrufer bekommen dieselbe verengte Antwort — keine leere und keine fremde",
                "Treffer1=" + lauf1.Result.Candidates.Count + " Treffer2=" + lauf2.Result.Candidates.Count);

            // (9) Das Kontingent ist je Quelle eindeutig: die Vorgabe des Laufs bleibt SubDLs Antwort,
            //     und nach dem Schlüssel gefragt antwortet die vierte Quelle selbst (/infos/user).
            int vorher = faenger.Urls.Count;
            var vorgabe = osRegistry.QuotaAsync(forDownload: true, CancellationToken.None).GetAwaiter().GetResult();
            bool vorgabeFragteOs = faenger.Urls.Skip(vorher).Any(u => u.Contains("/infos/user", StringComparison.Ordinal));
            var osKontingent = osRegistry
                .QuotaAsync(OsEngine.SourceKey, forDownload: true, CancellationToken.None)
                .GetAwaiter().GetResult();
            Check(!vorgabeFragteOs
                  && osKontingent.State == SourceQuotaState.Available
                  && osKontingent.Limit == 20
                  && osKontingent.Remaining == 15
                  && faenger.Urls.Any(u => u.Contains("/infos/user", StringComparison.Ordinal)),
                "das Kontingent ist je Quelle abfragbar: die Vorgabe des Laufs bleibt SubDLs Antwort, 'os' antwortet selbst",
                "Vorgabe=" + vorgabe.State + " os=" + osKontingent.State
                + "/" + osKontingent.Remaining + " von " + osKontingent.Limit
                + " [kontingent-quelle=" + string.Join(" | ", faenger.Urls.Skip(vorher)) + "]");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// Ein Fake für die Schnittstelle der vierten Quelle: er zeichnet Adresse und <c>Api-Key</c> jeder
    /// Anfrage auf und antwortet auf die Suche mit einem Treffer, auf <c>/infos/user</c> mit einem Konto.
    /// Kein Netz, kein Abruf, kein Upload.
    /// </summary>
    private sealed class OsSuchFaenger : HttpMessageHandler
    {
        /// <summary>Gets die angefragten Adressen in der Reihenfolge des Aufrufs.</summary>
        public List<string> Urls { get; } = new();

        /// <summary>Gets der <c>Api-Key</c> jeder Anfrage.</summary>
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
    /// SR-15: die Sprachauskunft der Quelle — beide Richtungen, geschlossene Liste oder offen, und der
    /// Ablauf fragt die Quelle statt den Client beim Namen.
    /// </summary>
    /// <param name="root">Wurzel des Baums.</param>
    /// <param name="plugin">Das Plugin-Verzeichnis.</param>
    private static void Sprachauskunft(string root, string plugin)
    {
        string[] keys = { "subdl", "tvsubtitles", "moviesubtitles" };
        var ohneAuskunft = keys.Where(k => SourceLanguages.Voice(k) is null).ToList();
        Check(ohneAuskunft.Count == 0,
            "SR-15: jede Quelle gibt eine Sprachauskunft her (zwei Richtungen und die Liste)",
            ohneAuskunft.Count == 0
                ? string.Join(", ", keys.Select(k =>
                    k + ":"
                    + SourceLanguages.Voice(k)!.ToSite("DEU")
                    + "/"
                    + (SourceLanguages.Voice(k)!.Supported is null ? "offen" : SourceLanguages.Voice(k)!.Supported!.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))))
                : "fehlt: " + string.Join(", ", ohneAuskunft));

        // Die beiden Seiten fuehren eine geschlossene Liste, SubDL keine — und „keine Liste" ist NICHT
        // dasselbe wie „leere Liste": die leere wuerde jede Sendung schliessen.
        var tvst = SourceLanguages.Voice("tvsubtitles")!;
        var mst = SourceLanguages.Voice("moviesubtitles")!;
        var subdl = SourceLanguages.Voice("subdl")!;
        Check(tvst.Supported is { Count: > 0 } && mst.Supported is { Count: > 0 } && subdl.Supported is null,
            "SR-15: die beiden Seiten fuehren eine geschlossene Liste, SubDL keine (null, nicht leer)",
            "tvst=" + (tvst.Supported?.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null")
            + " mst=" + (mst.Supported?.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null")
            + " subdl=" + (subdl.Supported?.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "offen"));

        // Eine Sprache, die die Seite nicht fuehrt, wird verneint; die offene Quelle verneint nie.
        Check(!SourceLanguages.NimmtSprache("tvsubtitles", "HIN")
              && !SourceLanguages.NimmtSprache("moviesubtitles", "HIN")
              && SourceLanguages.NimmtSprache("tvsubtitles", "DEU")
              && SourceLanguages.NimmtSprache("subdl", "HIN")
              && SourceLanguages.NimmtSprache("gibtesnicht", "HIN"),
            "SR-15: nimmt diese Quelle diese Sprache an? Die Seiten sagen bei Unbekanntem nein, die offene Quelle und ein unbekannter Schluessel nie",
            "tvst(HIN)=" + SourceLanguages.NimmtSprache("tvsubtitles", "HIN")
            + " tvst(DEU)=" + SourceLanguages.NimmtSprache("tvsubtitles", "DEU")
            + " subdl(HIN)=" + SourceLanguages.NimmtSprache("subdl", "HIN"));

        // Die Gegenrichtung liefert die Schreibweise des Bestandes (UP-36) — und raet nicht.
        Check(tvst.FromSite("gr") == "GRE"
              && tvst.FromSite("cz") == "CZE"
              && tvst.FromSite("jp") == "JPN"
              && tvst.FromSite("gibtsnicht") is null
              && tvst.ToSite("GRE") == "gr",
            "SR-15: der Rueckweg liefert das ISO-Kennzeichen des Bestandes, Unbekanntes ergibt null",
            "gr→" + (tvst.FromSite("gr") ?? "<null>")
            + " cz→" + (tvst.FromSite("cz") ?? "<null>")
            + " GRE→" + (tvst.ToSite("GRE") ?? "<null>")
            + " unbekannt→" + (tvst.FromSite("gibtsnicht") ?? "<null>"));

        // Der Ablauf nennt keinen Client mehr, wenn er eine Sprache pruefen will.
        var ablauf = Directory.GetFiles(Path.Combine(plugin, "Pipeline"), "*.cs", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(Path.Combine(plugin, "ScheduledTasks"), "*.cs", SearchOption.AllDirectories))
            .ToList();
        var clientTreffer = ablauf
            .Where(f => File.ReadAllText(f).Contains("Client.SiteLanguage(", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToList();
        Check(clientTreffer.Count == 0,
            "SR-15: der Ablauf fragt die Sprachauskunft der Quelle, nicht die Tafel eines Clients",
            clientTreffer.Count == 0
                ? "0 Treffer in " + ablauf.Count + " Datei(en)"
                : string.Join(", ", clientTreffer));
    }

    /// <summary>
    /// CF-15: der abgelegte Wert eines Geheimfelds kommt auf Verlangen heraus — und nur dann, nur fuer
    /// ein echtes Geheimfeld. Der eigene Weg nennt im Log Quelle und Feld, nie den Wert.
    /// </summary>
    /// <param name="plugin">Der Wurzelordner des Plugins im Repo.</param>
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
                "CF-15: der abgelegte Wert eines Geheimfelds kommt auf Verlangen heraus",
                wert ?? fehler);

            (string? unbekannt, string? grund) = SourceSettingsView.RevealSecret(engine, ordner, "gibtesnicht");
            Check(unbekannt is null && !string.IsNullOrEmpty(grund),
                "CF-15: ein unbekanntes Feld wird abgewiesen",
                grund);

            (string? offen, string? grundZwei) =
                SourceSettingsView.RevealSecret(engine, ordner, SubdlEngine.FieldUploadEnabled);
            Check(offen is null && (grundZwei?.Contains("not a secret", StringComparison.Ordinal) ?? false),
                "CF-15: ein gewoehnliches Feld wird abgewiesen — der Weg ist kein allgemeines Lesetor",
                grundZwei);

            string controller = File.ReadAllText(Path.Combine(plugin, "Api", "SourceSettingsController.cs"));
            string sicht = File.ReadAllText(Path.Combine(plugin, "Api", "SourceSettingsView.cs"));
            Check(controller.Contains("[HttpGet(\"Sources/{key}/secret/{field}\")]", StringComparison.Ordinal)
                  && controller.Contains("secret shown for the length of one press: {Source}/{Field}", StringComparison.Ordinal)
                  && sicht.Contains("feld.IsSecret ? null : settings.Text(feld.Key)", StringComparison.Ordinal),
                "CF-15: ein eigener Weg liefert den Wert, das Log nennt Quelle und Feld — die Liste traegt weiter nichts",
                "Route + Logvorlage + Maskierung in der Liste");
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

        // SR-36 / SR-38 (Betreiberanweisung 24.12.2026: "1 und 3"): addic7ed merkt sich, was die
        // Seite selbst genannt hat, und laesst einen Titel nach zwei leeren Antworten fuer den Rest des
        // Laufs in Ruhe. Fuer SR-36 haengt der Pruefstand das Regal ein, wie der Betrieb es tut.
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
                "SR-36: die flache Trefferliste nennt nur den Slug — er wird gemerkt, und drei Folgen "
                + "zahlen EINE Suche statt drei (eine Suche, drei Folgenseiten)",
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
                "SR-38: zweimal leer und der Titel ist fuer diesen Lauf erledigt — vier Folgen, zwei "
                + "Anfragen, kein Fehler",
                a7edFragen1155 + " Anfrage(n)");
        }
        finally
        {
            Jellyfin.Plugin.SubScribe.Api.ApiSearchCache.Clear();

            // Das Regal wieder abschalten: der Betrieb haengt es beim Start ein, dieser Block nur fuer
            // seine beiden Pruefungen — sonst liefen alle folgenden Quellenpruefungen mit Zwischenspeicher.
            System.Reflection.FieldInfo? a7edRegalFeld = typeof(Jellyfin.Plugin.SubScribe.Api.ApiSearchCache)
                .GetField("_db", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            (a7edRegalFeld?.GetValue(null) as System.Data.Common.DbConnection)?.Dispose();
            a7edRegalFeld?.SetValue(null, null);
        }

        // -----------------------------------------------------------------------------------------
        // (i) ST-27: Bereitschaft liest die Quellen-Karte, nicht die leeren Altfelder.
        // -----------------------------------------------------------------------------------------
        Console.WriteLine("(i) ST-27: Bereitschaft liest die Quellen-Karte, nicht die leeren Altfelder");

        string bereitDir = Path.Combine(Path.GetTempPath(), "sub-scribe-bereit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(bereitDir, "sources"));
        Func<string?> vorherBereit = SourceSwitches.DataFolder;
        SourceSwitches.DataFolder = () => bereitDir;
        try
        {
            // (1) Karte voll, Altfelder leer.
            QuelleSchreiben(bereitDir, SubdlEngine.SourceKey, SubdlEngine.Declared, new()
            {
                [SubdlEngine.FieldApiKey] = "api-key-aus-karte",
                [SubdlEngine.FieldAccount] = "konto@example.org",
                [SubdlEngine.FieldPassword] = "geheim-123",
            });
            var leerConfig = new PluginConfiguration { ApiKey = string.Empty, Username = string.Empty, Password = "***" };
            Check(SourceSwitches.ReadyForDownload("subdl", leerConfig)
                  && SourceSwitches.ReadyForUpload("subdl", leerConfig),
                "ST-27: Karte voll, Altfelder leer — SubDL ist fuer Download und Upload bereit");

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
                "ST-27: Karte fehlt, Altfelder gesetzt — der Rueckfall macht SubDL bereit");

            // (3) Weder Karte noch Altfelder gesetzt.
            var nichtsConfig = new PluginConfiguration { ApiKey = string.Empty, Username = string.Empty, Password = string.Empty };
            Check(!SourceSwitches.ReadyForDownload("subdl", nichtsConfig)
                  && !SourceSwitches.ReadyForUpload("subdl", nichtsConfig),
                "ST-27: weder Karte noch Altfelder gesetzt — SubDL ist in keiner Richtung bereit");
        }
        finally
        {
            SourceSwitches.DataFolder = vorherBereit;
            try { Directory.Delete(bereitDir, true); } catch (IOException) { }
        }

        // (4) Quelltext-Waechter: SourceSwitches liest SubDL-Zugang nur noch aus der Karte.
        string switchesQuelle = File.ReadAllText(Path.Combine(plugin, "Sources", "SourceSwitches.cs"));
        Check(!switchesQuelle.Contains("config.ApiKey", StringComparison.Ordinal)
              && !switchesQuelle.Contains("config.Username", StringComparison.Ordinal)
              && !switchesQuelle.Contains("config.Password", StringComparison.Ordinal),
            "ST-27: SourceSwitches liest SubDL-Zugang nur noch aus der Quellen-Karte, nicht aus den Altfeldern");
    }

    /// <summary>
    /// SR-32: die Seite von subsource.net im Kleinen — eine Titelsuche und eine Seite mit einer
    /// Einzelfolge und einem Staffel-Behälter. Die Namen sind die aus dem echten Lauf vom 30.11.2026,
    /// damit die Behälter-Erkennung an derselben Form gemessen wird und nicht an einer erfundenen.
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

        /// <summary>Gets wie oft die Titelsuche gefragt wurde.</summary>
        public int Suchen { get; private set; }

        /// <summary>Gets wie oft eine Seite gelesen wurde.</summary>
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


    /// <summary>ST-29: eine Quelldatei mit genau diesen Feldern schreiben (Pruefstand)</summary>
    private static void QuelleSchreiben(
        string dataDir, string key, IReadOnlyList<SourceField> schema, Dictionary<string, string> werte)
    {
        var alle = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var feld in schema)
        {
            if (feld.Key == SourceSwitches.UploadField) { alle[feld.Key] = "true"; }
            if (feld.Key == SourceSwitches.DownloadField) { alle[feld.Key] = "true"; }
            if (feld.Key == SourceSwitches.PacksField) { alle[feld.Key] = "true"; }
            if (feld.Key == SourceSwitches.ReportField) { alle[feld.Key] = "true"; }
            if (feld.Key == "preferSeasonZip") { alle[feld.Key] = "true"; }
        }

        foreach (var paar in werte) { alle[paar.Key] = paar.Value; }
        SourceSettingsFile.Save(dataDir, key, schema, alle);
    }


    /// <summary>SR-24: eine feste Uhr fuer das Betreiberbeispiel 13:22 -> 15:00.</summary>
    private sealed class FesteUhr902 : TimeProvider
    {
        private readonly DateTimeOffset _jetzt;

        public FesteUhr902(DateTimeOffset jetzt) => _jetzt = jetzt;

        public override DateTimeOffset GetUtcNow() => _jetzt;
    }
}
