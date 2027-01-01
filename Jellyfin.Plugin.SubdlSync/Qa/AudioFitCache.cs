// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or (at
// your option) any later version.
//
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.SubScribe.Qa;

/// <summary>
/// DL-19: the envelope the audio fit reads, in its OWN database — three days, 128 MB ceiling.
/// </summary>
/// <remarks>
/// Operator order 05.12.2026, word for word: "Cache the audio sync preparation for 3 days, 128mb ceiling."
/// and, after the first draft with one file per episode: "Own db for the audiofit cache."
/// <para>
/// WHY THIS EXISTS: the audio comparison decodes the episode's audio track anew for EVERY candidate —
/// measured on 05.12.2026, one audio comparison took a median of 22 s (min 14 s, max 73 s), and an
/// episode has several candidates. The decoding depends only on file and track, not on the subtitle:
/// the same envelope is computed again for the second, third, fourth candidate of the same episode.
/// With this store every episode computes it once and then not again for three days.
/// </para>
/// <para>
/// WHY A SEPARATE FILE: <c>&lt;Datenordner&gt;/audio-fit.sqlite</c>, separate from the state store
/// (<c>sub-scribe.sqlite</c>). The envelopes are consumables — they may be discarded without consequences for
/// verdicts, blocks and counters, and they should neither bloat the state store
/// nor slow down its backup. A reset of the state does not touch this file.
/// </para>
/// <para>
/// WHAT IS STORED: the envelope itself (one value per 20 ms window, 16 kHz, speech band) as
/// small little-endian floats — around 144 KB per hour of material. The key is the
/// content of the file, not its name: path, size, modification time and track. A replaced episode
/// (same name, different content) therefore no longer finds its old entry.
/// </para>
/// <para>
/// THE STORE IS A CONVENIENCE, NOT A TRUTH: every read error, every missing file and
/// every unexpected size counts as a miss, and a write error is swallowed. A
/// damaged store must never hold up the fetch.
/// </para>
/// </remarks>
public static class AudioFitCache
{
    private static Microsoft.Extensions.Logging.ILogger? _log;

    /// <summary>
    /// LG-09: attaches the log. Every read, write and delete access of the audio store
    /// gets a line — but only at Debug, because a run reads the envelope once per file.
    /// </summary>
    /// <param name="logger">The plugin's log.</param>
    public static void Attach(Microsoft.Extensions.Logging.ILogger? logger) => _log = logger;

    private static void Note(string template, params object?[] args)
        => Pipeline.LogUtil.Detail(_log, "[Sub Scribe-AudioFit] " + template, args);

    /// <summary>Identifier in the header of every envelope; a change to the computation raises it.</summary>
    private const string Magic = "SSAF0001";

    /// <summary>
    /// Identifier of the zipped form (operator order 06.12.2026: "Zip the envelope"). The content is
    /// the same header as in <see cref="Magic"/>, only stored packed; old entries stay readable.
    /// </summary>
    private const string MagicGzip = "SSAF0002";

    /// <summary>Length of the header: 8 byte identifier, 4 byte count.</summary>
    private const int HeaderBytes = 12;

    private static readonly object Sync = new();

    /// <summary>
    /// The path of the own database, or <c>null</c> when the plugin does not (yet) know a data store.
    /// </summary>
    /// <returns>Path, or <c>null</c>.</returns>
    public static string? DatabasePath
    {
        get
        {
            try
            {
                string? data = Plugin.Instance?.DataFolderPath;
                return string.IsNullOrWhiteSpace(data) ? null : Path.Combine(data, "audio-fit.sqlite");
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Validity in days (operator specification 05.12.2026: "3 days"). Comes from the configuration;
    /// if it is missing, the default of 3 applies.
    /// </summary>
    public static int TtlDays
    {
        get
        {
            try
            {
                return Math.Clamp(Plugin.Instance?.Configuration?.QaDownloadAudioFitCacheDays ?? 3, 1, 365);
            }
            catch (Exception)
            {
                return 3;
            }
        }
    }

    /// <summary>
    /// Upper limit of the store in bytes (operator specification 05.12.2026: "128mb ceiling"). Comes from the
    /// configuration; if it is missing, 128 MB apply.
    /// </summary>
    public static long MaxBytes
    {
        get
        {
            try
            {
                return Math.Clamp(Plugin.Instance?.Configuration?.QaDownloadAudioFitCacheMb ?? 128, 8, 4096) * 1024L * 1024L;
            }
            catch (Exception)
            {
                return 128L * 1024 * 1024;
            }
        }
    }

    /// <summary>
    /// Key of an entry: path, size, modification time and track. The name alone is not enough —
    /// a newly loaded episode carries the same name and a different envelope.
    /// </summary>
    /// <param name="mediaPath">The media file.</param>
    /// <param name="audioMap">The track that was read, e.g. <c>0:a:0</c>.</param>
    /// <returns>The key.</returns>
    public static string Key(string mediaPath, string audioMap)
    {
        var info = new FileInfo(mediaPath);
        string roh = string.Join(
            "|",
            info.FullName ?? mediaPath,
            info.Exists ? info.Length.ToString(CultureInfo.InvariantCulture) : "0",
            info.Exists ? info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) : "0",
            audioMap,
            Magic);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(roh));
        return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    /// <summary>
    /// Reads the envelope of a file, provided it lies within the validity period.
    /// </summary>
    /// <param name="mediaPath">The media file.</param>
    /// <param name="audioMap">The track that was read.</param>
    /// <param name="levels">The envelope, one value per 20 ms window.</param>
    /// <returns>True when a valid entry was read.</returns>
    public static bool TryRead(string mediaPath, string audioMap, out double[] levels)
    {
        levels = [];
        string? db = DatabasePath;
        if (db is null || !File.Exists(db))
        {
            return false;
        }

        try
        {
            string key = Key(mediaPath, audioMap);
            using var cn = Open(db);
            using var cmd = cn.CreateCommand();
            cmd.CommandText = "select written_utc, levels from audio_fit where key = $key";
            cmd.Parameters.AddWithValue("$key", key);
            using SqliteDataReader leser = cmd.ExecuteReader();
            if (!leser.Read())
            {
                Note("read miss \"{Key}\" — no entry (LG-09)", key);
                return false;
            }

            long writtenCounts = leser.GetInt64(0);
            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - writtenCounts > TimeSpan.FromDays(TtlDays).TotalSeconds)
            {
                return false;
            }

            byte[] blob = (byte[])leser.GetValue(1);
            leser.Close();

            // DL-19: the zipped form carries its identifier only after unpacking — packed it is
            // the GZip header data. Everything else counts as a miss; old entries of form 0001
            // are read unchanged.
            blob = Entpacken(blob);
            if (blob.Length < HeaderBytes
                || !blob.AsSpan(0, 8).SequenceEqual(Encoding.ASCII.GetBytes(Magic)))
            {
                return false;
            }

            int count = BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(8, 4));
            if (count <= 0 || blob.Length != HeaderBytes + (count * 4))
            {
                return false;
            }

            Note("read hit \"{Key}\" — {Count} value(s), written {Age:0.0} d ago (LG-09)",
                key, count, (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - writtenCounts) / 86400.0);
            var readCounts = new double[count];
            for (int i = 0; i < count; i++)
            {
                readCounts[i] = BinaryPrimitives.ReadSingleLittleEndian(blob.AsSpan(HeaderBytes + (i * 4), 4));
            }

            levels = readCounts;
            return true;
        }
        catch (Exception)
        {
            // A store that holds up the fetch is no store.
            return false;
        }
    }

    /// <summary>
    /// Stores the envelope and then cleans up (older than the validity, then the oldest
    /// entries down below the upper limit).
    /// </summary>
    /// <param name="mediaPath">The media file.</param>
    /// <param name="audioMap">The track that was read.</param>
    /// <param name="levels">The envelope.</param>
    /// <returns>True when the entry was written.</returns>
    public static bool Store(string mediaPath, string audioMap, double[] levels)
    {
        if (levels.Length == 0)
        {
            return false;
        }

        string? db = DatabasePath;
        if (db is null)
        {
            return false;
        }

        try
        {
            byte[] roh = new byte[HeaderBytes + (levels.Length * 4)];
            Encoding.ASCII.GetBytes(Magic).CopyTo(roh, 0);
            BinaryPrimitives.WriteInt32LittleEndian(roh.AsSpan(8, 4), levels.Length);
            for (int i = 0; i < levels.Length; i++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(roh.AsSpan(HeaderBytes + (i * 4), 4), (float)levels[i]);
            }

            // DL-19 ("zip the envelope"): the packed form is stored, and the
            // packed size is what is measured — the upper limit is meant to bound the space on disk, not the
            // size before packing.
            byte[] blob = Packen(roh);

            string key = Key(mediaPath, audioMap);
            using var cn = Open(db);
            using var cmd = cn.CreateCommand();
            cmd.CommandText =
                "insert into audio_fit (key, written_utc, bytes, levels) values ($key, $time, $bytes, $levels) "
                + "on conflict(key) do update set written_utc = $time, bytes = $bytes, levels = $levels";
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$bytes", blob.Length);
            cmd.Parameters.AddWithValue("$levels", blob);
            cmd.ExecuteNonQuery();

            Prune(cn);
            Note("write \"{Key}\" — {Count} value(s), {Bytes} B packed (LG-09)", key, levels.Length, blob.Length);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Cleans up the store: everything older than the validity, then the oldest entries until the
    /// sum lies below the upper limit. Called along with writing.
    /// </summary>
    /// <param name="cn">The open connection.</param>
    /// <returns>Number of entries deleted.</returns>
    internal static int Prune(SqliteConnection cn)
    {
        lock (Sync)
        {
            int removed = 0;
            try
            {
                long boundaryValue = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (long)TimeSpan.FromDays(TtlDays).TotalSeconds;
                using (var previous = cn.CreateCommand())
                {
                    previous.CommandText = "delete from audio_fit where written_utc < $boundary";
                    previous.Parameters.AddWithValue("$boundary", boundaryValue);
                    removed += previous.ExecuteNonQuery();
                }

                long runningSum;
                using (var total = cn.CreateCommand())
                {
                    total.CommandText = "select coalesce(sum(bytes), 0) from audio_fit";
                    runningSum = Convert.ToInt64(total.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
                }

                long limitBytes = MaxBytes;
                while (runningSum > limitBytes)
                {
                    long way;
                    string key;
                    using (var aeltester = cn.CreateCommand())
                    {
                        aeltester.CommandText = "select key, bytes from audio_fit order by written_utc asc limit 1";
                        using SqliteDataReader leser = aeltester.ExecuteReader();
                        if (!leser.Read())
                        {
                            break;
                        }

                        key = leser.GetString(0);
                        way = leser.GetInt64(1);
                        leser.Close();
                    }

                    using var deleteCommand = cn.CreateCommand();
                    deleteCommand.CommandText = "delete from audio_fit where key = $key";
                    deleteCommand.Parameters.AddWithValue("$key", key);
                    removed += deleteCommand.ExecuteNonQuery();
                    runningSum -= way;
                }
            }
            catch (Exception)
            {
                // A cleanup that fails is not a failure of the fetch.
            }

            return removed;
        }
    }

    /// <summary>
    /// DL-19: packs an envelope with GZip. On an error the raw form goes out — an
    /// unpacked row is better than none.
    /// </summary>
    /// <param name="roh">The envelope with header.</param>
    /// <returns>The form to be stored.</returns>
    private static byte[] Packen(byte[] roh)
    {
        try
        {
            using var target = new MemoryStream();
            using (var zip = new System.IO.Compression.GZipStream(target, System.IO.Compression.CompressionMode.Compress, leaveOpen: true))
            {
                zip.Write(roh, 0, roh.Length);
            }

            return target.ToArray();
        }
        catch (Exception)
        {
            return roh;
        }
    }

    /// <summary>
    /// DL-19: unpacks a stored row if it is packed, and leaves everything else as
    /// it is. An unreadable row counts as a miss.
    /// </summary>
    /// <param name="blob">The stored form.</param>
    /// <returns>The envelope with header, or an empty sequence.</returns>
    private static byte[] Entpacken(byte[] blob)
    {
        if (blob.Length >= 8 && blob.AsSpan(0, 8).SequenceEqual(Encoding.ASCII.GetBytes(Magic)))
        {
            return blob;
        }

        try
        {
            using var source = new MemoryStream(blob);
            using var zip = new System.IO.Compression.GZipStream(source, System.IO.Compression.CompressionMode.Decompress);
            using var target = new MemoryStream();
            zip.CopyTo(target);
            return target.ToArray();
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>
    /// DL-19 (operator order 06.12.2026: "Also put cleanup for all caches into the db refresh.
    /// Audio cache into the db refresh"): cleans up the store without anything having to be written.
    /// <para>
    /// Until now the cleanup ran ONLY along with writing — a store that had seen nothing new
    /// for a long time therefore kept its old entries indefinitely. The database refresh now calls this
    /// in addition; it runs even when no fetch takes place.
    /// </para>
    /// </summary>
    /// <param name="dataFolder">The plugin's data folder.</param>
    /// <returns>Number of removed entries; 0 when there was nothing to do.</returns>
    public static int PruneFile(string? dataFolder)
    {
        if (string.IsNullOrWhiteSpace(dataFolder))
        {
            return 0;
        }

        string db = Path.Combine(dataFolder, "audio-fit.sqlite");
        if (!File.Exists(db))
        {
            return 0;
        }

        try
        {
            using var cn = Open(db);
            return Prune(cn);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>
    /// LG-03 (operator order 12.12.2026: "Close the gaps"): deletes the measurement store entirely.
    /// <para>
    /// The database refresh prunes only EXPIRED rows (<see cref="PruneFile"/>); a "reset all"
    /// left the file standing until now, although it means "forget everything" — up to 128 MB of measurements
    /// on files that no longer exist in the store. The file goes with its WAL pages, because a
    /// leftover <c>-wal</c> would otherwise be applied to the next file.
    /// </para>
    /// </summary>
    /// <param name="dataFolder">The plugin's data folder.</param>
    /// <returns>True when a file was removed.</returns>
    public static bool Clear(string? dataFolder)
    {
        if (string.IsNullOrWhiteSpace(dataFolder))
        {
            return false;
        }

        string db = Path.Combine(dataFolder, "audio-fit.sqlite");
        bool way = false;
        foreach (string path in new[] { db, db + "-wal", db + "-shm" })
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                    Note("delete \"{File}\" — reset cleared the store (LG-09)", Path.GetFileName(path));
                    way = true;
                }
            }
            catch (Exception)
            {
                // A locked file is no reason to lose the reset.
            }
        }

        return way;
    }

    /// <summary>
    /// Opens the own database and ensures the schema.
    /// </summary>
    /// <param name="path">Path of the database.</param>
    /// <returns>The open connection.</returns>
    private static SqliteConnection Open(string path)
    {
        var bauer = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate };
        var cn = new SqliteConnection(bauer.ConnectionString);
        cn.Open();
        using var einstellen = cn.CreateCommand();
        einstellen.CommandText =
            "pragma journal_mode=WAL; pragma busy_timeout=5000; pragma synchronous=NORMAL; "
            + "create table if not exists audio_fit ("
            + "key text primary key, written_utc integer not null, bytes integer not null, levels blob not null); "
            + "create index if not exists ix_audio_fit_written on audio_fit (written_utc);";
        einstellen.ExecuteNonQuery();
        return cn;
    }
}
