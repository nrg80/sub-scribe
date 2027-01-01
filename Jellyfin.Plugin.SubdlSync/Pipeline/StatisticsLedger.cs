// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using Jellyfin.Plugin.SubScribe.Data;

namespace Jellyfin.Plugin.SubScribe.Pipeline;

/// <summary>
/// CF-16: the counter is a journal, not a maintained number.
/// <para>
/// Every counted event is a row in <c>count_event</c>. The sum of a column is the answer — there is
/// no second copy any more that would have to be advanced, cross-checked or repaired.
/// The key <c>&lt;operation&gt;|&lt;column&gt;</c> makes sure that a run reporting its numbers twice
/// counts exactly once.
/// </para>
/// <para>
/// What was counted before the journal lives in it as a <c>baseline</c> row: taken over from the old
/// summary row once on the first read, unchanged afterwards. That keeps the history intact without
/// anyone having to maintain it.
/// </para>
/// </summary>
public static class StatisticsLedger
{
    /// <summary>The columns held in the journal.</summary>
    public static readonly string[] Columns =
    {
        "Uploaded", "UploadedSubs", "SeasonPacksUploaded", "SeasonPackSubsUploaded",
        "Downloaded", "DownloadedSubs", "SeasonPacksDownloaded", "SeasonPackSubs",
        "RejectedDownload", "RejectedUpload", "FittedToAudio", "FittedToSubtitle",
        "LanguageCodesAllocated", "BrokenReported", "IdsCorrected"
    };

    private const string BaselineScope = "baseline";

    /// <summary>
    /// Books a delta. <paramref name="operationId"/> is the key of the OPERATION: when the same
    /// operation reports the same column again, the primary key creates no second row.
    /// </summary>
    /// <param name="db">The store.</param>
    /// <param name="operationId">Key of the operation.</param>
    /// <param name="column">Column of the statistics.</param>
    /// <param name="units">Delta.</param>
    /// <returns>True when the booking was new.</returns>
    public static bool Record(ScribeDbContext db, string operationId, string column, long units)
    {
        if (db == null || string.IsNullOrWhiteSpace(operationId) || units == 0
            || Array.IndexOf(Columns, column) < 0)
        {
            return false;
        }

        return db.ExecuteSql(
            "INSERT OR IGNORE INTO count_event (Id, Kind, Units, CreatedAt) VALUES ({0}, {1}, {2}, {3});",
            operationId + "|" + column,
            column,
            units,
            DateTime.UtcNow) > 0;
    }

    /// <summary>
    /// Books ALL deltas of one operation in a single transaction. Without that, a crash in the middle of
    /// the operation could book half of them and lose the other half (second-opinion objection to CF-16).
    /// </summary>
    /// <param name="db">The store.</param>
    /// <param name="operationId">Key of the operation.</param>
    /// <param name="deltas">Column and delta per entry.</param>
    /// <returns>True when at least one delta was booked as new.</returns>
    public static bool RecordAll(ScribeDbContext db, string operationId, IEnumerable<(string column, long DeltaValue)> deltas)
    {
        if (db == null || string.IsNullOrWhiteSpace(operationId))
        {
            return false;
        }

        var steps = new List<(string Sql, object?[] Args)>();
        foreach (var (column, value) in deltas)
        {
            if (value != 0 && Array.IndexOf(Columns, column) >= 0)
            {
                steps.Add((
                    "INSERT OR IGNORE INTO count_event (Id, Kind, Units, CreatedAt) VALUES ({0}, {1}, {2}, {3});",
                    new object?[] { operationId + "|" + column, column, value, DateTime.UtcNow }));
            }
        }

        if (steps.Count == 0)
        {
            return false;
        }

        var results = db.ExecuteSqlAtomically(steps.ToArray());
        var etwas = false;
        foreach (var affected in results)
        {
            etwas |= affected > 0;
        }

        return etwas;
    }

    /// <summary>True when the journal knows any events at all.</summary>
    /// <param name="db">The store.</param>
    /// <returns>True with at least one booked event.</returns>
    public static bool HasEvents(ScribeDbContext db)
        => db.ExecuteScalar("SELECT COUNT(*) AS Value FROM count_event;") > 0;

    /// <summary>The sum of one column — events plus the one-time takeover of the old state.</summary>
    /// <param name="db">The store.</param>
    /// <param name="column">Column of the statistics.</param>
    /// <returns>Sum.</returns>
    public static long Sum(ScribeDbContext db, string column)
        => db.ExecuteScalar(
            "SELECT IFNULL(SUM(Units), 0) AS Value FROM count_event WHERE Kind = {0} OR Id = {1};",
            column,
            BaselineScope + "|" + column);

    /// <summary>
    /// Takes the state of the old summary row into the journal ONCE. Without that, every number that was
    /// produced before the journal would have been gone at the switch. Runs only while no baseline
    /// exists — a second call changes nothing.
    /// </summary>
    /// <param name="db">The store.</param>
    /// <returns>True when the baseline was created in this call.</returns>
    public static bool EnsureBaseline(ScribeDbContext db)
    {
        if (db == null)
        {
            return false;
        }

        // CF-16: read the old state DIRECTLY from the file. The route through the row cache returned
        // nothing in the probe run (ReadFresh did not see the row that had just been written), and a
        // takeover depending on it would lose the whole history at the switch.
        bool etwas = false;
        foreach (var column in Columns)
        {
            long previous = db.ExecuteScalar(
                "SELECT IFNULL(" + column + ", 0) AS Value FROM status_stats WHERE Id = 'status';");
            if (previous == 0)
            {
                continue;
            }

            // Each column idempotent on its own: an abort in the middle of the takeover does not exclude the
            // remaining columns (second-opinion objection: "partial migration is sticky").
            etwas |= db.ExecuteSql(
                "INSERT OR IGNORE INTO count_event (Id, Kind, Units, CreatedAt) VALUES ({0}, 'baseline', {1}, {2});",
                BaselineScope + "|" + column,
                previous,
                DateTime.UtcNow) > 0;
        }

        return etwas;
    }

    /// <summary>Deletes the journal (the reset of the statistics).</summary>
    /// <param name="db">The store.</param>
    /// <returns>Number of deleted rows.</returns>
    public static int Clear(ScribeDbContext db)
        => db.ExecuteSql("DELETE FROM count_event;");
}
