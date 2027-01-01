// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version.
//
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.SubScribe.Pipeline;
using Jellyfin.Plugin.SubScribe.Sources;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Configuration;

/// <summary>
/// CF-15: every setting that is written names itself — which file, which field,
/// which value before and after.
/// <para>
/// Operator request 25.11.2026: "Maybe that should go into debug. Which config is changed when". The occasion
/// was a question that could not be answered from the logs: at 12:15:23 the
/// upload task judged "no source has upload on", 32 seconds later the cycle ran — because in the
/// meantime something had been saved. Without one line per write it cannot be
/// decided afterwards whether a switch was read wrongly or the operator had just changed it.
/// </para>
/// <para>
/// CF-15 (operator instruction 25.11.2026: "Passwords and api keys maybe not into the log
/// now, not even as debug"): the line contains ONLY the value of switches, numbers and
/// selections. Every string — password, key, address, path, library name — appears as
/// "set" or "empty", without length and without an excerpt. Changed means changed: if a different value
/// stands there than before, the line says "set -> set (new)", so that an exchanged key does not
/// look like "nothing happened".
/// </para>
/// </summary>
public static class SettingsChangeLog
{
    /// <summary>
    /// CF-15: one line for a changed field of the source file. Unchanged fields stay silent, so that
    /// a save without a change costs no line.
    /// </summary>
    /// <param name="logger">The plugin's logger.</param>
    /// <param name="sourceKey">The source key, e.g. <c>subdl</c>.</param>
    /// <param name="field">The field as the source declares it (its kind decides the display).</param>
    /// <param name="oldValue">The value that stood in the file, or null.</param>
    /// <param name="newValue">The value that now stands in the file.</param>
    /// <param name="mode">
    /// The LogMode against which the line runs; null means: ask the plugin's running mode
    /// (the test bench passes it in, because there is no plugin instance there).
    /// </param>
    public static void SourceField(ILogger? logger, string sourceKey, SourceField field, string? oldValue, string newValue, LogLevelMode? mode = null)
    {
        if (logger is null || field is null)
        {
            return;
        }

        if (string.Equals(oldValue ?? string.Empty, newValue ?? string.Empty, StringComparison.Ordinal))
        {
            return;
        }

        string previous = Anzeige(field.Kind, oldValue);
        string fresh = Anzeige(field.Kind, newValue);
        if (string.Equals(previous, fresh, StringComparison.Ordinal))
        {
            fresh += " (neu)";
        }

        // LG-01/CF-15: a detail line — it stands at Information, so that the server level never
        // has to be raised, and it appears as soon as the plugin mode is Debug. The marker "[D]"
        // is set by LogUtil.
        RowText(logger, mode, "[Sub Scribe] setting written: {Source}/{Field} {Old} -> {New}", sourceKey, field.Key, previous, fresh);
    }

    /// <summary>
    /// CF-15: the lines for a written plugin settings object — one per changed
    /// property value, comparisons in the order of the properties.
    /// </summary>
    /// <param name="logger">The plugin's logger.</param>
    /// <param name="before">The state before writing, or null on the first write.</param>
    /// <param name="after">The state that now applies.</param>
    /// <param name="mode">The LogMode; null means: ask the plugin's running mode.</param>
    public static void PluginSettings(ILogger? logger, PluginConfiguration? before, PluginConfiguration? after, LogLevelMode? mode = null)
    {
        if (logger is null || after is null)
        {
            return;
        }

        foreach (PropertyInfo eigenschaft in typeof(PluginConfiguration)
                     .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                     .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
                     .OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            object? previous;
            object? fresh;
            try
            {
                previous = before is null ? null : eigenschaft.GetValue(before);
                fresh = eigenschaft.GetValue(after);
            }
            catch (TargetInvocationException)
            {
                continue;
            }

            if (SameValue(previous, fresh))
            {
                continue;
            }

            string displayPrevious = Anzeige(eigenschaft.Name, previous);
            string displayFresh = Anzeige(eigenschaft.Name, fresh);
            if (string.Equals(displayPrevious, displayFresh, StringComparison.Ordinal))
            {
                displayFresh += " (neu)";
            }

            RowText(logger, mode, "[Sub Scribe] setting written: {Property} {Old} -> {New}", eigenschaft.Name, displayPrevious, displayFresh);
        }
    }

    private static string CountItems(IEnumerable row)
    {
        int n = 0;
        foreach (object? _ in row)
        {
            n++;
        }

        return n.ToString(CultureInfo.InvariantCulture) + " value(s)";
    }

    private static void RowText(ILogger logger, LogLevelMode? mode, string template, params object?[] args)
    {
        if (mode is null)
        {
            LogUtil.Detail(logger, template, args);
            return;
        }

        LogUtil.Detail(mode.Value, logger, template, args);
    }

    private static string Anzeige(SourceFieldKind art, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "(nichts)";
        }

        return art switch
        {
            SourceFieldKind.Switch or SourceFieldKind.Number or SourceFieldKind.Choice => value,
            _ => "set",
        };
    }

    /// <summary>
    /// SR-44: the plugin settings whose VALUE may stand in the log.
    /// <para>
    /// Operator finding 01.12.2026: "Why is the endpoint order different again from how I
    /// set it" — the answer could not be given, because every string was logged as "set".
    /// An order is no secret; it must stand in the log, otherwise a change cannot be
    /// proven. What does NOT stand here (keys, accounts, passwords,
    /// tokens) stays at "set".
    /// </para>
    /// </summary>
    private static readonly HashSet<string> ValueVisible = new(StringComparer.Ordinal)
    {
        "SourceOrderList", "DownloadOrder", "DownloadLanguages", "RandomDailyTime", "RandomWeeklyTime",
        "RandomMonthlyTime", "RandomMonthlyDay", "RandomPruneTime", "RandomOshashTime"
    };

    private static string Anzeige(string name, object? value)
    {
        if (value is string text && ValueVisible.Contains(name))
        {
            return text.Length == 0 ? "leer" : "\"" + text + "\"";
        }

        return Anzeige(value);
    }

    private static string Anzeige(object? value) => value switch
    {
        null => "(nichts)",
        bool b => b ? "true" : "false",
        Enum e => e.ToString(),
        string s => s.Length == 0 ? "leer" : "gesetzt",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        IEnumerable row => CountItems(row),
        _ => "set",
    };

    private static bool SameValue(object? previous, object? fresh)
    {
        if (previous is null || fresh is null)
        {
            return previous is null && fresh is null;
        }

        if (previous is string a && fresh is string b)
        {
            return string.Equals(a, b, StringComparison.Ordinal);
        }

        if (previous is IEnumerable x && fresh is IEnumerable y)
        {
            return CountItems(x) == CountItems(y);
        }

        return previous.Equals(fresh);
    }
}
