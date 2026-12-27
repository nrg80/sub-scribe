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
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Os;

/// <summary>
/// The fourth source behind the boundary: OpenSubtitles.com over its REST interface. Thin adapter
/// on <see cref="OpenSubtitlesClient"/> — the same four orders as the three other engines, the same
/// boundary, no HttpClient of its own (it comes from the <see cref="SourceEngineContext"/>).
/// <para>
/// WHAT THIS SOURCE DOES DIFFERENTLY FROM THE THREE OTHERS. It is found via IDENTIFIERS and not via
/// a name: <c>imdb_id</c> (without <c>tt</c>), <c>tmdb_id</c>, <c>parent_imdb_id</c> for series and
/// <c>moviehash</c> for a concrete video file — all four measured on 29.11.2026. The name search
/// (<c>query</c> + <c>year</c>) works as well, but is the last way because it guesses. It carries films AND
/// series, it carries no season pack (the interface knows none), it has no report path (the
/// probe on <c>/subtitles/{id}/report</c> and <c>/rate</c> answered 404), and it has a
/// daily quota (20 fetches, VIP 1000, reset 00:00 UTC).
/// </para>
/// <para>
/// THE HANDLE IS TWO-PART because the source carries two identifiers: the set identifier
/// (<c>data[].id</c>, the provenance in the inventory) and the file identifier
/// (<c>data[].attributes.files[0].file_id</c>, the only one that <c>POST /download</c> redeems). The
/// handle carries both — <c>f:&lt;file_id&gt;:&lt;set_id&gt;</c> —, so that the fetch does not have to guess and
/// the answer still reports the set identifier as <c>reference</c>.
/// <para>
/// ONE REQUEST PER QUERY FORM, WITH THE WHOLE LIST (F-M1188). Every query carries the languages as
/// one comma list: <c>languages=en,de</c> answered 8 rows (7 English, 1 German) where
/// <c>languages=en</c> alone answered 7 (measured 27.12.2026). A second target language therefore
/// costs no second request.
/// </para>
/// </summary>
public sealed class OsEngine : ISourceEngine
{
    /// <summary>The key of this source — the same value that the inventory carries.</summary>
    public const string SourceKey = "os";

    /// <summary>The handle carries its provenance: <c>f:</c> + file identifier + <c>:</c> + set identifier.</summary>
    private const string HandlePrefix = "f:";

    /// <summary>F-M691: the upload switch in the own file of this source.</summary>
    public const string FieldUploadEnabled = SourceSwitches.UploadField;

    /// <summary>F-M691: the download switch in the own file of this source.</summary>
    public const string FieldDownloadEnabled = SourceSwitches.DownloadField;

    /// <summary>F-M683: the key of the consumer key (<c>Api-Key</c>) in the own file.</summary>
    public const string FieldApiKey = "apiKey";

    /// <summary>F-M694: the key of the account name in the own file.</summary>
    public const string FieldAccount = "account";

    /// <summary>F-M694: the key of the account password in the own file.</summary>
    public const string FieldPassword = "password";

    /// <summary>
    /// The key of the switch "allow machine-translated subtitles" in the own file.
    /// It maps the documented search setting <c>ai_translated</c> (the site's default:
    /// <c>include</c>) — here with default OFF, because the plugin setting answers the same question for SubDL
    /// already with OFF: what the operator switches off there should not come in via a second
    /// source.
    /// </summary>
    public const string FieldAllowAiTranslatedSubs = "allowAiTranslatedSubs";

    /// <summary>
    /// The fields that THIS source declares. The consumer key is required — without it
    /// the interface answers no request —, account and password are the access that lifts the quota from
    /// 5 to 20 fetches a day and makes the submission possible at all. The address is NO field: it
    /// stands as a constant in the client of this build (the same decision as with the two other
    /// sites without an address field).
    /// </summary>
    public static IReadOnlyList<SourceField> Declared { get; } = new SourceField[]
    {
        new(FieldUploadEnabled, "Upload", SourceFieldKind.Switch, Default: "false", Group: SourceField.Badges,
            Help: null),
        new(FieldDownloadEnabled, "Download", SourceFieldKind.Switch, Default: "true", Group: SourceField.Badges,
            Help: null),
        new(FieldApiKey, "API key", SourceFieldKind.Secret, Default: string.Empty, Required: true,
            Help: "Key from opensubtitles.com; it must be cleared for upload first.",
            HelpUrl: "https://www.opensubtitles.com/en/consumers", HelpLink: "opensubtitles.com"),
        new(FieldAccount, "Username", SourceFieldKind.Text,
            Help: "Login of the opensubtitles.com account.",
            VisibleWhen: new SourceFieldVisibility(FieldApiKey, "set")),
        new(FieldPassword, "Password", SourceFieldKind.Secret,
            Help: null,
            VisibleWhen: new SourceFieldVisibility(FieldApiKey, "set")),

        // The documented search setting `ai_translated` as a switch of this source. Default OFF
        // (the site itself has `include`) — the same answer that the plugin setting gives for SubDL.
        new(FieldAllowAiTranslatedSubs, "Allow AI translated subs", SourceFieldKind.Switch,
            Default: "false", Group: SourceField.Badges, Help: null),
    };

    private readonly OpenSubtitlesClient _client;
    private readonly SourceEngineContext _context;

    /// <summary>
    /// Initializes a new instance of the <see cref="OsEngine"/> class.
    /// </summary>
    /// <param name="context">What the plugin hands over (HttpClient, logger, clock, data folder).</param>
    /// <param name="settings">F-M683: the settings from the own file of this source.</param>
    public OsEngine(SourceEngineContext context, SourceSettings? settings = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        Settings = settings ?? SourceSettings.Empty(SourceKey, Declared);

        // The client is built with the RIGHT HttpClient (boundary rule b) and carries the access from the
        // own file — set in exactly one place, so that search, fetch, submission and self-report
        // do not get three truths about the same access.
        _client = new OpenSubtitlesClient(context.Http, context.Clock)
        {
            ApiKey = Settings.Secret(FieldApiKey),
            Username = Settings.Text(FieldAccount),
            Password = Settings.Secret(FieldPassword),
        };

        // F-M814: the run passes its debug channel into the context, the engine attaches it to the client —
        // the same place where the three other clients get their `DebugTrace += OnApiTrace`. If
        // the channel is missing (status query, test rig), the subscription stays off and it costs no line.
        if (context.Trace is not null)
        {
            _client.DebugTrace += context.Trace;
        }

        // F-M866: the own self-report — the status of the last search answer, so that an empty
        // answer counts as an answer and not as a system fault.
        Capabilities = Seat with { Diagnostics = new OsDiagnostics(_client) };
    }

    /// <summary>
    /// F-M866: the self-report of this source about its own path; the run only sees the
    /// interface. What the source does not carry stays empty (0 or null).
    /// </summary>
    private sealed class OsDiagnostics : ISourceDiagnostics
    {
        private readonly OpenSubtitlesClient _client;

        public OsDiagnostics(OpenSubtitlesClient client) => _client = client;

        public int LastStatus => _client.LastStatus;

        public int FormatRejected => 0;

        public string? ContainerError => null;

        public string? ResolvedMediaNumber => null;

        public string MediaNumberField => SourceKey;
    }

    /// <summary>
    /// F-M768: what opensubtitles.com IS — a session of its own (no family), for films AND series, with
    /// quota, without follow-up, without a report path, without a season container.
    /// F-M769: <see cref="SourceCapabilities.SendsMediaHash"/> is its peculiarity — it assigns a submission
    /// via the hash of the video file and its size to a file.
    /// </summary>
    public static SourceCapabilities Seat { get; } = new SourceCapabilities
    {
        Key = SourceKey,
        DisplayName = "OpenSubtitles.com",
        TabName = "opensubtitles",   // Betreiberansage 30.11.2026: im Reiter ausgeschrieben
        ShortName = "os",

        // THE SUBMISSION IS A BETA RISK, and explicitly so: the official documentation of the
        // source carries NO upload endpoint (neither in the API reference nor in the OpenAPI file,
        // read 29.11.2026) — the route is measured (201), but not promised.
        //
        // F-M810 (measured 29.11.2026, corrects an earlier reading): the entry DOES arrive — a file
        // submitted on 16.08.2026 was findable again via its moviehash and via parent_imdb_id+season+episode
        // (entry 11822640, feature_id 1048273, episode "Into the Abyss"). What is missing
        // is the ASSIGNMENT: uploader = "Anonymous", uploader_id = null — so no list of its own, no
        // credit, no rank. The capability stands because the operator wants parity with the upload scripts;
        // the switch in sources/os.json is OFF by default. Whoever turns it on submits without
        // getting anything back.
        CanUpload = true,

        // No follow-up: the source names no submission identifier for a submission that one could look up
        // later. What cannot be looked up is no follow-up.
        CanPostprocess = false,

        // No report path: /subtitles/{id}/report and /subtitles/{id}/rate answer 404 (measured).
        CanReport = false,

        // hearing_impaired is a field of the search AND a field of the submission (measured).
        CanHearingImpaired = true,

        // F-M996: the search names no HI trait, it delivers both sides and marks each hit
        // (measured: `hearing_impaired` stands in the attribute of the entry, not in the query).
        SearchSweepsBothHiSides = true,

        // F-M809: /download accepts in_fps and out_fps and converts on the server
        // (documented in the OpenAPI file; the fields have stood there since the first export). Thereby
        // a candidate at 25 fps for a file at 23.976 fps is no longer an exclusion but a
        // job — the three legacy sources cannot do that and keep discarding.
        CanConvertFramerate = true,

        // The interface knows no season containers: the search delivers per episode, the submission
        // takes one file. So neither capability nor slot.
        CanOfferSeasonPacks = false,
        CanSeasonPacks = false,
        TakesPrebuiltPack = false,

        // Titles are found via identifiers; the interface has no way to create one.
        CanCreateTitle = false,

        // F-M625: 20 fetches a day (VIP 1000), reset 00:00 UTC — measured on /infos/user.
        CanQuota = true,

        ServesSeries = true,
        ServesMovies = true,

        SendsMediaHash = true,   // F-M769: moviehash + moviebytesize bei der Abgabe

        // F-M769: the fourth source has NO legacy client of this build — it hangs in the endpoint catalogue
        // on the general engine endpoint. Until step B merges the legacy endpoints, that is the one
        // line where this difference stands (and not a name comparison in the flow).
        UsesEngineEndpoint = true,

        // Measured on 29.11.2026: imdb_id 7 hits (Hook DE), tmdb_id 4, query+year 9,
        // moviehash 1 (real file), parent_imdb_id+season+episode 1.
        SearchesByImdb = true,
        SearchesByTmdb = true,
        SearchesByName = true,
        SearchesByHash = true,

        // The source names no pacing limit for requests in its documentation; none is invented.
        Pace = new SourcePace(),

        Language = SourceLanguages.Voice(SourceKey),
    };

    /// <inheritdoc />
    public SourceCapabilities Capabilities { get; }

    /// <inheritdoc />
    public IReadOnlyList<SourceField> Fields => Declared;

    /// <summary>Gets F-M683: the settings that this engine has read from its file.</summary>
    public SourceSettings Settings { get; }

    /// <summary>Gets the client of this source — for tests and the self-report.</summary>
    public OpenSubtitlesClient Client => _client;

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
                "opensubtitles.com needs an API key — the source carries none"));
        }

        // F-M1159 (operator order 25.12.2026): no anonymous search, no free five a day. The source is
        // usable with an API key AND an account — anything else asks a service that would answer with
        // a quota of five and no account behind it.
        if (!_client.HasCredentials)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "opensubtitles.com needs an API key AND a login — the source carries no account"));
        }

        if (request.WantsPack)
        {
            // The source carries no containers; a pack order is not a question here but a no.
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "opensubtitles.com keeps no season containers"));
        }

        // The languages of the request in the site's spelling. If it does not carry a language, it
        // drops out — that is a result and not an error (as with the other engines).
        IReadOnlyList<string> sprachen = SourceNeutral.MapLanguages(request.Languages, OsLanguages.ToSite);
        if (request.Languages.Count > 0 && sprachen.Count == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "opensubtitles.com knows none of the requested languages"));
        }

        string imdb = DigitsOf(request.ImdbId);
        string tmdb = DigitsOf(request.TmdbId);
        string? hash = LooksLikeMovieHash(request.OsHash) ? request.OsHash!.Trim().ToLowerInvariant() : null;

        var fragen = new List<OsQuery>();
        if (request.IsSeries)
        {
            // F-M826 (operator question 30.11.2026: "Why do we have no hash search for series at os?
            // Ladder: hash, imdb, tmdb, name?"): the file hash was passed along with EVERY request
            // (`osHash: mediaHash` in the flow), but only asked in the film branch — with an episode
            // the same hash identifies the episode file just as well. It now stands first for both media kinds.
            // What is measured: the source accepts `moviehash` and asks without `type`;
            // a real episode hash was not available here (the test library carries only synthetic
            // files), so the hit for series is NOT measured.
            if (hash is not null)
            {
                fragen.Add(new OsQuery(OsSearchBy.MovieHash, hash, Languages: sprachen));
            }

            // Measured: the IMDb identifier of the EPISODE alone delivers its entries (1 for DE, 5 for EN),
            // WITH season_number/episode_number next to it it delivers 0. So first the episode without filter ...
            if (imdb.Length > 0)
            {
                fragen.Add(new OsQuery(OsSearchBy.Imdb, imdb, Series: true, Languages: sprachen));
            }
            else if (tmdb.Length > 0)
            {
                // F-M825 (operator order 30.11.2026: "Then build in a fallback"): the series path knew
                // ONLY the IMDb identifier and fell back to the name without it. Measured on 30.11.2026 on
                // Breaking Bad (TMDb 1396): `tmdb_id` with `type=episode` and season/episode delivers the
                // entries of the series (37 for DE) — the identifier of the SERIES is a valid search key,
                // exactly like parent_imdb_id. The source does NOT filter season and episode along (the same
                // 37 hits for S01E01 as for the series alone); the path below throws away what names
                // another episode.
                fragen.Add(new OsQuery(
                    OsSearchBy.Tmdb, tmdb, Series: true,
                    Season: request.Season, Episode: request.Episode, Languages: sprachen));
            }
            else if (!string.IsNullOrWhiteSpace(request.Name))
            {
                // Without an identifier the name remains with season and episode (measured: 3 hits for S01E01).
                fragen.Add(new OsQuery(
                    OsSearchBy.Name, request.Name, Series: true,
                    Season: request.Season, Episode: request.Episode, Languages: sprachen));
            }
        }
        else
        {
            // A file hash is the most precise question that this source knows — it identifies the
            // video file and not only the film.
            if (hash is not null)
            {
                fragen.Add(new OsQuery(OsSearchBy.MovieHash, hash, Languages: sprachen));
            }

            if (imdb.Length > 0)
            {
                fragen.Add(new OsQuery(OsSearchBy.Imdb, imdb, Languages: sprachen));
            }
            else if (tmdb.Length > 0)
            {
                fragen.Add(new OsQuery(OsSearchBy.Tmdb, tmdb, Languages: sprachen));
            }
            else if (!string.IsNullOrWhiteSpace(request.Name))
            {
                fragen.Add(new OsQuery(
                    OsSearchBy.Name, request.Name, Year: request.Year, Languages: sprachen));
            }
        }

        if (fragen.Count == 0)
        {
            return SourceSearchAnswer.Because(SourceFaultInfo.NoSearchBase(
                "opensubtitles.com is searched by id, hash or name — the request carries none"));
        }

        // The documented search setting `ai_translated` (the site's default: include). What the
        // operator switches off for SubDL does not come in here either: the switch of this source
        // stands with default OFF, then `exclude` goes out. It applies to EVERY question of this request.
        string aiFilter = Settings.Switch(FieldAllowAiTranslatedSubs) ? "include" : "exclude";
        fragen = fragen.Select(frage => frage with { AiTranslated = aiFilter }).ToList();

        Ask erste = await AskAsync(fragen, ct).ConfigureAwait(false);
        if (erste.Fatal)
        {
            return SourceSearchAnswer.Because(erste.Fault!);
        }

        var treffer = new List<OsHit>(erste.Hits);
        SourceFaultInfo? fehler = erste.Fault;

        // THE SERIES PATH IN TWO STAGES, because the request carries only ONE IMDb identifier and nobody says whether it is
        // the one of the episode or the one of the series:
        //   1. the episode identifier delivers entries, and their feature_details name parent_imdb_id — the
        //      identifier of the series. That is how the second way can be set up (measured: 6 instead of 5 hits, because
        //      parent_imdb_id + season + episode finds more entries than the episode identifier alone).
        //   2. If the episode identifier delivers NOTHING, the incoming identifier can be the one of the series — then
        //      it is tried directly as parent_imdb_id.
        if (request.IsSeries && (imdb.Length > 0 || tmdb.Length > 0) && request.Season is > 0 && request.Episode is > 0)
        {
            string? eltern = treffer
                .Select(t => t.ParentImdbId)
                .FirstOrDefault(kennung => kennung.Length > 0);
            eltern ??= treffer.Count == 0 && imdb.Length > 0 ? imdb : null;

            if (eltern is not null)
            {
                Ask zweite = await AskAsync(
                    new[]
                    {
                        new OsQuery(
                            OsSearchBy.ParentImdb, eltern, Series: true,
                            Season: request.Season, Episode: request.Episode, Languages: sprachen),
                    },
                    ct).ConfigureAwait(false);

                if (zweite.Fatal)
                {
                    return SourceSearchAnswer.Because(zweite.Fault!);
                }

                treffer.AddRange(zweite.Hits);
                fehler ??= zweite.Fault;
            }
        }

        // F-M825: the TMDb way asks the SERIES, and the source does not filter season and episode along
        // (measured: 37 hits for S01E01, first hit S01E07). An entry that names an OTHER episode
        // is not this episode — it drops out here. If an entry knows nothing, it stays:
        // only what contradicts itself is filtered.
        if (request.IsSeries && request.Season is > 0 && request.Episode is > 0)
        {
            int vorher = treffer.Count;
            treffer = treffer
                .Where(t => t.Season is not > 0 || t.Episode is not > 0
                    || (t.Season == request.Season && t.Episode == request.Episode))
                .ToList();
            if (treffer.Count != vorher)
            {
                _context.Trace?.Invoke(
                    "opensubtitles.com: "
                    + request.Name
                    + " — " + (vorher - treffer.Count).ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + " Eintrag/Eintraege einer anderen Folge aussortiert (S"
                    + request.Season?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + "E" + request.Episode?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + " bleibt)");
            }
        }

        var kandidaten = new List<SourceCandidate>();
        var gesehen = new HashSet<string>(StringComparer.Ordinal);
        foreach (OsHit t in treffer)
        {
            // The entry can appear in two fetches (episode and series path) — the set identifier is
            // its identity.
            if (t.SrtId.Length > 0 && !gesehen.Add(t.SrtId))
            {
                continue;
            }

            string release = t.Release.Length > 0 ? t.Release : t.FileName;
            kandidaten.Add(new SourceCandidate(
                HandlePrefix + t.FileId + ":" + t.SrtId,
                SourceNeutral.CandidateLanguage(t.Language, OsLanguages.FromSite),
                t.HearingImpaired,
                release,
                false)
            {
                Season = t.Season,
                Episode = t.Episode,
                Fps = t.Fps,
                Downloads = t.Downloads,
                Author = t.Uploader,
                OriginalName = t.FileName.Length > 0 ? t.FileName : null,
                EntryId = t.SrtId,

                // F-M808: the ADDRESS is the page of the entry, not its identifier. Here stood the
                // set identifier, and because the flow used the address as a handle, it fetched a
                // foreign file with it (measured: 8077308 → "Sanford and Son", 647 cues, Croatian, instead of
                // "dir com" with 1861 cues, German). A wrong address now fails loudly (406)
                // instead of silently delivering another film.
                Address = t.SrtId.Length > 0
                    ? "https://www.opensubtitles.com/en/subtitles/" + t.SrtId
                    : null,
                ReportId = null,
            });
        }

        if (kandidaten.Count == 0)
        {
            // Without a hit the statement is: the source has nothing for this question. The last error, if
            // there was one, is the better report than an empty "nothing".
            return fehler is null
                ? new SourceSearchAnswer(Array.Empty<SourceCandidate>())
                : SourceSearchAnswer.Because(fehler);
        }

        return new SourceSearchAnswer(kandidaten);
    }

    /// <summary>
    /// Poses a series of questions and collects the hits. An error that settles the whole request
    /// (login, quota, throttling) is reported as <see cref="Ask.Fatal"/> — then further
    /// fetches of the same request are pointless.
    /// </summary>
    /// <param name="fragen">The questions, in the order in which they are asked.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The hits of all questions, the last error and whether it ends the request.</returns>
    private async Task<Ask> AskAsync(IReadOnlyList<OsQuery> fragen, CancellationToken ct)
    {
        var treffer = new List<OsHit>();
        SourceFaultInfo? fehler = null;

        foreach (OsQuery frage in fragen)
        {
            OsSearchPage seite;
            try
            {
                seite = await _client.SearchAsync(frage, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                fehler = SourceFaultInfo.Transient(ex.Message);
                continue;
            }

            if (!seite.Ok)
            {
                SourceFaultInfo grund = Fault(seite.Status, seite.ResetUtc, seite.Reason);
                fehler = grund;
                if (grund.Kind is SourceFault.AuthFailed or SourceFault.RateLimited)
                {
                    // Login, quota or throttling: the next question fails the same way.
                    return new Ask(treffer, grund, Fatal: true);
                }

                continue;
            }

            treffer.AddRange(seite.Hits);
        }

        return new Ask(treffer, fehler, Fatal: false);
    }

    /// <inheritdoc />
    public async Task<SourceFetchAnswer> FetchAsync(SourceFetchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        (string dateiId, string satzId) = ParseHandle(request.Handle);
        if (dateiId.Length == 0)
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.NotFound("no usable handle of this source"));
        }

        if (_client.ApiKey.Length == 0)
        {
            return SourceFetchAnswer.Because(SourceFaultInfo.AuthFailed(
                "opensubtitles.com needs an API key — the source carries none"));
        }

        // F-M980 (operator order 12.12.2026: "we cache everything … everything we download"):
        // ask the shelf first. A hit costs NO fetch — and thereby no unit of the
        // daily quota. The key names the file itself (file_id), not the page: the
        // source delivers one body per file, and two files must not share a row.
        string cacheKey = "os-" + dateiId;
        if (_context.ArchiveCache is { } ablage
            && ablage.TryGetBody(cacheKey, out byte[]? ausAblage, out int subsInAblage)
            && ausAblage is { Length: > 0 })
        {
            _context.Trace?.Invoke(
                $"[Sub Scribe-Cache] hit \"{cacheKey}\" — {ausAblage.Length} B, {subsInAblage} subtitle(s), no request spent (F-M980)");
            return new SourceFetchAnswer(
                ausAblage,
                "os-" + dateiId + ".srt",
                satzId.Length > 0 ? satzId : dateiId,
                SourceNeutral.ContentHash(ausAblage))
            {
                Status = 200,
                ServedFromCache = true,
            };
        }

        try
        {
            // MEASURED: the file identifier MUST stand here. With the set identifier the source
            // also answers 200 with a valid SRT, deducts the quota and delivers a completely foreign
            // subtitle — the error looks like a success.
            // F-M809: the conversion stands in the order (only sources with this capability get it
            // filled in). Without it the fetch goes out unchanged.
            OsTicket ticket = await _client
                .DownloadAsync(dateiId, request.InFps, request.OutFps, ct)
                .ConfigureAwait(false);
            if (!ticket.Ok)
            {
                return SourceFetchAnswer.Because(Fault(ticket.Status, ticket.ResetUtc, ticket.Reason))
                    with { Status = ticket.Status };
            }

            byte[] bytes = await _client.FetchAsync(ticket.Link, ct).ConfigureAwait(false);
            if (bytes.Length == 0)
            {
                return SourceFetchAnswer.Because(Fault(_client.LastStatus, ticket.ResetUtc, null))
                    with { Status = _client.LastStatus };
            }

            string name = ticket.FileName.Length > 0
                ? ticket.FileName
                : "os-" + dateiId + ".srt";

            // F-M980: the body moves into the shelf — even a single SRT, which is packed into
            // a one-entry container for that. Next time the same file costs
            // neither a fetch nor quota.
            _context.ArchiveCache?.PutBody(cacheKey, bytes, name, request.Language);

            return new SourceFetchAnswer(bytes, name, satzId.Length > 0 ? satzId : dateiId,
                SourceNeutral.ContentHash(bytes))
            {
                Status = _client.LastStatus,
            };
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

    /// <inheritdoc />
    public async Task<SourceSendAnswer> SendAsync(SourceSendRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        SourceTitleAnswer titel = request.EnsureTitle
            ? new SourceTitleAnswer(
                SourceTitleState.NotAskable, null,
                "opensubtitles.com files a subtitle under an id — there is no title to create")
            : SourceTitleAnswer.NotAsked;

        if (request.AsPack)
        {
            return SourceSendAnswer.Rejected("opensubtitles.com takes no season containers") with { Title = titel };
        }

        if (request.Bytes.Length == 0)
        {
            return SourceSendAnswer.Rejected("no bytes to send") with { Title = titel };
        }

        string? sprache = OsLanguages.UploadCode(request.Language);
        if (sprache is null)
        {
            return SourceSendAnswer.Rejected("language unknown to opensubtitles.com: " + request.Language)
                with { Title = titel };
        }

        string imdb = DigitsOf(request.Target.ImdbId);
        if (imdb.Length == 0)
        {
            return SourceSendAnswer.Rejected(
                "opensubtitles.com files a subtitle under an IMDb id — the target names none")
                with { Title = titel };
        }

        // WHAT THE BOUNDARY CARRIES: the submission requires the hash and the size of the VIDEO FILE
        // (moviehash, moviebytesize). Both stand in the order (MediaHash/MediaBytes) and
        // are only passed on here. If one is missing, it does NOT go out guessed (the hash only
        // when it has the shape of an OpenSubtitles hash): then the source assigns the entry to no
        // film — as before.
        OsUpload abgabe = BuildUpload(request, sprache, imdb);

        if (request.DryRun)
        {
            // A dry run builds what it would send and sends nothing. It is NO verdict about
            // the matter — therefore it fails here instead of reporting "accepted".
            return SourceSendAnswer.Failed("dry run — the payload was built and not sent") with { Title = titel };
        }

        try
        {
            OsUploadResult ergebnis = await _client.UploadAsync(abgabe, ct).ConfigureAwait(false);
            return Translate(ergebnis) with { Title = titel };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return SourceSendAnswer.Failed(ex.Message) with { Title = titel };
        }
    }

    /// <summary>
    /// Builds the submission from the order — the ONE place where the fields of the boundary are mapped
    /// onto the fields of the site. It is public because exactly here the two fields
    /// arrive that only THIS source reads (<see cref="SourceSendRequest.MediaHash"/>,
    /// <see cref="SourceSendRequest.MediaBytes"/>), and because a test must see the result without
    /// sending a submission.
    /// <para>
    /// The hash goes out only when it has the shape of an OpenSubtitles hash (16 hex characters) —
    /// our own inventory hash is no such hash. The size goes along when it is known
    /// (&gt; 0). What is missing stays <c>null</c>: the route accepts that and assigns the entry to no
    /// film. Nothing is guessed.
    /// </para>
    /// </summary>
    /// <param name="request">The order of the run.</param>
    /// <param name="subLanguageId">The three-letter language tag of the site.</param>
    /// <param name="imdb">The IMDb number without <c>tt</c>.</param>
    /// <returns>The submission as it would go out.</returns>
    public static OsUpload BuildUpload(SourceSendRequest request, string subLanguageId, string imdb)
    {
        ArgumentNullException.ThrowIfNull(request);

        return new OsUpload(
            request.Bytes,
            request.FileName.Length > 0 ? request.FileName : "subtitle.srt",
            subLanguageId,
            request.ReleaseName.Length > 0 ? request.ReleaseName : request.FileName,
            imdb,
            MovieHash: LooksLikeMovieHash(request.MediaHash) ? request.MediaHash.Trim().ToLowerInvariant() : null,
            MovieSize: request.MediaBytes > 0 ? request.MediaBytes : null,
            request.HearingImpaired,
            ForeignPartsOnly: false,
            HighDefinition: LooksHighDefinition(request.Quality));
    }

    /// <inheritdoc />
    public async Task<SourceReportAnswer> ReportAsync(SourceReportRequest request, CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);

        // No report path: /subtitles/{id}/report and /subtitles/{id}/rate answer 404 (measured
        // 29.11.2026). So there is no answer that would be a verdict.
        return SourceReportAnswer.Failed("opensubtitles.com has no reporting channel");
    }

    /// <summary>
    /// F-M685: the verdict of the source into the ONE outcome of the boundary. On the measured behaviour:
    /// 200/201 is accepted, 409 "already in database" is accepted as well (the file lies there already
    /// — more the run did not want), 401 is failed (login), 406/429 is busy
    /// (quota or throttling), 400 is a refusal with the plain text of the source.
    /// </summary>
    /// <param name="ergebnis">The answer of the source.</param>
    /// <returns>The answer of the boundary.</returns>
    public static SourceSendAnswer Translate(OsUploadResult ergebnis)
    {
        ArgumentNullException.ThrowIfNull(ergebnis);

        if (!ergebnis.Sent)
        {
            return SourceSendAnswer.Failed("nothing was sent");
        }

        if (ergebnis.Status is 200 or 201)
        {
            return SourceSendAnswer.Accepted(
                reason: "the entry carries no feature id and earns no credit (beta route)");
        }

        if (ergebnis.Status == 409)
        {
            // "already in database" is a yes: the subtitle lies there, only already.
            return SourceSendAnswer.Accepted(reason: "already in database");
        }

        // F-M815 (measured 29.11.2026, 21:34): a 403 here is NO transient error but a
        // no with a name. The plain text of the source read
        // {"error_code":"uploads_not_enabled","message":"Uploads are not enabled for this API consumer.
        // Please contact us to request upload access."} — this consumer key may not submit at all.
        // Booked as "failed", that looks like a network error in the run and is retried next time;
        // as a refusal with the sentence of the source the truth stands in the report,
        // and the run leaves it.
        if (ergebnis.Status == 403
            && ergebnis.Response is { } ruhig
            && ruhig.Contains("uploads_not_enabled", StringComparison.OrdinalIgnoreCase))
        {
            return SourceSendAnswer.Rejected(
                "uploads are not enabled for this API consumer — opensubtitles.com must grant upload access");
        }

        if (ergebnis.Status is 401 or 403)
        {
            return SourceSendAnswer.Failed("HTTP " + ergebnis.Status.ToString(CultureInfo.InvariantCulture));
        }

        if (ergebnis.Status is 406 or 429)
        {
            return SourceSendAnswer.Busy(null, "HTTP " + ergebnis.Status.ToString(CultureInfo.InvariantCulture));
        }

        if (ergebnis.Status is 0 or >= 500)
        {
            return SourceSendAnswer.Failed("HTTP " + ergebnis.Status.ToString(CultureInfo.InvariantCulture));
        }

        return SourceSendAnswer.Rejected(ergebnis.Response ?? "HTTP " + ergebnis.Status.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// The normalised error for a status of the source.
    /// <para>
    /// 406 is TWO THINGS with this source (both measured): "quota/throttling" — then the
    /// answer names a deadline or speaks of <c>rate limit</c> — and "the request was wrong"
    /// (<c>406 Invalid file_id</c>, when a file identifier was passed that does not exist). Only the
    /// first is a brake; the second is a refusal and must not make the run wait.
    /// </para>
    /// </summary>
    /// <param name="status">The HTTP status.</param>
    /// <param name="resetUtc">The deadline of the source, when it named one.</param>
    /// <param name="reason">The plain text of the source, when it passes one along.</param>
    /// <returns>The error.</returns>
    private SourceFaultInfo Fault(int status, DateTime? resetUtc, string? reason)
    {
        if (status == 406)
        {
            bool bremse = resetUtc is not null
                || Mentions(reason, "rate limit", "rate-limit", "quota", "limit", "allowed");
            return bremse
                ? SourceFaultInfo.RateLimited(SourceNeutral.SecondsUntil(resetUtc, _context.Clock), reason ?? "HTTP 406")
                : SourceFaultInfo.Rejected(reason ?? "HTTP 406");
        }

        return SourceNeutral.FaultForStatus(status, resetUtc, _context.Clock)
               ?? SourceFaultInfo.Rejected(reason);
    }

    /// <summary>Does one of the sentences stand in the plain text of the source?</summary>
    /// <param name="reason">The plain text.</param>
    /// <param name="worte">The sentences that are searched for.</param>
    /// <returns>True when one occurs.</returns>
    private static bool Mentions(string? reason, params string[] worte)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return false;
        }

        return worte.Any(wort => reason.Contains(wort, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Splits the handle <c>f:&lt;file_id&gt;:&lt;set_id&gt;</c>. A handle without a prefix (digits only) is
    /// read on: the file identifier alone names the same file.
    /// </summary>
    /// <param name="handle">The handle of the search.</param>
    /// <returns>File identifier and set identifier.</returns>
    private static (string FileId, string SrtId) ParseHandle(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            return (string.Empty, string.Empty);
        }

        string rest = handle.StartsWith(HandlePrefix, StringComparison.Ordinal)
            ? handle[HandlePrefix.Length..]
            : handle;
        string[] teile = rest.Split(':');
        string datei = DigitsOf(teile[0]);
        string satz = teile.Length > 1 ? DigitsOf(teile[1]) : string.Empty;
        return (datei, satz);
    }

    /// <summary>Only the digits of an identifier — the source wants IMDb numbers without <c>tt</c>.</summary>
    /// <param name="value">The identifier.</param>
    /// <returns>The digits, or empty.</returns>
    private static string DigitsOf(string? value)
        => value is null ? string.Empty : new string(value.Where(char.IsDigit).ToArray());

    /// <summary>
    /// Does the value look like an OpenSubtitles hash? It is sixteen hex characters long (measured on a
    /// real file: <c>8d2dd2be936615f3</c>). Our own inventory hash is NO such hash — it
    /// is therefore not sent as <c>moviehash</c>, but only when it has the shape.
    /// </summary>
    /// <param name="value">The hash from the request.</param>
    /// <returns>True when it is good for <c>moviehash</c>.</returns>
    private static bool LooksLikeMovieHash(string? value)
        => value is { Length: 16 } && value.All(zeichen => Uri.IsHexDigit(zeichen));

    /// <summary>The result of a series of questions: hits, last error and whether it ends everything.</summary>
    /// <param name="Hits">The hits of all questions asked.</param>
    /// <param name="Fault">The last error, or null.</param>
    /// <param name="Fatal">True when the error makes further questions pointless.</param>
    private sealed record Ask(IReadOnlyList<OsHit> Hits, SourceFaultInfo? Fault, bool Fatal);

    /// <summary>
    /// Does the quality name carry an HD statement? The route knows a field of its own for that
    /// (<c>high_definition</c>); which of our values goes in is not decided by the source — here
    /// stands the narrow mapping that the run has already computed.
    /// </summary>
    /// <param name="quality">The quality/release name.</param>
    /// <returns>True for 720p and above.</returns>
    private static bool LooksHighDefinition(string? quality)
    {
        string q = (quality ?? string.Empty).ToUpperInvariant();
        return q.Contains("720", StringComparison.Ordinal)
            || q.Contains("1080", StringComparison.Ordinal)
            || q.Contains("2160", StringComparison.Ordinal)
            || q.Contains("4K", StringComparison.Ordinal)
            || q.Contains("UHD", StringComparison.Ordinal);
    }
}
