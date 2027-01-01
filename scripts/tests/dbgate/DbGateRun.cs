// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// CF-06: two threads on ONE context. One writes the way the registries do —
// db.SaveChanges() without gate —, the other reads the statistics row the way /Stats does.
// Before the fix the reader threw "A second operation was started on this context instance"; now
// the measurement must show zero exceptions.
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
        var dir = Path.Combine(Path.GetTempPath(), "scribe-dbgate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var exceptions = new List<string>();
        try
        {
            using var db = new ScribeDbContext(dir, null);
            var ctx = db.Context;   // the same context the registries use directly
            db.StatusStats.Upsert(new StatusStatsEntity { Id = "status", Downloaded = 1 });
            db.SaveNow();

            // Enough rows so SaveChanges takes a measurable time: only then can writing and
            // reading overlap at all. A single record was too fast — the control
            // without gate therefore stayed green, so the test proved nothing.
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

            // Fetch the rows ONCE before the threads: after that the writer only touches the
            // tracked instances. Otherwise the test measures an ungated QUERY, not the
            // writing — and that was not the cause.
            var allRows = ctx.Set<PackSeasonEntity>().ToList();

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
                            lock (exceptions) exceptions.Add("ReadFresh returned null");
                        }
                    }
                    catch (Exception ex)
                    {
                        lock (exceptions) exceptions.Add("reader: " + ex.GetType().Name + ": " + ex.Message);
                    }
                }
            });

            var writerStub = new Thread(() =>
            {
                start.Wait();
                for (int i = 0; i < Runden; i++)
                {
                    try
                    {
                        // Exactly the registry path: a long write without its own gate.
                        foreach (var r in allRows)
                        {
                            r.Reason = "run-" + i;
                        }

                        ctx.SaveChanges();
                    }
                    catch (Exception ex)
                    {
                        lock (exceptions) exceptions.Add("writer: " + ex.GetType().Name + ": " + ex.Message);
                    }
                }
            });

            leser.Start();
            writerStub.Start();
            start.Set();
            leser.Join(TimeSpan.FromSeconds(120));
            writerStub.Join(TimeSpan.FromSeconds(120));

            // DETERMINISTIC part: if a thread holds the gate, a write MUST wait.
            // That is the real promise — the stress test above can miss timing-wise.
            var gehalten = new ManualResetEventSlim();
            var freigeben = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                lock (ctx.Gate)
                {
                    gehalten.Set();
                    freigeben.Wait(TimeSpan.FromSeconds(5));
                }
            });
            holder.Start();
            gehalten.Wait(TimeSpan.FromSeconds(5));
            // Without pending changes SaveChanges returns immediately — the lock would then not be measurable.
            allRows[0].Reason = "blocking-" + Guid.NewGuid().ToString("N");
            long waitTime;
            var clockWatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                ctx.SaveChanges();
                waitTime = clockWatch.ElapsedMilliseconds;
                Check("CF-06: a write operation waits as long as another holds the gate",
                    waitTime >= 150, "only " + waitTime + " ms — the gate does not catch");
            }
            catch (Exception ex)
            {
                Check("CF-06: a write operation waits as long as another holds the gate", false, ex.GetType().Name);
            }
            finally
            {
                freigeben.Set();
                holder.Join(TimeSpan.FromSeconds(5));
            }

            Check($"CF-06: {Runden} long writes and 600 reads without exception",
                exceptions.Count == 0,
                exceptions.Count == 0 ? "" : exceptions.Count + "x, first: " + exceptions[0]);

            // ---- ST-21 / ST-52: EF key immutability and identity migration -----------------------
            Console.WriteLine("EF key poisoning: guard tests");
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
                Check("ST-21: Upsert keeps the existing TrackId with deviating input",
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
                Check("ST-52: ReplaceMediaIdentity finds the target via (Hash|Position)",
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
                    Check("ST-21: duplicate hash triggers write error", failed);

                    db3.Files.Upsert(new FileEntity { OsHash = "unique", Created = DateTime.UtcNow, LastSeen = DateTime.UtcNow });
                    db3.SaveNow();
                    var unique = db3.Files.FindById("unique");
                    Check("ST-21: context is storable again after write error", unique != null);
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

        Console.WriteLine(errorText == 0 ? ">>> CONTEXT GATE OK" : $">>> CONTEXT GATE: {errorText} errors");
        return errorText == 0 ? 0 : 1;
    }
}
