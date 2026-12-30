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
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Data;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.SubScribe.Pipeline;
using Jellyfin.Plugin.SubScribe.Api.Endpoints;

namespace Jellyfin.Plugin.SubScribe.Registry;

/// <summary>
/// Persistent state of the subtitle pipeline, split by the kind of thing being described:
/// <list type="bullet">
/// <item><description>video files — area 2, keyed by media hash</description></item>
/// <item><description>embedded tracks — area 2 beneath the file, keyed by media hash + position</description></item>
/// <item><description>sidecar files — area 3, keyed by content hash</description></item>
/// <item><description>burned download candidates — area 4, keyed by item + language + SubDL id</description></item>
/// </list>
/// <para>
/// Two rules hold everywhere in this class:
/// </para>
/// <para>
/// F-M194b: every area is keyed by a computed business key stored in the record's own id, never
/// by a database-assigned auto id.
/// <b>1. A row is written under a computed business key, never the database's auto id.</b>
/// The previous implementation upserted <c>new SubtitleEntity { Id = 0 }</c>; the store resolved an
/// upsert by <c>_id</c>, so zero never matched and every write inserted. That produced 1277 rows
/// for 782 facts (F-M194) and is structurally impossible now.
/// </para>
/// <para>
/// <b>2. The stored state is the outcome, not the process.</b> A subtitle is uploaded, rejected or
/// downloaded — there is no separate "settled" row beside it saying the same thing twice, because
/// every reader then has to know both layers and keep them consistent. "Is this position finished?"
/// is derived by asking whether any of the three outcome states is present.
/// </para>
/// </summary>
public sealed class ContentHashRegistry : IDisposable
{
    private readonly ScribeDbContext _db;
    private readonly OshashCache _cache;
    private readonly ILogger? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ContentHashRegistry"/> class.
    /// </summary>
    /// <param name="db">Database context.</param>
    /// <param name="cache">OSHash cache, created from the context when omitted.</param>
    /// <param name="logger">Optional logger.</param>
    public ContentHashRegistry(ScribeDbContext db, OshashCache? cache = null, ILogger? logger = null)
    {
        _db = db;
        _cache = cache ?? new OshashCache(db, logger);
        _logger = logger;
    }

    // ---------------------------------------------------------------- hashing

    /// <summary>
    /// Canonical form of SRT content: BOM stripped, line endings normalised to LF, trailing space
    /// trimmed. Two files that differ only in those ways must hash identically.
    /// </summary>
    /// <param name="srtContent">Raw content.</param>
    /// <returns>Canonical content.</returns>
    public static string NormalizeSrt(string srtContent)
    {
        if (srtContent.Length > 0 && srtContent[0] == '\uFEFF')
        {
            srtContent = srtContent[1..];
        }

        // CRLF first, then any remaining lone CR (old Mac endings).
        string normalized = srtContent
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        return DropInvisibleCues(normalized).TrimEnd();
    }

    /// <summary>
    /// The shortest cue worth keeping: one that is on screen for at least a tenth of a second
    /// (a frame at 25 fps is 40 ms, so a 1 ms cue is never seen).
    /// </summary>
    public const long MinVisibleCueMs = 100;

    private static readonly System.Text.RegularExpressions.Regex CueTiming = new(
        @"(\d{2}):(\d{2}):(\d{2})[,.](\d{3})\s*-->\s*(\d{2}):(\d{2}):(\d{2})[,.](\d{3})",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Drops cues that are too short to be seen and renumbers the rest (operator decision
    /// 01.11.2026). One 1 ms cue (a doubled <c>♪ MTV ♪</c> line at 3.898 s) made the whole file fail
    /// <c>qa-invalid-srt</c> — measured on Sample Show S01E02 — and thereby cost the ENTIRE season pack:
    /// 9 of 10 episodes were left, so every episode went up as a single and E02 not at all. Nobody
    /// watching is bothered by such a cue, the rule that judged it cost far more than the cue.
    /// </summary>
    /// <param name="normalized">LF-normalised SRT text.</param>
    /// <returns>The same text when nothing was dropped, otherwise the text without those cues.</returns>
    private static string DropInvisibleCues(string normalized)
    {
        if (normalized.IndexOf("-->", StringComparison.Ordinal) < 0)
        {
            return normalized;
        }

        string[] blocks = normalized.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(blocks.Length);
        int dropped = 0;
        foreach (string block in blocks)
        {
            string[] lines = block.Split('\n');
            int timing = Array.FindIndex(lines, l => l.Contains("-->", StringComparison.Ordinal));
            if (timing < 0)
            {
                kept.Add(block);
                continue;
            }

            var m = CueTiming.Match(lines[timing]);
            if (!m.Success)
            {
                kept.Add(block);
                continue;
            }

            long span = CueMs(m, 5) - CueMs(m, 1);
            if (span <= MinVisibleCueMs)
            {
                dropped++;
                continue;
            }

            if (timing > 0)
            {
                lines[timing - 1] = (kept.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            kept.Add(string.Join('\n', lines));
        }

        if (dropped == 0)
        {
            return normalized;
        }

        return string.Join("\n\n", kept) + "\n";
    }

    private static long CueMs(System.Text.RegularExpressions.Match m, int firstGroup)
        => ((long.Parse(m.Groups[firstGroup].Value, System.Globalization.CultureInfo.InvariantCulture) * 3600)
            + (long.Parse(m.Groups[firstGroup + 1].Value, System.Globalization.CultureInfo.InvariantCulture) * 60)
            + long.Parse(m.Groups[firstGroup + 2].Value, System.Globalization.CultureInfo.InvariantCulture)) * 1000
            + long.Parse(m.Groups[firstGroup + 3].Value, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// MD5 of the normalized content, in SubDL's own format: the hash of exactly the bytes that get
    /// uploaded. Deliberately MD5 — SubDL stores the md5 of the file as received, so any other
    /// algorithm would make the two sides incomparable by construction.
    /// </summary>
    /// <param name="srtContent">Raw SRT content.</param>
    /// <returns>Lowercase 32-character hex hash.</returns>
    /// F-M17c2: remote duplicate detection needs BOTH the canonical payload (F-M185) and this
    /// function (F-M186); either one alone makes the comparison meaningless.
    public static string ComputeHash(string srtContent)
    {
        string normalized = NormalizeSrt(srtContent);
        byte[] bytes = Encoding.UTF8.GetBytes(normalized);
        return Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
    }

    /// <summary>
    /// Encodes SRT content in the canonical form: UTF-8, no BOM, LF line endings, trailing
    /// whitespace trimmed — exactly the bytes the registry hash describes.
    /// </summary>
    /// <param name="srtContent">Raw content.</param>
    /// <returns>The bytes to write to disk.</returns>
    /// <remarks>
    /// Operator order (07.10.2026): a file this plugin CHANGES is written normalized, so the form on
    /// disk is the form that was hashed. Writing the corrected file in the fetched payload's own byte
    /// style made the stored hash describe a byte sequence that existed nowhere on disk: same text,
    /// but BOM and CRLF put back on the way out. The two are equal only because NormalizeSrt happens
    /// to strip exactly what the style re-adds — an invariant nobody had asserted. Normalizing on the
    /// way out makes written bytes and hashed bytes identical BY CONSTRUCTION, with nothing to
    /// re-derive.
    /// The fetched original is NOT touched by this: it stays byte-for-byte as received inside the
    /// one-entry archive (F-M306), because that artefact exists precisely to be the uncorrected file.
    /// </remarks>
    public static byte[] EncodeCanonical(string srtContent)
        => Encoding.UTF8.GetBytes(NormalizeSrt(srtContent));

    /// <summary>
    /// Computes the OSHash of a video file: size plus the first and last 64 KB, summed in 8-byte
    /// words. Cheap, and any change to the file changes the hash.
    /// </summary>
    /// <param name="mediaPath">Path to the video file.</param>
    /// <returns>16-character hex hash, or null when unreadable.</returns>
    public static string? ComputeMediaHash(string mediaPath)
    {
        try
        {
            using var fs = File.OpenRead(mediaPath);
            const int maxChunk = 65_536;
            int chunk = (int)Math.Min(maxChunk, fs.Length);
            if (chunk <= 0)
            {
                return null;
            }

            var buf = new byte[chunk];
            ulong hash = (ulong)fs.Length;
            if (fs.Read(buf, 0, chunk) != chunk)
            {
                return null;
            }

            for (int i = 0; i + 8 <= chunk; i += 8)
            {
                hash += BitConverter.ToUInt64(buf, i);
            }

            fs.Seek(-chunk, SeekOrigin.End);
            if (fs.Read(buf, 0, chunk) != chunk)
            {
                return null;
            }

            for (int i = 0; i + 8 <= chunk; i += 8)
            {
                hash += BitConverter.ToUInt64(buf, i);
            }

            return hash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Media hash for a file: cache first (validated against size and mtime), computed and stored
    /// on a miss.
    /// </summary>
    /// <param name="mediaPath">Path to the video file.</param>
    /// <returns>Hash, or null.</returns>
    public string? GetMediaHash(string mediaPath)
    {
        try
        {
            var fi = new FileInfo(mediaPath);
            if (!fi.Exists)
            {
                return null;
            }

            long mtimeUnix = (long)(fi.LastWriteTimeUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            var cached = _cache.Lookup(mediaPath, fi.Length, mtimeUnix, TimeSpan.Zero, out _);
            if (cached != null)
            {
                return cached;
            }

            var computed = ComputeMediaHash(mediaPath);
            if (computed != null)
            {
                _cache.Store(mediaPath, computed, fi.Length, mtimeUnix);
            }

            return computed;
        }
        catch (Exception ex)
        {
            LogUtil.Detail(_logger, "[Sub Scribe-DB] media hash failed for {Path}: {Msg}", mediaPath, ex.Message);
            return null;
        }
    }

    // ------------------------------------------------------------ media (area 2)

    /// <summary>
    /// F-M512: the media kind that the STORE holds for this medium — true = series, false = movie,
    /// <c>null</c> = the row says nothing.
    /// <para>
    /// WHY THIS SOURCE IS PERMISSIBLE: <see cref="FileEntity.IsSeries"/> is the only place where
    /// an earlier run deposited the TMDb-corrected kind — <see cref="PatchMediaMetadata"/>
    /// writes it together with the identifiers, and <c>true</c> can only arise when season or
    /// episode were really resolved. The file resolution of the pipelines may override
    /// Jellyfin's type (UploadPipeline: file name, then TMDb); without this row the enqueuer would
    /// not see the overridden kind and would choose the family address at the wrong type.
    /// </para>
    /// <para>
    /// IT IS A QUERY, NOT A NETWORK ACCESS: a lookup via the primary key
    /// (<c>media.Id</c> = the media hash), no TMDb call, no file access — the hash comes from the
    /// caller. That is why the question may be asked per item in the scan.
    /// </para>
    /// <para>
    /// <c>false</c> CARRIES ONLY WITH EVIDENCE. The column is a <c>bool</c> without "unknown": every row
    /// that some run creates (<c>EnsureMedia</c> in the observation, <c>MarkSearched</c>, a
    /// page carrier) stands at <c>false</c>, without anyone ever having checked the kind. To read a series
    /// with such a row as a movie would be exactly the error that F-M512 closes — only
    /// the other way round. That is why the row counts as a movie only once a run has REALLY resolved it:
    /// then the IMDb/TMDb identifiers stand there (the same patch, the same call), and the kind is
    /// <c>false</c>, because it is no series. If both are missing, this method answers <c>null</c> —
    /// "rather one item too many" (F-M499/F-M509): the caller then falls back on Jellyfin's type.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Media hash (OSHash) of the medium; empty means "no medium known".</param>
    /// <returns>True for a series, false for a resolved movie, null when the row says nothing.</returns>
    public bool? MediaKindIsSeries(string? mediaHash)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return null;
        }

        var row = _db.Files.FindById(mediaHash);
        if (row == null)
        {
            return null;
        }

        // Season/episode are the second, independent evidence of the same statement — they exist only for
        // a series, and an inventory from older builds can carry them without IsSeries.
        if (row.IsSeries || row.Season is > 0 || row.Episode is > 0)
        {
            return true;
        }

        // Resolved and still no series: the identifiers prove the run, not the spelling.
        return !string.IsNullOrWhiteSpace(row.ImdbId) || !string.IsNullOrWhiteSpace(row.TmdbId)
            ? false
            : (bool?)null;
    }

    /// <summary>Ensures a media record exists and applies an optional patch.</summary>
    /// <param name="mediaHash">Media hash.</param>
    /// <param name="jellyfinItemId">Optional item id.</param>
    /// <param name="path">Optional path.</param>
    /// <param name="patch">Optional mutation.</param>
    /// <returns>The stored record.</returns>
    public FileEntity EnsureFile(string? mediaHash, string? jellyfinItemId = null, string? path = null, Action<FileEntity>? patch = null)
        => _db.EnsureFile(mediaHash, jellyfinItemId, path, patch);

    /// <summary>Reads a media record.</summary>
    /// <param name="mediaHash">Media hash.</param>
    /// <returns>Record or null.</returns>
    public FileEntity? GetMedia(string mediaHash) => _db.Files.FindById(mediaHash);

    // ------------------------------------------------- F-M517: the row via the PATH
    // The media hash is the identity of a row — but it is not always available: a file
    // that cannot (yet) be read (missing target of a symlink, permissions, a run that has not
    // re-hashed the file after writing a tag) delivers `GetMediaHash`
    // = null. The ROW still exists then, because an earlier run created it via its
    // hash and it carries its path. Exactly this row is uniquely addressable via `Path`.
    //
    // What is written is the same column (MsubMovieId/TvstShowId) — there is no second storage path,
    // only a second way to FIND the row. If the path is not unique (no row, or
    // several), NOTHING is written: no guessing happens here.

    /// <summary>
    /// F-M517: all media rows that carry this path — the basis of the path addressing.
    /// </summary>
    /// <param name="mediaPath">The path of the media file.</param>
    /// <returns>The rows; empty when none carries the path.</returns>
    public List<FileEntity> MediaAtPath(string? mediaPath)
    {
        if (string.IsNullOrWhiteSpace(mediaPath))
        {
            return new List<FileEntity>();
        }

        return _db.Files.FindWhere(m => m.Path == mediaPath);
    }

    /// <summary>
    /// F-M517: the movie number of the third source, read via the PATH — for the case that no
    /// media hash is known. Only a UNIQUE row answers; with several the store says
    /// nothing instead of choosing one of the rows.
    /// </summary>
    /// <param name="mediaPath">The path of the media file.</param>
    /// <returns>The stored number, or null.</returns>
    public string? MsubMovieIdAtPath(string? mediaPath)
    {
        var rows = MediaAtPath(mediaPath);
        return rows.Count == 1 ? rows[0].MsubMovieId : null;
    }

    /// <summary>
    /// F-M517: the show number of tvsubtitles, read via the PATH — the same rule as
    /// <see cref="MsubMovieIdAtPath"/>.
    /// </summary>
    /// <param name="mediaPath">The path of the media file.</param>
    /// <returns>The stored number, or null.</returns>
    public string? TvstShowIdAtPath(string? mediaPath)
    {
        var rows = MediaAtPath(mediaPath);
        return rows.Count == 1 ? rows[0].TvstShowId : null;
    }

    /// <summary>
    /// F-M517: writes the movie number of the third source to the medium — via the hash, otherwise via the
    /// path. The same column in both cases.
    /// </summary>
    /// <param name="mediaHash">Media hash, if known.</param>
    /// <param name="mediaPath">Path of the media file (the second address of the row).</param>
    /// <param name="movieId">The number of the movie at moviesubtitles.org.</param>
    /// <returns>How it was written — or <see cref="MediaNumberWrite.None"/>.</returns>
    public MediaNumberWrite SetMsubMovieId(string? mediaHash, string? mediaPath, int movieId)
        => SetMediaNumber(
            mediaHash,
            mediaPath,
            media => media.MsubMovieId = movieId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// F-M517: writes the show number of tvsubtitles to the medium — the same rule as
    /// <see cref="SetMsubMovieId"/>.
    /// </summary>
    /// <param name="mediaHash">Media hash, if known.</param>
    /// <param name="mediaPath">Path of the media file.</param>
    /// <param name="showId">The number of the show at tvsubtitles.net.</param>
    /// <returns>How it was written — or <see cref="MediaNumberWrite.None"/>.</returns>
    public MediaNumberWrite SetTvstShowId(string? mediaHash, string? mediaPath, int showId)
        => SetMediaNumber(
            mediaHash,
            mediaPath,
            media => media.TvstShowId = showId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// F-M892: removes a stored tvst show number that no longer carries our year.
    /// </summary>
    /// <param name="mediaHash">Media hash, if known.</param>
    /// <param name="mediaPath">Path of the media file.</param>
    /// <returns>How it was written — or <see cref="MediaNumberWrite.None"/>.</returns>
    public MediaNumberWrite ClearTvstShowId(string? mediaHash, string? mediaPath)
        => SetMediaNumber(mediaHash, mediaPath, media => media.TvstShowId = null);

    /// <summary>
    /// F-M769: the number that THIS medium has at a source — read via the hash, otherwise via the
    /// path, in the field that the source names (<c>tvst</c>, <c>mst</c>). This is the source-neutral path
    /// for the sentence "what the source has just resolved itself, we remember".
    /// </summary>
    /// <param name="mediaHash">Media hash, if known.</param>
    /// <param name="mediaPath">Path of the media file.</param>
    /// <param name="field">The field (<c>tvst</c> or <c>mst</c>).</param>
    /// <returns>The stored number, or null.</returns>
    public string? MediaNumberAt(string? mediaHash, string? mediaPath, string field)
    {
        if (string.IsNullOrEmpty(field))
        {
            return null;
        }

        FileEntity? zeile = string.IsNullOrEmpty(mediaHash) ? null : GetMedia(mediaHash!);
        if (zeile is null && MediaAtPath(mediaPath) is { Count: 1 } rows)
        {
            zeile = rows[0];
        }

        return zeile is null
            ? null
            : field switch
            {
                "tvst" => zeile.TvstShowId,
                "mst" => zeile.MsubMovieId,
                _ => null,
            };
    }

    /// <summary>
    /// F-M769: writes the number that a source resolved itself into its field — the same single
    /// write path as <see cref="SetTvstShowId"/> and <see cref="SetMsubMovieId"/>, only with the field name
    /// that the source names.
    /// </summary>
    /// <param name="mediaHash">Media hash, if known.</param>
    /// <param name="mediaPath">Path of the media file.</param>
    /// <param name="field">The field (<c>tvst</c> or <c>mst</c>).</param>
    /// <param name="number">The number.</param>
    /// <returns>How it was written — or <see cref="MediaNumberWrite.None"/>.</returns>
    public MediaNumberWrite SetMediaNumber(string? mediaHash, string? mediaPath, string field, int number)
    {
        string wert = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return field switch
        {
            "tvst" => SetMediaNumber(mediaHash, mediaPath, media => media.TvstShowId = wert),
            "mst" => SetMediaNumber(mediaHash, mediaPath, media => media.MsubMovieId = wert),
            _ => MediaNumberWrite.None,
        };
    }

    /// <summary>
    /// F-M517: the one write path for both numbers. Hash first (the row is then addressed
    /// by id), path as the second address — and only if exactly ONE row carries it.
    /// </summary>
    /// <param name="mediaHash">Media hash, if known.</param>
    /// <param name="mediaPath">Path of the media file.</param>
    /// <param name="write">The mutation (one column).</param>
    /// <returns>How it was written — or <see cref="MediaNumberWrite.None"/>.</returns>
    private MediaNumberWrite SetMediaNumber(string? mediaHash, string? mediaPath, Action<FileEntity> write)
    {
        ArgumentNullException.ThrowIfNull(write);

        if (!string.IsNullOrEmpty(mediaHash))
        {
            // The path comes along: a newly created row can afterwards also be found via it.
            EnsureFile(
                mediaHash,
                path: string.IsNullOrWhiteSpace(mediaPath) ? null : mediaPath,
                patch: write);
            return MediaNumberWrite.ByHash;
        }

        var rows = MediaAtPath(mediaPath);
        if (rows.Count == 1)
        {
            write(rows[0]);
            _db.Files.Upsert(rows[0]);
            LogUtil.Detail(_logger, "[Sub Scribe-DB] media number written by path {Path}", mediaPath);
            return MediaNumberWrite.ByPath;
        }

        // No hash, and the path is no address: no row, or several. Nothing is
        // written and nothing chosen here — the caller then tells the truth to the log.
        LogUtil.Detail(
            _logger,
            "[Sub Scribe-DB] media number NOT written: no media hash, and {Reason} ({Path})",
            rows.Count == 0 ? "no media row carries this path" : rows.Count + " media rows carry this path",
            mediaPath ?? "-");
        return MediaNumberWrite.None;
    }

    /// <summary>Removes a media record with its embedded tracks and sidecars.</summary>
    /// <param name="mediaHash">Media hash.</param>
    public void DeleteMediaAndSubtitles(string mediaHash)
    {
        _db.Tracks.DeleteMany(x => x.MediaHash == mediaHash);
        _db.Sidecars.DeleteMany(x => x.MediaHash == mediaHash);
        _db.Files.Delete(mediaHash);
    }

    /// <summary>
    /// F-M261: moves a media file's whole registry state from its old hash to its new one.
    /// <para>
    /// The OSHash covers size plus the first and last 64 KB, and a Matroska segment header carries
    /// its own size — so writing a language tag into a container changes the file's identity. Every
    /// row of that file is keyed by the hash (<c>media</c>, <c>embeds</c>, <c>sidecars</c>), and
    /// without this move the file would keep TWO identities: the rows under the old hash stay,
    /// because nothing prunes them — <see cref="PruneDeadMediaAndSubtitles"/> only removes a media
    /// row whose JELLYFIN ITEM is gone and the item is still there, and the path-based prune is
    /// never called. Measured on a real rewrite: two media rows for one file, same item id, same
    /// path, with the download marks and every embed row left on the dead one.
    /// </para>
    /// <para>
    /// The move is the union of both sides where they collide, and the OLD row wins: what stands
    /// under the old hash was earned by work on this same file, while a row under the new hash can
    /// only come from a run that already touched the rewritten file. Verdicts and observations are
    /// carried over unchanged — this is a rename, not a re-decision.
    /// </para>
    /// <para>
    /// Same hash on both sides is a no-op, and an empty hash is refused: a hash that could not be
    /// computed must never act as if it were one.
    /// </para>
    /// </summary>
    /// <param name="oldHash">Hash the file had before it was rewritten.</param>
    /// <param name="newHash">Hash the file has now.</param>
    /// <returns>Number of rows moved or merged.</returns>
    public int ReplaceMediaIdentity(string? oldHash, string? newHash)
    {
        if (string.IsNullOrEmpty(oldHash) || string.IsNullOrEmpty(newHash)
            || string.Equals(oldHash, newHash, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        int moved = 0;

        // 1. file — F-M671: the FILE KEEPS ITS IDENTIFIER. A new hash is a new property
        // of the same file, not a new file; the row is re-hung instead of replaced. If a
        // second row already carries the new hash (a run has seen the rewritten file before), that is
        // the same case twice — the younger row stays, its tracks move along.
        var alt = _db.Files.FindById(oldHash);
        if (alt == null)
        {
            // No row under the old hash: there is nothing to re-hang. A new hash without an old
            // row is a fresh start, not a rename.
            return 0;
        }

        var kollision = _db.Files.FindById(newHash);
        bool zusammenlegen = kollision != null && !ReferenceEquals(kollision, alt);

        if (!zusammenlegen)
        {
            // THE SAME ROW, new hash. F-M671: the identifier stays — a new hash is a new
            // property of the file, not a new file. The tracks and sidecars hang on the
            // FILE; their key (file, track) is untouched by the address.
            alt.OsHash = newHash;
            alt.LastSeen = DateTime.UtcNow;
            _db.Files.Upsert(alt);
            moved++;

            foreach (var spur in _db.Tracks.FindWhere(x => x.TrackId.StartsWith(alt.FileId)))
            {
                spur.MediaHash = newHash;
                _db.Tracks.Upsert(spur);
        InvalidateCaches();
                moved++;
            }

            foreach (var wagen in _db.Sidecars.FindWhere(x => x.TrackId.StartsWith(alt.FileId)))
            {
                wagen.MediaHash = newHash;
                _db.Sidecars.Upsert(wagen);
                moved++;
            }

            if (moved > 0)
            {
                RefreshMediaAggregates(newHash);
            }

            LogUtil.Detail(_logger, "[Sub Scribe-DB] file {FileId} re-hashed {Old} -> {New} ({Path})",
                alt.FileId, oldHash, newHash, alt.Path ?? "?");
            return moved;
        }

        // TWO ROWS CARRY THE SAME HASH AFTERWARDS: the old one (the state from before the rewrite) and
        // the row that a run already created for the rewritten file. The younger one stays —
        // it knows the file after the write. The tracks of the old one move under it; their
        // key is (file, track), and under a DIFFERENT file a track is a different track.
        kollision.JellyfinItemId ??= alt.JellyfinItemId;
        kollision.Path ??= alt.Path;
        kollision.FileName ??= alt.FileName;
        kollision.ImdbId ??= alt.ImdbId;
        kollision.TmdbId ??= alt.TmdbId;
        kollision.TvstShowId ??= alt.TvstShowId;
        kollision.MsubMovieId ??= alt.MsubMovieId;
        kollision.SdId ??= alt.SdId;
        kollision.LanguagesAvailable ??= alt.LanguagesAvailable;
        kollision.IsSeries |= alt.IsSeries;
        kollision.Season ??= alt.Season;
        kollision.Episode ??= alt.Episode;
        kollision.SubtitlesUploadedAt ??= alt.SubtitlesUploadedAt;
        // F-M951: merge the source notes of both rows — per source the younger one wins.
        kollision.LastSearchPerSource = MergePerSource(kollision.LastSearchPerSource, alt.LastSearchPerSource);
        kollision.LastSearchUtc ??= alt.LastSearchUtc;
        kollision.LastSearchLanguages ??= alt.LastSearchLanguages;
        kollision.LastSearchEmptyUtc ??= alt.LastSearchEmptyUtc;
        kollision.LastSeen = DateTime.UtcNow;
        _db.Files.Upsert(kollision);
        moved++;

        // F-M1056: the search for the tracks of ONE file asks the database (prefix of the TrackId).
        var zielSpuren = _db.Tracks.FindWhere(t => t.TrackId.StartsWith(kollision.FileId));
        var zielWagen = _db.Sidecars.FindWhere(s => s.TrackId.StartsWith(kollision.FileId));

        foreach (var spur in _db.Tracks.FindWhere(x => x.TrackId.StartsWith(alt.FileId)))
        {
            _db.Tracks.Remove(spur);
            moved++;

            // The same container track is already described under the new hash: a rewrite adds
            // no tracks, the position is the identity of the track WITHIN the file. The
            // younger row applies, the old one drops — nothing is lost that does not already stand there.
            if (zielSpuren.Any(t => t.SubPos == spur.SubPos))
            {
                continue;
            }

            // F-M676/F-M677: the track id carries its file, and the container holds the membership —
            // neither travels with a copy, it is pulled along below.
            string segment = ScribeIds.TrackPartOf(spur.TrackId);
            var kopie = new TrackEntity
            {
                TrackId = ScribeIds.TrackIdOf(kollision.FileId, segment),
                TrackNumber = spur.TrackNumber,
                MediaHash = newHash,
                SubPos = spur.SubPos,
                Language = spur.Language,
                HearingImpaired = spur.HearingImpaired,
                Forced = spur.Forced,
                ContentHash = spur.ContentHash,
                Status = spur.Status,
                Reason = spur.Reason,
                StatusAt = spur.StatusAt,
                Origin = spur.Origin,
                DetectionAttemptedAt = spur.DetectionAttemptedAt,
                DetectionOutcome = spur.DetectionOutcome,
                Created = spur.Created,
                LastSeen = spur.LastSeen,
            };

            // In the number range of the TARGET file the identifier is free only if it has not yet
            // been assigned there. The number range is per file; a number is never reused.
            if (string.IsNullOrEmpty(segment)
                || zielSpuren.Any(t => string.Equals(ScribeIds.TrackPartOf(t.TrackId), segment, StringComparison.Ordinal))
                || zielWagen.Any(w => string.Equals(ScribeIds.TrackPartOf(w.TrackId), segment, StringComparison.Ordinal)))
            {
                segment = ScribeIds.NewTrackId(id =>
                    zielSpuren.Any(t => string.Equals(ScribeIds.TrackPartOf(t.TrackId), id, StringComparison.Ordinal))
                    || zielWagen.Any(w => string.Equals(ScribeIds.TrackPartOf(w.TrackId), id, StringComparison.Ordinal)));
                kopie.TrackId = ScribeIds.TrackIdOf(kollision.FileId, segment);
            }

            if (TrackNumbers.IsTaken(zielSpuren, zielWagen, kopie.TrackNumber))
            {
                kopie.TrackNumber = TrackNumbers.NextFree(zielSpuren, zielWagen);
            }

            _db.Tracks.Upsert(kopie);
        InvalidateCaches();
            zielSpuren.Add(kopie);
        }

        foreach (var wagen in _db.Sidecars.FindWhere(x => x.TrackId.StartsWith(alt.FileId)))
        {
            _db.Sidecars.Remove(wagen);
            moved++;

            // The same content already lies under the target file: a sidecar is addressed by its text,
            // and the same text is the same sidecar. The old row drops.
            if (zielWagen.Any(w => string.Equals(w.ContentHash, wagen.ContentHash, StringComparison.Ordinal)))
            {
                continue;
            }

            string wagenSegment = ScribeIds.TrackPartOf(wagen.TrackId);
            var kopie = new SidecarEntity
            {
                TrackId = ScribeIds.SidecarIdOf(kollision.FileId, wagenSegment),
                TrackNumber = wagen.TrackNumber,
                MediaHash = newHash,
                ContentHash = wagen.ContentHash,
                FileName = wagen.FileName,
                Path = wagen.Path,
                Language = wagen.Language,
                HearingImpaired = wagen.HearingImpaired,
                Forced = wagen.Forced,
                Status = wagen.Status,
                Reason = wagen.Reason,
                StatusAt = wagen.StatusAt,
                Origin = wagen.Origin,
                ImdbId = wagen.ImdbId,
                TmdbId = wagen.TmdbId,
                IsSeries = wagen.IsSeries,
                Season = wagen.Season,
                Episode = wagen.Episode,
                Created = wagen.Created,
                LastSeen = wagen.LastSeen,
            };

            if (string.IsNullOrEmpty(wagenSegment)
                || zielSpuren.Any(t => string.Equals(ScribeIds.TrackPartOf(t.TrackId), wagenSegment, StringComparison.Ordinal))
                || zielWagen.Any(w => string.Equals(ScribeIds.TrackPartOf(w.TrackId), wagenSegment, StringComparison.Ordinal)))
            {
                wagenSegment = ScribeIds.NewTrackId(id =>
                    zielSpuren.Any(t => string.Equals(ScribeIds.TrackPartOf(t.TrackId), id, StringComparison.Ordinal))
                    || zielWagen.Any(w => string.Equals(ScribeIds.TrackPartOf(w.TrackId), id, StringComparison.Ordinal)));
                kopie.TrackId = ScribeIds.SidecarIdOf(kollision.FileId, wagenSegment);
            }

            if (TrackNumbers.IsTaken(zielSpuren, zielWagen, kopie.TrackNumber))
            {
                kopie.TrackNumber = TrackNumbers.NextFree(zielSpuren, zielWagen);
            }

            _db.Sidecars.Upsert(kopie);
            zielWagen.Add(kopie);
        }

        _db.Files.Remove(alt);

        if (moved > 0)
        {
            RefreshMediaAggregates(newHash);
        }

        LogUtil.Detail(_logger, "[Sub Scribe-DB] file identity {Old} -> {New} merged onto {FileId} ({Path})",
            oldHash, newHash, kollision.FileId, kollision.Path ?? "?");
        return moved;
    }

    /// <summary>Removes media records whose Jellyfin items no longer exist, with their subtitles.</summary>
    /// <param name="aliveItemIds">Ids still present in Jellyfin.</param>
    /// <returns>Counts of removed rows.</returns>
    public (int subtitles, int media) PruneDeadMediaAndSubtitles(IEnumerable<string> aliveItemIds)
    {
        var alive = aliveItemIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // F-M1060: an answer instead of objects — only the hash is needed.
        var dead = _db.Files.Project(m => new { m.JellyfinItemId, m.OsHash })
            .Where(m => !string.IsNullOrEmpty(m.JellyfinItemId) && !alive.Contains(m.JellyfinItemId!))
            .Select(m => m.OsHash ?? string.Empty)
            .ToList();

        int embeds = 0, sidecars = 0;
        foreach (var hash in dead)
        {
            embeds += _db.Tracks.DeleteMany(x => x.MediaHash == hash);
            sidecars += _db.Sidecars.DeleteMany(x => x.MediaHash == hash);
        }

        int media = dead.Count == 0 ? 0 : _db.Files.DeleteMany(x => dead.Contains(x.OsHash ?? string.Empty));
        return (embeds + sidecars, media);
    }

    /// <summary>Removes media records whose file is gone from disk, with their subtitles.</summary>
    /// <returns>Counts of removed rows.</returns>
    public (int subtitles, int media) PruneMissingPathMediaAndSubtitles()
    {
        // F-M1060: an answer instead of objects — only the hash is needed.
        var gone = _db.Files.Project(m => new { m.Path, m.OsHash })
            .Where(m => !string.IsNullOrEmpty(m.Path) && !File.Exists(m.Path!))
            .Select(m => m.OsHash ?? string.Empty)
            .ToList();

        int embeds = 0, sidecars = 0;
        foreach (var hash in gone)
        {
            embeds += _db.Tracks.DeleteMany(x => x.MediaHash == hash);
            sidecars += _db.Sidecars.DeleteMany(x => x.MediaHash == hash);
        }

        int media = gone.Count == 0 ? 0 : _db.Files.DeleteMany(x => gone.Contains(x.OsHash ?? string.Empty));
        return (embeds + sidecars, media);
    }

    // --------------------------------------------------- embedded tracks (area 2)

    /// <summary>
    /// Records an embedded track verdict. The key is (media hash, position), so re-marking the same
    /// stream always updates its own row.
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="subPos">ffmpeg stream position.</param>
    /// <param name="language">Language code.</param>
    /// <param name="hearingImpaired">HI/SDH variant.</param>
    /// <param name="status">One of <see cref="SubtitleStatus"/>.</param>
    /// <param name="contentHash">Content hash when the content was read.</param>
    /// <param name="reason">Rejection reason when rejected.</param>
    /// <param name="forced">F-M284: true when the track is forced (never counts as coverage).</param>
    /// <remarks>
    /// F-M670: the parameter <c>subdlId</c> is gone. The id that the verdict refers to
    /// stands as <c>SourceId</c>/<c>UploadId</c> on the track marker of the matrix — that is what the
    /// parameters <paramref name="subdlDownloadId"/> and <paramref name="subdlUploadId"/> are for.
    /// </remarks>
    public void MarkEmbed(string? mediaHash, int subPos, string language, bool hearingImpaired,
                          string status, string? contentHash = null, string? reason = null,
                          bool forced = false, string? subdlUploadId = null, string? tvSubtitlesUploadId = null,
                          string? subdlDownloadId = null, string? tvSubtitlesDownloadId = null,
                          DateTime? subdlUploadedAt = null, DateTime? tvSubtitlesUploadedAt = null,
                          string? moviesubtitlesDownloadId = null, string? moviesubtitlesUploadId = null,
                          DateTime? moviesubtitlesUploadedAt = null,
                          string? osUploadId = null, DateTime? osUploadedAt = null,
                          string? ssDownloadId = null)
    {
        // F-M557: the store keeps ISO (ENG), not the code of the source (EN).
        language = Language.LanguageMapper.Canonical(language) ?? language;
        if (string.IsNullOrEmpty(mediaHash) || subPos < 0)
        {
            return;
        }

        var datei = _db.EnsureFile(mediaHash);
        // F-M1053: the track lookup asks the database for hash and position, not for the area.
        var gefunden = _db.Tracks.FindOneWhere(x => x.MediaHash == mediaHash && x.SubPos == subPos);
        var existing = gefunden ?? new TrackEntity
        {
            MediaHash = mediaHash,
            SubPos = subPos
        };

        // F-M1104 (measured 19.12.2026 on jf-test): a track row NEWLY created here got no
        // TrackId. SubjectsAt looks up the subject of a marker via the prefix of the file — without an id it
        // found nothing, and the marker was written as "subjects=0 → NOTHING", although the log
        // reported "recorded right away". The consequence was exactly the case from prod: the receipt was
        // missing on the next run. The id belongs on the row as soon as the file exists.
        // F-M1107 (measured 19.12.2026 on prod): `TrackId` is the primary key of the row —
        // EF Core refuses every change to it ("part of a key and so cannot be modified"), and
        // exactly that killed the upload run. A legacy row without an identifier is therefore
        // deleted and created anew; a NEW row gets the identifier before insertion.
        if (string.IsNullOrEmpty(existing.TrackId))
        {
            var geschwister = _db.Tracks.FindWhere(t => t.MediaHash == mediaHash);
            string segment = ScribeIds.NewTrackId(id => geschwister.Any(t =>
                string.Equals(ScribeIds.TrackPartOf(t.TrackId), id, StringComparison.Ordinal)));
            // F-M1110 (measured 19.12.2026 on prod): the new row was tracked as a SECOND instance
            // of the same identifier — EF Core then aborts with "another instance with the same key
            // value is already being tracked", and the upload run dies at the first marker that
            // replaces a legacy row. That is why the identifier is looked up first: if the row already
            // exists in the context, IT is continued instead of a second one being created.
            string neueId = ScribeIds.TrackIdOf(datei.FileId, segment);
            if (gefunden is null)
            {
                existing = _db.Tracks.FindById(neueId) ?? existing;
                existing.TrackId = neueId;
            }
            else
            {
                _db.Tracks.Remove(gefunden);
                existing = _db.Tracks.FindById(neueId) ?? new TrackEntity
                {
                    TrackId = neueId,
                    MediaHash = mediaHash,
                    SubPos = subPos
                };
            }
        }

        existing.Language = language;
        existing.HearingImpaired = hearingImpaired;
        existing.Forced = forced;
        existing.Status = status;
        existing.Reason = reason;
        existing.StatusAt = DateTime.UtcNow;
        if (!string.IsNullOrEmpty(contentHash))
        {
            existing.ContentHash = contentHash;
        }

        // F-M488/F-M490/F-M507 — F-M668: the markers per source and direction no longer stand as columns
        // on this row, but as rows of the marker matrix (`Kind = track`/`track-hi`, anchor =
        // media hash). Writing happens exclusively there; there is no double write.
        // A track marker applies per (medium, source, language, variant, POSITION) — two tracks of the same
        // language are two markers (F-M669, before that the key boiled them down into one).
        // F-M672: THE ROW FIRST. The subject of a marker is the identifier of the track, and that arises with
        // this row — whoever writes the marker beforehand writes it to a track that does not yet
        // exist, and it silently drops out.
        _db.Tracks.Upsert(existing);
        InvalidateCaches();

        var media = _db.Files.FindById(mediaHash);
        // F-M669: the marker carries the POSITION of this track. Two tracks of the same language are two
        // markers; the position is that of the caller, not one derived from the row.
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.Subdl, language, hearingImpaired, subPos,
            subdlUploadedAt, subdlDownloadId, subdlUploadId);
        InvalidateCaches();
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.TvSubtitles, language, hearingImpaired, subPos,
            tvSubtitlesUploadedAt, tvSubtitlesDownloadId, tvSubtitlesUploadId);
        InvalidateCaches();
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.MovieSubtitles, language, hearingImpaired, subPos,
            moviesubtitlesUploadedAt, moviesubtitlesDownloadId, moviesubtitlesUploadId);
        InvalidateCaches();
        // F-M824 (operator instruction 30.11.2026: "When too uploaded must also for os an uploaded
        // mark in so that next time it does not do the same"): the fourth source gets its
        // mark like the three legacy sources — the store keeps marks per SOURCE (`MarkSources`), the mark
        // itself is source-independent. Before, nobody wrote it, because the legacy schema had only three
        // columns: a subtitle submitted to opensubtitles.com stayed open for the next run and
        // went out again.
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.OpenSubtitles, language, hearingImpaired, subPos,
            osUploadedAt, null, osUploadId);
        InvalidateCaches();
        // F-M838: the mark of the fifth source in the embedding branch — the same gap as in the sidecar branch.
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.Subsource, language, hearingImpaired, subPos,
            null, ssDownloadId, null);
        InvalidateCaches();

        RefreshMediaAggregates(mediaHash);
        LogUtil.Debug(_logger, "[Sub Scribe-DB] embed {Media}|{Pos} {Status} {Lang}", mediaHash, subPos, status, language);
    }

    /// <summary>
    /// F-M257: records what a track IS (language, HI at this position) without touching a verdict.
    /// <para>
    /// The embedded area's only writer used to be <see cref="MarkEmbed"/>, called exclusively by the
    /// upload pipeline — so on a default install (<c>UploadEnabled=false</c>) the area stayed empty
    /// and every registry reader of it answered from nothing. The seeder scans every item anyway and
    /// holds the streams in its hand; this method lets that fact be recorded where the readers look.
    /// </para>
    /// <para>
    /// A verdict, once written, is never overwritten here: <see cref="MarkEmbed"/> sets
    /// <c>Status</c>/<c>Reason</c> unconditionally, so calling it from an observer would erase an
    /// uploader's "uploaded"/"rejected" verdict with an observation. A fresh row is created as
    /// <see cref="SubtitleStatus.Observed"/>, which no terminality check counts.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="subPos">ffmpeg stream position.</param>
    /// <param name="language">Language code.</param>
    /// <param name="hearingImpaired">HI/SDH variant.</param>
    /// <param name="forced">F-M284: true when the track is forced (recorded, never coverage).</param>
    /// <returns>True when a row was created or its facts changed.</returns>
    public bool ObserveEmbed(string? mediaHash, int subPos, string language, bool hearingImpaired, bool forced = false)
    {
        // F-M557: the store keeps ISO (ENG), not the code of the source (EN).
        language = Language.LanguageMapper.Canonical(language) ?? language;
        if (string.IsNullOrEmpty(mediaHash) || subPos < 0)
        {
            return false;
        }

        // The parent row is CREATED here if absent, but not touched when it already exists. The old
        // form called EnsureMedia unconditionally, which stamps LastSeen and commits — once per
        // embedded track, so a file with 44 tracks paid 44 commits to record a fact it had already
        // recorded. Measured live (08.10.2026): 9 644 writes for 1 201 items and a store that ended
        // the pass with exactly the rows it started with (media 1 201 -> 1 201).
        // F-M1065: ask without keeping. The seeder sees EVERY file (1,697) and every track
        // (13,431) — tracked meant: the context held half the database until the end of the run.
        // Whoever only checks whether the row exists does not need it in the context; attaching happens
        // only when something is really written.
        if (_db.Files.CountWhere(f => f.FileId == mediaHash) == 0)
        {
            _db.EnsureFile(mediaHash);
        }

        var existing = _db.Tracks.FindOneWhereDetached(x => x.MediaHash == mediaHash && x.SubPos == subPos);

        // A verdict stands. The observer does not argue with it — that is the difference between
        // recording a fact and re-deciding one.
        if (existing != null && existing.Status != SubtitleStatus.Observed)
        {
            return false;
        }

        if (existing != null
            && string.Equals(existing.Language, language, StringComparison.OrdinalIgnoreCase)
            && existing.HearingImpaired == hearingImpaired
            && existing.Forced == forced)
        {
            return false; // already recorded, unchanged
        }

        var row = existing ?? new TrackEntity
        {
            MediaHash = mediaHash,
            SubPos = subPos
        };

        row.Language = language;
        row.HearingImpaired = hearingImpaired;
        row.Forced = forced;
        row.Status = SubtitleStatus.Observed;
        row.Reason = null;
        row.StatusAt = DateTime.UtcNow;

        _db.Tracks.Upsert(row);
        InvalidateCaches();
        RefreshMediaAggregates(mediaHash);
        LogUtil.Debug(_logger, "[Sub Scribe-DB] embed {Media}|{Pos} observed {Lang} (HI={Hi})",
            mediaHash, subPos, language, hearingImpaired);
        return true;
    }

    /// <summary>Reads one embedded track.</summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="subPos">ffmpeg stream position.</param>
    /// <returns>Track or null.</returns>
    public TrackEntity? GetEmbed(string? mediaHash, int subPos)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return null;
        }

        // F-M1020: via the index instead of per single access. The seeder asks for the same tracks
        // several times per episode; the single access searched the whole table every time.
        return TracksByHash().TryGetValue(mediaHash!, out var spuren)
            ? spuren.Find(x => x.SubPos == subPos)
            : null;
    }

    /// <summary>
    /// Records that language detection ran for this track and how it ended.
    /// <para>
    /// Deliberately NOT a <c>MarkEmbed</c> call: that one sets <c>Status</c>/<c>Reason</c>
    /// unconditionally, and a detection attempt is a fact about the WORK, not a verdict about the
    /// subtitle. Writing it through <c>MarkEmbed</c> would stamp <c>rejected</c> on the row, which
    /// the file-completeness arithmetic reads as terminal and would count as a settled track.
    /// Only the two detection fields are touched, everything else on the row is left as it is.
    /// </para>
    /// <para>
    /// A row that does not exist yet is created as <see cref="SubtitleStatus.Observed"/> with an
    /// empty language, exactly like an observation: the language is unknown, which is the truth.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="subPos">ffmpeg stream position.</param>
    /// <param name="outcome">One of <see cref="DetectionOutcome"/>.</param>
    /// <param name="language">Detected language when one was found, else null.</param>
    /// <param name="hearingImpaired">HI/SDH verdict for the track, when the caller knows it.</param>
    /// <returns>True when a row was created or changed.</returns>
    public bool MarkDetectionAttempt(string? mediaHash, int subPos, string outcome, string? language = null, bool hearingImpaired = false)
    {
        if (string.IsNullOrEmpty(mediaHash) || subPos < 0)
        {
            return false;
        }

        var row = _db.Tracks.FindOneWhere(x => x.MediaHash == mediaHash && x.SubPos == subPos);
        if (row == null)
        {
            var angelegteDatei = _db.EnsureFile(mediaHash, m => { });
            var geschwister = _db.Tracks.FindWhere(t => t.MediaHash == mediaHash);
            string segment = ScribeIds.NewTrackId(id => geschwister.Any(t =>
                string.Equals(ScribeIds.TrackPartOf(t.TrackId), id, StringComparison.Ordinal)));
            // F-M1110: the same identifier may be tracked only ONCE in the context — look it up first.
            row = _db.Tracks.FindById(ScribeIds.TrackIdOf(angelegteDatei.FileId, segment)) ?? new TrackEntity
            {
                TrackId = ScribeIds.TrackIdOf(angelegteDatei.FileId, segment), // F-M1104
                MediaHash = mediaHash,
                SubPos = subPos,
                Status = SubtitleStatus.Observed,
                StatusAt = DateTime.UtcNow
            };
        }

        bool changed = row.DetectionAttemptedAt == null
                       || !string.Equals(row.DetectionOutcome, outcome, StringComparison.OrdinalIgnoreCase)
                       || (language != null && !string.Equals(row.Language, language, StringComparison.OrdinalIgnoreCase));

        row.DetectionAttemptedAt = DateTime.UtcNow;
        row.DetectionOutcome = outcome;

        // A verdict already on the row outranks this observation: "uploaded" and "rejected" are
        // decisions about the subtitle, and a detection pass must not overwrite one.
        if (language != null && string.Equals(row.Status, SubtitleStatus.Observed, StringComparison.OrdinalIgnoreCase))
        {
            row.Language = language;
            row.HearingImpaired = hearingImpaired;
        }

        _db.Tracks.Upsert(row);
        InvalidateCaches();
        if (changed)
        {
            LogUtil.Debug(_logger, "[Sub Scribe-DB] embed {Media}|{Pos} detection {Outcome} {Lang}",
                mediaHash, subPos, outcome, language ?? "-");
        }

        return changed;
    }

    /// <summary>
    /// The stream positions of this file whose language detection has already run.
    /// <para>
    /// The gate asks this BEFORE touching the container: extraction plus classification is the
    /// expensive half, and a track the detector could not classify would otherwise be re-opened on
    /// every single scan. Keyed on the presence of the attempt, not on its outcome — a track that
    /// resolved successfully needs no second look either.
    /// </para>
    /// <para>
    /// The set is only as good as the identity it hangs from. A tag write rewrites the container,
    /// the hash changes, and the new hash has no rows yet, so the next scan legitimately retries.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Media hash.</param>
    /// <returns>Attempted positions.</returns>
    public HashSet<int> DetectedPositions(string? mediaHash)
    {
        var found = new HashSet<int>();
        if (string.IsNullOrEmpty(mediaHash))
        {
            return found;
        }

        foreach (var row in _db.Tracks.FindWhere(x => x.MediaHash == mediaHash))
        {
            if (row.DetectionAttemptedAt != null)
            {
                found.Add(row.SubPos);
            }
        }

        return found;
    }

    /// <summary>
    /// F-M977: the receipts of ONE episode — every sidecar row with a filled status
    /// <c>uploaded</c>, queried via series, season and episode instead of via a hash.
    /// <para>
    /// The row is the receipt: if something stands in it, the language is uploaded; if it is empty,
    /// it is not (operator rule 11.12.2026). The media hash is no good for that — the row hangs on the
    /// hash of the subtitle file, not on the hash of the MKV.
    /// </para>
    /// </summary>
    /// <param name="imdbId">Series.</param>
    /// <param name="season">Season.</param>
    /// <param name="episode">Episode.</param>
    /// <returns>The uploaded (language, HI) pairs of this episode.</returns>
    public List<(string Language, bool HearingImpaired)> UploadedPairsOfEpisode(string imdbId, int season, int episode)
    {
        if (string.IsNullOrWhiteSpace(imdbId) || season <= 0 || episode <= 0)
        {
            return new List<(string Language, bool HearingImpaired)>();
        }

        return _db.Sidecars.FindAll()
            .Where(x => string.Equals(x.ImdbId, imdbId, StringComparison.OrdinalIgnoreCase)
                        && x.Season == season
                        && x.Episode == episode
                        && string.Equals(x.Status, SubtitleStatus.Uploaded, StringComparison.OrdinalIgnoreCase)
                        && x.Forced != true
                        && !string.IsNullOrWhiteSpace(x.Language))
            .Select(x => (x.Language, x.HearingImpaired ?? false))
            .Distinct()
            .ToList();
    }

    /// <summary>All embedded tracks of a file, ordered by position.</summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <returns>Tracks.</returns>
    public List<TrackEntity> GetEmbeds(string? mediaHash)
        => string.IsNullOrEmpty(mediaHash)
            ? new List<TrackEntity>()
            : _db.Tracks.FindWhere(x => x.MediaHash == mediaHash).OrderBy(x => x.SubPos).ToList();

    /// <summary>
    /// F-M282: every subtitle datum the registry records for this file — embedded rows and sidecar
    /// rows, each with its own language and its own hearing-impaired flag.
    /// <para>
    /// This used to be <c>HearingImpairedLanguages</c>: a set of LANGUAGE CODES, answering "which
    /// languages have a variant". That projection is exactly what the paired model removes — a
    /// language-keyed answer cannot distinguish the regular file from its variant, so a caller asking
    /// "is the German variant here?" was told about German and the regular subtitle was fetched over
    /// the file already on disk.
    /// </para>
    /// <para>
    /// Both areas are consulted because a datum arrives either way: an embedded track the uploader or
    /// the observer stored (<c>MarkEmbed</c>, F-M257), or a sidecar the downloader fetched
    /// (<c>MarkDownloaded</c>).
    /// </para>
    /// <para>
    /// F-M256: the parameter is the media PATH, not the hash. Every caller holds a path, and this
    /// method resolved nothing: handing it a path where a hash was expected made every lookup miss,
    /// so it returned an empty set for a file whose rows existed and every language read as "HI
    /// absent". Measured on prod 30.09.2026: 14 items whose container already carried an embedded
    /// <c>SDH</c> track were searched again. The hash is resolved HERE, once, so no caller can pass
    /// the wrong kind of value again — the mistake is not repairable by a caller, it is impossible.
    /// </para>
    /// </summary>
    /// <param name="mediaPath">Path to the media file.</param>
    /// <returns>Pairs recorded for this file, from its embedded rows and its sidecar rows.</returns>
    public HashSet<SubtitleRef> RecordedPairs(string? mediaPath)
        => RecordedPairsByHash(GetMediaHash(mediaPath));

    /// <summary>
    /// F-M282: the pairs recorded under a known media hash.
    /// <para>
    /// Split out from the path-taking sibling so a caller that already holds the hash — or a
    /// host-free test whose media path does not exist on disk — can ask the same question without
    /// going through the oshash cache.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Media hash.</param>
    /// <returns>Pairs recorded for this hash.</returns>
    public HashSet<SubtitleRef> RecordedPairsByHash(string? mediaHash)
    {
        var found = new HashSet<SubtitleRef>();
        if (string.IsNullOrEmpty(mediaHash))
        {
            return found;
        }

        // F-M285: a row that does not STATE its flags is not reported as a datum. `null` is a gap,
        // not a "no" — reporting it would turn an unstated fact into a claim, and the caller reads
        // this set to decide what a file is known to carry.
        foreach (var row in GetEmbeds(mediaHash))
        {
            if (!string.IsNullOrWhiteSpace(row.Language)
                && row.HearingImpaired.HasValue && row.Forced.HasValue)
            {
                found.Add(new SubtitleRef(row.Language, row.HearingImpaired.Value, row.Forced.Value));
            }
        }

        foreach (var row in GetSidecars(mediaHash))
        {
            if (!string.IsNullOrWhiteSpace(row.Language)
                && row.HearingImpaired.HasValue && row.Forced.HasValue)
            {
                found.Add(new SubtitleRef(row.Language, row.HearingImpaired.Value, row.Forced.Value));
            }
        }

        return found;
    }

    /// <summary>
    /// F-M263: the languages recorded for a file's EMBEDDED tracks — read from the registry, not
    /// from the stream list.
    /// </summary>
    /// <remarks>
    /// The download pipeline's coverage check used to ask Jellyfin for the item's streams through
    /// `SidecarNaming.EmbeddedPresentLanguages`, and that answer is a CACHED snapshot: a container
    /// the seeder corrected in the same cycle still reports its OLD tag, so the language read as
    /// absent and the file was searched for a subtitle it demonstrably carries. The gate call in
    /// the pipeline existed only to paper over that with its own in-memory `_resolvedLanguages`,
    /// and it brought two defects with it (no hash pair, so no identity move; and a rewrite that no
    /// dry run stopped). With the gate gone from the pipeline, the record the SEEDER wrote is the
    /// authority — and unlike the stream list it is current, because the seeder wrote it from the
    /// gate's own verdict after the file was rewritten.
    /// <para>
    /// The hash is resolved from the path HERE, once — the same rule F-M256 established for
    /// <see cref="HearingImpairedLanguages"/>: every caller holds a path, and a method that expects
    /// a hash while being handed a path misses every lookup without a compiler error.
    /// </para>
    /// <para>
    /// Forced and bitmap tracks are excluded by the writers, not here: a forced track is not the
    /// film's subtitle (F-M246) and a bitmap track carries pixels (F-M257). Only rows that exist are
    /// read, and no row is written for a track the gate could not decide.
    /// </para>
    /// </remarks>
    /// <param name="mediaPath">Path to the media file.</param>
    /// <returns>Language codes recorded for embedded tracks.</returns>
    public HashSet<string> EmbeddedLanguages(string? mediaPath)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(mediaPath))
        {
            return found;
        }

        string? mediaHash = GetMediaHash(mediaPath);
        if (string.IsNullOrEmpty(mediaHash))
        {
            return found;
        }

        foreach (var language in GetEmbeds(mediaHash).Select(x => x.Language))
        {
            if (!string.IsNullOrEmpty(language))
            {
                found.Add(language);
            }
        }

        return found;
    }

    /// <summary>
    /// True when this exact stream position already reached a terminal state. Asked per position —
    /// never per language — because two streams of one file can share a language, and treating the
    /// language as the unit was what let one rejected stream block its siblings.
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="subPos">Stream position.</param>
    /// <returns>True when terminal.</returns>
    public bool IsEmbedTerminal(string? mediaHash, int subPos)
    {
        var track = GetEmbed(mediaHash, subPos);
        return track != null && (track.Status == SubtitleStatus.Uploaded || track.Status == SubtitleStatus.Rejected);
    }

    /// <summary>
    /// True when EVERY given position is terminal. Replaces the former ArePositionsSettled: the
    /// answer is derived from the outcome rows instead of a parallel set of "settled" marker rows.
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="positions">Stream positions to check.</param>
    /// <returns>True when all positions are terminal.</returns>
    public bool ArePositionsTerminal(string? mediaHash, IEnumerable<int> positions)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return false;
        }

        var need = positions.Where(p => p >= 0).Distinct().ToList();
        if (need.Count == 0)
        {
            return false;
        }

        var terminal = _db.Tracks
            .Find(x => x.MediaHash == mediaHash
                    && (x.Status == SubtitleStatus.Uploaded || x.Status == SubtitleStatus.Rejected))
            .Select(x => x.SubPos)
            .ToHashSet();

        return need.All(terminal.Contains);
    }

    /// <summary>
    /// F-M499: the same question as <see cref="ArePositionsTerminal"/>, but PER SOURCE. "Done" means
    /// here "done FOR THIS source": the terminal row alone reads <c>Status=Uploaded</c> and hence
    /// "uploaded somewhere" — measured on 15.11.2026 exactly that kept the seeder from putting the second
    /// source into the queue at all (27 SubDL uploads, afterwards "0 upload queued").
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="positions">Stream positions to check.</param>
    /// <param name="provider">The source in question.</param>
    /// <returns>True when all positions are terminal FOR THIS SOURCE.</returns>
    /// <summary>F-M1019: the question whether the positions are done.</summary>
    public bool ArePositionsTerminalFor(string? mediaHash, IEnumerable<int> positions, SubtitleProvider provider)
    {
        long takt = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            return ArePositionsTerminalForGemessen(mediaHash, positions, provider);
        }
        finally
        {
            _terminalTicks += System.Diagnostics.Stopwatch.GetTimestamp() - takt;
            _terminalN++;
        }
    }

    private bool ArePositionsTerminalForGemessen(string? mediaHash, IEnumerable<int> positions, SubtitleProvider provider)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return false;
        }

        var need = positions.Where(p => p >= 0).Distinct().ToList();
        if (need.Count == 0)
        {
            return false;
        }

        return need.All(p => IsEmbedTerminalFor(mediaHash, p, provider));
    }

    /// <summary>
    /// F-M499: is this track done FOR THIS source? Two answers count, and only one of them is
    /// quellenabhaengig:
    /// <para>
    /// (1) <c>rejected</c> applies to EVERY source — the rejection is a verdict on the subtitle
    /// (structure, runtime, language check), not on the endpoint, and is written before every source
    /// choice. Reading it per source here would keep the track open for the other source
    /// forever. (2) Everything else comes from the source's own mark (F-M488/F-M490) — asked via
    /// <see cref="IsUploadedTo"/>, so that there is only ONE reading rule for "this source has it".
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="subPos">Stream position.</param>
    /// <param name="provider">The source in question.</param>
    /// <returns>True when this source has nothing left to do for this track.</returns>
    public bool IsEmbedTerminalFor(string? mediaHash, int subPos, SubtitleProvider provider)
    {
        var track = GetEmbed(mediaHash, subPos);
        if (track == null)
        {
            return false;
        }

        if (track.Status == SubtitleStatus.Rejected)
        {
            return true;
        }

        // F-M500 (operator instruction 15.11.2026: "Origin subdl: never back to subdl, never to tvst"):
        // a known FIND is not uploaded anywhere — neither back to its own source nor to the other. For
        // EVERY source this track is thereby done; otherwise the seeder would put it up again in every run
        // and the pipeline could never get rid of its verdict. Cost: one row access (sidecar by hash).
        if (!string.IsNullOrEmpty(track.ContentHash) && GetOrigin(track.ContentHash).Origin is not null)
        {
            return true;
        }

        // F-M728 (operator decision 24.11.2026: "Code: an mst rejection … closes the track
        // permanently"): the remembered NO of a source (F-M605/F-M609) closes the track for EXACTLY
        // this source. Until now only the sending wrote it — the rejection prevented the second
        // call, but the track stayed open: every file reported "14 of 37 track(s) open" and was
        // extracted again in EVERY run and read out in an ffmpeg pass (measured 24.11.2026 on
        // "Resident.Evil.2026": 06:30, 08:12, 09:04, 09:52 with 37 tracks each, 112 DUE rows, 0 uploads).
        // The other source stays open — the no applies only to the one that said it.
        if (SourceRefusalStore.RefusedAtPosition(mediaHash, track.SubPos, provider, track.ContentHash, out _))
        {
            return true;
        }

        // T786 / F-M1215 / BRIEF-absage-grund-egal (operator decision 30.12.2026):
        // a remembered substantive refusal of this source on any track/position of this file
        // makes every position of this file terminal for this source, regardless of subPos,
        // language tag, content signature or reason wording (measured: 34× "the film id is not usable
        // for an upload (no form on add.php?tvid=…)", 12× film-source-id-not-usable, 7× second-source-no-language).
        // Pauses (TitleFailureStore, NoVerdict, accepted-without-id ladder) are not refusals and stay
        // in their own stores.
        if (SourceRefusalStore.RefusedForFile(mediaHash, provider))
        {
            return true;
        }

        // F-M1215 addendum (operator decision 29.12.2026, measured on "The.Sheep.Detectives…": a HY-tagged
        // track whose text was already uploaded as EST stayed open because the position check asked HYE
        // and saw empty). If THIS source already holds this content under any language or position, the
        // track is terminal for this source; the per-source rule from F-M500/F-M668 stays intact, so the
        // other source keeps its own attempt.
        if (!string.IsNullOrEmpty(track.ContentHash) && IsContentUploadedFor(track.ContentHash, provider))
        {
            return true;
        }

        // F-M1215 (operator decision 29.12.2026: "A closed title lock must close every position for this source"):
        // the title lock (F-M608/F-M771) and the spent no-id ladder (F-M1192) close the whole film or show
        // for this source, no matter which track is asked. This catches the chain where a sidecar refusal
        // was stored under the loose position (subPos=-1) while the head asks the embedded position:
        // the title lock is the same for both, so the position is terminal without touching the key path.
        if (IsTitleClosedForSource(mediaHash, provider))
        {
            return true;
        }

        // F-M669: the track IS a position — what is asked is ITS marker, not that of any other
        // track of the same language.
        return IsUploadedToPosition(mediaHash, track.SubPos, track.Language, track.HearingImpaired ?? false, provider);
    }

    /// <summary>
    /// F-M1215: a title failure closed the whole title for this source (F-M608/F-M771), or the
    /// no-id ladder has run out (F-M1192). Then every position of this film/show is terminal for
    /// this source — the lock hangs on the title id (IMDb, otherwise TMDb), not on the content.
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="provider">The source in question.</param>
    /// <returns>True when the title is closed for this source.</returns>
    private bool IsTitleClosedForSource(string? mediaHash, SubtitleProvider provider)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return false;
        }

        var media = GetMedia(mediaHash);
        if (media == null)
        {
            return false;
        }

        string? titleId = !string.IsNullOrWhiteSpace(media.ImdbId) ? media.ImdbId : media.TmdbId;
        if (string.IsNullOrWhiteSpace(titleId))
        {
            return false;
        }

        string source = Provenance.Name(provider);
        return TitleFailureStore.IsClosed(source, titleId, out _)
            || TitleFailureStore.GivenUpWithoutId(source, titleId);
    }

    /// <summary>
    /// True when this (file, language, HI) pair already went up. Pair-level by design: it answers
    /// "do I still need to upload this language for this file", which is what the self-echo guard
    /// and the collector ask. Individual stream verdicts are read per position instead.
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="language">Language code.</param>
    /// <param name="hearingImpaired">HI variant.</param>
    /// <returns>True when an uploaded stream of that pair exists.</returns>
    public bool IsUploaded(string? mediaHash, string language, bool hearingImpaired = false)
    {
        // F-M557: the store keeps ISO (ENG), not the code of the source (EN).
        language = Language.LanguageMapper.Canonical(language) ?? language;
        if (string.IsNullOrEmpty(mediaHash))
        {
            return false;
        }

        return _db.Tracks.Exists(x => x.MediaHash == mediaHash
            && x.Language == language
            && x.HearingImpaired == hearingImpaired
            && x.Status == SubtitleStatus.Uploaded);
    }

    /// <summary>
    /// F-M489: does THIS source already have this subtitle? Answered from the source's own upload mark
    /// (F-M488) — not from <see cref="SubtitleStatus.Uploaded"/>, which says "uploaded somewhere" and
    /// would let one source's upload block the other.
    /// <para>
    /// A row from before schema 11 had no own mark; its SubDL id (the old <c>SubdlId</c> column) plus the
    /// uploaded status was the only trace. F-M670: that id now lives in the matrix — the takeover put it
    /// into <c>UploadId</c>, which closes the mark — so the column branch is gone and nothing needs it.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="language">Language code.</param>
    /// <param name="hearingImpaired">HI flag of the pair.</param>
    /// <param name="provider">The source in question.</param>
    /// <returns>True when that source already has the subtitle.</returns>
    /// <summary>
    /// F-M1020: memo list for the question "does this source have that already?". The seeder poses it several
    /// times during a scan for the same track — measured 100 ms per call with 378 calls. The
    /// memo list lives as long as this access (one scan) and is cleared on every write of this
    /// access, so that it never overtakes a marker that was just written.
    /// </summary>
    private readonly System.Collections.Generic.Dictionary<string, bool> _uploadedMemo = new(StringComparer.Ordinal);

    /// <summary>F-M1020: clears the memo list (after writes).</summary>
    private void MemoLeeren() => _uploadedMemo.Clear();

    /// <summary>F-M1020: discard both caches as soon as this access writes something.</summary>
    private void InvalidateCaches()
    {
        _uploadedMemo.Clear();
        _tracksByHash = null;
    }

    public bool IsUploadedTo(string? mediaHash, string language, bool hearingImpaired, SubtitleProvider provider)
    {
        string schluessel = (mediaHash ?? string.Empty) + "|" + language + "|" + (hearingImpaired ? "1" : "0") + "|" + (int)provider;
        if (_uploadedMemo.TryGetValue(schluessel, out bool gemerkt))
        {
            return gemerkt;
        }

        bool ergebnis = IsUploadedToGemessen(mediaHash, language, hearingImpaired, provider);
        _uploadedMemo[schluessel] = ergebnis;
        return ergebnis;
    }

    private bool IsUploadedToGemessen(string? mediaHash, string language, bool hearingImpaired, SubtitleProvider provider)
    {
        // F-M557: the store keeps ISO (ENG), not the code of the source (EN).
        language = Language.LanguageMapper.Canonical(language) ?? language;
        if (string.IsNullOrEmpty(mediaHash))
        {
            return false;
        }

        // F-M507 (operator requirement 15.11.2026: "Before we upload wrong languages, we upload
        // nothing"): a source without an UPLOAD path never holds anything. Without this row it would fall
        // into the SubDL branch below and report its marks as its own — "this source already has it" for a
        // path that does not exist.
        if (!Api.Endpoints.SubtitleEndpointCatalog.HasUploadPath(provider))
        {
            return false;
        }

        // F-M668: THE mark of this source is a row of the matrix (`track` or `track-hi`), not a
        // column on the row. It is closed as soon as a timestamp OR a submission id hangs
        // on it — a bare fetch id proves a find, not a submission.
        // F-M669: this is the PAIR question (any position of this pair). It remains for callers
        // without a position — sidecar lists, content questions. A track asks `IsUploadedToPosition`.
        if (SourceStore.TrackMark(_db, mediaHash, Quelle(provider), language, hearingImpaired).IsClosed)
        {
            return true;
        }

        // F-M670: the legacy evidence "Status=uploaded plus SubdlId" (schema 11, F-M489) needs no own
        // branch any more — the migration has brought every such id into the matrix (`UploadId`, hence
        // closed). A column read here would be a second read path onto a column
        // that no longer exists.
        return false;
    }

    /// <summary>
    /// F-M669: does THIS source already have the track at THIS POSITION? The same rule as
    /// <see cref="IsUploadedTo"/> — closed as soon as a timestamp or a submission id hangs on the
    /// marker —, but with the position in the key. Two tracks of the same language are two markers;
    /// uploading the one says nothing about the other.
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="subPos">Stream position (see <see cref="SourceStore.PositionOf"/>).</param>
    /// <param name="language">Language code.</param>
    /// <param name="hearingImpaired">HI flag of the track.</param>
    /// <param name="provider">The source in question.</param>
    /// <returns>True when that source already has this position.</returns>
    public bool IsUploadedToPosition(
        string? mediaHash, int subPos, string language, bool hearingImpaired, SubtitleProvider provider)
    {
        // F-M557: the store keeps ISO (ENG), not the code of the source (EN).
        language = Language.LanguageMapper.Canonical(language) ?? language;
        if (string.IsNullOrEmpty(mediaHash) || subPos < SourceStore.SidecarPosition)
        {
            return false;
        }

        // F-M507: a source without an UPLOAD path never holds anything — the same row as in IsUploadedTo.
        if (!Api.Endpoints.SubtitleEndpointCatalog.HasUploadPath(provider))
        {
            return false;
        }

        if (SourceStore.TrackMarkAt(_db, mediaHash, Quelle(provider), language, hearingImpaired, subPos).IsClosed)
        {
            return true;
        }

        // F-M1108 (operator 19.12.2026: "adapt the old working state again"):
        // read the same receipt as a PAIR too — medium, language, variant, source. That is the rule
        // from before schema 20; without it the run writes the marker at the pair and the skip question
        // does not see it, so the same subtitle would go out again on the next run.
        if (SourceStore.TrackMark(_db, mediaHash, Quelle(provider), language, hearingImpaired).IsClosed)
        {
            return true;
        }

        // F-M670: no legacy evidence from an id column any more — the migration has lifted it into the matrix
        // (siehe IsUploadedTo).
        return false;
    }

    /// <summary>
    /// F-M1225: for a language/variant pair, return the first source that demonstrably holds it
    /// and its mark. The caller uses this to copy the receipt to another position (self-echo closure).
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="language">Language code.</param>
    /// <param name="hearingImpaired">HI flag of the track.</param>
    /// <param name="isSeries">Film or series — used to skip sources that do not serve this kind.</param>
    /// <param name="subPos">Optional position; when present the position marker is checked first,
    /// then the pair marker as a fallback.</param>
    /// <returns>The source and mark, or (null, empty mark) when no source holds the pair.</returns>
    public (SubtitleProvider? Provider, Mark Mark) HoldingSourceAndMark(
        string? mediaHash, string language, bool hearingImpaired, bool isSeries, int? subPos = null)
    {
        language = Language.LanguageMapper.Canonical(language) ?? language;
        if (string.IsNullOrEmpty(mediaHash))
        {
            return (null, Mark.Empty(SourceStore.Subdl, MarkKind.Track));
        }

        foreach (var seat in Sources.SourceRegistry.Seats)
        {
            if (!seat.CanUpload || !seat.Serves(isSeries))
            {
                continue;
            }

            if (Api.Endpoints.Provenance.Provider(seat.Key) is not { } provider)
            {
                continue;
            }

            if (!Api.Endpoints.SubtitleEndpointCatalog.HasUploadPath(provider))
            {
                continue;
            }

            string sourceName = SourceOrder.KeyOf(provider);
            Mark candidate = SourceStore.TrackMarkAt(
                _db, mediaHash, sourceName, language, hearingImpaired, subPos ?? SourceStore.SidecarPosition);
            if (candidate.IsClosed)
            {
                return (provider, candidate);
            }

            // F-M1108: a loose sidecar has no position; the pair mark is the evidence.
            // Also, a pack-level mark may already exist even though the position-level mark does not.
            if (subPos is not null)
            {
                candidate = SourceStore.TrackMark(_db, mediaHash, sourceName, language, hearingImpaired);
                if (candidate.IsClosed)
                {
                    return (provider, candidate);
                }
            }
        }

        return (null, Mark.Empty(SourceStore.Subdl, MarkKind.Track));
    }

    /// <summary>F-M668: the source name of a marker — the same values that the matrix keeps in the field <c>Source</c>.</summary>
    /// <param name="provider">The source.</param>
    /// <returns>The source's mark name.</returns>
    /// <summary>
    /// F-M769: is this the main search? For the F-M500 rule ("an `uploaded` row without a source marker
    /// comes from the time BEFORE the multi-source chain and hence from the main search") that is the right
    /// question — it is answered via the capability, not via the name.
    /// </summary>
    /// <param name="provider">The source.</param>
    /// <returns>True when this source is the main search.</returns>
    private static bool IstHauptsuche(SubtitleProvider provider)
        => Sources.SourceRegistry.Seat(Sources.SourceSwitches.KeyOf(provider))?.IsMainSearch ?? false;

    private static string Quelle(SubtitleProvider provider)
        => Sources.SourceRegistry.Seat(Sources.SourceSwitches.KeyOf(provider))?.Key
            ?? SourceStore.MovieSubtitles;

    /// <summary>
    /// F-M668/F-M653: the submission id that this source left on this track — the identifier
    /// with which a merged single upload can be deleted later. It stands on the track marker
    /// of the matrix; null means "the answer named none".
    /// </summary>
    /// <param name="mediaHash">Media hash of the file.</param>
    /// <param name="language">Language of the track.</param>
    /// <param name="hearingImpaired">HI variant of the track.</param>
    /// <param name="provider">The source whose submission id is asked for.</param>
    /// <returns>The id of the submission, or null.</returns>
    public string? UploadIdFor(string? mediaHash, string language, bool hearingImpaired, SubtitleProvider provider)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return null;
        }

        string id = SourceStore.TrackMark(_db, mediaHash, Quelle(provider), language, hearingImpaired).UploadId is { Length: > 0 } upload
            ? upload
            : string.Empty;
        return id.Length == 0 ? null : id;
    }

    /// <summary>
    /// F-M668: has ANY source closed this pair? The question that a row without its own
    /// source marker needs (F-M500) — without it "uploaded, source unknown" would no longer be readable.
    /// </summary>
    /// <param name="mediaHash">The media hash of the file.</param>
    /// <param name="language">The language of the pair.</param>
    /// <param name="hearingImpaired">The HI variant of the pair.</param>
    /// <returns>True when at least one source has closed the pair.</returns>
    private bool AnySourceClosed(string? mediaHash, string language, bool hearingImpaired)
        => SourceStore.MarkSources.Any(quelle =>
            SourceStore.TrackMark(_db, mediaHash, quelle, language, hearingImpaired).IsClosed);

    /// <summary>
    /// Recorded rejection reason for a specific embedded stream position, else null.
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="subPos">Stream position.</param>
    /// <returns>Reason or null.</returns>
    public string? EmbedRejectedReason(string? mediaHash, int subPos)
    {
        var track = GetEmbed(mediaHash, subPos);
        return track?.Status == SubtitleStatus.Rejected ? track.Reason : null;
    }

    /// <summary>
    /// Number of distinct (language, HI) pairs a VERDICT was recorded for.
    /// <para>
    /// F-M257: observations (<see cref="SubtitleStatus.Observed"/>) are deliberately NOT counted.
    /// The seeder uses this number against the pairs a file needs; counting observation rows would
    /// make the set look complete on the strength of "we looked at the stream" and the item would
    /// never be queued for upload again — the observer would have silently cancelled the uploader's
    /// work.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <returns>Count of distinct pairs with a verdict.</returns>
    public int CountKnownPairs(string? mediaHash)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return 0;
        }

        return _db.Tracks.Find(x => x.MediaHash == mediaHash
                && (x.Status == SubtitleStatus.Uploaded || x.Status == SubtitleStatus.Rejected))
            .Select(x => x.Language + "|" + x.HearingImpaired)
            .Distinct()
            .Count();
    }

    /// <summary>
    /// F-M499: like <see cref="CountKnownPairs"/>, but PER SOURCE. A pair counts as known when it is
    /// REJECTED (source-neutral, see <see cref="IsEmbedTerminalFor"/>) or when THIS source has its
    /// own marker on it. The source-blind version reads <c>Status=Uploaded</c> and thereby lets
    /// a SubDL upload make the second source appear as "done".
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="provider">The source in question.</param>
    /// <returns>Count of distinct pairs this source is done with.</returns>
    /// <summary>
    /// F-M1018: the tracks of a file, built once per registry access as a directory. Before,
    /// a <c>Find</c> over ALL tracks (~35,000 rows) ran per call — with around 16,000 calls
    /// per scan that was the rest of the 149 seconds in the source check.
    /// </summary>
    private System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<TrackEntity>>? _tracksByHash;

    /// <summary>
    /// F-M1072: the index lives for one run. It holds every track in a second structure; if it
    /// stays, it holds the rows of all generations — measured, five copies of the track table.
    /// </summary>
    public void ForgetIndexes()
    {
        _tracksByHash = null;
    }

    private System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<TrackEntity>> TracksByHash()
    {
        var map = _tracksByHash;
        if (map != null)
        {
            return map;
        }

        map = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<TrackEntity>>(StringComparer.OrdinalIgnoreCase);
        foreach (var zeile in _db.Tracks.ReadOnlySnapshot())
        {
            if (string.IsNullOrEmpty(zeile.MediaHash))
            {
                continue;
            }

            if (!map.TryGetValue(zeile.MediaHash, out var liste))
            {
                liste = new System.Collections.Generic.List<TrackEntity>();
                map[zeile.MediaHash] = liste;
            }

            liste.Add(zeile);
        }

        _tracksByHash = map;
        return map;
    }

    /// <summary>F-M1019: the question how many pairs are known.</summary>
    public int CountKnownPairsFor(string? mediaHash, SubtitleProvider provider)
    {
        long takt = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            return CountKnownPairsForGemessen(mediaHash, provider);
        }
        finally
        {
            _pairsTicks += System.Diagnostics.Stopwatch.GetTimestamp() - takt;
            _pairsN++;
        }
    }

    private int CountKnownPairsForGemessen(string? mediaHash, SubtitleProvider provider)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return 0;
        }

        return (TracksByHash().TryGetValue(mediaHash, out var dateisSpuren) ? dateisSpuren : new System.Collections.Generic.List<TrackEntity>())
            .Where(x => x.Status == SubtitleStatus.Rejected
                || IsUploadedTo(mediaHash, x.Language, x.HearingImpaired ?? false, provider))
            .Select(x => x.Language + "|" + x.HearingImpaired)
            .Distinct()
            .Count();
    }

    /// <summary>
    /// Lists uploaded embedded tracks, newest verdict first.
    /// </summary>
    /// <returns>Uploaded tracks.</returns>
    /// <summary>
    /// F-M416 (operator order 02.11.2026): the episodes of a season the store knows with THIS
    /// language. Completeness is a property of the language, not of the season — a season can be
    /// complete for EN and incomplete for DE because two episodes carry no German track. The answer
    /// comes from the state, so it is available before anything is extracted.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="language">Language code.</param>
    /// <param name="hearingImpaired">HI/SDH variant.</param>
    /// <returns>The episode numbers, unordered.</returns>
    /// <summary>
    /// F-M417: the languages the store knows for a season — the input the plan needs to ask the
    /// cheap questions first (pack already up? language complete?) before it looks at release names.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <returns>Language and HI variant, unordered.</returns>
    /// <summary>
    /// F-M575: **all** languages of all seasons in ONE access. The single question
    /// (<see cref="LanguagesInSeason"/>) runs over all subtitle rows of the store every time —
    /// with 125 seasons that is 125 full passes. This version reads the two tables once and
    /// groups them in memory; measured, that is 1,415 file rows and 9,385 subtitle rows (4.7 MB
    /// store), hence a blink instead of minutes.
    /// </summary>
    /// <returns>Languages per (series, season).</returns>
    public Dictionary<(string ImdbId, int Season), HashSet<(string Language, bool HearingImpaired)>> LanguagePairsBySeason()
    {
        var staffelVon = new Dictionary<string, (string ImdbId, int Season)>(StringComparer.Ordinal);
        foreach (var media in _db.Files.Find(m => true))
        {
            if (!string.IsNullOrEmpty(media.OsHash) && !string.IsNullOrWhiteSpace(media.ImdbId)
                && media.Season is { } staffelNr && staffelNr >= 1)
            {
                staffelVon[media.OsHash!] = (media.ImdbId!, staffelNr);
            }
        }

        var karte = new Dictionary<(string, int), HashSet<(string, bool)>>();
        // F-M1060: an answer instead of objects — 13,431 tracks in the context for three fields.
        foreach (var embed in _db.Tracks.Project(x => new { x.MediaHash, x.Language, x.HearingImpaired }))
        {
            if (embed.MediaHash is null || string.IsNullOrEmpty(embed.Language)
                || !staffelVon.TryGetValue(embed.MediaHash, out var staffel))
            {
                continue;
            }

            if (!karte.TryGetValue(staffel, out var paare))
            {
                paare = new HashSet<(string, bool)>();
                karte[staffel] = paare;
            }

            paare.Add((
                Language.LanguageMapper.Canonical(embed.Language) ?? embed.Language.ToUpperInvariant(),
                embed.HearingImpaired ?? false));
        }

        return karte;
    }

    /// <summary>
    /// F-M575: **all** pack pairs of all seasons in ONE access — the counterpart to
    /// <see cref="PacksInSeason"/>.
    /// </summary>
    /// <returns>Packed (language, HI) pairs per (series, season).</returns>
    public Dictionary<(string ImdbId, int Season), HashSet<(string Language, bool HearingImpaired)>> PacksBySeason()
    {
        var karte = new Dictionary<(string, int), HashSet<(string, bool)>>();

        // F-M668: the verdict stands in the matrix (Kind = pack); the `packs` row carries only the
        // members. What is read is the matrix — a refusal is no pack (F-M644).
        foreach (var (pack, marke) in SourceStore.PackMarks(_db, null))
        {
            if (string.IsNullOrWhiteSpace(pack.ImdbId) || pack.Season is not > 0)
            {
                continue;
            }

            // F-M644: a rejected row is no pack — otherwise the refusal would have carried the season for
            // ever as "packed", and a changed content would never have been tried again.
            if (!string.IsNullOrWhiteSpace(marke.RefusalReason) || !marke.IsClosed)
            {
                continue;
            }

            var schluessel = (pack.ImdbId, pack.Season);
            if (!karte.TryGetValue(schluessel, out var paare))
            {
                paare = new HashSet<(string, bool)>();
                karte[schluessel] = paare;
            }

            paare.Add((SourceStore.Normalise(pack.Language), pack.HearingImpaired ?? false));
        }

        return karte;
    }

    /// <summary>
    /// F-M643 (operator specification 20.11.2026): the same map, but for ONE source. Since tvsubtitles.net
    /// builds packs as well, the unfiltered map answers the question wrongly: it also names pairs
    /// that are packed only at the OTHER source — the tvst plan would then have held a season for done
    /// for which tvst never saw a container.
    /// </summary>
    /// <param name="source">The source whose packs are meant (<see cref="PackEntity.SubdlSource"/> or <see cref="PackEntity.TvSubtitlesSource"/>).</param>
    /// <returns>Packed (language, HI) pairs per (series, season), this source only.</returns>
    public Dictionary<(string ImdbId, int Season), HashSet<(string Language, bool HearingImpaired)>> PacksBySeason(string source)
    {
        var karte = new Dictionary<(string, int), HashSet<(string, bool)>>();
        string gesucht = string.IsNullOrWhiteSpace(source) ? PackEntity.SubdlSource : source;
        foreach (var (pack, marke) in SourceStore.PackMarks(_db, gesucht))
        {
            if (string.IsNullOrWhiteSpace(pack.ImdbId) || pack.Season is not > 0)
            {
                continue;
            }

            // F-M644: a rejected row is no pack — otherwise the refusal would have carried the season for
            // ever as "packed", and a changed content would never have been tried again.
            if (!string.IsNullOrWhiteSpace(marke.RefusalReason) || !marke.IsClosed)
            {
                continue;
            }

            var schluessel = (pack.ImdbId, pack.Season);
            if (!karte.TryGetValue(schluessel, out var paare))
            {
                paare = new HashSet<(string, bool)>();
                karte[schluessel] = paare;
            }

            paare.Add((SourceStore.Normalise(pack.Language), pack.HearingImpaired ?? false));
        }

        return karte;
    }

    public List<(string Language, bool HearingImpaired)> LanguagesInSeason(string? imdbId, int season)
    {
        if (string.IsNullOrWhiteSpace(imdbId))
        {
            return new List<(string, bool)>();
        }

        var episodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var media in _db.Files.Find(m => m.ImdbId == imdbId && m.Season == season))
        {
            if (!string.IsNullOrEmpty(media.OsHash))
            {
                episodes.Add(media.OsHash!);
            }
        }

        var seen = new HashSet<(string, bool)>();
        foreach (var embed in _db.Tracks.Project(x => new { x.MediaHash, x.Language, x.HearingImpaired }))
        {
            if (embed.MediaHash != null && episodes.Contains(embed.MediaHash) && !string.IsNullOrEmpty(embed.Language))
            {
                seen.Add((embed.Language, embed.HearingImpaired ?? false));
            }
        }

        return seen.ToList();
    }

    public List<int> EpisodesWithLanguage(string? imdbId, int season, string language, bool hearingImpaired)
    {
        // F-M557: the store keeps ISO (ENG), not the code of the source (EN).
        language = Language.LanguageMapper.Canonical(language) ?? language;
        if (string.IsNullOrWhiteSpace(imdbId))
        {
            return new List<int>();
        }

        var episodes = new Dictionary<string, int>(StringComparer.Ordinal);
        // F-M1066: the episodes of this season come as an answer too, not as objects.
        foreach (var media in _db.Files
            .Project(f => f.ImdbId == imdbId && f.Season == season, f => new { f.OsHash, f.Episode }))
        {
            if (media.Episode is int number && number > 0 && !string.IsNullOrEmpty(media.OsHash))
            {
                episodes[media.OsHash!] = number;
            }
        }

        // F-M1066: the question for a language is an answer. `FindWhere` pulled every matching
        // track into the context tracked — with a library of many episodes per language that is half the
        // track table, and the seeder asks that per series. Only the media hash is read.
        var numbers = new HashSet<int>();
        foreach (var hash in _db.Tracks
            .Project(e => e.Language == language && e.HearingImpaired == hearingImpaired, e => e.MediaHash))
        {
            if (hash != null && episodes.TryGetValue(hash, out int episode))
            {
                numbers.Add(episode);
            }
        }

        // F-M977: the receipt rows of a sidecar count as well. They hang on the episode
        // (series, season, episode), not on the media hash — the path above therefore never sees them. Without
        // this witness a season whose texts went up as sidecars counted as "no language
        // in the file" (measured 11.12.2026 on jf-test on Better Call Saul S01).
        // F-M1066: series, season, forced and receipt are looked up by the database; the language form
        // the memory compares on the hits.
        foreach (var wagen in _db.Sidecars
            .Project(
                x => x.ImdbId == imdbId && x.Season == season && x.Forced != true
                     && x.Status == SubtitleStatus.Uploaded && x.Episode != null,
                x => new { x.Language, x.HearingImpaired, x.Episode })
            .Where(x => string.Equals(x.Language, language, StringComparison.OrdinalIgnoreCase)
                        && (x.HearingImpaired ?? false) == hearingImpaired && x.Episode > 0))
        {
            numbers.Add(wagen.Episode!.Value);
        }

        return numbers.OrderBy(x => x).ToList();
    }

    public List<TrackEntity> GetUploadedEmbeds()
        => _db.Tracks.FindWhere(x => x.Status == SubtitleStatus.Uploaded).ToList();

    // -------------------------------------------------------- sidecars (area 3)

    /// <summary>
    /// Records a sidecar verdict, keyed by content hash.
    /// <para>
    /// Content is the identity because that is what makes a sidecar an independent thing: the same
    /// subtitle stays known after a rename, and two sidecars sharing a language but differing in
    /// text stay two rows. The file name is stored for diagnosis and plays no part in the key.
    /// </para>
    /// </summary>
    /// <param name="contentHash">MD5 of the normalized content.</param>
    /// <param name="mediaHash">Media hash of the file it sits beside.</param>
    /// <param name="language">Language code.</param>
    /// <param name="hearingImpaired">HI/SDH variant.</param>
    /// <param name="forced">F-M284: true when this datum IS forced. Required, with no default: the
    /// writer knows the fact, and a default would let a caller leave it unsaid — which is the very
    /// gap this row shape exists to close.</param>
    /// <param name="status">One of <see cref="SubtitleStatus"/>.</param>
    /// <param name="reason">Rejection reason when rejected.</param>
    /// <param name="fileName">File name for diagnostics.</param>
    /// <param name="path">Full path for diagnostics.</param>
    /// <param name="origin">F-M486: the source this subtitle came from (<c>subdl</c>/<c>tvsubtitles</c>),
    /// or null when nobody said. Written only when non-empty — a null must never overwrite a fact.</param>
    /// <param name="originId">F-M486: the source's own id for this subtitle, written under the same rule.</param>
    public void MarkSidecar(string? contentHash, string? mediaHash, string language, bool hearingImpaired,
                            bool forced, string status, string? reason = null,
                            string? fileName = null, string? path = null, string? origin = null,
                            string? originId = null, string? subdlDownloadId = null,
                            string? subdlUploadId = null, string? tvSubtitlesDownloadId = null,
                            string? tvSubtitlesUploadId = null, DateTime? subdlUploadedAt = null,
                            DateTime? tvSubtitlesUploadedAt = null, string? moviesubtitlesDownloadId = null,
                            string? moviesubtitlesUploadId = null, DateTime? moviesubtitlesUploadedAt = null,
                            string? osUploadId = null, DateTime? osUploadedAt = null,
                            string? osDownloadId = null, string? ssDownloadId = null)
    {
        // F-M557: the store keeps ISO (ENG), not the code of the source (EN).
        language = Language.LanguageMapper.Canonical(language) ?? language;
        if (string.IsNullOrEmpty(contentHash))
        {
            return;
        }

        // F-M514: the media hash is a MANDATORY column (`NOT NULL`), and "no medium known" is
        // here the EMPTY value — exactly that is how the observing caller (`RecordSkippedContent`)
        // has always passed it in. Before, a null went as far as `EnsureMedia` and built a
        // media row without a key there; since EF Core 10 the rejected instance then poisoned the
        // whole context (see `ScribeDbContext.EnsureMedia`). The row itself stays correct: a
        // sidecar is addressed via its CONTENT, not via the file.
        mediaHash ??= string.Empty;

        var media = _db.EnsureFile(mediaHash);
        var existing = _db.Sidecars.FindById(contentHash) ?? new SidecarEntity { ContentHash = contentHash };

        existing.MediaHash = mediaHash;
        existing.Language = language;
        // F-M285: the WRITER states the value explicitly. `null` is reserved for "this row does not
        // say" (a row from an older build), so a writer that knows the fact must never leave it null.
        // Both properties are written unconditionally — a `??=` here would turn "nobody said" into a
        // statement, and a forced file would then pass as the film's dialogue.
        existing.HearingImpaired = hearingImpaired;
        existing.Forced = forced;
        existing.ContentHash = contentHash;
        existing.Status = status;
        existing.Reason = reason;
        existing.StatusAt = DateTime.UtcNow;
        // F-M486: only write when someone knows the origin. An empty value must not delete
        // a statement — otherwise a later writer would turn "tvsubtitles" back into "unknown".
        if (!string.IsNullOrEmpty(origin))
        {
            existing.Origin = origin;
        }

        if (!string.IsNullOrEmpty(fileName))
        {
            existing.FileName = fileName;
        }

        if (!string.IsNullOrEmpty(path))
        {
            existing.Path = path;
        }

        // Copies of the parent metadata so a sidecar can be judged without loading the file record.
        existing.ImdbId = media.ImdbId;
        existing.TmdbId = media.TmdbId;
        existing.IsSeries = media.IsSeries;
        existing.Season = media.Season;
        existing.Episode = media.Episode;

        _db.Sidecars.Upsert(existing);

        // F-M672: the foreign id stands in `reference` since schema 23 — here it is written to the
        // evidence of the track, no longer to the row. That only works AFTER the upsert: before, the
        // row (and hence its subject) does not exist yet, and the evidence would silently drop out.
        if (!string.IsNullOrEmpty(originId))
        {
            SourceStore.SetDownloadSourceId(_db, existing.TrackId, origin, originId);
        // F-M827: the fetch identifier of the fourth source stands additionally in ITS field — the same track as
        // the three legacy sources, so that "this source has it already" (F-M488) answers for it too.
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.OpenSubtitles, language, hearingImpaired,
            SourceStore.SidecarPosition, null, osDownloadId, null);
        InvalidateCaches();
        }

        // F-M488/F-M490/F-M507 — F-M668: the markers per source and direction no longer stand as columns
        // on this row, but as rows of the source tables (subject = track id). Writing happens
        // exclusively there, and only after the upsert — otherwise the subject does not exist yet.
        // F-M669: a sidecar has NO video track position; its marker carries the fixed
        // `SidecarPosition` (−1), so that it does not collide with track 0.
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.Subdl, language, hearingImpaired,
            SourceStore.SidecarPosition, subdlUploadedAt, subdlDownloadId, subdlUploadId);
        InvalidateCaches();
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.TvSubtitles, language, hearingImpaired,
            SourceStore.SidecarPosition, tvSubtitlesUploadedAt, tvSubtitlesDownloadId, tvSubtitlesUploadId);
        InvalidateCaches();
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.MovieSubtitles, language, hearingImpaired,
            SourceStore.SidecarPosition, moviesubtitlesUploadedAt, moviesubtitlesDownloadId, moviesubtitlesUploadId);
        InvalidateCaches();
        // F-M824: the fourth source writes its mark in the sidecar branch in the same way.
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.OpenSubtitles, language, hearingImpaired,
            SourceStore.SidecarPosition, osUploadedAt, null, osUploadId);
        InvalidateCaches();
        // F-M838 (operator announcement 30.11.2026: "And please check that the download marks are
        // written for ss as well"): the fifth source wrote NO mark AT ALL until now — WriteTrackMark exits when
        // timestamp, fetch and submission identifier are all empty (measured in the source code, not in the run), and
        // ss had none of the three. Effect: the same subtitle was fetched again on the next run.
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.Subsource, language, hearingImpaired,
            SourceStore.SidecarPosition, null, ssDownloadId, null);
        InvalidateCaches();

        LogUtil.Debug(_logger, "[Sub Scribe-DB] sidecar {Hash} {Status} {Lang}", contentHash, status, language);
    }

    /// <summary>
    /// F-M259: records what a loose subtitle FILE is, without touching a verdict.
    /// <para>
    /// The sidecar half of <see cref="ObserveEmbed"/>, and the same gap: <see cref="MarkSidecar"/> is
    /// the area's only writer and only the upload and download pipelines call it, both behind their
    /// own switch (upload is off by default). A <c>.srt</c> beside the media that no plugin run ever
    /// moved — written by another tool, kept from before the registry existed, or simply never
    /// touched because upload is off — therefore had no row at all. The download side reads the disk
    /// for "is the language there?" but asks the REGISTRY for the HI question (F-M254), so such a
    /// file's language looked present and its hearing-impaired variant looked absent, run after run.
    /// </para>
    /// <para>
    /// A verdict is never overwritten here, for the same reason as on the embedded side:
    /// <see cref="MarkSidecar"/> sets <c>Status</c> unconditionally, so observing through it would
    /// erase an uploader's or downloader's verdict. A fresh row is created as
    /// <see cref="SubtitleStatus.Observed"/>.
    /// </para>
    /// </summary>
    /// <param name="contentHash">MD5 of the normalized content (the sidecar's identity).</param>
    /// <param name="mediaHash">Media hash of the file it sits beside.</param>
    /// <param name="language">Language code.</param>
    /// <param name="hearingImpaired">HI/SDH variant.</param>
    /// <param name="forced">F-M284: true when this datum IS forced. Required, no default — the
    /// observation knows the fact (its source states it) and must state it.</param>
    /// <param name="fileName">File name for diagnostics.</param>
    /// <param name="path">Full path for diagnostics.</param>
    /// <returns>True when a row was created or its facts changed.</returns>
    public bool ObserveSidecar(string? contentHash, string mediaHash, string language, bool hearingImpaired,
                               bool forced, string? fileName = null, string? path = null)
    {
        // F-M557: the store keeps ISO (ENG), not the code of the source (EN).
        language = Language.LanguageMapper.Canonical(language) ?? language;
        if (string.IsNullOrEmpty(contentHash) || string.IsNullOrEmpty(mediaHash))
        {
            return false;
        }

        // F-M278: a row must state a language — it is what the coverage check reads. An observation
        // without one is not "no information", it is a claim of coverage that does not exist, and it
        // is not even idempotent: the store writes the null as an empty string, so the comparison below
        // never matches it and every pass rewrites the row forever. A caller that cannot name the
        // language must not call this; the absence of a row is what keeps the item searchable.
        if (string.IsNullOrEmpty(language))
        {
            return false;
        }

        _db.EnsureFile(mediaHash);
        var existing = _db.Sidecars.FindById(contentHash);

        // A verdict stands — recording a fact is not re-deciding one.
        if (existing != null && existing.Status != SubtitleStatus.Observed)
        {
            return false;
        }

        if (existing != null
            && string.Equals(existing.Language, language, StringComparison.OrdinalIgnoreCase)
            && existing.HearingImpaired == hearingImpaired
            && existing.Forced.HasValue
            && existing.Forced.Value == forced)
        {
            return false; // already recorded, unchanged
        }

        var row = existing ?? new SidecarEntity { ContentHash = contentHash };

        row.MediaHash = mediaHash;
        row.Language = language;
        row.HearingImpaired = hearingImpaired;
        row.Forced = forced;
        row.ContentHash = contentHash;
        row.Status = SubtitleStatus.Observed;
        row.Reason = null;
        row.StatusAt = DateTime.UtcNow;
        if (!string.IsNullOrEmpty(fileName))
        {
            row.FileName = fileName;
        }

        if (!string.IsNullOrEmpty(path))
        {
            row.Path = path;
        }

        _db.Sidecars.Upsert(row);
        LogUtil.Debug(_logger, "[Sub Scribe-DB] sidecar {Hash} observed {Lang} (HI={Hi})",
            contentHash, language, hearingImpaired);
        return true;
    }

    /// <summary>
    /// Points an existing sidecar row at the file's new name after that file was renamed (F-M278).
    /// <para>
    /// A rename changes neither the content nor the verdict — the content hash is the row key and it
    /// does not move — so this updates the two location fields ONLY and returns early for a row that
    /// does not exist. It must never go through <see cref="ObserveSidecar"/> or the verdict writers:
    /// those rewrite <c>Status</c>, and an <c>uploaded</c> row silently downgraded to
    /// <c>observed</c> is the exact overwrite this class warns about.
    /// </para>
    /// <para>
    /// It is not cosmetic. The refresh task forgets a sidecar row whose stored path no longer exists
    /// (<see cref="GetSidecarsMissingFromDisk"/>), so a rename that left the old path behind would
    /// hand the reconciliation pass a "vanished file" and destroy the row for a file that is very
    /// much there — under a new name.
    /// </para>
    /// </summary>
    /// <param name="contentHash">Content hash (the row key, unchanged by a rename).</param>
    /// <param name="fileName">The new file name.</param>
    /// <param name="path">The new full path.</param>
    /// <returns>True when a row was moved.</returns>
    public bool MoveSidecarLocation(string? contentHash, string fileName, string path)
    {
        if (string.IsNullOrEmpty(contentHash) || string.IsNullOrEmpty(path))
        {
            return false;
        }

        var row = _db.Sidecars.FindById(contentHash);
        if (row == null)
        {
            return false;
        }

        if (string.Equals(row.Path, path, StringComparison.Ordinal)
            && string.Equals(row.FileName, fileName, StringComparison.Ordinal))
        {
            return false; // already points there
        }

        row.FileName = fileName;
        row.Path = path;
        _db.Sidecars.Upsert(row);
        LogUtil.Debug(_logger, "[Sub Scribe-DB] sidecar {Hash} moved to {Name}", contentHash, fileName);
        return true;
    }

    /// <summary>Reads a sidecar by content hash.</summary>
    /// <param name="contentHash">Content hash.</param>
    /// <returns>Record or null.</returns>
    public SidecarEntity? GetSidecar(string? contentHash)
        => string.IsNullOrEmpty(contentHash) ? null : _db.Sidecars.FindById(contentHash);

    /// <summary>True when this exact content was uploaded.</summary>
    /// <param name="contentHash">Content hash.</param>
    /// <returns>True when uploaded.</returns>
    public bool IsSidecarUploaded(string? contentHash)
        => GetSidecar(contentHash)?.Status == SubtitleStatus.Uploaded;

    /// <summary>
    /// F-M499: does THIS source already have this content? The same markers as <see cref="IsUploadedTo"/>
    /// (F-M488/F-M490), only applied to a single sidecar row — the row IS the content, its
    /// key the content hash. The source-blind <see cref="IsSidecarUploaded"/> reads
    /// <c>Status=Uploaded</c> and thereby keeps the second source out of the queue.
    /// <para>
    /// For SubDL the legacy row "<c>Uploaded</c> without any source marker" counts as well (F-M500). The
    /// previously required evidence "<c>SubdlId</c> plus <c>Uploaded</c>" (F-M489) has sat in the
    /// matrix since F-M670: the migration entered every such id as <c>UploadId</c>.
    /// </para>
    /// </summary>
    /// <param name="contentHash">Content hash of the sidecar.</param>
    /// <param name="provider">The source in question.</param>
    /// <returns>True when this source already has this content.</returns>
    public bool IsSidecarUploadedTo(string? contentHash, SubtitleProvider provider)
    {
        var row = GetSidecar(contentHash);
        if (row == null)
        {
            return false;
        }

        // F-M668: the answer comes from the marker of the pair that the row belongs to — a sidecar
        // no longer carries marker columns of its own. A sidecar without a media reference has no pair and
        // hence no marker; it is then open for every source.
        // F-M669: deliberately the PAIR question (any position). A sidecar has no video track
        // position; its own marker stands under `SidecarPosition`, and the question "does this file
        // already have this language at this source" should still count an uploaded track of the same
        // language — exactly that was the answer before the position split.
        if (IsUploadedTo(row.MediaHash, row.Language, row.HearingImpaired ?? false, provider))
        {
            return true;
        }

        // F-M500: an `uploaded` row WITHOUT any source marker comes from the time before the
        // two-source chain and hence from SubDL — for tvst it does not count.
        return IstHauptsuche(provider)
               && row.Status == SubtitleStatus.Uploaded
               && !AnySourceClosed(row.MediaHash, row.Language, row.HearingImpaired ?? false);
    }

    /// <summary>Recorded rejection reason for this content, else null.</summary>
    /// <param name="contentHash">Content hash.</param>
    /// <returns>Reason or null.</returns>
    public string? SidecarRejectedReason(string? contentHash)
    {
        var sidecar = GetSidecar(contentHash);
        return sidecar?.Status == SubtitleStatus.Rejected ? sidecar.Reason : null;
    }

    /// <summary>All sidecars belonging to a media file.</summary>
    /// <param name="mediaHash">Media hash.</param>
    /// <returns>Sidecars.</returns>
    public List<SidecarEntity> GetSidecars(string? mediaHash)
        => string.IsNullOrEmpty(mediaHash)
            ? new List<SidecarEntity>()
            : _db.Sidecars.FindWhere(x => x.MediaHash == mediaHash).ToList();

    // ------------------------------------------------------------- content dedupe

    /// <summary>
    /// True when this content is known anywhere — uploaded or rejected, as an embedded track, a
    /// sidecar or a previous download. Global by design: it answers "has SubDL seen this text from
    /// us before", regardless of which file it came from.
    /// </summary>
    /// <param name="contentHash">Content hash.</param>
    /// <returns>True when known.</returns>
    /// F-M17z: any recorded outcome counts as known; a rejected row is as final as an uploaded one,
    /// so a new rejection reason never needs a new state name.
    /// <summary>
    /// F-M390: records that a season was packed, in one language and variant, so a LATER run can see
    /// it without re-deriving anything from the subtitle rows.
    /// <para>
    /// The row is written after the pack upload succeeded, keyed by season + language + variant — one
    /// row per pack, updated in place, never a history. Without it a season whose episodes went up
    /// individually is a season nobody can tell anything about: the fill-only pass would rebuild the
    /// same pack on every run, and there is no record of which single uploads the pack absorbed.
    /// </para>
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="language">SubDL language code.</param>
    /// <param name="hearingImpaired">HI/SDH variant.</param>
    /// <param name="releaseName">Release the pack carries.</param>
    /// <param name="packId">SubDL id (or the pack name when the answer carried no id).</param>
    /// <param name="episodes">Episode numbers the pack carries.</param>
    /// <param name="absorbedIds">SubDL ids of single uploads folded into this pack, when known.</param>
    /// <param name="fingerprint">F-M466: hash over the pack's member contents — the memo's key.</param>
    /// <param name="source">
    /// F-M642: the source that carries the container (<see cref="PackEntity.SubdlSource"/> by default).
    /// It stands in the key: SubDL and tvst each keep their own row for the same season, and
    /// a pack of the one source does not overwrite that of the other.
    /// </param>
    public void RecordPack(
        string imdbId,
        int season,
        string language,
        bool hearingImpaired,
        string? releaseName,
        string? packId,
        IEnumerable<int> episodes,
        string source,
        IEnumerable<string>? absorbedIds = null,
        string? fingerprint = null,
        string? seasonSignature = null)
    {
        if (string.IsNullOrWhiteSpace(imdbId) || season < 1 || string.IsNullOrWhiteSpace(language))
        {
            return;
        }

        source = string.IsNullOrWhiteSpace(source) ? PackEntity.SubdlSource : source;
        string id = ScribeDbContext.PackKey(imdbId, season, language, hearingImpaired, source);
        var existing = _db.Packs.FindById(id);

        // F-M668: the MEMBERS still stand on the `packs` row (release, episodes, absorbed
        // single ids) — that is no verdict of a source. The VERDICT (accepted, container identifier,
        // fingerprint) stands exclusively in the matrix; the verdict columns of this table no longer
        // exist.
        // F-M895: count the EPISODES once, not enumerate them twice — EpisodeCount and Episodes
        // beschreiben dieselben Mitglieder.
        var folgen = episodes?.ToList() ?? new List<int>();

        _db.Packs.Upsert(new PackEntity
        {
            SeasonKey = id,
            Source = source,
            ImdbId = imdbId,
            Season = season,
            Language = language,
            HearingImpaired = hearingImpaired,
            // F-M681: a refusal or new pack evidence does not delete a known TMDb identifier.
            TmdbId = existing?.TmdbId,
            ReleaseName = releaseName,
            // F-M895: THE VERSION OF THE SEASON stands on the members row. It is the comparison value
            // of the gate: same version = the same container, other version = the note no longer
            // applies (then it is reset, not deleted). An unknown version does not overwrite
            // a known one.
            Signature = seasonSignature ?? existing?.Signature,
            EpisodeCount = folgen.Count,
            Episodes = string.Join(",", folgen.OrderBy(e => e).Select(e => e.ToString(System.Globalization.CultureInfo.InvariantCulture))),
            AbsorbedIds = absorbedIds == null ? existing?.AbsorbedIds : string.Join(",", absorbedIds),
            Created = existing?.Created ?? DateTime.UtcNow,
            Updated = DateTime.UtcNow,
        });

        // The evidence: the source accepted the container. It clears an earlier refusal of the same row
        // away (F-M644) and carries the fingerprint of the members (F-M466).
        SourceStore.WritePackMark(
            _db,
            imdbId,
            season,
            language,
            hearingImpaired,
            source,
            DateTime.UtcNow,
            packId,
            fingerprint,
            refusalReason: null,
            refusedAt: null,
            refusalSignature: null);
    }

    /// <summary>
    /// F-M681: writes the TMDb identifier of the title onto the row of a PACK.
    /// <para>
    /// WHY A WRITER OF ITS OWN: `pack.TmdbId` was a column without a writer — the matrix
    /// "source × form × language × direction" found the identifier empty on **every** pack, although chapter 14
    /// keeps the title ids on the pack row. `RecordPack` keeps its parameter set (it is passed
    /// positionally by suites and by the coordinator), which is why the catch-up stands here: one row,
    /// one field, and only when the identifier is really known. An empty value deletes nothing.
    /// </para>
    /// </summary>
    /// <param name="imdbId">Series.</param>
    /// <param name="season">Season.</param>
    /// <param name="language">Language of the container.</param>
    /// <param name="hearingImpaired">HI variant of the container.</param>
    /// <param name="source">The source whose row speaks.</param>
    /// <param name="tmdbId">The TMDb identifier, or null/empty when unknown.</param>
    /// <returns>True when the row carries the identifier now.</returns>
    public bool SetPackTmdbId(
        string? imdbId, int season, string? language, bool hearingImpaired, string source, string? tmdbId)
    {
        if (string.IsNullOrWhiteSpace(imdbId) || season < 1 || string.IsNullOrWhiteSpace(language)
            || string.IsNullOrWhiteSpace(tmdbId))
        {
            return false;
        }

        string key = ScribeDbContext.PackKey(imdbId!, season, language!, hearingImpaired, source);
        var row = _db.Packs.FindById(key);
        if (row == null)
        {
            return false;
        }

        if (string.Equals(row.TmdbId, tmdbId, StringComparison.Ordinal))
        {
            return true;
        }

        row.TmdbId = tmdbId;
        _db.Packs.Upsert(row);
        return true;
    }

    /// <summary>
    /// F-M644 (operator specification 20.11.2026): records that the SOURCE rejected this container —
    /// with the fingerprint of its content.
    /// <para>
    /// WHY THE ROW AND NOT A FIELD OF ITS OWN: the pack has its row as soon as it is built; the
    /// refusal concerns exactly this container. It therefore stands on the same row, and the
    /// fingerprint is the condition under which it applies: the same content is not offered again,
    /// a changed one (one episode more, a different language, a different variant) has a different
    /// fingerprint and is tried again.
    /// </para>
    /// <para>
    /// The fields of the existing pack (identifier, episodes, release) stay: a refusal
    /// deletes no evidence. It is lifted only by <see cref="RecordPack"/> when the same
    /// container does go through later, and by the reset of a single file
    /// (<see cref="ReopenPackRefusals"/>), when the operator wants the season to run again.
    /// </para>
    /// </summary>
    /// <param name="imdbId">Series.</param>
    /// <param name="season">Season.</param>
    /// <param name="language">Language of the container.</param>
    /// <param name="hearingImpaired">HI variant of the container.</param>
    /// <param name="reason">The reason that the source named.</param>
    /// <param name="fingerprint">Fingerprint of the members (<see cref="Pipeline.SeasonPack.PackHash"/>).</param>
    /// <param name="source">F-M642: the source whose row speaks here.</param>
    /// <param name="signature">
    /// F-M650: the season signature on which the refusal rests
    /// (<see cref="Pipeline.SeasonPackCoordinator.SeasonSignature"/>). It is the reason why a
    /// rejected pair no longer has to be collected: if it is the same on the next run, the
    /// verdict is already fixed without a single member text having been extracted. Empty remains possible
    /// (a caller without a signature) — then the refusal applies via the fingerprint as before.
    /// </param>
    public void RecordPackRefusal(
        string imdbId,
        int season,
        string language,
        bool hearingImpaired,
        string reason,
        string? fingerprint,
        string source,
        string? signature = null)
    {
        if (string.IsNullOrWhiteSpace(imdbId) || season < 1 || string.IsNullOrWhiteSpace(language))
        {
            return;
        }

        source = string.IsNullOrWhiteSpace(source) ? PackEntity.SubdlSource : source;
        string id = ScribeDbContext.PackKey(imdbId, season, language, hearingImpaired, source);
        var existing = _db.Packs.FindById(id);

        // F-M668: the members stay on the `packs` row — a refusal deletes no evidence. The
        // VERDICT (refusal with reason, date and signature) stands exclusively in the matrix.
        _db.Packs.Upsert(new PackEntity
        {
            SeasonKey = id,
            Source = source,
            ImdbId = imdbId,
            Season = season,
            Language = language,
            HearingImpaired = hearingImpaired,
            // F-M681: a refusal does not delete a known TMDb identifier of the row.
            TmdbId = existing?.TmdbId,
            ReleaseName = existing?.ReleaseName,
            Episodes = existing?.Episodes ?? string.Empty,
            AbsorbedIds = existing?.AbsorbedIds,
            Created = existing?.Created ?? DateTime.UtcNow,
            Updated = DateTime.UtcNow,
        });

        SourceStore.WritePackMark(
            _db,
            imdbId,
            season,
            language,
            hearingImpaired,
            source,
            closedAt: null,
            sourceId: null,
            fingerprint: fingerprint,
            refusalReason: reason,
            refusedAt: DateTime.UtcNow,
            refusalSignature: signature);
    }

    /// <summary>
    /// F-M644: lifts the refusal of the season in which this FILE lies — the path "this one file
    /// again" from the GUI (<c>Plugins/SubdlReset/ResetPath</c>, F-M620) must take the refusal of the
    /// container along as well.
    /// <para>
    /// Without that a season would stay locked forever, although the operator has explicitly
    /// reopened the file: the stamp falls, the episode goes up again — and the pack is sent past
    /// the remembered refusal, although nothing about its content has changed. Exactly that
    /// is what nobody pressing the reset expects.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Media hash of the file that is opened.</param>
    /// <returns>How many rows lost their refusal.</returns>
    public int ReopenPackRefusals(string? mediaHash)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return 0;
        }

        var media = _db.Files.FindById(mediaHash);
        if (media == null
            || string.IsNullOrWhiteSpace(media.ImdbId)
            || media.Season is not > 0)
        {
            return 0;
        }

        // Both sources: the reset applies to the SEASON, not to one source. What is built afterwards
        // the pack phase decides itself (F-M644 via the fingerprint). F-M668: the refusals stand
        // in the matrix (Kind = pack), the `packs` row no longer carries them.
        return SourceStore.ClearPackRefusals(_db, media.ImdbId, media.Season.Value);
    }

    /// <summary>
    /// F-M660: takes back the season verdicts of the pack phase for the season in which this file
    /// lies. Counterpart to <see cref="ReopenPackRefusals"/>, which only knows the <c>packs</c> row.
    /// </summary>
    /// <param name="mediaHash">Media hash of a file of the season.</param>
    /// <returns>Number of season verdicts removed.</returns>
    public int ReopenSeasonVerdicts(string? mediaHash)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return 0;
        }

        var media = _db.Files.FindById(mediaHash);
        if (media == null || string.IsNullOrWhiteSpace(media.ImdbId) || media.Season is not > 0)
        {
            return 0;
        }

        return PackSeasonStore.ClearSeason(media.ImdbId, media.Season.Value);
    }

    /// <summary>
    /// F-M435 (operator order 03.11.2026): moves a stored handle from the upload id to the id of the
    /// published entry.
    /// <para>
    /// An entry that is still awaiting review at upload time only has an upload id, so the row is
    /// written with it. Once SubDL publishes the entry, the delete route expects the entry id
    /// (<c>/user/deletePublishedSubtitle?id=…</c>) — the two numbers live in different ranges
    /// (measured: entry 3758706 against upload 380828). Without this pass the row keeps a handle that
    /// names nothing. Matching is by the id the account itself reports, never by guesswork.
    /// </para>
    /// </summary>
    /// <param name="uploadId">The stored upload id.</param>
    /// <param name="entryId">The published entry id the account reports for the same upload.</param>
    /// <returns>Number of rewritten rows.</returns>
    /// <summary>
    /// F-M588: enters a deferred SubDL id into the row that the upload wrote.
    /// The marker is set during upload without an id (the answer names none), and at the end of the run ONE
    /// list fetch catches up the ids for all open uploads. The row is matched via its
    /// own key: embedded = (media hash, position), sidecar = file name — plus language
    /// and HI, so that HI/non-HI pairs of the same track are not swapped.
    /// </summary>
    /// <param name="mediaHash">Media hash of the mark.</param>
    /// <param name="subPos">Stream position (embedded).</param>
    /// <param name="loose">True for a sidecar row.</param>
    /// <param name="fileName">Sidecar file name.</param>
    /// <param name="language">Language code of the mark.</param>
    /// <param name="hearingImpaired">HI flag of the mark.</param>
    /// <returns>How many rows received the id (0 = nothing to patch).</returns>
    public int SetDeferredSubdlId(
        string? mediaHash, int subPos, bool loose, string? fileName, string language, bool hearingImpaired,
        string subdlId)
    {
        if (string.IsNullOrWhiteSpace(subdlId))
        {
            return 0;
        }

        // F-M670: the id stands on the track marker of the matrix (`UploadId`) — there is no column left into
        // which it could be added, and no second place where it would be allowed to stand. What is matched
        // is the same marker that the upload wrote: (medium, language, HI, position); a
        // sidecar carries the fixed position −1.
        int position = loose ? SourceStore.SidecarPosition : subPos;
        return SourceStore.SetDeferredUploadId(
            _db, mediaHash, position, language, hearingImpaired, SourceStore.Subdl, subdlId);
    }

    public int RemapSubdlId(string uploadId, string entryId)
    {
        if (string.IsNullOrWhiteSpace(uploadId) || string.IsNullOrWhiteSpace(entryId)
            || string.Equals(uploadId, entryId, StringComparison.Ordinal))
        {
            return 0;
        }

        // F-M670: the identifier stands only in the matrix now — there `RemapId` rewrites BOTH cells of a
        // marker (`SourceId` and `UploadId`), because the two number ranges of the same submission
        // (F-M435) both move from the upload to the entry id. The two loops over
        // `embeds.SubdlId`/`sidecars.SubdlId` have gone with the column.
        return SourceStore.RemapId(_db, uploadId, entryId);
    }

    /// <summary>
    /// F-M397 (operator order 02.11.2026): true when this exact text once CAME FROM SubDL — a sidecar
    /// that this account downloaded, including a member unpacked out of a downloaded season pack.
    /// <para>
    /// Such text must never end up in a pack: it would send back to SubDL what SubDL itself handed out,
    /// under our name, as a new container. The check is content-based on purpose — the file may have
    /// been renamed, moved or re-attached since, and the hash is what actually travels.
    /// </para>
    /// </summary>
    /// <summary>
    /// F-M397/F-M800: did this text come from a download of ANY of our sources? The name states the
    /// rule — until 12.3.8.89 the method was called <c>IsSubdlOrigin</c>, but it always checked all
    /// sources: it only reads <c>Status == Downloaded</c> and asks no source.
    /// </summary>
    /// <param name="contentHash">Content hash of the subtitle.</param>
    /// <returns>True when a download row of any source carries this content.</returns>
    public bool IsDownloadedFromAnySource(string? contentHash)
    {
        if (string.IsNullOrEmpty(contentHash))
        {
            return false;
        }

        return _db.Sidecars.FindAll()
            .Any(x => string.Equals(x.ContentHash, contentHash, StringComparison.Ordinal)
                      && string.Equals(x.Status, SubtitleStatus.Downloaded, StringComparison.Ordinal));
    }

    // F-M895 (operator decision 03.12.2026): THE CLEANUP STOOD HERE.
    //
    // `PruneOrphanedPacks` (F-M396/F-M404/F-M670) deleted every pack row whose container identifier
    // carried no subtitle row — and with it the verdict and the evidence of the source (`ForgetSubject`). The
    // measure was wrong: an identifier is also missing when the read-back of the published
    // list has not run yet (F-M894) or when the source names no identifier (F-M421: then
    // the NAME stands there). Measured over three days 01.–03.12.2026: the run referred to packs that
    // stood above, because `HasPack` only asks "marker there and no refusal" — and the cleanup took
    // them away afterwards, so that the season was open again and was packed anew.
    //
    // The order is now: THE NOTE LEADS (verdict `upload` per subject and source). It carries the
    // version of the season; the gate compares it (`HasPack(..., signature)`), and with a different
    // version the note of this source is reset instead of deleted. Number and episode list
    // remain accessories. No place concludes non-existence from a missing identifier any more.

    /// <summary>
    /// F-M390: the pack recorded for this season, language and variant, or null when there is none.
    /// A null means "never packed by us" — it never means "not packed at all", because packs built by
    /// other uploaders leave no row here.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="language">Language code of the pack at its source.</param>
    /// <param name="hearingImpaired">HI/SDH variant.</param>
    /// <param name="source">F-M642: the source the pack belongs to; must be named explicitly (F-M655).</param>
    /// <returns>The stored row, or null.</returns>
    public PackView? GetPack(
        string? imdbId, int season, string? language, bool hearingImpaired,
        string source)
    {
        if (string.IsNullOrWhiteSpace(imdbId) || season < 1 || string.IsNullOrWhiteSpace(language))
        {
            return null;
        }

        var mitglieder = _db.Packs.FindById(
            ScribeDbContext.PackKey(imdbId!, season, language!, hearingImpaired, source));

        // F-M668: the VERDICT stands in the matrix (Kind = pack) — the `packs` row carries only the
        // members. Both are merged here into ONE answer; if there is neither a row nor a marker,
        // the container is unknown.
        var marke = SourceStore.PackMark(_db, imdbId, season, language, hearingImpaired, source);
        bool hatMarke = marke.Exists;

        if (mitglieder == null && !hatMarke)
        {
            return null;
        }

        return new PackView
        {
            Id = mitglieder?.SeasonKey ?? string.Empty,
            Source = mitglieder?.Source ?? source,
            ImdbId = imdbId!,
            Season = season,
            Language = mitglieder?.Language ?? SourceStore.Normalise(language),
            HearingImpaired = hearingImpaired,
            ReleaseName = mitglieder?.ReleaseName,
            Episodes = mitglieder?.Episodes ?? string.Empty,
            AbsorbedIds = mitglieder?.AbsorbedIds,
            PackId = marke.SourceId,
            Fingerprint = marke.Fingerprint,
            RefusalReason = marke.RefusalReason,
            RefusedAt = marke.RefusedAt,
            RefusedSignature = marke.RefusalSignature,
            UploadedAt = marke.ClosedAt,
            HasVerdict = hatMarke,
        };
    }

    /// <summary>
    /// F-M390: true when this season, language and variant already went up as a pack of ours — at the
    /// given source (F-M642).
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="language">Language code of the pack at its source.</param>
    /// <param name="hearingImpaired">HI/SDH variant.</param>
    /// <param name="source">F-M642: the source the pack belongs to; must be named explicitly (F-M655).</param>
    /// <returns>True when a pack row exists.</returns>
    public bool HasPack(
        string? imdbId, int season, string? language, bool hearingImpaired,
        string source, string? signature = null)
        // F-M644: a row with a refusal is NO pack. It proves that the source rejected this container
        // - not that it is up. Whoever asks "is the season packed?" therefore gets a no
        // here; whoever needs the reason takes `GetPack` and reads `RefusalReason`.
        //
        // F-M895 (operator decision 03.12.2026): THE NOTE LEADS, and it carries the version.
        // If a verdict exists for this source and the season has changed since, the
        // verdict no longer applies for THIS run — the season is open again. Unknown (empty) does
        // not mean "different": a row from before the column keeps blocking, otherwise a
        // migration would upload every season of the library again.
        => GetPack(imdbId, season, language, hearingImpaired, source) is { } row
           && string.IsNullOrWhiteSpace(row.RefusalReason)
           && Belegbar(source, row)
           && FassungPasst(imdbId, season, language, hearingImpaired, source, signature);

    /// <summary>
    /// F-M975 (operator correction 11.12.2026: "Counts as uploaded when the field was
    /// filled in"): for SubDL the upload field decides, not the identifier.
    /// <para>
    /// The single upload catches up its identifier at the end of the run from its own list (F-M588); the pack
    /// never did that. An acceptance without an identifier (F-M603) thereby became a proof that nobody can
    /// verify — and the gate closed the season permanently. Without an identifier the container is now
    /// offered again: if the source accepts it, that is real evidence; if it refuses with "duplicate", the
    /// refusal is the real evidence. tvsubtitles is excluded — there the container is the file
    /// itself, and the source names no identifier (F-M687).
    /// </para>
    /// </summary>
    /// <param name="source">The source whose note is being read.</param>
    /// <param name="row">The note.</param>
    /// <returns>True when the note may close the season.</returns>
    private static bool Belegbar(string source, PackView row)
        => !string.Equals(source, PackEntity.SubdlSource, StringComparison.OrdinalIgnoreCase)
           || row.UploadedAt is not null;

    /// <summary>
    /// F-M895: does the members row carry the same version of the season as this run?
    /// </summary>
    private bool FassungPasst(
        string? imdbId, int season, string? language, bool hearingImpaired, string source, string? signature)
    {
        if (string.IsNullOrWhiteSpace(signature))
        {
            return true;
        }

        string? gespeichert = _db.Packs
            .FindById(ScribeDbContext.PackKey(imdbId!, season, language!, hearingImpaired, source))
            ?.Signature;

        return string.IsNullOrWhiteSpace(gespeichert)
               || string.Equals(PackSeasonStore.PlainSignature(gespeichert), PackSeasonStore.PlainSignature(signature), StringComparison.Ordinal);
    }

    /// <summary>
    /// F-M895: resets the note of ONE source — verdict and evidence fall, the members row
    /// stays. The cause is a changed content of the season; nothing is deleted that describes
    /// the container itself.
    /// </summary>
    /// <param name="imdbId">Series.</param>
    /// <param name="season">Season.</param>
    /// <param name="language">Language of the container.</param>
    /// <param name="hearingImpaired">HI-Variante.</param>
    /// <param name="source">The source whose note falls.</param>
    /// <returns>True when a note was reset.</returns>
    public bool ResetPackMark(
        string? imdbId, int season, string? language, bool hearingImpaired, string source)
    {
        if (string.IsNullOrWhiteSpace(imdbId) || season < 1 || string.IsNullOrWhiteSpace(language))
        {
            return false;
        }

        string id = ScribeDbContext.PackKey(imdbId!, season, language!, hearingImpaired, source);
        int weg = SourceStore.ForgetSubjectForSource(_db, id, source);
        if (weg == 0)
        {
            return false;
        }

        MarkAndFlush(() => { });
        return true;
    }
    /// <summary>
    /// F-M650: does the refusal of this source still stand — on the SAME season signature?
    /// <para>
    /// The question that can be answered before collecting. The fingerprint of a refusal
    /// describes the members and is only comparable after extraction; the signature of the season
    /// (runtime plus size and stored date of every episode file, F-M611) is fixed beforehand. If it is
    /// the same as at the refusal and the source does not have the container, the pair counts as
    /// closed for this source: no collecting, no extracting, one attempt fewer.
    /// </para>
    /// <para>
    /// Three statements belong together, which is why the row is checked as a whole: a refusal stands
    /// (reason), its evidence is missing (<see cref="PackEntity.UploadedAt"/> is empty — evidence and refusal
    /// exclude each other), and the signature is known and equal. An empty or unknown signature
    /// is a <c>false</c>: in doubt one collects once too often rather than shutting down a season
    /// whose signature nobody knows (rows from before the column).
    /// </para>
    /// </summary>
    /// <param name="imdbId">Series.</param>
    /// <param name="season">Season.</param>
    /// <param name="language">Language of the container.</param>
    /// <param name="hearingImpaired">HI variant of the container.</param>
    /// <param name="source">F-M642: the source whose row speaks here.</param>
    /// <param name="signature">F-M611/F-M650: the signature of the season in this run.</param>
    /// <returns>True when the refusal stands with exactly this signature.</returns>
    public bool PackRefusalStands(
        string? imdbId, int season, string? language, bool hearingImpaired,
        string source, string? signature)
    {
        if (string.IsNullOrWhiteSpace(signature))
        {
            return false;
        }

        return GetPack(imdbId, season, language, hearingImpaired, source) is { } row
               && !string.IsNullOrWhiteSpace(row.RefusalReason)
               && row.UploadedAt == null
               && !string.IsNullOrWhiteSpace(row.RefusedSignature)
               && string.Equals(row.RefusedSignature, signature, StringComparison.Ordinal);
    }

    /// <summary>
    /// F-M571 (operator instruction 17.11.2026: "Already up as a pack is something you can check with the
    /// first file and then skip the rest"): all pack pairs of ONE season in ONE question.
    /// <para>
    /// F-M668: what is read is the matrix (Kind = pack) — there the verdict stands, and a refusal is
    /// no pack (F-M644). The `packs` row carries only the members.
    /// </para>
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="source">F-M642: the source whose packs are asked for; must be named explicitly (F-M655).</param>
    /// <returns>The already packed (language, HI) pairs of this season.</returns>
    public HashSet<(string Language, bool HearingImpaired)> PacksInSeason(
        string? imdbId, int season, string source)
    {
        var gepackt = new HashSet<(string Language, bool HearingImpaired)>();
        if (string.IsNullOrWhiteSpace(imdbId) || season < 1)
        {
            return gepackt;
        }

        foreach (var (pack, marke) in SourceStore.PackMarks(
                     _db, string.IsNullOrWhiteSpace(source) ? PackEntity.SubdlSource : source)
                     .Where(x => string.Equals(x.Pack.ImdbId, imdbId, StringComparison.Ordinal)
                                 && x.Pack.Season == season
                                 // F-M644: a refusal is no pack; F-M1220: any non-refusal value closes the receipt.
                                 && string.IsNullOrWhiteSpace(x.Mark.RefusalReason)
                                 && x.Mark.IsClosed)
                     .ToList())
        {
            gepackt.Add((SourceStore.Normalise(pack.Language), pack.HearingImpaired ?? false));
        }

        return gepackt;
    }

    /// <summary>
    /// F-M1168: kennt der Bestand diesen Text als FUND — heruntergeladen oder beim Abholen abgelehnt?
    /// Eine solche Zeile sperrt den Upload bei JEDER Quelle: der Text wurde geholt, er ist nicht unserer.
    /// Eine Upload-Quittung zaehlt hier NICHT. Betreiber am 25.12.2026: "Hochgeladen ja eigentlich pro source",
    /// und auf die Rueckfrage, ob eine Quittung bei einer Quelle die anderen sperrt: "Ja" — also nein, die
    /// anderen bleiben offen. Was bei einer Quelle liegt, darf zu einer zweiten gehen; das ist die Verteilung
    /// unseres eigenen Textes und der Zweck des Plugins. Die Quittung wird deshalb je Ziel gefragt
    /// (<see cref="IsSidecarUploadedTo"/>). Die blosse Sichtung zaehlt ebenfalls nicht: der Seeder sieht jede
    /// lose Datei einmal, auch die eigenen.
    /// </summary>
    /// <param name="contentHash">The content sum of the subtitle.</param>
    /// <returns>True when a fetched or fetch-refused row carries this text.</returns>
    public bool HasFindTrace(string? contentHash)
    {
        if (string.IsNullOrEmpty(contentHash))
        {
            return false;
        }

        return _db.Tracks.Exists(x => x.ContentHash == contentHash
                && (x.Status == SubtitleStatus.Downloaded || x.Status == SubtitleStatus.Rejected))
            || _db.Sidecars.Exists(x => x.ContentHash == contentHash
                && (x.Status == SubtitleStatus.Downloaded || x.Status == SubtitleStatus.Rejected));
    }

    public bool IsContentKnown(string? contentHash)
    {
        if (string.IsNullOrEmpty(contentHash))
        {
            return false;
        }

        // F-M257/F-M259: observations are NOT knowledge. This answers "do we already HAVE this
        // content?" — asked by the download path before writing a fetched subtitle and by the
        // uploader before sending one. An observation only says "a file with this content sits on
        // disk"; counting it would make the downloader skip a write it has not performed, and the
        // run would report a save that never happened.
        return _db.Tracks.Exists(x => x.ContentHash == contentHash && x.Status != SubtitleStatus.Observed)
            || _db.Sidecars.Exists(x => x.ContentHash == contentHash && x.Status != SubtitleStatus.Observed);
    }

    /// <summary>
    /// F-M298: True when this exact content already carries an UPLOADED row somewhere — an embedded
    /// position, a sidecar, under THIS media hash or under another one.
    /// <para>
    /// <see cref="IsContentKnown"/> answers "has this text been dealt with" and is deliberately blind
    /// to WHICH outcome that was: a rejected row counts as known, which is what its callers want.
    /// This question is the narrower one a duplicate skip has to ask before it writes anything — the
    /// verdict "rejected" may only be recorded over a text that was not already accepted, or a file
    /// whose subtitles are on SubDL ends up looking unsettled and is re-extracted and re-rejected on
    /// every later run while the counter grows.
    /// </para>
    /// <para>
    /// Global on purpose, like <see cref="IsContentKnown"/>: a file rewrite moves the media hash, the
    /// accepted row stays behind under the previous identity, and the text is still the same text.
    /// </para>
    /// <para>
    /// F-M500: source-blind, and that it stays — it answers "does this text lie somewhere above", not
    /// "does THIS source have it". In the upload path it is therefore no longer read; there the question is
    /// <see cref="IsContentUploadedFor"/>.
    /// </para>
    /// </summary>
    /// <param name="contentHash">Content hash.</param>
    /// <returns>True when an uploaded row for this content exists.</returns>
    /// <summary>
    /// F-M440: the uploaded row of a text, found by its CONTENT instead of by stream position — a pack
    /// fill that reads the text from the store has no position at hand, and the proof (plus the id of
    /// the single the pack replaces) hangs on this row.
    /// </summary>
    /// <param name="contentHash">Content hash of the canonical text.</param>
    /// <returns>The uploaded embedded row, or null.</returns>
    public bool IsContentUploaded(string? contentHash)
    {
        if (string.IsNullOrEmpty(contentHash))
        {
            return false;
        }

        return _db.Tracks.Exists(x => x.ContentHash == contentHash && x.Status == SubtitleStatus.Uploaded)
            || _db.Sidecars.Exists(x => x.ContentHash == contentHash && x.Status == SubtitleStatus.Uploaded);
    }

    /// <summary>
    /// F-M500: does THIS source already have this content? The per-source version of
    /// <see cref="IsContentUploaded"/> — the same question, but with the source in the verdict.
    /// <para>
    /// Measured 15.11.2026, 16:24 in the live run: 27 embedded FR tracks ended as
    /// "identical subtitle already uploaded earlier (F-M298)", because the content lay at SubDL. tvsubtitles
    /// never got an attempt on these files, and the run reported "0 uploaded | 34 rejected,
    /// 61 stream(s) skipped". The question was source-blind: "uploaded" means here "uploaded by THIS
    /// source" — the opposite direction (origin) is still decided by the gate in the uploader (F-M487),
    /// not by this question.
    /// </para>
    /// <para>
    /// For SubDL the same three pieces of evidence are read as in <see cref="IsUploadedTo"/> (F-M488/F-M490):
    /// timestamp, own id, and the legacy row from schema 11 (<c>Uploaded</c> without a source marker). In addition
    /// there is the <c>Uploaded</c> row WITHOUT any source marker: that is how the settles from before F-M500 and the
    /// pack rows look, and before the two-source chain (F-M495) SubDL was the only target — it therefore
    /// counts as SubDL evidence, so that this content does not go to SubDL a second time. For tvsubtitles
    /// a row without a marker does NOT count: there it would be the defect itself, and tvst should get its
    /// attempt. New settles write their marker (F-M500), so that the blind spot does not grow back.
    /// </para>
    /// </summary>
    /// <param name="contentHash">Content hash of the text.</param>
    /// <param name="provider">The source in question.</param>
    /// <returns>True when that source already holds this content.</returns>
    public bool IsContentUploadedFor(string? contentHash, SubtitleProvider provider)
    {
        if (string.IsNullOrEmpty(contentHash))
        {
            return false;
        }

        // For tvsubtitles ONLY its own marker counts. An Uploaded row without a marker is no
        // evidence there: it comes from the time before the two-source chain and hence from SubDL. Counting it
        // here would perpetuate exactly the defect that was measured — tvst would never get an attempt.
        // F-M507: the same rule as in IsUploadedTo — a source without an upload path holds nothing.
        if (!Api.Endpoints.SubtitleEndpointCatalog.HasUploadPath(provider))
        {
            return false;
        }

        // F-M668: what is asked is the marker of the PAIR to which the row with this content belongs. The
        // question stays globally about content (the same text can lie under another media hash),
        // but it no longer reads a column ownership: the marker is that of the source, and the track row
        // only delivers WHICH pair is meant.
        // F-M1067: the content is the key of the question — the database searches it, not the memory
        // in a loaded table. Before, this question pulled all tracks into the context per call.
        foreach (var zeile in _db.Tracks.Project(x => x.ContentHash == contentHash,
                     x => new { x.MediaHash, x.SubPos, x.Language, x.HearingImpaired, x.Status }))
        {
            // F-M669: the row names its POSITION — exactly its marker is asked. The content stays
            // global (the same text can lie under another media hash).
            if (ZeileIstFuerQuelleBelegt(zeile.MediaHash, zeile.SubPos, zeile.Language, zeile.HearingImpaired ?? false,
                    zeile.Status, provider))
            {
                return true;
            }
        }

        foreach (var zeile in _db.Sidecars.Project(x => x.ContentHash == contentHash,
                     x => new { x.MediaHash, x.Language, x.HearingImpaired, x.Status }))
        {
            // A sidecar carries no video track position; its marker stands under
            // `SidecarPosition`, the question here stays that of the pair (F-M669).
            if (ZeileIstFuerQuelleBelegt(zeile.MediaHash, null, zeile.Language, zeile.HearingImpaired ?? false,
                    zeile.Status, provider))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// F-M668: is this text already up for THIS source? The answer comes from the marker of the pair;
    /// plus the two legacy rules that a row without a marker needs (schema 11: <c>Uploaded</c> plus
    /// F-M500: <c>Uploaded</c> without any source marker counts for SubDL).
    /// </summary>
    /// <param name="mediaHash">Media hash of the row.</param>
    /// <param name="subPos">Position of the row (F-M669), or null for a sidecar row.</param>
    /// <param name="language">Language of the row.</param>
    /// <param name="hearingImpaired">HI variant of the row.</param>
    /// <param name="status">Status of the row.</param>
    /// <param name="provider">The asking source.</param>
    /// <returns>True when this source holds the text.</returns>
    private bool ZeileIstFuerQuelleBelegt(
        string? mediaHash, int? subPos, string language, bool hearingImpaired, string status,
        SubtitleProvider provider)
    {
        bool belegt = subPos is { } position
            ? IsUploadedToPosition(mediaHash, position, language, hearingImpaired, provider)
            : IsUploadedTo(mediaHash, language, hearingImpaired, provider);
        if (belegt)
        {
            return true;
        }

        // F-M670: the half "or a SubdlId stands on the row" is gone — such an id has
        // the migration lifted into the matrix, where it already closes the marker above. What remains is the
        // F-M500 rule: an `uploaded` row without any source marker counts for SubDL (before the
        // two-source chain SubDL was the only target).
        if (!IstHauptsuche(provider) || !string.Equals(status, SubtitleStatus.Uploaded, StringComparison.Ordinal))
        {
            return false;
        }

        return !AnySourceClosed(mediaHash, language, hearingImpaired);
    }

    /// <summary>
    /// F-M500: does any OTHER source hold this content? The question of the queue (F-M499): an upload at
    /// the other source is no reason for this one to be done. The origin remains untouched by it.
    /// </summary>
    /// <param name="contentHash">Content hash of the text.</param>
    /// <param name="provider">The source that is asking.</param>
    /// <returns>True when another source already holds this content.</returns>
    public bool IsContentUploadedForAnotherSource(string? contentHash, SubtitleProvider provider)
        => Enum.GetValues<SubtitleProvider>()

            // F-M507: "another source" means one that can upload at all. A source without an
            // upload path can hold nothing; asking it would be a question without an addressee.
            .Where(Api.Endpoints.SubtitleEndpointCatalog.HasUploadPath)
            .Any(other => other != provider && IsContentUploadedFor(contentHash, other));

    /// <summary>
    /// F-M298: records the verdict for a SKIPPED candidate. The state is derived from the CONTENT and
    /// not from the reason alone: <c>duplicate-content</c> means "SubDL already holds this text", and
    /// <see cref="IsContentKnown"/> answers that for a REJECTED row exactly as it does for an uploaded
    /// one — so a skip on that reason is routinely raised over content that is demonstrably up. Writing
    /// <c>rejected</c> there contradicted the evidence, left the file looking unsettled, and made it be
    /// re-extracted and re-rejected on every later run (prod 06.10.2026: Lanterns S01E08, 39 streams,
    /// 0 uploaded against 39 rejected, after a container tag write moved the media hash and carried the
    /// accepted rows onto the new identity).
    /// <para>
    /// F-M500: the verdict takes the SOURCE along. What is passed in is WHICH sources demonstrably
    /// hold the content (<see cref="IsContentUploadedFor"/>); only they get the <c>Uploaded</c> row with their
    /// own marker. A source that does NOT have it is not thereby done — it keeps its
    /// open attempt, and the caller decides whether the candidate continues into the chain. Without
    /// source evidence it stays with the source-neutral rejection, as before.
    /// </para>
    /// <para>
    /// Every skip path goes through here so the rule lives once instead of at each call site.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="isLoose">True for a sidecar file, false for an embedded position.</param>
    /// <param name="subPos">Embedded stream position (ignored for a sidecar).</param>
    /// <param name="lang">Language code.</param>
    /// <param name="hearingImpaired">HI variant.</param>
    /// <param name="forced">Forced flag.</param>
    /// <param name="contentHash">Content hash of the skipped text.</param>
    /// <param name="reason">Reject reason reported by the gate or by SubDL.</param>
    /// <param name="settledSources">F-M500: the sources that demonstrably hold this content, and only those.</param>
    /// <param name="fileName">Sidecar file name.</param>
    /// <param name="path">Sidecar full path.</param>
    /// <returns>True when the row was settled as UPLOADED — in that case nothing was rejected.</returns>
    public bool RecordSkippedContent(string? mediaHash, bool isLoose, int subPos, string lang,
        bool hearingImpaired, bool forced, string? contentHash, string? reason,
        IEnumerable<SubtitleProvider> settledSources,
        string? fileName = null, string? path = null)
    {
        // F-M500: the source is not assumed but checked — whoever stands here really has the content.
        var quellen = (settledSources ?? Array.Empty<SubtitleProvider>())
            .Distinct()
            .Where(quelle => IsContentUploadedFor(contentHash, quelle))
            .ToList();

        // F-M500: WHICH reasons are a content verdict is decided by the caller (a QA rejection is
        // none). Here only the evidence counts: whoever is named really has the content.
        bool settledAsUploaded = quellen.Count > 0;

        // F-M490: the marker PER SOURCE — only for the source that holds the content; the other stays open.
        DateTime? subdlAt = settledAsUploaded && quellen.Contains(SubtitleProvider.Subdl) ? DateTime.UtcNow : null;
        DateTime? tvAt = settledAsUploaded && quellen.Contains(SubtitleProvider.TvSubtitles) ? DateTime.UtcNow : null;
        DateTime? msubAt = settledAsUploaded && quellen.Contains(SubtitleProvider.MovieSubtitles) ? DateTime.UtcNow : null;

        if (isLoose)
        {
            MarkSidecar(contentHash, mediaHash ?? string.Empty, lang, hearingImpaired, forced,
                settledAsUploaded ? SubtitleStatus.Uploaded : SubtitleStatus.Rejected,
                reason: settledAsUploaded ? null : reason,
                fileName: fileName, path: path,
                subdlUploadedAt: subdlAt, tvSubtitlesUploadedAt: tvAt, moviesubtitlesUploadedAt: msubAt);
        }
        else
        {
            MarkEmbed(mediaHash, subPos, lang, hearingImpaired,
                settledAsUploaded ? SubtitleStatus.Uploaded : SubtitleStatus.Rejected,
                contentHash: contentHash,
                reason: settledAsUploaded ? null : reason,
                subdlUploadedAt: subdlAt, tvSubtitlesUploadedAt: tvAt, moviesubtitlesUploadedAt: msubAt);
        }

        return settledAsUploaded;
    }

    /// <summary>True when this content was rejected by SubDL itself as already held remotely.</summary>
    /// <param name="contentHash">Content hash.</param>
    /// <returns>True when a remote duplicate is recorded.</returns>
    public bool IsRemoteDuplicate(string? contentHash)
    {
        if (string.IsNullOrEmpty(contentHash))
        {
            return false;
        }

        return _db.Tracks.Exists(x => x.ContentHash == contentHash
                && x.Status == SubtitleStatus.Rejected
                && x.Reason == RejectReason.DuplicateRemote)
            || _db.Sidecars.Exists(x => x.ContentHash == contentHash
                && x.Status == SubtitleStatus.Rejected
                && x.Reason == RejectReason.DuplicateRemote);
    }

    // -------------------------------------------------------- downloaded (area 3)

    /// <summary>
    /// Records a subtitle fetched from SubDL. Stored as a sidecar: once downloaded the file IS a
    /// sidecar on disk, so it belongs in the same area rather than a parallel one.
    /// </summary>
    /// <param name="contentHash">Content hash of the downloaded subtitle.</param>
    /// <param name="mediaHash">Media hash it was downloaded for.</param>
    /// <param name="language">Language code.</param>
    /// <param name="hearingImpaired">HI variant.</param>
    /// <param name="fileName">Written file name.</param>
    /// <param name="path">Written path.</param>
    /// <remarks>
    /// F-M670: the parameter <c>subdlId</c> is gone — the identifier of the find goes as
    /// <c>subdlDownloadId</c> into the marker (matrix <c>SourceId</c>), no longer into a column of its own.
    /// </remarks>
    public void MarkDownloaded(string contentHash, string mediaHash, string language, bool hearingImpaired = false,
                               string? fileName = null, string? path = null,
                               string? origin = null, string? originId = null,
                               string? subdlDownloadId = null, string? tvSubtitlesDownloadId = null,
                               string? moviesubtitlesDownloadId = null, string? osDownloadId = null,
                               string? ssDownloadId = null)
        => MarkSidecar(contentHash, mediaHash, language, hearingImpaired, forced: false,
                       SubtitleStatus.Downloaded, reason: null, fileName: fileName, path: path,
                       origin: origin, originId: originId, subdlDownloadId: subdlDownloadId,
                       tvSubtitlesDownloadId: tvSubtitlesDownloadId,
                       moviesubtitlesDownloadId: moviesubtitlesDownloadId,
                       osDownloadId: osDownloadId, ssDownloadId: ssDownloadId);

    /// <summary>
    /// F-M486/F-M487: the provenance of a subtitle the plugin knows by its content hash. Empty strings
    /// mean "this row does not say" — a file that came from a hand copy or an older build.
    /// </summary>
    /// <param name="contentHash">The subtitle's normalized content hash (the row key).</param>
    /// <returns>Source name and the source's own id.</returns>
    public (string? Origin, string? OriginId) GetOrigin(string? contentHash)
    {
        if (string.IsNullOrEmpty(contentHash))
        {
            return (null, null);
        }

        var row = _db.Sidecars.FindById(contentHash);
        return (row?.Origin, SourceStore.OriginIdOf(_db, row?.TrackId, row?.Origin));
    }

    // ------------------------------------------- rejected download candidates (area 4)

    /// <summary>
    /// Remembers a fetched-and-discarded download candidate so it is never fetched and screened
    /// twice. Keyed by item + language + SubDL id: the verdict belongs to that remote release, not
    /// to a file on disk.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="language">Language code.</param>
    /// <param name="subdlId">SubDL release id.</param>
    /// <param name="reason">Why it was discarded.</param>
    public void RecordRejectedCandidate(string itemId, string language, string subdlId, string reason)
    {
        // F-M557: the store keeps ISO (ENG), not the code of the source (EN).
        language = Language.LanguageMapper.Canonical(language) ?? language;
        if (string.IsNullOrEmpty(itemId) || string.IsNullOrEmpty(subdlId))
        {
            return;
        }

        // F-M672: the consumed candidate hangs on the FILE of the item (table `badapple`) — the
        // number of the foreign entry is allowed there, because a message names it.
        SourceStore.RecordBadApple(
            _db, SourceStore.FileSubjectOfItem(_db, itemId), SourceStore.Subdl, subdlId, language, reason);
    }

    /// <summary>SubDL ids already discarded for this item and language.</summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="language">Language code.</param>
    /// <returns>Discarded release ids.</returns>
    public List<string> GetRejectedCandidates(string itemId, string language)
    {
        // F-M557: the store keeps ISO (ENG), not the code of the source (EN).
        language = Language.LanguageMapper.Canonical(language) ?? language;
        // Compared in LINQ-to-objects rather than in the query: the stored value is normalised on
        // write, and the caller may pass either case.
        return SourceStore.BadApplesOf(_db, SourceStore.FileSubjectOfItem(_db, itemId), language)
            .Select(x => x.SourceId)
            .Distinct()
            .ToList();
    }

    // ------------------------------------------------------------ file completion

    /// <summary>
    /// Marks the embedded subtitle side of a file as complete.
    /// <para>
    /// Named for subtitles, not for the file: the video file is never uploaded anywhere. Only
    /// subtitle data travels to SubDL.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Media hash.</param>
    public void MarkSubtitlesUploaded(string? mediaHash)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return;
        }

        var now = DateTime.UtcNow;
        _db.EnsureFile(mediaHash, m =>
        {
            m.SubtitlesUploadedAt = now;
        });
        LogUtil.Debug(_logger, "[Sub Scribe-DB] subtitles uploaded-complete {Media}", mediaHash);
    }

    /// <summary>True when the embedded subtitle side of this file is complete.</summary>
    /// <param name="mediaHash">Media hash.</param>
    /// <returns>True when complete.</returns>
    public bool IsSubtitlesUploaded(string? mediaHash)
        => !string.IsNullOrEmpty(mediaHash) && _db.Files.FindById(mediaHash)?.SubtitlesUploadedAt != null;

    /// <summary>
    /// F-M499 (measured 15.11.2026, 16:17 in the live run): the same question as
    /// <see cref="IsSubtitlesUploaded"/>, but PER SOURCE — "done" means here "for THIS source
    /// done".
    /// <para>
    /// The cause: after the first part of F-M499 the seeder had put 27 episodes per source into the
    /// queue, and the pipeline threw them all away again with
    /// "[Sub Scribe] SKIP {File} — upload file-complete". The file marker stood from the SubDL uploads,
    /// tvsubtitles had not a single track on these files yet and so never got its attempt;
    /// the run ended with "0 uploaded". The source-blind question in the pipeline head was thus exactly
    /// the same defect that F-M499 had already fixed in the queue.
    /// </para>
    /// <para>
    /// The marker itself stays source-blind, because it describes the FILE and not the endpoint: it
    /// says "all tracks are done", not "who did them". That is why it is read here only as a
    /// precondition, and the source question is decided below it on the tracks — via
    /// <see cref="IsEmbedTerminalFor"/>, that is with the same rule as the upload itself (own marker
    /// of the source, refusal source-neutral). So there is only ONE reading rule here as well for "this
    /// source has it", and the refusal stays a verdict on the subtitle that no source
    /// keeps open forever.
    /// </para>
    /// <para>
    /// Without track evidence (file without embedded subtitles) the answer stays <c>false</c>: the marker
    /// can then be mapped to no source, and "do not skip" is the cautious
    /// side — the run works the item, and the chain decides there per source, instead of finishing the file
    /// on suspicion for all.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Media hash.</param>
    /// <param name="provider">The source in question (F-M499).</param>
    /// <returns>True when this source has nothing left to do on this file.</returns>
    public bool IsSubtitlesUploadedFor(string? mediaHash, SubtitleProvider provider)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return false;
        }

        // The marker says "this file is done" — without it there is nothing to skip, and the
        // expensive path (reading tracks) falls away for the normal case.
        if (_db.Files.FindById(mediaHash)?.SubtitlesUploadedAt == null)
        {
            return false;
        }

        var tracks = _db.Tracks.FindWhere(x => x.MediaHash == mediaHash).ToList();
        if (tracks.Count == 0)
        {
            return false; // no track evidence to which the marker could be mapped to a source
        }

        // The same question that the chain also poses per track: has THIS source finished this track?
        // Cost: one row read per track — once per item in the head of the run, not per candidate.
        return tracks.All(track => IsEmbedTerminalFor(mediaHash, track.SubPos, provider));
    }

    /// <summary>
    /// F-M562: the track signature of a file — the DIFFERENT (language, HI) pairs, sorted and
    /// concatenated. Not the number of text tracks: if a language lies twice in the file, it is ONE
    /// upload unit. Measured on "His &amp; Hers" S01E06 on 16.11.2026: 38 text tracks, four languages
    /// twice (FRA, POR, SPA, ZHO) → 34 units; with the track count as denominator the file would
    /// wrongly stand as open forever.
    /// </summary>
    /// <param name="pairs">The pairs of the file.</param>
    /// <returns>The signature, empty when the file has no dialogue track.</returns>
    public static string SignatureOf(IEnumerable<(string Language, bool HearingImpaired)> pairs) =>
        string.Join(
            "|",
            pairs.Select(p => p.Language.ToUpperInvariant() + (p.HearingImpaired ? "+HI" : string.Empty))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal));

    /// <summary>
    /// F-M557 (operator decision 16.11.2026: "All tracks processed in the run or skipped
    /// is done for the source?"): is the file done for THIS source? Stamp present **and** signature
    /// unchanged. The question is posed anew on every check — the stamp is the answer of one
    /// run, not a precondition one has to believe (F-M563).
    /// </summary>
    /// <param name="mediaHash">The media hash of the file.</param>
    /// <param name="provider">The source that is asked for.</param>
    /// <param name="signature">The current track signature of the file; empty = only the stamp counts.</param>
    /// <returns>True when this source has nothing left to do.</returns>
    /// <summary>F-M1019: the question whether the episode is complete.</summary>
    // F-M1019: self-measurement of the three questions of the source check. After F-M1017/F-M1018, 145 s
    // remained in this block without any of the three being proven as the cause. The wrappers below measure ONLY
    // (ticks per question and call count); they change no behaviour.
    private static long _completeTicks, _completeN, _terminalTicks, _terminalN, _pairsTicks, _pairsN;

    /// <summary>F-M1019: resets the self-measurement (start of a scan).</summary>
    public static void ResetGateStats()
    {
        _completeTicks = _completeN = _terminalTicks = _terminalN = _pairsTicks = _pairsN = 0;
    }

    /// <summary>F-M1019: the self-measurement as text for the profile line.</summary>
    /// <returns>Numbers, or null when nothing was measured.</returns>
    public static string? GateStats()
    {
        static long Ms(long ticks) => (long)(ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
        if (_completeN + _terminalN + _pairsN == 0)
        {
            return null;
        }

        return $"complete {_completeN}x {Ms(_completeTicks)} ms, terminal {_terminalN}x {Ms(_terminalTicks)} ms, "
            + $"pairs {_pairsN}x {Ms(_pairsTicks)} ms";
    }

    public bool IsCompleteFor(string? mediaHash, SubtitleProvider provider, string? signature)
    {
        long takt = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            return IsCompleteForGemessen(mediaHash, provider, signature);
        }
        finally
        {
            _completeTicks += System.Diagnostics.Stopwatch.GetTimestamp() - takt;
            _completeN++;
        }
    }

    private bool IsCompleteForGemessen(string? mediaHash, SubtitleProvider provider, string? signature)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return false;
        }

        // F-M668: the closure stamp of ONE source is a `file` row of the matrix; the track signature to
        // which it belongs stands beside it as a fingerprint. Thereby the signature belongs PER SOURCE — before,
        // it was a common column on the media row.
        var marke = SourceStore.FileMark(_db, mediaHash, Quelle(provider));
        if (!marke.IsClosed)
        {
            return false;
        }

        if (string.IsNullOrEmpty(signature))
        {
            return true;
        }

        return string.Equals(marke.Fingerprint ?? string.Empty, signature, StringComparison.Ordinal);
    }

    /// <summary>
    /// F-M620 (operator instruction 19.11.2026): opens ONE file for a new attempt — the
    /// closure stamps of the sources and the rejected track verdicts, nothing else.
    /// <para>
    /// WHY THIS IS NEEDED: the queue arises only from open stamps (F-M557/F-M563). If a
    /// stamp stands, the file is never looked at again — not even when demonstrably
    /// nothing was published for it. Measured on 18.11.2026: eleven episodes (Eyes, Taylor Swift) stood
    /// as "complete" in the store, while neither SubDL nor tvsubtitles had anything of them, and in
    /// the log there was not a single line for them that explained the verdict. The only available
    /// way out was the whole-store reset — disproportionate for eleven files.
    /// </para>
    /// <para>
    /// WHAT IS NOT TOUCHED: real uploads (<see cref="SubtitleStatus.Uploaded"/>) and the
    /// origin of a find (<c>SidecarEntity.Origin</c>). Both are evidence, not a verdict — whoever
    /// deletes it uploads the same file a second time. Only rows with
    /// <see cref="SubtitleStatus.Rejected"/> are removed; the row disappears entirely, because "no row means
    /// open" is the rule of the store, and an emptied status would be a row that nobody can
    /// explain any more.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Media hash of the file.</param>
    /// <param name="stamps">True when the closure stamps of the sources should fall.</param>
    /// <param name="verdicts">True when the rejected track verdicts should fall.</param>
    /// <returns>How many stamps and how many verdicts were removed.</returns>
    public (int Stamps, int Verdicts) ReopenForRetry(string? mediaHash, bool stamps, bool verdicts)
    {
        if (string.IsNullOrEmpty(mediaHash) || GetMedia(mediaHash) == null)
        {
            return (0, 0);
        }

        int stempel = 0;
        if (stamps)
        {
            // F-M668: the closure stamps are `file` rows of the matrix — one per source, with the signature
            // in the fingerprint. They fall with their signature, because the signature belongs to them.
            stempel = SourceStore.ClearFileMarks(_db, mediaHash);
        }

        int urteile = verdicts
            ? _db.Tracks.DeleteMany(x => x.MediaHash == mediaHash && x.Status == SubtitleStatus.Rejected)
            : 0;

        return (stempel, urteile);
    }

    /// <summary>
    /// F-M723 (operator instruction 24.11.2026: "reset drop down for all entries of the file from the
    /// plugin db"): forget EVERYTHING that the store says about ONE media file — track verdicts of every
    /// status (not only the rejected ones), their sidecars, the closure stamps and the markers of the
    /// subjects (verdict, evidence, bad download). The next scan sees the file as new.
    /// <para>
    /// Why this is not <see cref="ReopenForRetry"/>: that one opens only refusals and stamps and
    /// leaves "real" verdicts standing (re-up protection). Here the opposite is wanted and explicitly
    /// triggered by the operator — hence a path of its own and no extension of the retry path.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">The media hash of the file.</param>
    /// <returns>
    /// How many track rows, sidecars, stamps and markers fell — and how many were there BEFORE
    /// (<c>Found…</c>, F-M727). Without the found numbers "0 deleted" cannot be distinguished from
    /// "nothing there"; exactly that is what the open S01 question hung on.
    /// </returns>
    public (int Tracks, int Sidecars, int Stamps, int Marks, int FoundTracks, int FoundSidecars, bool Known) ForgetMedia(string? mediaHash)
    {
        if (string.IsNullOrEmpty(mediaHash) || GetMedia(mediaHash) is not { } media)
        {
            // F-M727: the file is UNKNOWN to the store — that is an answer, not a zero.
            return (0, 0, 0, 0, 0, 0, false);
        }

        // F-M723a (finding 24.11.2026 on the prod run): the reliable key is the FILE identifier,
        // not the media hash. `TrackId = TrackIdOf(FileId, segment)` — the rows hang on the file.
        // The media hash of a row can differ from that of the file (the file was repacked and
        // has carried a different OsHash since), then the search by `MediaHash` ran empty: 244 markers
        // fell, 0 track and 0 sidecar rows. Both keys are therefore asked.
        var spuren = _db.Tracks.FindAll()
            .Where(t => string.Equals(t.MediaHash, mediaHash, StringComparison.Ordinal)
                        || string.Equals(t.FileId, media.FileId, StringComparison.Ordinal))
            .ToList();
        // F-M727 (operator instruction 24.11.2026 "All 4"): the THIRD key. Sidecars carry
        // their own path, and it begins with the directory + file stem of the media file
        // ("<Folder>/<Stem>.<language>.<nn>.srt"). If a row lies under an identifier that has no
        // file row any more (file repacked, re-read), this comparison catches it —
        // without it the run stopped at 0 rows, although the .srt lay beside the file.
        string? stamm = null;
        if (!string.IsNullOrWhiteSpace(media.Path))
        {
            string? ordner = Path.GetDirectoryName(media.Path);
            string? name = Path.GetFileNameWithoutExtension(media.Path);
            if (!string.IsNullOrWhiteSpace(ordner) && !string.IsNullOrWhiteSpace(name))
            {
                stamm = Path.Combine(ordner, name);
            }
        }

        bool GehoertZurDatei(string? pfad) =>
            stamm != null
            && !string.IsNullOrWhiteSpace(pfad)
            && pfad.StartsWith(stamm + ".", StringComparison.Ordinal);

        var wagen = _db.Sidecars.FindAll()
            .Where(w => string.Equals(w.MediaHash, mediaHash, StringComparison.Ordinal)
                        || string.Equals(w.FileId, media.FileId, StringComparison.Ordinal)
                        || GehoertZurDatei(w.Path))
            .ToList();

        // The subjects first: the markers hang on track, sidecar and file identifiers. If the
        // rows were already gone, no marker could be assigned any more.
        var subjekte = new List<string> { media.FileId };
        subjekte.AddRange(spuren.Select(t => t.TrackId));
        subjekte.AddRange(wagen.Select(w => w.TrackId));

        int marken = 0;
        foreach (string subjekt in subjekte.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal))
        {
            marken += SourceStore.ForgetSubject(_db, subjekt);
        }

        int stempel = SourceStore.ClearFileMarks(_db, mediaHash);

        // F-M727a (finding 24.11.2026 on the prod run of 12.3.8.32): `Delete(id)` compares against the
        // KEY of the set, not against the identifier — tracks are keyed via `MediaHash + "|" + SubPos`,
        // sidecars via their content hash. With `track.TrackId` the call never matched
        // and silently returned `false`: 24 tracks and 123 sidecars FOUND, 0 deleted. `Remove`
        // takes the row itself and matches it via this key.
        int spurWeg = 0;
        foreach (var spur in spuren)
        {
            if (_db.Tracks.Remove(spur))
            {
                spurWeg++;
            }
        }

        int wagenWeg = 0;
        foreach (var wagenZeile in wagen)
        {
            if (_db.Sidecars.Remove(wagenZeile))
            {
                wagenWeg++;
            }
        }

        LogUtil.Normal(
            _logger,
            "[Sub Scribe-DB] forgot a whole file: {Tracks}/{FoundTracks} track row(s), {Sidecars}/{FoundSidecars} sidecar row(s), {Stamps} stamp(s), {Marks} mark(s).",
            spurWeg,
            spuren.Count,
            wagenWeg,
            wagen.Count,
            stempel,
            marken);

        return (spurWeg, wagenWeg, stempel, marken, spuren.Count, wagen.Count, true);
    }

    /// <summary>
    /// F-M576: the most recent closure stamp of this file, whatever the source — the time at which the
    /// file was last noted as done. The cheap head exit needs it for ONE
    /// question: could a loose sidecar have been added since? If the directory is older than
    /// this stamp, the directory listing is unnecessary (F-M88c: "settled files skip directory
    /// listings too"), and the head costs a glance again instead of a stream fetch.
    /// </summary>
    /// <param name="mediaHash">The media hash of the file.</param>
    /// <returns>The most recent stamp, null when no source has ever finished the file.</returns>
    public DateTime? NewestCompletionStamp(string? mediaHash)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return null;
        }

        DateTime? neuester = null;
        foreach (var quelle in SourceStore.MarkSources)
        {
            if (SourceStore.FileMark(_db, mediaHash, quelle).ClosedAt is { } wert
                && (neuester == null || wert > neuester.Value))
            {
                neuester = wert;
            }
        }

        return neuester;
    }

    /// <summary>
    /// F-M577 (variant B): is the rejection of this track an extraction failure that is old enough
    /// for a new attempt? The rejection itself stands in the existing store
    /// (<see cref="RejectReason.ExtractionFailed"/>) — no field of its own, no schema step. The
    /// point in time is that of the verdict row (<c>StatusAt</c>), which every write path sets anyway.
    /// </summary>
    /// <param name="mediaHash">The media hash of the file.</param>
    /// <param name="subPos">The stream position of the track.</param>
    /// <param name="ttl">How long such a rejection applies.</param>
    /// <returns>True when the track may be tried again.</returns>
    public bool ExtractRejectIsStale(string? mediaHash, int subPos, TimeSpan ttl)
    {
        if (string.IsNullOrEmpty(mediaHash) || subPos < 0)
        {
            return false;
        }

        var zeile = _db.Tracks.FindById(ScribeDbContext.EmbedKey(mediaHash, subPos));
        return zeile is { Reason: RejectReason.ExtractionFailed }
            && zeile.StatusAt is { } urteilAm
            && DateTime.UtcNow - urteilAm >= ttl;
    }

    /// <summary>F-M557: sets the closure stamp of this source together with the signature it belongs to.</summary>
    /// <param name="mediaHash">The media hash of the file.</param>
    /// <param name="provider">The source that is finished.</param>
    /// <param name="signature">The track signature of the run.</param>
    public void MarkCompleteFor(string? mediaHash, SubtitleProvider provider, string? signature)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return;
        }

        // F-M668: the closure verdict is a `file` row of the matrix, one per source, with the track signature
        // as fingerprint (F-M557/F-M562). Writing happens exclusively there.
        SourceStore.WriteFileMark(_db, _db.Files.FindById(mediaHash), mediaHash, Quelle(provider), DateTime.UtcNow, signature);
    }

    /// <summary>
    /// F-M557/F-M559 (operator correction 17.11.2026: "Is that not generally the goal, to write the
    /// verdict? A gap again already?"): the billing of a file for a source — **per track**,
    /// not per (language, HI) pair.
    /// <para>
    /// THE BUG of the pair version: the verdicts in the store stand per position (<see cref="MarkEmbed"/>),
    /// but the billing asked by language and HI. Two keys on the same rows are two
    /// truths: the head could prove per position that every text track was rejected (F-M541), and
    /// the billing found nine open pairs for the same file, because the ninth carried no tag
    /// (measured 17.11. on "Resident.Evil.2026": 9 open pairs, 8 languages listed, all 22 mst files
    /// ended in the F-M541 exit with open pairs). That is why there is no second verdict space here:
    /// what is asked is <see cref="IsEmbedTerminalFor"/> — the same rule that the exit and the
    /// enqueuer use.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">The media hash of the file.</param>
    /// <param name="provider">The source for which the billing happens.</param>
    /// <param name="positions">The positions of the dialogue tracks of this file.</param>
    /// <returns>The positions for which this source has nothing final yet.</returns>
    public List<int> OpenPositionsFor(string? mediaHash, SubtitleProvider provider, IEnumerable<int> positions)
    {
        var offen = new List<int>();
        if (string.IsNullOrEmpty(mediaHash))
        {
            return positions.ToList();
        }

        // F-M560: a source without an upload path holds nothing open.
        if (!Api.Endpoints.SubtitleEndpointCatalog.HasUploadPath(provider))
        {
            return offen;
        }

        foreach (int pos in positions.Distinct())
        {
            if (!IsEmbedTerminalFor(mediaHash, pos, provider))
            {
                offen.Add(pos);
            }
        }

        return offen;
    }

    /// <summary>
    /// F-M562: the track signature — position, language tag and HI per dialogue track, in position order.
    /// If it deviates on a later visit (track added, language swapped, remux), the file is
    /// open even if the stamp still stands. Positions instead of pairs, for the same reason as
    /// <see cref="OpenPositionsFor"/>: the verdict hangs on the track.
    /// </summary>
    /// <param name="positions">Position, language and HI of the dialogue tracks.</param>
    /// <returns>A stable string for the comparison.</returns>
    public static string PositionSignatureOf(
        IEnumerable<(int Position, string Language, bool HearingImpaired)> positions)
    {
        return string.Join(
            "|",
            positions
                .OrderBy(p => p.Position)
                .Select(p => p.Position.ToString("D3", System.Globalization.CultureInfo.InvariantCulture)
                    + ":" + (p.Language ?? string.Empty).ToUpperInvariant()
                    + (p.HearingImpaired ? "+HI" : string.Empty)));
    }

    /// <summary>
    /// F-M554 (finding 16.11.2026, "Why is nothing sent?"): the same question as
    /// <see cref="IsSubtitlesUploadedFor(string?, SubtitleProvider)"/>, but against the tracks that
    /// REALLY lie in the file.
    /// <para>
    /// THE BUG: the version without positions judged the rows that the store KNOWS
    /// (<c>Embeds.Find(MediaHash)</c>). If it knows only a part — for instance because an earlier version broke off
    /// on this file or because tracks were added later —, then all known
    /// rows are done and the file counted as "finished", although most tracks were never looked at.
    /// The enqueuer, by contrast, asks the real positions and says "open"; the head then threw the item
    /// away in EVERY cycle. Measured in the 21:09 cycle: 285 files with
    /// <c>upload file-complete for every upload source</c>, 0 Uploads.
    /// </para>
    /// <para>
    /// The assurance remains: without a file marker there is nothing to skip (the marker is the
    /// precondition), and without track evidence neither. In addition EVERY required position must be
    /// done for this source — the rule for "done" is unchanged
    /// <see cref="IsEmbedTerminalFor"/>.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Media hash.</param>
    /// <param name="provider">The source in question.</param>
    /// <param name="requiredPositions">The tracks that the file really has.</param>
    /// <returns>True when this source has nothing left to do on this file.</returns>
    public bool IsSubtitlesUploadedFor(string? mediaHash, SubtitleProvider provider, IEnumerable<int> requiredPositions)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return false;
        }

        var need = requiredPositions.Where(p => p >= 0).Distinct().ToList();
        if (need.Count == 0)
        {
            // No track known: then the old reading (row evidence) decides, not chance.
            return IsSubtitlesUploadedFor(mediaHash, provider);
        }

        if (_db.Files.FindById(mediaHash)?.SubtitlesUploadedAt == null)
        {
            return false;
        }

        // A file is finished only when the marker stands AND every existing track for this source is
        // done. Rows that the store knows additionally do not disturb — they are done.
        return need.All(p => IsEmbedTerminalFor(mediaHash, p, provider));
    }

    // ------------------------------------------------- the download mark is GONE
    //
    // F-M283 (user decision 02.10.2026): `MarkSubtitlesDownloaded`, `IsSubtitlesDownloaded`,
    // `GetDownloadedLanguages`, `CoversLanguages`, `FindStaleDownloadedLanguages` and
    // `InvalidateDownloadedMark` used to live here. They are removed, not deprecated.
    //
    // The mark was a SECOND truth beside the rows that describe the subtitles themselves: a
    // timestamp plus a comma-separated language list on the file record, written when a run believed
    // everything was settled. Two readers then had to agree about it forever, and they did not —
    // the complete-mark short-circuit asked the disk PLUS the stored variant verdict while the
    // withhold check that decided whether to WRITE the mark asked the disk alone. A variant embedded
    // in the container therefore had a registry verdict and no sidecar, the withhold check reported
    // `no file evidence`, refused the mark, and the item stayed due: measured on the live library,
    // 35 marks withheld and 41 downloads in one run against a 50/day limit, with the same content
    // hash on three consecutive days because the regular subtitle was fetched over the file that
    // was already there.
    //
    // Completeness is now DERIVED on every ask, from the evidence that describes the subtitles —
    // see `SubtitleCoverage.Read`. Nothing can drift because there is no second copy of the answer
    // left to drift, and a deletion needs no invalidation step: removing `Movie.de.sdh.srt` removes
    // its evidence and the pair is simply open again.
    //
    // The cost is deliberate and small: an item with nothing open is no longer skipped by a stored
    // stamp, so every run asks the question locally. That is a directory listing and an indexed
    // lookup, not an API call — and it is the point, because the answer can no longer be stale.

    /// <summary>
    /// F-M283: the pairs of this file that have NO evidence — what is open for it right now.
    /// <para>
    /// This is the one question the download pipeline, the seeder and the refresh all ask, and it
    /// replaces the mark-based pair of readers (`IsSubtitlesDownloaded` and the withhold check).
    /// Because both callers now go through <see cref="SubtitleCoverage"/>, they cannot be fed
    /// different evidence and disagree — which is what kept a complete item looking due forever.
    /// </para>
    /// </summary>
    /// <param name="mediaPath">Path to the media file.</param>
    /// <param name="required">Pairs the caller requires (regular, plus variant when the switch is on).</param>
    /// <param name="embeddedLanguages">Language-level embedded evidence the caller holds, or null.</param>
    /// <returns>The open pairs, in the order given.</returns>
    public List<SubtitleRef> OpenPairs(
        string? mediaPath,
        IEnumerable<SubtitleRef> required,
        IEnumerable<string>? embeddedLanguages = null,
        bool onlyOwnDownloads = false,
        bool countOriginals = false,
        IReadOnlyList<(string Path, string? Lang, bool HearingImpaired, bool Forced)>? listing = null,
        bool listDirectory = true)
        => SubtitleCoverage
            .Read(this, mediaPath, embeddedLanguages, onlyOwnDownloads, countOriginals, listing, listDirectory)
            .Open(required);


    /// <summary>
    /// F-M234 (A): sidecar rows whose stored file path no longer exists.
    /// <para>
    /// Callers MUST have verified the roots first (see the refresh task): an unmounted volume
    /// reports every path as missing, and forgetting valid verdicts would be far worse than keeping
    /// a stale one. Rows without a stored path are never returned — "unknown" is not "deleted".
    /// </para>
    /// </summary>
    /// <returns>Content hashes of the vanished sidecars.</returns>
    public List<string> GetSidecarsMissingFromDisk()
    {
        return _db.Sidecars.FindAll()
            .Where(s => !string.IsNullOrEmpty(s.Path) && !System.IO.File.Exists(s.Path!))
            .Select(s => s.ContentHash ?? string.Empty)
            .ToList();
    }

    /// <summary>
    /// F-M234 (A): forgets sidecar verdicts (uploaded/rejected/downloaded) whose file is gone.
    /// <para>
    /// The content hash is the key, so the row is only meaningful while the content exists on
    /// disk. A forgotten row means the item is judged again if the subtitle ever comes back.
    /// </para>
    /// </summary>
    /// <param name="contentHashes">Content hashes to forget.</param>
    /// <returns>Number of rows removed.</returns>
    public int ForgetSidecars(IEnumerable<string> contentHashes)
    {
        int removed = 0;
        foreach (var hash in contentHashes)
        {
            if (!string.IsNullOrEmpty(hash) && _db.Sidecars.Delete(hash))
            {
                removed++;
            }
        }

        if (removed > 0)
        {
            LogUtil.Detail(_logger, "[Sub Scribe-DB] forgot {N} vanished sidecar verdict(s)", removed);
        }

        return removed;
    }

    /// <summary>
    /// F-M258: embedded rows of a file that no longer match any track of that file.
    /// <para>
    /// A sidecar has a FILE beside the media, so its evidence can be probed with
    /// <see cref="File.Exists"/> (<see cref="GetSidecarsMissingFromDisk"/>). An embedded track has
    /// no file — its evidence is the stream list, which only a caller holding the item can read.
    /// </para>
    /// <para>
    /// F-M266 (30.09.2026): this sweep is for OBSERVATIONS, and a VERDICT is out of its reach.
    /// The comparison below is only meaningful for a row whose language the caller's stream list
    /// can name. An untagged track is invisible to that list BY CONSTRUCTION — the shared reader
    /// (<c>SidecarNaming.EmbeddedTracks</c>) drops every position whose tag does not map — so a row
    /// for such a track looked "stale" on every single run and was deleted. That destroyed two
    /// kinds of work: the uploader's own verdict (<c>rejected / und-too-small</c>, stored with
    /// Language="UN") and the detection attempt record, both of which exist precisely for the
    /// tracks that cannot be resolved. Losing the first re-opens a settled question; losing the
    /// second re-opens the media file. Neither is this method's business.
    /// </para>
    /// <para>
    /// Hence: a terminal row (uploaded/rejected) and a row carrying a detection attempt are kept
    /// unconditionally. Only plain observations are judged on their facts. The cost is that a
    /// verdict for a stream that has genuinely disappeared stays on disk; that is the cheap side of
    /// the trade, and the hash changes when a file is really rewritten, which retires the row
    /// through the identity move instead.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="currentTracks">The tracks the file has NOW, as (position, language, HI).</param>
    /// <returns>Removed rows.</returns>
    public int ForgetStaleEmbeds(string? mediaHash, IEnumerable<(int SubPos, string Lang, bool HearingImpaired, bool Forced)> currentTracks, IReadOnlyCollection<int>? livePositions = null)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return 0;
        }

        var current = currentTracks.ToList();
        var present = current.ToDictionary(t => t.SubPos, t => (t.Lang, t.HearingImpaired, t.Forced));

        // F-M258: which positions still EXIST, as opposed to which ones answered with a language.
        // A track whose tag the caller could not read is not evidence of a deletion — Jellyfin
        // caches its stream list, so a container corrected earlier in the cycle still reports no
        // language, and a row for such a track must survive. Null keeps the older behaviour and
        // infers existence from the readable tracks, which is what the callers that already know
        // the list expect.
        var live = livePositions != null
            ? new HashSet<int>(livePositions)
            : new HashSet<int>(present.Keys);

        var stored = GetEmbeds(mediaHash);
        int removed = 0;

        foreach (var row in stored)
        {
            // A verdict is not the caller's business (see the summary). This row records a
            // decision about the subtitle or the work already spent on it, and the caller's stream
            // list cannot contradict either — it cannot even SEE the positions this concerns.
            bool terminal = string.Equals(row.Status, SubtitleStatus.Uploaded, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(row.Status, SubtitleStatus.Rejected, StringComparison.OrdinalIgnoreCase);
            if (terminal || row.DetectionAttemptedAt != null)
            {
                continue;
            }

            // The position is gone: the row describes a stream the file no longer has.
            if (!live.Contains(row.SubPos))
            {
                _db.Tracks.Remove(row);
                removed++;
                LogUtil.Debug(_logger, "[Sub Scribe-DB] forgot stale embed {Media}|{Pos} {Lang} (HI={Hi}, position gone)",
                    mediaHash, row.SubPos, row.Language, row.HearingImpaired);
                continue;
            }

            // The position exists but the caller could not read its language — no verdict.
            if (!present.TryGetValue(row.SubPos, out var now))
            {
                continue;
            }

            // The position exists AND answered: only a real disagreement is evidence.
            bool keep = string.Equals(row.Language, now.Lang, StringComparison.OrdinalIgnoreCase)
                        && row.HearingImpaired == now.HearingImpaired;
            if (keep)
            {
                continue;
            }

            _db.Tracks.Remove(row);
            removed++;
            LogUtil.Debug(_logger, "[Sub Scribe-DB] forgot stale embed {Media}|{Pos} {Lang} (HI={Hi})",
                mediaHash, row.SubPos, row.Language, row.HearingImpaired);
        }

        if (removed > 0)
        {
            RefreshMediaAggregates(mediaHash);
        }

        return removed;
    }

    /// <summary>
    /// F-M234 (C): the distinct roots the sidecar paths live under. Same two-level derivation as
    /// the oshash cache: the refresh verifies each root exists AND lists cleanly before forgetting
    /// anything, so an offline mount cannot wipe verdicts.
    /// </summary>
    /// <returns>Candidate roots.</returns>
    public List<string> GetSidecarRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in _db.Sidecars.FindAll())
        {
            if (string.IsNullOrEmpty(s.Path))
            {
                continue;
            }

            var parts = s.Path!.Split('/', StringSplitOptions.RemoveEmptyEntries);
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

    /// <summary>Records when a search last ran for this file and for which languages.</summary>
    /// <param name="mediaHash">Media hash.</param>
    /// <param name="languages">Target languages of the search.</param>
    public void MarkSearched(string? mediaHash, IReadOnlyList<string> languages)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return;
        }

        var normalized = Language.LanguageMapper.CanonicalList(string.Join(",", languages));
        var now = DateTime.UtcNow;
        _db.EnsureFile(mediaHash, m =>
        {
            m.LastSearchUtc = now;
            m.LastSearchLanguages = normalized;
        });
    }

    /// <summary>
    /// Patches the media record's identifying metadata (ids, season/episode, SubDL release id).
    /// <para>
    /// Kept apart from the verdict writers: this describes the FILE, while uploading describes a
    /// subtitle. The two used to be written by one call, which is why every upload wrote a media
    /// patch and a pair row and a position row for a single event.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Media hash.</param>
    /// <param name="imdbId">IMDb id of the movie, or of the SERIES for an episode.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number.</param>
    /// <param name="sdId">SubDL release id.</param>
    /// <param name="tmdbId">TMDb id of the movie, or of the SERIES for an episode.</param>
    public void PatchMediaMetadata(string? mediaHash, string? imdbId, int season, int? episode,
                                   string? sdId = null, string? tmdbId = null)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return;
        }

        _db.EnsureFile(mediaHash, m =>
        {
            if (!string.IsNullOrEmpty(imdbId))
            {
                m.ImdbId = imdbId;
            }

            if (!string.IsNullOrEmpty(tmdbId))
            {
                m.TmdbId = tmdbId;
            }

            if (!string.IsNullOrEmpty(sdId))
            {
                m.SdId = sdId;
            }

            if (season > 0)
            {
                m.Season = season;
                m.IsSeries = true;
            }

            if (episode.HasValue && episode.Value > 0)
            {
                m.Episode = episode;
                m.IsSeries = true;
            }
        });
    }

    // ------------------------------------------------------------- aggregates

    /// <summary>
    /// Recomputes the derived per-file aggregate: which languages are present.
    /// <para>
    /// F-M283 (user decision 02.10.2026): the hearing-impaired aggregate was removed with the rest
    /// of the file-level HI state. Whether a file carries a variant is a property of its individual
    /// subtitle DATA (each with its own language and its own flag), not of the file — and as a file
    /// flag it was written here and read nowhere, a second truth that could only ever drift. The
    /// language list stays: it is a genuine summary of the rows beneath the file.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Media hash.</param>
    private void RefreshMediaAggregates(string mediaHash)
    {
        var tracks = GetEmbeds(mediaHash);
        if (tracks.Count == 0)
        {
            return;
        }

        var languages = Language.LanguageMapper.CanonicalList(string.Join(",", tracks.Select(t => t.Language)));

        _db.EnsureFile(mediaHash, m =>
        {
            m.LanguagesAvailable = languages;
        });
    }

    // --------------------------------------------------------------- plumbing

    /// <summary>
    /// F-M602 (operator approval 18.11.2026: "Yes"): opens a write bracket on the store. Measured
    /// on 18.11.2026 in the upload run: 320 <c>media upsert</c> + 123 <c>embed</c> writes with
    /// median 99 ms / mean 238 ms — 105 s of 257 s runtime (41 %) went for single commits.
    /// The store has long been able to bundle that (<c>ScribeSqliteContext.BeginBatch</c>, limit 500 rows);
    /// the runs simply never opened the bracket.
    /// </summary>
    public void BeginBatch() => _db.BeginBatch();

    /// <summary>F-M602: closes the write bracket and writes what it collected.</summary>
    public void EndBatch() => _db.EndBatch();

    /// <summary>No-op flush: the store persists at the point of the write.</summary>
    /// <summary>
    /// F-M614: writes what is open in memory to the file immediately. Until 18.11.2026 that was an
    /// empty method — the callers believed in a flush, and the rows lay until the end of the run in
    /// the F-M602 bracket. A restart in the middle of the run rolled them back.
    /// </summary>
    public void Flush() => _db.FlushPending();

    /// <summary>Runs a write and flushes. Kept so call sites read as a unit of work.</summary>
    /// <param name="mark">The write to perform.</param>
    public void MarkAndFlush(Action mark)
    {
        mark();
    }

    /// <summary>
    /// F-M580 (operator instruction 17.11.2026: "The intention has already been communicated several
    /// times. It is a verdict, close pair."): a stored verdict closes the pair — also for a
    /// sidecar file whose ruling hangs on the CONTENT and not on a position. F-M557 long ago fixed the
    /// same final state for embedded tracks; the pair question lacked the counterpart because
    /// it only read upload markers. Consequence in production (17.11.2026, `Best.Medicine.S02E06`): five times
    /// "still open: tvsubtitles, subdl" → SKIP as "identical subtitle already known in this file" →
    /// "no stream survived local screening", counted anew every round, never sent.
    /// </summary>
    /// <param name="mediaHash">The media hash of the file.</param>
    /// <param name="language">The language of the pair.</param>
    /// <param name="hearingImpaired">The HI tag of the pair.</param>
    /// <returns>True when a stored content verdict has decided the pair.</returns>
    public bool PairIsDecided(string? mediaHash, string language, bool hearingImpaired)
    {
        if (string.IsNullOrEmpty(mediaHash) || string.IsNullOrWhiteSpace(language))
        {
            return false;
        }

        // F-M557: the store keeps ISO (ENG), not the code of the source (EN).
        language = Language.LanguageMapper.Canonical(language) ?? language;

        // F-M582 (operator instruction 17.11.2026: "It must be duplicate to the same source. It should
        // be uploaded to tvst even if it already exists at subdl."): a content verdict closes the
        // pair only when the text must go up NOWHERE any more — that is, only with a known origin (it was
        // downloaded, F-M487). If the origin is unknown, "present again in this file" is no
        // duplicate for a source but a candidate: the pair stays open and the chain gets it.
        bool DarfNirgendsHoch(string? contentHash) =>
            !string.IsNullOrEmpty(contentHash) && GetOrigin(contentHash).Origin is not null;

        // F-M586: a language verdict closes the pair without a content question — it does not say "we have
        // the text", but "no source carries this language". It is written only when the pair
        // is covered anyway (see SettleDuplicateContent), so that a SubDL switched on later
        // does not sit on a verdict that arose only from the switch position.
        bool spracheNirgends = GetEmbeds(mediaHash).Any(x => x.Language == language
                && x.HearingImpaired == hearingImpaired
                && x.Status == SubtitleStatus.Rejected
                && x.Reason == RejectReason.UnsupportedLanguage)
            || GetSidecars(mediaHash).Any(x => x.Language == language
                && x.HearingImpaired == hearingImpaired
                && x.Status == SubtitleStatus.Rejected
                && x.Reason == RejectReason.UnsupportedLanguage);

        return spracheNirgends
            || GetEmbeds(mediaHash).Any(x => x.Language == language
                && x.HearingImpaired == hearingImpaired
                && x.Status == SubtitleStatus.Rejected
                && x.Reason == RejectReason.DuplicateContent
                && DarfNirgendsHoch(x.ContentHash))
            || GetSidecars(mediaHash).Any(x => x.Language == language
                && x.HearingImpaired == hearingImpaired
                && x.Status == SubtitleStatus.Rejected
                && x.Reason == RejectReason.DuplicateContent
                && DarfNirgendsHoch(x.ContentHash));
    }

    /// <summary>
    /// F-M583 (operator instruction 17.11.2026: "Once in the store reset duplicate self and duplicate
    /// content, then normalise again"): discards verdicts that have NO evidence.
    /// <para>
    /// A verdict here is <c>duplicate-self-echo</c> or <c>duplicate-content</c>. It only has
    /// standing if some source demonstrably holds the text (upload marker or
    /// upload timestamp) or if the origin is known (downloaded — the text must not go up
    /// anywhere, F-M487). If both are missing, the ruling was a claim: it arose from queue and
    /// language checks (F-M581) or from evidence that cannot be found again. The row is
    /// deleted — "deleted" means "unknown", and the next run judges anew.
    /// </para>
    /// <para>
    /// Idempotent: what is gone once does not come back; a run without such rows reports 0.
    /// </para>
    /// </summary>
    /// <returns>Number of discarded rows (embedded + sidecar).</returns>
    public int ClearVerdictsWithoutEvidence()
    {
        // F-M583/F-M668: a verdict only has standing if some source has closed the pair
        // (marker with timestamp or submission id in the matrix) or if the origin is known.
        bool OhneBeleg(string? mediaHash, string language, bool? hearingImpaired, string status, string? reason,
            (string? Origin, string? OriginId) herkunft)
        {
            if (!string.Equals(status, SubtitleStatus.Rejected, StringComparison.Ordinal))
            {
                return false;
            }

            if (!string.Equals(reason, RejectReason.SelfEcho, StringComparison.Ordinal)
                && !string.Equals(reason, RejectReason.DuplicateContent, StringComparison.Ordinal))
            {
                return false;
            }

            bool marke = AnySourceClosed(mediaHash, language, hearingImpaired ?? false);

            return !marke && herkunft.Origin is null;
        }

        // F-M1057: the check reads an ANSWER (key and the fields it needs), no
        // 13,431 objects. Only what the check objects to is removed — and that row is fetched
        // individually, because only the tracked instance can be deleted.
        int entfernt = 0;
        var spurAuskunft = _db.Tracks.Project(x => new
        {
            x.TrackId, x.MediaHash, x.Language, x.HearingImpaired, x.Status, x.Reason, x.ContentHash
        });

        foreach (var zeile in spurAuskunft)
        {
            if (OhneBeleg(zeile.MediaHash, zeile.Language, zeile.HearingImpaired, zeile.Status, zeile.Reason,
                    GetOrigin(zeile.ContentHash)))
            {
                // F-M1225: TrackIds enthalten '#' als Segment-Trenner; FindById wertet diesen
                // aus und findet die Zeile nicht. Die eindeutige Suche ueber den Geschaeftsschluessel
                // ist hier der korrekte Weg.
                var spur = _db.Tracks.FindOneWhere(x => x.TrackId == zeile.TrackId);
                if (spur != null)
                {
                    _db.Tracks.Remove(spur);
                    entfernt++;
                }
            }
        }

        var wagenAuskunft = _db.Sidecars.Project(x => new
        {
            x.TrackId, x.MediaHash, x.Language, x.HearingImpaired, x.Status, x.Reason, x.Origin
        });

        foreach (var zeile in wagenAuskunft)
        {
            if (OhneBeleg(zeile.MediaHash, zeile.Language, zeile.HearingImpaired, zeile.Status, zeile.Reason,
                    (zeile.Origin, SourceStore.OriginIdOf(_db, zeile.TrackId, zeile.Origin))))
            {
                var wagen = _db.Sidecars.FindOneWhere(x => x.TrackId == zeile.TrackId && x.Origin == zeile.Origin);
                if (wagen != null)
                {
                    _db.Sidecars.Remove(wagen);
                    entfernt++;
                }
            }
        }

        return entfernt;
    }

    /// <inheritdoc />
    public void Dispose()
    {
    }
    /// <summary>
    /// F-M951: merges the source notes of two rows that were recognised as the same file.
    /// Per source the more recent time wins — an older note must not replace a newer one.
    /// </summary>
    /// <param name="links">The note of the remaining row, or null.</param>
    /// <param name="rechts">The note of the disappearing row, or null.</param>
    /// <returns>The merged form for the column.</returns>
    private static string? MergePerSource(string? links, string? rechts)
    {
        static Dictionary<string, string> Teile(string? roh)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string teil in (roh ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int gleich = teil.IndexOf('=', StringComparison.Ordinal);
                if (gleich > 0)
                {
                    map[teil[..gleich]] = teil[(gleich + 1)..];
                }
            }

            return map;
        }

        var zusammen = Teile(links);
        foreach (var paar in Teile(rechts))
        {
            if (!zusammen.TryGetValue(paar.Key, out string? vorhanden)
                || string.CompareOrdinal(paar.Value, vorhanden) > 0)
            {
                zusammen[paar.Key] = paar.Value;
            }
        }

        return zusammen.Count == 0
            ? null
            : string.Join(';', zusammen.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key}={x.Value}"));
    }

}
