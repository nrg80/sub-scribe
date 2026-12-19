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
/// F-M667/F-M668: the one-time import of the legacy data into the mark matrix — and the dropping of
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
    /// <param name="IdsTaken">F-M670: how many values of the old <c>SubdlId</c> column went into the matrix.</param>
    /// <param name="MarksTaken">F-M670: how many rows of the old <c>source_marks</c> table went into the matrix.</param>
    /// <param name="MarksNew">F-M670: how many of those needed a NEW matrix row (the rest were already covered).</param>
    /// <param name="Unplaced">F-M670: old rows that had no anchor (no media hash / no owner row) — they live on in the backup only.</param>
    /// <param name="Conflicts">F-M670: values whose cell was already taken by a different id — kept, both reported.</param>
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
    /// format in a WRITING way (F-M327).
    /// </summary>
    /// <param name="dbPath">Path of the live data file.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="backup">
    /// True to copy the file aside first. False only for the store a format switch just built: its
    /// PREVIOUS file is never deleted (F-M638) and is therefore the fallback by itself, so a second
    /// copy would only litter the data directory.
    /// </param>
    /// <returns>What was done — with the real counts per kind.</returns>
    public static Outcome Run(string dbPath, ILogger? logger, bool backup = true)
    {
        var leer = new Dictionary<string, int>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(dbPath) || !File.Exists(dbPath))
        {
            return new Outcome(false, null, leer, leer, 0);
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
                return new Outcome(false, null, leer, leer, 0);
            }

            // F-M668: THE CONDITION IS THE CONTENT, NOT THE MARKER. As long as a wide
            // mark column stands anywhere, there is something to import; when all are gone, the run is done and a
            // second start does nothing (idempotent). That way an aborted run is also caught up on the next
            // start instead of counting as "done" forever.
            // F-M670: the same applies to the last two remnants of a second legacy set — the legacy table
            // `source_marks` and the id column `SubdlId` on `embeds`/`sidecars`. If one of them still stands,
            // there is something to import, even when all wide columns have long fallen (the path 20 → 21).
            var altspalten = LegacyColumns(conn);
            bool markenTabelle = TableExists(conn, "source_marks");
            if (altspalten.Count == 0 && !markenTabelle)
            {
                return new Outcome(false, null, leer, leer, 0);
            }

            // The old columns that exist at all — the rows are made from them.
            var zeilen = new Dictionary<string, SourceMatrixEntity>(StringComparer.Ordinal);
            var gelesen = new Dictionary<string, int>(StringComparer.Ordinal);
            int alteZeilen = 0;

            alteZeilen += LeseSpuren(conn, "embeds", false, zeilen, gelesen);
            alteZeilen += LeseSpuren(conn, "sidecars", true, zeilen, gelesen);
            alteZeilen += LeseDateien(conn, zeilen, gelesen);
            alteZeilen += LesePacks(conn, zeilen, gelesen);

            // F-M670: the two remnants that do NOT come from the wide columns. Reading happens BEFORE the
            // transaction (like everything else), writing happens inside it — after the fill, so that a
            // target row already stands and only its cell is filled.
            var idWerte = altspalten.Any(a => a.Column == SubdlIdColumn)
                ? LeseSubdlIds(conn)
                : new List<LegacyIdValue>();
            var altMarken = markenTabelle ? LeseSourceMarks(conn) : new List<LegacyMark>();

            // BACKUP FIRST — before the first change to the file, and with the COMPLETE
            // legacy data in it (operator requirement 21.11.2026: "No duplicate data set … the
            // legacy data may continue to exist only as a safety copy"). A WAL remnant is folded in
            // beforehand, otherwise the copy lacks everything since the last checkpoint (F-M326).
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

            // F-M669: a file from step A already carries the matrix — there ONE track mark stood per
            // pair (SubPos null). The import now derives the same verdicts PER POSITION from the
            // legacy columns; the pair-wide copy has to fall, otherwise every verdict would stand twice
            // (once wide, once per position) — the duplicate data set that F-M668 forbids.
            // Only when track legacy columns are there: otherwise there would be nothing from which the positions arise.
            // F-M670: the condition now names the MARK columns explicitly — `SubdlId` alone says
            // nothing about a position and must not clear away a pair-wide bridge from schema 19.
            if (altspalten.Any(a => a.Table is "embeds" or "sidecars" && MarkColumns.Contains(a.Column)))
            {
                using var weg = conn.CreateCommand();
                weg.Transaction = tx;
                weg.CommandText = "DELETE FROM source_matrix WHERE Kind IN ('track','track-hi') AND SubPos IS NULL;";
                weg.ExecuteNonQuery();
            }

            int marken = zeilen.Count;
            int geschrieben = Schreibe(conn, tx, zeilen.Values);

            // F-M670: the two remnants of the second legacy set move into the matrix FIRST — the id column
            // and the legacy table —, and only then do they fall. Order and transaction are the
            // whole rule: what has not arrived is not deleted.
            var (idsUebernommen, idKonflikte) = UebernimmSubdlIds(conn, tx, idWerte);
            var (markenUebernommen, markenNeu) = UebernimmSourceMarks(conn, tx, altMarken);
            int unplatziert = idWerte.Count(w => w.Unplaced) + altMarken.Count(m => m.Unplaced);

            // F-M668: the legacy columns FALL — in the same transaction that wrote the marks.
            // After that every verdict exists exactly once: in `source_matrix`.
            var gefallen = new List<string>();
            foreach (var (table, column) in altspalten)
            {
                using var drop = conn.CreateCommand();
                drop.Transaction = tx;
                drop.CommandText = "ALTER TABLE " + table + " DROP COLUMN " + column + ";";
                drop.ExecuteNonQuery();
                gefallen.Add(table + "." + column);
            }

            // F-M670: the legacy table falls the same way — a mark table beside the matrix would be the
            // duplicate set that the operator requirement forbids.
            if (markenTabelle)
            {
                using var wegTabelle = conn.CreateCommand();
                wegTabelle.Transaction = tx;
                wegTabelle.CommandText = "DROP TABLE IF EXISTS source_marks;";
                wegTabelle.ExecuteNonQuery();
            }

            var nachher = new Dictionary<string, int>(StringComparer.Ordinal);
            using (var zaehl = conn.CreateCommand())
            {
                zaehl.Transaction = tx;
                zaehl.CommandText = "SELECT Source, Kind, COUNT(*) FROM source_matrix GROUP BY Source, Kind;";
                using var r = zaehl.ExecuteReader();
                while (r.Read())
                {
                    nachher[r.GetString(0) + "|" + r.GetString(1)] = r.GetInt32(2);
                }
            }

            tx.Commit();

            int zusammengelegt = alteZeilen - marken;
            logger?.LogInformation(
                "[Sub Scribe] source matrix filled from the wide columns (F-M668): {Rows} mark(s) from {Old} old row(s), "
                + "{Merged} merged, {Dropped} wide column(s) dropped, backup {Backup}.",
                geschrieben,
                alteZeilen,
                zusammengelegt,
                gefallen.Count,
                sicherung == null ? "none" : Path.GetFileName(sicherung));

            if (idsUebernommen > 0 || markenUebernommen > 0 || unplatziert > 0)
            {
                logger?.LogInformation(
                    "[Sub Scribe] second store folded in (F-M670): {Ids} id value(s) of the SubdlId column, "
                    + "{Marks} row(s) of the old source_marks table ({New} of them needed a new mark) — {Unplaced} "
                    + "without an anchor (kept in the backup), {Conflicts} id(s) whose cell was already taken by another.",
                    idsUebernommen,
                    markenUebernommen,
                    markenNeu,
                    unplatziert,
                    idKonflikte);
            }

            foreach (string quelle in SourceStore.Sources)
            {
                foreach (string art in MarkKind.All)
                {
                    string k = quelle + "|" + art;
                    if (!gelesen.ContainsKey(k) && !nachher.ContainsKey(k))
                    {
                        continue;
                    }

                    logger?.LogInformation(
                        "[Sub Scribe] source matrix: {Source} {Kind} — {Read} old row(s) → {Written} mark(s).",
                        quelle,
                        art,
                        gelesen.TryGetValue(k, out int g) ? g : 0,
                        nachher.TryGetValue(k, out int n) ? n : 0);
                }
            }

            return new Outcome(true, sicherung, gelesen, nachher, zusammengelegt,
                idsUebernommen, markenUebernommen, unplatziert, idKonflikte, markenNeu);
        }
        catch (Exception ex)
        {
            // A failed import run must not prevent the start. The table then stays
            // missing, so the next start runs it again — nothing counts as done that was not
            // done.
            logger?.LogWarning(
                "[Sub Scribe] could not fill the source matrix from the wide columns (continuing): {Msg}",
                ex.Message);
            return new Outcome(false, null, leer, leer, 0);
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
        Dictionary<string, SourceMatrixEntity> zeilen,
        Dictionary<string, int> gelesen)
    {
        if (!TableExists(conn, table))
        {
            return 0;
        }

        bool hatMedia = TableExists(conn, "media");
        string join = hatMedia ? " LEFT JOIN media m ON m.Id = e.MediaHash" : string.Empty;

        string Select(string column, string alias = "e") => ColumnExists(conn, table, column) ? alias + "." + column : "NULL";

        var spalten = new List<(string Name, string Expr)>
        {
            ("Id", Select("Id")),
            ("MediaHash", Select("MediaHash")),
            // F-M669: the track's position stands on the old row (`embeds.SubPos`). A sidecar
            // has none — it gets the fixed `SidecarPosition`, like every sidecar writer.
            ("SubPos", sidecar ? "NULL" : Select("SubPos")),
            ("Language", Select("Language")),
            ("HearingImpaired", Select("HearingImpaired")),
            ("ImdbId", sidecar ? Select("ImdbId") : (hatMedia ? "m.ImdbId" : "NULL")),
            ("TmdbId", sidecar ? Select("TmdbId") : (hatMedia ? "m.TmdbId" : "NULL")),
            ("Season", sidecar ? Select("Season") : (hatMedia ? "m.Season" : "NULL")),
            ("Episode", sidecar ? Select("Episode") : (hatMedia ? "m.Episode" : "NULL")),
        };

        foreach (string quelle in SourceStore.Sources)
        {
            string prefix = PrefixOf(quelle);
            if (!ColumnExists(conn, table, prefix + "UploadedAt"))
            {
                continue;
            }

            spalten.Add((prefix + "DownloadId", Select(prefix + "DownloadId")));
            spalten.Add((prefix + "UploadId", Select(prefix + "UploadId")));
            spalten.Add((prefix + "UploadedAt", Select(prefix + "UploadedAt")));
        }

        string sql = "SELECT " + string.Join(", ", spalten.Select(s => s.Expr)) + " FROM " + table + " e" + join + ";";

        int n = 0;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var werte = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (int i = 0; i < spalten.Count; i++)
                {
                    werte[spalten[i].Name] = ReadValue(r, i);
                }

                string language = werte["Language"] as string ?? string.Empty;
                bool? hi = werte["HearingImpaired"] is long h ? h != 0 : werte["HearingImpaired"] is bool b ? b : null;
                string mediaHash = werte["MediaHash"] as string ?? string.Empty;
                // F-M669: a schema 17 row has NO position — then it stays null and the mark
                // is the pair-wide bridge that a reader without a position still finds.
                int? subPos = sidecar
                    ? SourceStore.SidecarPosition
                    : AsInt(werte["SubPos"]);

                foreach (string quelle in SourceStore.Sources)
                {
                    string prefix = PrefixOf(quelle);
                    if (!werte.ContainsKey(prefix + "UploadedAt"))
                    {
                        continue;
                    }

                    var zeit = werte[prefix + "UploadedAt"] as DateTime?;
                    string? abrufId = werte[prefix + "DownloadId"] as string;
                    string? einsendeId = werte[prefix + "UploadId"] as string;

                    // F-M668: a row is a mark even when it only carries a submission id
                    // (schema 11 knew no upload time). Until now it counted via the column; now
                    // the id itself counts — what stands here would otherwise be lost with the column.
                    if (zeit == null && string.IsNullOrEmpty(abrufId) && string.IsNullOrEmpty(einsendeId))
                    {
                        continue;
                    }

                    n++;
                    string art = MarkKind.ForTrack(hi == true);
                    gelesen[quelle + "|" + art] = gelesen.TryGetValue(quelle + "|" + art, out int g) ? g + 1 : 1;

                    Lege(zeilen, new SourceMatrixEntity
                    {
                        MediaHash = mediaHash,
                        ImdbId = werte["ImdbId"] as string ?? string.Empty,
                        TmdbId = werte["TmdbId"] as string ?? string.Empty,
                        Source = quelle,
                        Kind = art,
                        Language = SourceStore.Normalise(language),
                        Season = AsInt(werte["Season"]),
                        Episode = AsInt(werte["Episode"]),
                        SubPos = subPos,
                        HearingImpaired = hi,
                        ClosedAt = zeit,
                        SourceId = abrufId,
                        UploadId = einsendeId,
                    }, LegacyMatrixKeys.AnchorOf(mediaHash, null));
                }
            }
        }

        return n;
    }

    /// <summary>Reads the attachment stamps of the media rows as <c>file</c> marks (F-M557).</summary>
    private static int LeseDateien(
        SqliteConnection conn, Dictionary<string, SourceMatrixEntity> zeilen, Dictionary<string, int> gelesen)
    {
        if (!TableExists(conn, "media"))
        {
            return 0;
        }

        var spalten = new List<(string Name, string Expr)>
        {
            ("Id", "Id"),
            ("ImdbId", ColumnExists(conn, "media", "ImdbId") ? "ImdbId" : "NULL"),
            ("TmdbId", ColumnExists(conn, "media", "TmdbId") ? "TmdbId" : "NULL"),
            ("Season", ColumnExists(conn, "media", "Season") ? "Season" : "NULL"),
            ("Episode", ColumnExists(conn, "media", "Episode") ? "Episode" : "NULL"),
        };

        foreach (string quelle in SourceStore.Sources)
        {
            string spalte = quelle switch
            {
                SourceStore.Subdl => "CompleteSubdl",
                SourceStore.TvSubtitles => "CompleteTvSubtitles",
                _ => "CompleteMsub",
            };

            spalten.Add((spalte, ColumnExists(conn, "media", spalte) ? spalte : "NULL"));
        }

        string sql = "SELECT " + string.Join(", ", spalten.Select(s => s.Expr)) + " FROM media;";
        int n = 0;

        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var werte = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (int i = 0; i < spalten.Count; i++)
            {
                werte[spalten[i].Name] = ReadValue(r, i);
            }

            string mediaHash = werte["Id"] as string ?? string.Empty;

            foreach (string quelle in SourceStore.Sources)
            {
                string spalte = quelle switch
                {
                    SourceStore.Subdl => "CompleteSubdl",
                    SourceStore.TvSubtitles => "CompleteTvSubtitles",
                    _ => "CompleteMsub",
                };

                var zeit = werte[spalte] as DateTime?;
                if (zeit == null)
                {
                    continue;
                }

                n++;
                string k = quelle + "|" + MarkKind.File;
                gelesen[k] = gelesen.TryGetValue(k, out int g) ? g + 1 : 1;

                Lege(zeilen, new SourceMatrixEntity
                {
                    MediaHash = mediaHash,
                    ImdbId = werte["ImdbId"] as string ?? string.Empty,
                    TmdbId = werte["TmdbId"] as string ?? string.Empty,
                    Source = quelle,
                    Kind = MarkKind.File,
                    Language = string.Empty,
                    Season = AsInt(werte["Season"]),
                    Episode = AsInt(werte["Episode"]),
                    ClosedAt = zeit,
                }, LegacyMatrixKeys.AnchorOf(mediaHash, null));
            }
        }

        return n;
    }

    /// <summary>Reads the pack rows as <c>pack</c> marks — proof, fingerprint and rejection.</summary>
    private static int LesePacks(
        SqliteConnection conn, Dictionary<string, SourceMatrixEntity> zeilen, Dictionary<string, int> gelesen)
    {
        if (!TableExists(conn, "packs"))
        {
            return 0;
        }

        string S(string column) => ColumnExists(conn, "packs", column) ? column : "NULL";
        var spalten = new List<(string Name, string Expr)>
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

        string sql = "SELECT " + string.Join(", ", spalten.Select(s => s.Expr)) + " FROM packs;";
        int n = 0;

        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var werte = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (int i = 0; i < spalten.Count; i++)
            {
                werte[spalten[i].Name] = ReadValue(r, i);
            }

            string imdb = werte["ImdbId"] as string ?? string.Empty;
            if (string.IsNullOrEmpty(imdb))
            {
                // Without a series no anchor and thus no row — the same rule as F-M514: without a
                // business key there is no row. The packs row itself stays untouched.
                continue;
            }

            int season = AsInt(werte["Season"]) ?? 0;
            bool? hi = werte["HearingImpaired"] is long h ? h != 0 : (werte["HearingImpaired"] is bool b ? b : null);
            // F-M642: a row from the time before the source column belonged to SubDL — back then SubDL
            // was the only source with containers.
            string quelle = werte["Source"] as string is { Length: > 0 } s ? s : SourceStore.Subdl;

            n++;
            string k = quelle + "|" + MarkKind.Pack;
            gelesen[k] = gelesen.TryGetValue(k, out int g) ? g + 1 : 1;

            Lege(zeilen, new SourceMatrixEntity
            {
                ImdbId = imdb,
                Source = quelle,
                Kind = MarkKind.Pack,
                Language = SourceStore.Normalise(werte["Language"] as string),
                Season = season,
                HearingImpaired = hi,
                ClosedAt = werte["UploadedAt"] as DateTime?,
                Fingerprint = werte["Fingerprint"] as string,
                SourceId = werte["PackId"] as string,
                RefusalReason = werte["RefusalReason"] as string,
                RefusedAt = werte["RefusedAt"] as DateTime?,
                RefusalSignature = werte["RefusedSignature"] as string,
            }, LegacyMatrixKeys.AnchorOf(null, imdb, season));
        }

        return n;
    }

    // ---------------------------------------------------------------------------------------------
    // F-M670: the two remnants of the second legacy set — the id column `SubdlId` and the legacy table
    // `source_marks`. Both are read, taken into the matrix and then dropped.
    // ---------------------------------------------------------------------------------------------

    /// <summary>F-M670: the column name of the second legacy set on <c>embeds</c> and <c>sidecars</c>.</summary>
    private const string SubdlIdColumn = "SubdlId";

    /// <summary>
    /// F-M670: the mark columns of the track kinds. The pair-wide DELETE (F-M669) hangs on THEM — the
    /// id column alone says nothing about a position.
    /// </summary>
    private static readonly string[] MarkColumns =
    {
        "SubdlUploadedAt", "TvSubtitlesUploadedAt", "MoviesubtitlesUploadedAt",
    };

    /// <summary>
    /// F-M670: a value of the old id column, together with everything its mark needs. <see cref="SubPos"/>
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
    /// F-M670: a row of the legacy table <c>source_marks</c>, together with the language and position of its owner row.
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
    /// F-M670: reads the id column on <c>embeds</c> and <c>sidecars</c> — per row with language, variant,
    /// position and status, because only the status says whether the id is a submission (<c>uploaded</c>) or
    /// a find.
    /// </summary>
    private static List<LegacyIdValue> LeseSubdlIds(SqliteConnection conn)
    {
        var werte = new List<LegacyIdValue>();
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
                werte.Add(new LegacyIdValue(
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

        return werte;
    }

    /// <summary>
    /// F-M670: reads the legacy table <c>source_marks</c> and takes language, variant and position from the
    /// row its <c>OwnerKey</c> points to. If the owner row is missing, the anchor stays empty and the
    /// row is counted as "not placeable" — it then lives only in the backup.
    /// </summary>
    private static List<LegacyMark> LeseSourceMarks(SqliteConnection conn)
    {
        var marken = new List<LegacyMark>();
        if (!TableExists(conn, "source_marks"))
        {
            return marken;
        }

        bool hatEmbeds = TableExists(conn, "embeds");
        bool hatSidecars = TableExists(conn, "sidecars");
        bool hatMedia = TableExists(conn, "media");

        var spalten = new List<(string Name, string Expr)>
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

        string sql = "SELECT " + string.Join(", ", spalten.Select(s => s.Expr)) + " FROM source_marks s"
                     + (hatEmbeds ? " LEFT JOIN embeds e ON e.Id = s.OwnerKey" : string.Empty)
                     + (hatSidecars ? " LEFT JOIN sidecars c ON c.Id = s.OwnerKey" : string.Empty)
                     + (hatMedia ? " LEFT JOIN media m ON m.Id = COALESCE(e.MediaHash, c.MediaHash)" : string.Empty)
                     + ";";

        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var werte = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (int i = 0; i < spalten.Count; i++)
            {
                werte[spalten[i].Name] = ReadValue(r, i);
            }

            string embedHash = werte["EmbedHash"] as string ?? string.Empty;
            string sideHash = werte["SideHash"] as string ?? string.Empty;
            bool aufSpur = !string.IsNullOrEmpty(embedHash);

            marken.Add(new LegacyMark(
                werte["Source"] as string ?? string.Empty,
                werte["DownloadId"] as string,
                werte["UploadId"] as string,
                werte["UploadedAt"] as DateTime?,
                werte["CompletedAt"] as DateTime?,
                aufSpur ? embedHash : sideHash,
                aufSpur ? AsInt(werte["EmbedPos"]) ?? SourceStore.SidecarPosition : SourceStore.SidecarPosition,
                (aufSpur ? werte["EmbedLang"] as string : werte["SideLang"] as string) ?? string.Empty,
                AsHi(aufSpur ? werte["EmbedHi"] : werte["SideHi"]),
                AlsText(werte["ImdbId"]),
                AlsText(werte["TmdbId"]),
                AsInt(werte["Season"]),
                AsInt(werte["Episode"])));
        }

        return marken;
    }

    private static (int Taken, int Conflicts) UebernimmSubdlIds(
        SqliteConnection conn, SqliteTransaction tx, List<LegacyIdValue> werte)
    {
        int genommen = 0, konflikte = 0;
        foreach (var wert in werte)
        {
            if (wert.Unplaced)
            {
                continue;
            }

            bool hi = wert.HearingImpaired == true;
            string key = LegacyMatrixKeys.KeyOf(
                LegacyMatrixKeys.AnchorOf(wert.MediaHash, null), SourceStore.Subdl,
                MarkKind.ForTrack(hi), wert.Language, hi, wert.SubPos);
            if (string.IsNullOrEmpty(key))
            {
                continue;
            }

            // F-M670: the STATUS decides which field carries the id. `uploaded` means: this is the
            // submission (F-M435/UploadId). Everything else is a FIND (download, rejected candidate)
            // and belongs into `SourceId` as the entry id — the direction in which the old column
            // was written is thereby preserved.
            bool eingesendet = string.Equals(wert.Status, "uploaded", StringComparison.Ordinal);
            string primaer = eingesendet ? "UploadId" : "SourceId";
            string sekundaer = eingesendet ? "SourceId" : "UploadId";

            var (existiert, sourceId, uploadId) = LadeZellen(conn, tx, key);
            if (!existiert)
            {
                // No mark present: the id itself is the proof. The timestamp stays empty —
                // nothing is invented; for `uploaded` the submission id closes the mark (Mark.IsClosed).
                FuegeZeileEin(conn, tx, key, wert, primaer);
                genommen++;
                continue;
            }

            string? belegt = primaer == "UploadId" ? uploadId : sourceId;
            if (string.IsNullOrEmpty(belegt) || IstEigeneMarke(belegt))
            {
                // Empty or only a self-assigned mark (`own:…`): the real identifier wins — it
                // is the only one with which the entry can be addressed at the source.
                SetzeZelle(conn, tx, key, primaer, wert.Value);
                genommen++;
                continue;
            }

            if (string.Equals(belegt, wert.Value, StringComparison.Ordinal))
            {
                continue;
            }

            string? frei = sekundaer == "UploadId" ? uploadId : sourceId;
            if (string.IsNullOrEmpty(frei))
            {
                // The other cell of the same mark is free: two identifiers of the same submission are
                // no contradiction (F-M435: upload and entry id lie in different ranges).
                SetzeZelle(conn, tx, key, sekundaer, wert.Value);
                genommen++;
                continue;
            }

            if (string.Equals(frei, wert.Value, StringComparison.Ordinal))
            {
                continue;
            }

            // Both cells already carry something else. Nothing is overwritten; the value lives on in the
            // backup and the run reports it.
            konflikte++;
        }

        return (genommen, konflikte);
    }

    private static (int Taken, int New) UebernimmSourceMarks(
        SqliteConnection conn, SqliteTransaction tx, List<LegacyMark> marken)
    {
        int genommen = 0, neu = 0;
        foreach (var marke in marken)
        {
            if (marke.Unplaced || string.IsNullOrEmpty(marke.Source))
            {
                continue;
            }

            bool hi = marke.HearingImpaired == true;
            string key = LegacyMatrixKeys.KeyOf(
                LegacyMatrixKeys.AnchorOf(marke.MediaHash, null), marke.Source,
                MarkKind.ForTrack(hi), marke.Language, hi, marke.SubPos);
            if (string.IsNullOrEmpty(key))
            {
                continue;
            }

            // The completion time of the legacy table is the submission; `CompletedAt` is the second
            // proof of the same source and only steps in when no submission time stands.
            DateTime? geschlossen = marke.UploadedAt ?? marke.CompletedAt;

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
            cmd.Parameters.AddWithValue("$MediaHash", marke.MediaHash);
            cmd.Parameters.AddWithValue("$ImdbId", marke.ImdbId ?? string.Empty);
            cmd.Parameters.AddWithValue("$TmdbId", marke.TmdbId ?? string.Empty);
            cmd.Parameters.AddWithValue("$Source", marke.Source);
            cmd.Parameters.AddWithValue("$Kind", MarkKind.ForTrack(hi));
            cmd.Parameters.AddWithValue("$Language", SourceStore.Normalise(marke.Language));
            cmd.Parameters.AddWithValue("$Season", (object?)marke.Season ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$Episode", (object?)marke.Episode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$SubPos", marke.SubPos);
            cmd.Parameters.AddWithValue("$HearingImpaired", hi ? 1 : 0);
            cmd.Parameters.AddWithValue("$ClosedAt", MomentOderNull(geschlossen));
            cmd.Parameters.AddWithValue("$SourceId", LeerOderWert(marke.DownloadId));
            cmd.Parameters.AddWithValue("$UploadId", LeerOderWert(marke.UploadId));
            cmd.Parameters.AddWithValue("$Written", DateTime.UtcNow);
            cmd.ExecuteNonQuery();
            genommen++;
            if (!hatteZeile)
            {
                neu++;
            }
        }

        return (genommen, neu);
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

    private static void SetzeZelle(SqliteConnection conn, SqliteTransaction tx, string id, string spalte, string wert)
    {
        // `spalte` is one of the two constants from this caller — no text from foreign hands.
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE source_matrix SET " + spalte + " = $wert, Written = $written WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$wert", wert);
        cmd.Parameters.AddWithValue("$written", DateTime.UtcNow);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    private static void FuegeZeileEin(
        SqliteConnection conn, SqliteTransaction tx, string id, LegacyIdValue wert, string spalte)
    {
        bool hi = wert.HearingImpaired == true;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT OR IGNORE INTO source_matrix (Id, MediaHash, ImdbId, TmdbId, Source, Kind, Language, Season, "
            + "Episode, SubPos, HearingImpaired, SourceId, UploadId, Written) "
            + "VALUES ($Id, $MediaHash, $ImdbId, $TmdbId, $Source, $Kind, $Language, $Season, $Episode, $SubPos, "
            + "$HearingImpaired, $SourceId, $UploadId, $Written);";
        cmd.Parameters.AddWithValue("$Id", id);
        cmd.Parameters.AddWithValue("$MediaHash", wert.MediaHash);
        cmd.Parameters.AddWithValue("$ImdbId", wert.ImdbId ?? string.Empty);
        cmd.Parameters.AddWithValue("$TmdbId", wert.TmdbId ?? string.Empty);
        cmd.Parameters.AddWithValue("$Source", SourceStore.Subdl);
        cmd.Parameters.AddWithValue("$Kind", MarkKind.ForTrack(hi));
        cmd.Parameters.AddWithValue("$Language", SourceStore.Normalise(wert.Language));
        cmd.Parameters.AddWithValue("$Season", (object?)wert.Season ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$Episode", (object?)wert.Episode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$SubPos", wert.SubPos);
        cmd.Parameters.AddWithValue("$HearingImpaired", hi ? 1 : 0);
        cmd.Parameters.AddWithValue("$SourceId", spalte == "SourceId" ? wert.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$UploadId", spalte == "UploadId" ? wert.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$Written", DateTime.UtcNow);
        cmd.ExecuteNonQuery();
    }

    /// <summary>A self-assigned mark (<c>own:…</c>) is a placeholder, not an identifier of the source.</summary>
    private static bool IstEigeneMarke(string? id)
        => id != null && id.StartsWith("own:", StringComparison.Ordinal);

    private static object LeerOderWert(string? wert)
        => string.IsNullOrEmpty(wert) ? DBNull.Value : wert;

    private static string? AlsText(object? wert)
        => wert switch
        {
            null => null,
            string s => s.Length == 0 ? null : s,
            long l => l.ToString(CultureInfo.InvariantCulture),
            int i => i.ToString(CultureInfo.InvariantCulture),
            _ => Convert.ToString(wert, CultureInfo.InvariantCulture),
        };

    private static bool? AsHi(object? wert)
        => wert switch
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
        Dictionary<string, SourceMatrixEntity> zeilen, SourceMatrixEntity neu, string anchor)
    {
        // F-M669: the position is part of the key of the track kinds; `file`/`pack` carry none.
        string key = LegacyMatrixKeys.KeyOf(
            anchor, neu.Source, neu.Kind, neu.Language, neu.HearingImpaired == true, neu.SubPos);
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        neu.Id = key;
        if (neu.SourceId != null && neu.SourceId.Length == 0)
        {
            neu.SourceId = null;
        }

        if (neu.Fingerprint != null && neu.Fingerprint.Length == 0)
        {
            neu.Fingerprint = null;
        }

        neu.Written = DateTime.UtcNow;

        if (neu.UploadId != null && neu.UploadId.Length == 0)
        {
            neu.UploadId = null;
        }

        if (neu.RefusalSignature != null && neu.RefusalSignature.Length == 0)
        {
            neu.RefusalSignature = null;
        }

        if (!zeilen.TryGetValue(key, out var vorhanden))
        {
            zeilen[key] = neu;
            return;
        }

        if (neu.ClosedAt != null && (vorhanden.ClosedAt == null || neu.ClosedAt > vorhanden.ClosedAt))
        {
            vorhanden.ClosedAt = neu.ClosedAt;

            // The id belongs to the verdict: the mark was closed at THIS time by THIS
            // entry. An id from the earlier timestamp next to the later date would be false
            // information — which is why it moves along (entry id and submission id).
            if (!string.IsNullOrEmpty(neu.SourceId))
            {
                vorhanden.SourceId = neu.SourceId;
            }

            if (!string.IsNullOrEmpty(neu.UploadId))
            {
                vorhanden.UploadId = neu.UploadId;
            }
        }

        vorhanden.SourceId ??= neu.SourceId;
        vorhanden.UploadId ??= neu.UploadId;
        vorhanden.Fingerprint ??= neu.Fingerprint;
        vorhanden.MtimeUnix ??= neu.MtimeUnix;
        vorhanden.RefusalReason ??= neu.RefusalReason;
        vorhanden.RefusedAt ??= neu.RefusedAt;
        vorhanden.RefusalSignature ??= neu.RefusalSignature;
        if (string.IsNullOrEmpty(vorhanden.ImdbId))
        {
            vorhanden.ImdbId = neu.ImdbId;
        }

        if (string.IsNullOrEmpty(vorhanden.TmdbId))
        {
            vorhanden.TmdbId = neu.TmdbId;
        }

        if (string.IsNullOrEmpty(vorhanden.MediaHash))
        {
            vorhanden.MediaHash = neu.MediaHash;
        }
    }

    /// <summary>Writes the rows in one pass. <c>INSERT OR IGNORE</c> — an existing mark wins.</summary>
    private static int Schreibe(SqliteConnection conn, SqliteTransaction tx, IEnumerable<SourceMatrixEntity> zeilen)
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
        foreach (var z in zeilen)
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

    private static object MomentOderNull(object? wert)
        => wert switch
        {
            null => DBNull.Value,
            DateTime dt => dt,
            string s when s.Length == 0 => DBNull.Value,
            _ => wert,
        };

    // ---------------------------------------------------------------------------------------------
    // Small helpers: ask for columns, read values, fold in WAL.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// F-M668: the legacy columns that this run imports AND then drops. ONE list, so that
    /// "what is imported" and "what falls" cannot drift apart — a column that is
    /// imported but not removed would be the duplicate data set that F-M668 forbids.
    /// </summary>
    private static readonly (string Table, string[] Columns)[] LegacyColumnsByTable =
    {
        ("embeds", new[]
        {
            "SubdlDownloadId", "SubdlUploadId", "SubdlUploadedAt",
            "TvSubtitlesDownloadId", "TvSubtitlesUploadId", "TvSubtitlesUploadedAt",
            "MoviesubtitlesDownloadId", "MoviesubtitlesUploadId", "MoviesubtitlesUploadedAt",
            // F-M670: the last id column of its own. It carries "the id to which this verdict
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
        var gefunden = new List<(string, string)>();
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
                    gefunden.Add((table, column));
                }
            }
        }

        return gefunden;
    }

    /// <summary>
    /// F-M668/F-M669: the fields that the matrix has added since step A/B. An older file carries
    /// the table without them — the insert command would otherwise fail.
    /// </summary>
    private static void EnsureMatrixColumns(SqliteConnection conn, SqliteTransaction tx)
    {
        foreach (var (column, ddl) in new[]
                 {
                     ("UploadId", "ALTER TABLE source_matrix ADD COLUMN UploadId TEXT NULL;"),
                     ("RefusalSignature", "ALTER TABLE source_matrix ADD COLUMN RefusalSignature TEXT NULL;"),
                     // F-M669: the track position (null for file/pack, -1 for a sidecar).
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
    /// F-M668: what stands in a file — per source and kind the number of marks in the matrix and the
    /// number of remnants still waiting for an import. The format switch (F-M637) thereby checks
    /// that the new file really carries the predecessor's marks.
    /// <para>
    /// F-M670: since 21.11.2026, "remnants" also means the legacy table <c>source_marks</c> — a second
    /// mark table in the new file would be the same duplicate set as a wide column.
    /// </para>
    /// </summary>
    /// <param name="path">Path of a data file.</param>
    /// <returns>Marks per "source|kind" and the number of legacy columns and tables still present.</returns>
    public static (Dictionary<string, int> Marks, int LegacyColumns) Inspect(string path)
    {
        var marken = new Dictionary<string, int>(StringComparer.Ordinal);
        if (!File.Exists(path))
        {
            return (marken, 0);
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
            return (marken, reste);
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Source, Kind, COUNT(*) FROM source_matrix GROUP BY Source, Kind;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            marken[r.GetString(0) + "|" + r.GetString(1)] = r.GetInt32(2);
        }

        return (marken, reste);
    }

    /// <summary>The column prefix of a source in the wide columns.</summary>
    private static string PrefixOf(string source) => source switch
    {
        SourceStore.Subdl => "Subdl",
        SourceStore.TvSubtitles => "TvSubtitles",
        _ => "Moviesubtitles",
    };

    private static int? AsInt(object? wert)
        => wert switch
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

        object wert = reader.GetValue(ordinal);
        if (wert is string text)
        {
            if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var zeit))
            {
                return zeit;
            }

            return text;
        }

        return wert;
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
/// F-M667/F-M672: the two key builders of the OLD mark matrix. They stand here and no longer in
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
/// F-M667: ONE mark per (medium, source, kind) — the row shape of the OLD mark matrix
/// <c>source_matrix</c>. Since schema 23 (F-M672) it stands here because only the import run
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

    /// <summary>IMDb identifier of the medium (for a series the series identifier, F-M191).</summary>
    public string ImdbId { get; set; } = string.Empty;

    /// <summary>TMDb identifier of the medium (for a series the series identifier, F-M191).</summary>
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

    /// <summary>HI variant of the row, three-valued as everywhere in the store (F-M285).</summary>
    public bool? HearingImpaired { get; set; }

    /// <summary>The verdict "closed" for this source and kind; null means open.</summary>
    public DateTime? ClosedAt { get; set; }

    /// <summary>Content signature for <c>file</c> and <c>pack</c> (F-M466/F-M562).</summary>
    public string? Fingerprint { get; set; }

    /// <summary>Modification time of the file in Unix seconds, to which <see cref="Fingerprint"/> belongs.</summary>
    public long? MtimeUnix { get; set; }

    /// <summary>The id AT THE SOURCE — the entry from which the subtitle came; for a pack the container.</summary>
    public string? SourceId { get; set; }

    /// <summary>F-M669: the position of the track in the video — set only for <c>track</c>/<c>track-hi</c>.</summary>
    public int? SubPos { get; set; }

    /// <summary>F-M668: the id of the SUBMISSION at this source (separate number range, F-M435).</summary>
    public string? UploadId { get; set; }

    /// <summary>The reason for which the source refused.</summary>
    public string? RefusalReason { get; set; }

    /// <summary>When the refusal happened (UTC).</summary>
    public DateTime? RefusedAt { get; set; }

    /// <summary>F-M650: the season signature on which a refusal is based.</summary>
    public string? RefusalSignature { get; set; }

    /// <summary>When the row was last written (UTC).</summary>
    public DateTime Written { get; set; } = DateTime.UtcNow;
}
