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
using Jellyfin.Plugin.SubScribe.Language;

namespace Jellyfin.Plugin.SubScribe.Sources.Os;

/// <summary>
/// The languages of THIS site — measured against <c>GET /infos/languages</c> on 29.11.2026: 105 codes,
/// each with exactly two fields (<c>language_code</c>, <c>language_name</c>). The codes are the
/// site's two-letter forms, with own regional variants (<c>pt-pt</c>, <c>pt-br</c>, <c>zh-cn</c>,
/// <c>zh-tw</c>) and some codes that are not ISO 639-1 codes (<c>at</c> for Asturian,
/// <c>pr</c> for Dari, <c>sp</c>/<c>ea</c> for the two Spanish versions, <c>sy</c> for Syriac).
/// <para>
/// The conversion sits here and not in the client: it is a data value of the source, and the client
/// receives it ready-made (the same separation as with the other three sources).
/// </para>
/// <para>
/// Why a table of its own although <c>/infos/languages</c> exists: the language report of the boundary
/// (<see cref="SourceLanguageVoice"/>) is a SYNCHRONOUS computation — it is asked on the card and in the run
/// without a network. The site's answer is the check of this table, not its replacement; the list
/// below has been reconciled against it.
/// </para>
/// </summary>
public static class OsLanguages
{
    /// <summary>
    /// The closed set of codes of the site, as <c>GET /infos/languages</c> named them on 29.11.2026
    /// (105 items, in the order of the answer).
    /// </summary>
    private const string SiteCodes =
        "ab,af,sq,am,ar,an,hy,as,at,az-az,eu,be,bn,bs,br,bg,my,ca,ze,zh-ca,zh-cn,zh-tw,hr,cs,da,pr,nl,en,"
        + "eo,et,ex,fi,fr,gd,gl,ka,de,el,he,hi,hu,is,ig,id,ia,ga,it,ja,kn,kk,km,ko,ku,lv,lt,lb,mk,ms,ml,ma,"
        + "mr,mn,me,nv,ne,se,no,oc,or,fa,pl,pt-pt,pt-br,pm,ps,ro,ru,sx,sr,sd,si,sk,sl,so,az-zb,es,sp,ea,sw,"
        + "sv,sy,tl,ta,tt,te,tm-td,th,tp,tr,tk,uk,ur,uz,vi,cy";

    private static readonly HashSet<string> Known =
        new(SiteCodes.Split(',', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    /// <summary>
    /// Site code → ISO 639-2/B. Included is what the inventory carries and what the site
    /// spells differently from the standard; the rest is resolved via the standard's two-letter code. A code
    /// that is missing here is NOT guessed (UP-09) — the search then leaves the language out and the
    /// upload is rejected with the language's code.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> BySite =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["en"] = "eng",
            ["de"] = "ger",
            ["fr"] = "fre",
            ["es"] = "spa",
            ["sp"] = "spa",
            ["ea"] = "spa",
            ["it"] = "ita",
            ["pt-pt"] = "por",
            ["pt-br"] = "pob",
            ["nl"] = "dut",
            ["sv"] = "swe",
            ["da"] = "dan",
            ["no"] = "nor",
            ["fi"] = "fin",
            ["is"] = "ice",
            ["pl"] = "pol",
            ["cs"] = "cze",
            ["sk"] = "slo",
            ["sl"] = "slv",
            ["hu"] = "hun",
            ["ro"] = "rum",
            ["bg"] = "bul",
            ["hr"] = "hrv",
            ["sr"] = "srp",
            ["bs"] = "bos",
            ["mk"] = "mac",
            ["el"] = "gre",
            ["tr"] = "tur",
            ["ru"] = "rus",
            ["uk"] = "ukr",
            ["be"] = "bel",
            ["he"] = "heb",
            ["ar"] = "ara",
            ["fa"] = "per",
            ["hi"] = "hin",
            ["bn"] = "ben",
            ["ta"] = "tam",
            ["te"] = "tel",
            ["ml"] = "mal",
            ["mr"] = "mar",
            ["ur"] = "urd",
            ["th"] = "tha",
            ["vi"] = "vie",
            ["id"] = "ind",
            ["ms"] = "may",
            ["tl"] = "tgl",
            ["zh-cn"] = "chi",
            ["zh-tw"] = "chi",
            ["zh-ca"] = "chi",
            ["ja"] = "jpn",
            ["ko"] = "kor",
            ["ka"] = "geo",
            ["hy"] = "arm",
            ["az-az"] = "aze",
            ["az-zb"] = "aze",
            ["kk"] = "kaz",
            ["uz"] = "uzb",
            ["km"] = "khm",
            ["my"] = "bur",
            ["ne"] = "nep",
            ["si"] = "sin",
            ["ca"] = "cat",
            ["gl"] = "glg",
            ["eu"] = "baq",
            ["cy"] = "wel",
            ["ga"] = "gle",
            ["gd"] = "gla",
            ["eo"] = "epo",
            ["af"] = "afr",
            ["sw"] = "swa",
            ["sq"] = "alb",
            ["am"] = "amh",
            ["so"] = "som",
            ["ps"] = "pus",
            ["ku"] = "kur",
        };

    /// <summary>
    /// ISO spelling → site code. The return path of the table above; the regional variants that
    /// have no ISO code of their own are listed next to it explicitly.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> ByIso = BuildByIso();

    /// <summary>Gets the closed list of codes this site carries — there is no empty one.</summary>
    public static IReadOnlyList<string> Supported { get; } = Known.ToList();

    /// <summary>
    /// The language code the site understands — from an ISO code, from the site's code
    /// itself or from a specification with region (<c>pt-BR</c>, <c>zh-Hans</c>).
    /// <para>
    /// The region only decides where the site separates the language by it: <c>pt-BR</c> is
    /// Brazilian Portuguese (<c>pt-br</c>), <c>pt-PT</c> and <c>pt</c> are European
    /// (<c>pt-pt</c>). For all other languages the region drops out (<c>zh-Hans</c> → <c>zh-cn</c>).
    /// Unknown means unknown: null, not the first letter.
    /// </para>
    /// </summary>
    /// <param name="code">The incoming code, in any spelling.</param>
    /// <returns>A code of the site, or null.</returns>
    public static string? ToSite(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var text = code.Trim().ToLowerInvariant().Replace('_', '-');

        // The two Portuguese versions are the one place where the region IS the language.
        if (string.Equals(text, "pt-br", StringComparison.Ordinal)
            || string.Equals(text, "pob", StringComparison.Ordinal))
        {
            return "pt-br";
        }

        if (string.Equals(text, "pt-pt", StringComparison.Ordinal))
        {
            return "pt-pt";
        }

        // Chinese: the site carries three versions; without a specification it is the simplified one (as the
        // site itself carries them in the majority) — the region decides, otherwise it stays <c>zh-cn</c>.
        if (string.Equals(text, "zh-tw", StringComparison.Ordinal)
            || string.Equals(text, "zh-hant", StringComparison.Ordinal))
        {
            return "zh-tw";
        }

        var bindestrich = text.IndexOf('-', StringComparison.Ordinal);
        var basis = bindestrich > 0 ? text[..bindestrich] : text;
        if (string.Equals(basis, "zh", StringComparison.Ordinal))
        {
            return "zh-cn";
        }

        if (ByIso.TryGetValue(basis, out string? target))
        {
            return target;
        }

        // Already a code of the site (<c>de</c>, <c>en</c>)?
        return Known.Contains(text) ? text : null;
    }

    /// <summary>
    /// The return path: site code → ISO 639-2/T in upper case (<c>DEU</c>, <c>ENG</c>) —
    /// the same spelling the inventory carries. Unknown yields null; the boundary then falls back to
    /// the official table.
    /// </summary>
    /// <param name="siteCode">The site's code.</param>
    /// <returns>The ISO code, or null.</returns>
    public static string? FromSite(string? siteCode)
    {
        if (string.IsNullOrWhiteSpace(siteCode))
        {
            return null;
        }

        var text = siteCode.Trim().ToLowerInvariant().Replace('_', '-');
        if (!BySite.TryGetValue(text, out string? iso))
        {
            // No entry in the table: the official list may still know the two-letter code.
            return text.Length == 2 && LanguageMapper.KnowsTwoLetter(text)
                ? LanguageMapper.Canonical(text)
                : null;
        }

        return LanguageMapper.Canonical(iso);
    }

    /// <summary>
    /// The THREE-letter code the upload requires (<c>sublanguageid</c>: <c>ger</c>,
    /// <c>eng</c>) — measured against the route and the house's upload scripts.
    /// <para>
    /// The source writes the bibliographic form there, not our terminological one: <c>DEU</c>
    /// becomes <c>ger</c>. Brazilian Portuguese has a code of its own (<c>pob</c>), because the
    /// site separates the two Portuguese versions.
    /// </para>
    /// </summary>
    /// <param name="code">A language code, in any spelling.</param>
    /// <returns>The three-letter code, or null when the site does not carry the language.</returns>
    public static string? UploadCode(string? code)
    {
        if (ToSite(code) is not { } site)
        {
            return null;
        }

        if (string.Equals(site, "pt-br", StringComparison.Ordinal))
        {
            return "pob";
        }

        return BySite.TryGetValue(site, out string? iso)
            ? LanguageMapper.ToIso6392(iso)
            : null;
    }

    /// <summary>
    /// Builds the return path from the table. Two site codes may point to the same ISO code
    /// (<c>sp</c>/<c>ea</c> are both Spanish); the FIRST entry wins, and the
    /// regional variants with their own code are set explicitly after them, so that they are not
    /// overwritten.
    /// </summary>
    /// <returns>ISO code → site code.</returns>
    private static IReadOnlyDictionary<string, string> BuildByIso()
    {
        var mapTable = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pairItem in BySite)
        {
            mapTable.TryAdd(pairItem.Value, pairItem.Key);
        }

        // The exceptions in which the regional variant is the language.
        mapTable["pob"] = "pt-br";
        mapTable["por"] = "pt-pt";
        mapTable["chi"] = "zh-cn";

        // Codes that old inventories and ffprobe still carry: Norwegian is ONE language (the
        // site carries only <c>no</c>), <c>scc</c> is the Serbo-Croatian code withdrawn in 2017,
        // <c>mol</c> the Moldavian that merged into Romanian in 2008.
        mapTable.TryAdd("nob", "no");
        mapTable.TryAdd("nno", "no");
        mapTable.TryAdd("scc", "sr");
        mapTable.TryAdd("mol", "ro");

        // The official table knows both three-letter forms; the second points to the same code.
        foreach (string form in new[]
        {
            "deu", "fra", "zho", "ces", "ell", "ron", "slk", "isl", "kat", "sqi", "hye", "eus", "mya", "mkd",
            "fas", "nld", "nob", "nno", "scc",
        })
        {
            if (LanguageMapper.ToIso6392(form) is { } bibliografisch
                && mapTable.TryGetValue(bibliografisch, out string? site))
            {
                mapTable.TryAdd(form, site);
            }
        }

        return mapTable;
    }
}
