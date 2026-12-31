// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the Free
// Software Foundation, either version 3 of the License, or (at your option)
// any later version. Sub Scribe is distributed WITHOUT ANY WARRANTY; without
// even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR
// PURPOSE. See the GNU General Public License for more details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Language;

namespace Jellyfin.Plugin.SubScribe.Sources.Wyzie;

/// <summary>
/// wyzie.io as a source: one interface in front of thirteen subtitle libraries, films AND series.
/// <para>
/// THE LIBRARIES ARE THE SWITCHES. Each library is addressed by a NATO codename
/// (<c>charlie</c>, <c>oscar</c>, …). The four free ones (<c>charlie</c>, <c>oscar</c>,
/// <c>quebec</c>, <c>xray</c>) are on by default; the nine paid ones are declared as switches too
/// but stand OFF, because a free key cannot query them and every source named in a search costs
/// one request. The operator asked for exactly that shape: "all of them please... but only the free
/// ones preselected and the others marked with pro" (20.12.2026).
/// </para>
/// <para>
/// WHAT IT CANNOT DO, and that is measured: no upload route and no report route. Both stand as
/// <see cref="SourceSendAnswer.Failed"/> / <see cref="SourceReportAnswer.Failed"/> — a statement
/// about the interface, not about the site.
/// </para>
/// <para>
/// THE HANDLE CARRIES THE TOKEN LINK. <c>/search</c> hands out a per-file URL that needs no key;
/// it lives in the handle (base64) because the run passes no URL of its own
/// (<see cref="SourceFetchRequest"/>). There is no container here: every row is ONE file
/// (measured: 89 KB plain SRT, no ZIP), so <c>CanOfferSeasonPacks</c> stays off.
/// <para>
/// ONE REQUEST FOR BOTH HI SIDES (SR-39). The open answer carries the hearing-impaired side and
/// the plain side completely; a second search with <c>hi=true</c> only repeated rows it already had
/// (measured on three titles, 23.12.2026). The engine asks once without the mark and sieves the
/// wanted side when reading — the same road as os and subf2m ().
/// </para>
/// </summary>
public sealed class WyzieEngine : ISourceEngine
{
    /// <summary>The key of the source.</summary>
    public const string SourceKey = "wyzie";

    /// <summary>The handle of the search.</summary>
    public const string HandlePrefix = "wz:";

    /// <summary>Field: the API key of this source.</summary>
    public const string FieldApiKey = "apiKey";

    /// <summary>Field: download direction.</summary>
    public const string FieldDownloadEnabled = "downloadEnabled";

    /// <summary>SR-44: the strip of the free libraries — one row, caption in front.</summary>
    public const string GroupFree = "strip:free libraries";

    /// <summary>SR-44: the strip of the Pro libraries — the row below.</summary>
    public const string GroupPro = "strip:pro libraries";

    /// <summary>
    /// Field: take machine-translated rows as well. Off is the default — then the search sends
    /// <c>machine=exclude</c> and the service drops its own AI rows and the machine-translated
    /// provider files before paging (operator instruction 20.12.2026: "ai flag also as toggle
    /// box. default off").
    /// </summary>
    public const string FieldAiTranslations = "aiTranslations";

    /// <summary>
    /// SR-39 (operator 23.12.2026: "Build it please" and "Also with pack switch for wyzie"): the
    /// season question runs on the SAME "Packs" switch every other source uses, so the page shows one
    /// kind of switch and not a private one. Off by default — the document names the price as
    /// "episodes x one search", charged up front for the whole season.
    /// </summary>
    public const string FieldPacksEnabled = SourceSwitches.PacksField;

    /// <summary>The four libraries a free key may query.</summary>
    public static readonly IReadOnlyList<string> FreeSources = new[] { "charlie", "oscar", "quebec", "xray" };

    /// <summary>
    /// SR-38: the title the reset ping asks. Its answer is irrelevant — the request only has to be
    /// BILLED, because that is what makes wyzie.io roll its day counter over. A well-known film id
    /// keeps the answer cheap and the row count small.
    /// </summary>
    public const string ResetPingTitle = "tt0133093";

    /// <summary>The nine libraries that need a Pro key.</summary>
    public static readonly IReadOnlyList<string> ProSources =
        new[] { "foxtrot", "india", "juliet", "mike", "papa", "romeo", "zulu", "tango", "delta" };

    /// <summary>
    /// The self-report of the source. The seat carries the fixed capabilities; the operator's
    /// switches are laid over them in the instance.
    /// </summary>
    public static SourceCapabilities Seat { get; } = new SourceCapabilities
    {
        Key = SourceKey,
        DisplayName = "wyzie.io",
        TabName = "wyzie",
        ShortName = "wyzie",
        // The document at sub.wyzie.io/openapi.json (49 paths, read on 23.12.2026) carries no route
        // that publishes a subtitle: POST /upload carries a VIDEO into the Censor pipeline, /sync
        // re-times an own subtitle and never stores it. The upload slot therefore stays closed, and
        // the operator's decision of 23.12.2026 ("3") leaves wyzie as a pure place to find subtitles.
        CanUpload = false,
        CanReport = false,
        ServesSeries = true,
        ServesMovies = true,

        // Every row carries `isHearingImpaired`, and `hi=true` asks for the variant.
        CanHearingImpaired = true,

        // SR-39 (operator 23.12.2026: "Can hi and non-hi also be combined in one search?"): the open answer already carries BOTH sides — measured the same day on
        // three titles: tt0118715 open 163 rows with 18 HI vs `hi=true` 18 rows, none missing;
        // tt0898266 S01E01 103 rows with 2 HI vs 2, none missing; tt0212671 S04E22 28 rows with 1 HI
        // vs 1, none missing. So the second request bought nothing. The cache asks once without the
        // marker and narrows the side locally afterwards.
        SearchSweepsBothHiSides = true,

        // One row = one file. No season archive was measured and none is claimed.
        CanOfferSeasonPacks = false,
        CanSeasonPacks = false,

        // WITHOUT this line the run never asks the source: it filters its question order to
        // sources with a wired download endpoint, and that catalogue is fed by this flag.
        UsesEngineEndpoint = true,

        // The interface is searched by IMDb or TMDb id; a title search does not exist there, and the
        // operator's rule is explicit: "only via imdb or tmdb id" (20.12.2026).
        SearchesByImdb = true,
        SearchesByTmdb = true,
        SearchesByName = false,
        SearchesByHash = false,

        // GET /usage is free on every key and names balance, day limit and reset — that is a real
        // quota, unlike the pure rate windows of subsource.net.
        CanQuota = true,
        Pace = new SourcePace(),

        Language = SourceLanguages.Voice(SourceKey) ?? new SourceLanguageVoice(
            WyzieLanguages.ToSite, WyzieLanguages.FromSite, WyzieLanguages.Supported),
    };

    /// <summary>The fields this source declares: the key, the directions and the libraries.</summary>
    public static IReadOnlyList<SourceField> Declared { get; } = Bauen();

    private readonly WyzieClient _client;

    /// <summary>
    /// SR-31 (operator note 20.12.2026: "there are more sources that want an api key"):
    /// the key is kept here as well, so the source can say NO before it knocks. Without it, wyzie sent a
    /// request, collected <c>401 API key required</c> from the server and logged a source error — while
    /// opensubtitles and subsource skip the same situation up front.
    /// </summary>
    private readonly string _key;

    private readonly SourceEngineContext _context;
    private readonly SourceSettings _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="WyzieEngine"/> class.
    /// </summary>
    /// <param name="client">The client, or null — then the engine builds it from its own key.</param>
    /// <param name="context">What the plugin passes in.</param>
    /// <param name="seasonPacks">Does this source sit in the pack slot in this run? (Always no here.)</param>
    /// <param name="settings">The settings from this source's own file.</param>
    public WyzieEngine(
        WyzieClient? client, SourceEngineContext context, bool seasonPacks, SourceSettings? settings = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _settings = settings ?? SourceSettings.Empty(SourceKey, Declared);

        _key = _settings.Secret(FieldApiKey);
        _client = client ?? new WyzieClient(context.Http, _key, context.Trace);

        Libraries = SelectedLibraries(_settings);
        ExcludeMachine = !_settings.Switch(FieldAiTranslations);

        _ = seasonPacks;

        Capabilities = Seat with
        {
            // SR-39: the season question only when the operator turned it on — the capability is
            // what makes the answer store ask a season in one key instead of one per episode.
            SearchTakesSeasonAlone = SourceSwitches.Flag(SourceKey, FieldPacksEnabled) ?? false,
            Diagnostics = new WyzieDiagnostics(_client),
        };
    }

    /// <summary>Gets what this engine can do.</summary>
    public SourceCapabilities Capabilities { get; }

    /// <summary>Gets the declared fields.</summary>
    public IReadOnlyList<SourceField> Fields => Declared;

    /// <summary>Gets the settings that were read.</summary>
    public SourceSettings Settings => _settings;

    /// <summary>Gets a value indicating whether this engine carries a key — SR-38 pings only then.</summary>
    public bool HasKey => _key.Length > 0;

    /// <summary>Gets the libraries this run asks (the switches that are on).</summary>
    public IReadOnlyList<string> Libraries { get; }

    /// <summary>Gets whether machine-translated rows are dropped.</summary>
    public bool ExcludeMachine { get; }

    /// <summary>Builds the field list: key, direction, four free libraries, nine Pro libraries.</summary>
    /// <returns>The fields.</returns>
    private static IReadOnlyList<SourceField> Bauen()
    {
        var fields = new List<SourceField>
        {
            // ST-28: the direction switch stands BEFORE the access field — the coarsest question to a
            // source first, exactly as at subsource.net.
            new(FieldDownloadEnabled, "Download", SourceFieldKind.Switch, Default: "true",
                Group: SourceField.Badges),
            // CF-10/SR-44 (operator instruction 20.12.2026: "please use sub.wyzie/redeem as a link like
            // all the others, omit the word free"): the address is a link like on the
            // other cards, and the sentence says key, not free key.
            new(FieldApiKey, "API key", SourceFieldKind.Secret, Default: string.Empty,
                Required: true,
                Help: "Key at sub.wyzie.io/redeem.",
                HelpUrl: "https://sub.wyzie.io/redeem",
                HelpLink: "sub.wyzie.io/redeem"),
        };

        foreach (string library in FreeSources)
        {
            // SR-44 (operator instruction 20.12.2026: "free next to each other, pro below"):
            // the libraries stand as two strips — the free four in one row, the nine Pro ones in the
            // next. The caption carries the word, the switches carry only their codename.
            fields.Add(new SourceField(
                library,
                library,
                SourceFieldKind.Switch,
                Default: "true",
                Group: GroupFree));
        }

        foreach (string library in ProSources)
        {
            fields.Add(new SourceField(
                library,
                library,
                SourceFieldKind.Switch,
                Default: "false",
                Group: GroupPro));
        }

        fields.Add(new SourceField(
            FieldAiTranslations,
            // SR-44 (operator finding 20.12.2026: "german text has landed in the wyzie gui again"):
            // the page is English — the label and its help sentence follow.
            "AI translations",
            SourceFieldKind.Switch,
            Default: "false",
            Help: "Includes machine-translated rows. Off: machine=exclude."));

        // SR-39 (operator 23.12.2026: "Also with pack switch for wyzie"): the same "Packs"
        // switch the other sources carry. Off by default, because the document names the price of the
        // season question — "episodes x one search", charged up front for the whole season.
        fields.Add(new SourceField(
            FieldPacksEnabled,
            "Packs",
            SourceFieldKind.Switch,
            Default: "false",
            Group: SourceField.Badges,
            Help: "One call for the whole season. Costs episodes x one search, charged up front."));

        return fields;
    }

    /// <summary>Reads the switched-on libraries from the file.</summary>
    /// <param name="settings">The settings.</param>
    /// <returns>The codenames, in the order of the declaration.</returns>
    private static IReadOnlyList<string> SelectedLibraries(SourceSettings settings)
    {
        var on = new List<string>();

        foreach (string library in FreeSources.Concat(ProSources))
        {
            if (settings.Switch(library))
            {
                on.Add(library);
            }
        }

        return on;
    }

    /// <inheritdoc />
    public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (_key.Length == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "sub.wyzie.io needs an API key — the source carries none"));
        }

        _client.ResetStatus();

        string? identifier = request.ImdbId;
        if (string.IsNullOrWhiteSpace(identifier) || !identifier.Trim().StartsWith("tt", StringComparison.OrdinalIgnoreCase))
        {
            // Operator instruction 20.12.2026: "search via wyzie.io please only via imdb or tmdb id"
            // — measured: a bare number IS the TMDb id (603 answers The Matrix), a title is never asked.
            string? tmdb = request.TmdbId;
            identifier = !string.IsNullOrWhiteSpace(tmdb) && tmdb.Trim().All(char.IsDigit)
                ? tmdb.Trim()
                : string.IsNullOrWhiteSpace(request.ImdbId) ? null : request.ImdbId.Trim();
        }

        if (string.IsNullOrWhiteSpace(identifier))
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "wyzie.io is searched by its IMDb or TMDb id — the request carries neither"));
        }

        if (Libraries.Count == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "wyzie.io — no library is switched on for this source"));
        }

        if (request.Languages.Count == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "wyzie.io is addressed per language; the request names none"));
        }

        var candidates = new List<SourceCandidate>();

        // SR-38: a probe owed from an expired reset window costs ONE request, not one per sub-source.
        // The state file says whether such a probe is pending; the first answer settles it, whatever it says.
        IReadOnlyList<string> libraries = Libraries;
        string folder = Jellyfin.Plugin.SubScribe.Plugin.Instance?.DataFolderPath ?? string.Empty;
        bool probe = false;
        if (folder.Length > 0)
        {
            WyzieQuotaState.Condition remembered = WyzieQuotaState.Lies(folder);
            if (remembered.Pending && libraries.Count > 1)
            {
                libraries = new[] { libraries[0] };
                probe = true;
            }
        }

        // SR-39 (operator 23.12.2026: "Season plus languages all hits and the candidate list into the
        // api cache"): ONE question for every language. The service's own document says `language` is
        // "comma separated: ISO 639-1 codes (en) or BCP 47 tags (pt-BR, zh-TW, es-419)" and that a
        // search costs "1 request per source" — the language list is free. The first build of this
        // requirement dropped the parameter and narrowed locally; the service then answered rows in
        // every language and the local table dropped all of them (measured 24.–26.12.2026: 706
        // answers, 0 candidates). The languages therefore travel WITH the query, and the local check
        // below runs as a second look only.
        var requested = new HashSet<string>(StringComparer.Ordinal);
        foreach (string language in request.Languages)
        {
            string? canonical = LanguageMapper.Canonical(language);
            if (canonical is null)
            {
                _context.Trace?.Invoke($"wyzie does not know the language '{language}'");
                continue;
            }

            requested.Add(canonical);
        }

        // SR-39: the asked languages go into the query, comma separated. One request keeps its
        // price (1 per source); the service does the filtering, which is the step that was missing.
        string languageList = string.Join(
            ",",
            requested
                .Select(WyzieLanguages.ToSite)
                .Where(page => !string.IsNullOrWhiteSpace(page))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(page => page, StringComparer.Ordinal));

        if (requested.Count == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "wyzie.io knows none of the languages this request names"));
        }

        // SR-39 (operator 23.12.2026: "Build it please"): the season question. The interface offers
        // ONE call for every episode of a season (`/search/season`, documented in
        // sub.wyzie.io/openapi.json) — the answer carries, per episode, the subtitle the service itself
        // picked. The price is named by the document as well: episodes × one search, charged up front,
        // which is why the switch is off by default and why the operator decides per source.
        if (Capabilities.SearchTakesSeasonAlone
            && request.IsSeries
            && request.Season is > 0
            && request.Episode is null)
        {
            return await SeasonAsync(identifier, request, requested, languageList, libraries, probe, folder, ct)
                .ConfigureAwait(false);
        }

        WyzieAnswer response = await _client
            .SearchAsync(
                identifier,
                languageList,
                libraries,
                ExcludeMachine,
                request.Season,
                request.Episode,
                request.HearingImpaired,
                ct)
            .ConfigureAwait(false);

        if (probe)
        {
            // Spent, not repeated: the window keeps its probe whether this answer was a hit, an
            // empty box or a refusal. One read, one write — no second look at the file.
            WyzieQuotaState.Condition spent = WyzieQuotaState.Lies(folder);
            spent.Pending = false;
            WyzieQuotaState.Schreib(folder, spent);
            probe = false;
        }

        _context.Trace?.Invoke(
            $"wyzie search \"{identifier}\" [all languages asked: {string.Join(",", requested)}] via "
            + $"{string.Join(",", libraries)} — {response.Hits.Count} hits (HTTP {response.Status}, cost {_client.LastCost})");

        if (response.Status == 429 || response.Status == 402)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.RateLimited(
                _client.RetryAfterSeconds,
                response.Error ?? "wyzie.io refused the search (HTTP " + response.Status + ")"));
        }

        if (response.Status is 401 or 403)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.AuthFailed(
                response.Error ?? "wyzie.io refused the key (HTTP " + response.Status + ")"));
        }

        if (response.Status == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.Transient(response.Error));
        }

        foreach (WyzieHit hit in response.Hits)
        {
            // SR-39: the answer carries every language. A row belongs to this request when its own
            // language (or, for a regional tag like `en-GB`, its base) is one of the asked ones.
            // The row's own field is still checked — an unknown code is answered with whatever.
            string rowLanguage = WyzieLanguages.FromSite(hit.Language)
                ?? WyzieLanguages.FromSite(hit.Language.Split('-')[0])
                ?? string.Empty;

            if (rowLanguage.Length == 0 || !requested.Contains(rowLanguage))
            {
                continue;
            }

            if (request.HearingImpaired is { } wantedVariant && hit.HearingImpaired != wantedVariant)
            {
                continue;
            }

            // LG-06 (the same rule as at subsource.net): a row the service marks as
            // machine translated is not a candidate unless the operator asked for them.
            if (ExcludeMachine && (hit.Machine || hit.Ai))
            {
                continue;
            }

            string release = hit.Release.Length > 0
                ? hit.Release
                : hit.FileName.Length > 0 ? hit.FileName : hit.Id;

            candidates.Add(new SourceCandidate(
                Griff(hit.Id, hit.Url, hit.FileName),
                SourceNeutral.CandidateLanguage(hit.Language, WyzieLanguages.FromSite),
                hit.HearingImpaired,
                release,
                false)
            {
                Season = request.Season ?? 0,
                Episode = request.Episode ?? 0,
                EntryId = hit.Id,
                Address = hit.Url,
                OriginalName = hit.FileName.Length > 0 ? hit.FileName : null,
                Downloads = hit.RankScore,
            });
        }

        return new SourceSearchAnswer(candidates);
    }

    /// <summary>
    /// SR-38 (operator order 25.12.2026: "I would like the API ping at reset time plus 5
    /// plus 20 minutes, if wyzie is configured"): spend the day's probe at the reset instead of
    /// leaving it to the next run. The counter of wyzie.io does not roll over on the clock — only a
    /// BILLED request moves it (measured 22.12.2026), which is why the bar stayed on the old day
    /// until a run happened. This is that one request: the same probe the search path spends, with
    /// ONE library instead of the four, so the bar shows the new day a few minutes after the reset.
    /// <para>
    /// One probe per window is guaranteed by <see cref="WyzieQuotaState"/>: the marker is written
    /// BEFORE the request, so neither a crash nor a second call buys another one.
    /// </para>
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A sentence for the log — what was decided and what went out.</returns>
    public async Task<string> ResetPingAsync(CancellationToken ct)
    {
        if (_key.Length == 0)
        {
            return "no key — nothing to ping";
        }

        string folder = Jellyfin.Plugin.SubScribe.Plugin.Instance?.DataFolderPath ?? string.Empty;
        if (folder.Length == 0)
        {
            return "no data folder — the probe marker has nowhere to live";
        }

        WyzieUsage? usage = await _client.UsageAsync(ct).ConfigureAwait(false);
        if (usage is null)
        {
            return "usage unreadable (HTTP " + _client.LastStatus.ToString(CultureInfo.InvariantCulture) + ")";
        }

        WyzieQuotaState.Condition remembered = WyzieQuotaState.Lies(folder);
        var now = DateTimeOffset.UtcNow;
        var decision = WyzieQuotaState.Entscheide(
            usage.Balance,
            now,
            usage.Held,
            remembered.Reset > 0 ? remembered.Reset : null,
            remembered.Pending,
            usage.LastDayUtc);

        if (decision != WyzieQuotaState.Entscheid.Probe)
        {
            return "no probe owed (" + decision + ", balance " + usage.Balance.ToString(CultureInfo.InvariantCulture) + ")";
        }

        // Written BEFORE the request: a crash during the call must not buy a second one.
        WyzieQuotaState.Schreib(folder, new WyzieQuotaState.Condition
        {
            Reset = WyzieQuotaState.Fenster(now),
            ProbedAt = now.ToString("O", CultureInfo.InvariantCulture),
            Pending = true,
        });

        IReadOnlyList<string> libraries = Libraries;
        WyzieAnswer response = await _client
            .SearchAsync(
                ResetPingTitle,
                null,
                libraries.Count > 0 ? new[] { libraries[0] } : new[] { "charlie" },
                ExcludeMachine,
                null,
                null,
                false,
                ct)
            .ConfigureAwait(false);

        WyzieQuotaState.Condition spent = WyzieQuotaState.Lies(folder);
        spent.Pending = false;
        WyzieQuotaState.Schreib(folder, spent);

        return "probe sent — HTTP " + response.Status.ToString(CultureInfo.InvariantCulture)
            + ", cost " + _client.LastCost.ToString(CultureInfo.InvariantCulture)
            + ", balance before " + usage.Balance.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// SR-39: one question per language for the whole season — the rows the service picked, one per
    /// episode. Each row becomes a candidate of its own episode, so the run keeps deciding per episode
    /// whether it takes the file; only the ASKING is shortened.
    /// </summary>
    /// <param name="identifier">The IMDb or TMDb id.</param>
    /// <param name="request">The question.</param>
    /// <param name="requested">The languages the request names, canonical.</param>
    /// <param name="languageList">The comma-separated languages for the site.</param>
    /// <param name="libraries">The libraries this run asks.</param>
    /// <param name="probe">Whether a probe is owed from an expired reset window.</param>
    /// <param name="folder">The plugin's data folder.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The candidates of the whole season.</returns>
    private async Task<SourceSearchAnswer> SeasonAsync(
        string identifier,
        SourceSearchRequest request,
        IReadOnlySet<string> requested,
        string languageList,
        IReadOnlyList<string> libraries,
        bool probe,
        string folder,
        CancellationToken ct)
    {
        var candidates = new List<SourceCandidate>();
        var pending = new List<int>();
        int status = 0;
        string? error = null;

        foreach (string canonicalLanguage in requested)
        {
            string? page = WyzieLanguages.ToSite(canonicalLanguage);
            if (string.IsNullOrWhiteSpace(page))
            {
                continue;
            }

            WyzieSeasonAnswer response = await _client
                .SearchSeasonAsync(identifier, request.Season ?? 0, languageList, libraries, ExcludeMachine, null, ct)
                .ConfigureAwait(false);

            if (probe && status == 0 && response.Status > 0)
            {
                WyzieQuotaState.Condition spent = WyzieQuotaState.Lies(folder);
                spent.Pending = false;
                WyzieQuotaState.Schreib(folder, spent);
                probe = false;
            }

            status = response.Status;
            error ??= response.Error;
            pending.AddRange(response.Pending);

            _context.Trace?.Invoke(
                $"wyzie season \"{identifier}\" S{request.Season:D2} [{page}] via "
                + $"{string.Join(",", libraries)} — {response.Rows.Count} episodes (HTTP {response.Status}, "
                + $"cost {_client.LastCost}, open {response.Pending.Count})");

            if (response.Status is 429 or 402 or 401 or 403 or 0)
            {
                // The whole season is refused: no point asking the next language.
                break;
            }

            foreach (WyzieSeasonRow row in response.Rows)
            {
                WyzieHit hit = row.Hit;

                // The same narrowing as the single question: only rows of an asked language, only the
                // asked side of the hearing-impaired pair, and never a machine row unless asked.
                string rowLanguage = WyzieLanguages.FromSite(hit.Language)
                    ?? WyzieLanguages.FromSite(hit.Language.Split('-')[0])
                    ?? string.Empty;
                if (rowLanguage.Length == 0 || !requested.Contains(rowLanguage))
                {
                    continue;
                }

                if (request.HearingImpaired is { } requestedVariant && hit.HearingImpaired != requestedVariant)
                {
                    continue;
                }

                if (ExcludeMachine && (hit.Machine || hit.Ai))
                {
                    continue;
                }

                string release = hit.Release.Length > 0
                    ? hit.Release
                    : hit.FileName.Length > 0 ? hit.FileName : hit.Id;

                candidates.Add(new SourceCandidate(
                    Griff(hit.Id, hit.Url, hit.FileName),
                    SourceNeutral.CandidateLanguage(hit.Language, WyzieLanguages.FromSite),
                    hit.HearingImpaired,
                    release,
                    false)
                {
                    Season = request.Season ?? 0,
                    Episode = row.Episode,
                    EntryId = hit.Id,
                    Address = hit.Url,
                    OriginalName = hit.FileName.Length > 0 ? hit.FileName : null,
                    Downloads = hit.RankScore,
                });
            }
        }

        if (status is 429 or 402)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.RateLimited(
                _client.RetryAfterSeconds,
                error ?? "wyzie.io refused the season question (HTTP " + status + ")"));
        }

        if (status is 401 or 403)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.AuthFailed(
                error ?? "wyzie.io refused the key (HTTP " + status + ")"));
        }

        if (status == 0 && candidates.Count == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.Transient(error));
        }

        _ = pending;
        return new SourceSearchAnswer(candidates);
    }

    /// <inheritdoc />
    public async Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (_key.Length == 0)
        {
            // No key, no download: the address would answer 401 after a round trip we do not need.
            return SourceFetchAnswer.Because(SourceFaultInfo.AuthFailed(
                "sub.wyzie.io needs an API key — the source carries none"));
        }

        if (!TryParseGriff(request.Handle, out string id, out string url, out string fileName))
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("no handle"));
        }

        string name = fileName.Length > 0 ? fileName : id + ".srt";

        // SR-34 ("we cache everything") for this source too: a row IS one file, so the store takes it
        // as well — the same file asked for twice must not cost a second request.
        string cacheKey = "wyzie-" + id + ".srt";
        if (_context.ArchiveCache is { } store
            && store.TryGetBody(cacheKey, out byte[]? fromCache, out _)
            && fromCache is { Length: > 0 })
        {
            _context.Trace?.Invoke(
                $"[Sub Scribe-Cache] hit \"{cacheKey}\" — {fromCache.Length} B, file from the store");
            return new SourceFetchAnswer(
                fromCache,
                name,
                id,
                SourceNeutral.ContentHash(fromCache))
            {
                Status = 200,
                ServedFromCache = true,
            };
        }

        (byte[] bytes, int status, string? contentType) = await _client.DownloadAsync(url, ct).ConfigureAwait(false);

        if (bytes.Length == 0)
        {
            return new SourceFetchAnswer(Array.Empty<byte>(), string.Empty, id, string.Empty)
            {
                Status = status,
            };
        }

        if (_context.ArchiveCache is { })
        {
            _context.ArchiveCache.PutBody(cacheKey, bytes, name);
            _context.Trace?.Invoke(
                $"[Sub Scribe-Cache] stored \"{cacheKey}\" — {bytes.Length} B");
        }

        // The token link already delivers the file the row names; a ZIP would be the exception and
        // is not measured for this source.
        _ = contentType;

        return new SourceFetchAnswer(bytes, name, id, SourceNeutral.ContentHash(bytes))
        {
            Status = status,
        };
    }

    /// <inheritdoc />
    public Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        SourceTitleAnswer title = request.EnsureTitle
            ? new SourceTitleAnswer(
                SourceTitleState.NotAskable, null, "wyzie.io has no route to create a title")
            : SourceTitleAnswer.NotAsked;

        return Task.FromResult(SourceSendAnswer.Failed(
            "wyzie.io offers no upload route — this source only downloads") with { Title = title });
    }

    /// <inheritdoc />
    public Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
        => Task.FromResult(SourceReportAnswer.Failed("wyzie.io has no reporting channel"));

    /// <summary>Builds the handle: the id, the token link and the file name, both base64.</summary>
    /// <param name="id">The id of the subtitle.</param>
    /// <param name="url">The token link of the row.</param>
    /// <param name="fileName">The file name, when the row names one.</param>
    /// <returns>The handle.</returns>
    public static string Griff(string id, string url, string? fileName)
        => HandlePrefix + id + ":" + Base64(url) + ":" + Base64(fileName ?? string.Empty);

    /// <summary>Reads a handle.</summary>
    /// <param name="handle">The handle.</param>
    /// <param name="id">The id of the subtitle.</param>
    /// <param name="url">The token link.</param>
    /// <param name="fileName">The file name (empty when the row named none).</param>
    /// <returns>True when the handle is readable.</returns>
    public static bool TryParseGriff(string? handle, out string id, out string url, out string fileName)
    {
        id = url = fileName = string.Empty;
        if (string.IsNullOrWhiteSpace(handle) || !handle.StartsWith(HandlePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string[] parts = handle[HandlePrefix.Length..].Split(':');
        if (parts.Length < 2)
        {
            return false;
        }

        id = parts[0];
        url = FromBase64(parts[1]);
        if (parts.Length > 2)
        {
            fileName = FromBase64(parts[2]);
        }

        return id.Length > 0 && url.Length > 0;
    }

    private static string Base64(string value)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    private static string FromBase64(string value)
    {
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(value));
        }
        catch (FormatException)
        {
            return string.Empty;
        }
    }

    /// <summary>The self-report of this source — it reads the client it holds anyway.</summary>
    private sealed class WyzieDiagnostics : ISourceDiagnostics
    {
        private readonly WyzieClient _client;

        public WyzieDiagnostics(WyzieClient client) => _client = client;

        /// <inheritdoc />
        public int LastStatus => _client.LastStatus;

        /// <inheritdoc />
        public int FormatRejected => 0;

        /// <inheritdoc />
        public string? ContainerError { get; private set; }

        /// <inheritdoc />
        public string? ResolvedMediaNumber => null;

        /// <inheritdoc />
        public string MediaNumberField => string.Empty;
    }
}
