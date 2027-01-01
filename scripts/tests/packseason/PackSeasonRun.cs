// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// CF-19: the read path. A season verdict ("no pack", because one episode is not in the library)
// must end the next run BEFORE every language scan — and exactly then no longer apply when
// the season's files have changed. On the real store, not the source code.
using System;
using System.IO;
using Jellyfin.Plugin.SubScribe.Data;
using Jellyfin.Plugin.SubScribe.Registry;

namespace PackSeasonRun;

public static class Program
{
    private static int errorText;

    private static void Check(string was, bool ok, string detail = "")
    {
        if (ok)
        {
            Console.WriteLine("[PASS] " + was);
        }
        else
        {
            errorText++;
            Console.WriteLine($"[FAIL] {was} — {detail}");
        }
    }

    public static int Main()
    {
        var dir = Path.Combine(Path.GetTempPath(), "scribe-packseason-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var db = new ScribeDbContext(dir, null);
            // Without Attach, Put silently writes into the void (Store() then returns null) — exactly this trap
            // made the first test run red, and it is the reason why the real store is tested here
            // instead of the source code.
            PackSeasonStore.Attach(new ScribeSqliteContext(System.IO.Path.Combine(dir, "sub-scribe.sqlite")));
            const string Imdb = "tt0000001";
            const int Season = 3;
            const string Sig = "aired=8|files=8|size=123456|stamp=2026-12-13";
            const string OtherSig = "aired=8|files=8|size=123999|stamp=2026-12-14";

            PackSeasonStore.Put(Imdb, Season, PackSeasonStore.SeasonTag, Sig, PackSeasonStore.NoPack,
                "episode 1 cannot join (the episode is not in the library)");

            Check("CF-19: the season verdict is read back with the same signature",
                PackSeasonStore.StillImpossible(Imdb, Season, PackSeasonStore.SeasonTag, Sig, out string reason),
                "StillImpossible = false");

            Check("CF-19: the read reason names the missing episode",
                PackSeasonStore.StillImpossible(Imdb, Season, PackSeasonStore.SeasonTag, Sig, out string g2)
                && g2.Contains("not in the library", StringComparison.Ordinal), "reason: " + (g2 ?? "empty"));

            Check("CF-19: a changed season lifts the verdict",
                !PackSeasonStore.StillImpossible(Imdb, Season, PackSeasonStore.SeasonTag, OtherSig, out _),
                "old signature still applied");

            // A pair verdict must NOT replace or hide the season verdict.
            PackSeasonStore.Put(Imdb, Season, "DEU", Sig, PackSeasonStore.NoPack, "the text speaks ENG");
            Check("CF-19: a later pair verdict leaves the season verdict standing",
                PackSeasonStore.StillImpossible(Imdb, Season, PackSeasonStore.SeasonTag, Sig, out _),
                "season verdict gone");

            Check("CF-19: a foreign season stays untouched",
                !PackSeasonStore.StillImpossible(Imdb, 4, PackSeasonStore.SeasonTag, Sig, out _),
                "verdict leaks into season 4");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        Console.WriteLine(errorText == 0 ? ">>> SEASON VERDICT OK" : $">>> SEASON VERDICT: {errorText} errors");
        return errorText == 0 ? 0 : 1;
    }
}
