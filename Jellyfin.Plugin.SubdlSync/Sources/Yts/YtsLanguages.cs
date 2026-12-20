// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the Free
// Software Foundation, either version 3 of the License, or (at your option)
// any later version. Sub Scribe is distributed WITHOUT ANY WARRANTY; without
// even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR
// PURPOSE. See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Language;

namespace Jellyfin.Plugin.SubScribe.Sources.Yts;

/// <summary>
/// The languages of yts-subs.com. The site writes them as a word in its own spellings — the slug
/// carries it (<c>the-matrix-1999-german-yify-119081</c>) and the row prints it
/// (<c>&lt;span class="sub-lang"&gt;German&lt;/span&gt;</c>). The house keeps its languages
/// three-letter (ISO 639-2/T, <c>DEU</c>), so both directions run through this table.
/// <para>
/// THE TABLE WAS HARVESTED, NOT TYPED (90 slugs from the site's own language menu, 20.12.2026): the
/// English names are matched against the house language table
/// (<see cref="LanguageTable.Rows"/>), and only the spellings that differ from the house name need a
/// row of their own. Four slugs carry several languages at once (<c>english-german</c>,
/// <c>bulgarian-english</c>, <c>dutch-english</c>, <c>hungarian-english</c>) or name no language at all
/// (<c>big-5-code</c>, <c>none</c>) — they are a deliberate skip and count for the stamp (F-M561).
/// </para>
/// </summary>
public static class YtsLanguages
{
    /// <summary>Site spelling (slug) to canonical house code.</summary>
    private static readonly (string Slug, string Code)[] Rows =
    {
        ("abkhazian", "ABK"),
        ("albanian", "SQI"),
        ("arabic", "ARA"),
        ("armenian", "HYE"),
        ("azerbaijani", "AZE"),
        ("basque", "EUS"),
        ("belarusian", "BEL"),
        ("bengali", "BEN"),
        ("bosnian", "BOS"),
        ("brazilian-portuguese", "POR"),
        ("brazillian-portuguese", "POR"),
        ("bulgarian", "BUL"),
        ("burmese", "MYA"),
        ("cambodiankhmer", "KHM"),
        ("catalan", "CAT"),
        ("chinese", "ZHO"),
        ("chinese-bg-code", "ZHO"),
        ("chinese-bilingual", "ZHO"),
        ("chinese-cantonese", "ZHO"),
        ("chinese-simplified", "ZHO"),
        ("chinese-traditional", "ZHO"),
        ("croatian", "HRV"),
        ("czech", "CES"),
        ("danish", "DAN"),
        ("dutch", "NLD"),
        ("english", "ENG"),
        ("esperanto", "EPO"),
        ("estonian", "EST"),
        ("farsipersian", "FAS"),
        ("filipino", "FIL"),
        ("finnish", "FIN"),
        ("french", "FRA"),
        ("french-canada", "FRA"),
        ("french-france", "FRA"),
        ("gaelician", "GLG"),
        ("georgian", "KAT"),
        ("german", "DEU"),
        ("greek", "ELL"),
        ("greenlandic", "KAL"),
        ("hebrew", "HEB"),
        ("hindi", "HIN"),
        ("hungarian", "HUN"),
        ("icelandic", "ISL"),
        ("indonesian", "IND"),
        ("italian", "ITA"),
        ("japanese", "JPN"),
        ("kannada", "KAN"),
        ("kazakh", "KAZ"),
        ("korean", "KOR"),
        ("kurdish", "KUR"),
        ("latvian", "LAV"),
        ("lithuanian", "LIT"),
        ("macedonian", "MKD"),
        ("malay", "MSA"),
        ("malayalam", "MAL"),
        ("manipuri", "MNI"),
        ("mongolian", "MON"),
        ("nepali", "NEP"),
        ("norwegian", "NOR"),
        ("pashto", "PUS"),
        ("polish", "POL"),
        ("portuguese", "POR"),
        ("punjabi", "PAN"),
        ("romanian", "RON"),
        ("russian", "RUS"),
        ("serbian", "SRP"),
        ("sinhala", "SIN"),
        ("slovak", "SLK"),
        ("slovenian", "SLV"),
        ("somali", "SOM"),
        ("spanish", "SPA"),
        ("spanish-latin-america", "SPA"),
        ("spanish-spain", "SPA"),
        ("sundanese", "SUN"),
        ("swahili", "SWA"),
        ("swedish", "SWE"),
        ("tagalog", "TGL"),
        ("tamil", "TAM"),
        ("telugu", "TEL"),
        ("thai", "THA"),
        ("turkish", "TUR"),
        ("ukrainian", "UKR"),
        ("urdu", "URD"),
        ("vietnamese", "VIE"),
    };

    private static readonly IReadOnlyDictionary<string, string> SiteToHouse = Bauen();

    private static readonly IReadOnlyDictionary<string, string> HouseToSite = Umdrehen();

    /// <summary>Gets the site's own spellings this table knows.</summary>
    public static IReadOnlyList<string> Supported => SiteToHouse.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();

    /// <summary>
    /// The site's spelling for a house code, in whatever form the caller has it.
    /// </summary>
    /// <param name="code">The language code (two or three letters, any case).</param>
    /// <returns>The site slug, or null when the table does not carry the language.</returns>
    public static string? ToSite(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        string? kanonisch = LanguageMapper.Canonical(code);
        return kanonisch is null ? null : HouseToSite.TryGetValue(kanonisch, out string? slug) ? slug : null;
    }

    /// <summary>
    /// The house code for a spelling of the site — the slug part of a link or the printed name.
    /// </summary>
    /// <param name="text">The site's spelling (<c>german</c>, <c>German</c>, <c>Chinese (Simplified)</c>).</param>
    /// <returns>The canonical house code, or null when the table does not carry the language.</returns>
    public static string? FromSite(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string normalisiert = Normalisieren(text);
        return SiteToHouse.TryGetValue(normalisiert, out string? code) ? code : null;
    }

    /// <summary>
    /// Brings both spellings of the site to one form: lower case, blanks to dashes, and the
    /// parenthesised addition kept (<c>Chinese (Simplified)</c> becomes <c>chinese-simplified</c>).
    /// </summary>
    /// <param name="text">The spelling.</param>
    /// <returns>The normalised slug.</returns>
    public static string Normalisieren(string text)
    {
        string s = text.Trim().ToLowerInvariant().Replace(" ", "-", StringComparison.Ordinal);
        s = s.Replace("(", string.Empty, StringComparison.Ordinal)
             .Replace(")", string.Empty, StringComparison.Ordinal);
        return s.Replace("--", "-", StringComparison.Ordinal);
    }

    private static IReadOnlyDictionary<string, string> Bauen()
    {
        var tabelle = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string slug, string code) in Rows)
        {
            tabelle.Add(slug, code);
        }

        return tabelle;
    }

    private static IReadOnlyDictionary<string, string> Umdrehen()
    {
        var tabelle = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string slug, string code) in Rows)
        {
            // The first spelling wins; the two Portuguese variants and the Chinese spellings are
            // aliases of one house code and must not overwrite the primary one.
            tabelle.TryAdd(code, slug);
        }

        return tabelle;
    }
}
