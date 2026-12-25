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
using System.Diagnostics;
using System.Threading;

namespace Jellyfin.Plugin.SubScribe.Data;

/// <summary>
/// F-M1172 (operator order 25.12.2026: "measurement lines for seeder up and download, debug level in
/// the plugin"): what the store does during a scan, as numbers.
/// <para>
/// WHY THIS EXISTS: the scan phases were split ("sources 464 s") but nobody could say whether that
/// time sat in the database, in the marks, in a full table read or in the file hash. An index was
/// built on a guess and the guess was wrong — the run got faster, but not nearly as fast as the
/// arithmetic promised. Guessing a second time costs another release; counting costs one line.
/// </para>
/// <para>
/// The counters are process-wide and cheap (a timestamp pair per call). A scan takes a snapshot
/// before and after itself and prints the difference, so parallel work from other runs only adds
/// noise, never a wrong attribution.
/// </para>
/// </summary>
public static class StoreProbe
{
    private static long _markReads;
    private static long _markMs;
    private static long _markHits;
    private static long _rowLoads;
    private static long _rowRows;
    private static long _rowMs;
    private static long _findCalls;
    private static long _findRows;
    private static long _findMs;
    private static long _projectCalls;
    private static long _projectRows;
    private static long _projectMs;

    /// <summary>The counters at one moment, taken with <see cref="Take"/>.</summary>
    /// <param name="MarkReads">Mark reads (<c>SourceStore.MarkOf</c>).</param>
    /// <param name="MarkMs">Time spent inside those reads.</param>
    /// <param name="MarkHits">Mark answers served from the item window.</param>
    /// <param name="RowLoads">Full table loads that the row cache had to perform.</param>
    /// <param name="RowRows">Rows the loads brought in.</param>
    /// <param name="RowMs">Time spent loading them.</param>
    /// <param name="FindCalls">In-memory finds (<c>ScribeSet.Find</c>).</param>
    /// <param name="FindRows">Rows those finds returned.</param>
    /// <param name="FindMs">Time spent in them.</param>
    /// <param name="ProjectCalls">Projection queries that went to the database.</param>
    /// <param name="ProjectRows">Rows they returned.</param>
    /// <param name="ProjectMs">Time spent in them.</param>
    public readonly record struct Snapshot(
        long MarkReads,
        long MarkMs,
        long MarkHits,
        long RowLoads,
        long RowRows,
        long RowMs,
        long FindCalls,
        long FindRows,
        long FindMs,
        long ProjectCalls,
        long ProjectRows,
        long ProjectMs)
    {
        /// <summary>The work between two snapshots.</summary>
        /// <param name="start">The earlier snapshot.</param>
        /// <returns>The difference.</returns>
        public Snapshot Minus(Snapshot start) => new(
            MarkReads - start.MarkReads,
            MarkMs - start.MarkMs,
            MarkHits - start.MarkHits,
            RowLoads - start.RowLoads,
            RowRows - start.RowRows,
            RowMs - start.RowMs,
            FindCalls - start.FindCalls,
            FindRows - start.FindRows,
            FindMs - start.FindMs,
            ProjectCalls - start.ProjectCalls,
            ProjectRows - start.ProjectRows,
            ProjectMs - start.ProjectMs);
    }

    /// <summary>The current counters.</summary>
    /// <returns>The snapshot.</returns>
    public static Snapshot Take() => new(
        Interlocked.Read(ref _markReads),
        Interlocked.Read(ref _markMs),
        Interlocked.Read(ref _markHits),
        Interlocked.Read(ref _rowLoads),
        Interlocked.Read(ref _rowRows),
        Interlocked.Read(ref _rowMs),
        Interlocked.Read(ref _findCalls),
        Interlocked.Read(ref _findRows),
        Interlocked.Read(ref _findMs),
        Interlocked.Read(ref _projectCalls),
        Interlocked.Read(ref _projectRows),
        Interlocked.Read(ref _projectMs));

    /// <summary>Starts the clock for one call.</summary>
    /// <returns>The start timestamp.</returns>
    public static long Start() => Stopwatch.GetTimestamp();

    /// <summary>The milliseconds since <see cref="Start"/>.</summary>
    /// <param name="start">The start timestamp.</param>
    /// <returns>The elapsed milliseconds.</returns>
    public static long Stop(long start) => (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;

    /// <summary>One mark read.</summary>
    /// <param name="ms">Its duration.</param>
    public static void MarkRead(long ms)
    {
        Interlocked.Increment(ref _markReads);
        Interlocked.Add(ref _markMs, ms);
    }

    /// <summary>F-M1173: one mark answer taken from the item window, without a query.</summary>
    public static void MarkHit() => Interlocked.Increment(ref _markHits);

    /// <summary>One full table load.</summary>
    /// <param name="ms">Its duration.</param>
    /// <param name="rows">The rows it brought in.</param>
    public static void RowLoad(long ms, int rows)
    {
        Interlocked.Increment(ref _rowLoads);
        Interlocked.Add(ref _rowRows, rows);
        Interlocked.Add(ref _rowMs, ms);
    }

    /// <summary>One in-memory find.</summary>
    /// <param name="ms">Its duration.</param>
    /// <param name="rows">The rows it returned.</param>
    public static void FindCall(long ms, int rows)
    {
        Interlocked.Increment(ref _findCalls);
        Interlocked.Add(ref _findRows, rows);
        Interlocked.Add(ref _findMs, ms);
    }

    /// <summary>One projection query.</summary>
    /// <param name="ms">Its duration.</param>
    /// <param name="rows">The rows it returned.</param>
    public static void ProjectCall(long ms, int rows)
    {
        Interlocked.Increment(ref _projectCalls);
        Interlocked.Add(ref _projectRows, rows);
        Interlocked.Add(ref _projectMs, ms);
    }
}
