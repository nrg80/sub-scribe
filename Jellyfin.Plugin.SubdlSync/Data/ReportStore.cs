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
/// F-M891 (Betreiberanweisung 03.12.2026, wörtlich: „Ja aber in eine eigene datenbank. Vorhaltezeit 65
/// tage egal ob erledigt oder nicht. Was gemeldet wurde wird als erledigt markiert."): ein Meldeauftrag.
/// <para>
/// WARUM EIGENE DATEI: bis dahin lagen offene Meldungen in <c>_pendingReports</c>, einer Feldliste des
/// Laufs. Ein Stop-Marker, ein Absturz oder ein erschöpftes Kontingent nahm sie mit, und ein
/// „Reset database" des Plugins hätte sie mitgelöscht. Ein Befund, der gemessen wurde, ist aber keine
/// Lauf-Zwischengröße: er gehört auf die Platte, bevor irgendetwas gesendet wird.
/// </para>
/// </summary>
public sealed class ReportJob
{
    /// <summary>Der Zustand „noch nicht gemeldet".</summary>
    public const string StatePending = "pending";

    /// <summary>Der Zustand „die Quelle hat angenommen" — erledigt, wird nie wieder angefasst.</summary>
    public const string StateDone = "done";

    /// <summary>Der Zustand „nach N Versuchen aufgegeben" — bleibt bis zum Ablauf liegen.</summary>
    public const string StateFailed = "failed";

    /// <summary>Die Zeile in der Melde-Datenbank.</summary>
    public long Id { get; set; }

    /// <summary>Der Schlüssel, der Doppelungen verhindert: quelle|kennung|mitglied|sprache|befundart.</summary>
    public string DedupeKey { get; set; } = string.Empty;

    /// <summary>Der Quellenschlüssel (<c>subdl</c>, <c>tvst</c>) — als DATUM, nicht als Code (F-M687).</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>Die Kennung des Eintrags bei der Quelle (SubDL-Id bzw. tvst-<c>sid</c>).</summary>
    public string RemoteId { get; set; } = string.Empty;

    /// <summary>Die Datei im fremden Behälter, leer bei einem Einzeldownload (F-M679).</summary>
    public string Member { get; set; } = string.Empty;

    /// <summary>Die Sprache, für die geholt wurde.</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>Der Name des fremden Eintrags.</summary>
    public string ReleaseName { get; set; } = string.Empty;

    /// <summary>Das Jellyfin-Item, nur zur Nachvollziehbarkeit.</summary>
    public string MediaItem { get; set; } = string.Empty;

    /// <summary>Der gemessene Befund in neutraler Sprache.</summary>
    public string Finding { get; set; } = string.Empty;

    /// <summary>Die Meldekategorie der Quelle (nur die drei definierten).</summary>
    public string Category { get; set; } = string.Empty;

    /// <summary>Der fertige Meldetext — EINMAL gebaut, damit ein Retry nicht mit anderem Wortlaut geht.</summary>
    public string Comment { get; set; } = string.Empty;

    /// <summary><see cref="StatePending"/>, <see cref="StateDone"/> oder <see cref="StateFailed"/>.</summary>
    public string State { get; set; } = StatePending;

    /// <summary>Wie oft gesendet wurde.</summary>
    public int Attempts { get; set; }

    /// <summary>Anlagezeitpunkt (UTC).</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>Letzter Sendeversuch (UTC), null wenn keiner.</summary>
    public DateTime? LastTryAt { get; set; }

    /// <summary>Zeitpunkt der Annahme durch die Quelle (UTC), null solange offen.</summary>
    public DateTime? ReportedAt { get; set; }

    /// <summary>Die von der Quelle genannte Wartezeit nach einem 429/Busy-Verdikt (UTC).</summary>
    public DateTime? RetryAt { get; set; }

    /// <summary>Der letzte Grund im Klartext der Quelle.</summary>
    public string LastError { get; set; } = string.Empty;

    /// <summary>Ablaufzeitpunkt (UTC) = Anlage + Vorhaltezeit.</summary>
    public DateTime ExpiresAt { get; set; }
}

/// <summary>
/// F-M891: die eigene Melde-Datenbank. Eine Datei neben der Hauptdatenbank, eigenes Schema, eigene
/// Aufräumregel — damit ein „Reset database" des Plugins den Meldebestand nicht mitnimmt.
/// </summary>
public sealed class ReportStore
{
    /// <summary>Vorhaltezeit in Tagen, für JEDEN Zustand gleich (Betreiberanweisung).</summary>
    public const int RetentionDays = 65;

    /// <summary>Nach so vielen Versuchen gilt eine Meldung als aufgegeben.</summary>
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

    /// <summary>Initialisiert den Bestand.</summary>
    /// <param name="dataFolder">Der Datenordner des Plugins.</param>
    /// <param name="logger">Logger, optional.</param>
    public ReportStore(string dataFolder, ILogger? logger)
    {
        _path = Path.Combine(dataFolder, "sub-scribe-reports.sqlite");
        _logger = logger;
    }

    /// <summary>Der volle Pfad der Melde-Datenbank.</summary>
    public string DbPath => _path;

    /// <summary>Legt Datei und Schema an, wenn sie fehlen (idempotent).</summary>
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
    /// F-M891: reiht einen Befund ein— VOR dem Senden. Doppelte Schlüssel werden still verworfen,
    /// damit derselbe Befund eines Laufs nicht zweimal in der Schlange steht.
    /// </summary>
    /// <param name="job">Der Auftrag; <c>CreatedAt</c>/<c>ExpiresAt</c> werden gesetzt, wenn leer.</param>
    /// <returns>True, wenn die Zeile neu ist.</returns>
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
    /// F-M891: die Aufträge, die jetzt fällig sind — offen, nicht abgelaufen, Wartezeit vorbei und
    /// noch nicht aufgegeben.
    /// </summary>
    /// <param name="nowUtc">Der Bezugszeitpunkt.</param>
    /// <returns>Die fälligen Aufträge, älteste zuerst.</returns>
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

    /// <summary>F-M891: die Quelle hat angenommen — erledigt, nie wieder.</summary>
    /// <param name="id">Die Zeile.</param>
    /// <param name="atUtc">Der Zeitpunkt.</param>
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
    /// F-M891: ein Versuch ohne Annahme — Zähler hoch, Grund und Wartezeit festhalten; nach
    /// <see cref="MaxAttempts"/> Versuchen endgültig aufgegeben (liegt aber bis zum Ablauf).
    /// </summary>
    /// <param name="id">Die Zeile.</param>
    /// <param name="attempts">Der neue Versuchszähler.</param>
    /// <param name="triedAtUtc">Zeitpunkt des Versuchs.</param>
    /// <param name="retryAtUtc">Von der Quelle genannte Wartezeit, sonst null.</param>
    /// <param name="error">Der Grund im Klartext.</param>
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
    /// F-M891: alles Abgelaufene löschen — egal in welchem Zustand. Läuft beim Lauf-Start, im
    /// Refresh-Task und beim Reset.
    /// </summary>
    /// <param name="nowUtc">Der Bezugszeitpunkt.</param>
    /// <returns>Die Zahl der gelöschten Zeilen.</returns>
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
    /// F-M921 (Betreiber-Anweisung 06.12.2026: „Wie in Meldedatenbank. Kann auch in die
    /// Meldedatenbank"): ein Kandidat, dessen Inhalt nach dem Abruf als bereits bekannt erkannt
    /// wurde, wird für die Vorhaltezeit der Meldedatenbank gesperrt — <b>65 Tage</b>, ausdrücklich
    /// nicht für immer (F-M891: „permanent nein"). Bis hierher galt die Sperre nur im laufenden
    /// Lauf; jeder neue Lauf holte dieselben Bytes erneut und zählte sie erneut als „after fetch
    /// rejected" (gemessen 06.12.2026: 88 solcher Zeilen am Tag gegen 35 gespeicherte Dateien).
    /// <para>
    /// Die Zeile lebt in derselben Datei wie die Meldungen und wird von <see cref="PurgeDuplicates"/>
    /// mit demselben Alter abgeräumt.
    /// </para>
    /// </summary>
    /// <param name="candidateKey">Der Kandidatenschlüssel (Quelle, Kennung, Sprache, Release).</param>
    /// <param name="source">Der Anzeigename der Quelle.</param>
    /// <param name="language">Die Sprache des Kandidaten.</param>
    /// <param name="releaseName">Der Release-Name des Kandidaten.</param>
    /// <param name="mediaItem">Die Datei, an der der Abruf lief.</param>
    /// <param name="nowUtc">Jetzt (UTC); leer heißt Systemzeit.</param>
    /// <returns><c>true</c>, wenn die Sperre steht.</returns>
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

    /// <summary>F-M921: steht für diesen Kandidaten noch eine Sperre?</summary>
    /// <param name="candidateKey">Der Kandidatenschlüssel.</param>
    /// <param name="nowUtc">Jetzt (UTC); leer heißt Systemzeit.</param>
    /// <returns><c>true</c>, wenn der Kandidat gesperrt ist (kein Abruf).</returns>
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

    /// <summary>F-M921: alle noch geltenden Sperren — einmal je Lauf gelesen, nicht je Kandidat.</summary>
    /// <param name="nowUtc">Jetzt (UTC).</param>
    /// <returns>Die Schlüssel der gesperrten Kandidaten.</returns>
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

    /// <summary>F-M921: abgelaufene Sperren abräumen (dieselbe Vorhaltezeit wie die Meldungen).</summary>
    /// <param name="nowUtc">Jetzt (UTC).</param>
    /// <returns>Die Zahl der entfernten Sperren.</returns>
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

    /// <summary>F-M921: alle Sperren löschen (Reset-Scope <c>reports</c> nimmt sie mit).</summary>
    /// <returns>Die Zahl der gelöschten Sperren.</returns>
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

    /// <summary>F-M891: alle Zeilen löschen (Reset-Scope <c>reports</c>).</summary>
    /// <returns>Die Zahl der gelöschten Zeilen.</returns>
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

    /// <summary>F-M891: der Bestand in drei Zahlen — für Diagnose und Abnahme.</summary>
    /// <returns>Offen, erledigt, aufgegeben.</returns>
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
