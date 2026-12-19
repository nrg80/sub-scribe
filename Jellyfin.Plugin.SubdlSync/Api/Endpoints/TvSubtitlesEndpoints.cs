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
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Configuration;
using Jellyfin.Plugin.SubScribe.Data;
using Jellyfin.Plugin.SubScribe.Registry;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Api.Endpoints;

/// <summary>
/// F-M483: the tvsubtitles.net download endpoint. The source has no id index, so the series is resolved
/// by NAME out of its show list, then the season's episode pages are walked until one states the wanted
/// season and episode. That walk is the price of a source without an API — it is bounded by the season
/// (at most 22 pages) and stops at the first match.
/// <para>
/// WIRED = false (F-M484): the endpoint exists and is tested, but the pipeline's run loop still calls
/// SubDL only. Nothing is gained by claiming otherwise in the GUI.
/// </para>
/// </summary>
public sealed class TvSubtitlesDownloadEndpoint : IDownloadEndpoint
{
    private readonly TvSubtitlesClient _client;

    /// <summary>
    /// Initializes a new instance of the <see cref="TvSubtitlesDownloadEndpoint"/> class.
    /// </summary>
    /// <param name="client">The tvsubtitles.net client.</param>
    public TvSubtitlesDownloadEndpoint(TvSubtitlesClient client) =>
        _client = client ?? throw new ArgumentNullException(nameof(client));

    /// <summary>
    /// F-M533: how many entries of the LAST search were dropped because a field contradicted the
    /// site's own vocabulary — the operator's rule (17.11.2026): report it, drop the entry, keep the
    /// run going.
    /// <para>
    /// F-M686: the counter lives on the CLIENT (<see cref="TvSubtitlesClient.LastRejectedByFormat"/>), because
    /// the search now sits behind the engine and the run only has the client in hand. This
    /// property is the old read site and counts the same value.
    /// </para>
    /// </summary>
    public int LastRejectedByFormat
    {
        get => _client.LastRejectedByFormat;
        private set => _client.LastRejectedByFormat = value;
    }

    /// <inheritdoc />
    public SubtitleProvider Provider => SubtitleProvider.TvSubtitles;

    /// <inheritdoc />
    public bool Wired => true;

    /// <summary>
    /// F-M483: the site's language code for a two-letter language. SubDL speaks ISO-ish codes, the site
    /// has its own set (F-M480).
    /// <para>
    /// F-M502: the mapping itself has stood since the operator instruction of 15.11.2026 ("But keep it tvst
    /// specific. The other mapping is subdl specific.") in
    /// <see cref="TvSubtitlesClient.SiteLanguage"/> and is only passed through here — a second
    /// table at this place would be exactly the shared assignment that must not exist.
    /// </para>
    /// </summary>
    /// <param name="language">Two-letter language, any case.</param>
    /// <returns>The site's code, or null when the site has no such language.</returns>
    public static string? SiteLanguage(string? language) => TvSubtitlesClient.SiteLanguage(language);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SubtitleHit>> SearchAsync(
        SubtitleQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var language = SiteLanguage(query.Language)
            ?? throw new ArgumentException(
                "tvsubtitles.net has no language '" + query.Language + "'", nameof(query));

        if (string.IsNullOrWhiteSpace(query.ShowName))
        {
            // No id index on this source: without a title there is nothing to look up.
            return Array.Empty<SubtitleHit>();
        }

        // F-M523: what this search resolves is valid for it alone. The old value must never survive.
        _client.LastResolvedShowId = null;
        LastRejectedByFormat = 0;

        var shows = await _client.ShowsAsync(cancellationToken).ConfigureAwait(false);
        var showId = TvSubtitlesClient.ResolveShow(shows, query.ShowName);
        if (showId is null)
        {
            return Array.Empty<SubtitleHit>();
        }

        // F-M523: pass the number on to the caller — the download writes it into the store,
        // so that the next run does not have to fetch the show list at all (F-M501).
        _client.LastResolvedShowId = showId.Value;



        // F-M664 (operator instruction 21.11.2026: "Within tvst first the season zip, then single, then
        // hi."): two lists, because it is two pages and three stages. `hits` carries the REGULAR page
        // (stage 1 and 2), `hiTreffer` the HI page (stage 3). The HI hits are appended only at the end —
        // they are collected where they arise (ZIP names, ear image), but passed on only after
        // both regular stages are through.
        var hits = new List<SubtitleHit>();
        var hiTreffer = new List<SubtitleHit>();

        // F-M663 (operator instruction 21.11.2026): STAGE 1 is the season ZIP. Measured on a show S02:
        // 27 files for 9 episodes in ONE ZIP per language (610.807 B), Regular and HI separated by `.HI.`.
        // The ZIP lies in the disk cache (F-M665); the client's memo holds only the names
        // (F-M766) — so the season costs ONE fetch instead of one per episode, and without holding the bytes
        // for the whole run.
        bool regulaerGedeckt = false;
        bool hiGedeckt = false;

        // F-M693: this source's switch decides whether stage 1 is taken at all. Off means
        // NOT "no containers" but "the single path first" — the ZIP remains an offer of the run,
        // it is just not fetched first.
        if (query.Season > 0 && query.PreferSeasonZip)
        {
            var pack = await _client.SeasonPackAsync(showId.Value, query.Season, language, cancellationToken)
                .ConfigureAwait(false);
            for (int i = 0; i < pack.Count; i++)
            {
                var datei = pack[i];
                if (datei.Season != query.Season || datei.Episode != query.Episode)
                {
                    continue;
                }

                if (!string.Equals(datei.Language, language, StringComparison.Ordinal))
                {
                    continue;
                }

                string release = datei.Name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase)
                    ? datei.Name[..^4]
                    : datei.Name;

                // F-M663: the same gates as an entry of the episode page — language and rip against the
                // site's vocabulary. Only the REPORT path drops out here: a ZIP entry has no sid,
                // and a "Report bad" request with an invented number would be worse than no report.
                var pruefung = TvstMetadataChecks.CheckEntry(
                    new TvSubtitlesEntry(string.Empty, datei.Language, string.Empty, release, string.Empty, datei.HearingImpaired));
                if (pruefung.Count > 0)
                {
                    LastRejectedByFormat++;
                    continue;
                }

                var zipTreffer = new SubtitleHit(
                    SubtitleProvider.TvSubtitles,
                    SeasonPackId(showId.Value, query.Season, language, i),
                    datei.Language,
                    string.Empty,
                    release,
                    false,
                    datei.HearingImpaired,
                    // F-M760: the number of files in this season ZIP — it is already read
                    // here anyway, so it is passed on instead of guessed later.
                    pack.Count);

                // F-M664: the mark decides the PAGE, not the stage. The regular version of the
                // ZIP is stage 1 and goes on immediately; the HI version moves into the stage 3 basket and
                // is appended only after the single path.
                if (datei.HearingImpaired)
                {
                    hiGedeckt = true;
                    hiTreffer.Add(zipTreffer);
                }
                else
                {
                    regulaerGedeckt = true;
                    hits.Add(zipTreffer);
                }
            }
        }

        // F-M663/F-M664: STAGE 2 is the single path of the episode page, and STAGE 3 is HI. Both need
        // the same page; it is read ONCE, but each page takes only what its stage covers:
        //   * regular entries only as long as stage 1 (ZIP) has not covered the regular slot,
        //   * HI entries only as long as the HI page is open — and they move into `hiTreffer`.
        // If both are covered, the episode page is not queried at all.
        if (!regulaerGedeckt || !hiGedeckt)
        {
            // F-M943 (operator instruction 09.12.2026: "If it isn't even listed on tvst in
            // the overview"): the season page lists PER EPISODE the languages that exist. If it does not name the
            // wanted one, the single path is as hopeless as the package — and the page
            // is not fetched for it. Measured on "The Middle" season 8: en and fr, no de.
            if (!await _client.SeasonCarriesLanguageAsync(showId.Value, query.Season, language, cancellationToken)
                    .ConfigureAwait(false))
            {
                return hits;
            }

            // F-M995: the season page names, per episode, the episode page AND the languages that exist.
            // That removes the paging through all episode pages just to read their heading
            // (F-M543) — and an episode that does not carry the wanted language is not fetched
            // at all.
            var zeilen = await _client.SeasonRowsAsync(showId.Value, query.Season, cancellationToken)
                .ConfigureAwait(false);

            foreach (var zeile in zeilen)
            {
                if (zeile.Season != query.Season || zeile.Episode != query.Episode)
                {
                    continue;
                }

                if (zeile.Languages.Count > 0
                    && !zeile.Languages.Contains(language, StringComparer.Ordinal))
                {
                    Pipeline.LogUtil.Detail(
                        _client.Logger,
                        "[Sub Scribe-Page] skip {Show}-{Season} episode {Episode}: the season page lists {Have}, not {Want} (F-M995)",
                        showId.Value, query.Season, query.Episode, string.Join(",", zeile.Languages), language);
                    continue;
                }

                int page = zeile.PageId;

                var entries = await _client.EntriesAsync(page, cancellationToken).ConfigureAwait(false);
                foreach (var e in entries)
                {
                    if (!string.Equals(e.Language, language, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    // F-M663/F-M664: a page whose stage is already covered is not filled a
                    // second time here — and an HI file never lands on the regular page.
                    if (e.HearingImpaired ? hiGedeckt : regulaerGedeckt)
                    {
                        continue;
                    }

                    var falsch = TvstMetadataChecks.CheckEntry(e);
                    if (falsch.Count > 0)
                    {
                        await TvstMetadataChecks.EmitAsync(_client, falsch, e.SubtitleId, e.Release, cancellationToken)
                            .ConfigureAwait(false);
                        LastRejectedByFormat++;
                        continue;
                    }

                    var treffer = new SubtitleHit(
                        SubtitleProvider.TvSubtitles, e.SubtitleId, e.Language, e.Rip, e.Release, false, e.HearingImpaired);

                    if (e.HearingImpaired)
                    {
                        hiGedeckt = true;
                        hiTreffer.Add(treffer);
                    }
                    else
                    {
                        regulaerGedeckt = true;
                        hits.Add(treffer);
                    }
                }

                if (regulaerGedeckt && hiGedeckt)
                {
                    break;
                }
            }
        }

        // F-M664: STAGE 3 — only NOW do the HI hits go on, after the season ZIP and after the
        // single entry. They therefore stand behind every regular row: whoever reads the response sees
        // the order of the stages, not the order of the fetches.
        hits.AddRange(hiTreffer);
        return hits;
    }

    /// <summary>
    /// F-M663: the handle of a hit from the season ZIP. The site knows no individual ids
    /// for a season ZIP (unlike for every file of the episode page) — the handle therefore names what the
    /// memo in the client needs: show, season, language and the number of the entry in the archive.
    /// </summary>
    /// <param name="showId">The site's show id.</param>
    /// <param name="season">Season number.</param>
    /// <param name="language">The site's language code.</param>
    /// <param name="index">Position in the archive's entry list.</param>
    /// <returns>The handle, e.g. <c>seasonpack:3234:2:en:4</c>.</returns>
    public static string SeasonPackId(int showId, int season, string language, int index) =>
        "seasonpack:"
        + showId.ToString(CultureInfo.InvariantCulture) + ":"
        + season.ToString(CultureInfo.InvariantCulture) + ":"
        + (language ?? string.Empty).Trim().ToLowerInvariant() + ":"
        + index.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// F-M663: reads <see cref="SeasonPackId"/> back. False for every other handle — a
    /// subtitle id of the site is a number and must never be read as an archive entry.
    /// </summary>
    /// <param name="id">The handle a hit carries.</param>
    /// <param name="showId">Show id, 0 when the handle is not a season pack.</param>
    /// <param name="season">Season, 0 when the handle is not a season pack.</param>
    /// <param name="language">The site's language code, empty when the handle is not a season pack.</param>
    /// <param name="index">Entry number, -1 when the handle is not a season pack.</param>
    /// <returns>True when the handle names an entry of a season archive.</returns>
    public static bool TryParseSeasonPackId(
        string? id, out int showId, out int season, out string language, out int index)
    {
        showId = 0;
        season = 0;
        language = string.Empty;
        index = -1;
        if (string.IsNullOrEmpty(id) || !id.StartsWith("seasonpack:", StringComparison.Ordinal))
        {
            return false;
        }

        var parts = id.Split(':');
        return parts.Length == 5
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out showId)
            && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out season)
            && int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out index)
            && (language = parts[3]).Length > 0
            && index >= 0;
    }

    /// <inheritdoc />
    public async Task<SubtitlePayload?> FetchAsync(
        SubtitleHit hit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hit);
        if (string.IsNullOrWhiteSpace(hit.Id))
        {
            return null;
        }

        // F-M663: a hit from the season ZIP is read from the memo — NO second request.
        if (TryParseSeasonPackId(hit.Id, out int showId, out int season, out string packLanguage, out int index))
        {
            var (packName, packData) = await _client
                .DownloadPackMemberAsync(showId, season, packLanguage, index, cancellationToken)
                .ConfigureAwait(false);
            return packData.Length == 0 ? null : new SubtitlePayload(packName, packData, hit.Language);
        }

        var (name, data) = await _client.DownloadAsync(hit.Id, cancellationToken).ConfigureAwait(false);
        return data.Length == 0 ? null : new SubtitlePayload(name, data, hit.Language);
    }
}

/// <summary>
/// F-M483: the tvsubtitles.net upload endpoint. The site is written by a form, so the ticket is turned
/// into the form's fields (F-M481) and sent as multipart. A dry run builds the same body and sends
/// nothing — which is also the default, so a mis-wired caller cannot upload by accident.
/// </summary>
public sealed class TvSubtitlesUploadEndpoint : IUploadEndpoint
{
    private readonly TvSubtitlesClient _client;
    private readonly bool _dryRun;
    private readonly ILogger? _logger;
    private readonly ContentHashRegistry? _registry;

    /// <summary>
    /// Initializes a new instance of the <see cref="TvSubtitlesUploadEndpoint"/> class.
    /// </summary>
    /// <param name="client">The tvsubtitles.net client.</param>
    /// <param name="dryRun">True (default) builds the request and sends nothing. The plugin's own
    /// DryRun switch is passed in here — it is not read inside, so the endpoint stays testable.</param>
    /// <param name="logger">Optional logger — it only ever says why an id could not be read back.</param>
    /// <param name="registry">
    /// F-M642: the store into which a successful pack writes its row. Optional, because a
    /// dry run and every suite must run without a store; without one nothing is booked.
    /// </param>
    public TvSubtitlesUploadEndpoint(
        TvSubtitlesClient client,
        bool dryRun = true,
        ILogger? logger = null,
        ContentHashRegistry? registry = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _dryRun = dryRun;
        _logger = logger;
        _registry = registry;
    }

    /// <inheritdoc />
    public SubtitleProvider Provider => SubtitleProvider.TvSubtitles;

    /// <inheritdoc />
    public bool Wired => true;

    /// <inheritdoc />
    public async Task<EndpointAnswer> SendAsync(
        UploadTicket ticket, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ticket);

        if (ticket.SeasonPack)
        {
            // F-M641 (operator specification 20.11.2026): a season pack goes to the
            // season slot of the site as ONE zip (episode=0) — not as an episode without a number. The file must be a zip
            // (otherwise the site would place an .srt in the season slot).
            //
            // F-M765 (operator 26.11.2026: "Yes, take it out"): the global
            // pack switch formerly read here is gone. It had already been replaced on 23.11.2026 by the source's
            // "Packs" switch (F-M719), but lived on as a parameter of this endpoint and rejected packs
            // with a reason that no longer exists. Who may pack is decided by the source alone
            // (PackSlot, F-M682) — the endpoint knows no switch any more.
            if (!ticket.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                return new EndpointAnswer(
                    Provider, false, "a season pack is one .zip — the season slot takes the container, not a single .srt",
                    0, null, _dryRun);
            }
        }

        var language = TvSubtitlesDownloadEndpoint.SiteLanguage(ticket.Language);
        if (language is null)
        {
            return new EndpointAnswer(
                Provider, false, "tvsubtitles.net has no language '" + ticket.Language + "'", 0, null, _dryRun);
        }

        if (string.IsNullOrWhiteSpace(ticket.ShowName) && ticket.TvstShowId is not > 0)
        {
            return new EndpointAnswer(
                Provider, false, "a show name is needed — this source has no id index", 0, null, _dryRun);
        }

        // F-M501: the number from the store leads. If it is in the ticket, the show list is neither
        // fetched nor searched — the resolution has already checked and written it. Only without a
        // number (direct call, older row) is the name searched, and then with the same tight
        // comparison as there (no "contains").
        int? showId = ticket.TvstShowId is > 0 ? ticket.TvstShowId : null;
        if (showId is null)
        {
            var shows = await _client.ShowsAsync(cancellationToken).ConfigureAwait(false);
            showId = TvSubtitlesClient.ResolveShow(shows, ticket.ShowName!);
        }

        if (showId is null)
        {
            return new EndpointAnswer(
                Provider, false, "show not on tvsubtitles.net: " + ticket.ShowName, 0, null, _dryRun);
        }

        TvSubtitlesUpload upload;
        try
        {
            var tmdb = long.TryParse(ticket.TmdbId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t)
                ? t
                : (long?)null;
            if (ticket.SeasonPack)
            {
                // F-M641: season slot (episode=0), zip, pack name in the release field, season row in the
                // comment. `hi` only comes along when the WHOLE pack is HI — the caller builds one
                // package per (language, variant), which is why the ticket describes the pack.
                upload = TvSubtitlesClient.BuildSeasonPack(
                    showId.Value,
                    ticket.Season,
                    language!,
                    ticket.FileName,
                    ticket.Data,
                    ticket.Rip,
                    ticket.Release,
                    tmdb,
                    ticket.ImdbId,
                    hearingImpaired: ticket.HearingImpaired,
                    showTitle: ticket.ShowName,
                    year: ticket.MovieYear);
            }
            else
            {
                upload = TvSubtitlesClient.BuildUpload(
                    showId.Value,
                    ticket.Season,
                    ticket.Episode,
                    language,
                    ticket.FileName,
                    ticket.Data,
                    ticket.Rip,
                    ticket.Release,
                    tmdb,
                    ticket.ImdbId,
                    // F-M572 (operator instruction 17.11.2026: "Then put it into the comments in future"):
                    // the episode title stands in the comment. The site builds the FILE NAME from its own
                    // episode entry — visible on "Mo" S01E05: Jellyfin lists "Tombstone", the site shows
                    // "Episode 5", and the name is not a field we send. The comment is the place where
                    // the right title comes along.
                    commentExtra: null,
                    doubleEpisode: ticket.DoubleEpisode,
                    hearingImpaired: ticket.HearingImpaired,
                    showTitle: ticket.ShowName,
                    episodeTitle: ticket.EpisodeTitle,
                    year: ticket.MovieYear);
            }
        }
        catch (ArgumentException ex)
        {
            return new EndpointAnswer(Provider, false, ex.Message, ticket.Data.Length, null, _dryRun);
        }

        var result = await _client.UploadAsync(upload, _dryRun, cancellationToken).ConfigureAwait(false);
        var ok = !_dryRun && result.Status is >= 200 and < 300;

        // F-M612 (operator decision 18.11.2026: "Do we need the identifier anywhere? If not
        // it can go, we write none or our own"): reading the identifier back is GONE.
        // F-M488 had built it in because the site returns no id on upload; it was read back
        // from the episode page, with a 60 s deadline. Measured on 18.11.2026: **88 attempts, 0
        // readable identifiers, ~15 s waiting each** — with a file of ~24 tracks that is six minutes
        // of runtime for nothing. The number is needed nowhere: it only stands as a mark in the store
        // ("uploaded for tvst"), and without it `MarkOf` writes the own mark
        // `own:tvsubtitles:<Zeit>:<hex>`. The site is never addressed with this number.
        string? id = null;

        // F-M642: a successful pack writes its row — in ITS source, not in SubDL's.
        // The key names the source, which is why the tvst pack cannot overwrite the SubDL pack of the same
        // season. Only what really went out is booked: in a dry run and
        // without a store the row stays away. The episodes come from the zip that was just sent —
        // what the file names do not name is not guessed (F-M466: a row without evidence is
        // worse than none).
        if (ticket.SeasonPack && ok && _registry is not null && !string.IsNullOrWhiteSpace(ticket.ImdbId))
        {
            var episodes = TvSubtitlesClient.EpisodesInZip(ticket.Data);
            var imdb = ticket.ImdbId!;
            _registry.MarkAndFlush(() => _registry.RecordPack(
                imdb,
                ticket.Season,
                ticket.Language,
                ticket.HearingImpaired,
                ticket.Release,
                // F-M612: the site returns no identifier on upload.
                packId: null,
                episodes,
                absorbedIds: null,
                fingerprint: null,
                source: PackEntity.TvSubtitlesSource));

            // F-M681: the TMDb id stands on the pack, not only on the ticket (it was missing on every pack).
            _registry.MarkAndFlush(() => _registry.SetPackTmdbId(
                imdb, ticket.Season, ticket.Language, ticket.HearingImpaired,
                PackEntity.TvSubtitlesSource, ticket.TmdbId));
        }

        return new EndpointAnswer(
            Provider,
            _dryRun || ok,
            _dryRun ? null : (ok ? null : "HTTP " + result.Status),
            result.BodyBytes,
            result.Response,
            !result.Sent,
            id,
            // F-M609: the status travels along — 429/5xx are not a rejection but a missing answer.
            result.Sent ? result.Status : null);
    }
}
