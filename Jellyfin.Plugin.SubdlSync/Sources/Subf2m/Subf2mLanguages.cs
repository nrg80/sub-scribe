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
/// Die Sprachen dieser Seite — sie stehen als KENNUNG IM PFAD: <c>/subtitles/&lt;film&gt;/&lt;kennung&gt;</c>.
/// Die Tafel ist am 09.12.2026 aus 60 Filmen geerntet (Kennungen von den Filmseiten abgelesen, dann je
/// Kennung eine Seite geöffnet und den ausgeschriebenen Namen gelesen): <b>59 Kennungen</b>, jede mit
/// einer Seite und mindestens einem Eintrag.
/// <para>
/// Die Seite schreibt eigene Namen und macht eigene Fehler, die hier ausdrücklich stehen:
/// <c>ukranian</c> (Ukrainian), <c>brazillian-portuguese</c>, <c>chinese-bg-code</c> (vereinfachtes
/// Chinesisch, GB), <c>big_5_code</c> (traditionelles Chinesisch, Big5, mit UNTERSTRICH) und
/// <c>english-german</c> (gemischte Ausgabe). Wer sie „richtig" schreibt, bekommt nichts.
/// </para>
/// <para>
/// ZWEI KENNUNGEN TRAGEN EINEN UNTERSTRICH — <c>farsi_persian</c> und <c>big_5_code</c>. Der erste
/// Erntelauf las nur <c>[a-z0-9-]</c> und übersah beide; Persisch stand deshalb fälschlich auf
/// „führt die Seite nicht". Eine unbekannte Kennung antwortet übrigens NICHT mit 404, sondern liefert
/// die ganze Filmliste unter fremden Sprachpfaden — deshalb prüft die Engine den ausgeschriebenen
/// Sprachnamen jedes Eintrags gegen die gewünschte Sprache.
/// </para>
/// <para>
/// Der ausgeschriebene Name ist die Wahrheit, die CSS-Klasse ist es nicht: auf JEDER Sprachseite steht
/// <c>class='language farsi-persian'</c>, unabhängig von der Sprache. Ein Filter darauf findet nichts.
/// </para>
/// </summary>
public static class Subf2mLanguages
{
    /// <summary>Kennung im Pfad → ISO-Kennzeichen (zwei- oder dreistellig, der Kanon macht daraus die Form des Bestands).</summary>
    private static readonly IReadOnlyDictionary<string, string> BySite = BuildBySite();

    /// <summary>Ausgeschriebener Name (klein) → Kennung im Pfad.</summary>
    private static readonly IReadOnlyDictionary<string, string> ByName = BuildByName();

    /// <summary>ISO-Kennzeichen des Bestands → Kennung im Pfad.</summary>
    private static readonly IReadOnlyDictionary<string, string> ByIso = BuildByIso();

    /// <summary>
    /// Gets die geschlossene Liste der Sprachkennungen dieser Seite — 59 Stück.
    /// </summary>
    public static IReadOnlyList<string> Supported => BySite.Keys.ToList();

    /// <summary>
    /// Der Code, den die Seite im Pfad versteht: aus einem ISO-Kennzeichen (zwei- oder dreistellig),
    /// aus einem Namen der Seite oder aus einer Angabe mit Region.
    /// </summary>
    /// <param name="code">Der ankommende Code, in beliebiger Schreibweise.</param>
    /// <returns>Eine Kennung aus <see cref="Supported"/>, oder null.</returns>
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

        // Die Stellen, an denen die REGION die Sprache ist.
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

        // Chinesisch ohne Angabe ist die vereinfachte Fassung — dieselbe Entscheidung wie bei den
        // anderen Quellen (zh-cn).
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

        return ByIso.TryGetValue(LanguageMapper.Canonical(basis) ?? string.Empty, out string? kennung)
            ? kennung
            : null;
    }

    /// <summary>
    /// Der Rückweg: Kennung der Seite oder ausgeschriebener Name → ISO-Kennzeichen des Bestands
    /// (<c>DEU</c>, <c>ENG</c>).
    /// </summary>
    /// <param name="siteCode">Die Kennung oder der Name, wie die Seite sie führt.</param>
    /// <returns>Das ISO-Kennzeichen, oder null.</returns>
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

        // Die Seite schreibt Namen mit Schraegstrich ("Farsi/Persian") und mit Komma
        // ("Cambodian/Khmer") — als Trenner zaehlt hier alles, was kein Buchstabe ist.
        string alsName = text.Replace('-', ' ').Replace('/', ' ').Replace(',', ' ');
        if (ByName.TryGetValue(alsName, out string? perName)
            && BySite.TryGetValue(perName, out string? ausName))
        {
            return LanguageMapper.Canonical(ausName);
        }

        return LanguageMapper.MapToSubdlName(text.Replace('-', ' ')) is { } zwei
            ? LanguageMapper.Canonical(zwei)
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
        foreach (KeyValuePair<string, string> paar in BySite)
        {
            string name = paar.Key.Replace('-', ' ').Replace('_', ' ');
            tafel.TryAdd(name, paar.Key);
        }

        // Die Namen, die die Seite selbst schreibt und die kein Schlüssel sind.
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
        foreach (KeyValuePair<string, string> paar in BySite)
        {
            string? kanon = LanguageMapper.Canonical(paar.Value.Replace("zh-hant", "zh", StringComparison.Ordinal));
            if (kanon is not null)
            {
                tafel.TryAdd(kanon, paar.Key);
            }
        }

        // Regionalformen und Sammelkennzeichen, die der Kanon nicht trennt.
        tafel["POR"] = "portuguese";
        tafel["ZHO"] = "chinese-bg-code";
        tafel["FAS"] = "farsi_persian";
        tafel["PER"] = "farsi_persian";
        return tafel;
    }
}
