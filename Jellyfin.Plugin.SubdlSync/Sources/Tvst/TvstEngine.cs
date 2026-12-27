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
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Language;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Tvst;

/// <summary>
/// F-M682: the series address of the second source behind the boundary. A thin adapter on
/// <see cref="TvSubtitlesClient"/>.
/// <para>
/// This source knows NO IMDb id: it is searched by name, and that is why ONE
/// search job may make several fetches here — find the series, season, episode page, entries. Exactly that is
/// the reason why the boundary counts jobs and not requests.
/// </para>
/// <para>
/// The engine does NOT build the client itself: it comes from the <see cref="SourceEngineContext"/> (the
/// one already built for the run, otherwise one via the passed HttpClient and the same
/// archive cache). An own client with its own cookie container was exactly the fault at which the
/// season fetch failed.
/// <para>
/// ONE PAGE PER LANGUAGE, because the language sits in the page address
/// (<c>subtitle-28-1-en.html</c>). A search with two languages reads two episode pages on top of the
/// series and season page — measured 27.12.2026 (F-M1188).
/// </para>
/// </summary>
public sealed class TvstEngine : ISourceEngine
{
    /// <summary>The key of this source — the same value the inventory keeps.</summary>
    public const string SourceKey = "tvsubtitles";

    /// <summary>The handle carries its origin: <c>s:</c> + entry id of the site.</summary>
    private const string HandlePrefix = "s:";

    /// <summary>F-M691: the upload switch in this source's own file.</summary>
    public const string FieldUploadEnabled = SourceSwitches.UploadField;

    /// <summary>F-M691: the download switch in this source's own file.</summary>
    public const string FieldDownloadEnabled = SourceSwitches.DownloadField;

    /// <summary>F-M693: the season pack switch in this source's own file.</summary>
    public const string FieldPacksEnabled = SourceSwitches.PacksField;

    /// <summary>F-M693: the report switch in this source's own file.</summary>
    public const string FieldReportEnabled = SourceSwitches.ReportField;

    /// <summary>F-M693: prefer season ZIPs — this site delivers them too (level 1 of the search).</summary>
    public const string FieldPreferSeasonZip = "preferSeasonZip";

    /// <summary>F-M683: the key of the address in this source's own file.</summary>
    public const string FieldBaseUrl = "baseUrl";

    /// <summary>
    /// F-M683: the fields THIS source declares. It is EXACTLY ONE — the address, and its default
    /// is the address the client of this build really uses
    /// (<see cref="TvSubtitlesClient.BaseUrl"/>). The site requires no access: a secret field would
    /// be a claim about the source here that nobody can substantiate.
    /// </summary>
    public static IReadOnlyList<SourceField> Declared { get; } = new SourceField[]
    {
        // F-M693: the four options as a row at the top of the card, each with its own switch.
        // The defaults are the operator's from 15.11.2026 (F-M503): download on, upload off — an
        // upload leaves the machine and is therefore opt-in.
        new(FieldUploadEnabled, "Upload", SourceFieldKind.Switch, Default: "false", Group: SourceField.Badges,
            Help: null),
        new(FieldDownloadEnabled, "Download", SourceFieldKind.Switch, Default: "true", Group: SourceField.Badges,
            Help: null),
        new(FieldPacksEnabled, "Packs", SourceFieldKind.Switch, Default: "true", Group: SourceField.Badges,
            Help: null),
        new(FieldReportEnabled, "Report", SourceFieldKind.Switch, Default: "true", Group: SourceField.Badges,
            Help: "Sends a report for a broken subtitle of this source. Default: on."),

        // F-M693 (operator announcement 22.11.2026: "Season zip toggle also for tvst"): level 1 of the search is
        // the season ZIP — ONE fetch for the whole season instead of one per episode. The switch says whether
        // this path is taken first; off means: only the single-episode path of the episode page.
        // Operator instruction 25.11.2026: "Please also take the gui description for prefer season zips to the
        // tvst window. And change the wording in both to prefer season pack" — same name, same
        // help line as on the SubDL card (F-M745: at most 80 characters).
        new(FieldPreferSeasonZip, "Prefer season pack", SourceFieldKind.Switch, Default: "true",
            Help: "Takes the season pack instead of single episodes."),
        // F-M692: the address is no longer a field — it is fixed in this build's client.
    };

    private readonly TvSubtitlesClient _client;
    private readonly SourceEngineContext _context;

    /// <summary>
    /// F-M686: the search and fetch path of this source — SHE holds it, no longer the flow. The instance
    /// lives as long as the engine, so that its marker (the season ZIP, F-M663) and its counters apply to
    /// the whole run; the flow never sees it.
    /// </summary>
    private readonly Api.Endpoints.TvSubtitlesDownloadEndpoint _weg;

    /// <summary>
    /// Initializes a new instance of the <see cref="TvstEngine"/> class.
    /// </summary>
    /// <param name="client">The run's tvst client, or null — then the engine builds it via the
    /// passed HttpClient.</param>
    /// <param name="context">What the plugin passes (HttpClient, archive cache, logger, clock).</param>
    /// <param name="seasonPacks">Is this source in the pack slot in this run?</param>
    /// <param name="settings">F-M683: the settings from this source's own file.</param>
    public TvstEngine(
        TvSubtitlesClient? client, SourceEngineContext context, bool seasonPacks, SourceSettings? settings = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _client = client ?? new TvSubtitlesClient(context.Http, context.ArchiveCache);
        // F-M944: one line per request of this source — without it the log does not show which
        // page was fetched and whether the season marker took effect.
        _client.Logger = context.Logger;
        _weg = new Api.Endpoints.TvSubtitlesDownloadEndpoint(_client);
        Settings = settings ?? SourceSettings.Empty(SourceKey, Declared);
        // F-M719: the "Packs" switch applies to both directions — if it is off, no
        // season archive is requested when fetching either (the preference stays its own switch).
        PreferSeasonZip = (SourceSwitches.Flag(SourceKey, FieldPacksEnabled) ?? seasonPacks)
            && Settings.Switch(FieldPreferSeasonZip);

        // F-M692: no address comparison any more — the address is not a field.

        Capabilities = Seat with
        {
            // F-M693: report and season pack are switches of THIS source — the file answers first.
            CanReport = SourceSwitches.Flag(SourceKey, FieldReportEnabled) ?? Seat.CanReport,
            CanSeasonPacks = SourceSwitches.Flag(SourceKey, FieldPacksEnabled) ?? seasonPacks,

            // F-M769: the own self-report — status, discarded entries, container errors and the
            // self-resolved series number. The flow asks it instead of knowing the tvst client.
            Diagnostics = new TvstDiagnostics(_client),
        };
    }

    /// <summary>
    /// F-M768: what tvsubtitles.net IS. The SEAT is <c>tvst</c>, shared with the film address —
    /// the media type decides which of the two occupies it (F-M768/F-M509).
    /// </summary>
    public static SourceCapabilities Seat { get; } = new SourceCapabilities
    {
        Key = SourceKey,
        DisplayName = "tvsubtitles.net",
        TabName = "tvst",   // F-M746: label of the tab
        ShortName = "tvst",   // F-M731: the short name of the per-pair row (F-M648)
        Family = "tvst",    // F-M768: one seat, two addresses
        CanUpload = true,
        // F-M696: tvsubtitles.net carries series exclusively.
        ServesSeries = true,
        ServesMovies = false,
        CanReport = true,
        CanHearingImpaired = true,
        CanOfferSeasonPacks = true,

        // F-M687: this site's season slot takes ONE archive — the container form is a
        // property of the source, not a question about its name.
        TakesPrebuiltPack = true,
        CanCreateTitle = true,
        SearchesByImdb = false,
        SearchesByTmdb = false,
        SearchesByName = true,
        SearchesByHash = false,

        // The site names no number; the run keeps the pace. An invented limit would be a
        // claim about the source that nobody has measured.
        Pace = new SourcePace(),

        // F-M502: the bridge from ISO to the site's codes sits in the client — here it is only
        // passed through, so that there is no second table.
        Language = SourceLanguages.Voice(SourceKey),
    };

    /// <summary>
    /// F-M769: the self-report of this source — it reads the client it holds anyway. The
    /// flow sees only the interface.
    /// </summary>
    private sealed class TvstDiagnostics : ISourceDiagnostics
    {
        private readonly TvSubtitlesClient _client;

        public TvstDiagnostics(TvSubtitlesClient client) => _client = client;

        public int LastStatus => _client.LastStatus;

        public int FormatRejected => _client.LastRejectedByFormat;

        public string? ContainerError => _client.LastSeasonPackError;

        public string? ResolvedMediaNumber => _client.LastResolvedShowId?.ToString(CultureInfo.InvariantCulture);

        public string MediaNumberField => "tvst";
    }

    /// <inheritdoc />
    public SourceCapabilities Capabilities { get; }

    /// <inheritdoc />
    public IReadOnlyList<SourceField> Fields => Declared;

    /// <summary>Gets F-M683: the settings this engine has read from its file (defaults where nothing is set).</summary>
    public SourceSettings Settings { get; }

    /// <summary>Gets F-M683: the address from the own file.</summary>
    public string BaseUrl { get; }

    /// <summary>Gets F-M693: prefer season ZIPs (default on).</summary>
    public bool PreferSeasonZip { get; private set; } = true;

    /// <inheritdoc />
    public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!Settings.IsConfigured)
        {
            // F-M683: the own file does not apply — this source is not configured.
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(Settings.Problem));
        }

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "tvsubtitles.net is searched by name — the request carries none"));
        }

        if (request.Season is not { } staffel || staffel < 1 || staffel > TvSubtitlesClient.MaxSeason)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "tvsubtitles.net is addressed per season; the request names none in 1.." +
                TvSubtitlesClient.MaxSeason.ToString(CultureInfo.InvariantCulture)));
        }

        int? folge = request.Episode;
        if (folge is not { } nummer || nummer < 1 || nummer > TvSubtitlesClient.MaxEpisode)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "tvsubtitles.net is addressed per episode; the request names none in 1.." +
                TvSubtitlesClient.MaxEpisode.ToString(CultureInfo.InvariantCulture)));
        }

        // F-M686: ONE job, one fetch per wanted language — and via the path this
        // source already had (season ZIP, episode page, HI; F-M663/F-M664). The order of the languages
        // is the one of the request, and within a language the site's order stays. What the
        // flow receives per language depends on EXACTLY that language: it asks, it groups, and no
        // language fills another one's list.
        // F-M942: the deadline for the season marker comes from the flow (entry interval minus three
        // hours) — the client keeps it, because it is the place where the handle fails.
        _client.SeasonMissTtl = request.SeasonMissTtl;

        var kandidaten = new List<SourceCandidate>();
        foreach (string sprache in request.Languages.Count > 0 ? request.Languages : new[] { string.Empty })
        {
            string code = SourceNeutral.MapLanguages(new[] { sprache }, TvSubtitlesClient.SiteLanguage)
                .FirstOrDefault() ?? string.Empty;
            if (code.Length == 0)
            {
                // If the site does not carry the language, that is a RESULT and not an error — exactly the
                // sentence this source's path already throws.
                return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                    "tvsubtitles.net has no language '" + sprache + "'"));
            }

            IReadOnlyList<Api.Endpoints.SubtitleHit> treffer;
            try
            {
                treffer = await _weg.SearchAsync(
                    new Api.Endpoints.SubtitleQuery(
                        request.Name, null, request.TmdbId, staffel, nummer, code,
                        Year: request.Year ?? 0,
                        PreferSeasonZip: PreferSeasonZip),
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // F-M591: a failure of THIS source is its own row; the flow passes the
                // error type on and asks the others.
                return SourceSearchAnswer.Because(SourceFaultInfo.Transient(ex.Message));
            }

            foreach (Api.Endpoints.SubtitleHit h in treffer)
            {
                // F-M686: the release name with the same fallback as before (Rip), the language in
                // our spelling, the container mark from the id itself.
                string release = h.Release.Length > 0
                    ? h.Release
                    : Api.Endpoints.Provenance.Name(Configuration.SubtitleProvider.TvSubtitles) + " " + h.Rip;

                kandidaten.Add(new SourceCandidate(
                    h.Id,
                    SourceNeutral.CandidateLanguage(h.Language, IsoOf),
                    h.HearingImpaired,
                    release,
                    Api.Endpoints.TvSubtitlesDownloadEndpoint.TryParseSeasonPackId(
                        h.Id, out _, out _, out _, out _))
                {
                    Season = staffel,
                    Episode = nummer,
                    EntryId = h.Id,
                    Address = h.Id,
                    ReportId = h.Id,
                    ContainerFileCount = h.ContainerFileCount, // F-M760: from the read season ZIP
                });
            }
        }

        return new SourceSearchAnswer(kandidaten);
    }

    /// <inheritdoc />
    public async Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Handle))
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("no handle"));
        }

        // F-M686: the handle is the id the search has emitted — an entry of the episode page
        // or a member of the season ZIP. Both go through the SAME path as before; the old
        // spelling with <c>s:</c> is still read, so that a handle from before does not suddenly
        // become unreadable.
        string kennung = request.Handle.StartsWith(HandlePrefix, StringComparison.Ordinal)
            ? request.Handle[HandlePrefix.Length..]
            : request.Handle;

        try
        {
            Api.Endpoints.SubtitlePayload? payload = await _weg.FetchAsync(
                new Api.Endpoints.SubtitleHit(
                    Configuration.SubtitleProvider.TvSubtitles,
                    kennung,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    false),
                ct).ConfigureAwait(false);

            if (payload is null || payload.Content.Length == 0)
            {
                return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("the download delivered nothing"));
            }

            return new SourceFetchAnswer(
                payload.Content,
                payload.FileName,
                kennung,
                SourceNeutral.ContentHash(payload.Content))
            {
                Status = _client.LastStatus,
                // F-M998: if the season ZIP already lay on disk ("written 0.0 h ago"), this
                // handle was no fetch. Without the marker the same season appeared again as a
                // download in the statistics for every episode.
                ServedFromCache = _client.LastSeasonArchiveFromCache,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return SourceFetchAnswer.Because(
                SourceNeutral.FaultForStatus(_client.LastStatus, null, _context.Clock)
                ?? SourceFaultInfo.Transient(ex.Message));
        }
    }

    /// <inheritdoc />
    public async Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        string? sprache = TvSubtitlesClient.SiteLanguage(request.Language);
        if (sprache is null)
        {
            return SourceSendAnswer.Rejected("language unknown to the page: " + request.Language);
        }

        if (request.Bytes.Length == 0)
        {
            return SourceSendAnswer.Rejected("no bytes to send");
        }

        try
        {
            // F-M687: the number the RUN has already resolved leads (F-M501) — the send does
            // not search a second time. Only without a number (direct call, older row) is the name
            // searched, and then with the same narrow comparison as there.
            int? showId = int.TryParse(
                request.Target.MediaId,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int vorhandene)
                && vorhandene > 0
                ? vorhandene
                : null;

            // F-M734: if "create the title" stands in the request, that is the site's series question — list,
            // create, look up. The flow writes the id into the inventory; here it is used
            // and reported back.
            SourceTitleAnswer titel = SourceTitleAnswer.NotAsked;
            if (request.EnsureTitle)
            {
                if (showId is not null)
                {
                    titel = new SourceTitleAnswer(
                        SourceTitleState.Ready, showId.Value.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    titel = await new Api.Endpoints.TvstShowLookup(_client, _context.Logger)
                        .FindOrCreateAsync(
                            request.Target.Title,
                            request.Target.Year,
                            request.Target.Season,
                            request.Target.MediaId ?? request.ReleaseName,
                            request.DryRun,
                            ct)
                        .ConfigureAwait(false);

                    showId = int.TryParse(titel.TitleId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int neu)
                             && neu > 0
                        ? neu
                        : null;

                    if (!titel.Resolved)
                    {
                        return SourceSendAnswer
                            .Rejected(titel.Reason ?? "the show is not on the page: " + request.Target.Title)
                            with { Title = titel };
                    }
                }
            }
            else if (showId is null)
            {
                showId = await ResolveShowAsync(request.Target.Title, request.Target.Year, ct).ConfigureAwait(false);
                if (showId is null)
                {
                    return SourceSendAnswer
                        .Rejected("the show is not on the page: " + request.Target.Title)
                        with { Title = titel };
                }
            }

            long? tmdb = long.TryParse(request.Target.TmdbId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long zahl)
                ? zahl
                : null;

            TvSubtitlesUpload payload = request.AsPack
                ? TvSubtitlesClient.BuildSeasonPack(
                    showId.Value,
                    request.Target.Season ?? 0,
                    sprache,
                    request.FileName,
                    request.Bytes,
                    rip: request.Quality,
                    release: request.ReleaseName,
                    tmdbId: tmdb,
                    imdbId: request.Target.ImdbId,
                    hearingImpaired: request.HearingImpaired,
                    showTitle: request.Target.Title,
                    year: request.Target.Year ?? 0)
                : TvSubtitlesClient.BuildUpload(
                    showId.Value,
                    request.Target.Season ?? 0,
                    request.Target.Episode ?? 0,
                    sprache,
                    request.FileName,
                    request.Bytes,
                    rip: request.Quality,
                    release: request.ReleaseName,
                    tmdbId: tmdb,
                    imdbId: request.Target.ImdbId,

                    // The comment is the PLUGIN'S TEXT; the site's id line is built by the
                    // client, because the form expects it in that shape.
                    commentExtra: request.Comment,
                    hearingImpaired: request.HearingImpaired,
                    showTitle: request.Target.Title,

                    // F-M572: the episode title stands in the comment — the file name is built by the site from
                    // its own episode entry, that is not a field we send.
                    episodeTitle: request.EpisodeTitle,
                    year: request.Target.Year ?? 0);

            TvSubtitlesUploadResult ergebnis = await _client
                .UploadAsync(payload, dryRun: false, ct)
                .ConfigureAwait(false);

            return Verdict(ergebnis) with { Title = titel };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ArgumentException ex)
        {
            // The site rejects the payload itself (season, episode, extension, ids) — that is a
            // rejection, not a network error. "season must be 1..22" arrives exactly here.
            return SourceSendAnswer.Rejected(ex.Message);
        }
        catch (Exception ex)
        {
            return SourceSendAnswer.Failed(ex.Message);
        }
    }

    /// <inheritdoc />
    public async Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.RemoteId))
        {
            return SourceReportAnswer.Failed("no remote id");
        }

        try
        {
            ScribeReportResult ergebnis = await _client
                .ReportBadAsync(request.RemoteId, request.Text, ct)
                .ConfigureAwait(false);

            // F-M878: the reason comes from the attempt itself.
            return ergebnis.Outcome switch
            {
                ScribeReportOutcome.Accepted => SourceReportAnswer.Accepted(),
                ScribeReportOutcome.Busy => SourceReportAnswer.Busy(null, ergebnis.Detail ?? "HTTP 429"),
                _ => SourceReportAnswer.Failed(ergebnis.Detail ?? "the page did not confirm the report"),
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return SourceReportAnswer.Failed(ex.Message);
        }
    }

    /// <summary>
    /// F-M1142: the series for a name — first from the remembered number (one fact per series, not
    /// per file), only otherwise from the site. Measured 23.12.2026: this site's show list took 9 to
    /// 44 s, and a run over 55 episodes of one series paid it again for every episode because the
    /// stored number hangs on the media hash.
    /// </summary>
    /// <param name="name">The name, as it is written.</param>
    /// <param name="jahr">The year, when the request knows one.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The site's series number, or null.</returns>
    private async Task<int?> ResolveShowAsync(string? name, int? jahr, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        if (SiteNumberCache.TryGet("tvst", name, jahr, out int gemerkt))
        {
            return gemerkt;
        }

        // F-M1146: a fresh "asked and found nothing" is respected — the site is not asked again on the
        // next episode of a series it does not know.
        if (SiteNumberCache.IsKnownMissing("tvst", name, jahr))
        {
            return null;
        }

        int? nummer = await ResolveShowFromSiteAsync(name, jahr, ct).ConfigureAwait(false);
        SiteNumberCache.Put("tvst", name, jahr, nummer);
        return nummer;
    }

    /// <summary>
    /// F-M480: the series for a name — first via the series list, then via the site search; the
    /// comparison is the same narrow one both times (case and whitespace do not count).
    /// </summary>
    /// <param name="name">The name, as it is written.</param>
    /// <param name="jahr">The year, when the request knows one.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The site's series number, or null.</returns>
    private async Task<int?> ResolveShowFromSiteAsync(string? name, int? jahr, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var liste = await _client.ShowsAsync(ct).ConfigureAwait(false);
        var genau = TvSubtitlesClient.ResolveShow(liste, name);

        // F-M892: the series list carries NO year — "Trinity" from 2009 and "Trinity" from 2026 look
        // the same there. Only the site search adds the period; only it can say whether the
        // namesake carries our year at all. If it does not, there is NO upload: that
        // would be a foreign series (measured 03.12.2026: "Trinity Blood" was given the year 2026 this way).
        // F-M1151 (Betreiber 23.12.2026: "Ok"): the years table answers the common case without any
        // search. Measured: one fetch of tvshows.html (12,1 s, 2.825 series with years) instead of a
        // 5–10 s search per series. Only the CLEAR case is taken here — the series stands in the list
        // and its first air year IS our year. Everything else (a namesake, a year inside a range, a
        // series the table does not carry) keeps the old way below, because that is where the refusal
        // rule of F-M892 lives.
        if (jahr is int unserJahr && genau is int ausListe)
        {
            try
            {
                var jahre = await _client.ShowYearsAsync(ct).ConfigureAwait(false);
                if (jahre.TryGetValue(ausListe, out ShowYears? eintrag) && eintrag.First == unserJahr)
                {
                    return ausListe;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _context.Logger?.LogDebug("tvst: die Jahresliste antwortet nicht: {Msg} (F-M1151)", ex.Message);
            }
        }

        if (jahr is int unser)
        {
            var mitJahr = await _client.SearchShowsWithYearsAsync(name, ct).ConfigureAwait(false);
            var (nummer, grund) = TvSubtitlesClient.ResolveShowForYear(mitJahr, name, unser);
            if (grund is not null)
            {
                _context.Logger?.LogWarning(
                    "tvst: refusing the show for \"{Name}\": {Reason} (F-M892)", name, grund);
                return null;
            }

            if (nummer is not null)
            {
                return nummer;
            }
        }

        if (genau is not null)
        {
            return genau;
        }

        // F-M480: the site search is soft — its result goes through the same narrow comparison.
        var gesucht = await _client.SearchShowsAsync(name, ct).ConfigureAwait(false);
        return TvSubtitlesClient.ResolveShow(gesucht, name);
    }

    /// <summary>F-M482/F-M502: the ISO code for a site code, when the table knows it.</summary>
    /// <param name="siteCode">The site's code.</param>
    /// <returns>The ISO-639-2/B code, or null.</returns>
    private static string? IsoOf(string? siteCode)
        => !string.IsNullOrWhiteSpace(siteCode) && TvSubtitlesClient.Languages.TryGetValue(siteCode, out var sprache)
            ? sprache.Iso3
            : null;

    /// <summary>
    /// F-M685: the site's verdict in the ONE outcome of the boundary. Measured on the site's
    /// real behaviour: a page containing "thank" means accepted, "Your request could not be served … cookies
    /// disabled" and "season must be 1..22" mean rejected (in the site's wording), a 429 means
    /// busy, a login error (401/403) or a server error means failed.
    /// </summary>
    /// <param name="ergebnis">The site's response.</param>
    /// <returns>The boundary's response.</returns>
    private static SourceSendAnswer Verdict(TvSubtitlesUploadResult ergebnis)
        => Translate(ergebnis);

    /// <summary>
    /// F-M685: the translation itself — as a pure function, so that it can be checked without a network.
    /// </summary>
    /// <param name="ergebnis">The site's response.</param>
    /// <returns>The boundary's response.</returns>
    public static SourceSendAnswer Translate(TvSubtitlesUploadResult ergebnis)
    {
        ArgumentNullException.ThrowIfNull(ergebnis);

        if (!ergebnis.Sent)
        {
            // Nothing went out: there is no response from the site, hence no outcome either.
            return SourceSendAnswer.Failed("nothing was sent");
        }

        if (ergebnis.Status is 429)
        {
            // The site names no waiting time — then none stands on the outcome (F-M685).
            return SourceSendAnswer.Busy(null, "HTTP 429");
        }

        if (ergebnis.Status is 401 or 403)
        {
            return SourceSendAnswer.Failed("HTTP " + ergebnis.Status?.ToString(CultureInfo.InvariantCulture));
        }

        if (ergebnis.Status is null or 0 or >= 500)
        {
            return SourceSendAnswer.Failed("HTTP " + (ergebnis.Status?.ToString(CultureInfo.InvariantCulture) ?? "0"));
        }

        if (Refusal(ergebnis.Response) is { } absage)
        {
            return SourceSendAnswer.Rejected(absage);
        }

        if (ergebnis.Status is >= 200 and < 300)
        {
            return SourceSendAnswer.Accepted();
        }

        return SourceSendAnswer.Rejected(Text(ergebnis.Response, ergebnis.Status));
    }

    /// <summary>
    /// F-M685: the sentences with which the site REJECTS an upload — measured resp. evidenced. If one
    /// of them is in the response, it is a rejection and not a network error; the sentence is the reason.
    /// </summary>
    private static readonly string[] Refusals =
    {
        "could not be served",
        "cookies disabled",
        "season must be 1..22",
        "not accepted",
        "refused",
        "denied",
    };

    /// <summary>The site's rejection sentence, when one is in the response.</summary>
    /// <param name="response">The text of the response.</param>
    /// <returns>The site's sentence, or null.</returns>
    private static string? Refusal(string? response)
    {
        if (string.IsNullOrWhiteSpace(response))
        {
            return null;
        }

        foreach (string satz in Refusals)
        {
            if (response.Contains(satz, StringComparison.OrdinalIgnoreCase))
            {
                return response.Trim();
            }
        }

        return null;
    }

    /// <summary>The reason of a rejection: the site's text, otherwise the status.</summary>
    /// <param name="response">The text of the response.</param>
    /// <param name="status">The HTTP status.</param>
    /// <returns>The reason.</returns>
    private static string Text(string? response, int? status)
        => string.IsNullOrWhiteSpace(response)
            ? "HTTP " + status?.ToString(CultureInfo.InvariantCulture)
            : response.Trim();
}
