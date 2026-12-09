// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 3 of the License, or (at your
// option) any later version.
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Data;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.SubScribe.Pipeline;

namespace Jellyfin.Plugin.SubScribe.Registry;

/// <summary>
/// Per-file download search tracker.
/// <para>
/// The search timestamp and the language list it belongs to live on the file record itself
/// (area 2, <see cref="FileEntity.LastSearchUtc"/> / <see cref="FileEntity.LastSearchLanguages"/>),
/// because that is what they describe: this file was searched, for these languages. The previous
/// separate table kept them next to a duplicated global "last languages" row and needed an explicit
/// reset whenever the configured languages changed.
/// </para>
/// <para>
/// No reset pass is needed any more: the comparison that reset was meant to achieve
/// ("was this file searched for the languages I want now?") is made per file at the moment of asking.
/// A stored list that differs from the current one simply makes the file due again.
/// </para>
/// </summary>
public sealed class DownloadSearchTracker
{
    private readonly ScribeDbContext _db;
    private readonly ILogger? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="DownloadSearchTracker"/> class.
    /// </summary>
    /// <param name="db">Database context.</param>
    /// <param name="logger">Optional logger.</param>
    /// <summary>
    /// F-M661: factor by which an EMPTY answer stretches the refetch gap. A title no source carries
    /// is not asked again every day — that spent ~2.000 SubDL searches per run on 1.160 targets, of
    /// which 1.128 came back empty. Any search that returns something clears the mark and the
    /// normal interval applies again. Capped so a title never sleeps longer than a month.
    /// </summary>
    public const int EmptySearchFactor = 7;

    /// <summary>The stretch of time an empty answer buys. Zero gap stays zero (never held back).</summary>
    /// <param name="gap">Configured refetch gap.</param>
    /// <returns>The gap to use while the last answer was empty.</returns>
    public static TimeSpan EmptyGap(TimeSpan gap)
        => gap <= TimeSpan.Zero
            ? TimeSpan.Zero
            : TimeSpan.FromDays(Math.Min(30d, gap.TotalDays * EmptySearchFactor));

    /// <summary>
    /// F-M942 (Bediener-Anweisung 09.12.2026: „Der empty gap muesste dann doch auch angepasst werden bzw
    /// die Funktionen zusammen gefuehrt werden"): EINE Antwort auf „wann wird dieser Eintrag wieder
    /// gefragt?" — der Takt, der fuer ihn gerade gilt.
    /// <para>
    /// Vorher stand die Frage an zwei Stellen: hier als Zeile in <see cref="IsDue"/> und, fuer den neuen
    /// Staffel-Merker, gar nicht. Bei Weekly schlief ein Eintrag mit leerer Suche 30 Tage, waehrend der
    /// Merker nach 6 Tagen 21 h abgelaufen waere — er haette fuer genau diese Eintraege nichts getan.
    /// </para>
    /// </summary>
    /// <param name="gap">Configured refetch gap.</param>
    /// <param name="lastSearchEmpty">Whether the last search for the item came back empty.</param>
    /// <returns>The stretch until the item is asked again.</returns>
    public static TimeSpan NextAskGap(TimeSpan gap, bool lastSearchEmpty)
        => lastSearchEmpty ? EmptyGap(gap) : gap;

    /// <summary>
    /// F-M942: ob fuer diesen Eintrag die leere Suche vermerkt ist — dieselbe Auskunft, die
    /// <see cref="IsDue"/> fuer den Takt benutzt, hier fuer den Aufrufer, der die Frist eines
    /// Staffel-Merkers daraus ableitet.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <returns>True when the last search came back empty.</returns>
    public bool WasEmpty(string itemId) => FindByItemId(itemId)?.LastSearchEmptyUtc != null;

    public DownloadSearchTracker(ScribeDbContext db, ILogger? logger = null)
    {
        _db = db;
        _logger = logger;
    }

    /// <summary>Number of files that carry a search timestamp.</summary>
    public int Count => _db.Files.Count(x => x.LastSearchUtc != null);

    /// <summary>
    /// True when this Jellyfin item is due for a (re-)search: never searched, searched under a
    /// different language list, or the refetch gap has elapsed.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="gap">Refetch gap.</param>
    /// <param name="currentLanguages">Languages currently configured.</param>
    /// <returns>True when a search should run.</returns>
    public bool IsDue(string itemId, TimeSpan gap, IReadOnlyList<string> currentLanguages)
        => IsDue(itemId, gap, currentLanguages, null);

    /// <summary>
    /// F-M829: dieselbe Frage mit der Quellenlage von JETZT. Der Stempel führt seit F-M829 mit, mit
    /// welcher Quellenmenge er geschrieben wurde; passt sie nicht zur aktuellen, deckt das alte
    /// Urteil die heutige Frage nicht ab — das Item ist fällig, auch wenn der Takt noch läuft. Null
    /// auf einer der beiden Seiten (alte Zeile, Aufrufer ohne Quellenlage) heißt „nicht vergleichbar"
    /// und lässt den Takt allein entscheiden.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="gap">Refetch gap.</param>
    /// <param name="currentLanguages">Languages currently configured.</param>
    /// <param name="currentSources">Die Quellenlage von jetzt, oder null.</param>
    /// <returns>True when a search should run.</returns>
    public bool IsDue(
        string itemId,
        TimeSpan gap,
        IReadOnlyList<string> currentLanguages,
        IReadOnlyList<string>? currentSources)
        => IsDue(itemId, gap, currentLanguages, currentSources, null);

    /// <summary>
    /// F-M950 (Betreiber-Anweisung 09.12.2026, wörtlich: „Den gesamtstempel brauchen wir dann
    /// eigentlich nicht mehr. Es reicht ein Stempel pro source und ein skip pro source wenn item noch
    /// nicht due"): das Urteil kommt aus den QUELLEN-Stempeln. Hat jede eingeschaltete Quelle ihren
    /// eigenen Zeitpunkt innerhalb des Fensters, ist der Eintrag nicht fällig — der Gesamtstempel
    /// entscheidet nicht mehr. Fehlt für eine Quelle der Zeitpunkt, ist der Eintrag fällig, und der
    /// Lauf fragt nur diese Quelle.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="gap">Refetch gap.</param>
    /// <param name="currentLanguages">Languages currently configured.</param>
    /// <param name="currentSources">Die Quellenlage von jetzt, oder null.</param>
    /// <param name="sourceKeys">Die eingeschalteten Quellen, oder null.</param>
    /// <returns>True when a search should run.</returns>
    public bool IsDue(
        string itemId,
        TimeSpan gap,
        IReadOnlyList<string> currentLanguages,
        IReadOnlyList<string>? currentSources,
        IReadOnlyList<string>? sourceKeys)
    {
        var media = FindByItemId(itemId);
        if (media == null)
        {
            return true;
        }

        if (sourceKeys is { Count: > 0 } && media.LastSearchPerSource is { Length: > 0 })
        {
            var stand = ParsePerSource(media.LastSearchPerSource);
            TimeSpan frist = NextAskGap(gap, media.LastSearchEmptyUtc != null) - Tolerance(gap);
            bool alleFrisch = true;
            foreach (string key in sourceKeys)
            {
                if (!stand.TryGetValue(key, out DateTime wann) || DateTime.UtcNow - wann >= frist)
                {
                    alleFrisch = false;
                    break;
                }
            }

            if (alleFrisch)
            {
                return false;   // jede eingeschaltete Quelle hat ihren eigenen Stempel im Fenster
            }
        }

        if (media.LastSearchUtc == null)
        {
            return true;
        }

        var current = Normalize(currentLanguages);
        if (!string.Equals(media.LastSearchLanguages ?? string.Empty, current, StringComparison.OrdinalIgnoreCase))
        {
            // Searched under a different language list — that verdict does not cover what we want now.
            return true;
        }

        // F-M829: die Quellenlage hat sich geändert — der Stempel wurde mit anderen Quellen
        // geschrieben, als heute fragen würden. Ein Urteil über drei Quellen beantwortet keine
        // Frage an vier.
        if (currentSources is not null
            && media.LastSearchSources is { Length: > 0 } gespeichert
            && !string.Equals(gespeichert, NormalizeSources(currentSources), StringComparison.Ordinal))
        {
            return true;
        }

        // F-M661: a search that came back empty does not buy the configured gap but the longer one
        // — the language list has already been checked above, so the mark belongs to what is asked
        // now. A search that found something clears the mark in MarkSearched.
        // F-M949 (Betreiber-Anweisung 09.12.2026: „Die refetch frist sollte ferner eine Toleranz haben
        // 3 stunden vor ablauf darf wieder gesucht werden"): die Frist gilt drei Stunden früher als
        // abgelaufen. Ein Wochen-Takt von 6 Tagen 21 Stunden ist damit nach 6 Tagen 18 Stunden fällig.
        TimeSpan effective = NextAskGap(gap, media.LastSearchEmptyUtc != null) - Tolerance(gap);
        return DateTime.UtcNow - media.LastSearchUtc.Value >= effective;
    }

    /// <summary>
    /// F-M949: die Toleranz vor Ablauf der Frist — drei Stunden (Betreiber-Anweisung 09.12.2026: „3
    /// stunden vor ablauf darf wieder gesucht werden"). Bei einer Frist von drei Stunden oder weniger
    /// bleibt sie null; eine Toleranz darf eine kurze Frist nicht aufheben.
    /// </summary>
    /// <param name="gap">Der Takt des Eintrags.</param>
    /// <returns>Die Zugabe, nie größer als der Takt selbst.</returns>
    public static TimeSpan Tolerance(TimeSpan gap)
        => gap > TimeSpan.FromHours(3) ? TimeSpan.FromHours(3) : TimeSpan.Zero;

    /// <summary>
    /// F-M949 (Betreiber-Anweisung 09.12.2026: „Evtl kann man die gesuchten quellen die innerhalb der
    /// refetch frist erfolgreich waren ja überspringen"): merkt sich, dass EINE Quelle diesen Eintrag
    /// gefragt hat — auch dann, wenn der Gesamtstempel scheitert, weil eine andere Quelle fehlte.
    /// Ohne diesen Merker weiß niemand, wer den Eintrag schon gesehen hat, und die nächste Runde
    /// fragt alle erneut.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="sourceKey">Der Quellenschlüssel, z. B. <c>tvst</c>.</param>
    public void MarkSourceAsked(string itemId, string sourceKey)
    {
        var media = FindByItemId(itemId);
        if (media == null || string.IsNullOrWhiteSpace(sourceKey))
        {
            return;
        }

        var stand = ParsePerSource(media.LastSearchPerSource);
        stand[sourceKey] = DateTime.UtcNow;
        media.LastSearchPerSource = WritePerSource(stand);
        _db.Files.Update(media);
    }

    /// <summary>
    /// F-M950: ist DIESE Quelle für diesen Eintrag fällig? Kein eigener Zeitpunkt heißt ja; ein
    /// Zeitpunkt innerhalb des Fensters (Takt minus Toleranz) heißt nein.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="gap">Der Takt des Eintrags.</param>
    /// <param name="sourceKey">Der Quellenschlüssel.</param>
    /// <returns>True when the source should be asked.</returns>
    public bool IsSourceDue(string itemId, TimeSpan gap, string sourceKey)
    {
        var media = FindByItemId(itemId);
        if (media == null)
        {
            return true;
        }

        TimeSpan frist = NextAskGap(gap, media.LastSearchEmptyUtc != null) - Tolerance(gap);
        var stand = ParsePerSource(media.LastSearchPerSource);
        return !stand.TryGetValue(sourceKey, out DateTime wann) || DateTime.UtcNow - wann >= frist;
    }

    /// <summary>Liest die Quellen-Zeitpunkte aus der gespeicherten Form.</summary>
    /// <param name="gespeichert">Die gespeicherte Form, z. B. <c>tvst=638...;os=638...</c>.</param>
    /// <returns>Je Quellenschlüssel der Zeitpunkt (UTC).</returns>
    private static Dictionary<string, DateTime> ParsePerSource(string? gespeichert)
    {
        var stand = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(gespeichert))
        {
            return stand;
        }

        foreach (string teil in gespeichert.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int gleich = teil.IndexOf('=', StringComparison.Ordinal);
            if (gleich <= 0 || !long.TryParse(teil[(gleich + 1)..], out long ticks))
            {
                continue;
            }

            stand[teil[..gleich]] = new DateTime(ticks, DateTimeKind.Utc);
        }

        return stand;
    }

    /// <summary>Schreibt die Quellen-Zeitpunkte in die gespeicherte Form.</summary>
    /// <param name="stand">Je Quellenschlüssel der Zeitpunkt.</param>
    /// <returns>Die Form für die Spalte.</returns>
    private static string WritePerSource(Dictionary<string, DateTime> stand)
        => string.Join(';', stand.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key}={x.Value.Ticks}"));

    /// <summary>Is this item due, ignoring the language list.</summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="gap">Refetch gap.</param>
    /// <returns>True when due.</returns>
    public bool IsDue(string itemId, TimeSpan gap) => IsDue(itemId, gap, new List<string>());

    /// <summary>
    /// F-M234 (B): clears the search stamp of one item, so it is due again immediately.
    /// <para>
    /// Used when a stored "file complete" mark was proven wrong — the item must be reworked in
    /// THIS run. Leaving the stamp would make the refetch gate skip it and the correction would
    /// only take effect once the interval elapsed, which is exactly the silent delay being fixed.
    /// </para>
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <returns>True when a stamp was present and cleared.</returns>
    public bool ClearStamp(string itemId)
    {
        var media = FindByItemId(itemId);
        if (media?.LastSearchUtc == null)
        {
            return false;
        }

        media.LastSearchUtc = null;
        media.LastSearchLanguages = null;
        media.LastSearchEmptyUtc = null; // F-M661: der Leer-Merker haengt am Such-Stempel
        media.LastSearchSources = null;  // F-M829: die Quellenlage gehoert zum Stempel
        _db.Files.Update(media);
        LogUtil.Debug(_logger, "[Sub Scribe-DB] search stamp cleared for {Item} — rework due now", itemId);
        return true;
    }

    /// <summary>Records that a search ran for this item and which languages it covered.</summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="currentLanguages">Languages searched for.</param>
    public void MarkSearched(string itemId, IReadOnlyList<string> currentLanguages)
        => MarkSearched(itemId, currentLanguages, null);

    /// <summary>
    /// F-M829: derselbe Stempel, zusätzlich mit der Quellenlage, mit der er geschrieben wurde. Der
    /// Aufrufer übergibt sie nur, wenn in diesem Lauf jede geplante Quelle auch wirklich gefragt
    /// wurde — ein Stempel über einen halben Lauf ist kein Urteil über den ganzen.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="currentLanguages">Languages searched for.</param>
    /// <param name="sources">Die Quellenlage, oder null (nicht vergleichbar).</param>
    public void MarkSearched(string itemId, IReadOnlyList<string> currentLanguages, IReadOnlyList<string>? sources)
    {
        var media = FindByItemId(itemId);
        if (media == null)
        {
            LogUtil.Debug(_logger, "[Sub Scribe-DB] search stamp skipped — no media record for item {Item}", itemId);
            return;
        }

        media.LastSearchUtc = DateTime.UtcNow;
        media.LastSearchLanguages = Normalize(currentLanguages);
        media.LastSearchSources = sources is null ? null : NormalizeSources(sources); // F-M829

        // F-M661: dieser Stempel heisst "gefragt, und es kam etwas" — ein alter Leer-Merker faellt.
        media.LastSearchEmptyUtc = null;
        _db.Files.Update(media);
        LogUtil.Debug(_logger, "[Sub Scribe-DB] search stamp {Item} langs={Langs}", itemId, media.LastSearchLanguages);
    }

    /// <summary>Records a search with no language list.</summary>
    /// <param name="itemId">Jellyfin item id.</param>
    public void MarkSearched(string itemId) => MarkSearched(itemId, new List<string>());

    /// <summary>
    /// F-M661: notes that the search for this item came back EMPTY — no candidate from any asked
    /// source. The stamp only rides on a search that really ran (there must be a
    /// <see cref="FileEntity.LastSearchUtc"/>), so an item that was never asked is not deferred.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <returns>True when the mark was stored.</returns>
    public bool MarkSearchEmpty(string itemId)
    {
        var media = FindByItemId(itemId);
        if (media?.LastSearchUtc == null)
        {
            return false;
        }

        media.LastSearchEmptyUtc = DateTime.UtcNow;
        _db.Files.Update(media);
        LogUtil.Debug(_logger, "[Sub Scribe-DB] empty search noted for {Item} — the next ask waits for the longer clock (F-M661)", itemId);
        return true;
    }

    /// <summary>
    /// Clears every search stamp, forcing all files due at the next run.
    /// <para>
    /// Not needed for a language change — the per-file comparison already handles that — but kept
    /// for the explicit reset action.
    /// </para>
    /// </summary>
    /// <returns>Number of stamps cleared.</returns>
    public int ResetAll()
    {
        var stamped = _db.Files.Find(x => x.LastSearchUtc != null).ToList();
        foreach (var media in stamped)
        {
            media.LastSearchUtc = null;
            media.LastSearchLanguages = null;
            media.LastSearchEmptyUtc = null; // F-M661
            media.LastSearchSources = null;  // F-M829
            _db.Files.Update(media);
        }

        LogUtil.Debug(_logger, "[Sub Scribe-DB] search stamps cleared: {Count}", stamped.Count);
        return stamped.Count;
    }

    /// <summary>Removes search stamps of files whose Jellyfin item is gone.</summary>
    /// <param name="itemExists">Predicate over Jellyfin item ids.</param>
    /// <returns>Number of stamps cleared.</returns>
    public int PruneDeadItems(Func<string, bool> itemExists)
    {
        var dead = _db.Files.Find(x => x.LastSearchUtc != null)
            .Where(m => !string.IsNullOrEmpty(m.JellyfinItemId) && !itemExists(m.JellyfinItemId!))
            .ToList();

        foreach (var media in dead)
        {
            media.LastSearchUtc = null;
            media.LastSearchLanguages = null;
            media.LastSearchEmptyUtc = null; // F-M661
            media.LastSearchSources = null;  // F-M829
            _db.Files.Update(media);
        }

        if (dead.Count > 0)
        {
            LogUtil.Debug(_logger, "[Sub Scribe-DB] search stamp prune {Removed}", dead.Count);
        }

        return dead.Count;
    }

    /// <summary>No-op flush: the store writes at the point of the update.</summary>
    public void Flush()
    {
    }

    private FileEntity? FindByItemId(string itemId)
        => _db.Files.FindOne(x => x.JellyfinItemId == itemId);

    // F-M790: der Stempel wird im Kanon geschrieben UND im Kanon verglichen — sonst stuende hier die
    // Schreibweise der Wunschliste und daneben in den Spuren die des Stores.
    private static string Normalize(IReadOnlyList<string> languages)
        => Language.LanguageMapper.CanonicalList(string.Join(",", languages));

    /// <summary>
    /// F-M829: die Quellenlage als vergleichbarer Fingerabdruck — Quellenschlüssel, alphabetisch,
    /// kommagetrennt. Sortiert, damit die Frage-Reihenfolge den Vergleich nicht verstellt: dieselbe
    /// Menge Quellen ist dieselbe Lage, auch wenn sie in anderer Reihenfolge gefragt wird.
    /// </summary>
    /// <param name="sources">Die Quellenschlüssel.</param>
    /// <returns>Der Fingerabdruck; leer, wenn keine Quelle dabei ist.</returns>
    private static string NormalizeSources(IReadOnlyList<string> sources)
        => string.Join(",", sources.Where(s => !string.IsNullOrEmpty(s)).Select(s => s.Trim()).OrderBy(s => s, StringComparer.Ordinal));
}
