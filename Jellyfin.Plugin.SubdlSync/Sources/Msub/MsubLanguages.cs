// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it under
// the terms of the GNU General Public License as published by the Free Software
// Foundation, either version 3 of the License, or (at your option) any later
// version.
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.
using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Api;

namespace Jellyfin.Plugin.SubScribe.Sources.Msub;

/// <summary>
/// F-M735: the languages of THIS site — thirteen values as they stand in its form, with ISO code
/// and file extension, plus the conversion in both directions.
/// <para>
/// The place is the source, not the fetch: the table is a data value of the site. The fetch receives it
/// via <see cref="MovieSubtitlesClient.SiteLanguage"/> (F-M735, bridge).
/// </para>
/// </summary>
public static class MsubLanguages
{
    /// <summary>Gets the closed list of codes this site carries — there is no empty one.</summary>
    public static IReadOnlyList<string> Supported => Site.Keys.ToList();

    /// <summary>
    /// F-M506: the language table of THIS site — thirteen values, taken verbatim from
    /// <c>&lt;select name="lang"&gt;</c> on <c>add.php</c> (measured 15.11.2026). It is NOT the
    /// tvsubtitles.net table: that one carries 24 codes, this one 13, and the two disagree in the parts
    /// that matter (no <c>cz</c>, no <c>cn</c>, no <c>jp</c>, no European Portuguese, no Dutch, no
    /// Swedish, no Danish, no Finnish, no Korean, no Bulgarian, no Romanian).
    /// <para>
    /// The value carries (a) the display name exactly as the form spells it — <c>portugese(br)</c>, with
    /// the site's own typo — and (b) the code the site writes into the download name. That code is the
    /// select value itself (measured: <c>Sample_Film_JJJJ.WEB-DL.GRP.en.zip</c> and
    /// <c>Sample_Film_JJJJ.ru(2).zip</c>), not an ISO-639-2/B form — which is exactly the difference to
    /// <see cref="TvSubtitlesClient.Languages"/>, whose third column is an ISO3 code.
    /// </para>
    /// </summary>
    public static readonly IReadOnlyDictionary<string, MovieSubtitlesLanguage> Site =
        new Dictionary<string, MovieSubtitlesLanguage>(StringComparer.Ordinal)
        {
            ["en"] = new("en", "english", "en"),
            ["es"] = new("es", "spanish", "es"),
            ["fr"] = new("fr", "french", "fr"),
            ["de"] = new("de", "german", "de"),
            ["br"] = new("br", "portugese(br)", "br"),
            ["ru"] = new("ru", "russian", "ru"),
            ["ua"] = new("ua", "ukrainian", "ua"),
            ["it"] = new("it", "italian", "it"),
            ["gr"] = new("gr", "greek", "gr"),
            ["ar"] = new("ar", "arabic", "ar"),
            ["hu"] = new("hu", "hungarian", "hu"),
            ["pl"] = new("pl", "polish", "pl"),
            ["tr"] = new("tr", "turkish", "tr"),
        };

    /// <summary>
    /// F-M506: the bridge from ISO to the codes of THIS site — and only here (the same separation as
    /// F-M502 for tvsubtitles.net: no shared mapping with SubDL, none with the sister site).
    /// <para>
    /// The list is deliberately SHORT. Included is only what the 13-item list really knows:
    /// <c>eng spa fra/fre deu/ger pob rus uk/ukr ita el/ell/gre ara hun pol tur</c> and the region that
    /// is the language (<c>pt-BR</c>/<c>pt_BR</c> → <c>br</c>). NOT included — and therefore
    /// refused — are the codes the site does not carry: <c>pt</c>/<c>por</c> (European
    /// Portuguese; the site knows ONLY the Brazilian version, and mapping <c>pt</c> to <c>br</c>
    /// would be a wrong label), <c>nl dut nld sv swe da dan fi fin ko kor cn zh zho chi
    /// jp ja jpn bg bul cs ces cze ro ron rum</c>.
    /// </para>
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> LanguageAliases =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["eng"] = "en",
            ["spa"] = "es",
            ["fra"] = "fr",
            ["fre"] = "fr",
            ["deu"] = "de",
            ["ger"] = "de",
            ["pob"] = "br",
            ["rus"] = "ru",
            ["uk"] = "ua",
            ["ukr"] = "ua",
            ["ita"] = "it",
            ["el"] = "gr",
            ["ell"] = "gr",
            ["gre"] = "gr",
            ["ara"] = "ar",
            ["hun"] = "hu",
            ["pol"] = "pl",
            ["tur"] = "tr",
        };

    /// <summary>
    /// F-M506: the language code the site understands — from an ISO code, a site code or
    /// a specification with region/script (<c>pt-BR</c>, <c>zh-Hans</c>).
    /// <para>
    /// Case does not count. The region only decides where the site separates the language
    /// by it — and it does so only for Portuguese: <c>pt-BR</c> is <c>br</c>. For all
    /// other languages the region drops out; if that does not help, the answer is <c>null</c>.
    /// </para>
    /// </summary>
    /// <param name="code">The incoming code, in any spelling.</param>
    /// <returns>A code from <see cref="Site"/>, or null — then the site's language is
    /// unknown and is NOT fallen back to English and not guessed.</returns>
    public static string? ToSite(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var text = code.Trim().ToLowerInvariant().Replace('_', '-');

        // The one place where the REGION is the language: Brazilian Portuguese.
        // Must stand before the base-code reduction, otherwise "pt-br" falls to "pt" and thus into nothing.
        if (string.Equals(text, "pt-br", StringComparison.Ordinal))
        {
            return "br";
        }

        var dash = text.IndexOf('-', StringComparison.Ordinal);
        var baseCode = dash > 0 ? text[..dash] : text;

        if (LanguageAliases.TryGetValue(baseCode, out var mapped))
        {
            return mapped;
        }

        // The site's own code (en, de, br, gr, ua …) is already the target.
        return Site.ContainsKey(baseCode) ? baseCode : null;
    }

    /// <summary>
    /// F-M735: the opposite direction — from the site's code to the ISO 639-2 code that the inventory
    /// carries (F-M557). Unknown means null; nothing is guessed.
    /// </summary>
    /// <param name="siteCode">A code of the site, as it stands in its entries.</param>
    /// <returns>The ISO code in upper case, or null.</returns>
    public static string? FromSite(string? siteCode)
    {
        if (string.IsNullOrWhiteSpace(siteCode))
        {
            return null;
        }

        string code = siteCode.Trim().ToLowerInvariant();
        if (!Site.ContainsKey(code))
        {
            return null;
        }

        // The ISO code stands in the aliases that point to this code — the three-letter form is the
        // inventory's (F-M557), the two-letter form only the site's spelling.
        foreach (var pair in LanguageAliases)
        {
            if (pair.Value == code && pair.Key.Length == 3)
            {
                return pair.Key.ToUpperInvariant();
            }
        }

        // No alias: then via the one neutral conversion, and only when it yields a three-letter code.
        // A two-letter code would be a claim nobody covers — then better null.
        string? iso = Language.LanguageMapper.Canonical(code);
        return iso is { Length: 3 } ? iso.ToUpperInvariant() : null;
    }
}
