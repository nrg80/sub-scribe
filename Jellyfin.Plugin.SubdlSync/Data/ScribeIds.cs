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
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.SubScribe.Data;

/// <summary>
/// ST-21 (operator decision 21.11.2026): the own identifiers — three fields, one display string.
/// <para>
/// WHY OWN IDENTIFIERS: until schema 21 the identifier of a medium was its OSHash and that of a track
/// "&lt;hash&gt;|&lt;position&gt;". Both are a statement about the CONTENT, not about the THING: a
/// newly tagged container gets a new hash, hence a new identity, and every track below it
/// a new identifier — although it is the same file and the same track. An identifier that changes
/// while the thing stays is no identifier. From schema 22 on it is random, unique and immutable.
/// </para>
/// <para>
/// ST-20 (operator correction 22.11.2026): THE ID IS A READABLE TEXT COLUMN, and its MARK says the
/// level — <c>[xxxx]</c> pack, <c>#yyyyy</c> file, <c>#yyyyy#zzz</c> embedded track,
/// <c>#yyyyy&amp;zzz</c> sidecar. The file id is contained in the track id; a second field beside it would be
/// a second statement about the same thing. Capacity: 61^4 = 13 845 841 packs, 61^5 = 844 596 301
/// files, 61^3 = 226 981 tracks per file.
/// </para>
/// <para>
/// THE ALPHABET: <c>1-9a-zA-Z</c> — 61 characters. The <c>0</c> is missing DELIBERATELY: it is a pure filler for
/// an empty segment. That makes "empty" distinguishable from "assigned", without a zero ever being able to
/// stand in a real segment, and an id can be read back unambiguously.
/// </para>
/// </summary>
public static class ScribeIds
{
    /// <summary>The alphabet of real segments: <c>1-9a-zA-Z</c> (61 characters), without the zero.</summary>
    public const string Alphabet = "123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";

    /// <summary>Length of the pack segment (<c>xxxx</c>).</summary>
    public const int PackSegment = 4;

    /// <summary>Length of the file segment (<c>yyyyy</c>).</summary>
    public const int FileSegment = 5;

    /// <summary>Length of the track segment (<c>zzz</c>).</summary>
    public const int TrackSegment = 3;

    /// <summary>
    /// ST-20: the three marks an id carries. None of them is in the alphabet <c>1-9a-zA-Z</c>,
    /// so no form can be confused with another.
    /// </summary>
    public const char PackOpen = '[';

    /// <summary>ST-20: the closing bracket of a pack id.</summary>
    public const char PackClose = ']';

    /// <summary>ST-20: the mark of the file level and of the embedded track.</summary>
    public const char FileMark = '#';

    /// <summary>ST-20: the character that marks a track as a SIDECAR in the third field.</summary>
    public const char SidecarMark = '&';

    /// <summary>The filler of an empty segment (a whole segment of zeros).</summary>
    public const char Filler = '0';

    /// <summary>Capacity of the pack segment (61^4 = 13 845 841).</summary>
    public static readonly long PackCapacity = Capacity(PackSegment);

    /// <summary>Capacity of the file segment (61^5 = 844 596 301).</summary>
    public static readonly long FileCapacity = Capacity(FileSegment);

    /// <summary>Capacity of the track segment (61^3 = 226 981) — per file.</summary>
    public static readonly long TrackCapacity = Capacity(TrackSegment);

    private static long Capacity(int length)
    {
        long n = 1;
        for (int i = 0; i < length; i++)
        {
            n *= Alphabet.Length;
        }

        return n;
    }

    /// <summary>True when the segment has the right length and carries only characters of the alphabet.</summary>
    /// <param name="segment">The segment to test.</param>
    /// <param name="length">Expected length.</param>
    /// <returns>True for a real (non-empty) segment.</returns>
    public static bool IsSegment(string? segment, int length)
    {
        if (segment == null || segment.Length != length)
        {
            return false;
        }

        foreach (char c in segment)
        {
            if (Alphabet.IndexOf(c, StringComparison.Ordinal) < 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>True when the segment is empty (<c>""</c> or the filler of the segment).</summary>
    /// <param name="segment">The segment to test.</param>
    /// <param name="length">Length of the segment's level.</param>
    /// <returns>True for an empty segment.</returns>
    public static bool IsEmptySegment(string? segment, int length)
        => string.IsNullOrEmpty(segment) || segment == new string(Filler, length);

    /// <summary>
    /// ST-20 (operator correction 22.11.2026): THE ID IS THE TEXT — four forms, and the marks
    /// <c>[ ] # &amp;</c> say the level:
    /// <list type="bullet">
    /// <item><description>Pack: <c>[xxxx]</c> — vier Zeichen in eckigen Klammern.</description></item>
    /// <item><description>File: <c>#yyyyy</c> — five characters with a leading <c>#</c>.</description></item>
    /// <item><description>Embedded track: <c>#yyyyy#zzz</c> — file id, <c>#</c>, three characters.</description></item>
    /// <item><description>Sidecar: <c>#yyyyy&amp;zzz</c> — file id, <c>&amp;</c>, three characters.</description></item>
    /// </list>
    /// <para>
    /// WHY THE FORM SPEAKS FOR ITSELF: an identifier that cannot be read needs a second field
    /// that explains it — and the second field is a second truth about the same thing. Here the
    /// level stands in the id, the file id is contained in the track and sidecar id, and a <c>FileId</c> field beside it
    /// would be a repetition. <c>#</c> and <c>&amp;</c> are not in the alphabet <c>1-9a-zA-Z</c>, so
    /// they can never be confused with a real character.
    /// </para>
    /// </summary>
    /// <param name="packId">The four-character pack segment.</param>
    /// <returns>The pack id, <c>[xxxx]</c>.</returns>
    public static string PackIdOf(string? packId) => PackOpen + PackPart(packId) + PackClose;

    /// <summary>
    /// ST-36: the PACK SEGMENT of a value that may be a segment or already a full id. Whoever
    /// passes an id gets its segment — otherwise <c>[FrEI]</c> produces the id <c>[[FrEI]]</c>.
    /// Exactly that happened in a schema 23 store upgrade: there the identifiers already stand in
    /// readable form, and the conversion wrapped them a second time — the foreign key of
    /// <c>pack_track</c> fired and the whole upgrade fell back into its rollback.
    /// </summary>
    /// <param name="packId">Segment or full pack id.</param>
    /// <returns>The four-character segment.</returns>
    private static string PackPart(string? packId)
    {
        string value = packId ?? string.Empty;
        if (value.Length == PackSegment + 2 && value[0] == PackOpen && value[value.Length - 1] == PackClose)
        {
            return value.Substring(1, PackSegment);
        }

        return Fill(value, PackSegment);
    }

    /// <summary>ST-20: the id of a FILE — <c>#yyyyy</c>.</summary>
    /// <param name="fileId">The five-character file segment, or a full file id.</param>
    /// <returns>The file id.</returns>
    public static string FileIdOf(string? fileId) => "#" + FilePart(fileId);

    /// <summary>ST-20: the id of an embedded TRACK — <c>#yyyyy#zzz</c>.</summary>
    /// <param name="fileId">The file segment or a full file id.</param>
    /// <param name="trackId">The track segment or a full track id (then its segment is taken).</param>
    /// <returns>The track id.</returns>
    public static string TrackIdOf(string? fileId, string? trackId)
        => "#" + FilePart(fileId) + "#" + TrackPart(trackId);

    /// <summary>ST-20: the id of a SIDECAR — <c>#yyyyy&amp;zzz</c>.</summary>
    /// <param name="fileId">The file segment or a full file id.</param>
    /// <param name="trackId">The track segment or a full id.</param>
    /// <returns>The sidecar id.</returns>
    public static string SidecarIdOf(string? fileId, string? trackId)
        => "#" + FilePart(fileId) + "&" + TrackPart(trackId);

    /// <summary>
    /// The FILE SEGMENT of a value that may be a segment or already a full id. Whoever passes an id
    /// gets its segment — so <c>#yyyyy</c> does not become <c>##yyyyy</c>.
    /// </summary>
    /// <param name="fileId">Segment or full file id.</param>
    /// <returns>The five-character segment.</returns>
    private static string FilePart(string? fileId)
    {
        string value = fileId ?? string.Empty;
        if (value.Length == FileSegment + 1 && value[0] == FileMark)
        {
            value = value.Substring(1);
        }

        return Fill(value, FileSegment);
    }

    /// <summary>The TRACK SEGMENT of a value that may be a segment or already a full id.</summary>
    /// <param name="trackId">Segment or full track id.</param>
    /// <returns>The three-character segment.</returns>
    private static string TrackPart(string? trackId)
    {
        string value = trackId ?? string.Empty;
        string part = TrackPartOf(value);
        return Fill(string.IsNullOrEmpty(part) ? value : part, TrackSegment);
    }

    /// <summary>
    /// ST-20: the FILE ID contained in a track or sidecar id (<c>#yyyyy</c>) — or the id
    /// itself when it already is a file id. Empty when the form does not fit.
    /// </summary>
    /// <param name="id">A track, sidecar or file id.</param>
    /// <returns>The file id, or an empty string.</returns>
    public static string FileOf(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length < FileSegment + 1 || id[0] != '#')
        {
            return string.Empty;
        }

        return id.Substring(0, FileSegment + 1);
    }

    /// <summary>
    /// ST-20: the TRACK SEGMENT of a track or sidecar id (<c>zzz</c>), empty for a file id.
    /// </summary>
    /// <param name="id">A track or sidecar id.</param>
    /// <returns>The three-character segment, or an empty string.</returns>
    public static string TrackPartOf(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length != 2 + FileSegment + TrackSegment || id[0] != '#')
        {
            return string.Empty;
        }

        char mark = id[FileSegment + 1];
        return mark == '#' || mark == SidecarMark ? id.Substring(FileSegment + 2) : string.Empty;
    }

    /// <summary>ST-20: true when the id has the form of a sidecar (<c>#yyyyy&amp;zzz</c>).</summary>
    /// <param name="id">A track or sidecar id.</param>
    /// <returns>True for a sidecar id.</returns>
    public static bool IsSidecarId(string? id)
        => !string.IsNullOrEmpty(id) && id.Length == 2 + FileSegment + TrackSegment
           && id[0] == '#' && id[FileSegment + 1] == SidecarMark;

    /// <summary>ST-20: true when the id has the form of an embedded track (<c>#yyyyy#zzz</c>).</summary>
    /// <param name="id">A track or sidecar id.</param>
    /// <returns>True for an embedded track id.</returns>
    public static bool IsTrackId(string? id)
        => !string.IsNullOrEmpty(id) && id.Length == 2 + FileSegment + TrackSegment
           && id[0] == '#' && id[FileSegment + 1] == '#';

    /// <summary>ST-20: true when the id has the form of a pack (<c>[xxxx]</c>).</summary>
    /// <param name="id">A pack id.</param>
    /// <returns>True for a pack id.</returns>
    public static bool IsPackId(string? id)
        => !string.IsNullOrEmpty(id) && id.Length == PackSegment + 2
           && id[0] == '[' && id[^1] == ']'
           && IsSegment(id.Substring(1, PackSegment), PackSegment);

    /// <summary>ST-20: true when the id has the form of a file (<c>#yyyyy</c>).</summary>
    /// <param name="id">A file id.</param>
    /// <returns>True for a file id.</returns>
    public static bool IsFileId(string? id)
        => !string.IsNullOrEmpty(id) && id.Length == FileSegment + 1
           && id[0] == '#' && IsSegment(id.Substring(1), FileSegment);

    /// <summary>
    /// ST-20: reads a track or sidecar id into its parts. A file id yields the file and an
    /// empty track; a pack yields nothing.
    /// </summary>
    /// <param name="id">The id.</param>
    /// <param name="fileId">The file part, empty when the id is not of that shape.</param>
    /// <param name="trackId">The track part, empty for a file id.</param>
    /// <param name="isSidecar">True when the id carried the sidecar mark.</param>
    /// <returns>True when the id has one of the four shapes.</returns>
    public static bool TryParse(string? id, out string fileId, out string trackId, out bool isSidecar)
    {
        fileId = string.Empty;
        trackId = string.Empty;
        isSidecar = false;

        if (string.IsNullOrEmpty(id))
        {
            return false;
        }

        if (IsFileId(id))
        {
            fileId = id.Substring(1);
            return true;
        }

        if (!IsTrackId(id) && !IsSidecarId(id))
        {
            return false;
        }

        fileId = id.Substring(1, FileSegment);
        trackId = id.Substring(FileSegment + 2);
        isSidecar = id[FileSegment + 1] == SidecarMark;
        return true;
    }

    /// <summary>Pads a segment to its width; an empty one becomes the run of zeros.</summary>
    /// <param name="segment">The segment.</param>
    /// <param name="length">Its width.</param>
    /// <returns>The padded segment.</returns>
    public static string Fill(string? segment, int length)
        => string.IsNullOrEmpty(segment) ? new string(Filler, length) : segment;

    /// <summary>A random segment of the stated width from the alphabet (cryptographic).</summary>
    /// <param name="length">Segment width.</param>
    /// <returns>A fresh segment.</returns>
    public static string NewSegment(int length)
    {
        var sb = new StringBuilder(length);
        Span<byte> puffer = stackalloc byte[length];
        RandomNumberGenerator.Fill(puffer);
        for (int i = 0; i < length; i++)
        {
            // 256 is not a multiple of 61; the modulo leans slightly towards the first characters. For an
            // identifier that only has to be unique, that does not matter — and the caller checks
            // against the store anyway.
            sb.Append(Alphabet[puffer[i] % Alphabet.Length]);
        }

        return sb.ToString();
    }

    /// <summary>
    /// A fresh pack identifier, checked against the store. The check is no formality: 4 characters
    /// are 13.8 million possibilities, and a duplicate identifier would be two packs under one name.
    /// </summary>
    /// <param name="besetzt">Checks whether an identifier is already taken.</param>
    /// <returns>A fresh, unused pack segment.</returns>
    public static string NewPackId(Func<string, bool> occupied)
    {
        for (int currentAttempt = 0; currentAttempt < 1000; currentAttempt++)
        {
            string id = NewSegment(PackSegment);
            if (!occupied(id))
            {
                return id;
            }
        }

        throw new InvalidOperationException("no free pack id after 1000 attempts");
    }

    /// <summary>A fresh file identifier, checked against the store.</summary>
    /// <param name="besetzt">Checks whether an identifier is already taken.</param>
    /// <returns>A fresh, unused file segment.</returns>
    public static string NewFileId(Func<string, bool> occupied)
    {
        for (int currentAttempt = 0; currentAttempt < 1000; currentAttempt++)
        {
            string id = NewSegment(FileSegment);
            if (!occupied(id))
            {
                return id;
            }
        }

        throw new InvalidOperationException("no free file id after 1000 attempts");
    }

    /// <summary>
    /// A fresh track identifier WITHIN a file, checked against this file's store. The
    /// number space is per file; 226 981 possibilities are available for the tracks and sidecars of ONE
    /// file, and no identifier is ever reused.
    /// </summary>
    /// <param name="besetzt">Checks whether an identifier is already taken in this file.</param>
    /// <returns>A fresh, unused track segment.</returns>
    public static string NewTrackId(Func<string, bool> occupied)
    {
        for (int currentAttempt = 0; currentAttempt < 1000; currentAttempt++)
        {
            string id = NewSegment(TrackSegment);
            if (!occupied(id))
            {
                return id;
            }
        }

        throw new InvalidOperationException("no free track id after 1000 attempts");
    }

    /// <summary>The capacity of a segment as text, for documentation and diagnostics.</summary>
    /// <param name="length">Segment width.</param>
    /// <returns>The capacity.</returns>
    public static string CapacityText(int length)
        => Capacity(length).ToString(CultureInfo.InvariantCulture);
}
