// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using Jellyfin.Plugin.SubScribe.Data;
using Jellyfin.Plugin.SubScribe.Registry;

namespace WorkerRunsRun;

/// <summary>
/// CF-18: the worker row must land in the FILE, not only in the context.
/// Finding 13.12.2026: the upload run finished at 15:02, but the row still said "run",
/// and the next start wrote "failed — process ended mid-run" over it. Cause: Start and
/// Finish only called Upsert, without writing — the same error class as with the statistics.
/// </summary>
public static class Program
{
    private static int errorText;

    private static void Check(string was, bool ok, string detail = "")
    {
        if (!ok)
        {
            errorText++;
            Console.WriteLine($"[FAIL] {was} — {detail}");
        }
        else
        {
            Console.WriteLine($"[PASS] {was}");
        }
    }

    public static int Main()
    {
        var dir = Path.Combine(Path.GetTempPath(), "scribe-worker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // IMPORTANT: the session stays OPEN. In operation the context is long-lived — whoever only saves on
            // Dispose misses the bug only in the test. Exactly like the row stayed on prod
            // from 15:02 to 15:36 on "run".
            using (var db = new ScribeDbContext(dir, null))
            {
                var registry = new WorkerRunRegistry(db, null);
                registry.Start("SubdlSyncUploadTask", "Upload", "running");
                var startBefore = db.WorkerRuns.FindById("SubdlSyncUploadTask")?.Started;

                // CF-18: progress writes INTO the running row and leaves start/end alone.
                registry.NoteProgress("SubdlSyncUploadTask", "scanning 750 of 2649");
                using (var between = new ScribeDbContext(dir, null))
                {
                    var laufend = between.WorkerRuns.FindById("SubdlSyncUploadTask");
                    Check("CF-18: progress stands in the running row",
                        laufend != null && string.Equals(laufend.Detail, "scanning 750 of 2649", StringComparison.Ordinal),
                        "detail: " + (laufend?.Detail ?? "no row"));
                    Check("CF-18: progress leaves the start timestamp untouched",
                        laufend?.Started == startBefore,
                        "before " + startBefore?.ToString("O") + ", after " + laufend?.Started?.ToString("O"));
                }

                registry.Finish("SubdlSyncUploadTask", "Upload", WorkerRunRegistry.Outcome.Ok, "2 upload queued");

                // SECOND session on the same file, while the first one is still open.
                using var db2 = new ScribeDbContext(dir, null);
                var lineItem = db2.WorkerRuns.FindById("SubdlSyncUploadTask");
                Check("CF-18: the running state stands in the file entry",
                    lineItem != null && string.Equals(lineItem.Outcome, WorkerRunRegistry.Outcome.Ok, StringComparison.Ordinal),
                    "read: " + (lineItem?.Outcome ?? "no row"));
                // Progress must NOT revive a completed row.
                registry.NoteProgress("SubdlSyncUploadTask", "scanning 1000 of 2649");
                var afterwards = db2.WorkerRuns.FindById("SubdlSyncUploadTask");
                Check("CF-18: progress does not revive a completed row",
                    afterwards != null
                    && string.Equals(afterwards.Outcome, WorkerRunRegistry.Outcome.Ok, StringComparison.Ordinal)
                    && string.Equals(afterwards.Detail, "2 upload queued", StringComparison.Ordinal),
                    "Outcome " + (afterwards?.Outcome ?? "-") + ", Detail " + (afterwards?.Detail ?? "-"));

                Check("CF-18: the end timestamp stands in the file entry",
                    lineItem?.Ended != null, "Ended: " + (lineItem?.Ended?.ToString("O") ?? "empty"));
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        Console.WriteLine(errorText == 0 ? ">>> WORKER ROWS OK" : $">>> WORKER ROWS: {errorText} errors");
        return errorText == 0 ? 0 : 1;
    }
}
