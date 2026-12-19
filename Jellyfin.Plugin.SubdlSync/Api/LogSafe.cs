// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (c) 2026 Sub Scribe contributors

using System;
using System.Text;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// F-M969: turns foreign text into a single log line. File names come from the
/// disk and from foreign responses; a line break inside one would create a second, invented
/// entry (CodeQL <c>cs/log-forging</c>). Control characters become spaces, the length
/// stays bounded.
/// </summary>
public static class LogSafe
{
    /// <summary>Longest pass-through string in a log line.</summary>
    public const int MaxLength = 300;

    /// <summary>Sanitises foreign text for a log line.</summary>
    /// <param name="value">The foreign text.</param>
    /// <returns>One line without control characters, at most <see cref="MaxLength"/> characters.</returns>
    public static string Line(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Min(value.Length, MaxLength));
        foreach (char c in value)
        {
            if (sb.Length >= MaxLength)
            {
                sb.Append('…');
                break;
            }

            // F-M970: line separators (U+2028/U+2029) and bidi control characters also break
            // in some log views or render the text reversed.
            sb.Append(IsUnsafe(c) ? ' ' : c);
        }

        return sb.ToString();
    }

    private static bool IsUnsafe(char c)
    {
        if (char.IsControl(c))
        {
            return true;
        }

        return c is '\u2028' or '\u2029'
            or >= '\u202A' and <= '\u202E'
            or >= '\u2066' and <= '\u2069';
    }
}
