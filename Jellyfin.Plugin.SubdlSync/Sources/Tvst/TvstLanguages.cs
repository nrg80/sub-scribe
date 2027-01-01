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

namespace Jellyfin.Plugin.SubScribe.Sources.Tvst;

/// <summary>
/// SR-15: the languages of THIS site — which abbreviations it uses, what they are called, which ISO code
/// stands behind them and how an incoming code is mapped onto them.
/// <para>
/// The place is the source, not the fetch: the table is a data value of the site and changes when
/// the site changes — it is no affair of the HTTP code. The fetch receives it through
/// <see cref="Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.SiteLanguage"/> (SR-15, bridge), the computation happens here.
/// </para>
/// </summary>
public static class TvstLanguages
{
    /// <summary>Gets the closed list of codes this site uses — empty does not occur.</summary>
    public static IReadOnlyList<string> Supported => Site.Keys.ToList();

    /// <summary>
    /// TM-10: the language codes are the SITE's abbreviations, not ISO 639-1 — Portuguese is <c>pt</c>,
    /// Brazilian Portuguese is <c>br</c>, Chinese is <c>cn</c>, Japanese is <c>jp</c>, Greek is <c>gr</c>,
    /// Czech is <c>cz</c>. Sending an ISO code the select does not offer makes the form fall back to its
    /// first entry (the upload lands as English), so the codes are kept verbatim from the page.
    /// The value is (name as written on the page, three-letter code used in file names).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, (string Name, string Iso3)> Site =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["en"] = ("english", "eng"),
            ["es"] = ("spanish", "spa"),
            ["fr"] = ("french", "fre"),
            ["de"] = ("german", "ger"),
            ["br"] = ("portuguese(br)", "pob"),
            ["ru"] = ("russian", "rus"),
            ["ua"] = ("ukrainian", "ukr"),
            ["it"] = ("italian", "ita"),
            ["gr"] = ("greek", "gre"),
            ["ar"] = ("arabic", "ara"),
            ["hu"] = ("hungarian", "hun"),
            ["pl"] = ("polish", "pol"),
            ["tr"] = ("turkish", "tur"),
            ["nl"] = ("dutch", "dut"),
            ["pt"] = ("portuguese", "por"),
            ["sv"] = ("swedish", "swe"),
            ["da"] = ("danish", "dan"),
            ["fi"] = ("finnish", "fin"),
            ["ko"] = ("korean", "kor"),
            ["cn"] = ("chinese", "chi"),
            ["jp"] = ("japanese", "jpn"),
            ["bg"] = ("bulgarian", "bul"),
            ["cz"] = ("czech", "cze"),
            ["ro"] = ("romanian", "rum"),
        };

    /// <summary>
    /// TM-15 (operator instruction 15.11.2026: "But keep it tvst-specific. The other mapping is subdl
    /// specific."): the bridge from ISO to the site's abbreviations, and that EXCLUSIVELY here.
    /// <para>
    /// Measured on 15.11.2026: the table above is complete — the site knows exactly these 24
    /// abbreviations —, but four of them are NOT ISO: <c>gr</c> instead of <c>el</c>/<c>ell</c>/<c>gre</c>
    /// (Greek), <c>cz</c> instead of <c>cs</c>/<c>ces</c>/<c>cze</c> (Czech), <c>cn</c> instead of
    /// <c>zh</c>/<c>zho</c>/<c>chi</c> (Chinese), <c>jp</c> instead of <c>ja</c>/<c>jpn</c> (Japanese).
    /// Jellyfin delivers languages as THREE-letter codes (<c>gre</c>, <c>cze</c>, <c>chi</c>,
    /// <c>jpn</c>), the configuration and the target languages partly as TWO-letter codes
    /// (<c>el</c>, <c>cs</c>, <c>zh</c>, <c>ja</c>) — both forms used to end up in the check of
    /// <see cref="Jellyfin.Plugin.SubScribe.Api.TvSubtitlesClient.BuildUpload"/> and the upload was rejected with "language must be one of the site's codes"
    /// Hence the four deviations in both forms, plus the common
    /// ISO 639-2 forms (/B and /T) of the remaining site languages.
    /// </para>
    /// <para>
    /// What deliberately does NOT happen here: no shared table with SubDL (operator instruction
    /// above — SubDL maps in <see cref="Jellyfin.Plugin.SubScribe.Api.ScribeApiClient"/>), no guessing outside the list
    /// (unknown means null), and the site's own abbreviations remain valid unchanged.
    /// </para>
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> LanguageAliases =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // The four deviations of the site, in every common ISO spelling.
            ["el"] = "gr",
            ["ell"] = "gr",
            ["gre"] = "gr",
            ["cs"] = "cz",
            ["ces"] = "cz",
            ["cze"] = "cz",
            ["zh"] = "cn",
            ["zho"] = "cn",
            ["chi"] = "cn",
            ["ja"] = "jp",
            ["jpn"] = "jp",

            // The remaining site languages in ISO 639-2/B and /T.
            ["uk"] = "ua",
            ["eng"] = "en",
            ["spa"] = "es",
            ["fra"] = "fr",
            ["fre"] = "fr",
            ["deu"] = "de",
            ["ger"] = "de",
            ["pob"] = "br",
            ["rus"] = "ru",
            ["ukr"] = "ua",
            ["ita"] = "it",
            ["ara"] = "ar",
            ["hun"] = "hu",
            ["pol"] = "pl",
            ["tur"] = "tr",
            ["nld"] = "nl",
            ["dut"] = "nl",
            ["por"] = "pt",
            ["swe"] = "sv",
            ["dan"] = "da",
            ["fin"] = "fi",
            ["kor"] = "ko",
            ["bul"] = "bg",
            ["ron"] = "ro",
            ["rum"] = "ro",
        };

    /// <summary>
    /// TM-15: the language code the site understands — from an ISO code, a site abbreviation or
    /// a value with region/script (<c>pt-BR</c>, <c>zh-Hans</c>).
    /// <para>
    /// Case does not matter. The region only decides where the site separates the language
    /// by it: <c>pt-BR</c> is Brazilian Portuguese (<c>br</c>), while <c>pt-PT</c>
    /// and <c>pt</c> remain European Portuguese (<c>pt</c>). For all other languages
    /// the region drops away (<c>zh-Hans</c>/<c>zh-CN</c> → <c>cn</c>).
    /// </para>
    /// </summary>
    /// <param name="code">The incoming code, in any spelling.</param>
    /// <returns>An abbreviation from <see cref="Site"/>, or null — then the language of the site is
    /// unknown and is not guessed.</returns>
    public static string? ToSite(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        // A slash occurs in tags ("pt_BR"); the site only knows the hyphen.
        var text = code.Trim().ToLowerInvariant().Replace('_', '-');

        // The one place where the REGION is the language: Brazilian Portuguese.
        // Must come before the base-code reduction, otherwise "pt-br" falls back to European "pt".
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

        // The site's own abbreviation (en, de, br, gr, cz, cn, jp, ua …) is already the target.
        return Site.ContainsKey(baseCode) ? baseCode : null;
    }

    /// <summary>
    /// SR-15: the reverse direction — from the site's abbreviation to the ISO 639-2 code that the store
    /// keeps (UP-36). Unknown means null; nothing is guessed.
    /// </summary>
    /// <param name="siteCode">An abbreviation of the site, as it appears in its entries.</param>
    /// <returns>The ISO code in upper case, or null.</returns>
    public static string? FromSite(string? siteCode)
    {
        if (string.IsNullOrWhiteSpace(siteCode))
        {
            return null;
        }

        return Site.TryGetValue(siteCode.Trim().ToLowerInvariant(), out var entry)
            ? entry.Iso3.ToUpperInvariant()
            : null;
    }
}
