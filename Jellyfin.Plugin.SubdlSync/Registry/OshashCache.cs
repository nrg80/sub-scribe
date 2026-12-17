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
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Jellyfin.Plugin.SubScribe.Data;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.SubScribe.Pipeline;

namespace Jellyfin.Plugin.SubScribe.Registry;

/// <summary>
/// Central OSHash cache backed by the plugin's data store (F-M88c, F-M119).
/// </summary>
/// F-M61b: keyed by file path; a lookup validates size AND mtime and treats a mismatch as a miss,
/// so a replaced file is re-hashed automatically.
public sealed class OshashCache
{
    private readonly ScribeDbContext _db;
    private readonly Microsoft.Extensions.Logging.ILogger? _logger;

    private static StringComparer PathComparer { get; } =
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static StringComparison PathComparison { get; } =
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    public OshashCache(ScribeDbContext db, Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        _db = db;
        _logger = logger;
    }

    /// <summary>F-M411: paths whose cache hit has already been logged in this process.</summary>
    private static readonly HashSet<string> LoggedHits = new(StringComparer.Ordinal);

    public string? Lookup(string mediaPath, long size, long mtimeUnix, TimeSpan revalidateEvery, out DateTime validatedUtc)
    {
        validatedUtc = DateTime.MinValue;
        var e = _db.Oshashes.FindByIdDetached(mediaPath); // F-M1062: Leser, kein Schreibpfad
        if (e == null || e.Size != size || e.MtimeUnix != mtimeUnix)
        {
            LogUtil.Detail(_logger, "[Sub Scribe-DB] oshash lookup miss {Path}", mediaPath);
            return null;
        }

        validatedUtc = e.Updated;
        if (revalidateEvery != TimeSpan.Zero && e.Updated < DateTime.UtcNow - revalidateEvery)
        {
            LogUtil.Detail(_logger, "[Sub Scribe-DB] oshash lookup expired {Path}", mediaPath);
            return null;
        }

        // F-M411 (operator order 02.11.2026): one line per file, not one per stream. A single
        // episode was logged 215 times in one cycle — the run looked like it was doing nothing but
        // looking things up.
        bool firstHit;
        lock (LoggedHits)
        {
            // F-M967: der Satz wuchs mit jeder Datei des Prozesses; ueber 20.000 beginnt er neu.
            if (LoggedHits.Count >= 20000)
            {
                LoggedHits.Clear();
            }

            firstHit = LoggedHits.Add(mediaPath);
        }

        if (firstHit)
        {
            LogUtil.Detail(_logger, "[Sub Scribe-DB] oshash lookup hit {Path}", mediaPath);
        }

        return e.Hash;
    }

    public IReadOnlyList<(string Path, long Size, long MtimeUnix, long ValidatedUnix)> Snapshot()
    {
        // F-M1059: eine Auskunft, keine 1.695 Objekte im Kontext.
        return _db.Oshashes
            .Project(e => new { e.Id, e.Size, e.MtimeUnix, e.Updated })
            .Select(e => (e.Id, e.Size, e.MtimeUnix, (long)(e.Updated - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds))
            .ToList();
    }

    public void Store(string mediaPath, string hash, long size, long mtimeUnix)
    {
        var zeile = new OshashEntity
        {
            Id = mediaPath,
            Hash = hash,
            Size = size,
            MtimeUnix = mtimeUnix,
            Updated = DateTime.UtcNow
        };
        _db.Oshashes.Upsert(zeile);

        // F-M1071: der Seeder schreibt JE DATEI eine Hash-Zeile und braucht sie danach nicht mehr.
        // Ohne diesen Haken standen nach einem Scan alle Hash-Zeilen im Kontext.
        _db.Oshashes.ForgetAfterSave(zeile);
        LogUtil.Detail(_logger, "[Sub Scribe-DB] oshash store {Path} {Hash}", mediaPath, hash);
    }





    public void Remove(string mediaPath)
    {
        _db.Oshashes.Delete(mediaPath);
        LogUtil.Detail(_logger, "[Sub Scribe-DB] oshash remove {Path}", mediaPath);
    }

    public int PruneStalePaths(IReadOnlyList<string> libraryRoots)
    {
        if (libraryRoots == null || libraryRoots.Count == 0)
        {
            // F-M1037: der Aufraeumer sagte bisher nur ueber seine Rueckgabe, was er tat — und der
            // Aufrufer schreibt diese Zahl in eine Zeile, die man uebersieht. Jetzt steht im Debug-Log,
            // warum NICHTS geschah: ohne Wurzel gaebe es nichts zu pruefen, und ein stiller Nullwert
            // sieht aus wie ein leerer Cache (Betreiber 14.12.2026: "Wieso ist der oshash cache leer?").
            LogUtil.Detail(_logger, "[Sub Scribe-DB] oshash prune skipped — no library root to verify against");
            return 0;
        }

        foreach (var root in libraryRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                LogUtil.Detail(_logger, "[Sub Scribe-DB] oshash prune skipped — root {Root} is not readable", root);
                return 0;
            }

            try
            {
                using var e = Directory.EnumerateFileSystemEntries(root).GetEnumerator();
                e.MoveNext();
            }
            catch (Exception ex)
            {
                LogUtil.Detail(_logger, "[Sub Scribe-DB] oshash prune skipped — root {Root} did not list ({Reason})", root, ex.Message);
                return 0;
            }
        }

        // F-M1060: erst die Kennungen als Auskunft, dann die Pruefung auf der Platte.
        var dead = _db.Oshashes.Project(e => e.Id)
            .Where(id => !File.Exists(id))
            .ToList();

        foreach (var p in dead)
        {
            _db.Oshashes.Delete(p);
        }

        // F-M1037: eine Zahl, an der man den Bestand ablesen kann — vorher stand nirgends, wie viele
        // Saetze der Cache haelt, also war "der Cache ist leer" nicht widerlegbar.
        LogUtil.Detail(
            _logger,
            "[Sub Scribe-DB] oshash prune — {Dead} stale row(s) removed, {Kept} kept, {Roots} root(s) verified",
            dead.Count, _db.Oshashes.CountWhere(_ => true), libraryRoots.Count);
        return dead.Count;
    }

    /// <summary>
    /// Derive the distinct roots a set of stored paths lives under — "/media/films/..." -> "/media/films".
    /// <para>
    /// Shared by the refresh's two file-side sweeps (the OSHash cache and the media rows) so they cannot
    /// disagree about whether a volume is present. A fail-safe that guards one and not the other would
    /// let a dead mount be refused by the cache sweep and accepted by the media sweep in the SAME run.
    /// </para>
    /// </summary>
    /// <param name="paths">Stored paths.</param>
    /// <returns>Distinct roots.</returns>
    public static List<string> RootsFromPaths(IEnumerable<string> paths)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            // two levels below filesystem root: "/media/films/..." → "/media/films"
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                roots.Add("/" + string.Join('/', parts[0], parts[1]));
            }
            else if (parts.Length == 1)
            {
                roots.Add("/" + parts[0]);
            }
        }

        return roots.ToList();
    }

    public IReadOnlyList<string> GetAllPaths()
    {
        return _db.Oshashes.Project(e => e.Id).ToList(); // F-M1059: nur die Kennungen
    }

    public void Flush()
    {
        // The store writes at the point of the write — nothing to do.
    }
}

