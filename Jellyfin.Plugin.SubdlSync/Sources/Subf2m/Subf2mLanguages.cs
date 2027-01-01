// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the Free
// Software Foundation, either version 3 of the License, or (at your option)
// any later version.
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Language;

namespace Jellyfin.Plugin.SubScribe.Sources.Subf2m;

/// <summary>
/// The languages of this site — they stand as a CODE IN THE PATH: <c>/subtitles/&lt;film&gt;/&lt;code&gt;</c>.
/// The table was harvested on 09.12.2026 from 60 films (codes read off the film pages, then one page
/// opened per code and the spelled-out name read): <b>59 codes</b>, each with
/// a page and at least one entry.
/// <para>
/// The site writes its own names and makes its own mistakes, which are listed here explicitly:
/// <c>ukranian</c> (Ukrainian), <c>brazillian-portuguese</c>, <c>chinese-bg-code</c> (simplified
/// Chinese, GB), <c>big_5_code</c> (traditional Chinese, Big5, with an UNDERSCORE) and
/// <c>english-german</c> (mixed output). Whoever spells them "correctly" gets nothing.
/// </para>
/// <para>
/// TWO CODES CARRY AN UNDERSCORE — <c>farsi_persian</c> and <c>big_5_code</c>. The first
/// harvest run read only <c>[a-z0-9-]</c> and missed both; Persian therefore wrongly stood as
/// "the site does not carry it". An unknown code incidentally does NOT answer with 404, but returns
/// the whole film list under foreign language paths — which is why the engine checks the spelled-out
/// language name of every entry against the wanted language.
/// </para>
/// <para>
/// The spelled-out name is the truth, the CSS class is not: on EVERY language page there is
/// <c>class='language farsi-persian'</c>, regardless of the language. A filter on it finds nothing.
/// </para>
/// </summary>
public static class Subf2mLanguages
{
    /// <summary>Code in the path → ISO code (two or three letters; the canon turns it into the store's form).</summary>
    private static readonly IReadOnlyDictionary<string, string> BySite = BuildBySite();

    /// <summary>Spelled-out name (lower case) → code in the path.</summary>
    private static readonly IReadOnlyDictionary<string, string> ByName = BuildByName();

    /// <summary>ISO code of the store → code in the path.</summary>
    private static readonly IReadOnlyDictionary<string, string> ByIso = BuildByIso();

    /// <summary>
    /// Gets the closed list of the language codes of this site — 59 of them.
    /// </summary>
    public static IReadOnlyList<string> Supported => BySite.Keys.ToList();

    /// <summary>
    /// The code the site understands in the path: from an ISO code (two or three letters), from a
    /// name of the site, or from a spec that carries a region.
    /// </summary>
    /// <param name="code">The incoming code, in any spelling.</param>
    /// <returns>A code from <see cref="Supported"/>, or null.</returns>
    public static string? ToSite(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var text = code.Trim().ToLowerInvariant().Replace(' ', '-');

        if (BySite.ContainsKey(text))
        {
            return text;
        }

        if (ByName.TryGetValue(text.Replace('-', ' '), out string? perName))
        {
            return perName;
        }

        // The places where the REGION is the language.
        if (text is "pt-br" or "ptbr" or "pob")
        {
            return "brazillian-portuguese";
        }

        if (text is "zh-tw" or "zh-hant" or "zh-hk")
        {
            return "big_5_code";
        }

        int schnitt = text.IndexOf('-', StringComparison.Ordinal);
        var basis = schnitt > 0 ? text[..schnitt] : text;

        // Chinese without a spec is the simplified variant — the same decision as with the
        // other sources (zh-cn).
        if (string.Equals(basis, "zh", StringComparison.Ordinal))
        {
            return "chinese-bg-code";
        }

        if (string.Equals(basis, "fa", StringComparison.Ordinal)
            || string.Equals(basis, "fas", StringComparison.Ordinal)
            || string.Equals(basis, "per", StringComparison.Ordinal))
        {
            return "farsi_persian";
        }

        return ByIso.TryGetValue(LanguageMapper.Canonical(basis) ?? string.Empty, out string? identifier)
            ? identifier
            : null;
    }

    /// <summary>
    /// The way back: code of the site or spelled-out name → ISO code of the store
    /// (<c>DEU</c>, <c>ENG</c>).
    /// </summary>
    /// <param name="siteCode">The code or the name, as the site carries it.</param>
    /// <returns>The ISO code, or null.</returns>
    public static string? FromSite(string? siteCode)
    {
        if (string.IsNullOrWhiteSpace(siteCode))
        {
            return null;
        }

        var text = siteCode.Trim().ToLowerInvariant().Replace(' ', '-');
        if (BySite.TryGetValue(text, out string? iso))
        {
            return LanguageMapper.Canonical(iso);
        }

        // The site writes names with a slash ("Farsi/Persian") and with a comma
        // ("Cambodian/Khmer") — anything that is not a letter counts as a separator here.
        string alsName = text.Replace('-', ' ').Replace('/', ' ').Replace(',', ' ');
        if (ByName.TryGetValue(alsName, out string? perName)
            && BySite.TryGetValue(perName, out string? fromName))
        {
            return LanguageMapper.Canonical(fromName);
        }

        return LanguageMapper.MapToSubdlName(text.Replace('-', ' ')) is { } twoCount
            ? LanguageMapper.Canonical(twoCount)
            : null;
    }

    private static IReadOnlyDictionary<string, string> BuildBySite()
        => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["albanian"] = "sq",   // Albanian
            ["arabic"] = "ar",   // Arabic
            ["bengali"] = "bn",   // Bengali
            ["big_5_code"] = "zh-hant",   // Big 5 code
            ["bosnian"] = "bs",   // Bosnian
            ["brazillian-portuguese"] = "pob",   // Brazillian Portuguese
            ["bulgarian"] = "bg",   // Bulgarian
            ["burmese"] = "my",   // Burmese
            ["cambodian-khmer"] = "km",   // Cambodian/Khmer
            ["catalan"] = "ca",   // Catalan
            ["chinese-bg-code"] = "zh",   // Chinese BG code
            ["croatian"] = "hr",   // Croatian
            ["czech"] = "cs",   // Czech
            ["danish"] = "da",   // Danish
            ["dutch"] = "nl",   // Dutch
            ["english"] = "en",   // English
            ["english-german"] = "eng",   // English/ German
            ["estonian"] = "et",   // Estonian
            ["farsi_persian"] = "fa",   // Farsi/Persian
            ["finnish"] = "fi",   // Finnish
            ["french"] = "fr",   // French
            ["georgian"] = "ka",   // Georgian
            ["german"] = "de",   // German
            ["greek"] = "el",   // Greek
            ["greenlandic"] = "kl",   // Greenlandic
            ["hebrew"] = "he",   // Hebrew
            ["hindi"] = "hi",   // Hindi
            ["hungarian"] = "hu",   // Hungarian
            ["icelandic"] = "is",   // Icelandic
            ["indonesian"] = "id",   // Indonesian
            ["italian"] = "it",   // Italian
            ["japanese"] = "ja",   // Japanese
            ["korean"] = "ko",   // Korean
            ["kurdish"] = "ku",   // Kurdish
            ["latvian"] = "lv",   // Latvian
            ["lithuanian"] = "lt",   // Lithuanian
            ["macedonian"] = "mk",   // Macedonian
            ["malay"] = "ms",   // Malay
            ["malayalam"] = "ml",   // Malayalam
            ["mongolian"] = "mn",   // Mongolian
            ["norwegian"] = "no",   // Norwegian
            ["polish"] = "pl",   // Polish
            ["portuguese"] = "pt",   // Portuguese
            ["romanian"] = "ro",   // Romanian
            ["russian"] = "ru",   // Russian
            ["serbian"] = "sr",   // Serbian
            ["sinhala"] = "si",   // Sinhala
            ["slovak"] = "sk",   // Slovak
            ["slovenian"] = "sl",   // Slovenian
            ["somali"] = "so",   // Somali
            ["spanish"] = "es",   // Spanish
            ["sundanese"] = "su",   // Sundanese
            ["swedish"] = "sv",   // Swedish
            ["tamil"] = "ta",   // Tamil
            ["thai"] = "th",   // Thai
            ["turkish"] = "tr",   // Turkish
            ["ukranian"] = "uk",   // Ukrainian
            ["urdu"] = "ur",   // Urdu
            ["vietnamese"] = "vi",   // Vietnamese
        };

    private static IReadOnlyDictionary<string, string> BuildByName()
    {
        var tafel = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pairItem in BySite)
        {
            string name = pairItem.Key.Replace('-', ' ').Replace('_', ' ');
            tafel.TryAdd(name, pairItem.Key);
        }

        // The names the site writes itself and which are not a key.
        tafel["chinese bg code"] = "chinese-bg-code";
        tafel["chinese simplified"] = "chinese-bg-code";
        tafel["big 5 code"] = "big_5_code";
        tafel["big5"] = "big_5_code";
        tafel["chinese traditional"] = "big_5_code";
        tafel["farsi persian"] = "farsi_persian";
        tafel["farsi/persian"] = "farsi_persian";
        tafel["persian"] = "farsi_persian";
        tafel["farsi"] = "farsi_persian";
        tafel["cambodian khmer"] = "cambodian-khmer";
        tafel["khmer"] = "cambodian-khmer";
        tafel["ukrainian"] = "ukranian";
        tafel["brazilian portuguese"] = "brazillian-portuguese";
        return tafel;
    }

    private static IReadOnlyDictionary<string, string> BuildByIso()
    {
        var tafel = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pairItem in BySite)
        {
            string? kanon = LanguageMapper.Canonical(pairItem.Value.Replace("zh-hant", "zh", StringComparison.Ordinal));
            if (kanon is not null)
            {
                tafel.TryAdd(kanon, pairItem.Key);
            }
        }

        // Regional forms and collective codes that the canon does not separate.
        tafel["POR"] = "portuguese";
        tafel["ZHO"] = "chinese-bg-code";
        tafel["FAS"] = "farsi_persian";
        tafel["PER"] = "farsi_persian";
        return tafel;
    }
}
