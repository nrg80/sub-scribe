using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.SubScribe.Registry;

/// <summary>
/// F-M1091 (Betreiber-Anweisung 17.12.2026: „Im Prinzip gehoert das dann in eine separate Datenbank.
/// Ein Index ueber die Cacheinhalte der Extraktionen und der Subtitle-Saves. Der Index muss
/// regelmaessig zusammen mit dem Loesch- und Zugriffen aktualisiert werden und im Db-Reset und
/// Refresh (neu schreiben) verankert werden. Und alle Dateizugriffe muessen zuerst in den Index
/// schauen."): der Bestand des Dateicaches, in einer EIGENEN Datei neben dem Plugin-Store.
/// <para>
/// Warum getrennt: der Store traegt Urteile ueber Medien (file, sidecar, track), der Cache traegt
/// geliehene Bytes (Archive, entpackte Spuren). Beides hat verschiedene Lebensdauern — der eine
/// ueberlebt einen Cache-Purge, der andere nicht. Eine eigene Datei macht den Purge zu einem
/// einzigen DELETE statt zu einem Verzeichnisdurchlauf.
/// </para>
/// <para>
/// Jeder Schreibzugriff auf den Cache legt hier eine Zeile an, jeder Treffer zieht
/// <c>last_used</c> und <c>hits</c> nach, jedes Loeschen und jeder Ablauf entfernt die Zeile.
/// <see cref="Rebuild"/> schreibt den Index aus dem Verzeichnis neu — der Anker fuer Refresh und
/// Reset. Fehlt die Datei oder ist sie unlesbar, arbeitet der Cache wie vorher weiter: der Index ist
/// eine Auskunft, keine Bedingung.
/// </para>
/// </summary>
public static class CacheIndex
{
    private const string FileName = "cache-index.sqlite";

    private static readonly object Sync = new();
    private static string? _path;

    /// <summary>F-M1091: setzt den Ort der Indexdatei. Ohne Ort bleibt der Index aus.</summary>
    /// <param name="folder">Der Datenordner des Plugins; null schaltet den Index ab.</param>
    public static void Configure(string? folder)
    {
        lock (Sync)
        {
            _path = string.IsNullOrWhiteSpace(folder) ? null : Path.Combine(folder, FileName);
            if (_path != null)
            {
                try
                {
                    EnsureSchema();
                }
                catch (Exception)
                {
                    // Ein Index, der sich nicht anlegen laesst, darf den Lauf nicht aufhalten.
                    _path = null;
                }
            }
        }
    }

    /// <summary>F-M1091: schreibt eine Zeile fuer einen abgelegten Cachekoerper.</summary>
    /// <param name="kind">Art des Eintrags (archive, extract, sidecar).</param>
    /// <param name="key">Der logische Schluessel im Cache.</param>
    /// <param name="path">Die Datei auf der Platte.</param>
    /// <param name="bytes">Groesse in Bytes.</param>
    public static void Record(string kind, string key, string path, long bytes)
    {
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(path))
        {
            return;
        }

        lock (Sync)
        {
            if (!Ready())
            {
                return;
            }

            try
            {
                using var cn = Open();
                using var cmd = cn.CreateCommand();
                cmd.CommandText =
                    "INSERT INTO cache_entry(kind,key,path,bytes,created,last_used,hits) " +
                    "VALUES($k,$key,$p,$b,$now,$now,0) " +
                    "ON CONFLICT(kind,key) DO UPDATE SET path=$p, bytes=$b, last_used=$now";
                cmd.Parameters.AddWithValue("$k", kind);
                cmd.Parameters.AddWithValue("$key", key);
                cmd.Parameters.AddWithValue("$p", path);
                cmd.Parameters.AddWithValue("$b", bytes);
                cmd.Parameters.AddWithValue("$now", Now());
                cmd.ExecuteNonQuery();
            }
            catch (Exception)
            {
                // siehe Configure: der Index ist Auskunft, keine Bedingung.
            }
        }
    }

    /// <summary>F-M1091: ein Treffer — <c>last_used</c> und <c>hits</c> ziehen nach.</summary>
    /// <param name="kind">Art des Eintrags.</param>
    /// <param name="key">Der logische Schluessel.</param>
    public static void Touch(string kind, string key)
    {
        lock (Sync)
        {
            if (!Ready())
            {
                return;
            }

            try
            {
                using var cn = Open();
                using var cmd = cn.CreateCommand();
                cmd.CommandText = "UPDATE cache_entry SET last_used=$now, hits=hits+1 WHERE kind=$k AND key=$key";
                cmd.Parameters.AddWithValue("$k", kind);
                cmd.Parameters.AddWithValue("$key", key);
                cmd.Parameters.AddWithValue("$now", Now());
                cmd.ExecuteNonQuery();
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>F-M1091: entfernt einen Eintrag, weil die Datei weg ist.</summary>
    /// <param name="kind">Art des Eintrags.</param>
    /// <param name="key">Der logische Schluessel.</param>
    public static void Forget(string kind, string key)
    {
        lock (Sync)
        {
            if (!Ready())
            {
                return;
            }

            try
            {
                using var cn = Open();
                using var cmd = cn.CreateCommand();
                cmd.CommandText = "DELETE FROM cache_entry WHERE kind=$k AND key=$key";
                cmd.Parameters.AddWithValue("$k", kind);
                cmd.Parameters.AddWithValue("$key", key);
                cmd.ExecuteNonQuery();
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>F-M1091: entfernt einen Eintrag ueber seinen Pfad (Loeschen, Ablauf, Trim).</summary>
    /// <param name="path">Die Datei, die verschwunden ist.</param>
    public static void ForgetPath(string path)
    {
        lock (Sync)
        {
            if (!Ready())
            {
                return;
            }

            try
            {
                using var cn = Open();
                using var cmd = cn.CreateCommand();
                cmd.CommandText = "DELETE FROM cache_entry WHERE path=$p";
                cmd.Parameters.AddWithValue("$p", path);
                cmd.ExecuteNonQuery();
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>F-M1091: Groesse und Anzahl aus dem Index — ohne Verzeichnisdurchlauf.</summary>
    /// <param name="kind">Art des Eintrags; null zaehlt alle.</param>
    /// <param name="count">Anzahl der Eintraege.</param>
    /// <param name="bytes">Summe der Groessen.</param>
    /// <returns>Falsch, wenn der Index fehlt oder leer ist — dann muss der Aufrufer selbst zaehlen.</returns>
    public static bool TryTotals(string? kind, out int count, out long bytes)
    {
        count = 0;
        bytes = 0;
        lock (Sync)
        {
            if (!Ready())
            {
                return false;
            }

            try
            {
                using var cn = Open();
                using var cmd = cn.CreateCommand();
                cmd.CommandText = kind == null
                    ? "SELECT COUNT(*), COALESCE(SUM(bytes),0) FROM cache_entry"
                    : "SELECT COUNT(*), COALESCE(SUM(bytes),0) FROM cache_entry WHERE kind=$k";
                if (kind != null)
                {
                    cmd.Parameters.AddWithValue("$k", kind);
                }

                using var r = cmd.ExecuteReader();
                if (!r.Read() || r.GetInt32(0) == 0)
                {
                    return false;
                }

                count = r.GetInt32(0);
                bytes = r.GetInt64(1);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// F-M1091: schreibt den Index aus einem Verzeichnis NEU — der Anker fuer Db-Reset und Refresh.
    /// Zeilen, deren Datei nicht mehr existiert, fallen dabei weg; Dateien ohne Zeile kommen hinzu.
    /// </summary>
    /// <param name="folder">Das Verzeichnis des Caches.</param>
    /// <param name="pattern">Das Dateimuster (z. B. <c>*.zip</c>).</param>
    /// <returns>Anzahl der Eintraege nach dem Neuaufbau; -1, wenn der Index nicht bereit ist.</returns>
    public static int Rebuild(string folder, string pattern)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            return -1;
        }

        lock (Sync)
        {
            if (!Ready())
            {
                return -1;
            }

            try
            {
                var vorhanden = new Dictionary<string, (string Path, long Bytes)>(StringComparer.OrdinalIgnoreCase);
                foreach (string datei in Directory.EnumerateFiles(folder, pattern))
                {
                    var info = new FileInfo(datei);
                    if (info.Exists && info.Length > 0)
                    {
                        vorhanden[info.Name] = (info.FullName, info.Length);
                    }
                }

                using var cn = Open();
                using var tx = cn.BeginTransaction();

                var bekannt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                using (var lesen = cn.CreateCommand())
                {
                    lesen.Transaction = tx;
                    lesen.CommandText = "SELECT path, path FROM cache_entry WHERE kind IN ('archive','extract')";
                    using var r = lesen.ExecuteReader();
                    while (r.Read())
                    {
                        bekannt[r.GetString(0)] = r.GetString(1);
                    }
                }

                foreach (var weg in bekannt.Keys)
                {
                    if (!File.Exists(weg))
                    {
                        using var loeschen = cn.CreateCommand();
                        loeschen.Transaction = tx;
                        loeschen.CommandText = "DELETE FROM cache_entry WHERE path=$p";
                        loeschen.Parameters.AddWithValue("$p", weg);
                        loeschen.ExecuteNonQuery();
                    }
                }

                foreach (var eintrag in vorhanden.Values)
                {
                    using var schreiben = cn.CreateCommand();
                    schreiben.Transaction = tx;
                    string dateiName = Path.GetFileNameWithoutExtension(eintrag.Path);
                    schreiben.CommandText =
                        "INSERT INTO cache_entry(kind,key,path,bytes,created,last_used,hits) " +
                        "VALUES($k,$key,$p,$b,$now,$now,0) " +
                        "ON CONFLICT(kind,key) DO UPDATE SET path=$p, bytes=$b";
                    schreiben.Parameters.AddWithValue("$k", KindOfName(dateiName));
                    schreiben.Parameters.AddWithValue("$key", dateiName);
                    schreiben.Parameters.AddWithValue("$p", eintrag.Path);
                    schreiben.Parameters.AddWithValue("$b", eintrag.Bytes);
                    schreiben.Parameters.AddWithValue("$now", Now());
                    schreiben.ExecuteNonQuery();
                }

                tx.Commit();

                using var zaehlen = cn.CreateCommand();
                zaehlen.CommandText = "SELECT COUNT(*) FROM cache_entry WHERE kind IN ('archive','extract')";
                return Convert.ToInt32(zaehlen.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return -1;
            }
        }
    }

    /// <summary>F-M1091: leert den Index ganz oder je Art — der Anker fuer den Db-Reset.</summary>
    /// <param name="kind">Art des Eintrags; null leert alles.</param>
    public static void Clear(string? kind = null)
    {
        lock (Sync)
        {
            if (!Ready())
            {
                return;
            }

            try
            {
                using var cn = Open();
                using var cmd = cn.CreateCommand();
                cmd.CommandText = kind == null ? "DELETE FROM cache_entry" : "DELETE FROM cache_entry WHERE kind=$k";
                if (kind != null)
                {
                    cmd.Parameters.AddWithValue("$k", kind);
                }

                cmd.ExecuteNonQuery();
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>F-M1091: eine Zeile fuer die Diagnose — Ort, Zeilen je Art, Bytes.</summary>
    /// <returns>Kurzbeschreibung; "aus", wenn kein Index konfiguriert ist.</returns>
    public static string Describe()
    {
        lock (Sync)
        {
            if (!Ready())
            {
                return "cache index: off";
            }

            try
            {
                using var cn = Open();
                using var cmd = cn.CreateCommand();
                cmd.CommandText = "SELECT kind, COUNT(*), COALESCE(SUM(bytes),0) FROM cache_entry GROUP BY kind ORDER BY kind";
                var teile = new List<string>();
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    teile.Add(string.Format(
                        CultureInfo.InvariantCulture,
                        "{0} {1} ({2:0.0} MB)",
                        r.GetString(0),
                        r.GetInt32(1),
                        r.GetInt64(2) / 1048576.0));
                }

                return teile.Count == 0 ? "cache index: empty" : "cache index: " + string.Join(", ", teile);
            }
            catch (Exception ex)
            {
                return "cache index: unreadable (" + ex.Message + ")";
            }
        }
    }

    private static string KindOfName(string fileName)
        => fileName.StartsWith("track-", StringComparison.Ordinal) ? "extract" : "archive";

    private static bool Ready() => _path != null && File.Exists(_path);

    private static string Now() => DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static SqliteConnection Open()
    {
        var cn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path }.ToString());
        cn.Open();
        return cn;
    }

    private static void EnsureSchema()
    {
        using var cn = Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText =
            "CREATE TABLE IF NOT EXISTS cache_entry(" +
            "kind TEXT NOT NULL, key TEXT NOT NULL, path TEXT NOT NULL, bytes INTEGER NOT NULL, " +
            "created TEXT NOT NULL, last_used TEXT NOT NULL, hits INTEGER NOT NULL DEFAULT 0, " +
            "PRIMARY KEY(kind,key));" +
            "CREATE INDEX IF NOT EXISTS ix_cache_entry_path ON cache_entry(path);";
        cmd.ExecuteNonQuery();
    }
}
