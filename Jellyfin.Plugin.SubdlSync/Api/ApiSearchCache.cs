// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it under
// the terms of the GNU General Public License as published by the Free Software
// Foundation, either version 3 of the License, or (at your option) any later
// version.
//
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Pipeline;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// TM-20: ONE store for all responses of the foreign interfaces — TMDb, SubDL, OpenSubtitles
/// and subsource.net. It replaces the former TMDb store and the run-bound memory of the
/// source: one file, one table, one deadline PER ROW.
/// <para>
/// WHY PER ROW. One deadline per kind was the mistake: an id never changes (365 days), a
/// search page with subtitles changes hourly. Both lived in the same table, so the
/// shorter deadline had to apply to everything — or the longer one hid new entries. With <c>TtlSeconds</c>
/// on the row every entry carries its own retention time, and the table stays one.
/// </para>
/// <para>
/// WHAT DOES NOT BELONG IN HERE. Files (ZIP, SRT) live in the archive cache, not here. And a download is
/// never stored: it is a file, not a response. The handler decides that by the address.
/// </para>
/// <para>
/// THE CAP IS THE FILE. 128 MB across all rows; everything expired is cleared first, then the
/// oldest rows, until it fits again. <c>Compact</c> returns the space to the file system,
/// because SQLite does not shrink on delete.
/// </para>
/// </summary>
public static class ApiSearchCache
{
    /// <summary>Name of the cache file inside the plugin's data folder.</summary>
    public const string FileName = "api-search-cache.sqlite";

    /// <summary>Prefix of every log line, so one search finds them all.</summary>
    public const string LogPrefix = "[Sub Scribe-API-Cache] ";

    /// <summary>Ceiling over all stored answers — the operator's number (128 MB).</summary>
    public const long CeilingBytes = 128L * 1024 * 1024;

    /// <summary>How many facts the memory mirror keeps at most.</summary>
    public const int MemoryMirrorCap = 5000;

    /// <summary>Largest body worth storing; anything above is a download in disguise.</summary>
    public const int MaxBodyBytes = 512 * 1024;

    /// <summary>A fact TMDb stated itself: asked by number, answered by number.</summary>
    public static readonly TimeSpan StatedIdLifetime = TimeSpan.FromDays(365);

    /// <summary>A fact the plugin guessed from a title and a year.</summary>
    public static readonly TimeSpan GuessedIdLifetime = TimeSpan.FromDays(30);

    /// <summary>Any other fact.</summary>
    public static readonly TimeSpan FactLifetime = TimeSpan.FromDays(180);

    /// <summary>A question that found nothing — new entries appear over time.</summary>
    public static readonly TimeSpan MissLifetime = TimeSpan.FromMinutes(30);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, (string Value, DateTime Written, TimeSpan Ttl)> Mirror =
        new(StringComparer.Ordinal);

    private static readonly TimeSpan[] FactLifetimes =
    {
        StatedIdLifetime, GuessedIdLifetime, FactLifetime, MissLifetime,
    };

    private static SqliteConnection? _db;
    private static string? _path;
    private static ILogger? _log;
    private static LogLevelMode _mode = LogLevelMode.Debug;
    private static long _servedFromShelf;
    private static long _networkRequests;
    private static long _heldBytes;
    private static long _writes;
    private static readonly Dictionary<string, (long Hits, long Misses, long Writes)> RunCounts =
        new(StringComparer.Ordinal);

    /// <summary>Gets a value indicating whether the shelf is attached and usable.</summary>
    public static bool Enabled
    {
        get
        {
            lock (Gate)
            {
                return _db is not null;
            }
        }
    }

    /// <summary>Gets how many answers came from the shelf instead of the network.</summary>
    public static long ServedFromShelf => System.Threading.Interlocked.Read(ref _servedFromShelf);

    /// <summary>Gets how many requests really went out.</summary>
    public static long NetworkRequests => System.Threading.Interlocked.Read(ref _networkRequests);

    /// <summary>Gets the file the shelf lives in, or null when it is off.</summary>
    public static string? FilePath => _path;

    /// <summary>Counts a request that really left the plugin.</summary>
    public static void NoteNetworkRequest() => System.Threading.Interlocked.Increment(ref _networkRequests);

    /// <summary>
    /// Opens the shelf. A missing data folder or a broken file turns it off; the plugin then asks
    /// directly and nothing else changes.
    /// </summary>
    /// <param name="dataFolder">The plugin's data folder.</param>
    /// <param name="logger">Target logger.</param>
    /// <param name="mode">Effective plugin log mode.</param>
    public static void Attach(string? dataFolder, ILogger? logger, LogLevelMode mode = LogLevelMode.Debug)
    {
        lock (Gate)
        {
            _log = logger;
            _mode = mode;

            if (string.IsNullOrWhiteSpace(dataFolder))
            {
                Log("off — no data folder, nothing is stored or read (TM-20)");
                return;
            }

            try
            {
                Directory.CreateDirectory(dataFolder);
                _path = Path.Combine(dataFolder, FileName);
                _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path }.ToString());
                _db.Open();
                Exec("PRAGMA journal_mode=WAL;");
                Exec("PRAGMA synchronous=NORMAL;");
                Exec("CREATE TABLE IF NOT EXISTS answer ("
                    + "Scope TEXT NOT NULL, Key TEXT NOT NULL, Body TEXT NOT NULL DEFAULT '', "
                    + "Bytes INTEGER NOT NULL DEFAULT 0, Hits INTEGER NOT NULL DEFAULT 0, "
                    + "Written TEXT NOT NULL DEFAULT '', TtlSeconds INTEGER NOT NULL DEFAULT 0, "
                    + "PRIMARY KEY (Scope, Key));");
                Exec("CREATE INDEX IF NOT EXISTS answer_written ON answer (Written);");
                Log("configured — file {File}, ceiling {Mb} MB, TTL per row (TM-20)",
                    FileName, CeilingBytes / (1024L * 1024L));
                TrimLocked("start");
                _heldBytes = TotalBytesLocked();
            }
            catch (Exception ex)
            {
                _db = null;
                _path = null;
                _log?.LogWarning("{Prefix}could not open the cache file: {Type}: {Msg} — the plugin asks directly (TM-20)",
                    LogPrefix, ex.GetType().Name, ex.Message);
            }
        }
    }

    /// <summary>
    /// Reads an answer — memory first, then the file. An expired row is removed and answers
    /// <c>false</c>, so the caller asks again.
    /// </summary>
    /// <param name="scope">Which source and which kind of question.</param>
    /// <param name="key">The question.</param>
    /// <param name="body">The stored answer.</param>
    /// <returns>True when a fresh answer exists.</returns>
    public static bool TryGet(string scope, string key, out string? body)
    {
        body = null;
        string mirrorKey = scope + "|" + key;
        lock (Gate)
        {
            if (_db == null)
            {
                return false;
            }

            if (Mirror.TryGetValue(mirrorKey, out var rememberedValue))
            {
                if (IsFresh(rememberedValue.Written, rememberedValue.Ttl))
                {
                    _servedFromShelf++;
                    Count(scope, hit: true);
                    body = rememberedValue.Value.Length == 0 ? null : rememberedValue.Value;
                    Trace("hit {Scope} {Key} — {Age:0.0} min old, {Bytes} B",
                        scope, Short(key), (DateTime.UtcNow - rememberedValue.Written).TotalMinutes, rememberedValue.Value.Length);
                    return true;
                }

                Mirror.Remove(mirrorKey);
            }

            try
            {
                using var cmd = _db.CreateCommand();
                cmd.CommandText = "SELECT Body, Written, TtlSeconds FROM answer WHERE Scope = $s AND Key = $k;";
                cmd.Parameters.AddWithValue("$s", scope);
                cmd.Parameters.AddWithValue("$k", key);
                using var reader = cmd.ExecuteReader();
                if (!reader.Read())
                {
                    Count(scope, hit: false);
                    Trace("miss {Scope} {Key} — nothing stored", scope, Short(key));
                    return false;
                }

                string stored = reader.GetString(0);
                DateTime written = ParseTime(reader.GetString(1));
                TimeSpan ttl = TimeSpan.FromSeconds(reader.GetInt64(2));
                if (!IsFresh(written, ttl))
                {
                    reader.Close();
                    Delete(scope, key);
                    Count(scope, hit: false);
                    Trace("miss {Scope} {Key} — expired after {Age:0.0} min", scope, Short(key), (DateTime.UtcNow - written).TotalMinutes);
                    return false;
                }

                reader.Close();
                _servedFromShelf++;
                Count(scope, hit: true);
                body = stored.Length == 0 ? null : stored;
                Trace("hit {Scope} {Key} — {Age:0.0} min old, {Bytes} B",
                    scope, Short(key), (DateTime.UtcNow - written).TotalMinutes, stored.Length);
                return true;
            }
            catch (Exception ex)
            {
                _log?.LogDebug("{Prefix}read failed ({Type}) — asking directly", LogPrefix, ex.GetType().Name);
                return false;
            }
        }
    }

    /// <summary>
    /// TM-20: removes one answer from both the memory mirror and the file shelf. Used when a caller
    /// must re-ask the site even though the same question is still cached (for example the follow-up
    /// search after creating a title).
    /// </summary>
    /// <param name="scope">Which source and which kind of question.</param>
    /// <param name="key">The question.</param>
    public static void Remove(string scope, string key)
    {
        string mirrorKey = scope + "|" + key;
        lock (Gate)
        {
            Mirror.Remove(mirrorKey);
            Delete(scope, key);
            Trace("removed {Scope} {Key}", scope, Short(key));
        }
    }

    /// <summary>
    /// Stores an answer with its own lifetime. A body above the size limit is refused: that is a
    /// download, and downloads belong in the archive.
    /// </summary>
    /// <param name="scope">Which source and which kind of question.</param>
    /// <param name="key">The question.</param>
    /// <param name="body">The answer.</param>
    /// <param name="ttl">How long the answer stays fresh.</param>
    /// <param name="written">When it was learned; defaults to now.</param>
    public static void Put(string scope, string key, string? body, TimeSpan ttl, DateTime? written = null)
    {
        if (body is null || ttl <= TimeSpan.Zero)
        {
            return;
        }

        int bytes = System.Text.Encoding.UTF8.GetByteCount(body);
        if (bytes > MaxBodyBytes)
        {
            return;
        }

        lock (Gate)
        {
            if (_db == null)
            {
                return;
            }

            try
            {
                using var cmd = _db.CreateCommand();
                cmd.CommandText =
                    "INSERT INTO answer (Scope, Key, Body, Bytes, Hits, Written, TtlSeconds) "
                    + "VALUES ($s, $k, $b, $bytes, 0, $w, $ttl) "
                    + "ON CONFLICT(Scope, Key) DO UPDATE SET Body = $b, Bytes = $bytes, Written = $w, TtlSeconds = $ttl;";
                cmd.Parameters.AddWithValue("$s", scope);
                cmd.Parameters.AddWithValue("$k", key);
                cmd.Parameters.AddWithValue("$b", body);
                cmd.Parameters.AddWithValue("$bytes", bytes);
                cmd.Parameters.AddWithValue("$w", Stamp(written ?? DateTime.UtcNow));
                cmd.Parameters.AddWithValue("$ttl", (long)ttl.TotalSeconds);
                cmd.ExecuteNonQuery();
                _heldBytes += bytes;
                Count(scope, hit: null);
                Trace("stored {Scope} {Key} — {Bytes} B, {Ttl:0} min", scope, Short(key), bytes, ttl.TotalMinutes);

                // TM-20: the cap takes effect on write, not only on the next refresh. And
                // every 500 writes, expired entries are swept so that the deadline does not only
                // act on read.
                if (_heldBytes > CeilingBytes)
                {
                    TrimLocked("ceiling");
                }
                else if (++_writes % 500 == 0)
                {
                    TrimLocked("sweep");
                }
            }
            catch (Exception ex)
            {
                _log?.LogDebug("{Prefix}write failed ({Type}) — the answer is simply not kept", LogPrefix, ex.GetType().Name);
            }
        }
    }

    /// <summary>
    /// Reads a fact — the shape TMDb's identifier questions use. The lifetime comes from the kind.
    /// </summary>
    /// <param name="kind">What kind of statement it is.</param>
    /// <param name="subject">What it is about.</param>
    /// <param name="value">The value, or null for "asked and found nothing".</param>
    /// <returns>True when a fresh fact exists.</returns>
    public static bool TryGetFact(string kind, string subject, out string? value)
        => TryGet(ScopeOfFact(kind), subject, out value);

    /// <summary>
    /// Stores a fact. The lifetime is decided by <see cref="LifetimeOfFact"/>.
    /// </summary>
    /// <param name="kind">What kind of statement it is.</param>
    /// <param name="subject">What it is about.</param>
    /// <param name="value">The value, or null for "asked and found nothing".</param>
    /// <param name="written">When it was learned; defaults to now.</param>
    public static void PutFact(string kind, string subject, string? value, DateTime? written = null)
    {
        TimeSpan ttl = LifetimeOfFact(kind, value);
        Put(ScopeOfFact(kind), subject, value ?? string.Empty, ttl, written);
        lock (Gate)
        {
            if (Mirror.Count < MemoryMirrorCap)
            {
                Mirror[ScopeOfFact(kind) + "|" + subject] = (value ?? string.Empty, written ?? DateTime.UtcNow, ttl);
            }
        }
    }

    /// <summary>How long a fact of this kind may live.</summary>
    /// <param name="kind">The kind.</param>
    /// <param name="value">The value; empty means "found nothing".</param>
    /// <returns>The lifetime.</returns>
    public static TimeSpan LifetimeOfFact(string kind, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return MissLifetime;
        }

        return kind switch
        {
            Kinds.IdentifierStated => StatedIdLifetime,
            Kinds.IdentifierGuessed => GuessedIdLifetime,
            _ => FactLifetime,
        };
    }

    /// <summary>Maps a resolver question key onto the kind of fact it asks for.</summary>
    /// <param name="questionKey">The question key.</param>
    /// <returns>The kind.</returns>
    public static string KindOfQuestion(string questionKey)
    {
        if (string.IsNullOrEmpty(questionKey))
        {
            return Kinds.IdentifierGuessed;
        }

        bool guessed = questionKey.StartsWith("multi:", StringComparison.Ordinal)
            || questionKey.StartsWith("q:", StringComparison.Ordinal)
            || questionKey.StartsWith("showByEp:", StringComparison.Ordinal);
        return guessed ? Kinds.IdentifierGuessed : Kinds.IdentifierStated;
    }

    /// <summary>Counts a legacy table that was retired; kept for the refresh report.</summary>
    public static void NoteRetiredTable()
    {
    }

    /// <summary>Deletes every expired row and then the oldest until the ceiling holds.</summary>
    /// <returns>How many rows were removed.</returns>
    public static int Trim()
    {
        lock (Gate)
        {
            return TrimLocked("trim");
        }
    }

    /// <summary>Gives the space back to the file system — SQLite does not shrink on delete.</summary>
    /// <returns>File size before and after.</returns>
    public static (long Before, long After) Compact()
    {
        lock (Gate)
        {
            if (_db == null || _path == null)
            {
                return (0, 0);
            }

            long before = SafeLength(_path, includeJournal: true);
            try
            {
                Exec("PRAGMA wal_checkpoint(TRUNCATE);");
                Exec("VACUUM;");
            }
            catch (Exception ex)
            {
                _log?.LogDebug("{Prefix}VACUUM failed ({Type})", LogPrefix, ex.GetType().Name);
            }

            long after = SafeLength(_path, includeJournal: true);
            if (before != after)
            {
                Log("compacted — {Before} MB -> {After} MB (TM-20)", before / (1024L * 1024L), after / (1024L * 1024L));
            }

            return (before, after);
        }
    }

    /// <summary>Deletes every row — the reset scope of the plugin.</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            Mirror.Clear();
            if (_db == null)
            {
                return;
            }

            try
            {
                Exec("DELETE FROM answer;");
                Exec("VACUUM;");

                // SR-34: after the rework the new content sits in the WAL file, and that keeps its
                // size — measured on 12.12.2026: 1,392 rows deleted, the diagnostics still reported
                // 5,058,304 B (`includeJournal: true`). The table was empty, the space on
                // disk was not. checkpoint(TRUNCATE) cuts the WAL back to 0.
                Exec("PRAGMA wal_checkpoint(TRUNCATE);");
                _heldBytes = 0;
                Log("cleared — every answer removed (TM-20)");
            }
            catch (Exception ex)
            {
                _log?.LogWarning("{Prefix}clear failed: {Type}: {Msg}", LogPrefix, ex.GetType().Name, ex.Message);
            }
        }
    }

    /// <summary>Rows, bytes and ceilings, for the diagnostics endpoint.</summary>
    /// <returns>The state.</returns>
    public static ApiSearchCacheStats Stats()
    {
        var stats = new ApiSearchCacheStats
        {
            Enabled = Enabled,
            CeilingBytes = CeilingBytes,
        };

        lock (Gate)
        {
            if (_db == null)
            {
                return stats;
            }

            try
            {
                using (var cmd = _db.CreateCommand())
                {
                    cmd.CommandText = "SELECT Scope, COUNT(*), COALESCE(SUM(Bytes), 0) FROM answer GROUP BY Scope;";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        string scope = reader.GetString(0);
                        long rows = reader.GetInt64(1);
                        long bytes = reader.GetInt64(2);
                        stats.ByScope[scope] = (rows, bytes);
                        if (scope.StartsWith("fact:", StringComparison.Ordinal))
                        {
                            stats.FactRows += rows;
                            stats.FactBytes += bytes;
                        }
                        else
                        {
                            stats.BodyRows += rows;
                            stats.BodyBytes += bytes;
                        }
                    }
                }

                stats.FileBytes = _path is null ? 0 : SafeLength(_path, includeJournal: true);
            }
            catch (Exception ex)
            {
                _log?.LogDebug("{Prefix}stats failed ({Type})", LogPrefix, ex.GetType().Name);
            }
        }

        return stats;
    }


    /// <summary>
    /// TM-21: the summary row of a run — hits, misses and writes per area. It
    /// resets the counters so that the next run gets its own row.
    /// </summary>
    /// <param name="logger">Target logger.</param>
    public static void WriteRunSummary(ILogger? logger)
    {
        if (logger is null)
        {
            return;
        }

        // SR-37: the standing of the store, by area — as a Debug line, so the question "how big
        // is the cache, and what sits in it" is answered by every run without a special run.
        LogHeldByScope(logger);

        string text;
        lock (Gate)
        {
            if (RunCounts.Count == 0)
            {
                return;
            }

            text = string.Join(
                ", ",
                RunCounts
                    .OrderByDescending(e => e.Value.Hits)
                    .Select(e => e.Key + " " + e.Value.Hits + "/" + e.Value.Misses + "/" + e.Value.Writes));
            RunCounts.Clear();
        }

        var stand = Stats();
        logger.LogInformation(
            LogPrefix + "run — hit/miss/write per scope: {Scopes}; held {Rows} row(s), {Mb} MB (TM-21)",
            text,
            stand.FactRows + stand.BodyRows,
            stand.FileBytes / (1024L * 1024L));
    }

    /// <summary>
    /// SR-37: rows and bytes per area, largest first, at Debug. Answers "how big is the cache and
    /// what does it hold" at every run — the page shelf (SR-34) is the newest occupant, so its
    /// share has to be visible without a hand-built query.
    /// </summary>
    /// <param name="logger">Target logger.</param>
    private static void LogHeldByScope(ILogger? logger)
    {
        if (logger is null)
        {
            return;
        }

        var stand = Stats();
        if (stand.ByScope.Count == 0)
        {
            LogUtil.Detail(logger, LogPrefix + "held by scope: nothing stored (SR-37)");
            return;
        }

        var geordnet = stand.ByScope
            .OrderByDescending(e => e.Value.Bytes)
            .ToList();

        const int Zeigen = 12;
        var parts = geordnet.Take(Zeigen)
            .Select(e => e.Key + " " + e.Value.Rows.ToString(CultureInfo.InvariantCulture) + " row(s) "
                         + (e.Value.Bytes / 1024).ToString(CultureInfo.InvariantCulture) + " KB");
        string text = string.Join(" | ", parts);
        if (geordnet.Count > Zeigen)
        {
            long rest = geordnet.Skip(Zeigen).Sum(e => e.Value.Bytes);
            int remainingRows = geordnet.Skip(Zeigen).Sum(e => (int)e.Value.Rows);
            text += " | +" + (geordnet.Count - Zeigen).ToString(CultureInfo.InvariantCulture) + " more scope(s) "
                    + remainingRows.ToString(CultureInfo.InvariantCulture) + " row(s) "
                    + (rest / 1024).ToString(CultureInfo.InvariantCulture) + " KB";
        }

        LogUtil.Detail(
            logger,
            LogPrefix + "held by scope: {Scopes}; sum {Rows} row(s) {Kb} KB, file {FileMb} MB, ceiling {CeilingMb} MB (SR-37)",
            text,
            stand.FactRows + stand.BodyRows,
            (stand.FactBytes + stand.BodyBytes) / 1024,
            stand.FileBytes / (1024L * 1024L),
            stand.CeilingBytes / (1024L * 1024L));
    }

    /// <summary>Counts one lookup outcome; <paramref name="hit"/> null means a write.</summary>
    private static void Count(string scope, bool? hit)
    {
        RunCounts.TryGetValue(scope, out var stand);
        RunCounts[scope] = hit switch
        {
            true => (stand.Hits + 1, stand.Misses, stand.Writes),
            false => (stand.Hits, stand.Misses + 1, stand.Writes),
            null => (stand.Hits, stand.Misses, stand.Writes + 1),
        };
    }

    /// <summary>Shortens a key for a log line; the whole key would be a paragraph.</summary>
    private static string Short(string key)
        => key.Length <= 96 ? key : key[..93] + "...";

    /// <summary>Writes a per-call line, but only when the plugin runs at Debug (TM-21).</summary>
    private static void Trace(string template, params object[] args)
    {
        if (_log is null || _mode != LogLevelMode.Debug)
        {
            return;
        }

        _log.LogDebug(LogPrefix + template, args);
    }

    /// <summary>The kinds of fact the resolver asks for.</summary>
    public static class Kinds
    {
        /// <summary>An identifier TMDb stated itself.</summary>
        public const string IdentifierStated = "id-stated";

        /// <summary>An identifier the plugin guessed.</summary>
        public const string IdentifierGuessed = "id-guessed";

        /// <summary>Anything else (runtime, year, counts).</summary>
        public const string Details = "details";
    }

    private static string ScopeOfFact(string kind) => "fact:" + kind;

    private static int TrimLocked(string reason)
    {
        if (_db == null)
        {
            return 0;
        }

        int removed = 0;
        try
        {
            DateTime now = DateTime.UtcNow;
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = "SELECT Scope, Key, Written, TtlSeconds FROM answer;";
                var expired = new List<(string Scope, string Key)>();
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        DateTime written = ParseTime(reader.GetString(2));
                        if (!IsFresh(written, TimeSpan.FromSeconds(reader.GetInt64(3))))
                        {
                            expired.Add((reader.GetString(0), reader.GetString(1)));
                        }
                    }
                }

                foreach (var (scope, key) in expired)
                {
                    Delete(scope, key);
                    removed++;
                }
            }

            // Then the oldest rows, until the cap holds.
            long total = TotalBytesLocked();
            while (total > CeilingBytes)
            {
                using var oldest = _db.CreateCommand();
                oldest.CommandText = "SELECT Scope, Key, Bytes FROM answer ORDER BY Written ASC LIMIT 1;";
                using var reader = oldest.ExecuteReader();
                if (!reader.Read())
                {
                    break;
                }

                string scope = reader.GetString(0);
                string key = reader.GetString(1);
                long bytes = reader.GetInt64(2);
                reader.Close();
                Delete(scope, key);
                total -= bytes;
                removed++;
            }

            _heldBytes = total;
            if (removed > 0)
            {
                Log("trim ({Reason}) — {Count} row(s) removed, {Total} MB held (TM-20)",
                    reason, removed, total / (1024L * 1024L));
            }
        }
        catch (Exception ex)
        {
            _log?.LogDebug("{Prefix}trim failed ({Type})", LogPrefix, ex.GetType().Name);
        }

        return removed;
    }

    private static long TotalBytesLocked()
    {
        using var cmd = _db!.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(SUM(Bytes), 0) FROM answer;";
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
    }

    private static void Delete(string scope, string key)
    {
        try
        {
            using var cmd = _db!.CreateCommand();
            cmd.CommandText = "DELETE FROM answer WHERE Scope = $s AND Key = $k;";
            cmd.Parameters.AddWithValue("$s", scope);
            cmd.Parameters.AddWithValue("$k", key);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            _log?.LogDebug("{Prefix}delete failed ({Type})", LogPrefix, ex.GetType().Name);
        }
    }

    private static bool IsFresh(DateTime written, TimeSpan ttl)
    {
        if (ttl <= TimeSpan.Zero)
        {
            return false;
        }

        return DateTime.UtcNow - written <= ttl;
    }

    private static string Stamp(DateTime utc) => utc.ToString("o", CultureInfo.InvariantCulture);

    private static DateTime ParseTime(string? text)
        => DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsed)
            ? parsed.ToUniversalTime()
            : DateTime.MinValue;

    private static long SafeLength(string path, bool includeJournal = false)
    {
        try
        {
            long main = File.Exists(path) ? new FileInfo(path).Length : 0;
            if (!includeJournal)
            {
                return main;
            }

            string wal = path + "-wal";
            return main + (File.Exists(wal) ? new FileInfo(wal).Length : 0);
        }
        catch
        {
            return 0;
        }
    }

    private static void Exec(string sql)
    {
        using var cmd = _db!.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void Log(string template, params object[] args)
    {
        if (_log is null)
        {
            return;
        }

        _log.LogInformation(LogPrefix + template, args);
    }
}

/// <summary>State of the answer shelf, as the diagnostics endpoint reports it.</summary>
public sealed class ApiSearchCacheStats
{
    /// <summary>True when the shelf is attached.</summary>
    public bool Enabled { get; set; }

    /// <summary>Rows and bytes per scope.</summary>
    public Dictionary<string, (long Rows, long Bytes)> ByScope { get; } = new(StringComparer.Ordinal);

    /// <summary>Rows over all facts.</summary>
    public long FactRows { get; set; }

    /// <summary>Bytes over all facts.</summary>
    public long FactBytes { get; set; }

    /// <summary>Rows of raw answers.</summary>
    public long BodyRows { get; set; }

    /// <summary>Bytes of raw answers.</summary>
    public long BodyBytes { get; set; }

    /// <summary>Size of the cache file.</summary>
    public long FileBytes { get; set; }

    /// <summary>Ceiling over everything.</summary>
    public long CeilingBytes { get; set; }
}
