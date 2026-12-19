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
/// F-M968: reads a response only up to a fixed limit. Before, ten places read the whole
/// body with <c>ReadAsByteArrayAsync</c> into memory, without a cap: a faulty or
/// malicious source could kill the process with a single 2 GB body (the container has
/// 2 GB). Reading happens in chunks; as soon as the sum exceeds the limit, reading ends.
/// </summary>
public static class BodyLimit
{
    /// <summary>A single subtitle: 8 MB is plenty (the largest measured file was below 1 MB).</summary>
    public const long SingleSubtitle = 8L * 1024 * 1024;

    /// <summary>A season or pack archive: 200 MB.</summary>
    public const long Pack = 200L * 1024 * 1024;

    /// <summary>A JSON or HTML response: 8 MB.</summary>
    public const long Text = 8L * 1024 * 1024;

    /// <summary>Buffer for a retry (own body, not foreign): 200 MB.</summary>
    public const long RetryBody = 200L * 1024 * 1024;

    private const int Chunk = 64 * 1024;

    /// <summary>
    /// F-M970: at most two large bodies at the same time. The per-call cap prevents the single
    /// bomb, not the aggregate load: ten parallel 200 MB archives would be 2 GB again. With a
    /// 2 GB container the sum is the size that counts.
    /// </summary>
    private static readonly SemaphoreSlim LargeSlots = new(2, 2);

    /// <summary>Up to this limit a body counts as small and occupies none of the two large slots.</summary>
    private const long LargeThreshold = 8L * 1024 * 1024;

    /// <summary>
    /// Reads the body, or returns <c>null</c> when it exceeds the limit. An
    /// existing length indication decides immediately; if it is missing, reading decides. Large bodies
    /// pass through a shared gate, so that parallel responses do not jointly
    /// kill the process.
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

        // F-M970: size the buffer up front to the announced size (at most 8 MB), so that
        // MemoryStream does not double repeatedly and copy fully one more time at the end.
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

    /// <summary>Describes a limit for a log line.</summary>
    /// <param name="max">The limit in bytes.</param>
    /// <returns>The limit as text.</returns>
    public static string Describe(long max)
        => (max / (1024 * 1024)).ToString(CultureInfo.InvariantCulture) + " MB";
}
