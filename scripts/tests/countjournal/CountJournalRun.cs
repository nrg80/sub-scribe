// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using Jellyfin.Plugin.SubScribe.Data;
using Jellyfin.Plugin.SubScribe.Pipeline;

namespace CountJournalRun;

/// <summary>
/// CF-16: the counter journal checked on the REAL store, not the source code.
/// The second opinion named exactly this gap: text checks cannot show that a
/// repeated operation counts once, that adoption of the old state does not double and that
/// a reset really empties.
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
        var dir = Path.Combine(Path.GetTempPath(), "scribe-count-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var db = new ScribeDbContext(dir, null);

            StatisticsLedger.RecordAll(db, "op1", new[] { ("Uploaded", 2L), ("UploadedSubs", 2L) });
            Check("CF-16: one operation lands in the journal",
                StatisticsLedger.Sum(db, "Uploaded") == 2 && StatisticsLedger.Sum(db, "UploadedSubs") == 2,
                $"Uploaded {StatisticsLedger.Sum(db, "Uploaded")}, UploadedSubs {StatisticsLedger.Sum(db, "UploadedSubs")}");

            StatisticsLedger.RecordAll(db, "op1", new[] { ("Uploaded", 2L), ("UploadedSubs", 2L) });
            Check("CF-16: a repeated operation does not count double",
                StatisticsLedger.Sum(db, "Uploaded") == 2,
                "Uploaded stands at " + StatisticsLedger.Sum(db, "Uploaded"));

            StatisticsLedger.RecordAll(db, "op2", new[] { ("Uploaded", 1L) });
            Check("CF-16: a new operation adds to it",
                StatisticsLedger.Sum(db, "Uploaded") == 3,
                "Uploaded stands at " + StatisticsLedger.Sum(db, "Uploaded"));


        // Create the row completely: status_stats has NOT NULL columns without default, a
        // partial INSERT is silently dropped by SQLite (INSERT OR IGNORE) — exactly that was visible in the test run
        // to see. Therefore all columns are taken from the table itself.
        var columns = new System.Collections.Generic.List<string>();
        var valueList = new System.Collections.Generic.List<string>();
        foreach (var name in db.ExecuteStringList("SELECT name AS Value FROM pragma_table_info('status_stats');"))
        {
            columns.Add(name);
            valueList.Add(name switch
            {
                "Id" => "'status'",
                // ExecuteSql formats the statement — curly braces must be doubled.
                "RejectedReasons" => "'{{}}'",
                _ => name is "SinceUtc" or "Updated" ? "'" + DateTime.UtcNow.ToString("O") + "'" : "0"
            });
        }

        db.ExecuteSql("INSERT INTO status_stats (" + string.Join(", ", columns) + ") VALUES (" + string.Join(", ", valueList) + ");");
        db.ExecuteSql("UPDATE status_stats SET Uploaded = 7, UploadedSubs = 5 WHERE Id = 'status';");
        StatisticsLedger.EnsureBaseline(db);
            StatisticsLedger.EnsureBaseline(db);
                Check("CF-16: the old state is adopted exactly once",
                StatisticsLedger.Sum(db, "Uploaded") == 3 + 7 && StatisticsLedger.Sum(db, "UploadedSubs") == 2 + 5,
                $"Uploaded {StatisticsLedger.Sum(db, "Uploaded")} (expected 10), UploadedSubs {StatisticsLedger.Sum(db, "UploadedSubs")} (expected 7)");

            // CF-16 (Finding 13.12.2026, 18:34): two runs in the SAME cycle. Previously both carried
            // the same identifier ("cycle-<start>"), the second set fell away silently.
            StatisticsLedger.Record(db, "cycle-2026-12-13T18:31:00Z|1", "Uploaded", 40);
            StatisticsLedger.Record(db, "cycle-2026-12-13T18:31:00Z|2", "Uploaded", 28);
            Check("CF-16: two runs of the same cycle both count",
                StatisticsLedger.Sum(db, "Uploaded") == 3 + 7 + 40 + 28,
                "sum " + StatisticsLedger.Sum(db, "Uploaded") + " (expected " + (3 + 7 + 40 + 28) + ")");

            StatisticsLedger.Record(db, "cycle-2026-12-13T18:31:00Z|2", "Uploaded", 28);
            Check("CF-16: the same run reported twice counts once",
                StatisticsLedger.Sum(db, "Uploaded") == 3 + 7 + 40 + 28,
                "sum " + StatisticsLedger.Sum(db, "Uploaded") + " after the repetition");

            // TM-27 (operator order 01.01.2027): the new IdsCorrected counter behaves like the others:
            // it books once per operation, ignores repetition, and clears with the journal.
            StatisticsLedger.Record(db, "op3", "IdsCorrected", 5);
            Check("TM-27: IdsCorrected books into the journal",
                StatisticsLedger.Sum(db, "IdsCorrected") == 5,
                "IdsCorrected stands at " + StatisticsLedger.Sum(db, "IdsCorrected"));

            StatisticsLedger.Record(db, "op3", "IdsCorrected", 5);
            Check("TM-27: repeated IdsCorrected booking does not count double",
                StatisticsLedger.Sum(db, "IdsCorrected") == 5,
                "IdsCorrected stands at " + StatisticsLedger.Sum(db, "IdsCorrected") + " after repetition");

            StatisticsLedger.Record(db, "op4", "IdsCorrected", 3);
            Check("TM-27: a new IdsCorrected operation adds to the sum",
                StatisticsLedger.Sum(db, "IdsCorrected") == 8,
                "IdsCorrected stands at " + StatisticsLedger.Sum(db, "IdsCorrected"));

            StatisticsLedger.Clear(db);
            Check("CF-16/TM-27: a reset empties the journal including IdsCorrected",
                StatisticsLedger.Sum(db, "Uploaded") == 0
                && StatisticsLedger.Sum(db, "UploadedSubs") == 0
                && StatisticsLedger.Sum(db, "IdsCorrected") == 0,
                "after the reset Uploaded stands at " + StatisticsLedger.Sum(db, "Uploaded"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        Console.WriteLine(errorText == 0 ? ">>> COUNTER JOURNAL OK" : $">>> COUNTER JOURNAL: {errorText} errors");
        return errorText == 0 ? 0 : 1;
    }
}
