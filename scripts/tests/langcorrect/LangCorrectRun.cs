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
// T164 / UP-11: a subtitle whose content speaks another language than its
// stream tag claims is CORRECTED, not thrown away.
//
// WHAT IS ASSERTED, against the shipped code:
//
//
// Usage: dotnet run --project scripts/tests/langcorrect/langcorrect.csproj [repo-root]

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.SubScribe.Qa;
using Jellyfin.Plugin.SubScribe.ScheduledTasks;
using MediaBrowser.Model.Entities;

namespace LangCorrectRun;

internal static class LangCorrectRun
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

    private static string Flatten(string s) => Regex.Replace(s, "\\s+", " ");

    private static int Main(string[] args)
    {
        string root = args.Length > 0 ? args[0] : ScribeRepoPaths.Root;
        Console.WriteLine("T164 / UP-11 — a lying language tag is corrected, not rejected");
        Console.WriteLine();

        // Realistic bodies: detectability needs whole sentences, not cue stubs.
        string french = Cues(
            "Précédemment dans Foundation…",
            "On nous a attaqués et nous avons perdu la moitié de la flotte.",
            "Que ressens-tu maintenant que tu es enfin libre ?",
            "Je ne sais pas si je peux encore lui faire confiance après tout ça.");
        string german = Cues(
            "Bisher bei Foundation: das Imperium zerfällt, und niemand hält es auf.",
            "Wir müssen den Sprung row, sonst sterben wir hier alle.",
            "Ich habe dir vertraut, und du hast mich belogen, vor allen anderen.",
            "Die Nachricht kam aus Trantor, aber der Absender war längst tot.");
        string english = Cues(
            "Previously on Foundation, the Empire was already falling apart.",
            "We have to make the jump, or we will all die here tonight.",
            "I trusted you, and you lied to me in front of everyone else.",
            "The message came from Trantor, but the sender had been dead for years.");
        string nynorsk = Cues(
            "Tidlegare i Foundation gjekk imperiet i oppløysing utan at nokon stoppa det.",
            "Vi må ta spranget, elles døyr vi alle her i natt, sa ho til dei.",
            "Eg stolte på deg, og du logn for meg framfor alle dei andre i salen.");
        string noVerdict = Cues("1234", "5678", "9012");

        // ── 1. the verdict ──────────────────────────────────────────────────────
        Console.WriteLine("1. The verdict");
        Check(QaGates.CorrectedLanguage("DE", french) == "FRA",
            "a German tagName on French text corrects to FRA (house form, UP-10)");
        Check(QaGates.CorrectedLanguage("FR", german) == "DEU",
            "a French tagName on German text corrects to DEU (house form, UP-10)");
        Check(QaGates.CorrectedLanguage("EN", english) == null,
            "a tag that holds corrects nothing");
        Check(QaGates.CorrectedLanguage("DE", german) == null,
            "the measured case: a correct German track keeps its DE");

        // ── 2. the family stays ──────────────────────────────────────────────────
        Console.WriteLine();
        Console.WriteLine("2. A relative is not a lie");
        Check(QaGates.CorrectedLanguage("NO", nynorsk) == null,
            "a Norwegian tag on Nynorsk text is not corrected");
        Check(QaGates.CorrectedLanguage("NO", Cues(
                "Tidligere i Foundation falt imperiet sammen uten at noen stoppet det her.",
                "Vi må ta spranget, ellers dør vi alle her i natt, sa hun til dem.")) == null,
            "a Norwegian tag on Bokmål text is not corrected");

        // ── 3. no guessing ──────────────────────────────────────────────────────
        Console.WriteLine();
        Console.WriteLine("3. No confident verdict, no correction");
        Check(QaGates.CorrectedLanguage("DE", noVerdict) == null, "numbers only correct nothing");
        Check(QaGates.CorrectedLanguage("DE", string.Empty) == null, "empty text corrects nothing");

        // ── 4. the gate is the switch ───────────────────────────────────────────
        Console.WriteLine();
        Console.WriteLine("4. The checkbox decides, and no mismatch reject is written");
        string pipeline = Flatten(File.ReadAllText(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Pipeline/UploadPipeline.cs")));
        Check(pipeline.Contains("if (_config.QaVerifyLanguage) { correctedLang = Qa.QaGates.CorrectedLanguage(lang, srtContent);"),
            "the correction only runs behind the QaVerifyLanguage checkbox");
        Check(!pipeline.Contains("return $\"qa-lang-mismatch (tagName {lang}, content {detected})\";"),
            "the language mismatch is no longer a reject");
        Check(pipeline.Contains("qa-lang-mismatch"),
            "rows from older runs stay readable (the reject code survives in the explainer)");
        Check(pipeline.Contains("out string? correctedLang"),
            "the precheck hands the corrected language back to its caller");

        // ── 5. the correction follows ────────────────────────────────────────────
        Console.WriteLine();
        Console.WriteLine("5. The corrected language travels on");
        Check(pipeline.Contains("qaSurvivors.Add((cand.IsLoose, cand.Stream, cand.SubPos, cand.LoosePath, correctedLang,"),
            "the candidate the run keeps carries the corrected language");
        Check(pipeline.Contains("lang = correctedLang ?? lang;"),
            "the retry path corrects before it names the upload");
// UP-11
        Check(pipeline.Contains("[Sub Scribe] LANGUAGE {File} — tagged {Tag}, detected {Lang}"),
            "the line names tag and detection side by side");
        Check(!pipeline.Contains("the tag lies"),
            "and it does not accuse the tag");
        Check(pipeline.Contains("uploaded under {Lang}"),
            "the line ends with the language it actually goes up under");

        // ── 6. the GUI says so ───────────────────────────────────────────────────
        Console.WriteLine();
        Console.WriteLine("6. The GUI says so");
        string page = Flatten(File.ReadAllText(
            Path.Combine(root, "Jellyfin.Plugin.SubdlSync/Configuration/configPage.html")));
        string uploadGate = page.Substring(
            page.IndexOf("id=\"QaVerifyLanguage\"", StringComparison.Ordinal),
            Math.Min(600, page.Length - page.IndexOf("id=\"QaVerifyLanguage\"", StringComparison.Ordinal)));
        Check(uploadGate.Contains("Corrects a subtitle whose content speaks another language than its tag claims"),
            "the upload description says what it corrects");
        Check(uploadGate.Contains("uploaded under the detected language"),
            "… and where it goes: under the detected language");
        Check(uploadGate.Contains("Default: on."), "… and its default");
        Check(uploadGate.Contains("Correct language (content vs. tag)"),
            "the upload switch is labelled as a CORRECTION, not as a verification");
        string downloadGate = page.Substring(
            page.IndexOf("id=\"QaDownloadVerifyLanguage\"", StringComparison.Ordinal),
            Math.Min(600, page.Length - page.IndexOf("id=\"QaDownloadVerifyLanguage\"", StringComparison.Ordinal)));
        Check(downloadGate.Contains("Reject wrong language (content vs. tag)"),
            "the download switch is labelled as a REJECT — it discards the candidate");
        Check(downloadGate.Contains("is discarded and the next candidate is tried"),
            "… and its description says what happens instead of claiming an upload");

        // ── 7. UP-10: the detector speaks the house form ─────────────────────────
        Console.WriteLine();
        Console.WriteLine("7. UP-10: the detector answers in the house form");
        Check(QaGates.DetectLanguage(german) == "DEU", "German text is detected as DEU, not DE");
        Check(QaGates.DetectLanguage(english) == "ENG", "English text is detected as ENG, not EN");
        Check(QaGates.IsFamilyMatch("DEU", "DE"), "a two-letter code is translated before it is compared");
        Check(QaGates.IsFamilyMatch("MSA", "IND"), "the family list speaks T (Malay vs Indonesian)");
        Check(QaGates.CorrectedLanguage("DEU", german) == null,
            "the failure that refused every pack is closed: DEU against German text corrects nothing");
        Check(QaGates.CorrectedLanguage("POR", Cues(
                "Anteriormente em Foundation, o Império já estava a desmoronar-se sem que ninguém o travasse.",
                "Temos de fazer o salto, ou morremos todos aqui esta noite, disse ela.")) == null,
            "a correct Portuguese track keeps its POR");

        // ── 8. ST-02/QA-02: cached stream list sees the corrected language in the same scan ──
        Console.WriteLine();
        Console.WriteLine("8. ST-02/QA-02: the cached stream list sees the corrected language in the same scan");
        var updated = StreamProbeWith(new List<MediaStream>
        {
            Stream(0, "und"),
            Stream(1, "spa"),
            Stream(2, "und"),
        });
        updated.ApplyLanguages(new List<(int, string, bool)>
        {
            (0, "eng", false),
            (2, "fre", false),
        });
        var after = updated.Get()!;
        Check(after.Count == 3, "StreamProbe keeps all subtitle streams");
        Check(after[0].Language == "eng", "position 0 now reads the written language 'eng'");
        Check(after[1].Language == "spa", "position 1 (already tagged) stays 'spa'");
        Check(after[2].Language == "fre", "position 2 now reads the written language 'fre'");

        var untouched = StreamProbeWith(new List<MediaStream>
        {
            Stream(0, "und"),
            Stream(1, "spa"),
        });
        untouched.ApplyLanguages(new List<(int, string, bool)>());
        var unchanged = untouched.Get()!;
        Check(unchanged[0].Language == "und" && unchanged[1].Language == "spa",
            "Written=0 (empty list) leaves every stream language untouched");

        Console.WriteLine();
        Console.WriteLine(Failures.Count == 0
            ? $"langcorrect: {_checks} checks, all green."
            : $"langcorrect: {_checks} checks, {Failures.Count} FAILED.");
        return Failures.Count == 0 ? 0 : 1;
    }

    private static MediaStream Stream(int index, string language)
    {
        var s = new MediaStream
        {
            Type = MediaStreamType.Subtitle,
            IsExternal = false,
            Language = language,
            Index = index,
        };
        return s;
    }

    private static ScribeSeeder.StreamProbe StreamProbeWith(List<MediaStream> streams)
    {
        var probe = new ScribeSeeder.StreamProbe(null!, Guid.Empty);
        var type = typeof(ScribeSeeder.StreamProbe);
        type.GetField("_streams", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(probe, streams);
        type.GetField("_done", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(probe, true);
        return probe;
    }

    private static string Cues(params string[] lines)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < lines.Length; i++)
        {
            int start = 1 + (i * 5);
            sb.Append(i + 1).Append('\n')
              .Append("00:00:").Append(start.ToString("00", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",000 --> 00:00:").Append((start + 4).ToString("00", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",000\n")
              .Append(lines[i]).Append("\n\n");
        }

        return sb.ToString();
    }
}
