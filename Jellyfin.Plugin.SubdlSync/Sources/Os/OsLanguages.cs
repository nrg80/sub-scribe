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
/// Die Sprachen DIESER Seite — gemessen an <c>GET /infos/languages</c> am 29.11.2026: 105 Kennzeichen,
/// jedes mit genau zwei Feldern (<c>language_code</c>, <c>language_name</c>). Die Codes sind die
/// Zweisteller der Seite, mit eigenen Regionalformen (<c>pt-pt</c>, <c>pt-br</c>, <c>zh-cn</c>,
/// <c>zh-tw</c>) und einigen Kennzeichen, die keine ISO-639-1-Codes sind (<c>at</c> für Asturisch,
/// <c>pr</c> für Dari, <c>sp</c>/<c>ea</c> für die beiden spanischen Fassungen, <c>sy</c> für Syrisch).
/// <para>
/// Die Umrechnung steht hier und nicht im Client: sie ist ein Datenwert der Quelle, und der Client
/// bekommt sie fertig gereicht (dieselbe Trennung wie bei den drei anderen Quellen).
/// </para>
/// <para>
/// Warum eine eigene Tafel, obwohl <c>/infos/languages</c> existiert: die Sprachauskunft der Grenze
/// (<see cref="SourceLanguageVoice"/>) ist eine SYNCHRONE Rechnung — sie wird auf der Karte und im Lauf
/// ohne Netz gefragt. Die Antwort der Seite ist die Prüfung dieser Tafel, nicht ihr Ersatz; die Liste
/// unten ist gegen sie abgeglichen.
/// </para>
/// </summary>
public static class OsLanguages
{
    /// <summary>
    /// Die geschlossenen Kennzeichen der Seite, wie <c>GET /infos/languages</c> sie am 29.11.2026 nannte
    /// (105 Stück, in der Reihenfolge der Antwort).
    /// </summary>
    private const string SiteCodes =
        "ab,af,sq,am,ar,an,hy,as,at,az-az,eu,be,bn,bs,br,bg,my,ca,ze,zh-ca,zh-cn,zh-tw,hr,cs,da,pr,nl,en,"
        + "eo,et,ex,fi,fr,gd,gl,ka,de,el,he,hi,hu,is,ig,id,ia,ga,it,ja,kn,kk,km,ko,ku,lv,lt,lb,mk,ms,ml,ma,"
        + "mr,mn,me,nv,ne,se,no,oc,or,fa,pl,pt-pt,pt-br,pm,ps,ro,ru,sx,sr,sd,si,sk,sl,so,az-zb,es,sp,ea,sw,"
        + "sv,sy,tl,ta,tt,te,tm-td,th,tp,tr,tk,uk,ur,uz,vi,cy";

    private static readonly HashSet<string> Known =
        new(SiteCodes.Split(',', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    /// <summary>
    /// Kennzeichen der Seite → ISO 639-2/B. Aufgenommen ist, was der Bestand führt und was die Seite
    /// anders schreibt als die Norm; der Rest wird über den Zweisteller der Norm aufgelöst. Ein Code,
    /// der hier fehlt, wird NICHT geraten (F-M798) — die Suche lässt die Sprache dann weg und die
    /// Abgabe wird mit dem Code der Sprache abgelehnt.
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
    /// ISO-Schreibweise → Kennzeichen der Seite. Der Rückweg der Tafel oben; die Regionalformen, die
    /// keine eigene ISO-Kennung haben, stehen ausdrücklich daneben.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> ByIso = BuildByIso();

    /// <summary>Gets die geschlossene Liste der Kennzeichen, die diese Seite führt — leer gibt es nicht.</summary>
    public static IReadOnlyList<string> Supported { get; } = Known.ToList();

    /// <summary>
    /// Der Sprachcode, den die Seite versteht — aus einem ISO-Kennzeichen, dem Kennzeichen der Seite
    /// selbst oder einer Angabe mit Region (<c>pt-BR</c>, <c>zh-Hans</c>).
    /// <para>
    /// Die Region entscheidet nur dort, wo die Seite die Sprache danach trennt: <c>pt-BR</c> ist
    /// brasilianisches Portugiesisch (<c>pt-br</c>), <c>pt-PT</c> und <c>pt</c> sind europäisches
    /// (<c>pt-pt</c>). Bei allen anderen Sprachen fällt die Region weg (<c>zh-Hans</c> → <c>zh-cn</c>).
    /// Unbekannt heißt unbekannt: null, nicht der erste Buchstabe.
    /// </para>
    /// </summary>
    /// <param name="code">Der ankommende Code, in beliebiger Schreibweise.</param>
    /// <returns>Ein Kennzeichen der Seite, oder null.</returns>
    public static string? ToSite(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var text = code.Trim().ToLowerInvariant().Replace('_', '-');

        // Die beiden portugiesischen Fassungen sind die eine Stelle, an der die Region die Sprache IST.
        if (string.Equals(text, "pt-br", StringComparison.Ordinal)
            || string.Equals(text, "pob", StringComparison.Ordinal))
        {
            return "pt-br";
        }

        if (string.Equals(text, "pt-pt", StringComparison.Ordinal))
        {
            return "pt-pt";
        }

        // Chinesisch: die Seite führt drei Fassungen; ohne Angabe ist es die vereinfachte (so wie die
        // Seite selbst ihre Mehrheit führt) — die Region entscheidet, sonst bleibt es <c>zh-cn</c>.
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

        if (ByIso.TryGetValue(basis, out string? ziel))
        {
            return ziel;
        }

        // Schon ein Kennzeichen der Seite (<c>de</c>, <c>en</c>)?
        return Known.Contains(text) ? text : null;
    }

    /// <summary>
    /// Der Rückweg: Kennzeichen der Seite → ISO 639-2/T in Großbuchstaben (<c>DEU</c>, <c>ENG</c>) —
    /// dieselbe Schreibweise, die der Bestand führt. Unbekanntes ergibt null; die Grenze fällt dann auf
    /// die amtliche Tabelle zurück.
    /// </summary>
    /// <param name="siteCode">Das Kennzeichen der Seite.</param>
    /// <returns>Das ISO-Kennzeichen, oder null.</returns>
    public static string? FromSite(string? siteCode)
    {
        if (string.IsNullOrWhiteSpace(siteCode))
        {
            return null;
        }

        var text = siteCode.Trim().ToLowerInvariant().Replace('_', '-');
        if (!BySite.TryGetValue(text, out string? iso))
        {
            // Kein Eintrag in der Tafel: die amtliche Liste kann den Zweisteller trotzdem kennen.
            return text.Length == 2 && LanguageMapper.KnowsTwoLetter(text)
                ? LanguageMapper.Canonical(text)
                : null;
        }

        return LanguageMapper.Canonical(iso);
    }

    /// <summary>
    /// Das DREI-buchstabige Kennzeichen, das die Abgabe verlangt (<c>sublanguageid</c>: <c>ger</c>,
    /// <c>eng</c>) — gemessen an der Route und an den Upload-Skripten des Hauses.
    /// <para>
    /// Die Quelle schreibt dort die bibliografische Form, nicht unsere terminologische: aus <c>DEU</c>
    /// wird <c>ger</c>. Brasilianisches Portugiesisch hat ein eigenes Kennzeichen (<c>pob</c>), weil die
    /// Seite die beiden portugiesischen Fassungen trennt.
    /// </para>
    /// </summary>
    /// <param name="code">Ein Sprachkennzeichen, in beliebiger Schreibweise.</param>
    /// <returns>Das dreistellige Kennzeichen, oder null, wenn die Seite die Sprache nicht führt.</returns>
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
    /// Baut den Rückweg aus der Tafel. Zwei Kennzeichen der Seite dürfen auf dasselbe ISO-Kennzeichen
    /// zeigen (<c>sp</c>/<c>ea</c> sind beide Spanisch); der ERSTE Eintrag gewinnt, und die
    /// Regionalformen mit eigenem Code werden ausdrücklich danach gesetzt, damit sie nicht überschrieben
    /// werden.
    /// </summary>
    /// <returns>ISO-Kennzeichen → Kennzeichen der Seite.</returns>
    private static IReadOnlyDictionary<string, string> BuildByIso()
    {
        var karte = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> paar in BySite)
        {
            karte.TryAdd(paar.Value, paar.Key);
        }

        // Die Ausnahmen, in denen die Regionalform die Sprache ist.
        karte["pob"] = "pt-br";
        karte["por"] = "pt-pt";
        karte["chi"] = "zh-cn";

        // Kennzeichen, die alte Bestände und ffprobe weiter führen: Norwegisch ist EINE Sprache (die
        // Seite führt nur <c>no</c>), <c>scc</c> ist das 2017 zurückgezogene Serbokroatisch-Kennzeichen,
        // <c>mol</c> das 2008 in Rumänisch aufgegangene Moldauisch.
        karte.TryAdd("nob", "no");
        karte.TryAdd("nno", "no");
        karte.TryAdd("scc", "sr");
        karte.TryAdd("mol", "ro");

        // Die amtliche Tabelle kennt beide dreistelligen Formen; die zweite zeigt auf denselben Code.
        foreach (string form in new[]
        {
            "deu", "fra", "zho", "ces", "ell", "ron", "slk", "isl", "kat", "sqi", "hye", "eus", "mya", "mkd",
            "fas", "nld", "nob", "nno", "scc",
        })
        {
            if (LanguageMapper.ToIso6392(form) is { } bibliografisch
                && karte.TryGetValue(bibliografisch, out string? site))
            {
                karte.TryAdd(form, site);
            }
        }

        return karte;
    }
}
