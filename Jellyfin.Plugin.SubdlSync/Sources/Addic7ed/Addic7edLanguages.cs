// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it under the terms of the
// GNU General Public License as published by the Free Software Foundation, either version 3 of the
// License, or (at your option) any later version. Sub Scribe is distributed WITHOUT ANY WARRANTY;
// without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.SubScribe.Language;

namespace Jellyfin.Plugin.SubScribe.Sources.Addic7ed;

/// <summary>
/// F-M1126: the languages of addic7ed.com. The site carries them as NUMBERS — the filter field of its
/// season table and in the path of an episode page.
/// <para>
/// MEASURED 20.12.2026: the table stands in the page itself
/// (<c>&lt;option value="11"&gt;German&lt;/option&gt;</c>, 66 entries) and only the number is accepted.
/// A text code in the same place is answered with HTTP 200 and the whole list in ALL languages
/// (<c>/serie/…/1/1/de</c> and <c>/serie/…/1/1/999</c> both deliver 39 rows, every language) — no
/// error, no 404. That is why <see cref="ToSite"/> returns the ID and why the engine checks the
/// language of EVERY row instead of trusting the answer.
/// </para>
/// <para>
/// The names are kept as the site prints them, because a row prints the name and the download page
/// carries it in its file name. <c>All</c> (<c>0</c>) is no language and stays out — it would ask for
/// every language at once.
/// </para>
/// </summary>
public static class Addic7edLanguages
{
    /// <summary>Site id, the site's spelling and the house code (ISO 639-2/T).</summary>
    private static readonly (int Id, string Site, string Code)[] Rows =
    {
        (1, "English", "ENG"),
        (4, "Spanish", "SPA"),
        (5, "Spanish (Spain)", "SPA"),
        (6, "Spanish (Latin America)", "SPA"),
        (7, "Italian", "ITA"),
        (8, "French", "FRA"),
        (9, "Portuguese", "POR"),
        (10, "Portuguese (Brazilian)", "POR"),
        (11, "German", "DEU"),
        (12, "Català", "CAT"),
        (13, "Euskera", "EUS"),
        (14, "Czech", "CES"),
        (15, "Galego", "GLG"),
        (16, "Turkish", "TUR"),
        (17, "Dutch", "NLD"),
        (18, "Swedish", "SWE"),
        (19, "Russian", "RUS"),
        (20, "Hungarian", "HUN"),
        (21, "Polish", "POL"),
        (22, "Slovenian", "SLV"),
        (23, "Hebrew", "HEB"),
        (24, "Chinese (Traditional)", "ZHO"),
        (25, "Slovak", "SLK"),
        (26, "Romanian", "RON"),
        (27, "Greek", "ELL"),
        (28, "Finnish", "FIN"),
        (29, "Norwegian", "NOR"),
        (30, "Danish", "DAN"),
        (31, "Croatian", "HRV"),
        (32, "Japanese", "JPN"),
        (35, "Bulgarian", "BUL"),
        (36, "Serbian (Latin)", "SRP"),
        (37, "Indonesian", "IND"),
        (38, "Arabic", "ARA"),
        (39, "Serbian (Cyrillic)", "SRP"),
        (40, "Malay", "MSA"),
        (41, "Chinese (Simplified)", "ZHO"),
        (42, "Korean", "KOR"),
        (43, "Persian", "FAS"),
        (44, "Bosnian", "BOS"),
        (45, "Vietnamese", "VIE"),
        (46, "Thai", "THA"),
        (47, "Bengali", "BEN"),
        (48, "Azerbaijani", "AZE"),
        (49, "Macedonian", "MKD"),
        (50, "Armenian", "HYE"),
        (51, "Ukrainian", "UKR"),
        (52, "Albanian", "SQI"),
        (53, "French (Canadian)", "FRA"),
        (54, "Estonian", "EST"),
        (55, "Hindi", "HIN"),
        (56, "Icelandic", "ISL"),
        (57, "Latvian", "LAV"),
        (58, "Lithuanian", "LIT"),
        (59, "Tamil", "TAM"),
        (60, "Sinhala", "SIN"),
        (61, "Klingon", "TLH"),
        (62, "Marathi", "MAR"),
        (63, "Telugu", "TEL"),
        (64, "Cantonese", "ZHO"),
        (65, "Welsh", "CYM"),
        (66, "Kannada", "KAN"),
        (67, "Malayalam", "MAL"),
        (68, "Tagalog", "TGL"),
        (69, "Spanish (Argentina)", "SPA"),
    };

    private static readonly IReadOnlyDictionary<int, (string Site, string Code)> ById = Bauen();

    private static readonly IReadOnlyDictionary<string, int> BySite = Umdrehen();

    private static readonly IReadOnlyDictionary<string, int> ByCode = NachCode();

    /// <summary>Gets the site's own spellings this table knows.</summary>
    public static IReadOnlyList<string> Supported => BySite.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();

    /// <summary>
    /// The site's address for a language: the NUMERIC id, as a string, because that is the only
    /// spelling the site accepts (measured: a text code answers 200 with all languages).
    /// </summary>
    /// <param name="code">The house code (two or three letters, any case).</param>
    /// <returns>The numeric id, or null when the site does not carry the language.</returns>
    public static string? ToSite(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        string? kanonisch = LanguageMapper.Canonical(code);
        return kanonisch is not null && ByCode.TryGetValue(kanonisch, out int id)
            ? id.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : null;
    }

    /// <summary>
    /// The house code for a spelling of the site — the printed name of a row
    /// (<c>German</c>, <c>Català</c>, <c>Chinese (Simplified)</c>) or the numeric id (<c>11</c>).
    /// </summary>
    /// <param name="text">The site's spelling.</param>
    /// <returns>The house code, or null when the table does not carry the language.</returns>
    public static string? FromSite(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string roh = text.Trim();

        if (int.TryParse(roh, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int id)
            && ById.TryGetValue(id, out (string Site, string Code) perId))
        {
            return perId.Code;
        }

        return BySite.TryGetValue(Normalisieren(roh), out int nummer) && ById.TryGetValue(nummer, out (string Site, string Code) perName)
            ? perName.Code
            : null;
    }

    /// <summary>
    /// The site's PRINTED name for a house code — the filter field of the site is a number, but a log
    /// line and the release name of a candidate read the word.
    /// </summary>
    /// <param name="code">The house code.</param>
    /// <returns>The site's spelling, or null when the site does not carry the language.</returns>
    public static string? NameOf(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        string? kanonisch = LanguageMapper.Canonical(code);
        return kanonisch is not null && ByCode.TryGetValue(kanonisch, out int id)
            ? ById[id].Site
            : null;
    }

    /// <summary>
    /// One form for both spellings of the site: lower case, collapsed blanks, and the accent of
    /// <c>Català</c> folded — <c>System.Globalization</c> is invariant in this build, so the fold is
    /// written out instead of calling a Unicode normalisation.
    /// </summary>
    /// <param name="text">The spelling.</param>
    /// <returns>The comparable form.</returns>
    public static string Normalisieren(string text)
        => string.Join(
            " ",
            (text ?? string.Empty)
                .Trim()
                .ToLowerInvariant()
                .Replace('à', 'a')
                .Replace('á', 'a')
                .Replace('é', 'e')
                .Replace('í', 'i')
                .Replace('ó', 'o')
                .Replace('ú', 'u')
                .Replace('ç', 'c')
                .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// F-M1154: the form two TITLES are compared in — every character that is not a letter or a digit
    /// falls away. The site prints a result row as "The Walking Dead: Dead City - 01x01 - Old
    /// Acquaintances", so the colon alone made the strict comparison of the printed row AND the name
    /// fail — measured in the run of 24.12.2026 on the test instance: the slug was NOT remembered, and
    /// the next episode paid the same search again. Spaces, colons and dashes are no part of a title.
    /// </summary>
    /// <param name="text">The spelling.</param>
    /// <returns>The comparable form without punctuation and without blanks.</returns>
    public static string TitelForm(string text)
    {
        var bau = new StringBuilder((text ?? string.Empty).Length);
        foreach (char c in Normalisieren(text))
        {
            if (char.IsLetterOrDigit(c))
            {
                bau.Append(c);
            }
        }

        return bau.ToString();
    }


    private static IReadOnlyDictionary<int, (string Site, string Code)> Bauen()
    {
        var tabelle = new Dictionary<int, (string, string)>();
        foreach ((int id, string site, string code) in Rows)
        {
            tabelle.Add(id, (site, code));
        }

        return tabelle;
    }

    private static IReadOnlyDictionary<string, int> Umdrehen()
    {
        var tabelle = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach ((int id, string site, _) in Rows)
        {
            tabelle[Normalisieren(site)] = id;
        }

        return tabelle;
    }

    private static IReadOnlyDictionary<string, int> NachCode()
    {
        var tabelle = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach ((int id, _, string code) in Rows)
        {
            // The first spelling wins: five house codes carry several pages (three Spanish, two
            // Chinese, two Portuguese, two French, two Serbian). The FIRST is the one the filter
            // asks for; the others stay reachable through FromSite.
            tabelle.TryAdd(code, id);
        }

        return tabelle;
    }
}
