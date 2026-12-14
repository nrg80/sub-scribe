// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// F-M1010: der LESEWEG. Ein Staffel-Urteil ("kein Pack", weil eine Folge nicht in der Bibliothek liegt)
// muss den naechsten Lauf VOR jedem Sprachenscan beenden — und genau dann NICHT mehr gelten, wenn sich
// die Dateien der Staffel geaendert haben. Am echten Store, nicht am Quelltext.
using System;
using System.IO;
using Jellyfin.Plugin.SubScribe.Data;
using Jellyfin.Plugin.SubScribe.Registry;

namespace PackSeasonRun;

public static class Program
{
    private static int fehler;

    private static void Check(string was, bool ok, string detail = "")
    {
        if (ok)
        {
            Console.WriteLine("[PASS] " + was);
        }
        else
        {
            fehler++;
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
            // Ohne Attach schreibt Put still ins Leere (Store() liefert dann null) — genau diese Falle
            // hat den ersten Testlauf rot gemacht, und sie ist der Grund, warum hier am echten Store
            // geprueft wird statt am Quelltext.
            PackSeasonStore.Attach(new ScribeSqliteContext(System.IO.Path.Combine(dir, "sub-scribe.sqlite")));
            const string Imdb = "tt0000001";
            const int Season = 3;
            const string Sig = "aired=8|files=8|size=123456|stamp=2026-12-13";
            const string AndereSig = "aired=8|files=8|size=123999|stamp=2026-12-14";

            PackSeasonStore.Put(Imdb, Season, PackSeasonStore.SeasonTag, Sig, PackSeasonStore.NoPack,
                "episode 1 cannot join (the episode is not in the library)");

            Check("F-M1010: das Staffel-Urteil wird bei gleicher Signatur gelesen",
                PackSeasonStore.StillImpossible(Imdb, Season, PackSeasonStore.SeasonTag, Sig, out string grund),
                "StillImpossible = false");

            Check("F-M1010: der gelesene Grund nennt die fehlende Folge",
                PackSeasonStore.StillImpossible(Imdb, Season, PackSeasonStore.SeasonTag, Sig, out string g2)
                && g2.Contains("not in the library", StringComparison.Ordinal), "Grund: " + (g2 ?? "leer"));

            Check("F-M1010: eine geaenderte Staffel hebt das Urteil auf",
                !PackSeasonStore.StillImpossible(Imdb, Season, PackSeasonStore.SeasonTag, AndereSig, out _),
                "alte Signatur galt weiter");

            // Ein Paar-Urteil darf das Staffel-Urteil NICHT ersetzen oder verdecken.
            PackSeasonStore.Put(Imdb, Season, "DEU", Sig, PackSeasonStore.NoPack, "the text speaks ENG");
            Check("F-M1010: ein spaeteres Paar-Urteil laesst das Staffel-Urteil stehen",
                PackSeasonStore.StillImpossible(Imdb, Season, PackSeasonStore.SeasonTag, Sig, out _),
                "Staffel-Urteil verschwunden");

            Check("F-M1010: eine fremde Staffel bleibt unberuehrt",
                !PackSeasonStore.StillImpossible(Imdb, 4, PackSeasonStore.SeasonTag, Sig, out _),
                "Urteil leaks in Staffel 4");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        Console.WriteLine(fehler == 0 ? ">>> STAFFEL-URTEIL OK" : $">>> STAFFEL-URTEIL: {fehler} Fehler");
        return fehler == 0 ? 0 : 1;
    }
}
