// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version.
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the
// implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Data;

/// <summary>
/// ST-19/ST-19: the one-time import of the legacy data into the mark matrix — and the dropping of
/// the wide columns in the same transaction.
/// <para>
/// WHAT HAPPENS HERE, AND WHY BEFORE THE STORE IS OPENED: until schema 18 the marks stood as wide
/// columns on the rows (<c>SubdlUploadedAt</c>/<c>TvSubtitlesUploadedAt</c>/<c>MoviesubtitlesUploadedAt</c>
/// together with fetch and submission ids on <c>embeds</c> and <c>sidecars</c>, <c>CompleteSubdl</c>/
/// <c>CompleteTvSubtitles</c>/<c>CompleteMsub</c>/<c>CompleteSignature</c> on <c>media</c>, fingerprint
/// and rejection on <c>packs</c>). This class reads them ONCE, first backs up the whole file under
/// a timestamped name, writes one row per (medium, source, kind) into <c>source_matrix</c> and
/// REMOVES the legacy columns afterwards — in ONE transaction. So there are no two truths: what is
/// imported stands only in the matrix; the old state lives on solely in the backup file.
/// </para>
/// <para>
/// WHEN IT RUNS: when the file exists, a store is present (<c>meta</c> exists) and some
/// legacy column still stands in it. That is the honest condition — a run that aborts midway rolls
/// back and is caught up on the next start; an imported file has no legacy columns left and
/// does nothing (idempotent). The schema marker is NOT the condition.
/// </para>
/// <para>
/// WHY SQL AND NOT THE MODEL: the run works on a file that has an OLDER schema — its
/// tables may lack columns that today's model requires, and then every
/// <c>SELECT</c> through the model would fail. Every column is therefore asked for first
/// (<c>PRAGMA table_info</c>) and only read when it is there; everything else is <c>NULL</c>.
/// </para>
/// </summary>
public static class SourceMatrixMigration
{
    /// <summary>What the import run did.</summary>
    /// <param name="Ran">True when the matrix was filled by this call.</param>
    /// <param name="BackupPath">Path of the timestamped copy taken before the fill, else null.</param>
    /// <param name="Read">"source|kind" → number of OLD rows read for that kind.</param>
    /// <param name="Written">"source|kind" → number of matrix rows written for that kind.</param>
    /// <param name="Merged">How many old rows collapsed into an existing key (coarser grain).</param>
    /// <param name="IdsTaken">ST-19: how many values of the old <c>SubdlId</c> column went into the matrix.</param>
    /// <param name="MarksTaken">ST-19: how many rows of the old <c>source_marks</c> table went into the matrix.</param>
    /// <param name="MarksNew">ST-19: how many of those needed a NEW matrix row (the rest were already covered).</param>
    /// <param name="Unplaced">ST-19: old rows that had no anchor (no media hash / no owner row) — they live on in the backup only.</param>
    /// <param name="Conflicts">ST-19: values whose cell was already taken by a different id — kept, both reported.</param>
    public sealed record Outcome(
        bool Ran,
        string? BackupPath,
        IReadOnlyDictionary<string, int> Read,
        IReadOnlyDictionary<string, int> Written,
        int Merged,
        int IdsTaken = 0,
        int MarksTaken = 0,
        int Unplaced = 0,
        int Conflicts = 0,
        int MarksNew = 0);

    /// <summary>
    /// Runs the import. Runs BEFORE the store is opened and is the only path that takes over the old
    /// format in a WRITING way (ST-14).
    /// </summary>
    /// <param name="dbPath">Path of the live data file.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="backup">
    /// True to copy the file aside first. False only for the store a format switch just built: its
    /// PREVIOUS file is never deleted (SR-04) and is therefore the fallback by itself, so a second
    /// copy would only litter the data directory.
    /// </param>
    /// <returns>What was done — with the real counts per kind.</returns>
    public static Outcome Run(string dbPath, ILogger? logger, bool backup = true)
    {
        var empty = new Dictionary<string, int>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(dbPath) || !File.Exists(dbPath))
        {
            return new Outcome(false, null, empty, empty, 0);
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

            // No store (no meta table): nothing to import. An empty file that only just
            // came into being falls out here, and the construction below creates everything fresh.
            if (!TableExists(conn, "meta"))
            {
                return new Outcome(false, null, empty, empty, 0);
            }

            // ST-19: THE CONDITION IS THE CONTENT, NOT THE MARKER. As long as a wide
            // mark column stands anywhere, there is something to import; when all are gone, the run is done and a
            // second start does nothing (idempotent). That way an aborted run is also caught up on the next
            // start instead of counting as "done" forever.
            // ST-19: the same applies to the last two remnants of a second legacy set — the legacy table
            // `source_marks` and the id column `SubdlId` on `embeds`/`sidecars`. If one of them still stands,
            // there is something to import, even when all wide columns have long fallen (the path 20 → 21).
            var oldColumns = LegacyColumns(conn);
            bool marksTable = TableExists(conn, "source_marks");
            if (oldColumns.Count == 0 && !marksTable)
            {
                return new Outcome(false, null, empty, empty, 0);
            }

            // The old columns that exist at all — the rows are made from them.
            var rows = new Dictionary<string, SourceMatrixEntity>(StringComparer.Ordinal);
            var readCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            int oldRows = 0;

            oldRows += LeseSpuren(conn, "embeds", false, rows, readCounts);
            oldRows += LeseSpuren(conn, "sidecars", true, rows, readCounts);
            oldRows += ReadLegacyRows(conn, rows, readCounts);
            oldRows += LesePacks(conn, rows, readCounts);

            // ST-19: the two remnants that do NOT come from the wide columns. Reading happens BEFORE the
            // transaction (like everything else), writing happens inside it — after the fill, so that a
            // target row already stands and only its cell is filled.
            var idWerte = oldColumns.Any(a => a.Column == SubdlIdColumn)
                ? LeseSubdlIds(conn)
                : new List<LegacyIdValue>();
            var legacyMarks = marksTable ? LeseSourceMarks(conn) : new List<LegacyMark>();

            // BACKUP FIRST — before the first change to the file, and with the COMPLETE
            // legacy data in it (operator requirement 21.11.2026: "No duplicate data set … the
            // legacy data may continue to exist only as a safety copy"). A WAL remnant is folded in
            // beforehand, otherwise the copy lacks everything since the last checkpoint (ST-13).
            Checkpoint(conn);
            string? sicherung = null;
            if (backup)
            {
                sicherung = BackupPathFor(dbPath);
                File.Copy(dbPath, sicherung, overwrite: true);
            }

            // ONE transaction around creating, filling AND dropping the legacy columns: if the run aborts,
            // the file is unchanged — matrix as well as columns —, and the next start catches up.
            using var tx = conn.BeginTransaction();

            // Create table and indexes. The same DDL that the store itself uses — a table
            // that looks different here than there would be a store that nobody reads.
            using (var ddl = conn.CreateCommand())
            {
                ddl.Transaction = tx;
                ddl.CommandText = ScribeDbContext.SourceMatrixDdl;
                ddl.ExecuteNonQuery();
            }

            foreach (string index in ScribeDbContext.SourceMatrixIndexDdl)
            {
                using var ix = conn.CreateCommand();
                ix.Transaction = tx;
                ix.CommandText = index;
                ix.ExecuteNonQuery();
            }

            // A file from step A (schema 18) carries the table without the fields that step B/C
            // add. They are pulled along IN the transaction so that the INSERT below fits.
            EnsureMatrixColumns(conn, tx);

            // ST-19: a file from step A already carries the matrix — there ONE track mark stood per
            // pair (SubPos null). The import now derives the same verdicts PER POSITION from the
            // legacy columns; the pair-wide copy has to fall, otherwise every verdict would stand twice
            // (once wide, once per position) — the duplicate data set that ST-19 forbids.
            // Only when track legacy columns are there: otherwise there would be nothing from which the positions arise.
            // ST-19: the condition now names the MARK columns explicitly — `SubdlId` alone says
            // nothing about a position and must not clear away a pair-wide bridge from schema 19.
            if (oldColumns.Any(a => a.Table is "embeds" or "sidecars" && MarkColumns.Contains(a.Column)))
            {
                using var way = conn.CreateCommand();
                way.Transaction = tx;
                way.CommandText = "DELETE FROM source_matrix WHERE Kind IN ('track','track-hi') AND SubPos IS NULL;";
                way.ExecuteNonQuery();
            }

            int marks = rows.Count;
            int writtenCounts = Schreibe(conn, tx, rows.Values);

            // ST-19: the two remnants of the second legacy set move into the matrix FIRST — the id column
            // and the legacy table —, and only then do they fall. Order and transaction are the
            // whole rule: what has not arrived is not deleted.
            var (idsAdopted, idKonflikte) = AdoptSubdlIds(conn, tx, idWerte);
            var (marksAdopted, marksNew) = AdoptSourceMarks(conn, tx, legacyMarks);
            int unplatziert = idWerte.Count(w => w.Unplaced) + legacyMarks.Count(m => m.Unplaced);

            // ST-19: the legacy columns FALL — in the same transaction that wrote the marks.
            // After that every verdict exists exactly once: in `source_matrix`.
            var dropped = new List<string>();
            foreach (var (table, column) in oldColumns)
            {
                using var drop = conn.CreateCommand();
                drop.Transaction = tx;
                drop.CommandText = "ALTER TABLE " + table + " DROP COLUMN " + column + ";";
                drop.ExecuteNonQuery();
                dropped.Add(table + "." + column);
            }

            // ST-19: the legacy table falls the same way — a mark table beside the matrix would be the
            // duplicate set that the operator requirement forbids.
            if (marksTable)
            {
                using var wayTable = conn.CreateCommand();
                wayTable.Transaction = tx;
                wayTable.CommandText = "DROP TABLE IF EXISTS source_marks;";
                wayTable.ExecuteNonQuery();
            }

            var afterwards = new Dictionary<string, int>(StringComparer.Ordinal);
            using (var zaehl = conn.CreateCommand())
            {
                zaehl.Transaction = tx;
                zaehl.CommandText = "SELECT Source, Kind, COUNT(*) FROM source_matrix GROUP BY Source, Kind;";
                using var r = zaehl.ExecuteReader();
                while (r.Read())
                {
                    afterwards[r.GetString(0) + "|" + r.GetString(1)] = r.GetInt32(2);
                }
            }

            tx.Commit();

            int wasMerged = oldRows - marks;
            logger?.LogInformation(
                "[Sub Scribe] source matrix filled from the wide columns (ST-19): {Rows} mark(s) from {Old} old row(s), "
                + "{Merged} merged, {Dropped} wide column(s) dropped, backup {Backup}.",
                writtenCounts,
                oldRows,
                wasMerged,
                dropped.Count,
                sicherung == null ? "none" : Path.GetFileName(sicherung));

            if (idsAdopted > 0 || marksAdopted > 0 || unplatziert > 0)
            {
                logger?.LogInformation(
                    "[Sub Scribe] second store folded in (ST-19): {Ids} id value(s) of the SubdlId column, "
                    + "{Marks} row(s) of the old source_marks table ({New} of them needed a new mark) — {Unplaced} "
                    + "without an anchor (kept in the backup), {Conflicts} id(s) whose cell was already taken by another.",
                    idsAdopted,
                    marksAdopted,
                    marksNew,
                    unplatziert,
                    idKonflikte);
            }

            foreach (string source in SourceStore.Sources)
            {
                foreach (string art in MarkKind.All)
                {
                    string k = source + "|" + art;
                    if (!readCounts.ContainsKey(k) && !afterwards.ContainsKey(k))
                    {
                        continue;
                    }

                    logger?.LogInformation(
                        "[Sub Scribe] source matrix: {Source} {Kind} — {Read} old row(s) → {Written} mark(s).",
                        source,
                        art,
                        readCounts.TryGetValue(k, out int g) ? g : 0,
                        afterwards.TryGetValue(k, out int n) ? n : 0);
                }
            }

            return new Outcome(true, sicherung, readCounts, afterwards, wasMerged,
                idsAdopted, marksAdopted, unplatziert, idKonflikte, marksNew);
        }
        catch (Exception ex)
        {
            // A failed import run must not prevent the start. The table then stays
            // missing, so the next start runs it again — nothing counts as done that was not
            // done.
            logger?.LogWarning(
                "[Sub Scribe] could not fill the source matrix from the wide columns (continuing): {Msg}",
                ex.Message);
            return new Outcome(false, null, empty, empty, 0);
        }
    }

    /// <summary>The name of a backup: the store name plus timestamp, as the reset uses it.</summary>
    /// <param name="dbPath">Path of the data file.</param>
    /// <returns>A free backup path.</returns>
    public static string BackupPathFor(string dbPath)
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string path = dbPath + ".bak-" + stamp;
        int n = 1;
        while (File.Exists(path))
        {
            n++;
            path = dbPath + ".bak-" + stamp + "-" + n.ToString(CultureInfo.InvariantCulture);
        }

        return path;
    }

    // ---------------------------------------------------------------------------------------------
    // Read the old columns. Per table and per source only what is really there.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Reads a track table (<c>embeds</c> or <c>sidecars</c>) into mark rows.</summary>
    private static int LeseSpuren(
        SqliteConnection conn,
        string table,
        bool sidecar,
        Dictionary<string, SourceMatrixEntity> rows,
        Dictionary<string, int> readCounts)
    {
        if (!TableExists(conn, table))
        {
            return 0;
        }

        bool hatMedia = TableExists(conn, "media");
        string join = hatMedia ? " LEFT JOIN media m ON m.Id = e.MediaHash" : string.Empty;

        string Select(string column, string alias = "e") => ColumnExists(conn, table, column) ? alias + "." + column : "NULL";

        var columns = new List<(string Name, string Expr)>
        {
            ("Id", Select("Id")),
            ("MediaHash", Select("MediaHash")),
            // ST-19: the track's position stands on the old row (`embeds.SubPos`). A sidecar
            // has none — it gets the fixed `SidecarPosition`, like every sidecar writer.
            ("SubPos", sidecar ? "NULL" : Select("SubPos")),
            ("Language", Select("Language")),
            ("HearingImpaired", Select("HearingImpaired")),
            ("ImdbId", sidecar ? Select("ImdbId") : (hatMedia ? "m.ImdbId" : "NULL")),
            ("TmdbId", sidecar ? Select("TmdbId") : (hatMedia ? "m.TmdbId" : "NULL")),
            ("Season", sidecar ? Select("Season") : (hatMedia ? "m.Season" : "NULL")),
            ("Episode", sidecar ? Select("Episode") : (hatMedia ? "m.Episode" : "NULL")),
        };

        foreach (string source in SourceStore.Sources)
        {
            string prefix = PrefixOf(source);
            if (!ColumnExists(conn, table, prefix + "UploadedAt"))
            {
                continue;
            }

            columns.Add((prefix + "DownloadId", Select(prefix + "DownloadId")));
            columns.Add((prefix + "UploadId", Select(prefix + "UploadId")));
            columns.Add((prefix + "UploadedAt", Select(prefix + "UploadedAt")));
        }

        string sql = "SELECT " + string.Join(", ", columns.Select(s => s.Expr)) + " FROM " + table + " e" + join + ";";

        int n = 0;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var values = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (int i = 0; i < columns.Count; i++)
                {
                    values[columns[i].Name] = ReadValue(r, i);
                }

                string language = values["Language"] as string ?? string.Empty;
                bool? hi = values["HearingImpaired"] is long h ? h != 0 : values["HearingImpaired"] is bool b ? b : null;
                string mediaHash = values["MediaHash"] as string ?? string.Empty;
                // ST-19: a schema 17 row has NO position — then it stays null and the mark
                // is the pair-wide bridge that a reader without a position still finds.
                int? subPos = sidecar
                    ? SourceStore.SidecarPosition
                    : AsInt(values["SubPos"]);

                foreach (string source in SourceStore.Sources)
                {
                    string prefix = PrefixOf(source);
                    if (!values.ContainsKey(prefix + "UploadedAt"))
                    {
                        continue;
                    }

                    var time = values[prefix + "UploadedAt"] as DateTime?;
                    string? abrufId = values[prefix + "DownloadId"] as string;
                    string? einsendeId = values[prefix + "UploadId"] as string;

                    // ST-19: a row is a mark even when it only carries a submission id
                    // (schema 11 knew no upload time). Until now it counted via the column; now
                    // the id itself counts — what stands here would otherwise be lost with the column.
                    if (time == null && string.IsNullOrEmpty(abrufId) && string.IsNullOrEmpty(einsendeId))
                    {
                        continue;
                    }

                    n++;
                    string art = MarkKind.ForTrack(hi == true);
                    readCounts[source + "|" + art] = readCounts.TryGetValue(source + "|" + art, out int g) ? g + 1 : 1;

                    Lege(rows, new SourceMatrixEntity
                    {
                        MediaHash = mediaHash,
                        ImdbId = values["ImdbId"] as string ?? string.Empty,
                        TmdbId = values["TmdbId"] as string ?? string.Empty,
                        Source = source,
                        Kind = art,
                        Language = SourceStore.Normalise(language),
                        Season = AsInt(values["Season"]),
                        Episode = AsInt(values["Episode"]),
                        SubPos = subPos,
                        HearingImpaired = hi,
                        ClosedAt = time,
                        SourceId = abrufId,
                        UploadId = einsendeId,
                    }, LegacyMatrixKeys.AnchorOf(mediaHash, null));
                }
            }
        }

        return n;
    }

    /// <summary>Reads the attachment stamps of the media rows as <c>file</c> marks (UP-36).</summary>
    private static int ReadLegacyRows(
        SqliteConnection conn, Dictionary<string, SourceMatrixEntity> rows, Dictionary<string, int> readCounts)
    {
        if (!TableExists(conn, "media"))
        {
            return 0;
        }

        var columns = new List<(string Name, string Expr)>
        {
            ("Id", "Id"),
            ("ImdbId", ColumnExists(conn, "media", "ImdbId") ? "ImdbId" : "NULL"),
            ("TmdbId", ColumnExists(conn, "media", "TmdbId") ? "TmdbId" : "NULL"),
            ("Season", ColumnExists(conn, "media", "Season") ? "Season" : "NULL"),
            ("Episode", ColumnExists(conn, "media", "Episode") ? "Episode" : "NULL"),
        };

        foreach (string source in SourceStore.Sources)
        {
            string column = source switch
            {
                SourceStore.Subdl => "CompleteSubdl",
                SourceStore.TvSubtitles => "CompleteTvSubtitles",
                _ => "CompleteMsub",
            };

            columns.Add((column, ColumnExists(conn, "media", column) ? column : "NULL"));
        }

        string sql = "SELECT " + string.Join(", ", columns.Select(s => s.Expr)) + " FROM media;";
        int n = 0;

        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (int i = 0; i < columns.Count; i++)
            {
                values[columns[i].Name] = ReadValue(r, i);
            }

            string mediaHash = values["Id"] as string ?? string.Empty;

            foreach (string source in SourceStore.Sources)
            {
                string column = source switch
                {
                    SourceStore.Subdl => "CompleteSubdl",
                    SourceStore.TvSubtitles => "CompleteTvSubtitles",
                    _ => "CompleteMsub",
                };

                var time = values[column] as DateTime?;
                if (time == null)
                {
                    continue;
                }

                n++;
                string k = source + "|" + MarkKind.File;
                readCounts[k] = readCounts.TryGetValue(k, out int g) ? g + 1 : 1;

                Lege(rows, new SourceMatrixEntity
                {
                    MediaHash = mediaHash,
                    ImdbId = values["ImdbId"] as string ?? string.Empty,
                    TmdbId = values["TmdbId"] as string ?? string.Empty,
                    Source = source,
                    Kind = MarkKind.File,
                    Language = string.Empty,
                    Season = AsInt(values["Season"]),
                    Episode = AsInt(values["Episode"]),
                    ClosedAt = time,
                }, LegacyMatrixKeys.AnchorOf(mediaHash, null));
            }
        }

        return n;
    }

    /// <summary>Reads the pack rows as <c>pack</c> marks — proof, fingerprint and rejection.</summary>
    private static int LesePacks(
        SqliteConnection conn, Dictionary<string, SourceMatrixEntity> rows, Dictionary<string, int> readCounts)
    {
        if (!TableExists(conn, "packs"))
        {
            return 0;
        }

        string S(string column) => ColumnExists(conn, "packs", column) ? column : "NULL";
        var columns = new List<(string Name, string Expr)>
        {
            ("ImdbId", S("ImdbId")),
            ("Season", S("Season")),
            ("Language", S("Language")),
            ("HearingImpaired", S("HearingImpaired")),
            ("Source", S("Source")),
            ("PackId", S("PackId")),
            ("Fingerprint", S("Fingerprint")),
            ("RefusalReason", S("RefusalReason")),
            ("RefusedAt", S("RefusedAt")),
            ("RefusedSignature", S("RefusedSignature")),
            ("UploadedAt", S("UploadedAt")),
        };

        string sql = "SELECT " + string.Join(", ", columns.Select(s => s.Expr)) + " FROM packs;";
        int n = 0;

        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (int i = 0; i < columns.Count; i++)
            {
                values[columns[i].Name] = ReadValue(r, i);
            }

            string imdb = values["ImdbId"] as string ?? string.Empty;
            if (string.IsNullOrEmpty(imdb))
            {
                // Without a series no anchor and thus no row — the same rule as ST-17: without a
                // business key there is no row. The packs row itself stays untouched.
                continue;
            }

            int season = AsInt(values["Season"]) ?? 0;
            bool? hi = values["HearingImpaired"] is long h ? h != 0 : (values["HearingImpaired"] is bool b ? b : null);
            // SR-05: a row from the time before the source column belonged to SubDL — back then SubDL
            // was the only source with containers.
            string source = values["Source"] as string is { Length: > 0 } s ? s : SourceStore.Subdl;

            n++;
            string k = source + "|" + MarkKind.Pack;
            readCounts[k] = readCounts.TryGetValue(k, out int g) ? g + 1 : 1;

            Lege(rows, new SourceMatrixEntity
            {
                ImdbId = imdb,
                Source = source,
                Kind = MarkKind.Pack,
                Language = SourceStore.Normalise(values["Language"] as string),
                Season = season,
                HearingImpaired = hi,
                ClosedAt = values["UploadedAt"] as DateTime?,
                Fingerprint = values["Fingerprint"] as string,
                SourceId = values["PackId"] as string,
                RefusalReason = values["RefusalReason"] as string,
                RefusedAt = values["RefusedAt"] as DateTime?,
                RefusalSignature = values["RefusedSignature"] as string,
            }, LegacyMatrixKeys.AnchorOf(null, imdb, season));
        }

        return n;
    }

    // ---------------------------------------------------------------------------------------------
    // ST-19: the two remnants of the second legacy set — the id column `SubdlId` and the legacy table
    // `source_marks`. Both are read, taken into the matrix and then dropped.
    // ---------------------------------------------------------------------------------------------

    /// <summary>ST-19: the column name of the second legacy set on <c>embeds</c> and <c>sidecars</c>.</summary>
    private const string SubdlIdColumn = "SubdlId";

    /// <summary>
    /// ST-19: the mark columns of the track kinds. The pair-wide DELETE (ST-19) hangs on THEM — the
    /// id column alone says nothing about a position.
    /// </summary>
    private static readonly string[] MarkColumns =
    {
        "SubdlUploadedAt", "TvSubtitlesUploadedAt", "MoviesubtitlesUploadedAt",
    };

    /// <summary>
    /// ST-19: a value of the old id column, together with everything its mark needs. <see cref="SubPos"/>
    /// is the video track position of an embedded row, for a sidecar the fixed −1.
    /// </summary>
    private sealed record LegacyIdValue(
        string MediaHash,
        int SubPos,
        string Language,
        bool? HearingImpaired,
        string Status,
        string Value,
        string ImdbId,
        string TmdbId,
        int? Season,
        int? Episode)
    {
        /// <summary>True when the value is empty or the anchor is missing — then there is no row for it.</summary>
        public bool Unplaced => string.IsNullOrWhiteSpace(Value) || string.IsNullOrWhiteSpace(MediaHash);
    }

    /// <summary>
    /// ST-19: a row of the legacy table <c>source_marks</c>, together with the language and position of its owner row.
    /// <c>OwnerKey</c> was <c>embeds.Id</c> (media hash|position) or <c>sidecars.Id</c> (content hash).
    /// </summary>
    private sealed record LegacyMark(
        string Source,
        string? DownloadId,
        string? UploadId,
        DateTime? UploadedAt,
        DateTime? CompletedAt,
        string MediaHash,
        int SubPos,
        string Language,
        bool? HearingImpaired,
        string ImdbId,
        string TmdbId,
        int? Season,
        int? Episode)
    {
        /// <summary>True when the owner row is missing or carries no media hash — no anchor, no mark.</summary>
        public bool Unplaced => string.IsNullOrWhiteSpace(MediaHash);
    }

    /// <summary>
    /// ST-19: reads the id column on <c>embeds</c> and <c>sidecars</c> — per row with language, variant,
    /// position and status, because only the status says whether the id is a submission (<c>uploaded</c>) or
    /// a find.
    /// </summary>
    private static List<LegacyIdValue> LeseSubdlIds(SqliteConnection conn)
    {
        var values = new List<LegacyIdValue>();
        bool hatMedia = TableExists(conn, "media");

        foreach (var (table, sidecar) in new[] { ("embeds", false), ("sidecars", true) })
        {
            if (!TableExists(conn, table) || !ColumnExists(conn, table, SubdlIdColumn))
            {
                continue;
            }

            string S(string column) => ColumnExists(conn, table, column) ? "e." + column : "NULL";
            string join = hatMedia ? " LEFT JOIN media m ON m.Id = e.MediaHash" : string.Empty;
            string sql =
                "SELECT e.MediaHash, " + (sidecar ? "-1" : S("SubPos")) + ", " + S("Language") + ", "
                + S("HearingImpaired") + ", " + S("Status") + ", e." + SubdlIdColumn + ", "
                + (sidecar ? S("ImdbId") : (hatMedia ? "m.ImdbId" : "NULL")) + ", "
                + (sidecar ? S("TmdbId") : (hatMedia ? "m.TmdbId" : "NULL")) + ", "
                + (sidecar ? S("Season") : (hatMedia ? "m.Season" : "NULL")) + ", "
                + (sidecar ? S("Episode") : (hatMedia ? "m.Episode" : "NULL"))
                + " FROM " + table + " e" + join
                + " WHERE e." + SubdlIdColumn + " IS NOT NULL AND e." + SubdlIdColumn + " <> '';";

            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                values.Add(new LegacyIdValue(
                    r.IsDBNull(0) ? string.Empty : r.GetString(0),
                    AsInt(ReadValue(r, 1)) ?? SourceStore.SidecarPosition,
                    r.IsDBNull(2) ? string.Empty : Convert.ToString(r.GetValue(2), CultureInfo.InvariantCulture) ?? string.Empty,
                    AsHi(ReadValue(r, 3)),
                    r.IsDBNull(4) ? string.Empty : Convert.ToString(r.GetValue(4), CultureInfo.InvariantCulture) ?? string.Empty,
                    r.IsDBNull(5) ? string.Empty : Convert.ToString(r.GetValue(5), CultureInfo.InvariantCulture) ?? string.Empty,
                    AlsText(ReadValue(r, 6)),
                    AlsText(ReadValue(r, 7)),
                    AsInt(ReadValue(r, 8)),
                    AsInt(ReadValue(r, 9))));
            }
        }

        return values;
    }

    /// <summary>
    /// ST-19: reads the legacy table <c>source_marks</c> and takes language, variant and position from the
    /// row its <c>OwnerKey</c> points to. If the owner row is missing, the anchor stays empty and the
    /// row is counted as "not placeable" — it then lives only in the backup.
    /// </summary>
    private static List<LegacyMark> LeseSourceMarks(SqliteConnection conn)
    {
        var marks = new List<LegacyMark>();
        if (!TableExists(conn, "source_marks"))
        {
            return marks;
        }

        bool hatEmbeds = TableExists(conn, "embeds");
        bool hatSidecars = TableExists(conn, "sidecars");
        bool hatMedia = TableExists(conn, "media");

        var columns = new List<(string Name, string Expr)>
        {
            ("Source", "s.Source"),
            ("DownloadId", ColumnExists(conn, "source_marks", "DownloadId") ? "s.DownloadId" : "NULL"),
            ("UploadId", ColumnExists(conn, "source_marks", "UploadId") ? "s.UploadId" : "NULL"),
            ("UploadedAt", ColumnExists(conn, "source_marks", "UploadedAt") ? "s.UploadedAt" : "NULL"),
            ("CompletedAt", ColumnExists(conn, "source_marks", "CompletedAt") ? "s.CompletedAt" : "NULL"),
            ("EmbedHash", hatEmbeds ? "e.MediaHash" : "NULL"),
            ("EmbedPos", hatEmbeds ? "e.SubPos" : "NULL"),
            ("EmbedLang", hatEmbeds ? "e.Language" : "NULL"),
            ("EmbedHi", hatEmbeds ? "e.HearingImpaired" : "NULL"),
            ("SideHash", hatSidecars ? "c.MediaHash" : "NULL"),
            ("SideLang", hatSidecars ? "c.Language" : "NULL"),
            ("SideHi", hatSidecars ? "c.HearingImpaired" : "NULL"),
            ("ImdbId", hatMedia ? "m.ImdbId" : "NULL"),
            ("TmdbId", hatMedia ? "m.TmdbId" : "NULL"),
            ("Season", hatMedia ? "m.Season" : "NULL"),
            ("Episode", hatMedia ? "m.Episode" : "NULL"),
        };

        string sql = "SELECT " + string.Join(", ", columns.Select(s => s.Expr)) + " FROM source_marks s"
                     + (hatEmbeds ? " LEFT JOIN embeds e ON e.Id = s.OwnerKey" : string.Empty)
                     + (hatSidecars ? " LEFT JOIN sidecars c ON c.Id = s.OwnerKey" : string.Empty)
                     + (hatMedia ? " LEFT JOIN media m ON m.Id = COALESCE(e.MediaHash, c.MediaHash)" : string.Empty)
                     + ";";

        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (int i = 0; i < columns.Count; i++)
            {
                values[columns[i].Name] = ReadValue(r, i);
            }

            string embedHash = values["EmbedHash"] as string ?? string.Empty;
            string sideHash = values["SideHash"] as string ?? string.Empty;
            bool onTrack = !string.IsNullOrEmpty(embedHash);

            marks.Add(new LegacyMark(
                values["Source"] as string ?? string.Empty,
                values["DownloadId"] as string,
                values["UploadId"] as string,
                values["UploadedAt"] as DateTime?,
                values["CompletedAt"] as DateTime?,
                onTrack ? embedHash : sideHash,
                onTrack ? AsInt(values["EmbedPos"]) ?? SourceStore.SidecarPosition : SourceStore.SidecarPosition,
                (onTrack ? values["EmbedLang"] as string : values["SideLang"] as string) ?? string.Empty,
                AsHi(onTrack ? values["EmbedHi"] : values["SideHi"]),
                AlsText(values["ImdbId"]),
                AlsText(values["TmdbId"]),
                AsInt(values["Season"]),
                AsInt(values["Episode"])));
        }

        return marks;
    }

    private static (int Taken, int Conflicts) AdoptSubdlIds(
        SqliteConnection conn, SqliteTransaction tx, List<LegacyIdValue> values)
    {
        int genommen = 0, konflikte = 0;
        foreach (var value in values)
        {
            if (value.Unplaced)
            {
                continue;
            }

            bool hi = value.HearingImpaired == true;
            string key = LegacyMatrixKeys.KeyOf(
                LegacyMatrixKeys.AnchorOf(value.MediaHash, null), SourceStore.Subdl,
                MarkKind.ForTrack(hi), value.Language, hi, value.SubPos);
            if (string.IsNullOrEmpty(key))
            {
                continue;
            }

            // ST-19: the STATUS decides which field carries the id. `uploaded` means: this is the
            // submission (UP-14/UploadId). Everything else is a FIND (download, rejected candidate)
            // and belongs into `SourceId` as the entry id — the direction in which the old column
            // was written is thereby preserved.
            bool eingesendet = string.Equals(value.Status, "uploaded", StringComparison.Ordinal);
            string primaer = eingesendet ? "UploadId" : "SourceId";
            string sekundaer = eingesendet ? "SourceId" : "UploadId";

            var (existiert, sourceId, uploadId) = LadeZellen(conn, tx, key);
            if (!existiert)
            {
                // No mark present: the id itself is the proof. The timestamp stays empty —
                // nothing is invented; for `uploaded` the submission id closes the mark (Mark.IsClosed).
                FuegeZeileEin(conn, tx, key, value, primaer);
                genommen++;
                continue;
            }

            string? occupied = primaer == "UploadId" ? uploadId : sourceId;
            if (string.IsNullOrEmpty(occupied) || IstEigeneMarke(occupied))
            {
                // Empty or only a self-assigned mark (`own:…`): the real identifier wins — it
                // is the only one with which the entry can be addressed at the source.
                SetzeZelle(conn, tx, key, primaer, value.Value);
                genommen++;
                continue;
            }

            if (string.Equals(occupied, value.Value, StringComparison.Ordinal))
            {
                continue;
            }

            string? frei = sekundaer == "UploadId" ? uploadId : sourceId;
            if (string.IsNullOrEmpty(frei))
            {
                // The other cell of the same mark is free: two identifiers of the same submission are
                // no contradiction (UP-14: upload and entry id lie in different ranges).
                SetzeZelle(conn, tx, key, sekundaer, value.Value);
                genommen++;
                continue;
            }

            if (string.Equals(frei, value.Value, StringComparison.Ordinal))
            {
                continue;
            }

            // Both cells already carry something else. Nothing is overwritten; the value lives on in the
            // backup and the run reports it.
            konflikte++;
        }

        return (genommen, konflikte);
    }

    private static (int Taken, int New) AdoptSourceMarks(
        SqliteConnection conn, SqliteTransaction tx, List<LegacyMark> marks)
    {
        int genommen = 0, fresh = 0;
        foreach (var mark in marks)
        {
            if (mark.Unplaced || string.IsNullOrEmpty(mark.Source))
            {
                continue;
            }

            bool hi = mark.HearingImpaired == true;
            string key = LegacyMatrixKeys.KeyOf(
                LegacyMatrixKeys.AnchorOf(mark.MediaHash, null), mark.Source,
                MarkKind.ForTrack(hi), mark.Language, hi, mark.SubPos);
            if (string.IsNullOrEmpty(key))
            {
                continue;
            }

            // The completion time of the legacy table is the submission; `CompletedAt` is the second
            // proof of the same source and only steps in when no submission time stands.
            DateTime? isClosed = mark.UploadedAt ?? mark.CompletedAt;

            bool hatteZeile = LadeZellen(conn, tx, key).Existiert;

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO source_matrix (Id, MediaHash, ImdbId, TmdbId, Source, Kind, Language, Season, Episode, "
                + "SubPos, HearingImpaired, ClosedAt, SourceId, UploadId, Written) "
                + "VALUES ($Id, $MediaHash, $ImdbId, $TmdbId, $Source, $Kind, $Language, $Season, $Episode, "
                + "$SubPos, $HearingImpaired, $ClosedAt, $SourceId, $UploadId, $Written) "
                + "ON CONFLICT(Id) DO UPDATE SET "
                + "ClosedAt = COALESCE(source_matrix.ClosedAt, excluded.ClosedAt), "
                + "SourceId = COALESCE(NULLIF(source_matrix.SourceId, ''), excluded.SourceId), "
                + "UploadId = COALESCE(NULLIF(source_matrix.UploadId, ''), excluded.UploadId);";
            cmd.Parameters.AddWithValue("$Id", key);
            cmd.Parameters.AddWithValue("$MediaHash", mark.MediaHash);
            cmd.Parameters.AddWithValue("$ImdbId", mark.ImdbId ?? string.Empty);
            cmd.Parameters.AddWithValue("$TmdbId", mark.TmdbId ?? string.Empty);
            cmd.Parameters.AddWithValue("$Source", mark.Source);
            cmd.Parameters.AddWithValue("$Kind", MarkKind.ForTrack(hi));
            cmd.Parameters.AddWithValue("$Language", SourceStore.Normalise(mark.Language));
            cmd.Parameters.AddWithValue("$Season", (object?)mark.Season ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$Episode", (object?)mark.Episode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$SubPos", mark.SubPos);
            cmd.Parameters.AddWithValue("$HearingImpaired", hi ? 1 : 0);
            cmd.Parameters.AddWithValue("$ClosedAt", MomentOderNull(isClosed));
            cmd.Parameters.AddWithValue("$SourceId", EmptyOrValue(mark.DownloadId));
            cmd.Parameters.AddWithValue("$UploadId", EmptyOrValue(mark.UploadId));
            cmd.Parameters.AddWithValue("$Written", DateTime.UtcNow);
            cmd.ExecuteNonQuery();
            genommen++;
            if (!hatteZeile)
            {
                fresh++;
            }
        }

        return (genommen, fresh);
    }

    /// <summary>Reads the two id cells of a matrix row; <c>Existiert</c> distinguishes "no row" from "empty cell".</summary>
    private static (bool Existiert, string? SourceId, string? UploadId) LadeZellen(
        SqliteConnection conn, SqliteTransaction tx, string id)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT SourceId, UploadId FROM source_matrix WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read())
        {
            return (false, null, null);
        }

        return (true,
            r.IsDBNull(0) ? null : r.GetString(0),
            r.IsDBNull(1) ? null : r.GetString(1));
    }

    private static void SetzeZelle(SqliteConnection conn, SqliteTransaction tx, string id, string column, string value)
    {
        // `column` is one of the two constants from this caller — no text from foreign hands.
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE source_matrix SET " + column + " = $value, Written = $written WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$value", value);
        cmd.Parameters.AddWithValue("$written", DateTime.UtcNow);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    private static void FuegeZeileEin(
        SqliteConnection conn, SqliteTransaction tx, string id, LegacyIdValue value, string column)
    {
        bool hi = value.HearingImpaired == true;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT OR IGNORE INTO source_matrix (Id, MediaHash, ImdbId, TmdbId, Source, Kind, Language, Season, "
            + "Episode, SubPos, HearingImpaired, SourceId, UploadId, Written) "
            + "VALUES ($Id, $MediaHash, $ImdbId, $TmdbId, $Source, $Kind, $Language, $Season, $Episode, $SubPos, "
            + "$HearingImpaired, $SourceId, $UploadId, $Written);";
        cmd.Parameters.AddWithValue("$Id", id);
        cmd.Parameters.AddWithValue("$MediaHash", value.MediaHash);
        cmd.Parameters.AddWithValue("$ImdbId", value.ImdbId ?? string.Empty);
        cmd.Parameters.AddWithValue("$TmdbId", value.TmdbId ?? string.Empty);
        cmd.Parameters.AddWithValue("$Source", SourceStore.Subdl);
        cmd.Parameters.AddWithValue("$Kind", MarkKind.ForTrack(hi));
        cmd.Parameters.AddWithValue("$Language", SourceStore.Normalise(value.Language));
        cmd.Parameters.AddWithValue("$Season", (object?)value.Season ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$Episode", (object?)value.Episode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$SubPos", value.SubPos);
        cmd.Parameters.AddWithValue("$HearingImpaired", hi ? 1 : 0);
        cmd.Parameters.AddWithValue("$SourceId", column == "SourceId" ? value.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$UploadId", column == "UploadId" ? value.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$Written", DateTime.UtcNow);
        cmd.ExecuteNonQuery();
    }

    /// <summary>A self-assigned mark (<c>own:…</c>) is a placeholder, not an identifier of the source.</summary>
    private static bool IstEigeneMarke(string? id)
        => id != null && id.StartsWith("own:", StringComparison.Ordinal);

    private static object EmptyOrValue(string? value)
        => string.IsNullOrEmpty(value) ? DBNull.Value : value;

    private static string? AlsText(object? value)
        => value switch
        {
            null => null,
            string s => s.Length == 0 ? null : s,
            long l => l.ToString(CultureInfo.InvariantCulture),
            int i => i.ToString(CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture),
        };

    private static bool? AsHi(object? value)
        => value switch
        {
            null => null,
            long l => l != 0,
            int i => i != 0,
            bool b => b,
            string s when bool.TryParse(s, out bool v) => v,
            string s when s == "1" => true,
            string s when s == "0" => false,
            _ => null,
        };

    /// <summary>
    /// Puts a row into the collection. Two old rows can fall on the same key (two
    /// tracks of one language, two rows of the same file) — then the later timestamp wins and
    /// a missing identifier is completed. Nothing that already says something is overwritten.
    /// </summary>
    private static void Lege(
        Dictionary<string, SourceMatrixEntity> rows, SourceMatrixEntity fresh, string anchor)
    {
        // ST-19: the position is part of the key of the track kinds; `file`/`pack` carry none.
        string key = LegacyMatrixKeys.KeyOf(
            anchor, fresh.Source, fresh.Kind, fresh.Language, fresh.HearingImpaired == true, fresh.SubPos);
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        fresh.Id = key;
        if (fresh.SourceId != null && fresh.SourceId.Length == 0)
        {
            fresh.SourceId = null;
        }

        if (fresh.Fingerprint != null && fresh.Fingerprint.Length == 0)
        {
            fresh.Fingerprint = null;
        }

        fresh.Written = DateTime.UtcNow;

        if (fresh.UploadId != null && fresh.UploadId.Length == 0)
        {
            fresh.UploadId = null;
        }

        if (fresh.RefusalSignature != null && fresh.RefusalSignature.Length == 0)
        {
            fresh.RefusalSignature = null;
        }

        if (!rows.TryGetValue(key, out var isPresent))
        {
            rows[key] = fresh;
            return;
        }

        if (fresh.ClosedAt != null && (isPresent.ClosedAt == null || fresh.ClosedAt > isPresent.ClosedAt))
        {
            isPresent.ClosedAt = fresh.ClosedAt;

            // The id belongs to the verdict: the mark was closed at THIS time by THIS
            // entry. An id from the earlier timestamp next to the later date would be false
            // information — which is why it moves along (entry id and submission id).
            if (!string.IsNullOrEmpty(fresh.SourceId))
            {
                isPresent.SourceId = fresh.SourceId;
            }

            if (!string.IsNullOrEmpty(fresh.UploadId))
            {
                isPresent.UploadId = fresh.UploadId;
            }
        }

        isPresent.SourceId ??= fresh.SourceId;
        isPresent.UploadId ??= fresh.UploadId;
        isPresent.Fingerprint ??= fresh.Fingerprint;
        isPresent.MtimeUnix ??= fresh.MtimeUnix;
        isPresent.RefusalReason ??= fresh.RefusalReason;
        isPresent.RefusedAt ??= fresh.RefusedAt;
        isPresent.RefusalSignature ??= fresh.RefusalSignature;
        if (string.IsNullOrEmpty(isPresent.ImdbId))
        {
            isPresent.ImdbId = fresh.ImdbId;
        }

        if (string.IsNullOrEmpty(isPresent.TmdbId))
        {
            isPresent.TmdbId = fresh.TmdbId;
        }

        if (string.IsNullOrEmpty(isPresent.MediaHash))
        {
            isPresent.MediaHash = fresh.MediaHash;
        }
    }

    /// <summary>Writes the rows in one pass. <c>INSERT OR IGNORE</c> — an existing mark wins.</summary>
    private static int Schreibe(SqliteConnection conn, SqliteTransaction tx, IEnumerable<SourceMatrixEntity> rows)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT OR IGNORE INTO source_matrix (Id, MediaHash, ImdbId, TmdbId, Source, Kind, Language, Season, "
            + "Episode, SubPos, HearingImpaired, ClosedAt, Fingerprint, MtimeUnix, SourceId, UploadId, RefusalReason, "
            + "RefusedAt, RefusalSignature, Written) "
            + "VALUES ($Id, $MediaHash, $ImdbId, $TmdbId, $Source, $Kind, $Language, $Season, $Episode, "
            + "$SubPos, $HearingImpaired, $ClosedAt, $Fingerprint, $MtimeUnix, $SourceId, $UploadId, $RefusalReason, "
            + "$RefusedAt, $RefusalSignature, $Written);";

        var p = new Dictionary<string, SqliteParameter>(StringComparer.Ordinal);
        foreach (string name in new[]
                 {
                     "$Id", "$MediaHash", "$ImdbId", "$TmdbId", "$Source", "$Kind", "$Language", "$Season",
                     "$Episode", "$SubPos", "$HearingImpaired", "$ClosedAt", "$Fingerprint", "$MtimeUnix", "$SourceId",
                     "$UploadId", "$RefusalReason", "$RefusedAt", "$RefusalSignature", "$Written",
                 })
        {
            var param = cmd.CreateParameter();
            param.ParameterName = name;
            cmd.Parameters.Add(param);
            p[name] = param;
        }

        int n = 0;
        foreach (var z in rows)
        {
            p["$Id"].Value = z.Id;
            p["$MediaHash"].Value = z.MediaHash;
            p["$ImdbId"].Value = z.ImdbId;
            p["$TmdbId"].Value = z.TmdbId;
            p["$Source"].Value = z.Source;
            p["$Kind"].Value = z.Kind;
            p["$Language"].Value = z.Language;
            p["$Season"].Value = (object?)z.Season ?? DBNull.Value;
            p["$Episode"].Value = (object?)z.Episode ?? DBNull.Value;
            p["$SubPos"].Value = (object?)z.SubPos ?? DBNull.Value;
            p["$HearingImpaired"].Value = z.HearingImpaired == null ? DBNull.Value : (object)(z.HearingImpaired.Value ? 1 : 0);
            p["$ClosedAt"].Value = MomentOderNull(z.ClosedAt);
            p["$Fingerprint"].Value = (object?)z.Fingerprint ?? DBNull.Value;
            p["$MtimeUnix"].Value = (object?)z.MtimeUnix ?? DBNull.Value;
            p["$SourceId"].Value = (object?)z.SourceId ?? DBNull.Value;
            p["$UploadId"].Value = (object?)z.UploadId ?? DBNull.Value;
            p["$RefusalReason"].Value = (object?)z.RefusalReason ?? DBNull.Value;
            p["$RefusedAt"].Value = MomentOderNull(z.RefusedAt);
            p["$RefusalSignature"].Value = (object?)z.RefusalSignature ?? DBNull.Value;
            p["$Written"].Value = MomentOderNull(z.Written) ?? DBNull.Value;
            n += cmd.ExecuteNonQuery();
        }

        return n;
    }

    private static object MomentOderNull(object? value)
        => value switch
        {
            null => DBNull.Value,
            DateTime dt => dt,
            string s when s.Length == 0 => DBNull.Value,
            _ => value,
        };

    // ---------------------------------------------------------------------------------------------
    // Small helpers: ask for columns, read values, fold in WAL.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// ST-19: the legacy columns that this run imports AND then drops. ONE list, so that
    /// "what is imported" and "what falls" cannot drift apart — a column that is
    /// imported but not removed would be the duplicate data set that ST-19 forbids.
    /// </summary>
    private static readonly (string Table, string[] Columns)[] LegacyColumnsByTable =
    {
        ("embeds", new[]
        {
            "SubdlDownloadId", "SubdlUploadId", "SubdlUploadedAt",
            "TvSubtitlesDownloadId", "TvSubtitlesUploadId", "TvSubtitlesUploadedAt",
            "MoviesubtitlesDownloadId", "MoviesubtitlesUploadId", "MoviesubtitlesUploadedAt",
            // ST-19: the last id column of its own. It carries "the id to which this verdict
            // refers" — exactly what the matrix carries as `SourceId`/`UploadId`.
            SubdlIdColumn,
        }),
        ("sidecars", new[]
        {
            "SubdlDownloadId", "SubdlUploadId", "SubdlUploadedAt",
            "TvSubtitlesDownloadId", "TvSubtitlesUploadId", "TvSubtitlesUploadedAt",
            "MoviesubtitlesDownloadId", "MoviesubtitlesUploadId", "MoviesubtitlesUploadedAt",
            SubdlIdColumn,
        }),
        ("media", new[] { "CompleteSubdl", "CompleteTvSubtitles", "CompleteMsub", "CompleteSignature" }),
        ("packs", new[] { "PackId", "Fingerprint", "RefusalReason", "RefusedAt", "RefusedSignature", "UploadedAt" }),
    };

    /// <summary>The legacy columns that actually still stand in this file (table + column).</summary>
    /// <param name="conn">Open connection to the data file.</param>
    /// <returns>The columns to take over and to drop.</returns>
    public static List<(string Table, string Column)> LegacyColumns(SqliteConnection conn)
    {
        var found = new List<(string, string)>();
        foreach (var (table, columns) in LegacyColumnsByTable)
        {
            if (!TableExists(conn, table))
            {
                continue;
            }

            foreach (string column in columns)
            {
                if (ColumnExists(conn, table, column))
                {
                    found.Add((table, column));
                }
            }
        }

        return found;
    }

    /// <summary>
    /// ST-19/ST-19: the fields that the matrix has added since step A/B. An older file carries
    /// the table without them — the insert command would otherwise fail.
    /// </summary>
    private static void EnsureMatrixColumns(SqliteConnection conn, SqliteTransaction tx)
    {
        foreach (var (column, ddl) in new[]
                 {
                     ("UploadId", "ALTER TABLE source_matrix ADD COLUMN UploadId TEXT NULL;"),
                     ("RefusalSignature", "ALTER TABLE source_matrix ADD COLUMN RefusalSignature TEXT NULL;"),
                     // ST-19: the track position (null for file/pack, -1 for a sidecar).
                     ("SubPos", "ALTER TABLE source_matrix ADD COLUMN SubPos INTEGER NULL;"),
                 })
        {
            if (ColumnExists(conn, "source_matrix", column))
            {
                continue;
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = ddl;
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// ST-19: what stands in a file — per source and kind the number of marks in the matrix and the
    /// number of remnants still waiting for an import. The format switch (SR-04) thereby checks
    /// that the new file really carries the predecessor's marks.
    /// <para>
    /// ST-19: since 21.11.2026, "remnants" also means the legacy table <c>source_marks</c> — a second
    /// mark table in the new file would be the same duplicate set as a wide column.
    /// </para>
    /// </summary>
    /// <param name="path">Path of a data file.</param>
    /// <returns>Marks per "source|kind" and the number of legacy columns and tables still present.</returns>
    public static (Dictionary<string, int> Marks, int LegacyColumns) Inspect(string path)
    {
        var marks = new Dictionary<string, int>(StringComparer.Ordinal);
        if (!File.Exists(path))
        {
            return (marks, 0);
        }

        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        conn.Open();

        int reste = LegacyColumns(conn).Count + (TableExists(conn, "source_marks") ? 1 : 0);

        if (!TableExists(conn, "source_matrix"))
        {
            return (marks, reste);
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Source, Kind, COUNT(*) FROM source_matrix GROUP BY Source, Kind;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            marks[r.GetString(0) + "|" + r.GetString(1)] = r.GetInt32(2);
        }

        return (marks, reste);
    }

    /// <summary>The column prefix of a source in the wide columns.</summary>
    private static string PrefixOf(string source) => source switch
    {
        SourceStore.Subdl => "Subdl",
        SourceStore.TvSubtitles => "TvSubtitles",
        _ => "Moviesubtitles",
    };

    private static int? AsInt(object? value)
        => value switch
        {
            null => null,
            long l => (int)l,
            int i => i,
            string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) => v,
            _ => null,
        };

    /// <summary>
    /// A value from the reader — times as <see cref="DateTime"/>, so that they are written the way
    /// the store writes them. Whatever is not readable as a time is passed through as it stood in the
    /// column: a reinterpretation would be worse than an unchanged value.
    /// </summary>
    private static object? ReadValue(SqliteDataReader reader, int ordinal)
    {
        if (ordinal < 0 || reader.IsDBNull(ordinal))
        {
            return null;
        }

        object value = reader.GetValue(ordinal);
        if (value is string text)
        {
            if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            {
                return time;
            }

            return text;
        }

        return value;
    }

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

/// <summary>
/// ST-19/ST-19: the two key builders of the OLD mark matrix. They stand here and no longer in
/// <see cref="SourceStore"/>, because the matrix key <c>&lt;Anker&gt;|&lt;Quelle&gt;|…</c> disappears
/// with the rise to schema 23: the three source tables address their subject via its
/// OWN identifier, not via a composed text. Only the import run still needs the old
/// key in order to be able to write into the table that it drops again in the same run.
/// </summary>
public static class LegacyMatrixKeys
{
    /// <summary>The anchor of a mark: the media hash, else the series with its season.</summary>
    /// <param name="mediaHash">Media hash, or null/empty.</param>
    /// <param name="imdbId">Series/movie IMDb id, or null/empty.</param>
    /// <param name="season">Season for a pack anchor, else null.</param>
    /// <returns>The anchor, or an empty string when neither is known.</returns>
    public static string AnchorOf(string? mediaHash, string? imdbId, int? season = null)
    {
        if (!string.IsNullOrWhiteSpace(mediaHash))
        {
            return "h:" + mediaHash;
        }

        if (!string.IsNullOrWhiteSpace(imdbId))
        {
            return season == null
                ? "i:" + imdbId
                : "i:" + imdbId + "#S" + season.Value.ToString("D2", CultureInfo.InvariantCulture);
        }

        return string.Empty;
    }

    /// <summary>The key of a mark — anchor, source, kind, language, variant and (for a track) position.</summary>
    /// <param name="anchor">Anchor from <see cref="AnchorOf"/>.</param>
    /// <param name="source">The source.</param>
    /// <param name="kind">One of <see cref="MarkKind"/>.</param>
    /// <param name="language">ISO 639-2 language.</param>
    /// <param name="hearingImpaired">True for the SDH variant.</param>
    /// <param name="subPos">Stream position for track kinds; null for file/pack.</param>
    /// <returns>The composite key, or an empty string when the anchor is unknown.</returns>
    public static string KeyOf(
        string anchor, string source, string kind, string? language, bool hearingImpaired, int? subPos = null)
    {
        if (string.IsNullOrEmpty(anchor) || string.IsNullOrEmpty(source) || string.IsNullOrEmpty(kind))
        {
            return string.Empty;
        }

        string kopf = string.Join(
            "|",
            anchor,
            source,
            kind,
            SourceStore.Normalise(language),
            hearingImpaired ? "hi" : "plain");

        return subPos.HasValue
            ? kopf + "|" + subPos.Value.ToString(CultureInfo.InvariantCulture)
            : kopf;
    }
}

/// <summary>
/// ST-19: ONE mark per (medium, source, kind) — the row shape of the OLD mark matrix
/// <c>source_matrix</c>. Since schema 23 (ST-19) it stands here because only the import run
/// still writes it: it fills the matrix from the wide columns of a v17 file, and <see cref="IdModel"/> resolves
/// it in the same start into <c>upload</c>/<c>reference</c> and drops the table. A store that
/// this build writes no longer knows it.
/// </summary>
public class SourceMatrixEntity
{
    /// <summary>The key, built by <see cref="LegacyMatrixKeys.KeyOf"/>.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Media hash of the medium the mark belongs to (empty for a pack row without a file).</summary>
    public string MediaHash { get; set; } = string.Empty;

    /// <summary>IMDb identifier of the medium (for a series the series identifier, UP-15).</summary>
    public string ImdbId { get; set; } = string.Empty;

    /// <summary>TMDb identifier of the medium (for a series the series identifier, UP-15).</summary>
    public string TmdbId { get; set; } = string.Empty;

    /// <summary>The mark's source — <c>subdl</c>, <c>tvsubtitles</c> or <c>moviesubtitles</c>.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>The mark's kind — one of the constants from <see cref="MarkKind"/>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Language of the track or the pack, ISO 639-2. Empty for <c>file</c>.</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>Season (series; for <c>file</c> the file's season, otherwise null).</summary>
    public int? Season { get; set; }

    /// <summary>Episode (series; for <c>file</c> the file's episode, otherwise null).</summary>
    public int? Episode { get; set; }

    /// <summary>HI variant of the row, three-valued as everywhere in the store (ST-06).</summary>
    public bool? HearingImpaired { get; set; }

    /// <summary>The verdict "closed" for this source and kind; null means open.</summary>
    public DateTime? ClosedAt { get; set; }

    /// <summary>Content signature for <c>file</c> and <c>pack</c> (DL-12/UP-36).</summary>
    public string? Fingerprint { get; set; }

    /// <summary>Modification time of the file in Unix seconds, to which <see cref="Fingerprint"/> belongs.</summary>
    public long? MtimeUnix { get; set; }

    /// <summary>The id AT THE SOURCE — the entry from which the subtitle came; for a pack the container.</summary>
    public string? SourceId { get; set; }

    /// <summary>ST-19: the position of the track in the video — set only for <c>track</c>/<c>track-hi</c>.</summary>
    public int? SubPos { get; set; }

    /// <summary>ST-19: the id of the SUBMISSION at this source (separate number range, UP-14).</summary>
    public string? UploadId { get; set; }

    /// <summary>The reason for which the source refused.</summary>
    public string? RefusalReason { get; set; }

    /// <summary>When the refusal happened (UTC).</summary>
    public DateTime? RefusedAt { get; set; }

    /// <summary>SR-06: the season signature on which a refusal is based.</summary>
    public string? RefusalSignature { get; set; }

    /// <summary>When the row was last written (UTC).</summary>
    public DateTime Written { get; set; } = DateTime.UtcNow;
}
