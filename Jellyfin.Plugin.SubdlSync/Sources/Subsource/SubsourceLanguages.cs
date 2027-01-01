// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it under
// the terms of the GNU General Public License as published by the Free Software
// Foundation, either version 3 of the License, or (at your option) any later
// version.
//
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Language;

namespace Jellyfin.Plugin.SubScribe.Sources.Subsource;

/// <summary>
/// The languages of THIS site — it writes them as ENGLISH NAMES in lower case, not as
/// codes: <c>language=german</c>, <c>language=english</c>. Measured on 30.11.2026 on the
/// language field of the search and on the entries themselves.
/// <para>
/// WHY THE NAMES HAVE TO BE THAT EXACT. A value the site does not know does NOT filter to
/// "all languages", it returns ZERO entries (measured: <c>language=de</c> → 0 rows for a
/// season with 338 subtitles). An ISO code at this place therefore costs the whole search,
/// not only the filtering. The table therefore carries the site's names, and <see cref="FromSite"/>
/// reads the name that the response brings per entry back into our spelling.
/// </para>
/// <para>
/// MEASURED are the names that stand in the first block of <see cref="BySite"/> (read from the
/// new-arrival feed and from two titles with broad language coverage, 30.11.2026). The second
/// block follows the site's systematics (English language name, lower case, underscores instead of
/// spaces) and is NOT individually measured; a wrong name there does not cost a wrong language,
/// because the client checks the language of every entry and repeats an empty response without a filter
/// (<see cref="SubsourceEngine"/>).
/// </para>
/// <para>
/// The site keeps its OWN spellings, and three of them are mistakes of the site that are
/// stated explicitly here: <c>big_5_code</c> (traditional Chinese, Big5), <c>chinese_bg_code</c>
/// (simplified Chinese, GB), <c>espranto</c> (Esperanto) and <c>gaelician</c> (Galician).
/// Whoever writes them "correctly" gets nothing.
/// </para>
/// </summary>
public static class SubsourceLanguages
{
    /// <summary>
    /// Site name → ISO 639-2 (in the bibliographic form, as the boundary keeps it). The first
    /// entry of a language wins on the way back; the regional forms that the site separates stand
    /// explicitly next to it.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> BySite = BuildBySite();

    /// <summary>ISO 639-2/T → site name; the way back of the table above.</summary>
    private static readonly IReadOnlyDictionary<string, string> ByIso = BuildByIso();

    /// <summary>
    /// Gets the closed list of names this site uses — empty does not occur.
    /// </summary>
    public static IReadOnlyList<string> Supported => BySite.Keys.ToList();

    /// <summary>
    /// The name the site understands — from an ISO code (two or three letters, both
    /// forms), from a name of the site itself or from a value with region (<c>pt-BR</c>,
    /// <c>zh-Hant</c>).
    /// <para>
    /// The region only decides where the site separates the language by it: Brazilian
    /// Portuguese (<c>brazilian_portuguese</c>) versus European (<c>portuguese</c>),
    /// traditional Chinese (<c>big_5_code</c>) versus simplified (<c>chinese_bg_code</c>).
    /// Unknown means unknown: null, not the first letter (UP-09).
    /// </para>
    /// </summary>
    /// <param name="code">The incoming code, in any spelling.</param>
    /// <returns>A name from <see cref="Supported"/>, or null.</returns>
    public static string? ToSite(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var text = code.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');

        // Already a name of the site? (German spelling with underscores, or the name of the site
        // itself — <c>german</c>, <c>big_5_code</c>.)
        if (BySite.ContainsKey(text))
        {
            return text;
        }

        // The three places where the REGION is the language.
        if (text is "pt_br" or "pob")
        {
            return "brazilian_portuguese";
        }

        if (text is "pt_pt")
        {
            return "portuguese";
        }

        if (text is "zh_tw" or "zh_hant" or "zh_hk")
        {
            return "big_5_code";
        }

        // The base code before region or script.
        int schnitt = text.IndexOf('_', StringComparison.Ordinal);
        var basis = schnitt > 0 ? text[..schnitt] : text;

        // Chinese without a specifier is the simplified variant — the same decision as with the
        // other sources (<c>zh-cn</c>).
        if (string.Equals(basis, "zh", StringComparison.Ordinal))
        {
            return "chinese_bg_code";
        }

        if (ByIso.TryGetValue(LanguageMapper.Canonical(basis) ?? string.Empty, out string? name))
        {
            return name;
        }

        return null;
    }

    /// <summary>
    /// The way back: site name → ISO 639-2/T in upper case (<c>DEU</c>, <c>ENG</c>) — the same
    /// spelling that the store keeps.
    /// <para>
    /// The table wins; what it does not carry is resolved via the English language name of the official
    /// list (<c>german</c> → <c>de</c> → <c>DE</c> → <c>DEU</c>). What that does not know either
    /// is null — the boundary then falls back to the official table and the run sees a
    /// code that it does not carry.
    /// </para>
    /// </summary>
    /// <param name="siteName">The name of the site, as an entry calls it.</param>
    /// <returns>The ISO code, or null.</returns>
    public static string? FromSite(string? siteName)
    {
        if (string.IsNullOrWhiteSpace(siteName))
        {
            return null;
        }

        var text = siteName.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');
        if (BySite.TryGetValue(text, out string? iso))
        {
            return LanguageMapper.Canonical(iso);
        }

        // No entry in the table: the English name of the official list.
        return LanguageMapper.MapToSubdlName(text.Replace('_', ' ')) is { } twoCount
            ? LanguageMapper.Canonical(twoCount)
            : null;
    }

    /// <summary>
    /// Builds the table name → ISO. The measured names stand first and individually; the rest follow the
    /// systematics of the site.
    /// </summary>
    /// <returns>The table.</returns>
    private static IReadOnlyDictionary<string, string> BuildBySite()
    {
        var tafel = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // Measured (30.11.2026) — the core.
            ["english"] = "eng",
            ["german"] = "ger",
            ["french"] = "fre",
            ["french_france"] = "fre",
            ["french_canada"] = "fre",
            ["spanish"] = "spa",
            ["spanish_spain"] = "spa",
            ["spanish_latin_america"] = "spa",
            ["portuguese"] = "por",
            ["brazilian_portuguese"] = "pob",
            ["italian"] = "ita",
            ["dutch"] = "dut",
            ["swedish"] = "swe",
            ["danish"] = "dan",
            ["norwegian"] = "nor",
            ["finnish"] = "fin",
            ["icelandic"] = "ice",
            ["polish"] = "pol",
            ["czech"] = "cze",
            ["slovak"] = "slo",
            ["slovenian"] = "slv",
            ["hungarian"] = "hun",
            ["romanian"] = "rum",
            ["bulgarian"] = "bul",
            ["croatian"] = "hrv",
            ["serbian"] = "srp",
            ["bosnian"] = "bos",
            ["macedonian"] = "mac",
            ["greek"] = "gre",
            ["turkish"] = "tur",
            ["russian"] = "rus",
            ["ukrainian"] = "ukr",
            ["hebrew"] = "heb",
            ["arabic"] = "ara",
            ["farsi_persian"] = "per",
            ["hindi"] = "hin",
            ["bengali"] = "ben",
            ["malayalam"] = "mal",
            ["urdu"] = "urd",
            ["thai"] = "tha",
            ["vietnamese"] = "vie",
            ["indonesian"] = "ind",
            ["malay"] = "may",
            ["japanese"] = "jpn",
            ["korean"] = "kor",
            ["big_5_code"] = "chi",
            ["chinese_bg_code"] = "chi",
            ["estonian"] = "est",
            ["lithuanian"] = "lit",
            ["basque"] = "baq",
            ["gaelician"] = "glg",
            ["albanian"] = "alb",
            ["sinhala"] = "sin",
            ["espranto"] = "epo",

            // Systematics of the site (not individually measured): English language name, lower case.
            ["tamil"] = "tam",
            ["telugu"] = "tel",
            ["marathi"] = "mar",
            ["nepali"] = "nep",
            ["burmese"] = "bur",
            ["khmer"] = "khm",
            ["mongolian"] = "mon",
            ["georgian"] = "geo",
            ["armenian"] = "arm",
            ["azerbaijani"] = "aze",
            ["kazakh"] = "kaz",
            ["uzbek"] = "uzb",
            ["belarusian"] = "bel",
            ["tagalog"] = "tgl",
            ["catalan"] = "cat",
            ["galician"] = "glg",
            ["latvian"] = "lav",
            ["afrikaans"] = "afr",
            ["swahili"] = "swa",
            ["amharic"] = "amh",
            ["somali"] = "som",
            ["pashto"] = "pus",
            ["kurdish"] = "kur",
            ["irish"] = "gle",
            ["welsh"] = "wel",
            ["scottish_gaelic"] = "gla",
        };

        return tafel;
    }

    /// <summary>
    /// Builds the way back from the table. Two names may point to the same code
    /// (<c>spanish</c>/<c>spanish_spain</c> are both Spanish) — the FIRST wins; the variants that
    /// the site separates are set explicitly afterwards, so that they are not overwritten.
    /// </summary>
    /// <returns>ISO 639-2/T in upper case → site name.</returns>
    private static IReadOnlyDictionary<string, string> BuildByIso()
    {
        var mapTable = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pairItem in BySite)
        {
            if (LanguageMapper.Canonical(pairItem.Value) is { } iso)
            {
                mapTable.TryAdd(iso, pairItem.Key);
            }
        }

        // The exceptions in which the regional form is the language.
        mapTable["POB"] = "brazilian_portuguese";
        mapTable["POR"] = "portuguese";
        mapTable["ZHO"] = "chinese_bg_code";
        mapTable["FRA"] = "french";
        mapTable["SPA"] = "spanish";

        return mapTable;
    }
}
