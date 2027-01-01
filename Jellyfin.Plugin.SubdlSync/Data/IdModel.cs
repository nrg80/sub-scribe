// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version.
//
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Data;

/// <summary>
/// ST-21/ST-19/ST-36: the one-time takeover of the legacy inventory into the identifier model and the
/// source tables (schema 24) — in ONE transaction, after ONE backup.
/// <para>
/// WHAT HAPPENS HERE: <c>media</c> → <c>file</c>, <c>embeds</c> → <c>track</c>, <c>sidecars</c> →
/// <c>sidecar</c>, <c>packs</c> → <c>pack</c>. Every row gets its random, immutable identifier
/// (<see cref="ScribeIds"/>), every track and every sidecar its number from ONE number circle per
/// file, every track the pack of its language and variant (ST-20) and all four levels their stable
/// display string (ST-21). Then the source verdicts and identifiers move out of <c>source_matrix</c>,
/// <c>rejected_candidates</c> and the column <c>OriginId</c> into <c>upload</c>/<c>reference</c>/
/// <c>badapple</c> (ST-19), and the legacy tables and legacy columns fall — in the SAME transaction.
/// </para>
/// <para>
/// TWO WAYS, ONE GOAL: a file from schema 17 has the four legacy tables and the wide
/// source columns; one from schema 22 has the four tables but still the matrix, the discarded
/// candidates, <c>file.PackId</c>, a wrongly assigned <c>track.PackId</c> and <c>OriginId</c>.
/// Both ways end at schema 23, and both steps hang on the INVENTORY, not on the marker: what is already
/// there is not created anew, what is missing is caught up.
/// </para>
/// <para>
/// WHEN IT RUNS: when the file exists, is a store (<c>meta</c> present) and something from an older
/// state still stands in it — one of the four legacy tables, <c>source_matrix</c>,
/// <c>rejected_candidates</c>, the column <c>file.PackId</c>, <c>track.OriginId</c>/<c>sidecar.OriginId</c>,
/// a missing <c>Display</c> or a <c>badapple</c> without <c>Member</c> (ST-36). An aborted run
/// rolls back and is caught up on the next start; a taken-over file does nothing (idempotent).
/// </para>
/// <para>
/// WHY SQL AND NOT THE MODEL: the run works on a file that has an OLDER schema. Every
/// column is asked first (<c>PRAGMA table_info</c>) and read only when it is there; everything else is
/// <c>NULL</c>. A run that used the model would fail at every missing column.
/// </para>
/// </summary>
public static class IdModel
{
    /// <summary>What the takeover run did — the numbers by which it can be checked.</summary>
    /// <param name="Ran">True when the tables were filled by this call.</param>
    /// <param name="BackupPath">Path of the timestamped copy taken before the change, else null.</param>
    /// <param name="Read">Old table → number of rows read.</param>
    /// <param name="Written">New table → number of rows written.</param>
    /// <param name="TrackNumbers">How many tracks and sidecars received a number from their file's circle.</param>
    /// <param name="PacksOnTracks">How many tracks were given the id of the pack covering their language.</param>
    /// <param name="OrphanFiles">Files created because a track pointed at a hash no media row carried.</param>
    /// <param name="References">How many reference rows were written (ids taken over).</param>
    /// <param name="BadApples">How many bad-apple rows were written.</param>
    /// <param name="Unplaced">Old marks that had no subject — they live on in the backup only.</param>
    public sealed record Outcome(
        bool Ran,
        string? BackupPath,
        IReadOnlyDictionary<string, int> Read,
        IReadOnlyDictionary<string, int> Written,
        int TrackNumbers,
        int PacksOnTracks,
        int OrphanFiles,
        int References = 0,
        int BadApples = 0,
        int Unplaced = 0);

    /// <summary>
    /// Creates the four entity tables and the three source tables if they are missing, and pulls a
    /// missing <c>Display</c> langs. The harmless way for a file that was opened without migration
    /// (explicit file) or whose takeover was aborted.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="logger">Optional logger.</param>
    public static void EnsureTables(ScribeSqliteContext db, ILogger? logger = null)
    {
        try
        {
            db.Database.ExecuteSqlRaw(ScribeDbContext.FileTableDdl);
            db.Database.ExecuteSqlRaw(ScribeDbContext.TrackTableDdl);
            db.Database.ExecuteSqlRaw(ScribeDbContext.SidecarTableDdl);
            db.Database.ExecuteSqlRaw(ScribeDbContext.PackTableDdl);
            foreach (string index in ScribeDbContext.IdModelIndexDdl)
            {
                db.Database.ExecuteSqlRaw(index);
            }

            // ST-19: the membership — after the four tables whose identifiers it names.
            db.Database.ExecuteSqlRaw(ScribeDbContext.PackTrackTableDdl);
            foreach (string index in ScribeDbContext.PackTrackIndexDdl)
            {
                db.Database.ExecuteSqlRaw(index);
            }

            SourceStore.EnsureTables(db, logger);
        }
        catch (Exception ex)
        {
            logger?.LogWarning("[Sub Scribe] could not create the id-model tables (continuing): {Msg}", ex.Message);
        }

        // SR-05 (still valid): a pack row from the time BEFORE the source column carries its
        // key without a fifth part. The step runs on every open — it is cheap, catches up a
        // row that was written between two runs, and can be repeated as often as needed.
        // It stands in its OWN attempt: a failure here must not take the tables with it.
        try
        {
            int rowsRewritten = db.Database.ExecuteSqlRaw(
                "UPDATE pack SET SeasonKey = SeasonKey || '|' || COALESCE(NULLIF(Source, ''), 'subdl') "
                + "WHERE length(SeasonKey) - length(replace(SeasonKey, '|', '')) = 3 "
                + "AND NOT EXISTS (SELECT 1 FROM pack AS p2 WHERE p2.SeasonKey = pack.SeasonKey || '|' "
                + "|| COALESCE(NULLIF(pack.Source, ''), 'subdl'));");
            if (rowsRewritten > 0)
            {
                logger?.LogInformation(
                    "[Sub Scribe] data file: {Count} pack row(s) keyed to their source (SR-05).", rowsRewritten);
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning("[Sub Scribe] could not key the pack rows to their source (continuing): {Msg}", ex.Message);
        }
    }

    /// <summary>
    /// Runs the takeover. It runs BEFORE the store is opened, because it reads tables and columns that
    /// the new model no longer knows.
    /// </summary>
    /// <param name="dbPath">Path of the live data file.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="backup">
    /// True to copy the file aside first. False only when this same start already took a safety copy (the
    /// marks takeover runs first and its copy is the state before both steps) or when the file was just
    /// built by the format switch (its predecessor is kept by SR-04).
    /// </param>
    /// <returns>What was done, with the real counts.</returns>
    public static Outcome Run(string dbPath, ILogger? logger, bool backup = true)
    {
        var empty = new Dictionary<string, int>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(dbPath) || !File.Exists(dbPath))
        {
            return new Outcome(false, null, empty, empty, 0, 0, 0);
        }

        try
        {
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
            }.ToString());
            conn.Open();

            if (!TableExists(conn, "meta"))
            {
                return new Outcome(false, null, empty, empty, 0, 0, 0);
            }

            var previous = new[] { "media", "embeds", "sidecars", "packs" }.Where(t => TableExists(conn, t)).ToList();
            bool legacyEntities = previous.Count > 0;
            bool sourceWork = TableExists(conn, "source_matrix")
                                 || TableExists(conn, "rejected_candidates")
                                 || (TableExists(conn, "file") && ColumnExists(conn, "file", "PackId"))
                                 || (TableExists(conn, "track") && ColumnExists(conn, "track", "OriginId"))
                                 || (TableExists(conn, "sidecar") && ColumnExists(conn, "sidecar", "OriginId"))
                                 || (TableExists(conn, "track") && ColumnExists(conn, "track", "PackId"))
                                 || (TableExists(conn, "track") && ColumnExists(conn, "track", "FileId"))
                                 || (TableExists(conn, "sidecar") && ColumnExists(conn, "sidecar", "FileId"))
                                 || !TableExists(conn, "pack_track")
                                 || (TableExists(conn, "file") && ColumnExists(conn, "file", "Display"))
                                 || (TableExists(conn, "track") && ColumnExists(conn, "track", "Display"))
                                 // ST-36: a file from schema 23 carries `badapple` with the old key
                                 // (without Member). That is the only reason a 23 store gets in here
                                 // — and the reason why it is NOT rebuilt marker-driven.
                                 || (TableExists(conn, "badapple") && !ColumnExists(conn, "badapple", "Member"));

            if (!legacyEntities && !sourceWork)
            {
                return new Outcome(false, null, empty, empty, 0, 0, 0);
            }

            // BACKUP FIRST — before the first change to the file, with the COMPLETE legacy inventory
            // in it. A WAL remainder is folded in beforehand, otherwise the copy lacks everything since the last
            // checkpoint (ST-13).
            Checkpoint(conn);
            string? backupPath = null;
            if (backup)
            {
                backupPath = SourceMatrixMigration.BackupPathFor(dbPath);
                File.Copy(dbPath, backupPath, overwrite: true);
            }

            var readCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var writtenCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var references = new List<ReferenceRow>();
            var badApples = new List<BadAppleRow>();
            int packsOnTracks = 0;
            int orphans = 0;
            int numbers = 0;

            using var tx = conn.BeginTransaction();

            foreach (string ddlText in new[]
                     {
                         ScribeDbContext.FileTableDdl,
                         ScribeDbContext.TrackTableDdl,
                         ScribeDbContext.SidecarTableDdl,
                         ScribeDbContext.PackTableDdl,
                     })
            {
                Execute(conn, tx, ddlText);
            }

            foreach (string index in ScribeDbContext.IdModelIndexDdl)
            {
                Execute(conn, tx, index);
            }

            // The three source tables are created before the verdicts go in — and in any case,
            // even when there is nothing to take over.
            Execute(conn, tx, ScribeDbContext.UploadTableDdl);
            Execute(conn, tx, ScribeDbContext.ReferenceTableDdl);
            Execute(conn, tx, ScribeDbContext.BadAppleTableDdl);
            foreach (string index in ScribeDbContext.SourceTableIndexDdl)
            {
                Execute(conn, tx, index);
            }

            // ST-36: a file from schema 23 still carries `badapple` with the key WITHOUT `Member` —
            // and SQLite cannot change a primary key. The rebuild hangs on the INVENTORY (is
            // the column missing?), not on the marker: an aborted run is caught up on the next start,
            // a rebuilt one does nothing and takes no second backup either.
            int badAppleRebuilt = -1;
            if (TableExists(conn, "badapple") && !ColumnExists(conn, "badapple", "Member"))
            {
                badAppleRebuilt = RebuildBadApple(conn, tx);
            }

            var packRows = ReadPacks(conn, tx);
            var fileRows = new List<FileRow>();
            var trackRows = new List<TrackRow>();
            var sidecarRows = new List<SidecarRow>();

            if (legacyEntities)
            {
                readCounts["packs"] = packRows.Count;

                var packIds = new List<string>();
                foreach (var p in packRows)
                {
                    // ST-20: the id is the readable text `[xxxx]`.
                    p.PackId = ScribeIds.PackIdOf(NewPackSegment(packIds));
                    packIds.Add(p.PackId);
                }

                // The member signature (DL-12/SR-06) stands in `source_matrix` up to schema 22
                // (kind = pack). It belongs to the container, not the verdict of the source.
                var signatures = ReadPackSignatures(conn, tx);

                foreach (var p in packRows)
                {
                    string matrixKey = LegacyMatrixKeys.KeyOf(
                        LegacyMatrixKeys.AnchorOf(null, p.ImdbId, p.Season), p.Source, MarkKind.Pack,
                        p.Language, p.HearingImpaired == true);
                    InsertPack(conn, tx, p, signatures.TryGetValue(matrixKey, out var sig) ? sig : (null, null));
                }

                writtenCounts["pack"] = packRows.Count;

                // -------------------------------------------------------------- media → file
                fileRows = ReadFiles(conn, tx);
                readCounts["media"] = fileRows.Count;

                var fileIds = new List<string>();
                foreach (var f in fileRows)
                {
                    // ST-20: `#yyyyy`.
                    f.FileId = ScribeIds.FileIdOf(NewFileSegment(fileIds));
                    fileIds.Add(f.FileId);
                }

                var byHash = new Dictionary<string, FileRow>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in fileRows)
                {
                    if (!string.IsNullOrEmpty(f.OsHash) && !byHash.ContainsKey(f.OsHash))
                    {
                        byHash[f.OsHash] = f;
                    }
                }

                // A track whose hash no media row carries gets a file of its own here — "no
                // mark without a subject". It is a file without a path, but with a hash, hence findable and
                // with a real identifier.
                FileRow FileFor(string? hash)
                {
                    string h = hash ?? string.Empty;
                    if (byHash.TryGetValue(h, out var isPresent))
                    {
                        return isPresent;
                    }

                    var freshOne = new FileRow
                    {
                        FileId = ScribeIds.FileIdOf(NewFileSegment(fileIds)),
                        OsHash = string.IsNullOrEmpty(h) ? null : h,
                        Created = DateTime.UtcNow,
                        LastSeen = DateTime.UtcNow,
                    };
                    fileIds.Add(freshOne.FileId);
                    fileRows.Add(freshOne);
                    orphans++;
                    if (!string.IsNullOrEmpty(h))
                    {
                        byHash[h] = freshOne;
                    }

                    return freshOne;
                }

                // -------------------------------------------------------------- embeds → track
                trackRows = ReadTracks(conn, "embeds", tx);
                readCounts["embeds"] = trackRows.Count;

                sidecarRows = ReadSidecars(conn, tx);
                readCounts["sidecars"] = sidecarRows.Count;

                // The track numbers: one circle per file, embedded tracks first and in their
                // observed order (SubPos), then the sidecars.
                foreach (var group in trackRows
                             .Select(t => new { RowText = t, FileEntry = FileFor(t.MediaHash) })
                             .GroupBy(x => x.FileEntry.FileId, StringComparer.Ordinal))
                {
                    int number = 0;
                    var ids = new List<string>();
                    foreach (var entry in group.OrderBy(x => x.RowText.SubPos).ThenBy(x => x.RowText.ContentHash, StringComparer.Ordinal))
                    {
                        var file = entry.FileEntry;
                        var t = entry.RowText;
                        t.FileId = file.FileId;
                        t.TrackNumber = number++;
                        string segment = NewTrackSegment(ids);
                        t.TrackId = ScribeIds.TrackIdOf(file.FileId, segment);
                        ids.Add(segment);
                    }
                }

                foreach (var group in sidecarRows
                             .Select(s => new { RowText = s, FileEntry = FileFor(s.MediaHash) })
                             .GroupBy(x => x.FileEntry.FileId, StringComparer.Ordinal))
                {
                    int number = trackRows.Count(t => string.Equals(t.FileId, group.Key, StringComparison.Ordinal));
                    var ids = trackRows.Where(t => string.Equals(t.FileId, group.Key, StringComparison.Ordinal))
                        .Select(t => ScribeIds.TrackPartOf(t.TrackId)).ToList();
                    foreach (var entry in group.OrderBy(x => x.RowText.ContentHash, StringComparer.Ordinal))
                    {
                        var file = entry.FileEntry;
                        var s = entry.RowText;
                        s.FileId = file.FileId;
                        s.TrackNumber = number++;
                        string segment = NewTrackSegment(ids);
                        s.TrackId = ScribeIds.SidecarIdOf(file.FileId, segment);
                        ids.Add(segment);
                    }
                }

                numbers = trackRows.Count + sidecarRows.Count;

                // ST-20: the pack hangs on the TRACK and is assigned via (series, season, language, variant).
                // A file can carry tracks in many languages; it carries no pack.
                var members = new List<PackTrackRow>();
                var fileFrom = fileRows.ToDictionary(f => f.FileId, f => f, StringComparer.Ordinal);
                var packEntities = packRows
                    .Select(p => new PackEntity
                    {
                        PackId = p.PackId,
                        SeasonKey = p.SeasonKey,
                        Source = p.Source,
                        ImdbId = p.ImdbId,
                        Season = p.Season,
                        Language = p.Language,
                        HearingImpaired = p.HearingImpaired,
                        Episodes = p.Episodes,
                    })
                    .ToList();

                foreach (var t in trackRows)
                {
                    fileFrom.TryGetValue(t.FileId, out var file);
                    var fileRow = file == null
                        ? null
                        : new FileEntity
                        {
                            FileId = file.FileId,
                            ImdbId = file.ImdbId,
                            Season = file.Season,
                            Episode = file.Episode,
                        };
                    // ST-19: the membership is held by the container — one row per (pack, track).
                    string? packId = SourceStore.PackForTrack(fileRow, t.Language, t.HearingImpaired == true, packEntities);
                    if (!string.IsNullOrEmpty(packId))
                    {
                        members.Add(new PackTrackRow { PackId = packId!, TrackId = t.TrackId });
                        packsOnTracks++;
                    }
                }

                foreach (var f in fileRows)
                {
                    InsertFile(conn, tx, f);
                }

                writtenCounts["file"] = fileRows.Count;

                foreach (var t in trackRows)
                {
                    InsertTrack(conn, tx, t);
                }

                writtenCounts["track"] = trackRows.Count;

                foreach (var s in sidecarRows)
                {
                    InsertSidecar(conn, tx, s);
                }

                writtenCounts["sidecar"] = sidecarRows.Count;

                // ST-19: the array of the container, row by row. Only NOW, because both sides need their identifier
                // — the foreign keys allow no row that points at nothing.
                Execute(conn, tx, ScribeDbContext.PackTrackTableDdl);
                foreach (string index in ScribeDbContext.PackTrackIndexDdl)
                {
                    Execute(conn, tx, index);
                }

                foreach (var m in members)
                {
                    InsertPackTrack(conn, tx, m);
                }

                writtenCounts["pack_track"] = members.Count;

                // ------------------------------------------------- Drop legacy tables
                foreach (string table in previous)
                {
                    Execute(conn, tx, "DROP TABLE IF EXISTS " + table + ";");
                }
            }
            else
            {
                // Schema 22 → 23: the four tables already stand, but in the old SHAPE — `track` and
                // `sidecar` carry their file as a column of their own, and that column stands in the primary key. They
                // must therefore be rebuilt (SQLite cannot remove a key column),
                // not merely trimmed.
                //
                // Order: first read the MEMBERSHIP (it hangs on `track.PackId`, which falls right
                // after), then rebuild the tables, then fill `pack_track`.
                var members22 = ReadMembership22(conn, tx);
                references.AddRange(RebuildEntityTables(conn, tx, readCounts, logger));
                Execute(conn, tx, ScribeDbContext.PackTrackTableDdl);
                foreach (string index in ScribeDbContext.PackTrackIndexDdl)
                {
                    Execute(conn, tx, index);
                }

                foreach (var (packId, trackId) in members22)
                {
                    InsertPackTrack(conn, tx, new PackTrackRow { PackId = packId, TrackId = trackId });
                    packsOnTracks++;
                }

                if (members22.Count > 0)
                {
                    logger?.LogInformation(
                        "[Sub Scribe] data file: {Count} track(s) assigned to the pack of their language (ST-19).",
                        members22.Count);
                }
            }

            // -------------------------------------------------- the rows for the source tables
            references.AddRange(ReadOriginIds(conn, tx, trackRows, sidecarRows, readCounts));

            var fromMatrix = TableExists(conn, "source_matrix")
                ? ReadMatrix(conn, tx, readCounts)
                : new List<MatrixRow>();

            var (uploadRows, referenceRows, unplaced) = ResolveMatrix(conn, tx, fromMatrix, references, readCounts);

            var fromCandidates = TableExists(conn, "rejected_candidates")
                ? ReadRejectedCandidates(conn, tx, readCounts)
                : new List<CandidateRow>();

            int withoutSubject = unplaced;
            badApples.AddRange(ResolveBadApples(conn, tx, fromCandidates, readCounts, ref withoutSubject));

            // The fields that no longer exist: `file.PackId`, `track.PackId`, `track.FileId` and
            // `sidecar.FileId` (the file stands in the id). Indexes step aside beforehand, otherwise
            // SQLite refuses the removal.
            foreach (var (table, column, index) in new[]
                     {
                         ("file", "PackId", "IX_file_PackId"),
                         ("file", "Display", null),
                         ("track", "PackId", "IX_track_PackId"),
                         ("track", "FileId", "IX_track_FileId"),
                         ("track", "Display", null),
                         ("sidecar", "FileId", "IX_sidecar_FileId"),
                         ("sidecar", "Display", null),
                         ("pack", "Display", null),
                     })
            {
                if (!TableExists(conn, table) || !ColumnExists(conn, table, column))
                {
                    continue;
                }

                if (index != null)
                {
                    Execute(conn, tx, "DROP INDEX IF EXISTS " + index + ";");
                }

                Execute(conn, tx, "ALTER TABLE " + table + " DROP COLUMN " + column + ";");
            }

            foreach (var row in uploadRows)
            {
                InsertUpload(conn, tx, row);
            }

            foreach (var row in referenceRows)
            {
                InsertReference(conn, tx, row);
            }

            foreach (var row in badApples)
            {
                InsertBadApple(conn, tx, row);
            }

            writtenCounts["upload"] = uploadRows.Count;
            writtenCounts["reference"] = referenceRows.Count;
            writtenCounts["badapple"] = badApples.Count;

            // ------------------------------------------------------- legacy tables and columns gone
            if (TableExists(conn, "source_matrix"))
            {
                Execute(conn, tx, "DROP TABLE IF EXISTS source_matrix;");
            }

            if (TableExists(conn, "rejected_candidates"))
            {
                Execute(conn, tx, "DROP TABLE IF EXISTS rejected_candidates;");
            }

            foreach (string table in new[] { "track", "sidecar" })
            {
                if (ColumnExists(conn, table, "OriginId"))
                {
                    Execute(conn, tx, "ALTER TABLE " + table + " DROP COLUMN OriginId;");
                }
            }

            Execute(conn, tx, "UPDATE meta SET SchemaVersion = 24 WHERE Id = 'db';");

            tx.Commit();

            if (badAppleRebuilt >= 0)
            {
                logger?.LogInformation(
                    "[Sub Scribe] data file: badapple rebuilt for schema 24 — {Count} row(s) taken over with "
                    + "Member = '' (ST-36).",
                    badAppleRebuilt);
            }

            if (legacyEntities)
            {
                logger?.LogInformation(
                    "[Sub Scribe] data file: schema 24 taken over — {Files} file(s), {Tracks} track(s), {Sidecars} sidecar(s), "
                    + "{Packs} pack(s); {Numbers} number(s) from the per-file circle, {OnTracks} track(s) with their pack, "
                    + "{Orphans} file(s) created for an orphan track; {Uploads} verdict(s), {References} reference(s), "
                    + "{BadApples} bad apple(s), {Unplaced} old mark(s) without a subject; old tables and columns dropped"
                    + (backupPath != null ? ", safety copy {Backup}." : "."),
                    fileRows.Count, trackRows.Count, sidecarRows.Count, packRows.Count,
                    numbers, packsOnTracks, orphans, uploadRows.Count, referenceRows.Count, badApples.Count,
                    withoutSubject, backupPath ?? "-");
            }

            return new Outcome(true, backupPath, readCounts, writtenCounts, numbers, packsOnTracks, orphans,
                referenceRows.Count, badApples.Count, withoutSubject);
        }
        catch (Exception ex)
        {
            // No half state: the transaction is rolled back, the file is unchanged, and the
            // next start catches up on the run.
            logger?.LogWarning(
                "[Sub Scribe] could not take schema 24 over from the old structure (continuing, the run is retried at the next start): {Msg}",
                ex.ToString());
            return new Outcome(false, null, empty, empty, 0, 0, 0);
        }
    }

    // ---------------------------------------------------------------- the segment registry

    private static string NewPackSegment(IEnumerable<string> assigned)
    {
        var occupied = assigned.ToHashSet(StringComparer.Ordinal);
        return ScribeIds.NewPackId(id => occupied.Contains(id));
    }

    private static string NewFileSegment(IEnumerable<string> assigned)
    {
        var occupied = assigned.ToHashSet(StringComparer.Ordinal);
        return ScribeIds.NewFileId(id => occupied.Contains(id));
    }

    private static string NewTrackSegment(IList<string> assigned)
        => ScribeIds.NewTrackId(id => assigned.Contains(id, StringComparer.Ordinal));

    // ---------------------------------------------------------------- Read legacy inventory

    private sealed class PackRow
    {
        public string PackId { get; set; } = string.Empty;
        public string SeasonKey { get; set; } = string.Empty;
        public string Source { get; set; } = "subdl";
        public string ImdbId { get; set; } = string.Empty;
        public string? TmdbId { get; set; }
        public int Season { get; set; }
        public string Language { get; set; } = string.Empty;
        public bool? HearingImpaired { get; set; }
        public string? ReleaseName { get; set; }
        public string Episodes { get; set; } = string.Empty;
        public string? AbsorbedIds { get; set; }
        public DateTime Created { get; set; } = DateTime.UtcNow;
        public DateTime Updated { get; set; } = DateTime.UtcNow;
    }

    private sealed class FileRow
    {
        public string FileId { get; set; } = string.Empty;
        public string? OsHash { get; set; }
        public string? FileName { get; set; }
        public long? Size { get; set; }
        public long? MtimeUnix { get; set; }
        public string? Path { get; set; }
        public string? JellyfinItemId { get; set; }
        public string? ImdbId { get; set; }
        public string? TmdbId { get; set; }
        public string? TvstShowId { get; set; }
        public string? MsubMovieId { get; set; }
        public string? SdId { get; set; }
        public bool IsSeries { get; set; }
        public int? Season { get; set; }
        public int? Episode { get; set; }
        public string? LanguagesAvailable { get; set; }
        public DateTime? SubtitlesUploadedAt { get; set; }
        public DateTime? LastSearchUtc { get; set; }
        public string? LastSearchLanguages { get; set; }
        public DateTime? LastSearchEmptyUtc { get; set; }
        public DateTime Created { get; set; } = DateTime.UtcNow;
        public DateTime LastSeen { get; set; } = DateTime.UtcNow;
    }

    private sealed class TrackRow
    {
        public string TrackId { get; set; } = string.Empty;

        /// <summary>ST-20: derived from <see cref="TrackId"/> — the file stands in the id.</summary>
        public string FileId
        {
            get => ScribeIds.FileOf(TrackId);
            set => FileSegment = value;
        }

        /// <summary>The file segment as the run assigns it (the id is built from it).</summary>
        public string FileSegment { get; set; } = string.Empty;

        /// <summary>The old file column of a 22 row (part of its primary key).</summary>
        public string FileColumn { get; set; } = string.Empty;

        public int TrackNumber { get; set; }
        public string MediaHash { get; set; } = string.Empty;
        public int SubPos { get; set; }
        public string Language { get; set; } = string.Empty;
        public bool? HearingImpaired { get; set; }
        public bool? Forced { get; set; }
        public string? ContentHash { get; set; }
        public string Status { get; set; } = string.Empty;
        public string? Reason { get; set; }
        public DateTime StatusAt { get; set; } = DateTime.UtcNow;
        public string? Origin { get; set; }

        // ST-19: the foreign id lives here until the end of this run and then moves to `reference`.
        public string? OriginId { get; set; }

        public DateTime? DetectionAttemptedAt { get; set; }
        public string? DetectionOutcome { get; set; }
        public DateTime Created { get; set; } = DateTime.UtcNow;
        public DateTime LastSeen { get; set; } = DateTime.UtcNow;
    }

    private sealed class SidecarRow
    {
        public string TrackId { get; set; } = string.Empty;

        /// <summary>ST-20: derived from <see cref="TrackId"/>.</summary>
        public string FileId
        {
            get => ScribeIds.FileOf(TrackId);
            set => FileSegment = value;
        }

        /// <summary>The file segment as the run assigns it.</summary>
        public string FileSegment { get; set; } = string.Empty;

        /// <summary>The old file column of a 22 row.</summary>
        public string FileColumn { get; set; } = string.Empty;

        public int TrackNumber { get; set; }
        public string MediaHash { get; set; } = string.Empty;
        public string? ContentHash { get; set; }
        public string? FileName { get; set; }
        public string? Path { get; set; }
        public string Language { get; set; } = string.Empty;
        public bool? HearingImpaired { get; set; }
        public bool? Forced { get; set; }
        public string Status { get; set; } = string.Empty;
        public string? Reason { get; set; }
        public DateTime StatusAt { get; set; } = DateTime.UtcNow;
        public string? Origin { get; set; }
        public string? OriginId { get; set; }
        public string? ImdbId { get; set; }
        public string? TmdbId { get; set; }
        public bool IsSeries { get; set; }
        public int? Season { get; set; }
        public int? Episode { get; set; }
        public DateTime Created { get; set; } = DateTime.UtcNow;
        public DateTime LastSeen { get; set; } = DateTime.UtcNow;
    }

    private sealed class PackTrackRow
    {
        public string PackId { get; set; } = string.Empty;
        public string TrackId { get; set; } = string.Empty;
    }

    private sealed class ReferenceRow
    {
        public string SubjectId { get; set; } = string.Empty;
        public string Source { get; set; } = "subdl";
        public string? DownloadSourceId { get; set; }
        public string? UploadedId { get; set; }
        public string? ItemId { get; set; }
        public string? SdId { get; set; }
        public string? Url { get; set; }

        public string Key => SubjectId + "|" + Source;
    }

    private sealed class UploadRow
    {
        public string SubjectId { get; set; } = string.Empty;
        public string Source { get; set; } = "subdl";
        public DateTime? UploadedAt { get; set; }
        public DateTime? RefusedAt { get; set; }
        public string? RefusedReason { get; set; }
        public string? RefusalSignature { get; set; }
        public string? Fingerprint { get; set; }
        public long? MtimeUnix { get; set; }

        public string Key => SubjectId + "|" + Source;
    }

    private sealed class BadAppleRow
    {
        public string SubjectId { get; set; } = string.Empty;
        public string Source { get; set; } = "subdl";
        public string SourceId { get; set; } = string.Empty;
        public string Member { get; set; } = string.Empty;
        public string Language { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public string Finding { get; set; } = string.Empty;
        public string NId { get; set; } = string.Empty;
        public string ReleaseName { get; set; } = string.Empty;
        public string Kind { get; set; } = "qa";
        public DateTime? ReportedAt { get; set; }

        public string Key => SubjectId + "|" + Source + "|" + SourceId + "|" + Member;
    }

    private sealed class MatrixRow
    {
        public string Id { get; set; } = string.Empty;
        public string MediaHash { get; set; } = string.Empty;
        public string ImdbId { get; set; } = string.Empty;
        public string Source { get; set; } = "subdl";
        public string Kind { get; set; } = MarkKind.Track;
        public string Language { get; set; } = string.Empty;
        public int? Season { get; set; }
        public int? SubPos { get; set; }
        public bool? HearingImpaired { get; set; }
        public DateTime? ClosedAt { get; set; }
        public string? Fingerprint { get; set; }
        public long? MtimeUnix { get; set; }
        public string? SourceId { get; set; }
        public string? UploadId { get; set; }
        public string? RefusalReason { get; set; }
        public DateTime? RefusedAt { get; set; }
        public string? RefusalSignature { get; set; }
    }

    private sealed class CandidateRow
    {
        public string ItemId { get; set; } = string.Empty;
        public string Language { get; set; } = string.Empty;
        public string SubdlId { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public string NId { get; set; } = string.Empty;
        public string ReleaseName { get; set; } = string.Empty;
        public string Finding { get; set; } = string.Empty;
        public string Kind { get; set; } = "qa";
        public DateTime? ReportedUtc { get; set; }
        public DateTime Updated { get; set; } = DateTime.UtcNow;
    }

    private static List<PackRow> ReadPacks(SqliteConnection conn, SqliteTransaction tx)
    {
        var list = new List<PackRow>();
        if (!TableExists(conn, "packs"))
        {
            return list;
        }

        // Every column is ASKED FIRST, then read: an inventory from schema 17 knows neither `Source`
        // (SR-05, came later) nor the wide mark columns. If one is missing, the query returns NULL
        // and the row gets its default value — instead of the whole run failing on it.
        string column(string name) => ColumnExists(conn, "packs", name) ? name : "NULL";

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "SELECT Id, " + column("Source") + ", " + column("ImdbId") + ", " + column("Season") + ", "
            + column("Language") + ", " + column("HearingImpaired") + ", " + column("ReleaseName") + ", "
            + column("Episodes") + ", " + column("AbsorbedIds") + ", " + column("Created") + ", "
            + column("Updated") + " FROM packs;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string key = Text(r, 0) ?? string.Empty;
            string source = Text(r, 1) ?? "subdl";

            // SR-05: an inventory from BEFORE the source column carries the key without the fifth part
            // ("…|S01|EN|plain"). Without catching that up, the row would be unreachable under its present key
            // and the run would read every packed season as "never packed".
            if (key.Count(c => c == '|') == 3)
            {
                key = key + "|" + source;
            }

            list.Add(new PackRow
            {
                SeasonKey = key,
                Source = source,
                ImdbId = Text(r, 2) ?? string.Empty,
                Season = Int(r, 3) ?? 0,
                Language = Text(r, 4) ?? string.Empty,
                HearingImpaired = Bool(r, 5),
                ReleaseName = Text(r, 6),
                Episodes = Text(r, 7) ?? string.Empty,
                AbsorbedIds = Text(r, 8),
                Created = Moment(Text(r, 9)) ?? DateTime.UtcNow,
                Updated = Moment(Text(r, 10)) ?? DateTime.UtcNow,
            });
        }

        return list;
    }

    private static Dictionary<string, (string? Fingerprint, long? MtimeUnix)> ReadPackSignatures(
        SqliteConnection conn, SqliteTransaction tx)
    {
        var map = new Dictionary<string, (string?, long?)>(StringComparer.Ordinal);
        if (!TableExists(conn, "source_matrix"))
        {
            return map;
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT Id, Fingerprint, MtimeUnix FROM source_matrix WHERE Kind = 'pack';";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            map[Text(r, 0) ?? string.Empty] = (Text(r, 1), Int64(r, 2));
        }

        return map;
    }

    private static List<FileRow> ReadFiles(SqliteConnection conn, SqliteTransaction tx)
    {
        var list = new List<FileRow>();
        if (!TableExists(conn, "media"))
        {
            return list;
        }

        string column(string name) => ColumnExists(conn, "media", name) ? name : "NULL";

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "SELECT Id, " + column("Path") + ", " + column("JellyfinItemId") + ", " + column("ImdbId") + ", "
            + column("TmdbId") + ", " + column("TvstShowId") + ", " + column("MsubMovieId") + ", "
            + column("SdId") + ", " + column("IsSeries") + ", " + column("Season") + ", " + column("Episode") + ", "
            + column("LanguagesAvailable") + ", " + column("SubtitlesUploadedAt") + ", " + column("LastSearchUtc") + ", "
            + column("LastSearchLanguages") + ", " + column("LastSearchEmptyUtc") + ", " + column("LastSeen")
            + " FROM media;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string? path = Text(r, 1);
            var row = new FileRow
            {
                OsHash = Text(r, 0),
                Path = path,
                FileName = string.IsNullOrEmpty(path) ? null : Path.GetFileName(path),
                JellyfinItemId = Text(r, 2),
                ImdbId = Text(r, 3),
                TmdbId = Text(r, 4),
                TvstShowId = Text(r, 5),
                MsubMovieId = Text(r, 6),
                SdId = Text(r, 7),
                IsSeries = Bool(r, 8) ?? false,
                Season = Int(r, 9),
                Episode = Int(r, 10),
                LanguagesAvailable = Text(r, 11),
                SubtitlesUploadedAt = Moment(Text(r, 12)),
                LastSearchUtc = Moment(Text(r, 13)),
                LastSearchLanguages = Text(r, 14),
                LastSearchEmptyUtc = Moment(Text(r, 15)),
                LastSeen = Moment(Text(r, 16)) ?? DateTime.UtcNow,
                Created = DateTime.UtcNow,
            };
            list.Add(row);
        }

        return list;
    }

    private static List<TrackRow> ReadTracks(SqliteConnection conn, string table, SqliteTransaction tx)
        => ReadTracks(conn, table, tx, out _);

    /// <summary>
    /// Reads the tracks of a table. <paramref name="fileColumn"/> reports whether the old file column
    /// <c>FileId</c> still exists (schema 22) — it is part of the primary key and must be
    /// read during the rebuild, before it falls.
    /// </summary>
    private static List<TrackRow> ReadTracks(
        SqliteConnection conn, string table, SqliteTransaction tx, out string fileColumn)
    {
        var list = new List<TrackRow>();
        fileColumn = string.Empty;
        if (!TableExists(conn, table))
        {
            return list;
        }

        string column(string name) => ColumnExists(conn, table, name) ? name : "NULL";
        if (ColumnExists(conn, table, "FileId"))
        {
            fileColumn = "FileId";
        }

        int columns = 13;
        int fileColumnIndex = ColumnExists(conn, table, "FileId") ? columns++ : -1;
        int idxId = ColumnExists(conn, table, "TrackId") ? columns++ : -1;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "SELECT " + column("MediaHash") + ", " + column("SubPos") + ", " + column("Language") + ", "
            + column("HearingImpaired") + ", " + column("Forced") + ", " + column("ContentHash") + ", "
            + column("Status") + ", " + column("Reason") + ", " + column("StatusAt") + ", " + column("Origin") + ", "
            + column("OriginId") + ", " + column("DetectionAttemptedAt") + ", " + column("DetectionOutcome")
            + (fileColumnIndex >= 0 ? ", " + column("FileId") : string.Empty)
            + (idxId >= 0 ? ", " + column("TrackId") : string.Empty)
            + " FROM " + table + ";";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var row = new TrackRow
            {
                MediaHash = Text(r, 0) ?? string.Empty,
                SubPos = Int(r, 1) ?? 0,
                Language = Text(r, 2) ?? string.Empty,
                HearingImpaired = Bool(r, 3),
                Forced = Bool(r, 4),
                ContentHash = Text(r, 5),
                Status = Text(r, 6) ?? string.Empty,
                Reason = Text(r, 7),
                StatusAt = Moment(Text(r, 8)) ?? DateTime.UtcNow,
                Origin = Text(r, 9),
                OriginId = Text(r, 10),
                DetectionAttemptedAt = Moment(Text(r, 11)),
                DetectionOutcome = Text(r, 12),
                Created = DateTime.UtcNow,
                LastSeen = DateTime.UtcNow,
            };
            if (fileColumnIndex >= 0)
            {
                row.FileColumn = Text(r, fileColumnIndex) ?? string.Empty;
            }

            if (idxId >= 0)
            {
                row.TrackId = Text(r, idxId) ?? string.Empty;
            }

            list.Add(row);
        }

        return list;
    }

    private static List<SidecarRow> ReadSidecars(SqliteConnection conn, SqliteTransaction tx)
    {
        var list = new List<SidecarRow>();
        if (!TableExists(conn, "sidecars"))
        {
            return list;
        }

        string column(string name) => ColumnExists(conn, "sidecars", name) ? name : "NULL";

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "SELECT " + column("MediaHash") + ", " + column("ContentHash") + ", " + column("FileName") + ", "
            + column("Path") + ", " + column("Language") + ", " + column("HearingImpaired") + ", "
            + column("Forced") + ", " + column("Status") + ", " + column("Reason") + ", " + column("StatusAt") + ", "
            + column("Origin") + ", " + column("OriginId") + ", " + column("ImdbId") + ", " + column("TmdbId") + ", "
            + column("IsSeries") + ", " + column("Season") + ", " + column("Episode") + " FROM sidecars;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new SidecarRow
            {
                MediaHash = Text(r, 0) ?? string.Empty,
                ContentHash = Text(r, 1),
                FileName = Text(r, 2),
                Path = Text(r, 3),
                Language = Text(r, 4) ?? string.Empty,
                HearingImpaired = Bool(r, 5),
                Forced = Bool(r, 6),
                Status = Text(r, 7) ?? string.Empty,
                Reason = Text(r, 8),
                StatusAt = Moment(Text(r, 9)) ?? DateTime.UtcNow,
                Origin = Text(r, 10),
                OriginId = Text(r, 11),
                ImdbId = Text(r, 12),
                TmdbId = Text(r, 13),
                IsSeries = Bool(r, 14) ?? false,
                Season = Int(r, 15),
                Episode = Int(r, 16),
                Created = DateTime.UtcNow,
                LastSeen = DateTime.UtcNow,
            });
        }

        return list;
    }

    /// <summary>
    /// Reads the sidecar table <c>sidecar</c> in its OLD form (schema 22: own file column,
    /// own id column, <c>OriginId</c>).
    /// </summary>
    private static List<SidecarRow> ReadSidecars(SqliteConnection conn, SqliteTransaction tx, out string fileColumn)
    {
        var list = new List<SidecarRow>();
        fileColumn = string.Empty;
        if (!TableExists(conn, "sidecar"))
        {
            return list;
        }

        string column(string name) => ColumnExists(conn, "sidecar", name) ? name : "NULL";
        bool withFile = ColumnExists(conn, "sidecar", "FileId");
        if (withFile)
        {
            fileColumn = "FileId";
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "SELECT TrackId, " + column("MediaHash") + ", " + column("ContentHash") + ", " + column("FileName") + ", "
            + column("Path") + ", " + column("Language") + ", " + column("HearingImpaired") + ", "
            + column("Forced") + ", " + column("Status") + ", " + column("Reason") + ", " + column("StatusAt") + ", "
            + column("Origin") + ", " + column("OriginId") + ", " + column("ImdbId") + ", " + column("TmdbId") + ", "
            + column("IsSeries") + ", " + column("Season") + ", " + column("Episode") + ", " + column("Created") + ", "
            + column("LastSeen") + ", " + column("TrackNumber")
            + (withFile ? ", " + column("FileId") : string.Empty) + " FROM sidecar;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var row = new SidecarRow
            {
                TrackId = Text(r, 0) ?? string.Empty,
                MediaHash = Text(r, 1) ?? string.Empty,
                ContentHash = Text(r, 2),
                FileName = Text(r, 3),
                Path = Text(r, 4),
                Language = Text(r, 5) ?? string.Empty,
                HearingImpaired = Bool(r, 6),
                Forced = Bool(r, 7),
                Status = Text(r, 8) ?? string.Empty,
                Reason = Text(r, 9),
                StatusAt = Moment(Text(r, 10)) ?? DateTime.UtcNow,
                Origin = Text(r, 11),
                OriginId = Text(r, 12),
                ImdbId = Text(r, 13),
                TmdbId = Text(r, 14),
                IsSeries = Bool(r, 15) ?? false,
                Season = Int(r, 16),
                Episode = Int(r, 17),
                Created = Moment(Text(r, 18)) ?? DateTime.UtcNow,
                LastSeen = Moment(Text(r, 19)) ?? DateTime.UtcNow,
                TrackNumber = Int(r, 20) ?? 0,
            };
            if (withFile)
            {
                row.FileColumn = Text(r, 21) ?? string.Empty;
            }

            list.Add(row);
        }

        return list;
    }

    /// <summary>
    /// ST-19: the foreign id that stood on the track or the sidecar up to schema 22, read
    /// as evidence. It is NOT deleted before it has been read here — "check beforehand that no value
    /// is lost".
    /// </summary>
    private static List<ReferenceRow> ReadOriginIds(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<TrackRow> newlyReadTracks,
        List<SidecarRow> newlyReadSidecars,
        Dictionary<string, int> readCounts)
    {
        var list = new List<ReferenceRow>();
        int found = 0;
        int withoutSource = 0;

        // The way 17/21 → 23 reads the ids from the rows that this run has just taken over.
        foreach (var (subject, origin, originId) in newlyReadTracks
                     .Select(t => (t.TrackId, t.Origin, t.OriginId))
                     .Concat(newlyReadSidecars.Select(s => (s.TrackId, s.Origin, s.OriginId))))
        {
            if (string.IsNullOrWhiteSpace(originId))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(origin))
            {
                // Without a source name the id cannot be assigned; it lives on in the backup and
                // is counted, not guessed.
                withoutSource++;
                continue;
            }

            found++;
            list.Add(new ReferenceRow
            {
                SubjectId = subject,
                Source = SourceName(origin),
                DownloadSourceId = originId,
            });
        }

        // The way 22 → 23 reads them from the file itself.
        foreach (string table in new[] { "track", "sidecar" })
        {
            if (!TableExists(conn, table) || !ColumnExists(conn, table, "OriginId"))
            {
                continue;
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT TrackId, Origin, OriginId FROM " + table + ";";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string? subject = Text(r, 0);
                string? origin = Text(r, 1);
                string? id = Text(r, 2);
                if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                // On the 17 way these rows are the ones just written — the same statement that
                // was already read above. Counted a second time it would be double.
                if (newlyReadTracks.Any(t => string.Equals(t.TrackId, subject, StringComparison.Ordinal))
                    || newlyReadSidecars.Any(s => string.Equals(s.TrackId, subject, StringComparison.Ordinal)))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(origin))
                {
                    withoutSource++;
                    continue;
                }

                found++;
                list.Add(new ReferenceRow
                {
                    SubjectId = subject,
                    Source = SourceName(origin),
                    DownloadSourceId = id,
                });
            }
        }

        readCounts["OriginId"] = found;
        if (withoutSource > 0)
        {
            readCounts["OriginId without source"] = withoutSource;
        }

        return list;
    }

    private static string SourceName(string origin)
    {
        if (origin.Contains("tvsub", StringComparison.OrdinalIgnoreCase))
        {
            return SourceStore.TvSubtitles;
        }

        if (origin.Contains("movie", StringComparison.OrdinalIgnoreCase)
            || origin.Contains("msub", StringComparison.OrdinalIgnoreCase))
        {
            return SourceStore.MovieSubtitles;
        }

        return SourceStore.Subdl;
    }

    private static List<MatrixRow> ReadMatrix(SqliteConnection conn, SqliteTransaction tx, Dictionary<string, int> readCounts)
    {
        var rows = new List<MatrixRow>();
        string column(string name) => ColumnExists(conn, "source_matrix", name) ? name : "NULL";

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "SELECT " + column("Id") + ", " + column("MediaHash") + ", " + column("ImdbId") + ", "
            + column("Source") + ", " + column("Kind") + ", " + column("Language") + ", " + column("Season") + ", "
            + column("SubPos") + ", " + column("HearingImpaired") + ", " + column("ClosedAt") + ", "
            + column("Fingerprint") + ", " + column("MtimeUnix") + ", " + column("SourceId") + ", "
            + column("UploadId") + ", " + column("RefusalReason") + ", " + column("RefusedAt") + ", "
            + column("RefusalSignature") + " FROM source_matrix;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            rows.Add(new MatrixRow
            {
                Id = Text(r, 0) ?? string.Empty,
                MediaHash = Text(r, 1) ?? string.Empty,
                ImdbId = Text(r, 2) ?? string.Empty,
                Source = Text(r, 3) ?? SourceStore.Subdl,
                Kind = Text(r, 4) ?? MarkKind.Track,
                Language = SourceStore.Normalise(Text(r, 5)),
                Season = Int(r, 6),
                SubPos = Int(r, 7),
                HearingImpaired = Bool(r, 8),
                ClosedAt = Moment(Text(r, 9)),
                Fingerprint = Text(r, 10),
                MtimeUnix = Int64(r, 11),
                SourceId = Text(r, 12),
                UploadId = Text(r, 13),
                RefusalReason = Text(r, 14),
                RefusedAt = Moment(Text(r, 15)),
                RefusalSignature = Text(r, 16),
            });
        }

        readCounts["source_matrix"] = rows.Count;
        return rows;
    }

    private static List<CandidateRow> ReadRejectedCandidates(
        SqliteConnection conn, SqliteTransaction tx, Dictionary<string, int> readCounts)
    {
        var list = new List<CandidateRow>();
        string column(string name) => ColumnExists(conn, "rejected_candidates", name) ? name : "NULL";

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "SELECT " + column("ItemId") + ", " + column("Language") + ", " + column("SubdlId") + ", "
            + column("Reason") + ", " + column("NId") + ", " + column("ReleaseName") + ", " + column("Finding") + ", "
            + column("Kind") + ", " + column("ReportedUtc") + ", " + column("Updated") + " FROM rejected_candidates;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new CandidateRow
            {
                ItemId = Text(r, 0) ?? string.Empty,
                Language = Text(r, 1) ?? string.Empty,
                SubdlId = Text(r, 2) ?? string.Empty,
                Reason = Text(r, 3) ?? string.Empty,
                NId = Text(r, 4) ?? string.Empty,
                ReleaseName = Text(r, 5) ?? string.Empty,
                Finding = Text(r, 6) ?? string.Empty,
                Kind = Text(r, 7) ?? "qa",
                ReportedUtc = Moment(Text(r, 8)),
                Updated = Moment(Text(r, 9)) ?? DateTime.UtcNow,
            });
        }

        readCounts["rejected_candidates"] = list.Count;
        return list;
    }

    /// <summary>
    /// Resolve the marks of the old matrix into verdicts and evidence. The SUBJECT is the identifier itself:
    /// a track via its file and position, a file via its hash, a pack via
    /// (series, season, language, variant, source).
    /// </summary>
    private static (List<UploadRow> Uploads, List<ReferenceRow> References, int Unplaced) ResolveMatrix(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<MatrixRow> previous,
        List<ReferenceRow> isPresent,
        Dictionary<string, int> readCounts)
    {
        var uploads = new Dictionary<string, UploadRow>(StringComparer.Ordinal);
        var references = isPresent.ToDictionary(r => r.Key, r => r, StringComparer.Ordinal);

        var files = new Dictionary<string, (string FileId, string? ImdbId, int? Season, string? ItemId, string? SdId)>(StringComparer.OrdinalIgnoreCase);
        var trackList = new List<(string FileId, int SubPos, string TrackId, string Language, bool Hi)>();
        var row = new List<(string FileId, string TrackId, string Language, bool Hi)>();
        var packs = new List<(string PackId, string ImdbId, int Season, string Language, bool Hi, string Source)>();

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT FileId, OsHash, ImdbId, Season, JellyfinItemId, SdId FROM file;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string? hash = Text(r, 1);
                if (!string.IsNullOrEmpty(hash) && !files.ContainsKey(hash!))
                {
                    files[hash!] = (Text(r, 0) ?? string.Empty, Text(r, 2), Int(r, 3), Text(r, 4), Text(r, 5));
                }
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            // ST-20: the file stands IN the track id; a column `FileId` no longer exists.
            cmd.CommandText = "SELECT TrackId, SubPos, Language, HearingImpaired FROM track;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string id = Text(r, 0) ?? string.Empty;
                trackList.Add((ScribeIds.FileOf(id), Int(r, 1) ?? 0, id,
                    SourceStore.Normalise(Text(r, 2)), Bool(r, 3) ?? false));
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT TrackId, Language, HearingImpaired FROM sidecar;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string id = Text(r, 0) ?? string.Empty;
                row.Add((ScribeIds.FileOf(id), id, SourceStore.Normalise(Text(r, 1)), Bool(r, 2) ?? false));
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT PackId, ImdbId, Season, Language, HearingImpaired, Source FROM pack;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                packs.Add((Text(r, 0) ?? string.Empty, Text(r, 1) ?? string.Empty, Int(r, 2) ?? 0,
                    SourceStore.Normalise(Text(r, 3)), Bool(r, 4) ?? false, Text(r, 5) ?? SourceStore.Subdl));
            }
        }

        int withoutSubject = 0;
        int merged = 0;

        foreach (var entry in previous)
        {
            var subjects = new List<string>();
            if (string.Equals(entry.Kind, MarkKind.Pack, StringComparison.Ordinal))
            {
                var hit = packs.FirstOrDefault(p =>
                    string.Equals(p.ImdbId, entry.ImdbId, StringComparison.Ordinal)
                    && p.Season == (entry.Season ?? 0)
                    && string.Equals(p.Language, entry.Language, StringComparison.Ordinal)
                    && p.Hi == (entry.HearingImpaired ?? false)
                    && string.Equals(p.Source, entry.Source, StringComparison.Ordinal));
                if (!string.IsNullOrEmpty(hit.PackId))
                {
                    subjects.Add(hit.PackId);
                }
            }
            else
            {
                if (!files.TryGetValue(entry.MediaHash, out var file))
                {
                    withoutSubject++;
                    continue;
                }

                if (string.Equals(entry.Kind, MarkKind.File, StringComparison.Ordinal))
                {
                    subjects.Add(file.FileId);
                }
                else if (entry.SubPos == SourceStore.SidecarPosition)
                {
                    // ST-21: a sidecar carries the fixed position −1. Several sidecars of the same
                    // language are ONE case for the source — the mark applies to all of them, and therefore
                    // each of them gets the evidence.
                    subjects.AddRange(row
                        .Where(s => string.Equals(s.FileId, file.FileId, StringComparison.Ordinal)
                                    && string.Equals(s.Language, entry.Language, StringComparison.Ordinal)
                                    && s.Hi == (entry.HearingImpaired ?? false))
                        .Select(s => s.TrackId));
                }
                else if (entry.SubPos.HasValue)
                {
                    // A track is unique via (file, position) — its own address.
                    var trackRow = trackList.FirstOrDefault(t =>
                        string.Equals(t.FileId, file.FileId, StringComparison.Ordinal) && t.SubPos == entry.SubPos!.Value);
                    if (!string.IsNullOrEmpty(trackRow.TrackId))
                    {
                        subjects.Add(trackRow.TrackId);
                    }
                }
                else
                {
                    // A pair-wide mark from schema 19/20 (without position) applies to EVERY track of the
                    // pair — otherwise the verdicts of such a file would be invisible after the ascent.
                    subjects.AddRange(trackList
                        .Where(t => string.Equals(t.FileId, file.FileId, StringComparison.Ordinal)
                                    && string.Equals(t.Language, entry.Language, StringComparison.Ordinal)
                                    && t.Hi == (entry.HearingImpaired ?? false))
                        .Select(t => t.TrackId));
                    subjects.AddRange(row
                        .Where(s => string.Equals(s.FileId, file.FileId, StringComparison.Ordinal)
                                    && string.Equals(s.Language, entry.Language, StringComparison.Ordinal)
                                    && s.Hi == (entry.HearingImpaired ?? false))
                        .Select(s => s.TrackId));
                }
            }

            if (subjects.Count == 0)
            {
                withoutSubject++;
                continue;
            }

            bool hasVerdict = entry.ClosedAt != null || entry.RefusedAt != null || entry.RefusalReason != null
                             || entry.RefusalSignature != null || entry.Fingerprint != null || entry.MtimeUnix != null;
            bool hasId = !string.IsNullOrEmpty(entry.SourceId) || !string.IsNullOrEmpty(entry.UploadId);

            foreach (string subject in subjects.Distinct(StringComparer.Ordinal))
            {
                if (hasVerdict)
                {
                    string key = subject + "|" + entry.Source;
                    if (!uploads.TryGetValue(key, out var upload))
                    {
                        upload = new UploadRow { SubjectId = subject, Source = entry.Source };
                        uploads[key] = upload;
                    }

                    // A later value of the same cell does not overwrite one that is set: the rows are
                    // read in the order in which they were written.
                    upload.UploadedAt ??= entry.ClosedAt;
                    upload.RefusedAt ??= entry.RefusedAt;
                    upload.RefusedReason ??= entry.RefusalReason;
                    upload.RefusalSignature ??= entry.RefusalSignature;
                    upload.Fingerprint ??= entry.Fingerprint;
                    upload.MtimeUnix ??= entry.MtimeUnix;
                }

                if (hasId)
                {
                    string key = subject + "|" + entry.Source;
                    if (!references.TryGetValue(key, out var reference))
                    {
                        reference = new ReferenceRow { SubjectId = subject, Source = entry.Source };
                        references[key] = reference;
                    }

                    // Two marks with DIFFERENT identifiers for the same subject and the same source exist
                    // in the old matrix (a fetch id and a submit id of the same submission are
                    // two number circles, UP-14) — they go into the two cells of the one piece of evidence. If
                    // a third identifier no longer fits in, it is COUNTED, not silently discarded.
                    if (!string.IsNullOrEmpty(entry.SourceId))
                    {
                        if (reference.DownloadSourceId == null)
                        {
                            reference.DownloadSourceId = entry.SourceId;
                        }
                        else if (!string.Equals(reference.DownloadSourceId, entry.SourceId, StringComparison.Ordinal)
                                 && string.IsNullOrEmpty(reference.UploadedId))
                        {
                            reference.UploadedId = entry.SourceId;
                        }
                        else if (!string.Equals(reference.DownloadSourceId, entry.SourceId, StringComparison.Ordinal)
                                 && !string.Equals(reference.UploadedId, entry.SourceId, StringComparison.Ordinal))
                        {
                            merged++;
                        }
                    }

                    if (!string.IsNullOrEmpty(entry.UploadId))
                    {
                        if (reference.UploadedId == null)
                        {
                            reference.UploadedId = entry.UploadId;
                        }
                        else if (!string.Equals(reference.UploadedId, entry.UploadId, StringComparison.Ordinal)
                                 && string.IsNullOrEmpty(reference.DownloadSourceId))
                        {
                            reference.DownloadSourceId = entry.UploadId;
                        }
                        else if (!string.Equals(reference.UploadedId, entry.UploadId, StringComparison.Ordinal)
                                 && !string.Equals(reference.DownloadSourceId, entry.UploadId, StringComparison.Ordinal))
                        {
                            merged++;
                        }
                    }
                }
            }
        }

        readCounts["source_matrix without subject"] = withoutSubject;
        readCounts["source_matrix merged"] = merged;
        return (uploads.Values.ToList(), references.Values.ToList(), withoutSubject);
    }

    /// <summary>
    /// Resolve the discarded candidates of the download side into bad downloads. The subject is the
    /// file of the Jellyfin item; if it is missing, a row without a path is created — the same rule as for
    /// a track without a file ("no mark without a subject").
    /// </summary>
    private static List<BadAppleRow> ResolveBadApples(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<CandidateRow> previous,
        Dictionary<string, int> readCounts,
        ref int withoutSubject)
    {
        var list = new Dictionary<string, BadAppleRow>(StringComparer.Ordinal);
        if (previous.Count == 0)
        {
            return new List<BadAppleRow>();
        }

        var fileOfItem = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT FileId, JellyfinItemId FROM file WHERE JellyfinItemId IS NOT NULL AND JellyfinItemId <> '';";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string? item = Text(r, 1);
                if (!string.IsNullOrEmpty(item) && !fileOfItem.ContainsKey(item!))
                {
                    fileOfItem[item!] = Text(r, 0) ?? string.Empty;
                }
            }
        }

        var fresh = new List<(string FileId, string ItemId)>();
        foreach (var row in previous)
        {
            if (string.IsNullOrWhiteSpace(row.ItemId) || string.IsNullOrWhiteSpace(row.SubdlId))
            {
                withoutSubject++;
                continue;
            }

            if (!fileOfItem.TryGetValue(row.ItemId, out string? subject) || string.IsNullOrEmpty(subject))
            {
                // The file is (still) missing — the row gets one of its own so that the report has an address.
                // It is a file without a path and without a hash: findable via its item id.
                string fileId = ScribeIds.FileIdOf(ScribeIds.NewFileId(
                    id => fresh.Any(n => n.FileId == ScribeIds.FileIdOf(id))
                          || fileOfItem.ContainsValue(ScribeIds.FileIdOf(id))));
                fresh.Add((fileId, row.ItemId));
                fileOfItem[row.ItemId] = fileId;
                subject = fileId;
            }

            var target = new BadAppleRow
            {
                SubjectId = subject!,
                Source = SourceStore.Subdl,
                SourceId = row.SubdlId,
                Language = row.Language.ToUpperInvariant(),
                Reason = row.Reason,
                Finding = row.Finding,
                NId = row.NId,
                ReleaseName = row.ReleaseName,
                Kind = string.IsNullOrEmpty(row.Kind) ? "qa" : row.Kind,
                ReportedAt = row.ReportedUtc,
            };

            list[target.Key] = target;
        }

        // The files for items without a row first, so that the mark has a subject.
        foreach (var (fileId, itemId) in fresh)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO file (FileId, JellyfinItemId, IsSeries, Created, LastSeen) "
                + "VALUES ($id, $item, 0, $now, $now);";
            cmd.Parameters.AddWithValue("$id", fileId);
            cmd.Parameters.AddWithValue("$item", itemId);
            cmd.Parameters.AddWithValue("$now", Iso(DateTime.UtcNow));
            cmd.ExecuteNonQuery();
        }

        if (fresh.Count > 0)
        {
            readCounts["rejected_candidates without file"] = fresh.Count;
        }

        return list.Values.ToList();
    }

    /// <summary>
    /// ST-19: read the MEMBERSHIP of the containers from the field <c>track.PackId</c> that the file carried up to
    /// schema 22. A track belongs to the container that tends its LANGUAGE and variant — not to
    /// the one of its file.
    /// </summary>
    /// <param name="conn">Open connection on the old file.</param>
    /// <param name="tx">The migration transaction.</param>
    /// <returns>Pack id and (new) track id of every member.</returns>
    private static List<(string PackId, string TrackId)> ReadMembership22(SqliteConnection conn, SqliteTransaction tx)
    {
        var list = new List<(string, string)>();
        if (!TableExists(conn, "track") || !ColumnExists(conn, "track", "PackId"))
        {
            return list;
        }

        var files = new Dictionary<string, (string? ImdbId, int? Season, int? Episode)>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT FileId, ImdbId, Season, Episode FROM file;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                // ST-20: the old column carries the naked segment — the key is the FILE id.
                files[ScribeIds.FileIdOf(Text(r, 0))] = (Text(r, 1), Int(r, 2), Int(r, 3));
            }
        }

        var packs = new List<PackEntity>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT PackId, ImdbId, Season, Language, HearingImpaired, Episodes, Source FROM pack;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                packs.Add(new PackEntity
                {
                    PackId = Text(r, 0) ?? string.Empty,
                    ImdbId = Text(r, 1) ?? string.Empty,
                    Season = Int(r, 2) ?? 0,
                    Language = Text(r, 3) ?? string.Empty,
                    HearingImpaired = Bool(r, 4),
                    Episodes = Text(r, 5) ?? string.Empty,
                    Source = Text(r, 6) ?? SourceStore.Subdl,
                });
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT TrackId, FileId, Language, HearingImpaired FROM track;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string previous = Text(r, 0) ?? string.Empty;
                string fileOld = Text(r, 1) ?? string.Empty;
                string file = ScribeIds.FileIdOf(fileOld);
                files.TryGetValue(file, out var row);
                var fileRow = new FileEntity
                {
                    FileId = file,
                    ImdbId = row.ImdbId,
                    Season = row.Season,
                    Episode = row.Episode,
                };

                string? packId = SourceStore.PackForTrack(
                    fileRow, SourceStore.Normalise(Text(r, 2)), Bool(r, 3) ?? false, packs);
                if (!string.IsNullOrEmpty(packId))
                {
                    // The pack id from the row is already the full form (`[xxxx]`) at 22, with a
                    // hand inventory a naked segment — both become the same id.
                    string packSubject = ScribeIds.IsPackId(packId)
                        ? packId!
                        : ScribeIds.PackIdOf(packId);
                    list.Add((packSubject, ScribeIds.TrackIdOf(file, previous)));
                }
            }
        }

        return list;
    }

    /// <summary>
    /// ST-20/ST-19: bring the four entity tables of a file from schema 22 into the new shape.
    /// <para>
    /// WHY REBUILD AND NOT TRIM: <c>track</c> and <c>sidecar</c> carried their file in a
    /// column of their own, and that was part of the primary key — SQLite refuses to remove a
    /// key column ("cannot drop PRIMARY KEY column"). So: rename the old table, create the new one in the
    /// target shape, write every row across with its READABLE identifier, drop the old one,
    /// recreate the indexes. The SEGMENTS stay unchanged in this — an identifier that only gets a mark
    /// is the same identifier.
    /// </para>
    /// </summary>
    /// <returns>The pieces of evidence that arise from the column <c>OriginId</c> (ST-19).</returns>
    private static List<ReferenceRow> RebuildEntityTables(
        SqliteConnection conn, SqliteTransaction tx, Dictionary<string, int> readCounts, ILogger? logger)
    {
        var proofs = new List<ReferenceRow>();
        int withoutSource = 0;

        // ---------------------------------------------------------------- track
        if (TableExists(conn, "track") && ColumnExists(conn, "track", "FileId"))
        {
            var previous = ReadTracks(conn, "track", tx, out var fileColumn);
            Execute(conn, tx, "ALTER TABLE track RENAME TO track_alt;");
            Execute(conn, tx, ScribeDbContext.TrackTableDdl);
            foreach (var t in previous)
            {
                string segment = ScribeIds.TrackPartOf(t.TrackId);
                if (string.IsNullOrEmpty(segment))
                {
                    segment = t.TrackId;
                }

                // ST-20: the old column carries the naked segment ("yyyyy"), the id needs the mark.
                t.TrackId = ScribeIds.TrackIdOf(ScribeIds.FileIdOf(t.FileColumn), segment);
                InsertTrack(conn, tx, t);
                proofs.AddRange(OriginProof(t.Origin, t.OriginId, t.TrackId, ref withoutSource));
            }

            Execute(conn, tx, "DROP TABLE track_alt;");
            readCounts["track rebuilt"] = previous.Count;
        }

        // ---------------------------------------------------------------- sidecar
        if (TableExists(conn, "sidecar") && ColumnExists(conn, "sidecar", "FileId"))
        {
            var previous = ReadSidecars(conn, tx, out _);
            Execute(conn, tx, "ALTER TABLE sidecar RENAME TO sidecar_alt;");
            Execute(conn, tx, ScribeDbContext.SidecarTableDdl);
            foreach (var s in previous)
            {
                string segment = ScribeIds.TrackPartOf(s.TrackId);
                if (string.IsNullOrEmpty(segment))
                {
                    segment = s.TrackId;
                }

                s.TrackId = ScribeIds.SidecarIdOf(ScribeIds.FileIdOf(s.FileColumn), segment);
                InsertSidecar(conn, tx, s);
                proofs.AddRange(OriginProof(s.Origin, s.OriginId, s.TrackId, ref withoutSource));
            }

            Execute(conn, tx, "DROP TABLE sidecar_alt;");
            readCounts["sidecar rebuilt"] = previous.Count;
        }

        // ---------------------------------------------------------------- file and pack: only the id
        foreach (var (table, column) in new[] { ("file", "FileId"), ("pack", "PackId") })
        {
            if (!TableExists(conn, table))
            {
                continue;
            }

            var pairs = new List<(string Previous, string New)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT " + column + " FROM " + table + ";";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string value = Text(r, 0) ?? string.Empty;
                    pairs.Add((value, table == "file" ? ScribeIds.FileIdOf(value) : ScribeIds.PackIdOf(value)));
                }
            }

            foreach (var (previous, fresh) in pairs)
            {
                if (previous != fresh)
                {
                    Execute(conn, tx, "UPDATE " + table + " SET " + column + " = '" + fresh + "' WHERE " + column + " = '" + previous + "';");
                }
            }

            readCounts[table + " id new"] = pairs.Count;
        }

        if (withoutSource > 0)
        {
            readCounts["OriginId without source"] = withoutSource;
        }

        logger?.LogInformation(
            "[Sub Scribe] data file: {Tracks} track row(s) and {Sidecars} sidecar row(s) rebuilt in the readable id form (ST-20).",
            readCounts.TryGetValue("track rebuilt", out int tr) ? tr : 0,
            readCounts.TryGetValue("sidecar rebuilt", out int sc) ? sc : 0);

        // The indexes of the new tables (the old ones fell with their table).
        foreach (string index in ScribeDbContext.IdModelIndexDdl)
        {
            if (index.Contains("ON track_alt", StringComparison.Ordinal)
                || index.Contains("ON sidecar_alt", StringComparison.Ordinal))
            {
                continue;
            }

            Execute(conn, tx, index);
        }

        return proofs;
    }

    /// <summary>ST-19: an <c>OriginId</c> as evidence — or counted as "without source".</summary>
    private static IEnumerable<ReferenceRow> OriginProof(
        string? origin, string? originId, string subject, ref int withoutSource)
    {
        if (string.IsNullOrWhiteSpace(originId))
        {
            return Array.Empty<ReferenceRow>();
        }

        if (string.IsNullOrWhiteSpace(origin))
        {
            withoutSource++;
            return Array.Empty<ReferenceRow>();
        }

        return new[]
        {
            new ReferenceRow
            {
                SubjectId = subject,
                Source = SourceName(origin!),
                DownloadSourceId = originId,
            },
        };
    }


    // ---------------------------------------------------------------- Write new rows

    private static void InsertPack(
        SqliteConnection conn, SqliteTransaction tx, PackRow p, (string? Fingerprint, long? MtimeUnix) sig)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT INTO pack (PackId, SeasonKey, Source, ImdbId, TmdbId, Season, Language, HearingImpaired, "
            + "ReleaseName, Signature, MtimeUnix, EpisodeCount, Episodes, AbsorbedIds, Created, Updated) "
            + "VALUES ($pack, $key, $source, $imdb, NULL, $season, $lang, $hi, $release, $sig, $mtime, $count, "
            + "$eps, $absorbed, $created, $updated);";
        cmd.Parameters.AddWithValue("$pack", p.PackId);
        cmd.Parameters.AddWithValue("$key", p.SeasonKey);
        cmd.Parameters.AddWithValue("$source", p.Source);
        cmd.Parameters.AddWithValue("$imdb", p.ImdbId);
        cmd.Parameters.AddWithValue("$season", p.Season);
        cmd.Parameters.AddWithValue("$lang", p.Language);
        cmd.Parameters.AddWithValue("$hi", p.HearingImpaired.HasValue ? (p.HearingImpaired.Value ? 1 : 0) : DBNull.Value);
        cmd.Parameters.AddWithValue("$release", (object?)p.ReleaseName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sig", (object?)sig.Fingerprint ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$mtime", sig.MtimeUnix.HasValue ? sig.MtimeUnix.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$count", p.Episodes.Split(',', StringSplitOptions.RemoveEmptyEntries).Length);
        cmd.Parameters.AddWithValue("$eps", p.Episodes);
        cmd.Parameters.AddWithValue("$absorbed", (object?)p.AbsorbedIds ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", Iso(p.Created));
        cmd.Parameters.AddWithValue("$updated", Iso(p.Updated));
        cmd.ExecuteNonQuery();
    }

    private static void InsertFile(SqliteConnection conn, SqliteTransaction tx, FileRow f)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT INTO file (FileId, OsHash, FileName, Size, MtimeUnix, Path, JellyfinItemId, ImdbId, TmdbId, "
            + "TvstShowId, MsubMovieId, SdId, IsSeries, Season, Episode, LanguagesAvailable, SubtitlesUploadedAt, "
            + "LastSearchUtc, LastSearchLanguages, LastSearchEmptyUtc, Created, LastSeen) "
            + "VALUES ($file, $hash, $name, NULL, NULL, $path, $item, $imdb, $tmdb, $tvst, $msub, $sd, "
            + "$series, $season, $episode, $langs, $uploaded, $search, $searchLang, $searchEmpty, $created, $seen);";
        cmd.Parameters.AddWithValue("$file", f.FileId);
        cmd.Parameters.AddWithValue("$hash", (object?)f.OsHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$name", (object?)f.FileName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$path", (object?)f.Path ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$item", (object?)f.JellyfinItemId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$imdb", (object?)f.ImdbId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$tmdb", (object?)f.TmdbId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$tvst", (object?)f.TvstShowId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$msub", (object?)f.MsubMovieId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sd", (object?)f.SdId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$series", f.IsSeries ? 1 : 0);
        cmd.Parameters.AddWithValue("$season", (object?)f.Season ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$episode", (object?)f.Episode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$langs", (object?)f.LanguagesAvailable ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$uploaded", NullableIso(f.SubtitlesUploadedAt));
        cmd.Parameters.AddWithValue("$search", NullableIso(f.LastSearchUtc));
        cmd.Parameters.AddWithValue("$searchLang", (object?)f.LastSearchLanguages ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$searchEmpty", NullableIso(f.LastSearchEmptyUtc));
        cmd.Parameters.AddWithValue("$created", Iso(f.Created));
        cmd.Parameters.AddWithValue("$seen", Iso(f.LastSeen));
        cmd.ExecuteNonQuery();
    }

    private static void InsertTrack(SqliteConnection conn, SqliteTransaction tx, TrackRow t)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT INTO track (TrackId, TrackNumber, MediaHash, SubPos, Language, HearingImpaired, Forced, "
            + "ContentHash, Status, Reason, StatusAt, Origin, DetectionAttemptedAt, DetectionOutcome, Created, LastSeen) "
            + "VALUES ($track, $number, $hash, $pos, $lang, $hi, $forced, $content, $status, $reason, $statusAt, "
            + "$origin, $detectAt, $detectOutcome, $created, $seen);";
        cmd.Parameters.AddWithValue("$track", t.TrackId);
        cmd.Parameters.AddWithValue("$number", t.TrackNumber);
        cmd.Parameters.AddWithValue("$hash", t.MediaHash);
        cmd.Parameters.AddWithValue("$pos", t.SubPos);
        cmd.Parameters.AddWithValue("$lang", t.Language);
        cmd.Parameters.AddWithValue("$hi", t.HearingImpaired.HasValue ? (t.HearingImpaired.Value ? 1 : 0) : DBNull.Value);
        cmd.Parameters.AddWithValue("$forced", t.Forced.HasValue ? (t.Forced.Value ? 1 : 0) : DBNull.Value);
        cmd.Parameters.AddWithValue("$content", (object?)t.ContentHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", t.Status);
        cmd.Parameters.AddWithValue("$reason", (object?)t.Reason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$statusAt", Iso(t.StatusAt));
        cmd.Parameters.AddWithValue("$origin", (object?)t.Origin ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$detectAt", NullableIso(t.DetectionAttemptedAt));
        cmd.Parameters.AddWithValue("$detectOutcome", (object?)t.DetectionOutcome ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", Iso(t.Created));
        cmd.Parameters.AddWithValue("$seen", Iso(t.LastSeen));
        cmd.ExecuteNonQuery();
    }

    private static void InsertSidecar(SqliteConnection conn, SqliteTransaction tx, SidecarRow s)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            // ST-21: no PackId — a sidecar is `0000-yyyyy-&zzz`.
            "INSERT INTO sidecar (TrackId, TrackNumber, MediaHash, ContentHash, FileName, Path, "
            + "Language, HearingImpaired, Forced, Status, Reason, StatusAt, Origin, ImdbId, TmdbId, IsSeries, Season, "
            + "Episode, Created, LastSeen) "
            + "VALUES ($track, $number, $hash, $content, $name, $path, $lang, $hi, $forced, $status, "
            + "$reason, $statusAt, $origin, $imdb, $tmdb, $series, $season, $episode, $created, $seen);";
        cmd.Parameters.AddWithValue("$track", s.TrackId);
        cmd.Parameters.AddWithValue("$number", s.TrackNumber);
        cmd.Parameters.AddWithValue("$hash", s.MediaHash);
        cmd.Parameters.AddWithValue("$content", (object?)s.ContentHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$name", (object?)s.FileName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$path", (object?)s.Path ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lang", s.Language);
        cmd.Parameters.AddWithValue("$hi", s.HearingImpaired.HasValue ? (s.HearingImpaired.Value ? 1 : 0) : DBNull.Value);
        cmd.Parameters.AddWithValue("$forced", s.Forced.HasValue ? (s.Forced.Value ? 1 : 0) : DBNull.Value);
        cmd.Parameters.AddWithValue("$status", s.Status);
        cmd.Parameters.AddWithValue("$reason", (object?)s.Reason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$statusAt", Iso(s.StatusAt));
        cmd.Parameters.AddWithValue("$origin", (object?)s.Origin ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$imdb", (object?)s.ImdbId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$tmdb", (object?)s.TmdbId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$series", s.IsSeries ? 1 : 0);
        cmd.Parameters.AddWithValue("$season", (object?)s.Season ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$episode", (object?)s.Episode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", Iso(s.Created));
        cmd.Parameters.AddWithValue("$seen", Iso(s.LastSeen));
        cmd.ExecuteNonQuery();
    }

    private static void InsertPackTrack(SqliteConnection conn, SqliteTransaction tx, PackTrackRow m)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO pack_track (PackId, TrackId, Added) VALUES ($pack, $track, $added);";
        cmd.Parameters.AddWithValue("$pack", m.PackId);
        cmd.Parameters.AddWithValue("$track", m.TrackId);
        cmd.Parameters.AddWithValue("$added", Iso(DateTime.UtcNow));
        cmd.ExecuteNonQuery();
    }

    private static void InsertUpload(SqliteConnection conn, SqliteTransaction tx, UploadRow u)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT INTO upload (SubjectId, Source, UploadedAt, RefusedAt, RefusedReason, RefusalSignature, "
            + "Fingerprint, MtimeUnix, Written) VALUES ($subject, $source, $uploaded, $refusedAt, $reason, $signature, "
            + "$fingerprint, $mtime, $written);";
        cmd.Parameters.AddWithValue("$subject", u.SubjectId);
        cmd.Parameters.AddWithValue("$source", u.Source);
        cmd.Parameters.AddWithValue("$uploaded", NullableIso(u.UploadedAt));
        cmd.Parameters.AddWithValue("$refusedAt", NullableIso(u.RefusedAt));
        cmd.Parameters.AddWithValue("$reason", (object?)u.RefusedReason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$signature", (object?)u.RefusalSignature ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$fingerprint", (object?)u.Fingerprint ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$mtime", u.MtimeUnix.HasValue ? u.MtimeUnix.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$written", Iso(DateTime.UtcNow));
        cmd.ExecuteNonQuery();
    }

    private static void InsertReference(SqliteConnection conn, SqliteTransaction tx, ReferenceRow r)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT INTO reference (SubjectId, Source, DownloadSourceId, UploadedId, ItemId, SdId, Url, Written) "
            + "VALUES ($subject, $source, $download, $uploaded, $item, $sd, NULL, $written);";
        cmd.Parameters.AddWithValue("$subject", r.SubjectId);
        cmd.Parameters.AddWithValue("$source", r.Source);
        cmd.Parameters.AddWithValue("$download", (object?)r.DownloadSourceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$uploaded", (object?)r.UploadedId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$item", (object?)r.ItemId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sd", (object?)r.SdId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$written", Iso(DateTime.UtcNow));
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// ST-36: extend the key of <c>badapple</c> by <c>Member</c> — SQLite cannot
    /// change a primary key, so the table is rebuilt.
    /// <para>
    /// The way: rename the old table, create it anew from the CURRENT DDL, copy the rows back
    /// with <c>Member = ''</c> (a row from schema 23 knew no sub — the foreign entry
    /// WAS the sub), drop the old one. <c>ReportState</c> and <c>Written</c> are copied langs and
    /// not re-derived: they are the state of the row, not its shape. The indexes fall with the
    /// old table and are laid anew only AFTER that — as long as they hang on <c>badapple_alt</c>, their
    /// names are taken and a <c>CREATE INDEX IF NOT EXISTS</c> would be a silent failure.
    /// </para>
    /// <para>
    /// The caller makes it idempotent: it asks <c>PRAGMA table_info</c> for <c>Member</c> beforehand. If
    /// something fails here, the transaction rolls back and the next start catches up on the rebuild.
    /// </para>
    /// </summary>
    /// <param name="conn">Open connection on the data file.</param>
    /// <param name="tx">The migration transaction — this whole rebuild rolls back with it.</param>
    /// <returns>How many rows were taken over.</returns>
    private static int RebuildBadApple(SqliteConnection conn, SqliteTransaction tx)
    {
        Execute(conn, tx, "ALTER TABLE badapple RENAME TO badapple_alt;");
        Execute(conn, tx, ScribeDbContext.BadAppleTableDdl);

        int copied;
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO badapple (SubjectId, Source, SourceId, Member, Language, Reason, Finding, NId, "
                + "ReleaseName, Kind, ReportedAt, ReportState, Written) "
                + "SELECT SubjectId, Source, SourceId, '', Language, Reason, Finding, NId, ReleaseName, Kind, "
                + "ReportedAt, ReportState, Written FROM badapple_alt;";
            copied = cmd.ExecuteNonQuery();
        }

        Execute(conn, tx, "DROP TABLE badapple_alt;");
        foreach (string index in ScribeDbContext.SourceTableIndexDdl)
        {
            Execute(conn, tx, index);
        }

        return copied;
    }

    private static void InsertBadApple(SqliteConnection conn, SqliteTransaction tx, BadAppleRow b)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT INTO badapple (SubjectId, Source, SourceId, Member, Language, Reason, Finding, NId, ReleaseName, Kind, "
            + "ReportedAt, ReportState, Written) VALUES ($subject, $source, $sourceId, $member, $lang, $reason, $finding, $nid, "
            + "$release, $kind, $reported, $state, $written);";
        cmd.Parameters.AddWithValue("$subject", b.SubjectId);
        cmd.Parameters.AddWithValue("$source", b.Source);
        cmd.Parameters.AddWithValue("$sourceId", b.SourceId);
        cmd.Parameters.AddWithValue("$member", b.Member);
        cmd.Parameters.AddWithValue("$lang", b.Language);
        cmd.Parameters.AddWithValue("$reason", b.Reason);
        cmd.Parameters.AddWithValue("$finding", b.Finding);
        cmd.Parameters.AddWithValue("$nid", b.NId);
        cmd.Parameters.AddWithValue("$release", b.ReleaseName);
        cmd.Parameters.AddWithValue("$kind", b.Kind);
        cmd.Parameters.AddWithValue("$reported", NullableIso(b.ReportedAt));
        cmd.Parameters.AddWithValue("$state", b.ReportedAt.HasValue
            ? BadAppleEntity.ReportStateReported
            : BadAppleEntity.ReportStateOpen);
        cmd.Parameters.AddWithValue("$written", Iso(DateTime.UtcNow));
        cmd.ExecuteNonQuery();
    }

    // ---------------------------------------------------------------- Werkzeug

    private static void Execute(SqliteConnection conn, SqliteTransaction tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        try
        {
            cmd.ExecuteNonQuery();
        }
        catch (SqliteException ex)
        {
            // The statement belongs in the message: "SQLite Error 1" alone tells nobody WHICH statement
            // did not go through, and a migration run that cannot be diagnosed gets guessed at.
            throw new InvalidOperationException("statement failed: " + sql, ex);
        }
    }

    private static string? Text(SqliteDataReader r, int i)
        => i < 0 || r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);

    private static int? Int(SqliteDataReader r, int i)
        => i < 0 || r.IsDBNull(i) ? null : Convert.ToInt32(r.GetValue(i), CultureInfo.InvariantCulture);

    private static long? Int64(SqliteDataReader r, int i)
        => i < 0 || r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);

    private static bool? Bool(SqliteDataReader r, int i)
        => i < 0 || r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture) != 0;

    private static DateTime? Moment(string? text)
        => DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d) ? d : null;

    // The timestamps go into the file in the shape in which the store keeps them (the same one that
    // Microsoft.Data.Sqlite also writes for a DateTime). NO ToUniversalTime: a value read from the legacy
    // inventory is already UTC, and a second shift by the zone offset would be an error
    // that looks like a correct time (measured: one hour off on a CET host).
    private static object NullableIso(DateTime? moment)
        => moment.HasValue
            ? moment.Value.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture)
            : DBNull.Value;

    private static string Iso(DateTime? moment)
        => moment.HasValue
            ? moment.Value.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture)
            : string.Empty;

    private static bool TableExists(SqliteConnection conn, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $n;";
        cmd.Parameters.AddWithValue("$n", table);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    private static bool ColumnExists(SqliteConnection conn, string table, string column)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA table_info(" + table + ");";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void Checkpoint(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        cmd.ExecuteNonQuery();
    }
}
