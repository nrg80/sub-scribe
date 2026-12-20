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

namespace Jellyfin.Plugin.SubScribe.Sources.Wyzie;

/// <summary>
/// The languages of wyzie.io — they stand as ISO 639-1 (TWO letters) in the query:
/// <c>/search?language=de</c>. The house keeps its languages three-letter (ISO 639-2/T, <c>DEU</c>),
/// so both directions run through this table.
/// <para>
/// The table is not written out by hand: it is the house language table
/// (<see cref="LanguageTable.Rows"/>), which carries the two-letter form of every entry. A source
/// with a hand-kept list drifts apart from the store with the next language that is added there.
/// </para>
/// <para>
/// Two measured details of the API: <c>language=fil</c> (Filipino) also returns native Tagalog
/// (<c>tl</c>), and an unknown code is not refused — it answers rows in whatever language, so every
/// hit's own <c>language</c> field is checked.
/// </para>
/// </summary>
public static class WyzieLanguages
{
    /// <summary>Canonical house code (<c>DEU</c>) → code in the query (<c>de</c>).</summary>
    private static readonly IReadOnlyDictionary<string, string> ToSiteMap = BuildToSite();

    /// <summary>Code in the query (<c>de</c>) → canonical house code (<c>DEU</c>).</summary>
    private static readonly IReadOnlyDictionary<string, string> FromSiteMap = BuildFromSite();

    /// <summary>Gets the closed list of the two-letter codes this API understands.</summary>
    public static IReadOnlyList<string> Supported => FromSiteMap.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();

    /// <summary>
    /// The code the API expects: from a house code in any spelling.
    /// </summary>
    /// <param name="code">The language code (two or three letters, any case).</param>
    /// <returns>The two-letter code, or null when the table does not know the language.</returns>
    public static string? ToSite(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        string? kanonisch = LanguageMapper.Canonical(code);
        if (kanonisch is null)
        {
            return null;
        }

        return ToSiteMap.TryGetValue(kanonisch, out string? seite) ? seite : null;
    }

    /// <summary>
    /// The house code for a code of the API.
    /// </summary>
    /// <param name="site">The two-letter code the API returned.</param>
    /// <returns>The canonical house code, or null for an unknown value.</returns>
    public static string? FromSite(string? site)
    {
        if (string.IsNullOrWhiteSpace(site))
        {
            return null;
        }

        return FromSiteMap.TryGetValue(site.Trim().ToLowerInvariant(), out string? kanonisch)
            ? kanonisch
            : LanguageMapper.Canonical(site);
    }

    private static IReadOnlyDictionary<string, string> BuildToSite()
    {
        var karte = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (LanguageTable.Row zeile in LanguageTable.Rows)
        {
            if (zeile.TwoLetter.Length != 2)
            {
                continue;
            }

            // Bokmål and Nynorsk are ONE language in this house (F-M371): the API carries it as `no`.
            string seite = zeile.TwoLetter.ToLowerInvariant();
            if (zeile.Terminologic is "nob" or "nno" || zeile.Bibliographic is "nob" or "nno")
            {
                seite = "no";
            }

            karte[LanguageMapper.Canonical(zeile.Terminologic) ?? zeile.Terminologic.ToUpperInvariant()] = seite;
            karte[LanguageMapper.Canonical(zeile.Bibliographic) ?? zeile.Bibliographic.ToUpperInvariant()] = seite;
        }

        return karte;
    }

    private static IReadOnlyDictionary<string, string> BuildFromSite()
    {
        var karte = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (LanguageTable.Row zeile in LanguageTable.Rows)
        {
            if (zeile.TwoLetter.Length != 2)
            {
                continue;
            }

            string seite = zeile.TwoLetter.ToLowerInvariant();
            if (zeile.Terminologic is "nob" or "nno" || zeile.Bibliographic is "nob" or "nno")
            {
                seite = "no";
            }

            string kanonisch = LanguageMapper.Canonical(zeile.Terminologic) ?? zeile.Terminologic.ToUpperInvariant();
            karte.TryAdd(seite, kanonisch);
        }

        return karte;
    }
}
