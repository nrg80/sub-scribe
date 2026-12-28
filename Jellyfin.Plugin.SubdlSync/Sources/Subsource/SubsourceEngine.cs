// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it under
// the terms of the GNU General Public License as published by the Free Software
// Foundation, either version 3 of the License, or (at your option) any later
// version.
//
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Subsource;

/// The fifth source behind the boundary: subsource.net via <c>api.subsource.net</c>. The same four
/// jobs as the other engines, the same boundary, no own HttpClient (it comes from the
/// <see cref="SourceEngineContext"/>).
/// <see cref="SourceEngineContext"/>).
/// <para>
/// WHAT THIS SOURCE DOES DIFFERENTLY. It carries films AND series, it is found via an IMDb id or
/// a name, and it carries SEASON CONTAINERS: an entry whose release name names a season
/// and no episode is a container over the whole season (measured: <c>Dark.S01</c> with ten
/// files in the ZIP). It has NO report route and NO upload route — the interface knows no
/// such route (measured on 30.11.2026), so for US the source is pure downloading.
/// <b>Careful, a subtle difference:</b> the WEBSITE does know uploading (<c>subsource.net/upload</c>,
/// "Upload subtitles for movies and TV shows"), only the API does not. What a human can do in the browser
/// this plugin still cannot do there — hence <c>CanUpload = false</c>. Whoever reads the card
/// should not believe the site accepts nothing at all.
/// </para>
/// <para>
/// WHY THERE IS NO EPISODE PARAMETER AND WHAT FOLLOWS FROM IT. The interface does NOT filter by
/// episode (<c>episode=1</c> and <c>episode=6</c> deliver the same rows). The episode is only in the
/// release name of the entry (<c>06 In der Hoehle des Loewen</c>, <c>Dark.S01E04…</c>). The mapping
/// therefore happens HERE, in the search, and the handle carries the result: <c>s:&lt;id&gt;:&lt;folge&gt;</c>
/// for a single episode, <c>p:&lt;id&gt;:&lt;folge&gt;</c> for a container from which the episode
/// is chosen only when unpacking. The flow sees none of this — for it the handle is
/// opaque.
/// </para>
/// <para>
/// WHAT THE FETCH DOES NOT PROVIDE. <see cref="SourceFetchRequest"/> arrives on the main route WITHOUT an
/// episode (the flow only fills season and language). That is why the wanted episode sits in the handle
/// and not in the request; if it is missing in both, NOTHING is chosen from a container instead of
/// taking the first file (F-M215).
/// <para>
/// ONE REQUEST CARRIES THE WHOLE LANGUAGE LIST (F-M1188/F-M1189). The site takes a comma list:
/// <c>language=german</c> answered 7 rows, <c>english</c> 20, <c>german,english</c> 20 with both
/// languages inside (measured 27.12.2026). Each row names its own language and the engine sorts the
/// answer by that; the per-language check of the candidates stays unchanged (F-M908).
/// </para>
/// </summary>
public sealed class SubsourceEngine : ISourceEngine
{
    /// <summary>The key of this source — the same value the inventory keeps.</summary>
    public const string SourceKey = "subsource";

    /// <summary>The handle of a SINGLE episode: <c>s:</c> + id + <c>:</c> + episode.</summary>
    private const string SinglePrefix = "s:";

    /// <summary>The handle of a CONTAINER: <c>p:</c> + id + <c>:</c> + wanted episode.</summary>
    private const string PackPrefix = "p:";

    /// <summary>F-M683: the key of the access in this source's own file.</summary>
    public const string FieldApiKey = "apiKey";

    /// <summary>F-M691: the download switch in this source's own file.</summary>
    public const string FieldDownloadEnabled = SourceSwitches.DownloadField;

    /// <summary>F-M831: the season pack switch — the same spelling as with the other sources.</summary>
    public const string FieldPacksEnabled = SourceSwitches.PacksField;

    /// <summary>F-M831: the preference for the container when both forms are present.</summary>
    public const string FieldPreferSeasonZip = "preferSeasonZip";

    /// <summary>
    /// How many pages per language and title are read at most (20 entries per page). The
    /// limit is a cost question, not a statement about the source: a season with 948 entries
    /// (Breaking Bad S5, measured) would have 48 pages, and for a single episode nobody needs the last one.
    /// </summary>
    private const int MaxPagesPerTitle = 10;

    /// <summary>Entries per page — the interface's default.</summary>
    private const int PageSize = 20;

    /// <summary>Episode in the release name: <c>S01E04</c>, <c>S1.E4</c>, <c>s01e04</c>.</summary>
    private static readonly Regex EpisodePattern = new(
        @"(?<![A-Za-z0-9])s(?<s>\d{1,2})[ ._-]?e(?<e>\d{1,3})(?!\d)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Episode in the release name: <c>1x04</c>.</summary>
    private static readonly Regex CrossPattern = new(
        @"(?<!\d)(?<s>\d{1,2})x(?<e>\d{1,3})(?!\d)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Season in the release name: <c>S01</c> (without a following <c>E</c>), <c>Staffel 1</c>, <c>Season 1</c>.
    /// </summary>
    private static readonly Regex SeasonPattern = new(
        @"(?<![A-Za-z0-9])(?:s(?<s>\d{1,2})(?![0-9])|(?:staffel|season|seizo?en)[ ._-]?(?<t>\d{1,2}))(?!\d)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Episode at the START of a release name, two digits with a leading zero: <c>06 In der Hoehle des
    /// Loewen</c> (measured). A year or a resolution (<c>1080p</c>) drops out, because after the
    /// number there must be a separator or the end.
    /// </summary>
    private static readonly Regex LeadingEpisodePattern = new(
        @"^(?<e>\d{2})(?:[ ._-]|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The extensions that count as subtitles — the first one is the one that counts.</summary>
    private static readonly string[] SubtitleExtensions = { ".srt", ".ass", ".ssa", ".vtt", ".sub" };

    /// <summary>
    /// The fields THIS source declares. It declares ONLY the download: there is no upload route
    /// (the interface knows no upload route), and a switch for something that does not
    /// exist would be a question without an addressee (the same decision as with the film address per
    /// F-M508).
    /// </summary>
    public static IReadOnlyList<SourceField> Declared { get; } = new SourceField[]
    {
        new(FieldDownloadEnabled, "Download", SourceFieldKind.Switch, Default: "true",
            Group: SourceField.Badges, Help: null),
        new(FieldApiKey, "API key", SourceFieldKind.Secret, Default: string.Empty, Required: true,
            // F-M833 (operator announcement 30.11.2026: "enter the api key, and the wording as with the subdl free key
            // after registration at subsource.com, linked with subsource"): the same sentence and the same
            // link as on the SubDL card, only with this site's address.
            Help: "Free API key after registration at subsource.net.",
            HelpUrl: "https://subsource.net", HelpLink: "subsource.net"),
        // F-M831: the site carries season containers (measured: The.Rookie.S01.1080p…-NTb, id 2575332,
        // 20 episodes in one ZIP). The first switch says whether they are offered at all, the
        // second whether the container is preferred over single episodes — the same two switches, the same
        // keys and the same labelling as with SubDL and tvsubtitles.
        new(FieldPacksEnabled, "Packs", SourceFieldKind.Switch, Default: "true", Group: SourceField.Badges,
            Help: null),
        // F-M901 (operator finding 04.12.2026: "Why does ss actually have no prefer season pack switch
        // with function text description like subdl?"): the switch WAS declared — but with a condition
        // in the language of the secret fields (`VisibleWhen(packsEnabled, "set")`). A switch answers
        // "true"/"false", never "set"; the condition was therefore never met and the line stayed
        // invisible forever. Now without a condition — exactly as with SubDL.com and tvsubtitles.net.
        new(FieldPreferSeasonZip, "Prefer season pack", SourceFieldKind.Switch, Default: "true",
            Help: "Takes the season pack instead of single episodes."),
    };

    private readonly SourceEngineContext _context;

    private readonly Api.ArchiveDiskCache? _ablage;
    private readonly SubsourceClient _client;


    /// <summary>
    /// Initializes a new instance of the <see cref="SubsourceEngine"/> class.
    /// </summary>
    /// <param name="context">What the plugin passes (HttpClient, logger, clock, data folder).</param>
    /// <param name="settings">F-M683: the settings from this source's own file.</param>
    /// <param name="client">The client, if the run already has one — otherwise the engine builds it via
    /// the passed HttpClient.</param>
    public SubsourceEngine(SourceEngineContext context, SourceSettings? settings = null, SubsourceClient? client = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        Settings = settings ?? SourceSettings.Empty(SourceKey, Declared);

        // F-M845 (operator announcement 30.11.2026: "And subsource too has packs that should be cached"):
        // the shared archive store. A container's ZIP is fetched ONCE and stored; every
        // further episode of the same container comes from the store without costing a second fetch.
        _ablage = context.ArchiveCache;
        _client = client ?? new SubsourceClient(context.Http, context.Clock, context.Logger);
        _client.ApiKey = Settings.Secret(FieldApiKey);

        // F-M831: the preference for the container. If "Season packs" is off, no archive is offered
        // when fetching either (as F-M719 with SubDL); the preference is additionally its own switch.
        // The own file is read — the key comes from the registry, not from a list.
        PreferSeasonZip = (SourceSwitches.Flag(SourceKey, FieldPacksEnabled)
                ?? Settings.Switch(FieldPacksEnabled))
            && Settings.Switch(FieldPreferSeasonZip);

        // F-M814: the same debug channel as with the other sources — two lines per request, level
        // Debug. If the channel is missing (status query, test harness), the subscription costs no line.
        if (context.Trace is not null)
        {
            _client.DebugTrace += context.Trace;
        }

        // F-M866: the own self-report — the status of the last search response. Without it the
        // run reported "no answer" for every empty response and presented "0 hits" as a fault.
        Capabilities = Seat with { Diagnostics = new SubsourceDiagnostics(_client) };
    }

    /// <summary>
    /// F-M866: the self-report of this source. It reads the client it holds anyway; the run
    /// sees only the interface. What the source does not carry stays empty (0 or null).
    /// </summary>
    private sealed class SubsourceDiagnostics : ISourceDiagnostics
    {
        private readonly SubsourceClient _client;

        public SubsourceDiagnostics(SubsourceClient client) => _client = client;

        public int LastStatus => _client.LastStatus;

        public int FormatRejected => 0;

        public string? ContainerError => null;

        public string? ResolvedMediaNumber => null;

        public string MediaNumberField => SourceKey;
    }

    /// <summary>
    /// F-M768: what subsource.net IS — a separate seat (no family), for films AND series, without
    /// account, without follow-up, without report route.
    /// <para>
    /// <see cref="SourceCapabilities.CanOfferSeasonPacks"/> is true: the site carries season containers,
    /// and the fetch pulls the wanted episode out of the ZIP. <see cref="SourceCapabilities.CanSeasonPacks"/>
    /// stays FALSE, and that is no contradiction but the meaning of the field: it is the
    /// UPLOAD slot of a run. Entering a source without an upload route there would mean that every
    /// season pair waits for a pack of this source that it can never deliver — and F-M654 ("already
    /// packed" applies only when EVERY source of the slot has its own pack) would never be met again
    /// for all remaining sources.
    /// </para>
    /// The FETCH belongs to this engine (<see cref="FetchAsync"/>) like it does for every other
    /// source: since F-M1125 there is no "the flow fetches it itself" capability any more — every
    /// source fetches its own bytes and uses the run's shared archive cache.
    /// </summary>
    public static SourceCapabilities Seat { get; } = new SourceCapabilities
    {
        Key = SourceKey,
        DisplayName = "subsource.net",
        TabName = "subsource",   // operator announcement 30.11.2026: in the tab without .net — the card carries subsource.net
        ShortName = "subsource",

        // No upload route via the INTERFACE — it carries no upload route (measured 30.11.2026).
        // The website can do it (subsource.net/upload); the plugin has no way in there.
        CanUpload = false,
        CanPostprocess = false,
        CanReport = false,

        // hearingImpaired is a field of EVERY entry (measured) — the source separates the versions.
        CanHearingImpaired = true,

        // F-M996: the source carries both kinds in its response; until now the engine discarded the unwanted
        // one itself. If it asks without the flag (which the wrapper does on a sweep), it yields both —
        // then the store may carry one row for both and the flow sifts when reading.
        SearchSweepsBothHiSides = true,

        // F-M997: the season page carries ONE number per season; the episode is only selected
        // when reading (the engine sifts itself on `Episode is > 0` — here it stays out).
        SearchTakesSeasonAlone = true,

        // No conversion: the fetch accepts no frame rate.
        CanConvertFramerate = false,

        // Container: yes as an offer, no in the upload slot (see above).
        CanOfferSeasonPacks = true,
        CanSeasonPacks = false,
        TakesPrebuiltPack = false,

        // Titles are searched, not created — the interface knows no create route.
        CanCreateTitle = false,

        // F-M835 (operator announcement 30.11.2026): the headers of EVERY response name the pools
        // (x-ratelimit-remaining-hour/-day, measured 1798/1800 and 6730/7200) — so the source carries
        // a readable quota, and the run asks it about that. If hour or day stands at 0, the
        // source pauses for the rest of the run; only the minute window is waited out.
        CanQuota = true,

        ServesSeries = true,
        ServesMovies = true,

        SendsMediaHash = false,

        // F-M769: no legacy client of this build — the source hangs on the general engine endpoint.
        UsesEngineEndpoint = true,

        // Measured: searchType=imdb (tt0903747 → six entries) and searchType=text (Dark → three
        // seasons). The interface names no TMDb or hash route.
        SearchesByImdb = true,
        SearchesByTmdb = false,
        SearchesByName = true,
        SearchesByHash = false,

        // The source names no pacing limit for requests; its windows are in every response and
        // are waited out by the special lock (F-M830). No number is invented here.
        Pace = new SourcePace(),

        Language = SourceLanguages.Voice(SourceKey),
    };

    /// <inheritdoc />
    public SourceCapabilities Capabilities { get; }

    /// <inheritdoc />
    public IReadOnlyList<SourceField> Fields => Declared;

    /// <summary>Gets F-M683: the settings this engine has read from its file.</summary>
    public SourceSettings Settings { get; }

    /// <summary>
    /// Gets a value indicating whether F-M831: season containers are offered AND preferred
    /// over single episodes. If either switch is off, the search returns no containers — the
    /// question "container or episode" is thus answered by the source itself, not by the flow.
    /// </summary>
    public bool PreferSeasonZip { get; private set; } = true;

    /// <summary>Gets the client of this source — for checks and the self-report.</summary>
    public SubsourceClient Client => _client;

    /// <inheritdoc />
    public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!Settings.IsConfigured)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(Settings.Problem));
        }

        if (_client.ApiKey.Length == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "subsource.net needs an API key — the source carries none"));
        }

        // The languages of the request in the site's spelling. If it does not carry one, it drops out —
        // that is a result and not an error (as with the other engines).
        IReadOnlyList<string> sprachen = SourceNeutral.MapLanguages(request.Languages, SubsourceLanguages.ToSite);
        if (request.Languages.Count > 0 && sprachen.Count == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "subsource.net knows none of the requested languages"));
        }

        IReadOnlyList<int> titel = await ResolveAsync(request, ct).ConfigureAwait(false);
        if (titel.Count == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "subsource.net knows no entry for this title"));
        }

        var kandidaten = new List<SourceCandidate>();
        var gesehen = new HashSet<int>();

        // F-M1189 (Betreiber 27.12.2026: "Und subsource unterstuetzt keine liste?"): die Quelle nimmt
        // eine kommagetrennte Sprachliste. Gemessen an der echten API (/subtitles?movieId=26604):
        // language=german -> 7 Zeilen, english -> 50, german,english -> 50 Zeilen mit BEIDEN Sprachen in
        // der Antwort. Vorher fragte der Motor je Sprache einmal, obwohl eine Anfrage beides liefert.
        // Jede Zeile traegt ihre Sprache selbst, die Pruefung unten siebt sie weiter je Zielsprache.
        var fragen = sprachen.Count > 0
            ? new List<string?> { string.Join(",", sprachen) }
            : new List<string?> { null };

        foreach (int movieId in titel)
        {
            foreach (string? sprache in fragen)
            {
                Sammlung sammlung = await SammleAsync(movieId, sprache, request, ct).ConfigureAwait(false);
                if (sammlung.Fault is { } fehler)
                {
                    if (fehler.Kind is SourceFault.AuthFailed or SourceFault.RateLimited)
                    {
                        // Login or throttle: the next page fails the same way.
                        return SourceSearchAnswer.Because(fehler);
                    }

                    continue;
                }

                foreach (SubsourceEntry eintrag in sammlung.Entries)
                {
                    if (!gesehen.Add(eintrag.SubtitleId))
                    {
                        continue;
                    }

                    SourceCandidate? kandidat = Kandidat(eintrag, sprache, request);
                    if (kandidat is not null)
                    {
                        kandidaten.Add(kandidat);
                    }
                }

                if (request.EarlyStop > 0 && kandidaten.Count >= request.EarlyStop)
                {
                    break;
                }
            }

            if (request.EarlyStop > 0 && kandidaten.Count >= request.EarlyStop)
            {
                break;
            }
        }

        return new SourceSearchAnswer(kandidaten);
    }

    /// <summary>
    /// Resolves the title to the number(s) under which the site carries it. For a series that is
    /// ONE number PER SEASON — the entry is chosen whose <c>season</c> matches the requested one
    /// (measured: Dark S1 = 29047, S2 = 29171, all with the same IMDb id).
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The numbers; empty when the site does not know the title.</returns>
    private async Task<IReadOnlyList<int>> ResolveAsync(SourceSearchRequest request, CancellationToken ct)
    {
        // F-M686: the number the medium already has at this source leads — then there is no
        // search. For this source the inventory carries none today (there is no column for it).
        if (int.TryParse(request.MediaNumber, NumberStyles.Integer, CultureInfo.InvariantCulture, out int bekannt)
            && bekannt > 0)
        {
            return new[] { bekannt };
        }

        SubsourceLookup antwort = await _client
            .SearchTitlesAsync(request.ImdbId, request.OriginalName.Length > 0 ? request.OriginalName : request.Name, ct)
            .ConfigureAwait(false);

        if (!antwort.Ok)
        {
            _context.Trace?.Invoke(
                "subsource.net: title search failed — " + (antwort.Reason ?? "HTTP "
                    + antwort.Status.ToString(CultureInfo.InvariantCulture)));
            return Array.Empty<int>();
        }

        string art = request.IsSeries ? "tvseries" : "movie";
        IEnumerable<SubsourceTitle> passend = antwort.Titles
            .Where(t => string.Equals(t.Type, art, StringComparison.OrdinalIgnoreCase));

        if (request.IsSeries && request.Season is > 0)
        {
            passend = passend.Where(t => t.Season == request.Season);
        }

        // The id of the title beats everything else: it is the only statement that does not guess.
        var liste = passend.ToList();
        if (!string.IsNullOrWhiteSpace(request.ImdbId))
        {
            var mitKennung = liste
                .Where(t => string.Equals(t.ImdbId, request.ImdbId.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (mitKennung.Count > 0)
            {
                liste = mitKennung;
            }
        }

        if (liste.Count == 0)
        {
            return Array.Empty<int>();
        }

        // For a series without a season specification the first entry remains; it is the one the site
        // carries for the series. No season is guessed.
        return request.IsSeries && request.Season is not > 0
            ? new[] { liste[0].MovieId }
            : liste.Select(t => t.MovieId).Distinct().ToList();
    }

    /// <summary>
    /// Reads the entries of ONE title (for a series: of one season) for ONE language. If the
    /// language filter returns NOTHING, the page is read ONCE without a filter and the language is
    /// checked on the entry — a name the panel does not know thus costs no candidates.
    /// </summary>
    /// <param name="movieId">The number of the title at the site.</param>
    /// <param name="sprache">The name of the language at the site, or null.</param>
    /// <param name="request">The request (for the search width).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The entries and, if it went wrong, the reason.</returns>
    private async Task<Sammlung> SammleAsync(
        int movieId, string? sprache, SourceSearchRequest request, CancellationToken ct)
    {
        Sammlung erste = await SeitenAsync(movieId, sprache, request.EarlyStop, ct).ConfigureAwait(false);
        if (erste.Fault is not null || sprache is null || erste.Entries.Count > 0)
        {
            return erste;
        }

        if (_context.Trace is not null)
        {
            _context.Trace.Invoke(
                "subsource.net: language '" + sprache + "' returned nothing — retrying without the filter");
        }

        return await SeitenAsync(movieId, null, request.EarlyStop, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Pages through the entries of a title — at most <see cref="MaxPagesPerTitle"/> pages.
    /// </summary>
    /// <param name="movieId">The number of the title at the site.</param>
    /// <param name="sprache">The name of the language at the site, or null.</param>
    /// <param name="earlyStop">The search width (0 = all pages up to the limit).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The entries and, if it went wrong, the reason.</returns>
    private async Task<Sammlung> SeitenAsync(
        int movieId, string? sprache, int earlyStop, CancellationToken ct)
    {
        var eintraege = new List<SubsourceEntry>();
        int seiten = 1;

        for (int seite = 1; seite <= Math.Min(seiten, MaxPagesPerTitle); seite++)
        {
            SubsourcePage antwort = await _client
                .SubtitlesAsync(movieId, sprache, seite, PageSize, ct)
                .ConfigureAwait(false);

            if (!antwort.Ok)
            {
                SourceFaultInfo grund = Fault(antwort.Status, antwort.Reason);
                if (eintraege.Count > 0 && grund.Kind is not (SourceFault.AuthFailed or SourceFault.RateLimited))
                {
                    // What is already there stays: an aborted second page is no reason to throw away the
                    // first one.
                    break;
                }

                return new Sammlung(eintraege, grund);
            }

            eintraege.AddRange(antwort.Entries);
            seiten = antwort.Pages > 0 ? antwort.Pages : 1;

            if (earlyStop > 0 && eintraege.Count >= earlyStop)
            {
                break;
            }
        }

        return new Sammlung(eintraege, null);
    }

    /// <summary>
    /// Turns ONE entry into a candidate — or null when it does not match the question. Here
    /// are the three checks the site itself does NOT make: the language (the filter is
    /// unreliable), the episode (there is no episode parameter) and the version (HI or normal).
    /// </summary>
    /// <param name="eintrag">The site's entry.</param>
    /// <param name="sprache">The requested language at the site, or null.</param>
    /// <param name="request">The request.</param>
    /// <returns>The candidate, or null.</returns>
    private SourceCandidate? Kandidat(SubsourceEntry eintrag, string? sprache, SourceSearchRequest request)
    {
        string iso = SourceNeutral.CandidateLanguage(eintrag.Language, SubsourceLanguages.FromSite);

        if (request.Languages.Count > 0)
        {
            var gewuenscht = request.Languages
                .Select(SourceNeutral.IsoLanguage)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!gewuenscht.Contains(iso))
            {
                return null;
            }
        }

        if (request.HearingImpaired is { } variante && eintrag.HearingImpaired != variante)
        {
            return null;
        }

        string release = eintrag.ReleaseInfo.FirstOrDefault(r => r.Length > 0)
            ?? "subsource " + eintrag.SubtitleId.ToString(CultureInfo.InvariantCulture);

        int staffel = 0;
        int folge = 0;
        bool behaelter = false;

        if (request.IsSeries)
        {
            (staffel, folge, behaelter) = Deuten(eintrag.ReleaseInfo);

            // A season that is a DIFFERENT one than the requested one does not belong here.
            if (staffel > 0 && request.Season is > 0 && staffel != request.Season)
            {
                return null;
            }

            // Without an episode in the name the entry is useless for a specific episode —
            // unless it is a container from which the episode is chosen when unpacking (F-M215).
            if (request.Episode is > 0 && folge != request.Episode && !behaelter)
            {
                return null;
            }

            // F-M831: a container only counts when the operator wants it. If "Season packs" or
            // "Prefer season pack" is off, it stays in the site's list — but it is not offered.
            if (behaelter && !PreferSeasonZip)
            {
                return null;
            }
        }

        int griffFolge = request.Episode ?? folge;
        string griff = (behaelter ? PackPrefix : SinglePrefix)
            + eintrag.SubtitleId.ToString(CultureInfo.InvariantCulture)
            + ":"
            + griffFolge.ToString(CultureInfo.InvariantCulture);

        // The container names ITS season; it does not name the episode (it covers many).
        return new SourceCandidate(griff, iso, eintrag.HearingImpaired, release, behaelter)
        {
            Season = staffel > 0 ? staffel : request.Season ?? 0,
            Episode = behaelter ? 0 : folge,
            Fps = eintrag.Fps,
            Downloads = eintrag.Downloads,
            Author = null,
            OriginalName = null,
            EntryId = eintrag.SubtitleId.ToString(CultureInfo.InvariantCulture),
            Address = null,
            ReportId = null,
            ContainerFileCount = behaelter && eintrag.Files > 0 ? eintrag.Files : 0,
        };
    }

    /// <summary>
    /// Reads season, episode and container from the release names of an entry. The order is the
    /// one of the measurement: first the explicit episode (<c>S01E04</c>, <c>1x04</c>), then the leading
    /// episode number with zero (<c>06 In der Hoehle des Loewen</c>), finally the season alone — and
    /// exactly that is what makes a container (measured: <c>Dark.S01</c> carried ten files).
    /// </summary>
    /// <param name="releaseInfo">The release names of the entry.</param>
    /// <returns>Season, episode (0 = none) and whether the entry is a container.</returns>
    private static (int Staffel, int Folge, bool Behaelter) Deuten(IReadOnlyList<string> releaseInfo)
    {
        int staffel = 0;
        foreach (string name in releaseInfo)
        {
            Match treffer = EpisodePattern.Match(name);
            if (!treffer.Success)
            {
                treffer = CrossPattern.Match(name);
            }

            if (treffer.Success)
            {
                int s = int.Parse(treffer.Groups["s"].Value, CultureInfo.InvariantCulture);
                int e = int.Parse(treffer.Groups["e"].Value, CultureInfo.InvariantCulture);
                if (e > 0)
                {
                    return (s, e, false);
                }
            }
        }

        // No explicit episode: the leading number with zero is the episode.
        foreach (string name in releaseInfo)
        {
            Match treffer = LeadingEpisodePattern.Match(name.Trim());
            if (treffer.Success
                && int.TryParse(treffer.Groups["e"].Value, CultureInfo.InvariantCulture, out int e)
                && e > 0)
            {
                return (StaffelIn(releaseInfo), e, false);
            }
        }

        staffel = StaffelIn(releaseInfo);

        // A season without an episode is a container over the whole season.
        return (staffel, 0, staffel > 0);
    }

    /// <summary>The season from the release names, or 0.</summary>
    /// <param name="releaseInfo">The release names.</param>
    /// <returns>The season.</returns>
    private static int StaffelIn(IReadOnlyList<string> releaseInfo)
    {
        foreach (string name in releaseInfo)
        {
            Match treffer = SeasonPattern.Match(name);
            if (!treffer.Success)
            {
                continue;
            }

            string zahl = treffer.Groups["s"].Success ? treffer.Groups["s"].Value : treffer.Groups["t"].Value;
            if (int.TryParse(zahl, CultureInfo.InvariantCulture, out int staffel) && staffel > 0)
            {
                return staffel;
            }
        }

        return 0;
    }

    /// <inheritdoc />
    public async Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        (int id, int folge, bool behaelter) = ParseHandle(request.Handle);
        int gewuenscht = request.Episode is > 0 ? request.Episode.Value : folge;

        if (id <= 0)
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("no usable handle of this source"));
        }

        if (_client.ApiKey.Length == 0)
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.AuthFailed(
                "subsource.net needs an API key — the source carries none"));
        }

        // F-M845: the key names the SOURCE and the entry — the handle alone is not unique.
        string ablageSchluessel = "subsource-" + id.ToString(CultureInfo.InvariantCulture) + ".zip";
        bool ausDerAblage = false;
        byte[]? zip = null;
        if (_ablage is { Enabled: true } && _ablage.TryGetBody(ablageSchluessel, out byte[]? abgelegt, out _) && abgelegt is { Length: > 0 })
        {
            zip = abgelegt;
            ausDerAblage = true;
        }

        try
        {
            if (zip is null)
            {
                SubsourceFile datei = await _client.DownloadAsync(id, ct).ConfigureAwait(false);
                if (!datei.Ok)
                {
                    return SourceFetchAnswer.Because(Fault(datei.Status, datei.Reason)) with { Status = datei.Status };
                }

                zip = datei.Bytes;

                // F-M980 (operator instruction 12.12.2026: "we cache everything"): a single
                // SRT is stored too — the key names the entry number, so exactly this file,
                // and the store packs the body into a one-entry container.
                _ablage?.PutBody(ablageSchluessel, zip, request.MemberName, request.Language);
            }

            SourceFetchAnswer antwort = Unpack(zip, id, gewuenscht, behaelter, request.MemberName);
            return ausDerAblage ? antwort with { ServedFromCache = true } : antwort;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.Transient(ex.Message));
        }
    }

    /// <summary>
    /// F-M845: Is this an archive (ZIP)? Only a container belongs in the store — a single SRT
    /// would only cost space there. It is recognized by the signature <c>PK\u0003\u0004</c>.
    /// </summary>
    /// <param name="bytes">The fetched bytes.</param>
    /// <returns>True when it is a ZIP.</returns>
    private static bool IstBehaelter(byte[] bytes)
        => bytes.Length > 4 && bytes[0] == 0x50 && bytes[1] == 0x4B && bytes[2] == 0x03 && bytes[3] == 0x04;

    /// <summary>
    /// Unpacks the ZIP and selects the wanted file. The order is the one of the boundary: a
    /// named member name beats everything, then the episode (from the handle or the request), then —
    /// if the archive carries exactly ONE file — that one. Several files without an episode yield NOTHING:
    /// taking the first would mean putting the wrong episode next to the video file (F-M215).
    /// </summary>
    /// <param name="bytes">The ZIP.</param>
    /// <param name="id">The id of the entry (for the response).</param>
    /// <param name="folge">The wanted episode (0 = none).</param>
    /// <param name="behaelter">True when the handle names a container (only for the log).</param>
    /// <param name="member">The member name from the request, when one is named.</param>
    /// <returns>The bytes of the selected file, its name, the id and the content hash.</returns>
    private SourceFetchAnswer Unpack(byte[] bytes, int id, int folge, bool behaelter, string? member)
    {
        try
        {
            using var archiv = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            var dateien = archiv.Entries
                .Where(e => e.Length > 0 && !string.IsNullOrEmpty(e.Name))
                .ToList();

            if (dateien.Count == 0)
            {
                return SourceFetchAnswer.Because(SourceFaultInfo.NotFound(
                    "the container of subsource.net holds no file")) with { Status = 200 };
            }

            ZipArchiveEntry? gewaehlt = null;

            if (!string.IsNullOrWhiteSpace(member))
            {
                gewaehlt = dateien.FirstOrDefault(e =>
                    string.Equals(e.FullName, member, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(e.Name, member, StringComparison.OrdinalIgnoreCase));
            }

            gewaehlt ??= folge > 0 ? NachFolge(dateien, folge) : null;

            if (gewaehlt is null && dateien.Count == 1)
            {
                gewaehlt = dateien[0];
            }

            if (gewaehlt is null)
            {
                _context.Trace?.Invoke(
                    "subsource.net: entry " + id.ToString(CultureInfo.InvariantCulture) + " holds "
                    + dateien.Count.ToString(CultureInfo.InvariantCulture) + " file(s) and none matches episode "
                    + folge.ToString(CultureInfo.InvariantCulture) + (behaelter ? " (pack)" : string.Empty));

                return SourceFetchAnswer.Because(SourceFaultInfo.NotFound(
                    "the container holds " + dateien.Count.ToString(CultureInfo.InvariantCulture)
                    + " file(s) and none matches the requested episode")) with { Status = 200 };
            }

            using Stream strom = gewaehlt.Open();
            using var puffer = new MemoryStream();
            strom.CopyTo(puffer);
            byte[] inhalt = puffer.ToArray();

            if (inhalt.Length == 0)
            {
                return SourceFetchAnswer.Because(SourceFaultInfo.NotFound(
                    "the chosen file is empty")) with { Status = 200 };
            }

            // F-M998: the container carries more than the one selected episode — the number belongs in the
            // response, otherwise the statistics count a season pack as one file.
            // A 1 is no statement: if the fetch delivers the unpacked single file (the normal case with
            // subsource), the body counts exactly one entry although the search knows ten members.
            // Only from two entries on is the body really a container (F-M998).
            int imBehaelter = Api.ArchiveDiskCache.CountSubtitleEntries(bytes);
            if (imBehaelter <= 1)
            {
                imBehaelter = 0;
            }

            return new SourceFetchAnswer(
                inhalt, gewaehlt.Name, id.ToString(CultureInfo.InvariantCulture), SourceNeutral.ContentHash(inhalt))
            {
                Status = 200,
                ContainerSubtitles = imBehaelter,
            };
        }
        catch (InvalidDataException ex)
        {
            // No ZIP: the source sent something other than its header claims.
            return SourceFetchAnswer.Because(SourceFaultInfo.Transient("not a container: " + ex.Message));
        }
    }

    /// <summary>
    /// The file for an episode: first by the explicit pattern in the file name (<c>S01E04</c>,
    /// <c>1x04</c>), then by the leading number (<c>06 …</c>). Subtitle extensions are
    /// preferred, so that an accompanying <c>.nfo</c> never wins.
    /// </summary>
    /// <param name="dateien">The files of the archive.</param>
    /// <param name="folge">The wanted episode.</param>
    /// <returns>The file, or null.</returns>
    private static ZipArchiveEntry? NachFolge(IReadOnlyList<ZipArchiveEntry> dateien, int folge)
    {
        var untertitel = dateien
            .Where(e => SubtitleExtensions.Contains(Path.GetExtension(e.Name), StringComparer.OrdinalIgnoreCase))
            .ToList();
        var kandidaten = untertitel.Count > 0 ? untertitel : dateien.ToList();

        foreach (ZipArchiveEntry datei in kandidaten)
        {
            Match treffer = EpisodePattern.Match(datei.Name);
            if (!treffer.Success)
            {
                treffer = CrossPattern.Match(datei.Name);
            }

            if (treffer.Success
                && int.TryParse(treffer.Groups["e"].Value, CultureInfo.InvariantCulture, out int e)
                && e == folge)
            {
                return datei;
            }
        }

        foreach (ZipArchiveEntry datei in kandidaten)
        {
            Match treffer = LeadingEpisodePattern.Match(datei.Name);
            if (treffer.Success
                && int.TryParse(treffer.Groups["e"].Value, CultureInfo.InvariantCulture, out int e)
                && e == folge)
            {
                return datei;
            }
        }

        // Measured 30.11.2026: some containers of the site name their members ONLY with the episode —
        // "1.srt" to "20.srt" (The.Rookie.S01.1080p.AMZN.WEB-DL.DDP5.1.H.264-NTb, 20 files,
        // 405,428 bytes). Without this pass the fetch found no file and reported "the container
        // holds 20 file(s) and none matches the requested episode" — measured in the run at 16:11.
        foreach (ZipArchiveEntry datei in kandidaten)
        {
            string ohneEndung = Path.GetFileNameWithoutExtension(datei.Name).Trim();
            if (ohneEndung.Length > 0
                && ohneEndung.All(char.IsDigit)
                && int.TryParse(ohneEndung, NumberStyles.Integer, CultureInfo.InvariantCulture, out int nurFolge)
                && nurFolge == folge)
            {
                return datei;
            }
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await Task.CompletedTask.ConfigureAwait(false);

        // No upload route: the interface carries no route for it (measured 30.11.2026). There is
        // therefore no response that would be a verdict — Failed, as with a missing report route.
        SourceTitleAnswer titel = request.EnsureTitle
            ? new SourceTitleAnswer(
                SourceTitleState.NotAskable, null,
                "subsource.net has no route to create a title")
            : SourceTitleAnswer.NotAsked;

        return SourceSendAnswer.Failed(
            "subsource.net offers no upload route — this source only downloads") with { Title = titel };
    }

    /// <inheritdoc />
    public async Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);

        // No report route: there is no response, hence no verdict — Failed.
        return SourceReportAnswer.Failed("subsource.net has no reporting channel");
    }

    /// <summary>
    /// The normalized error for a status of the source. 429 is the brake: the deadline from
    /// <c>x-ratelimit-reset</c> is the waiting time the run receives (F-M821 delegates it to the
    /// recovery fire). 401/403 is the access, 404 the missing entry.
    /// </summary>
    /// <param name="status">The HTTP status.</param>
    /// <param name="reason">The source's plain text, when it provides one.</param>
    /// <returns>The error.</returns>
    private SourceFaultInfo Fault(int status, string? reason)
    {
        if (status == 429)
        {
            return SourceFaultInfo.RateLimited(
                SourceNeutral.SecondsUntil(_client.LastResetUtc, _context.Clock),
                reason ?? "HTTP 429");
        }

        return SourceNeutral.FaultForStatus(status, _client.LastResetUtc, _context.Clock)
               ?? SourceFaultInfo.Rejected(reason);
    }

    /// <summary>
    /// Splits the handle <c>s:&lt;id&gt;:&lt;folge&gt;</c> respectively
    /// <c>p:&lt;id&gt;:&lt;folge&gt;</c>. A handle without a prefix (only digits) is read as a
    /// single episode — the same id, the same file.
    /// </summary>
    /// <param name="handle">The handle of the search.</param>
    /// <returns>Id, episode and whether the handle names a container.</returns>
    private static (int Id, int Folge, bool Behaelter) ParseHandle(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            return (0, 0, false);
        }

        string rest = handle.Trim();
        bool behaelter = rest.StartsWith(PackPrefix, StringComparison.Ordinal);
        if (behaelter || rest.StartsWith(SinglePrefix, StringComparison.Ordinal))
        {
            rest = rest[2..];
        }

        string[] teile = rest.Split(':');
        int id = int.TryParse(teile[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int kennung)
            ? kennung
            : 0;
        int folge = teile.Length > 1
            && int.TryParse(teile[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int nummer)
            ? nummer
            : 0;

        return (id, folge, behaelter);
    }

    /// <summary>The entries of ONE title for ONE language, or the reason.</summary>
    /// <param name="Entries">The entries.</param>
    /// <param name="Fault">The reason, or null.</param>
    private sealed record Sammlung(IReadOnlyList<SubsourceEntry> Entries, SourceFaultInfo? Fault);
}
