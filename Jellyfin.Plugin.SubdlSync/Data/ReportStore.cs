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
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Data;

/// <summary>
/// F-M891 (operator instruction 03.12.2026, verbatim: "Yes but in its own database. Retention 65
/// days regardless of whether done or not. What was reported is marked as done."): a report job.
/// <para>
/// WHY ITS OWN FILE: until then open reports lay in <c>_pendingReports</c>, a field list of the
/// run. A stop marker, a crash or an exhausted quota took them along, and a
/// "Reset database" of the plugin would have deleted them too. A finding that was measured, however, is no
/// run intermediate value: it belongs on disk before anything is sent.
/// </para>
/// </summary>
public sealed class ReportJob
{
    /// <summary>The state "not yet reported".</summary>
    public const string StatePending = "pending";

    /// <summary>The state "the source has accepted" — done, never touched again.</summary>
    public const string StateDone = "done";

    /// <summary>The state "given up after N attempts" — stays until expiry.</summary>
    public const string StateFailed = "failed";

    /// <summary>The row in the report database.</summary>
    public long Id { get; set; }

    /// <summary>The key that prevents duplicates: source|id|member|language|finding type.</summary>
    public string DedupeKey { get; set; } = string.Empty;

    /// <summary>The source key (<c>subdl</c>, <c>tvst</c>) — as DATA, not as code (F-M687).</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>The id of the entry at the source (SubDL id resp. tvst <c>sid</c>).</summary>
    public string RemoteId { get; set; } = string.Empty;

    /// <summary>The file in the foreign container, empty for a single download (F-M679).</summary>
    public string Member { get; set; } = string.Empty;

    /// <summary>The language that was fetched for.</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>The name of the foreign entry.</summary>
    public string ReleaseName { get; set; } = string.Empty;

    /// <summary>The Jellyfin item, only for traceability.</summary>
    public string MediaItem { get; set; } = string.Empty;

    /// <summary>The measured finding in neutral language.</summary>
    public string Finding { get; set; } = string.Empty;

    /// <summary>The report category of the source (only the three defined ones).</summary>
    public string Category { get; set; } = string.Empty;

    /// <summary>The finished report text — built ONCE, so that a retry does not go out with different wording.</summary>
    public string Comment { get; set; } = string.Empty;

    /// <summary><see cref="StatePending"/>, <see cref="StateDone"/> or <see cref="StateFailed"/>.</summary>
    public string State { get; set; } = StatePending;

    /// <summary>How often it was sent.</summary>
    public int Attempts { get; set; }

    /// <summary>Creation moment (UTC).</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>Last send attempt (UTC), null when none.</summary>
    public DateTime? LastTryAt { get; set; }

    /// <summary>Moment of acceptance by the source (UTC), null while open.</summary>
    public DateTime? ReportedAt { get; set; }

    /// <summary>The waiting time named by the source after a 429/busy verdict (UTC).</summary>
    public DateTime? RetryAt { get; set; }

    /// <summary>The last reason in the source's plain text.</summary>
    public string LastError { get; set; } = string.Empty;

    /// <summary>Expiry moment (UTC) = creation + retention.</summary>
    public DateTime ExpiresAt { get; set; }
}

/// <summary>
/// F-M891: the own report database. A file next to the main database, own schema, own
/// cleanup rule — so that a "Reset database" of the plugin does not take the report store along.
/// </summary>
public sealed class ReportStore
{
    /// <summary>Retention in days, the same for EVERY state (operator instruction).</summary>
    public const int RetentionDays = 65;

    /// <summary>After this many attempts a report counts as given up.</summary>
    public const int MaxAttempts = 5;

    private const string DateFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";

    private const string Schema = @"
CREATE TABLE IF NOT EXISTS report_job (
  id           INTEGER PRIMARY KEY AUTOINCREMENT,
  dedupe_key   TEXT NOT NULL,
  source       TEXT NOT NULL,
  remote_id    TEXT NOT NULL,
  member       TEXT NOT NULL DEFAULT '',
  language     TEXT NOT NULL,
  release_name TEXT NOT NULL,
  media_item   TEXT NOT NULL DEFAULT '',
  finding      TEXT NOT NULL,
  category     TEXT NOT NULL CHECK (category IN ('not_a_subtitle','other','wrong_release_info')),
  comment      TEXT NOT NULL,
  state        TEXT NOT NULL CHECK (state IN ('pending','done','failed')),
  attempts     INTEGER NOT NULL DEFAULT 0,
  created_at   TEXT NOT NULL,
  last_try_at  TEXT,
  reported_at  TEXT,
  retry_at     TEXT,
  last_error   TEXT NOT NULL DEFAULT '',
  expires_at   TEXT NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_report_job_key   ON report_job(dedupe_key);
CREATE INDEX        IF NOT EXISTS ix_report_job_due   ON report_job(state, expires_at);
CREATE INDEX        IF NOT EXISTS ix_report_job_purge ON report_job(expires_at);
CREATE TABLE IF NOT EXISTS duplicate_block (
  candidate_key TEXT PRIMARY KEY,
  source        TEXT NOT NULL DEFAULT '',
  language      TEXT NOT NULL DEFAULT '',
  release_name  TEXT NOT NULL DEFAULT '',
  media_item    TEXT NOT NULL DEFAULT '',
  created_at    TEXT NOT NULL,
  expires_at    TEXT NOT NULL
);
CREATE INDEX        IF NOT EXISTS ix_duplicate_block_purge ON duplicate_block(expires_at);";

    private readonly string _path;
    private readonly ILogger? _logger;

    /// <summary>Initializes the store.</summary>
    /// <param name="dataFolder">The plugin's data folder.</param>
    /// <param name="logger">Logger, optional.</param>
    public ReportStore(string dataFolder, ILogger? logger)
    {
        _path = Path.Combine(dataFolder, "sub-scribe-reports.sqlite");
        _logger = logger;
    }

    /// <summary>The full path of the report database.</summary>
    public string DbPath => _path;

    /// <summary>Creates file and schema when they are missing (idempotent).</summary>
    public void Ensure()
    {
        string? ordner = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(ordner))
        {
            Directory.CreateDirectory(ordner);
        }

        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = Schema;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// F-M891: inserts a finding — BEFORE sending. Duplicate keys are silently discarded,
    /// so that the same finding of a run does not stand in the queue twice.
    /// </summary>
    /// <param name="job">The job; <c>CreatedAt</c>/<c>ExpiresAt</c> are set when empty.</param>
    /// <returns>True when the row is new.</returns>
    public bool Add(ReportJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        DateTime now = DateTime.UtcNow;
        if (job.CreatedAt == default)
        {
            job.CreatedAt = now;
        }

        if (job.ExpiresAt == default)
        {
            job.ExpiresAt = job.CreatedAt.AddDays(RetentionDays);
        }

        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = @"
INSERT OR IGNORE INTO report_job
  (dedupe_key, source, remote_id, member, language, release_name, media_item, finding, category,
   comment, state, attempts, created_at, expires_at)
VALUES ($key, $source, $remote, $member, $lang, $release, $item, $finding, $category,
        $comment, 'pending', 0, $created, $expires);";
        cmd.Parameters.AddWithValue("$key", job.DedupeKey);
        cmd.Parameters.AddWithValue("$source", job.Source);
        cmd.Parameters.AddWithValue("$remote", job.RemoteId);
        cmd.Parameters.AddWithValue("$member", job.Member ?? string.Empty);
        cmd.Parameters.AddWithValue("$lang", job.Language);
        cmd.Parameters.AddWithValue("$release", job.ReleaseName);
        cmd.Parameters.AddWithValue("$item", job.MediaItem ?? string.Empty);
        cmd.Parameters.AddWithValue("$finding", job.Finding);
        cmd.Parameters.AddWithValue("$category", job.Category);
        cmd.Parameters.AddWithValue("$comment", job.Comment);
        cmd.Parameters.AddWithValue("$created", Stempel(job.CreatedAt));
        cmd.Parameters.AddWithValue("$expires", Stempel(job.ExpiresAt));
        int rows = cmd.ExecuteNonQuery();
        if (rows > 0)
        {
            using SqliteCommand id = conn.CreateCommand();
            id.CommandText = "SELECT last_insert_rowid();";
            job.Id = Convert.ToInt64(id.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        return rows > 0;
    }

    /// <summary>
    /// F-M891: the jobs that are due now — open, not expired, waiting time over and
    /// not yet given up.
    /// </summary>
    /// <param name="nowUtc">The reference moment.</param>
    /// <returns>The due jobs, oldest first.</returns>
    public IReadOnlyList<ReportJob> Due(DateTime nowUtc)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT id, dedupe_key, source, remote_id, member, language, release_name, media_item, finding,
       category, comment, state, attempts, created_at, last_try_at, reported_at, retry_at,
       last_error, expires_at
FROM report_job
WHERE state = 'pending'
  AND expires_at > $now
  AND attempts < $max
  AND (retry_at IS NULL OR retry_at <= $now)
ORDER BY id;";
        cmd.Parameters.AddWithValue("$now", Stempel(nowUtc));
        cmd.Parameters.AddWithValue("$max", MaxAttempts);
        var liste = new List<ReportJob>();
        using SqliteDataReader r = cmd.ExecuteReader();
        while (r.Read())
        {
            liste.Add(Lesen(r));
        }

        return liste;
    }

    /// <summary>F-M891: the source has accepted — done, never again.</summary>
    /// <param name="id">The row.</param>
    /// <param name="atUtc">The moment.</param>
    public void MarkDone(long id, DateTime atUtc)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = @"
UPDATE report_job
SET state = 'done', reported_at = $at, last_try_at = $at, attempts = attempts + 1, last_error = ''
WHERE id = $id;";
        cmd.Parameters.AddWithValue("$at", Stempel(atUtc));
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// F-M891: an attempt without acceptance — counter up, reason and waiting time recorded; after
    /// <see cref="MaxAttempts"/> attempts finally given up (but it lies until expiry).
    /// </summary>
    /// <param name="id">The row.</param>
    /// <param name="attempts">The new attempt counter.</param>
    /// <param name="triedAtUtc">Moment of the attempt.</param>
    /// <param name="retryAtUtc">Waiting time named by the source, otherwise null.</param>
    /// <param name="error">The reason in plain text.</param>
    public void MarkAttempt(long id, int attempts, DateTime triedAtUtc, DateTime? retryAtUtc, string? error)
    {
        string state = attempts >= MaxAttempts ? ReportJob.StateFailed : ReportJob.StatePending;
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = @"
UPDATE report_job
SET state = $state, attempts = $attempts, last_try_at = $at, retry_at = $retry, last_error = $error
WHERE id = $id;";
        cmd.Parameters.AddWithValue("$state", state);
        cmd.Parameters.AddWithValue("$attempts", attempts);
        cmd.Parameters.AddWithValue("$at", Stempel(triedAtUtc));
        cmd.Parameters.AddWithValue("$retry", retryAtUtc == null ? (object)DBNull.Value : Stempel(retryAtUtc.Value));
        cmd.Parameters.AddWithValue("$error", error ?? string.Empty);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// F-M891: delete everything expired — regardless of the state. Runs at run start, in the
    /// refresh task and on reset.
    /// </summary>
    /// <param name="nowUtc">The reference moment.</param>
    /// <returns>The number of deleted rows.</returns>
    public int PurgeExpired(DateTime nowUtc)
    {
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM report_job WHERE expires_at <= $now;";
        cmd.Parameters.AddWithValue("$now", Stempel(nowUtc));
        int rows = cmd.ExecuteNonQuery();
        if (rows > 0)
        {
            _logger?.LogInformation(
                "[Sub Scribe-Report] {N} abgelaufene Meldezeile(n) entfernt (Vorhaltezeit {Days} Tage, F-M891)",
                rows, RetentionDays);
        }

        return rows;
    }

    /// <summary>
    /// F-M921 (operator instruction 06.12.2026: "As in the report database. Can also go into the
    /// report database"): a candidate whose content was recognized as already known after the fetch
    /// is blocked for the retention period of the report database — <b>65 days</b>, explicitly
    /// not forever (F-M891: "permanently no"). Until here the block applied only within the running
    /// run; every new run fetched the same bytes again and counted them again as "after fetch
    /// rejected" (measured 06.12.2026: 88 such rows per day against 35 stored files).
    /// <para>
    /// The row lives in the same file as the reports and is cleared by <see cref="PurgeDuplicates"/>
    /// at the same age.
    /// </para>
    /// </summary>
    /// <param name="candidateKey">The candidate key (source, id, language, release).</param>
    /// <param name="source">The display name of the source.</param>
    /// <param name="language">The language of the candidate.</param>
    /// <param name="releaseName">The release name of the candidate.</param>
    /// <param name="mediaItem">The file on which the fetch ran.</param>
    /// <param name="nowUtc">Now (UTC); empty means system time.</param>
    /// <returns><c>true</c> when the block stands.</returns>
    public bool RememberDuplicate(
        string candidateKey,
        string source,
        string language,
        string releaseName,
        string mediaItem,
        DateTime? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(candidateKey))
        {
            return false;
        }

        DateTime jetzt = (nowUtc ?? DateTime.UtcNow).ToUniversalTime();
        Ensure();
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = @"
INSERT INTO duplicate_block (candidate_key, source, language, release_name, media_item, created_at, expires_at)
VALUES ($key, $source, $lang, $release, $item, $created, $expires)
ON CONFLICT(candidate_key) DO UPDATE SET
  source = excluded.source,
  language = excluded.language,
  release_name = excluded.release_name,
  media_item = excluded.media_item,
  created_at = excluded.created_at,
  expires_at = excluded.expires_at;";
        cmd.Parameters.AddWithValue("$key", candidateKey);
        cmd.Parameters.AddWithValue("$source", source ?? string.Empty);
        cmd.Parameters.AddWithValue("$lang", language ?? string.Empty);
        cmd.Parameters.AddWithValue("$release", releaseName ?? string.Empty);
        cmd.Parameters.AddWithValue("$item", mediaItem ?? string.Empty);
        cmd.Parameters.AddWithValue("$created", Stempel(jetzt));
        cmd.Parameters.AddWithValue("$expires", Stempel(jetzt.AddDays(RetentionDays)));
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>F-M921: is a block still standing for this candidate?</summary>
    /// <param name="candidateKey">The candidate key.</param>
    /// <param name="nowUtc">Now (UTC); empty means system time.</param>
    /// <returns><c>true</c> when the candidate is blocked (no fetch).</returns>
    public bool IsDuplicateBlocked(string candidateKey, DateTime? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(candidateKey) || !File.Exists(_path))
        {
            return false;
        }

        DateTime jetzt = (nowUtc ?? DateTime.UtcNow).ToUniversalTime();
        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM duplicate_block WHERE candidate_key = $key AND expires_at > $now LIMIT 1;";
        cmd.Parameters.AddWithValue("$key", candidateKey);
        cmd.Parameters.AddWithValue("$now", Stempel(jetzt));
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>F-M921: all blocks still in force — read once per run, not per candidate.</summary>
    /// <param name="nowUtc">Now (UTC).</param>
    /// <returns>The keys of the blocked candidates.</returns>
    public HashSet<string> LiveDuplicateKeys(DateTime nowUtc)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (!File.Exists(_path))
        {
            return keys;
        }

        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT candidate_key FROM duplicate_block WHERE expires_at > $now;";
        cmd.Parameters.AddWithValue("$now", Stempel(nowUtc.ToUniversalTime()));
        using SqliteDataReader r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (!r.IsDBNull(0))
            {
                keys.Add(r.GetString(0));
            }
        }

        return keys;
    }

    /// <summary>F-M921: clear expired blocks (the same retention as the reports).</summary>
    /// <param name="nowUtc">Now (UTC).</param>
    /// <returns>The number of removed blocks.</returns>
    public int PurgeDuplicates(DateTime nowUtc)
    {
        if (!File.Exists(_path))
        {
            return 0;
        }

        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM duplicate_block WHERE expires_at <= $now;";
        cmd.Parameters.AddWithValue("$now", Stempel(nowUtc));
        return cmd.ExecuteNonQuery();
    }

    /// <summary>F-M921: delete all blocks (reset scope <c>reports</c> takes them along).</summary>
    /// <returns>The number of deleted blocks.</returns>
    public int ClearDuplicates()
    {
        if (!File.Exists(_path))
        {
            return 0;
        }

        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM duplicate_block;";
        return cmd.ExecuteNonQuery();
    }

    /// <summary>F-M891: delete all rows (reset scope <c>reports</c>).</summary>
    /// <returns>The number of deleted rows.</returns>
    public int Clear()
    {
        if (!File.Exists(_path))
        {
            return 0;
        }

        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM report_job;";
        return cmd.ExecuteNonQuery();
    }

    /// <summary>F-M891: the store in three numbers — for diagnosis and acceptance.</summary>
    /// <returns>Open, done, given up.</returns>
    public (int Pending, int Done, int Failed) Counts()
    {
        if (!File.Exists(_path))
        {
            return (0, 0, 0);
        }

        using SqliteConnection conn = Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT state, COUNT(*) FROM report_job GROUP BY state;";
        int pending = 0, done = 0, failed = 0;
        using SqliteDataReader r = cmd.ExecuteReader();
        while (r.Read())
        {
            string state = r.GetString(0);
            int n = r.GetInt32(1);
            if (state == ReportJob.StateDone)
            {
                done = n;
            }
            else if (state == ReportJob.StateFailed)
            {
                failed = n;
            }
            else
            {
                pending = n;
            }
        }

        return (pending, done, failed);
    }

    private static string Stempel(DateTime wert)
        => wert.ToUniversalTime().ToString(DateFormat, CultureInfo.InvariantCulture);

    private static DateTime Zeit(string? wert)
        => string.IsNullOrEmpty(wert)
            ? default
            : DateTime.ParseExact(wert, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    private static ReportJob Lesen(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        DedupeKey = r.GetString(1),
        Source = r.GetString(2),
        RemoteId = r.GetString(3),
        Member = r.IsDBNull(4) ? string.Empty : r.GetString(4),
        Language = r.GetString(5),
        ReleaseName = r.GetString(6),
        MediaItem = r.IsDBNull(7) ? string.Empty : r.GetString(7),
        Finding = r.GetString(8),
        Category = r.GetString(9),
        Comment = r.GetString(10),
        State = r.GetString(11),
        Attempts = r.GetInt32(12),
        CreatedAt = Zeit(r.IsDBNull(13) ? null : r.GetString(13)),
        LastTryAt = r.IsDBNull(14) ? null : Zeit(r.GetString(14)),
        ReportedAt = r.IsDBNull(15) ? null : Zeit(r.GetString(15)),
        RetryAt = r.IsDBNull(16) ? null : Zeit(r.GetString(16)),
        LastError = r.IsDBNull(17) ? string.Empty : r.GetString(17),
        ExpiresAt = Zeit(r.IsDBNull(18) ? null : r.GetString(18)),
    };

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        conn.Open();
        using SqliteCommand pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }
}
