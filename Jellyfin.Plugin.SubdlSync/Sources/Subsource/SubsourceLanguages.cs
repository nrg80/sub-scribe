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
/// Die Sprachen DIESER Seite — sie schreibt sie als ENGLISCHEN NAMEN in Kleinschreibung, nicht als
/// Kennzeichen: <c>language=german</c>, <c>language=english</c>. Gemessen am 30.11.2026 am
/// Sprachfeld der Suche und an den Einträgen selbst.
/// <para>
/// WARUM DIE NAMEN SO GENAU STEHEN MÜSSEN. Ein Wert, den die Seite nicht kennt, filtert NICHT auf
/// „alle Sprachen", sondern liefert NULL Einträge (gemessen: <c>language=de</c> → 0 Zeilen für eine
/// Staffel mit 338 Untertiteln). Ein ISO-Kennzeichen an dieser Stelle kostet also die ganze Suche,
/// nicht nur die Filterung. Die Tafel führt deshalb die Namen der Seite, und <see cref="FromSite"/>
/// liest den Namen, den die Antwort je Eintrag mitbringt, in unsere Schreibweise zurück.
/// </para>
/// <para>
/// GEMESSEN sind die Namen, die im ersten Block von <see cref="BySite"/> stehen (aus dem
/// Neuzugangs-Feed und aus zwei Titeln mit breiter Sprachabdeckung gelesen, 30.11.2026). Der zweite
/// Block folgt der Systematik der Seite (englischer Sprachname, kleingeschrieben, Unterstriche statt
/// Leerzeichen) und ist NICHT einzeln gemessen; ein falscher Name kostet dort keine falsche Sprache,
/// weil der Client die Sprache jedes Eintrags prüft und eine leere Antwort ohne Filter wiederholt
/// (<see cref="SubsourceEngine"/>).
/// </para>
/// <para>
/// Die Seite führt ihre EIGENEN Schreibweisen, und drei davon sind Fehler der Seite, die hier
/// ausdrücklich stehen: <c>big_5_code</c> (traditionelles Chinesisch, Big5), <c>chinese_bg_code</c>
/// (vereinfachtes Chinesisch, GB), <c>espranto</c> (Esperanto) und <c>gaelician</c> (Galicisch).
/// Wer sie „richtig" schreibt, bekommt nichts.
/// </para>
/// </summary>
public static class SubsourceLanguages
{
    /// <summary>
    /// Name der Seite → ISO 639-2 (in der bibliografischen Form, wie sie die Grenze führt). Der erste
    /// Eintrag einer Sprache gewinnt beim Rückweg; die Regionalformen, die die Seite trennt, stehen
    /// ausdrücklich daneben.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> BySite = BuildBySite();

    /// <summary>ISO 639-2/T → Name der Seite; der Rückweg der Tafel oben.</summary>
    private static readonly IReadOnlyDictionary<string, string> ByIso = BuildByIso();

    /// <summary>
    /// Gets die geschlossene Liste der Namen, die diese Seite führt — leer gibt es nicht.
    /// </summary>
    public static IReadOnlyList<string> Supported => BySite.Keys.ToList();

    /// <summary>
    /// Der Name, den die Seite versteht — aus einem ISO-Kennzeichen (zwei- oder dreistellig, beide
    /// Formen), aus einem Namen der Seite selbst oder aus einer Angabe mit Region (<c>pt-BR</c>,
    /// <c>zh-Hant</c>).
    /// <para>
    /// Die Region entscheidet nur dort, wo die Seite die Sprache danach trennt: brasilianisches
    /// Portugiesisch (<c>brazilian_portuguese</c>) gegen europäisches (<c>portuguese</c>),
    /// traditionelles Chinesisch (<c>big_5_code</c>) gegen vereinfachtes (<c>chinese_bg_code</c>).
    /// Unbekannt heißt unbekannt: null, nicht der erste Buchstabe (F-M798).
    /// </para>
    /// </summary>
    /// <param name="code">Der ankommende Code, in beliebiger Schreibweise.</param>
    /// <returns>Ein Name aus <see cref="Supported"/>, oder null.</returns>
    public static string? ToSite(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var text = code.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');

        // Schon ein Name der Seite? (deutsche Schreibweise mit Unterstrichen, oder der Name der Seite
        // selbst — <c>german</c>, <c>big_5_code</c>.)
        if (BySite.ContainsKey(text))
        {
            return text;
        }

        // Die drei Stellen, an denen die REGION die Sprache ist.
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

        // Der Grundcode vor Region oder Skript.
        int schnitt = text.IndexOf('_', StringComparison.Ordinal);
        var basis = schnitt > 0 ? text[..schnitt] : text;

        // Chinesisch ohne Angabe ist die vereinfachte Fassung — dieselbe Entscheidung wie bei den
        // anderen Quellen (<c>zh-cn</c>).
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
    /// Der Rückweg: Name der Seite → ISO 639-2/T in Großbuchstaben (<c>DEU</c>, <c>ENG</c>) — dieselbe
    /// Schreibweise, die der Bestand führt.
    /// <para>
    /// Die Tafel gewinnt; was sie nicht führt, wird über den englischen Sprachnamen der amtlichen
    /// Liste aufgelöst (<c>german</c> → <c>de</c> → <c>DE</c> → <c>DEU</c>). Was auch das nicht kennt,
    /// ist null — die Grenze fällt dann auf die amtliche Tabelle zurück und der Lauf sieht ein
    /// Kennzeichen, das er nicht führt.
    /// </para>
    /// </summary>
    /// <param name="siteName">Der Name der Seite, wie ein Eintrag ihn nennt.</param>
    /// <returns>Das ISO-Kennzeichen, oder null.</returns>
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

        // Kein Eintrag in der Tafel: der englische Name der amtlichen Liste.
        return LanguageMapper.MapToSubdlName(text.Replace('_', ' ')) is { } zwei
            ? LanguageMapper.Canonical(zwei)
            : null;
    }

    /// <summary>
    /// Baut die Tafel Name → ISO. Die gemessenen Namen stehen vorn und einzeln; die übrigen folgen der
    /// Systematik der Seite.
    /// </summary>
    /// <returns>Die Tafel.</returns>
    private static IReadOnlyDictionary<string, string> BuildBySite()
    {
        var tafel = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // Gemessen (30.11.2026) — der Kern.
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

            // Systematik der Seite (nicht einzeln gemessen): englischer Sprachname, kleingeschrieben.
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
    /// Baut den Rückweg aus der Tafel. Zwei Namen dürfen auf dasselbe Kennzeichen zeigen
    /// (<c>spanish</c>/<c>spanish_spain</c> sind beide Spanisch) — der ERSTE gewinnt; die Fassungen, die
    /// die Seite trennt, werden ausdrücklich danach gesetzt, damit sie nicht überschrieben werden.
    /// </summary>
    /// <returns>ISO 639-2/T in Großbuchstaben → Name der Seite.</returns>
    private static IReadOnlyDictionary<string, string> BuildByIso()
    {
        var karte = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> paar in BySite)
        {
            if (LanguageMapper.Canonical(paar.Value) is { } iso)
            {
                karte.TryAdd(iso, paar.Key);
            }
        }

        // Die Ausnahmen, in denen die Regionalform die Sprache ist.
        karte["POB"] = "brazilian_portuguese";
        karte["POR"] = "portuguese";
        karte["ZHO"] = "chinese_bg_code";
        karte["FRA"] = "french";
        karte["SPA"] = "spanish";

        return karte;
    }
}
