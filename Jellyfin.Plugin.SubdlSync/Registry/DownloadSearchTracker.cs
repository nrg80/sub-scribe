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
    /// RS-18 (operator instruction 09.12.2026: "The empty gap would then also have to be adjusted or
    /// the functions merged"): ONE answer to "when is this entry asked again?" — the cadence that
    /// currently applies to it.
    /// <para>
    /// Before, the question stood in two places: here as a line in <see cref="IsDue"/> and, for the
    /// new season marker, not at all. With Weekly an entry with an empty search slept 30 days, while
    /// the marker would have expired after 6 days and 21 h — it would have done nothing for exactly
    /// those entries.</para>
    /// </summary>
    /// <summary>
    /// RS-17 (operator clarification 10.12.2026: "We have no long stamp at all any more"): there is
    /// ONE cadence, and an empty answer no longer extends it. Since RS-17 the cadence per entry is
    /// decided by the source notes: what a source has seen waits for its window, what none has
    /// seen is due. The long stamp from DL-28 would have taken that decision out of the notes'
    /// hands — it sleeps for the whole entry, not per source.
    /// </summary>
    /// <param name="gap">Configured refetch gap.</param>
    /// <returns>The stretch until the item is asked again.</returns>
    public static TimeSpan NextAskGap(TimeSpan gap) => gap;

    public DownloadSearchTracker(ScribeDbContext db, ILogger? logger = null)
    {
        _db = db;
        _logger = logger;
    }

    /// <summary>Number of files that carry a search timestamp.</summary>
    public int Count => _db.Files.Count(x => x.LastSearchPerSource != null && x.LastSearchPerSource != string.Empty);   // RS-19: the source notes count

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
    /// SR-28: the same question with the source situation of NOW. Since SR-28 the stamp records
    /// with which set of sources it was written; if that does not match the current one, the old
    /// verdict does not cover today's question — the item is due, even if the cadence is still
    /// running. Null on either side (old row, caller without a source situation) means "not comparable"
    /// and leaves the decision to the cadence alone.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="gap">Refetch gap.</param>
    /// <param name="currentLanguages">Languages currently configured.</param>
    /// <param name="currentSources">The source situation of now, or null.</param>
    /// <returns>True when a search should run.</returns>
    public bool IsDue(
        string itemId,
        TimeSpan gap,
        IReadOnlyList<string> currentLanguages,
        IReadOnlyList<string>? currentSources)
        => IsDue(itemId, gap, currentLanguages, currentSources, null);

    /// <summary>
    /// RS-17 (operator instruction 09.12.2026, verbatim: "We do not actually need the total stamp
    /// any more. One stamp per source and a skip per source when the item is not yet due"):
    /// the verdict comes from the SOURCE stamps. If every switched-on source has its own
    /// timestamp within the window, the entry is not due — the total stamp no longer decides.
    /// If the timestamp for one source is missing, the entry is due, and the run asks only that
    /// source.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="gap">Refetch gap.</param>
    /// <param name="currentLanguages">Languages currently configured.</param>
    /// <param name="currentSources">The source situation of now, or null.</param>
    /// <param name="sourceKeys">The switched-on sources, or null.</param>
    /// <returns>True when a search should run.</returns>
    public bool IsDue(
        string itemId,
        TimeSpan gap,
        IReadOnlyList<string> currentLanguages,
        IReadOnlyList<string>? currentSources,
        IReadOnlyList<string>? sourceKeys)
        => AnySourceDue(itemId, gap, currentLanguages, sourceKeys);

    /// <summary>
    /// RS-19 (operator decision 09.12.2026: "Do we still need the collective note?" — "Yes", it
    /// is to go): the verdict comes from the SOURCE notes alone. An entry is due as soon as ONE
    /// switched-on source has no note of its own, reads for a different language list, or is older
    /// than the window (cadence minus tolerance). The collective note decides nothing and is no
    /// longer written; a language change makes the entry due by itself, because the note carries the
    /// language along — nobody has to delete anything.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="gap">Refetch gap.</param>
    /// <param name="currentLanguages">Languages currently configured.</param>
    /// <param name="sourceKeys">The switched-on sources, or null.</param>
    /// <returns>True when a search should run.</returns>
    public bool AnySourceDue(
        string itemId,
        TimeSpan gap,
        IReadOnlyList<string> currentLanguages,
        IReadOnlyList<string>? sourceKeys)
    {
        var media = FindByItemId(itemId);
        if (media == null)
        {
            return true;
        }

        Dictionary<string, (DateTime NoteTicks, string LanguageList)> stand = ParsePerSource(media.LastSearchPerSource);
        TimeSpan frist = NextAskGap(gap) - Tolerance(gap);
        string languages = Normalize(currentLanguages);

        if (stand.Count == 0)
        {
            return true;    // nobody has ever seen the entry
        }

        if (sourceKeys is not { Count: > 0 })
        {
            // Without a source directory, what counts is whether any note is still within the window.
            return stand.Values.All(z => Faellig(z, frist, languages));
        }

        foreach (string key in sourceKeys)
        {
            if (!stand.TryGetValue(key, out var zettel) || Faellig(zettel, frist, languages))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>RS-19: is a single source note due?</summary>
    /// <param name="zettel">Timestamp and language list of the note.</param>
    /// <param name="frist">The window (cadence minus tolerance).</param>
    /// <param name="languages">The language list set today.</param>
    /// <returns>True when this source is due again.</returns>
    private static bool Faellig((DateTime NoteTicks, string LanguageList) zettel, TimeSpan frist, string languages)
        => !string.Equals(zettel.LanguageList, languages, StringComparison.OrdinalIgnoreCase)
            || DateTime.UtcNow - zettel.NoteTicks >= frist;

    /// <summary>
    /// RS-17: the tolerance before the deadline expires — three hours (operator instruction
    /// 09.12.2026: "3 hours before expiry searching may start again"). With a deadline of three
    /// hours or less it stays null; a tolerance must not cancel a short deadline.
    /// </summary>
    /// <param name="gap">The cadence of the entry.</param>
    /// <returns>The allowance, never larger than the cadence itself.</returns>
    public static TimeSpan Tolerance(TimeSpan gap)
        => gap > TimeSpan.FromHours(3) ? TimeSpan.FromHours(3) : TimeSpan.Zero;

    /// <summary>
    /// RS-17 (operator instruction 09.12.2026: "Maybe one can skip the sources that were
    /// successful within the refetch deadline"): remembers that ONE source has asked this entry
    /// — also when the total stamp fails because another source was missing.
    /// Without this marker nobody knows who has already seen the entry, and the next round
    /// asks everyone again.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="sourceKey">The source key, e.g. <c>tvst</c>.</param>
    /// <param name="languages">The language list that was asked for (RS-19: it hangs on the note).</param>
    public void MarkSourceAsked(string itemId, string sourceKey, IReadOnlyList<string>? languages = null)
    {
        var media = FindByItemId(itemId);
        if (media == null || string.IsNullOrWhiteSpace(sourceKey))
        {
            return;
        }

        Dictionary<string, (DateTime NoteTicks, string LanguageList)> stand = ParsePerSource(media.LastSearchPerSource);
        stand[sourceKey] = (DateTime.UtcNow, Normalize(languages ?? new List<string>()));
        media.LastSearchPerSource = WritePerSource(stand);
        _db.Files.Update(media);
    }

    /// <summary>
    /// RS-17: is THIS source due for this entry? No timestamp of its own means yes; a
    /// timestamp within the window (cadence minus tolerance) means no.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="gap">The cadence of the entry.</param>
    /// <param name="sourceKey">The source key.</param>
    /// <returns>True when the source should be asked.</returns>
    /// <param name="languages">The language list set today, or null.</param>
    public bool IsSourceDue(string itemId, TimeSpan gap, string sourceKey, IReadOnlyList<string>? languages = null)
    {
        var media = FindByItemId(itemId);
        if (media == null)
        {
            return true;
        }

        TimeSpan frist = NextAskGap(gap) - Tolerance(gap);
        Dictionary<string, (DateTime NoteTicks, string LanguageList)> stand = ParsePerSource(media.LastSearchPerSource);
        return !stand.TryGetValue(sourceKey, out var zettel) || Faellig(zettel, frist, Normalize(languages ?? new List<string>()));
    }

    /// <summary>Reads the source timestamps from the stored form.</summary>
    /// <param name="gespeichert">The stored form, e.g. <c>tvst=638...;os=638...</c>.</param>
    /// <returns>Per source key the timestamp (UTC).</returns>
    private static Dictionary<string, (DateTime NoteTicks, string LanguageList)> ParsePerSource(string? storedValue)
    {
        var stand = new Dictionary<string, (DateTime NoteTicks, string LanguageList)>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(storedValue))
        {
            return stand;
        }

        foreach (string part in storedValue.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int gleich = part.IndexOf('=', StringComparison.Ordinal);
            if (gleich <= 0)
            {
                continue;
            }

            // RS-19: the note reads "ticks|LANGS"; the old form without languages is still read
            // and counts as "other languages" — such entries are asked afresh once.
            string value = part[(gleich + 1)..];
            int trenner = value.IndexOf('|', StringComparison.Ordinal);
            string number = trenner < 0 ? value : value[..trenner];
            string languages = trenner < 0 ? string.Empty : value[(trenner + 1)..];
            if (!long.TryParse(number, out long ticks))
            {
                continue;
            }

            stand[part[..gleich]] = (new DateTime(ticks, DateTimeKind.Utc), languages);
        }

        return stand;
    }

    /// <summary>Writes the source timestamps into the stored form.</summary>
    /// <param name="stand">Per source key the timestamp.</param>
    /// <returns>The form for the column.</returns>
    /// <param name="stand">Per source key timestamp and language list.</param>
    /// <returns>The form for the column.</returns>
    private static string WritePerSource(Dictionary<string, (DateTime NoteTicks, string LanguageList)> stand)
        => string.Join(';', stand.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key}={x.Value.NoteTicks.Ticks}|{x.Value.LanguageList}"));

    /// <summary>Is this item due, ignoring the language list.</summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="gap">Refetch gap.</param>
    /// <returns>True when due.</returns>
    public bool IsDue(string itemId, TimeSpan gap) => IsDue(itemId, gap, new List<string>());

    /// <summary>
    /// ST-02 (B): clears the search stamp of one item, so it is due again immediately.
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

        // RS-19: the collective note is superseded — an entry becomes due by its source notes
        // disappearing. The old columns are only cleared so that no leftovers remain.
        media.LastSearchPerSource = null;
        media.LastSearchUtc = null;
        media.LastSearchLanguages = null;
        media.LastSearchEmptyUtc = null;
        media.LastSearchSources = null;
        _db.Files.Update(media);
        LogUtil.Debug(_logger, "[Sub Scribe-DB] search stamp cleared for {Item} — rework due now", itemId);
        return true;
    }

    /// <summary>Records that a search ran for this item and which languages it covered.</summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="currentLanguages">Languages searched for.</param>
    public void MarkFound(string itemId, IReadOnlyList<string> currentLanguages)
        => MarkFound(itemId, currentLanguages, null);

    /// <summary>
    /// SR-28: the same stamp, additionally with the source situation it was written with. The
    /// caller passes it only when in this run every planned source was really asked
    /// — a stamp over half a run is no verdict about the whole.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="currentLanguages">Languages searched for.</param>
    /// <param name="sources">The source situation, or null (not comparable).</param>
    public void MarkFound(string itemId, IReadOnlyList<string> currentLanguages, IReadOnlyList<string>? sources)
    {
        var media = FindByItemId(itemId);
        if (media == null)
        {
            LogUtil.Debug(_logger, "[Sub Scribe-DB] search stamp skipped — no media record for item {Item}", itemId);
            return;
        }

        // RS-19 (operator decision 09.12.2026: "Do we still need the collective note?" — "Yes", it
        // is to go): NO collective note is written here any more. What was asked stands in the
        // source notes (LastSearchPerSource); this call only clears the empty marker —
        // a hit means the next question no longer needs the long cadence.
        _ = currentLanguages;
        _ = sources;
        media.LastSearchEmptyUtc = null;
        _db.Files.Update(media);
        LogUtil.Debug(_logger, "[Sub Scribe-DB] found something for {Item} — the long clock is off (SR-06)", itemId);
    }

    /// <summary>Records a search with no language list.</summary>
    /// <param name="itemId">Jellyfin item id.</param>
    public void MarkFound(string itemId) => MarkFound(itemId, new List<string>());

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
        // RS-19: stamped now means "at least one source has a note".
        var stamped = _db.Files.Find(x => x.LastSearchPerSource != null && x.LastSearchPerSource != string.Empty).ToList();
        foreach (var media in stamped)
        {
            media.LastSearchUtc = null;
            media.LastSearchLanguages = null;
            media.LastSearchEmptyUtc = null; // DL-28
            media.LastSearchSources = null;  // SR-28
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
            media.LastSearchEmptyUtc = null; // DL-28
            media.LastSearchSources = null;  // SR-28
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

    // UP-08: the stamp is written in the canon AND compared in the canon — otherwise the wish
    // list's spelling would stand here and, next to it, the store's spelling in the tracks.
    private static string Normalize(IReadOnlyList<string> languages)
        => Language.LanguageMapper.CanonicalList(string.Join(",", languages));

    /// <summary>
    /// SR-28: the source situation as a comparable fingerprint — source keys, alphabetical,
    /// comma-separated. Sorted, so that the order of asking does not distort the comparison: the
    /// same set of sources is the same situation, even if they are asked in a different order.
    /// </summary>
    /// <param name="sources">The source keys.</param>
    /// <returns>The fingerprint; empty when no source is in it.</returns>
    private static string NormalizeSources(IReadOnlyList<string> sources)
        => string.Join(",", sources.Where(s => !string.IsNullOrEmpty(s)).Select(s => s.Trim()).OrderBy(s => s, StringComparer.Ordinal));
}
