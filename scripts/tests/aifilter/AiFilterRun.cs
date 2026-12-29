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
// T175 / F-M449: machine-translated uploads are kept out of the candidate pool
// unless the download switch allows them.
//
// WHY THE WIRING IS ASSERTED AND NOT JUST THE PREDICATE. A matcher that answers
// correctly but is never called protects nothing: the release would ship with the
// account's subtitles still being downloaded, and every unit test of the predicate
// would stay green. The checks therefore also read the pipeline, the configuration
// property and the page:
//
//   1. THE KEY. "Sub AI", "sub_ai", "Sub.AI" and "SubAI" are the same uploader.
//   2. NO FALSE POSITIVE. A name that merely starts the same way, and an empty name,
//      keep their candidates — the filter may not swallow other uploaders.
//   3. THE POOL. Remove() drops every candidate of that account, keeps the rest and
//      reports how many it dropped.
//   4. THE SWITCH. The property exists, defaults to FALSE, and the pipeline reads it.
//   5. THE ORDER. The filter sits on the search result, before the pool is ranked and
//      before anything is fetched.
//   6. THE COUNTER. Dropped candidates are counted and named in the run summary.
//   7. THE PAGE. The switch is a checkbox in the download tab and says "Default: off".
//
// Usage: dotnet run --project scripts/tests/aifilter/aifilter.csproj [repo-root]

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Pipeline;

namespace AiFilterRun;

internal static class AiFilterRun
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
        var path = Path.Combine(root, relative);
        return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
    }

    private static int Main(string[] args)
    {
        string root = args.Length > 0 ? args[0] : ScribeRepoPaths.Root;
        string plugin = Path.Combine(root, "Jellyfin.Plugin.SubdlSync");

        // --- 1. the key -------------------------------------------------------
        Check(AiTranslatedSubs.IsAiUploader("SUBDL AI"), "the spaced name is the account");
        Check(AiTranslatedSubs.IsAiUploader("subdl_ai"), "the underscored name is the account");
        Check(AiTranslatedSubs.IsAiUploader("SubDL.AI"), "the dotted name is the account");
        Check(AiTranslatedSubs.IsAiUploader("SUBDLAI"), "the joined name is the account");
        Check(AiTranslatedSubs.IsAiUploader("subdl-ai "), "case, hyphen and padding do not matter");

        // --- 2. no false positive --------------------------------------------
        Check(!AiTranslatedSubs.IsAiUploader("subdlmaker"), "a neighbouring account is NOT the AI account");
        Check(!AiTranslatedSubs.IsAiUploader("DrMohamed"), "an ordinary uploader keeps its candidates");
        Check(!AiTranslatedSubs.IsAiUploader(null) && !AiTranslatedSubs.IsAiUploader("   "), "an absent name is not the account");

        // --- 3. the pool ------------------------------------------------------
        var pool = new List<SubtitleCandidate>
        {
            new() { Author = "DrMohamed", Language = "EN" },
            new() { Author = "SUBDL AI", Language = "DE" },
            new() { Author = "saxec", Language = "EN" },
            new() { Author = "subdl_ai", Language = "FR" },
        };
        int dropped = AiTranslatedSubs.Remove(pool);
        Check(dropped == 2, $"both machine-translated candidates are removed (dropped {dropped})");
        Check(pool.Count == 2 && pool.All(c => !AiTranslatedSubs.IsAiUploader(c.Author)),
            "the other uploaders survive the filter");
        Check(AiTranslatedSubs.Remove(null) == 0, "an absent pool drops nothing");

        // --- 3b. the list (F-M1076) -------------------------------------------
        // Die Liste enthaelt die beiden gemessenen automatischen Konten; beide Schluessel sind echte
        // Namen, keine erfundenen Testschluessel.
        var zweiKonten = new[] { "subdlai", "crunchyroll" };
        Check(AiTranslatedSubs.IsAiUploader("SUBDL AI", zweiKonten), "the first account of the list matches");
        Check(AiTranslatedSubs.IsAiUploader("Crunchyroll", zweiKonten), "the second account of the list matches");
        Check(!AiTranslatedSubs.IsAiUploader("CrunchyrollFan", zweiKonten), "a neighbouring account still does not match the list");
        Check(!AiTranslatedSubs.IsAiUploader("subdlmaker", zweiKonten), "a different neighbour still does not match the list");
        var liste = new List<SubtitleCandidate>
        {
            new() { Author = "SUBDL AI", Language = "DE" },
            new() { Author = "saxec", Language = "EN" },
            new() { Author = "Crunchyroll", Language = "FR" },
        };
        int ausListe = AiTranslatedSubs.Remove(liste, zweiKonten);
        Check(ausListe == 2 && liste.Count == 1 && liste[0].Author == "saxec",
            $"the list drops every listed account and keeps the rest (dropped {ausListe})");
        var expectedAccounts = new HashSet<string>(StringComparer.Ordinal) { "subdlai", "crunchyroll" };
        Check(AiTranslatedSubs.KnownAccounts.Count == 2
              && expectedAccounts.SetEquals(AiTranslatedSubs.KnownAccounts)
              && AiTranslatedSubs.KnownAccounts.All(a => a == a.ToLowerInvariant()),
            "the shipped list contains exactly subdlai and crunchyroll, normalised");
        Check(AiTranslatedSubs.Remove(liste, Array.Empty<string>()) == 0,
            "an empty list drops nothing");

        // --- 4. the switch ----------------------------------------------------
        string config = Read(plugin, "Configuration/PluginConfiguration.cs");
        // F-M711: die Eigenschaft liest jetzt die Datei der Quelle zuerst und faellt auf den Alt-Wert
        // zurueck; die Vorgabe "aus" steht als Default am Feld der Engine.
        Check(config.Contains("public bool AllowAiTranslatedSubs", StringComparison.Ordinal)
              && config.Contains("FieldAllowAiTranslatedSubs", StringComparison.Ordinal)
              && config.Contains("_allowAiTranslatedSubs = false", StringComparison.Ordinal),
            "the switch exists, reads the source file first and defaults to off");
        string subdlEngine = Read(plugin, "Sources/Subdl/SubdlEngine.cs");
        Check(subdlEngine.Contains("FieldAllowAiTranslatedSubs", StringComparison.Ordinal)
              && subdlEngine.Contains("\"Allow AI translated subs\"", StringComparison.Ordinal)
              && subdlEngine.Contains("Default: \"false\"", StringComparison.Ordinal),
            "the SubDL source declares the switch with default off");
        string pipeline = Read(plugin, "Pipeline/DownloadPipeline.cs");
        Check(pipeline.Contains("AllowAiTranslatedSubs", StringComparison.Ordinal),
            "the download pipeline reads the switch");
        Check(Regex.IsMatch(pipeline, @"if\s*\(\s*!_config\.AllowAiTranslatedSubs\s*\)"),
            "the filter runs only while the switch is OFF");

        // --- 5. the order -----------------------------------------------------
        int filterAt = pipeline.IndexOf("AiTranslatedSubs.Remove", StringComparison.Ordinal);
        int rankAt = pipeline.IndexOf("weighted release score, best candidate first", StringComparison.Ordinal);
        int fetchAt = pipeline.IndexOf("DownloadCandidateAsync(cand", StringComparison.Ordinal);
        Check(filterAt > 0 && rankAt > 0 && filterAt < rankAt,
            "the filter sits before the ranking picks a best candidate");
        Check(fetchAt > 0 && filterAt < fetchAt,
            "the filter sits before anything is fetched for this item");

        // --- 6. the counter ---------------------------------------------------
        Check(Regex.IsMatch(pipeline, @"summary\.AiUploaderFiltered\s*\+="),
            "dropped candidates are counted");
        Check(pipeline.Contains("{Ai} AI uploader filtered", StringComparison.Ordinal),
            "the run summary names the count");

        // --- 7. the page (F-M711: der Kasten ist in die Karte der Quelle gewandert) ------------
        string page = Read(plugin, "Configuration/configPage.html");
        Check(!page.Contains("id=\"AllowAiTranslatedSubs\"", StringComparison.Ordinal),
            "the old checkbox is gone from the page");
        Check(!page.Contains("config.AllowAiTranslatedSubs = ", StringComparison.Ordinal),
            "the page no longer saves it into the plugin configuration");
        Check(page.Contains("SubdlSync/Sources", StringComparison.Ordinal),
            "the card writes its fields through the source endpoint");

        Console.WriteLine();
        Console.WriteLine(Failures.Count == 0
            ? $"aifilter: {_checks} checks, all green."
            : $"aifilter: {Failures.Count} of {_checks} checks FAILED:");
        foreach (string f in Failures)
        {
            Console.WriteLine("  - " + f);
        }

        return Failures.Count == 0 ? 0 : 1;
    }
}
