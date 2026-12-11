// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (c) 2026 Sub Scribe contributors

using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// F-M968: liest eine Antwort nur bis zu einer festen Grenze. Vorher lasen zehn Stellen den ganzen
/// Rumpf mit <c>ReadAsByteArrayAsync</c> in den Speicher, ohne Deckel: eine fehlerhafte oder
/// boesartige Quelle konnte den Prozess mit einem einzigen 2-GB-Rumpf umbringen (der Container hat
/// 2 GB). Gelesen wird in Stuecken; sobald die Summe die Grenze ueberschreitet, endet der Lesevorgang.
/// </summary>
public static class BodyLimit
{
    /// <summary>Ein einzelner Untertitel: 8 MB ist reichlich (die groesste gemessene Datei lag unter 1 MB).</summary>
    public const long SingleSubtitle = 8L * 1024 * 1024;

    /// <summary>Ein Staffel- oder Pack-Archiv: 200 MB.</summary>
    public const long Pack = 200L * 1024 * 1024;

    /// <summary>Eine JSON- oder HTML-Antwort: 8 MB.</summary>
    public const long Text = 8L * 1024 * 1024;

    /// <summary>Zwischenspeicher fuer einen Wiederholungsversuch (eigener Rumpf, nicht fremd): 200 MB.</summary>
    public const long RetryBody = 200L * 1024 * 1024;

    private const int Chunk = 64 * 1024;

    /// <summary>
    /// F-M970: hoechstens zwei grosse Rumpfe gleichzeitig. Der Deckel je Aufruf verhindert die eine
    /// Bombe, nicht die Summenlast: zehn parallele 200-MB-Archive waeren wieder 2 GB. Bei einem
    /// 2-GB-Container ist die Summe die Groesse, die zaehlt.
    /// </summary>
    private static readonly SemaphoreSlim LargeSlots = new(2, 2);

    /// <summary>Bis zu dieser Grenze gilt ein Rumpf als klein und belegt keinen der zwei grossen Plaetze.</summary>
    private const long LargeThreshold = 8L * 1024 * 1024;

    /// <summary>
    /// Liest den Rumpf, oder gibt <c>null</c> zurueck, wenn er die Grenze ueberschreitet. Eine
    /// vorhandene Laengenangabe entscheidet sofort; fehlt sie, entscheidet das Lesen. Grosse Rumpfe
    /// laufen durch ein gemeinsames Tor, damit parallele Antworten den Prozess nicht gemeinsam
    /// umbringen.
    /// </summary>
    public static async Task<byte[]?> ReadAsync(HttpResponseMessage response, long max, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (max <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(max), "the limit must be positive");
        }

        if (max <= LargeThreshold)
        {
            return await ReadCoreAsync(response, max, ct).ConfigureAwait(false);
        }

        await LargeSlots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ReadCoreAsync(response, max, ct).ConfigureAwait(false);
        }
        finally
        {
            LargeSlots.Release();
        }
    }

    private static async Task<byte[]?> ReadCoreAsync(HttpResponseMessage response, long max, CancellationToken ct)
    {
        if (response.Content is null)
        {
            return Array.Empty<byte>();
        }

        long? announced = response.Content.Headers.ContentLength;
        if (announced is long length && length > max)
        {
            return null;
        }

        await using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

        // F-M970: den Puffer vorab auf die angekuendigte Groesse legen (hoechstens 8 MB), damit
        // MemoryStream nicht wiederholt verdoppelt und am Ende noch einmal voll kopiert.
        int capacity = announced is long known && known > 0
            ? (int)Math.Min(known, LargeThreshold)
            : Chunk;
        using var buffer = new MemoryStream(capacity);
        byte[] chunk = new byte[Chunk];
        long total = 0;

        while (true)
        {
            int read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            total += read;
            if (total > max)
            {
                return null;
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), ct).ConfigureAwait(false);
        }

        return buffer.ToArray();
    }

    /// <summary>Beschreibt eine Grenze fuer eine Protokollzeile.</summary>
    /// <param name="max">Die Grenze in Bytes.</param>
    /// <returns>Die Grenze als Text.</returns>
    public static string Describe(long max)
        => (max / (1024 * 1024)).ToString(CultureInfo.InvariantCulture) + " MB";
}
