using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.SubScribe.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Registry;

/// <summary>
/// F-M1175: the season census — one row per (series, season, episode) that states which subtitle
/// languages the FILE carries, together with the size and write time it was read for.
/// <para>
/// Why it exists: the pack plan used to ask Jellyfin for each episode's stream list on every run,
/// and right after arrival that list is empty because the server has not looked into the file yet.
/// The empty answer was then written down as "the file does not carry this language" and kept the
/// pack away for good. The census replaces that question with a written finding: it is read once
/// (ffprobe, no text decoded), stays valid until the file changes, and is the only thing the pack
/// decision reads about the files.
/// </para>
/// </summary>
public static class SeasonCensusStore
{
    /// <summary>Prefix of every key, so a census row is recognisable in the store.</summary>
    public const string KeyPrefix = "census|";

    /// <summary>
    /// F-M1175: version of the reading rules, stored inside the row. A row written by an older rule is
    /// no finding any more — it is read again instead of being trusted (measured 25.12.2026: the first
    /// version tested the whole stream title against the SDH marker instead of its single words, so
    /// every track of „12 12 12" stood as plain although its title ends in „(SDH)").
    /// </summary>
    public const string FormatMark = "v2";

    /// <summary>Marks a hearing-impaired track inside the stored list.</summary>
    public const string HiMark = "|1";

    /// <summary>Marks a plain track inside the stored list.</summary>
    public const string PlainMark = "|0";

    /// <summary>
    /// The primary key of one census row.
    /// </summary>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number.</param>
    /// <returns>The key.</returns>
    public static string KeyOf(string imdbId, int season, int episode)
        => KeyPrefix
           + (imdbId ?? string.Empty).Trim().ToLowerInvariant()
           + "|" + season.ToString(CultureInfo.InvariantCulture)
           + "|" + episode.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Encodes the language list of one file: canonical code, the HI marker, sorted, comma separated.
    /// </summary>
    /// <param name="tracks">Language and variant of every subtitle track of the file.</param>
    /// <returns>The storable form.</returns>
    public static string Encode(IEnumerable<(string Language, bool Hi)> tracks)
        => FormatMark + "|" + string.Join(
            ",",
            (tracks ?? Enumerable.Empty<(string Language, bool Hi)>())
                .Where(t => !string.IsNullOrWhiteSpace(t.Language))
                .Select(t => t.Language.Trim().ToUpperInvariant() + (t.Hi ? HiMark : PlainMark))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(t => t, StringComparer.Ordinal));

    /// <summary>
    /// Reads the stored language list back.
    /// </summary>
    /// <param name="stored">The storable form.</param>
    /// <returns>Language and variant per track.</returns>
    public static HashSet<(string Language, bool Hi)> Decode(string? stored)
    {
        var ergebnis = new HashSet<(string Language, bool Hi)>();
        if (string.IsNullOrWhiteSpace(stored))
        {
            return ergebnis;
        }

        // F-M1175: a row of an older reading rule is no finding — it is read again.
        if (!stored.StartsWith(FormatMark + "|", StringComparison.Ordinal))
        {
            return ergebnis;
        }

        stored = stored[(FormatMark.Length + 1)..];

        foreach (string teil in stored.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            bool hi = teil.EndsWith(HiMark, StringComparison.Ordinal);
            string code = teil.EndsWith(HiMark, StringComparison.Ordinal) || teil.EndsWith(PlainMark, StringComparison.Ordinal)
                ? teil[..^2]
                : teil;
            if (code.Length > 0)
            {
                ergebnis.Add((code, hi));
            }
        }

        return ergebnis;
    }

    /// <summary>
    /// The census rows of one season, by episode number.
    /// </summary>
    /// <param name="db">The shared store.</param>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <returns>Episode to row; empty when nothing is written yet.</returns>
    public static Dictionary<int, SeasonCensusEntity> Read(ScribeSqliteContext? db, string imdbId, int season)
    {
        var ergebnis = new Dictionary<int, SeasonCensusEntity>();
        if (db == null || string.IsNullOrWhiteSpace(imdbId) || season < 0)
        {
            return ergebnis;
        }

        string anfang = KeyPrefix + (imdbId ?? string.Empty).Trim().ToLowerInvariant() + "|" + season.ToString(CultureInfo.InvariantCulture) + "|";
        try
        {
            lock (db.Gate)
            {
                foreach (var row in db.SeasonCensusRows.AsNoTracking().Where(r => r.Id.StartsWith(anfang)).ToList())
                {
                    ergebnis[row.Episode] = row;
                }
            }
        }
        catch (Exception)
        {
            // A store that does not answer means "nothing written yet": the census is read again.
        }

        return ergebnis;
    }

    /// <summary>
    /// Writes one episode's row, replacing an older one.
    /// </summary>
    /// <param name="db">The shared store.</param>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="episode">Episode number.</param>
    /// <param name="tracks">Language and variant per subtitle track of the file.</param>
    /// <param name="length">File size the list was read for.</param>
    /// <param name="writeTicks">Last write time (UTC ticks) the list was read for.</param>
    public static void Put(
        ScribeSqliteContext? db,
        string imdbId,
        int season,
        int episode,
        IEnumerable<(string Language, bool Hi)> tracks,
        long length,
        long writeTicks)
    {
        if (db == null || string.IsNullOrWhiteSpace(imdbId))
        {
            return;
        }

        string id = KeyOf(imdbId, season, episode);
        string liste = Encode(tracks);
        try
        {
            lock (db.Gate)
            {
                var row = db.SeasonCensusRows.FirstOrDefault(r => r.Id == id);
                if (row == null)
                {
                    db.SeasonCensusRows.Add(new SeasonCensusEntity
                    {
                        Id = id,
                        ImdbId = (imdbId ?? string.Empty).Trim().ToLowerInvariant(),
                        Season = season,
                        Episode = episode,
                        Languages = liste,
                        FileLength = length,
                        FileWrittenTicks = writeTicks,
                        Written = DateTime.UtcNow,
                    });
                }
                else
                {
                    row.Languages = liste;
                    row.FileLength = length;
                    row.FileWrittenTicks = writeTicks;
                    row.Written = DateTime.UtcNow;
                }

                db.SaveChanges();
            }
        }
        catch (Exception ex)
        {
            // Writing the census is an improvement, never a precondition — but a silent write hid a
            // table-mapping bug once (25.12.2026: the model wrote to a table that did not exist), so
            // the failure is named.
            db.Logger?.LogWarning("[Sub Scribe] the season census of {Imdb} S{Season}E{Episode} could not be written ({Msg}).", imdbId, season, episode, ex.Message);
        }
    }

    /// <summary>
    /// Drops the census rows of one season — used by the reset.
    /// </summary>
    /// <param name="db">The shared store.</param>
    /// <param name="imdbId">Series IMDb id.</param>
    /// <param name="season">Season number.</param>
    /// <returns>How many rows went.</returns>
    public static int ClearSeason(ScribeSqliteContext? db, string imdbId, int season)
    {
        if (db == null || string.IsNullOrWhiteSpace(imdbId))
        {
            return 0;
        }

        string anfang = KeyPrefix + (imdbId ?? string.Empty).Trim().ToLowerInvariant() + "|" + season.ToString(CultureInfo.InvariantCulture) + "|";
        try
        {
            lock (db.Gate)
            {
                var zeilen = db.SeasonCensusRows.Where(r => r.Id.StartsWith(anfang)).ToList();
                db.SeasonCensusRows.RemoveRange(zeilen);
                db.SaveChanges();
                return zeilen.Count;
            }
        }
        catch (Exception)
        {
            return 0;
        }
    }
}

/// <summary>
/// F-M1175: one line of the season census — which subtitle languages one file carries, and the file
/// state those languages were read for.
/// </summary>
public class SeasonCensusEntity
{
    /// <summary>Primary key: <c>census|imdb|season|episode</c>.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Series IMDb id, lower case.</summary>
    public string ImdbId { get; set; } = string.Empty;

    /// <summary>Season number.</summary>
    public int Season { get; set; }

    /// <summary>Episode number.</summary>
    public int Episode { get; set; }

    /// <summary>Languages of the file: canonical code plus HI marker, comma separated.</summary>
    public string Languages { get; set; } = string.Empty;

    /// <summary>Size of the file the list was read for.</summary>
    public long FileLength { get; set; }

    /// <summary>Last write time of the file (UTC ticks) the list was read for.</summary>
    public long FileWrittenTicks { get; set; }

    /// <summary>When the row was written (UTC).</summary>
    public DateTime Written { get; set; } = DateTime.UtcNow;
}
