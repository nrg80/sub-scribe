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

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Data;
using Jellyfin.Plugin.SubScribe.Pipeline;
using Jellyfin.Plugin.SubScribe.Registry;

// T81: does the registry find the language written by the seeder where the STREAMLIST does not see it?
internal static class SwapRun
{
    private static int Main(string[] args)
    {
        string media = args[0], root = args[1], ffmpeg = args[2];
        // T178 (operator finding 15.11.2026, second occurrence): this harness DELETES its working
        // directory. Handed a repository root by mistake — e.g. by a script that passes the checkout to
        // every suite — it removes the sources. A directory carrying a repo marker is not a workdir, and
        // refusing is the only safe direction.
        if (File.Exists(Path.Combine(root, "build.yaml"))
            || Directory.Exists(Path.Combine(root, ".git"))
            || File.Exists(Path.Combine(root, ".gitignore")))
        {
            Console.WriteLine($">>> ERROR: '{root}' is a repository, not a working directory — this run would delete all FileList there.");
            return 3;
        }

        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);
        string work = Path.Combine(root, "item.mkv");
        File.Copy(media, work, true);

        using var db = new ScribeDbContext(Path.Combine(root, "db"), null);
        var reg = new ContentHashRegistry(db, null, null);
        var cfg = new PluginConfiguration { LogMode = LogLevelMode.Normal, AllocateMissingLanguageCodes = true };

        // 1) The seeder path: gate WITH registry -> writes tags, writes the rows
        string h1 = reg.GetMediaHash(work)!;
        reg.EnsureFile(h1, "aa11bb22cc33dd44aa11bb22cc33dd44", work);
        var streams = Probe(work);
        var gate = new LanguageTagGate(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, cfg, reg);
        var res = gate.RunAsync(work, streams, ffmpeg, CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine("Seeder-Gate: " + res.UntaggedSeen + " untagged, " + res.Wanted.Count + " detected, " + res.Written + " written");
        string cur = res.NewHash ?? h1;
        reg.EnsureFile(cur, "aa11bb22cc33dd44aa11bb22cc33dd44", work);
        foreach (var (pos, lang, hi) in res.Tracks) reg.ObserveEmbed(cur, pos, lang, hi);
        Console.WriteLine("  Registry rows under " + cur + ": " + reg.GetEmbeds(cur).Count);

        // 2) The STREAMLIST as Jellyfin delivers it (cached -> old tags)
        var stale = Probe(work);   // freshly read, but we simulate Jellyfin's cache with the OLD state
        var staleStreams = streams; // the state BEFORE writing
        var viaStreams = Jellyfin.Plugin.SubScribe.Registry.SidecarNaming.EmbeddedPresentLanguages(staleStreams);
        var viaRegistry = reg.EmbeddedLanguages(work);
        Console.WriteLine();
        Console.WriteLine("EmbeddedPresentLanguages (stream list, OLD state): [" + string.Join(",", viaStreams.OrderBy(x=>x)) + "]");
        Console.WriteLine("EmbeddedLanguages        (registry, current)      : [" + string.Join(",", viaRegistry.OrderBy(x=>x)) + "]");

        // 3) The question: which languages are visible via the registry that the stream list does NOT have?
        var onlyRegistry = viaRegistry.Where(x => !viaStreams.Contains(x)).OrderBy(x => x).ToList();
        Console.WriteLine();
        Console.WriteLine("Only visible via the registry: [" + string.Join(",", onlyRegistry) + "]");
        Console.WriteLine("Expected: the 4 resolved LanguageList RU + ZH (the stream list does not know them)");
        bool ok = onlyRegistry.Count > 0 && onlyRegistry.All(x => x is "RU" or "ZH");
        Console.WriteLine();
        Console.WriteLine(ok ? ">>> OK: die Registry liefert genau die LanguageList, die die Streamliste verschweigt"
                            : ">>> ERROR: expected RU/ZH, got " + string.Join(",", onlyRegistry));
        return ok ? 0 : 1;
    }

    private static List<MediaBrowser.Model.Entities.MediaStream> Probe(string media)
    {
        var psi = new System.Diagnostics.ProcessStartInfo { FileName = "/usr/bin/ffprobe", RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in new[] { "-v","error","-show_entries","stream=index,codec_type,codec_name:stream_tags=language","-of","csv=p=0", media })
            psi.ArgumentList.Add(a);
        var pr = System.Diagnostics.Process.Start(psi)!;
        string raw = pr.StandardOutput.ReadToEnd(); pr.WaitForExit();
        var known = new HashSet<string> { "video","audio","subtitle","data","attachment" };
        var outl = new List<MediaBrowser.Model.Entities.MediaStream>();
        foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.Split(',');
            string type = f.FirstOrDefault(x => known.Contains(x)) ?? "video";
            if (type != "subtitle") continue;
            string? tag = null;
            for (int c = f.Length - 1; c >= 1; c--)
            {
                var v = f[c];
                if (known.Contains(v)) continue;
                if (v.Any(ch => char.IsDigit(ch)) || v.Contains("_")) break;
                if (v.Length >= 2 && v.Length <= 9 && v.All(char.IsLetter)) tag = v;
                break;
            }
            outl.Add(new MediaBrowser.Model.Entities.MediaStream {
                Type = MediaBrowser.Model.Entities.MediaStreamType.Subtitle,
                Codec = f.Skip(1).FirstOrDefault(x => !known.Contains(x)) ?? "subrip",
                Language = tag });
        }
        return outl;
    }
}
