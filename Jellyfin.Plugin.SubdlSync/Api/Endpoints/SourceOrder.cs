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
/// F-M504/F-M509/F-M768: the order in which the sources are asked — ONE place for both
/// directions, and since F-M768 a statement about the SEATS of the registry, not about names.
/// <para>
/// THE RULES ARE DATA. Which source serves which media type (<see cref="SourceCapabilities.Serves"/>),
/// which two addresses share a seat (<see cref="SourceCapabilities.Seat"/>) and which source
/// carries the main search (<see cref="SourceCapabilities.IsMainSearch"/>) is stated by the sources themselves. This
/// class only sorts:
/// </para>
/// <list type="number">
/// <item><description>the operator's stored list (<c>SourceOrderList</c>) in its order —
/// a name this build does not know drops out, and an address of a family is resolved to the address
/// that serves the media type;</description></item>
/// <item><description>what the list does not name comes after it: first the seat that the old
/// two-value setting carries (<c>DownloadOrder</c>), then the main search, then all remaining seats of this
/// media type in registry order.</description></item>
/// </list>
/// <para>
/// NO NAME COMPARISON. Up to F-M767 this file held <c>FamilyPage</c>, <c>InFamily</c> and <c>AppliesTo</c> as a
/// <c>switch</c> over exactly three enumeration values; a fourth source had to be entered there. Now
/// the registry decides via its seats, and a new source is one line in <c>SourceRegistry.Seats</c>.
/// </para>
/// </summary>
public static class SourceOrder
{
    /// <summary>
/// F-M504: the source whose query the main search itself runs — as an enumeration value only for the
/// UI and the checks. The flow asks <see cref="SourceCapabilities.IsMainSearch"/>.
    /// </summary>
    public const SubtitleProvider MainSearch = SubtitleProvider.Subdl;

    /// <summary>
/// F-M509: does this address belong to a FAMILY (several addresses, one seat)? The answer comes from
/// the source's seat (<see cref="SourceCapabilities.Family"/>).
    /// </summary>
/// <param name="provider">The address.</param>
/// <returns>True for an address of a family.</returns>
    public static bool InFamily(SubtitleProvider provider) =>
        SourceRegistry.Seat(KeyOf(provider)) is { Family.Length: > 0 };

    /// <summary>
/// F-M509: the address under which the family carries this media type. That is the only place where
/// the media type selects an address — and it does so via the capabilities of the seats, not via names.
    /// </summary>
/// <param name="isSeries">True for a series, false for a movie (from TMDb).</param>
/// <returns>The family's responsible address.</returns>
    public static SubtitleProvider FamilyPage(bool isSeries) =>
        Provider(FamilySeat(SourceRegistry.Seats, isSeries).Key) ?? MainSearch;

    /// <summary>
/// F-M509: does the family lead the question order? The setting is a statement about the seat,
/// not about either of its two addresses.
    /// </summary>
/// <param name="order">The stored order.</param>
/// <returns>True when the family is asked first.</returns>
    public static bool FamilyFirst(PluginConfiguration.DownloadSourceOrder order) => order switch
    {
        PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst => true,
        PluginConfiguration.DownloadSourceOrder.SubdlFirst => false,

        // An unknown numeric value can only come from a hand-written file. It leads
        // the family — as the setting's default does — instead of silently putting the main search
        // in front.
        _ => true,
    };

    /// <summary>
/// F-M507: is this address responsible for this MEDIA TYPE? What is asked is the source's seat
/// (<see cref="SourceCapabilities.Serves"/>); the media type comes from the TMDb resolution, never from a
/// file name and never from a library name.
    /// </summary>
/// <param name="provider">The source.</param>
/// <param name="isSeries">True for a series, false for a movie (from TMDb).</param>
/// <returns>True when this source may be asked for this media type.</returns>
    public static bool AppliesTo(SubtitleProvider provider, bool isSeries) =>
        SourceRegistry.Seat(KeyOf(provider))?.Serves(isSeries) ?? false;

    /// <summary>
/// F-M509: the two seats in question order — the seat of the media type and the main search. Exactly two
/// entries, in every media type.
    /// </summary>
/// <param name="order">The stored order (family level).</param>
/// <param name="isSeries">True for a series, false for a movie.</param>
/// <returns>The responsible sources, first-asked first.</returns>
    public static IReadOnlyList<SubtitleProvider> ForMedia(
        PluginConfiguration.DownloadSourceOrder order, bool isSeries)
        => Lead(SourceRegistry.Seats, order, isSeries)
            .Select(caps => Provider(caps.Key))
            .Where(provider => provider is not null)
            .Select(provider => provider!.Value)
            .ToList();

    /// <summary>
/// F-M698: the source keys as the UI carries them — in registry order.
    /// </summary>
/// <returns>All sources in fixed order.</returns>
    public static IReadOnlyList<string> Keys() => SourceRegistry.Seats.Select(seat => seat.Key).ToList();

    /// <summary>
/// F-M867: the display order as keys — the operator's stored list first, then
/// the seats it does not name. Without media type: it orders the tab, not a direction, and
/// the old two-value prelude (<see cref="Sits"/>) does NOT apply here — it put tvsubtitles before the
/// main search and thus the bars into an order the operator did not set.
    /// </summary>
/// <param name="config">This run's configuration, or null.</param>
/// <returns>All source keys in display order.</returns>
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

        // F-M1124 (Betreiberanweisung 20.12.2026: „yts subs in der endpoint order bitte wie gesagt vor
        // moviesubtitles"): a source the stored list does not name takes its SEAT position, not the
        // end. Before, a list saved before a source existed pushed the new one behind opensubtitles,
        // although cards, lights and every run place it before moviesubtitles.
        var sitze = SourceRegistry.Seats.ToList();
        for (var i = 0; i < sitze.Count; i++)
        {
            if (reihe.Contains(sitze[i].Key, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var ziel = Math.Min(i, reihe.Count);
            reihe.Insert(ziel, sitze[i].Key);
        }

        return reihe;
    }

    /// <summary>
/// F-M698: a source key as a provider — null when this version does not know the name.
/// Unknown values are skipped, not guessed.
    /// </summary>
/// <param name="key">The key from the list.</param>
/// <returns>The provider or null.</returns>
    public static SubtitleProvider? Provider(string? key) => Provenance.Provider(key);

    /// <summary>
/// F-M698: the source key of a provider — the reverse, so that the UI and the list
/// use the same words. The one mapping lives in <see cref="Provenance.Name"/>.
    /// </summary>
/// <param name="provider">The provider.</param>
/// <returns>Its key.</returns>
    public static string KeyOf(SubtitleProvider provider) => Provenance.Name(provider);

    /// <summary>
/// F-M698: the stored list as providers, in the stored order.
    /// </summary>
/// <param name="list">The list from the configuration (comma separated).</param>
/// <returns>The providers; empty when nothing is stored.</returns>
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
/// F-M768: the order for ONE media type as SEATS. This is the one implementation; the
/// provider version (<see cref="Sequence(PluginConfiguration?, bool)"/>) and the engine version
/// (<see cref="Engines(SourceRegistry, PluginConfiguration?, bool)"/> and
/// <see cref="Sits(IReadOnlyList{SourceCapabilities}, PluginConfiguration?, bool)"/>) are only views
/// on it.
    /// </summary>
/// <param name="seats">The seats (registry order).</param>
/// <param name="config">This run's configuration, or null.</param>
/// <param name="isSeries">True for a series, false for a movie.</param>
/// <returns>The seats of this media type, first-asked first.</returns>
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

        // 1. the operator's stored list, resolved to the seat that serves this media type.
        foreach (string teil in Split(config?.SourceOrderList))
        {
            Add(ResolveSeat(seats, teil, isSeries));
        }

        // 2. what the list does not name: the seat of the old two-value setting first, then the
        //    main search.
        var order = config?.DownloadOrder ?? PluginConfiguration.DownloadSourceOrder.TvSubtitlesFirst;
        foreach (SourceCapabilities lead in Lead(seats, order, isSeries))
        {
            Add(lead);
        }

        // 3. the rest. F-M1124 (operator instruction 20.12.2026: „yts subs in der endpoint order
        //    bitte wie gesagt vor moviesubtitles"): a source the stored list does NOT name takes its
        //    SEAT position instead of the end. Measured on prod: the stored list named seven sources
        //    and not yts, so yts was asked AFTER moviesubtitles and opensubtitles, although cards,
        //    lights and the seat order place it before moviesubtitles. Only when no list is stored do
        //    the remaining seats follow in registry order (the old behaviour, unchanged).
        if (Split(config?.SourceOrderList).Any())
        {
            // Der Platz wird unter den Quellen DIESER Medienart gezaehlt: eine Filmquelle, die bei
            // Serien fehlt, verschiebt den Sitz der naechsten nicht (erster Versuch zaehlte im
            // gesamten Register und setzte yts bei Filmen damit wieder hinter moviesubtitles).
            var dienend = seats.Where(seat => seat.Serves(isSeries)).ToList();
            for (var i = 0; i < dienend.Count; i++)
            {
                if (!reihe.Any(r => r.Key == dienend[i].Key))
                {
                    reihe.Insert(Math.Min(i, reihe.Count), dienend[i]);
                }
            }
        }
        else
        {
            foreach (SourceCapabilities seat in seats)
            {
                Add(seat);
            }
        }

        return reihe;
    }

    /// <summary>
/// F-M698: the order as providers — the view that the UI and the checks read.
    /// </summary>
/// <param name="config">This run's configuration.</param>
/// <param name="isSeries">True for a series, false for a movie (from TMDb).</param>
/// <returns>The sources, first-asked first.</returns>
    public static IReadOnlyList<SubtitleProvider> Sequence(PluginConfiguration? config, bool isSeries)
        => Sits(SourceRegistry.Seats, config, isSeries)
            .Select(caps => Provider(caps.Key))
            .Where(provider => provider is not null)
            .Select(provider => provider!.Value)
            .ToList();

    /// <summary>
/// F-M768: the order as ENGINES — the view the flow reads. The engine brings its
/// capabilities along; the flow then no longer has to compare any name.
    /// </summary>
/// <param name="registry">This run's registry.</param>
/// <param name="config">This run's configuration.</param>
/// <param name="isSeries">True for a series, false for a movie (from TMDb).</param>
/// <returns>The engines of this media type, first-asked first.</returns>
    /// <param name="only">
/// F-M897: the sources this run may ask (restart trigger). Empty or null means
/// "no restriction". If nothing remains after the filter, the unchanged list applies — a
/// stale restriction must not silently switch off the library.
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
/// F-M768: the seats that lead a media type first — the seat of the media type and the main search, in
/// the order of the old two-value setting.
    /// </summary>
/// <param name="seats">The seats.</param>
/// <param name="order">The stored order.</param>
/// <param name="isSeries">True for a series, false for a movie.</param>
/// <returns>At most two seats, first-asked first.</returns>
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
/// F-M768: the seat a family takes in this media type — the address of the family that serves the
/// type. If the build carries no family, it is the main search (the fallback of the old rule).
    /// </summary>
/// <param name="seats">The seats.</param>
/// <param name="isSeries">True for a series, false for a movie.</param>
/// <returns>The seat of the media type.</returns>
    private static SourceCapabilities FamilySeat(IReadOnlyList<SourceCapabilities> seats, bool isSeries)
        => seats.FirstOrDefault(seat => seat.Family.Length > 0 && seat.Serves(isSeries))
            ?? seats.FirstOrDefault(seat => seat.IsMainSearch && seat.Serves(isSeries))
            ?? seats.First(seat => seat.Serves(isSeries));

    /// <summary>
/// F-M768: resolves a stored name to the seat that serves THIS media type. A name of a
/// family stands for the family's seat — the media type selects the address.
    /// </summary>
/// <param name="seats">The seats.</param>
/// <param name="key">The stored name.</param>
/// <param name="isSeries">True for a series, false for a movie.</param>
/// <returns>The seat, or null when the name is unknown.</returns>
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

        // An address of a family: for this media type the address it serves counts.
        return seats.FirstOrDefault(s => s.Family == seat.Family && s.Serves(isSeries)) ?? seat;
    }

    /// <summary>F-M768: splits the stored list into its names.</summary>
    /// <param name="list">The list (separated by comma, semicolon or space).</param>
    /// <returns>The names in stored order.</returns>
    private static IEnumerable<string> Split(string? list)
        => string.IsNullOrWhiteSpace(list)
            ? Enumerable.Empty<string>()
            : list.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
}
