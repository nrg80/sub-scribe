// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version.
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// LG-23 (operator instruction 31.12.2026): read/write endpoint for the plugin's SQLite databases.
/// Toggleable in the Expert GUI, default off. Off means 404 for both GET and POST.
/// </summary>
[ApiController]
[Route("Plugins/SubdlSync")]
public class ScribeDatabaseController : ControllerBase
{
    private readonly ILogger<ScribeDatabaseController> _logger;

    /// <summary>
    /// Test hook: allows unit tests to supply a plugin instance without spinning up Jellyfin.
    /// Production code leaves this null and uses <see cref="Plugin.Instance"/>.
    /// </summary>
    internal static Plugin? TestPlugin { get; set; }

    public ScribeDatabaseController(ILogger<ScribeDatabaseController> logger)
    {
        _logger = logger;
    }

    private static Plugin? ResolvePlugin() => TestPlugin ?? Plugin.Instance;

    private static readonly HashSet<string> AllowedReadStarts = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "WITH", "PRAGMA", "EXPLAIN"
    };

    private static readonly HashSet<string> AllowedWriteStarts = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT", "UPDATE", "DELETE"
    };

    private static readonly HashSet<string> ForbiddenWriteStarts = new(StringComparer.OrdinalIgnoreCase)
    {
        "CREATE", "DROP", "ALTER", "VACUUM", "REINDEX", "ATTACH", "DETACH"
    };

    private const int RowLimit = 500;
    private const int CommandTimeoutSeconds = 15;

    private static readonly Dictionary<string, string> AllowedDbs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["main"] = "sub-scribe.sqlite",
        ["reports"] = "sub-scribe-reports.sqlite",
        ["search-cache"] = "api-search-cache.sqlite",
        ["audio-fit"] = "audio-fit.sqlite"
    };

    /// <summary>
    /// LG-23: read one statement from one of the plugin's SQLite databases.
    /// Allowed first keywords (after comments/whitespace, case-insensitive): SELECT, WITH, PRAGMA, EXPLAIN.
    /// Exactly one statement; rows are capped at 500 and <c>truncated</c> is set when the cap is hit.
    /// </summary>
    [Authorize]
    [HttpGet("Database")]
    public async Task<IActionResult> Query([FromQuery] string db, [FromQuery] string sql)
    {
        var plugin = ResolvePlugin();
        if (plugin == null)
        {
            return StatusCode(503, new { error = "Plugin instance not available" });
        }

        if (!plugin.Configuration.DatabaseConsoleEnabled)
        {
            return NotFound(new { error = "database console is disabled (LG-23)" });
        }

        if (!TryResolveDbPath(db, plugin.DataFolderPath, out var dbPath, out var error))
        {
            return BadRequest(new { error });
        }

        if (!TryValidateSingleStatement(sql, out var firstKeyword, out error))
        {
            return BadRequest(new { error });
        }

        if (!AllowedReadStarts.Contains(firstKeyword))
        {
            return BadRequest(new { error = $"read-only endpoint does not allow '{firstKeyword}'" });
        }

        try
        {
            var result = await ExecuteReadAsync(db, dbPath, sql).ConfigureAwait(false);
            return Ok(result);
        }
        catch (SqliteException ex)
        {
            _logger.LogError(ex, "[Sub Scribe] database console read failed");
            return BadRequest(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Sub Scribe] database console read failed");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// LG-23: write one statement into one of the plugin's SQLite databases.
    /// Body JSON: { "db": "&lt;name&gt;", "sql": "&lt;statement&gt;", "params": [ ... ] } (params optional).
    /// Allowed first keywords: INSERT, UPDATE, DELETE. No DDL, no ATTACH/DETACH, no PRAGMA writes.
    /// </summary>
    [Authorize]
    [HttpPost("Database")]
    public async Task<IActionResult> Execute([FromBody] DatabaseConsoleRequest request)
    {
        var plugin = ResolvePlugin();
        if (plugin == null)
        {
            return StatusCode(503, new { error = "Plugin instance not available" });
        }

        if (!plugin.Configuration.DatabaseConsoleEnabled)
        {
            return NotFound(new { error = "database console is disabled (LG-23)" });
        }

        if (request == null || string.IsNullOrWhiteSpace(request.Db) || string.IsNullOrWhiteSpace(request.Sql))
        {
            return BadRequest(new { error = "db and sql are required" });
        }

        if (!TryResolveDbPath(request.Db, plugin.DataFolderPath, out var dbPath, out var error))
        {
            return BadRequest(new { error });
        }

        if (!TryValidateSingleStatement(request.Sql, out var firstKeyword, out error))
        {
            return BadRequest(new { error });
        }

        if (ForbiddenWriteStarts.Contains(firstKeyword))
        {
            return BadRequest(new { error = $"write endpoint forbids '{firstKeyword}'" });
        }

        if (!AllowedWriteStarts.Contains(firstKeyword))
        {
            return BadRequest(new { error = $"write endpoint only allows INSERT/UPDATE/DELETE, not '{firstKeyword}'" });
        }

        try
        {
            var rowsAffected = await ExecuteWriteAsync(dbPath, request.Sql, request.Params ?? new List<JsonElement>()).ConfigureAwait(false);
            Pipeline.LogUtil.Normal(
                _logger,
                "[Sub Scribe-DB] write {Db}: {RowsAffected} row(s)",
                request.Db,
                rowsAffected);
            return Ok(new DatabaseConsoleResponse
            {
                Db = request.Db,
                Columns = new List<string>(),
                Rows = new List<List<object?>>(),
                RowsAffected = rowsAffected,
                Truncated = false
            });
        }
        catch (SqliteException ex)
        {
            _logger.LogError(ex, "[Sub Scribe] database console write failed");
            return BadRequest(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Sub Scribe] database console write failed");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    private static bool TryResolveDbPath(string db, string dataFolder, out string dbPath, out string error)
    {
        dbPath = string.Empty;
        if (string.IsNullOrWhiteSpace(db))
        {
            error = "db name is required";
            return false;
        }

        if (db.Contains('/', StringComparison.Ordinal)
            || db.Contains('\\', StringComparison.Ordinal)
            || db.Contains("..", StringComparison.Ordinal))
        {
            error = "invalid db name";
            return false;
        }

        if (!AllowedDbs.TryGetValue(db, out var fileName))
        {
            error = $"unknown db '{db}'";
            return false;
        }

        dbPath = Path.Combine(dataFolder, fileName);
        error = string.Empty;
        return true;
    }

    private static bool TryValidateSingleStatement(string sql, out string firstKeyword, out string error)
    {
        firstKeyword = string.Empty;
        if (string.IsNullOrWhiteSpace(sql))
        {
            error = "sql is empty";
            return false;
        }

        var normalized = NormalizeSql(sql);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            error = "sql contains only comments/whitespace";
            return false;
        }

        // Reject any statement separator that would introduce a second statement.
        if (normalized.AsSpan().IndexOf(';') >= 0)
        {
            error = "only one statement is allowed";
            return false;
        }

        var token = ExtractFirstToken(normalized);
        if (string.IsNullOrEmpty(token))
        {
            error = "could not extract sql keyword";
            return false;
        }

        firstKeyword = token;
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// Removes SQL comments and collapses whitespace so the first real token can be inspected safely.
    /// </summary>
    private static string NormalizeSql(string sql)
    {
        var sb = new StringBuilder(sql.Length);
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                // Line comment: skip to end of line.
                while (i < sql.Length && sql[i] != '\n')
                {
                    i++;
                }
                continue;
            }

            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                // Block comment: skip to closing */.
                i += 2;
                while (i < sql.Length - 1 && !(sql[i] == '*' && sql[i + 1] == '/'))
                {
                    i++;
                }

                i += 2;
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    private static string ExtractFirstToken(string sql)
    {
        int i = 0;
        while (i < sql.Length && char.IsWhiteSpace(sql[i]))
        {
            i++;
        }

        if (i >= sql.Length)
        {
            return string.Empty;
        }

        int start = i;
        while (i < sql.Length && (char.IsLetter(sql[i]) || sql[i] == '_'))
        {
            i++;
        }

        return i > start ? sql.Substring(start, i - start) : string.Empty;
    }

    private async Task<DatabaseConsoleResponse> ExecuteReadAsync(string dbName, string dbPath, string sql)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly
        };

        var response = new DatabaseConsoleResponse
        {
            Db = dbName,
            Columns = new List<string>(),
            Rows = new List<List<object?>>(),
            RowsAffected = 0,
            Truncated = false
        };

        using var connection = new SqliteConnection(builder.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        using var command = new SqliteCommand(sql, connection)
        {
            CommandTimeout = CommandTimeoutSeconds
        };
        using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        var fieldCount = reader.FieldCount;
        for (int i = 0; i < fieldCount; i++)
        {
            response.Columns.Add(reader.GetName(i));
        }

        int rowCount = 0;
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            if (rowCount >= RowLimit)
            {
                response.Truncated = true;
                break;
            }

            var row = new List<object?>(fieldCount);
            for (int i = 0; i < fieldCount; i++)
            {
                row.Add(await ReadValueAsync(reader, i).ConfigureAwait(false));
            }

            response.Rows.Add(row);
            rowCount++;
        }

        return response;
    }

    private static async Task<object?> ReadValueAsync(SqliteDataReader reader, int ordinal)
    {
        if (await reader.IsDBNullAsync(ordinal).ConfigureAwait(false))
        {
            return null;
        }

        var fieldType = reader.GetFieldType(ordinal);
        if (fieldType == typeof(byte[]))
        {
            var bytes = (byte[])reader.GetValue(ordinal);
            return Convert.ToBase64String(bytes);
        }

        // For JSON-friendly output, return the raw value. Strings, numbers, DateTime etc. serialize fine.
        return reader.GetValue(ordinal);
    }

    private static async Task<int> ExecuteWriteAsync(string dbPath, string sql, List<JsonElement> parameters)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate
        };

        using var connection = new SqliteConnection(builder.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync().ConfigureAwait(false);
        using var command = new SqliteCommand(sql, connection, transaction)
        {
            CommandTimeout = CommandTimeoutSeconds
        };

        for (int i = 0; i < parameters.Count; i++)
        {
            var param = new SqliteParameter
            {
                ParameterName = $"@p{i}",
                Value = ConvertJsonParameter(parameters[i])
            };
            command.Parameters.Add(param);
        }

        var rowsAffected = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        await transaction.CommitAsync().ConfigureAwait(false);
        return rowsAffected;
    }

    private static object? ConvertJsonParameter(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Null => DBNull.Value,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => element.TryGetInt64(out long l) ? l : element.GetDouble(),
            JsonValueKind.String => element.GetString(),
            _ => element.GetRawText()
        };
    }

    /// <summary>
    /// POST body for the database console.
    /// </summary>
    public sealed class DatabaseConsoleRequest
    {
        /// <summary>Database name from the allowed list.</summary>
        public string Db { get; set; } = string.Empty;

        /// <summary>Single SQL statement.</summary>
        public string Sql { get; set; } = string.Empty;

        /// <summary>Optional positional parameters (mapped to @p0, @p1, …).</summary>
        public List<JsonElement> Params { get; set; } = new();
    }

    /// <summary>
    /// Response shape shared by GET and POST.
    /// </summary>
    public sealed class DatabaseConsoleResponse
    {
        /// <summary>Database name that was queried.</summary>
        public string Db { get; set; } = string.Empty;

        /// <summary>Column names.</summary>
        public List<string> Columns { get; set; } = new();

        /// <summary>Rows. NULL is null, BLOBs are Base64 strings.</summary>
        public List<List<object?>> Rows { get; set; } = new();

        /// <summary>For POST: rows affected. For GET: 0.</summary>
        public int RowsAffected { get; set; }

        /// <summary>True when the row limit was reached.</summary>
        public bool Truncated { get; set; }
    }
}
