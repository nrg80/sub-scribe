// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (c) 2026 Sub Scribe contributors

using System;
using System.Text;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// F-M969: macht aus einem fremden Text eine einzige Protokollzeile. Dateinamen kommen von der
/// Platte und aus fremden Antworten; ein Zeilenumbruch darin wuerde einen zweiten, erfundenen
/// Eintrag erzeugen (CodeQL <c>cs/log-forging</c>). Steuerzeichen werden zu Leerzeichen, die Laenge
/// bleibt begrenzt.
/// </summary>
public static class LogSafe
{
    /// <summary>Laengste durchgereichte Zeichenkette in einer Protokollzeile.</summary>
    public const int MaxLength = 300;

    /// <summary>Entschaerft einen fremden Text fuer eine Protokollzeile.</summary>
    /// <param name="value">Der fremde Text.</param>
    /// <returns>Eine Zeile ohne Steuerzeichen, hoechstens <see cref="MaxLength"/> Zeichen.</returns>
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

            // F-M970: Zeilentrenner (U+2028/U+2029) und Bidi-Steuerzeichen brechen in manchen
            // Protokollansichten ebenfalls um bzw. stellen den Text verdreht dar.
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
