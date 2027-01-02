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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.SubScribe.Pipeline;
using Jellyfin.Plugin.SubScribe.Registry;

namespace Jellyfin.Plugin.SubScribe.Data;

/// <summary>
/// ST-03: what a compaction attempt left behind. Three states, because two of them need different
/// log lines and only one of them means the file actually got smaller.
/// </summary>
/// ST-03: compacted / recovered / broken, so a failed rebuild is visible instead of silent.
public enum CompactOutcome
{
    /// <summary>The rebuild finished; the file was released and shrunk.</summary>
    Compacted,

    /// <summary>
    /// The rebuild failed, but the file was rebuilt from its own rows into a fresh one (ST-03) —
    /// usable AND smaller. Distinct from <see cref="Compacted"/>: the rows were rewritten, not the
    /// pages merely released.
    /// </summary>
    Repaired,

    /// <summary>The rebuild failed, but the database was reopened — usable, NOT shrunk.</summary>
    Recovered,

    /// <summary>The rebuild failed and the database could not be reopened — restart required.</summary>
    Broken
}

/// <summary>
/// Central data context for Sub Scribe. One SQLite file, five clearly separated areas:
/// <list type="number">
/// <item><description>0 — file compatibility (schema/plugin/Jellyfin version)</description></item>
/// <item><description>1 — OSHash cache (path → file hash, disposable)</description></item>
/// <item><description>2 — video files, each with its embedded subtitle tracks beneath it</description></item>
/// <item><description>3 — sidecar .srt files, keyed by content</description></item>
/// <item><description>4 — burned download candidates</description></item>
/// <item><description>5 — cumulative GUI counters (one row)</description></item>
/// </list>
/// <para>
/// Every area is keyed by a business key carried in the document's own Id field, never by an
/// auto-assigned id. That is the correction of ST-13: with an auto id, an upsert of a "new" row
/// can never find the row it means to update, which is what silently produced duplicates. It cannot
/// happen now because the key is computed, not assigned.
/// </para>
/// <para>
/// Why SQLite through Entity Framework Core rather than the document store this replaced: Jellyfin
/// already ships <c>Microsoft.EntityFrameworkCore.Sqlite</c> and its native <c>libe_sqlite3</c>, and
/// its <c>PluginLoadContext</c> resolves an assembly the plugin does not carry from the host. With
/// <c>ExcludeAssets=runtime</c> on that package NOTHING rides langs in the ZIP, where the previous
/// engine had to ship its whole 510 KB engine. The provider's own service set (connection pooling,
/// change tracking, migrations surface, <c>VACUUM</c>) is part of what the host already pays for.
/// </para>
/// <para>
/// The store is a file of this plugin's own, never Jellyfin's <c>jellyfin.db</c>. Jellyfin offers
/// plugins no database interface at all, and its own schema is rebuilt by its migrations; a plugin
/// writing there would lose data on a server update.
/// </para>
/// </summary>
public sealed class ScribeDbContext : IDisposable
{
    /// <summary>
    /// Structure version of the data file. Increase whenever the stored shape changes in a way an
    /// older build could not survive.
    /// </summary>
    // ST-14: the schema marker the compatibility row carries.
    // ST-06/ST-06/ST-06 (02.10.2026): raised to 2. The stored shape changed — a subtitle row now
    // carries `Forced` beside `HearingImpaired`, and the media record no longer carries the download
    // mark (`SubtitlesDownloadedAt` / `SubtitlesDownloadedLanguages`). Per ST-14 there is no
    // migration: the marker makes the change visible, the older records are ignored rather than
    // rewritten, and a reset (CF-04) is the intended path.
    // LG-04 (02.10.2026): raised to 3. The status row's two quality counters were renamed
    // (`QaRejectedDownload`/`QaRejectedUpload` -> `RejectedDownload`/`RejectedUpload`) because they
    // now count every fetched-and-discarded candidate, not the QA gates alone. An older build reading
    // this file finds neither field and reports 0, which is why the marker moves with the rename.
    // LG-03 (07.10.2026): raised to 4. The status row gained `FittedToAudio` — the count of
    // downloaded subtitles the run fitted to their audio track. An older build reading this file
    // finds no such field and reports 0, which is why the marker moves with the addition.
    // ST-13 (08.10.2026): raised to 5. The FILE CHANGED FORMAT — a SQLite database replacing the
    // document store, named subdl-scribe.sqlite (ST-13). An older build opening this file finds no
    // document header and reports a broken store; the marker is what makes that loud instead of
    // silent. The old file is imported once on first start and kept as a .bak (ST-14).
    // TM-15 (15.11.2026): raised to 13. The MEDIA record gained `TvstShowId` — the number of the series
    // at tvsubtitles.net, on the same level as TmdbId and ImdbId. The column is pulled langs at start
    // (the identifier model), so an existing data set stays valid and readable; the marker moves
    // langs because an older build does not know the field and would silently
    // lose it when writing.
    // TM-14 (15.11.2026): raised to 14. The third source gets its own columns — one per source and
    // direction (MoviesubtitlesDownloadId, MoviesubtitlesUploadId) plus the upload time
    // (MoviesubtitlesUploadedAt) on `sidecars` AND `embeds`, and the MEDIA record the film number of the
    // other side (`MsubMovieId`, the same level as TvstShowId). Pulled langs at start
    // (the identifier model), existing rows stay untouched and read the new
    // fields as null.
    // SR-04 (draft): the marker stays at 17. The store does switch its file (sub-scribe.sqlite) and
    // gets the table of source proofs (source_marks), but that is additive — the old data set stays
    // fully readable, and a marker jump would pull the data checks of the test harnesses onto a
    // state that has not been built yet.
    // ST-19 (21.11.2026): raised to 19. The mark matrix (`source_matrix`) is the ONLY truth for
    // source verdicts; the wide source columns on `embeds`, `sidecars`, `media` and `packs` are REMOVED
    // from the file (no duplicate data set) — the import at start fills the matrix from
    // them and then drops them in the same transaction (see SourceMatrixMigration). The marker
    // rises because the file afterwards carries a table and no longer has columns that an older build
    // expects. The import itself does NOT hang on the marker: it runs as long as legacy columns stand
    // in the file, so that an aborted run is caught up on the next start.
    // ST-19 (21.11.2026): raised to 20. The track position belongs in the key of the track kinds — one
    // row per (medium, source, language, HI, position) instead of one per pair. The column `SubPos` is
    // additive (null for `file`/`pack`, -1 for a sidecar); a file from schema 19 keeps its
    // pair-wide rows as a bridge (SubPos null) until the next mark adds the position.
    // ST-19 (21.11.2026): raised to 21. The last two remnants of a second legacy set fall — the
    // legacy table `source_marks` (one proof per pair of track and source, without reader or writer) and
    // the id column `SubdlId` on `embeds`/`sidecars` ("SubDL upload or download id this verdict refers
    // to"). Both are imported into the matrix in the SAME transaction and removed afterwards: every
    // source id then stands EXACTLY ONCE in `source_matrix` (`SourceId` = entry/find, `UploadId` =
    // submission). The marker rises because the file afterwards no longer has a table and two columns
    // that an older build reads or writes.
    /// <summary>
    /// ST-21/ST-19 (22.11.2026): raised to 23 with step B. The rise has two halves, and both
    /// are ONE state: (a) the three source tables `upload`/`reference`/`badapple` replace the
    /// mark matrix `source_matrix` and the table `rejected_candidates`, and the last foreign
    /// id column `OriginId` falls from `track`/`sidecar` (it then stands in `reference`); (b) the
    /// operator corrections to the identifier model — the pack hangs on the TRACK instead of the file
    /// (ST-19: `pack_track`), the id itself is the readable text with its mark (ST-20), and the
    /// sidecar carries an `&amp;` in the third field (ST-21). The marker rises because the
    /// file afterwards no longer has tables and columns that an older build reads or writes.
    /// Both halves run in the same run (`IdModel`), but hang on the CONTENT, not on the marker — an
    /// intermediate state in a file is caught up on the next start.
    /// </summary>
    public const int CurrentSchemaVersion = 26;

    /// <summary>
    /// ST-21/ST-19: the DDL of the four entity tables. It stands here, where the other tables
    /// are created, and is executed by <see cref="IdModel.EnsureTables"/> — the migration run needs
    /// it already BEFORE the store is opened, i.e. before there is a context that could create them.
    /// <para>
    /// The name of the tables IS the level: <c>pack</c>, <c>file</c>, <c>track</c>, <c>sidecar</c>. The
    /// keys are named like their identifier (<c>PackId</c>, <c>FileId</c>, <c>TrackId</c>) — there is no
    /// column left that is called "Id" and means something else.
    /// </para>
    /// </summary>
    public const string FileTableDdl =
        "CREATE TABLE IF NOT EXISTS file ("
        // ST-20: the id IS the text — `#yyyyy`.
        + "FileId TEXT NOT NULL PRIMARY KEY, "
        // ST-20/ST-19: NO PackId — membership is held by the container (`pack_track`).

        + "OsHash TEXT NULL, "
        + "FileName TEXT NULL, "
        + "Size INTEGER NULL, "
        + "MtimeUnix INTEGER NULL, "
        + "Path TEXT NULL, "
        + "JellyfinItemId TEXT NULL, "
        + "ImdbId TEXT NULL, "
        + "TmdbId TEXT NULL, "
        + "TvstShowId TEXT NULL, "
        + "MsubMovieId TEXT NULL, "
        + "SdId TEXT NULL, "
        + "IsSeries INTEGER NOT NULL DEFAULT 0, "
        + "Season INTEGER NULL, "
        + "Episode INTEGER NULL, "
        + "LanguagesAvailable TEXT NULL, "
        + "SubtitlesUploadedAt TEXT NULL, "
        + "LastSearchUtc TEXT NULL, "
        + "LastSearchLanguages TEXT NULL, "
        + "LastSearchEmptyUtc TEXT NULL, "
        // SR-28: the source situation with which the search stamp was written.
        + "LastSearchSources TEXT NULL, "
        + "LastSearchPerSource TEXT NULL, "
        + "Created TEXT NOT NULL DEFAULT '', "
        + "LastSeen TEXT NOT NULL DEFAULT '');";

    /// <summary>
    /// ST-21/ST-20: the DDL of the track table — identifier, file, pack of the TRACK, track number, content,
    /// origin. The foreign id (<c>OriginId</c>) has stood in <c>reference</c> since ST-19.
    /// </summary>
    public const string TrackTableDdl =
        "CREATE TABLE IF NOT EXISTS track ("
        // ST-20: `#yyyyy#zzz` — the file stands IN the id. ST-19: no PackId, no Display.
        + "TrackId TEXT NOT NULL PRIMARY KEY, "
        + "TrackNumber INTEGER NOT NULL DEFAULT 0, "
        + "MediaHash TEXT NOT NULL DEFAULT '', "
        + "SubPos INTEGER NOT NULL DEFAULT 0, "
        + "Language TEXT NOT NULL DEFAULT '', "
        + "HearingImpaired INTEGER NULL, "
        + "Forced INTEGER NULL, "
        + "ContentHash TEXT NULL, "
        + "Status TEXT NOT NULL DEFAULT '', "
        + "Reason TEXT NULL, "
        + "StatusAt TEXT NOT NULL DEFAULT '', "
        + "Origin TEXT NULL, "
        + "DetectionAttemptedAt TEXT NULL, "
        + "DetectionOutcome TEXT NULL, "
        + "GateVerdict TEXT NULL, "
        + "GateMeasuredAt TEXT NULL, "
        + "CueCount INTEGER NULL, "
        + "CharCount INTEGER NULL, "
        + "Created TEXT NOT NULL DEFAULT '', "
        + "LastSeen TEXT NOT NULL DEFAULT '');";

    /// <summary>ST-21/ST-20: the DDL of the sidecar table — the same levels, but without a pack.</summary>
    public const string SidecarTableDdl =
        "CREATE TABLE IF NOT EXISTS sidecar ("
        // ST-20: `#yyyyy&zzz` — the file stands IN the id. ST-21: no pack, hence no PackId.
        + "TrackId TEXT NOT NULL PRIMARY KEY, "
        + "TrackNumber INTEGER NOT NULL DEFAULT 0, "
        + "MediaHash TEXT NOT NULL DEFAULT '', "
        + "ContentHash TEXT NULL, "
        + "FileName TEXT NULL, "
        + "Path TEXT NULL, "
        + "Language TEXT NOT NULL DEFAULT '', "
        + "HearingImpaired INTEGER NULL, "
        + "Forced INTEGER NULL, "
        + "Status TEXT NOT NULL DEFAULT '', "
        + "Reason TEXT NULL, "
        + "StatusAt TEXT NOT NULL DEFAULT '', "
        + "Origin TEXT NULL, "
        + "ImdbId TEXT NULL, "
        + "TmdbId TEXT NULL, "
        + "IsSeries INTEGER NOT NULL DEFAULT 0, "
        + "Season INTEGER NULL, "
        + "Episode INTEGER NULL, "
        + "Created TEXT NOT NULL DEFAULT '', "
        + "LastSeen TEXT NOT NULL DEFAULT '');";

    /// <summary>ST-21/ST-20: the DDL of the pack table — identifier, season key, members, signature.</summary>
    public const string PackTableDdl =
        "CREATE TABLE IF NOT EXISTS pack ("
        // ST-20: `[xxxx]`.
        + "PackId TEXT NOT NULL PRIMARY KEY, "
        + "SeasonKey TEXT NOT NULL DEFAULT '', "
        + "Source TEXT NOT NULL DEFAULT 'subdl', "
        + "ImdbId TEXT NOT NULL DEFAULT '', "
        + "TmdbId TEXT NULL, "
        + "Season INTEGER NOT NULL DEFAULT 0, "
        + "Language TEXT NOT NULL DEFAULT '', "
        + "HearingImpaired INTEGER NULL, "
        + "ReleaseName TEXT NULL, "
        + "Signature TEXT NULL, "
        + "MtimeUnix INTEGER NULL, "
        + "EpisodeCount INTEGER NOT NULL DEFAULT 0, "
        + "Episodes TEXT NOT NULL DEFAULT '', "
        + "AbsorbedIds TEXT NULL, "
        + "Created TEXT NOT NULL DEFAULT '', "
        + "Updated TEXT NOT NULL DEFAULT '');";

    /// <summary>
    /// ST-19: the DDL of the mapping table <c>pack_track</c> — the members of a container. Both
    /// columns are real identifiers and real foreign keys: a membership without a container or without a
    /// track is none, and SQLite enforces that (foreign keys are enabled, see
    /// <c>ConfigurePragmas</c>).
    /// </summary>
    public const string PackTrackTableDdl =
        "CREATE TABLE IF NOT EXISTS pack_track ("
        + "PackId TEXT NOT NULL, "
        + "TrackId TEXT NOT NULL, "
        + "Added TEXT NOT NULL DEFAULT '', "
        + "PRIMARY KEY (PackId, TrackId), "
        + "FOREIGN KEY (PackId) REFERENCES pack (PackId) ON DELETE CASCADE, "
        + "FOREIGN KEY (TrackId) REFERENCES track (TrackId) ON DELETE CASCADE);";

    /// <summary>ST-21: the indexes of the four entity tables (addresses, not identities).</summary>
    public static readonly string[] IdModelIndexDdl =
    {
        "CREATE UNIQUE INDEX IF NOT EXISTS IX_file_OsHash ON file (OsHash);",
        "CREATE INDEX IF NOT EXISTS IX_file_ImdbId ON file (ImdbId);",
        "CREATE INDEX IF NOT EXISTS IX_file_Path ON file (Path);",
        "CREATE INDEX IF NOT EXISTS IX_file_JellyfinItemId ON file (JellyfinItemId);",
        // ST-19: the foreign key of `pack_track` points to `track (TrackId)`. SQLite requires a
        // UNIQUE index on the target column for that — with a file from schema 22, `track` still carries
        // the composed key (TrackId, FileId), and without this index the membership
        // could not be created ("foreign key mismatch").
        "CREATE UNIQUE INDEX IF NOT EXISTS IX_track_TrackId ON track (TrackId);",
        "CREATE INDEX IF NOT EXISTS IX_track_MediaHash ON track (MediaHash);",
        "CREATE INDEX IF NOT EXISTS IX_track_ContentHash ON track (ContentHash);",
        "CREATE INDEX IF NOT EXISTS IX_sidecar_ContentHash ON sidecar (ContentHash);",
        "CREATE UNIQUE INDEX IF NOT EXISTS IX_pack_SeasonKey ON pack (SeasonKey);",
        "CREATE INDEX IF NOT EXISTS IX_pack_ImdbId ON pack (ImdbId);",
    };

    /// <summary>
    /// ST-19: the indexes of the membership. They do NOT stand in <see cref="IdModelIndexDdl"/> because the
    /// table only comes into being once the four entity tables have their final form — before that its
    /// foreign key points to an intermediate name.
    /// </summary>
    public static readonly string[] PackTrackIndexDdl =
    {
        "CREATE UNIQUE INDEX IF NOT EXISTS IX_pack_track_PackTrack ON pack_track (PackId, TrackId);",
        "CREATE INDEX IF NOT EXISTS IX_pack_track_TrackId ON pack_track (TrackId);",
    };

    /// <summary>
    /// ST-19: the DDL of the three source tables. They stand here, where the other tables are created,
    /// and are created by <see cref="SourceStore.EnsureTables"/> — the migration run needs them
    /// already BEFORE the store is opened.
    /// <para>
    /// THE SOURCE IS A VALUE, NOT A TABLE: §5 of the concept. A fourth source creates rows in
    /// these three tables, not a column on every row of the store.
    /// </para>
    /// </summary>
    public const string UploadTableDdl =
        "CREATE TABLE IF NOT EXISTS upload ("
        + "SubjectId TEXT NOT NULL, "
        + "Source TEXT NOT NULL, "
        + "UploadedAt TEXT NULL, "
        + "RefusedAt TEXT NULL, "
        + "RefusedReason TEXT NULL, "
        + "RefusalSignature TEXT NULL, "
        + "Fingerprint TEXT NULL, "
        + "MtimeUnix INTEGER NULL, "
        + "Written TEXT NOT NULL DEFAULT '', "
        + "PRIMARY KEY (SubjectId, Source));";

    /// <summary>ST-19: the DDL of the references — the only place for a foreign identifier.</summary>
    public const string ReferenceTableDdl =
        "CREATE TABLE IF NOT EXISTS reference ("
        + "SubjectId TEXT NOT NULL, "
        + "Source TEXT NOT NULL, "
        + "DownloadSourceId TEXT NULL, "
        + "UploadedId TEXT NULL, "
        + "ItemId TEXT NULL, "
        + "SdId TEXT NULL, "
        + "Url TEXT NULL, "
        + "Written TEXT NOT NULL DEFAULT '', "
        + "PRIMARY KEY (SubjectId, Source));";

    /// <summary>ST-19: the DDL of the bad downloads — the foreign identifier that a report needs.</summary>
    /// <remarks>
    /// ST-36: <c>Member</c> stands in the key, not only in the row — a bad subtitle is a
    /// single sub, even when it came from a season pack. The key therefore reads
    /// (SubjectId, Source, SourceId, Member), and <c>Member</c> is empty for a single download.
    /// </remarks>
    public const string BadAppleTableDdl =
        "CREATE TABLE IF NOT EXISTS badapple ("
        + "SubjectId TEXT NOT NULL, "
        + "Source TEXT NOT NULL, "
        + "SourceId TEXT NOT NULL DEFAULT '', "
        + "Member TEXT NOT NULL DEFAULT '', "
        + "Language TEXT NOT NULL DEFAULT '', "
        + "Reason TEXT NOT NULL DEFAULT '', "
        + "Finding TEXT NOT NULL DEFAULT '', "
        + "NId TEXT NOT NULL DEFAULT '', "
        + "ReleaseName TEXT NOT NULL DEFAULT '', "
        + "Kind TEXT NOT NULL DEFAULT 'qa', "
        + "ReportedAt TEXT NULL, "
        + "ReportState TEXT NOT NULL DEFAULT 'open', "
        + "Written TEXT NOT NULL DEFAULT '', "
        + "PRIMARY KEY (SubjectId, Source, SourceId, Member));";

    /// <summary>ST-19: the indexes of the three source tables.</summary>
    public static readonly string[] SourceTableIndexDdl =
    {
        "CREATE INDEX IF NOT EXISTS IX_upload_Source ON upload (Source);",
        "CREATE INDEX IF NOT EXISTS IX_reference_Source ON reference (Source);",
        "CREATE INDEX IF NOT EXISTS IX_reference_DownloadSourceId ON reference (DownloadSourceId);",
        "CREATE INDEX IF NOT EXISTS IX_reference_UploadedId ON reference (UploadedId);",
        "CREATE INDEX IF NOT EXISTS IX_badapple_Source ON badapple (Source);",
        "CREATE INDEX IF NOT EXISTS IX_badapple_SubjectLanguage ON badapple (SubjectId, Language);",
    };

    /// <summary>
    /// ST-19: the DDL of the mark matrix. It stands here, where the other tables are created, and is
    /// executed by <see cref="SourceMatrixMigration"/> — the migration run needs it already
    /// BEFORE the store is opened, i.e. before there is a context that could create it.
    /// <para>
    /// ST-19: THIS TABLE HAS BECOME AN INTERMEDIATE STEP. It exists only for the one
    /// moment in which a file from schema 17 still carries its marks in wide columns: the
    /// import run writes them there and <see cref="IdModel"/> resolves them in the same start into
    /// <c>upload</c>/<c>reference</c> and drops them. A store that this build writes
    /// no longer knows it.
    /// </para>
    /// </summary>
    /// <summary>
    /// CF-16: the journal of the counted operations. One row per (operation, column) — the summary row
    /// can be rebuilt from it at any time, a twice-reported run counts exactly once
    /// thanks to the primary key.
    /// </summary>
    public const string CountEventDdl =
        "CREATE TABLE IF NOT EXISTS count_event ("
        + "Id TEXT NOT NULL PRIMARY KEY, "
        + "Kind TEXT NOT NULL DEFAULT '', "
        + "Units INTEGER NOT NULL DEFAULT 0, "
        + "CreatedAt TEXT NOT NULL DEFAULT '');";

    private void EnsureCountEventTable()
    {
        try
        {
            _db.Database.ExecuteSqlRaw(CountEventDdl);
            _db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_count_event_Kind ON count_event (Kind);");
        }
        catch (System.Exception ex)
        {
            System.Console.Error.WriteLine("[Sub Scribe] count_event table could not be created: " + ex.Message);
        }
    }

    public const string SourceMatrixDdl =
        "CREATE TABLE IF NOT EXISTS source_matrix ("
        + "Id TEXT NOT NULL PRIMARY KEY, "
        + "MediaHash TEXT NOT NULL DEFAULT '', "
        + "ImdbId TEXT NOT NULL DEFAULT '', "
        + "TmdbId TEXT NOT NULL DEFAULT '', "
        + "Source TEXT NOT NULL DEFAULT '', "
        + "Kind TEXT NOT NULL DEFAULT '', "
        + "Language TEXT NOT NULL DEFAULT '', "
        + "Season INTEGER NULL, "
        + "Episode INTEGER NULL, "
        // ST-19: the track position in the video — part of the key of the track kinds, null for file/pack.
        + "SubPos INTEGER NULL, "
        + "HearingImpaired INTEGER NULL, "
        + "ClosedAt TEXT NULL, "
        + "Fingerprint TEXT NULL, "
        + "MtimeUnix INTEGER NULL, "
        + "SourceId TEXT NULL, "
        // ST-19: the submission id lies NEXT TO the entry id (the two number ranges are different).
        + "UploadId TEXT NULL, "
        + "RefusalReason TEXT NULL, "
        + "RefusedAt TEXT NULL, "
        // SR-06/ST-19: the season signature on which a refusal is based.
        + "RefusalSignature TEXT NULL, "
        + "Written TEXT NOT NULL DEFAULT '');";

    /// <summary>ST-19: the indexes of the mark matrix — the same reasoning as <see cref="SourceMatrixDdl"/>.</summary>
    public static readonly string[] SourceMatrixIndexDdl =
    {
        "CREATE INDEX IF NOT EXISTS IX_source_matrix_MediaHash ON source_matrix (MediaHash);",
        "CREATE INDEX IF NOT EXISTS IX_source_matrix_ImdbId ON source_matrix (ImdbId);",
        "CREATE INDEX IF NOT EXISTS IX_source_matrix_TmdbId ON source_matrix (TmdbId);",
        "CREATE INDEX IF NOT EXISTS IX_source_matrix_SourceKind ON source_matrix (Source, Kind);",
    };

    private readonly string _dbPath;
    private readonly ILogger? _logger;

    /// <summary>ST-51: the language finding is a diagnosis and runs once per process.</summary>
    private static bool _languageFindingRun;
    private readonly ScribeSqliteContext _db;

    /// <summary>
    /// Initializes a new instance of the <see cref="ScribeDbContext"/> class.
    /// </summary>
    /// <param name="dataDir">Plugin data directory.</param>
    /// <param name="logger">Optional logger.</param>
    public ScribeDbContext(string dataDir, ILogger? logger = null)
        : this(dataDir, null, logger)
    {
    }

    /// <summary>
    /// SR-04: the same construction, but on an explicitly named file and WITHOUT the format switch.
    /// Only the switch itself takes this path — it opens the file it is currently checking.
    /// </summary>
    /// <param name="dataDir">Plugin data directory.</param>
    /// <param name="explicitPath">Explicit store file, or null for the normal path.</param>
    /// <param name="logger">Optional logger.</param>
    internal ScribeDbContext(string dataDir, string? explicitPath, ILogger? logger)
    {
        _logger = logger;
        Directory.CreateDirectory(dataDir);
        _dbPath = DbFiles.PathIn(dataDir);

        if (explicitPath != null)
        {
            _dbPath = explicitPath;
        }
        else
        {
            // ST-14/SR-04: the format switch runs BEFORE the store is opened. It is the only path
            // that reads the predecessor file. If it is missing, the store starts empty (SR-04); if the
            // checksum does not match or the write aborts, the predecessor file stays the live file and
            // nothing was touched (SR-04). The predecessor file is never deleted (SR-04).
            var swap = StoreFileSwitch.Run(dataDir, logger);
            _dbPath = swap.LivePath;
        }

        // ST-19/ST-19: the import into the mark matrix runs BEFORE the store is opened — it first backs up
        // the old file (timestamp in the name), then fills the matrix from the wide columns and
        // drops these in the SAME transaction. Afterwards there is exactly one truth. The outcome
        // is recorded so that the format switch (SR-04) can check it without repeating the
        // work.
        //
        // It runs on BOTH paths: the file that the format switch has just built needs the
        // same fill. Only the backup is omitted there — the file it was created from stays
        // after SR-04 and is the backup itself.
        MatrixOutcome = SourceMatrixMigration.Run(_dbPath, logger, backup: explicitPath == null);

        // ST-21: the import into the identifier model (schema 22) runs immediately afterwards — and, like the
        // mark import, BEFORE the store is opened, because it reads the legacy tables that the new model
        // no longer knows. ONE backup for the whole rise: if the mark import has just created
        // one, it is this start's backup (the content in it is the state BEFORE both
        // steps); otherwise this run creates its own. A second start finds nothing left to do
        // and copies nothing.
        IdOutcome = IdModel.Run(_dbPath, logger, backup: explicitPath == null && MatrixOutcome?.BackupPath == null);
        _db = new ScribeSqliteContext(_dbPath);

        // ST-17: the context itself warns now (a rejected row, a rebuilt tracker), so it needs the
        // same logger the registries log to — one line, one place.
        _db.Logger = logger;
        _db.Database.EnsureCreated();

        IdModel.EnsureTables(_db, logger);
        EnsureAiredSeasonsTable();
        EnsurePackSeasonsTable();
        EnsureSeasonCensusTable();
        EnsureSourceRefusalsTable();
        EnsureTitleFailuresTable();
        EnsureCountEventTable();
        // ST-19: the three source tables (upload, reference, badapple) have stood since schema 23 where
        // the mark matrix stood. They are created BEFORE the model because the context reads them.
        SourceStore.EnsureTables(_db, logger);
        EnsureReportColumns();

        EnsureStatusColumns();
        EnsureTrackGateColumns();
        EnsureFileSearchSourceColumn();
        NormaliseLanguages();
        _db.ConfigurePragmas();

        Meta = new ScribeSet<MetaEntity>(_db, e => e.Id);
        Oshashes = new ScribeSet<OshashEntity>(_db, e => e.Id);
        Files = new ScribeSet<FileEntity>(_db, e => e.OsHash ?? string.Empty, onNew: AssignNewFile, keySql: e => e.OsHash ?? string.Empty);
        Tracks = new ScribeSet<TrackEntity>(_db, e => e.MediaHash + "|" + e.SubPos, onNew: AssignNewTrack);
        Sidecars = new ScribeSet<SidecarEntity>(_db, e => e.ContentHash ?? string.Empty, onNew: AssignNewSidecar, keySql: e => e.ContentHash ?? string.Empty);
        Counters = new ScribeSet<CounterEntity>(_db, e => e.Key);
        Runs = new ScribeSet<PipelineRunEntity>(_db, e => e.Id.ToString(CultureInfo.InvariantCulture));
        StatusStats = new ScribeSet<StatusStatsEntity>(_db, e => e.Id);
        WorkerRuns = new ScribeSet<WorkerRunEntity>(_db, e => e.Id);
        Packs = new ScribeSet<PackEntity>(_db, e => e.SeasonKey, onNew: AssignNewPack);
        PackTracks = new ScribeSet<PackTrackEntity>(_db, e => e.Key);
        Uploads = new ScribeSet<UploadEntity>(_db, e => e.Key, keySql: e => e.SubjectId + "|" + e.Source, keySqlPair: (e, subject, source) => e.SubjectId == subject && e.Source == source);
        References = new ScribeSet<ReferenceEntity>(_db, e => e.Key, keySql: e => e.SubjectId + "|" + e.Source, keySqlPair: (e, subject, source) => e.SubjectId == subject && e.Source == source);
        BadApples = new ScribeSet<BadAppleEntity>(_db, e => e.Key);

        CheckSchemaVersion();
    }

    /// <summary>
    /// ST-21: gives a new FILE its identifier. The hash is the address under which the row
    /// is found; the identifier is the identity and is never touched again.
    /// </summary>
    /// <param name="file">The new row, its <c>OsHash</c> already set by the caller.</param>
    private void AssignNewFile(FileEntity file)
    {
        if (string.IsNullOrEmpty(file.FileId))
        {
            // ST-20: the id IS the text — `#yyyyy`, checked against the data set.
            // ST-52: the database asks the question — before, every new file pulled the whole table.
            file.FileId = ScribeIds.FileIdOf(ScribeIds.NewFileId(id => Files.CountWhere(f => f.FileId == ScribeIds.FileIdOf(id)) > 0));
        }

        if (file.Created == default)
        {
            file.Created = DateTime.UtcNow;
        }

        if (string.IsNullOrEmpty(file.FileName) && !string.IsNullOrEmpty(file.Path))
        {
            file.FileName = Path.GetFileName(file.Path);
        }
    }

    /// <summary>
    /// ST-21: gives a new embedded TRACK identifier, file, pack and track number. The number range
    /// is the FILE's and covers embedded tracks AND sidecars — which is why both
    /// areas are counted here. A number that has once been assigned is never reused.
    /// </summary>
    /// <param name="track">The new row, its <c>MediaHash</c> and <c>SubPos</c> already set.</param>
    private void AssignNewTrack(TrackEntity track)
    {
        // ST-20: the file stands IN the track id. The address under which the caller keeps the track is
        // (media hash, position) — from that comes the file and from it the id.
        string? fileId = string.IsNullOrEmpty(track.MediaHash)
            ? ScribeIds.FileOf(track.TrackId)
            : Files.FindOneWhereDetached(f => f.OsHash == track.MediaHash)?.FileId;
        fileId ??= ScribeIds.FileOf(track.TrackId);

        if (string.IsNullOrEmpty(fileId))
        {
            // Without a file there is no track id — the same rule as "no mark without a subject".
            return;
        }

        var file = Files.FindById(fileId);
        string? segment = ScribeIds.TrackPartOf(track.TrackId);

        if (track.TrackNumber <= 0 || TrackNumbers.IsTaken(TracksOf(fileId), SidecarsOf(fileId), track.TrackNumber))
        {
            track.TrackNumber = TrackNumbers.NextFree(TracksOf(fileId), SidecarsOf(fileId));
        }

        if (string.IsNullOrEmpty(segment)
            || TracksOf(fileId).Any(t => string.Equals(ScribeIds.TrackPartOf(t.TrackId), segment, StringComparison.Ordinal))
            || SidecarsOf(fileId).Any(s => string.Equals(ScribeIds.TrackPartOf(s.TrackId), segment, StringComparison.Ordinal)))
        {
            segment = ScribeIds.NewTrackId(id =>
                TracksOf(fileId).Any(t => string.Equals(ScribeIds.TrackPartOf(t.TrackId), id, StringComparison.Ordinal))
                || SidecarsOf(fileId).Any(s => string.Equals(ScribeIds.TrackPartOf(s.TrackId), id, StringComparison.Ordinal)));
        }

        track.TrackId = ScribeIds.TrackIdOf(fileId, segment);

        if (track.Created == default)
        {
            track.Created = DateTime.UtcNow;
        }

        track.LastSeen = DateTime.UtcNow;

        // ST-19: the MEMBERSHIP is held by the container. If a pack matches (series, season, language,
        // variant) of this track, it gets a row in `pack_track`.
        string? packId = SourceStore.PackForTrack(file, track.Language, track.HearingImpaired == true);
        if (!string.IsNullOrEmpty(packId))
        {
            PackTracks.Upsert(new PackTrackEntity { PackId = packId!, TrackId = track.TrackId });
        }
    }

    /// <summary>
    /// ST-21: gives a new SIDECAR identifier, file and track number from the same range as the
    /// embedded tracks of its file. The pack stays empty — a sidecar's display is
    /// <c>0000-yyyyy-zzz</c>.
    /// </summary>
    /// <param name="sidecar">The new row, its <c>MediaHash</c> and <c>ContentHash</c> already set.</param>
    private void AssignNewSidecar(SidecarEntity sidecar)
    {
        string? fileId = string.IsNullOrEmpty(sidecar.MediaHash)
            ? ScribeIds.FileOf(sidecar.TrackId)
            : Files.FindOneWhereDetached(f => f.OsHash == sidecar.MediaHash)?.FileId;
        fileId ??= ScribeIds.FileOf(sidecar.TrackId);

        if (string.IsNullOrEmpty(fileId))
        {
            return;
        }

        string? segment = ScribeIds.TrackPartOf(sidecar.TrackId);

        if (sidecar.TrackNumber <= 0 || TrackNumbers.IsTaken(TracksOf(fileId), SidecarsOf(fileId), sidecar.TrackNumber))
        {
            sidecar.TrackNumber = TrackNumbers.NextFree(TracksOf(fileId), SidecarsOf(fileId));
        }

        if (string.IsNullOrEmpty(segment)
            || TracksOf(fileId).Any(t => string.Equals(ScribeIds.TrackPartOf(t.TrackId), segment, StringComparison.Ordinal))
            || SidecarsOf(fileId).Any(s => string.Equals(ScribeIds.TrackPartOf(s.TrackId), segment, StringComparison.Ordinal)))
        {
            segment = ScribeIds.NewTrackId(id =>
                TracksOf(fileId).Any(t => string.Equals(ScribeIds.TrackPartOf(t.TrackId), id, StringComparison.Ordinal))
                || SidecarsOf(fileId).Any(s => string.Equals(ScribeIds.TrackPartOf(s.TrackId), id, StringComparison.Ordinal)));
        }

        sidecar.TrackId = ScribeIds.SidecarIdOf(fileId, segment);

        if (sidecar.Created == default)
        {
            sidecar.Created = DateTime.UtcNow;
        }

        sidecar.LastSeen = DateTime.UtcNow;
    }

    /// <summary>ST-21: gives a new PACK its identifier; the season key stays the address.</summary>
    /// <param name="pack">The new row, its <c>SeasonKey</c> already set.</param>
    private void AssignNewPack(PackEntity pack)
    {
        if (string.IsNullOrEmpty(pack.PackId))
        {
            // ST-20: `[xxxx]`, checked against the data set.
            pack.PackId = ScribeIds.PackIdOf(ScribeIds.NewPackId(
                id => Packs.CountWhere(p => p.PackId == ScribeIds.PackIdOf(id)) > 0));
        }

        if (pack.Created == default)
        {
            pack.Created = DateTime.UtcNow;
        }
    }

    private List<TrackEntity> TracksOf(string? fileId)
        => string.IsNullOrEmpty(fileId)
            ? new List<TrackEntity>()
            : Tracks.FindWhereDetached(t => t.TrackId.StartsWith(fileId));

    private List<SidecarEntity> SidecarsOf(string? fileId)
        => string.IsNullOrEmpty(fileId)
            ? new List<SidecarEntity>()
            : Sidecars.FindWhereDetached(s => s.TrackId.StartsWith(fileId));

    /// <summary>Area 0: the single compatibility record describing this data file.</summary>
    public ScribeSet<MetaEntity> Meta { get; }

    /// <summary>Area 1: OSHash cache, keyed by media path.</summary>
    public ScribeSet<OshashEntity> Oshashes { get; }

    /// <summary>Area 2: one record per video file, addressed by its OSHash and identified by its FileId.</summary>
    public ScribeSet<FileEntity> Files { get; }

    /// <summary>Area 2, beneath the file: embedded subtitle tracks, addressed by "&lt;osHash&gt;|&lt;position&gt;".</summary>
    public ScribeSet<TrackEntity> Tracks { get; }

    /// <summary>Area 3: sidecar subtitle files, keyed by content hash.</summary>
    public ScribeSet<SidecarEntity> Sidecars { get; }

    /// <summary>Retry and fail-budget counters, keyed by the namespaced counter key.</summary>
    public ScribeSet<CounterEntity> Counters { get; }

    /// <summary>Pipeline run bookkeeping.</summary>
    public ScribeSet<PipelineRunEntity> Runs { get; }

    /// <summary>
    /// Cumulative subtitle counters for the GUI (single row, key "status"). Stored here rather than
    /// in the configuration XML so a database reset resets them too — see <see cref="StatusStatsEntity"/>.
    /// </summary>
    public ScribeSet<StatusStatsEntity> StatusStats { get; }

    /// <summary>
    /// Area 6: the LAST run of each worker, keyed by the worker's task key (one row per worker, never
    /// a history). Read by the configuration page's "Workers" section — see <see cref="WorkerRunEntity"/>.
    /// </summary>
    public ScribeSet<WorkerRunEntity> WorkerRuns { get; }

    /// <summary>
    /// Area 7: the season packs this plugin published, keyed by "&lt;imdb&gt;|S&lt;season&gt;|&lt;lang&gt;|&lt;hi|plain&gt;".
    /// One row per pack, never a history — it answers "was this season already packed in this
    /// language, and with which members" — see <see cref="PackEntity"/>.
    /// </summary>
    public ScribeSet<PackEntity> Packs { get; }

    /// <summary>
    /// ST-19: the members of the containers — one row per (pack, track). The way "which tracks belong to
    /// this pack" and its inverse; no row is built from a sidecar.
    /// </summary>
    public ScribeSet<PackTrackEntity> PackTracks { get; }

    /// <summary>
    /// ST-19: the three source tables. <c>Uploads</c> carries the VERDICTS (one row per subject and
    /// source), <c>References</c> the PROOFS (the foreign identifiers) and <c>BadApples</c> the bad
    /// downloads together with the number that a report to the source needs. Reading and writing happens
    /// via <see cref="SourceStore"/> — only the areas stand here.
    /// </summary>
    public ScribeSet<UploadEntity> Uploads { get; }

    /// <summary>ST-19: the proofs per subject and source — the only place for a foreign identifier.</summary>
    public ScribeSet<ReferenceEntity> References { get; }

    /// <summary>ST-19: the bad downloads (formerly <c>rejected_candidates</c>).</summary>
    public ScribeSet<BadAppleEntity> BadApples { get; }

    /// <summary>
    /// ST-19: what the import into the mark matrix did on THIS open — rows read,
    /// marks written, backup created. Null when there was nothing to import. The format switch
    /// (SR-04) thereby checks that the new file really carries the predecessor's marks.
    /// </summary>
    public SourceMatrixMigration.Outcome? MatrixOutcome { get; private set; }

    /// <summary>
    /// ST-21: what the import into the identifier model (schema 22) did on THIS open — rows per
    /// level read and written, identifiers assigned, track numbers distributed, backup created. Null
    /// when there was nothing to import (the file already carries the model).
    /// </summary>
    public IdModel.Outcome? IdOutcome { get; private set; }

    /// <summary>
    /// True when the data file was written by a NEWER plugin build than this one. Callers must not
    /// write in that case: the newer build may store fields this one would silently drop.
    /// </summary>
    public bool IsWrittenByNewerVersion { get; private set; }

    /// <summary>
    /// QA-09: the EF context itself, for a store that owns its own table (the TMDb answers). The
    /// wrapper's other members stay the normal way in; this is the one door for a new table that has no
    /// wrapper API yet.
    /// </summary>
    public ScribeSqliteContext Context => _db;

    /// <summary>
    /// QA-05/QA-05: releases the ChangeTracker AND the row lists of the areas — the facade passes
    /// the tracker on to the shared context and then empties the lists.
    /// <para>
    /// The tracker alone releases almost nothing: every row additionally stands in the list of its area
    /// (<c>Rows()</c> keeps it for the whole plugin lifetime, because the write path needs it as an
    /// identity map). Measured on 15.12.2026: 46,862 rows, 50-90 MB. After the run nobody
    /// holds a row anymore; the next access reads it anew and tracks it again.
    /// </para>
    /// <para>
    /// Call ONLY at the end of a run, when no write work is left — and NOT during a
    /// run: the write path <c>UpsertCore</c> relies on the held row being the
    /// tracked instance. After a clear it would be detached, and <c>CurrentValues.SetValues</c>
    /// on a detached entry silently writes nothing.
    /// </para>
    /// </summary>
    public void ReleaseTracker()
    {
        _db.ReleaseTracker();

        try
        {
            Meta.ForgetCache();
            Oshashes.ForgetCache();
            Files.ForgetCache();
            Tracks.ForgetCache();
            Sidecars.ForgetCache();
            Counters.ForgetCache();
            Runs.ForgetCache();
            StatusStats.ForgetCache();
            WorkerRuns.ForgetCache();
            Packs.ForgetCache();
            PackTracks.ForgetCache();
            Uploads.ForgetCache();
            References.ForgetCache();
            BadApples.ForgetCache();
        }
        catch (Exception)
        {
            // A cache that cannot be emptied is no reason to lose a run.
        }
    }

    /// <summary>
    /// Reads area 0 and decides whether this build may write to the file.
    /// </summary>
    private void CheckSchemaVersion()
    {
        try
        {
            var meta = Meta.FindById("db");
            if (meta == null)
            {
                meta = new MetaEntity { Id = "db", SchemaVersion = CurrentSchemaVersion };
                Meta.Upsert(meta);
                LogUtil.Normal(_logger,
                    "[Sub Scribe] data file initialised, schema version {Version}.", CurrentSchemaVersion);
                return;
            }

            if (meta.SchemaVersion > CurrentSchemaVersion)
            {
                IsWrittenByNewerVersion = true;
                _logger?.LogError(
                    "[Sub Scribe] data file schema version {Found} is NEWER than this plugin understands ({Current}). "
                    + "Writing is disabled for this session so the newer data is not damaged. Update the plugin.",
                    meta.SchemaVersion, CurrentSchemaVersion);
                return;
            }

            if (meta.SchemaVersion < CurrentSchemaVersion)
            {
                _logger?.LogWarning(
                    "[Sub Scribe] data file schema version {Found} is older than {Current}; upgrading the marker. "
                    + "Records from other schema versions are ignored, not rewritten.",
                    meta.SchemaVersion, CurrentSchemaVersion);
                meta.SchemaVersion = CurrentSchemaVersion;
                Meta.Upsert(meta);
            }
        }
        catch (Exception ex)
        {
            // A broken compatibility check must never stop the plugin from starting.
            _logger?.LogWarning("[Sub Scribe] schema version check failed (continuing): {Msg}", ex.Message);
        }
    }

    /// <summary>
    /// UP-23: creates the <c>aired_seasons</c> table on a data file that predates it. Same shape and
    /// same reason as the other ensured tables: <c>EnsureCreated</c> builds a schema only
    /// when the FILE is new, and a missing table would throw on the first stored answer instead of at
    /// startup. Name and mapping are identical on purpose (<c>aired_seasons</c> both here and in
    /// <c>OnModelCreating</c>) — a table that is created under one name and read under another is
    /// dead weight that looks like a working cache.
    /// </summary>
    /// <summary>
    /// UP-23: the stored pack verdicts. Same reasoning as <see cref="EnsureAiredSeasonsTable"/> — the
    /// table is created here and read under the very same name in <c>OnModelCreating</c>.
    /// </summary>
    /// <summary>
    /// TM-19: the remembered source refusals. Same reasoning as <see cref="EnsurePackSeasonsTable"/>.
    /// </summary>
    /// <summary>
    /// DL-16: adds the report columns to <c>rejected_candidates</c> on a data file that predates them.
    /// <para>
    /// <c>EnsureCreated</c> builds a schema only when the FILE is new and never alters an existing table,
    /// so an upgraded installation would otherwise keep five columns while every write names ten — and
    /// the failure would land in the middle of a download run. A failure is logged and swallowed:
    /// reporting must never stop the plugin from starting.
    /// </para>
    /// <para>
    /// ST-21/ST-19: the origin columns on <c>embeds</c>/<c>sidecars</c> are NO LONGER pulled langs
    /// here — those tables no longer exist. A track's origin stands as the source NAME on
    /// <c>track</c>/<c>sidecar</c>, the id in <c>reference</c>; the identifier model creates
    /// both from the start.
    /// </para>
    /// </summary>
    private void EnsureReportColumns()
    {
        // ST-19: the report fields (NId, ReleaseName, Finding, Kind, ReportedUtc) stood on
        // `rejected_candidates`. That table no longer exists — they are columns of `badapple` and
        // come into being with its DDL. The pull-langs for a file from schema 20/21 is still needed,
        // because it still carries the table WITH these columns and drops it right afterwards.
        try
        {
            SourceStore.EnsureBadAppleColumns(_db, _logger);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("[Sub Scribe] could not add the report columns (continuing): {Msg}", ex.Message);
        }
    }

    /// <summary>
    /// TM-18: how often creating and finding a title failed, and whether the title is paused.
    /// </summary>
    private void EnsureTitleFailuresTable()
    {
        try
        {
            _db.Database.ExecuteSqlRaw(
                "CREATE TABLE IF NOT EXISTS title_failures ("
                + "Id TEXT NOT NULL PRIMARY KEY, "
                + "Attempts INTEGER NOT NULL DEFAULT 0, "
                + "Closed INTEGER NOT NULL DEFAULT 0, "
                + "Closings INTEGER NOT NULL DEFAULT 0, "
                + "Reason TEXT NOT NULL DEFAULT '', "
                + "Written TEXT NOT NULL DEFAULT '');");
            // ST-24: an existing file does not know the column yet — EnsureCreated does not change a table.
            try
            {
                _db.Database.ExecuteSqlRaw(
                    "ALTER TABLE title_failures ADD COLUMN Closings INTEGER NOT NULL DEFAULT 0;");
            }
            catch (Exception)
            {
                // Column is already there.
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("[Sub Scribe] could not create the title_failures table (continuing): {Msg}", ex.Message);
        }
    }

    /// <summary>
    /// ST-19: creates the mark matrix on a file that does not know it yet. The same reasoning
    /// as with <see cref="IdModel.EnsureTables"/> — <c>EnsureCreated</c> builds a schema only for a NEW
    /// file. The migration run already creates the table BEFORE the open; this step is thus
    /// the second, harmless way for a store that was opened without migration (explicit
    /// file), and for a file whose import was aborted.
    /// </summary>
    private void EnsureSourceRefusalsTable()
    {
        try
        {
            _db.Database.ExecuteSqlRaw(
                "CREATE TABLE IF NOT EXISTS source_refusals ("
                + "Id TEXT NOT NULL PRIMARY KEY, "
                + "Signature TEXT NOT NULL DEFAULT '', "
                + "Reason TEXT NOT NULL DEFAULT '', "
                + "Written TEXT NOT NULL DEFAULT '');");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("[Sub Scribe] could not create the source_refusals table (continuing): {Msg}", ex.Message);
        }
    }

    private void EnsurePackSeasonsTable()
    {
        try
        {
            _db.Database.ExecuteSqlRaw(
                "CREATE TABLE IF NOT EXISTS pack_seasons ("
                + "Id TEXT NOT NULL PRIMARY KEY, "
                + "Signature TEXT NOT NULL DEFAULT '', "
                + "Verdict TEXT NOT NULL DEFAULT '', "
                + "Reason TEXT NOT NULL DEFAULT '', "
                + "Written TEXT NOT NULL DEFAULT '');");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("[Sub Scribe] could not create the pack_seasons table (continuing): {Msg}", ex.Message);
        }
    }

    /// <summary>
    /// UP-49: the season census — which subtitle languages one FILE carries, read once and kept
    /// until the file changes. Same reasoning as <see cref="EnsurePackSeasonsTable"/>.
    /// </summary>
    private void EnsureSeasonCensusTable()
    {
        try
        {
            _db.Database.ExecuteSqlRaw(
                "CREATE TABLE IF NOT EXISTS season_census ("
                + "Id TEXT NOT NULL PRIMARY KEY, "
                + "ImdbId TEXT NOT NULL DEFAULT '', "
                + "Season INTEGER NOT NULL DEFAULT 0, "
                + "Episode INTEGER NOT NULL DEFAULT 0, "
                + "Languages TEXT NOT NULL DEFAULT '', "
                + "FileLength INTEGER NOT NULL DEFAULT 0, "
                + "FileWrittenTicks INTEGER NOT NULL DEFAULT 0, "
                + "Written TEXT NOT NULL DEFAULT '');");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("[Sub Scribe] could not create the season_census table (continuing): {Msg}", ex.Message);
        }
    }

    /// <summary>
    /// UP-08: does this stored value already stand in the canon? Empty counts as fine (the row says
    /// nothing about a language).
    /// </summary>
    /// <summary>
    /// UP-09: the second, independent count — tags that look like the canon but that the
    /// official list does not carry. They are not migrated (the migration cannot invent them)
    /// but named: <c>unbekannt: XYZ ×4</c>.
    /// </summary>
    private void CountUnknown()
    {
        try
        {
            var finding = new Dictionary<string, int>(StringComparer.Ordinal);
            int total = 0;

            void Take(string ort, string? value)
            {
                if (!LanguageUnknown(value))
                {
                    return;
                }

                total++;
                string key = ort + "=" + (value ?? string.Empty).Trim().ToUpperInvariant();
                finding[key] = finding.TryGetValue(key, out int previous) ? previous + 1 : 1;
            }

            foreach (var row in _db.Set<TrackEntity>().AsNoTracking().ToList())
            {
                Take("track", row.Language);
            }

            foreach (var row in _db.Set<SidecarEntity>().AsNoTracking().ToList())
            {
                Take("sidecar", row.Language);
            }

            foreach (var row in _db.Set<PackEntity>().AsNoTracking().ToList())
            {
                Take("pack", row.Language);
            }

            foreach (var row in _db.Set<BadAppleEntity>().AsNoTracking().ToList())
            {
                Take("badapple", row.Language);
            }

            foreach (var row in _db.Set<FileEntity>().AsNoTracking().ToList())
            {
                foreach (string member in (row.LanguagesAvailable ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    Take("file.languages", member);
                }

                foreach (string member in (row.LastSearchLanguages ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    Take("file.stamp", member);
                }
            }

            if (total == 0)
            {
                LogUtil.Debug(_logger, "[Sub Scribe-DB] every stored language value names a code the table knows (UP-09)");
                return;
            }

            LogUtil.Normal(
                _logger,
                "[Sub Scribe] data file: {Count} stored value(s) name a code the ISO 639-2 list does not carry, in {Shapes} shape(s) (UP-09).",
                total,
                finding.Count);
            foreach (var entry in finding.OrderByDescending(x => x.Value).Take(24))
            {
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] data file:   {Shape} (UP-09).",
                    entry.Key + " \u00d7" + entry.Value.ToString(CultureInfo.InvariantCulture));
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("[Sub Scribe] could not count unknown language codes (continuing): {Msg}", ex.Message);
        }
    }

    /// <summary>
    /// UP-09: does this value name a tag that the official list does not carry? Such a
    /// value looks like the canon (three letters, uppercase) and yet is none — until 12.3.8.86
    /// the counter-check could not distinguish it from a real tag.
    /// </summary>
    /// <param name="value">A stored language value.</param>
    /// <returns>True if it is three letters long and the table does not know it.</returns>
    public static bool LanguageUnknown(string? value)
        => !string.IsNullOrWhiteSpace(value)
           && value.Trim().Length == 3
           && !Language.LanguageMapper.KnowsThreeLetter(value);

    public static bool LanguageOutsideCanon(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        // UP-09: a two-letter value is NEVER the canon — not even when the table cannot
        // translate it (such as eu, gl). It is not invented but reported.
        if (value.Trim().Length == 2)
        {
            return true;
        }

        return !string.Equals(Language.LanguageMapper.Canonical(value), value, StringComparison.Ordinal);
    }

    /// <summary>
    /// UP-08: the same for a stored list.
    /// </summary>
    public static bool ListOutsideCanon(string? list)
    {
        if (string.IsNullOrWhiteSpace(list))
        {
            return false;
        }

        if (!string.Equals(Language.LanguageMapper.CanonicalList(list), list, StringComparison.Ordinal))
        {
            return true;
        }

        // UP-09: a list, too, can carry a member that the table does not know.
        return list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(member => member.Length == 2);
    }

    private void EnsureAiredSeasonsTable()
    {
        try
        {
            _db.Database.ExecuteSqlRaw(
                "CREATE TABLE IF NOT EXISTS aired_seasons ("
                + "Id TEXT NOT NULL PRIMARY KEY, "
                + "Value TEXT NOT NULL DEFAULT '', "
                + "Written TEXT NOT NULL DEFAULT '');");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("[Sub Scribe] could not create the aired_seasons table (continuing): {Msg}", ex.Message);
        }
    }

    /// <summary>
    /// UP-36 (operator instruction 17.11.2026: "I would take iso and always convert to the respective sources.
    /// By software routine"): schema 16 writes the language ONCE in ISO 639-2
    /// (<c>ENG</c>, <c>DEU</c>) into the store; every source gets its spelling only at the edge.
    /// <para>
    /// This migration pulls the data set langs: every row in <c>embeds</c> and <c>sidecars</c> gets its
    /// ISO tag, and the attachment stamps are cleared — a signature in the old spelling
    /// must not claim a file as finished.
    /// </para>
    /// </summary>
    /// <summary>
    /// ST-51: the language finding runs ONCE per process.
    /// <para>
    /// It is a diagnosis for the log, not control. Before, it ran on every construction
    /// of the shared context and read all tracks, sidecars, packs, files and verdicts for it —
    /// 18,742 rows, which were then released again. Once is enough.
    /// </para>
    /// </summary>
    private void SprachbefundOnce()
    {
        if (_languageFindingRun)
        {
            return;
        }

        _languageFindingRun = true;
        CountLanguageFinding();
        CountUnknown();
    }

    /// <summary>
    /// ST-51: does any language value stand outside the canon?
    /// <para>
    /// The question is answered in the database: only the DISTINCT values come back
    /// (a few dozen), not the rows. Only if one of them has to migrate does the heavy path pay off.
    /// </para>
    /// </summary>
    /// <returns>True if at least one value has to be rewritten.</returns>
    private bool LanguageNeedsCanon()
    {
        foreach (string? value in _db.TrackRows.AsNoTracking().Select(r => r.Language).Distinct().ToList())
        {
            string? iso = Language.LanguageMapper.Canonical(value ?? string.Empty);
            if (iso != null && !string.Equals(iso, value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        foreach (string? value in _db.SidecarRows.AsNoTracking().Select(r => r.Language).Distinct().ToList())
        {
            string? iso = Language.LanguageMapper.Canonical(value ?? string.Empty);
            if (iso != null && !string.Equals(iso, value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        foreach (string? value in _db.PackRows.AsNoTracking().Select(r => r.Language).Distinct().ToList())
        {
            string? iso = Language.LanguageMapper.Canonical(value ?? string.Empty);
            if (iso != null && !string.Equals(iso, value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        foreach (string? value in _db.BadAppleRows.AsNoTracking().Select(r => r.Language).Distinct().ToList())
        {
            string? iso = Language.LanguageMapper.Canonical(value ?? string.Empty);
            if (iso != null && !string.Equals(iso, value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        foreach (string? value in _db.FileRows.AsNoTracking().Select(r => r.LanguagesAvailable).Distinct().ToList())
        {
            if (value != null && !string.Equals(Language.LanguageMapper.CanonicalList(value), value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        foreach (string? value in _db.FileRows.AsNoTracking().Select(r => r.LastSearchLanguages).Distinct().ToList())
        {
            if (value != null && !string.Equals(Language.LanguageMapper.CanonicalList(value), value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        // The verdicts carry the language in the key — here the tag after the second '|' decides.
        foreach (string id in _db.PackSeasonRows.AsNoTracking().Select(r => r.Id).ToList())
        {
            int secondItem = id.IndexOf('|', id.IndexOf('|', StringComparison.Ordinal) + 1);
            if (secondItem <= 0 || secondItem + 1 >= id.Length)
            {
                continue;
            }

            string dayName = id[(secondItem + 1)..];
            int empty = dayName.IndexOf(' ', StringComparison.Ordinal);
            string language = empty < 0 ? dayName : dayName[..empty];
            string? iso = Language.LanguageMapper.Canonical(language);
            if (iso != null
                && !string.Equals(iso, language, StringComparison.Ordinal)
                && !string.Equals(iso.ToUpperInvariant(), language, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private void NormaliseLanguages()
    {
        try
        {
            // ST-51: first ask whether there is anything to do at all. The block below loads EVERY row
            // into the context — 13,431 tracks, 1,833 sidecars, 1,697 files — and the shared
            // context keeps them as long as the process lives (18,742 rows idle on 15.12.2026).
            // If all values already stand in the canon, no row is loaded; after the first start of
            // this version that is the normal case.
            if (!LanguageNeedsCanon())
            {
                SprachbefundOnce();
                return;
            }

            int changed = 0;
            foreach (var row in _db.TrackRows.ToList())
            {
                string? iso = Language.LanguageMapper.Canonical(row.Language);
                if (iso != null && !string.Equals(iso, row.Language, StringComparison.Ordinal))
                {
                    row.Language = iso;
                    _db.TrackRows.Update(row);
                    changed++;
                }
            }

            foreach (var row in _db.SidecarRows.ToList())
            {
                string? iso = Language.LanguageMapper.Canonical(row.Language);
                if (iso != null && !string.Equals(iso, row.Language, StringComparison.Ordinal))
                {
                    row.Language = iso;
                    _db.SidecarRows.Update(row);
                    changed++;
                }
            }

            // UP-08: since 12.3.8.78 the canon targets ISO 639-2/T (deu, ces, nld) instead of the
            // bibliographic form (ger, cze, dut). Tracks and sidecars are pulled langs by the block above; the
            // three remaining columns need the same move, otherwise a data set would hold two spellings.
            foreach (var row in _db.PackRows.ToList())
            {
                string? iso = Language.LanguageMapper.Canonical(row.Language);
                if (iso != null && !string.Equals(iso, row.Language, StringComparison.Ordinal))
                {
                    row.Language = iso;
                    _db.PackRows.Update(row);
                    changed++;
                }
            }

            foreach (var row in _db.BadAppleRows.ToList())
            {
                string? iso = Language.LanguageMapper.Canonical(row.Language);
                if (iso != null && !string.Equals(iso, row.Language, StringComparison.Ordinal))
                {
                    row.Language = iso;
                    _db.BadAppleRows.Update(row);
                    changed++;
                }
            }

            // UP-08: two text columns carry languages too — the file's coverage
            // (`LanguagesAvailable`, formed from the tracks) and the search stamp (`LastSearchLanguages`,
            // the wish list of the last run). Both are pulled into the canon member by member, otherwise
            // a file row would read "EN,DE" next to tracks that say DEU.
            foreach (var row in _db.FileRows.ToList())
            {
                bool changedHere = false;
                if (row.LanguagesAvailable != null)
                {
                    string canonList = Language.LanguageMapper.CanonicalList(row.LanguagesAvailable);
                    if (!string.Equals(canonList, row.LanguagesAvailable, StringComparison.Ordinal))
                    {
                        row.LanguagesAvailable = canonList;
                        changedHere = true;
                    }
                }

                if (row.LastSearchLanguages != null)
                {
                    string canonStempel = Language.LanguageMapper.CanonicalList(row.LastSearchLanguages);
                    if (!string.Equals(canonStempel, row.LastSearchLanguages, StringComparison.Ordinal))
                    {
                        row.LastSearchLanguages = canonStempel;
                        changedHere = true;
                    }
                }

                if (changedHere)
                {
                    _db.FileRows.Update(row);
                    changed++;
                }
            }

            // UP-08: the verdicts of the pack phase carry the language in the KEY ("imdb|season|GER
            // non-HI"). They are TAKEN ALONG, not forgotten: the key is text that carries the tag with
            // language and variant and nothing else, so it can be rewritten cleanly. The season
            // thereby stays in view. If a row already stands under the new key, the younger
            // statement applies — it is the one about today's membership.
            int verdicts = 0;
            var verdictRows = _db.PackSeasonRows.ToList();
            var verdictsById = verdictRows.ToDictionary(r => r.Id, StringComparer.Ordinal);
            foreach (var row in verdictRows)
            {
                int secondItem = row.Id.IndexOf('|', row.Id.IndexOf('|', StringComparison.Ordinal) + 1);
                if (secondItem <= 0 || secondItem + 1 >= row.Id.Length)
                {
                    continue;
                }

                string headerValue = row.Id[..(secondItem + 1)];
                string dayName = row.Id[(secondItem + 1)..];
                int empty = dayName.IndexOf(' ', StringComparison.Ordinal);
                string language = empty < 0 ? dayName : dayName[..empty];
                string variant = empty < 0 ? string.Empty : dayName[empty..];
                // UP-09: the old verdicts carry the tag with TWO LETTERS ("EN non-HI") — written before
                // the client was switched to one code. The migration pulls them langs; only a tag without
                // a language (season level) is left behind.
                if (language.Length < 2)
                {
                    continue;
                }

                string? canon = Language.LanguageMapper.Canonical(language);
                // UP-09: OrdinalIgnoreCase stood here — which made "spa" equal to "SPA" and left the row
                // standing. The migration now compares like the finding does: Ordinal, i.e. character by
                // character. Exactly on that the last 349 verdicts hung.
                if (canon == null || string.Equals(canon, language, StringComparison.Ordinal))
                {
                    continue;
                }

                // ST-51: the key stands in ONE spelling — uppercase, as the migration
                // and the checks keep it. Before, PackSeasonStore.KeyOf lowered the tag when writing
                // ("ger non-hi"), the migration raised it at start ("DEU non-HI") — and every run created it
                // lowercase again. That game ran 869 rows per start.
                string newKey = headerValue + canon.ToUpperInvariant() + variant;

                // ST-51: if the key already stands like that, there is nothing to migrate. Before, every
                // start rewrote the same 869 verdicts (remove, insert again right away) and reported them as
                // a change — the finding saw work where there was none.
                if (string.Equals(newKey, row.Id, StringComparison.Ordinal))
                {
                    continue;
                }

                _db.PackSeasonRows.Remove(row);
                if (verdictsById.TryGetValue(newKey, out var target))
                {
                    if (row.Written > target.Written)
                    {
                        target.Signature = row.Signature;
                        target.Verdict = row.Verdict;
                        target.Reason = row.Reason;
                        target.Written = row.Written;
                        _db.PackSeasonRows.Update(target);
                    }
                }
                else
                {
                    var moved = new Registry.PackSeasonEntity
                    {
                        Id = newKey,
                        Signature = row.Signature,
                        Verdict = row.Verdict,
                        Reason = row.Reason,
                        Written = row.Written
                    };
                    _db.PackSeasonRows.Add(moved);
                    verdictsById[newKey] = moved;
                }

                verdicts++;
            }

            // UP-08: the counter-check. After all steps, what does NOT stand in the canon is counted — in all
            // six places where the store holds a language. The number belongs in the log, because
            // a half-migrated data set is worse than an old one: the one half no longer finds
            // the other.
            if (verdicts > 0)
            {
                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] data file: {Count} stored season verdict(s) moved to the one language form (UP-08).",
                    verdicts);
            }

            int n = _db.SaveChanges();
            if (changed > 0)
            {
                LogUtil.Normal(_logger, "[Sub Scribe] data file: {Count} language tag(s) rewritten to ISO 639-2/T (UP-08).", changed);
            }

            SprachbefundOnce();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("[Sub Scribe] could not rewrite the language tags (continuing): {Msg}", ex.Message);
        }
    }

    /// <summary>
    /// UP-23: the counter-check AFTER writing. It reads from the file with <c>AsNoTracking</c>; before,
    /// it ran before the commit and thus reported yesterday's state — the numbers were not wrong,
    /// they came too early, and a finding that does not see its own work is no proof.
    /// </summary>
    private void CountLanguageFinding()
    {
        try
        {
            int outsideCanon = 0;
            foreach (var row in _db.Set<TrackEntity>().AsNoTracking().ToList())
            {
                outsideCanon += LanguageOutsideCanon(row.Language) ? 1 : 0;
            }

            foreach (var row in _db.Set<SidecarEntity>().AsNoTracking().ToList())
            {
                outsideCanon += LanguageOutsideCanon(row.Language) ? 1 : 0;
            }

            foreach (var row in _db.Set<PackEntity>().AsNoTracking().ToList())
            {
                outsideCanon += LanguageOutsideCanon(row.Language) ? 1 : 0;
            }

            foreach (var row in _db.Set<BadAppleEntity>().AsNoTracking().ToList())
            {
                outsideCanon += LanguageOutsideCanon(row.Language) ? 1 : 0;
            }

            foreach (var row in _db.Set<FileEntity>().AsNoTracking().ToList())
            {
                outsideCanon += ListOutsideCanon(row.LanguagesAvailable) ? 1 : 0;
                outsideCanon += ListOutsideCanon(row.LastSearchLanguages) ? 1 : 0;
            }

            foreach (var row in _db.Set<Registry.PackSeasonEntity>().AsNoTracking().ToList())
            {
                int secondItem = row.Id.IndexOf('|', row.Id.IndexOf('|', StringComparison.Ordinal) + 1);
                string dayName = secondItem > 0 && secondItem + 1 < row.Id.Length ? row.Id[(secondItem + 1)..] : string.Empty;
                int empty = dayName.IndexOf(' ', StringComparison.Ordinal);
                outsideCanon += LanguageOutsideCanon(empty < 0 ? dayName : dayName[..empty]) ? 1 : 0;
            }

            if (outsideCanon > 0)
            {
                // UP-09: the number alone helps nobody — the finding names place, value and frequency,
                // so that a remnant that cannot migrate is named instead of guessed.
                var finding = new SortedDictionary<string, int>(StringComparer.Ordinal);
                void Note(string ort, string? value)
                {
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        return;
                    }

                    string key = ort + "=" + value;
                    finding[key] = finding.TryGetValue(key, out int n) ? n + 1 : 1;
                }

                foreach (var row in _db.Set<TrackEntity>().AsNoTracking().ToList())
                {
                    if (LanguageOutsideCanon(row.Language))
                    {
                        Note("track", row.Language);
                    }
                }

                foreach (var row in _db.Set<SidecarEntity>().AsNoTracking().ToList())
                {
                    if (LanguageOutsideCanon(row.Language))
                    {
                        Note("sidecar", row.Language);
                    }
                }

                foreach (var row in _db.Set<PackEntity>().AsNoTracking().ToList())
                {
                    if (LanguageOutsideCanon(row.Language))
                    {
                        Note("pack", row.Language);
                    }
                }

                foreach (var row in _db.Set<BadAppleEntity>().AsNoTracking().ToList())
                {
                    if (LanguageOutsideCanon(row.Language))
                    {
                        Note("badapple", row.Language);
                    }
                }

                // UP-09: the verdicts were missing from the finding — 1249 counted values therefore stayed without a name.
                foreach (var row in _db.Set<Registry.PackSeasonEntity>().AsNoTracking().ToList())
                {
                    int secondItem = row.Id.IndexOf('|', row.Id.IndexOf('|', StringComparison.Ordinal) + 1);
                    string dayName = secondItem > 0 && secondItem + 1 < row.Id.Length ? row.Id[(secondItem + 1)..] : string.Empty;
                    int empty = dayName.IndexOf(' ', StringComparison.Ordinal);
                    if (LanguageOutsideCanon(empty < 0 ? dayName : dayName[..empty]))
                    {
                        Note("packseason", dayName);
                    }
                }

                foreach (var row in _db.Set<FileEntity>().AsNoTracking().ToList())
                {
                    // UP-09: in a list, counting happens MEMBER BY MEMBER. A whole list as one finding
                    // only says that something is missing; the member says WHAT is missing.
                    if (ListOutsideCanon(row.LanguagesAvailable))
                    {
                        // UP-09: first name the members; if no member is at fault, it is the SHAPE of the
                        // list itself (order, duplicate, spaces) — then the list is named, so that
                        // no finding stays without a name.
                        bool memberFault = false;
                        foreach (string member in (row.LanguagesAvailable ?? string.Empty)
                            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            if (LanguageOutsideCanon(member))
                            {
                                Note("file.languages", member);
                                memberFault = true;
                            }
                        }

                        if (!memberFault)
                        {
                            Note("file.languages", "Form: " + row.LanguagesAvailable);
                        }
                    }

                    if (ListOutsideCanon(row.LastSearchLanguages))
                    {
                        bool memberFault = false;
                        foreach (string member in (row.LastSearchLanguages ?? string.Empty)
                            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            if (LanguageOutsideCanon(member))
                            {
                                Note("file.stamp", member);
                                memberFault = true;
                            }
                        }

                        if (!memberFault)
                        {
                            Note("file.stamp", "Form: " + row.LastSearchLanguages);
                        }
                    }
                }

                LogUtil.Normal(
                    _logger,
                    "[Sub Scribe] data file: {Count} stored language value(s) still outside the canon, in {Places} value(s) — the migration is incomplete (UP-08).",
                    outsideCanon,
                    finding.Count);
                foreach (var entry in finding.OrderByDescending(x => x.Value).Take(24))
                {
                    LogUtil.Normal(
                        _logger,
                        "[Sub Scribe] data file:   {Place} (UP-09).",
                        entry.Key + " ×" + entry.Value.ToString(CultureInfo.InvariantCulture));
                }
            }
            else
            {
                LogUtil.Debug(_logger, "[Sub Scribe-DB] language values: all inside the canon (UP-08)");
            }

            // ST-19: the block that cleared the media row's attachment stamps (schema 16 migration) has
            // fallen away with the columns themselves — the stamps now stand as `file` rows in the
            // mark matrix. The language conversion itself stays untouched (known behaviour).

        }
        catch (Exception ex)
        {
            _logger?.LogWarning("[Sub Scribe] could not count the language values (continuing): {Msg}", ex.Message);
        }
    }

    /// <summary>
    /// DL-16: adds the status row's own late column — the count of broken subtitles reported to
    /// SubDL. A table that already carries it is left alone, so the pass runs on every start and
    /// costs one PRAGMA.
    /// </summary>
    private void EnsureStatusColumns()
    {
        try
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = _db.Database.GetDbConnection().CreateCommand())
            {
                if (cmd.Connection!.State != System.Data.ConnectionState.Open)
                {
                    cmd.Connection.Open();
                }

                cmd.CommandText = "PRAGMA table_info(status_stats);";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    existing.Add(reader.GetString(1));
                }
            }

            if (!existing.Contains("BrokenReported"))
            {
                _db.Database.ExecuteSqlRaw("ALTER TABLE status_stats ADD COLUMN BrokenReported INTEGER NOT NULL DEFAULT 0;");
                LogUtil.Normal(_logger, "[Sub Scribe] data file: column BrokenReported added to status_stats.");
            }

            // CF-17: the two season-pack counters reach an existing data file the same way — additively,
            // one PRAGMA per start, no schema bump. A fresh file has them from the model.
            // SR-26: the breakdown of the rejected candidates reaches an existing file
            // the same way — additively, one PRAGMA per start, no marker jump.
            if (!existing.Contains("RejectedReasons"))
            {
                // No pair of curly braces in the SQL: ExecuteSqlRaw reads its text as a
                // format string, and a `{}` inside it ends as "Input string was not in a correct
                // format" — measured on 09.12.2026, the column was missing and /Stats answered 500.
                // Empty means "no breakdown"; the readers treat that like an empty object.
                _db.Database.ExecuteSqlRaw("ALTER TABLE status_stats ADD COLUMN RejectedReasons TEXT NOT NULL DEFAULT '';");
                LogUtil.Normal(_logger, "[Sub Scribe] data file: column RejectedReasons added to status_stats.");
            }

            if (!existing.Contains("SeasonPacksUploaded"))
            {
                _db.Database.ExecuteSqlRaw("ALTER TABLE status_stats ADD COLUMN SeasonPacksUploaded INTEGER NOT NULL DEFAULT 0;");
                LogUtil.Normal(_logger, "[Sub Scribe] data file: column SeasonPacksUploaded added to status_stats.");
            }

            if (!existing.Contains("SeasonPacksDownloaded"))
            {
                _db.Database.ExecuteSqlRaw("ALTER TABLE status_stats ADD COLUMN SeasonPacksDownloaded INTEGER NOT NULL DEFAULT 0;");
                LogUtil.Normal(_logger, "[Sub Scribe] data file: column SeasonPacksDownloaded added to status_stats.");
            }

            // UP-51: the text-fit counter reaches an existing file additively, like the two
            // pack counters — one PRAGMA per start, NO schema bump. Measured on 07.12.2026: the
            // first version raised the marker to 25 and forgot the column; the fresh file had it
            // from the model, the existing one did not, and `GET /Plugins/SubdlSync/Stats` answered
            // 500 (no such column: FittedToSubtitle), because every SELECT through the model failed.
            if (!existing.Contains("FittedToSubtitle"))
            {
                _db.Database.ExecuteSqlRaw("ALTER TABLE status_stats ADD COLUMN FittedToSubtitle INTEGER NOT NULL DEFAULT 0;");
                LogUtil.Normal(_logger, "[Sub Scribe] data file: column FittedToSubtitle added to status_stats.");
            }

// CF-17, LG-05
            if (!existing.Contains("DownloadedSubs"))
            {
                _db.Database.ExecuteSqlRaw("ALTER TABLE status_stats ADD COLUMN DownloadedSubs INTEGER NOT NULL DEFAULT 0;");
                LogUtil.Normal(_logger, "[Sub Scribe] data file: column DownloadedSubs added to status_stats.");
            }

            if (!existing.Contains("SeasonPackSubs"))
            {
                _db.Database.ExecuteSqlRaw("ALTER TABLE status_stats ADD COLUMN SeasonPackSubs INTEGER NOT NULL DEFAULT 0;");
                LogUtil.Normal(_logger, "[Sub Scribe] data file: column SeasonPackSubs added to status_stats.");
            }

            // LG-05: the same second number for the upload direction ("Season packs uploaded (files/subs)").
            if (!existing.Contains("SeasonPackSubsUploaded"))
            {
                _db.Database.ExecuteSqlRaw("ALTER TABLE status_stats ADD COLUMN SeasonPackSubsUploaded INTEGER NOT NULL DEFAULT 0;");
                LogUtil.Normal(_logger, "[Sub Scribe] data file: column SeasonPackSubsUploaded added to status_stats.");
            }

            // : the subs of the SINGLE submissions — the same second number as in the download direction.
            if (!existing.Contains("UploadedSubs"))
            {
                _db.Database.ExecuteSqlRaw("ALTER TABLE status_stats ADD COLUMN UploadedSubs INTEGER NOT NULL DEFAULT 0;");
                LogUtil.Normal(_logger, "[Sub Scribe] data file: column UploadedSubs added to status_stats.");
            }

            // TM-27: the library id correction counter reaches an existing file additively — one PRAGMA per start, no schema bump.
            if (!existing.Contains("IdsCorrected"))
            {
                _db.Database.ExecuteSqlRaw("ALTER TABLE status_stats ADD COLUMN IdsCorrected INTEGER NOT NULL DEFAULT 0;");
                LogUtil.Normal(_logger, "[Sub Scribe] data file: column IdsCorrected added to status_stats.");
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("[Sub Scribe] could not add the status column (continuing): {Msg}", ex.Message);
        }
    }

    /// <summary>
    /// DL-26: the cached download-gate verdict for embedded text tracks reaches an existing data file
    /// additively — one PRAGMA per start, no schema bump. A fresh file gets the columns from the model.
    /// Without this, SELECTs through the model on schema 25 files would fail as soon as the first
    /// embedded gate verdict is written.
    /// </summary>
    private void EnsureTrackGateColumns()
    {
        try
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = _db.Database.GetDbConnection().CreateCommand())
            {
                if (cmd.Connection!.State != System.Data.ConnectionState.Open)
                {
                    cmd.Connection.Open();
                }

                cmd.CommandText = "PRAGMA table_info(track);";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    existing.Add(reader.GetString(1));
                }
            }

            if (existing.Count == 0)
            {
                return; // table not created yet
            }

            if (!existing.Contains("GateVerdict"))
            {
                _db.Database.ExecuteSqlRaw("ALTER TABLE track ADD COLUMN GateVerdict TEXT NULL;");
                LogUtil.Normal(_logger, "[Sub Scribe] data file: column GateVerdict added to track.");
            }

            if (!existing.Contains("GateMeasuredAt"))
            {
                _db.Database.ExecuteSqlRaw("ALTER TABLE track ADD COLUMN GateMeasuredAt TEXT NULL;");
                LogUtil.Normal(_logger, "[Sub Scribe] data file: column GateMeasuredAt added to track.");
            }

            if (!existing.Contains("CueCount"))
            {
                _db.Database.ExecuteSqlRaw("ALTER TABLE track ADD COLUMN CueCount INTEGER NULL;");
                LogUtil.Normal(_logger, "[Sub Scribe] data file: column CueCount added to track.");
            }

            if (!existing.Contains("CharCount"))
            {
                _db.Database.ExecuteSqlRaw("ALTER TABLE track ADD COLUMN CharCount INTEGER NULL;");
                LogUtil.Normal(_logger, "[Sub Scribe] data file: column CharCount added to track.");
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("[Sub Scribe] could not add the track gate columns (continuing): {Msg}", ex.Message);
        }
    }

    /// <summary>
    /// SR-28: the column that extends the search stamp by the source situation reaches an existing
    /// file additively — one PRAGMA per start, no schema bump, as with the counters of CF-17. A
    /// fresh file has it from <see cref="FileTableDdl"/>. If it is missing in an old file and nobody
    /// creates it, every SELECT through the model fails as soon as the stamp is written.
    /// </summary>
    private void EnsureFileSearchSourceColumn()
    {
        try
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = _db.Database.GetDbConnection().CreateCommand())
            {
                if (cmd.Connection!.State != System.Data.ConnectionState.Open)
                {
                    cmd.Connection.Open();
                }

                cmd.CommandText = "PRAGMA table_info(file);";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    existing.Add(reader.GetString(1));
                }
            }

            if (existing.Count > 0 && !existing.Contains("LastSearchSources"))
            {
                _db.Database.ExecuteSqlRaw("ALTER TABLE file ADD COLUMN LastSearchSources TEXT NULL;");
                LogUtil.Normal(_logger, "[Sub Scribe] data file: column LastSearchSources added to file.");
            }

            // RS-17: the same pull-langs for the source marker — the column was added later.
            if (existing.Count > 0 && !existing.Contains("LastSearchPerSource"))
            {
                _db.Database.ExecuteSqlRaw("ALTER TABLE file ADD COLUMN LastSearchPerSource TEXT NULL;");
                LogUtil.Normal(_logger, "[Sub Scribe] data file: column LastSearchPerSource added to file.");
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("[Sub Scribe] could not add the search-source column (continuing): {Msg}", ex.Message);
        }
    }

    /// <summary>
    /// Records the running plugin and Jellyfin versions in area 0.
    /// <para>
    /// Called once at startup. Deliberately NOT called per run: writing the plugin's own version on
    /// every cycle would turn the audit record into a write amplifier.
    /// </para>
    /// </summary>
    /// <param name="pluginVersion">Version of this plugin build.</param>
    /// <param name="jellyfinVersion">Version of the hosting Jellyfin server.</param>
    public void RecordVersions(string? pluginVersion, string? jellyfinVersion)
    {
        try
        {
            var meta = Meta.FindById("db") ?? new MetaEntity { Id = "db", SchemaVersion = CurrentSchemaVersion };
            meta.SchemaVersion = CurrentSchemaVersion;
            meta.PluginVersion = pluginVersion;
            meta.JellyfinVersion = jellyfinVersion;
            meta.Updated = DateTime.UtcNow;
            Meta.Upsert(meta);
            LogUtil.Normal(_logger,
                "[Sub Scribe] data file last written by plugin {Plugin} on Jellyfin {Jellyfin}",
                pluginVersion ?? "unknown", jellyfinVersion ?? "unknown");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("[Sub Scribe] recording versions failed (continuing): {Msg}", ex.Message);
        }
    }

    /// <summary>
    /// Reads the journal mode the data file is actually in, through the live context.
    /// </summary>
    /// <returns>The mode string, e.g. <c>wal</c> or <c>delete</c>.</returns>
    public string ReadJournalMode()
    {
        FlushPending();
        return _db.ReadJournalMode();
    }

    /// <summary>
    /// Drops every idle pooled connection for this database, so a file-level REPLACEMENT of the
    /// database is actually seen by the next open.
    /// <para>
    /// Called by the reset and restore paths immediately before they copy a file over the database.
    /// Pooling is off in this context, but SQLite keeps a process-wide pool registry and the plugin
    /// shares one path across several contexts over its lifetime — so the call is cheap insurance
    /// for the one operation that cannot tolerate a stale handle.
    /// </para>
    /// </summary>
    /// <param name="path">Path of the database file.</param>
    public static void ClearPoolFor(string path)
    {
        using var cn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
        }.ToString());
        SqliteConnection.ClearPool(cn);
        SqliteConnection.ClearAllPools();
    }

    /// <summary>
    /// Folds the write-ahead log into the main file, so the file on disk is a complete,
    /// self-contained snapshot.
    /// <para>
    /// Required before any file-level copy of the database. In WAL mode every committed write sits
    /// in <c>&lt;name&gt;-wal</c> until a checkpoint; a copy taken without this one carries the main
    /// file alone and silently loses everything written since the last checkpoint — and a RESTORE
    /// from such a copy leaves a stale <c>-wal</c> beside the restored file, which SQLite then tries
    /// to apply as if it belonged to it. The previous engine was a single file and needed none of
    /// this, which is exactly why the copy sites are worth checking when the format changes.
    /// </para>
    /// </summary>
    public void Checkpoint()
    {
        FlushPending();
        _db.Database.ExecuteSqlRaw("PRAGMA wal_checkpoint(TRUNCATE);");
    }

    /// <summary>
    /// Delete all expired counters and very old runs.
    /// </summary>
    /// <param name="now">Reference time, defaults to now.</param>
    public void Prune(DateTime? now = null)
    {
        var cutoff = now ?? DateTime.UtcNow;
        var expiredCounters = Counters.DeleteMany(x => x.Expires != null && x.Expires < cutoff);
        var oldRuns = Runs.DeleteMany(x => x.Ended != null && x.Ended < cutoff.AddDays(-30));
        LogUtil.Detail(_logger, "[Sub Scribe] store pruned: {ExpiredCounters} expired counters, {OldRuns} old runs", expiredCounters, oldRuns);
    }

    /// <summary>
    /// Physically compacts the data file. SQLite's <c>VACUUM</c> does in one statement what the
    /// previous engine needed a rebuild for: it rewrites the database into a dense file, which
    /// releases the pages that deletes freed.
    /// <para>
    /// Why this exists: deleting rows in SQLite does not shrink the file. The freed pages go on the
    /// freelist and the file stays as large as before the prune, so a state prune would leave the
    /// store physically untouched.
    /// </para>
    /// <para>
    /// <c>VACUUM</c> cannot run inside a transaction, and this runs on a database other writers hold
    /// open — so the outcome is reported rather than assumed. The returned flag is true only when the
    /// database answers afterwards, so a failed compaction costs the size reduction and nothing else.
    /// </para>
    /// </summary>
    /// <returns>Compaction result: sizes before/after, collections rebuilt, and what became of the
    /// rebuild.</returns>
    /// ST-03: a database refresh compacts in the same run; measured over the database file plus its
    /// write-ahead log, because reporting the main file alone understates the starting size.
    public (long Before, long After, long Rebuilt, CompactOutcome Outcome) Compact()
    {
        // The measured footprint is what the FILE holds, so a batch still in the change tracker
        // would be missing from it and the "before" number would understate the store.
        FlushPending();
        var (mainBefore, walBefore) = MeasureFootprint();
        long beforeTotal = mainBefore + walBefore;

        try
        {
            // Fold the WAL into the main file first. Without this, the bytes a prune just freed are
            // still counted against the data directory in the side file, and VACUUM would report a
            // "before" that no reader ever sees.
            _db.Database.ExecuteSqlRaw("PRAGMA wal_checkpoint(TRUNCATE);");

            _db.Database.ExecuteSqlRaw("VACUUM;");

// ST-03
            //
            // Its OWN try, deliberately: a statistics failure must NOT be reported as a failed
            // compaction. The file WAS shrunk at this point, and the outcomes below ("recovered",
            // "the data file was NOT shrunk") would be a lie about a file that is smaller than it was.
            // The statistics are the cheaper half of the pair and lose nothing but their own freshness.
            bool statisticsRefreshed = false;
            try
            {
                _db.Database.ExecuteSqlRaw("ANALYZE;");
                statisticsRefreshed = true;
            }
            catch (Exception statEx)
            {
                _logger?.LogWarning(
                    "[Sub Scribe-DB] ANALYZE skipped ({Msg}) — the file was compacted, the query statistics stay stale.",
                    statEx.Message);
            }

            // Fold the rewrite in before measuring. VACUUM and ANALYZE BOTH write into the journal
            // in WAL mode, so without this second checkpoint the "after" number describes a journal
            // holding the whole rebuilt database rather than the settled file — measured in the
            // store harness: main 159 744 B plus wal 164 856 B gave the 324 600 B the line reported,
            // against a 155 648 B "before", which reads as a file that doubled while it shrank.
            // ST-03 wants the footprint of the settled store, and the file is meant to be
            // self-contained afterwards (a plain copy is a backup) — one fold serves both.
            _db.Database.ExecuteSqlRaw("PRAGMA wal_checkpoint(TRUNCATE);");

            // A VACUUM rewrites every table; SQLite reports nothing, so the count that the previous
            // engine got from its rebuild is taken from the collections that actually hold rows.
            long rebuilt = _db.GetAreaRowCounts().Count(x => x.Rows > 0);

            var (mainAfter, walAfter) = MeasureFootprint();
            long afterTotal = mainAfter + walAfter;

            LogUtil.Detail(_logger,
                "[Sub Scribe-DB] compacted: {BeforeTotal} -> {AfterTotal} bytes total "
                + "(main {MainBefore} -> {MainAfter}, wal {WalBefore} -> {WalAfter}); "
                + "{Rebuilt} area(s) rewritten, {Released} bytes released; statistics {Stats}.",
                beforeTotal, afterTotal, mainBefore, mainAfter, walBefore, walAfter,
                rebuilt, beforeTotal - afterTotal,
                statisticsRefreshed ? "refreshed" : "stale (ANALYZE did not run)");
            return (beforeTotal, afterTotal, rebuilt, CompactOutcome.Compacted);
        }
        catch (Exception ex)
        {
            // Compaction is housekeeping. A failure must never abort the task that called it — but it
            // must not leave a dead connection behind either. The outcome stays distinguishable:
            // "recovered" means the store works but the FILE WAS NOT SHRUNK, which is not the same
            // message as "compacted".
            _logger?.LogWarning("[Sub Scribe-DB] compaction failed: {Msg}", ex.Message);
            var recovered = VerifyAndRepair(ex);
            return (beforeTotal, beforeTotal, 0,
                recovered ? CompactOutcome.Recovered : CompactOutcome.Broken);
        }
    }

    /// <summary>
    /// Proves the database still answers after a failed compaction.
    /// <para>
    /// The probe is a real query — reading one row — because a flag would only restate what we
    /// already know about the exception. A SQLite connection that survives a failed VACUUM needs no
    /// repair; the check exists so the caller can tell "usable but not shrunk" from "broken".
    /// </para>
    /// </summary>
    /// <param name="cause">The exception the compaction threw, for the log line.</param>
    /// <returns>True when the database answers again.</returns>
    private bool VerifyAndRepair(Exception cause)
    {
        try
        {
            _ = Meta.FindById("db");
            _logger?.LogWarning("[Sub Scribe-DB] data file still answers after the failed compaction ({Cause}).", cause.Message);
            return true;
        }
        catch (Exception probeEx)
        {
            _logger?.LogError(probeEx, "[Sub Scribe-DB] the data file stopped answering after the failed compaction — restart Jellyfin to recover the database.");
            return false;
        }
    }

    /// <summary>
    /// Returns the byte sizes of the database file and its write-ahead log. SQLite in WAL mode keeps
    /// every delete and update in the side <c>-wal</c> file until a checkpoint folds it in.
    /// </summary>
    /// <returns>Main file size and WAL size in bytes; 0 for a file that does not exist.</returns>
    private (long Main, long Wal) MeasureFootprint()
    {
        FlushPending();
        long main = File.Exists(_dbPath) ? new FileInfo(_dbPath).Length : 0;
        var walPath = DbFiles.SidePath(_dbPath, "-wal");
        long wal = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
        return (main, wal);
    }

    /// <summary>
    /// Opens a batch on the underlying context — see <see cref="ScribeSqliteContext.BeginBatch"/>.
    /// <para>
    /// The wrapper exposes it because this is the type the callers hold; the batch state itself
    /// lives beside <c>SaveChanges</c>, which only the context can call.
    /// </para>
    /// </summary>
    public void BeginBatch() => _db.BeginBatch();

    /// <summary>Closes a batch and commits what it accumulated.</summary>
    public void EndBatch() => _db.EndBatch();

    /// <summary>Commits accumulated writes now.</summary>
    public void FlushPending() => _db.FlushPending();

    /// <summary>
    /// CF-16: writes immediately, even when the batch writer counts nothing open — the way for
    /// every caller that wants to read its row back after writing.
    /// </summary>
    public void SaveNow() => _db.SaveNow();

    /// <summary>
    /// CF-16: executes a statement immediately and without entity tracking. Measured on 13.12.2026:
    /// the path via <c>Upsert</c> + <c>SaveChanges</c> reported success while the row in the file
    /// stayed unchanged — with direct SQL the write is what was executed.
    /// </summary>
    /// <param name="sql">Statement with {0} placeholders.</param>
    /// <param name="args">Values for the placeholders.</param>
    /// <returns>Number of affected rows.</returns>
    public int ExecuteSql(string sql, params object?[] args) => _db.ExecuteSql(sql, args);

    /// <summary>
    /// CF-16: read a number directly from the file (sum of the journal). The same lock as every
    /// other write, so that the query does not fall between two statements of a run.
    /// </summary>
    /// <param name="sql">Query with {0} placeholders that returns a number.</param>
    /// <param name="args">Values for the placeholders.</param>
    /// <returns>The number, 0 if the query returns nothing.</returns>
    public long ExecuteScalar(string sql, params object?[] args) => _db.ExecuteScalar(sql, args);

    /// <summary>CF-16: several text values of one query (column list of the check run).</summary>
    /// <param name="sql">Query with {0} placeholders.</param>
    /// <param name="args">Values for the placeholders.</param>
    /// <returns>The first column of all rows as text.</returns>
    public System.Collections.Generic.List<string> ExecuteStringList(string sql, params object?[] args)
        => _db.ExecuteStringList(sql, args);

    /// <summary>
    /// CF-16: several statements as ONE booking. No crash may happen between the journal entry and the summary row —
    /// otherwise the event stands there and the number is missing (the second
    /// opinion on CF-16 named exactly this gap).
    /// </summary>
    /// <param name="schritte">Statements with their values, in this order.</param>
    /// <returns>The number of affected rows per statement.</returns>
    public int[] ExecuteSqlAtomically(params (string Sql, object?[] Args)[] steps)
        => _db.ExecuteSqlAtomically(steps);

    /// <summary>
    /// Replace aliases for a media record by hash. Creates the record if absent.
    /// </summary>
    /// <param name="mediaHash">Media hash.</param>
    /// <param name="patch">Optional mutation.</param>
    /// <returns>The stored record.</returns>
    public FileEntity EnsureFile(string osHash, Action<FileEntity>? patch = null)
    {
        return EnsureFile(osHash, null, null, patch);
    }

    /// <summary>
    /// Replace aliases for a media record by hash, including Jellyfin item id and path.
    /// Creates the record if absent.
    /// </summary>
    /// <param name="mediaHash">Media hash.</param>
    /// <param name="jellyfinItemId">Optional Jellyfin item id.</param>
    /// <param name="path">Optional file path.</param>
    /// <param name="patch">Optional mutation.</param>
    /// <returns>The stored record.</returns>
    public FileEntity EnsureFile(string? osHash, string? jellyfinItemId, string? path, Action<FileEntity>? patch = null)
    {
        // ST-17 (incident 16.11.2026, jf-test 02:51): WITHOUT A KEY THERE IS NO ROW.
        // An empty media hash means "this file has no identity yet" — not "a row
        // without an id". But exactly that was built here: `new FileEntity { Id = null }`, and Entity
        // Framework refuses to attach it ("Unable to track an entity of type 'FileEntity'
        // because its primary key property 'Id' is null"). Since EF Core 10 the rejected
        // instance then stays in the Change Tracker as Detached, and EVERY later SaveChanges
        // of this context throws "Unexpected entry.EntityState: Detached" — the store was thus
        // unwritable for the rest of the process, and the upload cycle ended without a run. Measured
        // in the log: 02:51:48.410 the WRITE-FAILED line, 02:51:48.428 the first Detached warning.
        // The call comes from `MarkSidecar` (download path) when `GetMediaHash` knows no OSHash yet
        // for the file just written. So: create nothing, attach nothing, and
        // pass the statement "no medium known" through — the writer gets an empty, unsaved
        // instance (its copies of the identifiers then stay empty, as without a row).
        if (string.IsNullOrEmpty(osHash))
        {
            LogUtil.Detail(_logger, "[Sub Scribe-DB] media row NOT written: no media hash known (ST-17)");
            return new FileEntity();
        }

        var entity = Files.FindById(osHash);
        if (entity == null)
        {
            entity = new FileEntity { OsHash = osHash, Created = DateTime.UtcNow, LastSeen = DateTime.UtcNow };
        }
        else
        {
            entity.LastSeen = DateTime.UtcNow;
        }

        if (!string.IsNullOrEmpty(jellyfinItemId))
        {
            entity.JellyfinItemId = jellyfinItemId;
        }

        if (!string.IsNullOrEmpty(path))
        {
            entity.Path = path;
        }

        patch?.Invoke(entity);
        Files.Upsert(entity);
        // ST-34: bulk line — one per file and run, hence at true debug level.
        LogUtil.Debug(_logger, "[Sub Scribe-DB] file upsert {Hash} -> {FileId}", osHash, entity.FileId);
        return entity;
    }

    /// <summary>
    /// Builds the primary key of an embedded track. Kept here beside the collection so writers and
    /// readers cannot drift apart on the key shape.
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="subPos">ffmpeg stream position.</param>
    /// <returns>The composite key.</returns>
    public static string EmbedKey(string mediaHash, int subPos) => mediaHash + "|" + subPos;

    /// <summary>
    /// ST-22/SR-05: builds the primary key of a season pack — one pack per season, language, variant
    /// and source.
    /// <para>
    /// The variant is part of the key because a plain pack and an SDH pack of the same season are two
    /// different containers, and every source carries the HI flag as a single field. Without it the
    /// second pack would overwrite the first one's row and the plugin would believe it had published
    /// something it never sent.
    /// </para>
    /// <para>
    /// SR-05: the SOURCE has been the fifth part since 20.11.2026. It was missing as long as only SubDL
    /// built containers; as soon as a second source knows packs, a shared key would be a
    /// shared row — and a pack of one source would overwrite the other's. The
    /// default <c>subdl</c> keeps every caller that does not name the source on the old behaviour.
    /// </para>
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="language">Language code of the pack at its source.</param>
    /// <param name="hearingImpaired">HI/SDH variant flag.</param>
    /// <param name="source">Source that carries the pack — must be named explicitly (SR-07); a default would
    /// build the SubDL key for every forgotten call and silently hit the wrong row.</param>
    /// <returns>The composite key.</returns>
    public static string PackKey(
        string imdbId, int season, string language, bool hearingImpaired,
        string source)
        => imdbId + "|S" + season.ToString(System.Globalization.CultureInfo.InvariantCulture)
           + "|" + language + "|" + (hearingImpaired ? "hi" : "plain")
           + "|" + (string.IsNullOrWhiteSpace(source) ? PackEntity.SubdlSource : source);

    /// <inheritdoc />
    public void Dispose()
    {
        // A batch left open by an exception still owns writes the unbatched store would have
        // committed, so the close drains them before the file handle goes away.
        try
        {
            FlushPending();
        }
        catch (Exception ex)
        {
            LogUtil.Detail(_logger, "[Sub Scribe-DB] pending writes could not be flushed on dispose: {Msg}", ex.Message);
        }

        _db.Dispose();
    }
}

/// <summary>
/// The Entity Framework Core model over the plugin's own SQLite file.
/// <para>
/// One <see cref="DbSet{TEntity}"/> per area, with the business key as the primary key — never an
/// auto-assigned id (ST-13). The indexes are declared here so they exist in the schema rather than
/// being created at runtime on every open.
/// </para>
/// </summary>
public sealed class ScribeSqliteContext : DbContext
{
    private readonly string _path;

    /// <summary>
    /// Initializes a new instance of the <see cref="ScribeSqliteContext"/> class.
    /// </summary>
    /// <param name="path">Path of the SQLite file, this plugin's own.</param>
    public ScribeSqliteContext(string path)
    {
        _path = path;
    }

    /// <summary>Path of the database file this context owns.</summary>
    public string Path => _path;

    /// <summary>
    /// The one gate every read and write goes through.
    /// <para>
    /// NOT optional, and not a performance choice. A <see cref="DbContext"/> is single-threaded by
    /// contract: a second operation started while another is in flight throws
    /// <c>InvalidOperationException</c> ("A second operation was started on this context instance
    /// before a previous operation completed"). The plugin shares ONE context across all registries,
    /// the scheduled tasks and the API endpoints, and the configuration page polls
    /// <c>/Plugins/SubdlSync/Stats</c> every 10 seconds while a worker writes — so without this gate
    /// the failure is not hypothetical, it is a matter of timing.
    /// </para>
    /// <para>
    /// The previous engine held thread-safe collection handles and needed no such gate. This is the
    /// one behavioural difference the format change introduced that the callers cannot see, which is
    /// why it lives here rather than at every call site.
    /// </para>
    /// </summary>
    public object Gate { get; } = new();

    /// <summary>
    /// ST-17: the plugin's logger, handed down by <see cref="ScribeDbContext"/> so a store-side guard
    /// can warn without a second wiring path. Null in a host-free probe, so every use is optional.
    /// </summary>
    public ILogger? Logger { get; set; }

    /// <summary>
    /// ST-17: a rejected attach must not poison this context for the rest of the process.
    /// <para>
    /// Entity Framework Core 10 leaves the instance behind as a <c>Detached</c> entry when it refuses
    /// to track it (measured 16.11.2026 on 10.0.11: "Unable to track an entity … primary key property
    /// 'Id' is null"). From then on EVERY <c>SaveChanges</c> of the same context throws
    /// <c>ArgumentOutOfRangeException: Unexpected entry.EntityState: Detached</c> from the command
    /// batch preparer, and nothing can be written again — that is how one unkeyed media row ended a
    /// whole upload cycle ("cycle finished without an upload run", jf-test 02:51–03:07).
    /// </para>
    /// <para>
    /// The repair drops the ghosts and re-attaches everything else from the same instances, so the
    /// identity map and every pending change survive. It is safe to retry because the exception is
    /// thrown while the commands are PREPARED, before any of them is executed: a failed preparation
    /// writes nothing at all. A second failure is NOT swallowed — the retry is the last word, and a
    /// store that still refuses stays visible.
    /// </para>
    /// </summary>
    /// <inheritdoc />
    /// <summary>ST-47: hooks that run after a successful write (to forget rows).</summary>
    private readonly List<Action> _afterSave = new();

    /// <summary>ST-47: registers a hook for the next successful write.</summary>
    /// <param name="hook">The hook.</param>
    internal void OnAfterSave(Action hook)
    {
        lock (Gate)
        {
            _afterSave.Add(hook);
        }
    }

    public override int SaveChanges()
    {
        // CF-06 (finding 13.12.2026, 18:00): the message "A second operation was started on this context
        // instance" came about 11x on /Plugins/SubdlSync/Stats — the display was reading while a run
        // was writing. The cause was not the display: several registries call db.SaveChanges() without the
        // context's gate. A DbContext is single-threaded; that is why NOW every write holds the
        // gate — even the one a caller starts without a gate. Monitor is re-entrant, so a
        // gate already held (SaveNow, ScribeSet.Upsert) stays without consequence.
        lock (Gate)
        {
            int writtenCounts = SaveChangesGated();
            foreach (var hook in _afterSave.ToList())
            {
                hook();
            }

            return writtenCounts;
        }
    }

    private int SaveChangesGated()
    {
        try
        {
            return base.SaveChanges();
        }
        catch (ArgumentOutOfRangeException ex) when (IsDetachedGhost(ex) && RestoreTracker())
        {
            Logger?.LogWarning(
                "[Sub Scribe-DB] a rejected row left a Detached entry in the change tracker; the tracker was rebuilt and the write retried ({Msg})",
                ex.Message);
            return base.SaveChanges();
        }
        catch (DbUpdateConcurrencyException ex)
        {
            return RetryAfterVanishedRows(ex);
        }
        catch (InvalidOperationException)
        {
            ChangeTracker.Clear();
            throw;
        }
        catch (DbUpdateException)
        {
            ChangeTracker.Clear();
            throw;
        }
    }

    /// <summary>
    /// ST-44/ST-44 (finding 23.11.2026, 19:46 and 20:11): a row that is already gone when writing
        /// is no error for a DELETE — the goal is reached; for an UPDATE there is nothing left to
        /// write. The cause is the delete propagation in the schema (<c>pack_track</c> hangs with
        /// <c>ON DELETE CASCADE</c> on <c>pack</c> and <c>track</c>): the cascade clears away rows that the
        /// context still keeps as "unchanged", and every such DELETE hits 0 rows.
        /// <para>
        /// WHY IN A LOOP: the exception names only the entries of ONE command from the batch. A
        /// single retry, when measuring (20:11), hit the next cascade row and tore down the
        /// refresh again. Each round ticks off the reported entries until no "already gone" row
        /// stands in the batch any more.
        /// </para>
        /// </summary>
        /// <param name="zuerst">The exception of the first attempt.</param>
        /// <returns>The number of rows written.</returns>
        private int RetryAfterVanishedRows(DbUpdateConcurrencyException initially)
        {
        DbUpdateConcurrencyException pendingList = initially;
        for (int round = 1; round <= 200; round++)
        {
            var vanished = pendingList.Entries.ToList();
            foreach (var entry in vanished)
            {
                entry.State = EntityState.Detached;
            }

            Logger?.LogWarning(
                "[Sub Scribe-DB] {Count} row(s) were already gone when the write ran — dropped as done, retry {Round} (ST-44/ST-44).",
                vanished.Count,
                round);

            try
            {
                return base.SaveChanges();
            }
            catch (DbUpdateConcurrencyException onward)
            {
                pendingList = onward;
            }
        }

        throw pendingList;
    }

    /// <summary>ST-17: the one exception shape the tracker repair answers to.</summary>
    /// <param name="ex">The thrown exception.</param>
    /// <returns>True when this is the Detached-ghost failure of the command batch preparer.</returns>
    private static bool IsDetachedGhost(Exception ex)
        => ex.Message.Contains("Unexpected entry.EntityState", StringComparison.Ordinal);

    /// <summary>
    /// ST-17: rebuilds the change tracker without the entries Entity Framework left as
    /// <c>Detached</c>, keeping every other row tracked with the state it had.
    /// <para>
    /// Setting <c>Entry.State = Detached</c> on the ghost does NOT remove it — measured against
    /// 10.0.11: the entry stays in the tracker and the next save throws the same exception. Only
    /// <see cref="ChangeTracker.Clear"/> drops it, which is why every tracked row is captured first
    /// and re-attached afterwards (as <c>Added</c>/<c>Modified</c>/<c>Deleted</c>/<c>Unchanged</c>).
    /// keeps "read a row, mutate it, save it" working — an untracked cached row would make a later
    /// save silently write nothing.
    /// </para>
    /// </summary>
    /// <returns>True when the tracker was rebuilt, false when even that failed.</returns>
    /// <summary>
    /// QA-05: releases the ChangeTracker. The shared context lives as long as the plugin, and
    /// every row read stays tracked in it: measured on 11.12.2026 that was 41,362 rows.
    /// That costs object, state and key mapping per entry — and the GC cannot collect any of it
    /// as long as the context holds them. At the end of a run no write work is left
    /// open; then the tracker may become empty.
    /// <para>
    /// Call ONLY at the end of a run, after all writes have finished: a discarded
    /// row that is later to be saved would silently write nothing.
    /// </para>
    /// </summary>
    public void ReleaseTracker()
    {
        lock (Gate)
        {
            try
            {
                ChangeTracker.Clear();
            }
            catch (Exception)
            {
                // A tracker that cannot be emptied is no reason to lose a run.
            }

            try
            {
                // ST-47: the page cache is released instead of waiting for the next GC.
                // It hangs on this connection; pooled siblings keep their own, small
                // cache (cap 8 MB from ConfigurePragmas).
                Database.ExecuteSqlRaw("PRAGMA shrink_memory;");
            }
            catch (Exception)
            {
                // A cache that cannot be released is no reason to lose a run.
            }

            try
            {
                // ST-47: the rows are released, but the memory has not been given back yet —
                // measured on 16.12.2026 the heap stayed at 194–199 MB after a run, although only
                // 8 rows stood in the context. A compacting GC at the end of the run gives it back;
                // it costs a short pause, and afterwards no run is open any more.
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            }
            catch (Exception)
            {
                // A GC that does not run is no reason to lose a run.
            }
        }
    }

    private bool RestoreTracker()
    {
        try
        {
            // Detect first: a row mutated by its caller still reads "Unchanged" until change
            // detection runs, and re-attaching it as Unchanged would discard that change.
            ChangeTracker.DetectChanges();

            var snapshot = ChangeTracker.Entries()
                .Where(e => e.State != EntityState.Detached)
                .Select(e => (e.Entity, e.State))
                .ToList();

            ChangeTracker.Clear();

            foreach (var (entity, state) in snapshot)
            {
                try
                {
                    Entry(entity).State = state;
                }
                catch (Exception)
                {
                    // One row that cannot be attached again must not abort the repair; it is lost,
                    // and the warning above names the cause.
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            Logger?.LogWarning("[Sub Scribe-DB] the change tracker could not be rebuilt ({Msg})", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// How many writes may accumulate before a batch commits on its own.
    /// <para>
    /// The floor exists so the change tracker never walks an unbounded set: Entity Framework runs
    /// change detection over every tracked row on each <c>SaveChanges</c>, and the row cache holds
    /// whole areas. On the largest install measured (11 153 embedded rows, 1 201 media rows) 500
    /// keeps that walk cheap while collapsing a 14 000-write scan into roughly 28 commits.
    /// </para>
    /// </summary>
    public const int BatchFloor = 500;

    private int _batchDepth;
    private int _pendingWrites;

    /// <summary>
    /// Opens a batch: writes made until <see cref="EndBatch"/> accumulate and commit together
    /// instead of one transaction per row.
    /// <para>
    /// WHY this exists: a single row used to cost one commit, and a commit is a platter sync.
    /// Measured live (08.10.2026): a library scan issued 9 644 writes at a flat 45 ms each — 496 s
    /// of wall time for a pass that changed nothing. The upload and download pipelines write through
    /// the same path, so the cost was never the seeder's alone.
    /// </para>
    /// <para>
    /// READ-AFTER-WRITE IS PRESERVED WITHOUT THE COMMIT: readers go through the per-area row cache,
    /// which the areas maintain in place, so a value written a moment ago is visible to this context
    /// before it is durable. What changes is when the FILE receives it — an independent context (the
    /// config page holds one) sees it at the next flush, up to <see cref="BatchFloor"/> rows later.
    /// </para>
    /// <para>
    /// Callers pair this with <see cref="EndBatch"/> in a <c>finally</c>: an exception that skips the
    /// close would drop the accumulated writes, where the unbatched store had already persisted each
    /// one.
    /// </para>
    /// </summary>
    public void BeginBatch() => _batchDepth++;

    /// <summary>
    /// Closes a batch and commits what it accumulated. Nested batches commit at the outermost close,
    /// so a caller opening one inside another cannot flush a half-finished unit of work.
    /// </summary>
    public void EndBatch()
    {
        if (_batchDepth > 0)
        {
            _batchDepth--;
        }

        if (_batchDepth == 0)
        {
            FlushPending();
        }
    }

    /// <summary>
    /// Persists one write, or accumulates it while a batch is open. The areas call this instead of
    /// <c>SaveChanges</c> directly, so the batching decision lives in one place.
    /// </summary>
    public void RequestSave()
    {
        // RS-19 (measurement 09.12.2026, 23:00:46): the batch write bypassed the shared lock.
        // A run died with "A second operation was started on this context instance", while the
        // status page was reading the database — the same context, two threads. Now it counts and writes
        // under the same lock as every other access.
        lock (Gate)
        {
            _pendingWrites++;
            if (_batchDepth == 0 || _pendingWrites >= BatchFloor)
            {
                FlushPending();
            }
        }
    }

    /// <summary>
    /// Commits accumulated writes now. Called at the end of a batch and at every point whose answer
    /// comes from the FILE rather than the row cache: area row counts, footprint, checkpoint,
    /// compaction and disposal.
    /// </summary>
    /// <summary>
    /// CF-16: writes IMMEDIATELY, even when the batch writer counts nothing open.
    /// <see cref="FlushPending"/> returns at <c>_pendingWrites == 0</c> — whoever wants to read the row
    /// back after a write attempt needs a way that does not hang on that counter.
    /// </summary>
    public int ExecuteSql(string sql, params object?[] args)
    {
        lock (Gate)
        {
            return Database.ExecuteSqlRaw(sql, args);
        }
    }

    /// <summary>CF-16: the first column of all rows as text.</summary>
    /// <param name="sql">Query with {0} placeholders.</param>
    /// <param name="args">Values for the placeholders.</param>
    /// <returns>List of the text values.</returns>
    public System.Collections.Generic.List<string> ExecuteStringList(string sql, params object?[] args)
    {
        lock (Gate)
        {
            return Database.SqlQueryRaw<string>(sql, args).ToList();
        }
    }

    /// <summary>CF-16: several statements in ONE transaction — journal and summary row together.</summary>
    /// <param name="schritte">Statements with their values.</param>
    /// <returns>Affected rows per statement.</returns>
    public int[] ExecuteSqlAtomically(params (string Sql, object?[] Args)[] steps)
    {
        lock (Gate)
        {
            using var transaction = Database.BeginTransaction();
            var results = new System.Collections.Generic.List<int>(steps.Length);
            foreach (var (sql, args) in steps)
            {
                results.Add(Database.ExecuteSqlRaw(sql, args));
            }

            transaction.Commit();
            return results.ToArray();
        }
    }

    /// <summary>CF-16: read a number — the sum of the counter journal.</summary>
    /// <param name="sql">Query with {0} placeholders.</param>
    /// <param name="args">Values for the placeholders.</param>
    /// <returns>The first number of the first row, 0 when there is none.</returns>
    public long ExecuteScalar(string sql, params object?[] args)
    {
        lock (Gate)
        {
            foreach (var value in Database.SqlQueryRaw<long>(sql, args))
            {
                return value;
            }

            return 0;
        }
    }

    /// <summary>CF-16: writes immediately, even when the batch writer counts nothing open.</summary>
    public void SaveNow()
    {
        lock (Gate)
        {
            _pendingWrites = 0;
            SaveChanges();
        }
    }

    /// <summary>Commits accumulated writes now.</summary>
    public void FlushPending()
    {
        // RS-19: SaveChanges belongs under the same lock as reading and writing. Without that, a
        // concurrent request (status page, diagnostics) could use the context in the middle of the batch write —
        // the run then aborted with an InvalidOperationException. The lock is
        // re-entrant, so nested calls from locked blocks stay allowed.
        lock (Gate)
        {
            if (_pendingWrites == 0)
            {
                return;
            }

            _pendingWrites = 0;
            SaveChanges();
        }
    }

    /// <summary>Area 0: the single compatibility row.</summary>
    public DbSet<MetaEntity> MetaRows => Set<MetaEntity>();

    /// <summary>Area 1: OSHash cache.</summary>
    public DbSet<OshashEntity> OshashRows => Set<OshashEntity>();

    /// <summary>Area 2: video files (`file`).</summary>
    public DbSet<FileEntity> FileRows => Set<FileEntity>();

    /// <summary>Area 2: embedded subtitle tracks (`track`).</summary>
    public DbSet<TrackEntity> TrackRows => Set<TrackEntity>();

    /// <summary>Area 3: sidecar subtitle files (`sidecar`).</summary>
    public DbSet<SidecarEntity> SidecarRows => Set<SidecarEntity>();

    /// <summary>Area 4: burned download candidates.</summary>
    /// <summary>Retry and fail-budget counters.</summary>
    public DbSet<CounterEntity> CounterRows => Set<CounterEntity>();

    /// <summary>Pipeline run bookkeeping.</summary>
    public DbSet<PipelineRunEntity> RunRows => Set<PipelineRunEntity>();

    /// <summary>QA-09: TMDb answers, so a restart does not re-ask the same questions.</summary>

    /// <summary>Area 5: cumulative GUI counters.</summary>
    public DbSet<StatusStatsEntity> StatusRows => Set<StatusStatsEntity>();

    /// <summary>Area 6: the last run of each worker.</summary>
    public DbSet<WorkerRunEntity> WorkerRunRows => Set<WorkerRunEntity>();

    /// <summary>The published season packs — one row per season, language and variant (ST-22).</summary>
    public DbSet<PackEntity> PackRows => Set<PackEntity>();

    /// <summary>UP-23: the aired episode numbers per season, so a restart does not re-ask IMDb/TMDb.</summary>
    public DbSet<AiredSeasonEntity> AiredSeasonRows => Set<AiredSeasonEntity>();

    /// <summary>UP-23: the stored pack verdicts with the signature of the members they were made for.</summary>
    public DbSet<PackSeasonEntity> PackSeasonRows => Set<PackSeasonEntity>();

    /// <summary>UP-49: the season census — one row per episode and its file languages.</summary>
    public DbSet<SeasonCensusEntity> SeasonCensusRows => Set<SeasonCensusEntity>();

    /// <summary>TM-19: the remembered refusals of the sources, per track and content hash.</summary>
    public DbSet<SourceRefusalEntity> SourceRefusalRows => Set<SourceRefusalEntity>();

    /// <summary>TM-18: the titles whose creation keeps failing, and the ones paused right now.</summary>
    public DbSet<TitleFailureEntity> TitleFailureRows => Set<TitleFailureEntity>();

    /// <summary>
    /// Sets the pragmas this store runs with. Called once per context, right after the schema exists.
    /// <para>
    /// <c>journal_mode=WAL</c> is set EXPLICITLY, because it is not the default: SQLite and Entity
    /// Framework both start in the rollback-journal mode (<c>delete</c>) — verified by reading
    /// <c>PRAGMA journal_mode</c> back on a fresh EF-created file, which answered <c>delete</c>. WAL
    /// is what this store wants: the plugin has one writer (a scheduled task, serialised by the
    /// global run lock) and several readers (the configuration page polls every 10 seconds, the
    /// diagnostics endpoint walks four areas), and in WAL a reader never blocks the writer or sees a
    /// half-written state.
    /// </para>
    /// <para>
    /// reason the reset and restore paths must checkpoint before they copy the file: in WAL the
    /// committed writes sit in the side journal until a checkpoint, and a copy that ignores it is a
    /// backup missing everything since the last one.
    /// </para>
    /// <para>
    /// <c>busy_timeout</c> covers the one case the in-process gate cannot: two CONTEXTS, or a
    /// second process, over the same file. SQLite then answers "database is locked" immediately;
    /// the timeout makes it wait instead of failing a scheduled run.
    /// </para>
    /// </summary>
    public void ConfigurePragmas()
    {
        Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        Database.ExecuteSqlRaw("PRAGMA busy_timeout=5000;");
        Database.ExecuteSqlRaw("PRAGMA synchronous=NORMAL;");

// ST-47
        Database.ExecuteSqlRaw("PRAGMA cache_size=-2000;");
    }

    /// <summary>
    /// Reads the journal mode the FILE is actually in.
    /// </summary>
    /// <returns>The mode string, e.g. <c>wal</c> or <c>delete</c>.</returns>
    public string ReadJournalMode()
    {
        using var cn = (SqliteConnection)Database.GetDbConnection();
        cn.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode;";
        return Convert.ToString(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
    }

    /// <summary>
    /// Row counts per area, for the diagnostics endpoint and the compaction line.
    /// </summary>
    /// <returns>One entry per area with its row count.</returns>
    public List<(string Area, long Rows)> GetAreaRowCounts()
        => new()
        {
            ("meta", MetaRows.LongCount()),
            ("oshashes", OshashRows.LongCount()),
            ("file", FileRows.LongCount()),
            ("track", TrackRows.LongCount()),
            ("sidecar", SidecarRows.LongCount()),
            // ST-19: the three source tables stand in place of the matrix and the rejected
            // candidates — the diagnostics count them individually, because their rows are different things.
            ("upload", UploadRows.LongCount()),
            ("reference", ReferenceRows.LongCount()),
            ("badapple", BadAppleRows.LongCount()),
            ("counters", CounterRows.LongCount()),
            ("runs", RunRows.LongCount()),
            ("status_stats", StatusRows.LongCount()),
            ("worker_runs", WorkerRunRows.LongCount()),
        };

    /// <inheritdoc />
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        // WAL so a reader never blocks a writer; the plugin has one writer and several readers
        // (config page, diagnostics, scheduled tasks) on the same file.
        // Pooling OFF, deliberately. The plugin's reset and restore routes are file-level
        // operations: they dispose the context, copy a file over the database and open a fresh
        // context. With pooling ON the physical connection is not closed on Dispose — it returns
        // to the pool holding the file handle and its WAL index — so the copy does not take
        // effect and the reopened context reads the OLD file. Measured, in a probe that mirrors
        // both paths: pooling ON → 2 of 3 rows restored and a mutated value still reads 999;
        // pooling OFF → 3 of 3 and the backed-up value. The cost is one connection open per
        // context, and the plugin creates one context per process.
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();

        optionsBuilder.UseSqlite(cs, sqlite =>
        {
            // The plugin schema is created by EnsureCreated and owned by the plugin alone, so no
            // migration assembly is involved.
            sqlite.CommandTimeout(30);
        });
        optionsBuilder.EnableSensitiveDataLogging(false);
    }

    /// <summary>ST-19: the model of the three source tables.</summary>
    public DbSet<UploadEntity> UploadRows => Set<UploadEntity>();

    /// <summary>ST-19: the model of the references.</summary>
    public DbSet<ReferenceEntity> ReferenceRows => Set<ReferenceEntity>();

    /// <summary>ST-19: the model of the bad downloads.</summary>
    public DbSet<BadAppleEntity> BadAppleRows => Set<BadAppleEntity>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<MetaEntity>(e =>
        {
            e.ToTable("meta");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<OshashEntity>(e =>
        {
            e.ToTable("oshashes");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<FileEntity>(e =>
        {
            e.ToTable("file");
            e.HasKey(x => x.FileId);
            // ST-21: the hash is the ADDRESS under which the file is found again — unique, but
            // not the identity. A second record with the same hash would be the same file.
            e.HasIndex(x => x.OsHash).IsUnique();
            e.HasIndex(x => x.ImdbId);
            e.HasIndex(x => x.TmdbId);
            e.HasIndex(x => x.Path);
            e.HasIndex(x => x.JellyfinItemId);
        });

        modelBuilder.Entity<TrackEntity>(e =>
        {
            e.ToTable("track");
            // ST-20: the key is the ID ITSELF (`#yyyyy#zzz`); the file stands in it. The derived
            // `FileId` does not belong in the table — a second column would be the same statement twice.
            e.HasKey(x => x.TrackId);
            e.Ignore(x => x.FileId);
            e.HasIndex(x => x.MediaHash);
            e.HasIndex(x => x.ContentHash);
            e.HasIndex(x => x.Status);
        });

        modelBuilder.Entity<SidecarEntity>(e =>
        {
            e.ToTable("sidecar");
            e.HasKey(x => x.TrackId);
            e.Ignore(x => x.FileId);
            e.HasIndex(x => x.ContentHash);
            e.HasIndex(x => x.MediaHash);
            e.HasIndex(x => x.Status);
            e.HasIndex(x => x.Language);
        });

        // ST-19: a container's membership — the array, row by row.
        modelBuilder.Entity<PackTrackEntity>(e =>
        {
            e.ToTable("pack_track");
            e.HasKey(x => new { x.PackId, x.TrackId });
            e.HasIndex(x => x.PackId);
            e.HasIndex(x => x.TrackId);
            e.HasOne<PackEntity>().WithMany().HasForeignKey(x => x.PackId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<TrackEntity>().WithMany().HasForeignKey(x => x.TrackId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CounterEntity>(e =>
        {
            e.ToTable("counters");
            // Key, not the numeric Id: the previous engine's auto id is what made an upsert unable
            // to find the row it meant to update (ST-13). The business key is the identity.
            e.HasKey(x => x.Key);
            e.HasIndex(x => x.Expires);
        });

        modelBuilder.Entity<PipelineRunEntity>(e =>
        {
            e.ToTable("runs");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.HasIndex(x => x.Started);
        });

        modelBuilder.Entity<StatusStatsEntity>(e =>
        {
            e.ToTable("status_stats");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<WorkerRunEntity>(e =>
        {
            e.ToTable("worker_runs");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<PackEntity>(e =>
        {
            e.ToTable("pack");
            // ST-21: the pack carries its own identifier; the season key stays the address under
            // which the callers ask for it — unique, so that "one container per season/language/variant/
            // source" still holds.
            e.HasKey(x => x.PackId);
            e.HasIndex(x => x.SeasonKey).IsUnique();
            e.HasIndex(x => x.ImdbId);
            e.HasIndex(x => x.Season);
        });

        // UP-23: explicit name, so the table created by EnsureAiredSeasonsTable is the one EF reads.
        modelBuilder.Entity<AiredSeasonEntity>(e =>
        {
            e.ToTable("aired_seasons");
            e.HasKey(x => x.Id);
        });

        // TM-18: and for the title ladder.
        modelBuilder.Entity<TitleFailureEntity>(e =>
        {
            e.ToTable("title_failures");
            e.HasKey(x => x.Id);
        });

        // TM-19: and for the remembered source refusals.
        modelBuilder.Entity<SourceRefusalEntity>(e =>
        {
            e.ToTable("source_refusals");
            e.HasKey(x => x.Id);
        });

        // ST-19: the three source tables. The table names are the same ones that
        // SourceStore.EnsureTables (and the migration run before it) create — otherwise one part would write
        // into a table that the other never reads.
        modelBuilder.Entity<UploadEntity>(e =>
        {
            e.ToTable("upload");
            e.HasKey(x => new { x.SubjectId, x.Source });
            e.HasIndex(x => x.Source);
        });

        modelBuilder.Entity<ReferenceEntity>(e =>
        {
            e.ToTable("reference");
            e.HasKey(x => new { x.SubjectId, x.Source });
            e.HasIndex(x => x.Source);
            e.HasIndex(x => x.DownloadSourceId);
            e.HasIndex(x => x.UploadedId);
        });

        modelBuilder.Entity<BadAppleEntity>(e =>
        {
            e.ToTable("badapple");
            // ST-36: the Member belongs to the key — two broken subs of a pack are two rows.
            e.HasKey(x => new { x.SubjectId, x.Source, x.SourceId, x.Member });
            e.HasIndex(x => x.Source);
            e.HasIndex(x => new { x.SubjectId, x.Language });
        });

        // UP-23: same contract for the pack verdicts.
        modelBuilder.Entity<PackSeasonEntity>(e =>
        {
            e.ToTable("pack_seasons");
            e.HasKey(x => x.Id);
        });

        // UP-49: the season census of the files. The table name is spelled out for the same
        // reason as the neighbours: the raw CREATE above and the model must agree.
        modelBuilder.Entity<SeasonCensusEntity>(e =>
        {
            e.ToTable("season_census");
            e.HasKey(x => x.Id);
        });
    }
}

/// <summary>
/// One area of the store, reached by the same verbs the previous engine offered —
/// <c>FindById</c>, <c>FindAll</c>, <c>Find</c>, <c>Upsert</c>, <c>DeleteMany</c>, <c>Exists</c>,
/// <c>Count</c>.
/// <para>
/// Why the predicates are evaluated in memory rather than handed to Entity Framework as SQL: the
/// registries depend on that behaviour and say so. <c>QaFailTracker</c> compares languages with
/// <c>String.Equals(..., StringComparison.OrdinalIgnoreCase)</c>, which no provider can translate,
/// and the stored values are the plugin's own strings — a provider that translates the same
/// comparison into SQL <c>LIKE</c> changes which rows match. A silent difference in matching is
/// exactly the class of bug the registry code was written to avoid, so the comparison stays where it
/// was: in LINQ-to-objects.
/// </para>
/// <para>
/// That is affordable because these areas are small — measured on a live install: 117 rows across
/// all ten areas, the largest being 86 embedded tracks. Rows are read once per area, kept for the
/// lifetime of the context, and invalidated on write, so a read costs a memory walk and a write one
/// round trip.
/// </para>
/// </summary>
/// <typeparam name="TEntity">The area's row type.</typeparam>
public sealed class ScribeSet<TEntity>
    where TEntity : class
{
    private readonly ScribeSqliteContext _db;
    private readonly Func<TEntity, string> _keyText;

    /// <summary>ST-49: the same key as an expression, so that the database can read it.</summary>
    private readonly Expression<Func<TEntity, string>>? _keySql;

    /// <summary>
    /// ST-50: the same key, but split into its two columns — and therefore readable through the
    /// index that the primary key already carries. The concatenated form
    /// (<c>SubjectId || '|' || Source</c>) cannot use that index: SQLite has to build the text for
    /// every row before it can compare. Measured 25.12.2026: 7,156 mark reads per upload scan,
    /// 2 lookups each, about 120-150 ms per lookup — 13 to 17 minutes for one scan of 1,896 files.
    /// </summary>
    private readonly Expression<Func<TEntity, string, string, bool>>? _keySqlPair;
    private bool _dirty = true;

    /// <summary>
    /// Initializes a new instance of the <see cref="ScribeSet{TEntity}"/> class.
    /// </summary>
    /// <param name="db">The owning context.</param>
    /// <param name="keyText">Reads the business key as text, for in-memory lookup.</param>
    public ScribeSet(
        ScribeSqliteContext db,
        Func<TEntity, string> keyText,
        Action<TEntity>? onNew = null,
        Expression<Func<TEntity, string>>? keySql = null,
        Expression<Func<TEntity, string, string, bool>>? keySqlPair = null)
    {
        _db = db;
        _keyText = keyText;
        _onNew = onNew;
        _keySql = keySql;
        _keySqlPair = keySqlPair;
        _db.OnAfterSave(DetachForgotten);
    }

    /// <summary>
    /// ST-50: the WHERE clause for one business key — as two equalities on the two columns when the
    /// key is composed of exactly two, otherwise over the one translated expression. Returns null when
    /// the key cannot be read from the database at all.
    /// </summary>
    /// <param name="id">The business key, as <see cref="_keyText"/> builds it.</param>
    /// <returns>The predicate, or null.</returns>
    private Expression<Func<TEntity, bool>>? WhereById(string id)
    {
        if (_keySqlPair != null)
        {
            // The source key never carries the separator; the subject may (hash|pos|lang|hi).
            int trenner = id.LastIndexOf('|');
            if (trenner > 0)
            {
                string subject = id[..trenner];
                string source = id[(trenner + 1)..];
                return Expression.Lambda<Func<TEntity, bool>>(
                    new TwoFieldBinder(_keySqlPair.Parameters[1], _keySqlPair.Parameters[2], subject, source)
                        .Visit(_keySqlPair.Body)!,
                    _keySqlPair.Parameters[0]);
            }
        }

        if (_keySql != null)
        {
            return Expression.Lambda<Func<TEntity, bool>>(
                Expression.Equal(_keySql.Body, Expression.Constant(id)),
                _keySql.Parameters);
        }

        return null;
    }

    /// <summary>ST-50: puts the two key parts in place of the two value parameters; the entity stays.</summary>
    private sealed class TwoFieldBinder : ExpressionVisitor
    {
        private readonly ParameterExpression _a;
        private readonly ParameterExpression _b;
        private readonly string _valueA;
        private readonly string _valueB;

        public TwoFieldBinder(ParameterExpression a, ParameterExpression b, string valueA, string valueB)
        {
            _a = a;
            _b = b;
            _valueA = valueA;
            _valueB = valueB;
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (node == _a)
            {
                return Expression.Constant(_valueA);
            }

            return node == _b ? Expression.Constant(_valueB) : base.VisitParameter(node);
        }
    }

    /// <summary>ST-47: rows that nobody needs any more after writing.</summary>
    private readonly List<TEntity> _forget = new();

    /// <summary>
    /// ST-47: write and forget. After the next successful write the row is taken out of the
    /// context and the row store — it is written, and whoever only created it does not
    /// hold it. The next upsert finds it via the database ().
    /// </summary>
    /// <param name="entity">The row just written.</param>
    public void ForgetAfterSave(TEntity entity)
    {
        lock (_db.Gate)
        {
            _forget.Add(entity);
        }
    }

    private void DetachForgotten()
    {
        lock (_db.Gate)
        {
            foreach (var entity in _forget)
            {
                _rowCache.Remove(entity);
                try
                {
                    _db.Entry(entity).State = EntityState.Detached;
                }
                catch (InvalidOperationException)
                {
                }
            }

            _forget.Clear();
        }
    }

    /// <summary>
    /// ST-21: what a NEW row gets before it is attached — the identifier and, for a track,
    /// file, pack and track number. The hook only runs on creation; an existing row keeps its
    /// identifier, because an identifier is immutable.
    /// </summary>
    private readonly Action<TEntity>? _onNew;

    /// <summary>Every row of the area.</summary>
    /// <returns>The rows.</returns>
    public IEnumerable<TEntity> FindAll()
    {
        lock (_db.Gate)
        {
            return Rows().ToList();
        }
    }

    /// <summary>
    /// CF-23: the area's rows for a reader that does not want to write — without memory.
    /// <para>
    /// WHY THIS METHOD EXISTS: <see cref="FindAll"/> is the write path. It pulls the whole table into
    /// the identity map, so that a row changed afterwards is exactly the instance that gets saved,
    /// and it keeps it for the lifetime of the shared context. For an endpoint that only reports,
    /// both are wrong: it needs the rows for a moment, and nobody will ever change them.
    /// Measured on 26.11.2026, the diagnostics endpoint thereby permanently hung some 13,000 rows in the context
    /// (CF-23 showed 31,117 tracked rows), i.e. 10 to 30 MB that only a restart released.
    /// </para>
    /// <para>
    /// This method reads the same rows without tracking and does not touch the area's row store:
    /// a call leaves nothing behind. It is there for READERS only — whoever wants to change a row keeps
    /// using <see cref="FindAll"/> or <see cref="FindById"/>, because only there is the instance the one that
    /// gets saved.
    /// </para>
    /// </summary>
    /// <returns>Detached copies of every row.</returns>
    public List<TEntity> ReadOnlySnapshot()
    {
        lock (_db.Gate)
        {
            return _db.Set<TEntity>().AsNoTracking().ToList();
        }
    }

    /// <summary>
    /// ST-48: a projection over the area, without pulling the area.
    /// <para>
    /// WHY THIS METHOD EXISTS: <see cref="FindAll"/> pulls the whole table into the identity map and
    /// keeps it for the lifetime of the shared context. For a count, a set of identifiers
    /// or a mapping nobody needs the row — only the columns that carry the projection. Measured
    /// on 15.12.2026, an upload run thus held 28,217 references and 23,242 verdicts as objects, 72 percent
    /// of all held rows.
    /// </para>
    /// <para>
    /// Reading happens without tracking and without objects: EF translates the selection into a query that delivers only
    /// the requested columns. The result is a list of small values that the caller can
    /// drop again immediately.
    /// </para>
    /// </summary>
    /// <typeparam name="TResult">What the reader really needs.</typeparam>
    /// <param name="selector">The columns of the projection.</param>
    /// <returns>The projection, one row per record.</returns>
    public List<TResult> Project<TResult>(Expression<Func<TEntity, TResult>> selector)
    {
        // LG-07: counted, so a scan can tell database work from everything else.
        long clockWatch = StoreProbe.Start();
        List<TResult> rows;
        lock (_db.Gate)
        {
            rows = _db.Set<TEntity>().AsNoTracking().Select(selector).ToList();
        }

        StoreProbe.ProjectCall(StoreProbe.Stop(clockWatch), rows.Count);
        return rows;
    }

    /// <summary>
    /// ST-48: the same projection, but already filtered in the database.
    /// <para>
    /// WHY THE CONDITION GOES ALONG: the search for the tracks of ONE file previously pulled the whole table
    /// (13,431 rows) and filtered in memory. The filter belongs in the query — then what comes back is
    /// what is needed, and nothing else.
    /// </para>
    /// </summary>
    /// <typeparam name="TResult">What the reader really needs.</typeparam>
    /// <param name="where">The condition, evaluated in the database.</param>
    /// <param name="selector">The columns of the projection.</param>
    /// <returns>The projection, one row per hit.</returns>
    public List<TResult> Project<TResult>(
        Expression<Func<TEntity, bool>> where,
        Expression<Func<TEntity, TResult>> selector)
    {
        // LG-07: counted, so a scan can tell database work from everything else.
        long clockWatch = StoreProbe.Start();
        List<TResult> rows;
        lock (_db.Gate)
        {
            rows = _db.Set<TEntity>().AsNoTracking().Where(where).Select(selector).ToList();
        }

        StoreProbe.ProjectCall(StoreProbe.Stop(clockWatch), rows.Count);
        return rows;
    }

    /// <summary>
    /// ST-49: the hits of a condition, searched in the database.
    /// <para>
    /// WHY THIS METHOD EXISTS: <see cref="Find"/> and <see cref="FindAll"/> go via
    /// <see cref="Rows"/> and pull the WHOLE area into the context. The track search for ONE hash
    /// thus fetched 13,431 rows. Here the database searches, and only the hits come back — tracked,
    /// because the caller usually writes them.
    /// </para>
    /// </summary>
    /// <param name="where">The condition, evaluated in the database.</param>
    /// <returns>The hits.</returns>
    public List<TEntity> FindWhere(Expression<Func<TEntity, bool>> where)
    {
        lock (_db.Gate)
        {
            return _db.Set<TEntity>().Where(where).ToList();
        }
    }

    /// <summary>
    /// ST-49: the first hit of a condition, searched in the database.
    /// </summary>
    /// <param name="where">The condition.</param>
    /// <returns>The hit, or null.</returns>
    public TEntity? FindOneWhere(Expression<Func<TEntity, bool>> where)
    {
        lock (_db.Gate)
        {
            return _db.Set<TEntity>().FirstOrDefault(where);
        }
    }

    /// <summary>
    /// ST-49: the first hit of a condition, without tracking the row.
    /// <para>
    /// WHY THIS METHOD EXISTS: <see cref="FindOneWhere"/> delivers a TRACKED row — right for
    /// the write path, wrong for a reader. Because the context lives as long as the process, every reader
    /// accumulates its rows: measured on 15.12.2026, during the run all four large tables lay in the
    /// context (13,431 tracks, 1,833 sidecars, 1,697 files, 1,695 oshash), although nobody wanted to
    /// write them.
    /// </para>
    /// </summary>
    /// <param name="where">The condition.</param>
    /// <returns>The hit or null, without tracking.</returns>
    public TEntity? FindOneWhereDetached(Expression<Func<TEntity, bool>> where)
    {
        lock (_db.Gate)
        {
            return _db.Set<TEntity>().AsNoTracking().FirstOrDefault(where);
        }
    }

    /// <summary>
    /// ST-49: all hits of a condition, without tracking them.
    /// </summary>
    /// <param name="where">The condition.</param>
    /// <returns>The hits, without tracking.</returns>
    public List<TEntity> FindWhereDetached(Expression<Func<TEntity, bool>> where)
    {
        lock (_db.Gate)
        {
            return _db.Set<TEntity>().AsNoTracking().Where(where).ToList();
        }
    }

    /// <summary>
    /// ST-48: a number, counted in the database.
    /// </summary>
    /// <param name="where">The condition.</param>
    /// <returns>The number of hits.</returns>
    public int CountWhere(Expression<Func<TEntity, bool>> where)
    {
        lock (_db.Gate)
        {
            return _db.Set<TEntity>().AsNoTracking().Count(where);
        }
    }

    /// <summary>
    /// CF-23: the number of rows, without pulling the rows themselves into the context.
    /// </summary>
    /// <returns>The number of rows.</returns>
    public int CountReadOnly()
    {
        lock (_db.Gate)
        {
            return _db.Set<TEntity>().Count();
        }
    }

    /// <summary>Rows matching a predicate, evaluated in memory.</summary>
    /// <param name="predicate">The condition.</param>
    /// <returns>The matching rows.</returns>
    public IEnumerable<TEntity> Find(Expression<Func<TEntity, bool>> predicate)
    {
        var compiled = predicate.Compile();
        long clockWatch = StoreProbe.Start();
        List<TEntity> hit;
        lock (_db.Gate)
        {
            hit = Rows().Where(compiled).ToList();
        }

        // LG-07: an in-memory find over a whole table is the expensive kind — it gets counted.
        StoreProbe.FindCall(StoreProbe.Stop(clockWatch), hit.Count);
        return hit;
    }

    /// <summary>
    /// ST-50: many rows by one condition, read from the database in ONE query.
    /// <para>
    /// WHY: reading the marks of one item cost 26,028 single lookups per scan — 12.3 ms each,
    /// 320 s of the 464 s that the source check took (measured 25.12.2026, LG-07). The index was
    /// already right; the number of calls was not. One query per item turns 14 lookups into one.
    /// </para>
    /// </summary>
    /// <param name="where">The condition, translated by the database.</param>
    /// <returns>The rows.</returns>
    public List<TEntity> LoadWhere(Expression<Func<TEntity, bool>> where)
    {
        long clockWatch = StoreProbe.Start();
        List<TEntity> rows;
        lock (_db.Gate)
        {
            rows = _db.Set<TEntity>().AsNoTracking().Where(where).ToList();
        }

        StoreProbe.ProjectCall(StoreProbe.Stop(clockWatch), rows.Count);
        return rows;
    }

    /// <summary>
    /// ST-50: the rows of ONE subject prefix, as an index RANGE query.
    /// <para>
    /// Deliberately not <c>StartsWith</c>: that becomes <c>LIKE</c>, and SQLite can only use the index
    /// for LIKE when the case-insensitive comparison is switched off — without it every item costs a
    /// full table scan, which is exactly what the measurement showed (26,028 single lookups stayed
    /// 26,028 and 3,754 full scans came on top). A range on the primary key always uses the index.
    /// </para>
    /// </summary>
    /// <param name="start">Inclusive lower bound of the key.</param>
    /// <param name="ende">Exclusive upper bound of the key.</param>
    /// <returns>The rows in that range.</returns>
    public List<TEntity> LoadRange(string start, string endTicks)
    {
        long clockWatch = StoreProbe.Start();
        string table = _db.Model.FindEntityType(typeof(TEntity))?.GetTableName() ?? typeof(TEntity).Name.ToLowerInvariant();
        List<TEntity> rows;
        lock (_db.Gate)
        {
            rows = _db.Set<TEntity>()
                .FromSqlRaw($"SELECT * FROM \"{table}\" WHERE SubjectId >= {{0}} AND SubjectId < {{1}}", start, endTicks)
                .AsNoTracking()
                .ToList();
        }

        StoreProbe.ProjectCall(StoreProbe.Stop(clockWatch), rows.Count);
        return rows;
    }

    /// <summary>One row by its business key, or null.</summary>
    /// <param name="id">Business key.</param>
    /// <returns>The row, or null.</returns>
    public TEntity? FindById(string id)
    {
        // ST-49: where the key is translatable, the database is asked for the ONE row. The
        // old path went via Rows() and thereby pulled the whole table into the context — for one row.
        // The row stays tracked nonetheless: the write path needs the instance that gets saved,
        // and for a tracked query EF returns the instance already tracked.
        // ST-50: two-part keys go over their two columns so the primary-key index answers them.
        var where = WhereById(id);
        if (where != null)
        {
            lock (_db.Gate)
            {
                return _db.Set<TEntity>().FirstOrDefault(where);
            }
        }

        lock (_db.Gate)
        {
            return Rows().FirstOrDefault(r => string.Equals(_keyText(r), id, StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// ST-49: read ONE row without loading the area.
    /// <para>
    /// WHY THIS METHOD EXISTS: <see cref="FindById"/> goes via <see cref="Rows"/> and thereby pulls
    /// the WHOLE table into the context — on the first hit, for a single row. Measured on
    /// 15.12.2026, 28,217 references and 23,242 verdicts stood in memory that way, although the run never
    /// needed them: every look at a mark pulled the area. Here the database is asked for the
    /// key, and what comes back is a detached row.
    /// </para>
    /// <para>
    /// For READERS only. Whoever wants to change the row keeps using <see cref="FindById"/>: only there is
    /// the instance the one that gets saved.
    /// </para>
    /// </summary>
    /// <param name="id">The key.</param>
    /// <returns>The row or null; without a translatable key the old path.</returns>
    public TEntity? FindByIdDetached(string id)
    {
        // ST-50: two-part keys are read through their two columns — the primary-key index answers
        // them, instead of building the concatenated text for every row of the table.
        var where = WhereById(id);
        if (where == null)
        {
            return FindById(id);
        }

        lock (_db.Gate)
        {
            return _db.Set<TEntity>().AsNoTracking().FirstOrDefault(where);
        }
    }

    /// <summary>
    /// LG-03: reads ONE row straight from the file, without the area's row cache.
    /// <para>
    /// Measured on 12.12.2026: the statistics row had stood still since 11.12. 14:31, although a reset at
    /// 20:40 and a run at 03:20 with 19 stored subtitles followed. The reason lay in the reading:
    /// <see cref="Rows"/> loads an area ONCE per context and keeps the instances for a lifetime; whoever
    /// writes the row outside this context (second context, restart, a catch-up run)
    /// keeps seeing the old state here. For the statistics that is the wrong way round:
    /// </para>
    /// <para>
    /// It is written exactly once by EVERY run and read continuously by the page — the page
    /// must never show a copy from yesterday. This method delivers an independent copy from the
    /// file; whoever changes it passes it on to <see cref="Upsert"/>.
    /// </para>
    /// </summary>
    /// <param name="id">Business key of the row.</param>
    /// <returns>A detached copy, or null when the table holds no such row.</returns>
    public TEntity? ReadFresh(string id)
    {
        lock (_db.Gate)
        {
            return _db.Set<TEntity>().AsNoTracking().ToList()
                .FirstOrDefault(r => string.Equals(_keyText(r), id, StringComparison.Ordinal));
        }
    }

    /// <summary>The first row matching a predicate, or null.</summary>
    /// <param name="predicate">The condition.</param>
    /// <returns>The row, or null.</returns>
    public TEntity? FindOne(Expression<Func<TEntity, bool>> predicate)
    {
        var compiled = predicate.Compile();
        lock (_db.Gate)
        {
            return Rows().FirstOrDefault(compiled);
        }
    }

    /// <summary>Whether any row matches.</summary>
    /// <param name="predicate">The condition.</param>
    /// <returns>True when at least one row matches.</returns>
    public bool Exists(Expression<Func<TEntity, bool>> predicate)
    {
        // ST-49: a yes/no question loads no area. `Rows()` pulls the WHOLE table into the
        // context — via `Exists` the content check asked for a text and afterwards held
        // written), then the database without tracking.
        var compiled = predicate.Compile();
        lock (_db.Gate)
        {
            if (_rowCache.Count > 0 && _rowCache.Any(compiled))
            {
                return true;
            }

            return _db.Set<TEntity>().AsNoTracking().Any(predicate);
        }
    }

    /// <summary>Number of rows in the area.</summary>
    /// <returns>The row count.</returns>
    public int Count()
    {
        lock (_db.Gate)
        {
            return Rows().Count;
        }
    }

    /// <summary>Number of rows matching a predicate.</summary>
    /// <param name="predicate">The condition.</param>
    /// <returns>The matching row count.</returns>
    public int Count(Expression<Func<TEntity, bool>> predicate)
    {
        var compiled = predicate.Compile();
        lock (_db.Gate)
        {
            return Rows().Count(compiled);
        }
    }

    /// <summary>Insert or update one row, matched by its business key.</summary>
    /// <param name="entity">The row.</param>
    public void Upsert(TEntity entity)
    {
        lock (_db.Gate)
        {
            UpsertCore(entity);
        }
    }

    private void UpsertCore(TEntity entity)
    {
        var key = _keyText(entity);

        // ST-17: WITHOUT A KEY THERE IS NO ROW — and a write attempt must not
        // poison the store. Entity Framework cannot track a row without a business key; since
        // EF Core 10 it then stays in the Change Tracker as Detached, and EVERY later
        // SaveChanges of this context throws "Unexpected entry.EntityState: Detached". It is therefore
        // not even attached here: warn, do not write. The rule applies to EVERY area
        // and thus to every worker, because it stands in the shared set, not at the caller.
        if (string.IsNullOrEmpty(key))
        {
            _db.Logger?.LogWarning(
                "[Sub Scribe-DB] {Area}: a row without a business key was not written (ST-17)",
                typeof(TEntity).Name);
            return;
        }

        var existing = Rows().FirstOrDefault(r => string.Equals(_keyText(r), key, StringComparison.Ordinal));

        // : a row that was written and forgotten is no longer known to the row store —
        // the database knows it. Without this look, the next run would create an INSERT
        // on an existing key.
        if (existing == null)
        {
            var primary = _db.Model.FindEntityType(typeof(TEntity))?.FindPrimaryKey();
            if (primary != null)
            {
                var values = primary.Properties.Select(p => p.PropertyInfo?.GetValue(entity)).ToArray();
                var fromDb = _db.Find<TEntity>(values);
                if (fromDb != null)
                {
                    _rowCache.Add(fromDb);
                    existing = fromDb;
                }
            }
        }

        if (existing == null)
        {
            // ST-21: the identifier is assigned BEFORE attaching — a row without an identifier is no
            // row, and a pull-langs after attaching would be a second truth about the same row.
            _onNew?.Invoke(entity);

            // Attach FIRST, cache second: a rejected attach that lands in the cache would leave a
            // row behind that no table holds and no key can address.
            _db.Add(entity);
            _rowCache.Add(entity);
        }
        else if (!ReferenceEquals(existing, entity))
        {
            // ST-21: the IDENTIFIER of the existing row survives the write. A caller that
            // builds a fresh instance without an identifier (the normal case) must not clear it —
            // and a caller that carries a different identifier must not overwrite it either, because
            // the primary key is immutable and Entity Framework throws as soon as the change is
            // detected. Copy the existing key into the incoming entity before SetValues so the
            // tracker never sees a key change.
            foreach (var pk in _db.Model.FindEntityType(typeof(TEntity))!.FindPrimaryKey()!.Properties)
            {
                var previous = pk.PropertyInfo?.GetValue(existing) as string;
                if (!string.IsNullOrEmpty(previous))
                {
                    pk.PropertyInfo!.SetValue(entity, previous);
                }
            }

            _db.Entry(existing).CurrentValues.SetValues(entity);

            // Keep the cache pointing at the instance that now holds the new values, so a read
            // straight after the write sees them without a reload from disk.
            var at = _rowCache.IndexOf(existing);
            if (at >= 0 && !ReferenceEquals(entity, existing))
            {
                _rowCache[at] = existing;
            }
        }

        _db.RequestSave();

        // The cache is maintained IN PLACE rather than dropped. Marking it dirty here would make a
        // write cost a full table read, which turns a run's writes into quadratic work: a refresh
        // that writes 3000 embedded rows would re-read the whole area 3000 times. Measured on the
        // 117-row live store the difference is invisible; on a large library it is the difference
        // between one pass and thousands.
    }

    /// <summary>Update one row, matched by its business key. Alias of <see cref="Upsert"/>.</summary>
    /// <param name="entity">The row.</param>
    public void Update(TEntity entity) => Upsert(entity);

    /// <summary>
    /// Update many rows, each matched by its business key.
    /// <para>
    /// The previous engine accepted a list here and callers rely on it — the reset path collects the
    /// rows it cleared and persists exactly those, and the refresh path does the same for sidecar
    /// rows whose forced flag it just stated. Without this overload the batch would have to be
    /// written row by row at each call site, which is how one of them silently stops persisting.
    /// </para>
    /// </summary>
    /// <param name="entities">The rows.</param>
    public void Update(IEnumerable<TEntity> entities)
    {
        lock (_db.Gate)
        {
            // ONE SaveChanges for the batch. UpsertCore saves per row, which turns a reset that
            // clears 3000 markers into 3000 round trips; the batch is what the callers actually mean,
            // and the reset path persists a list precisely so it is a single write.
            var any = false;
            foreach (var e in entities)
            {
                var key = _keyText(e);
                if (string.IsNullOrEmpty(key))
                {
                    // ST-17: see UpsertCore — a keyless row is not a row, and attaching it would
                    // leave a Detached entry that breaks every later write of this context.
                    _db.Logger?.LogWarning(
                        "[Sub Scribe-DB] {Area}: a row without a business key was not written (ST-17)",
                        typeof(TEntity).Name);
                    continue;
                }

                any = true;
                var existing = Rows().FirstOrDefault(r => string.Equals(_keyText(r), key, StringComparison.Ordinal));
                if (existing == null)
                {
                    _db.Add(e);
                    _rowCache.Add(e);
                }
                else if (!ReferenceEquals(existing, e))
                {
                    // ST-21: the primary key of the existing row is immutable; never let SetValues
                    // rewrite it, even if the incoming instance carries a different identifier.
                    foreach (var pk in _db.Model.FindEntityType(typeof(TEntity))!.FindPrimaryKey()!.Properties)
                    {
                        var previous = pk.PropertyInfo?.GetValue(existing) as string;
                        if (!string.IsNullOrEmpty(previous))
                        {
                            pk.PropertyInfo!.SetValue(e, previous);
                        }
                    }

                    _db.Entry(existing).CurrentValues.SetValues(e);
                }

                // When the caller passed the SAME instance the cache handed out, it mutated that
                // tracked instance in place and there is nothing to copy — the change is visible to
                // Entity Framework's change tracker, and SaveChanges is what persists it. Skipping
                // the save in that case is exactly the CF-05 defect: the reset reported success
                // while the rows kept their markers, because the marked list was never written.
            }

            if (any)
            {
                _db.RequestSave();
            }
        }
    }

    /// <summary>Insert many rows in one transaction, for the import path.</summary>
    /// <param name="entities">The rows.</param>
    public void InsertBulk(IEnumerable<TEntity> entities)
    {
        lock (_db.Gate)
        {
            foreach (var e in entities)
            {
                // ST-17: a keyless row is not a row — see UpsertCore.
                if (string.IsNullOrEmpty(_keyText(e)))
                {
                    _db.Logger?.LogWarning(
                        "[Sub Scribe-DB] {Area}: a row without a business key was not written (ST-17)",
                        typeof(TEntity).Name);
                    continue;
                }

                _db.Add(e);
                _rowCache.Add(e);
            }

            _db.RequestSave();
        }
    }

    /// <summary>
    /// ST-21: removes exactly the passed row. Needed because the track and sidecar areas are addressed via their
    /// ADDRESS (hash, position or content), but the row that has to be deleted is the one the
    /// caller holds — its identifier is not the address.
    /// </summary>
    /// <param name="entity">The row to remove.</param>
    /// <returns>True when the row was in the area.</returns>
    public bool Remove(TEntity entity)
    {
        lock (_db.Gate)
        {
            var existing = Rows().FirstOrDefault(r => ReferenceEquals(r, entity))
                           ?? Rows().FirstOrDefault(r => string.Equals(_keyText(r), _keyText(entity), StringComparison.Ordinal));
            if (existing == null)
            {
                return false;
            }

            _db.Remove(existing);
            _db.RequestSave();
            _rowCache.Remove(existing);
            return true;
        }
    }

    /// <summary>Delete the row with this business key.</summary>
    /// <param name="id">Business key.</param>
    /// <returns>True when a row was deleted.</returns>
    public bool Delete(string id)
    {
        lock (_db.Gate)
        {
            var existing = Rows().FirstOrDefault(r => string.Equals(_keyText(r), id, StringComparison.Ordinal));
            if (existing == null)
            {
                return false;
            }

            _db.Remove(existing);
            _db.RequestSave();
            _rowCache.Remove(existing);
            return true;
        }
    }

    /// <summary>Delete every row matching a predicate.</summary>
    /// <param name="predicate">The condition.</param>
    /// <returns>The number of rows deleted.</returns>
    public int DeleteMany(Expression<Func<TEntity, bool>> predicate)
    {
        var compiled = predicate.Compile();
        lock (_db.Gate)
        {
            // ST-44 (finding 23.11.2026, 19:46): whoever registers the same row for deletion twice in the same context
            // has their second DELETE hit 0 rows — and EF throws a
            // DbUpdateConcurrencyException for that, which aborted the whole cleanup run (PruneOrphanedPacks →
            // ForgetSubject, four delete calls in a row). Rows already marked as deleted
            // are therefore not registered again here: "already gone" is the goal, not an error.
            var doomed = Rows()
                .Where(compiled)
                .Where(e => _db.Entry(e).State != EntityState.Deleted)
                .ToList();
            if (doomed.Count == 0)
            {
                return 0;
            }

            _db.RemoveRange(doomed);
            _db.RequestSave();
            foreach (var d in doomed)
            {
                _rowCache.Remove(d);
            }

            return doomed.Count;
        }
    }

    /// <summary>Delete every row of the area.</summary>
    public void DeleteAll()
    {
        lock (_db.Gate)
        {
            _db.RemoveRange(Rows().ToList());
            _db.RequestSave();
            _rowCache.Clear();
        }
    }

    private List<TEntity> Rows()
    {
        if (_dirty)
        {
            // TRACKED, deliberately — the identity map IS the write path here. An entity handed out
            // by FindById and then mutated by its caller is the instance SaveChanges will write, and
            // a second read returns that same instance rather than a detached copy that would be
            // re-attached and throw. These areas are small by construction (117 rows measured), so
            // holding them for the context's lifetime is the cheap side of the trade.
            // LG-07: a full load is the one thing a scan must not do per item — it gets counted.
            long clockWatch = StoreProbe.Start();
            _rowCache = _db.Set<TEntity>().ToList();
            StoreProbe.RowLoad(StoreProbe.Stop(clockWatch), _rowCache.Count);
            _dirty = false;
        }

        return _rowCache;
    }

    /// <summary>
    /// QA-05: releases the cached row list and lets it reload on the next access.
    /// <para>
    /// The list is deliberately an identity map (see <c>Rows</c>): the write path presupposes
    /// that the row a caller holds is the SAME instance that the context tracks. Keeping it
    /// across the whole plugin lifetime, however, costs the full table content in memory
    /// — measured on 15.12.2026: 46,862 rows. At the end of a run nobody holds a row any more, so it may
    /// go; the next run reads it anew once and tracks it again.
    /// </para>
    /// </summary>
    internal void ForgetCache()
    {
        lock (_db.Gate)
        {
            _rowCache.Clear();
            _dirty = true;
        }
    }

    private List<TEntity> _rowCache = new();
}
