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
using System.Linq;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.SubScribe.Pipeline;

/// <summary>
/// F-M1077: memory and time per section of one upload item.
/// <para>
/// WHY THIS EXISTS: on 16.12.2026 an upload with 19 entries ran to 1,004 MB of heap
/// (container limit 2,048 MB) — and nobody could say which section holds the memory.
/// The existing line (F-M598) named only the duration of the previous item. Four
/// marks per item — start, header, extraction, send — turn the guess into a
/// number; the lines go to the detail log and change no behaviour.
/// </para>
/// <para>
/// The row count comes from the change tracker of the shared context (the same number that
/// <c>GET /Plugins/SubdlSync/Memory</c> reports as <c>TrackedRows</c>), so that it becomes visible
/// whether the memory sits in database rows or in something else.
/// </para>
/// </summary>
internal static class PhaseProbe
{
    private static long _heap;
    private static long _alloc;
    private static long _takt;

    /// <summary>Starts the measurement of one item and names the state on entry.</summary>
    /// <param name="logger">The logger of the run.</param>
    /// <param name="index">Which item this is (1-based).</param>
    /// <param name="count">How many items the run has.</param>
    /// <param name="name">The name of the item.</param>
    public static void Start(Microsoft.Extensions.Logging.ILogger? logger, int index, int count, string name)
    {
        _heap = GC.GetTotalMemory(false);
        _alloc = GC.GetTotalAllocatedBytes(false);
        _takt = System.Diagnostics.Stopwatch.GetTimestamp();
        LogUtil.Detail(
            logger,
            "[Sub Scribe-Probe] item {Index}/{Count} {Name}: heap {Heap} MB, alloc {Alloc} MB total, tracked rows {Rows}",
            index,
            count,
            name,
            Megabyte(_heap),
            Megabyte(_alloc),
            Rows());
    }

    /// <summary>Bytes allocated since the start of the item — the number the code asked for.</summary>
    public static long AllocSinceItemStart => GC.GetTotalAllocatedBytes(false) - _alloc;

    /// <summary>Closes a section: duration, heap and the difference since the last mark.</summary>
    /// <param name="logger">The logger of the run.</param>
    /// <param name="phase">The name of the section.</param>
    public static void Mark(Microsoft.Extensions.Logging.ILogger? logger, string phase)
    {
        long heap = GC.GetTotalMemory(false);
        long alloc = GC.GetTotalAllocatedBytes(false);
        long jetzt = System.Diagnostics.Stopwatch.GetTimestamp();
        long ms = (long)((jetzt - _takt) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
        long deltaMb = Megabyte(heap - _heap);
        double allocMb = (alloc - _alloc) / 1048576.0;
        LogUtil.Detail(
            logger,
            "[Sub Scribe-Probe] {Phase}: {Ms} ms, heap {Heap} MB ({Delta:+0;-0;0} MB), allocated {Alloc:0.0} MB since the last mark, tracked rows {Rows}",
            phase,
            ms,
            Megabyte(heap),
            deltaMb,
            allocMb,
            Rows());
        _heap = heap;
        _alloc = alloc;
        _takt = jetzt;
    }

    private static long Megabyte(long bytes)
    {
        return bytes / (1024 * 1024);
    }

    private static int Rows()
    {
        Data.ScribeDbContext? db = Plugin.Instance?.SharedDbContext;
        if (db is null)
        {
            return -1;
        }

        var ctx = db.Context;
        lock (ctx.Gate)
        {
            return ctx.ChangeTracker.Entries().Count();
        }
    }
}
