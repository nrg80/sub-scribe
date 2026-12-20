// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the Free
// Software Foundation, either version 3 of the License, or (at your option) any
// later version. Sub Scribe is distributed WITHOUT ANY WARRANTY; without even
// the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.
//
// T176 / F-M450: reporting a broken subtitle to SubDL.
//
// WHY THE WIRING IS READ AND NOT ONLY THE TEXT. A correct report text that is never built protects
// nothing, and a report filed on a single observation is a complaint, not a diagnosis. The checks
// therefore cover the four things that can silently go wrong:
//
//   1. THE TEXT. Bare finding, no request, no measurement history — exactly the wording that was
//      agreed. The attribution names the plugin version only — no account, no login mail (F-M1116).
//   2. THE CATEGORY. Incomplete subtitle, wrong metadata, or "other" — decided by the finding, and
//      an unclassifiable finding is not reported at all.
//   3. FILING IN THE RUN THAT SAW IT. A defect is filed in the same run, without a second fetch;
//      ReportedUtc keeps a filing from repeating and a reported candidate is spent. A rate-limited
//      report stays open for the next run.
//   4. THE SWITCH. On by default, in the download quality gates, second to last — the runtime
//      tolerance stays the last field.
//
// Usage: dotnet run --project scripts/tests/reporting/reporting.csproj [repo-root]

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Data;
using Jellyfin.Plugin.SubScribe.Registry;
using Jellyfin.Plugin.SubScribe.Sources;
using Jellyfin.Plugin.SubScribe.Pipeline;

namespace ReportingRun;

internal static class ReportingRun
{
    private static int _checks;
    private static readonly List<string> Failures = new();

    private static void Check(bool ok, string what)
    {
        _checks++;
        Console.WriteLine((ok ? "  OK   " : "  FAIL ") + what);
        if (!ok)
        {
            Failures.Add(what);
        }
    }

    private static string Read(string root, string relative)
    {
        string path = Path.Combine(root, relative);
        return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
    }

    private static string? Comment(string? finding) =>
        BrokenSubtitleReports.Build("3767750-8689923", "Breaking.Bad.S04E01.Box.Cutter.WEB-DL", "en", finding,
            "12.1.12.343")?.Comment;

    private static int Main(string[] args)
    {
        string root = args.Length > 0 ? args[0] : ScribeRepoPaths.Root;
        string plugin = Path.Combine(root, "Jellyfin.Plugin.SubdlSync");

        // --- 1. the text ------------------------------------------------------
        string empty = Comment(BrokenSubtitleReports.EmptyPayload(0)) ?? string.Empty;
        Check(empty.StartsWith("Package 3767750-8689923 ('Breaking.Bad.S04E01.Box.Cutter.WEB-DL', EN) downloads with 0 bytes.",
                StringComparison.Ordinal),
            "an empty answer is named with the byte count, not described");
        Check(empty.Contains("Automated report by Sub Scribe (Jellyfin plugin) v12.1.12.343.", StringComparison.Ordinal)
              && !empty.Contains("account", StringComparison.OrdinalIgnoreCase),
            "the attribution carries the plugin version and no account name (F-M1116)");

        // F-M1116: keine Meldung nennt ein Konto — auch nicht an SubDL; die Seite kennt den Absender.
        string? ohneKonto = BrokenSubtitleReports.Build(
            "3767750-8689923", "Breaking.Bad.S04E01.Box.Cutter.WEB-DL", "en",
            BrokenSubtitleReports.NoCues, "12.1.12.343")?.Comment;
        Check(ohneKonto != null
              && ohneKonto.EndsWith("Automated report by Sub Scribe (Jellyfin plugin) v12.1.12.343.", StringComparison.Ordinal)
              && !ohneKonto.Contains("account", StringComparison.OrdinalIgnoreCase),
            "F-M1116: keine Meldung nennt ein Konto");

        Check((Comment(BrokenSubtitleReports.NoCues) ?? string.Empty).Contains(": no usable cues.", StringComparison.Ordinal),
            "a defective structure says what is wrong");
        Check((Comment(BrokenSubtitleReports.NonMonotonic) ?? string.Empty).Contains(": non-monotonic timestamps.", StringComparison.Ordinal),
            "backwards timestamps are named as such");
        Check((Comment(BrokenSubtitleReports.FewCues(7)) ?? string.Empty).Contains(": 7 cues.", StringComparison.Ordinal),
            "a stub is named with its cue count");
        Check((Comment(BrokenSubtitleReports.RuntimeMismatch(2433, 1290)) ?? string.Empty).Contains(": cue span 2433s vs. runtime 1290s.", StringComparison.Ordinal),
            "a runtime mismatch is named with both numbers");
        Check((Comment(BrokenSubtitleReports.WrongLanguage("EN")) ?? string.Empty)
                .StartsWith("Package 3767750-8689923 ('Breaking.Bad.S04E01.Box.Cutter.WEB-DL'): listed as EN, contains EN.", StringComparison.Ordinal),
            "a wrong language is named without repeating the language in the package line");

        // --- 2. the category --------------------------------------------------
        Check(BrokenSubtitleReports.Build("1-2", "r", "DE", BrokenSubtitleReports.EmptyPayload(0), "v")?.Category
              == BrokenSubtitleReports.CategoryIncomplete, "an empty package counts as an incomplete subtitle");
        Check(BrokenSubtitleReports.Build("1-2", "r", "DE", BrokenSubtitleReports.NoCues, "v")?.Category
              == BrokenSubtitleReports.CategoryIncomplete, "a defective structure counts as an incomplete subtitle");
        Check(BrokenSubtitleReports.Build("1-2", "r", "DE", BrokenSubtitleReports.RuntimeMismatch(10, 99), "v")?.Category
              == BrokenSubtitleReports.CategoryOther, "a runtime mismatch lands in \"other\"");
        Check(BrokenSubtitleReports.Build("1-2", "r", "DE", BrokenSubtitleReports.WrongLanguage("FR"), "v")?.Category
              == BrokenSubtitleReports.CategoryMetadata, "a wrong language is wrong metadata");
        Check(BrokenSubtitleReports.Build("1-2", "r", "DE", "something else entirely", "v") == null,
            "an unclassifiable finding is not reported");
        Check(BrokenSubtitleReports.Build(string.Empty, "r", "DE", BrokenSubtitleReports.NoCues, "v") == null,
            "without a SubDL id nothing is reported");
        Check(BrokenSubtitleReports.Build("1-2", "r", "DE", BrokenSubtitleReports.WrongLanguage("FR"), "v") != null
              && BrokenSubtitleReports.Build("1-2", "r", string.Empty, BrokenSubtitleReports.WrongLanguage("FR"), "v") == null,
            "a language report needs the language it was requested for");

        // --- 2b. the gate wording becomes the finding -------------------------
        Check(BrokenSubtitleReports.FindingFromGateFailure("language EN") == BrokenSubtitleReports.WrongLanguage("EN"),
            "the language gate's verdict becomes the finding");
        Check(BrokenSubtitleReports.FindingFromGateFailure("structure (no valid cues / non-monotonic / implausible duration)")
              == BrokenSubtitleReports.NoCues, "the structure gate's verdict becomes the finding");
        Check(BrokenSubtitleReports.FindingFromGateFailure("min-cues (7)") == BrokenSubtitleReports.FewCues(7),
            "the minimum-cue gate's count becomes the finding");
        Check(BrokenSubtitleReports.FindingFromGateFailure("runtime (span 2433s vs runtime 1290s (tolerance ±600s))")
              == BrokenSubtitleReports.RuntimeMismatch(2433, 1290, 600),
            "the runtime gate's numbers become the finding, the tolerance included (F-M929)");
        // --- 2c. F-M929 (Betreiber-Befehl 07.12.2026: „Bitte den vollen ungekürzten Dateinamen in die
        // Meldung und auch die Toleranz") — die Meldung nennt die gemessene Folge ------------------
        Check((Comment(BrokenSubtitleReports.RuntimeMismatch(2394, 1290, 240)) ?? string.Empty)
                .Contains(": cue span 2394s vs. runtime 1290s (tolerance ±240s).", StringComparison.Ordinal),
            "the tolerance of the runtime gate survives into the text");
        string? mitDatei = BrokenSubtitleReports.Build(
            "ZSYjzoshjd", "The.Middle.S04 HDTV.XviD-FUM", "EN",
            BrokenSubtitleReports.RuntimeMismatch(2394, 1290, 240), "12.4.2.40",
            "The Middle.S04E02.MULTI.1080p.WEB-DL.H265-FTMVHD.mkv")?.Comment;
        Check((mitDatei ?? string.Empty).StartsWith(
                "Package ZSYjzoshjd ('The.Middle.S04 HDTV.XviD-FUM', EN) — for \"The Middle.S04E02.MULTI.1080p.WEB-DL.H265-FTMVHD.mkv\":",
                StringComparison.Ordinal),
            "a season-pack report names the episode it was measured against, uncut");
        Check((mitDatei ?? string.Empty).Contains(
                "The Middle.S04E02.MULTI.1080p.WEB-DL.H265-FTMVHD.mkv", StringComparison.Ordinal),
            "the file name is complete, not shortened with an ellipsis");
        Check(!(Comment(BrokenSubtitleReports.NoCues) ?? string.Empty).Contains(" — for ", StringComparison.Ordinal),
            "without a measured file the text invents no episode");
        Check(BrokenSubtitleReports.Build(
                "1-2", "r", "DE", BrokenSubtitleReports.NoCues, "v", string.Empty)?.Category
              == BrokenSubtitleReports.CategoryIncomplete,
            "an empty file name is the same as none");

        string memberFinding = BrokenSubtitleReports.RuntimeMismatch(2508, 1254) + " ('The.Sample.S03E01.srt')";
        var memberReport = BrokenSubtitleReports.Build("1901632-1458818", "The.Sample.S03 Complete", "EN", memberFinding, "12.1.12.344", "rosetestdev");
        Check(memberReport?.Comment.Contains(": cue span 2508s vs. runtime 1254s ('The.Sample.S03E01.srt').", StringComparison.Ordinal) == true,
            "a pack report names the member the gate measured");
        Check(memberReport?.Category == BrokenSubtitleReports.CategoryOther,
            "the member name does not change the category");
        Check(BrokenSubtitleReports.Build("1-2", "r", "DE", BrokenSubtitleReports.FewCues(7) + " ('x.srt')", "v")?.Category
              == BrokenSubtitleReports.CategoryIncomplete,
            "even a finding that is classified by its tail still lands right with a member name");

        Check(BrokenSubtitleReports.FindingFromGateFailure(null) == null
              && BrokenSubtitleReports.FindingFromGateFailure("something") == null,
            "an unknown verdict produces no finding");

        // --- 3. filing in the run that saw it ----------------------------------
        string pipeline = Read(plugin, "Pipeline/DownloadPipeline.cs");
        Check(pipeline.Contains("RememberAndReportAsync", StringComparison.Ordinal),
            "the empty-payload reject remembers the defect");
        Check(!pipeline.Contains("previous == null", StringComparison.Ordinal),
            "no defect waits for a second sighting any more");
        Check(pipeline.Contains("if (row != null && row.ReportedAt == null)", StringComparison.Ordinal),
            "a row is filed once — ReportedUtc, not a second failure, keeps it from repeating");
        // F-M893: verglichen wird (Quelle, Kennung) — die reine Nummer genügt nicht mehr.
        Check(pipeline.Contains("qaKnownRejected.TryGetValue(row.Source ?? string.Empty, out HashSet<string>? verbrauchtIds)", StringComparison.Ordinal)
              && pipeline.Contains("!verbrauchtIds.Contains(row.SourceId)", StringComparison.Ordinal),
            "the skip path still files a report — the safety net for rows remembered with the switch off");
        Check(pipeline.Contains("summary.ReportsDeferred++", StringComparison.Ordinal),
            "a report SubDL does not take stays open for the next run");
        Check(pipeline.Contains("qaRejectedSources.TryGetValue(row.SourceId, out string? quelle)", StringComparison.Ordinal)
              && pipeline.Contains("string.Equals(quelle, row.Source, StringComparison.Ordinal)", StringComparison.Ordinal),
            "a measured gate verdict is reported in the same run — no second sighting is awaited");
        Check(pipeline.Contains("gateFinding += \" ('\" + packFile.Name + \"')\"", StringComparison.Ordinal),
            "the pipeline puts the resolved pack member into the finding");
        Check(pipeline.Contains("hiFinding += \" ('\" + hiDl.Member + \"')\"", StringComparison.Ordinal),
            "F-M450: the SDH path names its member too — the file the gate measured, not the pack");
        Check(Read(plugin, "Api/ScribeApiClient.cs").Contains("Member = memberEntry ?? memberName", StringComparison.Ordinal),
            "F-M450: the outcome reports the entry that was actually resolved, not the guessed name");
        Check(Read(plugin, "Api/ScribeApiClient.cs").Contains("return (ms.ToArray(), entry.Name);", StringComparison.Ordinal),
            "F-M450: only the unpack step knows which entry it handed back — it says so");
        // F-M455 replaced the "no members" test with "at most one member": with unpack=1 an ordinary
        // single release carries exactly one member — the file itself — so the old guard silenced
        // every honest candidate. A pack is MORE than one member, and a pack stays excluded.
        Check(pipeline.Contains("genuineEmpty && !cand.FullSeason && cand.UnpackFiles.Count <= 1", StringComparison.Ordinal),
            "a season/range pack that carries no file for the episode is NOT reported (our selection, not the uploader's defect), and a single file is");
        Check(pipeline.Contains("QueueReport(row);", StringComparison.Ordinal)
              && !pipeline.Contains("await FileReportAsync(row, lang, summary, ct)", StringComparison.Ordinal),
            "nothing is filed inside the walk — confirmed rows are queued and filed after it");
        Check(Regex.IsMatch(pipeline, @"catch \(Exception ex\)\s*\{\s*summary\.ReportsDeferred\+\+;"),
            "a failing report is caught, counted as deferred, and never breaks the run");
        // F-M891: die Zeile wird erst nach der Annahme der Quelle als gemeldet markiert — die
        // Zuordnung Auftrag → Zeile hält `_queuedRows`, der Bestand selbst liegt in der Datenbank.
        Check(pipeline.Contains("_reports.MarkDone(job.Id, DateTime.UtcNow)", StringComparison.Ordinal)
              && pipeline.Contains("_qaFails.MarkReported(zeile)", StringComparison.Ordinal),
            "an accepted report is marked on the row");

        string tracker = Read(plugin, "Registry/QaFailTracker.cs");
        Check(tracker.Contains("DateTime? reportedAt = previous?.ReportedAt;", StringComparison.Ordinal)
              && tracker.Contains("SourceStore.RecordBadApple(", StringComparison.Ordinal),
            "re-recording a row keeps an existing report timestamp");
        Check(tracker.Contains("!string.Equals(x.Kind, \"empty\", StringComparison.Ordinal)", StringComparison.Ordinal),
            "an empty-payload memo does not turn into a skip memo");

        string db = Read(plugin, "Data/ScribeDbContext.cs");
        string storeSrc = Read(plugin, "Data/SourceStore.cs");
        Check(storeSrc.Contains("ALTER TABLE badapple ADD COLUMN Finding", StringComparison.Ordinal)
              && db.Contains("EnsureReportColumns();", StringComparison.Ordinal),
            "an upgraded data file gets the report columns (EnsureCreated never alters a table)");
        // F-M486/F-M488/F-M490: 10 provenance, 11 the four own marks, 12 the per-source upload times.
        // F-M501: 13 carries media.TvstShowId — der Marker wird mit jeder Spalte gehoben, die ein
        // aelterer Build beim Schreiben verlieren wuerde.
        // F-M507: der Marker steht auf 14 — die Spalten der dritten Quelle (Filme) kamen dazu.
        // F-M668: Schema 19 — die Marken-Spalten von damals sind entfallen (Quelle ist ein WERT in
        // `source_matrix`); die Herkunft (F-M486) steht weiter an der Zeile und wird nachgezogen.
        // F-M669: 20 — die Spur-Position gehört in den Schlüssel der Spur-Arten.
        // F-M671: Schema 22. Die vier Entity-Tabellen tragen ihre Kennung im Schlüssel (`FileId`,
        // `TrackId`, `PackId`); die Herkunft einer Spur ist der Quellen-NAME, eine Quellen-Id steht
        // in `reference`. Die alten Marken-Spalten an `sidecars` gibt es nicht mehr — und keine
        // Nachzieh-Anweisung dafür.
        // F-M679: 24 — `badapple` traegt den Member im Schluessel.
        // F-M982: 25 — die Statistik-Zeile traegt neben der Datei-Zahl die Untertitel-Zahl.
        Check(db.Contains("CurrentSchemaVersion = 25", StringComparison.Ordinal)
              && db.Contains("CREATE TABLE IF NOT EXISTS file (", StringComparison.Ordinal)
              && db.Contains("+ \"FileId TEXT NOT NULL PRIMARY KEY, \"", StringComparison.Ordinal)
              && !db.Contains("ALTER TABLE sidecars ADD COLUMN TvSubtitlesUploadId", StringComparison.Ordinal),
            "the schema version is bumped with the tables (25 adds the subtitle counters beside the file counters)");

        string api = Read(plugin, "Api/ScribeApiClient.cs");
        Check(api.Contains("\"subtitlePage\"", StringComparison.Ordinal) && api.Contains("c.NId = page[(slash + 1)..]", StringComparison.Ordinal),
            "the report id is taken from the search answer");
        Check(api.Contains("$\"{ApiBase}/report\"", StringComparison.Ordinal),
            "the report goes to the site's report endpoint");
        Check(api.Contains("== 429", StringComparison.Ordinal) && api.Contains("ScribeReportOutcome.Busy", StringComparison.Ordinal),
            "a rate-limited report is reported back as deferred");
        Check(!api.Contains("AccountName", StringComparison.Ordinal),
            "F-M1116: kein Kontoname wird gelesen oder gesendet");

        // --- 3c. a refusal is not a defect (measured 09.11.2026) ---------------
        string outcomeSource = Read(plugin, "Api/DownloadOutcome.cs");
        Check(outcomeSource.Contains("record DownloadOutcome", StringComparison.Ordinal)
              && outcomeSource.Contains("public required int Status", StringComparison.Ordinal)
              && outcomeSource.Contains("public string Label =>", StringComparison.Ordinal),
            "F-M464: every fetch returns its own outcome — status, bytes, error and payload together");
        Check(!api.Contains("LastFileDownloadStatus", StringComparison.Ordinal)
              && !api.Contains("ResetDownloadStatus", StringComparison.Ordinal),
            "F-M464: the client carries no download verdict any more, so no call can overwrite another's");
        Check(api.Contains("download?format=zip", StringComparison.Ordinal)
              && api.Contains("ResolveMemberAsync(archive, zipSeason, zipEpisode, ct, memberName)", StringComparison.Ordinal),
            "the archive is the shape asked for first — one request, resolved here");
        Check(ArchiveKey.FromUrl("https://api.subdl.com/api/v2/subtitles/AbCdEf123/download?format=zip") == "v2-AbCdEf123",
            "a v2 archive has a stable cache key, so a pack is fetched once");
        // --- 3b. a spent candidate stays spent ---------------------------------
        string dir = Path.Combine(Path.GetTempPath(), "subdl-report-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ScribeDbContext(dir);

            // F-M672: ein verbrauchter Kandidat hängt an der DATEI des Items (Tabelle `badapple`). Ohne
            // Datei gibt es kein Subjekt und damit nichts zu merken — im Betrieb hat der Download-Pfad
            // die Zeile längst (`EnsureFile`), hier wird sie ausdrücklich angelegt.
            store.EnsureFile("rep-item", "item", "/lib/item.mkv");
            var spent = new QaFailTracker(store);
            // F-M893: die Quelle ist Pflicht — es gibt keinen stillen Standardwert „subdl" mehr.
            spent.RecordSkippedCandidates("item", "EN", new[] { "9100001-111111", "9100002-222222" },
                source: "subdl", kind: "empty");
            spent.RecordSkippedCandidates("item", "EN", new[] { "9100003-333333" }, source: "subdl", kind: "qa");
            var rowToReport = store.BadApples.FindAll()
                .First(x => string.Equals(x.SourceId, "9100001-111111", StringComparison.Ordinal));
            spent.MarkReported(rowToReport);

            List<string> blocked = spent.GetSkippedCandidates("item", "EN");
            Check(blocked.Contains("9100001-111111"),
                "a reported package is spent — it is not fetched a second time");
            Check(blocked.Contains("9100003-333333"), "a reported gate verdict is spent");
            Check(!blocked.Contains("9100002-222222"),
                "an empty row without a report blocks nothing — one hiccup does not burn a candidate");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        Check(api.Contains("not_a_single_file", StringComparison.Ordinal)
              && api.Contains("\"zip\"", StringComparison.Ordinal)
              && api.Contains("ResolveMemberAsync(archive, zipSeason, zipEpisode, ct, memberName)", StringComparison.Ordinal),
            "a subtitle that exists only as an archive is fetched as zip and resolved");
        Check(pipeline.Contains("dl.Label", StringComparison.Ordinal),
            "the reject line names the HTTP status and the API error of THIS attempt");
        Check(!pipeline.Contains("_api.LastFileDownload", StringComparison.Ordinal)
              && !pipeline.Contains("_api.ResetDownloadStatus", StringComparison.Ordinal),
            "F-M464: the walk reads the outcome of its own call, never state on the client");
        Check(pipeline.Contains("dl.GenuineEmpty", StringComparison.Ordinal)
              && pipeline.Contains("bool genuineEmpty", StringComparison.Ordinal),
            "only a 200 that carried nothing may be reported as a broken upload");

        // --- 4. the switch lives on the card now (F-M747) ---------------------
        string config = Read(plugin, "Configuration/PluginConfiguration.cs");
        Check(Regex.IsMatch(config, @"public\s+bool\s+ReportBrokenSubtitles\s*\{\s*get;\s*set;\s*\}\s*=\s*true\s*;"),
            "F-M747: the old value survives as the fallback for a source file that says nothing, on by default");

        string page = Read(plugin, "Configuration/configPage.html");
        Check(page.IndexOf("Runtime tolerance share (%)", StringComparison.Ordinal) > 0
              && page.IndexOf("AllowAiTranslatedSubs", StringComparison.Ordinal) < 0,
            "F-M747: the runtime field stays, and no global report switch is left on the page");
        Check(Read(plugin, "Sources/Subdl/SubdlEngine.cs").Contains("FieldReportEnabled, \"Report\"", StringComparison.Ordinal)
              && Read(plugin, "Sources/Tvst/TvstEngine.cs").Contains("FieldReportEnabled, \"Report\"", StringComparison.Ordinal)
              && Read(plugin, "Sources/Msub/MsubEngine.cs").Contains("FieldReportEnabled, \"Report\"", StringComparison.Ordinal),
            "F-M747/F-M1117: every source with a report route declares the tick in its own card");
        Check(!Read(plugin, "Sources/Os/OsEngine.cs").Contains("reportEnabled", StringComparison.OrdinalIgnoreCase)
              && !Read(plugin, "Sources/Subsource/SubsourceEngine.cs").Contains("reportEnabled", StringComparison.OrdinalIgnoreCase),
            "F-M747: a source without a report route carries no tick");

        string summaryLine = Regex.Match(pipeline, @"{Reported} reported \(\{ReportsDeferred\} deferred\)").Value;
        Check(summaryLine.Length > 0, "the run summary names reports and deferrals");

        // -------------------------------------------------------------------------------------------
        // F-M455 (operator order 10.11.2026): "für leere subs den einmaligen refetch nach 10 Sekunden
        // zurück. Melden dann erst nach dem zweiten Fehlschlag." One empty answer proves nothing — it
        // was measured that night: a release answered 200 with nothing and delivered 83,119 B a few
        // hours later. So the candidate is asked once more, and only the second empty answer is a
        // finding. Driven through the source of the real walk plus the REAL delta builder.
        // -------------------------------------------------------------------------------------------
        Check(pipeline.Contains("asking once more in 10 s (F-M455)", StringComparison.Ordinal)
              && pipeline.Contains("await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);", StringComparison.Ordinal),
            "F-M455: an empty answer is asked once more after ten seconds");
        Check(pipeline.Contains("_emptyRetried.Add(lang + \"|\" + cand.Url)", StringComparison.Ordinal),
            "F-M455: the refetch happens ONCE per candidate — a second empty answer is the second failure");
        Check(pipeline.Contains("cand.UnpackFiles.Count <= 1", StringComparison.Ordinal),
            "F-M455: one member is a single file, so an ordinary candidate can be reported (the old test demanded none)");

        // F-M456 (measured 10.11.2026): a candidate that is thrown away BEFORE any request was
        // explained with the previous candidate's answer — "no bytes (HTTP 200)" on a candidate
        // nobody had asked about. The verdict is cleared per attempt, and only a real 200 counts as
        // an empty answer. Driven through the REAL client.
        DownloadOutcome neverAsked = DownloadOutcome.None("candidate");
        Check(neverAsked.NoRequest && neverAsked.Bytes == 0 && string.IsNullOrEmpty(neverAsked.Error),
            "F-M456: an attempt that never happened carries no status, no bytes and no error");
        Check(neverAsked.Label == "no request made",
            "F-M456: the reject line says 'no request made' instead of naming a status that came from somewhere else");
        Check(!neverAsked.GenuineEmpty,
            "F-M456: status 0 is not an empty answer — only a real 200 that carried nothing is");
        Check(pipeline.Contains("DownloadOutcome.None(\"candidate\")", StringComparison.Ordinal),
            "F-M456: a candidate dropped before any request starts from a verdict of its own, not the last one");

        // F-M460 (operator order 10.11.2026: "Soll der SDH-Pfad melden" — Ja): the SDH walk measures
        // the same verdicts and filed nothing, because only the main path reported. The wordings come
        // verbatim from the run of that morning, and the mapping is the REAL one.
        string? hiStructureFinding = BrokenSubtitleReports.FindingFromGateFailure(
            "structure: monotonic=True min=200ms max=3579000ms");
        Check(!string.IsNullOrEmpty(hiStructureFinding),
            "F-M460: the SDH structure verdict (a cue over the whole film) becomes a finding");

        string? hiRuntimeFinding = BrokenSubtitleReports.FindingFromGateFailure(
            "runtime: span 5870s vs runtime 6633s (tolerance \u00b1600s)");
        Check(!string.IsNullOrEmpty(hiRuntimeFinding) && hiRuntimeFinding!.Contains("5870", StringComparison.Ordinal),
            "F-M460: the SDH runtime verdict becomes a finding and names the measured span");

        Check(BrokenSubtitleReports.FindingFromGateFailure("no bytes (no request made)") == null,
            "F-M460/F-M456: nothing delivered is not a finding — the SDH path stays silent there");
        Check(pipeline.Contains("hiFinding = hiBytes == null", StringComparison.Ordinal),
            "F-M460: the SDH report is built only from delivered bytes");
        Check(pipeline.Contains("_emptyRetried.Add(\"hi|\"", StringComparison.Ordinal),
            "F-M455/F-M460: the SDH fetch also asks once more after ten seconds before anything is said");
        Check(pipeline.Contains("QueueReport(row);", StringComparison.Ordinal)
              && pipeline.Contains("string.Equals(row.SourceId, hiKennung, StringComparison.Ordinal)", StringComparison.Ordinal),
            "F-M460: the SDH finding is queued right there, not at a run end that only runs when nothing was saved");

        // F-M462 (operator order 10.11.2026): a gate verdict died as soon as a LATER candidate saved
        // the language, because the only flush sat behind "nothing was saved". It is filed where it is
        // measured now — before the walk moves on.
        int gateFact = pipeline.IndexOf("qaRejectedFacts[kennung] = new ReportFacts", StringComparison.Ordinal);
        // F-M891: der Anker nennt den Kopf der F-M462-Stelle, nicht das blosse Kürzel — ein Verweis
        // auf F-M462 in einem spaeteren Kommentar verschiebt sonst den Schnitt.
        int gateFile = pipeline.IndexOf("F-M462 (operator order 10.11.2026)", StringComparison.Ordinal);
        int runEndFlush = pipeline.IndexOf("if (!savedAny && attempts > 0)", StringComparison.Ordinal);
        Check(gateFact > 0 && gateFile > gateFact && runEndFlush > gateFile
              && pipeline[gateFile..runEndFlush].Contains("QueueReport(row);", StringComparison.Ordinal),
            "F-M462: the main-path verdict is queued where it is measured, not behind 'nothing was saved'");

        string apiSource = File.ReadAllText(Path.Combine(root, "Jellyfin.Plugin.SubdlSync", "Api", "ScribeApiClient.cs"));
        // F-M461 (measured 10.11.2026): the v1 download route recorded no verdict at all, so its
        // rejects quoted the previous v2 call — the source of both misleading labels we chased
        // ("HTTP 200" on a healthy upload, "no request made" on a request that happened).
        int v1 = apiSource.IndexOf("private async Task<DownloadOutcome> FetchArchiveAsync", StringComparison.Ordinal);
        int v1End = v1 < 0 ? -1 : apiSource.IndexOf("Downloads a subtitle file from dl.subdl.com", v1, StringComparison.Ordinal);
        bool v1Records = v1 >= 0 && v1End > v1
                         && apiSource[v1..v1End].Contains("Status = (int)resp.StatusCode,", StringComparison.Ordinal)
                         && apiSource[v1..v1End].Contains("Bytes = payload.Length,", StringComparison.Ordinal)
                         && apiSource[v1..v1End].Contains("Route = \"v1\",", StringComparison.Ordinal);
        Check(v1Records,
            "F-M461: the v1 download route returns status and body length of its OWN request");

        var liveRun = new DownloadRunSummary { Downloaded = 3, Reported = 2 };
        Check(StatusCounterDelta.From(null, liveRun).BrokenReported == 2,
            "F-M455: accepted reports reach the statistics row");

        var dryRun = new DownloadRunSummary { Downloaded = 3, Reported = 2, IsDryRun = true };
        Check(StatusCounterDelta.From(null, dryRun).BrokenReported == 0,
            "F-M455: a dry run reports nothing, so it counts nothing");
        Check(StatusCounterDelta.From(null, liveRun).IsEmpty == false,
            "F-M455: a run that only filed reports is not an empty run — the row gets written");

        Console.WriteLine();
        // ---- F-M535: der Melde-Versand laeuft, solange die Spuren noch haengen ------------------
        // Vorher wurde die API-Spur VOR dem Flush abgehaengt; dadurch fehlte im Log bei jeder Meldung
        // die Zeile "API call POST …/report" — am 16.11. zaehlte die Statistik 2 Meldungen, sichtbar
        // war eine. Der Quelltext muss den Flush VOR dem Abhaengen fuehren.
        string berichtQuelle = Read(plugin, "Pipeline/DownloadPipeline.cs");
        int flusch = berichtQuelle.IndexOf("FlushReportsAsync(summary, ct)", StringComparison.Ordinal);
        int abhaengen = berichtQuelle.IndexOf("_api.DebugTrace -= OnApiTrace", StringComparison.Ordinal);
        Check(flusch > 0 && abhaengen > 0 && flusch < abhaengen,
            "F-M535: reports are filed while the API trace is still attached");

        // F-M43 (operator decision 25.11.2026: "C", then "7 min floor", then "nur noch in prozent mit
        // Floor fuer serie und movie", then "Den floor bitte fix, nicht einstellbar. Nur die prozente
        // einstellbar"): the window is a SHARE of the runtime with a FIXED floor under it. The two
        // measured cases below are the REAL ones from the run of that morning — both were reported to
        // SubDL under the fixed 600 s window, both carry 88 % and 91 % of their film.
        Check(Jellyfin.Plugin.SubScribe.Qa.RuntimeWindow.FilmFloorSeconds == 420
              && Jellyfin.Plugin.SubScribe.Qa.RuntimeWindow.EpisodeFloorSeconds == 240
              && Jellyfin.Plugin.SubScribe.Qa.RuntimeWindow.FloorFor(false) == 420
              && Jellyfin.Plugin.SubScribe.Qa.RuntimeWindow.FloorFor(true) == 240,
            "F-M43: the floors are fixed — 7 minutes for a film, 4 minutes for an episode, one call, no setting");
        Check(typeof(Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration).GetProperty("DownloadRuntimeToleranceSec") is null
              && typeof(Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration).GetProperty("DownloadRuntimeToleranceEpisodeSec") is null
              && new Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration().DownloadRuntimeToleranceSharePercent == 12,
            "F-M43: the share is the ONLY setting — neither floor is a configuration value any more");
        Check(Jellyfin.Plugin.SubScribe.Qa.RuntimeWindow.ToleranceSeconds(420, 5414, 12) == 650,
            "F-M43: 12 % of a 90-minute film is larger than the 7-minute floor, so the window grows");
        Check(Jellyfin.Plugin.SubScribe.Qa.RuntimeWindow.ToleranceSeconds(240, 1320, 12) == 240,
            "F-M43: a 22-minute episode keeps its 4-minute floor — the share is smaller than the floor there");
        Check(Jellyfin.Plugin.SubScribe.Qa.RuntimeWindow.ToleranceSeconds(240, 2700, 12) == 324,
            "F-M43: a 45-minute episode is judged by the share (12 %), because it exceeds the 4-minute floor");
        Check(Jellyfin.Plugin.SubScribe.Qa.RuntimeWindow.Covers(4772, 5414, 420, 12),
            "F-M43: the reported 88 % subtitle (span 4772s of 5414s) now sits inside the window");
        Check(Jellyfin.Plugin.SubScribe.Qa.RuntimeWindow.Covers(6074, 6682, 420, 12),
            "F-M43: the reported 91 % subtitle (span 6074s of 6682s) now sits inside the window");
        Check(!Jellyfin.Plugin.SubScribe.Qa.RuntimeWindow.Covers(3000, 6600, 420, 12),
            "F-M43: a genuinely cut subtitle (span 3600s short) is still rejected — the window is no free pass");
        Check(Jellyfin.Plugin.SubScribe.Qa.RuntimeWindow.Covers(3000, 0, 420, 12),
            "F-M43: no runtime metadata passes everything, as before");
        Check(Jellyfin.Plugin.SubScribe.Qa.RuntimeWindow.ToleranceSeconds(420, 5414, 0) == 420
              && Jellyfin.Plugin.SubScribe.Qa.RuntimeWindow.ToleranceSeconds(420, 5414, 20) == 1083,
            "F-M43: the share is the knob — 0 leaves the floor alone, 20 % widens the window to a fifth of the runtime");
        Check(Read(plugin, "Pipeline/DownloadPipeline.cs")
                  .Contains("Qa.RuntimeWindow.FloorFor(episode)", StringComparison.Ordinal)
              && Read(plugin, "Pipeline/DownloadPipeline.cs")
                  .Contains("Qa.RuntimeWindow.ToleranceSeconds(floorSec, runtimeSec, sharePercent)", StringComparison.Ordinal)
              && Read(plugin, "Pipeline/DownloadPipeline.cs")
                  .Contains("(tolerance ±{toleranceSec}s)", StringComparison.Ordinal),
            "F-M43: the gate takes the fixed floor by item kind, asks the window, and the verdict names the window applied");
        Check(Read(plugin, "Configuration/configPage.html").Contains("id=\"DownloadRuntimeToleranceSharePercent\"", StringComparison.Ordinal)
              && !Read(plugin, "Configuration/configPage.html").Contains("DownloadRuntimeToleranceSec", StringComparison.Ordinal)
              && !Read(plugin, "Configuration/configPage.html").Contains("DownloadRuntimeToleranceEpisodeSec", StringComparison.Ordinal),
            "F-M43: the page carries the share and nothing else — no floor to type in");

        // F-M747 (operator decision 25.11.2026: "Report subtitles in downloads kann eigentlich komplett durch
        // die tickbox in den source fenstern ersetzt werden"): the card decides, the old switch only survives as
        // the fallback for a source file that says nothing. The behaviour is asked on the real switches, not
        // read off the source text.
        string meldeOrdner = Path.Combine(Path.GetTempPath(), "sub-scribe-report-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(meldeOrdner);
        Func<string?> vorherMeldeOrdner = Jellyfin.Plugin.SubScribe.Sources.SourceSwitches.DataFolder;
        Jellyfin.Plugin.SubScribe.Sources.SourceSwitches.DataFolder = () => meldeOrdner;
        try
        {
            var alteWahl = new Jellyfin.Plugin.SubScribe.Configuration.PluginConfiguration
            {
                ReportBrokenSubtitles = false
            };
            Check(!Jellyfin.Plugin.SubScribe.Sources.SourceSwitches.ReportsBroken(
                      Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Subdl, alteWahl),
                "F-M747: a source file that says nothing falls back to the old switch — off stays off");

            alteWahl.ReportBrokenSubtitles = true;
            Check(Jellyfin.Plugin.SubScribe.Sources.SourceSwitches.ReportsBroken(
                      Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Subdl, alteWahl),
                "F-M747: with no file and the old switch on, the source reports");

            Directory.CreateDirectory(Jellyfin.Plugin.SubScribe.Sources.SourceSettingsFile.DirIn(meldeOrdner));
            File.WriteAllText(
                Jellyfin.Plugin.SubScribe.Sources.SourceSettingsFile.PathIn(
                    meldeOrdner, Jellyfin.Plugin.SubScribe.Sources.Subdl.SubdlEngine.SourceKey),
                "{\"schema\":1,\"key\":\"subdl\",\"reportEnabled\":\"false\"}");
            Check(!Jellyfin.Plugin.SubScribe.Sources.SourceSwitches.ReportsBroken(
                      Jellyfin.Plugin.SubScribe.Configuration.SubtitleProvider.Subdl, alteWahl),
                "F-M747: the card wins — a tick set to off in the source file silences that source");
            Check(!Jellyfin.Plugin.SubScribe.Sources.SourceSwitches.ReportsBroken("subdl", alteWahl)
                  && Jellyfin.Plugin.SubScribe.Sources.SourceSwitches.ReportsBroken("tvsubtitles", alteWahl),
                "F-M747: the row's own key is enough — one source switched off does not silence the others");
        }
        finally
        {
            Jellyfin.Plugin.SubScribe.Sources.SourceSwitches.DataFolder = vorherMeldeOrdner;
            try
            {
                Directory.Delete(meldeOrdner, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        Check(!Read(plugin, "Pipeline/DownloadPipeline.cs").Contains("_config.ReportBrokenSubtitles", StringComparison.Ordinal)
              && Read(plugin, "Pipeline/DownloadPipeline.cs").Split("SourceSwitches.ReportsBroken").Length - 1 >= 6,
            "F-M747: the pipeline never asks the global switch and asks the source at every filing site");
        Check(!Read(plugin, "Configuration/configPage.html").Contains("ReportBrokenSubtitles", StringComparison.Ordinal),
            "F-M747: the download section carries no report switch any more — the card is the only place");

        // ── F-M878 (Betreiber-Auftrag 01.12.2026: „Dachte das hätten wir alles längst"): der Ausgang
        // einer Meldung trägt ihren Grund. Gemessen am 01.12.2026 antwortet derselbe Aufruf mit
        // richtiger Kennung {"success":true,"state":"created"} — der Pauschsatz behauptete dagegen
        // achtmal eine Ablehnung, die nie stattfand.
        var uhr = TimeProvider.System;
        var mitGrund = Jellyfin.Plugin.SubScribe.Sources.Subdl.SubdlEngine.TranslateReport(
            new ScribeReportResult(ScribeReportOutcome.Failed, "HTTP 403: forbidden"), null, uhr);
        Check(mitGrund.Outcome == SourceOutcome.Failed && mitGrund.Reason == "HTTP 403: forbidden",
            "F-M878: der Grund der Quelle steht in der Antwort, nicht ein Pauschsatz");

        var ohneGrund = Jellyfin.Plugin.SubScribe.Sources.Subdl.SubdlEngine.TranslateReport(
            new ScribeReportResult(ScribeReportOutcome.Failed), null, uhr);
        Check(ohneGrund.Outcome == SourceOutcome.Failed && ohneGrund.Reason == "the source did not confirm the report",
            "F-M878: der alte Satz bleibt nur als Rueckfall, wenn kein Grund vorliegt");

        var belegt = Jellyfin.Plugin.SubScribe.Sources.Subdl.SubdlEngine.TranslateReport(
            new ScribeReportResult(ScribeReportOutcome.Busy, "HTTP 429"), null, uhr);
        Check(belegt.Outcome == SourceOutcome.Busy,
            "F-M878: die Auslastung traegt ihren Grund ebenfalls");

        string apiClient = Read(plugin, "Api/ScribeApiClient.cs");
        int leerId = apiClient.IndexOf("no subtitle id", StringComparison.Ordinal);
        int leerKategorie = apiClient.IndexOf("no category", StringComparison.Ordinal);
        int meldeAufruf = apiClient.IndexOf("{ApiBase}/report", StringComparison.Ordinal);
        Check(leerId > 0 && leerKategorie > leerId && meldeAufruf > leerKategorie,
            "F-M878: fehlende Kennung und fehlende Kategorie stehen VOR dem Aufruf — nichts geht raus");
        Check(apiClient.Contains("answer without success:", StringComparison.Ordinal)
              && apiClient.Contains("answer is not JSON:", StringComparison.Ordinal)
              && apiClient.Contains("HTTP {(int)resp.StatusCode}", StringComparison.Ordinal),
            "F-M878: Status, Antwort ohne success und Nicht-JSON werden unterschieden");

        string tvstClient = Read(plugin, "Api/TvSubtitlesClient.cs");
        Check(tvstClient.Contains("no subtitle id", StringComparison.Ordinal)
              && tvstClient.Contains("page without confirmation:", StringComparison.Ordinal),
            "F-M878: die zweite Quelle meldet ihre Gruende genauso");

        // ---------------------------------------------------------------------------------------
        // F-M921 / T554: die Sperre „Inhalt schon bekannt" lebt 65 Tage in der Meldedatenbank.
        //
        // WARUM IN DIESER SUITE: die Zeile wohnt in derselben Datei wie die Meldungen, also wird sie
        // mit einem ECHTEN Store im Temp-Verzeichnis gemessen — nicht am Quelltext geraten.
        // ---------------------------------------------------------------------------------------
        string sperrDir = Path.Combine(Path.GetTempPath(), "scribe-dupsperre-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sperrDir);
        var sperrStore = new ReportStore(sperrDir, null);
        sperrStore.Ensure();
        DateTime sperrJetzt = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        const string sperrKey = "SubDL|4711|DEU|Some.Release.2026";

        Check(ReportStore.RetentionDays == 65,
            "F-M921: die Sperre teilt die Vorhaltezeit der Meldedatenbank (65 Tage)");

        bool geschrieben = sperrStore.RememberDuplicate(sperrKey, "SubDL", "DEU", "Some.Release.2026", "Folge.mkv", sperrJetzt);
        Check(geschrieben && sperrStore.IsDuplicateBlocked(sperrKey, sperrJetzt),
            "F-M921: ein als bekannt verworfener Kandidat wird gesperrt");

        Check(sperrStore.LiveDuplicateKeys(sperrJetzt).Contains(sperrKey),
            "F-M921: die Sperrliste des Laufs traegt den Schluessel");

        Check(!sperrStore.IsDuplicateBlocked(sperrKey, sperrJetzt.AddDays(66)),
            "F-M921: nach 65 Tagen ist der Kandidat wieder frei — nicht fuer immer");

        sperrStore.RememberDuplicate(sperrKey, "SubDL", "DEU", "Some.Release.2026", "Folge.mkv", sperrJetzt.AddDays(30));
        Check(sperrStore.IsDuplicateBlocked(sperrKey, sperrJetzt.AddDays(70)),
            "F-M921: ein erneuter Befund verlaengert die Sperre um die volle Vorhaltezeit");

        // Zwei Sperren mit verschiedenem Alter: die eine laeuft ab, die andere wurde verlaengert.
        const string sperrAlt = "SubDL|4712|ENG|Old.Release.2026";
        sperrStore.RememberDuplicate(sperrAlt, "SubDL", "ENG", "Old.Release.2026", "Folge.mkv", sperrJetzt);
        Check(sperrStore.PurgeDuplicates(sperrJetzt.AddDays(66)) == 1
              && !sperrStore.IsDuplicateBlocked(sperrAlt, sperrJetzt.AddDays(66))
              && sperrStore.IsDuplicateBlocked(sperrKey, sperrJetzt.AddDays(66)),
            "F-M921: der Refresh raeumt nur abgelaufene Sperren ab");

        var ueberlebt = new ReportJob
        {
            DedupeKey = "subdl|9999|DEU|Andere.Sache",
            Source = "subdl.com",
            RemoteId = "9999",
            Language = "DEU",
            ReleaseName = "Andere.Sache",
            Finding = "not a subtitle",
            Category = "not_a_subtitle",
            Comment = "gemessen",
        };
        bool meldungGeschrieben = sperrStore.Add(ueberlebt);
        int geloescht = sperrStore.ClearDuplicates();
        (int offen, _, _) = sperrStore.Counts();
        Check(meldungGeschrieben && geloescht == 1 && offen == 1,
            "F-M921: das Leeren der Sperren laesst die Meldungen stehen");

        string pipelineQuelle = Read(plugin, "Pipeline/DownloadPipeline.cs");
        Check(pipelineQuelle.Contains("GesperrteKandidaten().Contains(KandidatSchluessel(hi))", StringComparison.Ordinal)
              && pipelineQuelle.Contains("MerkeBekanntenInhalt(hi, mediaPath)", StringComparison.Ordinal),
            "F-M921: der Kandidat wird VOR dem Abruf geprueft und beim Verwerfen gesperrt");

        Check(Read(plugin, "ScheduledTasks/ScribeDatabaseRefreshTask.cs").Contains("PurgeDuplicates(", StringComparison.Ordinal)
              && Read(plugin, "Api/ScribeReset.cs").Contains("ClearDuplicates(", StringComparison.Ordinal),
            "F-M921: der Refresh raeumt ab, der Reset nimmt die Sperren mit");

        // F-M961: der Mitgliedsname eines Packs ist ein eigenes Feld, nicht nur ein Zusatz im Befund —
        // sonst teilen zwei kaputte Member desselben Packs einen Meldungsschluessel, und der zweite
        // Auftrag wird als Duplikat verschluckt. Gemessen an Auftrag 104 (10.12.2026): Name im Text,
        // Spalte und Log leer.
        Check(pipelineQuelle.Contains("new ReportFacts(kennung, gateFinding, cand.ReleaseName, packFile?.Name)", StringComparison.Ordinal)
              && pipelineQuelle.Contains("new ReportFacts(hiKennung, hiFinding, hi.ReleaseName, hiDl.Member)", StringComparison.Ordinal),
            "F-M961: beide Tor-Zweige tragen den Mitgliedsnamen als eigenes Feld");
        string qaTracker = Read(plugin, "Registry/QaFailTracker.cs");
        Check(qaTracker.Contains("member = detail.Member ?? string.Empty;", StringComparison.Ordinal)
              && qaTracker.Contains("member: member,", StringComparison.Ordinal)
              && qaTracker.Contains("member = previous?.Member ?? string.Empty;", StringComparison.Ordinal),
            "F-M961: der Tracker reicht den Namen an die Zeile weiter und ergaenzt ihn, statt ihn zu leeren");
        Check(pipelineQuelle.Contains("string member = row.Member ?? string.Empty;", StringComparison.Ordinal)
              && pipelineQuelle.Contains("DedupeKey = string.Join('|', source, kennung, member, lang, text.Category)", StringComparison.Ordinal),
            "F-M961: der Meldungsschluessel fuehrt den Mitgliedsnamen — zwei kaputte Subs eines Packs bleiben zwei Auftraege");

        try
        {
            Directory.Delete(sperrDir, true);
        }
        catch (IOException)
        {
            // Der Temp-Ordner darf bleiben; er stoert keine Zusicherung.
        }

        Console.WriteLine(Failures.Count == 0
            ? $"reporting: {_checks} checks, all green."
            : $"reporting: {Failures.Count} of {_checks} checks FAILED:");
        foreach (string f in Failures)
        {
            Console.WriteLine("  - " + f);
        }

        return Failures.Count == 0 ? 0 : 1;
    }
}
