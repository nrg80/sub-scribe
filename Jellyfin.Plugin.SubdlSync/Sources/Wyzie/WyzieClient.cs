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
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.SubScribe.Sources.Wyzie;

/// <summary>
/// The client of sub.wyzie.io — a JSON interface in front of thirteen subtitle libraries.
/// <para>
/// THREE MEASURED PROPERTIES SHAPE THIS CLIENT (20.12.2026):
/// </para>
/// <list type="number">
/// <item>THE KEY GOES IN THE QUERY, not in a header. <c>X-Wyzie-Key</c> is advertised in the docs and
/// answered with <c>401 API key required</c>; only <c>&amp;key=…</c> works. That is why no request URL
/// of this client may ever reach a log line — it carries the key.
/// <see cref="Redacted"/> is the only form that may be logged.</item>
/// <item>THE DOWNLOAD IS THE HIT'S OWN URL. <c>/search</c> hands out a token link per row
/// (<c>…?format=srt&amp;encoding=UTF-8&amp;tok=…</c>) that needs no key, lasts 60 days and opens only that
/// one file. Measured: <c>text/plain</c>, a plain SRT, no ZIP.</item>
/// <item>THE SEARCH IS BILLED PER SOURCE. <c>source=charlie,oscar</c> costs two requests, four free
/// sources cost four. <c>machine=exclude</c> drops machine-translated rows and costs nothing extra.</item>
/// </list>
/// </summary>
public sealed class WyzieClient
{
    /// <summary>The address of the interface.</summary>
    public const string BaseUrl = "https://sub.wyzie.io";

    private static readonly JsonDocumentOptions JsonOptions = new() { AllowTrailingCommas = true };

    private readonly HttpClient _http;
    private readonly string _key;
    private readonly Action<string>? _trace;

    /// <summary>
    /// Initializes a new instance of the <see cref="WyzieClient"/> class.
    /// </summary>
    /// <param name="http">The run's HttpClient — passed in, never built here.</param>
    /// <param name="key">The API key of this source's own file.</param>
    /// <param name="trace">Optional recorder (diagnostics only; never gets a URL).</param>
    public WyzieClient(HttpClient http, string key, Action<string>? trace = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _key = key ?? string.Empty;
        _trace = trace;
    }

    /// <summary>Gets the status of the last response (0 = no fetch).</summary>
    public int LastStatus { get; private set; }

    /// <summary>Gets what the last answer cost in requests (header <c>X-Wyzie-Cost</c>).</summary>
    public int LastCost { get; private set; }

    /// <summary>Gets the balance the last answer reported (header <c>X-Wyzie-Balance</c>).</summary>
    public int? LastBalance { get; private set; }

    /// <summary>Gets the seconds the source asked to wait, when it named any.</summary>
    public int? RetryAfterSeconds { get; private set; }

    /// <summary>
    /// F-M769: sets the status to null — without this null point a search that sends no request
    /// inherits the status of the previous one and claims an answer it never received.
    /// </summary>
    public void ResetStatus()
    {
        LastStatus = 0;
        LastCost = 0;
        LastBalance = null;
        RetryAfterSeconds = null;
    }

    /// <summary>
    /// Searches the enabled libraries for one title. One call covers every source named — the
    /// interface asks them and bills one request per source.
    /// </summary>
    /// <param name="imdbId">The IMDb id (<c>tt…</c>).</param>
    /// <param name="language">One language code or a comma-separated list of them (F-M1139).</param>
    /// <param name="sources">The enabled codenames.</param>
    /// <param name="excludeMachine">Drops machine-translated and AI rows (<c>machine=exclude</c>).</param>
    /// <param name="season">The season, when it is a series.</param>
    /// <param name="episode">The episode, when one is meant.</param>
    /// <param name="hearingImpaired">True for the hearing-impaired variant, null for any.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The hits and the status; an empty list with status 0 when no request went out.</returns>
    /// <summary>
    /// F-M1187: builds the address of one search. Pure — no HTTP, no state, no key in the result
    /// beyond the one handed in; that makes a dry run possible (T758) and keeps the language
    /// parameter in ONE place.
    /// </summary>
    /// <param name="baseUrl">Service base.</param>
    /// <param name="imdbId">The title id.</param>
    /// <param name="language">Comma separated list of languages, or null.</param>
    /// <param name="sources">The sub-sources.</param>
    /// <param name="excludeMachine">Exclude machine translations.</param>
    /// <param name="season">Season, when a series.</param>
    /// <param name="episode">Episode, when one is meant.</param>
    /// <param name="hearingImpaired">True for the HI variant.</param>
    /// <param name="key">API key.</param>
    /// <returns>The full address.</returns>
    public static string SearchUrl(
        string baseUrl,
        string imdbId,
        string? language,
        IReadOnlyList<string> sources,
        bool excludeMachine,
        int? season,
        int? episode,
        bool? hearingImpaired,
        string key)
    {
        string adresse = baseUrl + "/search?id=" + Uri.EscapeDataString(imdbId.Trim());

        // F-M1139: the query names the languages it wants, comma separated — a search costs one
        // request per source whatever the list holds, and a query without the parameter answers every
        // language at the same price, which is what the first build used; the local narrowing then
        // dropped everything (706 answers, 0 candidates, 24.–26.12.2026).
        if (!string.IsNullOrWhiteSpace(language))
        {
            adresse += "&language=" + Uri.EscapeDataString(language);
        }

        if (sources.Count > 0)
        {
            adresse += "&source=" + Uri.EscapeDataString(string.Join(",", sources));
        }

        if (season is > 0)
        {
            adresse += "&season=" + season.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (episode is > 0)
        {
            adresse += "&episode=" + episode.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (hearingImpaired == true)
        {
            adresse += "&hi=true";
        }

        if (excludeMachine)
        {
            adresse += "&machine=exclude";
        }

        return adresse + "&key=" + Uri.EscapeDataString(key);
    }

    public async Task<WyzieAnswer> SearchAsync(
        string imdbId,
        string? language,
        IReadOnlyList<string> sources,
        bool excludeMachine,
        int? season,
        int? episode,
        bool? hearingImpaired,
        CancellationToken ct)
    {
        ResetStatus();

        // F-M1187: die Adresse entsteht in EINER reinen Funktion — damit ist sie ohne Netz pruefbar
        // (Trockenlauf) und es gibt keine zweite Stelle, die eine Sprache vergessen kann.
        string adresse = SearchUrl(BaseUrl, imdbId, language, sources, excludeMachine, season, episode, hearingImpaired, _key);

        // F-M1186: der Aufruf wird mitgeschrieben, der Schluessel maskiert. Ohne diese Zeile ist im
        // Log nirgends zu sehen, WELCHE Sprache und welche Seite wirklich gefragt wurde — genau daran
        // hing am 26./27.12.2026 die Frage "klappt wyzie noch?".
        _trace?.Invoke("wyzie search: " + adresse.Replace(_key, "***", StringComparison.Ordinal));

        try
        {
            using HttpResponseMessage antwort = await _http
                .GetAsync(adresse, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);

            LiesKopfzeilen(antwort);
            string rumpf = await antwort.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            LastStatus = (int)antwort.StatusCode;

            if (!antwort.IsSuccessStatusCode)
            {
                return new WyzieAnswer(Array.Empty<WyzieHit>(), LastStatus, LiesFehler(rumpf));
            }

            return new WyzieAnswer(ParseHits(rumpf), LastStatus, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LastStatus = 0;
            return new WyzieAnswer(Array.Empty<WyzieHit>(), 0, ex.Message);
        }
    }

    /// <summary>
    /// Fetches the bytes behind a hit's token link. The link carries its own authorisation
    /// (<c>tok</c>), so no key is sent here — and none may appear in a log line.
    /// </summary>
    /// <param name="url">The <c>url</c> field of a hit.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The bytes, the status and the declared content type; empty bytes on a failure.</returns>
    public async Task<(byte[] Bytes, int Status, string? ContentType)> DownloadAsync(string url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return (Array.Empty<byte>(), 0, null);
        }

        try
        {
            using HttpResponseMessage antwort = await _http
                .GetAsync(url, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);

            LiesKopfzeilen(antwort);
            LastStatus = (int)antwort.StatusCode;
            if (!antwort.IsSuccessStatusCode)
            {
                return (Array.Empty<byte>(), LastStatus, antwort.Content.Headers.ContentType?.MediaType);
            }

            byte[] bytes = await antwort.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            return (bytes, LastStatus, antwort.Content.Headers.ContentType?.MediaType);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LastStatus = 0;
            _trace?.Invoke("wyzie download failed: " + ex.Message);
            return (Array.Empty<byte>(), 0, null);
        }
    }

    /// <summary>
    /// Reads the account: balance, day window and reset. This route is FREE on every key
    /// (measured: <c>X-Wyzie-Cost: 0</c>) and is therefore the quota source of this engine.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The usage, or null when it could not be read.</returns>
    public async Task<WyzieUsage?> UsageAsync(CancellationToken ct)
    {
        string adresse = BaseUrl + "/usage?key=" + Uri.EscapeDataString(_key);

        try
        {
            using HttpResponseMessage antwort = await _http.GetAsync(adresse, ct).ConfigureAwait(false);
            LastStatus = (int)antwort.StatusCode;
            if (!antwort.IsSuccessStatusCode)
            {
                return null;
            }

            string rumpf = await antwort.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseUsage(rumpf);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            LastStatus = 0;
            return null;
        }
    }

    /// <summary>Knocks at the interface with a valid key — the cheapest possible question.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The HTTP status; 0 when nothing answered.</returns>
    public async Task<int> ProbeAsync(CancellationToken ct)
    {
        WyzieUsage? nutzung = await UsageAsync(ct).ConfigureAwait(false);
        return nutzung is null ? LastStatus : 200;
    }

    /// <summary>
    /// The hits of a search answer.
    /// </summary>
    /// <param name="json">The body.</param>
    /// <returns>The hits in the order of the answer (best first when the API ranked them).</returns>
    public static IReadOnlyList<WyzieHit> ParseHits(string? json)
    {
        var treffer = new List<WyzieHit>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return treffer;
        }

        try
        {
            using JsonDocument dokument = JsonDocument.Parse(json, JsonOptions);
            if (dokument.RootElement.ValueKind != JsonValueKind.Array)
            {
                return treffer;
            }

            foreach (JsonElement zeile in dokument.RootElement.EnumerateArray())
            {
                if (ParseHit(zeile) is { } treffer1)
                {
                    treffer.Add(treffer1);
                }
            }
        }
        catch (JsonException)
        {
            return treffer;
        }

        return treffer;
    }

    /// <summary>
    /// F-M1143 (Betreiber 23.12.2026: "Bau ein bitte"): ONE question for a whole season —
    /// <c>GET /search/season</c> lists the season's aired episodes and answers, for each of them, the
    /// subtitle the service itself picked (<c>best=1</c>). Documented under
    /// <c>https://sub.wyzie.io/openapi.json</c> ("The best subtitle for every episode of a season",
    /// measured 23.12.2026: <c>tt0212671</c> season 4 episode 10 answered in 3,5 s with cost 1).
    /// <para>
    /// The price is named by the document: episodes × one search, charged up front. It is therefore
    /// NOT cheaper than asking each episode — only fewer requests, and the answer can be kept whole.
    /// </para>
    /// </summary>
    /// <param name="imdbId">The IMDb id (<c>tt…</c>).</param>
    /// <param name="season">The season number.</param>
    /// <param name="language">One language, or null for the service's default.</param>
    /// <param name="sources">The enabled codenames.</param>
    /// <param name="excludeMachine">Drops machine-translated and AI rows.</param>
    /// <param name="episodes">Only these episodes ("numbers and ranges"), or null for the whole season.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The rows of the season and the status; an empty list with status 0 when nothing went out.</returns>
    public async Task<WyzieSeasonAnswer> SearchSeasonAsync(
        string imdbId,
        int season,
        string? language,
        IReadOnlyList<string> sources,
        bool excludeMachine,
        string? episodes,
        CancellationToken ct)
    {
        ResetStatus();

        string adresse = BaseUrl + "/search/season?id=" + Uri.EscapeDataString(imdbId.Trim())
            + "&season=" + season.ToString(CultureInfo.InvariantCulture);

        if (!string.IsNullOrWhiteSpace(language))
        {
            adresse += "&language=" + Uri.EscapeDataString(language);
        }

        if (sources.Count > 0)
        {
            adresse += "&source=" + Uri.EscapeDataString(string.Join(",", sources));
        }

        if (!string.IsNullOrWhiteSpace(episodes))
        {
            adresse += "&episodes=" + Uri.EscapeDataString(episodes.Trim());
        }

        if (excludeMachine)
        {
            adresse += "&machine=exclude";
        }

        adresse += "&key=" + Uri.EscapeDataString(_key);

        try
        {
            using HttpResponseMessage antwort = await _http
                .GetAsync(adresse, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);

            LiesKopfzeilen(antwort);
            string rumpf = await antwort.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            LastStatus = (int)antwort.StatusCode;

            if (!antwort.IsSuccessStatusCode)
            {
                return new WyzieSeasonAnswer(Array.Empty<WyzieSeasonRow>(), Array.Empty<int>(), LastStatus, LiesFehler(rumpf));
            }

            (IReadOnlyList<WyzieSeasonRow> zeilen, IReadOnlyList<int> offen) = ParseSeason(rumpf);
            return new WyzieSeasonAnswer(zeilen, offen, LastStatus, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LastStatus = 0;
            return new WyzieSeasonAnswer(Array.Empty<WyzieSeasonRow>(), Array.Empty<int>(), 0, ex.Message);
        }
    }

    /// <summary>
    /// The rows of a season answer — one per episode the service could fill. Episodes it left
    /// <c>pending</c> are reported beside the rows, so the caller can ask for them again.
    /// </summary>
    /// <param name="json">The body.</param>
    /// <returns>The rows and the pending episode numbers.</returns>
    public static (IReadOnlyList<WyzieSeasonRow> Rows, IReadOnlyList<int> Pending) ParseSeason(string? json)
    {
        var zeilen = new List<WyzieSeasonRow>();
        var offen = new List<int>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return (zeilen, offen);
        }

        try
        {
            using JsonDocument dokument = JsonDocument.Parse(json, JsonOptions);
            JsonElement wurzel = dokument.RootElement;
            if (wurzel.ValueKind != JsonValueKind.Object)
            {
                return (zeilen, offen);
            }

            if (wurzel.TryGetProperty("pending", out JsonElement wartend) && wartend.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement eintrag in wartend.EnumerateArray())
                {
                    if (eintrag.ValueKind == JsonValueKind.Number && eintrag.TryGetInt32(out int nummer) && nummer > 0)
                    {
                        offen.Add(nummer);
                    }
                }
            }

            if (!wurzel.TryGetProperty("results", out JsonElement liste) || liste.ValueKind != JsonValueKind.Array)
            {
                return (zeilen, offen);
            }

            foreach (JsonElement eintrag in liste.EnumerateArray())
            {
                if (eintrag.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                int folge = Zahl(eintrag, "episode");
                if (folge <= 0 || !Wahr(eintrag, "ok"))
                {
                    continue;
                }

                if (!eintrag.TryGetProperty("subtitle", out JsonElement untertitel) || untertitel.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (ParseHit(untertitel) is { } treffer)
                {
                    zeilen.Add(new WyzieSeasonRow(folge, Text(eintrag, "name"), treffer));
                }
            }
        }
        catch (JsonException)
        {
            return (zeilen, offen);
        }

        return (zeilen, offen);
    }

    /// <summary>
    /// One row of a search answer — the field reading both the list answer and the season answer use.
    /// </summary>
    /// <param name="zeile">The JSON object of one hit.</param>
    /// <returns>The hit, or null when the object names no id or no link.</returns>
    private static WyzieHit? ParseHit(JsonElement zeile)
    {
        if (zeile.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string id = Text(zeile, "id");
        string url = Text(zeile, "url");
        if (id.Length == 0 || url.Length == 0)
        {
            return null;
        }

        var releases = new List<string>();
        if (zeile.TryGetProperty("releases", out JsonElement liste) && liste.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement eintrag in liste.EnumerateArray())
            {
                if (eintrag.ValueKind == JsonValueKind.String)
                {
                    string? wert = eintrag.GetString();
                    if (!string.IsNullOrWhiteSpace(wert))
                    {
                        releases.Add(wert);
                    }
                }
            }
        }

        return new WyzieHit(
            id,
            url,
            Text(zeile, "language"),
            Wahr(zeile, "isHearingImpaired"),
            Wahr(zeile, "ai"),
            Wahr(zeile, "machine"),
            Text(zeile, "release"),
            releases,
            Text(zeile, "fileName"),
            Text(zeile, "source"),
            Zahl(zeile, "rank"));
    }

    /// <summary>
    /// The usage answer of <c>GET /usage</c>.
    /// </summary>
    /// <param name="json">The body.</param>
    /// <returns>The usage, or null when the body is unreadable.</returns>
    public static WyzieUsage? ParseUsage(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using JsonDocument dokument = JsonDocument.Parse(json, JsonOptions);
            JsonElement wurzel = dokument.RootElement;
            if (wurzel.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            int? limit = null;
            if (wurzel.TryGetProperty("daily_limit", out JsonElement l) && l.ValueKind == JsonValueKind.Number)
            {
                limit = l.GetInt32();
            }

            DateTimeOffset? reset = null;
            if (wurzel.TryGetProperty("reset_at", out JsonElement r) && r.ValueKind == JsonValueKind.Number)
            {
                reset = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64());
            }

            bool held = wurzel.TryGetProperty("held", out JsonElement h) && h.ValueKind == JsonValueKind.True;

            // F-M1156: der neueste Tag aus days[] — er sagt, zu welchem Tag der Zaehler gehoert.
            DateOnly? letzterTag = null;
            if (wurzel.TryGetProperty("days", out JsonElement tage) && tage.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement tag in tage.EnumerateArray())
                {
                    if (tag.ValueKind == JsonValueKind.Object
                        && tag.TryGetProperty("date", out JsonElement d)
                        && d.ValueKind == JsonValueKind.String
                        && DateOnly.TryParseExact(
                            d.GetString(),
                            "yyyy-MM-dd",
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.None,
                            out DateOnly gelesen)
                        && (letzterTag is null || gelesen > letzterTag.Value))
                    {
                        letzterTag = gelesen;
                    }
                }
            }

            return new WyzieUsage(
                Text(wurzel, "key_type"),
                Zahl(wurzel, "balance"),
                limit,
                Zahl(wurzel, "daily_used"),
                reset,
                held)
            {
                LetzterTagUtc = letzterTag,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The address without its key — the only form that may stand in a log line or a card.
    /// </summary>
    /// <param name="url">A request URL.</param>
    /// <returns>The URL with the key masked.</returns>
    public static string Redacted(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        int i = url.IndexOf("key=", StringComparison.OrdinalIgnoreCase);
        if (i < 0)
        {
            return url;
        }

        int ende = url.IndexOf('&', i);
        string prefix = url[..(i + 4)];
        return ende < 0 ? prefix + "***" : prefix + "***" + url[ende..];
    }

    private void LiesKopfzeilen(HttpResponseMessage antwort)
    {
        LastCost = ZahlKopf(antwort, "X-Wyzie-Cost");
        int balance = ZahlKopf(antwort, "X-Wyzie-Balance");
        LastBalance = balance >= 0 ? balance : null;

        if ((int)antwort.StatusCode == 429 && antwort.Headers.RetryAfter?.Delta is { } wartezeit)
        {
            RetryAfterSeconds = (int)Math.Max(1, wartezeit.TotalSeconds);
        }
    }

    private static int ZahlKopf(HttpResponseMessage antwort, string name)
    {
        if (antwort.Headers.TryGetValues(name, out IEnumerable<string>? werte))
        {
            foreach (string wert in werte)
            {
                if (int.TryParse(wert, NumberStyles.Integer, CultureInfo.InvariantCulture, out int zahl))
                {
                    return zahl;
                }
            }
        }

        return -1;
    }

    private static string LiesFehler(string? rumpf)
    {
        if (string.IsNullOrWhiteSpace(rumpf))
        {
            return string.Empty;
        }

        try
        {
            using JsonDocument dokument = JsonDocument.Parse(rumpf, JsonOptions);
            string meldung = Text(dokument.RootElement, "message");
            string details = Text(dokument.RootElement, "details");
            if (meldung.Length == 0)
            {
                return details;
            }

            return details.Length == 0 ? meldung : meldung + ": " + details;
        }
        catch (JsonException)
        {
            return rumpf.Length > 200 ? rumpf[..200] : rumpf;
        }
    }

    private static string Text(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(name, out JsonElement wert)
            || wert.ValueKind != JsonValueKind.String)
        {
            return string.Empty;
        }

        return wert.GetString() ?? string.Empty;
    }

    private static bool Wahr(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out JsonElement wert)
            && wert.ValueKind == JsonValueKind.True;

    private static int Zahl(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out JsonElement wert))
        {
            return 0;
        }

        return wert.ValueKind switch
        {
            JsonValueKind.Number => wert.TryGetInt32(out int i) ? i : 0,
            JsonValueKind.Object when wert.TryGetProperty("score", out JsonElement s)
                && s.ValueKind == JsonValueKind.Number => s.TryGetInt32(out int i) ? i : 0,
            _ => 0,
        };
    }
}

/// <summary>One row of a search answer.</summary>
/// <param name="Id">The id of the subtitle at the source.</param>
/// <param name="Url">The token link that delivers this one file.</param>
/// <param name="Language">The two-letter language code the row carries.</param>
/// <param name="HearingImpaired">Whether the row is the hearing-impaired variant.</param>
/// <param name="Ai">Whether the row was translated on the fly by the service.</param>
/// <param name="Machine">Whether the file is machine translated.</param>
/// <param name="Release">The release the row names.</param>
/// <param name="Releases">Every release name the row carries.</param>
/// <param name="FileName">The file name at the source.</param>
/// <param name="Source">The codename of the library that delivered the row.</param>
/// <param name="RankScore">The rank the API gave the row (0 when it named none).</param>
public sealed record WyzieHit(
    string Id,
    string Url,
    string Language,
    bool HearingImpaired,
    bool Ai,
    bool Machine,
    string Release,
    IReadOnlyList<string> Releases,
    string FileName,
    string Source,
    int RankScore);

/// <summary>
/// F-M1143: one row of a season answer — the episode number, its name and the hit the service picked
/// for it.
/// </summary>
/// <param name="Episode">The episode number.</param>
/// <param name="Name">The episode's name, when the service names one.</param>
/// <param name="Hit">The hit.</param>
public sealed record WyzieSeasonRow(int Episode, string Name, WyzieHit Hit);

/// <summary>
/// F-M1143: the answer of <c>GET /search/season</c> — one row per filled episode, beside it the
/// episodes the service left pending, the status and the reason of a failure.
/// </summary>
/// <param name="Rows">The rows.</param>
/// <param name="Pending">The episodes the service answered as pending (ask again with them).</param>
/// <param name="Status">The HTTP status (0 = no request went out).</param>
/// <param name="Error">The message of the source, when it refused.</param>
public sealed record WyzieSeasonAnswer(
    IReadOnlyList<WyzieSeasonRow> Rows,
    IReadOnlyList<int> Pending,
    int Status,
    string? Error);

/// <summary>The answer of a search: the hits, the status and the reason of a failure.</summary>
/// <param name="Hits">The hits.</param>
/// <param name="Status">The HTTP status (0 = no request went out).</param>
/// <param name="Error">The message of the source, when it refused.</param>
public sealed record WyzieAnswer(IReadOnlyList<WyzieHit> Hits, int Status, string? Error);

/// <summary>What <c>GET /usage</c> says about a key.</summary>
/// <param name="KeyType">Free or paid.</param>
/// <param name="Balance">The requests left.</param>
/// <param name="DailyLimit">The day limit, null on a paid key.</param>
/// <param name="DailyUsed">What was used today.</param>
/// <param name="ResetAtUtc">When the day window resets.</param>
/// <param name="Held">Whether the key is on hold.</param>
public sealed record WyzieUsage(
    string KeyType,
    int Balance,
    int? DailyLimit,
    int DailyUsed,
    DateTimeOffset? ResetAtUtc,
    bool Held)
{
    /// <summary>
    /// Gets the newest day that <c>/usage</c> reports in <c>days[]</c> — the day the counter belongs to.
    /// <para>
    /// F-M1156: this is the field the probe decision hangs on. <c>reset_at</c> alone cannot decide it,
    /// because the provider moves it forward to the NEXT midnight while the counter still shows the
    /// exhausted day (measured 24.12.2026 03:39 local: <c>balance 0</c>, <c>daily_used 1000</c>,
    /// <c>reset_at</c> = 25.12. 01:00, newest entry <c>days[]</c> = 23.12.). A rule that waits for
    /// <c>reset_at</c> to pass therefore never fires, and the whole day is lost.
    /// </para>
    /// </summary>
    public DateOnly? LetzterTagUtc { get; init; }
}
