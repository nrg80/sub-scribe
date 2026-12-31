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
// T82 (UP-18): laeuft das Sprachcode-Gate pro Datei nur EINMAL?
//
// The prod case from 30.09.2026 is reproduced: an arrival passes through the same cycle
// TWO seeds (download, then upload). The second seed asks Jellyfin for the streams, and
// Jellyfin returns its CACHED list — which does not yet know the tag just written.
//
// The test intentionally hands the second seed the same (old) stream list as the first.
// Before: second write, file = new hash. After: 0 written, file unchanged.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Data;
using Jellyfin.Plugin.SubScribe.Pipeline;
using Jellyfin.Plugin.SubScribe.Registry;
using Jellyfin.Plugin.SubScribe.ScheduledTasks;

internal static class RunOnce
{
    private static string _ffmpegPath = "/usr/bin/ffmpeg";
    private static string _ffprobePath = "/usr/bin/ffprobe";

    private static int Main(string[] args)
    {
        string media = args[0], root = args[1], ffmpeg = args[2];
        _ffmpegPath = ffmpeg;
        _ffprobePath = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? "", "ffprobe");
        // T178 (operator finding 15.11.2026, second occurrence): this harness DELETES its working
        // directory. Handed a repository root by mistake — e.g. by a script that passes the checkout to
        // every suite — it removes the sources. A directory carrying a repo marker is not a workdir, and
        // refusing is the only safe direction.
        if (File.Exists(Path.Combine(root, "build.yaml"))
            || Directory.Exists(Path.Combine(root, ".git"))
            || File.Exists(Path.Combine(root, ".gitignore")))
        {
            Console.WriteLine($">>> ERROR: '{root}' is a repository, not a working directory — this run would delete all files there.");
            return 3;
        }

        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);
        string work = Path.Combine(root, "item.mkv");
        BuildProbe(work, ffmpeg);   // eigene Probe: 2 grosse Spuren + 1 zu kleine

        using var db = new ScribeDbContext(Path.Combine(root, "db"), null);
        var reg = new ContentHashRegistry(db, null, null);
        var cfg = new PluginConfiguration { LogMode = LogLevelMode.Verbose, AllocateMissingLanguageCodes = true };
        var log = new RecLogger();

        // The state BEFORE the first run: exactly what Jellyfin read during import
        // (both tracks without language tag). This list is used for BOTH seeds.
        var jellyfinCachedStreams = Probe(work);
        Console.WriteLine("Jellyfin's (cached) streams before the run: "
            + string.Join(", ", jellyfinCachedStreams.Select((s, i) => "s" + i + "=" + (s.Language ?? "<none>"))));

        string h0 = reg.GetMediaHash(work);
        var st0 = Stat(work);
        reg.EnsureFile(h0, "aa11bb22cc33dd44aa11bb22cc33dd44", work);
        Console.WriteLine("Start: hash=" + h0 + " size=" + st0.Size + " mtime=" + st0.MTime);

        // ---- Seed 1 (download): darf schreiben ----
        var gate1 = new LanguageTagGate(log, cfg, reg);
        var r1 = gate1.RunAsync(work, jellyfinCachedStreams, ffmpeg, CancellationToken.None).GetAwaiter().GetResult();
        string h1 = r1.NewHash ?? reg.GetMediaHash(work);
        // Like the seeder: first the identity move (which pulls ALL rows, including the
        // attempt markers), then record the resolved tracks under the new hash.
        if (r1.OldHash != null && r1.NewHash != null) reg.ReplaceMediaIdentity(r1.OldHash, r1.NewHash);
        reg.EnsureFile(h1, "aa11bb22cc33dd44aa11bb22cc33dd44", work);
        foreach (var (pos, lang, hi) in r1.Tracks) reg.ObserveEmbed(h1, pos, lang, hi);
        var st1 = Stat(work);
        Console.WriteLine();
        Console.WriteLine("SEED 1 (download): " + r1.Written + " writes, " + r1.Tracks.Count + " tracks detected");
        Console.WriteLine("  hash " + h0 + " -> " + h1 + " | size=" + st1.Size + " mtime=" + st1.MTime);
        var tags1 = Probe(work);
        Console.WriteLine("  Tags in der Datei jetzt: "
            + string.Join(", ", tags1.Select((s, i) => "s" + i + "=" + (s.Language ?? "<none>"))));

        // ---- Seed 2 (upload): Jellyfin liefert WEITER die alte Liste ----
        int logMark = log.Lines.Count;
        var gate2 = new LanguageTagGate(log, cfg, reg);
        var r2 = gate2.RunAsync(work, jellyfinCachedStreams, ffmpeg, CancellationToken.None).GetAwaiter().GetResult();
        string h2 = r2.NewHash ?? reg.GetMediaHash(work);
        var st2 = Stat(work);
        Console.WriteLine();
        Console.WriteLine("SEED 2 (upload, alte Streamliste): " + r2.Written + " writtenCounts, " + r2.Tracks.Count + " Spuren erkannt");
        Console.WriteLine("  hash " + h1 + " -> " + h2 + " | size=" + st2.Size + " mtime=" + st2.MTime);

        int writesInPass2 = log.Lines.Skip(logMark).Count(x => x.Contains("language code(s) written into the container"));
        bool fileUntouched = st1.Size == st2.Size && st1.MTime == st2.MTime && h1 == h2;
        bool ok = r1.Written > 0 && r2.Written == 0 && fileUntouched;

        Console.WriteLine();
        Console.WriteLine("Schreib-Zeilen im 2. Lauf: " + writesInPass2 + " (expectedCount 0)");
        Console.WriteLine(ok
            ? ">>> T82 OK: file was written exactly ONCE; the second seed did nothing more"
            : ">>> T82 ERROR: expected 1 write, seen " + (r1.Written > 0 ? "2" : r1.Written));

        // ---- UP-18: a track the detection CANNOT resolve ----
        // The case from the library: a track whose language the classifier cannot
        // determine. The tag stays missing, so the cheap pre-check in the seeder says on
        // EVERY scan "there is an untagged track" — and without a marker the file is opened
        // again every time. Expected: run 1 tries and remembers, run 2 does not open the
        // file at all.
        Console.WriteLine();
        Console.WriteLine("=== UP-18: unaufloesbare Spur ===");
        string work2 = Path.Combine(root, "unresolvable.mkv");
        BuildProbe(work2, ffmpeg);

        string u0 = reg.GetMediaHash(work2);
        var ust0 = Stat(work2);
        reg.EnsureFile(u0, "cc33dd44ee55ff66cc33dd44ee55ff66", work2);
        var uStreams = Probe(work2);

        var ugate1 = new LanguageTagGate(log, cfg, reg);
        var ur1 = ugate1.RunAsync(work2, uStreams, ffmpeg, CancellationToken.None).GetAwaiter().GetResult();
        int uAttempts1 = log.Lines.Count(x => x.Contains("left unresolved"));
        Console.WriteLine("Run 1: " + ur1.Written + " writes, " + uAttempts1 + " track(s) not resolvable");

        // The seeder moves the rows to the new hash — the markers must move with them.
        // Order as in ScribeSeeder.AllocateMissingLanguageCodes: first the move, THEN read the
        // current hash. The other way around uCur holds the OLD hash, the markers look at the new
        // one and the test fails on its own setup instead of the code.
        if (ur1.OldHash != null && ur1.NewHash != null) reg.ReplaceMediaIdentity(ur1.OldHash, ur1.NewHash);
        string uCur = reg.GetMediaHash(work2);
        foreach (var (pos, lang, hi) in ur1.Tracks) reg.ObserveEmbed(uCur, pos, lang, hi);

        var marks = reg.DetectedPositions(uCur);
        Console.WriteLine("Markers in the DB: " + marks.Count + " position(s) [" + string.Join(",", marks) + "]");
        var rows = reg.GetEmbeds(uCur);
        foreach (var r in rows)
        {
            Console.WriteLine("  pos " + r.SubPos + ": outcome=" + (r.DetectionOutcome ?? "-")
                + " at=" + (r.DetectionAttemptedAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "-")
                + " status=" + r.Status + " lang='" + r.Language + "'");
        }

        int logMark2 = log.Lines.Count;
        var ust1 = Stat(work2);
        var ugate2 = new LanguageTagGate(log, cfg, reg);
        var ur2 = ugate2.RunAsync(work2, uStreams, ffmpeg, CancellationToken.None).GetAwaiter().GetResult();
        var ust2 = Stat(work2);
        bool uSkippedLine = log.Lines.Skip(logMark2).Any(x => x.Contains("already ran through language detection"));
        bool uNoProbe = !log.Lines.Skip(logMark2).Any(x => x.Contains("left unresolved"))
                        && !log.Lines.Skip(logMark2).Any(x => x.Contains("untagged track resolved"));
        bool uUntouched = ust1.Size == ust2.Size && ust1.MTime == ust2.MTime;

        Console.WriteLine("Run 2: skip line=" + uSkippedLine + ", no more detection=" + uNoProbe
            + ", file unchanged=" + uUntouched);
        bool uOk = uAttempts1 > 0 && marks.Count > 0 && rows.Any(r => r.DetectionAttemptedAt != null)
                   && uSkippedLine && uNoProbe && uUntouched;
        Console.WriteLine(uOk
            ? ">>> UP-18 OK: run 1 remembers the attempt with a date, run 2 no longer opens the file"
            : ">>> UP-18 ERROR: the second run opened the file again");

        // ---- Der Refresh-Eingriff: loescht ForgetStaleEmbeds VERDICT-Zeilen? ----
        // The question behind it: a track without assignable language (untagged) does not appear in Jellyfin's
        // stream list — EmbeddedTracks drops it. ForgetStaleEmbeds compares
        // exactly against this list, so EVERY row for such a track looks "orphaned".
        // The check is whether the sweep throws away an already rendered verdict row.
        Console.WriteLine();
        Console.WriteLine("=== Refresh-Eingriff (ForgetStaleEmbeds) ===");

        // (a) Existing verdict class: the uploader writes Language="UN" for und-too-small.
        string vHash = reg.GetMediaHash(work2);
        reg.MarkEmbed(vHash, 2, "UN", false, SubtitleStatus.Rejected,
            contentHash: "deadbeefdeadbeef", reason: RejectReason.UndTooSmall);
        bool before1 = reg.GetEmbed(vHash, 2) != null;

        // (b) Unsere neue Versuchs-Zeile (Sprache ebenfalls unbekannt).
        bool before2 = reg.GetEmbed(vHash, 2)?.DetectionAttemptedAt != null;

        var currentTracks = SidecarNaming.EmbeddedTracks(Probe(work2));
        Console.WriteLine("  Jellyfin sieht " + currentTracks.Count + " zuordenbare Spur(en): "
            + string.Join(", ", currentTracks.Select(t => "pos" + t.SubPos + "=" + t.langCode)));

        int swept = reg.ForgetStaleEmbeds(vHash, currentTracks);
        var after = reg.GetEmbed(vHash, 2);
        Console.WriteLine("  Sweep removed " + swept + " row(s)");

        bool verdictSurvived = after != null && after.Status == SubtitleStatus.Rejected
                               && after.Reason == RejectReason.UndTooSmall;
        bool markerSurvived = after != null && after.DetectionAttemptedAt != null;

        Console.WriteLine("  Verdict row (rejected/und-too-small) survives: " + verdictSurvived);
        Console.WriteLine("  Attempt marker (DetectionAttemptedAt) survives  : " + markerSurvived);
        Console.WriteLine(verdictSurvived && markerSurvived
            ? ">>> OK: rows without assignable language survive the sweep"
            : ">>> ERROR: the refresh deleted a verdict row (before=" + before1 + "/" + before2 + ")");

        // ---- LG-16/LG-17: traffic-light criteria for the wait task ----
        // Ein einziger Grundsatz (Nutzer-Freigabe 30.09.2026):
        //   green  = the work ran and ended without exception
        //   yellow = the work did not take place, nothing is broken (quota, lock, user stop)
        //   red    = something is broken (exception, failed cycle)
        //   grey   = intentionally not run (disabled), never run, or scan without change
        Console.WriteLine();
        Console.WriteLine("=== LG-16/LG-17: Ampel-Kriterien ===");

        var cases = new (string Name, bool Finished, string Seed, string SeedDetail,
                         string Dir, string DirDetail, string WantOutcome)[]
        {
            // green: scan ran, direction without special fate
            ("scan ok", true, WorkerRunRegistry.Outcome.Ok, "8 upload, 0 download queued", null, null,
             WorkerRunRegistry.Outcome.Ok),
            // green: pre-check found nothing -> grey, NOT green
            ("scan skipped", true, WorkerRunRegistry.Outcome.Skipped, "no changes — scan skipped", null, null,
             WorkerRunRegistry.Outcome.Skipped),
            // gelb: Quota (Prod 30.09.2026 18:51, 2 von 1144 Items)
            ("quota", true, WorkerRunRegistry.Outcome.Ok, "0 upload, 1138 download queued",
             WorkerRunRegistry.Outcome.Deferred, "download quota/rate limit",
             WorkerRunRegistry.Outcome.Deferred),
            // yellow: seeder deferred itself (lock busy), direction has no own fate
            ("seeder deferred", true, WorkerRunRegistry.Outcome.Deferred, "run lock busy", null, null,
             WorkerRunRegistry.Outcome.Deferred),
            // gelb: User-Stop
            ("user stop", true, WorkerRunRegistry.Outcome.Ok, "0 upload, 5 download queued",
             WorkerRunRegistry.Outcome.Cancelled, string.Empty, WorkerRunRegistry.Outcome.Cancelled),
            // red: failed cycle (prod 17:22:39) — must be red, not green
            ("cycle failed", true, WorkerRunRegistry.Outcome.Ok, "0 upload, 3 download queued",
             WorkerRunRegistry.Outcome.Failed, string.Empty, WorkerRunRegistry.Outcome.Failed),
            // red: the scan itself threw
            ("scan failed", true, WorkerRunRegistry.Outcome.Failed, "ffprobe not found", null, null,
             WorkerRunRegistry.Outcome.Failed),
            // red beats yellow: a failed cycle with a preceding quota stays red
            ("failed beats quota", true, WorkerRunRegistry.Outcome.Ok, "0 upload, 3 download queued",
             WorkerRunRegistry.Outcome.Failed, "boom", WorkerRunRegistry.Outcome.Failed),
            // Cap abgelaufen: laeuft noch
            ("cap expired", false, null, null, null, null, WorkerRunRegistry.Outcome.Running),
        };

        bool lightsOk = true;
        foreach (var c in cases)
        {
            var (got, det) = WorkerRunRegistry.DescribeCycle(
                c.Finished, c.Seed, c.SeedDetail, c.Dir, c.DirDetail);
            bool pass = got == c.WantOutcome && !string.IsNullOrWhiteSpace(det);
            if (!pass) { lightsOk = false; }
            Console.WriteLine(string.Format(
                "  {0,-18} -> {1,-9} {2}  \"{3}\"",
                c.Name, got, pass ? "OK " : "FAIL", det));
        }
        Console.WriteLine(lightsOk
            ? ">>> LG-17 OK: green/yellow/red/grey per the agreed principle"
            : ">>> LG-17 ERROR: at least one light is wrong");

        bool seederListed = WorkerRunRegistry.KnownWorkers.Any(w => w.Key == WorkerRunRegistry.SeederKey);
        Console.WriteLine("  Seeder in KnownWorkers: " + seederListed);

        // ---- LG-08: the refresh detail line names the rebuild ----
        // User decision 30.09.2026: compaction is no longer released, the rebuild is
        // the accepted answer. But the line said "ok" with a text that read like a clean
        // run — the fallback was invisible.
        Console.WriteLine();
        Console.WriteLine("=== LG-08: Refresh-Detailzeile ===");

        string dClean = ScribeDatabaseRefreshTask.BuildRefreshDetail(
            null, 33, 10, 0, 0, 450, null);
        string dRebuilt = ScribeDatabaseRefreshTask.BuildRefreshDetail(
            null, 33, 10, 0, 0, 450, "compaction failed — rebuilt from own rows (12419072 -> 8249344 bytes)");
        string dNothing = ScribeDatabaseRefreshTask.BuildRefreshDetail(
            null, 0, 0, 0, 0, 0, null);
        string dFailed = ScribeDatabaseRefreshTask.BuildRefreshDetail(
            new InvalidOperationException("boom"), 0, 0, 0, 0, 0, null);

        Console.WriteLine("  clean        : \"" + dClean + "\"");
        Console.WriteLine("  rebuild      : \"" + dRebuilt + "\"");
        Console.WriteLine("  nothing to do: \"" + dNothing + "\"");
        Console.WriteLine("  exception    : \"" + dFailed + "\"");

        bool detailOk = dClean == "removed 10 dead state, forgot 0 stale row(s), 450 item(s) with open files"
                        && dRebuilt.Contains("rebuilt from own rows") && dRebuilt.Contains("12419072")
                        && dRebuilt.StartsWith("removed 10 dead state")
                        && dNothing == "nothing to change"
                        && dFailed == "boom";
        // Print sub-conditions individually so a failure can be named
        bool c1 = dClean == "removed 10 dead state, forgot 0 stale row(s), 450 item(s) with open files";
        bool c2 = dRebuilt.Contains("rebuilt from own rows");
        bool c3 = dRebuilt.Contains("12419072");
        bool c4 = dNothing == "nothing to change";
        bool c5 = dFailed == "boom";
        Console.WriteLine("  sub-conditions: clean=" + c1 + " containsRebuild=" + c2
            + " containsSize=" + c3 + " nothing=" + c4 + " exception=" + c5);
        Console.WriteLine(detailOk
            ? ">>> LG-08 OK: the rebuild fallback stands in the line, the numbers stay"
            : ">>> LG-08 ERROR: the detail line hides the rebuild or loses the numbers");

        bool allOk = ok && uOk && verdictSurvived && markerSurvived && lightsOk && seederListed && detailOk;
        Console.WriteLine();
        Console.WriteLine("--- log lines (normal) ---");
        foreach (var l in log.Lines) Console.WriteLine("  " + l);
        return allOk ? 0 : 1;
    }

    // ---- Hilfen ----

    private static (long Size, long MTime) Stat(string p)
    {
        var fi = new FileInfo(p);
        return (fi.Length, fi.LastWriteTimeUtc.Ticks);
    }

    /// <summary>Reads the subtitle tracks as Jellyfin sees them — language tag from the container.</summary>
    private static List<MediaBrowser.Model.Entities.MediaStream> Probe(string media)
    {
        var psi = new System.Diagnostics.ProcessStartInfo { FileName = _ffprobePath, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in new[] { "-v", "error", "-select_streams", "s", "-show_entries", "stream=index:stream_tags=language", "-of", "default=nw=1", media })
            psi.ArgumentList.Add(a);
        var pr = System.Diagnostics.Process.Start(psi);
        string raw = pr.StandardOutput.ReadToEnd();
        pr.WaitForExit();

        var outl = new List<MediaBrowser.Model.Entities.MediaStream>();
        foreach (var lineRaw in raw.Split('\n'))
        {
            var line = lineRaw.Trim();
            if (line.StartsWith("index=", StringComparison.Ordinal))
            {
                outl.Add(new MediaBrowser.Model.Entities.MediaStream
                {
                    Type = MediaBrowser.Model.Entities.MediaStreamType.Subtitle,
                    Codec = "subrip",
                    Language = null
                });
            }
            else if (line.StartsWith("TAG:language=", StringComparison.Ordinal) && outl.Count > 0)
            {
                outl[outl.Count - 1].Language = line.Substring(13).Trim();
            }
        }
        return outl;
    }


    /// <summary>
    /// Builds the probe file for both tests: THREE text tracks without language tag.
    /// <list type="number">
    /// <item>s0 — ~9 KB English text (detected and tagged: the T82 case);</item>
    /// <item>s1 — ~9 KB German text (same);</item>
    /// <item>s2 — ~600 bytes (below the 2 KB threshold, so NOT resolvable: the UP-18 case).</item>
    /// </list>
    /// The third track is the point: it stays untagged after every run, so the seeder's cheap
    /// pre-check reports it as work on EVERY scan, and without the attempt marker in the database
    /// the file is opened again every time.
    /// </summary>
    private static void BuildProbe(string target, string ffmpeg)
    {
        string en = Path.ChangeExtension(target, ".en.srt");
        string de = Path.ChangeExtension(target, ".de.srt");
        string tiny = Path.ChangeExtension(target, ".tiny.srt");

        // Enough text for detection, clearly in the respective language.
        File.WriteAllText(en, Cues(new[]
        {
            "The quick brown fox jumps over the lazy dog every single morning.",
            "She said that we should meet at the station before the train leaves.",
            "I do not think this is going to work the way you hope it will.",
            "There is nothing left to say about the matter, so let us go home.",
            "He walked through the door and never looked back at the burning house."
        }, 9000));

        File.WriteAllText(de, Cues(new[]
        {
            "The quick brown fox jumps over the dog every single morning.",
            "She said we should meet at the station before the train leaves.",
            "I do not think it will work the way you hope.",
            "There is nothing more to say about this matter, so let us go home.",
            "He went through the door and never looked back at the burning house."
        }, 9000));

        // Too little text for a verdict — exactly the class that stays untagged permanently.
        File.WriteAllText(tiny, Cues(new[] { "Hello there." }, 1500));  // < 2048 characters: stays untagged

        var psi = new System.Diagnostics.ProcessStartInfo { FileName = _ffmpegPath, RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in new[]
        {
            "-y", "-v", "error",
            "-f", "lavfi", "-i", "color=c=black:s=320x240:d=1",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=1",
            "-i", en, "-i", de, "-i", tiny,
            "-map", "0:v", "-map", "1:a", "-map", "2:s", "-map", "3:s", "-map", "4:s",
            "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-c:s", "srt",
            target
        })
        {
            psi.ArgumentList.Add(a);
        }

        var pr = System.Diagnostics.Process.Start(psi);
        pr.StandardError.ReadToEnd();
        pr.WaitForExit();
        File.Delete(en); File.Delete(de); File.Delete(tiny);
    }

    /// <summary>Builds SRT cues from the given sentences, repeated until the size fits.</summary>
    private static string Cues(string[] sentences, int targetChars)
    {
        var sb = new System.Text.StringBuilder();
        int i = 0;
        while (sb.Length < targetChars)
        {
            i++;
            int start = i * 5, end = start + 4;
            sb.Append(i).Append('\n');
            sb.Append("00:").Append((start / 60).ToString("00")).Append(':').Append((start % 60).ToString("00")).Append(",000 --> ");
            sb.Append("00:").Append((end / 60).ToString("00")).Append(':').Append((end % 60).ToString("00")).Append(",000\n");
            sb.Append(sentences[i % sentences.Length]).Append("\n\n");
        }
        return sb.ToString();
    }

    private sealed class RecLogger : ILogger
    {
        public List<string> Lines { get; } = new();
        public IDisposable BeginScope<TState>(TState state) => new Nop();
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (formatter != null) Lines.Add("[" + logLevel + "] " + formatter(state, exception));
        }
        private sealed class Nop : IDisposable { public void Dispose() { } }
    }
}
