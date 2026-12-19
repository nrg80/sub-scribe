using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Data;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.SubScribe.Registry;

/// <summary>
/// F-M601 (operator instruction 18.11.2026: "The imdb/tmdb episode-count queries could also be
/// saved in the store for the pack after the first time. So first the store, and if it has nothing pull from tmdb and then
/// store it."): the episode count of a season lives in the store instead of only in memory.
/// <para>
/// Measured on 18.11.2026 in the 14:29 run: the pack planning queried the episode count for 79 seasons —
/// **16.248 ms** for 79 calls (206 ms per call), so a good fifth of the whole pack phase. The
/// answer lives in <see cref="Api.SeasonEpisodeIndex"/> only in memory ("one answer per (imdb
/// id, season) per plugin lifetime"), and every plugin start throws it away — with today's
/// restarts (one per deploy) the first run afterwards pays the 16 s again.
/// </para>
/// <para>
/// Only the ANSWER to the question "which episodes have aired" is stored: the episode numbers,
/// separated by <c>|</c>. No subtitle, no text, no metadata. The key is
/// <c>imdbId|season</c>.
/// </para>
/// <para>
/// Durability: a season GROWS. That is why age alone is no measure — the caller checks whether
/// the stored list covers all episodes that are on disk (see
/// <see cref="Covers"/>); if it does not, the query is repeated and the answer overwritten. In addition
/// an answer expires after 180 days, so that a season corrected afterwards is fetched again
/// at some point.
/// </para>
/// </summary>
public static class AiredSeasonStore
{
    /// <summary>Shelf life — a season's episode list is stable, but not forever.</summary>
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(180);

    private static readonly object Gate = new();

    private static ScribeSqliteContext? _db;

    /// <summary>
    /// Attaches the store. Called once when the plugin builds its data context; without it the pack
    /// planning keeps asking on every start, exactly as before.
    /// </summary>
    /// <param name="db">The plugin's data context.</param>
    public static void Attach(ScribeSqliteContext? db)
    {
        lock (Gate)
        {
            _db = db;
        }
    }

    /// <summary>
    /// Builds the key of one season.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <returns>The key, e.g. <c>tt1234567|3</c>.</returns>
    public static string KeyOf(string imdbId, int season)
        => imdbId.Trim().ToLowerInvariant() + "|" + season.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads the stored episode numbers of a season.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="numbers">The stored episode numbers, when a fresh answer exists.</param>
    /// <returns>True when a fresh answer exists.</returns>
    public static bool TryGet(string imdbId, int season, out IReadOnlyList<int> numbers)
    {
        numbers = Array.Empty<int>();
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(imdbId) || season < 1)
        {
            return false;
        }

        string id = KeyOf(imdbId, season);
        try
        {
            lock (Gate)
            {
                var row = db.AiredSeasonRows.AsNoTracking().FirstOrDefault(r => r.Id == id);
                if (row == null)
                {
                    return false;
                }

                if (row.Written + Lifetime < DateTime.UtcNow)
                {
                    return false;
                }

                var parsed = Parse(row.Value);
                if (parsed.Count == 0)
                {
                    return false;
                }

                numbers = parsed;
                return true;
            }
        }
        catch (Exception)
        {
            // A store that does not answer must not stop the planning — then it simply queries.
            return false;
        }
    }

    /// <summary>
    /// Stores the episode numbers of a season.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="numbers">The episode numbers that aired.</param>
    public static void Put(string imdbId, int season, IReadOnlyList<int> numbers)
    {
        ScribeSqliteContext? db = Store();
        if (db == null || string.IsNullOrWhiteSpace(imdbId) || season < 1 || numbers.Count == 0)
        {
            return;
        }

        string id = KeyOf(imdbId, season);
        string value = string.Join("|", numbers.OrderBy(n => n).Select(n => n.ToString(CultureInfo.InvariantCulture)));
        try
        {
            lock (Gate)
            {
                var row = db.AiredSeasonRows.FirstOrDefault(r => r.Id == id);
                if (row == null)
                {
                    db.AiredSeasonRows.Add(new AiredSeasonEntity { Id = id, Value = value, Written = DateTime.UtcNow });
                }
                else
                {
                    row.Value = value;
                    row.Written = DateTime.UtcNow;
                }

                db.SaveChanges();
            }
        }
        catch (Exception)
        {
            // Writing is an improvement, not a must: otherwise the next run simply asks again.
        }
    }

    /// <summary>
    /// F-M601: covers a stored answer every episode that is on disk? A season that grew (new episodes
    /// arrived) is asked again instead of being judged by a stale list.
    /// </summary>
    /// <param name="stored">The episode numbers the store knows as aired.</param>
    /// <param name="onDisk">The episode numbers the library holds.</param>
    /// <returns>True when nothing on disk is missing from the stored list.</returns>
    public static bool Covers(IReadOnlyList<int> stored, IEnumerable<int> onDisk)
    {
        if (stored.Count == 0)
        {
            return false;
        }

        var known = stored as ISet<int> ?? new HashSet<int>(stored);
        return onDisk.All(known.Contains);
    }

    /// <summary>
    /// F-M617: fetches a missing context ITSELF instead of silently working in memory — the same
    /// self-help that the TMDb store has had since F-M545. Attaching via
    /// <c>Plugin.AttachStores</c> remains the regular way; this here is the net below it.
    /// </summary>
    /// <returns>The data context, or null when there is none.</returns>
    private static ScribeSqliteContext? Store()
    {
        lock (Gate)
        {
            if (_db == null)
            {
                try
                {
                    _db = Plugin.Instance?.SharedDbContext?.Context;
                }
                catch (Exception)
                {
                    // No plugin context reachable: then it stays in memory.
                }
            }

            return _db;
        }
    }

    private static List<int> Parse(string? value)
    {
        var result = new List<int>();
        if (string.IsNullOrWhiteSpace(value))
        {
            return result;
        }

        foreach (string part in value.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) && number > 0)
            {
                result.Add(number);
            }
        }

        return result;
    }
}

/// <summary>
/// F-M601: the aired episode numbers of one season, as the pack planning needs them.
/// </summary>
public class AiredSeasonEntity
{
    /// <summary>Primary key: <c>imdbId|season</c>.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>The episode numbers that aired, <c>|</c>-separated and ascending.</summary>
    public string Value { get; set; } = string.Empty;

    /// <summary>When the answer was written (UTC) — the age decides whether it is still used.</summary>
    public DateTime Written { get; set; } = DateTime.UtcNow;
}
