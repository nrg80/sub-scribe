// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// CF-06: zwei Threads auf EINEM Kontext. Der eine schreibt so, wie es die Registries tun —
// db.SaveChanges() ohne Gate —, der andere liest die Statistikzeile so, wie es /Stats tut.
// Vor dem Fix warf der Leser "A second operation was started on this context instance"; jetzt muss
// die Messung null Ausnahmen zeigen.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Jellyfin.Plugin.SubScribe.Data;
using Jellyfin.Plugin.SubScribe.Registry;
using Microsoft.EntityFrameworkCore;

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
                Check("CF-06: ein Schreibvorgang wartet, solange ein anderer das Gate haelt",
                    wartezeit >= 150, "nur " + wartezeit + " ms — das Gate greift nicht");
            }
            catch (Exception ex)
            {
                Check("CF-06: ein Schreibvorgang wartet, solange ein anderer das Gate haelt", false, ex.GetType().Name);
            }
            finally
            {
                freigeben.Set();
                halter.Join(TimeSpan.FromSeconds(5));
            }

            Check($"CF-06: {Runden} lange Schreib- und 600 Lesevorgaenge ohne Ausnahme",
                ausnahmen.Count == 0,
                ausnahmen.Count == 0 ? "" : ausnahmen.Count + "x, erste: " + ausnahmen[0]);

            // ---- ST-21 / ST-52: EF key immutability and identity migration -----------------------
            Console.WriteLine("EF-Schluesselvergiftung: Waechter-Tests");
            string keyDir = Path.Combine(Path.GetTempPath(), "scribe-keyfix-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(keyDir);
            try
            {
                using var db2 = new ScribeDbContext(keyDir, null);

                // 1) Upsert with same business key but a different TrackId keeps the existing identifier.
                db2.Files.Upsert(new FileEntity { OsHash = "hashA", Created = DateTime.UtcNow, LastSeen = DateTime.UtcNow });
                db2.SaveNow();
                var fileA = db2.Files.FindById("hashA")!;
                string firstId = ScribeIds.TrackIdOf(fileA.FileId, "aaa");
                db2.Tracks.Upsert(new TrackEntity
                {
                    TrackId = firstId,
                    MediaHash = "hashA",
                    SubPos = 1,
                    Language = "DEU",
                    Status = SubtitleStatus.Observed,
                    Created = DateTime.UtcNow,
                    LastSeen = DateTime.UtcNow,
                });
                db2.SaveNow();
                db2.Tracks.Upsert(new TrackEntity
                {
                    TrackId = ScribeIds.TrackIdOf(fileA.FileId, "bbb"),
                    MediaHash = "hashA",
                    SubPos = 1,
                    Language = "ENG",
                    Status = SubtitleStatus.Observed,
                    Created = DateTime.UtcNow,
                    LastSeen = DateTime.UtcNow,
                });
                db2.SaveNow();
                var trackA = db2.Tracks.FindById("hashA|1");
                Check("ST-21: Upsert behaelt die vorhandene TrackId bei abweichender Eingabe",
                    trackA != null && trackA.TrackId == firstId && trackA.Language == "ENG",
                    trackA == null ? "row missing" : $"id={trackA.TrackId}, lang={trackA.Language}");

                // 2) ReplaceMediaIdentity finds the target by (media hash, position), not by TrackId prefix.
                db2.Files.Upsert(new FileEntity { OsHash = "hashB", Created = DateTime.UtcNow, LastSeen = DateTime.UtcNow });
                db2.SaveNow();
                var fileB = db2.Files.FindById("hashB")!;
                db2.Tracks.Upsert(new TrackEntity
                {
                    TrackId = ScribeIds.TrackIdOf(fileB.FileId, "ccc"),
                    MediaHash = "hashB",
                    SubPos = 2,
                    Language = "FRA",
                    Status = SubtitleStatus.Observed,
                    Created = DateTime.UtcNow,
                    LastSeen = DateTime.UtcNow,
                });
                db2.SaveNow();
                db2.Files.Upsert(new FileEntity { OsHash = "hashC", Created = DateTime.UtcNow, LastSeen = DateTime.UtcNow });
                db2.SaveNow();
                // A stale target row already stands under the new hash but still carries the old file prefix.
                db2.Tracks.Upsert(new TrackEntity
                {
                    TrackId = ScribeIds.TrackIdOf(fileB.FileId, "ddd"),
                    MediaHash = "hashC",
                    SubPos = 2,
                    Language = "ESP",
                    Status = SubtitleStatus.Observed,
                    Created = DateTime.UtcNow,
                    LastSeen = DateTime.UtcNow,
                });
                db2.SaveNow();
                using (var registry = new ContentHashRegistry(db2, null, null))
                {
                    registry.ReplaceMediaIdentity("hashB", "hashC");
                    db2.SaveNow();
                }
                int tracksAtC2 = db2.Tracks.CountWhere(t => t.MediaHash == "hashC" && t.SubPos == 2);
                Check("ST-52: ReplaceMediaIdentity findet das Ziel ueber (Hash|Position)",
                    tracksAtC2 == 1, $"found {tracksAtC2} tracks for hashC|2");

                // 3) A failed SaveChanges must not poison the context.
                string poisonDir = Path.Combine(Path.GetTempPath(), "scribe-poison-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(poisonDir);
                try
                {
                    using var db3 = new ScribeDbContext(poisonDir, null);
                    db3.Context.Set<FileEntity>().Add(new FileEntity
                    {
                        FileId = "#dup01",
                        OsHash = "duphash",
                        Created = DateTime.UtcNow,
                        LastSeen = DateTime.UtcNow,
                    });
                    db3.Context.Set<FileEntity>().Add(new FileEntity
                    {
                        FileId = "#dup02",
                        OsHash = "duphash",
                        Created = DateTime.UtcNow,
                        LastSeen = DateTime.UtcNow,
                    });
                    bool failed = false;
                    try
                    {
                        db3.Context.SaveChanges();
                    }
                    catch (DbUpdateException)
                    {
                        failed = true;
                    }
                    Check("ST-21: doppelter Hash loest Schreibfehler aus", failed);

                    db3.Files.Upsert(new FileEntity { OsHash = "unique", Created = DateTime.UtcNow, LastSeen = DateTime.UtcNow });
                    db3.SaveNow();
                    var unique = db3.Files.FindById("unique");
                    Check("ST-21: Kontext ist nach Schreibfehler wieder speicherbar", unique != null);
                }
                finally
                {
                    try { Directory.Delete(poisonDir, true); } catch { }
                }
            }
            finally
            {
                try { Directory.Delete(keyDir, true); } catch { }
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        Console.WriteLine(fehler == 0 ? ">>> KONTEXT-GATE OK" : $">>> KONTEXT-GATE: {fehler} Fehler");
        return fehler == 0 ? 0 : 1;
    }
}
