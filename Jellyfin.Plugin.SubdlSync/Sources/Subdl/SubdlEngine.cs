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
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Jellyfin.Plugin.SubScribe.Language;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Subdl;

/// <summary>
/// ST-26: the SubDL source behind the boundary. Thin adapter on <see cref="ScribeApiClient"/> —
/// it translates the neutral tasks into the calls that already exist, and their answers back.
/// No network call of its own, no HttpClient of its own, no id format of its own towards the outside.
/// <para>
/// This source searches by ids (IMDb, TMDb), not by a name: <c>SearchesByName</c> is
/// therefore false, and a request without an id ends as
/// <see cref="SourceFault.NoSearchBase"/> instead of a guessed search.
/// </para>
/// <para>
/// ONE REQUEST CARRIES THE WHOLE LANGUAGE LIST (UP-50). A search costs one request per source,
/// however many languages the list names — measured on 27.12.2026: <c>languages=EN,DE</c> answered
/// with rows of both languages in a single call. Every row names its own language and is sorted by
/// that; the HI side stays a second call because this source keys <c>hi</c> ().
/// </para>
/// </summary>
public sealed class SubdlEngine : ISourceEngine
{
    /// <summary>The key of this source — the same value the inventory carries.</summary>
    public const string SourceKey = "subdl";

    /// <summary>
    /// SR-12/SR-13: puts the access from the OWN file of this source (<c>sources/subdl.json</c>) onto
    /// the client — in exactly ONE place, so that the four tasks, the account maintenance and the
    /// self-report do not get three truths about the same access. If the file says nothing,
    /// what the client already carries stays in place.
    /// </summary>
    /// <param name="client">The supplied client.</param>
    /// <param name="settings">The settings of this source.</param>
    public static void ApplyCredentials(Api.ScribeApiClient client, SourceSettings settings)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.Secret(FieldApiKey) is { Length: > 0 } key)
        {
            client.ApiKey = key;
        }

        if (settings.Text(FieldAccount) is { Length: > 0 } account)
        {
            client.Username = account;
        }

        if (settings.Secret(FieldPassword) is { Length: > 0 } password)
        {
            client.Password = password;
        }
    }

    /// <summary>The handle carries its origin: <c>n:</c> + entry id.</summary>
    private const string HandlePrefix = "n:";

    /// <summary>ST-26: the second handle — <c>u:</c> + address of the entry (archive route, DL-10).</summary>
    private const string AddressPrefix = "u:";

    /// <summary>DL-16: the page-count ceiling of the search (a safety limit, not pacing).</summary>
    private const int MaxSearchPages = 20;

    /// <summary>ST-28: the upload switch in the own file of this source.</summary>
    public const string FieldUploadEnabled = SourceSwitches.UploadField;

    /// <summary>ST-28: the download switch in the own file of this source.</summary>
    public const string FieldDownloadEnabled = SourceSwitches.DownloadField;

    /// <summary>ST-29: the season pack switch in the own file of this source.</summary>
    public const string FieldPacksEnabled = SourceSwitches.PacksField;

    /// <summary>ST-29: the report switch in the own file of this source.</summary>
    public const string FieldReportEnabled = SourceSwitches.ReportField;

    /// <summary>
    /// ST-28 (operator announcement 22.11.2026: "The 2 remaining subdl only settings can then also
    /// go into the endpoint box and the badge subdl only can be dropped"): the three settings that in
    /// the UI carried the marker "SubDL only" belong into the card of THIS source.
    /// </summary>
    public const string FieldUploadContinueAfterLimit = "uploadContinueAfterLimit";

    /// <summary>ST-28: resuming after the daily boundary — download direction.</summary>
    public const string FieldDownloadContinueAfterLimit = "downloadContinueAfterLimit";

    /// <summary>ST-28: allow machine-translated submissions (SUBDL AI).</summary>
    public const string FieldAllowAiTranslatedSubs = "allowAiTranslatedSubs";

    /// <summary>ST-27: the key of the API key in the own file of this source.</summary>
    public const string FieldApiKey = "apiKey";

    /// <summary>ST-27: the key of the account name in the own file of this source.</summary>
    public const string FieldAccount = "account";

    /// <summary>ST-28: the key of the account password in the own file of this source.</summary>
    public const string FieldPassword = "password";

    /// <summary>ST-27: the key of the address in the own file of this source.</summary>
    public const string FieldBaseUrl = "baseUrl";

    /// <summary>ST-27: the key of the season ZIP switch in the own file of this source.</summary>
    public const string FieldPreferSeasonZip = "preferSeasonZip";

    /// <summary>
    /// ST-27: the fields THIS source declares — in the order in which they appear.
    /// <para>
    /// Four fields, and each has a reason: the key is mandatory, because without it neither search nor
    /// fetch works; the account name belongs to the login; the address is the one this build really
    /// uses (<see cref="ScribeApiClient.ApiBase"/>, not a second version typed out by hand); the
    /// switch is the operator announcement of 22.11.2026 ("Preferring season zips is likewise a
    /// property of subdl\") and stands at ON, because a season pack serves one episode per run and
    /// therefore costs fewer fetches than the single files of the same season.
    /// </para>
    /// <para>
    /// <c>account</c> is only visible as long as a key is stored — without a key there is
    /// no login a account could belong to (<see cref="SourceFieldVisibility"/>).
    /// </para>
    /// </summary>
    public static IReadOnlyList<SourceField> Declared { get; } = new SourceField[]
    {
        // ST-29: the four capabilities of this source form a row at the top of the card, each with
        // its own switch (operator announcement 22.11.2026: "Badges upload /download /packs / report.
        // Each with it's own toogle"). ST-28 had already brought the two directions here; now
        // packs and reporting join them, because they are properties of THIS source as well.
        new(FieldUploadEnabled, "Upload", SourceFieldKind.Switch, Default: "false", Group: SourceField.Badges,
            Help: null),
        new(FieldDownloadEnabled, "Download", SourceFieldKind.Switch, Default: "true", Group: SourceField.Badges,
            Help: null),
        new(FieldPacksEnabled, "Packs", SourceFieldKind.Switch, Default: "true", Group: SourceField.Badges,
            Help: null),
        new(FieldReportEnabled, "Report", SourceFieldKind.Switch, Default: "true", Group: SourceField.Badges,
            Help: "Sends a report for a broken subtitle of this source. Default: on."),
        new(FieldApiKey, "API key", SourceFieldKind.Secret, Default: string.Empty, Required: true,
            Help: "Free API key after registration at subdl.com.",
            HelpUrl: "https://subdl.com", HelpLink: "subdl.com"),
        // ST-28 (operator announcement 22.11.2026: "Subdl... Api key, email, password."): the three credentials
        // a human enters at SubDL. Until now this said "Account"; that did not tell the page
        // what belongs in it (namely the e-mail address of the account). The key in the file
        // stays `account` — it is the stable name the inventory hangs on.
        // CF-15 (operator finding 25.11.2026: "2 api keys one pw at a time"): the secrets are the two
        // keys and the password — the address stays ordinary text and carries no eye.
        new(FieldAccount, "Email", SourceFieldKind.Text,
            Help: "Login credentials at subdl.com.",
            HelpUrl: "https://subdl.com", HelpLink: "subdl.com",
            VisibleWhen: new SourceFieldVisibility(FieldApiKey, "set"),
            RequiredWhen: new SourceFieldVisibility(FieldUploadEnabled, "true")),
        new(FieldPassword, "Password", SourceFieldKind.Secret,
            Help: null,
            VisibleWhen: new SourceFieldVisibility(FieldApiKey, "set"),
            RequiredWhen: new SourceFieldVisibility(FieldUploadEnabled, "true")),
        // ST-30: the address is NO field any more (operator announcement 22.11.2026: "Well address is not
        // needed … Url is fixed, no gui need"). It stands as a constant in the client of this build; a
        // setting for it would be a question nobody has to answer.
        // Operator instruction 25.11.2026: "And wording in both to prefer season pack change" — the
        // switch is named the same everywhere; the key in the file stays preferSeasonZip.
        new(FieldPreferSeasonZip, "Prefer season pack", SourceFieldKind.Switch, Default: "true",
            Help: "Takes the season pack instead of single episodes."),
        // ST-28: the three former "SubDL only" settings of the web UI. The defaults are
        // exactly the legacy values of the configuration (on/on/off) — the addition changes no behaviour.
        new(FieldUploadContinueAfterLimit, "Continue after limit (upload)", SourceFieldKind.Switch,
            Default: "true", Help: "Waits for the daily quota reset, then carries on."),
        new(FieldDownloadContinueAfterLimit, "Continue after limit (download)", SourceFieldKind.Switch,
            Default: "true", Help: "Waits for the daily quota reset, then carries on."),
        new(FieldAllowAiTranslatedSubs, "Allow AI translated subs", SourceFieldKind.Switch,
            Default: "false",
            Help: "Accepts machine-translated subs of the SubDL AI account."),
    };

    private readonly ScribeApiClient _client;
    private readonly SourceEngineContext _context;

    /// <summary>
    /// SR-29: the run's shared file cache — the SAME store the other seven engines get through
    /// their context. SubDL stopped being the exception: it hands the store to its own fetch
    /// instead of letting the client keep one of its own.
    /// </summary>
    private readonly Api.ArchiveDiskCache? _ablage;

    /// <summary>
    /// Initializes a new instance of the <see cref="SubdlEngine"/> class.
    /// </summary>
    /// <param name="client">The run's SubDL client — it already carries its access.</param>
    /// <param name="context">What the plugin supplies (logger, timer, archive cache).</param>
    /// <param name="seasonPacks">Does this source occupy the pack slot in this run?</param>
    /// <param name="settings">
    /// ST-27: the settings from the OWN file of this source. If the parameter is missing, the
    /// defaults apply (no data folder known) — then the access of the supplied client stays authoritative.
    /// </param>
    public SubdlEngine(
        ScribeApiClient client, SourceEngineContext context, bool seasonPacks, SourceSettings? settings = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _ablage = context.ArchiveCache;
        Settings = settings ?? SourceSettings.Empty(SourceKey, Declared);

        // ST-27: the file is the source of truth as soon as it carries a key. The
        // configuration wrote it in ONCE at first start (SourceSettingsSeed); after that
        // the engine reads here. If the file is broken, NOTHING is taken over — the source then counts as
        // not configured and says so (SearchAsync), instead of running with half an access.
        if (Settings.IsConfigured && Settings.Secret(FieldApiKey) is { Length: > 0 } schluessel)
        {
            _client.ApiKey = schluessel;
        }

        Account = Settings.Text(FieldAccount);
        // ST-29: the "Packs" switch applies to both directions — if it is off, no season archive is
        // requested on fetch either (the preference additionally remains its own switch).
        PreferSeasonZip = (SourceSwitches.Flag(SourceKey, FieldPacksEnabled) ?? seasonPacks)
            && Settings.Switch(FieldPreferSeasonZip);

        // ST-28: e-mail and password from the file onto THE SAME client the run uses (the
        // registry passes one instance to all layers). The file answers first; if it says nothing,
        // the access stays that the client already carries (legacy value from the plugin configuration).
        if (Account.Length > 0)
        {
            _client.Username = Account;
        }

        if (Settings.Secret(FieldPassword) is { Length: > 0 } passwort)
        {
            _client.Password = passwort;
        }

        // ST-30: no address comparison any more. Since the address is not a field, `Settings.Url` reads the
        // default of an undeclared field — that is "" — and reported on EVERY call that the file
        // named an empty address. A report about a field that does not exist is not a warning but
        // noise (as seen on prod, 22.11.2026).

        Capabilities = Seat with
        {
            // ST-29: reporting and season pack are switches of THIS source. The file answers first,
            // the legacy value (or the run's slot) only as long as it says nothing.
            CanReport = SourceSwitches.Flag(SourceKey, FieldReportEnabled) ?? Seat.CanReport,
            CanSeasonPacks = SourceSwitches.Flag(SourceKey, FieldPacksEnabled) ?? seasonPacks,

            // SR-41: the self-report of the main search — status of the last search answer and the
            // hits it discarded because of a wrong field specification.
            Diagnostics = new SubdlDiagnostics(_client),
        };
    }

    /// <summary>
    /// SR-41: the self-report of the main search. It reads the client it holds anyway; the run
    /// sees only the interface.
    /// </summary>
    private sealed class SubdlDiagnostics : ISourceDiagnostics
    {
        private readonly ScribeApiClient _client;

        public SubdlDiagnostics(ScribeApiClient client) => _client = client;

        public int LastStatus => _client.LastStatus;

        public int FormatRejected => _client.LastRejectedByFormat;

        public string? ContainerError => null;

        public string? ResolvedMediaNumber => null;

        public string MediaNumberField => SourceKey;
    }

    /// <summary>
    /// SR-05: what SubDL IS — the seat in the question order and everything that does not depend on the run.
    /// The registry holds this row (one per source); the instance takes it over unchanged.
    /// </summary>
    public static SourceCapabilities Seat { get; } = new SourceCapabilities
    {
        Key = SourceKey,
        DisplayName = "SubDL.com",
        TabName = "SubDL",   // CF-14: label of the tab

        // CF-23: SubDL runs the main search (id test, backfill, HI pool, quota). That used to be
        // a name comparison in the run; `IsMainSearch` says it now. Its FETCH is no special case:
        // like every other source it fetches through its engine and uses the shared archive cache.
        IsMainSearch = true,

        CanUpload = true,
        // CF-24: SubDL appends a follow-up to every upload — only that fetches the final
        // entry number for the handle number. That is why a run WITH SubDL demands the appointment.
        CanPostprocess = true,
        // ST-29: SubDL carries series AND movies.
        ServesSeries = true,
        ServesMovies = true,
        CanReport = true,
        CanHearingImpaired = true,
        // : the API accepts `season_number` without `episode_number` — one question per season.
        SearchTakesSeasonAlone = true,
        CanOfferSeasonPacks = true,
        CanCreateTitle = false,
        CanQuota = true,
        SearchesByImdb = true,
        SearchesByTmdb = true,
        SearchesByName = false,
        SearchesByHash = false,

        // RS-08/SR-23: the site names its limit itself — 500 subtitles per hour. It names no
        // minimum interval; the pacing of the run keeps that (GlobalRateLimiter).
        Pace = new SourcePace(UploadsPerHour: 500, MinCallPauseSeconds: 0),

        // UP-10/UP-36: the language bridge of this source lives in LanguageMapper, not here.
        Language = SourceLanguages.Voice(SourceKey),
    };

    /// <inheritdoc />
    public SourceCapabilities Capabilities { get; }

    /// <inheritdoc />
    public IReadOnlyList<SourceField> Fields => Declared;

    /// <summary>Gets ST-27: the settings this engine read from its file (defaults where nothing is set).</summary>
    public SourceSettings Settings { get; }

    /// <summary>Gets ST-27: the account name from the own file (empty when none is entered).</summary>
    public string Account { get; }

    /// <summary>Gets ST-27: the address from the own file.</summary>
    public string BaseUrl { get; }

    /// <summary>Gets ST-27: prefer season ZIPs (default on).</summary>
    public bool PreferSeasonZip { get; }

    /// <inheritdoc />
    public async Task<SourceSearchAnswer> SearchAsync(SourceSearchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!Settings.IsConfigured)
        {
            // ST-27: the own file does not apply — this source is not configured. The reason
            // is in plain text, without any value from the file.
            return SourceSearchAnswer.Because(SourceFaultInfo.AuthFailed(Settings.Problem));
        }

        if (string.IsNullOrWhiteSpace(request.ImdbId) && string.IsNullOrWhiteSpace(request.TmdbId))
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "SubDL is searched by id — the request names neither an IMDb id nor a TMDb number"));
        }

        if (string.IsNullOrWhiteSpace(_client.ApiKey))
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.AuthFailed("no SubDL API key configured"));
        }

        var sprachen = SourceNeutral.MapLanguages(request.Languages, LanguageMapper.MapToSubdl);
        //  (operator rule 12.12.2026): the HI side is fetched ONLY when the request
        // names it explicitly. Without the marker one fetch with the mixture the source
        // offers stays as it is; `hi=1` and `hi=0` each go out separately. That is why subdl
        // keeps the marker in the key — `SearchSweepsBothHiSides` stays off here.
        List<SubtitleCandidate>? gefunden;
        try
        {
            gefunden = await _client.SearchSubtitlesAsync(
                request.ImdbId,
                request.TmdbId,
                request.Season ?? 0,
                request.Episode ?? 0,
                sprachen.Count == 0 ? null : string.Join(",", sprachen),
                MaxSearchPages,
                ct,

                // ST-26: the search width comes from the request (DL-01) — it is the one setting
                // that limits BOTH search and selection.
                request.EarlyStop,
                request.HearingImpaired).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidOperationException ex)
        {
            // The client throws when the id is missing — that is an access error, not a network error.
            return SourceSearchAnswer.Because(SourceFaultInfo.AuthFailed(ex.Message));
        }
        catch (Exception ex)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.Transient(ex.Message));
        }

        if (gefunden is null)
        {
            // SR-23 (operator finding 05.12.2026, "SubDL also hit the api limit yesterday"): a 429
            // with {"error":"daily_limit"} carries no numbers — no x-ratelimit-*, no
            // retry-after. Until now that became "the search answered nothing usable", i.e. a
            // network error with strikes; the source disappeared without a receipt, the recovery fire did not know
            // "subdl", and the next follow-up run did not ask it at all.
            //
            // The name in the body says: the quota is meant. Ask /api/v2/me once (a
            // single additional call, only in this exceptional case) — if a pot stands at 0 there,
            // the source is COMPLETELY off until its reset (searching without fetching would be pointless), and the
            // reason names the pot. If everything is free, it was incidental overload: strikes as before.
            if (_client.BodyDailyLimit)
            {
                var gelesen = await _client.ReadQuotaAsync(forDownload: true, ct).ConfigureAwait(false);
                var zahlen = _client.Quota;

                // SR-23: `ReadQuotaAsync(forDownload: true)` answers `Spent` only when the
                // DOWNLOAD pot is empty. The operator has however decided that one of the two
                // suffices to switch the source off completely ("Search without download makes no sense").
                // Therefore the state that was read decides here, not the label of the query: if
                // any pot is empty, it is a receipt — otherwise it was incidental overload and stays
                // a strike. Before that the branch "search allowance spent" was unreachable, and a
                // `daily_limit` with an empty search pot ran into the strikes as a network error again.
                if (gelesen != Api.QuotaRead.Unreadable && zahlen != null
                    && (zahlen.SearchExhausted || zahlen.DownloadsExhausted))
                {
                    string topf = zahlen.SearchExhausted
                        ? $"search allowance spent ({zahlen.SearchUsed}/{zahlen.SearchLimit})"
                        : $"download limit spent ({zahlen.DownloadsUsed}/{zahlen.DownloadsLimit})";
                    int? sekunden = SourceNeutral.SecondsUntil(zahlen.ResetAtUtc, _context.Clock);
                    return SourceSearchAnswer.Because(SourceFaultInfo.RateLimited(sekunden, topf));
                }
            }

            return SourceSearchAnswer.Because(SourceFaultInfo.Transient("the search answered nothing usable"));
        }

        var kandidaten = new List<SourceCandidate>(gefunden.Count);
        foreach (SubtitleCandidate c in gefunden)
        {
            // ST-26: no candidate is dropped here. There are two handles: the entry handle
            // (<c>n:</c> + id, the v2 route) and the address handle (<c>u:</c> + address, the
            // archive route via the old address). An entry without an id is NOT gone —
            // it is offered and fetched at its address, exactly as before.
            string griff = !string.IsNullOrWhiteSpace(c.NId)
                ? HandlePrefix + c.NId
                : AddressPrefix + c.Url;

            kandidaten.Add(new SourceCandidate(
                griff,

                // SR-15 (measurement 05.12.2026 on jf-test): the boundary passes the language on in ISO 639-2
                // — like every other source (Subsource, OS, TVST, MST all call
                // SourceNeutral.CandidateLanguage). Here stood the short code of the API ("DE", "EN"),
                // and the run compares candidates with the requested ISO language ("DEU", "ENG"):
                // 17 hits became 0 candidates, every language counted as "not available", and the
                // search was deferred for 7 days. It only became visible when SubDL ran as the
                // only source; before that "0 hit(s)" hid the error.
                SourceNeutral.CandidateLanguage(c.Language),
                c.HearingImpaired,
                c.ReleaseName,
                c.FullSeason || c.UnpackFiles.Count > 0)
            {
                // ST-26: what the run needs for ranking, reporting and booking — filled by the
                // source, neutrally named. EntryId is the mark of the inventory, Address the address
                // of the entry, ReportId the id of the report route.
                Season = c.Season,
                Episode = c.Episode,
                EpisodeFrom = c.EpisodeFrom,
                EpisodeEnd = c.EpisodeEnd,
                Fps = c.Fps,
                Downloads = c.DownloadCount,
                Author = c.Author,
                OriginalName = c.OriginalName,
                EntryId = c.SubdlId,
                Address = c.Url,
                ReportId = c.NId,
                ContainerFileCount = c.UnpackFiles.Count, // CF-17: the count is in the container itself
                Members = c.UnpackFiles
                    .Select(m => new SourceMember(m.Name, m.Season, m.Episode, m.HearingImpaired))
                    .ToList(),
            });
        }

        // ST-27: "prefer season zips" is a property of THIS source. A container is requested,
        // the switch is on and the source has offered season ZIPs: they come first,
        // the order of the others stays the order of the source (stable sort).
        if (PreferSeasonZip && request.WantsPack && kandidaten.Any(k => k.IsPack))
        {
            kandidaten = kandidaten.OrderByDescending(k => k.IsPack).ToList();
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

        // ST-26: the address handle fetches from the archive that lies behind ITS address (ST-04/DL-10)
        // — the same cache, the same route as the entry handle.
        if (request.Handle.StartsWith(AddressPrefix, StringComparison.Ordinal))
        {
            string adresse = request.Handle[AddressPrefix.Length..];
            try
            {
                byte[]? mitglied = await _client
                    .ExtractArchiveMemberAsync(adresse, request.MemberName, ct, _ablage).ConfigureAwait(false);
                return mitglied is { Length: > 0 } mitgliedInhalt
                    ? new SourceFetchAnswer(
                        mitgliedInhalt,
                        request.MemberName ?? string.Empty,
                        adresse,
                        SourceNeutral.ContentHash(mitgliedInhalt))
                    : SourceFetchAnswer.Because(SourceFaultInfo.NotFound("the archive delivered no such member"));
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

        string nId = request.Handle.StartsWith(HandlePrefix, StringComparison.Ordinal)
            ? request.Handle[HandlePrefix.Length..]
            : request.Handle;

        if (string.IsNullOrWhiteSpace(nId))
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("no entry id"));
        }

        DownloadOutcome outcome;
        try
        {
            outcome = await _client.DownloadV2FileAsync(
                nId, ct, request.Season, request.Episode ?? 0, request.MemberName, _ablage)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.Transient(ex.Message));
        }

        if (!outcome.HasContent || outcome.Content is not { Length: > 0 } inhalt)
        {
            // ST-26: the status of the source travels along — a genuine 200 without content (GenuineEmpty) is
            // something else than a refusal, and the run repeats exactly that case (DL-16).
            return SourceFetchAnswer.Because(
                SourceNeutral.FaultForStatus(outcome.Status, _client.RateLimitResetUtc, _context.Clock)
                ?? SourceFaultInfo.NotFound(outcome.Label)) with { Status = outcome.Status };
        }

        // ST-26: the name the source states — and NO invented one when it states none. A
        // "<id>.srt" from our hand would otherwise end up as a file name in a report to the source.
        string name = outcome.Member ?? string.Empty;

        return new SourceFetchAnswer(inhalt, name, nId, SourceNeutral.ContentHash(inhalt))
        {
            Status = outcome.Status,
            // : if the archive was already on disk ("v2-…", written 0.0 h ago), that was no
            // fetch. The marker arises in the client and was lost here — one and the same
            // season pack then appeared five times as a download in the statistics.
            ServedFromCache = outcome.ServedFromCache,
        };
    }

    /// <inheritdoc />
    public async Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // SR-14: this source finds its title via IMDb/TMDb (TM-15/TM-14) — there is nothing
        // to create. The title question is answered without holding up the sending: `CanCreateTitle`
        // is false for it, so whoever asks it with EnsureTitle gets an honest no.
        SourceTitleAnswer titel = request.EnsureTitle
            ? new SourceTitleAnswer(
                SourceTitleState.NotAskable,
                Reason: "SubDL finds titles by their ids — there is nothing to create")
            : SourceTitleAnswer.NotAsked;

        string sprache = LanguageMapper.MapToSubdl(request.Language) ?? string.Empty;
        if (sprache.Length == 0)
        {
            return SourceSendAnswer.Rejected("language unknown to SubDL: " + request.Language) with { Title = titel };
        }

        if (!request.AsPack && request.Bytes.Length == 0)
        {
            return SourceSendAnswer.Rejected("no bytes to send") with { Title = titel };
        }

        if (request.AsPack && request.Members.Count == 0)
        {
            return SourceSendAnswer.Rejected("no files to send") with { Title = titel };
        }



        try
        {
            UploadResult ergebnis = request.AsPack
                ? await SendPackAsync(request, sprache, ct).ConfigureAwait(false)
                : await _client.UploadSubtitleAsync(
                    Encoding.UTF8.GetString(request.Bytes),
                    request.FileName,
                    sprache,
                    request.ReleaseName,

                    // ST-26: the quality and the frame rate are statements of the RUN — it read them from the
                    // release name (TM-09/TM-09) and passes them over with the task. One guessed
                    // here would be worse than none.
                    request.Quality,
                    request.Target.ImdbId,
                    request.Target.TmdbId,
                    request.Target.IsSeries,
                    request.Target.Season ?? 0,
                    request.Target.Episode,
                    ct,
                    request.HearingImpaired,
                    Framerate(request)).ConfigureAwait(false);

            return Verdict(ergebnis) with { Title = titel };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Network: no verdict of the source, but not "busy" either — Failed (ST-35).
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
                .ReportBrokenSubtitleAsync(request.RemoteId, Category(request.Kind), request.Text, ct)
                .ConfigureAwait(false);

            return ReportVerdict(ergebnis);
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
    /// DL-16: the four categories of the site, from the neutral kind of the defect. The site knows the
    /// words <c>not_a_subtitle</c>, <c>wrong_release_info</c>, <c>other</c> (and <c>stolen</c>, which
    /// this run never uses).
    /// </summary>
    /// <param name="kind">The neutral kind.</param>
    /// <returns>The category of the site.</returns>
    private static string Category(SourceReportKind kind) => kind switch
    {
        SourceReportKind.Missing => "not_a_subtitle",
        SourceReportKind.Unplayable => "not_a_subtitle",
        SourceReportKind.WrongContent => "wrong_release_info",
        SourceReportKind.WrongLanguage => "wrong_release_info",
        _ => "other",
    };

    /// <summary>The container: one call, the members as files.</summary>
    /// <param name="request">The submission.</param>
    /// <param name="sprache">The language code of the site.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The verdict of the client.</returns>
    private Task<UploadResult> SendPackAsync(SourceSendRequest request, string sprache, CancellationToken ct)
    {
        var dateien = request.Members
            .Select(m => (m.FileName, Encoding.UTF8.GetString(m.Bytes)))
            .ToList();

        int von = request.Members.Count == 0 ? request.Target.Episode ?? 0 : request.Members.Min(m => m.Episode);
        int bis = request.Members.Count == 0 ? request.Target.Episode ?? 0 : request.Members.Max(m => m.Episode);

        // ST-26: the release names of ALL episodes travel along (the field is a list) — the run
        // assembled them from its members. If the list is missing, the single name of the container applies.
        IReadOnlyList<string> releases = request.Releases.Count > 0
            ? request.Releases
            : new[] { request.ReleaseName };

        return _client.UploadSeasonPackAsync(
            dateien,
            request.ReleaseName,
            sprache,
            releases,
            request.Quality,
            request.Target.ImdbId,
            request.Target.TmdbId,
            request.Target.Season ?? 0,
            von,
            bis,
            ct,
            request.HearingImpaired,
            Framerate(request));
    }

    /// <summary>
    /// ST-26: the frame-rate code of the task, or SubDL's documented default <c>0</c>
    /// ("unknown", TM-09), when the run knows none — the same value the run previously passed
    /// in itself.
    /// </summary>
    /// <param name="request">The submission.</param>
    /// <returns>The code.</returns>
    private static string Framerate(SourceSendRequest request)
        => string.IsNullOrEmpty(request.Framerate) ? "0" : request.Framerate;

    /// <summary>
    /// ST-35: the verdict of the client into the ONE outcome of the boundary — measured on the real
    /// behaviour of the source: <c>{"success": true}</c> means accepted, <c>already-uploaded</c> and
    /// "duplicate upload: identical file already published" mean rejected (in the wording of the source),
    /// a 429 or the hourly cap means busy (with the reset time, when the client knows it),
    /// and everything unanswered — timeout, network, abort — means failed.
    /// </summary>
    /// <param name="ergebnis">The result of the upload.</param>
    /// <returns>The answer of the boundary.</returns>
    private SourceSendAnswer Verdict(UploadResult ergebnis)
        => Translate(ergebnis, _client.RateLimitResetUtc, _context.Clock);

    /// <summary>
    /// ST-35: the translation itself — as a pure function, so that it is checkable without a network. It is
    /// the ONLY place where the answer of the SubDL client becomes an outcome of the boundary.
    /// </summary>
    /// <param name="ergebnis">The result of the upload.</param>
    /// <param name="resetUtc">The reset time of the source, when it named one.</param>
    /// <param name="clock">The timer of the run.</param>
    /// <returns>The answer of the boundary.</returns>
    public static SourceSendAnswer Translate(UploadResult ergebnis, DateTime? resetUtc, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(ergebnis);

        if (ergebnis.Ok || ergebnis.SourceAccepted)
        {
            return SourceSendAnswer.Accepted(ergebnis.SourceId, ergebnis.Reason);
        }

        // "temporarily not possible" is an outcome, not a side field: 429 and the hourly cap
        // arrive here, and the waiting time sits ON THE OUTCOME.
        if (ergebnis.TemporarilyBusy)
        {
            return SourceSendAnswer.Busy(SourceNeutral.SecondsUntil(resetUtc, clock), ergebnis.Reason);
        }

        // Nobody answered (timeout, network, abort): no verdict about the subtitle.
        if (ergebnis.Unanswered)
        {
            return SourceSendAnswer.Failed(ergebnis.Reason);
        }

        // There is a decision. The plain text of the source wins over our short reason.
        return SourceSendAnswer.Rejected(ergebnis.SourceText ?? ergebnis.Reason ?? "refused");
    }

    /// <summary>
    /// ST-35: the same for the report — the client knows three outcomes, the boundary four, and
    /// "busy" means the same here and there.
    /// </summary>
    /// <param name="ergebnis">The result of the report including reason (SR-33).</param>
    /// <returns>The answer of the boundary.</returns>
    private SourceReportAnswer ReportVerdict(ScribeReportResult ergebnis)
        => TranslateReport(ergebnis, _client.RateLimitResetUtc, _context.Clock);

    /// <summary>
    /// ST-35: the translation of a report, as a pure function (checkable without a network).
    /// </summary>
    /// <param name="ergebnis">The result of the report.</param>
    /// <param name="resetUtc">The reset time of the source, when it named one.</param>
    /// <param name="clock">The timer of the run.</param>
    /// <returns>The answer of the boundary.</returns>
    public static SourceReportAnswer TranslateReport(ScribeReportResult ergebnis, DateTime? resetUtc, TimeProvider clock)
        => ergebnis.Outcome switch
        {
            ScribeReportOutcome.Accepted => SourceReportAnswer.Accepted(),
            ScribeReportOutcome.Busy => SourceReportAnswer.Busy(
                SourceNeutral.SecondsUntil(resetUtc, clock), ergebnis.Detail ?? "HTTP 429"),

            // SR-33: the reason comes from the attempt itself — status, body or the hint that
            // nothing was sent at all. The blanket sentence "the source did not confirm" claimed
            // a refusal even when the call never went out.
            _ => SourceReportAnswer.Failed(ergebnis.Detail ?? "the source did not confirm the report"),
        };
}
