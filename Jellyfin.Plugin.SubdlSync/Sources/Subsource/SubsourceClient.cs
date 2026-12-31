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
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubScribe.Api;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubScribe.Sources.Subsource;

/// <summary>
/// The client of the fifth source: subsource.net via its REST interface
/// (<c>https://api.subsource.net/api/v1</c>). Like the fourth source this is a real API with JSON —
/// no HTML that has to be read.
/// <para>
/// MEASURED on 30.11.2026 with the real key, not guessed from the documentation: every request
/// carries <c>X-API-Key</c>, and every response carries <c>x-ratelimit-limit/-remaining/-reset/-window</c>
/// (plus the hour and the day). The search is <c>GET /movies/search?searchType=imdb&amp;imdb=tt…</c>
/// or <c>?searchType=text&amp;q=NAME</c>; the entries of a season are
/// <c>GET /subtitles?movieId=…&amp;language=…&amp;page=N&amp;limit=20</c>; the bytes are
/// <c>GET /subtitles/{id}/download</c> and arrive as a ZIP (<c>content-type: application/zip</c>).
/// </para>
/// <para>
/// THE FOUR PITFALLS OF THIS INTERFACE, all measured:
/// <list type="number">
/// <item><description>A SERIES is ONE entry PER SEASON — <c>Dark</c> S1 = 29047, S2 = 29171,
/// S3 = 29185, all with the same IMDb id. Whoever does not check the season too searches in season 1
/// when season 3 was asked for.</description></item>
/// <item><description>The language is the site's NAME (<c>german</c>), not ISO. An unknown
/// value returns ZERO entries, not all (<c>language=de</c> → 0 with 338 present). Every entry
/// carries its language itself — it is therefore ALWAYS checked on the entry.</description></item>
/// <item><description>There is NO episode parameter: <c>episode=1</c> and <c>episode=6</c> return
/// the same rows. The episode stands in the release name (<c>releaseInfo[0]</c>, e.g.
/// <c>06 In der Hoehle des Loewen</c>) — that is where <see cref="SubsourceEngine"/> reads it.</description></item>
/// <item><description>A season pack is NOT recognisable from <c>files</c> (there it reads <c>null</c>
/// even for a real pack); the feature is the release name, which names a season and no
/// episode.</description></item>
/// </list>
/// </para>
/// <para>
/// THE BRAKE IS A SPECIAL RULE OF THIS SOURCE (SR-41): a 429 is sat out ONCE — until the
/// reset from the response plus a freshly rolled extra per window
/// (<see cref="SubsourceBackoff"/>) — and then repeated. Only an exhausted DAILY QUOTA of the
/// fetches is not sat out: it is no window limit but the source for today
/// (SR-28). The client says so at the exit; what the run makes of it is not its business.
/// </para>
/// </summary>
public sealed class SubsourceClient
{
    /// <summary>The address of the interface, with version path — as every request carries it.</summary>
    public const string BaseUrl = "https://api.subsource.net/api/v1";

    /// <summary>The header that carries the key (measured).</summary>
    public const string ApiKeyHeader = "X-API-Key";

    /// <summary>
    /// The number of retries this client grants a 429 before it returns the response to the
    /// run: sit it out ONCE (SR-41) — the same rule as in the text above, as a number, so that
    /// it stands in one place.
    /// </summary>
    private const int WaitedRetries = 1;

    private readonly HttpClient _http;
    private readonly TimeProvider _clock;
    private readonly ILogger? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SubsourceClient"/> class.
    /// </summary>
    /// <param name="http">The run's HttpClient — passed in, never built here (boundary rule b).</param>
    /// <param name="clock">The run's clock, for the response deadline.</param>
    /// <param name="logger">The logger, or null (the wait time is logged).</param>
    public SubsourceClient(HttpClient http, TimeProvider? clock = null, ILogger? logger = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _clock = clock ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>Gets or sets the key (<c>X-API-Key</c>). It comes from the source's file.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Gets the status of the last request; 0 when no response arrived.</summary>
    public int LastStatus { get; private set; }

    /// <summary>
    /// Gets the deadline of the last 429, when the source named one — the time until which the
    /// response's window runs.
    /// </summary>
    public DateTime? LastResetUtc { get; private set; }

    /// <summary>
    /// SR-22: the debug channel of this client. Every request writes two lines ("API call", "API
    /// response → 200") via <see cref="SiteTrace"/>; the query string is dropped in the process, so that
    /// neither key nor search word gets into a log.
    /// </summary>
    public event Action<string>? DebugTrace;

    /// <summary>
    /// Searches titles and seasons. The response of a search by IMDb id yields, for a series,
    /// ONE entry PER SEASON (<c>season</c>).
    /// </summary>
    /// <param name="imdbId">The IMDb id (<c>tt…</c>), when known.</param>
    /// <param name="name">The name, when no id is available.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The entries, or the reason.</returns>
    public async Task<SubsourceLookup> SearchTitlesAsync(string? imdbId, string? name, CancellationToken ct)
    {
        // SR-41: the search starts without a status — "0 hits" and "no response" remain two statements.
        LastStatus = 0;

        string path = string.IsNullOrWhiteSpace(imdbId)
            ? "/movies/search?searchType=text&q=" + Uri.EscapeDataString((name ?? string.Empty).Trim())
            : "/movies/search?searchType=imdb&imdb=" + Uri.EscapeDataString(imdbId.Trim());

        Raw response = await SendAsync(path, ct).ConfigureAwait(false);
        if (response.Status is < 200 or >= 300)
        {
            return new SubsourceLookup(false, response.Status, Array.Empty<SubsourceTitle>(), response.Reason);
        }

        var title = new List<SubsourceTitle>();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(response.Body);
            if (!doc.RootElement.TryGetProperty("data", out JsonElement data)
                || data.ValueKind != JsonValueKind.Array)
            {
                return new SubsourceLookup(true, response.Status, title, null);
            }

            foreach (JsonElement entry in data.EnumerateArray())
            {
                int movieId = Zahl(entry, "movieId");
                if (movieId <= 0)
                {
                    continue;
                }

                title.Add(new SubsourceTitle(
                    movieId,
                    Text(entry, "title") ?? string.Empty,
                    Text(entry, "type") ?? string.Empty,
                    Zahl(entry, "season"),
                    Text(entry, "imdbId"),
                    Zahl(entry, "releaseYear"),
                    Zahl(entry, "subtitleCount")));
            }
        }
        catch (JsonException ex)
        {
            return new SubsourceLookup(false, response.Status, Array.Empty<SubsourceTitle>(), ex.Message);
        }

        return new SubsourceLookup(true, response.Status, title, null);
    }

    /// <summary>
    /// Reads ONE page of the entries of a title (for a series: of ONE season).
    /// </summary>
    /// <param name="movieId">The number of the title at the site — for a series that of the season.</param>
    /// <param name="siteLanguage">The language name as the site keeps it, or null for all.</param>
    /// <param name="page">The page, starting at 1.</param>
    /// <param name="limit">Entries per page (the site takes 20 as default).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The entries of this page, the number of pages and the reason on an error.</returns>
    public async Task<SubsourcePage> SubtitlesAsync(
        int movieId, string? siteLanguage, int page, int limit, CancellationToken ct)
    {
        // SR-41: the page starts without a status; what it does not fetch is no response.
        LastStatus = 0;

        var path = new StringBuilder("/subtitles?movieId=")
            .Append(movieId.ToString(CultureInfo.InvariantCulture))
            .Append("&page=").Append(Math.Max(1, page).ToString(CultureInfo.InvariantCulture))
            .Append("&limit=").Append(Math.Clamp(limit, 1, 50).ToString(CultureInfo.InvariantCulture));

        if (!string.IsNullOrWhiteSpace(siteLanguage))
        {
            path.Append("&language=").Append(Uri.EscapeDataString(siteLanguage.Trim()));
        }

        Raw response = await SendAsync(path.ToString(), ct).ConfigureAwait(false);
        if (response.Status is < 200 or >= 300)
        {
            return new SubsourcePage(false, response.Status, Array.Empty<SubsourceEntry>(), 0, response.Reason);
        }

        var eintraege = new List<SubsourceEntry>();
        int pages = 0;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(response.Body);
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("pagination", out JsonElement pagination)
                && pagination.ValueKind == JsonValueKind.Object)
            {
                pages = Zahl(pagination, "pages");
            }

            if (!root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
            {
                return new SubsourcePage(true, response.Status, eintraege, pages, null);
            }

            foreach (JsonElement entry in data.EnumerateArray())
            {
                int subtitleId = Zahl(entry, "subtitleId");
                if (subtitleId <= 0)
                {
                    continue;
                }

                eintraege.Add(new SubsourceEntry(
                    subtitleId,
                    Zahl(entry, "movieId"),
                    Text(entry, "language") ?? string.Empty,
                    Lesen(entry, "releaseInfo"),
                    entry.TryGetProperty("hearingImpaired", out JsonElement hi)
                        && hi.ValueKind == JsonValueKind.True,
                    Zahl(entry, "files"),
                    Rate(entry, "framerate"),
                    Zahl(entry, "downloads")));
            }
        }
        catch (JsonException ex)
        {
            return new SubsourcePage(false, response.Status, Array.Empty<SubsourceEntry>(), 0, ex.Message);
        }

        return new SubsourcePage(true, response.Status, eintraege, pages, null);
    }

    /// <summary>
    /// Fetches the bytes of ONE entry. The source answers with a ZIP (<c>application/zip</c>) in
    /// which the subtitle lies — unpacking happens in the engine, because the container is held there
    /// against the wanted episode.
    /// </summary>
    /// <param name="subtitleId">The identifier of the entry (<c>subtitleId</c>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The archive, its name from the response and the status.</returns>
    public async Task<SubsourceFile> DownloadAsync(int subtitleId, CancellationToken ct)
    {
        if (subtitleId <= 0)
        {
            return new SubsourceFile(0, Array.Empty<byte>(), null, "no subtitle id");
        }

        string path = "/subtitles/" + subtitleId.ToString(CultureInfo.InvariantCulture) + "/download";
        Raw response = await SendAsync(path, ct).ConfigureAwait(false);
        if (response.Status is < 200 or >= 300)
        {
            return new SubsourceFile(response.Status, Array.Empty<byte>(), null, response.Reason);
        }

        return new SubsourceFile(response.Status, response.Body, response.FileName, null);
    }

    /// <summary>
    /// The indicator's probe: ONE fetch of the latest arrivals (<c>/subtitles/recent?limit=1</c>) — the
    /// cheapest way to check the key (measured: 200 with a key, 401 without a valid one).
    /// It remembers NOTHING: every check is a request (SR-21).
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The HTTP status; 0 when no response arrived.</returns>
    public async Task<int> ProbeAsync(CancellationToken ct)
    {
        Raw response = await SendAsync("/subtitles/recent?limit=1", ct).ConfigureAwait(false);
        return response.Status;
    }

    /// <summary>
    /// SR-24: the three buckets as the source names them in its headers — read with the cheapest call
    /// (<c>/subtitles/recent?limit=1</c>, the same way as the indicator). That way the run knows BEFORE
    /// the next call whether the source has to pause; only the minute window is waited for.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Status and the buckets that were read.</returns>
    public async Task<SubsourceQuota> CountersAsync(CancellationToken ct)
    {
        Raw response = await SendAsync("/subtitles/recent?limit=1", ct).ConfigureAwait(false);
        return new SubsourceQuota(
            response.Status,
            response.WindowSeconds,
            response.ResetUtc,
            response.HourRemaining,
            response.DayRemaining,
            response.HourLimit,
            response.DayLimit);
    }

    /// <summary>
    /// The ONE way out: set headers, send, read the window limit from the headers
    /// and — on a 429 that is NOT an exhausted daily quota — sit it out once and
    /// repeat (SR-41).
    /// </summary>
    /// <param name="path">Path including query, from <c>/</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Status, body, deadline, window and the source's plain text.</returns>
    private async Task<Raw> SendAsync(string path, CancellationToken ct)
    {
        Raw response = await AttemptAsync(path, ct).ConfigureAwait(false);

        for (int currentAttempt = 0; currentAttempt < WaitedRetries; currentAttempt++)
        {
            // SR-24 (operator announcement 30.11.2026: "In the daily or hourly limit subsource then goes into
            // pause for the run. Sit out the minute limit but with plus 2 plus 5 seconds jitter then"): only
            // the MINUTE window is sat out. If the hourly or the daily bucket stands at 0, the
            // source gives up — no waiting, no retrying; the run takes it out of the chain for the rest
            // (SR-28), and the next anchor brings it back.
            if (response.Status != 429 || TageskontingentErschoepft(response.Body)
                || IsResponseExhausted(response) || !SubsourceBackoff.IsWaitedOut(response.WindowSeconds))
            {
                break;
            }

            LastResetUtc = response.ResetUtc;
            await SubsourceBackoff.WaitAsync(
                "subsource", response.WindowSeconds, response.ResetUtc, _clock, _logger, null, ct)
                .ConfigureAwait(false);

            response = await AttemptAsync(path, ct).ConfigureAwait(false);
        }

        return response;
    }

    /// <summary>
    /// ONE fetch without retry. The response's deadline and window are read along, because the
    /// wait time of the special rule comes from them.
    /// </summary>
    /// <param name="path">Path including query.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The response.</returns>
    private async Task<Raw> AttemptAsync(string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + path);
        request.Headers.TryAddWithoutValidation(ApiKeyHeader, ApiKey);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        string adresse = BaseUrl + path;
        DebugTrace?.Invoke(SiteTrace.Call("GET", adresse));

        using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        byte[] body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        LastStatus = (int)response.StatusCode;

        int fenster = SubsourceBackoff.WindowOf(Header(response, "x-ratelimit-window"));
        DateTime? frist = ResetOf(Header(response, "x-ratelimit-reset"));

        DebugTrace?.Invoke(SiteTrace.Response(
            "GET", adresse, LastStatus,
            LastStatus == 200
                ? body.Length.ToString(CultureInfo.InvariantCulture) + " bytes"
                : null));

        // SR-24: the source names all three buckets in the same response — hour and day are
        // read along, so that the run knows BEFORE the next call whether the source has to pause.
        return new Raw(
            LastStatus,
            body,
            fenster,
            frist,
            ReasonOf(body),
            string.IsNullOrWhiteSpace(Header(response, "content-disposition"))
                ? null
                : FileNameOf(Header(response, "content-disposition")),
            Zahl(Header(response, "x-ratelimit-remaining-hour")),
            Zahl(Header(response, "x-ratelimit-remaining-day")),
            Zahl(Header(response, "x-ratelimit-limit-hour")),
            Zahl(Header(response, "x-ratelimit-limit-day")));
    }

    /// <summary>
    /// Does the response name an exhausted DAILY QUOTA of the fetches? That is the one 429 that is
    /// NOT waited for (SR-28): it only opens again tomorrow, and a wait of 30 to 300
    /// minutes (SR-41) ends in the same response.
    /// <para>
    /// It is recognised by the plain text of the response, because the interface keeps no field of its own and
    /// no header of its own for it (measured on all responses of 30.11.2026: there are only the
    /// request windows <c>x-ratelimit-*</c>). An exhausted fetch quota could NOT be brought
    /// about without consuming the day — the recognition is therefore a reading of the text and
    /// not a measurement; it is deliberately narrow ("download" AND a word for "used up").
    /// </para>
    /// </summary>
    /// <param name="body">The body of the response.</param>
    /// <returns>True when the source names an exhausted fetch quota.</returns>
    private static bool TageskontingentErschoepft(byte[] body)
    {
        if (body.Length == 0)
        {
            return false;
        }

        string text = Encoding.UTF8.GetString(body);
        if (text.IndexOf("download", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return false;
        }

        return text.Contains("limit", StringComparison.OrdinalIgnoreCase)
            || text.Contains("quota", StringComparison.OrdinalIgnoreCase)
            || text.Contains("exceed", StringComparison.OrdinalIgnoreCase)
            || text.Contains("reached", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The plain text of a refusal: the source writes <c>{"error":…,"message":…}</c>. Without a readable
    /// body the first part of the text remains, shortened.
    /// </summary>
    /// <param name="body">The body.</param>
    /// <returns>The reason, or null.</returns>
    private static string? ReasonOf(byte[] body)
    {
        if (body.Length == 0)
        {
            return null;
        }

        string text = Encoding.UTF8.GetString(body);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(text);
            foreach (string field in new[] { "message", "error" })
            {
                if (doc.RootElement.TryGetProperty(field, out JsonElement value)
                    && value.ValueKind == JsonValueKind.String
                    && value.GetString() is { Length: > 0 } sentence)
                {
                    return sentence;
                }
            }
        }
        catch (JsonException)
        {
            // No JSON (for instance an HTML error page from Cloudflare) — the text itself is the statement.
        }

        string brief = text.Trim();
        return brief.Length == 0
            ? null
            : brief.Length > 300 ? brief[..300] : brief;
    }

    /// <summary>Reads a header of the response, or null.</summary>
    /// <param name="response">The response.</param>
    /// <param name="name">The name of the header.</param>
    /// <returns>The value, or null.</returns>
    private static string? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out IEnumerable<string>? values)
            ? values.FirstOrDefault()
            : null;



    /// <summary>
    /// SR-24: does the hourly or the daily bucket of this response stand at 0? Then the source is paused for the
    /// rest of the run — it is not waited for.
    /// </summary>
    /// <param name="response">The response together with the headers read.</param>
    /// <returns>True when hour or day are exhausted.</returns>
    private static bool IsResponseExhausted(Raw response)
        => response.HourRemaining is 0 || response.DayRemaining is 0;

    /// <summary>
    /// Reads an integer from a header; everything unreadable is <c>null</c> (no number).
    /// </summary>
    /// <param name="value">The value of the header, or null.</param>
    /// <returns>The number, or null.</returns>
    private static int? Zahl(string? value)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? number : null;

    private static DateTime? ResetOf(string? value)
        => DateTime.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out DateTime frist)
            ? frist
            : null;

    /// <summary>The file name from <c>content-disposition</c> —</summary>
    /// <param name="value">The value of the header.</param>
    /// <returns>The name, or null.</returns>
    private static string? FileNameOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        int start = value.IndexOf('"', StringComparison.Ordinal);
        int ende = start < 0 ? -1 : value.IndexOf('"', start + 1);
        return start >= 0 && ende > start ? value[(start + 1)..ende] : null;
    }

    /// <summary>A number from a JSON object; 0 when it is missing or not a number.</summary>
    /// <param name="objekt">The object.</param>
    /// <param name="name">The field name.</param>
    /// <returns>The number.</returns>
    private static int Zahl(JsonElement objekt, string name)
        => objekt.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out int number)
            ? number
            : 0;

    /// <summary>A text from a JSON object; null when it is missing.</summary>
    /// <param name="objekt">The object.</param>
    /// <param name="name">The field name.</param>
    /// <returns>The text.</returns>
    private static string? Text(JsonElement objekt, string name)
        => objekt.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// A frame rate from a JSON object. The source writes it as text and states "N/A" when it
    /// knows none — both are 0, not guessed.
    /// </summary>
    /// <param name="objekt">The object.</param>
    /// <param name="name">The field name.</param>
    /// <returns>The rate, or 0.</returns>
    private static double Rate(JsonElement objekt, string name)
    {
        if (!objekt.TryGetProperty(name, out JsonElement value))
        {
            return 0;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String
            && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double roh)
            ? roh
            : 0;
    }

    /// <summary>
    /// A field that is a LIST of strings (<c>releaseInfo</c>), as a list — empty when it
    /// is missing. The list is the only place where the site names an episode.
    /// </summary>
    /// <param name="objekt">The object.</param>
    /// <param name="name">The field name.</param>
    /// <returns>The strings in the source's order.</returns>
    private static IReadOnlyList<string> Lesen(JsonElement objekt, string name)
    {
        if (!objekt.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        var list = new List<string>();
        foreach (JsonElement entry in value.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { Length: > 0 } sentence)
            {
                list.Add(sentence);
            }
        }

        return list;
    }

    /// <summary>
    /// SR-24: the two large buckets of a response as they stand in the headers
    /// (<c>x-ratelimit-remaining-hour</c>, <c>-day</c>); <c>null</c> means: the response named no number.
    /// </summary>
    /// <param name="Status">The HTTP status of the call with which they were read.</param>
    /// <param name="WindowSeconds">The window of the response, in seconds.</param>
    /// <param name="ResetUtc">The deadline from <c>x-ratelimit-reset</c>, when the response named one.</param>
    /// <param name="HourRemaining">The remainder in the hourly bucket, or null.</param>
    /// <param name="DayRemaining">The remainder in the daily bucket, or null.</param>
    /// <param name="HourLimit">The cap of the hourly bucket, or null.</param>
    /// <param name="DayLimit">The cap of the daily bucket, or null.</param>
    public sealed record SubsourceQuota(
        int Status, int WindowSeconds, DateTime? ResetUtc, int? HourRemaining, int? DayRemaining,
        int? HourLimit = null, int? DayLimit = null);

    /// <summary>A raw response: status, body, window, deadline, source text, file name and bucket data.</summary>
    /// <param name="Status">The HTTP status.</param>
    /// <param name="Body">The body.</param>
    /// <param name="WindowSeconds">The window from <c>x-ratelimit-window</c>.</param>
    /// <param name="ResetUtc">The deadline from <c>x-ratelimit-reset</c>.</param>
    /// <param name="Reason">The source's plain text.</param>
    /// <param name="FileName">The name from <c>content-disposition</c>.</param>
    /// <param name="HourRemaining">The remainder in the hourly bucket, or null.</param>
    /// <param name="DayRemaining">The remainder in the daily bucket, or null.</param>
    /// <param name="HourLimit">The cap of the hourly bucket, or null.</param>
    /// <param name="DayLimit">The cap of the daily bucket, or null.</param>
    private sealed record Raw(
        int Status, byte[] Body, int WindowSeconds, DateTime? ResetUtc, string? Reason, string? FileName,
        int? HourRemaining = null, int? DayRemaining = null,
        // SR-40: the LIMITS of the two large buckets — without them no bar can be right. Measured
        // 30.11.2026: x-ratelimit-limit-hour = 1800, x-ratelimit-limit-day = 7200.
        int? HourLimit = null, int? DayLimit = null);
}

/// <summary>
/// A title from the search — for a series ONE entry PER SEASON (<c>season</c>).
/// </summary>
/// <param name="MovieId">The number of the title at the site (for a series that of the season).</param>
/// <param name="Title">The title as the site writes it.</param>
/// <param name="Type">The kind at the site: <c>movie</c> or <c>tvseries</c>.</param>
/// <param name="Season">The season (0 when the entry names none).</param>
/// <param name="ImdbId">The IMDb id, when the site names one.</param>
/// <param name="ReleaseYear">The year, when the site names one.</param>
/// <param name="SubtitleCount">The number of subtitles that the site names for the entry.</param>
public sealed record SubsourceTitle(
    int MovieId, string Title, string Type, int Season, string? ImdbId, int ReleaseYear, int SubtitleCount);

/// <summary>
/// ONE entry of the subtitle list. <see cref="ReleaseInfo"/> is the list of release names — the
/// only place where the site names an episode.
/// </summary>
/// <param name="SubtitleId">The identifier of the entry (the handle of the fetch).</param>
/// <param name="MovieId">The number of the title it belongs to.</param>
/// <param name="Language">The language name as the site keeps it.</param>
/// <param name="ReleaseInfo">The release names in the source's order.</param>
/// <param name="HearingImpaired">True for the hearing-impaired version.</param>
/// <param name="Files">The number of files the entry names (0 = no statement; even a pack
/// often names <c>null</c> here, as measured).</param>
/// <param name="Fps">The frame rate the entry names (0 = no statement).</param>
/// <param name="Downloads">The number of fetches the entry names.</param>
public sealed record SubsourceEntry(
    int SubtitleId,
    int MovieId,
    string Language,
    IReadOnlyList<string> ReleaseInfo,
    bool HearingImpaired,
    int Files,
    double Fps,
    long Downloads);

/// <summary>The response of a title search.</summary>
/// <param name="Ok">True when the source answered with 2xx.</param>
/// <param name="Status">The HTTP status.</param>
/// <param name="Titles">The entries.</param>
/// <param name="Reason">The source's plain text when something went wrong.</param>
public sealed record SubsourceLookup(bool Ok, int Status, IReadOnlyList<SubsourceTitle> Titles, string? Reason);

/// <summary>The response of one page of the subtitle list.</summary>
/// <param name="Ok">True when the source answered with 2xx.</param>
/// <param name="Status">The HTTP status.</param>
/// <param name="Entries">The entries of this page.</param>
/// <param name="Pages">The number of pages the response names.</param>
/// <param name="Reason">The source's plain text when something went wrong.</param>
public sealed record SubsourcePage(
    bool Ok, int Status, IReadOnlyList<SubsourceEntry> Entries, int Pages, string? Reason);

/// <summary>The response to a fetch: the ZIP, its name from the response, status and reason.</summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="Bytes">The bytes of the ZIP.</param>
/// <param name="FileName">The name from <c>content-disposition</c>, when the response names one.</param>
/// <param name="Reason">The source's plain text when something went wrong.</param>
public sealed record SubsourceFile(int Status, byte[] Bytes, string? FileName, string? Reason)
{
    /// <summary>Gets a value indicating whether the response carries usable bytes.</summary>
    public bool Ok => Status is >= 200 and < 300 && Bytes.Length > 0;
}
