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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Sources;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Api.Endpoints;

/// <summary>
/// SR-14: the SITE side of the series question — "is the series there, and may I create it?" — without our
/// inventory. The counterpart to <see cref="MsubMovieLookup"/>, split out of <see cref="TvstShowStatus"/>.
/// <para>
/// The rule is the one of TM-15/TM-16, unchanged: first the series list (compared exactly), then —
/// only in earnest and only once per run — create, then LOOK UP instead of
/// believing the creation response. The number goes back to the flow, which writes it into the inventory.
/// </para>
/// </summary>
public sealed class TvstShowLookup
{
    private readonly TvSubtitlesClient _client;
    private readonly ILogger? _logger;

    /// <summary>TM-16: at most ONE creation per run — the key is the media item.</summary>
    private readonly ConcurrentDictionary<string, byte> _createAttempted = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="TvstShowLookup"/> class.
    /// </summary>
    /// <param name="client">The client of the series site.</param>
    /// <param name="logger">Optional logger.</param>
    public TvstShowLookup(TvSubtitlesClient client, ILogger? logger = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _logger = logger;
    }

    /// <summary>
    /// SR-14: looks up the series and creates it when it is missing.
    /// </summary>
    /// <param name="title">The name from the TMDb record.</param>
    /// <param name="firstAirYear">The first-air year (the site requires one).</param>
    /// <param name="seasons">The number of seasons (the site allows 1..22).</param>
    /// <param name="memoKey">The run's memo key (the media item).</param>
    /// <param name="dryRun">True: create nothing — then there is no verdict either.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What happened, with the id when the site names one.</returns>
    public async Task<SourceTitleAnswer> FindOrCreateAsync(
        string? title, int? firstAirYear, int? seasons, string? memoKey, bool dryRun, CancellationToken ct)
    {
        string name = (title ?? string.Empty).Trim();
        if (name.Length < 2)
        {
            return new SourceTitleAnswer(SourceTitleState.NotAskable, Reason: "the record names no usable title");
        }

        // (b) Exactly in the series list. An empty or unreadable list is NOT "the series does
        // not exist" — it is queried once more, and only when it is unclear again is the run blind.
        var shows = await ShowsOrNullAsync(ct).ConfigureAwait(false);
        if (shows is null)
        {
            return new SourceTitleAnswer(SourceTitleState.Unclear, Reason: "the show list was not readable (twice)");
        }

        var exact = TvSubtitlesClient.ResolveShow(shows, name);
        if (exact is > 0)
        {
            // SR-27/SR-46: the name alone is not enough — the series list carries no year. Only the
            // period of the site search says whether the namesake is our series. If it does not start in our
            // year, it is a different series and a new creation is tried (the site may attach it to a namesake,
            // which is caught after creation). If the search is silent, nothing is claimed here.
            if (firstAirYear is int namensvetterJahr)
            {
                var mitJahr = await _client.SearchShowsWithYearsAsync(name, cancellationToken: ct).ConfigureAwait(false);
                var (nummer, _) = TvSubtitlesClient.ResolveShowForYear(mitJahr, name, namensvetterJahr);
                if (nummer is int id)
                {
                    return new SourceTitleAnswer(SourceTitleState.Ready, Id(id));
                }

                // No hit starts in our year: the namesake is a different series. Continue to creation (c).
            }
            else
            {
                return new SourceTitleAnswer(SourceTitleState.Ready, Id(exact));
            }
        }

        // (c) Create — never in a dry run.
        if (dryRun)
        {
            return new SourceTitleAnswer(
                SourceTitleState.NotAskable,
                Reason: $"dry run: '{name}' is not on the page, nothing created");
        }

        string schluessel = string.IsNullOrEmpty(memoKey) ? "title:" + name : memoKey!;
        if (!_createAttempted.TryAdd(schluessel, 0))
        {
            return new SourceTitleAnswer(
                SourceTitleState.Unclear, Reason: "creating this show was already tried in this run");
        }

        // SR-46-Nachtrag 2: without a known first-air year the year check has no basis and no
        // creation is allowed. A pure name hit was already taken above.
        if (firstAirYear is not int jahr || jahr < 1900 || jahr > 2100)
        {
            return new SourceTitleAnswer(
                SourceTitleState.NotAskable, Reason: "no first-air year to prove the page entry");
        }

        var staffeln = Math.Clamp(seasons ?? 1, 1, TvSubtitlesClient.MaxSeason);

        // TM-16: what is sent is the body of the real form; the response is CLASSIFIED, not
        // believed — the number is looked up.
        string outcome;
        int? status = null;
        string? seitenText = null;
        try
        {
            var answer = await _client
                .AddShowAsync(TvSubtitlesClient.BuildAddShow(name, jahr, staffeln), dryRun: false, ct)
                .ConfigureAwait(false);
            outcome = answer.Outcome;
            status = answer.Status;
            seitenText = answer.Response;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A cancellation after sending is NO proof that nothing was created.
            outcome = TvstAddShowOutcome.Unclear;
            seitenText = ex.Message;
        }

        var gefunden = await FindShowIdAsync(name, ct).ConfigureAwait(false);
        var zustand = SettleStatus(outcome, gefunden);

        if (gefunden is > 0)
        {
            // SR-27/SR-46: what the site has created is LOOKED UP instead of believed — its form
            // also attaches a title to an existing object with a similar name. If the
            // object does not start in our year, it is a foreign series: no submission.
            if (firstAirYear is int angelegtJahr)
            {
                var mitJahr = await _client.SearchShowsWithYearsAsync(name, fresh: true, ct).ConfigureAwait(false);
                var eintrag = mitJahr.FirstOrDefault(e => e.Id == gefunden.Value);
                if (eintrag.Id > 0 && eintrag.FromYear is int von && angelegtJahr != von)
                {
                    _logger?.LogWarning(
                        "tvst: \"{Name}\" landed on id {Id}, which starts in {Von}, not {Jahr} (SR-27, SR-46)",
                        name, eintrag.Id, von, angelegtJahr);
                    return new SourceTitleAnswer(
                        SourceTitleState.NotAskable,
                        Reason: $"the page put \"{name}\" on id {eintrag.Id}, which starts in {von}, not {angelegtJahr}");
                }
            }

            // TM-16: confirmed created OR was already there — the number is the answer
            // in both cases, only the state differs.
            return zustand == TvstShowStatus.Created
                ? new SourceTitleAnswer(SourceTitleState.Created, Id(gefunden))
                : new SourceTitleAnswer(
                    SourceTitleState.Ready,
                    Id(gefunden),
                    $"the page did not confirm the creation (\"{outcome}\"), but the show is there");
        }

        if (zustand == TvstShowStatus.CreatedIdUnknown)
        {
            return new SourceTitleAnswer(
                SourceTitleState.CreatedWithoutId,
                Reason: $"created without a readable id (HTTP {status?.ToString(CultureInfo.InvariantCulture) ?? "?"})");
        }

        if (zustand == TvstShowStatus.Refused)
        {
            // A content-level no from the site — no second attempt.
            return new SourceTitleAnswer(
                SourceTitleState.NotFound,
                Reason: $"the page refused the creation (HTTP {status?.ToString(CultureInfo.InvariantCulture) ?? "?"}): {seitenText}");
        }

        return new SourceTitleAnswer(
            SourceTitleState.Unclear,
            Reason: "the page did not confirm the creation and the show is not in the list");
    }

    /// <summary>
    /// TM-15: the site's series list — once, a second time on an unclear response.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The list, or null when it stayed unclear on the second attempt too.</returns>
    private async Task<IReadOnlyDictionary<int, string>?> ShowsOrNullAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var shows = await _client.ShowsAsync(ct).ConfigureAwait(false);
                if (shows.Count > 0)
                {
                    return shows;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(
                    "[tvsubtitles] show list not readable (attempt {Attempt}): {Error}", attempt + 1, ex.Message);
            }
        }

        return null;
    }

    /// <summary>
    /// TM-15/TM-16: look up which number the series carries now — via the search, then via the list.
    /// The follow-up after creating is retried up to four times with short pauses, and every attempt
    /// asks the site freshly, bypassing the shelf.
    /// </summary>
    /// <param name="title">The name the creation carried.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number, or null when no response shows it.</returns>
    private async Task<int?> FindShowIdAsync(string title, CancellationToken ct)
    {
        // Betreiber 31.12.2026: the id is added almost instantly, but one follow-up pass is not always
        // enough. Four attempts with 1 s / 2 s / 4 s pauses keep the total wait under 10 s and let the site settle.
        int[] delays = { 1000, 2000, 4000 };
        for (var attempt = 0; attempt <= delays.Length; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(delays[attempt - 1], ct).ConfigureAwait(false);
            }

            try
            {
                var hits = await _client.SearchShowsAsync(title, fresh: true, ct).ConfigureAwait(false);
                if (hits.Count > 0)
                {
                    var id = TvSubtitlesClient.ResolveShow(hits, title);
                    if (id is > 0)
                    {
                        return id;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("[tvsubtitles] show search not readable (attempt {Attempt}): {Error}", attempt + 1, ex.Message);
            }
        }

        // Final fallback: the series list, freshly, in case the search index lags behind the browse list.
        var shows = await ShowsOrNullAsync(ct).ConfigureAwait(false);
        return shows is null ? null : TvSubtitlesClient.ResolveShow(shows, title);
    }

    /// <summary>SR-14: the id as a string.</summary>
    /// <param name="id">The site's number.</param>
    /// <returns>The id, or null.</returns>
    private static string? Id(int? id) => id is > 0 ? id.Value.ToString(CultureInfo.InvariantCulture) : null;

    /// <summary>
    /// TM-16: what follows from response and lookup. The rule is deliberately small and checkable:
    /// found and confirmed → created; found without confirmation → was already there; not found,
    /// but confirmed → created without a readable number; not found and rejected → rejected; everything
    /// else → no verdict.
    /// </summary>
    /// <param name="outcome">The outcome of the creation.</param>
    /// <param name="showId">The number found afterwards, or null.</param>
    /// <returns>One of the values from <see cref="TvstShowStatus"/>.</returns>
    public static string SettleStatus(string outcome, int? showId)
    {
        if (showId is > 0)
        {
            return outcome == TvstAddShowOutcome.Created ? TvstShowStatus.Created : TvstShowStatus.Existed;
        }

        return outcome switch
        {
            TvstAddShowOutcome.Created => TvstShowStatus.CreatedIdUnknown,
            TvstAddShowOutcome.Refused => TvstShowStatus.Refused,
            _ => TvstShowStatus.Unclear,
        };
    }
}
