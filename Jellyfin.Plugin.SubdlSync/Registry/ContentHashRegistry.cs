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
    /// F-M512: die Medienart, die der STORE für dieses Medium festhält — wahr = Serie, falsch = Film,
    /// <c>null</c> = die Zeile sagt nichts.
    /// <para>
    /// WARUM DIESE QUELLE ZULÄSSIG IST: <see cref="FileEntity.IsSeries"/> ist der einzige Ort, an dem
    /// ein früherer Lauf die TMDb-korrigierte Art hinterlegt hat — <see cref="PatchMediaMetadata"/>
    /// schreibt sie zusammen mit den Kennungen, und <c>true</c> kann nur entstehen, wenn Staffel oder
    /// Folge wirklich aufgelöst wurden. Die Datei-Auflösung der Pipelines darf Jellyfins Typ
    /// überschreiben (UploadPipeline: Dateiname, dann TMDb); ohne diese Zeile würde der Einreiher die
    /// überschriebene Art nicht sehen und die Adresse der Familie am falschen Typ wählen.
    /// </para>
    /// <para>
    /// ES IST EINE ABFRAGE, KEIN NETZZUGRIFF: ein Nachschlagen über den Primärschlüssel
    /// (<c>media.Id</c> = der Medien-Hash), kein TMDb-Aufruf, kein Dateizugriff — der Hash kommt vom
    /// Aufrufer. Deshalb darf die Frage im Scan je Item gestellt werden.
    /// </para>
    /// <para>
    /// <c>false</c> TRÄGT NUR MIT BELEG. Die Spalte ist ein <c>bool</c> ohne „unbekannt": jede Zeile,
    /// die irgendein Lauf anlegt (<c>EnsureMedia</c> in der Beobachtung, <c>MarkSearched</c>, ein
    /// Seitenträger), steht auf <c>false</c>, ohne dass je jemand die Art geprüft hätte. Eine Serie
    /// mit einer solchen Zeile als Film zu lesen wäre genau der Fehler, den F-M512 schliesst — nur
    /// andersherum. Als Film zählt die Zeile deshalb erst, wenn ein Lauf sie WIRKLICH aufgelöst hat:
    /// dann stehen IMDb-/TMDb-Kennungen da (derselbe Patch, derselbe Aufruf), und die Art ist
    /// <c>false</c>, weil sie keine Serie ist. Fehlt beides, antwortet diese Methode <c>null</c> —
    /// „lieber ein Item zu viel" (F-M499/F-M509): der Aufrufer fällt dann auf Jellyfins Typ zurück.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Medien-Hash (OSHash) des Mediums; leer heisst „kein Medium bekannt".</param>
    /// <returns>Wahr für eine Serie, falsch für einen aufgelösten Film, null wenn die Zeile nichts sagt.</returns>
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

        // Staffel/Episode sind der zweite, unabhängige Beleg derselben Aussage — sie stehen nur bei
        // einer Serie, und ein Bestand aus älteren Builds kann sie ohne IsSeries tragen.
        if (row.IsSeries || row.Season is > 0 || row.Episode is > 0)
        {
            return true;
        }

        // Aufgelöst und trotzdem keine Serie: die Kennungen beweisen den Lauf, nicht die Schreibweise.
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

    // ------------------------------------------------- F-M517: die Zeile über den PFAD
    // Der Medien-Hash ist die Identität einer Zeile — aber er ist nicht immer zu haben: eine Datei,
    // die (noch) nicht gelesen werden kann (fehlendes Ziel eines Symlinks, Rechte, ein Lauf, der die
    // Datei nach dem Schreiben eines Tags noch nicht wieder gehasht hat), liefert `GetMediaHash`
    // = null. Die ZEILE existiert dann trotzdem, denn sie wurde von einem früheren Lauf über ihren
    // Hash angelegt und trägt ihren Pfad. Genau diese Zeile ist über `Path` eindeutig adressierbar.
    //
    // Geschrieben wird dieselbe Spalte (MsubMovieId/TvstShowId) — es gibt keinen zweiten Speicherweg,
    // nur einen zweiten Weg, die Zeile zu FINDEN. Ist der Pfad nicht eindeutig (keine Zeile, oder
    // mehrere), wird NICHTS geschrieben: geraten wird hier nicht.

    /// <summary>
    /// F-M517: alle Medienzeilen, die diesen Pfad tragen — die Grundlage der Pfad-Adressierung.
    /// </summary>
    /// <param name="mediaPath">Der Pfad der Mediendatei.</param>
    /// <returns>Die Zeilen; leer, wenn keine den Pfad trägt.</returns>
    public List<FileEntity> MediaAtPath(string? mediaPath)
    {
        if (string.IsNullOrWhiteSpace(mediaPath))
        {
            return new List<FileEntity>();
        }

        return _db.Files.FindWhere(m => m.Path == mediaPath);
    }

    /// <summary>
    /// F-M517: die Filmnummer der dritten Quelle, gelesen über den PFAD — für den Fall, dass kein
    /// Medien-Hash bekannt ist. Nur eine EINDEUTIGE Zeile antwortet; bei mehreren sagt der Store
    /// nichts, statt eine der Zeilen zu wählen.
    /// </summary>
    /// <param name="mediaPath">Der Pfad der Mediendatei.</param>
    /// <returns>Die gespeicherte Nummer, oder null.</returns>
    public string? MsubMovieIdAtPath(string? mediaPath)
    {
        var rows = MediaAtPath(mediaPath);
        return rows.Count == 1 ? rows[0].MsubMovieId : null;
    }

    /// <summary>
    /// F-M517: die Seriennummer von tvsubtitles, gelesen über den PFAD — dieselbe Regel wie
    /// <see cref="MsubMovieIdAtPath"/>.
    /// </summary>
    /// <param name="mediaPath">Der Pfad der Mediendatei.</param>
    /// <returns>Die gespeicherte Nummer, oder null.</returns>
    public string? TvstShowIdAtPath(string? mediaPath)
    {
        var rows = MediaAtPath(mediaPath);
        return rows.Count == 1 ? rows[0].TvstShowId : null;
    }

    /// <summary>
    /// F-M517: schreibt die Filmnummer der dritten Quelle ans Medium — über den Hash, sonst über den
    /// Pfad. Dieselbe Spalte in beiden Fällen.
    /// </summary>
    /// <param name="mediaHash">Medien-Hash, wenn bekannt.</param>
    /// <param name="mediaPath">Pfad der Mediendatei (die zweite Adresse der Zeile).</param>
    /// <param name="movieId">Die Nummer des Films bei moviesubtitles.org.</param>
    /// <returns>Wie geschrieben wurde — oder <see cref="MediaNumberWrite.None"/>.</returns>
    public MediaNumberWrite SetMsubMovieId(string? mediaHash, string? mediaPath, int movieId)
        => SetMediaNumber(
            mediaHash,
            mediaPath,
            media => media.MsubMovieId = movieId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// F-M517: schreibt die Seriennummer von tvsubtitles ans Medium — dieselbe Regel wie
    /// <see cref="SetMsubMovieId"/>.
    /// </summary>
    /// <param name="mediaHash">Medien-Hash, wenn bekannt.</param>
    /// <param name="mediaPath">Pfad der Mediendatei.</param>
    /// <param name="showId">Die Nummer der Serie bei tvsubtitles.net.</param>
    /// <returns>Wie geschrieben wurde — oder <see cref="MediaNumberWrite.None"/>.</returns>
    public MediaNumberWrite SetTvstShowId(string? mediaHash, string? mediaPath, int showId)
        => SetMediaNumber(
            mediaHash,
            mediaPath,
            media => media.TvstShowId = showId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// F-M769: die Nummer, die DIESES Medium bei einer Quelle hat — gelesen über den Hash, sonst über den
    /// Pfad, in dem Feld, das die Quelle nennt (<c>tvst</c>, <c>mst</c>). Das ist der quellenneutrale Weg
    /// für den Satz „was die Quelle gerade selbst aufgelöst hat, merken wir uns".
    /// </summary>
    /// <param name="mediaHash">Medien-Hash, wenn bekannt.</param>
    /// <param name="mediaPath">Pfad der Mediendatei.</param>
    /// <param name="field">Das Feld (<c>tvst</c> oder <c>mst</c>).</param>
    /// <returns>Die gespeicherte Nummer, oder null.</returns>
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
    /// F-M769: schreibt die Nummer, die eine Quelle selbst aufgelöst hat, in ihr Feld — derselbe eine
    /// Schreibweg wie <see cref="SetTvstShowId"/> und <see cref="SetMsubMovieId"/>, nur mit dem Feldnamen,
    /// den die Quelle nennt.
    /// </summary>
    /// <param name="mediaHash">Medien-Hash, wenn bekannt.</param>
    /// <param name="mediaPath">Pfad der Mediendatei.</param>
    /// <param name="field">Das Feld (<c>tvst</c> oder <c>mst</c>).</param>
    /// <param name="number">Die Nummer.</param>
    /// <returns>Wie geschrieben wurde — oder <see cref="MediaNumberWrite.None"/>.</returns>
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
    /// F-M517: der eine Schreibweg für beide Nummern. Hash zuerst (die Zeile ist dann per Id
    /// adressiert), Pfad als zweite Adresse — und nur, wenn genau EINE Zeile ihn trägt.
    /// </summary>
    /// <param name="mediaHash">Medien-Hash, wenn bekannt.</param>
    /// <param name="mediaPath">Pfad der Mediendatei.</param>
    /// <param name="write">Die Mutation (eine Spalte).</param>
    /// <returns>Wie geschrieben wurde — oder <see cref="MediaNumberWrite.None"/>.</returns>
    private MediaNumberWrite SetMediaNumber(string? mediaHash, string? mediaPath, Action<FileEntity> write)
    {
        ArgumentNullException.ThrowIfNull(write);

        if (!string.IsNullOrEmpty(mediaHash))
        {
            // Der Pfad geht mit: eine neu angelegte Zeile ist danach auch über ihn zu finden.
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

        // Kein Hash, und der Pfad ist keine Adresse: keine Zeile oder mehrere. Hier wird nichts
        // geschrieben und nichts gewählt — der Aufrufer sagt dann die Wahrheit ins Log.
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

        // 1. file — F-M671: die DATEI BEHÄLT IHRE KENNUNG. Ein neuer Hash ist eine neue Eigenschaft
        // derselben Datei, nicht eine neue Datei; die Zeile wird umgehängt statt ersetzt. Trägt eine
        // zweite Zeile den neuen Hash schon (ein Lauf hat die umgeschriebene Datei vorher gesehen), ist
        // das derselbe Fall zweimal — die jüngere Zeile bleibt, ihre Spuren wandern mit.
        var alt = _db.Files.FindById(oldHash);
        if (alt == null)
        {
            // Keine Zeile unter dem alten Hash: es gibt nichts umzuhängen. Ein neuer Hash ohne alte
            // Zeile ist ein Neuanfang, keine Umbenennung.
            return 0;
        }

        var kollision = _db.Files.FindById(newHash);
        bool zusammenlegen = kollision != null && !ReferenceEquals(kollision, alt);

        if (!zusammenlegen)
        {
            // DIESELBE ZEILE, neuer Hash. F-M671: die Kennung bleibt — ein neuer Hash ist eine neue
            // Eigenschaft der Datei, nicht eine neue Datei. Die Spuren und Seitenwagen hängen an der
            // DATEI; ihr Schlüssel (Datei, Spur) ist von der Adresse unberührt.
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

        // ZWEI ZEILEN TRAGEN DANACH DENSELBEN HASH: die alte (der Stand von vor dem Umschreiben) und
        // die Zeile, die ein Lauf für die umgeschriebene Datei schon angelegt hat. Die jüngere bleibt —
        // sie kennt die Datei nach dem Schreiben. Die Spuren der alten ziehen unter sie um; ihr
        // Schlüssel ist (Datei, Spur), und unter einer ANDEREN Datei ist eine Spur eine andere Spur.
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
        // F-M951: die Quellen-Zettel beider Zeilen zusammenführen — je Quelle gewinnt der jüngere.
        kollision.LastSearchPerSource = MergePerSource(kollision.LastSearchPerSource, alt.LastSearchPerSource);
        kollision.LastSearchUtc ??= alt.LastSearchUtc;
        kollision.LastSearchLanguages ??= alt.LastSearchLanguages;
        kollision.LastSearchEmptyUtc ??= alt.LastSearchEmptyUtc;
        kollision.LastSeen = DateTime.UtcNow;
        _db.Files.Upsert(kollision);
        moved++;

        // F-M1056: die Suche nach den Spuren EINER Datei fragt die Datenbank (Praefix der TrackId).
        var zielSpuren = _db.Tracks.FindWhere(t => t.TrackId.StartsWith(kollision.FileId));
        var zielWagen = _db.Sidecars.FindWhere(s => s.TrackId.StartsWith(kollision.FileId));

        foreach (var spur in _db.Tracks.FindWhere(x => x.TrackId.StartsWith(alt.FileId)))
        {
            _db.Tracks.Remove(spur);
            moved++;

            // Dieselbe Container-Spur ist unter dem neuen Hash schon beschrieben: ein Umschreiben fügt
            // keine Spuren hinzu, die Position ist die Identität der Spur INNERHALB der Datei. Die
            // jüngere Zeile gilt, die alte fällt — nichts geht verloren, was nicht schon dort steht.
            if (zielSpuren.Any(t => t.SubPos == spur.SubPos))
            {
                continue;
            }

            // F-M676/F-M677: die Spur-Id trägt ihre Datei, und die Mitgliedschaft hält der Behälter —
            // beides wandert nicht mit einer Kopie, es wird unten nachgezogen.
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

            // Die Kennung ist im Nummernkreis der ZIELDATEI nur dann frei, wenn sie dort noch nicht
            // vergeben ist. Der Nummernkreis ist je Datei; eine Nummer wird nie wiederverwendet.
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

            // Derselbe Inhalt liegt unter der Zieldatei schon: ein Seitenwagen ist durch seinen Text
            // adressiert, und derselbe Text ist derselbe Seitenwagen. Die alte Zeile fällt.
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
        // F-M1060: Auskunft statt Objekte — gebraucht wird nur der Hash.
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
        // F-M1060: Auskunft statt Objekte — gebraucht wird nur der Hash.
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
    /// F-M670: der Parameter <c>subdlId</c> ist entfallen. Die Id, auf die sich das Urteil bezieht,
    /// steht als <c>SourceId</c>/<c>UploadId</c> an der Spur-Marke der Matrix — dafür sind die
    /// Parameter <paramref name="subdlDownloadId"/> und <paramref name="subdlUploadId"/> da.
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
        // F-M557: der Store fuehrt ISO (ENG), nicht den Code der Quelle (EN).
        language = Language.LanguageMapper.Canonical(language) ?? language;
        if (string.IsNullOrEmpty(mediaHash) || subPos < 0)
        {
            return;
        }

        var datei = _db.EnsureFile(mediaHash);
        // F-M1053: die Spurensuche fragt die Datenbank nach Hash und Position, nicht nach der Area.
        var gefunden = _db.Tracks.FindOneWhere(x => x.MediaHash == mediaHash && x.SubPos == subPos);
        var existing = gefunden ?? new TrackEntity
        {
            MediaHash = mediaHash,
            SubPos = subPos
        };

        // F-M1104 (gemessen 19.12.2026 auf jf-test): eine hier NEU angelegte Spurzeile bekam keine
        // TrackId. SubjectsAt sucht das Subjekt einer Marke über den Praefix der Datei — ohne Id fand
        // es nichts, und die Marke wurde als "subjects=0 → NOTHING" geschrieben, obwohl das Log
        // "recorded right away" meldete. Die Folge war genau der Fall aus prod: die Quittung fehlte
        // beim naechsten Lauf. Die Id gehoert an die Zeile, sobald es die Datei gibt.
        // F-M1107 (gemessen 19.12.2026 auf prod): `TrackId` ist der Primaerschluessel der Zeile —
        // EF Core verweigert jede Aenderung daran ("part of a key and so cannot be modified"), und
        // genau daran ist der Upload-Lauf gestorben. Eine Altzeile ohne Kennung wird deshalb
        // geloescht und neu angelegt; eine NEUE Zeile bekommt die Kennung vor dem Einfuegen.
        if (string.IsNullOrEmpty(existing.TrackId))
        {
            var geschwister = _db.Tracks.FindWhere(t => t.MediaHash == mediaHash);
            string segment = ScribeIds.NewTrackId(id => geschwister.Any(t =>
                string.Equals(ScribeIds.TrackPartOf(t.TrackId), id, StringComparison.Ordinal)));
            // F-M1110 (gemessen 19.12.2026 auf prod): die neue Zeile wurde als ZWEITE Instanz
            // derselben Kennung verfolgt — EF Core bricht dann mit "another instance with the same key
            // value is already being tracked" ab, und der Upload-Lauf stirbt bei der ersten Marke, die
            // eine Altzeile ersetzt. Darum wird die Kennung erst nachgeschlagen: existiert die Zeile
            // schon im Kontext, wird SIE weitergefuehrt, statt eine zweite anzulegen.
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

        // F-M488/F-M490/F-M507 — F-M668: die Marken je Quelle und Richtung stehen NICHT mehr als Spalten
        // an dieser Zeile, sondern als Zeilen der Marken-Matrix (`Kind = track`/`track-hi`, Anker =
        // Medien-Hash). Geschrieben wird ausschließlich dort; ein Doppelschreiben gibt es nicht.
        // Eine Spur-Marke gilt je (Medium, Quelle, Sprache, Variante, POSITION) — zwei Spuren derselben
        // Sprache sind zwei Marken (F-M669, vorher dampfte der Schluessel sie zu einer ein).
        // F-M672: DIE ZEILE ZUERST. Das Subjekt einer Marke ist die Kennung der Spur, und die entsteht mit
        // dieser Zeile — wer die Marke vorher schreibt, schreibt sie an eine Spur, die es noch nicht
        // gibt, und sie fällt stillschweigend aus.
        _db.Tracks.Upsert(existing);
        InvalidateCaches();

        var media = _db.Files.FindById(mediaHash);
        // F-M669: die Marke trägt die POSITION dieser Spur. Zwei Spuren derselben Sprache sind zwei
        // Marken; die Position ist die des Aufrufers, nicht eine aus der Zeile abgeleitete.
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.Subdl, language, hearingImpaired, subPos,
            subdlUploadedAt, subdlDownloadId, subdlUploadId);
        InvalidateCaches();
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.TvSubtitles, language, hearingImpaired, subPos,
            tvSubtitlesUploadedAt, tvSubtitlesDownloadId, tvSubtitlesUploadId);
        InvalidateCaches();
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.MovieSubtitles, language, hearingImpaired, subPos,
            moviesubtitlesUploadedAt, moviesubtitlesDownloadId, moviesubtitlesUploadId);
        InvalidateCaches();
        // F-M824 (Betreiber-Anweisung 30.11.2026: „Wenn zu hochgeladen muss auch fuer os mark ein uploaded
        // mark rein damit er beim naechsten Mal nicht das gleiche macht"): die vierte Quelle bekommt ihre
        // Marke wie die drei Altquellen — der Speicher fuehrt Marken je QUELLE (`MarkSources`), die Marke
        // selbst ist quellenunabhaengig. Vorher schrieb sie niemand, weil das Alt-Schema nur drei Spalten
        // hatte: ein an opensubtitles.com abgegebener Untertitel blieb fuer den naechsten Lauf offen und
        // ging erneut raus.
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.OpenSubtitles, language, hearingImpaired, subPos,
            osUploadedAt, null, osUploadId);
        InvalidateCaches();
        // F-M838: die Marke der fuenften Quelle im Einbettungs-Zweig — dieselbe Luecke wie im Seitenwagen-Zweig.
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
        // F-M557: der Store fuehrt ISO (ENG), nicht den Code der Quelle (EN).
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
        // F-M1065: fragen, ohne zu behalten. Der Seeder sieht JEDE Datei (1.697) und jede Spur
        // (13.431) — verfolgt hiess das: der Kontext hielt die halbe Datenbank bis zum Laufende.
        // Wer nur nachsieht, ob es die Zeile gibt, braucht sie nicht im Kontext; angehaengt wird
        // erst, wenn wirklich geschrieben wird.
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

        // F-M1020: ueber den Index statt per Einzelzugriff. Der Seeder fragt je Folge mehrfach nach
        // denselben Spuren; der Einzelzugriff schlug jedes Mal in der ganzen Tabelle nach.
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
            // F-M1110: dieselbe Kennung darf im Kontext nur EINMAL verfolgt sein — erst nachschlagen.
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
    /// F-M977: die Quittungen EINER Folge — jede Seitenwagen-Zeile mit gefuelltem Status
    /// <c>uploaded</c>, abgefragt ueber Serie, Staffel und Folge statt ueber einen Hash.
    /// <para>
    /// Die Zeile ist die Quittung: steht etwas darin, ist die Sprache hochgeladen; ist sie leer,
    /// nicht (Betreiber-Regel 11.12.2026). Der Medien-Hash taugt dafuer nicht — die Zeile haengt am
    /// Hash der Untertiteldatei, nicht am Hash der MKV.
    /// </para>
    /// </summary>
    /// <param name="imdbId">Serie.</param>
    /// <param name="season">Staffel.</param>
    /// <param name="episode">Folge.</param>
    /// <returns>Die hochgeladenen (Sprache, HI)-Paare dieser Folge.</returns>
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
    /// F-M499: dieselbe Frage wie <see cref="ArePositionsTerminal"/>, aber JE QUELLE. "Erledigt" heisst
    /// hier "fuer DIESE Quelle erledigt": die Terminalzeile allein liest <c>Status=Uploaded</c> und damit
    /// "irgendwo hochgeladen" — gemessen am 15.11.2026 hielt genau das den Seeder davon ab, die zweite
    /// Quelle ueberhaupt in die Queue zu legen (27 SubDL-Uploads, danach "0 upload queued").
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="positions">Stream positions to check.</param>
    /// <param name="provider">The source in question.</param>
    /// <returns>True when all positions are terminal FOR THIS SOURCE.</returns>
    /// <summary>F-M1019: die Frage, ob die Positionen erledigt sind.</summary>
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
    /// F-M499: ist diese Spur fuer DIESE Quelle erledigt? Zwei Antworten zaehlen, und nur eine davon ist
    /// quellenabhaengig:
    /// <para>
    /// (1) <c>rejected</c> gilt fuer JEDE Quelle — die Ablehnung ist ein Urteil ueber den Untertitel
    /// (Struktur, Laufzeit, Sprachpruefung), nicht ueber den Endpunkt, und wird vor jeder Quellenwahl
    /// geschrieben. Sie hier quellenweise zu lesen wuerde die Spur fuer die andere Quelle ewig offen
    /// halten. (2) Alles andere kommt aus der eigenen Marke der Quelle (F-M488/F-M490) — gefragt ueber
    /// <see cref="IsUploadedTo"/>, damit es nur EINE Leseregel fuer "diese Quelle hat ihn" gibt.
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

        // F-M500 (Operator-Anweisung 15.11.2026: "Herkunft subdl: nie zurueck zu subdl, nie zu tvst"):
        // ein bekannter FUND geht nirgends hoch — weder zurueck zur eigenen Quelle noch zur anderen. Fuer
        // JEDE Quelle ist diese Spur damit erledigt; sonst stellte der Seeder sie in jedem Lauf erneut hin
        // und die Pipeline koennte ihr Urteil nie loswerden. Kosten: ein Zeilenzugriff (Sidecar per Hash).
        if (!string.IsNullOrEmpty(track.ContentHash) && GetOrigin(track.ContentHash).Origin is not null)
        {
            return true;
        }

        // F-M728 (Operator-Entscheidung 24.11.2026: „Code: eine mst-Ablehnung … schliesst die Spur
        // dauerhaft“): das gemerkte NEIN einer Quelle (F-M605/F-M609) schliesst die Spur fuer GENAU
        // diese Quelle. Bis heute schrieb es nur der Versand — die Ablehnung verhinderte den zweiten
        // Aufruf, die Spur blieb aber offen: jede Datei meldete „14 of 37 track(s) open“ und wurde in
        // JEDEM Lauf erneut entpackt und in einem ffmpeg-Pass ausgelesen (gemessen 24.11.2026 an
        // „Resident.Evil.2026“: 06:30, 08:12, 09:04, 09:52 je 37 Spuren, 112 DUE-Zeilen, 0 Uploads).
        // Die andere Quelle bleibt offen — das Nein gilt nur fuer den, der es gesagt hat.
        if (SourceRefusalStore.RefusedAtPosition(mediaHash, track.SubPos, provider, track.ContentHash, out _))
        {
            return true;
        }

        // F-M669: die Spur IST eine Position — gefragt wird IHRE Marke, nicht die irgendeiner anderen
        // Spur derselben Sprache.
        return IsUploadedToPosition(mediaHash, track.SubPos, track.Language, track.HearingImpaired ?? false, provider);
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
        // F-M557: der Store fuehrt ISO (ENG), nicht den Code der Quelle (EN).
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
    /// F-M1020: Merkliste fuer die Frage „hat diese Quelle das schon?". Der Seeder stellt sie waehrend
    /// eines Scans mehrfach fuer dieselbe Spur — gemessen 100 ms je Aufruf bei 378 Aufrufen. Die
    /// Merkliste lebt so lange wie dieser Zugriff (ein Scan) und wird bei jedem Schreibvorgang dieses
    /// Zugriffs geleert, damit sie nie eine eben geschriebene Marke ueberholt.
    /// </summary>
    private readonly System.Collections.Generic.Dictionary<string, bool> _uploadedMemo = new(StringComparer.Ordinal);

    /// <summary>F-M1020: leert die Merkliste (nach Schreibvorgaengen).</summary>
    private void MemoLeeren() => _uploadedMemo.Clear();

    /// <summary>F-M1020: beide Zwischenspeicher verwerfen, sobald dieser Zugriff etwas schreibt.</summary>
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
        // F-M557: der Store fuehrt ISO (ENG), nicht den Code der Quelle (EN).
        language = Language.LanguageMapper.Canonical(language) ?? language;
        if (string.IsNullOrEmpty(mediaHash))
        {
            return false;
        }

        // F-M507 (Operator-Auflage 15.11.2026: „Bevor wir falsche Sprachen hochladen, laden wir nix
        // hoch."): eine Quelle ohne UPLOAD-Weg haelt nie etwas. Ohne diese Zeile fiele sie unten in den
        // SubDL-Zweig und meldete dessen Marken als die ihren — „diese Quelle hat ihn schon" fuer einen
        // Weg, den es nicht gibt.
        if (!Api.Endpoints.SubtitleEndpointCatalog.HasUploadPath(provider))
        {
            return false;
        }

        // F-M668: DIE Marke dieser Quelle ist eine Zeile der Matrix (`track` bzw. `track-hi`), keine
        // Spalte an der Zeile. Sie ist geschlossen, sobald ein Zeitpunkt ODER eine Einsende-Id daran
        // haengt — eine bloße Abruf-Id belegt einen Fund, keine Einsendung.
        // F-M669: das ist die PAAR-Frage (irgendeine Position dieses Paares). Sie bleibt für Aufrufer
        // ohne Position — Seitenwagen-Listen, Inhaltsfragen. Eine Spur fragt `IsUploadedToPosition`.
        if (SourceStore.TrackMark(_db, mediaHash, Quelle(provider), language, hearingImpaired).IsClosed)
        {
            return true;
        }

        // F-M670: der Altbeleg „Status=uploaded plus SubdlId" (Schema 11, F-M489) braucht keinen eigenen
        // Zweig mehr — die Übernahme hat jede solche Id in die Matrix gebracht (`UploadId`, also
        // geschlossen). Bliebe hier eine Spaltenlesung, wäre sie ein zweiter Lesepfad auf eine Spalte,
        // die es nicht mehr gibt.
        return false;
    }

    /// <summary>
    /// F-M669: hat DIESE Quelle die Spur an DIESER POSITION schon? Dieselbe Regel wie
    /// <see cref="IsUploadedTo"/> — geschlossen, sobald ein Zeitpunkt oder eine Einsende-Id an der Marke
    /// haengt —, aber mit der Position im Schluessel. Zwei Spuren derselben Sprache sind zwei Marken;
    /// die eine hochzuladen sagt nichts ueber die andere.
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
        // F-M557: der Store fuehrt ISO (ENG), nicht den Code der Quelle (EN).
        language = Language.LanguageMapper.Canonical(language) ?? language;
        if (string.IsNullOrEmpty(mediaHash) || subPos < SourceStore.SidecarPosition)
        {
            return false;
        }

        // F-M507: eine Quelle ohne UPLOAD-Weg haelt nie etwas — dieselbe Zeile wie in IsUploadedTo.
        if (!Api.Endpoints.SubtitleEndpointCatalog.HasUploadPath(provider))
        {
            return false;
        }

        if (SourceStore.TrackMarkAt(_db, mediaHash, Quelle(provider), language, hearingImpaired, subPos).IsClosed)
        {
            return true;
        }

        // F-M1108 (Betreiber 19.12.2026: „den alten funktionierenden Stand wieder adaptieren"):
        // dieselbe Quittung auch als PAAR lesen — Medium, Sprache, Variante, Quelle. Das ist die Regel
        // von vor Schema 20; ohne sie schreibt der Lauf die Marke am Paar und die Skip-Frage sieht sie
        // nicht, also ginge derselbe Untertitel beim naechsten Lauf wieder raus.
        if (SourceStore.TrackMark(_db, mediaHash, Quelle(provider), language, hearingImpaired).IsClosed)
        {
            return true;
        }

        // F-M670: kein Altbeleg aus einer Id-Spalte mehr — die Übernahme hat ihn in die Matrix gehoben
        // (siehe IsUploadedTo).
        return false;
    }

    /// <summary>F-M668: der Quellenname einer Marke — dieselben Werte, die die Matrix im Feld <c>Source</c> führt.</summary>
    /// <param name="provider">The source.</param>
    /// <returns>The source's mark name.</returns>
    /// <summary>
    /// F-M769: ist das die Hauptsuche? Für die F-M500-Regel („eine `uploaded`-Zeile ohne Quellenmarke
    /// stammt aus der Zeit VOR der Mehrquellen-Kette und damit von der Hauptsuche") ist das die richtige
    /// Frage — sie wird über die Fähigkeit beantwortet, nicht über den Namen.
    /// </summary>
    /// <param name="provider">Die Quelle.</param>
    /// <returns>Wahr, wenn diese Quelle die Hauptsuche führt.</returns>
    private static bool IstHauptsuche(SubtitleProvider provider)
        => Sources.SourceRegistry.Seat(Sources.SourceSwitches.KeyOf(provider))?.IsMainSearch ?? false;

    private static string Quelle(SubtitleProvider provider)
        => Sources.SourceRegistry.Seat(Sources.SourceSwitches.KeyOf(provider))?.Key
            ?? SourceStore.MovieSubtitles;

    /// <summary>
    /// F-M668/F-M653: die Einsende-Id, die diese Quelle an dieser Spur hinterlassen hat — die Kennung,
    /// mit der ein aufgegangener Einzelupload später gelöscht werden kann. Sie steht an der Spur-Marke
    /// der Matrix; null heißt „die Antwort nannte keine".
    /// </summary>
    /// <param name="mediaHash">Medien-Hash der Datei.</param>
    /// <param name="language">Sprache der Spur.</param>
    /// <param name="hearingImpaired">HI-Variante der Spur.</param>
    /// <param name="provider">Die Quelle, deren Einsende-Id gefragt ist.</param>
    /// <returns>Die Id der Einsendung, oder null.</returns>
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
    /// F-M668: hat IRGENDEINE Quelle dieses Paar geschlossen? Die Frage, die eine Zeile ohne eigene
    /// Quellenmarke braucht (F-M500) — ohne sie wäre „hochgeladen, Quelle unbekannt" nicht mehr ablesbar.
    /// </summary>
    /// <param name="mediaHash">Der Medien-Hash der Datei.</param>
    /// <param name="language">Die Sprache des Paars.</param>
    /// <param name="hearingImpaired">Die HI-Variante des Paars.</param>
    /// <returns>Wahr, wenn mindestens eine Quelle das Paar geschlossen hat.</returns>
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
    /// F-M499: wie <see cref="CountKnownPairs"/>, aber JE QUELLE. Ein Paar zaehlt als bekannt, wenn es
    /// VERWORFEN ist (quellenneutral, siehe <see cref="IsEmbedTerminalFor"/>) oder wenn DIESE Quelle ihre
    /// eigene Marke darauf hat. Die quellenblinde Fassung liest <c>Status=Uploaded</c> und laesst damit
    /// einen SubDL-Upload die zweite Quelle als "fertig" erscheinen.
    /// </summary>
    /// <param name="mediaHash">Parent media hash.</param>
    /// <param name="provider">The source in question.</param>
    /// <returns>Count of distinct pairs this source is done with.</returns>
    /// <summary>
    /// F-M1018: die Spuren einer Datei, einmal je Registry-Zugriff als Verzeichnis gebaut. Vorher
    /// lief je Aufruf ein <c>Find</c> ueber ALLE Spuren (~35.000 Zeilen) — bei rund 16.000 Aufrufen
    /// je Scan war das der Rest der 149 Sekunden in der Quellenpruefung.
    /// </summary>
    private System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<TrackEntity>>? _tracksByHash;

    /// <summary>
    /// F-M1072: der Index lebt einen Lauf. Er haelt jede Spur in einer zweiten Struktur; bleibt er
    /// stehen, haelt er die Zeilen aller Generationen fest — gemessen fuenf Kopien der Spurtabelle.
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

    /// <summary>F-M1019: die Frage, wie viele Paare bekannt sind.</summary>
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
    /// F-M575: **alle** Sprachen aller Staffeln in EINEM Zug. Die Einzelfrage
    /// (<see cref="LanguagesInSeason"/>) läuft jedes Mal über sämtliche Untertitel-Zeilen des Stores —
    /// bei 125 Staffeln sind das 125 volle Durchläufe. Diese Fassung liest die zwei Tabellen einmal und
    /// gruppiert sie im Speicher; gemessen sind es 1.415 Datei-Zeilen und 9.385 Untertitel-Zeilen (4,7 MB
    /// Store), also ein Wimpernschlag statt Minuten.
    /// </summary>
    /// <returns>Sprachen je (Serie, Staffel).</returns>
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
        // F-M1060: Auskunft statt Objekte — 13.431 Spuren im Kontext fuer drei Felder.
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
    /// F-M575: **alle** Pack-Paare aller Staffeln in EINEM Zug — Gegenstück zu
    /// <see cref="PacksInSeason"/>.
    /// </summary>
    /// <returns>Gepackte (Sprache, HI)-Paare je (Serie, Staffel).</returns>
    public Dictionary<(string ImdbId, int Season), HashSet<(string Language, bool HearingImpaired)>> PacksBySeason()
    {
        var karte = new Dictionary<(string, int), HashSet<(string, bool)>>();

        // F-M668: das Urteil steht in der Matrix (Kind = pack); die `packs`-Zeile trägt nur die
        // Mitglieder. Gelesen wird die Matrix — eine Absage ist kein Pack (F-M644).
        foreach (var (pack, marke) in SourceStore.PackMarks(_db, null))
        {
            if (string.IsNullOrWhiteSpace(pack.ImdbId) || pack.Season is not > 0)
            {
                continue;
            }

            // F-M644: eine abgelehnte Zeile ist kein Pack — sonst haette die Absage die Staffel fuer
            // immer als „gepackt" gefuehrt, und ein geaenderter Inhalt waere nie wieder versucht worden.
            if (!string.IsNullOrWhiteSpace(marke.RefusalReason) || marke.ClosedAt == null)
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
    /// F-M643 (Betreiber-Vorgabe 20.11.2026): dieselbe Karte, aber fuer EINE Quelle. Seit tvsubtitles.net
    /// ebenfalls Packs baut, beantwortet die ungefilterte Karte die Frage falsch: sie nennt auch Paare,
    /// die nur bei der ANDEREN Quelle gepackt sind — der tvst-Plan haette dann eine Staffel fuer erledigt
    /// gehalten, fuer die tvst nie einen Behälter gesehen hat.
    /// </summary>
    /// <param name="source">Die Quelle, deren Packs gemeint sind (<see cref="PackEntity.SubdlSource"/> oder <see cref="PackEntity.TvSubtitlesSource"/>).</param>
    /// <returns>Gepackte (Sprache, HI)-Paare je (Serie, Staffel), nur diese Quelle.</returns>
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

            // F-M644: eine abgelehnte Zeile ist kein Pack — sonst haette die Absage die Staffel fuer
            // immer als „gepackt" gefuehrt, und ein geaenderter Inhalt waere nie wieder versucht worden.
            if (!string.IsNullOrWhiteSpace(marke.RefusalReason) || marke.ClosedAt == null)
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
        // F-M557: der Store fuehrt ISO (ENG), nicht den Code der Quelle (EN).
        language = Language.LanguageMapper.Canonical(language) ?? language;
        if (string.IsNullOrWhiteSpace(imdbId))
        {
            return new List<int>();
        }

        var episodes = new Dictionary<string, int>(StringComparer.Ordinal);
        // F-M1066: auch die Folgen dieser Staffel kommen als Auskunft, nicht als Objekte.
        foreach (var media in _db.Files
            .Project(f => f.ImdbId == imdbId && f.Season == season, f => new { f.OsHash, f.Episode }))
        {
            if (media.Episode is int number && number > 0 && !string.IsNullOrEmpty(media.OsHash))
            {
                episodes[media.OsHash!] = number;
            }
        }

        // F-M1066: die Frage nach einer Sprache ist eine Auskunft. `FindWhere` holte jede passende
        // Spur verfolgt in den Kontext — bei einer Bibliothek mit vielen Folgen je Sprache die halbe
        // Spurtabelle, und der Seeder fragt das je Serie. Gelesen wird nur der Medien-Hash.
        var numbers = new HashSet<int>();
        foreach (var hash in _db.Tracks
            .Project(e => e.Language == language && e.HearingImpaired == hearingImpaired, e => e.MediaHash))
        {
            if (hash != null && episodes.TryGetValue(hash, out int episode))
            {
                numbers.Add(episode);
            }
        }

        // F-M977: auch die Quittungszeilen eines Seitenwagens zaehlen. Sie haengen an der Folge
        // (Serie, Staffel, Folge), nicht am Medien-Hash — der Weg oben sieht sie deshalb nie. Ohne
        // diesen Zeugen galt eine Staffel, deren Texte als Seitenwagen hochgingen, als "keine Sprache
        // in der Datei" (gemessen 11.12.2026 auf jf-test an Better Call Saul S01).
        // F-M1066: Serie, Staffel, Zwang und Quittung sucht die Datenbank; die Sprachform vergleicht
        // der Speicher auf den Treffern.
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
        // F-M557: der Store fuehrt ISO (ENG), nicht den Code der Quelle (EN).
        language = Language.LanguageMapper.Canonical(language) ?? language;
        if (string.IsNullOrEmpty(contentHash))
        {
            return;
        }

        // F-M514: der Medien-Hash ist eine PFLICHTSPALTE (`NOT NULL`), und „kein Medium bekannt" ist
        // hier der LEERE Wert — genau das reicht der beobachtende Aufrufer (`RecordSkippedContent`)
        // schon immer so herein. Vorher ging ein null bis in `EnsureMedia` und baute dort eine
        // Medienzeile ohne Schlüssel; seit EF Core 10 vergiftete die abgewiesene Instanz danach den
        // ganzen Kontext (siehe `ScribeDbContext.EnsureMedia`). Die Zeile selbst bleibt richtig: ein
        // Seitenträger ist über seinen INHALT adressiert, nicht über die Datei.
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
        // F-M486: nur schreiben, wenn jemand die Herkunft kennt. Ein leerer Wert darf keine Angabe
        // löschen — sonst machte ein späterer Schreiber aus „tvsubtitles" wieder „unbekannt".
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

        // F-M672: die fremde Id steht seit Schema 23 in `reference` — hier wird sie an den Beleg der
        // Spur geschrieben, nicht mehr an die Zeile. Das geht erst NACH dem Upsert: vorher gibt es die
        // Zeile (und damit ihr Subjekt) noch nicht, und der Beleg fiele stillschweigend aus.
        if (!string.IsNullOrEmpty(originId))
        {
            SourceStore.SetDownloadSourceId(_db, existing.TrackId, origin, originId);
        // F-M827: die Abruf-Kennung der vierten Quelle steht zusaetzlich in IHREM Feld — dieselbe Spur wie
        // die drei Altquellen, damit „diese Quelle hat ihn schon" (F-M488) auch fuer sie antwortet.
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.OpenSubtitles, language, hearingImpaired,
            SourceStore.SidecarPosition, null, osDownloadId, null);
        InvalidateCaches();
        }

        // F-M488/F-M490/F-M507 — F-M668: die Marken je Quelle und Richtung stehen nicht mehr als Spalten
        // an dieser Zeile, sondern als Zeilen der Quellen-Tabellen (Subjekt = Spur-Id). Geschrieben wird
        // ausschließlich dort, und erst nach dem Upsert — sonst existiert das Subjekt noch nicht.
        // F-M669: ein Seitenwagen hat KEINE Videospur-Position; seine Marke trägt die feste
        // `SidecarPosition` (−1), damit sie nicht mit der Spur 0 kollidiert.
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.Subdl, language, hearingImpaired,
            SourceStore.SidecarPosition, subdlUploadedAt, subdlDownloadId, subdlUploadId);
        InvalidateCaches();
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.TvSubtitles, language, hearingImpaired,
            SourceStore.SidecarPosition, tvSubtitlesUploadedAt, tvSubtitlesDownloadId, tvSubtitlesUploadId);
        InvalidateCaches();
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.MovieSubtitles, language, hearingImpaired,
            SourceStore.SidecarPosition, moviesubtitlesUploadedAt, moviesubtitlesDownloadId, moviesubtitlesUploadId);
        InvalidateCaches();
        // F-M824: die vierte Quelle schreibt ihre Marke im Seitenwagen-Zweig genauso.
        SourceStore.WriteTrackMark(_db, media, mediaHash, SourceStore.OpenSubtitles, language, hearingImpaired,
            SourceStore.SidecarPosition, osUploadedAt, null, osUploadId);
        InvalidateCaches();
        // F-M838 (Betreiberansage 30.11.2026: „Und bitte prüfen das auch für ss die download marks geschrieben
        // werden"): die fuenfte Quelle schrieb bisher GAR KEINE Marke — WriteTrackMark steigt aus, wenn
        // Zeitpunkt, Abruf- und Abgabe-Kennung alle leer sind (gemessen im Quelltext, nicht im Lauf), und
        // ss hatte keine der drei. Folge: derselbe Untertitel wurde im naechsten Lauf erneut geholt.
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
        // F-M557: der Store fuehrt ISO (ENG), nicht den Code der Quelle (EN).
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
    /// F-M499: hat DIESE Quelle diesen Inhalt schon? Dieselben Marken wie <see cref="IsUploadedTo"/>
    /// (F-M488/F-M490), nur auf eine einzelne Sidecar-Zeile angewendet — die Zeile IST der Inhalt, ihr
    /// Schluessel der Content-Hash. Die quellenblinde <see cref="IsSidecarUploaded"/> liest
    /// <c>Status=Uploaded</c> und haelt damit die zweite Quelle aus der Queue.
    /// <para>
    /// Fuer SubDL zaehlt zusaetzlich die Altzeile „<c>Uploaded</c> ohne jede Quellenmarke" (F-M500). Der
    /// frueher noetige Beleg „<c>SubdlId</c> plus <c>Uploaded</c>" (F-M489) steckt seit F-M670 in der
    /// Matrix: die Uebernahme hat jede solche Id als <c>UploadId</c> eingetragen.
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

        // F-M668: die Antwort kommt aus der Marke des Paares, zu dem die Zeile gehört — eine Sidecar
        // trägt keine eigenen Marken-Spalten mehr. Eine Sidecar ohne Medienbezug hat kein Paar und
        // damit keine Marke; sie ist dann für jede Quelle offen.
        // F-M669: bewusst die PAAR-Frage (irgendeine Position). Ein Seitenwagen hat keine Videospur-
        // Position; seine eigene Marke steht unter `SidecarPosition`, und die Frage „hat diese Datei
        // diese Sprache bei dieser Quelle schon" soll eine hochgeladene Spur derselben Sprache
        // weiterhin mitzählen — genau das war die Antwort vor der Positions-Trennung.
        if (IsUploadedTo(row.MediaHash, row.Language, row.HearingImpaired ?? false, provider))
        {
            return true;
        }

        // F-M500: eine `uploaded`-Zeile OHNE jede Quellenmarke stammt aus der Zeit vor der
        // Zwei-Quellen-Kette und damit von SubDL — für tvst zaehlt sie nicht.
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
    /// F-M642: die Quelle, die den Container traegt (<see cref="PackEntity.SubdlSource"/> per Vorgabe).
    /// Sie steht im Schluessel: SubDL und tvst fuehren je ihre eigene Zeile fuer dieselbe Staffel, und
    /// ein Pack der einen Quelle ueberschreibt den der anderen nicht.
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

        // F-M668: die MITGLIEDER stehen weiter an der `packs`-Zeile (Release, Folgen, aufgesogene
        // Einzel-Ids) — das ist kein Urteil einer Quelle. Das URTEIL (angenommen, Behälter-Kennung,
        // Fingerabdruck) steht ausschließlich in der Matrix; die Urteils-Spalten dieser Tabelle gibt es
        // nicht mehr.
        // F-M895: die FOLGEN einmal zaehlen, nicht zweimal aufzaehlen — EpisodeCount und Episodes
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
            // F-M681: eine Ablehnung oder ein neuer Pack-Beleg loescht eine bekannte TMDb-Kennung nicht.
            TmdbId = existing?.TmdbId,
            ReleaseName = releaseName,
            // F-M895: DIE FASSUNG DER STAFFEL steht an der Mitglieder-Zeile. Sie ist der Vergleichswert
            // des Tores: gleiche Fassung = derselbe Behaelter, andere Fassung = der Zettel gilt nicht
            // mehr (dann wird er zurueckgesetzt, nicht geloescht). Eine unbekannte Fassung ueberschreibt
            // eine bekannte nicht.
            Signature = seasonSignature ?? existing?.Signature,
            EpisodeCount = folgen.Count,
            Episodes = string.Join(",", folgen.OrderBy(e => e).Select(e => e.ToString(System.Globalization.CultureInfo.InvariantCulture))),
            AbsorbedIds = absorbedIds == null ? existing?.AbsorbedIds : string.Join(",", absorbedIds),
            Created = existing?.Created ?? DateTime.UtcNow,
            Updated = DateTime.UtcNow,
        });

        // Der Beleg: die Quelle hat den Behälter angenommen. Er räumt eine frühere Absage derselben Zeile
        // weg (F-M644) und trägt den Fingerabdruck der Mitglieder (F-M466).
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
    /// F-M681: traegt die TMDb-Kennung des Titels an die Zeile eines PACKS nach.
    /// <para>
    /// WARUM EIN EIGENER SCHREIBER: `pack.TmdbId` war eine Spalte ohne Schreiber — die Matrix
    /// „Quelle × Form × Sprache × Richtung" fand die Kennung an **jedem** Pack leer, obwohl Kapitel 14
    /// die Titel-Ids an der Pack-Zeile fuehrt. `RecordPack` hat seinen Parametersatz (er wird von
    /// Suiten und vom Koordinator positional gefuehrt), deshalb steht das Nachziehen hier: eine Zeile,
    /// ein Feld, und nur wenn die Kennung wirklich bekannt ist. Ein leerer Wert loescht nichts.
    /// </para>
    /// </summary>
    /// <param name="imdbId">Serie.</param>
    /// <param name="season">Staffel.</param>
    /// <param name="language">Sprache des Behälters.</param>
    /// <param name="hearingImpaired">HI-Variante des Behälters.</param>
    /// <param name="source">Die Quelle, deren Zeile spricht.</param>
    /// <param name="tmdbId">Die TMDb-Kennung, oder null/leer wenn unbekannt.</param>
    /// <returns>True, wenn die Zeile die Kennung jetzt traegt.</returns>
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
    /// F-M644 (Betreiber-Vorgabe 20.11.2026): merkt, dass die QUELLE diesen Behälter abgelehnt hat —
    /// mit dem Fingerabdruck seines Inhalts.
    /// <para>
    /// WARUM DIE ZEILE UND NICHT EIN EIGENES FELD: der Pack hat seine Zeile, sobald er gebaut ist; die
    /// Absage betrifft genau diesen Behälter. Sie steht deshalb auf derselben Zeile, und der
    /// Fingerabdruck ist die Bedingung, unter der sie gilt: derselbe Inhalt wird nicht erneut angeboten,
    /// ein geänderter (eine Folge dazu, eine andere Sprache, eine andere Variante) hat einen anderen
    /// Fingerabdruck und wird wieder versucht.
    /// </para>
    /// <para>
    /// Die Felder des vorhandenen Packs (Kennung, Folgen, Release) bleiben stehen: eine Ablehnung
    /// löscht keinen Beleg. Sie wird nur von <see cref="RecordPack"/> aufgehoben, wenn derselbe
    /// Behälter später doch durchgeht, und vom Reset einer Einzeldatei
    /// (<see cref="ReopenPackRefusals"/>), wenn der Bediener die Staffel neu anlaufen lassen will.
    /// </para>
    /// </summary>
    /// <param name="imdbId">Serie.</param>
    /// <param name="season">Staffel.</param>
    /// <param name="language">Sprache des Behälters.</param>
    /// <param name="hearingImpaired">HI-Variante des Behälters.</param>
    /// <param name="reason">Der Grund, den die Quelle genannt hat.</param>
    /// <param name="fingerprint">Fingerabdruck der Mitglieder (<see cref="Pipeline.SeasonPack.PackHash"/>).</param>
    /// <param name="source">F-M642: die Quelle, deren Zeile hier spricht.</param>
    /// <param name="signature">
    /// F-M650: die Staffel-Signatur, auf der die Absage beruht
    /// (<see cref="Pipeline.SeasonPackCoordinator.SeasonSignature"/>). Sie ist der Grund, warum ein
    /// abgelehntes Paar nicht mehr gesammelt werden muss: ist sie beim nächsten Lauf dieselbe, steht
    /// das Urteil schon fest, ohne dass ein einziger Mitgliedstext entpackt wurde. Leer bleibt möglich
    /// (ein Aufrufer ohne Signatur) — dann gilt die Absage wie bisher über den Fingerabdruck.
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

        // F-M668: die Mitglieder bleiben an der `packs`-Zeile — eine Absage löscht keinen Beleg. Das
        // URTEIL (Ablehnung mit Grund, Datum und Signatur) steht ausschließlich in der Matrix.
        _db.Packs.Upsert(new PackEntity
        {
            SeasonKey = id,
            Source = source,
            ImdbId = imdbId,
            Season = season,
            Language = language,
            HearingImpaired = hearingImpaired,
            // F-M681: eine Absage loescht keine bekannte TMDb-Kennung der Zeile.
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
    /// F-M644: hebt die Ablehnung der Staffel auf, in der diese DATEI liegt — der Weg „diese eine Datei
    /// noch einmal" aus der GUI (<c>Plugins/SubdlReset/ResetPath</c>, F-M620) muss auch die Absage des
    /// Behälters mitnehmen.
    /// <para>
    /// Ohne das bliebe eine Staffel für immer gesperrt, obwohl der Bediener die Datei ausdrücklich
    /// wieder geöffnet hat: der Stempel fällt, die Folge geht erneut hoch — und der Pack wird an der
    /// gemerkten Absage vorbeigeschickt, obwohl sich an seinem Inhalt nichts geändert hat. Genau das
    /// erwartet niemand, der den Reset drückt.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Medien-Hash der Datei, die geöffnet wird.</param>
    /// <returns>Wie viele Zeilen ihre Ablehnung verloren haben.</returns>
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

        // Beide Quellen: der Reset gilt der STAFFEL, nicht einer Quelle. Was danach gebaut wird,
        // entscheidet die Pack-Phase selbst (F-M644 ueber den Fingerabdruck). F-M668: die Absagen stehen
        // in der Matrix (Kind = pack), die `packs`-Zeile trägt sie nicht mehr.
        return SourceStore.ClearPackRefusals(_db, media.ImdbId, media.Season.Value);
    }

    /// <summary>
    /// F-M660: nimmt die Staffel-Urteile der Pack-Phase fuer die Staffel zurueck, in der diese Datei
    /// liegt. Gegenstueck zu <see cref="ReopenPackRefusals"/>, das nur die <c>packs</c>-Zeile kennt.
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
    /// F-M588: traegt eine zurueckgestellte SubDL-Id in die Zeile ein, die der Upload geschrieben hat.
    /// Die Marke wird beim Upload ohne Id gesetzt (die Antwort nennt keine), und am Laufende holt EIN
    /// Listenabruf die Ids fuer alle offenen Uploads nach. Getroffen wird die Zeile ueber ihren
    /// eigenen Schluessel: eingebettet = (Medien-Hash, Position), Sidecar = Dateiname — dazu Sprache
    /// und HI, damit HI/Non-HI-Paare derselben Spur nicht vertauscht werden.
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

        // F-M670: die Id steht an der Spur-Marke der Matrix (`UploadId`) — es gibt keine Spalte mehr, in
        // die sie nachgetragen werden könnte, und keinen zweiten Ort, an dem sie stehen dürfte. Getroffen
        // wird dieselbe Marke, die der Upload geschrieben hat: (Medium, Sprache, HI, Position); ein
        // Seitenwagen trägt die feste Position −1.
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

        // F-M670: die Kennung steht nur noch in der Matrix — dort schreibt `RemapId` BEIDE Zellen einer
        // Marke um (`SourceId` und `UploadId`), weil die zwei Nummernkreise derselben Einsendung
        // (F-M435) beide von der Upload- auf die Eintrags-Id wandern. Die zwei Schleifen über
        // `embeds.SubdlId`/`sidecars.SubdlId` sind mit der Spalte entfallen.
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
    /// F-M397/F-M800: kam dieser Text aus einem Download IRGENDEINER unserer Quellen? Der Name sagt die
    /// Regel — bis 12.3.8.89 hiess die Methode <c>IsSubdlOrigin</c>, geprueft hat sie immer schon alle
    /// Quellen: sie liest nur <c>Status == Downloaded</c> und fragt keine Quelle.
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

    // F-M895 (Betreiber-Entscheidung 03.12.2026): HIER STAND DER AUFRAEUMER.
    //
    // `PruneOrphanedPacks` (F-M396/F-M404/F-M670) loeschte jede Pack-Zeile, deren Behaelter-Kennung
    // keine Untertitelzeile trug — mit ihr das Urteil und den Beleg der Quelle (`ForgetSubject`). Der
    // Massstab war falsch: eine Kennung fehlt auch dann, wenn das Ruecklesen der veroeffentlichten
    // Liste noch nicht gelaufen ist (F-M894) oder wenn die Quelle keine Kennung nennt (F-M421: dann
    // steht dort der NAME). Gemessen an drei Tagen 01.-03.12.2026: der Lauf verwies auf Packs, die
    // oben standen, weil `HasPack` nur "Marke da und keine Absage" fragt — und der Aufraeumer nahm
    // sie danach weg, sodass die Staffel wieder offen war und erneut gepackt wurde.
    //
    // Die Ordnung ist jetzt: DER ZETTEL FUEHRT (Urteil `upload` je Subjekt und Quelle). Er traegt die
    // Fassung der Staffel; das Tor vergleicht sie (`HasPack(..., signature)`), und bei einer anderen
    // Fassung wird der Zettel dieser Quelle zurueckgesetzt statt geloescht. Nummer und Folgenliste
    // bleiben Beiwerk. Keine Stelle schliesst mehr aus einer fehlenden Kennung auf Nichtexistenz.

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

        // F-M668: das URTEIL steht in der Matrix (Kind = pack) — die `packs`-Zeile trägt nur die
        // Mitglieder. Beides wird hier zu EINER Antwort zusammengeführt; gibt es weder Zeile noch Marke,
        // ist der Behälter unbekannt.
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
        // F-M644: eine Zeile mit Ablehnung ist KEIN Pack. Sie belegt, dass die Quelle diesen Behaelter
        // abgelehnt hat - nicht, dass er oben ist. Wer "ist die Staffel gepackt?" fragt, bekommt hier
        // deshalb ein Nein; wer den Grund braucht, nimmt `GetPack` und liest `RefusalReason`.
        //
        // F-M895 (Betreiber-Entscheidung 03.12.2026): DER ZETTEL FUEHRT, und er traegt die Fassung.
        // Liegt fuer diese Quelle ein Urteil vor und die Staffel hat sich seither geaendert, gilt das
        // Urteil fuer DIESEN Lauf nicht mehr - die Staffel ist wieder offen. Unbekannt (leer) heisst
        // nicht "anders": eine Zeile aus der Zeit vor der Spalte sperrt weiterhin, sonst wuerde eine
        // Umstellung jede Staffel der Bibliothek erneut hochladen.
        => GetPack(imdbId, season, language, hearingImpaired, source) is { } row
           && string.IsNullOrWhiteSpace(row.RefusalReason)
           && Belegbar(source, row)
           && FassungPasst(imdbId, season, language, hearingImpaired, source, signature);

    /// <summary>
    /// F-M975 (Betreiber-Korrektur 11.12.2026: „Gilt als hochgeladen, wenn das Feld ausgefuellt
    /// wurde"): Fuer SubDL entscheidet das Hochlade-Feld, nicht die Kennung.
    /// <para>
    /// Der Einzel-Upload holt seine Kennung am Laufende aus der eigenen Liste nach (F-M588); der Pack
    /// tat das nie. Eine Annahme ohne Kennung (F-M603) wurde damit zum Beweis, den niemand nachsehen
    /// kann — und das Tor schloss die Staffel dauerhaft. Ohne Kennung wird der Behaelter jetzt erneut
    /// angeboten: nimmt ihn die Quelle an, ist es ein echter Beleg; lehnt sie mit „duplicate" ab, ist
    /// die Absage der echte Beleg. tvsubtitles ist ausgenommen — dort ist der Behaelter die Datei
    /// selbst, und die Quelle nennt keine Kennung (F-M687).
    /// </para>
    /// </summary>
    /// <param name="source">The source whose note is being read.</param>
    /// <param name="row">The note.</param>
    /// <returns>True when the note may close the season.</returns>
    private static bool Belegbar(string source, PackView row)
        => !string.Equals(source, PackEntity.SubdlSource, StringComparison.OrdinalIgnoreCase)
           || row.UploadedAt is not null;

    /// <summary>
    /// F-M895: traegt die Mitglieder-Zeile dieselbe Fassung der Staffel wie dieser Lauf?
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
               || string.Equals(gespeichert, signature, StringComparison.Ordinal);
    }

    /// <summary>
    /// F-M895: setzt den Zettel EINER Quelle zurueck — Urteil und Beleg fallen, die Mitglieder-Zeile
    /// bleibt. Der Anlass ist ein geaenderter Inhalt der Staffel; geloescht wird nichts, was den
    /// Behaelter selbst beschreibt.
    /// </summary>
    /// <param name="imdbId">Serie.</param>
    /// <param name="season">Staffel.</param>
    /// <param name="language">Sprache des Behaelters.</param>
    /// <param name="hearingImpaired">HI-Variante.</param>
    /// <param name="source">Die Quelle, deren Zettel faellt.</param>
    /// <returns>True, wenn ein Zettel zurueckgesetzt wurde.</returns>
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
    /// F-M650: steht die Ablehnung dieser Quelle noch — auf DERSELBEN Staffel-Signatur?
    /// <para>
    /// Die Frage, die vor dem Sammeln beantwortet werden kann. Der Fingerabdruck einer Absage
    /// beschreibt die Mitglieder und ist erst nach dem Entpacken vergleichbar; die Signatur der Staffel
    /// (Luftzahl plus Größe und Speicherdatum jeder Folgedatei, F-M611) steht vorher fest. Ist sie
    /// dieselbe wie bei der Absage und hat die Quelle den Behälter nicht, gilt das Paar für diese
    /// Quelle als geschlossen: kein Sammeln, kein Entpacken, ein Versuch weniger.
    /// </para>
    /// <para>
    /// Drei Aussagen gehören zusammen, deshalb wird die Zeile als Ganzes geprüft: eine Ablehnung steht
    /// (Grund), ihr Beleg fehlt (<see cref="PackEntity.UploadedAt"/> ist leer — Beleg und Absage
    /// schließen sich aus), und die Signatur ist bekannt und gleich. Eine leere oder unbekannte Signatur
    /// ist ein <c>false</c>: im Zweifel wird lieber einmal zu viel gesammelt als eine Staffel
    /// stillgelegt, deren Signatur niemand kennt (Zeilen aus der Zeit vor der Spalte).
    /// </para>
    /// </summary>
    /// <param name="imdbId">Serie.</param>
    /// <param name="season">Staffel.</param>
    /// <param name="language">Sprache des Behälters.</param>
    /// <param name="hearingImpaired">HI-Variante des Behälters.</param>
    /// <param name="source">F-M642: die Quelle, deren Zeile hier spricht.</param>
    /// <param name="signature">F-M611/F-M650: die Signatur der Staffel in diesem Lauf.</param>
    /// <returns>True, wenn die Ablehnung mit genau dieser Signatur steht.</returns>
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
    /// F-M571 (Operator-Anweisung 17.11.2026: „Already up as a pack ist doch etwas das kann man mit dem
    /// ersten file prüfen und den rest dann überspringen"): alle Pack-Paare EINER Staffel in EINER Frage.
    /// <para>
    /// F-M668: gelesen wird die Matrix (Kind = pack) — dort steht das Urteil, und eine Ablehnung ist
    /// kein Pack (F-M644). Die `packs`-Zeile trägt nur die Mitglieder.
    /// </para>
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="source">F-M642: die Quelle, deren Packs gefragt sind; muss ausdruecklich genannt werden (F-M655).</param>
    /// <returns>Die bereits gepackten (Sprache, HI)-Paare dieser Staffel.</returns>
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
                                 // F-M644: eine Ablehnung ist kein Pack.
                                 && string.IsNullOrWhiteSpace(x.Mark.RefusalReason)
                                 && x.Mark.ClosedAt != null)
                     .ToList())
        {
            gepackt.Add((SourceStore.Normalise(pack.Language), pack.HearingImpaired ?? false));
        }

        return gepackt;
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
    /// F-M500: quellenblind, und das bleibt sie — sie beantwortet "liegt dieser Text irgendwo oben", nicht
    /// "hat DIESE Quelle ihn". Im Upload-Pfad wird sie deshalb nicht mehr gelesen; dort lautet die Frage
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
    /// F-M500: hat DIESE Quelle diesen Inhalt schon? Die quellenweise Fassung von
    /// <see cref="IsContentUploaded"/> — dieselbe Frage, aber mit der Quelle im Urteil.
    /// <para>
    /// Gemessen 15.11.2026, 16:24 im scharfen Lauf: 27 eingebettete FR-Spuren endeten als
    /// "identical subtitle already uploaded earlier (F-M298)", weil der Inhalt bei SubDL lag. tvsubtitles
    /// bekam auf diesen Dateien nie einen Versuch, und der Lauf meldete "0 uploaded | 34 rejected,
    /// 61 stream(s) skipped". Die Frage war quellenblind: "hochgeladen" heisst hier "von DIESER Quelle
    /// hochgeladen" — die Gegenrichtung (Herkunft) entscheidet weiterhin das Tor im Uploader (F-M487),
    /// nicht diese Frage.
    /// </para>
    /// <para>
    /// Fuer SubDL werden dieselben drei Belege gelesen wie in <see cref="IsUploadedTo"/> (F-M488/F-M490):
    /// Zeitstempel, eigene Id, und die Altzeile aus Schema 11 (<c>Uploaded</c> ohne Quellenmarke). Dazu
    /// kommt die <c>Uploaded</c>-Zeile OHNE jede Quellenmarke: so sehen die Settles von vor F-M500 und die
    /// Pack-Zeilen aus, und vor der Zwei-Quellen-Kette (F-M495) war SubDL das einzige Ziel — sie zaehlt
    /// deshalb als SubDL-Beleg, damit dieser Inhalt nicht ein zweites Mal zu SubDL geht. Fuer tvsubtitles
    /// zaehlt eine markenlose Zeile NICHT: dort waere sie der Fehler selbst, und tvst soll seinen Versuch
    /// bekommen. Neue Settles schreiben ihre Marke (F-M500), damit die Blindstelle nicht nachwaechst.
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

        // Fuer tvsubtitles zaehlt NUR seine eigene Marke. Eine Uploaded-Zeile ohne Marke ist dort kein
        // Beleg: sie stammt aus der Zeit vor der Zwei-Quellen-Kette und damit von SubDL. Sie hier
        // mitzaehlen wuerde genau den Defekt fortschreiben, der gemessen wurde — tvst bekaeme nie einen Versuch.
        // F-M507: dieselbe Regel wie in IsUploadedTo — eine Quelle ohne Upload-Weg haelt nichts.
        if (!Api.Endpoints.SubtitleEndpointCatalog.HasUploadPath(provider))
        {
            return false;
        }

        // F-M668: gefragt wird die Marke des PAARES, zu dem die Zeile mit diesem Inhalt gehoert. Die
        // Frage bleibt inhaltlich global (derselbe Text kann unter einem anderen Medien-Hash liegen),
        // aber sie liest keinen Spaltenbesitz mehr: die Marke ist die der Quelle, und die Spur-Zeile
        // liefert nur, WELCHES Paar gemeint ist.
        // F-M1067: der Inhalt ist der Schluessel der Frage — die Datenbank sucht ihn, nicht der Speicher
        // in einer geladenen Tabelle. Vorher holte diese Frage je Aufruf alle Spuren in den Kontext.
        foreach (var zeile in _db.Tracks.Project(x => x.ContentHash == contentHash,
                     x => new { x.MediaHash, x.SubPos, x.Language, x.HearingImpaired, x.Status }))
        {
            // F-M669: die Zeile nennt ihre POSITION — gefragt wird genau deren Marke. Der Inhalt bleibt
            // global (derselbe Text kann unter einem anderen Medien-Hash liegen).
            if (ZeileIstFuerQuelleBelegt(zeile.MediaHash, zeile.SubPos, zeile.Language, zeile.HearingImpaired ?? false,
                    zeile.Status, provider))
            {
                return true;
            }
        }

        foreach (var zeile in _db.Sidecars.Project(x => x.ContentHash == contentHash,
                     x => new { x.MediaHash, x.Language, x.HearingImpaired, x.Status }))
        {
            // Ein Seitenwagen traegt keine Videospur-Position; seine Marke steht unter
            // `SidecarPosition`, die Frage bleibt hier die des Paares (F-M669).
            if (ZeileIstFuerQuelleBelegt(zeile.MediaHash, null, zeile.Language, zeile.HearingImpaired ?? false,
                    zeile.Status, provider))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// F-M668: ist dieser Text für DIESE Quelle schon oben? Die Antwort kommt aus der Marke des Paares;
    /// dazu die zwei Altregeln, die eine Zeile ohne Marke braucht (Schema 11: <c>Uploaded</c> plus
    /// F-M500: <c>Uploaded</c> ohne jede Quellenmarke zählt für SubDL).
    /// </summary>
    /// <param name="mediaHash">Medien-Hash der Zeile.</param>
    /// <param name="subPos">Position der Zeile (F-M669), oder null fuer eine Sidecar-Zeile.</param>
    /// <param name="language">Sprache der Zeile.</param>
    /// <param name="hearingImpaired">HI-Variante der Zeile.</param>
    /// <param name="status">Status der Zeile.</param>
    /// <param name="provider">Die fragende Quelle.</param>
    /// <returns>Wahr, wenn diese Quelle den Text hält.</returns>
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

        // F-M670: die Hälfte „oder eine SubdlId steht an der Zeile" ist entfallen — eine solche Id hat
        // die Übernahme in die Matrix gehoben, wo sie die Marke oben schon schließt. Was bleibt, ist die
        // F-M500-Regel: eine `uploaded`-Zeile ohne jede Quellenmarke zählt für SubDL (vor der
        // Zwei-Quellen-Kette war SubDL das einzige Ziel).
        if (!IstHauptsuche(provider) || !string.Equals(status, SubtitleStatus.Uploaded, StringComparison.Ordinal))
        {
            return false;
        }

        return !AnySourceClosed(mediaHash, language, hearingImpaired);
    }

    /// <summary>
    /// F-M500: haelt irgendeine ANDERE Quelle diesen Inhalt? Die Frage der Queue (F-M499): ein Upload bei
    /// der anderen Quelle ist kein Erledigt-Grund fuer diese. Die Herkunft bleibt davon unberuehrt.
    /// </summary>
    /// <param name="contentHash">Content hash of the text.</param>
    /// <param name="provider">The source that is asking.</param>
    /// <returns>True when another source already holds this content.</returns>
    public bool IsContentUploadedForAnotherSource(string? contentHash, SubtitleProvider provider)
        => Enum.GetValues<SubtitleProvider>()

            // F-M507: „eine andere Quelle" heisst eine, die ueberhaupt hochladen kann. Eine Quelle ohne
            // Upload-Weg kann nichts halten; sie zu fragen waere eine Frage ohne Adressat.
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
    /// F-M500: das Urteil nimmt die QUELLE mit. Uebergeben wird, WELCHE Quellen den Inhalt nachweislich
    /// halten (<see cref="IsContentUploadedFor"/>); nur sie bekommen die <c>Uploaded</c>-Zeile mit ihrer
    /// eigenen Marke. Eine Quelle, die ihn NICHT hat, wird dadurch nicht erledigt — sie behaelt ihren
    /// offenen Versuch, und der Aufrufer entscheidet, ob der Kandidat weiter an die Kette geht. Ohne
    /// Quellenbeleg bleibt es bei der quellenneutralen Ablehnung, wie bisher.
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
        // F-M500: die Quelle wird nicht behauptet, sondern geprueft — wer hier steht, hat den Inhalt wirklich.
        var quellen = (settledSources ?? Array.Empty<SubtitleProvider>())
            .Distinct()
            .Where(quelle => IsContentUploadedFor(contentHash, quelle))
            .ToList();

        // F-M500: WELCHE Gruende ein Inhaltsurteil sind, entscheidet der Aufrufer (eine QA-Ablehnung ist
        // keine). Hier zaehlt nur noch der Beleg: wer genannt ist, hat den Inhalt wirklich.
        bool settledAsUploaded = quellen.Count > 0;

        // F-M490: die Marke JE QUELLE — nur fuer die Quelle, die den Inhalt haelt; die andere bleibt offen.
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
    /// F-M670: der Parameter <c>subdlId</c> ist entfallen — die Kennung des Funds geht als
    /// <c>subdlDownloadId</c> in die Marke (Matrix <c>SourceId</c>), nicht mehr in eine eigene Spalte.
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
        // F-M557: der Store fuehrt ISO (ENG), nicht den Code der Quelle (EN).
        language = Language.LanguageMapper.Canonical(language) ?? language;
        if (string.IsNullOrEmpty(itemId) || string.IsNullOrEmpty(subdlId))
        {
            return;
        }

        // F-M672: der verbrauchte Kandidat hängt an der DATEI des Items (Tabelle `badapple`) — die
        // Nummer des fremden Eintrags ist dort erlaubt, weil eine Meldung sie nennt.
        SourceStore.RecordBadApple(
            _db, SourceStore.FileSubjectOfItem(_db, itemId), SourceStore.Subdl, subdlId, language, reason);
    }

    /// <summary>SubDL ids already discarded for this item and language.</summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="language">Language code.</param>
    /// <returns>Discarded release ids.</returns>
    public List<string> GetRejectedCandidates(string itemId, string language)
    {
        // F-M557: der Store fuehrt ISO (ENG), nicht den Code der Quelle (EN).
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
    /// F-M499 (gemessen 15.11.2026, 16:17 im scharfen Lauf): dieselbe Frage wie
    /// <see cref="IsSubtitlesUploaded"/>, aber JE QUELLE — "fertig" heisst hier "fuer DIESE Quelle
    /// fertig".
    /// <para>
    /// Der Anlass: der Seeder hatte nach dem ersten Teil von F-M499 27 Folgen quellenweise in die
    /// Queue gelegt, und die Pipeline warf sie alle wieder weg mit
    /// "[Sub Scribe] SKIP {File} — upload file-complete". Die Dateimarke stand von den SubDL-Uploads,
    /// tvsubtitles hatte auf diesen Dateien noch keine einzige Spur und bekam so nie seinen Versuch;
    /// der Lauf endete mit "0 uploaded". Die quellenblinde Frage war also im Pipeline-Kopf genau
    /// derselbe Defekt, den F-M499 in der Queue schon behoben hatte.
    /// </para>
    /// <para>
    /// Die Marke selbst bleibt quellenblind, denn sie beschreibt die DATEI und nicht den Endpunkt: sie
    /// sagt "alle Spuren sind erledigt", nicht "wer sie erledigt hat". Deshalb wird sie hier nur als
    /// Vorbedingung gelesen, und die Quellenfrage wird darunter an den Spuren entschieden — ueber
    /// <see cref="IsEmbedTerminalFor"/>, also mit derselben Regel wie der Upload selbst (eigene Marke
    /// der Quelle, Ablehnung quellenneutral). So gibt es auch hier nur EINE Leseregel fuer "diese
    /// Quelle hat ihn", und die Ablehnung bleibt ein Urteil ueber den Untertitel, das keine Quelle
    /// ewig offen haelt.
    /// </para>
    /// <para>
    /// Ohne Spurbeleg (Datei ohne eingebettete Untertitel) bleibt die Antwort <c>false</c>: die Marke
    /// laesst sich dann auf keine Quelle abbilden, und "nicht ueberspringen" ist die vorsichtige
    /// Seite — der Lauf arbeitet das Item, und die Kette entscheidet dort je Quelle, statt die Datei
    /// auf Verdacht fuer alle zu erledigen.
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

        // Die Marke sagt "diese Datei ist fertig" — ohne sie ist nichts zu ueberspringen, und der
        // teure Weg (Spuren lesen) faellt damit fuer den Normalfall weg.
        if (_db.Files.FindById(mediaHash)?.SubtitlesUploadedAt == null)
        {
            return false;
        }

        var tracks = _db.Tracks.FindWhere(x => x.MediaHash == mediaHash).ToList();
        if (tracks.Count == 0)
        {
            return false; // kein Spurbeleg, an dem sich die Marke auf eine Quelle abbilden liesse
        }

        // Dieselbe Frage, die auch die Kette je Spur stellt: hat DIESE Quelle diese Spur erledigt?
        // Kosten: eine Zeilenlesung je Spur — einmal je Item im Kopf des Laufs, nicht je Kandidat.
        return tracks.All(track => IsEmbedTerminalFor(mediaHash, track.SubPos, provider));
    }

    /// <summary>
    /// F-M562: die Spursignatur einer Datei — die VERSCHIEDENEN (Sprache, HI)-Paare, sortiert und
    /// verkettet. Nicht die Zahl der Textspuren: liegt eine Sprache zweimal in der Datei, ist sie EINE
    /// Upload-Einheit. Gemessen an „His &amp; Hers" S01E06 am 16.11.2026: 38 Textspuren, vier Sprachen
    /// doppelt (FRA, POR, SPA, ZHO) → 34 Einheiten; mit der Spurenzahl als Nenner stünde die Datei
    /// fälschlich für immer offen.
    /// </summary>
    /// <param name="pairs">Die Paare der Datei.</param>
    /// <returns>Die Signatur, leer wenn die Datei keine Dialogspur hat.</returns>
    public static string SignatureOf(IEnumerable<(string Language, bool HearingImpaired)> pairs) =>
        string.Join(
            "|",
            pairs.Select(p => p.Language.ToUpperInvariant() + (p.HearingImpaired ? "+HI" : string.Empty))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal));

    /// <summary>
    /// F-M557 (Operator-Entscheidung 16.11.2026: „Alle spuren bearbeitet im durchlauf oder übersprungen
    /// ist zu für die Quelle?"): ist die Datei für DIESE Quelle zu? Stempel vorhanden **und** Signatur
    /// unverändert. Die Frage wird bei jedem Nachsehen neu gestellt — der Stempel ist die Antwort eines
    /// Durchlaufs, keine Vorbedingung, die man glauben muss (F-M563).
    /// </summary>
    /// <param name="mediaHash">Der Medienhash der Datei.</param>
    /// <param name="provider">Die Quelle, für die gefragt wird.</param>
    /// <param name="signature">Die aktuelle Spursignatur der Datei; leer = nur der Stempel zählt.</param>
    /// <returns>Wahr, wenn diese Quelle nichts mehr zu tun hat.</returns>
    /// <summary>F-M1019: die Frage, ob die Folge vollstaendig ist.</summary>
    // F-M1019: Selbstmessung der drei Fragen der Quellenpruefung. Nach F-M1017/F-M1018 blieben 145 s
    // in diesem Block, ohne dass eine der drei als Ursache belegt war. Die Wrapper unten messen NUR
    // (Ticks je Frage und Aufrufzahl); sie aendern kein Verhalten.
    private static long _completeTicks, _completeN, _terminalTicks, _terminalN, _pairsTicks, _pairsN;

    /// <summary>F-M1019: setzt die Selbstmessung zurueck (Beginn eines Scans).</summary>
    public static void ResetGateStats()
    {
        _completeTicks = _completeN = _terminalTicks = _terminalN = _pairsTicks = _pairsN = 0;
    }

    /// <summary>F-M1019: die Selbstmessung als Text fuer die Profilzeile.</summary>
    /// <returns>Zahlen, oder null wenn nichts gemessen wurde.</returns>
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

        // F-M668: der Zugeh-Stempel EINER Quelle ist eine `file`-Zeile der Matrix; die Spursignatur, zu
        // der er gehört, steht als Fingerabdruck daneben. Damit gehört die Signatur JE QUELLE — vorher
        // war sie eine gemeinsame Spalte an der Medienzeile.
        var marke = SourceStore.FileMark(_db, mediaHash, Quelle(provider));
        if (marke.ClosedAt == null)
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
    /// F-M620 (Operator-Anweisung 19.11.2026): oeffnet EINE Datei fuer einen neuen Anlauf — die
    /// Zugeh-Stempel der Quellen und die abgelehnten Spur-Urteile, sonst nichts.
    /// <para>
    /// WARUM ES DAS BRAUCHT: die Queue entsteht nur aus offenen Stempeln (F-M557/F-M563). Steht ein
    /// Stempel, wird die Datei nie wieder angesehen — auch dann nicht, wenn fuer sie nachweislich
    /// nichts veroeffentlicht wurde. Gemessen am 18.11.2026: elf Folgen (Eyes, Taylor Swift) standen
    /// als "complete" im Store, waehrend weder SubDL noch tvsubtitles etwas von ihnen hatte, und im
    /// Log stand fuer sie keine einzige Zeile, die das Urteil erklaerte. Der einzige vorhandene
    /// Ausweg war der Ganz-Store-Reset — fuer elf Dateien unverhaeltnismaessig.
    /// </para>
    /// <para>
    /// WAS NICHT ANGEFASST WIRD: echte Uploads (<see cref="SubtitleStatus.Uploaded"/>) und die
    /// Herkunft eines Funds (<c>SidecarEntity.Origin</c>). Beides ist ein Beleg, kein Urteil — wer
    /// ihn loescht, laedt dieselbe Datei ein zweites Mal hoch. Entfernt werden nur Zeilen mit
    /// <see cref="SubtitleStatus.Rejected"/>; die Zeile verschwindet ganz, denn "keine Zeile heisst
    /// offen" ist die Regel des Stores, und ein geleerter Status waere eine Zeile, die niemand mehr
    /// erklaeren kann.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Medien-Hash der Datei.</param>
    /// <param name="stamps">Wahr, wenn die Zugeh-Stempel der Quellen fallen sollen.</param>
    /// <param name="verdicts">Wahr, wenn die abgelehnten Spur-Urteile fallen sollen.</param>
    /// <returns>Wie viele Stempel und wie viele Urteile entfernt wurden.</returns>
    public (int Stamps, int Verdicts) ReopenForRetry(string? mediaHash, bool stamps, bool verdicts)
    {
        if (string.IsNullOrEmpty(mediaHash) || GetMedia(mediaHash) == null)
        {
            return (0, 0);
        }

        int stempel = 0;
        if (stamps)
        {
            // F-M668: die Zugeh-Stempel sind `file`-Zeilen der Matrix — je Quelle eine, mit der Signatur
            // im Fingerabdruck. Sie fallen mit ihrer Signatur, weil die Signatur zu ihnen gehört.
            stempel = SourceStore.ClearFileMarks(_db, mediaHash);
        }

        int urteile = verdicts
            ? _db.Tracks.DeleteMany(x => x.MediaHash == mediaHash && x.Status == SubtitleStatus.Rejected)
            : 0;

        return (stempel, urteile);
    }

    /// <summary>
    /// F-M723 (Betreiberanweisung 24.11.2026: „drop down für alle Einträge des files aus der plugin db
    /// resetten"): ALLES vergessen, was der Store über EINE Mediendatei sagt — Spur-Urteile jedes
    /// Status (nicht nur die abgelehnten), ihre Seitenwagen, die Zugeh-Stempel und die Marken der
    /// Subjekte (Urteil, Beleg, schlechter Download). Der nächste Scan sieht die Datei als neu.
    /// <para>
    /// Warum das nicht <see cref="ReopenForRetry"/> ist: jenes oeffnet nur Absagen und Stempel und
    /// laesst „echte" Urteile stehen (Reup-Schutz). Hier ist das Gegenteil gewollt und ausdruecklich
    /// vom Bediener angestossen — deshalb ein eigener Weg und keine Erweiterung des Retry-Pfads.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Der Medienhash der Datei.</param>
    /// <returns>
    /// Wie viele Spur-Zeilen, Seitenwagen, Stempel und Marken gefallen sind — und wie viele VORHER da
    /// waren (<c>Found…</c>, F-M727). Ohne die Fund-Zahlen ist „0 geloescht" nicht von „nichts da" zu
    /// unterscheiden; genau daran hing die offene S01-Frage.
    /// </returns>
    public (int Tracks, int Sidecars, int Stamps, int Marks, int FoundTracks, int FoundSidecars, bool Known) ForgetMedia(string? mediaHash)
    {
        if (string.IsNullOrEmpty(mediaHash) || GetMedia(mediaHash) is not { } media)
        {
            // F-M727: die Datei ist dem Store UNBEKANNT — das ist eine Auskunft, keine Null.
            return (0, 0, 0, 0, 0, 0, false);
        }

        // F-M723a (Befund 24.11.2026 am Prod-Lauf): der verlaessliche Schluessel ist die DATEI-Kennung,
        // nicht der Medienhash. `TrackId = TrackIdOf(FileId, segment)` — die Zeilen haengen an der Datei.
        // Der Medienhash einer Zeile kann von dem der Datei abweichen (die Datei wurde neu gepackt und
        // traegt seither einen anderen OsHash), dann lief die Suche nach `MediaHash` leer: 244 Marken
        // fielen, 0 Spur- und 0 Seitenwagen-Zeilen. Beide Schluessel werden deshalb gefragt.
        var spuren = _db.Tracks.FindAll()
            .Where(t => string.Equals(t.MediaHash, mediaHash, StringComparison.Ordinal)
                        || string.Equals(t.FileId, media.FileId, StringComparison.Ordinal))
            .ToList();
        // F-M727 (Betreiber-Anweisung 24.11.2026 „Alle 4"): der DRITTE Schluessel. Seitenwagen tragen
        // ihren eigenen Pfad, und der beginnt mit Verzeichnis + Dateiname-Stamm der Mediendatei
        // ("<Ordner>/<Stamm>.<sprache>.<nn>.srt"). Liegt eine Zeile unter einer Kennung, die keine
        // Datei-Zeile mehr hat (Datei neu gepackt, neu eingelesen), faengt dieser Vergleich sie —
        // ohne ihn blieb der Lauf bei 0 Zeilen stehen, obwohl die .srt neben der Datei lag.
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

        // Die Subjekte zuerst: die Marken haengen an Spur-, Seitenwagen- und Datei-Kennung. Waeren die
        // Zeilen schon weg, liesse sich keine Marke mehr zuordnen.
        var subjekte = new List<string> { media.FileId };
        subjekte.AddRange(spuren.Select(t => t.TrackId));
        subjekte.AddRange(wagen.Select(w => w.TrackId));

        int marken = 0;
        foreach (string subjekt in subjekte.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal))
        {
            marken += SourceStore.ForgetSubject(_db, subjekt);
        }

        int stempel = SourceStore.ClearFileMarks(_db, mediaHash);

        // F-M727a (Befund 24.11.2026 am Prod-Lauf von 12.3.8.32): `Delete(id)` vergleicht gegen den
        // SCHLUESSEL der Menge, nicht gegen die Kennung — Spuren sind ueber `MediaHash + "|" + SubPos`
        // verschluesselt, Seitenwagen ueber ihren Inhalts-Hash. Mit `spur.TrackId` traf der Aufruf nie
        // und gab still `false` zurueck: 24 Spuren und 123 Seitenwagen GEFUNDEN, 0 geloescht. `Remove`
        // nimmt die Zeile selbst und trifft sie ueber diesen Schluessel.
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
    /// F-M576: der jüngste Zugeh-Stempel dieser Datei, egal welcher Quelle — die Zeit, zu der die
    /// Datei zuletzt als erledigt vermerkt wurde. Der billige Kopf-Ausstieg braucht sie für EINE
    /// Frage: kann seitdem ein loser Seitenwagen dazugekommen sein? Ist das Verzeichnis älter als
    /// dieser Stempel, ist die Verzeichnisliste unnötig (F-M88c: „settled files skip directory
    /// listings too"), und der Kopf kostet wieder einen Blick statt eines Stream-Abrufs.
    /// </summary>
    /// <param name="mediaHash">Der Medienhash der Datei.</param>
    /// <returns>Der jüngste Stempel, null wenn keine Quelle die Datei je abgeschlossen hat.</returns>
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
    /// F-M577 (Variante B): ist die Ablehnung dieser Spur ein Extraktions-Fehlschlag, der alt genug
    /// fuer einen neuen Versuch ist? Die Ablehnung selbst steht im vorhandenen Store
    /// (<see cref="RejectReason.ExtractionFailed"/>) — kein eigenes Feld, kein Schema-Schritt. Der
    /// Zeitpunkt ist der der Urteils-Zeile (<c>StatusAt</c>), den jeder Schreibpfad ohnehin setzt.
    /// </summary>
    /// <param name="mediaHash">Der Medienhash der Datei.</param>
    /// <param name="subPos">Die Stream-Position der Spur.</param>
    /// <param name="ttl">Wie lange eine solche Ablehnung gilt.</param>
    /// <returns>Wahr, wenn die Spur erneut versucht werden darf.</returns>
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

    /// <summary>F-M557: setzt den Zugeh-Stempel dieser Quelle samt der Signatur, zu der er gehört.</summary>
    /// <param name="mediaHash">Der Medienhash der Datei.</param>
    /// <param name="provider">Die Quelle, die fertig ist.</param>
    /// <param name="signature">Die Spursignatur des Durchlaufs.</param>
    public void MarkCompleteFor(string? mediaHash, SubtitleProvider provider, string? signature)
    {
        if (string.IsNullOrEmpty(mediaHash))
        {
            return;
        }

        // F-M668: das Zugeh-Urteil ist eine `file`-Zeile der Matrix, je Quelle eine, mit der Spursignatur
        // als Fingerabdruck (F-M557/F-M562). Geschrieben wird ausschließlich dort.
        SourceStore.WriteFileMark(_db, _db.Files.FindById(mediaHash), mediaHash, Quelle(provider), DateTime.UtcNow, signature);
    }

    /// <summary>
    /// F-M557/F-M559 (Operator-Korrektur 17.11.2026: „Ist das nicht generell das ziel das verdict zu
    /// schreiben? Jetzt schon wieder ne Lücke?"): die Abrechnung einer Datei für eine Quelle — **je Spur**,
    /// nicht je (Sprache, HI)-Paar.
    /// <para>
    /// DER FEHLER der Paar-Fassung: die Urteile im Store stehen je Position (<see cref="MarkEmbed"/>),
    /// die Abrechnung fragte aber nach Sprache und HI. Zwei Schluessel auf denselben Zeilen sind zwei
    /// Wahrheiten: der Kopf konnte per Position beweisen, dass jede Textspur abgelehnt war (F-M541), und
    /// die Abrechnung fand fuer dieselbe Datei neun offene Paare, weil das neunte kein Kennzeichen trug
    /// (gemessen 17.11. an „Resident.Evil.2026": 9 offene Paare, 8 Sprachen gelistet, alle 22 mst-Dateien
    /// mit offenen Paaren endeten im F-M541-Ausstieg). Deshalb gibt es hier keinen zweiten Urteilsraum:
    /// gefragt wird <see cref="IsEmbedTerminalFor"/> — dieselbe Regel, die auch der Ausstieg und der
    /// Einreiher benutzen.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Der Medienhash der Datei.</param>
    /// <param name="provider">Die Quelle, für die abgerechnet wird.</param>
    /// <param name="positions">Die Positionen der Dialogspuren dieser Datei.</param>
    /// <returns>Die Positionen, für die diese Quelle noch nichts Endgueltiges hat.</returns>
    public List<int> OpenPositionsFor(string? mediaHash, SubtitleProvider provider, IEnumerable<int> positions)
    {
        var offen = new List<int>();
        if (string.IsNullOrEmpty(mediaHash))
        {
            return positions.ToList();
        }

        // F-M560: eine Quelle ohne Upload-Weg haelt nichts offen.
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
    /// F-M562: die Spursignatur — Position, Sprachkennzeichen und HI je Dialogspur, in Positionsfolge.
    /// Weicht sie bei einem spaeteren Besuch ab (Spur dazu, Sprache getauscht, Remux), ist die Datei
    /// offen, auch wenn der Stempel noch steht. Positionen statt Paare, aus demselben Grund wie
    /// <see cref="OpenPositionsFor"/>: das Urteil haengt an der Spur.
    /// </summary>
    /// <param name="positions">Position, Sprache und HI der Dialogspuren.</param>
    /// <returns>Eine stabile Zeichenkette fuer den Vergleich.</returns>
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
    /// F-M554 (Befund 16.11.2026, „Warum wird nichts gesendet?"): dieselbe Frage wie
    /// <see cref="IsSubtitlesUploadedFor(string?, SubtitleProvider)"/>, aber gegen die Spuren, die
    /// WIRKLICH in der Datei liegen.
    /// <para>
    /// DER FEHLER: die Fassung ohne Positionen urteilte ueber die Zeilen, die der Store KENNT
    /// (<c>Embeds.Find(MediaHash)</c>). Kennt er nur einen Teil — etwa weil eine fruehere Fassung an
    /// dieser Datei abgebrochen ist oder weil spaeter Spuren hinzukamen —, dann sind alle bekannten
    /// Zeilen erledigt und die Datei galt als „fertig", obwohl die meisten Spuren nie angesehen wurden.
    /// Der Einreiher fragt dagegen die echten Positionen und sagt „offen"; der Kopf warf das Item
    /// daraufhin in JEDEM Zyklus weg. Gemessen im 21:09-Zyklus: 285 Dateien mit
    /// <c>upload file-complete for every upload source</c>, 0 Uploads.
    /// </para>
    /// <para>
    /// Die Zusicherung bleibt: ohne Dateimarke ist nichts zu ueberspringen (die Marke ist die
    /// Vorbedingung), und ohne Spurbeleg ebenso wenig. Zusaetzlich muss JEDE geforderte Position fuer
    /// diese Quelle erledigt sein — die Regel fuer „erledigt" ist unveraendert
    /// <see cref="IsEmbedTerminalFor"/>.
    /// </para>
    /// </summary>
    /// <param name="mediaHash">Media hash.</param>
    /// <param name="provider">The source in question.</param>
    /// <param name="requiredPositions">Die Spuren, die die Datei wirklich hat.</param>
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
            // Keine Spur bekannt: dann entscheidet die alte Lesart (Zeilenbeleg), nicht der Zufall.
            return IsSubtitlesUploadedFor(mediaHash, provider);
        }

        if (_db.Files.FindById(mediaHash)?.SubtitlesUploadedAt == null)
        {
            return false;
        }

        // Eine Datei ist erst fertig, wenn die Marke steht UND jede vorhandene Spur fuer diese Quelle
        // erledigt ist. Zeilen, die der Store zusaetzlich kennt, stoeren nicht — sie sind erledigt.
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
    /// F-M602 (Operator-Freigabe 18.11.2026: „Ja"): oeffnet eine Schreibklammer auf dem Store. Gemessen
    /// am 18.11.2026 im Upload-Lauf: 320 <c>media upsert</c> + 123 <c>embed</c>-Schreibvorgaenge mit
    /// Median 99 ms / Mittel 238 ms — 105 s von 257 s Laufzeit (41 %) gingen fuer einzelne Commits weg.
    /// Der Store kann das laengst buendeln (<c>ScribeSqliteContext.BeginBatch</c>, Grenze 500 Zeilen);
    /// die Laeufe haben die Klammer nur nie geoeffnet.
    /// </summary>
    public void BeginBatch() => _db.BeginBatch();

    /// <summary>F-M602: schliesst die Schreibklammer und schreibt, was sie gesammelt hat.</summary>
    public void EndBatch() => _db.EndBatch();

    /// <summary>No-op flush: the store persists at the point of the write.</summary>
    /// <summary>
    /// F-M614: schreibt, was im Speicher offen ist, sofort in die Datei. Bis 18.11.2026 war das eine
    /// leere Methode — die Aufrufer glaubten an einen Flush, und die Zeilen lagen bis zum Laufende in
    /// der F-M602-Klammer. Ein Neustart mitten im Lauf rollte sie zurueck.
    /// </summary>
    public void Flush() => _db.FlushPending();

    /// <summary>Runs a write and flushes. Kept so call sites read as a unit of work.</summary>
    /// <param name="mark">The write to perform.</param>
    public void MarkAndFlush(Action mark)
    {
        mark();
    }

    /// <summary>
    /// F-M580 (Operator-Anweisung 17.11.2026: „Die absicht wurde bereits mehrfach kommuniziert. Es ist ein
    /// verdict, paar schließen."): ein gespeichertes Urteil schließt das Paar — auch bei einer
    /// Sidecar-Datei, deren Spruch am INHALT hängt und nicht an einer Position. F-M557 hat denselben
    /// Endzustand für eingebettete Spuren längst festgelegt; der Paar-Frage fehlte die Entsprechung, weil
    /// sie nur Hochlade-Marken las. Folge in Produktion (17.11.2026, `Best.Medicine.S02E06`): fünfmal
    /// „still open: tvsubtitles, subdl" → SKIP als „identical subtitle already known in this file" →
    /// „no stream survived local screening", jede Runde erneut gezählt, nie gesendet.
    /// </summary>
    /// <param name="mediaHash">Der Medienhash der Datei.</param>
    /// <param name="language">Die Sprache des Paars.</param>
    /// <param name="hearingImpaired">Das HI-Kennzeichen des Paars.</param>
    /// <returns>Wahr, wenn ein gespeichertes Inhalts-Urteil das Paar entschieden hat.</returns>
    public bool PairIsDecided(string? mediaHash, string language, bool hearingImpaired)
    {
        if (string.IsNullOrEmpty(mediaHash) || string.IsNullOrWhiteSpace(language))
        {
            return false;
        }

        // F-M557: der Store fuehrt ISO (ENG), nicht den Code der Quelle (EN).
        language = Language.LanguageMapper.Canonical(language) ?? language;

        // F-M582 (Operator-Anweisung 17.11.2026: „Es muss schon zur selben Quelle duplicate sein. Es soll bei
        // tvst hochgeladen werden auch wenn es bei subdl schon vorliegt."): ein Inhalts-Urteil schliesst das
        // Paar nur, wenn der Text NIRGENDS mehr hochgehen darf — also nur bei bekannter Herkunft (er wurde
        // heruntergeladen, F-M487). Ist die Herkunft unbekannt, ist „in dieser Datei nochmal vorhanden" kein
        // Duplikat fuer eine Quelle, sondern ein Kandidat: das Paar bleibt offen und die Kette bekommt ihn.
        bool DarfNirgendsHoch(string? contentHash) =>
            !string.IsNullOrEmpty(contentHash) && GetOrigin(contentHash).Origin is not null;

        // F-M586: ein Sprachurteil schliesst das Paar ohne Inhaltsfrage — es sagt nicht „wir haben den
        // Text", sondern „keine Quelle führt diese Sprache". Geschrieben wird es nur, wenn das Paar
        // ohnehin belegt ist (siehe SettleDuplicateContent), damit ein spaeter eingeschalteter SubDL
        // nicht auf einem Urteil sitzt, das nur aus der Schalterstellung entstand.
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
    /// F-M583 (Operator-Anweisung 17.11.2026: „Einmal im Store duplicate self und duplicate content
    /// zurücksetzen, danach wieder normalisieren"): verwirft Urteile, die KEINEN Beleg haben.
    /// <para>
    /// Ein Urteil ist hier <c>duplicate-self-echo</c> oder <c>duplicate-content</c>. Es hat nur dann
    /// Bestand, wenn irgendeine Quelle den Text nachweislich haelt (Upload-Kennzeichen oder
    /// Upload-Zeitpunkt) oder wenn die Herkunft bekannt ist (heruntergeladen — der Text darf nirgends
    /// hoch, F-M487). Fehlt beides, war der Spruch eine Behauptung: er entstand aus Queue- und
    /// Sprachpruefungen (F-M581) oder aus einem Beleg, der sich nicht wiederfindet. Die Zeile wird
    /// geloescht — „geloescht" heisst „unbekannt", und der naechste Lauf urteilt neu.
    /// </para>
    /// <para>
    /// Idempotent: was einmal weg ist, kommt nicht wieder; ein Lauf ohne solche Zeilen meldet 0.
    /// </para>
    /// </summary>
    /// <returns>Anzahl der verworfenen Zeilen (eingebettet + Sidecar).</returns>
    public int ClearVerdictsWithoutEvidence()
    {
        // F-M583/F-M668: ein Urteil hat nur Bestand, wenn irgendeine Quelle das Paar geschlossen hat
        // (Marke mit Zeitpunkt oder Einsende-Id in der Matrix) oder wenn die Herkunft bekannt ist.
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

        // F-M1057: die Pruefung liest eine AUSKUNFT (Schluessel und die Felder, die sie braucht), keine
        // 13.431 Objekte. Entfernt wird nur, was die Pruefung beanstandet — und diese Zeile wird einzeln
        // geholt, weil nur die verfolgte Instanz geloescht werden kann.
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
                var spur = _db.Tracks.FindById(zeile.TrackId);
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
    /// F-M951: führt die Quellen-Zettel zweier Zeilen zusammen, die als dieselbe Datei erkannt wurden.
    /// Je Quelle gewinnt der jüngere Zeitpunkt — ein älterer Zettel darf einen neueren nicht ersetzen.
    /// </summary>
    /// <param name="links">Der Zettel der bleibenden Zeile, oder null.</param>
    /// <param name="rechts">Der Zettel der verschwindenden Zeile, oder null.</param>
    /// <returns>Die zusammengeführte Form für die Spalte.</returns>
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
