// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.SubScribe.Language;

/// <summary>
/// The client's language bridge (F-M10, F-M790). It cleanly separates three tasks: forming the canon
/// (<see cref="Canonical"/>, ISO 639-2/T in upper case), translating at the seam
/// (<see cref="MapToSubdl"/>, <see cref="ToIso6392"/>) and saying whether a code is
/// known at all (<see cref="KnowsTwoLetter"/>, <see cref="KnowsThreeLetter"/>).
/// </summary>
/// <remarks>
/// <para>
/// F-M797: the lists are not typed in but generated from the official ISO 639-2 list of the
/// registration authority (<see cref="LanguageTable"/>, generator
/// <c>scripts/tools/gen-language-table.py</c>). That way the client knows 183 two-letter and 486
/// three-letter codes instead of the 73 and 106 that had been collected by hand.
/// </para>
/// <para>
/// F-M798: an unknown code is no longer guessed. Until 12.3.8.86 <see cref="MapToSubdl"/>
/// cut off the first two letters — <c>FIJ</c> (Fijian) became <c>FI</c>
/// (Finnish), <c>und</c> became <c>UN</c>. A valid code for the wrong language is
/// worse than none: the search runs, finds nothing and reports nothing.
/// </para>
/// </remarks>
public static class LanguageMapper
{
    /// <summary>
    /// The four codes that name no language but its absence: undetermined, multiple
    /// languages, no linguistic content, not applicable (F-M798).
    /// </summary>
    private static readonly HashSet<string> NoLanguageCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "und", "mul", "mis", "zxx"
    };

    /// <summary>
    /// Codes of the official list, by two-letter form (183 items).
    /// </summary>
    private static readonly Dictionary<string, LanguageTable.Row> ByTwoLetter = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Codes of the official list, by both three-letter forms (B and T).
    /// </summary>
    private static readonly Dictionary<string, LanguageTable.Row> ByThreeLetter = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// English name from the official list, lower-cased, to the two-letter form; the
    /// first hit applies should a name occur twice.
    /// </summary>
    private static readonly Dictionary<string, string> ByEnglishName = new(StringComparer.Ordinal);

    /// <summary>
    /// F-M797: what the source itself carries differently from the standard. SubDL has its own language list,
    /// and at this seam that list applies. Every entry names the reason.
    /// </summary>
    private static readonly Dictionary<string, string> SeamOverrides = new(StringComparer.OrdinalIgnoreCase)
    {
        // Filipino has no two-letter code of its own in ISO 639-1; SubDL carries the language under the
        // Tagalog code TL, and speakers of both search the same subtitles.
        ["fil"] = "TL",

        // Norwegian is ONE language (F-M371): Bokmål and Nynorsk are not separated, the standard
        // would give NB resp. NN — the source carries only NO.
        ["nob"] = "NO",
        ["nno"] = "NO",

        // SCC is the code for Serbian withdrawn in 2017; old inventories still carry it.
        ["scc"] = "SR"
    };

    /// <summary>
    /// F-M797: language pairs that the official list no longer carries but that stand in inventories.
    /// </summary>
    private static readonly Dictionary<string, string> LegacyBtoT = new(StringComparer.OrdinalIgnoreCase)
    {
        // Moldavian merged into Romanian in 2008; the code still stands in old tags.
        ["mol"] = "ron"
    };

    /// <summary>
    /// F-M797: language names that the source carries and that the official list does not know in that form.
    /// </summary>
    private static readonly Dictionary<string, string> SeamNameOverrides = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Filipino"] = "TL",
        ["Brazilian Portuguese"] = "PT",
        ["Portuguese (Brazil)"] = "PT",
        ["Latin Spanish"] = "ES",
        ["Spanish (Latin America)"] = "ES"
    };

    static LanguageMapper()
    {
        foreach (LanguageTable.Row row in LanguageTable.Rows)
        {
            if (row.TwoLetter.Length == 2)
            {
                ByTwoLetter[row.TwoLetter] = row;
                ByEnglishName.TryAdd(row.English.ToLowerInvariant(), row.TwoLetter);
            }

            ByThreeLetter[row.Bibliographic] = row;
            ByThreeLetter[row.Terminologic] = row;
        }

        // The official list carries Bokmål and Nynorsk as separate rows; for the canon they stay
        // Norwegian, because the store carries Norwegian as one language (F-M371).
        if (ByThreeLetter.TryGetValue("nor", out LanguageTable.Row norwegisch))
        {
            foreach (string form in new[] { "nob", "nno" })
            {
                if (ByThreeLetter.TryGetValue(form, out LanguageTable.Row teil))
                {
                    ByThreeLetter[teil.Bibliographic] = norwegisch;
                    ByThreeLetter[teil.Terminologic] = norwegisch;
                }
            }
        }
    }

    /// <summary>
    /// F-M790: the ONE spelling in which the store carries a language — ISO 639-2/T in
    /// upper case (<c>ENG</c>, <c>DEU</c>). The bibliographic form is input and is translated
    /// here; an unknown code is not invented but returned upper-cased
    /// unchanged and named by the start-up run (F-M791, F-M798).
    /// </summary>
    /// <param name="code">A language code, in any spelling.</param>
    /// <returns>The ISO-639-2/T code in upper case, or null for empty input.</returns>
    public static string? Canonical(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        string trimmed = code.Trim();

        // F-M908: "pob" is not an ISO-639-2 code but the spelling several sites use for
        // Brazilian Portuguese (tvsubtitles and subsource carry it that way). The canon knows
        // only "por" for it; an inventory with POB next to POR would be the same double track that
        // F-M790 removed (F-M798: a valid code for the wrong language area is worse
        // than the general one).
        if (string.Equals(trimmed, "pob", StringComparison.OrdinalIgnoreCase))
        {
            return "POR";
        }

        if (Knowledge(trimmed) is { } zeile)
        {
            return zeile.Terminologic.ToUpperInvariant();
        }

        return trimmed.ToUpperInvariant();
    }

    /// <summary>
    /// F-M791: does the table know this two-letter code?
    /// </summary>
    /// <param name="code">Two-letter code, e.g. <c>de</c>.</param>
    /// <returns>True when the official list carries it.</returns>
    public static bool KnowsTwoLetter(string? code)
        => !string.IsNullOrWhiteSpace(code) && code.Trim().Length == 2 && ByTwoLetter.ContainsKey(code.Trim());

    /// <summary>
    /// F-M797: does the table know this three-letter code, in bibliographic or
    /// terminological form?
    /// </summary>
    /// <param name="code">Three-letter code, e.g. <c>deu</c> or <c>ger</c>.</param>
    /// <returns>True when the official list carries it.</returns>
    public static bool KnowsThreeLetter(string? code)
        => !string.IsNullOrWhiteSpace(code)
           && code.Trim().Length == 3
           && ByThreeLetter.ContainsKey(code.Trim());

    /// <summary>
    /// F-M798: does this code name a language — or precisely its absence?
    /// </summary>
    /// <param name="code">A language code.</param>
    /// <returns>True for <c>und</c>, <c>mul</c>, <c>mis</c> and <c>zxx</c>.</returns>
    public static bool IsNoLanguage(string? code)
        => !string.IsNullOrWhiteSpace(code) && NoLanguageCodes.Contains(code.Trim());

    /// <summary>
    /// F-M790: bring a stored language list ("AR, EN, DE") into the one form — each member
    /// individually, duplicates drop out, the order is the old one (OrdinalIgnoreCase).
    /// </summary>
    /// <param name="list">Comma-separated list, may be empty or null.</param>
    /// <returns>The same list in the canon, comma-separated.</returns>
    public static string CanonicalList(string? list)
    {
        if (string.IsNullOrWhiteSpace(list))
        {
            return string.Empty;
        }

        return string.Join(
            ",",
            list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(Canonical)
                .Where(x => !string.IsNullOrEmpty(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// F-M261: translates a code into the form a Matroska tag carries — the
    /// bibliographic one (<c>ger</c>), because ffprobe returns it that way.
    /// </summary>
    /// <param name="code">Two-letter code or a three-letter form.</param>
    /// <returns>
    /// The bibliographic form in lower case; for unknown input the input
    /// lower-cased — a usable tag is better than none. Null only for empty input.
    /// </returns>
    public static string? ToIso6392(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        string key = code.Trim();
        if (Knowledge(key) is { } zeile)
        {
            return zeile.Bibliographic.ToLowerInvariant();
        }

        return key.Length is >= 2 and <= 3 && char.IsLetter(key[0])
            ? key.ToLowerInvariant()
            : null;
    }

    /// <summary>
    /// Translates a language code into the source's two-letter code (F-M10).
    /// </summary>
    /// <remarks>
    /// F-M798: unknown means unknown. A code that the official list does not carry, a
    /// language without a two-letter code and the four "no language" codes yield null — the
    /// caller decides what to do with that (SubDL rejects the job with "language unknown to
    /// SubDL", the search leaves the language out). Nothing is guessed any more.
    /// </remarks>
    /// <param name="code">Three-letter code, in whatever form, or a two-letter code.</param>
    /// <returns>The source's two-letter code, or null when there is none.</returns>
    public static string? MapToSubdl(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        string kanon = Canonical(code) ?? string.Empty;
        if (kanon.Length == 0 || NoLanguageCodes.Contains(kanon))
        {
            return null;
        }

        string key = kanon.ToLowerInvariant();
        if (SeamOverrides.TryGetValue(key, out string? eigene))
        {
            return eigene;
        }

        if (ByThreeLetter.TryGetValue(key, out LanguageTable.Row zeile))
        {
            return zeile.TwoLetter.Length == 2 ? zeile.TwoLetter.ToUpperInvariant() : null;
        }

        return ByTwoLetter.TryGetValue(key, out LanguageTable.Row zwei)
            ? zwei.TwoLetter.ToUpperInvariant()
            : null;
    }

    /// <summary>
    /// F-M17y: the reverse way — from the source's English language name to its two-letter
    /// code. Unknown names yield null (F-M798).
    /// </summary>
    /// <param name="languageName">The name the source states, e.g. <c>English</c>.</param>
    /// <returns>The two-letter code, or null.</returns>
    public static string? MapToSubdlName(string? languageName)
    {
        if (string.IsNullOrWhiteSpace(languageName))
        {
            return null;
        }

        string name = languageName.Trim();
        if (SeamNameOverrides.TryGetValue(name, out string? eigener))
        {
            return eigener;
        }

        return ByEnglishName.TryGetValue(name.ToLowerInvariant(), out string? code)
            ? code.ToUpperInvariant()
            : null;
    }

    /// <summary>
    /// The row of the official list for a code, in whatever length and form.
    /// </summary>
    /// <param name="code">Two- or three-letter code; the B/T migration sits in the table.</param>
    /// <returns>The row, or null.</returns>
    private static LanguageTable.Row? Knowledge(string code)
    {
        if (code.Length == 2)
        {
            return ByTwoLetter.TryGetValue(code, out LanguageTable.Row zwei) ? zwei : null;
        }

        if (code.Length == 3)
        {
            if (ByThreeLetter.TryGetValue(code, out LanguageTable.Row drei))
            {
                return drei;
            }

            if (LegacyBtoT.TryGetValue(code, out string? terminologisch))
            {
                return ByThreeLetter.TryGetValue(terminologisch, out LanguageTable.Row alt) ? alt : null;
            }
        }

        return null;
    }
}
