using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.SubScribe.Registry;

/// <summary>
/// F-M1091 (operator order 17.12.2026: "In principle that then belongs in a separate database.
/// An index over the cache contents of the extractions and of the subtitle saves. The index must
/// be updated regularly together with the deletions and accesses and be anchored in the db reset and
/// refresh (rewrite). And all file accesses must look into the index
/// first."): the inventory of the file cache, in a file of its OWN next to the plugin store.
/// <para>
/// Why separate: the store carries verdicts about media (file, sidecar, track), the cache carries
/// borrowed bytes (archives, extracted tracks). Both have different lifetimes — the one
/// survives a cache purge, the other does not. A file of its own turns the purge into a
/// single DELETE instead of a directory walk.
/// </para>
/// <para>
/// Every write to the cache creates a row here, every hit pulls
/// <c>last_used</c> and <c>hits</c> along, every deletion and every expiry removes the row.
/// <see cref="Rebuild"/> rewrites the index from the directory — the anchor for refresh and
/// reset. If the file is missing or unreadable, the cache keeps working as before: the index is
/// a report, not a condition.
/// </para>
/// </summary>
public static class CacheIndex
{
    private const string FileName = "cache-index.sqlite";

    private static readonly object Sync = new();
    private static string? _path;
    private static bool _hostReady;
    private static string? _lastError;

    /// <summary>
    /// F-M1091: the index needs the native SQLite provider, and in this plugin the store (EF) starts it.
    /// Without the store — in test runs and diagnostics — the index stays OFF: a call to the
    /// provider without a start ends the process, and a cache must never end the process.
    /// </summary>
    public static void MarkHostReady()
    {
        _hostReady = true;
    }

    /// <summary>F-M1091: sets the location of the index file. Without a location the index stays off.</summary>
    /// <param name="folder">The data folder of the plugin; null switches the index off.</param>
    public static void Configure(string? folder)
    {
        lock (Sync)
        {
            if (!IsServerProcess() || !NativePresent())
            {
                _path = null;
                return;
            }

            _path = string.IsNullOrWhiteSpace(folder) ? null : Path.Combine(folder, FileName);
            if (_path != null)
            {
                try
                {
                    // F-M1091: the native provider is started by the store (EF) — see MarkHostReady.
                    // An init call of its own here would end processes without the provider bundle.
                    EnsureSchema();
                    if (!File.Exists(_path))
                    {
                        throw new InvalidOperationException("schema ran but no file appeared");
                    }
                }
                catch (Exception ex)
                {
                    // An index that cannot be created must not hold up the run.
                    _lastError = ex.GetType().Name + ": " + ex.Message;
                    _path = null;
                }
            }
        }
    }

    /// <summary>F-M1091: writes a row for a stored cache body.</summary>
    /// <param name="kind">Kind of the entry (archive, extract, sidecar).</param>
    /// <param name="key">The logical key in the cache.</param>
    /// <param name="path">The file on disk.</param>
    /// <param name="bytes">Size in bytes.</param>
    /// <param name="language">Language, if the caller knows it; otherwise from the key.</param>
    public static void Record(string kind, string key, string path, long bytes, string? language = null)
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
                string? lang = Normalize(language) ?? LanguageOfKey(key);
                cmd.CommandText =
                    "INSERT INTO cache_entry(kind,key,path,bytes,lang,created,last_used,hits) " +
                    "VALUES($k,$key,$p,$b,$lang,$now,$now,0) " +
                    "ON CONFLICT(kind,key) DO UPDATE SET path=$p, bytes=$b, " +
                    "lang=COALESCE($lang, lang), last_used=$now";
                cmd.Parameters.AddWithValue("$k", kind);
                cmd.Parameters.AddWithValue("$key", key);
                cmd.Parameters.AddWithValue("$p", path);
                cmd.Parameters.AddWithValue("$b", bytes);
                cmd.Parameters.AddWithValue("$lang", (object?)lang ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$now", Now());
                cmd.ExecuteNonQuery();
            }
            catch (Exception)
            {
                // see Configure: the index is a report, not a condition.
            }
        }
    }

    /// <summary>F-M1091: a hit — <c>last_used</c> and <c>hits</c> move up.</summary>
    /// <param name="kind">Kind of the entry.</param>
    /// <param name="key">The logical key.</param>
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

    /// <summary>F-M1091: removes an entry because the file is gone.</summary>
    /// <param name="kind">Kind of the entry.</param>
    /// <param name="key">The logical key.</param>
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

    /// <summary>F-M1091: removes an entry via its path (deletion, expiry, trim).</summary>
    /// <param name="path">The file that disappeared.</param>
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

    /// <summary>F-M1091: size and count from the index — without a directory walk.</summary>
    /// <param name="kind">Kind of the entry; null counts all.</param>
    /// <param name="count">Number of entries.</param>
    /// <param name="bytes">Sum of the sizes.</param>
    /// <returns>False when the index is missing or empty — then the caller has to count itself.</returns>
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
    /// F-M1091: rewrites the index from a directory — the anchor for db reset and refresh.
    /// Rows whose file no longer exists drop out; files without a row are added.
    /// </summary>
    /// <param name="folder">The directory of the cache.</param>
    /// <param name="pattern">The file pattern (e.g. <c>*.zip</c>).</param>
    /// <returns>Number of entries after the rebuild; -1 when the index is not ready.</returns>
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
                        "INSERT INTO cache_entry(kind,key,path,bytes,lang,created,last_used,hits) " +
                        "VALUES($k,$key,$p,$b,$lang,$now,$now,0) " +
                        "ON CONFLICT(kind,key) DO UPDATE SET path=$p, bytes=$b, lang=COALESCE($lang, lang)";
                    schreiben.Parameters.AddWithValue("$k", KindOfName(dateiName));
                    schreiben.Parameters.AddWithValue("$key", dateiName);
                    schreiben.Parameters.AddWithValue("$p", eintrag.Path);
                    schreiben.Parameters.AddWithValue("$b", eintrag.Bytes);
                    schreiben.Parameters.AddWithValue("$lang", (object?)LanguageOfKey(dateiName) ?? DBNull.Value);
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

    /// <summary>F-M1091: empties the index entirely or per kind — the anchor for the db reset.</summary>
    /// <param name="kind">Kind of the entry; null empties everything.</param>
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

    /// <summary>F-M1091: a row for diagnostics — location, rows per kind, bytes.</summary>
    /// <returns>Short description; "off" when no index is configured.</returns>
    public static string Describe()
    {
        lock (Sync)
        {
            if (!Ready())
            {
                // F-M1091: "off" without a reason is no report — here it says why.
                if (!IsServerProcess())
                {
                    return "cache index: off (not the server process)";
                }

                if (!NativePresent())
                {
                    return "cache index: off (native sqlite not found next to " + AppContext.BaseDirectory + ")";
                }

                if (_path == null)
                {
                    return "cache index: off (no data folder" + (_lastError is null ? ")" : "; " + _lastError + ")");
                }

                return "cache index: off (no file at " + _path + (_lastError is null ? ")" : "; " + _lastError + ")");
            }

            try
            {
                using var cn = Open();
                using var cmd = cn.CreateCommand();
                cmd.CommandText =
                    "SELECT kind, COUNT(*), COALESCE(SUM(bytes),0), " +
                    "SUM(CASE WHEN lang IS NOT NULL AND lang<>'' THEN 1 ELSE 0 END) " +
                    "FROM cache_entry GROUP BY kind ORDER BY kind";
                var teile = new List<string>();
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    teile.Add(string.Format(
                        CultureInfo.InvariantCulture,
                        "{0} {1} ({2:0.0} MB, lang {3})",
                        r.GetString(0),
                        r.GetInt32(1),
                        r.GetInt64(2) / 1048576.0,
                        r.GetInt64(3)));
                }

                return teile.Count == 0 ? "cache index: empty" : "cache index: " + string.Join(", ", teile);
            }
            catch (Exception ex)
            {
                return "cache index: unreadable (" + ex.Message + ")";
            }
        }
    }

    /// <summary>
    /// F-M1092: the language stands in the keys that the sources form themselves — `tvst.12.1.en`,
    /// `subf2m-&lt;slug&gt;-de-123`. Where it is missing (os-/msub-/subsource keys), the field stays empty
    /// until the caller knows it; `Record` then takes it as a parameter.
    /// </summary>
    private static string? LanguageOfKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        foreach (string teil in key.Split('.', '-', '_', ' '))
        {
            string? treffer = Normalize(teil);
            if (treffer != null)
            {
                return treffer;
            }
        }

        return null;
    }

    private static string? Normalize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        string c = code.Trim().ToLowerInvariant();
        return c switch
        {
            "de" or "ger" or "deu" => "DEU",
            "en" or "eng" => "ENG",
            "fr" or "fre" or "fra" => "FRA",
            "it" or "ita" => "ITA",
            "es" or "spa" => "SPA",
            "nl" or "dut" or "nld" => "NLD",
            "pt" or "por" => "POR",
            "pl" or "pol" => "POL",
            "ru" or "rus" => "RUS",
            "tr" or "tur" => "TUR",
            "sv" or "swe" => "SWE",
            "da" or "dan" => "DAN",
            "no" or "nor" => "NOR",
            "fi" or "fin" => "FIN",
            "cs" or "cze" or "ces" => "CES",
            "hu" or "hun" => "HUN",
            "el" or "gre" or "ell" => "ELL",
            "he" or "heb" => "HEB",
            "ar" or "ara" => "ARA",
            "ja" or "jpn" => "JPN",
            "ko" or "kor" => "KOR",
            "zh" or "chi" or "zho" => "ZHO",
            _ => null,
        };
    }

    private static string KindOfName(string fileName)
        => fileName.StartsWith("track-", StringComparison.Ordinal) ? "extract" : "archive";

    /// <summary>
    /// F-M1091: without the native SQLite library the first connection setup ends the process
    /// (SIGABRT, not catchable). Test runs copy the plugin without its <c>runtimes/</c> — there
    /// the index therefore stays off instead of risking the process.
    /// </summary>
    /// <summary>
    /// F-M1091: the index runs only in the server process. Test runs and tools load the plugin without
    /// its native SQLite store; there it stays off instead of ending the process.
    /// </summary>
    private static bool IsServerProcess()
    {
        try
        {
            string name = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name ?? string.Empty;
            return name.Contains("jellyfin", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool NativePresent()
    {
        try
        {
            string basis = AppContext.BaseDirectory;

            // On Linux the library is called libe_sqlite3.so, on Windows e_sqlite3.dll, on macOS libe_sqlite3.dylib.
            if (System.Linq.Enumerable.Any(Directory.EnumerateFiles(basis, "*e_sqlite3*", SearchOption.TopDirectoryOnly)))
            {
                return true;
            }

            string laufzeiten = Path.Combine(basis, "runtimes");
            return Directory.Exists(laufzeiten)
                && System.Linq.Enumerable.Any(Directory.EnumerateFiles(laufzeiten, "*e_sqlite3*", SearchOption.AllDirectories));
        }
        catch (Exception)
        {
            return false;
        }
    }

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
            "kind TEXT NOT NULL, key TEXT NOT NULL, path TEXT NOT NULL, bytes INTEGER NOT NULL, lang TEXT, " +
            "created TEXT NOT NULL, last_used TEXT NOT NULL, hits INTEGER NOT NULL DEFAULT 0, " +
            "PRIMARY KEY(kind,key));" +
            "CREATE INDEX IF NOT EXISTS ix_cache_entry_path ON cache_entry(path);";
        cmd.ExecuteNonQuery();

        // F-M1092: an index file from F-M1091 does not know the language column — CREATE TABLE IF NOT
        // EXISTS does not change an existing table. The addition therefore runs as its own step.
        using var pruefen = cn.CreateCommand();
        pruefen.CommandText = "SELECT COUNT(*) FROM pragma_table_info('cache_entry') WHERE name='lang'";
        if (Convert.ToInt32(pruefen.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            using var nachziehen = cn.CreateCommand();
            nachziehen.CommandText = "ALTER TABLE cache_entry ADD COLUMN lang TEXT";
            nachziehen.ExecuteNonQuery();
        }
    }
}
