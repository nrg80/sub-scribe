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
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Pipeline;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.ScheduledTasks;

/// <summary>
/// TM-27 (operator instruction 31.12.2026): one lightweight candidate produced by the seeder for the
/// library id correction worker. Only the ids already present in Jellyfin are carried; the worker
/// asks TMDb with the title and the year from the file name.
/// </summary>
public sealed class LibraryIdCandidate
{
    /// <summary>Jellyfin item id (Guid as string).</summary>
    public string ItemId { get; set; } = string.Empty;

    /// <summary>Media file path (for display only).</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Display name (for display only).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>True when the item or its file name marks it as a series.</summary>
    public bool IsSeries { get; set; }

    /// <summary>IMDb id Jellyfin currently carries (may be null).</summary>
    public string? Imdb { get; set; }

    /// <summary>TMDb id Jellyfin currently carries (may be null).</summary>
    public string? Tmdb { get; set; }

    /// <summary>Title to ask TMDb with.</summary>
    public string? Title { get; set; }

    /// <summary>Year to ask TMDb with, preferably from the file name.</summary>
    public int? Year { get; set; }
}

/// <summary>
/// TM-27 (operator instruction 31.12.2026): a worker that tests every Jellyfin library item's ids
/// against TMDb by title and year and writes corrections back into the library. It runs before the
/// upload/download pipelines of the same cycle so those pipelines see the corrected ids.
/// </summary>
public sealed class LibraryIdsWorker
{
    private readonly ILibraryManager _libraryManager;
    private readonly TmdbImdbResolver _tmdb;
    private readonly ILogger _logger;

    /// <summary>Initializes the worker.</summary>
    public LibraryIdsWorker(ILibraryManager libraryManager, TmdbImdbResolver tmdb, ILoggerFactory loggerFactory)
    {
        _libraryManager = libraryManager;
        _tmdb = tmdb;
        _logger = loggerFactory.CreateLogger("Jellyfin.Plugin.SubScribe.ScheduledTasks.LibraryIdsWorker");
    }

    /// <summary>
    /// Tests the candidates against TMDb and writes corrections back to Jellyfin.
    /// </summary>
    /// <param name="candidates">Items collected by the seeder.</param>
    /// <param name="config">Plugin configuration (log mode).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Counts: checked, corrected, skipped/failed.</returns>
    public async Task<(int Checked, int Corrected, int Skipped)> RunAsync(
        IEnumerable<LibraryIdCandidate> candidates,
        PluginConfiguration config,
        CancellationToken ct)
    {
        int checkedCount = 0;
        int correctedCount = 0;
        int skippedCount = 0;

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            checkedCount++;

            if (string.IsNullOrWhiteSpace(candidate.Title) || candidate.Year is not int wantYear)
            {
                // No title or year means TMDb cannot be asked strictly. This still counts as tested.
                continue;
            }

            BaseItem? item = null;
            try
            {
                item = _libraryManager.GetItemById(Guid.Parse(candidate.ItemId));
            }
            catch (Exception ex)
            {
                LogUtil.Detail(_logger, "[Sub Scribe-LibraryIds] skip {File}: item not found ({Msg})",
                    System.IO.Path.GetFileName(candidate.Path), ex.Message);
                skippedCount++;
                continue;
            }

            if (item is null)
            {
                skippedCount++;
                continue;
            }

            try
            {
                int? season = null;
                int? episode = null;
                long? runtimeSeconds = null;
                if (item is Episode epItem)
                {
                    season = epItem.ParentIndexNumber;
                    episode = epItem.IndexNumber;
                    if (epItem.RunTimeTicks is > 0)
                    {
                        runtimeSeconds = epItem.RunTimeTicks / TimeSpan.TicksPerSecond;
                    }
                }
                else if (item.RunTimeTicks is > 0)
                {
                    runtimeSeconds = item.RunTimeTicks / TimeSpan.TicksPerSecond;
                }

                var result = await _tmdb
                    .VerifyIdsAgainstTmdbAsync(candidate.Imdb, candidate.Tmdb, candidate.Title, wantYear, candidate.IsSeries, runtimeSeconds, config.DownloadRuntimeToleranceSharePercent, season, episode, ct)
                    .ConfigureAwait(false);

                if (!result.Corrected)
                {
                    continue;
                }

                // Apply the correction exactly as TM-07 prescribes: the pair from TMDb wins.
                if (item.ProviderIds is null)
                {
                    item.ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }

                string? oldImdb = candidate.Imdb;
                string? oldTmdb = candidate.Tmdb;

                if (string.IsNullOrWhiteSpace(result.Imdb))
                {
                    item.ProviderIds.Remove("Imdb");
                }
                else
                {
                    item.ProviderIds["Imdb"] = result.Imdb;
                }

                if (string.IsNullOrWhiteSpace(result.Tmdb))
                {
                    item.ProviderIds.Remove("Tmdb");
                }
                else
                {
                    item.ProviderIds["Tmdb"] = result.Tmdb;
                }

                await _libraryManager
                    .UpdateItemAsync(item, null, MediaBrowser.Controller.Library.ItemUpdateType.MetadataEdit, ct)
                    .ConfigureAwait(false);

                correctedCount++;

                LogUtil.PerItem(
                    config.LogMode,
                    _logger,
                    "[Sub Scribe] id corrected {File}: imdb {OldImdb} -> {NewImdb}, tmdb {OldTmdb} -> {NewTmdb}",
                    System.IO.Path.GetFileName(candidate.Path),
                    oldImdb ?? "-",
                    result.Imdb ?? "-",
                    oldTmdb ?? "-",
                    result.Tmdb ?? "-");
            }
            catch (Exception ex)
            {
                LogUtil.Detail(_logger, "[Sub Scribe-LibraryIds] skip {File}: {Msg}",
                    System.IO.Path.GetFileName(candidate.Path), ex.Message);
                skippedCount++;
            }
        }

        return (checkedCount, correctedCount, skippedCount);
    }

    /// <summary>
    /// Builds a candidate from a Jellyfin item. The year is taken from the file name when it states
    /// one, exactly as TM-05 requires for id tests.
    /// </summary>
    /// <param name="item">The Jellyfin item.</param>
    /// <returns>A candidate, or null when the item has no id to test.</returns>
    public static LibraryIdCandidate? FromItem(BaseItem item)
    {
        string? mediaPath = item.Path;
        if (string.IsNullOrEmpty(mediaPath))
        {
            return null;
        }

        string? title = null;
        int? year = null;
        bool isSeries = false;
        string? imdb = null;
        string? tmdb = null;

        switch (item)
        {
            case Episode ep:
                // TM-27: episodes carry the ids on their series; the test and correction target the series.
                isSeries = true;
                title = ep.Series?.Name;
                year = ep.Series?.ProductionYear;
                ep.Series?.ProviderIds?.TryGetValue("Imdb", out imdb);
                ep.Series?.ProviderIds?.TryGetValue("Tmdb", out tmdb);
                break;
            case Movie movie:
                title = movie.Name;
                year = movie.ProductionYear;
                movie.ProviderIds?.TryGetValue("Imdb", out imdb);
                movie.ProviderIds?.TryGetValue("Tmdb", out tmdb);
                break;
        }

        var parsed = MediaNameParser.Parse(mediaPath);
        if (parsed.IsSeries)
        {
            isSeries = true;
        }

        if (!string.IsNullOrWhiteSpace(parsed.Title))
        {
            title = parsed.Title;
        }

        if (parsed.Year is int py && py > 0)
        {
            year = py;
        }

        if (string.IsNullOrWhiteSpace(imdb) && string.IsNullOrWhiteSpace(tmdb))
        {
            // The brief says the item must carry at least one id to be a candidate.
            return null;
        }

        string itemId;
        if (item is Episode ep2 && ep2.Series != null)
        {
            itemId = ep2.Series.Id.ToString();
        }
        else
        {
            itemId = item.Id.ToString();
        }

        return new LibraryIdCandidate
        {
            ItemId = itemId,
            Path = mediaPath,
            Name = item.Name ?? System.IO.Path.GetFileName(mediaPath),
            IsSeries = isSeries,
            Imdb = imdb,
            Tmdb = tmdb,
            Title = title,
            Year = year
        };
    }
}
