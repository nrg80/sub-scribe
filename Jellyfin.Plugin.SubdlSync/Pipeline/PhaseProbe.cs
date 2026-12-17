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
/// F-M1077: Speicher und Zeit je Abschnitt eines Upload-Gegenstands.
/// <para>
/// WARUM ES DAS GIBT: am 16.12.2026 lief ein Upload mit 19 Eintraegen auf 1.004 MB Heap
/// (Container-Limit 2.048 MB) — und niemand konnte sagen, welcher Abschnitt den Speicher
/// haelt. Die vorhandene Zeile (F-M598) nannte nur die Dauer des vorigen Gegenstands. Vier
/// Marken je Gegenstand — Start, Kopf, Extraktion, Versand — machen aus der Vermutung eine
/// Zahl; die Zeilen stehen im Detail-Log und aendern kein Verhalten.
/// </para>
/// <para>
/// Die Zeilenzahl kommt aus dem Change-Tracker des geteilten Kontexts (dieselbe Zahl, die
/// <c>GET /Plugins/SubdlSync/Memory</c> als <c>TrackedRows</c> meldet), damit sichtbar wird,
/// ob der Speicher in Datenbankzeilen oder in etwas anderem steckt.
/// </para>
/// </summary>
internal static class PhaseProbe
{
    private static long _heap;
    private static long _alloc;
    private static long _takt;

    /// <summary>Beginnt die Messung eines Gegenstands und nennt den Stand beim Betreten.</summary>
    /// <param name="logger">Der Logger des Laufs.</param>
    /// <param name="index">Der wievielte Gegenstand (1-basiert).</param>
    /// <param name="count">Wie viele Gegenstaende der Lauf hat.</param>
    /// <param name="name">Der Name des Gegenstands.</param>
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

    /// <summary>Seit Beginn des Gegenstands zugeteilte Bytes — die Zahl, die der Code angefordert hat.</summary>
    public static long AllocSinceItemStart => GC.GetTotalAllocatedBytes(false) - _alloc;

    /// <summary>Schliesst einen Abschnitt ab: Dauer, Heap und Differenz seit der letzten Marke.</summary>
    /// <param name="logger">Der Logger des Laufs.</param>
    /// <param name="phase">Der Name des Abschnitts.</param>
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
