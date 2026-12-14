// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// F-M1012: zwei Threads auf EINEM Kontext. Der eine schreibt so, wie es die Registries tun —
// db.SaveChanges() ohne Gate —, der andere liest die Statistikzeile so, wie es /Stats tut.
// Vor dem Fix warf der Leser "A second operation was started on this context instance"; jetzt muss
// die Messung null Ausnahmen zeigen.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Jellyfin.Plugin.SubScribe.Data;
using Jellyfin.Plugin.SubScribe.Registry;

namespace DbGateRun;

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
        var dir = Path.Combine(Path.GetTempPath(), "scribe-dbgate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var ausnahmen = new List<string>();
        try
        {
            using var db = new ScribeDbContext(dir, null);
            var ctx = db.Context;   // derselbe Kontext, den die Registries direkt benutzen
            db.StatusStats.Upsert(new StatusStatsEntity { Id = "status", Downloaded = 1 });
            db.SaveNow();

            // Genug Zeilen, damit ein SaveChanges messbar dauert: nur dann koennen sich Schreiben und
            // Lesen ueberhaupt ueberlappen. Ein einzelner Datensatz war zu schnell — die Gegenprobe
            // ohne Gate blieb damit gruen, also bewies der Test nichts.
            for (int i = 0; i < 4000; i++)
            {
                ctx.Set<PackSeasonEntity>().Add(new PackSeasonEntity
                {
                    Id = "tt000000" + i + "|1|DEU",
                    Signature = "sig",
                    Verdict = "no-pack",
                    Reason = "test",
                });
            }

            ctx.SaveChanges();

            // Die Zeilen EINMAL vor den Threads holen: der Schreiber fasst danach nur noch die
            // verfolgten Instanzen an. Sonst misst der Test eine ungegatete ABFRAGE, nicht das
            // Schreiben — und das war nicht die Ursache.
            var alleZeilen = ctx.Set<PackSeasonEntity>().ToList();

            const int Runden = 60;
            var start = new ManualResetEventSlim();
            var leser = new Thread(() =>
            {
                start.Wait();
                for (int i = 0; i < 600; i++)
                {
                    try
                    {
                        var row = db.StatusStats.ReadFresh("status");
                        if (row == null)
                        {
                            lock (ausnahmen) ausnahmen.Add("ReadFresh lieferte null");
                        }
                    }
                    catch (Exception ex)
                    {
                        lock (ausnahmen) ausnahmen.Add("Leser: " + ex.GetType().Name + ": " + ex.Message);
                    }
                }
            });

            var schreiber = new Thread(() =>
            {
                start.Wait();
                for (int i = 0; i < Runden; i++)
                {
                    try
                    {
                        // Genau der Weg der Registries: ein langes Schreiben ohne eigenes Gate.
                        foreach (var r in alleZeilen)
                        {
                            r.Reason = "run-" + i;
                        }

                        ctx.SaveChanges();
                    }
                    catch (Exception ex)
                    {
                        lock (ausnahmen) ausnahmen.Add("Schreiber: " + ex.GetType().Name + ": " + ex.Message);
                    }
                }
            });

            leser.Start();
            schreiber.Start();
            start.Set();
            leser.Join(TimeSpan.FromSeconds(120));
            schreiber.Join(TimeSpan.FromSeconds(120));

            // DETERMINISTISCHER Teil: haelt ein Thread das Gate, MUSS ein Schreibvorgang warten.
            // Das ist die eigentliche Zusage — der Stresstest oben kann zeitlich danebengreifen.
            var gehalten = new ManualResetEventSlim();
            var freigeben = new ManualResetEventSlim();
            var halter = new Thread(() =>
            {
                lock (ctx.Gate)
                {
                    gehalten.Set();
                    freigeben.Wait(TimeSpan.FromSeconds(5));
                }
            });
            halter.Start();
            gehalten.Wait(TimeSpan.FromSeconds(5));
            // Ohne offene Aenderung kehrt SaveChanges sofort zurueck — die Sperre waere dann nicht messbar.
            alleZeilen[0].Reason = "blocking-" + Guid.NewGuid().ToString("N");
            long wartezeit;
            var uhr = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                ctx.SaveChanges();
                wartezeit = uhr.ElapsedMilliseconds;
                Check("F-M1012: ein Schreibvorgang wartet, solange ein anderer das Gate haelt",
                    wartezeit >= 150, "nur " + wartezeit + " ms — das Gate greift nicht");
            }
            catch (Exception ex)
            {
                Check("F-M1012: ein Schreibvorgang wartet, solange ein anderer das Gate haelt", false, ex.GetType().Name);
            }
            finally
            {
                freigeben.Set();
                halter.Join(TimeSpan.FromSeconds(5));
            }

            Check($"F-M1012: {Runden} lange Schreib- und 600 Lesevorgaenge ohne Ausnahme",
                ausnahmen.Count == 0,
                ausnahmen.Count == 0 ? "" : ausnahmen.Count + "x, erste: " + ausnahmen[0]);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        Console.WriteLine(fehler == 0 ? ">>> KONTEXT-GATE OK" : $">>> KONTEXT-GATE: {fehler} Fehler");
        return fehler == 0 ? 0 : 1;
    }
}
