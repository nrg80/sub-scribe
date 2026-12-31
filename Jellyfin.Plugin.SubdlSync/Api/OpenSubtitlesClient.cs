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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.SubScribe.Api;

/// <summary>
/// The client of the fourth source: OpenSubtitles.com, the REST interface
/// (<c>https://api.opensubtitles.com/api/v1</c>). Unlike tvsubtitles.net and moviesubtitles.org this is
/// a real API with JSON, not a web page that is read.
/// <para>
/// MEASURED on 29.11.2026, not guessed from the documentation: every request carries <c>Api-Key</c>,
/// <c>Accept: application/json</c> and a <c>User-Agent</c> of the form "App vX.Y"; after
/// <c>POST /login</c> additionally <c>Authorization: Bearer *** The JWT is valid for 24 hours; a
/// 401 is retried ONCE with a fresh login.
/// </para>
/// <para>
/// THE MOST IMPORTANT PITFALL OF THIS SOURCE: <c>data[].id</c> is the SUBTITLE id, not the
/// download id. <c>POST /download</c> wants <c>data[].attributes.files[0].file_id</c>. With the
/// subtitle id there is NO error — HTTP 200, valid SRT, the quota is deducted, but it is
/// an entirely unrelated subtitle (measured: "Sanford and Son", "Street Fighter", "Duck Soup" instead of the
/// requested film). That is why <see cref="DownloadAsync"/> takes only a file id, and
/// the search hit carries it as its own field (<see cref="OsHit.FileId"/>).
/// </para>
/// <para>
/// THE SECOND PITFALL: the <c>link</c> from <c>POST /download</c> lives on
/// <c>www.opensubtitles.com</c> and answers a fetch WITHOUT a User-Agent with <c>403</c> (17 bytes
/// of text). With the same User-Agent as the API the SRT bytes arrive (measured: 80,735 bytes, German
/// text). <see cref="FetchAsync"/> therefore sets the header explicitly.
/// </para>
/// <para>
/// THE LANGUAGES: <c>GET /infos/languages</c> exists and lists 105 codes with exactly two fields
/// (<c>language_code</c>, <c>language_name</c>) — measured. They are the site's two-letter codes
/// (<c>de</c>, <c>en</c>, <c>pt-pt</c>, <c>pt-br</c>, <c>zh-cn</c>). The conversion of our ISO code
/// to these codes lives in <see cref="Sources.Os.OsLanguages"/>; this client receives them ready-made.
/// </para>
/// <para>
/// WHERE TO READ UP ON WHAT IS STATED HERE. Every claim of this client must be checked against one of
/// the provider's two sources, not against this comment: the documentation is at
/// <c>https://opensubtitles.stoplight.io/</c> (entry point, login, quota and one page per route
/// under <c>…/docs/opensubtitles-api/</c>), and the authoritative list of routes and parameters is the
/// project's OpenAPI file
/// (<c>https://stoplight.io/api/v1/projects/opensubtitles/opensubtitles-api/nodes/open_api.json</c>).
/// Read on 29.11.2026. What is MEASURED and what is DOCUMENTED is kept apart in this source's paper
/// (<c>docs/OPENSUBTITLES.md</c>).
/// </para>
/// </summary>
public sealed class OpenSubtitlesClient
{
    /// <summary>The address of the interface, with the version path — as every request carries it.</summary>
    public const string BaseUrl = "https://api.opensubtitles.com/api/v1";

    /// <summary>
    /// The User-Agent this build sends when the source does not name its own.
    /// <para>
    /// UP-41 (operator request 06.12.2026: "Yes please", after he had measured that a
    /// stale identifier stood here): the API requires the form "App vX.Y" — until here the value was the
    /// fixed text "SubScribe v0.1", the spelling from before the rename, without the
    /// CURRENT version. Every release announced itself as 0.1, exactly as it did with SubDL until
    /// 10.10.2026 (see <see cref="ScribeApiClient.DefaultUserAgent"/>). Now the identifier names
    /// product and real assembly version; a version bump needs no second line and cannot
    /// drift apart. The form "Name vX.Y" is kept — opensubtitles.com checks it.
    /// </para>
    /// </summary>
    public static string DefaultUserAgent { get; } =
        "Sub Scribe v" + (typeof(OpenSubtitlesClient).Assembly.GetName().Version?.ToString() ?? "0.0.0.0");

    /// <summary>SR-01: the daily limit of a normal account, as the source states it (20).</summary>
    public const int FreeDownloadsPerDay = 20;

    /// <summary>SR-01: the daily limit of a VIP account, as the source states it (1000).</summary>
    public const int VipDownloadsPerDay = 1000;

    /// <summary>How long a login token is valid — measured 24 hours; five minutes of safety margin here.</summary>
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(24) - TimeSpan.FromMinutes(5);

    /// <summary>
    /// The last valid tokens PER ACCOUNT, for the lifetime of the process.
    /// <para>
    /// MEASURED on 29.11.2026: <c>/login</c> is rate limited — two logins in quick succession
    /// return <c>429</c>, while the search between them keeps running. And the self-report
    /// (<see cref="Sources.Os.OsStatus"/>) builds its own client per call, as does the engine:
    /// without this store the plugin logs in again on every page view and runs into
    /// the rate limit. The key is a hash over consumer key and account name — no secret
    /// sits in the store, only the token itself, and that is a session value.
    /// </para>
    /// </summary>
    private static readonly ConcurrentDictionary<string, (string Token, DateTimeOffset Until)> TokenCache =
        new(StringComparer.Ordinal);

    private readonly HttpClient _http;
    private readonly TimeProvider _clock;

    private string? _token;
    private DateTimeOffset _tokenUntil;

    /// <summary>
    /// Initializes a new instance of the <see cref="OpenSubtitlesClient"/> class.
    /// </summary>
    /// <param name="http">The run's HttpClient — passed in, never built here (boundary rule b).</param>
    /// <param name="clock">The run's clock, for the validity of the token.</param>
    public OpenSubtitlesClient(HttpClient http, TimeProvider? clock = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Gets or sets the consumer key (<c>Api-Key</c>). It comes from the source's file.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the account name of the login.</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Gets or sets the account password of the login.</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>Gets or sets the User-Agent of every request.</summary>
    public string UserAgent { get; set; } = DefaultUserAgent;

    /// <summary>Gets the status of the last request; 0 when no response arrived.</summary>
    public int LastStatus { get; private set; }

    /// <summary>Gets a value indicating whether a token is present (logged in — SR-31: there is no anonymous use).</summary>
    public bool HasToken => !string.IsNullOrEmpty(_token) && _clock.GetUtcNow() < _tokenUntil;

    /// <summary>Gets a value indicating whether credentials are stored with which a login would be possible.</summary>
    public bool HasCredentials => Username.Length > 0 && Password.Length > 0;

    /// <summary>
    /// Logs the account in and stores the token. Without credentials nothing is sent: since SR-31 the
    /// source is not used without an account at all — there is no free anonymous fetch any more.
    /// <para>
    /// The response for wrong credentials is a 401; it is NOT thrown here but
    /// reported as <c>false</c> — the engine decides what to make of it (AuthFailed).
    /// </para>
    /// </summary>
    /// <param name="force">True to discard an existing token and to log in again.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when a token is valid afterwards.</returns>
    /// <summary>
    /// SR-22 (operator question 29.11.2026: "Did we introduce debug for os?"): the same channel the
    /// other three sources keep — one line per request on send and one with the status.
    /// <para>
    /// WHY IT EXISTS NOW. Until here OpenSubtitles wrote NOTHING: 0 log calls in the client
    /// and in the engine, while <see cref="ScribeApiClient"/> has 23 and the two site clients write
    /// two lines per request via <see cref="SiteTrace"/>. That made "opensubtitles.com was
    /// queried" unprovable in the log — the line "0 candidate(s)" looked exactly like a run
    /// in which the address was never contacted at all; every investigation needed its own
    /// test harness (osfetch, osprobe) instead of a look into the log.
    /// </para>
    /// <para>
    /// The lines go through <see cref="SiteTrace"/>, hence without a query string: neither the
    /// API key nor the password nor a search term can end up in a log file. The level
    /// is Debug (LG-01) — in normal operation the channel costs no line.
    /// </para>
    /// </summary>
    public event Action<string>? DebugTrace;

    private void TraceCall(string method, string url) => DebugTrace?.Invoke(SiteTrace.Call(method, url));

    private void TraceResponse(string method, string url, int status, string? detail = null)
        => DebugTrace?.Invoke(SiteTrace.Response(method, url, status, detail));

    /// <summary>
    /// The address for the log line: <see cref="BaseUrl"/> including path. Deliberately the
    /// FULL address is passed and not the bare path — <see cref="SiteTrace.Short"/> should show host and path,
    /// and a relative path was read as a file on 29.11.2026 (see <see cref="SiteTrace"/>).
    /// </summary>
    /// <param name="path">The path including the query, as the request carries it.</param>
    /// <returns>The address for the line in the log.</returns>
    private static string TraceUrl(string path) => BaseUrl + path;

    /// <summary>
    /// SR-20: may this consumer key upload at all?
    /// <para>
    /// WHY THERE IS NO OTHER MEANS. <c>GET /infos/user</c> does NOT report the permission: measured on
    /// 29.11.2026 it names <c>allowed_downloads</c>, <c>allowed_translations</c>, <c>downloads_count</c>,
    /// <c>ext_installed</c>, <c>level</c>, <c>remaining_downloads</c>, <c>reset_time</c>,
    /// <c>reset_time_utc</c>, <c>user_id</c>, <c>username</c>, <c>vip</c> — and nothing else. The permission
    /// shows only at the upload route itself, and it checks it BEFORE THE CONTENT: a request with
    /// an <b>empty payload</b> gets <c>403 uploads_not_enabled</c> when the permission is missing, and a
    /// field rejection (400/422) when it is present.
    /// </para>
    /// <para>
    /// That is why the probe is the empty payload: it can store nothing, because neither <c>subcontent</c> nor
    /// <c>moviehash</c> goes with it. It costs one API call (pacing, SR-22) and NO quota —
    /// fetches count, requests do not.
    /// </para>
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The permission, as the route reports it.</returns>
    public async Task<OsUploadPermission> CheckUploadPermissionAsync(CancellationToken ct)
    {
        if (ApiKey.Length == 0)
        {
            return OsUploadPermission.Unknown;
        }

        // NO login needed — measured on 29.11.2026: the permission hangs on the CONSUMER KEY,
        // not on the account. All five keys answer `403 uploads_not_enabled` even without a token,
        // and they do so before a login would be checked. That saves a call and the login limit
        // (1/s, 10/min, 30/h) — and it means: a wrong account password cannot
        // distort this information (two of the five accounts answer 401 on login, see SR-20).
        using HttpRequestMessage request = Message(HttpMethod.Post, "/subtitles/upload", "{}");
        // The suffix "probe" sits in the AFTERMATH OF THE RESPONSE LINE, not in the path: a path with brackets
        // is percent-encoded in the short form (measured: `…/upload%20(probe,%20empty%20payload)`) and
        // then reads like a broken address. Two lines per request remain nevertheless (LG-01).
        TraceCall("POST", TraceUrl("/subtitles/upload"));
        using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        LastStatus = (int)response.StatusCode;
        TraceResponse("POST", TraceUrl("/subtitles/upload"), LastStatus, "probe, empty payload");

        if (LastStatus == 403 && body.Contains("uploads_not_enabled", StringComparison.OrdinalIgnoreCase))
        {
            return OsUploadPermission.NotEnabled;
        }

        // Any other rejection is an answer to the CONTENT, not to the permission — so the
        // key may send. A 200/201 does not exist for an empty payload; if it came, it would be the same
        // information.
        return LastStatus is 400 or 422 or 200 or 201
            ? OsUploadPermission.Granted
            : OsUploadPermission.Unknown;
    }

    /// <summary>Log in and fetch the token.</summary>
    /// <param name="force">Log in again even when a valid token is in the store.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when a token is present.</returns>
    public async Task<bool> SignInAsync(bool force, CancellationToken ct)
    {
        if (!HasCredentials)
        {
            return false;
        }

        if (!force && HasToken)
        {
            return true;
        }

        // A token from an earlier client of this process stays valid: the source rate limits
        // logins, and the self-report asks on every page view.
        string cacheKey = CacheKey();
        if (!force && TokenCache.TryGetValue(cacheKey, out (string Token, DateTimeOffset Until) rememberedValue)
            && _clock.GetUtcNow() < rememberedValue.Until)
        {
            _token = rememberedValue.Token;
            _tokenUntil = rememberedValue.Until;
            return true;
        }

        // NO LOCK AROUND THE LOGIN: this engine's jobs run one after another (and the
        // self-report builds its own client). Two logins at the same time would cost one more
        // request and break nothing — a lock would be a state that had to be
        // cleaned up, for a case that does not exist here.
        using HttpRequestMessage request = Message(
            HttpMethod.Post,
            "/login",
            JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["username"] = Username,
                ["password"] = Password,
            }));

        TraceCall("POST", TraceUrl("/login"));
        using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        LastStatus = (int)response.StatusCode;
        TraceResponse("POST", TraceUrl("/login"), LastStatus);

        if (!response.IsSuccessStatusCode)
        {
            _token = null;
            TokenCache.TryRemove(cacheKey, out _);
            return false;
        }

        using JsonDocument doc = JsonDocument.Parse(body);
        _token = doc.RootElement.TryGetProperty("token", out JsonElement token)
            ? token.GetString()
            : null;
        _tokenUntil = _clock.GetUtcNow() + TokenLifetime;
        if (!string.IsNullOrEmpty(_token))
        {
            TokenCache[cacheKey] = (_token!, _tokenUntil);
            return true;
        }

        return false;
    }

    /// <summary>
    /// The key of the token store: a SHA-256 over consumer key and account name, truncated.
    /// That way no secret sits in a dictionary key, and two accounts with the same key
    /// do not share a token.
    /// </summary>
    /// <returns>The key.</returns>
    private string CacheKey()
        => Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(ApiKey + "\n" + Username)))[..32];

    /// <summary>
    /// Searches subtitles. Exactly ONE key per call (<see cref="OsQuery.By"/>); the order in
    /// which an engine tries several keys is decided by the engine — here there is only the one
    /// fetch and its evaluation.
    /// <para>
    /// Measured forms: <c>imdb_id=101414&amp;languages=de&amp;type=movie</c> (7 hits),
    /// <c>tmdb_id=862&amp;languages=de&amp;type=movie</c> (4), <c>query=Hook&amp;year=1991&amp;type=movie</c>
    /// <c>parent_imdb_id=13875494&amp;season_number=1&amp;episode_number=1&amp;languages=de</c> (1) and
    /// <c>moviehash=&lt;16 hex&gt;</c> (1 hit for a real file). A series IMDb alone yields 0.
    /// </para>
    /// </summary>
    /// <param name="query">What is searched for.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The hits with status; an error is in the reason, not in an exception.</returns>
    public async Task<OsSearchPage> SearchAsync(OsQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        // SR-41: the search starts without a status — otherwise a search without a request would inherit the status of
        // the login, and "0 hits" could not be told apart from "no response".
        LastStatus = 0;

        var fields = new List<string>();
        switch (query.By)
        {
            case OsSearchBy.Imdb:
                fields.Add("imdb_id=" + Digits(query.Value));
                break;
            case OsSearchBy.ParentImdb:
                fields.Add("parent_imdb_id=" + Digits(query.Value));
                break;
            case OsSearchBy.Tmdb:
                fields.Add("tmdb_id=" + Digits(query.Value));
                break;
            case OsSearchBy.Name:
                fields.Add("query=" + Uri.EscapeDataString(query.Value.Trim()));
                break;
            case OsSearchBy.MovieHash:
                fields.Add("moviehash=" + Uri.EscapeDataString(query.Value.Trim()));
                break;
        }

        // type=episode/movie makes sense for every search by title; NOT set for moviehash,
        // because the source searches by file content there anyway (measured: 1 hit without type).
        if (query.By is not OsSearchBy.MovieHash)
        {
            fields.Add(query.Series ? "type=episode" : "type=movie");
        }

        if (query.Season is > 0)
        {
            fields.Add("season_number=" + query.Season.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (query.Episode is > 0)
        {
            fields.Add("episode_number=" + query.Episode.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (query.Year is > 0)
        {
            fields.Add("year=" + query.Year.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (query.Languages is { Count: > 0 })
        {
            fields.Add("languages=" + string.Join(",", query.Languages));
        }

        // ai_translated is documented (include|exclude). The site defaults to `include`; the
        // engine explicitly sends `exclude` as long as the operator does not allow machine-translated
        // subtitles — otherwise subtitles he switches off at SubDL would mix in.
        if (query.AiTranslated is { Length: > 0 })
        {
            fields.Add("ai_translated=" + query.AiTranslated);
        }

        OsSearchPage response = await GetAsync(
            "/subtitles?" + string.Join("&", fields),
            body => ParseSearch(body),
            ct).ConfigureAwait(false);

        return response;
    }

    /// <summary>
    /// Redeems a file id for a download link. The quota is deducted HERE (not when the
    /// link is fetched), and the response states what is still possible afterwards (<c>remaining</c>) and when it
    /// is reset (<c>reset_time_utc</c>, 00:00 UTC).
    /// </summary>
    /// <param name="fileId">The file id from <see cref="OsHit.FileId"/> — NOT the subtitle id.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The link and the account's numbers, or the reason.</returns>
    public async Task<OsTicket> DownloadAsync(string fileId, CancellationToken ct)
        => await DownloadAsync(fileId, 0, 0, ct).ConfigureAwait(false);

    /// <summary>
    /// SR-19: the same fetch with rate conversion. <paramref name="inFps"/> is the rate the
    /// subtitle is in, <paramref name="outFps"/> the one of the video file. Both 0 = no conversion,
    /// then the payload goes out unchanged.
    /// </summary>
    /// <param name="fileId">The file id (NOT the one of the entry).</param>
    /// <param name="inFps">Frame rate of the subtitle (0 = unchanged).</param>
    /// <param name="outFps">Frame rate of the video file (0 = unchanged).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The fetch result.</returns>
    public async Task<OsTicket> DownloadAsync(string fileId, double inFps, double outFps, CancellationToken ct)
    {
        if (Digits(fileId).Length == 0)
        {
            return new OsTicket(0, string.Empty, string.Empty, -1, null, "no usable file id (digits only)");
        }

        // SR-31: the login is not an option, it is the access. The engine refuses a source without
        // an account before it gets here; this line keeps the call shape unchanged.
        await SignInAsync(force: false, ct).ConfigureAwait(false);

        var fields = new Dictionary<string, object>
        {
            ["file_id"] = long.TryParse(Digits(fileId), NumberStyles.Integer, CultureInfo.InvariantCulture, out long id)
                ? id
                : 0,
            ["sub_format"] = "srt",
        };

        // SR-19: the conversion is a field of the fetch. It only goes out when BOTH rates are known
        // and differ — a half specification would be guessing at the interface.
        if (inFps > 0 && outFps > 0 && Math.Abs(inFps - outFps) > 0.001)
        {
            fields["in_fps"] = inFps;
            fields["out_fps"] = outFps;
        }

        string nutzlast = JsonSerializer.Serialize(fields);

        return await SendOnceAsync(
            HttpMethod.Post,
            "/download",
            nutzlast,
            body => ParseTicket(body),
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches the bytes behind a download link. The User-Agent is MANDATORY here: without it
    /// <c>www.opensubtitles.com</c> answers with 403 (measured), with it with the SRT bytes.
    /// </summary>
    /// <param name="link">The link from <see cref="OsTicket.Link"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The bytes; empty when nothing arrived.</returns>
    public async Task<byte[]> FetchAsync(string link, CancellationToken ct)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out Uri? adresse))
        {
            return Array.Empty<byte>();
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, adresse);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "*/*");

        TraceCall("GET", link);
        using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        LastStatus = (int)response.StatusCode;
        if (!response.IsSuccessStatusCode)
        {
            TraceResponse("GET", link, LastStatus);
            return Array.Empty<byte>();
        }

        // QA-06: a foreign response is only read up to the limit, never entirely into memory.
        byte[]? content = await BodyLimit.ReadAsync(response, BodyLimit.SingleSubtitle, ct).ConfigureAwait(false);
        if (content is null)
        {
            TraceResponse("GET", link, LastStatus, "response larger than " + BodyLimit.Describe(BodyLimit.SingleSubtitle));
            return Array.Empty<byte>();
        }

        TraceResponse("GET", link, LastStatus, content.Length.ToString(CultureInfo.InvariantCulture) + " bytes");
        return content;
    }

    /// <summary>
    /// Uploads a subtitle (<c>POST /subtitles/upload</c>, JSON).
    /// <para>
    /// THE FORM IS MEASURED, BUT THE ROUTE IS BETA AND USELESS: it answers 201, but the entry
    /// gets <c>feature_id: null</c>, is not findable via <c>uploader_id</c>/<c>subhash</c>
    /// and brings NO credit. Whoever builds something on this later (follow-up run, counting, "my uploads")
    /// builds on nothing. The call exists nevertheless because the operator wants parity with the upload
    /// scripts.
    /// </para>
    /// <para>
    /// <c>subcontent</c> is Base64 over the GZIP of the RAW SRT bytes, <c>subhash</c> is the MD5 over
    /// the same RAW bytes (hex, lowercase) — not over the GZIP and not over the Base64 text.
    /// </para>
    /// </summary>
    /// <param name="abgabe">What is uploaded.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome with the source's status.</returns>
    public async Task<OsUploadResult> UploadAsync(OsUpload abgabe, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(abgabe);

        if (abgabe.Bytes.Length == 0)
        {
            return new OsUploadResult(false, 0, "no subtitle bytes");
        }

        if (!await SignInAsync(force: false, ct).ConfigureAwait(false))
        {
            // Without a login the route accepts nothing — the login status is the reason.
            return new OsUploadResult(true, LastStatus, "not signed in");
        }

        var fields = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["sublanguageid"] = abgabe.SubLanguageId,
            ["subcontent"] = Base64Gzip(abgabe.Bytes),
            ["subhash"] = Md5Hex(abgabe.Bytes),
            ["subfilename"] = abgabe.FileName,
            ["moviefilename"] = abgabe.MovieFileName ?? abgabe.FileName,
            ["moviehash"] = abgabe.MovieHash ?? string.Empty,
            ["moviebytesize"] = abgabe.MovieSize is { } groesse
                ? groesse.ToString(CultureInfo.InvariantCulture)
                : string.Empty,
        };

        if (!string.IsNullOrWhiteSpace(abgabe.ImdbId))
        {
            fields["imdb_id"] = Digits(abgabe.ImdbId);
        }

        if (abgabe.HearingImpaired)
        {
            fields["hearing_impaired"] = 1;
        }

        if (abgabe.ForeignPartsOnly)
        {
            fields["foreign_parts_only"] = 1;
        }

        if (abgabe.HighDefinition)
        {
            fields["high_definition"] = 1;
        }

        string nutzlast = JsonSerializer.Serialize(fields);
        return await SendOnceAsync(
            HttpMethod.Post,
            "/subtitles/upload",
            nutzlast,
            body => new OsUploadResult(true, LastStatus, Shorten(body)),
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// SR-20: only asks whether the API responds at all — without account, without token, without quota.
    /// Operator instruction 29.11.2026: "For ost we actually had to check whether the api is reachable.
    /// If username and PW are not needed for ost, we only need to query the api key."
    /// <para>
    /// Measured on 29.11.2026: `GET /infos/user` answers without a token `401 "No token in request"`,
    /// so the account fields carry the numbers. `GET /infos/formats` on the other hand answers `200`
    /// with the key alone and costs nothing — exactly the information "the API is there".
    /// </para>
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The HTTP status of the small query.</returns>
    public async Task<int> ReachAsync(CancellationToken ct)
    {
        if (ApiKey.Length == 0)
        {
            return 0;
        }

        _ = await GetAsync("/infos/formats", body => body, ct).ConfigureAwait(false);
        return LastStatus;
    }

    /// <summary>
    /// Reads the account: daily limit, what is still possible today and when it is reset
    /// (<c>GET /infos/user</c>; measured: <c>allowed_downloads</c> 20, <c>remaining_downloads</c>,
    /// <c>reset_time_utc</c>, <c>level</c> "Sub leecher", <c>vip</c>).
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The account's numbers, or the reason.</returns>
    public async Task<OsAccount> AccountAsync(CancellationToken ct, bool freshSignIn = false)
    {
        // SR-21 (operator instruction 30.11.2026: "Do not cache the login traffic light. Not for subdl, not for
        // os."): the traffic light really logs in. Until here it took the token from the
        // process store (valid for 24 hours) — a changed password thus stayed invisible, and the
        // traffic light said "OK" to a session nobody could substantiate.
        if (!await SignInAsync(force: freshSignIn, ct).ConfigureAwait(false))
        {
            // The login status is the reason — "no access stored" and "the source is throttling"
            // are two different pieces of information, and the operator should be able to tell them apart.
            return new OsAccount(LastStatus, 0, -1, null, string.Empty, false,
                HasCredentials ? "sign in failed (HTTP " + LastStatus.ToString(CultureInfo.InvariantCulture) + ")" : "no credentials");
        }

        return await GetAsync("/infos/user", ParseAccount, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Performs ONE GET fetch and evaluates the body. A 401 repeats the fetch ONCE with a
    /// fresh login (the token is valid for 24 hours, a running session can still lose it).
    /// </summary>
    /// <typeparam name="T">The shape of the response.</typeparam>
    /// <param name="path">Path including query, from <c>/</c>.</param>
    /// <param name="lesen">The reader of the body.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The read response, or the reason.</returns>
    private async Task<T> GetAsync<T>(string path, Func<string, T> lesen, CancellationToken ct)
        => await SendOnceAsync(HttpMethod.Get, path, null, lesen, ct).ConfigureAwait(false);

    /// <summary>
    /// THE ONE way out: set headers, send, repeat a 401 once, evaluate the body.
    /// </summary>
    /// <typeparam name="T">The shape of the response.</typeparam>
    /// <param name="methode">GET or POST.</param>
    /// <param name="path">Path including query.</param>
    /// <param name="nutzlast">The JSON body, or null for GET.</param>
    /// <param name="lesen">The reader of the body.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The read response, or the reason.</returns>
    private async Task<T> SendOnceAsync<T>(
        HttpMethod methode, string path, string? nutzlast, Func<string, T> lesen, CancellationToken ct)
    {
        for (int currentAttempt = 0; currentAttempt < 2; currentAttempt++)
        {
            using HttpRequestMessage request = Message(methode, path, nutzlast);
            TraceCall(methode.Method, TraceUrl(path));
            using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            LastStatus = (int)response.StatusCode;
            TraceResponse(methode.Method, TraceUrl(path), LastStatus);

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized && currentAttempt == 0
                && HasCredentials)
            {
                // An expired token is not a no from the source: log in again once, then try again.
                await SignInAsync(force: true, ct).ConfigureAwait(false);
                continue;
            }

            return lesen(body);
        }

        return lesen("{}");
    }

    /// <summary>
    /// Builds a request with the three mandatory headers and — when a token is valid — the login.
    /// </summary>
    /// <param name="methode">GET or POST.</param>
    /// <param name="path">Path including query, from <c>/</c>.</param>
    /// <param name="nutzlast">The JSON body, or null.</param>
    /// <returns>The finished request.</returns>
    private HttpRequestMessage Message(HttpMethod methode, string path, string? nutzlast)
    {
        var request = new HttpRequestMessage(methode, BaseUrl + path);
        request.Headers.TryAddWithoutValidation("Api-Key", ApiKey);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

        if (HasToken)
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _token);
        }

        if (nutzlast is not null)
        {
            request.Content = new StringContent(nutzlast, Encoding.UTF8, "application/json");
        }

        return request;
    }

    /// <summary>
    /// Reads the search response: <c>total_count</c> and, per entry, the subtitle id, the file id, the
    /// language, the release name and the fields the flow needs for ranking. Entries WITHOUT a file
    /// are skipped — they cannot be fetched, and a candidate without a handle would be a lie.
    /// </summary>
    /// <param name="body">The JSON body.</param>
    /// <returns>The hits.</returns>
    private OsSearchPage ParseSearch(string body)
    {
        int status = LastStatus;
        if (status is < 200 or >= 300)
        {
            return new OsSearchPage(status, Array.Empty<OsHit>(), 0, Reason(body), null);
        }

        var hit = new List<OsHit>();
        int total = 0;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("total_count", out JsonElement totalElement) && totalElement.ValueKind == JsonValueKind.Number)
            {
                total = totalElement.GetInt32();
            }

            if (!root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
            {
                return new OsSearchPage(status, hit, total, null, null);
            }

            foreach (JsonElement entry in data.EnumerateArray())
            {
                if (!entry.TryGetProperty("attributes", out JsonElement attr))
                {
                    continue;
                }

                string sentenceId = Text(entry, "id");
                if (!attr.TryGetProperty("files", out JsonElement files)
                    || files.ValueKind != JsonValueKind.Array
                    || files.GetArrayLength() == 0)
                {
                    continue;
                }

                JsonElement erste = files[0];
                string fileId = erste.TryGetProperty("file_id", out JsonElement fid)
                                 && fid.ValueKind == JsonValueKind.Number
                    ? fid.GetInt64().ToString(CultureInfo.InvariantCulture)
                    : Text(erste, "file_id");
                if (fileId.Length == 0)
                {
                    continue;
                }

                JsonElement details = attr.TryGetProperty("feature_details", out JsonElement fd)
                    ? fd
                    : default;

                hit.Add(new OsHit(
                    SrtId: sentenceId,
                    FileId: fileId,
                    Language: Text(attr, "language"),
                    Release: Text(attr, "release"),
                    FileName: Text(erste, "file_name"),
                    HearingImpaired: Flag(attr, "hearing_impaired"),
                    Fps: Number(attr, "fps"),
                    Downloads: (long)Number(attr, "download_count"),
                    Uploader: attr.TryGetProperty("uploader", out JsonElement up) ? Text(up, "name") : null,
                    Season: details.ValueKind == JsonValueKind.Object ? (int)Number(details, "season_number") : 0,
                    Episode: details.ValueKind == JsonValueKind.Object ? (int)Number(details, "episode_number") : 0,
                    FeatureTitle: details.ValueKind == JsonValueKind.Object ? Text(details, "title") : null,
                    FeatureYear: details.ValueKind == JsonValueKind.Object ? (int)Number(details, "year") : 0,
                    ParentImdbId: details.ValueKind == JsonValueKind.Object
                        ? Digits(Number(details, "parent_imdb_id").ToString(CultureInfo.InvariantCulture))
                        : string.Empty));
            }
        }
        catch (JsonException ex)
        {
            return new OsSearchPage(status, hit, total, "unreadable answer: " + ex.Message, null);
        }

        return new OsSearchPage(status, hit, total, null, null);
    }

    /// <summary>
    /// Reads the download link with the quota numbers. <c>reset_time_utc</c> is the source's deadline and
    /// goes into the response unchanged.
    /// </summary>
    /// <param name="body">The JSON body.</param>
    /// <returns>The link, or the reason.</returns>
    private OsTicket ParseTicket(string body)
    {
        int status = LastStatus;
        if (status is < 200 or >= 300)
        {
            return new OsTicket(status, string.Empty, string.Empty, -1, ResetOf(body), Reason(body));
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            return new OsTicket(
                status,
                Text(root, "link"),
                Text(root, "file_name"),
                (int)Number(root, "remaining"),
                ResetOf(body),
                null);
        }
        catch (JsonException ex)
        {
            return new OsTicket(status, string.Empty, string.Empty, -1, null, "unreadable answer: " + ex.Message);
        }
    }

    /// <summary>Reads the account numbers; without a readable response <c>remaining</c> stays at -1 ("unknown").</summary>
    /// <param name="body">The JSON body.</param>
    /// <returns>The account's numbers.</returns>
    private OsAccount ParseAccount(string body)
    {
        int status = LastStatus;
        if (status is < 200 or >= 300)
        {
            return new OsAccount(status, 0, -1, null, string.Empty, false, Reason(body));
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement daten = doc.RootElement.TryGetProperty("data", out JsonElement d) ? d : default;
            return new OsAccount(
                status,
                (int)Number(daten, "allowed_downloads"),
                (int)Number(daten, "remaining_downloads"),
                ResetOf(body),
                Text(daten, "level"),
                daten.ValueKind == JsonValueKind.Object
                    && daten.TryGetProperty("vip", out JsonElement vip)
                    && vip.ValueKind == JsonValueKind.True,
                null);
        }
        catch (JsonException ex)
        {
            return new OsAccount(status, 0, -1, null, string.Empty, false, "unreadable answer: " + ex.Message);
        }
    }

    /// <summary>The source's deadline (<c>reset_time_utc</c>), or null.</summary>
    /// <param name="body">The JSON body.</param>
    /// <returns>The deadline in UTC, or null.</returns>
    private static DateTime? ResetOf(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement wurzel = doc.RootElement;
            if (wurzel.TryGetProperty("reset_time_utc", out JsonElement direkt))
            {
                return ParseTime(direkt);
            }

            if (wurzel.TryGetProperty("data", out JsonElement daten))
            {
                return ParseTime(daten);
            }
        }
        catch (JsonException)
        {
            // No JSON — the source writes its deadline in plain text (measured 30.11.2026, 406 on the
            // anonymous fetch): "You have downloaded your allowed 5 subtitles for 24h.Your quota will be
            // renewed in 20 hours and 27 minutes (2026-11-30 23:59:59 UTC) ts=1796009575". SR-22: without
            // this case the deadline stayed unknown, and the recovery fire landed on the backstop.
            return ResetFromText(body);
        }

        return ResetFromText(body);

        // SR-22: TWO forms, both measured (406 on the anonymous fetch, 30.11.2026):
        //   { "reset_time_utc": "2026-11-30T23:59:58.000Z", ... }   <- string at the root
        //   { "data": { "reset_time_utc": "..." } }                 <- the same string one level deeper
        // Until here the root case was expected as an OBJECT and was therefore discarded: the deadline was there
        // and was not read, the fire landed on the backstop.
        static DateTime? ParseTime(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                return ParseOne(el.GetString());
            }

            if (el.ValueKind == JsonValueKind.Object
                && el.TryGetProperty("reset_time_utc", out JsonElement t)
                && t.ValueKind == JsonValueKind.String)
            {
                return ParseOne(t.GetString());
            }

            return null;
        }

        static DateTime? ParseOne(string? text)
            => DateTime.TryParse(text, CultureInfo.InvariantCulture,
                   DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime time)
                ? time
                : null;
    }

    /// <summary>
    /// SR-22: the deadline from the PLAIN TEXT of a response. Two forms, both measured: the absolute
    /// one (<c>(2026-11-30 23:59:59 UTC)</c>) and the relative one (<c>renewed in 20 hours and 27 minutes</c>).
    /// The absolute one applies when both are present.
    /// </summary>
    /// <param name="body">The body.</param>
    /// <returns>The deadline in UTC, or null.</returns>
    private static DateTime? ResetFromText(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        System.Text.RegularExpressions.Match absolut = System.Text.RegularExpressions.Regex.Match(
            body,
            @"\((\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}) UTC\)",
            System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromMilliseconds(200));
        if (absolut.Success
            && DateTime.TryParse(absolut.Groups[1].Value, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime time))
        {
            return time;
        }

        System.Text.RegularExpressions.Match relativ = System.Text.RegularExpressions.Regex.Match(
            body,
            @"renewed in (\d+) hours?(?: and (\d+) minutes?)?",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(200));
        if (relativ.Success
            && int.TryParse(relativ.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int stunden))
        {
            int minuten = relativ.Groups[2].Success
                && int.TryParse(relativ.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int m)
                    ? m
                    : 0;
            return DateTime.UtcNow.AddHours(stunden).AddMinutes(minuten);
        }

        return null;
    }

    /// <summary>The source's plain text (<c>message</c> or the first message from <c>errors</c>).</summary>
    /// <param name="body">The JSON body.</param>
    /// <returns>The reason, or null.</returns>
    private static string? Reason(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement wurzel = doc.RootElement;
            if (wurzel.ValueKind != JsonValueKind.Object)
            {
                return Shorten(body);
            }

            if (wurzel.TryGetProperty("message", out JsonElement nachricht) && nachricht.ValueKind == JsonValueKind.String)
            {
                return nachricht.GetString();
            }

            if (wurzel.TryGetProperty("errors", out JsonElement error) && error.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement entry in error.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.Object
                        && entry.TryGetProperty("message", out JsonElement text)
                        && text.ValueKind == JsonValueKind.String)
                    {
                        return text.GetString();
                    }

                    if (entry.ValueKind == JsonValueKind.String)
                    {
                        return entry.GetString();
                    }
                }
            }

            if (wurzel.TryGetProperty("error", out JsonElement brief) && brief.ValueKind == JsonValueKind.String)
            {
                return brief.GetString();
            }
        }
        catch (JsonException)
        {
            return Shorten(body);
        }

        return null;
    }

    /// <summary>A text field, or empty — never an exception because of a missing field.</summary>
    /// <param name="el">The object.</param>
    /// <param name="name">The field name.</param>
    /// <returns>The text, or empty.</returns>
    private static string Text(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object
           && el.TryGetProperty(name, out JsonElement value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    /// <summary>A number, or 0 — even when the source sends it as a string.</summary>
    /// <param name="el">The object.</param>
    /// <param name="name">The field name.</param>
    /// <returns>The number, or 0.</returns>
    private static double Number(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out JsonElement value))
        {
            return 0;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.String => double.TryParse(
                value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ? number : 0,
            _ => 0,
        };
    }

    /// <summary>A boolean field, or false.</summary>
    /// <param name="el">The object.</param>
    /// <param name="name">The field name.</param>
    /// <returns>The value, or false.</returns>
    private static bool Flag(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object
           && el.TryGetProperty(name, out JsonElement value)
           && value.ValueKind == JsonValueKind.True;

    /// <summary>Only the digits of an identifier — the source wants the IMDb number without <c>tt</c>.</summary>
    /// <param name="value">The identifier, in any spelling.</param>
    /// <returns>The digits, or empty.</returns>
    private static string Digits(string? value)
        => value is null ? string.Empty : new string(value.Where(char.IsDigit).ToArray());

    /// <summary>Base64 over the GZIP of the bytes — the form <c>subcontent</c> requires (measured).</summary>
    /// <param name="bytes">The raw SRT bytes.</param>
    /// <returns>The Base64 text.</returns>
    private static string Base64Gzip(byte[] bytes)
    {
        using var puffer = new MemoryStream();
        using (var gzip = new GZipStream(puffer, CompressionMode.Compress, leaveOpen: true))
        {
            gzip.Write(bytes, 0, bytes.Length);
        }

        return Convert.ToBase64String(puffer.ToArray());
    }

    /// <summary>MD5 over the RAW SRT bytes, hex and lowercase — as <c>subhash</c> requires it.</summary>
    /// <param name="bytes">The raw SRT bytes.</param>
    /// <returns>32 hex characters.</returns>
    private static string Md5Hex(byte[] bytes)
        => Convert.ToHexStringLower(MD5.HashData(bytes));

    /// <summary>A body as one line, at most 300 characters — for the reason of a rejection.</summary>
    /// <param name="body">The body.</param>
    /// <returns>The truncated text.</returns>
    private static string Shorten(string body)
    {
        string text = (body ?? string.Empty).Replace('\n', ' ').Replace('\r', ' ').Trim();
        return text.Length <= 300 ? text : text[..300];
    }
}

/// <summary>The search key of a fetch — exactly ONE per request.</summary>
public enum OsSearchBy
{
    /// <summary>The IMDb id of the title (without <c>tt</c>); for a series the one of the EPISODE.</summary>
    Imdb,

    /// <summary>The IMDb id of the SERIES (<c>parent_imdb_id</c>) — only meaningful with season and episode.</summary>
    ParentImdb,

    /// <summary>The TMDb number (measured: works).</summary>
    Tmdb,

    /// <summary>The name of the title (<c>query</c>), optionally with year.</summary>
    Name,

    /// <summary>The content hash of the video file (16 hex characters, measured: works).</summary>
    MovieHash,
}

/// <summary>
/// A search request to the source. The engine builds it, the client sends it — one key per call,
/// so that the code states which question is asked, instead of four parameters competing with each other.
/// </summary>
/// <param name="By">The key.</param>
/// <param name="Value">Its value.</param>
/// <param name="Series">True for an episode (<c>type=episode</c>), false for a film.</param>
/// <param name="Season">The season, when the search needs it.</param>
/// <param name="Episode">The episode, when the search needs it.</param>
/// <param name="Year">The year (only measured for the search by name).</param>
/// <param name="Languages">The language codes of the SITE (<c>de</c>, <c>en</c>); empty means "any".</param>
public sealed record OsQuery(
    OsSearchBy By,
    string Value,
    bool Series = false,
    int? Season = null,
    int? Episode = null,
    int? Year = null,
    IReadOnlyList<string>? Languages = null)
{
    /// <summary>
    /// Gets the documented search setting <c>ai_translated</c> (<c>include</c>|<c>exclude</c>),
    /// empty means "not set". The site defaults to <c>include</c>; the engine explicitly sends
    /// <c>exclude</c> as long as the operator does not allow machine-translated subtitles.
    /// </summary>
    public string AiTranslated { get; init; } = string.Empty;
}

/// <summary>
/// A search hit. <see cref="SrtId"/> is the id of the SUBTITLE (which the inventory keeps as provenance),
/// <see cref="FileId"/> the id of the FILE — only that one leads to the correct download.
/// </summary>
/// <param name="SrtId">The subtitle id (<c>data[].id</c>).</param>
/// <param name="FileId">The file id (<c>data[].attributes.files[0].file_id</c>).</param>
/// <param name="Language">The site's language (<c>de</c>).</param>
/// <param name="Release">The release name as the source writes it (may be empty or unusable).</param>
/// <param name="FileName">The file name at the source.</param>
/// <param name="HearingImpaired">True for the hearing-impaired version.</param>
/// <param name="Fps">The frame rate the entry names (0 = not specified).</param>
/// <param name="Downloads">The number of fetches (tie-breaker).</param>
/// <param name="Uploader">The uploader, when the source names it.</param>
/// <param name="Season">The season from <c>feature_details</c> (0 = none).</param>
/// <param name="Episode">The episode from <c>feature_details</c> (0 = none).</param>
/// <param name="FeatureTitle">The title the source lists for the entry.</param>
/// <param name="FeatureYear">The year the source lists for the entry.</param>
/// <param name="ParentImdbId">
/// The IMDb id of the SERIES (<c>feature_details.parent_imdb_id</c>) when the entry is an episode —
/// without it the series route (<c>parent_imdb_id</c> + season + episode) cannot be built.
/// </param>
public sealed record OsHit(
    string SrtId,
    string FileId,
    string Language,
    string Release,
    string FileName,
    bool HearingImpaired,
    double Fps,
    long Downloads,
    string? Uploader,
    int Season,
    int Episode,
    string? FeatureTitle,
    int? FeatureYear,
    string ParentImdbId = "");

/// <summary>The response of a search: status, hits, total count and — if it went wrong — the reason.</summary>
/// <param name="Status">The HTTP status of the fetch (0 = no response).</param>
/// <param name="Hits">The hits in the order of the source.</param>
/// <param name="TotalCount">The total count the source states.</param>
/// <param name="Reason">The source's plain text, or null.</param>
/// <param name="ResetUtc">The source's deadline on a throttle, or null.</param>
public sealed record OsSearchPage(
    int Status, IReadOnlyList<OsHit> Hits, int TotalCount, string? Reason, DateTime? ResetUtc)
{
    /// <summary>Gets a value indicating whether the fetch was successful.</summary>
    public bool Ok => Status is >= 200 and < 300;
}

/// <summary>
/// The redeemed download: the link, the file name and what is left of the daily quota.
/// </summary>
/// <param name="Status">The HTTP status of the redemption.</param>
/// <param name="Link">The address of the bytes, or empty.</param>
/// <param name="FileName">The file name the source names for the download.</param>
/// <param name="Remaining">What is still possible today; -1 when the source does not say.</param>
/// <param name="ResetUtc">When the counter is reset, or null.</param>
/// <param name="Reason">The source's plain text, when it provides one.</param>
public sealed record OsTicket(
    int Status, string Link, string FileName, int Remaining, DateTime? ResetUtc, string? Reason)
{
    /// <summary>Gets a value indicating whether a link is present.</summary>
    public bool Ok => Status is >= 200 and < 300 && Link.Length > 0;
}

/// <summary>
/// An upload to <c>POST /subtitles/upload</c>. <see cref="MovieHash"/> and <see cref="MovieSize"/>
/// describe the VIDEO FILE (not the subtitle); if they are missing, the mapping to the film stays empty —
/// exactly the state the route produces today anyway.
/// </summary>
/// <param name="Bytes">The raw SRT bytes.</param>
/// <param name="FileName">The file name of the subtitle (<c>subfilename</c>).</param>
/// <param name="SubLanguageId">The THREE-letter language code of the site (<c>ger</c>, <c>eng</c>).</param>
/// <param name="MovieFileName">The name of the video file (<c>moviefilename</c>).</param>
/// <param name="ImdbId">The IMDb id of the title, with or without <c>tt</c>.</param>
/// <param name="MovieHash">The OpenSubtitles hash of the video file (16 hex), when known.</param>
/// <param name="MovieSize">The size of the video file in bytes, when known.</param>
/// <param name="HearingImpaired">True for the hearing-impaired version.</param>
/// <param name="ForeignPartsOnly">True when the subtitle translates only foreign-language parts.</param>
/// <param name="HighDefinition">True when the source is HD.</param>
public sealed record OsUpload(
    byte[] Bytes,
    string FileName,
    string SubLanguageId,
    string MovieFileName,
    string? ImdbId,
    string? MovieHash,
    long? MovieSize,
    bool HearingImpaired,
    bool ForeignPartsOnly,
    bool HighDefinition);

/// <summary>The response of an upload: whether it was sent, the status and the source's plain text.</summary>
/// <param name="Sent">True when the request went out.</param>
/// <param name="Status">The HTTP status (0 = no response).</param>
/// <param name="Response">The source's plain text, truncated.</param>
public sealed record OsUploadResult(bool Sent, int Status, string? Response);

/// <summary>SR-20: what the upload route says about the permission of this consumer key.</summary>
public enum OsUploadPermission
{
    /// <summary>No information — no key, no login, or a response that decides nothing.</summary>
    Unknown,

    /// <summary>The key may send (the route rejected the empty payload on content).</summary>
    Granted,

    /// <summary>The key may not send (<c>403 uploads_not_enabled</c>).</summary>
    NotEnabled,
}

/// <summary>The account's numbers as <c>GET /infos/user</c> states them.</summary>
/// <param name="Status">The HTTP status of the fetch.</param>
/// <param name="Allowed">The daily limit of fetches (0 = unknown).</param>
/// <param name="Remaining">What is still possible today (-1 = unknown).</param>
/// <param name="ResetUtc">When the counter is reset, or null.</param>
/// <param name="Level">The account's level as the source writes it.</param>
/// <param name="Vip">True for a VIP account (1000 fetches per day instead of 20).</param>
/// <param name="Reason">The source's plain text, when it provides one.</param>
public sealed record OsAccount(
    int Status, int Allowed, int Remaining, DateTime? ResetUtc, string Level, bool Vip, string? Reason)
{
    /// <summary>Gets a value indicating whether the numbers could be read.</summary>
    public bool Ok => Status is >= 200 and < 300 && Reason is null;
}
