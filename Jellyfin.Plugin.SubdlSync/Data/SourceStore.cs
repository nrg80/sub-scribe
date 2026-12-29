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
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Data;

/// <summary>
/// F-M667: the four kinds for which there is a verdict per source.
/// <para>
/// Since schema 23 (F-M672) the kind is no longer a FIELD but a property of the SUBJECT: which
/// table carries the id says the level. The constants stay because reports ("how many verdicts
/// per kind and source") and checks name them — they are computed from the subject.
/// </para>
/// <para>
/// F-M673: <see cref="TrackHi"/> stays a KIND of its own and not merely a flag. A verdict about the
/// normal track says nothing about the HI track, and the display should be able to tell the two apart —
/// the track row carries the variant, the kind says what follows from it.
/// </para>
/// </summary>
public static class MarkKind
{
    /// <summary>Spur, normale Fassung.</summary>
    public const string Track = "track";

    /// <summary>Spur, hearing-impaired / SDH.</summary>
    public const string TrackHi = "track-hi";

    /// <summary>The file is closed for this source (closure stamp per source, F-M557).</summary>
    public const string File = "file";

    /// <summary>The season pack of this source (F-M390/F-M642).</summary>
    public const string Pack = "pack";

    /// <summary>All four kinds in the order in which they are reported.</summary>
    public static readonly string[] All = { Track, TrackHi, File, Pack };

    /// <summary>The kind of a track from its HI flag.</summary>
    /// <param name="hearingImpaired">True for the SDH variant.</param>
    /// <returns><see cref="TrackHi"/> or <see cref="Track"/>.</returns>
    public static string ForTrack(bool hearingImpaired) => hearingImpaired ? TrackHi : Track;
}

/// <summary>
/// F-M667/F-M672: access to the source tables <c>upload</c>, <c>reference</c> and
/// <c>badapple</c> — the subject resolution, the read facade and the ONLY write paths.
/// <para>
/// ONE TRUTH, NO FALLBACK: since schema 23 there is no mark matrix and no broad
/// source column any more. A verdict sits in <c>upload</c>, a foreign id in <c>reference</c>,
/// a bad download in <c>badapple</c> — and nowhere else. If the row is missing, the source is
/// open; that is the answer, not a fallback.
/// </para>
/// <para>
/// THE SUBJECT IS ITS OWN ID: a row names <c>PackId</c>, <c>FileId</c> or
/// <c>TrackId</c> — never a hash and never a position. The pipeline's callers continue
/// to work with (media hash, position) respectively (series, season, language, variant), because those are
/// their addresses; the resolution into the id stands ONCE here (<see cref="SubjectAt"/>,
/// <see cref="SubjectsOf"/>, <see cref="PackSubject"/>), so that a reader and a writer do not
/// mean different rows.
/// </para>
/// <para>
/// A SIDECAR SHARES ITS MARK WITH ITS LIKE: up to schema 22 the fixed position −1 stood
/// in the key, so two sidecars of the same language had ONE mark. That stays — both
/// sidecars of the language are substantively the same case for the source — and therefore a
/// verdict about "the sidecar of this language" writes to EVERY sidecar of that pair and reads across all.
/// </para>
/// </summary>
public static class SourceStore
{
    /// <summary>Source name, as <see cref="PackEntity.SubdlSource"/> also carries it.</summary>
    public const string Subdl = "subdl";

    /// <summary>Source name, as <see cref="PackEntity.TvSubtitlesSource"/> also carries it.</summary>
    public const string TvSubtitles = "tvsubtitles";

    /// <summary>The third source. The same value as <c>Api.Endpoints.Provenance.MovieSubtitles</c> — the store layer names it itself so that it does not depend on the API layer.</summary>
    public const string MovieSubtitles = "moviesubtitles";

    /// <summary>
    /// The fourth source (opensubtitles.com). The same value as
    /// <c>Api.Endpoints.Provenance.OpenSubtitles</c> and <c>Sources.Os.OsEngine.SourceKey</c>.
    /// <para>
    /// It does NOT stand in <see cref="Sources"/>: the three entries there are the columns/rows of the
    /// old matrix migration (every source has exactly one legacy column), and the fourth has none. A
    /// fourth row in that list would make the migration read a fourth legacy stock that never
    /// existed. Its mark is written and read all the same — via the name from
    /// <c>ContentHashRegistry.Quelle</c>.
    /// </para>
    /// </summary>
    public const string OpenSubtitles = "os";

    /// <summary>
    /// The fifth source (subsource.net). The same value as <c>Api.Endpoints.Provenance.SubsSource</c>
    /// and <c>Sources.Subsource.SubsourceEngine.SourceKey</c>.
    /// <para>
    /// It too has no legacy column of the matrix migration and therefore does NOT stand in
    /// <see cref="Sources"/> — only in <see cref="MarkSources"/>, because like the others it carries a
    /// fetch mark.
    /// </para>
    /// </summary>
    public const string Subsource = "subsource";

    /// <summary>
    /// The sixth source (subf2m.co). The same value as <c>Sources.Subf2m.Subf2mEngine.SourceKey</c>.
    /// <para>
    /// Like the fifth it has no legacy column of the matrix migration and therefore does NOT stand in
    /// <see cref="Sources"/> — only in <see cref="MarkSources"/>, because it carries a fetch mark.
    /// Without this entry <c>SourceNameOf</c> would fall back to SubDL and the mark would land in its
    /// row (the F-M827 trap).
    /// </para>
    /// </summary>
    public const string Subf2m = "subf2m";

    /// <summary>
    /// The seventh source (wyzie.io). The same value as <c>Sources.Wyzie.WyzieEngine.SourceKey</c>.
    /// <para>
    /// Like the fifth and the sixth it has no legacy column of the matrix migration and therefore does
    /// NOT stand in <see cref="Sources"/> — only in <see cref="MarkSources"/>, because it carries a fetch
    /// mark. Without this entry <c>SourceNameOf</c> would fall back to SubDL and the mark would land in
    /// its row (the F-M827 trap).
    /// </para>
    /// </summary>
    public const string Wyzie = "wyzie";

    /// <summary>
    /// The eighth source (yts-subs.com). The same value as <c>Sources.Yts.YtsEngine.SourceKey</c>.
    /// <para>
    /// Like the fifth to seventh it has no legacy column of the matrix migration and therefore does
    /// NOT stand in <see cref="Sources"/> — only in <see cref="MarkSources"/>, because it carries a
    /// fetch mark. Without this entry <c>SourceNameOf</c> would fall back to SubDL and the mark would
    /// land in its row (the F-M827 trap).
    /// </para>
    /// </summary>
    public const string Yts = "yts";

    /// <summary>
    /// F-M1126: the ninth source (addic7ed.com). The same value as
    /// <c>Sources.Addic7ed.Addic7edEngine.SourceKey</c>.
    /// <para>
    /// Like the fifth to eighth it has no legacy column of the matrix migration and therefore does NOT
    /// stand in <see cref="Sources"/> — only in <see cref="MarkSources"/>, because it carries a fetch
    /// mark. Without this entry <c>SourceNameOf</c> would fall back to SubDL and the mark would land in
    /// its row (the F-M827 trap).
    /// </para>
    /// </summary>
    public const string Addic7ed = "addic7ed";

    /// <summary>All three sources in the order in which they are reported.</summary>
    public static readonly string[] Sources = { Subdl, TvSubtitles, MovieSubtitles };

    /// <summary>
    /// All sources that can carry a MARK — the three of the migration and the fourth. Separate from
    /// <see cref="Sources"/> because that list names the legacy columns of the matrix migration and the
    /// fourth source has none. Read sites that mean "any source" (any closed
    /// mark, most recent closure) take THIS list.
    /// </summary>
    public static readonly string[] MarkSources =
    {
        Subdl, TvSubtitles, MovieSubtitles, OpenSubtitles, Subsource, Subf2m, Wyzie, Yts, Addic7ed,
    };

    /// <summary>
    /// The fixed position value of a SIDECAR (−1). A sidecar is a file next to the video,
    /// not a track INSIDE the video — it has no ffmpeg position. It is not an id and stands in no
    /// table; it is the address under which the callers address a sidecar.
    /// </summary>
    public const int SidecarPosition = -1;

    /// <summary>
    /// The position under which a candidate carries its address: the video track position of an
    /// embedded track, <see cref="SidecarPosition"/> for a sidecar.
    /// </summary>
    /// <param name="isLoose">True for a sidecar file.</param>
    /// <param name="subPos">Embedded stream position (ignored for a sidecar).</param>
    /// <returns>The position that belongs in the address.</returns>
    public static int PositionOf(bool isLoose, int subPos) => isLoose ? SidecarPosition : subPos;

    /// <summary>
    /// Creates the three tables if they are missing. The harmless way for a file that was opened
    /// without migration (explicit file) or whose upgrade was aborted.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="logger">Optional logger.</param>
    public static void EnsureTables(ScribeSqliteContext db, ILogger? logger = null)
    {
        try
        {
            db.Database.ExecuteSqlRaw(ScribeDbContext.UploadTableDdl);
            db.Database.ExecuteSqlRaw(ScribeDbContext.ReferenceTableDdl);
            db.Database.ExecuteSqlRaw(ScribeDbContext.BadAppleTableDdl);
            foreach (string index in ScribeDbContext.SourceTableIndexDdl)
            {
                db.Database.ExecuteSqlRaw(index);
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning("[Sub Scribe] could not create the source tables (continuing): {Msg}", ex.Message);
        }
    }

    /// <summary>
    /// F-M450/F-M672: bring the report fields up to date on <c>badapple</c>. A file from schema 20/21 carries them
    /// already (there the table was called <c>rejected_candidates</c>); the step is additive and repeatable
    /// any number of times, so that a hand-built file does not fail on a missing column.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="logger">Optional logger.</param>
    public static void EnsureBadAppleColumns(ScribeSqliteContext db, ILogger? logger = null)
    {
        var vorhanden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = db.Database.GetDbConnection().CreateCommand())
        {
            if (cmd!.Connection!.State != System.Data.ConnectionState.Open)
            {
                cmd.Connection.Open();
            }

            cmd.CommandText = "PRAGMA table_info(badapple);";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                vorhanden.Add(reader.GetString(1));
            }
        }

        foreach (var (name, ddl) in new[]
                 {
                     ("Finding", "ALTER TABLE badapple ADD COLUMN Finding TEXT NOT NULL DEFAULT '';"),
                     ("NId", "ALTER TABLE badapple ADD COLUMN NId TEXT NOT NULL DEFAULT '';"),
                     ("ReleaseName", "ALTER TABLE badapple ADD COLUMN ReleaseName TEXT NOT NULL DEFAULT '';"),
                     // F-M929: the measured media file. It comes in additively like the report fields — no
                     // marker jump, one PRAGMA per start.
                     ("MediaFile", "ALTER TABLE badapple ADD COLUMN MediaFile TEXT NOT NULL DEFAULT '';"),
                     ("ReportState", "ALTER TABLE badapple ADD COLUMN ReportState TEXT NOT NULL DEFAULT 'open';"),
                 })
        {
            if (vorhanden.Count > 0 && !vorhanden.Contains(name))
            {
                db.Database.ExecuteSqlRaw(ddl);
                logger?.LogInformation("[Sub Scribe] data file: column {Column} added to badapple.", name);
            }
        }
    }

    // ------------------------------------------------------------------ Subject resolution

    /// <summary>The file for a media hash — the hash is the address under which it is kept.</summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="mediaHash">Media hash, or null.</param>
    /// <returns>The row, or null.</returns>
    public static FileEntity? FileByHash(ScribeDbContext db, string? mediaHash)
        => db == null || string.IsNullOrWhiteSpace(mediaHash) ? null : db.Files.FindById(mediaHash);

    /// <summary>The id of the file this hash belongs to.</summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="mediaHash">Media hash, or null.</param>
    /// <returns>The FileId, or null when the file is unknown.</returns>
    public static string? FileIdOf(ScribeDbContext db, string? mediaHash)
        => FileByHash(db, mediaHash)?.FileId;

    /// <summary>
    /// The subject at ONE address: the track with this container position, or — for
    /// <see cref="SidecarPosition"/> — every sidecar of the file. A sidecar pair has several
    /// subjects (see the class description); the first is returned as the named one.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="mediaHash">Media hash of the file.</param>
    /// <param name="subPos">Stream position, or <see cref="SidecarPosition"/>.</param>
    /// <returns>The subject id, or null.</returns>
    public static string? SubjectAt(ScribeDbContext db, string? mediaHash, int subPos)
    {
        var subjects = SubjectsAt(db, mediaHash, subPos);
        return subjects.Count == 0 ? null : subjects[0];
    }

    /// <summary>All subjects at one address (more than one only for a sidecar pair).</summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="mediaHash">Media hash of the file.</param>
    /// <param name="subPos">Stream position, or <see cref="SidecarPosition"/>.</param>
    /// <returns>The subject ids, never null.</returns>
    public static List<string> SubjectsAt(ScribeDbContext db, string? mediaHash, int subPos)
    {
        var datei = FileByHash(db, mediaHash);
        if (datei == null)
        {
            return new List<string>();
        }

        if (subPos == SidecarPosition)
        {
            // F-M1051: FileId is derived from the TrackId and not a column — the prefix is the query.
            return db.Sidecars.Project(s => s.TrackId.StartsWith(datei.FileId), s => s.TrackId);
        }

        return db.Tracks.Project(t => t.TrackId.StartsWith(datei.FileId) && t.SubPos == subPos, t => t.TrackId);
    }

    /// <summary>F-M676: the first sidecar of a file — the fixed position is its address.</summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="mediaHash">Media hash of the host file.</param>
    /// <returns>The sidecar id, or null.</returns>
    public static string? TrackAtSidecar(ScribeDbContext db, string? mediaHash)
    {
        var subjects = SubjectsAt(db, mediaHash, SidecarPosition);
        return subjects.Count == 0 ? null : subjects[0];
    }

    /// <summary>
    /// The subjects of a PAIR (file, language, variant) — the address of callers that have no
    /// position in hand. Embedded tracks and sidecars are two areas; which ones are meant
    /// is said by <paramref name="loose"/>.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="mediaHash">Media hash of the file.</param>
    /// <param name="language">Language of the tracks.</param>
    /// <param name="hearingImpaired">HI variant.</param>
    /// <param name="loose">True for sidecars.</param>
    /// <returns>The subject ids, never null.</returns>
    public static List<string> SubjectsOf(
        ScribeDbContext db, string? mediaHash, string? language, bool hearingImpaired, bool loose)
    {
        var datei = FileByHash(db, mediaHash);
        if (datei == null)
        {
            return new List<string>();
        }

        // F-M1064: file and variant are searched by the database, the language form is compared in memory on
        // the few hits. Before, every call fetched the WHOLE table as tracked objects
        // (13,431 tracks, 1,833 sidecars) — during the run the context accumulated them to 28,000 rows.
        // FileId is not a column but derived from the TrackId; the prefix IS the query.
        string gesucht = Normalise(language);
        if (loose)
        {
            return db.Sidecars
                .Project(
                    s => s.TrackId.StartsWith(datei.FileId) && (s.HearingImpaired ?? false) == hearingImpaired,
                    s => new { s.TrackId, s.Language })
                .Where(s => string.Equals(Normalise(s.Language), gesucht, StringComparison.Ordinal))
                .Select(s => s.TrackId)
                .ToList();
        }

        return db.Tracks
            .Project(
                t => t.TrackId.StartsWith(datei.FileId) && (t.HearingImpaired ?? false) == hearingImpaired,
                t => new { t.TrackId, t.Language })
            .Where(t => string.Equals(Normalise(t.Language), gesucht, StringComparison.Ordinal))
            .Select(t => t.TrackId)
            .ToList();
    }

    /// <summary>
    /// The pack a TRACK belongs to — via (series, season, language, variant), not via the
    /// file. A pack maintains ONE language and ONE variant; the track decides which container
    /// of its season is meant.
    /// <para>
    /// With several hits a fixed order decides (source, id), so that two runs
    /// deliver the same result — the same rule the migration already had.
    /// </para>
    /// </summary>
    /// <param name="file">The track's file, or null.</param>
    /// <param name="language">The track's language.</param>
    /// <param name="hearingImpaired">The track's HI flag.</param>
    /// <param name="packs">The candidate packs (defaults to the store's rows).</param>
    /// <returns>The pack's id, or null when no container covers this pair.</returns>
    public static string? PackForTrack(
        FileEntity? file, string? language, bool hearingImpaired, IEnumerable<PackEntity>? packs = null)
    {
        if (file == null || string.IsNullOrWhiteSpace(file.ImdbId) || file.Season is not > 0)
        {
            return null;
        }

        string gesucht = Normalise(language);
        return (packs ?? Array.Empty<PackEntity>())
            .Where(p => string.Equals(p.ImdbId, file.ImdbId, StringComparison.Ordinal)
                        && p.Season == file.Season
                        && string.Equals(Normalise(p.Language), gesucht, StringComparison.Ordinal)
                        && (p.HearingImpaired ?? false) == hearingImpaired)
            .Where(p => file.Episode == null || Carries(p.Episodes, file.Episode.Value))
            .OrderBy(p => string.IsNullOrWhiteSpace(p.Source) ? PackEntity.SubdlSource : p.Source, StringComparer.Ordinal)
            .ThenBy(p => p.PackId, StringComparer.Ordinal)
            .Select(p => p.PackId)
            .FirstOrDefault();
    }

    /// <summary>True when the container's episode list names this episode (empty list: the whole season).</summary>
    /// <param name="episodes">Comma separated episode numbers.</param>
    /// <param name="episode">The episode.</param>
    /// <returns>True when the pack carries it.</returns>
    public static bool Carries(string? episodes, int episode)
    {
        if (string.IsNullOrWhiteSpace(episodes))
        {
            // A pack without an episode list is the older form: it applies to the whole season.
            return true;
        }

        foreach (string teil in episodes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(teil, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int n)
                && n == episode)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// F-M677: the TRACKS of a container — its array, read row by row. Only embedded tracks:
    /// no packs are built from sidecars, there would be no membership for one.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="packId">The id of the container (<c>[xxxx]</c>).</param>
    /// <returns>The member track ids.</returns>
    public static List<string> TracksOfPack(ScribeDbContext db, string? packId)
        => db == null || string.IsNullOrWhiteSpace(packId)
            ? new List<string>()
            : db.PackTracks.FindAll()
                .Where(m => string.Equals(m.PackId, packId, StringComparison.Ordinal))
                .Select(m => m.TrackId)
                .ToList();

    /// <summary>
    /// F-M677: the files of a container — via the <c>FileId</c> of its tracks, without a separate
    /// mapping table. Exactly what the operator calls "members of a pack are to be found via distinct FileId".
    /// zu finden" nennt.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="packId">The id of the container.</param>
    /// <returns>The distinct file ids of its members.</returns>
    public static List<string> FilesOfPack(ScribeDbContext db, string? packId)
    {
        var dateien = new HashSet<string>(StringComparer.Ordinal);
        var spuren = db?.Tracks.FindAll().ToList() ?? new List<TrackEntity>();
        foreach (string trackId in TracksOfPack(db, packId))
        {
            var spur = spuren.FirstOrDefault(t => string.Equals(t.TrackId, trackId, StringComparison.Ordinal));
            if (spur != null && !string.IsNullOrEmpty(spur.FileId))
            {
                dateien.Add(spur.FileId);
            }
        }

        return dateien.ToList();
    }

    /// <summary>F-M677: the container this track is a member of — or null.</summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="trackId">The id of the track.</param>
    /// <returns>The pack id, or null.</returns>
    public static string? PackOfTrack(ScribeDbContext db, string? trackId)
        => db == null || string.IsNullOrWhiteSpace(trackId)
            ? null
            : db.PackTracks.FindAll()
                .FirstOrDefault(m => string.Equals(m.TrackId, trackId, StringComparison.Ordinal))?.PackId;

    /// <summary>
    /// F-M677: enter a track as a member of a container. A row that already exists stays —
    /// a membership is not a history.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="packId">The id of the container.</param>
    /// <param name="trackId">The id of the track.</param>
    public static void AddMember(ScribeDbContext db, string? packId, string? trackId)
    {
        if (db == null || string.IsNullOrWhiteSpace(packId) || string.IsNullOrWhiteSpace(trackId))
        {
            return;
        }

        db.PackTracks.Upsert(new PackTrackEntity { PackId = packId!, TrackId = trackId! });
    }

    /// <summary>The id of the PACK for (series, season, language, variant, source) — or null.</summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season.</param>
    /// <param name="language">Language of the pack.</param>
    /// <param name="hearingImpaired">HI variant of the pack.</param>
    /// <param name="source">Source that carries the pack.</param>
    /// <returns>The PackId, or null.</returns>
    public static string? PackSubject(
        ScribeDbContext db, string? imdbId, int season, string? language, bool hearingImpaired, string source)
    {
        if (db == null || string.IsNullOrWhiteSpace(imdbId) || season < 1 || string.IsNullOrWhiteSpace(language))
        {
            return null;
        }

        string key = ScribeDbContext.PackKey(imdbId!, season, language!, hearingImpaired, source);
        return db.Packs.FindById(key)?.PackId;
    }

    /// <summary>The id of the FILE for a Jellyfin item id — the address of the download path.</summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <returns>The FileId, or null.</returns>
    public static string? FileSubjectOfItem(ScribeDbContext db, string? itemId)
        => db == null || string.IsNullOrWhiteSpace(itemId)
            ? null
            : db.Files.FindOne(f => string.Equals(f.JellyfinItemId, itemId, StringComparison.Ordinal))?.FileId;

    /// <summary>
    /// F-M929: the media file for a Jellyfin item id — the name a report has to state.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <returns>The file name, or an empty string.</returns>
    public static string MediaFileNameOfItem(ScribeDbContext db, string? itemId)
    {
        if (db == null || string.IsNullOrWhiteSpace(itemId))
        {
            return string.Empty;
        }

        var datei = db.Files.FindOne(f => string.Equals(f.JellyfinItemId, itemId, StringComparison.Ordinal));
        if (datei == null)
        {
            return string.Empty;
        }

        string name = (datei.FileName ?? string.Empty).Trim();
        return name.Length > 0 ? name : System.IO.Path.GetFileName(datei.Path ?? string.Empty);
    }

    /// <summary>Normalises a language statement the way the store compares it (ISO 639-2, upper case).</summary>
    /// <param name="language">Any language code.</param>
    /// <returns>The normalised code, empty for null/blank.</returns>
    public static string Normalise(string? language)
        => Language.LanguageMapper.Canonical(language) ?? (language ?? string.Empty).Trim().ToUpperInvariant();

    // ------------------------------------------------------------------ Lesen

    /// <summary>The row of a mark, or null. <paramref name="subjectId"/> is the id of its own.</summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="subjectId">Subject id (FileId, TrackId or PackId).</param>
    /// <param name="source">The source.</param>
    /// <returns>The merged mark.</returns>
    public static Mark MarkOf(ScribeDbContext db, string? subjectId, string source)
    {
        if (db == null || string.IsNullOrWhiteSpace(subjectId))
        {
            return Mark.Empty(source, MarkKind.Track);
        }

        // F-M1173: while an item's marks are loaded, the answer comes from that one load.
        // Measured 25.12.2026 (F-M1172): 26,028 single lookups per scan, 12.3 ms each — 320 of the
        // 464 seconds of the source check. The index was right, the CALL COUNT was not.
        string schluessel = subjectId + "|" + source;

        // F-M1183: steht der scan-weite Index, antwortet er — ohne Abfrage, ohne Item-Fenster.
        var weit = _scanMarks;
        if (weit != null)
        {
            StoreProbe.MarkHit();
            return weit.TryGetValue(schluessel, out var ausScan) ? ausScan : Mark.Empty(source, MarkKind.Track);
        }

        var lager = _itemMarks;
        if (lager != null && GehoertZumFenster(subjectId))
        {
            if (lager.TryGetValue(schluessel, out var bekannt))
            {
                StoreProbe.MarkHit();
                return bekannt;
            }

            StoreProbe.MarkHit();
            return Mark.Empty(source, MarkKind.Track);
        }

        // F-M1172: the mark read is counted (count and time), because the scan cannot say
        // how much of its "sources" phase is marks until somebody counts them.
        long uhr = StoreProbe.Start();

        // F-M1052: reading a mark does not mean loading the area.
        var upload = db.Uploads.FindByIdDetached(schluessel);
        var reference = db.References.FindByIdDetached(schluessel);
        StoreProbe.MarkRead(StoreProbe.Stop(uhr));
        return Merge(upload, reference, source);
    }

    /// <summary>
    /// F-M1173: loads every mark of ONE item (all its subject keys, all sources) with one query per
    /// source table, and answers the following <see cref="MarkOf"/> calls from it.
    /// <para>
    /// The window is one item: marks are read there, never written, so nothing can go stale. The
    /// prefix is the media hash — every subject key of a file starts with it.
    /// </para>
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="mediaHash">The media hash of the item, or null to leave the cache off.</param>
    /// <returns>How many marks were loaded.</returns>
    public static int BeginItemMarks(ScribeDbContext db, string? mediaHash)
    {
        EndItemMarks();
        if (_scanMarks != null)
        {
            // F-M1183: der scan-weite Index steht schon — das Fenster je Datei wäre Doppelarbeit.
            return 0;
        }

        if (db == null || string.IsNullOrEmpty(mediaHash))
        {
            return 0;
        }

        // Drei Praefixe gehoeren zu EINEM Titel, weil es drei Arten von Gegenstandsschluessel gibt:
        // h:<hash>| für den Anker, e:<imdb>| für die Folge (gilt fuer alle Folgen einer Serie) und
        // #<fileid> für Spur und Sidecar. Der erste Versuch lud nur den Hash-Praefix und traf keinen
        // einzigen Schluessel — gemessen 25.12.2026: 26.028 Markenlesungen blieben 26.028.
        var datei = FileByHash(db, mediaHash);
        var praefixe = new List<string> { "h:" + mediaHash.ToLowerInvariant() + "|" };
        if (datei != null)
        {
            if (!string.IsNullOrEmpty(datei.FileId))
            {
                praefixe.Add(datei.FileId);
            }

            if (!string.IsNullOrEmpty(datei.ImdbId))
            {
                praefixe.Add("e:" + datei.ImdbId + "|");
            }
        }

        var uploads = new List<UploadEntity>();
        var referenzen = new List<ReferenceEntity>();
        foreach (var praefix in praefixe)
        {
            // Obergrenze ist das Zeichen U+FFFF: alle unsere Schluessel sind ASCII, also liegt
            // jeder Nachfolger eines Praefixes darunter. So bleibt es eine Index-Range.
            string ende = praefix + "\uffff";
            uploads.AddRange(db.Uploads.LoadRange(praefix, ende));
            referenzen.AddRange(db.References.LoadRange(praefix, ende));
        }

        var lager = new Dictionary<string, Mark>(StringComparer.Ordinal);
        foreach (var u in uploads)
        {
            lager[u.SubjectId + "|" + u.Source] = Merge(u, null, u.Source);
        }

        foreach (var r in referenzen)
        {
            string k = r.SubjectId + "|" + r.Source;
            lager.TryGetValue(k, out var bestehend);
            var nurReferenz = Merge(null, r, r.Source);

            // F-M1173: eine Referenz ohne Beleg ist der Normalfall (nur ein Fund, keine Abgabe).
            // Der Zugriff auf das fehlende Beleg-Objekt hat den ersten Lauf abgebrochen —
            // gemessen 25.12.2026: "Library scan failed: Object reference not set to an instance of an object"
            // nach zehn Sekunden.
            lager[k] = bestehend == null
                ? nurReferenz
                : nurReferenz with
                {
                    ClosedAt = bestehend.ClosedAt,
                    Fingerprint = bestehend.Fingerprint,
                    MtimeUnix = bestehend.MtimeUnix,
                    RefusalReason = bestehend.RefusalReason,
                    RefusedAt = bestehend.RefusedAt,
                    RefusalSignature = bestehend.RefusalSignature,
                };
        }

        _itemPrefixes = praefixe;
        _itemMarks = lager;
        return lager.Count;
    }

    /// <summary>F-M1173: does this subject key belong to the loaded item?</summary>
    /// <param name="subjectId">The subject key.</param>
    /// <returns>True when one of the loaded prefixes carries it.</returns>
    private static bool GehoertZumFenster(string subjectId)
    {
        var praefixe = _itemPrefixes;
        if (praefixe == null)
        {
            return false;
        }

        foreach (var praefix in praefixe)
        {
            if (subjectId.StartsWith(praefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>F-M1173: closes the window opened by <see cref="BeginItemMarks"/>.</summary>
    public static void EndItemMarks()
    {
        _itemPrefixes = null;
        _itemMarks = null;
    }

    /// <summary>
    /// F-M1183 (Betreiber 26.12.2026: "You build an index to speed things up"): lädt die Marken
    /// EINMAL für den ganzen Scan statt je Datei.
    /// <para>
    /// Gemessen am 26.12.2026 dauerte eine Upload-Seeding-Runde 236–272 s bei 2.947 Dateien — unabhängig
    /// davon, ob 8 oder 211 Einträge warteten: 1,4 s Aufzählen, 83–91 s Beobachten, 129–134 s
    /// Quellenprüfung, 33 s Ordner. Die Quellenprüfung las die Marken je Datei (drei Präfix-Bereiche
    /// aus zwei Tabellen), also rund 11.000 Abfragen für einen Lauf.
    /// </para>
    /// <para>
    /// Das Fenster aus F-M1173 war der richtige Gedanke, aber nur EINE Datei breit. Hier wird es der
    /// ganze Lauf: beide Tabellen werden in je einer Bereichsabfrage gelesen und im Speicher
    /// beantwortet. Die Antworten sind dieselben — Marken werden im Seeding nicht geschrieben.
    /// </para>
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <returns>How many marks were loaded.</returns>
    public static int BeginScanMarks(ScribeDbContext db)
    {
        EndScanMarks();
        if (db == null)
        {
            return 0;
        }

        // Obergrenze U+FFFF: alle Schlüssel sind ASCII, damit deckt die Range die ganze Tabelle ab
        // und bleibt ein Index-Scan.
        var uploads = db.Uploads.LoadRange(string.Empty, "\uffff");
        var referenzen = db.References.LoadRange(string.Empty, "\uffff");

        var lager = new Dictionary<string, Mark>(StringComparer.Ordinal);
        foreach (var u in uploads)
        {
            lager[u.SubjectId + "|" + u.Source] = Merge(u, null, u.Source);
        }

        foreach (var r in referenzen)
        {
            string k = r.SubjectId + "|" + r.Source;
            lager.TryGetValue(k, out var bestehend);
            var nurReferenz = Merge(null, r, r.Source);
            lager[k] = bestehend == null
                ? nurReferenz
                : nurReferenz with
                {
                    ClosedAt = bestehend.ClosedAt,
                    Fingerprint = bestehend.Fingerprint,
                    MtimeUnix = bestehend.MtimeUnix,
                    RefusalReason = bestehend.RefusalReason,
                    RefusedAt = bestehend.RefusedAt,
                    RefusalSignature = bestehend.RefusalSignature,
                };
        }

        _scanMarks = lager;
        return lager.Count;
    }

    /// <summary>F-M1183: closes the scan-wide index.</summary>
    public static void EndScanMarks()
    {
        _scanMarks = null;
    }

    /// <summary>F-M1173: the marks of one item, as loaded by <see cref="BeginItemMarks"/>.</summary>
    private static List<string>? _itemPrefixes;
    private static Dictionary<string, Mark>? _itemMarks;

    /// <summary>F-M1183: the marks of the WHOLE scan, loaded once.</summary>
    private static Dictionary<string, Mark>? _scanMarks;

    /// <summary>
    /// The mark of a TRACK at ONE POSITION: closed means "uploaded for this source",
    /// <c>SourceId</c> is the entry it came from, <c>UploadId</c> the submission.
    /// <para>For a sidecar <paramref name="subPos"/> is <see cref="SidecarPosition"/>.</para>
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="mediaHash">Media hash of the file.</param>
    /// <param name="source">The source.</param>
    /// <param name="language">ISO 639-2 language (only used for a sidecar pair).</param>
    /// <param name="hearingImpaired">True for the SDH variant.</param>
    /// <param name="subPos">Stream position (see <see cref="PositionOf"/>).</param>
    /// <returns>The mark; a mark without a timestamp is „open" but may carry an id.</returns>
    /// <summary>
    /// F-M1103: diagnostics of the mark chain — who writes, who reads, with which key and with
    /// which result. The hook is deliberately static: the mark arises in a static
    /// store without its own logger, and the caller (the plugin) hooks its log line in here.
    /// </summary>
    public static Action<string>? Trace { get; set; }

    /// <summary>
    /// F-M1103: one line per read — key and verdict.
    /// </summary>
    private static void TraceRead(string source, string? mediaHash, string? language, bool hi, int pos, Mark mark)
        => Trace?.Invoke($"read {source} h={Kurz(mediaHash)} pos={pos} lang={language} hi={(hi ? 1 : 0)} → {(mark.IsClosed ? "closed" : (mark.Exists ? "open-with-id" : "empty"))}");

    private static string Kurz(string? hash) => string.IsNullOrEmpty(hash) ? "-" : hash[..Math.Min(8, hash.Length)];

    public static Mark TrackMarkAt(
        ScribeDbContext db, string? mediaHash, string source, string? language, bool hearingImpaired, int subPos)
    {
        string kind = MarkKind.ForTrack(hearingImpaired);
        if (subPos == SidecarPosition)
        {
            return PairMark(db, SubjectsOf(db, mediaHash, language, hearingImpaired, loose: true), source, kind);
        }

        // F-M1111: first the receipt of the EPISODE — independent of which release file the
        // subtitle comes from. Only then the file level.
        string? folge1109 = EpisodeKey(db, mediaHash, language, hearingImpaired);
        if (folge1109 != null)
        {
            Mark folgeMark = MarkOf(db, folge1109, source) with { Kind = kind };
            if (folgeMark.IsClosed)
            {
                TraceRead(source, mediaHash, language, hearingImpaired, subPos, folgeMark);
                return folgeMark;
            }
        }

        var subjects = SubjectsAt(db, mediaHash, subPos);
        Mark ergebnis = subjects.Count == 0
            ? MarkOf(db, AnchorKey(mediaHash, language, hearingImpaired), source) with { Kind = kind }
            : MarkOf(db, subjects[0], source) with { Kind = kind };
        TraceRead(source, mediaHash, language, hearingImpaired, subPos, ergebnis);
        return ergebnis;
    }

    /// <summary>
    /// The mark of a TRACK, POSITION-SPANNING: closed when any position of this pair
    /// is closed; with several the most recent wins.
    /// <para>
    /// This version is the PAIR QUESTION — it belongs to callers that have no position
    /// in hand (sidecar lists, content questions). Whoever has a position asks <see cref="TrackMarkAt"/>.
    /// </para>
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="mediaHash">Media hash of the file.</param>
    /// <param name="source">The source.</param>
    /// <param name="language">ISO 639-2 language.</param>
    /// <param name="hearingImpaired">True for the SDH variant.</param>
    /// <returns>The mark; a mark without a timestamp is „open" but may carry an id.</returns>
    public static Mark TrackMark(
        ScribeDbContext db, string? mediaHash, string source, string? language, bool hearingImpaired)
    {
        string kind = MarkKind.ForTrack(hearingImpaired);
        string? folge1111 = EpisodeKey(db, mediaHash, language, hearingImpaired);
        if (folge1111 != null)
        {
            Mark folgeMark = MarkOf(db, folge1111, source) with { Kind = kind };
            if (folgeMark.IsClosed)
            {
                return folgeMark;
            }
        }

        var subjects = SubjectsOf(db, mediaHash, language, hearingImpaired, loose: false)
            .Concat(SubjectsOf(db, mediaHash, language, hearingImpaired, loose: true))
            .ToList();

        // F-M1109: if there is no row, the mark is read on the bare key — the same place
        // where it is also written without a row.
        if (subjects.Count == 0)
        {
            return MarkOf(db, AnchorKey(mediaHash, language, hearingImpaired), source) with { Kind = kind };
        }

        return PairMark(db, subjects, source, kind);
    }

    private static Mark PairMark(ScribeDbContext db, List<string> subjects, string source, string kind)
    {
        if (subjects.Count == 0)
        {
            return Mark.Empty(source, kind);
        }

        var marks = subjects.Select(s => MarkOf(db, s, source)).ToList();
        var beste = marks.Where(m => m.ClosedAt != null).OrderByDescending(m => m.ClosedAt).FirstOrDefault()
                     ?? marks.FirstOrDefault(m => m.IsClosed)
                     ?? Mark.Empty(source, kind);
        return beste with { Kind = kind };
    }

    /// <summary>
    /// The mark of a FILE: closed means "every present dialogue track of this file is decided for this
    /// source" (the source's closure stamp, F-M557). <c>Fingerprint</c> carries the
    /// track signature the stamp belongs to (F-M562).
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="mediaHash">Media hash of the file.</param>
    /// <param name="source">The source.</param>
    /// <returns>The mark.</returns>
    public static Mark FileMark(ScribeDbContext db, string? mediaHash, string source)
    {
        string? fileId = FileIdOf(db, mediaHash);
        return fileId == null
            ? Mark.Empty(source, MarkKind.File)
            : MarkOf(db, fileId, source) with { Kind = MarkKind.File };
    }

    /// <summary>
    /// The mark of a PACK: closed means "the source accepted the container"; a refusal
    /// stands next to it and is not a verdict (F-M644).
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="imdbId">Series IMDb id the pack belongs to.</param>
    /// <param name="season">Season.</param>
    /// <param name="language">ISO 639-2 language of the pack.</param>
    /// <param name="hearingImpaired">True for the SDH pack.</param>
    /// <param name="source">The source.</param>
    /// <returns>The mark.</returns>
    public static Mark PackMark(
        ScribeDbContext db, string? imdbId, int season, string? language, bool hearingImpaired, string source)
    {
        string? packId = PackSubject(db, imdbId, season, language, hearingImpaired, source);
        return packId == null
            ? Mark.Empty(source, MarkKind.Pack)
            : MarkOf(db, packId, source) with { Kind = MarkKind.Pack };
    }

    /// <summary>
    /// All marks of the PACKS of a source, each with the row that describes the subject — the
    /// read version for cards across whole seasons. A mark without its pack row is no statement
    /// about a season and is skipped (it falls in the Database Refresh).
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="source">The source, or null for all.</param>
    /// <returns>One entry per pack and source.</returns>
    public static List<(PackEntity Pack, Mark Mark)> PackMarks(ScribeDbContext db, string? source)
    {
        var liste = new List<(PackEntity, Mark)>();
        if (db == null)
        {
            return liste;
        }

        var packs = db.Packs.FindAll().ToList();
        // F-M1052: the verdicts are read as information — the area stays outside.
        foreach (var upload in db.Uploads.Project(r => new { r.SubjectId, r.Source }))
        {
            if (source != null && !string.Equals(upload.Source, source, StringComparison.Ordinal))
            {
                continue;
            }

            var pack = packs.FirstOrDefault(p => string.Equals(p.PackId, upload.SubjectId, StringComparison.Ordinal));
            if (pack == null)
            {
                continue;
            }

            liste.Add((pack, MarkOf(db, upload.SubjectId, upload.Source) with { Kind = MarkKind.Pack }));
        }

        return liste;
    }

    /// <summary>Counts the verdicts per kind and source — the check basis of migration and diagnostics.</summary>
    /// <param name="db">The plugin's data context.</param>
    /// <returns>"source|kind" → number of rows.</returns>
    public static Dictionary<string, int> CountByKind(ScribeDbContext db)
    {
        var zaehler = new Dictionary<string, int>(StringComparer.Ordinal);
        if (db == null)
        {
            return zaehler;
        }

        // F-M1051: sets and mappings as information, not as objects.
        var files = db.Files.Project(f => f.FileId).ToHashSet(StringComparer.Ordinal);
        var tracks = db.Tracks.Project(t => new { t.TrackId, t.HearingImpaired })
            .ToDictionary(t => t.TrackId, t => t.HearingImpaired ?? false, StringComparer.Ordinal);
        var sidecars = db.Sidecars.Project(s => s.TrackId).ToHashSet(StringComparer.Ordinal);
        var packs = db.Packs.Project(p => p.PackId).ToHashSet(StringComparer.Ordinal);

        // F-M672: a MARK is a (subject, source) for which some row exists — a verdict
        // (`upload`) OR evidence (`reference`) OR a bad download. Whoever counts only `upload`
        // overlooks exactly the marks that carry nothing but an id (the legacy table
        // `source_marks` wrote such), and reports fewer marks after the migration than before.
        var marken = db.Uploads.Project(r => new { r.SubjectId, r.Source }).Select(r => (r.SubjectId, r.Source)).ToList();
        marken.AddRange(db.References.Project(r => new { r.SubjectId, r.Source }).Select(r => (r.SubjectId, r.Source)));
        marken.AddRange(db.BadApples.FindAll().Select(r => (r.SubjectId, r.Source)));

        foreach (var (subject, source) in marken.Distinct())
        {
            var row = (SubjectId: subject, Source: source);
            string kind = packs.Contains(row.SubjectId)
                ? MarkKind.Pack
                : files.Contains(row.SubjectId)
                    ? MarkKind.File
                    : sidecars.Contains(row.SubjectId)
                        ? MarkKind.ForTrack(false)
                        : tracks.TryGetValue(row.SubjectId, out bool hi)
                            ? MarkKind.ForTrack(hi)
                            : MarkKind.Track;

            string key = row.Source + "|" + kind;
            zaehler[key] = zaehler.TryGetValue(key, out int n) ? n + 1 : 1;
        }

        return zaehler;
    }

    /// <summary>
    /// All ids that a VERDICT of this source carries (entry and submission) — the question "which
    /// single uploads still hang on these rows?".
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="source">The source, or null for all.</param>
    /// <returns>The ids, non-empty only.</returns>
    public static HashSet<string> TrackIds(ScribeDbContext db, string? source)
    {
        var spurSubjekte = new HashSet<string>(db.Tracks.Project(t => t.TrackId), StringComparer.Ordinal);
        spurSubjekte.UnionWith(db.Sidecars.Project(s => s.TrackId));

        return db.References.Project(r => new { r.SubjectId, r.Source, r.DownloadSourceId, r.UploadedId })
            .Where(r => (source == null || string.Equals(r.Source, source, StringComparison.Ordinal))
                        && spurSubjekte.Contains(r.SubjectId))
            .SelectMany(r => new[] { r.DownloadSourceId, r.UploadedId })
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>How many evidence rows of this source carry an id at all — the number for diagnostics.</summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="source">The source, or null for all.</param>
    /// <returns>Number of reference rows carrying an id.</returns>
    public static int CountWithId(ScribeDbContext db, string? source)
        => db.References.Project(r => new { r.Source, r.DownloadSourceId, r.UploadedId })
            .Count(r => (source == null || string.Equals(r.Source, source, StringComparison.Ordinal))
                        && (!string.IsNullOrEmpty(r.DownloadSourceId) || !string.IsNullOrEmpty(r.UploadedId)));

    // ------------------------------------------------------------------ Schreiben

    /// <summary>
    /// Writes the mark of ONE TRACK for ONE source. What comes in empty deletes nothing: an id without
    /// knowledge does not overwrite an earlier one, a timestamp without a value stays the old one.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="media">The media row the track belongs to (only for the address now), or null.</param>
    /// <param name="mediaHash">The media hash of the track.</param>
    /// <param name="source">The source of the mark.</param>
    /// <param name="language">Language of the track.</param>
    /// <param name="hearingImpaired">HI variant of the track.</param>
    /// <param name="subPos">The position of the track (<see cref="SidecarPosition"/> for a sidecar).</param>
    /// <param name="closedAt">Time of the submission, or null.</param>
    /// <param name="downloadId">Id of the fetch at this source, or null.</param>
    /// <param name="uploadId">Id of the submission at this source, or null.</param>
    public static void WriteTrackMark(
        ScribeDbContext db,
        FileEntity? media,
        string? mediaHash,
        string source,
        string? language,
        bool hearingImpaired,
        int subPos,
        DateTime? closedAt,
        string? downloadId,
        string? uploadId)
    {
        if (db == null || string.IsNullOrWhiteSpace(mediaHash)
            || (closedAt == null && string.IsNullOrEmpty(downloadId) && string.IsNullOrEmpty(uploadId)))
        {
            return;
        }

        var subjects = subPos == SidecarPosition
            ? SubjectsOf(db, mediaHash, language, hearingImpaired, loose: true)
            : SubjectsAt(db, mediaHash, subPos);

        // F-M1108 (operator 19.12.2026: "adapt the old working state again") —
        // the pair rule applies again: if the position finds no row, the mark is written on the PAIR
        // (medium, language, HI), exactly as before schema 20. Without this fallback the run wrote
        // `subjects=0 → NOTHING` and the receipt was missing on the next run.
        if (subjects.Count == 0)
        {
            subjects = SubjectsOf(db, mediaHash, language, hearingImpaired, loose: subPos == SidecarPosition);
        }

        // F-M1109 (operator 19.12.2026: "read the old state, understand it, apply it") — before schema 20 the
        // mark was a bare key (medium, kind, language, HI) and needed no row. If there is
        // neither track nor file, it is stored under exactly this key instead of expiring.
        // F-M1111: the receipt hangs on the EPISODE. It is written in addition to the file subject,
        // so that another release file of the same episode finds it too.
        string? folge = EpisodeKey(db, mediaHash, language, hearingImpaired);
        if (folge != null && !subjects.Contains(folge))
        {
            subjects.Add(folge);
        }

        if (subjects.Count == 0)
        {
            subjects = new List<string> { AnchorKey(mediaHash, language, hearingImpaired) };
        }

        // F-M1103: without this line, "recorded right away" in the log cannot be told from "nothing written"
        // — with 0 subjects the loop below writes not a single entry.
        Trace?.Invoke($"write {source} h={Kurz(mediaHash)} pos={subPos} lang={language} hi={(hearingImpaired ? 1 : 0)} subjects={subjects.Count} closedAt={(closedAt.HasValue ? closedAt.Value.ToString("O") : "null")} id={uploadId ?? "-"} → {(subjects.Count == 0 ? "NOTHING" : "ok")}");

        foreach (string subject in subjects)
        {
            if (closedAt.HasValue)
            {
                var upload = db.Uploads.FindById(subject + "|" + source) ?? NewUpload(subject, source);
                upload.UploadedAt = closedAt;
                upload.Written = DateTime.UtcNow;
                db.Uploads.Upsert(upload);
            }

            if (!string.IsNullOrEmpty(downloadId) || !string.IsNullOrEmpty(uploadId))
            {
                var reference = db.References.FindById(subject + "|" + source) ?? NewReference(subject, source);
                if (!string.IsNullOrEmpty(downloadId))
                {
                    reference.DownloadSourceId = downloadId;
                }

                if (!string.IsNullOrEmpty(uploadId))
                {
                    reference.UploadedId = uploadId;
                }

                reference.Written = DateTime.UtcNow;
                db.References.Upsert(reference);
            }
        }
    }

    /// <summary>
    /// Writes the mark of a FILE for ONE source: "all tracks decided" plus the track signature
    /// the verdict belongs to (F-M557/F-M562).
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="media">The media row, or null.</param>
    /// <param name="mediaHash">The media hash of the file.</param>
    /// <param name="source">The source that is done.</param>
    /// <param name="closedAt">The time of the verdict, or null.</param>
    /// <param name="signature">The track signature of the run, or null.</param>
    public static void WriteFileMark(
        ScribeDbContext db, FileEntity? media, string? mediaHash, string source, DateTime? closedAt, string? signature)
    {
        string? fileId = media?.FileId ?? FileIdOf(db, mediaHash);
        if (db == null || fileId == null || closedAt == null)
        {
            return;
        }

        var upload = db.Uploads.FindById(fileId + "|" + source) ?? NewUpload(fileId, source);
        upload.UploadedAt = closedAt;
        // The signature is the fingerprint against which this verdict applies: if it differs on the next
        // look, the file is open again for this source (F-M562).
        upload.Fingerprint = signature;

        // A success clears an earlier refusal of the same row — evidence and refusal exclude each other.
        upload.RefusedAt = null;
        upload.RefusedReason = null;
        upload.RefusalSignature = null;
        upload.Written = DateTime.UtcNow;
        db.Uploads.Upsert(upload);
    }

    /// <summary>
    /// Writes the verdict of a PACK: accepted (with container id and member fingerprint)
    /// or refused (with reason, date and the season signature on which the refusal rests).
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="imdbId">Series.</param>
    /// <param name="season">Season.</param>
    /// <param name="language">Language of the container.</param>
    /// <param name="hearingImpaired">HI variant of the container.</param>
    /// <param name="source">The source whose verdict is written.</param>
    /// <param name="closedAt">Time of the acceptance, or null for a refusal.</param>
    /// <param name="sourceId">Container id at the source, or null.</param>
    /// <param name="fingerprint">Member fingerprint, or null.</param>
    /// <param name="refusalReason">Reason of the refusal, or null.</param>
    /// <param name="refusedAt">Time of the refusal, or null.</param>
    /// <param name="refusalSignature">Season signature of the refusal, or null.</param>
    public static void WritePackMark(
        ScribeDbContext db,
        string? imdbId,
        int season,
        string? language,
        bool hearingImpaired,
        string source,
        DateTime? closedAt,
        string? sourceId,
        string? fingerprint,
        string? refusalReason,
        DateTime? refusedAt,
        string? refusalSignature)
    {
        string? packId = PackSubject(db, imdbId, season, language, hearingImpaired, source);
        if (db == null || packId == null)
        {
            return;
        }

        if (!string.IsNullOrEmpty(sourceId))
        {
            var reference = db.References.FindById(packId + "|" + source) ?? NewReference(packId, source);
            reference.DownloadSourceId = sourceId;
            reference.Written = DateTime.UtcNow;
            db.References.Upsert(reference);
        }

        var upload = db.Uploads.FindById(packId + "|" + source) ?? NewUpload(packId, source);

        // An empty fingerprint overwrites no known one: the row keeps the last evidence.
        if (!string.IsNullOrWhiteSpace(fingerprint))
        {
            upload.Fingerprint = fingerprint;
        }

        if (refusalReason != null)
        {
            // Refusal: no verdict, but reason, date and the signature it rests on (F-M650).
            upload.UploadedAt = null;
            upload.RefusedReason = refusalReason;
            upload.RefusedAt = refusedAt ?? DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(refusalSignature))
            {
                upload.RefusalSignature = refusalSignature;
            }
        }
        else if (closedAt != null)
        {
            // Acceptance: the verdict — and the refusal of the same row falls (F-M644).
            upload.UploadedAt = closedAt;
            upload.RefusedReason = null;
            upload.RefusedAt = null;
            upload.RefusalSignature = null;
        }

        upload.Written = DateTime.UtcNow;
        db.Uploads.Upsert(upload);
    }

    /// <summary>
    /// F-M435/F-M670: carries a submission id learned later onto the mark of this track.
    /// The upload sets the mark without an id (the response names none, F-M588); at the end of the run ONE
    /// list fetch gets the ids and writes them here. There is no second place where they could
    /// stand.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="mediaHash">Media hash of the row.</param>
    /// <param name="subPos">Stream position (a sidecar passes <see cref="SidecarPosition"/>).</param>
    /// <param name="language">Language of the row (for a sidecar pair).</param>
    /// <param name="hearingImpaired">HI flag of the row.</param>
    /// <param name="source">The source.</param>
    /// <param name="uploadId">The submission id at that source.</param>
    /// <returns>Number of rows that received the id (0 = nothing to patch).</returns>
    public static int SetDeferredUploadId(
        ScribeDbContext db,
        string? mediaHash,
        int subPos,
        string? language,
        bool hearingImpaired,
        string source,
        string? uploadId)
    {
        if (db == null || string.IsNullOrWhiteSpace(uploadId) || string.IsNullOrWhiteSpace(mediaHash))
        {
            return 0;
        }

        var subjects = subPos == SidecarPosition
            ? SubjectsOf(db, mediaHash, language, hearingImpaired, loose: true)
            : SubjectsAt(db, mediaHash, subPos);

        int geschrieben = 0;
        foreach (string subject in subjects)
        {
            var reference = db.References.FindById(subject + "|" + source) ?? NewReference(subject, source);
            reference.UploadedId = uploadId;
            reference.Written = DateTime.UtcNow;
            db.References.Upsert(reference);
            geschrieben++;
        }

        return geschrieben;
    }

    /// <summary>Takes back a file's closure stamps for ALL sources (file reset, F-M620).</summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="mediaHash">The media hash of the file.</param>
    /// <returns>How many stamps fell.</returns>
    public static int ClearFileMarks(ScribeDbContext db, string? mediaHash)
    {
        string? fileId = FileIdOf(db, mediaHash);
        if (db == null || fileId == null)
        {
            return 0;
        }

        int gefallen = 0;
        foreach (string source in Sources)
        {
            var upload = db.Uploads.FindById(fileId + "|" + source);
            if (upload != null)
            {
                db.Uploads.Delete(upload.Key);
                gefallen++;
            }
        }

        return gefallen;
    }

    /// <summary>
    /// Takes back a PACK's refusal (file reset of a season, F-M620/F-M644) — the verdict
    /// "accepted" stays, because evidence is not a verdict that a reset may take away.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="imdbId">Series.</param>
    /// <param name="season">Season.</param>
    /// <returns>How many rows lost their refusal.</returns>
    public static int ClearPackRefusals(ScribeDbContext db, string? imdbId, int season)
    {
        if (db == null || string.IsNullOrWhiteSpace(imdbId) || season < 1)
        {
            return 0;
        }

        var packs = db.Packs.FindAll()
            .Where(p => string.Equals(p.ImdbId, imdbId, StringComparison.Ordinal) && p.Season == season)
            .Select(p => p.PackId)
            .ToHashSet(StringComparer.Ordinal);

        // F-M1052: first the keys of the hits (information), then each row individually — the area stays
        // outside, and writing still happens on the tracked instance.
        var treffer = db.Uploads
            .Project(x => new { x.SubjectId, x.Source, x.RefusedReason })
            .Where(x => packs.Contains(x.SubjectId) && !string.IsNullOrWhiteSpace(x.RefusedReason))
            .Select(x => x.SubjectId + "|" + x.Source)
            .ToList();

        int geloescht = 0;
        foreach (string key in treffer)
        {
            var upload = db.Uploads.FindById(key);
            if (upload == null)
            {
                continue;
            }

            upload.RefusedReason = null;
            upload.RefusedAt = null;
            upload.RefusalSignature = null;
            upload.Written = DateTime.UtcNow;
            db.Uploads.Upsert(upload);
            geloescht++;
        }

        return geloescht;
    }

    /// <summary>
    /// Rewrites a foreign id: the old submission id becomes the entry id (F-M435). Affected
    /// are all evidence rows that carry the old id — both cells, because the two number series
    /// of the same submission both move.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="oldId">The stored id.</param>
    /// <param name="newId">The id of the published entry.</param>
    /// <returns>How many evidence rows were rewritten.</returns>
    public static int RemapId(ScribeDbContext db, string oldId, string newId)
    {
        if (db == null || string.IsNullOrWhiteSpace(oldId) || string.IsNullOrWhiteSpace(newId)
            || string.Equals(oldId, newId, StringComparison.Ordinal))
        {
            return 0;
        }

        // F-M1069: the database searches the id. `FindAll()` pulled the
        // WHOLE evidence table into the context for a few hits — the rows stayed because they are written right after.
        // Now the database delivers the keys of the hits, and only those are fetched.
        int geaendert = 0;
        var treffer = db.References
            .Project(x => x.UploadedId == oldId || x.DownloadSourceId == oldId,
                     x => new { x.SubjectId, x.Source })
            .ToList();
        foreach (var kennung in treffer)
        {
            var row = db.References.FindById(kennung.SubjectId + "|" + kennung.Source);
            if (row == null)
            {
                continue;
            }

            if (string.Equals(row.UploadedId, oldId, StringComparison.Ordinal))
            {
                row.UploadedId = newId;
            }

            if (string.Equals(row.DownloadSourceId, oldId, StringComparison.Ordinal))
            {
                row.DownloadSourceId = newId;
            }

            row.Written = DateTime.UtcNow;
            db.References.Upsert(row);
            geaendert++;
        }

        return geaendert;
    }

    // ------------------------------------------------------------------ schlechte Downloads

    /// <summary>
    /// Records a bad download: the number of the foreign entry, the reason and everything a
    /// report to the source needs. One row per (subject, source, foreign id, <paramref name="member"/>)
    /// — reporting the same subtitle a second time is an update, not a second row.
    /// <para>
    /// F-M679 (operator decision 22.11.2026, verbatim: "keep it for subs individually and in the pack"): the
    /// <paramref name="member"/> belongs to the KEY. A bad download is a single
    /// subtitle, not the foreign entry it sat in — otherwise one broken sub from a
    /// season pack burned the whole pack, and two broken subs of the same pack would be one row that loses the
    /// second. Empty means: single download, the entry was the sub itself.
    /// </para>
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="subjectId">The file for which the entry was fetched.</param>
    /// <param name="source">The source of the entry.</param>
    /// <param name="sourceId">The number of the foreign entry.</param>
    /// <param name="language">The language for which it was fetched.</param>
    /// <param name="reason">Why it was discarded.</param>
    /// <param name="finding">The finding (may stay empty).</param>
    /// <param name="nId">The report id at the source (may stay empty).</param>
    /// <param name="releaseName">The release name as the source carries it (may stay empty).</param>
    /// <param name="kind">qa or empty.</param>
    /// <param name="reportedAt">When it was reported, or null.</param>
    /// <param name="member">
    /// F-M679: the name of the subtitle INSIDE the foreign entry; null/empty for a single download.
    /// </param>
    /// <returns>The written row, or null when no subject is known.</returns>
    public static BadAppleEntity? RecordBadApple(
        ScribeDbContext db,
        string? subjectId,
        string source,
        string sourceId,
        string? language,
        string reason,
        string? finding = null,
        string? nId = null,
        string? releaseName = null,
        string kind = "qa",
        DateTime? reportedAt = null,
        string? member = null,
        string? mediaFile = null)
    {
        if (db == null || string.IsNullOrWhiteSpace(subjectId) || string.IsNullOrWhiteSpace(sourceId))
        {
            return null;
        }

        string mitglied = member ?? string.Empty;
        string key = subjectId + "|" + source + "|" + sourceId + "|" + mitglied;
        var row = db.BadApples.FindById(key) ?? new BadAppleEntity
        {
            SubjectId = subjectId!,
            Source = source,
            SourceId = sourceId,
            Member = mitglied,
        };

        row.Language = (language ?? string.Empty).ToUpperInvariant();
        row.Reason = reason ?? string.Empty;
        if (!string.IsNullOrEmpty(finding))
        {
            row.Finding = finding!;
        }

        if (!string.IsNullOrEmpty(nId))
        {
            row.NId = nId!;
        }

        if (!string.IsNullOrEmpty(releaseName))
        {
            row.ReleaseName = releaseName!;
        }

        // F-M929: the file name is only SUPPLEMENTED like the other report fields, never cleared — a
        // later row without a name must not overwrite the one already measured.
        if (!string.IsNullOrEmpty(mediaFile))
        {
            row.MediaFile = mediaFile!;
        }

        row.Kind = string.IsNullOrEmpty(kind) ? "qa" : kind;

        // F-M450: an entry reported once stays reported — a further failure must not
        // delete "already reported", otherwise the same report would go out again and again.
        if (reportedAt.HasValue)
        {
            row.ReportedAt = reportedAt;
        }

        row.ReportState = row.ReportedAt.HasValue
            ? BadAppleEntity.ReportStateReported
            : BadAppleEntity.ReportStateOpen;
        row.Written = DateTime.UtcNow;
        db.BadApples.Upsert(row);
        return row;
    }

    /// <summary>The recorded bad downloads of a file and language.</summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="subjectId">The file.</param>
    /// <param name="language">The language (compared without regard to casing, as before).</param>
    /// <returns>The rows.</returns>
    public static List<BadAppleEntity> BadApplesOf(ScribeDbContext db, string? subjectId, string? language)
    {
        if (db == null || string.IsNullOrWhiteSpace(subjectId))
        {
            return new List<BadAppleEntity>();
        }

        string gesucht = (language ?? string.Empty).ToUpperInvariant();
        return db.BadApples.FindAll()
            .Where(x => string.Equals(x.SubjectId, subjectId, StringComparison.Ordinal)
                        && string.Equals(x.Language, gesucht, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>Records that the source accepted the report — there is no second report.</summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="row">The row that was accepted by the source.</param>
    public static void MarkBadAppleReported(ScribeDbContext db, BadAppleEntity row)
    {
        if (db == null || row == null)
        {
            return;
        }

        row.ReportedAt = DateTime.UtcNow;
        row.ReportState = BadAppleEntity.ReportStateReported;
        row.Written = DateTime.UtcNow;
        db.BadApples.Upsert(row);
    }

    /// <summary>Takes back the bad downloads of a file and language (after a real hit).</summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="subjectId">The file.</param>
    /// <param name="language">The language, exactly as stored (upper case).</param>
    /// <returns>Number of removed rows.</returns>
    public static int ClearBadApples(ScribeDbContext db, string? subjectId, string? language)
    {
        if (db == null || string.IsNullOrWhiteSpace(subjectId))
        {
            return 0;
        }

        string gesucht = (language ?? string.Empty).ToUpperInvariant();
        return db.BadApples.DeleteMany(
            x => string.Equals(x.SubjectId, subjectId, StringComparison.Ordinal) && x.Language == gesucht);
    }

    /// <summary>
    /// Clears marks and bad downloads whose subject no longer exists — the counter-check to
    /// "no mark without a subject". A pack whose row the refresh removed takes its verdicts
    /// with it; a track that has disappeared from the container likewise.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <returns>Number of removed rows.</returns>
    public static int PruneOrphanSubjects(ScribeDbContext db)
    {
        if (db == null)
        {
            return 0;
        }

        var bekannt = new HashSet<string>(db.Files.Project(f => f.FileId), StringComparer.Ordinal);
        bekannt.UnionWith(db.Tracks.Project(t => t.TrackId));
        bekannt.UnionWith(db.Sidecars.Project(s => s.TrackId));
        bekannt.UnionWith(db.Packs.Project(p => p.PackId));

        int entfernt = 0;
        // F-M677: a membership without container or without track is none — the foreign keys of the
        // table say the same, and the cleanup keeps it true even when a row arose next to them.
        entfernt += db.PackTracks.DeleteMany(x => !bekannt.Contains(x.PackId) || !bekannt.Contains(x.TrackId));
        entfernt += db.Uploads.DeleteMany(x => !bekannt.Contains(x.SubjectId));
        entfernt += db.References.DeleteMany(x => !bekannt.Contains(x.SubjectId));
        entfernt += db.BadApples.DeleteMany(x => !bekannt.Contains(x.SubjectId));
        return entfernt;
    }

    // ------------------------------------------------------------------ Werkzeug

    /// <summary>
    /// F-M672: read the foreign id that stood on the row up to schema 22 (<c>OriginId</c>) from the
    /// evidence row. It is only reachable via (subject, source) — the source name comes from the field
    /// <c>Origin</c> that states the provenance.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="subjectId">The id of the track or sidecar.</param>
    /// <param name="origin">The source name from the row (<c>subdl</c>, <c>tvsubtitles</c>, …).</param>
    /// <returns>The foreign id, or null.</returns>
    public static string? OriginIdOf(ScribeDbContext db, string? subjectId, string? origin)
    {
        if (db == null || string.IsNullOrWhiteSpace(subjectId) || string.IsNullOrWhiteSpace(origin))
        {
            return null;
        }

        return db.References.FindById(subjectId + "|" + SourceNameOf(origin))?.DownloadSourceId;
    }

    /// <summary>
    /// F-M672: write the foreign id of a find onto the evidence row of this track — the path the
    /// column <c>OriginId</c> took before. What comes in empty deletes nothing.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="subjectId">The id of the track or sidecar.</param>
    /// <param name="origin">The source name from the row.</param>
    /// <param name="originId">The foreign id.</param>
    public static void SetDownloadSourceId(ScribeDbContext db, string? subjectId, string? origin, string? originId)
    {
        if (db == null || string.IsNullOrWhiteSpace(subjectId) || string.IsNullOrWhiteSpace(originId)
            || string.IsNullOrWhiteSpace(origin))
        {
            return;
        }

        string source = SourceNameOf(origin);
        var row = db.References.FindById(subjectId + "|" + source) ?? NewReference(subjectId!, source);
        row.DownloadSourceId = originId;
        row.Written = DateTime.UtcNow;
        db.References.Upsert(row);
    }

    /// <summary>
    /// F-M672: forget everything that was said about a subject — verdict, evidence and bad
    /// download. The path for a subject that no longer exists; "no mark without subject".
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="subjectId">The id that disappears.</param>
    /// <returns>Number of removed rows.</returns>
    public static int ForgetSubject(ScribeDbContext db, string? subjectId)
    {
        if (db == null || string.IsNullOrWhiteSpace(subjectId))
        {
            return 0;
        }

        int entfernt = 0;
        entfernt += db.PackTracks.DeleteMany(
            x => string.Equals(x.TrackId, subjectId, StringComparison.Ordinal)
                 || string.Equals(x.PackId, subjectId, StringComparison.Ordinal));
        entfernt += db.Uploads.DeleteMany(x => string.Equals(x.SubjectId, subjectId, StringComparison.Ordinal));
        entfernt += db.References.DeleteMany(x => string.Equals(x.SubjectId, subjectId, StringComparison.Ordinal));
        entfernt += db.BadApples.DeleteMany(x => string.Equals(x.SubjectId, subjectId, StringComparison.Ordinal));
        return entfernt;
    }

    /// <summary>
    /// F-M895 (operator decision 03.12.2026: "Then we reset the note"): takes back ONE verdict
    /// — only that of the named source. The member row of the container stays, because it
    /// is no statement of a source; the verdict (<c>upload</c>) and the evidence (<c>reference</c>) of this source
    /// fall. The occasion is changed content of the season: the note no longer holds the version
    /// it describes, so it must not block the next run any more.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="subjectId">The subject whose verdict is withdrawn.</param>
    /// <param name="source">The one source whose verdict falls.</param>
    /// <returns>How many rows were removed.</returns>
    public static int ForgetSubjectForSource(ScribeDbContext db, string? subjectId, string source)
    {
        if (db == null || string.IsNullOrWhiteSpace(subjectId) || string.IsNullOrWhiteSpace(source))
        {
            return 0;
        }

        int entfernt = 0;
        entfernt += db.Uploads.DeleteMany(
            x => string.Equals(x.SubjectId, subjectId, StringComparison.Ordinal)
                 && string.Equals(x.Source, source, StringComparison.Ordinal));
        entfernt += db.References.DeleteMany(
            x => string.Equals(x.SubjectId, subjectId, StringComparison.Ordinal)
                 && string.Equals(x.Source, source, StringComparison.Ordinal));
        return entfernt;
    }

    /// <summary>The source name from the field <c>Origin</c> of a row, as the value of the source tables.</summary>
    /// <param name="origin">The stored origin name.</param>
    /// <returns>One of <see cref="Sources"/>.</returns>
    public static string SourceNameOf(string origin)
    {
        // F-M827 (operator request 30.11.2026: "please also check the download mark for os"): a provenance
        // that already is a source key stays itself. Up to here everything that did not look like
        // "tvsub" or "movie/msub" fell back to SubDL — so a provenance "os" wrote its
        // fetch id into the row of subdl.com, and SubDL saw a find it never made.
        if (Array.IndexOf(MarkSources, origin) >= 0)
        {
            return origin;
        }

        if (origin.Contains("tvsub", StringComparison.OrdinalIgnoreCase))
        {
            return TvSubtitles;
        }

        if (origin.Contains("movie", StringComparison.OrdinalIgnoreCase)
            || origin.Contains("msub", StringComparison.OrdinalIgnoreCase))
        {
            return MovieSubtitles;
        }

        // F-M827: a hand-written or old provenance that names the site by name belongs
        // to that source as well — before, it fell back to SubDL.
        if (origin.Contains("opensubtitle", StringComparison.OrdinalIgnoreCase))
        {
            return OpenSubtitles;
        }

        return Subdl;
    }

    /// <summary>
    /// F-M1109: the bare key of a track mark — medium, variant, language. No row reference.
    /// </summary>
    /// <param name="mediaHash">The media hash.</param>
    /// <param name="language">The language of the track.</param>
    /// <param name="hearingImpaired">True for the HI variant.</param>
    /// <returns>The key as the mark table carries it as SubjectId.</returns>
    /// <summary>
    /// F-M1111 (operator rule: "one receipt per episode and language", docs/QUITTUNG.md): the key
    /// of the EPISODE — series, season, number, language, variant. The same episode from another
    /// release file has a different file hash but the same episode key; exactly that is where the
    /// duplicate protection failed so far. Movies carry "film" instead of season/number.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    /// <param name="mediaHash">The media hash of the file.</param>
    /// <param name="language">Language of the track.</param>
    /// <param name="hearingImpaired">True for the HI variant.</param>
    /// <returns>The episode key, or null when the episode is unknown.</returns>
    internal static string? EpisodeKey(ScribeDbContext db, string? mediaHash, string? language, bool hearingImpaired)
    {
        var datei = FileByHash(db, mediaHash);
        if (datei == null || string.IsNullOrEmpty(datei.ImdbId))
        {
            return null;
        }

        string folge = datei.IsSeries
            ? $"{datei.Season ?? 0}x{datei.Episode ?? 0}"
            : "film";
        return $"e:{datei.ImdbId}|{folge}|{(hearingImpaired ? "hi" : "n")}|{Normalise(language)}";
    }

    internal static string AnchorKey(string? mediaHash, string? language, bool hearingImpaired)
        => $"h:{(mediaHash ?? string.Empty).ToLowerInvariant()}|{(hearingImpaired ? "hi" : "n")}|{(string.IsNullOrEmpty(language) ? "?" : language)}";

    private static UploadEntity NewUpload(string subjectId, string source)
        => new() { SubjectId = subjectId, Source = source, Written = DateTime.UtcNow };

    private static ReferenceEntity NewReference(string subjectId, string source)
        => new() { SubjectId = subjectId, Source = source, Written = DateTime.UtcNow };

    private static Mark Merge(UploadEntity? upload, ReferenceEntity? reference, string source)
        => new Mark(
            source,
            MarkKind.Track,
            upload?.UploadedAt,
            reference?.DownloadSourceId,
            reference?.UploadedId,
            upload?.Fingerprint,
            upload?.MtimeUnix,
            upload?.RefusedReason,
            upload?.RefusedAt,
            upload?.RefusalSignature)
        {
            Exists = upload != null || reference != null,
        };
}

/// <summary>
/// F-M667/F-M672: the result of ONE mark question.
/// <para>
/// There is no second answer source: what is empty here stands in none of the three tables — and with that
/// the source is open. The fields are the same as before schema 23, because the callers ask the same questions:
/// the verdict (closed, refused) and the ids of the evidence.
/// </para>
/// </summary>
/// <param name="Source">The source the mark belongs to.</param>
/// <param name="Kind">One of <see cref="MarkKind"/>.</param>
/// <param name="ClosedAt">The verdict "closed", or null for open.</param>
/// <param name="SourceId">The id at that source (the entry), when known.</param>
/// <param name="UploadId">The submission id at that source, when known.</param>
/// <param name="Fingerprint">Content fingerprint (file/pack only).</param>
/// <param name="MtimeUnix">File mtime the fingerprint belongs to (file/pack only).</param>
/// <param name="RefusalReason">Why the source refused, when it did.</param>
/// <param name="RefusedAt">When it refused.</param>
/// <param name="RefusalSignature">The season signature a pack refusal rests on (F-M650).</param>
public sealed record Mark(
    string Source,
    string Kind,
    DateTime? ClosedAt,
    string? SourceId,
    string? UploadId,
    string? Fingerprint,
    long? MtimeUnix,
    string? RefusalReason,
    DateTime? RefusedAt,
    string? RefusalSignature)
{
    /// <summary>True when there is any row at all for this subject and this source.</summary>
    public bool Exists { get; init; }

    /// <summary>
    /// True when the receipt row carries any non-refusal value for this source:
    /// a timestamp, a source id, an upload id, a fingerprint, or an mtime.
    /// An empty existing row or a missing row means "not uploaded"; a refusal
    /// is stored separately and is not a receipt (F-M1220).
    /// </summary>
    public bool IsClosed => !IsRefusal
        && (ClosedAt != null
            || !string.IsNullOrEmpty(SourceId)
            || !string.IsNullOrEmpty(UploadId)
            || !string.IsNullOrEmpty(Fingerprint)
            || MtimeUnix != null);

    private bool IsRefusal => !string.IsNullOrEmpty(RefusalReason) || RefusedAt != null;

    /// <summary>An empty mark — the answer "this source is open".</summary>
    /// <param name="source">The source.</param>
    /// <param name="kind">One of <see cref="MarkKind"/>.</param>
    /// <returns>An empty mark.</returns>
    public static Mark Empty(string source, string kind)
        => new(source, kind, null, null, null, null, null, null, null, null);
}
