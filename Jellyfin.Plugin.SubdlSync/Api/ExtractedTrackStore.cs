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
/// F-M784 bis F-M788: der Zwischenspeicher für die ausgepackten Untertitelspuren — eine Spur, ein ZIP,
/// im selben Ordner und unter derselben Decke wie die Archive.
/// <para>
/// WARUM: eine Spur muss den Medienbehälter verlassen, bevor sie irgendwohin geht. Bis 12.3.8.75 geschah
/// das in jedem Lauf neu, und was dabei herauskam, wurde am Laufende weggeworfen
/// (<see cref="RunWorkFiles"/>). Teuer ist daran nicht das Entpacken und nicht das Packen, sondern das
/// LESEN des Behälters von der Platte — auf einem Wirt, dessen Platte länger steht als sein Speicher je
/// belegt war, ist das genau der Posten, den man wegnimmt.
/// </para>
/// <para>
/// WAS HIER NICHT PASSIERT: es wird kein Hash über den Behälter gerechnet. Ein Inhaltshash kostet ein
/// vollständiges Lesen der Datei — dieselbe Arbeit, die der Speicher ersparen soll; ihn vor dem
/// Nachschlagen zu zahlen machte jeden Treffer so teuer wie einen Fehltreffer. Der Name entsteht aus
/// Werten, die ein Blick auf die Datei ohnehin liefert.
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
    /// F-M1021 (Konzeptpapier "pack building without file access", Stufe 1): die inhaltliche Signatur
    /// einer Untertitelspur. Sie enthaelt NUR, was den Text beschreibt — Codec, Titel, Forced, Default.
    /// Das Sprachkennzeichen gehoert bewusst NICHT dazu: wird es nachtraeglich in den Container
    /// geschrieben, aendert sich der Text nicht, und der abgelegte Text muss weiter gelten. Genau dieser
    /// Fall liess am 13.12.2026 zwei Staffeln ein zweites Mal extrahieren.
    /// </summary>
    /// <param name="codec">Codec der Spur.</param>
    /// <param name="title">Titel der Spur.</param>
    /// <param name="forced">Forced-Kennzeichen.</param>
    /// <param name="isDefault">Default-Kennzeichen.</param>
    /// <returns>Die Signatur, oder null wenn nichts vorliegt.</returns>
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
    /// F-M1021: der inhaltliche Schluessel einer Spur. Er traegt Item, Position und Signatur — keine
    /// Groesse und keine Zeit. Ein Schreibvorgang in die Datei macht ihn damit nicht ungueltig.
    /// </summary>
    /// <param name="itemId">Kennung des Medieneintrags.</param>
    /// <param name="position">Position der Spur.</param>
    /// <param name="signature">Die Signatur aus <see cref="SignatureOf"/>.</param>
    /// <returns>Der Schluessel, oder null.</returns>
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
    /// F-M1021: liest eine Spur. Zuerst der genaue Schluessel (Groesse und Zeit passen), danach der
    /// inhaltliche — der greift, wenn die Datei nur angefasst oder umgetaggt wurde.
    /// </summary>
    /// <param name="store">Der gemeinsame Speicher.</param>
    /// <param name="itemId">Kennung des Medieneintrags.</param>
    /// <param name="mediaPath">Pfad des Behaelters.</param>
    /// <param name="position">Position der Spur.</param>
    /// <param name="signature">Signatur der Spur, oder null.</param>
    /// <param name="text">Der gefundene Text.</param>
    /// <returns>True, wenn ein brauchbarer Eintrag antwortet.</returns>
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
            // Ein Eintrag, der sich nicht mehr auspacken lässt, ist kein Treffer: er wird entfernt, nicht
            // repariert (F-M787). Der nächste Lauf entpackt die Spur neu.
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
    /// F-M1021: legt eine Spur ab — unter dem genauen Schluessel UND unter dem inhaltlichen. Der
    /// inhaltliche ueberlebt ein spaeteres Umtaggen der Datei.
    /// </summary>
    /// <param name="store">Der gemeinsame Speicher.</param>
    /// <param name="itemId">Kennung des Medieneintrags.</param>
    /// <param name="mediaPath">Pfad des Behaelters.</param>
    /// <param name="position">Position der Spur.</param>
    /// <param name="signature">Signatur der Spur, oder null.</param>
    /// <param name="text">Der Untertiteltext.</param>
    /// <returns>True, wenn geschrieben wurde.</returns>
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
