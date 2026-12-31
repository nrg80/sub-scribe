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
using System.Linq;

namespace Jellyfin.Plugin.SubScribe.Sources;

/// <summary>
/// ST-27: the loaded settings of ONE source — the values of its own file, read through
/// its own declaration, with the reading helpers an engine needs (text, secret, number,
/// switch, address — each with a default).
/// <para>
/// The state "not configured" is a RESULT and not an exception: a missing file yields
/// empty values and <see cref="Problem"/> = null (the defaults apply); an unreadable or broken
/// file yields <see cref="Problem"/> in plain text, <see cref="IsConfigured"/> = false and nothing
/// else. The caller then decides about THIS one source; the others keep running, because every
/// source reads its own file (ST-27).
/// </para>
/// </summary>
public sealed class SourceSettings
{
    private readonly Dictionary<string, string> _stored;
    private readonly Dictionary<string, SourceField> _fields;

    /// <summary>
    /// Initializes a new instance of the <see cref="SourceSettings"/> class.
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <param name="schema">The declared fields of this source (order = declaration order).</param>
    /// <param name="stored">The stored values as text; empty when there is no file.</param>
    /// <param name="problem">The plain-text note why the file does not apply — or null.</param>
    /// <param name="path">The file's path, or null when no data folder is known.</param>
    public SourceSettings(
        string key,
        IReadOnlyList<SourceField> schema,
        IReadOnlyDictionary<string, string>? stored,
        string? problem,
        string? path)
    {
        Key = key ?? string.Empty;
        Schema = schema ?? Array.Empty<SourceField>();
        _stored = stored is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(stored, StringComparer.Ordinal);
        Problem = string.IsNullOrWhiteSpace(problem) ? null : problem;
        Path = path;
        _fields = Schema.ToDictionary(f => f.Key, f => f, StringComparer.Ordinal);
    }

    /// <summary>Gets the source key that these settings belong to.</summary>
    public string Key { get; }

    /// <summary>Gets the declared fields of this source.</summary>
    public IReadOnlyList<SourceField> Schema { get; }

    /// <summary>Gets the file that was read from (null when no data folder is known).</summary>
    public string? Path { get; }

    /// <summary>
    /// Gets the plain-text note why this source counts as NOT configured — or null when the
    /// file is missing (then the defaults apply) or could be read.
    /// </summary>
    public string? Problem { get; }

    /// <summary>Gets a value indicating whether this source may take part (its file is usable).</summary>
    public bool IsConfigured => Problem is null;

    /// <summary>Gets the stored values as text — only what the file actually carries.</summary>
    public IReadOnlyDictionary<string, string> Stored => _stored;

    /// <summary>
    /// ST-27: does this file carry this field? (An empty value does not count — it is "not set".)
    /// </summary>
    /// <param name="key">The field key.</param>
    /// <returns>True when a non-empty value is stored.</returns>
    public bool Has(string key)
        => _stored.TryGetValue(key, out string? value) && value.Length > 0;

    /// <summary>ST-27: a text field, with its default when nothing is stored.</summary>
    /// <param name="key">The field key.</param>
    /// <returns>The effective value.</returns>
    public string Text(string key)
        => _stored.TryGetValue(key, out string? value) && value.Length > 0
            ? value
            : Field(key)?.Default ?? string.Empty;

    /// <summary>
    /// ST-27: a secret. There is no default — a secret that nobody entered is
    /// empty and not, say, "the value from the source text".
    /// </summary>
    /// <param name="key">The field key.</param>
    /// <returns>The stored value, or empty.</returns>
    public string Secret(string key)
        => _stored.TryGetValue(key, out string? value) ? value : string.Empty;

    /// <summary>ST-27: a number, with its default (0 when neither value nor default is a number).</summary>
    /// <param name="key">The field key.</param>
    /// <returns>The effective value.</returns>
    public double Number(string key)
        => double.TryParse(Text(key), NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ? number : 0;

    /// <summary>
    /// ST-27: a switch, with its default. What is stored is "true"/"false"; <c>1</c>/<c>0</c> and
    /// <c>an</c>/<c>aus</c> are read as well, so that a hand-written file does not silently
    /// count as "off".
    /// </summary>
    /// <param name="key">The field key.</param>
    /// <returns>The effective value.</returns>
    public bool Switch(string key)
    {
        string roh = Text(key).Trim();
        if (roh.Length == 0)
        {
            return false;
        }

        if (bool.TryParse(roh, out bool an))
        {
            return an;
        }

        return roh is "1" || string.Equals(roh, "an", StringComparison.OrdinalIgnoreCase)
            || string.Equals(roh, "yes", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// ST-27: an address, with its default. A trailing slash is dropped, so that two
    /// spellings of the same address do not count as two addresses.
    /// </summary>
    /// <param name="key">The field key.</param>
    /// <returns>The effective address, without a trailing slash.</returns>
    public string Url(string key) => Text(key).TrimEnd('/');

    /// <summary>ST-27: a field's declaration, or null when this source does not declare it.</summary>
    /// <param name="key">The field key.</param>
    /// <returns>The declaration.</returns>
    public SourceField? Field(string key)
        => _fields.TryGetValue(key, out SourceField? field) ? field : null;

    /// <summary>
    /// ST-27: settings without a file — the defaults apply, nothing is stored. That is the
    /// state of a run that was handed no data folder (and the one of a fresh installation
    /// before the import has written).
    /// </summary>
    /// <param name="key">The source key.</param>
    /// <param name="schema">The declared fields.</param>
    /// <param name="path">The path that would apply — or null.</param>
    /// <returns>The empty settings.</returns>
    public static SourceSettings Empty(string key, IReadOnlyList<SourceField> schema, string? path = null)
        => new(key, schema, null, null, path);
}
