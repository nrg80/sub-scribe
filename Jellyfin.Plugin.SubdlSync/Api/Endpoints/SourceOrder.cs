// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version. Sub Scribe is distributed WITHOUT ANY WARRANTY;
// without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
// PARTICULAR PURPOSE. See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Sources;

namespace Jellyfin.Plugin.SubScribe.Api.Endpoints;

/// <summary>
/// F-M504/F-M509/F-M768: die Reihenfolge, in der die Quellen gefragt werden — EINE Stelle für beide
/// Richtungen, und seit F-M768 eine Aussage über die SITZE der Registry, nicht über Namen.
/// <para>
/// DIE REGELN SIND DATEN. Welche Quelle welche Medienart bedient (<see cref="SourceCapabilities.Serves"/>),
/// welche zwei Adressen sich einen Platz teilen (<see cref="SourceCapabilities.Seat"/>) und welche Quelle
/// die Hauptsuche führt (<see cref="SourceCapabilities.IsMainSearch"/>) sagen die Quellen selbst. Diese
/// Klasse sortiert nur noch:
/// </para>
/// <list type="number">
/// <item><description>die gespeicherte Liste des Betreibers (<c>SourceOrderList</c>) in ihrer Reihenfolge —
/// ein Name, den dieser Build nicht kennt, fällt weg, und eine Adresse einer Familie wird auf die Adresse
/// aufgelöst, die die Medienart bedient;</description></item>
/// <item><description>was die Liste nicht nennt, kommt dahinter: zuerst der Sitz, den die alte
/// Zwei-Werte-Einstellung führt (<c>DownloadOrder</c>), dann die Hauptsuche, dann alle übrigen Sitze dieser
/// Medienart in Registry-Reihenfolge.</description></item>
/// </list>
/// <para>
/// KEIN NAMENSVERGLEICH. Bis F-M767 standen hier <c>FamilyPage</c>, <c>InFamily</c> und <c>AppliesTo</c> als
/// <c>switch</c> über genau drei Aufzählungswerte; eine vierte Quelle musste dort eingetragen werden. Jetzt
/// entscheidet die Registry über ihre Sitze, und eine neue Quelle ist eine Zeile in <c>SourceRegistry.Seats</c>.
/// </para>
/// </summary>
public static class SourceOrder
{
    /// <summary>
    /// F-M504: die Quelle, deren Abfrage die Hauptsuche selbst fährt — als Aufzählungswert nur noch für die
    /// Oberfläche und die Prüfungen. Der Ablauf fragt <see cref="SourceCapabilities.IsMainSearch"/>.
    /// </summary>
    public const SubtitleProvider MainSearch = SubtitleProvider.Subdl;

    /// <summary>
    /// F-M509: gehört diese Adresse zu einer FAMILIE (mehrere Adressen, ein Platz)? Die Antwort kommt aus
    /// dem Sitz der Quelle (<see cref="SourceCapabilities.Family"/>).
    /// </summary>
    /// <param name="provider">Die Adresse.</param>
    /// <returns>Wahr für eine Adresse einer Familie.</returns>
    public static bool InFamily(SubtitleProvider provider) =>
        SourceRegistry.Seat(KeyOf(provider)) is { Family.Length: > 0 };

    /// <summary>
    /// F-M509: die Adresse, unter der die Familie diese Medienart führt. Das ist die einzige Stelle, an der
    /// die Medienart eine Adresse auswählt — und sie tut es über die Fähigkeiten der Sitze, nicht über Namen.
    /// </summary>
    /// <param name="isSeries">Wahr für eine Serie, falsch für einen Film (aus TMDb).</param>
    /// <returns>Die zuständige Adresse der Familie.</returns>
    public static SubtitleProvider FamilyPage(bool isSeries) =>
        Provider(FamilySeat(SourceRegistry.Seats, isSeries).Key) ?? MainSearch;

    /// <summary>
    /// F-M509: führt die Familie die Frage-Reihenfolge an? Die Einstellung ist eine Aussage über den Platz,
    /// nicht über eine ihrer beiden Adressen.
    /// </summary>
    /// <param name="order">Die gespeicherte Reihenfolge.</param>
    /// <returns>Wahr, wenn die Familie zuerst gefragt wird.</returns>
    public static bool FamilyFirst(PluginConfiguration.DownloadSourceOrder order) => order switch
    {
        PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst => true,
        PluginConfiguration.DownloadSourceOrder.SubdlFirst => false,

        // Ein unbekannter Zahlenwert kann nur aus einer von Hand geschriebenen Datei kommen. Er fuehrt
        // die Familie — so, wie der Vorgabewert der Einstellung steht — statt still die Hauptsuche
        // vorne einzusetzen.
        _ => true,
    };

    /// <summary>
    /// F-M507: ist diese Adresse für diese MEDIENART zuständig? Gefragt wird der Sitz der Quelle
    /// (<see cref="SourceCapabilities.Serves"/>); die Medienart kommt aus der TMDb-Auflösung, nie aus einem
    /// Dateinamen und nie aus einem Bibliotheksnamen.
    /// </summary>
    /// <param name="provider">Die Quelle.</param>
    /// <param name="isSeries">Wahr für eine Serie, falsch für einen Film (aus TMDb).</param>
    /// <returns>Wahr, wenn diese Quelle für diese Medienart gefragt werden darf.</returns>
    public static bool AppliesTo(SubtitleProvider provider, bool isSeries) =>
        SourceRegistry.Seat(KeyOf(provider))?.Serves(isSeries) ?? false;

    /// <summary>
    /// F-M509: die beiden Sitze in Frage-Reihenfolge — der Sitz der Medienart und die Hauptsuche. Genau zwei
    /// Einträge, in jeder Medienart.
    /// </summary>
    /// <param name="order">Die gespeicherte Reihenfolge (Familien-Ebene).</param>
    /// <param name="isSeries">Wahr für eine Serie, falsch für einen Film.</param>
    /// <returns>Die zuständigen Quellen, zuerst gefragte zuerst.</returns>
    public static IReadOnlyList<SubtitleProvider> ForMedia(
        PluginConfiguration.DownloadSourceOrder order, bool isSeries)
        => Lead(SourceRegistry.Seats, order, isSeries)
            .Select(caps => Provider(caps.Key))
            .Where(provider => provider is not null)
            .Select(provider => provider!.Value)
            .ToList();

    /// <summary>
    /// F-M698: die Quellenschlüssel, wie die Oberfläche sie führt — in Registry-Reihenfolge.
    /// </summary>
    /// <returns>Alle Quellen in fester Reihenfolge.</returns>
    public static IReadOnlyList<string> Keys() => SourceRegistry.Seats.Select(seat => seat.Key).ToList();

    /// <summary>
    /// F-M867: die Anzeigereihenfolge als Schlüssel — die gespeicherte Liste des Betreibers zuerst, dann
    /// die Sitze, die sie nicht nennt. Ohne Medienart: sie ordnet den Reiter, nicht eine Richtung, und
    /// der alte Zwei-Werte-Vorlauf (<see cref="Sits"/>) gilt hier NICHT — er stellte tvsubtitles vor die
    /// Hauptsuche und damit die Balken in eine Reihenfolge, die der Betreiber nicht gesetzt hat.
    /// </summary>
    /// <param name="config">Die Konfiguration dieses Laufs, oder null.</param>
    /// <returns>Alle Quellenschlüssel in Anzeigereihenfolge.</returns>
    public static IReadOnlyList<string> DisplayKeys(PluginConfiguration? config)
    {
        var reihe = new List<string>();
        foreach (SubtitleProvider anbieter in Parse(config?.SourceOrderList))
        {
            string key = KeyOf(anbieter);
            if (!reihe.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                reihe.Add(key);
            }
        }

        foreach (SourceCapabilities sitz in SourceRegistry.Seats)
        {
            if (!reihe.Contains(sitz.Key, StringComparer.OrdinalIgnoreCase))
            {
                reihe.Add(sitz.Key);
            }
        }

        return reihe;
    }

    /// <summary>
    /// F-M698: ein Quellenschlüssel als Anbieter — null, wenn diese Fassung den Namen nicht kennt.
    /// Unbekanntes wird übersprungen, nicht geraten.
    /// </summary>
    /// <param name="key">Der Schlüssel aus der Liste.</param>
    /// <returns>Der Anbieter oder null.</returns>
    public static SubtitleProvider? Provider(string? key) => Provenance.Provider(key);

    /// <summary>
    /// F-M698: der Quellenschlüssel eines Anbieters — die Umkehrung, damit die Oberfläche und die Liste
    /// dieselben Wörter benutzen. Die eine Abbildung steht in <see cref="Provenance.Name"/>.
    /// </summary>
    /// <param name="provider">Der Anbieter.</param>
    /// <returns>Sein Schlüssel.</returns>
    public static string KeyOf(SubtitleProvider provider) => Provenance.Name(provider);

    /// <summary>
    /// F-M698: die gespeicherte Liste als Anbieter, in der gespeicherten Reihenfolge.
    /// </summary>
    /// <param name="list">Die Liste aus der Konfiguration (durch Komma getrennt).</param>
    /// <returns>Die Anbieter; leer, wenn nichts gespeichert ist.</returns>
    public static IReadOnlyList<SubtitleProvider> Parse(string? list)
    {
        var ergebnis = new List<SubtitleProvider>();
        foreach (string teil in Split(list))
        {
            if (Provider(teil) is { } anbieter && !ergebnis.Contains(anbieter))
            {
                ergebnis.Add(anbieter);
            }
        }

        return ergebnis;
    }

    /// <summary>
    /// F-M768: die Reihenfolge für EINE Medienart als SITZE. Das ist die eine Umsetzung; die
    /// Anbieter-Fassung (<see cref="Sequence(PluginConfiguration?, bool)"/>) und die Engine-Fassung
    /// (<see cref="Engines(SourceRegistry, PluginConfiguration?, bool)"/> und
    /// <see cref="Sits(IReadOnlyList{SourceCapabilities}, PluginConfiguration?, bool)"/>) sind nur Sichten
    /// darauf.
    /// </summary>
    /// <param name="seats">Die Sitze (Registry-Reihenfolge).</param>
    /// <param name="config">Die Konfiguration dieses Laufs, oder null.</param>
    /// <param name="isSeries">Wahr für eine Serie, falsch für einen Film.</param>
    /// <returns>Die Sitze dieser Medienart, zuerst gefragte zuerst.</returns>
    public static IReadOnlyList<SourceCapabilities> Sits(
        IReadOnlyList<SourceCapabilities> seats, PluginConfiguration? config, bool isSeries)
    {
        ArgumentNullException.ThrowIfNull(seats);

        var reihe = new List<SourceCapabilities>();
        void Add(SourceCapabilities? seat)
        {
            if (seat is not null && seat.Serves(isSeries) && !reihe.Any(r => r.Key == seat.Key))
            {
                reihe.Add(seat);
            }
        }

        // 1. die gespeicherte Liste des Betreibers, aufgelöst auf den Sitz, der diese Medienart bedient.
        foreach (string teil in Split(config?.SourceOrderList))
        {
            Add(ResolveSeat(seats, teil, isSeries));
        }

        // 2. was die Liste nicht nennt: der Sitz der alten Zwei-Werte-Einstellung zuerst, dann die
        //    Hauptsuche, dann alle übrigen Sitze dieser Medienart in Registry-Reihenfolge.
        var order = config?.DownloadOrder ?? PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst;
        foreach (SourceCapabilities lead in Lead(seats, order, isSeries))
        {
            Add(lead);
        }

        foreach (SourceCapabilities seat in seats)
        {
            Add(seat);
        }

        return reihe;
    }

    /// <summary>
    /// F-M698: die Reihenfolge als Anbieter — die Sicht, die die Oberfläche und die Prüfungen lesen.
    /// </summary>
    /// <param name="config">Die Konfiguration dieses Laufs.</param>
    /// <param name="isSeries">Wahr für eine Serie, falsch für einen Film (aus TMDb).</param>
    /// <returns>Die Quellen, zuerst gefragte zuerst.</returns>
    public static IReadOnlyList<SubtitleProvider> Sequence(PluginConfiguration? config, bool isSeries)
        => Sits(SourceRegistry.Seats, config, isSeries)
            .Select(caps => Provider(caps.Key))
            .Where(provider => provider is not null)
            .Select(provider => provider!.Value)
            .ToList();

    /// <summary>
    /// F-M768: die Reihenfolge als ENGINES — die Sicht, die der Ablauf liest. Die Engine bringt ihre
    /// Fähigkeiten mit; der Ablauf muss danach keinen Namen mehr vergleichen.
    /// </summary>
    /// <param name="registry">Die Registry dieses Laufs.</param>
    /// <param name="config">Die Konfiguration dieses Laufs.</param>
    /// <param name="isSeries">Wahr für eine Serie, falsch für einen Film (aus TMDb).</param>
    /// <returns>Die Engines dieser Medienart, zuerst gefragte zuerst.</returns>
    /// <param name="only">
    /// F-M897: die Quellen, die dieser Lauf fragen darf (Wiederanlauf-Feuer). Leer oder null heißt
    /// „keine Einschränkung". Bleibt nach dem Filter nichts übrig, gilt die unveränderte Liste — eine
    /// veraltete Einschränkung darf die Bibliothek nicht stumm schalten.
    /// </param>
    public static IReadOnlyList<ISourceEngine> Engines(
        SourceRegistry registry, PluginConfiguration? config, bool isSeries, IReadOnlyCollection<string>? only = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var alle = Sits(registry.Engines.Select(e => e.Capabilities).ToList(), config, isSeries)
            .Select(caps => registry.ByKey(caps.Key))
            .Where(engine => engine is not null)
            .Select(engine => engine!)
            .ToList();

        if (only == null || only.Count == 0)
        {
            return alle;
        }

        var gefiltert = alle
            .Where(engine => only.Contains(engine.Capabilities.Key, StringComparer.OrdinalIgnoreCase))
            .ToList();

        return gefiltert.Count > 0 ? gefiltert : alle;
    }

    /// <summary>
    /// F-M768: die sitze, die eine Medienart zuerst führen — der Sitz der Medienart und die Hauptsuche, in
    /// der Reihenfolge der alten Zwei-Werte-Einstellung.
    /// </summary>
    /// <param name="seats">Die Sitze.</param>
    /// <param name="order">Die gespeicherte Reihenfolge.</param>
    /// <param name="isSeries">Wahr für eine Serie, falsch für einen Film.</param>
    /// <returns>Höchstens zwei Sitze, zuerst gefragte zuerst.</returns>
    private static IReadOnlyList<SourceCapabilities> Lead(
        IReadOnlyList<SourceCapabilities> seats, PluginConfiguration.DownloadSourceOrder order, bool isSeries)
    {
        SourceCapabilities family = FamilySeat(seats, isSeries);
        SourceCapabilities? main = seats.FirstOrDefault(seat => seat.IsMainSearch && seat.Serves(isSeries));

        return FamilyFirst(order)
            ? new[] { family, main }.Where(seat => seat is not null).Select(seat => seat!).ToArray()
            : new[] { main, family }.Where(seat => seat is not null).Select(seat => seat!).ToArray();
    }

    /// <summary>
    /// F-M768: der Sitz, den eine Familie in dieser Medienart einnimmt — die Adresse der Familie, die die
    /// Art bedient. Führt der Build keine Familie, ist es die Hauptsuche (der Rückfall der alten Regel).
    /// </summary>
    /// <param name="seats">Die Sitze.</param>
    /// <param name="isSeries">Wahr für eine Serie, falsch für einen Film.</param>
    /// <returns>Der Sitz der Medienart.</returns>
    private static SourceCapabilities FamilySeat(IReadOnlyList<SourceCapabilities> seats, bool isSeries)
        => seats.FirstOrDefault(seat => seat.Family.Length > 0 && seat.Serves(isSeries))
            ?? seats.FirstOrDefault(seat => seat.IsMainSearch && seat.Serves(isSeries))
            ?? seats.First(seat => seat.Serves(isSeries));

    /// <summary>
    /// F-M768: löst einen gespeicherten Namen auf den Sitz auf, der DIESE Medienart bedient. Ein Name einer
    /// Familie steht für den Platz der Familie — die Medienart wählt die Adresse.
    /// </summary>
    /// <param name="seats">Die Sitze.</param>
    /// <param name="key">Der gespeicherte Name.</param>
    /// <param name="isSeries">Wahr für eine Serie, falsch für einen Film.</param>
    /// <returns>Der Sitz, oder null wenn der Name unbekannt ist.</returns>
    private static SourceCapabilities? ResolveSeat(IReadOnlyList<SourceCapabilities> seats, string key, bool isSeries)
    {
        SourceCapabilities? seat = seats.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));
        if (seat is null)
        {
            return null;
        }

        if (seat.Family.Length == 0)
        {
            return seat;
        }

        // Eine Adresse einer Familie: für diese Medienart zählt die Adresse, die sie bedient.
        return seats.FirstOrDefault(s => s.Family == seat.Family && s.Serves(isSeries)) ?? seat;
    }

    /// <summary>F-M768: die gespeicherte Liste in ihre Namen zerlegt.</summary>
    /// <param name="list">Die Liste (durch Komma, Semikolon oder Leerzeichen getrennt).</param>
    /// <returns>Die Namen in gespeicherter Reihenfolge.</returns>
    private static IEnumerable<string> Split(string? list)
        => string.IsNullOrWhiteSpace(list)
            ? Enumerable.Empty<string>()
            : list.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
}
