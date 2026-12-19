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
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// F-M784 to F-M788: the cache for the extracted subtitle tracks — one track, one ZIP,
/// in the same folder and under the same roof as the archives.
/// <para>
/// WHY: a track has to leave the media container before it goes anywhere. Until 12.3.8.75 this
/// happened afresh in every run, and what came out of it was thrown away at the end of the run
/// (<see cref="RunWorkFiles"/>). What is expensive about it is not unpacking and not packing, but
/// READING the container from disk — on a host whose disk lasts longer than its memory was ever
/// filled, that is exactly the item one takes away.
/// </para>
/// <para>
/// WHAT DOES NOT HAPPEN HERE: no hash is computed over the container. A content hash costs a
/// full read of the file — the same work the cache is meant to save; paying it before the lookup
/// would make every hit as expensive as a miss. The name is built from
/// values that a look at the file yields anyway.
/// </para>
/// </summary>
public static class ExtractedTrackStore
{
    /// <summary>Prefix of every key, so a stored track never answers for a stored archive.</summary>
    public const string KeyPrefix = "track-";

    /// <summary>The one member name every entry carries — fixed, so the ZIP is deterministic.</summary>
    public const string MemberName = "track.srt";

    /// <summary>
    /// The stamp every entry carries. A fixed point in time, so two writes of the same text give the same
    /// bytes and a hit cannot be told from a fresh extraction (F-M787).
    /// </summary>
    public static readonly DateTimeOffset FixedStamp = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Builds the store key from what one look at the file gives: the item, the position of the track
    /// inside the container, the size, the last write and the creation of the container.
    /// </summary>
    /// <param name="itemId">Identifier of the media item in the library.</param>
    /// <param name="mediaPath">Path of the media container — only read for its numbers, never stored.</param>
    /// <param name="position">Position of the track as ffmpeg counts it.</param>
    /// <returns>The key, or null when the file cannot be looked at.</returns>
    public static string? KeyFor(string? itemId, string? mediaPath, int position)
    {
        if (string.IsNullOrWhiteSpace(itemId) || string.IsNullOrWhiteSpace(mediaPath))
        {
            return null;
        }

        try
        {
            var datei = new FileInfo(mediaPath);
            if (!datei.Exists)
            {
                return null;
            }

            return string.Concat(
                KeyPrefix,
                Sanitize(itemId),
                "-",
                position.ToString(CultureInfo.InvariantCulture),
                "-",
                datei.Length.ToString(CultureInfo.InvariantCulture),
                "-",
                datei.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture),
                "-",
                datei.CreationTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception)
        {
            return null;
        }
    }


    /// <summary>
    /// F-M1021 (concept paper "pack building without file access", stage 1): the content signature
    /// of a subtitle track. It contains ONLY what describes the text — codec, title, forced, default.
    /// The language code deliberately does NOT belong to it: if it is written into the container
    /// afterwards, the text does not change, and the stored text has to keep applying. Exactly this
    /// case made two seasons extract a second time on 13.12.2026.
    /// </summary>
    /// <param name="codec">Codec of the track.</param>
    /// <param name="title">Title of the track.</param>
    /// <param name="forced">Forced flag.</param>
    /// <param name="isDefault">Default flag.</param>
    /// <returns>The signature, or null when nothing is present.</returns>
    public static string? SignatureOf(string? codec, string? title, bool forced, bool isDefault)
    {
        if (codec == null && title == null)
        {
            return null;
        }

        return string.Join(
            "|",
            codec ?? string.Empty,
            (title ?? string.Empty).Trim(),
            forced ? "1" : "0",
            isDefault ? "1" : "0");
    }

    /// <summary>
    /// F-M1021: the content key of a track. It carries item, position and signature — no
    /// size and no time. A write into the file therefore does not invalidate it.
    /// </summary>
    /// <param name="itemId">Identifier of the media item.</param>
    /// <param name="position">Position of the track.</param>
    /// <param name="signature">The signature from <see cref="SignatureOf"/>.</param>
    /// <returns>The key, or null.</returns>
    public static string? ContentKeyFor(string? itemId, int position, string? signature)
    {
        if (string.IsNullOrWhiteSpace(itemId) || string.IsNullOrWhiteSpace(signature))
        {
            return null;
        }

        byte[] roh = Encoding.UTF8.GetBytes(signature);
        byte[] hash;
        using (var sha = System.Security.Cryptography.SHA256.Create())
        {
            hash = sha.ComputeHash(roh);
        }

        return string.Concat(
            KeyPrefix,
            "c-",
            Sanitize(itemId),
            "-",
            position.ToString(CultureInfo.InvariantCulture),
            "-",
            Convert.ToHexString(hash, 0, 6).ToLowerInvariant());
    }

    /// <summary>
    /// Reads a stored track. The ZIP is unpacked in memory and nothing about it survives the call.
    /// </summary>
    /// <param name="store">The shared store (the download cache's own instance).</param>
    /// <param name="itemId">Identifier of the media item.</param>
    /// <param name="mediaPath">Path of the media container.</param>
    /// <param name="position">Position of the track.</param>
    /// <param name="text">The subtitle text when found.</param>
    /// <returns>True when a usable entry answered.</returns>
    public static bool TryGet(ArchiveDiskCache? store, string? itemId, string? mediaPath, int position, out string? text)
        => TryGet(store, itemId, mediaPath, position, null, out text);

    /// <summary>
    /// F-M1021: reads a track. First the exact key (size and time match), then the
    /// content one — that one applies when the file was merely touched or re-tagged.
    /// </summary>
    /// <param name="store">The shared store.</param>
    /// <param name="itemId">Identifier of the media item.</param>
    /// <param name="mediaPath">Path of the container.</param>
    /// <param name="position">Position of the track.</param>
    /// <param name="signature">Signature of the track, or null.</param>
    /// <param name="text">The text that was found.</param>
    /// <returns>True when a usable entry answers.</returns>
    public static bool TryGet(ArchiveDiskCache? store, string? itemId, string? mediaPath, int position, string? signature, out string? text)
    {
        if (TryGetExact(store, itemId, mediaPath, position, out text))
        {
            return true;
        }

        string? inhaltlich = ContentKeyFor(itemId, position, signature);
        if (store == null || inhaltlich == null || !store.TryGet(inhaltlich, out byte[]? zwischen) || zwischen == null)
        {
            text = null;
            return false;
        }

        text = Unpack(zwischen);
        if (text == null)
        {
            store.Remove(inhaltlich, "unreadable");
            return false;
        }

        return true;
    }

    private static bool TryGetExact(ArchiveDiskCache? store, string? itemId, string? mediaPath, int position, out string? text)
    {
        text = null;
        string? key = KeyFor(itemId, mediaPath, position);
        if (store == null || key == null || !store.TryGet(key, out byte[]? zip) || zip == null)
        {
            return false;
        }

        text = Unpack(zip);
        if (text == null)
        {
            // An entry that can no longer be unpacked is not a hit: it is removed, not
            // repaired (F-M787). The next run extracts the track afresh.
            store.Remove(key, "unreadable");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Stores one track as a ZIP with a single member.
    /// </summary>
    /// <param name="store">The shared store.</param>
    /// <param name="itemId">Identifier of the media item.</param>
    /// <param name="mediaPath">Path of the media container.</param>
    /// <param name="position">Position of the track.</param>
    /// <param name="text">The subtitle text, exactly as ffmpeg produced it.</param>
    /// <returns>True when it was written.</returns>
    public static bool Put(ArchiveDiskCache? store, string? itemId, string? mediaPath, int position, string? text)
        => Put(store, itemId, mediaPath, position, null, text);

    /// <summary>
    /// F-M1021: stores a track — under the exact key AND under the content one. The
    /// content one survives a later re-tagging of the file.
    /// </summary>
    /// <param name="store">The shared store.</param>
    /// <param name="itemId">Identifier of the media item.</param>
    /// <param name="mediaPath">Path of the container.</param>
    /// <param name="position">Position of the track.</param>
    /// <param name="signature">Signature of the track, or null.</param>
    /// <param name="text">The subtitle text.</param>
    /// <returns>True when it was written.</returns>
    public static bool Put(ArchiveDiskCache? store, string? itemId, string? mediaPath, int position, string? signature, string? text)
    {
        if (store == null || string.IsNullOrEmpty(text))
        {
            return false;
        }

        string? key = KeyFor(itemId, mediaPath, position);
        if (key == null)
        {
            return false;
        }

        byte[] koerper = Pack(text);
        store.Put(key, koerper);

        string? inhaltlich = ContentKeyFor(itemId, position, signature);
        if (inhaltlich != null && inhaltlich != key)
        {
            store.Put(inhaltlich, koerper);
        }

        return true;
    }

    /// <summary>
    /// Packs one subtitle into a ZIP with one member and a fixed stamp.
    /// </summary>
    /// <param name="text">The subtitle text.</param>
    /// <returns>The archive body.</returns>
    public static byte[] Pack(string text)
    {
        byte[] inhalt = Encoding.UTF8.GetBytes(text);
        using var puffer = new MemoryStream();
        using (var zip = new ZipArchive(puffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var eintrag = zip.CreateEntry(MemberName, CompressionLevel.Optimal);
            eintrag.LastWriteTime = FixedStamp;
            using var ziel = eintrag.Open();
            ziel.Write(inhalt, 0, inhalt.Length);
        }

        return puffer.ToArray();
    }

    /// <summary>
    /// Unpacks the single member of an entry into text. Anything else is not an entry.
    /// </summary>
    /// <param name="zip">The archive body.</param>
    /// <returns>The text, or null when the body is not one readable member.</returns>
    public static string? Unpack(byte[]? zip)
    {
        if (zip == null || zip.Length == 0)
        {
            return null;
        }

        try
        {
            using var puffer = new MemoryStream(zip, writable: false);
            using var archiv = new ZipArchive(puffer, ZipArchiveMode.Read);
            if (archiv.Entries.Count != 1)
            {
                return null;
            }

            using var quelle = archiv.Entries[0].Open();
            using var leser = new StreamReader(quelle, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
            return leser.ReadToEnd();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Keeps a key readable and free of anything but letters, digits and dashes.</summary>
    /// <param name="value">The raw part of the key.</param>
    /// <returns>The cleaned part.</returns>
    private static string Sanitize(string value)
    {
        var bauer = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            bool gut = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-';
            if (gut)
            {
                bauer.Append(c);
            }

            if (bauer.Length >= 48)
            {
                break;
            }
        }

        return bauer.Length > 0 ? bauer.ToString() : "item";
    }
}
