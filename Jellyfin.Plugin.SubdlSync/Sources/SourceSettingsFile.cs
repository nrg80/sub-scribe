// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version. Sub Scribe is distributed WITHOUT ANY WARRANTY;
// without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
// PARTICULAR PURPOSE. See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources;

/// <summary>
/// ST-27: the ONE small shared helper for the settings files of the sources. It knows the
/// path, the reading (missing file = empty values), the atomic write (temporary file + move),
/// the permissions (0600) and the defaults of a declaration — nothing else.
/// <para>
/// WHY THE RULES STAND HERE AND NOT THREE TIMES. Three engines, three files: if the writing lay in
/// every engine, there would be three versions of "atomic" and three chances to write a file half way.
/// The 0600 permissions are no decoration — the file carries accesses (SubDL API key), and the
/// data folder of a Jellyfin server is not necessarily readable by the service alone.
/// </para>
/// <para>
/// WHY A BROKEN FILE HITS ONLY ONE SOURCE. <see cref="Load"/> never throws. It returns either
/// values or a plain-text note; the caller makes "this source is not configured" out of it.
/// The other sources read their own files and notice nothing of it.
/// </para>
/// </summary>
public static class SourceSettingsFile
{
    /// <summary>The subfolder in the data folder in which the files of the sources live.</summary>
    public const string FolderName = "sources";

    /// <summary>The shape of the file. Stands in the file as <c>schema</c>; another number does not count.</summary>
    public const int SchemaVersion = 1;

    /// <summary>ST-27: the same number as text — it stands in the name of the takeover mark (<c>.seed-1</c>).</summary>
    public const string SchemaNumber = "1";

    /// <summary>The extension of the files.</summary>
    public const string Extension = ".json";

    /// <summary>ST-27: the folder of the source settings in a data folder.</summary>
    /// <param name="dataDir">The data folder of the plugin.</param>
    /// <returns>The folder <c>&lt;data folder&gt;/sources</c>.</returns>
    public static string DirIn(string dataDir) => Path.Combine(dataDir, FolderName);

    /// <summary>
    /// ST-27: the file of ONE source — <c>&lt;data folder&gt;/sources/&lt;key&gt;.json</c>. The key
    /// is checked so that no path can lead out of it and two sources never get the same file.
    /// </summary>
    /// <param name="dataDir">The data folder of the plugin.</param>
    /// <param name="key">The source key.</param>
    /// <returns>The full path of the file.</returns>
    /// <exception cref="ArgumentException">The key is empty or carries characters that are not part of a key.</exception>
    public static string PathIn(string dataDir, string key)
    {
        if (!IsSafeKey(key))
        {
            throw new ArgumentException("not a source key: '" + (key ?? string.Empty) + "'", nameof(key));
        }

        return Path.Combine(DirIn(dataDir), key + Extension);
    }

    /// <summary>ST-27: is the key usable as a file name (letters, digits, <c>-</c>, <c>_</c>)?</summary>
    /// <param name="key">The source key.</param>
    /// <returns>True when it is admissible as a file name.</returns>
    public static bool IsSafeKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 64)
        {
            return false;
        }

        foreach (char c in key)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// ST-27: reads the file of a source. If it is missing, the values are empty and the defaults apply; if
    /// it is unreadable, broken or belongs to another source, the reason stands in plain text in
    /// <see cref="SourceSettings.Problem"/> — nothing is ever thrown.
    /// </summary>
    /// <param name="dataDir">The data folder of the plugin (null/empty = no folder: empty values).</param>
    /// <param name="key">The source key.</param>
    /// <param name="schema">The declared fields of this source.</param>
    /// <param name="logger">
    /// ST-34: the logger that reports a READ ERROR. Until ST-27 an unreadable file was silent — the
    /// note stood only in the endpoint's answer, and in the log a broken source file looked like an
    /// unconfigured source.
    /// </param>
    /// <returns>The settings of this source.</returns>
    public static SourceSettings Load(
        string? dataDir, string key, IReadOnlyList<SourceField> schema, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            return SourceSettings.Empty(key, schema);
        }

        string path = PathIn(dataDir, key);
        if (!File.Exists(path))
        {
            return SourceSettings.Empty(key, schema, path);
        }

        try
        {
            string text = File.ReadAllText(path);
            using JsonDocument doc = JsonDocument.Parse(text);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Broken(key, schema, path, logger, "the file is not a JSON object");
            }

            if (!root.TryGetProperty("schema", out JsonElement schemaElement)
                || !schemaElement.TryGetInt32(out int readCounts))
            {
                return Broken(key, schema, path, logger, "the file does not name a schema number");
            }

            if (readCounts != SchemaVersion)
            {
                return Broken(key, schema, path, logger, "Schema " + readCounts.ToString(CultureInfo.InvariantCulture)
                    + " instead of " + SchemaVersion.ToString(CultureInfo.InvariantCulture));
            }

            if (!root.TryGetProperty("key", out JsonElement keyElement)
                || keyElement.ValueKind != JsonValueKind.String)
            {
                return Broken(key, schema, path, logger, "the file does not name its source key");
            }

            string fileKey = keyElement.GetString() ?? string.Empty;
            if (!string.Equals(fileKey, key, StringComparison.Ordinal))
            {
                // Two sources must never use the same file: a copied file does not count.
                return Broken(key, schema, path, logger, "the file belongs to source '" + fileKey + "'");
            }

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (SourceField field in schema)
            {
                if (!root.TryGetProperty(field.Key, out JsonElement element))
                {
                    continue;
                }

                string? value = AsText(element);
                if (value is null)
                {
                    return Broken(key, schema, path, logger, "field '" + field.Key + "' has no simple form");
                }

                values[field.Key] = value;
            }

            return new SourceSettings(key, schema, values, null, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // The note names kind and reason, NEVER the content: a message about a file with
            // accesses must not carry an access (a JsonException line can quote text).
            return Broken(key, schema, path, logger, "the file is not readable (" + ex.GetType().Name + ")");
        }
    }

    /// <summary>
    /// ST-27: writes the values of ONE source — atomically (temporary file in the same folder, then
    /// a move) and with 0600 permissions. Other files are not touched.
    /// </summary>
    /// <param name="dataDir">The data folder of the plugin.</param>
    /// <param name="key">The source key.</param>
    /// <param name="schema">The declared fields — their order is the order in the file.</param>
    /// <param name="values">The values to write as text; missing fields are not written.</param>
    /// <returns>The path of the written file.</returns>
    public static string Save(
        string dataDir, string key, IReadOnlyList<SourceField> schema, IReadOnlyDictionary<string, string> values)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(values);

        string path = PathIn(dataDir, key);
        string folder = DirIn(dataDir);
        Directory.CreateDirectory(folder);
        RestrictFolderToOwner(folder);

        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["schema"] = SchemaVersion,
            ["key"] = key,
        };

        foreach (SourceField field in schema)
        {
            if (!values.TryGetValue(field.Key, out string? roh))
            {
                continue;
            }

            // An empty secret is NO value — it is not written, so that "not set"
            // does not stand in the file as an empty entry.
            if (field.IsSecret && string.IsNullOrEmpty(roh))
            {
                continue;
            }

            payload[field.Key] = Typed(field, roh);
        }

        string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(payload, SerializerOptions));
            RestrictToOwner(tmp);
            File.Move(tmp, path, overwrite: true);
            RestrictToOwner(path);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }
        }

        return path;
    }

    /// <summary>
    /// ST-27: the defaults of a declaration as a value map — the basis of the takeover on the first
    /// start. A secret carries no default and therefore does not stand in it.
    /// </summary>
    /// <param name="schema">The declared fields.</param>
    /// <returns>Field name → default.</returns>
    public static Dictionary<string, string> Defaults(IReadOnlyList<SourceField> schema)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (SourceField field in schema ?? Array.Empty<SourceField>())
        {
            if (!field.IsSecret)
            {
                values[field.Key] = field.Default;
            }
        }

        return values;
    }

    /// <summary>
    /// ST-28: reads ONE boolean field (a switch) from the file of a source, WITHOUT knowing its declaration.
    /// Needed because the direction switches of a source are asked at places that do not have the
    /// schema of that source at hand (tasks, endpoint filters, flow control).
    /// <para>
    /// The same conditions as <see cref="Load"/>: schema number, source key, safe shape. Everything
    /// else — no file, no field, a foreign value, a broken file — yields <c>null</c>, that is
    /// "the file says nothing". Nothing is ever thrown, and nothing is read but this one field.
    /// </para>
    /// </summary>
    /// <param name="dataDir">The data folder of the plugin (null/empty = no folder: null).</param>
    /// <param name="key">The source key.</param>
    /// <param name="fieldKey">The field name of the switch.</param>
    /// <returns>The stored boolean, or null.</returns>
    public static bool? ReadFlag(string? dataDir, string key, string fieldKey)
    {
        if (string.IsNullOrWhiteSpace(dataDir) || string.IsNullOrWhiteSpace(key)
            || string.IsNullOrWhiteSpace(fieldKey) || !IsSafeKey(key))
        {
            return null;
        }

        string path = PathIn(dataDir, key);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("schema", out JsonElement schemaElement)
                || !schemaElement.TryGetInt32(out int readCounts)
                || readCounts != SchemaVersion
                || !root.TryGetProperty("key", out JsonElement keyElement)
                || keyElement.ValueKind != JsonValueKind.String
                || !string.Equals(keyElement.GetString(), key, StringComparison.Ordinal)
                || !root.TryGetProperty(fieldKey, out JsonElement flag))
            {
                return null;
            }

            return flag.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,

                // A switch stored as text ("true"/"false") also counts — the file is readable by hand,
                // and an editor should not break it because of that.
                JsonValueKind.String => bool.TryParse(flag.GetString(), out bool als)
                    ? als
                    : (bool?)null,
                _ => null,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// ST-27: sets the permissions of the folder to 0700 — only the owner enters it. 0600 would be
    /// wrong here: without the execute permission nobody gets to the files inside.
    /// </summary>
    /// <param name="path">The folder.</param>
    public static void RestrictFolderToOwner(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // See RestrictToOwner: saving must not fail because of it.
        }
    }

    /// <summary>ST-27: sets the permissions of a file to 0600 (only the owner reads and writes).</summary>
    /// <param name="path">The file or the folder.</param>
    public static void RestrictToOwner(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // No reason to let saving fail: the file is written. The caller
            // can check the permissions (the suite does).
        }
    }

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
    };

    /// <summary>ST-27: a value in the shape of its kind — switch as true/false, number as a number, otherwise text.</summary>
    private static object Typed(SourceField field, string roh) => field.Kind switch
    {
        SourceFieldKind.Switch => string.Equals(roh, "true", StringComparison.OrdinalIgnoreCase)
            || roh == "1"
            || string.Equals(roh, "an", StringComparison.OrdinalIgnoreCase),
        SourceFieldKind.Number => decimal.TryParse(roh, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number)
            ? (object)number
            : 0m,
        _ => roh,
    };

    /// <summary>ST-27: a JSON value as text — objects and lists are not a setting value.</summary>
    private static string? AsText(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString() ?? string.Empty,
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Number => element.GetRawText(),
        JsonValueKind.Null => string.Empty,
        _ => null,
    };

    /// <summary>
    /// ST-34: an unreadable file — the plain-text reason goes into the settings, into a log line and
    /// into the counter of this source. The line names source and reason, NEVER a value from the file.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <param name="schema">The declared fields.</param>
    /// <param name="path">The path of the file.</param>
    /// <param name="logger">The logger, or null.</param>
    /// <param name="reason">The plain-text reason.</param>
    /// <returns>The settings with a note.</returns>
    private static SourceSettings Broken(
        string key, IReadOnlyList<SourceField> schema, string path, ILogger? logger, string reason)
    {
        logger?.LogWarning(
            "[Sub Scribe] sources/{Key}: {Reason} — this source counts as not configured, the others keep running.",
            key,
            reason);
        SourceTraffic.NoteConfigFault(key, reason);
        return new(key, schema, null, reason, path);
    }
}
