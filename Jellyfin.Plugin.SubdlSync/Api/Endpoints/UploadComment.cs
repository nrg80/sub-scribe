using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Jellyfin.Plugin.SubScribe.Api.Endpoints;

/// <summary>
/// F-M574 (operator requirement 17.11.2026, sharpened twice: "Imdb/tmdb please in the official
/// upper/lower case"):
/// <code>
/// IMDb: tt15875168 / TMDb: 201124 — S01E05: Mo / Tombstone — 2022
/// </code>
/// The site turns every line break into a space (seen in production on 17.11.2026), so a visible
/// dash separates the three parts.
/// The comment is the only place where the correct episode title travels along — the file name is
/// built by the site from its own episode entry (measured on "Mo" S01E05: library "Tombstone",
/// site "Episode 5"). A line is dropped when its content is missing; nothing is guessed.
/// </summary>
public static class UploadComment
{
    /// <summary>Builds the comment for an episode.</summary>
    /// <param name="imdbId">IMDb id (series).</param>
    /// <param name="tmdbId">TMDb id (series).</param>
    /// <param name="season">Season.</param>
    /// <param name="episode">Episode.</param>
    /// <param name="showTitle">Series title.</param>
    /// <param name="episodeTitle">Episode title, null for a placeholder.</param>
    /// <param name="year">Year of the title, 0 when unknown.</param>
    /// <param name="release">Full release name; omitted when null or empty.</param>
    /// <returns>The multi-line comment.</returns>
    public static string Series(
        string? imdbId, string? tmdbId, int season, int episode,
        string? showTitle, string? episodeTitle, int year, string? release = null)
    {
        var zweite = new List<string>
        {
            "S" + season.ToString("D2", CultureInfo.InvariantCulture)
                + "E" + episode.ToString("D2", CultureInfo.InvariantCulture),
        };

        if (!string.IsNullOrWhiteSpace(showTitle))
        {
            zweite[0] += ": " + showTitle.Trim();
        }

        if (!string.IsNullOrWhiteSpace(episodeTitle))
        {
            zweite.Add(episodeTitle.Trim());
        }

        return Build(imdbId, tmdbId, string.Join(" / ", zweite), year, release);
    }

    /// <summary>
    /// Builds the comment for a season pack (tvst): the line names the season instead of the
    /// episode, the episode title is dropped. Same style as <see cref="Series"/>, so that a single
    /// and a pack upload read side by side — example:
    /// <c>IMDb: tt33246591 / TMDb: 271087 — S02: The Assassin — 2025</c>.
    /// </summary>
    /// <param name="imdbId">IMDb id (series).</param>
    /// <param name="tmdbId">TMDb id (series).</param>
    /// <param name="season">Season.</param>
    /// <param name="showTitle">Series title.</param>
    /// <param name="year">Year of the title, 0 when unknown.</param>
    /// <param name="release">Full release name; omitted when null or empty.</param>
    /// <returns>The comment.</returns>
    public static string Season(string? imdbId, string? tmdbId, int season, string? showTitle, int year, string? release = null)
    {
        var zeile = "S" + season.ToString("D2", CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(showTitle))
        {
            zeile += ": " + showTitle.Trim();
        }

        return Build(imdbId, tmdbId, zeile, year, release);
    }

    /// <summary>Builds the comment for a movie (the episode line is dropped).</summary>
    /// <param name="imdbId">IMDb id.</param>
    /// <param name="tmdbId">TMDb id.</param>
    /// <param name="movieTitle">Movie title.</param>
    /// <param name="year">Year, 0 when unknown.</param>
    /// <param name="release">Full release name; omitted when null or empty.</param>
    /// <returns>The multi-line comment.</returns>
    public static string Movie(string? imdbId, string? tmdbId, string? movieTitle, int year, string? release = null)
        => Build(imdbId, tmdbId, movieTitle, year, release);

    private static string Build(string? imdbId, string? tmdbId, string? zweiteZeile, int year, string? release = null)
    {
        var zeilen = new List<string>();
        var ids = new List<string>();
        if (!string.IsNullOrWhiteSpace(imdbId))
        {
            ids.Add("IMDb: " + imdbId.Trim());
        }

        if (!string.IsNullOrWhiteSpace(tmdbId))
        {
            ids.Add("TMDb: " + tmdbId.Trim());
        }

        if (ids.Count > 0)
        {
            zeilen.Add(string.Join(" / ", ids));
        }

        if (!string.IsNullOrWhiteSpace(zweiteZeile))
        {
            zeilen.Add(zweiteZeile.Trim());
        }

        if (year > 0)
        {
            zeilen.Add(year.ToString(CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrWhiteSpace(release))
        {
            var cleaned = release.Trim();
            if (cleaned.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
            {
                cleaned = cleaned[..^4];
            }

            zeilen.Add("Release: " + cleaned);
        }

        // Operator decision 17.11.2026: "a dash please" — the site knows no line breaks.
        return string.Join(" — ", zeilen);
    }
}
